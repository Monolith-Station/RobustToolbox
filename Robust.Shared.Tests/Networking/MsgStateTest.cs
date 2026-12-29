// Mono Start
using System.IO;
using Lidgren.Network;
using NUnit.Framework;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Utility;

namespace Robust.Shared.Tests.Networking;

[TestFixture]
internal sealed class MsgStateTest
{
    [TestCase(700)]
    [TestCase(1232)]
    public void DeliveryUsesEntireWindow(int mtu)
    {
        var window = NetUtility.GetWindowSize(NetDeliveryMethod.Unreliable);
        var size = mtu * window;
        while (size > 0 && !NetUtility.FitsUnreliableWindow(size, mtu))
            size--;
        Assert.That(size, Is.GreaterThan((mtu - 24) * window));

        var state = new MsgState();
        state.CheckSendWindow(size, mtu, false);
        Assert.That(state.DeliveryMethod, Is.EqualTo(NetDeliveryMethod.Unreliable));
        state.CheckSendWindow(size - NetEncryption.EncryptionOverhead, mtu, true);
        Assert.That(state.ShouldSendReliably(), Is.False);
        state.CheckSendWindow(size - NetEncryption.EncryptionOverhead + 1, mtu, true);
        Assert.That(state.DeliveryMethod, Is.EqualTo(NetDeliveryMethod.ReliableUnordered));
        state.CheckSendWindow(100, mtu, false);
        Assert.That(state.ShouldSendReliably());
    }

    [Test]
    public void EntryWindowReservesReliableCapacity()
    {
        Assert.That(MsgState.FitsReliableWindow(1024, 1232, 64, 49, MsgState.DeliveryHint.Entry), Is.True);
        Assert.That(MsgState.FitsReliableWindow(1024, 1232, 64, 48, MsgState.DeliveryHint.Entry), Is.False);
        Assert.That(MsgState.FitsReliableWindow(2048, 1232, 64, 49, MsgState.DeliveryHint.Entry), Is.False);
        Assert.That(MsgState.FitsReliableWindow(2048, 1232, 64, -2, MsgState.DeliveryHint.Entry), Is.False);
        Assert.That(MsgState.FitsReliableWindow(20000, 1232, 64, 64, MsgState.DeliveryHint.Entry), Is.False);
        Assert.That(MsgState.FitsReliableWindow(13616, 1232, 64, 64, MsgState.DeliveryHint.Recovery), Is.True);
        Assert.That(MsgState.FitsReliableWindow(13616, 1232, 64, 54, MsgState.DeliveryHint.Recovery), Is.False);
        Assert.That(MsgState.FitsReliableWindow(1200, 1232, 64, 64, MsgState.DeliveryHint.Sparse), Is.True);
        Assert.That(MsgState.FitsReliableWindow(1201, 1232, 64, 64, MsgState.DeliveryHint.Sparse), Is.False);
        var state = new MsgState { Hint = MsgState.DeliveryHint.Entry };
        state.CheckSendWindow(45, 1232, false);
        Assert.That(state.ShouldSendReliably(), Is.False);
        state.CheckSendWindow(2048, 1232, true);
        Assert.That(state.ShouldSendReliably(), Is.True);
    }

    [Test]
    public void LeaveUsesStockFixedWidthFields()
    {
        var message = new MsgStateLeavePvs
        {
            Tick = new(123456),
            Entities = [new(40001), new(40000)],
            ChunkEntities = [new(140000)]
        };
        var peer = new NetPeer(new NetPeerConfiguration(nameof(MsgStateTest)));
        var buffer = peer.CreateMessage();
        message.WriteToBuffer(buffer, null!);

        // Read independently of our own decoder so a coordinated format change fails here.
        Assert.That(buffer.ReadUInt32(), Is.EqualTo(123456u));
        Assert.That(buffer.ReadInt32(), Is.EqualTo(2));
        Assert.That(buffer.ReadInt32(), Is.EqualTo(40001));
        Assert.That(buffer.ReadInt32(), Is.EqualTo(40000));
        Assert.That(buffer.ReadInt32(), Is.EqualTo(1));
        Assert.That(buffer.ReadInt32(), Is.EqualTo(140000));
        Assert.That(buffer.PositionInBytes, Is.EqualTo(buffer.LengthBytes));
    }

    [Test]
    public void DropsReportedPerConnection()
    {
        var first = new NetManager.StateDropCounter();
        var second = new NetManager.StateDropCounter();
        Assert.That(first.Record(0), Is.EqualTo(1));
        for (var tick = 1; tick < 600; tick++)
            Assert.That(first.Record(tick * 1000 / 60), Is.Zero);
        Assert.That(second.Record(9999), Is.EqualTo(1));
        Assert.That(first.Record(10000), Is.EqualTo(600));
    }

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
