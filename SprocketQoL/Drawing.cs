using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;

namespace SprocketQoL;

/// The drawing sheet's own work, apart from the game (so it's tested offline): a vehicle's meshes as shapes, the edges a
/// drawing shows (where faces meet at an angle, open edges, and each view's outline of curved parts), which of them a
/// view sees (a depth picture of every face hides the edges behind), and a sheet written as a PNG.
internal static class Drawing
{
    internal const float CreaseDegrees = 25; // faces meeting at more than this show their edge
    internal const float Bias = 0.008f;      // metres an edge may lie behind the nearest face and still show
    static readonly float CreaseCos = MathF.Cos(CreaseDegrees * MathF.PI / 180);

    internal sealed class Shape
    {
        public Vector3[] P = Array.Empty<Vector3>();  // corners, welded
        public int[] T = Array.Empty<int>();           // triangles, three corners each
        public Vector3[] N = Array.Empty<Vector3>();  // each triangle's normal
        public readonly List<(int A, int B, int F1, int F2, bool Crease)> E = new(); // F2 -1: an open edge
        public bool Edges = true; // false: it only hides what's behind it (a crew figure: its outline is the picture's)
        public int ContourGroup = -1; // vehicle part ID; meshes belonging to one part share an outline group
        public Vector3[] CornerNormals = Array.Empty<Vector3>(); // length T.Length, 3 per triangle (pre-weld vertex normals)
        public float[] EdgeHardAngleDeg = Array.Empty<float>();  // parallel to E, 0..180 deg
        public bool[] EdgeIsSmooth = Array.Empty<bool>();        // parallel to E
        public bool[] FaceIsMicroDetail = Array.Empty<bool>();   // length N.Length (< 75 mm islands such as rivets)
        public bool IsFineTread = false;                         // track links / sprockets kept crisp at 1 px
    }

    internal sealed record CleanFeatureMaps(
        bool[] PrimaryMask,       // outer silhouette, part boundaries, 3D intersections, open edges, curved silhouettes
        byte[] CreaseAngleDeg,    // 0..180 per-pixel hard crease angle (for instant live Studio Crease Angle slider)
        bool[] FineTreadMask,     // track-link / sprocket fine edges (kept crisp 1 px, never smeared)
        bool[] MicroDetailMask);  // < 75 mm rivets & bolts (instant toggleable crisp 1 px)

    /// A mesh (world space) as a shape: corners within 0.1 mm made one, so faces that share an edge (even across a
    /// hard-shading seam, where the mesh has two copies of each corner) know each other. Optionally preserves per-corner
    /// shading normals before welding (for smooth/hard edge classification) and tags < 75 mm disconnected micro-islands.
    internal static Shape Weld(IReadOnlyList<Vector3> points, IReadOnlyList<int> triangles,
        IReadOnlyList<Vector3>? vertexNormals = null, bool detectMicroIslands = false)
    {
        var index = new Dictionary<(long, long, long), int>();
        var corners = new List<Vector3>();
        var map = new int[points.Count];
        Array.Fill(map, -1);
        for (int i = 0; i < points.Count; i++)
        {
            var p = points[i];
            // One corrupt imported vertex must not turn every projected bound/depth into NaN.
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)) continue;
            var key = ((long)MathF.Round(p.X * 10000), (long)MathF.Round(p.Y * 10000), (long)MathF.Round(p.Z * 10000));
            if (!index.TryGetValue(key, out int at)) { at = corners.Count; index[key] = at; corners.Add(p); }
            map[i] = at;
        }
        bool hasVertexNormals = vertexNormals != null && vertexNormals.Count == points.Count;
        var tris = new List<int>();
        var normals = new List<Vector3>();
        var cornerNormals = hasVertexNormals ? new List<Vector3>(triangles.Count) : null;
        static Vector3 SafeNorm(Vector3 v, Vector3 fallback)
        {
            float l2 = v.LengthSquared();
            return float.IsFinite(l2) && l2 > 1e-12f ? Vector3.Normalize(v) : fallback;
        }
        for (int t = 0; t + 2 < triangles.Count; t += 3)
        {
            int i0 = triangles[t], i1 = triangles[t + 1], i2 = triangles[t + 2];
            if ((uint)i0 >= map.Length || (uint)i1 >= map.Length || (uint)i2 >= map.Length) continue;
            int a = map[i0], b = map[i1], c = map[i2];
            if (a < 0 || b < 0 || c < 0 || a == b || b == c || a == c) continue;
            var n = Vector3.Cross(corners[b] - corners[a], corners[c] - corners[a]);
            float area2 = n.LengthSquared();
            if (!float.IsFinite(area2) || area2 < 1e-14f) continue;
            var fn = Vector3.Normalize(n);
            tris.Add(a); tris.Add(b); tris.Add(c);
            normals.Add(fn);
            if (cornerNormals != null)
            {
                cornerNormals.Add(SafeNorm(vertexNormals![i0], fn));
                cornerNormals.Add(SafeNorm(vertexNormals![i1], fn));
                cornerNormals.Add(SafeNorm(vertexNormals![i2], fn));
            }
        }
        var shape = new Shape
        {
            P = corners.ToArray(),
            T = tris.ToArray(),
            N = normals.ToArray(),
            CornerNormals = cornerNormals != null ? cornerNormals.ToArray() : Array.Empty<Vector3>(),
        };
        var faces = new Dictionary<long, (int F1, int F2, int Count)>();
        for (int f = 0; f < shape.N.Length; f++)
            for (int k = 0; k < 3; k++)
            {
                int a = shape.T[f * 3 + k], b = shape.T[f * 3 + (k + 1) % 3];
                long key = ((long)Math.Min(a, b) << 32) | (uint)Math.Max(a, b);
                faces[key] = faces.TryGetValue(key, out var e) ? (e.F1, e.Count == 1 ? f : e.F2, e.Count + 1) : (f, -1, 1);
            }

        Vector3 CornerNormalAt(int f, int weldedV)
        {
            int t0 = f * 3;
            if (shape.T[t0] == weldedV) return shape.CornerNormals[t0];
            if (shape.T[t0 + 1] == weldedV) return shape.CornerNormals[t0 + 1];
            return shape.CornerNormals[t0 + 2];
        }

        float cos6 = MathF.Cos(6f * MathF.PI / 180f);
        var edgeHard = new float[faces.Count];
        var edgeSmooth = new bool[faces.Count];
        int ei = 0;
        foreach (var (key, e) in faces)
        {
            int a = (int)(key >> 32), b = (int)(key & 0xffffffff);
            bool open = e.Count != 2; // an open edge, or more than two faces on it
            shape.E.Add((a, b, e.F1, open ? -1 : e.F2, open || Vector3.Dot(shape.N[e.F1], shape.N[e.F2]) < CreaseCos));
            if (open)
            {
                edgeSmooth[ei] = false;
                edgeHard[ei] = 180f;
            }
            else
            {
                float geomDeg = MathF.Acos(Math.Clamp(Vector3.Dot(shape.N[e.F1], shape.N[e.F2]), -1f, 1f)) * (180f / MathF.PI);
                if (hasVertexNormals
                    && Vector3.Dot(CornerNormalAt(e.F1, a), CornerNormalAt(e.F2, a)) >= cos6
                    && Vector3.Dot(CornerNormalAt(e.F1, b), CornerNormalAt(e.F2, b)) >= cos6)
                {
                    edgeSmooth[ei] = true;
                    edgeHard[ei] = 0f;
                }
                else
                {
                    edgeSmooth[ei] = false;
                    edgeHard[ei] = geomDeg;
                }
            }
            ei++;
        }
        shape.EdgeHardAngleDeg = edgeHard;
        shape.EdgeIsSmooth = edgeSmooth;

        if (detectMicroIslands && shape.N.Length > 0 && shape.P.Length > 0)
        {
            int vc = shape.P.Length;
            var parent = new int[vc];
            for (int i = 0; i < vc; i++) parent[i] = i;
            int Find(int x)
            {
                while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
                return x;
            }
            void Union(int x, int y)
            {
                int rx = Find(x), ry = Find(y);
                if (rx != ry) parent[ry] = rx;
            }
            for (int f = 0; f < shape.N.Length; f++)
            {
                int t0 = f * 3;
                Union(shape.T[t0], shape.T[t0 + 1]);
                Union(shape.T[t0 + 1], shape.T[t0 + 2]);
            }
            var minB = new Dictionary<int, Vector3>();
            var maxB = new Dictionary<int, Vector3>();
            for (int i = 0; i < vc; i++)
            {
                int r = Find(i);
                var p = shape.P[i];
                if (minB.TryGetValue(r, out var mn)) { minB[r] = Vector3.Min(mn, p); maxB[r] = Vector3.Max(maxB[r], p); }
                else { minB[r] = p; maxB[r] = p; }
            }
            var micro = new bool[shape.N.Length];
            for (int f = 0; f < shape.N.Length; f++)
            {
                int r = Find(shape.T[f * 3]);
                var ext = maxB[r] - minB[r];
                if (MathF.Max(ext.X, MathF.Max(ext.Y, ext.Z)) < 0.075f)
                    micro[f] = true;
            }
            shape.FaceIsMicroDetail = micro;
        }
        return shape;
    }

    /// The largest scale up to `scale` (pixels a metre) at which views of these sizes (metres across and high), each with
    /// `pad` pixels round it, are each at most `maxSide` pixels a side and `maxPixels` in all; null if none is.
    internal static float? FitScale(float scale, IReadOnlyList<(float Across, float High)> views, int pad, int maxSide, long maxPixels) =>
        FitScale(scale, views, Enumerable.Repeat(pad, views.Count).ToArray(), maxSide, maxPixels);

    /// Same as FitScale with per-view pixel padding.
    internal static float? FitScale(float scale, IReadOnlyList<(float Across, float High)> views, IReadOnlyList<int> pads, int maxSide, long maxPixels)
    {
        if (!float.IsFinite(scale) || scale <= 0 || pads.Count != views.Count || pads.Any(p => p < 0)
            || views.Any(v => !float.IsFinite(v.Across) || !float.IsFinite(v.High) || v.Across < 0 || v.High < 0)) return null;
        bool Fits(float s)
        {
            double all = 0;
            for (int i = 0; i < views.Count; i++)
            {
                var (across, high) = views[i];
                double pad2 = 2.0 * pads[i];
                double w = Math.Ceiling(across * (double)s) + pad2, h = Math.Ceiling(high * (double)s) + pad2;
                if (w > maxSide || h > maxSide || (all += w * h) > maxPixels) return false;
            }
            return true;
        }
        if (Fits(scale)) return scale;
        if (!Fits(scale * 1e-6f)) return null; // even tiny views won't fit: the pads alone are too big
        float lo = scale * 1e-6f, hi = scale; // the views only grow with the scale: halve the gap until it's small
        for (int k = 0; k < 40; k++) { float mid = (lo + hi) / 2; if (Fits(mid)) lo = mid; else hi = mid; }
        return lo;
    }

    internal const int TargetSheetWidth = 3600;
    internal const int TargetSheetHeight = 2600;
    internal const float MaxSheetScale = 600f;
    internal const int BaseViewPad = 6;
    internal const int MotionViewPad = 100;
    internal const int DefaultDimLeft = 240;

    internal sealed record SheetPlan(float Scale, float RawScale, int[] Pads, (int Width, int Height)[] Sizes, int DimLeft);

    /// Deterministic sheet sizing for the 4 orthographic views (0: top, 1: front, 2: side, 3: rear).
    /// Constrains both width and height, caps max scale so compact vehicles and the 1 m ruler stay proportional,
    /// isolates motion padding per view, and snaps scale to a multiple of 20 (or 4) so 0.25 m grid and 10 cm ticks align cleanly.
    internal static SheetPlan? PlanSheet(
        IReadOnlyList<(float Across, float High)> viewExtents,
        IReadOnlyList<bool> viewHasMotion,
        int maxSide,
        long maxPixels,
        int maxLeftLabelWidth = 0,
        int gap = 100,
        int labelHigh = 50,
        int dimBelow = 130)
    {
        if (viewExtents.Count != 4 || viewHasMotion.Count != 4) return null;
        if (viewExtents.Any(v => !float.IsFinite(v.Across) || !float.IsFinite(v.High) || v.Across < 0 || v.High < 0)) return null;
        var pads = new int[4];
        for (int i = 0; i < 4; i++) pads[i] = viewHasMotion[i] ? MotionViewPad : BaseViewPad;
        float leftM = MathF.Max(viewExtents[0].Across, viewExtents[2].Across);
        float rightM = MathF.Max(viewExtents[1].Across, viewExtents[3].Across);
        int leftPad = 2 * Math.Max(pads[0], pads[2]);
        int rightPad = 2 * Math.Max(pads[1], pads[3]);
        float topM = MathF.Max(viewExtents[0].High, viewExtents[1].High);
        float botM = MathF.Max(viewExtents[2].High, viewExtents[3].High);
        int topPad = 2 * Math.Max(pads[0], pads[1]);
        int botPad = 2 * Math.Max(pads[2], pads[3]);
        float availW = Math.Max(100, TargetSheetWidth - gap - leftPad - rightPad);
        float availH = Math.Max(100, TargetSheetHeight - gap - labelHigh - dimBelow - topPad - botPad);
        float scaleX = availW / MathF.Max(0.1f, leftM + rightM);
        float scaleY = availH / MathF.Max(0.1f, topM + botM);
        float rawScale = MathF.Min(MaxSheetScale, MathF.Min(scaleX, scaleY));
        if (FitScale(rawScale, viewExtents, pads, maxSide, maxPixels) is not float fitted) return null;
        float scale = fitted >= 20f ? MathF.Floor(fitted / 20f) * 20f
                    : fitted >= 4f ? MathF.Floor(fitted / 4f) * 4f
                    : fitted;
        var sizes = new (int Width, int Height)[4];
        for (int i = 0; i < 4; i++)
            sizes[i] = ((int)MathF.Ceiling(viewExtents[i].Across * scale) + 2 * pads[i],
                        (int)MathF.Ceiling(viewExtents[i].High * scale) + 2 * pads[i]);
        int dimLeft = Math.Max(DefaultDimLeft, 50 + 12 + 10 + Math.Max(0, maxLeftLabelWidth) + 16);
        return new SheetPlan(scale, rawScale, pads, sizes, dimLeft);
    }

    /// One orthographic view: its centre, the sheet's right and up, the way it looks, pixels per metre, and its size.
    internal readonly struct View
    {
        public readonly Vector3 Centre, Right, Up, Look;
        public readonly float Scale;
        public readonly int Width, Height;

        public View(Vector3 centre, Vector3 right, Vector3 up, Vector3 look, float scale, int width, int height)
        {
            Centre = centre; Right = right; Up = up; Look = look; Scale = scale; Width = width; Height = height;
        }

        /// Pixel across, pixel up (from the bottom left) and depth along the view, in metres.
        public Vector3 Project(Vector3 p)
        {
            var q = p - Centre;
            return new Vector3(Width * 0.5f + Vector3.Dot(q, Right) * Scale, Height * 0.5f + Vector3.Dot(q, Up) * Scale, Vector3.Dot(q, Look));
        }
    }

    /// The nearest face at each pixel: its depth (infinity where there's none) and which face it is (every shape's
    /// triangles counted in turn; -1 where there's none). When `includeMicroDetails` is false, < 75 mm micro-islands
    /// (rivets/bolts) are skipped so they never bite occlusion holes out of underlying armour plate creases.
    internal static (float[] Z, int[] Face) Depths(IReadOnlyList<Shape> shapes, View v, bool includeMicroDetails = true)
    {
        var depth = new float[v.Width * v.Height];
        var face = new int[depth.Length];
        Array.Fill(depth, float.PositiveInfinity);
        Array.Fill(face, -1);
        int first = 0;
        foreach (var s in shapes)
        {
            var p = s.P.Select(v.Project).ToArray();
            bool skipMicro = !includeMicroDetails && s.FaceIsMicroDetail.Length == s.N.Length;
            for (int t = 0; t < s.T.Length; t += 3)
            {
                int f = t / 3;
                if (skipMicro && s.FaceIsMicroDetail[f]) continue;
                Fill(depth, face, first + f, v.Width, v.Height, p[s.T[t]], p[s.T[t + 1]], p[s.T[t + 2]]);
            }
            first += s.N.Length;
        }
        return (depth, face);
    }

    static void Fill(float[] depth, int[] face, int id, int w, int h, Vector3 a, Vector3 b, Vector3 c)
    {
        float area = (b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y);
        if (MathF.Abs(area) < 1e-6f) return;
        int x0 = Math.Max(0, (int)MathF.Floor(MathF.Min(a.X, MathF.Min(b.X, c.X)))), x1 = Math.Min(w - 1, (int)MathF.Ceiling(MathF.Max(a.X, MathF.Max(b.X, c.X))));
        int y0 = Math.Max(0, (int)MathF.Floor(MathF.Min(a.Y, MathF.Min(b.Y, c.Y)))), y1 = Math.Min(h - 1, (int)MathF.Ceiling(MathF.Max(a.Y, MathF.Max(b.Y, c.Y))));
        const float Edge = -1e-4f;
        for (int y = y0; y <= y1; y++)
        {
            float py = y + 0.5f;
            for (int x = x0; x <= x1; x++)
            {
                float px = x + 0.5f;
                float wa = ((b.X - px) * (c.Y - py) - (c.X - px) * (b.Y - py)) / area;
                float wb = ((c.X - px) * (a.Y - py) - (a.X - px) * (c.Y - py)) / area;
                float wc = 1 - wa - wb;
                if (wa < Edge || wb < Edge || wc < Edge) continue;
                float d = wa * a.Z + wb * b.Z + wc * c.Z;
                int i = y * w + x;
                if (d < depth[i]) { depth[i] = d; face[i] = id; }
            }
        }
    }

    static Vector3[] BuildFaceNormals(IReadOnlyList<Shape> shapes)
    {
        int total = 0;
        for (int s = 0; s < shapes.Count; s++) total += shapes[s].N.Length;
        var all = new Vector3[total];
        int at = 0;
        for (int s = 0; s < shapes.Count; s++)
        {
            var ns = shapes[s].N;
            Array.Copy(ns, 0, all, at, ns.Length);
            at += ns.Length;
        }
        return all;
    }

    /// The edges a view shows, drawn into `ink`: creases and open edges, plus the outline of curved surfaces (an edge
    /// between a face turned to the view and one turned away), where nothing nearer covers them.
    internal static void Lines(IReadOnlyList<Shape> shapes, View v, (float[] Z, int[] Face) depth, bool[] ink, int dashPixels = 0)
    {
        var faceNormals = BuildFaceNormals(shapes);
        int first = 0;
        foreach (var s in shapes)
        {
            if (!s.Edges) { first += s.N.Length; continue; }
            var p = s.P.Select(v.Project).ToArray();
            foreach (var (a, b, f1, f2, crease) in s.E)
            {
                bool outline = f2 >= 0 && MathF.Sign(Vector3.Dot(s.N[f1], v.Look)) != MathF.Sign(Vector3.Dot(s.N[f2], v.Look));
                if (crease || outline) Line(depth, v, faceNormals, ink, null, 0, s, first, p[a], p[b], a, b, f1, f2, dashPixels);
            }
            first += s.N.Length;
        }
    }

    /// Face `f` of `s` is the edge's own: one of its two faces, or one on the same surface touching an end (a quad's
    /// other half covers the pixels by the edge near that end).
    static bool Own(Shape s, int f, int a, int b, int f1, int f2)
    {
        if (f < 0 || f >= s.N.Length) return false;
        if (f == f1 || f == f2) return true;
        int t = f * 3;
        bool touches = s.T[t] == a || s.T[t + 1] == a || s.T[t + 2] == a || s.T[t] == b || s.T[t + 1] == b || s.T[t + 2] == b;
        return touches && (Vector3.Dot(s.N[f], s.N[f1]) > CreaseCos || f2 >= 0 && Vector3.Dot(s.N[f], s.N[f2]) > CreaseCos);
    }

    static void Line((float[] Z, int[] Face) depth, View v, Vector3[] faceNormals, bool[]? ink, byte[]? angleMap, byte angleVal,
        Shape s, int first, Vector3 pa, Vector3 pb, int a, int b, int f1, int f2, int dashPixels = 0)
    {
        int w = v.Width, h = v.Height;
        int steps = Math.Max(1, (int)MathF.Ceiling(MathF.Max(MathF.Abs(pb.X - pa.X), MathF.Abs(pb.Y - pa.Y)) * 2));
        for (int i = 0; i <= steps; i++)
        {
            if (dashPixels > 0 && (int)(i / (float)steps * Vector2.Distance(new(pa.X, pa.Y), new(pb.X, pb.Y)) / dashPixels) % 2 != 0) continue;
            var q = Vector3.Lerp(pa, pb, i / (float)steps);
            int x = (int)q.X, y = (int)q.Y;
            if (x < 0 || y < 0 || x >= w || y >= h) continue;
            int k0 = y * w + x;
            int hitFace = depth.Face[k0];
            bool visible = hitFace < 0 || q.Z <= depth.Z[k0] + Bias;
            if (!visible)
            {
                // Shown where one of its own faces is the nearest round the pixel (the foot of a steep face lies well
                // behind that face a pixel in), or where nothing is nearer, give or take a pixel.
                float nearest = float.PositiveInfinity;
                bool own = false;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int xx = x + dx, yy = y + dy;
                        if (xx < 0 || yy < 0 || xx >= w || yy >= h) continue;
                        int k = yy * w + xx;
                        nearest = MathF.Min(nearest, depth.Z[k]);
                        own |= Own(s, depth.Face[k] - first, a, b, f1, f2);
                    }
                visible = own || q.Z <= nearest + Bias;
                // 3D tangent-plane visibility test: prevents thin curved silhouettes (e.g. 130 mm gun barrels) from
                // self-occluding against their own front surface 1 px inward while keeping back-side edges hidden.
                if (!visible && (uint)hitFace < (uint)faceNormals.Length)
                {
                    var nHit = faceNormals[hitFace];
                    if (Vector3.Dot(nHit, v.Look) > 0f) nHit = -nHit;
                    var dPos = v.Right * ((q.X - (x + 0.5f)) / v.Scale)
                             + v.Up * ((q.Y - (y + 0.5f)) / v.Scale)
                             + v.Look * (q.Z - depth.Z[k0]);
                    if (Vector3.Dot(nHit, dPos) >= -Bias) visible = true;
                }
            }
            if (visible)
            {
                if (ink != null) ink[k0] = true;
                if (angleMap != null && angleVal > angleMap[k0]) angleMap[k0] = angleVal;
            }
        }
    }

    /// `solid` kept to within `reach` pixels of a face: whatever the game drew behind the vehicle left out.
    internal static void Clip(bool[] solid, float[] z, int w, int h, int reach)
    {
        var across = new bool[solid.Length]; // a face within reach along the row
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                for (int d = -reach; d <= reach && !across[y * w + x]; d++)
                    across[y * w + x] = x + d >= 0 && x + d < w && !float.IsPositiveInfinity(z[y * w + x + d]);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                bool near = false;
                for (int d = -reach; d <= reach && !near; d++) near = y + d >= 0 && y + d < h && across[(y + d) * w + x];
                if (!near) solid[y * w + x] = false;
            }
    }

    /// The outline of what's drawn (`solid`): each drawn pixel next to an empty one.
    internal static void Outline(bool[] solid, int w, int h, bool[] ink)
    {
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (solid[y * w + x] && (x == 0 || y == 0 || x == w - 1 || y == h - 1 ||
                    !solid[y * w + x - 1] || !solid[y * w + x + 1] || !solid[(y - 1) * w + x] || !solid[(y + 1) * w + x]))
                    ink[y * w + x] = true;
    }

    /// Clean technical contours from the frontmost surfaces, not triangle edges. Show part boundaries,
    /// genuine depth steps and sharp bends (including acute > 90 deg noses); ignore coplanar splits, reversed winding and shallow facets.
    internal static void CleanContours(IReadOnlyList<Shape> shapes, View v, (float[] Z, int[] Face) depth, bool[] ink)
    {
        int count = shapes.Sum(s => s.N.Length), at = 0;
        var normals = new Vector3[count];
        var groups = new long[count];
        var enabled = new bool[count];
        for (int s = 0; s < shapes.Count; s++)
            foreach (var normal in shapes[s].N)
            {
                normals[at] = normal;
                groups[at] = shapes[s].ContourGroup >= 0 ? shapes[s].ContourGroup : -1L - s;
                enabled[at++] = shapes[s].Edges;
            }
        var clean = new bool[ink.Length];
        float step = 1 / v.Scale, jump = MathF.Max(0.002f, step * 0.75f);
        float sharp = MathF.Cos(50 * MathF.PI / 180);
        Vector3 FaceView(Vector3 n) => Vector3.Dot(n, v.Look) > 0f ? -n : n;
        void Compare(int p, int q, Vector3 across)
        {
            int a = depth.Face[p], b = depth.Face[q];
            // The captured silhouette is added separately, including unreadable parts.
            if (a < 0 || b < 0 || a == b || !enabled[a] || !enabled[b]) return;
            var na = FaceView(normals[a]);
            var nb = FaceView(normals[b]);
            float dz = depth.Z[q] - depth.Z[p];
            var delta = across * step + v.Look * dz;
            bool part = groups[a] != groups[b];
            // Both surfaces must see a step off their planes: a steep continuous face is not a depth break.
            // Grazing silhouettes (|Dot(n, Look)| < 0.18) with a real depth step are true occlusion boundaries.
            bool grazing = MathF.Abs(Vector3.Dot(na, v.Look)) < 0.18f || MathF.Abs(Vector3.Dot(nb, v.Look)) < 0.18f;
            bool gap = (MathF.Abs(Vector3.Dot(na, delta)) > jump && MathF.Abs(Vector3.Dot(nb, delta)) > jump)
                       || (grazing && MathF.Abs(dz) > MathF.Max(0.008f, 2.2f * step));
            bool corner = Vector3.Dot(na, nb) < sharp;
            if (part || gap || corner) clean[depth.Z[p] <= depth.Z[q] ? p : q] = true;
        }
        for (int y = 0; y < v.Height; y++)
            for (int x = 0; x < v.Width; x++)
            {
                int p = y * v.Width + x;
                if (x + 1 < v.Width) Compare(p, p + 1, v.Right);
                if (y + 1 < v.Height) Compare(p, p + v.Width, v.Up);
            }
        FilterComponents(clean, v.Width, v.Height, 5, ink);
    }

    static void FilterComponents(bool[] src, int w, int h, int minPixels, bool[] dst, byte[]? srcAngles = null, byte[]? dstAngles = null)
    {
        var visited = new bool[src.Length];
        var component = new List<int>();
        for (int p = 0; p < src.Length; p++)
        {
            if (!src[p] || visited[p]) continue;
            component.Clear(); component.Add(p); visited[p] = true;
            for (int k = 0; k < component.Count; k++)
            {
                int x = component[k] % w, y = component[k] / w;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int xx = x + dx, yy = y + dy;
                        if (xx < 0 || yy < 0 || xx >= w || yy >= h) continue;
                        int q = yy * w + xx;
                        if (src[q] && !visited[q]) { visited[q] = true; component.Add(q); }
                    }
            }
            if (component.Count >= minPixels)
            {
                foreach (int q in component)
                {
                    dst[q] = true;
                    if (srcAngles != null && dstAngles != null && srcAngles[q] > dstAngles[q])
                        dstAngles[q] = srcAngles[q];
                }
            }
        }
    }

    /// Builds separated technical feature maps for Clean Outlines 2.0:
    /// - PrimaryMask: outer silhouette, part boundaries, 3D intersections, grazing/occlusion steps, open edges, curved silhouettes.
    /// - CreaseAngleDeg: per-pixel 0..180 deg hard crease angle (supports instant live Studio Crease Angle scrubbing).
    /// - FineTreadMask: track-link / sprocket fine edges kept crisp at 1 px.
    /// - MicroDetailMask: < 75 mm rivets & micro-bolts projected against structDepth at crisp 1 px.
    internal static CleanFeatureMaps BuildCleanFeatureMaps(
        IReadOnlyList<Shape> shapes, View v, (float[] Z, int[] Face) structDepth, bool[] solidOutline)
    {
        int n = v.Width * v.Height;
        var primary = new bool[n];
        var creaseDeg = new byte[n];
        var fineTread = new bool[n];
        var micro = new bool[n];

        if (solidOutline != null && solidOutline.Length == n)
            Array.Copy(solidOutline, primary, n);

        int count = 0;
        for (int s = 0; s < shapes.Count; s++) count += shapes[s].N.Length;
        var normals = new Vector3[count];
        var groups = new long[count];
        var enabled = new bool[count];
        var isTread = new bool[count];
        int at = 0;
        for (int s = 0; s < shapes.Count; s++)
        {
            long grp = shapes[s].ContourGroup >= 0 ? shapes[s].ContourGroup : -1L - s;
            bool en = shapes[s].Edges;
            bool tr = shapes[s].IsFineTread;
            foreach (var normal in shapes[s].N)
            {
                normals[at] = normal;
                groups[at] = grp;
                enabled[at] = en;
                isTread[at] = tr;
                at++;
            }
        }

        // 1) Screen-space contour & intersection pass over structDepth (filtered for 5+ px components).
        var rawPrimary = new bool[n];
        var rawCrease = new bool[n];
        var rawCreaseDeg = new byte[n];
        var rawTread = new bool[n];
        float step = 1f / v.Scale, jump = MathF.Max(0.002f, step * 0.75f);
        float cos12 = MathF.Cos(12f * MathF.PI / 180f);
        Vector3 FaceView(Vector3 nVec) => Vector3.Dot(nVec, v.Look) > 0f ? -nVec : nVec;

        void Compare(int p, int q, Vector3 across)
        {
            int a = structDepth.Face[p], b = structDepth.Face[q];
            if (a < 0 || b < 0 || a == b || !enabled[a] || !enabled[b]) return;
            var na = FaceView(normals[a]);
            var nb = FaceView(normals[b]);
            float dz = structDepth.Z[q] - structDepth.Z[p];
            var delta = across * step + v.Look * dz;
            bool part = groups[a] != groups[b];
            bool grazing = MathF.Abs(Vector3.Dot(na, v.Look)) < 0.18f || MathF.Abs(Vector3.Dot(nb, v.Look)) < 0.18f;
            bool gap = (MathF.Abs(Vector3.Dot(na, delta)) > jump && MathF.Abs(Vector3.Dot(nb, delta)) > jump)
                       || (grazing && MathF.Abs(dz) > MathF.Max(0.008f, 2.2f * step));
            float dot = Math.Clamp(Vector3.Dot(na, nb), -1f, 1f);
            bool crease = dot < cos12;
            if (!part && !gap && !crease) return;

            int dst = structDepth.Z[p] <= structDepth.Z[q] ? p : q;
            if (isTread[a] || isTread[b])
            {
                rawTread[dst] = true;
                return;
            }
            if (part || gap)
                rawPrimary[dst] = true;
            if (crease)
            {
                byte deg = (byte)Math.Clamp((int)MathF.Round(MathF.Acos(dot) * (180f / MathF.PI)), 1, 180);
                rawCrease[dst] = true;
                if (deg > rawCreaseDeg[dst]) rawCreaseDeg[dst] = deg;
            }
        }

        for (int y = 0; y < v.Height; y++)
            for (int x = 0; x < v.Width; x++)
            {
                int p = y * v.Width + x;
                if (x + 1 < v.Width) Compare(p, p + 1, v.Right);
                if (y + 1 < v.Height) Compare(p, p + v.Width, v.Up);
            }

        FilterComponents(rawPrimary, v.Width, v.Height, 5, primary);
        FilterComponents(rawCrease, v.Width, v.Height, 5, new bool[n], rawCreaseDeg, creaseDeg);
        FilterComponents(rawTread, v.Width, v.Height, 3, fineTread);

        // 2) Continuous vector edges with 3D tangent-plane visibility (open edges, silhouettes, hard creases, fine treads).
        int first = 0;
        for (int si = 0; si < shapes.Count; si++)
        {
            var s = shapes[si];
            if (!s.Edges) { first += s.N.Length; continue; }
            var proj = s.P.Select(v.Project).ToArray();
            bool hasMicro = s.FaceIsMicroDetail.Length == s.N.Length;
            bool hasSmooth = s.EdgeIsSmooth.Length == s.E.Count;
            bool hasHard = s.EdgeHardAngleDeg.Length == s.E.Count;

            for (int ei = 0; ei < s.E.Count; ei++)
            {
                var (a, b, f1, f2, _) = s.E[ei];
                if (hasMicro && s.FaceIsMicroDetail[f1] && (f2 < 0 || s.FaceIsMicroDetail[f2])) continue;
                bool open = f2 < 0;
                bool viewSil = !open && MathF.Sign(Vector3.Dot(s.N[f1], v.Look)) != MathF.Sign(Vector3.Dot(s.N[f2], v.Look));
                bool smooth = hasSmooth && s.EdgeIsSmooth[ei];
                float hardDeg = hasHard
                    ? s.EdgeHardAngleDeg[ei]
                    : (open ? 180f : MathF.Acos(Math.Clamp(Vector3.Dot(s.N[f1], s.N[f2]), -1f, 1f)) * (180f / MathF.PI));

                if (s.IsFineTread)
                {
                    if (open || viewSil || (!smooth && hardDeg >= 12f))
                        Line(structDepth, v, normals, fineTread, null, 0, s, first, proj[a], proj[b], a, b, f1, f2);
                }
                else
                {
                    if (open || viewSil)
                        Line(structDepth, v, normals, primary, null, 0, s, first, proj[a], proj[b], a, b, f1, f2);
                    if (!open && !smooth && hardDeg >= 4f)
                    {
                        byte degByte = (byte)Math.Clamp((int)MathF.Round(hardDeg), 1, 180);
                        Line(structDepth, v, normals, null, creaseDeg, degByte, s, first, proj[a], proj[b], a, b, f1, f2);
                    }
                }
            }

            // 3) Project front-visible < 75 mm micro-detail islands (rivets/bolts) as crisp 1 px dots/outlines.
            if (hasMicro && !s.IsFineTread)
            {
                bool anyMicro = false;
                for (int f = 0; f < s.FaceIsMicroDetail.Length; f++)
                    if (s.FaceIsMicroDetail[f]) { anyMicro = true; break; }
                if (anyMicro)
                {
                    var microSolid = new bool[n];
                    bool drewAny = false;
                    for (int f = 0; f < s.N.Length; f++)
                    {
                        if (!s.FaceIsMicroDetail[f]) continue;
                        int t0 = f * 3;
                        drewAny |= RasterizeMicroTri(proj[s.T[t0]], proj[s.T[t0 + 1]], proj[s.T[t0 + 2]],
                            v.Width, v.Height, structDepth.Z, microSolid);
                    }
                    if (drewAny) Outline(microSolid, v.Width, v.Height, micro);
                }
            }

            first += s.N.Length;
        }

        return new CleanFeatureMaps(primary, creaseDeg, fineTread, micro);
    }

    static bool RasterizeMicroTri(Vector3 a, Vector3 b, Vector3 c, int w, int h, float[] structZ, bool[] microSolid)
    {
        float area = (b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y);
        if (MathF.Abs(area) < 1e-6f) return false;
        int x0 = Math.Max(0, (int)MathF.Floor(MathF.Min(a.X, MathF.Min(b.X, c.X))));
        int x1 = Math.Min(w - 1, (int)MathF.Ceiling(MathF.Max(a.X, MathF.Max(b.X, c.X))));
        int y0 = Math.Max(0, (int)MathF.Floor(MathF.Min(a.Y, MathF.Min(b.Y, c.Y))));
        int y1 = Math.Min(h - 1, (int)MathF.Ceiling(MathF.Max(a.Y, MathF.Max(b.Y, c.Y))));
        bool drew = false;
        const float Edge = -1e-4f;
        for (int y = y0; y <= y1; y++)
        {
            float py = y + 0.5f;
            for (int x = x0; x <= x1; x++)
            {
                float px = x + 0.5f;
                float wa = ((b.X - px) * (c.Y - py) - (c.X - px) * (b.Y - py)) / area;
                float wb = ((c.X - px) * (a.Y - py) - (a.X - px) * (c.Y - py)) / area;
                float wc = 1f - wa - wb;
                if (wa < Edge || wb < Edge || wc < Edge) continue;
                float d = wa * a.Z + wb * b.Z + wc * c.Z;
                int p = y * w + x;
                if (d <= structZ[p] + 0.005f) { microSolid[p] = true; drew = true; }
            }
        }
        return drew;
    }

    // ---------- writing on the sheet: a filled box, text, dimensions ----------

    /// A filled box in grey `g` (pixels from the bottom left, both corners included), cut to the picture.
    internal static void Box(byte[] rgb, int w, int h, int x0, int y0, int x1, int y1, byte g)
    {
        for (int y = Math.Max(0, Math.Min(y0, y1)); y <= Math.Min(h - 1, Math.Max(y0, y1)); y++)
            for (int x = Math.Max(0, Math.Min(x0, x1)); x <= Math.Min(w - 1, Math.Max(x0, x1)); x++)
            {
                int q = (y * w + x) * 3;
                rgb[q] = g; rgb[q + 1] = g; rgb[q + 2] = g;
            }
    }

    // A 5 x 7 pixel font, just the characters the sheet writes (rows from the top, # inked).
    static readonly Dictionary<char, string[]> Font = new()
    {
        ['0'] = new[] { ".###.", "#...#", "#..##", "#.#.#", "##..#", "#...#", ".###." },
        ['1'] = new[] { "..#..", ".##..", "..#..", "..#..", "..#..", "..#..", ".###." },
        ['2'] = new[] { ".###.", "#...#", "....#", "...#.", "..#..", ".#...", "#####" },
        ['3'] = new[] { "#####", "...#.", "..#..", "...#.", "....#", "#...#", ".###." },
        ['4'] = new[] { "...#.", "..##.", ".#.#.", "#..#.", "#####", "...#.", "...#." },
        ['5'] = new[] { "#####", "#....", "####.", "....#", "....#", "#...#", ".###." },
        ['6'] = new[] { "..##.", ".#...", "#....", "####.", "#...#", "#...#", ".###." },
        ['7'] = new[] { "#####", "....#", "...#.", "..#..", ".#...", ".#...", ".#..." },
        ['8'] = new[] { ".###.", "#...#", "#...#", ".###.", "#...#", "#...#", ".###." },
        ['9'] = new[] { ".###.", "#...#", "#...#", ".####", "....#", "...#.", ".##.." },
        ['.'] = new[] { ".....", ".....", ".....", ".....", ".....", ".##..", ".##.." },
        ['m'] = new[] { ".....", ".....", "##.#.", "#.#.#", "#.#.#", "#...#", "#...#" },
        ['A'] = new[] { ".###.", "#...#", "#...#", "#####", "#...#", "#...#", "#...#" },
        ['D'] = new[] { "####.", "#...#", "#...#", "#...#", "#...#", "#...#", "####." },
        ['E'] = new[] { "#####", "#....", "#....", "####.", "#....", "#....", "#####" },
        ['F'] = new[] { "#####", "#....", "#....", "####.", "#....", "#....", "#...." },
        ['I'] = new[] { ".###.", "..#..", "..#..", "..#..", "..#..", "..#..", ".###." },
        ['N'] = new[] { "#...#", "##..#", "#.#.#", "#..##", "#...#", "#...#", "#...#" },
        ['O'] = new[] { ".###.", "#...#", "#...#", "#...#", "#...#", "#...#", ".###." },
        ['P'] = new[] { "####.", "#...#", "#...#", "####.", "#....", "#....", "#...." },
        ['R'] = new[] { "####.", "#...#", "#...#", "####.", "#.#..", "#..#.", "#...#" },
        ['S'] = new[] { ".####", "#....", "#....", ".###.", "....#", "....#", "####." },
        ['T'] = new[] { "#####", "..#..", "..#..", "..#..", "..#..", "..#..", "..#.." },
    };

    internal static int TextWidth(string text, int size) => Math.Max(0, text.Length * 6 * size - size);
    internal static int TextHeight(int size) => 7 * size;

    /// `text` with its bottom left corner at (x, y), each font pixel `size` pixels square. Unknown characters are spaces.
    internal static void Text(byte[] rgb, int w, int h, string text, int x, int y, int size, byte g)
    {
        foreach (char c in text)
        {
            if (Font.TryGetValue(c, out var rows))
                for (int r = 0; r < 7; r++)
                    for (int k = 0; k < 5; k++)
                        if (rows[r][k] == '#')
                            Box(rgb, w, h, x + k * size, y + (6 - r) * size, x + (k + 1) * size - 1, y + (7 - r) * size - 1, g);
            x += 6 * size;
        }
    }

    /// A dimension, as drawings show one: a line from (x0, y0) to (x1, y1), across or up, with a mark at each end, and
    /// its measure written under it (across) or to its left (up).
    internal static void Dimension(byte[] rgb, int w, int h, int x0, int y0, int x1, int y1, string text, int size, byte g)
    {
        const int Mark = 12;
        if (y0 == y1)
        {
            Box(rgb, w, h, x0, y0 - 1, x1, y0 + 1, g);
            Box(rgb, w, h, x0 - 1, y0 - Mark, x0 + 1, y0 + Mark, g);
            Box(rgb, w, h, x1 - 1, y0 - Mark, x1 + 1, y0 + Mark, g);
            Text(rgb, w, h, text, (x0 + x1 - TextWidth(text, size)) / 2, y0 - Mark - 8 - TextHeight(size), size, g);
        }
        else
        {
            Box(rgb, w, h, x0 - 1, y0, x0 + 1, y1, g);
            Box(rgb, w, h, x0 - Mark, y0 - 1, x0 + Mark, y0 + 1, g);
            Box(rgb, w, h, x0 - Mark, y1 - 1, x0 + Mark, y1 + 1, g);
            Text(rgb, w, h, text, x0 - Mark - 10 - TextWidth(text, size), (y0 + y1 - TextHeight(size)) / 2, size, g);
        }
    }

    // ---------- free text (names, descriptions: any letters, any language) ----------

    /// `text` as Windows draws it (its own fonts, so any language shows, with the words wrapped to `maxWidth`): how much
    /// each pixel is inked, 0 to 255, rows from the top. Empty text gives a 0 x 0 picture.
    internal static (int W, int H, byte[] Ink) Words(string text, int pixelHeight, bool bold, int maxWidth)
    {
        if (string.IsNullOrWhiteSpace(text)) return (0, 0, Array.Empty<byte>());
        pixelHeight = Math.Clamp(pixelHeight, 1, 4096);
        maxWidth = Math.Max(1, maxWidth);
        IntPtr dc = CreateCompatibleDC(IntPtr.Zero), font = IntPtr.Zero, bitmap = IntPtr.Zero;
        IntPtr oldFont = IntPtr.Zero, oldBitmap = IntPtr.Zero;
        try
        {
            if (dc == IntPtr.Zero) throw new InvalidOperationException("Windows couldn't create a text drawing context");
            font = CreateFontW(-pixelHeight, 0, 0, 0, bold ? 700 : 400, 0, 0, 0, 1, 0, 0, 4, 0, "Segoe UI"); // 4: anti-aliased, not ClearType
            if (font == IntPtr.Zero) throw new InvalidOperationException("Windows couldn't create the text font");
            oldFont = SelectObject(dc, font);
            const uint Wrap = 0x10, NoPrefix = 0x800, Tabs = 0x40, Measure = 0x400;
            var box = new Rect { Right = maxWidth };
            DrawTextW(dc, text, -1, ref box, Wrap | NoPrefix | Tabs | Measure);
            if (box.Right > maxWidth)
            {
                // Word wrapping leaves an unbroken vehicle name wider than its column.
                // Split such words at grapheme boundaries so every character remains present.
                text = WrapLongWords(dc, text, maxWidth);
                box = new Rect { Right = maxWidth };
                DrawTextW(dc, text, -1, ref box, Wrap | NoPrefix | Tabs | Measure);
            }
            // DrawText's measurement can exceed the width for a single long word. Keep the
            // bitmap inside its reserved column rather than letting it overlap the next one.
            int w = Math.Clamp(box.Right, 1, maxWidth), h = Math.Max(1, box.Bottom);
            var info = new BitmapInfo { Size = 40, Width = w, Height = -h, Planes = 1, BitCount = 32 }; // -h: rows from the top
            bitmap = CreateDIBSection(dc, ref info, 0, out var bits, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero) throw new InvalidOperationException("Windows couldn't make a picture for the text");
            oldBitmap = SelectObject(dc, bitmap);
            var bgra = new byte[checked(w * h * 4)];
            Marshal.Copy(bgra, 0, bits, bgra.Length); // transparent text needs a known black background
            SetTextColor(dc, 0xFFFFFF);
            SetBkMode(dc, 1); // transparent: white letters on the picture's black
            var area = new Rect { Right = w, Bottom = h };
            DrawTextW(dc, text, -1, ref area, Wrap | NoPrefix | Tabs);
            Marshal.Copy(bits, bgra, 0, bgra.Length);
            var ink = new byte[w * h];
            for (int i = 0; i < ink.Length; i++) ink[i] = Math.Max(bgra[i * 4], Math.Max(bgra[i * 4 + 1], bgra[i * 4 + 2]));
            return (w, h, ink);
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero) SelectObject(dc, oldBitmap);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (oldFont != IntPtr.Zero) SelectObject(dc, oldFont);
            if (font != IntPtr.Zero) DeleteObject(font);
            if (dc != IntPtr.Zero) DeleteDC(dc);
        }
    }

    static string WrapLongWords(IntPtr dc, string text, int maxWidth) =>
        System.Text.RegularExpressions.Regex.Replace(text, @"\S+", match =>
        {
            string word = match.Value;
            var boundaries = System.Globalization.StringInfo.ParseCombiningCharacters(word).Append(word.Length).ToArray();
            var pieces = new List<string>();
            for (int start = 0; start + 1 < boundaries.Length;)
            {
                int low = start + 1, high = boundaries.Length - 1;
                while (low < high)
                {
                    int middle = low + (high - low + 1) / 2;
                    string part = word.Substring(boundaries[start], boundaries[middle] - boundaries[start]);
                    var area = new Rect();
                    DrawTextW(dc, part, -1, ref area, 0x800 | 0x400);
                    if (area.Right <= maxWidth) low = middle; else high = middle - 1;
                }
                pieces.Add(word.Substring(boundaries[start], boundaries[low] - boundaries[start]));
                start = low;
            }
            return string.Join("\n", pieces);
        });

    /// A Words picture onto the sheet in grey `g`, its top left corner at (x, top) (sheet rows from the bottom).
    internal static void Stamp(byte[] rgb, int w, int h, int x, int top, (int W, int H, byte[] Ink) words, byte g)
    {
        for (int row = 0; row < words.H; row++)
        {
            int y = top - row;
            if (y < 0 || y >= h) continue;
            for (int col = 0; col < words.W; col++)
            {
                int sx = x + col, a = words.Ink[row * words.W + col];
                if (a == 0 || sx < 0 || sx >= w) continue;
                int q = (y * w + sx) * 3;
                for (int c = 0; c < 3; c++) rgb[q + c] = (byte)((rgb[q + c] * (255 - a) + g * a) / 255);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    struct BitmapInfo
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant, Colours;
    }

    [DllImport("gdi32")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32")] static extern IntPtr SelectObject(IntPtr dc, IntPtr what);
    [DllImport("gdi32")] static extern bool DeleteObject(IntPtr what);
    [DllImport("gdi32")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateFontW(int height, int width, int escapement, int orientation, int weight, uint italic, uint underline, uint strikeOut,
        uint charSet, uint outPrecision, uint clipPrecision, uint quality, uint pitchAndFamily, string face);
    [DllImport("gdi32")] static extern uint SetTextColor(IntPtr dc, uint colour);
    [DllImport("gdi32")] static extern int SetBkMode(IntPtr dc, int mode);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int DrawTextW(IntPtr dc, string text, int length, ref Rect rect, uint format);

    /// A photo name that keeps an earlier shot taken in the same second.
    internal static string UnusedPath(string path)
    {
        if (!File.Exists(path)) return path;
        string folder = Path.GetDirectoryName(path) ?? "", stem = Path.GetFileNameWithoutExtension(path), extension = Path.GetExtension(path);
        for (int n = 2; ; n++)
        {
            string candidate = Path.Combine(folder, $"{stem} ({n}){extension}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    /// An RGB picture (three bytes a pixel, rows from the bottom) as a PNG file.
    internal static void SavePng(string path, int w, int h, byte[] rgb)
    {
        ArgumentNullException.ThrowIfNull(rgb);
        if (w <= 0 || h <= 0 || (long)w * h * 3 != rgb.Length)
            throw new ArgumentException("PNG dimensions must match the RGB image.");
        string destination = Path.GetFullPath(path);
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            // Finish a complete PNG beside the destination before replacing it. Invalid input
            // or a failed write must not truncate a player's previous successful export.
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
                var head = new byte[13];
                BigEndian(head, 0, w); BigEndian(head, 4, h);
                head[8] = 8; head[9] = 2; // 8 bits, RGB
                Chunk(file, "IHDR", head);
                using var packed = new MemoryStream();
                using (var z = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
                    for (int y = h - 1; y >= 0; y--) { z.WriteByte(0); z.Write(rgb, y * w * 3, w * 3); }
                // Reuse the compressed buffer instead of copying the entire PNG payload.
                Chunk(file, "IDAT", packed.GetBuffer().AsSpan(0, checked((int)packed.Length)));
                Chunk(file, "IEND", ReadOnlySpan<byte>.Empty);
            }
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
        }
    }

    static void Chunk(Stream s, string type, ReadOnlySpan<byte> data)
    {
        var head = new byte[8];
        BigEndian(head, 0, data.Length);
        for (int i = 0; i < 4; i++) head[4 + i] = (byte)type[i];
        s.Write(head);
        s.Write(data);
        uint crc = Crc(Crc(0xffffffff, head.AsSpan(4, 4)), data) ^ 0xffffffff;
        var tail = new byte[4];
        BigEndian(tail, 0, (int)crc);
        s.Write(tail);
    }

    static void BigEndian(byte[] b, int at, int v) { b[at] = (byte)(v >> 24); b[at + 1] = (byte)(v >> 16); b[at + 2] = (byte)(v >> 8); b[at + 3] = (byte)v; }

    static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xedb88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte value in data) crc = CrcTable[(crc ^ value) & 0xff] ^ (crc >> 8);
        return crc;
    }
}
