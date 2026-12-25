// Mono Start
using System.IO;
using Lidgren.Network;
using NUnit.Framework;
using Robust.Shared.Network.Messages;
using Robust.Shared.Utility;

namespace Robust.Shared.Tests.Networking;

[TestFixture]
internal sealed class MsgStateTest
{
    [TestCase(MsgState.CompressionThreshold, false, false)]
    [TestCase(MsgState.CompressionThreshold + 1, false, true)]
    [TestCase(212, true, false)]
    [TestCase(1024, true, false)]
    [TestCase(8192, false, true)]
    public void CompressionPreservesPayload(int size, bool random, bool compressed)
    {
        var data = new byte[size];
        if (random)
            new System.Random(37).NextBytes(data);

        using var stream = new MemoryStream();
        stream.Write(data);
        using var context = new ZStdCompressionContext();
        var message = new MsgState { StateStream = stream, CompressionContext = context };
        var peer = new NetPeer(new NetPeerConfiguration(nameof(MsgStateTest)));
        var buffer = peer.CreateMessage(message.EstimateBufferSize());
        message.WriteToBuffer(buffer, null!);

        Assert.That(buffer.ReadVariableInt32(), Is.EqualTo(size));
        var length = buffer.ReadVariableInt32();
        Assert.That(length > 0, Is.EqualTo(compressed));
        if (compressed)
        {
            using var decoded = new MemoryStream();
            using var reader = new ZStdDecompressStream(new MemoryStream(buffer.ReadBytes(length)));
            reader.CopyTo(decoded);
            Assert.That(decoded.ToArray(), Is.EqualTo(data));
        }
        else
        {
            Assert.That(buffer.ReadBytes(size), Is.EqualTo(data));
        }
        Assert.That(buffer.PositionInBytes, Is.EqualTo(buffer.LengthBytes));
    }
}
// Mono End
