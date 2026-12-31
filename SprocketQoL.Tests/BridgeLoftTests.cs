using System.Numerics;
using SprocketQoL;

/// Offline unit tests for Bridge, Multi-Loop Loft & Grid Fill 2.0 (Phase 3).
public static class BridgeLoftTests
{
    static int checks;
    static void Check(bool ok, string message) { checks++; if (!ok) throw new Exception("BridgeLoftTests FAILED: " + message); }

    static (List<Vector3> Pos, List<int[]> Faces) Applied(List<Vector3> pos, List<int[]> faces, MeshPlans.Rebuild r)
    {
        var p = pos.Concat(r.Points.Select(x => x.P)).ToList();
        var gone = r.Remove.ToHashSet();
        return (p, faces.Where((_, i) => !gone.Contains(i)).Concat(r.Add.Select(a => a.Corners)).ToList());
    }

    static bool ConsistentManifold(List<int[]> faces, bool closed = false)
    {
        var sides = new Dictionary<(int, int), int>();
        foreach (var f in faces)
            for (int k = 0; k < f.Length; k++)
                sides[(f[k], f[(k + 1) % f.Length])] = sides.GetValueOrDefault((f[k], f[(k + 1) % f.Length])) + 1;
        return sides.All(s => s.Value == 1 && (closed ? sides.GetValueOrDefault((s.Key.Item2, s.Key.Item1)) == 1 : sides.GetValueOrDefault((s.Key.Item2, s.Key.Item1)) <= 1));
    }

    static bool NoZeroNormals(IReadOnlyList<Vector3> pos, IEnumerable<int[]> faces)
    {
        foreach (var f in faces)
        {
            if (f.Length < 3 || f.Length > 4) return false;
            if (MeshPlans.ZeroNormal(pos[f[0]], pos[f[1]], pos[f[2]])) return false;
            if (f.Length == 4 && MeshPlans.ZeroNormal(pos[f[0]], pos[f[2]], pos[f[3]])) return false;
        }
        return true;
    }

    static List<Vector3> CircleRing(int count, float radius, float z, float xOffset = 0f) =>
        Enumerable.Range(0, count).Select(i =>
        {
            float a = i * MathF.Tau / count;
            return new Vector3(xOffset + radius * MathF.Cos(a), radius * MathF.Sin(a), z);
        }).ToList();

    static IEnumerable<(int, int)> RingEdges(int start, int count) =>
        Enumerable.Range(0, count).Select(i => (start + i, start + (i + 1) % count));

    public static void Run()
    {
        checks = 0;
        TestEqualTwoLoopRegression();
        TestUnequalLoopsAndOpenChains();
        TestMultiLoopLoft();
        TestFaceToFaceBridge();
        TestBulgeTwistAndWeld();
        TestGridFill();
        TestTight180UBendAntiFold();
        TestFlipSmoothAndBulgeDirections();
        TestBridge3CurveShapingAndCanvasBoot();
        Console.WriteLine($"BRIDGE_LOFT_TESTS_OK: {checks} checks");
    }

    // (a) Equal 2-loop bridge (regression check)
    static void TestEqualTwoLoopRegression()
    {
        var pos = new List<Vector3>
        {
            new(0, 0, 0), new(1, 0, 0), new(1, 1, 0), new(0, 1, 0),
            new(0, 0, 1), new(1, 0, 1), new(1, 1, 1), new(0, 1, 1),
        };
        var faces = new List<int[]> { new[] { 0, 3, 2, 1 }, new[] { 4, 5, 6, 7 } };
        var edges = RingEdges(0, 4).Concat(RingEdges(4, 4)).ToList();
        var plan = BridgeLoft.BridgeEdges(pos, faces, edges, new BridgeOptions(Cuts: 3, Smoothness: 0f, Mode: BridgeMode.Linear));
        Check(plan.Why == null, $"equal 2-loop bridge succeeded ({plan.Why})");
        Check(plan.Add.Count == 16, $"equal 2-loop bridge 3 cuts -> 16 quads (got {plan.Add.Count})");
        Check(MeshPlans.Check(pos, faces, plan, gaps: false) == null, $"equal 2-loop passes MeshPlans.Check ({MeshPlans.Check(pos, faces, plan, gaps: false)})");
        var (p, f) = Applied(pos, faces, plan);
        Check(ConsistentManifold(f, closed: true), "equal 2-loop bridge closes into watertight manifold");
        Check(NoZeroNormals(p, plan.Add.Select(a => a.Corners)), "equal 2-loop bridge has no zero normals");
    }

    // (b) Unequal vertex count loops (16 <-> 8 closed ring, 7 <-> 4 open chain)
    static void TestUnequalLoopsAndOpenChains()
    {
        // 16 <-> 8 closed circular rings (plus a dummy source face far away so settings copy works)
        var pos = new List<Vector3>();
        pos.AddRange(CircleRing(16, 1.0f, 0f));
        pos.AddRange(CircleRing(8, 0.7f, 1.0f));
        pos.AddRange(new[] { new Vector3(10, 0, 0), new Vector3(11, 0, 0), new Vector3(11, 1, 0), new Vector3(10, 1, 0) });
        var faces = new List<int[]> { new[] { 24, 25, 26, 27 } };
        var edges = RingEdges(0, 16).Concat(RingEdges(16, 8)).ToList();

        foreach (int cuts in new[] { 0, 3 })
        {
            var plan = BridgeLoft.BridgeEdges(pos, faces, edges, new BridgeOptions(Cuts: cuts, Smoothness: 0.5f));
            Check(plan.Why == null, $"16<->8 closed bridge (cuts={cuts}) succeeded ({plan.Why})");
            Check(MeshPlans.Check(pos, faces, plan, gaps: false) == null, $"16<->8 closed bridge (cuts={cuts}) passes Check ({MeshPlans.Check(pos, faces, plan, gaps: false)})");
            var (p, f) = Applied(pos, faces, plan);
            var bridgeOnly = plan.Add.Select(a => a.Corners).ToList();
            Check(ConsistentManifold(bridgeOnly, closed: false), $"16<->8 closed bridge (cuts={cuts}) is manifold with zero T-junctions");
            Check(NoZeroNormals(p, bridgeOnly), $"16<->8 closed bridge (cuts={cuts}) has zero degenerate normals");
            // Verify boundary open edges count == 16 + 8 = 24 (no internal cracks or T-junctions).
            var edgeUse = new Dictionary<(int, int), int>();
            foreach (var bf in bridgeOnly)
                for (int k = 0; k < bf.Length; k++)
                {
                    var key = MeshPlans.Key(bf[k], bf[(k + 1) % bf.Length]);
                    edgeUse[key] = edgeUse.GetValueOrDefault(key) + 1;
                }
            int openCount = edgeUse.Values.Count(c => c == 1);
            Check(openCount == 24, $"16<->8 closed bridge (cuts={cuts}) has exactly 24 boundary edges (got {openCount})");
            Check(edgeUse.Values.All(c => c <= 2), $"16<->8 closed bridge (cuts={cuts}) has no non-manifold edges");
        }

        // 7 <-> 4 open chains
        var openPos = new List<Vector3>();
        for (int i = 0; i < 7; i++) openPos.Add(new Vector3(i / 6f, 0, 0));
        for (int i = 0; i < 4; i++) openPos.Add(new Vector3(i / 3f, 0, 1));
        openPos.AddRange(new[] { new Vector3(0, 0, -1), new Vector3(1, 0, -1), new Vector3(1, 1, -1), new Vector3(0, 1, -1) });
        var openFaces = new List<int[]> { new[] { 11, 12, 13, 14 } };
        var openEdges = Enumerable.Range(0, 6).Select(i => (i, i + 1))
            .Concat(Enumerable.Range(7, 3).Select(i => (i, i + 1))).ToList();
        var openPlan = BridgeLoft.BridgeEdges(openPos, openFaces, openEdges, new BridgeOptions(Cuts: 2, Smoothness: 0f, Mode: BridgeMode.Linear));
        Check(openPlan.Why == null, $"7<->4 open chain bridge succeeded ({openPlan.Why})");
        Check(MeshPlans.Check(openPos, openFaces, openPlan, gaps: false) == null, $"7<->4 open chain passes Check ({MeshPlans.Check(openPos, openFaces, openPlan, gaps: false)})");
        var (op, _) = Applied(openPos, openFaces, openPlan);
        var openAdded = openPlan.Add.Select(a => a.Corners).ToList();
        Check(ConsistentManifold(openAdded, closed: false), "7<->4 open chain is manifold");
        Check(NoZeroNormals(op, openAdded), "7<->4 open chain has zero degenerate normals");
    }

    // (c) Multi-loop loft (4 sequential ribs + cyclic closed tube)
    static void TestMultiLoopLoft()
    {
        var pos = new List<Vector3>();
        // 4 sequential 8-sided ribs at z = 0, 1, 2, 3 with varying radius (cast hull nose)
        pos.AddRange(CircleRing(8, 0.5f, 0f));
        pos.AddRange(CircleRing(8, 0.9f, 1f));
        pos.AddRange(CircleRing(8, 1.0f, 2f));
        pos.AddRange(CircleRing(8, 0.6f, 3f));
        pos.AddRange(new[] { new Vector3(10, 0, 0), new Vector3(11, 0, 0), new Vector3(11, 1, 0), new Vector3(10, 1, 0) });
        var faces = new List<int[]> { new[] { 32, 33, 34, 35 } };
        // Provide in scrambled order to verify spine ordering!
        var edges = RingEdges(16, 8).Concat(RingEdges(0, 8)).Concat(RingEdges(24, 8)).Concat(RingEdges(8, 8)).ToList();

        var loft = BridgeLoft.BridgeEdges(pos, faces, edges, new BridgeOptions(Cuts: 2, Smoothness: 0.8f, Mode: BridgeMode.Spline));
        Check(loft.Why == null, $"4-rib open loft succeeded ({loft.Why})");
        Check(loft.Add.Count == 3 * 3 * 8, $"4-rib loft (3 spans * 3 rows * 8 segs = 72 quads, got {loft.Add.Count})");
        Check(MeshPlans.Check(pos, faces, loft, gaps: false) == null, $"4-rib loft passes Check ({MeshPlans.Check(pos, faces, loft, gaps: false)})");
        var (lp, _) = Applied(pos, faces, loft);
        Check(ConsistentManifold(loft.Add.Select(a => a.Corners).ToList(), closed: false), "4-rib loft is manifold");
        Check(NoZeroNormals(lp, loft.Add.Select(a => a.Corners)), "4-rib loft has no zero normals");

        // Cyclic closed torus tube from 4 ribs arranged in a circle!
        var torusPos = new List<Vector3>();
        const float major = 2.0f, minor = 0.4f;
        for (int k = 0; k < 4; k++)
        {
            float phi = k * MathF.Tau / 4f;
            var center = new Vector3(major * MathF.Cos(phi), 0, major * MathF.Sin(phi));
            var radial = new Vector3(MathF.Cos(phi), 0, MathF.Sin(phi));
            for (int i = 0; i < 8; i++)
            {
                float theta = i * MathF.Tau / 8f;
                torusPos.Add(center + radial * (minor * MathF.Cos(theta)) + Vector3.UnitY * (minor * MathF.Sin(theta)));
            }
        }
        torusPos.AddRange(new[] { new Vector3(20, 0, 0), new Vector3(21, 0, 0), new Vector3(21, 1, 0), new Vector3(20, 1, 0) });
        var torusFaces = new List<int[]> { new[] { 32, 33, 34, 35 } };
        var torusEdges = Enumerable.Range(0, 4).SelectMany(k => RingEdges(k * 8, 8)).ToList();
        var cyclic = BridgeLoft.BridgeEdges(torusPos, torusFaces, torusEdges, new BridgeOptions(Cuts: 2, Smoothness: 0.7f, Mode: BridgeMode.Spline, ClosedLoft: true));
        Check(cyclic.Why == null, $"cyclic 4-rib torus loft succeeded ({cyclic.Why})");
        Check(cyclic.Add.Count == 4 * 3 * 8, $"cyclic torus loft = 96 quads (got {cyclic.Add.Count})");
        Check(MeshPlans.Check(torusPos, torusFaces, cyclic, gaps: false) == null, $"cyclic torus loft passes Check ({MeshPlans.Check(torusPos, torusFaces, cyclic, gaps: false)})");
        var (tp, _) = Applied(torusPos, torusFaces, cyclic);
        Check(ConsistentManifold(cyclic.Add.Select(a => a.Corners).ToList(), closed: true), "cyclic torus loft is closed watertight manifold");
        Check(NoZeroNormals(tp, cyclic.Add.Select(a => a.Corners)), "cyclic torus loft has no zero normals");
    }

    // (d) Face-to-face bridge: opposing shell faces -> tunnel with caps removed; standalone faces -> solid strut
    static void TestFaceToFaceBridge()
    {
        // Unit cube [0..1]^3 with outward-facing faces: select bottom (0) and top (1) -> hollow tunnel!
        var cubePos = new List<Vector3>
        {
            new(0, 0, 0), new(1, 0, 0), new(1, 1, 0), new(0, 1, 0),
            new(0, 0, 1), new(1, 0, 1), new(1, 1, 1), new(0, 1, 1),
        };
        var cubeFaces = new List<int[]>
        {
            new[] { 0, 3, 2, 1 }, // 0: bottom (-Z)
            new[] { 4, 5, 6, 7 }, // 1: top (+Z)
            new[] { 0, 1, 5, 4 }, // 2: front (-Y)
            new[] { 1, 2, 6, 5 }, // 3: right (+X)
            new[] { 2, 3, 7, 6 }, // 4: back (+Y)
            new[] { 3, 0, 4, 7 }, // 5: left (-X)
        };
        var tunnel = BridgeLoft.BridgeFaces(cubePos, cubeFaces, new[] { 0, 1 }, new BridgeOptions(Cuts: 1, Smoothness: 0f, Mode: BridgeMode.Linear));
        Check(tunnel.Why == null, $"face-to-face tunnel succeeded ({tunnel.Why})");
        Check(tunnel.Remove.OrderBy(x => x).SequenceEqual(new[] { 0, 1 }), "tunnel removes both selected cap faces");
        Check(MeshPlans.Check(cubePos, cubeFaces, tunnel, gaps: false) == null, $"tunnel passes Check ({MeshPlans.Check(cubePos, cubeFaces, tunnel, gaps: false)})");
        var (tp, tf) = Applied(cubePos, cubeFaces, tunnel);
        Check(ConsistentManifold(tf, closed: true), "tunnel through cube is a closed manifold");
        // Verify tunnel wall normals point inward toward cube center (0.5, 0.5, 0.5).
        foreach (var nf in tunnel.Add)
        {
            var n = MeshPlans.Newell(tp, nf.Corners);
            var fc = MeshPlans.Middle(tp, nf.Corners);
            var toCenter = new Vector3(0.5f, 0.5f, fc.Z) - fc;
            Check(Vector3.Dot(n, toCenter) > 0, "tunnel wall normal points inward toward tunnel axis");
        }

        // Two standalone faces at z = 0 and z = 1 -> solid strut (outward normals)
        var strutPos = new List<Vector3>
        {
            new(0, 0, 0), new(1, 0, 0), new(1, 1, 0), new(0, 1, 0),
            new(0, 0, 1), new(1, 0, 1), new(1, 1, 1), new(0, 1, 1),
        };
        var strutFaces = new List<int[]> { new[] { 0, 3, 2, 1 }, new[] { 4, 5, 6, 7 } };
        var strut = BridgeLoft.BridgeFaces(strutPos, strutFaces, new[] { 0, 1 }, new BridgeOptions(Cuts: 1, Smoothness: 0f, Mode: BridgeMode.Linear));
        Check(strut.Why == null, $"standalone face-to-face strut succeeded ({strut.Why})");
        Check(strut.Remove.OrderBy(x => x).SequenceEqual(new[] { 0, 1 }), "standalone strut removes selected cap faces");
        Check(MeshPlans.Check(strutPos, strutFaces, strut, gaps: false) == null, $"standalone strut passes Check ({MeshPlans.Check(strutPos, strutFaces, strut, gaps: false)})");
        var (sp, _) = Applied(strutPos, strutFaces, strut);
        foreach (var nf in strut.Add)
        {
            var n = MeshPlans.Newell(sp, nf.Corners);
            var fc = MeshPlans.Middle(sp, nf.Corners);
            var outward = fc - new Vector3(0.5f, 0.5f, fc.Z);
            Check(Vector3.Dot(n, outward) > 0, "standalone solid strut wall normal points outward");
        }
    }

    // (e) Profile Bulge (+0.5 / -0.5), Twist (+2), Merge / Weld Loops (0.5)
    static void TestBulgeTwistAndWeld()
    {
        var pos = new List<Vector3>();
        pos.AddRange(CircleRing(8, 1.0f, 0f));
        pos.AddRange(CircleRing(8, 1.0f, 2f));
        pos.AddRange(new[] { new Vector3(10, 0, 0), new Vector3(11, 0, 0), new Vector3(11, 1, 0), new Vector3(10, 1, 0) });
        var faces = new List<int[]> { new[] { 16, 17, 18, 19 } };
        var edges = RingEdges(0, 8).Concat(RingEdges(8, 8)).ToList();

        // Bulge +0.5 -> middle ring radius > 1.0
        var bulged = BridgeLoft.BridgeEdges(pos, faces, edges, new BridgeOptions(Cuts: 3, Smoothness: 0f, Bulge: 0.5f, Mode: BridgeMode.Linear));
        Check(bulged.Why == null && MeshPlans.Check(pos, faces, bulged, gaps: false) == null, $"bulge +0.5 valid ({bulged.Why})");
        float maxR = bulged.Points.Max(p => new Vector2(p.P.X, p.P.Y).Length());
        Check(maxR > 1.15f, $"bulge +0.5 inflates middle ring radius > 1.15 (got {maxR:F3})");

        // Pinch -0.5 -> middle ring radius < 1.0
        var pinched = BridgeLoft.BridgeEdges(pos, faces, edges, new BridgeOptions(Cuts: 3, Smoothness: 0f, Bulge: -0.5f, Mode: BridgeMode.Linear));
        Check(pinched.Why == null && MeshPlans.Check(pos, faces, pinched, gaps: false) == null, $"pinch -0.5 valid ({pinched.Why})");
        float minR = pinched.Points.Min(p => new Vector2(p.P.X, p.P.Y).Length());
        Check(minR < 0.85f, $"pinch -0.5 contracts middle ring radius < 0.85 (got {minR:F3})");

        // Twist +2 -> vertex 0 pairs with shifted vertex on second loop
        var noTwist = BridgeLoft.BridgeEdges(pos, faces, edges, new BridgeOptions(Cuts: 0, Smoothness: 0f, Twist: 0, Mode: BridgeMode.Linear));
        var twisted = BridgeLoft.BridgeEdges(pos, faces, edges, new BridgeOptions(Cuts: 0, Smoothness: 0f, Twist: 2, Mode: BridgeMode.Linear));
        Check(twisted.Why == null && MeshPlans.Check(pos, faces, twisted, gaps: false) == null, $"twist +2 valid ({twisted.Why})");
        var edge0NoTwist = noTwist.Add.First(f => f.Corners.Contains(0) && f.Corners.Contains(1)).Corners;
        var edge0Twisted = twisted.Add.First(f => f.Corners.Contains(0) && f.Corners.Contains(1)).Corners;
        Check(!edge0NoTwist.OrderBy(x => x).SequenceEqual(edge0Twisted.OrderBy(x => x)), "twist +2 rotates loop pairing");

        // Merge / Weld Loops (0.5) on two plates with a gap
        var wPos = new List<Vector3>
        {
            new(0, 0, 0), new(1, 0, 0), new(1, 1, 0), new(0, 1, 0),
            new(2, 0, 0), new(3, 0, 0), new(3, 1, 0), new(2, 1, 0),
        };
        var wFaces = new List<int[]> { new[] { 0, 1, 2, 3 }, new[] { 4, 5, 6, 7 } };
        var weld = BridgeLoft.BridgeEdges(wPos, wFaces, new[] { (1, 2), (4, 7) }, new BridgeOptions(Mode: BridgeMode.Weld, MergeFactor: 0.5f));
        Check(weld.Why == null, $"weld loops succeeded ({weld.Why})");
        Check(weld.Remove.Count == 2 && weld.Add.Count == 2, $"weld remaps 2 faces without adding strip faces (remove={weld.Remove.Count}, add={weld.Add.Count})");
        Check(weld.Points.Count == 2 && weld.Points.All(p => MathF.Abs(p.P.X - 1.5f) < 1e-5f), "weld at 0.5 places seam at midpoint X=1.5");
        Check(MeshPlans.Check(wPos, wFaces, weld, gaps: false) == null, $"weld passes Check ({MeshPlans.Check(wPos, wFaces, weld, gaps: false)})");
        var (_, wf) = Applied(wPos, wFaces, weld);
        Check(ConsistentManifold(wf, closed: false), "welded plates share clean manifold seam");
    }

    // (f) Grid Fill on 12-edge closed loop (quad grid, valid normals)
    static void TestGridFill()
    {
        // 12-edge square ring (3 edges per side) surrounded by a 1-quad-wide tilted rim so smooth curvature applies.
        var pos = new List<Vector3>();
        // Inner 12-point loop (square [0..3]x[0..3] on z=0)
        int[] dx = { 0, 1, 2, 3, 3, 3, 3, 2, 1, 0, 0, 0 };
        int[] dy = { 0, 0, 0, 0, 1, 2, 3, 3, 3, 3, 2, 1 };
        for (int i = 0; i < 12; i++) pos.Add(new Vector3(dx[i], dy[i], 0));
        // Outer 12-point rim sloping downward (z = -0.4)
        for (int i = 0; i < 12; i++)
        {
            var v = pos[i] - new Vector3(1.5f, 1.5f, 0);
            pos.Add(new Vector3(1.5f, 1.5f, 0) + v * 1.4f + new Vector3(0, 0, -0.4f));
        }
        var faces = new List<int[]>();
        for (int i = 0; i < 12; i++)
        {
            int j = (i + 1) % 12;
            faces.Add(new[] { 12 + i, 12 + j, j, i }); // rim faces outward/upward (+Z), running j -> i on inner loop
        }

        // Test direct GridFillLoop AND delegation via BridgeEdges with 1 closed loop!
        var grid = BridgeLoft.GridFillLoop(pos, faces, Enumerable.Range(0, 12).ToList(), smoothness: 0.6f, offset: 0);
        Check(grid.Why == null, $"12-edge Grid Fill succeeded ({grid.Why})");
        Check(grid.Add.Count == 9 && grid.Add.All(f => f.Corners.Length == 4), $"12-edge Grid Fill emits 3x3 = 9 quads (got {grid.Add.Count})");
        Check(grid.Points.Count == 4, $"12-edge Grid Fill creates 4 interior points (got {grid.Points.Count})");
        Check(grid.Points.All(p => p.P.Z > 0.01f), "curved Grid Fill domes upward smoothly to match sloping rim");
        Check(MeshPlans.Check(pos, faces, grid, gaps: false) == null, $"12-edge Grid Fill passes Check ({MeshPlans.Check(pos, faces, grid, gaps: false)})");
        var (gp, gf) = Applied(pos, faces, grid);
        Check(ConsistentManifold(gf, closed: false), "12-edge Grid Fill joins rim into consistent manifold");
        Check(NoZeroNormals(gp, grid.Add.Select(a => a.Corners)), "12-edge Grid Fill has valid normals");

        // Delegation via BridgeEdges on 1 closed loop
        var viaBridge = BridgeLoft.BridgeEdges(pos, faces, RingEdges(0, 12), new BridgeOptions(Smoothness: 0.6f));
        Check(viaBridge.Why == null && viaBridge.Add.Count == 9, $"BridgeEdges delegates 1 closed loop to GridFillLoop ({viaBridge.Why})");

        // Odd 9-edge closed loop -> 1 corner triangle + 4-quad grid
        var oddPos = CircleRing(9, 1.0f, 0f);
        oddPos.AddRange(new[] { new Vector3(10, 0, 0), new Vector3(11, 0, 0), new Vector3(11, 1, 0), new Vector3(10, 1, 0) });
        var oddFaces = new List<int[]> { new[] { 9, 10, 11, 12 } };
        var oddGrid = BridgeLoft.GridFillLoop(oddPos, oddFaces, Enumerable.Range(0, 9).ToList(), smoothness: 0f);
        Check(oddGrid.Why == null && oddGrid.Add.Count == 5, $"9-edge odd Grid Fill emits 1 tri + 4 quads ({oddGrid.Why}, count={oddGrid.Add.Count})");
        Check(MeshPlans.Check(oddPos, oddFaces, oddGrid, gaps: false) == null, $"9-edge odd Grid Fill passes Check ({MeshPlans.Check(oddPos, oddFaces, oddGrid, gaps: false)})");
        var (op, _) = Applied(oddPos, oddFaces, oddGrid);
        Check(ConsistentManifold(oddGrid.Add.Select(a => a.Corners).ToList(), closed: false), "9-edge odd Grid Fill is manifold");
        Check(NoZeroNormals(op, oddGrid.Add.Select(a => a.Corners)), "9-edge odd Grid Fill has valid normals");
    }

    // (g) Tight 180-degree U-bend adaptive anti-fold clamping
    static void TestTight180UBendAntiFold()
    {
        // Two wide plates side-by-side in a very tight 180° U-turn with high Smoothness (2.0) that would fold without clamping!
        var pos = new List<Vector3>
        {
            // Plate 1: lying on y = 0, x in [0..1], z in [-1..0], open edge at z = 0 running (0,0,0)-(1,0,0), facing +Y
            new(0, 0, -1), new(1, 0, -1), new(1, 0, 0), new(0, 0, 0),
            // Plate 2: very close above at y = 0.08, x in [0..1], z in [-1..0], open edge at z = 0, facing -Y (U-turn)
            new(0, 0.08f, -1), new(1, 0.08f, -1), new(1, 0.08f, 0), new(0, 0.08f, 0),
        };
        var faces = new List<int[]>
        {
            new[] { 0, 1, 2, 3 }, // normal +Y, open edge 2->3
            new[] { 4, 7, 6, 5 }, // normal -Y, open edge 7->6
        };
        var plan = BridgeLoft.BridgeEdges(pos, faces, new[] { (2, 3), (6, 7) }, new BridgeOptions(Cuts: 6, Smoothness: 2.0f, Mode: BridgeMode.Surface));
        Check(plan.Why == null, $"tight 180-degree U-bend succeeded via adaptive anti-fold clamping ({plan.Why})");
        Check(MeshPlans.Check(pos, faces, plan, gaps: false) == null, $"tight 180-degree U-bend passes Check ({MeshPlans.Check(pos, faces, plan, gaps: false)})");
        var (up, uf) = Applied(pos, faces, plan);
        Check(ConsistentManifold(uf, closed: false), "tight 180-degree U-bend is consistent manifold");
        Check(NoZeroNormals(up, plan.Add.Select(a => a.Corners)), "tight 180-degree U-bend has valid normals");

        // Self-healing winding on two disconnected plates facing opposite ways
        var pOpp = new List<Vector3>
        {
            new(0, 0, 0), new(1, 0, 0), new(1, 1, 0), new(0, 1, 0),
            new(2, 0, 0), new(3, 0, 0), new(3, 1, 0), new(2, 1, 0),
        };
        var fOpp = new List<int[]> { new[] { 0, 1, 2, 3 }, new[] { 4, 7, 6, 5 } }; // second plate flipped!
        var healed = BridgeLoft.BridgeEdges(pOpp, fOpp, new[] { (1, 2), (4, 7) }, new BridgeOptions(Cuts: 1, Smoothness: 0f, Mode: BridgeMode.Linear));
        Check(healed.Why == null, $"self-healing opposing disconnected plates succeeded ({healed.Why})");
        Check(MeshPlans.Check(pOpp, fOpp, healed, gaps: false) == null, $"self-healing plates pass Check ({MeshPlans.Check(pOpp, fOpp, healed, gaps: false)})");
        var (_, hf) = Applied(pOpp, fOpp, healed);
        Check(ConsistentManifold(hf, closed: false), "self-healing opposing plates form consistent manifold");

        // Mirror twin-set separation on 3-rib (6-chain) loft
        var mPos = new List<Vector3>();
        for (int r = 0; r < 3; r++) mPos.AddRange(CircleRing(6, 0.4f, r * 1.0f, xOffset: 2.0f));
        int halfVerts = mPos.Count;
        for (int i = 0; i < halfVerts; i++) mPos.Add(new Vector3(-mPos[i].X, mPos[i].Y, mPos[i].Z));
        mPos.AddRange(new[] { new Vector3(10, 0, 0), new Vector3(11, 0, 0), new Vector3(11, 1, 0), new Vector3(10, 1, 0) });
        var mFaces = new List<int[]> { new[] { 2 * halfVerts, 2 * halfVerts + 1, 2 * halfVerts + 2, 2 * halfVerts + 3 } };
        var mTwins = MeshPlans.Twins(mPos, Enumerable.Range(0, 2 * halfVerts), 1e-4f);
        var mEdges = Enumerable.Range(0, 6).SelectMany(k => RingEdges(k * 6, 6)).ToList();
        var mLoft = BridgeLoft.BridgeEdges(mPos, mFaces, mEdges, new BridgeOptions(Cuts: 1, Smoothness: 0.5f, Mode: BridgeMode.Spline), mTwins);
        Check(mLoft.Why == null, $"mirrored 6-chain (2x3 rib) loft succeeded ({mLoft.Why})");
        Check(mLoft.Add.Count == 2 * 2 * 2 * 6, $"mirrored 2x3 rib loft emits 48 quads (got {mLoft.Add.Count})");
        Check(MeshPlans.Check(mPos, mFaces, mLoft, gaps: false) == null, $"mirrored 2x3 rib loft passes Check ({MeshPlans.Check(mPos, mFaces, mLoft, gaps: false)})");
        Check(ConsistentManifold(mLoft.Add.Select(a => a.Corners).ToList(), closed: false), "mirrored 2x3 rib loft is manifold");
    }

    // (h) FlipSmooth & BulgeDirection (Flip / UpY / SideX / ForwardZ)
    static void TestFlipSmoothAndBulgeDirections()
    {
        // Standing plate + lying plate (L-corner): FlipSmooth = false bows outward (-Y/-Z), FlipSmooth = true bows opposite (+Y/+Z)!
        var lPos = new List<Vector3>
        {
            new(0, 1, 0), new(1, 1, 0), new(1, 2, 0), new(0, 2, 0),
            new(0, 0, 1), new(1, 0, 1), new(1, 0, 2), new(0, 0, 2),
        };
        var lFaces = new List<int[]> { new[] { 0, 1, 2, 3 }, new[] { 4, 7, 6, 5 } };
        var normCurve = BridgeLoft.BridgeEdges(lPos, lFaces, new[] { (0, 1), (4, 5) },
            new BridgeOptions(Cuts: 5, Smoothness: 1f, Mode: BridgeMode.Surface, FlipSmooth: false));
        var flipCurve = BridgeLoft.BridgeEdges(lPos, lFaces, new[] { (0, 1), (4, 5) },
            new BridgeOptions(Cuts: 5, Smoothness: 1f, Mode: BridgeMode.Surface, FlipSmooth: true));
        Check(normCurve.Why == null && flipCurve.Why == null, $"FlipSmooth bridge valid ({normCurve.Why ?? flipCurve.Why})");
        Check(MeshPlans.Check(lPos, lFaces, flipCurve, gaps: false) == null, $"FlipSmooth passes Check ({MeshPlans.Check(lPos, lFaces, flipCurve, gaps: false)})");
        var midNorm = normCurve.Points.Aggregate(Vector3.Zero, (s, p) => s + p.P) / normCurve.Points.Count;
        var midFlip = flipCurve.Points.Aggregate(Vector3.Zero, (s, p) => s + p.P) / flipCurve.Points.Count;
        var linearMid = new Vector3(0.5f, 0.5f, 0.5f);
        Check(Vector3.Dot(midNorm - linearMid, midFlip - linearMid) < 0f,
            $"FlipSmooth reverses curve bow relative to linear midpoint (norm={midNorm}, flip={midFlip})");

        // BulgeDirection tests on two circular rings along Z = 0..2
        var rPos = new List<Vector3>();
        rPos.AddRange(CircleRing(8, 1.0f, 0f));
        rPos.AddRange(CircleRing(8, 1.0f, 2f));
        rPos.AddRange(new[] { new Vector3(10, 0, 0), new Vector3(11, 0, 0), new Vector3(11, 1, 0), new Vector3(10, 1, 0) });
        var rFaces = new List<int[]> { new[] { 16, 17, 18, 19 } };
        var rEdges = RingEdges(0, 8).Concat(RingEdges(8, 8)).ToList();

        // BulgeDir.Flip with +0.5 contracts like -0.5 Auto
        var flippedBulge = BridgeLoft.BridgeEdges(rPos, rFaces, rEdges,
            new BridgeOptions(Cuts: 3, Smoothness: 0f, Bulge: 0.5f, Mode: BridgeMode.Linear, BulgeDir: BulgeDirection.Flip));
        Check(flippedBulge.Why == null && MeshPlans.Check(rPos, rFaces, flippedBulge, gaps: false) == null, "BulgeDir.Flip valid");
        float flipMinR = flippedBulge.Points.Min(p => new Vector2(p.P.X, p.P.Y).Length());
        Check(flipMinR < 0.85f, $"BulgeDir.Flip with +0.5 contracts radius < 0.85 (got {flipMinR:F3})");

        // UpY, SideX, ForwardZ displace centroid along +Y, +X, +Z respectively
        var bUp = BridgeLoft.BridgeEdges(rPos, rFaces, rEdges,
            new BridgeOptions(Cuts: 3, Smoothness: 0f, Bulge: 0.5f, Mode: BridgeMode.Linear, BulgeDir: BulgeDirection.UpY));
        var bSide = BridgeLoft.BridgeEdges(rPos, rFaces, rEdges,
            new BridgeOptions(Cuts: 3, Smoothness: 0f, Bulge: 0.5f, Mode: BridgeMode.Linear, BulgeDir: BulgeDirection.SideX));
        var bFwd = BridgeLoft.BridgeEdges(rPos, rFaces, rEdges,
            new BridgeOptions(Cuts: 3, Smoothness: 0f, Bulge: 0.5f, Mode: BridgeMode.Linear, BulgeDir: BulgeDirection.ForwardZ));
        Check(bUp.Why == null && bSide.Why == null && bFwd.Why == null, "Axis BulgeDirections succeed");
        Check(MeshPlans.Check(rPos, rFaces, bUp, gaps: false) == null, "BulgeDir.UpY passes Check");
        Check(MeshPlans.Check(rPos, rFaces, bSide, gaps: false) == null, "BulgeDir.SideX passes Check");
        Check(MeshPlans.Check(rPos, rFaces, bFwd, gaps: false) == null, "BulgeDir.ForwardZ passes Check");
        var avgUp = bUp.Points.Aggregate(Vector3.Zero, (s, p) => s + p.P) / bUp.Points.Count;
        var avgSide = bSide.Points.Aggregate(Vector3.Zero, (s, p) => s + p.P) / bSide.Points.Count;
        var avgFwd = bFwd.Points.Aggregate(Vector3.Zero, (s, p) => s + p.P) / bFwd.Points.Count;
        Check(avgUp.Y > 0.1f && MathF.Abs(avgUp.X) < 1e-4f, $"BulgeDir.UpY shifts +Y ({avgUp})");
        Check(avgSide.X > 0.1f && MathF.Abs(avgSide.Y) < 1e-4f, $"BulgeDir.SideX shifts +X ({avgSide})");
        Check(avgFwd.Z > 1.1f && MathF.Abs(avgFwd.X) < 1e-4f && MathF.Abs(avgFwd.Y) < 1e-4f, $"BulgeDir.ForwardZ shifts +Z ({avgFwd})");
    }

    // (i) Bridge 3.0: separate StartAngleDeg / EndAngleDeg (+45/+45, -45/-45, +45/-45 S-curve, coplanar, loose),
    // 3D ArchOffset (normal/sweep/lean), ProfileShape, ComputeStripFrame, and BridgeMode.CanvasBoot.
    static void TestBridge3CurveShapingAndCanvasBoot()
    {
        // Two coplanar facing plates on z=0, both facing +Z: gap from x=1 to x=2.
        var pos = new List<Vector3>
        {
            new(0, 0, 0), new(1, 0, 0), new(1, 1, 0), new(0, 1, 0),
            new(2, 0, 0), new(3, 0, 0), new(3, 1, 0), new(2, 1, 0),
        };
        var faces = new List<int[]> { new[] { 0, 1, 2, 3 }, new[] { 4, 5, 6, 7 } };
        var edges = new[] { (1, 2), (4, 7) };

        // +45° / +45° -> bows symmetrically OUTWARD (+Z) on coplanar facing plates!
        var archOut = BridgeLoft.BridgeEdges(pos, faces, edges,
            new BridgeOptions(Cuts: 5, Smoothness: 1f, Mode: BridgeMode.Surface, StartAngleDeg: 45f, EndAngleDeg: 45f));
        Check(archOut.Why == null && MeshPlans.Check(pos, faces, archOut, gaps: false) == null, $"Start+45/End+45 coplanar arch valid ({archOut.Why})");
        float avgZOut = archOut.Points.Average(p => p.P.Z);
        Check(avgZOut > 0.08f, $"Start+45/End+45 bows outward +Z (avgZ={avgZOut:F4})");

        // -45° / -45° -> dishes symmetrically INWARD (-Z)!
        var dishIn = BridgeLoft.BridgeEdges(pos, faces, edges,
            new BridgeOptions(Cuts: 5, Smoothness: 1f, Mode: BridgeMode.Surface, StartAngleDeg: -45f, EndAngleDeg: -45f));
        Check(dishIn.Why == null && MeshPlans.Check(pos, faces, dishIn, gaps: false) == null, $"Start-45/End-45 dish valid ({dishIn.Why})");
        float avgZIn = dishIn.Points.Average(p => p.P.Z);
        Check(avgZIn < -0.08f, $"Start-45/End-45 dishes inward -Z (avgZ={avgZIn:F4})");
        Check(MathF.Abs(avgZOut + avgZIn) < 1e-3f, $"Start/End angles are symmetric (+45/+45 vs -45/-45: {avgZOut:F4} vs {avgZIn:F4})");

        // +45° / -45° -> S-curve (first half +Z, second half -Z)!
        var sCurve = BridgeLoft.BridgeEdges(pos, faces, edges,
            new BridgeOptions(Cuts: 5, Smoothness: 1f, Mode: BridgeMode.Surface, StartAngleDeg: 45f, EndAngleDeg: -45f));
        Check(sCurve.Why == null && MeshPlans.Check(pos, faces, sCurve, gaps: false) == null, $"Start+45/End-45 S-curve valid ({sCurve.Why})");
        var firstHalfZ = sCurve.Points.Where(p => p.P.X < 1.45f).Average(p => p.P.Z);
        var secondHalfZ = sCurve.Points.Where(p => p.P.X > 1.55f).Average(p => p.P.Z);
        Check(firstHalfZ > 0.04f && secondHalfZ < -0.04f, $"Start+45/End-45 forms S-curve (first={firstHalfZ:F4}, second={secondHalfZ:F4})");

        // Loose edges fallback: two loose edges with no adjacent faces still bow cleanly with StartAngleDeg/EndAngleDeg!
        var loosePos = new List<Vector3>
        {
            new(0, 0, 0), new(0, 1, 0), new(1, 0, 0), new(1, 1, 0),
            new(10, 0, 0), new(11, 0, 0), new(11, 1, 0), new(10, 1, 0), // dummy source face
        };
        var looseFaces = new List<int[]> { new[] { 4, 5, 6, 7 } };
        var looseArch = BridgeLoft.BridgeEdges(loosePos, looseFaces, new[] { (0, 1), (2, 3) },
            new BridgeOptions(Cuts: 4, Smoothness: 1f, Mode: BridgeMode.Surface, StartAngleDeg: 45f, EndAngleDeg: 45f));
        Check(looseArch.Why == null && MeshPlans.Check(loosePos, looseFaces, looseArch, gaps: false) == null, $"loose-edge hinge arch valid ({looseArch.Why})");
        float maxLooseArch = looseArch.Points.Max(p => MathF.Abs(p.P.Z));
        Check(maxLooseArch > 0.08f, $"loose-edge chord fallback bows out of plane (max|Z|={maxLooseArch:F4})");

        // 3D ArchOffset (X=sweep, Y=normal arch, Z=lean) + ProfileShape (-1 crease vs +1 box shoulder)
        var arch3d = BridgeLoft.BridgeEdges(pos, faces, edges,
            new BridgeOptions(Cuts: 5, Smoothness: 0f, Mode: BridgeMode.Linear, ArchOffset: new Vector3(0.2f, 0.3f, 0.5f), ProfileShape: 0f));
        Check(arch3d.Why == null && MeshPlans.Check(pos, faces, arch3d, gaps: false) == null, $"3D ArchOffset valid ({arch3d.Why})");
        float peakZ = arch3d.Points.Max(p => p.P.Z);
        Check(peakZ > 0.25f, $"ArchOffset.Y arches outward along strip normal (peakZ={peakZ:F3})");
        var peakPt = arch3d.Points.OrderByDescending(p => p.P.Z).First().P;
        Check(peakPt.X > 1.52f, $"ArchOffset.Z=+0.5 leans peak toward end chain (peakX={peakPt.X:F3})");

        var crease = BridgeLoft.BridgeEdges(pos, faces, edges,
            new BridgeOptions(Cuts: 7, Smoothness: 0f, Mode: BridgeMode.Linear, ArchOffset: new Vector3(0f, 0.3f, 0f), ProfileShape: -0.9f));
        var boxShoulder = BridgeLoft.BridgeEdges(pos, faces, edges,
            new BridgeOptions(Cuts: 7, Smoothness: 0f, Mode: BridgeMode.Linear, ArchOffset: new Vector3(0f, 0.3f, 0f), ProfileShape: 0.9f));
        Check(crease.Why == null && boxShoulder.Why == null, "ProfileShape crease & box-shoulder valid");
        Check(boxShoulder.Points.Average(p => p.P.Z) > crease.Points.Average(p => p.P.Z) + 0.05f,
            "ProfileShape +0.9 (box shoulder) has fuller shoulders than -0.9 (pinched crease)");

        // ComputeStripFrame (open 2-chain + closed 2-loop)
        var openFrame = BridgeLoft.ComputeStripFrame(pos, faces, edges);
        Check(openFrame != null && !openFrame.IsClosed && openFrame.ChainCount == 2 && MathF.Abs(openFrame.Gap - 1f) < 1e-4f,
            "ComputeStripFrame returns accurate open 2-chain frame");
        Check(MathF.Abs(openFrame!.Normal.Z) > 0.99f && MathF.Abs(openFrame.Span.X) > 0.99f,
            $"ComputeStripFrame basis aligned (Normal={openFrame.Normal}, Span={openFrame.Span})");

        // BridgeMode.CanvasBoot on two circular mantlet/barrel rings (8-sided, pinned ends, 0% boundary drift, pleats + sag)
        var bootPos = new List<Vector3>();
        bootPos.AddRange(CircleRing(8, 0.35f, 0f));
        bootPos.AddRange(CircleRing(8, 0.22f, 0.6f));
        bootPos.AddRange(new[] { new Vector3(10, 0, 0), new Vector3(11, 0, 0), new Vector3(11, 1, 0), new Vector3(10, 1, 0) });
        var bootFaces = new List<int[]> { new[] { 16, 17, 18, 19 } };
        var bootEdges = RingEdges(0, 8).Concat(RingEdges(8, 8)).ToList();
        var bootFrame = BridgeLoft.ComputeStripFrame(bootPos, bootFaces, bootEdges);
        Check(bootFrame != null && bootFrame.IsClosed && bootFrame.ChainCount == 2, "ComputeStripFrame detects closed 2-loop boot");

        var boot = BridgeLoft.BridgeEdges(bootPos, bootFaces, bootEdges,
            new BridgeOptions(Cuts: 6, Mode: BridgeMode.CanvasBoot, BootSlack: 1.22f, BootPleats: 3));
        Check(boot.Why == null, $"BridgeMode.CanvasBoot succeeded ({boot.Why})");
        Check(boot.Points.Count == 6 * 8, $"CanvasBoot creates 6x8=48 intermediate points (got {boot.Points.Count})");
        Check(MeshPlans.Check(bootPos, bootFaces, boot, gaps: false) == null, $"CanvasBoot passes Check ({MeshPlans.Check(bootPos, bootFaces, boot, gaps: false)})");
        var (bp, _) = Applied(bootPos, bootFaces, boot);
        var bootAdded = boot.Add.Select(a => a.Corners).ToList();
        Check(ConsistentManifold(bootAdded, closed: false), "CanvasBoot is manifold");
        Check(NoZeroNormals(bp, bootAdded), "CanvasBoot has no zero normals");
        // Verify gravity sag + pleats displaced intermediate points off the straight cone!
        float avgBootY = boot.Points.Average(p => p.P.Y);
        Check(avgBootY < -0.002f, $"CanvasBoot sags under gravity (avgY={avgBootY:F4})");
    }
}
