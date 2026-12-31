using UnityEngine;
using UnityEngine.InputSystem;

namespace SprocketQoL;

/// Wheel-shaped visual bind customizer ("the UI is a wheel itself") for the 2.0 Radial Wheel Menu.
/// Renders a live interactive 8-slice GL wheel on the left (click to select, drag slice-to-slice to swap)
/// and a searchable catalog of all actions & outer sub-ring groups on the right.
/// Uses pure GL + GUI.Label + Keyboard.current input (zero GUI.TextField / GUI.BeginScrollView / GUI.DrawTexture)
/// so it is 100% safe on Sprocket's stripped Unity 6 IL2CPP build and matches Sprocket's matte charcoal + warm brass UI.
internal static class RadialWheelCustomizer
{
    static readonly WheelContext[] ContextOrder = { WheelContext.Object, WheelContext.Points, WheelContext.Edges, WheelContext.Faces };
    static readonly string[] ContextLabels = { "Object / Add-on", "Points", "Edges", "Faces" };

    // Battle Editor / base-game Sprocket UI palette (SprocketBattles/Ui.cs):
    // Near-black olive panels, white Ink text, subtle white Edge borders, and Amber as the single accent.
    static readonly Color ColBackdrop = new(0f, 0f, 0f, 0.50f);                 // Scrim
    static readonly Color ColPanel = new(0.02f, 0.022f, 0.021f, 0.94f);         // Back
    static readonly Color ColCard = new(0.12f, 0.122f, 0.12f, 0.96f);           // Raised
    static readonly Color ColCardEmpty = new(0.02f, 0.022f, 0.021f, 0.72f);     // Back (empty)
    static readonly Color ColField = new(0.20f, 0.20f, 0.20f, 0.92f);           // Field
    static readonly Color ColHover = new(0.20f, 0.202f, 0.198f, 1.00f);         // Hover
    static readonly Color ColBorder = new(1f, 1f, 1f, 0.12f);                   // Edge
    static readonly Color ColAccent = new(0.93f, 0.62f, 0.30f, 1.00f);          // Amber
    static readonly Color ColAccentSoft = new(0.26f, 0.22f, 0.17f, 0.96f);      // Raised + subtle Amber wash
    static readonly Color ColOnAccent = new(0.10f, 0.07f, 0.02f, 1.00f);        // OnAmber
    static readonly Color ColAccentBorder = new(0.93f, 0.62f, 0.30f, 0.95f);    // Amber border
    static readonly Color ColDropTarget = new(0.32f, 0.40f, 0.28f, 0.95f);      // muted olive swap highlight
    static readonly Color ColText = new(0.95f, 0.95f, 0.93f, 1.00f);            // Ink
    static readonly Color ColMuted = new(0.62f, 0.62f, 0.60f, 1.00f);           // Dim
    static readonly Color ColFaint = new(0.42f, 0.42f, 0.40f, 1.00f);           // Faint

    static readonly (Key Key, char Lower, char Upper)[] SearchKeys =
    {
        (Key.A, 'a', 'A'), (Key.B, 'b', 'B'), (Key.C, 'c', 'C'), (Key.D, 'd', 'D'),
        (Key.E, 'e', 'E'), (Key.F, 'f', 'F'), (Key.G, 'g', 'G'), (Key.H, 'h', 'H'),
        (Key.I, 'i', 'I'), (Key.J, 'j', 'J'), (Key.K, 'k', 'K'), (Key.L, 'l', 'L'),
        (Key.M, 'm', 'M'), (Key.N, 'n', 'N'), (Key.O, 'o', 'O'), (Key.P, 'p', 'P'),
        (Key.Q, 'q', 'Q'), (Key.R, 'r', 'R'), (Key.S, 's', 'S'), (Key.T, 't', 'T'),
        (Key.U, 'u', 'U'), (Key.V, 'v', 'V'), (Key.W, 'w', 'W'), (Key.X, 'x', 'X'),
        (Key.Y, 'y', 'Y'), (Key.Z, 'z', 'Z'),
        (Key.Digit0, '0', '0'), (Key.Digit1, '1', '1'), (Key.Digit2, '2', '2'), (Key.Digit3, '3', '3'),
        (Key.Digit4, '4', '4'), (Key.Digit5, '5', '5'), (Key.Digit6, '6', '6'), (Key.Digit7, '7', '7'),
        (Key.Digit8, '8', '8'), (Key.Digit9, '9', '9'),
        (Key.Space, ' ', ' '), (Key.Minus, '-', '_'), (Key.Period, '.', '.'), (Key.Slash, '/', '/'),
    };

    static bool isOpen;
    static WheelContext activeContext = WheelContext.Object;
    static int selectedSlice;
    static int dragFromSlice = -1;
    static Vector2 dragStartPos;
    static bool dragging;
    static string search = "";
    static int scrollOffset;
    static int lastMaxScroll;
    static float backspaceNextAt;
    static int lastUpdateFrame = -1;

    static readonly List<(Rect Rect, Action OnClick)> hitRects = new();
    static Vector2 lastWheelCenter;
    static float lastWheelInnerR, lastWheelOuterR;
    static bool hasWheelGeometry;

    static GUIStyle? titleStyle, sliceStyle, smallStyle, smallLeftStyle, btnLabelStyle, primaryBtnLabelStyle, itemLabelStyle, itemActiveLabelStyle, itemNoteStyle;

    internal static bool IsOpen => isOpen;

    static Vector2 MouseGuiPos()
    {
        if (Mouse.current is not { } m) return new Vector2(-1000f, -1000f);
        var p = m.position.ReadValue();
        return new Vector2(p.x, Screen.height - p.y);
    }

    internal static void OpenWindow() => OpenWindow(null);

    internal static void OpenWindow(WheelContext? initialContext)
    {
        RadialWheelMenu.Close();
        if (initialContext is { } ctx) activeContext = ctx;
        selectedSlice = 0;
        dragFromSlice = -1;
        dragging = false;
        search = "";
        scrollOffset = 0;
        lastMaxScroll = 0;
        hitRects.Clear();
        hasWheelGeometry = false;
        isOpen = true;
    }

    internal static void Close()
    {
        isOpen = false;
        dragFromSlice = -1;
        dragging = false;
        hitRects.Clear();
        hasWheelGeometry = false;
    }

    internal static void Update()
    {
        if (!isOpen) return;
        InputShield.Claim();

        int frame = Time.frameCount;
        if (frame == lastUpdateFrame) return;
        lastUpdateFrame = frame;

        if (Keyboard.current is { } kb)
        {
            if (kb.escapeKey.wasPressedThisFrame) { Close(); return; }

            // Manual Keyboard.current text capture (replaces stripped GUI.TextField)
            if (kb.backspaceKey.wasPressedThisFrame)
            {
                if (search.Length > 0) { search = search[..^1]; scrollOffset = 0; }
                backspaceNextAt = Time.unscaledTime + 0.35f;
            }
            else if (kb.backspaceKey.isPressed && Time.unscaledTime >= backspaceNextAt && search.Length > 0)
            {
                search = search[..^1];
                scrollOffset = 0;
                backspaceNextAt = Time.unscaledTime + 0.05f;
            }
            else if (kb.deleteKey.wasPressedThisFrame && search.Length > 0)
            {
                search = "";
                scrollOffset = 0;
            }
            else if (!kb.ctrlKey.isPressed && !kb.altKey.isPressed)
            {
                bool shift = kb.shiftKey.isPressed;
                for (int i = 0; i < SearchKeys.Length; i++)
                {
                    var (key, lo, hi) = SearchKeys[i];
                    if (kb[key].wasPressedThisFrame && search.Length < 40)
                    {
                        search += shift ? hi : lo;
                        scrollOffset = 0;
                    }
                }
            }
        }

        // Mouse input: catalog scroll, button/item clicks, and wheel slice select/drag-to-swap
        if (Mouse.current is { } mouse)
        {
            float sy = mouse.scroll.ReadValue().y;
            if (MathF.Abs(sy) > 0.01f)
                scrollOffset = Math.Clamp(scrollOffset + (sy > 0 ? -2 : 2), 0, Math.Max(0, lastMaxScroll));

            Vector2 mp = MouseGuiPos();
            int hoveredSlice = -1;
            if (hasWheelGeometry)
            {
                Vector2 rel = mp - lastWheelCenter;
                float dist = rel.magnitude;
                if (dist >= lastWheelInnerR && dist <= lastWheelOuterR * 1.12f)
                    hoveredSlice = RadialWheelMath.AngleToSlice(rel.x, rel.y);
            }

            if (mouse.leftButton.wasPressedThisFrame)
            {
                bool handled = false;
                for (int i = 0; i < hitRects.Count; i++)
                {
                    if (hitRects[i].Rect.Contains(mp))
                    {
                        hitRects[i].OnClick();
                        handled = true;
                        break;
                    }
                }
                if (!handled && hoveredSlice >= 0)
                {
                    selectedSlice = hoveredSlice;
                    dragFromSlice = hoveredSlice;
                    dragStartPos = mp;
                    dragging = false;
                }
            }
            else if (mouse.leftButton.isPressed && dragFromSlice >= 0)
            {
                if ((mp - dragStartPos).magnitude > 8f) dragging = true;
            }
            else if (mouse.leftButton.wasReleasedThisFrame && dragFromSlice >= 0)
            {
                if (dragging && hoveredSlice >= 0 && hoveredSlice != dragFromSlice)
                {
                    RadialWheelMenu.Layout.Swap(activeContext, dragFromSlice, hoveredSlice);
                    RadialWheelMenu.SaveLayout();
                    selectedSlice = hoveredSlice;
                }
                dragFromSlice = -1;
                dragging = false;
            }
        }
    }

    static void EnsureStyles()
    {
        titleStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 16, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft };
        titleStyle.normal.textColor = ColAccentBorder;

        sliceStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, wordWrap = true };
        sliceStyle.normal.textColor = ColText;

        smallStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, alignment = TextAnchor.MiddleCenter, wordWrap = true };
        smallStyle.normal.textColor = ColMuted;

        smallLeftStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 12, alignment = TextAnchor.MiddleLeft };
        smallLeftStyle.normal.textColor = ColText;

        btnLabelStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 12, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
        btnLabelStyle.normal.textColor = ColText;

        primaryBtnLabelStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 12, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
        primaryBtnLabelStyle.normal.textColor = ColOnAccent;

        itemLabelStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 12, alignment = TextAnchor.MiddleLeft };
        itemLabelStyle.normal.textColor = ColText;

        itemActiveLabelStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 12, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft };
        itemActiveLabelStyle.normal.textColor = ColText;

        itemNoteStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, alignment = TextAnchor.MiddleRight };
        itemNoteStyle.normal.textColor = ColMuted;
    }

    static void DrawBrackets(Rect r, Color color, float arm = 7f)
    {
        GL.Begin(GL.LINES);
        GL.Color(color);
        // Left bracket [
        GL.Vertex3(r.xMin, r.yMin, 0); GL.Vertex3(r.xMin + arm, r.yMin, 0);
        GL.Vertex3(r.xMin, r.yMin, 0); GL.Vertex3(r.xMin, r.yMax, 0);
        GL.Vertex3(r.xMin, r.yMax, 0); GL.Vertex3(r.xMin + arm, r.yMax, 0);
        // Right bracket ]
        GL.Vertex3(r.xMax, r.yMin, 0); GL.Vertex3(r.xMax - arm, r.yMin, 0);
        GL.Vertex3(r.xMax, r.yMin, 0); GL.Vertex3(r.xMax, r.yMax, 0);
        GL.Vertex3(r.xMax, r.yMax, 0); GL.Vertex3(r.xMax - arm, r.yMax, 0);
        GL.End();
    }

    static void FlatButton(Rect rect, string label, Vector2 mousePos, Action onClick, bool active = false, bool primary = false)
    {
        bool hovered = rect.Contains(mousePos);
        if (RadialWheelMenu.EnsureMaterial())
        {
            bool pushed = false;
            try
            {
                GL.PushMatrix(); pushed = true;
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (RadialWheelMenu.BeginGlPass())
                {
                    if (primary)
                    {
                        Color fill = hovered ? new Color(0.98f, 0.70f, 0.38f, 1f) : ColAccent;
                        RadialWheelMenu.DrawQuad(rect, fill);
                    }
                    else if (active)
                    {
                        RadialWheelMenu.DrawQuad(rect, new Color(1f, 1f, 1f, 0.05f));
                        DrawBrackets(new Rect(rect.x + 4, rect.y + 3, rect.width - 8, rect.height - 6), ColAccent);
                    }
                    else
                    {
                        RadialWheelMenu.DrawQuad(rect, hovered ? ColHover : ColCard);
                        RadialWheelMenu.DrawRectOutline(rect, hovered ? new Color(1f, 1f, 1f, 0.22f) : ColBorder);
                    }
                }
            }
            finally { if (pushed) GL.PopMatrix(); }
        }
        GUI.Label(rect, active ? label.ToUpperInvariant() : label, primary ? primaryBtnLabelStyle : btnLabelStyle);
        hitRects.Add((rect, onClick));
    }

    internal static void Draw()
    {
        if (!isOpen || Event.current?.type != EventType.Repaint) return;
        EnsureStyles();
        SprocketGlTheme.WithCleanGuiColor(DrawBody);
    }

    static void DrawBody()
    {
        hitRects.Clear();

        float w = Math.Min(820f, Screen.width - 40f);
        float h = Math.Min(560f, Screen.height - 40f);
        var win = new Rect((Screen.width - w) * 0.5f, (Screen.height - h) * 0.5f, w, h);
        Vector2 mousePos = MouseGuiPos();

        // Modal backdrop + matte charcoal frame
        if (RadialWheelMenu.EnsureMaterial())
        {
            bool pushed = false;
            try
            {
                GL.PushMatrix(); pushed = true;
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (RadialWheelMenu.BeginGlPass())
                {
                    RadialWheelMenu.DrawQuad(new Rect(0, 0, Screen.width, Screen.height), ColBackdrop);
                    RadialWheelMenu.DrawQuad(win, ColPanel);
                    RadialWheelMenu.DrawRectOutline(win, ColAccentBorder);
                }
            }
            finally { if (pushed) GL.PopMatrix(); }
        }

        // Top bar: Title + Done
        GUI.Label(new Rect(win.x + 16, win.y + 10, 340, 28), "Customize Radial Wheel", titleStyle);
        FlatButton(new Rect(win.xMax - 94, win.y + 10, 78, 26), "Done", mousePos, () =>
        {
            RadialWheelMenu.SaveLayout();
            Close();
        }, primary: true);

        // Context tabs
        float tabY = win.y + 44;
        float tabW = (win.width - 32 - 18) / ContextOrder.Length;
        for (int i = 0; i < ContextOrder.Length; i++)
        {
            var ctx = ContextOrder[i];
            bool active = ctx == activeContext;
            FlatButton(new Rect(win.x + 16 + i * (tabW + 6), tabY, tabW, 28), ContextLabels[i], mousePos, () =>
            {
                activeContext = ctx;
                dragFromSlice = -1;
                dragging = false;
            }, active: active);
        }

        // Left side: live interactive 8-slice wheel
        float leftW = Math.Min(410f, win.width * 0.52f);
        var wheelArea = new Rect(win.x + 16, win.y + 82, leftW, win.height - 134);
        var wheelCenter = new Vector2(wheelArea.center.x, wheelArea.center.y - 10f);
        float wheelOuterR = Math.Min(wheelArea.width, wheelArea.height) * 0.44f;
        float wheelInnerR = wheelOuterR * 0.33f;

        lastWheelCenter = wheelCenter;
        lastWheelInnerR = wheelInnerR;
        lastWheelOuterR = wheelOuterR;
        hasWheelGeometry = true;

        Vector2 rel = mousePos - wheelCenter;
        float dist = rel.magnitude;
        int hoveredSlice = (dist >= wheelInnerR && dist <= wheelOuterR * 1.12f)
            ? RadialWheelMath.AngleToSlice(rel.x, rel.y)
            : -1;

        // Draw the 8-slice wheel with GL
        float step = MathF.Tau / RadialWheelMath.SliceCount;
        float gap = 0.025f;
        if (RadialWheelMenu.EnsureMaterial())
        {
            bool pushed = false;
            try
            {
                GL.PushMatrix(); pushed = true;
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (RadialWheelMenu.BeginGlPass())
                {
                    for (int i = 0; i < RadialWheelMath.SliceCount; i++)
                    {
                        float mid = RadialWheelMath.SliceCenterAngle(i);
                        float a0 = mid - step * 0.5f + gap;
                        float a1 = mid + step * 0.5f - gap;
                        bool isSel = i == selectedSlice;
                        bool isHov = i == hoveredSlice;
                        bool isDrop = dragging && isHov && i != dragFromSlice;
                        string id = RadialWheelMenu.Layout.GetSlice(activeContext, i);

                        Color fill = isDrop
                            ? ColDropTarget
                            : isSel
                                ? ColAccentSoft
                                : isHov
                                    ? ColHover
                                    : string.IsNullOrEmpty(id)
                                        ? ColCardEmpty
                                        : ColCard;
                        Color border = (isSel || isDrop) ? ColAccentBorder : ColBorder;

                        RadialWheelMenu.DrawAnnulusWedge(wheelCenter.x, wheelCenter.y, wheelInnerR, wheelOuterR, a0, a1, fill);
                        RadialWheelMenu.DrawAnnulusOutline(wheelCenter.x, wheelCenter.y, wheelInnerR, wheelOuterR, a0, a1, border);
                    }
                    RadialWheelMenu.DrawDisc(wheelCenter.x, wheelCenter.y, wheelInnerR - 3f, ColPanel);
                    RadialWheelMenu.DrawCircleOutline(wheelCenter.x, wheelCenter.y, wheelInnerR - 3f, ColBorder);
                }
            }
            finally { if (pushed) GL.PopMatrix(); }
        }

        // Wheel slice labels
        float midR = (wheelInnerR + wheelOuterR) * 0.5f;
        for (int i = 0; i < RadialWheelMath.SliceCount; i++)
        {
            string id = RadialWheelMenu.Layout.GetSlice(activeContext, i);
            var def = RadialWheelMenu.ResolveAction(id);
            string label = def == null ? "(Empty)" : def.IsGroup ? def.Label + " ▸" : def.Label;
            float mid = RadialWheelMath.SliceCenterAngle(i);
            float lx = wheelCenter.x + MathF.Cos(mid) * midR;
            float ly = wheelCenter.y + MathF.Sin(mid) * midR;
            GUI.Label(new Rect(lx - 44, ly - 20, 88, 40), label, sliceStyle);
        }

        // Center hub info
        GUI.Label(new Rect(wheelCenter.x - wheelInnerR, wheelCenter.y - 18, wheelInnerR * 2f, 36),
            dragging ? "Drop to\nSwap" : $"Slice #{selectedSlice + 1}", smallStyle);

        // Selected slice hint / outer sub-ring preview at bottom of left panel
        string selId = RadialWheelMenu.Layout.GetSlice(activeContext, selectedSlice);
        var selDef = RadialWheelMenu.ResolveAction(selId);
        string hint = selDef?.SubActions != null
            ? "Sub-ring: " + string.Join(" · ", selDef.SubActions().Select(s => s.Label))
            : "Click a slice to select · Drag slice onto another to swap";
        GUI.Label(new Rect(wheelArea.x, wheelArea.yMax - 30, wheelArea.width, 32), hint, smallStyle);

        // Right side: custom GL search box (zero GUI.TextField) + manual-scroll catalog (zero GUI.BeginScrollView)
        float rightX = wheelArea.xMax + 14;
        float rightW = win.xMax - 16 - rightX;
        float rightY = win.y + 82;

        var searchRect = new Rect(rightX, rightY, rightW - (search.Length > 0 ? 30f : 0f), 26f);
        if (RadialWheelMenu.EnsureMaterial())
        {
            bool pushed = false;
            try
            {
                GL.PushMatrix(); pushed = true;
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (RadialWheelMenu.BeginGlPass())
                {
                    RadialWheelMenu.DrawQuad(searchRect, ColField);
                    RadialWheelMenu.DrawRectOutline(searchRect, search.Length > 0 ? ColAccentBorder : ColBorder);
                }
            }
            finally { if (pushed) GL.PopMatrix(); }
        }
        bool caretOn = ((int)(Time.unscaledTime * 2f) & 1) == 0;
        string searchDisplay = search.Length > 0
            ? $"Search: {search}{(caretOn ? "|" : "")}"
            : $"Type to filter actions...{(caretOn ? "|" : "")}";
        smallLeftStyle!.normal.textColor = search.Length > 0 ? ColText : ColMuted;
        GUI.Label(new Rect(searchRect.x + 8, searchRect.y, searchRect.width - 12, searchRect.height), searchDisplay, smallLeftStyle);
        if (search.Length > 0)
        {
            FlatButton(new Rect(searchRect.xMax + 4, rightY, 26, 26), "×", mousePos, () =>
            {
                search = "";
                scrollOffset = 0;
            });
        }

        string q = search.Trim();
        var filtered = RadialWheelMenu.Catalog
            .Where(a => q.Length == 0
                || a.Label.Contains(q, StringComparison.OrdinalIgnoreCase)
                || a.Category.Contains(q, StringComparison.OrdinalIgnoreCase)
                || a.Id.Contains(q, StringComparison.OrdinalIgnoreCase))
            .ToList();

        float listTop = rightY + 34f;
        float listH = win.height - 172f;
        float rowH = 26f;
        float rowStep = rowH + 3f;
        int visibleRows = Math.Max(1, (int)(listH / rowStep));
        int maxScroll = Math.Max(0, filtered.Count - visibleRows);
        lastMaxScroll = maxScroll;
        int startIdx = Math.Clamp(scrollOffset, 0, maxScroll);

        float itemW = maxScroll > 0 ? rightW - 10f : rightW;
        int endIdx = Math.Min(filtered.Count, startIdx + visibleRows);

        // Draw catalog rows with GL + GUI.Label
        if (RadialWheelMenu.EnsureMaterial())
        {
            bool pushed = false;
            try
            {
                GL.PushMatrix(); pushed = true;
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (RadialWheelMenu.BeginGlPass())
                {
                    for (int i = startIdx; i < endIdx; i++)
                    {
                        var act = filtered[i];
                        var rowRect = new Rect(rightX, listTop + (i - startIdx) * rowStep, itemW, rowH);
                        bool bound = string.Equals(act.Id, selId, StringComparison.OrdinalIgnoreCase);
                        bool hov = rowRect.Contains(mousePos);
                        Color fill = bound ? new Color(1f, 1f, 1f, 0.08f) : hov ? new Color(1f, 1f, 1f, 0.04f) : ColCard;
                        RadialWheelMenu.DrawQuad(rowRect, fill);
                        if (bound) RadialWheelMenu.DrawQuad(new Rect(rowRect.x, rowRect.y + 4f, 2f, rowRect.height - 8f), ColAccent);
                        else RadialWheelMenu.DrawRectOutline(rowRect, ColBorder);
                    }
                    // Slim scrollbar indicator
                    if (maxScroll > 0)
                    {
                        var track = new Rect(rightX + itemW + 4f, listTop, 5f, listH);
                        RadialWheelMenu.DrawQuad(track, ColField);
                        float thumbH = Math.Max(22f, listH * (visibleRows / (float)filtered.Count));
                        float thumbY = listTop + (listH - thumbH) * (startIdx / (float)maxScroll);
                        RadialWheelMenu.DrawQuad(new Rect(track.x, thumbY, track.width, thumbH), ColFaint);
                    }
                }
            }
            finally { if (pushed) GL.PopMatrix(); }
        }

        for (int i = startIdx; i < endIdx; i++)
        {
            var act = filtered[i];
            var rowRect = new Rect(rightX, listTop + (i - startIdx) * rowStep, itemW, rowH);
            bool bound = string.Equals(act.Id, selId, StringComparison.OrdinalIgnoreCase);
            string labelText = act.IsGroup ? act.Label + " ▸" : act.Label;
            GUI.Label(new Rect(rowRect.x + 10, rowRect.y, rowRect.width - 78, rowRect.height), labelText, bound ? itemActiveLabelStyle : itemLabelStyle);
            GUI.Label(new Rect(rowRect.xMax - 72, rowRect.y, 64, rowRect.height), act.Category, itemNoteStyle);
            string actId = act.Id;
            hitRects.Add((rowRect, () =>
            {
                RadialWheelMenu.Layout.SetSlice(activeContext, selectedSlice, actId);
                RadialWheelMenu.SaveLayout();
            }));
        }

        if (filtered.Count == 0)
            GUI.Label(new Rect(rightX, listTop + 12, rightW, 30), "No matching actions.", smallStyle);

        // Bottom controls
        float botY = win.yMax - 40;
        FlatButton(new Rect(win.x + 16, botY, 120, 28), "Clear Slice", mousePos, () =>
        {
            RadialWheelMenu.Layout.SetSlice(activeContext, selectedSlice, "");
            RadialWheelMenu.SaveLayout();
        });
        FlatButton(new Rect(win.x + 144, botY, 130, 28), "Reset Ring", mousePos, () =>
        {
            RadialWheelMenu.Layout.Reset(activeContext);
            RadialWheelMenu.SaveLayout();
        });
        FlatButton(new Rect(win.xMax - 116, botY, 100, 28), "Done", mousePos, () =>
        {
            RadialWheelMenu.SaveLayout();
            Close();
        }, primary: true);

        // Floating label while dragging a slice
        if (dragging && dragFromSlice >= 0)
        {
            var dragDef = RadialWheelMenu.ResolveAction(RadialWheelMenu.Layout.GetSlice(activeContext, dragFromSlice));
            var dragRect = new Rect(mousePos.x + 12, mousePos.y - 12, 128, 24);
            if (RadialWheelMenu.EnsureMaterial())
            {
                bool pushed = false;
                try
                {
                    GL.PushMatrix(); pushed = true;
                    GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                    if (RadialWheelMenu.BeginGlPass())
                    {
                        RadialWheelMenu.DrawQuad(dragRect, ColAccentSoft);
                        RadialWheelMenu.DrawRectOutline(dragRect, ColAccentBorder);
                    }
                }
                finally { if (pushed) GL.PopMatrix(); }
            }
            GUI.Label(dragRect, dragDef?.Label ?? "(Empty)", btnLabelStyle);
        }
    }
}
