// Mono Start
using System.Numerics;
using NUnit.Framework;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.UnitTesting;
using Is = Robust.UnitTesting.Is;

namespace Robust.Server.IntegrationTests.Physics;

public sealed class RunOverTest : RobustIntegrationTest
{
    private const float Dt = 1f / 60;

    private static EntityUid Spawn(IEntityManager em, EntityUid parent, Vector2 position, IPhysShape shape, BodyType type, bool hard = true)
    {
        var uid = em.SpawnAttachedTo(null, new EntityCoordinates(parent, position));
        var physics = em.System<SharedPhysicsSystem>();
        em.AddComponent<PhysicsComponent>(uid);
        physics.SetBodyType(uid, type);
        Assert.That(em.System<FixtureSystem>().TryCreateFixture(uid, shape, "body", hard: hard, collisionLayer: 1, collisionMask: 1));
        physics.SetCanCollide(uid, true);
        return uid;
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public async Task PassThrough(int exclusion)
    {
        var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(CVars.NetTickrate, 60);
            var em = server.EntMan;
            var maps = server.System<SharedMapSystem>();
            var map = maps.CreateMap(out var id);
            var physics = server.System<SharedPhysicsSystem>();
            var ship = maps.CreateGridEntity(id);
            maps.SetTile(ship, Vector2i.Zero, new Tile(1));
            physics.SetBodyType(ship, BodyType.Dynamic);
            var box = new PolygonShape();
            box.SetAsBox(0.49f, 0.49f);
            var wall = Spawn(em, ship, new Vector2(0.5f), box, BodyType.Static, exclusion != 0);
            if (exclusion == 1)
                server.System<HullFilterTestSystem>().Ignored = wall;
            else if (exclusion == 2)
                physics.SetCanCollide(wall, false);
            var start = new Vector2(3, 0.5f);
            var player = Spawn(em, map, start, new PhysShapeCircle(0.35f), BodyType.KinematicController);
            physics.SetLinearVelocity(ship, new Vector2(300, 0));
            physics.Update(Dt);
            Assert.That(server.System<SharedTransformSystem>().GetWorldPosition(player), Is.EqualTo(start));
            Assert.That(em.GetComponent<PhysicsComponent>(player).LinearVelocity, Is.EqualTo(Vector2.Zero));
        });
    }

    [Test]
    public async Task OverhangBehindFilteredFixtures()
    {
        var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(CVars.NetTickrate, 60);
            var em = server.EntMan;
            var maps = server.System<SharedMapSystem>();
            var map = maps.CreateMap(out var id);
            var physics = server.System<SharedPhysicsSystem>();
            var ship = maps.CreateGridEntity(id);
            maps.SetTile(ship, Vector2i.Zero, new Tile(1));
            physics.SetBodyType(ship, BodyType.Dynamic);
            var center = new Vector2(0.5f);
            var wall = new PolygonShape();
            wall.SetAsBox(0.49f, 2f);
            var target = Spawn(em, ship, center, wall, BodyType.Static);
            var ignored = Spawn(em, ship, center, new PhysShapeCircle(0.1f), BodyType.Static);
            server.System<HullFilterTestSystem>().Ignored = ignored;
            for (var i = 0; i < 14; i++)
            {
                var panel = new PolygonShape();
                panel.SetAsBox(0.6f + i * 0.1f, 2f);
                Assert.That(server.System<FixtureSystem>().TryCreateFixture(ignored, panel, $"panel{i}", hard: true,
                    collisionLayer: 1, collisionMask: 1));
            }
            var player = Spawn(em, map, new Vector2(3.5f, 2), new PhysShapeCircle(0.35f), BodyType.KinematicController);
            physics.SetLinearVelocity(ship, new Vector2(300, 0));
            physics.Update(Dt);
            var xf = server.System<SharedTransformSystem>();
            Assert.That(xf.GetWorldPosition(player).X - xf.GetWorldPosition(target).X, Is.InRange(0.83f, 0.86f));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task LaunchedIntoStation(bool stationary)
    {
        var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(CVars.NetTickrate, 60);
            var em = server.EntMan;
            var maps = server.System<SharedMapSystem>();
            var map = maps.CreateMap(out var id);
            var physics = server.System<SharedPhysicsSystem>();
            var ship = maps.CreateGridEntity(id);
            maps.SetTile(ship, Vector2i.Zero, new Tile(1));
            physics.SetBodyType(ship, stationary ? BodyType.Static : BodyType.Dynamic);
            var box = new PolygonShape();
            box.SetAsBox(0.49f, 0.49f);
            Spawn(em, ship, new Vector2(0.5f), box, BodyType.Static);
            if (!stationary)
                physics.SetAwake((ship, em.GetComponent<PhysicsComponent>(ship)), false);
            var player = Spawn(em, map, new Vector2(-2, 0.5f), new PhysShapeCircle(0.35f), BodyType.KinematicController);
            physics.SetLinearVelocity(player, new Vector2(300, 0));
            physics.Update(Dt);
            Assert.That(server.Transform(player).LocalPosition.X, Is.InRange(-0.36f, -0.33f));
            Assert.That(em.GetComponent<PhysicsComponent>(player).LinearVelocity.X, Is.EqualTo(0).Within(0.01f));
            Assert.That(server.Transform(player).ParentUid, Is.EqualTo(map));
        });
    }

    [Test]
    public async Task DeckBeforeWall()
    {
        var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(CVars.NetTickrate, 60);
            var em = server.EntMan;
            var maps = server.System<SharedMapSystem>();
            var map = maps.CreateMap(out var id);
            var physics = server.System<SharedPhysicsSystem>();
            var xf = server.System<SharedTransformSystem>();
            var ship = maps.CreateGridEntity(id);
            for (var x = 0; x < 6; x++)
                maps.SetTile(ship, new Vector2i(x, 0), new Tile(1));
            physics.SetBodyType(ship, BodyType.Dynamic);
            physics.SetLinearDamping(ship, em.GetComponent<PhysicsComponent>(ship), 0);
            var box = new PolygonShape();
            box.SetAsBox(0.49f, 0.49f);
            var wall = Spawn(em, ship, new Vector2(3.5f, 0.5f), box, BodyType.Static);
            var player = Spawn(em, map, new Vector2(7.5f, 0.5f), new PhysShapeCircle(0.35f), BodyType.KinematicController);
            physics.SetAwake((player, em.GetComponent<PhysicsComponent>(player)), false);
            physics.SetLinearVelocity(ship, new Vector2(120, 0));
            for (var i = 0; i < 4; i++)
            {
                physics.Update(Dt);
                Assert.That(xf.GetWorldPosition(player).X - xf.GetWorldPosition(wall).X, Is.GreaterThan(0.83f));
            }
            Assert.That(server.Transform(player).ParentUid, Is.EqualTo(ship.Owner));
            Assert.That(server.Transform(player).LocalPosition.X, Is.InRange(4.33f, 4.36f));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task TurningWall(bool miss)
    {
        var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(CVars.NetTickrate, 60);
            var em = server.EntMan;
            var maps = server.System<SharedMapSystem>();
            var map = maps.CreateMap(out var id);
            var physics = server.System<SharedPhysicsSystem>();
            var xf = server.System<SharedTransformSystem>();
            var ship = maps.CreateGridEntity(id);
            for (var x = 0; x < 32; x++)
                maps.SetTile(ship, new Vector2i(x, 0), new Tile(1));
            physics.SetBodyType(ship, BodyType.Dynamic);
            physics.SetFixedRotation(ship, false);
            var body = em.GetComponent<PhysicsComponent>(ship);
            physics.SetAngularDamping(ship, body, 0);
            var wall = new PolygonShape();
            wall.SetAsBox(0.49f, 0.49f);
            Spawn(em, ship, new Vector2(31.5f, 0.5f), wall, BodyType.Static);
            var angle = new Angle(-0.12);
            xf.SetLocalPositionRotation(ship, body.LocalCenter - angle.RotateVec(body.LocalCenter), angle);
            var start = new Vector2(miss ? 32.4f : 31.5f, 0.5f);
            var player = Spawn(em, map, start, new PhysShapeCircle(0.35f), BodyType.KinematicController);
            var controller = em.GetComponent<PhysicsComponent>(player);
            physics.SetAwake((player, controller), false);
            physics.SetAngularVelocity(ship, 14.4f);
            physics.Update(Dt);
            if (miss)
            {
                Assert.That(xf.GetWorldPosition(player), Is.EqualTo(start));
                Assert.That(controller.LinearVelocity, Is.EqualTo(Vector2.Zero));
                return;
            }
            var local = Transform.MulT(physics.GetPhysicsTransform(ship), xf.GetWorldPosition(player));
            Assert.That(local.Y, Is.GreaterThan(1.33f));
            Assert.That(controller.LinearVelocity.Y, Is.InRange(210, 240));
            Assert.That(server.Transform(player).ParentUid, Is.EqualTo(map));
        });
    }

    [TestCase(300, 0, 0, false)]
    [TestCase(300, -18, 6, false)]
    [TestCase(180, 0, 0, false)]
    [TestCase(130, 0, 0, false)]
    [TestCase(300, -18, 0, true)]
    public async Task ShipOvertakesController(int speed, int thrust, int sideways, bool miss)
    {
        var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(CVars.NetTickrate, 60);
            var em = server.EntMan;
            var maps = server.System<SharedMapSystem>();
            var map = maps.CreateMap(out var id);
            var physics = server.System<SharedPhysicsSystem>();
            var xf = server.System<SharedTransformSystem>();
            var ship = maps.CreateGridEntity(id);
            for (var x = 0; x < 4; x++)
                maps.SetTile(ship, new Vector2i(x, 0), new Tile(1));
            physics.SetBodyType(ship, BodyType.Dynamic);
            var body = em.GetComponent<PhysicsComponent>(ship);
            physics.SetLinearDamping(ship, body, 0);
            var wall = new PolygonShape();
            wall.SetAsBox(0.49f, 0.49f);
            var target = Spawn(em, ship, new Vector2(3.5f, 0.5f), wall, BodyType.Static);
            var start = new Vector2(6.5f, miss ? 1.38f : 0.5f);
            var player = Spawn(em, map, start, new PhysShapeCircle(0.35f), BodyType.KinematicController);
            var controller = em.GetComponent<PhysicsComponent>(player);
            physics.SetFixedRotation(player, true);
            if (thrust == 0)
                physics.SetAwake((player, controller), false);
            else
                physics.SetLinearVelocity(player, new Vector2(thrust, sideways));
            physics.SetLinearVelocity(ship, new Vector2(speed, 0));
            physics.Update(Dt);
            var end = xf.GetWorldPosition(player);
            Assert.That(body.LinearVelocity.X, Is.EqualTo(speed).Within(0.01f));
            if (miss)
            {
                Assert.That(end.X, Is.EqualTo(start.X + Dt * thrust).Within(0.001f));
                Assert.That(controller.LinearVelocity.X, Is.EqualTo(thrust).Within(0.001f));
                return;
            }
            Assert.That(end.X - xf.GetWorldPosition(target).X, Is.InRange(0.83f, 0.86f));
            Assert.That(end.Y, Is.EqualTo(start.Y + Dt * sideways).Within(0.01f));
            Assert.That(server.Transform(player).ParentUid, Is.EqualTo(map));
            Assert.That(controller.Awake, Is.True);
            Assert.That(controller.LinearVelocity.X, Is.EqualTo(speed).Within(0.02f));
            Assert.That(controller.LinearVelocity.Y, Is.EqualTo(sideways).Within(0.02f));
            physics.Update(Dt);
            Assert.That(physics.GetTouchingContacts((target, em.GetComponent<FixturesComponent>(target))), Is.EqualTo(1));
            Assert.That(xf.GetWorldPosition(player).X - xf.GetWorldPosition(target).X, Is.InRange(0.83f, 0.86f));
            physics.SetLinearVelocity(ship, Vector2.Zero);
            physics.SetLinearVelocity(player, new Vector2(6, 0));
            for (var i = 0; i < 4; i++)
                physics.Update(Dt);
            Assert.That(xf.GetWorldPosition(player).X - xf.GetWorldPosition(target).X, Is.GreaterThan(1.2f));
        });
    }
}
// Mono End
