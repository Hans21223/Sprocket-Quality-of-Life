using System.Numerics;
using System.Text.Json.Nodes;
using SprocketQoL;

public static class BooleanQualityTests
{
    public static void Run()
    {
        int checks = 0;
        void Check(bool ok, string msg) { checks++; if (!ok) throw new Exception("BooleanQualityTests failed: " + msg); }

        static (List<Vector3> Verts, List<int[]> Faces) ReadMesh(JsonObject meshData)
        {
            var m = meshData["mesh"]!.AsObject();
            var raw = m["vertices"]!.AsArray().Select(MeshCut.F).ToArray();
            var verts = Enumerable.Range(0, raw.Length / 3)
                .Select(i => new Vector3(raw[3 * i], raw[3 * i + 1], raw[3 * i + 2])).ToList();
            var faces = m["faces"]!.AsArray()
                .Select(f => f!["v"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray()).ToList();
            return (verts, faces);
        }

        static int CountZeroNormalFaces(IReadOnlyList<Vector3> verts, IReadOnlyList<int[]> faces)
        {
            int bad = 0;
            foreach (var c in faces)
            {
                if (c.Length < 3 || c.Length > 4) { bad++; continue; }
                if (MeshPlans.ZeroNormal(verts[c[0]], verts[c[1]], verts[c[2]])) { bad++; continue; }
                if (c.Length == 4 && MeshPlans.ZeroNormal(verts[c[0]], verts[c[2]], verts[c[3]])) bad++;
            }
            return bad;
        }

        static int CountOpenEdges(IReadOnlyList<int[]> faces)
        {
            var edgeCount = new Dictionary<(int, int), int>();
            foreach (var c in faces)
                for (int k = 0; k < c.Length; k++)
                {
                    int a = c[k], b = c[(k + 1) % c.Length];
                    var key = a < b ? (a, b) : (b, a);
                    edgeCount[key] = edgeCount.GetValueOrDefault(key) + 1;
                }
            return edgeCount.Values.Count(v => v == 1);
        }

        static int CountDupes(IReadOnlyList<Vector3> verts, float tol = 1e-4f)
        {
            float tolSq = tol * tol;
            int dup = 0;
            for (int i = 0; i < verts.Count; i++)
                for (int j = i + 1; j < verts.Count; j++)
                    if (Vector3.DistanceSquared(verts[i], verts[j]) <= tolSq) dup++;
            return dup;
        }

        static JsonObject MakeMeshData(List<Vector3> verts, List<int[]> faces, float thick = 20f)
        {
            var edges = new List<(int, int)>();
            var seen = new HashSet<(int, int)>();
            foreach (var f in faces)
                for (int k = 0; k < f.Length; k++)
                {
                    int a = f[k], b = f[(k + 1) % f.Length];
                    var key = a < b ? (a, b) : (b, a);
                    if (seen.Add(key)) edges.Add(key);
                }
            return new JsonObject
            {
                ["v"] = "0.2",
                ["name"] = null,
                ["smoothAngle"] = 35f,
                ["gridSize"] = 1,
                ["format"] = "freeform",
                ["mesh"] = new JsonObject
                {
                    ["majorVersion"] = 0,
                    ["minorVersion"] = 3,
                    ["vertices"] = new JsonArray(verts.SelectMany(v => new[] { v.X, v.Y, v.Z }).Select(x => (JsonNode?)x).ToArray()),
                    ["edges"] = new JsonArray(edges.SelectMany(e => new[] { e.Item1, e.Item2 }).Select(x => (JsonNode?)x).ToArray()),
                    ["edgeFlags"] = new JsonArray(edges.Select(_ => (JsonNode?)0).ToArray()),
                    ["faces"] = new JsonArray(faces.Select(f => (JsonNode?)new JsonObject
                    {
                        ["v"] = new JsonArray(f.Select(x => (JsonNode?)x).ToArray()),
                        ["t"] = new JsonArray(f.Select(_ => (JsonNode?)thick).ToArray()),
                        ["tm"] = f.Length == 4 ? 0x01010101 : 0x010101,
                        ["te"] = 0,
                    }).ToArray()),
                },
                ["rivets"] = new JsonObject
                {
                    ["profiles"] = new JsonArray(),
                    ["nodes"] = new JsonArray(),
                },
            };
        }

        static MeshCut.Solid MakeBoxSolid(Vector3 min, Vector3 max, float thick = 20f, bool triangulateWalls = false, Matrix4x4? xform = null)
        {
            var m = xform ?? Matrix4x4.Identity;
            var verts = new List<Vector3>
            {
                new(min.X, min.Y, min.Z), new(max.X, min.Y, min.Z), new(max.X, min.Y, max.Z), new(min.X, min.Y, max.Z),
                new(min.X, max.Y, min.Z), new(max.X, max.Y, min.Z), new(max.X, max.Y, max.Z), new(min.X, max.Y, max.Z),
            }.Select(v => Vector3.Transform(v, m)).ToList();
            var quads = new List<int[]>
            {
                new[] { 0, 1, 2, 3 }, // bottom -Y
                new[] { 4, 7, 6, 5 }, // top +Y
                new[] { 0, 4, 5, 1 }, // front -Z
                new[] { 1, 5, 6, 2 }, // right +X
                new[] { 2, 6, 7, 3 }, // back +Z
                new[] { 3, 7, 4, 0 }, // left -X
            };
            var faces = new List<int[]>();
            foreach (var q in quads)
            {
                if (triangulateWalls)
                {
                    faces.Add(new[] { q[0], q[1], q[2] });
                    faces.Add(new[] { q[0], q[2], q[3] });
                }
                else faces.Add(q);
            }
            return new MeshCut.Solid(
                verts,
                faces,
                faces.Select(f => f.Select(_ => thick).ToArray()).ToList(),
                faces.Select(f => f.Select(_ => (byte)1).ToArray()).ToList());
        }

        // 1) Synthetic 1D Collinear Ribbon + 0.025mm Dupe Heal Benchmark
        {
            // Two quads + a 1D zero-area ribbon with long edges [118, 12, 94, 12] mm + a 0.025 mm duplicate vertex
            var verts = new List<Vector3>
            {
                new(0f, 0f, 0f),         // 0
                new(0.118f, 0f, 0f),     // 1
                new(0.118f, 0f, 0.2f),   // 2
                new(0f, 0f, 0.2f),       // 3
                new(0.012f, 0f, 0f),     // 4 (collinear on edge 0->1)
                new(0.106f, 0f, 0f),     // 5 (collinear on edge 0->1)
                new(0.000025f, 0f, 0f),  // 6 (0.025 mm dupe of 0)
                new(0.118f, 0f, -0.2f),  // 7
                new(0f, 0f, -0.2f),      // 8
                new(9.9f, 9.9f, 9.9f),   // 9 (orphan vertex)
            };
            var faces = new List<int[]>
            {
                new[] { 0, 1, 2, 3 },    // main quad spanning 0->1
                new[] { 6, 4, 5, 1 },    // 1D collinear ribbon (0 area, edges 12/94/12/118 mm!)
                new[] { 8, 7, 1, 0 },    // neighbour quad on other side
            };
            var md = MakeMeshData(verts, faces);
            var stats = BooleanMeshCleaner.SanitizeMeshJson(md, activeVertices: null, collapseShortSlivers: true);
            var (hv, hf) = ReadMesh(md);
            Check(stats.AnyChanges, "Synthetic heal made changes");
            Check(CountZeroNormalFaces(hv, hf) == 0, $"Synthetic heal leaves 0 ZeroNormal faces (got {CountZeroNormalFaces(hv, hf)})");
            Check(CountDupes(hv) == 0, $"Synthetic heal leaves 0 dupes (got {CountDupes(hv)})");
            Check(hv.All(p => p.X < 5f), "Orphan vertex purged");
        }

        // 1B) Real RGM-34FWS4.blueprint Heal Benchmark (if present on disk)
        {
            string? rgmPath = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), @"My Games\Sprocket\Factions\PMC\Blueprints\Vehicles\RGM-34FWS4.blueprint"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), @"My Games\Sprocket\Factions\Default\Blueprints\Vehicles\RGM-34FWS4.blueprint"),
            }.FirstOrDefault(File.Exists);
            if (rgmPath != null)
            {
                var doc = Conversion.Parse(File.ReadAllText(rgmPath));
                int healedMeshes = 0;
                foreach (var entry in doc["meshes"]!.AsArray())
                {
                    if (entry?["meshData"] is not JsonObject md || md["mesh"]?["faces"] is not JsonArray) continue;
                    var (v0, f0) = ReadMesh(md);
                    int badBefore = CountZeroNormalFaces(v0, f0);
                    int dupBefore = CountDupes(v0);
                    if (badBefore == 0 && dupBefore == 0) continue;
                    BooleanMeshCleaner.SanitizeMeshJson(md, activeVertices: null, collapseShortSlivers: true);
                    var (v1, f1) = ReadMesh(md);
                    Check(CountZeroNormalFaces(v1, f1) == 0, $"RGM-34FWS4 mesh healed to 0 ZeroNormal (had {badBefore}, got {CountZeroNormalFaces(v1, f1)})");
                    healedMeshes++;
                }
                Console.WriteLine($"RGM_HEAL_BENCHMARK_OK: healed {healedMeshes} meshes cleanly");
            }
        }

        // 2) Test 2 — Neighbour T-Junction Isolation: 16-gon cylinder inside center quad of 3x3 deck -> FacesCut == 1
        {
            var deckVerts = new List<Vector3>();
            for (int iz = 0; iz < 4; iz++)
                for (int ix = 0; ix < 4; ix++)
                    deckVerts.Add(new Vector3(ix - 1.5f, 0f, iz - 1.5f));
            var deckFaces = new List<int[]>();
            for (int iz = 0; iz < 3; iz++)
                for (int ix = 0; ix < 3; ix++)
                {
                    int a = iz * 4 + ix;
                    deckFaces.Add(new[] { a, a + 4, a + 5, a + 1 });
                }
            var deckMd = MakeMeshData(deckVerts, deckFaces);

            // 16-gon cylinder strictly inside center quad [-0.5..+0.5] x [-0.5..+0.5]
            var (cylMd, _) = AddonEdits.Cylinder(0.25f, 1.0f, 16, 20);
            var (cv, cf) = ReadMesh(cylMd);
            cv = cv.Select(p => p + new Vector3(0f, -0.5f, 0f)).ToList();
            var cylSolid = new MeshCut.Solid(
                cv, cf,
                cf.Select(f => f.Select(_ => 20f).ToArray()).ToList(),
                cf.Select(f => f.Select(_ => (byte)1).ToArray()).ToList());

            var changed = new HashSet<int>();
            var cutRes = MeshCut.Cut(deckMd, new[] { cylSolid }, pocket: false, fill: Fill.Mode.Auto, keepInside: false, changedVertsOut: changed);
            Check(cutRes.FacesCut == 1, $"3x3 deck neighbour isolation: expected FacesCut == 1, got {cutRes.FacesCut}");
            BooleanMeshCleaner.SanitizeMeshJson(deckMd, activeVertices: changed, collapseShortSlivers: true);
            var (dv, df) = ReadMesh(deckMd);
            Check(CountZeroNormalFaces(dv, df) == 0, "3x3 deck cut leaves 0 ZeroNormal faces");
            Check(CountDupes(dv) == 0, "3x3 deck cut leaves 0 duplicate vertices");
        }

        // 3) Test 3 — 0.05 deg Tilted Flush Sloped Recess on 30 deg Sloped Closed Hull -> OpenEdges == 0
        {
            // Closed wedge/box hull rotated 30 deg around X
            var rot30 = Matrix4x4.CreateRotationX(30f * MathF.PI / 180f);
            var hullSolid = MakeBoxSolid(new(-1f, -0.5f, -1f), new(1f, 0f, 1f), 30f, false, rot30);
            var hullMd = MakeMeshData(hullSolid.Verts.ToList(), hullSolid.Faces.ToList(), 30f);

            // Cutter flush with the top y=0 plane in rotated space, tilted by an extra 0.05 deg!
            var rot3005 = Matrix4x4.CreateRotationX(30.05f * MathF.PI / 180f);
            var cutter = MakeBoxSolid(new(-0.25f, -0.20f, -0.25f), new(0.25f, 0f, 0.25f), 20f, false, rot3005);

            var changed = new HashSet<int>();
            var cutRes = MeshCut.Cut(hullMd, new[] { cutter }, pocket: true, fill: Fill.Mode.Auto, keepInside: false, changedVertsOut: changed);
            Check(cutRes.FacesCut >= 1 && cutRes.PocketFaces >= 1, $"Tilted flush recess cut cleanly (FacesCut={cutRes.FacesCut}, Pocket={cutRes.PocketFaces})");
            BooleanMeshCleaner.SanitizeMeshJson(hullMd, activeVertices: changed, collapseShortSlivers: true);
            var (hv, hf) = ReadMesh(hullMd);
            Check(CountOpenEdges(hf) == 0, $"Tilted 0.05° flush sloped recess must stay watertight (OpenEdges={CountOpenEdges(hf)})");
            Check(CountZeroNormalFaces(hv, hf) == 0, $"Tilted flush recess leaves 0 ZeroNormal faces");
            Check(CountDupes(hv) == 0, $"Tilted flush recess leaves 0 dupes");
        }

        // 4) Triangulated Cutter Recess + Auto Fill (4-quad miter vs RectangleBox) -> Clean 9-quad recess (0 tris, 0 ZeroNormal)
        {
            var hullSolid = MakeBoxSolid(new(-1f, -0.5f, -1f), new(1f, 0f, 1f), 30f, false);
            var hullMd = MakeMeshData(hullSolid.Verts.ToList(), hullSolid.Faces.ToList(), 30f);
            // Triangulated cutter (12 triangles) cutting a rectangular recess into the top face
            var triCutter = MakeBoxSolid(new(-0.3f, -0.2f, -0.3f), new(0.3f, 0.1f, 0.3f), 20f, triangulateWalls: true);
            var changed = new HashSet<int>();
            var cutRes = MeshCut.Cut(hullMd, new[] { triCutter }, pocket: true, fill: Fill.Mode.Auto, keepInside: false, changedVertsOut: changed);
            BooleanMeshCleaner.SanitizeMeshJson(hullMd, activeVertices: changed, collapseShortSlivers: true);
            var (hv, hf) = ReadMesh(hullMd);
            // 5 untouched outer box faces + 4 frame quads + 4 wall quads + 1 floor quad = 14 faces total (all quads!)
            Check(CountOpenEdges(hf) == 0, $"Triangulated-cutter recess watertight (OpenEdges={CountOpenEdges(hf)})");
            Check(CountZeroNormalFaces(hv, hf) == 0, "Triangulated-cutter recess has 0 ZeroNormal faces");
            Check(hf.Count <= 16 && hf.All(f => f.Length == 4), $"Triangulated-cutter recess paired into clean quads (faces={hf.Count}, tris={hf.Count(f => f.Length == 3)})");
        }

        // 5) Plate-Angle Basis, Crease Clustering & Gun-Barrel Slab Clamping
        {
            // 30° glacis plate normal (tilted up/forward: normal = (0, sin(30°), cos(30°)))
            var glacisN = Vector3.Normalize(new Vector3(0f, MathF.Sin(30f * MathF.PI / 180f), MathF.Cos(30f * MathF.PI / 180f)));
            var basis = TransformOrientationMath.ComputePlateBasis(glacisN, Vector3.UnitY);
            var axX = new Vector3(basis.M11, basis.M12, basis.M13);
            var axY = new Vector3(basis.M21, basis.M22, basis.M23);
            var axZ = new Vector3(basis.M31, basis.M32, basis.M33);
            Check(MathF.Abs(axX.Y) < 1e-4f, $"Plate X axis is level horizontal (axX.Y={axX.Y})");
            Check(Vector3.Dot(axY, glacisN) > 0.9999f, "Plate Y axis matches outward plate normal");
            Check(axZ.Y > 0.5f && MathF.Abs(Vector3.Dot(axZ, axY)) < 1e-4f, "Plate Z axis points up-slope orthogonal to normal");

            // Crease clustering: 2 faces on 30° glacis + 1 face on 0° roof -> exactly 2 distinct plate clusters!
            var cands = new List<TransformOrientationMath.PlateCandidate>
            {
                new(glacisN, new(0, 0.5f, 1), 60f, 0.01f, 1, 0),
                new(glacisN, new(0.2f, 0.5f, 1), 60f, 0.04f, 1, 1),
                new(Vector3.UnitY, new(0, 1f, 0.5f), 0f, 0.02f, 1, 2),
            };
            var clustered = TransformOrientationMath.ClusterDistinctPlates(cands, minAngleDeg: 1.5f);
            Check(clustered.Count == 2, $"Crease clustering yields 2 distinct plates (got {clustered.Count})");

            // Gun-barrel slab clamping: mantlet housing (0.4 x 0.3 m) + 4.0 m cannon barrel protruding along +Z
            var gunPts = new List<Vector3>
            {
                // Mantlet housing within [-0.1..+0.05] along plate normal +Z
                new(-0.20f, -0.15f, -0.05f), new(0.20f, -0.15f, -0.05f),
                new(0.20f,  0.15f, -0.05f), new(-0.20f,  0.15f, -0.05f),
                new(-0.20f, -0.15f,  0.04f), new(0.20f, -0.15f,  0.04f),
                new(0.20f,  0.15f,  0.04f), new(-0.20f,  0.15f,  0.04f),
                // 4 m long barrel tip far in front (+4.0 m along +Z) and offset
                new(0.05f, 0.05f, 4.0f), new(-0.05f, -0.05f, 4.0f),
            };
            var spec = PartCutterBoxMath.ComputeFittedBox(gunPts, Vector3.Zero, Vector3.UnitZ, Vector3.UnitY,
                clearanceMeters: 0.005f, recessDepthMeters: 0.15f, exteriorOvershootMeters: 0.025f, barrelSlabFrontMeters: 0.06f);
            Check(spec.HalfWidthU < 0.25f && spec.HalfHeightV < 0.20f && spec.MaxN < 0.05f,
                $"Gun-barrel slab clamp keeps mantlet box compact (W={spec.HalfWidthU * 2:0.00}, H={spec.HalfHeightV * 2:0.00}, MaxN={spec.MaxN:0.00})");
            Check(spec.CenterlineSymmetric, "Mantlet centered at X=0 detected as CenterlineSymmetric");

            var boxMd = PartCutterBoxMath.BuildClosedBoxMeshData(spec, Matrix4x4.Identity);
            var (bv, bf) = ReadMesh(boxMd);
            Check(bv.Count == 8 && bf.Count == 6 && CountOpenEdges(bf) == 0 && CountZeroNormalFaces(bv, bf) == 0,
                "BuildClosedBoxMeshData produces closed 8-vert, 6-quad outward box");
        }

        Console.WriteLine($"BOOLEAN_QUALITY_TESTS_OK: {checks} checks");
    }
}
