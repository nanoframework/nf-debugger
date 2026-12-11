//
// Copyright (c) .NET Foundation and Contributors
// See LICENSE file in the project root for full license information.
//

using System;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using nanoFramework.Tools.Debugger.WireProtocol;
using GenericContext = nanoFramework.Tools.Debugger.WireProtocol.Commands.Debugging_Stack_GenericContext;

namespace nanoFramework.Tools.Debugger.Tests
{
    [TestClass]
    public class StackGenericContextWireFormatTests
    {
        [TestMethod]
        public void ParsesTypeAndMethodTrees()
        {
            // declaring type 1<2<3>, 4[]>, method arguments 5<6> and 7
            var result = Parse(BuildReply(4, 2, 3, (1, 0, 2), (2, 0, 1), (3, 0, 0), (4, 1, 0), (5, 0, 1), (6, 0, 0), (7, 0, 0)));

            Assert.AreEqual(1u, result.DeclaringType.TypeDefIndex);
            Assert.AreEqual(2, result.DeclaringType.Arguments.Count);
            Assert.AreEqual(3u, result.DeclaringType.Arguments[0].Arguments[0].TypeDefIndex);
            Assert.AreEqual(1, result.DeclaringType.Arguments[1].ArrayLevels);
            Assert.AreEqual(nanoClrDataType.DATATYPE_I4, result.DeclaringType.Arguments[1].DataType);
            Assert.AreEqual(2, result.MethodArguments.Count);
            Assert.AreEqual(6u, result.MethodArguments[0].Arguments[0].TypeDefIndex);
            Assert.AreEqual(7u, result.MethodArguments[1].TypeDefIndex);
        }

        [TestMethod]
        public void ParsesEmptyParts()
        {
            var result = Parse(BuildReply(0, 0, 0));

            Assert.IsNull(result.DeclaringType);
            Assert.AreEqual(0, result.MethodArguments.Count);
        }

        [TestMethod]
        public void RejectsMalformedReplies()
        {
            // too short
            Assert.IsNull(Parse(new byte[0]));
            Assert.IsNull(Parse(new byte[11]));
            // counters over the limit, including a sum that overflows
            Assert.IsNull(Parse(BuildReply(33, 0, 0)));
            Assert.IsNull(Parse(BuildReply(uint.MaxValue, 1, 1)));
            // length doesn't match the counters
            Assert.IsNull(Parse(BuildReply(2, 0, 0, (1, 0, 0))));
            Assert.IsNull(Parse(BuildReply(0, 0, 0, (1, 0, 0))));
            // truncated tree and more than one type tree
            Assert.IsNull(Parse(BuildReply(1, 0, 0, (1, 0, 1))));
            Assert.IsNull(Parse(BuildReply(2, 0, 0, (1, 0, 0), (2, 0, 0))));
            // type tree can't take nodes from the method part
            Assert.IsNull(Parse(BuildReply(1, 1, 1, (1, 0, 1), (2, 0, 0))));
            // method argument count doesn't match the trees
            Assert.IsNull(Parse(BuildReply(0, 0, 1, (1, 0, 0))));
            Assert.IsNull(Parse(BuildReply(0, 2, 1, (1, 0, 0))));
            Assert.IsNull(Parse(BuildReply(0, 1, 2, (1, 0, 0), (2, 0, 0))));
        }

        [TestMethod]
        public void SerializesCreateGenericThread()
        {
            // a parsed result has to be accepted back unchanged
            byte[] replyData = BuildReply(2, 1, 1, (1, 0, 1), (2, 1, 0), (3, 0, 0));
            var context = Parse(replyData);

            var request = Commands.Debugging_Thread_CreateGeneric.Create(
                10,
                -1,
                12,
                context.DeclaringType,
                context.MethodArguments);

            byte[] data = new Converter().Serialize(request);

            Assert.AreEqual(6 * 4 + 3 * 8, data.Length);
            CollectionAssert.AreEqual(new uint[] { 10, uint.MaxValue, 12, 2, 1, 1 }, ReadWords(data, 6));
            CollectionAssert.AreEqual(replyData.Skip(12).ToArray(), data.Skip(24).ToArray());
        }

        [TestMethod]
        public void SerializesGetGenericStaticField()
        {
            var request = Commands.Debugging_Value_GetGenericStaticField.Create(10, TypeWithNodes(2));

            byte[] data = new Converter().Serialize(request);

            Assert.AreEqual(2 * 4 + 2 * 8, data.Length);
            CollectionAssert.AreEqual(new uint[] { 10, 2 }, ReadWords(data, 2));
        }

        [TestMethod]
        public void SerializesAllocateGenericObject()
        {
            var request = Commands.Debugging_Value_AllocateGenericObject.Create(3, TypeWithNodes(2));

            byte[] data = new Converter().Serialize(request);

            Assert.AreEqual(2 * 4 + 2 * 8, data.Length);
            CollectionAssert.AreEqual(new uint[] { 3, 2 }, ReadWords(data, 2));
            Assert.AreEqual(1u, BitConverter.ToUInt32(data, 8));

            Assert.IsNotNull(Commands.Debugging_Value_AllocateGenericObject.Create(0, TypeWithNodes(16)));
            Assert.IsNull(Commands.Debugging_Value_AllocateGenericObject.Create(0, TypeWithNodes(17)));
            Assert.IsNull(Commands.Debugging_Value_AllocateGenericObject.Create(0, null));
        }

        [TestMethod]
        public void SerializesNonGenericRequestWithoutNodes()
        {
            byte[] data = new Converter().Serialize(CreateThread(null));

            Assert.AreEqual(6 * 4, data.Length);
        }

        [TestMethod]
        public void EnforcesRequestLimits()
        {
            Assert.IsNotNull(Commands.Debugging_Value_GetGenericStaticField.Create(1, TypeWithNodes(16)));
            Assert.IsNull(Commands.Debugging_Value_GetGenericStaticField.Create(1, TypeWithNodes(17)));
            Assert.IsNull(Commands.Debugging_Value_GetGenericStaticField.Create(1, null));

            Assert.IsNotNull(CreateThread(TypeWithNodes(16), TypeWithNodes(7), TypeWithNodes(8)));
            Assert.IsNull(CreateThread(TypeWithNodes(17)));
            Assert.IsNull(CreateThread(null, TypeWithNodes(16)));
            Assert.IsNull(CreateThread(null, TypeWithNodes(8), TypeWithNodes(8)));
            Assert.IsNull(CreateThread(null, new GenericContext.Node[] { null }));
        }

        private static Commands.Debugging_Thread_CreateGeneric CreateThread(
            GenericContext.Node declaringType,
            params GenericContext.Node[] methodArguments)
        {
            return Commands.Debugging_Thread_CreateGeneric.Create(1, 0, 0, declaringType, methodArguments);
        }

        private static GenericContext.Node TypeWithNodes(int count)
        {
            var arguments = Enumerable.Range(0, count - 1)
                .Select(_ => new GenericContext.Node(2, nanoClrDataType.DATATYPE_I4))
                .ToArray();

            return new GenericContext.Node(1, nanoClrDataType.DATATYPE_CLASS, 0, arguments);
        }

        private static uint[] ReadWords(byte[] data, int count)
        {
            return Enumerable.Range(0, count).Select(i => BitConverter.ToUInt32(data, i * 4)).ToArray();
        }

        private static GenericContext.Result Parse(byte[] data)
        {
            var reply = new GenericContext.Reply();
            new Converter().Deserialize(reply, data);

            return reply.Parse();
        }

        private static byte[] BuildReply(
            uint typeNodes,
            uint methodArguments,
            uint methodNodes,
            params (uint TypeDef, byte Levels, byte ArgumentCount)[] nodes)
        {
            var stream = new MemoryStream();
            var writer = new BinaryWriter(stream);

            writer.Write(typeNodes);
            writer.Write(methodArguments);
            writer.Write(methodNodes);

            foreach (var node in nodes)
            {
                writer.Write(node.TypeDef);
                writer.Write((byte)nanoClrDataType.DATATYPE_I4);
                writer.Write(node.Levels);
                writer.Write(node.ArgumentCount);
                writer.Write((byte)0);
            }

            return stream.ToArray();
        }
    }
}
