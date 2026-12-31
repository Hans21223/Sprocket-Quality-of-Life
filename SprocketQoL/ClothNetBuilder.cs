using System.Numerics;

namespace SprocketQoL;

/// Pure-C# (System.Numerics) mesh synthesis for Cloth & Camo Net 2.0.
/// Supports 4 modes:
///   1. Tarp (custom polygon outline + optional folded hem lip)
///   2. CamoNet (BarracudaScrim 3D ruffled foliage strips, Diamond 45° weave, or Square grid + ragged outer border)
///   3. CanvasBoot (collared tubular canvas dust cover with accordion pleats and slack gravity sag)
///   4. RolledTarp (conforms to armour below, tucked spiral end-caps, 15% cinched waist grooves under 2-3 tie-down straps)
/// Every emitted face has 3 or 4 corners, passes MeshPlans.ZeroNormal, and stays <= 65,535 corners.
public static class ClothNetBuilder
{
    public const int MaxCorners = ushort.MaxValue;

    public enum ClothStyle { Tarp = 0, CamoNet = 1, CanvasBoot = 2, RolledTarp = 3 }
    public enum NetPattern { BarracudaScrim = 0, Diamond = 1, Square = 2 }
    public enum ClothPinMode { FreeDrop = 0, SelectedAnchors = 1, FrontEdge = 2, FourCorners = 3 }

    public readonly record struct BootProfile(
        Vector3 StartCenter,
        float StartRx,
        float StartRy,
        Vector3 EndCenter,
        float EndRx,
        float EndRy,
        bool AlongZ);

    public sealed record ClothBuildOptions(
        ClothStyle Style = ClothStyle.Tarp,
        NetPattern Pattern = NetPattern.BarracudaScrim,
        ClothPinMode PinMode = ClothPinMode.FreeDrop,
        float Cell = 0.10f,
        float Stiffness = 0.15f,
        float Slack = 1.0f,
        float HoleShare = 0.60f,
        float HoleSizeMeters = 0.06f,
        float ScrimDensity = 0.55f,
        float RaggedEdge = 0.35f,
        bool HemLip = false,
        int StrapCount = 2,
        bool RotateRoll90 = false,
        int ThicknessMm = 1,
        bool PreserveOutline = true,
        int Seed = 1337,
        int Pleats = 4);

    public sealed record BuiltClothMesh(
        List<Vector3> Vertices,
        List<int[]> Faces,
        int ThicknessMm,
        string Summary,
        int CornerCount);

    /// Extracts a per-vertex active mask [cols * rows] matching the add-on's authored top-face polygon
    /// silhouette on XZ so triangular, L-shaped, or circular add-ons keep their shape when draped.
    public static bool[] ExtractTopPolygonMask(
        IReadOnlyList<Vector3> localVerts,
        IReadOnlyList<int[]> localFaces,
        Vector3 lo,
        Vector3 hi,
        int cols,
        int rows)
    {
        int n = cols * rows;
        var mask = new bool[n];
        if (localVerts.Count < 3 || localFaces.Count == 0 || cols < 2 || rows < 2)
        {
            Array.Fill(mask, true);
            return mask;
        }

        // Collect 2D XZ triangles from top-facing faces (normal.Y > 0.25), falling back to all faces if none face up.
        var tris2D = new List<(Vector2 A, Vector2 B, Vector2 C)>();
        void Collect(bool topOnly)
        {
            foreach (var f in localFaces)
            {
                if (f.Length < 3) continue;
                if (topOnly)
                {
                    var fn = Vector3.Cross(localVerts[f[1]] - localVerts[f[0]], localVerts[f[2]] - localVerts[f[0]]);
                    float fl = fn.Length();
                    if (fl < 1e-9f || fn.Y / fl <= 0.25f) continue;
                }
                var a = new Vector2(localVerts[f[0]].X, localVerts[f[0]].Z);
                for (int k = 1; k + 1 < f.Length; k++)
                {
                    var b = new Vector2(localVerts[f[k]].X, localVerts[f[k]].Z);
                    var c = new Vector2(localVerts[f[k + 1]].X, localVerts[f[k + 1]].Z);
                    if (MathF.Abs((b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X)) > 1e-8f)
                        tris2D.Add((a, b, c));
                }
            }
        }
        Collect(topOnly: true);
        if (tris2D.Count == 0) Collect(topOnly: false);
        if (tris2D.Count == 0)
        {
            Array.Fill(mask, true);
            return mask;
        }

        float dx = MathF.Max(hi.X - lo.X, 1e-5f);
        float dz = MathF.Max(hi.Z - lo.Z, 1e-5f);
        float eps = MathF.Max(dx / (cols - 1f), dz / (rows - 1f)) * 0.12f;

        bool PointInside(Vector2 p)
        {
            for (int t = 0; t < tris2D.Count; t++)
                if (PointInTri2D(p, tris2D[t].A, tris2D[t].B, tris2D[t].C, eps))
                    return true;
            return false;
        }

        // Activate cells whose center lies inside the top polygon, then activate all 4 corner vertices of each active cell.
        int activeCells = 0;
        for (int j = 0; j + 1 < rows; j++)
        {
            float z = lo.Z + dz * ((j + 0.5f) / (rows - 1f));
            for (int i = 0; i + 1 < cols; i++)
            {
                float x = lo.X + dx * ((i + 0.5f) / (cols - 1f));
                if (!PointInside(new Vector2(x, z))) continue;
                int a = j * cols + i;
                mask[a] = true;
                mask[a + 1] = true;
                mask[a + cols] = true;
                mask[a + cols + 1] = true;
                activeCells++;
            }
        }

        if (activeCells == 0)
            Array.Fill(mask, true);
        return mask;
    }

    /// Extracts a per-vertex active mask [cols * rows] in Vehicle Space by projecting top-facing faces
    /// (vehicle normal.Y > 0.2f, falling back to all faces) onto the (across, along) 2D UV basis [0..1] x [0..1].
    public static bool[] ExtractVehicleTopPolygonMask(
        IReadOnlyList<Vector3> vehicleVerts,
        IReadOnlyList<int[]> faces,
        Vector3 corner,
        Vector3 across,
        Vector3 along,
        int cols,
        int rows)
    {
        int n = cols * rows;
        var mask = new bool[n];
        if (vehicleVerts.Count < 3 || faces.Count == 0 || cols < 2 || rows < 2)
        {
            Array.Fill(mask, true);
            return mask;
        }

        var a2 = new Vector2(across.X, across.Z);
        var b2 = new Vector2(along.X, along.Z);
        float det = a2.X * b2.Y - a2.Y * b2.X;
        float aLenSq = MathF.Max(across.LengthSquared(), 1e-8f);
        float bLenSq = MathF.Max(along.LengthSquared(), 1e-8f);

        Vector2 ToUV(Vector3 p)
        {
            if (MathF.Abs(det) > 1e-10f)
            {
                float dx = p.X - corner.X, dz = p.Z - corner.Z;
                return new Vector2((dx * b2.Y - dz * b2.X) / det, (a2.X * dz - a2.Y * dx) / det);
            }
            var d = p - corner;
            return new Vector2(Vector3.Dot(d, across) / aLenSq, Vector3.Dot(d, along) / bLenSq);
        }

        var trisUV = new List<(Vector2 A, Vector2 B, Vector2 C)>();
        void Collect(bool topOnly)
        {
            foreach (var f in faces)
            {
                if (f.Length < 3) continue;
                if (topOnly)
                {
                    var fn = Vector3.Cross(vehicleVerts[f[1]] - vehicleVerts[f[0]], vehicleVerts[f[2]] - vehicleVerts[f[0]]);
                    float fl = fn.Length();
                    if (fl < 1e-9f || fn.Y / fl <= 0.2f) continue;
                }
                var a = ToUV(vehicleVerts[f[0]]);
                for (int k = 1; k + 1 < f.Length; k++)
                {
                    var b = ToUV(vehicleVerts[f[k]]);
                    var c = ToUV(vehicleVerts[f[k + 1]]);
                    if (MathF.Abs(Cross2D(b - a, c - a)) > 1e-8f)
                        trisUV.Add((a, b, c));
                }
            }
        }
        Collect(topOnly: true);
        if (trisUV.Count == 0) Collect(topOnly: false);
        if (trisUV.Count == 0)
        {
            Array.Fill(mask, true);
            return mask;
        }

        float eps = MathF.Max(1f / (cols - 1f), 1f / (rows - 1f)) * 0.12f;
        bool PointInside(Vector2 uv)
        {
            for (int t = 0; t < trisUV.Count; t++)
                if (PointInTri2D(uv, trisUV[t].A, trisUV[t].B, trisUV[t].C, eps))
                    return true;
            return false;
        }

        int activeCells = 0;
        for (int j = 0; j + 1 < rows; j++)
        {
            float v = (j + 0.5f) / (rows - 1f);
            for (int i = 0; i + 1 < cols; i++)
            {
                float u = (i + 0.5f) / (cols - 1f);
                if (!PointInside(new Vector2(u, v))) continue;
                int a = j * cols + i;
                mask[a] = true;
                mask[a + 1] = true;
                mask[a + cols] = true;
                mask[a + cols + 1] = true;
                activeCells++;
            }
        }

        if (activeCells == 0)
            Array.Fill(mask, true);
        return mask;
    }

    /// Estimates the output face-corner count for UI budget display (`X / 65,535 corners`).
    public static int EstimateCorners(int cols, int rows, ClothBuildOptions opt, bool[]? activeMask = null)
    {
        if (opt.Style == ClothStyle.RolledTarp)
        {
            int straps = Math.Clamp(opt.StrapCount, 0, 5);
            return 24 * 16 * 4 + 2 * 16 * 3 + straps * 16 * 4;
        }
        if (opt.Style == ClothStyle.CanvasBoot)
        {
            int rings = Math.Clamp(Math.Max(rows, 10), 6, 32);
            int segs = Math.Clamp(Math.Max(cols, 12), 8, 32);
            return (rings - 1) * segs * 4;
        }

        int cells = CountActiveCells(cols, rows, activeMask);
        if (opt.Style == ClothStyle.Tarp)
        {
            int hem = opt.HemLip ? 2 * (cols + rows) * 4 : 0;
            return Math.Min(MaxCorners, cells * 4 + hem);
        }

        // CamoNet
        float raggedKeep = 1f - Math.Clamp(opt.RaggedEdge, 0f, 1f) * 0.15f;
        int kept = Math.Max(1, (int)MathF.Round(cells * raggedKeep));
        return opt.Pattern switch
        {
            NetPattern.BarracudaScrim => Math.Min(MaxCorners, kept * 4 + (int)MathF.Round(kept * Math.Clamp(opt.ScrimDensity, 0f, 1f) * 1.4f) * 4),
            NetPattern.Diamond => Math.Min(MaxCorners, kept * 12),
            _ => EstimateSquareNetCorners(kept, opt),
        };
    }

    static int EstimateSquareNetCorners(int keptCells, ClothBuildOptions opt)
    {
        float hole = Math.Clamp(opt.HoleShare, 0.25f, 0.85f);
        int split = opt.HoleSizeMeters > 1e-4f
            ? Math.Clamp((int)MathF.Ceiling(opt.Cell * hole / opt.HoleSizeMeters - 1e-4f), 1, 8)
            : 1;
        long total = (long)keptCells * split * split * 16;
        return (int)Math.Min(int.MaxValue, total);
    }

    /// Unified entry point from a settled Cloth.Result (or bounds/colliders for RolledTarp / CanvasBoot).
    /// Synthesizes all physical millimetre geometry in Vehicle Space first, then transforms by `intoShape`
    /// and flips face winding when `intoShape.GetDeterminant() < 0` so mirrored/non-uniformly scaled add-ons
    /// never distort or turn inside-out.
    public static BuiltClothMesh Build(
        Cloth.Result settled,
        Matrix4x4 intoShape,
        bool acrossAlongUp,
        ClothBuildOptions opt,
        bool[]? activeMask = null,
        Vector3 addOnBoundsMin = default,
        Vector3 addOnBoundsMax = default,
        IReadOnlyList<(Vector3 A, Vector3 B, Vector3 C)>? solidWorld = null,
        IReadOnlyList<Cloth.Capsule>? capsulesWorld = null,
        float floorWorld = 0f,
        Matrix4x4? shapeToWorld = null,
        BootProfile? bootProfile = null)
    {
        var s2w = shapeToWorld ?? (Matrix4x4.Invert(intoShape, out var inv) ? inv : Matrix4x4.Identity);
        if (opt.Style == ClothStyle.RolledTarp)
            return BuildRolledTarp(addOnBoundsMin, addOnBoundsMax, s2w, intoShape, solidWorld, capsulesWorld, floorWorld, opt);

        BuiltClothMesh worldMesh;
        if (opt.Style == ClothStyle.CamoNet)
        {
            worldMesh = BuildCamoNet(settled.Points, settled.Columns, settled.Rows, acrossAlongUp, opt, activeMask);
        }
        else if (opt.Style == ClothStyle.CanvasBoot)
        {
            var (wMin, wMax) = TransformBounds(addOnBoundsMin, addOnBoundsMax, s2w);
            worldMesh = BuildCanvasBoot(settled.Points, settled.Columns, settled.Rows, acrossAlongUp, opt,
                wMin, wMax, solidWorld, capsulesWorld, floorWorld, bootProfile);
        }
        else
        {
            worldMesh = BuildTarp(settled.Points, settled.Columns, settled.Rows, acrossAlongUp, opt, activeMask,
                solidWorld, capsulesWorld, floorWorld);
        }

        return TransformMeshToLocal(worldMesh, intoShape);
    }

    static (Vector3 Min, Vector3 Max) TransformBounds(Vector3 lo, Vector3 hi, Matrix4x4 xform)
    {
        if (Vector3.DistanceSquared(lo, hi) < 1e-8f) return (lo, hi);
        var wMin = new Vector3(float.MaxValue);
        var wMax = new Vector3(float.MinValue);
        for (int ix = 0; ix < 2; ix++)
            for (int iy = 0; iy < 2; iy++)
                for (int iz = 0; iz < 2; iz++)
                {
                    var pt = Vector3.Transform(new Vector3(ix == 0 ? lo.X : hi.X, iy == 0 ? lo.Y : hi.Y, iz == 0 ? lo.Z : hi.Z), xform);
                    wMin = Vector3.Min(wMin, pt);
                    wMax = Vector3.Max(wMax, pt);
                }
        return (wMin, wMax);
    }

    static BuiltClothMesh TransformMeshToLocal(BuiltClothMesh worldMesh, Matrix4x4 intoShape)
    {
        bool flip = intoShape.GetDeterminant() < 0f;
        var localVerts = new List<Vector3>(worldMesh.Vertices.Count);
        for (int i = 0; i < worldMesh.Vertices.Count; i++)
            localVerts.Add(Vector3.Transform(worldMesh.Vertices[i], intoShape));

        var localFaces = new List<int[]>(worldMesh.Faces.Count);
        for (int i = 0; i < worldMesh.Faces.Count; i++)
        {
            var f = (int[])worldMesh.Faces[i].Clone();
            if (flip) Array.Reverse(f);
            localFaces.Add(f);
        }

        return FinalizeMesh(localVerts, localFaces, worldMesh.ThicknessMm, worldMesh.Summary);
    }

    /// Mode 1: Shape-Preserving Tarp with optional folded HemLip border.
    public static BuiltClothMesh BuildTarp(
        IReadOnlyList<Vector3> localPoints,
        int cols,
        int rows,
        bool acrossAlongUp,
        ClothBuildOptions opt,
        bool[]? activeMask = null,
        IReadOnlyList<(Vector3 A, Vector3 B, Vector3 C)>? solidWorld = null,
        IReadOnlyList<Cloth.Capsule>? capsulesWorld = null,
        float floorWorld = float.NegativeInfinity)
    {
        var verts = new List<Vector3>(localPoints);
        var faces = new List<int[]>();
        var cellActive = ComputeActiveCells(cols, rows, activeMask);

        for (int j = 0; j + 1 < rows; j++)
            for (int i = 0; i + 1 < cols; i++)
            {
                if (!cellActive[j * (cols - 1) + i]) continue;
                int a = j * cols + i;
                faces.Add(acrossAlongUp
                    ? new[] { a, a + 1, a + cols + 1, a + cols }
                    : new[] { a, a + cols, a + cols + 1, a + 1 });
            }

        if (opt.HemLip && faces.Count > 0)
            AppendHemLip(verts, faces, hemDepthMeters: 0.015f, floorWorld: floorWorld);

        int thickness = Math.Clamp(opt.ThicknessMm, 1, 10);
        return FinalizeMesh(verts, faces, thickness,
            $"Tarp ({cols}×{rows}{(opt.HemLip ? ", hem lip" : "")}, {thickness} mm)");
    }

    /// Mode 2: Camo Net 2.0 (BarracudaScrim 3D foliage strips, Diamond 45° weave, or Square grid) + Ragged outer border.
    public static BuiltClothMesh BuildCamoNet(
        IReadOnlyList<Vector3> localPoints,
        int cols,
        int rows,
        bool acrossAlongUp,
        ClothBuildOptions opt,
        bool[]? activeMask = null)
    {
        int thickness = Math.Clamp(opt.ThicknessMm, 1, 10);
        var cellActive = ComputeActiveCells(cols, rows, activeMask);
        ApplyRaggedBorder(cellActive, cols - 1, rows - 1, Math.Clamp(opt.RaggedEdge, 0f, 1f), opt.Seed);

        if (opt.Pattern == NetPattern.BarracudaScrim)
            return BuildBarracudaScrim(localPoints, cols, rows, acrossAlongUp, cellActive, opt, thickness);
        if (opt.Pattern == NetPattern.Diamond)
            return BuildDiamondNet(localPoints, cols, rows, acrossAlongUp, cellActive, opt, thickness);
        return BuildSquareNet(localPoints, cols, rows, acrossAlongUp, cellActive, opt, thickness);
    }

    static BuiltClothMesh BuildBarracudaScrim(
        IReadOnlyList<Vector3> localPoints, int cols, int rows, bool acrossAlongUp,
        bool[] cellActive, ClothBuildOptions opt, int thickness)
    {
        var verts = new List<Vector3>(localPoints);
        var faces = new List<int[]>();
        int cellCols = cols - 1, cellRows = rows - 1;
        int corners = 0;

        for (int j = 0; j < cellRows; j++)
            for (int i = 0; i < cellCols; i++)
            {
                if (!cellActive[j * cellCols + i]) continue;
                int a = j * cols + i;
                var q = acrossAlongUp
                    ? new[] { a, a + 1, a + cols + 1, a + cols }
                    : new[] { a, a + cols, a + cols + 1, a + 1 };
                if (corners + 4 > MaxCorners) break;
                faces.Add(q);
                corners += 4;
            }

        // Deterministic 3D ruffled burlap/foliage scrim strips lifted 15–45 mm above active cells.
        float density = Math.Clamp(opt.ScrimDensity, 0f, 1f);
        int scrimCount = 0;
        if (density > 0.01f)
        {
            for (int j = 0; j < cellRows; j++)
                for (int i = 0; i < cellCols; i++)
                {
                    if (!cellActive[j * cellCols + i]) continue;
                    int cellId = j * cellCols + i;
                    float r0 = Hash01(opt.Seed, cellId, 11);
                    if (r0 > density) continue;
                    if (corners + 4 > MaxCorners) break;

                    int a = j * cols + i;
                    var p0 = localPoints[a];
                    var p1 = localPoints[a + 1];
                    var p2 = localPoints[a + cols + 1];
                    var p3 = localPoints[a + cols];
                    var center = (p0 + p1 + p2 + p3) * 0.25f;
                    var uDir = p1 - p0;
                    var vDir = p3 - p0;
                    var normal = acrossAlongUp ? Vector3.Cross(uDir, vDir) : Vector3.Cross(vDir, uDir);
                    float nLen = normal.Length();
                    if (nLen < 1e-6f) continue;
                    normal /= nLen;

                    float uLen = uDir.Length(), vLen = vDir.Length();
                    if (uLen < 0.008f || vLen < 0.008f) continue;
                    var tU = uDir / uLen;
                    var tV = Vector3.Normalize(Vector3.Cross(normal, tU));

                    float angle = Hash01(opt.Seed, cellId, 23) * MathF.PI * 2f;
                    var dir = tU * MathF.Cos(angle) + tV * MathF.Sin(angle);
                    var side = Vector3.Cross(normal, dir);

                    float stripLen = MathF.Max(0.025f, MathF.Min(uLen, vLen) * (0.55f + 0.45f * Hash01(opt.Seed, cellId, 37)));
                    float stripW = MathF.Max(0.014f, stripLen * (0.28f + 0.18f * Hash01(opt.Seed, cellId, 41)));
                    float lift = 0.015f + 0.030f * Hash01(opt.Seed, cellId, 53); // 15..45 mm ruffle
                    float tilt = (Hash01(opt.Seed, cellId, 67) - 0.5f) * 0.018f;

                    var basePos = center + normal * 0.004f;
                    int b0 = verts.Count;
                    verts.Add(basePos - side * (stripW * 0.5f));
                    verts.Add(basePos + side * (stripW * 0.5f));
                    verts.Add(basePos + dir * stripLen + side * (stripW * 0.35f) + normal * (lift + tilt));
                    verts.Add(basePos + dir * stripLen - side * (stripW * 0.35f) + normal * (lift - tilt));
                    faces.Add(new[] { b0, b0 + 3, b0 + 2, b0 + 1 });
                    corners += 4;
                    scrimCount++;
                }
        }

        return FinalizeMesh(verts, faces, thickness,
            $"Barracuda Scrim camo net ({scrimCount} 3D scrim strips, {thickness} mm)");
    }

    static BuiltClothMesh BuildDiamondNet(
        IReadOnlyList<Vector3> localPoints, int cols, int rows, bool acrossAlongUp,
        bool[] cellActive, ClothBuildOptions opt, int thickness)
    {
        var verts = new List<Vector3>(localPoints);
        var faces = new List<int[]>();
        int cellCols = cols - 1, cellRows = rows - 1;
        float hole = Math.Clamp(opt.HoleShare, 0.30f, 0.82f);
        int corners = 0;

        for (int j = 0; j < cellRows; j++)
            for (int i = 0; i < cellCols; i++)
            {
                if (!cellActive[j * cellCols + i]) continue;
                if (corners + 12 > MaxCorners) break;
                int a = j * cols + i;
                var cell = acrossAlongUp
                    ? new[] { a, a + 1, a + cols + 1, a + cols }
                    : new[] { a, a + cols, a + cols + 1, a + 1 };

                var c0 = localPoints[cell[0]];
                var c1 = localPoints[cell[1]];
                var c2 = localPoints[cell[2]];
                var c3 = localPoints[cell[3]];
                var mid = (c0 + c1 + c2 + c3) * 0.25f;

                // Edge midpoints pulled slightly toward center to open a crisp 45° diamond aperture,
                // plus subtle organic sag jitter.
                float sag = (Hash01(opt.Seed, j * cellCols + i, 91) - 0.5f) * 0.006f;
                var sagVec = new Vector3(0f, sag, 0f);
                var m0 = Vector3.Lerp((c0 + c1) * 0.5f, mid, 1f - hole) + sagVec;
                var m1 = Vector3.Lerp((c1 + c2) * 0.5f, mid, 1f - hole) + sagVec;
                var m2 = Vector3.Lerp((c2 + c3) * 0.5f, mid, 1f - hole) + sagVec;
                var m3 = Vector3.Lerp((c3 + c0) * 0.5f, mid, 1f - hole) + sagVec;

                int idx = verts.Count;
                verts.Add(m0); verts.Add(m1); verts.Add(m2); verts.Add(m3);

                // 4 corner triangles framing the central 45° diamond opening (12 corners per cell)
                faces.Add(new[] { cell[0], idx, idx + 3 });
                faces.Add(new[] { cell[1], idx + 1, idx });
                faces.Add(new[] { cell[2], idx + 2, idx + 1 });
                faces.Add(new[] { cell[3], idx + 3, idx + 2 });
                corners += 12;
            }

        return FinalizeMesh(verts, faces, thickness,
            $"Diamond camo net ({faces.Count} cord facets, {thickness} mm)");
    }

    static BuiltClothMesh BuildSquareNet(
        IReadOnlyList<Vector3> localPoints, int cols, int rows, bool acrossAlongUp,
        bool[] cellActive, ClothBuildOptions opt, int thickness)
    {
        float hole = Math.Clamp(opt.HoleShare, 0.25f, 0.85f);
        int cellCols = cols - 1, cellRows = rows - 1;
        int activeCount = cellActive.Count(c => c);
        int requestedSplit = opt.HoleSizeMeters > 1e-4f
            ? Math.Clamp((int)MathF.Ceiling(opt.Cell * hole / opt.HoleSizeMeters - 1e-4f), 1, 8)
            : 1;
        // Automatically clamp split so corner count never overflows Sprocket's 65,535 limit.
        int split = requestedSplit;
        while (split > 1 && (long)activeCount * split * split * 16 > MaxCorners)
            split--;

        var verts = new List<Vector3>();
        var faces = new List<int[]>();
        int corners = 0;

        for (int j = 0; j < cellRows; j++)
            for (int i = 0; i < cellCols; i++)
            {
                if (!cellActive[j * cellCols + i]) continue;
                int a = j * cols + i;
                var p00 = localPoints[a];
                var p10 = localPoints[a + 1];
                var p11 = localPoints[a + cols + 1];
                var p01 = localPoints[a + cols];

                for (int sj = 0; sj < split; sj++)
                    for (int si = 0; si < split; si++)
                    {
                        if (corners + 16 > MaxCorners) break;
                        float u0 = si / (float)split, u1 = (si + 1) / (float)split;
                        float v0 = sj / (float)split, v1 = (sj + 1) / (float)split;
                        Vector3 Sample(float u, float v) =>
                            Vector3.Lerp(Vector3.Lerp(p00, p10, u), Vector3.Lerp(p01, p11, u), v);

                        var q0 = Sample(u0, v0);
                        var q1 = acrossAlongUp ? Sample(u1, v0) : Sample(u0, v1);
                        var q2 = Sample(u1, v1);
                        var q3 = acrossAlongUp ? Sample(u0, v1) : Sample(u1, v0);
                        var mid = (q0 + q1 + q2 + q3) * 0.25f;

                        int outer = verts.Count;
                        verts.Add(q0); verts.Add(q1); verts.Add(q2); verts.Add(q3);
                        int inner = verts.Count;
                        verts.Add(mid + (q0 - mid) * hole);
                        verts.Add(mid + (q1 - mid) * hole);
                        verts.Add(mid + (q2 - mid) * hole);
                        verts.Add(mid + (q3 - mid) * hole);

                        for (int k = 0; k < 4; k++)
                            faces.Add(new[] { outer + k, outer + (k + 1) % 4, inner + (k + 1) % 4, inner + k });
                        corners += 16;
                    }
            }

        return FinalizeMesh(verts, faces, thickness,
            $"Square camo net ({split}×{split} cells, {thickness} mm)");
    }

    /// Mode 3: Collared tubular Canvas Gun Boot pinned at both open ends with accordion pleats, optional tapered
    /// BootProfile interpolation, slack gravity sag, and barrel/hull clearance.
    public static BuiltClothMesh BuildCanvasBoot(
        IReadOnlyList<Vector3> localPoints,
        int cols,
        int rows,
        bool acrossAlongUp,
        ClothBuildOptions opt,
        Vector3 boundsMin = default,
        Vector3 boundsMax = default,
        IReadOnlyList<(Vector3 A, Vector3 B, Vector3 C)>? solidWorld = null,
        IReadOnlyList<Cloth.Capsule>? capsulesWorld = null,
        float floorWorld = float.NegativeInfinity,
        BootProfile? bootProfile = null)
    {
        int thickness = Math.Clamp(opt.ThicknessMm, 1, 10);
        int rings = Math.Clamp(Math.Max(rows, 14), 8, 28);
        int segs = Math.Clamp(Math.Max(cols, 16), 10, 28);
        float slack = Math.Clamp(opt.Slack, 1.0f, 1.4f);
        int pleats = Math.Clamp(opt.Pleats, 2, 8);

        Vector3 startCenter, endCenter, axis, right, up;
        float startRx, startRy, endRx, endRy;

        if (bootProfile is { } bp)
        {
            startCenter = bp.StartCenter;
            endCenter = bp.EndCenter;
            startRx = MathF.Max(bp.StartRx, 0.03f);
            startRy = MathF.Max(bp.StartRy, 0.03f);
            endRx = MathF.Max(bp.EndRx, 0.03f);
            endRy = MathF.Max(bp.EndRy, 0.03f);

            var span = endCenter - startCenter;
            float spanLen = span.Length();
            if (opt.RotateRoll90 && spanLen > 1e-4f)
            {
                var mid = (startCenter + endCenter) * 0.5f;
                var dir = span / spanLen;
                var perp = Vector3.Cross(Vector3.UnitY, dir);
                if (perp.LengthSquared() < 1e-6f) perp = Vector3.UnitX;
                perp = Vector3.Normalize(perp);
                float half = MathF.Max((startRx + endRx) * 0.5f, 0.04f);
                startCenter = mid - perp * half;
                endCenter = mid + perp * half;
                startRx = endRx = MathF.Max(spanLen * 0.5f, 0.04f);
                span = endCenter - startCenter;
                spanLen = span.Length();
            }

            axis = spanLen > 1e-6f ? span / spanLen : (bp.AlongZ ? Vector3.UnitZ : Vector3.UnitX);
            var upRef = MathF.Abs(Vector3.Dot(axis, Vector3.UnitY)) > 0.92f ? Vector3.UnitZ : Vector3.UnitY;
            right = Vector3.Normalize(Vector3.Cross(upRef, axis));
            up = Vector3.Normalize(Vector3.Cross(axis, right));
        }
        else
        {
            // Derive boot bounding box from provided bounds or localPoints.
            Vector3 lo = boundsMin, hi = boundsMax;
            if (Vector3.DistanceSquared(lo, hi) < 1e-6f && localPoints.Count > 0)
            {
                lo = new Vector3(float.MaxValue); hi = new Vector3(float.MinValue);
                for (int i = 0; i < localPoints.Count; i++)
                {
                    lo = Vector3.Min(lo, localPoints[i]);
                    hi = Vector3.Max(hi, localPoints[i]);
                }
            }

            var size = hi - lo;
            var center = (lo + hi) * 0.5f;
            bool alongZ = size.Z >= size.X;
            if (opt.RotateRoll90) alongZ = !alongZ;
            float length = MathF.Max(alongZ ? size.Z : size.X, 0.08f);
            float rx = MathF.Max((alongZ ? size.X : size.Z) * 0.5f, 0.04f);
            float ry = MathF.Max(size.Y * 0.5f, 0.04f);
            axis = alongZ ? Vector3.UnitZ : Vector3.UnitX;
            right = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, axis));
            up = Vector3.Normalize(Vector3.Cross(axis, right));
            startCenter = center - axis * (length * 0.5f);
            endCenter = center + axis * (length * 0.5f);
            startRx = endRx = rx;
            startRy = endRy = ry;
        }

        // Build closed tube rings pinned at ring 0 and ring (rings-1), then relax middle rings with pleats + gravity sag.
        var verts = new List<Vector3>(rings * segs);
        for (int r = 0; r < rings; r++)
        {
            float t = r / (rings - 1f); // 0..1 along boot axis
            var ringCenter = Vector3.Lerp(startCenter, endCenter, t);
            float rx = startRx + (endRx - startRx) * t;
            float ry = startRy + (endRy - startRy) * t;
            float env = MathF.Sin(MathF.PI * t); // 0 at both pinned collars, 1 in middle
            float pleatWave = MathF.Sin(t * pleats * MathF.PI * 2f) * (0.06f + (slack - 1f) * 0.45f) * env;
            float sagDrop = -env * (slack - 0.96f) * MathF.Min(rx, ry) * 0.55f;

            for (int s = 0; s < segs; s++)
            {
                float theta = (s / (float)segs) * MathF.PI * 2f;
                float cosT = MathF.Cos(theta), sinT = MathF.Sin(theta);
                float radialScale = 1f + pleatWave + (sinT < 0f ? -sinT * (slack - 1f) * 0.25f * env : 0f);
                float u = cosT * rx * radialScale;
                float v = sinT * ry * radialScale + sagDrop;
                var pt = ringCenter + right * u + up * v;

                // Push vertices clear of gun barrel capsules, hull solids, and floor.
                if (capsulesWorld != null)
                {
                    for (int c = 0; c < capsulesWorld.Count; c++)
                        if (Cloth.PushOutOfCapsule(pt, capsulesWorld[c], 0.008f, out var pushed))
                            pt = pushed;
                }
                if (r > 0 && r + 1 < rings && solidWorld != null && solidWorld.Count > 0)
                {
                    PushPointClearOfSolids(ref pt, ringCenter, solidWorld, 0.006f);
                }
                if (float.IsFinite(floorWorld) && pt.Y < floorWorld + 0.005f)
                    pt.Y = floorWorld + 0.005f;

                verts.Add(pt);
            }
        }

        var faces = new List<int[]>((rings - 1) * segs);
        for (int r = 0; r + 1 < rings; r++)
            for (int s = 0; s < segs; s++)
            {
                int ns = (s + 1) % segs;
                int a = r * segs + s;
                int b = r * segs + ns;
                int c = (r + 1) * segs + ns;
                int d = (r + 1) * segs + s;
                faces.Add(new[] { a, b, c, d });
            }

        return FinalizeMesh(verts, faces, thickness,
            $"Canvas gun boot ({rings} rings × {segs} segs, {pleats} pleats, {thickness} mm)");
    }

    static void PushPointClearOfSolids(ref Vector3 pt, Vector3 refCenter, IReadOnlyList<(Vector3 A, Vector3 B, Vector3 C)> solid, float gap)
    {
        for (int t = 0; t < solid.Count; t++)
        {
            var (a, b, c) = solid[t];
            var n = Vector3.Cross(b - a, c - a);
            float nLen = n.Length();
            if (nLen < 1e-8f) continue;
            n /= nLen;
            float dist = Vector3.Dot(pt - a, n);
            if (dist >= gap || dist < -0.08f) continue;
            float refDist = Vector3.Dot(refCenter - a, n);
            if (refDist < -0.02f) continue;
            // Quick AABB check around triangle
            float pad = gap + 0.02f;
            if (pt.X < MathF.Min(a.X, MathF.Min(b.X, c.X)) - pad || pt.X > MathF.Max(a.X, MathF.Max(b.X, c.X)) + pad) continue;
            if (pt.Y < MathF.Min(a.Y, MathF.Min(b.Y, c.Y)) - pad || pt.Y > MathF.Max(a.Y, MathF.Max(b.Y, c.Y)) + pad) continue;
            if (pt.Z < MathF.Min(a.Z, MathF.Min(b.Z, c.Z)) - pad || pt.Z > MathF.Max(a.Z, MathF.Max(b.Z, c.Z)) + pad) continue;
            pt += n * (gap - dist);
        }
    }

    /// Mode 4: Conformable Rolled Tarp / Bedroll synthesized in Vehicle Space with slope-conformed spine,
    /// tucked spiral end-caps, and 0..5 proud tie-down straps over cinched waist grooves.
    public static BuiltClothMesh BuildRolledTarp(
        Vector3 boundsMin,
        Vector3 boundsMax,
        Matrix4x4 shapeToWorld,
        Matrix4x4 intoShape,
        IReadOnlyList<(Vector3 A, Vector3 B, Vector3 C)>? solidWorld,
        IReadOnlyList<Cloth.Capsule>? capsulesWorld,
        float floorWorld,
        ClothBuildOptions opt)
    {
        int thickness = Math.Clamp(opt.ThicknessMm, 1, 10);
        var size = boundsMax - boundsMin;
        var center = (boundsMin + boundsMax) * 0.5f;

        // Auto-detect long horizontal axis (X vs Z) in Vehicle Space, optionally flipped by RotateRoll90.
        var worldXSpan = Vector3.TransformNormal(new Vector3(size.X, 0f, 0f), shapeToWorld).Length();
        var worldYSpan = Vector3.TransformNormal(new Vector3(0f, size.Y, 0f), shapeToWorld).Length();
        var worldZSpan = Vector3.TransformNormal(new Vector3(0f, 0f, size.Z), shapeToWorld).Length();
        bool axisIsX = worldXSpan >= worldZSpan;
        if (opt.RotateRoll90) axisIsX = !axisIsX;

        float localAxisSpan = MathF.Max(axisIsX ? size.X : size.Z, 0.04f);
        float rollLength = MathF.Max(axisIsX ? worldXSpan : worldZSpan, 0.12f);
        float crossSpan = MathF.Max(axisIsX ? worldZSpan : worldXSpan, 0.08f);
        float baseRadius = MathF.Max(0.035f, MathF.Min(crossSpan, MathF.Max(worldYSpan, crossSpan * 0.7f)) * 0.45f);

        const int slices = 24;
        const int segs = 16;
        int strapCount = Math.Clamp(opt.StrapCount, 0, 5);
        float[] strapPositions = strapCount switch
        {
            1 => new[] { 0.50f },
            2 => new[] { 0.25f, 0.75f },
            3 => new[] { 0.20f, 0.50f, 0.80f },
            4 => new[] { 0.16f, 0.39f, 0.61f, 0.84f },
            5 => new[] { 0.14f, 0.32f, 0.50f, 0.68f, 0.86f },
            _ => Array.Empty<float>(),
        };

        // 1. Sample 1D spine along the roll axis in Vehicle Space and conform/sag onto solid triangles & capsules below.
        var spineWorld = new Vector3[slices];
        for (int s = 0; s < slices; s++)
        {
            float t = s / (slices - 1f);
            float offset = -localAxisSpan * 0.5f + localAxisSpan * t;
            var localPt = axisIsX
                ? new Vector3(center.X + offset, center.Y, center.Z)
                : new Vector3(center.X, center.Y, center.Z + offset);
            spineWorld[s] = Vector3.Transform(localPt, shapeToWorld);
        }

        var hitNormals = new Vector3[slices];
        Array.Fill(hitNormals, Vector3.UnitY);
        if ((solidWorld != null && solidWorld.Count > 0) || (capsulesWorld != null && capsulesWorld.Count > 0))
            ConformSpineToSurface(spineWorld, hitNormals, solidWorld, capsulesWorld, floorWorld, baseRadius);

        float CinchAt(float t)
        {
            float cinch = 1f;
            for (int k = 0; k < strapPositions.Length; k++)
            {
                float dist = MathF.Abs(t - strapPositions[k]);
                if (dist < 0.08f)
                {
                    float u = dist / 0.08f;
                    float groove = 0.5f * (1f + MathF.Cos(u * MathF.PI));
                    cinch = MathF.Min(cinch, 1f - 0.15f * groove);
                }
            }
            return cinch;
        }

        float EndTuckAt(float t)
        {
            const float endStep = 1f / (slices - 1f);
            if (t < endStep) return 0.90f + 0.10f * (t / endStep);
            if (t > 1f - endStep) return 0.90f + 0.10f * ((1f - t) / endStep);
            return 1f;
        }

        float RollSurfaceRadius(float t, float frac) => baseRadius * CinchAt(t) * EndTuckAt(t) * (1f + 0.06f * frac);

        // 2. Build multi-wrap spiral roll cross-section in Vehicle Space oriented toward smoothed hitNormal.
        var vertsWorld = new List<Vector3>(slices * segs + 2 + strapCount * 2 * segs);
        var faces = new List<int[]>(slices * segs + 2 * segs + strapCount * segs);

        var ringFrames = new (Vector3 Right, Vector3 Up, Vector3 Tangent)[slices];
        for (int s = 0; s < slices; s++)
        {
            var tang = s == 0 ? spineWorld[1] - spineWorld[0]
                : s == slices - 1 ? spineWorld[slices - 1] - spineWorld[slices - 2]
                : spineWorld[s + 1] - spineWorld[s - 1];
            float tLen = tang.Length();
            tang = tLen > 1e-6f ? tang / tLen : Vector3.UnitX;

            var upRef = hitNormals[s];
            if (MathF.Abs(Vector3.Dot(tang, upRef)) > 0.92f)
                upRef = MathF.Abs(Vector3.Dot(tang, Vector3.UnitY)) > 0.92f ? Vector3.UnitZ : Vector3.UnitY;
            var right = Vector3.Normalize(Vector3.Cross(upRef, tang));
            var up = Vector3.Normalize(Vector3.Cross(tang, right));
            ringFrames[s] = (right, up, tang);

            float t = s / (slices - 1f);
            for (int k = 0; k < segs; k++)
            {
                float frac = k / (float)segs;
                float theta = frac * MathF.PI * 2f;
                float r = RollSurfaceRadius(t, frac);
                float sinT = MathF.Sin(theta), cosT = MathF.Cos(theta);
                float yScale = sinT < 0f ? 0.88f : 1.0f;
                var pt = spineWorld[s] + right * (cosT * r) + up * (sinT * r * yScale);
                PushRollVertexClear(ref pt, hitNormals[s], solidWorld, capsulesWorld, floorWorld);
                vertsWorld.Add(pt);
            }
        }

        // Roll body quads
        for (int s = 0; s + 1 < slices; s++)
            for (int k = 0; k < segs; k++)
            {
                int nk = (k + 1) % segs;
                int a = s * segs + k;
                int b = s * segs + nk;
                int c = (s + 1) * segs + nk;
                int d = (s + 1) * segs + k;
                faces.Add(new[] { a, b, c, d });
            }

        // 3. Tucked spiral end-caps (closed watertight fans — no hollow pipe ends!).
        int capStartCenter = vertsWorld.Count;
        vertsWorld.Add(spineWorld[0] + ringFrames[0].Tangent * (baseRadius * 0.18f));
        for (int k = 0; k < segs; k++)
        {
            int nk = (k + 1) % segs;
            faces.Add(new[] { capStartCenter, nk, k });
        }

        int lastRing = (slices - 1) * segs;
        int capEndCenter = vertsWorld.Count;
        vertsWorld.Add(spineWorld[slices - 1] - ringFrames[slices - 1].Tangent * (baseRadius * 0.18f));
        for (int k = 0; k < segs; k++)
        {
            int nk = (k + 1) % segs;
            faces.Add(new[] { capEndCenter, lastRing + k, lastRing + nk });
        }

        // 4. Tie-down strap rings sitting strictly proud (+3.5 mm) of the exact local polygonal roll surface at both tA and tB.
        const float StrapProudMeters = 0.0035f;
        float strapHalfW = MathF.Max(0.012f, rollLength * 0.022f);
        float halfDt = MathF.Min(0.04f, strapHalfW / MathF.Max(rollLength, 0.12f));

        Vector3 SampleStrapVertex(float t, int k)
        {
            float f = Math.Clamp(t, 0f, 1f) * (slices - 1);
            int i0 = Math.Clamp((int)MathF.Floor(f), 0, slices - 1);
            int i1 = Math.Min(slices - 1, i0 + 1);
            float u = f - i0;
            var centerAtT = Vector3.Lerp(spineWorld[i0], spineWorld[i1], u);
            var bodyPt = Vector3.Lerp(vertsWorld[i0 * segs + k], vertsWorld[i1 * segs + k], u);
            var radial = bodyPt - centerAtT;
            float rLen = radial.Length();
            var outwardDir = rLen > 1e-6f ? radial / rLen : hitNormals[i0];
            var pt = bodyPt + outwardDir * StrapProudMeters;
            var hn = Vector3.Normalize(Vector3.Lerp(hitNormals[i0], hitNormals[i1], u));
            PushRollVertexClear(ref pt, hn, solidWorld, capsulesWorld, floorWorld);
            return pt;
        }

        for (int st = 0; st < strapPositions.Length; st++)
        {
            float tA = Math.Clamp(strapPositions[st] - halfDt, 0.01f, 0.99f);
            float tB = Math.Clamp(strapPositions[st] + halfDt, 0.01f, 0.99f);

            int ringA = vertsWorld.Count;
            for (int k = 0; k < segs; k++)
                vertsWorld.Add(SampleStrapVertex(tA, k));
            int ringB = vertsWorld.Count;
            for (int k = 0; k < segs; k++)
                vertsWorld.Add(SampleStrapVertex(tB, k));
            for (int k = 0; k < segs; k++)
            {
                int nk = (k + 1) % segs;
                faces.Add(new[] { ringA + k, ringA + nk, ringB + nk, ringB + k });
            }
        }

        var worldMesh = new BuiltClothMesh(vertsWorld, faces, thickness,
            $"Rolled tarp ({strapCount} cinched strap{(strapCount == 1 ? "" : "s")}, {thickness} mm)", 0);
        return TransformMeshToLocal(worldMesh, intoShape);
    }

    static void PushRollVertexClear(
        ref Vector3 pt,
        Vector3 surfaceNormal,
        IReadOnlyList<(Vector3 A, Vector3 B, Vector3 C)>? solid,
        IReadOnlyList<Cloth.Capsule>? capsules,
        float floor)
    {
        if (capsules != null)
        {
            for (int c = 0; c < capsules.Count; c++)
                if (Cloth.PushOutOfCapsule(pt, capsules[c], 0.004f, out var pushed))
                    pt = pushed;
        }
        if (solid != null)
        {
            for (int t = 0; t < solid.Count; t++)
            {
                var (a, b, c) = solid[t];
                if (!RayDownHitTriangle(pt.X, pt.Z, pt.Y + 0.35f, a, b, c, out float hitY, out var tn)) continue;
                float lift = 0.003f / MathF.Max(0.38f, tn.Y);
                if (pt.Y < hitY + lift)
                    pt.Y = hitY + lift;
            }
        }
        if (pt.Y < floor + 0.003f)
            pt.Y = floor + 0.003f;
    }

    static void ConformSpineToSurface(
        Vector3[] spine,
        Vector3[] hitNormals,
        IReadOnlyList<(Vector3 A, Vector3 B, Vector3 C)>? solid,
        IReadOnlyList<Cloth.Capsule>? capsules,
        float floor,
        float radius)
    {
        float targetY = floor + radius * 1.08f + 0.004f;
        float[] restY = new float[spine.Length];
        for (int i = 0; i < spine.Length; i++)
        {
            var pt = spine[i];
            float bestY = targetY;
            var bestN = Vector3.UnitY;

            if (solid != null)
            {
                for (int t = 0; t < solid.Count; t++)
                {
                    var (a, b, c) = solid[t];
                    if (RayDownHitTriangle(pt.X, pt.Z, pt.Y + radius * 2.5f, a, b, c, out float hitY, out var tn))
                    {
                        float lifted = hitY + (radius * 1.08f + 0.005f) / MathF.Max(0.38f, tn.Y);
                        if (lifted > bestY)
                        {
                            bestY = lifted;
                            bestN = tn;
                        }
                    }
                }
            }

            if (capsules != null)
            {
                for (int c = 0; c < capsules.Count; c++)
                {
                    if (Cloth.PushOutOfCapsule(new Vector3(pt.X, bestY, pt.Z), capsules[c], radius * 1.06f, out var pushed))
                        bestY = MathF.Max(bestY, pushed.Y);
                }
            }

            restY[i] = bestY;
            hitNormals[i] = bestN;
        }

        // Smooth hit normals across adjacent slices so ring orientation transitions cleanly over armour creases.
        var smoothN = new Vector3[spine.Length];
        for (int pass = 0; pass < 3; pass++)
        {
            smoothN[0] = hitNormals[0];
            smoothN[spine.Length - 1] = hitNormals[spine.Length - 1];
            for (int i = 1; i + 1 < spine.Length; i++)
            {
                var avgN = hitNormals[i] * 0.5f + hitNormals[i - 1] * 0.25f + hitNormals[i + 1] * 0.25f;
                smoothN[i] = avgN.LengthSquared() > 1e-8f ? Vector3.Normalize(avgN) : Vector3.UnitY;
            }
            Array.Copy(smoothN, hitNormals, spine.Length);
        }

        // Apply gentle 1D tension relaxation so the bedroll drapes smoothly across curved armour without sinking.
        for (int i = 0; i < spine.Length; i++) spine[i].Y = restY[i];
        for (int iter = 0; iter < 6; iter++)
        {
            for (int i = 1; i + 1 < spine.Length; i++)
            {
                float avg = (spine[i - 1].Y + spine[i + 1].Y) * 0.5f;
                spine[i].Y = MathF.Max(restY[i], spine[i].Y * 0.65f + avg * 0.35f);
            }
        }
    }

    static bool RayDownHitTriangle(float x, float z, float maxY, Vector3 a, Vector3 b, Vector3 c, out float hitY, out Vector3 normal)
    {
        hitY = float.MinValue;
        normal = Vector3.UnitY;
        float minX = MathF.Min(a.X, MathF.Min(b.X, c.X));
        float maxX = MathF.Max(a.X, MathF.Max(b.X, c.X));
        if (x < minX - 1e-4f || x > maxX + 1e-4f) return false;
        float minZ = MathF.Min(a.Z, MathF.Min(b.Z, c.Z));
        float maxZ = MathF.Max(a.Z, MathF.Max(b.Z, c.Z));
        if (z < minZ - 1e-4f || z > maxZ + 1e-4f) return false;

        float denom = (b.Z - c.Z) * (a.X - c.X) + (c.X - b.X) * (a.Z - c.Z);
        if (MathF.Abs(denom) < 1e-10f) return false;
        float w1 = ((b.Z - c.Z) * (x - c.X) + (c.X - b.X) * (z - c.Z)) / denom;
        float w2 = ((c.Z - a.Z) * (x - c.X) + (a.X - c.X) * (z - c.Z)) / denom;
        float w3 = 1f - w1 - w2;
        if (w1 < -1e-4f || w2 < -1e-4f || w3 < -1e-4f) return false;

        float y = w1 * a.Y + w2 * b.Y + w3 * c.Y;
        if (y > maxY) return false;
        hitY = y;
        var n = Vector3.Cross(b - a, c - a);
        float nl = n.Length();
        if (nl > 1e-8f)
        {
            n /= nl;
            if (n.Y < 0f) n = -n;
            normal = n;
        }
        return true;
    }

    static void AppendHemLip(List<Vector3> verts, List<int[]> faces, float hemDepthMeters, float floorWorld = float.NegativeInfinity)
    {
        // Directed half-edges: a boundary edge has no opposite half-edge.
        var directed = new HashSet<(int, int)>();
        var edgeFaceNormal = new Dictionary<(int, int), Vector3>();
        foreach (var f in faces)
        {
            var fn = Vector3.Cross(verts[f[1]] - verts[f[0]], verts[f[2]] - verts[f[0]]);
            float l = fn.Length();
            if (l > 1e-9f) fn /= l; else fn = Vector3.UnitY;
            for (int k = 0; k < f.Length; k++)
            {
                var e = (f[k], f[(k + 1) % f.Length]);
                directed.Add(e);
                edgeFaceNormal[e] = fn;
            }
        }

        var boundary = new List<(int A, int B, Vector3 Normal)>();
        foreach (var (a, b) in directed)
            if (!directed.Contains((b, a)))
                boundary.Add((a, b, edgeFaceNormal[(a, b)]));

        if (boundary.Count == 0) return;

        // Fold boundary edges downward & slightly inward so hems curl naturally without poking into vertical hull walls.
        var hemVert = new Dictionary<int, int>();
        var vertNormal = new Dictionary<int, Vector3>();
        foreach (var (a, b, n) in boundary)
        {
            vertNormal[a] = vertNormal.GetValueOrDefault(a) + n;
            vertNormal[b] = vertNormal.GetValueOrDefault(b) + n;
        }
        foreach (var (v, nSum) in vertNormal)
        {
            var n = nSum.LengthSquared() > 1e-9f ? Vector3.Normalize(nSum) : Vector3.UnitY;
            var dir = -n * 0.45f - Vector3.UnitY * 0.65f;
            dir = dir.LengthSquared() > 1e-9f ? Vector3.Normalize(dir) : -Vector3.UnitY;
            var hp = verts[v] + dir * hemDepthMeters;
            if (float.IsFinite(floorWorld) && hp.Y < floorWorld + 0.005f)
                hp.Y = floorWorld + 0.005f;
            hemVert[v] = verts.Count;
            verts.Add(hp);
        }

        int currentCorners = faces.Sum(f => f.Length);
        foreach (var (a, b, _) in boundary)
        {
            if (currentCorners + 4 > MaxCorners) break;
            faces.Add(new[] { b, a, hemVert[a], hemVert[b] });
            currentCorners += 4;
        }
    }

    static bool[] ComputeActiveCells(int cols, int rows, bool[]? activeMask)
    {
        int cc = Math.Max(0, cols - 1), cr = Math.Max(0, rows - 1);
        var cells = new bool[cc * cr];
        bool IsOn(int k) => activeMask == null || (uint)k >= (uint)activeMask.Length || activeMask[k];
        for (int j = 0; j < cr; j++)
            for (int i = 0; i < cc; i++)
            {
                int a = j * cols + i;
                cells[j * cc + i] = IsOn(a) && IsOn(a + 1) && IsOn(a + cols) && IsOn(a + cols + 1);
            }
        return cells;
    }

    static int CountActiveCells(int cols, int rows, bool[]? activeMask)
    {
        var cells = ComputeActiveCells(cols, rows, activeMask);
        int count = 0;
        for (int i = 0; i < cells.Length; i++) if (cells[i]) count++;
        return count;
    }

    static void ApplyRaggedBorder(bool[] cellActive, int cc, int cr, float raggedEdge, int seed)
    {
        if (raggedEdge <= 0.01f || cc < 3 || cr < 3) return;
        // Identify boundary cells (active cell with at least one inactive/edge neighbor) and trim organically.
        var toTrim = new List<int>();
        for (int j = 0; j < cr; j++)
            for (int i = 0; i < cc; i++)
            {
                int idx = j * cc + i;
                if (!cellActive[idx]) continue;
                bool border = i == 0 || j == 0 || i == cc - 1 || j == cr - 1
                    || !cellActive[idx - 1] || !cellActive[idx + 1]
                    || !cellActive[idx - cc] || !cellActive[idx + cc];
                if (!border) continue;
                float h = Hash01(seed, idx, 7);
                if (h < raggedEdge * 0.55f)
                    toTrim.Add(idx);
            }
        // Keep at least 1 active cell so the net never vanishes.
        int activeTotal = cellActive.Count(c => c);
        foreach (int idx in toTrim)
        {
            if (activeTotal <= 1) break;
            cellActive[idx] = false;
            activeTotal--;
        }
    }

    /// Validates all faces (3–4 corners, non-ZeroNormal, finite vertices, <= 65,535 corners) and compacts vertices.
    static BuiltClothMesh FinalizeMesh(List<Vector3> rawVerts, List<int[]> rawFaces, int thicknessMm, string summary)
    {
        var validFaces = new List<int[]>(rawFaces.Count);
        int corners = 0;

        foreach (var f in rawFaces)
        {
            if (f == null || f.Length < 3 || f.Length > 4) continue;
            if (corners + f.Length > MaxCorners) break;
            bool ok = true;
            for (int k = 0; k < f.Length; k++)
            {
                int vi = f[k];
                if ((uint)vi >= (uint)rawVerts.Count || !IsFinite(rawVerts[vi])) { ok = false; break; }
            }
            if (!ok) continue;

            // Check native ZeroNormal on the first triangle (and second triangle for quads).
            if (MeshPlans.ZeroNormal(rawVerts[f[0]], rawVerts[f[1]], rawVerts[f[2]])) continue;
            if (f.Length == 4 && MeshPlans.ZeroNormal(rawVerts[f[0]], rawVerts[f[2]], rawVerts[f[3]]))
            {
                // Fallback to the valid half-triangle if the quad's second corner is slivered.
                validFaces.Add(new[] { f[0], f[1], f[2] });
                corners += 3;
                continue;
            }
            validFaces.Add(f);
            corners += f.Length;
        }

        // Compact unused vertices.
        var remap = new int[rawVerts.Count];
        Array.Fill(remap, -1);
        var outVerts = new List<Vector3>(rawVerts.Count);
        var outFaces = new List<int[]>(validFaces.Count);
        foreach (var f in validFaces)
        {
            var nf = new int[f.Length];
            for (int k = 0; k < f.Length; k++)
            {
                int old = f[k];
                int mapped = remap[old];
                if (mapped < 0)
                {
                    mapped = outVerts.Count;
                    remap[old] = mapped;
                    outVerts.Add(rawVerts[old]);
                }
                nf[k] = mapped;
            }
            outFaces.Add(nf);
        }

        return new BuiltClothMesh(outVerts, outFaces, thicknessMm, summary, corners);
    }

    static bool PointInTri2D(Vector2 p, Vector2 a, Vector2 b, Vector2 c, float eps)
    {
        float d1 = Cross2D(p - b, a - b);
        float d2 = Cross2D(p - c, b - c);
        float d3 = Cross2D(p - a, c - a);
        bool hasNeg = (d1 < -eps) || (d2 < -eps) || (d3 < -eps);
        bool hasPos = (d1 > eps) || (d2 > eps) || (d3 > eps);
        return !(hasNeg && hasPos);
    }

    static float Cross2D(Vector2 u, Vector2 v) => u.X * v.Y - u.Y * v.X;

    static float Hash01(int seed, int a, int b)
    {
        unchecked
        {
            uint h = (uint)(seed * 374761393 ^ a * 668265263 ^ b * 2246822519u);
            h = (h ^ (h >> 13)) * 1274126177u;
            h ^= h >> 16;
            return (h & 0xFFFF) / 65535f;
        }
    }

    static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
