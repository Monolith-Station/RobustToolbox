// Mono Start
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Robust.Server.Physics;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.BroadPhase;
using Robust.Shared.Physics.Collision;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Dynamics.Contacts;
using Pose = Robust.Shared.Physics.Transform;

namespace Robust.Server.GameObjects;

public sealed partial class PhysicsSystem
{
    [Dependency] private SharedTransformSystem _sweepTransforms = default!;
    [Dependency] private IManifoldManager _sweepManifolds = default!;

    private const float ControllerSweepDistance = 0.25f;
    private Dictionary<EntityUid, int> _controllerOffsets = new();
    private List<ControllerPair> _controllerPairs = new();
    private List<(FixtureProxy Proxy, Vector2 Position, Vector2 Velocity)> _pushes = new();
    private record struct ControllerPair(FixtureProxy Controller, int Hull, BroadphaseComponent Tree);
    private record struct WallHit(FixtureProxy Controller, FixtureProxy Wall, float Time, Vector2 Push);

    private void AddDeckController(EntityUid uid, EntityUid grid, int offset)
    {
        if (!TryComp(uid, out FixturesComponent? fixtures) || !TryComp(grid, out BroadphaseComponent? tree))
            return;
        foreach (var fixture in fixtures.Fixtures.Values)
        {
            if (!fixture.Hard || fixture.ProxyCount == 0 || fixture.Shape is not PhysShapeCircle circle || circle.Position != Vector2.Zero)
                continue;
            _controllerOffsets[uid] = offset;
            _controllerPairs.Add(new ControllerPair(fixture.Proxies[0], -1, tree));
        }
    }

    private void FindStationaryWalls(Vector2[] positions)
    {
        foreach (var (uid, offset) in _controllerOffsets)
        {
            var delta = positions[offset];
            if (delta.LengthSquared() < ControllerSweepDistance * ControllerSweepDistance ||
                !TryComp(uid, out TransformComponent? xform) || xform.ParentUid != xform.MapUid ||
                !TryComp(uid, out FixturesComponent? fixtures))
                continue;
            foreach (var fixture in fixtures.Fixtures.Values)
            {
                if (!fixture.Hard || fixture.ProxyCount == 0 || fixture.Shape is not PhysShapeCircle circle || circle.Position != Vector2.Zero)
                    continue;
                var bounds = Box2.Union(xform.LocalPosition, xform.LocalPosition + delta).Enlarged(circle.Radius + PhysicsConstants.PolygonRadius);
                _nearby.Clear();
                _hullMaps.FindGridsIntersecting(xform.MapID, bounds, ref _nearby, approx: true, includeMap: false);
                foreach (var (gridUid, grid) in _nearby)
                {
                    var index = GetHullIndex(gridUid, grid);
                    if (index < 0 || _hulls[index].Invalid || _hulls[index].Motion.History != null || _hulls[index].Motion.Reach >= PhysicsConstants.LinearSlop ||
                        !TryComp(gridUid, out BroadphaseComponent? tree))
                        continue;
                    _controllerPairs.Add(new ControllerPair(fixture.Proxies[0], index, tree));
                }
            }
        }
        _nearby.Clear();
    }

    private void SweepControllers(int moving, float maxTravel, Vector2[] positions, Vector2[] velocities, bool[] sleep, in SolverData data)
    {
        _pushes.Clear();
        if (maxTravel >= ControllerSweepDistance)
            FindStationaryWalls(positions);
        for (var i = 0; i < moving; i++)
        {
            var hull = _hulls[i];
            if (hull.Invalid || hull.Motion.History == null && hull.Motion.Reach < PhysicsConstants.LinearSlop ||
                !TryComp(hull.Body.Comp2.MapUid, out BroadphaseComponent? map) ||
                !TryComp(hull.Body.Owner, out BroadphaseComponent? tree))
                continue;

            var bounds = hull.Motion.Bounds;
            if (tree.StaticTree is DynamicTreeBroadPhase broadphase)
            {
                if (broadphase.Tree.RootBounds is not { } local)
                    continue;
                bounds = hull.Motion.WorldBounds(local);
                if (hull.Motion.History is { } history)
                {
                    foreach (var part in history)
                        bounds = bounds.Union(part.WorldBounds(local));
                }
            }
            var state = (Pairs: _controllerPairs, Index: i, Tree: tree);
            map.DynamicTree.QueryAabb(ref state, static (ref (List<ControllerPair> Pairs, int Index, BroadphaseComponent Tree) s, in FixtureProxy p) =>
            {
                if (p.Body.BodyType == BodyType.KinematicController && p.Body.CanCollide && p.Fixture.Hard &&
                    p.Xform.ParentUid == p.Xform.MapUid && p.Fixture.Shape is PhysShapeCircle circle && circle.Position == Vector2.Zero)
                    s.Pairs.Add(new ControllerPair(p, s.Index, s.Tree));
                return true;
            }, bounds.Enlarged(maxTravel), true);
        }

        if (_controllerPairs.Count == 0)
            return;

        _controllerPairs.Sort(static (a, b) => a.Controller.Entity.CompareTo(b.Controller.Entity));
        var pairs = CollectionsMarshal.AsSpan(_controllerPairs);
        while (!pairs.IsEmpty)
        {
            var proxy = pairs[0].Controller;
            var count = 1;
            while (count < pairs.Length && pairs[count].Controller.Entity == proxy.Entity)
                count++;
            if (!proxy.Body.Deleted && !EntityManager.IsQueuedForDeletion(proxy.Entity))
                SweepController(pairs[..count], positions, velocities, sleep, in data);
            pairs = pairs[count..];
        }
        _controllerPairs.Clear();
    }

    private void SweepController(ReadOnlySpan<ControllerPair> pairs, Vector2[] positions, Vector2[] velocities,
        bool[] sleep, in SolverData data)
    {
        var proxy = pairs[0].Controller;
        var solved = _controllerOffsets.TryGetValue(proxy.Entity, out var index);
        var origin = proxy.Xform.LocalPosition;
        var delta = solved ? positions[index] : Vector2.Zero;
        var initial = delta;
        var from = 0f;
        var pushes = 0;
        while (pushes < 12 && from < 1)
        {
            var hit = new WallHit { Time = 1 };
            foreach (ref readonly var pair in pairs)
            {
                var motion = pair.Hull < 0 ? new HullMotion { Start = Pose.Empty, Stop = 1 } : _hulls[pair.Hull].Motion;
                for (var i = 0; i < motion.Parts; i++)
                {
                    var part = motion.Part(i);
                    if (part.From >= hit.Time)
                        break;
                    if (part.Stop > from)
                        FindWall(in pair, in part, origin, delta, MathF.Max(from, part.From), ref hit);
                }
            }
            if (hit.Time >= 1)
                break;
            var a = hit.Controller;
            var b = hit.Wall;
            if (!a.Fixture.Contacts.ContainsKey(b.Fixture))
            {
                if (ShouldCollideJoints(a.Entity, b.Entity))
                    AddPair(b.FixtureId, a.FixtureId, b, a);
                if (!a.Fixture.Contacts.ContainsKey(b.Fixture))
                {
                    _rejected.Add((a.Fixture, b.Fixture));
                    continue;
                }
            }
            pushes++;
            from = hit.Time;
            origin -= from * hit.Push;
            delta += hit.Push;
        }
        if (pushes == 0)
            return;
        var velocityChange = (delta - initial) * data.InvDt;
        if (pairs[0].Hull < 0)
        {
            positions[index] = origin + delta - proxy.Xform.LocalPosition;
            velocities[index] += _sweepTransforms.GetWorldRotation(proxy.Xform.ParentUid).RotateVec(velocityChange);
            sleep[index] = false;
            return;
        }
        var velocity = (solved ? velocities[index] : proxy.Body.LinearVelocity) + velocityChange;
        if (velocity.LengthSquared() > data.MaxLinearVelocity * data.MaxLinearVelocity)
            velocity = Vector2.Normalize(velocity) * data.MaxLinearVelocity;
        if (solved)
        {
            positions[index] = Vector2.Zero;
            sleep[index] = false;
        }
        _pushes.Add((proxy, origin + delta, velocity));
    }

    private void FindWall(in ControllerPair pair, in HullMotion motion, Vector2 origin, Vector2 delta, float from, ref WallHit hit)
    {
        var circle = (PhysShapeCircle) pair.Controller.Fixture.Shape;
        var start = Pose.MulT(motion.At(from), origin + from * delta);
        var segments = motion.RelativeSegments(origin, delta);
        for (var i = 1; from < hit.Time && i <= segments; i++)
        {
            var to = i == segments ? motion.Stop : motion.From + (motion.Stop - motion.From) * (i / (float) segments);
            if (to <= from)
                continue;
            var end = Pose.MulT(motion.At(to), origin + to * delta);
            var state = new WallCast(this, pair.Controller, start, end - start, from, to, hit);
            var bounds = Box2.Union(start, end).Enlarged(circle.Radius + PhysicsConstants.PolygonRadius);
            pair.Tree.StaticTree.QueryAabb(ref state, static (ref WallCast cast, in FixtureProxy wall) => cast.Visit(wall), bounds, true);
            if (state.Hit.Time < hit.Time)
            {
                hit = state.Hit;
                hit.Push = Pose.Mul(motion.At(hit.Time).Quaternion2D, hit.Push);
                return;
            }
            from = to;
            start = end;
        }
    }

    private struct WallCast(PhysicsSystem system, FixtureProxy player, Vector2 start, Vector2 delta, float from, float to, WallHit hit)
    {
        public WallHit Hit = hit;

        public bool Visit(FixtureProxy wall)
        {
            if (!wall.Fixture.Hard || !wall.Body.CanCollide || wall.Xform.ParentUid != wall.Xform.GridUid ||
                !ShouldCollide(player.Fixture, wall.Fixture) || system._rejected.Contains((player.Fixture, wall.Fixture)) ||
                system.EntityManager.IsQueuedForDeletion(wall.Entity) ||
                wall.Fixture.Contacts.TryGetValue(player.Fixture, out var contact) &&
                (!contact.Enabled || contact.Deleting || (contact.Flags & ContactFlags.Filter) != 0))
                return true;

            var circle = (PhysShapeCircle) player.Fixture.Shape;
            var target = new Pose(wall.Xform.LocalPosition, wall.Xform.LocalRotation);
            var pose = new Pose(start, 0f);
            var limit = (Hit.Time - from) / (to - from);
            if (!SweepGeometry.TrySweep(circle, pose, wall.Fixture.Shape, target, delta, limit, out var enter, out var exit))
                return true;
            enter = MathF.Max(enter, 0);
            if (enter >= limit || delta.LengthSquared() == 0)
                return true;
            if (enter > 0)
                enter += MathF.Min((exit - enter) * 0.5f, PhysicsConstants.LinearSlop * 0.5f / delta.Length());
            if (enter >= limit)
                return true;
            pose.Position += delta * enter;
            Vector2 normal;
            if (wall.Fixture.Shape is PolygonShape polygon)
            {
                var manifold = new Manifold();
                system._sweepManifolds.CollidePolygonAndCircle(ref manifold, polygon, target, circle, pose);
                if (manifold.PointCount == 0)
                    return true;
                normal = Pose.Mul(target.Quaternion2D, manifold.LocalNormal);
            }
            else if (wall.Fixture.Shape is PhysShapeCircle other)
                normal = Vector2.Normalize(pose.Position - Pose.Mul(target, other.Position));
            else
                return true;

            var closing = -Vector2.Dot(delta, normal) / (to - from);
            if (closing > PhysicsConstants.LinearSlop)
                Hit = new WallHit(player, wall, MathF.Min(to, from + enter * (to - from)), normal * closing);
            return true;
        }
    }

    internal override void CommitSweeps()
    {
        CommitWokenGrids();
        foreach (var (proxy, position, velocity) in _pushes)
        {
            if (proxy.Body.Deleted || !proxy.Body.CanCollide || proxy.Xform.ParentUid != proxy.Xform.MapUid ||
                EntityManager.IsQueuedForDeletion(proxy.Entity))
                continue;
            SetLinearVelocity(proxy.Entity, velocity, body: proxy.Body);
            _sweepTransforms.SetWorldPosition((proxy.Entity, proxy.Xform), position);
        }
        _pushes.Clear();
    }
}
// Mono End
