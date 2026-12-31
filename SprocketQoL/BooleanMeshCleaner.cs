using System.Numerics;
using System.Text.Json.Nodes;

namespace SprocketQoL;

/// Universal post-Boolean topology sanitizer, 1D collinear ribbon zipper, and whole-mesh "Heal Mesh" engine.
/// 100% pure `System.Numerics` + `System.Text.Json.Nodes` (zero Unity dependencies — offline unit-testable!).
public static class BooleanMeshCleaner
{
    public sealed record CleanStats(
        int WeldedVertices,
        int OrphanVerticesRemoved,
        int CollinearVerticesDissolved,
        int RibbonsZipped,
        int SliversCollapsed,
        int QuadsRotatedOrSplit,
        int DegenerateFacesRemoved,
        int QuadsPaired)
    {
        public int TotalFixes =>
            WeldedVertices + OrphanVerticesRemoved + CollinearVerticesDissolved
            + RibbonsZipped + SliversCollapsed + QuadsRotatedOrSplit
            + DegenerateFacesRemoved + QuadsPaired;

        public bool AnyChanges => TotalFixes > 0;
    }

    sealed class FaceRec
    {
        public int OriginalIndex;
        public JsonObject? Template;
        public List<int> V = new();
        public List<int> T = new();
        public List<byte> Tm = new();
        public List<int> TeOther = new(); // other vertex of thicken edge, or -1
        public bool Active;
        public bool Modified;
        public bool Deleted;
    }

    static (int A, int B) EdgeKey(int a, int b) => a < b ? (a, b) : (b, a);

    static Vector3 Newell(IReadOnlyList<Vector3> verts, IReadOnlyList<int> face)
    {
        Vector3 n = Vector3.Zero;
        for (int i = 0; i < face.Count; i++)
        {
            var a = verts[face[i]];
            var b = verts[face[(i + 1) % face.Count]];
            n += Vector3.Cross(a, b);
        }
        return n;
    }

    static float FaceArea(IReadOnlyList<Vector3> verts, IReadOnlyList<int> face) =>
        face.Count < 3 ? 0f : Newell(verts, face).Length() * 0.5f;

    static Vector3 UnitNormal(IReadOnlyList<Vector3> verts, IReadOnlyList<int> face)
    {
        var n = Newell(verts, face);
        float len = n.Length();
        return len > 1e-10f ? n / len : Vector3.Zero;
    }

    static bool QuadSidesCross(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 normal)
    {
        float lenSq = normal.LengthSquared();
        if (lenSq < 1e-12f) return true;
        var n = normal / MathF.Sqrt(lenSq);
        var u = Vector3.Cross(n, MathF.Abs(n.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX);
        if (u.LengthSquared() < 1e-12f) return true;
        u = Vector3.Normalize(u);
        var v = Vector3.Cross(n, u);

        Vector2 P(Vector3 p) => new(Vector3.Dot(p - a, u), Vector3.Dot(p - a, v));
        static float Cross2(Vector2 o, Vector2 p, Vector2 q) => (p.X - o.X) * (q.Y - o.Y) - (p.Y - o.Y) * (q.X - o.X);
        static bool SegsCross(Vector2 p0, Vector2 p1, Vector2 q0, Vector2 q1)
        {
            float d1 = Cross2(p0, p1, q0), d2 = Cross2(p0, p1, q1);
            float d3 = Cross2(q0, q1, p0), d4 = Cross2(q0, q1, p1);
            return ((d1 > 1e-9f && d2 < -1e-9f) || (d1 < -1e-9f && d2 > 1e-9f))
                && ((d3 > 1e-9f && d4 < -1e-9f) || (d3 < -1e-9f && d4 > 1e-9f));
        }

        var pa = P(a); var pb = P(b); var pc = P(c); var pd = P(d);
        return SegsCross(pa, pb, pc, pd) || SegsCross(pb, pc, pd, pa);
    }

    static bool QuadBothTrisValid(IReadOnlyList<Vector3> verts, int a, int b, int c, int d)
    {
        if (a == b || b == c || c == d || d == a || a == c || b == d) return false;
        Vector3 pa = verts[a], pb = verts[b], pc = verts[c], pd = verts[d];
        if (MeshPlans.ZeroNormal(pa, pb, pc) || MeshPlans.ZeroNormal(pa, pc, pd)) return false;
        var n0 = Vector3.Cross(pb - pa, pc - pa);
        var n1 = Vector3.Cross(pc - pa, pd - pa);
        if (Vector3.Dot(n0, n1) <= 0f) return false;
        return !QuadSidesCross(pa, pb, pc, pd, n0 + n1);
    }

    static bool TriValid(IReadOnlyList<Vector3> verts, int a, int b, int c) =>
        a != b && b != c && c != a && !MeshPlans.ZeroNormal(verts[a], verts[b], verts[c]);

    static bool FaceValid(IReadOnlyList<Vector3> verts, IReadOnlyList<int> v) =>
        v.Count == 3 ? TriValid(verts, v[0], v[1], v[2])
        : v.Count == 4 && QuadBothTrisValid(verts, v[0], v[1], v[2], v[3]);

    static float MaxEdgeLength(IReadOnlyList<Vector3> verts, IReadOnlyList<int> v)
    {
        float max = 0f;
        for (int i = 0; i < v.Count; i++)
            max = MathF.Max(max, Vector3.Distance(verts[v[i]], verts[v[(i + 1) % v.Count]]));
        return max;
    }

    static float FaceAltitude(IReadOnlyList<Vector3> verts, IReadOnlyList<int> v)
    {
        float maxE = MaxEdgeLength(verts, v);
        if (maxE < 1e-8f) return 0f;
        return 2f * FaceArea(verts, v) / maxE;
    }

    static float PointToSegmentDistSq(Vector3 p, Vector3 a, Vector3 b, out float t)
    {
        var ab = b - a;
        float lenSq = ab.LengthSquared();
        if (lenSq < 1e-14f) { t = 0f; return Vector3.DistanceSquared(p, a); }
        t = Math.Clamp(Vector3.Dot(p - a, ab) / lenSq, 0f, 1f);
        return Vector3.DistanceSquared(p, a + ab * t);
    }

    static Vector3? Barycentric(Vector3 a, Vector3 b, Vector3 c, Vector3 p)
    {
        Vector3 v0 = b - a, v1 = c - a, v2 = p - a;
        float d00 = Vector3.Dot(v0, v0), d01 = Vector3.Dot(v0, v1), d11 = Vector3.Dot(v1, v1);
        float d20 = Vector3.Dot(v2, v0), d21 = Vector3.Dot(v2, v1);
        float denom = d00 * d11 - d01 * d01;
        if (MathF.Abs(denom) < 1e-14f) return null;
        float v = (d11 * d20 - d01 * d21) / denom;
        float w = (d00 * d21 - d01 * d20) / denom;
        return new Vector3(1f - v - w, v, w);
    }

    /// Universal topology sanitizer for a Sprocket `meshData` JSON object.
    /// When `activeVertices != null`, restricts topology edits strictly to faces touching `activeVertices`
    /// while leaving untouched vertices & untouched faces 100% invariant.
    /// When `activeVertices == null`, sanitizes the entire mesh (1-click "Heal mesh").
    public static CleanStats SanitizeMeshJson(
        JsonObject meshData,
        HashSet<int>? activeVertices = null,
        bool collapseShortSlivers = true,
        float weldToleranceMeters = 1.5e-4f,
        float sliverEdgeMeters = 0.0025f,
        HashSet<(int, int)>? protectedEdges = null)
    {
        if (meshData?["mesh"] is not JsonObject meshObj)
            return new CleanStats(0, 0, 0, 0, 0, 0, 0, 0);
        if (meshObj["vertices"] is not JsonArray rawVerts || meshObj["faces"] is not JsonArray rawFaces)
            return new CleanStats(0, 0, 0, 0, 0, 0, 0, 0);

        int origVertCount = rawVerts.Count / 3;
        if (origVertCount == 0 || rawFaces.Count == 0)
            return new CleanStats(0, 0, 0, 0, 0, 0, 0, 0);

        // 0) Parse vertices, edges, edgeFlags, faces, and rivets
        var verts = new List<Vector3>(origVertCount);
        for (int i = 0; i < origVertCount; i++)
            verts.Add(new Vector3(MeshCut.F(rawVerts[3 * i]), MeshCut.F(rawVerts[3 * i + 1]), MeshCut.F(rawVerts[3 * i + 2])));

        var oldEdges = new List<(int A, int B)>();
        var oldEdgeFlags = new List<int>();
        var oldEdgeFlagMap = new Dictionary<(int, int), int>();
        if (meshObj["edges"] is JsonArray rawEdges)
        {
            var rawFlags = meshObj["edgeFlags"] as JsonArray;
            for (int i = 0; i + 1 < rawEdges.Count; i += 2)
            {
                int a = (int)MeshCut.L(rawEdges[i]);
                int b = (int)MeshCut.L(rawEdges[i + 1]);
                int flag = rawFlags != null && (i / 2) < rawFlags.Count ? (int)MeshCut.L(rawFlags[i / 2]) : 0;
                oldEdges.Add((a, b));
                oldEdgeFlags.Add(flag);
                if (a >= 0 && a < origVertCount && b >= 0 && b < origVertCount && a != b)
                    oldEdgeFlagMap[EdgeKey(a, b)] = flag;
            }
        }

        var faces = new List<FaceRec>(rawFaces.Count);
        for (int fi = 0; fi < rawFaces.Count; fi++)
        {
            if (rawFaces[fi] is not JsonObject fo || fo["v"] is not JsonArray va || va.Count < 3) continue;
            var rec = new FaceRec { OriginalIndex = fi, Template = fo };
            var ta = fo["t"] as JsonArray;
            ulong tm = (ulong)MeshCut.L(fo["tm"]);
            ulong te = (ulong)MeshCut.L(fo["te"]);
            bool valid = true;
            for (int k = 0; k < va.Count; k++)
            {
                int vi = (int)MeshCut.L(va[k]);
                if (vi < 0 || vi >= origVertCount) { valid = false; break; }
                rec.V.Add(vi);
                rec.T.Add(ta != null && k < ta.Count ? (int)MathF.Round(MeshCut.F(ta[k])) : 20);
                rec.Tm.Add((byte)((tm >> (8 * k)) & 0xFF));
                int edgeIdx = (int)((te >> (16 * k)) & 0xFFFF);
                int other = -1;
                if (edgeIdx >= 0 && edgeIdx < oldEdges.Count)
                {
                    var (ea, eb) = oldEdges[edgeIdx];
                    if (ea == vi) other = eb;
                    else if (eb == vi) other = ea;
                }
                rec.TeOther.Add(other);
            }
            if (!valid) continue;
            rec.Active = activeVertices == null || rec.V.Any(activeVertices.Contains);
            faces.Add(rec);
        }

        // Snapshot original rivet world-local positions before modifying topology
        var origRivets = new List<(JsonObject Node, int OrigFace, Vector3 Pos)>();
        var rivetsNode = meshData["rivets"] as JsonObject;
        if (rivetsNode?["nodes"] is JsonArray rivetArray && rivetArray.Count > 0)
        {
            var faceByOrig = faces.ToDictionary(f => f.OriginalIndex);
            foreach (var rn in rivetArray)
            {
                if (rn is not JsonObject rObj) continue;
                int fIdx = (int)MeshCut.L(rObj["face"]);
                Vector3 rp = Vector3.Zero;
                if (faceByOrig.TryGetValue(fIdx, out var fr) && fr.V.Count >= 3 && rObj["barycentric"] is JsonArray bc && bc.Count >= 3)
                {
                    int off = (int)MeshCut.L(rObj["offset"]);
                    int i0 = fr.V[0];
                    int i1 = fr.V[Math.Clamp(1 + off, 1, fr.V.Count - 1)];
                    int i2 = fr.V[Math.Clamp(2 + off, 1, fr.V.Count - 1)];
                    rp = verts[i0] * MeshCut.F(bc[0]) + verts[i1] * MeshCut.F(bc[1]) + verts[i2] * MeshCut.F(bc[2]);
                }
                origRivets.Add((rObj, fIdx, rp));
            }
        }

        // Normalize protected edges set
        var protEdges = new HashSet<(int, int)>();
        if (protectedEdges != null)
            foreach (var (a, b) in protectedEdges)
                if (a != b) protEdges.Add(EdgeKey(a, b));

        int weldedCount = 0;
        int orphansRemoved = 0;
        int collinearDissolved = 0;
        int ribbonsZipped = 0;
        int sliversCollapsed = 0;
        int quadsRotatedOrSplit = 0;
        int degensRemoved = 0;
        int quadsPaired = 0;

        // Helper: compute 4-tier vertex priority (3 = untouched or corner >=3 planes, 2 = crease 2 planes, 1 = protected edge endpoint, 0 = active flat)
        int[] ComputeTiers()
        {
            var tiers = new int[verts.Count];
            var protVerts = new HashSet<int>();
            foreach (var (a, b) in protEdges) { protVerts.Add(a); protVerts.Add(b); }

            var distinctNormals = new List<Vector3>[verts.Count];
            foreach (var f in faces)
            {
                if (f.Deleted || f.V.Count < 3) continue;
                var n = UnitNormal(verts, f.V);
                if (n == Vector3.Zero) continue;
                foreach (int vi in f.V)
                {
                    var list = distinctNormals[vi] ??= new List<Vector3>(4);
                    bool found = false;
                    for (int k = 0; k < list.Count; k++)
                        if (Vector3.Dot(list[k], n) >= 0.995f) { found = true; break; }
                    if (!found) list.Add(n);
                }
            }

            for (int i = 0; i < verts.Count; i++)
            {
                if (activeVertices != null && !activeVertices.Contains(i)) { tiers[i] = 3; continue; }
                int planes = distinctNormals[i]?.Count ?? 0;
                if (planes >= 3) tiers[i] = 3;
                else if (planes == 2) tiers[i] = 2;
                else if (protVerts.Contains(i)) tiers[i] = 1;
                else tiers[i] = 0;
            }
            return tiers;
        }

        // Helper: check if welding/collapsing `from -> to` is manifold-safe and preserves face orientation
        bool CanMergeVertex(int from, int to, bool allowZeroAreaCollapse)
        {
            if (from == to) return false;
            if (activeVertices != null && !activeVertices.Contains(from)) return false; // untouched vertex never moves!

            var incident = new List<FaceRec>();
            foreach (var f in faces)
            {
                if (f.Deleted) continue;
                if (f.V.Contains(from) || f.V.Contains(to))
                    incident.Add(f);
            }

            // Never mutate an untouched face
            foreach (var f in incident)
                if (!f.Active && f.V.Contains(from)) return false;

            var edgeCounts = new Dictionary<(int, int), int>();
            var dirEdges = new HashSet<(int, int)>();

            foreach (var f in incident)
            {
                // Simulate substituting `from -> to` and collapsing consecutive duplicates
                var sim = new List<int>(f.V.Count);
                for (int k = 0; k < f.V.Count; k++)
                {
                    int vi = f.V[k] == from ? to : f.V[k];
                    if (sim.Count == 0 || sim[sim.Count - 1] != vi) sim.Add(vi);
                }
                while (sim.Count > 1 && sim[0] == sim[sim.Count - 1]) sim.RemoveAt(sim.Count - 1);

                // Deduplicate non-consecutive repeats (bowtie collapse)
                if (sim.Count >= 3 && sim.Distinct().Count() != sim.Count)
                {
                    if (!allowZeroAreaCollapse) return false;
                    sim.Clear();
                }

                if (sim.Count < 3)
                {
                    // Face collapses away — allowed (e.g. micro-sliver or 0-extrude quad)
                    continue;
                }

                // Check orientation preservation for surviving faces that were non-degenerate before
                var oldN = UnitNormal(verts, f.V);
                var newN = UnitNormal(verts, sim);
                if (oldN != Vector3.Zero)
                {
                    if (newN == Vector3.Zero)
                    {
                        if (!allowZeroAreaCollapse) return false;
                        continue;
                    }
                    if (Vector3.Dot(oldN, newN) < 0.25f) return false; // flipped or severely twisted!
                }

                if (sim.Count == 4 && QuadSidesCross(verts[sim[0]], verts[sim[1]], verts[sim[2]], verts[sim[3]], newN))
                    return false;

                for (int k = 0; k < sim.Count; k++)
                {
                    int a = sim[k], b = sim[(k + 1) % sim.Count];
                    if (!dirEdges.Add((a, b))) return false; // duplicate directed half-edge -> fold/overlap
                    var ek = EdgeKey(a, b);
                    edgeCounts[ek] = edgeCounts.GetValueOrDefault(ek) + 1;
                    if (edgeCounts[ek] > 2) return false; // non-manifold edge!
                }
            }
            return true;
        }

        // Helper: apply vertex merge `from -> to` across all active faces & protected edges
        void ApplyMergeVertex(int from, int to)
        {
            foreach (var f in faces)
            {
                if (f.Deleted) continue;
                bool touchesFrom = false;
                for (int k = 0; k < f.V.Count; k++)
                {
                    if (f.V[k] == from) { f.V[k] = to; touchesFrom = true; }
                    if (f.TeOther[k] == from) f.TeOther[k] = to;
                }
                if (!touchesFrom) continue;
                f.Modified = true;

                // Remove consecutive duplicate vertices (and wrap-around duplicate)
                for (int k = f.V.Count - 1; k >= 0 && f.V.Count > 1; k--)
                {
                    int prev = (k - 1 + f.V.Count) % f.V.Count;
                    if (f.V[k] == f.V[prev])
                    {
                        f.V.RemoveAt(k);
                        f.T.RemoveAt(k);
                        f.Tm.RemoveAt(k);
                        f.TeOther.RemoveAt(k);
                    }
                }
                if (f.V.Count < 3 || f.V.Distinct().Count() != f.V.Count)
                {
                    f.Deleted = true;
                    degensRemoved++;
                }
            }

            // Remap protected edges
            if (protEdges.Count > 0)
            {
                var remap = new List<(int, int)>();
                foreach (var e in protEdges)
                {
                    int a = e.Item1 == from ? to : e.Item1;
                    int b = e.Item2 == from ? to : e.Item2;
                    if (a != b) remap.Add(EdgeKey(a, b));
                }
                protEdges.Clear();
                foreach (var e in remap) protEdges.Add(e);
            }
        }

        // ============================================================
        // STEP 1: 4-Tier Priority Vertex Welding + Same-Face Micro-Edge Collapse
        // ============================================================
        {
            float weldTol = MathF.Max(1e-6f, weldToleranceMeters);
            float weldTolSq = weldTol * weldTol;
            var tiers = ComputeTiers();
            float cellSize = MathF.Max(weldTol * 2f, 2e-4f);

            var grid = new Dictionary<(int, int, int), List<int>>();
            for (int i = 0; i < verts.Count; i++)
            {
                var p = verts[i];
                var cell = ((int)MathF.Floor(p.X / cellSize), (int)MathF.Floor(p.Y / cellSize), (int)MathF.Floor(p.Z / cellSize));
                if (!grid.TryGetValue(cell, out var list)) grid[cell] = list = new();
                list.Add(i);
            }

            var candPairs = new List<(float DistSq, int A, int B)>();
            for (int i = 0; i < verts.Count; i++)
            {
                var p = verts[i];
                int cx = (int)MathF.Floor(p.X / cellSize);
                int cy = (int)MathF.Floor(p.Y / cellSize);
                int cz = (int)MathF.Floor(p.Z / cellSize);
                for (int dx = -1; dx <= 1; dx++)
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dz = -1; dz <= 1; dz++)
                        {
                            if (!grid.TryGetValue((cx + dx, cy + dy, cz + dz), out var bucket)) continue;
                            foreach (int j in bucket)
                            {
                                if (j <= i) continue;
                                float dSq = Vector3.DistanceSquared(p, verts[j]);
                                if (dSq <= weldTolSq) candPairs.Add((dSq, i, j));
                            }
                        }
            }

            // Also include same-face micro-edges < max(weldTol, 5e-4f) (e.g. 0.025 mm 4th edge on a 4-gon)
            float microEdgeTol = MathF.Max(weldTol, 5e-4f);
            float microEdgeTolSq = microEdgeTol * microEdgeTol;
            var seenPair = new HashSet<(int, int)>(candPairs.Select(c => EdgeKey(c.A, c.B)));
            foreach (var f in faces)
            {
                if (f.Deleted || !f.Active) continue;
                for (int k = 0; k < f.V.Count; k++)
                {
                    int a = f.V[k], b = f.V[(k + 1) % f.V.Count];
                    if (a == b) continue;
                    var ek = EdgeKey(a, b);
                    if (protEdges.Contains(ek)) continue;
                    float dSq = Vector3.DistanceSquared(verts[a], verts[b]);
                    if (dSq <= microEdgeTolSq && seenPair.Add(ek))
                        candPairs.Add((dSq, ek.A, ek.B));
                }
            }

            candPairs.Sort((u, v) => u.DistSq.CompareTo(v.DistSq));
            var parent = Enumerable.Range(0, verts.Count).ToArray();
            int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }

            foreach (var (_, rawA, rawB) in candPairs)
            {
                int a = Find(rawA), b = Find(rawB);
                if (a == b) continue;

                // Higher tier wins; tie-break by lower index
                int from, to;
                if (tiers[a] > tiers[b]) { to = a; from = b; }
                else if (tiers[b] > tiers[a]) { to = b; from = a; }
                else if (a < b) { to = a; from = b; }
                else { to = b; from = a; }

                if (CanMergeVertex(from, to, allowZeroAreaCollapse: true))
                {
                    ApplyMergeVertex(from, to);
                    parent[from] = to;
                    weldedCount++;
                }
                else if (tiers[a] == tiers[b] && CanMergeVertex(to, from, allowZeroAreaCollapse: true))
                {
                    ApplyMergeVertex(to, from);
                    parent[to] = from;
                    weldedCount++;
                }
            }
        }

        // ============================================================
        // STEP 2: 1D Collinear Ribbon Zipper (long-edge 0.0000 mm² ribbons)
        // ============================================================
        {
            const float RibbonAlt = 2.5e-4f;
            const float RibbonArea = 5e-6f;
            const float LineTol = 3.5e-4f;

            for (int fi = 0; fi < faces.Count; fi++)
            {
                var rib = faces[fi];
                if (rib.Deleted || !rib.Active || rib.V.Count < 3) continue;
                float area = FaceArea(verts, rib.V);
                float alt = FaceAltitude(verts, rib.V);
                if (alt >= RibbonAlt && area >= RibbonArea) continue;

                // Find principal 1D line axis across the ribbon's farthest vertex pair
                int endA = rib.V[0], endB = rib.V[1];
                float bestSpanSq = -1f;
                for (int i = 0; i < rib.V.Count; i++)
                    for (int j = i + 1; j < rib.V.Count; j++)
                    {
                        float dSq = Vector3.DistanceSquared(verts[rib.V[i]], verts[rib.V[j]]);
                        if (dSq > bestSpanSq) { bestSpanSq = dSq; endA = rib.V[i]; endB = rib.V[j]; }
                    }

                if (bestSpanSq < 1e-10f)
                {
                    rib.Deleted = true;
                    degensRemoved++;
                    continue;
                }

                Vector3 pA = verts[endA];
                Vector3 axis = Vector3.Normalize(verts[endB] - pA);

                // Verify all ribbon vertices lie near this 1D line
                bool is1D = true;
                var uniqueV = rib.V.Distinct().ToList();
                foreach (int vi in uniqueV)
                {
                    float dSq = PointToSegmentDistSq(verts[vi], pA, verts[endB], out _);
                    if (dSq > LineTol * LineTol) { is1D = false; break; }
                }
                if (!is1D) continue;

                // Sort ribbon vertices along the 1D axis
                uniqueV.Sort((u, v) => Vector3.Dot(verts[u] - pA, axis).CompareTo(Vector3.Dot(verts[v] - pA, axis)));

                // Split any spanning edge on adjacent surviving faces that skips intermediate ribbon vertices
                var addedFaces = new List<FaceRec>();
                foreach (var nbr in faces)
                {
                    if (nbr.Deleted || ReferenceEquals(nbr, rib) || nbr.V.Count < 3) continue;
                    // Check if any directed edge (u -> w) of `nbr` lies on this ribbon line and skips intermediate vertices
                    bool splitAny = false;
                    var newV = new List<int>(nbr.V.Count + 2);
                    var newT = new List<int>(nbr.T.Count + 2);
                    var newTm = new List<byte>(nbr.Tm.Count + 2);
                    var newTe = new List<int>(nbr.TeOther.Count + 2);

                    for (int k = 0; k < nbr.V.Count; k++)
                    {
                        int u = nbr.V[k];
                        int w = nbr.V[(k + 1) % nbr.V.Count];
                        newV.Add(u);
                        newT.Add(nbr.T[k]);
                        newTm.Add(nbr.Tm[k]);
                        newTe.Add(nbr.TeOther[k]);

                        int iu = uniqueV.IndexOf(u);
                        int iw = uniqueV.IndexOf(w);
                        if (iu >= 0 && iw >= 0 && Math.Abs(iu - iw) > 1)
                        {
                            int step = iu < iw ? 1 : -1;
                            float totalDist = MathF.Max(1e-6f, Vector3.Distance(verts[u], verts[w]));
                            for (int idx = iu + step; idx != iw; idx += step)
                            {
                                int midV = uniqueV[idx];
                                if (nbr.V.Contains(midV)) continue;
                                float frac = Math.Clamp(Vector3.Distance(verts[u], verts[midV]) / totalDist, 0f, 1f);
                                int tInterp = (int)MathF.Round(nbr.T[k] + (nbr.T[(k + 1) % nbr.V.Count] - nbr.T[k]) * frac);
                                newV.Add(midV);
                                newT.Add(tInterp);
                                newTm.Add(nbr.Tm[k] == 4 ? (byte)1 : nbr.Tm[k]);
                                newTe.Add(-1);
                                splitAny = true;
                            }
                        }
                    }

                    if (!splitAny) continue;

                    // Retessellate `nbr` (now 4+ vertices) into valid non-ZeroNormal 3-4gons
                    if (RetessellatePolygon(verts, nbr, newV, newT, newTm, newTe, addedFaces))
                    {
                        nbr.Deleted = true;
                    }
                }

                if (addedFaces.Count > 0) faces.AddRange(addedFaces);
                rib.Deleted = true;
                ribbonsZipped++;
            }
        }

        // ============================================================
        // STEP 3: Collinear Diagonal-Midpoint Vertex Dissolve
        // ============================================================
        {
            var tiers = ComputeTiers();
            var protVerts = new HashSet<int>();
            foreach (var (a, b) in protEdges) { protVerts.Add(a); protVerts.Add(b); }

            // Build vertex -> active face incidence
            var vFaces = new Dictionary<int, List<FaceRec>>();
            foreach (var f in faces)
            {
                if (f.Deleted) continue;
                foreach (int vi in f.V)
                {
                    if (!vFaces.TryGetValue(vi, out var list)) vFaces[vi] = list = new();
                    list.Add(f);
                }
            }

            foreach (var (vi, inc) in vFaces)
            {
                if (tiers[vi] != 0 || protVerts.Contains(vi)) continue;
                if (activeVertices != null && !activeVertices.Contains(vi)) continue;
                var live = inc.Where(f => !f.Deleted).ToList();
                if (live.Count is not (1 or 2)) continue;
                if (live.Any(f => !f.Active || f.V.Count != 4)) continue;

                // Check that `vi` is strictly collinear with its prev/next neighbors in every incident face
                bool allCollinear = true;
                int prev0 = -1, next0 = -1;
                foreach (var f in live)
                {
                    int idx = f.V.IndexOf(vi);
                    if (idx < 0) { allCollinear = false; break; }
                    int p = f.V[(idx - 1 + f.V.Count) % f.V.Count];
                    int n = f.V[(idx + 1) % f.V.Count];
                    float dSq = PointToSegmentDistSq(verts[vi], verts[p], verts[n], out float t);
                    if (dSq > 1e-8f || t <= 0.01f || t >= 0.99f) { allCollinear = false; break; }
                    if (prev0 < 0) { prev0 = p; next0 = n; }
                    else if (!((p == next0 && n == prev0) || (p == prev0 && n == next0))) { allCollinear = false; break; }
                }
                if (!allCollinear) continue;

                // Ensure removing `vi` leaves valid non-ZeroNormal triangles
                bool allValid = true;
                foreach (var f in live)
                {
                    var rem = f.V.Where(x => x != vi).ToList();
                    if (!FaceValid(verts, rem)) { allValid = false; break; }
                }
                if (!allValid) continue;

                foreach (var f in live)
                {
                    int idx = f.V.IndexOf(vi);
                    f.V.RemoveAt(idx);
                    f.T.RemoveAt(idx);
                    f.Tm.RemoveAt(idx);
                    f.TeOther.RemoveAt(idx);
                    f.Modified = true;
                }
                collinearDissolved++;
            }
        }

        // ============================================================
        // STEP 4: Both-Triangles Quad ZeroNormal Rotation/Split,
        //         Priority Sliver Collapse & Duplicate/Opposite Skin Removal
        // ============================================================
        {
            // 4a) Check BOTH triangles of every active 4-gon
            var splitAdditions = new List<FaceRec>();
            foreach (var f in faces)
            {
                if (f.Deleted || !f.Active || f.V.Count != 4) continue;
                if (QuadBothTrisValid(verts, f.V[0], f.V[1], f.V[2], f.V[3])) continue;

                // Try cyclic rotations of (V, T, Tm, TeOther)
                bool rotated = false;
                for (int shift = 1; shift < 4; shift++)
                {
                    int a = f.V[shift % 4], b = f.V[(shift + 1) % 4], c = f.V[(shift + 2) % 4], d = f.V[(shift + 3) % 4];
                    if (QuadBothTrisValid(verts, a, b, c, d))
                    {
                        RotateFace(f, shift);
                        f.Modified = true;
                        quadsRotatedOrSplit++;
                        rotated = true;
                        break;
                    }
                }
                if (rotated) continue;

                // Otherwise split along whichever diagonal yields clean non-ZeroNormal triangle(s)
                bool d02a = TriValid(verts, f.V[0], f.V[1], f.V[2]);
                bool d02b = TriValid(verts, f.V[0], f.V[2], f.V[3]);
                bool d13a = TriValid(verts, f.V[1], f.V[2], f.V[3]);
                bool d13b = TriValid(verts, f.V[1], f.V[3], f.V[0]);

                int count02 = (d02a ? 1 : 0) + (d02b ? 1 : 0);
                int count13 = (d13a ? 1 : 0) + (d13b ? 1 : 0);

                f.Deleted = true;
                if (count02 == 0 && count13 == 0)
                {
                    degensRemoved++;
                    continue;
                }

                if (count13 > count02)
                {
                    if (d13a) splitAdditions.Add(SubTri(f, 1, 2, 3));
                    if (d13b) splitAdditions.Add(SubTri(f, 1, 3, 0));
                }
                else
                {
                    if (d02a) splitAdditions.Add(SubTri(f, 0, 1, 2));
                    if (d02b) splitAdditions.Add(SubTri(f, 0, 2, 3));
                }
                quadsRotatedOrSplit++;
            }
            if (splitAdditions.Count > 0) faces.AddRange(splitAdditions);

            // 4b) Priority-pinned shortest-edge manifold collapse on needle triangles / short slivers
            if (collapseShortSlivers)
            {
                var tiers = ComputeTiers();
                float maxSliverEdge = MathF.Max(1e-4f, sliverEdgeMeters);
                const float NeedleAlt = 2.5e-4f;

                for (int pass = 0; pass < 3; pass++)
                {
                    bool anyCollapsed = false;
                    foreach (var f in faces)
                    {
                        if (f.Deleted || !f.Active || f.V.Count != 3) continue;
                        float alt = FaceAltitude(verts, f.V);

                        // Find shortest non-protected edge of this triangle
                        int bestK = -1;
                        float bestLen = float.MaxValue;
                        for (int k = 0; k < 3; k++)
                        {
                            int a = f.V[k], b = f.V[(k + 1) % 3];
                            if (protEdges.Contains(EdgeKey(a, b))) continue;
                            float len = Vector3.Distance(verts[a], verts[b]);
                            if (len < bestLen) { bestLen = len; bestK = k; }
                        }
                        if (bestK < 0) continue;
                        if (bestLen >= maxSliverEdge && alt >= NeedleAlt) continue;

                        int u = f.V[bestK], v = f.V[(bestK + 1) % 3];
                        int from = tiers[u] > tiers[v] ? v : (tiers[v] > tiers[u] ? u : Math.Max(u, v));
                        int to = from == u ? v : u;

                        if (CanMergeVertex(from, to, allowZeroAreaCollapse: true))
                        {
                            ApplyMergeVertex(from, to);
                            sliversCollapsed++;
                            anyCollapsed = true;
                        }
                        else if (tiers[u] == tiers[v] && CanMergeVertex(to, from, allowZeroAreaCollapse: true))
                        {
                            ApplyMergeVertex(to, from);
                            sliversCollapsed++;
                            anyCollapsed = true;
                        }
                    }
                    if (!anyCollapsed) break;
                }
            }

            // 4c) Drop remaining degenerate / ZeroNormal faces and exact duplicate or opposite-winding double skins
            var byCanonicalVerts = new Dictionary<string, FaceRec>();
            foreach (var f in faces)
            {
                if (f.Deleted) continue;
                if (f.Active && !FaceValid(verts, f.V))
                {
                    f.Deleted = true;
                    degensRemoved++;
                    continue;
                }
                var sorted = f.V.OrderBy(x => x).ToArray();
                string key = string.Join(",", sorted);
                if (byCanonicalVerts.TryGetValue(key, out var existing))
                {
                    if (f.Active)
                    {
                        f.Deleted = true;
                        degensRemoved++;
                        // Opposite-winding zero-volume double skin: delete both if both are active
                        if (existing.Active && Vector3.Dot(UnitNormal(verts, existing.V), UnitNormal(verts, f.V)) < -0.95f)
                        {
                            existing.Deleted = true;
                            degensRemoved++;
                            byCanonicalVerts.Remove(key);
                        }
                    }
                }
                else
                {
                    byCanonicalVerts[key] = f;
                }
            }

            // 4d) HorizontalOnZeroNormal safety on tm (never leave mode 16 on tiny faces)
            foreach (var f in faces)
            {
                if (f.Deleted || f.V.Count < 3) continue;
                if (MeshPlans.ZeroNormal(verts[f.V[0]], verts[f.V[1]], verts[f.V[2]]))
                {
                    for (int k = 0; k < f.Tm.Count; k++)
                        if (f.Tm[k] == 16) { f.Tm[k] = 0; f.Modified = true; }
                }
            }
        }

        // ============================================================
        // STEP 5: Coplanar Convex Quad Re-Pairing
        // ============================================================
        {
            var triEdgeMap = new Dictionary<(int, int), List<FaceRec>>();
            foreach (var f in faces)
            {
                if (f.Deleted || !f.Active || f.V.Count != 3) continue;
                for (int k = 0; k < 3; k++)
                {
                    var ek = EdgeKey(f.V[k], f.V[(k + 1) % 3]);
                    if (protEdges.Contains(ek)) continue;
                    if (!triEdgeMap.TryGetValue(ek, out var list)) triEdgeMap[ek] = list = new();
                    list.Add(f);
                }
            }

            var pairCands = new List<(float Score, FaceRec A, FaceRec B, int[] QuadV, int[] QuadT, byte[] QuadTm, int[] QuadTe)>();
            foreach (var (ek, list) in triEdgeMap)
            {
                if (list.Count != 2) continue;
                var fa = list[0]; var fb = list[1];
                if (ReferenceEquals(fa, fb)) continue;

                var na = UnitNormal(verts, fa.V);
                var nb = UnitNormal(verts, fb.V);
                if (na == Vector3.Zero || nb == Vector3.Zero) continue;
                if (Vector3.Dot(na, nb) < 0.99985f) continue;

                // Plane coplanarity check
                float dPlane = MathF.Abs(Vector3.Dot(verts[fb.V[0]] - verts[fa.V[0]], na));
                if (dPlane > 1e-4f) continue;

                // Thickness match
                float avgTa = (fa.T[0] + fa.T[1] + fa.T[2]) / 3f;
                float avgTb = (fb.T[0] + fb.T[1] + fb.T[2]) / 3f;
                if (MathF.Abs(avgTa - avgTb) > 0.5f) continue;

                // Locate shared directed edge (u -> w) in fa and opposite (w -> u) in fb
                int ka = -1, kb = -1;
                for (int i = 0; i < 3; i++)
                {
                    int u = fa.V[i], w = fa.V[(i + 1) % 3];
                    if (EdgeKey(u, w) == ek)
                    {
                        for (int j = 0; j < 3; j++)
                            if (fb.V[j] == w && fb.V[(j + 1) % 3] == u) { ka = i; kb = j; break; }
                        if (ka >= 0) break;
                    }
                }
                if (ka < 0 || kb < 0) continue;

                int oppA = (ka + 2) % 3;
                int oppB = (kb + 2) % 3;
                int uA = ka, wA = (ka + 1) % 3;

                var qv = new[] { fa.V[oppA], fa.V[uA], fb.V[oppB], fa.V[wA] };
                if (!QuadBothTrisValid(verts, qv[0], qv[1], qv[2], qv[3])) continue;

                // Strict convexity & minimum interior corner angle >= 12°
                float minAngleDeg = MinQuadCornerAngleDeg(verts, qv, na);
                if (minAngleDeg < 12f) continue;

                var qt = new[] { fa.T[oppA], fa.T[uA], fb.T[oppB], fa.T[wA] };
                var qtm = new[] { fa.Tm[oppA], fa.Tm[uA], fb.Tm[oppB], fa.Tm[wA] };
                var qte = new[] { fa.TeOther[oppA], fa.TeOther[uA], fb.TeOther[oppB], fa.TeOther[wA] };

                float score = minAngleDeg; // prefer most rectangular convex quads
                pairCands.Add((score, fa, fb, qv, qt, qtm, qte));
            }

            pairCands.Sort((x, y) => y.Score.CompareTo(x.Score));
            foreach (var (_, fa, fb, qv, qt, qtm, qte) in pairCands)
            {
                if (fa.Deleted || fb.Deleted) continue;
                fa.V.Clear(); fa.V.AddRange(qv);
                fa.T.Clear(); fa.T.AddRange(qt);
                fa.Tm.Clear(); fa.Tm.AddRange(qtm);
                fa.TeOther.Clear(); fa.TeOther.AddRange(qte);
                fa.Modified = true;
                fb.Deleted = true;
                quadsPaired++;
            }
        }

        // ============================================================
        // STEP 6: Orphan Vertex Purge & Clean JSON Re-Indexing
        // ============================================================
        var survivingFaces = faces.Where(f => !f.Deleted && f.V.Count >= 3).ToList();
        var usedVerts = new SortedSet<int>();
        foreach (var f in survivingFaces)
            foreach (int vi in f.V)
                usedVerts.Add(vi);

        orphansRemoved = Math.Max(0, origVertCount - usedVerts.Count - weldedCount);

        var stats = new CleanStats(
            weldedCount,
            orphansRemoved,
            collinearDissolved,
            ribbonsZipped,
            sliversCollapsed,
            quadsRotatedOrSplit,
            degensRemoved,
            quadsPaired);

        if (!stats.AnyChanges && usedVerts.Count == origVertCount)
            return stats;

        // Renumber surviving vertices
        var renumber = new Dictionary<int, int>(usedVerts.Count);
        var outVerts = new JsonArray();
        foreach (int oldIdx in usedVerts)
        {
            renumber[oldIdx] = renumber.Count;
            var p = verts[oldIdx];
            outVerts.Add((JsonNode?)p.X); outVerts.Add((JsonNode?)p.Y); outVerts.Add((JsonNode?)p.Z);
        }

        // Rebuild edges + edgeFlags (preserving surviving original flags)
        var newEdges = new List<(int A, int B)>();
        var newEdgeFlags = new List<int>();
        var newEdgeIdx = new Dictionary<(int, int), int>();
        foreach (var f in survivingFaces)
        {
            for (int k = 0; k < f.V.Count; k++)
            {
                int oldA = f.V[k], oldB = f.V[(k + 1) % f.V.Count];
                var oldKey = EdgeKey(oldA, oldB);
                var newKey = EdgeKey(renumber[oldA], renumber[oldB]);
                if (newEdgeIdx.ContainsKey(newKey)) continue;
                newEdgeIdx[newKey] = newEdges.Count;
                newEdges.Add(newKey);
                newEdgeFlags.Add(oldEdgeFlagMap.GetValueOrDefault(oldKey, 0));
            }
        }

        var outEdges = new JsonArray();
        var outFlags = new JsonArray();
        for (int i = 0; i < newEdges.Count; i++)
        {
            outEdges.Add((JsonNode?)newEdges[i].A);
            outEdges.Add((JsonNode?)newEdges[i].B);
            outFlags.Add((JsonNode?)newEdgeFlags[i]);
        }

        // Rebuild faces JSON
        var outFaces = new JsonArray();
        var newIndexOfOrigFace = new Dictionary<int, int>();
        var fallbackTemplate = survivingFaces.FirstOrDefault(f => f.Template != null)?.Template ?? new JsonObject();

        for (int fi = 0; fi < survivingFaces.Count; fi++)
        {
            var f = survivingFaces[fi];
            var node = JsonNode.Parse((f.Template ?? fallbackTemplate).ToJsonString())!.AsObject();
            node["v"] = new JsonArray(f.V.Select(vi => (JsonNode?)renumber[vi]).ToArray());
            node["t"] = new JsonArray(f.T.Select(t => (JsonNode?)t).ToArray());

            uint tm = 0;
            ulong te = 0;
            bool unset = true;
            for (int k = 0; k < f.V.Count; k++)
            {
                byte mode = f.Tm[k];
                int curNew = renumber[f.V[k]];
                int edgeIdx = -1;
                if (f.TeOther[k] >= 0 && renumber.TryGetValue(f.TeOther[k], out int otherNew) && otherNew != curNew)
                    edgeIdx = newEdgeIdx.GetValueOrDefault(EdgeKey(curNew, otherNew), -1);
                if (edgeIdx < 0 && mode == 4) mode = 1; // orphaned Manual thicken edge -> Auto
                ushort rawTe = edgeIdx >= 0 ? (ushort)edgeIdx : (ushort)0xFFFF;
                unset &= rawTe == 0xFFFF;
                te |= (ulong)rawTe << (16 * k);
                tm |= (uint)mode << (8 * k);
            }
            node["tm"] = (int)tm;
            node["te"] = MeshCut.Te(unset ? ulong.MaxValue : te);

            if (!f.Modified && f.OriginalIndex >= 0 && !newIndexOfOrigFace.ContainsKey(f.OriginalIndex))
                newIndexOfOrigFace[f.OriginalIndex] = fi;

            outFaces.Add(node);
        }

        // Re-project rivets onto surviving faces
        if (rivetsNode != null && origRivets.Count > 0)
        {
            var outRivets = new JsonArray();
            foreach (var (rObj, origF, rp) in origRivets)
            {
                var clone = JsonNode.Parse(rObj.ToJsonString())!.AsObject();
                if (newIndexOfOrigFace.TryGetValue(origF, out int sameIdx))
                {
                    clone["face"] = sameIdx;
                    outRivets.Add(clone);
                    continue;
                }

                // Re-project onto closest surviving face
                int bestFace = -1;
                int bestOff = 0;
                Vector3 bestBc = new(1f / 3f, 1f / 3f, 1f / 3f);
                float bestDistSq = 1e-4f; // 10 mm max re-projection snap
                for (int fi = 0; fi < survivingFaces.Count; fi++)
                {
                    var sf = survivingFaces[fi];
                    for (int off = 0; off + 2 < sf.V.Count; off++)
                    {
                        var a = verts[sf.V[0]];
                        var b = verts[sf.V[1 + off]];
                        var c = verts[sf.V[2 + off]];
                        if (Barycentric(a, b, c, rp) is not { } bc) continue;
                        if (bc.X < -0.02f || bc.Y < -0.02f || bc.Z < -0.02f) continue;
                        var proj = a * bc.X + b * bc.Y + c * bc.Z;
                        float dSq = Vector3.DistanceSquared(rp, proj);
                        if (dSq < bestDistSq)
                        {
                            bestDistSq = dSq;
                            bestFace = fi;
                            bestOff = off;
                            var clamped = Vector3.Max(bc, Vector3.Zero);
                            float s = clamped.X + clamped.Y + clamped.Z;
                            bestBc = s > 1e-6f ? clamped / s : new Vector3(1f / 3f, 1f / 3f, 1f / 3f);
                        }
                    }
                }
                if (bestFace >= 0)
                {
                    clone["face"] = (JsonNode?)bestFace;
                    clone["offset"] = (JsonNode?)bestOff;
                    clone["barycentric"] = new JsonArray((JsonNode?)bestBc.X, (JsonNode?)bestBc.Y, (JsonNode?)bestBc.Z);
                    outRivets.Add(clone);
                }
            }
            rivetsNode["nodes"] = outRivets;
        }

        meshObj["vertices"] = outVerts;
        meshObj["edges"] = outEdges;
        meshObj["edgeFlags"] = outFlags;
        meshObj["faces"] = outFaces;

        return stats;
    }

    static bool RetessellatePolygon(
        IReadOnlyList<Vector3> verts,
        FaceRec source,
        List<int> polyV,
        List<int> polyT,
        List<byte> polyTm,
        List<int> polyTe,
        List<FaceRec> output)
    {
        if (polyV.Count < 3) return false;
        if (polyV.Count == 3 || polyV.Count == 4)
        {
            if (!FaceValid(verts, polyV)) return false;
            var f = new FaceRec
            {
                OriginalIndex = -1,
                Template = source.Template,
                Active = true,
                Modified = true,
            };
            f.V.AddRange(polyV); f.T.AddRange(polyT); f.Tm.AddRange(polyTm); f.TeOther.AddRange(polyTe);
            output.Add(f);
            return true;
        }

        // Fan / ear-clip polygon with > 4 corners into valid non-ZeroNormal triangles (using a non-collinear fan pivot)
        int pivot = -1;
        for (int p = 0; p < polyV.Count; p++)
        {
            bool allGood = true;
            int validCount = 0;
            for (int k = 1; k + 1 < polyV.Count; k++)
            {
                int i0 = polyV[p];
                int i1 = polyV[(p + k) % polyV.Count];
                int i2 = polyV[(p + k + 1) % polyV.Count];
                if (TriValid(verts, i0, i1, i2)) validCount++;
                else
                {
                    // Collinear triple along the split edge is fine to skip only if area is 0
                    float area = Vector3.Cross(verts[i1] - verts[i0], verts[i2] - verts[i0]).Length() * 0.5f;
                    if (area >= 1e-6f) { allGood = false; break; }
                }
            }
            if (allGood && validCount > 0) { pivot = p; break; }
        }
        if (pivot < 0) return false;

        int produced = 0;
        for (int k = 1; k + 1 < polyV.Count; k++)
        {
            int a = pivot;
            int b = (pivot + k) % polyV.Count;
            int c = (pivot + k + 1) % polyV.Count;
            if (!TriValid(verts, polyV[a], polyV[b], polyV[c])) continue;
            var f = new FaceRec
            {
                OriginalIndex = -1,
                Template = source.Template,
                Active = true,
                Modified = true,
            };
            f.V.Add(polyV[a]); f.V.Add(polyV[b]); f.V.Add(polyV[c]);
            f.T.Add(polyT[a]); f.T.Add(polyT[b]); f.T.Add(polyT[c]);
            f.Tm.Add(polyTm[a] == 4 ? (byte)1 : polyTm[a]);
            f.Tm.Add(polyTm[b] == 4 ? (byte)1 : polyTm[b]);
            f.Tm.Add(polyTm[c] == 4 ? (byte)1 : polyTm[c]);
            f.TeOther.Add(-1); f.TeOther.Add(-1); f.TeOther.Add(-1);
            output.Add(f);
            produced++;
        }
        return produced > 0;
    }

    static void RotateFace(FaceRec f, int shift)
    {
        int n = f.V.Count;
        var v = new List<int>(n);
        var t = new List<int>(n);
        var tm = new List<byte>(n);
        var te = new List<int>(n);
        for (int i = 0; i < n; i++)
        {
            int s = (i + shift) % n;
            v.Add(f.V[s]); t.Add(f.T[s]); tm.Add(f.Tm[s]); te.Add(f.TeOther[s]);
        }
        f.V = v; f.T = t; f.Tm = tm; f.TeOther = te;
    }

    static FaceRec SubTri(FaceRec src, int i0, int i1, int i2)
    {
        var f = new FaceRec { OriginalIndex = -1, Template = src.Template, Active = true, Modified = true };
        f.V.Add(src.V[i0]); f.V.Add(src.V[i1]); f.V.Add(src.V[i2]);
        f.T.Add(src.T[i0]); f.T.Add(src.T[i1]); f.T.Add(src.T[i2]);
        f.Tm.Add(src.Tm[i0] == 4 ? (byte)1 : src.Tm[i0]);
        f.Tm.Add(src.Tm[i1] == 4 ? (byte)1 : src.Tm[i1]);
        f.Tm.Add(src.Tm[i2] == 4 ? (byte)1 : src.Tm[i2]);
        f.TeOther.Add(src.TeOther[i0]); f.TeOther.Add(src.TeOther[i1]); f.TeOther.Add(src.TeOther[i2]);
        return f;
    }

    static float MinQuadCornerAngleDeg(IReadOnlyList<Vector3> verts, int[] qv, Vector3 faceNormal)
    {
        float minDeg = 180f;
        for (int i = 0; i < 4; i++)
        {
            var prev = verts[qv[(i + 3) % 4]];
            var cur = verts[qv[i]];
            var next = verts[qv[(i + 1) % 4]];
            var e1 = prev - cur;
            var e2 = next - cur;
            float l1 = e1.Length(), l2 = e2.Length();
            if (l1 < 1e-7f || l2 < 1e-7f) return 0f;
            var u1 = e1 / l1;
            var u2 = e2 / l2;
            // Must turn consistently with faceNormal (strictly convex)
            if (Vector3.Dot(Vector3.Cross(u2, u1), faceNormal) <= 0f) return 0f;
            float cos = Math.Clamp(Vector3.Dot(u1, u2), -1f, 1f);
            float deg = MathF.Acos(cos) * (180f / MathF.PI);
            if (deg < minDeg) minDeg = deg;
        }
        return minDeg;
    }
}

/// Pure `System.Numerics` + `System.Text.Json.Nodes` fitted cutter box calculator for 1-click Mantlet / Hatch cutouts.
public static class PartCutterBoxMath
{
    public sealed record FittedCutterSpec(
        Vector3 CenterWorld,
        Vector3 AxisU,
        Vector3 AxisN,
        Vector3 AxisV,
        float HalfWidthU,
        float HalfHeightV,
        float MinN,
        float MaxN,
        float PlateThicknessMm,
        bool CenterlineSymmetric);

    /// Computes a plate-aligned fitted cutter box for a mounted part (e.g. Mantlet, Hatch, Vision Port, Cupola)
    /// with gun-barrel slab clamping so long barrels never bloat the cutout dimensions.
    public static FittedCutterSpec ComputeFittedBox(
        IReadOnlyList<Vector3> partWorldPoints,
        Vector3 platePointWorld,
        Vector3 plateNormalWorld,
        Vector3 vehicleUpHint,
        float clearanceMeters = 0.005f,
        float recessDepthMeters = 0.15f,
        float exteriorOvershootMeters = 0.025f,
        float barrelSlabFrontMeters = 0.06f,
        float plateThicknessMm = 20f)
    {
        Vector3 axisN = plateNormalWorld.LengthSquared() > 1e-10f
            ? Vector3.Normalize(plateNormalWorld)
            : Vector3.UnitZ;

        Vector3 up = vehicleUpHint.LengthSquared() > 1e-10f
            ? Vector3.Normalize(vehicleUpHint)
            : Vector3.UnitY;

        // AxisU = horizontal across plate; fallback to UnitX if plate is nearly horizontal (roof/belly)
        Vector3 axisU = Vector3.Cross(up, axisN);
        if (axisU.LengthSquared() < 1e-4f)
            axisU = Vector3.Cross(Vector3.UnitZ, axisN);
        if (axisU.LengthSquared() < 1e-4f)
            axisU = Vector3.Cross(Vector3.UnitX, axisN);
        axisU = Vector3.Normalize(axisU);

        // AxisV = up-slope tangent completing right-handed frame (AxisU x AxisN -> flip so det(U, N, V) = +1)
        Vector3 axisV = Vector3.Normalize(Vector3.Cross(axisN, axisU));
        if (Vector3.Dot(axisV, up) < 0f && MathF.Abs(Vector3.Dot(axisN, up)) < 0.95f)
        {
            axisU = -axisU;
            axisV = -axisV;
        }

        float minSlabN = -MathF.Max(0.03f, recessDepthMeters) - 0.05f;
        float maxSlabN = MathF.Max(0.01f, barrelSlabFrontMeters);

        // Filter points within the plate slab to ignore 4 m protruding gun barrels
        var slabPts = new List<(float U, float V)>();
        var allPts = new List<(float U, float V)>();
        if (partWorldPoints != null)
        {
            foreach (var p in partWorldPoints)
            {
                var rel = p - platePointWorld;
                float u = Vector3.Dot(rel, axisU);
                float n = Vector3.Dot(rel, axisN);
                float v = Vector3.Dot(rel, axisV);
                allPts.Add((u, v));
                if (n >= minSlabN && n <= maxSlabN)
                    slabPts.Add((u, v));
            }
        }

        bool useSlab = false;
        if (slabPts.Count >= 4)
        {
            float suMin = float.MaxValue, suMax = float.MinValue;
            float svMin = float.MaxValue, svMax = float.MinValue;
            foreach (var (u, v) in slabPts)
            {
                if (u < suMin) suMin = u; if (u > suMax) suMax = u;
                if (v < svMin) svMin = v; if (v > svMax) svMax = v;
            }
            if ((suMax - suMin) >= 0.02f && (svMax - svMin) >= 0.02f)
                useSlab = true;
        }

        var chosen = useSlab ? slabPts : allPts;
        float uMin = -0.15f, uMax = 0.15f, vMin = -0.15f, vMax = 0.15f;
        if (chosen.Count > 0)
        {
            uMin = float.MaxValue; uMax = float.MinValue;
            vMin = float.MaxValue; vMax = float.MinValue;
            foreach (var (u, v) in chosen)
            {
                if (u < uMin) uMin = u; if (u > uMax) uMax = u;
                if (v < vMin) vMin = v; if (v > vMax) vMax = v;
            }
        }

        float pad = MathF.Max(0f, clearanceMeters);
        float uMid = 0.5f * (uMin + uMax);
        float vMid = 0.5f * (vMin + vMax);
        float halfU = MathF.Max(0.02f, 0.5f * (uMax - uMin) + pad);
        float halfV = MathF.Max(0.02f, 0.5f * (vMax - vMin) + pad);

        float maxN = MathF.Max(0.020f, exteriorOvershootMeters);
        float minN = -MathF.Max(0.03f, recessDepthMeters);

        Vector3 centerWorld = platePointWorld + axisU * uMid + axisV * vMid;
        bool centerline = MathF.Abs(centerWorld.X) < 0.003f;

        return new FittedCutterSpec(
            CenterWorld: centerWorld,
            AxisU: axisU,
            AxisN: axisN,
            AxisV: axisV,
            HalfWidthU: halfU,
            HalfHeightV: halfV,
            MinN: minN,
            MaxN: maxN,
            PlateThicknessMm: Math.Clamp(plateThicknessMm, 1f, 500f),
            CenterlineSymmetric: centerline);
    }

    /// Builds a valid closed 8-vertex, 6-quad outward-winding Sprocket `meshData` JSON object for `spec`.
    public static JsonObject BuildClosedBoxMeshData(FittedCutterSpec spec, Matrix4x4 worldToAddonLocal)
    {
        Vector3 C = spec.CenterWorld;
        Vector3 U = spec.AxisU * spec.HalfWidthU;
        Vector3 V = spec.AxisV * spec.HalfHeightV;
        Vector3 Nmin = spec.AxisN * spec.MinN;
        Vector3 Nmax = spec.AxisN * spec.MaxN;

        // 8 corners: 0..3 on MinN (recess floor), 4..7 on MaxN (exterior overshoot cap)
        var worldCorners = new[]
        {
            C - U - V + Nmin, // 0
            C + U - V + Nmin, // 1
            C + U + V + Nmin, // 2
            C - U + V + Nmin, // 3
            C - U - V + Nmax, // 4
            C + U - V + Nmax, // 5
            C + U + V + Nmax, // 6
            C - U + V + Nmax, // 7
        };

        var localVerts = new Vector3[8];
        for (int i = 0; i < 8; i++)
            localVerts[i] = Vector3.Transform(worldCorners[i], worldToAddonLocal);

        // Verify signed volume orientation in local space (invert winding if worldToAddonLocal has negative determinant)
        var quads = new[]
        {
            new[] { 0, 3, 2, 1 }, // -N (floor)
            new[] { 4, 5, 6, 7 }, // +N (exterior cap)
            new[] { 0, 1, 5, 4 }, // -V (bottom wall)
            new[] { 2, 3, 7, 6 }, // +V (top wall)
            new[] { 0, 4, 7, 3 }, // -U (left wall)
            new[] { 1, 2, 6, 5 }, // +U (right wall)
        };

        double signedVol = 0;
        foreach (var q in quads)
        {
            Vector3 a = localVerts[q[0]], b = localVerts[q[1]], c = localVerts[q[2]], d = localVerts[q[3]];
            signedVol += Vector3.Dot(a, Vector3.Cross(b, c)) + Vector3.Dot(a, Vector3.Cross(c, d));
        }
        if (signedVol < 0)
        {
            for (int i = 0; i < quads.Length; i++)
                Array.Reverse(quads[i]);
        }

        var vertsArr = new JsonArray();
        for (int i = 0; i < 8; i++)
        {
            vertsArr.Add((JsonNode?)localVerts[i].X);
            vertsArr.Add((JsonNode?)localVerts[i].Y);
            vertsArr.Add((JsonNode?)localVerts[i].Z);
        }

        var edgesArr = new JsonArray();
        var flagsArr = new JsonArray();
        var seenEdges = new HashSet<(int, int)>();
        foreach (var q in quads)
        {
            for (int k = 0; k < 4; k++)
            {
                int a = q[k], b = q[(k + 1) % 4];
                var key = a < b ? (a, b) : (b, a);
                if (seenEdges.Add(key))
                {
                    edgesArr.Add((JsonNode?)key.Item1);
                    edgesArr.Add((JsonNode?)key.Item2);
                    flagsArr.Add((JsonNode?)0);
                }
            }
        }

        int thick = Math.Clamp((int)MathF.Round(spec.PlateThicknessMm), 1, 500);
        var facesArr = new JsonArray();
        foreach (var q in quads)
        {
            facesArr.Add(new JsonObject
            {
                ["v"] = new JsonArray((JsonNode?)q[0], (JsonNode?)q[1], (JsonNode?)q[2], (JsonNode?)q[3]),
                ["t"] = new JsonArray((JsonNode?)thick, (JsonNode?)thick, (JsonNode?)thick, (JsonNode?)thick),
                ["tm"] = (JsonNode?)0x01010101,
                ["te"] = (JsonNode?)0,
            });
        }

        return new JsonObject
        {
            ["smoothAngle"] = 35f,
            ["mesh"] = new JsonObject
            {
                ["vertices"] = vertsArr,
                ["edges"] = edgesArr,
                ["edgeFlags"] = flagsArr,
                ["faces"] = facesArr,
            },
            ["rivets"] = new JsonObject
            {
                ["nodes"] = new JsonArray(),
            },
        };
    }
}
