// Mono Start
using System.Numerics;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Timing;
using Robust.UnitTesting;
using Is = Robust.UnitTesting.Is;

namespace Robust.Server.IntegrationTests.GameStates;

public sealed class PhysicsVelocityStateTest : RobustIntegrationTest
{
    [Test]
    public async Task SleepClearsUnchangedVelocityOnClient()
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;
        var maps = server.System<SharedMapSystem>();
        var physics = server.System<SharedPhysicsSystem>();
        await RunTicksSync(server, client, 10);
        var session = server.PlayerMan.Sessions.First();
        EntityUid grid = default;
        PhysicsComponent body = default!;
        await server.WaitPost(() =>
        {
            var map = maps.CreateMap(out var mapId);
            var player = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(map, new Vector2(-3, 0)));
            server.PlayerMan.SetAttachedEntity(session, player);
            server.PlayerMan.JoinGame(session);
            var entity = maps.CreateGridEntity(mapId);
            grid = entity.Owner;
            body = server.EntMan.GetComponent<PhysicsComponent>(grid);
            physics.SetBodyType(grid, BodyType.Dynamic, body: body);
            physics.SetLinearDamping(grid, body, 0f);
            physics.SetAngularDamping(grid, body, 0f);
            maps.SetTile(entity, Vector2i.Zero, new Tile(1));
        });
        await RunTicksSync(server, client, 15);
        await server.WaitAssertion(() =>
        {
            Assert.That(physics.SetLinearVelocity(grid, Vector2.UnitX, body: body), Is.True);
            Assert.That(physics.SetAngularVelocity(grid, 1, body: body), Is.True);
        });
        await RunTicksSync(server, client, 10);
        var remote = client.EntMan.GetEntity(server.EntMan.GetNetEntity(grid));
        var replica = client.EntMan.GetComponent<PhysicsComponent>(remote);
        Assert.That(replica.LinearVelocity, Is.EqualTo(Vector2.UnitX));
        Assert.That(replica.AngularVelocity, Is.EqualTo(1f));
        await server.WaitPost(() => physics.SetAwake(grid, body, false));
        await RunTicksSync(server, client, 10);
        Assert.That(replica.LinearVelocity, Is.EqualTo(Vector2.Zero));
        Assert.That(replica.AngularVelocity, Is.Zero);
    }

    [TestCase(true, false, false)]
    [TestCase(false, true, false)]
    [TestCase(true, true, true)]
    public async Task SolvedVelocityUsesFieldDeltas(bool linear, bool angular, bool changeDamping)
    {
        var server = StartServer();
        await server.WaitIdleAsync();
        var ents = server.EntMan;
        var maps = server.System<SharedMapSystem>();
        var physics = server.System<SharedPhysicsSystem>();
        EntityUid grid = default;
        PhysicsComponent body = default!;
        await server.WaitPost(() =>
        {
            maps.CreateMap(out var mapId);
            var entity = maps.CreateGridEntity(mapId);
            grid = entity.Owner;
            body = ents.GetComponent<PhysicsComponent>(grid);
            physics.SetSleepingAllowed(grid, body, false);
            physics.SetBodyType(grid, BodyType.Dynamic, body: body);
            physics.SetLinearDamping(grid, body, 0.5f);
            physics.SetAngularDamping(grid, body, 0.5f);
            maps.SetTile(entity, Vector2i.Zero, new Tile(1));
            if (linear)
                physics.SetLinearVelocity(grid, Vector2.UnitX, body: body);
            if (angular)
                physics.SetAngularVelocity(grid, 1, body: body);
        });
        await server.WaitRunTicks(3);

        await server.WaitAssertion(() =>
        {
            var from = server.Timing.CurTick - 1;
            var full = ents.GetComponentState(ents.EventBus, body, null, GameTick.Zero);
            Assert.That(full, Is.TypeOf<PhysicsComponentState>());
            if (changeDamping)
                physics.SetLinearDamping(grid, body, 0.25f);
            physics.Step(1f / 60, false);

            var state = ents.GetComponentState(ents.EventBus, body, null, from);
            Assert.That(state, Is.TypeOf<PhysicsComponentDeltaState>());
            var delta = (PhysicsComponentDeltaState) state!;
            var fields = 0UL;
            if (linear)
                fields |= 1UL << PhysicsComponentDeltaState.LinearVelocityIndex;
            if (angular)
                fields |= 1UL << PhysicsComponentDeltaState.AngularVelocityIndex;
            if (changeDamping)
                fields |= 1UL << PhysicsComponentDeltaState.LinearDampingIndex;
            Assert.That(delta.ChangedFields, Is.EqualTo(fields));

            var applied = delta.CreateNewFullState((PhysicsComponentState) full!);
            Assert.That(applied.LinearVelocity, Is.EqualTo(body.LinearVelocity));
            Assert.That(applied.AngularVelocity, Is.EqualTo(body.AngularVelocity));
            Assert.That(applied.LinearDamping, Is.EqualTo(body.LinearDamping));
            ents.Dirty(grid, body);
            Assert.That(ents.GetComponentState(ents.EventBus, body, null, from), Is.TypeOf<PhysicsComponentState>());
        });
    }
}
// Mono End
