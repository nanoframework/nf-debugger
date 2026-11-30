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
    /// Only what is required to detect and identify a device is implemented.
    /// </summary>
    internal sealed class McumgrClient : IDisposable
    {
        private readonly SerialPort _port;
        private int _timeoutMs;
        private byte _seq;
        private byte _lastTxSeq;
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

            return DecodeImageList(ReceiveFrame(ct).Payload);
        }

        public McumgrDeviceInfo GetDeviceInfo(CancellationToken ct = default)
        {
            SendCommand(SmpOpCode.Read, SmpGroup.NanoFramework, (byte)NfCommandId.DeviceInfo, EncodeEmptyMap(), ct);

            return DecodeDeviceInfo(ReceiveFrame(ct).Payload);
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

            _port.DiscardInBuffer();

            byte[] wireBytes = txFrame.ToWireBytes();
            _port.Write(wireBytes, 0, wireBytes.Length);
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

                if (McumgrSmpFrame.TryDecode(buffer.ToArray(), out McumgrSmpFrame rxFrame))
                {
                    if (rxFrame.Header.Seq == _lastTxSeq)
                    {
                        return rxFrame;
                    }

                    // late reply to an earlier command: drop it and keep waiting
                    buffer.Clear();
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

        internal static int DecodeIntField(
            byte[] payload,
            string fieldName)
        {
            if (payload == null || payload.Length == 0)
            {
                return 0;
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

                    if (key == fieldName)
                    {
                        return (int)r.ReadInt64();
                    }

                    r.SkipValue();
                }
            }
            catch
            {
                // ignore parsing errors and default to 0
            }

            return 0;
        }

        internal static bool TryDecodeIntField(
            byte[] payload,
            string fieldName,
            out int value)
        {
            value = 0;

            if (payload == null || payload.Length == 0)
            {
                return false;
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

                    if (key == fieldName)
                    {
                        value = (int)r.ReadInt64();
                        return true;
                    }

                    r.SkipValue();
                }
            }
            catch
            {
                // ignore parsing errors
            }

            return false;
        }

        internal static string DecodeStringField(
            byte[] payload,
            string fieldName)
        {
            if (payload == null || payload.Length == 0)
            {
                return null;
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

                    if (key == fieldName)
                    {
                        return r.ReadTextString();
                    }

                    r.SkipValue();
                }
            }
            catch
            {
                // ignore parsing errors and default to null
            }

            return null;
        }

        internal static McumgrParameters DecodeParameters(byte[] payload)
        {
            var parameters = new McumgrParameters
            {
                // an error reply means the command isn't implemented
                Supported = DecodeRc(payload) == SmpReturnCode.Ok,
            };

            if (payload == null || payload.Length == 0)
            {
                return parameters;
            }

            try
            {
                var r = new CborReader(payload, CborConformanceMode.Lax);
                r.ReadStartMap();

                while (r.PeekState() != CborReaderState.EndMap)
                {
                    string key = r.ReadTextString();

                    switch (key)
                    {
                        case "buf_size":
                            parameters.BufSize = (int)r.ReadInt64();
                            break;

                        case "buf_count":
                            parameters.BufCount = (int)r.ReadInt64();
                            break;

                        default:
                            r.SkipValue();
                            break;
                    }
                }
            }
            catch
            {
                // ignore parsing errors and return any successfully decoded values
            }

            return parameters;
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
            catch
            {
                // ignore parsing errors and return any successfully decoded images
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
