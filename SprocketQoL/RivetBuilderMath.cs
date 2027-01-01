using System.Numerics;

namespace SprocketQoL;

/// Pure `System.Numerics` procedural rivet layout solver for Rivet Studio 2.0 (zero Unity dependencies — offline unit-testable!).
/// - Self-contained 2-node line segments (never relies on degree-3 shared RivetNode corners, eliminating T-junction severing)
/// - Asymmetric corner lead-in (zero corner double-stacking)
/// - Narrow-strip center-spine collapse (inset > 0.45 * halfWidth collapses into 1 clean centered spine row)
/// - Crease-angle filtering, existing-rivet overlap deduplication, Hole-Ring auto-fit, and MirrorX via 3D point-in-face fallback.
public static class RivetBuilderMath
{
    public enum RivetRowStyle
    {
        SingleRow = 0,
        DoubleParallel = 1,
        DoubleStaggered = 2,
        CornersOnly = 3,
    }

    public enum EdgeOffsetSide
    {
        Both = 0,
        SideA = 1,
        SideB = 2,
    }

    public sealed record FacePoly(int FaceIndex, Vector3 Normal, Vector3[] Corners);
    public sealed record RivetLineSpec(int FaceIndex, Vector3 Start, Vector3 End, byte Profile, bool IsMirrored = false);
    public sealed record RivetPointSpec(int FaceIndex, Vector3 Position, byte Profile, bool IsMirrored = false);
    public sealed record RivetPlan(List<RivetLineSpec> Lines, List<RivetPointSpec> Points, int EstimatedRivets, string Summary);

    const float CenterlineTol = 0.002f;
    const float MinStripHalfWidth = 0.004f;
    const float MinSegmentLen = 0.005f;

    static (long X, long Y, long Z) PosKey(Vector3 p, float quantum = 2e-4f) =>
        ((long)MathF.Round(p.X / quantum), (long)MathF.Round(p.Y / quantum), (long)MathF.Round(p.Z / quantum));

    static ((long, long, long), (long, long, long)) EdgePosKey(Vector3 a, Vector3 b)
    {
        var ka = PosKey(a);
        var kb = PosKey(b);
        return ka.CompareTo(kb) <= 0 ? (ka, kb) : (kb, ka);
    }

    static Vector3 SafeNormal(FacePoly f)
    {
        if (f.Normal.LengthSquared() > 1e-10f) return Vector3.Normalize(f.Normal);
        if (f.Corners.Length < 3) return Vector3.UnitY;
        var n = Vector3.Cross(f.Corners[1] - f.Corners[0], f.Corners[2] - f.Corners[0]);
        return n.LengthSquared() > 1e-10f ? Vector3.Normalize(n) : Vector3.UnitY;
    }

    internal static Vector3 Centroid(Vector3[] corners)
    {
        if (corners == null || corners.Length == 0) return Vector3.Zero;
        Vector3 sum = Vector3.Zero;
        for (int i = 0; i < corners.Length; i++) sum += corners[i];
        return sum / corners.Length;
    }

    /// 2D point-in-polygon test in a face's local plane (with `edgeMargin` tolerance along edges).
    internal static bool PointInFacePoly(FacePoly face, Vector3 pt, float planeTol = 0.006f, float edgeMargin = 0.003f)
    {
        if (face.Corners == null || face.Corners.Length < 3) return false;
        var n = SafeNormal(face);
        var origin = face.Corners[0];
        float planeDist = MathF.Abs(Vector3.Dot(pt - origin, n));
        if (planeDist > planeTol) return false;

        var (_, u, v) = RivetAssistMath.BuildFaceBasis(n, face.Corners);
        int count = face.Corners.Length;
        var poly = new Vector2[count];
        for (int i = 0; i < count; i++)
        {
            var rel = face.Corners[i] - origin;
            poly[i] = new Vector2(Vector3.Dot(rel, u), Vector3.Dot(rel, v));
        }
        var relP = pt - origin;
        var q = new Vector2(Vector3.Dot(relP, u), Vector3.Dot(relP, v));

        // 1. Ray-casting point-in-polygon
        bool inside = false;
        for (int i = 0, j = count - 1; i < count; j = i++)
        {
            var pi = poly[i]; var pj = poly[j];
            if (((pi.Y > q.Y) != (pj.Y > q.Y))
                && (q.X < (pj.X - pi.X) * (q.Y - pi.Y) / (pj.Y - pi.Y + 1e-12f) + pi.X))
                inside = !inside;
        }
        if (inside) return true;

        // 2. Boundary margin check (handles points right on an edge)
        float mSq = edgeMargin * edgeMargin;
        for (int i = 0; i < count; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % count];
            var ab = b - a;
            float lenSq = ab.LengthSquared();
            float t = lenSq > 1e-12f ? Math.Clamp(Vector2.Dot(q - a, ab) / lenSq, 0f, 1f) : 0f;
            if (Vector2.DistanceSquared(q, a + ab * t) <= mSq) return true;
        }
        return false;
    }

    static bool IsTooCloseToExisting(
        int faceIndex,
        Vector3 pos,
        float minDistSq,
        IReadOnlyDictionary<int, List<Vector3>>? existingFaceRivets,
        Dictionary<int, List<Vector3>> emittedPoints)
    {
        if (existingFaceRivets != null && existingFaceRivets.TryGetValue(faceIndex, out var ex))
        {
            for (int i = 0; i < ex.Count; i++)
                if (Vector3.DistanceSquared(ex[i], pos) <= minDistSq) return true;
        }
        if (emittedPoints.TryGetValue(faceIndex, out var em))
        {
            for (int i = 0; i < em.Count; i++)
                if (Vector3.DistanceSquared(em[i], pos) <= minDistSq) return true;
        }
        return false;
    }

    static void TrackPoint(Dictionary<int, List<Vector3>> map, int faceIndex, Vector3 pos)
    {
        if (!map.TryGetValue(faceIndex, out var list)) map[faceIndex] = list = new();
        list.Add(pos);
    }

    /// Computes a face's 2D minimum in-plane half-width and principal axis for narrow-strip center-spine collapse.
    static (float HalfWidth, Vector3 SpineStart, Vector3 SpineEnd) MeasureFaceStrip(FacePoly face, float insetMeters)
    {
        var n = SafeNormal(face);
        int count = face.Corners.Length;
        Vector3 origin = Centroid(face.Corners);
        // Pick longest edge as primary strip axis
        Vector3 longDir = Vector3.UnitX;
        float maxEdgeSq = 0f;
        for (int i = 0; i < count; i++)
        {
            var e = face.Corners[(i + 1) % count] - face.Corners[i];
            float lSq = e.LengthSquared();
            if (lSq > maxEdgeSq) { maxEdgeSq = lSq; longDir = Vector3.Normalize(e); }
        }
        Vector3 crossDir = Vector3.Cross(n, longDir);
        if (crossDir.LengthSquared() < 1e-10f) return (0f, origin, origin);
        crossDir = Vector3.Normalize(crossDir);

        float minU = float.MaxValue, maxU = float.MinValue;
        float minV = float.MaxValue, maxV = float.MinValue;
        for (int i = 0; i < count; i++)
        {
            var rel = face.Corners[i] - origin;
            float u = Vector3.Dot(rel, longDir);
            float v = Vector3.Dot(rel, crossDir);
            if (u < minU) minU = u; if (u > maxU) maxU = u;
            if (v < minV) minV = v; if (v > maxV) maxV = v;
        }
        float halfU = 0.5f * (maxU - minU);
        float halfV = 0.5f * (maxV - minV);
        float halfMin = MathF.Min(halfU, halfV);
        float midV = 0.5f * (minV + maxV);
        float endPad = MathF.Min(insetMeters, halfU * 0.4f);
        Vector3 s0 = origin + longDir * (minU + endPad) + crossDir * midV;
        Vector3 s1 = origin + longDir * (maxU - endPad) + crossDir * midV;
        return (halfMin, s0, s1);
    }

    /// Computes the inward perpendicular unit vector on `face` pointing into the polygon from edge `a -> b`.
    static Vector3 InwardEdgeNormal(FacePoly face, Vector3 a, Vector3 b)
    {
        var n = SafeNormal(face);
        var e = b - a;
        if (e.LengthSquared() < 1e-10f) return Vector3.Zero;
        var dir = Vector3.Normalize(e);
        var perp = Vector3.Cross(n, dir);
        if (perp.LengthSquared() < 1e-10f) return Vector3.Zero;
        perp = Vector3.Normalize(perp);
        var mid = (a + b) * 0.5f;
        var toCenter = Centroid(face.Corners) - mid;
        if (Vector3.Dot(perp, toCenter) < 0f) perp = -perp;
        return perp;
    }

    static bool IntersectLinesInPlane(Vector3 p1, Vector3 d1, Vector3 p2, Vector3 d2, Vector3 normal, out Vector3 hit)
    {
        hit = p1;
        var cross = Vector3.Cross(d1, d2);
        float denom = Vector3.Dot(cross, normal);
        if (MathF.Abs(denom) < 1e-5f) return false;
        float t = Vector3.Dot(Vector3.Cross(p2 - p1, d2), normal) / denom;
        if (!float.IsFinite(t)) return false;
        hit = p1 + d1 * t;
        return true;
    }

    /// Builds inset corner positions for a convex/simple face polygon at distance `inset` from each edge.
    static Vector3[] ComputeInsetCorners(FacePoly face, float inset)
    {
        int n = face.Corners.Length;
        var normal = SafeNormal(face);
        var center = Centroid(face.Corners);
        var result = new Vector3[n];

        var lineP = new Vector3[n];
        var lineD = new Vector3[n];
        for (int i = 0; i < n; i++)
        {
            var a = face.Corners[i];
            var b = face.Corners[(i + 1) % n];
            var inward = InwardEdgeNormal(face, a, b);
            lineP[i] = a + inward * inset;
            lineD[i] = (b - a).LengthSquared() > 1e-10f ? Vector3.Normalize(b - a) : Vector3.UnitX;
        }

        for (int i = 0; i < n; i++)
        {
            int prev = (i - 1 + n) % n;
            if (IntersectLinesInPlane(lineP[prev], lineD[prev], lineP[i], lineD[i], normal, out var pt))
            {
                // Clamp acute miter overshoot to 2.5x inset from the corner
                Vector3 corner = face.Corners[i];
                Vector3 delta = pt - corner;
                float maxOff = MathF.Max(inset * 2.5f, 0.01f);
                if (delta.Length() > maxOff)
                    pt = corner + Vector3.Normalize(delta) * maxOff;
                result[i] = RivetAssistMath.ProjectToPlane(pt, center, normal);
            }
            else
            {
                result[i] = RivetAssistMath.ProjectToPlane(lineP[i], center, normal);
            }
        }
        return result;
    }

    static List<Vector3> BuildCentroids(IReadOnlyList<FacePoly> allFaces)
    {
        int maxIdx = -1;
        for (int i = 0; i < allFaces.Count; i++)
            if (allFaces[i].FaceIndex > maxIdx) maxIdx = allFaces[i].FaceIndex;
        var list = new List<Vector3>(Math.Max(0, maxIdx + 1));
        for (int i = 0; i <= maxIdx; i++) list.Add(Vector3.Zero);
        for (int i = 0; i < allFaces.Count; i++)
            if (allFaces[i].FaceIndex >= 0) list[allFaces[i].FaceIndex] = Centroid(allFaces[i].Corners);
        return list;
    }

    /// 1. Face Perimeter & Crease-Seam Inset Rivet Generator.
    public static RivetPlan BuildFacePerimeterRivets(
        IReadOnlyList<FacePoly> allFaces,
        IReadOnlyCollection<int> selectedFaceIndices,
        float insetMeters,
        float spacingMeters,
        float paddingMeters,
        float diameterMeters,
        byte profile,
        RivetRowStyle rowStyle,
        float creaseAngleDeg,
        float rowGapMeters,
        bool mirrorX,
        IReadOnlyDictionary<int, List<Vector3>>? existingFaceRivets = null)
    {
        var lines = new List<RivetLineSpec>();
        var points = new List<RivetPointSpec>();
        if (allFaces == null || allFaces.Count == 0 || selectedFaceIndices == null || selectedFaceIndices.Count == 0)
            return new RivetPlan(lines, points, 0, "Select 1 or more faces first.");

        float inset = Math.Clamp(float.IsFinite(insetMeters) ? insetMeters : 0.025f, 0.002f, 0.5f);
        float spacing = Math.Clamp(float.IsFinite(spacingMeters) ? spacingMeters : 0.05f, 0.005f, 1.0f);
        float padding = Math.Clamp(float.IsFinite(paddingMeters) ? paddingMeters : 0f, 0f, 0.25f);
        float diam = Math.Clamp(float.IsFinite(diameterMeters) ? diameterMeters : 0.018f, 0.003f, 0.2f);
        float rowGap = Math.Clamp(float.IsFinite(rowGapMeters) ? rowGapMeters : 0.025f, 0.005f, 0.25f);
        float creaseCos = MathF.Cos(Math.Clamp(creaseAngleDeg, 0f, 180f) * (MathF.PI / 180f));
        float dedupDist = MathF.Max(0.006f, diam * 0.45f);
        float dedupDistSq = dedupDist * dedupDist;

        var selSet = new HashSet<int>(selectedFaceIndices);
        var byIndex = new Dictionary<int, FacePoly>(allFaces.Count);
        foreach (var f in allFaces) byIndex[f.FaceIndex] = f;

        // Map spatial edges across selected faces to classify boundary vs internal crease edges
        var edgeOwners = new Dictionary<((long, long, long), (long, long, long)), List<FacePoly>>();
        foreach (int fi in selSet)
        {
            if (!byIndex.TryGetValue(fi, out var f) || f.Corners.Length < 3) continue;
            for (int k = 0; k < f.Corners.Length; k++)
            {
                var ek = EdgePosKey(f.Corners[k], f.Corners[(k + 1) % f.Corners.Length]);
                if (!edgeOwners.TryGetValue(ek, out var list)) edgeOwners[ek] = list = new();
                list.Add(f);
            }
        }

        var emittedPts = new Dictionary<int, List<Vector3>>();
        int estCount = 0;

        void EmitLine(int faceIdx, Vector3 s, Vector3 e, bool isMirrored)
        {
            if (Vector3.Distance(s, e) < MinSegmentLen) return;
            var dots = RivetAssistMath.ComputeRivetDots(s, e, spacing, padding);
            int kept = 0;
            foreach (var d in dots)
                if (!IsTooCloseToExisting(faceIdx, d, dedupDistSq, existingFaceRivets, emittedPts)) kept++;
            if (kept == 0) return;

            // If endpoints collide with existing rivets, trim slightly inward
            Vector3 dir = Vector3.Normalize(e - s);
            if (IsTooCloseToExisting(faceIdx, s, dedupDistSq, existingFaceRivets, emittedPts))
                s += dir * MathF.Min(spacing, Vector3.Distance(s, e) * 0.45f);
            if (IsTooCloseToExisting(faceIdx, e, dedupDistSq, existingFaceRivets, emittedPts))
                e -= dir * MathF.Min(spacing, Vector3.Distance(s, e) * 0.45f);
            if (Vector3.Distance(s, e) < MinSegmentLen) return;

            lines.Add(new RivetLineSpec(faceIdx, s, e, profile, isMirrored));
            foreach (var d in RivetAssistMath.ComputeRivetDots(s, e, spacing, padding))
            {
                TrackPoint(emittedPts, faceIdx, d);
                estCount++;
            }
        }

        void EmitPoint(int faceIdx, Vector3 pt, bool isMirrored)
        {
            if (IsTooCloseToExisting(faceIdx, pt, dedupDistSq, existingFaceRivets, emittedPts)) return;
            points.Add(new RivetPointSpec(faceIdx, pt, profile, isMirrored));
            TrackPoint(emittedPts, faceIdx, pt);
            estCount++;
        }

        foreach (int fi in selSet.OrderBy(v => v))
        {
            if (!byIndex.TryGetValue(fi, out var face) || face.Corners.Length < 3) continue;

            // Narrow-strip center-spine collapse guard
            var (halfW, spineS, spineE) = MeasureFaceStrip(face, inset);
            if (halfW < MinStripHalfWidth) continue; // skip < 4 mm micro-sliver
            if (inset > 0.45f * halfW)
            {
                if (rowStyle == RivetRowStyle.CornersOnly)
                {
                    EmitPoint(fi, spineS, false);
                    EmitPoint(fi, spineE, false);
                }
                else
                {
                    EmitLine(fi, spineS, spineE, false);
                }
                continue;
            }

            int n = face.Corners.Length;
            var activeEdge = new bool[n];
            int activeCount = 0;
            var nA = SafeNormal(face);
            for (int k = 0; k < n; k++)
            {
                var ek = EdgePosKey(face.Corners[k], face.Corners[(k + 1) % n]);
                if (!edgeOwners.TryGetValue(ek, out var owners) || owners.Count <= 1)
                {
                    activeEdge[k] = true; // outer boundary of selection
                    activeCount++;
                }
                else
                {
                    // Internal shared edge: keep only if dihedral angle >= creaseAngleDeg
                    bool isCrease = false;
                    foreach (var other in owners)
                    {
                        if (other.FaceIndex == fi) continue;
                        float dot = Vector3.Dot(nA, SafeNormal(other));
                        if (dot <= creaseCos + 1e-4f) { isCrease = true; break; }
                    }
                    if (isCrease) { activeEdge[k] = true; activeCount++; }
                }
            }
            if (activeCount == 0) continue;

            var insetCorners = ComputeInsetCorners(face, inset);

            if (rowStyle == RivetRowStyle.CornersOnly)
            {
                for (int k = 0; k < n; k++)
                    if (activeEdge[k] || activeEdge[(k - 1 + n) % n])
                        EmitPoint(fi, insetCorners[k], false);
                continue;
            }

            // Asymmetric corner lead-in: when two consecutive edges are active and padding < 0.5*spacing,
            // trim the start of edge k by `spacing` so the meeting corner gets exactly 1 crisp rivet!
            bool needLeadTrim = padding < spacing * 0.5f;
            int rowCount = rowStyle is RivetRowStyle.DoubleParallel or RivetRowStyle.DoubleStaggered ? 2 : 1;

            for (int row = 0; row < rowCount; row++)
            {
                float rowInset = inset + row * rowGap;
                if (row > 0 && rowInset > 0.45f * halfW) break;
                var rowCorners = row == 0 ? insetCorners : ComputeInsetCorners(face, rowInset);

                for (int k = 0; k < n; k++)
                {
                    if (!activeEdge[k]) continue;
                    Vector3 s = rowCorners[k];
                    Vector3 e = rowCorners[(k + 1) % n];
                    Vector3 seg = e - s;
                    float segLen = seg.Length();
                    if (segLen < MinSegmentLen) continue;
                    Vector3 dir = seg / segLen;

                    if (rowStyle == RivetRowStyle.DoubleStaggered && row == 1)
                    {
                        // Second staggered zig-zag row: standalone manual points shifted by half-spacing
                        float usable = segLen - 2f * padding;
                        if (usable <= spacing * 0.5f) continue;
                        float offset = padding + spacing * 0.5f;
                        for (float d = offset; d <= segLen - padding - 1e-4f; d += spacing)
                            EmitPoint(fi, s + dir * d, false);
                        continue;
                    }

                    bool prevActive = activeEdge[(k - 1 + n) % n];
                    bool nextActive = activeEdge[(k + 1) % n];
                    if (needLeadTrim && prevActive && segLen > spacing * 1.4f)
                        s += dir * spacing;
                    if (needLeadTrim && nextActive && activeCount == n && k == n - 1 && Vector3.Distance(s, e) > spacing * 1.4f)
                        e -= dir * spacing;

                    EmitLine(fi, s, e, false);
                }
            }
        }

        if (mirrorX)
            AppendMirroredPlan(allFaces, lines, points, existingFaceRivets, emittedPts, dedupDistSq, spacing, padding, ref estCount);

        return new RivetPlan(lines, points, estCount, $"{estCount} rivet{(estCount == 1 ? "" : "s")} ({lines.Count} lines, {points.Count} pts)");
    }

    /// 2. Edge-Seam Offset Rivet Generator (Both sides, Side A, or Side B of selected edges).
    public static RivetPlan BuildEdgeSeamRivets(
        IReadOnlyList<FacePoly> allFaces,
        IReadOnlyList<(Vector3 A, Vector3 B)> selectedEdgePositions,
        float insetMeters,
        float spacingMeters,
        float paddingMeters,
        float diameterMeters,
        byte profile,
        EdgeOffsetSide side,
        RivetRowStyle rowStyle,
        float rowGapMeters,
        bool mirrorX,
        IReadOnlyDictionary<int, List<Vector3>>? existingFaceRivets = null)
    {
        var lines = new List<RivetLineSpec>();
        var points = new List<RivetPointSpec>();
        if (allFaces == null || allFaces.Count == 0 || selectedEdgePositions == null || selectedEdgePositions.Count == 0)
            return new RivetPlan(lines, points, 0, "Select 1 or more edges first.");

        float inset = Math.Clamp(float.IsFinite(insetMeters) ? insetMeters : 0.025f, 0.002f, 0.5f);
        float spacing = Math.Clamp(float.IsFinite(spacingMeters) ? spacingMeters : 0.05f, 0.005f, 1.0f);
        float padding = Math.Clamp(float.IsFinite(paddingMeters) ? paddingMeters : 0f, 0f, 0.25f);
        float diam = Math.Clamp(float.IsFinite(diameterMeters) ? diameterMeters : 0.018f, 0.003f, 0.2f);
        float rowGap = Math.Clamp(float.IsFinite(rowGapMeters) ? rowGapMeters : 0.025f, 0.005f, 0.25f);
        float dedupDist = MathF.Max(0.006f, diam * 0.45f);
        float dedupDistSq = dedupDist * dedupDist;

        // Index all faces by spatial edge key
        var facesByEdge = new Dictionary<((long, long, long), (long, long, long)), List<(FacePoly Face, Vector3 A, Vector3 B)>>();
        foreach (var f in allFaces)
        {
            if (f.Corners.Length < 3) continue;
            for (int k = 0; k < f.Corners.Length; k++)
            {
                var a = f.Corners[k];
                var b = f.Corners[(k + 1) % f.Corners.Length];
                var ek = EdgePosKey(a, b);
                if (!facesByEdge.TryGetValue(ek, out var list)) facesByEdge[ek] = list = new();
                list.Add((f, a, b));
            }
        }

        var emittedPts = new Dictionary<int, List<Vector3>>();
        int estCount = 0;

        foreach (var (ea, eb) in selectedEdgePositions)
        {
            var ek = EdgePosKey(ea, eb);
            if (!facesByEdge.TryGetValue(ek, out var incident) || incident.Count == 0) continue;

            // Order incident faces deterministically by FaceIndex for consistent SideA / SideB
            incident.Sort((x, y) => x.Face.FaceIndex.CompareTo(y.Face.FaceIndex));

            for (int idx = 0; idx < incident.Count; idx++)
            {
                if (side == EdgeOffsetSide.SideA && idx != 0) continue;
                if (side == EdgeOffsetSide.SideB && idx != 1) continue;

                var (face, fa, fb) = incident[idx];
                var inward = InwardEdgeNormal(face, fa, fb);
                if (inward == Vector3.Zero) continue;

                var (halfW, _, _) = MeasureFaceStrip(face, inset);
                if (halfW < MinStripHalfWidth) continue;

                float clampedInset = MathF.Min(inset, halfW * 0.9f);
                int rowCount = rowStyle is RivetRowStyle.DoubleParallel or RivetRowStyle.DoubleStaggered ? 2 : 1;

                for (int row = 0; row < rowCount; row++)
                {
                    float off = clampedInset + row * rowGap;
                    if (row > 0 && off > halfW * 0.95f) break;

                    var s = RivetAssistMath.ProjectToPlane(ea + inward * off, face.Corners[0], SafeNormal(face));
                    var e = RivetAssistMath.ProjectToPlane(eb + inward * off, face.Corners[0], SafeNormal(face));
                    float segLen = Vector3.Distance(s, e);
                    if (segLen < MinSegmentLen) continue;
                    var dir = (e - s) / segLen;

                    // Trim slightly inward from edge endpoints if needed so seam rivets stay inside the face
                    float endTrim = MathF.Min(clampedInset * 0.5f, segLen * 0.25f);
                    s += dir * endTrim;
                    e -= dir * endTrim;
                    segLen = Vector3.Distance(s, e);
                    if (segLen < MinSegmentLen) continue;

                    if (rowStyle == RivetRowStyle.CornersOnly)
                    {
                        if (!IsTooCloseToExisting(face.FaceIndex, s, dedupDistSq, existingFaceRivets, emittedPts))
                        {
                            points.Add(new RivetPointSpec(face.FaceIndex, s, profile, false));
                            TrackPoint(emittedPts, face.FaceIndex, s);
                            estCount++;
                        }
                        if (!IsTooCloseToExisting(face.FaceIndex, e, dedupDistSq, existingFaceRivets, emittedPts))
                        {
                            points.Add(new RivetPointSpec(face.FaceIndex, e, profile, false));
                            TrackPoint(emittedPts, face.FaceIndex, e);
                            estCount++;
                        }
                    }
                    else if (rowStyle == RivetRowStyle.DoubleStaggered && row == 1)
                    {
                        for (float d = padding + spacing * 0.5f; d <= segLen - padding - 1e-4f; d += spacing)
                        {
                            var pt = s + dir * d;
                            if (!IsTooCloseToExisting(face.FaceIndex, pt, dedupDistSq, existingFaceRivets, emittedPts))
                            {
                                points.Add(new RivetPointSpec(face.FaceIndex, pt, profile, false));
                                TrackPoint(emittedPts, face.FaceIndex, pt);
                                estCount++;
                            }
                        }
                    }
                    else
                    {
                        lines.Add(new RivetLineSpec(face.FaceIndex, s, e, profile, false));
                        foreach (var d in RivetAssistMath.ComputeRivetDots(s, e, spacing, padding))
                        {
                            TrackPoint(emittedPts, face.FaceIndex, d);
                            estCount++;
                        }
                    }
                }
            }
        }

        if (mirrorX)
            AppendMirroredPlan(allFaces, lines, points, existingFaceRivets, emittedPts, dedupDistSq, spacing, padding, ref estCount);

        return new RivetPlan(lines, points, estCount, $"{estCount} seam rivet{(estCount == 1 ? "" : "s")} ({lines.Count} lines, {points.Count} pts)");
    }

    /// 3. Bolt Ring / Circular Collar Generator (projects every ring bolt onto the matching armour face).
    public static RivetPlan BuildBoltRing(
        IReadOnlyList<FacePoly> allFaces,
        Vector3 center,
        Vector3 normal,
        float radiusMeters,
        int count,
        float startAngleDeg,
        byte profile,
        float diameterMeters,
        bool connectedLoop,
        bool mirrorX,
        IReadOnlyDictionary<int, List<Vector3>>? existingFaceRivets = null)
    {
        var lines = new List<RivetLineSpec>();
        var points = new List<RivetPointSpec>();
        if (allFaces == null || allFaces.Count == 0 || radiusMeters < 0.005f)
            return new RivetPlan(lines, points, 0, "Invalid bolt ring parameters.");

        int nBolts = Math.Clamp(count, 3, 64);
        float diam = Math.Clamp(float.IsFinite(diameterMeters) ? diameterMeters : 0.018f, 0.003f, 0.2f);
        float dedupDistSq = MathF.Pow(MathF.Max(0.006f, diam * 0.45f), 2f);
        var (nUnit, uAxis, vAxis) = RivetAssistMath.BuildFaceBasis(normal);
        float startRad = startAngleDeg * (MathF.PI / 180f);

        var ringPositions = new List<(int FaceIndex, Vector3 Pos)>(nBolts);
        var emittedPts = new Dictionary<int, List<Vector3>>();

        for (int i = 0; i < nBolts; i++)
        {
            float angle = startRad + MathF.Tau * i / nBolts;
            Vector3 rawPt = center + (uAxis * MathF.Cos(angle) + vAxis * MathF.Sin(angle)) * radiusMeters;

            // Project onto the best matching face (normal within 35 deg and containing rawPt)
            int bestFace = -1;
            Vector3 bestProj = rawPt;
            float bestPlaneDist = 0.04f;
            foreach (var f in allFaces)
            {
                var fn = SafeNormal(f);
                if (Vector3.Dot(fn, nUnit) < 0.70f) continue;
                var proj = RivetAssistMath.ProjectToPlane(rawPt, f.Corners[0], fn);
                float pd = Vector3.Distance(rawPt, proj);
                if (pd <= bestPlaneDist && PointInFacePoly(f, proj, planeTol: 0.008f, edgeMargin: 0.004f))
                {
                    bestPlaneDist = pd;
                    bestFace = f.FaceIndex;
                    bestProj = proj;
                }
            }
            if (bestFace < 0) continue;
            ringPositions.Add((bestFace, bestProj));
        }

        int estCount = 0;
        if (connectedLoop && ringPositions.Count >= 3)
        {
            for (int i = 0; i < ringPositions.Count; i++)
            {
                var a = ringPositions[i];
                var b = ringPositions[(i + 1) % ringPositions.Count];
                lines.Add(new RivetLineSpec(a.FaceIndex, a.Pos, b.Pos, profile, false));
                TrackPoint(emittedPts, a.FaceIndex, a.Pos);
                estCount++;
            }
        }
        else
        {
            foreach (var (fi, pos) in ringPositions)
            {
                if (IsTooCloseToExisting(fi, pos, dedupDistSq, existingFaceRivets, emittedPts)) continue;
                points.Add(new RivetPointSpec(fi, pos, profile, false));
                TrackPoint(emittedPts, fi, pos);
                estCount++;
            }
        }

        if (mirrorX)
            AppendMirroredPlan(allFaces, lines, points, existingFaceRivets, emittedPts, dedupDistSq, 0.05f, 0f, ref estCount);

        return new RivetPlan(lines, points, estCount, $"Bolt ring: {estCount} bolt{(estCount == 1 ? "" : "s")} (R={radiusMeters * 1000f:0} mm)");
    }

    /// 4. Auto-fits a 3D circle `(center, normal, radiusMeters)` from a selected hole/boundary edge loop
    /// (e.g. immediately after Boolean-cutting a hatch, cupola, or mantlet opening!).
    public static bool TryFitHoleRing(
        IReadOnlyList<(Vector3 A, Vector3 B)> selectedEdgePositions,
        IReadOnlyList<FacePoly> allFaces,
        out Vector3 center,
        out Vector3 normal,
        out float radiusMeters)
    {
        center = Vector3.Zero;
        normal = Vector3.UnitY;
        radiusMeters = 0f;
        if (selectedEdgePositions == null || selectedEdgePositions.Count < 3) return false;

        // Deduplicate loop vertices
        var uniquePts = new List<Vector3>();
        var seen = new HashSet<(long, long, long)>();
        foreach (var (a, b) in selectedEdgePositions)
        {
            if (seen.Add(PosKey(a))) uniquePts.Add(a);
            if (seen.Add(PosKey(b))) uniquePts.Add(b);
        }
        if (uniquePts.Count < 3) return false;

        Vector3 sum = Vector3.Zero;
        for (int i = 0; i < uniquePts.Count; i++) sum += uniquePts[i];
        center = sum / uniquePts.Count;

        // Estimate ring plane normal via Newell-like cross sum around center (or average incident face normals)
        Vector3 nAcc = Vector3.Zero;
        foreach (var (a, b) in selectedEdgePositions)
            nAcc += Vector3.Cross(a - center, b - center);

        if (nAcc.LengthSquared() < 1e-8f && allFaces != null)
        {
            var edgeKeys = selectedEdgePositions.Select(e => EdgePosKey(e.A, e.B)).ToHashSet();
            foreach (var f in allFaces)
            {
                for (int k = 0; k < f.Corners.Length; k++)
                {
                    if (edgeKeys.Contains(EdgePosKey(f.Corners[k], f.Corners[(k + 1) % f.Corners.Length])))
                    {
                        nAcc += SafeNormal(f);
                        break;
                    }
                }
            }
        }
        if (nAcc.LengthSquared() < 1e-8f) return false;
        normal = Vector3.Normalize(nAcc);

        // Orient normal to agree with adjacent faces if available
        if (allFaces != null && allFaces.Count > 0)
        {
            var edgeKeys = selectedEdgePositions.Select(e => EdgePosKey(e.A, e.B)).ToHashSet();
            Vector3 faceN = Vector3.Zero;
            foreach (var f in allFaces)
                for (int k = 0; k < f.Corners.Length; k++)
                    if (edgeKeys.Contains(EdgePosKey(f.Corners[k], f.Corners[(k + 1) % f.Corners.Length])))
                    { faceN += SafeNormal(f); break; }
            if (faceN.LengthSquared() > 1e-6f && Vector3.Dot(normal, faceN) < 0f)
                normal = -normal;
        }

        // Compute mean in-plane radius and check circularity
        float rSum = 0f;
        for (int i = 0; i < uniquePts.Count; i++)
        {
            var proj = RivetAssistMath.ProjectToPlane(uniquePts[i], center, normal);
            rSum += Vector3.Distance(proj, center);
        }
        radiusMeters = rSum / uniquePts.Count;
        return float.IsFinite(radiusMeters) && radiusMeters >= 0.01f;
    }

    static void AppendMirroredPlan(
        IReadOnlyList<FacePoly> allFaces,
        List<RivetLineSpec> lines,
        List<RivetPointSpec> points,
        IReadOnlyDictionary<int, List<Vector3>>? existingFaceRivets,
        Dictionary<int, List<Vector3>> emittedPts,
        float dedupDistSq,
        float spacing,
        float padding,
        ref int estCount)
    {
        var centroids = BuildCentroids(allFaces);
        int origLines = lines.Count;
        int origPoints = points.Count;

        for (int i = 0; i < origLines; i++)
        {
            var ln = lines[i];
            var ms = RivetMirrorMath.MirrorX(ln.Start);
            var me = RivetMirrorMath.MirrorX(ln.End);
            if (MathF.Abs(ln.Start.X) <= CenterlineTol && MathF.Abs(ln.End.X) <= CenterlineTol) continue;
            var mid = (ms + me) * 0.5f;
            int mFace = RivetMirrorMath.FindMirrorFaceWithFallback(ln.FaceIndex, mid, centroids, allFaces);
            if (mFace < 0) continue;

            // Skip if mirrored line coincides with original on a symmetric centered plate
            if (Vector3.DistanceSquared(ms, ln.Start) <= dedupDistSq && Vector3.DistanceSquared(me, ln.End) <= dedupDistSq) continue;
            if (Vector3.DistanceSquared(ms, ln.End) <= dedupDistSq && Vector3.DistanceSquared(me, ln.Start) <= dedupDistSq) continue;

            lines.Add(new RivetLineSpec(mFace, ms, me, ln.Profile, IsMirrored: true));
            foreach (var d in RivetAssistMath.ComputeRivetDots(ms, me, spacing, padding))
            {
                if (!IsTooCloseToExisting(mFace, d, dedupDistSq, existingFaceRivets, emittedPts))
                {
                    TrackPoint(emittedPts, mFace, d);
                    estCount++;
                }
            }
        }

        for (int i = 0; i < origPoints; i++)
        {
            var pt = points[i];
            if (MathF.Abs(pt.Position.X) <= CenterlineTol) continue;
            var mp = RivetMirrorMath.MirrorX(pt.Position);
            int mFace = RivetMirrorMath.FindMirrorFaceWithFallback(pt.FaceIndex, mp, centroids, allFaces);
            if (mFace < 0) continue;
            if (IsTooCloseToExisting(mFace, mp, dedupDistSq, existingFaceRivets, emittedPts)) continue;
            points.Add(new RivetPointSpec(mFace, mp, pt.Profile, IsMirrored: true));
            TrackPoint(emittedPts, mFace, mp);
            estCount++;
        }
    }
}
