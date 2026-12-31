using System.Diagnostics;
using System.Globalization;
using Sprocket.MeshEditing;
using Sprocket.PlateMesh;
using Sprocket.Vehicles.PlateStructures.Design;
using UnityEngine;
using UnityEngine.InputSystem;
using Num = System.Numerics.Vector3;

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
    GridFill,
    Flatten,
    SelectFlat,
    FixMirror,
    Hole,
    Circle,
    MergeFaces,
    SetLength,
    SetAngle,
    Symmetrize,
    TrisToQuads,
    PokeFace,
    SpinLathe,
    Relax,
    ArcBend,
    CheckerSelect,
}

/// Interactive mouse-drag editing 2.0 (re-anchoring DragAccumulator, camera-depth sensitivity,
/// 3D screen-projected normal drag guide, adaptive preview throttle, live SplitFace drag)
/// and Battle-Editor-styled floating adjust popups (persisted draggable header, non-mutating
/// scrub preview committing once on mouse-up, click-to-type inline numbers, checksum guard).
internal static class ToolDragAssist
{
    sealed class DragSession
    {
        public PlateStructureEditor Editor = null!;
        public IntPtr MeshPtr;
        public ToolId Tool;
        public int StartFrame;
        public int WarpUntilFrame;
        public Vector2 StartMouseGui;
        public Vector2 DragDirGui; // projected 3D normal in GUI coords (zero = horizontal)
        public bool HasScreenDir;
        public float Sensitivity;
        public float OrigPrimary;
        public int OrigSecondary;
        public bool OrigSplitOther;
        public bool ScrolledCuts;
        public float NextPreviewAt;
        public float AdaptiveDelay = 0.03f;
        public string LastPreviewKey = "";
        public Vector3[] WirePoints = Array.Empty<Vector3>();
        public int[][] WireFaces = Array.Empty<int[]>();
        public bool WireGone;
        public Num[]? OrigPos;
        public int[][]? OrigCorners;
        public (int A, int B)[]? OrigEdges;
        public bool OrigMirror;
        public bool DragClamped;
        public float DragAppliedMm;
        public readonly ToolPopupMath.DragState State = new();
        public readonly ToolPopupMath.DragAccumulator Accum = new();
    }

    sealed class PopupSession
    {
        public ToolId Tool;
        public IntPtr Editor;
        public int PartVuid;
        public IntPtr MeshPtr;
        public ulong Checksum;
        public int UndoCount;
        public int SettleUntilFrame;
        public int MissingEditorFrames;
        public int[]? HoleFaces;
        public Num[]? OrigPos;
        public int[][]? OrigCorners;
        public (int A, int B)[]? OrigEdges;
        public bool OrigMirror;
    }

    static bool IsEdgeRoundingTool(ToolId t) => t is ToolId.Bevel or ToolId.SmoothEdge or ToolId.Fillet;

    static (Num[] Pos, int[][] Corners, (int A, int B)[] Edges, bool Mirror) CapturePureEdgeSnapshot(PlateStructureEditor e, EditMesh mesh)
    {
        var v = new MeshTools.View(mesh);
        return (v.Pos.ToArray(), v.Corners.ToArray(), v.SelectedEdges.ToArray(), e.meshEditor?.Symmetry == true);
    }

    static (Vector3[] Points, int[][] Faces) RebuildToWire(Num[] origPos, MeshPlans.Rebuild plan)
    {
        int nOrig = origPos.Length;
        int nAdd = plan.Points.Count;
        var pts = new Vector3[nOrig + nAdd];
        for (int i = 0; i < nOrig; i++)
        {
            var p = origPos[i];
            pts[i] = new Vector3(p.X, p.Y, p.Z);
        }
        for (int i = 0; i < nAdd; i++)
        {
            var p = plan.Points[i].P;
            pts[nOrig + i] = new Vector3(p.X, p.Y, p.Z);
        }
        var faces = new int[plan.Add.Count][];
        for (int i = 0; i < plan.Add.Count; i++)
            faces[i] = plan.Add[i].Corners;
        return (pts, faces);
    }

    static int PartVuidOf(PlateStructureEditor? e)
    {
        try { return e?.Component?.VehicleObject is { } vo ? (int)vo.VUID : -1; }
        catch { return -1; }
    }

    enum RowKind { Float, Int, Toggle, Choice }

    sealed record PopupRow(
        string Label,
        RowKind Kind,
        Func<string> Format,
        Func<bool> GetBool,
        Func<float> GetNorm,
        Action<int, bool, bool> Step, // dir, shift(fine), ctrl(coarse)
        Action Toggle,
        Action<float> SetValue,
        Action ResetDefault,
        float Min,
        float Max,
        float NormalStep,
        float FineStep,
        float CoarseStep,
        bool DirectAction = false);

    static DragSession? drag;
    static PopupSession? popup;

    // Shared persisted popup position (used by both ToolDragAssist and SlideAssist)
    static Vector2? popupPos;
    static bool popupPosLoaded;
    static bool popupCollapsed;
    static Vector2? headerGrab;

    // Non-mutating scrub state (previews wireframe while dragging, commits ONCE on mouse-up)
    static int scrubRow = -1;
    static bool scrubMoved;
    static float scrubStartX;
    static float scrubStartVal;
    static ParamBackup? scrubSavedParams;
    static Vector3[] scrubWirePoints = Array.Empty<Vector3>();
    static int[][] scrubWireFaces = Array.Empty<int[]>();
    static bool scrubWireValid = true;
    static float scrubNextPreviewAt;

    // Inline click-to-type state
    static int typingRow = -1;
    static readonly ToolPopupMath.InlineNumberBuffer typingBuf = new();

    // Footer feedback notice (2.5s when a step is rejected by mesh limits)
    static string footerNotice = "";
    static float footerNoticeUntil;

    internal static bool Active => drag != null;
    internal static bool CommitDirect;
    internal static bool IsCommitting { get; private set; }
    internal static bool IsAdjusting { get; private set; }
    internal static bool BlocksHotkeys => Active || typingRow >= 0 || SlideAssist.BlocksHotkeys;
    internal static bool PointerOverPopup { get; private set; }
    internal static ToolId? ActivePopupTool => popup?.Tool;

    /// Called by BridgeGizmo on mouse-release after live 60+ FPS clay deformation to commit ONE clean Undo step.
    internal static void CommitExternalBridgeChange(PlateStructureEditor e)
    {
        if (popup is not { Tool: ToolId.Bridge } p || e == null) return;
        ApplyPopupChange(e, p, () => { });
    }

    internal static bool WantDrag =>
        ToolPopupMath.UseInteractiveDrag(Plugin.LegacyToolMode?.Value == true, Plugin.InteractiveToolDrag?.Value != false);

    internal static bool WantPopup =>
        ToolPopupMath.UseAdjustPopup(Plugin.LegacyToolMode?.Value == true, Plugin.ToolAdjustPopups?.Value != false);

    internal static Vector2? PopupPosition
    {
        get
        {
            if (!popupPosLoaded)
            {
                popupPosLoaded = true;
                popupPos = InputShield.Read(Plugin.ToolPopupPosition?.Value);
            }
            return popupPos;
        }
    }

    internal static void SetPopupPosition(Vector2 pos) => popupPos = pos;

    internal static void SavePopupPosition()
    {
        if (Plugin.ToolPopupPosition != null && popupPos is { } p)
            Plugin.ToolPopupPosition.Value = InputShield.Write(p);
    }

    internal static void ResetPopupPosition()
    {
        popupPos = null;
        if (Plugin.ToolPopupPosition != null) Plugin.ToolPopupPosition.Value = "";
    }

    internal static void DismissPopup(string reason = "manual")
    {
        if (popup != null && reason != "manual")
            Plugin.ModLog.LogInfo($"ToolPopup dismissed ({popup.Tool}): {reason}");
        popup = null;
        headerGrab = null;
        PointerOverPopup = false;
        CancelScrub(restore: true);
        typingRow = -1;
        typingBuf.Clear();
        footerNotice = "";
    }

    internal static void CancelAll()
    {
        CancelDrag();
        DismissPopup();
        InputShield.Release();
    }

    internal static void LeftEditor() => CancelAll();

    /// Starts live mouse-drag editing for drag-enabled tools (Bevel, SmoothEdge, Fillet, Inset, Extrude, LoopCut, SplitFace).
    internal static void StartDrag(PlateStructureEditor e, ToolId tool)
    {
        if (e == null || e.meshEditor?.Mesh?.EditMesh is not { } mesh) return;
        CancelDrag();
        DismissPopup();
        SlideAssist.DismissPopup();

        float startPrimary = ReadPrimary(tool);
        int startSecondary = ReadSecondary(tool);
        var mp = Mouse.current?.position.ReadValue() ?? new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
        int warpUntil = 0;
        if (Mouse.current != null && (Ui.PointerOverGameUi() || mp.x > Screen.width * 0.72f))
        {
            var center = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
            Mouse.current.WarpCursorPosition(center);
            mp = center;
            warpUntil = Time.frameCount + 2;
        }
        var guiStart = new Vector2(mp.x, Screen.height - mp.y);

        float sens = ComputeDragSensitivity(e, mesh, tool, out var dirGui, out bool hasDir);

        Num[]? origPos = null;
        int[][]? origCorners = null;
        (int A, int B)[]? origEdges = null;
        bool origMirror = false;
        if (IsEdgeRoundingTool(tool))
            (origPos, origCorners, origEdges, origMirror) = CapturePureEdgeSnapshot(e, mesh);

        drag = new DragSession
        {
            Editor = e,
            MeshPtr = mesh.Pointer,
            Tool = tool,
            StartFrame = Time.frameCount,
            WarpUntilFrame = warpUntil,
            StartMouseGui = guiStart,
            DragDirGui = dirGui,
            HasScreenDir = hasDir,
            Sensitivity = sens,
            OrigPrimary = startPrimary,
            OrigSecondary = startSecondary,
            OrigSplitOther = MeshTools.splitOtherDirection,
            OrigPos = origPos,
            OrigCorners = origCorners,
            OrigEdges = origEdges,
            OrigMirror = origMirror,
        };
        drag.State.Start(startPrimary, startSecondary);
        drag.Accum.Start(0f, startPrimary);
        RebuildPreview(drag, force: true);
    }

    /// Opens the floating adjust popup right after a supported tool commits.
    internal static void OpenPopup(PlateStructureEditor e, ToolId tool) =>
        OpenPopupWithSnapshot(e, tool, null, null, null, false);

    static void OpenPopupWithSnapshot(PlateStructureEditor e, ToolId tool, Num[]? origPos, int[][]? origCorners, (int A, int B)[]? origEdges, bool origMirror)
    {
        if (!WantPopup || e == null || e.meshEditor?.Mesh?.EditMesh is not { } mesh) return;
        SlideAssist.DismissPopup();
        CancelScrub(restore: false);
        typingRow = -1;
        typingBuf.Clear();
        footerNotice = "";
        popup = new PopupSession
        {
            Tool = tool,
            Editor = e.Pointer,
            PartVuid = PartVuidOf(e),
            MeshPtr = mesh.Pointer,
            Checksum = MeshChecksum(mesh),
            UndoCount = MeshUndoCount(e),
            SettleUntilFrame = Time.frameCount + 12,
            OrigPos = origPos,
            OrigCorners = origCorners,
            OrigEdges = origEdges,
            OrigMirror = origMirror,
        };
    }

    /// Opens the floating adjust popup right after native Create Hole finishes.
    internal static void OpenHolePopup(PlateStructureEditor? e, int[] savedFaceIndices)
    {
        if (!WantPopup || e == null || savedFaceIndices == null || savedFaceIndices.Length == 0
            || e.meshEditor?.Mesh?.EditMesh is not { } mesh) return;
        SlideAssist.DismissPopup();
        CancelScrub(restore: false);
        typingRow = -1;
        typingBuf.Clear();
        footerNotice = "";
        popup = new PopupSession
        {
            Tool = ToolId.Hole,
            Editor = e.Pointer,
            PartVuid = PartVuidOf(e),
            MeshPtr = mesh.Pointer,
            Checksum = MeshChecksum(mesh),
            UndoCount = MeshUndoCount(e),
            SettleUntilFrame = Time.frameCount + 12,
            HoleFaces = savedFaceIndices,
        };
    }

    static void CancelDrag()
    {
        if (drag == null) return;
        WriteParams(drag.Tool, drag.OrigPrimary, drag.OrigSecondary);
        if (drag.Tool == ToolId.SplitFace) MeshTools.splitOtherDirection = drag.OrigSplitOther;
        drag.State.Cancel();
        drag = null;
    }

    static void CancelScrub(bool restore)
    {
        if (restore && scrubSavedParams is { } saved) RestoreAllParams(saved);
        scrubRow = -1;
        scrubMoved = false;
        scrubSavedParams = null;
        scrubWirePoints = Array.Empty<Vector3>();
        scrubWireFaces = Array.Empty<int[]>();
        scrubWireValid = true;
    }

    static readonly Key[] digits = { Key.Digit0, Key.Digit1, Key.Digit2, Key.Digit3, Key.Digit4, Key.Digit5, Key.Digit6, Key.Digit7, Key.Digit8, Key.Digit9 };
    static readonly Key[] numpad = { Key.Numpad0, Key.Numpad1, Key.Numpad2, Key.Numpad3, Key.Numpad4, Key.Numpad5, Key.Numpad6, Key.Numpad7, Key.Numpad8, Key.Numpad9 };

    internal static void FeedKeyboardToBuffer(Keyboard keys, ToolPopupMath.InlineNumberBuffer buf)
    {
        for (int i = 0; i < 10; i++)
            if (keys[digits[i]].wasPressedThisFrame || keys[numpad[i]].wasPressedThisFrame)
                buf.AppendDigit((char)('0' + i));
        if (keys[Key.Period].wasPressedThisFrame || keys[Key.NumpadPeriod].wasPressedThisFrame || keys[Key.Comma].wasPressedThisFrame)
            buf.AppendDot();
        if (keys[Key.Minus].wasPressedThisFrame || keys[Key.NumpadMinus].wasPressedThisFrame)
            buf.ToggleSign();
        if (keys[Key.Backspace].wasPressedThisFrame)
            buf.Backspace();
    }

    static void HandleTyping(DragSession d, Keyboard keys)
    {
        var buf = new ToolPopupMath.InlineNumberBuffer();
        buf.Set(d.State.Typed);
        FeedKeyboardToBuffer(keys, buf);
        d.State.Typed = buf.Text;
    }

    static ulong MeshChecksum(EditMesh mesh)
    {
        int vc = mesh.vertices.Count;
        int fc = mesh.faces.Count;
        int samples = Math.Min(vc, 24);
        Span<float> coords = stackalloc float[samples * 3];
        int step = samples > 0 ? Math.Max(1, vc / samples) : 1;
        for (int i = 0; i < samples; i++)
        {
            var p = mesh.vertices[Math.Min(i * step, vc - 1)].position;
            coords[i * 3] = p.x;
            coords[i * 3 + 1] = p.y;
            coords[i * 3 + 2] = p.z;
        }
        return ToolPopupMath.ComputeMeshChecksum(vc, fc, coords);
    }

    static float ComputeDragSensitivity(PlateStructureEditor e, EditMesh mesh, ToolId tool, out Vector2 dirGui, out bool hasDir)
    {
        dirGui = Vector2.zero;
        hasDir = false;
        var (_, _, baseSens, _, _) = PrimarySpec(tool);
        if (tool is ToolId.LoopCut or ToolId.SplitFace) return baseSens;
        if (Camera.main is not { } cam || !MeshSelection.TryMeshFrame(e, out var frame)) return baseSens;

        // Compute world-space centroid (and average face normal for Extrude/Inset)
        var v = new MeshTools.View(mesh);
        Vector3 sumPos = Vector3.zero;
        int count = 0;
        Vector3 sumNormal = Vector3.zero;

        if (v.SelectedFaces.Count > 0)
        {
            foreach (int f in v.SelectedFaces)
            {
                var corners = v.Corners[f];
                var n = HoleRing.Normal(corners.Select(p => v.Pos[p]).ToList());
                sumNormal += frame.MultiplyVector(new Vector3(n.X, n.Y, n.Z));
                foreach (int p in corners)
                {
                    var pos = v.Pos[p];
                    sumPos += frame.MultiplyPoint3x4(new Vector3(pos.X, pos.Y, pos.Z));
                    count++;
                }
            }
        }
        else if (v.SelectedEdges.Count > 0)
        {
            foreach (var ed in v.SelectedEdges)
            {
                var pA = v.Pos[ed.A];
                var pB = v.Pos[ed.B];
                var mid = new Vector3((pA.X + pB.X) * 0.5f, (pA.Y + pB.Y) * 0.5f, (pA.Z + pB.Z) * 0.5f);
                sumPos += frame.MultiplyPoint3x4(mid);
                count++;
            }
        }
        else if (v.SelectedPoints.Count > 0)
        {
            foreach (int p in v.SelectedPoints)
            {
                var pos = v.Pos[p];
                sumPos += frame.MultiplyPoint3x4(new Vector3(pos.X, pos.Y, pos.Z));
                count++;
            }
        }
        if (count == 0) return baseSens;

        Vector3 centroid = sumPos / count;
        float depth = Vector3.Dot(centroid - cam.transform.position, cam.transform.forward);
        if (depth <= 0.05f) return baseSens;

        float worldHeight = cam.orthographic
            ? cam.orthographicSize * 2f
            : 2f * depth * MathF.Tan(cam.fieldOfView * 0.5f * MathF.PI / 180f);
        float mmPerPx = ToolPopupMath.ClampMmPerPixel((worldHeight / Math.Max(1f, Screen.height)) * 1000f);

        if (tool is ToolId.Extrude or ToolId.Inset && sumNormal.sqrMagnitude > 1e-8f)
        {
            Vector3 worldDir = sumNormal.normalized;
            Vector3 s0 = cam.WorldToScreenPoint(centroid);
            Vector3 s1 = cam.WorldToScreenPoint(centroid + worldDir * (worldHeight * 0.1f));
            if (s0.z > 0 && s1.z > 0)
            {
                // Convert Unity bottom-left screen delta to GUI top-left delta
                var dGui = new Vector2(s1.x - s0.x, -(s1.y - s0.y));
                if (dGui.magnitude > 0.15f)
                {
                    dirGui = dGui.normalized;
                    hasDir = true;
                }
            }
        }
        return mmPerPx;
    }

    internal static void Tick()
    {
        if (Plugin.LegacyToolMode?.Value == true)
        {
            if (drag != null || popup != null) CancelAll();
            return;
        }

        if (DrawingSheet.Capturing || PhotoShot.Capturing || EditorModal.BlocksInput
            || RadialWheelMenu.Open || RadialWheelCustomizer.IsOpen || DrawingStudio.IsOpen)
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

            if (kb?.escapeKey.wasPressedThisFrame == true)
            {
                CancelDrag();
                e.RequestRedraw();
                return;
            }

            if (mouse?.rightButton.wasPressedThisFrame == true)
            {
                // Blender-style LoopCut RMB: if user scrolled cuts, RMB snaps to 50% center & confirms; otherwise cancels.
                if (d.Tool == ToolId.LoopCut && d.ScrolledCuts)
                {
                    d.State.Primary = 50f;
                    d.State.Typed = "";
                    CommitDragSession(e, d);
                    return;
                }
                CancelDrag();
                e.RequestRedraw();
                return;
            }

            // SplitFace: F or Tab flips split direction A <-> B live during drag!
            if (d.Tool == ToolId.SplitFace && kb != null && (kb[Key.F].wasPressedThisFrame || kb[Key.Tab].wasPressedThisFrame))
            {
                MeshTools.splitOtherDirection = !MeshTools.splitOtherDirection;
                d.LastPreviewKey = "";
            }

            // Edge Rounding: C key toggles Clamp Overlap live during drag!
            if (IsEdgeRoundingTool(d.Tool) && kb != null && kb[Key.C].wasPressedThisFrame)
            {
                MeshTools.edgeClampOverlap = !MeshTools.edgeClampOverlap;
                d.LastPreviewKey = "";
            }

            // 0 key (when not already typing a multi-digit number): quick center/neutral reset
            if (kb != null && d.State.Typed.Length == 0 && (kb[Key.Digit0].wasPressedThisFrame || kb[Key.Numpad0].wasPressedThisFrame))
            {
                float neutral = d.Tool == ToolId.LoopCut ? 50f : d.Tool == ToolId.Extrude ? 0f : d.Tool == ToolId.SplitFace ? 2f : d.OrigPrimary;
                d.State.Primary = neutral;
                var mp0 = mouse?.position.ReadValue() ?? Vector2.zero;
                var gui0 = new Vector2(mp0.x, Screen.height - mp0.y);
                float proj0 = d.HasScreenDir
                    ? ToolPopupMath.ScreenAlignedDragDelta(gui0.x - d.StartMouseGui.x, gui0.y - d.StartMouseGui.y, d.DragDirGui.x, d.DragDirGui.y)
                    : (gui0.x - d.StartMouseGui.x);
                d.Accum.Reanchor(proj0, neutral, kb.shiftKey.isPressed, kb.ctrlKey.isPressed);
            }
            else if (kb != null)
            {
                HandleTyping(d, kb);
            }

            bool shift = kb?.shiftKey.isPressed == true;
            bool ctrl = kb?.ctrlKey.isPressed == true;
            var (minP, maxP, _, roundStep, snapStep) = PrimarySpec(d.Tool);

            if (d.State.Typed.Length > 0)
            {
                if (ToolPopupMath.ParseTyped(d.State.Typed, minP, maxP, out float typedVal))
                {
                    d.State.Primary = d.Tool == ToolId.SplitFace ? MathF.Round(typedVal) : typedVal;
                    if (d.Tool == ToolId.SplitFace) d.State.Secondary = (int)d.State.Primary;
                }
            }
            else if (mouse != null)
            {
                var mp = mouse.position.ReadValue();
                var guiNow = new Vector2(mp.x, Screen.height - mp.y);
                if (d.WarpUntilFrame > 0)
                {
                    if (Vector2.Distance(guiNow, d.StartMouseGui) < 32f || Time.frameCount > d.WarpUntilFrame)
                    {
                        d.StartMouseGui = guiNow;
                        d.WarpUntilFrame = 0;
                    }
                }
                else
                {
                    float cursorProj = d.HasScreenDir
                        ? ToolPopupMath.ScreenAlignedDragDelta(guiNow.x - d.StartMouseGui.x, guiNow.y - d.StartMouseGui.y, d.DragDirGui.x, d.DragDirGui.y)
                        : (guiNow.x - d.StartMouseGui.x);
                    float val = d.Accum.Update(cursorProj, d.Sensitivity, shift, ctrl, snapStep, minP, maxP, roundStep);
                    d.State.Primary = val;
                    if (d.Tool == ToolId.SplitFace) d.State.Secondary = (int)MathF.Round(val);
                }
            }

            // Scroll wheel: segments/cuts/sections, or unified Shift=fine / Ctrl=coarse step
            if (mouse != null)
            {
                float scrollY = mouse.scroll.ReadValue().y;
                if (MathF.Abs(scrollY) > 0.01f)
                {
                    int dir = scrollY > 0 ? 1 : -1;
                    switch (d.Tool)
                    {
                        case ToolId.Bevel:
                            d.State.Secondary = ToolPopupMath.StepInt(d.State.Secondary, dir, 1, 16);
                            break;
                        case ToolId.SmoothEdge:
                        case ToolId.Fillet:
                            d.State.Secondary = ToolPopupMath.StepInt(d.State.Secondary, dir, 2, 16);
                            break;
                        case ToolId.LoopCut:
                            d.State.Secondary = ToolPopupMath.StepInt(d.State.Secondary, dir, 1, 16);
                            d.ScrolledCuts = true;
                            break;
                        case ToolId.SplitFace:
                            int nextSec = ToolPopupMath.StepInt((int)MathF.Round(d.State.Primary), dir, 2, 16);
                            d.State.Primary = nextSec;
                            d.State.Secondary = nextSec;
                            d.State.Typed = "";
                            var mps = mouse.position.ReadValue();
                            d.Accum.Reanchor(mps.x - d.StartMouseGui.x, nextSec, shift, ctrl);
                            break;
                        default:
                            float normalS = d.Tool == ToolId.Extrude ? 10f : 5f;
                            float fineS = 1f;
                            float coarseS = d.Tool == ToolId.Extrude ? 25f : 15f;
                            d.State.Primary = ToolPopupMath.StepFloat(d.State.Primary, normalS, fineS, coarseS, shift, ctrl, dir, minP, maxP);
                            d.State.Typed = "";
                            var mpd = mouse.position.ReadValue();
                            var gd = new Vector2(mpd.x, Screen.height - mpd.y);
                            float pd = d.HasScreenDir
                                ? ToolPopupMath.ScreenAlignedDragDelta(gd.x - d.StartMouseGui.x, gd.y - d.StartMouseGui.y, d.DragDirGui.x, d.DragDirGui.y)
                                : (gd.x - d.StartMouseGui.x);
                            d.Accum.Reanchor(pd, d.State.Primary, shift, ctrl);
                            break;
                    }
                }
            }

            RebuildPreview(d, force: false);

            bool confirmClick = mouse != null && mouse.leftButton.wasPressedThisFrame && Time.frameCount > d.StartFrame + 1;
            bool confirmKey = kb != null && (kb[Key.Enter].wasPressedThisFrame || kb[Key.NumpadEnter].wasPressedThisFrame);
            if (confirmClick || confirmKey)
                CommitDragSession(e, d);
            return;
        }

        // --- 2. Floating Adjust Popup ---
        if (popup is not { } p) { PointerOverPopup = false; return; }
        if (SlideAssist.Sliding) { DismissPopup("slide-started"); return; }
        var curE = Hotkeys.Current;
        if (curE == null)
        {
            if (++p.MissingEditorFrames >= 5) DismissPopup("editor-gone");
            return;
        }
        p.MissingEditorFrames = 0;
        int curVuid = PartVuidOf(curE);
        if (p.PartVuid >= 0 ? (curVuid != p.PartVuid) : (curE.Pointer != p.Editor))
        {
            DismissPopup($"editor-switched (part {p.PartVuid}->{curVuid})");
            return;
        }
        p.Editor = curE.Pointer;
        var curMesh = curE.meshEditor?.Mesh?.EditMesh;
        if (curMesh == null) { DismissPopup("mesh-null"); return; }
        int curUndo = MeshUndoCount(curE);

        if (Time.frameCount <= p.SettleUntilFrame || BridgeGizmo.Dragging)
        {
            p.MeshPtr = curMesh.Pointer;
            p.Checksum = MeshChecksum(curMesh);
            p.UndoCount = curUndo;
        }
        else
        {
            ulong curCheck = MeshChecksum(curMesh);
            if (curCheck != p.Checksum)
            {
                DismissPopup($"checksum-changed ({p.Checksum}->{curCheck})");
                return;
            }
            if (p.UndoCount >= 0 && curUndo >= 0 && curUndo != p.UndoCount)
            {
                DismissPopup($"undo-changed ({p.UndoCount}->{curUndo})");
                return;
            }
            p.MeshPtr = curMesh.Pointer;
        }

        var kbPop = Keyboard.current;
        var rows = BuildPopupRows(p.Tool);

        // 2a. Inline number typing mode
        if (typingRow >= 0 && typingRow < rows.Count && kbPop != null)
        {
            PointerOverPopup = true;
            InputShield.Claim();
            if (kbPop.escapeKey.wasPressedThisFrame)
            {
                typingRow = -1;
                typingBuf.Clear();
                return;
            }
            if (kbPop[Key.Enter].wasPressedThisFrame || kbPop[Key.NumpadEnter].wasPressedThisFrame)
            {
                var row = rows[typingRow];
                if (typingBuf.TryParse(row.Min, row.Max, out float typed))
                    ApplyPopupChange(curE, p, () => row.SetValue(typed));
                typingRow = -1;
                typingBuf.Clear();
                return;
            }
            FeedKeyboardToBuffer(kbPop, typingBuf);
        }
        else if (kbPop?.escapeKey.wasPressedThisFrame == true)
        {
            DismissPopup("escape");
            return;
        }

        if (Mouse.current is not { } m) { PointerOverPopup = false; return; }
        var mpPop = m.position.ReadValue();
        var gui = new Vector2(mpPop.x, Screen.height - mpPop.y);
        var box = PopupBox(popupCollapsed ? 0 : rows.Count);
        PointerOverPopup = box.Contains(gui) || headerGrab != null || scrubRow >= 0 || typingRow >= 0;
        bool isShift = kbPop?.shiftKey.isPressed == true;
        bool isCtrl = kbPop?.ctrlKey.isPressed == true;

        // 2b. Active header-bar window drag (persisted to Plugin.ToolPopupPosition on release)
        if (headerGrab is { } grab)
        {
            InputShield.Claim();
            if (!m.leftButton.isPressed)
            {
                headerGrab = null;
                SavePopupPosition();
                return;
            }
            popupPos = new Vector2(
                Math.Clamp(gui.x - grab.x, 4f, Math.Max(4f, Screen.width - box.width - 4f)),
                Math.Clamp(gui.y - grab.y, 4f, Math.Max(4f, Screen.height - box.height - 4f)));
            return;
        }

        // 2c. Active value-bar horizontal scrub (non-mutating wireframe preview during drag, commits ONCE on mouse-up!)
        if (scrubRow >= 0 && scrubRow < rows.Count)
        {
            InputShield.Claim();
            var row = rows[scrubRow];
            float dx = gui.x - scrubStartX;
            if (!scrubMoved && MathF.Abs(dx) >= 4f)
            {
                scrubMoved = true;
                scrubSavedParams = CaptureAllParams();
            }
            if (scrubMoved)
            {
                float step = isShift ? row.FineStep : (isCtrl ? row.CoarseStep : row.NormalStep);
                float pxPerStep = isShift ? 14f : 8f;
                float raw = scrubStartVal + (dx / pxPerStep) * step;
                if (row.Kind == RowKind.Int) raw = MathF.Round(raw);
                else raw = MathF.Round(raw * 100f) / 100f;
                float clamped = Math.Clamp(raw, row.Min, row.Max);
                row.SetValue(clamped);
                if (p.Tool == ToolId.Bridge && !string.Equals(row.Label, "Cuts", StringComparison.Ordinal))
                {
                    // 60+ FPS live shaded clay deformation during Bridge popup scrub!
                    MeshTools.TryDeformBridgeInPlace(curMesh);
                    p.Checksum = MeshChecksum(curMesh);
                }
                else if (p.Tool != ToolId.Hole && Time.unscaledTime >= scrubNextPreviewAt)
                {
                    scrubNextPreviewAt = Time.unscaledTime + 0.035f;
                    RebuildScrubPreview(curE, p);
                }
            }
            if (!m.leftButton.isPressed)
            {
                if (!scrubMoved)
                {
                    // Short click (< 4 px) -> enter inline number typing!
                    typingRow = scrubRow;
                    typingBuf.Set(row.Format());
                    CancelScrub(restore: false);
                }
                else
                {
                    // Commit ONCE on mouse-up!
                    var finalTarget = CaptureAllParams();
                    if (scrubSavedParams is { } orig) RestoreAllParams(orig);
                    CancelScrub(restore: false);
                    ApplyPopupChange(curE, p, () => RestoreAllParams(finalTarget));
                }
            }
            return;
        }

        if (!box.Contains(gui))
        {
            if (typingRow >= 0 && m.leftButton.wasPressedThisFrame) { typingRow = -1; typingBuf.Clear(); }
            return;
        }
        InputShield.Claim();

        // Right-click header resets position; right-click value field resets field to neutral default.
        if (m.rightButton.wasPressedThisFrame)
        {
            if (gui.y < box.y + Head) { ResetPopupPosition(); return; }
            if (!popupCollapsed)
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    var rowRect = RowRect(box, i);
                    if (rowRect.Contains(gui))
                    {
                        var r = rows[i];
                        if (r.DirectAction) return;
                        ApplyPopupChange(curE, p, r.ResetDefault);
                        return;
                    }
                }
            }
            return;
        }

        // Scroll wheel over any numeric or choice row steps immediately (Shift = fine, Ctrl = coarse).
        if (!popupCollapsed)
        {
            float popupScrollY = m.scroll.ReadValue().y;
            if (MathF.Abs(popupScrollY) > 0.01f)
            {
                int dir = popupScrollY > 0 ? 1 : -1;
                for (int i = 0; i < rows.Count; i++)
                {
                    var rowRect = RowRect(box, i);
                    if (!rowRect.Contains(gui) || rows[i].Kind == RowKind.Toggle || rows[i].DirectAction) continue;
                    var row = rows[i];
                    ApplyPopupChange(curE, p, () => row.Step(dir, isShift, isCtrl));
                    return;
                }
            }
        }

        if (!m.leftButton.wasPressedThisFrame) return;

        if (CloseRect(box).Contains(gui)) { DismissPopup("close-btn"); return; }
        if (UndoRect(box).Contains(gui))
        {
            if (TryMeshUndo(curE, out string src))
            {
                curE.RequestRedraw();
                DesignEditor.Instance?.Say($"Reverted {ToolTitle(p.Tool)}.", 3);
                Plugin.ModLog.LogInfo($"ToolPopup: reverted {p.Tool} via {src}");
            }
            else
            {
                Plugin.ModLog.LogWarning($"ToolPopup: revert {p.Tool} failed ({src})");
            }
            DismissPopup("undo-btn");
            return;
        }
        if (CollapseRect(box).Contains(gui)) { popupCollapsed = !popupCollapsed; return; }
        if (gui.y < box.y + Head) { headerGrab = gui - box.position; return; }
        if (popupCollapsed) return;

        for (int i = 0; i < rows.Count; i++)
        {
            var rowRect = RowRect(box, i);
            if (!rowRect.Contains(gui)) continue;
            var row = rows[i];
            if (row.Kind == RowKind.Toggle)
            {
                ApplyPopupChange(curE, p, () => row.Toggle());
                return;
            }
            var field = FieldRect(rowRect);
            if (row.Kind == RowKind.Choice)
            {
                if (row.DirectAction)
                {
                    row.Toggle();
                    return;
                }
                int dir = MinusRect(field).Contains(gui) ? -1 : 1;
                ApplyPopupChange(curE, p, () => row.Step(dir, false, false));
                return;
            }
            if (MinusRect(field).Contains(gui))
            {
                ApplyPopupChange(curE, p, () => row.Step(-1, isShift, isCtrl));
                return;
            }
            if (PlusRect(field).Contains(gui))
            {
                ApplyPopupChange(curE, p, () => row.Step(1, isShift, isCtrl));
                return;
            }
            if (field.Contains(gui))
            {
                scrubRow = i;
                scrubMoved = false;
                scrubStartX = gui.x;
                scrubStartVal = float.TryParse(row.Format(), NumberStyles.Float, CultureInfo.InvariantCulture, out float sv) ? sv : row.Min;
            }
            return;
        }
    }

    static void CommitDragSession(PlateStructureEditor e, DragSession d)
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
        var origPos = d.OrigPos;
        var origCorners = d.OrigCorners;
        var origEdges = d.OrigEdges;
        bool origMirror = d.OrigMirror;
        drag = null;
        WriteParams(tool, finalP, finalS);
        IsCommitting = true;
        try
        {
            bool ok = MeshTools.ExecuteToolNow(e, tool);
            if (ok && WantPopup) OpenPopupWithSnapshot(e, tool, origPos, origCorners, origEdges, origMirror);
            e.RequestRedraw();
        }
        finally { IsCommitting = false; }
    }

    static void RebuildPreview(DragSession d, bool force)
    {
        string key = $"{d.State.Primary:0.##}|{d.State.Secondary}|{(d.Tool == ToolId.SplitFace ? MeshTools.splitOtherDirection : false)}|{(IsEdgeRoundingTool(d.Tool) ? MeshTools.edgeClampOverlap : false)}|{(IsEdgeRoundingTool(d.Tool) ? MeshTools.edgeProfilePct : 0f):0.#}";
        if (!force && (key == d.LastPreviewKey || Time.unscaledTime < d.NextPreviewAt)) return;
        d.LastPreviewKey = key;

        WriteParams(d.Tool, d.State.Primary, d.State.Secondary);

        // Zero-EditMesh-clone <0.2 ms pure-C# preview for Bevel / SmoothEdge / Fillet!
        if (IsEdgeRoundingTool(d.Tool) && d.OrigPos != null && d.OrigCorners != null && d.OrigEdges != null)
        {
            long tPure = Stopwatch.GetTimestamp();
            var plan = MeshTools.PlanEdgeRoundingPure(d.Tool, d.OrigPos, d.OrigCorners, d.OrigEdges, d.OrigMirror, out bool clamped, out float appliedMm);
            double pureMs = (Stopwatch.GetTimestamp() - tPure) * 1000.0 / Stopwatch.Frequency;
            d.AdaptiveDelay = pureMs > 8.0 ? 0.045f : 0.016f;
            d.NextPreviewAt = Time.unscaledTime + d.AdaptiveDelay;
            d.DragClamped = clamped;
            d.DragAppliedMm = appliedMm;

            if (plan.Why == null)
            {
                (d.WirePoints, d.WireFaces) = RebuildToWire(d.OrigPos, plan);
                d.WireGone = false;
                d.State.UpdatePreview(true, "");
            }
            else
            {
                d.State.UpdatePreview(false, plan.Why);
            }
            return;
        }

        var live = d.Editor.meshEditor?.Mesh?.EditMesh;
        if (live == null) { d.State.UpdatePreview(false, "no mesh"); return; }

        bool mirror = d.Editor.meshEditor!.Symmetry;
        var selectType = d.Editor.meshEditor!.SelectType;

        long t0 = Stopwatch.GetTimestamp();
        var preview = MeshTools.BuildPreviewWire(live, copy => MeshTools.ApplyToolToMesh(d.Tool, copy, mirror, selectType));
        double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        d.AdaptiveDelay = ms > 12.0 ? 0.065f : (ms > 5.0 ? 0.045f : 0.025f);
        d.NextPreviewAt = Time.unscaledTime + d.AdaptiveDelay;

        d.WirePoints = preview.Points;
        d.WireFaces = preview.Faces;
        d.WireGone = preview.Gone;
        d.State.UpdatePreview(preview.Valid, preview.Message);
    }

    static void RebuildScrubPreview(PlateStructureEditor e, PopupSession p)
    {
        if (IsEdgeRoundingTool(p.Tool) && p.OrigPos != null && p.OrigCorners != null && p.OrigEdges != null)
        {
            var plan = MeshTools.PlanEdgeRoundingPure(p.Tool, p.OrigPos, p.OrigCorners, p.OrigEdges, p.OrigMirror, out _, out _);
            if (plan.Why == null)
            {
                (scrubWirePoints, scrubWireFaces) = RebuildToWire(p.OrigPos, plan);
                scrubWireValid = true;
            }
            else
            {
                scrubWireValid = false;
            }
            return;
        }
        var live = e.meshEditor?.Mesh?.EditMesh;
        if (live == null) return;
        scrubWireValid = true;
    }

    static global::Operations.OperationController? MeshOpController(PlateStructureEditor? e) =>
        e?.opControl?.TryCast<global::Operations.OperationController>();

    static int MeshUndoCount(PlateStructureEditor? e) =>
        MeshOpController(e)?.UndoCount ?? -1;

    static bool TryMeshUndo(PlateStructureEditor e, out string info)
    {
        var local = e?.opControl;
        if (local == null) { info = "e.opControl=null"; return false; }
        var concrete = local.TryCast<global::Operations.OperationController>();
        if (concrete != null)
        {
            int before = concrete.UndoCount;
            if (before <= 0) { info = $"e.opControl(OperationController, undo=0)"; return false; }
            // ExecuteUndo(false) reverts the mesh synchronously RIGHT NOW instead of only setting undoRequested=true!
            concrete.ExecuteUndo(false);
            int after = concrete.UndoCount;
            info = $"e.opControl.ExecuteUndo(false) undo {before}->{after}";
            return after < before;
        }
        bool ok = local.Undo();
        info = $"e.opControl.Undo()={ok}";
        return ok;
    }

    static void TryMeshRedo(PlateStructureEditor e)
    {
        var local = e?.opControl;
        if (local == null) return;
        if (local.TryCast<global::Operations.OperationController>() is { } concrete)
            concrete.ExecuteRedo();
        else
            local.Redo();
    }

    static void ApplyPopupChange(PlateStructureEditor e, PopupSession p, Action mutateParam)
    {
        if (DesignEditor.Instance?.IsBusy == true) return;
        var saved = CaptureAllParams();
        mutateParam();

        int facesBefore = e.meshEditor?.Mesh?.EditMesh?.faces.Count ?? -1;
        IsAdjusting = true;
        try
        {
            if (!TryMeshUndo(e, out string undoInfo))
            {
                Plugin.ModLog.LogWarning($"ToolPopup: {p.Tool} mesh undo failed ({undoInfo})");
                RestoreAllParams(saved);
                footerNotice = "Cannot undo step";
                footerNoticeUntil = Time.unscaledTime + 2.5f;
                return;
            }
            int facesAfterUndo = e.meshEditor?.Mesh?.EditMesh?.faces.Count ?? -1;
            if (IsEdgeRoundingTool(p.Tool) && p.OrigPos == null && e.meshEditor?.Mesh?.EditMesh is { } preMesh)
                (p.OrigPos, p.OrigCorners, p.OrigEdges, p.OrigMirror) = CapturePureEdgeSnapshot(e, preMesh);
            bool ok = p.Tool == ToolId.Hole
                ? (p.HoleFaces != null && HoleQuality.ReplayHole(e, p.HoleFaces))
                : MeshTools.ExecuteToolNow(e, p.Tool);
            int facesAfterRun = e.meshEditor?.Mesh?.EditMesh?.faces.Count ?? -1;
            Plugin.ModLog.LogInfo($"ToolPopup: {p.Tool} adjust ok={ok} ({undoInfo}; faces {facesBefore}->{facesAfterUndo}->{facesAfterRun})");
            if (!ok)
            {
                TryMeshRedo(e);
                RestoreAllParams(saved);
                footerNotice = "Cannot fit at this size";
                footerNoticeUntil = Time.unscaledTime + 2.5f;
                e.RequestRedraw();
                return;
            }
            footerNotice = "";
            if (e.meshEditor?.Mesh?.EditMesh is { } now)
            {
                p.MeshPtr = now.Pointer;
                p.Checksum = MeshChecksum(now);
            }
            p.UndoCount = MeshUndoCount(e);
            p.SettleUntilFrame = Time.frameCount + 12;
            e.RequestRedraw();
        }
        finally { IsAdjusting = false; }
    }

    // ---------- Rendering (OnGUI: Pure SprocketGlTheme + GUI.Label, zero GUI.DrawTexture / GUI.TextField) ----------

    const float BoxWidth = 280, Row = 24, Head = 26, Pad = 8;
    static GUIStyle? hudStyle, hudSubStyle, labelStyle, valueStyle, titleStyle, iconStyle, noticeStyle;

    static Rect PopupBox(int rowCount)
    {
        bool showNotice = !popupCollapsed && footerNotice.Length > 0 && Time.unscaledTime < footerNoticeUntil;
        float height = Head + (rowCount > 0 ? rowCount * Row + Pad * 2 : 0) + (showNotice ? 18f : 0f);
        if (PopupPosition is { } saved)
        {
            float x = Math.Clamp(saved.x, 4f, Math.Max(4f, Screen.width - BoxWidth - 4f));
            float y = Math.Clamp(saved.y, 4f, Math.Max(4f, Screen.height - height - 4f));
            return new Rect(x, y, BoxWidth, height);
        }
        return new Rect(14, Math.Max(48, Screen.height - height - 210), BoxWidth, height);
    }

    static Rect CollapseRect(Rect box) => new(box.x + 2f, box.y + 1f, 22f, Head - 1f);
    static Rect CloseRect(Rect box) => new(box.xMax - 26f, box.y + 1f, 25f, Head - 1f);
    static Rect UndoRect(Rect box) => new(box.xMax - 52f, box.y + 1f, 25f, Head - 1f);
    static Rect RowRect(Rect box, int i) => new(box.x + Pad, box.y + Head + Pad + i * Row, box.width - Pad * 2, Row);
    static Rect FieldRect(Rect row) => new(row.x + row.width * 0.44f, row.y + 2, row.width * 0.56f, row.height - 4);
    static Rect MinusRect(Rect field) => new(field.x, field.y, 24f, field.height);
    static Rect PlusRect(Rect field) => new(field.xMax - 24f, field.y, 24f, field.height);

    internal static void Draw()
    {
        if (Event.current?.type != EventType.Repaint || DrawingSheet.Capturing || PhotoShot.Capturing
            || EditorModal.BlocksInput || RadialWheelMenu.Open || RadialWheelCustomizer.IsOpen || DrawingStudio.IsOpen)
            return;

        // 1. Live Drag Wireframe + Screen Guide Arrow + Cursor HUD
        if (drag is { } d)
        {
            if (d.WirePoints.Length > 0 && Camera.main is { } cam && MeshSelection.TryMeshFrame(d.Editor, out var frame))
            {
                var tint = d.State.PreviewValid
                    ? (d.WireGone ? new Color(0.95f, 0.35f, 0.25f, 0.92f) : SprocketGlTheme.Amber)
                    : SprocketGlTheme.Error;
                GeometryPreview.DrawWire(cam, d.WirePoints, d.WireFaces, frame, tint);
            }

            if (Mouse.current is { } mouse)
            {
                hudStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 13, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, normal = { textColor = SprocketGlTheme.Ink } };
                hudSubStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, alignment = TextAnchor.MiddleCenter, normal = { textColor = SprocketGlTheme.Dim } };
                string line1 = FormatDragHud(d);
                string line2 = !d.State.PreviewValid
                    ? (d.State.Error.Length > 0 ? $"Invalid: {d.State.Error}" : "Cannot fit at this size")
                    : (d.State.Typed.Length > 0 ? $"Typed: {d.State.Typed}|  (Enter/LMB: apply)"
                        : d.Tool == ToolId.SplitFace ? "LMB: apply · Scroll: sections · F/Tab: flip dir · RMB: cancel"
                        : IsEdgeRoundingTool(d.Tool) ? "LMB: apply · Shift: fine · Ctrl: snap · Scroll: segs · C: clamp · RMB: cancel"
                        : "LMB: apply · Shift: fine · Ctrl: snap · Scroll: step · RMB: cancel");
                float w = Math.Clamp(Math.Max(line1.Length, line2.Length) * 6.8f + 28f, 240f, 430f);
                var mp = mouse.position.ReadValue();
                var guiNow = new Vector2(mp.x, Screen.height - mp.y);
                // Always center the live-drag HUD cleanly near top-center so it never collides with the right inspector or tooltips.
                float x = (Screen.width - w) * 0.5f;
                float y = 46f;
                var rect = new Rect(x, y, w, 46f);
                var accent = d.State.PreviewValid ? SprocketGlTheme.Amber : SprocketGlTheme.Error;

                if (SprocketGlTheme.BeginGlPass())
                {
                    GL.PushMatrix();
                    try
                    {
                        GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                        // Subtle screen-space drag guide arrow from start cursor along drag axis
                        if (d.WarpUntilFrame == 0 && Vector2.Distance(d.StartMouseGui, guiNow) > 8f)
                            SprocketGlTheme.DrawScreenArrow(d.StartMouseGui, guiNow, new Color(accent.r, accent.g, accent.b, 0.55f));
                        SprocketGlTheme.DrawQuad(rect, SprocketGlTheme.Back);
                        SprocketGlTheme.DrawQuad(new Rect(rect.x + 1f, rect.y + 1f, rect.width - 2f, 2f), accent);
                        SprocketGlTheme.DrawRectOutline(rect, SprocketGlTheme.Edge);
                    }
                    finally { GL.PopMatrix(); }
                }

                SprocketGlTheme.WithCleanGuiColor(() =>
                {
                    GUI.Label(new Rect(rect.x, rect.y + 4f, rect.width, 20f), line1, hudStyle);
                    hudSubStyle.normal.textColor = d.State.PreviewValid ? SprocketGlTheme.Dim : SprocketGlTheme.Error;
                    GUI.Label(new Rect(rect.x, rect.y + 23f, rect.width, 18f), line2, hudSubStyle);
                });
            }
            return;
        }

        // 2. Floating Adjust Popup
        if (popup is not { } p) return;
        labelStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 12, alignment = TextAnchor.MiddleLeft, normal = { textColor = SprocketGlTheme.Ink } };
        valueStyle ??= new GUIStyle(labelStyle) { alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold, normal = { textColor = SprocketGlTheme.Ink } };
        titleStyle ??= new GUIStyle(labelStyle) { fontSize = 12, fontStyle = FontStyle.Bold, normal = { textColor = SprocketGlTheme.Amber } };
        iconStyle ??= new GUIStyle(labelStyle) { fontSize = 12, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, normal = { textColor = SprocketGlTheme.Dim } };
        noticeStyle ??= new GUIStyle(labelStyle) { fontSize = 11, alignment = TextAnchor.MiddleCenter, normal = { textColor = SprocketGlTheme.Error } };

        var rows = BuildPopupRows(p.Tool);
        int visibleRows = popupCollapsed ? 0 : rows.Count;
        var box = PopupBox(visibleRows);
        var collapseR = CollapseRect(box);
        var undoR = UndoRect(box);
        var closeR = CloseRect(box);
        Vector2 guiMouse = new(-1000f, -1000f);
        if (Mouse.current is { } pm)
        {
            var mp = pm.position.ReadValue();
            guiMouse = new Vector2(mp.x, Screen.height - mp.y);
        }

        if (scrubWirePoints.Length > 0 && Camera.main is { } scam && Hotkeys.Current is { } se && MeshSelection.TryMeshFrame(se, out var sframe))
            GeometryPreview.DrawWire(scam, scrubWirePoints, scrubWireFaces, sframe, scrubWireValid ? SprocketGlTheme.Amber : SprocketGlTheme.Error);

        if (SprocketGlTheme.BeginGlPass())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                SprocketGlTheme.DrawQuad(box, SprocketGlTheme.Back);
                SprocketGlTheme.DrawQuad(new Rect(box.x + 1f, box.y + 1f, box.width - 2f, 2f), SprocketGlTheme.Amber);
                if (!popupCollapsed)
                    SprocketGlTheme.DrawQuad(new Rect(box.x + Pad, box.y + Head, box.width - Pad * 2, 1f), SprocketGlTheme.Edge);
                if (collapseR.Contains(guiMouse)) SprocketGlTheme.DrawQuad(collapseR, SprocketGlTheme.Hover);
                if (undoR.Contains(guiMouse)) SprocketGlTheme.DrawQuad(undoR, SprocketGlTheme.Hover);
                if (closeR.Contains(guiMouse)) SprocketGlTheme.DrawQuad(closeR, SprocketGlTheme.Hover);
                SprocketGlTheme.DrawRectOutline(box, SprocketGlTheme.Edge);

                for (int i = 0; i < visibleRows; i++)
                {
                    var r = rows[i];
                    var rowRect = RowRect(box, i);
                    if (r.Kind == RowKind.Toggle)
                    {
                        if (rowRect.Contains(guiMouse)) SprocketGlTheme.DrawQuad(rowRect, new Color(1f, 1f, 1f, 0.05f));
                        var check = new Rect(rowRect.x, rowRect.y + 4f, 16f, 16f);
                        bool on = r.GetBool();
                        SprocketGlTheme.DrawQuad(check, on ? SprocketGlTheme.Amber : SprocketGlTheme.Field);
                        SprocketGlTheme.DrawRectOutline(check, on ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);
                    }
                    else
                    {
                        var field = FieldRect(rowRect);
                        var minus = MinusRect(field);
                        var plus = PlusRect(field);
                        float norm = r.Kind == RowKind.Choice ? 0f : r.GetNorm();
                        SprocketGlTheme.DrawScrubber(
                            field,
                            norm,
                            field.Contains(guiMouse),
                            scrubRow == i && scrubMoved,
                            typingRow == i,
                            minus.Contains(guiMouse),
                            plus.Contains(guiMouse));
                    }
                }
            }
            finally { GL.PopMatrix(); }
        }

        SprocketGlTheme.WithCleanGuiColor(() =>
        {
            iconStyle.normal.textColor = collapseR.Contains(guiMouse) ? SprocketGlTheme.Ink : SprocketGlTheme.Dim;
            GUI.Label(collapseR, popupCollapsed ? "▸" : "▾", iconStyle);
            GUI.Label(new Rect(box.x + 24f, box.y + 2f, box.width - 78f, Head - 2f),
                (IsEdgeRoundingTool(p.Tool) ? "EDGE ROUNDING" : ToolTitle(p.Tool).ToUpperInvariant()) + (DesignEditor.Instance?.IsBusy == true ? "  ..." : ""), titleStyle);
            iconStyle.normal.textColor = undoR.Contains(guiMouse) ? SprocketGlTheme.Ink : SprocketGlTheme.Dim;
            GUI.Label(undoR, "↺", iconStyle);
            iconStyle.normal.textColor = closeR.Contains(guiMouse) ? SprocketGlTheme.Ink : SprocketGlTheme.Dim;
            GUI.Label(closeR, "×", iconStyle);

            for (int i = 0; i < visibleRows; i++)
            {
                var r = rows[i];
                var rowRect = RowRect(box, i);
                if (r.Kind == RowKind.Toggle)
                {
                    GUI.Label(new Rect(rowRect.x + 24f, rowRect.y, rowRect.width - 24f, rowRect.height), r.Label, labelStyle);
                }
                else
                {
                    var field = FieldRect(rowRect);
                    GUI.Label(rowRect, r.Label, labelStyle);
                    GUI.Label(MinusRect(field), r.Kind == RowKind.Choice ? "‹" : "-", valueStyle);
                    GUI.Label(field, typingRow == i ? typingBuf.Text + "|" : r.Format(), valueStyle);
                    GUI.Label(PlusRect(field), r.Kind == RowKind.Choice ? "›" : "+", valueStyle);
                }
            }

            if (!popupCollapsed && footerNotice.Length > 0 && Time.unscaledTime < footerNoticeUntil)
                GUI.Label(new Rect(box.x + Pad, box.yMax - 19f, box.width - Pad * 2, 16f), footerNotice, noticeStyle);
        });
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
        ToolId.GridFill => "Grid Fill",
        ToolId.Flatten => "Flatten",
        ToolId.SelectFlat => "Select Flat",
        ToolId.FixMirror => "Fix Mirror",
        ToolId.Hole => "Create Hole",
        ToolId.Circle => "Circle",
        ToolId.MergeFaces => "Merge Faces",
        ToolId.SetLength => "Set Length",
        ToolId.SetAngle => "Set Angle",
        ToolId.Symmetrize => "Symmetrize",
        ToolId.TrisToQuads => "Tris to Quads",
        ToolId.PokeFace => "Poke Face",
        ToolId.SpinLathe => "Spin / Lathe",
        ToolId.Relax => "Relax (Taubin)",
        ToolId.ArcBend => "Arc Bend",
        ToolId.CheckerSelect => "Checker Select",
        _ => "Tool",
    };

    static (float Min, float Max, float BaseSens, float RoundStep, float SnapStep) PrimarySpec(ToolId tool) => tool switch
    {
        ToolId.Bevel => (1f, 2000f, 0.5f, 0.5f, 5f),
        ToolId.SmoothEdge => (1f, 2000f, 0.5f, 0.5f, 5f),
        ToolId.Fillet => (1f, 2000f, 0.5f, 0.5f, 5f),
        ToolId.Inset => (1f, 500f, 0.5f, 0.5f, 5f),
        ToolId.Extrude => (-500f, 500f, 0.8f, 1f, 10f),
        ToolId.LoopCut => (1f, 99f, 0.25f, 1f, 5f),
        ToolId.SplitFace => (2f, 16f, 0.04f, 1f, 1f),
        _ => (1f, 500f, 0.5f, 1f, 5f),
    };

    static string FormatDragHud(DragSession d)
    {
        string clampTag = d.DragClamped ? $" (Clamped: {d.DragAppliedMm:0.#} mm)" : "";
        return d.Tool switch
        {
            ToolId.Bevel => (d.State.Secondary <= 1
                ? $"Chamfer · {d.State.Primary:0.#} mm"
                : $"Bevel · {d.State.Primary:0.#} mm · {d.State.Secondary} segs") + clampTag,
            ToolId.SmoothEdge => $"Smooth Edge · {d.State.Primary:0.#} mm · {d.State.Secondary} segs" + clampTag,
            ToolId.Fillet => $"Fillet · R {d.State.Primary:0.#} mm · {d.State.Secondary} segs" + clampTag,
            ToolId.Inset => $"Inset · {d.State.Primary:0.#} mm",
            ToolId.Extrude => $"Extrude · {d.State.Primary:0.#} mm",
            ToolId.LoopCut => $"Loop Cut · {d.State.Secondary} cut{(d.State.Secondary == 1 ? "" : "s")} · {d.State.Primary:0.#}%",
            ToolId.SplitFace => $"Split Face · {(int)MathF.Round(d.State.Primary)} sections · Dir {(MeshTools.splitOtherDirection ? "B" : "A")}",
            _ => ToolTitle(d.Tool),
        };
    }

    static float ReadPrimary(ToolId tool) => tool switch
    {
        ToolId.Bevel => MeshTools.bevelMm,
        ToolId.SmoothEdge => MeshTools.smoothMm,
        ToolId.Fillet => MeshTools.filletRadiusMm,
        ToolId.Inset => MeshTools.insetMm,
        ToolId.Extrude => MeshTools.extrudeMm,
        ToolId.LoopCut => MeshTools.loopOffset,
        ToolId.SplitFace => MeshTools.splitSections,
        _ => 0f,
    };

    static int ReadSecondary(ToolId tool) => tool switch
    {
        ToolId.Bevel => MeshTools.bevelSegments,
        ToolId.SmoothEdge => MeshTools.smoothSegments,
        ToolId.Fillet => MeshTools.filletSegments,
        ToolId.LoopCut => MeshTools.loopCuts,
        ToolId.SplitFace => MeshTools.splitSections,
        _ => 0,
    };

    static void WriteParams(ToolId tool, float primary, int secondary)
    {
        switch (tool)
        {
            case ToolId.Bevel: MeshTools.bevelMm = primary; MeshTools.bevelSegments = Math.Clamp(secondary, 1, 16); break;
            case ToolId.SmoothEdge: MeshTools.smoothMm = primary; MeshTools.smoothSegments = Math.Clamp(secondary, 2, 16); break;
            case ToolId.Fillet: MeshTools.filletRadiusMm = primary; MeshTools.filletSegments = Math.Clamp(secondary, 2, 16); break;
            case ToolId.Inset: MeshTools.insetMm = primary; break;
            case ToolId.Extrude: MeshTools.extrudeMm = primary; break;
            case ToolId.LoopCut: MeshTools.loopOffset = primary; MeshTools.loopCuts = secondary; break;
            case ToolId.SplitFace: MeshTools.splitSections = Math.Clamp((int)MathF.Round(primary), 2, 16); break;
        }
    }

    static List<PopupRow> BuildPopupRows(ToolId tool)
    {
        static PopupRow FloatRow(string label, Func<float> get, Action<float> set, float def, float normal, float fine, float coarse, float min, float max, string fmt = "0.#") =>
            new(label, RowKind.Float,
                () => get().ToString(fmt, CultureInfo.InvariantCulture),
                () => false,
                () => ToolPopupMath.Normalized01(get(), min, max),
                (dir, shift, ctrl) => set(ToolPopupMath.StepFloat(get(), normal, fine, coarse, shift, ctrl, dir, min, max)),
                () => { },
                v => set(Math.Clamp(v, min, max)),
                () => set(def),
                min, max, normal, fine, coarse);

        static PopupRow IntRow(string label, Func<int> get, Action<int> set, int def, int min, int max) =>
            new(label, RowKind.Int,
                () => get().ToString(CultureInfo.InvariantCulture),
                () => false,
                () => ToolPopupMath.Normalized01(get(), min, max),
                (dir, _, ctrl) => set(ToolPopupMath.StepInt(get(), dir * (ctrl ? 4 : 1), min, max)),
                () => { },
                v => set(Math.Clamp((int)MathF.Round(v), min, max)),
                () => set(def),
                min, max, 1f, 1f, 4f);

        static PopupRow ToggleRow(string label, Func<bool> get, Action<bool> set, bool def) =>
            new(label, RowKind.Toggle, () => "", get, () => 0f, (_, _, _) => { }, () => set(!get()), _ => { }, () => set(def), 0, 1, 1, 1, 1);

        static PopupRow ChoiceRow(string label, Func<string> format, Action<int> step, Action reset, bool directAction = false) =>
            new(label, RowKind.Choice, format, () => false, () => 0f, (dir, _, _) => step(dir), () => step(1), _ => { }, reset, 0, 1, 1, 1, 1, directAction);

        var list = new List<PopupRow>();
        switch (tool)
        {
            case ToolId.Bevel:
            case ToolId.SmoothEdge:
            case ToolId.Fillet:
                list.Add(ChoiceRow("Mode", () => tool switch
                {
                    ToolId.Bevel => "Chamfer",
                    ToolId.SmoothEdge => "Smooth Bevel",
                    _ => "Radius Fillet",
                }, dir =>
                {
                    int curIdx = tool == ToolId.Bevel ? 0 : tool == ToolId.SmoothEdge ? 1 : 2;
                    int nextIdx = (curIdx + dir + 3) % 3;
                    float curMm = tool == ToolId.Bevel ? MeshTools.bevelMm : tool == ToolId.SmoothEdge ? MeshTools.smoothMm : MeshTools.filletRadiusMm;
                    int curSegs = tool == ToolId.Bevel ? MeshTools.bevelSegments : tool == ToolId.SmoothEdge ? MeshTools.smoothSegments : MeshTools.filletSegments;
                    ToolId nextTool = nextIdx == 0 ? ToolId.Bevel : nextIdx == 1 ? ToolId.SmoothEdge : ToolId.Fillet;
                    if (nextTool == ToolId.Bevel) { MeshTools.bevelMm = curMm; MeshTools.bevelSegments = Math.Clamp(curSegs, 1, 16); }
                    else if (nextTool == ToolId.SmoothEdge) { MeshTools.smoothMm = curMm; MeshTools.smoothSegments = Math.Clamp(curSegs, 2, 16); }
                    else { MeshTools.filletRadiusMm = curMm; MeshTools.filletSegments = Math.Clamp(curSegs, 2, 16); }
                    MeshTools.edgeRoundingMode = nextIdx;
                    if (popup != null) popup.Tool = nextTool;
                }, () =>
                {
                    MeshTools.edgeRoundingMode = 0;
                    if (popup != null) popup.Tool = ToolId.Bevel;
                }));

                if (tool == ToolId.Bevel)
                {
                    list.Add(FloatRow("Width (mm)", () => MeshTools.bevelMm, v => MeshTools.bevelMm = v, 30f, 5f, 1f, 20f, 1f, 2000f));
                    list.Add(IntRow("Segments", () => MeshTools.bevelSegments, v => MeshTools.bevelSegments = v, 1, 1, 16));
                    if (MeshTools.bevelSegments >= 2)
                        list.Add(FloatRow("Profile (%)", () => MeshTools.edgeProfilePct, v => MeshTools.edgeProfilePct = v, 50f, 5f, 1f, 15f, 0f, 100f));
                }
                else if (tool == ToolId.SmoothEdge)
                {
                    list.Add(FloatRow("Width (mm)", () => MeshTools.smoothMm, v => MeshTools.smoothMm = v, 30f, 5f, 1f, 20f, 1f, 2000f));
                    list.Add(IntRow("Segments", () => MeshTools.smoothSegments, v => MeshTools.smoothSegments = v, 4, 2, 16));
                    list.Add(FloatRow("Profile (%)", () => MeshTools.edgeProfilePct, v => MeshTools.edgeProfilePct = v, 50f, 5f, 1f, 15f, 0f, 100f));
                }
                else
                {
                    list.Add(FloatRow("Radius (mm)", () => MeshTools.filletRadiusMm, v => MeshTools.filletRadiusMm = v, 30f, 5f, 1f, 20f, 1f, 2000f));
                    list.Add(IntRow("Segments", () => MeshTools.filletSegments, v => MeshTools.filletSegments = v, 4, 2, 16));
                }

                list.Add(ToggleRow("Clamp overlap", () => MeshTools.edgeClampOverlap, v => MeshTools.edgeClampOverlap = v, true));

                if (tool == ToolId.Fillet)
                {
                    list.Add(ToggleRow("Auto controls", () => MeshTools.filletAutoControls, v => MeshTools.filletAutoControls = v, true));
                    if (MeshTools.filletAutoControls)
                        list.Add(FloatRow("Control (mm)", () => MeshTools.filletControlMm, v => MeshTools.filletControlMm = v, 1f, 0.5f, 0.1f, 2f, 0.1f, 20f));
                }

                if (MeshTools.HasLastRoundedFaces)
                {
                    list.Add(ChoiceRow("Strip", () => "Select faces", _ =>
                    {
                        if (Hotkeys.Current is { } curE) MeshTools.SelectLastRoundedFaces(curE);
                        DismissPopup("select-strip");
                    }, () => { }, directAction: true));
                }
                break;
            case ToolId.Inset:
                list.Add(FloatRow("Inset (mm)", () => MeshTools.insetMm, v => MeshTools.insetMm = v, 50f, 5f, 1f, 20f, 1f, 500f));
                break;
            case ToolId.Extrude:
                list.Add(FloatRow("Distance (mm)", () => MeshTools.extrudeMm, v => MeshTools.extrudeMm = v, 100f, 10f, 1f, 50f, -500f, 500f));
                break;
            case ToolId.LoopCut:
                list.Add(IntRow("Cuts", () => MeshTools.loopCuts, v => MeshTools.loopCuts = v, 1, 1, 16));
                list.Add(FloatRow("Offset (%)", () => MeshTools.loopOffset, v => MeshTools.loopOffset = v, 50f, 5f, 1f, 10f, 1f, 99f));
                break;
            case ToolId.SplitFace:
                list.Add(IntRow("Sections", () => MeshTools.splitSections, v => MeshTools.splitSections = v, 2, 2, 16));
                list.Add(ToggleRow("Direction B", () => MeshTools.splitOtherDirection, v => MeshTools.splitOtherDirection = v, false));
                break;
            case ToolId.Bridge:
                list.Add(ChoiceRow("Mode", () => MeshTools.BridgeModeValue switch
                {
                    BridgeMode.Weld => "Merge",
                    BridgeMode.CanvasBoot => "Canvas Boot",
                    var m => m.ToString(),
                }, dir =>
                {
                    int n = 5;
                    MeshTools.BridgeModeValue = (BridgeMode)(((int)MeshTools.BridgeModeValue + dir + n) % n);
                }, () => MeshTools.BridgeModeValue = BridgeMode.Surface));

                if (MeshTools.BridgeModeValue == BridgeMode.Weld)
                {
                    list.Add(FloatRow("Merge pos (%)", () => MeshTools.BridgeMergeFactor * 100f, v => MeshTools.BridgeMergeFactor = v / 100f, 50f, 5f, 1f, 25f, 0f, 100f));
                }
                else if (MeshTools.BridgeModeValue == BridgeMode.CanvasBoot)
                {
                    list.Add(IntRow("Cuts", () => MeshTools.BridgeCuts, v => MeshTools.BridgeCuts = v, 6, 2, 32));
                    list.Add(FloatRow("Slack (%)", () => MeshTools.BridgeBootSlack, v => MeshTools.BridgeBootSlack = v, 118f, 5f, 1f, 10f, 100f, 140f));
                    list.Add(IntRow("Pleats", () => MeshTools.BridgeBootPleats, v => MeshTools.BridgeBootPleats = v, 3, 0, 10));
                    list.Add(ToggleRow("Smooth shade", () => MeshTools.BridgeSmoothShade, v => MeshTools.BridgeSmoothShade = v, true));
                }
                else
                {
                    list.Add(IntRow("Cuts", () => MeshTools.BridgeCuts, v => MeshTools.BridgeCuts = v, 4, 0, 32));
                    list.Add(FloatRow("Smooth (%)", () => MeshTools.BridgeSmooth, v => MeshTools.BridgeSmooth = v, 100f, 10f, 1f, 25f, 0f, 200f));
                    list.Add(FloatRow("Start angle (°)", () => MeshTools.BridgeStartAngle, v => MeshTools.BridgeStartAngle = v, 0f, 5f, 1f, 15f, -90f, 90f));
                    list.Add(FloatRow("End angle (°)", () => MeshTools.BridgeEndAngle, v => MeshTools.BridgeEndAngle = v, 0f, 5f, 1f, 15f, -90f, 90f));
                    list.Add(FloatRow("Arch (mm)", () => MeshTools.BridgeArchMm, v => MeshTools.BridgeArchMm = v, 0f, 10f, 1f, 50f, -500f, 500f));
                    list.Add(FloatRow("Profile (%)", () => MeshTools.BridgeProfile, v => MeshTools.BridgeProfile = v, 0f, 10f, 1f, 25f, -100f, 100f));
                    list.Add(ToggleRow("Smooth shade", () => MeshTools.BridgeSmoothShade, v => MeshTools.BridgeSmoothShade = v, true));
                    if (MeshTools.LastBridgeFrame?.IsClosed != false)
                        list.Add(IntRow("Twist", () => MeshTools.BridgeTwist, v => MeshTools.BridgeTwist = v, 0, -16, 16));
                    if ((MeshTools.LastBridgeFrame?.ChainCount ?? 3) >= 3)
                        list.Add(ToggleRow("Closed loft", () => MeshTools.BridgeClosedLoft, v => MeshTools.BridgeClosedLoft = v, false));
                    bool hasCurve = MathF.Abs(MeshTools.BridgeStartAngle) > 0.1f || MathF.Abs(MeshTools.BridgeEndAngle) > 0.1f
                        || MathF.Abs(MeshTools.BridgeArchMm) > 0.1f || MathF.Abs(MeshTools.BridgeSweepMm) > 0.1f
                        || MathF.Abs(MeshTools.BridgeLean) > 0.1f || MathF.Abs(MeshTools.BridgeProfile) > 0.1f;
                    if (hasCurve)
                        list.Add(ChoiceRow("Curve", () => "Reset curve", _ => MeshTools.ResetBridgeCurve(), MeshTools.ResetBridgeCurve));
                }
                break;
            case ToolId.GridFill:
                list.Add(FloatRow("Smooth (%)", () => MeshTools.BridgeSmooth, v => MeshTools.BridgeSmooth = v, 100f, 10f, 1f, 25f, 0f, 200f));
                list.Add(IntRow("Corner offset", () => MeshTools.BridgeTwist, v => MeshTools.BridgeTwist = v, 0, -16, 16));
                break;
            case ToolId.Flatten:
                list.Add(ChoiceRow("Plane", () => MeshTools.FlattenNames[(int)MeshTools.flattenMode].Replace("Mode: ", ""), dir =>
                {
                    int n = MeshTools.FlattenNames.Length;
                    MeshTools.flattenMode = (MeshPlans.FlattenMode)(((int)MeshTools.flattenMode + dir + n) % n);
                }, () => MeshTools.flattenMode = 0));
                break;
            case ToolId.SelectFlat:
                list.Add(FloatRow("Max angle (°)", () => MeshTools.flatAngle, v => MeshTools.flatAngle = v, 5f, 2f, 0.5f, 10f, 0.5f, 90f));
                break;
            case ToolId.FixMirror:
                list.Add(FloatRow("Pair gap (mm)", () => MeshTools.mirrorMm, v => MeshTools.mirrorMm = v, 5f, 1f, 0.5f, 5f, 0.5f, 100f));
                list.Add(ChoiceRow("Keep", () => MeshTools.KeepNames[(int)MeshTools.mirrorKeep].Replace("Keep: ", ""), dir =>
                {
                    int n = MeshTools.KeepNames.Length;
                    MeshTools.mirrorKeep = (MeshPlans.MirrorKeep)(((int)MeshTools.mirrorKeep + dir + n) % n);
                }, () => MeshTools.mirrorKeep = 0));
                break;
            case ToolId.Hole:
                list.Add(IntRow("Sides", () => HoleQuality.Segments, v => HoleQuality.Segments = v, 16, 4, 96));
                list.Add(IntRow("Size (%)", () => HoleQuality.SizePercent, v => HoleQuality.SizePercent = v, 100, 10, 300));
                list.Add(ChoiceRow("Fill", () => HoleQuality.HoleFillLabel, _ => HoleQuality.CycleHoleFill(), () => HoleQuality.HoleFillIndex = 0));
                list.Add(ToggleRow("Cardinal pts", () => HoleQuality.CardinalPoints, v => HoleQuality.CardinalPoints = v, true));
                break;
            case ToolId.Circle:
                list.Add(FloatRow("Diameter (mm)", () => MeshTools.circleDiameterMm, v => MeshTools.circleDiameterMm = v, 0f, 10f, 1f, 50f, 0f, 5000f, "0.#"));
                list.Add(FloatRow("Flatten (%)", () => MeshTools.circleFlattenPct, v => MeshTools.circleFlattenPct = v, 100f, 10f, 1f, 25f, 0f, 100f));
                list.Add(FloatRow("Twist (°)", () => MeshTools.circleTwistDeg, v => MeshTools.circleTwistDeg = v, 0f, 5f, 1f, 15f, -180f, 180f));
                break;
            case ToolId.MergeFaces:
                list.Add(FloatRow("Max angle (°)", () => MergeFaces.MaxAngleDeg, v => MergeFaces.MaxAngleDeg = v, 20f, 2f, 0.5f, 5f, 1f, 60f));
                list.Add(ChoiceRow("Shared pts", () => MergeFaces.SideModeShortLabel, dir => MergeFaces.SideModeIndex += dir, () => MergeFaces.SideModeIndex = 0));
                break;
            case ToolId.SetLength:
                list.Add(FloatRow("Length (mm)", () => MeshTools.exactLengthMm, v => MeshTools.exactLengthMm = v, 100f, 10f, 1f, 50f, 1f, 10000f));
                list.Add(ChoiceRow("Anchor", () => MeshTools.ExactLengthAnchorLabel, dir => MeshTools.StepExactLengthAnchor(dir), () => MeshTools.exactLengthAnchor = PrecisionGeometry.DistanceAnchor.PointA));
                break;
            case ToolId.SetAngle:
                list.Add(FloatRow("Angle (°)", () => MeshTools.exactAngleDeg, v => MeshTools.exactAngleDeg = v, 90f, 5f, 0.5f, 15f, 1f, 179f));
                list.Add(ChoiceRow("Anchor", () => MeshTools.ExactAngleAnchorLabel, dir => MeshTools.StepExactAngleAnchor(dir), () => MeshTools.exactAngleAnchorMode = 0));
                list.Add(ToggleRow("Move flap", () => MeshTools.exactAngleMoveFlap, v => MeshTools.exactAngleMoveFlap = v, true));
                break;
            case ToolId.Symmetrize:
                list.Add(ChoiceRow("Direction", () => MeshTools.symmetrizePosToNeg ? "+X → -X" : "-X → +X", _ => MeshTools.symmetrizePosToNeg = !MeshTools.symmetrizePosToNeg, () => MeshTools.symmetrizePosToNeg = true));
                break;
            case ToolId.TrisToQuads:
                list.Add(FloatRow("Max angle (°)", () => MeshTools.trisToQuadsMaxAngle, v => MeshTools.trisToQuadsMaxAngle = v, 30f, 5f, 1f, 15f, 1f, 60f));
                break;
            case ToolId.PokeFace:
                list.Add(FloatRow("Offset (mm)", () => MeshTools.pokeOffsetMm, v => MeshTools.pokeOffsetMm = v, 0f, 5f, 1f, 25f, -500f, 500f));
                break;
            case ToolId.SpinLathe:
                list.Add(ChoiceRow("Axis", () => CadGeneratorSessions.SpinAxis.ToString(), dir =>
                {
                    int n = 5;
                    CadGeneratorSessions.SpinAxis = (CadGenerators.LatheAxis)(((int)CadGeneratorSessions.SpinAxis + dir + n) % n);
                }, () => CadGeneratorSessions.SpinAxis = CadGenerators.LatheAxis.PartY));
                list.Add(FloatRow("Angle (°)", () => CadGeneratorSessions.SpinAngleDeg, v => CadGeneratorSessions.SpinAngleDeg = v, 360f, 15f, 5f, 45f, 15f, 360f));
                list.Add(IntRow("Steps", () => CadGeneratorSessions.SpinSteps, v => CadGeneratorSessions.SpinSteps = v, 16, 3, 64));
                list.Add(FloatRow("Offset (mm)", () => CadGeneratorSessions.SpinRadiusOffsetMm, v => CadGeneratorSessions.SpinRadiusOffsetMm = v, 0f, 10f, 1f, 50f, -1000f, 1000f));
                list.Add(ToggleRow("Auto-weld 360°", () => CadGeneratorSessions.SpinAutoWeld, v => CadGeneratorSessions.SpinAutoWeld = v, true));
                break;
            case ToolId.Relax:
                list.Add(IntRow("Iterations", () => MeshTools.relaxIterations, v => MeshTools.relaxIterations = v, 5, 1, 20));
                list.Add(FloatRow("Strength (%)", () => MeshTools.relaxStrengthPct, v => MeshTools.relaxStrengthPct = v, 60f, 10f, 5f, 25f, 5f, 100f));
                list.Add(ToggleRow("Lock boundary", () => MeshTools.relaxLockBoundary, v => MeshTools.relaxLockBoundary = v, true));
                break;
            case ToolId.ArcBend:
                list.Add(FloatRow("Arch (mm)", () => MeshTools.arcBendMm, v => MeshTools.arcBendMm = v, 50f, 10f, 1f, 50f, -500f, 500f));
                list.Add(ChoiceRow("Direction", () => MeshTools.ArcBendDirLabel, dir => MeshTools.StepArcBendDir(dir), () => MeshTools.arcBendDirMode = 0));
                break;
            case ToolId.CheckerSelect:
                list.Add(IntRow("Keep N", () => MeshTools.checkerKeep, v => MeshTools.checkerKeep = v, 1, 1, 8));
                list.Add(IntRow("Skip M", () => MeshTools.checkerSkip, v => MeshTools.checkerSkip = v, 1, 0, 8));
                list.Add(IntRow("Offset", () => MeshTools.checkerOffset, v => MeshTools.checkerOffset = v, 0, 0, 8));
                break;
        }
        return list;
    }

    sealed record ParamBackup(
        float BevelMm, int BevelSegs, float SmoothMm, int SmoothSegs,
        float FilletRadiusMm, int FilletSegs, bool FilletAuto, float FilletControlMm,
        float EdgeProfilePct, bool EdgeClampOverlap, ToolId PopupTool,
        float InsetMm, float ExtrudeMm, int LoopCuts, float LoopOffset,
        int SplitSections, bool SplitOther,
        BridgeMode BridgeMode, float BridgeMergeFactor, int BridgeCuts, float BridgeSmooth, bool BridgeFlipSmooth, float BridgeBulge, BulgeDirection BridgeBulgeDir, int BridgeTwist, bool BridgeClosedLoft,
        float BridgeStartAngle, float BridgeEndAngle, float BridgeArchMm, float BridgeSweepMm, float BridgeLean, float BridgeProfile, bool BridgeSmoothShade, float BridgeBootSlack, int BridgeBootPleats,
        MeshPlans.FlattenMode FlattenMode, float FlatAngle, float MirrorMm, MeshPlans.MirrorKeep MirrorKeep,
        int HoleSegments, int HoleSizePercent, int HoleFillIndex, bool HoleCardinal,
        float CircleDiameterMm, float CircleFlattenPct, float CircleTwistDeg,
        float MergeMaxAngleDeg, int MergeSideMode,
        float ExactLengthMm, PrecisionGeometry.DistanceAnchor ExactLengthAnchor,
        float ExactAngleDeg, int ExactAngleAnchor, bool ExactAngleMoveFlap,
        bool SymPosToNeg, float TrisToQuadsMaxAngle, float PokeOffsetMm,
        CadGenerators.LatheAxis SpinAxis, float SpinAngleDeg, int SpinSteps, float SpinRadiusOffsetMm, bool SpinAutoWeld,
        int RelaxIterations, float RelaxStrengthPct, bool RelaxLockBoundary,
        float ArcBendMm, int ArcBendDirMode,
        int CheckerKeep, int CheckerSkip, int CheckerOffset);

    static ParamBackup CaptureAllParams() => new(
        MeshTools.bevelMm, MeshTools.bevelSegments, MeshTools.smoothMm, MeshTools.smoothSegments,
        MeshTools.filletRadiusMm, MeshTools.filletSegments, MeshTools.filletAutoControls, MeshTools.filletControlMm,
        MeshTools.edgeProfilePct, MeshTools.edgeClampOverlap, popup?.Tool ?? ToolId.Bevel,
        MeshTools.insetMm, MeshTools.extrudeMm, MeshTools.loopCuts, MeshTools.loopOffset,
        MeshTools.splitSections, MeshTools.splitOtherDirection,
        MeshTools.BridgeModeValue, MeshTools.BridgeMergeFactor, MeshTools.BridgeCuts, MeshTools.BridgeSmooth, MeshTools.BridgeFlipSmooth, MeshTools.BridgeBulge, MeshTools.BridgeBulgeDir, MeshTools.BridgeTwist, MeshTools.BridgeClosedLoft,
        MeshTools.BridgeStartAngle, MeshTools.BridgeEndAngle, MeshTools.BridgeArchMm, MeshTools.BridgeSweepMm, MeshTools.BridgeLean, MeshTools.BridgeProfile, MeshTools.BridgeSmoothShade, MeshTools.BridgeBootSlack, MeshTools.BridgeBootPleats,
        MeshTools.flattenMode, MeshTools.flatAngle, MeshTools.mirrorMm, MeshTools.mirrorKeep,
        HoleQuality.Segments, HoleQuality.SizePercent, HoleQuality.HoleFillIndex, HoleQuality.CardinalPoints,
        MeshTools.circleDiameterMm, MeshTools.circleFlattenPct, MeshTools.circleTwistDeg,
        MergeFaces.MaxAngleDeg, MergeFaces.SideModeIndex,
        MeshTools.exactLengthMm, MeshTools.exactLengthAnchor,
        MeshTools.exactAngleDeg, MeshTools.exactAngleAnchorMode, MeshTools.exactAngleMoveFlap,
        MeshTools.symmetrizePosToNeg, MeshTools.trisToQuadsMaxAngle, MeshTools.pokeOffsetMm,
        CadGeneratorSessions.SpinAxis, CadGeneratorSessions.SpinAngleDeg, CadGeneratorSessions.SpinSteps, CadGeneratorSessions.SpinRadiusOffsetMm, CadGeneratorSessions.SpinAutoWeld,
        MeshTools.relaxIterations, MeshTools.relaxStrengthPct, MeshTools.relaxLockBoundary,
        MeshTools.arcBendMm, MeshTools.arcBendDirMode,
        MeshTools.checkerKeep, MeshTools.checkerSkip, MeshTools.checkerOffset);

    static void RestoreAllParams(ParamBackup b)
    {
        MeshTools.bevelMm = b.BevelMm;
        MeshTools.bevelSegments = b.BevelSegs;
        MeshTools.smoothMm = b.SmoothMm;
        MeshTools.smoothSegments = b.SmoothSegs;
        MeshTools.filletRadiusMm = b.FilletRadiusMm;
        MeshTools.filletSegments = b.FilletSegs;
        MeshTools.filletAutoControls = b.FilletAuto;
        MeshTools.filletControlMm = b.FilletControlMm;
        MeshTools.edgeProfilePct = b.EdgeProfilePct;
        MeshTools.edgeClampOverlap = b.EdgeClampOverlap;
        if (popup != null) popup.Tool = b.PopupTool;
        MeshTools.insetMm = b.InsetMm;
        MeshTools.extrudeMm = b.ExtrudeMm;
        MeshTools.loopCuts = b.LoopCuts;
        MeshTools.loopOffset = b.LoopOffset;
        MeshTools.splitSections = b.SplitSections;
        MeshTools.splitOtherDirection = b.SplitOther;
        MeshTools.BridgeModeValue = b.BridgeMode;
        MeshTools.BridgeMergeFactor = b.BridgeMergeFactor;
        MeshTools.BridgeCuts = b.BridgeCuts;
        MeshTools.BridgeSmooth = b.BridgeSmooth;
        MeshTools.BridgeFlipSmooth = b.BridgeFlipSmooth;
        MeshTools.BridgeBulge = b.BridgeBulge;
        MeshTools.BridgeBulgeDir = b.BridgeBulgeDir;
        MeshTools.BridgeTwist = b.BridgeTwist;
        MeshTools.BridgeClosedLoft = b.BridgeClosedLoft;
        MeshTools.BridgeStartAngle = b.BridgeStartAngle;
        MeshTools.BridgeEndAngle = b.BridgeEndAngle;
        MeshTools.BridgeArchMm = b.BridgeArchMm;
        MeshTools.BridgeSweepMm = b.BridgeSweepMm;
        MeshTools.BridgeLean = b.BridgeLean;
        MeshTools.BridgeProfile = b.BridgeProfile;
        MeshTools.BridgeSmoothShade = b.BridgeSmoothShade;
        MeshTools.BridgeBootSlack = b.BridgeBootSlack;
        MeshTools.BridgeBootPleats = b.BridgeBootPleats;
        MeshTools.flattenMode = b.FlattenMode;
        MeshTools.flatAngle = b.FlatAngle;
        MeshTools.mirrorMm = b.MirrorMm;
        MeshTools.mirrorKeep = b.MirrorKeep;
        HoleQuality.Segments = b.HoleSegments;
        HoleQuality.SizePercent = b.HoleSizePercent;
        HoleQuality.HoleFillIndex = b.HoleFillIndex;
        HoleQuality.CardinalPoints = b.HoleCardinal;
        MeshTools.circleDiameterMm = b.CircleDiameterMm;
        MeshTools.circleFlattenPct = b.CircleFlattenPct;
        MeshTools.circleTwistDeg = b.CircleTwistDeg;
        MergeFaces.MaxAngleDeg = b.MergeMaxAngleDeg;
        MergeFaces.SideModeIndex = b.MergeSideMode;
        MeshTools.exactLengthMm = b.ExactLengthMm;
        MeshTools.exactLengthAnchor = b.ExactLengthAnchor;
        MeshTools.exactAngleDeg = b.ExactAngleDeg;
        MeshTools.exactAngleAnchorMode = b.ExactAngleAnchor;
        MeshTools.exactAngleMoveFlap = b.ExactAngleMoveFlap;
        MeshTools.symmetrizePosToNeg = b.SymPosToNeg;
        MeshTools.trisToQuadsMaxAngle = b.TrisToQuadsMaxAngle;
        MeshTools.pokeOffsetMm = b.PokeOffsetMm;
        CadGeneratorSessions.SpinAxis = b.SpinAxis;
        CadGeneratorSessions.SpinAngleDeg = b.SpinAngleDeg;
        CadGeneratorSessions.SpinSteps = b.SpinSteps;
        CadGeneratorSessions.SpinRadiusOffsetMm = b.SpinRadiusOffsetMm;
        CadGeneratorSessions.SpinAutoWeld = b.SpinAutoWeld;
        MeshTools.relaxIterations = b.RelaxIterations;
        MeshTools.relaxStrengthPct = b.RelaxStrengthPct;
        MeshTools.relaxLockBoundary = b.RelaxLockBoundary;
        MeshTools.arcBendMm = b.ArcBendMm;
        MeshTools.arcBendDirMode = b.ArcBendDirMode;
        MeshTools.checkerKeep = b.CheckerKeep;
        MeshTools.checkerSkip = b.CheckerSkip;
        MeshTools.checkerOffset = b.CheckerOffset;
    }
}
