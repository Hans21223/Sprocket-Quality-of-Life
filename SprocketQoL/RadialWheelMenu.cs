using System.Reflection;
using BepInEx;
using Sprocket.MeshEditing;
using Sprocket.Vehicles.PlateStructures.Design;
using UnityEngine;
using UnityEngine.InputSystem;

namespace SprocketQoL;

/// Procedural GL-rendered Radial Wheel Menu (default Ctrl + Left-Click quick menu in QoL 2.0).
/// Supports Tap-to-stay-open and Hold-and-Flick execution, context-aware 8-slice inner rings,
/// blossoming outer sub-rings on hover, and Shift/Normal/Ctrl scroll-to-adjust on parametric slices.
internal static class RadialWheelMenu
{
    internal sealed record SubAction(string Label, Action Run, bool KeepOpen = false, Func<string>? DynamicLabel = null);

    internal sealed record WheelActionDef(
        string Id,
        string Label,
        string Category,
        bool IsGroup,
        Action? PrimaryRun = null,
        Func<IReadOnlyList<SubAction>>? SubActions = null,
        Func<string?>? ParamReadout = null,
        Action<int, bool, bool>? OnScroll = null,
        Action<PlateStructureEditor>? PreviewAction = null);

    static Material? glMaterial;
    static RadialWheelMath.WheelLayout? layout;
    static bool open;
    static bool holdMode;
    static bool scrolledOnWheel;
    static WheelContext activeContext;
    static Vector2 center;
    static Vector2 openedAtMouse;
    static float openedTime;
    static int expandedParent = -1;
    static IReadOnlyList<SubAction> expandedSubs = Array.Empty<SubAction>();
    static WheelHit lastHit = new(WheelZone.Deadzone, -1, -1);
    static GUIStyle? sliceStyle, subStyle, hubStyle, smallStyle, pillStyle;

    internal static bool Open => open;
    internal static string LayoutPath => Path.Combine(Paths.BepInExRootPath, "SprocketQoL", "WheelLayout.json");

    internal static RadialWheelMath.WheelLayout Layout
    {
        get
        {
            if (layout == null) ReloadLayout();
            return layout!;
        }
    }

    internal static void ReloadLayout()
    {
        try
        {
            if (File.Exists(LayoutPath))
                layout = RadialWheelMath.WheelLayout.FromJson(File.ReadAllText(LayoutPath));
            else
                layout = new RadialWheelMath.WheelLayout();
        }
        catch (Exception ex)
        {
            Plugin.ModLog.LogWarning($"RadialWheelMenu: couldn't read {LayoutPath}: {ex.Message}");
            layout = new RadialWheelMath.WheelLayout();
        }
    }

    internal static void SaveLayout()
    {
        try
        {
            string? dir = Path.GetDirectoryName(LayoutPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(LayoutPath, Layout.ToJson());
        }
        catch (Exception ex)
        {
            Plugin.ModLog.LogWarning($"RadialWheelMenu: couldn't save {LayoutPath}: {ex.Message}");
        }
    }

    internal static void Close()
    {
        open = false;
        holdMode = false;
        scrolledOnWheel = false;
        expandedParent = -1;
        expandedSubs = Array.Empty<SubAction>();
        lastHit = new(WheelZone.Deadzone, -1, -1);
    }

    static float UiScale => Math.Clamp((Plugin.UiScalePercent?.Value ?? 100f) / 100f, 0.7f, 1.8f);

    static WheelContext DetectContext()
    {
        if (Hotkeys.Current is { } e && e.TryCast<FreeformPlateStructureEditor>() != null && e.meshEditor != null)
        {
            return e.meshEditor.SelectType switch
            {
                MeshEditType.Vertex => WheelContext.Points,
                MeshEditType.Edge => WheelContext.Edges,
                MeshEditType.Face => WheelContext.Faces,
                _ => WheelContext.Object,
            };
        }
        return WheelContext.Object;
    }

    static Rect EditWheelPillRect(float scale)
    {
        float w = 84f * scale, h = 22f * scale;
        return new Rect(center.x - w * 0.5f, center.y + RadialWheelMath.BaseInnerRadius * scale - h * 0.35f, w, h);
    }

    internal static void Update()
    {
        if (Mouse.current is not { } mouse) return;
        var p = mouse.position.ReadValue();
        var at = new Vector2(p.x, Screen.height - p.y);
        var trigger = RightClickMenu.TriggerButton(mouse);
        float scale = UiScale;

        if (!open)
        {
            if (!trigger.wasPressedThisFrame || !RightClickMenu.Held()) return;
            if (Time.frameCount - Hotkeys.TransformFrame <= 2 || MeshTools.Typing()
                || PipeGizmoSession.PointerOver || PipeGizmoSession.ConsumesViewportClick
                || RivetStudioSession.PointerOver || RivetStudioSession.ConsumesViewportClick
                || UnityEngine.EventSystems.EventSystem.current?.IsPointerOverGameObject() == true) return;

            activeContext = DetectContext();
            var clamped = RadialWheelMath.ClampCenter(at.x, at.y, RadialWheelMath.BaseSubOuterRadius * scale, Screen.width, Screen.height);
            center = new Vector2(clamped.X, clamped.Y);
            openedAtMouse = at;
            openedTime = Time.unscaledTime;
            open = true;
            holdMode = true;
            scrolledOnWheel = false;
            expandedParent = -1;
            expandedSubs = Array.Empty<SubAction>();
            lastHit = new(WheelZone.Deadzone, -1, -1);
            return;
        }

        InputShield.Claim();

        var keys = Keyboard.current;
        if (keys?.escapeKey.wasPressedThisFrame == true) { Close(); return; }
        if ((Plugin.MenuButton?.Value ?? "Left") != "Right" && mouse.rightButton.wasPressedThisFrame) { Close(); return; }

        Vector2 delta = at - center;
        var hit = RadialWheelMath.HitTest(delta.x, delta.y, expandedParent, expandedSubs.Count, scale);

        // Expand outer sub-ring when hovering an inner group slice
        if (hit.Zone == WheelZone.Inner && hit.InnerIndex >= 0)
        {
            if (hit.InnerIndex != expandedParent)
            {
                var def = ResolveAction(Layout.GetSlice(activeContext, hit.InnerIndex));
                if (def?.SubActions != null)
                {
                    expandedParent = hit.InnerIndex;
                    expandedSubs = def.SubActions();
                }
                else
                {
                    expandedParent = -1;
                    expandedSubs = Array.Empty<SubAction>();
                }
                hit = RadialWheelMath.HitTest(delta.x, delta.y, expandedParent, expandedSubs.Count, scale);
            }
        }
        else if (hit.Zone == WheelZone.Deadzone)
        {
            // Keep expanded sub-ring closed when returning to center deadzone
            expandedParent = -1;
            expandedSubs = Array.Empty<SubAction>();
        }
        lastHit = hit;

        // Scroll-to-adjust on parametric slices
        float scrollY = mouse.scroll.ReadValue().y;
        if (MathF.Abs(scrollY) > 0.01f && (hit.Zone == WheelZone.Inner || hit.Zone == WheelZone.Outer))
        {
            int sliceIdx = hit.InnerIndex;
            var def = ResolveAction(Layout.GetSlice(activeContext, sliceIdx));
            if (def?.OnScroll != null)
            {
                int ticks = scrollY > 0 ? 1 : -1;
                bool shift = keys?.shiftKey.isPressed == true;
                bool ctrl = keys?.ctrlKey.isPressed == true;
                def.OnScroll(ticks, shift, ctrl);
                scrolledOnWheel = true;
                Hotkeys.Current?.RequestRedraw();
            }
        }

        // Hold & Flick release
        if (holdMode)
        {
            if (trigger.wasReleasedThisFrame)
            {
                float heldSec = Time.unscaledTime - openedTime;
                float movedPx = (at - openedAtMouse).magnitude;
                if (RadialWheelMath.IsTap(heldSec, movedPx))
                {
                    holdMode = false; // Stay open in Tap mode
                }
                else
                {
                    ExecuteHit(hit, closeOnGroupContainer: true);
                    Close();
                }
            }
            return;
        }

        // Tap mode click
        if (mouse.leftButton.wasPressedThisFrame)
        {
            if (EditWheelPillRect(scale).Contains(at))
            {
                Close();
                RadialWheelCustomizer.OpenWindow(activeContext);
                return;
            }
            if (hit.Zone == WheelZone.Deadzone)
            {
                Close();
                RightClickMenu.RepeatLast();
                return;
            }
            if (hit.Zone == WheelZone.Outside)
            {
                Close();
                return;
            }
            bool keepOpen = ExecuteHit(hit, closeOnGroupContainer: false);
            if (!keepOpen) Close();
        }
    }

    /// Returns true if the wheel should stay open (e.g., clicked a tweak sub-option or a container group in tap mode).
    static bool ExecuteHit(WheelHit hit, bool closeOnGroupContainer)
    {
        if (hit.Zone == WheelZone.Outer && hit.OuterIndex >= 0 && hit.OuterIndex < expandedSubs.Count)
        {
            var sub = expandedSubs[hit.OuterIndex];
            string label = sub.DynamicLabel?.Invoke() ?? sub.Label;
            if (!sub.KeepOpen) RightClickMenu.RecordLast(label, sub.Run);
            Ui.Guard("Radial wheel action", sub.Run);
            if (sub.KeepOpen && expandedParent >= 0)
            {
                var def = ResolveAction(Layout.GetSlice(activeContext, expandedParent));
                if (def?.SubActions != null) expandedSubs = def.SubActions();
            }
            return sub.KeepOpen && !closeOnGroupContainer;
        }
        if (hit.Zone == WheelZone.Inner && hit.InnerIndex >= 0)
        {
            var def = ResolveAction(Layout.GetSlice(activeContext, hit.InnerIndex));
            if (def == null) return false;
            if (def.PrimaryRun != null)
            {
                if (UnavailableReason(def.Id) is { } reason)
                {
                    DesignEditor.Instance?.Say(reason, 3);
                    return false;
                }
                RightClickMenu.RecordLast(def.Label, def.PrimaryRun);
                bool direct = scrolledOnWheel && def.OnScroll != null;
                if (direct) ToolDragAssist.CommitDirect = true;
                try { Ui.Guard("Radial wheel action", def.PrimaryRun); }
                finally { if (direct) ToolDragAssist.CommitDirect = false; }
                return false;
            }
            // Container group without a primary tool: keep expanded in tap mode
            return !closeOnGroupContainer;
        }
        return false;
    }

    /// Returns a 1-line requirement hint if the slice's selection precondition is not currently met, or null if ready.
    static string? UnavailableReason(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        var editor = DesignEditor.Instance;
        var e = Hotkeys.Current;
        var mesh = e?.meshEditor?.Mesh?.EditMesh;
        bool hasShape = e != null && mesh != null;

        switch (id)
        {
            case "group.boolean":
            case "group.cloth":
                return GetAddonSelection() is { } s && s.Addons.Contains(s.Active) ? null : "Select an add-on first";
            case "group.paint":
            case "obj.duplicate":
            case "obj.mirror":
            case "obj.flip":
            case "obj.delete":
                return editor?.SelectedParts().Count > 0 ? null : "Select part(s) first";
            case "obj.join_addons":
                return GetAddonSelection() is { } j && j.Addons.Count > 1 ? null : "Select 2+ add-ons first";
            case "group.fillet":
            case "group.loopcut":
            case "mesh.bevel":
            case "mesh.smooth_edge":
                if (!hasShape) return "Select an editable structure first";
                return mesh!.selectedEdgeCount > 0 ? null : "Select edges first";
            case "group.bridge":
                if (!hasShape) return "Select an editable structure first";
                return (mesh!.selectedEdgeCount > 0 || mesh.selectedFaceCount > 0) ? null : "Select edges or faces first";
            case "group.extrude":
            case "group.hole":
            case "mesh.inset":
            case "mesh.merge_faces":
            case "mesh.select_flat":
            case "mesh.separate":
            case "mesh.flip":
                if (!hasShape) return "Select an editable structure first";
                return mesh!.selectedFaceCount > 0 ? null : "Select faces first";
            case "mesh.flatten":
            case "mesh.circle":
            case "mesh.merge":
                if (!hasShape) return "Select an editable structure first";
                return (mesh!.selectedVertexCount > 0 || mesh.selectedFaceCount > 0) ? null : "Select points first";
            case "mesh.dissolve":
            case "mesh.fill":
            case "mesh.select_linked":
                if (!hasShape) return "Select an editable structure first";
                return (mesh!.selectedVertexCount > 0 || mesh.selectedEdgeCount > 0 || mesh.selectedFaceCount > 0) ? null : "Select mesh elements first";
            case "mesh.fix_mirror":
            case "mesh.proportional":
                return hasShape ? null : "Select an editable structure first";
            default:
                return null;
        }
    }

    // ---------- Procedural GL.TRIANGLES + GL.LINES Renderer ----------

    internal static bool BeginGlPass() => EnsureMaterial() && glMaterial!.SetPass(0);

    internal static bool EnsureMaterial()
    {
        if (glMaterial != null) return true;
        var shader = Shader.Find("Hidden/Internal-Colored") ?? Shader.Find("Sprites/Default") ?? Shader.Find("UI/Default");
        if (shader == null) return false;
        glMaterial = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
        glMaterial.mainTexture = Texture2D.whiteTexture;
        glMaterial.SetInt("_SrcBlend", 5); // SrcAlpha
        glMaterial.SetInt("_DstBlend", 10); // OneMinusSrcAlpha
        glMaterial.SetInt("_Cull", 0);
        glMaterial.SetInt("_ZWrite", 0);
        glMaterial.SetInt("_ZTest", 8);
        return true;
    }

    internal static void DrawAnnulusWedge(float cx, float cy, float rIn, float rOut, float a0, float a1, Color color, int segs = 14)
    {
        segs = Math.Max(2, segs);
        GL.Begin(GL.TRIANGLES);
        GL.Color(color);
        for (int i = 0; i < segs; i++)
        {
            float t0 = a0 + (a1 - a0) * (i / (float)segs);
            float t1 = a0 + (a1 - a0) * ((i + 1) / (float)segs);
            float c0 = MathF.Cos(t0), s0 = MathF.Sin(t0);
            float c1 = MathF.Cos(t1), s1 = MathF.Sin(t1);
            float ix0 = cx + c0 * rIn, iy0 = cy + s0 * rIn;
            float ox0 = cx + c0 * rOut, oy0 = cy + s0 * rOut;
            float ix1 = cx + c1 * rIn, iy1 = cy + s1 * rIn;
            float ox1 = cx + c1 * rOut, oy1 = cy + s1 * rOut;

            GL.Vertex3(ix0, iy0, 0); GL.Vertex3(ox0, oy0, 0); GL.Vertex3(ox1, oy1, 0);
            GL.Vertex3(ix0, iy0, 0); GL.Vertex3(ox1, oy1, 0); GL.Vertex3(ix1, iy1, 0);
        }
        GL.End();
    }

    internal static void DrawAnnulusOutline(float cx, float cy, float rIn, float rOut, float a0, float a1, Color color, int segs = 14)
    {
        segs = Math.Max(2, segs);
        GL.Begin(GL.LINES);
        GL.Color(color);
        for (int i = 0; i < segs; i++)
        {
            float t0 = a0 + (a1 - a0) * (i / (float)segs);
            float t1 = a0 + (a1 - a0) * ((i + 1) / (float)segs);
            float c0 = MathF.Cos(t0), s0 = MathF.Sin(t0);
            float c1 = MathF.Cos(t1), s1 = MathF.Sin(t1);
            GL.Vertex3(cx + c0 * rIn, cy + s0 * rIn, 0); GL.Vertex3(cx + c1 * rIn, cy + s1 * rIn, 0);
            GL.Vertex3(cx + c0 * rOut, cy + s0 * rOut, 0); GL.Vertex3(cx + c1 * rOut, cy + s1 * rOut, 0);
        }
        GL.Vertex3(cx + MathF.Cos(a0) * rIn, cy + MathF.Sin(a0) * rIn, 0);
        GL.Vertex3(cx + MathF.Cos(a0) * rOut, cy + MathF.Sin(a0) * rOut, 0);
        GL.Vertex3(cx + MathF.Cos(a1) * rIn, cy + MathF.Sin(a1) * rIn, 0);
        GL.Vertex3(cx + MathF.Cos(a1) * rOut, cy + MathF.Sin(a1) * rOut, 0);
        GL.End();
    }

    internal static void DrawDisc(float cx, float cy, float r, Color color, int segs = 28)
    {
        GL.Begin(GL.TRIANGLES);
        GL.Color(color);
        for (int i = 0; i < segs; i++)
        {
            float t0 = MathF.Tau * (i / (float)segs);
            float t1 = MathF.Tau * ((i + 1) / (float)segs);
            GL.Vertex3(cx, cy, 0);
            GL.Vertex3(cx + MathF.Cos(t0) * r, cy + MathF.Sin(t0) * r, 0);
            GL.Vertex3(cx + MathF.Cos(t1) * r, cy + MathF.Sin(t1) * r, 0);
        }
        GL.End();
    }

    internal static void DrawCircleOutline(float cx, float cy, float r, Color color, int segs = 28)
    {
        GL.Begin(GL.LINES);
        GL.Color(color);
        for (int i = 0; i < segs; i++)
        {
            float t0 = MathF.Tau * (i / (float)segs);
            float t1 = MathF.Tau * ((i + 1) / (float)segs);
            GL.Vertex3(cx + MathF.Cos(t0) * r, cy + MathF.Sin(t0) * r, 0);
            GL.Vertex3(cx + MathF.Cos(t1) * r, cy + MathF.Sin(t1) * r, 0);
        }
        GL.End();
    }

    internal static void DrawQuad(Rect r, Color color)
    {
        GL.Begin(GL.TRIANGLES);
        GL.Color(color);
        GL.Vertex3(r.xMin, r.yMin, 0); GL.Vertex3(r.xMax, r.yMin, 0); GL.Vertex3(r.xMax, r.yMax, 0);
        GL.Vertex3(r.xMin, r.yMin, 0); GL.Vertex3(r.xMax, r.yMax, 0); GL.Vertex3(r.xMin, r.yMax, 0);
        GL.End();
    }

    internal static void DrawRectOutline(Rect r, Color color)
    {
        GL.Begin(GL.LINES);
        GL.Color(color);
        GL.Vertex3(r.xMin, r.yMin, 0); GL.Vertex3(r.xMax, r.yMin, 0);
        GL.Vertex3(r.xMax, r.yMin, 0); GL.Vertex3(r.xMax, r.yMax, 0);
        GL.Vertex3(r.xMax, r.yMax, 0); GL.Vertex3(r.xMin, r.yMax, 0);
        GL.Vertex3(r.xMin, r.yMax, 0); GL.Vertex3(r.xMin, r.yMin, 0);
        GL.End();
    }

    static void EnsureStyles(float scale)
    {
        int mainSize = Math.Clamp((int)MathF.Round(12 * scale), 10, 20);
        int subSize = Math.Clamp((int)MathF.Round(11 * scale), 9, 18);
        int smallSize = Math.Clamp((int)MathF.Round(10 * scale), 9, 16);

        sliceStyle ??= new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, wordWrap = true, fontStyle = FontStyle.Bold };
        sliceStyle.fontSize = mainSize;
        sliceStyle.normal.textColor = new Color(0.95f, 0.95f, 0.93f); // Battle Editor Ink

        subStyle ??= new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, wordWrap = true };
        subStyle.fontSize = subSize;
        subStyle.normal.textColor = new Color(0.95f, 0.95f, 0.93f); // Ink

        hubStyle ??= new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, wordWrap = true, fontStyle = FontStyle.Bold };
        hubStyle.fontSize = subSize;
        hubStyle.normal.textColor = new Color(0.93f, 0.62f, 0.30f); // Battle Editor Amber

        smallStyle ??= new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, wordWrap = true };
        smallStyle.fontSize = smallSize;
        smallStyle.normal.textColor = new Color(0.62f, 0.62f, 0.60f); // Battle Editor Dim

        pillStyle ??= new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold };
        pillStyle.fontSize = smallSize;
        pillStyle.normal.textColor = new Color(0.95f, 0.95f, 0.93f); // Ink
    }

    internal static void Draw()
    {
        if (!open) return;
        float scale = UiScale;
        EnsureStyles(scale);

        float innerR = RadialWheelMath.BaseInnerRadius * scale;
        float outerR = RadialWheelMath.BaseOuterRadius * scale;
        float subInnerR = RadialWheelMath.BaseSubInnerRadius * scale;
        float subOuterR = RadialWheelMath.BaseSubOuterRadius * scale;
        float step = MathF.Tau / RadialWheelMath.SliceCount;
        float gap = 0.025f;

        var m = Mouse.current?.position.ReadValue() ?? Vector2.zero;
        var mouseGui = new Vector2(m.x, Screen.height - m.y);
        var pillRect = EditWheelPillRect(scale);
        bool pillHover = !holdMode && pillRect.Contains(mouseGui);

        if (Event.current?.type == EventType.Repaint && EnsureMaterial())
        {
            bool pushed = false;
            try
            {
                GL.PushMatrix(); pushed = true;
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (glMaterial!.SetPass(0))
                {
                    // Inner 8 slices
                    for (int i = 0; i < RadialWheelMath.SliceCount; i++)
                    {
                        float mid = RadialWheelMath.SliceCenterAngle(i);
                        float a0 = mid - step * 0.5f + gap;
                        float a1 = mid + step * 0.5f - gap;
                        bool hovered = lastHit.Zone == WheelZone.Inner && lastHit.InnerIndex == i;
                        bool expanded = expandedParent == i && expandedSubs.Count > 0;
                        string id = Layout.GetSlice(activeContext, i);
                        bool empty = string.IsNullOrEmpty(id);
                        bool unavailable = !empty && UnavailableReason(id) != null;

                        Color fill = hovered
                            ? new Color(0.26f, 0.22f, 0.17f, unavailable ? 0.55f : 0.96f) // Raised + subtle Amber tint
                            : expanded
                                ? new Color(0.20f, 0.202f, 0.198f, 0.96f) // Battle Editor Hover
                                : empty
                                    ? new Color(0.02f, 0.022f, 0.021f, 0.65f) // Back (empty)
                                    : new Color(0.08f, 0.084f, 0.082f, unavailable ? 0.55f : 0.92f); // Near-black olive panel
                        Color border = hovered || expanded
                            ? new Color(0.93f, 0.62f, 0.30f, unavailable ? 0.45f : 0.95f) // Battle Editor Amber
                            : new Color(1f, 1f, 1f, unavailable ? 0.07f : 0.12f); // Battle Editor Edge

                        DrawAnnulusWedge(center.x, center.y, innerR, outerR, a0, a1, fill);
                        DrawAnnulusOutline(center.x, center.y, innerR, outerR, a0, a1, border);
                    }

                    // Outer sub-ring wedges
                    if (expandedParent >= 0 && expandedSubs.Count > 0)
                    {
                        for (int s = 0; s < expandedSubs.Count; s++)
                        {
                            var (a0, a1) = RadialWheelMath.OuterWedgeAngles(expandedParent, s, expandedSubs.Count);
                            a0 += gap * 0.6f; a1 -= gap * 0.6f;
                            bool hovered = lastHit.Zone == WheelZone.Outer && lastHit.OuterIndex == s;
                            Color fill = hovered
                                ? new Color(0.26f, 0.22f, 0.17f, 0.96f) // Raised + Amber tint
                                : new Color(0.12f, 0.122f, 0.12f, 0.95f); // Battle Editor Raised
                            Color border = hovered
                                ? new Color(0.93f, 0.62f, 0.30f, 0.95f) // Amber
                                : new Color(1f, 1f, 1f, 0.12f); // Edge
                            DrawAnnulusWedge(center.x, center.y, subInnerR, subOuterR, a0, a1, fill, 10);
                            DrawAnnulusOutline(center.x, center.y, subInnerR, subOuterR, a0, a1, border, 10);
                        }
                    }

                    // Center hub disc
                    bool hubHover = lastHit.Zone == WheelZone.Deadzone && !pillHover;
                    DrawDisc(center.x, center.y, innerR - 3f * scale,
                        hubHover ? new Color(0.14f, 0.142f, 0.14f, 0.95f) : new Color(0.02f, 0.022f, 0.021f, 0.92f));
                    DrawCircleOutline(center.x, center.y, innerR - 3f * scale,
                        hubHover ? new Color(0.93f, 0.62f, 0.30f, 0.95f) : new Color(1f, 1f, 1f, 0.14f));

                    // "Edit Wheel" pill in Tap mode
                    if (!holdMode)
                    {
                        DrawQuad(pillRect, pillHover ? new Color(0.20f, 0.202f, 0.198f, 0.98f) : new Color(0.12f, 0.122f, 0.12f, 0.96f));
                        DrawRectOutline(pillRect, pillHover ? new Color(0.93f, 0.62f, 0.30f, 0.95f) : new Color(1f, 1f, 1f, 0.14f));
                    }
                }
            }
            finally { if (pushed) GL.PopMatrix(); }
        }

        // Labels (IMGUI text only — zero GUI.DrawTexture calls)
        var prevColor = GUI.color;
        var prevContent = GUI.contentColor;
        try
        {
            GUI.color = Color.white;
            GUI.contentColor = Color.white;

            float midR = (innerR + outerR) * 0.5f;
            float labelW = 86f * scale, labelH = 44f * scale;
            for (int i = 0; i < RadialWheelMath.SliceCount; i++)
            {
                string id = Layout.GetSlice(activeContext, i);
                var def = ResolveAction(id);
                if (def == null) continue;
                float mid = RadialWheelMath.SliceCenterAngle(i);
                float lx = center.x + MathF.Cos(mid) * midR;
                float ly = center.y + MathF.Sin(mid) * midR;
                string text = def.IsGroup ? def.Label + " ▸" : def.Label;
                if (def.ParamReadout?.Invoke() is { Length: > 0 } readout)
                    text += "\n" + readout;
                bool unavailable = UnavailableReason(id) != null;
                GUI.color = unavailable ? new Color(1f, 1f, 1f, 0.45f) : Color.white;
                GUI.Label(new Rect(lx - labelW * 0.5f, ly - labelH * 0.5f, labelW, labelH), text, sliceStyle);
            }
            GUI.color = Color.white;

            if (expandedParent >= 0 && expandedSubs.Count > 0)
            {
                float subMidR = (subInnerR + subOuterR) * 0.5f;
                float sw = 92f * scale, sh = 34f * scale;
                for (int s = 0; s < expandedSubs.Count; s++)
                {
                    var (a0, a1) = RadialWheelMath.OuterWedgeAngles(expandedParent, s, expandedSubs.Count);
                    float mid = (a0 + a1) * 0.5f;
                    float lx = center.x + MathF.Cos(mid) * subMidR;
                    float ly = center.y + MathF.Sin(mid) * subMidR;
                    string label = expandedSubs[s].DynamicLabel?.Invoke() ?? expandedSubs[s].Label;
                    GUI.Label(new Rect(lx - sw * 0.5f, ly - sh * 0.5f, sw, sh), label, subStyle);
                }
            }

            // Center hub text: Context + Repeat Last Action
            string ctxName = activeContext switch
            {
                WheelContext.Points => "POINTS",
                WheelContext.Edges => "EDGES",
                WheelContext.Faces => "FACES",
                _ => "OBJECT",
            };
            float hubR = innerR * 0.85f;
            GUI.Label(new Rect(center.x - hubR, center.y - 24f * scale, hubR * 2f, 18f * scale), ctxName, smallStyle);
            string repeatText = string.IsNullOrEmpty(RightClickMenu.LastActionLabel)
                ? (holdMode ? "Cancel" : "Repeat")
                : $"Repeat:\n{Truncate(RightClickMenu.LastActionLabel, 14)}";
            GUI.Label(new Rect(center.x - hubR, center.y - 8f * scale, hubR * 2f, 34f * scale), repeatText, hubStyle);

            if (!holdMode)
                GUI.Label(pillRect, "Edit Wheel", pillStyle);

            // Scroll hint, readiness hint & live 3D wireframe preview when hovering a slice
            if ((lastHit.Zone == WheelZone.Inner || lastHit.Zone == WheelZone.Outer) && lastHit.InnerIndex >= 0)
            {
                string hoveredId = Layout.GetSlice(activeContext, lastHit.InnerIndex);
                if (hoveredId == "group.boolean") BooleanSession.RequestPreviewThisFrame();
                string? missingReason = UnavailableReason(hoveredId);
                var def = ResolveAction(hoveredId);
                if (missingReason != null)
                {
                    GUI.Label(new Rect(center.x - 150f * scale, center.y + outerR + 6f * scale, 300f * scale, 22f * scale),
                        missingReason, hubStyle);
                }
                else
                {
                    if (def?.PreviewAction != null && Hotkeys.Current is { } editor && Event.current?.type == EventType.Repaint)
                        MeshTools.PreviewTool(editor, def.PreviewAction);
                    if (def?.OnScroll != null)
                    {
                        GUI.Label(new Rect(center.x - 150f * scale, center.y + subOuterR + 4f * scale, 300f * scale, 22f * scale),
                            "Scroll: adjust  ·  Shift: fine  ·  Ctrl: coarse", smallStyle);
                    }
                }
            }
        }
        finally
        {
            GUI.color = prevColor;
            GUI.contentColor = prevContent;
        }
    }

    static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    // ---------- Reflection helpers for MeshTools / HoleQuality / ShapeTools / PartPaint ----------

    static readonly BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    static float GetFloat(Type t, string field, float fallback)
    {
        try
        {
            if (t.GetProperty(field, AnyStatic) is { } prop && prop.GetValue(null) is float pf) return pf;
            if (t.GetField(field, AnyStatic) is { } fld && fld.GetValue(null) is float ff) return ff;
        }
        catch { }
        return fallback;
    }

    static void SetFloat(Type t, string field, float value)
    {
        try
        {
            if (t.GetProperty(field, AnyStatic) is { CanWrite: true } prop) { prop.SetValue(null, value); return; }
            if (t.GetField(field, AnyStatic) is { } fld) fld.SetValue(null, value);
        }
        catch { }
    }

    static int GetInt(Type t, string field, int fallback)
    {
        try
        {
            if (t.GetProperty(field, AnyStatic) is { } prop && prop.GetValue(null) is int pi) return pi;
            if (t.GetField(field, AnyStatic) is { } fld && fld.GetValue(null) is int fi) return fi;
        }
        catch { }
        return fallback;
    }

    static void SetInt(Type t, string field, int value)
    {
        try
        {
            if (t.GetProperty(field, AnyStatic) is { CanWrite: true } prop) { prop.SetValue(null, value); return; }
            if (t.GetField(field, AnyStatic) is { } fld) fld.SetValue(null, value);
        }
        catch { }
    }

    static bool GetBool(Type t, string field, bool fallback)
    {
        try
        {
            if (t.GetProperty(field, AnyStatic) is { } prop && prop.GetValue(null) is bool pb) return pb;
            if (t.GetField(field, AnyStatic) is { } fld && fld.GetValue(null) is bool fb) return fb;
        }
        catch { }
        return fallback;
    }

    static void SetBool(Type t, string field, bool value)
    {
        try
        {
            if (t.GetProperty(field, AnyStatic) is { CanWrite: true } prop) { prop.SetValue(null, value); return; }
            if (t.GetField(field, AnyStatic) is { } fld) fld.SetValue(null, value);
        }
        catch { }
    }

    static void InvokeStatic(Type t, string method, params object?[] args)
    {
        try
        {
            var m = t.GetMethod(method, AnyStatic);
            m?.Invoke(null, args);
        }
        catch (Exception ex) { Plugin.ModLog.LogWarning($"RadialWheelMenu.{method}: {ex.Message}"); }
    }

    // Bridge 2.0 helpers wired directly to MeshTools
    static int BridgeCuts
    {
        get => MeshTools.BridgeCuts;
        set => MeshTools.BridgeCuts = Math.Clamp(value, 0, 32);
    }

    static float BridgeBulge
    {
        get => MeshTools.BridgeBulge;
        set => MeshTools.BridgeBulge = Math.Clamp(value, -100f, 100f);
    }

    static int BridgeTwist
    {
        get => MeshTools.BridgeTwist;
        set => MeshTools.BridgeTwist = Math.Clamp(value, -16, 16);
    }

    static string BridgeModeLabel() => "Mode: " + MeshTools.BridgeModeValue;

    static void CycleBridgeMode() => MeshTools.CycleBridgeMode();

    static void RunGridFill()
    {
        if (Hotkeys.Current is not { } e) { DesignEditor.Instance?.Say("Select an editable structure first.", 3); return; }
        MeshTools.GridFill(e);
    }

    static (int Active, List<int> Others, List<int> Addons)? GetAddonSelection()
    {
        if (DesignEditor.Instance is not { IsReady: true } editor) return null;
        var picked = editor.SelectedParts();
        if (picked.Count == 0) return null;
        int active = picked[^1];
        var addons = editor.SelectedParts(Conversion.AddonGuid);
        var others = picked.Where(v => v != active).ToList();
        return (active, others, addons);
    }

    static void RunBoolean(Action<int, List<int>> op)
    {
        if (GetAddonSelection() is not { } s || !s.Addons.Contains(s.Active))
        { DesignEditor.Instance?.Say("Select an add-on first.", 3); return; }
        op(s.Active, s.Others);
    }

    static void AssignPaintSlot(int slot)
    {
        if (DesignEditor.Instance is not { IsReady: true } editor) return;
        var parts = editor.SelectedParts();
        if (parts.Count == 0) { editor.Say("Select part(s) first.", 3); return; }
        PartPaint.Put(parts.ToDictionary(v => v, _ => slot), parts);
        editor.Say(slot == 0 ? "Assigned Vehicle Paint." : $"Assigned Own Paint Preset {slot - PartPaint.First + 1}.", 3);
    }

    // ---------- Shared Action & Group Catalog ----------

    static Dictionary<string, WheelActionDef>? catalogMap;
    static List<WheelActionDef>? catalogList;

    internal static IReadOnlyList<WheelActionDef> Catalog
    {
        get
        {
            if (catalogList == null) BuildCatalog();
            return catalogList!;
        }
    }

    internal static WheelActionDef? ResolveAction(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (catalogMap == null) BuildCatalog();
        return catalogMap!.TryGetValue(id, out var def) ? def : null;
    }

    static void BuildCatalog()
    {
        var list = new List<WheelActionDef>
        {
            // ---- Outer Sub-Ring Groups ----
            new("group.bridge", "Bridge / Loft", "Groups", true,
                PrimaryRun: () => { if (Hotkeys.Current is { } e) MeshTools.Bridge(e); },
                SubActions: () => new SubAction[]
                {
                    new("Mode", CycleBridgeMode, KeepOpen: true, DynamicLabel: BridgeModeLabel),
                    new("Twist -", () => BridgeTwist -= 1, KeepOpen: true, DynamicLabel: () => $"Twist - ({BridgeTwist})"),
                    new("Twist +", () => BridgeTwist += 1, KeepOpen: true, DynamicLabel: () => $"Twist + ({BridgeTwist})"),
                    new("Bulge -", () => BridgeBulge -= 10f, KeepOpen: true, DynamicLabel: () => $"Bulge {BridgeBulge:+0;-0;0}% -"),
                    new("Bulge +", () => BridgeBulge += 10f, KeepOpen: true, DynamicLabel: () => $"Bulge {BridgeBulge:+0;-0;0}% +"),
                    new("Grid Fill", RunGridFill),
                },
                ParamReadout: () => $"{BridgeCuts} cuts",
                OnScroll: (ticks, shift, ctrl) =>
                {
                    float d = RadialWheelMath.ScrollDelta(1f, ticks, shift, ctrl);
                    int step = d > 0 ? Math.Max(1, (int)MathF.Round(d)) : Math.Min(-1, (int)MathF.Round(d));
                    BridgeCuts = Math.Clamp(BridgeCuts + step, 0, 32);
                },
                PreviewAction: MeshTools.Bridge),

            new("group.boolean", "Boolean", "Groups", true,
                PrimaryRun: null,
                SubActions: () => new SubAction[]
                {
                    new("Through-Hole", () => RunBoolean((a, o) => ShapeTools.Cut(a, o, pocket: false))),
                    new("Recess", () => RunBoolean((a, o) => ShapeTools.Cut(a, o, pocket: true))),
                    new("Overlap", () => RunBoolean((a, o) => ShapeTools.Cut(a, o, pocket: false, keepInside: true))),
                    new("Union", () => RunBoolean(ShapeTools.Union)),
                    new("Cast Weld", () => RunBoolean(ShapeTools.CastBlendUnion)),
                    new("Slice", () => RunBoolean(ShapeTools.Slice)),
                }),

            new("group.fillet", "Edge Rounding", "Groups", true,
                PrimaryRun: () => { if (Hotkeys.Current is { } e) MeshTools.Fillet(e); },
                SubActions: () => new SubAction[]
                {
                    new("Run Fillet", () => { if (Hotkeys.Current is { } e) MeshTools.Fillet(e); }),
                    new("Bevel (V)", () => { if (Hotkeys.Current is { } e) MeshTools.Bevel(e); }),
                    new("Smooth Edge", () => { if (Hotkeys.Current is { } e) MeshTools.SmoothEdge(e); }),
                    new("Select Sharp (30°)", () => { if (Hotkeys.Current is { } e) MeshTools.SelectSharpCreases(e, MeshTools.sharpCreaseDeg); },
                        DynamicLabel: () => $"Select Sharp ({MeshTools.sharpCreaseDeg:0}°)"),
                    new("Clamp Overlap", () => MeshTools.edgeClampOverlap = !MeshTools.edgeClampOverlap,
                        KeepOpen: true, DynamicLabel: () => MeshTools.edgeClampOverlap ? "Clamp: ON" : "Clamp: OFF"),
                    new("Segs -", () => SetInt(typeof(MeshTools), "filletSegments", Math.Clamp(GetInt(typeof(MeshTools), "filletSegments", 4) - 1, 2, 16)),
                        KeepOpen: true, DynamicLabel: () => $"Segs - ({GetInt(typeof(MeshTools), "filletSegments", 4)})"),
                    new("Segs +", () => SetInt(typeof(MeshTools), "filletSegments", Math.Clamp(GetInt(typeof(MeshTools), "filletSegments", 4) + 1, 2, 16)),
                        KeepOpen: true, DynamicLabel: () => $"Segs + ({GetInt(typeof(MeshTools), "filletSegments", 4)})"),
                    new("Auto Controls", () => SetBool(typeof(MeshTools), "filletAutoControls", !GetBool(typeof(MeshTools), "filletAutoControls", true)),
                        KeepOpen: true, DynamicLabel: () => GetBool(typeof(MeshTools), "filletAutoControls", true) ? "Controls: ON" : "Controls: OFF"),
                    new("Thicken Edge", () => Keybinds.Press("nextThickenEdge")),
                },
                ParamReadout: () => $"{GetFloat(typeof(MeshTools), "filletRadiusMm", 30f):0.#} mm",
                OnScroll: (ticks, shift, ctrl) =>
                {
                    float cur = GetFloat(typeof(MeshTools), "filletRadiusMm", 30f);
                    float next = Math.Clamp(MathF.Round(cur + RadialWheelMath.ScrollDelta(5f, ticks, shift, ctrl)), 1f, 2000f);
                    SetFloat(typeof(MeshTools), "filletRadiusMm", next);
                },
                PreviewAction: MeshTools.Fillet),

            new("group.loopcut", "Loop Cut", "Groups", true,
                PrimaryRun: () => Keybinds.Press("loopCut"),
                SubActions: () => new SubAction[]
                {
                    new("Run Loop Cut", () => Keybinds.Press("loopCut")),
                    new("Slide Toggle", () => { if (Plugin.SlideAfterCut != null) Plugin.SlideAfterCut.Value = !Plugin.SlideAfterCut.Value; },
                        KeepOpen: true, DynamicLabel: () => (Plugin.SlideAfterCut?.Value ?? true) ? "Slide: ON" : "Slide: OFF"),
                    new("50% Center", () => SetFloat(typeof(MeshTools), "loopOffset", 50f), KeepOpen: true),
                    new("Split Faces", () => { if (Hotkeys.Current is { } e) MeshTools.SplitEdges(e); }),
                },
                ParamReadout: () => $"{GetInt(typeof(MeshTools), "loopCuts", 1)} cut(s)",
                OnScroll: (ticks, shift, ctrl) =>
                {
                    int cur = GetInt(typeof(MeshTools), "loopCuts", 1);
                    float d = RadialWheelMath.ScrollDelta(1f, ticks, shift, ctrl);
                    int step = d > 0 ? Math.Max(1, (int)MathF.Round(d)) : Math.Min(-1, (int)MathF.Round(d));
                    SetInt(typeof(MeshTools), "loopCuts", Math.Clamp(cur + step, 1, 16));
                }),

            new("group.extrude", "Extrude", "Groups", true,
                PrimaryRun: () => { if (Hotkeys.Current is { } e) MeshTools.Extrude(e); },
                SubActions: () => new SubAction[]
                {
                    new("Extrude Normal", () => { if (Hotkeys.Current is { } e) MeshTools.Extrude(e); }),
                    new("Native Extrude", () => RightClickMenu.Tap("Extrude")),
                    new("Inset", () => Keybinds.Press("inset")),
                    new("Separate", () => { if (Hotkeys.Current is { } e) InvokeStatic(typeof(MergeFaces), "Separate", e, false); }),
                    new("Merge Faces", () =>
                    {
                        if (Hotkeys.Current is { } e)
                        {
                            SetBool(typeof(MergeFaces), "mirror", e.meshEditor.Symmetry);
                            MeshTools.Run(e, "Merge faces", mesh =>
                            {
                                var res = typeof(MergeFaces).GetMethod("Apply", AnyStatic)?.Invoke(null, new object[] { mesh }) as string ?? "";
                                return (res.StartsWith("merged"), res);
                            });
                        }
                    }),
                },
                ParamReadout: () => $"{GetFloat(typeof(MeshTools), "extrudeMm", 100f):0} mm",
                OnScroll: (ticks, shift, ctrl) =>
                {
                    float cur = GetFloat(typeof(MeshTools), "extrudeMm", 100f);
                    float next = Math.Clamp(MathF.Round(cur + RadialWheelMath.ScrollDelta(10f, ticks, shift, ctrl)), -1000f, 1000f);
                    SetFloat(typeof(MeshTools), "extrudeMm", next);
                }),

            new("group.hole", "Hole", "Groups", true,
                PrimaryRun: null,
                SubActions: () => new SubAction[]
                {
                    new("Per-Face", () => SetBool(typeof(HoleQuality), "holePerFace", !GetBool(typeof(HoleQuality), "holePerFace", false)),
                        KeepOpen: true, DynamicLabel: () => GetBool(typeof(HoleQuality), "holePerFace", false) ? "Per-Face: ON" : "Per-Face: OFF"),
                    new("Ring Align", () => SetBool(typeof(HoleQuality), "cardinalPoints", !GetBool(typeof(HoleQuality), "cardinalPoints", true)),
                        KeepOpen: true, DynamicLabel: () => GetBool(typeof(HoleQuality), "cardinalPoints", true) ? "Ring: Cardinal" : "Ring: Flat"),
                    new("Size -10%", () => SetInt(typeof(HoleQuality), "sizePercent", Math.Clamp(GetInt(typeof(HoleQuality), "sizePercent", 100) - 10, 10, 100)),
                        KeepOpen: true, DynamicLabel: () => $"Size - ({GetInt(typeof(HoleQuality), "sizePercent", 100)}%)"),
                    new("Size +10%", () => SetInt(typeof(HoleQuality), "sizePercent", Math.Clamp(GetInt(typeof(HoleQuality), "sizePercent", 100) + 10, 10, 100)),
                        KeepOpen: true, DynamicLabel: () => $"Size + ({GetInt(typeof(HoleQuality), "sizePercent", 100)}%)"),
                },
                ParamReadout: () => $"{GetInt(typeof(HoleQuality), "segments", 32)} sides",
                OnScroll: (ticks, shift, ctrl) =>
                {
                    int cur = GetInt(typeof(HoleQuality), "segments", 32);
                    float d = RadialWheelMath.ScrollDelta(4f, ticks, shift, ctrl);
                    int step = d > 0 ? Math.Max(1, (int)MathF.Round(d)) : Math.Min(-1, (int)MathF.Round(d));
                    SetInt(typeof(HoleQuality), "segments", Math.Clamp(cur + step, 4, 96));
                }),

            new("group.cloth", "Cloth / Scatter", "Groups", true,
                PrimaryRun: null,
                SubActions: () => new SubAction[]
                {
                    new("Drape Tarp", () =>
                    {
                        if (GetAddonSelection() is { } s && s.Addons.Contains(s.Active))
                            ShapeTools.DrapeWithStyle(s.Active, ClothNetBuilder.ClothStyle.Tarp);
                        else DesignEditor.Instance?.Say("Select an add-on first.", 3);
                    }),
                    new("Drape Camo Net", () =>
                    {
                        if (GetAddonSelection() is { } s && s.Addons.Contains(s.Active))
                            ShapeTools.DrapeWithStyle(s.Active, ClothNetBuilder.ClothStyle.CamoNet);
                        else DesignEditor.Instance?.Say("Select an add-on first.", 3);
                    }),
                    new("Canvas Gun Boot", () =>
                    {
                        if (GetAddonSelection() is { } s && s.Addons.Contains(s.Active))
                            ShapeTools.DrapeWithStyle(s.Active, ClothNetBuilder.ClothStyle.CanvasBoot);
                        else DesignEditor.Instance?.Say("Select an add-on first.", 3);
                    }),
                    new("Rolled Tarp", () =>
                    {
                        if (GetAddonSelection() is { } s && s.Addons.Contains(s.Active))
                            ShapeTools.DrapeWithStyle(s.Active, ClothNetBuilder.ClothStyle.RolledTarp);
                        else DesignEditor.Instance?.Say("Select an add-on first.", 3);
                    }),
                    new("Scatter Add-ons", () =>
                    {
                        if (GetAddonSelection() is { } s && s.Addons.Any(v => v != s.Active))
                            ShapeTools.Scatter(s.Active, s.Addons.Where(v => v != s.Active).ToList());
                        else DesignEditor.Instance?.Say("Select add-ons to scatter, then the target part last.", 3);
                    }),
                }),

            new("group.paint", "Own Paint", "Groups", true,
                PrimaryRun: PartPaintStudio.Toggle,
                SubActions: () => new SubAction[]
                {
                    new("Paint Studio", PartPaintStudio.Toggle),
                    new("Vehicle Paint", () => AssignPaintSlot(0)),
                    new("Preset 1", () => AssignPaintSlot(PartPaint.First)),
                    new("Preset 2", () => AssignPaintSlot(PartPaint.First + 1)),
                    new("Preset 3", () => AssignPaintSlot(PartPaint.First + 2)),
                    new("Preset 4", () => AssignPaintSlot(PartPaint.First + 3)),
                }),

            new("group.visibility", "Visibility", "Groups", true,
                PrimaryRun: null,
                SubActions: () => new SubAction[]
                {
                    new("Hide (F2)", IsolateView.HideSelected),
                    new("Isolate (F3)", IsolateView.Toggle),
                    new("Show All (F4)", IsolateView.ShowAllWithFeedback),
                    new("Shadows (F5)", () => Keybinds.Press("shadows")),
                    new("Flashlight (F6)", () => Keybinds.Press("flashlight")),
                    new("Fullbright (F7)", () => Keybinds.Press("fullbright")),
                }),

            new("group.view", "View & Export", "Groups", true,
                PrimaryRun: null,
                SubActions: () => new SubAction[]
                {
                    new("Ortho (Num5)", () => Keybinds.Press("ortho")),
                    new("Front", () => Keybinds.Press("front")),
                    new("Side", () => Keybinds.Press("side")),
                    new("Top", () => Keybinds.Press("top")),
                    new("Drawing Studio", DrawingStudio.Open),
                    new("OBJ Menu (F10)", () => Keybinds.Press("obj")),
                }),

            new("group.origin", "Origin & Mirror", "Groups", true,
                PrimaryRun: null,
                SubActions: () => new SubAction[]
                {
                    new("Shape Center", () => RightClickMenu.RunOriginMode(AddonEdits.OriginMode.WholeShapeBounds)),
                    new("Selected Pts", () => RightClickMenu.RunOriginMode(AddonEdits.OriginMode.SelectedPointsCenter)),
                    new("Selected Bounds", () => RightClickMenu.RunOriginMode(AddonEdits.OriginMode.SelectedPointsBounds)),
                    new("Fix Mirror", () => { if (Hotkeys.Current is { } e) MeshTools.FixMirror(e); }),
                    new("Parent to Active", () =>
                    {
                        if (GetAddonSelection() is { } s && s.Others.Count > 0)
                            DesignEditor.Instance?.ParentTo(s.Active, s.Others);
                        else DesignEditor.Instance?.Say("Select 2+ parts first.", 3);
                    }),
                }),

            // ---- Direct Single-Slice Actions ----
            new("mesh.flatten", "Flatten", "Mesh", false, () => Keybinds.Press("flatten")),
            new("mesh.circle", "Circle", "Mesh", false, () => { if (Hotkeys.Current is { } e) MeshTools.Circle(e); }),
            new("mesh.merge", "Merge Pts", "Mesh", false, () => RightClickMenu.Tap("Merge")),
            new("mesh.proportional", "Proportional", "Mesh", false, () => Keybinds.Press("proportional")),
            new("mesh.fix_mirror", "Fix Mirror", "Mesh", false, () => { if (Hotkeys.Current is { } e) MeshTools.FixMirror(e); }),
            new("mesh.bevel", "Bevel", "Mesh", false, () => Keybinds.Press("bevel"),
                ParamReadout: () => $"{GetFloat(typeof(MeshTools), "bevelMm", 30f):0.#} mm",
                OnScroll: (ticks, shift, ctrl) =>
                {
                    float cur = GetFloat(typeof(MeshTools), "bevelMm", 30f);
                    float next = Math.Clamp(MathF.Round(cur + RadialWheelMath.ScrollDelta(5f, ticks, shift, ctrl)), 1f, 2000f);
                    SetFloat(typeof(MeshTools), "bevelMm", next);
                },
                PreviewAction: MeshTools.Bevel),
            new("mesh.smooth_edge", "Smooth Edge", "Mesh", false, () => { if (Hotkeys.Current is { } e) MeshTools.SmoothEdge(e); },
                ParamReadout: () => $"{GetFloat(typeof(MeshTools), "smoothMm", 30f):0.#} mm",
                OnScroll: (ticks, shift, ctrl) =>
                {
                    float cur = GetFloat(typeof(MeshTools), "smoothMm", 30f);
                    float next = Math.Clamp(MathF.Round(cur + RadialWheelMath.ScrollDelta(5f, ticks, shift, ctrl)), 1f, 2000f);
                    SetFloat(typeof(MeshTools), "smoothMm", next);
                },
                PreviewAction: MeshTools.SmoothEdge),
            new("mesh.dissolve", "Dissolve", "Mesh", false, () => RightClickMenu.Tap("Dissolve")),
            new("mesh.inset", "Inset", "Mesh", false, () => Keybinds.Press("inset"),
                ParamReadout: () => $"{GetFloat(typeof(MeshTools), "insetMm", 50f):0.#} mm",
                OnScroll: (ticks, shift, ctrl) =>
                {
                    float cur = GetFloat(typeof(MeshTools), "insetMm", 50f);
                    float next = Math.Clamp(MathF.Round(cur + RadialWheelMath.ScrollDelta(5f, ticks, shift, ctrl)), 1f, 500f);
                    SetFloat(typeof(MeshTools), "insetMm", next);
                }),
            new("mesh.merge_faces", "Merge Faces", "Mesh", false, () =>
            {
                if (Hotkeys.Current is { } e)
                {
                    SetBool(typeof(MergeFaces), "mirror", e.meshEditor.Symmetry);
                    MeshTools.Run(e, "Merge faces", mesh =>
                    {
                        var res = typeof(MergeFaces).GetMethod("Apply", AnyStatic)?.Invoke(null, new object[] { mesh }) as string ?? "";
                        return (res.StartsWith("merged"), res);
                    });
                }
            }),
            new("mesh.select_flat", "Select Flat", "Mesh", false, () => Keybinds.Press("selectFlat")),
            new("mesh.separate", "Separate", "Mesh", false, () => { if (Hotkeys.Current is { } e) InvokeStatic(typeof(MergeFaces), "Separate", e, false); }),
            new("mesh.fill", "Fill", "Mesh", false, () => RightClickMenu.Tap("Fill")),
            new("mesh.flip", "Flip Faces", "Mesh", false, () => RightClickMenu.Tap("Flip")),
            new("mesh.select_linked", "Select Linked", "Mesh", false, () => { if (Hotkeys.Current is { } e) MeshSelection.SelectLinked(e); }),
            new("obj.duplicate", "Duplicate", "Object", false, () => RightClickMenu.Tap("Duplicate")),
            new("obj.mirror", "Mirror On/Off", "Object", false, () => RightClickMenu.Tap("Symmetry")),
            new("obj.flip", "Flip Part", "Object", false, () => RightClickMenu.Tap("TransformFlip")),
            new("obj.delete", "Delete", "Object", false, () => RightClickMenu.Tap("Delete")),
            new("obj.join_addons", "Merge Add-ons", "Object", false, () => Keybinds.Press("join")),
            new("obj.flush_mount", "Flush-Mount", "Object", false, () => { if (DesignEditor.Instance is { } ed) FlushMountSession.Start(ed); }),
            new("obj.cut_for_part", "Cut Recess for Part", "Object", false, () =>
            {
                if (GetAddonSelection() is { } s) ShapeTools.SpawnFittedCutterForPart(s.Active, launchBooleanRecess: true);
                else DesignEditor.Instance?.Say("Select a part first.", 3);
            }),
            new("obj.spawn_cutter", "Fitted Cutter Box", "Object", false, () =>
            {
                if (GetAddonSelection() is { } s) ShapeTools.SpawnFittedCutterForPart(s.Active, launchBooleanRecess: false);
                else DesignEditor.Instance?.Say("Select a part first.", 3);
            }),
            new("mesh.gizmo_space", "Gizmo Space", "Mesh", false, TransformOrientation.CycleSpace),
            new("mesh.cycle_plate", "Next Plate Angle", "Mesh", false, TransformOrientation.CyclePlateCandidate),
            new("mesh.heal_mesh", "Heal Mesh", "Mesh", false, () =>
            {
                if (Hotkeys.Current is { } e && DesignEditor.Instance is { } de && !de.HealStructureMeshInPlace(e, out _, out string? err) && !string.IsNullOrEmpty(err))
                    de.Say("Heal mesh: " + err, 5);
            }),
            new("mesh.set_angle", "Set Angle", "Mesh", false, () => { if (Hotkeys.Current is { } e) MeshTools.SetExactAngle(e); }),
            new("mesh.knife", "Knife (K)", "Mesh", false, () => { if (Hotkeys.Current is { } e) KnifeBisectSession.StartKnife(e); }),
            new("mesh.bisect", "Bisect", "Mesh", false, () => { if (Hotkeys.Current is { } e) KnifeBisectSession.StartBisect(e); }),
            new("mesh.symmetrize", "Symmetrize", "Mesh", false, () => { if (Hotkeys.Current is { } e) MeshTools.RunPopupTool(e, ToolId.Symmetrize); }),
            new("mesh.tris_to_quads", "Tris to Quads", "Mesh", false, () => { if (Hotkeys.Current is { } e) MeshTools.RunPopupTool(e, ToolId.TrisToQuads); }),
            new("mesh.poke", "Poke Face", "Mesh", false, () => { if (Hotkeys.Current is { } e) MeshTools.RunPopupTool(e, ToolId.PokeFace); }),
            new("mesh.spin_lathe", "Spin / Lathe", "Mesh", false, () => { if (Hotkeys.Current is { } e) MeshTools.RunPopupTool(e, ToolId.SpinLathe); }),
            new("mesh.tube_pipe", "Pipe / Cable", "Mesh", false, () => PipeGizmoSession.Start(Hotkeys.Current)),
            new("mesh.rivet_studio", "Rivet Studio 2.0", "Mesh", false, () => RivetStudioSession.Open(Hotkeys.Current)),
            new("mesh.shell_offset", "Shell / Plate", "Mesh", false, () => { if (Hotkeys.Current is { } e) CadGeneratorSessions.StartShell(e); }),
            new("mesh.weld_bead", "Weld Bead", "Mesh", false, () => { if (Hotkeys.Current is { } e) CadGeneratorSessions.StartWeldBead(e); }),
            new("mesh.relax", "Relax", "Mesh", false, () => { if (Hotkeys.Current is { } e) MeshTools.RunPopupTool(e, ToolId.Relax); }),
            new("mesh.space", "Space", "Mesh", false, () => { if (Hotkeys.Current is { } e) LoopAndSelectTools.RunSpace(e); }),
            new("mesh.arc_bend", "Arc Bend", "Mesh", false, () => { if (Hotkeys.Current is { } e) MeshTools.RunPopupTool(e, ToolId.ArcBend); }),
            new("mesh.shortest_path", "Shortest Path", "Mesh", false, () => { if (Hotkeys.Current is { } e) LoopAndSelectTools.RunShortestPath(e); }),
            new("mesh.edge_ring", "Edge Ring", "Mesh", false, () => { if (Hotkeys.Current is { } e) LoopAndSelectTools.RunEdgeRing(e); }),
            new("mesh.boundary_loop", "Boundary Loop", "Mesh", false, () => { if (Hotkeys.Current is { } e) LoopAndSelectTools.RunBoundaryLoop(e); }),
            new("mesh.checker_select", "Checker Select", "Mesh", false, () => { if (Hotkeys.Current is { } e) MeshTools.RunPopupTool(e, ToolId.CheckerSelect); }),
            new("mesh.shrinkwrap", "Shrinkwrap", "Mesh", false, () => { if (Hotkeys.Current is { } e) ShrinkwrapSession.Start(e); }),
            new("view.ref_blueprints", "3D Blueprints", "View", false, ReferenceBlueprints.Open),
            new("view.paint_studio", "Paint Brush & Studio", "View", false, PartPaintStudio.Toggle),
        };

        catalogList = list;
        catalogMap = list.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
    }
}
