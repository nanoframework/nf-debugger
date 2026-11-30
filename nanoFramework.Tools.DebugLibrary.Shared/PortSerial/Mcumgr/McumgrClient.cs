// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Formats.Cbor;
using System.IO.Ports;
using System.Text;
using System.Threading;

namespace nanoFramework.Tools.Debugger.Mcumgr
{
    /// <summary>
    /// Minimal SMP (Simple Management Protocol) client for MCUboot serial recovery (boot_serial framing).
    /// Only what is required to detect and identify a device, and to erase its deployment partition, is implemented.
    /// </summary>
    internal sealed class McumgrClient : IDisposable
    {
        private readonly SerialPort _port;
        private int _timeoutMs;
        private byte _seq;
        private byte _lastTxSeq;
        private SmpOpCode _lastTxOp;
        private SmpGroup _lastTxGroup;
        private byte _lastTxCommandId;
        private bool _disposed;

        public int TimeoutMs
        {
            get => _timeoutMs;

            set
            {
                if (value <= 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(value), "Timeout must be greater than zero.");
                }

                _timeoutMs = value;
                _port.ReadTimeout = value;
                _port.WriteTimeout = value;
            }
        }

        public McumgrClient(
            string portName,
            int baudRate = 115_200,
            int timeoutMs = 500)
        {
            _port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
            {
                ReadTimeout = timeoutMs,
                WriteTimeout = timeoutMs,
            };

            _timeoutMs = timeoutMs;
        }

        public void Open()
        {
            if (!_port.IsOpen)
            {
                _port.Open();
                _port.DiscardInBuffer();

                // flush the device line buffer
                byte[] priming = Encoding.ASCII.GetBytes("\r\n\r\n");
                _port.Write(priming, 0, priming.Length);
                Thread.Sleep(150);
            }
        }

        public void Close()
        {
            if (_port.IsOpen)
            {
                _port.Close();
            }
        }

        /// <summary>
        /// MCUmgr parameters. Any reply (even rc=ENOTSUP) proves an SMP responder is present.
        /// </summary>
        public McumgrParameters GetParameters(CancellationToken ct = default)
        {
            SendCommand(SmpOpCode.Read, SmpGroup.Os, (byte)OsCommandId.McumgrParameters, EncodeEmptyMap(), ct);

            return DecodeParameters(ReceiveFrame(ct).Payload);
        }

        public List<McumgrImageInfo> GetImageList(CancellationToken ct = default)
        {
            SendCommand(SmpOpCode.Read, SmpGroup.Image, (byte)ImageCommandId.State, EncodeEmptyMap(), ct);

            byte[] payload = ReceiveFrame(ct).Payload;

            SmpReturnCode rc = DecodeRc(payload);

            if (rc != SmpReturnCode.Ok)
            {
                throw new InvalidOperationException($"The device refused to list the images: rc={rc}");
            }

            return DecodeImageList(payload);
        }

        public McumgrDeviceInfo GetDeviceInfo(CancellationToken ct = default)
        {
            SendCommand(SmpOpCode.Read, SmpGroup.NanoFramework, (byte)NfCommandId.DeviceInfo, EncodeEmptyMap(), ct);

            return DecodeDeviceInfo(ReceiveFrame(ct).Payload);
        }

        /// <summary>
        /// Erases the deployment partition. The command takes no slot: the firmware erases the secondary slot,
        /// as MCUboot SMP doesn't allow erasing the primary one.
        /// </summary>
        /// <exception cref="InvalidOperationException">The device refused the command.</exception>
        public void EraseDeploymentSecondary(CancellationToken ct = default)
        {
            SendCommand(SmpOpCode.Write, SmpGroup.NanoFramework, (byte)NfCommandId.DeploymentErase, EncodeEmptyMap(), ct);

            // this one is destructive: nothing but a well formed reply with no error is a confirmation
            SmpReturnCode rc = DecodeRcStrict(ReceiveFrame(ct).Payload);

            if (rc != SmpReturnCode.Ok)
            {
                throw new InvalidOperationException($"The device refused to erase the deployment partition: rc={rc}");
            }
        }

        #region Transport

        private void SendCommand(
            SmpOpCode op,
            SmpGroup group,
            byte id,
            byte[] payload,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            byte seq = _seq++;
            var txFrame = new McumgrSmpFrame(op, group, seq, id, payload);

            _lastTxSeq = seq;
            _lastTxOp = op;
            _lastTxGroup = group;
            _lastTxCommandId = id;

            _port.DiscardInBuffer();

            byte[] wireBytes = txFrame.ToWireBytes();

            try
            {
                _port.Write(wireBytes, 0, wireBytes.Length);
            }
            catch (TimeoutException ex)
            {
                throw new McumgrTimeoutException("Timed out sending the command to the device.", ex);
            }
        }

        private McumgrSmpFrame ReceiveFrame(CancellationToken ct)
        {
            var buffer = new List<byte>(512);
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(_timeoutMs);

            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();

                while (_port.BytesToRead > 0)
                {
                    buffer.Add((byte)_port.ReadByte());
                }

                // a late reply to an earlier command is dropped, whatever follows it is kept
                while (McumgrSmpFrame.TryDecode(buffer.ToArray(), out McumgrSmpFrame rxFrame, out int consumed))
                {
                    buffer.RemoveRange(0, consumed);

                    if (rxFrame.Header.Seq == _lastTxSeq
                        && rxFrame.Header.Op == _lastTxOp + 1
                        && rxFrame.Header.Group == _lastTxGroup
                        && rxFrame.Header.CommandId == _lastTxCommandId)
                    {
                        return rxFrame;
                    }
                }

                Thread.Sleep(20);
            }

            throw new McumgrTimeoutException("No response from device within the configured timeout.");
        }

        #endregion

        #region CBOR Encoding

        internal static byte[] EncodeEmptyMap()
        {
            var w = new CborWriter();
            w.WriteStartMap(0);
            w.WriteEndMap();

            return w.Encode();
        }

        #endregion

        #region CBOR Decoding

        internal static SmpReturnCode DecodeRc(byte[] payload)
        {
            if (payload == null || payload.Length == 0)
            {
                return SmpReturnCode.Ok;
            }

            try
            {
                var r = new CborReader(payload, CborConformanceMode.Lax);
                r.ReadStartMap();

                while (r.PeekState() != CborReaderState.EndMap)
                {
                    string key = r.ReadTextString();

                    if (key == "rc")
                    {
                        // SMP v1 error, or SMP v2 protocol-level error
                        return (SmpReturnCode)r.ReadInt64();
                    }

                    if (key == "err")
                    {
                        // SMP v2 group-specific error: { "err": { "group": (uint), "rc": (uint) } }
                        r.ReadStartMap();
                        int errRc = 0;

                        while (r.PeekState() != CborReaderState.EndMap)
                        {
                            string errKey = r.ReadTextString();

                            if (errKey == "rc")
                            {
                                errRc = (int)r.ReadInt64();
                            }
                            else
                            {
                                r.SkipValue();
                            }
                        }

                        r.ReadEndMap();
                        return (SmpReturnCode)errRc;
                    }

                    r.SkipValue();
                }
            }
            catch
            {
                // ignore parsing errors and default to Ok, since some responses may not include an "rc" field
            }

            return SmpReturnCode.Ok;
        }

        /// <summary>
        /// Same as <see cref="DecodeRc"/>, but a reply that isn't a well formed map, or has an incomplete error, is not taken as Ok.
        /// </summary>
        /// <exception cref="InvalidOperationException">The reply is malformed.</exception>
        internal static SmpReturnCode DecodeRcStrict(byte[] payload)
        {
            try
            {
                var r = new CborReader(payload ?? new byte[0], CborConformanceMode.Lax);
                r.ReadStartMap();
                var rc = SmpReturnCode.Ok;

                while (r.PeekState() != CborReaderState.EndMap)
                {
                    switch (r.ReadTextString())
                    {
                        case "rc":
                            rc = (SmpReturnCode)ReadInt32(r);
                            break;

                        case "err":
                            // SMP v2 group-specific error: { "err": { "group": (uint), "rc": (uint) } }
                            r.ReadStartMap();

                            bool hasGroup = false;
                            bool hasErrRc = false;

                            while (r.PeekState() != CborReaderState.EndMap)
                            {
                                switch (r.ReadTextString())
                                {
                                    case "group":
                                        ReadInt32(r);
                                        hasGroup = true;
                                        break;

                                    case "rc":
                                        rc = (SmpReturnCode)ReadInt32(r);
                                        hasErrRc = true;
                                        break;

                                    default:
                                        r.SkipValue();
                                        break;
                                }
                            }

                            r.ReadEndMap();

                            if (!hasGroup || !hasErrRc)
                            {
                                throw new InvalidOperationException();
                            }

                            break;

                        default:
                            r.SkipValue();
                            break;
                    }
                }

                r.ReadEndMap();

                // nothing is allowed after the map
                if (r.BytesRemaining != 0)
                {
                    throw new InvalidOperationException();
                }

                return rc;
            }
            catch (Exception ex) when (ex is CborContentException || ex is InvalidOperationException || ex is FormatException || ex is OverflowException)
            {
                throw new InvalidOperationException("The reply from the device is malformed.", ex);
            }
        }

        internal static McumgrParameters DecodeParameters(byte[] payload)
        {
            var parameters = new McumgrParameters();

            if (payload == null || payload.Length == 0)
            {
                return parameters;
            }

            try
            {
                var r = new CborReader(payload, CborConformanceMode.Lax);
                r.ReadStartMap();
                var rc = SmpReturnCode.Ok;

                while (r.PeekState() != CborReaderState.EndMap)
                {
                    string key = r.ReadTextString();

                    switch (key)
                    {
                        case "buf_size":
                            parameters.BufSize = ReadInt32(r);
                            break;

                        case "buf_count":
                            parameters.BufCount = ReadInt32(r);
                            break;

                        case "rc":
                            // SMP v1 error, or SMP v2 protocol-level error
                            rc = (SmpReturnCode)ReadInt32(r);
                            break;

                        case "err":
                            // SMP v2 group-specific error: { "err": { "group": (uint), "rc": (uint) } }
                            r.ReadStartMap();

                            bool hasGroup = false;
                            bool hasErrRc = false;

                            while (r.PeekState() != CborReaderState.EndMap)
                            {
                                switch (r.ReadTextString())
                                {
                                    case "group":
                                        ReadInt32(r);
                                        hasGroup = true;
                                        break;

                                    case "rc":
                                        rc = (SmpReturnCode)ReadInt32(r);
                                        hasErrRc = true;
                                        break;

                                    default:
                                        r.SkipValue();
                                        break;
                                }
                            }

                            r.ReadEndMap();

                            // both fields are required
                            if (!hasGroup || !hasErrRc)
                            {
                                throw new InvalidOperationException();
                            }

                            break;

                        default:
                            r.SkipValue();
                            break;
                    }
                }

                r.ReadEndMap();

                // an error reply (e.g. ENOTSUP) means the command isn't implemented, but there's a responder
                parameters.Supported = rc == SmpReturnCode.Ok;
            }
            catch
            {
                // not a valid parameters reply
                return new McumgrParameters();
            }

            return parameters;
        }

        private static int ReadInt32(CborReader reader)
        {
            long value = reader.ReadInt64();

            if (value < 0 || value > int.MaxValue)
            {
                throw new OverflowException();
            }

            return (int)value;
        }

        internal static List<McumgrImageInfo> DecodeImageList(byte[] payload)
        {
            var images = new List<McumgrImageInfo>();

            if (payload == null || payload.Length == 0)
            {
                return images;
            }

            try
            {
                var r = new CborReader(
                    payload,
                    CborConformanceMode.Lax);
                r.ReadStartMap();

                while (r.PeekState() != CborReaderState.EndMap)
                {
                    string key = r.ReadTextString();

                    if (key == "images")
                    {
                        r.ReadStartArray();

                        while (r.PeekState() != CborReaderState.EndArray)
                        {
                            var img = new McumgrImageInfo();
                            r.ReadStartMap();

                            while (r.PeekState() != CborReaderState.EndMap)
                            {
                                string imgKey = r.ReadTextString();

                                switch (imgKey)
                                {
                                    case "image":
                                        img.Image = (int)r.ReadInt64();
                                        break;

                                    case "slot":
                                        img.Slot = (int)r.ReadInt64();
                                        break;

                                    case "version":
                                        img.Version = r.ReadTextString();
                                        break;

                                    case "hash":
                                        img.Hash = r.ReadByteString();
                                        break;

                                    case "active":
                                        img.Active = r.ReadBoolean();
                                        break;

                                    case "confirmed":
                                        img.Confirmed = r.ReadBoolean();
                                        break;

                                    case "pending":
                                        img.Pending = r.ReadBoolean();
                                        break;

                                    case "bootable":
                                        img.Bootable = r.ReadBoolean();
                                        break;

                                    case "permanent":
                                        img.Permanent = r.ReadBoolean();
                                        break;

                                    default:
                                        r.SkipValue();
                                        break;
                                }
                            }

                            r.ReadEndMap();
                            images.Add(img);
                        }

                        r.ReadEndArray();
                    }
                    else
                    {
                        r.SkipValue();
                    }
                }
            }
            catch (Exception ex) when (ex is CborContentException || ex is InvalidOperationException || ex is FormatException || ex is OverflowException)
            {
                throw new InvalidOperationException("The image list reply is malformed.", ex);
            }

            return images;
        }

        internal static McumgrDeviceInfo DecodeDeviceInfo(byte[] payload)
        {
            var info = new McumgrDeviceInfo();

            if (payload == null || payload.Length == 0)
            {
                return info;
            }

            try
            {
                var r = new CborReader(
                    payload,
                    CborConformanceMode.Lax);
                r.ReadStartMap();

                while (r.PeekState() != CborReaderState.EndMap)
                {
                    string key = r.ReadTextString();

                    switch (key)
                    {
                        case "target":
                            info.TargetName = r.ReadTextString();
                            break;

                        case "clr":
                            info.ClrVersion = r.ReadTextString();
                            break;

                        case "oem":
                            info.OemInfo = r.ReadTextString();
                            break;

                        case "mcuboot":
                            info.HasMcuboot = r.ReadBoolean();
                            break;

                        case "deploy":
                            info.DeploymentAvailable = r.ReadBoolean();
                            break;

                        case "mcuboot_ver":
                            info.McubootVersion = r.ReadTextString();
                            break;

                        case "nanomcuboot_ver":
                            info.NanoMcubootVersion = r.ReadTextString();
                            break;

                        default:
                            r.SkipValue();
                            break;
                    }
                }
            }
            catch
            {
                // ignore parsing errors and return any successfully decoded status info
            }

            return info;
        }


        #endregion

        public void Dispose()
        {
            if (!_disposed)
            {
                try
                {
                    _port?.Dispose();
                }
                catch
                {
                    // ignore exceptions on dispose
                }

                _disposed = true;
            }
        }
    }
}
