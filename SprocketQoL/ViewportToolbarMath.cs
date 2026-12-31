using System.Numerics;

namespace SprocketQoL;

/// Pure System.Numerics 64x64 analytical Signed-Distance-Field (SDF) base-game bold vector icon rasterizer
/// and responsive dual-cluster bottom toolbar layout solver. Zero UnityEngine dependency so SprocketQoL.Tests
/// compiles and verifies every icon and layout invariant offline.
public static class ViewportToolbarMath
{
    public const int IconSize = 64;

    public enum IconKind
    {
        GizmoGlobal = 0,
        GizmoPlate = 1,
        GizmoLocal = 2,
        GizmoNormal = 3,
        GizmoRef = 4,
        CyclePlate = 5,
        Proportional = 6,
        HalfGrid = 7,
        PredictSnap = 8,
        RelSnap = 9,
        RotSnap = 10,
        ResetAll = 11,
        Isolate = 12,
        Ortho = 13,
        Fullbright = 14,
        Flashlight = 15,
        NoShadows = 16,
        TurretArcs = 17,
        HideOutline = 18,
        DropUpArrow = 19,
        DropDownArrow = 20,
    }

    public sealed record ClusterLayout(
        float LeftStartX,
        int VisibleLeftCount,
        float RightStartX,
        int VisibleRightCount,
        float Step,
        bool Compacted);

    /// Returns true only when a native Selectable sits on the horizontal bottom-bar strip AND its enclosing
    /// ancestor container under the bar parent is strip-height (`<= 1.75 * tileSize`), rejecting buttons inside
    /// tall open drop-up popups/drawers (such as Sprocket's COM / Selection Reset/None/All/Invert popup).
    public static bool IsBottomBarStripElement(float centerY, float elemMinY, float elemMaxY, float containerHeight, float tileSize)
    {
        if (tileSize <= 1f) return false;
        if (containerHeight > tileSize * 1.75f) return false;
        float elemH = elemMaxY - elemMinY;
        if (elemH <= 0.1f || elemH > tileSize * 1.75f) return false;
        float elemCy = (elemMinY + elemMaxY) * 0.5f;
        return MathF.Abs(elemCy - centerY) <= tileSize * 1.0f;
    }

    /// Solves horizontal placement for the Left (Transform & Snap) and Right (View & Lighting) icon clusters
    /// inside Sprocket's bottom viewport bar between `leftAnchorMaxX` (TransformModeSelectUI) and
    /// `rightAnchorMinX` (OverlaySelectUI), guaranteeing zero overlap and >= `minCenterGap` breathing room.
    public static ClusterLayout ComputeClusterPlacement(
        float leftAnchorMaxX,
        float rightAnchorMinX,
        int leftCount,
        int rightCount,
        float tileSize,
        float tileGap = 4f,
        float anchorMargin = 10f,
        float minCenterGap = 12f)
    {
        tileSize = MathF.Max(16f, tileSize);
        tileGap = MathF.Max(1f, tileGap);
        float step = tileSize + tileGap;
        float avail = MathF.Max(0f, (rightAnchorMinX - anchorMargin) - (leftAnchorMaxX + anchorMargin) - minCenterGap);

        int maxTotal = avail <= 0f ? 0 : (int)MathF.Floor((avail + tileGap) / step);
        int visL = Math.Max(0, leftCount);
        int visR = Math.Max(0, rightCount);
        bool compacted = false;

        while (visL + visR > maxTotal && (visL > 0 || visR > 0))
        {
            compacted = true;
            if (visR >= visL && visR > 0) visR--;
            else if (visL > 0) visL--;
        }

        float leftStartX = leftAnchorMaxX + anchorMargin;
        float rightWidth = visR > 0 ? (visR * tileSize + (visR - 1) * tileGap) : 0f;
        float rightStartX = rightAnchorMinX - anchorMargin - rightWidth;

        return new ClusterLayout(leftStartX, visL, rightStartX, visR, step, compacted);
    }

    /// Renders a 64x64 anti-aliased white vector RGBA bitmap (bottom-to-top for Unity Texture2D.LoadRawTextureData)
    /// matching Sprocket's bold geometric bottom-bar icon style (~5.8 texel primary strokes across [5..59]).
    public static byte[] RenderIconRgba(IconKind kind)
    {
        var alpha = new float[IconSize * IconSize];

        void Blend(int x, int y, float a)
        {
            if ((uint)x >= IconSize || (uint)y >= IconSize || a <= 0f) return;
            int idx = y * IconSize + x;
            alpha[idx] = MathF.Min(1f, MathF.Max(alpha[idx], a));
        }

        void Cutout(int x, int y, float a)
        {
            if ((uint)x >= IconSize || (uint)y >= IconSize || a <= 0f) return;
            int idx = y * IconSize + x;
            alpha[idx] *= Math.Clamp(1f - a, 0f, 1f);
        }

        static float SmoothCov(float dist, float halfWidth)
        {
            float edge = dist - halfWidth;
            return Math.Clamp(0.5f - edge * 0.90f, 0f, 1f);
        }

        static float SegDist(Vector2 p, Vector2 a, Vector2 b)
        {
            Vector2 ab = b - a;
            float lenSq = MathF.Max(1e-6f, ab.LengthSquared());
            float t = Math.Clamp(Vector2.Dot(p - a, ab) / lenSq, 0f, 1f);
            return Vector2.Distance(p, a + ab * t);
        }

        void Segment(Vector2 a, Vector2 b, float width = 5.8f, bool cutHalo = false)
        {
            float hw = width * 0.5f;
            float pad = hw + (cutHalo ? 5.5f : 2.5f);
            int x0 = Math.Max(2, (int)MathF.Floor(MathF.Min(a.X, b.X) - pad));
            int x1 = Math.Min(IconSize - 3, (int)MathF.Ceiling(MathF.Max(a.X, b.X) + pad));
            int y0 = Math.Max(2, (int)MathF.Floor(MathF.Min(a.Y, b.Y) - pad));
            int y1 = Math.Min(IconSize - 3, (int)MathF.Ceiling(MathF.Max(a.Y, b.Y) + pad));
            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    float d = SegDist(new Vector2(x + 0.5f, y + 0.5f), a, b);
                    if (cutHalo) Cutout(x, y, SmoothCov(d, hw + 3.0f));
                    Blend(x, y, SmoothCov(d, hw));
                }
            }
        }

        void Circle(Vector2 c, float r, float width = 5.6f, bool filled = false)
        {
            float hw = width * 0.5f;
            float pad = r + hw + 2.5f;
            int x0 = Math.Max(2, (int)MathF.Floor(c.X - pad));
            int x1 = Math.Min(IconSize - 3, (int)MathF.Ceiling(c.X + pad));
            int y0 = Math.Max(2, (int)MathF.Floor(c.Y - pad));
            int y1 = Math.Min(IconSize - 3, (int)MathF.Ceiling(c.Y + pad));
            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    float d = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), c);
                    float cov = filled ? SmoothCov(d, r) : SmoothCov(MathF.Abs(d - r), hw);
                    Blend(x, y, cov);
                }
            }
        }

        void CutCircle(Vector2 c, float r)
        {
            float pad = r + 2.5f;
            int x0 = Math.Max(2, (int)MathF.Floor(c.X - pad));
            int x1 = Math.Min(IconSize - 3, (int)MathF.Ceiling(c.X + pad));
            int y0 = Math.Max(2, (int)MathF.Floor(c.Y - pad));
            int y1 = Math.Min(IconSize - 3, (int)MathF.Ceiling(c.Y + pad));
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                    Cutout(x, y, SmoothCov(Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), c), r));
        }

        void Arc(Vector2 c, float r, float startDeg, float endDeg, float width = 5.6f)
        {
            int steps = Math.Max(14, (int)MathF.Ceiling(MathF.Abs(endDeg - startDeg) / 6f));
            for (int i = 0; i < steps; i++)
            {
                float a0 = (startDeg + (endDeg - startDeg) * (i / (float)steps)) * (MathF.PI / 180f);
                float a1 = (startDeg + (endDeg - startDeg) * ((i + 1) / (float)steps)) * (MathF.PI / 180f);
                Segment(c + new Vector2(MathF.Cos(a0), MathF.Sin(a0)) * r,
                        c + new Vector2(MathF.Cos(a1), MathF.Sin(a1)) * r, width);
            }
        }

        static float Cross2(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

        void FilledTri(Vector2 a, Vector2 b, Vector2 c)
        {
            if (Cross2(b - a, c - a) < 0f) (b, c) = (c, b);
            int x0 = Math.Max(2, (int)MathF.Floor(MathF.Min(a.X, MathF.Min(b.X, c.X)) - 2f));
            int x1 = Math.Min(IconSize - 3, (int)MathF.Ceiling(MathF.Max(a.X, MathF.Max(b.X, c.X)) + 2f));
            int y0 = Math.Max(2, (int)MathF.Floor(MathF.Min(a.Y, MathF.Min(b.Y, c.Y)) - 2f));
            int y1 = Math.Min(IconSize - 3, (int)MathF.Ceiling(MathF.Max(a.Y, MathF.Max(b.Y, c.Y)) + 2f));
            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    var p = new Vector2(x + 0.5f, y + 0.5f);
                    bool inside = Cross2(b - a, p - a) >= 0f
                               && Cross2(c - b, p - b) >= 0f
                               && Cross2(a - c, p - c) >= 0f;
                    float d = MathF.Min(SegDist(p, a, b), MathF.Min(SegDist(p, b, c), SegDist(p, c, a)));
                    Blend(x, y, SmoothCov(inside ? -d : d, 0.45f));
                }
            }
        }

        void FilledPoly4(Vector2 a, Vector2 b, Vector2 c, Vector2 d)
        {
            FilledTri(a, b, c);
            FilledTri(a, c, d);
        }

        void RoundedRectStroke(float x0, float y0, float x1, float y1, float radius, float width = 5.6f, bool filled = false)
        {
            Vector2 center = new((x0 + x1) * 0.5f, (y0 + y1) * 0.5f);
            Vector2 half = new((x1 - x0) * 0.5f, (y1 - y0) * 0.5f);
            float r = MathF.Min(radius, MathF.Min(half.X, half.Y));
            Vector2 b = half - new Vector2(r, r);
            float hw = width * 0.5f;
            float pad = hw + 2.5f;
            int ix0 = Math.Max(2, (int)MathF.Floor(x0 - pad));
            int ix1 = Math.Min(IconSize - 3, (int)MathF.Ceiling(x1 + pad));
            int iy0 = Math.Max(2, (int)MathF.Floor(y0 - pad));
            int iy1 = Math.Min(IconSize - 3, (int)MathF.Ceiling(y1 + pad));
            for (int y = iy0; y <= iy1; y++)
            {
                for (int x = ix0; x <= ix1; x++)
                {
                    var p = new Vector2(x + 0.5f, y + 0.5f) - center;
                    var q = new Vector2(MathF.Abs(p.X), MathF.Abs(p.Y)) - b;
                    float outer = new Vector2(MathF.Max(q.X, 0f), MathF.Max(q.Y, 0f)).Length();
                    float inner = MathF.Min(MathF.Max(q.X, q.Y), 0f);
                    float sd = outer + inner - r;
                    float cov = filled ? SmoothCov(sd, 0f) : SmoothCov(MathF.Abs(sd), hw);
                    Blend(x, y, cov);
                }
            }
        }

        void SolidArrow(Vector2 a, Vector2 tip, float shaftW = 5.8f, float headLen = 13.5f, float headHalfW = 8.2f)
        {
            var dir = tip - a;
            float len = dir.Length();
            if (len < 1e-4f) return;
            dir /= len;
            var perp = new Vector2(-dir.Y, dir.X);
            Vector2 basePt = tip - dir * MathF.Min(headLen, len * 0.7f);
            if (len > headLen * 0.6f)
                Segment(a, basePt + dir * 1.5f, shaftW);
            FilledTri(tip, basePt + perp * headHalfW, basePt - perp * headHalfW);
        }

        switch (kind)
        {
            case IconKind.GizmoGlobal:
                // 4-way filled-arrow cross + bold center ring
                SolidArrow(new(32, 32), new(32, 58), 5.6f, 11.5f, 7.5f);
                SolidArrow(new(32, 32), new(32, 6), 5.6f, 11.5f, 7.5f);
                SolidArrow(new(32, 32), new(58, 32), 5.6f, 11.5f, 7.5f);
                SolidArrow(new(32, 32), new(6, 32), 5.6f, 11.5f, 7.5f);
                CutCircle(new(32, 32), 9.5f);
                Circle(new(32, 32), 8.2f, 4.8f);
                break;

            case IconKind.GizmoPlate:
                // 32°-sloped thick armour slab + perpendicular solid-head normal arrow
                FilledPoly4(new(7, 17), new(51, 44), new(56, 36), new(12, 9));
                SolidArrow(new(31, 29), new(17, 56), 5.8f, 13.5f, 8.6f);
                break;

            case IconKind.GizmoLocal:
                // Tilted L-axes with solid arrowheads meeting at a solid corner block
                SolidArrow(new(16, 16), new(22, 57), 5.8f, 13.0f, 8.2f);
                SolidArrow(new(16, 16), new(57, 24), 5.8f, 13.0f, 8.2f);
                RoundedRectStroke(9, 9, 23, 23, 2.5f, filled: true);
                break;

            case IconKind.GizmoNormal:
                // Horizontal edge bar + bold center node + large upward solid-head normal arrow
                Segment(new(7, 14), new(57, 14), 6.0f);
                Circle(new(32, 14), 7.2f, 1f, filled: true);
                SolidArrow(new(32, 18), new(32, 58), 6.0f, 14.5f, 9.5f);
                break;

            case IconKind.GizmoRef:
                // Bold crosshair ring + upward solid-head reference arrow
                Circle(new(32, 23), 13.5f, 5.4f);
                Segment(new(8, 23), new(20, 23), 5.0f);
                Segment(new(44, 23), new(56, 23), 5.0f);
                Segment(new(32, 7), new(32, 13), 5.0f);
                SolidArrow(new(32, 25), new(32, 58), 5.8f, 13.5f, 8.8f);
                break;

            case IconKind.CyclePlate:
                // Circular cycle arc with solid head + two bold sloped plate bars
                Arc(new(32, 32), 22f, 25f, 305f, 5.8f);
                FilledTri(new(55, 34), new(43, 47), new(58, 49));
                Segment(new(21, 25), new(41, 30), 5.2f);
                Segment(new(21, 36), new(41, 41), 5.2f);
                break;

            case IconKind.Proportional:
                // Bold outer falloff ring + solid r=8.5 center disc
                Circle(new(32, 32), 22.5f, 5.8f);
                Circle(new(32, 32), 8.5f, 1f, filled: true);
                break;

            case IconKind.HalfGrid:
                // Rounded [7..57] square + bold 2x2 cross
                RoundedRectStroke(8, 8, 56, 56, 6f, 5.8f);
                Segment(new(32, 9), new(32, 55), 5.4f);
                Segment(new(9, 32), new(55, 32), 5.4f);
                break;

            case IconKind.PredictSnap:
                // Bold hollow diamond + 4 outer snap ticks
                Segment(new(32, 47), new(47, 32), 5.6f);
                Segment(new(47, 32), new(32, 17), 5.6f);
                Segment(new(32, 17), new(17, 32), 5.6f);
                Segment(new(17, 32), new(32, 47), 5.6f);
                Segment(new(32, 58), new(32, 52), 5.6f);
                Segment(new(32, 12), new(32, 6), 5.6f);
                Segment(new(6, 32), new(12, 32), 5.6f);
                Segment(new(52, 32), new(58, 32), 5.6f);
                break;

            case IconKind.RelSnap:
                // Solid origin square + diagonal solid-head arrow + hollow target square
                RoundedRectStroke(7, 7, 21, 21, 2.5f, filled: true);
                SolidArrow(new(19, 19), new(44, 44), 5.6f, 12.5f, 8.0f);
                RoundedRectStroke(43, 43, 57, 57, 2.5f, 4.8f);
                break;

            case IconKind.RotSnap:
                // 70° angle wedge + curved arc with solid head
                Segment(new(11, 13), new(56, 13), 5.8f);
                Segment(new(11, 13), new(26, 56), 5.8f);
                Arc(new(11, 13), 31f, 8f, 64f, 5.4f);
                FilledTri(new(25, 45), new(37, 43), new(30, 32));
                Circle(new(11, 13), 4.2f, 1f, filled: true);
                break;

            case IconKind.ResetAll:
                // Bold counter-clockwise reset arrow
                Arc(new(32, 32), 21f, 60f, 345f, 6.0f);
                FilledTri(new(18, 52), new(33, 56), new(27, 41));
                break;

            case IconKind.Isolate:
                // Bold eye silhouette + solid pupil (tall open almond eye spanning >= 38 texels vertically)
                Arc(new(32, 16), 32f, 38f, 142f, 5.8f);
                Arc(new(32, 48), 32f, 218f, 322f, 5.8f);
                Circle(new(32, 32), 10.5f, 1f, filled: true);
                break;

            case IconKind.Ortho:
                // Bold isometric hex-cube
                Vector2 c = new(32, 32);
                Vector2 top = new(32, 56), bot = new(32, 8);
                Vector2 ul = new(11, 44), ur = new(53, 44);
                Vector2 ll = new(11, 20), lr = new(53, 20);
                Segment(top, ur, 5.6f); Segment(ur, lr, 5.6f); Segment(lr, bot, 5.6f);
                Segment(bot, ll, 5.6f); Segment(ll, ul, 5.6f); Segment(ul, top, 5.6f);
                Segment(ul, c, 5.0f); Segment(ur, c, 5.0f); Segment(c, bot, 5.0f);
                break;

            case IconKind.Fullbright:
                // Solid r=11 sun + 8 chunky rays
                Circle(new(32, 32), 11.0f, 1f, filled: true);
                for (int i = 0; i < 8; i++)
                {
                    float a = i * (MathF.PI / 4f);
                    var dir = new Vector2(MathF.Cos(a), MathF.Sin(a));
                    Segment(new Vector2(32, 32) + dir * 16.5f, new Vector2(32, 32) + dir * 25.0f, 5.6f);
                }
                break;

            case IconKind.Flashlight:
                // Solid angled torch body + flared head + 2 bold rays
                FilledPoly4(new(8, 22), new(24, 38), new(30, 32), new(14, 16));
                FilledPoly4(new(21, 42), new(32, 48), new(41, 39), new(34, 28));
                Segment(new(40, 48), new(55, 55), 5.6f);
                Segment(new(44, 35), new(57, 30), 5.6f);
                break;

            case IconKind.NoShadows:
                // Half-filled circle + cutout diagonal slash
                Circle(new(32, 32), 20.5f, 5.6f);
                for (int y = 11; y <= 53; y++)
                    for (int x = 32; x <= 53; x++)
                    {
                        float d = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), new Vector2(32, 32));
                        Blend(x, y, SmoothCov(d, 20.5f));
                    }
                Segment(new(10, 54), new(54, 10), 6.0f, cutHalo: true);
                break;

            case IconKind.TurretArcs:
                // Solid turret base + thick barrel + 100° traverse sector arc
                Circle(new(32, 18), 9.5f, 1f, filled: true);
                Segment(new(32, 22), new(32, 55), 6.0f);
                Arc(new(32, 18), 31f, 40f, 140f, 5.6f);
                break;

            case IconKind.HideOutline:
                // 4-corner rounded brackets + cutout diagonal slash
                Segment(new(10, 54), new(24, 54), 5.8f);
                Segment(new(10, 54), new(10, 40), 5.8f);
                Segment(new(54, 54), new(40, 54), 5.8f);
                Segment(new(54, 54), new(54, 40), 5.8f);
                Segment(new(10, 10), new(24, 10), 5.8f);
                Segment(new(10, 10), new(10, 24), 5.8f);
                Segment(new(54, 10), new(40, 10), 5.8f);
                Segment(new(54, 10), new(54, 24), 5.8f);
                Segment(new(10, 54), new(54, 10), 6.0f, cutHalo: true);
                break;

            case IconKind.DropUpArrow:
                // Crisp 20x14 texel upward triangle matching Sprocket's far-right ▲
                FilledTri(new(32, 39), new(22, 25), new(42, 25));
                break;

            case IconKind.DropDownArrow:
                // Crisp 20x14 texel downward triangle when popover is open
                FilledTri(new(32, 25), new(42, 39), new(22, 39));
                break;
        }

        var rgba = new byte[IconSize * IconSize * 4];
        for (int i = 0; i < alpha.Length; i++)
        {
            byte a = (byte)Math.Clamp((int)MathF.Round(alpha[i] * 255f), 0, 255);
            int o = i * 4;
            rgba[o] = 255;
            rgba[o + 1] = 255;
            rgba[o + 2] = 255;
            rgba[o + 3] = a;
        }
        return rgba;
    }
}
