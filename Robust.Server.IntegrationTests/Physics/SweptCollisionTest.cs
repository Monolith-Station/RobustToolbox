// Mono Start
using System.Numerics;
using NUnit.Framework;
using Robust.Server.Physics;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Events;
using Robust.Shared.Physics.Systems;
using Robust.UnitTesting;
using Is = Robust.UnitTesting.Is;

namespace Robust.Server.IntegrationTests.Physics;

public sealed class SweptCollisionTest : RobustIntegrationTest
{
    private sealed class Sweep(IEntityManager entities) : SweptCollision<MetaDataComponent>(entities, "shot")
    {
        public Vector2 Launch;
        public EntityUid Ignore;
        public bool Active = true;
        public bool Enabled = true;

        protected override bool TryStart(Entity<MetaDataComponent> body, out Vector2 launchOffset)
        {
            launchOffset = Launch;
            return Active;
        }

        protected override bool IsActive(Entity<MetaDataComponent> body) => Active;
        protected override bool ShouldSweep(float distance, float stepTime, Box2 bounds) => Enabled;
        protected override bool CanHit(Entity<MetaDataComponent> body, EntityUid other) => other != Ignore;
    }

    private static EntityUid Spawn(IEntityManager em, EntityUid parent, Vector2 position, string id,
        IPhysShape shape, bool hard, int mask = 1, int layer = 1)
    {
        var uid = em.SpawnAttachedTo(null, new EntityCoordinates(parent, position));
        em.AddComponent<PhysicsComponent>(uid);
        var physics = em.System<SharedPhysicsSystem>();
        physics.SetBodyType(uid, id == "shot" ? BodyType.Dynamic : BodyType.Static);
        Assert.That(em.System<FixtureSystem>().TryCreateFixture(uid, shape, id, hard: hard, collisionLayer: layer, collisionMask: mask));
        physics.SetCanCollide(uid, true);
        if (id == "shot")
            physics.WakeBody(uid);
        return uid;
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task FirstContact(bool launch, bool box)
    {
        var server = StartServer();
        await server.WaitIdleAsync();
        await server.WaitAssertion(() =>
        {
            var em = server.EntMan;
            var map = server.System<SharedMapSystem>().CreateMap(out _);
            var transform = server.System<SharedTransformSystem>();
            var physics = server.System<SharedPhysicsSystem>();
            var polygon = new PolygonShape();
            polygon.SetAsBox(0.1f, 0.1f);
            var shot = Spawn(em, map, Vector2.Zero, "shot", box ? polygon : new PhysShapeCircle(0.1f), false, 0, 1);
            var ignored = Spawn(em, map, new Vector2(1, 0), "ignored", new PhysShapeCircle(0.2f), true);
            Spawn(em, map, new Vector2(2, 0), "sensor", new PhysShapeCircle(0.2f), false);
            Spawn(em, map, new Vector2(3, 0), "masked", new PhysShapeCircle(0.2f), true, 2, 2);
            Spawn(em, map, new Vector2(8, 0), "far", new PhysShapeCircle(0.5f), true);
            var wall = new PolygonShape();
            wall.SetAsBox(0.02f, 1f);
            var target = Spawn(em, map, new Vector2(5, 0), "wall", wall, true, 1, 0);
            var end = new Vector2(10, 0);
            var sweep = new Sweep(em) { Ignore = ignored, Launch = launch ? end : Vector2.Zero, Enabled = !launch };
            sweep.BeforeSolve(1f / 60);
            if (!launch)
                transform.SetWorldPosition(shot, end);
            sweep.AfterSolve(1f / 60);
            Assert.That(transform.GetWorldPosition(shot).X, Is.InRange(4.84f, 4.9f));
            physics.Update(1f / 60);
            var contacts = physics.GetContacts((target, em.GetComponent<FixturesComponent>(target)));
            Assert.That(contacts.MoveNext(out var contact));
            Assert.That(contact!.IsTouching);
        });
    }

    [TestCase(0)]
    [TestCase(5)]
    public async Task ShieldBeyondTiles(int halfSpan)
    {
        var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(CVars.NetTickrate, 20);
            var em = server.EntMan;
            var maps = server.System<SharedMapSystem>();
            var map = maps.CreateMap(out var id);
            var transform = server.System<SharedTransformSystem>();
            var physics = server.System<SharedPhysicsSystem>();
            var trace = server.System<ShieldSweepTestSystem>();
            trace.Sweep = new Sweep(em);
            var expected = new Dictionary<EntityUid, EntityUid>();
            var radius = halfSpan + 25.5f;
            foreach (var speed in new[] { 80, 85, 90 })
            foreach (var muzzle in new[] { 100, 192, 300 })
            foreach (var box in new[] { false, true })
            foreach (var y in halfSpan == 0 ? new[] { 0, 10, 20, 28 } : new[] { 0, 12, 20, 34 })
            {
                var origin = new Vector2(expected.Count % 12 * 200, expected.Count / 12 * 100);
                var grid = maps.CreateGridEntity(id);
                for (var i = -halfSpan; i <= halfSpan; i++)
                {
                    maps.SetTile(grid, new Vector2i(i, 0), new Tile(1));
                    maps.SetTile(grid, new Vector2i(0, i), new Tile(1));
                }

                physics.SetBodyType(grid, BodyType.Dynamic);
                transform.SetLocalPosition(grid, origin - new Vector2(0.5f));
                physics.SetLinearDamping(grid, em.GetComponent<PhysicsComponent>(grid), 0);
                physics.SetLinearVelocity(grid, new Vector2(-speed, 0));
                var shield = new PolygonShape();
                shield.Set(Enumerable.Range(0, 6).Select(i => radius * new Vector2(MathF.Cos(i * MathF.PI / 3), MathF.Sin(i * MathF.PI / 3))).ToList());
                var target = Spawn(em, grid, new Vector2(0.5f), "shield", shield, true, 1, 2);
                var hull = new PolygonShape();
                hull.SetAsBox(0.49f, 0.49f);
                Spawn(em, grid, new Vector2(0.5f), "armor", hull, true, 1, 2);
                var polygon = new PolygonShape();
                polygon.SetAsBox(0.15f, 0.15f);
                var shot = Spawn(em, map, origin + new Vector2(-43, y), "shot", box ? polygon : new PhysShapeCircle(0.05f), false, 2, 1);
                physics.SetLinearDamping(shot, em.GetComponent<PhysicsComponent>(shot), 0);
                physics.SetLinearVelocity(shot, new Vector2(muzzle + speed, 0));
                expected.Add(shot, y > radius ? EntityUid.Invalid : target);
            }

            for (var tick = 0; tick < 7; tick++)
                physics.Update(1f / 20);

            Assert.That(trace.Steps, Is.EqualTo(21));
            Assert.That(expected.Count(pair => trace.FirstHit.GetValueOrDefault(pair.Key) != pair.Value), Is.Zero);
        });
    }

    [Test]
    public async Task RotatingOverhang()
    {
        var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(CVars.NetTickrate, 60);
            var em = server.EntMan;
            var maps = server.System<SharedMapSystem>();
            var map = maps.CreateMap(out var id);
            var transform = server.System<SharedTransformSystem>();
            var physics = server.System<SharedPhysicsSystem>();
            var grid = maps.CreateGridEntity(id);
            maps.SetTile(grid, Vector2i.Zero, new Tile(1));
            physics.SetBodyType(grid, BodyType.Dynamic);
            physics.SetFixedRotation(grid, false);
            var body = em.GetComponent<PhysicsComponent>(grid);
            physics.SetAngularDamping(grid, body, 0);
            var center = new Vector2(25.5f, 0.5f);
            var target = Spawn(em, grid, new Vector2(0.5f), "shield", new PhysShapeCircle(0.12f, new Vector2(25, 0)), true);
            var angle = new Angle(-0.05);
            transform.SetLocalRotation(grid, angle);
            transform.SetLocalPosition(grid, body.LocalCenter - angle.RotateVec(body.LocalCenter));
            physics.SetAngularVelocity(grid, 6);
            var shot = Spawn(em, map, center, "shot", new PhysShapeCircle(0.05f), false);
            var sweep = new Sweep(em);
            sweep.BeforeSolve(1f / 60);
            physics.Update(1f / 60);
            Assert.That(transform.GetWorldRotation(grid).Reduced().Theta, Is.EqualTo(0.05).Within(0.001));
            var end = Vector2.Transform(center, transform.GetWorldMatrix(grid));
            Assert.That(Vector2.Distance(transform.GetWorldPosition(shot), end), Is.GreaterThan(1));
            sweep.AfterSolve(1f / 60);
            Assert.That(Vector2.Distance(transform.GetWorldPosition(shot), end), Is.InRange(0.15f, 0.17f));
            physics.Update(1f / 60);
            Assert.That(physics.GetTouchingContacts((target, em.GetComponent<FixturesComponent>(target))), Is.EqualTo(1));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task WallOnMovingGrid(bool rotate)
    {
        var server = StartServer();
        await server.WaitIdleAsync();
        await server.WaitAssertion(() =>
        {
            var em = server.EntMan;
            var maps = server.System<SharedMapSystem>();
            var map = maps.CreateMap(out var id);
            var transform = server.System<SharedTransformSystem>();
            var physics = server.System<SharedPhysicsSystem>();
            var grid = maps.CreateGridEntity(id);
            maps.SetTile(grid, Vector2i.Zero, new Tile(1));
            physics.SetBodyType(grid, BodyType.Dynamic);
            var wall = new PolygonShape();
            wall.SetAsBox(0.02f, 0.25f);
            Spawn(em, grid, new Vector2(0.5f), "wall", wall, true);
            var start = rotate ? new Vector2(0.5f, 1.5f) : new Vector2(-1.5f, 0.5f);
            var shot = Spawn(em, map, start, "shot", new PhysShapeCircle(0.1f), false);
            if (rotate)
                transform.SetLocalRotation(grid, Angle.FromDegrees(-90));
            else
                transform.SetLocalPosition(grid, new Vector2(0, -2));
            physics.WakeBody(grid);
            var sweep = new Sweep(em);
            sweep.BeforeSolve(1f / 60);
            transform.SetLocalRotation(grid, Angle.Zero);
            if (!rotate)
                transform.SetLocalPosition(grid, new Vector2(0, 2));
            transform.SetWorldPosition(shot, new Vector2(2.5f, 0.5f));
            sweep.AfterSolve(1f / 60);
            var hit = transform.GetWorldPosition(shot);
            if (rotate)
            {
                Assert.That(hit, Is.EqualTo(new Vector2(2.5f, 0.5f)));
                return;
            }
            Assert.That(hit.X, Is.InRange(0.35f, 0.4f));
            Assert.That(hit.Y, Is.InRange(2.6f, 2.65f));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DiagonalCorner(bool enabled)
    {
        var server = StartServer();
        await server.WaitIdleAsync();
        await server.WaitAssertion(() =>
        {
            var em = server.EntMan;
            var map = server.System<SharedMapSystem>().CreateMap(out _);
            var transform = server.System<SharedTransformSystem>();
            var shot = Spawn(em, map, Vector2.Zero, "shot", new PhysShapeCircle(0.1f), false);
            var box = new PolygonShape();
            box.SetAsBox(0.1f, 0.1f);
            Spawn(em, map, new Vector2(2, 1.62f), "nearMiss", box, true);
            Spawn(em, map, new Vector2(4), "target", new PhysShapeCircle(0.1f), true);
            var sweep = new Sweep(em) { Enabled = enabled };
            sweep.BeforeSolve(1f / 60);
            transform.SetWorldPosition(shot, new Vector2(6));
            sweep.AfterSolve(1f / 60);
            var hit = transform.GetWorldPosition(shot);
            Assert.That(hit.X, enabled ? Is.InRange(3.85f, 3.88f) : Is.EqualTo(6));
            Assert.That(hit.Y, Is.EqualTo(hit.X));
        });
    }

    [Test]
    public async Task ShotAfterHullImpact()
    {
        var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        await server.WaitAssertion(() =>
        {
            const float dt = 1f / 60;
            server.CfgMan.SetCVar(CVars.NetTickrate, 60);
            var em = server.EntMan;
            var maps = server.System<SharedMapSystem>();
            var map = maps.CreateMap(out var id);
            var transform = server.System<SharedTransformSystem>();
            var physics = server.System<SharedPhysicsSystem>();
            var ship = maps.CreateGridEntity(id);
            var station = maps.CreateGridEntity(id);
            maps.SetTile(ship, Vector2i.Zero, new Tile(1));
            maps.SetTile(station, Vector2i.Zero, new Tile(1));
            physics.SetBodyType(ship, BodyType.Dynamic);
            physics.SetBodyType(station, BodyType.Static);
            transform.SetLocalPosition(station, new Vector2(2, 0));
            var target = Spawn(em, ship, new Vector2(0.5f), "armor", new PhysShapeCircle(0.12f), true);
            physics.SetLinearVelocity(ship, new Vector2(300, 0));
            var shot = Spawn(em, map, new Vector2(1.5f, -3), "shot", new PhysShapeCircle(0.05f), false);
            physics.SetLinearVelocity(shot, new Vector2(0, 360));
            var sweep = new Sweep(em);
            sweep.BeforeSolve(dt);
            physics.Update(dt);
            sweep.AfterSolve(dt);
            Assert.That(transform.GetWorldPosition(ship).X, Is.EqualTo(1).Within(0.02f));
            var distance = Vector2.Distance(transform.GetWorldPosition(shot), transform.GetWorldPosition(target));
            Assert.That(distance, Is.InRange(0.15f, 0.17f));
            physics.Update(dt);
            Assert.That(physics.GetTouchingContacts((target, em.GetComponent<FixturesComponent>(target))), Is.EqualTo(1));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ShotAtSleepingShipAfterRam(bool miss)
    {
        var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        await server.WaitAssertion(() =>
        {
            const float dt = 1f / 60;
            server.CfgMan.SetCVar(CVars.NetTickrate, 60);
            var em = server.EntMan;
            var maps = server.System<SharedMapSystem>();
            var map = maps.CreateMap(out var id);
            var transform = server.System<SharedTransformSystem>();
            var physics = server.System<SharedPhysicsSystem>();
            var ram = maps.CreateGridEntity(id);
            var ship = maps.CreateGridEntity(id);
            maps.SetTile(ram, Vector2i.Zero, new Tile(1));
            maps.SetTile(ship, Vector2i.Zero, new Tile(1));
            physics.SetBodyType(ship, BodyType.Dynamic);
            physics.SetBodyType(ram, BodyType.Dynamic);
            transform.SetLocalPosition(ship, new Vector2(2, 0));
            var target = Spawn(em, ship, new Vector2(0.5f), "armor", new PhysShapeCircle(0.12f), true);
            physics.SetAwake((ship, em.GetComponent<PhysicsComponent>(ship)), false);
            physics.SetLinearVelocity(ram, new Vector2(360, 0));
            var origin = new Vector2(miss ? 5 : 3.5f, -2.5f);
            var shot = Spawn(em, map, origin, "shot", new PhysShapeCircle(0.05f), false);
            physics.SetLinearVelocity(shot, new Vector2(0, 360));
            var sweep = new Sweep(em);
            sweep.BeforeSolve(dt);
            physics.Update(dt);
            var end = transform.GetWorldPosition(shot);
            sweep.AfterSolve(dt);
            Assert.That(transform.GetWorldPosition(ship).X, Is.EqualTo(4.5f).Within(0.02f));
            if (miss)
                Assert.That(transform.GetWorldPosition(shot), Is.EqualTo(end));
            else
                Assert.That(Vector2.Distance(transform.GetWorldPosition(shot), transform.GetWorldPosition(target)), Is.InRange(0.15f, 0.17f));
        });
    }

    [TestCase(60, 210, 10, false)]
    [TestCase(260, 80, -12, false)]
    [TestCase(200, -150, 12, false)]
    [TestCase(200, -150, 12, true)]
    public async Task FastShotAgainstTurningShip(float initial, float final, float angular, bool miss)
    {
        var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        await server.WaitAssertion(() =>
        {
            const float dt = 1f / 60;
            server.CfgMan.SetCVar(CVars.NetTickrate, 60);
            var em = server.EntMan;
            var maps = server.System<SharedMapSystem>();
            var map = maps.CreateMap(out var id);
            var transform = server.System<SharedTransformSystem>();
            var physics = server.System<SharedPhysicsSystem>();
            var grid = maps.CreateGridEntity(id);
            for (var i = 0; i < 18; i++)
                maps.SetTile(grid, new Vector2i(i, 0), new Tile(1));
            physics.SetBodyType(grid, BodyType.Dynamic);
            physics.SetFixedRotation(grid, false);
            var body = em.GetComponent<PhysicsComponent>(grid);
            physics.SetLinearDamping(grid, body, 0);
            physics.SetAngularDamping(grid, body, 0);
            var obstacle = new Vector2(16.5f, 0.5f);
            var target = Spawn(em, grid, obstacle, "armor", new PhysShapeCircle(0.12f), true);
            var angle = new Angle(-angular * dt * 0.5);
            transform.SetLocalRotation(grid, angle);
            transform.SetLocalPosition(grid, body.LocalCenter - angle.RotateVec(body.LocalCenter));
            physics.SetLinearVelocity(grid, new Vector2(initial, 0));
            physics.ApplyForce(grid, new Vector2((final - initial) * body.Mass / dt, 0));
            physics.SetAngularVelocity(grid, angular);
            var origin = obstacle + new Vector2(final * dt * 0.5f + (miss ? 2 : 0), -3);
            var shot = Spawn(em, map, origin, "shot", new PhysShapeCircle(0.05f), false);
            physics.SetLinearVelocity(shot, new Vector2(0, 360));
            var sweep = new Sweep(em);
            sweep.BeforeSolve(dt);
            physics.Update(dt);
            Assert.That(body.LinearVelocity.X, Is.EqualTo(final).Within(0.01f));
            Assert.That(transform.GetWorldRotation(grid).Reduced().Theta, Is.EqualTo(-angle.Theta).Within(0.001));
            sweep.AfterSolve(dt);
            var distance = Vector2.Distance(transform.GetWorldPosition(shot), transform.GetWorldPosition(target));
            if (miss)
                Assert.That(distance, Is.GreaterThan(1));
            else
                Assert.That(distance, Is.InRange(0.15f, 0.17f));
            physics.Update(dt);
            Assert.That(physics.GetTouchingContacts((target, em.GetComponent<FixturesComponent>(target))), Is.EqualTo(miss ? 0 : 1));
        });
    }

    [Test]
    public async Task CrossingHardBody()
    {
        var server = StartServer();
        await server.WaitIdleAsync();
        await server.WaitAssertion(() =>
        {
            var em = server.EntMan;
            var map = server.System<SharedMapSystem>().CreateMap(out _);
            var transform = server.System<SharedTransformSystem>();
            var shot = Spawn(em, map, new Vector2(-2, 0), "shot", new PhysShapeCircle(0.1f), false);
            var target = Spawn(em, map, new Vector2(0, -2), "shot", new PhysShapeCircle(0.1f), true);
            var sweep = new Sweep(em);
            sweep.BeforeSolve(1f / 60);
            transform.SetWorldPosition(shot, new Vector2(2, 0));
            transform.SetWorldPosition(target, new Vector2(0, 2));
            sweep.AfterSolve(1f / 60);
            var hit = transform.GetWorldPosition(shot);
            Assert.That(hit.X, Is.InRange(-0.15f, -0.13f));
            Assert.That(hit.Y, Is.InRange(2.13f, 2.15f));
            Assert.That(transform.GetWorldPosition(target), Is.EqualTo(new Vector2(0, 2)));
        });
    }

    [Test]
    public async Task LaunchOverlapAndSpent()
    {
        var server = StartServer();
        await server.WaitIdleAsync();
        await server.WaitAssertion(() =>
        {
            var em = server.EntMan;
            var map = server.System<SharedMapSystem>().CreateMap(out _);
            var transform = server.System<SharedTransformSystem>();
            var shot = Spawn(em, map, Vector2.Zero, "shot", new PhysShapeCircle(0.1f), false);
            Spawn(em, map, Vector2.Zero, "overlap", new PhysShapeCircle(0.5f), true);
            Spawn(em, map, new Vector2(3, 0), "wall", new PhysShapeCircle(0.5f), true);
            var end = new Vector2(5, 0);
            var sweep = new Sweep(em) { Launch = end };
            sweep.BeforeSolve(1f / 60);
            Assert.That(transform.GetWorldPosition(shot), Is.EqualTo(Vector2.Zero));
            transform.SetWorldPosition(shot, end);
            sweep.Active = false;
            sweep.AfterSolve(1f / 60);
            Assert.That(transform.GetWorldPosition(shot), Is.EqualTo(end));
        });
    }
}

public sealed partial class ShieldSweepTestSystem : EntitySystem
{
    public SweptCollision<MetaDataComponent>? Sweep;
    public Dictionary<EntityUid, EntityUid> FirstHit = new();
    public int Steps;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<PhysicsUpdateBeforeSolveEvent>(Before);
        SubscribeLocalEvent<PhysicsUpdateAfterSolveEvent>(After);
        SubscribeLocalEvent<PhysicsComponent, StartCollideEvent>(OnHit);
    }

    private void Before(ref PhysicsUpdateBeforeSolveEvent ev)
    {
        if (Sweep == null)
            return;

        Steps++;
        Sweep.BeforeSolve(ev.DeltaTime);
    }

    private void After(ref PhysicsUpdateAfterSolveEvent ev) => Sweep?.AfterSolve(ev.DeltaTime);

    private void OnHit(EntityUid uid, PhysicsComponent component, ref StartCollideEvent ev)
    {
        if (Sweep != null && ev.OurFixtureId == "shot" && ev.OtherFixtureId is "shield" or "armor")
            FirstHit.TryAdd(uid, ev.OtherEntity);
    }
}
// Mono End
