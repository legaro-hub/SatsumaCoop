using System;
using UnityEngine;

namespace MSCCoop;

// Only the two installed native axe blade primitives. Reads inactive shapes without
// asking Collider.bounds or changing any transform, collider flag, or native action.
internal static class NativeLogCutGeometry
{
    const float FirstAngle = -5, LastAngle = 90, Step = 5, Tolerance = .01f;
    static readonly double ChordSagitta = 1 - Math.Cos(Step * Math.PI / 360);

    internal static bool MayContact(Transform pivot, Collider blade, Bounds target)
    {
        if (pivot == null || blade == null || blade.transform == null || !Valid(target)) return false;
        bool belongs = false;
        for (var t = blade.transform; t != null; t = t.parent) if (t == pivot) { belongs = true; break; }
        if (!belongs || !Finite(pivot.localPosition) || !Finite(pivot.localScale) || !Finite(pivot.localRotation) ||
            pivot.localScale.x == 0 || pivot.localScale.y == 0 || pivot.localScale.z == 0) return false;

        var parent = pivot.parent == null ? Matrix4x4.identity : pivot.parent.localToWorldMatrix;
        var relative = pivot.worldToLocalMatrix * blade.transform.localToWorldMatrix;
        if (!Finite(parent) || !Finite(relative)) return false;
        double stretch = LinearBound(parent);
        if (!(stretch > 0) || double.IsInfinity(stretch)) return false;

        Vector3 center;
        Vector3[] corners = null;
        double shapeRadius = 0, sweepRadius = 0;
        bool exactBox = false;
        if (blade is BoxCollider box)
        {
            if (!Finite(box.center) || !Finite(box.size) || box.size.x <= 0 || box.size.y <= 0 || box.size.z <= 0) return false;
            center = relative.MultiplyPoint3x4(box.center);
            corners = new Vector3[8];
            var half = box.size * .5f;
            for (int i = 0; i < 8; i++)
            {
                var point = box.center + new Vector3((i & 1) == 0 ? -half.x : half.x,
                    (i & 2) == 0 ? -half.y : half.y, (i & 4) == 0 ? -half.z : half.z);
                corners[i] = relative.MultiplyPoint3x4(point);
                if (!Finite(corners[i])) return false;
                sweepRadius = Math.Max(sweepRadius, Perpendicular(corners[i], pivot.localScale));
                shapeRadius = Math.Max(shapeRadius, Length(Scale(corners[i] - center, pivot.localScale)));
            }
            // PhysX boxes cannot shear. Under nonuniform ancestry use an enclosing
            // shape ball instead of assuming affine corners equal the native OBB.
            exactBox = Conformal(parent) && Conformal(relative) && Uniform(pivot.localScale);
            shapeRadius *= stretch;
            if (!exactBox) sweepRadius = Perpendicular(center, pivot.localScale);
        }
        else if (blade is SphereCollider sphere)
        {
            if (!Finite(sphere.center) || !Finite(sphere.radius) || sphere.radius <= 0) return false;
            center = relative.MultiplyPoint3x4(sphere.center);
            // Native sphere radius uses the largest transform axis. This bound
            // includes every future pivot angle and rotated/nonuniform parents.
            double axis = Math.Max(Length(Scale(relative.MultiplyVector(Vector3.right), pivot.localScale)),
                Math.Max(Length(Scale(relative.MultiplyVector(Vector3.up), pivot.localScale)),
                    Length(Scale(relative.MultiplyVector(Vector3.forward), pivot.localScale))));
            shapeRadius = sphere.radius * stretch * axis;
            sweepRadius = Perpendicular(center, pivot.localScale);
        }
        else return false;
        if (!Finite(center) || double.IsNaN(shapeRadius) || double.IsInfinity(shapeRadius) ||
            shapeRadius > float.MaxValue || double.IsNaN(sweepRadius) || double.IsInfinity(sweepRadius)) return false;

        // For each segment, endpoint AABBs contain every point's chord. The arc
        // deviates from that chord by at most R*(1-cos(step/2)), scaled by the
        // parent linear operator bound. This covers contact between samples.
        double expansion = sweepRadius * stretch * ChordSagitta + Tolerance;
        if (double.IsNaN(expansion) || double.IsInfinity(expansion) || expansion > float.MaxValue) return false;
        if (!Sample(pivot, parent, FirstAngle, center, corners, exactBox, (float)shapeRadius, out var previous)) return false;
        for (float angle = FirstAngle + Step; angle <= LastAngle; angle += Step)
        {
            if (!Sample(pivot, parent, angle, center, corners, exactBox, (float)shapeRadius, out var current)) return false;
            var min = Vector3.Min(previous.min, current.min) - Vector3.one * (float)expansion;
            var max = Vector3.Max(previous.max, current.max) + Vector3.one * (float)expansion;
            if (!Finite(min) || !Finite(max)) return false;
            if (min.x <= target.max.x && max.x >= target.min.x && min.y <= target.max.y && max.y >= target.min.y &&
                min.z <= target.max.z && max.z >= target.min.z) return true;
            previous = current;
        }
        return false;
    }

    static bool Sample(Transform pivot, Matrix4x4 parent, float angle, Vector3 center, Vector3[] corners,
        bool exactBox, float radius, out Bounds bounds)
    {
        var future = parent * Matrix4x4.TRS(pivot.localPosition, Quaternion.Euler(angle, 0, 0), pivot.localScale);
        bounds = default;
        if (!Finite(future)) return false;
        if (!exactBox)
        {
            var at = future.MultiplyPoint3x4(center);
            if (!Finite(at) || radius > float.MaxValue * .5f) return false;
            bounds = new Bounds(at, Vector3.one * (radius * 2));
        }
        else
        {
            var min = future.MultiplyPoint3x4(corners[0]); var max = min;
            if (!Finite(min)) return false;
            for (int i = 1; i < corners.Length; i++)
            {
                var point = future.MultiplyPoint3x4(corners[i]);
                if (!Finite(point)) return false;
                min = Vector3.Min(min, point); max = Vector3.Max(max, point);
            }
            bounds.SetMinMax(min, max);
        }
        return Valid(bounds);
    }

    static Vector3 Scale(Vector3 value, Vector3 scale) => new(value.x * scale.x, value.y * scale.y, value.z * scale.z);
    static double Length(Vector3 v) => Math.Sqrt((double)v.x * v.x + (double)v.y * v.y + (double)v.z * v.z);
    static double Perpendicular(Vector3 v, Vector3 scale) => Math.Sqrt((double)v.y * scale.y * v.y * scale.y + (double)v.z * scale.z * v.z * scale.z);
    // sqrt(max absolute row sum of M^T M) bounds the largest singular value,
    // while remaining exact for a rotated uniform scale or diagonal scale.
    static double LinearBound(Matrix4x4 m)
    {
        double largest = 0;
        for (int i = 0; i < 3; i++)
        {
            double sum = 0;
            for (int j = 0; j < 3; j++)
            {
                double dot = 0;
                for (int k = 0; k < 3; k++) dot += (double)m[k, i] * m[k, j];
                sum += Math.Abs(dot);
            }
            largest = Math.Max(largest, sum);
        }
        return Math.Sqrt(largest);
    }
    static bool Conformal(Matrix4x4 m)
    {
        double a = 0, b = 0, c = 0, ab = 0, ac = 0, bc = 0;
        for (int k = 0; k < 3; k++)
        { a += (double)m[k, 0] * m[k, 0]; b += (double)m[k, 1] * m[k, 1]; c += (double)m[k, 2] * m[k, 2];
            ab += (double)m[k, 0] * m[k, 1]; ac += (double)m[k, 0] * m[k, 2]; bc += (double)m[k, 1] * m[k, 2]; }
        double tolerance = Math.Max(a, Math.Max(b, c)) * 1e-6;
        return a > 0 && Math.Abs(a - b) <= tolerance && Math.Abs(a - c) <= tolerance &&
            Math.Abs(ab) <= tolerance && Math.Abs(ac) <= tolerance && Math.Abs(bc) <= tolerance;
    }
    static bool Uniform(Vector3 v) => Math.Abs(Math.Abs(v.x) - Math.Abs(v.y)) <= 1e-6f * Math.Abs(v.x) &&
        Math.Abs(Math.Abs(v.x) - Math.Abs(v.z)) <= 1e-6f * Math.Abs(v.x);
    static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
    static bool Finite(Vector3 v) => Finite(v.x) && Finite(v.y) && Finite(v.z);
    static bool Finite(Quaternion q) => Finite(q.x) && Finite(q.y) && Finite(q.z) && Finite(q.w) &&
        (double)q.x * q.x + (double)q.y * q.y + (double)q.z * q.z + (double)q.w * q.w > 1e-12;
    static bool Finite(Matrix4x4 m) { for (int r = 0; r < 4; r++) for (int c = 0; c < 4; c++) if (!Finite(m[r, c])) return false; return true; }
    static bool Valid(Bounds b) => Finite(b.center) && Finite(b.extents) && b.extents.x >= 0 && b.extents.y >= 0 && b.extents.z >= 0 && Finite(b.min) && Finite(b.max);
}
