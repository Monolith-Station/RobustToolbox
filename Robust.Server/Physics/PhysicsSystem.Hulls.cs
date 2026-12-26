// Mono Start
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Robust.Server.Physics;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Dynamics.Contacts;
using Robust.Shared.Physics.Systems;
using GridFixtures = Robust.Shared.Physics.Systems.SharedBroadphaseSystem.GridFixtures;

namespace Robust.Server.GameObjects;

public sealed partial class PhysicsSystem
{
    [Dependency] private SharedMapSystem _hullMaps = default!;

    private record struct Hull(Entity<PhysicsComponent, TransformComponent> Body, MapGridComponent Grid,
        FixturesComponent Fixtures, HullMotion Motion, int Offset, Vector2 Velocity, float Angular)
    {
        public EntityUid Parent = Body.Comp2.ParentUid;
        public int Revision;
        public int Batch;
        public bool Invalid;
        public Vector2 Force;
        public float Torque;
    }

    private record struct Hit(int A, int B, string IdA, string IdB, Fixture FixtureA, Fixture FixtureB,
        int RevisionA, int RevisionB, float Time);

    private List<Hull> _hulls = new();
    private Dictionary<EntityUid, int> _hullIndex = new();
    private Dictionary<MapId, float> _reach = new();
    private List<Entity<MapGridComponent>> _nearby = new();
    private PriorityQueue<Hit, (float Time, int Map)> _hits = new();
    private HashSet<(Fixture, Fixture)> _rejected = new();
    private List<Hit> _earliest = new();
    private HashSet<(int A, int B)> _retry = new();
    private Stack<List<HullMotion>> _paths = new();
    private List<EntityUid> _impactedGrids = new();

    internal ReadOnlySpan<EntityUid> ImpactedGrids => CollectionsMarshal.AsSpan(_impactedGrids);

    internal bool TryGetSweep(EntityUid uid, Transform? before, Transform end, out HullMotion motion)
    {
        motion = default;
        if (!_hullIndex.TryGetValue(uid, out var i) || _hulls[i].Invalid)
            return false;
        motion = _hulls[i].Motion;
        var initial = motion.Part(0).Start;
        if (before is { } start && (initial.Position != start.Position || initial.Quaternion2D.Angle != start.Quaternion2D.Angle))
            return false;
        var expected = motion.At(1);
        return Vector2.DistanceSquared(expected.Position, end.Position) <= PhysicsConstants.LinearSlop * PhysicsConstants.LinearSlop &&
               MathF.Abs(MathF.IEEERemainder(expected.Quaternion2D.Angle - end.Quaternion2D.Angle, MathF.Tau)) < 0.00001f;
    }

    internal override void SweepBodies(ReadOnlySpan<IslandData> islands, Vector2[] positions, float[] angles,
        Vector2[] velocities, float[] angular, bool[] sleep, in SolverData data)
    {
        _controllerOffsets.Clear();
        _controllerPairs.Clear();
        var controllerTravel = 0f;
        foreach (ref readonly var previous in CollectionsMarshal.AsSpan(_hulls))
        {
            if (previous.Motion.History is not { } path)
                continue;
            path.Clear();
            _paths.Push(path);
        }
        _hulls.Clear();
        _batch = 0;
        _hullIndex.Clear();
        _impactedGrids.Clear();
        _solverJoints.Clear();
        _reach.Clear();
        _hits.Clear();
        _rejected.Clear();
        var fast = false;
        foreach (ref readonly var island in islands)
        {
            for (var i = 0; i < island.Bodies.Count; i++)
            {
                var body = island.Bodies[i];
                var xform = body.Comp2;
                if (!body.Comp1.CanCollide)
                    continue;
                if (body.Comp1.BodyType == BodyType.KinematicController)
                {
                    var offset = island.Offset + i;
                    var distance = positions[offset].LengthSquared();
                    if (!float.IsFinite(distance))
                        continue;
                    if (xform.ParentUid == xform.MapUid)
                    {
                        _controllerOffsets.Add(body.Owner, offset);
                        controllerTravel = MathF.Max(controllerTravel, distance);
                    }
                    else if (xform.ParentUid == xform.GridUid && distance >= ControllerSweepDistance * ControllerSweepDistance)
                        AddDeckController(body.Owner, xform.ParentUid, offset);
                    continue;
                }
                if (xform.GridUid != body.Owner || xform.ParentUid != xform.MapUid || body.Comp1.BodyType == BodyType.Static ||
                    !TryComp(body.Owner, out MapGridComponent? grid) || !TryComp(body.Owner, out FixturesComponent? fixtures))
                    continue;

                var index = island.Offset + i;
                var delta = positions[index];
                var angle = angles[index];
                if (!float.IsFinite(delta.LengthSquared()) || !float.IsFinite(angle))
                    continue;
                var start = GetPhysicsTransform(body.Owner, xform);
                var turn = angle + ((float) xform.LocalRotation - start.Quaternion2D.Angle);
                var motion = new HullMotion(start, body.Comp1.LocalCenter, delta, turn, grid.LocalAABB);
                _hullIndex.Add(body.Owner, _hulls.Count);
                _hulls.Add(new Hull(body, grid, fixtures, motion, index, velocities[index], angular[index]));
                if (motion.Reach > _reach.GetValueOrDefault(xform.MapID))
                    _reach[xform.MapID] = motion.Reach;
                fast |= motion.Reach >= grid.TileSize * 0.25f;
            }
        }

        if (fast)
        {
            foreach (ref readonly var island in islands)
            {
                foreach (var (original, joint) in island.Joints)
                {
                    if (_hullIndex.ContainsKey(joint.BodyAUid) || _hullIndex.ContainsKey(joint.BodyBUid))
                        _solverJoints[original] = joint;
                }
            }
            var moving = _hulls.Count;
            for (var i = 0; i < moving; i++)
            {
                var hull = _hulls[i];
                if (hull.Motion.Reach >= hull.Grid.TileSize * 0.25f)
                    QueueImpacts(i, 0);
            }
            while (_hits.TryPeek(out var first, out var key))
            {
                if (!CurrentHit(in first, key.Map))
                {
                    _hits.Dequeue();
                    continue;
                }
                _batch++;
                ClearImpact();
                _retry.Clear();
                do
                {
                    var hit = _hits.Dequeue();
                    AddImpact(in hit, key.Map);
                } while (_hits.TryPeek(out _, out var next) && next == key);
                if (_support.Count > 0)
                    ResolveImpact(key.Time, positions, angles, velocities, angular, sleep, in data);
                foreach (var (i, j) in _retry)
                {
                    var a = _hulls[i];
                    var b = _hulls[j];
                    if ((a.Batch != _batch || a.Body.Comp1.BodyType == BodyType.Static) &&
                        (b.Batch != _batch || b.Body.Comp1.BodyType == BodyType.Static) &&
                        a.Body.Comp2.MapID == b.Body.Comp2.MapID && CanSweep(in a) && CanSweep(in b))
                        FindImpacts(i, j, in a, in b, MathF.Max(a.Motion.From, b.Motion.From));
                }
            }
            if (_batch > 0)
            {
                ClearImpact();
                foreach (ref var hull in CollectionsMarshal.AsSpan(_hulls))
                {
                    if (hull.Body.Comp2.ParentUid == hull.Parent)
                        continue;
                    hull.Invalid = true;
                    if (hull.Offset < 0)
                        continue;
                    positions[hull.Offset] = default;
                    angles[hull.Offset] = 0;
                    velocities[hull.Offset] = hull.Body.Comp1.LinearVelocity;
                    angular[hull.Offset] = hull.Body.Comp1.AngularVelocity;
                    sleep[hull.Offset] = false;
                }
            }
            _nearby.Clear();
        }
        SweepControllers(_hulls.Count, MathF.Sqrt(controllerTravel), positions, velocities, sleep, in data);
    }

    private bool CanSweep(in Hull hull) => !hull.Invalid && !hull.Grid.Deleted && !hull.Body.Comp1.Deleted && hull.Body.Comp1.CanCollide &&
        hull.Body.Comp2.ParentUid == hull.Parent && hull.Parent == hull.Body.Comp2.MapUid && !EntityManager.IsQueuedForDeletion(hull.Body.Owner);

    private static bool ValidContact(Contact contact) => contact.Enabled && contact.FixtureA?.Hard == true &&
        contact.FixtureB?.Hard == true && (contact.Flags & (ContactFlags.Grid | ContactFlags.Filter |
            ContactFlags.Deleting | ContactFlags.RetiredGridPart)) == ContactFlags.Grid;

    private int GetHullIndex(EntityUid uid, MapGridComponent grid)
    {
        if (_hullIndex.TryGetValue(uid, out var index))
            return index;
        if (!TryComp(uid, out PhysicsComponent? body) || !body.CanCollide ||
            !TryComp(uid, out FixturesComponent? fixtures) || !TryComp(uid, out TransformComponent? xform) ||
            xform.ParentUid != xform.MapUid)
            return -1;
        var motion = new HullMotion(GetPhysicsTransform(uid, xform), body.LocalCenter, default, 0, grid.LocalAABB);
        index = _hulls.Count;
        _hullIndex.Add(uid, index);
        _hulls.Add(new Hull((uid, body, xform), grid, fixtures, motion, -1, body.LinearVelocity, body.AngularVelocity));
        return index;
    }

    private void QueueImpacts(int i, float from)
    {
        var a = _hulls[i];
        var map = a.Body.Comp2.MapID;
        _nearby.Clear();
        _hullMaps.FindGridsIntersecting(map, a.Motion.Bounds.Enlarged(_reach.GetValueOrDefault(map)), ref _nearby, approx: true, includeMap: false);
        foreach (var (uid, grid) in _nearby)
        {
            if (uid == a.Body.Owner)
                continue;
            var j = GetHullIndex(uid, grid);
            if (j < 0)
                continue;
            var b = _hulls[j];
            if (b.Invalid || j < i && (a.Batch == 0 ? b.Motion.Reach >= grid.TileSize * 0.25f : b.Batch == a.Batch && b.Body.Comp1.BodyType != BodyType.Static) ||
                a.Body.Comp1.BodyType != BodyType.Dynamic && b.Body.Comp1.BodyType != BodyType.Dynamic ||
                !a.Motion.Bounds.Intersects(b.Motion.Bounds) || !ShouldCollideJoints(a.Body.Owner, uid))
                continue;
            if (a.Grid.ChunkCount <= grid.ChunkCount)
                FindImpacts(i, j, in a, in b, from);
            else
                FindImpacts(j, i, in b, in a, from);
        }
    }

    private void FindImpacts(int i, int j, in Hull a, in Hull b, float from)
    {
        if (a.Motion.Turn == 0 && b.Motion.Turn == 0 && a.Motion.Travel == b.Motion.Travel)
            return;
        var earliest = 1f;
        _earliest.Clear();
        var overlap = a.Motion.Bounds.Intersect(b.Motion.Bounds);
        var chunks = _hullMaps.GetLocalMapChunks(a.Body.Owner, a.Grid, a.Motion.LocalBounds(overlap));
        while (chunks.MoveNext(out var chunk))
        {
            if (chunk.GridContacts is { Length: 0 })
                continue;
            var local = chunk.CachedBounds.Translated(chunk.Indices * a.Grid.ChunkSize);
            var bounds = a.Motion.WorldBounds(local);
            if (!bounds.Intersects(b.Motion.Bounds))
                continue;
            var others = _hullMaps.GetLocalMapChunks(b.Body.Owner, b.Grid, b.Motion.LocalBounds(bounds));
            while (others.MoveNext(out var other))
            {
                if (other.GridContacts is { Length: 0 })
                    continue;
                var left = new GridFixtures(chunk, a.Fixtures);
                while (left.MoveNext(out var idA, out var fixtureA))
                {
                    if (!fixtureA.Hard || fixtureA.Shape is not PolygonShape { VertexCount: 4 } shapeA)
                        continue;
                    var right = new GridFixtures(other, b.Fixtures);
                    while (right.MoveNext(out var idB, out var fixtureB))
                    {
                        if (!fixtureB.Hard || fixtureB.Shape is not PolygonShape { VertexCount: 4 } shapeB ||
                            !ShouldCollide(fixtureA, fixtureB) || _rejected.Contains((fixtureA, fixtureB)) ||
                            fixtureA.Contacts.TryGetValue(fixtureB, out var contact) && !ValidContact(contact))
                            continue;
                        if (!HullMotion.Impact(a.Motion, shapeA, b.Motion, shapeB, from, MathF.BitIncrement(earliest), out var time) || time >= 1)
                            continue;
                        if (time < earliest)
                        {
                            earliest = time;
                            _earliest.Clear();
                        }
                        _earliest.Add(new Hit(i, j, idA, idB, fixtureA, fixtureB, a.Revision, b.Revision, time));
                    }
                }
            }
        }
        foreach (var hit in _earliest)
            _hits.Enqueue(hit, (hit.Time, a.Body.Comp2.MapID.Value));
        _earliest.Clear();
    }
}
// Mono End
