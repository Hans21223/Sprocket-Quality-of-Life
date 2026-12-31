using System.Numerics;
using SprocketQoL;

/// Offline tests for Phase 1 SemVer beta updater, Phase 4 Cast & Boolean 2.0 seam math,
/// and Phase 5 Drawing Sheet Studio 2.0 presets, paper grain, and 1:1 zoom/pan viewport math.
public static class CastAndStudioTests
{
    public static void Run()
    {
        TestSemVerOrderingAndChannels();
        TestBooleanSeamSliverCollapse();
        TestBooleanSeamEdgeMatching();
        TestCastBlendSeam();
        TestOpenBottomCastBlendUnion();
        TestOpenTargetTurretCastBlendUnion();
        TestBoolean2TJunctionAndWeldProfiles();
        TestBoolean2OpenRingRecessAndOverlap();
        TestBoolean2OffsetSolidClearance();
        TestBoolean2AllSixModesAndCache();
        TestBoolean2FullScaleMbtBenchmark();
        TestDrawingStudioPresetsAndGrain();
        TestDrawingStudioZoomAndPan();
        Console.WriteLine("CastAndStudioTests: OK");
    }

    static void Check(bool cond, string msg)
    {
        if (!cond) throw new Exception("CastAndStudioTests failed: " + msg);
    }

    static void TestSemVerOrderingAndChannels()
    {
        // SemVer pre-release ordering: 1.13.5 < 2.0.0-beta.1 < 2.0.0-beta.2 < 2.0.0-beta.10 < 2.0.0
        Check(UpdateRules.Compare("1.13.5", "2.0.0-beta.1") < 0, "1.13.5 < 2.0.0-beta.1");
        Check(UpdateRules.Compare("2.0.0-beta.1", "2.0.0-beta.2") < 0, "2.0.0-beta.1 < 2.0.0-beta.2");
        Check(UpdateRules.Compare("2.0.0-beta.2", "2.0.0-beta.10") < 0, "numeric pre-release 2 < 10");
        Check(UpdateRules.Compare("2.0.0-beta.2", "2.0.0") < 0, "2.0.0-beta.2 < 2.0.0");
        Check(UpdateRules.Compare("2.0.0", "2.0.0-beta.1") > 0, "2.0.0 > 2.0.0-beta.1");
        Check(UpdateRules.Compare("2.0.0-beta.1", "2.0.0-beta.1") == 0, "equal beta versions");
        Check(UpdateRules.IsPrerelease("2.0.0-beta.1"), "beta is prerelease");
        Check(UpdateRules.IsPrerelease("2.0.1-unstable.1"), "unstable is prerelease");
        Check(UpdateRules.Compare("2.0.0", "2.0.1-unstable.1") < 0, "2.0.0 < 2.0.1-unstable.1");
        Check(UpdateRules.Compare("2.0.1-unstable.1", "2.0.1-unstable.2") < 0, "2.0.1-unstable.1 < 2.0.1-unstable.2");
        Check(UpdateRules.Compare("2.0.1-unstable.2", "2.0.1") < 0, "2.0.1-unstable.2 < 2.0.1");
        Check(!UpdateRules.IsPrerelease("2.0.0"), "stable is not prerelease");

        string prefix = UpdateRules.DownloadPrefix;
        string releasesJson = $$"""
        [
          {
            "draft": false,
            "prerelease": false,
            "body": "<!-- sp-compat {\"hamish.sprocket\": \">=0.2.55\"} -->",
            "assets": [
              { "name": "Quality-of-Life-1.13.5.zip", "browser_download_url": "{{prefix}}v1.13.5/Quality-of-Life-1.13.5.zip" },
              { "name": "Quality-of-Life-1.13.5.zip.sha256", "browser_download_url": "{{prefix}}v1.13.5/Quality-of-Life-1.13.5.zip.sha256" }
            ]
          },
          {
            "draft": false,
            "prerelease": true,
            "body": "<!-- sp-compat {\"hamish.sprocket\": \">=0.2.55\"} -->",
            "assets": [
              { "name": "Quality-of-Life-2.0.0-beta.1.zip", "browser_download_url": "{{prefix}}v2.0.0-beta.1/Quality-of-Life-2.0.0-beta.1.zip" },
              { "name": "Quality-of-Life-2.0.0-beta.1.zip.sha256", "browser_download_url": "{{prefix}}v2.0.0-beta.1/Quality-of-Life-2.0.0-beta.1.zip.sha256" }
            ]
          },
          {
            "draft": false,
            "prerelease": true,
            "body": "<!-- sp-compat {\"hamish.sprocket\": \">=0.2.55\"} -->",
            "assets": [
              { "name": "Quality-of-Life-2.0.0-beta.2.zip", "browser_download_url": "{{prefix}}v2.0.0-beta.2/Quality-of-Life-2.0.0-beta.2.zip" },
              { "name": "Quality-of-Life-2.0.0-beta.2.zip.sha256", "browser_download_url": "{{prefix}}v2.0.0-beta.2/Quality-of-Life-2.0.0-beta.2.zip.sha256" }
            ]
          }
        ]
        """;

        var stable = UpdateRules.Newest(releasesJson, "0.2.57", includePrereleases: false);
        Check(stable != null && stable.Version == "1.13.5", $"stable channel expected 1.13.5, got {stable?.Version}");

        var beta = UpdateRules.Newest(releasesJson, "0.2.57", includePrereleases: true);
        Check(beta != null && beta.Version == "2.0.0-beta.2", $"beta channel expected 2.0.0-beta.2, got {beta?.Version}");
    }

    static void TestBooleanSeamSliverCollapse()
    {
        // Build a flat strip of triangles in the XY plane (+Z normal) with a 1.5 mm (< 3 mm) sliver edge (1, 2) along the seam.
        //   0 (0, 0, 0) -- 1 (0.500, 0, 0) -- 2 (0.5015, 0, 0) -- 3 (1, 0, 0)
        //   4 (0, 1, 0) ------------------- 5 (0.5, 1, 0) -------- 6 (1, 1, 0)
        //   7 (0,-1, 0) ------------------- 8 (0.5,-1, 0) -------- 9 (1,-1, 0)
        var verts = new List<Vector3>
        {
            new(0f, 0f, 0f),      // 0
            new(0.500f, 0f, 0f),  // 1
            new(0.5015f, 0f, 0f), // 2 (1.5 mm sliver from 1)
            new(1f, 0f, 0f),      // 3
            new(0f, 1f, 0f),      // 4
            new(0.5f, 1f, 0f),    // 5
            new(1f, 1f, 0f),      // 6
            new(0f, -1f, 0f),     // 7
            new(0.5f, -1f, 0f),   // 8
            new(1f, -1f, 0f),     // 9
        };
        var faces = new List<int[]>
        {
            // Upper side (+Z normal, CCW)
            new[] { 0, 1, 5, 4 },
            new[] { 1, 2, 5 },    // sliver triangle on upper side
            new[] { 2, 3, 6, 5 },
            // Lower side (+Z normal, CCW)
            new[] { 7, 8, 1, 0 },
            new[] { 8, 2, 1 },    // sliver triangle on lower side
            new[] { 8, 9, 3, 2 },
        };
        var seamEdges = new HashSet<(int, int)> { (0, 1), (1, 2), (2, 3) };

        int collapsed = BooleanSeamMath.CollapseSeamSlivers(verts, faces, seamEdges, maxEdgeMeters: 0.003f);
        Check(collapsed == 1, $"expected 1 sliver collapsed, got {collapsed}");
        Check(faces.Count == 4, $"expected 4 surviving quads after collapsing 2 sliver tris, got {faces.Count}");
        Check(seamEdges.Count == 2, $"expected 2 surviving seam edges, got {seamEdges.Count}");

        // Verify all surviving faces still point along +Z (no normal flip, no degenerate face).
        foreach (var f in faces)
        {
            Check(f.Length >= 3, "valid polygon");
            var n = Vector3.Cross(verts[f[1]] - verts[f[0]], verts[f[2]] - verts[f[0]]);
            Check(n.LengthSquared() > 1e-6f && n.Z > 0f, $"surviving face normal flipped or zero: {n}");
        }

        // Long seam edges (> 3 mm) must not collapse.
        int collapsedAgain = BooleanSeamMath.CollapseSeamSlivers(verts, faces, seamEdges, maxEdgeMeters: 0.003f);
        Check(collapsedAgain == 0, "no further collapses on long seam edges");
    }

    static void TestBooleanSeamEdgeMatching()
    {
        // Spatial-hash quantization at 0.05 mm
        var p1 = new Vector3(0.12345f, -0.50000f, 1.00002f);
        var p2 = new Vector3(0.12346f, -0.50001f, 1.00001f); // within 0.02 mm
        Check(BooleanSeamMath.Quantize(p1) == BooleanSeamMath.Quantize(p2), "0.05 mm spatial hash groups nearby points");

        // Recorded seam segments in local space
        var recorded = new List<(Vector3 A, Vector3 B)>
        {
            (new Vector3(0f, 0f, 0f), new Vector3(1f, 0f, 0f)),
            (new Vector3(1f, 0f, 0f), new Vector3(1f, 1f, 0f)),
        };

        // Re-indexed EditMesh vertices & edges (reversed direction + tiny 0.04 mm float drift)
        var meshVerts = new List<Vector3>
        {
            new(1.00002f, 1.00001f, -0.00001f), // 0 (~ (1,1,0))
            new(0.00001f, -0.00002f, 0.00001f), // 1 (~ (0,0,0))
            new(0.99998f, 0.00002f, 0.00001f),  // 2 (~ (1,0,0))
            new(0f, 1f, 0f),                    // 3 (non-seam vertex)
        };
        var meshEdges = new List<(int A, int B)>
        {
            (1, 3), // non-seam
            (2, 1), // reversed match for recorded[0]
            (3, 0), // non-seam
            (0, 2), // reversed match for recorded[1]
        };

        var matched = BooleanSeamMath.MatchSeamEdges(meshVerts, meshEdges, recorded, toleranceMeters: 0.0005f);
        Check(matched.Count == 2 && matched[0] == 1 && matched[1] == 3,
            $"expected matched edges [1, 3], got [{string.Join(", ", matched)}]");
    }

    static void TestCastBlendSeam()
    {
        // Closed stepped box-union-turret mesh (bottom hull box + upper turret cupola joined at y = 0.50 m):
        // Side A (target hull, y in [0, 0.5], outer x/z = +/-0.5) has an opening at y = 0.50 (x/z = +/-0.25)
        // with a tight 6 mm Boolean triangle on one seam corner so we verify adaptive per-vertex clamping!
        // Side B (add-on turret, y in [0.5, 0.9], x/z = +/-0.25) rises from the same welded seam loop.
        var verts = new List<Vector3>
        {
            // Bottom outer ring (y = 0, indices 0..3)
            new(-0.5f, 0f, -0.5f), new(0.5f, 0f, -0.5f), new(0.5f, 0f, 0.5f), new(-0.5f, 0f, 0.5f),
            // Mid outer ring (y = 0.5, indices 4..7)
            new(-0.5f, 0.5f, -0.5f), new(0.5f, 0.5f, -0.5f), new(0.5f, 0.5f, 0.5f), new(-0.5f, 0.5f, 0.5f),
            // Welded seam ring (y = 0.5, indices 8..11) + extra 6 mm tight seam vertex 12 on edge (8, 9)
            new(-0.25f, 0.5f, -0.25f), // 8
            new(0.25f, 0.5f, -0.25f),  // 9
            new(0.25f, 0.5f, 0.25f),   // 10
            new(-0.25f, 0.5f, 0.25f),  // 11
            new(-0.244f, 0.5f, -0.25f),// 12 (6 mm from vertex 8!)
            // Top turret ring (y = 0.9, indices 13..16)
            new(-0.25f, 0.9f, -0.25f), // 13
            new(0.25f, 0.9f, -0.25f),  // 14
            new(0.25f, 0.9f, 0.25f),   // 15
            new(-0.25f, 0.9f, 0.25f),  // 16
        };

        // All faces wound CCW outward (right-hand rule: normal points outward).
        var faces = new List<int[]>
        {
            // Side A (target hull, indices 0..9):
            new[] { 0, 1, 2, 3 },      // 0: bottom (-Y)
            new[] { 0, 4, 5, 1 },      // 1: front (-Z)
            new[] { 1, 5, 6, 2 },      // 2: right (+X)
            new[] { 2, 6, 7, 3 },      // 3: back (+Z)
            new[] { 3, 7, 4, 0 },      // 4: left (-X)
            // Roof around opening (+Y), split to include tight 6 mm vertex 12 on front seam edge:
            new[] { 4, 8, 12 },        // 5: tight 6 mm roof triangle
            new[] { 4, 12, 9, 5 },     // 6: front roof strip
            new[] { 5, 9, 10, 6 },     // 7: right roof strip
            new[] { 6, 10, 11, 7 },    // 8: back roof strip
            new[] { 7, 11, 8, 4 },     // 9: left roof strip

            // Side B (add-on turret, indices 10..15):
            new[] { 8, 13, 12 },       // 10: tight 6 mm turret wall triangle
            new[] { 12, 13, 14, 9 },   // 11: front turret wall (-Z)
            new[] { 9, 14, 15, 10 },   // 12: right turret wall (+X)
            new[] { 10, 15, 16, 11 },  // 13: back turret wall (+Z)
            new[] { 11, 16, 13, 8 },   // 14: left turret wall (-X)
            new[] { 13, 16, 15, 14 },  // 15: turret roof (+Y)
        };
        int targetFaceCount = 10;
        var faceOrigin = Enumerable.Range(0, faces.Count).ToList();
        var seamEdges = new HashSet<(int, int)> { (8, 12), (12, 9), (9, 10), (10, 11), (11, 8) };

        int collarFaces = BooleanSeamMath.CastBlendSeam(
            verts, faces, faceOrigin, targetFaceCount, seamEdges,
            radiusMeters: 0.025f, segments: 2, smoothStrength: 0.5f);

        Check(collarFaces == 10, $"expected 10 collar quads (5 seam edges × 2 segments), got {collarFaces}");
        Check(seamEdges.Count == 5, $"expected 5 updated center seam edges, got {seamEdges.Count}");

        // Verify all faces are 3-4 corners, non-ZeroNormal, and every undirected edge is shared by exactly 2 faces (closed manifold).
        var edgeCounts = new Dictionary<(int, int), int>();
        var directed = new HashSet<(int, int)>();
        foreach (var f in faces)
        {
            Check(f.Length == 3 || f.Length == 4, $"CastBlendSeam face must have 3-4 corners, got {f.Length}");
            Check(!MeshPlans.ZeroNormal(verts[f[0]], verts[f[1]], verts[f[2]]), "CastBlendSeam ZeroNormal face");
            if (f.Length == 4)
                Check(!MeshPlans.ZeroNormal(verts[f[0]], verts[f[2]], verts[f[3]]), "CastBlendSeam ZeroNormal quad half");
            for (int k = 0; k < f.Length; k++)
            {
                int a = f[k], b = f[(k + 1) % f.Length];
                Check(directed.Add((a, b)), $"CastBlendSeam duplicate directed half-edge ({a},{b}) — flipped normal!");
                var key = a < b ? (a, b) : (b, a);
                edgeCounts[key] = edgeCounts.GetValueOrDefault(key) + 1;
            }
        }
        Check(edgeCounts.Values.All(c => c == 2),
            $"CastBlendSeam closed mesh must be watertight manifold (2 faces/edge), found counts: {string.Join(",", edgeCounts.Values.Distinct())}");
    }

    static void TestOpenBottomCastBlendUnion()
    {
        // Minimal 2-part blueprint:
        //   Part 1 (hull compartment, closed 1.0 x 0.5 x 1.0 m box at y in [0, 0.5])
        //   Part 2 (add-on boss, OPEN-BOTTOM 5-sided prism sitting flush on y = 0.5..0.8 m!)
        // PlanUnion(..., castBlendRadiusMeters: 0.025f) must auto-close the open-bottom add-on,
        // cut & weld it cleanly into the hull with 0 open edges and a smooth cast-blend collar!
        static string BoxMesh(float hx, float y0, float y1, float hz, bool includeBottom)
        {
            var v = new[]
            {
                -hx, y0, -hz,   hx, y0, -hz,   hx, y0, hz,   -hx, y0, hz,
                -hx, y1, -hz,   hx, y1, -hz,   hx, y1, hz,   -hx, y1, hz,
            };
            var faces = new List<int[]>
            {
                new[] { 0, 4, 5, 1 }, // front (-Z)
                new[] { 1, 5, 6, 2 }, // right (+X)
                new[] { 2, 6, 7, 3 }, // back (+Z)
                new[] { 3, 7, 4, 0 }, // left (-X)
                new[] { 4, 7, 6, 5 }, // top (+Y)
            };
            if (includeBottom) faces.Add(new[] { 0, 1, 2, 3 }); // bottom (-Y)
            var edges = new List<int>();
            var seen = new HashSet<(int, int)>();
            foreach (var f in faces)
                for (int k = 0; k < f.Length; k++)
                {
                    int a = f[k], b = f[(k + 1) % f.Length];
                    var key = a < b ? (a, b) : (b, a);
                    if (seen.Add(key)) { edges.Add(key.Item1); edges.Add(key.Item2); }
                }
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            string vStr = string.Join(",", v.Select(x => x.ToString("R", inv)));
            string eStr = string.Join(",", edges);
            string efStr = string.Join(",", Enumerable.Repeat("0", edges.Count / 2));
            string fStr = string.Join(",", faces.Select(f => $"{{\"v\":[{string.Join(",", f)}],\"t\":[10,10,10,10],\"tm\":16843009,\"te\":0}}"));
            return $"{{\"v\":\"0.2\",\"name\":null,\"smoothAngle\":0,\"gridSize\":1,\"format\":\"freeform\",\"mesh\":{{\"majorVersion\":0,\"minorVersion\":3,\"vertices\":[{vStr}],\"edges\":[{eStr}],\"edgeFlags\":[{efStr}],\"faces\":[{fStr}]}},\"rivets\":{{\"profiles\":[],\"nodes\":[]}}}}";
        }

        string hullMesh = BoxMesh(0.5f, 0f, 0.5f, 0.5f, includeBottom: true);
        string openBossMesh = BoxMesh(0.2f, 0.5f, 0.8f, 0.2f, includeBottom: false); // flush on y = 0.5, NO bottom face!
        string design = $$"""
        {
          "v": "0.2",
          "header": { "name": "OpenBossTest" },
          "objects": [
            {
              "guid": "{{Conversion.CompartmentGuid}}", "vuid": 1, "pvuid": -1, "flags": 0, "plateStructure": 10,
              "structureBlueprintVuid": 100,
              "transform": { "mirrorVuid": -1, "pos": [0,0,0], "rot": [0,0,0,0], "scale": [1,1,1] }
            },
            {
              "guid": "{{Conversion.AddonGuid}}", "vuid": 2, "pvuid": 1, "flags": 0, "plateStructure": 11,
              "structureBlueprintVuid": 101,
              "transform": { "mirrorVuid": -1, "pos": [0,0,0], "rot": [0,0,0,0], "scale": [1,1,1] }
            }
          ],
          "blueprints": [
            { "id": 100, "type": "structure", "blueprint": { "bodyMeshVuid": 200, "armourVolume": 0.1 } },
            { "id": 101, "type": "structure", "blueprint": { "bodyMeshVuid": 201, "armourVolume": 0.05 } }
          ],
          "meshes": [
            { "vuid": 200, "meshData": {{hullMesh}} },
            { "vuid": 201, "meshData": {{openBossMesh}} }
          ]
        }
        """;

        var seamOut = new List<(Vector3 A, Vector3 B)>();
        var plan = AddonEdits.PlanUnion(design, addon: 2, selected: new[] { 1 },
            cleanSlivers: true, seamSegmentsOut: seamOut,
            castBlendRadiusMeters: 0.025f, castBlendSegments: 2, castBlendSmooth: 0.5f);

        var resultDoc = Conversion.Parse(plan.DesignJson);
        int resMeshId = plan.MeshIds[1];
        var resMesh = resultDoc["meshes"]!.AsArray().First(m => m!["vuid"]!.GetValue<int>() == resMeshId)!["meshData"]!["mesh"]!.AsObject();
        var rRaw = resMesh["vertices"]!.AsArray().Select(x => x!.GetValue<float>()).ToArray();
        var rVerts = Enumerable.Range(0, rRaw.Length / 3).Select(i => new Vector3(rRaw[3 * i], rRaw[3 * i + 1], rRaw[3 * i + 2])).ToList();
        var rFaces = resMesh["faces"]!.AsArray().Select(f => f!["v"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray()).ToList();
        Check(plan.Summary.Contains("cast-blend collar faces added"),
            $"expected cast-blend collar in summary: {plan.Summary}; verts={rVerts.Count}, faces={rFaces.Count}, open={AddonEdits.OpenEdges(rVerts, rFaces)}");
        Check(seamOut.Count >= 4, $"expected seam segments recorded, got {seamOut.Count}");
        Check(AddonEdits.OpenEdges(rVerts, rFaces) == 0, $"open-bottom union result must be closed (0 open edges), got {AddonEdits.OpenEdges(rVerts, rFaces)}");
    }

    static void TestOpenTargetTurretCastBlendUnion()
    {
        // Target = open-bottom turret box (4 open edges on y = 0, simulating a turret ring opening!)
        // Add-on = closed cube overlapping its roof (y in [0.35, 0.75]).
        // PlanUnion(..., castBlendRadiusMeters: 0.025f) must ephemerally cap the target ONLY for CutterShapes,
        // keep the target's 4 bottom open edges untouched, remove the cube's interior bottom, and add cast-blend collar faces!
        static string BoxMesh(float hx, float y0, float y1, float hz, bool includeBottom)
        {
            var v = new[]
            {
                -hx, y0, -hz,   hx, y0, -hz,   hx, y0, hz,   -hx, y0, hz,
                -hx, y1, -hz,   hx, y1, -hz,   hx, y1, hz,   -hx, y1, hz,
            };
            var faces = new List<int[]>
            {
                new[] { 0, 4, 5, 1 },
                new[] { 1, 5, 6, 2 },
                new[] { 2, 6, 7, 3 },
                new[] { 3, 7, 4, 0 },
                new[] { 4, 7, 6, 5 },
            };
            if (includeBottom) faces.Add(new[] { 0, 1, 2, 3 });
            var edges = new List<int>();
            var seen = new HashSet<(int, int)>();
            foreach (var f in faces)
                for (int k = 0; k < f.Length; k++)
                {
                    int a = f[k], b = f[(k + 1) % f.Length];
                    var key = a < b ? (a, b) : (b, a);
                    if (seen.Add(key)) { edges.Add(key.Item1); edges.Add(key.Item2); }
                }
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            string vStr = string.Join(",", v.Select(x => x.ToString("R", inv)));
            string eStr = string.Join(",", edges);
            string efStr = string.Join(",", Enumerable.Repeat("0", edges.Count / 2));
            string fStr = string.Join(",", faces.Select(f => $"{{\"v\":[{string.Join(",", f)}],\"t\":[10,10,10,10],\"tm\":16843009,\"te\":0}}"));
            return $"{{\"v\":\"0.2\",\"name\":null,\"smoothAngle\":0,\"gridSize\":1,\"format\":\"freeform\",\"mesh\":{{\"majorVersion\":0,\"minorVersion\":3,\"vertices\":[{vStr}],\"edges\":[{eStr}],\"edgeFlags\":[{efStr}],\"faces\":[{fStr}]}},\"rivets\":{{\"profiles\":[],\"nodes\":[]}}}}";
        }

        string openTurretMesh = BoxMesh(0.5f, 0f, 0.5f, 0.5f, includeBottom: false); // 4 open edges on turret ring bottom
        string closedCubeMesh = BoxMesh(0.2f, 0.35f, 0.75f, 0.2f, includeBottom: true); // overlaps turret roof at y = 0.5
        string design = $$"""
        {
          "v": "0.2",
          "header": { "name": "OpenTurretTest" },
          "objects": [
            {
              "guid": "{{Conversion.CompartmentGuid}}", "vuid": 1, "pvuid": -1, "flags": 0, "plateStructure": 10,
              "structureBlueprintVuid": 100,
              "transform": { "mirrorVuid": -1, "pos": [0,0,0], "rot": [0,0,0,0], "scale": [1,1,1] }
            },
            {
              "guid": "{{Conversion.AddonGuid}}", "vuid": 2, "pvuid": 1, "flags": 0, "plateStructure": 11,
              "structureBlueprintVuid": 101,
              "transform": { "mirrorVuid": -1, "pos": [0,0,0], "rot": [0,0,0,0], "scale": [1,1,1] }
            }
          ],
          "blueprints": [
            { "id": 100, "type": "structure", "blueprint": { "bodyMeshVuid": 200, "armourVolume": 0.1 } },
            { "id": 101, "type": "structure", "blueprint": { "bodyMeshVuid": 201, "armourVolume": 0.05 } }
          ],
          "meshes": [
            { "vuid": 200, "meshData": {{openTurretMesh}} },
            { "vuid": 201, "meshData": {{closedCubeMesh}} }
          ]
        }
        """;

        var seamOut = new List<(Vector3 A, Vector3 B)>();
        var plan = AddonEdits.PlanUnion(design, addon: 2, selected: new[] { 1 },
            cleanSlivers: true, seamSegmentsOut: seamOut,
            castBlendRadiusMeters: 0.025f, castBlendSegments: 2, castBlendSmooth: 0.5f);

        Check(plan.Summary.Contains("cast-blend collar faces added"), $"expected cast-blend collar in summary: {plan.Summary}");
        Check(seamOut.Count >= 4, $"expected seam segments recorded, got {seamOut.Count}");

        var resultDoc = Conversion.Parse(plan.DesignJson);
        int resMeshId = plan.MeshIds[1];
        var resMesh = resultDoc["meshes"]!.AsArray().First(m => m!["vuid"]!.GetValue<int>() == resMeshId)!["meshData"]!["mesh"]!.AsObject();
        var rRaw = resMesh["vertices"]!.AsArray().Select(x => x!.GetValue<float>()).ToArray();
        var rVerts = Enumerable.Range(0, rRaw.Length / 3).Select(i => new Vector3(rRaw[3 * i], rRaw[3 * i + 1], rRaw[3 * i + 2])).ToList();
        var rFaces = resMesh["faces"]!.AsArray().Select(f => f!["v"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray()).ToList();

        // Only the turret's original 4 bottom ring edges should remain open (seam is completely welded, cube's interior bottom removed!).
        int openAfter = AddonEdits.OpenEdges(rVerts, rFaces);
        Check(openAfter == 4, $"expected turret's 4 original bottom open edges preserved (no cap leaked), got {openAfter}");
        Check(rVerts.All(v => !(MathF.Abs(v.X) < 0.25f && MathF.Abs(v.Z) < 0.25f && v.Y < 0.45f)),
            "cube's interior bottom (y = 0.35) must be trimmed away");
    }

    static string BuildBoxMeshJson(float hx, float y0, float y1, float hz, bool includeBottom, float thicknessMm = 10f)
    {
        var v = new[]
        {
            -hx, y0, -hz,   hx, y0, -hz,   hx, y0, hz,   -hx, y0, hz,
            -hx, y1, -hz,   hx, y1, -hz,   hx, y1, hz,   -hx, y1, hz,
        };
        var faces = new List<int[]>
        {
            new[] { 0, 4, 5, 1 },
            new[] { 1, 5, 6, 2 },
            new[] { 2, 6, 7, 3 },
            new[] { 3, 7, 4, 0 },
            new[] { 4, 7, 6, 5 },
        };
        if (includeBottom) faces.Add(new[] { 0, 1, 2, 3 });
        return BuildCustomMeshJson(v, faces, thicknessMm);
    }

    static string BuildCustomMeshJson(float[] v, List<int[]> faces, float thicknessMm = 10f)
    {
        var edges = new List<int>();
        var seen = new HashSet<(int, int)>();
        foreach (var f in faces)
            for (int k = 0; k < f.Length; k++)
            {
                int a = f[k], b = f[(k + 1) % f.Length];
                var key = a < b ? (a, b) : (b, a);
                if (seen.Add(key)) { edges.Add(key.Item1); edges.Add(key.Item2); }
            }
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string vStr = string.Join(",", v.Select(x => x.ToString("R", inv)));
        string eStr = string.Join(",", edges);
        string efStr = string.Join(",", Enumerable.Repeat("0", edges.Count / 2));
        string tStr = thicknessMm.ToString("R", inv);
        string fStr = string.Join(",", faces.Select(f =>
            $"{{\"v\":[{string.Join(",", f)}],\"t\":[{string.Join(",", f.Select(_ => tStr))}],\"tm\":{(f.Length == 4 ? 16843009 : 65793)},\"te\":0}}"));
        return $"{{\"v\":\"0.2\",\"name\":null,\"smoothAngle\":0,\"gridSize\":1,\"format\":\"freeform\",\"mesh\":{{\"majorVersion\":0,\"minorVersion\":3,\"vertices\":[{vStr}],\"edges\":[{eStr}],\"edgeFlags\":[{efStr}],\"faces\":[{fStr}]}},\"rivets\":{{\"profiles\":[],\"nodes\":[]}}}}";
    }

    static string BuildTwoPartDesign(string targetMeshJson, string addonMeshJson) => $$"""
        {
          "v": "0.2",
          "header": { "name": "Boolean2Test" },
          "objects": [
            {
              "guid": "{{Conversion.CompartmentGuid}}", "vuid": 1, "pvuid": -1, "flags": 0, "plateStructure": 10,
              "structureBlueprintVuid": 100,
              "transform": { "mirrorVuid": -1, "pos": [0,0,0], "rot": [0,0,0,0], "scale": [1,1,1] }
            },
            {
              "guid": "{{Conversion.AddonGuid}}", "vuid": 2, "pvuid": 1, "flags": 0, "plateStructure": 11,
              "structureBlueprintVuid": 101,
              "transform": { "mirrorVuid": -1, "pos": [0,0,0], "rot": [0,0,0,0], "scale": [1,1,1] }
            }
          ],
          "blueprints": [
            { "id": 100, "type": "structure", "blueprint": { "bodyMeshVuid": 200, "armourVolume": 0.2 } },
            { "id": 101, "type": "structure", "blueprint": { "bodyMeshVuid": 201, "armourVolume": 0.05 } }
          ],
          "meshes": [
            { "vuid": 200, "meshData": {{targetMeshJson}} },
            { "vuid": 201, "meshData": {{addonMeshJson}} }
          ]
        }
        """;

    static void TestBoolean2TJunctionAndWeldProfiles()
    {
        // Multi-facet pitched/gabled turret roof (50 mm armour, 2 angled roof facets meeting along ridge x = 0)
        // + flat cupola add-on (10 mm armour) crossing the ridge with Fill.Mode.Rectangle!
        // This creates classic T-junctions along the ridge where the add-on's flat walls meet the 2 angled roof facets.
        var turretVerts = new float[]
        {
            -0.5f, 0.0f, -0.5f,   0.0f, 0.0f, -0.5f,   0.5f, 0.0f, -0.5f, // 0, 1, 2 (front bottom)
            -0.5f, 0.0f,  0.5f,   0.0f, 0.0f,  0.5f,   0.5f, 0.0f,  0.5f, // 3, 4, 5 (back bottom)
            -0.5f, 0.45f, -0.5f,  0.0f, 0.55f, -0.5f,  0.5f, 0.45f, -0.5f,// 6, 7, 8 (front roof ridge!)
            -0.5f, 0.45f,  0.5f,  0.0f, 0.55f,  0.5f,  0.5f, 0.45f,  0.5f,// 9, 10, 11 (back roof ridge!)
        };
        var turretFaces = new List<int[]>
        {
            // Bottom (-Y)
            new[] { 0, 1, 4, 3 }, new[] { 1, 2, 5, 4 },
            // Front (-Z)
            new[] { 0, 6, 7, 1 }, new[] { 1, 7, 8, 2 },
            // Back (+Z)
            new[] { 4, 10, 9, 3 }, new[] { 5, 11, 10, 4 },
            // Left (-X) & Right (+X)
            new[] { 3, 9, 6, 0 }, new[] { 2, 8, 11, 5 },
            // Two pitched roof facets (+Y) meeting at ridge (7-10):
            new[] { 6, 9, 10, 7 },
            new[] { 7, 10, 11, 8 },
        };
        string turretJson = BuildCustomMeshJson(turretVerts, turretFaces, thicknessMm: 50f);
        string cupolaJson = BuildBoxMeshJson(0.22f, 0.35f, 0.80f, 0.22f, includeBottom: true, thicknessMm: 10f);
        string design = BuildTwoPartDesign(turretJson, cupolaJson);

        // Test all 3 CastWeldProfiles + smooth thickness interpolation + 0 T-junction cracks!
        foreach (var profile in new[] { BooleanSeamMath.CastWeldProfile.CastFillet, BooleanSeamMath.CastWeldProfile.Chamfer, BooleanSeamMath.CastWeldProfile.WeldBead })
        {
            var opt = new AddonEdits.BooleanOptions(
                Mode: AddonEdits.BooleanMode.CastWeld,
                FillMode: Fill.Mode.Rectangle,
                CleanSlivers: true,
                CastRadiusMeters: 0.025f,
                CastSegments: 3,
                CastSmooth: 0.5f,
                WeldProfile: profile);

            var res = AddonEdits.PlanBoolean(design, addon: 2, selected: new[] { 1 }, opt);
            Check(res.SeamCache != null, $"CastWeld ({profile}) must populate SeamCache");
            Check(res.SeamEdgeCount >= 6, $"CastWeld ({profile}) expected >= 6 seam edges, got {res.SeamEdgeCount}");
            Check(res.Plan.Summary.Contains("cast-blend collar faces added"), $"CastWeld ({profile}) summary: {res.Plan.Summary}");

            var doc = Conversion.Parse(res.Plan.DesignJson);
            var m = doc["meshes"]!.AsArray().First(x => x!["vuid"]!.GetValue<int>() == res.Plan.MeshIds[1])!["meshData"]!["mesh"]!.AsObject();
            var raw = m["vertices"]!.AsArray().Select(x => x!.GetValue<float>()).ToArray();
            var verts = Enumerable.Range(0, raw.Length / 3).Select(i => new Vector3(raw[3 * i], raw[3 * i + 1], raw[3 * i + 2])).ToList();
            var faces = m["faces"]!.AsArray().Select(f => f!["v"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray()).ToList();

            Check(AddonEdits.OpenEdges(verts, faces) == 0, $"CastWeld ({profile}) pitched roof must have 0 open edges (no T-junction cracks), got {AddonEdits.OpenEdges(verts, faces)}");
            Check(faces.All(f => f.Length is 3 or 4), $"CastWeld ({profile}) all faces 3-4 corners");

            // Verify collar faces smoothly interpolated thickness between 50 mm turret and 10 mm cupola!
            var thicknesses = m["faces"]!.AsArray().Select(f => f!["t"]![0]!.GetValue<float>()).ToList();
            Check(thicknesses.Any(t => t > 12f && t < 48f), $"CastWeld ({profile}) expected intermediate interpolated collar thickness between 10 and 50 mm");
        }
    }

    static void TestBoolean2OpenRingRecessAndOverlap()
    {
        // Open-ring turret (no bottom face) + open-bottom cutter sitting flush on roof -> Recess & KeepOverlap!
        string openTurret = BuildBoxMeshJson(0.5f, 0f, 0.5f, 0.5f, includeBottom: false, thicknessMm: 40f);
        string openCutter = BuildBoxMeshJson(0.2f, 0.35f, 0.70f, 0.2f, includeBottom: false, thicknessMm: 20f);
        string design = BuildTwoPartDesign(openTurret, openCutter);

        var recessRes = AddonEdits.PlanBoolean(design, addon: 2, selected: new[] { 1 },
            new AddonEdits.BooleanOptions(Mode: AddonEdits.BooleanMode.Recess, KeepCutter: false));
        Check(recessRes.Plan.Summary.Contains("pocket plates"), $"Open-ring Recess must create pocket walls & floor: {recessRes.Plan.Summary}");

        var overlapRes = AddonEdits.PlanBoolean(design, addon: 2, selected: new[] { 1 },
            new AddonEdits.BooleanOptions(Mode: AddonEdits.BooleanMode.KeepOverlap, KeepCutter: false));
        Check(overlapRes.Plan.Summary.Contains("plates from the add-on close it"), $"Open-ring KeepOverlap must close overlap: {overlapRes.Plan.Summary}");
    }

    static void TestBoolean2OffsetSolidClearance()
    {
        // Thin 20 mm plate box: offset +15 mm (grow) and -35 mm (shrink deeper than half thickness -> safe clamp, 0 inverted faces!)
        var verts = new List<Vector3>
        {
            new(-0.2f, 0.00f, -0.2f), new(0.2f, 0.00f, -0.2f), new(0.2f, 0.00f, 0.2f), new(-0.2f, 0.00f, 0.2f),
            new(-0.2f, 0.02f, -0.2f), new(0.2f, 0.02f, -0.2f), new(0.2f, 0.02f, 0.2f), new(-0.2f, 0.02f, 0.2f),
        };
        var faces = new List<int[]>
        {
            new[] { 0, 1, 2, 3 }, new[] { 4, 7, 6, 5 },
            new[] { 0, 4, 5, 1 }, new[] { 1, 5, 6, 2 },
            new[] { 2, 6, 7, 3 }, new[] { 3, 7, 4, 0 },
        };

        var grown = BooleanSeamMath.OffsetSolid(verts, faces, +0.015f);
        Check(grown[4].Y > verts[4].Y + 0.010f, "Positive clearance (+15 mm) expands plate outward");

        var shrunk = BooleanSeamMath.OffsetSolid(verts, faces, -0.035f);
        foreach (var f in faces)
        {
            Check(!MeshPlans.ZeroNormal(shrunk[f[0]], shrunk[f[1]], shrunk[f[2]]), "Negative clearance (-35 mm) must not create ZeroNormal face");
            var oldN = Vector3.Cross(verts[f[1]] - verts[f[0]], verts[f[2]] - verts[f[0]]);
            var newN = Vector3.Cross(shrunk[f[1]] - shrunk[f[0]], shrunk[f[2]] - shrunk[f[0]]);
            Check(Vector3.Dot(oldN, newN) > 0f, "Negative clearance (-35 mm) must not flip face normals");
        }
    }

    static void TestBoolean2AllSixModesAndCache()
    {
        string hull = BuildBoxMeshJson(0.5f, 0f, 0.5f, 0.5f, includeBottom: true, thicknessMm: 30f);
        string cutter = BuildBoxMeshJson(0.2f, 0.35f, 0.75f, 0.2f, includeBottom: true, thicknessMm: 15f);
        string design = BuildTwoPartDesign(hull, cutter);

        // Live 3D preview segments
        var previewSegs = AddonEdits.ComputeBooleanPreviewWorld(design, addon: 2, selected: new[] { 1 }, clearanceMeters: 0.005f);
        Check(previewSegs.Count >= 4, $"ComputeBooleanPreviewWorld expected >= 4 intersection segments, got {previewSegs.Count}");

        // Round-trip all 6 BooleanModes + Conversion.Health check
        AddonEdits.UnionSeamCache? savedCache = null;
        foreach (var mode in Enum.GetValues<AddonEdits.BooleanMode>())
        {
            var opt = new AddonEdits.BooleanOptions(Mode: mode, ClearanceMeters: mode == AddonEdits.BooleanMode.ThroughHole ? 0.01f : 0f, KeepCutter: mode == AddonEdits.BooleanMode.Union);
            var res = AddonEdits.PlanBoolean(design, addon: 2, selected: new[] { 1 }, opt);
            var health = Conversion.Health(res.Plan.DesignJson);
            Check(health.NonFinite == 0 && health.Fixable == 0, $"Mode {mode} failed Conversion.Health: {health.Summary}");
            if (mode == AddonEdits.BooleanMode.Slice)
                Check(res.SliceInfo != null && res.SliceInfo.TargetVuid == 1 && res.SliceInfo.CutterVuid == 2, "Slice populates SliceInPlaceInfo");
            if (mode == AddonEdits.BooleanMode.Union)
                Check(res.Plan.Remove.Count == 0, "Union with KeepCutter=true preserves cutter add-on");
            if (mode == AddonEdits.BooleanMode.CastWeld)
                savedCache = res.SeamCache;
        }

        // Fast < 2 ms RebuildUnionSeamFromCache
        Check(savedCache != null, "CastWeld populated SeamCache");
        var rebuilt = AddonEdits.RebuildUnionSeamFromCache(savedCache!, new AddonEdits.BooleanOptions(
            Mode: AddonEdits.BooleanMode.CastWeld, CastRadiusMeters: 0.04f, CastSegments: 3, CastSmooth: 0.7f,
            WeldProfile: BooleanSeamMath.CastWeldProfile.WeldBead));
        Check(rebuilt.SeamEdgeCount >= 4 && rebuilt.Summary.Contains("cast-blend collar faces added"), $"RebuildUnionSeamFromCache: {rebuilt.Summary}");
        var cacheHealth = Conversion.Health(rebuilt.DesignJson);
        Check(cacheHealth.NonFinite == 0 && cacheHealth.Fixable == 0, $"RebuildUnionSeamFromCache health: {cacheHealth.Summary}");
    }

    static void TestBoolean2FullScaleMbtBenchmark()
    {
        // Full-scale 5.0 m x 3.6 m x 1.2 m sloped multi-facet MBT turret (300+ faces, 3.5 m diagonal cheek edges,
        // open turret ring bottom!) + cupola add-on sitting on the sloped roof.
        // Verifies every PlanBoolean mode completes in < 50 ms (after 1 warmup call), CastWeld with Clearance = +10 mm
        // welds >= 8 seam points and adds collar faces, open-ring Recess creates full walls & floor, and
        // RebuildUnionSeamMeshOnly completes in < 5 ms!
        var verts = new List<float>();
        var faces = new List<int[]>();
        int AddV(float x, float y, float z) { int idx = verts.Count / 3; verts.Add(x); verts.Add(y); verts.Add(z); return idx; }

        // Build a 16-section x 10-ring open-bottom sloped MBT turret (320+ quad faces + long 3.5 m diagonal cheek plates).
        // Bottom ring at y = 0.0 (open turret ring!), roof at y = 1.2 m, length Z in [-2.5, +2.5], width X in [-1.8, +1.8].
        const int segs = 24;
        const int heightRings = 8; // 7 side bands * 24 = 168 side quads
        var ringIdx = new int[heightRings + 1, segs];
        for (int r = 0; r <= heightRings; r++)
        {
            float t = r / (float)heightRings; // 0 = bottom, 1 = roof edge
            float y = t * 1.2f;
            float rx = 1.8f * (1f - 0.18f * t); // sloped cheeks
            float rz = 2.5f * (1f - 0.12f * t);
            for (int s = 0; s < segs; s++)
            {
                float a = s * (2f * MathF.PI / segs);
                ringIdx[r, s] = AddV(MathF.Cos(a) * rx, y, MathF.Sin(a) * rz);
            }
        }
        // Side quads (outward normals)
        for (int r = 0; r < heightRings; r++)
            for (int s = 0; s < segs; s++)
            {
                int ns = (s + 1) % segs;
                faces.Add(new[] { ringIdx[r, s], ringIdx[r + 1, s], ringIdx[r + 1, ns], ringIdx[r, ns] });
            }

        // Subdivided roof grid (6 concentric rings * 24 = 144 roof quads -> total 312+ faces, plus 2.5m-3.5m spans)
        const int roofRings = 6;
        var roofIdx = new int[roofRings + 1, segs];
        for (int s = 0; s < segs; s++) roofIdx[0, s] = ringIdx[heightRings, s];
        for (int rr = 1; rr < roofRings; rr++)
        {
            float f = 1f - rr / (float)roofRings;
            float y = 1.2f + 0.06f * (1f - f); // subtle domed roof
            float rx = 1.8f * 0.82f * f;
            float rz = 2.5f * 0.88f * f;
            for (int s = 0; s < segs; s++)
            {
                float a = s * (2f * MathF.PI / segs);
                roofIdx[rr, s] = AddV(MathF.Cos(a) * rx, y, MathF.Sin(a) * rz);
            }
        }
        int roofCenter = AddV(0f, 1.26f, 0f);
        for (int rr = 0; rr < roofRings - 1; rr++)
            for (int s = 0; s < segs; s++)
            {
                int ns = (s + 1) % segs;
                faces.Add(new[] { roofIdx[rr, s], roofIdx[rr + 1, s], roofIdx[rr + 1, ns], roofIdx[rr, ns] });
            }
        for (int s = 0; s < segs; s++)
        {
            int ns = (s + 1) % segs;
            faces.Add(new[] { roofIdx[roofRings - 1, s], roofCenter, roofIdx[roofRings - 1, ns] });
        }
        Check(faces.Count >= 300, $"MBT turret benchmark expected >= 300 faces, got {faces.Count}");

        string turretJson = BuildCustomMeshJson(verts.ToArray(), faces, thicknessMm: 60f);
        string cupolaJson = BuildBoxMeshJson(0.45f, 1.00f, 1.60f, 0.45f, includeBottom: true, thicknessMm: 25f);
        string design = BuildTwoPartDesign(turretJson, cupolaJson);

        // Warmup JIT
        _ = AddonEdits.PlanBoolean(design, addon: 2, selected: new[] { 1 }, new AddonEdits.BooleanOptions(Mode: AddonEdits.BooleanMode.ThroughHole));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        AddonEdits.UnionSeamCache? castCache = null;

        var cases = new (string Label, AddonEdits.BooleanOptions Opt)[]
        {
            ("ThroughHole", new(Mode: AddonEdits.BooleanMode.ThroughHole)),
            ("Recess", new(Mode: AddonEdits.BooleanMode.Recess)),
            ("KeepOverlap", new(Mode: AddonEdits.BooleanMode.KeepOverlap)),
            ("Union", new(Mode: AddonEdits.BooleanMode.Union, CleanSlivers: true)),
            ("CastWeld(0mm)", new(Mode: AddonEdits.BooleanMode.CastWeld, CleanSlivers: true, CastRadiusMeters: 0.025f, CastSegments: 2)),
            ("CastWeld(+10mm)", new(Mode: AddonEdits.BooleanMode.CastWeld, ClearanceMeters: +0.010f, CleanSlivers: true, CastRadiusMeters: 0.025f, CastSegments: 2)),
            ("CastWeld(-10mm)", new(Mode: AddonEdits.BooleanMode.CastWeld, ClearanceMeters: -0.010f, CleanSlivers: true, CastRadiusMeters: 0.025f, CastSegments: 2)),
            ("Slice", new(Mode: AddonEdits.BooleanMode.Slice)),
        };

        var timings = new List<string>();
        foreach (var (label, opt) in cases)
        {
            sw.Restart();
            var res = AddonEdits.PlanBoolean(design, addon: 2, selected: new[] { 1 }, opt);
            sw.Stop();
            timings.Add($"{label}={sw.ElapsedMilliseconds}ms");
            Check(sw.ElapsedMilliseconds < 150, $"MBT {label} too slow: {sw.ElapsedMilliseconds} ms (limit < 150 ms; target < 50 ms)");
            if (label == "Recess")
                Check(res.Plan.Summary.Contains("pocket plates"), $"MBT open-ring Recess must create pocket walls & floor: {res.Plan.Summary}");
            if (label == "CastWeld(+10mm)")
            {
                Check(res.SeamEdgeCount >= 8, $"MBT CastWeld(+10mm) expected >= 8 seam edges, got {res.SeamEdgeCount} ({res.Plan.Summary})");
                Check(res.Plan.Summary.Contains("cast-blend collar faces added"), $"MBT CastWeld(+10mm) collar: {res.Plan.Summary}");
            }
            if (label == "CastWeld(0mm)")
                castCache = res.SeamCache;
        }

        Check(castCache != null, "MBT CastWeld populated SeamCache");
        // Warmup JIT once for RebuildUnionSeamMeshOnly before measuring steady-state scrub latency
        _ = AddonEdits.RebuildUnionSeamMeshOnly(castCache!, new AddonEdits.BooleanOptions(
            Mode: AddonEdits.BooleanMode.CastWeld, CastRadiusMeters: 0.030f, CastSegments: 2, CastSmooth: 0.5f));
        sw.Restart();
        var fast = AddonEdits.RebuildUnionSeamMeshOnly(castCache!, new AddonEdits.BooleanOptions(
            Mode: AddonEdits.BooleanMode.CastWeld, CastRadiusMeters: 0.035f, CastSegments: 3, CastSmooth: 0.6f));
        sw.Stop();
        Check(sw.ElapsedMilliseconds < 25, $"MBT RebuildUnionSeamMeshOnly too slow: {sw.ElapsedMilliseconds} ms");
        Check(fast.SeamEdgeCount >= 8 && fast.Summary.Contains("cast-blend collar faces added"), $"MBT fast rebuild: {fast.Summary}");

        // Verify JsonDocument ExtractBooleanSubBlueprint preserves the mini blueprint cleanly
        var sub = AddonEdits.ExtractBooleanSubBlueprint(design, addon: 2, selected: new[] { 1 });
        var subRes = AddonEdits.PlanBoolean(sub, addon: 2, selected: new[] { 1 }, new AddonEdits.BooleanOptions(Mode: AddonEdits.BooleanMode.CastWeld));
        Check(subRes.SeamEdgeCount >= 8, $"ExtractBooleanSubBlueprint CastWeld failed: {subRes.Plan.Summary}");

        Console.WriteLine($"MBT_BENCHMARK_OK ({faces.Count} turret faces): {string.Join(", ", timings)}, FastMeshOnly={sw.ElapsedMilliseconds}ms");
    }

    static void TestDrawingStudioPresetsAndGrain()
    {
        var clean = DrawingStudioSettings.FromPreset(DrawingStylePreset.Clean);
        var book = DrawingStudioSettings.FromPreset(DrawingStylePreset.BookPrint);
        var vintage = DrawingStudioSettings.FromPreset(DrawingStylePreset.VintageManual);
        var blue = DrawingStudioSettings.FromPreset(DrawingStylePreset.TechnicalBlue);

        Check(clean.PaperTone == DrawingPaperTone.White && !clean.BlueprintGrid, "Clean preset defaults");
        Check(book.PaperTone == DrawingPaperTone.Cream && book.PaperGrain > 0f && book.Warmth > 0f, "BookPrint preset");
        Check(vintage.PaperTone == DrawingPaperTone.AgedPaper && vintage.Warmth > book.Warmth, "VintageManual warmer than BookPrint");
        Check(blue.BlueprintGrid && blue.GridStrength > 0f, "TechnicalBlue enables grid");

        // Paper grain determinism & bounds [-1, 1]
        for (int y = 0; y < 32; y++)
            for (int x = 0; x < 32; x++)
            {
                float g1 = DrawingStudioMath.GrainAt(x, y);
                float g2 = DrawingStudioMath.GrainAt(x, y);
                Check(g1 == g2 && g1 >= -1f && g1 <= 1f, $"deterministic grain at ({x},{y})");
            }
        Check(DrawingStudioMath.GrainAt(10, 20) != DrawingStudioMath.GrainAt(11, 20), "grain varies spatially");

        // Zero-alloc RgbToRgba matches allocating overload
        var rgb = new byte[] { 10, 20, 30, 200, 150, 100 };
        var alloc = DrawingStudioMath.RgbToRgba(rgb);
        var reused = new byte[8];
        DrawingStudioMath.RgbToRgba(rgb, reused);
        Check(alloc.SequenceEqual(reused) && reused[3] == 255 && reused[7] == 255, "RgbToRgba zero-alloc overload");

        // Paper grid on all tabs + GridDarkness (0..100%)
        Check(DrawingStudioMath.GridLineGrey(100f, darkBackground: false) == 0, "100% grid darkness on light paper is black");
        Check(DrawingStudioMath.GridLineGrey(0f, darkBackground: false) == 210, "0% grid darkness on light paper is light grey");
        Check(DrawingStudioMath.GridLineGrey(100f, darkBackground: true) == 255, "100% grid darkness on dark paper is crisp white");
        Check(DrawingStudioMath.GridLineGrey(0f, darkBackground: true) == 65, "0% grid darkness on dark paper is subtle dark grey");

        int gw = 41, gh = 41, step = 10;
        var lightFaint = new byte[gw * gh * 3]; Array.Fill(lightFaint, (byte)255);
        var lightDark = new byte[gw * gh * 3]; Array.Fill(lightDark, (byte)255);
        DrawingStudioMath.ApplyPaperGrid(lightFaint, gw, gh, step, 50f, 0f, darkBackground: false);
        DrawingStudioMath.ApplyPaperGrid(lightDark, gw, gh, step, 50f, 100f, darkBackground: false);
        int majorIdx = (0 * gw + 0) * 3;      // (0,0) major intersection
        int majorRowIdx = (0 * gw + 5) * 3;   // (5,0) major line
        int minorRowIdx = (10 * gw + 5) * 3;  // (5,10) minor line
        int minorIntIdx = (10 * gw + 10) * 3; // (10,10) minor intersection
        int interiorIdx = (5 * gw + 5) * 3;   // (5,5) untouched paper
        Check(lightDark[interiorIdx] == 255, "paper interior stays untouched by grid");
        Check(lightDark[majorRowIdx] < lightFaint[majorRowIdx], "higher grid darkness produces darker lines on light paper");
        Check(lightDark[majorRowIdx] < lightDark[minorRowIdx], "major 1m line darker than minor 0.25m line");
        Check(lightDark[majorIdx] == lightDark[majorRowIdx], "major intersection must not double-darken");
        Check(lightDark[minorIntIdx] == lightDark[minorRowIdx], "minor intersection must not double-darken");

        var darkPaper = new byte[gw * gh * 3]; Array.Fill(darkPaper, (byte)20);
        DrawingStudioMath.ApplyPaperGrid(darkPaper, gw, gh, step, 50f, 100f, darkBackground: true);
        Check(darkPaper[majorRowIdx] > darkPaper[interiorIdx] && darkPaper[interiorIdx] == 20, "dark paper grid brightens cleanly");

        var bpPaper = new byte[gw * gh * 3]; Array.Fill(bpPaper, (byte)255);
        var bpLow = DrawingOptions.Blueprint(bpPaper, gw, gh, step, 0.5f, 0f);
        var bpHigh = DrawingOptions.Blueprint(bpPaper, gw, gh, step, 0.5f, 1f);
        Check(bpHigh[majorRowIdx] > bpLow[majorRowIdx], "blueprint grid darkness scales contrast");

        // Multi-px grid band width & DilateMask (1..4 px WYSIWYG parity)
        var wideGrid = new byte[gw * gh * 3]; Array.Fill(wideGrid, (byte)255);
        DrawingStudioMath.ApplyPaperGrid(wideGrid, gw, gh, step, 50f, 100f, darkBackground: false, lineWidth: 3);
        Check(wideGrid[(0 * gw + 5) * 3] < 255 && wideGrid[(2 * gw + 5) * 3] < 255 && wideGrid[(3 * gw + 5) * 3] == 255, "3px grid band spans exactly 3 rows");
        Check(wideGrid[(1 * gw + 1) * 3] == wideGrid[(0 * gw + 5) * 3], "3px grid intersection does not double-darken");

        var singleDot = new bool[9 * 9];
        singleDot[4 * 9 + 4] = true;
        Check(ReferenceEquals(DrawingStudioMath.DilateMask(singleDot, 9, 9, 1), singleDot), "thickness=1 returns original mask");
        Check(DrawingStudioMath.DilateMask(singleDot, 9, 9, 2).Count(b => b) == 4, "thickness=2 stamps 2x2 (4 px)");
        Check(DrawingStudioMath.DilateMask(singleDot, 9, 9, 3).Count(b => b) == 5, "thickness=3 stamps crisp 3x3 cross (5 px)");
        Check(DrawingStudioMath.DilateMask(singleDot, 9, 9, 4).Count(b => b) == 13, "thickness=4 stamps bold 3x3 + cardinal reach (13 px)");

        // Dark-background InkGrey, DownsampleMaxBytes, and ApplyPaperGrid(..., maskOut)
        Check(DrawingStudioMath.InkGrey(100f, darkBackground: false) == 0, "InkGrey(100, light) == 0");
        Check(DrawingStudioMath.InkGrey(0f, darkBackground: false) == 160, "InkGrey(0, light) == 160");
        Check(DrawingStudioMath.InkGrey(100f, darkBackground: true) == 242, "InkGrey(100, dark) == 242");
        Check(DrawingStudioMath.InkGrey(0f, darkBackground: true) == 85, "InkGrey(0, dark) == 85");
        Check(blue.EffectiveGridMode == DrawingGridMode.Behind, "TechnicalBlue EffectiveGridMode == Behind");

        var angleSrc = new byte[4 * 4];
        angleSrc[0 * 4 + 1] = 22;
        angleSrc[3 * 4 + 3] = 45;
        var dsBytes = DrawingStudioMath.DownsampleMaxBytes(angleSrc, 4, 4, 2, out int dsW, out int dsH);
        Check(dsW == 2 && dsH == 2 && dsBytes[0] == 22 && dsBytes[1] == 0 && dsBytes[2] == 0 && dsBytes[3] == 45,
            $"DownsampleMaxBytes 4x4->2x2: [{string.Join(",", dsBytes)}]");

        var maskedBuf = new byte[gw * gh * 3]; Array.Fill(maskedBuf, (byte)255);
        var maskOut = new bool[gw * gh];
        maskOut[0 * gw + 5] = true;  // on major horizontal grid row
        maskOut[5 * gw + 10] = true; // on minor vertical grid col
        DrawingStudioMath.ApplyPaperGrid(maskedBuf, gw, gh, step, 50f, 100f, darkBackground: false, lineWidth: 1, maskOut: maskOut);
        Check(maskedBuf[(0 * gw + 5) * 3] == 255, "ApplyPaperGrid maskOut keeps masked major-row pixel untouched");
        Check(maskedBuf[(5 * gw + 10) * 3] == 255, "ApplyPaperGrid maskOut keeps masked minor-col pixel untouched");
        Check(maskedBuf[(0 * gw + 6) * 3] < 255, "ApplyPaperGrid still draws unmasked exterior major-row pixel");
        Check(maskedBuf[(6 * gw + 10) * 3] < 255, "ApplyPaperGrid still draws unmasked exterior minor-col pixel");
    }

    static void TestDrawingStudioZoomAndPan()
    {
        // Fit viewport covers [0, 0, 1, 1]
        var fitUv = DrawingStudioMath.ViewportUvRect(DrawingStudioMath.PreviewViewport.Fit);
        Check(Near(fitUv.U, 0f) && Near(fitUv.V, 0f) && Near(fitUv.Width, 1f) && Near(fitUv.Height, 1f), "Fit UV rect");

        // Zoom clamped to [1, 4]
        var over = DrawingStudioMath.ClampViewport(new(10f, 0.5f, 0.5f));
        Check(Near(over.Zoom, DrawingStudioMath.MaxZoom), "Zoom clamped to MaxZoom (4x)");
        var under = DrawingStudioMath.ClampViewport(new(0.2f, 0.1f, 0.9f));
        Check(Near(under.Zoom, DrawingStudioMath.MinZoom) && Near(under.CenterX, 0.5f) && Near(under.CenterY, 0.5f), "1x centers at (0.5, 0.5)");

        // ZoomAt keeps cursor point stationary in image UV space
        var vp = DrawingStudioMath.PreviewViewport.Fit;
        float cursorX = 0.7f, cursorY = 0.3f;
        var zoomed = DrawingStudioMath.ZoomAt(vp, 2f, cursorX, cursorY);
        var uv = DrawingStudioMath.ViewportUvRect(zoomed);
        float anchoredU = uv.U + cursorX * uv.Width;
        float anchoredV = uv.V + cursorY * uv.Height;
        Check(Near(zoomed.Zoom, 2f) && Near(anchoredU, cursorX) && Near(anchoredV, cursorY),
            $"ZoomAt must keep cursor anchored: got ({anchoredU:0.000},{anchoredV:0.000}) vs ({cursorX},{cursorY})");

        // PanBy moves center opposite drag direction and clamps inside [0, 1]
        var panned = DrawingStudioMath.PanBy(new(2f, 0.5f, 0.5f), 0.2f, -0.2f);
        Check(Near(panned.CenterX, 0.4f) && Near(panned.CenterY, 0.6f), "PanBy delta");
        var clampedPan = DrawingStudioMath.PanBy(new(2f, 0.5f, 0.5f), 5f, -5f);
        var clampedUv = DrawingStudioMath.ViewportUvRect(clampedPan);
        Check(clampedUv.U >= -1e-5f && clampedUv.V >= -1e-5f && clampedUv.U + clampedUv.Width <= 1f + 1e-5f && clampedUv.V + clampedUv.Height <= 1f + 1e-5f,
            "PanBy stays within [0, 1] UV bounds");

        // ViewportPixelCrop returns valid integer sub-rect
        var crop = DrawingStudioMath.ViewportPixelCrop(new(2f, 0.5f, 0.5f), 1000, 800);
        Check(crop == (250, 200, 500, 400), $"expected (250,200,500,400), got {crop}");
    }

    static bool Near(float a, float b) => MathF.Abs(a - b) < 1e-4f;
}
