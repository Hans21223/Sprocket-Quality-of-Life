using System.Globalization;
using Sprocket.MeshEditing;
using Sprocket.PlateMesh;
using Sprocket.Vehicles.PlateStructures.Design;
using UnityEngine;
using UnityEngine.InputSystem;

namespace SprocketQoL;

internal enum ToolId
{
    Bevel,
    SmoothEdge,
    Fillet,
    Inset,
    Extrude,
    LoopCut,
    SplitFace,
    Bridge,
}

/// Interactive mouse-drag editing (live non-mutating wireframe preview + scroll + direct number typing)
/// and Blender-style floating bottom-left adjust popups for QoL mesh tools.
internal static class ToolDragAssist
{
    sealed class DragSession
    {
        public PlateStructureEditor Editor = null!;
        public IntPtr MeshPtr;
        public ToolId Tool;
        public int StartFrame;
        public float StartMouseX;
        public float StartPrimary;
        public float OrigPrimary;
        public int OrigSecondary;
        public float NextPreviewAt;
        public string LastPreviewKey = "";
        public Vector3[] WirePoints = Array.Empty<Vector3>();
        public int[][] WireFaces = Array.Empty<int[]>();
        public bool WireGone;
        public readonly ToolPopupMath.DragState State = new();
    }

    sealed class PopupSession
    {
        public ToolId Tool;
        public IntPtr Editor;
        public IntPtr MeshPtr;
        public int Vertices;
        public int Faces;
    }

    sealed record PopupRow(string Label, bool IsToggle, Func<string> Format, Func<bool> GetBool, Action<int, bool> Step, Action Toggle);

    static DragSession? drag;
    static PopupSession? popup;

    internal static bool Active => drag != null;
    internal static bool IsCommitting { get; private set; }
    internal static bool IsAdjusting { get; private set; }

    internal static bool WantDrag =>
        ToolPopupMath.UseInteractiveDrag(Plugin.LegacyToolMode?.Value == true, Plugin.InteractiveToolDrag?.Value != false);

    internal static bool WantPopup =>
        ToolPopupMath.UseAdjustPopup(Plugin.LegacyToolMode?.Value == true, Plugin.ToolAdjustPopups?.Value != false);

    internal static void DismissPopup() => popup = null;

    internal static void CancelAll()
    {
        CancelDrag();
        popup = null;
        InputShield.Release();
    }

    internal static void LeftEditor() => CancelAll();

    /// Starts live mouse-drag editing for one of the 6 drag-enabled tools.
    internal static void StartDrag(PlateStructureEditor e, ToolId tool)
    {
        if (e == null || e.meshEditor?.Mesh?.EditMesh is not { } mesh) return;
        CancelDrag();
        popup = null;
        SlideAssist.DismissPopup();

        float startPrimary = ReadPrimary(tool);
        int startSecondary = ReadSecondary(tool);
        float mouseX = Mouse.current?.position.ReadValue().x ?? (Screen.width * 0.5f);

        drag = new DragSession
        {
            Editor = e,
            MeshPtr = mesh.Pointer,
            Tool = tool,
            StartFrame = Time.frameCount,
            StartMouseX = mouseX,
            StartPrimary = startPrimary,
            OrigPrimary = startPrimary,
            OrigSecondary = startSecondary,
        };
        drag.State.Start(startPrimary, startSecondary);
        RebuildPreview(drag, force: true);
    }

    /// Opens the floating bottom-left adjust popup right after a supported tool commits.
    internal static void OpenPopup(PlateStructureEditor e, ToolId tool)
    {
        if (!WantPopup || e == null || e.meshEditor?.Mesh?.EditMesh is not { } mesh) return;
        SlideAssist.DismissPopup();
        popup = new PopupSession
        {
            Tool = tool,
            Editor = e.Pointer,
            MeshPtr = mesh.Pointer,
            Vertices = mesh.vertices.Count,
            Faces = mesh.faces.Count,
        };
    }

    static void CancelDrag()
    {
        if (drag == null) return;
        WriteParams(drag.Tool, drag.OrigPrimary, drag.OrigSecondary);
        drag.State.Cancel();
        drag = null;
    }

    static readonly Key[] digits = { Key.Digit0, Key.Digit1, Key.Digit2, Key.Digit3, Key.Digit4, Key.Digit5, Key.Digit6, Key.Digit7, Key.Digit8, Key.Digit9 };
    static readonly Key[] numpad = { Key.Numpad0, Key.Numpad1, Key.Numpad2, Key.Numpad3, Key.Numpad4, Key.Numpad5, Key.Numpad6, Key.Numpad7, Key.Numpad8, Key.Numpad9 };

    static void HandleTyping(DragSession d, Keyboard keys)
    {
        string t = d.State.Typed;
        for (int i = 0; i < 10; i++)
            if (keys[digits[i]].wasPressedThisFrame || keys[numpad[i]].wasPressedThisFrame) t += (char)('0' + i);
        if ((keys[Key.Period].wasPressedThisFrame || keys[Key.NumpadPeriod].wasPressedThisFrame || keys[Key.Comma].wasPressedThisFrame) && !t.Contains('.'))
            t += t.TrimStart('-').Length == 0 ? "0." : ".";
        if (keys[Key.Minus].wasPressedThisFrame || keys[Key.NumpadMinus].wasPressedThisFrame)
            t = t.StartsWith('-') ? t[1..] : "-" + t;
        if (keys[Key.Backspace].wasPressedThisFrame && t.Length > 0)
            t = t[..^1];
        d.State.Typed = t;
    }

    internal static void Tick()
    {
        if (Plugin.LegacyToolMode?.Value == true)
        {
            if (drag != null || popup != null) CancelAll();
            return;
        }

        if (DrawingSheet.Capturing || PhotoShot.Capturing || EditorModal.BlocksInput)
        {
            if (drag != null) CancelDrag();
            return;
        }

        // --- 1. Active Drag Session ---
        if (drag is { } d)
        {
            var e = Hotkeys.Current;
            var mesh = e?.meshEditor?.Mesh?.EditMesh;
            if (e == null || e.Pointer != d.Editor.Pointer || mesh == null || mesh.Pointer != d.MeshPtr)
            {
                CancelDrag();
                return;
            }

            InputShield.Claim(); // blocks clicks, orbit drags, AND scroll-wheel camera zoom
            var kb = Keyboard.current;
            var mouse = Mouse.current;

            if (kb?.escapeKey.wasPressedThisFrame == true || mouse?.rightButton.wasPressedThisFrame == true)
            {
                CancelDrag();
                e.RequestRedraw();
                return;
            }

            if (kb != null) HandleTyping(d, kb);
            bool shift = kb?.shiftKey.isPressed == true;

            var (minP, maxP, sens, roundStep) = PrimarySpec(d.Tool);
            if (d.State.Typed.Length > 0)
            {
                if (ToolPopupMath.ParseTyped(d.State.Typed, minP, maxP, out float typedVal))
                    d.State.Primary = typedVal;
            }
            else if (mouse != null)
            {
                float dx = mouse.position.ReadValue().x - d.StartMouseX;
                d.State.Primary = ToolPopupMath.DragDelta(d.StartPrimary, dx, sens, shift, minP, maxP, roundStep);
            }

            // Scroll wheel: segments/cuts for multi-segment tools, or coarse/fine step for single-value tools.
            if (mouse != null)
            {
                float scrollY = mouse.scroll.ReadValue().y;
                if (MathF.Abs(scrollY) > 0.01f)
                {
                    int dir = scrollY > 0 ? 1 : -1;
                    switch (d.Tool)
                    {
                        case ToolId.SmoothEdge:
                        case ToolId.Fillet:
                            d.State.Secondary = ToolPopupMath.StepInt(d.State.Secondary, dir, 2, 16);
                            break;
                        case ToolId.LoopCut:
                            d.State.Secondary = ToolPopupMath.StepInt(d.State.Secondary, dir, 1, 16);
                            break;
                        default:
                            float step = d.Tool == ToolId.Extrude ? 10f : 5f;
                            float fine = 1f;
                            d.State.Primary = ToolPopupMath.StepFloat(d.State.Primary, step, fine, shift, dir, minP, maxP);
                            d.StartPrimary = d.State.Primary;
                            d.StartMouseX = mouse.position.ReadValue().x;
                            d.State.Typed = "";
                            break;
                    }
                }
            }

            RebuildPreview(d, force: false);

            bool confirmClick = mouse != null && mouse.leftButton.wasPressedThisFrame && Time.frameCount > d.StartFrame && !Ui.PointerOverGameUi();
            bool confirmKey = kb != null && (kb[Key.Enter].wasPressedThisFrame || kb[Key.NumpadEnter].wasPressedThisFrame);
            if (confirmClick || confirmKey)
            {
                RebuildPreview(d, force: true);
                if (!d.State.TryConfirm())
                {
                    DesignEditor.Instance?.Say($"{ToolTitle(d.Tool)}: {(d.State.Error.Length > 0 ? d.State.Error : "size doesn't fit here")}.", 3);
                    return;
                }
                var tool = d.Tool;
                float finalP = d.State.Primary;
                int finalS = d.State.Secondary;
                drag = null;
                WriteParams(tool, finalP, finalS);
                IsCommitting = true;
                try
                {
                    bool ok = MeshTools.ExecuteToolNow(e, tool);
                    if (ok && WantPopup) OpenPopup(e, tool);
                    e.RequestRedraw();
                }
                finally { IsCommitting = false; }
            }
            return;
        }

        // --- 2. Floating Adjust Popup ---
        if (popup is not { } p) return;
        var curE = Hotkeys.Current;
        var curMesh = curE?.meshEditor?.Mesh?.EditMesh;
        if (curE == null || curE.Pointer != p.Editor || curMesh == null || curMesh.Pointer != p.MeshPtr
            || curMesh.vertices.Count != p.Vertices || curMesh.faces.Count != p.Faces
            || SlideAssist.Sliding || Keyboard.current?.escapeKey.wasPressedThisFrame == true)
        {
            popup = null;
            return;
        }

        if (Mouse.current is not { } m) return;
        var mp = m.position.ReadValue();
        var gui = new Vector2(mp.x, Screen.height - mp.y);
        var rows = BuildPopupRows(p.Tool);
        var box = PopupBox(rows.Count);
        if (!box.Contains(gui)) return;

        InputShield.Claim();
        if (!m.leftButton.wasPressedThisFrame) return;

        if (gui.y < box.y + Head)
        {
            if (gui.x > box.xMax - 22) popup = null;
            return;
        }

        bool isShift = Keyboard.current?.shiftKey.isPressed == true;
        for (int i = 0; i < rows.Count; i++)
        {
            var rowRect = RowRect(box, i);
            if (!rowRect.Contains(gui)) continue;
            var row = rows[i];
            if (row.IsToggle)
            {
                ApplyPopupChange(curE, p, () => row.Toggle());
                return;
            }
            var field = FieldRect(rowRect);
            int dir = gui.x < field.x + 18 ? -1 : gui.x > field.xMax - 18 ? 1 : 0;
            if (dir != 0) ApplyPopupChange(curE, p, () => row.Step(dir, isShift));
            return;
        }
    }

    static void RebuildPreview(DragSession d, bool force)
    {
        string key = $"{d.State.Primary:0.##}|{d.State.Secondary}";
        if (!force && (key == d.LastPreviewKey || Time.unscaledTime < d.NextPreviewAt)) return;
        d.LastPreviewKey = key;
        d.NextPreviewAt = Time.unscaledTime + 0.03f;

        var live = d.Editor.meshEditor?.Mesh?.EditMesh;
        if (live == null) { d.State.UpdatePreview(false, "no mesh"); return; }

        WriteParams(d.Tool, d.State.Primary, d.State.Secondary);
        bool mirror = d.Editor.meshEditor!.Symmetry;
        var preview = MeshTools.BuildPreviewWire(live, copy => MeshTools.ApplyToolToMesh(d.Tool, copy, mirror));
        d.WirePoints = preview.Points;
        d.WireFaces = preview.Faces;
        d.WireGone = preview.Gone;
        d.State.UpdatePreview(preview.Valid, preview.Message);
    }

    static void ApplyPopupChange(PlateStructureEditor e, PopupSession p, Action mutateParam)
    {
        if (DesignEditor.Instance?.IsBusy == true || e.opControl == null) return;
        var saved = CaptureAllParams();
        mutateParam();

        IsAdjusting = true;
        try
        {
            if (!e.opControl.Undo())
            {
                RestoreAllParams(saved);
                popup = null;
                return;
            }
            bool ok = MeshTools.ExecuteToolNow(e, p.Tool);
            if (!ok)
            {
                e.opControl.Redo();
                RestoreAllParams(saved);
                e.RequestRedraw();
                return;
            }
            if (e.meshEditor?.Mesh?.EditMesh is { } now)
            {
                p.MeshPtr = now.Pointer;
                p.Vertices = now.vertices.Count;
                p.Faces = now.faces.Count;
            }
            e.RequestRedraw();
        }
        finally { IsAdjusting = false; }
    }

    // ---------- Rendering (OnGUI) ----------

    const float BoxWidth = 260, Row = 24, Head = 24, Pad = 6;
    static GUIStyle? hudStyle, labelStyle, valueStyle, titleStyle;

    static Rect PopupBox(int rowCount)
    {
        float height = Head + rowCount * Row + Pad * 2;
        return new Rect(12, Math.Max(0, Screen.height - height - 120), BoxWidth, height);
    }

    static Rect RowRect(Rect box, int i) => new(box.x + Pad, box.y + Head + Pad + i * Row, box.width - Pad * 2, Row);
    static Rect FieldRect(Rect row) => new(row.x + row.width * 0.48f, row.y + 2, row.width * 0.52f, row.height - 4);

    internal static void Draw()
    {
        if (Event.current?.type != EventType.Repaint || DrawingSheet.Capturing || PhotoShot.Capturing) return;

        // 1. Live Drag Wireframe + Cursor HUD
        if (drag is { } d)
        {
            if (d.WirePoints.Length > 0 && Camera.main is { } cam && MeshSelection.TryMeshFrame(d.Editor, out var frame))
            {
                var tint = d.State.PreviewValid
                    ? (d.WireGone ? new Color(1f, 0.35f, 0.25f, 0.9f) : new Color(0.25f, 0.95f, 1f, 0.95f))
                    : new Color(1f, 0.3f, 0.25f, 0.9f);
                GeometryPreview.DrawWire(cam, d.WirePoints, d.WireFaces, frame, tint);
            }

            if (Mouse.current is { } mouse)
            {
                hudStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 13, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
                string line1 = FormatDragHud(d);
                string line2 = !d.State.PreviewValid
                    ? (d.State.Error.Length > 0 ? $"Invalid: {d.State.Error}" : "Cannot fit at this size")
                    : (d.State.Typed.Length > 0 ? $"Typed: {d.State.Typed}  (Enter/LMB: apply)" : "LMB/Enter: apply · RMB/Esc: cancel · Scroll: step");
                string text = line1 + "\n" + line2;
                float w = Math.Clamp(Math.Max(line1.Length, line2.Length) * 7.2f + 24f, 220f, 380f);
                var mp = mouse.position.ReadValue();
                float x = Math.Clamp(mp.x + 18f, 6f, Math.Max(6f, Screen.width - w - 6f));
                float y = Math.Clamp(Screen.height - mp.y + 14f, 6f, Math.Max(6f, Screen.height - 52f));
                var rect = new Rect(x, y, w, 44f);
                GUI.Box(rect, ""); GUI.Box(rect, "");
                GUI.Label(rect, text, hudStyle);
            }
            return;
        }

        // 2. Floating Bottom-Left Adjust Popup
        if (popup is not { } p) return;
        labelStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 13, alignment = TextAnchor.MiddleLeft };
        valueStyle ??= new GUIStyle(labelStyle) { alignment = TextAnchor.MiddleCenter };
        titleStyle ??= new GUIStyle(labelStyle) { fontStyle = FontStyle.Bold };

        var rows = BuildPopupRows(p.Tool);
        var box = PopupBox(rows.Count);
        GUI.Box(box, ""); GUI.Box(box, "");
        GUI.Label(new Rect(box.x + 8, box.y, box.width - 32, Head), ToolTitle(p.Tool) + (DesignEditor.Instance?.IsBusy == true ? "  ..." : ""), titleStyle);
        GUI.Label(new Rect(box.xMax - 20, box.y, 16, Head), "x", titleStyle);

        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            var rowRect = RowRect(box, i);
            if (r.IsToggle)
            {
                GUI.Box(new Rect(rowRect.x, rowRect.y + 4, 16, 16), r.GetBool() ? "x" : "");
                GUI.Label(new Rect(rowRect.x + 24, rowRect.y, rowRect.width - 24, rowRect.height), r.Label, labelStyle);
            }
            else
            {
                var field = FieldRect(rowRect);
                GUI.Label(rowRect, r.Label, labelStyle);
                GUI.Box(field, "");
                GUI.Label(new Rect(field.x + 4, field.y, 14, field.height), "-", valueStyle);
                GUI.Label(field, r.Format(), valueStyle);
                GUI.Label(new Rect(field.xMax - 18, field.y, 14, field.height), "+", valueStyle);
            }
        }
    }

    // ---------- Per-Tool Specs & Parameter Mapping ----------

    static string ToolTitle(ToolId tool) => tool switch
    {
        ToolId.Bevel => "Bevel",
        ToolId.SmoothEdge => "Smooth Edge",
        ToolId.Fillet => "Fillet",
        ToolId.Inset => "Inset",
        ToolId.Extrude => "Extrude",
        ToolId.LoopCut => "Loop Cut",
        ToolId.SplitFace => "Split Face",
        ToolId.Bridge => "Bridge",
        _ => "Tool",
    };

    static (float Min, float Max, float Sens, float RoundStep) PrimarySpec(ToolId tool) => tool switch
    {
        ToolId.Bevel => (1f, 500f, 0.5f, 1f),
        ToolId.SmoothEdge => (1f, 500f, 0.5f, 1f),
        ToolId.Fillet => (1f, 500f, 0.5f, 1f),
        ToolId.Inset => (1f, 500f, 0.5f, 1f),
        ToolId.Extrude => (-500f, 500f, 0.8f, 1f),
        ToolId.LoopCut => (1f, 99f, 0.25f, 1f),
        _ => (1f, 500f, 0.5f, 1f),
    };

    static string FormatDragHud(DragSession d) => d.Tool switch
    {
        ToolId.Bevel => $"Bevel · {d.State.Primary:0.#} mm",
        ToolId.SmoothEdge => $"Smooth Edge · {d.State.Primary:0.#} mm · {d.State.Secondary} segs",
        ToolId.Fillet => $"Fillet · R {d.State.Primary:0.#} mm · {d.State.Secondary} segs",
        ToolId.Inset => $"Inset · {d.State.Primary:0.#} mm",
        ToolId.Extrude => $"Extrude · {d.State.Primary:0.#} mm",
        ToolId.LoopCut => $"Loop Cut · {d.State.Secondary} cut{(d.State.Secondary == 1 ? "" : "s")} · {d.State.Primary:0.#}%",
        _ => ToolTitle(d.Tool),
    };

    static float ReadPrimary(ToolId tool) => tool switch
    {
        ToolId.Bevel => MeshTools.bevelMm,
        ToolId.SmoothEdge => MeshTools.smoothMm,
        ToolId.Fillet => MeshTools.filletRadiusMm,
        ToolId.Inset => MeshTools.insetMm,
        ToolId.Extrude => MeshTools.extrudeMm,
        ToolId.LoopCut => MeshTools.loopOffset,
        _ => 0f,
    };

    static int ReadSecondary(ToolId tool) => tool switch
    {
        ToolId.SmoothEdge => MeshTools.smoothSegments,
        ToolId.Fillet => MeshTools.filletSegments,
        ToolId.LoopCut => MeshTools.loopCuts,
        _ => 0,
    };

    static void WriteParams(ToolId tool, float primary, int secondary)
    {
        switch (tool)
        {
            case ToolId.Bevel: MeshTools.bevelMm = primary; break;
            case ToolId.SmoothEdge: MeshTools.smoothMm = primary; MeshTools.smoothSegments = secondary; break;
            case ToolId.Fillet: MeshTools.filletRadiusMm = primary; MeshTools.filletSegments = secondary; break;
            case ToolId.Inset: MeshTools.insetMm = primary; break;
            case ToolId.Extrude: MeshTools.extrudeMm = primary; break;
            case ToolId.LoopCut: MeshTools.loopOffset = primary; MeshTools.loopCuts = secondary; break;
        }
    }

    static List<PopupRow> BuildPopupRows(ToolId tool)
    {
        static PopupRow NumRow(string label, Func<float> get, Action<float> set, float step, float shiftStep, float min, float max, string fmt = "0.#") =>
            new(label, false, () => get().ToString(fmt, CultureInfo.InvariantCulture), () => false,
                (dir, shift) => set(ToolPopupMath.StepFloat(get(), step, shiftStep, shift, dir, min, max)), () => { });

        static PopupRow IntRow(string label, Func<int> get, Action<int> set, int min, int max) =>
            new(label, false, () => get().ToString(CultureInfo.InvariantCulture), () => false,
                (dir, _) => set(ToolPopupMath.StepInt(get(), dir, min, max)), () => { });

        static PopupRow ToggleRow(string label, Func<bool> get, Action<bool> set) =>
            new(label, true, () => "", get, (_, _) => { }, () => set(!get()));

        var list = new List<PopupRow>();
        switch (tool)
        {
            case ToolId.Bevel:
                list.Add(NumRow("Width (mm)", () => MeshTools.bevelMm, v => MeshTools.bevelMm = v, 1f, 10f, 1f, 500f));
                break;
            case ToolId.SmoothEdge:
                list.Add(NumRow("Width (mm)", () => MeshTools.smoothMm, v => MeshTools.smoothMm = v, 1f, 10f, 1f, 500f));
                list.Add(IntRow("Segments", () => MeshTools.smoothSegments, v => MeshTools.smoothSegments = v, 2, 16));
                break;
            case ToolId.Fillet:
                list.Add(NumRow("Radius (mm)", () => MeshTools.filletRadiusMm, v => MeshTools.filletRadiusMm = v, 1f, 10f, 1f, 500f));
                list.Add(IntRow("Segments", () => MeshTools.filletSegments, v => MeshTools.filletSegments = v, 2, 16));
                list.Add(ToggleRow("Auto controls", () => MeshTools.filletAutoControls, v => MeshTools.filletAutoControls = v));
                if (MeshTools.filletAutoControls)
                    list.Add(NumRow("Control (mm)", () => MeshTools.filletControlMm, v => MeshTools.filletControlMm = v, 0.5f, 2f, 0.1f, 20f));
                break;
            case ToolId.Inset:
                list.Add(NumRow("Inset (mm)", () => MeshTools.insetMm, v => MeshTools.insetMm = v, 1f, 10f, 1f, 500f));
                break;
            case ToolId.Extrude:
                list.Add(NumRow("Distance (mm)", () => MeshTools.extrudeMm, v => MeshTools.extrudeMm = v, 5f, 25f, -500f, 500f));
                break;
            case ToolId.LoopCut:
                list.Add(IntRow("Cuts", () => MeshTools.loopCuts, v => MeshTools.loopCuts = v, 1, 16));
                list.Add(NumRow("Offset (%)", () => MeshTools.loopOffset, v => MeshTools.loopOffset = v, 1f, 10f, 1f, 99f));
                break;
            case ToolId.SplitFace:
                list.Add(IntRow("Sections", () => MeshTools.splitSections, v => MeshTools.splitSections = v, 2, 16));
                list.Add(ToggleRow("Other direction", () => MeshTools.splitOtherDirection, v => MeshTools.splitOtherDirection = v));
                break;
            case ToolId.Bridge:
                list.Add(IntRow("Cuts", () => MeshTools.bridgeCuts, v => MeshTools.bridgeCuts = v, 0, 16));
                list.Add(NumRow("Smooth (%)", () => MeshTools.bridgeSmooth, v => MeshTools.bridgeSmooth = v, 10f, 1f, 0f, 200f));
                break;
        }
        return list;
    }

    sealed record ParamBackup(
        float BevelMm, float SmoothMm, int SmoothSegs,
        float FilletRadiusMm, int FilletSegs, bool FilletAuto, float FilletControlMm,
        float InsetMm, float ExtrudeMm, int LoopCuts, float LoopOffset,
        int SplitSections, bool SplitOther, int BridgeCuts, float BridgeSmooth);

    static ParamBackup CaptureAllParams() => new(
        MeshTools.bevelMm, MeshTools.smoothMm, MeshTools.smoothSegments,
        MeshTools.filletRadiusMm, MeshTools.filletSegments, MeshTools.filletAutoControls, MeshTools.filletControlMm,
        MeshTools.insetMm, MeshTools.extrudeMm, MeshTools.loopCuts, MeshTools.loopOffset,
        MeshTools.splitSections, MeshTools.splitOtherDirection, MeshTools.bridgeCuts, MeshTools.bridgeSmooth);

    static void RestoreAllParams(ParamBackup b)
    {
        MeshTools.bevelMm = b.BevelMm;
        MeshTools.smoothMm = b.SmoothMm;
        MeshTools.smoothSegments = b.SmoothSegs;
        MeshTools.filletRadiusMm = b.FilletRadiusMm;
        MeshTools.filletSegments = b.FilletSegs;
        MeshTools.filletAutoControls = b.FilletAuto;
        MeshTools.filletControlMm = b.FilletControlMm;
        MeshTools.insetMm = b.InsetMm;
        MeshTools.extrudeMm = b.ExtrudeMm;
        MeshTools.loopCuts = b.LoopCuts;
        MeshTools.loopOffset = b.LoopOffset;
        MeshTools.splitSections = b.SplitSections;
        MeshTools.splitOtherDirection = b.SplitOther;
        MeshTools.bridgeCuts = b.BridgeCuts;
        MeshTools.bridgeSmooth = b.BridgeSmooth;
    }
}
