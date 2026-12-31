using System.Numerics;

namespace SprocketQoL;

/// Blender-style cloth drape: a flat sheet of points falls under gravity onto solid triangles (the vehicle's shapes) and
/// oriented capsules (barrels, roadwheels) and settles, held together by springs along its sides, across its cells and
/// over every second point (bending), the usual position-based way. Supports pinned anchor vertices (0.000 mm drift),
/// custom polygon active masks, slack/wrinkle rest-length scaling, wind, and live streaming callbacks. Pure maths.
public static class Cloth
{
    public readonly record struct Capsule(Vector3 A, Vector3 B, float Radius);

    public enum DrapeCommand { Continue = 0, FreezeNow = 1, Cancel = 2 }

    public sealed record Result(Vector3[] Points, int Columns, int Rows, int Steps, bool Settled);

    const float Step = 1 / 60f, Gravity = 9.81f, Damping = 0.985f;
    const int Iterations = 8, QuietSteps = 30, LiftRounds = 20;

    /// Points across and along a sheet `width` by `length` with points about `cell` apart (at most 160 a side).
    public static (int Columns, int Rows) Size(float width, float length, float cell) =>
        (Math.Clamp((int)MathF.Round(width / cell) + 1, 2, 160), Math.Clamp((int)MathF.Round(length / cell) + 1, 2, 160));

    /// Cloth 2.0 drape: backwards-compatible with 1.x callers (all 2.0 parameters have defaults), plus supports
    /// oriented capsules, 0-drift pinned vertices, custom polygon active masks, slack (>1.0 for realistic wrinkles/folds),
    /// wind, clamped anti-spike lift rounds, and streaming callbacks.
    public static Result Drape(Vector3 corner, Vector3 across, Vector3 along, float cell, IReadOnlyList<(Vector3 A, Vector3 B, Vector3 C)> solid,
                               float floor, float gap = 0.015f, int maxSteps = 900, float bend = 0.15f,
                               IReadOnlyList<Capsule>? capsules = null, bool[]? pinned = null, bool[]? activeMask = null,
                               float slack = 1f, Vector3 wind = default, Func<Vector3[], int, DrapeCommand>? onStep = null)
    {
        var (cols, rows) = Size(across.Length(), along.Length(), cell);
        int n = cols * rows;
        var p = new Vector3[n];
        for (int j = 0; j < rows; j++)
            for (int i = 0; i < cols; i++)
                p[j * cols + i] = corner + across * (i / (cols - 1f)) + along * (j / (rows - 1f));

        bool IsPinned(int k) => pinned != null && (uint)k < (uint)pinned.Length && pinned[k];
        bool IsActive(int k) => activeMask == null || (uint)k >= (uint)activeMask.Length || activeMask[k];

        var pinPos = new Vector3[n];
        Array.Copy(p, pinPos, n);

        float slackScale = float.IsFinite(slack) ? Math.Clamp(slack, 1f, 1.45f) : 1f;
        // Subtle deterministic micro-jitter when slack > 1 so wrinkles buckle naturally instead of staying flat.
        if (slackScale > 1.0001f)
        {
            for (int k = 0; k < n; k++)
            {
                if (IsPinned(k) || !IsActive(k)) continue;
                float hx = HashSigned(k * 3 + 1) * 1e-3f;
                float hy = HashSigned(k * 3 + 2) * 1e-3f;
                float hz = HashSigned(k * 3 + 3) * 1e-3f;
                p[k] += new Vector3(hx, hy, hz);
            }
        }

        var prev = (Vector3[])p.Clone();
        var springs = new List<(int A, int B, float Length, float K)>();
        void Spring(int a, int b, float k)
        {
            if (!IsActive(a) || !IsActive(b)) return;
            bool pa = IsPinned(a), pb = IsPinned(b);
            if (pa && pb) return;
            float baseLen = Vector3.Distance(pinPos[a], pinPos[b]);
            float restLen = slackScale > 1.0001f ? baseLen * slackScale : baseLen;
            springs.Add((a, b, restLen, k));
        }

        for (int j = 0; j < rows; j++)
            for (int i = 0; i < cols; i++)
            {
                int a = j * cols + i;
                if (i + 1 < cols) Spring(a, a + 1, 1);
                if (j + 1 < rows) Spring(a, a + cols, 1);
                if (i + 1 < cols && j + 1 < rows) { Spring(a, a + cols + 1, 0.50f); Spring(a + 1, a + cols, 0.50f); }
                if (i + 2 < cols) Spring(a, a + 2, bend);
                if (j + 2 < rows) Spring(a, a + 2 * cols, bend);
            }

        var grid = new TriangleGrid(solid, Math.Max(cell * 2, 0.2f), gap);
        var capList = capsules ?? Array.Empty<Capsule>();
        var fall = (new Vector3(0, -Gravity, 0) + wind) * (Step * Step);
        var start = new Vector3[n];
        var touching = new bool[n];

        // Points out of the solid, capsules, and off the floor; pinned and inactive vertices are untouched.
        void Collide()
        {
            for (int k = 0; k < n; k++)
            {
                if (!IsActive(k) || IsPinned(k)) continue;
                if (grid.Push(start[k], p[k], out var at)) { p[k] = at; touching[k] = true; }
                for (int c = 0; c < capList.Count; c++)
                {
                    if (PushOutOfCapsule(start[k], p[k], capList[c], gap, out var pushed))
                    {
                        p[k] = pushed;
                        touching[k] = true;
                    }
                }
                if (p[k].Y < floor + gap) { p[k].Y = floor + gap; touching[k] = true; }
            }
        }

        // Points along the edges of what it lands on (corners included, half a cell apart), filed by grid cell.
        // Broad-phase filter by cloth XZ envelope so distant parts on 800-part tanks are skipped.
        float size = Math.Max(cell * 2, 0.2f), reach = Math.Max(cell, gap);
        float envPad = MathF.Max(across.Length(), along.Length()) + 0.5f;
        var c01 = corner + across;
        var c10 = corner + along;
        var c11 = corner + across + along;
        float envMinX = MathF.Min(MathF.Min(corner.X, c01.X), MathF.Min(c10.X, c11.X)) - envPad;
        float envMaxX = MathF.Max(MathF.Max(corner.X, c01.X), MathF.Max(c10.X, c11.X)) + envPad;
        float envMinZ = MathF.Min(MathF.Min(corner.Z, c01.Z), MathF.Min(c10.Z, c11.Z)) - envPad;
        float envMaxZ = MathF.Max(MathF.Max(corner.Z, c01.Z), MathF.Max(c10.Z, c11.Z)) + envPad;
        (int, int, int) CellOf(Vector3 q) => ((int)MathF.Floor(q.X / size), (int)MathF.Floor(q.Y / size), (int)MathF.Floor(q.Z / size));
        var corners = new List<Vector3>();
        var filed = new Dictionary<(int, int, int), List<int>>();
        foreach (var (ta, tb, tc) in solid)
        {
            float tMinX = MathF.Min(ta.X, MathF.Min(tb.X, tc.X));
            float tMaxX = MathF.Max(ta.X, MathF.Max(tb.X, tc.X));
            if (tMaxX < envMinX || tMinX > envMaxX) continue;
            float tMinZ = MathF.Min(ta.Z, MathF.Min(tb.Z, tc.Z));
            float tMaxZ = MathF.Max(ta.Z, MathF.Max(tb.Z, tc.Z));
            if (tMaxZ < envMinZ || tMinZ > envMaxZ) continue;
            foreach (var (u, w) in new[] { (ta, tb), (tb, tc), (tc, ta) })
            {
                int parts = Math.Max(1, (int)MathF.Ceiling(Vector3.Distance(u, w) / (cell / 2)));
                for (int s = 0; s < parts; s++)
                {
                    var q = Vector3.Lerp(u, w, s / (float)parts);
                    (filed.TryGetValue(CellOf(q), out var l) ? l : filed[CellOf(q)] = new()).Add(corners.Count);
                    corners.Add(q);
                }
            }
        }

        float outward = Vector3.Cross(across, along).Y >= 0 ? 1 : -1;
        var nearest = new (float Distance, int X, int Y, int Z, Vector3 W)[corners.Count];
        void Nearest(int x, int y, int z)
        {
            if (!IsActive(x) || !IsActive(y) || !IsActive(z)) return;
            var (e1, e2) = (p[y] - p[x], p[z] - p[x]);
            var (lo, hi) = (CellOf(Vector3.Min(p[x], Vector3.Min(p[y], p[z])) - new Vector3(reach)), CellOf(Vector3.Max(p[x], Vector3.Max(p[y], p[z])) + new Vector3(reach)));
            for (int cx = lo.Item1; cx <= hi.Item1; cx++)
                for (int cy = lo.Item2; cy <= hi.Item2; cy++)
                    for (int cz = lo.Item3; cz <= hi.Item3; cz++)
                        if (filed.TryGetValue((cx, cy, cz), out var near))
                            foreach (int i in near)
                            {
                                var w = ClosestOnTriangle(corners[i] - p[x], e1, e2);
                                float distance = Vector3.Distance(corners[i], p[x] + e1 * w.Y + e2 * w.Z);
                                if (distance < nearest[i].Distance) nearest[i] = (distance, x, y, z, w);
                            }
        }

        bool Border(int k) => k < cols || k >= n - cols || k % cols == 0 || k % cols == cols - 1;
        var lift = new Vector3[n];
        float maxLift = 1.25f * Math.Max(cell, 0.01f);
        float maxLiftSq = maxLift * maxLift;

        void Raise(int k, Vector3 by)
        {
            if (IsPinned(k) || !IsActive(k)) return;
            float lenSq = by.LengthSquared();
            if (lenSq > maxLiftSq)
            {
                by *= maxLift / MathF.Sqrt(lenSq);
                lenSq = maxLiftSq;
            }
            if (lenSq > lift[k].LengthSquared()) lift[k] = by;
        }

        void Lift(int i)
        {
            var (distance, x, y, z, w) = nearest[i];
            if (x < 0) return;
            var normal = Vector3.Cross(p[y] - p[x], p[z] - p[x]) * outward;
            if (normal.LengthSquared() < 1e-14f) return;
            normal = Vector3.Normalize(normal);
            var r = corners[i] - (p[x] * w.X + p[y] * w.Y + p[z] * w.Z);
            float side = Vector3.Dot(r, normal);
            if (Math.Abs(side) < 0.25f * distance ||
                (w.X == 0 || w.Y == 0 || w.Z == 0) && (w.X == 0 || Border(x)) && (w.Y == 0 || Border(y)) && (w.Z == 0 || Border(z))) return;
            float s = (MathF.Sign(side) * distance + gap) / Vector3.Dot(w, w);
            if (s <= 0) return;
            var dir = distance > 1e-6f ? r * (MathF.Sign(side) / distance) : normal;
            Raise(x, dir * (s * w.X)); Raise(y, dir * (s * w.Y)); Raise(z, dir * (s * w.Z));
        }

        void Springs(bool reverse = false)
        {
            int count = springs.Count;
            for (int idx = 0; idx < count; idx++)
            {
                var (a, b, length, stiff) = springs[reverse ? count - 1 - idx : idx];
                var d = p[b] - p[a];
                float len = d.Length();
                if (len < 1e-9f) continue;
                bool pa = IsPinned(a), pb = IsPinned(b);
                if (pa && pb) continue;
                var delta = d * ((len - length) / len * stiff);
                if (pa) p[b] -= delta;
                else if (pb) p[a] += delta;
                else { var half = delta * 0.5f; p[a] += half; p[b] -= half; }
            }
        }

        void RestorePins()
        {
            if (pinned == null) return;
            for (int k = 0; k < n; k++)
                if (IsPinned(k)) p[k] = prev[k] = pinPos[k];
        }

        int quiet = 0, step = 0;
        bool frozenEarly = false;
        for (; step < maxSteps && quiet < QuietSteps; step++)
        {
            if (onStep != null && (step & 3) == 0)
            {
                var cmd = onStep(p, step);
                if (cmd == DrapeCommand.Cancel)
                    return new Result(p, cols, rows, step, false);
                if (cmd == DrapeCommand.FreezeNow)
                {
                    frozenEarly = true;
                    break;
                }
            }

            Array.Copy(p, start, n);
            Array.Clear(touching);
            for (int k = 0; k < n; k++)
            {
                if (!IsActive(k) || IsPinned(k)) continue;
                var v = (p[k] - prev[k]) * Damping;
                prev[k] = p[k];
                p[k] += v + fall;
            }
            Collide();
            for (int it = 0; it < Iterations; it++)
            {
                Springs((it & 1) != 0);
                Collide();
            }
            RestorePins();

            float moved = 0;
            for (int k = 0; k < n; k++)
            {
                if (!IsActive(k) || IsPinned(k)) continue;
                if (touching[k]) prev[k] = p[k] - (p[k] - start[k]) * (1 - Friction);
                moved = Math.Max(moved, Vector3.Distance(p[k], start[k]));
            }
            quiet = moved < 5e-4f ? quiet + 1 : 0;
        }

        int rounds = frozenEarly ? 4 : LiftRounds;
        for (int round = 0; round < rounds; round++)
        {
            Array.Copy(p, start, n);
            Springs();
            Collide();
            RestorePins();
            if (corners.Count == 0) continue;
            Array.Fill(nearest, (reach, -1, -1, -1, Vector3.Zero));
            for (int j = 0; j + 1 < rows; j++)
                for (int i = 0; i + 1 < cols; i++)
                {
                    int a = j * cols + i;
                    Nearest(a, a + 1, a + cols + 1);
                    Nearest(a, a + cols + 1, a + cols);
                }
            Array.Clear(lift);
            for (int i = 0; i < corners.Count; i++) Lift(i);
            for (int k = 0; k < n; k++)
                if (IsActive(k) && !IsPinned(k)) p[k] += lift[k];
            // Re-enforce capsule clearance after lift so nothing gets lifted into a barrel/wheel.
            if (capList.Count > 0)
            {
                for (int k = 0; k < n; k++)
                {
                    if (!IsActive(k) || IsPinned(k)) continue;
                    for (int c = 0; c < capList.Count; c++)
                        if (PushOutOfCapsule(start[k], p[k], capList[c], gap, out var pushed)) p[k] = pushed;
                }
            }
            RestorePins();
        }
        return new Result(p, cols, rows, step, !frozenEarly && quiet >= QuietSteps);
    }

    /// Pushes point `pt` outside oriented capsule `(A, B, Radius + gap)`. Returns true if pushed.
    public static bool PushOutOfCapsule(Vector3 pt, Capsule cap, float gap, out Vector3 pushed)
        => PushOutOfCapsule(pt, pt, cap, gap, out pushed);

    /// Swept/side-preserving capsule push: prevents a vertex pulled by springs from flipping across
    /// the capsule centerline onto the opposite side.
    public static bool PushOutOfCapsule(Vector3 from, Vector3 to, Capsule cap, float gap, out Vector3 pushed)
    {
        pushed = to;
        float minR = Math.Max(0f, cap.Radius) + Math.Max(0f, gap);
        if (minR <= 1e-6f) return false;
        var ab = cap.B - cap.A;
        float abLenSq = ab.LengthSquared();

        Vector3 ClosestOnAxis(Vector3 q)
        {
            float t = abLenSq > 1e-12f ? Math.Clamp(Vector3.Dot(q - cap.A, ab) / abLenSq, 0f, 1f) : 0f;
            return cap.A + ab * t;
        }

        var closestTo = ClosestOnAxis(to);
        var diffTo = to - closestTo;
        float distSq = diffTo.LengthSquared();
        var closestFrom = ClosestOnAxis(from);
        var diffFrom = from - closestFrom;

        // Also catch fast steps that jump straight across the capsule axis.
        bool crossed = Vector3.Dot(diffFrom, diffTo) < 0f && diffFrom.LengthSquared() > 1e-10f;
        if (distSq >= minR * minR && !crossed) return false;

        Vector3 dir;
        if (crossed || distSq < 1e-10f)
        {
            float fromLenSq = diffFrom.LengthSquared();
            dir = fromLenSq > 1e-10f ? diffFrom / MathF.Sqrt(fromLenSq) : Vector3.UnitY;
        }
        else
        {
            dir = diffTo / MathF.Sqrt(distSq);
        }
        pushed = closestTo + dir * minR;
        return true;
    }

    static float HashSigned(int seed)
    {
        unchecked
        {
            uint h = (uint)seed * 747796405u + 2891336453u;
            h = ((h >> ((int)((h >> 28) + 4))) ^ h) * 277803737u;
            h ^= h >> 22;
            return (h & 0xFFFF) / 32767.5f - 1f;
        }
    }

    const float Friction = 0.7f;

    /// The spot of triangle (0, e1, e2) nearest q, as its share of the three corners; a share of 0 puts it on the far edge
    /// (or two of them, on a corner). Ericson, Real-Time Collision Detection, 5.1.5.
    static Vector3 ClosestOnTriangle(Vector3 q, Vector3 e1, Vector3 e2)
    {
        float d1 = Vector3.Dot(e1, q), d2 = Vector3.Dot(e2, q);
        if (d1 <= 0 && d2 <= 0) return new(1, 0, 0);
        float d3 = Vector3.Dot(e1, q - e1), d4 = Vector3.Dot(e2, q - e1);
        if (d3 >= 0 && d4 <= d3) return new(0, 1, 0);
        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0 && d1 >= 0 && d3 <= 0) { float t = d1 / (d1 - d3); return new(1 - t, t, 0); }
        float d5 = Vector3.Dot(e1, q - e2), d6 = Vector3.Dot(e2, q - e2);
        if (d6 >= 0 && d5 <= d6) return new(0, 0, 1);
        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0) { float t = d2 / (d2 - d6); return new(1 - t, 0, t); }
        float va = d3 * d6 - d5 * d4;
        if (va <= 0 && d4 >= d3 && d5 >= d6) { float t = (d4 - d3) / (d4 - d3 + d5 - d6); return new(0, 1 - t, t); }
        float den = va + vb + vc;
        return new(va / den, vb / den, vc / den);
    }

    /// Solid triangles filed by grid cell, each with its outward normal (the faces' winding: plates face out).
    sealed class TriangleGrid
    {
        readonly (Vector3 A, Vector3 E1, Vector3 E2, Vector3 N)[] tris;
        readonly Dictionary<(int, int, int), List<int>> cells = new();
        readonly float size, gap;
        readonly int[] seen;
        int stamp;

        internal TriangleGrid(IReadOnlyList<(Vector3 A, Vector3 B, Vector3 C)> solid, float size, float gap)
        {
            this.size = size; this.gap = gap;
            var list = new List<(Vector3, Vector3, Vector3, Vector3)>();
            foreach (var (a, b, c) in solid)
            {
                var n = Vector3.Cross(b - a, c - a);
                if (n.LengthSquared() < 1e-14f) continue;
                int index = list.Count;
                list.Add((a, b - a, c - a, Vector3.Normalize(n)));
                var (lo, hi) = (Cell(Vector3.Min(a, Vector3.Min(b, c)) - new Vector3(gap)), Cell(Vector3.Max(a, Vector3.Max(b, c)) + new Vector3(gap)));
                for (int x = lo.Item1; x <= hi.Item1; x++)
                    for (int y = lo.Item2; y <= hi.Item2; y++)
                        for (int z = lo.Item3; z <= hi.Item3; z++)
                        {
                            if (!cells.TryGetValue((x, y, z), out var l)) cells[(x, y, z)] = l = new();
                            l.Add(index);
                        }
            }
            tris = list.ToArray();
            seen = new int[tris.Length];
        }

        (int, int, int) Cell(Vector3 p) => ((int)MathF.Floor(p.X / size), (int)MathF.Floor(p.Y / size), (int)MathF.Floor(p.Z / size));

        /// A point moving from `from` to `to` that reaches or passes a face (over the face, not beside it): pushed out to
        /// `gap` in front of the first such face, sliding along it as far as it still lies over it; false if it reaches none.
        internal bool Push(Vector3 from, Vector3 to, out Vector3 at)
        {
            at = to;
            stamp++;
            float best = float.MaxValue;
            var (lo, hi) = (Cell(Vector3.Min(from, to) - new Vector3(gap)), Cell(Vector3.Max(from, to) + new Vector3(gap)));
            for (int x = lo.Item1; x <= hi.Item1; x++)
                for (int y = lo.Item2; y <= hi.Item2; y++)
                    for (int z = lo.Item3; z <= hi.Item3; z++)
                    {
                        if (!cells.TryGetValue((x, y, z), out var list)) continue;
                        foreach (int i in list)
                        {
                            if (seen[i] == stamp) continue;
                            seen[i] = stamp;
                            var (a, e1, e2, n) = tris[i];
                            float df = Vector3.Dot(from - a, n), dt = Vector3.Dot(to - a, n);
                            if (df < -gap || dt >= gap) continue;
                            float t = df > gap ? (df - gap) / (df - dt) : 0;
                            var hit = Vector3.Lerp(from, to, t);
                            if (t >= best || !Over(hit - n * Vector3.Dot(hit - a, n) - a, e1, e2)) continue;
                            best = t;
                            var end = Over(to - n * dt - a, e1, e2) ? to : hit;
                            at = end + n * (gap - Vector3.Dot(end - a, n));
                        }
                    }
            return best < float.MaxValue;
        }

        static bool Over(Vector3 q, Vector3 e1, Vector3 e2) => Weights(q, e1, e2) != null;

        static Vector3? Weights(Vector3 q, Vector3 e1, Vector3 e2)
        {
            float d11 = Vector3.Dot(e1, e1), d12 = Vector3.Dot(e1, e2), d22 = Vector3.Dot(e2, e2), q1 = Vector3.Dot(q, e1), q2 = Vector3.Dot(q, e2);
            float den = d11 * d22 - d12 * d12;
            if (Math.Abs(den) < 1e-14f) return null;
            float u = (d22 * q1 - d12 * q2) / den, v = (d11 * q2 - d12 * q1) / den;
            return u >= -1e-4f && v >= -1e-4f && u + v <= 1 + 1e-4f ? new Vector3(1 - u - v, u, v) : null;
        }
    }
}
