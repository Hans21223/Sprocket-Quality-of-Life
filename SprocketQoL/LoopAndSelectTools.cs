using System;
using System.Collections.Generic;
using System.Linq;
using Num = System.Numerics.Vector3;

#if !NET8_0_OR_GREATER
using Sprocket.MeshEditing;
using Sprocket.PlateMesh;
using Sprocket.Vehicles.PlateStructures.Design;
using UnityEngine;
#endif

namespace SprocketQoL;

/// LoopTools (Relax, Space, Arc Bend) and Smart Selection (Shortest Path, Edge Ring,
/// Region-to-Boundary Loop, Grow/Shrink, Checker Select).
/// Pure System.Numerics geometry algorithms are public static so SprocketQoL.Tests can
/// link and verify them offline without UnityEngine.
public static class LoopAndSelectTools
{
    static (int A, int B) EdgeKey(int a, int b) => a <= b ? (a, b) : (b, a);

    // -------------------------------------------------------------------------
    // Pure System.Numerics LoopTools (#8)
    // -------------------------------------------------------------------------

    /// Volume-preserving Taubin smoothing (lambda = 0.5 * strength, mu = -0.53 * strength).
    /// Returns the new positions for moved vertices.
    public static Dictionary<int, Num> RelaxTaubin(
        IReadOnlyList<Num> pos,
        IReadOnlyList<int[]> faces,
        ICollection<int> selectedPoints,
        int iterations = 5,
        float strength = 0.6f,
        bool lockBoundary = true)
    {
        var result = new Dictionary<int, Num>();
        if (pos == null || pos.Count == 0 || selectedPoints == null || selectedPoints.Count == 0)
            return result;

        int n = pos.Count;
        int iters = Math.Clamp(iterations, 1, 50);
        float s = Math.Clamp(strength, 0f, 1f);
        if (s <= 1e-6f) return result;

        var sel = new HashSet<int>();
        foreach (int idx in selectedPoints)
            if (idx >= 0 && idx < n) sel.Add(idx);
        if (sel.Count == 0) return result;

        // Build vertex adjacency and edge-face incidence counts.
        var allAdj = new Dictionary<int, HashSet<int>>(sel.Count);
        var edgeFaceCount = new Dictionary<(int A, int B), int>();

        if (faces != null)
        {
            for (int f = 0; f < faces.Count; f++)
            {
                var fc = faces[f];
                if (fc == null || fc.Length < 2) continue;
                for (int k = 0; k < fc.Length; k++)
                {
                    int a = fc[k];
                    int b = fc[(k + 1) % fc.Length];
                    if (a < 0 || a >= n || b < 0 || b >= n || a == b) continue;
                    var key = EdgeKey(a, b);
                    edgeFaceCount[key] = edgeFaceCount.TryGetValue(key, out int c) ? c + 1 : 1;

                    if (sel.Contains(a))
                        (allAdj.TryGetValue(a, out var sa) ? sa : allAdj[a] = new HashSet<int>()).Add(b);
                    if (sel.Contains(b))
                        (allAdj.TryGetValue(b, out var sb) ? sb : allAdj[b] = new HashSet<int>()).Add(a);
                }
            }
        }

        // Identify mesh boundary vertices (incident to any open edge with faceCount == 1).
        var meshBoundary = new HashSet<int>();
        foreach (var kv in edgeFaceCount)
        {
            if (kv.Value == 1)
            {
                if (sel.Contains(kv.Key.A)) meshBoundary.Add(kv.Key.A);
                if (sel.Contains(kv.Key.B)) meshBoundary.Add(kv.Key.B);
            }
        }

        // Build selection-internal adjacency and check whether selection has true 2D interior vertices.
        var selAdj = new Dictionary<int, List<int>>(sel.Count);
        bool hasInterior = false;
        foreach (int v in sel)
        {
            var list = new List<int>();
            if (allAdj.TryGetValue(v, out var nbrs))
            {
                bool allInSel = nbrs.Count > 0;
                foreach (int nb in nbrs)
                {
                    if (sel.Contains(nb)) list.Add(nb);
                    else allInSel = false;
                }
                if (allInSel && !meshBoundary.Contains(v)) hasInterior = true;
            }
            selAdj[v] = list;
        }

        // Determine which vertices are movable and which neighbor set to average.
        // - If selection is a 2D patch (has interior vertices), smooth across allAdj and lock mesh/selection boundaries.
        // - If selection is a 1D edge chain/loop (no 2D interior), smooth along selAdj and lock degree<=1 endpoints.
        var movable = new List<int>(sel.Count);
        var smoothNeighbors = new Dictionary<int, List<int>>(sel.Count);

        foreach (int v in sel)
        {
            if (!allAdj.TryGetValue(v, out var nbrs) || nbrs.Count == 0) continue;

            if (hasInterior)
            {
                bool isSelBoundary = false;
                foreach (int nb in nbrs)
                    if (!sel.Contains(nb)) { isSelBoundary = true; break; }

                if (lockBoundary && (meshBoundary.Contains(v) || isSelBoundary))
                    continue;

                movable.Add(v);
                smoothNeighbors[v] = new List<int>(nbrs);
            }
            else
            {
                var sn = selAdj[v];
                if (sn.Count == 0) continue;
                if (lockBoundary && sn.Count <= 1) continue;
                movable.Add(v);
                smoothNeighbors[v] = sn;
            }
        }

        if (movable.Count == 0) return result;

        var cur = new Num[n];
        for (int i = 0; i < n; i++) cur[i] = pos[i];
        var tmp = new Num[n];
        Array.Copy(cur, tmp, n);

        float lambda = 0.5f * s;
        float mu = -0.53f * s;

        for (int it = 0; it < iters; it++)
        {
            // Shrink pass (+lambda)
            foreach (int v in movable)
            {
                var nbs = smoothNeighbors[v];
                Num avg = Num.Zero;
                for (int i = 0; i < nbs.Count; i++) avg += cur[nbs[i]];
                avg /= nbs.Count;
                tmp[v] = cur[v] + (avg - cur[v]) * lambda;
            }

            // Inflate pass (mu < 0)
            foreach (int v in movable)
            {
                var nbs = smoothNeighbors[v];
                Num avg = Num.Zero;
                for (int i = 0; i < nbs.Count; i++) avg += tmp[nbs[i]];
                avg /= nbs.Count;
                var next = tmp[v] + (avg - tmp[v]) * mu;
                if (float.IsFinite(next.X) && float.IsFinite(next.Y) && float.IsFinite(next.Z))
                    cur[v] = next;
            }
        }

        foreach (int v in movable)
            result[v] = cur[v];

        return result;
    }

    /// Traces ordered edge chains (open chains and closed loops) from an unordered edge list.
    /// Splits at junction vertices (degree != 2).
    public static List<(List<int> Vertices, bool Closed)> TraceEdgeChains(IReadOnlyList<(int A, int B)> selectedEdges)
    {
        var chains = new List<(List<int> Vertices, bool Closed)>();
        if (selectedEdges == null || selectedEdges.Count == 0) return chains;

        var unique = new HashSet<(int A, int B)>();
        var adj = new Dictionary<int, List<int>>();

        for (int i = 0; i < selectedEdges.Count; i++)
        {
            var (a, b) = selectedEdges[i];
            if (a == b || a < 0 || b < 0) continue;
            var key = EdgeKey(a, b);
            if (!unique.Add(key)) continue;
            (adj.TryGetValue(a, out var la) ? la : adj[a] = new List<int>()).Add(b);
            (adj.TryGetValue(b, out var lb) ? lb : adj[b] = new List<int>()).Add(a);
        }

        foreach (var list in adj.Values) list.Sort();

        var visited = new HashSet<(int A, int B)>();

        void WalkFrom(int start, int next, bool allowClose)
        {
            var edge0 = EdgeKey(start, next);
            if (!visited.Add(edge0)) return;

            var verts = new List<int> { start, next };
            int prev = start;
            int cur = next;
            bool closed = false;

            while (true)
            {
                if (cur == start && allowClose)
                {
                    verts.RemoveAt(verts.Count - 1);
                    closed = true;
                    break;
                }

                var nbrs = adj[cur];
                if (nbrs.Count != 2) break; // endpoint or junction

                int cand = nbrs[0] == prev ? nbrs[1] : nbrs[0];
                var eKey = EdgeKey(cur, cand);
                if (!visited.Add(eKey))
                {
                    if (cand == start && allowClose) closed = true;
                    break;
                }

                if (cand == start && allowClose)
                {
                    closed = true;
                    break;
                }

                verts.Add(cand);
                prev = cur;
                cur = cand;
            }

            if (verts.Count >= 2)
                chains.Add((verts, closed));
        }

        // First trace all open chains starting from non-degree-2 vertices (endpoints & junctions).
        var orderedKeys = adj.Keys.OrderBy(k => k).ToList();
        foreach (int v in orderedKeys)
        {
            if (adj[v].Count == 2) continue;
            foreach (int nb in adj[v])
                WalkFrom(v, nb, allowClose: false);
        }

        // Remaining unvisited edges form pure degree-2 closed loops.
        foreach (int v in orderedKeys)
        {
            foreach (int nb in adj[v])
            {
                if (!visited.Contains(EdgeKey(v, nb)))
                    WalkFrom(v, nb, allowClose: true);
            }
        }

        return chains;
    }

    static Num SamplePolyline(IReadOnlyList<Num> pts, IReadOnlyList<float> cum, float target)
    {
        int segCount = cum.Count - 1;
        if (target <= 0f) return pts[0];
        if (target >= cum[segCount]) return pts[pts.Count - 1];

        int lo = 0, hi = segCount;
        while (lo + 1 < hi)
        {
            int mid = (lo + hi) >> 1;
            if (cum[mid] <= target) lo = mid;
            else hi = mid;
        }

        float segLen = cum[lo + 1] - cum[lo];
        if (segLen <= 1e-8f) return pts[lo];
        float u = Math.Clamp((target - cum[lo]) / segLen, 0f, 1f);
        return Num.Lerp(pts[lo], pts[lo + 1], u);
    }

    /// Redistributes interior vertices along each selected edge chain/loop to exact uniform 3D arc-length intervals.
    public static Dictionary<int, Num> SpaceArcLength(
        IReadOnlyList<Num> pos,
        IReadOnlyList<(int A, int B)> selectedEdges)
    {
        var result = new Dictionary<int, Num>();
        if (pos == null || pos.Count == 0 || selectedEdges == null || selectedEdges.Count == 0)
            return result;

        var chains = TraceEdgeChains(selectedEdges);
        foreach (var (verts, closed) in chains)
        {
            int count = verts.Count;
            if (closed)
            {
                if (count < 3) continue;
                var pts = new Num[count + 1];
                var cum = new float[count + 1];
                for (int i = 0; i < count; i++) pts[i] = pos[verts[i]];
                pts[count] = pts[0];
                for (int i = 1; i <= count; i++)
                    cum[i] = cum[i - 1] + Num.Distance(pts[i - 1], pts[i]);

                float total = cum[count];
                if (total <= 1e-6f) continue;

                // Keep verts[0] anchored, redistribute verts[1..count-1] evenly around the loop.
                for (int i = 1; i < count; i++)
                {
                    float target = total * i / count;
                    result[verts[i]] = SamplePolyline(pts, cum, target);
                }
            }
            else
            {
                if (count < 3) continue;
                var pts = new Num[count];
                var cum = new float[count];
                for (int i = 0; i < count; i++) pts[i] = pos[verts[i]];
                for (int i = 1; i < count; i++)
                    cum[i] = cum[i - 1] + Num.Distance(pts[i - 1], pts[i]);

                float total = cum[count - 1];
                if (total <= 1e-6f) continue;

                int segs = count - 1;
                for (int i = 1; i < segs; i++)
                {
                    float target = total * i / segs;
                    result[verts[i]] = SamplePolyline(pts, cum, target);
                }
            }
        }

        return result;
    }

    /// Displaces interior vertices of selected edge chain(s) along a parabolic arch 4*t*(1-t)*archMeters.
    /// directionMode: 0=Auto Normal, 1=Up (Y), 2=Side (X), 3=Forward (Z).
    public static Dictionary<int, Num> ArcBend(
        IReadOnlyList<Num> pos,
        IReadOnlyList<int[]> faces,
        IReadOnlyList<(int A, int B)> selectedEdges,
        float archMeters,
        int directionMode)
    {
        var result = new Dictionary<int, Num>();
        if (pos == null || pos.Count == 0 || selectedEdges == null || selectedEdges.Count == 0)
            return result;

        var chains = TraceEdgeChains(selectedEdges);
        if (chains.Count == 0) return result;

        // Precompute vertex normals from incident faces when Auto Normal mode is requested.
        Num[]? vertNormals = null;
        if (directionMode == 0 && faces != null && faces.Count > 0)
        {
            vertNormals = new Num[pos.Count];
            for (int f = 0; f < faces.Count; f++)
            {
                var fc = faces[f];
                if (fc == null || fc.Length < 3) continue;
                Num fn = Num.Zero;
                for (int k = 0; k < fc.Length; k++)
                {
                    int a = fc[k], b = fc[(k + 1) % fc.Length];
                    if (a < 0 || a >= pos.Count || b < 0 || b >= pos.Count) { fn = Num.Zero; break; }
                    var pa = pos[a];
                    var pb = pos[b];
                    fn += new Num(
                        (pa.Y - pb.Y) * (pa.Z + pb.Z),
                        (pa.Z - pb.Z) * (pa.X + pb.X),
                        (pa.X - pb.X) * (pa.Y + pb.Y));
                }
                if (fn.LengthSquared() <= 1e-12f) continue;
                fn = Num.Normalize(fn);
                for (int k = 0; k < fc.Length; k++)
                    if (fc[k] >= 0 && fc[k] < pos.Count) vertNormals[fc[k]] += fn;
            }
        }

        Num FixedDir(int mode) => mode switch
        {
            1 => new Num(0f, 1f, 0f),
            2 => new Num(1f, 0f, 0f),
            3 => new Num(0f, 0f, 1f),
            _ => new Num(0f, 1f, 0f),
        };

        foreach (var (verts, closed) in chains)
        {
            int count = verts.Count;
            if (count < 3) continue;

            // Compute chain arc-length parameter t in [0, 1].
            int span = closed ? count : count - 1;
            var cum = new float[span + 1];
            for (int i = 1; i <= span; i++)
            {
                int prevIdx = verts[i - 1];
                int curIdx = verts[i % count];
                cum[i] = cum[i - 1] + Num.Distance(pos[prevIdx], pos[curIdx]);
            }
            float total = cum[span];
            if (total <= 1e-6f) continue;

            Num chainDir;
            if (directionMode == 0 && vertNormals != null)
            {
                Num sumN = Num.Zero;
                for (int i = 0; i < count; i++) sumN += vertNormals[verts[i]];
                chainDir = sumN.LengthSquared() > 1e-10f ? Num.Normalize(sumN) : new Num(0f, 1f, 0f);
            }
            else
            {
                chainDir = FixedDir(directionMode);
            }

            int last = closed ? count - 1 : count - 2;
            for (int i = 1; i <= last; i++)
            {
                float t = cum[i] / total;
                float weight = 4f * t * (1f - t);
                result[verts[i]] = pos[verts[i]] + chainDir * (weight * archMeters);
            }
        }

        return result;
    }

    // -------------------------------------------------------------------------
    // Pure System.Numerics Smart Selection (#9)
    // -------------------------------------------------------------------------

    /// Edge-length-weighted Dijkstra shortest path between two vertices (works on triangles & quads).
    public static List<int> ShortestPathVertices(
        IReadOnlyList<Num> pos,
        IReadOnlyList<int[]> faces,
        int startVertex,
        int endVertex)
    {
        var path = new List<int>();
        if (pos == null || faces == null) return path;
        int n = pos.Count;
        if (startVertex < 0 || startVertex >= n || endVertex < 0 || endVertex >= n) return path;
        if (startVertex == endVertex) { path.Add(startVertex); return path; }

        var adj = new List<(int To, float Dist)>[n];
        for (int i = 0; i < n; i++) adj[i] = new List<(int, float)>();
        var seen = new HashSet<(int A, int B)>();

        for (int f = 0; f < faces.Count; f++)
        {
            var fc = faces[f];
            if (fc == null || fc.Length < 2) continue;
            for (int k = 0; k < fc.Length; k++)
            {
                int a = fc[k], b = fc[(k + 1) % fc.Length];
                if (a < 0 || a >= n || b < 0 || b >= n || a == b) continue;
                if (!seen.Add(EdgeKey(a, b))) continue;
                float d = MathF.Max(1e-6f, Num.Distance(pos[a], pos[b]));
                adj[a].Add((b, d));
                adj[b].Add((a, d));
            }
        }

        var dist = new float[n];
        var prev = new int[n];
        Array.Fill(dist, float.PositiveInfinity);
        Array.Fill(prev, -1);

        dist[startVertex] = 0f;
        var pq = new PriorityQueue<int, float>();
        pq.Enqueue(startVertex, 0f);

        while (pq.TryDequeue(out int u, out float du))
        {
            if (du > dist[u]) continue;
            if (u == endVertex) break;

            var list = adj[u];
            for (int i = 0; i < list.Count; i++)
            {
                var (v, w) = list[i];
                float nd = du + w;
                if (nd < dist[v])
                {
                    dist[v] = nd;
                    prev[v] = u;
                    pq.Enqueue(v, nd);
                }
            }
        }

        if (prev[endVertex] < 0) return path;
        for (int cur = endVertex; cur >= 0; cur = prev[cur])
            path.Add(cur);
        path.Reverse();
        return path;
    }

    /// Face-center Dijkstra shortest path across shared edges between two faces.
    public static List<int> ShortestPathFaces(
        IReadOnlyList<Num> pos,
        IReadOnlyList<int[]> faces,
        int startFace,
        int endFace)
    {
        var path = new List<int>();
        if (pos == null || faces == null) return path;
        int fn = faces.Count;
        if (startFace < 0 || startFace >= fn || endFace < 0 || endFace >= fn) return path;
        if (startFace == endFace) { path.Add(startFace); return path; }

        var centers = new Num[fn];
        var edgeToFaces = new Dictionary<(int A, int B), List<int>>();

        for (int f = 0; f < fn; f++)
        {
            var fc = faces[f];
            if (fc == null || fc.Length == 0) continue;
            Num c = Num.Zero;
            int valid = 0;
            for (int k = 0; k < fc.Length; k++)
            {
                int a = fc[k];
                if (a >= 0 && a < pos.Count) { c += pos[a]; valid++; }
                int b = fc[(k + 1) % fc.Length];
                if (a >= 0 && a < pos.Count && b >= 0 && b < pos.Count && a != b)
                {
                    var key = EdgeKey(a, b);
                    (edgeToFaces.TryGetValue(key, out var list) ? list : edgeToFaces[key] = new List<int>(2)).Add(f);
                }
            }
            if (valid > 0) centers[f] = c / valid;
        }

        var adj = new List<(int To, float Dist)>[fn];
        for (int i = 0; i < fn; i++) adj[i] = new List<(int, float)>();
        var seenPairs = new HashSet<(int A, int B)>();

        foreach (var list in edgeToFaces.Values)
        {
            for (int i = 0; i < list.Count; i++)
                for (int j = i + 1; j < list.Count; j++)
                {
                    int f0 = list[i], f1 = list[j];
                    if (f0 == f1 || !seenPairs.Add(EdgeKey(f0, f1))) continue;
                    float d = MathF.Max(1e-6f, Num.Distance(centers[f0], centers[f1]));
                    adj[f0].Add((f1, d));
                    adj[f1].Add((f0, d));
                }
        }

        var dist = new float[fn];
        var prev = new int[fn];
        Array.Fill(dist, float.PositiveInfinity);
        Array.Fill(prev, -1);

        dist[startFace] = 0f;
        var pq = new PriorityQueue<int, float>();
        pq.Enqueue(startFace, 0f);

        while (pq.TryDequeue(out int u, out float du))
        {
            if (du > dist[u]) continue;
            if (u == endFace) break;
            var list = adj[u];
            for (int i = 0; i < list.Count; i++)
            {
                var (v, w) = list[i];
                float nd = du + w;
                if (nd < dist[v])
                {
                    dist[v] = nd;
                    prev[v] = u;
                    pq.Enqueue(v, nd);
                }
            }
        }

        if (prev[endFace] < 0) return path;
        for (int cur = endFace; cur >= 0; cur = prev[cur])
            path.Add(cur);
        path.Reverse();
        return path;
    }

    /// Walks opposite edges across adjacent quads from the seed edge(s).
    public static HashSet<(int A, int B)> EdgeRing(
        IReadOnlyList<int[]> faces,
        IReadOnlyList<(int A, int B)> seedEdges)
    {
        var ring = new HashSet<(int A, int B)>();
        if (faces == null || seedEdges == null || seedEdges.Count == 0) return ring;

        // Map undirected edges to incident quad faces.
        var edgeQuads = new Dictionary<(int A, int B), List<int>>();
        for (int f = 0; f < faces.Count; f++)
        {
            var fc = faces[f];
            if (fc == null || fc.Length != 4) continue;
            for (int k = 0; k < 4; k++)
            {
                var key = EdgeKey(fc[k], fc[(k + 1) & 3]);
                (edgeQuads.TryGetValue(key, out var list) ? list : edgeQuads[key] = new List<int>(2)).Add(f);
            }
        }

        var queue = new Queue<(int A, int B)>();
        for (int i = 0; i < seedEdges.Count; i++)
        {
            var (a, b) = seedEdges[i];
            if (a == b || a < 0 || b < 0) continue;
            var key = EdgeKey(a, b);
            if (ring.Add(key)) queue.Enqueue(key);
        }

        while (queue.Count > 0)
        {
            var edge = queue.Dequeue();
            if (!edgeQuads.TryGetValue(edge, out var quads)) continue;

            for (int q = 0; q < quads.Count; q++)
            {
                var fc = faces[quads[q]];
                for (int k = 0; k < 4; k++)
                {
                    if (EdgeKey(fc[k], fc[(k + 1) & 3]) == edge)
                    {
                        var opp = EdgeKey(fc[(k + 2) & 3], fc[(k + 3) & 3]);
                        if (ring.Add(opp)) queue.Enqueue(opp);
                        break;
                    }
                }
            }
        }

        return ring;
    }

    /// Returns all boundary edges of the selected face region (edges shared by exactly 1 selected face).
    public static HashSet<(int A, int B)> RegionToBoundaryLoop(
        IReadOnlyList<int[]> faces,
        ICollection<int> selectedFaces)
    {
        var boundary = new HashSet<(int A, int B)>();
        if (faces == null || selectedFaces == null || selectedFaces.Count == 0) return boundary;

        var counts = new Dictionary<(int A, int B), int>();
        var visitedFaces = new HashSet<int>();
        foreach (int f in selectedFaces)
        {
            if (f < 0 || f >= faces.Count || !visitedFaces.Add(f)) continue;
            var fc = faces[f];
            if (fc == null || fc.Length < 2) continue;
            for (int k = 0; k < fc.Length; k++)
            {
                int a = fc[k], b = fc[(k + 1) % fc.Length];
                if (a == b) continue;
                var key = EdgeKey(a, b);
                counts[key] = counts.TryGetValue(key, out int c) ? c + 1 : 1;
            }
        }

        foreach (var kv in counts)
            if (kv.Value == 1) boundary.Add(kv.Key);

        return boundary;
    }

    /// Grows (adds 1-ring vertex neighbors) or shrinks (removes vertices adjacent to any unselected vertex) a vertex selection.
    public static HashSet<int> GrowOrShrinkVertices(
        IReadOnlyList<int[]> faces,
        ICollection<int> selectedVertices,
        bool grow)
    {
        var result = new HashSet<int>();
        if (faces == null || selectedVertices == null || selectedVertices.Count == 0) return result;

        var sel = new HashSet<int>(selectedVertices);
        var adj = new Dictionary<int, HashSet<int>>();

        for (int f = 0; f < faces.Count; f++)
        {
            var fc = faces[f];
            if (fc == null || fc.Length < 2) continue;
            for (int k = 0; k < fc.Length; k++)
            {
                int a = fc[k], b = fc[(k + 1) % fc.Length];
                if (a == b) continue;
                if (sel.Contains(a) || sel.Contains(b))
                {
                    (adj.TryGetValue(a, out var sa) ? sa : adj[a] = new HashSet<int>()).Add(b);
                    (adj.TryGetValue(b, out var sb) ? sb : adj[b] = new HashSet<int>()).Add(a);
                }
            }
        }

        if (grow)
        {
            foreach (int v in sel)
            {
                result.Add(v);
                if (adj.TryGetValue(v, out var nbrs))
                    foreach (int nb in nbrs) result.Add(nb);
            }
        }
        else
        {
            foreach (int v in sel)
            {
                if (!adj.TryGetValue(v, out var nbrs) || nbrs.Count == 0) continue;
                bool keep = true;
                foreach (int nb in nbrs)
                    if (!sel.Contains(nb)) { keep = false; break; }
                if (keep) result.Add(v);
            }
        }

        return result;
    }

    /// Selects a repeating pattern of Keep N, Skip M elements from an ordered ID sequence (with optional phase offset).
    public static List<int> CheckerSelectOrdered(
        IReadOnlyList<int> orderedIds,
        int keepCount,
        int skipCount,
        int offset = 0)
    {
        var result = new List<int>();
        if (orderedIds == null || orderedIds.Count == 0) return result;

        int keep = Math.Max(1, keepCount);
        int skip = Math.Max(0, skipCount);
        int period = keep + skip;

        for (int i = 0; i < orderedIds.Count; i++)
        {
            int phase = ((i - offset) % period + period) % period;
            if (phase < keep)
                result.Add(orderedIds[i]);
        }

        return result;
    }

#if !NET8_0_OR_GREATER
    // -------------------------------------------------------------------------
    // Live EditMesh Entry Points (Sprocket Runtime)
    // -------------------------------------------------------------------------

    static void ClearSelection(EditMesh mesh)
    {
        for (int i = 0; i < mesh.vertices.Count; i++) mesh.vertices[i].DisableFlag(ElementFlags.Selected);
        for (int i = 0; i < mesh.edges.Count; i++) mesh.edges[i].DisableFlag(ElementFlags.Selected);
        for (int i = 0; i < mesh.faces.Count; i++) mesh.faces[i].DisableFlag(ElementFlags.Selected);
    }

    static void SelectEdgesAndVerts(EditMesh mesh, MeshTools.View v, HashSet<(int A, int B)> edges)
    {
        ClearSelection(mesh);
        var verts = new HashSet<int>();
        for (int i = 0; i < mesh.edges.Count; i++)
        {
            var e = mesh.edges[i];
            if (e.HasFlag(ElementFlags.Delete)) continue;
            var key = EdgeKey(v.Id(e.v0), v.Id(e.v1));
            if (edges.Contains(key))
            {
                e.EnableFlag(ElementFlags.Selected);
                e.v0.EnableFlag(ElementFlags.Selected);
                e.v1.EnableFlag(ElementFlags.Selected);
                verts.Add(key.A);
                verts.Add(key.B);
            }
        }
        foreach (int p in verts) v.Verts[p].EnableFlag(ElementFlags.Selected);
        mesh.MarkDirty(MeshDirtyFlags.All);
    }

    static void SelectFacesFull(EditMesh mesh, MeshTools.View v, IEnumerable<int> faceIndices)
    {
        ClearSelection(mesh);
        foreach (int f in faceIndices)
        {
            if (f < 0 || f >= v.Faces.Count) continue;
            var face = v.Faces[f];
            face.EnableFlag(ElementFlags.Selected);
            var l = face.firstLoop;
            for (int k = 0; k < face.vertexCount && l != null; k++, l = l.next)
            {
                l.vertex.EnableFlag(ElementFlags.Selected);
                l.edge.EnableFlag(ElementFlags.Selected);
            }
        }
        mesh.MarkDirty(MeshDirtyFlags.All);
    }

    static void SelectVerticesAndInduced(EditMesh mesh, MeshTools.View v, HashSet<int> verts)
    {
        ClearSelection(mesh);
        foreach (int p in verts)
            if (p >= 0 && p < v.Verts.Count) v.Verts[p].EnableFlag(ElementFlags.Selected);

        for (int i = 0; i < mesh.edges.Count; i++)
        {
            var e = mesh.edges[i];
            if (e.HasFlag(ElementFlags.Delete)) continue;
            if (verts.Contains(v.Id(e.v0)) && verts.Contains(v.Id(e.v1)))
                e.EnableFlag(ElementFlags.Selected);
        }

        for (int f = 0; f < v.Faces.Count; f++)
        {
            var fc = v.Corners[f];
            bool all = fc.Length > 0;
            for (int k = 0; k < fc.Length; k++)
                if (!verts.Contains(fc[k])) { all = false; break; }
            if (all) v.Faces[f].EnableFlag(ElementFlags.Selected);
        }
        mesh.MarkDirty(MeshDirtyFlags.All);
    }

    internal static (bool Done, string Message) ApplyRelaxToMesh(
        EditMesh mesh, int iterations = 5, float strength = 0.6f, bool lockBoundary = true)
    {
        var v = new MeshTools.View(mesh);
        if (v.SelectedPoints.Count == 0) return (false, "select vertices, edges, or faces first");

        var moved = RelaxTaubin(v.Pos, v.Corners, v.SelectedPoints, iterations, strength, lockBoundary);
        if (moved.Count == 0) return (false, "no movable vertices in selection (try unlocking boundary)");

        foreach (var (idx, p) in moved)
            v.Verts[idx].position = new Vector3(p.X, p.Y, p.Z);

        mesh.MarkDirty(MeshDirtyFlags.All);
        return (true, $"relaxed {moved.Count} vertices ({iterations} iters, {MathF.Round(strength * 100f):0}%)");
    }

    internal static (bool Done, string Message) ApplySpaceToMesh(EditMesh mesh)
    {
        var v = new MeshTools.View(mesh);
        if (v.SelectedEdges.Count < 2) return (false, "select an edge chain of at least 2 edges");

        var moved = SpaceArcLength(v.Pos, v.SelectedEdges);
        if (moved.Count == 0) return (false, "no interior vertices to space along selected edges");

        foreach (var (idx, p) in moved)
            v.Verts[idx].position = new Vector3(p.X, p.Y, p.Z);

        mesh.MarkDirty(MeshDirtyFlags.All);
        return (true, $"spaced {moved.Count} interior vertices uniformly");
    }

    internal static (bool Done, string Message) ApplyArcBendToMesh(
        EditMesh mesh, float archMeters, int directionMode)
    {
        var v = new MeshTools.View(mesh);
        if (v.SelectedEdges.Count < 2) return (false, "select an edge chain of at least 2 edges");

        var moved = ArcBend(v.Pos, v.Corners, v.SelectedEdges, archMeters, directionMode);
        if (moved.Count == 0) return (false, "no interior vertices to bend along selected edges");

        foreach (var (idx, p) in moved)
            v.Verts[idx].position = new Vector3(p.X, p.Y, p.Z);

        mesh.MarkDirty(MeshDirtyFlags.All);
        return (true, $"bent {moved.Count} vertices by {archMeters * 1000f:0.#} mm");
    }

    internal static void RunRelax(PlateStructureEditor e, int iterations = 5, float strength = 0.6f, bool lockBoundary = true) =>
        MeshTools.Run(e, "LoopTools Relax", mesh => ApplyRelaxToMesh(mesh, iterations, strength, lockBoundary));

    internal static void RunSpace(PlateStructureEditor e) =>
        MeshTools.Run(e, "LoopTools Space", ApplySpaceToMesh);

    internal static void RunArcBend(PlateStructureEditor e, float archMeters, int directionMode) =>
        MeshTools.Run(e, "LoopTools Arc Bend", mesh => ApplyArcBendToMesh(mesh, archMeters, directionMode));

    internal static void RunShortestPath(PlateStructureEditor e) =>
        MeshTools.Run(e, "Shortest path", mesh =>
        {
            var v = new MeshTools.View(mesh);

            // Face mode: exactly 2 selected faces
            if (v.SelectedFaces.Count == 2)
            {
                var fArr = v.SelectedFaces.ToArray();
                var path = ShortestPathFaces(v.Pos, v.Corners, fArr[0], fArr[1]);
                if (path.Count == 0) return (false, "no face path connects the 2 selected faces");
                SelectFacesFull(mesh, v, path);
                return (true, $"selected shortest path of {path.Count} faces");
            }

            // Vertex mode: exactly 2 selected vertices
            if (v.SelectedPoints.Count == 2)
            {
                var pArr = v.SelectedPoints.ToArray();
                var path = ShortestPathVertices(v.Pos, v.Corners, pArr[0], pArr[1]);
                if (path.Count < 2) return (false, "no edge path connects the 2 selected vertices");
                var edges = new HashSet<(int A, int B)>();
                for (int i = 0; i + 1 < path.Count; i++) edges.Add(EdgeKey(path[i], path[i + 1]));
                SelectEdgesAndVerts(mesh, v, edges);
                return (true, $"selected shortest path of {path.Count - 1} edges");
            }

            // Edge mode: exactly 2 selected edges -> connect their closest endpoints
            if (v.SelectedEdges.Count == 2)
            {
                var e0 = v.SelectedEdges[0];
                var e1 = v.SelectedEdges[1];
                var pairs = new (int S, int T)[] { (e0.A, e1.A), (e0.A, e1.B), (e0.B, e1.A), (e0.B, e1.B) };
                List<int>? bestPath = null;
                float bestLen = float.PositiveInfinity;
                foreach (var (s, t) in pairs)
                {
                    var cand = ShortestPathVertices(v.Pos, v.Corners, s, t);
                    if (cand.Count == 0) continue;
                    float len = 0f;
                    for (int i = 0; i + 1 < cand.Count; i++) len += Num.Distance(v.Pos[cand[i]], v.Pos[cand[i + 1]]);
                    if (len < bestLen) { bestLen = len; bestPath = cand; }
                }
                if (bestPath == null) return (false, "no path connects the 2 selected edges");
                var edges = new HashSet<(int A, int B)> { EdgeKey(e0.A, e0.B), EdgeKey(e1.A, e1.B) };
                for (int i = 0; i + 1 < bestPath.Count; i++) edges.Add(EdgeKey(bestPath[i], bestPath[i + 1]));
                SelectEdgesAndVerts(mesh, v, edges);
                return (true, $"selected shortest path of {edges.Count} edges");
            }

            return (false, "select exactly 2 vertices, 2 edges, or 2 faces");
        });

    internal static void RunEdgeRing(PlateStructureEditor e) =>
        MeshTools.Run(e, "Select edge ring", mesh =>
        {
            var v = new MeshTools.View(mesh);
            if (v.SelectedEdges.Count == 0) return (false, "select at least 1 edge first");
            var ring = EdgeRing(v.Corners, v.SelectedEdges);
            if (ring.Count == 0) return (false, "no edge ring found");
            SelectEdgesAndVerts(mesh, v, ring);
            return (true, $"selected edge ring ({ring.Count} edges)");
        });

    internal static void RunBoundaryLoop(PlateStructureEditor e) =>
        MeshTools.Run(e, "Region to boundary loop", mesh =>
        {
            var v = new MeshTools.View(mesh);
            if (v.SelectedFaces.Count == 0) return (false, "select one or more faces first");
            var boundary = RegionToBoundaryLoop(v.Corners, v.SelectedFaces);
            if (boundary.Count == 0) return (false, "selected faces have no open boundary");
            SelectEdgesAndVerts(mesh, v, boundary);
            return (true, $"selected boundary loop ({boundary.Count} edges)");
        });

    internal static void RunGrow(PlateStructureEditor e) =>
        MeshTools.Run(e, "Grow selection", mesh =>
        {
            var v = new MeshTools.View(mesh);
            if (v.SelectedPoints.Count == 0) return (false, "select vertices, edges, or faces first");
            var grown = GrowOrShrinkVertices(v.Corners, v.SelectedPoints, grow: true);
            SelectVerticesAndInduced(mesh, v, grown);
            return (true, $"grew selection to {grown.Count} vertices");
        });

    internal static void RunShrink(PlateStructureEditor e) =>
        MeshTools.Run(e, "Shrink selection", mesh =>
        {
            var v = new MeshTools.View(mesh);
            if (v.SelectedPoints.Count == 0) return (false, "select vertices, edges, or faces first");
            var shrunk = GrowOrShrinkVertices(v.Corners, v.SelectedPoints, grow: false);
            SelectVerticesAndInduced(mesh, v, shrunk);
            return (true, $"shrank selection to {shrunk.Count} vertices");
        });

    internal static (bool Done, string Message) ApplyCheckerSelectToMesh(
        EditMesh mesh, int keep = 1, int skip = 1, int offset = 0)
    {
        var v = new MeshTools.View(mesh);

        // 1. Face strip/grid ordering via BFS across shared edges of selected faces.
        if (v.SelectedFaces.Count >= 2)
        {
            var selFaceSet = new HashSet<int>(v.SelectedFaces);
            var edgeFaces = new Dictionary<(int A, int B), List<int>>();
            foreach (int f in v.SelectedFaces)
            {
                var fc = v.Corners[f];
                for (int k = 0; k < fc.Length; k++)
                {
                    var key = EdgeKey(fc[k], fc[(k + 1) % fc.Length]);
                    (edgeFaces.TryGetValue(key, out var list) ? list : edgeFaces[key] = new List<int>(2)).Add(f);
                }
            }
            var fAdj = new Dictionary<int, List<int>>(v.SelectedFaces.Count);
            foreach (int f in v.SelectedFaces) fAdj[f] = new List<int>();
            foreach (var list in edgeFaces.Values)
            {
                if (list.Count < 2) continue;
                for (int i = 0; i < list.Count; i++)
                    for (int j = i + 1; j < list.Count; j++)
                    {
                        fAdj[list[i]].Add(list[j]);
                        fAdj[list[j]].Add(list[i]);
                    }
            }

            // Walk connected components starting from degree-1 ends when possible (clean strip order).
            var ordered = new List<int>(v.SelectedFaces.Count);
            var visited = new HashSet<int>();
            var seeds = v.SelectedFaces.OrderBy(f => fAdj[f].Count).ThenBy(f => f).ToList();
            foreach (int start in seeds)
            {
                if (!visited.Add(start)) continue;
                var q = new Queue<int>();
                q.Enqueue(start);
                while (q.Count > 0)
                {
                    int cur = q.Dequeue();
                    ordered.Add(cur);
                    foreach (int nb in fAdj[cur].OrderBy(x => x))
                        if (selFaceSet.Contains(nb) && visited.Add(nb)) q.Enqueue(nb);
                }
            }

            var kept = CheckerSelectOrdered(ordered, keep, skip, offset);
            SelectFacesFull(mesh, v, kept);
            return (true, $"checker-selected {kept.Count} of {ordered.Count} faces (keep {keep}, skip {skip})");
        }

        // 2. Edge chain ordering.
        if (v.SelectedEdges.Count >= 2)
        {
            var chains = TraceEdgeChains(v.SelectedEdges);
            var orderedEdges = new List<(int A, int B)>();
            foreach (var (verts, closed) in chains)
            {
                int edgeCount = closed ? verts.Count : verts.Count - 1;
                for (int i = 0; i < edgeCount; i++)
                    orderedEdges.Add(EdgeKey(verts[i], verts[(i + 1) % verts.Count]));
            }
            var indices = Enumerable.Range(0, orderedEdges.Count).ToList();
            var keptIdx = CheckerSelectOrdered(indices, keep, skip, offset);
            var keptEdges = new HashSet<(int A, int B)>();
            foreach (int idx in keptIdx) keptEdges.Add(orderedEdges[idx]);
            SelectEdgesAndVerts(mesh, v, keptEdges);
            return (true, $"checker-selected {keptEdges.Count} of {orderedEdges.Count} edges (keep {keep}, skip {skip})");
        }

        // 3. Vertex fallback.
        if (v.SelectedPoints.Count >= 2)
        {
            var ordered = v.SelectedPoints.OrderBy(p => p).ToList();
            var kept = new HashSet<int>(CheckerSelectOrdered(ordered, keep, skip, offset));
            SelectVerticesAndInduced(mesh, v, kept);
            return (true, $"checker-selected {kept.Count} of {ordered.Count} vertices (keep {keep}, skip {skip})");
        }

        return (false, "select at least 2 faces, edges, or vertices first");
    }

    internal static void RunCheckerSelect(PlateStructureEditor e, int keep = 1, int skip = 1, int offset = 0) =>
        MeshTools.Run(e, "Checker select", mesh => ApplyCheckerSelectToMesh(mesh, keep, skip, offset));
#endif
}
