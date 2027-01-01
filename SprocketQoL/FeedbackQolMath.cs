using System.Numerics;

namespace SprocketQoL;

/// Pure math and geometry helpers for Sprocket-Feedback QoL features (#2, #3, #5, #6, #7), tested offline.
internal static class FeedbackQolMath
{
    /// #2: Formats structure W × H × L in whole millimetres (1 mm precision), or "" if non-finite.
    internal static string FormatStructureSizeMm(float widthM, float heightM, float lengthM)
    {
        if (!float.IsFinite(widthM) || !float.IsFinite(heightM) || !float.IsFinite(lengthM)) return "";
        if (widthM < 0 || heightM < 0 || lengthM < 0) return "";
        int w = (int)MathF.Round(widthM * 1000f);
        int h = (int)MathF.Round(heightM * 1000f);
        int l = (int)MathF.Round(lengthM * 1000f);
        return $"{w} × {h} × {l} mm";
    }

    /// #3: Computes hull belly to track bottom ground clearance in millimetres.
    internal static bool TryGroundClearanceMm(float hullMinY, float trackMinY, out float clearanceMm)
    {
        clearanceMm = 0f;
        if (!float.IsFinite(hullMinY) || !float.IsFinite(trackMinY)) return false;
        clearanceMm = (hullMinY - trackMinY) * 1000f;
        return float.IsFinite(clearanceMm);
    }

    internal static string FormatGroundClearance(float clearanceMm)
    {
        if (!float.IsFinite(clearanceMm)) return "";
        int mm = (int)MathF.Round(clearanceMm);
        if (mm < 0) return $"0 mm (hull {-mm} mm below tracks)";
        return $"{mm} mm ({clearanceMm / 10f:0.0} cm)";
    }

    const float StandardGravity = 9.80665f;
    const float PsiPerKpa = 0.14503774f;

    /// Computes nominal ground pressure from total vehicle mass (kg) and total track ground-contact area (m²).
    internal static bool TryGroundPressure(float massKg, float contactAreaM2, out float kPa, out float kgPerCm2, out float psi)
    {
        kPa = kgPerCm2 = psi = 0f;
        if (!float.IsFinite(massKg) || !float.IsFinite(contactAreaM2) || massKg <= 0f || contactAreaM2 <= 0f) return false;
        kPa = massKg * StandardGravity / (contactAreaM2 * 1000f);
        kgPerCm2 = massKg / (contactAreaM2 * 10000f);
        psi = kPa * PsiPerKpa;
        return float.IsFinite(kPa) && float.IsFinite(kgPerCm2) && float.IsFinite(psi);
    }

    internal static string FormatGroundPressure(float massKg, float contactAreaM2)
    {
        if (!TryGroundPressure(massKg, contactAreaM2, out float kPa, out float kgPerCm2, out float psi)) return "";
        return $"{kPa:0.#} kPa ({kgPerCm2:0.00} kg/cm², {psi:0.#} psi)";
    }

    /// #5: World-space length of a hovered edge in millimetres, or null if non-finite.
    internal static float? HoverEdgeLengthMm(Vector3 a, Vector3 b)
    {
        if (!Finite(a) || !Finite(b)) return null;
        float mm = Vector3.Distance(a, b) * 1000f;
        return float.IsFinite(mm) ? mm : null;
    }

    /// #5: Slope angle from horizontal in degrees (0° = flat horizontal roof/floor, 90° = vertical wall).
    internal static float? HoverFaceSlopeDegrees(Vector3 normal)
    {
        if (!Finite(normal)) return null;
        float lenSq = normal.LengthSquared();
        if (!float.IsFinite(lenSq) || lenSq < 1e-12f) return null;
        float ny = Math.Clamp(MathF.Abs(normal.Y) / MathF.Sqrt(lenSq), 0f, 1f);
        float deg = MathF.Acos(ny) * (180f / MathF.PI);
        return float.IsFinite(deg) ? deg : null;
    }

    /// #6: Clamps and snaps the track final drive ratio (0.1..20.0, step 0.05).
    internal static float ClampFinalDrive(float value, float step = 0.05f)
    {
        if (!float.IsFinite(value)) return 1f;
        float clamped = Math.Clamp(value, 0.1f, 20f);
        if (step > 0 && float.IsFinite(step))
            clamped = MathF.Round(clamped / step) * step;
        return Math.Clamp(clamped, 0.1f, 20f);
    }

    static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}

/// #7: Pure rivet mirror diffing and face matching for Symmetry mode, tested offline.
internal static class RivetMirrorMath
{
    internal const int MaxMirrorEditsPerOp = 4096;

    internal sealed record Node(int Index, Vector3 Pos, int FaceIndex, byte Profile, int Next, int Prev, bool IsGenerated = false);
    internal sealed record AddedNode(int SourceIndex, Vector3 MirroredPos, int MirroredFaceIndex, byte Profile);
    internal sealed record MirrorConnection(int A, int B, bool AIsNew, bool BIsNew);
    internal sealed record MovedNode(int PartnerIndex, Vector3 MirroredPos, int MirroredFaceIndex);
    internal sealed record Plan(List<AddedNode> Adds, List<MirrorConnection> Connects, List<int> Deletes, List<MovedNode> Moves);

    internal static Plan EmptyPlan() => new(new(), new(), new(), new());

    internal static Vector3 MirrorX(Vector3 p) => new(-p.X, p.Y, p.Z);

    /// Finds the mirrored face index by matching the mirrored centroid of `sourceFaceIndex` within `faceTol` (10 mm).
    /// Returns -1 when no symmetric face exists (prevents clamping onto an unrelated face).
    internal static int FindMirrorFace(int sourceFaceIndex, Vector3 mirroredPos, IReadOnlyList<Vector3> faceCentroids, float faceTol = 0.01f)
    {
        if (faceCentroids.Count == 0 || sourceFaceIndex < 0 || sourceFaceIndex >= faceCentroids.Count) return -1;
        Vector3 target = MirrorX(faceCentroids[sourceFaceIndex]);
        int best = -1;
        float bestDistSq = faceTol * faceTol;
        for (int i = 0; i < faceCentroids.Count; i++)
        {
            float d = Vector3.DistanceSquared(faceCentroids[i], target);
            if (d <= bestDistSq) { bestDistSq = d; best = i; }
        }
        return best;
    }

    /// Finds the mirrored face index: tries centroid match first, then falls back to 3D point-in-face + mirrored-normal
    /// matching (`20°` normal cone, `pointPlaneTol` plane distance) so centered X=0 glacis/roof plates and
    /// asymmetrically Boolean-cut plates mirror reliably!
    internal static int FindMirrorFaceWithFallback(
        int sourceFaceIndex,
        Vector3 mirroredPos,
        IReadOnlyList<Vector3> faceCentroids,
        IReadOnlyList<RivetBuilderMath.FacePoly>? allFaces = null,
        float faceTol = 0.01f,
        float pointPlaneTol = 0.006f)
    {
        int byCentroid = FindMirrorFace(sourceFaceIndex, mirroredPos, faceCentroids, faceTol);
        if (byCentroid >= 0)
        {
            // If allFaces is provided, verify the centroid-matched face actually contains mirroredPos
            // (or fallback if an asymmetric Boolean cut shifted centroids).
            if (allFaces == null) return byCentroid;
            for (int i = 0; i < allFaces.Count; i++)
                if (allFaces[i].FaceIndex == byCentroid && RivetBuilderMath.PointInFacePoly(allFaces[i], mirroredPos, pointPlaneTol, 0.004f))
                    return byCentroid;
        }
        if (allFaces == null || allFaces.Count == 0) return byCentroid;

        Vector3? expectedNormal = null;
        for (int i = 0; i < allFaces.Count; i++)
        {
            if (allFaces[i].FaceIndex == sourceFaceIndex)
            {
                var n = allFaces[i].Normal;
                if (n.LengthSquared() > 1e-10f)
                    expectedNormal = Vector3.Normalize(MirrorX(n));
                break;
            }
        }

        float minDot = MathF.Cos(20f * (MathF.PI / 180f));
        int bestFace = -1;
        float bestPlaneDist = pointPlaneTol;

        for (int i = 0; i < allFaces.Count; i++)
        {
            var f = allFaces[i];
            if (f.Corners.Length < 3) continue;
            var fn = f.Normal.LengthSquared() > 1e-10f ? Vector3.Normalize(f.Normal) : Vector3.UnitY;
            if (expectedNormal is { } exp && Vector3.Dot(fn, exp) < minDot) continue;
            if (!RivetBuilderMath.PointInFacePoly(f, mirroredPos, pointPlaneTol, 0.004f)) continue;
            float pd = MathF.Abs(Vector3.Dot(mirroredPos - f.Corners[0], fn));
            if (pd <= bestPlaneDist)
            {
                bestPlaneDist = pd;
                bestFace = f.FaceIndex;
            }
        }
        return bestFace >= 0 ? bestFace : byCentroid;
    }

    internal static Plan Compute(
        IReadOnlyList<Node> initial,
        IReadOnlyList<Node> final,
        IReadOnlyList<Vector3> faceCentroids,
        float posTol = 0.002f,
        float centerTol = 0.002f,
        float faceTol = 0.01f,
        IReadOnlyList<RivetBuilderMath.FacePoly>? allFaces = null)
    {
        float posTolSq = posTol * posTol;
        var adds = new List<AddedNode>();
        var connects = new List<MirrorConnection>();
        var deletes = new List<int>();
        var moves = new List<MovedNode>();

        // Never mirror auto-generated rivets.
        var initManual = initial.Where(n => !n.IsGenerated).ToList();
        var finalManual = final.Where(n => !n.IsGenerated).ToList();

        int FindNear(IReadOnlyList<Node> list, Vector3 pos, int excludeIndex = -1)
        {
            int best = -1;
            float bestD = posTolSq;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Index == excludeIndex) continue;
                float d = Vector3.DistanceSquared(list[i].Pos, pos);
                if (d <= bestD) { bestD = d; best = list[i].Index; }
            }
            return best;
        }

        // Map source node index -> (mirrored index or add-slot index, isNew)
        var mirrorOf = new Dictionary<int, (int Id, bool IsNew)>();
        var initialByIndex = initManual.ToDictionary(n => n.Index);
        var finalByIndex = finalManual.ToDictionary(n => n.Index);

        // 1. Detect Moves FIRST so moved nodes are excluded from Adds and Deletes (preserving partner connections).
        var movedSources = new HashSet<int>();
        var movedPartners = new HashSet<int>();
        foreach (var n in finalManual)
        {
            if (!initialByIndex.TryGetValue(n.Index, out var old)) continue;
            if (Vector3.DistanceSquared(old.Pos, n.Pos) <= 0.0005f * 0.0005f) continue;
            movedSources.Add(n.Index);
            if (MathF.Abs(old.Pos.X) <= centerTol && MathF.Abs(n.Pos.X) <= centerTol) continue;
            var mp = MirrorX(n.Pos);
            // Already mirrored (e.g. Redo or symmetric edit): skip queuing a duplicate move.
            int alreadyAtMirror = FindNear(finalManual, mp, excludeIndex: n.Index);
            if (alreadyAtMirror >= 0) { movedPartners.Add(alreadyAtMirror); continue; }
            int partner = FindNear(finalManual, MirrorX(old.Pos), excludeIndex: n.Index);
            if (partner < 0 || !movedPartners.Add(partner)) continue;
            int mirrorFace = FindMirrorFaceWithFallback(n.FaceIndex, mp, faceCentroids, allFaces, faceTol);
            if (mirrorFace < 0) continue;
            moves.Add(new MovedNode(partner, mp, mirrorFace));
        }

        // 2. Added nodes (present in final, no initial node at that position, and not a moved node)
        foreach (var n in finalManual)
        {
            if (movedSources.Contains(n.Index) || movedPartners.Contains(n.Index)) continue;
            if (FindNear(initManual, n.Pos) >= 0) continue;
            if (MathF.Abs(n.Pos.X) <= centerTol) continue;
            var mp = MirrorX(n.Pos);
            int existingMirror = FindNear(finalManual, mp, excludeIndex: n.Index);
            if (existingMirror >= 0)
            {
                mirrorOf[n.Index] = (existingMirror, false);
                continue;
            }
            // Deduplicate against already-queued adds so two close points can never spawn duplicate rivets.
            int queuedIdx = -1;
            for (int i = 0; i < adds.Count; i++)
                if (Vector3.DistanceSquared(adds[i].MirroredPos, mp) <= posTolSq) { queuedIdx = i; break; }
            if (queuedIdx >= 0)
            {
                mirrorOf[n.Index] = (queuedIdx, true);
                continue;
            }
            int mirrorFace = FindMirrorFaceWithFallback(n.FaceIndex, mp, faceCentroids, allFaces, faceTol);
            if (mirrorFace < 0) continue;
            int addSlot = adds.Count;
            adds.Add(new AddedNode(n.Index, mp, mirrorFace, n.Profile));
            mirrorOf[n.Index] = (addSlot, true);
        }

        // 3. Mirror connections among newly added nodes (or from a newly added node to an existing mirrored node)
        var seenEdges = new HashSet<(int, bool, int, bool)>();
        foreach (var added in adds)
        {
            if (!finalByIndex.TryGetValue(added.SourceIndex, out var src)) continue;
            foreach (int neighbor in new[] { src.Next, src.Prev })
            {
                if (neighbor < 0 || !finalByIndex.TryGetValue(neighbor, out var nb)) continue;
                (int Id, bool IsNew) target;
                if (mirrorOf.TryGetValue(neighbor, out var mapped)) target = mapped;
                else if (MathF.Abs(nb.Pos.X) <= centerTol) target = (neighbor, false);
                else
                {
                    int ex = FindNear(finalManual, MirrorX(nb.Pos), excludeIndex: neighbor);
                    if (ex < 0) continue;
                    target = (ex, false);
                }
                var a = mirrorOf[added.SourceIndex];
                if (a == target) continue;
                var key = (a.Id, a.IsNew, target.Id, target.IsNew);
                var rev = (target.Id, target.IsNew, a.Id, a.IsNew);
                if (seenEdges.Add(key) && seenEdges.Add(rev))
                    connects.Add(new MirrorConnection(a.Id, target.Id, a.IsNew, target.IsNew));
            }
        }

        // 4. Deleted nodes (present in initial, absent in final, and not a moved node)
        var deletedSet = new HashSet<int>();
        foreach (var n in initManual)
        {
            if (movedSources.Contains(n.Index) || movedPartners.Contains(n.Index)) continue;
            if (FindNear(finalManual, n.Pos) >= 0) continue;
            if (MathF.Abs(n.Pos.X) <= centerTol) continue;
            int partner = FindNear(finalManual, MirrorX(n.Pos));
            if (partner >= 0 && !movedPartners.Contains(partner) && deletedSet.Add(partner))
                deletes.Add(partner);
        }

        // Hard safety cap: abort cleanly rather than ever flooding a mesh with runaway edits.
        if (adds.Count + deletes.Count + moves.Count > MaxMirrorEditsPerOp)
            return EmptyPlan();

        return new Plan(adds, connects, deletes, moves);
    }
}
