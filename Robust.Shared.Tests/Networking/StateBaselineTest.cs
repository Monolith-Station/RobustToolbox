// Mono Start
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Network.Messages;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Shared.Tests.Networking;

[TestFixture]
internal sealed class StateBaselineTest
{
    [Test]
    public void MissingAndReorderedSeeds()
    {
        var server = new StateBaseline();
        var client = new StateBaseline();
        var first = new byte[17000];
        var second = new byte[10240];
        new System.Random(42).NextBytes(first);
        new System.Random(47).NextBytes(second);
        var late = server.Prepare(first, true);
        var flags = server.Prepare(second, true);
        client.Received(flags, second);
        Assert.That(server.Prefix(flags).Length, Is.Zero);
        Assert.That(client.Advertise(out var mask));
        server.Confirm(mask, 0, null);
        var prior = server.Prepare(first, false);
        Assert.That(prior, Is.EqualTo(2));
        client.Received(late, first);
        Assert.That(client.Advertise(out mask));
        server.Confirm(mask, 0, null);
        var current = server.Prepare(second, false);
        Assert.That(current, Is.EqualTo(3));
        Assert.That(client.Prefix(current).SequenceEqual(server.Prefix(current)));
        Assert.That(client.Prefix(prior).SequenceEqual(server.Prefix(prior)));
        Assert.Throws<InvalidDataException>(() => new StateBaseline().Prefix(prior));

        using var context = new ZStdCompressionContext();
        var compressed = new byte[ZStd.CompressBound(second.Length)];
        var decoded = new byte[second.Length];
        var size = context.CompressWithPrefix(compressed, second, server.Prefix(prior));
        Assert.That(size, Is.LessThan(100));
        ZStdCompressionContext.DecompressWithPrefix(decoded, compressed.AsSpan(0, size), client.Prefix(prior));
        Assert.That(decoded, Is.EqualTo(second));
        Assert.That(context.Compress2(compressed, second), Is.GreaterThan(10000));
        for (var i = 2; i < 8; i++)
        {
            var seed = server.Prepare(first, true);
            client.Received(seed, first);
            Assert.That(client.Advertise(out mask));
            server.Confirm(mask, 0, null);
        }

        var full = server.Prepare(second, false);
        Assert.That(full, Is.EqualTo(255));
        size = server.Compress(context, compressed, second, full);
        Assert.That(size, Is.LessThan(100));
        ZStdCompressionContext.DecompressWithPrefix(decoded, compressed.AsSpan(0, size), client.Prefix(full));
        Assert.That(decoded, Is.EqualTo(second));
        Assert.That(context.Compress2(compressed, second), Is.GreaterThan(10000));
        Assert.That(client.Prefix(prior).SequenceEqual(server.Prefix(prior)));
    }

    [Test]
    public void TemplateVersionAndExceptions()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)1);
        writer.Write("Cable");
        writer.Write((ushort)1);
        writer.Write(-Math.PI / 2);
        writer.Write(1UL << 15);
        var catalog = PvsTemplates.Read(stream.ToArray())!;
        var connection = new StateBaseline();
        connection.Confirm(0, catalog.Version + 1, catalog);
        Assert.That(connection.Templates, Is.Null);
        connection.Confirm(0, catalog.Version, catalog);
        Assert.That(connection.Templates, Is.SameAs(catalog));
        Assert.That(PvsTemplates.Read(stream.ToArray()[..^1]), Is.Null);

        var position = new Vector2(-8.5f, 9.5f);
        var tick = new GameTick(42);
        var metadata = new MetaDataComponentState(null, null, "Cable", null);
        var transform = new TransformComponentState(position, -Math.PI / 2, new NetEntity(573), true, true);
        var changes = new List<ComponentChange> { new(14, transform, tick), new(21, null, tick), new(4, metadata, tick - 1) };
        var entity = new EntityState(new NetEntity(31), changes, tick);
        var state = new GameState(tick - 1, tick, 4, new[] { entity }, Array.Empty<SessionState>(), Array.Empty<NetEntity>());
        transform.Anchored = false;
        Assert.That(catalog.Pack(state), Is.False);
        transform.Anchored = true;
        transform.LocalPosition += Vector2.One;
        Assert.That(catalog.Pack(state), Is.False);
        transform.LocalPosition = position;
        metadata.PauseTime = TimeSpan.Zero;
        Assert.That(catalog.Pack(state), Is.False);
        metadata.PauseTime = null;
        Assert.That(catalog.Pack(state));
        catalog.Expand(state);
        var restored = (TransformComponentState)changes[0].State!;
        Assert.That(restored.LocalPosition, Is.EqualTo(position));
        Assert.That(restored.Rotation.Theta, Is.EqualTo(transform.Rotation.Theta));
        Assert.That(restored.ParentID, Is.EqualTo(transform.ParentID));
        Assert.That(restored.NoLocalRotation && restored.Anchored);
        Assert.That(changes[0].NetID, Is.EqualTo(14));
        Assert.That(changes[0].LastModifiedTick, Is.EqualTo(tick));
        Assert.That(changes[1].State, Is.Null);
        Assert.That(changes[2].LastModifiedTick, Is.EqualTo(tick - 1));
        Assert.That(((MetaDataComponentState)changes[2].State!).PrototypeId, Is.EqualTo("Cable"));
    }
}
// Mono End
