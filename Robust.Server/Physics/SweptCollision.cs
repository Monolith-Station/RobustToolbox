// Mono Start
// SPDX-FileCopyrightText: 2026 kasature90 (Monolith ProjectileSystem.Sweep)
// SPDX-License-Identifier: MPL-2.0
using System;
using System.Collections.Generic;
using System.Numerics;
using Robust.Server.GameObjects;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Systems;
using Pose = Robust.Shared.Physics.Transform;

namespace Robust.Server.Physics;

public abstract class SweptCollision<T> where T : Component
{
    private IEntityManager _entities;
    private SharedPhysicsSystem _physics;
    private SharedTransformSystem _transform;
    private EntityLookupSystem _lookup;
    private string _fixtureId;
    private Cast _cast;
    private List<Body> _bodies = new();
    private List<(EntityUid Uid, MapGridComponent Grid, TransformComponent Xform, Pose Start, PhysicsComponent Physics)> _grids = new();
    private Dictionary<EntityUid, (HullMotion Path, Pose After)> _motion = new();
    private Dictionary<MapId, float> _gridDrift = new();
    private Dictionary<EntityUid, (TransformComponent Xform, MapCoordinates Start)> _hard = new();
    private Dictionary<MapId, float> _bodyDrift = new();

    protected SweptCollision(IEntityManager entities, string fixtureId)
    {
        _entities = entities;
        _physics = entities.System<SharedPhysicsSystem>();
        _transform = entities.System<SharedTransformSystem>();
        _lookup = entities.System<EntityLookupSystem>();
        _fixtureId = fixtureId;
    }

    protected abstract bool TryStart(Entity<T> body, out Vector2 launchOffset);
    protected abstract bool IsActive(Entity<T> body);
    protected abstract bool ShouldSweep(float distance, float stepTime, Box2 bounds);
    protected abstract bool CanHit(Entity<T> body, EntityUid other);
    protected virtual bool ShouldPassThrough(Entity<T> body, EntityUid other) => false;

    public void BeforeSolve(float stepTime)
    {
        _bodies.Clear();
        _grids.Clear();
        _motion.Clear();
        _gridDrift.Clear();
        _hard.Clear();
        _bodyDrift.Clear();
        if (stepTime <= 0)
            return;

        var query = _entities.EntityQueryEnumerator<T, PhysicsComponent, TransformComponent, FixturesComponent>();
        while (query.MoveNext(out var uid, out var component, out var physics, out var xform, out var fixtures))
        {
            if (!physics.Awake || !physics.CanCollide || _entities.IsQueuedForDeletion(uid) ||
                !fixtures.Fixtures.TryGetValue(_fixtureId, out var fixture) || !TryStart((uid, component), out var launch))
                continue;

            var body = new Body((uid, component), xform, fixture, _transform.GetMapCoordinates(xform));
            if (launch != Vector2.Zero)
            {
                var pose = _physics.GetPhysicsTransform(uid, xform);
                pose.Position = body.Start.Position + launch;
                var position = Sweep(body, pose, 0f);
                _transform.SetWorldPosition((uid, xform), position);
                body.Start = new MapCoordinates(position, xform.MapID);
            }

            _bodies.Add(body);
            if (physics.Hard)
                _hard.Add(uid, (xform, body.Start));
            _gridDrift.TryAdd(body.Start.MapId, 0f);
        }

        if (_bodies.Count == 0)
            return;

        var grids = _entities.EntityQueryEnumerator<MapGridComponent, PhysicsComponent, TransformComponent>();
        while (grids.MoveNext(out var uid, out var grid, out var physics, out var xform))
        {
            if (physics.Awake && _gridDrift.ContainsKey(xform.MapID))
                _grids.Add((uid, grid, xform, _physics.GetPhysicsTransform(uid, xform), physics));
        }
    }

    public void AfterSolve(float stepTime)
    {
        foreach (var (uid, grid, xform, before, physics) in _grids)
        {
            if (grid.Deleted || xform.Deleted || physics.Deleted)
                continue;

            var after = _physics.GetPhysicsTransform(uid, xform);
            if (_physics is not PhysicsSystem server || !server.TryGetSweep(uid, before, after, out var path))
            {
                var turn = MathF.IEEERemainder(after.Quaternion2D.Angle - before.Quaternion2D.Angle, MathF.Tau);
                path = new HullMotion(before, physics.LocalCenter, after.Position - before.Position, turn, grid.LocalAABB);
            }
            TrackGrid(uid, xform.MapID, path, after);
        }

        if (_bodies.Count > 0 && _physics is PhysicsSystem system)
        {
            foreach (var uid in system.ImpactedGrids)
            {
                if (_motion.ContainsKey(uid) || !_entities.TryGetComponent(uid, out TransformComponent? xform) || !_gridDrift.ContainsKey(xform.MapID))
                    continue;
                var after = _physics.GetPhysicsTransform(uid, xform);
                if (system.TryGetSweep(uid, null, after, out var path))
                    TrackGrid(uid, xform.MapID, path, after);
            }
        }

        foreach (var (xform, start) in _hard.Values)
        {
            if (xform.Deleted || xform.MapID != start.MapId)
                continue;

            var drift = Vector2.Distance(start.Position, _transform.GetWorldPosition(xform));
            if (drift > _bodyDrift.GetValueOrDefault(start.MapId))
                _bodyDrift[start.MapId] = drift;
        }

        foreach (var body in _bodies)
        {
            if (body.Entity.Comp.Deleted || body.Xform.Deleted || body.Xform.MapID != body.Start.MapId ||
                _entities.IsQueuedForDeletion(body.Entity.Owner) || !IsActive(body.Entity))
                continue;

            var pose = _physics.GetPhysicsTransform(body.Entity.Owner, body.Xform);
            var position = Sweep(body, pose, stepTime);
            if (position != pose.Position)
                _transform.SetWorldPosition((body.Entity.Owner, body.Xform), position);
        }
    }

    private void TrackGrid(EntityUid uid, MapId map, in HullMotion path, Pose after)
    {
        Box2? local = null;
        if ((path.Turn != 0 || path.History != null) && _entities.TryGetComponent(uid, out BroadphaseComponent? grid))
            local = grid.FixtureBounds;

        var drift = path.FixtureReach(local);
        if (path.History is { } history)
        {
            foreach (var part in history)
                drift += part.FixtureReach(local);
        }
        if (drift == 0)
            return;
        _motion.Add(uid, (path, after));
        if (drift > _gridDrift.GetValueOrDefault(map))
            _gridDrift[map] = drift;
    }

    private record struct Body(Entity<T> Entity, TransformComponent Xform, Fixture Fixture, MapCoordinates Start);

    private struct Cast
    {
        public Body Body;
        public Pose Pose;
        public Vector2 End;
        public Vector2 Position;
        public float Earliest;
        public bool Launch;
    }

    private Vector2 Sweep(in Body body, Pose pose, float stepTime)
    {
        var end = pose.Position;
        var bounds = body.Fixture.Shape.ComputeAABB(pose, 0);
        var map = body.Start.MapId;
        var drift = _gridDrift.GetValueOrDefault(map);
        var bodyDrift = _bodyDrift.GetValueOrDefault(map);
        var launch = stepTime == 0f;
        if (!launch && !ShouldSweep(Vector2.Distance(body.Start.Position, end) + MathF.Max(drift, bodyDrift), stepTime, bounds))
            return end;

        var swept = bounds.Union(bounds.Translated(body.Start.Position - end));
        var filter = new QueryFilter { LayerBits = body.Fixture.CollisionLayer, MaskBits = body.Fixture.CollisionMask };
        _cast = new Cast { Body = body, Pose = pose, Position = end, End = end, Earliest = 1f, Launch = launch };
        var state = this;
        var more = true;
        if (bodyDrift > drift)
        {
            filter.Flags = QueryFlags.Dynamic;
            more = _lookup.ForEachFixtureIntersecting(map, swept.Enlarged(bodyDrift), ref state, new Visitor(), new FixtureQueryArgs(filter, Approximate: true));
            filter.Flags = QueryFlags.Static;
        }

        if (more)
            _lookup.ForEachFixtureIntersecting(map, swept.Enlarged(drift), ref state, new Visitor(), new FixtureQueryArgs(filter, Approximate: true));
        _cast.Body = default;
        return _cast.Position;
    }

    private struct Visitor : IFixtureQueryCallback<SweptCollision<T>>
    {
        public bool Invoke(ref SweptCollision<T> system, in FixtureProxy other) => system.Visit(other);
    }

    private bool Visit(FixtureProxy other)
    {
        ref var cast = ref _cast;
        ref var body = ref cast.Body;
        if (other.Entity == body.Entity.Owner || _entities.IsQueuedForDeletion(other.Entity) ||
            !CanHit(body.Entity, other.Entity))
            return true;

        var target = _physics.GetPhysicsTransform(other.Entity, other.Xform);
        var origin = body.Start.Position;
        if (!cast.Launch && _hard.TryGetValue(other.Entity, out var moving) && moving.Start.MapId == body.Start.MapId)
            origin += target.Position - moving.Start.Position;
        else if (other.Xform.GridUid is { } grid && _motion.TryGetValue(grid, out var motion))
        {
            if (motion.Path.Turn != 0 || motion.Path.History != null)
            {
                for (var i = 0; i < motion.Path.Parts; i++)
                {
                    var part = motion.Path.Part(i);
                    if (part.From >= cast.Earliest || VisitMovingGrid(other, target, in part, motion.After))
                        break;
                }
                return true;
            }
            origin += motion.Path.Travel;
        }

        var delta = cast.End - origin;
        cast.Pose.Position = origin;
        if (!SweepGeometry.TrySweep(body.Fixture.Shape, cast.Pose, other.Fixture.Shape, target, delta, cast.Earliest, out var enter, out var exit) ||
            enter >= cast.Earliest || enter <= 0 && !cast.Launch || ShouldPassThrough(body.Entity, other.Entity))
            return true;

        if (enter <= 0)
        {
            cast.Position = origin;
            return false;
        }

        cast.Earliest = enter;
        var inset = MathF.Min((exit - enter) * 0.5f, PhysicsConstants.LinearSlop / delta.Length());
        cast.Position = origin + delta * (enter + inset);
        return true;
    }

    private bool VisitMovingGrid(FixtureProxy other, Pose target, in HullMotion path, Pose after)
    {
        ref var cast = ref _cast;
        ref var body = ref cast.Body;
        var start = body.Start.Position;
        var segments = path.RelativeSegments(start, cast.End - start);
        var from = path.From;
        var origin = Pose.Mul(after, Pose.MulT(path.Start, Vector2.Lerp(start, cast.End, from)));
        for (var i = 1; from < cast.Earliest && i <= segments; i++)
        {
            var t = i == segments ? path.Stop : path.From + (path.Stop - path.From) * (i / (float) segments);
            var end = t == 1 ? cast.End : Pose.Mul(after, Pose.MulT(path.At(t), Vector2.Lerp(start, cast.End, t)));
            var delta = end - origin;
            cast.Pose.Position = origin;
            var limit = (cast.Earliest - from) / (t - from);
            if (SweepGeometry.TrySweep(body.Fixture.Shape, cast.Pose, other.Fixture.Shape, target, delta, limit, out var enter, out var exit) &&
                enter > 0 && enter < limit)
            {
                if (ShouldPassThrough(body.Entity, other.Entity))
                    return true;
                cast.Earliest = from + enter * (t - from);
                var inset = MathF.Min((exit - enter) * 0.5f, PhysicsConstants.LinearSlop / delta.Length());
                cast.Position = origin + delta * (enter + inset);
                return true;
            }
            origin = end;
            from = t;
        }
        return false;
    }
}
// Mono End
