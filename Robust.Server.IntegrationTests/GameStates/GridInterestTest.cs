// Mono Start
using System.Numerics;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Player;
using Robust.UnitTesting;
using Is = Robust.UnitTesting.Is;

namespace Robust.Server.IntegrationTests.GameStates;

public sealed class GridInterestTest : RobustIntegrationTest
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task EmptyGridChunksAndReentry(bool retainRoots)
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);
        var maps = server.System<SharedMapSystem>();
        var xform = server.System<SharedTransformSystem>();
        var players = server.ResolveDependency<ISharedPlayerManager>();
        var em = server.EntMan;
        var cm = client.EntMan;
        Entity<MapGridComponent> grid = default;
        NetEntity net = default;
        NetEntity child = default;
        EntityUid player = default;
        EntityUid map = default;
        var near = new Vector2(2, 3);
        var far = new Vector2(500, 500);
        var tile = new Tile(1);
        var removed = new Vector2i(48, 0);
        await server.WaitPost(() =>
        {
            server.ResolveDependency<IConfigurationManager>().SetCVar(CVars.NetPVS, true);
            server.System<PvsOverrideSystem>().CullGrids = true;
            server.System<PvsOverrideSystem>().RetainGridRoots = retainRoots;
            map = maps.CreateMap(out var id);
            grid = maps.CreateGridEntity(id);
            grid.Comp.CanSplit = false;
            for (var i = 0; i < 8; i++)
                maps.SetTile(grid, new Vector2i(i * 16, 0), tile);
            net = em.GetNetEntity(grid);
            child = em.GetNetEntity(em.SpawnAttachedTo(null, new EntityCoordinates(grid, 0.5f, 0.5f)));
            player = em.SpawnAttachedTo(null, new EntityCoordinates(map, far));
            var session = players.Sessions.First();
            server.PlayerMan.SetAttachedEntity(session, player);
            players.JoinGame(session);
        });
        await RunTicksSync(server, client, 10);
        await client.WaitAssertion(() => Assert.That(cm.TryGetEntity(net, out _), Is.False));
        await CheckChunks(!retainRoots);
        await server.WaitPost(() => xform.SetCoordinates(player, new EntityCoordinates(map, near)));
        await server.WaitRunTicks(1);
        await server.WaitAssertion(() =>
        {
            var session = players.Sessions.First();
            var roots = server.System<PvsSystem>().PlayerData[session].KnownGridRoots;
            Assert.That(roots.ContainsKey(grid), Is.EqualTo(retainRoots));
        });
        await CheckChunks(!retainRoots);
        await RunTicksSync(server, client, 10);
        await CheckChunks(true);
        await Check(8, false);
        var ack = server.Timing.CurTick - 1;
        await server.WaitAssertion(() =>
        {
            maps.SetTile(grid, Vector2i.One, tile);
            var manager = em.GetComponent<FixturesComponent>(grid);
            var state = em.GetComponentState(em.EventBus, manager, null, ack);
            Assert.That(state, Is.Not.Null);
            Assert.That(state, Is.Not.InstanceOf<IComponentDeltaState>());
        });
        await RunTicksSync(server, client, 10);
        await Check(9, false);
        await Move(far);
        await CheckDetached();
        await server.WaitPost(() => maps.SetTile(grid, removed, Tile.Empty));
        await RunTicksSync(server, client, 15);
        await server.WaitAssertion(() => Assert.That(grid.Comp!.ChunkDeletionHistory, Is.Empty));
        await Move(near);
        await Check(8, true);
        await Move(far);
        await CheckDetached();
        await Move(near);
        await Check(8, true);
        await server.WaitPost(() => em.DeleteEntity(grid));
        await RunTicksSync(server, client, 10);
        await client.WaitAssertion(() => Assert.That(cm.TryGetEntity(net, out _), Is.False));
        await server.WaitAssertion(() => Assert.That(server.System<PvsSystem>().PlayerData[players.Sessions.First()].KnownGridRoots, Is.Empty));

        async Task CheckChunks(bool expected)
        {
            await server.WaitAssertion(() =>
            {
                var session = players.Sessions.First();
                Assert.That(server.System<PvsOverrideSystem>().CanSendGridChunks(session, grid), Is.EqualTo(expected));
            });
        }

        async Task CheckDetached()
        {
            await client.WaitAssertion(() =>
            {
                var uid = cm.GetEntity(net);
                Assert.That(cm.GetComponent<TransformComponent>(uid).ParentUid.IsValid(), Is.EqualTo(retainRoots));
                Assert.That(cm.GetComponent<TransformComponent>(cm.GetEntity(child)).ParentUid, Is.EqualTo(EntityUid.Invalid));
                Assert.That(cm.GetComponent<BroadphaseComponent>(uid).SundriesTree.Contains(cm.GetEntity(child)), Is.False);
            });
        }

        async Task Move(Vector2 pos)
        {
            await server.WaitPost(() => xform.SetCoordinates(player, new EntityCoordinates(map, pos)));
            await RunTicksSync(server, client, 10);
        }

        async Task Check(int fixtures, bool deleted)
        {
            await client.WaitAssertion(() =>
            {
                var uid = cm.GetEntity(net);
                var transform = cm.GetComponent<TransformComponent>(uid);
                Assert.That(transform.ParentUid.IsValid(), Is.True);
                Assert.That(transform.Broadphase, Is.Null);
                var childUid = cm.GetEntity(child);
                Assert.That(cm.GetComponent<TransformComponent>(childUid).Broadphase?.Uid, Is.EqualTo(uid));
                Assert.That(cm.GetComponent<BroadphaseComponent>(uid).SundriesTree.Contains(childUid), Is.True);
                var hull = cm.GetComponent<MapGridComponent>(uid);
                Assert.That(client.System<SharedMapSystem>().GetTileRef(uid, hull, removed).Tile.IsEmpty, Is.EqualTo(deleted));
                Assert.That(cm.GetComponent<FixturesComponent>(uid).FixtureCount, Is.EqualTo(fixtures));
            });
        }
    }
}
// Mono End
