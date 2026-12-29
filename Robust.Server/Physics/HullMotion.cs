// Mono Start
using System;
using System.Collections.Generic;
using System.Numerics;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Pose = Robust.Shared.Physics.Transform;

namespace Robust.Server.Physics;

internal struct HullMotion
{
    public Pose Start;
    public Vector2 Pivot;
    public Vector2 Center;
    public Vector2 Travel;
    public float Turn;
    public float From;
    public float Stop;
    public float Reach;
    public Box2 Bounds;
    public List<HullMotion>? History;

    public int Parts => (History?.Count ?? 0) + 1;
    public HullMotion Part(int i) => History != null && i < History.Count ? History[i] : this;

    public HullMotion(Pose start, Vector2 pivot, Vector2 delta, float turn, Box2 local, float from = 0)
    {
        Start = start;
        Pivot = pivot;
        Center = Pose.Mul(start, pivot);
        From = from;
        Stop = 1;
        var end = new Pose(start.Position + delta, start.Quaternion2D.Angle + turn);
        Turn = turn / (1 - from);
        Travel = (turn == 0 ? delta : Pose.Mul(end, pivot) - Center) / (1 - from);
        Reach = (Travel.Length() + AngularReach(local)) * (1 - from);
        Bounds = WorldBounds(local);
    }

    public Pose At(float time)
    {
        time = MathF.Min(time, Stop) - From;
        if (Turn == 0 || time == 0)
            return new Pose(Start.Position + time * Travel, Start.Quaternion2D);
        var rotation = new Quaternion2D(Start.Quaternion2D.Angle + Turn * time);
        return new Pose(Center + time * Travel - Pose.Mul(rotation, Pivot), rotation);
    }

    public int RelativeSegments(Vector2 start, Vector2 delta)
    {
        if (Turn == 0)
            return 1;
        var relative = start + From * delta - Center;
        var travel = delta - Travel;
        var arm = MathF.Max(relative.Length(), (relative + travel * (Stop - From)).Length());
        var angle = MathF.Abs(Turn);
        var curvature = angle * (2 * travel.Length() + angle * arm);
        return Math.Clamp((int)MathF.Ceiling((Stop - From) * MathF.Sqrt(curvature / (2 * PhysicsConstants.LinearSlop))), 1, 256);
    }

    private float AngularReach(Box2 box) => Turn == 0 ? 0 :
        MathF.Abs(Turn) * Vector2.Max(Vector2.Abs(box.BottomLeft - Pivot), Vector2.Abs(box.TopRight - Pivot)).Length();

    public float FixtureReach(Box2? local)
    {
        var reach = Reach / (1 - From);
        if (Turn != 0 && local is { } bounds)
            reach = MathF.Max(reach, Travel.Length() + AngularReach(bounds));
        return reach * (Stop - From);
    }

    public Box2 WorldBounds(Box2 local)
    {
        var first = TransformBox(local, Start, false);
        var duration = Stop - From;
        return first.Union(first.Translated(Travel * duration)).Enlarged(AngularReach(local) * duration + PhysicsConstants.PolygonRadius);
    }

    public Box2 LocalBounds(Box2 world) => TransformBox(world.Enlarged(Reach + PhysicsConstants.PolygonRadius), Start, true);

    private static Box2 TransformBox(Box2 box, Pose pose, bool inverse)
    {
        var center = inverse ? Pose.MulT(pose, box.Center) : Pose.Mul(pose, box.Center);
        var extents = box.Extents;
        var projected = extents * MathF.Abs(pose.Quaternion2D.C) + new Vector2(extents.Y, extents.X) * MathF.Abs(pose.Quaternion2D.S);
        return new Box2(center - projected, center + projected);
    }

    public static bool Impact(in HullMotion a, PolygonShape shapeA, in HullMotion b, PolygonShape shapeB,
        float from, float limit, out float time)
    {
        time = from;
        var boxA = Box2.Union(shapeA.Vertices[0], shapeA.Vertices[2]);
        var boxB = Box2.Union(shapeB.Vertices[0], shapeB.Vertices[2]);
        var spinA = a.Turn;
        var spinB = b.Turn;
        var acceleration = MathF.Abs(spinA) * a.AngularReach(boxA) + MathF.Abs(spinB) * b.AngularReach(boxB);
        var delta = b.Travel - a.Travel;
        var skin = shapeA.Radius + shapeB.Radius;
        const float inset = PhysicsConstants.LinearSlop / 8;
        for (var i = 0; i < 96 && time < limit; i++)
        {
            var pa = a.At(time);
            var pb = b.At(time);
            var offset = Pose.Mul(pb, boxB.Center) - Pose.Mul(pa, boxA.Center);
            var qa = pa.Quaternion2D;
            var qb = pb.Quaternion2D;
            var c = MathF.Abs(qa.C * qb.C + qa.S * qb.S);
            var s = MathF.Abs(qa.C * qb.S - qa.S * qb.C);
            var ea = boxA.Extents;
            var eb = boxB.Extents;
            var distancesA = Vector2.Abs(Pose.MulT(qa, offset)) - ea - c * eb - s * new Vector2(eb.Y, eb.X);
            var distancesB = Vector2.Abs(Pose.MulT(qb, offset)) - eb - c * ea - s * new Vector2(ea.Y, ea.X);
            var gap = Vector2.Max(distancesA, distancesB);
            var separation = MathF.Max(gap.X, gap.Y) - skin;
            if (i == 0 && separation <= 0)
            {
                skin += separation - 2 * PhysicsConstants.LinearSlop;
                separation = 2 * PhysicsConstants.LinearSlop;
            }
            if (separation <= -inset * 0.5f)
                return true;

            var axis = gap.X >= gap.Y
                ? distancesA.X >= distancesB.X ? new Vector2(qa.C, qa.S) : new Vector2(qb.C, qb.S)
                : distancesA.Y >= distancesB.Y ? new Vector2(-qa.S, qa.C) : new Vector2(-qb.S, qb.C);
            axis *= MathF.CopySign(1f, Vector2.Dot(offset, axis));
            var closing = -Vector2.Dot(delta, axis);
            var distance = separation + inset;
            if (acceleration == 0)
            {
                if (closing <= 0)
                    return false;
                time += distance / closing;
                continue;
            }
            closing += AngularApproach(boxA, a.Pivot, spinA, Pose.MulT(qa, axis));
            closing += AngularApproach(boxB, b.Pivot, spinB, Pose.MulT(qb, -axis));
            var root = MathF.Sqrt(closing * closing + 2 * acceleration * distance);
            time += closing >= 0 ? 2 * distance / (root + closing) : (root - closing) / acceleration;
        }
        return false;
    }

    private static float AngularApproach(Box2 box, Vector2 pivot, float spin, Vector2 axis)
    {
        var direction = new Vector2(axis.Y, -axis.X) * spin;
        return Vector2.Dot(box.Center - pivot, direction) + Vector2.Dot(box.Extents, Vector2.Abs(direction));
    }
}
// Mono End
