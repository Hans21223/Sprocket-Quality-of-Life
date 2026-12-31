using System.Numerics;
using SprocketQoL;

/// Offline tests for Cloth & Camo Net 2.0:
///   - Pinned 4-corner canopy (0.000 mm pin drift + Slack = 1.25f center sag)
///   - Custom triangle polygon activeMask (no rectangular corner overhang)
///   - Oriented gun-barrel Capsule collision wrap (zero penetration inside radius)
///   - Streaming onStep FreezeNow / Cancel
///   - All 4 ClothNetBuilder modes (Tarp + Hem, CamoNet BarracudaScrim / Diamond / Square + Ragged,
///     CanvasBoot, RolledTarp + Cinched Straps & Spiral Caps) validated for 3-4 corners, <= 65,535 corners,
///     1 mm lightweight default thickness, and 0 ZeroNormal degenerate faces.
public static class ClothOverhaulTests
{
    static int checks;

    static void Check(bool cond, string msg)
    {
        checks++;
        if (!cond) throw new Exception("ClothOverhaulTests failed: " + msg);
    }

    public static void Run()
    {
        checks = 0;
        TestPinnedCanopyAndSlack();
        TestCustomTrianglePolygonMask();
        TestOrientedCapsuleCollision();
        TestStreamingFreezeAndCancel();
        TestAllFourBuilderModes();
        TestBarracudaOutwardNormalsAndScale();
        TestRolledTarpProudStrapsAndGlacis();
        TestTaperedCanvasBootAndBarrelClearance();
        TestRotatedAddonVehiclePolygonMask();
        Console.WriteLine($"CLOTH_OVERHAUL_TESTS_OK: {checks} checks");
    }

    static void TestPinnedCanopyAndSlack()
    {
        var corner = new Vector3(-0.5f, 1.0f, -0.5f);
        var across = new Vector3(1.0f, 0f, 0f);
        var along = new Vector3(0f, 0f, 1.0f);
        float cell = 0.1f;
        var (cols, rows) = Cloth.Size(1.0f, 1.0f, cell);
        int n = cols * rows;
        var pinned = new bool[n];
        int[] corners = { 0, cols - 1, (rows - 1) * cols, n - 1 };
        foreach (int c in corners) pinned[c] = true;

        var initCorners = corners.Select(c =>
        {
            int i = c % cols, j = c / cols;
            return corner + across * (i / (cols - 1f)) + along * (j / (rows - 1f));
        }).ToArray();

        var res = Cloth.Drape(
            corner, across, along, cell,
            solid: Array.Empty<(Vector3, Vector3, Vector3)>(),
            floor: 0f, gap: 0.015f, maxSteps: 300, bend: 0.15f,
            capsules: null, pinned: pinned, activeMask: null, slack: 1.25f);

        // 0.000 mm drift on all 4 pinned corners.
        for (int k = 0; k < corners.Length; k++)
        {
            float drift = Vector3.Distance(res.Points[corners[k]], initCorners[k]);
            Check(drift < 1e-6f, $"pinned corner {k} drifted by {drift * 1000f:0.0000} mm");
        }

        // Center must sag noticeably below y = 1.0 m with Slack = 1.25f.
        int centerIdx = (rows / 2) * cols + (cols / 2);
        Check(res.Points[centerIdx].Y < 0.85f, $"pinned canopy center should sag with Slack=1.25f, got Y={res.Points[centerIdx].Y:0.000}");
    }

    static void TestCustomTrianglePolygonMask()
    {
        // Right triangle in local XZ: (-1,0,-1), (1,0,-1), (-1,0,1).
        // Corner (+1, 0, +1) is well outside the triangle.
        var localVerts = new List<Vector3>
        {
            new(-1f, 0.5f, -1f),
            new(1f, 0.5f, -1f),
            new(-1f, 0.5f, 1f),
        };
        var localFaces = new List<int[]> { new[] { 0, 2, 1 } }; // +Y normal
        var lo = new Vector3(-1f, 0f, -1f);
        var hi = new Vector3(1f, 0.5f, 1f);

        int cols = 11, rows = 11;
        var mask = ClothNetBuilder.ExtractTopPolygonMask(localVerts, localFaces, lo, hi, cols, rows);

        // (-1, -1) is index 0 -> must be active; (+1, +1) is index (rows-1)*cols + (cols-1) -> must be inactive.
        Check(mask[0], "triangle corner (-1,-1) must be active");
        Check(!mask[cols * rows - 1], "opposite rectangular corner (+1,+1) must be excluded");

        int activeCount = mask.Count(b => b);
        Check(activeCount > 20 && activeCount < cols * rows - 20, $"expected partial triangle mask, got {activeCount}/{cols * rows}");

        // Build tarp using the triangle mask -> no vertex should sit at (+1, *, +1).
        var pts = new List<Vector3>(cols * rows);
        for (int j = 0; j < rows; j++)
            for (int i = 0; i < cols; i++)
                pts.Add(new Vector3(-1f + 2f * i / (cols - 1f), 0.5f, -1f + 2f * j / (rows - 1f)));

        var opt = new ClothNetBuilder.ClothBuildOptions(Style: ClothNetBuilder.ClothStyle.Tarp, ThicknessMm: 1);
        var built = ClothNetBuilder.BuildTarp(pts, cols, rows, acrossAlongUp: true, opt, mask);
        Check(built.Faces.Count > 0, "triangle tarp has faces");
        Check(built.Vertices.All(v => !(v.X > 0.7f && v.Z > 0.7f)), "no rectangular corner overhang on triangle tarp");
        ValidateMesh(built, "TriangleTarp");
    }

    static void TestOrientedCapsuleCollision()
    {
        // Horizontal gun barrel along Z from (0, 0.5, -1) to (0, 0.5, 1), radius 0.12 m.
        var cap = new Cloth.Capsule(new Vector3(0f, 0.5f, -1f), new Vector3(0f, 0.5f, 1f), 0.12f);
        float gap = 0.015f;
        var res = Cloth.Drape(
            corner: new Vector3(-0.6f, 0.9f, -0.6f),
            across: new Vector3(1.2f, 0f, 0f),
            along: new Vector3(0f, 0f, 1.2f),
            cell: 0.08f,
            solid: Array.Empty<(Vector3, Vector3, Vector3)>(),
            floor: 0f, gap: gap, maxSteps: 400, bend: 0.15f,
            capsules: new[] { cap });

        float minAllowed = cap.Radius + gap - 1e-3f;
        foreach (var pt in res.Points)
        {
            var ab = cap.B - cap.A;
            float t = Math.Clamp(Vector3.Dot(pt - cap.A, ab) / ab.LengthSquared(), 0f, 1f);
            float dist = Vector3.Distance(pt, cap.A + ab * t);
            Check(dist >= minAllowed, $"cloth penetrated barrel capsule: dist={dist:0.000} < {minAllowed:0.000}");
        }
        // Cloth should drape cleanly over the barrel top (0.5 + 0.12 + 0.015 = 0.635) while sides hang down below it.
        float maxY = res.Points.Max(p => p.Y);
        float minY = res.Points.Min(p => p.Y);
        Check(maxY >= 0.60f, $"cloth should drape over barrel top, maxY={maxY:0.000}, steps={res.Steps}");
        Check(minY < 0.45f, $"cloth sides should hang down past barrel, minY={minY:0.000}");
    }

    static void TestStreamingFreezeAndCancel()
    {
        int seenSteps = 0;
        var frozen = Cloth.Drape(
            new Vector3(-0.3f, 1.0f, -0.3f), new Vector3(0.6f, 0f, 0f), new Vector3(0f, 0f, 0.6f),
            0.1f, Array.Empty<(Vector3, Vector3, Vector3)>(), floor: 0f, maxSteps: 400,
            onStep: (_, step) => { seenSteps = step; return step >= 16 ? Cloth.DrapeCommand.FreezeNow : Cloth.DrapeCommand.Continue; });
        Check(!frozen.Settled && frozen.Steps == 16 && seenSteps == 16, $"FreezeNow expected step 16, got {frozen.Steps}");

        var cancelled = Cloth.Drape(
            new Vector3(-0.3f, 1.0f, -0.3f), new Vector3(0.6f, 0f, 0f), new Vector3(0f, 0f, 0.6f),
            0.1f, Array.Empty<(Vector3, Vector3, Vector3)>(), floor: 0f, maxSteps: 400,
            onStep: (_, step) => step >= 8 ? Cloth.DrapeCommand.Cancel : Cloth.DrapeCommand.Continue);
        Check(!cancelled.Settled && cancelled.Steps == 8, $"Cancel expected step 8, got {cancelled.Steps}");
    }

    static void TestAllFourBuilderModes()
    {
        // Build a 1.0 x 0.8 m sample settled cloth grid in local space.
        int cols = 11, rows = 9;
        var pts = new List<Vector3>(cols * rows);
        for (int j = 0; j < rows; j++)
            for (int i = 0; i < cols; i++)
            {
                float x = -0.5f + i / (cols - 1f);
                float z = -0.4f + 0.8f * j / (rows - 1f);
                float y = 0.25f - 0.08f * (x * x + z * z);
                pts.Add(new Vector3(x, y, z));
            }

        // 1. Tarp + HemLip
        var tarpOpt = new ClothNetBuilder.ClothBuildOptions(
            Style: ClothNetBuilder.ClothStyle.Tarp, HemLip: true, ThicknessMm: 1);
        var tarp = ClothNetBuilder.BuildTarp(pts, cols, rows, acrossAlongUp: true, tarpOpt);
        Check(tarp.Faces.Count > (cols - 1) * (rows - 1), "Tarp with HemLip adds hem quads");
        ValidateMesh(tarp, "Tarp+Hem");

        // 2a. CamoNet BarracudaScrim + RaggedEdge
        var scrimOpt = new ClothNetBuilder.ClothBuildOptions(
            Style: ClothNetBuilder.ClothStyle.CamoNet, Pattern: ClothNetBuilder.NetPattern.BarracudaScrim,
            ScrimDensity: 0.65f, RaggedEdge: 0.40f, ThicknessMm: 1);
        var scrim = ClothNetBuilder.BuildCamoNet(pts, cols, rows, acrossAlongUp: true, scrimOpt);
        Check(scrim.Summary.Contains("Barracuda Scrim"), "BarracudaScrim summary");
        ValidateMesh(scrim, "CamoNet-BarracudaScrim");

        // 2b. CamoNet Diamond + RaggedEdge
        var diamondOpt = new ClothNetBuilder.ClothBuildOptions(
            Style: ClothNetBuilder.ClothStyle.CamoNet, Pattern: ClothNetBuilder.NetPattern.Diamond,
            HoleShare: 0.60f, RaggedEdge: 0.35f, ThicknessMm: 1);
        var diamond = ClothNetBuilder.BuildCamoNet(pts, cols, rows, acrossAlongUp: true, diamondOpt);
        Check(diamond.Faces.All(f => f.Length == 3), "Diamond net emits 3-corner cord facets");
        ValidateMesh(diamond, "CamoNet-Diamond");

        // 2c. CamoNet Square + RaggedEdge
        var squareOpt = new ClothNetBuilder.ClothBuildOptions(
            Style: ClothNetBuilder.ClothStyle.CamoNet, Pattern: ClothNetBuilder.NetPattern.Square,
            Cell: 0.10f, HoleShare: 0.60f, HoleSizeMeters: 0.06f, RaggedEdge: 0.30f, ThicknessMm: 1);
        var square = ClothNetBuilder.BuildCamoNet(pts, cols, rows, acrossAlongUp: true, squareOpt);
        ValidateMesh(square, "CamoNet-Square");

        // Corner budget estimator returns positive bounded count
        int est = ClothNetBuilder.EstimateCorners(cols, rows, scrimOpt);
        Check(est > 0 && est <= ClothNetBuilder.MaxCorners, $"EstimateCorners valid: {est}");

        // 3. CanvasBoot
        var bootOpt = new ClothNetBuilder.ClothBuildOptions(
            Style: ClothNetBuilder.ClothStyle.CanvasBoot, Slack: 1.20f, StrapCount: 2, ThicknessMm: 1);
        var boot = ClothNetBuilder.BuildCanvasBoot(pts, cols, rows, acrossAlongUp: true, bootOpt,
            boundsMin: new Vector3(-0.20f, -0.15f, -0.25f), boundsMax: new Vector3(0.20f, 0.15f, 0.25f));
        Check(boot.Faces.Count >= 80, $"CanvasBoot has tube quads ({boot.Faces.Count})");
        ValidateMesh(boot, "CanvasBoot");

        // 4. RolledTarp + Cinched Straps & Tucked Spiral End-Caps
        var floorTris = new List<(Vector3 A, Vector3 B, Vector3 C)>
        {
            (new Vector3(-2f, 0f, -2f), new Vector3(2f, 0f, -2f), new Vector3(2f, 0f, 2f)),
            (new Vector3(-2f, 0f, -2f), new Vector3(2f, 0f, 2f), new Vector3(-2f, 0f, 2f)),
        };
        var rollOpt = new ClothNetBuilder.ClothBuildOptions(
            Style: ClothNetBuilder.ClothStyle.RolledTarp, StrapCount: 3, RotateRoll90: false, ThicknessMm: 1);
        var roll = ClothNetBuilder.BuildRolledTarp(
            boundsMin: new Vector3(-0.6f, 0.2f, -0.15f), boundsMax: new Vector3(0.6f, 0.45f, 0.15f),
            shapeToWorld: Matrix4x4.Identity, intoShape: Matrix4x4.Identity,
            solidWorld: floorTris, capsulesWorld: null, floorWorld: 0f, opt: rollOpt);
        Check(roll.Faces.Any(f => f.Length == 3), "RolledTarp has tucked spiral end-cap triangles");
        Check(roll.Faces.Any(f => f.Length == 4), "RolledTarp has body & strap quads");
        Check(roll.Summary.Contains("3 cinched straps"), $"RolledTarp summary: {roll.Summary}");
        ValidateMesh(roll, "RolledTarp");
    }

    static void ValidateMesh(ClothNetBuilder.BuiltClothMesh mesh, string name)
    {
        Check(mesh.ThicknessMm == 1, $"{name}: expected 1 mm lightweight default thickness, got {mesh.ThicknessMm}");
        Check(mesh.Vertices.Count >= 3 && mesh.Faces.Count > 0, $"{name}: non-empty mesh");
        Check(mesh.CornerCount <= ClothNetBuilder.MaxCorners, $"{name}: corner count {mesh.CornerCount} exceeds 65,535");

        int countedCorners = 0;
        foreach (var f in mesh.Faces)
        {
            Check(f.Length == 3 || f.Length == 4, $"{name}: face must have 3 or 4 corners, got {f.Length}");
            countedCorners += f.Length;
            Check(!MeshPlans.ZeroNormal(mesh.Vertices[f[0]], mesh.Vertices[f[1]], mesh.Vertices[f[2]]),
                $"{name}: ZeroNormal degenerate face detected");
            if (f.Length == 4)
                Check(!MeshPlans.ZeroNormal(mesh.Vertices[f[0]], mesh.Vertices[f[2]], mesh.Vertices[f[3]]),
                    $"{name}: ZeroNormal degenerate quad half detected");
        }
        Check(countedCorners == mesh.CornerCount, $"{name}: CornerCount matches sum of face lengths");
    }

    static void TestBarracudaOutwardNormalsAndScale()
    {
        int cols = 9, rows = 9;
        var pts = new Vector3[cols * rows];
        for (int j = 0; j < rows; j++)
            for (int i = 0; i < cols; i++)
            {
                float x = -0.5f + i / (cols - 1f);
                float z = -0.5f + j / (rows - 1f);
                pts[j * cols + i] = new Vector3(x, 0.5f, z);
            }
        var settled = new Cloth.Result(pts, cols, rows, 0, true);
        // across=(+X), along=(+Z): Cross(across, along) = -Y, so acrossAlongUp = false gives +Y outward normal!
        var opt = new ClothNetBuilder.ClothBuildOptions(
            Style: ClothNetBuilder.ClothStyle.CamoNet,
            Pattern: ClothNetBuilder.NetPattern.BarracudaScrim,
            ScrimDensity: 1.0f,
            RaggedEdge: 0f,
            ThicknessMm: 1);

        // 1) Identity space: verify every scrim quad normal has Dot(scrimN, +Y) > 0.
        var builtId = ClothNetBuilder.Build(settled, Matrix4x4.Identity, acrossAlongUp: false, opt);
        ValidateMesh(builtId, "Barracuda-Outward");
        int baseCells = (cols - 1) * (rows - 1);
        Check(builtId.Faces.Count > baseCells, $"expected scrim strips above {baseCells} base quads, got {builtId.Faces.Count}");
        for (int fi = baseCells; fi < builtId.Faces.Count; fi++)
        {
            var f = builtId.Faces[fi];
            var n = Vector3.Cross(builtId.Vertices[f[1]] - builtId.Vertices[f[0]], builtId.Vertices[f[2]] - builtId.Vertices[f[0]]);
            Check(n.LengthSquared() > 1e-10f, $"scrim quad {fi} has non-zero normal");
            n = Vector3.Normalize(n);
            Check(Vector3.Dot(n, Vector3.UnitY) > 0f, $"scrim quad {fi} must face outward (+Y), got Dot={Vector3.Dot(n, Vector3.UnitY):0.000}");
        }

        // 2) Non-uniform 4x / 0.1x scale + negative-determinant X mirror: all faces transformed back to world must face +Y!
        var shapeToWorld = Matrix4x4.CreateScale(-4f, 0.1f, 1f);
        Check(Matrix4x4.Invert(shapeToWorld, out var intoShape), "non-uniform mirrored matrix invertible");
        Check(intoShape.GetDeterminant() < 0f, "negative determinant mirror");

        var builtScaled = ClothNetBuilder.Build(settled, intoShape, acrossAlongUp: false, opt, shapeToWorld: shapeToWorld);
        ValidateMesh(builtScaled, "Barracuda-NonUniformMirror");
        Check(builtScaled.Faces.Count == builtId.Faces.Count, "non-uniform mirrored build preserves all base + scrim faces");
        // Verify outward local winding (+Y): negative-det intoShape flips cross-product handedness, so
        // TransformMeshToLocal reverses every face to keep local normals facing outward (+Y) for Unity/Sprocket!
        int upwardCount = 0;
        foreach (var f in builtScaled.Faces)
        {
            var ln = Vector3.Cross(
                builtScaled.Vertices[f[1]] - builtScaled.Vertices[f[0]],
                builtScaled.Vertices[f[2]] - builtScaled.Vertices[f[0]]);
            if (ln.Y > 0f) upwardCount++;
        }
        Check(upwardCount == builtScaled.Faces.Count, $"all {builtScaled.Faces.Count} mirrored+scaled faces must have outward +Y local normals, got {upwardCount}");
    }

    static void TestRolledTarpProudStrapsAndGlacis()
    {
        // 1) Verify 4 and 5 straps sit strictly proud (>= +2 mm) of the roll surface around all 16 segments.
        foreach (int strapCount in new[] { 4, 5 })
        {
            var opt = new ClothNetBuilder.ClothBuildOptions(
                Style: ClothNetBuilder.ClothStyle.RolledTarp,
                StrapCount: strapCount,
                ThicknessMm: 1);
            var roll = ClothNetBuilder.BuildRolledTarp(
                boundsMin: new Vector3(-0.6f, 0.2f, -0.15f),
                boundsMax: new Vector3(0.6f, 0.45f, 0.15f),
                shapeToWorld: Matrix4x4.Identity,
                intoShape: Matrix4x4.Identity,
                solidWorld: null,
                capsulesWorld: null,
                floorWorld: 0f,
                opt: opt);
            ValidateMesh(roll, $"RolledTarp-{strapCount}Straps");
            Check(roll.Summary.Contains($"{strapCount} cinched straps"), $"summary mentions {strapCount} straps: {roll.Summary}");

            // Body has 24*16 = 384 vertices, plus 2 end cap centers -> strap vertices start at index 386.
            // Expected faces: 23*16 body quads + 2*16 end cap tris + strapCount*16 strap quads.
            int bodyFaces = 23 * 16;
            int capFaces = 2 * 16;
            int strapFaces = strapCount * 16;
            Check(roll.Faces.Count == bodyFaces + capFaces + strapFaces,
                $"expected {bodyFaces + capFaces + strapFaces} faces for {strapCount} straps, got {roll.Faces.Count}");

            // Verify every strap vertex is strictly proud (>= +2 mm) of the interpolated body ring at the same X and segment k.
            int segs = 16;
            int slices = 24;
            for (int st = 0; st < strapCount; st++)
            {
                int firstFace = bodyFaces + capFaces + st * segs;
                for (int k = 0; k < segs; k++)
                {
                    var sf = roll.Faces[firstFace + k];
                    // Check both ringA (sf[0]) and ringB (sf[3]) vertices at segment k.
                    foreach (int vi in new[] { sf[0], sf[3] })
                    {
                        var sp = roll.Vertices[vi];
                        // Find enclosing body slices along X (-0.6..+0.6).
                        float t = Math.Clamp((sp.X + 0.6f) / 1.2f, 0f, 1f) * (slices - 1);
                        int s0 = Math.Clamp((int)MathF.Floor(t), 0, slices - 1);
                        int s1 = Math.Min(slices - 1, s0 + 1);
                        float u = t - s0;
                        var bodyPt = Vector3.Lerp(roll.Vertices[s0 * segs + k], roll.Vertices[s1 * segs + k], u);
                        var spinePt = new Vector3(sp.X, 0.325f, 0f);
                        float strapR = Vector3.Distance(sp, spinePt);
                        float bodyR = Vector3.Distance(bodyPt, spinePt);
                        Check(strapR - bodyR >= 0.002f,
                            $"strap {st} seg {k} must sit >= 2 mm proud of roll surface: diff={(strapR - bodyR) * 1000f:0.00} mm");
                    }
                }
            }
        }

        // 2) Rolled Tarp on a 60° sloped glacis: zero vertices may penetrate below the glacis plane.
        // Plane passes through origin with normal n = (0, cos(60°), sin(60°)) = (0, 0.5, 0.8660254).
        // Plane equation: y * 0.5 + z * 0.8660254 = 0 => y = -z * tan(60°) = -1.7320508 * z.
        float sin60 = MathF.Sin(60f * MathF.PI / 180f);
        float cos60 = MathF.Cos(60f * MathF.PI / 180f);
        var glacisN = new Vector3(0f, cos60, sin60);
        float GlacisY(float z) => -z * (sin60 / cos60);
        var g0 = new Vector3(-2f, GlacisY(-1f), -1f);
        var g1 = new Vector3(2f, GlacisY(-1f), -1f);
        var g2 = new Vector3(2f, GlacisY(1f), 1f);
        var g3 = new Vector3(-2f, GlacisY(1f), 1f);
        var glacisTris = new List<(Vector3 A, Vector3 B, Vector3 C)>
        {
            (g0, g2, g1),
            (g0, g3, g2),
        };

        var glacisOpt = new ClothNetBuilder.ClothBuildOptions(
            Style: ClothNetBuilder.ClothStyle.RolledTarp,
            StrapCount: 3,
            ThicknessMm: 1);
        var glacisRoll = ClothNetBuilder.BuildRolledTarp(
            boundsMin: new Vector3(-0.5f, 0.05f, -0.15f),
            boundsMax: new Vector3(0.5f, 0.25f, 0.15f),
            shapeToWorld: Matrix4x4.Identity,
            intoShape: Matrix4x4.Identity,
            solidWorld: glacisTris,
            capsulesWorld: null,
            floorWorld: -2f,
            opt: glacisOpt);
        ValidateMesh(glacisRoll, "RolledTarp-60degGlacis");
        foreach (var v in glacisRoll.Vertices)
        {
            float signedDist = Vector3.Dot(v, glacisN);
            Check(signedDist >= -1e-3f, $"60° glacis roll vertex penetrated plane: signedDist={signedDist * 1000f:0.00} mm at {v}");
        }
    }

    static void TestTaperedCanvasBootAndBarrelClearance()
    {
        var profile = new ClothNetBuilder.BootProfile(
            StartCenter: new Vector3(0f, 0.5f, -0.35f),
            StartRx: 0.35f,
            StartRy: 0.30f,
            EndCenter: new Vector3(0f, 0.5f, 0.35f),
            EndRx: 0.14f,
            EndRy: 0.14f,
            AlongZ: true);

        // Gun barrel running right through the boot center along Z with radius 0.11 m.
        var barrel = new Cloth.Capsule(new Vector3(0f, 0.5f, -0.6f), new Vector3(0f, 0.5f, 0.6f), 0.11f);
        var opt = new ClothNetBuilder.ClothBuildOptions(
            Style: ClothNetBuilder.ClothStyle.CanvasBoot,
            Slack: 1.25f,
            Pleats: 5,
            ThicknessMm: 1);

        var boot = ClothNetBuilder.BuildCanvasBoot(
            localPoints: Array.Empty<Vector3>(),
            cols: 16,
            rows: 14,
            acrossAlongUp: true,
            opt: opt,
            capsulesWorld: new[] { barrel },
            bootProfile: profile);
        ValidateMesh(boot, "TaperedCanvasBoot");
        Check(boot.Summary.Contains("5 pleats"), $"summary mentions 5 pleats: {boot.Summary}");

        // Verify start collar is significantly wider than end collar (tapered!).
        float startMaxX = boot.Vertices.Where(v => v.Z < -0.30f).Max(v => MathF.Abs(v.X));
        float endMaxX = boot.Vertices.Where(v => v.Z > 0.30f).Max(v => MathF.Abs(v.X));
        Check(startMaxX > 0.30f && endMaxX < 0.20f && startMaxX > endMaxX * 1.6f,
            $"expected tapered boot (startMaxX={startMaxX:0.000}, endMaxX={endMaxX:0.000})");

        // Verify zero vertices penetrate the gun barrel capsule.
        var ab = barrel.B - barrel.A;
        foreach (var v in boot.Vertices)
        {
            float t = Math.Clamp(Vector3.Dot(v - barrel.A, ab) / ab.LengthSquared(), 0f, 1f);
            float dist = Vector3.Distance(v, barrel.A + ab * t);
            Check(dist >= barrel.Radius + 0.006f, $"canvas boot penetrated barrel capsule: dist={dist:0.000} < {barrel.Radius + 0.006f:0.000}");
        }
    }

    static void TestRotatedAddonVehiclePolygonMask()
    {
        // Author a flat triangle in local XY (vertical in local space), then rotate 90° around X so it lies flat horizontally in Vehicle Space!
        var localVerts = new List<Vector3>
        {
            new(-1f, -1f, 0f),
            new(1f, -1f, 0f),
            new(-1f, 1f, 0f),
        };
        var faces = new List<int[]> { new[] { 0, 1, 2 } };
        var rot90X = Matrix4x4.CreateRotationX(MathF.PI * 0.5f);
        var vehicleVerts = localVerts.Select(v => Vector3.Transform(v, rot90X)).ToList();

        // Oriented horizontal XZ basis in Vehicle Space:
        var corner = new Vector3(-1f, 0f, -1f);
        var across = new Vector3(2f, 0f, 0f);
        var along = new Vector3(0f, 0f, 2f);
        int cols = 11, rows = 11;

        var mask = ClothNetBuilder.ExtractVehicleTopPolygonMask(vehicleVerts, faces, corner, across, along, cols, rows);
        int activeCount = mask.Count(b => b);

        // Must be a full horizontal triangle mask (~half of 121 cells), NOT a degenerate 2-column ribbon or all-true fallback!
        Check(activeCount > 35 && activeCount < cols * rows - 20,
            $"rotated 90° X triangle add-on must produce full horizontal triangle mask, got {activeCount}/{cols * rows}");
        Check(mask[0], "corner (-1,-1) must be active");
        Check(!mask[cols * rows - 1], "outside corner (+1,+1) must be inactive");
    }
}
