using System.Numerics;

namespace SprocketQoL;

/// Interpolation / operation mode for Bridge & Loft 2.0/3.0.
public enum BridgeMode { Surface = 0, Spline = 1, Linear = 2, Weld = 3, CanvasBoot = 4 }

/// Direction mode for Profile Bulge / Pinch displacement.
public enum BulgeDirection { Auto = 0, Flip = 1, UpY = 2, SideX = 3, ForwardZ = 4 }

/// Options controlling BridgeEdges, BridgeFaces, Multi-Loop Loft, Weld Loops, Canvas Boot, and Grid Fill.
/// `ArchOffset` is in local strip frame: X = lateral sweep (m), Y = outward normal arch (m), Z = span peak lean (-1..+1).
public readonly record struct BridgeOptions(
    int Cuts = 4,
    float Smoothness = 1f,
    float Bulge = 0f,
    int Twist = 0,
    BridgeMode Mode = BridgeMode.Surface,
    float MergeFactor = 0.5f,
    bool ClosedLoft = false,
    bool FlipSmooth = false,
    BulgeDirection BulgeDir = BulgeDirection.Auto,
    float StartAngleDeg = 0f,
    float EndAngleDeg = 0f,
    Vector3 ArchOffset = default,
    float ProfileShape = 0f,
    float BootSlack = 1.18f,
    int BootPleats = 3);

/// Bridge, Multi-Loop Loft & Grid Fill 3.0 geometry engine (pure System.Numerics, offline-testable).
public static class BridgeLoft
{
    /// Local 3D strip frame for viewport curve gizmos and context-aware popup controls.
    public sealed record StripFrame(
        Vector3 Center,
        Vector3 Right,
        Vector3 Normal,
        Vector3 Span,
        float Gap,
        Vector3 StartPivot,
        Vector3 EndPivot,
        Vector3 StartHingeAxis,
        Vector3 EndHingeAxis,
        bool IsClosed,
        int ChainCount);

    /// Computes the 3D local strip frame `(Right, Normal, Span)` and start/end hinge pivots & axes
    /// for either an Edges-mode or Faces-mode Bridge selection (2 chains or 3+ ribs).
    public static StripFrame? ComputeStripFrame(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        IEnumerable<(int A, int B)> edges,
        IReadOnlyCollection<int>? selectedFaces = null,
        IReadOnlyDictionary<int, int>? twins = null)
    {
        List<MeshPlans.Chain> chains;
        HashSet<int>? ignoreFaces = null;

        if (selectedFaces != null && selectedFaces.Count >= 2)
        {
            var selSet = selectedFaces.Where(f => f >= 0 && f < faces.Count).ToHashSet();
            var islands = PartitionFaceIslands(faces, selSet);
            if (islands.Count < 2) return null;
            var loops = new List<(HashSet<int> Faces, MeshPlans.Chain Loop)>();
            foreach (var isl in islands)
            {
                if (!TryExtractIslandBoundary(faces, isl, out var loop, out _)) return null;
                loops.Add((isl, new MeshPlans.Chain(loop, Closed: true)));
            }
            if (twins != null && loops.Count >= 4 && loops.Count % 2 == 0)
            {
                var ll = loops.Select(x => x.Loop).ToList();
                if (TrySplitMirrorChains(pos, ll, twins, out var one))
                {
                    var picked = one.ToHashSet();
                    loops = loops.Where(x => picked.Contains(x.Loop)).ToList();
                }
            }
            ignoreFaces = loops.SelectMany(x => x.Faces).ToHashSet();
            chains = loops.Select(x => x.Loop).ToList();
        }
        else
        {
            var distinct = edges.Select(e => MeshPlans.Key(e.A, e.B)).Where(e => e.Item1 != e.Item2).Distinct().ToList();
            chains = MeshPlans.Chains(distinct, out string? why);
            if (why != null || chains.Count == 0) return null;
            if (twins != null && chains.Count >= 4 && chains.Count % 2 == 0 && TrySplitMirrorChains(pos, chains, twins, out var oneSide))
                chains = oneSide;
        }

        if (chains.Count == 1)
        {
            var pts = chains[0].Points;
            if (pts.Count < 3) return null;
            var center = MeshPlans.Middle(pos, pts);
            var nrm = MeshPlans.Newell(pos, pts);
            nrm = nrm.LengthSquared() > 1e-12f ? Vector3.Normalize(nrm) : Vector3.UnitY;
            var rVec = pos[pts[0]] - center;
            rVec -= nrm * Vector3.Dot(rVec, nrm);
            var right = rVec.LengthSquared() > 1e-12f ? Vector3.Normalize(rVec) : OrthoAxis(nrm);
            var span = Vector3.Normalize(Vector3.Cross(nrm, right));
            float radius = pts.Average(v => Vector3.Distance(pos[v], center));
            return new StripFrame(center, right, nrm, span, radius * 2f, center - span * radius, center + span * radius, right, right, chains[0].Closed, 1);
        }

        if (chains.Count > 2)
            chains = OrderChainsAlongSpine(pos, chains, closedLoft: false);

        bool closed = chains[0].Closed;
        var pa = chains[0].Points.ToArray();
        var listedQ = chains[^1].Points.ToArray();
        var edgeFaces = FilteredEdgeFaces(faces, ignoreFaces);
        var faceP = FacesAlongChain(pa, closed, edgeFaces);
        var faceQListed = FacesAlongChain(listedQ, closed, edgeFaces);
        var (qa, cp, cq, gap, _, _) = AlignSecondChain(pos, faces, pa, faceP, listedQ, faceQListed, closed, twist: 0);
        var faceQ = FacesAlongChain(qa, closed, edgeFaces);

        Vector3 spanDir = gap > 1e-6f ? (cq - cp) / gap : Vector3.UnitZ;
        // Infer strip forward winding so Normal always points along the strip's outward normal.
        bool forward = InferFastForward(pos, faces, pa, faceP, qa, faceQ, closed);
        Vector3 stripNormal = EstimateStripNormal(pos, pa, qa, closed, forward, spanDir);
        Vector3 rightDir = Vector3.Cross(stripNormal, spanDir);
        rightDir = rightDir.LengthSquared() > 1e-12f ? Vector3.Normalize(rightDir) : OrthoAxis(spanDir);
        stripNormal = Vector3.Normalize(Vector3.Cross(spanDir, rightDir));

        Vector3 startHinge = ChainHingeAxis(pos, pa, closed, rightDir);
        Vector3 endHinge = ChainHingeAxis(pos, qa, closed, rightDir);

        return new StripFrame(
            Center: (cp + cq) * 0.5f,
            Right: rightDir,
            Normal: stripNormal,
            Span: spanDir,
            Gap: gap,
            StartPivot: cp,
            EndPivot: cq,
            StartHingeAxis: startHinge,
            EndHingeAxis: endHinge,
            IsClosed: closed,
            ChainCount: chains.Count);
    }
    /// Bridge two open/closed edge chains (equal OR unequal vertex counts), loft across 3+ chains/loops,
    /// weld two boundary chains directly together (Mode == Weld), or Grid Fill a single closed loop.
    public static MeshPlans.Rebuild BridgeEdges(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        IEnumerable<(int A, int B)> edges,
        BridgeOptions opt,
        IReadOnlyDictionary<int, int>? twins = null) =>
        BridgeEdgesCore(pos, faces, edges, opt, twins, legacyStrict: false);

    /// Legacy-compatible entry point used by MeshPlans.Bridge so existing refusal contracts stay intact.
    internal static MeshPlans.Rebuild BridgeEdgesLegacy(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        IEnumerable<(int A, int B)> edges,
        int cuts,
        float smooth,
        IReadOnlyDictionary<int, int>? twins) =>
        BridgeEdgesCore(pos, faces, edges, new BridgeOptions(Cuts: cuts, Smoothness: smooth), twins, legacyStrict: true);

    static MeshPlans.Rebuild BridgeEdgesCore(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        IEnumerable<(int A, int B)> edges,
        BridgeOptions opt,
        IReadOnlyDictionary<int, int>? twins,
        bool legacyStrict)
    {
        var distinct = edges.Select(e => MeshPlans.Key(e.A, e.B)).Where(e => e.Item1 != e.Item2).Distinct().ToList();
        var chains = MeshPlans.Chains(distinct, out string? why);
        if (why != null) return MeshPlans.Rebuild.Fail(why);

        // Mirror twin-set separation: when 2K (K >= 2) chains are selected with Mirror on and every chain has a distinct
        // mirror twin chain, solve one side's K chains and mirror the result cleanly.
        bool mirrorPair = false;
        if (twins != null && chains.Count >= 4 && chains.Count % 2 == 0)
        {
            if (TrySplitMirrorChains(pos, chains, twins, out var oneSide))
            {
                chains = oneSide;
                mirrorPair = true;
            }
            else if (legacyStrict && chains.Count == 4)
            {
                return MeshPlans.Rebuild.Fail("select two chains of edges (with Mirror on, one side is enough)");
            }
        }

        // Single closed loop -> delegate to curved Quad Grid Fill!
        if (!legacyStrict && chains.Count == 1 && chains[0].Closed)
            return GridFillLoop(pos, faces, chains[0].Points, opt.Smoothness, opt.Twist, twins, opt.FlipSmooth);

        if (chains.Count < 2)
            return MeshPlans.Rebuild.Fail("select two chains of edges with a gap between them");

        if (legacyStrict && chains.Count != 2)
            return MeshPlans.Rebuild.Fail($"select two chains of edges, not {chains.Count}");

        if (chains.Any(c => c.Closed != chains[0].Closed))
            return MeshPlans.Rebuild.Fail("one chain is a closed loop and the other isn't");

        if (legacyStrict && chains[0].Points.Count != chains[1].Points.Count)
            return MeshPlans.Rebuild.Fail($"the two chains need as many points each ({chains[0].Points.Count} and {chains[1].Points.Count})");

        if (opt.Mode == BridgeMode.Weld)
        {
            if (chains.Count != 2)
                return MeshPlans.Rebuild.Fail("Merge / Weld mode needs two chains of edges");
            var welded = WeldTwoChains(pos, faces, chains[0], chains[1], opt);
            if (welded.Why != null) return welded;
            var used = chains[0].Points.Concat(chains[1].Points).ToHashSet();
            return ApplyMirror(pos, faces, welded, used, twins, mirrorPair);
        }

        MeshPlans.Rebuild plan = chains.Count == 2
            ? BridgeTwoChains(pos, faces, chains[0], chains[1], opt, legacyStrict, ignoreFaces: null)
            : LoftMultipleChains(pos, faces, chains, opt, ignoreFaces: null);

        if (plan.Why != null) return plan;
        var allUsed = chains.SelectMany(c => c.Points).ToHashSet();
        return ApplyMirror(pos, faces, plan, allUsed, twins, mirrorPair);
    }

    // ---------- Face-to-Face Bridge (Tunnel Punching & Solid Struts) ----------

    /// Bridge or loft between 2+ selected face islands: extracts each island's outer boundary loop,
    /// schedules the selected cap faces for deletion, and bridges between them (inward normals for
    /// opposing shell walls/tunnels, outward normals for solid struts).
    public static MeshPlans.Rebuild BridgeFaces(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        IReadOnlyCollection<int> selectedFaces,
        BridgeOptions opt,
        IReadOnlyDictionary<int, int>? twins = null)
    {
        if (selectedFaces.Count == 0)
            return MeshPlans.Rebuild.Fail("select at least two faces (or face groups) to bridge");
        if (selectedFaces.Any(f => f < 0 || f >= faces.Count))
            return MeshPlans.Rebuild.Fail("select faces on the current mesh");

        var selectedSet = selectedFaces.ToHashSet();
        var islands = PartitionFaceIslands(faces, selectedSet);
        if (islands.Count < 2)
            return MeshPlans.Rebuild.Fail("select at least two separate faces (or face groups) to bridge");

        var islandLoops = new List<(HashSet<int> Faces, MeshPlans.Chain Loop)>();
        foreach (var island in islands)
        {
            if (!TryExtractIslandBoundary(faces, island, out var loop, out string? err))
                return MeshPlans.Rebuild.Fail(err!);
            islandLoops.Add((island, new MeshPlans.Chain(loop, Closed: true)));
        }

        // Mirror twin-set separation for face islands.
        bool mirrorPair = false;
        if (twins != null && islandLoops.Count >= 4 && islandLoops.Count % 2 == 0)
        {
            var loopList = islandLoops.Select(x => x.Loop).ToList();
            if (TrySplitMirrorChains(pos, loopList, twins, out var oneSide))
            {
                var picked = oneSide.ToHashSet();
                islandLoops = islandLoops.Where(x => picked.Contains(x.Loop)).ToList();
                mirrorPair = true;
            }
        }

        var removeFaces = islandLoops.SelectMany(x => x.Faces).ToHashSet();
        var chains = islandLoops.Select(x => x.Loop).ToList();

        MeshPlans.Rebuild plan = opt.Mode == BridgeMode.Weld
            ? (chains.Count == 2
                ? WeldTwoChains(pos, faces, chains[0], chains[1], opt, removeFaces)
                : MeshPlans.Rebuild.Fail("Merge / Weld mode needs two face groups"))
            : (chains.Count == 2
                ? BridgeTwoChains(pos, faces, chains[0], chains[1], opt, legacyStrict: false, ignoreFaces: removeFaces)
                : LoftMultipleChains(pos, faces, chains, opt, ignoreFaces: removeFaces));

        if (plan.Why != null) return plan;

        // Combine deleted cap faces with any faces removed by the bridge/weld step.
        var combinedRemove = removeFaces.Concat(plan.Remove).Distinct().ToList();
        var combined = plan with { Remove = combinedRemove };

        var allUsed = chains.SelectMany(c => c.Points)
            .Concat(removeFaces.SelectMany(f => faces[f]))
            .ToHashSet();
        return ApplyMirror(pos, faces, combined, allUsed, twins, mirrorPair);
    }

    // ---------- Curved Quad Grid Fill ----------

    /// Fill a single closed boundary loop with a structured Coons-patch quad grid curved smoothly
    /// to match surrounding plate normals (odd counts cleanly emit 1 corner triangle + even quad grid).
    public static MeshPlans.Rebuild GridFillLoop(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        IReadOnlyList<int> loop,
        float smoothness = 0.5f,
        int offset = 0,
        IReadOnlyDictionary<int, int>? twins = null,
        bool flipSmooth = false)
    {
        if (loop.Count < 3)
            return MeshPlans.Rebuild.Fail("select a closed loop of at least 3 edges");
        if (loop.Distinct().Count() != loop.Count || loop.Any(v => v < 0 || v >= pos.Count))
            return MeshPlans.Rebuild.Fail("the loop has invalid or repeated points");

        var edgeFaces = MeshPlans.EdgeFaces(faces);
        int m = loop.Count;
        var adjFaces = new int[m];
        for (int i = 0; i < m; i++)
        {
            int a = loop[i], b = loop[(i + 1) % m];
            if (edgeFaces.TryGetValue(MeshPlans.Key(a, b), out var fl))
            {
                if (fl.Count >= 2)
                    return MeshPlans.Rebuild.Fail("grid fill needs an open boundary loop (one of these edges already has faces on both sides)");
                adjFaces[i] = fl[0];
            }
            else adjFaces[i] = -1;
        }

        // Determine winding opposite to adjacent faces (so the fill joins them consistently).
        var votes = new List<bool>();
        for (int i = 0; i < m; i++)
        {
            if (adjFaces[i] < 0) continue;
            votes.Add(FaceRuns(faces[adjFaces[i]], loop[i], loop[(i + 1) % m]));
        }
        if (votes.Distinct().Count() > 1)
            return MeshPlans.Rebuild.Fail("faces around this loop have inconsistent winding");

        // If adjacent faces run loop[i] -> loop[i+1], our fill must run loop[i+1] -> loop[i] (reversed).
        bool reverseLoop = votes.Count > 0 && votes[0];
        var ordered = reverseLoop ? loop.Reverse().ToList() : loop.ToList();
        var adjOrdered = new int[m];
        for (int i = 0; i < m; i++)
        {
            int a = ordered[i], b = ordered[(i + 1) % m];
            adjOrdered[i] = edgeFaces.TryGetValue(MeshPlans.Key(a, b), out var fl) && fl.Count == 1 ? fl[0] : -1;
        }

        int fallbackSource = adjOrdered.FirstOrDefault(f => f >= 0, -1);
        if (fallbackSource < 0)
            fallbackSource = NearestFace(pos, faces, MeshPlans.Middle(pos, ordered));
        if (fallbackSource < 0)
            return MeshPlans.Rebuild.Fail("there's no face on this part to copy settings from");

        // Trivial 3- or 4-edge loop: single face.
        if (m <= 4)
        {
            var single = new MeshPlans.Rebuild(new(), new() { new MeshPlans.NewFace(ordered.ToArray(), fallbackSource) { Strip = true } }, new(), null);
            return ApplyMirror(pos, faces, single, ordered.ToHashSet(), twins, mirrorPair: false);
        }

        var add = new List<MeshPlans.NewFace>();
        var points = new List<MeshPlans.NewPoint>();
        var loopNormal = MeshPlans.Newell(pos, ordered);
        if (loopNormal.LengthSquared() > 1e-18f) loopNormal = Vector3.Normalize(loopNormal);

        // Odd edge count: clip 1 clean corner triangle at the sharpest convex corner to yield an even loop.
        var work = new List<int>(ordered);
        var workAdj = new List<int>(adjOrdered);
        if (work.Count % 2 != 0)
        {
            int bestCorner = 0;
            float bestScore = float.NegativeInfinity;
            for (int i = 0; i < work.Count; i++)
            {
                int prev = work[(i - 1 + work.Count) % work.Count];
                int curr = work[i];
                int next = work[(i + 1) % work.Count];
                var e1 = pos[curr] - pos[prev];
                var e2 = pos[next] - pos[curr];
                if (e1.LengthSquared() < 1e-14f || e2.LengthSquared() < 1e-14f) continue;
                var triN = Vector3.Cross(pos[curr] - pos[prev], pos[next] - pos[prev]);
                if (triN.Length() < MeshPlans.NativeZeroNormal) continue;
                if (loopNormal.LengthSquared() > 0.5f && Vector3.Dot(triN, loopNormal) <= 0) continue;
                float turn = 1f - Vector3.Dot(Vector3.Normalize(e1), Vector3.Normalize(e2));
                if (turn > bestScore) { bestScore = turn; bestCorner = i; }
            }
            int pIdx = (bestCorner - 1 + work.Count) % work.Count;
            int nIdx = (bestCorner + 1) % work.Count;
            int src = workAdj[bestCorner] >= 0 ? workAdj[bestCorner] : (workAdj[pIdx] >= 0 ? workAdj[pIdx] : fallbackSource);
            add.Add(new MeshPlans.NewFace(new[] { work[pIdx], work[bestCorner], work[nIdx] }, src) { Strip = true });
            work.RemoveAt(bestCorner);
            workAdj.RemoveAt(bestCorner);
            if (pIdx >= workAdj.Count) pIdx = workAdj.Count - 1;
            workAdj[pIdx] = -1; // new diagonal has no original adjacent face
        }

        int eCount = work.Count; // even, >= 4
        if (eCount == 4)
        {
            add.Add(new MeshPlans.NewFace(work.ToArray(), fallbackSource) { Strip = true });
            var smallPlan = new MeshPlans.Rebuild(new(), add, points, null);
            return ApplyMirror(pos, faces, smallPlan, ordered.ToHashSet(), twins, mirrorPair: false);
        }

        int half = eCount / 2;
        int uCount = Math.Max(1, half / 2);
        int vCount = half - uCount;

        // Auto-detect the 4 best corners by maximizing turning sharpness at c0, c1, c2, c3.
        var turnScore = new float[eCount];
        for (int i = 0; i < eCount; i++)
        {
            var d1 = pos[work[i]] - pos[work[(i - 1 + eCount) % eCount]];
            var d2 = pos[work[(i + 1) % eCount]] - pos[work[i]];
            if (d1.LengthSquared() > 1e-14f && d2.LengthSquared() > 1e-14f)
                turnScore[i] = 1f - Vector3.Dot(Vector3.Normalize(d1), Vector3.Normalize(d2));
        }
        int bestStart = 0;
        float bestCornerSum = float.NegativeInfinity;
        for (int s = 0; s < eCount; s++)
        {
            float sum = turnScore[s] + turnScore[(s + uCount) % eCount] + turnScore[(s + uCount + vCount) % eCount] + turnScore[(s + 2 * uCount + vCount) % eCount];
            if (sum > bestCornerSum) { bestCornerSum = sum; bestStart = s; }
        }
        int start = ((bestStart + offset) % eCount + eCount) % eCount;

        // Precompute inward-into-hole tangent vectors at each boundary vertex from adjacent faces.
        var inward = new Vector3[eCount];
        for (int i = 0; i < eCount; i++)
            inward[i] = OnwardTangent(pos, faces, work, workAdj, closed: true, i);

        // Extract the 4 sides of the (uCount + 1) x (vCount + 1) grid.
        var grid = new int[uCount + 1, vCount + 1];
        var gridInward = new Vector3[uCount + 1, vCount + 1];
        for (int i = 0; i <= uCount; i++)
        {
            int bIdx = (start + i) % eCount;
            grid[i, 0] = work[bIdx];
            gridInward[i, 0] = inward[bIdx];
            int tIdx = (start + 2 * uCount + vCount - i) % eCount;
            grid[i, vCount] = work[tIdx];
            gridInward[i, vCount] = inward[tIdx];
        }
        for (int j = 0; j <= vCount; j++)
        {
            int rIdx = (start + uCount + j) % eCount;
            grid[uCount, j] = work[rIdx];
            gridInward[uCount, j] = inward[rIdx];
            int lIdx = (start + eCount - j) % eCount;
            grid[0, j] = work[lIdx];
            gridInward[0, j] = inward[lIdx];
        }

        Vector3 c00 = pos[grid[0, 0]], c10 = pos[grid[uCount, 0]], c11 = pos[grid[uCount, vCount]], c01 = pos[grid[0, vCount]];
        float smoothClamped = Math.Clamp(smoothness, 0f, 1.5f);

        for (int i = 1; i < uCount; i++)
        {
            float u = i / (float)uCount;
            float hu0 = u * u * u - 2f * u * u + u;
            float hu1 = u * u * u - u * u;
            for (int j = 1; j < vCount; j++)
            {
                float v = j / (float)vCount;
                float hv0 = v * v * v - 2f * v * v + v;
                float hv1 = v * v * v - v * v;

                Vector3 pb = pos[grid[i, 0]], pt = pos[grid[i, vCount]];
                Vector3 pl = pos[grid[0, j]], pr = pos[grid[uCount, j]];

                // Bilinear Coons patch position.
                Vector3 p = (1f - v) * pb + v * pt + (1f - u) * pl + u * pr
                    - (1f - u) * (1f - v) * c00 - u * (1f - v) * c10 - u * v * c11 - (1f - u) * v * c01;

                // Out-of-plane Hermite curvature matching surrounding plate normals without tangential distortion.
                if (smoothClamped > 1e-4f && loopNormal.LengthSquared() > 0.5f)
                {
                    float spanV = Vector3.Distance(pb, pt);
                    float spanU = Vector3.Distance(pl, pr);
                    float dv = hv0 * Vector3.Dot(gridInward[i, 0], loopNormal) * spanV
                             + hv1 * Vector3.Dot(-gridInward[i, vCount], loopNormal) * spanV;
                    float du = hu0 * Vector3.Dot(gridInward[0, j], loopNormal) * spanU
                             + hu1 * Vector3.Dot(-gridInward[uCount, j], loopNormal) * spanU;
                    float sign = flipSmooth ? -1f : 1f;
                    p += loopNormal * (sign * 0.5f * smoothClamped * (du + dv));
                }

                var blend = NormalizeBlend(new[]
                {
                    (grid[i, 0], (1f - v) * 0.5f),
                    (grid[i, vCount], v * 0.5f),
                    (grid[0, j], (1f - u) * 0.5f),
                    (grid[uCount, j], u * 0.5f),
                });
                grid[i, j] = pos.Count + points.Count;
                points.Add(new MeshPlans.NewPoint(p, blend));
            }
        }

        // Emit structured quads.
        for (int i = 0; i < uCount; i++)
            for (int j = 0; j < vCount; j++)
            {
                int src = fallbackSource;
                if (j == 0 && workAdj[(start + i) % eCount] >= 0) src = workAdj[(start + i) % eCount];
                else if (i == uCount - 1 && workAdj[(start + uCount + j) % eCount] >= 0) src = workAdj[(start + uCount + j) % eCount];
                else if (j == vCount - 1 && workAdj[(start + 2 * uCount + vCount - 1 - i) % eCount] >= 0) src = workAdj[(start + 2 * uCount + vCount - 1 - i) % eCount];
                else if (i == 0 && workAdj[(start + eCount - 1 - j) % eCount] >= 0) src = workAdj[(start + eCount - 1 - j) % eCount];
                add.Add(new MeshPlans.NewFace(new[] { grid[i, j], grid[i + 1, j], grid[i + 1, j + 1], grid[i, j + 1] }, src) { Strip = true });
            }

        var result = new MeshPlans.Rebuild(new(), add, points, null);
        return ApplyMirror(pos, faces, result, ordered.ToHashSet(), twins, mirrorPair: false);
    }

    // ---------- 2-Chain Bridge (Equal & Unequal Vertex Counts + Adaptive Anti-Fold) ----------

    static MeshPlans.Rebuild BridgeTwoChains(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        MeshPlans.Chain p,
        MeshPlans.Chain q,
        BridgeOptions opt,
        bool legacyStrict,
        HashSet<int>? ignoreFaces)
    {
        bool closed = p.Closed;
        int n = p.Points.Count, m = q.Points.Count;
        var pa = p.Points.ToArray();
        var listedQ = q.Points.ToArray();
        var edgeFaces = FilteredEdgeFaces(faces, ignoreFaces);
        int segP = closed ? n : n - 1;
        int segQ = closed ? m : m - 1;

        var faceP = FacesAlongChain(pa, closed, edgeFaces);
        var faceQListed = FacesAlongChain(listedQ, closed, edgeFaces);
        if (faceP.Contains(-2) || faceQListed.Contains(-2))
            return MeshPlans.Rebuild.Fail("bridge from a plate's open edges: one of these edges already has faces on both sides");

        // Align second chain via parallel transport + Twist offset.
        var (qa, cp, cq, gap, tp, tq) = AlignSecondChain(pos, faces, pa, faceP, listedQ, faceQListed, closed, opt.Twist);
        var faceQ = FacesAlongChain(qa, closed, edgeFaces);

        // Determine winding and self-heal opposing unattached plates when allowed.
        var autoFlipRemove = new List<int>();
        var autoFlipAdd = new List<MeshPlans.NewFace>();
        if (!ResolveWinding(pos, faces, pa, faceP, qa, faceQ, closed, legacyStrict, ignoreFaces,
                out bool forward, autoFlipRemove, autoFlipAdd, out string? windErr))
            return MeshPlans.Rebuild.Fail(windErr!);

        int cuts = Math.Clamp(opt.Cuts, 0, 64);
        if (opt.Mode == BridgeMode.CanvasBoot) cuts = Math.Clamp(Math.Max(cuts, 4), 2, 64);
        float smooth = opt.Mode == BridgeMode.Linear ? 0f : Math.Max(0f, opt.Smoothness);
        float bulge = Math.Clamp(opt.Bulge, -1f, 1f);
        bool hasAngles = MathF.Abs(opt.StartAngleDeg) > 0.1f || MathF.Abs(opt.EndAngleDeg) > 0.1f;

        // Compute outward strip normal and rotated departure spine tangents BEFORE Carry/Turned so coplanar
        // facing plates with StartAngleDeg/EndAngleDeg bow smoothly instead of collapsing to a flat line.
        Vector3 spanDir = gap > 1e-6f ? (cq - cp) / gap : Vector3.UnitZ;
        Vector3 stripNormal = EstimateStripNormal(pos, pa, qa, closed, forward, spanDir);
        Vector3 rightDir = Vector3.Cross(stripNormal, spanDir);
        rightDir = rightDir.LengthSquared() > 1e-12f ? Vector3.Normalize(rightDir) : OrthoAxis(spanDir);
        stripNormal = Vector3.Normalize(Vector3.Cross(spanDir, rightDir));

        Vector3 depP = tp.LengthSquared() > 1e-12f ? Vector3.Normalize(tp) : spanDir;
        Vector3 depQ = tq.LengthSquared() > 1e-12f ? Vector3.Normalize(-tq) : -spanDir;
        if (opt.FlipSmooth) { depP = -depP; depQ = -depQ; }
        if (opt.Mode != BridgeMode.Linear && opt.Mode != BridgeMode.CanvasBoot)
        {
            if (MathF.Abs(opt.StartAngleDeg) > 0.1f)
            {
                float a = opt.StartAngleDeg * (MathF.PI / 180f);
                depP = Vector3.Normalize(depP * MathF.Cos(a) + stripNormal * MathF.Sin(a));
            }
            if (MathF.Abs(opt.EndAngleDeg) > 0.1f)
            {
                float b = opt.EndAngleDeg * (MathF.PI / 180f);
                depQ = Vector3.Normalize(depQ * MathF.Cos(b) + stripNormal * MathF.Sin(b));
            }
        }
        // Arrival-tangent sign correction: departure at Q is depQ (pointing back into span), so Hermite arrival is -depQ!
        Vector3 effTp = depP * gap;
        Vector3 effTq = -depQ * gap;
        if (hasAngles && opt.Mode != BridgeMode.Linear && smooth < 0.05f) smooth = 1f;

        // Build rows and stitch faces with adaptive anti-fold clamping.
        if (n == m)
        {
            var span = BuildEqualSpan(pos, faces, pa, faceP, qa, faceQ, closed, cp, cq, gap, effTp, effTq,
                cuts, smooth, bulge, forward, pos.Count, existingPoints: null,
                flipSmooth: opt.FlipSmooth, bulgeDir: opt.BulgeDir,
                startAngleDeg: opt.Mode == BridgeMode.Linear || opt.Mode == BridgeMode.CanvasBoot ? 0f : opt.StartAngleDeg,
                endAngleDeg: opt.Mode == BridgeMode.Linear || opt.Mode == BridgeMode.CanvasBoot ? 0f : opt.EndAngleDeg,
                archOffset: opt.Mode == BridgeMode.CanvasBoot ? Vector3.Zero : opt.ArchOffset,
                profileShape: opt.ProfileShape,
                stripNormal: stripNormal, stripRight: rightDir,
                canvasBoot: opt.Mode == BridgeMode.CanvasBoot, bootSlack: opt.BootSlack, bootPleats: opt.BootPleats);
            if (span.Why != null) return span;
            if (autoFlipRemove.Count > 0)
                return new MeshPlans.Rebuild(autoFlipRemove, autoFlipAdd.Concat(span.Add).ToList(), span.Points, null);
            return span;
        }
        else
        {
            var span = BuildUnequalSpan(pos, faces, pa, faceP, qa, faceQ, closed, cp, cq, gap, effTp, effTq,
                cuts, smooth, bulge, forward, pos.Count, existingPoints: null,
                flipSmooth: opt.FlipSmooth, bulgeDir: opt.BulgeDir,
                startAngleDeg: opt.Mode == BridgeMode.Linear || opt.Mode == BridgeMode.CanvasBoot ? 0f : opt.StartAngleDeg,
                endAngleDeg: opt.Mode == BridgeMode.Linear || opt.Mode == BridgeMode.CanvasBoot ? 0f : opt.EndAngleDeg,
                archOffset: opt.Mode == BridgeMode.CanvasBoot ? Vector3.Zero : opt.ArchOffset,
                profileShape: opt.ProfileShape,
                stripNormal: stripNormal, stripRight: rightDir,
                canvasBoot: opt.Mode == BridgeMode.CanvasBoot, bootSlack: opt.BootSlack, bootPleats: opt.BootPleats);
            if (span.Why != null) return span;
            if (autoFlipRemove.Count > 0)
                return new MeshPlans.Rebuild(autoFlipRemove, autoFlipAdd.Concat(span.Add).ToList(), span.Points, null);
            return span;
        }
    }

    // ---------- Multi-Loop Lofting (3+ Chains / Loops) ----------

    static MeshPlans.Rebuild LoftMultipleChains(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        List<MeshPlans.Chain> rawChains,
        BridgeOptions opt,
        HashSet<int>? ignoreFaces)
    {
        bool closed = rawChains[0].Closed;
        var edgeFaces = FilteredEdgeFaces(faces, ignoreFaces);
        int kCount = rawChains.Count;

        // Validate every rib is an open boundary (or loose).
        foreach (var ch in rawChains)
        {
            var fc = FacesAlongChain(ch.Points.ToArray(), closed, edgeFaces);
            if (fc.Contains(-2))
                return MeshPlans.Rebuild.Fail("loft from open edges: one of these edges already has faces on both sides");
        }

        // Order cross-sections along their minimum-spanning spine.
        var ordered = OrderChainsAlongSpine(pos, rawChains, opt.ClosedLoft);

        // Align each rib to its predecessor along the spine (with Twist applied cumulatively).
        var aligned = new List<int[]> { ordered[0].Points.ToArray() };
        var alignedFaces = new List<int[]> { FacesAlongChain(aligned[0], closed, edgeFaces) };
        for (int k = 1; k < kCount; k++)
        {
            var prev = aligned[k - 1];
            var prevFaces = alignedFaces[k - 1];
            var rawNext = ordered[k].Points.ToArray();
            var rawNextFaces = FacesAlongChain(rawNext, closed, edgeFaces);
            var (nextAligned, _, _, _, _, _) = AlignSecondChain(pos, faces, prev, prevFaces, rawNext, rawNextFaces, closed, opt.Twist);
            aligned.Add(nextAligned);
            alignedFaces.Add(FacesAlongChain(nextAligned, closed, edgeFaces));
        }

        // Determine coherent winding across all spans.
        bool forward = ResolveLoftWinding(pos, faces, aligned, alignedFaces, closed);

        int spanCount = opt.ClosedLoft ? kCount : kCount - 1;
        int cuts = Math.Clamp(opt.Cuts, 0, 32);
        float smooth = opt.Mode == BridgeMode.Linear ? 0f : Math.Max(0f, opt.Smoothness);
        float bulge = Math.Clamp(opt.Bulge, -1f, 1f);

        var allPoints = new List<MeshPlans.NewPoint>();
        var allAdd = new List<MeshPlans.NewFace>();

        for (int s = 0; s < spanCount; s++)
        {
            int idxA = s;
            int idxB = (s + 1) % kCount;
            int[] pa = aligned[idxA], qa = aligned[idxB];
            int[] faceP = alignedFaces[idxA], faceQ = alignedFaces[idxB];

            int[]? prevRib = s > 0 ? aligned[s - 1] : (opt.ClosedLoft ? aligned[kCount - 1] : null);
            int[]? nextRib = s + 2 < kCount ? aligned[s + 2] : (opt.ClosedLoft ? aligned[(s + 2) % kCount] : null);

            Vector3 cp = MeshPlans.Middle(pos, pa), cq = MeshPlans.Middle(pos, qa);
            float gap = Vector3.Distance(cp, cq);

            // Centripetal Catmull-Rom spine tangents when adjacent ribs exist.
            Vector3 tp, tq;
            if (opt.Mode == BridgeMode.Linear || smooth <= 1e-4f)
            {
                tp = cq - cp;
                tq = cq - cp;
            }
            else
            {
                tp = prevRib != null
                    ? CentripetalTangent(MeshPlans.Middle(pos, prevRib), cp, cq)
                    : (opt.Mode == BridgeMode.Surface ? ChainOutward(pos, faces, pa, faceP, closed, cq - cp, gap) * gap : cq - cp);
                tq = nextRib != null
                    ? CentripetalTangent(cp, cq, MeshPlans.Middle(pos, nextRib))
                    : (opt.Mode == BridgeMode.Surface ? -ChainOutward(pos, faces, qa, faceQ, closed, cp - cq, gap) * gap : cq - cp);
            }

            // Build per-vertex tangents for this span from Catmull-Rom neighbors (or Surface onward).
            Vector3[]? customTa = null, customTb = null;
            if (opt.Mode != BridgeMode.Linear && smooth > 1e-4f && pa.Length == qa.Length)
            {
                int n = pa.Length;
                customTa = new Vector3[n];
                customTb = new Vector3[n];
                for (int i = 0; i < n; i++)
                {
                    float u = closed ? i / (float)n : (n > 1 ? i / (float)(n - 1) : 0f);
                    Vector3 a = pos[pa[i]], b = pos[qa[i]];
                    float len = Vector3.Distance(a, b);
                    customTa[i] = prevRib != null
                        ? CentripetalTangent(SampleChainPos(pos, prevRib, closed, u), a, b)
                        : (opt.Mode == BridgeMode.Surface && faceP.Any(f => f >= 0) ? OnwardTangent(pos, faces, pa, faceP, closed, i) * len : b - a);
                    customTb[i] = nextRib != null
                        ? CentripetalTangent(a, b, SampleChainPos(pos, nextRib, closed, u))
                        : (opt.Mode == BridgeMode.Surface && faceQ.Any(f => f >= 0) ? -OnwardTangent(pos, faces, qa, faceQ, closed, i) * len : b - a);
                }
            }

            if (opt.FlipSmooth && opt.Mode != BridgeMode.Linear && smooth > 1e-4f)
            {
                tp = -tp;
                tq = -tq;
                if (customTa != null && customTb != null)
                    for (int i = 0; i < customTa.Length; i++) { customTa[i] = -customTa[i]; customTb[i] = -customTb[i]; }
            }

            int baseIdx = pos.Count + allPoints.Count;
            Vector3 sDir = gap > 1e-6f ? (cq - cp) / gap : Vector3.UnitZ;
            Vector3 sNrm = EstimateStripNormal(pos, pa, qa, closed, forward, sDir);
            Vector3 sRight = Vector3.Cross(sNrm, sDir);
            sRight = sRight.LengthSquared() > 1e-12f ? Vector3.Normalize(sRight) : OrthoAxis(sDir);
            sNrm = Vector3.Normalize(Vector3.Cross(sDir, sRight));
            float startAng = (s == 0 && !opt.ClosedLoft && opt.Mode != BridgeMode.Linear) ? opt.StartAngleDeg : 0f;
            float endAng = (s == spanCount - 1 && !opt.ClosedLoft && opt.Mode != BridgeMode.Linear) ? opt.EndAngleDeg : 0f;

            MeshPlans.Rebuild span = pa.Length == qa.Length
                ? BuildEqualSpan(pos, faces, pa, faceP, qa, faceQ, closed, cp, cq, gap, tp, tq,
                    cuts, smooth, bulge, forward, baseIdx, allPoints, customTa, customTb,
                    flipSmooth: opt.FlipSmooth, bulgeDir: opt.BulgeDir,
                    startAngleDeg: startAng, endAngleDeg: endAng,
                    archOffset: opt.ArchOffset, profileShape: opt.ProfileShape,
                    stripNormal: sNrm, stripRight: sRight,
                    canvasBoot: opt.Mode == BridgeMode.CanvasBoot, bootSlack: opt.BootSlack, bootPleats: opt.BootPleats)
                : BuildUnequalSpan(pos, faces, pa, faceP, qa, faceQ, closed, cp, cq, gap, tp, tq,
                    cuts, smooth, bulge, forward, baseIdx, allPoints,
                    flipSmooth: opt.FlipSmooth, bulgeDir: opt.BulgeDir,
                    startAngleDeg: startAng, endAngleDeg: endAng,
                    archOffset: opt.ArchOffset, profileShape: opt.ProfileShape,
                    stripNormal: sNrm, stripRight: sRight,
                    canvasBoot: opt.Mode == BridgeMode.CanvasBoot, bootSlack: opt.BootSlack, bootPleats: opt.BootPleats);

            if (span.Why != null) return span;
            allPoints.AddRange(span.Points);
            allAdd.AddRange(span.Add);
        }

        return new MeshPlans.Rebuild(new(), allAdd, allPoints, null);
    }

    // ---------- Weld / Merge Two Loops ----------

    static MeshPlans.Rebuild WeldTwoChains(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        MeshPlans.Chain p,
        MeshPlans.Chain q,
        BridgeOptions opt,
        HashSet<int>? extraRemove = null)
    {
        bool closed = p.Closed;
        var pa = p.Points.ToArray();
        var listedQ = q.Points.ToArray();
        var edgeFaces = FilteredEdgeFaces(faces, extraRemove);
        var faceP = FacesAlongChain(pa, closed, edgeFaces);
        var faceQListed = FacesAlongChain(listedQ, closed, edgeFaces);

        var (qa, _, _, _, _, _) = AlignSecondChain(pos, faces, pa, faceP, listedQ, faceQListed, closed, opt.Twist);

        float factor = Math.Clamp(opt.MergeFactor, 0f, 1f);
        var remap = new Dictionary<int, int>();
        var points = new List<MeshPlans.NewPoint>();

        int MakeWeldPoint(int a, int b)
        {
            if (a == b) return a;
            if (factor <= 1e-5f) return a;
            if (factor >= 1f - 1e-5f) return b;
            int id = pos.Count + points.Count;
            var blended = Vector3.Lerp(pos[a], pos[b], factor);
            points.Add(new MeshPlans.NewPoint(blended, new[] { (a, 1f - factor), (b, factor) }));
            return id;
        }

        if (pa.Length == qa.Length)
        {
            for (int i = 0; i < pa.Length; i++)
            {
                int w = MakeWeldPoint(pa[i], qa[i]);
                remap[pa[i]] = w;
                remap[qa[i]] = w;
            }
        }
        else
        {
            // Unequal counts: map every vertex of both chains onto the sparser chain's welded targets by arc-length.
            bool pSparser = pa.Length < qa.Length;
            int[] sparse = pSparser ? pa : qa;
            int[] dense = pSparser ? qa : pa;
            var uSparse = ArcLengthParams(pos, sparse, closed);
            var uDense = ArcLengthParams(pos, dense, closed);
            var sparseTarget = new int[sparse.Length];
            for (int i = 0; i < sparse.Length; i++)
            {
                int bestJ = 0;
                float bestDiff = float.MaxValue;
                for (int j = 0; j < dense.Length; j++)
                {
                    float d = MathF.Abs(uSparse[i] - uDense[j]);
                    if (closed) d = MathF.Min(d, 1f - d);
                    if (d < bestDiff) { bestDiff = d; bestJ = j; }
                }
                int a = pSparser ? sparse[i] : dense[bestJ];
                int b = pSparser ? dense[bestJ] : sparse[i];
                sparseTarget[i] = MakeWeldPoint(a, b);
                remap[sparse[i]] = sparseTarget[i];
            }
            for (int j = 0; j < dense.Length; j++)
            {
                int bestI = 0;
                float bestDiff = float.MaxValue;
                for (int i = 0; i < sparse.Length; i++)
                {
                    float d = MathF.Abs(uDense[j] - uSparse[i]);
                    if (closed) d = MathF.Min(d, 1f - d);
                    if (d < bestDiff) { bestDiff = d; bestI = i; }
                }
                remap[dense[j]] = sparseTarget[bestI];
            }
        }

        var remove = new List<int>();
        var add = new List<MeshPlans.NewFace>();
        for (int f = 0; f < faces.Count; f++)
        {
            if (extraRemove != null && extraRemove.Contains(f)) continue;
            if (!faces[f].Any(remap.ContainsKey)) continue;
            var mapped = faces[f].Select(v => remap.TryGetValue(v, out int w) ? w : v).ToArray();
            var corners = mapped.Where((v, k) => v != mapped[(k + 1) % mapped.Length]).ToArray();
            if (corners.Distinct().Count() != corners.Length)
                return MeshPlans.Rebuild.Fail("welding these loops would pinch a face");
            remove.Add(f);
            if (corners.Length >= 3)
                add.Add(new MeshPlans.NewFace(corners, f) { Strip = true });
        }
        return new MeshPlans.Rebuild(remove, add, points, null);
    }

    // ---------- Equal-Count Span Builder with Adaptive Anti-Fold Clamping & Bulge ----------

    static MeshPlans.Rebuild BuildEqualSpan(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        int[] pa, int[] faceP,
        int[] qa, int[] faceQ,
        bool closed,
        Vector3 cp, Vector3 cq, float gap, Vector3 tp, Vector3 tq,
        int cuts, float smooth, float bulge, bool forward,
        int pointBaseIndex,
        List<MeshPlans.NewPoint>? existingPoints,
        Vector3[]? customTa = null, Vector3[]? customTb = null,
        bool flipSmooth = false,
        BulgeDirection bulgeDir = BulgeDirection.Auto,
        float startAngleDeg = 0f,
        float endAngleDeg = 0f,
        Vector3 archOffset = default,
        float profileShape = 0f,
        Vector3 stripNormal = default,
        Vector3 stripRight = default,
        bool canvasBoot = false,
        float bootSlack = 1.18f,
        int bootPleats = 3)
    {
        int n = pa.Length;
        int segments = closed ? n : n - 1;
        bool hasAngles = MathF.Abs(startAngleDeg) > 0.1f || MathF.Abs(endAngleDeg) > 0.1f;
        float Turned(Vector3 way) => gap < 1e-6f || way.LengthSquared() < 1e-12f ? 0 : 2f * MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(way), (cq - cp) / gap), -1f, 1f));
        float baseBendP = smooth * (customTa != null ? 1f : MeshPlans.Roundness(Turned(tp)));
        float baseBendQ = smooth * (customTb != null ? 1f : MeshPlans.Roundness(Turned(tq)));
        if (hasAngles)
        {
            baseBendP = MathF.Max(baseBendP, smooth);
            baseBendQ = MathF.Max(baseBendQ, smooth);
        }

        var rows = new int[cuts + 2][];
        rows[0] = pa;
        rows[cuts + 1] = qa;
        for (int r = 1; r <= cuts; r++) rows[r] = new int[n];

        var onwardP = new Vector3[n];
        var onwardQ = new Vector3[n];
        float smoothSign = flipSmooth ? -1f : 1f;
        float aRad = startAngleDeg * (MathF.PI / 180f);
        float bRad = endAngleDeg * (MathF.PI / 180f);
        Vector3 fallbackN = stripNormal.LengthSquared() > 1e-6f ? Vector3.Normalize(stripNormal) : Vector3.UnitY;

        for (int i = 0; i < n; i++)
        {
            Vector3 chord = pos[qa[i]] - pos[pa[i]];
            Vector3 dP = OnwardTangent(pos, faces, pa, faceP, closed, i);
            if (dP.LengthSquared() < 1e-6f) dP = ChordFallbackTangent(pos, pa, closed, i, chord);
            dP *= smoothSign;
            if (MathF.Abs(aRad) > 1e-4f)
            {
                Vector3 nP = VertexOutwardNormal(pos, pa, qa, closed, i, forward, fallbackN);
                dP = RotateIntoNormal(dP, nP, aRad);
            }
            onwardP[i] = dP;

            Vector3 dQ = OnwardTangent(pos, faces, qa, faceQ, closed, i);
            if (dQ.LengthSquared() < 1e-6f) dQ = ChordFallbackTangent(pos, qa, closed, i, -chord);
            dQ *= smoothSign;
            if (MathF.Abs(bRad) > 1e-4f)
            {
                Vector3 nQ = VertexOutwardNormal(pos, qa, pa, closed, i, !forward, fallbackN);
                dQ = RotateIntoNormal(dQ, nQ, bRad);
            }
            onwardQ[i] = dQ;
        }

        List<MeshPlans.NewPoint> Lay(Quaternion[] frames, float bendScale)
        {
            float bp = canvasBoot ? 0f : baseBendP * bendScale;
            float bq = canvasBoot ? 0f : baseBendQ * bendScale;
            Vector3 mp = tp * bp, mq = tq * bq;
            var made = new List<MeshPlans.NewPoint>();
            var back = Quaternion.Inverse(frames[cuts + 1]);
            for (int i = 0; i < n; i++)
            {
                Vector3 a = pos[pa[i]], b = pos[qa[i]];
                float length = Vector3.Distance(a, b);
                // Arrival-tangent sign correction: onwardQ[i] is departure into span from Q, so arrival tangent is -onwardQ[i].
                Vector3 ta = customTa != null ? customTa[i] * bp : onwardP[i] * length * bp;
                Vector3 tb = customTb != null ? customTb[i] * bq : -onwardQ[i] * length * bq;
                Vector3 oa = a - cp, ob = Vector3.Transform(b - cq, back), da = ta - mp, db = Vector3.Transform(tb - mq, back);
                for (int r = 1; r <= cuts; r++)
                {
                    float s = r / (float)(cuts + 1);
                    rows[r][i] = pointBaseIndex + made.Count;
                    var pt = canvasBoot
                        ? Vector3.Lerp(a, b, s)
                        : MeshPlans.Hermite(cp, mp, cq, mq, s) + Vector3.Transform(MeshPlans.Hermite(oa, da, ob, db, s), frames[r]);
                    made.Add(new MeshPlans.NewPoint(pt, new[] { (pa[i], 1f - s), (qa[i], s) }));
                }
            }
            if (canvasBoot && cuts > 0)
            {
                ApplyCanvasBoot(pos, made, pointBaseIndex, rows, closed, bootSlack, bootPleats, gap);
            }
            else if (cuts > 0)
            {
                if (MathF.Abs(bulge) > 1e-4f)
                    ApplyBulge(pos, made, pointBaseIndex, rows, closed, bulge, forward, gap, bulgeDir, profileShape, archOffset.Z);
                if (MathF.Abs(archOffset.X) > 1e-5f || MathF.Abs(archOffset.Y) > 1e-5f)
                    ApplyArchOffset(made, pointBaseIndex, rows, archOffset, profileShape, stripRight, fallbackN);
            }
            return made;
        }

        bool IsFolded(List<MeshPlans.NewPoint> made)
        {
            Vector3 At(int v) => ResolvePoint(v, pos, existingPoints, made, pointBaseIndex);
            for (int i = 0; i < segments; i++)
                for (int r = 0; r <= cuts; r++)
                {
                    Vector3 a = At(rows[r][i]), b = At(rows[r][(i + 1) % n]), c = At(rows[r + 1][(i + 1) % n]), d = At(rows[r + 1][i]);
                    var facing = Vector3.Cross(b - a, c - a) + Vector3.Cross(c - a, d - a);
                    if (facing.LengthSquared() < 1e-24f || MeshPlans.SidesCross(a, b, c, d, facing)) return true;
                }
            return false;
        }

        // Try identity frames, then parallel-transported frames, then adaptive anti-fold binary search!
        var idFrames = Enumerable.Repeat(Quaternion.Identity, cuts + 2).ToArray();
        var points = Lay(idFrames, 1f);
        if (IsFolded(points))
        {
            var turning = MeshPlans.Carry(s => MeshPlans.Hermite(cp, tp * baseBendP, cq, tq * baseBendQ, s), cuts + 1);
            if (turning == null || IsFolded(points = Lay(turning, 1f)))
            {
                // Adaptive anti-fold clamping: binary-search tangent scale down toward 0 until fold-free.
                List<MeshPlans.NewPoint>? bestValid = null;
                float lo = 0f, hi = 1f;
                // First check scale = 0 (linear) as guaranteed safe baseline.
                var linearPts = Lay(idFrames, 0f);
                if (!IsFolded(linearPts)) bestValid = linearPts;
                for (int iter = 0; iter < 10; iter++)
                {
                    float mid = (lo + hi) * 0.5f;
                    var midFrames = MeshPlans.Carry(s => MeshPlans.Hermite(cp, tp * (baseBendP * mid), cq, tq * (baseBendQ * mid), s), cuts + 1) ?? idFrames;
                    var cand = Lay(midFrames, mid);
                    if (!IsFolded(cand))
                    {
                        bestValid = cand;
                        lo = mid;
                    }
                    else hi = mid;
                }
                if (bestValid == null)
                    return MeshPlans.Rebuild.Fail("the strip would bend too tightly here and fold over itself: change Smoothness or Cuts, or give the chains more room");
                points = bestValid;
            }
        }

        var add = new List<MeshPlans.NewFace>();
        for (int i = 0; i < segments; i++)
        {
            int j = (i + 1) % n;
            for (int r = 0; r <= cuts; r++)
            {
                var corners = forward
                    ? new[] { rows[r][j], rows[r][i], rows[r + 1][i], rows[r + 1][j] }
                    : new[] { rows[r][i], rows[r][j], rows[r + 1][j], rows[r + 1][i] };
                bool nearP = 2 * r < cuts + 1;
                int source = (nearP ? faceP[i] : faceQ[i]) is int f1 and >= 0 ? f1
                    : (nearP ? faceQ[i] : faceP[i]) is int f2 and >= 0 ? f2
                    : NearestFace(pos, faces, corners.Aggregate(Vector3.Zero, (s, v) => s + ResolvePoint(v, pos, existingPoints, points, pointBaseIndex)) / corners.Length);
                if (source < 0) return MeshPlans.Rebuild.Fail("there's no face on this part to copy the new faces' settings from");
                add.Add(new MeshPlans.NewFace(corners, source) { Strip = true });
            }
        }
        return new MeshPlans.Rebuild(new(), add, points, null);
    }

    // ---------- Unequal-Count Span Builder (Arc-Length DP Ribbon Stitch + Gradual Ring Transition) ----------

    static MeshPlans.Rebuild BuildUnequalSpan(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        int[] pa, int[] faceP,
        int[] qa, int[] faceQ,
        bool closed,
        Vector3 cp, Vector3 cq, float gap, Vector3 tp, Vector3 tq,
        int cuts, float smooth, float bulge, bool forward,
        int pointBaseIndex,
        List<MeshPlans.NewPoint>? existingPoints,
        bool flipSmooth = false,
        BulgeDirection bulgeDir = BulgeDirection.Auto,
        float startAngleDeg = 0f,
        float endAngleDeg = 0f,
        Vector3 archOffset = default,
        float profileShape = 0f,
        Vector3 stripNormal = default,
        Vector3 stripRight = default,
        bool canvasBoot = false,
        float bootSlack = 1.18f,
        int bootPleats = 3)
    {
        int n = pa.Length, m = qa.Length;
        bool hasAngles = MathF.Abs(startAngleDeg) > 0.1f || MathF.Abs(endAngleDeg) > 0.1f;
        float Turned(Vector3 way) => gap < 1e-6f || way.LengthSquared() < 1e-12f ? 0 : 2f * MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(way), (cq - cp) / gap), -1f, 1f));
        float baseBendP = smooth * MeshPlans.Roundness(Turned(tp));
        float baseBendQ = smooth * MeshPlans.Roundness(Turned(tq));
        if (hasAngles)
        {
            baseBendP = MathF.Max(baseBendP, smooth);
            baseBendQ = MathF.Max(baseBendQ, smooth);
        }
        float smoothSign = flipSmooth ? -1f : 1f;
        float aRad = startAngleDeg * (MathF.PI / 180f);
        float bRad = endAngleDeg * (MathF.PI / 180f);
        Vector3 fallbackN = stripNormal.LengthSquared() > 1e-6f ? Vector3.Normalize(stripNormal) : Vector3.UnitY;

        var rows = new int[cuts + 2][];
        rows[0] = pa;
        rows[cuts + 1] = qa;
        int minCount = Math.Min(n, m), maxCount = Math.Max(n, m);
        for (int r = 1; r <= cuts; r++)
        {
            float s = r / (float)(cuts + 1);
            int count = Math.Clamp((int)MathF.Round(n + (m - n) * s), Math.Max(closed ? 3 : 2, minCount), maxCount);
            rows[r] = new int[count];
        }

        List<MeshPlans.NewPoint> Lay(Quaternion[] frames, float bendScale)
        {
            float bp = canvasBoot ? 0f : baseBendP * bendScale;
            float bq = canvasBoot ? 0f : baseBendQ * bendScale;
            Vector3 mp = tp * bp, mq = tq * bq;
            var made = new List<MeshPlans.NewPoint>();
            var back = Quaternion.Inverse(frames[cuts + 1]);
            for (int r = 1; r <= cuts; r++)
            {
                float s = r / (float)(cuts + 1);
                int kCount = rows[r].Length;
                for (int i = 0; i < kCount; i++)
                {
                    float u = closed ? i / (float)kCount : (kCount > 1 ? i / (float)(kCount - 1) : 0f);
                    var (a, pA0, pA1, fA) = SampleChainDetailed(pos, pa, closed, u);
                    var (b, qB0, qB1, fB) = SampleChainDetailed(pos, qa, closed, u);
                    float length = Vector3.Distance(a, b);
                    Vector3 dP = SampleChainOnward(pos, faces, pa, faceP, closed, u);
                    if (dP.LengthSquared() < 1e-6f && length > 1e-6f) dP = (b - a) / length;
                    dP *= smoothSign;
                    if (MathF.Abs(aRad) > 1e-4f) dP = RotateIntoNormal(dP, closed ? SafeRadial(a, cp, fallbackN) : fallbackN, aRad);
                    Vector3 dQ = SampleChainOnward(pos, faces, qa, faceQ, closed, u);
                    if (dQ.LengthSquared() < 1e-6f && length > 1e-6f) dQ = (a - b) / length;
                    dQ *= smoothSign;
                    if (MathF.Abs(bRad) > 1e-4f) dQ = RotateIntoNormal(dQ, closed ? SafeRadial(b, cq, fallbackN) : fallbackN, bRad);

                    Vector3 ta = dP * length * bp;
                    Vector3 tb = -dQ * length * bq;
                    Vector3 oa = a - cp, ob = Vector3.Transform(b - cq, back), da = ta - mp, db = Vector3.Transform(tb - mq, back);
                    var pt = canvasBoot
                        ? Vector3.Lerp(a, b, s)
                        : MeshPlans.Hermite(cp, mp, cq, mq, s) + Vector3.Transform(MeshPlans.Hermite(oa, da, ob, db, s), frames[r]);
                    var blend = NormalizeBlend(new[]
                    {
                        (pA0, (1f - s) * (1f - fA)),
                        (pA1, (1f - s) * fA),
                        (qB0, s * (1f - fB)),
                        (qB1, s * fB),
                    });
                    rows[r][i] = pointBaseIndex + made.Count;
                    made.Add(new MeshPlans.NewPoint(pt, blend));
                }
            }
            if (canvasBoot && cuts > 0)
            {
                ApplyCanvasBoot(pos, made, pointBaseIndex, rows, closed, bootSlack, bootPleats, gap);
            }
            else if (cuts > 0)
            {
                if (MathF.Abs(bulge) > 1e-4f)
                    ApplyBulge(pos, made, pointBaseIndex, rows, closed, bulge, forward, gap, bulgeDir, profileShape, archOffset.Z);
                if (MathF.Abs(archOffset.X) > 1e-5f || MathF.Abs(archOffset.Y) > 1e-5f)
                    ApplyArchOffset(made, pointBaseIndex, rows, archOffset, profileShape, stripRight, fallbackN);
            }
            return made;
        }

        List<int[]> StitchAllBands(List<MeshPlans.NewPoint> made)
        {
            Vector3 At(int v) => ResolvePoint(v, pos, existingPoints, made, pointBaseIndex);
            var bandFaces = new List<int[]>();
            for (int r = 0; r <= cuts; r++)
                bandFaces.AddRange(StitchBandDP(rows[r], rows[r + 1], closed, forward, At));
            return bandFaces;
        }

        bool IsFolded(List<MeshPlans.NewPoint> made, List<int[]> stitched)
        {
            Vector3 At(int v) => ResolvePoint(v, pos, existingPoints, made, pointBaseIndex);
            foreach (var f in stitched)
            {
                var nVec = Vector3.Zero;
                for (int k = 1; k + 1 < f.Length; k++)
                    nVec += Vector3.Cross(At(f[k]) - At(f[0]), At(f[k + 1]) - At(f[0]));
                if (nVec.LengthSquared() < 1e-24f) return true;
                if (f.Length == 4 && MeshPlans.SidesCross(At(f[0]), At(f[1]), At(f[2]), At(f[3]), nVec)) return true;
            }
            return false;
        }

        var idFrames = Enumerable.Repeat(Quaternion.Identity, cuts + 2).ToArray();
        var points = Lay(idFrames, 1f);
        var stitched = StitchAllBands(points);
        if (IsFolded(points, stitched))
        {
            var turning = MeshPlans.Carry(s => MeshPlans.Hermite(cp, tp * baseBendP, cq, tq * baseBendQ, s), cuts + 1);
            if (turning == null || IsFolded(points = Lay(turning, 1f), stitched = StitchAllBands(points)))
            {
                List<MeshPlans.NewPoint>? bestPts = null;
                List<int[]>? bestFaces = null;
                var linPts = Lay(idFrames, 0f);
                var linFaces = StitchAllBands(linPts);
                if (!IsFolded(linPts, linFaces)) { bestPts = linPts; bestFaces = linFaces; }
                float lo = 0f, hi = 1f;
                for (int iter = 0; iter < 10; iter++)
                {
                    float mid = (lo + hi) * 0.5f;
                    var midFrames = MeshPlans.Carry(s => MeshPlans.Hermite(cp, tp * (baseBendP * mid), cq, tq * (baseBendQ * mid), s), cuts + 1) ?? idFrames;
                    var candPts = Lay(midFrames, mid);
                    var candFaces = StitchAllBands(candPts);
                    if (!IsFolded(candPts, candFaces)) { bestPts = candPts; bestFaces = candFaces; lo = mid; }
                    else hi = mid;
                }
                if (bestPts == null || bestFaces == null)
                    return MeshPlans.Rebuild.Fail("the unequal bridge would fold over itself here: reduce Smoothness or Cuts");
                points = bestPts;
                stitched = bestFaces;
            }
        }

        int fallbackSrc = faceP.FirstOrDefault(f => f >= 0, -1);
        if (fallbackSrc < 0) fallbackSrc = faceQ.FirstOrDefault(f => f >= 0, -1);
        var add = new List<MeshPlans.NewFace>(stitched.Count);
        foreach (var corners in stitched)
        {
            var center = corners.Aggregate(Vector3.Zero, (s, v) => s + ResolvePoint(v, pos, existingPoints, points, pointBaseIndex)) / corners.Length;
            int src = fallbackSrc >= 0 ? fallbackSrc : NearestFace(pos, faces, center);
            if (src < 0) return MeshPlans.Rebuild.Fail("there's no face on this part to copy the new faces' settings from");
            add.Add(new MeshPlans.NewFace(corners, src) { Strip = true });
        }
        return new MeshPlans.Rebuild(new(), add, points, null);
    }

    /// Minimum-cost dynamic programming ribbon stitch between ring A and ring B (equal or unequal vertex counts).
    /// Guarantees every edge of A and B is used once and every interior diagonal is shared by two opposite faces (zero T-junctions).
    static List<int[]> StitchBandDP(int[] a, int[] b, bool closed, bool forward, Func<int, Vector3> at)
    {
        int n = a.Length, m = b.Length;
        int segA = closed ? n : n - 1;
        int segB = closed ? m : m - 1;

        var uA = ArcLengthParams(a, closed, at);
        var uB = ArcLengthParams(b, closed, at);

        var dp = new double[segA + 1, segB + 1];
        var step = new byte[segA + 1, segB + 1]; // 1 = quad (i-1,j-1), 2 = triA (i-1,j), 3 = triB (i,j-1)
        for (int i = 0; i <= segA; i++)
            for (int j = 0; j <= segB; j++)
                dp[i, j] = double.PositiveInfinity;
        dp[0, 0] = 0;

        const double triPenalty = 0.04;
        for (int i = 0; i <= segA; i++)
            for (int j = 0; j <= segB; j++)
            {
                if (double.IsPositiveInfinity(dp[i, j])) continue;
                double cur = dp[i, j];
                if (i < segA && j < segB)
                {
                    double c = cur + Math.Abs(uA[i + 1] - uB[j + 1]);
                    if (c < dp[i + 1, j + 1]) { dp[i + 1, j + 1] = c; step[i + 1, j + 1] = 1; }
                }
                if (i < segA)
                {
                    double c = cur + Math.Abs(uA[i + 1] - uB[j]) + triPenalty;
                    if (c < dp[i + 1, j]) { dp[i + 1, j] = c; step[i + 1, j] = 2; }
                }
                if (j < segB)
                {
                    double c = cur + Math.Abs(uA[i] - uB[j + 1]) + triPenalty;
                    if (c < dp[i, j + 1]) { dp[i, j + 1] = c; step[i, j + 1] = 3; }
                }
            }

        var result = new List<int[]>();
        int ci = segA, cj = segB;
        while (ci > 0 || cj > 0)
        {
            byte st = step[ci, cj];
            int[] corners;
            if (st == 1)
            {
                int a0 = a[(ci - 1) % n], a1 = a[ci % n], b0 = b[(cj - 1) % m], b1 = b[cj % m];
                corners = forward ? new[] { a1, a0, b0, b1 } : new[] { a0, a1, b1, b0 };
                ci--; cj--;
            }
            else if (st == 2)
            {
                int a0 = a[(ci - 1) % n], a1 = a[ci % n], b0 = b[cj % m];
                corners = forward ? new[] { a1, a0, b0 } : new[] { a0, a1, b0 };
                ci--;
            }
            else
            {
                int a0 = a[ci % n], b0 = b[(cj - 1) % m], b1 = b[cj % m];
                corners = forward ? new[] { a0, b0, b1 } : new[] { a0, b1, b0 };
                cj--;
            }
            result.Add(corners);
        }
        result.Reverse();
        return result;
    }

    // ---------- Bulge / Pinch Profile Displacement ----------

    /// Superellipse profile envelope w(s) in [0..1] skewed by peak lean (-1..+1):
    /// lean > 0 shifts peak toward s = 1 (end chain); lean < 0 shifts peak toward s = 0 (start chain).
    /// profileShape = 0 -> sin(pi*s), <0 -> pinched crease (higher exponent), >0 -> flat box-shoulder (lower exponent).
    static float ProfileEnvelope(float s, float profileShape, float lean)
    {
        float k = Math.Clamp(lean, -0.85f, 0.85f);
        float exp = MathF.Exp(k * 1.4f);
        float warped = MathF.Pow(Math.Clamp(s, 0f, 1f), exp);
        float baseSin = MathF.Sin(MathF.PI * warped);
        if (baseSin <= 1e-6f) return 0f;
        float p = MathF.Pow(2f, -Math.Clamp(profileShape, -1f, 1f) * 1.5f);
        return MathF.Pow(baseSin, p);
    }

    static void ApplyArchOffset(
        List<MeshPlans.NewPoint> made,
        int pointBaseIndex,
        int[][] rows,
        Vector3 archOffset,
        float profileShape,
        Vector3 stripRight,
        Vector3 stripNormal)
    {
        int cuts = rows.Length - 2;
        if (cuts <= 0) return;
        Vector3 shift = stripRight * archOffset.X + stripNormal * archOffset.Y;
        if (shift.LengthSquared() < 1e-12f) return;
        for (int r = 1; r <= cuts; r++)
        {
            float s = r / (float)(cuts + 1);
            float w = ProfileEnvelope(s, profileShape, archOffset.Z);
            var row = rows[r];
            for (int i = 0; i < row.Length; i++)
            {
                int idx = row[i] - pointBaseIndex;
                if (idx < 0 || idx >= made.Count) continue;
                made[idx] = made[idx] with { P = made[idx].P + shift * w };
            }
        }
    }

    /// Lightweight self-contained PBD canvas boot solver: pins rows[0] and rows[^1] at 0% drift,
    /// seeds radial accordion pleat ripples (`bootPleats`) with `bootSlack` rest-length slack, and
    /// runs gravity + structural/bend spring relaxation so mantlet boots drape naturally.
    static void ApplyCanvasBoot(
        IReadOnlyList<Vector3> pos,
        List<MeshPlans.NewPoint> made,
        int pointBaseIndex,
        int[][] rows,
        bool closed,
        float bootSlack,
        int bootPleats,
        float gap)
    {
        int rCount = rows.Length;
        int cuts = rCount - 2;
        if (cuts <= 0) return;
        float slack = Math.Clamp(bootSlack, 1.0f, 1.45f);
        int pleats = Math.Clamp(bootPleats, 0, 10);

        Vector3 AtOrig(int v) => v < pos.Count ? pos[v] : made[v - pointBaseIndex].P;
        // Build flat position buffer for all rows (row 0 and row rCount-1 are pinned).
        var rowOffsets = new int[rCount];
        int totalPts = 0;
        for (int r = 0; r < rCount; r++) { rowOffsets[r] = totalPts; totalPts += rows[r].Length; }

        var pts = new Vector3[totalPts];
        var pinned = new bool[totalPts];
        for (int r = 0; r < rCount; r++)
        {
            bool isPin = r == 0 || r == rCount - 1;
            for (int i = 0; i < rows[r].Length; i++)
            {
                pts[rowOffsets[r] + i] = AtOrig(rows[r][i]);
                pinned[rowOffsets[r] + i] = isPin;
            }
        }

        // Seed radial accordion pleats + subtle deterministic wrinkle perturbation on intermediate rings.
        float amp = MathF.Max(0.01f, gap) * MathF.Min(0.18f, (slack - 1f) * 0.45f + 0.015f);
        for (int r = 1; r <= cuts; r++)
        {
            float s = r / (float)(cuts + 1);
            float env = MathF.Sin(MathF.PI * s);
            float pleatWave = pleats > 0 ? MathF.Sin(MathF.Tau * pleats * s) : 1f;
            int kCount = rows[r].Length;
            var center = Vector3.Zero;
            for (int i = 0; i < kCount; i++) center += pts[rowOffsets[r] + i];
            center /= Math.Max(1, kCount);
            for (int i = 0; i < kCount; i++)
            {
                int idx = rowOffsets[r] + i;
                var radial = pts[idx] - center;
                float len = radial.Length();
                Vector3 dir = len > 1e-5f ? radial / len : Vector3.UnitY;
                float ripple = amp * env * (0.65f * pleatWave + 0.35f * MathF.Cos(i * 1.7f + r * 2.3f));
                pts[idx] += dir * ripple;
            }
        }

        // Build structural springs (ring edges + span edges) with `slack` rest-length multiplier on span edges.
        var springs = new List<(int A, int B, float Len)>();
        for (int r = 0; r < rCount; r++)
        {
            int kCount = rows[r].Length;
            int seg = closed ? kCount : kCount - 1;
            for (int i = 0; i < seg; i++)
            {
                int a = rowOffsets[r] + i, b = rowOffsets[r] + (i + 1) % kCount;
                float rest = Vector3.Distance(AtOrig(rows[r][i]), AtOrig(rows[r][(i + 1) % kCount]));
                springs.Add((a, b, rest));
            }
        }
        for (int r = 0; r < rCount - 1; r++)
        {
            int kA = rows[r].Length, kB = rows[r + 1].Length;
            int maxK = Math.Max(kA, kB);
            for (int i = 0; i < maxK; i++)
            {
                int ia = Math.Min(kA - 1, i * kA / maxK);
                int ib = Math.Min(kB - 1, i * kB / maxK);
                int a = rowOffsets[r] + ia, b = rowOffsets[r + 1] + ib;
                float baseRest = Vector3.Distance(AtOrig(rows[r][ia]), AtOrig(rows[r + 1][ib]));
                springs.Add((a, b, baseRest * slack));
            }
        }

        // Lightweight PBD gravity + spring relaxation (28 iterations, 0% pinned drift).
        var vel = new Vector3[totalPts];
        float gStep = 0.0028f * MathF.Max(0.2f, gap);
        for (int step = 0; step < 28; step++)
        {
            for (int i = 0; i < totalPts; i++)
            {
                if (pinned[i]) continue;
                vel[i] = vel[i] * 0.88f + new Vector3(0f, -gStep, 0f);
                pts[i] += vel[i];
            }
            for (int iter = 0; iter < 5; iter++)
            {
                foreach (var (a, b, rest) in springs)
                {
                    var d = pts[b] - pts[a];
                    float dist = d.Length();
                    if (dist < 1e-6f) continue;
                    float diff = (dist - rest) / dist;
                    var corr = d * diff;
                    if (pinned[a] && pinned[b]) continue;
                    if (pinned[a]) pts[b] -= corr;
                    else if (pinned[b]) pts[a] += corr;
                    else { pts[a] += corr * 0.5f; pts[b] -= corr * 0.5f; }
                }
            }
        }

        // Write relaxed intermediate points back into `made`.
        for (int r = 1; r <= cuts; r++)
        {
            for (int i = 0; i < rows[r].Length; i++)
            {
                int mIdx = rows[r][i] - pointBaseIndex;
                if (mIdx >= 0 && mIdx < made.Count)
                    made[mIdx] = made[mIdx] with { P = pts[rowOffsets[r] + i] };
            }
        }
    }

    static void ApplyBulge(
        IReadOnlyList<Vector3> pos,
        List<MeshPlans.NewPoint> made,
        int pointBaseIndex,
        int[][] rows,
        bool closed,
        float bulge,
        bool forward,
        float gap,
        BulgeDirection bulgeDir = BulgeDirection.Auto,
        float profileShape = 0f,
        float lean = 0f)
    {
        int cuts = rows.Length - 2;
        if (cuts <= 0) return;

        // Snapshot original positions so displacement is independent of mutation order.
        var orig = made.Select(p => p.P).ToArray();
        Vector3 OrigAt(int v) => v < pos.Count ? pos[v] : orig[v - pointBaseIndex];

        // Explicit axis mode (UpY / SideX / ForwardZ): shift every intermediate ring along that fixed axis.
        if (bulgeDir is BulgeDirection.UpY or BulgeDirection.SideX or BulgeDirection.ForwardZ)
        {
            Vector3 axis = bulgeDir switch
            {
                BulgeDirection.UpY => Vector3.UnitY,
                BulgeDirection.SideX => Vector3.UnitX,
                _ => Vector3.UnitZ,
            };
            float scale = 0.25f * MathF.Max(gap, 0.1f);
            for (int r = 1; r <= cuts; r++)
            {
                float s = r / (float)(cuts + 1);
                float disp = ProfileEnvelope(s, profileShape, lean) * bulge * scale;
                var row = rows[r];
                for (int i = 0; i < row.Length; i++)
                {
                    int idx = row[i] - pointBaseIndex;
                    if (idx < 0 || idx >= made.Count) continue;
                    made[idx] = made[idx] with { P = orig[idx] + axis * disp };
                }
            }
            return;
        }

        float dirSign = bulgeDir == BulgeDirection.Flip ? -1f : 1f;
        for (int r = 1; r <= cuts; r++)
        {
            float s = r / (float)(cuts + 1);
            float profile = ProfileEnvelope(s, profileShape, lean) * bulge * dirSign;
            var row = rows[r];
            int kCount = row.Length;
            if (closed)
            {
                var center = Vector3.Zero;
                for (int i = 0; i < kCount; i++) center += OrigAt(row[i]);
                center /= kCount;
                float avgRadius = 0f;
                for (int i = 0; i < kCount; i++) avgRadius += Vector3.Distance(OrigAt(row[i]), center);
                avgRadius /= kCount;
                float maxDisp = MathF.Max(avgRadius, 0.25f * gap) * 0.5f;
                for (int i = 0; i < kCount; i++)
                {
                    int idx = row[i] - pointBaseIndex;
                    if (idx < 0 || idx >= made.Count) continue;
                    var radial = orig[idx] - center;
                    float dist = radial.Length();
                    if (dist < 1e-6f) continue;
                    float disp = profile * maxDisp;
                    // Clamp inward pinch so the ring never collapses past its centerline.
                    if (disp < -0.75f * dist) disp = -0.75f * dist;
                    made[idx] = made[idx] with { P = orig[idx] + (radial / dist) * disp };
                }
            }
            else
            {
                float dispMag = profile * 0.25f * MathF.Max(gap, 0.1f);
                for (int i = 0; i < kCount; i++)
                {
                    int idx = row[i] - pointBaseIndex;
                    if (idx < 0 || idx >= made.Count) continue;
                    Vector3 prevP = OrigAt(row[Math.Max(0, i - 1)]);
                    Vector3 nextP = OrigAt(row[Math.Min(kCount - 1, i + 1)]);
                    Vector3 alongChain = nextP - prevP;
                    int prevRowI = Math.Min(rows[r - 1].Length - 1, i * rows[r - 1].Length / kCount);
                    int nextRowI = Math.Min(rows[r + 1].Length - 1, i * rows[r + 1].Length / kCount);
                    Vector3 alongStrip = OrigAt(rows[r + 1][nextRowI]) - OrigAt(rows[r - 1][prevRowI]);
                    var nrm = Vector3.Cross(alongStrip, alongChain);
                    if (!forward) nrm = -nrm;
                    if (nrm.LengthSquared() < 1e-12f) continue;
                    made[idx] = made[idx] with { P = orig[idx] + Vector3.Normalize(nrm) * dispMag };
                }
            }
        }
    }

    // ---------- Chain Alignment, Spine Ordering & Winding Resolution ----------

    static (int[] QA, Vector3 CP, Vector3 CQ, float Gap, Vector3 TP, Vector3 TQ) AlignSecondChain(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        int[] pa, int[] faceP,
        int[] listedQ, int[] faceQListed,
        bool closed,
        int twist)
    {
        int n = pa.Length, m = listedQ.Length;
        int segP = closed ? n : n - 1;
        int segQ = closed ? m : m - 1;
        Vector3 cp = MeshPlans.Middle(pos, pa), cq = MeshPlans.Middle(pos, listedQ);
        float gap = Vector3.Distance(cp, cq);
        Vector3 tp = ChainOutward(pos, faces, pa, faceP, closed, cq - cp, gap) * gap;
        Vector3 tq = -ChainOutward(pos, faces, listedQ, faceQListed, closed, cp - cq, gap) * gap;

        Vector3 Spin(int[] c) => closed ? MeshPlans.Newell(pos, c) : pos[c[^1]] - pos[c[0]];
        Vector3 sp = Spin(pa), sq = Spin(listedQ);
        bool? Way(int[] chain, int[] faceAt, int seg) =>
            Enumerable.Range(0, seg).Where(i => faceAt[i] >= 0)
                .Select(i => (bool?)FaceRuns(faces[faceAt[i]], chain[i], chain[(i + 1) % chain.Length])).FirstOrDefault();

        var turn = MeshPlans.Carry(s => MeshPlans.Hermite(cp, tp, cq, tq, s), 8)?[8];
        int way = 0;
        if (turn is Quaternion t && Vector3.Dot(Vector3.Transform(sp, t), sq) is float g && MathF.Abs(g) > 0.2f * sp.Length() * sq.Length())
            way = g > 0 ? 1 : -1;
        else if (Way(pa, faceP, segP) is bool wp && Way(listedQ, faceQListed, segQ) is bool wq)
            way = wp != wq ? 1 : -1;

        Vector3 Lands(Vector3 p) => turn is Quaternion c ? cq + Vector3.Transform(p - cp, c) : p;
        var uP = ArcLengthParams(pos, pa, closed);
        var landedP = pa.Select(v => Lands(pos[v])).ToArray();

        int bestStart = 0, bestDir = 1;
        double bestCost = double.MaxValue;
        foreach (int dir in new[] { 1, -1 }.Where(d => way == 0 || d == way))
            for (int start = 0; start < (closed ? m : 1); start++)
            {
                var cand = Enumerable.Range(0, m)
                    .Select(i => closed ? listedQ[((start + dir * i) % m + m) % m] : listedQ[dir > 0 ? i : m - 1 - i])
                    .ToArray();
                double cost = 0;
                if (n == m)
                {
                    for (int i = 0; i < n; i++) cost += Vector3.Distance(landedP[i], pos[cand[i]]);
                }
                else
                {
                    for (int i = 0; i < n; i++)
                        cost += Vector3.Distance(landedP[i], SampleChainPos(pos, cand, closed, uP[i]));
                }
                if (cost < bestCost - 1e-9) { bestCost = cost; bestStart = start; bestDir = dir; }
            }

        int finalStart = closed ? ((bestStart + bestDir * twist) % m + m) % m : bestStart;
        var qa = Enumerable.Range(0, m)
            .Select(i => closed ? listedQ[((finalStart + bestDir * i) % m + m) % m] : listedQ[bestDir > 0 ? i : m - 1 - i])
            .ToArray();
        return (qa, cp, cq, gap, tp, tq);
    }

    static bool ResolveWinding(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        int[] pa, int[] faceP,
        int[] qa, int[] faceQ,
        bool closed,
        bool legacyStrict,
        HashSet<int>? ignoreFaces,
        out bool forward,
        List<int> autoFlipRemove,
        List<MeshPlans.NewFace> autoFlipAdd,
        out string? error)
    {
        error = null;
        int segP = closed ? pa.Length : pa.Length - 1;
        int segQ = closed ? qa.Length : qa.Length - 1;
        var votesP = new List<bool>();
        var votesQ = new List<bool>();
        for (int i = 0; i < segP; i++)
            if (faceP[i] >= 0) votesP.Add(FaceRuns(faces[faceP[i]], pa[i], pa[(i + 1) % pa.Length]));
        for (int i = 0; i < segQ; i++)
            if (faceQ[i] >= 0) votesQ.Add(FaceRuns(faces[faceQ[i]], qa[(i + 1) % qa.Length], qa[i]));

        var allVotes = votesP.Concat(votesQ).Distinct().ToList();
        if (allVotes.Count > 1)
        {
            // Self-healing winding: if the two chains' adjacent face components are disconnected and each is
            // internally consistent, flip Q's disconnected plate component automatically!
            if (!legacyStrict && votesP.Distinct().Count() == 1 && votesQ.Distinct().Count() == 1)
            {
                var compP = ConnectedFaceComponent(faces, faceP.Where(f => f >= 0), ignoreFaces);
                var compQ = ConnectedFaceComponent(faces, faceQ.Where(f => f >= 0), ignoreFaces);
                if (!compP.Overlaps(compQ))
                {
                    foreach (int f in compQ)
                    {
                        autoFlipRemove.Add(f);
                        autoFlipAdd.Add(new MeshPlans.NewFace(faces[f].Reverse().ToArray(), f) { Strip = true });
                    }
                    forward = votesP[0];
                    return true;
                }
            }
            forward = true;
            error = "the faces at the two chains face opposite ways: flip one side (the game's Flip), then bridge";
            return false;
        }

        if (allVotes.Count == 1)
        {
            forward = allVotes[0];
            return true;
        }

        // Loose edges / standalone face caps with no remaining neighbor faces: orient walls outward away from the bridge centerline.
        forward = OrientOutwardFromCenterline(pos, pa, qa, closed);
        return true;
    }

    static bool ResolveLoftWinding(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        List<int[]> aligned,
        List<int[]> alignedFaces,
        bool closed)
    {
        for (int k = 0; k < aligned.Count; k++)
        {
            var c = aligned[k];
            var fc = alignedFaces[k];
            int seg = closed ? c.Length : c.Length - 1;
            for (int i = 0; i < seg; i++)
            {
                if (fc[i] < 0) continue;
                bool runs = FaceRuns(faces[fc[i]], c[i], c[(i + 1) % c.Length]);
                return k == aligned.Count - 1 ? !runs : runs;
            }
        }
        return OrientOutwardFromCenterline(pos, aligned[0], aligned[1], closed);
    }

    static bool OrientOutwardFromCenterline(IReadOnlyList<Vector3> pos, int[] pa, int[] qa, bool closed)
    {
        Vector3 mid = (MeshPlans.Middle(pos, pa) + MeshPlans.Middle(pos, qa)) * 0.5f;
        int n = pa.Length, m = qa.Length;
        int seg = closed ? Math.Min(n, m) : Math.Min(n, m) - 1;
        float dotSum = 0f;
        for (int i = 0; i < seg; i++)
        {
            int a0 = pa[i % n], a1 = pa[(i + 1) % n], b0 = qa[i % m], b1 = qa[(i + 1) % m];
            var faceN = MeshPlans.Newell(pos, new[] { a1, a0, b0, b1 }); // forward = true winding
            var faceCenter = (pos[a0] + pos[a1] + pos[b0] + pos[b1]) * 0.25f;
            if (closed)
            {
                // Radial vector away from the tube's centerline axis.
                Vector3 cp = MeshPlans.Middle(pos, pa), cq = MeshPlans.Middle(pos, qa);
                Vector3 axis = cq - cp;
                Vector3 rel = faceCenter - cp;
                Vector3 radial = axis.LengthSquared() > 1e-12f ? rel - axis * (Vector3.Dot(rel, axis) / axis.LengthSquared()) : faceCenter - mid;
                dotSum += Vector3.Dot(faceN, radial);
            }
            else
            {
                var outward = mid - MeshPlans.Middle(pos, Enumerable.Range(0, pos.Count));
                dotSum += Vector3.Dot(faceN, outward);
            }
        }
        return dotSum >= 0f;
    }

    static List<MeshPlans.Chain> OrderChainsAlongSpine(IReadOnlyList<Vector3> pos, List<MeshPlans.Chain> chains, bool closedLoft)
    {
        int k = chains.Count;
        var centroids = chains.Select(c => MeshPlans.Middle(pos, c.Points)).ToArray();
        List<int>? bestOrder = null;
        double bestLen = double.MaxValue;
        for (int start = 0; start < k; start++)
        {
            var used = new bool[k];
            var order = new List<int>(k) { start };
            used[start] = true;
            double len = 0;
            for (int step = 1; step < k; step++)
            {
                int prev = order[^1], next = -1;
                double dMin = double.MaxValue;
                for (int c = 0; c < k; c++)
                {
                    if (used[c]) continue;
                    double d = Vector3.Distance(centroids[prev], centroids[c]);
                    if (d < dMin) { dMin = d; next = c; }
                }
                order.Add(next);
                used[next] = true;
                len += dMin;
            }
            if (closedLoft) len += Vector3.Distance(centroids[order[^1]], centroids[order[0]]);
            if (len < bestLen) { bestLen = len; bestOrder = order; }
        }
        return bestOrder!.Select(i => chains[i]).ToList();
    }

    static Vector3 CentripetalTangent(Vector3 prev, Vector3 curr, Vector3 next)
    {
        float dt1 = MathF.Sqrt(MathF.Max(1e-8f, Vector3.Distance(prev, curr)));
        float dt2 = MathF.Sqrt(MathF.Max(1e-8f, Vector3.Distance(curr, next)));
        var v1 = (curr - prev) / dt1;
        var v2 = (next - curr) / dt2;
        return ((dt2 * v1 + dt1 * v2) / (dt1 + dt2)) * dt2;
    }

    // ---------- Face Island Partitioning & Boundary Extraction ----------

    static List<HashSet<int>> PartitionFaceIslands(IReadOnlyList<int[]> faces, HashSet<int> selected)
    {
        var edgeToSel = new Dictionary<(int, int), List<int>>();
        foreach (int f in selected)
        {
            var c = faces[f];
            for (int k = 0; k < c.Length; k++)
            {
                var key = MeshPlans.Key(c[k], c[(k + 1) % c.Length]);
                if (!edgeToSel.TryGetValue(key, out var list)) edgeToSel[key] = list = new();
                list.Add(f);
            }
        }
        var seen = new HashSet<int>();
        var islands = new List<HashSet<int>>();
        foreach (int seed in selected)
        {
            if (!seen.Add(seed)) continue;
            var island = new HashSet<int> { seed };
            var queue = new Queue<int>();
            queue.Enqueue(seed);
            while (queue.Count > 0)
            {
                int f = queue.Dequeue();
                var c = faces[f];
                for (int k = 0; k < c.Length; k++)
                {
                    foreach (int g in edgeToSel[MeshPlans.Key(c[k], c[(k + 1) % c.Length])])
                        if (seen.Add(g)) { island.Add(g); queue.Enqueue(g); }
                }
            }
            islands.Add(island);
        }
        return islands;
    }

    static bool TryExtractIslandBoundary(IReadOnlyList<int[]> faces, HashSet<int> island, out List<int> loop, out string? error)
    {
        loop = new();
        error = null;
        var counts = new Dictionary<(int, int), int>();
        foreach (int f in island)
        {
            var c = faces[f];
            for (int k = 0; k < c.Length; k++)
            {
                var key = MeshPlans.Key(c[k], c[(k + 1) % c.Length]);
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
        }
        var next = new Dictionary<int, int>();
        foreach (int f in island)
        {
            var c = faces[f];
            for (int k = 0; k < c.Length; k++)
            {
                int a = c[k], b = c[(k + 1) % c.Length];
                if (counts[MeshPlans.Key(a, b)] != 1) continue;
                if (!next.TryAdd(a, b))
                {
                    error = "selected face group touches itself at a corner (pinched boundary)";
                    return false;
                }
            }
        }
        if (next.Count < 3)
        {
            error = "selected face group has no open boundary loop";
            return false;
        }
        int start = next.Keys.First();
        int cur = start;
        var seen = new HashSet<int>();
        while (seen.Add(cur))
        {
            loop.Add(cur);
            if (!next.TryGetValue(cur, out cur))
            {
                error = "selected face group boundary does not close";
                return false;
            }
        }
        if (cur != start || loop.Count != next.Count)
        {
            error = "selected face group must have a single closed boundary loop";
            return false;
        }
        return true;
    }

    // ---------- Mirror Helpers ----------

    static bool TrySplitMirrorChains(
        IReadOnlyList<Vector3> pos,
        List<MeshPlans.Chain> chains,
        IReadOnlyDictionary<int, int> twins,
        out List<MeshPlans.Chain> oneSide)
    {
        oneSide = new();
        int total = chains.Count;
        var twinOf = new int[total];
        Array.Fill(twinOf, -1);
        for (int c = 0; c < total; c++)
        {
            var pts = chains[c].Points.ToHashSet();
            for (int d = 0; d < total; d++)
            {
                if (d == c || chains[d].Points.Count != chains[c].Points.Count || chains[d].Closed != chains[c].Closed) continue;
                if (chains[d].Points.All(v => twins.TryGetValue(v, out int t) && pts.Contains(t)))
                {
                    twinOf[c] = d;
                    break;
                }
            }
            if (twinOf[c] < 0) return false;
        }

        // Group into K mirror pairs (a, twinOf[a]).
        var pairs = new List<(int A, int B)>();
        var visited = new bool[total];
        for (int c = 0; c < total; c++)
        {
            if (visited[c]) continue;
            int d = twinOf[c];
            if (visited[d] || twinOf[d] != c) return false;
            visited[c] = visited[d] = true;
            pairs.Add((c, d));
        }

        // Pick one coherent side: start with pairs[0].A, then greedily pick the member of each pair closest to the picked side.
        var centroids = chains.Select(c => MeshPlans.Middle(pos, c.Points)).ToArray();
        var pickedIdx = new List<int> { pairs[0].A };
        for (int i = 1; i < pairs.Count; i++)
        {
            var (a, b) = pairs[i];
            float distA = pickedIdx.Min(p => Vector3.Distance(centroids[p], centroids[a]));
            float distB = pickedIdx.Min(p => Vector3.Distance(centroids[p], centroids[b]));
            pickedIdx.Add(distA <= distB ? a : b);
        }
        oneSide = pickedIdx.Select(i => chains[i]).ToList();
        return true;
    }

    static MeshPlans.Rebuild ApplyMirror(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        MeshPlans.Rebuild plan,
        HashSet<int> used,
        IReadOnlyDictionary<int, int>? twins,
        bool mirrorPair)
    {
        if (twins == null) return plan;
        bool ownImage = used.All(v => twins.TryGetValue(v, out int t) && used.Contains(t));
        if (ownImage && !mirrorPair) return plan;
        if (used.Any(v => !twins.ContainsKey(v)))
            return mirrorPair
                ? MeshPlans.Rebuild.Fail("Mirror: the other side's edges don't match this side's (Fix mirror first)")
                : plan;

        var byCorners = new Dictionary<string, int>();
        for (int f = 0; f < faces.Count; f++) byCorners.TryAdd(string.Join(",", faces[f].OrderBy(v => v)), f);

        var points = new List<MeshPlans.NewPoint>(plan.Points);
        var image = new Dictionary<int, int>();
        int Image(int v)
        {
            if (v < pos.Count) return twins[v];
            if (image.TryGetValue(v, out int w)) return w;
            var np = points[v - pos.Count];
            image[v] = w = pos.Count + points.Count;
            points.Add(new MeshPlans.NewPoint(
                new Vector3(-np.P.X, np.P.Y, np.P.Z),
                np.Blend.Select(x => (twins[x.V], x.W)).ToArray()));
            return w;
        }

        var remove = new List<int>(plan.Remove);
        var removeSet = remove.ToHashSet();
        foreach (int rf in plan.Remove)
        {
            var mirroredVerts = faces[rf].Select(v => twins.TryGetValue(v, out int t) ? t : -1).ToArray();
            if (!mirroredVerts.Contains(-1) && byCorners.TryGetValue(string.Join(",", mirroredVerts.OrderBy(v => v)), out int twinFace) && removeSet.Add(twinFace))
                remove.Add(twinFace);
        }

        var add = new List<MeshPlans.NewFace>(plan.Add);
        var made = add.Select(a => string.Join(",", a.Corners.OrderBy(v => v))).ToHashSet();
        foreach (var nf in plan.Add)
        {
            var corners = nf.Corners.Select(Image).Reverse().ToArray();
            if (!made.Add(string.Join(",", corners.OrderBy(v => v)))) continue;
            var sourceImage = faces[nf.Source].Select(v => twins.TryGetValue(v, out int t) ? t : -1).ToArray();
            int source = !sourceImage.Contains(-1) && byCorners.TryGetValue(string.Join(",", sourceImage.OrderBy(v => v)), out int s) ? s : nf.Source;
            add.Add(nf with { Corners = corners, Source = source });
        }
        return new MeshPlans.Rebuild(remove, add, points, null);
    }

    // ---------- Geometry & Topology Utilities ----------

    static Dictionary<(int, int), List<int>> FilteredEdgeFaces(IReadOnlyList<int[]> faces, HashSet<int>? ignoreFaces)
    {
        if (ignoreFaces == null || ignoreFaces.Count == 0) return MeshPlans.EdgeFaces(faces);
        var map = new Dictionary<(int, int), List<int>>();
        for (int f = 0; f < faces.Count; f++)
        {
            if (ignoreFaces.Contains(f)) continue;
            var c = faces[f];
            for (int k = 0; k < c.Length; k++)
            {
                var key = MeshPlans.Key(c[k], c[(k + 1) % c.Length]);
                if (!map.TryGetValue(key, out var l)) map[key] = l = new();
                l.Add(f);
            }
        }
        return map;
    }

    static int[] FacesAlongChain(int[] chain, bool closed, Dictionary<(int, int), List<int>> edgeFaces)
    {
        int n = chain.Length, seg = closed ? n : n - 1;
        var res = new int[seg];
        for (int i = 0; i < seg; i++)
        {
            var key = MeshPlans.Key(chain[i], chain[(i + 1) % n]);
            res[i] = edgeFaces.TryGetValue(key, out var l) ? (l.Count == 1 ? l[0] : -2) : -1;
        }
        return res;
    }

    static bool FaceRuns(int[] face, int a, int b)
    {
        int k = Array.IndexOf(face, a);
        return k >= 0 && face[(k + 1) % face.Length] == b;
    }

    static HashSet<int> ConnectedFaceComponent(IReadOnlyList<int[]> faces, IEnumerable<int> seeds, HashSet<int>? ignoreFaces)
    {
        var edgeFaces = FilteredEdgeFaces(faces, ignoreFaces);
        var comp = new HashSet<int>(seeds);
        var q = new Queue<int>(comp);
        while (q.Count > 0)
        {
            int f = q.Dequeue();
            var c = faces[f];
            for (int k = 0; k < c.Length; k++)
                if (edgeFaces.TryGetValue(MeshPlans.Key(c[k], c[(k + 1) % c.Length]), out var neighbors))
                    foreach (int g in neighbors)
                        if (comp.Add(g)) q.Enqueue(g);
        }
        return comp;
    }

    static Vector3 OnwardTangent(IReadOnlyList<Vector3> pos, IReadOnlyList<int[]> faces, IReadOnlyList<int> chain, IReadOnlyList<int> faceAt, bool closed, int i)
    {
        int n = chain.Count, seg = closed ? n : n - 1;
        var d = Vector3.Zero;
        foreach (int s in new[] { i - 1, i })
        {
            if (!closed && (s < 0 || s >= seg)) continue;
            int si = (s + seg) % seg, f = faceAt[si];
            if (f < 0) continue;
            Vector3 a = pos[chain[si]], b = pos[chain[(si + 1) % n]], nf = MeshPlans.Newell(pos, faces[f]);
            var across = Vector3.Cross(b - a, nf);
            if (across.LengthSquared() < 1e-20f) continue;
            across = Vector3.Normalize(across);
            var centre = faces[f].Aggregate(Vector3.Zero, (sum, v) => sum + pos[v]) / faces[f].Length;
            if (Vector3.Dot(across, centre - (a + b) * 0.5f) > 0) across = -across;
            d += across;
        }
        return d.LengthSquared() < 1e-12f ? Vector3.Zero : Vector3.Normalize(d);
    }

    static Vector3 ChainOutward(IReadOnlyList<Vector3> pos, IReadOnlyList<int[]> faces, int[] chain, int[] faceAt, bool closed, Vector3 toOther, float gap)
    {
        int n = chain.Length;
        var d = Vector3.Zero;
        for (int i = 0; i < n; i++) d += OnwardTangent(pos, faces, chain, faceAt, closed, i);
        return d.Length() > 0.3f * n ? Vector3.Normalize(d) : gap > 1e-6f ? toOther / gap : Vector3.Zero;
    }

    static float[] ArcLengthParams(IReadOnlyList<Vector3> pos, int[] chain, bool closed) =>
        ArcLengthParams(chain, closed, v => pos[v]);

    static float[] ArcLengthParams(int[] chain, bool closed, Func<int, Vector3> at)
    {
        int n = chain.Length, seg = closed ? n : n - 1;
        var u = new float[seg + 1];
        float total = 0f;
        for (int i = 0; i < seg; i++)
        {
            total += Vector3.Distance(at(chain[i]), at(chain[(i + 1) % n]));
            u[i + 1] = total;
        }
        if (total > 1e-9f)
            for (int i = 1; i <= seg; i++) u[i] /= total;
        else
            for (int i = 1; i <= seg; i++) u[i] = i / (float)Math.Max(1, seg);
        return u;
    }

    static Vector3 SampleChainPos(IReadOnlyList<Vector3> pos, int[] chain, bool closed, float u) =>
        SampleChainDetailed(pos, chain, closed, u).Pos;

    static (Vector3 Pos, int V0, int V1, float Frac) SampleChainDetailed(IReadOnlyList<Vector3> pos, int[] chain, bool closed, float u)
    {
        int n = chain.Length, seg = closed ? n : n - 1;
        u = Math.Clamp(u, 0f, 1f);
        var cum = ArcLengthParams(pos, chain, closed);
        for (int i = 0; i < seg; i++)
        {
            if (u <= cum[i + 1] || i == seg - 1)
            {
                float span = cum[i + 1] - cum[i];
                float frac = span > 1e-8f ? Math.Clamp((u - cum[i]) / span, 0f, 1f) : 0f;
                int v0 = chain[i], v1 = chain[(i + 1) % n];
                return (Vector3.Lerp(pos[v0], pos[v1], frac), v0, v1, frac);
            }
        }
        return (pos[chain[0]], chain[0], chain[0], 0f);
    }

    static Vector3 SampleChainOnward(IReadOnlyList<Vector3> pos, IReadOnlyList<int[]> faces, int[] chain, int[] faceAt, bool closed, float u)
    {
        int n = chain.Length, seg = closed ? n : n - 1;
        u = Math.Clamp(u, 0f, 1f);
        var cum = ArcLengthParams(pos, chain, closed);
        for (int i = 0; i < seg; i++)
        {
            if (u <= cum[i + 1] || i == seg - 1)
            {
                float span = cum[i + 1] - cum[i];
                float frac = span > 1e-8f ? Math.Clamp((u - cum[i]) / span, 0f, 1f) : 0f;
                var t0 = OnwardTangent(pos, faces, chain, faceAt, closed, i);
                var t1 = OnwardTangent(pos, faces, chain, faceAt, closed, (i + 1) % n);
                var t = Vector3.Lerp(t0, t1, frac);
                return t.LengthSquared() > 1e-12f ? Vector3.Normalize(t) : Vector3.Zero;
            }
        }
        return Vector3.Zero;
    }

    static (int V, float W)[] NormalizeBlend((int V, float W)[] items)
    {
        var merged = new Dictionary<int, float>();
        foreach (var (v, w) in items)
            if (w > 1e-6f) merged[v] = merged.GetValueOrDefault(v) + w;
        if (merged.Count == 0 && items.Length > 0) merged[items[0].V] = 1f;
        float sum = merged.Values.Sum();
        return merged.Select(kv => (kv.Key, kv.Value / sum)).ToArray();
    }

    static Vector3 ResolvePoint(int v, IReadOnlyList<Vector3> pos, List<MeshPlans.NewPoint>? prevPoints, List<MeshPlans.NewPoint> curPoints, int pointBaseIndex)
    {
        if (v < pos.Count) return pos[v];
        if (v >= pointBaseIndex) return curPoints[v - pointBaseIndex].P;
        return prevPoints![v - pos.Count].P;
    }

    static int NearestFace(IReadOnlyList<Vector3> pos, IReadOnlyList<int[]> faces, Vector3 at)
    {
        int best = -1;
        float bestDist = float.MaxValue;
        for (int f = 0; f < faces.Count; f++)
        {
            var c = MeshPlans.Middle(pos, faces[f]);
            float d = Vector3.DistanceSquared(c, at);
            if (d < bestDist) { bestDist = d; best = f; }
        }
        return best;
    }

    static Vector3 OrthoAxis(Vector3 n)
    {
        var refAxis = MathF.Abs(Vector3.Dot(n, Vector3.UnitY)) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        var c = Vector3.Cross(n, refAxis);
        return c.LengthSquared() > 1e-12f ? Vector3.Normalize(c) : Vector3.UnitX;
    }

    static bool InferFastForward(IReadOnlyList<Vector3> pos, IReadOnlyList<int[]> faces, int[] pa, int[] faceP, int[] qa, int[] faceQ, bool closed)
    {
        int segP = closed ? pa.Length : pa.Length - 1;
        for (int i = 0; i < segP; i++)
            if (faceP[i] >= 0) return FaceRuns(faces[faceP[i]], pa[i], pa[(i + 1) % pa.Length]);
        int segQ = closed ? qa.Length : qa.Length - 1;
        for (int i = 0; i < segQ; i++)
            if (faceQ[i] >= 0) return FaceRuns(faces[faceQ[i]], qa[(i + 1) % qa.Length], qa[i]);
        return OrientOutwardFromCenterline(pos, pa, qa, closed);
    }

    static Vector3 EstimateStripNormal(IReadOnlyList<Vector3> pos, int[] pa, int[] qa, bool closed, bool forward, Vector3 spanDir)
    {
        int n = pa.Length, m = qa.Length;
        int seg = closed ? Math.Min(n, m) : Math.Min(n, m) - 1;
        if (!closed)
        {
            var sum = Vector3.Zero;
            for (int i = 0; i < seg; i++)
            {
                int a0 = pa[i % n], a1 = pa[(i + 1) % n], b0 = qa[i % m], b1 = qa[(i + 1) % m];
                sum += forward
                    ? MeshPlans.Newell(pos, new[] { a1, a0, b0, b1 })
                    : MeshPlans.Newell(pos, new[] { a0, a1, b1, b0 });
            }
            sum -= spanDir * Vector3.Dot(sum, spanDir);
            if (sum.LengthSquared() > 1e-12f) return Vector3.Normalize(sum);
        }
        // For closed loops or degenerate flat spans, choose an orthogonal "up" axis in the plane perpendicular to spanDir.
        var up = Vector3.UnitY - spanDir * Vector3.Dot(Vector3.UnitY, spanDir);
        return up.LengthSquared() > 1e-6f ? Vector3.Normalize(up) : OrthoAxis(spanDir);
    }

    static Vector3 ChainHingeAxis(IReadOnlyList<Vector3> pos, int[] chain, bool closed, Vector3 fallback)
    {
        if (!closed && chain.Length >= 2)
        {
            var d = pos[chain[^1]] - pos[chain[0]];
            if (d.LengthSquared() > 1e-12f) return Vector3.Normalize(d);
        }
        return fallback;
    }

    /// Chord fallback when OnwardTangent is zero (loose edges / standalone face caps): projects span chord
    /// orthogonal to the local chain edge tangent so StartAngleDeg/EndAngleDeg work on 100% of bridges.
    static Vector3 ChordFallbackTangent(IReadOnlyList<Vector3> pos, int[] chain, bool closed, int i, Vector3 chord)
    {
        int n = chain.Length;
        Vector3 prev = pos[closed ? chain[(i - 1 + n) % n] : chain[Math.Max(0, i - 1)]];
        Vector3 next = pos[closed ? chain[(i + 1) % n] : chain[Math.Min(n - 1, i + 1)]];
        Vector3 edgeDir = next - prev;
        Vector3 d = chord;
        if (edgeDir.LengthSquared() > 1e-12f)
        {
            edgeDir = Vector3.Normalize(edgeDir);
            var proj = chord - edgeDir * Vector3.Dot(chord, edgeDir);
            if (proj.LengthSquared() > 1e-12f) d = proj;
        }
        return d.LengthSquared() > 1e-12f ? Vector3.Normalize(d) : Vector3.UnitZ;
    }

    static Vector3 SafeRadial(Vector3 pt, Vector3 center, Vector3 fallback)
    {
        var r = pt - center;
        return r.LengthSquared() > 1e-12f ? Vector3.Normalize(r) : fallback;
    }

    static Vector3 VertexOutwardNormal(IReadOnlyList<Vector3> pos, int[] chain, int[] other, bool closed, int i, bool forward, Vector3 fallback)
    {
        if (closed)
        {
            var c = MeshPlans.Middle(pos, chain);
            return SafeRadial(pos[chain[i]], c, fallback);
        }
        int n = chain.Length;
        Vector3 edge = pos[chain[Math.Min(n - 1, i + 1)]] - pos[chain[Math.Max(0, i - 1)]];
        Vector3 span = pos[other[Math.Min(other.Length - 1, i)]] - pos[chain[i]];
        var nrm = Vector3.Cross(span, edge);
        if (!forward) nrm = -nrm;
        return nrm.LengthSquared() > 1e-12f ? Vector3.Normalize(nrm) : fallback;
    }

    static Vector3 RotateIntoNormal(Vector3 tangent, Vector3 normal, float angleRad)
    {
        if (tangent.LengthSquared() < 1e-12f) return tangent;
        var t = Vector3.Normalize(tangent);
        var n = normal - t * Vector3.Dot(normal, t);
        if (n.LengthSquared() < 1e-12f) n = OrthoAxis(t);
        else n = Vector3.Normalize(n);
        var res = t * MathF.Cos(angleRad) + n * MathF.Sin(angleRad);
        return res.LengthSquared() > 1e-12f ? Vector3.Normalize(res) : t;
    }
}
