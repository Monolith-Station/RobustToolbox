// Mono Start
using System.IO;
using System.Numerics;
using NUnit.Framework;
using Robust.Client.GameStates;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Serialization;
using Robust.Shared.Network.Messages;
using Robust.Shared.Timing;
using Robust.UnitTesting;
using Is = Robust.UnitTesting.Is;

namespace Robust.Server.IntegrationTests.GameStates;

public sealed class EntryDeliveryTest : RobustIntegrationTest
{
    [TestCase(16, 3, 50, true)]
    [TestCase(16, 1, 50, false)]
    [TestCase(16, 3, 15, false)]
    [TestCase(0, 3, 50, false)]
    [TestCase(16, 11, 50, false)]
    public async Task DelayedEntry(int threshold, int delay, int count, bool reliable)
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);
        var pvs = server.System<PvsSystem>();
        var session = server.PlayerMan.Sessions.First();
        EntityUid map = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, false);
            server.CfgMan.SetCVar("net.pvs_reliable_entry_threshold", threshold);
            map = server.System<SharedMapSystem>().CreateMap();
            var player = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(map, default));
            server.PlayerMan.SetAttachedEntity(session, player);
            server.PlayerMan.JoinGame(session);
        });
        await RunTicksSync(server, client, 20);
        await server.WaitRunTicks(delay + 1);
        var data = pvs.PlayerData[session];
        var tick = server.Timing.CurTick;
        var ack = tick - (uint) delay;
        var entities = new EntityUid[count];
        await server.WaitPost(() =>
        {
            pvs.OnClientAck(session, ack);
            for (var i = 0; i < count; i++)
                entities[i] = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(map, new Vector2(i / 10f, i % 5)));
        });
        await server.WaitRunTicks(1);
        Assert.That(data.Budget.EnterCount, Is.EqualTo(count));
        Assert.That(data.LastReceivedAck, Is.EqualTo(reliable ? tick : ack));
        Assert.That(data.LastClientAck, Is.EqualTo(ack));
        await server.WaitRunTicks(1);
        Assert.That(data.Budget.EnteringSent, Is.EqualTo(reliable ? 0 : count));
        if (delay == 1)
        {
            await server.WaitRunTicks(4);
            Assert.That(data.Budget.EnterCount, Is.Zero);
            Assert.That(data.DeliveryHint, Is.EqualTo(MsgState.DeliveryHint.Recovery));
            var recovery = server.Timing.CurTick - 1;
            Assert.That(data.LastReceivedAck, Is.EqualTo(recovery));
            await server.WaitPost(() =>
            {
                for (var i = 0; i < count; i++)
                    server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(map, new Vector2(i / 10f, i % 5)));
            });
            await server.WaitRunTicks(8);
            Assert.That(data.LastReceivedAck, Is.EqualTo(recovery));
            Assert.That(data.Budget.EnteringSent, Is.EqualTo(count));
        }
        await RunTicksSync(server, client, 20);
        Assert.That(data.LastClientAck, Is.GreaterThan(tick));
        if (!reliable)
            return;

        await server.WaitRunTicks(4);
        var update = server.Timing.CurTick;
        await server.WaitPost(() =>
        {
            pvs.OnClientAck(session, update - 3);
            var transforms = server.System<SharedTransformSystem>();
            for (var i = 0; i < count; i++)
                transforms.SetLocalPosition(entities[i], new Vector2(i / 10f + 1, i % 5 + 0.375f));
        });
        await server.WaitRunTicks(1);
        Assert.That(data.Budget.EnteringSent, Is.Zero);
        Assert.That(data.DeliveryHint, Is.EqualTo(MsgState.DeliveryHint.Sparse));
        Assert.That(data.LastReceivedAck, Is.EqualTo(update));
        await server.WaitRunTicks(1);
        Assert.That(data.DeliveryHint, Is.EqualTo(MsgState.DeliveryHint.Default));
        Assert.That(data.EmptyState, Is.Not.Null);
    }

    [Test]
    public async Task ChunkActivationPreservesInstanceAndChanges()
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);
        using var blob = new MemoryStream();
        using var writer = new BinaryWriter(blob);
        writer.Write((byte)1);
        writer.Write("Panel");
        writer.Write((ushort)1);
        writer.Write(0d);
        writer.Write(1UL << 63);
        var templates = PvsTemplates.Read(blob.ToArray())!;
        var tick = new GameTick(17);
        var states = new List<EntityState>();
        foreach (var parent in new[] { 41, 43 })
        {
            var changes = new List<ComponentChange>
            {
                new(1, new MetaDataComponentState(null, null, "Panel", null), tick - 1),
                new(2, new TransformComponentState(new Vector2(-0.5f), 0d, new NetEntity(parent), false, true), tick),
                new(3, null, tick),
            };
            states.Add(new EntityState(new NetEntity(parent + 1), changes, tick, [1, 2, 3]));
        }

        var state = new GameState(tick - 2, tick, 0, states, Array.Empty<SessionState>(), new[] { new NetEntity(77) });
        Assert.That(templates.Pack(state));
        using var stream = new MemoryStream();
        server.ResolveDependency<IRobustSerializer>().SerializeDirect(stream, state);
        stream.Position = 0;
        client.ResolveDependency<IRobustSerializer>().DeserializeDirect(stream, out GameState received);
        templates.Expand(received);
        Assert.That(received.EntityDeletions.Value.Single(), Is.EqualTo(new NetEntity(77)));
        foreach (var entity in received.EntityStates.Value)
        {
            var changes = entity.ComponentChanges.Value.ToArray();
            Assert.That(((MetaDataComponentState)changes[0].State!).PrototypeId, Is.EqualTo("Panel"));
            var transform = (TransformComponentState)changes[1].State!;
            Assert.That(transform.ParentID.Id, Is.EqualTo(entity.NetEntity.Id - 1));
            Assert.That(transform.LocalPosition, Is.EqualTo(new Vector2(-0.5f)));
            Assert.That(changes[2].NetID, Is.EqualTo(3));
            Assert.That(entity.NetComponents, Is.EquivalentTo(new ushort[] { 1, 2, 3 }));
        }
    }

    [Test]
    public async Task LeaveDeltaPreservesOrderAndGroups()
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);
        var message = new MsgStateLeavePvs
        {
            Tick = new GameTick(123456),
            Entities = Enumerable.Range(40000, 500).Select(i => new NetEntity(i)).ToList(),
            ChunkEntities = [new NetEntity(140000), new NetEntity(77000), new NetEntity(16999999)]
        };
        MsgStateLeavePvs? received = null;
        var states = client.ResolveDependency<IClientGameStateManager>();
        await client.WaitPost(() => states.PvsLeave += OnLeave);
        await server.WaitPost(() => server.NetMan.ServerSendMessage(message, server.PlayerMan.Sessions.First().Channel));
        await client.WaitRunTicks(1);
        await client.WaitPost(() => states.PvsLeave -= OnLeave);
        Assert.That(received, Is.Not.Null);
        Assert.That(received!.Tick, Is.EqualTo(message.Tick));
        Assert.That(received.Entities, Is.EqualTo(message.Entities));
        Assert.That(received.ChunkEntities, Is.EqualTo(message.ChunkEntities));

        void OnLeave(MsgStateLeavePvs packet) => received = packet;
    }
}
// Mono End
