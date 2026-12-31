using Num = System.Numerics.Vector3;

#if !NET8_0_OR_GREATER
using Sprocket.MeshEditing;
using Sprocket.Vehicles.PlateStructures.Design;
using UnityEngine;
#endif

namespace SprocketQoL;

/// Pure System.Numerics math for 3D Angle Protractor & Set Exact Angle (°).
/// Kept Unity-free so SprocketQoL.Tests can link and unit-test it offline.
public static class AngleProtractorMath
{
    public sealed record AngleReadout(
        Num Apex,
        Num RayA,
        Num RayB,
        float InteriorDeg,
        float BendDeg,
        string ShortLabel,
        string DetailLabel);

    static float ClampDeg(float cosVal) => MathF.Acos(Math.Clamp(cosVal, -1f, 1f)) * (180f / MathF.PI);

    static Num SafeNorm(Num v) => v.LengthSquared() > 1e-12f ? Num.Normalize(v) : Num.Zero;

    /// Measures angle between two edges (shared corner vertex OR skew/non-touching via closest-approach midpoint).
    public static AngleReadout? MeasureTwoEdges(Num a0, Num a1, Num b0, Num b1)
    {
        Num da = a1 - a0, db = b1 - b0;
        if (da.LengthSquared() < 1e-10f || db.LengthSquared() < 1e-10f) return null;

        const float sharedTol = 1e-4f;
        Num apex;
        Num rayA, rayB;
        bool shared = true;

        if (Num.DistanceSquared(a0, b0) <= sharedTol * sharedTol) { apex = (a0 + b0) * 0.5f; rayA = a1 - apex; rayB = b1 - apex; }
        else if (Num.DistanceSquared(a0, b1) <= sharedTol * sharedTol) { apex = (a0 + b1) * 0.5f; rayA = a1 - apex; rayB = b0 - apex; }
        else if (Num.DistanceSquared(a1, b0) <= sharedTol * sharedTol) { apex = (a1 + b0) * 0.5f; rayA = a0 - apex; rayB = b1 - apex; }
        else if (Num.DistanceSquared(a1, b1) <= sharedTol * sharedTol) { apex = (a1 + b1) * 0.5f; rayA = a0 - apex; rayB = b0 - apex; }
        else
        {
            shared = false;
            // Closest approach midpoint between two segments
            Num w0 = a0 - b0;
            float a = Num.Dot(da, da), b = Num.Dot(da, db), c = Num.Dot(db, db);
            float d = Num.Dot(da, w0), e = Num.Dot(db, w0);
            float denom = a * c - b * b;
            float sc = denom > 1e-8f ? Math.Clamp((b * e - c * d) / denom, 0f, 1f) : 0.5f;
            float tc = denom > 1e-8f ? Math.Clamp((a * e - b * d) / denom, 0f, 1f) : 0.5f;
            Num pA = a0 + da * sc, pB = b0 + db * tc;
            apex = (pA + pB) * 0.5f;
            rayA = da;
            rayB = db;
            if (Num.Dot(rayA, rayB) < 0f) rayB = -rayB;
        }

        Num uA = SafeNorm(rayA), uB = SafeNorm(rayB);
        if (uA.LengthSquared() < 0.5f || uB.LengthSquared() < 0.5f) return null;

        float interior = ClampDeg(Num.Dot(uA, uB));
        float bend = 180f - interior;
        float visualLen = Math.Clamp(MathF.Min(rayA.Length(), rayB.Length()) * 0.6f, 0.05f, 0.6f);
        string shortLabel = $"{interior:0.0}° (bend {bend:0.0}°)";
        string detail = shared
            ? $"Corner angle: {interior:0.1}° · Bend: {bend:0.1}°"
            : $"Edge angle: {interior:0.1}° · Complement: {bend:0.1}°";
        return new AngleReadout(apex, uA * visualLen, uB * visualLen, interior, bend, shortLabel, detail);
    }

    /// Measures angle formed by 3 points, choosing the middle point (or sharpest/closest-to-midpoint apex).
    public static AngleReadout? MeasureThreePoints(Num p0, Num p1, Num p2)
    {
        if (Num.DistanceSquared(p0, p1) < 1e-10f || Num.DistanceSquared(p1, p2) < 1e-10f || Num.DistanceSquared(p0, p2) < 1e-10f)
            return null;

        // Default apex = p1 (standard A-B-C ordering); if p0 or p2 is strictly closer to the others' midpoint, pick that as corner
        float d0 = Num.Distance(p0, p1) + Num.Distance(p0, p2);
        float d1 = Num.Distance(p1, p0) + Num.Distance(p1, p2);
        float d2 = Num.Distance(p2, p0) + Num.Distance(p2, p1);
        Num apex = p1, a = p0, b = p2;
        if (d0 < d1 && d0 <= d2) { apex = p0; a = p1; b = p2; }
        else if (d2 < d1 && d2 < d0) { apex = p2; a = p0; b = p1; }

        Num uA = SafeNorm(a - apex), uB = SafeNorm(b - apex);
        if (uA.LengthSquared() < 0.5f || uB.LengthSquared() < 0.5f) return null;

        float interior = ClampDeg(Num.Dot(uA, uB));
        float bend = 180f - interior;
        float visualLen = Math.Clamp(MathF.Min(Num.Distance(a, apex), Num.Distance(b, apex)) * 0.6f, 0.05f, 0.6f);
        return new AngleReadout(apex, uA * visualLen, uB * visualLen, interior, bend,
            $"{interior:0.0}°", $"3-Point angle: {interior:0.1}° · Bend: {bend:0.1}°");
    }

    /// Measures dihedral plate angle and bend angle between two faces.
    public static AngleReadout? MeasureTwoFaces(IReadOnlyList<Num> faceA, IReadOnlyList<Num> faceB)
    {
        if (faceA.Count < 3 || faceB.Count < 3) return null;
        Num nA = SafeNorm(HoleRing.Normal(faceA));
        Num nB = SafeNorm(HoleRing.Normal(faceB));
        if (nA.LengthSquared() < 0.5f || nB.LengthSquared() < 0.5f) return null;

        Num cA = Num.Zero, cB = Num.Zero;
        for (int i = 0; i < faceA.Count; i++) cA += faceA[i];
        cA /= faceA.Count;
        for (int i = 0; i < faceB.Count; i++) cB += faceB[i];
        cB /= faceB.Count;

        // Find shared hinge vertices if adjacent
        var shared = new List<Num>(2);
        for (int i = 0; i < faceA.Count; i++)
            for (int j = 0; j < faceB.Count; j++)
                if (Num.DistanceSquared(faceA[i], faceB[j]) <= 1e-6f) { shared.Add(faceA[i]); break; }

        Num apex = shared.Count >= 2 ? (shared[0] + shared[1]) * 0.5f
            : shared.Count == 1 ? shared[0]
            : (cA + cB) * 0.5f;

        float bend = ClampDeg(Num.Dot(nA, nB)); // 0° = coplanar flat, 90° = right-angle corner
        float interior = 180f - bend;

        Num rayA = SafeNorm(cA - apex);
        Num rayB = SafeNorm(cB - apex);
        if (rayA.LengthSquared() < 0.5f) rayA = nA;
        if (rayB.LengthSquared() < 0.5f) rayB = nB;
        float len = Math.Clamp(Num.Distance(cA, cB) * 0.45f, 0.06f, 0.6f);

        return new AngleReadout(apex, rayA * len, rayB * len, interior, bend,
            $"{interior:0.0}° (bend {bend:0.0}°)",
            $"Plate angle: {interior:0.1}° · Bend: {bend:0.1}°");
    }

    /// Computes tank armour LOS slope angles from vertical and horizontal.
    public static (float FromVerticalDeg, float FromHorizontalDeg)? MeasureSlope(Num normalOrDir, bool isNormal)
    {
        Num u = SafeNorm(normalOrDir);
        if (u.LengthSquared() < 0.5f) return null;
        float absY = Math.Clamp(MathF.Abs(u.Y), 0f, 1f);
        if (isNormal)
        {
            // A vertical plate has normal horizontal (absY = 0 -> 0° from vertical, 90° from horizontal).
            // A flat roof has normal vertical (absY = 1 -> 90° from vertical, 0° from horizontal).
            float fromHoriz = ClampDeg(absY);
            float fromVert = 90f - fromHoriz;
            return (fromVert, fromHoriz);
        }
        else
        {
            // Direction vector along an edge: vertical edge has absY = 1 -> 0° from vertical, 90° from horizontal.
            float fromVert = ClampDeg(absY);
            float fromHoriz = 90f - fromVert;
            return (fromVert, fromHoriz);
        }
    }

    static Num RotateAroundAxis(Num point, Num origin, Num axisUnit, float radians)
    {
        Num v = point - origin;
        float cos = MathF.Cos(radians), sin = MathF.Sin(radians);
        return origin + v * cos + Num.Cross(axisUnit, v) * sin + axisUnit * (Num.Dot(axisUnit, v) * (1f - cos));
    }

    /// Rotates selected corner arm(s) or face flap(s) to an exact target interior angle (1..179 deg).
    /// `anchorMode`: 0 = keep Side A fixed (move Side B), 1 = symmetric around Center, 2 = keep Side B fixed (move Side A).
    public static Dictionary<int, Num> SetExactAngle(
        IReadOnlyList<Num> pos,
        IReadOnlyList<int[]> faces,
        ICollection<int> selectedPoints,
        IReadOnlyList<(int A, int B)> selectedEdges,
        IReadOnlyList<int> selectedFaces,
        float targetDegrees,
        int anchorMode,
        bool moveConnectedFlap)
    {
        var moved = new Dictionary<int, Num>();
        float target = Math.Clamp(targetDegrees, 1f, 179f);

        int apex = -1;
        int armA = -1, armB = -1;
        Num pivot = Num.Zero;
        Num axis = Num.Zero;
        float currentInterior = 0f;
        var vertsSideA = new HashSet<int>();
        var vertsSideB = new HashSet<int>();
        var hingeVerts = new HashSet<int>();

        // Case 1: 2 selected faces sharing a hinge edge
        if (selectedFaces.Count == 2)
        {
            int fA = selectedFaces[0], fB = selectedFaces[1];
            if (fA >= 0 && fA < faces.Count && fB >= 0 && fB < faces.Count)
            {
                var cA = faces[fA];
                var cB = faces[fB];
                var shared = cA.Where(v => Array.IndexOf(cB, v) >= 0).Distinct().ToList();
                if (shared.Count >= 2)
                {
                    hingeVerts.UnionWith(shared);
                    pivot = (pos[shared[0]] + pos[shared[1]]) * 0.5f;
                    axis = SafeNorm(pos[shared[1]] - pos[shared[0]]);
                    Num nA = SafeNorm(HoleRing.Normal(cA.Select(i => pos[i]).ToList()));
                    Num nB = SafeNorm(HoleRing.Normal(cB.Select(i => pos[i]).ToList()));
                    if (axis.LengthSquared() > 0.5f && nA.LengthSquared() > 0.5f && nB.LengthSquared() > 0.5f)
                    {
                        float bend = ClampDeg(Num.Dot(nA, nB));
                        currentInterior = 180f - bend;
                        // Orient axis so positive rotation increases interior angle between side A and side B
                        Num outA = SafeNorm(cA.Aggregate(Num.Zero, (s, i) => s + pos[i]) / cA.Length - pivot);
                        Num outB = SafeNorm(cB.Aggregate(Num.Zero, (s, i) => s + pos[i]) / cB.Length - pivot);
                        if (Num.Dot(Num.Cross(outA, outB), axis) < 0f) axis = -axis;

                        foreach (int v in cA) if (!hingeVerts.Contains(v)) vertsSideA.Add(v);
                        foreach (int v in cB) if (!hingeVerts.Contains(v)) vertsSideB.Add(v);
                        if (moveConnectedFlap)
                        {
                            GrowFlap(faces, vertsSideA, hingeVerts, vertsSideB);
                            GrowFlap(faces, vertsSideB, hingeVerts, vertsSideA);
                        }
                    }
                }
            }
        }

        // Case 2: 2 selected edges sharing an apex vertex
        if (axis.LengthSquared() < 0.5f && selectedEdges.Count == 2)
        {
            var (a0, a1) = selectedEdges[0];
            var (b0, b1) = selectedEdges[1];
            if (a0 == b0) { apex = a0; armA = a1; armB = b1; }
            else if (a0 == b1) { apex = a0; armA = a1; armB = b0; }
            else if (a1 == b0) { apex = a1; armA = a0; armB = b1; }
            else if (a1 == b1) { apex = a1; armA = a0; armB = b0; }
        }

        // Case 3: 3 selected points
        if (axis.LengthSquared() < 0.5f && apex < 0 && selectedPoints.Count == 3)
        {
            var pts = selectedPoints.ToArray();
            float d0 = Num.Distance(pos[pts[0]], pos[pts[1]]) + Num.Distance(pos[pts[0]], pos[pts[2]]);
            float d1 = Num.Distance(pos[pts[1]], pos[pts[0]]) + Num.Distance(pos[pts[1]], pos[pts[2]]);
            float d2 = Num.Distance(pos[pts[2]], pos[pts[0]]) + Num.Distance(pos[pts[2]], pos[pts[1]]);
            if (d0 < d1 && d0 <= d2) { apex = pts[0]; armA = pts[1]; armB = pts[2]; }
            else if (d2 < d1 && d2 < d0) { apex = pts[2]; armA = pts[0]; armB = pts[1]; }
            else { apex = pts[1]; armA = pts[0]; armB = pts[2]; }
        }

        if (axis.LengthSquared() < 0.5f && apex >= 0 && armA >= 0 && armB >= 0)
        {
            pivot = pos[apex];
            hingeVerts.Add(apex);
            Num uA = SafeNorm(pos[armA] - pivot);
            Num uB = SafeNorm(pos[armB] - pivot);
            axis = SafeNorm(Num.Cross(uA, uB));
            if (axis.LengthSquared() < 0.5f) return moved;
            currentInterior = ClampDeg(Num.Dot(uA, uB));
            vertsSideA.Add(armA);
            vertsSideB.Add(armB);
            if (moveConnectedFlap)
            {
                GrowFlap(faces, vertsSideA, hingeVerts, vertsSideB);
                GrowFlap(faces, vertsSideB, hingeVerts, vertsSideA);
            }
        }

        if (axis.LengthSquared() < 0.5f) return moved;

        float deltaRad = (target - currentInterior) * (MathF.PI / 180f);
        if (MathF.Abs(deltaRad) < 1e-5f) return moved;

        if (anchorMode == 0) // Keep Side A fixed -> rotate Side B by +deltaRad
        {
            foreach (int v in vertsSideB) moved[v] = RotateAroundAxis(pos[v], pivot, axis, deltaRad);
        }
        else if (anchorMode == 2) // Keep Side B fixed -> rotate Side A by -deltaRad
        {
            foreach (int v in vertsSideA) moved[v] = RotateAroundAxis(pos[v], pivot, axis, -deltaRad);
        }
        else // Symmetric around Center
        {
            foreach (int v in vertsSideA) moved[v] = RotateAroundAxis(pos[v], pivot, axis, -deltaRad * 0.5f);
            foreach (int v in vertsSideB) moved[v] = RotateAroundAxis(pos[v], pivot, axis, deltaRad * 0.5f);
        }

        return moved;
    }

    static void GrowFlap(IReadOnlyList<int[]> faces, HashSet<int> side, HashSet<int> hinge, HashSet<int> otherSide)
    {
        // One-hop expansion across faces that touch `side` without crossing into `otherSide`
        var added = new List<int>();
        for (int f = 0; f < faces.Count; f++)
        {
            var c = faces[f];
            bool touchesSide = false, touchesOther = false;
            for (int k = 0; k < c.Length; k++)
            {
                if (side.Contains(c[k])) touchesSide = true;
                if (otherSide.Contains(c[k])) touchesOther = true;
            }
            if (!touchesSide || touchesOther) continue;
            for (int k = 0; k < c.Length; k++)
                if (!hinge.Contains(c[k]) && !side.Contains(c[k])) added.Add(c[k]);
        }
        foreach (int v in added) side.Add(v);
    }
}

#if !NET8_0_OR_GREATER
/// 3D Viewport Angle Protractor renderer (draws cyan/amber protractor arc + rays + SprocketGlTheme badge).
internal static class AngleProtractor
{
    static GUIStyle? badgeStyle;

    public static AngleProtractorMath.AngleReadout? MeasureTwoEdges(Num a0, Num a1, Num b0, Num b1)
        => AngleProtractorMath.MeasureTwoEdges(a0, a1, b0, b1);

    public static AngleProtractorMath.AngleReadout? MeasureThreePoints(Num p0, Num p1, Num p2)
        => AngleProtractorMath.MeasureThreePoints(p0, p1, p2);

    public static AngleProtractorMath.AngleReadout? MeasureTwoFaces(IReadOnlyList<Num> faceA, IReadOnlyList<Num> faceB)
        => AngleProtractorMath.MeasureTwoFaces(faceA, faceB);

    public static (float FromVerticalDeg, float FromHorizontalDeg)? MeasureSlope(Num normalOrDir, bool isNormal)
        => AngleProtractorMath.MeasureSlope(normalOrDir, isNormal);

    public static Dictionary<int, Num> SetExactAngle(
        IReadOnlyList<Num> pos, IReadOnlyList<int[]> faces, ICollection<int> selectedPoints,
        IReadOnlyList<(int A, int B)> selectedEdges, IReadOnlyList<int> selectedFaces,
        float targetDegrees, int anchorMode, bool moveConnectedFlap)
        => AngleProtractorMath.SetExactAngle(pos, faces, selectedPoints, selectedEdges, selectedFaces, targetDegrees, anchorMode, moveConnectedFlap);

    internal static AngleProtractorMath.AngleReadout? MeasureSelection(PlateStructureEditor editor, out string? slopeNote)
    {
        slopeNote = null;
        var meshEditor = editor.meshEditor;
        var mesh = meshEditor?.Mesh?.EditMesh;
        if (meshEditor == null || mesh == null) return null;

        var view = new MeshTools.View(mesh);
        var mode = meshEditor.SelectType;

        if (mode == MeshEditType.Face)
        {
            if (view.SelectedFaces.Count == 2)
            {
                var arr = view.SelectedFaces.ToArray();
                var fA = view.Corners[arr[0]].Select(i => view.Pos[i]).ToList();
                var fB = view.Corners[arr[1]].Select(i => view.Pos[i]).ToList();
                return MeasureTwoFaces(fA, fB);
            }
            if (view.SelectedFaces.Count == 1)
            {
                int f = view.SelectedFaces.First();
                var n = HoleRing.Normal(view.Corners[f].Select(i => view.Pos[i]).ToList());
                if (MeasureSlope(n, isNormal: true) is { } s)
                    slopeNote = $"Slope: {s.FromVerticalDeg:0.1}° from vert ({s.FromHorizontalDeg:0.1}° from horiz)";
            }
            return null;
        }

        if (mode == MeshEditType.Edge)
        {
            if (view.SelectedEdges.Count == 2)
            {
                var e0 = view.SelectedEdges[0];
                var e1 = view.SelectedEdges[1];
                return MeasureTwoEdges(view.Pos[e0.A], view.Pos[e0.B], view.Pos[e1.A], view.Pos[e1.B]);
            }
            if (view.SelectedEdges.Count == 1)
            {
                var e0 = view.SelectedEdges[0];
                if (MeasureSlope(view.Pos[e0.B] - view.Pos[e0.A], isNormal: false) is { } s)
                    slopeNote = $"Edge slope: {s.FromVerticalDeg:0.1}° from vert ({s.FromHorizontalDeg:0.1}° from horiz)";
            }
            return null;
        }

        if (mode == MeshEditType.Vertex && view.SelectedPoints.Count == 3)
        {
            var pts = view.SelectedPoints.ToArray();
            return MeasureThreePoints(view.Pos[pts[0]], view.Pos[pts[1]], view.Pos[pts[2]]);
        }

        return null;
    }

    internal static void DrawOverlay(PlateStructureEditor editor)
    {
        if (Event.current?.type != EventType.Repaint || Camera.main is not { } cam) return;
        if (!MeshSelection.TryMeshFrame(editor, out var frame)) return;
        var readout = MeasureSelection(editor, out _);
        if (readout == null) return;

        // Build 3D protractor rays + arc in local space
        Vector3 apex = ToUnity(readout.Apex);
        Vector3 rA = ToUnity(readout.RayA);
        Vector3 rB = ToUnity(readout.RayB);
        float rad = Math.Clamp(MathF.Min(rA.magnitude, rB.magnitude) * 0.72f, 0.04f, 0.45f);
        Vector3 uA = rA.normalized;
        Vector3 uB = rB.normalized;

        const int segs = 18;
        var pts = new List<Vector3>(segs + 4) { apex, apex + rA, apex + rB };
        var edges = new List<int[]> { new[] { 0, 1 }, new[] { 0, 2 } };
        int arcStart = pts.Count;
        for (int i = 0; i <= segs; i++)
        {
            float t = i / (float)segs;
            Vector3 dir = Vector3.Slerp(uA, uB, t).normalized;
            pts.Add(apex + dir * rad);
            if (i > 0) edges.Add(new[] { arcStart + i - 1, arcStart + i });
        }

        GeometryPreview.DrawWire(cam, pts, edges, frame, SprocketGlTheme.Amber);

        // Floating SprocketGlTheme badge at arc midpoint
        Vector3 midLocal = apex + Vector3.Slerp(uA, uB, 0.5f).normalized * (rad * 1.18f);
        Vector3 sp = cam.WorldToScreenPoint(frame.MultiplyPoint3x4(midLocal));
        if (sp.z <= cam.nearClipPlane * 1.01f || !float.IsFinite(sp.x) || !float.IsFinite(sp.y)) return;

        badgeStyle ??= new GUIStyle(GUI.skin.label)
        {
            fontSize = 12,
            fontStyle = FontStyle.Bold,
            alignment = TextAnchor.MiddleCenter,
            normal = { textColor = SprocketGlTheme.Ink },
        };
        float w = Math.Max(84f, badgeStyle.CalcSize(new GUIContent(readout.ShortLabel)).x + 18f);
        var rect = new Rect(
            Math.Clamp(sp.x - w * 0.5f, 8f, Math.Max(8f, Screen.width - w - 8f)),
            Math.Clamp(Screen.height - sp.y - 26f, 8f, Math.Max(8f, Screen.height - 30f)),
            w, 22f);

        if (SprocketGlTheme.EnsureMaterial())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(rect, SprocketGlTheme.Back);
                    SprocketGlTheme.DrawQuad(new Rect(rect.x + 1f, rect.y + 1f, rect.width - 2f, 2f), SprocketGlTheme.Amber);
                    SprocketGlTheme.DrawRectOutline(rect, SprocketGlTheme.Amber);
                }
            }
            finally { GL.PopMatrix(); }
        }
        SprocketGlTheme.WithCleanGuiColor(() => GUI.Label(rect, readout.ShortLabel, badgeStyle));
    }

    static Vector3 ToUnity(Num v) => new(v.X, v.Y, v.Z);
}
#endif
