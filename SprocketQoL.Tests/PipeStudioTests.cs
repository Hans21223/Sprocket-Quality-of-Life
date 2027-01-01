using System.Numerics;
using SprocketQoL;

/// Offline unit tests for Pipe, Exhaust & Cable Studio 2.0 (PipeBuilderMath + AddonEdits.MeshData hardEdges):
///   - All 8 PipeProfileKinds
///   - All 3 PipePathModes (MandrelBent, SmoothSpline, CatenarySag + antiClipPush)
///   - All 7 PipeEndStyles
///   - Tight 135° sharp bend (0 ZeroNormal faces, inner-bend anti-kink)
///   - Closed-loop holonomy twist-free weld
///   - T-junction 3-branch manifold + junction collar
///   - MirrorX outward winding
///   - ComputeSafeBackingThicknessMm bounds + AddonEdits.MeshData hard edge flags
public static class PipeStudioTests
{
    static int checks;

    static void Check(bool cond, string msg)
    {
        checks++;
        if (!cond) throw new Exception("PipeStudioTests failed: " + msg);
    }

    public static void Run()
    {
        checks = 0;
        TestAllEightProfiles();
        TestAllThreePathModes();
        TestAllSevenEndStyles();
        TestTight135SharpBend();
        TestClosedLoopHolonomy();
        TestTJunctionManifoldAndFittings();
        TestMirrorXOutwardWinding();
        TestSafeBackingThicknessAndHardEdgeFlags();
        TestVBendAnglesAndPathModesNoSqueeze();
        Console.WriteLine($"PIPE_STUDIO_TESTS_OK: {checks} checks");
    }

    static (List<PipeBuilderMath.PipeNode> Nodes, List<PipeBuilderMath.PipeBranch> Branches) SimpleLPath()
    {
        var nodes = new List<PipeBuilderMath.PipeNode>
        {
            new(new Vector3(0f, 0.5f, 0f), 1f, Vector3.UnitY),
            new(new Vector3(0f, 0.5f, 0.6f), 1f, Vector3.UnitY),
            new(new Vector3(0.5f, 0.5f, 0.9f), 1.15f, Vector3.UnitY),
        };
        var branches = new List<PipeBuilderMath.PipeBranch>
        {
            new(new List<int> { 0, 1, 2 }, Closed: false),
        };
        return (nodes, branches);
    }

    static void ValidateResult(PipeBuilderMath.PipeBuildResult res, string label)
    {
        Check(res.Error == null, $"{label}: unexpected error: {res.Error}");
        Check(res.Vertices.Count >= 8 && res.Faces.Count >= 6, $"{label}: non-empty mesh ({res.Vertices.Count}v, {res.Faces.Count}f)");
        Check(res.RecommendedPlateThickMm >= 1 && res.RecommendedPlateThickMm <= 20, $"{label}: valid backing thickness {res.RecommendedPlateThickMm}");
        Check(res.SampledSpines.Count >= 1 && res.SampledSpines[0].Count >= 2, $"{label}: sampled spines populated");
        foreach (var v in res.Vertices)
            Check(float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z), $"{label}: finite vertex");
        foreach (var f in res.Faces)
        {
            Check(f.Length == 3 || f.Length == 4, $"{label}: face must have 3 or 4 corners, got {f.Length}");
            Check(!MeshPlans.ZeroNormal(res.Vertices[f[0]], res.Vertices[f[1]], res.Vertices[f[2]]), $"{label}: ZeroNormal face");
            if (f.Length == 4)
                Check(!MeshPlans.ZeroNormal(res.Vertices[f[0]], res.Vertices[f[2]], res.Vertices[f[3]]), $"{label}: ZeroNormal quad half");
        }
    }

    static void TestAllEightProfiles()
    {
        var (nodes, branches) = SimpleLPath();
        foreach (PipeBuilderMath.PipeProfileKind profile in Enum.GetValues<PipeBuilderMath.PipeProfileKind>())
        {
            var settings = new PipeBuilderMath.PipeSettings(
                Profile: profile,
                DiameterMeters: 0.06f,
                Sides: 10,
                WallThicknessMeters: 0.008f,
                BoreDepthMeters: 0.06f);
            var res = PipeBuilderMath.Build(nodes, branches, settings);
            ValidateResult(res, $"Profile-{profile}");
            if (profile is PipeBuilderMath.PipeProfileKind.BoxDuct or PipeBuilderMath.PipeProfileKind.DProfileTrim
                or PipeBuilderMath.PipeProfileKind.ChannelAngleBar or PipeBuilderMath.PipeProfileKind.HollowExhaust
                or PipeBuilderMath.PipeProfileKind.FinnedPipe)
            {
                Check(res.HardEdges.Count > 0, $"Profile-{profile}: expected hard edges on sharp corners/rims");
            }
        }
    }

    static void TestAllThreePathModes()
    {
        var nodes = new List<PipeBuilderMath.PipeNode>
        {
            new(new Vector3(0f, 1.0f, 0f)),
            new(new Vector3(0f, 1.0f, 1.0f)),
            new(new Vector3(0.8f, 1.0f, 1.0f)),
        };
        var branches = new List<PipeBuilderMath.PipeBranch> { new(new List<int> { 0, 1, 2 }) };

        foreach (PipeBuilderMath.PipePathMode mode in Enum.GetValues<PipeBuilderMath.PipePathMode>())
        {
            var settings = new PipeBuilderMath.PipeSettings(
                PathMode: mode,
                DiameterMeters: 0.05f,
                BendRadiusMeters: 0.12f,
                SpanSegments: 6,
                SagMeters: mode == PipeBuilderMath.PipePathMode.CatenarySag ? 0.15f : 0f);
            var res = PipeBuilderMath.Build(nodes, branches, settings,
                antiClipPush: p => new Vector3(p.X, MathF.Max(p.Y, 0.90f), p.Z));
            ValidateResult(res, $"PathMode-{mode}");
            if (mode == PipeBuilderMath.PipePathMode.CatenarySag)
            {
                // Midpoint sagged below 1.0 m, clamped by antiClipPush >= 0.90 m!
                float minSpineY = res.SampledSpines[0].Min(p => p.Y);
                Check(minSpineY < 0.98f && minSpineY >= 0.899f, $"CatenarySag + antiClipPush expected minY in [0.90..0.98), got {minSpineY:0.000}");
            }
        }
    }

    static void TestAllSevenEndStyles()
    {
        var nodes = new List<PipeBuilderMath.PipeNode>
        {
            new(new Vector3(0f, 0.5f, 0f)),
            new(new Vector3(0f, 0.5f, 0.8f)),
        };
        var branches = new List<PipeBuilderMath.PipeBranch> { new(new List<int> { 0, 1 }) };

        foreach (PipeBuilderMath.PipeEndStyle style in Enum.GetValues<PipeBuilderMath.PipeEndStyle>())
        {
            var settings = new PipeBuilderMath.PipeSettings(
                Profile: PipeBuilderMath.PipeProfileKind.Round,
                StartEnd: style,
                EndEnd: style,
                DiameterMeters: 0.06f,
                Sides: 10);
            var res = PipeBuilderMath.Build(nodes, branches, settings);
            ValidateResult(res, $"EndStyle-{style}");
            if (style == PipeBuilderMath.PipeEndStyle.TowEyeLoop)
                Check(res.Faces.Count > 120, $"TowEyeLoop should emit ferrule + teardrop eye loop quads (got {res.Faces.Count})");
            if (style == PipeBuilderMath.PipeEndStyle.HollowBore)
                Check(res.HardEdges.Count >= 20, $"HollowBore should mark inner/outer rim hard edges (got {res.HardEdges.Count})");
        }
    }

    static void TestTight135SharpBend()
    {
        // Sharp 135° hairpin bend (45° interior angle) with thick 100 mm pipe: anti-kink guard must prevent ZeroNormal faces!
        var nodes = new List<PipeBuilderMath.PipeNode>
        {
            new(new Vector3(0f, 0.5f, 0f)),
            new(new Vector3(0f, 0.5f, 0.5f)),
            new(new Vector3(0.35f, 0.5f, 0.15f)),
        };
        var branches = new List<PipeBuilderMath.PipeBranch> { new(new List<int> { 0, 1, 2 }) };
        var settings = new PipeBuilderMath.PipeSettings(
            PathMode: PipeBuilderMath.PipePathMode.MandrelBent,
            DiameterMeters: 0.10f,
            Sides: 12,
            BendRadiusMeters: 0.04f,
            SpanSegments: 6);
        var res = PipeBuilderMath.Build(nodes, branches, settings);
        ValidateResult(res, "Tight135Bend");
    }

    static void TestClosedLoopHolonomy()
    {
        // Non-planar 3D closed loop (has non-zero geometric torsion/holonomy): must weld cleanly with 0° seam twist!
        var nodes = new List<PipeBuilderMath.PipeNode>
        {
            new(new Vector3(-0.4f, 0.2f, -0.4f)),
            new(new Vector3( 0.4f, 0.5f, -0.4f)),
            new(new Vector3( 0.4f, 0.2f,  0.4f)),
            new(new Vector3(-0.4f, 0.6f,  0.4f)),
        };
        var branches = new List<PipeBuilderMath.PipeBranch> { new(new List<int> { 0, 1, 2, 3 }, Closed: true) };
        var settings = new PipeBuilderMath.PipeSettings(
            Profile: PipeBuilderMath.PipeProfileKind.BoxDuct,
            PathMode: PipeBuilderMath.PipePathMode.SmoothSpline,
            DiameterMeters: 0.05f,
            Sides: 6,
            SpanSegments: 6);
        var res = PipeBuilderMath.Build(nodes, branches, settings);
        ValidateResult(res, "ClosedLoop3DHolonomy");
        // Verify watertight closed loop (every edge shared by 2 faces, 0 open edges!).
        var edgeUses = new Dictionary<(int, int), int>();
        foreach (var f in res.Faces)
            for (int k = 0; k < f.Length; k++)
            {
                int a = f[k], b = f[(k + 1) % f.Length];
                var key = a < b ? (a, b) : (b, a);
                edgeUses[key] = edgeUses.GetValueOrDefault(key) + 1;
            }
        int openEdges = edgeUses.Values.Count(c => c == 1);
        Check(openEdges == 0, $"Closed 3D loop must have 0 open edges (got {openEdges})");
    }

    static void TestTJunctionManifoldAndFittings()
    {
        // 3-branch T-junction exhaust manifold sharing node 1 (degree 3) + clamps + end flanges + junction collar!
        var nodes = new List<PipeBuilderMath.PipeNode>
        {
            new(new Vector3(-0.5f, 0.5f, 0f)),
            new(new Vector3( 0.0f, 0.5f, 0f)), // shared T-junction node
            new(new Vector3( 0.5f, 0.5f, 0f)),
            new(new Vector3( 0.0f, 0.5f, 0.5f)),
        };
        var branches = new List<PipeBuilderMath.PipeBranch>
        {
            new(new List<int> { 0, 1, 2 }),
            new(new List<int> { 1, 3 }),
        };
        var settings = new PipeBuilderMath.PipeSettings(
            Profile: PipeBuilderMath.PipeProfileKind.HollowExhaust,
            DiameterMeters: 0.06f,
            Sides: 10,
            ClampCount: 2,
            EndFlanges: true,
            JunctionCollars: true);
        var withCollar = PipeBuilderMath.Build(nodes, branches, settings);
        var noCollar = PipeBuilderMath.Build(nodes, branches, settings with { JunctionCollars = false });
        ValidateResult(withCollar, "TJunctionWithCollar");
        ValidateResult(noCollar, "TJunctionNoCollar");
        Check(withCollar.Faces.Count > noCollar.Faces.Count, "JunctionCollars adds welded sleeve collar at degree-3 node");
    }

    static void TestMirrorXOutwardWinding()
    {
        // Pipe on +X side mirrored to -X: verify signed volume of both halves is positive (outward normals)!
        var nodes = new List<PipeBuilderMath.PipeNode>
        {
            new(new Vector3(0.5f, 0.5f, 0f)),
            new(new Vector3(0.5f, 0.5f, 0.8f)),
        };
        var branches = new List<PipeBuilderMath.PipeBranch> { new(new List<int> { 0, 1 }) };
        var settings = new PipeBuilderMath.PipeSettings(
            Profile: PipeBuilderMath.PipeProfileKind.Round,
            DiameterMeters: 0.06f,
            Sides: 10,
            MirrorX: true);
        var res = PipeBuilderMath.Build(nodes, branches, settings);
        ValidateResult(res, "MirrorX");

        Check(res.Vertices.Any(v => v.X > 0.4f) && res.Vertices.Any(v => v.X < -0.4f), "MirrorX creates both +X and -X halves");

        // Compute signed volume of +X faces and -X faces separately; both must be strictly > 0 (outward winding)!
        double volPos = 0, volNeg = 0;
        foreach (var f in res.Faces)
        {
            bool isPos = res.Vertices[f[0]].X > 0f;
            for (int k = 1; k + 1 < f.Length; k++)
            {
                double v = Vector3.Dot(res.Vertices[f[0]], Vector3.Cross(res.Vertices[f[k]], res.Vertices[f[k + 1]])) / 6.0;
                if (isPos) volPos += v; else volNeg += v;
            }
        }
        Check(volPos > 1e-4 && volNeg > 1e-4, $"MirrorX both halves must have positive outward volume (volPos={volPos:0.00000}, volNeg={volNeg:0.00000})");
    }

    static void TestSafeBackingThicknessAndHardEdgeFlags()
    {
        var smallRound = new PipeBuilderMath.PipeSettings(Profile: PipeBuilderMath.PipeProfileKind.Round, DiameterMeters: 0.02f);
        int tSmall = PipeBuilderMath.ComputeSafeBackingThicknessMm(smallRound, 1f);
        Check(tSmall >= 1 && tSmall <= 4, $"20 mm pipe safe backing <= 4 mm (got {tSmall})");

        var hollow = new PipeBuilderMath.PipeSettings(Profile: PipeBuilderMath.PipeProfileKind.HollowExhaust, DiameterMeters: 0.12f, WallThicknessMeters: 0.006f);
        int tHollow = PipeBuilderMath.ComputeSafeBackingThicknessMm(hollow, 1f);
        Check(tHollow >= 1 && tHollow <= 2, $"HollowExhaust safe backing must be 1..2 mm (got {tHollow})");

        // Verify AddonEdits.MeshData writes edgeFlags == 2 for hardEdges and 0 for smooth edges.
        var (nodes, branches) = SimpleLPath();
        var boxPipe = PipeBuilderMath.Build(nodes, branches, new PipeBuilderMath.PipeSettings(Profile: PipeBuilderMath.PipeProfileKind.BoxDuct, Sides: 4));
        var md = AddonEdits.MeshData(boxPipe.Vertices, boxPipe.Faces, boxPipe.RecommendedPlateThickMm, boxPipe.RecommendedSmoothAngle, boxPipe.HardEdges);
        var flags = md["mesh"]!["edgeFlags"]!.AsArray().Select(n => n!.GetValue<int>()).ToList();
        Check(flags.Contains(2), "AddonEdits.MeshData must emit Hard (2) edgeFlags for PipeBuilderMath.HardEdges");
        Check(flags.Contains(0), "AddonEdits.MeshData must emit Smooth (0) edgeFlags for non-hard edges");
    }

    static void TestVBendAnglesAndPathModesNoSqueeze()
    {
        const float diam = 0.06f;
        const int sides = 10;

        foreach (float turnDeg in new[] { 30f, 60f, 90f, 120f, 150f })
        {
            float rad = turnDeg * (MathF.PI / 180f);
            var nodes = new List<PipeBuilderMath.PipeNode>
            {
                new(new Vector3(0f, 0.5f, 0f)),
                new(new Vector3(0f, 0.5f, 0.6f)),
                new(new Vector3(0.6f * MathF.Sin(rad), 0.5f, 0.6f + 0.6f * MathF.Cos(rad))),
            };
            var branches = new List<PipeBuilderMath.PipeBranch> { new(new List<int> { 0, 1, 2 }) };

            foreach (PipeBuilderMath.PipePathMode mode in Enum.GetValues<PipeBuilderMath.PipePathMode>())
            {
                foreach (int spanSegs in new[] { 4, 16 })
                {
                    var settings = new PipeBuilderMath.PipeSettings(
                        Profile: PipeBuilderMath.PipeProfileKind.Round,
                        PathMode: mode,
                        DiameterMeters: diam,
                        Sides: sides,
                        BendRadiusMeters: 0.08f,
                        SpanSegments: spanSegs,
                        SagMeters: mode == PipeBuilderMath.PipePathMode.CatenarySag ? 0.04f : 0f);
                    var res = PipeBuilderMath.Build(nodes, branches, settings);
                    string tag = $"VBend-{turnDeg:0}deg-{mode}-s{spanSegs}";
                    ValidateResult(res, tag);

                    var spine = res.SampledSpines[0];
                    int rc = spine.Count;
                    // Verify apex ring diameter >= 92% of nominal diameter (zero inner-bend crush!)
                    int midRing = rc / 2;
                    float minSpan = float.MaxValue;
                    for (int k = 0; k < sides / 2; k++)
                    {
                        float d = Vector3.Distance(res.Vertices[midRing * sides + k], res.Vertices[midRing * sides + k + sides / 2]);
                        if (d < minSpan) minSpan = d;
                    }
                    Check(minSpan >= diam * 0.92f, $"{tag}: apex diameter squeezed to {minSpan * 1000f:0.0} mm (< 92% of {diam * 1000f:0.0} mm)");

                    // Verify zero backward-crossing quads along the swept rings!
                    for (int i = 0; i + 1 < rc; i++)
                    {
                        var segT = Vector3.Normalize(spine[i + 1] - spine[i]);
                        for (int k = 0; k < sides; k++)
                        {
                            float step = Vector3.Dot(res.Vertices[(i + 1) * sides + k] - res.Vertices[i * sides + k], segT);
                            Check(step >= -1e-4f, $"{tag}: backward-crossing quad at ring {i} seg {k} (step={step:0.00000})");
                        }
                    }

                    if (mode == PipeBuilderMath.PipePathMode.SharpMiter)
                    {
                        // SharpMiter must mark circumferential hard edges around the interior miter corner!
                        Check(res.HardEdges.Count >= sides * 3, $"{tag}: expected miter corner hard edges (got {res.HardEdges.Count})");
                    }
                }
            }
        }
    }
}
