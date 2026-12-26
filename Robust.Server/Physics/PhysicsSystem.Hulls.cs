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
        FixturesComponent Fixtures, HullMotion Motion, int Offset, int Group)
    {
        public HullMotion Motion = Motion;
    }

    private record struct Hit(int A, int B, string IdA, string IdB, Fixture FixtureA, Fixture FixtureB, float Time);

    private List<Hull> _hulls = new();
    private Dictionary<EntityUid, int> _hullIndex = new();
    private Dictionary<MapId, float> _reach = new();
    private List<Entity<MapGridComponent>> _nearby = new();
    private List<(int A, int B)> _pairs = new();
    private HashSet<(Fixture, Fixture)> _rejected = new();

    internal bool TryGetSweep(EntityUid uid, Transform start, Transform end, out HullMotion motion)
    {
        motion = default;
        if (!_hullIndex.TryGetValue(uid, out var i))
            return false;
        motion = _hulls[i].Motion;
        if (motion.Start.Position != start.Position || motion.Start.Quaternion2D.Angle != start.Quaternion2D.Angle)
            return false;
        var expected = motion.At(1);
        return Vector2.DistanceSquared(expected.Position, end.Position) <= PhysicsConstants.LinearSlop * PhysicsConstants.LinearSlop &&
               MathF.Abs(MathF.IEEERemainder(expected.Quaternion2D.Angle - end.Quaternion2D.Angle, MathF.Tau)) < 0.00001f;
    }

    internal override void SweepBodies(ReadOnlySpan<IslandData> islands, Vector2[] positions, float[] angles,
        Vector2[] velocities, bool[] sleep, in SolverData data)
    {
        _controllerOffsets.Clear();
        _controllerPairs.Clear();
        var controllerTravel = 0f;
        _hulls.Clear();
        _hullIndex.Clear();
        _reach.Clear();
        _pairs.Clear();
        _rejected.Clear();
        var fast = false;
        foreach (ref readonly var island in islands)
        {
            var firstHull = _hulls.Count;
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
                var group = island.Joints.Count > 0 ? _hulls.Count : -1;
                _hullIndex.Add(body.Owner, _hulls.Count);
                _hulls.Add(new Hull(body, grid, fixtures, motion, index, group));
                if (motion.Reach > _reach.GetValueOrDefault(xform.MapID))
                    _reach[xform.MapID] = motion.Reach;
                fast |= motion.Reach >= grid.TileSize * 0.25f;
            }
            if (island.Joints.Count > 0 && _hulls.Count - firstHull > 1)
                GroupConnectedHulls(in island, firstHull);
        }

        var moving = _hulls.Count;
        if (fast)
            SweepGrids(moving, positions, angles, sleep);
        SweepControllers(moving, MathF.Sqrt(controllerTravel), positions, velocities, sleep, in data);
    }

    private void GroupConnectedHulls(in IslandData island, int firstHull)
    {
        var hulls = CollectionsMarshal.AsSpan(_hulls);
        foreach (var (_, joint) in island.Joints)
        {
            if (!joint.Enabled || !_hullIndex.TryGetValue(joint.BodyAUid, out var a) ||
                !_hullIndex.TryGetValue(joint.BodyBUid, out var b))
                continue;
            while (hulls[a].Group != a)
                a = hulls[a].Group;
            while (hulls[b].Group != b)
                b = hulls[b].Group;
            hulls[Math.Max(a, b)].Group = Math.Min(a, b);
        }
        for (var i = firstHull; i < hulls.Length; i++)
            hulls[i].Group = hulls[hulls[i].Group].Group;
    }

    private int GetHullIndex(EntityUid uid, MapGridComponent grid)
    {
        if (_hullIndex.TryGetValue(uid, out var index))
            return index;
        if (!TryComp(uid, out PhysicsComponent? body) || !body.CanCollide ||
            !TryComp(uid, out FixturesComponent? fixtures) || !TryComp(uid, out TransformComponent? xform) ||
            xform.ParentUid != xform.MapUid)
            return -1;
        var motion = new HullMotion(GetPhysicsTransform(uid, xform), body.LocalCenter, default, 0, grid.LocalAABB) { Stop = 0 };
        index = _hulls.Count;
        _hullIndex.Add(uid, index);
        _hulls.Add(new Hull((uid, body, xform), grid, fixtures, motion, -1, -1));
        return index;
    }

    private void SweepGrids(int moving, Vector2[] positions, float[] angles, bool[] sleep)
    {
        for (var i = 0; i < moving; i++)
        {
            var a = _hulls[i];
            if (a.Motion.Reach < a.Grid.TileSize * 0.25f)
                continue;
            var map = a.Body.Comp2.MapID;
            _nearby.Clear();
            _hullMaps.FindGridsIntersecting(map, a.Motion.Bounds.Enlarged(_reach[map]), ref _nearby, approx: true, includeMap: false);
            foreach (var (uid, grid) in _nearby)
            {
                if (uid == a.Body.Owner)
                    continue;
                var j = GetHullIndex(uid, grid);
                if (j < 0)
                    continue;

                var b = _hulls[j];
                if (j < i && b.Motion.Reach >= grid.TileSize * 0.25f || !a.Motion.Bounds.Intersects(b.Motion.Bounds) ||
                    !ShouldCollideJoints(a.Body.Owner, uid))
                    continue;
                _pairs.Add((i, j));
            }
        }
        _nearby.Clear();
        if (_pairs.Count == 0)
            return;

        var hulls = CollectionsMarshal.AsSpan(_hulls);
        var from = 0f;
        while (from < 1f)
        {
            var best = new Hit { Time = 1f };
            foreach (var (i, j) in _pairs)
            {
                ref var a = ref hulls[i];
                ref var b = ref hulls[j];
                if (a.Motion.Stop < 1 && b.Motion.Stop < 1 || a.Grid.Deleted || b.Grid.Deleted ||
                    EntityManager.IsQueuedForDeletion(a.Body.Owner) || EntityManager.IsQueuedForDeletion(b.Body.Owner))
                    continue;
                if (a.Grid.ChunkCount <= b.Grid.ChunkCount)
                    FindImpact(i, j, in a, in b, from, ref best);
                else
                    FindImpact(j, i, in b, in a, from, ref best);
            }

            if (best.Time >= 1)
                break;
            ref var first = ref hulls[best.A];
            ref var second = ref hulls[best.B];
            if (!best.FixtureA.Contacts.ContainsKey(best.FixtureB))
            {
                AddPair(first.Body, second.Body, best.IdA, best.IdB, best.FixtureA, 0, best.FixtureB, 0,
                    first.Body.Comp1, second.Body.Comp1, ContactFlags.Grid);
                if (!best.FixtureA.Contacts.ContainsKey(best.FixtureB))
                {
                    _rejected.Add((best.FixtureA, best.FixtureB));
                    continue;
                }
            }

            from = best.Time;
            for (var k = 0; k < moving; k++)
            {
                ref var hull = ref hulls[k];
                if (hull.Motion.Stop < 1 || k != best.A && k != best.B &&
                    (hull.Group < 0 || hull.Group != first.Group && hull.Group != second.Group))
                    continue;
                hull.Motion.Stop = from;
                positions[hull.Offset] = hull.Motion.At(from).Position - hull.Motion.Start.Position;
                angles[hull.Offset] = hull.Motion.Turn * from;
                sleep[hull.Offset] = false;
            }
        }
    }

    private void FindImpact(int i, int j, in Hull a, in Hull b, float from, ref Hit best)
    {
        if (a.Motion.Turn == 0 && b.Motion.Turn == 0 && a.Motion.Stop == b.Motion.Stop &&
            a.Motion.Travel == b.Motion.Travel)
            return;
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
                            fixtureA.Contacts.TryGetValue(fixtureB, out var contact) && (!contact.Enabled ||
                            (contact.Flags & (ContactFlags.Filter | ContactFlags.Deleting | ContactFlags.RetiredGridPart)) != 0))
                            continue;
                        if (HullMotion.Impact(a.Motion, shapeA, b.Motion, shapeB, from, best.Time, out var time))
                            best = new Hit(i, j, idA, idB, fixtureA, fixtureB, time);
                    }
                }
            }
        }
    }
}
// Mono End
