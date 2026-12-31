using HarmonyLib;
using Sprocket.PlateMesh;
using Sprocket.VehicleDesigner;
using Sprocket.Vehicles;
using Sprocket.Vehicles.AssetManagement;
using Sprocket.Vehicles.Colliders;
using Sprocket.Vehicles.PlateStructures;
using UnityEngine;
using UnityEngine.InputSystem;
using VehicleDesigner.PaintJobs;

namespace SprocketQoL;

/// Paint Per Part 2.0 Floating Studio Palette & Interactive 3D Click/Sweep Brush (Alt+P).
/// Pure `SprocketGlTheme` GL rendering (including 8x8 vertex-shaded `GL.QUADS` 2D SV square + 6-segment rainbow Hue bar)
/// + `GUI.Label` + `Keyboard.current` `PartPaintMath.InlineTextBuffer` — zero stripped Unity 6 IMGUI calls,
/// zero raw `GUI.Box`, and zero vehicle mutations or `Undoable` commits inside `OnGUI()`.
[HarmonyPatch]
internal static class PartPaintStudio
{
    static readonly string[] ScopeNames = { "Sweep", "Same Type", "Branch", "Bucket" };

    enum SliderId { None = 0, Roughness = 1, Metallic = 2, Saturation = 3, Condition = 4, Grime = 5, CamoScale = 6 }
    enum TextTarget { None = 0, PresetName = 1, HexColor = 2 }

    // Window & mode state
    static bool isOpen;
    static bool brushActive;
    static bool collapsed;
    static int selectedSlot; // 0 = Vehicle paint, PartPaint.First..PartPaint.Last = User 1..9
    static PartPaintMath.PaintFillScope scope = PartPaintMath.PaintFillScope.SingleOrSweep;
    static bool mirrorOn = true;

    // Draggable window position
    static Vector2 winPos = new(-1f, -1f);
    static bool draggingHeader;
    static Vector2 headerDragOffset;

    // Hover & 3D brush stroke state (executed strictly in Tick())
    static VehicleObject? nativeHoveredPart;
    static int nativeHoverFrame = -10;
    static int hoveredPartVuid = -1;
    static string hoveredPartName = "";
    static List<int> previewTargetVuids = new();
    static bool strokeActive;
    static readonly Dictionary<int, int> strokeBefore = new();
    static readonly Dictionary<int, int> strokeAfter = new();
    static int strokeSlot;

    // 3D owner highlight (3s flash or toggle)
    static bool highlightPinned;
    static float highlightFlashUntil;
    static int highlightSlot = -1;

    // Pure-GL HSV picker state (cached H/S/V so hue stays stable at S=0 or V=0)
    static float pickerH, pickerS, pickerV;
    static int pickerSyncedSlot = -1;
    static bool draggingSV, draggingHue;
    static PartPaint.PaintSnapshot? dragStartSnap;
    static string dragUndoLabel = "";

    // Slider scrub state
    static SliderId scrubbingSlider = SliderId.None;
    static float scrubStartX, scrubStartVal;

    // Inline text editing (Preset Name or #RRGGBB)
    static TextTarget editingText = TextTarget.None;
    static readonly PartPaintMath.InlineTextBuffer textBuf = new(24);
    static float backspaceNextAt;

    // Cross-vehicle saved swatches
    static List<PartPaintMath.TankMaterialStyle>? savedSwatches;
    static string SwatchPath => Path.Combine(WorkshopStorage.Root, "SprocketQoL", "PaintSwatches.json");

    // Hit-test rects rebuilt purely during EventType.Repaint and dispatched strictly in Tick()
    readonly record struct HitButton(Rect Rect, Action? OnLeft, Action? OnRight = null);
    readonly record struct SliderHit(SliderId Id, string Label, Rect Field, Rect Minus, Rect Plus, Rect Bar, float Min, float Max, Func<PaintJob, float> Get, Action<PaintJob, float> Set);
    static readonly List<HitButton> hitButtons = new();
    static readonly List<SliderHit> hitSliders = new();
    static Rect hitHeaderRect, hitSvRect, hitHueRect;
    static SliderHit activeSliderHit;

    static (Dictionary<int, int> Before, Dictionary<int, int> After, string Label, int ReadyFrame, int Retries)? pendingStrokeUndo;
    static Vector2? rmbPressedAt;
    static float rmbPressedTime;

    static GUIStyle? titleStyle, labelStyle, valueStyle, btnStyle, chipStyle, dimStyle, badgeStyle;

    internal static bool IsOpen => isOpen;
    internal static bool BrushActive => isOpen && brushActive;
    internal static bool PointerOver { get; private set; }
    internal static bool BlocksHotkeys => isOpen && editingText != TextTarget.None;
    internal static bool SuppressSelect => BrushActive && !PointerOver && !Ui.PointerOverGameUi();

    // Cached non-plate renderers for zero-allocation bounds fallback on wheels/tracks/cannons/hatches/stowage
    static readonly List<(VehicleObject Part, Renderer Rend)> nonPlateRenderers = new();
    static int rendererCacheSession = -1;
    static int rendererCachePartCount = -1;
    static float rendererCacheAt;

    internal static string ActiveBrushLabel
    {
        get
        {
            if (selectedSlot == 0) return "Vehicle paint";
            var p = PartPaint.ActivePainter();
            return p != null ? PartPaint.GetPresetLabel(p, selectedSlot) : $"Preset {selectedSlot - PartPaint.First + 1}";
        }
    }

    // Track native VehicleComponentHoverer candidate for effortless hover on non-plate parts (wheels, tracks, props)
    [HarmonyPrefix, HarmonyPatch(typeof(VehicleComponentHoverer), nameof(VehicleComponentHoverer.SetHoverCandidate))]
    static void CaptureHoverCandidate(IVehicleCollider item)
    {
        if (!isOpen || item == null) return;
        try
        {
            var vo = item.Owner?.VehicleObject
                ?? item.AssociatedComponent?.VehicleObject
                ?? item.Transform?.GetComponentInParent<VehicleObject>();
            if (vo != null)
            {
                nativeHoveredPart = vo;
                nativeHoverFrame = Time.frameCount;
            }
        }
        catch { }
    }

    internal static void Toggle()
    {
        if (isOpen) Close();
        else Open();
    }

    internal static void Open()
    {
        if (DesignEditor.Instance?.IsReady != true) return;
        isOpen = true;
        brushActive = true;
        collapsed = false;
        editingText = TextTarget.None;
        EnsureSwatchesLoaded();
        // Default to first active preset if any, otherwise Vehicle paint
        if (selectedSlot == 0 && PartPaint.ActivePainter() is { } p)
        {
            var owners = PartPaint.OwnersOf(p);
            int firstUsed = owners.Values.Where(s => s >= PartPaint.First && s <= PartPaint.Last).DefaultIfEmpty(0).Min();
            if (firstUsed >= PartPaint.First) selectedSlot = firstUsed;
        }
        SyncPickerFromJob(force: true);
    }

    internal static void OpenForSlot(int slot)
    {
        Open();
        selectedSlot = (slot >= PartPaint.First && slot <= PartPaint.Last) ? slot : 0;
        SyncPickerFromJob(force: true);
    }

    internal static void ExitBrush()
    {
        CommitStrokeIfActive();
        brushActive = false;
        hoveredPartVuid = -1;
        previewTargetVuids.Clear();
    }

    internal static void Close()
    {
        CommitStrokeIfActive();
        CommitActiveJobDrag();
        isOpen = false;
        brushActive = false;
        draggingHeader = false;
        draggingSV = false;
        draggingHue = false;
        scrubbingSlider = SliderId.None;
        editingText = TextTarget.None;
        highlightPinned = false;
        highlightFlashUntil = 0f;
        hoveredPartVuid = -1;
        previewTargetVuids.Clear();
        ClearHitRects();
        pendingStrokeUndo = null;
        rmbPressedAt = null;
        nonPlateRenderers.Clear();
        rendererCacheSession = -1;
        rendererCachePartCount = -1;
        PointerOver = false;
    }

    static void ClearHitRects()
    {
        hitButtons.Clear();
        hitSliders.Clear();
        hitHeaderRect = default;
        hitSvRect = default;
        hitHueRect = default;
    }

    internal static void LeftEditor()
    {
        Close();
        nativeHoveredPart = null;
        pickerSyncedSlot = -1;
    }

    static void EnsureSwatchesLoaded()
    {
        savedSwatches ??= PartPaintMath.PaintSwatchStore.Load(SwatchPath);
    }

    static PartPaint.PaintSnapshot SnapshotOf(PaintJob j) =>
        new(j.TintR, j.TintG, j.TintB, j.Saturation, j.Roughness, j.Metallic, j.Condition, j.Grime, j.Scale, j.ColourMapUri ?? "");

    static void SyncPickerFromJob(bool force = false)
    {
        if (selectedSlot < PartPaint.First || selectedSlot > PartPaint.Last) { pickerSyncedSlot = -1; return; }
        if (!force && pickerSyncedSlot == selectedSlot) return;
        if (PartPaint.ActivePainter() is not { } p || PartPaint.GetJob(p, selectedSlot) is not { } job) return;
        Color.RGBToHSV(new Color(Math.Clamp(job.TintR, 0f, 1f), Math.Clamp(job.TintG, 0f, 1f), Math.Clamp(job.TintB, 0f, 1f)), out float h, out float s, out float v);
        if (s > 0.005f) pickerH = h;
        pickerS = s;
        pickerV = v;
        pickerSyncedSlot = selectedSlot;
    }

    // ---------- Tick() (All Vehicle Mutations & Brush Input Execute Strictly Here) ----------

    internal static void Tick()
    {
        PointerOver = false;
        var editor = DesignEditor.Instance;
        if (!isOpen || editor?.IsReady != true || PhotoShot.Capturing || DrawingSheet.Capturing)
        {
            if (strokeActive) CommitStrokeIfActive();
            if (isOpen && editor?.IsReady != true) Close();
            return;
        }

        // 1. Commit deferred brush stroke undo once Sprocket's OperationController is idle
        if (pendingStrokeUndo is { } su && Time.frameCount >= su.ReadyFrame && !editor.IsBusy && Mouse.current?.leftButton.isPressed != true)
        {
            if (PartPaint.ActivePainter() is { } sp)
            {
                try
                {
                    PartPaint.RegisterStrokeUndo(sp, su.Before, su.After, su.Label);
                    Hotkeys.Current?.RequestRedraw();
                    pendingStrokeUndo = null;
                }
                catch (Exception) when (su.Retries > 0)
                {
                    pendingStrokeUndo = (su.Before, su.After, su.Label, Time.frameCount + 2, su.Retries - 1);
                }
                catch
                {
                    pendingStrokeUndo = null;
                }
            }
            else pendingStrokeUndo = null;
        }

        // 2. Keyboard input (Inline text editing OR Esc layered exit)
        var kb = Keyboard.current;
        if (kb != null)
        {
            if (editingText != TextTarget.None)
            {
                PollInlineTextInput(kb);
                return;
            }
            if (kb.escapeKey.wasPressedThisFrame)
            {
                if (brushActive)
                {
                    ExitBrush();
                    editor.Say("Paint Brush off (Studio still open — press Esc again to close).", 3);
                }
                else Close();
                return;
            }
        }

        // 3. Handle Studio window clicks, drags, and scroll strictly in Tick() (zero OnGUI mutations!)
        var mouse = Mouse.current;
        if (mouse == null) return;
        var mp = mouse.position.ReadValue();
        var guiPos = new Vector2(mp.x, Screen.height - mp.y);
        bool overWin = CurrentWindowRect().Contains(guiPos) || draggingHeader || draggingSV || draggingHue || scrubbingSlider != SliderId.None;
        if (overWin)
        {
            PointerOver = true;
            InputShield.Claim();
            hoveredPartVuid = -1;
            previewTargetVuids.Clear();
            if (strokeActive && !mouse.leftButton.isPressed) CommitStrokeIfActive();
            HandleWindowInputInTick(mouse, kb, guiPos);
            return;
        }

        // 5. Interactive 3D Paint Brush & Alt+Click Eyedropper
        if (!brushActive)
        {
            hoveredPartVuid = -1;
            previewTargetVuids.Clear();
            return;
        }

        if (EditorModal.BlocksInput || ObjTransfer.BlocksInput || StatusPills.PointerOver || Ui.PointerOverGameUi())
        {
            hoveredPartVuid = -1;
            previewTargetVuids.Clear();
            if (strokeActive && !mouse.leftButton.isPressed) CommitStrokeIfActive();
            return;
        }

        // Resolve hovered 3D part across PlateStructures + Physics colliders + VehicleComponentHoverer
        var p = PartPaint.ActivePainter();
        if (p == null) return;
        var hidden = IsolateView.HiddenVuids();
        var hoveredObj = RaycastHoveredPart(editor, mp, hidden);
        if (hoveredObj == null)
        {
            hoveredPartVuid = -1;
            hoveredPartName = "";
            previewTargetVuids.Clear();
            if (strokeActive && !mouse.leftButton.isPressed) CommitStrokeIfActive();
            return;
        }

        int vuid = (int)hoveredObj.VUID;
        hoveredPartVuid = vuid;
        hoveredPartName = hoveredObj.name ?? $"Part #{vuid}";

        bool shiftHeld = kb?.shiftKey.isPressed == true;
        bool altHeld = kb?.altKey.isPressed == true;
        bool ctrlHeld = kb?.ctrlKey.isPressed == true;
        var effScope = shiftHeld ? PartPaintMath.PaintFillScope.SamePartType : scope;

        var owners = PartPaint.OwnersOf(p);
        var nodes = BuildPartNodes(editor, owners, hidden);
        previewTargetVuids = PartPaintMath.ResolveFillTargets(nodes, vuid, effScope, mirrorOn, ctrlHeld);

        // Track RMB press/release so quick right-clicks paint/pick while RMB drags still orbit the camera freely
        bool rmbClick = false;
        if (mouse.rightButton.wasPressedThisFrame) { rmbPressedAt = mp; rmbPressedTime = Time.unscaledTime; }
        if (rmbPressedAt is { } rFrom && mouse.rightButton.wasReleasedThisFrame)
        {
            rmbPressedAt = null;
            rmbClick = (mp - rFrom).magnitude < 6f && Time.unscaledTime - rmbPressedTime < 0.35f;
        }
        else if (!mouse.rightButton.isPressed) rmbPressedAt = null;

        // Alt+RMB (or Alt+LMB) Eyedropper
        if (altHeld && (rmbClick || mouse.leftButton.wasPressedThisFrame))
        {
            int pickedSlot = owners.GetValueOrDefault(vuid, 0);
            selectedSlot = pickedSlot;
            SyncPickerFromJob(force: true);
            editor.Say($"Picked {ActiveBrushLabel} from {hoveredPartName}.", 3);
            return;
        }

        // RMB Quick-Click Paint (matches Sprocket's native RMB part-select feel without blocking RMB camera orbit)
        if (!altHeld && rmbClick)
        {
            strokeActive = true;
            strokeBefore.Clear();
            strokeAfter.Clear();
            strokeSlot = selectedSlot;
            ApplyStrokeToTargets(p, owners, previewTargetVuids);
            CommitStrokeIfActive();
            return;
        }

        // LMB Click / Hold-Drag Sweep Painting
        if (!altHeld && mouse.leftButton.wasPressedThisFrame)
        {
            strokeActive = true;
            strokeBefore.Clear();
            strokeAfter.Clear();
            strokeSlot = selectedSlot;
            ApplyStrokeToTargets(p, owners, previewTargetVuids);
        }
        else if (strokeActive && mouse.leftButton.isPressed)
        {
            ApplyStrokeToTargets(p, owners, previewTargetVuids);
        }
        else if (strokeActive && !mouse.leftButton.isPressed)
        {
            CommitStrokeIfActive();
        }
    }

    static void ApplyStrokeToTargets(VehicleMaterialPainter p, Dictionary<int, int> owners, List<int> targets)
    {
        if (targets.Count == 0) return;
        Dictionary<int, int>? delta = null;
        for (int i = 0; i < targets.Count; i++)
        {
            int id = targets[i];
            if (strokeAfter.ContainsKey(id)) continue;
            int prev = owners.GetValueOrDefault(id, 0);
            if (prev == strokeSlot) continue;
            strokeBefore[id] = prev;
            strokeAfter[id] = strokeSlot;
            delta ??= new();
            delta[id] = strokeSlot;
        }
        if (delta != null && delta.Count > 0)
            PartPaint.SetSlotsImmediate(p, delta);
    }

    static void CommitStrokeIfActive()
    {
        if (!strokeActive) return;
        strokeActive = false;
        if (strokeAfter.Count > 0 && PartPaint.ActivePainter() is { } p)
        {
            string lbl = strokeSlot == 0 ? "Paint brush: Vehicle paint" : $"Paint brush: {PartPaint.GetPresetLabel(p, strokeSlot)}";
            // Defer Undoable registration by 1 frame so Sprocket's own LMB operation has finished (avoids InvalidOperationException).
            pendingStrokeUndo = (new Dictionary<int, int>(strokeBefore), new Dictionary<int, int>(strokeAfter), lbl, Time.frameCount + 1, 20);
        }
        strokeBefore.Clear();
        strokeAfter.Clear();
    }

    static void HandleWindowInputInTick(Mouse mouse, Keyboard? kb, Vector2 guiPos)
    {
        var painter = PartPaint.ActivePainter();
        var job = (painter != null && selectedSlot >= PartPaint.First && selectedSlot <= PartPaint.Last)
            ? PartPaint.GetJob(painter, selectedSlot)
            : null;

        // Active drags (header / SV / Hue / slider scrub)
        if (draggingHeader)
        {
            if (mouse.leftButton.isPressed) winPos = guiPos - headerDragOffset;
            else draggingHeader = false;
            return;
        }
        if (draggingSV || draggingHue)
        {
            if (mouse.leftButton.isPressed && painter != null && job != null)
            {
                ApplyHsvInTick(painter, job, hitSvRect, hitHueRect, guiPos, isSv: draggingSV);
            }
            else
            {
                draggingSV = false;
                draggingHue = false;
                CommitActiveJobDrag();
            }
            return;
        }
        if (scrubbingSlider != SliderId.None)
        {
            if (mouse.leftButton.isPressed && painter != null && job != null)
            {
                float dx = guiPos.x - scrubStartX;
                float next = Math.Clamp(
                    MathF.Round(scrubStartVal + (dx / Math.Max(60f, activeSliderHit.Bar.width)) * (activeSliderHit.Max - activeSliderHit.Min)),
                    activeSliderHit.Min, activeSliderHit.Max);
                activeSliderHit.Set(job, next);
                PartPaint.RepaintSlot(painter, selectedSlot);
            }
            else
            {
                scrubbingSlider = SliderId.None;
                CommitActiveJobDrag();
            }
            return;
        }

        // Scroll wheel over material sliders
        float scrollY = mouse.scroll.ReadValue().y;
        if (MathF.Abs(scrollY) > 0.01f && painter != null && job != null)
        {
            float step = kb?.shiftKey.isPressed == true ? 1f : 5f;
            for (int i = 0; i < hitSliders.Count; i++)
            {
                var sh = hitSliders[i];
                if (!sh.Field.Contains(guiPos)) continue;
                float cur = sh.Get(job);
                float next = Math.Clamp(cur + (scrollY > 0f ? step : -step), sh.Min, sh.Max);
                var bef = SnapshotOf(job);
                sh.Set(job, next);
                var aft = SnapshotOf(job);
                PartPaint.ApplyJobChangeUndoable(painter, selectedSlot, sh.Label, bef, aft);
                return;
            }
        }

        // LMB click dispatch
        if (mouse.leftButton.wasPressedThisFrame)
        {
            for (int i = 0; i < hitButtons.Count; i++)
            {
                if (hitButtons[i].OnLeft != null && hitButtons[i].Rect.Contains(guiPos))
                {
                    try { hitButtons[i].OnLeft!(); }
                    catch (Exception ex) { Plugin.ModLog.LogWarning("PartPaintStudio click: " + ex.Message); }
                    return;
                }
            }

            if (painter != null && job != null)
            {
                if (hitSvRect.width > 0f && hitSvRect.Contains(guiPos))
                {
                    editingText = TextTarget.None;
                    draggingSV = true;
                    dragStartSnap = SnapshotOf(job);
                    dragUndoLabel = "Pick colour";
                    ApplyHsvInTick(painter, job, hitSvRect, hitHueRect, guiPos, isSv: true);
                    return;
                }
                if (hitHueRect.width > 0f && hitHueRect.Contains(guiPos))
                {
                    editingText = TextTarget.None;
                    draggingHue = true;
                    dragStartSnap = SnapshotOf(job);
                    dragUndoLabel = "Pick hue";
                    ApplyHsvInTick(painter, job, hitSvRect, hitHueRect, guiPos, isSv: false);
                    return;
                }

                float step = kb?.shiftKey.isPressed == true ? 1f : 5f;
                for (int i = 0; i < hitSliders.Count; i++)
                {
                    var sh = hitSliders[i];
                    if (sh.Minus.Contains(guiPos) || sh.Plus.Contains(guiPos))
                    {
                        float cur = sh.Get(job);
                        float next = Math.Clamp(cur + (sh.Plus.Contains(guiPos) ? step : -step), sh.Min, sh.Max);
                        var bef = SnapshotOf(job);
                        sh.Set(job, next);
                        var aft = SnapshotOf(job);
                        PartPaint.ApplyJobChangeUndoable(painter, selectedSlot, sh.Label, bef, aft);
                        return;
                    }
                    if (sh.Bar.Contains(guiPos))
                    {
                        editingText = TextTarget.None;
                        scrubbingSlider = sh.Id;
                        activeSliderHit = sh;
                        scrubStartX = guiPos.x;
                        scrubStartVal = sh.Get(job);
                        dragStartSnap = SnapshotOf(job);
                        dragUndoLabel = sh.Label;
                        return;
                    }
                }
            }

            if (hitHeaderRect.width > 0f && hitHeaderRect.Contains(guiPos))
            {
                draggingHeader = true;
                headerDragOffset = guiPos - winPos;
                return;
            }
        }

        // RMB click dispatch (e.g. preset highlight, saved swatch delete)
        if (mouse.rightButton.wasPressedThisFrame)
        {
            for (int i = 0; i < hitButtons.Count; i++)
            {
                if (hitButtons[i].OnRight != null && hitButtons[i].Rect.Contains(guiPos))
                {
                    try { hitButtons[i].OnRight!(); }
                    catch (Exception ex) { Plugin.ModLog.LogWarning("PartPaintStudio rmb: " + ex.Message); }
                    return;
                }
            }
        }
    }

    static void CommitActiveJobDrag()
    {
        if (dragStartSnap == null || selectedSlot < PartPaint.First || selectedSlot > PartPaint.Last) { dragStartSnap = null; return; }
        var before = dragStartSnap;
        string lbl = string.IsNullOrEmpty(dragUndoLabel) ? "Paint adjustment" : dragUndoLabel;
        dragStartSnap = null;
        dragUndoLabel = "";
        if (PartPaint.ActivePainter() is { } p && PartPaint.GetJob(p, selectedSlot) is { } job)
        {
            var after = SnapshotOf(job);
            if (!after.Equals(before))
                PartPaint.ApplyJobChangeUndoable(p, selectedSlot, lbl, before, after);
        }
    }

    static List<PartPaintMath.PaintPartNode> BuildPartNodes(DesignEditor editor, Dictionary<int, int> owners, HashSet<int> hidden)
    {
        var all = editor.AllParts();
        var list = new List<PartPaintMath.PaintPartNode>();
        foreach (var part in all)
        {
            if (part == null) continue;
            int id = (int)part.VUID;
            var vt = part.GetComponent<VehicleTransform>();
            int parentId = vt?.Parent?.VehicleObject is { } pv ? (int)pv.VUID : -1;
            int mirrorId = vt?.Mirror?.VehicleObject is { } mv ? (int)mv.VUID : -1;
            list.Add(new PartPaintMath.PaintPartNode(id, parentId, mirrorId, part.GUID.ToString(), owners.GetValueOrDefault(id, 0), hidden.Contains(id)));
        }
        return list;
    }

    static VehicleObject? RaycastHoveredPart(DesignEditor editor, Vector2 mouseScreenUnity, HashSet<int> hidden)
    {
        if (Camera.main is not { } cam) return null;
        var ray = cam.ScreenPointToRay(new Vector3(mouseScreenUnity.x, mouseScreenUnity.y, 0f));

        VehicleObject? bestPart = null;
        float bestDist = float.MaxValue;

        // 1. Exact PlateStructure mesh raycast (works in Edges/Faces mode and Paint tab!)
        var allParts = new List<VehicleObject>();
        foreach (var part in editor.AllParts())
        {
            if (part == null) continue;
            allParts.Add(part);
            if (hidden.Contains((int)part.VUID)) continue;
            PlateStructure? ps = null;
            foreach (var c in DesignEditor.Each(part.Components))
                if (c?.TryCast<PlateStructure>() is { Mesh: { EditMesh: not null } } found) { ps = found; break; }
            if (ps == null) continue;

            var mesh = ps.Mesh.EditMesh;
            if (mesh.faces.Count == 0) continue;
            Vector3 o = ps.StructureToWorldSpace(Vector3.zero);
            Vector3 ex = ps.StructureToWorldSpace(Vector3.right) - o;
            Vector3 ey = ps.StructureToWorldSpace(Vector3.up) - o;
            Vector3 ez = ps.StructureToWorldSpace(Vector3.forward) - o;
            var ltw = new Matrix4x4(new(ex.x, ex.y, ex.z, 0), new(ey.x, ey.y, ey.z, 0), new(ez.x, ez.y, ez.z, 0), new(o.x, o.y, o.z, 1));
            if (MathF.Abs(ltw.determinant) < 1e-10f) continue;
            var wtl = ltw.inverse;
            Vector3 lo = wtl.MultiplyPoint3x4(ray.origin);
            Vector3 ldRaw = wtl.MultiplyVector(ray.direction);
            float ldMag = ldRaw.magnitude;
            if (!float.IsFinite(ldMag) || ldMag <= 1e-8f) continue;
            Vector3 ld = ldRaw / ldMag;
            if (MeshSampling.RaycastFaces(mesh, lo, ld, 500f, out MeshSampling.ElementHit hit, FaceMode.Both)
                && hit.index >= 0 && hit.index < mesh.faces.Count && float.IsFinite(hit.distance) && hit.distance >= 0f)
            {
                Vector3 localHit = lo + ld * hit.distance;
                Vector3 wh = ltw.MultiplyPoint3x4(localHit);
                float dist = Vector3.Distance(ray.origin, wh);
                if (dist < bestDist) { bestDist = dist; bestPart = part; }
            }
        }

        // 2. Physics.RaycastAll for wheels, tracks, cannons, hatches, and props with Unity colliders
        try
        {
            var hits = Physics.RaycastAll(ray, 500f);
            if (hits != null)
            {
                for (int i = 0; i < hits.Length; i++)
                {
                    var h = hits[i];
                    if (h.distance >= bestDist || h.collider == null) continue;
                    var vo = h.collider.GetComponentInParent<VehicleObject>();
                    if (vo == null || hidden.Contains((int)vo.VUID)) continue;
                    bestDist = h.distance;
                    bestPart = vo;
                }
            }
        }
        catch { }

        // 3. Native VehicleComponentHoverer (pixel-accurate IVehicleCollider hit on wheels, hatches, cannons, stowage)
        if (nativeHoveredPart != null && Time.frameCount - nativeHoverFrame <= 3 && !hidden.Contains((int)nativeHoveredPart.VUID))
        {
            if (bestPart == null)
            {
                bestPart = nativeHoveredPart;
            }
            else if (nativeHoveredPart != bestPart)
            {
                bool nativeIsPlate = false;
                foreach (var c in DesignEditor.Each(nativeHoveredPart.Components))
                    if (c?.TryCast<PlateStructure>() != null) { nativeIsPlate = true; break; }
                // Non-plate parts mounted on top of a hull/turret should win over the plate behind them
                if (!nativeIsPlate) bestPart = nativeHoveredPart;
            }
        }

        // 4. Cached Renderer.bounds fallback ONLY when exact mesh + Physics + VehicleComponentHoverer all missed
        // (never overrides an exact mesh/collider hit, so large bounding boxes like tracks can't steal clicks).
        if (bestPart == null)
        {
            if (rendererCacheSession != editor.Session || rendererCachePartCount != allParts.Count || Time.unscaledTime - rendererCacheAt > 0.5f)
            {
                nonPlateRenderers.Clear();
                foreach (var part in allParts)
                {
                    if (part == null) continue;
                    bool isPlate = false;
                    foreach (var c in DesignEditor.Each(part.Components))
                        if (c?.TryCast<PlateStructure>() != null) { isPlate = true; break; }
                    if (isPlate) continue;
                    var r = part.GetComponentInChildren<Renderer>();
                    if (r != null) nonPlateRenderers.Add((part, r));
                }
                rendererCacheSession = editor.Session;
                rendererCachePartCount = allParts.Count;
                rendererCacheAt = Time.unscaledTime;
            }
            float bestBoundsVol = float.MaxValue;
            for (int i = 0; i < nonPlateRenderers.Count; i++)
            {
                var (part, r) = nonPlateRenderers[i];
                if (part == null || r == null || !r.enabled || !r.gameObject.activeInHierarchy || hidden.Contains((int)part.VUID)) continue;
                var b = r.bounds;
                if (!b.IntersectRay(ray, out float bDist) || bDist < 0f) continue;
                float vol = b.size.x * b.size.y * b.size.z;
                if (bDist < bestDist - 0.05f || (MathF.Abs(bDist - bestDist) <= 0.05f && vol < bestBoundsVol))
                {
                    bestDist = bDist;
                    bestBoundsVol = vol;
                    bestPart = part;
                }
            }
        }

        return bestPart;
    }

    static readonly (Key Key, char Lo, char Hi)[] TextKeys =
    {
        (Key.A, 'a', 'A'), (Key.B, 'b', 'B'), (Key.C, 'c', 'C'), (Key.D, 'd', 'D'),
        (Key.E, 'e', 'E'), (Key.F, 'f', 'F'), (Key.G, 'g', 'G'), (Key.H, 'h', 'H'),
        (Key.I, 'i', 'I'), (Key.J, 'j', 'J'), (Key.K, 'k', 'K'), (Key.L, 'l', 'L'),
        (Key.M, 'm', 'M'), (Key.N, 'n', 'N'), (Key.O, 'o', 'O'), (Key.P, 'p', 'P'),
        (Key.Q, 'q', 'Q'), (Key.R, 'r', 'R'), (Key.S, 's', 'S'), (Key.T, 't', 'T'),
        (Key.U, 'u', 'U'), (Key.V, 'v', 'V'), (Key.W, 'w', 'W'), (Key.X, 'x', 'X'),
        (Key.Y, 'y', 'Y'), (Key.Z, 'z', 'Z'),
        (Key.Digit0, '0', ')'), (Key.Digit1, '1', '!'), (Key.Digit2, '2', '@'), (Key.Digit3, '3', '#'),
        (Key.Digit4, '4', '$'), (Key.Digit5, '5', '%'), (Key.Digit6, '6', '^'), (Key.Digit7, '7', '&'),
        (Key.Digit8, '8', '*'), (Key.Digit9, '9', '('),
        (Key.Space, ' ', ' '), (Key.Minus, '-', '_'), (Key.Slash, '/', '/'),
    };

    static void PollInlineTextInput(Keyboard kb)
    {
        if (kb.escapeKey.wasPressedThisFrame) { editingText = TextTarget.None; return; }
        if (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame) { CommitInlineText(); return; }

        bool ctrl = kb.ctrlKey.isPressed;
        if (ctrl && kb.vKey.wasPressedThisFrame) { textBuf.Paste(GUIUtility.systemCopyBuffer ?? ""); return; }
        if (ctrl && kb.cKey.wasPressedThisFrame) { GUIUtility.systemCopyBuffer = textBuf.Text; return; }

        if (kb.backspaceKey.wasPressedThisFrame)
        {
            textBuf.Backspace();
            backspaceNextAt = Time.unscaledTime + 0.35f;
            return;
        }
        if (kb.backspaceKey.isPressed && Time.unscaledTime >= backspaceNextAt)
        {
            textBuf.Backspace();
            backspaceNextAt = Time.unscaledTime + 0.05f;
            return;
        }
        if (ctrl || kb.altKey.isPressed) return;

        bool shift = kb.shiftKey.isPressed;
        for (int i = 0; i < TextKeys.Length; i++)
        {
            var (key, lo, hi) = TextKeys[i];
            if (kb[key].wasPressedThisFrame)
                textBuf.AppendChar(shift ? hi : lo);
        }
    }

    static void CommitInlineText()
    {
        var target = editingText;
        string value = textBuf.Text.Trim();
        editingText = TextTarget.None;
        if (selectedSlot < PartPaint.First || selectedSlot > PartPaint.Last) return;
        if (PartPaint.ActivePainter() is not { } p || PartPaint.GetJob(p, selectedSlot) is not { } job) return;

        var before = SnapshotOf(job);
        if (target == TextTarget.PresetName)
        {
            string beforeName = job.Name ?? "";
            string nextName = MicroPolishMath.NormalizePresetName(value, selectedSlot - PartPaint.First + 1);
            if (nextName != beforeName)
                PartPaint.ApplyJobChangeUndoable(p, selectedSlot, "Rename preset", before, before, beforeName, nextName);
        }
        else if (target == TextTarget.HexColor)
        {
            if (MicroPolishMath.TryParseHexColor(value, out float r, out float g, out float b))
            {
                var after = before with { TintR = r, TintG = g, TintB = b };
                PartPaint.ApplyJobChangeUndoable(p, selectedSlot, "Set hex colour", before, after);
                SyncPickerFromJob(force: true);
            }
            else DesignEditor.Instance?.Say("Invalid hex colour (use #RRGGBB).", 3);
        }
    }

    // ---------- OnGUI Rendering (Pure GL + GUI.Label, Zero Stripped IMGUI) ----------

    static Rect CurrentWindowRect()
    {
        float w = 338f;
        bool hasJob = selectedSlot >= PartPaint.First && selectedSlot <= PartPaint.Last;
        float h = collapsed ? 28f : (hasJob ? 642f : 238f);
        if (winPos.x < 0f) winPos = new Vector2(18f, 92f);
        winPos.x = Math.Clamp(winPos.x, 8f, Math.Max(8f, Screen.width - w - 8f));
        winPos.y = Math.Clamp(winPos.y, 8f, Math.Max(8f, Screen.height - h - 8f));
        return new Rect(winPos.x, winPos.y, w, h);
    }

    static void EnsureStyles()
    {
        titleStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 12, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft, normal = { textColor = SprocketGlTheme.Amber } };
        labelStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, alignment = TextAnchor.MiddleLeft, normal = { textColor = SprocketGlTheme.Ink } };
        valueStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, normal = { textColor = SprocketGlTheme.Ink } };
        btnStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, normal = { textColor = SprocketGlTheme.Ink } };
        chipStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 10, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft, normal = { textColor = SprocketGlTheme.Ink } };
        dimStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 10, alignment = TextAnchor.MiddleCenter, normal = { textColor = SprocketGlTheme.Dim } };
        badgeStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft, normal = { textColor = SprocketGlTheme.Ink } };
    }

    internal static void Draw()
    {
        if (!isOpen || Event.current?.type != EventType.Repaint || PhotoShot.Capturing || DrawingSheet.Capturing) return;
        EnsureStyles();

        var editor = DesignEditor.Instance;
        var painter = PartPaint.ActivePainter();
        if (editor == null || painter == null) return;

        // 1. 3D Wireframe Overlays (Brush Target Preview + 3D Owner Highlighting)
        if (Camera.main is { } cam)
        {
            if (brushActive && previewTargetVuids.Count > 0)
                DrawPartBoundsWire(editor, cam, previewTargetVuids, SprocketGlTheme.Amber);

            bool showOwners = highlightPinned || Time.unscaledTime < highlightFlashUntil;
            if (showOwners && highlightSlot >= PartPaint.First)
            {
                var owners = PartPaint.OwnersOf(painter);
                var ownedIds = owners.Where(kv => kv.Value == highlightSlot).Select(kv => kv.Key).ToList();
                if (ownedIds.Count > 0)
                    DrawPartBoundsWire(editor, cam, ownedIds, new Color(0.98f, 0.78f, 0.32f, 0.95f));
            }
        }

        Vector2 mp = Mouse.current is { } mouse
            ? new Vector2(mouse.position.ReadValue().x, Screen.height - mouse.position.ReadValue().y)
            : new Vector2(-1000f, -1000f);

        // 2. Cursor Swatch Badge while Brush Active over 3D Viewport
        if (brushActive && !PointerOver && hoveredPartVuid >= 0)
            DrawCursorBrushBadge(painter, mp);

        // 3. Draggable Battle-Editor PAINT STUDIO Window (pure Repaint + hit-rect recording)
        DrawStudioWindow(editor, painter, mp);
    }

    static void DrawPartBoundsWire(DesignEditor editor, Camera cam, List<int> vuids, Color tint)
    {
        var set = new HashSet<int>(vuids);
        foreach (var part in editor.AllParts())
        {
            if (part == null || !set.Contains((int)part.VUID)) continue;
            var renderers = part.GetComponentsInChildren<Renderer>();
            if (renderers == null || renderers.Length == 0) continue;
            bool any = false;
            Bounds b = default;
            for (int i = 0; i < renderers.Length; i++)
            {
                var r = renderers[i];
                if (r == null || !r.enabled) continue;
                if (!any) { b = r.bounds; any = true; }
                else b.Encapsulate(r.bounds);
            }
            if (!any) continue;
            Vector3 mn = b.min, mx = b.max;
            var pts = new[]
            {
                new Vector3(mn.x, mn.y, mn.z), new Vector3(mx.x, mn.y, mn.z),
                new Vector3(mx.x, mn.y, mx.z), new Vector3(mn.x, mn.y, mx.z),
                new Vector3(mn.x, mx.y, mn.z), new Vector3(mx.x, mx.y, mn.z),
                new Vector3(mx.x, mx.y, mx.z), new Vector3(mn.x, mx.y, mx.z),
            };
            var edges = new[]
            {
                new[] { 0, 1 }, new[] { 1, 2 }, new[] { 2, 3 }, new[] { 3, 0 },
                new[] { 4, 5 }, new[] { 5, 6 }, new[] { 6, 7 }, new[] { 7, 4 },
                new[] { 0, 4 }, new[] { 1, 5 }, new[] { 2, 6 }, new[] { 3, 7 },
            };
            GeometryPreview.DrawWire(cam, pts, edges, Matrix4x4.identity, tint);
        }
    }

    static Color SlotSwatchColor(VehicleMaterialPainter p, int slot)
    {
        if (slot < PartPaint.First || slot > PartPaint.Last) return new Color(0.45f, 0.47f, 0.43f, 1f);
        if (PartPaint.GetJob(p, slot) is not { } job) return new Color(0.35f, 0.35f, 0.35f, 1f);
        return new Color(Math.Clamp(job.TintR, 0f, 1f), Math.Clamp(job.TintG, 0f, 1f), Math.Clamp(job.TintB, 0f, 1f), 1f);
    }

    static void DrawCursorBrushBadge(VehicleMaterialPainter p, Vector2 guiPos)
    {
        string text = $"{ActiveBrushLabel} → {hoveredPartName} ({previewTargetVuids.Count}) · Alt: Pick";
        float w = Math.Clamp(text.Length * 6.5f + 34f, 160f, 380f);
        var rect = new Rect(
            Math.Clamp(guiPos.x + 18f, 8f, Math.Max(8f, Screen.width - w - 8f)),
            Math.Clamp(guiPos.y + 14f, 8f, Math.Max(8f, Screen.height - 32f)),
            w, 24f);
        var swatch = new Rect(rect.x + 5f, rect.y + 5f, 14f, 14f);

        if (Event.current?.type == EventType.Repaint && SprocketGlTheme.EnsureMaterial())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(rect, SprocketGlTheme.Back);
                    SprocketGlTheme.DrawRectOutline(rect, SprocketGlTheme.Amber);
                    SprocketGlTheme.DrawQuad(swatch, SlotSwatchColor(p, selectedSlot));
                    SprocketGlTheme.DrawRectOutline(swatch, SprocketGlTheme.Edge);
                }
            }
            finally { GL.PopMatrix(); }
        }
        SprocketGlTheme.WithCleanGuiColor(() => GUI.Label(new Rect(swatch.xMax + 6f, rect.y, rect.width - 28f, rect.height), text, badgeStyle));
    }

    static void DrawStudioWindow(DesignEditor editor, VehicleMaterialPainter painter, Vector2 mp)
    {
        ClearHitRects();
        var win = CurrentWindowRect();
        var header = new Rect(win.x, win.y, win.width, 28f);
        var brushBtn = new Rect(win.xMax - 134f, win.y + 3f, 76f, 22f);
        var collapseBtn = new Rect(win.xMax - 54f, win.y + 3f, 22f, 22f);
        var closeBtn = new Rect(win.xMax - 28f, win.y + 3f, 22f, 22f);

        hitButtons.Add(new HitButton(closeBtn, Close));
        hitButtons.Add(new HitButton(collapseBtn, () => collapsed = !collapsed));
        hitButtons.Add(new HitButton(brushBtn, () => { if (brushActive) ExitBrush(); else brushActive = true; }));
        hitHeaderRect = header;

        var owners = PartPaint.OwnersOf(painter);
        var usedSlots = new HashSet<int>(owners.Values.Where(s => s >= PartPaint.First && s <= PartPaint.Last));
        if (selectedSlot >= PartPaint.First && selectedSlot <= PartPaint.Last && PartPaint.GetJob(painter, selectedSlot) != null)
            usedSlots.Add(selectedSlot);

        // Panel background
        if (SprocketGlTheme.EnsureMaterial())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(win, SprocketGlTheme.Back);
                    SprocketGlTheme.DrawQuad(header, SprocketGlTheme.Raised);
                    SprocketGlTheme.DrawRectOutline(win, SprocketGlTheme.Amber);
                    SprocketGlTheme.DrawQuad(brushBtn, brushActive ? SprocketGlTheme.AmberFill : brushBtn.Contains(mp) ? SprocketGlTheme.Hover : SprocketGlTheme.Field);
                    SprocketGlTheme.DrawRectOutline(brushBtn, brushActive ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);
                    SprocketGlTheme.DrawQuad(collapseBtn, collapseBtn.Contains(mp) ? SprocketGlTheme.Hover : SprocketGlTheme.Field);
                    SprocketGlTheme.DrawQuad(closeBtn, closeBtn.Contains(mp) ? SprocketGlTheme.Hover : SprocketGlTheme.Field);
                }
            }
            finally { GL.PopMatrix(); }
        }

        SprocketGlTheme.WithCleanGuiColor(() =>
        {
            string hdr = usedSlots.Count == 0 ? "PAINT STUDIO · 0/9 (Vanilla)" : $"PAINT STUDIO · {usedSlots.Count}/9";
            GUI.Label(new Rect(win.x + 8f, win.y, win.width - 146f, 28f), hdr, titleStyle);
            GUI.Label(brushBtn, brushActive ? "Brush: ON" : "Brush: OFF", btnStyle);
            GUI.Label(collapseBtn, collapsed ? "▸" : "▾", btnStyle);
            GUI.Label(closeBtn, "×", btnStyle);

            if (collapsed) return;

            float x = win.x + 10f, rw = win.width - 20f, y = win.y + 34f;

            // Brush controls row: Scope cycler + Mirror toggle
            float scopeW = rw - 92f;
            DrawCycleButton(new Rect(x, y, scopeW, 22f), $"Scope: {ScopeNames[(int)scope]}", mp,
                dir => scope = (PartPaintMath.PaintFillScope)(((int)scope + dir + ScopeNames.Length) % ScopeNames.Length));
            DrawFlatButton(new Rect(x + scopeW + 4f, y, 88f, 22f), mirrorOn ? "Mirror: ON" : "Mirror: OFF", mp,
                () => mirrorOn = !mirrorOn, active: mirrorOn);
            y += 24f;
            GUI.Label(new Rect(x, y, rw, 15f), "RMB: paint · Alt+RMB: pick · LMB drag: sweep · Shift: same type", dimStyle);
            y += 18f;

            // Visual Preset Swatch Grid: [Vehicle] + active presets + [+ New] + [Clone]
            y = DrawPresetGrid(painter, owners, usedSlots, x, y, rw, mp);

            // Owner actions row: [Highlight 3D] [Select Parts] [Clear All]
            float ow = (rw - 8f) / 3f;
            DrawFlatButton(new Rect(x, y, ow, 22f), highlightPinned ? "Highlight: ON" : "Highlight 3D", mp, () =>
            {
                highlightPinned = !highlightPinned;
                highlightSlot = selectedSlot;
                if (highlightPinned) highlightFlashUntil = Time.unscaledTime + 3f;
            }, active: highlightPinned);
            int slotForSelect = selectedSlot;
            DrawFlatButton(new Rect(x + ow + 4f, y, ow, 22f), "Select Parts", mp, () =>
            {
                if (PartPaint.ActivePainter() is { } ap) SelectPresetOwners(editor, ap, slotForSelect);
            });
            DrawFlatButton(new Rect(x + (ow + 4f) * 2f, y, ow, 22f), "Clear All", mp, () =>
            {
                if (PartPaint.ActivePainter() is not { } ap) return;
                int anyV = editor.SelectedParts().FirstOrDefault();
                if (anyV <= 0) anyV = editor.AllParts().FirstOrDefault() is { } p0 ? (int)p0.VUID : 0;
                PartPaint.ClearAllPresetsPublic(ap, anyV);
                selectedSlot = 0;
            });
            y += 28f;

            if (selectedSlot < PartPaint.First || selectedSlot > PartPaint.Last)
            {
                GUI.Label(new Rect(x, y + 6f, rw, 28f), "Click [+ New] or a Preset chip above to customize colour,\nroughness, metallic, camo, and quick tank styles.", dimStyle);
                return;
            }

            var job = PartPaint.GetJob(painter, selectedSlot);
            if (job == null) return;
            SyncPickerFromJob();

            // Inline Preset Name + #RRGGBB + Copy/Paste
            float nameW = rw * 0.44f;
            float hexW = rw * 0.28f;
            float cpW = (rw - nameW - hexW - 12f) * 0.5f;
            string curName = PartPaint.GetPresetLabel(painter, selectedSlot);
            string curHex = MicroPolishMath.FormatHexColor(job.TintR, job.TintG, job.TintB);

            DrawInlineTextBox(new Rect(x, y, nameW, 22f), editingText == TextTarget.PresetName ? textBuf.Text + "|" : curName, editingText == TextTarget.PresetName, mp, () =>
            {
                editingText = TextTarget.PresetName;
                textBuf.Set(curName);
            });
            DrawInlineTextBox(new Rect(x + nameW + 4f, y, hexW, 22f), editingText == TextTarget.HexColor ? textBuf.Text + "|" : curHex, editingText == TextTarget.HexColor, mp, () =>
            {
                editingText = TextTarget.HexColor;
                textBuf.Set(curHex);
            });
            DrawFlatButton(new Rect(x + nameW + hexW + 8f, y, cpW, 22f), "Copy", mp, () =>
            {
                GUIUtility.systemCopyBuffer = curHex;
                editor.Say($"Copied {curHex}", 2);
            });
            DrawFlatButton(new Rect(x + nameW + hexW + cpW + 12f, y, cpW, 22f), "Paste", mp, () =>
            {
                string clip = GUIUtility.systemCopyBuffer ?? "";
                if (PartPaint.ActivePainter() is { } ap
                    && MicroPolishMath.TryParseHexColor(clip, out float r, out float g, out float b)
                    && PartPaint.GetJob(ap, selectedSlot) is { } j)
                {
                    var bef = SnapshotOf(j);
                    PartPaint.ApplyJobChangeUndoable(ap, selectedSlot, "Paste hex colour", bef, bef with { TintR = r, TintG = g, TintB = b });
                    SyncPickerFromJob(force: true);
                }
            });
            y += 28f;

            // Pure-GL 2D SV Square (196x112) + Vertical Rainbow Hue Bar (22x112) + Live Preview Swatch
            var svRect = new Rect(x, y, 196f, 112f);
            var hueRect = new Rect(svRect.xMax + 8f, y, 22f, 112f);
            var previewRect = new Rect(hueRect.xMax + 8f, y, rw - 234f, 112f);
            DrawHsvPicker(job, svRect, hueRect, previewRect);
            y += 118f;

            // 6 Material Scrubbers
            DrawMaterialSlider(job, x, y, rw, "Roughness", SliderId.Roughness, 0f, 100f, j => j.Roughness * 100f, (j, v) => j.Roughness = v / 100f, mp); y += 23f;
            DrawMaterialSlider(job, x, y, rw, "Metallic", SliderId.Metallic, 0f, 100f, j => j.Metallic * 100f, (j, v) => j.Metallic = v / 100f, mp); y += 23f;
            DrawMaterialSlider(job, x, y, rw, "Saturation", SliderId.Saturation, 0f, 100f, j => j.Saturation * 100f, (j, v) => j.Saturation = v / 100f, mp); y += 23f;
            DrawMaterialSlider(job, x, y, rw, "Condition", SliderId.Condition, 0f, 100f, j => j.Condition * 100f, (j, v) => j.Condition = v / 100f, mp); y += 23f;
            DrawMaterialSlider(job, x, y, rw, "Grime", SliderId.Grime, 0f, 100f, j => j.Grime * 100f, (j, v) => j.Grime = v / 100f, mp); y += 23f;
            DrawMaterialSlider(job, x, y, rw, "Camo scale", SliderId.CamoScale, 10f, 400f, j => j.Scale * 100f, (j, v) => j.Scale = v / 100f, mp); y += 24f;

            // Camo cycler + clear
            string camoUri = job.ColourMapUri ?? "";
            int slotForCamo = selectedSlot;
            DrawCycleButton(new Rect(x, y, rw - 26f, 22f), $"Camo: {PartPaint.ShortCamoName(camoUri)}", mp, cDir =>
            {
                if (PartPaint.ActivePainter() is not { } ap) return;
                var camos = PartPaint.AvailableCamos();
                if (camos.Count == 0 || PartPaint.GetJob(ap, slotForCamo) is not { } j) return;
                int idx = Math.Max(0, camos.IndexOf(j.ColourMapUri ?? ""));
                string target = camos[(idx + cDir + camos.Count) % camos.Count];
                var bef = SnapshotOf(j);
                PartPaint.ApplyJobChangeUndoable(ap, slotForCamo, "Change camo", bef, bef with { ColourMapUri = target });
            });
            DrawFlatButton(new Rect(x + rw - 22f, y, 22f, 22f), "×", mp, () =>
            {
                if (PartPaint.ActivePainter() is not { } ap || PartPaint.GetJob(ap, slotForCamo) is not { } j) return;
                var bef = SnapshotOf(j);
                PartPaint.ApplyJobChangeUndoable(ap, slotForCamo, "Clear camo", bef, bef with { ColourMapUri = "" });
            });
            y += 28f;

            // 7 Quick Tank Styles
            GUI.Label(new Rect(x, y, rw, 14f), "QUICK TANK STYLES", dimStyle);
            y += 15f;
            float stW = (rw - 12f) / 4f;
            for (int i = 0; i < PartPaintMath.BuiltInStyles.Length; i++)
            {
                var st = PartPaintMath.BuiltInStyles[i];
                int col = i % 4, row = i / 4;
                var r = new Rect(x + col * (stW + 4f), y + row * 23f, stW, 20f);
                int slotCopy = selectedSlot;
                var styleCopy = st;
                DrawFlatButton(r, st.ShortLabel, mp, () =>
                {
                    if (PartPaint.ActivePainter() is not { } ap) return;
                    PartPaint.ApplyStyleUndoable(ap, slotCopy, styleCopy);
                    SyncPickerFromJob(force: true);
                });
            }
            y += 50f;

            // Cross-Vehicle Saved Swatches
            EnsureSwatchesLoaded();
            int slotForSave = selectedSlot;
            DrawFlatButton(new Rect(x, y, 78f, 20f), "+ Save", mp, () =>
            {
                if (PartPaint.ActivePainter() is not { } ap || PartPaint.GetJob(ap, slotForSave) is not { } j) return;
                string nm = PartPaint.GetPresetLabel(ap, slotForSave);
                string hex = MicroPolishMath.FormatHexColor(j.TintR, j.TintG, j.TintB);
                var sw = new PartPaintMath.TankMaterialStyle(nm, nm.Length > 10 ? nm[..10] : nm, hex,
                    j.Roughness, j.Metallic, j.Saturation, j.Condition, j.Grime, j.Scale, j.ColourMapUri ?? "");
                PartPaintMath.PaintSwatchStore.Upsert(savedSwatches!, sw);
                PartPaintMath.PaintSwatchStore.Save(SwatchPath, savedSwatches!);
                editor.Say($"Saved swatch '{nm}'.", 3);
            });
            float sx = x + 82f;
            for (int i = 0; i < savedSwatches!.Count && sx + 56f <= x + rw; i++)
            {
                var sw = savedSwatches[i];
                var sr = new Rect(sx, y, 74f, 20f);
                int slotCopy = selectedSlot;
                var swCopy = sw;
                DrawFlatButton(sr, sw.ShortLabel, mp,
                    onLeft: () =>
                    {
                        if (PartPaint.ActivePainter() is not { } ap) return;
                        PartPaint.ApplyStyleUndoable(ap, slotCopy, swCopy);
                        SyncPickerFromJob(force: true);
                    },
                    onRight: () =>
                    {
                        PartPaintMath.PaintSwatchStore.Remove(savedSwatches!, swCopy.Name);
                        PartPaintMath.PaintSwatchStore.Save(SwatchPath, savedSwatches!);
                    });
                sx += 78f;
            }
        });
    }

    static float DrawPresetGrid(VehicleMaterialPainter painter, Dictionary<int, int> owners, HashSet<int> usedSlots, float x, float y, float rw, Vector2 mp)
    {
        var chips = new List<(int Slot, string Label, Color Swatch)> { (0, "Vehicle", SlotSwatchColor(painter, 0)) };
        foreach (int s in usedSlots.OrderBy(v => v))
        {
            int count = owners.Values.Count(v => v == s);
            string nm = PartPaint.GetPresetLabel(painter, s);
            if (nm.Length > 10) nm = nm[..10];
            chips.Add((s, $"{nm} ({count})", SlotSwatchColor(painter, s)));
        }

        const int cols = 3;
        float cw = (rw - (cols - 1) * 4f) / cols;
        int totalChips = chips.Count + 2; // + New, Clone
        int rows = (totalChips + cols - 1) / cols;

        for (int i = 0; i < chips.Count; i++)
        {
            var (slot, lbl, swCol) = chips[i];
            int r = i / cols, c = i % cols;
            var rect = new Rect(x + c * (cw + 4f), y + r * 24f, cw, 21f);
            bool sel = selectedSlot == slot;
            bool hov = rect.Contains(mp);
            if (SprocketGlTheme.EnsureMaterial())
            {
                GL.PushMatrix();
                try
                {
                    GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                    if (SprocketGlTheme.BeginGlPass())
                    {
                        SprocketGlTheme.DrawQuad(rect, sel ? SprocketGlTheme.AmberFill : hov ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
                        SprocketGlTheme.DrawRectOutline(rect, (sel || hov) ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);
                        var swRect = new Rect(rect.x + 4f, rect.y + 4f, 13f, 13f);
                        SprocketGlTheme.DrawQuad(swRect, swCol);
                        SprocketGlTheme.DrawRectOutline(swRect, SprocketGlTheme.Edge);
                    }
                }
                finally { GL.PopMatrix(); }
            }
            GUI.Label(new Rect(rect.x + 21f, rect.y, rect.width - 23f, rect.height), lbl, chipStyle);
            int slotCopy = slot;
            hitButtons.Add(new HitButton(
                rect,
                OnLeft: () =>
                {
                    selectedSlot = slotCopy;
                    editingText = TextTarget.None;
                    SyncPickerFromJob(force: true);
                },
                OnRight: slotCopy >= PartPaint.First ? () =>
                {
                    highlightSlot = slotCopy;
                    highlightFlashUntil = Time.unscaledTime + 3f;
                } : null));
        }

        // [+ New] and [Clone] buttons
        int newIdx = chips.Count;
        var newRect = new Rect(x + (newIdx % cols) * (cw + 4f), y + (newIdx / cols) * 24f, cw, 21f);
        DrawFlatButton(newRect, "+ New", mp, () =>
        {
            if (PartPaint.ActivePainter() is not { } ap) return;
            int created = PartPaint.EnsureNewSlot(ap, cloneFromSlot: null);
            if (created >= PartPaint.First) { selectedSlot = created; SyncPickerFromJob(force: true); }
            else DesignEditor.Instance?.Say("All 9 Own Paint presets are in use.", 3);
        });

        int cloneIdx = chips.Count + 1;
        var cloneRect = new Rect(x + (cloneIdx % cols) * (cw + 4f), y + (cloneIdx / cols) * 24f, cw, 21f);
        int from = selectedSlot;
        DrawFlatButton(cloneRect, "Clone", mp, () =>
        {
            if (PartPaint.ActivePainter() is not { } ap) return;
            int created = PartPaint.EnsureNewSlot(ap, cloneFromSlot: from);
            if (created >= PartPaint.First) { selectedSlot = created; SyncPickerFromJob(force: true); }
            else DesignEditor.Instance?.Say("All 9 Own Paint presets are in use.", 3);
        });

        return y + rows * 24f + 4f;
    }

    static void SelectPresetOwners(DesignEditor editor, VehicleMaterialPainter painter, int slot)
    {
        var owners = PartPaint.OwnersOf(painter);
        var ids = owners.Where(kv => kv.Value == slot).Select(kv => kv.Key).ToHashSet();
        if (ids.Count == 0) { editor.Say("No parts assigned to this preset.", 3); return; }
        highlightSlot = slot;
        highlightFlashUntil = Time.unscaledTime + 3f;
        editor.Say($"{ids.Count} part{(ids.Count == 1 ? "" : "s")} use {PartPaint.GetPresetLabel(painter, slot)} (highlighted in 3D).", 4);
    }

    // ---------- Pure-GL Vertex-Colored 2D SV Square + Vertical Rainbow Hue Bar ----------

    static void DrawHsvPicker(PaintJob job, Rect svRect, Rect hueRect, Rect previewRect)
    {
        hitSvRect = svRect;
        hitHueRect = hueRect;
        if (SprocketGlTheme.EnsureMaterial())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    // 8x8 smooth vertex-colored bilinear GL.QUADS for Saturation x Value
                    const int grid = 8;
                    GL.Begin(GL.QUADS);
                    for (int gy = 0; gy < grid; gy++)
                    {
                        float v0 = 1f - gy / (float)grid;
                        float v1 = 1f - (gy + 1) / (float)grid;
                        float y0 = svRect.y + svRect.height * (gy / (float)grid);
                        float y1 = svRect.y + svRect.height * ((gy + 1) / (float)grid);
                        for (int gx = 0; gx < grid; gx++)
                        {
                            float s0 = gx / (float)grid;
                            float s1 = (gx + 1) / (float)grid;
                            float x0 = svRect.x + svRect.width * s0;
                            float x1 = svRect.x + svRect.width * s1;
                            GL.Color(Color.HSVToRGB(pickerH, s0, v0)); GL.Vertex3(x0, y0, 0f);
                            GL.Color(Color.HSVToRGB(pickerH, s1, v0)); GL.Vertex3(x1, y0, 0f);
                            GL.Color(Color.HSVToRGB(pickerH, s1, v1)); GL.Vertex3(x1, y1, 0f);
                            GL.Color(Color.HSVToRGB(pickerH, s0, v1)); GL.Vertex3(x0, y1, 0f);
                        }
                    }

                    // 6-segment vertical rainbow Hue bar
                    Color[] stops =
                    {
                        new(1f, 0f, 0f, 1f), new(1f, 1f, 0f, 1f), new(0f, 1f, 0f, 1f),
                        new(0f, 1f, 1f, 1f), new(0f, 0f, 1f, 1f), new(1f, 0f, 1f, 1f), new(1f, 0f, 0f, 1f),
                    };
                    for (int i = 0; i < 6; i++)
                    {
                        float y0 = hueRect.y + hueRect.height * (i / 6f);
                        float y1 = hueRect.y + hueRect.height * ((i + 1) / 6f);
                        GL.Color(stops[i]); GL.Vertex3(hueRect.x, y0, 0f);
                        GL.Color(stops[i]); GL.Vertex3(hueRect.xMax, y0, 0f);
                        GL.Color(stops[i + 1]); GL.Vertex3(hueRect.xMax, y1, 0f);
                        GL.Color(stops[i + 1]); GL.Vertex3(hueRect.x, y1, 0f);
                    }
                    GL.End();

                    SprocketGlTheme.DrawRectOutline(svRect, draggingSV ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);
                    SprocketGlTheme.DrawRectOutline(hueRect, draggingHue ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);

                    // SV crosshair indicator
                    float cx = svRect.x + pickerS * svRect.width;
                    float cy = svRect.y + (1f - pickerV) * svRect.height;
                    SprocketGlTheme.DrawRectOutline(new Rect(cx - 4f, cy - 4f, 8f, 8f), Color.white);
                    SprocketGlTheme.DrawRectOutline(new Rect(cx - 5f, cy - 5f, 10f, 10f), Color.black);

                    // Hue bar horizontal needle
                    float hy = hueRect.y + pickerH * hueRect.height;
                    SprocketGlTheme.DrawQuad(new Rect(hueRect.x - 1f, hy - 1.5f, hueRect.width + 2f, 3f), Color.white);

                    // Live color preview swatch
                    var curCol = new Color(Math.Clamp(job.TintR, 0f, 1f), Math.Clamp(job.TintG, 0f, 1f), Math.Clamp(job.TintB, 0f, 1f), 1f);
                    SprocketGlTheme.DrawQuad(previewRect, curCol);
                    SprocketGlTheme.DrawRectOutline(previewRect, SprocketGlTheme.Edge);
                }
            }
            finally { GL.PopMatrix(); }
        }
    }

    static void ApplyHsvInTick(VehicleMaterialPainter painter, PaintJob job, Rect svRect, Rect hueRect, Vector2 mp, bool isSv)
    {
        if (isSv)
        {
            pickerS = Math.Clamp((mp.x - svRect.x) / Math.Max(1f, svRect.width), 0f, 1f);
            pickerV = Math.Clamp(1f - (mp.y - svRect.y) / Math.Max(1f, svRect.height), 0f, 1f);
        }
        else
        {
            pickerH = Math.Clamp((mp.y - hueRect.y) / Math.Max(1f, hueRect.height), 0f, 0.999f);
        }
        Color rgb = Color.HSVToRGB(pickerH, pickerS, pickerV);
        job.TintR = rgb.r;
        job.TintG = rgb.g;
        job.TintB = rgb.b;
        PartPaint.RepaintSlot(painter, selectedSlot);
    }

    static void DrawMaterialSlider(PaintJob job, float x, float y, float rw, string label,
        SliderId id, float min, float max, Func<PaintJob, float> get, Action<PaintJob, float> set, Vector2 mp)
    {
        var field = new Rect(x + 84f, y, rw - 84f, 20f);
        var minus = new Rect(field.x, field.y, 20f, field.height);
        var plus = new Rect(field.xMax - 20f, field.y, 20f, field.height);
        var bar = new Rect(minus.xMax, field.y, plus.xMin - minus.xMax, field.height);
        float val = get(job);
        float norm = ToolPopupMath.Normalized01(val, min, max);
        bool hov = field.Contains(mp);
        bool scrub = scrubbingSlider == id;

        hitSliders.Add(new SliderHit(id, label, field, minus, plus, bar, min, max, get, set));

        if (SprocketGlTheme.EnsureMaterial())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                    SprocketGlTheme.DrawScrubber(field, norm, hov, scrub, false, minus.Contains(mp), plus.Contains(mp));
            }
            finally { GL.PopMatrix(); }
        }

        GUI.Label(new Rect(x, y, 80f, 20f), label, labelStyle);
        GUI.Label(minus, "-", btnStyle);
        GUI.Label(plus, "+", btnStyle);
        GUI.Label(bar, $"{val:0}%", valueStyle);
    }

    static void DrawFlatButton(Rect rect, string text, Vector2 mp, Action? onLeft, bool active = false, Action? onRight = null)
    {
        bool hov = rect.Contains(mp);
        if (SprocketGlTheme.EnsureMaterial())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(rect, active ? SprocketGlTheme.AmberFill : hov ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
                    SprocketGlTheme.DrawRectOutline(rect, (active || hov) ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);
                }
            }
            finally { GL.PopMatrix(); }
        }
        GUI.Label(rect, text, btnStyle);
        if (onLeft != null || onRight != null)
            hitButtons.Add(new HitButton(rect, onLeft, onRight));
    }

    static void DrawCycleButton(Rect rect, string text, Vector2 mp, Action<int> onCycle)
    {
        var prev = new Rect(rect.x, rect.y, 20f, rect.height);
        var next = new Rect(rect.xMax - 20f, rect.y, 20f, rect.height);
        bool hov = rect.Contains(mp);
        if (SprocketGlTheme.EnsureMaterial())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(rect, hov ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
                    SprocketGlTheme.DrawQuad(prev, prev.Contains(mp) ? SprocketGlTheme.Hover : SprocketGlTheme.Field);
                    SprocketGlTheme.DrawQuad(next, next.Contains(mp) ? SprocketGlTheme.Hover : SprocketGlTheme.Field);
                    SprocketGlTheme.DrawRectOutline(rect, hov ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);
                }
            }
            finally { GL.PopMatrix(); }
        }
        GUI.Label(prev, "‹", btnStyle);
        GUI.Label(next, "›", btnStyle);
        GUI.Label(new Rect(prev.xMax + 2f, rect.y, next.xMin - prev.xMax - 4f, rect.height), text, valueStyle);
        hitButtons.Add(new HitButton(prev, () => onCycle(-1)));
        hitButtons.Add(new HitButton(new Rect(prev.xMax, rect.y, rect.xMax - prev.xMax, rect.height), () => onCycle(1)));
    }

    static void DrawInlineTextBox(Rect rect, string text, bool active, Vector2 mp, Action onClick)
    {
        bool hov = rect.Contains(mp);
        if (SprocketGlTheme.EnsureMaterial())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(rect, SprocketGlTheme.Field);
                    SprocketGlTheme.DrawRectOutline(rect, (active || hov) ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);
                }
            }
            finally { GL.PopMatrix(); }
        }
        GUI.Label(new Rect(rect.x + 5f, rect.y, rect.width - 10f, rect.height), text, chipStyle);
        hitButtons.Add(new HitButton(rect, onClick));
    }
}
