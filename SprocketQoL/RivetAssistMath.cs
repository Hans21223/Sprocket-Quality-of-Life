using System.Numerics;

namespace SprocketQoL;

/// Pure math for Rivet Preview and Rivet Snap (zero Unity dependencies, tested offline).
internal static class RivetAssistMath
{
    internal static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    /// Projects point `p` onto the plane `(planeOrigin, planeNormal)`.
    internal static Vector3 ProjectToPlane(Vector3 p, Vector3 planeOrigin, Vector3 planeNormal)
    {
        if (!Finite(p) || !Finite(planeOrigin) || !Finite(planeNormal)) return p;
        float lenSq = planeNormal.LengthSquared();
        if (!float.IsFinite(lenSq) || lenSq < 1e-12f) return p;
        Vector3 n = planeNormal / MathF.Sqrt(lenSq);
        return p - n * Vector3.Dot(p - planeOrigin, n);
    }

    /// Computes evenly spaced rivet dot positions along `start -> end` respecting `spacing`, `padding`, and `maxDots`.
    internal static List<Vector3> ComputeRivetDots(
        Vector3 start,
        Vector3 end,
        float spacing,
        float padding,
        int maxDots = 512)
    {
        var dots = new List<Vector3>();
        if (!Finite(start) || !Finite(end)) return dots;
        Vector3 delta = end - start;
        float length = delta.Length();
        if (!float.IsFinite(length) || length < 1e-4f)
        {
            dots.Add(start);
            return dots;
        }

        float pad = float.IsFinite(padding) ? MathF.Max(0f, padding) : 0f;
        float usable = length - 2f * pad;
        if (usable <= 0f || !float.IsFinite(spacing) || spacing <= 1e-4f)
        {
            dots.Add((start + end) * 0.5f);
            return dots;
        }

        int cap = Math.Max(1, maxDots);
        int count = Math.Clamp((int)MathF.Floor(usable / spacing) + 1, 1, cap);
        if (count == 1)
        {
            dots.Add((start + end) * 0.5f);
            return dots;
        }

        Vector3 dir = delta / length;
        float span = (count - 1) * spacing;
        float step = count == cap && span < usable ? usable / (count - 1) : spacing;
        float offset = pad + MathF.Max(0f, usable - (count - 1) * step) * 0.5f;

        dots.Capacity = count;
        for (int i = 0; i < count; i++)
            dots.Add(start + dir * (offset + i * step));
        return dots;
    }

    /// Builds an orthonormal basis `(N, U, V)` on the face plane, preferring horizontal world X/Z for `U`.
    internal static (Vector3 N, Vector3 U, Vector3 V) BuildFaceBasis(Vector3 faceNormal) =>
        BuildFaceBasis(faceNormal, null, null);

    /// Builds an orthonormal basis `(N, U, V)` on the face plane, aligning `U` to the nearest edge of `faceCorners`
    /// (relative to `refPoint`, or longest edge if `refPoint` is null) so 0°/45°/90° and Align snaps follow angled plates!
    internal static (Vector3 N, Vector3 U, Vector3 V) BuildFaceBasis(
        Vector3 faceNormal,
        IReadOnlyList<Vector3>? faceCorners,
        Vector3? refPoint = null)
    {
        float lenSq = faceNormal.LengthSquared();
        Vector3 n = (Finite(faceNormal) && lenSq >= 1e-12f)
            ? faceNormal / MathF.Sqrt(lenSq)
            : Vector3.UnitY;

        if (faceCorners != null && faceCorners.Count >= 2)
        {
            int count = faceCorners.Count;
            Vector3 bestDir = default;
            bool found = false;

            if (refPoint is { } rp && Finite(rp))
            {
                float bestDistSq = float.PositiveInfinity;
                for (int i = 0; i < count; i++)
                {
                    Vector3 a = ProjectToPlane(faceCorners[i], rp, n);
                    Vector3 b = ProjectToPlane(faceCorners[(i + 1) % count], rp, n);
                    Vector3 edge = b - a;
                    float eLenSq = edge.LengthSquared();
                    if (eLenSq < 1e-8f) continue;
                    float t = Math.Clamp(Vector3.Dot(rp - a, edge) / eLenSq, 0f, 1f);
                    float dSq = Vector3.DistanceSquared(rp, a + edge * t);
                    if (dSq < bestDistSq)
                    {
                        bestDistSq = dSq;
                        bestDir = edge / MathF.Sqrt(eLenSq);
                        found = true;
                    }
                }
            }
            else
            {
                float maxLenSq = 1e-8f;
                Vector3 origin = faceCorners[0];
                for (int i = 0; i < count; i++)
                {
                    Vector3 a = ProjectToPlane(faceCorners[i], origin, n);
                    Vector3 b = ProjectToPlane(faceCorners[(i + 1) % count], origin, n);
                    Vector3 edge = b - a;
                    float eLenSq = edge.LengthSquared();
                    if (eLenSq > maxLenSq)
                    {
                        maxLenSq = eLenSq;
                        bestDir = edge / MathF.Sqrt(eLenSq);
                        found = true;
                    }
                }
            }

            if (found)
            {
                Vector3 uEdge = bestDir - n * Vector3.Dot(bestDir, n);
                float uLen = uEdge.Length();
                if (uLen > 1e-5f)
                {
                    uEdge /= uLen;
                    Vector3 vEdge = Vector3.Normalize(Vector3.Cross(n, uEdge));
                    return (n, uEdge, vEdge);
                }
            }
        }

        Vector3 refAxis = MathF.Abs(Vector3.Dot(n, Vector3.UnitX)) < 0.9f ? Vector3.UnitX : Vector3.UnitZ;
        Vector3 u = refAxis - n * Vector3.Dot(refAxis, n);
        float uLenSq = u.LengthSquared();
        if (uLenSq < 1e-10f)
        {
            refAxis = Vector3.UnitY;
            u = refAxis - n * Vector3.Dot(refAxis, n);
            uLenSq = u.LengthSquared();
        }
        u /= MathF.Sqrt(uLenSq);
        Vector3 v = Vector3.Normalize(Vector3.Cross(n, u));
        return (n, u, v);
    }

    /// Snaps the end of a rivet line on a face plane.
    /// Priority: 1. Existing rivet endpoint ("Rivet"), 2. Parallel plate edge inset ("Edge"),
    /// 3. Existing rivet U/V alignment ("Align"), 4. 0°/45°/90° angle snap ("0°"/"45°"/"90°").
    internal static (Vector3 Snapped, string Tag) SnapLineEnd(
        Vector3 origin,
        Vector3 rawEnd,
        Vector3 faceNormal,
        IReadOnlyList<Vector3>? faceCorners,
        IReadOnlyList<Vector3>? existingRivets,
        float pointSnapDist = 0.015f,
        float alignDist = 0.012f,
        float angleSnapDeg = 6f)
    {
        if (!Finite(origin) || !Finite(rawEnd) || !Finite(faceNormal) || faceNormal.LengthSquared() < 1e-12f)
            return (rawEnd, "");

        var (n, u, v) = BuildFaceBasis(faceNormal, faceCorners, origin);
        Vector3 end = ProjectToPlane(rawEnd, origin, n);

        // 1. Existing rivet endpoint snap
        if (existingRivets != null && pointSnapDist > 0f)
        {
            float bestDistSq = pointSnapDist * pointSnapDist;
            Vector3 bestPos = default;
            bool found = false;
            for (int i = 0; i < existingRivets.Count; i++)
            {
                Vector3 r = existingRivets[i];
                if (!Finite(r)) continue;
                Vector3 rp = ProjectToPlane(r, origin, n);
                if (Vector3.DistanceSquared(rp, origin) < 1e-6f) continue;
                float dSq = Vector3.DistanceSquared(rp, end);
                if (dSq <= bestDistSq)
                {
                    bestDistSq = dSq;
                    bestPos = rp;
                    found = true;
                }
            }
            if (found) return (bestPos, "Rivet");
        }

        // 2. Parallel plate-edge inset snap (keeps both ends equidistant from the nearest face border)
        if (faceCorners != null && faceCorners.Count >= 3 && alignDist > 0f && Vector3.DistanceSquared(end, origin) > 1e-8f)
        {
            int count = faceCorners.Count;
            float bestOriginEdgeDistSq = float.PositiveInfinity;
            Vector3 bestEdgeDir = default;
            Vector3 bestEdgePerp = default;
            float bestOriginInset = 0f;
            Vector3 bestA = default;
            bool hasEdge = false;

            for (int i = 0; i < count; i++)
            {
                Vector3 a = ProjectToPlane(faceCorners[i], origin, n);
                Vector3 b = ProjectToPlane(faceCorners[(i + 1) % count], origin, n);
                Vector3 edge = b - a;
                float edgeLenSq = edge.LengthSquared();
                if (edgeLenSq < 1e-8f) continue;

                float t = Math.Clamp(Vector3.Dot(origin - a, edge) / edgeLenSq, 0f, 1f);
                Vector3 closest = a + edge * t;
                float dSq = Vector3.DistanceSquared(origin, closest);
                if (dSq < bestOriginEdgeDistSq)
                {
                    Vector3 edgeDir = edge / MathF.Sqrt(edgeLenSq);
                    Vector3 perp = Vector3.Cross(n, edgeDir);
                    float perpLenSq = perp.LengthSquared();
                    if (perpLenSq < 1e-10f) continue;
                    perp /= MathF.Sqrt(perpLenSq);

                    bestOriginEdgeDistSq = dSq;
                    bestEdgeDir = edgeDir;
                    bestEdgePerp = perp;
                    bestA = a;
                    bestOriginInset = Vector3.Dot(origin - a, perp);
                    hasEdge = true;
                }
            }

            if (hasEdge)
            {
                float endInset = Vector3.Dot(end - bestA, bestEdgePerp);
                if (MathF.Abs(endInset - bestOriginInset) <= alignDist)
                {
                    float along = Vector3.Dot(end - origin, bestEdgeDir);
                    Vector3 snapped = ProjectToPlane(origin + bestEdgeDir * along, origin, n);
                    return (snapped, "Edge");
                }
            }
        }

        // 3. Existing-rivet U/V alignment snap
        if (existingRivets != null && alignDist > 0f)
        {
            float endU = Vector3.Dot(end - origin, u);
            float endV = Vector3.Dot(end - origin, v);
            float bestDU = alignDist;
            float bestDV = alignDist;
            float snapU = endU;
            float snapV = endV;
            bool snappedU = false;
            bool snappedV = false;

            for (int i = 0; i < existingRivets.Count; i++)
            {
                Vector3 r = existingRivets[i];
                if (!Finite(r)) continue;
                Vector3 rp = ProjectToPlane(r, origin, n);
                if (Vector3.DistanceSquared(rp, origin) < 1e-6f) continue;
                float rU = Vector3.Dot(rp - origin, u);
                float rV = Vector3.Dot(rp - origin, v);
                float dU = MathF.Abs(rU - endU);
                float dV = MathF.Abs(rV - endV);
                if (dU <= bestDU) { bestDU = dU; snapU = rU; snappedU = true; }
                if (dV <= bestDV) { bestDV = dV; snapV = rV; snappedV = true; }
            }

            if (snappedU || snappedV)
            {
                Vector3 snapped = ProjectToPlane(origin + u * snapU + v * snapV, origin, n);
                return (snapped, "Align");
            }
        }

        // 4. Angle snap (0° / 45° / 90° multiples in face plane)
        Vector3 delta = end - origin;
        float dist = delta.Length();
        if (dist > 1e-4f && angleSnapDeg > 0f)
        {
            float du = Vector3.Dot(delta, u);
            float dv = Vector3.Dot(delta, v);
            float angleDeg = MathF.Atan2(dv, du) * (180f / MathF.PI);
            float nearest = MathF.Round(angleDeg / 45f) * 45f;
            if (MathF.Abs(angleDeg - nearest) <= angleSnapDeg)
            {
                float rad = nearest * (MathF.PI / 180f);
                Vector3 snapped = ProjectToPlane(origin + (u * MathF.Cos(rad) + v * MathF.Sin(rad)) * dist, origin, n);
                int disp = ((int)MathF.Round(nearest) % 180 + 180) % 180;
                if (disp == 135) disp = 45;
                return (snapped, $"{disp}°");
            }
        }

        return (end, "");
    }

    /// Snaps a single moved rivet point to existing rivet U/V alignment lines on the face plane.
    internal static (Vector3 Snapped, string Tag) SnapPoint(
        Vector3 rawPos,
        Vector3 faceNormal,
        IReadOnlyList<Vector3>? existingRivets,
        float alignDist = 0.012f,
        IReadOnlyList<Vector3>? faceCorners = null)
    {
        if (!Finite(rawPos) || !Finite(faceNormal) || faceNormal.LengthSquared() < 1e-12f || existingRivets == null || alignDist <= 0f)
            return (rawPos, "");

        var (n, u, v) = BuildFaceBasis(faceNormal, faceCorners, rawPos);
        float bestDU = alignDist;
        float bestDV = alignDist;
        float deltaU = 0f;
        float deltaV = 0f;
        bool snappedU = false;
        bool snappedV = false;

        for (int i = 0; i < existingRivets.Count; i++)
        {
            Vector3 r = existingRivets[i];
            if (!Finite(r)) continue;
            Vector3 rp = ProjectToPlane(r, rawPos, n);
            float dU = Vector3.Dot(rp - rawPos, u);
            float dV = Vector3.Dot(rp - rawPos, v);
            if (MathF.Abs(dU) <= bestDU) { bestDU = MathF.Abs(dU); deltaU = dU; snappedU = true; }
            if (MathF.Abs(dV) <= bestDV) { bestDV = MathF.Abs(dV); deltaV = dV; snappedV = true; }
        }

        if (snappedU || snappedV)
        {
            Vector3 snapped = ProjectToPlane(rawPos + u * deltaU + v * deltaV, rawPos, n);
            return (snapped, "Align");
        }

        return (rawPos, "");
    }

    /// Snaps a rivet placement start point (hover preview & initial click) on a face plane:
    /// 1. Existing rivet endpoint ("Rivet") within `pointSnapDist`,
    /// 2. Existing rivet U/V alignment ("Align") within `alignDist`.
    internal static (Vector3 Snapped, string Tag) SnapStartPoint(
        Vector3 rawPos,
        Vector3 faceNormal,
        IReadOnlyList<Vector3>? existingRivets,
        float pointSnapDist = 0.015f,
        float alignDist = 0.012f,
        IReadOnlyList<Vector3>? faceCorners = null)
    {
        if (!Finite(rawPos) || !Finite(faceNormal) || faceNormal.LengthSquared() < 1e-12f || existingRivets == null)
            return (rawPos, "");

        var (n, _, _) = BuildFaceBasis(faceNormal, faceCorners, rawPos);

        if (pointSnapDist > 0f)
        {
            float bestDistSq = pointSnapDist * pointSnapDist;
            Vector3 bestPos = default;
            bool found = false;
            for (int i = 0; i < existingRivets.Count; i++)
            {
                Vector3 r = existingRivets[i];
                if (!Finite(r)) continue;
                Vector3 rp = ProjectToPlane(r, rawPos, n);
                float dSq = Vector3.DistanceSquared(rp, rawPos);
                if (dSq <= bestDistSq)
                {
                    bestDistSq = dSq;
                    bestPos = rp;
                    found = true;
                }
            }
            if (found) return (bestPos, "Rivet");
        }

        return SnapPoint(rawPos, faceNormal, existingRivets, alignDist, faceCorners);
    }

    internal readonly record struct ScreenRivet(
        int Index,
        Vector3 ScreenPos,
        Vector3 LocalPos,
        bool IsDeleted = false,
        bool IsGenerated = false);

    /// Collects non-deleted rivet indices (both manual and generated/auto) whose projected screen position falls inside
    /// the 2D box (normalized regardless of drag direction) and in front of `nearClip`.
    /// When `frontOnly` is true and `localNormals` + `localCameraPos` are provided, skips back-facing rivets!
    internal static List<int> CollectIndicesInBox(
        IReadOnlyList<ScreenRivet> rivets,
        float x0,
        float y0,
        float x1,
        float y1,
        float nearClip = 0f,
        bool frontOnly = false,
        IReadOnlyList<Vector3>? localNormals = null,
        Vector3? localCameraPos = null)
    {
        var result = new List<int>();
        if (rivets == null || rivets.Count == 0) return result;
        if (!float.IsFinite(x0) || !float.IsFinite(y0) || !float.IsFinite(x1) || !float.IsFinite(y1)) return result;

        float minX = MathF.Min(x0, x1);
        float maxX = MathF.Max(x0, x1);
        float minY = MathF.Min(y0, y1);
        float maxY = MathF.Max(y0, y1);
        bool checkFront = frontOnly && localNormals != null && localCameraPos is { } cp && Finite(cp);
        Vector3 camPos = localCameraPos ?? Vector3.Zero;

        for (int i = 0; i < rivets.Count; i++)
        {
            var r = rivets[i];
            if (r.IsDeleted || !Finite(r.ScreenPos)) continue;
            if (r.ScreenPos.Z <= nearClip) continue;
            if (r.ScreenPos.X < minX || r.ScreenPos.X > maxX || r.ScreenPos.Y < minY || r.ScreenPos.Y > maxY) continue;
            if (checkFront && i < localNormals!.Count)
            {
                Vector3 n = localNormals[i];
                if (Finite(n) && n.LengthSquared() > 1e-8f)
                {
                    Vector3 toCam = camPos - r.LocalPos;
                    float toCamLen = toCam.Length();
                    if (toCamLen > 1e-6f && Vector3.Dot(Vector3.Normalize(n), toCam / toCamLen) <= -0.05f)
                        continue;
                }
            }
            result.Add(r.Index);
        }
        return result;
    }

    /// Expands `selectedIndices` with their X-mirrored partners (within `posTol`, skipping centreline `|X| <= centerTol`),
    /// returning deduplicated indices sorted descending for safe `RivetMap.Delete(index)` calls.
    internal static (List<int> AllDescending, HashSet<int> MirrorOnly) ExpandWithMirrorPartners(
        IReadOnlyList<int> selectedIndices,
        IReadOnlyList<ScreenRivet> allRivets,
        bool includeMirror,
        float posTol = 0.002f,
        float centerTol = 0.002f)
    {
        var all = new HashSet<int>();
        var mirrorOnly = new HashSet<int>();
        if (selectedIndices == null || selectedIndices.Count == 0)
            return (new List<int>(), mirrorOnly);

        foreach (int idx in selectedIndices) all.Add(idx);

        if (includeMirror && allRivets != null && allRivets.Count > 0)
        {
            float posTolSq = posTol * posTol;
            var byIndex = new Dictionary<int, ScreenRivet>(allRivets.Count);
            for (int i = 0; i < allRivets.Count; i++)
            {
                var r = allRivets[i];
                if (!r.IsDeleted && Finite(r.LocalPos))
                    byIndex[r.Index] = r;
            }

            foreach (int idx in selectedIndices)
            {
                if (!byIndex.TryGetValue(idx, out var src)) continue;
                if (MathF.Abs(src.LocalPos.X) <= centerTol) continue;
                Vector3 mp = RivetMirrorMath.MirrorX(src.LocalPos);
                int bestPartner = -1;
                float bestDistSq = posTolSq;
                for (int i = 0; i < allRivets.Count; i++)
                {
                    var cand = allRivets[i];
                    if (cand.Index == idx || cand.IsDeleted || !Finite(cand.LocalPos)) continue;
                    float dSq = Vector3.DistanceSquared(cand.LocalPos, mp);
                    if (dSq <= bestDistSq) { bestDistSq = dSq; bestPartner = cand.Index; }
                }
                if (bestPartner >= 0 && all.Add(bestPartner))
                    mirrorOnly.Add(bestPartner);
            }
        }

        var desc = all.OrderByDescending(i => i).ToList();
        return (desc, mirrorOnly);
    }
}
