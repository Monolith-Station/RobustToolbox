// Mono Start
using System;
using System.Collections.Generic;
using System.Numerics;
using Robust.Server.Physics;
using Robust.Shared.GameObjects;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Dynamics.Contacts;
using Robust.Shared.Physics.Dynamics.Joints;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Utility;

namespace Robust.Server.GameObjects;

public sealed partial class PhysicsSystem
{
    private const int MaxHullImpacts = 16;
    private IslandData _impact = new(-1, false, new(), new(), new(), new());
    private List<int> _changedHulls = new();
    private HashSet<Contact> _support = new(ReferenceEqualityComparer.Instance);
    private HashSet<Joint> _joints = new(ReferenceEqualityComparer.Instance);
    private Dictionary<Joint, Joint> _solverJoints = new(ReferenceEqualityComparer.Instance);
    private int _batch;

    private void ClearImpact()
    {
        _impact.Bodies.Clear();
        _impact.Contacts.Clear();
        _impact.Joints.Clear();
        _impact.BrokenJoints.Clear();
        _changedHulls.Clear();
        _support.Clear();
        _joints.Clear();
    }

    private bool CurrentHit(in Hit hit, int map)
    {
        var a = _hulls[hit.A];
        var b = _hulls[hit.B];
        return a.Revision == hit.RevisionA && b.Revision == hit.RevisionB && CanSweep(in a) && CanSweep(in b) &&
               a.Body.Comp2.MapID.Value == map && b.Body.Comp2.MapID.Value == map;
    }

    private static bool CurrentFixture(in Hull hull, string id, Fixture fixture)
    {
        if (!fixture.Hard || !hull.Fixtures.Fixtures.TryGetValue(id, out var source))
            return false;
        if (source.GridParts == null)
            return ReferenceEquals(source, fixture);
        foreach (var part in source.GridParts.Parts)
        {
            if (ReferenceEquals(part, fixture))
                return true;
        }
        return false;
    }

    private void AddImpact(in Hit hit, int map)
    {
        if (!CurrentHit(in hit, map))
            return;
        var a = _hulls[hit.A];
        var b = _hulls[hit.B];
        if (!ShouldCollideJoints(a.Body.Owner, b.Body.Owner))
            return;
        if (!CurrentFixture(in a, hit.IdA, hit.FixtureA) || !CurrentFixture(in b, hit.IdB, hit.FixtureB) ||
            !ShouldCollide(hit.FixtureA, hit.FixtureB))
        {
            _rejected.Add((hit.FixtureA, hit.FixtureB));
            _retry.Add((hit.A, hit.B));
            return;
        }
        if (!hit.FixtureA.Contacts.TryGetValue(hit.FixtureB, out var contact))
        {
            if (!ShouldCollideSlow(a.Body.Owner, b.Body.Owner, a.Body.Comp1, b.Body.Comp1, hit.FixtureA, hit.FixtureB,
                    a.Body.Comp2, b.Body.Comp2) || !CurrentHit(in hit, map) ||
                !CurrentFixture(in a, hit.IdA, hit.FixtureA) || !CurrentFixture(in b, hit.IdB, hit.FixtureB) ||
                !ShouldCollide(hit.FixtureA, hit.FixtureB) || !ShouldCollideJoints(a.Body.Owner, b.Body.Owner))
            {
                _rejected.Add((hit.FixtureA, hit.FixtureB));
                _retry.Add((hit.A, hit.B));
                return;
            }
            if (!hit.FixtureA.Contacts.ContainsKey(hit.FixtureB))
                LinkPair(a.Body, b.Body, hit.IdA, hit.IdB, hit.FixtureA, 0, hit.FixtureB, 0, ContactFlags.Grid);
            if (!hit.FixtureA.Contacts.TryGetValue(hit.FixtureB, out contact))
                return;
        }
        if (!ValidContact(contact))
            return;
        _impact.MapUid = a.Body.Comp2.ParentUid;
        _support.Add(contact);
        AddImpactBody(hit.A);
        AddImpactBody(hit.B);
    }

    private void ResolveImpact(float time, Vector2[] positions, float[] angles,
        Vector2[] velocities, float[] angular, bool[] sleep, in SolverData data)
    {
        for (var i = 0; i < _changedHulls.Count; i++)
        {
            var hull = _hulls[_changedHulls[i]];
            var body = hull.Body;
            if (body.Comp1.BodyType == BodyType.Static)
                continue;
            foreach (var contact in body.Comp1.Contacts)
            {
                if (!contact.IsTouching || !ValidContact(contact) || !_support.Add(contact))
                    continue;
                if (!AddNeighbor(contact.OtherEnt(body.Owner)))
                    _support.Remove(contact);
            }
            if (!TryComp(body.Owner, out JointComponent? joints))
                continue;
            foreach (var joint in joints.Joints.Values)
            {
                if (!joint.Enabled || !_joints.Add(joint))
                    continue;
                var copy = _solverJoints.GetValueOrDefault(joint) ?? joint.Clone();
                var other = copy.BodyAUid == body.Owner ? copy.BodyBUid : copy.BodyAUid;
                if (copy.Enabled && AddNeighbor(other))
                    _impact.Joints.Add((joint, copy));
            }
        }

        foreach (var index in _changedHulls)
        {
            var hull = _hulls[index];
            if (hull.Body.Comp1.BodyType == BodyType.Static || !CanSweep(in hull))
                continue;
            SetAwake(hull.Body, true);
            SetLinearVelocity(hull.Body.Owner, hull.Velocity, body: hull.Body.Comp1);
            SetAngularVelocity(hull.Body.Owner, hull.Angular, body: hull.Body.Comp1);
            var pose = hull.Motion.At(time);
            _sweepTransforms.SetLocalPositionRotation(hull.Body.Owner, pose.Position, pose.Quaternion2D.Angle, hull.Body.Comp2);
        }

        foreach (var contact in _support)
        {
            if (!InImpact(contact))
                continue;
            var a = GetPhysicsTransform(contact.EntityA, contact.XformA);
            var b = GetPhysicsTransform(contact.EntityB, contact.XformB);
            var status = contact.Update(a, b, out _);
            var points = new FixedArray4<Vector2>();
            if (status == ContactStatus.StartTouching)
            {
                contact.GetWorldManifold(a, b, out var normal, points.AsSpan);
                points[2] = normal;
            }
            RunContactEvents(status, contact, points);
            if (contact.IsTouching && ValidContact(contact))
                _impact.Contacts.Add(contact);
        }
        var count = 0;
        foreach (var index in _changedHulls)
        {
            var hull = _hulls[index];
            var body = hull.Body.Comp1;
            if (CanSweep(in hull) && hull.Body.Comp2.ParentUid == _impact.MapUid)
            {
                _impact.Bodies[count++] = hull.Body;
                if (body.BodyType == BodyType.Dynamic)
                {
                    var dt = data.FrameTime * (1 - time);
                    if (body.Force != hull.Force)
                        SetLinearVelocity(hull.Body.Owner, body.LinearVelocity + (body.Force - hull.Force) * (dt * body.InvMass), body: body);
                    if (body.Torque != hull.Torque)
                        SetAngularVelocity(hull.Body.Owner, body.AngularVelocity + (body.Torque - hull.Torque) * (dt * body.InvI), body: body);
                }
                continue;
            }
            hull.Invalid = true;
            _hulls[index] = hull;
            if (hull.Offset < 0)
                continue;
            positions[hull.Offset] = default;
            angles[hull.Offset] = 0;
            velocities[hull.Offset] = body.LinearVelocity;
            angular[hull.Offset] = body.AngularVelocity;
            sleep[hull.Offset] = false;
        }
        _impact.Bodies.RemoveRange(count, _impact.Bodies.Count - count);
        for (var i = _impact.Contacts.Count - 1; i >= 0; i--)
        {
            var contact = _impact.Contacts[i];
            if (!contact.IsTouching || !InImpact(contact))
                _impact.Contacts.RemoveAt(i);
        }
        for (var i = _impact.Joints.Count - 1; i >= 0; i--)
        {
            var (original, copy) = _impact.Joints[i];
            if (!original.Enabled || !InImpact(copy.BodyAUid) || !InImpact(copy.BodyBUid) ||
                !TryComp(original.BodyAUid, out JointComponent? joints) ||
                !joints.Joints.TryGetValue(original.ID, out var current) || !ReferenceEquals(current, original))
                _impact.Joints.RemoveAt(i);
        }
        if (count == 0)
            return;
        SolveImpact(ref _impact, in data, 1 - time);

        for (var i = 0; i < _impact.Bodies.Count; i++)
        {
            var index = _hullIndex[_impact.Bodies[i].Owner];
            var hull = _hulls[index];
            var body = hull.Body;
            if (body.Comp1.BodyType == BodyType.Static)
                continue;
            if (hull.Offset >= 0)
            {
                positions[hull.Offset] = default;
                angles[hull.Offset] = 0;
                velocities[hull.Offset] = body.Comp1.LinearVelocity;
                angular[hull.Offset] = body.Comp1.AngularVelocity;
                sleep[hull.Offset] = false;
            }
            if (!CanSweep(in hull) || body.Comp2.ParentUid != _impact.MapUid)
            {
                hull.Invalid = true;
                _hulls[index] = hull;
                continue;
            }
            var previous = hull.Motion;
            var history = previous.History ?? (_paths.TryPop(out var saved) ? saved : new List<HullMotion>(2));
            previous.History = null;
            previous.Stop = time;
            if (time > previous.From)
                history.Add(previous);
            if (hull.Revision == 0)
                _impactedGrids.Add(body.Owner);
            var start = GetPhysicsTransform(body.Owner, body.Comp2);
            var (delta, turn, velocity, spin) = ImpactResult(i);
            if (++hull.Revision >= MaxHullImpacts)
            {
                delta = default;
                turn = 0;
            }
            hull.Velocity = velocity;
            hull.Angular = spin;
            var rotation = turn + ((float) body.Comp2.LocalRotation - start.Quaternion2D.Angle);
            var next = new HullMotion(start, body.Comp1.LocalCenter, delta, rotation, hull.Grid.LocalAABB, time) { History = history };
            var map = body.Comp2.MapID;
            if (next.Reach > _reach.GetValueOrDefault(map))
                _reach[map] = next.Reach;
            hull.Motion = next;
            _hulls[index] = hull;
            if (hull.Offset < 0)
                continue;
            positions[hull.Offset] = delta;
            angles[hull.Offset] = turn;
            velocities[hull.Offset] = velocity;
            angular[hull.Offset] = spin;
        }
        foreach (var index in _changedHulls)
        {
            var hull = _hulls[index];
            if (hull.Body.Comp1.BodyType != BodyType.Static && hull.Revision < MaxHullImpacts && CanSweep(in hull))
                QueueImpacts(index, time);
        }
    }

    private bool InImpact(EntityUid uid)
    {
        if (!_hullIndex.TryGetValue(uid, out var index))
            return false;
        var hull = _hulls[index];
        return hull.Batch == _batch && hull.Body.Comp2.ParentUid == _impact.MapUid && CanSweep(in hull);
    }

    private bool InImpact(Contact contact) => ValidContact(contact) && InImpact(contact.EntityA) && InImpact(contact.EntityB);

    private bool AddNeighbor(EntityUid uid)
    {
        if (!TryComp(uid, out MapGridComponent? grid))
            return false;
        var index = GetHullIndex(uid, grid);
        if (index < 0)
            return false;
        var hull = _hulls[index];
        if (hull.Body.Comp2.ParentUid != _impact.MapUid || !CanSweep(in hull))
            return false;
        AddImpactBody(index);
        return true;
    }

    private void AddImpactBody(int index)
    {
        var hull = _hulls[index];
        if (hull.Batch == _batch)
            return;
        hull.Batch = _batch;
        hull.Force = hull.Body.Comp1.Force;
        hull.Torque = hull.Body.Comp1.Torque;
        _hulls[index] = hull;
        _impact.Bodies.Add(hull.Body);
        _changedHulls.Add(index);
    }

    private void CommitWokenGrids()
    {
        foreach (var uid in _impactedGrids)
        {
            var hull = _hulls[_hullIndex[uid]];
            if (hull.Offset >= 0 || !CanSweep(in hull))
                continue;
            var pose = hull.Motion.At(1);
            SetLinearVelocity(uid, hull.Velocity, body: hull.Body.Comp1);
            SetAngularVelocity(uid, hull.Angular, body: hull.Body.Comp1);
            _sweepTransforms.SetLocalPositionRotation(uid, pose.Position, pose.Quaternion2D.Angle, hull.Body.Comp2);
        }
    }
}
// Mono End
