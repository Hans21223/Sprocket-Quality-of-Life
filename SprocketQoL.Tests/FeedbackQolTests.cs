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

        Console.WriteLine($"FEEDBACK_QOL_TESTS_OK {checks}");
    }
}
