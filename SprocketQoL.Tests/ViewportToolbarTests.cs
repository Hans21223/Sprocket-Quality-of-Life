using SprocketQoL;

static class ViewportToolbarTests
{
    static int checks;
    static void Check(bool ok, string msg) { checks++; if (!ok) throw new Exception("ViewportToolbarTests: " + msg); }

    public static void Run()
    {
        checks = 0;

        var gizmoIcons = new[]
        {
            ViewportToolbarMath.IconKind.GizmoGlobal,
            ViewportToolbarMath.IconKind.GizmoPlate,
            ViewportToolbarMath.IconKind.GizmoLocal,
            ViewportToolbarMath.IconKind.GizmoNormal,
            ViewportToolbarMath.IconKind.GizmoRef,
        };
        var gizmoBitmaps = new Dictionary<ViewportToolbarMath.IconKind, byte[]>();

        // 1. All 21 SDF icons render cleanly at 64x64 with bold stroke coverage, bounds, & zero outer-border clipping
        foreach (var kind in Enum.GetValues<ViewportToolbarMath.IconKind>())
        {
            var rgba = ViewportToolbarMath.RenderIconRgba(kind);
            Check(rgba.Length == ViewportToolbarMath.IconSize * ViewportToolbarMath.IconSize * 4, $"{kind}: RGBA length");
            int lit = 0, borderLit = 0;
            int minX = ViewportToolbarMath.IconSize, maxX = -1, minY = ViewportToolbarMath.IconSize, maxY = -1;
            for (int y = 0; y < ViewportToolbarMath.IconSize; y++)
            {
                for (int x = 0; x < ViewportToolbarMath.IconSize; x++)
                {
                    int o = (y * ViewportToolbarMath.IconSize + x) * 4;
                    byte a = rgba[o + 3];
                    if (a > 128)
                    {
                        lit++;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                        if (x <= 1 || x >= ViewportToolbarMath.IconSize - 2 || y <= 1 || y >= ViewportToolbarMath.IconSize - 2)
                            borderLit++;
                    }
                    Check(rgba[o] == 255 && rgba[o + 1] == 255 && rgba[o + 2] == 255, $"{kind}: white RGB channel");
                }
            }

            int bw = maxX >= minX ? (maxX - minX + 1) : 0;
            int bh = maxY >= minY ? (maxY - minY + 1) : 0;
            Check(borderLit == 0, $"{kind}: zero outer-border clipping ({borderLit} px)");

            if (kind is ViewportToolbarMath.IconKind.DropUpArrow or ViewportToolbarMath.IconKind.DropDownArrow)
            {
                Check(lit >= 90 && lit <= 320, $"{kind}: crisp compact arrow coverage ({lit} px)");
                Check(bw <= 26 && bh <= 20, $"{kind}: compact arrow footprint ({bw}x{bh})");
            }
            else
            {
                Check(lit >= 450 && lit <= 2400, $"{kind}: bold icon stroke coverage ({lit} px)");
                Check(bw >= 36 && bh >= 36, $"{kind}: bold [5..59] icon bounds ({bw}x{bh})");
            }

            if (Array.IndexOf(gizmoIcons, kind) >= 0)
                gizmoBitmaps[kind] = rgba;
        }

        // 1b. All 5 Gizmo* icons are pairwise visually distinct silhouettes
        for (int i = 0; i < gizmoIcons.Length; i++)
        {
            for (int j = i + 1; j < gizmoIcons.Length; j++)
            {
                var a = gizmoBitmaps[gizmoIcons[i]];
                var b = gizmoBitmaps[gizmoIcons[j]];
                int diffPx = 0;
                for (int p = 3; p < a.Length; p += 4)
                    if (Math.Abs(a[p] - b[p]) > 100) diffPx++;
                Check(diffPx >= 250, $"{gizmoIcons[i]} vs {gizmoIcons[j]}: distinct bold silhouettes ({diffPx} diff px)");
            }
        }

        // 2. Responsive dual-cluster layout across 720p, 1080p, 1440p, 4K and 75%–150% UI scales
        var widths = new[] { (1280f, 32f), (1920f, 32f), (2560f, 34f), (3840f, 44f), (1280f, 46f) };
        foreach (var (w, tile) in widths)
        {
            float leftMax = 260f;
            float rightMin = w - 420f;
            var lay = ViewportToolbarMath.ComputeClusterPlacement(leftMax, rightMin, 7, 7, tile);
            float leftEnd = lay.LeftStartX + (lay.VisibleLeftCount > 0 ? lay.VisibleLeftCount * tile + (lay.VisibleLeftCount - 1) * 4f : 0f);
            Check(lay.LeftStartX >= leftMax + 9.9f, $"w={w} tile={tile}: left clears TransformModeSelectUI");
            Check(lay.RightStartX >= leftEnd + 11.9f, $"w={w} tile={tile}: left & right clusters never collide ({leftEnd} vs {lay.RightStartX})");
            if (w >= 1920f && tile <= 34f)
                Check(lay.VisibleLeftCount == 7 && lay.VisibleRightCount == 7 && !lay.Compacted, $"w={w}: all 14 tiles fit uncompacted");
        }

        // 3. IsBottomBarStripElement rejects buttons inside tall open drop-up popups (Reset / None / All / Invert)
        const float ts = 32f;
        const float rowY = 0f;
        Check(ViewportToolbarMath.IsBottomBarStripElement(rowY, -16f, 16f, 32f, ts), "strip button inside 32px container accepted");
        Check(ViewportToolbarMath.IsBottomBarStripElement(rowY, -14f, 18f, 48f, ts), "strip button inside 48px (<=1.75x) container accepted");
        Check(!ViewportToolbarMath.IsBottomBarStripElement(rowY, -16f, 16f, 220f, ts), "Reset button inside 220px COM/Selection popup rejected");
        Check(!ViewportToolbarMath.IsBottomBarStripElement(rowY, 60f, 92f, 32f, ts), "button far above bottom bar strip rejected");
        Check(!ViewportToolbarMath.IsBottomBarStripElement(rowY, -40f, 40f, 40f, ts), "tall 80px element rejected");

        Console.WriteLine($"VIEWPORT_TOOLBAR_TESTS_OK: {checks} checks");
    }
}
