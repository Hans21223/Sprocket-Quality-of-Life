using System.Numerics;

namespace SprocketQoL;

/// Pointer picking in pixels. Projection and occlusion belong to the caller; depth is
/// positive camera-forward distance, as returned by Camera.WorldToScreenPoint.
public static class MeshPicking
{
    public readonly record struct ScreenPoint(int Id, Vector2 Pixel, float Depth, bool Visible = true);
    public readonly record struct ScreenEdge(int Id, Vector2 A, Vector2 B, float DepthA, float DepthB,
        bool Visible = true, float From = 0, float To = 1);
    public readonly record struct Hit(int Id, float DistancePixels, float Depth, float SegmentT, Vector2 ClosestPixel);
    public readonly record struct SegmentClip(float From, float To);
    public readonly record struct PickingOptions(bool FrontDepthPriority = true, float DepthBiasWeight = 1.0f, bool CornerEdgeDisambiguation = true);
    public readonly record struct RankedHit(Hit Hit, bool IsOccluded);

    // Resolve subpixel projection noise by depth, without allowing a visibly farther
    // point to win. Candidates are compared with the global minimum, so ties do not
    // depend on enumeration order or a non-transitive sequence of pairwise comparisons.
    public const float DistanceTiePixels = .001f;
    public const float DefaultSurfaceAllowanceMm = 2;
    public const float MaxSurfaceAllowanceMm = 25;

    /// Convert world millimetres to distance along the normalized mesh-local ray.
    /// Transform the world ray direction before measuring its length, including on
    /// nonuniformly scaled or mirrored parts.
    public static float SurfaceAllowance(float millimetres, float meshUnitsPerMetre)
    {
        if (!Positive(meshUnitsPerMetre)) return 0;
        if (!float.IsFinite(millimetres)) millimetres = DefaultSurfaceAllowanceMm;
        double allowance = Math.Clamp(millimetres, 0, MaxSurfaceAllowanceMm) * .001 * meshUnitsPerMetre;
        return allowance <= float.MaxValue ? (float)allowance : 0;
    }

    /// The optional acceptance callback can perform a visibility test. It runs in pick
    /// priority order and stops at the first accepted hit, rather than testing every point.
    public static Hit? PickPoint(IEnumerable<ScreenPoint>? candidates, Vector2 pointer, float radiusPixels,
        bool includeHidden = false, Func<Hit, bool>? accept = null)
        => PointCandidates(candidates, pointer, radiusPixels, includeHidden)?.Best(accept);

    /// The same ranking as a normal click, for deliberately cycling overlapping targets.
    /// A bounded list prevents dense meshes from doing unlimited visibility raycasts.
    public static IReadOnlyList<Hit> PointHits(IEnumerable<ScreenPoint>? candidates, Vector2 pointer, float radiusPixels,
        bool includeHidden = false, Func<Hit, bool>? accept = null, int limit = 32)
        => PointCandidates(candidates, pointer, radiusPixels, includeHidden)?.Ranked(accept, limit).ToArray() ?? Array.Empty<Hit>();

    static Nearest? PointCandidates(IEnumerable<ScreenPoint>? candidates, Vector2 pointer, float radiusPixels, bool includeHidden)
    {
        if (candidates == null || !Finite(pointer) || !float.IsFinite(radiusPixels) || radiusPixels < 0) return null;
        var nearest = new Nearest();
        double radius2 = (double)radiusPixels * radiusPixels;
        foreach (var point in candidates)
        {
            if (!point.Visible && !includeHidden || !Finite(point.Pixel) || !Positive(point.Depth)) continue;
            double dx = (double)point.Pixel.X - pointer.X, dy = (double)point.Pixel.Y - pointer.Y;
            double distance2 = dx * dx + dy * dy;
            if (distance2 <= radius2)
                nearest.Add(new Hit(point.Id, (float)Math.Sqrt(distance2), point.Depth, 0, point.Pixel));
        }
        return nearest;
    }

    /// The optional acceptance callback runs only until the first visible/eligible hit.
    /// SegmentT refers to the original edge, including any near-plane clipping range.
    public static Hit? PickEdge(IEnumerable<ScreenEdge>? candidates, Vector2 pointer, float radiusPixels,
        bool orthographic = false, bool includeHidden = false, Func<Hit, bool>? accept = null)
        => EdgeCandidates(candidates, pointer, radiusPixels, orthographic, includeHidden)?.Best(accept);

    public static IReadOnlyList<Hit> EdgeHits(IEnumerable<ScreenEdge>? candidates, Vector2 pointer, float radiusPixels,
        bool orthographic = false, bool includeHidden = false, Func<Hit, bool>? accept = null, int limit = 32)
        => EdgeCandidates(candidates, pointer, radiusPixels, orthographic, includeHidden)?.Ranked(accept, limit).ToArray() ?? Array.Empty<Hit>();

    static Nearest? EdgeCandidates(IEnumerable<ScreenEdge>? candidates, Vector2 pointer, float radiusPixels,
        bool orthographic, bool includeHidden)
    {
        if (candidates == null || !Finite(pointer) || !float.IsFinite(radiusPixels) || radiusPixels < 0) return null;
        var nearest = new Nearest();
        double radius2 = (double)radiusPixels * radiusPixels;
        foreach (var edge in candidates)
        {
            if (!edge.Visible && !includeHidden || !Finite(edge.A) || !Finite(edge.B)
                || !Positive(edge.DepthA) || !Positive(edge.DepthB)
                || !float.IsFinite(edge.From) || !float.IsFinite(edge.To) || edge.From < 0 || edge.To > 1 || edge.From > edge.To) continue;
            double dx = (double)edge.B.X - edge.A.X, dy = (double)edge.B.Y - edge.A.Y;
            double length2 = dx * dx + dy * dy;
            double screenT = length2 > 0
                ? Math.Clamp((((double)pointer.X - edge.A.X) * dx + ((double)pointer.Y - edge.A.Y) * dy) / length2, 0, 1)
                : edge.DepthA <= edge.DepthB ? 0 : 1;
            double x = edge.A.X + screenT * dx, y = edge.A.Y + screenT * dy;
            double px = pointer.X - x, py = pointer.Y - y, distance2 = px * px + py * py;
            if (distance2 > radius2) continue;
            // A screen-space midpoint is not a world-space midpoint under perspective.
            // Correct the interpolation before returning the original edge parameter.
            double edgeT = orthographic ? screenT
                : screenT * edge.DepthA / ((1 - screenT) * edge.DepthB + screenT * edge.DepthA);
            double depth = (1 - edgeT) * edge.DepthA + edgeT * edge.DepthB;
            float originalT = (float)(edge.From + edgeT * ((double)edge.To - edge.From));
            nearest.Add(new Hit(edge.Id, (float)Math.Sqrt(distance2), (float)depth, originalT, new Vector2((float)x, (float)y)));
        }
        return nearest;
    }

    /// Clip an original line segment before projecting it. Interpolate world endpoints
    /// with From/To, project those positions, and pass the same range to ScreenEdge.
    public static bool TryClipNear(float depthA, float depthB, float nearDepth, out SegmentClip clip)
    {
        clip = default;
        if (!float.IsFinite(depthA) || !float.IsFinite(depthB) || !Positive(nearDepth)) return false;
        if (depthA < nearDepth && depthB < nearDepth) return false;
        double from = 0, to = 1;
        if (depthA < nearDepth) from = ((double)nearDepth - depthA) / ((double)depthB - depthA);
        else if (depthB < nearDepth) to = ((double)nearDepth - depthA) / ((double)depthB - depthA);
        clip = new SegmentClip((float)from, (float)to);
        return true;
    }

    /// True when no face but the target's own lies on the ray before the target.
    /// `cast(from, length)` gives the nearest face hit up to `length` beyond `from`: its index and distance from `from`.
    /// Surface allowance shortens only the target end of the ray. Numerical tolerance
    /// advances past an own hit; a large surface allowance must never skip a blocker
    /// just behind an own face. Native quad plates have two outer and two inner triangles.
    public static bool InView(float distance, float tolerance, ICollection<int> own,
        Func<float, float, (int Face, float At)?> cast, float surfaceAllowance = 0)
    {
        if (!float.IsFinite(distance) || distance < 0 || !Positive(tolerance)
            || !float.IsFinite(surfaceAllowance) || surfaceAllowance < 0) return false;
        float end = distance - Math.Max(tolerance, surfaceAllowance);
        float from = 0;
        for (long skips = 0; skips <= 4L * own.Count; skips++) // four crossings per own quad, then check the clear tail
        {
            float length = end - from;
            if (length <= 0 || cast(from, length) is not { } hit) return true;
            if (hit.Face < 0 || !float.IsFinite(hit.At) || hit.At < 0 || hit.At > length) return false;
            if (!own.Contains(hit.Face)) return false;
            float next = from + hit.At + tolerance;
            if (!float.IsFinite(next) || next <= from) return false;
            from = next;
        }
        return false;
    }

    /// The points joined to the seeds through faces (Blender's select linked).
    public static HashSet<int> Linked(IReadOnlyList<int[]> faces, IEnumerable<int> seeds)
    {
        var byPoint = new Dictionary<int, List<int>>();
        for (int f = 0; f < faces.Count; f++)
            foreach (int v in faces[f]) { if (!byPoint.TryGetValue(v, out var list)) byPoint[v] = list = new(); list.Add(f); }
        var found = new HashSet<int>();
        var reached = new HashSet<int>();
        var todo = new Stack<int>(seeds);
        while (todo.Count > 0)
        {
            int v = todo.Pop();
            if (!found.Add(v) || !byPoint.TryGetValue(v, out var around)) continue;
            foreach (int f in around) if (reached.Add(f)) foreach (int w in faces[f]) todo.Push(w);
        }
        return found;
    }

    // ---------- Better Picking 2.0 Smart Scoring, Two-Stage Depth Stack & Face Loop Helpers ----------

    /// Logarithmic depth-biased score so foreground points/edges inside the click radius naturally win
    /// over distant background geometry without breaking tight near-cursor accuracy.
    public static float ComputeDepthBiasedScore(float distPx, float depth, float minDepth, float radiusPx, float weight = 1f)
    {
        if (!float.IsFinite(distPx) || !float.IsFinite(depth) || !float.IsFinite(minDepth) || !float.IsFinite(radiusPx))
            return float.MaxValue;
        float w = float.IsFinite(weight) ? MathF.Max(0f, weight) : 1f;
        float penalty = MathF.Min(MathF.Max(0f, radiusPx),
            4.5f * MathF.Log(1f + MathF.Max(0f, depth - minDepth) / MathF.Max(0.15f, 0.35f * MathF.Max(0.01f, minDepth))));
        return distPx + w * penalty;
    }

    /// Smooth `0..2.2 px` penalty near the endpoints of edges >= 10 px long when the pointer sits
    /// off-axis from the edge interior, preventing 4-way corner edge flicker.
    public static float CornerEndpointPenalty(Vector2 pointer, Vector2 a, Vector2 b, float screenT)
    {
        if (!Finite(pointer) || !Finite(a) || !Finite(b) || !float.IsFinite(screenT)) return 0f;
        var ab = b - a;
        float len = ab.Length();
        if (len < 10f) return 0f;
        if (screenT >= 0.08f && screenT <= 0.92f) return 0f;

        Vector2 dir = ab / len;
        Vector2 endpoint, inward;
        float endWeight;
        if (screenT < 0.08f)
        {
            endpoint = a;
            inward = dir;
            endWeight = 1f - Math.Clamp(screenT / 0.08f, 0f, 1f);
        }
        else
        {
            endpoint = b;
            inward = -dir;
            endWeight = Math.Clamp((screenT - 0.92f) / 0.08f, 0f, 1f);
        }

        Vector2 rel = pointer - endpoint;
        float relLen = rel.Length();
        if (relLen < 1e-4f) return 0f;
        float align = Vector2.Dot(rel / relLen, inward); // +1 toward edge interior, -1 away from edge
        float offAxis = Math.Clamp((1f - align) * 0.5f, 0f, 1f);
        return 2.2f * endWeight * offAxis;
    }

    /// Two-stage point ranking: Stage 1 = visible foreground candidates sorted by Smart Score;
    /// Stage 2 (when `includeOccludedLayer` is true) = behind-plate occluded candidates within `0.85 * radiusPixels`
    /// sorted front-to-back by `Depth`.
    public static IReadOnlyList<RankedHit> RankPointStack(
        IEnumerable<ScreenPoint>? candidates,
        Vector2 pointer,
        float radiusPixels,
        Func<Hit, bool>? isVisible,
        bool includeOccludedLayer,
        PickingOptions options = default,
        int limit = 32)
    {
        if (candidates == null || !Finite(pointer) || !float.IsFinite(radiusPixels) || radiusPixels < 0 || limit <= 0)
            return Array.Empty<RankedHit>();

        double radius2 = (double)radiusPixels * radiusPixels;
        double occRadius = radiusPixels * 0.85;
        var raw = new List<Hit>();
        float minDepth = float.MaxValue;

        foreach (var pt in candidates)
        {
            if (!pt.Visible || !Finite(pt.Pixel) || !Positive(pt.Depth)) continue;
            double dx = (double)pt.Pixel.X - pointer.X, dy = (double)pt.Pixel.Y - pointer.Y;
            double dist2 = dx * dx + dy * dy;
            if (dist2 > radius2) continue;
            float dist = (float)Math.Sqrt(dist2);
            raw.Add(new Hit(pt.Id, dist, pt.Depth, 0f, pt.Pixel));
            if (pt.Depth < minDepth) minDepth = pt.Depth;
        }
        if (raw.Count == 0) return Array.Empty<RankedHit>();

        var scored = new List<(Hit Hit, float Score)>(raw.Count);
        foreach (var h in raw)
        {
            float score = options.FrontDepthPriority
                ? ComputeDepthBiasedScore(h.DistancePixels, h.Depth, minDepth, radiusPixels, options.DepthBiasWeight)
                : h.DistancePixels;
            scored.Add((h, score));
        }

        scored.Sort((x, y) =>
        {
            int c = MathF.Abs(x.Score - y.Score) <= DistanceTiePixels ? 0 : x.Score.CompareTo(y.Score);
            if (c != 0) return c;
            c = x.Hit.Depth.CompareTo(y.Hit.Depth);
            return c != 0 ? c : x.Hit.Id.CompareTo(y.Hit.Id);
        });

        var stage1 = new List<RankedHit>();
        var stage2 = new List<RankedHit>();
        foreach (var (h, _) in scored)
        {
            bool vis = isVisible == null || isVisible(h);
            if (vis)
            {
                stage1.Add(new RankedHit(h, false));
                if (!includeOccludedLayer && stage1.Count >= limit) break;
            }
            else if (includeOccludedLayer && h.DistancePixels <= occRadius)
            {
                stage2.Add(new RankedHit(h, true));
            }
        }

        if (stage2.Count > 1)
            stage2.Sort((a, b) =>
            {
                int c = a.Hit.Depth.CompareTo(b.Hit.Depth);
                if (c != 0) return c;
                c = a.Hit.DistancePixels.CompareTo(b.Hit.DistancePixels);
                return c != 0 ? c : a.Hit.Id.CompareTo(b.Hit.Id);
            });

        var combined = new List<RankedHit>(Math.Min(limit, stage1.Count + stage2.Count));
        foreach (var r in stage1) { if (combined.Count >= limit) break; combined.Add(r); }
        if (includeOccludedLayer)
            foreach (var r in stage2) { if (combined.Count >= limit) break; combined.Add(r); }
        return combined;
    }

    /// Two-stage edge ranking with optional 4-way corner endpoint disambiguation penalty.
    public static IReadOnlyList<RankedHit> RankEdgeStack(
        IEnumerable<ScreenEdge>? candidates,
        Vector2 pointer,
        float radiusPixels,
        bool orthographic,
        Func<Hit, bool>? isVisible,
        bool includeOccludedLayer,
        PickingOptions options = default,
        int limit = 32)
    {
        if (candidates == null || !Finite(pointer) || !float.IsFinite(radiusPixels) || radiusPixels < 0 || limit <= 0)
            return Array.Empty<RankedHit>();

        double radius2 = (double)radiusPixels * radiusPixels;
        double occRadius = radiusPixels * 0.85;
        var raw = new List<(Hit Hit, float CornerPen)>();
        float minDepth = float.MaxValue;

        foreach (var edge in candidates)
        {
            if (!edge.Visible || !Finite(edge.A) || !Finite(edge.B)
                || !Positive(edge.DepthA) || !Positive(edge.DepthB)
                || !float.IsFinite(edge.From) || !float.IsFinite(edge.To)
                || edge.From < 0 || edge.To > 1 || edge.From > edge.To) continue;

            double dx = (double)edge.B.X - edge.A.X, dy = (double)edge.B.Y - edge.A.Y;
            double length2 = dx * dx + dy * dy;
            double screenT = length2 > 0
                ? Math.Clamp((((double)pointer.X - edge.A.X) * dx + ((double)pointer.Y - edge.A.Y) * dy) / length2, 0, 1)
                : edge.DepthA <= edge.DepthB ? 0 : 1;
            double x = edge.A.X + screenT * dx, y = edge.A.Y + screenT * dy;
            double px = pointer.X - x, py = pointer.Y - y, dist2 = px * px + py * py;
            if (dist2 > radius2) continue;

            double edgeT = orthographic ? screenT
                : screenT * edge.DepthA / ((1 - screenT) * edge.DepthB + screenT * edge.DepthA);
            double depth = (1 - edgeT) * edge.DepthA + edgeT * edge.DepthB;
            float originalT = (float)(edge.From + edgeT * ((double)edge.To - edge.From));
            float dist = (float)Math.Sqrt(dist2);
            var hit = new Hit(edge.Id, dist, (float)depth, originalT, new Vector2((float)x, (float)y));
            float pen = options.CornerEdgeDisambiguation
                ? CornerEndpointPenalty(pointer, edge.A, edge.B, (float)screenT)
                : 0f;
            raw.Add((hit, pen));
            if (hit.Depth < minDepth) minDepth = hit.Depth;
        }
        if (raw.Count == 0) return Array.Empty<RankedHit>();

        var scored = new List<(Hit Hit, float Score)>(raw.Count);
        foreach (var (h, pen) in raw)
        {
            float baseScore = options.FrontDepthPriority
                ? ComputeDepthBiasedScore(h.DistancePixels, h.Depth, minDepth, radiusPixels, options.DepthBiasWeight)
                : h.DistancePixels;
            scored.Add((h, baseScore + pen));
        }

        scored.Sort((x, y) =>
        {
            int c = MathF.Abs(x.Score - y.Score) <= DistanceTiePixels ? 0 : x.Score.CompareTo(y.Score);
            if (c != 0) return c;
            c = x.Hit.Depth.CompareTo(y.Hit.Depth);
            return c != 0 ? c : x.Hit.Id.CompareTo(y.Hit.Id);
        });

        var stage1 = new List<RankedHit>();
        var stage2 = new List<RankedHit>();
        foreach (var (h, _) in scored)
        {
            bool vis = isVisible == null || isVisible(h);
            if (vis)
            {
                stage1.Add(new RankedHit(h, false));
                if (!includeOccludedLayer && stage1.Count >= limit) break;
            }
            else if (includeOccludedLayer && h.DistancePixels <= occRadius)
            {
                stage2.Add(new RankedHit(h, true));
            }
        }

        if (stage2.Count > 1)
            stage2.Sort((a, b) =>
            {
                int c = a.Hit.Depth.CompareTo(b.Hit.Depth);
                if (c != 0) return c;
                c = a.Hit.DistancePixels.CompareTo(b.Hit.DistancePixels);
                return c != 0 ? c : a.Hit.Id.CompareTo(b.Hit.Id);
            });

        var combined = new List<RankedHit>(Math.Min(limit, stage1.Count + stage2.Count));
        foreach (var r in stage1) { if (combined.Count >= limit) break; combined.Add(r); }
        if (includeOccludedLayer)
            foreach (var r in stage2) { if (combined.Count >= limit) break; combined.Add(r); }
        return combined;
    }

    /// Finds the edge `0..corners.Count-1` of a screen-space polygon closest to `pointer`
    /// for Blender-style directional `Alt + RMB` face-loop selection.
    public static int FindClosestPolygonEdge(IReadOnlyList<Vector2>? corners, Vector2 pointer, out float edgeT, out float distPx)
    {
        edgeT = 0f;
        distPx = float.MaxValue;
        if (corners == null || corners.Count < 2 || !Finite(pointer)) return -1;

        int bestIdx = -1;
        double bestDist2 = double.MaxValue;
        double bestT = 0;

        for (int i = 0; i < corners.Count; i++)
        {
            var a = corners[i];
            var b = corners[(i + 1) % corners.Count];
            if (!Finite(a) || !Finite(b)) continue;
            double dx = (double)b.X - a.X, dy = (double)b.Y - a.Y;
            double len2 = dx * dx + dy * dy;
            double t = len2 > 1e-12 ? Math.Clamp((((double)pointer.X - a.X) * dx + ((double)pointer.Y - a.Y) * dy) / len2, 0, 1) : 0;
            double cx = a.X + t * dx, cy = a.Y + t * dy;
            double px = pointer.X - cx, py = pointer.Y - cy;
            double d2 = px * px + py * py;
            if (d2 < bestDist2)
            {
                bestDist2 = d2;
                bestT = t;
                bestIdx = i;
            }
        }

        if (bestIdx >= 0)
        {
            edgeT = (float)bestT;
            distPx = (float)Math.Sqrt(bestDist2);
        }
        return bestIdx;
    }

    /// True when a projected polygon is a narrow bevel/rim sliver (`minorWidth = 2 * area / maxEdge <= maxMinorWidthPx`).
    public static bool IsNarrowSliverFace(IReadOnlyList<Vector2>? corners, float maxMinorWidthPx = 6f)
    {
        if (corners == null || corners.Count < 3 || !float.IsFinite(maxMinorWidthPx) || maxMinorWidthPx <= 0f)
            return false;

        double area2 = 0;
        double maxEdge = 0;
        for (int i = 0; i < corners.Count; i++)
        {
            var a = corners[i];
            var b = corners[(i + 1) % corners.Count];
            if (!Finite(a) || !Finite(b)) return false;
            area2 += (double)a.X * b.Y - (double)b.X * a.Y;
            double edx = (double)b.X - a.X, edy = (double)b.Y - a.Y;
            double len = Math.Sqrt(edx * edx + edy * edy);
            if (len > maxEdge) maxEdge = len;
        }
        if (maxEdge < 2.0) return false;
        double minorWidth = Math.Abs(area2) / maxEdge; // 2*Area / maxEdge
        return minorWidth <= maxMinorWidthPx;
    }

    static bool Positive(float value) => float.IsFinite(value) && value > 0;
    static bool Finite(Vector2 value) => float.IsFinite(value.X) && float.IsFinite(value.Y);

    sealed class Nearest
    {
        readonly List<Hit> hits = new();
        public void Add(Hit hit) => hits.Add(hit);
        public Hit? Best(Func<Hit, bool>? accept)
        {
            foreach (var hit in Ranked(accept, 1)) return hit;
            return null;
        }
        public IEnumerable<Hit> Ranked(Func<Hit, bool>? accept, int limit)
        {
            hits.Sort((a, b) => a.DistancePixels.CompareTo(b.DistancePixels));
            for (int first = 0; first < hits.Count;)
            {
                int end = first + 1;
                float tieLimit = hits[first].DistancePixels + DistanceTiePixels;
                while (end < hits.Count && hits[end].DistancePixels <= tieLimit) end++;
                var tied = hits.GetRange(first, end - first).OrderBy(hit => hit.Depth).ThenBy(hit => hit.Id)
                    .ThenBy(hit => hit.DistancePixels).ThenBy(hit => hit.SegmentT)
                    .ThenBy(hit => hit.ClosestPixel.X).ThenBy(hit => hit.ClosestPixel.Y);
                foreach (var hit in tied) if (accept == null || accept(hit))
                {
                    if (limit-- <= 0) yield break;
                    yield return hit;
                    if (limit == 0) yield break;
                }
                first = end;
            }
        }
    }
}
