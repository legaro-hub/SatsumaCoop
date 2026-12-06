using System;
using MSCCoop.Net;

namespace MSCCoop;

// Used only while preparing the two extra helmets. Unity 5 OverlapSphere is a
// broad-phase query: an empty room can lie inside its enclosing house bounds.
// This immutable, bounded mesh narrows that result without changing physics.
sealed class HelmetPlacementPlan
{
    public const int MaxVertices = 65536, MaxIndices = 393216;
    const double Epsilon = 0.000001;
    readonly Point[] vertices;
    readonly int[] indices;
    readonly Point min, max;

    struct Point(double x, double y, double z)
    {
        public readonly double X = x, Y = y, Z = z;
        public Point(Vec3 value) : this(value.X, value.Y, value.Z) { }
        public static Point operator +(Point a, Point b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static Point operator -(Point a, Point b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static Point operator *(Point a, double s) => new(a.X * s, a.Y * s, a.Z * s);
        public static double Dot(Point a, Point b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
        public static Point Cross(Point a, Point b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
        public bool Valid => Finite(X) && Finite(Y) && Finite(Z) && Math.Abs(X) <= 100000 && Math.Abs(Y) <= 100000 && Math.Abs(Z) <= 100000;
    }

    HelmetPlacementPlan(Point[] points, int[] triangles, Point low, Point high)
    { vertices = points; indices = triangles; min = low; max = high; }
    static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    public static bool TryCreate(Vec3[] points, int[] triangles, out HelmetPlacementPlan plan, out string reason)
    {
        plan = null; reason = "";
        if (points == null || points.Length < 3 || points.Length > MaxVertices || triangles == null ||
            triangles.Length < 3 || triangles.Length > MaxIndices || triangles.Length % 3 != 0)
        { reason = "неподдерживаемый размер сетки"; return false; }
        var copy = new Point[points.Length];
        double lx = double.MaxValue, ly = lx, lz = lx, hx = double.MinValue, hy = hx, hz = hx;
        for (int i = 0; i < copy.Length; i++)
        {
            var p = copy[i] = new Point(points[i]);
            if (!p.Valid) { reason = "неверная вершина сетки"; return false; }
            lx = Math.Min(lx, p.X); ly = Math.Min(ly, p.Y); lz = Math.Min(lz, p.Z);
            hx = Math.Max(hx, p.X); hy = Math.Max(hy, p.Y); hz = Math.Max(hz, p.Z);
        }
        var indexCopy = (int[])triangles.Clone();
        for (int i = 0; i < indexCopy.Length; i += 3)
        {
            int a = indexCopy[i], b = indexCopy[i + 1], c = indexCopy[i + 2];
            if (a < 0 || a >= copy.Length || b < 0 || b >= copy.Length || c < 0 || c >= copy.Length)
            { reason = "неверный индекс сетки"; return false; }
            var normal = Point.Cross(copy[b] - copy[a], copy[c] - copy[a]);
            if (Point.Dot(normal, normal) <= Epsilon * Epsilon)
            { reason = "вырожденный треугольник"; return false; }
        }
        plan = new HelmetPlacementPlan(copy, indexCopy, new Point(lx, ly, lz), new Point(hx, hy, hz));
        return true;
    }

    static double SegmentDistance(Point p, Point a, Point b)
    {
        var edge = b - a;
        double t = Point.Dot(p - a, edge) / Point.Dot(edge, edge);
        var delta = p - (a + edge * Math.Max(0, Math.Min(1, t)));
        return Point.Dot(delta, delta);
    }
    static double TriangleDistance(Point p, Point a, Point b, Point c)
    {
        var ab = b - a; var bc = c - b; var ca = a - c;
        var normal = Point.Cross(ab, c - a);
        double norm = Point.Dot(normal, normal), height = Point.Dot(p - a, normal);
        var projected = p - normal * (height / norm);
        if (Point.Dot(Point.Cross(ab, projected - a), normal) >= 0 &&
            Point.Dot(Point.Cross(bc, projected - b), normal) >= 0 &&
            Point.Dot(Point.Cross(ca, projected - c), normal) >= 0) return height * height / norm;
        return Math.Min(SegmentDistance(p, a, b), Math.Min(SegmentDistance(p, b, c), SegmentDistance(p, c, a)));
    }

    // A clear path to outside the ENTIRE mesh bounds rules out a center inside
    // any closed solid. Surface distance alone would accept a sphere embedded
    // in the middle of a sufficiently thick wall. No parity or manifold guess.
    bool Escape(Point p, Point direction)
    {
        double end = double.MaxValue;
        if (direction.X != 0) end = Math.Min(end, ((direction.X > 0 ? max.X : min.X) - p.X) / direction.X);
        if (direction.Y != 0) end = Math.Min(end, ((direction.Y > 0 ? max.Y : min.Y) - p.Y) / direction.Y);
        if (direction.Z != 0) end = Math.Min(end, ((direction.Z > 0 ? max.Z : min.Z) - p.Z) / direction.Z);
        if (!Finite(end) || end < 0) return false;
        end += 0.01;
        for (int i = 0; i < indices.Length; i += 3)
        {
            var a = vertices[indices[i]]; var ab = vertices[indices[i + 1]] - a; var ac = vertices[indices[i + 2]] - a;
            var normal = Point.Cross(ab, ac); var h = Point.Cross(direction, ac);
            double determinant = Point.Dot(ab, h), scale = Math.Sqrt(Point.Dot(normal, normal));
            if (Math.Abs(determinant) <= Epsilon * scale)
            {
                // A nearly parallel ray can still cross a distant face on a
                // long segment. Skip only when the WHOLE segment is strictly
                // on one side of its plane. Coplanar/near crossings are blocked.
                double startPlane = Point.Dot(p - a, normal);
                double endPlane = startPlane + Point.Dot(direction, normal) * end;
                double margin = Epsilon * scale;
                if (!(startPlane > margin && endPlane > margin || startPlane < -margin && endPlane < -margin)) return false;
                continue;
            }
            double inverse = 1 / determinant;
            var fromA = p - a; double u = inverse * Point.Dot(fromA, h);
            if (u < -Epsilon || u > 1 + Epsilon) continue;
            var q = Point.Cross(fromA, ab); double v = inverse * Point.Dot(direction, q);
            if (v < -Epsilon || u + v > 1 + Epsilon) continue;
            double time = inverse * Point.Dot(ac, q);
            if (time >= -Epsilon && time <= end + Epsilon) return false;
        }
        return true;
    }
    public bool ClearSphere(Vec3 position, float radius, out string reason)
    {
        reason = ""; var point = new Point(position);
        if (!point.Valid || !Finite(radius) || radius <= 0 || radius > 1)
        { reason = "неверная область проверки"; return false; }
        double limit = (radius + Epsilon) * (radius + Epsilon);
        for (int i = 0; i < indices.Length; i += 3)
            if (TriangleDistance(point, vertices[indices[i]], vertices[indices[i + 1]], vertices[indices[i + 2]]) <= limit)
            { reason = "место занято геометрией"; return false; }
        if (point.X < min.X - Epsilon || point.X > max.X + Epsilon || point.Y < min.Y - Epsilon ||
            point.Y > max.Y + Epsilon || point.Z < min.Z - Epsilon || point.Z > max.Z + Epsilon) return true;
        // Fixed finite directions; no random search or per-frame work.
        for (int x = -1; x <= 1; x++) for (int y = -1; y <= 1; y++) for (int z = -1; z <= 1; z++)
            if ((x != 0 || y != 0 || z != 0) && Escape(point, new Point(x, y, z))) return true;
        reason = "нет подтверждённого выхода из объёма сетки"; return false;
    }
}
