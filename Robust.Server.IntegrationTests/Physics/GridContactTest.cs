// Mono Start
using System.Numerics;
using NUnit.Framework;
using Robust.Server.Physics;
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

public sealed class GridContactTest : RobustIntegrationTest
{
    private static List<(Vector2i, Tile)> Square(int size)
    {
        var tiles = new List<(Vector2i, Tile)>();
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
            tiles.Add((new Vector2i(x, y), new Tile(1)));
        return tiles;
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task EnableRefiltersStationaryContacts(bool compatible)
    {
        var server = StartServer();
        await server.WaitIdleAsync();
        var maps = server.System<SharedMapSystem>();
        var physics = server.System<SharedPhysicsSystem>();
        var contacts = server.System<GridContactSystem>();
        await server.WaitAssertion(() =>
        {
            maps.CreateMap(out var id);
            var host = maps.CreateGridEntity(id);
            var probe = maps.CreateGridEntity(id);
            maps.SetTiles(host, Square(2));
            maps.SetTiles(probe, Square(2));
            physics.SetBodyType(host, BodyType.Static);
            physics.SetBodyType(probe, BodyType.Dynamic);
            var body = server.EntMan.GetComponent<PhysicsComponent>(probe);
            var fixtures = server.EntMan.GetComponent<FixturesComponent>(host);
            if (!compatible)
            {
                var (key, fixture) = fixtures.Fixtures.Single();
                physics.SetCollisionMask(host, key, fixture, 1);
                physics.SetCollisionLayer(host, key, fixture, 1);
            }

            server.System<SharedTransformSystem>().SetLocalPosition(probe, new Vector2(1.99f, 0));
            physics.Update(0.001f);
            Assert.That(physics.GetContacts((host, fixtures)).MoveNext(out var original));
            Assert.That(original!.IsTouching);
            physics.SetAwake((probe, body), false);
            physics.MovedGrids.Clear();
            Assert.That(contacts.Enable(host, static (_, _, _, _) => { }));
            physics.Update(0.001f);
            Assert.That(host.Comp!.Chunks[Vector2i.Zero].GridContacts, Is.Null);
            Assert.That(body.ContactCount, Is.EqualTo(compatible ? 1 : 0));
            if (compatible)
            {
                Assert.That(physics.GetContacts((host, fixtures)).MoveNext(out var retained));
                Assert.That(retained, Is.SameAs(original));
            }
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RestoreStationaryFilter(bool changeHost)
    {
        var server = StartServer();
        await server.WaitIdleAsync();
        var maps = server.System<SharedMapSystem>();
        var physics = server.System<SharedPhysicsSystem>();
        var contacts = server.System<GridContactSystem>();
        await server.WaitAssertion(() =>
        {
            maps.CreateMap(out var id);
            var host = maps.CreateGridEntity(id);
            var probe = maps.CreateGridEntity(id);
            maps.SetTiles(host, Square(2));
            maps.SetTiles(probe, Square(2));
            physics.SetBodyType(host, BodyType.Static);
            physics.SetBodyType(probe, BodyType.Dynamic);
            server.System<SharedTransformSystem>().SetLocalPosition(probe, new Vector2(1.99f, 0));
            var changed = changeHost ? host : probe;
            var (key, fixture) = server.EntMan.GetComponent<FixturesComponent>(changed).Fixtures.Single();
            var body = server.EntMan.GetComponent<PhysicsComponent>(probe);
            var mask = fixture.CollisionMask;
            var layer = fixture.CollisionLayer;
            Assert.That(contacts.Enable(host, static (_, _, _, _) => { }));
            physics.Update(0.001f);
            Assert.That(body.ContactCount, Is.EqualTo(1));
            physics.SetCollisionMask(changed, key, fixture, 1);
            physics.SetCollisionLayer(changed, key, fixture, 1);
            physics.Update(0.001f);
            Assert.That(body.ContactCount, Is.Zero);
            physics.SetAwake((probe, body), false);
            physics.MovedGrids.Clear();
            physics.SetCollisionMask(changed, key, fixture, mask);
            physics.SetCollisionLayer(changed, key, fixture, layer);
            physics.Update(0.001f);
            Assert.That(physics.GetTouchingContacts((probe, null)), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task RemoveWallOnImpact()
    {
        var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        var maps = server.System<SharedMapSystem>();
        var physics = server.System<SharedPhysicsSystem>();
        var events = server.System<GridContactTestSystem>();
        await server.WaitAssertion(() =>
        {
            maps.CreateMap(out var id);
            var host = maps.CreateGridEntity(id);
            var probe = maps.CreateGridEntity(id);
            maps.SetTiles(host, Square(8));
            maps.SetTiles(probe, Square(2));
            physics.SetBodyType(host, BodyType.Static);
            physics.SetBodyType(probe, BodyType.Dynamic);
            var body = server.EntMan.GetComponent<PhysicsComponent>(probe);
            physics.SetLinearDamping(probe, body, 0);
            var other = maps.CreateGridEntity(id);
            maps.SetTiles(other, Square(2));
            physics.SetBodyType(other, BodyType.Dynamic);
            var otherBody = server.EntMan.GetComponent<PhysicsComponent>(other);
            physics.SetLinearDamping(other, otherBody, 0);
            var transforms = server.System<SharedTransformSystem>();
            transforms.SetLocalPosition(probe, new Vector2(3.01f, 2.5f));
            transforms.SetLocalPosition(other, new Vector2(5.99f, 2.5f));
            server.System<GridContactSystem>().Enable(host, static (_, _, size, solid) =>
            {
                var wall = 3 * size + 5;
                var present = solid[wall];
                solid.Clear();
                solid[wall] = present;
            });
            var starts = 0;
            var ends = 0;
            events.OnStart = uid =>
            {
                if (uid != host.Owner)
                    return;
                if (++starts == 1)
                    maps.SetTile(host, new Vector2i(5, 3), Tile.Empty);
            };
            events.OnEnd = uid =>
            {
                if (uid == host.Owner)
                    ends++;
            };
            physics.SetLinearVelocity(probe, Vector2.UnitX);
            physics.SetLinearVelocity(other, -Vector2.UnitX);
            physics.Update(0.001f);
            Assert.That(starts, Is.EqualTo(2));
            Assert.That(body.LinearVelocity.X, Is.EqualTo(1f).Within(0.001f));
            Assert.That(otherBody.LinearVelocity.X, Is.EqualTo(-1f).Within(0.001f));
            physics.Update(0.001f);
            Assert.That(ends, Is.EqualTo(2));
            Assert.That(body.ContactCount, Is.Zero);
            Assert.That(otherBody.ContactCount, Is.Zero);
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task StationaryGate(bool hostFirst)
    {
        var server = StartServer();
        await server.WaitIdleAsync();
        var em = server.EntMan;
        var maps = server.System<SharedMapSystem>();
        var transforms = server.System<SharedTransformSystem>();
        var physics = server.System<SharedPhysicsSystem>();
        var contacts = server.System<GridContactSystem>();
        await server.WaitAssertion(() =>
        {
            maps.CreateMap(out var id);
            var a = maps.CreateGridEntity(id);
            var b = maps.CreateGridEntity(id);
            var (host, probe) = hostFirst ? (a, b) : (b, a);
            maps.SetTiles(host, Square(8));
            maps.SetTiles(probe, Square(2));
            var hostBody = em.GetComponent<PhysicsComponent>(host);
            var body = em.GetComponent<PhysicsComponent>(probe);
            var fixtures = em.GetComponent<FixturesComponent>(host);
            var original = fixtures.Fixtures.Single();
            physics.SetBodyType(host, BodyType.Static, body: hostBody);
            physics.SetBodyType(probe, BodyType.Dynamic, body: body);
            transforms.SetLocalPosition(probe, new Vector2(3.01f, 2.5f));
            physics.SetDensity(host, original.Key, original.Value, 0.5f);
            var open = true;
            var calls = 0;
            void Build(EntityUid uid, Vector2i index, int size, Span<bool> solid)
            {
                calls++;
                solid.Clear();
                if (!open)
                    solid[3 * size + 5] = true;
            }

            Assert.That(contacts.Enable(host, Build));
            Assert.That(contacts.Enable(host, Build));
            Assert.That(contacts.Enable(host, (_, _, _, _) => { }), Is.False);
            physics.Update(0.001f);
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(body.ContactCount, Is.Zero);
            Assert.That(host.Comp!.Chunks[Vector2i.Zero].GridContacts, Is.Empty);
            var fixtureTick = fixtures.LastModifiedTick;
            var gridTick = host.Comp.LastModifiedTick;
            var position = new Vector2i(5, 3);
            open = false;
            physics.SetAwake((probe, body), false);
            physics.MovedGrids.Clear();
            if (!hostFirst)
            {
                physics.MovedGrids.Add(probe);
                physics.MovedGrids.Add(host);
            }
            contacts.InvalidateTile(host, position);
            contacts.InvalidateTile(host, position);
            contacts.InvalidateGrid(host);
            physics.Update(0.001f);
            Assert.That(calls, Is.EqualTo(2));
            Assert.That(body.ContactCount, Is.EqualTo(1));
            Assert.That(physics.GetTouchingContacts((host, fixtures)), Is.EqualTo(1));
            var enumerator = physics.GetContacts((host, fixtures));
            Assert.That(enumerator.MoveNext(out var contact));
            Assert.That(contact!.IsTouching);
            var (key, part) = contact.OurFixture(host);
            Assert.That(key, Is.EqualTo(original.Key));
            Assert.That(part, Is.Not.SameAs(original.Value));
            Assert.That(part.Density, Is.EqualTo(0.5f));
            Assert.That(part.Hard);
            Assert.That(part.CollisionLayer, Is.EqualTo(original.Value.CollisionLayer));
            Assert.That(enumerator.MoveNext(out _), Is.False);
            contacts.InvalidateTile(host, position);
            physics.Update(0.001f);
            Assert.That(physics.GetContacts((host, fixtures)).MoveNext(out var same));
            Assert.That(same, Is.SameAs(contact));
            Assert.That(same!.OurFixture(host).Item2, Is.SameAs(part));
            open = true;
            contacts.InvalidateTile(host, position);
            physics.Update(0.001f);
            Assert.That(body.ContactCount, Is.Zero);
            Assert.That(part.Contacts, Is.Empty);
            Assert.That(fixtures.Fixtures.Single().Value, Is.SameAs(original.Value));
            Assert.That(fixtures.LastModifiedTick, Is.EqualTo(fixtureTick));
            Assert.That(host.Comp.LastModifiedTick, Is.EqualTo(gridTick));
            physics.MovedGrids.Clear();
            physics.SetAwake((probe, body), false);
            contacts.Disable(host);
            physics.Update(0.001f);
            Assert.That(host.Comp.Chunks[Vector2i.Zero].GridContacts, Is.Null);
            Assert.That(physics.GetTouchingContacts((host, fixtures)), Is.EqualTo(1));
            Assert.That(contacts.IsEnabled(host), Is.False);
            Assert.That(contacts.Enable(host, Build));
            physics.Update(0.001f);
            Assert.That(body.ContactCount, Is.Zero);
            physics.SetCollisionMask(host, original.Key, original.Value, 0);
            physics.SetCollisionLayer(host, original.Key, original.Value, 0);
            contacts.Disable(host);
            physics.Update(0.001f);
            Assert.That(body.ContactCount, Is.Zero);
            physics.MovedGrids.Add(probe);
            physics.Update(0.001f);
            Assert.That(body.ContactCount, Is.Zero);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task InteriorWallAndReentrantRemoval(bool structural)
    {
        var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        var em = server.EntMan;
        var maps = server.System<SharedMapSystem>();
        var contacts = server.System<GridContactSystem>();
        var physics = server.System<SharedPhysicsSystem>();
        var xforms = server.System<SharedTransformSystem>();
        var events = server.System<GridContactTestSystem>();
        await server.WaitAssertion(() =>
        {
            maps.CreateMap(out var id);
            var host = maps.CreateGridEntity(id);
            var probe = maps.CreateGridEntity(id);
            maps.SetTiles(host, Square(8));
            maps.SetTiles(probe, Square(2));
            physics.SetBodyType(host, BodyType.Static);
            physics.SetBodyType(probe, BodyType.Dynamic);
            var body = em.GetComponent<PhysicsComponent>(probe);
            physics.SetLinearDamping(probe, body, 0);
            xforms.SetLocalPosition(probe, new Vector2(2.5f, 2.5f));
            var clear = false;
            contacts.Enable(host, (_, _, size, mask) =>
            {
                mask.Clear();
                if (!clear)
                    mask[3 * size + 5] = true;
            });
            contacts.Enable(probe, (_, _, size, mask) => mask[size] = false);
            physics.SetLinearVelocity(probe, new Vector2(0.5f, 0f));
            for (var i = 0; i < 70; i++)
                physics.Update(1f / 60);
            var position = em.GetComponent<TransformComponent>(probe).LocalPosition;
            Assert.That(position.X, Is.EqualTo(3f).Within(0.04));
            Assert.That(position.Y, Is.EqualTo(2.5f).Within(0.04));
            Assert.That(body.ContactCount, Is.Positive);
            var ends = 0;
            events.OnEnd = uid =>
            {
                if (uid != host.Owner || ends++ > 0)
                    return;
                maps.SetTile(host, new Vector2i(7, 6), Tile.Empty);
            };
            clear = true;
            if (structural)
                maps.SetTile(host, new Vector2i(7, 7), Tile.Empty);
            else
                contacts.InvalidateGrid(host);
            physics.Update(0.001f);
            Assert.That(ends, Is.Positive);
            Assert.That(body.ContactCount, Is.Zero);
            Assert.That(host.Comp!.Chunks[Vector2i.Zero].GridContacts, Is.Empty);
            clear = false;
            xforms.SetLocalPosition(probe, new Vector2(3.01f, 2.5f));
            contacts.InvalidateGrid(host);
            physics.Update(0.001f);
            Assert.That(body.ContactCount, Is.Positive);
            em.DeleteEntity(host);
            physics.Update(0.001f);
            Assert.That(body.ContactCount, Is.Zero);
        });
    }

    [Test]
    public async Task NegativeTileAndRepaint()
    {
        var server = StartServer();
        await server.WaitIdleAsync();
        var em = server.EntMan;
        var maps = server.System<SharedMapSystem>();
        var contacts = server.System<GridContactSystem>();
        var physics = server.System<SharedPhysicsSystem>();
        await server.WaitAssertion(() =>
        {
            maps.CreateMap(out var id);
            var grid = maps.CreateGridEntity(id);
            var tile = new Vector2i(-1, -17);
            var index = new Vector2i(-1, -2);
            maps.SetTile(grid, tile, new Tile(1));
            var body = em.GetComponent<PhysicsComponent>(grid);
            physics.SetBodyType(grid, BodyType.Dynamic, body: body);
            var mass = (body.Mass, body.Inertia, body.LocalCenter);
            var calls = 0;
            var seen = false;
            var invalid = false;
            contacts.Enable(grid, (_, chunk, size, mask) =>
            {
                calls++;
                seen = index == chunk && size == 16 && mask[255];
                mask.Clear();
                if (invalid)
                    mask[0] = true;
            });
            physics.Update(0.001f);
            Assert.That(seen);
            Assert.That(grid.Comp!.Chunks[index].GridContacts, Is.Empty);
            Assert.That((body.Mass, body.Inertia, body.LocalCenter), Is.EqualTo(mass));
            contacts.InvalidateTile(grid, Vector2i.Zero);
            physics.Update(0.001f);
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(grid.Comp.ChunkCount, Is.EqualTo(1));
            invalid = true;
            maps.SetTile(grid, tile, new Tile(1, 1, 0, 0));
            physics.Update(0.001f);
            Assert.That(calls, Is.EqualTo(2));
            Assert.That(grid.Comp.Chunks[index].GridContacts, Is.Null);
            invalid = false;
            contacts.InvalidateTile(grid, tile);
            physics.Update(0.001f);
            Assert.That(calls, Is.EqualTo(3));
            Assert.That(grid.Comp.Chunks[index].GridContacts, Is.Empty);
            contacts.InvalidateGrid(grid);
            em.DeleteEntity(grid);
            physics.Update(0.001f);
            Assert.That(contacts.IsEnabled(grid), Is.False);
            Assert.That(calls, Is.EqualTo(3));
        });
    }
}

public sealed partial class GridContactTestSystem : EntitySystem
{
    public Action<EntityUid>? OnStart;
    public Action<EntityUid>? OnEnd;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<MapGridComponent, StartCollideEvent>(OnCollisionStart);
        SubscribeLocalEvent<MapGridComponent, EndCollideEvent>(OnCollisionEnd);
    }

    private void OnCollisionStart(EntityUid uid, MapGridComponent component, ref StartCollideEvent args)
    {
        OnStart?.Invoke(uid);
    }

    private void OnCollisionEnd(EntityUid uid, MapGridComponent component, ref EndCollideEvent args)
    {
        OnEnd?.Invoke(uid);
    }
}
// Mono End
