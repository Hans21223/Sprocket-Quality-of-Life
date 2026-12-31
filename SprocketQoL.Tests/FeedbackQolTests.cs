using System.Numerics;
using SprocketQoL;

static class FeedbackQolTests
{
    public static void Run()
    {
        int checks = 0;
        void Check(bool ok, string msg) { checks++; if (!ok) throw new Exception("FeedbackQolTests: " + msg); }

        // #2: 1 mm structure size formatting
        Check(FeedbackQolMath.FormatStructureSizeMm(2.4504f, 1.1206f, 4.82f) == "2450 × 1121 × 4820 mm", "1 mm rounding W×H×L");
        Check(FeedbackQolMath.FormatStructureSizeMm(0f, 0f, 0f) == "0 × 0 × 0 mm", "zero size formats cleanly");
        Check(FeedbackQolMath.FormatStructureSizeMm(float.NaN, 1f, 1f) == "", "NaN width rejected");
        Check(FeedbackQolMath.FormatStructureSizeMm(-1f, 1f, 1f) == "", "negative width rejected");

        // #3: Live ground clearance
        Check(FeedbackQolMath.TryGroundClearanceMm(0.42f, 0.0f, out float gc) && MathF.Abs(gc - 420f) < 1e-3f, "positive clearance 420 mm");
        Check(FeedbackQolMath.FormatGroundClearance(gc) == "420 mm (42.0 cm)", "formats positive clearance");
        Check(FeedbackQolMath.TryGroundClearanceMm(-0.035f, 0.0f, out float neg) && MathF.Abs(neg - -35f) < 1e-3f, "negative clearance");
        Check(FeedbackQolMath.FormatGroundClearance(neg) == "0 mm (hull 35 mm below tracks)", "formats hull below tracks");
        Check(!FeedbackQolMath.TryGroundClearanceMm(float.PositiveInfinity, 0f, out _), "Infinity rejected");
        Check(!FeedbackQolMath.TryGroundClearanceMm(0.4f, float.NaN, out _), "NaN trackMinY rejected");

        // Ground pressure (30 t on 4 m² ≈ 73.5 kPa, 0.75 kg/cm², 10.7 psi)
        Check(FeedbackQolMath.TryGroundPressure(30000f, 4f, out float kPa, out float kgCm2, out float psi), "valid ground pressure");
        Check(MathF.Abs(kPa - 73.5499f) < 0.05f, $"kPa ≈ 73.55, got {kPa}");
        Check(MathF.Abs(kgCm2 - 0.75f) < 1e-4f, $"kg/cm² = 0.75, got {kgCm2}");
        Check(MathF.Abs(psi - 10.6675f) < 0.05f, $"psi ≈ 10.67, got {psi}");
        Check(FeedbackQolMath.FormatGroundPressure(30000f, 4f) == "73.5 kPa (0.75 kg/cm², 10.7 psi)", "formats ground pressure cleanly");
        Check(!FeedbackQolMath.TryGroundPressure(0f, 4f, out _, out _, out _), "zero mass rejected");
        Check(!FeedbackQolMath.TryGroundPressure(30000f, 0f, out _, out _, out _), "zero area rejected");
        Check(!FeedbackQolMath.TryGroundPressure(-1000f, 4f, out _, out _, out _), "negative mass rejected");
        Check(!FeedbackQolMath.TryGroundPressure(float.NaN, 4f, out _, out _, out _), "NaN mass rejected");
        Check(FeedbackQolMath.FormatGroundPressure(30000f, float.PositiveInfinity) == "", "Infinity area returns empty string");

        // #5: Hover edge length & face slope angle
        Check(FeedbackQolMath.HoverEdgeLengthMm(Vector3.Zero, new Vector3(1.25f, 0, 0)) is { } len1 && MathF.Abs(len1 - 1250f) < 1e-3f, "axis edge length 1250 mm");
        Check(FeedbackQolMath.HoverEdgeLengthMm(Vector3.Zero, new Vector3(0.3f, 0.4f, 0)) is { } len2 && MathF.Abs(len2 - 500f) < 1e-3f, "3-4-5 diagonal 500 mm");
        Check(FeedbackQolMath.HoverEdgeLengthMm(new Vector3(float.NaN, 0, 0), Vector3.Zero) == null, "NaN edge rejected");
        Check(FeedbackQolMath.HoverFaceSlopeDegrees(Vector3.UnitY) is { } flat && MathF.Abs(flat - 0f) < 1e-3f, "horizontal roof = 0°");
        Check(FeedbackQolMath.HoverFaceSlopeDegrees(-Vector3.UnitY) is { } floor && MathF.Abs(floor - 0f) < 1e-3f, "horizontal floor (inverted normal) = 0°");
        Check(FeedbackQolMath.HoverFaceSlopeDegrees(Vector3.UnitZ) is { } wall && MathF.Abs(wall - 90f) < 1e-3f, "vertical wall = 90°");
        Check(FeedbackQolMath.HoverFaceSlopeDegrees(new Vector3(0, 1, 1)) is { } s45 && MathF.Abs(s45 - 45f) < 1e-3f, "45° glacis");
        Check(FeedbackQolMath.HoverFaceSlopeDegrees(new Vector3(0, 0.5f, MathF.Sqrt(3) / 2f)) is { } s60 && MathF.Abs(s60 - 60f) < 1e-2f, "60° glacis");
        Check(FeedbackQolMath.HoverFaceSlopeDegrees(Vector3.Zero) == null, "degenerate zero normal rejected");

        // #6: Final drive clamping & stepping
        Check(MathF.Abs(FeedbackQolMath.ClampFinalDrive(2.33f) - 2.35f) < 1e-5f, "snaps to 0.05 step");
        Check(MathF.Abs(FeedbackQolMath.ClampFinalDrive(0.01f) - 0.1f) < 1e-5f, "clamps low to 0.1");
        Check(MathF.Abs(FeedbackQolMath.ClampFinalDrive(99f) - 20f) < 1e-5f, "clamps high to 20");
        Check(MathF.Abs(FeedbackQolMath.ClampFinalDrive(float.NaN) - 1f) < 1e-5f, "NaN falls back to 1.0");

        // #7: RivetMirrorMath (add line, skip centreline, no duplicate mirror, delete, move, face matching)
        var faces = new[]
        {
            new Vector3(1.0f, 0.5f, 0f),  // face 0 (right side)
            new Vector3(-1.0f, 0.5f, 0f), // face 1 (left mirror of face 0)
            new Vector3(0.0f, 1.0f, 0f),  // face 2 (roof centre)
        };
        Check(RivetMirrorMath.FindMirrorFace(0, new Vector3(-1f, 0.5f, 0f), faces) == 1, "matches right face 0 to left face 1");
        Check(RivetMirrorMath.FindMirrorFace(2, new Vector3(0f, 1f, 0f), faces) == 2, "centre face maps to itself");

        // Add a 2-node rivet line on the right side + 1 centreline node
        var initial = Array.Empty<RivetMirrorMath.Node>();
        var finalAdd = new[]
        {
            new RivetMirrorMath.Node(0, new Vector3(0.8f, 0.5f, 0.0f), 0, 2, 1, -1),
            new RivetMirrorMath.Node(1, new Vector3(0.8f, 0.5f, 0.5f), 0, 2, -1, 0),
            new RivetMirrorMath.Node(2, new Vector3(0.0f, 1.0f, 0.2f), 2, 1, -1, -1), // centreline
        };
        var addPlan = RivetMirrorMath.Compute(initial, finalAdd, faces);
        Check(addPlan.Adds.Count == 2, $"mirrors 2 off-centre nodes (skips centreline), got {addPlan.Adds.Count}");
        Check(addPlan.Adds[0].MirroredPos == new Vector3(-0.8f, 0.5f, 0.0f) && addPlan.Adds[0].MirroredFaceIndex == 1 && addPlan.Adds[0].Profile == 2, "first mirrored node pos/face/profile");
        Check(addPlan.Connects.Count == 1 && addPlan.Connects[0].AIsNew && addPlan.Connects[0].BIsNew, "mirrors connection between new line endpoints");

        // No duplicate when mirror already exists
        var alreadyMirrored = new[]
        {
            new RivetMirrorMath.Node(0, new Vector3(0.8f, 0.5f, 0.0f), 0, 2, -1, -1),
            new RivetMirrorMath.Node(1, new Vector3(-0.8f, 0.5f, 0.0f), 1, 2, -1, -1),
        };
        var dupPlan = RivetMirrorMath.Compute(initial, alreadyMirrored, faces);
        Check(dupPlan.Adds.Count == 0, "does not duplicate already-mirrored nodes");

        // Delete right node -> deletes left partner
        var afterDelete = new[] { alreadyMirrored[1] };
        var delPlan = RivetMirrorMath.Compute(alreadyMirrored, afterDelete, faces);
        Check(delPlan.Deletes.Count == 1 && delPlan.Deletes[0] == 1, "deleting right rivet deletes left partner");

        // Move right node -> moves left partner ONLY (no spurious adds/deletes)
        var afterMove = new[]
        {
            new RivetMirrorMath.Node(0, new Vector3(0.9f, 0.6f, 0.1f), 0, 2, -1, -1),
            alreadyMirrored[1],
        };
        var movePlan = RivetMirrorMath.Compute(alreadyMirrored, afterMove, faces);
        Check(movePlan.Adds.Count == 0 && movePlan.Connects.Count == 0 && movePlan.Deletes.Count == 0 && movePlan.Moves.Count == 1
            && movePlan.Moves[0].PartnerIndex == 1
            && movePlan.Moves[0].MirroredPos == new Vector3(-0.9f, 0.6f, 0.1f)
            && movePlan.Moves[0].MirroredFaceIndex == 1, "moving right rivet emits ONLY a Move for left partner (zero adds/deletes)");

        // Idempotency (Redo): when partner is already at the mirrored position, Compute emits an empty plan
        var afterBothMoved = new[]
        {
            new RivetMirrorMath.Node(0, new Vector3(0.9f, 0.6f, 0.1f), 0, 2, -1, -1),
            new RivetMirrorMath.Node(1, new Vector3(-0.9f, 0.6f, 0.1f), 1, 2, -1, -1),
        };
        var redoPlan = RivetMirrorMath.Compute(alreadyMirrored, afterBothMoved, faces);
        Check(redoPlan.Adds.Count == 0 && redoPlan.Connects.Count == 0 && redoPlan.Deletes.Count == 0 && redoPlan.Moves.Count == 0,
            "Redo with partner already moved produces an empty plan");

        // Asymmetric / missing mirror face: FindMirrorFace returns -1 and Compute emits 0 adds/moves (no clamping feedback loop)
        var asymmetricFaces = new[] { new Vector3(1.0f, 0.5f, 0f) }; // no left-side face
        Check(RivetMirrorMath.FindMirrorFace(0, new Vector3(-1.0f, 0.5f, 0f), asymmetricFaces) == -1,
            "asymmetric face returns -1 instead of snapping to unrelated face");
        var asymPlan = RivetMirrorMath.Compute(initial, new[] { new RivetMirrorMath.Node(0, new Vector3(0.8f, 0.5f, 0f), 0, 1, -1, -1) }, asymmetricFaces);
        Check(asymPlan.Adds.Count == 0 && asymPlan.Moves.Count == 0, "asymmetric face skips mirroring cleanly");

        // Duplicate close points in final are deduplicated into a single mirror add
        var dupClose = new[]
        {
            new RivetMirrorMath.Node(0, new Vector3(0.8f, 0.5f, 0.0f), 0, 1, -1, -1),
            new RivetMirrorMath.Node(1, new Vector3(0.8005f, 0.5f, 0.0f), 0, 1, -1, -1),
        };
        var dedupPlan = RivetMirrorMath.Compute(initial, dupClose, faces);
        Check(dedupPlan.Adds.Count == 1, $"close duplicate points deduplicate to 1 mirror add, got {dedupPlan.Adds.Count}");

        // Generated (Auto) rivet nodes are completely ignored
        var genNodes = new[]
        {
            new RivetMirrorMath.Node(0, new Vector3(0.8f, 0.5f, 0.0f), 0, 1, -1, -1, IsGenerated: true),
            new RivetMirrorMath.Node(1, new Vector3(0.8f, 0.5f, 0.2f), 0, 1, -1, -1, IsGenerated: true),
        };
        var genPlan = RivetMirrorMath.Compute(initial, genNodes, faces);
        Check(genPlan.Adds.Count == 0 && genPlan.Connects.Count == 0 && genPlan.Deletes.Count == 0 && genPlan.Moves.Count == 0,
            "generated Auto rivets produce zero mirror edits");

        // Hard safety cap (> MaxMirrorEditsPerOp returns empty plan)
        var flood = Enumerable.Range(0, RivetMirrorMath.MaxMirrorEditsPerOp + 5)
            .Select(i => new RivetMirrorMath.Node(i, new Vector3(0.8f, 0.5f, i * 0.05f), 0, 1, -1, -1))
            .ToArray();
        var floodPlan = RivetMirrorMath.Compute(initial, flood, faces);
        Check(floodPlan.Adds.Count == 0 && floodPlan.Deletes.Count == 0 && floodPlan.Moves.Count == 0,
            "exceeding MaxMirrorEditsPerOp aborts safely with empty plan");

        // RivetAssistMath: ComputeRivetDots
        var dotsExact = RivetAssistMath.ComputeRivetDots(Vector3.Zero, new Vector3(0.22f, 0, 0), spacing: 0.05f, padding: 0.01f);
        Check(dotsExact.Count == 5, $"0.22 m with 0.01 padding & 0.05 spacing -> 5 dots, got {dotsExact.Count}");
        Check(MathF.Abs(dotsExact[0].X - 0.01f) < 1e-4f && MathF.Abs(dotsExact[^1].X - 0.21f) < 1e-4f, "first and last dots sit at padding");
        var dotsZero = RivetAssistMath.ComputeRivetDots(new Vector3(1, 2, 3), new Vector3(1, 2, 3), 0.05f, 0.01f);
        Check(dotsZero.Count == 1 && dotsZero[0] == new Vector3(1, 2, 3), "zero-length line returns single start dot");
        var dotsShort = RivetAssistMath.ComputeRivetDots(Vector3.Zero, new Vector3(0.01f, 0, 0), 0.05f, 0.01f);
        Check(dotsShort.Count == 1 && MathF.Abs(dotsShort[0].X - 0.005f) < 1e-4f, "usable <= 0 returns single midpoint dot");
        var dotsCapped = RivetAssistMath.ComputeRivetDots(Vector3.Zero, new Vector3(100f, 0, 0), 0.01f, 0f, maxDots: 32);
        Check(dotsCapped.Count == 32, $"maxDots cap enforced (32), got {dotsCapped.Count}");

        // RivetAssistMath: SnapLineEnd — angle snap (0°/45°/90°), preserves distance, leaves 22° unsnapped, stays on face plane
        var roofOrigin = new Vector3(0.2f, 1.0f, 0.2f);
        var roofNormal = Vector3.UnitY;
        float dist = 0.5f;
        float rad3 = 3f * MathF.PI / 180f;
        var raw3 = roofOrigin + new Vector3(MathF.Cos(rad3) * dist, 0.04f, -MathF.Sin(rad3) * dist); // +40 mm off-plane noise
        var (snap0, tag0) = RivetAssistMath.SnapLineEnd(roofOrigin, raw3, roofNormal, null, null);
        Check(tag0 == "0°", $"3° snaps to 0°, got '{tag0}'");
        Check(MathF.Abs(Vector3.Dot(snap0 - roofOrigin, roofNormal)) < 1e-4f, "0° snap stays on face plane");
        Check(MathF.Abs(Vector3.Distance(snap0, roofOrigin) - dist) < 1e-3f, "0° snap preserves distance from origin");
        Check(MathF.Abs(snap0.Z - roofOrigin.Z) < 1e-4f, "0° snap aligns Z to origin");

        float rad42 = 42f * MathF.PI / 180f;
        var raw42 = roofOrigin + new Vector3(MathF.Cos(rad42) * dist, 0f, -MathF.Sin(rad42) * dist);
        var (snap45, tag45) = RivetAssistMath.SnapLineEnd(roofOrigin, raw42, roofNormal, null, null);
        Check(tag45 == "45°", $"42° snaps to 45°, got '{tag45}'");
        Check(MathF.Abs(Vector3.Distance(snap45, roofOrigin) - dist) < 1e-3f, "45° snap preserves distance");

        float rad88 = 88f * MathF.PI / 180f;
        var raw88 = roofOrigin + new Vector3(MathF.Cos(rad88) * dist, 0f, -MathF.Sin(rad88) * dist);
        var (snap90, tag90) = RivetAssistMath.SnapLineEnd(roofOrigin, raw88, roofNormal, null, null);
        Check(tag90 == "90°", $"88° snaps to 90°, got '{tag90}'");
        Check(MathF.Abs(snap90.X - roofOrigin.X) < 1e-4f, "90° snap aligns X to origin");

        float rad22 = 22f * MathF.PI / 180f;
        var raw22 = roofOrigin + new Vector3(MathF.Cos(rad22) * dist, 0f, -MathF.Sin(rad22) * dist);
        var (snap22, tag22) = RivetAssistMath.SnapLineEnd(roofOrigin, raw22, roofNormal, null, null);
        Check(tag22 == "", $"22° stays unsnapped, got '{tag22}'");
        Check(Vector3.Distance(snap22, raw22) < 1e-4f, "unsnapped 22° keeps rawEnd position");

        // RivetAssistMath: Parallel plate-edge inset snap on a slanted border (~30° edge)
        var slantedEdgeDir = Vector3.Normalize(new Vector3(MathF.Cos(30f * MathF.PI / 180f), 0f, MathF.Sin(30f * MathF.PI / 180f)));
        var slantedPerp = Vector3.Normalize(Vector3.Cross(roofNormal, slantedEdgeDir));
        var slantedFace = new[]
        {
            new Vector3(0f, 1f, 0f),
            slantedEdgeDir * 1.0f + new Vector3(0f, 1f, 0f),
            slantedEdgeDir * 1.0f + slantedPerp * 1.0f + new Vector3(0f, 1f, 0f),
            slantedPerp * 1.0f + new Vector3(0f, 1f, 0f),
        };
        var edgeOrigin = slantedFace[0] + slantedEdgeDir * 0.1f + slantedPerp * 0.05f;
        // Raw end is 5 mm off the 50 mm inset from the slanted border (within 12 mm alignDist)
        var edgeRawEnd = slantedFace[0] + slantedEdgeDir * 0.7f + slantedPerp * 0.055f;
        var (snapEdge, tagEdge) = RivetAssistMath.SnapLineEnd(edgeOrigin, edgeRawEnd, roofNormal, slantedFace, null);
        Check(tagEdge == "Edge", $"slanted border inset snaps with 'Edge', got '{tagEdge}'");
        float originInset = Vector3.Dot(edgeOrigin - slantedFace[0], slantedPerp);
        float snappedInset = Vector3.Dot(snapEdge - slantedFace[0], slantedPerp);
        Check(MathF.Abs(snappedInset - originInset) < 1e-4f, "Edge snap keeps both ends equidistant from slanted border");
        Check(MathF.Abs(Vector3.Dot(snapEdge - edgeOrigin, roofNormal)) < 1e-4f, "Edge snap stays on face plane");

        // RivetAssistMath: Priority — Existing rivet endpoint ("Rivet") beats Edge/Align/Angle; Align beats Angle
        var existingRivets = new[]
        {
            new Vector3(0.55f, 1.0f, 0.205f), // within 15 mm of target
            new Vector3(0.20f, 1.0f, 0.70f),  // shares U/V alignment with (0.65, 1.0, 0.705)
        };
        var (snapRivet, tagRivet) = RivetAssistMath.SnapLineEnd(roofOrigin, new Vector3(0.555f, 1.0f, 0.21f), roofNormal, slantedFace, existingRivets);
        Check(tagRivet == "Rivet" && Vector3.Distance(snapRivet, existingRivets[0]) < 1e-4f, $"existing rivet endpoint takes top priority, got '{tagRivet}'");

        var (snapAlign, tagAlign) = RivetAssistMath.SnapLineEnd(roofOrigin, new Vector3(0.65f, 1.0f, 0.705f), roofNormal, null, existingRivets);
        Check(tagAlign == "Align" && MathF.Abs(snapAlign.Z - 0.70f) < 1e-4f, $"existing rivet alignment snaps Z to 0.70, got '{tagAlign}'");

        // RivetAssistMath: SnapPoint (moving a single rivet aligns to existing rivet U/V on face plane)
        var (ptSnap, ptTag) = RivetAssistMath.SnapPoint(new Vector3(0.554f, 1.0f, 0.45f), roofNormal, existingRivets);
        Check(ptTag == "Align" && MathF.Abs(ptSnap.X - 0.55f) < 1e-4f, $"SnapPoint aligns X to existing rivet, got '{ptTag}'");
        Check(MathF.Abs(Vector3.Dot(ptSnap - new Vector3(0.554f, 1.0f, 0.45f), roofNormal)) < 1e-4f, "SnapPoint stays on face plane");
        var (ptNone, ptNoneTag) = RivetAssistMath.SnapPoint(new Vector3(0.95f, 1.0f, 0.95f), roofNormal, existingRivets);
        Check(ptNoneTag == "" && Vector3.Distance(ptNone, new Vector3(0.95f, 1.0f, 0.95f)) < 1e-4f, "distant SnapPoint stays unsnapped");

        // RivetAssistMath: SnapStartPoint (hover preview & initial click)
        var (startRivet, startRivetTag) = RivetAssistMath.SnapStartPoint(new Vector3(0.556f, 1.0f, 0.209f), roofNormal, existingRivets);
        Check(startRivetTag == "Rivet" && Vector3.Distance(startRivet, existingRivets[0]) < 1e-4f, $"SnapStartPoint snaps to existing rivet, got '{startRivetTag}'");
        var (startAlign, startAlignTag) = RivetAssistMath.SnapStartPoint(new Vector3(0.80f, 1.0f, 0.706f), roofNormal, existingRivets);
        Check(startAlignTag == "Align" && MathF.Abs(startAlign.Z - 0.70f) < 1e-4f, $"SnapStartPoint aligns to U/V within 12 mm, got '{startAlignTag}'");
        Check(MathF.Abs(Vector3.Dot(startAlign - new Vector3(0.80f, 1.0f, 0.706f), roofNormal)) < 1e-4f, "SnapStartPoint stays on face plane");
        var (startFar, startFarTag) = RivetAssistMath.SnapStartPoint(new Vector3(0.95f, 1.0f, 0.95f), roofNormal, existingRivets);
        Check(startFarTag == "" && Vector3.Distance(startFar, new Vector3(0.95f, 1.0f, 0.95f)) < 1e-4f, "distant SnapStartPoint stays unsnapped");

        // RivetAssistMath: CollectIndicesInBox (normalized drag direction, includes Auto/generated rivets, excludes outside/behind-camera/deleted)
        var screenRivets = new[]
        {
            new RivetAssistMath.ScreenRivet(0, new Vector3(150f, 250f, 5f),  new Vector3(0.8f, 0.5f, 0.0f)), // inside
            new RivetAssistMath.ScreenRivet(1, new Vector3(180f, 280f, 5f),  new Vector3(0.8f, 0.5f, 0.2f)), // inside
            new RivetAssistMath.ScreenRivet(2, new Vector3(400f, 250f, 5f),  new Vector3(-0.8f, 0.5f, 0.0f)), // outside box (mirror partner of 0)
            new RivetAssistMath.ScreenRivet(3, new Vector3(420f, 280f, 5f),  new Vector3(-0.8f, 0.5f, 0.2f)), // outside box (mirror partner of 1)
            new RivetAssistMath.ScreenRivet(4, new Vector3(160f, 260f, -1f), new Vector3(0.5f, 0.5f, 0.0f)), // behind camera
            new RivetAssistMath.ScreenRivet(5, new Vector3(160f, 260f, 5f),  new Vector3(0.5f, 0.5f, 0.1f), IsDeleted: true), // deleted
            new RivetAssistMath.ScreenRivet(6, new Vector3(160f, 260f, 5f),  new Vector3(0.5f, 0.5f, 0.2f), IsGenerated: true), // auto (included in box delete!)
            new RivetAssistMath.ScreenRivet(7, new Vector3(170f, 270f, 5f),  new Vector3(0.0f, 1.0f, 0.1f)), // inside centreline
        };
        // Dragged right-to-left & top-to-bottom: (200, 300) -> (100, 200)
        var inBox = RivetAssistMath.CollectIndicesInBox(screenRivets, 200f, 300f, 100f, 200f, nearClip: 0.01f);
        Check(inBox.Count == 4 && inBox.Contains(0) && inBox.Contains(1) && inBox.Contains(6) && inBox.Contains(7),
            $"CollectIndicesInBox matches [0,1,6,7] including Auto rivets regardless of drag direction, got [{string.Join(",", inBox)}]");

        // RivetAssistMath: ExpandWithMirrorPartners (adds partners 2 & 3, skips centreline 7, returns descending without duplicates)
        var (allDesc, mirrorOnly) = RivetAssistMath.ExpandWithMirrorPartners(inBox, screenRivets, includeMirror: true);
        Check(allDesc.SequenceEqual(new[] { 7, 6, 3, 2, 1, 0 }), $"ExpandWithMirrorPartners sorted descending [7,6,3,2,1,0], got [{string.Join(",", allDesc)}]");
        Check(mirrorOnly.Count == 2 && mirrorOnly.Contains(2) && mirrorOnly.Contains(3), "mirrorOnly contains only added mirror partners [2,3]");

        var (noMirrorDesc, noMirrorOnly) = RivetAssistMath.ExpandWithMirrorPartners(inBox, screenRivets, includeMirror: false);
        Check(noMirrorDesc.SequenceEqual(new[] { 7, 6, 1, 0 }) && noMirrorOnly.Count == 0, "includeMirror=false keeps only boxed indices sorted descending");

        // DrawingStudioMath: presets, deterministic grain, color grading, downsampling, RGBA conversion
        var clean = DrawingStudioSettings.FromPreset(DrawingStylePreset.Clean);
        var book = DrawingStudioSettings.FromPreset(DrawingStylePreset.BookPrint);
        var vintage = DrawingStudioSettings.FromPreset(DrawingStylePreset.VintageManual);
        var blue = DrawingStudioSettings.FromPreset(DrawingStylePreset.TechnicalBlue);
        Check(clean.LineMode == DrawingLineMode.CleanOutlines && clean.PaperTone == DrawingPaperTone.White && clean.PaperGrain == 0f, "Clean preset defaults");
        Check(book.LineMode == DrawingLineMode.FullWireframe && book.PaperTone == DrawingPaperTone.Cream && book.PaperGrain > 0f && book.Brightness > 0f, "BookPrint preset lifts brightness and adds grain/wireframe");
        Check(vintage.PaperTone == DrawingPaperTone.AgedPaper && vintage.Warmth > book.Warmth && vintage.PaperGrain > book.PaperGrain, "VintageManual preset is warmer and grainier");
        Check(blue.BlueprintGrid && blue.GridStrength > 0f, "TechnicalBlue preset enables blueprint grid");
        Check(DrawingStudioMath.GrainAt(17, 42) == DrawingStudioMath.GrainAt(17, 42) && MathF.Abs(DrawingStudioMath.GrainAt(17, 42)) <= 1f, "GrainAt is deterministic and bounded");
        Check(DrawingStudioMath.InkGrey(100f) == 0 && DrawingStudioMath.InkGrey(0f) == 160, "InkGrey maps 100->0 black and 0->160 light grey");
        var (cr, cg, cb) = DrawingStudioMath.GradePixel(120, 140, 80, 5, 5, clean);
        Check(cr == 120 && cg == 140 && cb == 80, "Clean preset GradePixel is identity");
        var (br, bg, bb) = DrawingStudioMath.GradePixel(120, 140, 80, 5, 5, book);
        Check(br > 120 && bg > 140 && bb > 80, "BookPrint preset brightens/fades dark paint");
        Check(DrawingStudioMath.PreviewStep(2400, 820) == 3 && DrawingStudioMath.PreviewStep(700, 820) == 1, "PreviewStep computes clean downsample stride");
        var downMask = DrawingStudioMath.DownsampleMask(new[] { false, true, false, false }, 2, 2, 2, out int dmW, out int dmH);
        Check(dmW == 1 && dmH == 1 && downMask[0], "DownsampleMask OR-pools thin lines");
        var rgba = DrawingStudioMath.RgbToRgba(new byte[] { 10, 20, 30, 40, 50, 60 });
        Check(rgba.Length == 8 && rgba[0] == 10 && rgba[3] == 255 && rgba[6] == 60 && rgba[7] == 255, "RgbToRgba sets opaque alpha");

        // ToolPopupMath: LegacyToolMode master override
        Check(ToolPopupMath.UseInteractiveDrag(legacyMode: false, interactiveDragEnabled: true), "drag active when legacy off and drag on");
        Check(!ToolPopupMath.UseInteractiveDrag(legacyMode: true, interactiveDragEnabled: true), "LegacyToolMode disables interactive drag");
        Check(!ToolPopupMath.UseInteractiveDrag(legacyMode: false, interactiveDragEnabled: false), "drag toggle disables drag");
        Check(ToolPopupMath.UseAdjustPopup(legacyMode: false, adjustPopupsEnabled: true), "popup active when legacy off and popup on");
        Check(!ToolPopupMath.UseAdjustPopup(legacyMode: true, adjustPopupsEnabled: true), "LegacyToolMode disables adjust popups");

        // ToolPopupMath: DragDelta (normal, Shift 0.2x fine, clamping)
        Check(MathF.Abs(ToolPopupMath.DragDelta(30f, 100f, 0.5f, fine: false, 1f, 500f) - 80f) < 1e-4f, "100 px * 0.5 mm/px = +50 mm -> 80 mm");
        Check(MathF.Abs(ToolPopupMath.DragDelta(30f, 100f, 0.5f, fine: true, 1f, 500f) - 40f) < 1e-4f, "Shift fine mode scales by 0.2x -> +10 mm -> 40 mm");
        Check(MathF.Abs(ToolPopupMath.DragDelta(30f, 5000f, 0.5f, fine: false, 1f, 500f) - 500f) < 1e-4f, "DragDelta clamps at max 500");
        Check(MathF.Abs(ToolPopupMath.DragDelta(30f, -5000f, 0.5f, fine: false, 1f, 500f) - 1f) < 1e-4f, "DragDelta clamps at min 1");

        // ToolPopupMath: StepInt & StepFloat
        Check(ToolPopupMath.StepInt(4, 1, 2, 16) == 5 && ToolPopupMath.StepInt(16, 1, 2, 16) == 16 && ToolPopupMath.StepInt(2, -1, 2, 16) == 2, "StepInt clamps 2..16");
        Check(MathF.Abs(ToolPopupMath.StepFloat(30f, 1f, 10f, shift: false, 1, 1f, 500f) - 31f) < 1e-4f, "StepFloat normal step +1");
        Check(MathF.Abs(ToolPopupMath.StepFloat(30f, 1f, 10f, shift: true, -1, 1f, 500f) - 20f) < 1e-4f, "StepFloat shift step -10");

        // ToolPopupMath: ParseTyped
        Check(ToolPopupMath.ParseTyped("42.5", 1f, 500f, out float tv1) && MathF.Abs(tv1 - 42.5f) < 1e-4f, "ParseTyped parses 42.5");
        Check(ToolPopupMath.ParseTyped("-25", -500f, 500f, out float tv2) && MathF.Abs(tv2 - -25f) < 1e-4f, "ParseTyped parses negative -25");
        Check(ToolPopupMath.ParseTyped("999", 1f, 500f, out float tv3) && MathF.Abs(tv3 - 500f) < 1e-4f, "ParseTyped clamps out-of-range high");
        Check(!ToolPopupMath.ParseTyped("", 1f, 500f, out _) && !ToolPopupMath.ParseTyped("-", -500f, 500f, out _)
            && !ToolPopupMath.ParseTyped(".", 1f, 500f, out _) && !ToolPopupMath.ParseTyped("-.", -500f, 500f, out _), "ParseTyped rejects incomplete buffers");

        // ToolPopupMath: DragState transitions
        var ds = new ToolPopupMath.DragState();
        ds.Start(30f, 4);
        Check(ds.Phase == ToolPopupMath.DragPhase.Dragging && ds.Primary == 30f && ds.Secondary == 4, "DragState starts in Dragging");
        ds.UpdatePreview(false, "faces fold");
        Check(!ds.TryConfirm() && ds.Phase == ToolPopupMath.DragPhase.Dragging && ds.Error == "faces fold", "invalid preview blocks TryConfirm");
        ds.UpdatePreview(true);
        Check(ds.TryConfirm() && ds.Phase == ToolPopupMath.DragPhase.Confirmed, "valid preview allows TryConfirm");
        ds.Start(30f, 4);
        ds.Typed = "12";
        ds.Cancel();
        Check(ds.Phase == ToolPopupMath.DragPhase.Cancelled && ds.Typed == "", "Cancel transitions to Cancelled and clears Typed");

        // ToolPopupMath 2.0: DragAccumulator mid-drag Shift/Ctrl re-anchoring (zero jump!)
        var acc = new ToolPopupMath.DragAccumulator();
        acc.Start(100f, 30f);
        float v1 = acc.Update(200f, 0.5f, fine: false, snap: false, snapStep: 5f, 1f, 500f, 0.1f); // +50 -> 80
        Check(MathF.Abs(v1 - 80f) < 1e-4f, $"DragAccumulator normal drag = 80, got {v1}");
        // Toggle Shift ON at exact same cursor position 200 -> MUST stay 80 (no snap-back to 40!)
        float v2 = acc.Update(200f, 0.5f, fine: true, snap: false, snapStep: 5f, 1f, 500f, 0.1f);
        Check(MathF.Abs(v2 - 80f) < 1e-4f, $"DragAccumulator Shift-on mid-drag has zero jump, got {v2}");
        // Drag +50px with Shift ON -> +50 * 0.5 * 0.2 = +5 -> 85
        float v3 = acc.Update(250f, 0.5f, fine: true, snap: false, snapStep: 5f, 1f, 500f, 0.1f);
        Check(MathF.Abs(v3 - 85f) < 1e-4f, $"DragAccumulator Shift fine +50px = 85, got {v3}");
        // Toggle Shift OFF and Ctrl snap ON at cursor 250 -> stays 85, then +14px -> 85 + 7 = 92 -> snaps to 90
        float v4 = acc.Update(250f, 0.5f, fine: false, snap: true, snapStep: 5f, 1f, 500f, 0.1f);
        Check(MathF.Abs(v4 - 85f) < 1e-4f, $"DragAccumulator Shift-off/Ctrl-on zero jump, got {v4}");
        float v5 = acc.Update(264f, 0.5f, fine: false, snap: true, snapStep: 5f, 1f, 500f, 0.1f);
        Check(MathF.Abs(v5 - 90f) < 1e-4f, $"DragAccumulator Ctrl snaps 92 -> 90, got {v5}");

        // ToolPopupMath 2.0: ScreenAlignedDragDelta & ClampMmPerPixel
        Check(MathF.Abs(ToolPopupMath.ScreenAlignedDragDelta(0f, 20f, 0f, 1f) - 20f) < 1e-4f, "vertical screen normal projects dy");
        Check(MathF.Abs(ToolPopupMath.ScreenAlignedDragDelta(15f, 99f, 0.05f, 0.05f) - 15f) < 1e-4f, "short projected normal falls back to dx");
        Check(MathF.Abs(ToolPopupMath.ClampMmPerPixel(0.001f) - 0.05f) < 1e-4f && MathF.Abs(ToolPopupMath.ClampMmPerPixel(99f) - 4.0f) < 1e-4f, "ClampMmPerPixel bounds [0.05, 4.0]");

        // ToolPopupMath 2.0: Unified StepFloat (Shift = fine, Ctrl = coarse) & Normalized01
        Check(MathF.Abs(ToolPopupMath.StepFloat(30f, 5f, 1f, 25f, shift: true, ctrl: false, 1, 0f, 500f) - 31f) < 1e-4f, "StepFloat Shift = fine (+1)");
        Check(MathF.Abs(ToolPopupMath.StepFloat(30f, 5f, 1f, 25f, shift: false, ctrl: true, 1, 0f, 500f) - 55f) < 1e-4f, "StepFloat Ctrl = coarse (+25)");
        Check(MathF.Abs(ToolPopupMath.StepFloat(30f, 5f, 1f, 25f, shift: false, ctrl: false, -1, 0f, 500f) - 25f) < 1e-4f, "StepFloat normal (-5)");
        Check(MathF.Abs(ToolPopupMath.Normalized01(50f, 0f, 200f) - 0.25f) < 1e-4f, "Normalized01(50, 0, 200) == 0.25");

        // ToolPopupMath 2.0: ComputeMeshChecksum detects 0.1 mm vertex move with identical vert/face counts
        ulong ckA = ToolPopupMath.ComputeMeshChecksum(8, 6, new float[] { 0f, 0f, 0f, 1f, 0f, 0f });
        ulong ckB = ToolPopupMath.ComputeMeshChecksum(8, 6, new float[] { 0f, 0f, 0f, 1.0001f, 0f, 0f });
        Check(ckA != ckB, "ComputeMeshChecksum detects 0.1 mm vertex shift with same topology");

        // ToolPopupMath 2.0: InlineNumberBuffer
        var nb = new ToolPopupMath.InlineNumberBuffer();
        nb.AppendDigit('1'); nb.AppendDigit('2'); nb.AppendDot(); nb.AppendDigit('5');
        Check(nb.Text == "12.5" && nb.TryParse(-500f, 500f, out float nbv) && MathF.Abs(nbv - 12.5f) < 1e-4f, "InlineNumberBuffer parses 12.5");
        nb.ToggleSign();
        Check(nb.Text == "-12.5" && nb.TryParse(-500f, 500f, out nbv) && MathF.Abs(nbv - -12.5f) < 1e-4f, "InlineNumberBuffer ToggleSign -> -12.5");
        nb.Backspace(); nb.Backspace();
        Check(nb.Text == "-12" && nb.TryParse(-500f, 500f, out nbv) && MathF.Abs(nbv - -12f) < 1e-4f, "InlineNumberBuffer Backspace -> -12");

        Console.WriteLine($"FEEDBACK_QOL_TESTS_OK {checks}");
    }
}
