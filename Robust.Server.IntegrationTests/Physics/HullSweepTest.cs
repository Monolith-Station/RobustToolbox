// Mono Start
using System.Numerics;
using NUnit.Framework;
using Robust.Server.Physics;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Events;
using Robust.Shared.Physics.Systems;
using Robust.UnitTesting;
using Is = Robust.UnitTesting.Is;

namespace Robust.Server.IntegrationTests.Physics;

public sealed class HullSweepTest : RobustIntegrationTest
{
    private const float Dt = 1f / 60;

    private static Entity<MapGridComponent> Ship(IEntityManager em, MapId id, Vector2 position, int length = 1)
    {
        var maps = em.System<SharedMapSystem>();
        var physics = em.System<SharedPhysicsSystem>();
        var ship = maps.CreateGridEntity(id);
        for (var i = 0; i < length; i++)
            maps.SetTile(ship, new Vector2i(i, 0), new Tile(1));
        physics.SetBodyType(ship, BodyType.Dynamic);
        var body = em.GetComponent<PhysicsComponent>(ship);
        physics.SetFixedRotation(ship, false);
        physics.SetLinearDamping(ship, body, 0);
        physics.SetAngularDamping(ship, body, 0);
        em.System<SharedTransformSystem>().SetLocalPosition(ship, position);
        return ship;
    }

    [TestCase(false, false, false)]
    [TestCase(true, false, false)]
    [TestCase(true, true, false)]
    [TestCase(true, false, true)]
    public async Task Crossing(bool moving, bool miss, bool masked)
    {
        var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(CVars.NetTickrate, 60);
            var em = server.EntMan;
            var physics = server.System<SharedPhysicsSystem>();
            var transforms = server.System<SharedTransformSystem>();
            server.System<SharedMapSystem>().CreateMap(out var id);
            var ship = Ship(em, id, new Vector2(-3, 0));
            var target = Ship(em, id, new Vector2(moving ? 3 : 0, miss ? 1.1f : 0));
            var body = em.GetComponent<PhysicsComponent>(ship);
            var other = em.GetComponent<PhysicsComponent>(target);
            if (masked)
                Assert.That(server.System<GridContactSystem>().Enable(target, static (_, _, _, mask) => mask.Clear()));
            if (moving)
                physics.SetLinearVelocity(target, new Vector2(-300, 0));
            else
                physics.SetBodyType(target, BodyType.Static);
            physics.SetLinearVelocity(ship, new Vector2(-60, 0));
            physics.ApplyForce(ship, new Vector2(360 * body.Mass / Dt, 0));
            var starts = 0;
            server.System<GridContactTestSystem>().OnStart = uid => { if (uid == ship.Owner) starts++; };
            physics.Update(Dt);
            var x = transforms.GetWorldPosition(ship).X;
            var y = transforms.GetWorldPosition(target).X;
            if (miss || masked)
            {
                Assert.That(x, Is.EqualTo(2).Within(0.01f));
                Assert.That(y, Is.EqualTo(-2).Within(0.01f));
                physics.Update(Dt);
                Assert.That(starts, Is.Zero);
                return;
            }
            Assert.That(y - x, Is.InRange(0.97f, 1.01f));
            physics.Update(Dt);
            Assert.That(starts, Is.EqualTo(1));
            Assert.That(body.LinearVelocity.X - other.LinearVelocity.X, Is.LessThan(1f));
            Assert.That(transforms.GetWorldPosition(ship).X, Is.LessThan(transforms.GetWorldPosition(target).X));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task EarliestAllowedHit(bool ignoreFirst)
    {
        var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(CVars.NetTickrate, 60);
            var em = server.EntMan;
            var physics = server.System<SharedPhysicsSystem>();
            var transforms = server.System<SharedTransformSystem>();
            server.System<SharedMapSystem>().CreateMap(out var id);
            var ship = Ship(em, id, Vector2.Zero);
            var far = Ship(em, id, new Vector2(4, 0));
            var near = Ship(em, id, new Vector2(2, 0));
            physics.SetBodyType(far, BodyType.Static);
            physics.SetBodyType(near, BodyType.Static);
            if (ignoreFirst)
                server.System<HullFilterTestSystem>().Ignored = near;
            physics.SetLinearVelocity(ship, new Vector2(360, 0));
            physics.Update(Dt);
            Assert.That(transforms.GetWorldPosition(ship).X, Is.EqualTo(ignoreFirst ? 3 : 1).Within(0.02f));
            physics.Update(Dt);
            Assert.That(em.GetComponent<PhysicsComponent>(ship).LinearVelocity.X, Is.LessThan(1));
        });
    }

    [Test]
    public async Task DockedPairAndPassingShip()
    {
        var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(CVars.NetTickrate, 60);
            var em = server.EntMan;
            var physics = server.System<SharedPhysicsSystem>();
            var transforms = server.System<SharedTransformSystem>();
            server.System<SharedMapSystem>().CreateMap(out var id);
            var ship = Ship(em, id, Vector2.Zero);
            var docked = Ship(em, id, new Vector2(0, 2));
            var passing = Ship(em, id, new Vector2(0, -0.995f));
            var station = Ship(em, id, new Vector2(3, 0.1f));
            physics.SetBodyType(station, BodyType.Static);
            var weld = server.System<SharedJointSystem>().CreateWeldJoint(ship, docked);
            weld.LocalAnchorA = new Vector2(0.5f, 1.5f);
            weld.LocalAnchorB = new Vector2(0.5f, -0.5f);
            foreach (var grid in new[] { ship, docked, passing })
                physics.SetLinearVelocity(grid, new Vector2(300, 0));
            var starts = 0;
            server.System<GridContactTestSystem>().OnStart = uid => { if (uid == passing.Owner) starts++; };
            physics.Update(Dt);
            Assert.That(starts, Is.EqualTo(1));
            Assert.That(transforms.GetWorldPosition(ship).X, Is.EqualTo(2).Within(0.02f));
            Assert.That(transforms.GetWorldPosition(docked).X, Is.EqualTo(2).Within(0.02f));
            Assert.That(transforms.GetWorldPosition(passing).X, Is.EqualTo(5).Within(0.02f));
        });
    }

    [TestCase(10)]
    [TestCase(20)]
    [TestCase(60)]
    public async Task OpposingTurns(int tickrate)
    {
        var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(CVars.NetTickrate, tickrate);
            var em = server.EntMan;
            var physics = server.System<SharedPhysicsSystem>();
            var transforms = server.System<SharedTransformSystem>();
            server.System<SharedMapSystem>().CreateMap(out var id);
            var a = Ship(em, id, new Vector2(-4, 0));
            var b = Ship(em, id, new Vector2(4, 0));
            var left = em.GetComponent<PhysicsComponent>(a);
            var right = em.GetComponent<PhysicsComponent>(b);
            physics.SetAngularVelocity(a, -10);
            physics.SetAngularVelocity(b, 9);
            physics.SetLinearVelocity(a, new Vector2(180, 0));
            physics.SetLinearVelocity(b, new Vector2(-270, 0));
            var starts = 0;
            server.System<GridContactTestSystem>().OnStart = uid => { if (uid == a.Owner) starts++; };
            for (var i = 0; i < tickrate / 5; i++)
            {
                physics.Update(1f / tickrate);
                var centerA = Transform.Mul(physics.GetPhysicsTransform(a), left.LocalCenter);
                var centerB = Transform.Mul(physics.GetPhysicsTransform(b), right.LocalCenter);
                Assert.That(centerB.X - centerA.X, Is.GreaterThan(0.9f));
                Assert.That(left.LinearVelocity.X + right.LinearVelocity.X, Is.EqualTo(-90).Within(0.001f));
            }
            Assert.That(starts, Is.Positive);
            Assert.That(left.LinearVelocity.X - right.LinearVelocity.X, Is.LessThan(40));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RotatingBow(bool miss)
    {
        var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(CVars.NetTickrate, 60);
            var em = server.EntMan;
            var physics = server.System<SharedPhysicsSystem>();
            var transforms = server.System<SharedTransformSystem>();
            server.System<SharedMapSystem>().CreateMap(out var id);
            var ship = Ship(em, id, Vector2.Zero, 32);
            var body = em.GetComponent<PhysicsComponent>(ship);
            var start = new Angle(-0.12);
            transforms.SetLocalRotation(ship, start);
            transforms.SetLocalPosition(ship, body.LocalCenter - start.RotateVec(body.LocalCenter));
            var target = Ship(em, id, new Vector2(miss ? 33 : 30, 0));
            physics.SetBodyType(target, BodyType.Static);
            physics.SetAngularVelocity(ship, 14.4f);
            var starts = 0;
            server.System<GridContactTestSystem>().OnStart = uid => { if (uid == ship.Owner) starts++; };
            physics.Update(Dt);
            var angle = transforms.GetWorldRotation(ship).Reduced().Theta;
            if (miss)
                Assert.That(angle, Is.EqualTo(0.12).Within(0.002));
            else
                Assert.That(angle, Is.InRange(-0.09, -0.05));
            physics.Update(Dt);
            Assert.That(starts, Is.EqualTo(miss ? 0 : 1));
            if (!miss)
                Assert.That(body.AngularVelocity, Is.LessThan(14f));
        });
    }
}

public sealed partial class HullFilterTestSystem : EntitySystem
{
    public EntityUid Ignored;

    public override void Initialize()
    {
        SubscribeLocalEvent<PhysicsComponent, PreventCollideEvent>(OnPrevent);
    }

    private void OnPrevent(EntityUid uid, PhysicsComponent physics, ref PreventCollideEvent args)
    {
        if (uid == Ignored)
            args.Cancelled = true;
    }
}
// Mono End
