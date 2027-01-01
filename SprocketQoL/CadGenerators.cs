using System.Numerics;

namespace SprocketQoL;

/// Pure `System.Numerics` CAD geometry generators for Sprocket QoL 2.0 (zero Unity dependencies — offline unit-testable!):
/// - #4 Spin / Lathe / Revolve (`SpinLathe` / `SpinLatheMesh`)
/// - #5 Edge-Path to Tube / Pipe (`TubeAlongEdges`) with parallel-transport rotation-minimizing frames & corner fillets
/// - #6 Shell / Offset Spaced Armour & Shrink-Fatten (`ShellOffset`) with 1/cos(theta) miter-clamped normals
/// - #13 3D RHA Weld Bead Generator (`WeldBeadAlongEdges`) with dihedral bisector seating & stacked-dime ripple
/// Every generated face strictly has 3 or 4 vertices and passes `MeshPlans.ZeroNormal` validation.
public static class CadGenerators
{
    public enum LatheAxis
    {
        PartY = 0,
        PartX = 1,
        PartZ = 2,
        CenterlineX0 = 3,
        ActiveEdge = 4,
    }

    public enum WeldBeadStyle
    {
        StackedDime = 0,
        SmoothConvex = 1,
        ConcaveGroove = 2,
    }

    public sealed record GeneratedMesh(
        List<Vector3> Vertices,
        List<int[]> Faces,
        string Summary,
        string? Error = null)
    {
        public static GeneratedMesh Fail(string error) => new(new(), new(), "", error);
    }

    public sealed record ShellResult(
        Dictionary<int, Vector3> InPlaceMoves,
        GeneratedMesh ExtractedMesh,
        string Summary,
        string? Error = null)
    {
        public static ShellResult Fail(string error) => new(new(), GeneratedMesh.Fail(error), "", error);
    }

    // ---------- Shared Chain Tracing & Rebuild Helpers ----------

    /// Converts a standalone `GeneratedMesh` into an additive `MeshPlans.Rebuild` (for In-Mesh insertion).
    /// `sourceFace` supplies default armour/settings; `anchorVertex` supplies thickness blend weights.
    public static MeshPlans.Rebuild ToRebuild(
        IReadOnlyList<Vector3> existingPos,
        IReadOnlyList<int[]> existingFaces,
        GeneratedMesh generated,
        int sourceFace = 0,
        int anchorVertex = 0)
    {
        if (!string.IsNullOrEmpty(generated.Error))
            return MeshPlans.Rebuild.Fail(generated.Error);
        if (generated.Vertices.Count == 0 || generated.Faces.Count == 0)
            return MeshPlans.Rebuild.Fail("No geometry was generated.");
        if (existingPos.Count == 0 || existingFaces.Count == 0)
            return MeshPlans.Rebuild.Fail("Target mesh has no existing vertices or faces.");

        int src = Math.Clamp(sourceFace, 0, existingFaces.Count - 1);
        int anchor = Math.Clamp(anchorVertex, 0, existingPos.Count - 1);
        int baseIdx = existingPos.Count;

        var newPts = new List<MeshPlans.NewPoint>(generated.Vertices.Count);
        for (int i = 0; i < generated.Vertices.Count; i++)
            newPts.Add(new MeshPlans.NewPoint(generated.Vertices[i], new[] { (anchor, 1f) }));

        var newFaces = new List<MeshPlans.NewFace>(generated.Faces.Count);
        foreach (var f in generated.Faces)
        {
            if (f.Length is not (3 or 4)) continue;
            var corners = new int[f.Length];
            for (int k = 0; k < f.Length; k++) corners[k] = baseIdx + f[k];
            newFaces.Add(new MeshPlans.NewFace(corners, src) { Strip = true, ReferenceArea = 1e-5f });
        }

        if (newFaces.Count == 0)
            return MeshPlans.Rebuild.Fail("Generated faces were degenerate.");
        return new MeshPlans.Rebuild(new List<int>(), newFaces, newPts, null);
    }

    /// Traces unordered edges into maximal connected chains / closed loops.
    public static List<(List<int> Vertices, bool Closed)> TraceEdgeChains(IReadOnlyList<(int A, int B)> edges)
    {
        var result = new List<(List<int> Vertices, bool Closed)>();
        if (edges == null || edges.Count == 0) return result;

        var adj = new Dictionary<int, List<(int To, int EdgeIdx)>>();
        var uniqueEdges = new List<(int A, int B)>();
        var seenEdge = new HashSet<(int, int)>();
        foreach (var (a, b) in edges)
        {
            if (a == b) continue;
            var key = a < b ? (a, b) : (b, a);
            if (!seenEdge.Add(key)) continue;
            int idx = uniqueEdges.Count;
            uniqueEdges.Add((a, b));
            if (!adj.TryGetValue(a, out var la)) adj[a] = la = new();
            if (!adj.TryGetValue(b, out var lb)) adj[b] = lb = new();
            la.Add((b, idx));
            lb.Add((a, idx));
        }

        var used = new bool[uniqueEdges.Count];

        // 1. Start open chains from odd-degree / degree-1 endpoints first
        foreach (var kv in adj.OrderBy(k => k.Value.Count).ThenBy(k => k.Key))
        {
            if (kv.Value.Count == 2) continue;
            foreach (var (next, eIdx) in kv.Value)
            {
                if (used[eIdx]) continue;
                var chain = WalkChain(kv.Key, next, eIdx, adj, used, out bool closed);
                if (chain.Count >= 2) result.Add((chain, closed));
            }
        }

        // 2. Remaining unused edges form closed loops
        for (int i = 0; i < uniqueEdges.Count; i++)
        {
            if (used[i]) continue;
            var (a, b) = uniqueEdges[i];
            var chain = WalkChain(a, b, i, adj, used, out bool closed);
            if (chain.Count >= 2) result.Add((chain, closed));
        }

        return result;
    }

    static List<int> WalkChain(
        int start,
        int firstNext,
        int firstEdge,
        Dictionary<int, List<(int To, int EdgeIdx)>> adj,
        bool[] used,
        out bool closed)
    {
        var chain = new List<int> { start, firstNext };
        used[firstEdge] = true;
        int cur = firstNext;
        closed = false;

        while (true)
        {
            if (cur == start)
            {
                closed = true;
                chain.RemoveAt(chain.Count - 1);
                break;
            }
            if (!adj.TryGetValue(cur, out var nbrs)) break;
            int nextV = -1, nextE = -1;
            foreach (var (to, eIdx) in nbrs)
            {
                if (used[eIdx]) continue;
                nextV = to;
                nextE = eIdx;
                break;
            }
            if (nextE < 0) break;
            used[nextE] = true;
            chain.Add(nextV);
            cur = nextV;
        }
        return chain;
    }

    static bool ValidFace(IReadOnlyList<Vector3> verts, int[] face)
    {
        if (face.Length is not (3 or 4)) return false;
        for (int i = 0; i < face.Length; i++)
        {
            if (face[i] < 0 || face[i] >= verts.Count) return false;
            for (int j = i + 1; j < face.Length; j++)
                if (face[i] == face[j]) return false;
        }
        var a = verts[face[0]];
        var b = verts[face[1]];
        var c = verts[face[2]];
        if (MeshPlans.ZeroNormal(a, b, c)) return false;
        if (face.Length == 4)
        {
            var d = verts[face[3]];
            if (MeshPlans.ZeroNormal(a, c, d)) return false;
        }
        return true;
    }

    static void AddSafeQuad(List<Vector3> verts, List<int[]> faces, int a, int b, int c, int d)
    {
        var q = new[] { a, b, c, d };
        if (ValidFace(verts, q)) { faces.Add(q); return; }
        var t1 = new[] { a, b, c };
        var t2 = new[] { a, c, d };
        if (ValidFace(verts, t1)) faces.Add(t1);
        if (ValidFace(verts, t2)) faces.Add(t2);
    }

    static void AddSafeTri(List<Vector3> verts, List<int[]> faces, int a, int b, int c)
    {
        var t = new[] { a, b, c };
        if (ValidFace(verts, t)) faces.Add(t);
    }

    static Vector3 FaceNormal(IReadOnlyList<Vector3> pos, int[] face)
    {
        if (face.Length < 3) return Vector3.UnitY;
        Vector3 n = Vector3.Zero;
        for (int i = 0; i < face.Length; i++)
        {
            var a = pos[face[i]];
            var b = pos[face[(i + 1) % face.Length]];
            n += Vector3.Cross(a, b);
        }
        float len = n.Length();
        if (len > 1e-8f) return n / len;
        var fallback = Vector3.Cross(pos[face[1]] - pos[face[0]], pos[face[2]] - pos[face[0]]);
        float fl = fallback.Length();
        return fl > 1e-8f ? fallback / fl : Vector3.UnitY;
    }

    static Vector3 PerpUnit(Vector3 dir)
    {
        var refAxis = MathF.Abs(dir.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        var u = Vector3.Cross(dir, refAxis);
        float l = u.Length();
        return l > 1e-7f ? u / l : Vector3.UnitX;
    }

    // ---------- #4 Spin / Lathe / Revolve ----------

    /// Standalone `GeneratedMesh` builder for Spin / Lathe (revolves ordered profile chain(s) around the chosen axis).
    public static GeneratedMesh SpinLatheMesh(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<(int A, int B)> selectedEdges,
        IReadOnlyCollection<int>? selectedPoints,
        LatheAxis axisMode,
        float angleDegrees = 360f,
        int steps = 16,
        float radiusOffsetMeters = 0f,
        bool autoWeld360 = true,
        Vector3? customOrigin = null,
        Vector3? customAxisDir = null)
    {
        if (pos == null || pos.Count == 0)
            return GeneratedMesh.Fail("Mesh has no vertices.");
        if (!float.IsFinite(angleDegrees) || !float.IsFinite(radiusOffsetMeters))
            return GeneratedMesh.Fail("Spin parameters must be finite.");

        float angle = Math.Clamp(angleDegrees, 15f, 360f);
        int segs = Math.Clamp(steps, 3, 64);
        bool full360 = autoWeld360 && MathF.Abs(angle - 360f) < 0.5f;

        // Build profile chains from selected edges (or fallback to ordered selected points)
        var chains = selectedEdges != null && selectedEdges.Count > 0
            ? TraceEdgeChains(selectedEdges)
            : new List<(List<int> Vertices, bool Closed)>();

        if (chains.Count == 0 && selectedPoints != null && selectedPoints.Count >= 2)
        {
            var pts = selectedPoints.Where(i => i >= 0 && i < pos.Count).Distinct().ToList();
            if (pts.Count >= 2) chains.Add((pts, false));
        }

        if (chains.Count == 0)
            return GeneratedMesh.Fail("Select at least 1 profile edge (or 2+ points) to Spin / Lathe.");

        // Resolve axis origin and unit direction
        Vector3 origin = customOrigin ?? Vector3.Zero;
        Vector3 axisDir = Vector3.UnitY;

        if (axisMode == LatheAxis.ActiveEdge && selectedEdges is { Count: > 0 })
        {
            var (ea, eb) = selectedEdges[selectedEdges.Count - 1];
            if (ea >= 0 && ea < pos.Count && eb >= 0 && eb < pos.Count)
            {
                var d = pos[eb] - pos[ea];
                if (d.LengthSquared() > 1e-10f)
                {
                    origin = pos[ea];
                    axisDir = Vector3.Normalize(d);
                }
            }
        }
        else if (customAxisDir is { } cd && cd.LengthSquared() > 1e-10f)
        {
            axisDir = Vector3.Normalize(cd);
        }
        else
        {
            axisDir = axisMode switch
            {
                LatheAxis.PartX => Vector3.UnitX,
                LatheAxis.PartZ => Vector3.UnitZ,
                LatheAxis.CenterlineX0 => Vector3.UnitY,
                _ => Vector3.UnitY,
            };
            if (axisMode == LatheAxis.CenterlineX0)
                origin = new Vector3(0f, origin.Y, origin.Z);
        }

        var outVerts = new List<Vector3>();
        var outFaces = new List<int[]>();
        int ringCount = full360 ? segs : segs + 1;
        float radTotal = angle * MathF.PI / 180f;

        foreach (var (chain, chainClosed) in chains)
        {
            if (chain.Count < 2) continue;
            // For each profile vertex, determine if it sits on the axis (polar vertex -> single shared vertex)
            var isPole = new bool[chain.Count];
            var basePoints = new Vector3[chain.Count];
            for (int i = 0; i < chain.Count; i++)
            {
                Vector3 p = pos[chain[i]];
                Vector3 rel = p - origin;
                Vector3 axial = axisDir * Vector3.Dot(rel, axisDir);
                Vector3 radial = rel - axial;
                float rLen = radial.Length();
                if (MathF.Abs(radiusOffsetMeters) > 1e-6f)
                {
                    Vector3 rDir = rLen > 1e-6f ? radial / rLen : PerpUnit(axisDir);
                    float nextR = MathF.Max(0f, rLen + radiusOffsetMeters);
                    radial = rDir * nextR;
                    rLen = nextR;
                }
                basePoints[i] = origin + axial + radial;
                isPole[i] = rLen < 1e-4f;
            }

            var grid = new int[ringCount, chain.Count];
            for (int pi = 0; pi < chain.Count; pi++)
            {
                if (isPole[pi])
                {
                    int poleIdx = outVerts.Count;
                    outVerts.Add(basePoints[pi]);
                    for (int s = 0; s < ringCount; s++) grid[s, pi] = poleIdx;
                }
                else
                {
                    Vector3 rel = basePoints[pi] - origin;
                    for (int s = 0; s < ringCount; s++)
                    {
                        float t = full360 ? (float)s / segs : (float)s / segs;
                        float theta = radTotal * t;
                        var rot = Matrix4x4.CreateFromAxisAngle(axisDir, theta);
                        Vector3 wp = origin + Vector3.TransformNormal(rel, rot);
                        grid[s, pi] = outVerts.Count;
                        outVerts.Add(wp);
                    }
                }
            }

            int profileSegs = chainClosed ? chain.Count : chain.Count - 1;
            for (int s = 0; s < segs; s++)
            {
                int sNext = full360 ? (s + 1) % segs : s + 1;
                for (int pi = 0; pi < profileSegs; pi++)
                {
                    int piNext = (pi + 1) % chain.Count;
                    int a = grid[s, pi];
                    int b = grid[s, piNext];
                    int c = grid[sNext, piNext];
                    int d = grid[sNext, pi];

                    if (a == d && b == c) continue;
                    if (a == d) AddSafeTri(outVerts, outFaces, a, b, c);
                    else if (b == c) AddSafeTri(outVerts, outFaces, a, b, d);
                    else AddSafeQuad(outVerts, outFaces, a, b, c, d);
                }
            }
        }

        if (outFaces.Count == 0)
            return GeneratedMesh.Fail("Spin / Lathe produced no non-degenerate faces (move profile off the axis or increase radius offset).");

        return new GeneratedMesh(outVerts, outFaces, $"Spun {segs} steps ({angle:0.#}°, {outFaces.Count} faces)");
    }

    /// Returns a `MeshPlans.Rebuild` for Spin / Lathe inside the active mesh.
    public static MeshPlans.Rebuild SpinLathe(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        IReadOnlyList<(int A, int B)> selectedEdges,
        IReadOnlyCollection<int>? selectedPoints,
        LatheAxis axisMode,
        float angleDegrees = 360f,
        int steps = 16,
        float radiusOffsetMeters = 0f,
        bool autoWeld360 = true,
        Vector3? customOrigin = null,
        Vector3? customAxisDir = null)
    {
        var mesh = SpinLatheMesh(pos, selectedEdges, selectedPoints, axisMode, angleDegrees, steps, radiusOffsetMeters, autoWeld360, customOrigin, customAxisDir);
        int anchor = selectedEdges is { Count: > 0 } ? selectedEdges[0].A
            : selectedPoints is { Count: > 0 } ? selectedPoints.First() : 0;
        return ToRebuild(pos, faces, mesh, sourceFace: 0, anchorVertex: anchor);
    }

    // ---------- #5 Edge-Path to Tube / Pipe ----------

    /// Sweeps an `N`-sided (`4..16`) regular polygon cross-section along selected edge chain(s) using
    /// parallel-transported rotation-minimizing frames (zero twist pinching at 90° bends) and optional corner fillet arcs.
    public static GeneratedMesh TubeAlongEdges(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<(int A, int B)> selectedEdges,
        float diameterMeters = 0.04f,
        int sides = 8,
        float bendFilletMeters = 0f,
        int filletSegs = 0,
        bool capEnds = true,
        float profileRotDeg = 0f)
    {
        if (pos == null || pos.Count == 0)
            return GeneratedMesh.Fail("Mesh has no vertices.");
        if (selectedEdges == null || selectedEdges.Count == 0)
            return GeneratedMesh.Fail("Select at least 1 edge to sweep a Tube / Pipe.");
        if (!float.IsFinite(diameterMeters) || !float.IsFinite(bendFilletMeters) || !float.IsFinite(profileRotDeg))
            return GeneratedMesh.Fail("Tube parameters must be finite.");

        float radius = Math.Clamp(diameterMeters, 0.004f, 0.50f) * 0.5f;
        int nSides = Math.Clamp(sides, 4, 16);
        int fSegs = Math.Clamp(filletSegs, 0, 6);
        float fRad = Math.Clamp(bendFilletMeters, 0f, 0.5f);
        float rotRad = profileRotDeg * MathF.PI / 180f;

        var chains = TraceEdgeChains(selectedEdges);
        if (chains.Count == 0)
            return GeneratedMesh.Fail("Selected edges did not form a valid path.");

        var outVerts = new List<Vector3>();
        var outFaces = new List<int[]>();

        foreach (var (chain, closed) in chains)
        {
            var rawPts = new List<Vector3>(chain.Count);
            foreach (int vi in chain)
                if (vi >= 0 && vi < pos.Count)
                    rawPts.Add(pos[vi]);
            if (rawPts.Count < 2) continue;

            var pts = (fSegs > 0 && fRad > 1e-4f)
                ? SubdivideCornerFillets(rawPts, closed, fRad, fSegs)
                : rawPts;
            if (pts.Count < 2) continue;

            // Compute tangents & parallel-transported rotation-minimizing frames
            int m = pts.Count;
            var tangents = new Vector3[m];
            for (int i = 0; i < m; i++)
            {
                Vector3 prev = closed ? pts[(i - 1 + m) % m] : pts[Math.Max(0, i - 1)];
                Vector3 next = closed ? pts[(i + 1) % m] : pts[Math.Min(m - 1, i + 1)];
                Vector3 dPrev = i > 0 || closed ? pts[i] - prev : Vector3.Zero;
                Vector3 dNext = i < m - 1 || closed ? next - pts[i] : Vector3.Zero;
                Vector3 tPrev = dPrev.LengthSquared() > 1e-10f ? Vector3.Normalize(dPrev) : Vector3.Zero;
                Vector3 tNext = dNext.LengthSquared() > 1e-10f ? Vector3.Normalize(dNext) : Vector3.Zero;
                Vector3 t = tPrev + tNext;
                if (t.LengthSquared() < 1e-8f) t = tNext.LengthSquared() > 1e-8f ? tNext : (tPrev.LengthSquared() > 1e-8f ? tPrev : Vector3.UnitZ);
                tangents[i] = Vector3.Normalize(t);
            }

            var uFrame = new Vector3[m];
            var vFrame = new Vector3[m];
            uFrame[0] = PerpUnit(tangents[0]);
            vFrame[0] = Vector3.Normalize(Vector3.Cross(tangents[0], uFrame[0]));

            for (int i = 1; i < m; i++)
            {
                uFrame[i] = ParallelTransport(uFrame[i - 1], tangents[i - 1], tangents[i]);
                vFrame[i] = Vector3.Normalize(Vector3.Cross(tangents[i], uFrame[i]));
            }

            // Build cross-section rings with miter scaling at sharp bends (clamped <= 2.2x)
            var rings = new int[m][];
            for (int i = 0; i < m; i++)
            {
                float miterScale = 1f;
                if ((i > 0 && i < m - 1) || closed)
                {
                    Vector3 dIn = pts[i] - pts[(i - 1 + m) % m];
                    Vector3 dOut = pts[(i + 1) % m] - pts[i];
                    if (dIn.LengthSquared() > 1e-10f && dOut.LengthSquared() > 1e-10f)
                    {
                        Vector3 tIn = Vector3.Normalize(dIn);
                        float cosHalf = MathF.Max(0.45f, Vector3.Dot(tIn, tangents[i]));
                        miterScale = MathF.Min(2.2f, 1f / cosHalf);
                    }
                }

                rings[i] = new int[nSides];
                for (int k = 0; k < nSides; k++)
                {
                    float a = rotRad + MathF.Tau * k / nSides;
                    Vector3 localDir = uFrame[i] * MathF.Cos(a) + vFrame[i] * MathF.Sin(a);
                    // Only miter-scale the component in the bend plane; keep perpendicular width exact
                    float scale = (miterScale > 1.01f) ? (1f + (miterScale - 1f) * 0.5f) : 1f;
                    rings[i][k] = outVerts.Count;
                    outVerts.Add(pts[i] + localDir * (radius * scale));
                }
            }

            int segCount = closed ? m : m - 1;
            for (int i = 0; i < segCount; i++)
            {
                var r0 = rings[i];
                var r1 = rings[(i + 1) % m];
                for (int k = 0; k < nSides; k++)
                {
                    int kn = (k + 1) % nSides;
                    AddSafeQuad(outVerts, outFaces, r0[k], r0[kn], r1[kn], r1[k]);
                }
            }

            if (capEnds && !closed)
            {
                AddEndCap(outVerts, outFaces, rings[0], pts[0], reverse: true);
                AddEndCap(outVerts, outFaces, rings[m - 1], pts[m - 1], reverse: false);
            }
        }

        if (outFaces.Count == 0)
            return GeneratedMesh.Fail("Tube / Pipe produced no valid faces.");

        return new GeneratedMesh(outVerts, outFaces, $"Tube Ø{diameterMeters * 1000f:0.#} mm, {nSides} sides ({outFaces.Count} faces)");
    }

    static List<Vector3> SubdivideCornerFillets(List<Vector3> pts, bool closed, float filletRadius, int filletSegs)
    {
        int m = pts.Count;
        if (m < 3) return pts;
        var outPts = new List<Vector3>(m * (filletSegs + 1));

        for (int i = 0; i < m; i++)
        {
            if (!closed && (i == 0 || i == m - 1))
            {
                outPts.Add(pts[i]);
                continue;
            }
            Vector3 pPrev = pts[(i - 1 + m) % m];
            Vector3 pCur = pts[i];
            Vector3 pNext = pts[(i + 1) % m];
            Vector3 vIn = pPrev - pCur;
            Vector3 vOut = pNext - pCur;
            float lIn = vIn.Length(), lOut = vOut.Length();
            if (lIn < 1e-4f || lOut < 1e-4f) { outPts.Add(pCur); continue; }

            Vector3 uIn = vIn / lIn, uOut = vOut / lOut;
            float dot = Math.Clamp(Vector3.Dot(uIn, uOut), -1f, 1f);
            if (dot < -0.995f || dot > 0.995f) { outPts.Add(pCur); continue; } // collinear

            float trim = MathF.Min(filletRadius, MathF.Min(lIn, lOut) * 0.42f);
            Vector3 a = pCur + uIn * trim;
            Vector3 b = pCur + uOut * trim;
            for (int s = 0; s <= filletSegs; s++)
            {
                float t = (float)s / filletSegs;
                float u = 1f - t;
                // Smooth quadratic Bezier corner arc tangent to both segments
                Vector3 q = u * u * a + 2f * u * t * pCur + t * t * b;
                if (outPts.Count == 0 || Vector3.DistanceSquared(outPts[outPts.Count - 1], q) > 1e-10f)
                    outPts.Add(q);
            }
        }
        return outPts;
    }

    static Vector3 ParallelTransport(Vector3 uPrev, Vector3 tPrev, Vector3 tCur)
    {
        Vector3 axis = Vector3.Cross(tPrev, tCur);
        float sinA = axis.Length();
        if (sinA > 1e-6f)
        {
            float cosA = Math.Clamp(Vector3.Dot(tPrev, tCur), -1f, 1f);
            float angle = MathF.Atan2(sinA, cosA);
            var rot = Matrix4x4.CreateFromAxisAngle(axis / sinA, angle);
            uPrev = Vector3.TransformNormal(uPrev, rot);
        }
        // Re-orthogonalize against tCur
        uPrev -= tCur * Vector3.Dot(uPrev, tCur);
        float len = uPrev.Length();
        return len > 1e-7f ? uPrev / len : PerpUnit(tCur);
    }

    static void AddEndCap(List<Vector3> verts, List<int[]> faces, int[] ring, Vector3 center, bool reverse)
    {
        if (ring.Length == 4)
        {
            if (reverse) AddSafeQuad(verts, faces, ring[3], ring[2], ring[1], ring[0]);
            else AddSafeQuad(verts, faces, ring[0], ring[1], ring[2], ring[3]);
            return;
        }
        int cIdx = verts.Count;
        verts.Add(center);
        for (int k = 0; k < ring.Length; k++)
        {
            int kn = (k + 1) % ring.Length;
            if (reverse) AddSafeTri(verts, faces, cIdx, ring[kn], ring[k]);
            else AddSafeTri(verts, faces, cIdx, ring[k], ring[kn]);
        }
    }

    // ---------- #6 Shell / Offset Spaced Armour & Shrink-Fatten ----------

    /// Computes miter-clamped (`<= 2.5x`) vertex offset normals for `selectedFaces`.
    /// Returns BOTH `InPlaceMoves` (for Shrink / Fatten) and `ExtractedMesh` (for Spaced Armour Plate / Solidify Rim).
    public static ShellResult ShellOffset(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        ICollection<int> selectedFaces,
        float gapMeters = 0.03f,
        bool solidifyRim = true,
        float rimThicknessMeters = 0.015f)
    {
        if (pos == null || pos.Count == 0 || faces == null || faces.Count == 0)
            return ShellResult.Fail("Mesh has no geometry.");
        if (selectedFaces == null || selectedFaces.Count == 0)
            return ShellResult.Fail("Select at least 1 face for Shell / Offset.");
        if (!float.IsFinite(gapMeters) || !float.IsFinite(rimThicknessMeters))
            return ShellResult.Fail("Shell parameters must be finite.");

        float gap = Math.Clamp(gapMeters, -0.5f, 0.5f);
        float rim = Math.Clamp(rimThicknessMeters, 0.002f, 0.25f);

        var validSel = selectedFaces.Where(fi => fi >= 0 && fi < faces.Count && faces[fi].Length >= 3).Distinct().ToList();
        if (validSel.Count == 0)
            return ShellResult.Fail("No valid faces selected.");

        // Compute per-vertex miter-clamped displacement direction from incident selected faces
        var vertNormals = new Dictionary<int, List<Vector3>>();
        foreach (int fi in validSel)
        {
            var f = faces[fi];
            var fn = FaceNormal(pos, f);
            foreach (int vi in f)
            {
                if (!vertNormals.TryGetValue(vi, out var list)) vertNormals[vi] = list = new();
                list.Add(fn);
            }
        }

        var miterVec = new Dictionary<int, Vector3>(vertNormals.Count);
        var inPlace = new Dictionary<int, Vector3>(vertNormals.Count);
        foreach (var (vi, nList) in vertNormals)
        {
            Vector3 avg = Vector3.Zero;
            foreach (var n in nList) avg += n;
            float len = avg.Length();
            Vector3 dir = len > 1e-6f ? avg / len : nList[0];

            // 1 / cos(theta) miter factor, clamped <= 2.5x so sharp corners never spike
            float minDot = 1f;
            foreach (var n in nList)
                minDot = MathF.Min(minDot, MathF.Max(0.4f, Vector3.Dot(dir, n)));
            float miter = MathF.Min(2.5f, 1f / minDot);

            Vector3 offsetUnit = dir * miter;
            miterVec[vi] = offsetUnit;
            inPlace[vi] = pos[vi] + offsetUnit * gap;
        }

        // Build extracted spaced-armour shell (outer faces + optional back plate + rim walls along boundary edges)
        var outVerts = new List<Vector3>();
        var outFaces = new List<int[]>();
        var outerMap = new Dictionary<int, int>(miterVec.Count);
        var innerMap = new Dictionary<int, int>(miterVec.Count);

        foreach (var (vi, mVec) in miterVec)
        {
            outerMap[vi] = outVerts.Count;
            outVerts.Add(pos[vi] + mVec * gap);
        }

        foreach (int fi in validSel)
        {
            var f = faces[fi];
            if (f.Length is not (3 or 4)) continue;
            var mapped = new int[f.Length];
            for (int k = 0; k < f.Length; k++) mapped[k] = outerMap[f[k]];
            if (ValidFace(outVerts, mapped)) outFaces.Add(mapped);
        }

        if (solidifyRim)
        {
            float backOffset = gap >= 0f ? gap - rim : gap + rim;
            foreach (var (vi, mVec) in miterVec)
            {
                innerMap[vi] = outVerts.Count;
                outVerts.Add(pos[vi] + mVec * backOffset);
            }

            // Reversed back-plate faces
            foreach (int fi in validSel)
            {
                var f = faces[fi];
                if (f.Length is not (3 or 4)) continue;
                var rev = new int[f.Length];
                for (int k = 0; k < f.Length; k++) rev[k] = innerMap[f[f.Length - 1 - k]];
                if (ValidFace(outVerts, rev)) outFaces.Add(rev);
            }

            // Rim walls along boundary edges (directed edges whose reverse is not in selectedFaces)
            var directedEdges = new HashSet<(int, int)>();
            foreach (int fi in validSel)
            {
                var f = faces[fi];
                for (int k = 0; k < f.Length; k++)
                    directedEdges.Add((f[k], f[(k + 1) % f.Length]));
            }
            foreach (var (a, b) in directedEdges)
            {
                if (directedEdges.Contains((b, a))) continue; // interior shared edge
                if (gap >= 0f)
                    AddSafeQuad(outVerts, outFaces, outerMap[a], innerMap[a], innerMap[b], outerMap[b]);
                else
                    AddSafeQuad(outVerts, outFaces, outerMap[a], outerMap[b], innerMap[b], innerMap[a]);
            }
        }

        if (outFaces.Count == 0)
            return ShellResult.Fail("Shell / Offset produced no valid faces.");

        string msg = solidifyRim
            ? $"Spaced plate ({gap * 1000f:+0;-0;0} mm gap, {rim * 1000f:0} mm rim, {outFaces.Count} faces)"
            : $"Offset shell ({gap * 1000f:+0;-0;0} mm gap, {outFaces.Count} faces)";
        return new ShellResult(inPlace, new GeneratedMesh(outVerts, outFaces, msg), msg);
    }

    // ---------- #13 3D RHA Weld Bead Generator ----------

    /// Generates a 3D RHA arc-weld bead along selected edge chain(s):
    /// - Computes each vertex's dihedral bisector normal `normalize(n_A + n_B)` from adjoining faces.
    /// - Tucks left/right toes `-0.3 mm` flush into adjoining plates (zero air gap!).
    /// - Sweeps a `crossSegs` (`2..6`) profile with deterministic sinusoidal stacked-dime ripples for `StackedDime`.
    public static GeneratedMesh WeldBeadAlongEdges(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        IReadOnlyList<(int A, int B)> selectedEdges,
        WeldBeadStyle style = WeldBeadStyle.StackedDime,
        float widthMeters = 0.018f,
        float heightMeters = 0.005f,
        float ripplePitchMeters = 0.010f,
        int crossSegs = 4,
        bool flipSide = false,
        bool mirrorX = false)
    {
        if (pos == null || pos.Count == 0)
            return GeneratedMesh.Fail("Mesh has no vertices.");
        if (selectedEdges == null || selectedEdges.Count == 0)
            return GeneratedMesh.Fail("Select at least 1 edge to generate a 3D Weld Bead.");
        if (!float.IsFinite(widthMeters) || !float.IsFinite(heightMeters) || !float.IsFinite(ripplePitchMeters))
            return GeneratedMesh.Fail("Weld bead parameters must be finite.");

        float halfW = Math.Clamp(widthMeters, 0.004f, 0.080f) * 0.5f;
        float height = Math.Clamp(heightMeters, 0.001f, 0.035f);
        float pitch = Math.Clamp(ripplePitchMeters, 0.004f, 0.040f);
        int cSegs = Math.Clamp(crossSegs, 2, 6);
        const float ToeTuck = -0.0003f; // -0.3 mm flush seating into Plate A & Plate B

        // Map undirected edges to incident face normals for dihedral bisector calculation
        var edgeNormals = new Dictionary<(int, int), List<Vector3>>();
        var vertNormals = new Dictionary<int, Vector3>();
        if (faces != null)
        {
            for (int fi = 0; fi < faces.Count; fi++)
            {
                var f = faces[fi];
                if (f.Length < 3) continue;
                var fn = FaceNormal(pos, f);
                for (int k = 0; k < f.Length; k++)
                {
                    int a = f[k], b = f[(k + 1) % f.Length];
                    var key = a < b ? (a, b) : (b, a);
                    if (!edgeNormals.TryGetValue(key, out var list)) edgeNormals[key] = list = new();
                    list.Add(fn);
                    vertNormals[a] = vertNormals.TryGetValue(a, out var acc) ? acc + fn : fn;
                }
            }
        }

        var chains = TraceEdgeChains(selectedEdges);
        if (chains.Count == 0)
            return GeneratedMesh.Fail("Selected edges did not form a valid weld chain.");

        // Compute mesh centroid for opposing-normal fallback (instead of hardcoded +Y).
        var meshCentroid = Vector3.Zero;
        if (pos.Count > 0)
        {
            for (int i = 0; i < pos.Count; i++) meshCentroid += pos[i];
            meshCentroid /= pos.Count;
        }

        var outVerts = new List<Vector3>();
        var outFaces = new List<int[]>();

        foreach (var (chain, closed) in chains)
        {
            if (chain.Count < 2) continue;

            // Compute dihedral bisector normal at each chain vertex
            var chainPos = new List<Vector3>(chain.Count);
            var chainNorm = new List<Vector3>(chain.Count);
            for (int i = 0; i < chain.Count; i++)
            {
                int vi = chain[i];
                chainPos.Add(pos[vi]);

                Vector3 nSum = Vector3.Zero;
                int prevV = (i > 0) ? chain[i - 1] : (closed ? chain[chain.Count - 1] : -1);
                int nextV = (i + 1 < chain.Count) ? chain[i + 1] : (closed ? chain[0] : -1);
                if (prevV >= 0)
                {
                    var kPrev = vi < prevV ? (vi, prevV) : (prevV, vi);
                    if (edgeNormals.TryGetValue(kPrev, out var nl)) foreach (var n in nl) nSum += n;
                }
                if (nextV >= 0)
                {
                    var kNext = vi < nextV ? (vi, nextV) : (nextV, vi);
                    if (edgeNormals.TryGetValue(kNext, out var nl)) foreach (var n in nl) nSum += n;
                }
                if (nSum.LengthSquared() < 1e-8f && vertNormals.TryGetValue(vi, out var vn))
                    nSum = vn;

                Vector3 nUnit;
                if (nSum.LengthSquared() > 1e-8f)
                    nUnit = Vector3.Normalize(nSum);
                else
                {
                    var away = pos[vi] - meshCentroid;
                    nUnit = away.LengthSquared() > 1e-8f ? Vector3.Normalize(away) : Vector3.UnitY;
                }
                if (flipSide) nUnit = -nUnit;
                chainNorm.Add(nUnit);
            }

            // Resample chain along arc-length so StackedDime has crisp ripples (max 400 samples per chain)
            var samplesP = new List<Vector3>();
            var samplesN = new List<Vector3>();
            var samplesS = new List<float>();

            float totalLen = 0f;
            int segCount = closed ? chainPos.Count : chainPos.Count - 1;
            for (int i = 0; i < segCount; i++)
                totalLen += Vector3.Distance(chainPos[i], chainPos[(i + 1) % chainPos.Count]);

            float stepSize = style == WeldBeadStyle.StackedDime
                ? MathF.Max(pitch * 0.35f, totalLen / 360f)
                : MathF.Max(0.02f, totalLen / 120f);

            float arcAccum = 0f;
            for (int i = 0; i < segCount; i++)
            {
                Vector3 p0 = chainPos[i];
                Vector3 p1 = chainPos[(i + 1) % chainPos.Count];
                Vector3 n0 = chainNorm[i];
                Vector3 n1 = chainNorm[(i + 1) % chainPos.Count];
                float segLen = Vector3.Distance(p0, p1);
                if (segLen < 1e-5f) continue;

                int subs = Math.Clamp((int)MathF.Ceiling(segLen / stepSize), 1, 64);
                int startK = (i == 0) ? 0 : 1;
                int endK = (closed && i == segCount - 1) ? subs - 1 : subs;
                for (int k = startK; k <= endK; k++)
                {
                    float t = (float)k / subs;
                    Vector3 p = Vector3.Lerp(p0, p1, t);
                    Vector3 n = Vector3.Lerp(n0, n1, t);
                    n = n.LengthSquared() > 1e-8f ? Vector3.Normalize(n) : Vector3.UnitY;
                    samplesP.Add(p);
                    samplesN.Add(n);
                    samplesS.Add(arcAccum + segLen * t);
                }
                arcAccum += segLen;
            }

            if (samplesP.Count < 2) continue;

            // Sweep cross-section rows along resampled weld path
            int m = samplesP.Count;
            int cols = cSegs + 1; // cSegs segments across width -> cSegs + 1 vertices per cross-section
            var rows = new int[m][];

            for (int i = 0; i < m; i++)
            {
                Vector3 pPrev = closed ? samplesP[(i - 1 + m) % m] : samplesP[Math.Max(0, i - 1)];
                Vector3 pNext = closed ? samplesP[(i + 1) % m] : samplesP[Math.Min(m - 1, i + 1)];
                Vector3 tang = pNext - pPrev;
                tang = tang.LengthSquared() > 1e-10f ? Vector3.Normalize(tang) : Vector3.UnitZ;

                Vector3 norm = samplesN[i];
                // Make norm perpendicular to tangent
                norm -= tang * Vector3.Dot(norm, tang);
                norm = norm.LengthSquared() > 1e-8f ? Vector3.Normalize(norm) : PerpUnit(tang);
                Vector3 side = Vector3.Normalize(Vector3.Cross(tang, norm));

                // Deterministic stacked-dime ripple modulation along arc length
                float ripple = 1f;
                float widthRipple = 1f;
                if (style == WeldBeadStyle.StackedDime)
                {
                    float phase = (samplesS[i] / pitch) * MathF.Tau;
                    ripple = 0.82f + 0.36f * (0.5f + 0.5f * MathF.Sin(phase));
                    widthRipple = 0.94f + 0.12f * (0.5f + 0.5f * MathF.Cos(phase));
                }

                // Taper ends slightly on open chains for realistic torch start/stop
                float endTaper = 1f;
                if (!closed && m > 2)
                {
                    if (i == 0 || i == m - 1) endTaper = 0.35f;
                    else if (i == 1 || i == m - 2) endTaper = 0.82f;
                }

                rows[i] = new int[cols];
                for (int c = 0; c < cols; c++)
                {
                    float u = (float)c / cSegs;      // 0..1 across width
                    float sNorm = u * 2f - 1f;       // -1..+1
                    float arch = MathF.Sin(u * MathF.PI); // 0 at toes, 1 at crest

                    float h;
                    if (c == 0 || c == cols - 1)
                    {
                        h = ToeTuck; // -0.3 mm flush tuck into Plate A / Plate B
                    }
                    else if (style == WeldBeadStyle.ConcaveGroove)
                    {
                        // Torch-cut concave groove: raised lip shoulders with recessed center
                        float lip = MathF.Sin(u * MathF.PI);
                        float dip = 1f - 1.55f * (lip * lip);
                        h = height * dip * endTaper;
                    }
                    else
                    {
                        // Smooth convex or stacked-dime proud bead
                        h = ToeTuck + (height - ToeTuck) * MathF.Pow(arch, 0.72f) * ripple * endTaper;
                    }

                    Vector3 wp = samplesP[i] + side * (sNorm * halfW * widthRipple) + norm * h;
                    rows[i][c] = outVerts.Count;
                    outVerts.Add(wp);
                }
            }

            // Emit outward-wound quads along the bead: Cross(r0[c+1]-r0[c], r1[c]-r0[c]) = Cross(+side, +tang) = +norm.
            int rSegs = closed ? m : m - 1;
            for (int i = 0; i < rSegs; i++)
            {
                var r0 = rows[i];
                var r1 = rows[(i + 1) % m];
                for (int c = 0; c < cSegs; c++)
                    AddSafeQuad(outVerts, outFaces, r0[c], r0[c + 1], r1[c + 1], r1[c]);
            }

            // Seal open weld torch ends (i = 0 and i = m - 1) with outward-wound fan triangles anchored to chord midpoint.
            if (!closed && m >= 2)
            {
                var rStart = rows[0];
                int midStart = outVerts.Count;
                outVerts.Add(0.5f * (outVerts[rStart[0]] + outVerts[rStart[cols - 1]]));
                for (int c = 0; c < cSegs; c++)
                {
                    int a = midStart, b = rStart[c + 1], d = rStart[c];
                    if (!MeshPlans.ZeroNormal(outVerts[a], outVerts[b], outVerts[d]))
                        outFaces.Add(new[] { a, b, d });
                }

                var rEnd = rows[m - 1];
                int midEnd = outVerts.Count;
                outVerts.Add(0.5f * (outVerts[rEnd[0]] + outVerts[rEnd[cols - 1]]));
                for (int c = 0; c < cSegs; c++)
                {
                    int a = midEnd, b = rEnd[c], d = rEnd[c + 1];
                    if (!MeshPlans.ZeroNormal(outVerts[a], outVerts[b], outVerts[d]))
                        outFaces.Add(new[] { a, b, d });
                }
            }
        }

        // MirrorX: duplicate across X=0 and reverse face winding so mirrored welds keep outward normals!
        if (mirrorX && outVerts.Count > 0 && outFaces.Count > 0)
        {
            int vOff = outVerts.Count;
            int fCount = outFaces.Count;
            for (int i = 0; i < vOff; i++)
                outVerts.Add(new Vector3(-outVerts[i].X, outVerts[i].Y, outVerts[i].Z));
            for (int i = 0; i < fCount; i++)
            {
                var f = outFaces[i];
                var mf = new int[f.Length];
                for (int k = 0; k < f.Length; k++)
                    mf[k] = f[f.Length - 1 - k] + vOff;
                outFaces.Add(mf);
            }
        }

        if (outFaces.Count == 0)
            return GeneratedMesh.Fail("Weld Bead produced no valid faces.");

        string styleName = style switch
        {
            WeldBeadStyle.StackedDime => "Stacked-Dime",
            WeldBeadStyle.ConcaveGroove => "Concave Groove",
            _ => "Smooth Convex",
        };
        return new GeneratedMesh(outVerts, outFaces, $"Weld bead ({styleName}, {widthMeters * 1000f:0}×{heightMeters * 1000f:0.#} mm, {outFaces.Count} faces)");
    }
}
