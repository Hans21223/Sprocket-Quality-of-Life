using HarmonyLib;
using Sprocket.MeshEditing;
using Sprocket.PlateMesh;
using Sprocket.PlateMesh.Rivets;
using Sprocket.VehicleDesigner;
using Sprocket.Vehicles.PlateStructures;
using Sprocket.Vehicles.PlateStructures.Design;
using Sprocket.Vehicles.PlateStructures.RivetDesign;
using UnityEngine;
using UnityEngine.InputSystem;
using N3 = System.Numerics.Vector3;

namespace SprocketQoL;

/// Read-only live 3D preview (hover preview on Add, rivet line, spacing dots, mirrored line, length/count badge),
/// precision snapping (start-point, angle, parallel plate edge, existing rivet alignment),
/// and `B` box-select delete in rivet mode (single undoable step with Mirror support).
/// Never mutates FinalMap during preview; MirrorRivets handles final mirror edits on UpdateResult.Executed.
[HarmonyPatch]
internal static class RivetAssist
{
    enum BoxState { Off, Armed, Dragging }

    sealed record PreviewSnapshot(
        int Frame,
        Matrix4x4 LocalToWorld,
        N3 Start,
        N3 End,
        bool HasLine,
        N3 MirrorStart,
        N3 MirrorEnd,
        bool HasMirror,
        List<N3> Dots,
        List<N3>? MirrorDots,
        float LengthMm,
        string SnapTag,
        bool IsAddHover = false);

    static PreviewSnapshot? snapshot;
    static GUIStyle? badgeStyle;

    static PlateStructureRivetEditor? trackedRivetEditor;
    static int activeOpFrame = -10;
    static bool loggedMode, loggedHoverHit, loggedDragPreview, loggedSnap, loggedBoxDelete;

    static BoxState boxState = BoxState.Off;
    static bool boxFrontOnly = true;
    static Vector2? boxStart;
    static Vector2 boxCurrent;
    static readonly List<Vector2> boxPrimaryScreen = new();
    static readonly List<Vector2> boxMirrorScreen = new();
    static readonly List<int> boxDeleteDescending = new();

    static Rect studioPillRect;
    static bool showStudioPill;
    static GUIStyle? pillBtnStyle;

    internal static bool BoxDeleteActive => boxState != BoxState.Off;
    internal static bool PointerOver { get; private set; }

    internal static void LeftEditor()
    {
        snapshot = null;
        trackedRivetEditor = null;
        activeOpFrame = -10;
        loggedMode = loggedHoverHit = loggedDragPreview = loggedSnap = loggedBoxDelete = false;
        CancelBoxDelete();
    }

    static void CancelBoxDelete()
    {
        boxState = BoxState.Off;
        boxStart = null;
        boxPrimaryScreen.Clear();
        boxMirrorScreen.Clear();
        boxDeleteDescending.Clear();
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlateStructureRivetEditor), nameof(PlateStructureRivetEditor.PushPointerOperators))]
    static void TrackRivetEditorPush(PlateStructureRivetEditor __instance) => trackedRivetEditor = __instance;

    [HarmonyPostfix, HarmonyPatch(typeof(PlateStructureRivetEditor), nameof(PlateStructureRivetEditor.DrawGUI))]
    static void TrackRivetEditorGui(PlateStructureRivetEditor __instance) => trackedRivetEditor = __instance;

    [HarmonyPostfix, HarmonyPatch(typeof(PlateStructureRivetEditor), nameof(PlateStructureRivetEditor.SetMode))]
    static void TrackRivetEditorMode(PlateStructureRivetEditor __instance) => trackedRivetEditor = __instance;

    [HarmonyPrefix, HarmonyPatch(typeof(VehicleEditor), nameof(VehicleEditor.UpdatePointerOperators))]
    static bool SuppressPointerWhileBoxDeleting() => !BoxDeleteActive;

    internal static PlateStructureRivetEditor? ActiveRivetEditor()
    {
        if (trackedRivetEditor == null || Hotkeys.Current is not { } ed) return null;
        var currentMesh = ed.meshEditor?.Mesh?.EditMesh;
        var rivetMesh = trackedRivetEditor.Mesh;
        if (currentMesh == null || rivetMesh == null || currentMesh.Pointer != rivetMesh.Pointer) return null;
        return trackedRivetEditor;
    }

    // Hook non-virtual base methods (UpdateStart / Update) so IL2CPP native vtable dispatch never bypasses our prefix.
    [HarmonyPrefix, HarmonyPatch(typeof(RivetEditOperation), nameof(RivetEditOperation.UpdateStart))]
    static void BeforeOpUpdateStart(RivetEditOperation __instance) => Ui.Guard("Rivet assist", () =>
    {
        if (__instance == null) return;
        var addOp = __instance.TryCast<AddRivetLineOperation>();
        if (addOp == null) return;

        activeOpFrame = Time.frameCount;
        if (Plugin.RivetSnap?.Value == false || Keyboard.current?.altKey.isPressed == true) return;

        var editor = Hotkeys.Current;
        var mesh = editor?.meshEditor?.Mesh?.EditMesh;
        var map = __instance.FinalMap ?? ActiveRivetEditor()?.RivetLayer?.Map;
        if (mesh == null || map == null) return;

        int faceIdx = addOp.originFace;
        N3 faceNormal = ReadFaceNormal(mesh, faceIdx, out var faceCorners);
        if (faceNormal == N3.Zero) return;

        var existing = ReadFaceRivets(map, faceIdx, excludeA: addOp.originNodeIndex, excludeB: addOp.endNodeIndex);
        var (snapped, tag) = RivetAssistMath.SnapStartPoint(ToNum(addOp.origin), faceNormal, existing, faceCorners: faceCorners);
        if (tag.Length > 0)
        {
            addOp.origin = ToUnity(snapped);
            if (!loggedSnap) { loggedSnap = true; Plugin.ModLog.LogInfo($"Rivet assist: active snap ({tag})"); }
        }
    });

    [HarmonyPostfix, HarmonyPatch(typeof(RivetLineDrawOpPointerOperator), nameof(RivetLineDrawOpPointerOperator.Update))]
    static void AfterLineDrawPointerUpdate(RivetLineDrawOpPointerOperator __instance) => Ui.Guard("Rivet assist", () =>
    {
        var op = __instance?.op;
        if (op == null) return;
        var map = op.FinalMap ?? ActiveRivetEditor()?.RivetLayer?.Map;
        if (map == null) return;
        HandleAddLineUpdate(op, map, applyToMap: true);
    });

    [HarmonyPostfix, HarmonyPatch(typeof(RivetTransformOpPointerOperator), nameof(RivetTransformOpPointerOperator.Update))]
    static void AfterTransformPointerUpdate(RivetTransformOpPointerOperator __instance) => Ui.Guard("Rivet assist", () =>
    {
        var op = __instance?.transformOp;
        if (op == null) return;
        var map = op.FinalMap ?? ActiveRivetEditor()?.RivetLayer?.Map;
        if (map == null) return;
        HandleTransformUpdate(op, map, applyToMap: true);
    });

    [HarmonyPrefix, HarmonyPatch(typeof(RivetEditOperation), nameof(RivetEditOperation.Update))]
    static void BeforeOpUpdate(RivetEditOperation __instance) => Ui.Guard("Rivet assist", () =>
    {
        if (__instance == null) return;
        var map = __instance.FinalMap ?? ActiveRivetEditor()?.RivetLayer?.Map;
        if (map == null) return;

        if (__instance.TryCast<AddRivetLineOperation>() is { } addOp)
        {
            HandleAddLineUpdate(addOp, map, applyToMap: false);
            return;
        }
        if (__instance.TryCast<RivetTransformOperation>() is { } moveOp)
        {
            HandleTransformUpdate(moveOp, map, applyToMap: false);
        }
    });

    static void HandleAddLineUpdate(AddRivetLineOperation op, RivetMap map, bool applyToMap)
    {
        activeOpFrame = Time.frameCount;
        bool wantSnap = Plugin.RivetSnap?.Value != false;
        bool wantPreview = Plugin.RivetPreview?.Value != false;
        if (!wantSnap && !wantPreview) { snapshot = null; return; }

        var editor = Hotkeys.Current;
        var mesh = editor?.meshEditor?.Mesh?.EditMesh;
        var structure = editor?.Component?.TryCast<PlateStructure>();
        if (editor == null || mesh == null || structure == null) return;

        int faceIdx = op.originFace >= 0 && op.originFace < mesh.faces.Count
            ? op.originFace
            : op.endFaceIndex;
        N3 faceNormal = ReadFaceNormal(mesh, faceIdx, out var faceCorners);
        var existing = ReadFaceRivets(map, faceIdx, excludeA: op.originNodeIndex, excludeB: op.endNodeIndex);

        N3 origin = ToNum(op.origin);
        N3 end = ToNum(op.endPosition);
        string snapTag = "";

        bool altHeld = Keyboard.current?.altKey.isPressed == true;
        if (wantSnap && !altHeld && faceNormal != N3.Zero)
        {
            (end, snapTag) = RivetAssistMath.SnapLineEnd(origin, end, faceNormal, faceCorners, existing);
            op.endPosition = ToUnity(end);
            if (snapTag.Length > 0)
            {
                if (applyToMap && op.endNodeIndex >= 0 && map.nodes != null && op.endNodeIndex < map.nodes.Count)
                {
                    int targetFace = op.endFaceIndex >= 0 && op.endFaceIndex < mesh.faces.Count ? op.endFaceIndex : faceIdx;
                    map.SetPosition(op.endNodeIndex, op.endPosition, targetFace);
                    op.NotifyModifications();
                }
                if (!loggedSnap)
                {
                    loggedSnap = true;
                    Plugin.ModLog.LogInfo($"Rivet assist: active line snap ({snapTag})");
                }
            }
        }

        if (!wantPreview) { snapshot = null; return; }

        ReadProfile(map, op.profile, out float spacing, out float padding);
        var dots = RivetAssistMath.ComputeRivetDots(origin, end, spacing, padding);

        bool hasMirror = false;
        N3 mirrorStart = default, mirrorEnd = default;
        List<N3>? mirrorDots = null;
        if (editor.meshEditor.Symmetry && Plugin.MirrorRivets?.Value != false && faceIdx >= 0 && faceIdx < mesh.faces.Count
            && (MathF.Abs(origin.X) > 0.002f || MathF.Abs(end.X) > 0.002f))
        {
            var centroids = ReadFaceCentroids(mesh);
            if (RivetMirrorMath.FindMirrorFace(faceIdx, RivetMirrorMath.MirrorX(origin), centroids) >= 0)
            {
                hasMirror = true;
                mirrorStart = RivetMirrorMath.MirrorX(origin);
                mirrorEnd = RivetMirrorMath.MirrorX(end);
                mirrorDots = dots.Select(RivetMirrorMath.MirrorX).ToList();
            }
        }

        Matrix4x4 l2w = ActiveRivetEditor() is { } re ? re.RivetToWorldSpace : StructureToWorld(structure);
        snapshot = new PreviewSnapshot(
            Time.frameCount,
            l2w,
            origin,
            end,
            true,
            mirrorStart,
            mirrorEnd,
            hasMirror,
            dots,
            mirrorDots,
            N3.Distance(origin, end) * 1000f,
            snapTag);
        if (!loggedDragPreview)
        {
            loggedDragPreview = true;
            Plugin.ModLog.LogInfo($"Rivet assist: drag preview active ({dots.Count} dots, mirror={hasMirror})");
        }
    }

    static void HandleTransformUpdate(RivetTransformOperation op, RivetMap map, bool applyToMap)
    {
        activeOpFrame = Time.frameCount;
        bool wantSnap = Plugin.RivetSnap?.Value != false;
        bool wantPreview = Plugin.RivetPreview?.Value != false;
        if (!wantSnap && !wantPreview) { snapshot = null; return; }

        var editor = Hotkeys.Current;
        var mesh = editor?.meshEditor?.Mesh?.EditMesh;
        var structure = editor?.Component?.TryCast<PlateStructure>();
        if (editor == null || mesh == null || structure == null) return;

        int faceIdx = op.FaceIndex;
        N3 faceNormal = ReadFaceNormal(mesh, faceIdx, out var faceCorners);
        var existing = ReadFaceRivets(map, faceIdx, excludeA: op.NodeIndex, excludeB: -1);

        N3 pos = ToNum(op.Position);
        string snapTag = "";

        bool altHeld = Keyboard.current?.altKey.isPressed == true;
        if (wantSnap && !altHeld && faceNormal != N3.Zero)
        {
            (pos, snapTag) = RivetAssistMath.SnapPoint(pos, faceNormal, existing, faceCorners: faceCorners);
            op.Position = ToUnity(pos);
            if (snapTag.Length > 0)
            {
                if (applyToMap && op.NodeIndex >= 0 && map.nodes != null && op.NodeIndex < map.nodes.Count)
                {
                    map.SetPosition(op.NodeIndex, op.Position, op.FaceIndex);
                    op.NotifyModifications();
                }
                if (!loggedSnap)
                {
                    loggedSnap = true;
                    Plugin.ModLog.LogInfo($"Rivet assist: active move snap ({snapTag})");
                }
            }
        }

        if (!wantPreview) { snapshot = null; return; }

        N3 start = pos;
        N3 end = pos;
        bool hasLine = false;
        byte profile = 0;
        var nodes = map.nodes;
        if (nodes != null && op.NodeIndex >= 0 && op.NodeIndex < nodes.Count)
        {
            var node = nodes[op.NodeIndex];
            if (node != null)
            {
                profile = node.profile;
                var neighbor = (node.prev != null && (node.prev.flags & RivetFlags.Delete) == 0)
                    ? node.prev
                    : (node.next != null && (node.next.flags & RivetFlags.Delete) == 0 ? node.next : null);
                if (neighbor != null && neighbor.index >= 0 && neighbor.index < nodes.Count)
                {
                    start = ToNum(map.GetNodePosition(neighbor.index));
                    end = pos;
                    hasLine = true;
                }
            }
        }

        ReadProfile(map, profile, out float spacing, out float padding);
        var dots = hasLine
            ? RivetAssistMath.ComputeRivetDots(start, end, spacing, padding)
            : new List<N3> { pos };

        bool hasMirror = false;
        N3 mirrorStart = default, mirrorEnd = default;
        List<N3>? mirrorDots = null;
        if (editor.meshEditor.Symmetry && Plugin.MirrorRivets?.Value != false && faceIdx >= 0 && faceIdx < mesh.faces.Count
            && (MathF.Abs(start.X) > 0.002f || MathF.Abs(end.X) > 0.002f))
        {
            var centroids = ReadFaceCentroids(mesh);
            if (RivetMirrorMath.FindMirrorFace(faceIdx, RivetMirrorMath.MirrorX(pos), centroids) >= 0)
            {
                hasMirror = true;
                mirrorStart = RivetMirrorMath.MirrorX(start);
                mirrorEnd = RivetMirrorMath.MirrorX(end);
                mirrorDots = dots.Select(RivetMirrorMath.MirrorX).ToList();
            }
        }

        Matrix4x4 l2w = ActiveRivetEditor() is { } re ? re.RivetToWorldSpace : StructureToWorld(structure);
        snapshot = new PreviewSnapshot(
            Time.frameCount,
            l2w,
            start,
            end,
            hasLine,
            mirrorStart,
            mirrorEnd,
            hasMirror,
            dots,
            mirrorDots,
            hasLine ? N3.Distance(start, end) * 1000f : 0f,
            snapTag);
    }

    /// Runs per frame from DesignEditor.Update: handles `B` box-select delete/restyle, `Ctrl+Scroll` spacing,
    /// `[Rivet Studio 2.0]` launcher pill, and 100% read-only hover preview when in Rivet Add mode.
    internal static void Tick()
    {
        PointerOver = false;
        showStudioPill = false;

        var rivetEditor = ActiveRivetEditor();
        var editor = Hotkeys.Current;
        var structure = editor?.Component?.TryCast<PlateStructure>();
        if (rivetEditor == null || editor == null || structure == null
            || rivetEditor.Mode == PlateStructureRivetEditor.EditMode.None
            || DrawingSheet.Capturing || PhotoShot.Capturing)
        {
            if (BoxDeleteActive) CancelBoxDelete();
            return;
        }

        if (!loggedMode)
        {
            loggedMode = true;
            Plugin.ModLog.LogInfo($"Rivet assist: detected rivet mode ({rivetEditor.Mode})");
        }

        // Compact clickable [Rivet Studio 2.0] pill when native Rivet mode is active and Studio isn't open
        if (!RivetStudioSession.Active && !EditorModal.BlocksInput)
        {
            showStudioPill = true;
            studioPillRect = new Rect(Screen.width - 178f, 52f, 156f, 26f);
            if (Mouse.current is { } pm)
            {
                var mpGui = new Vector2(pm.position.ReadValue().x, Screen.height - pm.position.ReadValue().y);
                if (studioPillRect.Contains(mpGui))
                {
                    PointerOver = true;
                    InputShield.Claim();
                    if (pm.leftButton.wasPressedThisFrame)
                    {
                        RivetStudioSession.Open(editor);
                        return;
                    }
                }
            }
        }

        // --- 1. `B` Box-Select Delete / Restyle in Rivet Mode ---
        if (boxState == BoxState.Off)
        {
            var kb = Keyboard.current;
            if (kb != null && kb.bKey.wasPressedThisFrame
                && !kb.ctrlKey.isPressed && !kb.shiftKey.isPressed && !kb.altKey.isPressed
                && !MeshTools.Typing() && !EditorModal.BlocksInput && !Ui.PointerOverGameUi()
                && Time.frameCount - activeOpFrame > 2)
            {
                boxState = BoxState.Armed;
                boxStart = null;
                boxPrimaryScreen.Clear();
                boxMirrorScreen.Clear();
                boxDeleteDescending.Clear();
                snapshot = null;
                if (!loggedBoxDelete)
                {
                    loggedBoxDelete = true;
                    Plugin.ModLog.LogInfo("Rivet assist: entered B box-select mode");
                }
            }
        }

        if (boxState != BoxState.Off)
        {
            InputShield.Claim();
            var kb = Keyboard.current;
            var mouse = Mouse.current;
            if (kb?.escapeKey.wasPressedThisFrame == true || mouse?.rightButton.wasPressedThisFrame == true)
            {
                CancelBoxDelete();
                return;
            }
            if (kb?.zKey.wasPressedThisFrame == true)
                boxFrontOnly = !boxFrontOnly;

            if (mouse != null && Camera.main is { } cam)
            {
                Vector2 mp = mouse.position.ReadValue();
                if (boxState == BoxState.Armed && mouse.leftButton.wasPressedThisFrame && !Ui.PointerOverGameUi())
                {
                    boxStart = mp;
                    boxCurrent = mp;
                    boxState = BoxState.Dragging;
                }

                if (boxState == BoxState.Dragging && boxStart is { } bs)
                {
                    boxCurrent = mp;
                    UpdateBoxMatches(rivetEditor, editor, cam, bs, boxCurrent);

                    // Press 1..8 while dragging B Box-Select to Restyle boxed rivets to Profile 1..8!
                    if (kb != null && boxDeleteDescending.Count > 0)
                    {
                        for (int d = 1; d <= 8; d++)
                        {
                            var digitKey = (Key)((int)Key.Digit0 + d);
                            var numKey = (Key)((int)Key.Numpad0 + d);
                            if (kb[digitKey].wasPressedThisFrame || kb[numKey].wasPressedThisFrame)
                            {
                                var toRestyle = boxDeleteDescending.ToList();
                                CancelBoxDelete();
                                CommitBoxRestyle(rivetEditor, structure, toRestyle, (byte)(d - 1));
                                return;
                            }
                        }
                    }

                    if (!mouse.leftButton.isPressed)
                    {
                        var toDelete = boxDeleteDescending.ToList();
                        CancelBoxDelete();
                        if (toDelete.Count > 0) CommitBoxDelete(rivetEditor, structure, toDelete);
                    }
                }
            }
            return;
        }

        // --- 1B. Ctrl + Scroll in native Rivet Add mode steps active profile spacing (±5 mm, Ctrl+Shift ±1 mm) ---
        if (rivetEditor.Mode == PlateStructureRivetEditor.EditMode.Add
            && Keyboard.current is { } sKb && sKb.ctrlKey.isPressed
            && Mouse.current is { } sMouse && !EditorModal.BlocksInput && !Ui.PointerOverGameUi())
        {
            float sy = sMouse.scroll.ReadValue().y;
            if (MathF.Abs(sy) > 0.01f && rivetEditor.RivetLayer is { Map: { } sMap } sLayer)
            {
                InputShield.Claim();
                int profIdx = Math.Clamp((int)MathF.Round(rivetEditor.activeProfile?.Value ?? 0f), 0, 7);
                if (sMap.profiles == null || sMap.profiles.Length <= profIdx)
                    sMap.SetProfileCount(Math.Min(8, profIdx + 1));
                var arr = sMap.profiles;
                if (arr != null && profIdx < arr.Length)
                {
                    float stepM = sKb.shiftKey.isPressed ? 0.001f : 0.005f;
                    var p = arr[profIdx];
                    p.spacing = Math.Clamp(p.spacing + (sy > 0f ? stepM : -stepM), 0.005f, 0.500f);
                    arr[profIdx] = p;
                    sMap.Modified = true;
                    sLayer.MarkModified();
                    structure.RequestMeshRefresh();
                    rivetEditor.RequiresRedraw = true;
                    DesignEditor.Instance?.Say($"Rivet Profile #{profIdx + 1} spacing: {p.spacing * 1000f:0} mm", 2);
                }
            }
        }

        // --- 2. 100% Read-Only Hover Preview on Add ---
        if (rivetEditor.Mode != PlateStructureRivetEditor.EditMode.Add) return;
        if (Plugin.RivetPreview?.Value == false) return;
        if (Time.frameCount - activeOpFrame <= 1) return;
        if (EditorModal.BlocksInput || Ui.PointerOverGameUi()) return;
        if (Mouse.current is not { } hoverMouse || Camera.main is not { } hoverCam) return;

        var mesh = rivetEditor.Mesh;
        var map = rivetEditor.RivetLayer?.Map;
        if (mesh == null || map == null) return;

        var ray = hoverCam.ScreenPointToRay(hoverMouse.position.ReadValue());
        Matrix4x4 w2r = rivetEditor.WorldToRivetSpace;
        Vector3 localOrigin = w2r.MultiplyPoint3x4(ray.origin);
        Vector3 localVec = w2r.MultiplyVector(ray.direction);
        float mag = localVec.magnitude;
        if (!float.IsFinite(mag) || mag <= 1e-6f) return;
        Vector3 localDir = localVec / mag;
        if (!MeshSampling.RaycastFaces(mesh, localOrigin, localDir, 500f, out MeshSampling.ElementHit faceHit, FaceMode.Both))
            return;

        Vector3 hit = localOrigin + localDir * faceHit.distance;
        int faceIdx = faceHit.index;

        N3 faceNormal = ReadFaceNormal(mesh, faceIdx, out var hoverCorners);
        var existing = ReadFaceRivets(map, faceIdx, excludeA: -1, excludeB: -1);
        N3 pos = ToNum(hit);
        string snapTag = "";

        if (Plugin.RivetSnap?.Value != false && Keyboard.current?.altKey.isPressed != true && faceNormal != N3.Zero)
            (pos, snapTag) = RivetAssistMath.SnapStartPoint(pos, faceNormal, existing, faceCorners: hoverCorners);

        bool hasMirror = false;
        N3 mirrorPos = default;
        if (editor.meshEditor.Symmetry && Plugin.MirrorRivets?.Value != false
            && faceIdx >= 0 && faceIdx < mesh.faces.Count && MathF.Abs(pos.X) > 0.002f)
        {
            var centroids = ReadFaceCentroids(mesh);
            if (RivetMirrorMath.FindMirrorFace(faceIdx, RivetMirrorMath.MirrorX(pos), centroids) >= 0)
            {
                hasMirror = true;
                mirrorPos = RivetMirrorMath.MirrorX(pos);
            }
        }

        snapshot = new PreviewSnapshot(
            Time.frameCount,
            rivetEditor.RivetToWorldSpace,
            pos,
            pos,
            false,
            mirrorPos,
            mirrorPos,
            hasMirror,
            new List<N3> { pos },
            hasMirror ? new List<N3> { mirrorPos } : null,
            0f,
            snapTag,
            IsAddHover: true);
        if (!loggedHoverHit)
        {
            loggedHoverHit = true;
            Plugin.ModLog.LogInfo($"Rivet assist: Add hover raycast hit face {faceIdx} (mirror={hasMirror})");
        }
    }

    static void UpdateBoxMatches(
        PlateStructureRivetEditor rivetEditor,
        PlateStructureEditor editor,
        Camera cam,
        Vector2 start,
        Vector2 current)
    {
        boxPrimaryScreen.Clear();
        boxMirrorScreen.Clear();
        boxDeleteDescending.Clear();

        var map = rivetEditor.RivetLayer?.Map;
        var nodes = map?.nodes;
        if (map == null || nodes == null || nodes.Count == 0) return;

        Matrix4x4 l2w = rivetEditor.RivetToWorldSpace;
        float near = cam.nearClipPlane * 1.001f;
        var projected = new List<RivetAssistMath.ScreenRivet>(nodes.Count);
        var localNormals = new List<N3>(nodes.Count);
        var screenByIndex = new Dictionary<int, Vector2>(nodes.Count);
        var mesh = rivetEditor.Mesh;

        for (int i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            if (n == null) continue;
            bool isDel = (n.flags & RivetFlags.Delete) != 0;
            bool isAuto = (n.flags & RivetFlags.Auto) != 0;
            Vector3 local = map.GetNodePosition(i);
            Vector3 screen = cam.WorldToScreenPoint(l2w.MultiplyPoint3x4(local));
            projected.Add(new RivetAssistMath.ScreenRivet(i, ToNum(screen), ToNum(local), isDel, isAuto));
            N3 fn = (mesh != null && n.face != null) ? ReadFaceNormal(mesh, n.face.index, out _) : N3.Zero;
            localNormals.Add(fn);
            if (screen.z > near && float.IsFinite(screen.x) && float.IsFinite(screen.y))
                screenByIndex[i] = new Vector2(screen.x, screen.y);
        }

        N3 localCamPos = ToNum(rivetEditor.WorldToRivetSpace.MultiplyPoint3x4(cam.transform.position));
        var inside = RivetAssistMath.CollectIndicesInBox(
            projected, start.x, start.y, current.x, current.y, near,
            frontOnly: boxFrontOnly, localNormals: localNormals, localCameraPos: localCamPos);
        bool mirror = editor.meshEditor.Symmetry && Plugin.MirrorRivets?.Value != false;
        var (allDesc, mirrorOnly) = RivetAssistMath.ExpandWithMirrorPartners(inside, projected, mirror);

        boxDeleteDescending.AddRange(allDesc);
        foreach (int idx in inside)
            if (screenByIndex.TryGetValue(idx, out var sp)) boxPrimaryScreen.Add(sp);
        foreach (int idx in mirrorOnly)
            if (screenByIndex.TryGetValue(idx, out var sp)) boxMirrorScreen.Add(sp);
    }

    static void CommitBoxDelete(PlateStructureRivetEditor rivetEditor, PlateStructure structure, List<int> indicesDescending)
    {
        var layer = rivetEditor.RivetLayer;
        var design = DesignEditor.Instance;
        if (layer?.Map == null || design == null || indicesDescending.Count == 0) return;

        var before = new RivetMap(layer.Map);
        var after = new RivetMap(layer.Map);
        int deleted = 0;
        for (int i = 0; i < indicesDescending.Count; i++)
        {
            int idx = indicesDescending[i];
            if (idx < 0 || after.nodes == null || idx >= after.nodes.Count) continue;
            var node = after.nodes[idx];
            if (node == null || (node.flags & RivetFlags.Delete) != 0) continue;
            after.MarkForDelete(node);
            deleted++;
        }
        if (deleted == 0) return;
        after.DeleteMarked();
        after.ClearActiveNode();
        after.Reindex();

        bool ok = design.Undoable(
            $"Delete {deleted} rivet{(deleted == 1 ? "" : "s")}",
            apply: () =>
            {
                layer.Map = new RivetMap(after);
                layer.MarkModified();
                structure.RequestMeshRefresh();
            },
            undo: () =>
            {
                layer.Map = new RivetMap(before);
                layer.MarkModified();
                structure.RequestMeshRefresh();
            });

        if (ok) design.Say($"Deleted {deleted} rivet{(deleted == 1 ? "" : "s")}. Ctrl+Z undoes.", 4);
    }

    static void CommitBoxRestyle(PlateStructureRivetEditor rivetEditor, PlateStructure structure, List<int> indices, byte profile)
    {
        var layer = rivetEditor.RivetLayer;
        var design = DesignEditor.Instance;
        if (layer?.Map == null || design == null || indices.Count == 0) return;

        var before = new RivetMap(layer.Map);
        var after = new RivetMap(layer.Map);
        if (after.profiles == null || after.profiles.Length <= profile)
            after.SetProfileCount(Math.Min(8, profile + 1));

        int restyled = 0;
        for (int i = 0; i < indices.Count; i++)
        {
            int idx = indices[i];
            if (idx < 0 || after.nodes == null || idx >= after.nodes.Count) continue;
            var node = after.nodes[idx];
            if (node == null || (node.flags & RivetFlags.Delete) != 0) continue;
            node.profile = profile;
            restyled++;
        }
        if (restyled == 0) return;
        after.Modified = true;

        bool ok = design.Undoable(
            $"Restyle {restyled} rivets -> Profile #{profile + 1}",
            apply: () =>
            {
                layer.Map = new RivetMap(after);
                layer.MarkModified();
                structure.RequestMeshRefresh();
                rivetEditor.RequiresRedraw = true;
            },
            undo: () =>
            {
                layer.Map = new RivetMap(before);
                layer.MarkModified();
                structure.RequestMeshRefresh();
                rivetEditor.RequiresRedraw = true;
            });

        if (ok) design.Say($"Restyled {restyled} rivet{(restyled == 1 ? "" : "s")} to Profile #{profile + 1}. Ctrl+Z undoes.", 4);
    }

    internal static void Draw()
    {
        if (Event.current?.type != EventType.Repaint) return;
        if (DrawingSheet.Capturing || PhotoShot.Capturing) return;

        if (showStudioPill && !RivetStudioSession.Active)
            DrawStudioLauncherPill();

        if (BoxDeleteActive)
        {
            DrawBoxDeleteOverlay();
            return;
        }

        if (Plugin.RivetPreview?.Value == false) return;
        if (snapshot is not { } s || Time.frameCount - s.Frame > 2) return;
        if (EditorModal.BlocksInput || Ui.PointerOverGameUi()) return;
        if (Camera.main is not { } cam) return;

        var activeColor = new Color(0.2f, 0.95f, 1f, 0.9f);
        var mirrorColor = new Color(1f, 0.78f, 0.25f, 0.75f);

        if (s.HasLine)
        {
            GeometryPreview.DrawWire(
                cam,
                new[] { ToUnity(s.Start), ToUnity(s.End) },
                new[] { new[] { 0, 1 } },
                s.LocalToWorld,
                activeColor);
        }
        DrawDots(cam, s.LocalToWorld, s.Dots, activeColor);

        if (s.HasMirror)
        {
            if (s.HasLine)
            {
                GeometryPreview.DrawWire(
                    cam,
                    new[] { ToUnity(s.MirrorStart), ToUnity(s.MirrorEnd) },
                    new[] { new[] { 0, 1 } },
                    s.LocalToWorld,
                    mirrorColor);
            }
            if (s.MirrorDots != null) DrawDots(cam, s.LocalToWorld, s.MirrorDots, mirrorColor);
        }

        bool snapEnabled = Plugin.RivetSnap?.Value != false;
        bool altHeld = Keyboard.current?.altKey.isPressed == true;
        string snapSuffix = snapEnabled
            ? (altHeld ? " · Free (Alt)" : (s.SnapTag.Length > 0 ? $" · {s.SnapTag} (Alt: free)" : ""))
            : "";

        string text = s.HasLine
            ? $"{s.LengthMm:0} mm · {s.Dots.Count} rivet{(s.Dots.Count == 1 ? "" : "s")}{snapSuffix}"
            : s.IsAddHover
                ? $"Add rivet{snapSuffix}"
                : $"Rivet{snapSuffix}";

        Vector2 anchor;
        if (Mouse.current != null)
        {
            var mp = Mouse.current.position.ReadValue();
            anchor = new Vector2(mp.x, Screen.height - mp.y);
        }
        else
        {
            var proj = cam.WorldToScreenPoint(s.LocalToWorld.MultiplyPoint3x4(ToUnity(s.End)));
            if (proj.z <= cam.nearClipPlane) return;
            anchor = new Vector2(proj.x, Screen.height - proj.y);
        }

        DrawCursorBadge(anchor, text);
    }

    static void DrawBoxDeleteOverlay()
    {
        Vector2 anchor = Mouse.current is { } m
            ? new Vector2(m.position.ReadValue().x, Screen.height - m.position.ReadValue().y)
            : new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);

        if (boxState == BoxState.Dragging && boxStart is { } bs)
        {
            float minX = MathF.Min(bs.x, boxCurrent.x);
            float maxX = MathF.Max(bs.x, boxCurrent.x);
            float minY = MathF.Min(bs.y, boxCurrent.y);
            float maxY = MathF.Max(bs.y, boxCurrent.y);

            var guiRect = new Rect(minX, Screen.height - maxY, MathF.Max(1f, maxX - minX), MathF.Max(1f, maxY - minY));
            if (SprocketGlTheme.EnsureMaterial())
            {
                GL.PushMatrix();
                try
                {
                    GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                    if (SprocketGlTheme.BeginGlPass())
                        SprocketGlTheme.DrawQuad(guiRect, new Color(0.92f, 0.25f, 0.22f, 0.22f));
                }
                finally { GL.PopMatrix(); }
            }

            var bl = new Vector2(minX, minY);
            var br = new Vector2(maxX, minY);
            var tr = new Vector2(maxX, maxY);
            var tl = new Vector2(minX, maxY);
            GeometryPreview.DrawScreenLines(
                new[] { bl, br, br, tr, tr, tl, tl, bl },
                new Color(1f, 0.25f, 0.25f, 0.95f),
                2);

            DrawScreenDiamonds(boxPrimaryScreen, new Color(1f, 0.25f, 0.25f, 0.95f), 5f);
            DrawScreenDiamonds(boxMirrorScreen, new Color(1f, 0.65f, 0.2f, 0.9f), 5f);

            int total = boxDeleteDescending.Count;
            string modeTag = boxFrontOnly ? "Front Only" : "Through All";
            DrawCursorBadge(anchor, total > 0
                ? $"Delete {total} rivet{(total == 1 ? "" : "s")} ({modeTag}) · Z: toggle · 1–8: Restyle"
                : $"0 rivets in box ({modeTag}) · Z: toggle");
        }
        else
        {
            string modeTag = boxFrontOnly ? "Front Only" : "Through All";
            DrawCursorBadge(anchor, $"Drag box to delete/restyle rivets ({modeTag}) · Z: toggle · Esc: cancel");
        }
    }

    static void DrawStudioLauncherPill()
    {
        pillBtnStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, normal = { textColor = SprocketGlTheme.Amber } };
        Vector2 mp = Mouse.current is { } m
            ? new Vector2(m.position.ReadValue().x, Screen.height - m.position.ReadValue().y)
            : new Vector2(-1000f, -1000f);
        bool hov = studioPillRect.Contains(mp);
        if (SprocketGlTheme.EnsureMaterial())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(studioPillRect, hov ? SprocketGlTheme.Hover : SprocketGlTheme.Back);
                    SprocketGlTheme.DrawRectOutline(studioPillRect, SprocketGlTheme.Amber);
                }
            }
            finally { GL.PopMatrix(); }
        }
        SprocketGlTheme.WithCleanGuiColor(() => GUI.Label(studioPillRect, "Rivet Studio 2.0", pillBtnStyle));
    }

    static void DrawCursorBadge(Vector2 anchor, string text)
    {
        badgeStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 12, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, normal = { textColor = SprocketGlTheme.Ink } };
        float width = Math.Clamp(text.Length * 7.6f + 22f, 110f, 380f);
        float x = Math.Clamp(anchor.x + 16f, 6f, Math.Max(6f, Screen.width - width - 6f));
        float y = Math.Clamp(anchor.y + 14f, 6f, Math.Max(6f, Screen.height - 32f));
        var rect = new Rect(x, y, width, 24f);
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
                    SprocketGlTheme.DrawRectOutline(rect, SprocketGlTheme.Edge);
                }
            }
            finally { GL.PopMatrix(); }
        }
        SprocketGlTheme.WithCleanGuiColor(() => GUI.Label(rect, text, badgeStyle));
    }

    static void DrawDots(Camera cam, Matrix4x4 localToWorld, IReadOnlyList<N3> dots, Color tint)
    {
        if (dots.Count == 0) return;
        var screen = new List<Vector2>(dots.Count);
        float near = cam.nearClipPlane * 1.001f;
        for (int i = 0; i < dots.Count; i++)
        {
            var p = cam.WorldToScreenPoint(localToWorld.MultiplyPoint3x4(ToUnity(dots[i])));
            if (p.z <= near || !float.IsFinite(p.x) || !float.IsFinite(p.y)) continue;
            screen.Add(new Vector2(p.x, p.y));
        }
        DrawScreenDiamonds(screen, tint, 4f);
    }

    static void DrawScreenDiamonds(IReadOnlyList<Vector2> screenPoints, Color tint, float r)
    {
        if (screenPoints.Count == 0) return;
        var lines = new List<Vector2>(screenPoints.Count * 8);
        for (int i = 0; i < screenPoints.Count; i++)
        {
            var p = screenPoints[i];
            var top = new Vector2(p.x, p.y + r);
            var right = new Vector2(p.x + r, p.y);
            var bottom = new Vector2(p.x, p.y - r);
            var left = new Vector2(p.x - r, p.y);
            lines.Add(top); lines.Add(right);
            lines.Add(right); lines.Add(bottom);
            lines.Add(bottom); lines.Add(left);
            lines.Add(left); lines.Add(top);
        }
        if (lines.Count >= 2) GeometryPreview.DrawScreenLines(lines, tint, 2);
    }

    static void ReadProfile(RivetMap map, byte profileIndex, out float spacing, out float padding)
    {
        spacing = 0.05f;
        padding = 0.01f;
        try
        {
            var prof = map.GetProfile(profileIndex);
            if (float.IsFinite(prof.spacing) && prof.spacing > 1e-4f) spacing = prof.spacing;
            if (float.IsFinite(prof.padding) && prof.padding >= 0f) padding = prof.padding;
        }
        catch { /* fallback defaults */ }
    }

    static N3 ReadFaceNormal(EditMesh mesh, int faceIdx, out N3[] corners)
    {
        corners = Array.Empty<N3>();
        if (faceIdx < 0 || faceIdx >= mesh.faces.Count) return N3.Zero;
        var face = mesh.faces[faceIdx];
        if (face == null) return N3.Zero;
        corners = HoleQuality.Corners(face);
        var n = ToNum(face.normal);
        if (n.LengthSquared() >= 1e-10f) return N3.Normalize(n);
        if (corners.Length >= 3)
        {
            var computed = HoleRing.Normal(corners);
            if (computed.LengthSquared() >= 1e-10f) return N3.Normalize(computed);
        }
        return N3.Zero;
    }

    static List<N3> ReadFaceRivets(RivetMap map, int faceIdx, int excludeA, int excludeB)
    {
        var list = new List<N3>();
        var nodes = map.nodes;
        if (nodes == null) return list;
        for (int i = 0; i < nodes.Count; i++)
        {
            if (i == excludeA || i == excludeB) continue;
            var n = nodes[i];
            if (n == null || (n.flags & RivetFlags.Delete) != 0) continue;
            if (faceIdx >= 0 && n.face != null && n.face.index != faceIdx) continue;
            list.Add(ToNum(map.GetNodePosition(i)));
        }
        return list;
    }

    static List<N3> ReadFaceCentroids(EditMesh mesh)
    {
        var list = new List<N3>(mesh.faces.Count);
        for (int i = 0; i < mesh.faces.Count; i++)
        {
            var corners = HoleQuality.Corners(mesh.faces[i]);
            var c = corners.Length > 0 ? corners.Aggregate(N3.Zero, (a, p) => a + p) / corners.Length : N3.Zero;
            list.Add(c);
        }
        return list;
    }

    static Matrix4x4 StructureToWorld(PlateStructure structure)
    {
        var o = structure.StructureToWorldSpace(Vector3.zero);
        var x = structure.StructureToWorldSpace(Vector3.right) - o;
        var y = structure.StructureToWorldSpace(Vector3.up) - o;
        var z = structure.StructureToWorldSpace(Vector3.forward) - o;
        return new Matrix4x4(
            new Vector4(x.x, x.y, x.z, 0),
            new Vector4(y.x, y.y, y.z, 0),
            new Vector4(z.x, z.y, z.z, 0),
            new Vector4(o.x, o.y, o.z, 1));
    }

    static N3 ToNum(Vector3 v) => new(v.x, v.y, v.z);
    static Vector3 ToUnity(N3 v) => new(v.X, v.Y, v.Z);
}
