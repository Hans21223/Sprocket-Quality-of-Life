using System.Numerics;
using SprocketQoL;

public static class ModelingPackTests
{
    public static void Run()
    {
        int checks = 0;
        void Check(bool ok, string msg) { checks++; if (!ok) throw new Exception("ModelingPackTests failed: " + msg); }

        void AssertValidTriQuadMesh(IReadOnlyList<Vector3> verts, IReadOnlyList<int[]> faces, string ctx)
        {
            Check(faces.Count > 0, $"{ctx}: must emit at least 1 face");
            for (int f = 0; f < faces.Count; f++)
            {
                var c = faces[f];
                Check(c.Length is 3 or 4, $"{ctx}: face {f} has {c.Length} corners (only 3 or 4 allowed — zero 5-gons!)");
                Check(c.Distinct().Count() == c.Length, $"{ctx}: face {f} has duplicate vertex indices");
                foreach (int vi in c) Check(vi >= 0 && vi < verts.Count, $"{ctx}: vertex {vi} out of range");
                Check(!MeshPlans.ZeroNormal(verts[c[0]], verts[c[1]], verts[c[2]]), $"{ctx}: face {f} has ZeroNormal");
            }
        }

        // 1) TransformOrientationMath.ComputeBasis: orthonormal right-handed 3x3 basis
        {
            var m = TransformOrientationMath.ComputeBasis(new Vector3(1, 2, 3), Vector3.UnitY);
            var x = new Vector3(m.M11, m.M12, m.M13);
            var y = new Vector3(m.M21, m.M22, m.M23);
            var z = new Vector3(m.M31, m.M32, m.M33);
            Check(MathF.Abs(x.Length() - 1f) < 1e-4f && MathF.Abs(y.Length() - 1f) < 1e-4f && MathF.Abs(z.Length() - 1f) < 1e-4f,
                "ComputeBasis axes are unit length");
            Check(MathF.Abs(Vector3.Dot(x, y)) < 1e-4f && MathF.Abs(Vector3.Dot(y, z)) < 1e-4f && MathF.Abs(Vector3.Dot(z, x)) < 1e-4f,
                "ComputeBasis axes are mutually orthogonal");
            Check(Vector3.Dot(Vector3.Cross(y, z), x) > 0.99f, "ComputeBasis is right-handed");
        }

        // 2) AngleProtractorMath: MeasureTwoEdges, MeasureThreePoints, MeasureTwoFaces, MeasureSlope, SetExactAngle
        {
            var eReadout = AngleProtractorMath.MeasureTwoEdges(new(0, 0, 0), new(1, 0, 0), new(0, 0, 0), new(0, 1, 0));
            Check(eReadout != null && MathF.Abs(eReadout.InteriorDeg - 90f) < 1e-3f, "MeasureTwoEdges 90 deg");

            var pReadout = AngleProtractorMath.MeasureThreePoints(new(1, 0, 0), new(0, 0, 0), new(-1, 1, 0));
            Check(pReadout != null && MathF.Abs(pReadout.InteriorDeg - 135f) < 1e-2f, $"MeasureThreePoints 135 deg (got {pReadout?.InteriorDeg})");

            var fA = new Vector3[] { new(0, 0, 0), new(1, 0, 0), new(1, 0, 1), new(0, 0, 1) };
            var fB = new Vector3[] { new(0, 0, 0), new(0, 0, 1), new(0, 1, 1), new(0, 1, 0) };
            var fReadout = AngleProtractorMath.MeasureTwoFaces(fA, fB);
            Check(fReadout != null && MathF.Abs(fReadout.InteriorDeg - 90f) < 1e-3f, "MeasureTwoFaces 90 deg");

            var slope = AngleProtractorMath.MeasureSlope(Vector3.Normalize(new Vector3(0, 1, 1)), isNormal: true);
            Check(slope.HasValue && MathF.Abs(slope.Value.FromVerticalDeg - 45f) < 1e-3f, "MeasureSlope 45 deg");

            // SetExactAngle on 2 edges sharing vertex 0 -> rotate from 90 deg to 60 deg
            var pos = new List<Vector3> { new(0, 0, 0), new(1, 0, 0), new(0, 1, 0), new(1, 1, 0) };
            var faces = new List<int[]> { new[] { 0, 1, 3, 2 } };
            var moved = AngleProtractorMath.SetExactAngle(pos, faces, Array.Empty<int>(), new[] { (0, 1), (0, 2) }, Array.Empty<int>(),
                targetDegrees: 60f, anchorMode: 0, moveConnectedFlap: false);
            Check(moved.ContainsKey(2) && !moved.ContainsKey(1), "SetExactAngle anchor=SideA keeps vertex 1 fixed");
            var newReadout = AngleProtractorMath.MeasureTwoEdges(pos[0], pos[1], pos[0], moved[2]);
            Check(newReadout != null && MathF.Abs(newReadout.InteriorDeg - 60f) < 0.05f,
                $"SetExactAngle achieved 60 deg (got {newReadout?.InteriorDeg})");
        }

        // 3) PlanarMeshClipper: Bisect (SplitBoth + ClearPositive + capHole), KnifeCut, Symmetrize, TrisToQuads, PokeFaces
        {
            var pos = new List<Vector3>
            {
                new(-1, 0, -1), new(1, 0, -1), new(1, 0, 1), new(-1, 0, 1),
                new(-1, 1, -1), new(1, 1, -1), new(1, 1, 1), new(-1, 1, 1),
            };
            var faces = new List<int[]>
            {
                new[] { 0, 3, 2, 1 },
                new[] { 4, 5, 6, 7 },
                new[] { 0, 1, 5, 4 },
                new[] { 1, 2, 6, 5 },
                new[] { 2, 3, 7, 6 },
                new[] { 3, 0, 4, 7 },
            };

            // Bisect diagonally so quads turn into pentagons that MUST be auto-quadrangulated into 3/4-corner faces!
            var bisect = PlanarMeshClipper.Bisect(pos, faces, null, new Vector3(0.2f, 0.5f, 0f), Vector3.Normalize(new Vector3(1, 1, 0)),
                PlanarMeshClipper.BisectKeep.ClearPositive, capHole: true);
            Check(bisect.Why == null, $"Bisect succeeded: {bisect.Why}");
            var bVerts = pos.Concat(bisect.Points.Select(p => p.P)).ToList();
            var bFaces = Enumerable.Range(0, faces.Count).Where(i => !bisect.Remove.Contains(i)).Select(i => faces[i])
                .Concat(bisect.Add.Select(a => a.Corners)).ToList();
            AssertValidTriQuadMesh(bVerts, bFaces, "Bisect(ClearPositive+capHole)");

            // KnifeCut across face 1 (top quad)
            var knife = PlanarMeshClipper.KnifeCut(pos, faces, new[] { (1, new Vector3(-0.5f, 1f, -1f), new Vector3(1f, 1f, 0.3f)) });
            Check(knife.Why == null, $"KnifeCut succeeded: {knife.Why}");
            var kVerts = pos.Concat(knife.Points.Select(p => p.P)).ToList();
            var kFaces = Enumerable.Range(0, faces.Count).Where(i => !knife.Remove.Contains(i)).Select(i => faces[i])
                .Concat(knife.Add.Select(a => a.Corners)).ToList();
            AssertValidTriQuadMesh(kVerts, kFaces, "KnifeCut");

            // Symmetrize (+X -> -X)
            var sym = PlanarMeshClipper.Symmetrize(pos, faces, positiveToNegative: true);
            Check(sym.Why == null, $"Symmetrize succeeded: {sym.Why}");
            var sVerts = pos.Concat(sym.Points.Select(p => p.P)).ToList();
            var sFaces = Enumerable.Range(0, faces.Count).Where(i => !sym.Remove.Contains(i)).Select(i => faces[i])
                .Concat(sym.Add.Select(a => a.Corners)).ToList();
            AssertValidTriQuadMesh(sVerts, sFaces, "Symmetrize");

            // TrisToQuads on 2 coplanar triangles
            var tPos = new List<Vector3> { new(0, 0, 0), new(1, 0, 0), new(1, 0, 1), new(0, 0, 1) };
            var tFaces = new List<int[]> { new[] { 0, 1, 2 }, new[] { 0, 2, 3 } };
            var t2q = PlanarMeshClipper.TrisToQuads(tPos, tFaces, null, maxAngleDeg: 30f);
            Check(t2q.Why == null && t2q.Remove.Count == 2 && t2q.Add.Count == 1 && t2q.Add[0].Corners.Length == 4,
                "TrisToQuads pairs 2 coplanar triangles into 1 quad");

            // PokeFaces on 1 quad -> 4 triangles
            var poke = PlanarMeshClipper.PokeFaces(tPos, new List<int[]> { new[] { 0, 1, 2, 3 } }, new[] { 0 }, offsetMeters: 0.25f);
            Check(poke.Why == null && poke.Add.Count == 4 && poke.Points.Count == 1,
                "PokeFaces splits 1 quad into 4 triangles with raised apex");
            Check(MathF.Abs(MathF.Abs(poke.Points[0].P.Y) - 0.25f) < 1e-4f, "PokeFaces offsets apex by 0.25m");
        }

        // 4) CadGenerators: SpinLathe, TubeAlongEdges, ShellOffset, WeldBeadAlongEdges
        {
            var profPos = new List<Vector3> { new(0.5f, 0f, 0f), new(0.6f, 0.2f, 0f), new(0.4f, 0.4f, 0f) };
            var profEdges = new List<(int A, int B)> { (0, 1), (1, 2) };
            var lathe = CadGenerators.SpinLatheMesh(profPos, profEdges, Array.Empty<int>(),
                CadGenerators.LatheAxis.PartY, angleDegrees: 360f, steps: 12, radiusOffsetMeters: 0f, autoWeld360: true);
            Check(string.IsNullOrEmpty(lathe.Error), $"SpinLatheMesh ok: {lathe.Error}");
            AssertValidTriQuadMesh(lathe.Vertices, lathe.Faces, "SpinLatheMesh");

            var tubePath = new List<Vector3> { new(0, 0, 0), new(0, 0.5f, 0), new(0.5f, 0.5f, 0) };
            var tube = CadGenerators.TubeAlongEdges(tubePath, new[] { (0, 1), (1, 2) },
                diameterMeters: 0.04f, sides: 8, bendFilletMeters: 0.05f, filletSegs: 2, capEnds: true);
            Check(string.IsNullOrEmpty(tube.Error), $"TubeAlongEdges ok: {tube.Error}");
            AssertValidTriQuadMesh(tube.Vertices, tube.Faces, "TubeAlongEdges");

            var platePos = new List<Vector3> { new(0, 0, 0), new(1, 0, 0), new(1, 0, 1), new(0, 0, 1) };
            var plateFaces = new List<int[]> { new[] { 0, 1, 2, 3 } };
            var shell = CadGenerators.ShellOffset(platePos, plateFaces, new[] { 0 }, gapMeters: 0.05f, solidifyRim: true, rimThicknessMeters: 0.02f);
            Check(string.IsNullOrEmpty(shell.Error), $"ShellOffset ok: {shell.Error}");
            AssertValidTriQuadMesh(shell.ExtractedMesh.Vertices, shell.ExtractedMesh.Faces, "ShellOffset(solidifyRim)");

            var cornerPos = new List<Vector3>
            {
                new(0, 0, 0), new(0, 0, 1), new(1, 0, 0), new(1, 0, 1),
                new(0, 1, 0), new(0, 1, 1),
            };
            var cornerFaces = new List<int[]>
            {
                new[] { 0, 1, 3, 2 },
                new[] { 0, 4, 5, 1 },
            };
            var bead = CadGenerators.WeldBeadAlongEdges(cornerPos, cornerFaces, new[] { (0, 1) },
                CadGenerators.WeldBeadStyle.StackedDime, widthMeters: 0.02f, heightMeters: 0.006f, ripplePitchMeters: 0.01f, crossSegs: 4);
            Check(string.IsNullOrEmpty(bead.Error), $"WeldBeadAlongEdges ok: {bead.Error}");
            AssertValidTriQuadMesh(bead.Vertices, bead.Faces, "WeldBeadAlongEdges");

            // Verify TubeAlongEdges outward winding (positive signed volume on closed tube)
            {
                var tubeVerts = new List<Vector3> { new(0, 0, 0), new(0, 0, 1) };
                var woundTube = CadGenerators.TubeAlongEdges(tubeVerts, new[] { (0, 1) }, diameterMeters: 0.08f, sides: 10, capEnds: true);
                Check(string.IsNullOrEmpty(woundTube.Error), $"TubeAlongEdges ok: {woundTube.Error}");
                double vol = 0;
                foreach (var f in woundTube.Faces)
                    for (int k = 1; k + 1 < f.Length; k++)
                        vol += Vector3.Dot(woundTube.Vertices[f[0]], Vector3.Cross(woundTube.Vertices[f[k]], woundTube.Vertices[f[k + 1]])) / 6.0;
                Check(vol > 1e-4, $"TubeAlongEdges must have outward winding (positive volume, got {vol:0.00000})");
            }

            // Verify WeldBeadAlongEdges outward normals + end-caps across top, underside, sloped, opposing-normal fallback, flipSide, and mirrorX!
            {
                void CheckBeadWinding(CadGenerators.GeneratedMesh gm, Vector3 expectedOutward, Vector3 tangDir, string label)
                {
                    Check(string.IsNullOrEmpty(gm.Error), $"{label}: {gm.Error}");
                    AssertValidTriQuadMesh(gm.Vertices, gm.Faces, label);
                    Check(gm.Faces.Any(f => f.Length == 3), $"{label}: open weld ends must be sealed with end-cap triangles");
                    foreach (var f in gm.Faces)
                    {
                        var fn = HoleRing.Normal(f.Select(vi => gm.Vertices[vi]).ToList());
                        Check(fn.LengthSquared() > 1e-12f, $"{label}: non-zero face normal");
                        if (f.Length == 4)
                            Check(Vector3.Dot(fn, expectedOutward) > 0f, $"{label}: bead quad normal must face outward ({fn} vs {expectedOutward})");
                        else
                        {
                            // End-cap triangle faces either -tangDir or +tangDir
                            Check(MathF.Abs(Vector3.Dot(Vector3.Normalize(fn), tangDir)) > 0.7f, $"{label}: end-cap triangle normal must face along weld end axis");
                        }
                    }
                }

                // 1) Top flat plate (normal +Y)
                var topPos = new List<Vector3> { new(0.2f, 0.5f, 0), new(0.2f, 0.5f, 1), new(1.2f, 0.5f, 1), new(1.2f, 0.5f, 0) };
                var topFaces = new List<int[]> { new[] { 0, 1, 2, 3 } };
                var topBead = CadGenerators.WeldBeadAlongEdges(topPos, topFaces, new[] { (0, 1) },
                    CadGenerators.WeldBeadStyle.SmoothConvex, 0.02f, 0.006f, 0.01f, 4);
                CheckBeadWinding(topBead, Vector3.UnitY, Vector3.UnitZ, "WeldBead-Top");

                // 2) Flipped side (normal -Y)
                var flipBead = CadGenerators.WeldBeadAlongEdges(topPos, topFaces, new[] { (0, 1) },
                    CadGenerators.WeldBeadStyle.SmoothConvex, 0.02f, 0.006f, 0.01f, 4, flipSide: true);
                CheckBeadWinding(flipBead, -Vector3.UnitY, Vector3.UnitZ, "WeldBead-Flipped");

                // 3) Underside plate (normal -Y)
                var underFaces = new List<int[]> { new[] { 0, 3, 2, 1 } };
                var underBead = CadGenerators.WeldBeadAlongEdges(topPos, underFaces, new[] { (0, 1) },
                    CadGenerators.WeldBeadStyle.SmoothConvex, 0.02f, 0.006f, 0.01f, 4);
                CheckBeadWinding(underBead, -Vector3.UnitY, Vector3.UnitZ, "WeldBead-Underside");

                // 4) Sloped corner (dihedral bisector (+1, +1, 0))
                var slopedOut = Vector3.Normalize(new Vector3(1, 1, 0));
                var slopedBead = CadGenerators.WeldBeadAlongEdges(cornerPos, cornerFaces, new[] { (0, 1) },
                    CadGenerators.WeldBeadStyle.SmoothConvex, 0.02f, 0.006f, 0.01f, 4);
                CheckBeadWinding(slopedBead, slopedOut, Vector3.UnitZ, "WeldBead-Sloped");

                // 5) Opposing-normal fallback (two back-to-back faces on underside at Y = -1, mesh centroid at (0, 0, 0.5) -> must point -Y away from centroid!)
                var oppPos = new List<Vector3>
                {
                    new(0f, -1f, 0f), new(0f, -1f, 1f), new(1f, -1f, 1f), new(1f, -1f, 0f),
                    new(-1f, 2f, 0.5f), new(-1f, 2f, 0.5f), // balances X centroid to 0 and lifts Y centroid above -1
                };
                var oppFaces = new List<int[]> { new[] { 0, 1, 2, 3 }, new[] { 0, 3, 2, 1 } };
                var oppBead = CadGenerators.WeldBeadAlongEdges(oppPos, oppFaces, new[] { (0, 1) },
                    CadGenerators.WeldBeadStyle.SmoothConvex, 0.02f, 0.006f, 0.01f, 4);
                CheckBeadWinding(oppBead, -Vector3.UnitY, Vector3.UnitZ, "WeldBead-OpposingFallback");

                // 6) MirrorX: both +X and -X halves must have outward +Y normals!
                var mirrorBead = CadGenerators.WeldBeadAlongEdges(topPos, topFaces, new[] { (0, 1) },
                    CadGenerators.WeldBeadStyle.SmoothConvex, 0.02f, 0.006f, 0.01f, 4, flipSide: false, mirrorX: true);
                CheckBeadWinding(mirrorBead, Vector3.UnitY, Vector3.UnitZ, "WeldBead-MirrorX");
                Check(mirrorBead.Vertices.Any(v => v.X > 0.1f) && mirrorBead.Vertices.Any(v => v.X < -0.1f), "WeldBead-MirrorX creates both +X and -X sides");
            }
        }

        // 5) LoopAndSelectTools: RelaxTaubin, SpaceArcLength, ArcBend, ShortestPath, EdgeRing, RegionToBoundaryLoop, Grow/Shrink, Checker
        {
            var gridPos = new List<Vector3>
            {
                new(0, 0, 0), new(0.2f, 0, 0), new(1, 0, 0),
                new(0, 0, 0.5f), new(0.5f, 0.25f, 0.5f), new(1, 0, 0.5f),
                new(0, 0, 1), new(0.5f, 0, 1), new(1, 0, 1),
            };
            var gridFaces = new List<int[]>
            {
                new[] { 0, 1, 4, 3 }, new[] { 1, 2, 5, 4 },
                new[] { 3, 4, 7, 6 }, new[] { 4, 5, 8, 7 },
            };
            var relaxed = LoopAndSelectTools.RelaxTaubin(gridPos, gridFaces, Enumerable.Range(0, 9).ToArray(), iterations: 5, strength: 0.6f, lockBoundary: true);
            Check(relaxed.ContainsKey(4) && relaxed[4].Y < 0.25f && !relaxed.ContainsKey(0), "RelaxTaubin smooths interior vertex 4 and locks boundary");

            var spaced = LoopAndSelectTools.SpaceArcLength(gridPos, new[] { (0, 1), (1, 2) });
            Check(spaced.ContainsKey(1) && MathF.Abs(spaced[1].X - 0.5f) < 1e-4f, $"SpaceArcLength puts midpoint at X=0.5 (got {spaced[1].X})");

            var bent = LoopAndSelectTools.ArcBend(gridPos, gridFaces, new[] { (0, 1), (1, 2) }, archMeters: 0.2f, directionMode: 1);
            Check(bent.ContainsKey(1) && bent[1].Y > 0.1f, "ArcBend arches interior vertex upward");

            var vPath = LoopAndSelectTools.ShortestPathVertices(gridPos, gridFaces, 0, 8);
            Check(vPath.Count >= 3 && vPath[0] == 0 && vPath[^1] == 8, "ShortestPathVertices connects 0 to 8");

            var ring = LoopAndSelectTools.EdgeRing(gridFaces, new[] { (0, 3) });
            Check(ring.Count == 3, $"EdgeRing walks across 2 quads (3 edges, got {ring.Count})");

            var bound = LoopAndSelectTools.RegionToBoundaryLoop(gridFaces, new[] { 0, 1, 2, 3 });
            Check(bound.Count == 8, $"RegionToBoundaryLoop finds 8 outer edges (got {bound.Count})");

            var grown = LoopAndSelectTools.GrowOrShrinkVertices(gridFaces, new[] { 4 }, grow: true);
            Check(grown.Count == 5 && grown.Contains(1) && grown.Contains(3) && grown.Contains(5) && grown.Contains(7),
                $"GrowOrShrinkVertices expands center vertex 4 to 5 edge-connected vertices (got {grown.Count})");

            var checker = LoopAndSelectTools.CheckerSelectOrdered(new[] { 0, 1, 2, 3, 4, 5 }, keepCount: 1, skipCount: 1);
            Check(checker.SequenceEqual(new[] { 0, 2, 4 }), "CheckerSelectOrdered 1/1 selects [0,2,4]");
        }

        // 6) SurfaceConformMath: ProjectOntoTriangles + ComputeFlushMount
        {
            var targetTris = new List<(Vector3 A, Vector3 B, Vector3 C)>
            {
                (new(-1, 0, -1), new(1, 0, -1), new(1, 0, 1)),
                (new(-1, 0, -1), new(1, 0, 1), new(-1, 0, 1)),
            };
            var srcVerts = new List<Vector3> { new(0.25f, 0.8f, 0.25f) };
            var proj = SurfaceConformMath.ProjectOntoTriangles(srcVerts, new[] { 0 }, targetTris, ShrinkwrapMode.NearestSurface, offsetMeters: 0.002f, smoothFactor: 0f);
            Check(proj.ContainsKey(0) && MathF.Abs(proj[0].Y - 0.002f) < 1e-4f,
                $"ProjectOntoTriangles keeps 2 mm Z-fighting offset (got Y={proj[0].Y})");

            var (wPos, wRot) = SurfaceConformMath.ComputeFlushMount(
                new Vector3(0, 1, 0), new Vector3(0, 1, 0),
                new Vector3(-0.1f, -0.2f, -0.1f), new Vector3(0.1f, 0.2f, 0.1f),
                baseAxisMode: 0, yawDeg: 0f, gapMeters: 0.005f, flipNormal: false);
            Check(MathF.Abs(wPos.Y - 1.205f) < 1e-4f && MathF.Abs(wRot.W - 1f) < 1e-4f,
                $"ComputeFlushMount seats Bottom(-Y) with 5mm gap at Y=1.205 (got {wPos.Y})");
        }

        Console.WriteLine($"MODELING_PACK_TESTS_OK: {checks} checks");
    }
}
