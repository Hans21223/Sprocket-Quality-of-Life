using System.Numerics;
using System.Text.Json.Nodes;
using SprocketQoL;

public static class FoolproofToolsTests
{
    public static void Run()
    {
        int checks = 0;
        void Check(bool ok, string msg) { checks++; if (!ok) throw new Exception("FoolproofToolsTests failed: " + msg); }

        // 1) MeshPlans.Circle: exact diameter (800 mm), curved-surface flatten (0..1), and twistDegrees
        {
            var pts = new List<Vector3>
            {
                new(0.2f, 0.10f, 0f),
                new(0f,   0.00f, 0.2f),
                new(-0.2f, 0.10f, 0f),
                new(0f,   0.00f, -0.2f),
            };
            var allIdx = new[] { 0, 1, 2, 3 };
            // Exact diameter 800 mm -> radius 0.4 m
            var movedExact = MeshPlans.Circle(pts, allIdx, radius: 0.4f, normal: Vector3.UnitY, flatten: 1f, twistDegrees: 0f);
            Check(movedExact.Count == 4, "Circle exact diameter moves 4 points");
            var cExact = new Vector3(0f, 0.05f, 0f);
            foreach (int i in allIdx)
            {
                float r = Vector2.Distance(new Vector2(movedExact[i].X, movedExact[i].Z), new Vector2(cExact.X, cExact.Z));
                Check(MathF.Abs(r - 0.4f) < 1e-4f, $"Circle radius == 0.4m, got {r}");
                Check(MathF.Abs(movedExact[i].Y - 0.05f) < 1e-4f, "flatten=1 flattens Y to centroid plane");
            }
            // Curved-surface flatten = 0 preserves each point's original normal offset!
            var movedCurved = MeshPlans.Circle(pts, allIdx, radius: 0.4f, normal: Vector3.UnitY, flatten: 0f, twistDegrees: 0f);
            Check(MathF.Abs(movedCurved[0].Y - 0.10f) < 1e-4f && MathF.Abs(movedCurved[1].Y - 0.00f) < 1e-4f,
                $"flatten=0 preserves curved Y offsets ({movedCurved[0].Y}, {movedCurved[1].Y})");
            // Twist 45 degrees rotates each point around the normal
            var movedTwist = MeshPlans.Circle(pts, allIdx, radius: 0.4f, normal: Vector3.UnitY, flatten: 1f, twistDegrees: 45f);
            Check(Vector3.Distance(movedTwist[0], movedExact[0]) > 0.25f, "twist=45 rotates circle points");
        }

        // 2) FaceMerge.Plan: variable maxAngleDegrees (5° refuses ~17° domed cap, 35° merges 4 triangles into 1 quad)
        {
            var pos = new List<Vector3>
            {
                new(1f, 0f, 0f),
                new(0f, 0f, 1f),
                new(-1f, 0f, 0f),
                new(0f, 0f, -1f),
                new(0f, 0.15f, 0f),
            };
            var faces = new List<int[]>
            {
                new[] { 0, 1, 4 },
                new[] { 1, 2, 4 },
                new[] { 2, 3, 4 },
                new[] { 3, 0, 4 },
            };
            var selected = new HashSet<int> { 0, 1, 2, 3 };
            var loose = new HashSet<(int, int)>();
            var planStrict = FaceMerge.Plan(pos, faces, selected, loose, FaceMerge.SidePoints.TakeOutLine, maxAngleDegrees: 5f);
            var planLoose = FaceMerge.Plan(pos, faces, selected, loose, FaceMerge.SidePoints.TakeOutLine, maxAngleDegrees: 35f);
            Check(planStrict.All(g => g.NewFaces.Count == 0), "FaceMerge maxAngle=5° refuses ~17° domed cap");
            Check(planLoose.Count == 1 && planLoose[0].Faces.Count == 4 && planLoose[0].NewFaces.Count == 1 && planLoose[0].Removed.Contains(4),
                "FaceMerge maxAngle=35° merges 4 domed triangles into 1 quad");
        }

        // 3) PrecisionGeometry.SetDistance with PointA, Center, and PointB anchors
        {
            var pos = new List<Vector3> { new(0, 0, 0), new(1, 0, 0) };
            var mA = PrecisionGeometry.SetDistance(pos, 0, 1, 2.0f, PrecisionGeometry.DistanceAnchor.PointA);
            Check(!mA.ContainsKey(0) && Vector3.Distance(mA[1], new Vector3(2, 0, 0)) < 1e-5f, "SetDistance PointA keeps A fixed and moves B to 2.0");
            var mC = PrecisionGeometry.SetDistance(pos, 0, 1, 2.0f, PrecisionGeometry.DistanceAnchor.Center);
            Check(Vector3.Distance(mC[0], new Vector3(-0.5f, 0, 0)) < 1e-5f && Vector3.Distance(mC[1], new Vector3(1.5f, 0, 0)) < 1e-5f, "SetDistance Center moves both symmetrically");
            var mB = PrecisionGeometry.SetDistance(pos, 0, 1, 2.0f, PrecisionGeometry.DistanceAnchor.PointB);
            Check(!mB.ContainsKey(1) && Vector3.Distance(mB[0], new Vector3(-1, 0, 0)) < 1e-5f, "SetDistance PointB keeps B fixed and moves A to -1.0");
        }

        // Build a small synthetic blueprint for PartPatternMath, ComputeScatterPlacements, and PlanOrigin
        string MakeBlueprint(int flags = 0, float partX = 0.5f)
        {
            var (boxMesh, armour) = AddonEdits.Cylinder(0.5f, 0.4f, 4, 20);
            var hullMesh = JsonNode.Parse(boxMesh.ToJsonString())!.AsObject();
            // Hull: 4-sided prism at origin; Addon: 0.2m prism at (partX, 0.6, 0) with off-center mesh vertices (+0.15, +0.20, 0)
            var (smallMesh, smallArmour) = AddonEdits.Cylinder(0.1f, 0.2f, 4, 10);
            var sv = smallMesh["mesh"]!["vertices"]!.AsArray();
            for (int i = 0; i + 2 < sv.Count; i += 3)
            {
                sv[i] = sv[i]!.GetValue<float>() + 0.15f;
                sv[i + 1] = sv[i + 1]!.GetValue<float>() + 0.20f;
            }
            var bp = new JsonObject
            {
                ["header"] = new JsonObject { ["name"] = "FoolproofTestTank" },
                ["objects"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["vuid"] = 1,
                        ["pvuid"] = -1,
                        ["guid"] = Conversion.CompartmentGuid,
                        ["flags"] = 0,
                        ["structureBlueprintVuid"] = 10,
                        ["transform"] = new JsonObject
                        {
                            ["pos"] = new JsonArray(0f, 0f, 0f),
                            ["rot"] = new JsonArray(0f, 0f, 0f),
                            ["scale"] = new JsonArray(1f, 1f, 1f),
                            ["mirrorVuid"] = -1,
                        },
                    },
                    new JsonObject
                    {
                        ["vuid"] = 2,
                        ["pvuid"] = 1,
                        ["guid"] = Conversion.AddonGuid,
                        ["flags"] = flags,
                        ["structureBlueprintVuid"] = 20,
                        ["transform"] = new JsonObject
                        {
                            ["pos"] = new JsonArray(partX, 0.6f, 0f),
                            ["rot"] = new JsonArray(0f, 0f, 0f),
                            ["scale"] = new JsonArray(1f, 1f, 1f),
                            ["mirrorVuid"] = -1,
                        },
                    },
                },
                ["blueprints"] = new JsonArray
                {
                    new JsonObject { ["id"] = 10, ["type"] = "structure", ["blueprint"] = new JsonObject { ["bodyMeshVuid"] = 100, ["armourVolume"] = armour } },
                    new JsonObject { ["id"] = 20, ["type"] = "structure", ["blueprint"] = new JsonObject { ["bodyMeshVuid"] = 200, ["armourVolume"] = smallArmour } },
                },
                ["meshes"] = new JsonArray
                {
                    new JsonObject { ["vuid"] = 100, ["meshData"] = hullMesh },
                    new JsonObject { ["vuid"] = 200, ["meshData"] = smallMesh },
                },
            };
            return bp.ToJsonString();
        }

        // 4) PartPatternMath.AutoFitBoundsStep & ParentPivot
        {
            string json = MakeBlueprint(flags: 0, partX: 0.5f);
            var (sx, sy, sz) = PartPatternMath.AutoFitBoundsStep(json, new[] { 2 });
            Check(sx > 0.1f && sy > 0.15f && sz > 0.1f, $"AutoFitBoundsStep returns positive bounds ({sx:0.###}, {sy:0.###}, {sz:0.###})");
            var pivot = PartPatternMath.ParentPivot(json, new[] { 2 });
            Check(Vector3.Distance(pivot, Vector3.Zero) < 1e-4f, "ParentPivot returns parent hull translation (0,0,0)");
        }

        // 5) AddonEdits.ComputeScatterPlacements (Poisson MinSpacing, UpOnly vs SideWalls, AlignToNormal vs Upright, TiltJitter)
        {
            string json = MakeBlueprint();
            var optUp = new AddonEdits.ScatterOptions(Count: 12, Seed: 42, MinSpacingMeters: 0.12f, Surface: AddonEdits.ScatterSurface.UpOnly, AlignToNormal: true, RandomYawDegrees: 360f, TiltJitterDegrees: 5f, SinkOffsetMeters: 0.01f);
            var upPlaces = AddonEdits.ComputeScatterPlacements(json, 1, new[] { 2 }, optUp);
            Check(upPlaces.Count > 0, $"ComputeScatterPlacements UpOnly produced {upPlaces.Count} placements");
            for (int i = 0; i < upPlaces.Count; i++)
                for (int j = i + 1; j < upPlaces.Count; j++)
                {
                    float d = Vector3.Distance(upPlaces[i].LocalMatrix.Translation, upPlaces[j].LocalMatrix.Translation);
                    Check(d >= 0.119f, $"Poisson MinSpacingMeters respected: {d:0.000} >= 0.120");
                }
            var optSide = new AddonEdits.ScatterOptions(Count: 10, Seed: 7, MinSpacingMeters: 0f, Surface: AddonEdits.ScatterSurface.SideWalls, AlignToNormal: false, RandomYawDegrees: 0f, TiltJitterDegrees: 0f, SinkOffsetMeters: 0f);
            var sidePlaces = AddonEdits.ComputeScatterPlacements(json, 1, new[] { 2 }, optSide);
            Check(sidePlaces.Count == 10, $"ComputeScatterPlacements SideWalls produced {sidePlaces.Count} placements");
            // AlignToNormal=false keeps upright Y axis ~ (0,1,0)
            Check(MathF.Abs(sidePlaces[0].LocalMatrix.M22 - 1f) < 1e-3f, "AlignToNormal=false keeps upright local Y");
        }

        // 6) AddonEdits.PlanOrigin (BottomBase, CenterlineX0, and Imaged X=0 auto-clamp)
        {
            string json = MakeBlueprint(flags: 0, partX: 0.5f);
            var bottomPlan = AddonEdits.PlanOrigin(json, 2, AddonEdits.OriginMode.BottomBase);
            Check(!string.IsNullOrEmpty(bottomPlan.DesignJson), "PlanOrigin BottomBase succeeds");
            var centerXPlan = AddonEdits.PlanOrigin(json, 2, AddonEdits.OriginMode.CenterlineX0);
            var centerObjs = Conversion.Objects(Conversion.Parse(centerXPlan.DesignJson));
            float newX = centerObjs[2]["transform"]!["pos"]![0]!.GetValue<float>();
            Check(MathF.Abs(newX) < 1e-4f, $"PlanOrigin CenterlineX0 moves part X to 0, got {newX}");

            // Imaged (mirrored single part, flags=4) must auto-clamp c.X = 0 without shifting part X
            string imagedJson = MakeBlueprint(flags: 4, partX: 0.5f);
            var imagedPlan = AddonEdits.PlanOrigin(imagedJson, 2, AddonEdits.OriginMode.WholeShapeBounds);
            var imagedObjs = Conversion.Objects(Conversion.Parse(imagedPlan.DesignJson));
            float imagedX = imagedObjs[2]["transform"]!["pos"]![0]!.GetValue<float>();
            Check(!string.IsNullOrEmpty(imagedPlan.DesignJson) && MathF.Abs(imagedX - 0.5f) < 1e-4f,
                $"PlanOrigin on Imaged single part auto-clamps c.X=0 (X remained {imagedX})");
        }

        Console.WriteLine($"FOOLPROOF_TOOLS_TESTS_OK: {checks} checks");
    }
}
