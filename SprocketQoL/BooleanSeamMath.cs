using System.Numerics;

namespace SprocketQoL;

/// Pure geometry math for Cast & Boolean 2.0:
/// - 0.05 mm spatial-hashed seam segment matching (survives EditMesh half-edge re-indexing)
/// - Manifold-safe micro-sliver edge collapse along welded Boolean Union seams
/// No UnityEngine dependency so it runs offline in SprocketQoL.Tests.
public static class BooleanSeamMath
{
    public enum CastWeldProfile { CastFillet = 0, Chamfer = 1, WeldBead = 2 }

    /// Spatial hash cell size for seam endpoint quantization: 0.05 mm (5e-5 m).
    public const float SpatialCellMeters = 5e-5f;

    /// Quantizes a 3D point onto a spatial hash grid of `cellMeters` (default 0.05 mm).
    public static (long X, long Y, long Z) Quantize(Vector3 p, float cellMeters = SpatialCellMeters)
    {
        float inv = 1f / Math.Max(cellMeters, 1e-7f);
        return ((long)MathF.Round(p.X * inv), (long)MathF.Round(p.Y * inv), (long)MathF.Round(p.Z * inv));
    }

    /// Canonical order-independent quantized segment key for a 3D edge.
    public static ((long X, long Y, long Z) Lo, (long X, long Y, long Z) Hi) SegmentKey(
        Vector3 a, Vector3 b, float cellMeters = SpatialCellMeters)
    {
        var qa = Quantize(a, cellMeters);
        var qb = Quantize(b, cellMeters);
        return CompareKey(qa, qb) <= 0 ? (qa, qb) : (qb, qa);
    }

    static int CompareKey((long X, long Y, long Z) a, (long X, long Y, long Z) b)
    {
        int c = a.X.CompareTo(b.X);
        if (c != 0) return c;
        c = a.Y.CompareTo(b.Y);
        return c != 0 ? c : a.Z.CompareTo(b.Z);
    }

    /// Matches mesh edges against recorded union seam segments in local space using spatial hashing
    /// (with 3x3x3 neighbor lookup so points near cell boundaries never miss).
    /// Returns sorted, deduplicated indices into `meshEdges`.
    public static List<int> MatchSeamEdges(
        IReadOnlyList<Vector3> meshVerts,
        IReadOnlyList<(int A, int B)> meshEdges,
        IReadOnlyList<(Vector3 A, Vector3 B)> recordedSeamSegments,
        float toleranceMeters = 0.0005f)
    {
        var matched = new List<int>();
        if (meshVerts.Count == 0 || meshEdges.Count == 0 || recordedSeamSegments.Count == 0)
            return matched;

        float tol = Math.Max(toleranceMeters, 1e-6f);
        float tolSq = tol * tol;
        float cell = Math.Max(SpatialCellMeters, tol);

        // Index recorded segments by their quantized midpoint so a 3x3x3 cell lookup
        // is guaranteed to find every candidate whose endpoints are within `tol`.
        var grid = new Dictionary<(long, long, long), List<int>>();
        for (int i = 0; i < recordedSeamSegments.Count; i++)
        {
            var (ra, rb) = recordedSeamSegments[i];
            if (!IsFinite(ra) || !IsFinite(rb) || Vector3.DistanceSquared(ra, rb) < 1e-14f) continue;
            var midKey = Quantize((ra + rb) * 0.5f, cell);
            if (!grid.TryGetValue(midKey, out var bucket))
                grid[midKey] = bucket = new List<int>();
            bucket.Add(i);
        }

        if (grid.Count == 0) return matched;

        for (int e = 0; e < meshEdges.Count; e++)
        {
            var (ia, ib) = meshEdges[e];
            if ((uint)ia >= (uint)meshVerts.Count || (uint)ib >= (uint)meshVerts.Count || ia == ib) continue;
            var ma = meshVerts[ia];
            var mb = meshVerts[ib];
            if (!IsFinite(ma) || !IsFinite(mb)) continue;

            var (cx, cy, cz) = Quantize((ma + mb) * 0.5f, cell);
            bool found = false;
            for (int dx = -1; dx <= 1 && !found; dx++)
                for (int dy = -1; dy <= 1 && !found; dy++)
                    for (int dz = -1; dz <= 1 && !found; dz++)
                    {
                        if (!grid.TryGetValue((cx + dx, cy + dy, cz + dz), out var bucket)) continue;
                        for (int k = 0; k < bucket.Count; k++)
                        {
                            var (ra, rb) = recordedSeamSegments[bucket[k]];
                            if ((Vector3.DistanceSquared(ma, ra) <= tolSq && Vector3.DistanceSquared(mb, rb) <= tolSq) ||
                                (Vector3.DistanceSquared(ma, rb) <= tolSq && Vector3.DistanceSquared(mb, ra) <= tolSq))
                            {
                                found = true;
                                break;
                            }
                        }
                    }

            if (found) matched.Add(e);
        }

        return matched;
    }

    /// Manifold-safe collapse of tiny intersection micro-sliver edges along the union seam.
    /// Only collapses an edge (u, v) shorter than `maxEdgeMeters` when:
    /// 1) No surviving incident face flips normal or becomes degenerate (zero-area).
    /// 2) No non-manifold edge (> 2 incident faces or duplicate directed half-edge) is created.
    /// 3) All resulting faces remain valid polygons with >= 3 distinct vertices.
    /// Mutates `verts`, `faces`, and `seamEdges` in place and returns the number of collapsed edges.
    public static int CollapseSeamSlivers(
        List<Vector3> verts,
        List<int[]> faces,
        HashSet<(int, int)> seamEdges,
        float maxEdgeMeters = 0.003f)
        => CollapseSeamSlivers(verts, faces, seamEdges, maxEdgeMeters, faceOrigin: null);

    /// Overload that also maintains a parallel `faceOrigin` list (original face index per surviving face)
    /// so callers like `AddonEdits.PlanUnion` can preserve per-face armour thickness and metadata.
    public static int CollapseSeamSlivers(
        List<Vector3> verts,
        List<int[]> faces,
        HashSet<(int, int)> seamEdges,
        float maxEdgeMeters,
        List<int>? faceOrigin)
    {
        if (maxEdgeMeters <= 0f || verts.Count == 0 || faces.Count == 0 || seamEdges.Count == 0)
            return 0;

        float maxLenSq = maxEdgeMeters * maxEdgeMeters;

        // Normalize seamEdges to canonical (min, max) pairs.
        var normalizedSeam = new HashSet<(int, int)>();
        foreach (var (a, b) in seamEdges)
            if (a != b && (uint)a < (uint)verts.Count && (uint)b < (uint)verts.Count)
                normalizedSeam.Add(Canon(a, b));
        seamEdges.Clear();
        seamEdges.UnionWith(normalizedSeam);

        int collapsed = 0;
        // Bounded iterative shortest-first collapse pass.
        for (int pass = 0; pass < 64; pass++)
        {
            var candidates = new List<((int U, int V) Edge, float LenSq)>();
            foreach (var e in seamEdges)
            {
                if ((uint)e.Item1 >= (uint)verts.Count || (uint)e.Item2 >= (uint)verts.Count || e.Item1 == e.Item2)
                    continue;
                float d2 = Vector3.DistanceSquared(verts[e.Item1], verts[e.Item2]);
                if (d2 <= maxLenSq)
                    candidates.Add((e, d2));
            }
            if (candidates.Count == 0) break;

            candidates.Sort((a, b) => a.LenSq.CompareTo(b.LenSq));
            int collapsedThisPass = 0;

            foreach (var ((u, v), _) in candidates)
            {
                if (!seamEdges.Contains((u, v))) continue;
                if (Vector3.DistanceSquared(verts[u], verts[v]) > maxLenSq) continue;

                if (TryCollapseEdge(verts, faces, faceOrigin, seamEdges, u, v))
                {
                    collapsed++;
                    collapsedThisPass++;
                }
            }

            if (collapsedThisPass == 0) break;
        }

        if (collapsed > 0)
            CompactVertices(verts, faces, seamEdges);

        return collapsed;
    }

    static bool TryCollapseEdge(
        List<Vector3> verts,
        List<int[]> faces,
        List<int>? faceOrigin,
        HashSet<(int, int)> seamEdges,
        int u,
        int v)
    {
        // Collect all faces incident to u or v.
        var affected = new List<int>();
        var neighborsU = new HashSet<int>();
        var neighborsV = new HashSet<int>();
        var sharedTriangleThirds = new HashSet<int>();

        for (int f = 0; f < faces.Count; f++)
        {
            var poly = faces[f];
            bool hasU = false, hasV = false;
            for (int k = 0; k < poly.Length; k++)
            {
                if (poly[k] == u) hasU = true;
                else if (poly[k] == v) hasV = true;
            }
            if (!hasU && !hasV) continue;

            affected.Add(f);
            for (int k = 0; k < poly.Length; k++)
            {
                int a = poly[k], b = poly[(k + 1) % poly.Length];
                if (a == u) neighborsU.Add(b);
                if (b == u) neighborsU.Add(a);
                if (a == v) neighborsV.Add(b);
                if (b == v) neighborsV.Add(a);
            }

            if (hasU && hasV)
            {
                if (poly.Length == 3)
                {
                    for (int k = 0; k < 3; k++)
                        if (poly[k] != u && poly[k] != v) sharedTriangleThirds.Add(poly[k]);
                }
                else
                {
                    // For a quad/n-gon, u and v must be adjacent on the boundary; collapsing across a diagonal pinches the face.
                    bool adjacent = false;
                    for (int k = 0; k < poly.Length; k++)
                    {
                        int a = poly[k], b = poly[(k + 1) % poly.Length];
                        if ((a == u && b == v) || (a == v && b == u)) { adjacent = true; break; }
                    }
                    if (!adjacent) return false;
                }
            }
        }

        if (affected.Count == 0) return false;

        // Link condition: every common neighbor of u and v must be the opposite vertex of a removed shared triangle;
        // otherwise collapsing (u, v) merges two distinct edges into a non-manifold fin/pinch.
        foreach (int w in neighborsU)
            if (w != v && neighborsV.Contains(w) && !sharedTriangleThirds.Contains(w))
                return false;

        var mid = (verts[u] + verts[v]) * 0.5f;
        if (!IsFinite(mid)) return false;

        // Simulate resulting faces and validate normals & polygon integrity.
        var updates = new List<(int FaceIdx, int[]? NextPoly)>(affected.Count);
        var affectedSet = new HashSet<int>(affected);

        foreach (int f in affected)
        {
            var poly = faces[f];
            var next = CollapsePoly(poly, u, v);
            if (next == null) return false; // non-consecutive duplicate vertex (bowtie)

            if (next.Length < 3)
            {
                // Only triangles containing both u and v may collapse away.
                if (poly.Length != 3) return false;
                updates.Add((f, null));
                continue;
            }

            // Ensure surviving face does not flip normal or become degenerate.
            var oldN = FaceNormal(verts, poly);
            var newN = FaceNormalWithSubstitute(verts, next, u, mid);
            float newLenSq = newN.LengthSquared();
            if (newLenSq < 1e-14f) return false; // would create ZeroNormal face

            float oldLenSq = oldN.LengthSquared();
            if (oldLenSq >= 1e-14f)
            {
                float dot = Vector3.Dot(oldN, newN) / MathF.Sqrt(oldLenSq * newLenSq);
                if (dot < 0.2f) return false; // normal flipped or severely twisted
            }

            updates.Add((f, next));
        }

        // Verify global manifold edge counts for all edges touched by the neighborhood.
        var undirectedCount = new Dictionary<(int, int), int>();
        var directedSet = new HashSet<(int, int)>();
        var neighborhoodVerts = new HashSet<int>(neighborsU);
        neighborhoodVerts.UnionWith(neighborsV);
        neighborhoodVerts.Add(u);
        neighborhoodVerts.Add(v);

        // Count edges from unaffected faces that touch any neighborhood vertex.
        for (int f = 0; f < faces.Count; f++)
        {
            if (affectedSet.Contains(f)) continue;
            var poly = faces[f];
            bool touches = false;
            for (int k = 0; k < poly.Length; k++)
                if (neighborhoodVerts.Contains(poly[k])) { touches = true; break; }
            if (!touches) continue;

            for (int k = 0; k < poly.Length; k++)
            {
                int a = poly[k], b = poly[(k + 1) % poly.Length];
                var key = Canon(a, b);
                undirectedCount[key] = undirectedCount.GetValueOrDefault(key) + 1;
                directedSet.Add((a, b));
            }
        }

        // Add edges from surviving updated faces and reject if any edge becomes non-manifold (> 2 faces)
        // or duplicates a directed half-edge (fold-over).
        foreach (var (_, next) in updates)
        {
            if (next == null) continue;
            for (int k = 0; k < next.Length; k++)
            {
                int a = next[k], b = next[(k + 1) % next.Length];
                if (!directedSet.Add((a, b))) return false;
                var key = Canon(a, b);
                int c = undirectedCount.GetValueOrDefault(key) + 1;
                if (c > 2) return false;
                undirectedCount[key] = c;
            }
        }

        // Commit collapse: merge v into u at mid.
        verts[u] = mid;
        var toRemove = new List<int>();
        foreach (var (fIdx, next) in updates)
        {
            if (next == null) toRemove.Add(fIdx);
            else faces[fIdx] = next;
        }

        // Remove collapsed triangles in descending index order.
        toRemove.Sort();
        for (int i = toRemove.Count - 1; i >= 0; i--)
        {
            int idx = toRemove[i];
            faces.RemoveAt(idx);
            faceOrigin?.RemoveAt(idx);
        }

        // Remap seamEdges: v -> u, drop degenerate (u, u).
        var updatedSeam = new HashSet<(int, int)>(seamEdges.Count);
        foreach (var (a, b) in seamEdges)
        {
            int na = a == v ? u : a;
            int nb = b == v ? u : b;
            if (na != nb) updatedSeam.Add(Canon(na, nb));
        }
        seamEdges.Clear();
        seamEdges.UnionWith(updatedSeam);
        return true;
    }

    static int[]? CollapsePoly(int[] poly, int u, int v)
    {
        var list = new List<int>(poly.Length);
        for (int k = 0; k < poly.Length; k++)
        {
            int cur = poly[k] == v ? u : poly[k];
            if (list.Count == 0 || list[^1] != cur)
                list.Add(cur);
        }
        if (list.Count > 1 && list[0] == list[^1])
            list.RemoveAt(list.Count - 1);

        // Reject if any vertex appears more than once (bowtie / pinched polygon).
        for (int i = 0; i < list.Count; i++)
            for (int j = i + 1; j < list.Count; j++)
                if (list[i] == list[j]) return null;

        return list.ToArray();
    }

    static void CompactVertices(List<Vector3> verts, List<int[]> faces, HashSet<(int, int)> seamEdges)
    {
        var used = new bool[verts.Count];
        foreach (var f in faces)
            for (int k = 0; k < f.Length; k++)
                used[f[k]] = true;

        var remap = new int[verts.Count];
        Array.Fill(remap, -1);
        var nextVerts = new List<Vector3>(verts.Count);
        for (int i = 0; i < verts.Count; i++)
        {
            if (!used[i]) continue;
            remap[i] = nextVerts.Count;
            nextVerts.Add(verts[i]);
        }

        if (nextVerts.Count == verts.Count) return;

        verts.Clear();
        verts.AddRange(nextVerts);

        for (int f = 0; f < faces.Count; f++)
        {
            var poly = faces[f];
            for (int k = 0; k < poly.Length; k++)
                poly[k] = remap[poly[k]];
        }

        var nextSeam = new HashSet<(int, int)>(seamEdges.Count);
        foreach (var (a, b) in seamEdges)
        {
            int na = remap[a], nb = remap[b];
            if (na >= 0 && nb >= 0 && na != nb)
                nextSeam.Add(Canon(na, nb));
        }
        seamEdges.Clear();
        seamEdges.UnionWith(nextSeam);
    }

    static Vector3 FaceNormal(IReadOnlyList<Vector3> verts, int[] poly)
    {
        var n = Vector3.Zero;
        for (int k = 0; k < poly.Length; k++)
        {
            var a = verts[poly[k]];
            var b = verts[poly[(k + 1) % poly.Length]];
            n.X += (a.Y - b.Y) * (a.Z + b.Z);
            n.Y += (a.Z - b.Z) * (a.X + b.X);
            n.Z += (a.X - b.X) * (a.Y + b.Y);
        }
        return n * 0.5f;
    }

    static Vector3 FaceNormalWithSubstitute(IReadOnlyList<Vector3> verts, int[] poly, int subIdx, Vector3 subPos)
    {
        var n = Vector3.Zero;
        for (int k = 0; k < poly.Length; k++)
        {
            int ia = poly[k], ib = poly[(k + 1) % poly.Length];
            var a = ia == subIdx ? subPos : verts[ia];
            var b = ib == subIdx ? subPos : verts[ib];
            n.X += (a.Y - b.Y) * (a.Z + b.Z);
            n.Y += (a.Z - b.Z) * (a.X + b.X);
            n.Z += (a.X - b.X) * (a.Y + b.Y);
        }
        return n * 0.5f;
    }

    /// Before vertex-to-vertex Weld, finds any vertex from Side A (< firstAddonVert) lying within `tol` of the
    /// interior of an edge on Side B (>= firstAddonVert), and vice versa. Splits those edges in place and
    /// retessellates any resulting 5+-corner polygon into valid Sprocket 3-4 corner faces (preserving faceOrigin).
    /// Uses tight seam-AABB filtering + direct scan (<= 256 candidates) or 5 cm grid with 1D Amanatides-Woo DDA
    /// (zero O(dx*dy*dz) 3D voxel explosions on multi-meter diagonal armour edges!).
    public static int StitchSeamTJunctions(
        List<Vector3> verts,
        List<int[]> faces,
        List<int> faceOrigin,
        int targetFaceCount,
        int firstAddonVert,
        float tol = 3e-4f)
    {
        if (verts.Count == 0 || faces.Count == 0 || firstAddonVert <= 0 || firstAddonVert >= verts.Count)
            return 0;

        float tolSq = tol * tol;

        // Pre-stitch non-planar quad seam snap: on curved turrets, non-planar quad flattening in PlanCut can leave
        // Side B's open cut-rim vertices 0.5–6 mm off Side A's open cut-rim vertices/edges. Snap Side B's open
        // boundary vertices onto Side A's matching open boundary vertices (<= 8 mm) or edges (<= 6 mm) before
        // T-junction splitting so zero hanging slivers or inverted strips are created!
        int snapped = SnapOpenSeamBoundary(verts, faces, targetFaceCount, firstAddonVert, vertSnapTol: 0.008f, edgeSnapTol: 0.006f);

        // 1. Compute tight AABBs of Side A (< firstAddonVert) and Side B (>= firstAddonVert) used vertices.
        var minA = new Vector3(float.MaxValue); var maxA = new Vector3(float.MinValue);
        var minB = new Vector3(float.MaxValue); var maxB = new Vector3(float.MinValue);
        var usedA = new HashSet<int>();
        var usedB = new HashSet<int>();
        for (int f = 0; f < faces.Count; f++)
        {
            bool sideA = f < targetFaceCount;
            var poly = faces[f];
            for (int k = 0; k < poly.Length; k++)
            {
                int v = poly[k];
                if (sideA && v < firstAddonVert && usedA.Add(v))
                {
                    var p = verts[v];
                    minA = Vector3.Min(minA, p); maxA = Vector3.Max(maxA, p);
                }
                else if (!sideA && v >= firstAddonVert && usedB.Add(v))
                {
                    var p = verts[v];
                    minB = Vector3.Min(minB, p); maxB = Vector3.Max(maxB, p);
                }
            }
        }
        if (usedA.Count == 0 || usedB.Count == 0) return 0;

        var pad = new Vector3(tol);
        var seamMin = Vector3.Max(minA - pad, minB - pad);
        var seamMax = Vector3.Min(maxA + pad, maxB + pad);
        if (seamMin.X > seamMax.X || seamMin.Y > seamMax.Y || seamMin.Z > seamMax.Z)
            return 0;

        // 2. Collect ONLY vertices inside seamBox.
        var candA = new List<int>();
        foreach (int v in usedA)
        {
            var p = verts[v];
            if (p.X >= seamMin.X && p.X <= seamMax.X && p.Y >= seamMin.Y && p.Y <= seamMax.Y && p.Z >= seamMin.Z && p.Z <= seamMax.Z)
                candA.Add(v);
        }
        var candB = new List<int>();
        foreach (int v in usedB)
        {
            var p = verts[v];
            if (p.X >= seamMin.X && p.X <= seamMax.X && p.Y >= seamMin.Y && p.Y <= seamMax.Y && p.Z >= seamMin.Z && p.Z <= seamMax.Z)
                candB.Add(v);
        }
        if (candA.Count == 0 || candB.Count == 0) return 0;

        // 3. Build 5 cm spatial grids ONLY if a candidate list exceeds 256 vertices.
        const float GridCell = 0.05f;
        const float InvGridCell = 1f / GridCell;
        static (int, int, int) GridKey(Vector3 p) =>
            ((int)MathF.Floor(p.X * InvGridCell), (int)MathF.Floor(p.Y * InvGridCell), (int)MathF.Floor(p.Z * InvGridCell));

        Dictionary<(int, int, int), List<int>>? gridA = null;
        Dictionary<(int, int, int), List<int>>? gridB = null;
        if (candA.Count > 256)
        {
            gridA = new Dictionary<(int, int, int), List<int>>(candA.Count);
            foreach (int v in candA)
            {
                var k = GridKey(verts[v]);
                if (!gridA.TryGetValue(k, out var l)) gridA[k] = l = new List<int>(4);
                l.Add(v);
            }
        }
        if (candB.Count > 256)
        {
            gridB = new Dictionary<(int, int, int), List<int>>(candB.Count);
            foreach (int v in candB)
            {
                var k = GridKey(verts[v]);
                if (!gridB.TryGetValue(k, out var l)) gridB[k] = l = new List<int>(4);
                l.Add(v);
            }
        }

        int totalSplits = 0;
        var extraFaces = new List<(int[] Poly, int Origin)>();
        var seenCand = new HashSet<int>();
        var hits = new List<(int Vert, float T)>();

        void TestCandidate(int cand, int u, int w, Vector3 pu, Vector3 pw, Vector3 d, float lenSq,
                           float eMinX, float eMaxX, float eMinY, float eMaxY, float eMinZ, float eMaxZ)
        {
            if (cand == u || cand == w) return;
            var pc = verts[cand];
            if (pc.X < eMinX || pc.X > eMaxX || pc.Y < eMinY || pc.Y > eMaxY || pc.Z < eMinZ || pc.Z > eMaxZ)
                return;
            if (Vector3.DistanceSquared(pc, pu) <= tolSq || Vector3.DistanceSquared(pc, pw) <= tolSq)
                return;
            float t = Vector3.Dot(pc - pu, d) / lenSq;
            if (t <= 1e-4f || t >= 1f - 1e-4f) return;
            var proj = pu + d * t;
            if (Vector3.DistanceSquared(pc, proj) <= tolSq)
                hits.Add((cand, t));
        }

        void QueryGridDda(Dictionary<(int, int, int), List<int>> grid, int u, int w, Vector3 pu, Vector3 pw, Vector3 d, float lenSq,
                          float eMinX, float eMaxX, float eMinY, float eMaxY, float eMinZ, float eMaxZ)
        {
            seenCand.Clear();
            void VisitCell(int cx, int cy, int cz)
            {
                if (!grid.TryGetValue((cx, cy, cz), out var bucket)) return;
                for (int bi = 0; bi < bucket.Count; bi++)
                {
                    int cand = bucket[bi];
                    if (seenCand.Add(cand))
                        TestCandidate(cand, u, w, pu, pw, d, lenSq, eMinX, eMaxX, eMinY, eMaxY, eMinZ, eMaxZ);
                }
            }
            void VisitCellWithBoundaryNeighbors(int cx, int cy, int cz, Vector3 pt)
            {
                VisitCell(cx, cy, cz);
                float fx = pt.X - cx * GridCell;
                float fy = pt.Y - cy * GridCell;
                float fz = pt.Z - cz * GridCell;
                int dx = fx < tol ? -1 : (fx > GridCell - tol ? 1 : 0);
                int dy = fy < tol ? -1 : (fy > GridCell - tol ? 1 : 0);
                int dz = fz < tol ? -1 : (fz > GridCell - tol ? 1 : 0);
                if (dx != 0) VisitCell(cx + dx, cy, cz);
                if (dy != 0) VisitCell(cx, cy + dy, cz);
                if (dz != 0) VisitCell(cx, cy, cz + dz);
                if (dx != 0 && dy != 0) VisitCell(cx + dx, cy + dy, cz);
                if (dx != 0 && dz != 0) VisitCell(cx + dx, cy, cz + dz);
                if (dy != 0 && dz != 0) VisitCell(cx, cy + dy, cz + dz);
                if (dx != 0 && dy != 0 && dz != 0) VisitCell(cx + dx, cy + dy, cz + dz);
            }

            // 3D Amanatides-Woo DDA along 1D segment pu -> pw.
            int x = (int)MathF.Floor(pu.X * InvGridCell);
            int y = (int)MathF.Floor(pu.Y * InvGridCell);
            int z = (int)MathF.Floor(pu.Z * InvGridCell);
            int endX = (int)MathF.Floor(pw.X * InvGridCell);
            int endY = (int)MathF.Floor(pw.Y * InvGridCell);
            int endZ = (int)MathF.Floor(pw.Z * InvGridCell);

            int stepX = d.X > 0 ? 1 : (d.X < 0 ? -1 : 0);
            int stepY = d.Y > 0 ? 1 : (d.Y < 0 ? -1 : 0);
            int stepZ = d.Z > 0 ? 1 : (d.Z < 0 ? -1 : 0);

            float tDeltaX = stepX != 0 ? MathF.Abs(GridCell / d.X) : float.PositiveInfinity;
            float tDeltaY = stepY != 0 ? MathF.Abs(GridCell / d.Y) : float.PositiveInfinity;
            float tDeltaZ = stepZ != 0 ? MathF.Abs(GridCell / d.Z) : float.PositiveInfinity;

            float tMaxX = stepX != 0 ? (((x + (stepX > 0 ? 1 : 0)) * GridCell - pu.X) / d.X) : float.PositiveInfinity;
            float tMaxY = stepY != 0 ? (((y + (stepY > 0 ? 1 : 0)) * GridCell - pu.Y) / d.Y) : float.PositiveInfinity;
            float tMaxZ = stepZ != 0 ? (((z + (stepZ > 0 ? 1 : 0)) * GridCell - pu.Z) / d.Z) : float.PositiveInfinity;

            VisitCellWithBoundaryNeighbors(x, y, z, pu);
            int maxSteps = Math.Abs(endX - x) + Math.Abs(endY - y) + Math.Abs(endZ - z) + 4;
            for (int s = 0; s < maxSteps && (x != endX || y != endY || z != endZ); s++)
            {
                float tCur;
                if (tMaxX <= tMaxY && tMaxX <= tMaxZ) { tCur = tMaxX; x += stepX; tMaxX += tDeltaX; }
                else if (tMaxY <= tMaxZ) { tCur = tMaxY; y += stepY; tMaxY += tDeltaY; }
                else { tCur = tMaxZ; z += stepZ; tMaxZ += tDeltaZ; }
                if (tCur > 1f + 1e-4f) break;
                VisitCellWithBoundaryNeighbors(x, y, z, pu + d * Math.Clamp(tCur, 0f, 1f));
            }
            VisitCellWithBoundaryNeighbors(endX, endY, endZ, pw);
        }

        for (int f = 0; f < faces.Count; f++)
        {
            bool sideA = f < targetFaceCount;
            var otherCands = sideA ? candB : candA;
            var otherGrid = sideA ? gridB : gridA;
            var poly = faces[f];
            if (poly.Length < 3) continue;

            var grown = new List<int>(poly.Length + 4);
            bool modified = false;

            for (int k = 0; k < poly.Length; k++)
            {
                int u = poly[k], w = poly[(k + 1) % poly.Length];
                grown.Add(u);

                var pu = verts[u];
                var pw = verts[w];
                float eMinX = MathF.Min(pu.X, pw.X) - tol, eMaxX = MathF.Max(pu.X, pw.X) + tol;
                if (eMaxX < seamMin.X || eMinX > seamMax.X) continue;
                float eMinY = MathF.Min(pu.Y, pw.Y) - tol, eMaxY = MathF.Max(pu.Y, pw.Y) + tol;
                if (eMaxY < seamMin.Y || eMinY > seamMax.Y) continue;
                float eMinZ = MathF.Min(pu.Z, pw.Z) - tol, eMaxZ = MathF.Max(pu.Z, pw.Z) + tol;
                if (eMaxZ < seamMin.Z || eMinZ > seamMax.Z) continue;

                var d = pw - pu;
                float lenSq = d.LengthSquared();
                if (lenSq < tolSq * 4f) continue;

                hits.Clear();
                if (otherGrid == null)
                {
                    for (int ci = 0; ci < otherCands.Count; ci++)
                        TestCandidate(otherCands[ci], u, w, pu, pw, d, lenSq, eMinX, eMaxX, eMinY, eMaxY, eMinZ, eMaxZ);
                }
                else
                {
                    QueryGridDda(otherGrid, u, w, pu, pw, d, lenSq, eMinX, eMaxX, eMinY, eMaxY, eMinZ, eMaxZ);
                }

                if (hits.Count > 0)
                {
                    hits.Sort((a, b) => a.T.CompareTo(b.T));
                    foreach (var (cand, _) in hits)
                    {
                        if (!grown.Contains(cand) && cand != w)
                        {
                            grown.Add(cand);
                            totalSplits++;
                            modified = true;
                        }
                    }
                }
            }

            if (!modified) continue;

            if (grown.Count == 4)
            {
                // A 3-corner triangle whose edge was split produces a 4-gon with 3 collinear corners!
                // Sprocket computes face normals from consecutive corners, so a collinear quad renders pitch-black
                // (ZeroNormal). Split any collinear quad into 2 clean non-degenerate triangles instead!
                var splitQuad = SplitIfCollinearQuad(verts, grown);
                if (splitQuad.Count > 0)
                {
                    faces[f] = splitQuad[0];
                    int orig = f < faceOrigin.Count ? faceOrigin[f] : f;
                    for (int i = 1; i < splitQuad.Count; i++)
                        extraFaces.Add((splitQuad[i], orig));
                }
            }
            else if (grown.Count < 4)
            {
                faces[f] = grown.ToArray();
            }
            else
            {
                var splitPolys = RetessellatePolygon(verts, grown);
                if (splitPolys.Count > 0)
                {
                    faces[f] = splitPolys[0];
                    int orig = f < faceOrigin.Count ? faceOrigin[f] : f;
                    for (int i = 1; i < splitPolys.Count; i++)
                        extraFaces.Add((splitPolys[i], orig));
                }
            }
        }

        foreach (var (poly, orig) in extraFaces)
        {
            faces.Add(poly);
            faceOrigin.Add(orig);
        }
        return snapped + totalSplits;
    }

    static List<int[]> RetessellatePolygon(IReadOnlyList<Vector3> verts, List<int> poly)
    {
        var result = new List<int[]>();
        if (poly.Count < 3) return result;
        if (poly.Count <= 4) { result.Add(poly.ToArray()); return result; }

        var n = FaceNormal(verts, poly.ToArray());
        float nLen = n.Length();
        if (nLen < 1e-10f)
        {
            // Fallback fan from corner 0
            for (int k = 1; k + 1 < poly.Count; k++)
                if (!MeshPlans.ZeroNormal(verts[poly[0]], verts[poly[k]], verts[poly[k + 1]]))
                    result.Add(new[] { poly[0], poly[k], poly[k + 1] });
            return result;
        }
        n /= nLen;

        // Ear clipping with collinear-vertex awareness (T-junction splits lie on straight edges!).
        var rest = new List<int>(poly);
        int guard = rest.Count * 4;
        while (rest.Count > 4 && guard-- > 0)
        {
            int bestEar = -1;
            float bestArea = 0f;
            for (int i = 0; i < rest.Count; i++)
            {
                int prev = rest[(i - 1 + rest.Count) % rest.Count];
                int cur = rest[i];
                int next = rest[(i + 1) % rest.Count];
                var a = verts[prev];
                var b = verts[cur];
                var c = verts[next];
                var cross = Vector3.Cross(b - a, c - a);
                float signedArea = Vector3.Dot(cross, n);
                if (signedArea <= 1e-8f || MeshPlans.ZeroNormal(a, b, c)) continue;

                // Ensure no other vertex of `rest` lies strictly inside triangle (a, b, c).
                bool blocked = false;
                for (int k = 0; k < rest.Count; k++)
                {
                    int vk = rest[k];
                    if (vk == prev || vk == cur || vk == next) continue;
                    var x = verts[vk];
                    if (Vector3.Dot(Vector3.Cross(b - a, x - a), n) > 1e-7f &&
                        Vector3.Dot(Vector3.Cross(c - b, x - b), n) > 1e-7f &&
                        Vector3.Dot(Vector3.Cross(a - c, x - c), n) > 1e-7f)
                    {
                        blocked = true;
                        break;
                    }
                }
                if (blocked) continue;
                if (signedArea > bestArea) { bestArea = signedArea; bestEar = i; }
            }

            if (bestEar < 0) break;
            int p = rest[(bestEar - 1 + rest.Count) % rest.Count];
            int q = rest[bestEar];
            int r = rest[(bestEar + 1) % rest.Count];
            result.Add(new[] { p, q, r });
            rest.RemoveAt(bestEar);
        }

        if (rest.Count == 4)
        {
            result.AddRange(SplitIfCollinearQuad(verts, rest));
        }
        else if (rest.Count == 3)
        {
            if (!MeshPlans.ZeroNormal(verts[rest[0]], verts[rest[1]], verts[rest[2]]))
                result.Add(rest.ToArray());
        }
        else if (rest.Count > 4)
        {
            // Fallback fan for remaining polygon
            for (int k = 1; k + 1 < rest.Count; k++)
                if (!MeshPlans.ZeroNormal(verts[rest[0]], verts[rest[k]], verts[rest[k + 1]]))
                    result.Add(new[] { rest[0], rest[k], rest[k + 1] });
        }

        return result;
    }

    /// Checks whether a 4-corner polygon has any 3 nearly-collinear consecutive corners (which causes Sprocket
    /// to compute a zero/black normal on the quad). If collinear, splits across the opposite corner into 2 clean triangles.
    static List<int[]> SplitIfCollinearQuad(IReadOnlyList<Vector3> verts, List<int> q)
    {
        var outPolys = new List<int[]>(2);
        if (q.Count != 4) { if (q.Count >= 3) outPolys.Add(q.ToArray()); return outPolys; }

        int collinearCorner = -1;
        for (int k = 0; k < 4; k++)
        {
            var a = verts[q[(k + 3) % 4]];
            var b = verts[q[k]];
            var c = verts[q[(k + 1) % 4]];
            var e1 = b - a;
            var e2 = c - b;
            float l1 = e1.Length(), l2 = e2.Length();
            if (MeshPlans.ZeroNormal(a, b, c) || (l1 > 1e-7f && l2 > 1e-7f && Vector3.Cross(e1, e2).Length() < 1e-3f * l1 * l2))
            {
                collinearCorner = k;
                break;
            }
        }

        if (collinearCorner < 0)
        {
            outPolys.Add(q.ToArray());
            return outPolys;
        }

        int c0 = q[collinearCorner];
        int c1 = q[(collinearCorner + 1) % 4];
        int c2 = q[(collinearCorner + 2) % 4];
        int c3 = q[(collinearCorner + 3) % 4];
        if (!MeshPlans.ZeroNormal(verts[c0], verts[c1], verts[c2]))
            outPolys.Add(new[] { c0, c1, c2 });
        if (!MeshPlans.ZeroNormal(verts[c0], verts[c2], verts[c3]))
            outPolys.Add(new[] { c0, c2, c3 });
        return outPolys;
    }

    /// Snaps Side B's open cut-rim boundary vertices onto Side A's matching open cut-rim boundary vertices (<= vertSnapTol)
    /// or open boundary edges (<= edgeSnapTol) to absorb small non-planar quad flattening offsets before T-junction stitching.
    static int SnapOpenSeamBoundary(
        List<Vector3> verts,
        List<int[]> faces,
        int targetFaceCount,
        int firstAddonVert,
        float vertSnapTol,
        float edgeSnapTol)
    {
        var dirA = new HashSet<(int, int)>();
        var dirB = new HashSet<(int, int)>();
        var incFacesB = new Dictionary<int, List<int>>();

        for (int f = 0; f < faces.Count; f++)
        {
            bool sideA = f < targetFaceCount;
            var poly = faces[f];
            var set = sideA ? dirA : dirB;
            for (int k = 0; k < poly.Length; k++)
            {
                int u = poly[k], w = poly[(k + 1) % poly.Length];
                if (u != w) set.Add((u, w));
                if (!sideA && u >= firstAddonVert)
                {
                    if (!incFacesB.TryGetValue(u, out var list)) incFacesB[u] = list = new();
                    list.Add(f);
                }
            }
        }

        var openEdgesA = new List<(int U, int W)>();
        var openVertsA = new HashSet<int>();
        foreach (var (u, w) in dirA)
        {
            if (dirA.Contains((w, u))) continue;
            openEdgesA.Add((u, w));
            openVertsA.Add(u);
            openVertsA.Add(w);
        }

        var openVertsB = new HashSet<int>();
        foreach (var (u, w) in dirB)
        {
            if (dirB.Contains((w, u))) continue;
            if (u >= firstAddonVert) openVertsB.Add(u);
            if (w >= firstAddonVert) openVertsB.Add(w);
        }
        if (openVertsA.Count == 0 || openVertsB.Count == 0) return 0;

        var minB = new Vector3(float.MaxValue);
        var maxB = new Vector3(float.MinValue);
        foreach (int vb in openVertsB) { minB = Vector3.Min(minB, verts[vb]); maxB = Vector3.Max(maxB, verts[vb]); }
        var pad = new Vector3(vertSnapTol + 1e-3f);
        minB -= pad; maxB += pad;

        var nearVertsA = new List<int>();
        foreach (int va in openVertsA)
        {
            var p = verts[va];
            if (p.X >= minB.X && p.X <= maxB.X && p.Y >= minB.Y && p.Y <= maxB.Y && p.Z >= minB.Z && p.Z <= maxB.Z)
                nearVertsA.Add(va);
        }
        var nearEdgesA = new List<(int U, int W)>();
        foreach (var (u, w) in openEdgesA)
        {
            var pu = verts[u]; var pw = verts[w];
            if (MathF.Max(pu.X, pw.X) < minB.X || MathF.Min(pu.X, pw.X) > maxB.X) continue;
            if (MathF.Max(pu.Y, pw.Y) < minB.Y || MathF.Min(pu.Y, pw.Y) > maxB.Y) continue;
            if (MathF.Max(pu.Z, pw.Z) < minB.Z || MathF.Min(pu.Z, pw.Z) > maxB.Z) continue;
            nearEdgesA.Add((u, w));
        }
        if (nearVertsA.Count == 0 && nearEdgesA.Count == 0) return 0;

        float vertTolSq = vertSnapTol * vertSnapTol;
        float edgeTolSq = edgeSnapTol * edgeSnapTol;
        var claimedA = new HashSet<int>();
        int snapped = 0;

        foreach (int vb in openVertsB)
        {
            var pb = verts[vb];
            int bestVa = -1;
            float bestD2 = vertTolSq;
            for (int i = 0; i < nearVertsA.Count; i++)
            {
                int va = nearVertsA[i];
                if (claimedA.Contains(va)) continue;
                float d2 = Vector3.DistanceSquared(pb, verts[va]);
                if (d2 < bestD2) { bestD2 = d2; bestVa = va; }
            }

            if (bestVa >= 0)
            {
                if (bestD2 > 1e-12f && (!incFacesB.TryGetValue(vb, out var fList) || MoveKeepsFacesValid(verts, faces, fList, vb, verts[bestVa])))
                {
                    verts[vb] = verts[bestVa];
                    claimedA.Add(bestVa);
                    snapped++;
                }
                continue;
            }

            Vector3 bestProj = pb;
            float bestEdgeD2 = edgeTolSq;
            bool foundEdge = false;
            for (int i = 0; i < nearEdgesA.Count; i++)
            {
                var (u, w) = nearEdgesA[i];
                var pu = verts[u];
                var d = verts[w] - pu;
                float lenSq = d.LengthSquared();
                if (lenSq < 1e-10f) continue;
                float t = Math.Clamp(Vector3.Dot(pb - pu, d) / lenSq, 0f, 1f);
                var proj = pu + d * t;
                float d2 = Vector3.DistanceSquared(pb, proj);
                if (d2 < bestEdgeD2) { bestEdgeD2 = d2; bestProj = proj; foundEdge = true; }
            }
            if (foundEdge && bestEdgeD2 > 1e-12f && (!incFacesB.TryGetValue(vb, out var fList2) || MoveKeepsFacesValid(verts, faces, fList2, vb, bestProj)))
            {
                verts[vb] = bestProj;
                snapped++;
            }
        }
        return snapped;
    }

    /// Offsets a closed solid's vertices along angle-weighted vertex normals with miter clamping (<= 2.0x).
    /// For negative offsets (shrinking), validates each vertex move with MoveKeepsFacesValid (halving local
    /// displacement down to 0 if any incident face would flip normal or become ZeroNormal).
    public static List<Vector3> OffsetSolid(IReadOnlyList<Vector3> verts, IReadOnlyList<int[]> faces, float offsetMeters)
    {
        var result = new List<Vector3>(verts);
        if (MathF.Abs(offsetMeters) < 1e-6f || verts.Count == 0 || faces.Count == 0)
            return result;

        // Group vertices at identical positions (0.05 mm) so creased solids offset seamlessly without cracking.
        var posGroups = new Dictionary<(long, long, long), List<int>>();
        var groupOf = new (long, long, long)[verts.Count];
        for (int i = 0; i < verts.Count; i++)
        {
            var key = Quantize(verts[i]);
            groupOf[i] = key;
            if (!posGroups.TryGetValue(key, out var list)) posGroups[key] = list = new();
            list.Add(i);
        }

        var normalSum = new Dictionary<(long, long, long), Vector3>(posGroups.Count);
        var faceNormalsAtGroup = new Dictionary<(long, long, long), List<Vector3>>(posGroups.Count);
        var incFaces = Enumerable.Range(0, verts.Count).Select(_ => new List<int>()).ToArray();

        for (int f = 0; f < faces.Count; f++)
        {
            var poly = faces[f];
            if (poly.Length < 3) continue;
            var fn = FaceNormal(verts, poly);
            float fLen = fn.Length();
            if (fLen < 1e-10f) continue;
            fn /= fLen;

            for (int k = 0; k < poly.Length; k++)
            {
                int v = poly[k];
                int prev = poly[(k - 1 + poly.Length) % poly.Length];
                int next = poly[(k + 1) % poly.Length];
                incFaces[v].Add(f);

                var e1 = verts[prev] - verts[v];
                var e2 = verts[next] - verts[v];
                float l1 = e1.Length(), l2 = e2.Length();
                float angle = (l1 > 1e-8f && l2 > 1e-8f)
                    ? MathF.Acos(Math.Clamp(Vector3.Dot(e1, e2) / (l1 * l2), -1f, 1f))
                    : 1f;

                var gk = groupOf[v];
                normalSum[gk] = normalSum.GetValueOrDefault(gk) + fn * angle;
                if (!faceNormalsAtGroup.TryGetValue(gk, out var fnList)) faceNormalsAtGroup[gk] = fnList = new();
                fnList.Add(fn);
            }
        }

        // Compute desired offset vector per position group with miter clamp <= 2.0f.
        var groupOffset = new Dictionary<(long, long, long), Vector3>(posGroups.Count);
        foreach (var (gk, sum) in normalSum)
        {
            float sLen = sum.Length();
            if (sLen < 1e-8f) { groupOffset[gk] = Vector3.Zero; continue; }
            var vNorm = sum / sLen;
            float avgDot = 0f;
            var fnList = faceNormalsAtGroup[gk];
            for (int i = 0; i < fnList.Count; i++)
                avgDot += Vector3.Dot(vNorm, fnList[i]);
            avgDot /= Math.Max(1, fnList.Count);
            float miter = avgDot > 0.25f ? MathF.Min(2.0f, 1f / avgDot) : 2.0f;
            groupOffset[gk] = vNorm * (offsetMeters * miter);
        }

        if (offsetMeters > 0f)
        {
            for (int i = 0; i < verts.Count; i++)
                if (groupOffset.TryGetValue(groupOf[i], out var off))
                    result[i] = verts[i] + off;
            return result;
        }

        // Negative offset (shrinking): clamp each group's inward travel to <= 42% of its shortest incident
        // edge along the offset direction, and validate every incident face triangle so thin plates never invert!
        foreach (var (gk, indices) in posGroups)
        {
            if (!groupOffset.TryGetValue(gk, out var off) || off.LengthSquared() < 1e-14f) continue;
            float offLen = off.Length();
            var offDir = off / offLen;

            var affected = new HashSet<int>();
            float maxSafeTravel = offLen;
            foreach (int vi in indices)
            {
                foreach (int fi in incFaces[vi])
                {
                    affected.Add(fi);
                    var poly = faces[fi];
                    for (int k = 0; k < poly.Length; k++)
                    {
                        if (poly[k] != vi) continue;
                        int prev = poly[(k - 1 + poly.Length) % poly.Length];
                        int next = poly[(k + 1) % poly.Length];
                        foreach (int nb in new[] { prev, next })
                        {
                            float proj = Vector3.Dot(verts[nb] - verts[vi], offDir);
                            if (proj > 1e-5f)
                                maxSafeTravel = MathF.Min(maxSafeTravel, proj * 0.42f);
                        }
                    }
                }
            }

            var clampedOff = offDir * maxSafeTravel;
            var affectedList = affected.ToList();
            var idxSet = indices.ToHashSet();

            for (float scale = 1f; scale >= 0.0625f; scale *= 0.5f)
            {
                var delta = clampedOff * scale;
                if (GroupMoveKeepsFacesValid(result, faces, affectedList, idxSet, delta))
                {
                    foreach (int vi in indices) result[vi] += delta;
                    break;
                }
            }
        }
        return result;
    }

    static bool GroupMoveKeepsFacesValid(IReadOnlyList<Vector3> verts, IReadOnlyList<int[]> faces, List<int> incFaces, HashSet<int> movedVerts, Vector3 delta)
    {
        foreach (int f in incFaces)
        {
            var poly = faces[f];
            var oldN = FaceNormal(verts, poly);
            float oldLenSq = oldN.LengthSquared();
            var oldUnit = oldLenSq >= 1e-14f ? oldN / MathF.Sqrt(oldLenSq) : Vector3.Zero;

            Vector3 At(int idx) => movedVerts.Contains(idx) ? verts[idx] + delta : verts[idx];
            for (int k = 1; k + 1 < poly.Length; k++)
            {
                var p0 = At(poly[0]);
                var p1 = At(poly[k]);
                var p2 = At(poly[k + 1]);
                if (MeshPlans.ZeroNormal(p0, p1, p2)) return false;
                var triN = Vector3.Cross(p1 - p0, p2 - p0);
                float triLenSq = triN.LengthSquared();
                if (triLenSq < 1e-14f) return false;
                if (oldLenSq >= 1e-14f && Vector3.Dot(oldUnit, triN / MathF.Sqrt(triLenSq)) < 0.25f)
                    return false;
            }
        }
        return true;
    }

    /// Adaptive Cast-Steel Blend along a welded Boolean Union seam:
    ///   1. Perpendicular seam-tangent pullback on Side A (target) and Side B (add-on), clamped to 42% of
    ///      each vertex's shortest incident edge so tight Boolean triangles never self-intersect.
    ///   2. Emits `segments` (1..4) collar rings using `profile` (CastFillet Bezier, Chamfer linear bevel,
    ///      or WeldBead proud convex arc-weld seam).
    ///   3. Runs volume-preserving Taubin smoothing on collar + pullback vertices (skipped on Chamfer interior
    ///      rings), reverting any move that would flip a normal or create a ZeroNormal face.
    /// Updates `seamEdges` to the center ring of the new cast collar and returns the number of collar faces created.
    public static int CastBlendSeam(
        List<Vector3> verts,
        List<int[]> faces,
        List<int> faceOrigin,
        int targetFaceCount,
        HashSet<(int, int)> seamEdges,
        float radiusMeters = 0.025f,
        int segments = 2,
        float smoothStrength = 0.5f,
        CastWeldProfile profile = CastWeldProfile.CastFillet,
        List<float>? collarFaceTWeightsOut = null)
    {
        if (radiusMeters <= 1e-4f || verts.Count == 0 || faces.Count == 0 || seamEdges.Count == 0)
            return 0;

        int segs = Math.Clamp(segments, 1, 4);
        float smooth = float.IsFinite(smoothStrength) ? Math.Clamp(smoothStrength, 0f, 1f) : 0.5f;

        var normSeam = new HashSet<(int, int)>();
        foreach (var (a, b) in seamEdges)
            if (a != b && (uint)a < (uint)verts.Count && (uint)b < (uint)verts.Count)
                normSeam.Add(Canon(a, b));
        if (normSeam.Count == 0) return 0;

        bool IsSideA(int f) => (uint)f < (uint)faceOrigin.Count && faceOrigin[f] < targetFaceCount;

        // Find directed seam edges on Side A and verify matching opposite directed edges on Side B.
        var sideADirected = new Dictionary<(int U, int W), int>(); // (u, w) -> Side A face index
        var sideBDirected = new Dictionary<(int U, int W), int>(); // (u, w) -> Side B face index
        for (int f = 0; f < faces.Count; f++)
        {
            var poly = faces[f];
            bool aSide = IsSideA(f);
            for (int k = 0; k < poly.Length; k++)
            {
                int u = poly[k], w = poly[(k + 1) % poly.Length];
                if (!normSeam.Contains(Canon(u, w))) continue;
                if (aSide) sideADirected.TryAdd((u, w), f);
                else sideBDirected.TryAdd((u, w), f);
            }
        }

        // Keep only manifold 2-sided seam edges where Side A has (u, w) and Side B has (w, u).
        var validSeams = new List<(int U, int W, int FaceA, int FaceB)>();
        var seamVerts = new HashSet<int>();
        var seamDegree = new Dictionary<int, int>();
        var seamTangSum = new Dictionary<int, Vector3>();
        foreach (var ((u, w), faceA) in sideADirected)
        {
            if (!sideBDirected.TryGetValue((w, u), out int faceB)) continue;
            validSeams.Add((u, w, faceA, faceB));
            seamVerts.Add(u);
            seamVerts.Add(w);
            seamDegree[u] = seamDegree.GetValueOrDefault(u) + 1;
            seamDegree[w] = seamDegree.GetValueOrDefault(w) + 1;
            var seg = verts[w] - verts[u];
            float sl = seg.Length();
            if (sl > 1e-7f)
            {
                var td = seg / sl;
                seamTangSum[u] = seamTangSum.GetValueOrDefault(u) + td;
                seamTangSum[w] = seamTangSum.GetValueOrDefault(w) + td;
            }
        }
        if (validSeams.Count == 0) return 0;

        // Precompute incident faces, side normals, and non-seam edge directions per seam vertex on Side A and Side B.
        var incFacesA = new Dictionary<int, List<int>>(seamVerts.Count);
        var incFacesB = new Dictionary<int, List<int>>(seamVerts.Count);
        var nonSeamNeighborsA = new Dictionary<int, HashSet<int>>(seamVerts.Count);
        var nonSeamNeighborsB = new Dictionary<int, HashSet<int>>(seamVerts.Count);
        var minEdgeLenA = new Dictionary<int, float>(seamVerts.Count);
        var minEdgeLenB = new Dictionary<int, float>(seamVerts.Count);
        var sideNormA = new Dictionary<int, Vector3>(seamVerts.Count);
        var sideNormB = new Dictionary<int, Vector3>(seamVerts.Count);

        foreach (int v in seamVerts)
        {
            incFacesA[v] = new List<int>();
            incFacesB[v] = new List<int>();
            nonSeamNeighborsA[v] = new HashSet<int>();
            nonSeamNeighborsB[v] = new HashSet<int>();
            minEdgeLenA[v] = float.MaxValue;
            minEdgeLenB[v] = float.MaxValue;
            sideNormA[v] = Vector3.Zero;
            sideNormB[v] = Vector3.Zero;
        }

        for (int f = 0; f < faces.Count; f++)
        {
            var poly = faces[f];
            bool aSide = IsSideA(f);
            var fn = FaceNormal(verts, poly);
            float fLen = fn.Length();
            var unitN = fLen > 1e-10f ? fn / fLen : Vector3.Zero;

            for (int k = 0; k < poly.Length; k++)
            {
                int v = poly[k];
                if (!seamVerts.Contains(v)) continue;
                if (aSide)
                {
                    incFacesA[v].Add(f);
                    sideNormA[v] += unitN;
                }
                else
                {
                    incFacesB[v].Add(f);
                    sideNormB[v] += unitN;
                }

                int prev = poly[(k + poly.Length - 1) % poly.Length];
                int next = poly[(k + 1) % poly.Length];
                foreach (int nb in new[] { prev, next })
                {
                    if (nb == v || normSeam.Contains(Canon(v, nb))) continue;
                    float len = Vector3.Distance(verts[v], verts[nb]);
                    if (aSide)
                    {
                        if (len < minEdgeLenA[v]) minEdgeLenA[v] = len;
                        nonSeamNeighborsA[v].Add(nb);
                    }
                    else
                    {
                        if (len < minEdgeLenB[v]) minEdgeLenB[v] = len;
                        nonSeamNeighborsB[v].Add(nb);
                    }
                }
            }
        }

        // Step 1: Perpendicular seam-tangent pullback (clamped to 42% of shortest non-seam incident edge + normal-flip guard).
        var origPos = new Dictionary<int, Vector3>(seamVerts.Count);
        var posA = new Dictionary<int, Vector3>(seamVerts.Count);
        var posB = new Dictionary<int, Vector3>(seamVerts.Count);

        Vector3 ComputeSafePullback(int v, HashSet<int> neighbors, float minLen, List<int> sideFaces, Vector3 nSideSum)
        {
            var p0 = verts[v];
            if (neighbors.Count == 0 || minLen <= 1e-5f || minLen == float.MaxValue)
                return p0;

            var nbAvg = Vector3.Zero;
            foreach (int nb in neighbors)
            {
                var d = verts[nb] - p0;
                float l = d.Length();
                if (l > 1e-7f) nbAvg += d / l;
            }
            float nbLen = nbAvg.Length();
            var fallbackDir = nbLen > 1e-5f ? nbAvg / nbLen : Vector3.Zero;

            // Perpendicular seam-tangent pullback: normalize(cross(T, nSide)) oriented toward this side's faces.
            Vector3 dir = fallbackDir;
            if (seamTangSum.TryGetValue(v, out var tangSum) && tangSum.LengthSquared() > 1e-8f && nSideSum.LengthSquared() > 1e-8f)
            {
                var perp = Vector3.Cross(Vector3.Normalize(tangSum), Vector3.Normalize(nSideSum));
                float pLen = perp.Length();
                if (pLen > 1e-5f)
                {
                    perp /= pLen;
                    if (fallbackDir.LengthSquared() > 1e-6f && Vector3.Dot(perp, fallbackDir) < 0f)
                        perp = -perp;
                    // Only adopt perpendicular direction if it points generally into this side's faces (dot > 0.2).
                    if (fallbackDir.LengthSquared() <= 1e-6f || Vector3.Dot(perp, fallbackDir) > 0.2f)
                        dir = perp;
                }
            }

            if (dir.LengthSquared() < 1e-8f) return p0;

            float maxR = MathF.Min(radiusMeters, 0.42f * minLen);
            // Halve pullback if needed so no incident face flips normal or becomes ZeroNormal.
            for (float scale = 1f; scale >= 0.125f; scale *= 0.5f)
            {
                var cand = p0 + dir * (maxR * scale);
                if (MoveKeepsFacesValid(verts, faces, sideFaces, v, cand))
                    return cand;
            }
            return p0;
        }

        // Watertight pin guard: any seam vertex whose degree in validSeams != 2 (open chain endpoint or T-branch)
        // MUST stay welded at its original position so splitting Side A / Side B can never rip a hole open!
        var pinnedEndpoints = new HashSet<int>();
        foreach (int v in seamVerts)
        {
            origPos[v] = verts[v];
            if (seamDegree.GetValueOrDefault(v) != 2)
            {
                pinnedEndpoints.Add(v);
                posA[v] = verts[v];
                posB[v] = verts[v];
                continue;
            }
            posA[v] = ComputeSafePullback(v, nonSeamNeighborsA[v], minEdgeLenA[v], incFacesA[v], sideNormA[v]);
            posB[v] = ComputeSafePullback(v, nonSeamNeighborsB[v], minEdgeLenB[v], incFacesB[v], sideNormB[v]);
        }

        // Allocate collar ring vertices [0..segs] per seam vertex according to CastWeldProfile.
        var ringVerts = new Dictionary<int, int[]>(seamVerts.Count);
        var splitToB = new Dictionary<int, int>(seamVerts.Count);
        var collarVerts = new HashSet<int>();
        var interiorCollarVerts = new HashSet<int>();

        foreach (int v in seamVerts)
        {
            var pOrig = origPos[v];
            var pA = posA[v];
            var pB = posB[v];
            var ring = new int[segs + 1];
            verts[v] = pA;
            ring[0] = v;
            collarVerts.Add(v);

            if (Vector3.DistanceSquared(pA, pB) < 2.5e-7f) // < 0.5 mm total separation -> keep welded
            {
                for (int s = 1; s <= segs; s++) ring[s] = v;
                splitToB[v] = v;
            }
            else
            {
                // WeldBead: convex control point shifted outward along normalize(nA + nB) by 0.35 * radiusMeters.
                Vector3 controlPt = pOrig;
                if (profile == CastWeldProfile.WeldBead)
                {
                    var nA = sideNormA[v].LengthSquared() > 1e-8f ? Vector3.Normalize(sideNormA[v]) : Vector3.Zero;
                    var nB = sideNormB[v].LengthSquared() > 1e-8f ? Vector3.Normalize(sideNormB[v]) : Vector3.Zero;
                    var nOut = nA + nB;
                    if (nOut.LengthSquared() > 1e-8f)
                    {
                        float localR = MathF.Min(radiusMeters, Vector3.Distance(pA, pB) * 0.75f);
                        controlPt = (pA + pB) * 0.5f + Vector3.Normalize(nOut) * (0.35f * localR);
                    }
                }

                for (int s = 1; s < segs; s++)
                {
                    float t = s / (float)segs;
                    float omt = 1f - t;
                    Vector3 pt = profile switch
                    {
                        CastWeldProfile.Chamfer => pA * omt + pB * t,
                        _ => (omt * omt) * pA + (2f * omt * t) * controlPt + (t * t) * pB,
                    };
                    int idx = verts.Count;
                    verts.Add(pt);
                    ring[s] = idx;
                    collarVerts.Add(idx);
                    interiorCollarVerts.Add(idx);
                }
                int bIdx = verts.Count;
                verts.Add(pB);
                ring[segs] = bIdx;
                splitToB[v] = bIdx;
                collarVerts.Add(bIdx);
            }
            ringVerts[v] = ring;
        }

        // Rebind Side B faces from `v` to `splitToB[v]`.
        for (int f = 0; f < faces.Count; f++)
        {
            if (IsSideA(f)) continue;
            var poly = faces[f];
            for (int k = 0; k < poly.Length; k++)
                if (splitToB.TryGetValue(poly[k], out int bIdx))
                    poly[k] = bIdx;
        }

        // Step 2: Emit `segs` collar bands across every valid seam edge.
        int collarCreated = 0;
        var newSeamEdges = new HashSet<(int, int)>();
        int midRing = segs / 2;

        foreach (var (u, w, faceA, faceB) in validSeams)
        {
            var rU = ringVerts[u];
            var rW = ringVerts[w];
            int origA = faceOrigin[faceA];
            int origB = faceOrigin[faceB];

            for (int s = 0; s < segs; s++)
            {
                int a = rW[s], b = rU[s], c = rU[s + 1], d = rW[s + 1];
                int[]? poly = DeduplicateQuad(a, b, c, d);
                if (poly == null) continue;
                if (MeshPlans.ZeroNormal(verts[poly[0]], verts[poly[1]], verts[poly[2]])) continue;
                if (poly.Length == 4 && MeshPlans.ZeroNormal(verts[poly[0]], verts[poly[2]], verts[poly[3]]))
                    poly = new[] { poly[0], poly[1], poly[2] };

                faces.Add(poly);
                faceOrigin.Add(s < midRing ? origA : origB);
                collarFaceTWeightsOut?.Add((s + 0.5f) / segs);
                collarCreated++;
            }

            int mu = rU[midRing], mw = rW[midRing];
            if (mu != mw) newSeamEdges.Add(Canon(mu, mw));
        }

        if (collarCreated == 0) return 0;

        // Step 3: Volume-preserving Taubin Cast Dissolve Pass (skipped on Chamfer interior rings and pinned endpoints).
        if (smooth > 0.01f && profile != CastWeldProfile.Chamfer)
        {
            if (pinnedEndpoints.Count > 0) collarVerts.ExceptWith(pinnedEndpoints);
            float effSmooth = profile == CastWeldProfile.WeldBead ? smooth * 0.6f : smooth;
            if (collarVerts.Count > 0) ApplyTaubinCollarSmooth(verts, faces, collarVerts, effSmooth);
        }

        seamEdges.Clear();
        seamEdges.UnionWith(newSeamEdges);
        return collarCreated;
    }

    static bool MoveKeepsFacesValid(IReadOnlyList<Vector3> verts, IReadOnlyList<int[]> faces, List<int> incFaces, int vertIdx, Vector3 candPos)
    {
        if (!IsFinite(candPos)) return false;
        foreach (int f in incFaces)
        {
            var poly = faces[f];
            var oldN = FaceNormal(verts, poly);
            var newN = FaceNormalWithSubstitute(verts, poly, vertIdx, candPos);
            float newLenSq = newN.LengthSquared();
            if (newLenSq < 1e-14f) return false;
            float oldLenSq = oldN.LengthSquared();
            if (oldLenSq >= 1e-14f)
            {
                float dot = Vector3.Dot(oldN, newN) / MathF.Sqrt(oldLenSq * newLenSq);
                if (dot < 0.25f) return false;
            }
            // Check native ZeroNormal on the first triangle of the face.
            var p0 = poly[0] == vertIdx ? candPos : verts[poly[0]];
            var p1 = poly[1] == vertIdx ? candPos : verts[poly[1]];
            var p2 = poly[2] == vertIdx ? candPos : verts[poly[2]];
            if (MeshPlans.ZeroNormal(p0, p1, p2)) return false;
        }
        return true;
    }

    static int[]? DeduplicateQuad(int a, int b, int c, int d)
    {
        var list = new List<int>(4);
        void Add(int v) { if (list.Count == 0 || list[^1] != v) list.Add(v); }
        Add(a); Add(b); Add(c); Add(d);
        if (list.Count > 1 && list[0] == list[^1]) list.RemoveAt(list.Count - 1);
        if (list.Count < 3) return null;
        for (int i = 0; i < list.Count; i++)
            for (int j = i + 1; j < list.Count; j++)
                if (list[i] == list[j]) return null;
        return list.ToArray();
    }

    static void ApplyTaubinCollarSmooth(List<Vector3> verts, List<int[]> faces, HashSet<int> collarVerts, float smoothStrength)
    {
        var neighbors = new Dictionary<int, HashSet<int>>(collarVerts.Count);
        var incFaces = new Dictionary<int, List<int>>(collarVerts.Count);
        foreach (int v in collarVerts)
        {
            neighbors[v] = new HashSet<int>();
            incFaces[v] = new List<int>();
        }

        for (int f = 0; f < faces.Count; f++)
        {
            var poly = faces[f];
            for (int k = 0; k < poly.Length; k++)
            {
                int v = poly[k];
                if (!collarVerts.Contains(v)) continue;
                incFaces[v].Add(f);
                neighbors[v].Add(poly[(k + poly.Length - 1) % poly.Length]);
                neighbors[v].Add(poly[(k + 1) % poly.Length]);
            }
        }

        float lambda = 0.35f * smoothStrength;
        float mu = -0.36f * smoothStrength;
        float[] weights = { lambda, mu, lambda, mu };
        var targets = new Dictionary<int, Vector3>(collarVerts.Count);

        foreach (float w in weights)
        {
            targets.Clear();
            foreach (int v in collarVerts)
            {
                var nbs = neighbors[v];
                if (nbs.Count == 0) continue;
                var avg = Vector3.Zero;
                foreach (int nb in nbs) avg += verts[nb];
                avg /= nbs.Count;
                targets[v] = verts[v] + (avg - verts[v]) * w;
            }

            foreach (var (v, cand) in targets)
            {
                if (MoveKeepsFacesValid(verts, faces, incFaces[v], v, cand))
                    verts[v] = cand;
            }
        }
    }

    static (int, int) Canon(int a, int b) => a < b ? (a, b) : (b, a);
    static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
