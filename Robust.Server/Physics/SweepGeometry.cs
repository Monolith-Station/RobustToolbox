// Mono Start
// SPDX-FileCopyrightText: 2026 kasature90 (Monolith ProjectileSystem.Sweep)
// SPDX-License-Identifier: MPL-2.0
using System;
using System.Numerics;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Pose = Robust.Shared.Physics.Transform;

namespace Robust.Server.Physics;

internal static class SweepGeometry
{
    internal static bool TrySweep(IPhysShape shot, Pose start, IPhysShape target, Pose other, Vector2 delta,
        float limit, out float enter, out float exit)
    {
        enter = float.NegativeInfinity;
        exit = 1f;
        Span<Vector2> a = stackalloc Vector2[PhysicsConstants.MaxPolygonVertices];
        Span<Vector2> b = stackalloc Vector2[PhysicsConstants.MaxPolygonVertices];
        start.Position -= other.Position;
        other.Position = Vector2.Zero;
        a = a[..GetPoints(shot, start, a)];
        b = b[..GetPoints(target, other, b)];
        if (a.IsEmpty || b.IsEmpty)
            return false;

        var radius = shot.Radius + target.Radius;
        if (a.Length > 1 && b.Length > 1)
            radius *= 0.5f;

        if (!ClipFaces(a, b, -delta, radius, limit, ref enter, ref exit) ||
            !ClipFaces(b, a, delta, radius, limit, ref enter, ref exit))
            return false;

        if (a.Length == 1)
            return ClipCorner(a[0], b, delta, radius, ref enter, ref exit);
        if (b.Length == 1)
            return ClipCorner(b[0], a, -delta, radius, ref enter, ref exit);
        return true;
    }

    private static int GetPoints(IPhysShape shape, Pose pose, Span<Vector2> points)
    {
        if (shape is PhysShapeCircle circle)
        {
            points[0] = Pose.Mul(pose, circle.Position);
            return 1;
        }

        if (shape is not PolygonShape polygon)
            return 0;

        for (var i = 0; i < polygon.VertexCount; i++)
            points[i] = Pose.Mul(pose, polygon.Vertices[i]);
        return polygon.VertexCount;
    }

    private static bool ClipFaces(ReadOnlySpan<Vector2> faces, ReadOnlySpan<Vector2> points, Vector2 delta,
        float radius, float limit, ref float enter, ref float exit)
    {
        if (faces.Length == 1)
            return true;

        var previous = faces[^1];
        foreach (var vertex in faces)
        {
            var edge = vertex - previous;
            previous = vertex;
            var normal = new Vector2(edge.Y, -edge.X);
            var distance = float.PositiveInfinity;
            foreach (var point in points)
                distance = MathF.Min(distance, Vector2.Dot(normal, point - vertex));
            distance -= radius * edge.Length();
            var approach = -Vector2.Dot(normal, delta);
            if (approach > 0)
                enter = MathF.Max(enter, distance / approach);
            else if (approach < 0)
                exit = MathF.Min(exit, distance / approach);
            else if (distance > 0)
                return false;

            if (exit < 0 || enter > exit || enter >= limit)
                return false;
        }
        return true;
    }

    private static bool ClipCorner(Vector2 center, ReadOnlySpan<Vector2> points, Vector2 delta, float radius,
        ref float enter, ref float exit)
    {
        var atEntry = center + delta * MathF.Max(enter, 0);
        for (var i = 0; i < points.Length; i++)
        {
            var vertex = points[i];
            var offset = atEntry - vertex;
            if (Vector2.Dot(offset, points[(i + 1) % points.Length] - vertex) > 0 ||
                Vector2.Dot(offset, points[(i + points.Length - 1) % points.Length] - vertex) > 0)
                continue;

            var relative = center - vertex;
            var a = delta.LengthSquared();
            var b = Vector2.Dot(relative, delta);
            var c = relative.LengthSquared() - radius * radius;
            if (a == 0)
                return c <= 0;

            var d = b * b - a * c;
            if (d < 0)
                return false;

            var root = MathF.Sqrt(d);
            enter = MathF.Max(enter, (-b - root) / a);
            exit = MathF.Min(exit, (-b + root) / a);
            return enter <= exit && exit >= 0;
        }
        return true;
    }
}
// Mono End
