using System.Numerics;
using SprocketQoL;

public static class RivetStudioTests
{
    static int checks;
    static void Check(bool cond, string msg) { checks++; if (!cond) throw new Exception("RivetStudioTests FAILED: " + msg); }

    public static void Run()
    {
        checks = 0;
        TestFacePerimeterStylesAndCorners();
        TestCreaseFilteringAndNarrowStripSpine();
        TestOverlapDeduplication();
        TestEdgeSeamDualSide();
        TestHoleRingAutoFitAndBoltRing();
        TestCompoundPlateEdgeSnapping();
        TestFrontOnlyBoxSelect();
        TestMirrorRivets2CenteredAndAsymmetric();
        Console.WriteLine($"RIVET_STUDIO_TESTS_OK: {checks} checks passed");
    }

    static RivetBuilderMath.FacePoly MakeQuad(int idx, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
    {
        var n = Vector3.Normalize(Vector3.Cross(b - a, c - a));
        return new RivetBuilderMath.FacePoly(idx, n, new[] { a, b, c, d });
    }

    static void TestFacePerimeterStylesAndCorners()
    {
        var plate = MakeQuad(0, new(0f, 0f, 0f), new(1f, 0f, 0f), new(1f, 0f, 1f), new(0f, 0f, 1f));
        var all = new[] { plate };

        // SingleRow: 4 self-contained 2-node lines, asymmetric corner trim prevents double-stacking
        var single = RivetBuilderMath.BuildFacePerimeterRivets(
            all, new[] { 0 }, 0.03f, 0.08f, 0f, 0.018f, 0,
            RivetBuilderMath.RivetRowStyle.SingleRow, 15f, 0.03f, mirrorX: false);
        Check(single.Lines.Count == 4, $"SingleRow should emit 4 lines, got {single.Lines.Count}");
        Check(single.Points.Count == 0, "SingleRow emits lines only");
        Check(single.EstimatedRivets > 20, "SingleRow should estimate rivets around perimeter");

        // DoubleParallel: 8 lines (4 outer + 4 inner)
        var dbl = RivetBuilderMath.BuildFacePerimeterRivets(
            all, new[] { 0 }, 0.03f, 0.08f, 0f, 0.018f, 1,
            RivetBuilderMath.RivetRowStyle.DoubleParallel, 15f, 0.035f, mirrorX: false);
        Check(dbl.Lines.Count == 8, $"DoubleParallel should emit 8 lines, got {dbl.Lines.Count}");

        // DoubleStaggered: 4 outer lines + staggered standalone inner points
        var stag = RivetBuilderMath.BuildFacePerimeterRivets(
            all, new[] { 0 }, 0.03f, 0.08f, 0f, 0.018f, 2,
            RivetBuilderMath.RivetRowStyle.DoubleStaggered, 15f, 0.035f, mirrorX: false);
        Check(stag.Lines.Count == 4 && stag.Points.Count >= 16,
            $"DoubleStaggered should emit 4 lines + staggered points (got {stag.Lines.Count}L, {stag.Points.Count}P)");

        // CornersOnly: 4 corner points, 0 lines
        var corners = RivetBuilderMath.BuildFacePerimeterRivets(
            all, new[] { 0 }, 0.03f, 0.08f, 0f, 0.018f, 0,
            RivetBuilderMath.RivetRowStyle.CornersOnly, 15f, 0.03f, mirrorX: false);
        Check(corners.Lines.Count == 0 && corners.Points.Count == 4,
            $"CornersOnly should emit 4 points and 0 lines (got {corners.Lines.Count}L, {corners.Points.Count}P)");
    }

    static void TestCreaseFilteringAndNarrowStripSpine()
    {
        // Two coplanar faces (0 deg dihedral): internal shared edge must be skipped at creaseAngleDeg = 15
        var f0 = MakeQuad(0, new(0f, 0f, 0f), new(0.5f, 0f, 0f), new(0.5f, 0f, 1f), new(0f, 0f, 1f));
        var f1 = MakeQuad(1, new(0.5f, 0f, 0f), new(1.0f, 0f, 0f), new(1.0f, 0f, 1f), new(0.5f, 0f, 1f));
        var smooth = RivetBuilderMath.BuildFacePerimeterRivets(
            new[] { f0, f1 }, new[] { 0, 1 }, 0.03f, 0.08f, 0f, 0.018f, 0,
            RivetBuilderMath.RivetRowStyle.SingleRow, 15f, 0.03f, mirrorX: false);
        Check(smooth.Lines.Count == 6, $"Coplanar 2-quad perimeter should skip shared internal edge (6 outer lines, got {smooth.Lines.Count})");

        // Two faces meeting at 45 deg crease: internal shared edge MUST be included on both sides (8 lines)
        var f2 = MakeQuad(1, new(0.5f, 0f, 0f), new(1.0f, 0.5f, 0f), new(1.0f, 0.5f, 1f), new(0.5f, 0f, 1f));
        var creased = RivetBuilderMath.BuildFacePerimeterRivets(
            new[] { f0, f2 }, new[] { 0, 1 }, 0.03f, 0.08f, 0f, 0.018f, 0,
            RivetBuilderMath.RivetRowStyle.SingleRow, 15f, 0.03f, mirrorX: false);
        Check(creased.Lines.Count == 8, $"45° creased 2-quad selection should include internal seam (8 lines, got {creased.Lines.Count})");

        // Narrow 30 mm trim strip with 25 mm inset -> collapses to 1 centered spine line (not 4 inverted lines!)
        var strip = MakeQuad(0, new(0f, 0f, 0f), new(1.0f, 0f, 0f), new(1.0f, 0f, 0.03f), new(0f, 0f, 0.03f));
        var spine = RivetBuilderMath.BuildFacePerimeterRivets(
            new[] { strip }, new[] { 0 }, 0.025f, 0.08f, 0f, 0.018f, 0,
            RivetBuilderMath.RivetRowStyle.SingleRow, 15f, 0.03f, mirrorX: false);
        Check(spine.Lines.Count == 1, $"Narrow 30mm strip with 25mm inset should collapse to 1 centered spine line, got {spine.Lines.Count}");
        Check(MathF.Abs(spine.Lines[0].Start.Z - 0.015f) < 0.002f && MathF.Abs(spine.Lines[0].End.Z - 0.015f) < 0.002f,
            "Collapsed spine line must sit centered at Z = 15 mm");
    }

    static void TestOverlapDeduplication()
    {
        var plate = MakeQuad(0, new(0f, 0f, 0f), new(1f, 0f, 0f), new(1f, 0f, 1f), new(0f, 0f, 1f));
        var first = RivetBuilderMath.BuildFacePerimeterRivets(
            new[] { plate }, new[] { 0 }, 0.03f, 0.08f, 0f, 0.018f, 0,
            RivetBuilderMath.RivetRowStyle.CornersOnly, 15f, 0.03f, mirrorX: false);
        var existing = new Dictionary<int, List<Vector3>> { [0] = first.Points.Select(p => p.Position).ToList() };
        var second = RivetBuilderMath.BuildFacePerimeterRivets(
            new[] { plate }, new[] { 0 }, 0.03f, 0.08f, 0f, 0.018f, 0,
            RivetBuilderMath.RivetRowStyle.CornersOnly, 15f, 0.03f, mirrorX: false, existing);
        Check(second.Points.Count == 0, $"Overlap deduplication should skip all 4 already-riveted corners, got {second.Points.Count}");
    }

    static void TestEdgeSeamDualSide()
    {
        var f0 = MakeQuad(0, new(0f, 0f, 0f), new(0.5f, 0f, 0f), new(0.5f, 0f, 1f), new(0f, 0f, 1f));
        var f1 = MakeQuad(1, new(0.5f, 0f, 0f), new(1.0f, 0f, 0f), new(1.0f, 0f, 1f), new(0.5f, 0f, 1f));
        var edge = new[] { (new Vector3(0.5f, 0f, 0f), new Vector3(0.5f, 0f, 1f)) };

        var both = RivetBuilderMath.BuildEdgeSeamRivets(
            new[] { f0, f1 }, edge, 0.03f, 0.08f, 0f, 0.018f, 0,
            RivetBuilderMath.EdgeOffsetSide.Both, RivetBuilderMath.RivetRowStyle.SingleRow, 0.03f, mirrorX: false);
        Check(both.Lines.Count == 2, $"Edge seam Both should emit 2 lines (one per side), got {both.Lines.Count}");
        Check(MathF.Abs(both.Lines[0].Start.X - 0.47f) < 0.002f && MathF.Abs(both.Lines[1].Start.X - 0.53f) < 0.002f,
            "Dual-side seam lines should sit symmetrically at X = 0.47 and X = 0.53");

        var sideA = RivetBuilderMath.BuildEdgeSeamRivets(
            new[] { f0, f1 }, edge, 0.03f, 0.08f, 0f, 0.018f, 0,
            RivetBuilderMath.EdgeOffsetSide.SideA, RivetBuilderMath.RivetRowStyle.SingleRow, 0.03f, mirrorX: false);
        Check(sideA.Lines.Count == 1 && sideA.Lines[0].FaceIndex == 0, "SideA should emit 1 line on Face 0");
    }

    static void TestHoleRingAutoFitAndBoltRing()
    {
        var deck = MakeQuad(0, new(-1f, 0f, -1f), new(1f, 0f, -1f), new(1f, 0f, 1f), new(-1f, 0f, 1f));
        var all = new[] { deck };

        // 12-gon circular hole of radius 0.20 m centered at (0.3, 0, 0.2)
        var cTrue = new Vector3(0.3f, 0f, 0.2f);
        const float rTrue = 0.20f;
        var holeEdges = new List<(Vector3 A, Vector3 B)>();
        for (int i = 0; i < 12; i++)
        {
            float a0 = MathF.Tau * i / 12f;
            float a1 = MathF.Tau * ((i + 1) % 12) / 12f;
            holeEdges.Add((cTrue + new Vector3(MathF.Cos(a0) * rTrue, 0f, MathF.Sin(a0) * rTrue),
                           cTrue + new Vector3(MathF.Cos(a1) * rTrue, 0f, MathF.Sin(a1) * rTrue)));
        }

        bool fitted = RivetBuilderMath.TryFitHoleRing(holeEdges, all, out var cFit, out var nFit, out float rFit);
        Check(fitted, "TryFitHoleRing should fit a 12-gon hole loop");
        Check(Vector3.Distance(cFit, cTrue) < 0.002f, $"Fitted center should match {cTrue}, got {cFit}");
        Check(MathF.Abs(rFit - rTrue) < 0.002f, $"Fitted radius should match {rTrue}, got {rFit}");
        Check(MathF.Abs(MathF.Abs(nFit.Y) - 1f) < 0.01f, "Fitted normal should be vertical on flat deck");

        var ring = RivetBuilderMath.BuildBoltRing(all, cFit, nFit, rFit + 0.03f, 12, 0f, 0, 0.018f, connectedLoop: false, mirrorX: true);
        Check(ring.Points.Count == 24, $"12-bolt ring at X=0.3 with MirrorX should produce 24 bolts (12 + 12 mirrored), got {ring.Points.Count}");
    }

    static void TestCompoundPlateEdgeSnapping()
    {
        // Compound-angled turret cheek (rotated 37° yaw + 55° slope)
        var rot = Matrix4x4.CreateRotationX(55f * MathF.PI / 180f) * Matrix4x4.CreateRotationY(37f * MathF.PI / 180f);
        var p0 = Vector3.Transform(new Vector3(0f, 0f, 0f), rot);
        var p1 = Vector3.Transform(new Vector3(1f, 0f, 0f), rot);
        var p2 = Vector3.Transform(new Vector3(1f, 0f, 1f), rot);
        var p3 = Vector3.Transform(new Vector3(0f, 0f, 1f), rot);
        var corners = new[] { p0, p1, p2, p3 };
        var n = Vector3.Normalize(Vector3.Cross(p1 - p0, p2 - p0));

        var (_, u, _) = RivetAssistMath.BuildFaceBasis(n, corners, p0 + (p1 - p0) * 0.2f);
        var edgeDir = Vector3.Normalize(p1 - p0);
        Check(MathF.Abs(Vector3.Dot(u, edgeDir)) > 0.999f, "BuildFaceBasis with faceCorners must align U to the nearest compound-angled plate edge");
    }

    static void TestFrontOnlyBoxSelect()
    {
        var rivets = new[]
        {
            new RivetAssistMath.ScreenRivet(0, new Vector3(100, 100, 2f), new Vector3(0f, 0f, 1f)),   // front-facing
            new RivetAssistMath.ScreenRivet(1, new Vector3(100, 100, 4f), new Vector3(0f, 0f, -1f)),  // back-facing
        };
        var normals = new[] { new Vector3(0f, 0f, 1f), new Vector3(0f, 0f, -1f) };
        var camPos = new Vector3(0f, 0f, 5f);

        var front = RivetAssistMath.CollectIndicesInBox(rivets, 50, 50, 150, 150, 0f, frontOnly: true, normals, camPos);
        Check(front.Count == 1 && front[0] == 0, "Front-Only box select must exclude back-facing rivets");

        var through = RivetAssistMath.CollectIndicesInBox(rivets, 50, 50, 150, 150, 0f, frontOnly: false, normals, camPos);
        Check(through.Count == 2, "Through-All box select must include both front and back rivets");
    }

    static void TestMirrorRivets2CenteredAndAsymmetric()
    {
        // Centered X=0 glacis plate (single face spanning X = -1..+1)
        var glacis = MakeQuad(0, new(-1f, 0f, 0f), new(1f, 0f, 0f), new(1f, 0.5f, 1f), new(-1f, 0.5f, 1f));
        // Asymmetrically cut right cheek (centroid shifted) vs intact left cheek on mirrored plane
        var rightCheek = MakeQuad(1, new(0.5f, 0f, 0f), new(1.0f, 0f, 0.5f), new(1.0f, 1f, 0.5f), new(0.5f, 1f, 0f));
        var leftCheek = MakeQuad(2, new(-0.5f, 0f, 0f), new(-0.5f, 1f, 0f), new(-1.2f, 1f, 0.7f), new(-1.2f, 0f, 0.7f));
        var allFaces = new[] { glacis, rightCheek, leftCheek };
        var centroids = allFaces.Select(f => RivetBuilderMath.Centroid(f.Corners)).ToList();

        // 1. Centered X=0 plate mirrors onto itself (face 0)
        int mfGlacis = RivetMirrorMath.FindMirrorFaceWithFallback(0, new Vector3(-0.4f, 0.25f, 0.5f), centroids, allFaces);
        Check(mfGlacis == 0, $"Centered X=0 glacis must mirror onto face 0, got {mfGlacis}");

        // 2. Asymmetrically cut cheek whose centroids don't match within 10mm STILL resolves via point-in-face fallback!
        var ptOnRight = new Vector3(0.75f, 0.5f, 0.25f);
        var mpOnLeft = RivetMirrorMath.MirrorX(ptOnRight);
        int mfCheek = RivetMirrorMath.FindMirrorFaceWithFallback(1, mpOnLeft, centroids, allFaces);
        Check(mfCheek == 2, $"Asymmetrically cut cheek must mirror onto face 2 via point-in-face fallback, got {mfCheek}");

        // 3. MaxMirrorEditsPerOp raised to 4096
        Check(RivetMirrorMath.MaxMirrorEditsPerOp == 4096, $"MaxMirrorEditsPerOp should be 4096, got {RivetMirrorMath.MaxMirrorEditsPerOp}");
    }
}
