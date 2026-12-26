// Mono Start
// SPDX-FileCopyrightText: 2026 kasature90 (Monolith ProjectileSystem.Sweep)
// SPDX-License-Identifier: MPL-2.0
using System;
using System.Collections.Generic;
using System.Numerics;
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
    private List<(EntityUid Uid, MapGridComponent Grid, TransformComponent Xform, Pose Start)> _grids = new();
    private Dictionary<EntityUid, (Pose Before, Pose After)> _motion = new();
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
                _grids.Add((uid, grid, xform, _physics.GetPhysicsTransform(uid, xform)));
        }
    }

    public void AfterSolve(float stepTime)
    {
        foreach (var (uid, grid, xform, before) in _grids)
        {
            if (grid.Deleted || xform.Deleted)
                continue;

            var after = _physics.GetPhysicsTransform(uid, xform);
            var drift = Vector2.Distance(before.Position, after.Position);
            var rotation = new Vector2(after.Quaternion2D.C - before.Quaternion2D.C, after.Quaternion2D.S - before.Quaternion2D.S);
            if (rotation != Vector2.Zero)
            {
                var bounds = grid.LocalAABB;
                var radius = Vector2.Max(Vector2.Abs(bounds.BottomLeft), Vector2.Abs(bounds.TopRight)).Length();
                drift += radius * rotation.Length();
            }

            if (drift == 0)
                continue;

            _motion.Add(uid, (before, after));
            if (drift > _gridDrift.GetValueOrDefault(xform.MapID))
                _gridDrift[xform.MapID] = drift;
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
            origin = Pose.Mul(motion.After, Pose.MulT(motion.Before, origin));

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
}
// Mono End
