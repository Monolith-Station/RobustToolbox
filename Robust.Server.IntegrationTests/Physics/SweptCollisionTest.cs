// Mono Start
using System.Numerics;
using NUnit.Framework;
using Robust.Server.Physics;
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
            Assert.That(hit.X, Is.InRange(0.35f, 0.4f));
            Assert.That(hit.Y, rotate ? Is.EqualTo(0.5f).Within(0.001f) : Is.InRange(2.6f, 2.65f));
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
// Mono End
