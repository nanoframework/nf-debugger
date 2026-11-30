// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Text;

namespace nanoFramework.Tools.Debugger.Mcumgr
{
    /// <summary>
    /// An SMP (Simple Management Protocol) frame - a decoded header plus a raw CBOR payload -
    /// with methods for serial boot_serial framing.
    /// </summary>
    /// <remarks>
    /// Wire format per line:
    ///   First line:         0x06 0x09 + base64_chunk + \r\n
    ///   Continuation lines: 0x04 0x14 + base64_chunk + \r\n
    ///
    /// Lines are terminated with CR+LF: the MCUboot boot_serial decoder
    /// reads each line and base64-decodes (inlen - 2) bytes, i.e. it assumes a
    /// two-byte line terminator and strips it.
    ///
    /// The base64-encoded content is:
    ///   [2-byte BE length of (header + CBOR + CRC)] + [8-byte nmgr header] + [CBOR payload] + [2-byte CRC16-CCITT]
    ///
    /// CRC16-CCITT (poly 0x1021, init 0) covers the header + CBOR payload (NOT the 2-byte length prefix).
    /// </remarks>
    internal sealed class McumgrSmpFrame
    {
        /// <summary>
        /// Maximum base64 characters per boot_serial line.
        /// MCUBOOT_SERIAL_MAX_RECEIVE_SIZE=512 minus 2 marker bytes minus 2 CR+LF bytes = 508,
        /// which is exactly divisible by 4 (the base64 block size).
        /// </summary>
        private const int MaxLineChars = 508;

        /// <summary>Bytes for the per-line framing marker (0x06 0x09 or 0x04 0x14).</summary>
        private const int FramingMarkerSize = 2;

        /// <summary>Bytes for the big-endian 16-bit total-length prefix.</summary>
        private const int LengthPrefixSize = 2;

        /// <summary>Bytes for the CRC16 trailer.</summary>
        private const int CrcSize = 2;

        /// <summary>Minimum decodable raw frame size in bytes.</summary>
        private const int MinRawFrameSize = LengthPrefixSize + CrcSize;

        /// <summary>Base64 encodes in 4-character blocks.</summary>
        private const int Base64PadBlock = 4;

        /// <summary>Shift to place/extract the high byte of a 16-bit big-endian field.</summary>
        private const int HighByteShift = 8;

        /// <summary>Mask to isolate the low byte of a 16-bit field.</summary>
        private const int LowByteMask = 0xFF;

        /// <summary>Generator polynomial for CRC16-CCITT.</summary>
        private const uint CrcPolynomial = 0x1021;

        /// <summary>MSB of the 16-bit shift register.</summary>
        private const uint CrcMsbMask = 0x8000;

        /// <summary>Keeps CRC arithmetic within 16 bits.</summary>
        private const uint Crc16Mask = 0xFFFF;

        /// <summary>Decoded SMP header.</summary>
        public SmpHeader Header { get; }

        /// <summary>Raw CBOR payload bytes.</summary>
        public byte[] Payload { get; }

        /// <summary>
        /// Constructs a frame from a pre-built header and payload.
        /// The header's <see cref="SmpHeader.PayloadLength"/> must match <paramref name="payload"/> length.
        /// </summary>
        public McumgrSmpFrame(SmpHeader header, byte[] payload)
        {
            Header = header;
            Payload = payload ?? Array.Empty<byte>();
        }

        /// <summary>
        /// Constructs a frame, computing the <see cref="SmpHeader.PayloadLength"/> field automatically.
        /// </summary>
        public McumgrSmpFrame(
            SmpOpCode op,
            SmpGroup group,
            byte seq,
            byte commandId,
            byte[] payload)
        {
            Payload = payload ?? Array.Empty<byte>();
            Header = new SmpHeader(op, group, seq, commandId, (ushort)Payload.Length);
        }

        /// <summary>
        /// Encodes this frame into boot_serial line bytes ready to write to the serial port.
        /// </summary>
        public byte[] ToWireBytes()
        {
            byte[] headerBytes = Header.ToBytes();

            // the total length (header + payload + CRC) travels in a 16-bit field
            if (Payload.Length > ushort.MaxValue - SmpHeader.WireLength - CrcSize)
            {
                throw new InvalidOperationException("The payload is too large for an SMP frame.");
            }

            int innerLen = headerBytes.Length + Payload.Length;
            byte[] inner = new byte[innerLen];
            Buffer.BlockCopy(headerBytes, 0, inner, 0, headerBytes.Length);
            Buffer.BlockCopy(Payload, 0, inner, headerBytes.Length, Payload.Length);

            ushort crc = Crc16Ccitt(inner);

            // raw = [LengthPrefixSize-byte BE total] + inner + [CrcSize-byte CRC]
            int total = innerLen + CrcSize;
            byte[] raw = new byte[LengthPrefixSize + total];
            raw[0] = (byte)(total >> HighByteShift);
            raw[1] = (byte)(total & LowByteMask);
            Buffer.BlockCopy(inner, 0, raw, LengthPrefixSize, innerLen);
            raw[LengthPrefixSize + innerLen] = (byte)(crc >> HighByteShift);
            raw[LengthPrefixSize + innerLen + 1] = (byte)(crc & LowByteMask);

            string b64 = Convert.ToBase64String(raw);
            var ms = new MemoryStream();

            for (int i = 0; i < b64.Length; i += MaxLineChars)
            {
                int chunkLen = Math.Min(MaxLineChars, b64.Length - i);

                if (i == 0)
                {
                    ms.WriteByte((byte)SmpFrameMarker.StartByte1);
                    ms.WriteByte((byte)SmpFrameMarker.StartByte2);
                }
                else
                {
                    ms.WriteByte((byte)SmpFrameMarker.ContinuationByte1);
                    ms.WriteByte((byte)SmpFrameMarker.ContinuationByte2);
                }

                byte[] chunk = Encoding.ASCII.GetBytes(b64.Substring(i, chunkLen));
                ms.Write(chunk, 0, chunk.Length);

                // CR+LF terminator: the boot_serial decoder strips a two-byte
                // line terminator (base64_decode of inlen - 2).
                ms.WriteByte((byte)'\r');
                ms.WriteByte((byte)'\n');
            }

            return ms.ToArray();
        }

        /// <summary>
        /// Attempts to decode a received byte sequence into a frame.
        /// Returns <see langword="false"/> if the data is incomplete or corrupt.
        /// </summary>
        public static bool TryDecode(
            byte[] data,
            out McumgrSmpFrame frame) => TryDecode(data, out frame, out _);

        /// <summary>
        /// Attempts to decode a received byte sequence into a frame.
        /// Returns <see langword="false"/> if the data is incomplete or corrupt.
        /// </summary>
        /// <param name="data">Received bytes.</param>
        /// <param name="frame">The decoded frame.</param>
        /// <param name="consumed">Number of bytes of <paramref name="data"/> that the frame took, so the caller can keep the rest.</param>
        public static bool TryDecode(
            byte[] data,
            out McumgrSmpFrame frame,
            out int consumed)
        {
            frame = null;
            consumed = 0;

            int pos = 0;

            // each start marker begins a candidate frame: a malformed one doesn't hide a later valid one
            while (pos < data.Length)
            {
                if (!IsMarker(data, pos, SmpFrameMarker.StartByte1, SmpFrameMarker.StartByte2))
                {
                    pos++;
                    continue;
                }

                var b64 = new StringBuilder();
                int candidateEnd = pos;
                int p = pos;

                // the start line plus its continuation lines
                while (p < data.Length
                       && (p == pos || IsMarker(data, p, SmpFrameMarker.ContinuationByte1, SmpFrameMarker.ContinuationByte2)))
                {
                    p += FramingMarkerSize;

                    // a line ends at its terminator or where the next frame starts (base64 never holds a marker byte)
                    while (p < data.Length
                           && data[p] != (byte)'\n'
                           && !IsMarker(data, p, SmpFrameMarker.StartByte1, SmpFrameMarker.StartByte2))
                    {
                        if (data[p] != (byte)'\r')
                        {
                            b64.Append((char)data[p]);
                        }

                        p++;
                    }

                    if (p < data.Length && data[p] == (byte)'\n')
                    {
                        // skip '\n'
                        p++;
                    }

                    candidateEnd = p;
                }

                if (TryDecodeCandidate(b64.ToString(), out frame))
                {
                    consumed = candidateEnd;

                    return true;
                }

                pos = candidateEnd;
            }

            return false;
        }

        private static bool IsMarker(
            byte[] data,
            int pos,
            SmpFrameMarker first,
            SmpFrameMarker second) => pos + 1 < data.Length
                                      && data[pos] == (byte)first
                                      && data[pos + 1] == (byte)second;

        private static bool TryDecodeCandidate(
            string b64str,
            out McumgrSmpFrame frame)
        {
            frame = null;

            if (b64str.Length == 0)
            {
                return false;
            }

            int pad = (Base64PadBlock - b64str.Length % Base64PadBlock) % Base64PadBlock;
            b64str += new string('=', pad);

            byte[] raw;
            try
            {
                raw = Convert.FromBase64String(b64str);
            }
            catch
            {
                return false;
            }

            if (raw.Length < MinRawFrameSize)
            {
                return false;
            }

            int totalLen = raw[0] << HighByteShift | raw[1];

            if (raw.Length < LengthPrefixSize + totalLen)
            {
                // incomplete
                return false;
            }

            int innerLen = totalLen - CrcSize;

            if (innerLen < SmpHeader.WireLength)
            {
                return false;
            }

            byte[] inner = new byte[innerLen];
            Buffer.BlockCopy(raw, LengthPrefixSize, inner, 0, innerLen);

            ushort expectedCrc = (ushort)(raw[LengthPrefixSize + innerLen] << HighByteShift | raw[LengthPrefixSize + innerLen + 1]);

            if (Crc16Ccitt(inner) != expectedCrc)
            {
                return false;
            }

            byte[] headerBytes = new byte[SmpHeader.WireLength];
            Buffer.BlockCopy(inner, 0, headerBytes, 0, SmpHeader.WireLength);

            byte[] payload = new byte[innerLen - SmpHeader.WireLength];
            Buffer.BlockCopy(inner, SmpHeader.WireLength, payload, 0, payload.Length);

            SmpHeader header = SmpHeader.FromBytes(headerBytes);

            if (header.PayloadLength != payload.Length)
            {
                return false;
            }

            frame = new McumgrSmpFrame(header, payload);

            return true;
        }

        /// <summary>
        /// Computes CRC16-CCITT (polynomial 0x1021, initial value 0) over <paramref name="data"/>.
        /// </summary>
        internal static ushort Crc16Ccitt(byte[] data)
        {
            uint crc = 0;

            foreach (byte b in data)
            {
                crc ^= (uint)b << HighByteShift;

                for (int i = 0; i < 8; i++)
                {
                    crc = (crc & CrcMsbMask) != 0
                        ? (crc << 1 ^ CrcPolynomial) & Crc16Mask
                        : crc << 1 & Crc16Mask;
                }
            }

            return (ushort)crc;
        }
    }
}
