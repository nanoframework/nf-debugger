// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Formats.Cbor;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using nanoFramework.Tools.Debugger.Mcumgr;

namespace nanoFramework.Tools.Debugger.Tests
{
    [TestClass]
    public class McumgrDecoderTests
    {
        [TestMethod]
        public void DecodeParameters_ReadsBufferInfo()
        {
            var w = new CborWriter();
            w.WriteStartMap(2);
            w.WriteTextString("buf_size");
            w.WriteInt32(2475);
            w.WriteTextString("buf_count");
            w.WriteInt32(4);
            w.WriteEndMap();

            var parameters = McumgrClient.DecodeParameters(w.Encode());

            Assert.IsTrue(parameters.Supported);
            Assert.AreEqual(2475, parameters.BufSize);
            Assert.AreEqual(4, parameters.BufCount);
        }

        [TestMethod]
        public void DecodeParameters_ErrorReply_IsNotSupportedButStillDecodes()
        {
            var w = new CborWriter();
            w.WriteStartMap(1);
            w.WriteTextString("rc");
            w.WriteInt32((int)SmpReturnCode.NotSupported);
            w.WriteEndMap();

            var parameters = McumgrClient.DecodeParameters(w.Encode());

            Assert.IsFalse(parameters.Supported);
            Assert.AreEqual(0, parameters.BufSize);
        }

        [TestMethod]
        public void DecodeParameters_GarbageIsNotSupported()
        {
            var parameters = McumgrClient.DecodeParameters(new byte[] { 0xFF, 0x01, 0x02 });

            Assert.IsFalse(parameters.Supported);
        }

        [TestMethod]
        public void DecodeParameters_NonIntegerRc_IsNotSupported()
        {
            var w = new CborWriter();
            w.WriteStartMap(1);
            w.WriteTextString("rc");
            w.WriteTextString("bad");
            w.WriteEndMap();

            Assert.IsFalse(McumgrClient.DecodeParameters(w.Encode()).Supported);
        }

        [TestMethod]
        public void DecodeParameters_NonIntegerErrRc_IsNotSupported()
        {
            var w = new CborWriter();
            w.WriteStartMap(1);
            w.WriteTextString("err");
            w.WriteStartMap(1);
            w.WriteTextString("rc");
            w.WriteTextString("bad");
            w.WriteEndMap();
            w.WriteEndMap();

            Assert.IsFalse(McumgrClient.DecodeParameters(w.Encode()).Supported);
        }

        [TestMethod]
        public void DecodeParameters_ErrWithoutRc_IsNotSupported()
        {
            var w = new CborWriter();
            w.WriteStartMap(1);
            w.WriteTextString("err");
            w.WriteStartMap(1);
            w.WriteTextString("group");
            w.WriteInt32(0);
            w.WriteEndMap();
            w.WriteEndMap();

            Assert.IsFalse(McumgrClient.DecodeParameters(w.Encode()).Supported);
        }

        [TestMethod]
        public void DecodeParameters_ErrWithoutGroup_IsNotSupported()
        {
            var w = new CborWriter();
            w.WriteStartMap(1);
            w.WriteTextString("err");
            w.WriteStartMap(1);
            w.WriteTextString("rc");
            w.WriteInt32((int)SmpReturnCode.NotSupported);
            w.WriteEndMap();
            w.WriteEndMap();

            Assert.IsFalse(McumgrClient.DecodeParameters(w.Encode()).Supported);
        }

        [TestMethod]
        public void DecodeParameters_ValidV2Err_IsNotSupportedButDecodes()
        {
            var w = new CborWriter();
            w.WriteStartMap(2);
            w.WriteTextString("buf_size");
            w.WriteInt32(512);
            w.WriteTextString("err");
            w.WriteStartMap(2);
            w.WriteTextString("group");
            w.WriteInt32(0);
            w.WriteTextString("rc");
            w.WriteInt32((int)SmpReturnCode.NotSupported);
            w.WriteEndMap();
            w.WriteEndMap();

            var parameters = McumgrClient.DecodeParameters(w.Encode());

            Assert.IsFalse(parameters.Supported);
            Assert.AreEqual(512, parameters.BufSize);
        }

        [TestMethod]
        public void DecodeParameters_OutOfRangeValue_IsRejected()
        {
            var w = new CborWriter();
            w.WriteStartMap(1);
            w.WriteTextString("buf_size");
            w.WriteUInt32(uint.MaxValue);
            w.WriteEndMap();

            var parameters = McumgrClient.DecodeParameters(w.Encode());

            Assert.IsFalse(parameters.Supported);
            Assert.AreEqual(0, parameters.BufSize);
        }

        [TestMethod]
        public void DecodeImageList_MalformedAfterFirstImage_Throws()
        {
            var w = new CborWriter();
            w.WriteStartMap(1);
            w.WriteTextString("images");
            w.WriteStartArray(2);
            w.WriteStartMap(1);
            w.WriteTextString("slot");
            w.WriteInt32(0);
            w.WriteEndMap();
            w.WriteStartMap(1);
            w.WriteTextString("slot");
            w.WriteTextString("not a number");
            w.WriteEndMap();
            w.WriteEndArray();
            w.WriteEndMap();

            Assert.ThrowsExactly<InvalidOperationException>(() => McumgrClient.DecodeImageList(w.Encode()));
        }

        [TestMethod]
        public void DecodeDeviceInfo_ReadsIdentity()
        {
            var w = new CborWriter();
            w.WriteStartMap(3);
            w.WriteTextString("target");
            w.WriteTextString("ESP32_WROVER_KIT");
            w.WriteTextString("clr");
            w.WriteTextString("1.2.3.4");
            w.WriteTextString("mcuboot");
            w.WriteBoolean(true);
            w.WriteEndMap();

            var info = McumgrClient.DecodeDeviceInfo(w.Encode());

            Assert.AreEqual("ESP32_WROVER_KIT", info.TargetName);
            Assert.AreEqual("1.2.3.4", info.ClrVersion);
            Assert.IsTrue(info.HasMcuboot);
        }

        [TestMethod]
        public void DecodeDeviceInfo_EmptyPayload_HasNoTargetName()
        {
            var info = McumgrClient.DecodeDeviceInfo(new byte[0]);

            Assert.IsTrue(string.IsNullOrEmpty(info.TargetName));
        }

        [TestMethod]
        public void DecodeRcStrict_EmptyMap_IsOk()
        {
            Assert.AreEqual(SmpReturnCode.Ok, McumgrClient.DecodeRcStrict(new byte[] { 0xA0 }));
        }

        [TestMethod]
        public void DecodeRcStrict_RcEnotsup_IsReported()
        {
            // { "rc": 8 }
            byte[] payload = new byte[] { 0xA1, 0x62, (byte)'r', (byte)'c', 0x08 };

            Assert.AreEqual(SmpReturnCode.NotSupported, McumgrClient.DecodeRcStrict(payload));
        }

        [TestMethod]
        public void DecodeRcStrict_ErrWithoutRc_IsMalformed()
        {
            // { "err": { "group": 0 } }
            byte[] payload = new byte[] { 0xA1, 0x63, (byte)'e', (byte)'r', (byte)'r', 0xA1, 0x65, (byte)'g', (byte)'r', (byte)'o', (byte)'u', (byte)'p', 0x00 };

            Assert.ThrowsExactly<InvalidOperationException>(() => McumgrClient.DecodeRcStrict(payload));
        }

        [TestMethod]
        public void DecodeRcStrict_TrailingBytes_IsMalformed()
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => McumgrClient.DecodeRcStrict(new byte[] { 0xA0, 0xFF }));
        }

        [TestMethod]
        public void DecodeRcStrict_Garbage_IsMalformed()
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => McumgrClient.DecodeRcStrict(new byte[] { 0xFF, 0x00 }));
            Assert.ThrowsExactly<InvalidOperationException>(() => McumgrClient.DecodeRcStrict(Array.Empty<byte>()));
        }
}
}
