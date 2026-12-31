using System.Numerics;

namespace SprocketQoL;

/// Quad/Tri-safe planar mesh clipping, knife cutting, X=0 symmetrization, Tris-to-Quads, and Poke Face.
/// Pure System.Numerics (zero UnityEngine dependency) so all geometry math runs offline in SprocketQoL.Tests.
/// Every emitted face is strictly 3 or 4 vertices and validated against `MeshPlans.ZeroNormal`.
public static class PlanarMeshClipper
{
    public enum BisectKeep { SplitBoth = 0, ClearPositive = 1, ClearNegative = 2 }

    const float PlaneEps = 1e-5f;

    // ---------- Bisect Plane Cut ----------

    /// Splits every face crossing the plane `(planePoint, planeNormal)` with watertight shared-edge vertex
    /// deduplication, auto-quadrangulates any 5+ corner polygon into clean Quad + Triangle(s), optionally discards
    /// the positive or negative side (`keep`), and optionally caps open cut loops (`capHole`).
    public static MeshPlans.Rebuild Bisect(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        ICollection<int>? scopeFaces,
        Vector3 planePoint,
        Vector3 planeNormal,
        BisectKeep keep = BisectKeep.SplitBoth,
        bool capHole = false)
    {
        if (faces.Count == 0 || pos.Count < 3)
            return MeshPlans.Rebuild.Fail("mesh has no faces to bisect");
        if (!Finite(planePoint) || !Finite(planeNormal) || planeNormal.LengthSquared() < 1e-12f)
            return MeshPlans.Rebuild.Fail("invalid bisect plane");

        var n = Vector3.Normalize(planeNormal);
        var scope = scopeFaces is { Count: > 0 } ? scopeFaces.Where(f => f >= 0 && f < faces.Count).ToHashSet() : null;

        // Signed distance per original vertex.
        var dist = new float[pos.Count];
        for (int i = 0; i < pos.Count; i++) dist[i] = Vector3.Dot(pos[i] - planePoint, n);

        var points = new List<MeshPlans.NewPoint>();
        var edgeSplit = new Dictionary<(int, int), int>();
        var remove = new List<int>();
        var add = new List<MeshPlans.NewFace>();
        var cutSegments = new List<(int A, int B, int SourceFace)>();

        Vector3 At(int v) => v < pos.Count ? pos[v] : points[v - pos.Count].P;

        int SplitEdge(int a, int b)
        {
            var key = MeshPlans.Key(a, b);
            if (edgeSplit.TryGetValue(key, out int existing)) return existing;
            float da = dist[a], db = dist[b];
            float denom = da - db;
            float t = MathF.Abs(denom) > 1e-12f ? Math.Clamp(da / denom, 0f, 1f) : 0.5f;
            if (t <= 1e-5f) return a;
            if (t >= 1f - 1e-5f) return b;
            var p = Vector3.Lerp(pos[a], pos[b], t);
            int id = pos.Count + points.Count;
            points.Add(new MeshPlans.NewPoint(p, new[] { (a, 1f - t), (b, t) }));
            edgeSplit[key] = id;
            return id;
        }

        // First pass: identify all faces affected (either crossing the plane or cleared by `keep`).
        // If scoped, also split adjacent unselected faces sharing a split edge so zero T-junctions occur!
        var splitEdgesSet = new HashSet<(int, int)>();
        var crossingFaces = new HashSet<int>();
        for (int f = 0; f < faces.Count; f++)
        {
            if (scope != null && !scope.Contains(f)) continue;
            var c = faces[f];
            bool hasPos = false, hasNeg = false;
            for (int k = 0; k < c.Length; k++)
            {
                if (dist[c[k]] > PlaneEps) hasPos = true;
                else if (dist[c[k]] < -PlaneEps) hasNeg = true;
            }
            if (hasPos && hasNeg)
            {
                crossingFaces.Add(f);
                for (int k = 0; k < c.Length; k++)
                {
                    int a = c[k], b = c[(k + 1) % c.Length];
                    if ((dist[a] > PlaneEps && dist[b] < -PlaneEps) || (dist[a] < -PlaneEps && dist[b] > PlaneEps))
                        splitEdgesSet.Add(MeshPlans.Key(a, b));
                }
            }
        }

        // Propagate to any unselected neighbour sharing a split edge so the mesh stays watertight.
        var neighbourSplit = new HashSet<int>();
        if (scope != null && splitEdgesSet.Count > 0)
        {
            for (int f = 0; f < faces.Count; f++)
            {
                if (scope.Contains(f)) continue;
                var c = faces[f];
                for (int k = 0; k < c.Length; k++)
                    if (splitEdgesSet.Contains(MeshPlans.Key(c[k], c[(k + 1) % c.Length])))
                    {
                        neighbourSplit.Add(f);
                        break;
                    }
            }
        }

        for (int f = 0; f < faces.Count; f++)
        {
            var c = faces[f];
            if (neighbourSplit.Contains(f))
            {
                var expanded = new List<int>(c.Length + 2);
                for (int k = 0; k < c.Length; k++)
                {
                    int a = c[k], b = c[(k + 1) % c.Length];
                    expanded.Add(a);
                    if (splitEdgesSet.Contains(MeshPlans.Key(a, b)))
                    {
                        int mid = SplitEdge(a, b);
                        if (mid != a && mid != b) expanded.Add(mid);
                    }
                }
                if (expanded.Count > c.Length)
                {
                    remove.Add(f);
                    EmitPolygonSafe(expanded, At, f, add, strip: false);
                }
                continue;
            }

            if (scope != null && !scope.Contains(f)) continue;

            if (!crossingFaces.Contains(f))
            {
                // Entire face lies on one side (or on the plane).
                float avgD = c.Average(v => dist[v]);
                if (keep == BisectKeep.ClearPositive && avgD > PlaneEps) remove.Add(f);
                else if (keep == BisectKeep.ClearNegative && avgD < -PlaneEps) remove.Add(f);
                continue;
            }

            // Face crosses the plane: clip into positive and negative polygons.
            var posPoly = new List<int>(5);
            var negPoly = new List<int>(5);
            var onPlaneVerts = new List<int>(2);

            for (int k = 0; k < c.Length; k++)
            {
                int a = c[k], b = c[(k + 1) % c.Length];
                float da = dist[a], db = dist[b];
                bool aPos = da >= -PlaneEps, aNeg = da <= PlaneEps;
                if (aPos) AppendUnique(posPoly, a);
                if (aNeg) AppendUnique(negPoly, a);
                if (MathF.Abs(da) <= PlaneEps) AppendUnique(onPlaneVerts, a);

                if ((da > PlaneEps && db < -PlaneEps) || (da < -PlaneEps && db > PlaneEps))
                {
                    int m = SplitEdge(a, b);
                    AppendUnique(posPoly, m);
                    AppendUnique(negPoly, m);
                    AppendUnique(onPlaneVerts, m);
                }
            }

            CleanClosingDuplicate(posPoly);
            CleanClosingDuplicate(negPoly);

            remove.Add(f);
            if (keep != BisectKeep.ClearPositive && posPoly.Count >= 3)
                EmitPolygonSafe(posPoly, At, f, add, strip: false);
            if (keep != BisectKeep.ClearNegative && negPoly.Count >= 3)
                EmitPolygonSafe(negPoly, At, f, add, strip: false);

            if (capHole && keep != BisectKeep.SplitBoth && onPlaneVerts.Count >= 2)
            {
                // Record oriented cut edge on the kept polygon so the cap closes the loop with matching winding.
                var keptPoly = keep == BisectKeep.ClearPositive ? negPoly : posPoly;
                for (int i = 0; i < keptPoly.Count; i++)
                {
                    int u = keptPoly[i], v = keptPoly[(i + 1) % keptPoly.Count];
                    if (onPlaneVerts.Contains(u) && onPlaneVerts.Contains(v) && u != v)
                        cutSegments.Add((v, u, f)); // reverse of kept face's edge
                }
            }
        }

        if (remove.Count == 0)
            return MeshPlans.Rebuild.Fail("bisect plane does not cross any selected face");

        // Optional planar cap on open cut loops when one side was cleared.
        if (capHole && keep != BisectKeep.SplitBoth && cutSegments.Count >= 3)
        {
            Vector3 capNormal = keep == BisectKeep.ClearPositive ? n : -n;
            EmitCapsFromSegments(cutSegments, At, capNormal, add);
        }

        return new MeshPlans.Rebuild(remove, add, points, null);
    }

    // ---------- Interactive Knife Cut ----------

    /// Inserts knife cut segments across quads and triangles, welding shared edge crossings across adjacent faces
    /// and quadrangulating any 5-gons into clean 3/4-corner faces with zero degenerate normals.
    public static MeshPlans.Rebuild KnifeCut(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        IReadOnlyList<(int FaceIndex, Vector3 EnterPoint, Vector3 ExitPoint)> cuts)
    {
        if (cuts == null || cuts.Count == 0)
            return MeshPlans.Rebuild.Fail("draw a knife cut across at least one face");

        var points = new List<MeshPlans.NewPoint>();
        var edgeNewVerts = new Dictionary<(int, int), List<(float T, int Id)>>();
        Vector3 At(int v) => v < pos.Count ? pos[v] : points[v - pos.Count].P;

        int FindOrCreatePoint(Vector3 target, int[] face, out (int EdgeA, int EdgeB, float T)? onEdge)
        {
            onEdge = null;
            // 1. Snap to existing corner of this face if close.
            for (int k = 0; k < face.Length; k++)
                if (Vector3.Distance(pos[face[k]], target) <= 2e-4f) return face[k];

            // 2. Check if target lies on one of this face's edges (within 3 mm or closest edge).
            int bestK = -1;
            float bestDist = 3e-3f;
            float bestT = 0.5f;
            for (int k = 0; k < face.Length; k++)
            {
                int a = face[k], b = face[(k + 1) % face.Length];
                var ab = pos[b] - pos[a];
                float len2 = ab.LengthSquared();
                if (len2 < 1e-12f) continue;
                float t = Math.Clamp(Vector3.Dot(target - pos[a], ab) / len2, 0f, 1f);
                float d = Vector3.Distance(target, pos[a] + ab * t);
                if (d < bestDist) { bestDist = d; bestK = k; bestT = t; }
            }

            if (bestK >= 0)
            {
                int a = face[bestK], b = face[(bestK + 1) % face.Length];
                if (bestT <= 0.01f) return a;
                if (bestT >= 0.99f) return b;
                var key = MeshPlans.Key(a, b);
                float canonT = a == key.Item1 ? bestT : 1f - bestT;
                if (!edgeNewVerts.TryGetValue(key, out var list)) edgeNewVerts[key] = list = new();
                foreach (var (et, eid) in list)
                    if (MathF.Abs(et - canonT) <= 0.005f) { onEdge = (key.Item1, key.Item2, et); return eid; }
                int id = pos.Count + points.Count;
                var pt = Vector3.Lerp(pos[key.Item1], pos[key.Item2], canonT);
                points.Add(new MeshPlans.NewPoint(pt, new[] { (key.Item1, 1f - canonT), (key.Item2, canonT) }));
                list.Add((canonT, id));
                onEdge = (key.Item1, key.Item2, canonT);
                return id;
            }

            // 3. Interior face point (blended evenly across face corners).
            int interiorId = pos.Count + points.Count;
            float w = 1f / face.Length;
            points.Add(new MeshPlans.NewPoint(target, face.Select(v => (v, w)).ToArray()));
            return interiorId;
        }

        // Group cuts by face (support first valid cut per face cleanly; chain multiple cuts sequentially via sub-faces).
        var cutFaceMap = new Dictionary<int, List<(int EnterId, int ExitId)>>();
        foreach (var (fIdx, enterPt, exitPt) in cuts)
        {
            if (fIdx < 0 || fIdx >= faces.Count) continue;
            if (Vector3.DistanceSquared(enterPt, exitPt) < 1e-8f) continue;
            var face = faces[fIdx];
            int idA = FindOrCreatePoint(enterPt, face, out _);
            int idB = FindOrCreatePoint(exitPt, face, out _);
            if (idA == idB) continue;
            if (!cutFaceMap.TryGetValue(fIdx, out var segs)) cutFaceMap[fIdx] = segs = new();
            segs.Add((idA, idB));
        }

        if (cutFaceMap.Count == 0)
            return MeshPlans.Rebuild.Fail("knife cut did not cross any face");

        var remove = new List<int>();
        var add = new List<MeshPlans.NewFace>();

        for (int f = 0; f < faces.Count; f++)
        {
            var c = faces[f];
            bool hasCut = cutFaceMap.TryGetValue(f, out var segs);
            // Check if any edge of this face gained a split vertex from a neighbouring cut.
            bool edgeSplit = false;
            for (int k = 0; k < c.Length; k++)
                if (edgeNewVerts.ContainsKey(MeshPlans.Key(c[k], c[(k + 1) % c.Length]))) { edgeSplit = true; break; }

            if (!hasCut && !edgeSplit) continue;

            // Build expanded boundary loop including any split vertices inserted along edges.
            var ring = new List<int>(c.Length + 4);
            for (int k = 0; k < c.Length; k++)
            {
                int a = c[k], b = c[(k + 1) % c.Length];
                ring.Add(a);
                var key = MeshPlans.Key(a, b);
                if (edgeNewVerts.TryGetValue(key, out var list))
                {
                    var ordered = a == key.Item1
                        ? list.OrderBy(x => x.T).Select(x => x.Id)
                        : list.OrderByDescending(x => x.T).Select(x => x.Id);
                    foreach (int vid in ordered) AppendUnique(ring, vid);
                }
            }
            CleanClosingDuplicate(ring);

            if (!hasCut)
            {
                // Uncut neighbour sharing a split edge: quadrangulate/triangulate cleanly so zero T-junctions remain.
                remove.Add(f);
                EmitPolygonSafe(ring, At, f, add, strip: false);
                continue;
            }

            // Split `ring` sequentially by each knife segment on this face.
            var origNormal = MeshPlans.Newell(pos, c);
            var polys = new List<List<int>> { ring };
            foreach (var (u, v) in segs!)
            {
                var nextPolys = new List<List<int>>(polys.Count + 1);
                bool splitDone = false;
                foreach (var poly in polys)
                {
                    int iu = poly.IndexOf(u), iv = poly.IndexOf(v);
                    if (!splitDone && iu >= 0 && iv >= 0 && iu != iv)
                    {
                        int n = poly.Count;
                        bool adjacent = ((iu + 1) % n == iv) || ((iv + 1) % n == iu);
                        if (!adjacent)
                        {
                            var p1 = new List<int>();
                            for (int idx = iu; ; idx = (idx + 1) % n)
                            {
                                p1.Add(poly[idx]);
                                if (idx == iv) break;
                            }
                            var p2 = new List<int>();
                            for (int idx = iv; ; idx = (idx + 1) % n)
                            {
                                p2.Add(poly[idx]);
                                if (idx == iu) break;
                            }
                            if (p1.Count >= 3 && p2.Count >= 3)
                            {
                                nextPolys.Add(p1);
                                nextPolys.Add(p2);
                                splitDone = true;
                                continue;
                            }
                        }
                    }
                    else if (!splitDone && (iu >= 0 || iv >= 0))
                    {
                        // Cut ends inside the face: fan from the interior point only if all fan tris keep face winding!
                        int interior = iu < 0 ? u : v;
                        if (poly.Count >= 3 && !poly.Contains(interior))
                        {
                            bool windingOk = true;
                            for (int k = 0; k < poly.Count; k++)
                            {
                                var pa = At(poly[k]);
                                var pb = At(poly[(k + 1) % poly.Count]);
                                var pi = At(interior);
                                var tn = Vector3.Cross(pb - pa, pi - pa);
                                if (tn.LengthSquared() < 1e-14f || (origNormal.LengthSquared() > 1e-14f && Vector3.Dot(tn, origNormal) <= 0f))
                                {
                                    windingOk = false;
                                    break;
                                }
                            }
                            if (windingOk)
                            {
                                for (int k = 0; k < poly.Count; k++)
                                    nextPolys.Add(new List<int> { poly[k], poly[(k + 1) % poly.Count], interior });
                                splitDone = true;
                                continue;
                            }
                        }
                    }
                    nextPolys.Add(poly);
                }
                polys = nextPolys;
            }

            // Never remove and re-create an unchanged face with identical vertex set (collides with EditMesh.CreateFace!).
            if (!edgeSplit && polys.Count == 1 && polys[0].Count == c.Length && new HashSet<int>(polys[0]).SetEquals(c))
                continue;

            int beforeAdd = add.Count;
            foreach (var poly in polys)
                EmitPolygonSafe(poly, At, f, add, strip: false);
            if (add.Count > beforeAdd)
                remove.Add(f);
        }

        return remove.Count == 0
            ? MeshPlans.Rebuild.Fail("knife cut produced no changes")
            : new MeshPlans.Rebuild(remove, add, points, null);
    }

    // ---------- Symmetrize Mesh (+X <-> -X) ----------

    /// Slices the mesh cleanly along X = 0, keeps only the source side (`positiveToNegative`: keeps X >= 0 and
    /// mirrors to -X; false: keeps X <= 0 and mirrors to +X), mirrors vertices & reversed-winding faces across X = 0,
    /// and welds centerline vertices within `weldTolerance`.
    public static MeshPlans.Rebuild Symmetrize(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        bool positiveToNegative = true,
        float weldTolerance = 0.0005f)
    {
        if (faces.Count == 0 || pos.Count < 3)
            return MeshPlans.Rebuild.Fail("mesh has no faces to symmetrize");

        float tol = MathF.Max(1e-5f, weldTolerance);
        // Step 1: Bisect along X = 0 and discard the target side (keeping the source half).
        var keepMode = positiveToNegative ? BisectKeep.ClearNegative : BisectKeep.ClearPositive;
        var halfPlan = Bisect(pos, faces, scopeFaces: null, Vector3.Zero, Vector3.UnitX, keepMode, capHole: false);

        // Build intermediate half-mesh (even if no face crossed X=0, we still mirror the source half!).
        var halfPos = pos.ToList();
        var halfFaces = new List<(int[] Corners, int Source)>();
        var halfBlends = new Dictionary<int, (int V, float W)[]>();

        if (halfPlan.Why == null)
        {
            foreach (var np in halfPlan.Points)
            {
                halfBlends[halfPos.Count] = np.Blend;
                halfPos.Add(np.P);
            }
            var removedSet = halfPlan.Remove.ToHashSet();
            for (int f = 0; f < faces.Count; f++)
                if (!removedSet.Contains(f))
                    halfFaces.Add((faces[f], f));
            foreach (var nf in halfPlan.Add)
                halfFaces.Add((nf.Corners, nf.Source));
        }
        else
        {
            // Nothing crossed X = 0: keep only faces on the source side.
            for (int f = 0; f < faces.Count; f++)
            {
                float avgX = faces[f].Average(v => pos[v].X);
                if (positiveToNegative ? avgX >= -tol : avgX <= tol)
                    halfFaces.Add((faces[f], f));
            }
        }

        if (halfFaces.Count == 0)
            return MeshPlans.Rebuild.Fail(positiveToNegative ? "no faces found on the +X side" : "no faces found on the -X side");

        // Step 2: Rebuild complete symmetric mesh (remove all old faces, emit source half + mirrored half with welded centerline).
        var outPoints = new List<MeshPlans.NewPoint>();
        var vertMap = new Dictionary<int, int>(); // halfPos index -> final vertex index
        var mirrorMap = new Dictionary<int, int>(); // halfPos index -> mirrored vertex index

        int MapSourceVert(int v)
        {
            if (vertMap.TryGetValue(v, out int mapped)) return mapped;
            var p = halfPos[v];
            bool onCenter = MathF.Abs(p.X) <= tol;
            if (v < pos.Count && (!onCenter || p.X == 0f))
            {
                vertMap[v] = v;
                return v;
            }
            var snapped = onCenter ? new Vector3(0f, p.Y, p.Z) : p;
            var blend = v < pos.Count ? new[] { (v, 1f) } : halfBlends[v];
            int id = pos.Count + outPoints.Count;
            outPoints.Add(new MeshPlans.NewPoint(snapped, blend));
            vertMap[v] = id;
            return id;
        }

        int MapMirrorVert(int v)
        {
            if (mirrorMap.TryGetValue(v, out int m)) return m;
            var p = halfPos[v];
            if (MathF.Abs(p.X) <= tol)
            {
                int centerId = MapSourceVert(v);
                mirrorMap[v] = centerId;
                return centerId;
            }
            var mirrored = new Vector3(-p.X, p.Y, p.Z);
            var blend = v < pos.Count ? new[] { (v, 1f) } : halfBlends[v];
            int id = pos.Count + outPoints.Count;
            outPoints.Add(new MeshPlans.NewPoint(mirrored, blend));
            mirrorMap[v] = id;
            return id;
        }

        var keptOriginalFaces = new HashSet<int>();
        var outAdd = new List<MeshPlans.NewFace>(halfFaces.Count * 2);
        Vector3 OutAt(int v) => v < pos.Count ? pos[v] : outPoints[v - pos.Count].P;

        foreach (var (corners, source) in halfFaces)
        {
            var srcCorners = corners.Select(MapSourceVert).ToArray();
            // If this source-side face is completely unchanged from original `faces[source]`, keep it in place
            // instead of removing and re-creating the identical face (which collides in EditMesh.CreateFace!).
            if (source >= 0 && source < faces.Count && srcCorners.SequenceEqual(faces[source]) && keptOriginalFaces.Add(source))
            {
                // Kept intact in mesh; only emit its mirrored partner below.
            }
            else if (srcCorners.Distinct().Count() == srcCorners.Length && !IsDegenerateFace(srcCorners, OutAt))
            {
                outAdd.Add(new MeshPlans.NewFace(srcCorners, source) { Strip = true });
            }

            var mirCorners = corners.Select(MapMirrorVert).Reverse().ToArray();
            if (mirCorners.Distinct().Count() == mirCorners.Length && !IsDegenerateFace(mirCorners, OutAt))
                outAdd.Add(new MeshPlans.NewFace(mirCorners, source) { Strip = true });
        }

        var outRemove = Enumerable.Range(0, faces.Count).Where(f => !keptOriginalFaces.Contains(f)).ToList();
        if (outAdd.Count == 0 && outRemove.Count == 0)
            return MeshPlans.Rebuild.Fail("mesh is already symmetric");

        return new MeshPlans.Rebuild(outRemove, outAdd, outPoints, null);
    }

    // ---------- Tris-to-Quads ----------

    /// Pairs adjacent coplanar triangles into convex quads sorted by best rectangularity + smallest dihedral angle.
    public static MeshPlans.Rebuild TrisToQuads(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        ICollection<int>? scopeFaces,
        float maxAngleDeg = 30f)
    {
        var scope = scopeFaces is { Count: > 0 } ? scopeFaces.Where(f => f >= 0 && f < faces.Count).ToHashSet() : null;
        float cosLimit = MathF.Cos(Math.Clamp(maxAngleDeg, 0.5f, 89f) * (MathF.PI / 180f));
        var edgeFaces = MeshPlans.EdgeFaces(faces);

        var candidates = new List<(float Score, int F1, int F2, int[] Quad)>();
        foreach (var (edge, owners) in edgeFaces)
        {
            if (owners.Count != 2) continue;
            int f1 = owners[0], f2 = owners[1];
            if (scope != null && (!scope.Contains(f1) || !scope.Contains(f2))) continue;
            var c1 = faces[f1]; var c2 = faces[f2];
            if (c1.Length != 3 || c2.Length != 3) continue;

            var n1 = MeshPlans.Newell(pos, c1);
            var n2 = MeshPlans.Newell(pos, c2);
            if (n1.LengthSquared() < 1e-16f || n2.LengthSquared() < 1e-16f) continue;
            var u1 = Vector3.Normalize(n1);
            var u2 = Vector3.Normalize(n2);
            float cos = Vector3.Dot(u1, u2);
            if (cos < cosLimit) continue;

            // Find shared edge direction in c1 (a -> b) and opposite vertices o1, o2.
            int k1 = -1;
            for (int k = 0; k < 3; k++)
                if (MeshPlans.Key(c1[k], c1[(k + 1) % 3]) == edge) { k1 = k; break; }
            if (k1 < 0) continue;
            int a = c1[k1], b = c1[(k1 + 1) % 3], o1 = c1[(k1 + 2) % 3];
            int k2 = Array.IndexOf(c2, b);
            if (k2 < 0 || c2[(k2 + 1) % 3] != a) continue; // inconsistent winding
            int o2 = c2[(k2 + 2) % 3];
            if (o1 == o2) continue;

            // Merged quad runs a -> o2 -> b -> o1 (preserving c1/c2 winding).
            var quad = new[] { a, o2, b, o1 };
            var qN = MeshPlans.Newell(pos, quad);
            if (qN.LengthSquared() < 1e-16f) continue;
            if (!IsStrictlyConvexQuad(pos[quad[0]], pos[quad[1]], pos[quad[2]], pos[quad[3]], qN)) continue;
            if (MeshPlans.SidesCross(pos[quad[0]], pos[quad[1]], pos[quad[2]], pos[quad[3]], qN)) continue;
            if (MeshPlans.ZeroNormal(pos[quad[0]], pos[quad[1]], pos[quad[2]])) continue;

            // Score: prefer coplanar (cos -> 1) and rectangular corners (dot of adjacent edges -> 0).
            float rectPenalty = 0f;
            for (int i = 0; i < 4; i++)
            {
                var ePrev = Vector3.Normalize(pos[quad[(i + 3) % 4]] - pos[quad[i]]);
                var eNext = Vector3.Normalize(pos[quad[(i + 1) % 4]] - pos[quad[i]]);
                rectPenalty += MathF.Abs(Vector3.Dot(ePrev, eNext));
            }
            float score = (1f - cos) * 4f + rectPenalty * 0.25f;
            candidates.Add((score, f1, f2, quad));
        }

        if (candidates.Count == 0)
            return MeshPlans.Rebuild.Fail("no coplanar adjacent triangle pairs found within the angle limit");

        candidates.Sort((x, y) => x.Score.CompareTo(y.Score));
        var used = new HashSet<int>();
        var remove = new List<int>();
        var add = new List<MeshPlans.NewFace>();
        foreach (var (_, f1, f2, quad) in candidates)
        {
            if (used.Contains(f1) || used.Contains(f2)) continue;
            used.Add(f1);
            used.Add(f2);
            remove.Add(f1);
            remove.Add(f2);
            add.Add(new MeshPlans.NewFace(quad, f1));
        }

        return remove.Count == 0
            ? MeshPlans.Rebuild.Fail("no triangle pairs could be merged into convex quads")
            : new MeshPlans.Rebuild(remove, add, new(), null);
    }

    // ---------- Poke Face ----------

    /// Replaces each selected face with N triangles meeting at a new apex vertex at `centroid + faceNormal * offsetMeters`.
    public static MeshPlans.Rebuild PokeFaces(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        ICollection<int> selectedFaces,
        float offsetMeters = 0f)
    {
        if (selectedFaces == null || selectedFaces.Count == 0)
            return MeshPlans.Rebuild.Fail("select at least one face to poke");
        if (!float.IsFinite(offsetMeters))
            return MeshPlans.Rebuild.Fail("poke offset must be finite");

        var remove = new List<int>();
        var add = new List<MeshPlans.NewFace>();
        var points = new List<MeshPlans.NewPoint>();

        foreach (int f in selectedFaces.Distinct())
        {
            if (f < 0 || f >= faces.Count) continue;
            var c = faces[f];
            if (c.Length < 3) continue;
            var center = MeshPlans.Middle(pos, c);
            var n = MeshPlans.Newell(pos, c);
            var unitN = n.LengthSquared() > 1e-16f ? Vector3.Normalize(n) : Vector3.UnitY;
            var apex = center + unitN * offsetMeters;

            int apexId = pos.Count + points.Count;
            float w = 1f / c.Length;
            points.Add(new MeshPlans.NewPoint(apex, c.Select(v => (v, w)).ToArray()));

            remove.Add(f);
            for (int k = 0; k < c.Length; k++)
            {
                int a = c[k], b = c[(k + 1) % c.Length];
                add.Add(new MeshPlans.NewFace(new[] { a, b, apexId }, f) { Strip = MathF.Abs(offsetMeters) > 1e-5f });
            }
        }

        return remove.Count == 0
            ? MeshPlans.Rebuild.Fail("no valid faces selected to poke")
            : new MeshPlans.Rebuild(remove, add, points, null);
    }

    // ---------- Polygon Quadrangulation & Validation Helpers ----------

    /// Emits 3- or 4-corner faces ONLY for any polygon `poly` (3, 4, 5, 6+ corners), auto-splitting 5-gons
    /// into 1 clean Quad + Triangle(s) and splitting collinear quads so 0 `ZeroNormal` faces are ever emitted.
    static void EmitPolygonSafe(List<int> poly, Func<int, Vector3> at, int sourceFace, List<MeshPlans.NewFace> add, bool strip)
    {
        if (poly.Count < 3) return;
        if (poly.Count == 3)
        {
            var tri = poly.ToArray();
            if (!MeshPlans.ZeroNormal(at(tri[0]), at(tri[1]), at(tri[2])))
                add.Add(new MeshPlans.NewFace(tri, sourceFace) { Strip = strip });
            return;
        }
        if (poly.Count == 4)
        {
            EmitQuadOrTris(poly[0], poly[1], poly[2], poly[3], at, sourceFace, add, strip);
            return;
        }

        // 5+ corners: peel best-angle convex quads until <= 4 corners remain (e.g., 5-gon -> 1 Quad + 1 Tri).
        var work = new List<int>(poly);
        var polyN = PolygonNormal(work, at);
        int guard = 0;
        while (work.Count > 4 && guard++ < 32)
        {
            int bestI = -1;
            float bestScore = float.NegativeInfinity;
            int m = work.Count;
            for (int i = 0; i < m; i++)
            {
                int v0 = work[i], v1 = work[(i + 1) % m], v2 = work[(i + 2) % m], v3 = work[(i + 3) % m];
                var qn = Vector3.Cross(at(v1) - at(v0), at(v2) - at(v0)) + Vector3.Cross(at(v2) - at(v0), at(v3) - at(v0));
                if (qn.LengthSquared() < 1e-16f) continue;
                if (polyN.LengthSquared() > 1e-16f && Vector3.Dot(qn, polyN) <= 0f) continue;
                if (!IsStrictlyConvexQuad(at(v0), at(v1), at(v2), at(v3), qn)) continue;
                if (MeshPlans.ZeroNormal(at(v0), at(v1), at(v2))) continue;
                float score = qn.Length();
                if (score > bestScore) { bestScore = score; bestI = i; }
            }

            if (bestI >= 0)
            {
                int m2 = work.Count;
                int v0 = work[bestI], v1 = work[(bestI + 1) % m2], v2 = work[(bestI + 2) % m2], v3 = work[(bestI + 3) % m2];
                EmitQuadOrTris(v0, v1, v2, v3, at, sourceFace, add, strip);
                // Remove middle two vertices v1 and v2; edge v0 -> v3 stays for remaining polygon.
                var next = new List<int>(m2 - 2);
                for (int k = 0; k < m2; k++)
                {
                    int idx = (bestI + k) % m2;
                    if (k == 1 || k == 2) continue;
                    next.Add(work[idx]);
                }
                work = next;
            }
            else
            {
                // Fallback ear-clip one triangle to reduce vertex count safely.
                int v0 = work[0], v1 = work[1], v2 = work[2];
                if (!MeshPlans.ZeroNormal(at(v0), at(v1), at(v2)))
                    add.Add(new MeshPlans.NewFace(new[] { v0, v1, v2 }, sourceFace) { Strip = strip });
                work.RemoveAt(1);
            }
        }

        if (work.Count == 4)
            EmitQuadOrTris(work[0], work[1], work[2], work[3], at, sourceFace, add, strip);
        else if (work.Count == 3 && !MeshPlans.ZeroNormal(at(work[0]), at(work[1]), at(work[2])))
            add.Add(new MeshPlans.NewFace(work.ToArray(), sourceFace) { Strip = strip });
    }

    static void EmitQuadOrTris(int a, int b, int c, int d, Func<int, Vector3> at, int sourceFace, List<MeshPlans.NewFace> add, bool strip)
    {
        Vector3 pa = at(a), pb = at(b), pc = at(c), pd = at(d);
        var n = Vector3.Cross(pb - pa, pc - pa) + Vector3.Cross(pc - pa, pd - pa);
        if (n.LengthSquared() < 1e-18f) return;

        // If first 3 corners are nearly collinear (`ZeroNormal`) or quad is non-convex/bowtie, split into valid triangles!
        if (!MeshPlans.ZeroNormal(pa, pb, pc) && !MeshPlans.SidesCross(pa, pb, pc, pd, n))
        {
            add.Add(new MeshPlans.NewFace(new[] { a, b, c, d }, sourceFace) { Strip = strip });
            return;
        }
        // Try rotating quad start corner by 1 so first 3 corners are non-collinear.
        if (!MeshPlans.ZeroNormal(pb, pc, pd) && !MeshPlans.SidesCross(pb, pc, pd, pa, n))
        {
            add.Add(new MeshPlans.NewFace(new[] { b, c, d, a }, sourceFace) { Strip = strip });
            return;
        }
        // Split into triangles along whichever diagonal produces non-zero normals.
        if (!MeshPlans.ZeroNormal(pa, pb, pc)) add.Add(new MeshPlans.NewFace(new[] { a, b, c }, sourceFace) { Strip = strip });
        if (!MeshPlans.ZeroNormal(pa, pc, pd)) add.Add(new MeshPlans.NewFace(new[] { a, c, d }, sourceFace) { Strip = strip });
    }

    static void EmitCapsFromSegments(List<(int A, int B, int SourceFace)> segs, Func<int, Vector3> at, Vector3 capNormal, List<MeshPlans.NewFace> add)
    {
        var next = new Dictionary<int, (int To, int Src)>();
        foreach (var (a, b, src) in segs) next.TryAdd(a, (b, src));
        var visited = new HashSet<int>();
        foreach (int start in next.Keys)
        {
            if (visited.Contains(start)) continue;
            var loop = new List<int>();
            int cur = start, src = next[start].Src;
            while (visited.Add(cur))
            {
                loop.Add(cur);
                if (!next.TryGetValue(cur, out var nx)) break;
                cur = nx.To;
                if (cur == start) break;
            }
            if (cur != start || loop.Count < 3) continue;
            var ln = PolygonNormal(loop, at);
            if (ln.LengthSquared() > 1e-16f && Vector3.Dot(ln, capNormal) < 0f) loop.Reverse();
            EmitPolygonSafe(loop, at, src, add, strip: true);
        }
    }

    static Vector3 PolygonNormal(IReadOnlyList<int> poly, Func<int, Vector3> at)
    {
        var n = Vector3.Zero;
        if (poly.Count < 3) return n;
        var o = at(poly[0]);
        for (int k = 1; k + 1 < poly.Count; k++) n += Vector3.Cross(at(poly[k]) - o, at(poly[k + 1]) - o);
        return n;
    }

    static bool IsStrictlyConvexQuad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 n)
    {
        return Vector3.Dot(Vector3.Cross(b - a, c - b), n) > 0f
            && Vector3.Dot(Vector3.Cross(c - b, d - c), n) > 0f
            && Vector3.Dot(Vector3.Cross(d - c, a - d), n) > 0f
            && Vector3.Dot(Vector3.Cross(a - d, b - a), n) > 0f;
    }

    static bool IsDegenerateFace(int[] c, Func<int, Vector3> at) =>
        c.Length < 3 || MeshPlans.ZeroNormal(at(c[0]), at(c[1]), at(c[2]));

    static void AppendUnique(List<int> list, int v)
    {
        if (list.Count == 0 || list[^1] != v) list.Add(v);
    }

    static void CleanClosingDuplicate(List<int> list)
    {
        while (list.Count > 1 && list[^1] == list[0]) list.RemoveAt(list.Count - 1);
    }

    static bool Finite(Vector3 p) => float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z);
}
