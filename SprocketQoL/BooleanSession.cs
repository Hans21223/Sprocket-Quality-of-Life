using Sprocket.PlateMesh;
using Sprocket.Vehicles;
using Sprocket.Vehicles.PlateStructures;
using Sprocket.Vehicles.PlateStructures.Design;
using UnityEngine;
using UnityEngine.InputSystem;
using Num = System.Numerics.Vector3;

namespace SprocketQoL;

/// Floating Battle-Editor `BOOLEAN` Adjust Popup + Live 3D Amber Intersection Seam Preview.
/// Uses pure GL (`SprocketGlTheme`) + `GUI.Label` + `Keyboard.current` inline number typing
/// (zero `GUI.DrawTexture` / `GUI.TextField` / `FindObjectOfType<PlateStructureEditor>`).
/// - Cast Weld tweaks (`Cast blend mm`, `Cast segments`, `Cast smooth %`, `Weld profile`, `Clean slivers`)
///   execute on the `< 2 ms` fast path via `AddonEdits.RebuildUnionSeamFromCache` + `DesignEditor.UpdateBooleanSeamMeshFast`.
/// - Structural tweaks (`Operation`, `Clearance`, `Faces fill`, `Keep cutter`) cleanly undo the previous
///   `VehicleOp` via `UndoLastVehicleOpSync()` and re-plan from the cached `preJson` snapshot with `skipShareTrial: true`.
internal static class BooleanSession
{
    static readonly string[] ModeNames = { "Through-Hole", "Recess", "Overlap", "Union", "Cast Weld", "Slice" };
    static readonly string[] ProfileNames = { "Cast Fillet", "Chamfer", "Weld Bead" };

    enum FieldId
    {
        None = 0,
        Clearance = 1,
        CastRadius = 2,
        CastSegments = 3,
        CastSmooth = 4,
    }

    // Active floating popup session state
    static bool active;
    static string preJson = "";      // pruned ~50 KB sub-blueprint for instant PlanBoolean & MeshesFor
    static string fullPreJson = "";  // full snapshot kept only for rare reload fallback / async backup
    static AddonEdits.LiveShapes? preLive;
    static int addonVuid = -1;
    static int primaryTargetVuid = -1;
    static int seamEdgeCount;
    static string topologyDeltaText = "";
    static List<int> targets = new();
    static AddonEdits.BooleanOptions opt = new();
    static AddonEdits.UnionSeamCache? seamCache;
    static int expectedVehicleUndoCount = -1;
    static int expectedMeshUndoCount = -1;
    static IntPtr expectedMeshEditorPtr = IntPtr.Zero;
    static int sessionId = -1;
    static bool collapsed;
    static string statusNotice = "";
    static float statusNoticeUntil;

    // Draggable popup layout
    static Vector2 popupPos = new(-1f, -1f);
    static bool draggingHeader;
    static Vector2 headerDragOffset;

    // Value-bar scrub & inline typing state
    static FieldId scrubbingField = FieldId.None;
    static float scrubStartX;
    static float scrubStartVal;
    static bool scrubMoved;
    static FieldId typingField = FieldId.None;
    static readonly ToolPopupMath.InlineNumberBuffer typingBuf = new();

    // Deferred Update()-thread execution queue (NEVER mutate vehicle or call Undo inside OnGUI!)
    static AddonEdits.BooleanOptions? pendingFastOpt;
    static AddonEdits.BooleanOptions? pendingReapplyOpt;
    static AddonEdits.BooleanResult? waitingReapplyResult;
    static AddonEdits.BooleanOptions waitingReapplyOpt = new();
    static bool waitingForUndo;
    static int undoBeforeCount = -1;
    static int undoWaitFrames;
    static System.Diagnostics.Stopwatch? reapplyPerfSw;
    static long reapplyPlanMs;
    static bool pendingRevert;

    // Live 3D Amber intersection preview cache (zero Snapshot() calls — reads live EditMesh directly!)
    sealed record CachedMeshGeo(int VertCount, int FaceCount, List<Num> LocalVerts, List<int[]> Faces);
    static readonly Dictionary<IntPtr, CachedMeshGeo> previewMeshCache = new();
    static int previewRequestFrame = -10;
    static string previewKey = "";
    static List<(Num A, Num B)> previewSegments = new();
    static float nextPreviewComputeAt;
    static float nextPassivePreviewAt;
    readonly record struct ResolvedPreviewKey(int Session, int CutterId, int TargetsHash, int UndoCount, int SceneGen);
    static ResolvedPreviewKey? resolvedPreviewKey;
    static readonly List<(int Id, PlateStructure Struct)> cachedCutterStructs = new();
    static readonly List<(int Id, PlateStructure Struct)> cachedTargetStructs = new();

    static GUIStyle? titleStyle, subStyle, labelStyle, valueStyle, btnStyle, noticeStyle;

    internal static bool Active => active;
    internal static bool PointerOver { get; private set; }
    internal static bool BlocksHotkeys => active && typingField != FieldId.None;

    internal static void RequestPreviewThisFrame() => previewRequestFrame = Time.frameCount;

    internal static void LeftEditor()
    {
        Close();
        previewSegments.Clear();
        previewKey = "";
        previewMeshCache.Clear();
        resolvedPreviewKey = null;
        cachedCutterStructs.Clear();
        cachedTargetStructs.Clear();
        nextPassivePreviewAt = 0f;
    }

    static void Close()
    {
        active = false;
        preJson = "";
        fullPreJson = "";
        preLive = null;
        seamCache = null;
        draggingHeader = false;
        scrubbingField = FieldId.None;
        typingField = FieldId.None;
        typingBuf.Clear();
        pendingFastOpt = null;
        pendingReapplyOpt = null;
        waitingReapplyResult = null;
        waitingForUndo = false;
        undoBeforeCount = -1;
        undoWaitFrames = 0;
        pendingRevert = false;
        statusNotice = "";
        PointerOver = false;
    }

    static void Notice(string msg)
    {
        statusNotice = msg;
        statusNoticeUntil = Time.unscaledTime + 3.0f;
    }

    static string EditTitleFor(AddonEdits.BooleanMode mode) => mode switch
    {
        AddonEdits.BooleanMode.ThroughHole => "Cutting through-hole",
        AddonEdits.BooleanMode.Recess => "Cutting recess",
        AddonEdits.BooleanMode.KeepOverlap => "Keeping overlap",
        AddonEdits.BooleanMode.Union => "Joining (union)",
        AddonEdits.BooleanMode.CastWeld => "Joining & cast weld",
        AddonEdits.BooleanMode.Slice => "Slicing in two",
        _ => "Boolean",
    };

    static string DoneMessageFor(AddonEdits.BooleanOptions o, int seamEdges) => o.Mode switch
    {
        AddonEdits.BooleanMode.ThroughHole => "Through-hole cut.",
        AddonEdits.BooleanMode.Recess => "Recess cut.",
        AddonEdits.BooleanMode.KeepOverlap => "Kept only the overlap.",
        AddonEdits.BooleanMode.Union => seamEdges > 0 ? $"Joined ({seamEdges} seam edges)." : "Joined into one shape.",
        AddonEdits.BooleanMode.CastWeld => $"Cast weld ({o.CastRadiusMeters * 1000f:0} mm, {ProfileNames[(int)o.WeldProfile]}).",
        AddonEdits.BooleanMode.Slice => "Sliced in two.",
        _ => "Boolean applied.",
    };

    /// Entry point from ShapeTools & RadialWheelMenu for all 6 Boolean operations.
    internal static void Run(int addon, List<int> selectedTargets, AddonEdits.BooleanOptions initialOpt)
    {
        var editor = DesignEditor.Instance;
        if (editor == null || !editor.IsReady || editor.IsBusy || editor.CaptureBlocked()) return;

        Close();
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string fullSnap = editor.Snapshot();
            long tSnap = sw.ElapsedMilliseconds;
            var targetCopy = selectedTargets.ToList();
            string miniSnap = AddonEdits.ExtractBooleanSubBlueprint(fullSnap, addon, targetCopy);
            long tMini = sw.ElapsedMilliseconds;
            var live = editor.LiveShapes(miniSnap);
            var result = AddonEdits.PlanBoolean(miniSnap, addon, targetCopy, initialOpt, live);
            long tPlan = sw.ElapsedMilliseconds;

            string title = EditTitleFor(initialOpt.Mode);
            string done = DoneMessageFor(initialOpt, result.SeamEdgeCount);

            if (!editor.ApplyBooleanSessionStep(result, miniSnap, title, done, writeBackup: true, skipShareTrial: true, out string? error,
                    fullPreJson: fullSnap, fullFallbackPlanner: () => AddonEdits.PlanBoolean(fullSnap, addon, targetCopy, initialOpt, editor.LiveShapes(fullSnap))))
            {
                editor.Say(error ?? "Boolean could not be applied.", 6);
                return;
            }
            Plugin.ModLog.LogInfo($"QOL_BOOL_PERF total={sw.ElapsedMilliseconds}ms (snap={tSnap}ms, mini={tMini - tSnap}ms [{miniSnap.Length / 1024}KB vs {fullSnap.Length / 1024}KB], plan={tPlan - tMini}ms, apply={sw.ElapsedMilliseconds - tPlan}ms)");

            preJson = miniSnap;
            fullPreJson = fullSnap;
            preLive = live;
            addonVuid = addon;
            targets = targetCopy;
            opt = initialOpt;
            primaryTargetVuid = result.PrimaryTargetVuid;
            seamEdgeCount = result.SeamEdgeCount;
            topologyDeltaText = ComputeTopologyDelta(result);
            seamCache = result.SeamCache;
            sessionId = editor.Session;
            collapsed = false;
            active = true;
            CaptureExpectedUndoCounts(editor);
            QueueSeamSelection(result, initialOpt);
        }
        catch (Exception ex)
        {
            editor.Say("Boolean: " + ex.Message, 6);
            Plugin.ModLog.LogWarning($"BooleanSession.Run: {ex.Message}");
            Close();
        }
    }

    static string ComputeTopologyDelta(AddonEdits.BooleanResult result)
    {
        try
        {
            int targetVuid = result.PrimaryTargetVuid;
            if (targetVuid < 0 || !result.Plan.OldFaces.TryGetValue(targetVuid, out int oldFaces)
                || !result.Plan.MeshIds.TryGetValue(targetVuid, out int meshId))
                return "";
            var doc = Conversion.Parse(result.Plan.DesignJson);
            var meshNode = AddonEdits.MeshOf(doc["meshes"]!.AsArray(), meshId)?["mesh"] as System.Text.Json.Nodes.JsonObject;
            if (meshNode == null) return "";
            int newFaces = meshNode["faces"]!.AsArray().Count;
            int delta = newFaces - oldFaces;
            var raw = meshNode["vertices"]!.AsArray().Select(MeshCut.F).ToArray();
            var pos = Enumerable.Range(0, raw.Length / 3).Select(i => new Num(raw[3 * i], raw[3 * i + 1], raw[3 * i + 2])).ToList();
            var faces = meshNode["faces"]!.AsArray().Select(f => f!["v"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray()).ToList();
            var health = PrecisionGeometry.Inspect(pos, faces, tolerance: 1e-4f);
            string deltaStr = delta >= 0 ? $"+{delta}" : $"{delta}";
            return $"{deltaStr} faces · {health.DegenerateFaces} slivers · {health.DuplicatePoints} dupes";
        }
        catch { return ""; }
    }

    static void CaptureExpectedUndoCounts(DesignEditor editor)
    {
        expectedVehicleUndoCount = editor.VehicleUndoCount;
        var activeStruct = Hotkeys.Current ?? PanelSections.Active<PlateStructureEditor>();
        expectedMeshEditorPtr = activeStruct != null ? activeStruct.Pointer : IntPtr.Zero;
        expectedMeshUndoCount = activeStruct?.opControl?.TryCast<global::Operations.OperationController>()?.UndoCount ?? -1;
    }

    static void QueueSeamSelection(AddonEdits.BooleanResult result, AddonEdits.BooleanOptions o)
    {
        if (!o.SelectSeam || (o.Mode != AddonEdits.BooleanMode.Union && o.Mode != AddonEdits.BooleanMode.CastWeld))
        {
            ShapeTools.PendingUnionSeam = null;
            return;
        }
        if (result.SeamSegments is { Count: > 0 } segs && result.PrimaryTargetVuid >= 0)
        {
            ShapeTools.PendingUnionSeam = (result.PrimaryTargetVuid, segs);
            ShapeTools.TrySelectPendingUnionSeam(Hotkeys.Current ?? PanelSections.Active<PlateStructureEditor>());
        }
    }

    /// <2 ms fast path for Cast Weld seam parameters using cached single-mesh post-stitch/weld geometry.
    static bool TryFastSeamRebuild(AddonEdits.BooleanOptions nextOpt)
    {
        var editor = DesignEditor.Instance;
        if (editor == null || !editor.IsReady || seamCache == null) return false;
        try
        {
            var (rebuiltStubJson, edges, segs, _) = AddonEdits.RebuildUnionSeamMeshOnly(seamCache, nextOpt);
            if (!editor.UpdateBooleanSeamMeshFast(seamCache.TargetVuid, seamCache.TargetMeshId, rebuiltStubJson))
                return false;
            opt = nextOpt;
            seamEdgeCount = edges;
            if (nextOpt.SelectSeam && segs.Count > 0)
            {
                ShapeTools.PendingUnionSeam = (seamCache.TargetVuid, segs);
                ShapeTools.TrySelectPendingUnionSeam(Hotkeys.Current ?? PanelSections.Active<PlateStructureEditor>());
            }
            return true;
        }
        catch (Exception ex)
        {
            Notice(ex.Message);
            return false;
        }
    }

    /// Structural rebuild step 1 (called from Update / Tick): pre-plans from cached `preJson`,
    /// then queues Sprocket's native vehicle undo (`ops.Undo()`) so step 2 applies cleanly on the next Update frame.
    static void BeginReapplyFull(AddonEdits.BooleanOptions nextOpt)
    {
        var editor = DesignEditor.Instance;
        if (editor == null || !editor.IsReady || editor.IsBusy || editor.OperationInProgress || string.IsNullOrEmpty(preJson)) return;

        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            // Plan first before undoing so an invalid setting never leaves the user with an undone edit
            var result = AddonEdits.PlanBoolean(preJson, addonVuid, targets, nextOpt, preLive);
            long tPlan = sw.ElapsedMilliseconds;
            undoBeforeCount = editor.VehicleUndoCount;
            if (!editor.RequestVehicleUndo())
            {
                Notice("Undo stack changed — closing popup.");
                Close();
                return;
            }
            reapplyPerfSw = sw;
            reapplyPlanMs = tPlan;
            waitingReapplyResult = result;
            waitingReapplyOpt = nextOpt;
            undoWaitFrames = 0;
            waitingForUndo = true;
        }
        catch (Exception ex)
        {
            Notice(ex.Message);
        }
    }

    /// Structural rebuild step 2 (called from Update / Tick once native ops.Undo() has completed).
    static void FinishReapplyAfterUndo(DesignEditor editor)
    {
        var result = waitingReapplyResult;
        var nextOpt = waitingReapplyOpt;
        var sw = reapplyPerfSw;
        long planMs = reapplyPlanMs;
        int waitFrames = undoWaitFrames;
        reapplyPerfSw = null;
        waitingForUndo = false;
        waitingReapplyResult = null;
        undoBeforeCount = -1;
        undoWaitFrames = 0;
        if (result == null || !active || string.IsNullOrEmpty(preJson)) return;

        try
        {
            long tBeforeApply = sw?.ElapsedMilliseconds ?? 0;
            string title = EditTitleFor(nextOpt.Mode);
            string done = DoneMessageFor(nextOpt, result.SeamEdgeCount);
            if (!editor.ApplyBooleanSessionStep(result, preJson, title, done, writeBackup: false, skipShareTrial: true, out string? error,
                    fullPreJson: fullPreJson, fullFallbackPlanner: () => AddonEdits.PlanBoolean(fullPreJson, addonVuid, targets, nextOpt, preLive)))
            {
                Notice(error ?? "Could not re-apply Boolean.");
                Close();
                return;
            }
            if (sw != null)
            {
                long totalMs = sw.ElapsedMilliseconds;
                Plugin.ModLog.LogInfo($"QOL_BOOL_REAPPLY_PERF mode={nextOpt.Mode} total={totalMs}ms (plan={planMs}ms, undoWait={tBeforeApply - planMs}ms [{waitFrames}f], apply={totalMs - tBeforeApply}ms)");
            }

            opt = nextOpt;
            primaryTargetVuid = result.PrimaryTargetVuid;
            seamEdgeCount = result.SeamEdgeCount;
            topologyDeltaText = ComputeTopologyDelta(result);
            seamCache = result.SeamCache;
            CaptureExpectedUndoCounts(editor);
            QueueSeamSelection(result, nextOpt);
            SyncShapeToolsFromOpt(nextOpt);
        }
        catch (Exception ex)
        {
            Notice(ex.Message);
        }
    }

    static void SyncShapeToolsFromOpt(AddonEdits.BooleanOptions o)
    {
        ShapeTools.SyncBooleanSettings(o);
    }

    /// Queues an option change from OnGUI / keyboard so ALL vehicle & mesh mutations execute safely in Update() (Tick).
    static void ApplyOptionChange(AddonEdits.BooleanOptions nextOpt, bool fastEligible)
    {
        if (fastEligible && !waitingForUndo && pendingReapplyOpt == null
            && seamCache != null && opt.Mode == AddonEdits.BooleanMode.CastWeld && nextOpt.Mode == AddonEdits.BooleanMode.CastWeld)
        {
            pendingFastOpt = nextOpt;
            return;
        }
        pendingFastOpt = null;
        pendingReapplyOpt = nextOpt;
    }

    static void RevertAndClose()
    {
        pendingRevert = true;
    }

    // ---------- Tick & Live 3D Amber Intersection Preview ----------

    internal static void Tick()
    {
        PointerOver = false;
        var editor = DesignEditor.Instance;
        if (editor == null || !editor.IsReady)
        {
            if (active) Close();
            previewSegments.Clear();
            return;
        }

        // 1. Complete deferred 2-frame native undo -> re-apply in Update() (zero OnGUI deadlock!)
        if (active && waitingForUndo)
        {
            undoWaitFrames++;
            if (!editor.OperationInProgress && !editor.IsBusy && editor.VehicleUndoCount < undoBeforeCount)
            {
                FinishReapplyAfterUndo(editor);
            }
            else if (undoWaitFrames > 60)
            {
                Notice("Undo timed out — closing popup.");
                Close();
            }
            UpdatePreviewCache(editor);
            return;
        }

        // 2. Undo-stack drift guard for active popup
        if (active)
        {
            if (editor.Session != sessionId || editor.VehicleUndoCount != expectedVehicleUndoCount)
            {
                Close();
            }
            else if (expectedMeshEditorPtr != IntPtr.Zero)
            {
                var cur = Hotkeys.Current ?? PanelSections.Active<PlateStructureEditor>();
                int curMeshUndo = cur != null && cur.Pointer == expectedMeshEditorPtr
                    ? (cur.opControl?.TryCast<global::Operations.OperationController>()?.UndoCount ?? -1)
                    : -1;
                if (curMeshUndo >= 0 && expectedMeshUndoCount >= 0 && curMeshUndo > expectedMeshUndoCount)
                {
                    Close();
                }
            }
        }

        // 3. Drain deferred OnGUI actions cleanly on Update()
        if (active && pendingRevert)
        {
            pendingRevert = false;
            if (editor.VehicleUndoCount == expectedVehicleUndoCount)
                editor.RequestVehicleUndo();
            Close();
            return;
        }
        if (active && pendingFastOpt is { } fastOpt)
        {
            pendingFastOpt = null;
            if (TryFastSeamRebuild(fastOpt))
                SyncShapeToolsFromOpt(fastOpt);
            else
                pendingReapplyOpt = fastOpt;
        }
        if (active && !waitingForUndo && pendingReapplyOpt is { } nextOpt && !editor.OperationInProgress && !editor.IsBusy)
        {
            pendingReapplyOpt = null;
            BeginReapplyFull(nextOpt);
        }

        // Inline keyboard capture for numeric typing (zero GUI.TextField)
        if (active && typingField != FieldId.None && Keyboard.current is { } kb)
        {
            if (kb.escapeKey.wasPressedThisFrame)
            {
                typingField = FieldId.None;
                typingBuf.Clear();
            }
            else if (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame)
            {
                CommitTypedField();
            }
            else if (kb.backspaceKey.wasPressedThisFrame)
            {
                typingBuf.Backspace();
            }
            else if (kb.minusKey.wasPressedThisFrame || kb.numpadMinusKey.wasPressedThisFrame)
            {
                typingBuf.ToggleSign();
            }
            else if (kb.periodKey.wasPressedThisFrame || kb.numpadPeriodKey.wasPressedThisFrame)
            {
                typingBuf.AppendDot();
            }
            else
            {
                for (int d = 0; d <= 9; d++)
                {
                    Key digitKey = (Key)((int)Key.Digit0 + d);
                    Key numKey = (Key)((int)Key.Numpad0 + d);
                    if (kb[digitKey].wasPressedThisFrame || kb[numKey].wasPressedThisFrame)
                        typingBuf.AppendDigit((char)('0' + d));
                }
            }
        }
        else if (active && Keyboard.current?.escapeKey.wasPressedThisFrame == true)
        {
            Close();
        }

        UpdatePreviewCache(editor);
    }

    static void CommitTypedField()
    {
        var field = typingField;
        typingField = FieldId.None;
        var (min, max) = FieldRange(field);
        if (typingBuf.TryParse(min, max, out float parsed))
            ApplyFieldValue(field, parsed);
        typingBuf.Clear();
    }

    static (float Min, float Max) FieldRange(FieldId f) => f switch
    {
        FieldId.Clearance => (-50f, 100f),
        FieldId.CastRadius => (5f, 150f),
        FieldId.CastSegments => (1f, 4f),
        FieldId.CastSmooth => (0f, 100f),
        _ => (0f, 100f),
    };

    static float GetFieldValue(FieldId f) => f switch
    {
        FieldId.Clearance => opt.ClearanceMeters * 1000f,
        FieldId.CastRadius => opt.CastRadiusMeters * 1000f,
        FieldId.CastSegments => opt.CastSegments,
        FieldId.CastSmooth => opt.CastSmooth * 100f,
        _ => 0f,
    };

    static float FieldDefault(FieldId f) => f switch
    {
        FieldId.Clearance => 0f,
        FieldId.CastRadius => 25f,
        FieldId.CastSegments => 2f,
        FieldId.CastSmooth => 50f,
        _ => 0f,
    };

    static void ApplyFieldValue(FieldId f, float val)
    {
        var (min, max) = FieldRange(f);
        val = Math.Clamp(val, min, max);
        switch (f)
        {
            case FieldId.Clearance:
                val = MathF.Round(val * 2f) / 2f;
                ApplyOptionChange(opt with { ClearanceMeters = val / 1000f }, fastEligible: false);
                break;
            case FieldId.CastRadius:
                val = MathF.Round(val);
                ApplyOptionChange(opt with { CastRadiusMeters = val / 1000f }, fastEligible: true);
                break;
            case FieldId.CastSegments:
                ApplyOptionChange(opt with { CastSegments = Math.Clamp((int)MathF.Round(val), 1, 4) }, fastEligible: true);
                break;
            case FieldId.CastSmooth:
                val = MathF.Round(val);
                ApplyOptionChange(opt with { CastSmooth = val / 100f }, fastEligible: true);
                break;
        }
    }

    static PlateStructure? StructureOf(VehicleObject obj)
    {
        foreach (var c in DesignEditor.Each(obj.Components))
            if (c?.TryCast<PlateStructure>() is { Mesh: { EditMesh: not null } } ps) return ps;
        return null;
    }

    static CachedMeshGeo? GetCachedEditMesh(PlateStructure structure)
    {
        var mesh = structure.Mesh?.EditMesh;
        if (mesh == null) return null;
        IntPtr ptr = mesh.Pointer;
        int vc = mesh.vertices.Count;
        int fc = mesh.faces.Count;
        if (vc < 3 || fc < 1) return null;
        if (previewMeshCache.TryGetValue(ptr, out var hit) && hit.VertCount == vc && hit.FaceCount == fc)
            return hit;

        var verts = new List<Num>(vc);
        var vMap = new Dictionary<IntPtr, int>(vc);
        var rawVerts = mesh.vertices;
        for (int i = 0; i < vc; i++)
        {
            var v = rawVerts[i];
            if (v == null || v.HasFlag(ElementFlags.Delete)) continue;
            vMap[v.Pointer] = verts.Count;
            var p = v.position;
            verts.Add(new Num(p.x, p.y, p.z));
        }

        var faces = new List<int[]>(fc);
        var rawFaces = mesh.faces;
        for (int i = 0; i < fc; i++)
        {
            var f = rawFaces[i];
            if (f == null || f.HasFlag(ElementFlags.Delete) || f.vertexCount < 3) continue;
            var corners = new int[f.vertexCount];
            var loop = f.firstLoop;
            bool ok = true;
            for (int k = 0; k < f.vertexCount; k++, loop = loop?.next)
            {
                if (loop?.vertex == null || !vMap.TryGetValue(loop.vertex.Pointer, out int idx)) { ok = false; break; }
                corners[k] = idx;
            }
            if (ok) faces.Add(corners);
        }

        if (previewMeshCache.Count > 64) previewMeshCache.Clear();
        var geo = new CachedMeshGeo(vc, fc, verts, faces);
        previewMeshCache[ptr] = geo;
        return geo;
    }

    static List<Num> TransformToWorld(PlateStructure structure, List<Num> localVerts)
    {
        Vector3 o = structure.StructureToWorldSpace(Vector3.zero);
        Vector3 ex = structure.StructureToWorldSpace(Vector3.right) - o;
        Vector3 ey = structure.StructureToWorldSpace(Vector3.up) - o;
        Vector3 ez = structure.StructureToWorldSpace(Vector3.forward) - o;
        var world = new List<Num>(localVerts.Count);
        for (int i = 0; i < localVerts.Count; i++)
        {
            var p = localVerts[i];
            world.Add(new Num(
                o.x + ex.x * p.X + ey.x * p.Y + ez.x * p.Z,
                o.y + ex.y * p.X + ey.y * p.Y + ez.y * p.Z,
                o.z + ex.z * p.X + ey.z * p.Y + ez.z * p.Z));
        }
        return world;
    }

    static int HashStructureTransform(int hash, int id, PlateStructure structure)
    {
        Vector3 o = structure.StructureToWorldSpace(Vector3.zero);
        Vector3 ex = structure.StructureToWorldSpace(Vector3.right) - o;
        Vector3 ey = structure.StructureToWorldSpace(Vector3.up) - o;
        Vector3 ez = structure.StructureToWorldSpace(Vector3.forward) - o;
        return HashCode.Combine(hash, id,
            MathF.Round(o.x * 1000f), MathF.Round(o.y * 1000f), MathF.Round(o.z * 1000f),
            MathF.Round((ex.x + ey.y + ez.z) * 1000f),
            MathF.Round((ex.y + ey.z + ez.x) * 1000f));
    }

    static void UpdatePreviewCache(DesignEditor editor)
    {
        bool explicitReq = Time.frameCount - previewRequestFrame <= 2;
        bool shapeTabAuto = !active && InspectorWorkspace.IsShapeTabActive;
        bool wantPreview = explicitReq || shapeTabAuto || (active && opt.KeepCutter);
        if (!wantPreview || editor.IsBusy)
        {
            if (previewSegments.Count > 0) { previewSegments.Clear(); previewKey = ""; }
            return;
        }

        // Throttle passive Shape-tab preview checks to 8 Hz; explicit hover & active KeepCutter remain immediate.
        if (!active && !explicitReq)
        {
            if (Time.unscaledTime < nextPassivePreviewAt) return;
            nextPassivePreviewAt = Time.unscaledTime + 0.125f;
        }

        int cutterId = -1;
        List<int> tgtIds;
        float clearMm;
        if (active)
        {
            if (!opt.KeepCutter) { previewSegments.Clear(); return; }
            cutterId = addonVuid;
            tgtIds = targets;
            clearMm = opt.ClearanceMeters * 1000f;
        }
        else
        {
            var picked = editor.SelectedParts();
            if (picked.Count == 0 || (!explicitReq && picked.Count < 2))
            {
                if (previewSegments.Count > 0) { previewSegments.Clear(); previewKey = ""; }
                return;
            }
            int last = picked[^1];
            var addons = editor.SelectedParts(Conversion.AddonGuid);
            if (!addons.Contains(last))
            {
                if (previewSegments.Count > 0) { previewSegments.Clear(); previewKey = ""; }
                return;
            }
            cutterId = last;
            tgtIds = picked.Where(v => v != last).ToList();
            clearMm = ShapeTools.ClearanceMm;
        }

        int targetsHash = tgtIds.Count;
        for (int i = 0; i < tgtIds.Count; i++) targetsHash = HashCode.Combine(targetsHash, tgtIds[i]);
        int undoCount = editor.Core?.Editor?.ops?.UndoCount ?? -1;
        var resKey = new ResolvedPreviewKey(editor.Session, cutterId, targetsHash, undoCount, VehicleSceneCache.Generation);

        if (resolvedPreviewKey is not { } prevRes || !prevRes.Equals(resKey))
        {
            cachedCutterStructs.Clear();
            cachedTargetStructs.Clear();
            resolvedPreviewKey = resKey;

            // Locate live cutter PlateStructure + mirror images + target PlateStructure(s) — ZERO Snapshot()!
            VehicleObject? cutterObj = null;
            PlateStructure? cutterStruct = null;
            var allParts = editor.AllParts();
            var byVuid = new Dictionary<int, VehicleObject>();
            foreach (var part in allParts)
            {
                if (part == null) continue;
                int v = (int)part.VUID;
                byVuid[v] = part;
                if (v == cutterId) cutterObj = part;
            }
            if (cutterObj != null && (cutterStruct = StructureOf(cutterObj)) != null)
            {
                IntPtr cutterMeshPtr = cutterStruct.Mesh.Pointer;
                cachedCutterStructs.Add((cutterId, cutterStruct));
                var cutterPtrSet = new HashSet<IntPtr> { cutterStruct.Pointer };

                // Include mirrored twin or center-mirrored image sharing the cutter's live mesh
                if (cutterObj.GetComponent<VehicleTransform>()?.Mirror?.VehicleObject is { } twinObj
                    && StructureOf(twinObj) is { } twinStruct && cutterPtrSet.Add(twinStruct.Pointer))
                {
                    cachedCutterStructs.Add(((int)twinObj.VUID, twinStruct));
                }
                foreach (var part in allParts)
                {
                    if (part == null || part.Pointer == cutterObj.Pointer) continue;
                    if (StructureOf(part) is { } ps && ps.Mesh.Pointer == cutterMeshPtr && cutterPtrSet.Add(ps.Pointer))
                        cachedCutterStructs.Add(((int)part.VUID, ps));
                }

                // Resolve target structure(s): other selected PlateStructures, or cutter's parent structure
                var targetPtrSet = new HashSet<IntPtr>();
                if (tgtIds.Count > 0)
                {
                    foreach (int tv in tgtIds)
                    {
                        if (byVuid.TryGetValue(tv, out var tobj) && StructureOf(tobj) is { } tps
                            && !cutterPtrSet.Contains(tps.Pointer) && targetPtrSet.Add(tps.Pointer))
                        {
                            cachedTargetStructs.Add((tv, tps));
                        }
                    }
                }
                else
                {
                    var curT = cutterObj.GetComponent<VehicleTransform>()?.Parent;
                    while (curT != null)
                    {
                        if (curT.VehicleObject is { } parentObj && StructureOf(parentObj) is { } pps
                            && !cutterPtrSet.Contains(pps.Pointer) && targetPtrSet.Add(pps.Pointer))
                        {
                            cachedTargetStructs.Add(((int)parentObj.VUID, pps));
                            break;
                        }
                        curT = curT.Parent;
                    }
                }
            }
        }

        if (cachedCutterStructs.Count == 0 || cachedTargetStructs.Count == 0) { previewSegments.Clear(); return; }
        var cutterStructs = cachedCutterStructs;
        var targetStructs = cachedTargetStructs;

        // Transform + mesh-version hash so idle frames cost 0.00 ms
        int matHash = 17;
        foreach (var (id, ps) in cutterStructs)
        {
            matHash = HashStructureTransform(matHash, id, ps);
            if (ps.Mesh?.EditMesh is { } em)
                matHash = HashCode.Combine(matHash, em.Pointer, em.vertices.Count, em.faces.Count);
        }
        foreach (var (id, ps) in targetStructs)
        {
            matHash = HashStructureTransform(matHash, id, ps);
            if (ps.Mesh?.EditMesh is { } em)
                matHash = HashCode.Combine(matHash, em.Pointer, em.vertices.Count, em.faces.Count);
        }

        string key = $"{editor.Session}|{cutterId}|{targetStructs.Count}|{matHash}|{clearMm:0.#}";
        if (key == previewKey || Time.unscaledTime < nextPreviewComputeAt) return;

        previewKey = key;
        nextPreviewComputeAt = Time.unscaledTime + 0.04f;
        try
        {
            var segs = new List<(Num A, Num B)>();
            foreach (var (_, cStruct) in cutterStructs)
            {
                var cGeo = GetCachedEditMesh(cStruct);
                if (cGeo == null) continue;
                var cWorld = TransformToWorld(cStruct, cGeo.LocalVerts);
                if (MathF.Abs(clearMm) > 0.05f)
                    cWorld = BooleanSeamMath.OffsetSolid(cWorld, cGeo.Faces, clearMm / 1000f);

                foreach (var (_, tStruct) in targetStructs)
                {
                    var tGeo = GetCachedEditMesh(tStruct);
                    if (tGeo == null) continue;
                    var tWorld = TransformToWorld(tStruct, tGeo.LocalVerts);
                    var hit = MeshCut.IntersectionSegments(tWorld, tGeo.Faces, cWorld, cGeo.Faces);
                    if (hit.Count > 0) segs.AddRange(hit);
                }
            }
            previewSegments = segs;
        }
        catch
        {
            previewSegments.Clear();
        }
    }

    // ---------- OnGUI Rendering ----------

    static void EnsureStyles()
    {
        titleStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 12, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft };
        titleStyle.normal.textColor = SprocketGlTheme.Amber;
        subStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 10, alignment = TextAnchor.MiddleLeft };
        subStyle.normal.textColor = SprocketGlTheme.Dim;
        labelStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, alignment = TextAnchor.MiddleLeft };
        labelStyle.normal.textColor = SprocketGlTheme.Ink;
        valueStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
        valueStyle.normal.textColor = SprocketGlTheme.Ink;
        btnStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
        btnStyle.normal.textColor = SprocketGlTheme.Ink;
        noticeStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 10, alignment = TextAnchor.MiddleCenter };
        noticeStyle.normal.textColor = SprocketGlTheme.Error;
    }

    internal static void Draw()
    {
        DrawPreview3D();
        if (!active) return;
        EnsureStyles();
        DrawPopup();
    }

    static void DrawPreview3D()
    {
        if (previewSegments.Count == 0 || Event.current?.type != EventType.Repaint) return;
        if (Camera.main is not { } cam || !SprocketGlTheme.EnsureMaterial()) return;

        float near = cam.nearClipPlane * 1.01f;
        bool begun = false, pushed = false;
        try
        {
            GL.PushMatrix(); pushed = true;
            GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
            if (!SprocketGlTheme.BeginGlPass()) return;
            GL.Begin(GL.LINES); begun = true;
            GL.Color(SprocketGlTheme.Amber);
            for (int i = 0; i < previewSegments.Count; i++)
            {
                var (na, nb) = previewSegments[i];
                Vector3 wa = new(na.X, na.Y, na.Z);
                Vector3 wb = new(nb.X, nb.Y, nb.Z);
                Vector3 pa = cam.WorldToScreenPoint(wa);
                Vector3 pb = cam.WorldToScreenPoint(wb);
                if (pa.z < near && pb.z < near) continue;
                if (pa.z < near)
                {
                    float t = (near - pa.z) / Math.Max(1e-5f, pb.z - pa.z);
                    pa = cam.WorldToScreenPoint(Vector3.Lerp(wa, wb, t));
                }
                else if (pb.z < near)
                {
                    float t = (near - pb.z) / Math.Max(1e-5f, pa.z - pb.z);
                    pb = cam.WorldToScreenPoint(Vector3.Lerp(wb, wa, t));
                }
                if (!float.IsFinite(pa.x) || !float.IsFinite(pa.y) || !float.IsFinite(pb.x) || !float.IsFinite(pb.y)) continue;
                GL.Vertex3(pa.x, Screen.height - pa.y, 0);
                GL.Vertex3(pb.x, Screen.height - pb.y, 0);
            }
        }
        finally
        {
            if (begun) GL.End();
            if (pushed) GL.PopMatrix();
        }
    }

    static void DrawPopup()
    {
        bool isCast = opt.Mode == AddonEdits.BooleanMode.CastWeld;
        bool isUnionLike = opt.Mode == AddonEdits.BooleanMode.Union || isCast;
        bool hasNotice = !string.IsNullOrEmpty(statusNotice) && Time.unscaledTime <= statusNoticeUntil;

        int rowCount = collapsed ? 0 : (isCast ? 10 : isUnionLike ? 6 : 4);
        float w = 318f;
        float headerH = 28f;
        float subH = collapsed ? 0f : 18f;
        float rowH = 26f;
        float h = headerH + subH + (collapsed ? 0f : rowCount * rowH + 10f + (hasNotice ? 18f : 0f));

        if (popupPos.x < 0f)
            popupPos = new Vector2((Screen.width - w) * 0.5f, Screen.height - h - 205f);
        popupPos.x = Math.Clamp(popupPos.x, 8f, Math.Max(8f, Screen.width - w - 8f));
        popupPos.y = Math.Clamp(popupPos.y, 8f, Math.Max(8f, Screen.height - h - 8f));

        var win = new Rect(popupPos.x, popupPos.y, w, h);
        var header = new Rect(win.x, win.y, win.width, headerH);
        var collapseBtn = new Rect(win.xMax - 80f, win.y + 3f, 22f, 22f);
        var revertBtn = new Rect(win.xMax - 54f, win.y + 3f, 22f, 22f);
        var closeBtn = new Rect(win.xMax - 28f, win.y + 3f, 22f, 22f);

        var ev = Event.current;
        Vector2 mp = ev?.mousePosition ?? Vector2.zero;
        if (win.Contains(mp) || draggingHeader || scrubbingField != FieldId.None)
        {
            PointerOver = true;
            InputShield.Claim();
        }

        // Header interactions
        if (ev != null)
        {
            if (ev.type == EventType.MouseDown && ev.button == 0)
            {
                if (closeBtn.Contains(mp)) { Close(); ev.Use(); return; }
                if (revertBtn.Contains(mp)) { RevertAndClose(); ev.Use(); return; }
                if (collapseBtn.Contains(mp)) { collapsed = !collapsed; ev.Use(); return; }
                if (header.Contains(mp)) { draggingHeader = true; headerDragOffset = mp - popupPos; ev.Use(); }
            }
            else if (ev.type == EventType.MouseDown && ev.button == 1 && header.Contains(mp))
            {
                popupPos = new Vector2(-1f, -1f);
                ev.Use();
            }
            else if (ev.type == EventType.MouseDrag && draggingHeader)
            {
                popupPos = mp - headerDragOffset;
                ev.Use();
            }
            else if (ev.type == EventType.MouseUp && draggingHeader)
            {
                draggingHeader = false;
                ev.Use();
            }
        }

        // Panel frame
        if (ev?.type == EventType.Repaint && SprocketGlTheme.EnsureMaterial())
        {
            bool pushed = false;
            try
            {
                GL.PushMatrix(); pushed = true;
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(win, SprocketGlTheme.Back);
                    SprocketGlTheme.DrawQuad(header, SprocketGlTheme.Raised);
                    SprocketGlTheme.DrawRectOutline(win, SprocketGlTheme.Amber);
                    SprocketGlTheme.DrawQuad(collapseBtn, collapseBtn.Contains(mp) ? SprocketGlTheme.Hover : SprocketGlTheme.Field);
                    SprocketGlTheme.DrawQuad(revertBtn, revertBtn.Contains(mp) ? SprocketGlTheme.Hover : SprocketGlTheme.Field);
                    SprocketGlTheme.DrawQuad(closeBtn, closeBtn.Contains(mp) ? SprocketGlTheme.Hover : SprocketGlTheme.Field);
                }
            }
            finally { if (pushed) GL.PopMatrix(); }
        }

        SprocketGlTheme.WithCleanGuiColor(() =>
        {
            GUI.Label(new Rect(win.x + 10f, win.y, win.width - 96f, headerH), "BOOLEAN", titleStyle);
            GUI.Label(collapseBtn, collapsed ? "▸" : "▾", btnStyle);
            GUI.Label(revertBtn, "↺", btnStyle);
            GUI.Label(closeBtn, "×", btnStyle);

            if (collapsed) return;

            string sub = primaryTargetVuid >= 0
                ? $"Part #{addonVuid} → Part #{primaryTargetVuid}"
                  + (!string.IsNullOrEmpty(topologyDeltaText) ? $" · {topologyDeltaText}" : "")
                  + (seamEdgeCount > 0 ? $" · {seamEdgeCount} seam" : "")
                : $"Part #{addonVuid} · {ModeNames[(int)opt.Mode]}";
            GUI.Label(new Rect(win.x + 10f, win.y + headerH, w - 20f, subH), sub, subStyle);

            float y = win.y + headerH + subH + 4f;
            float rx = win.x + 10f;
            float rw = w - 20f;

            // 1. Operation cycler
            if (DrawCycleRow(rx, y, rw, "Operation", ModeNames[(int)opt.Mode], mp, ev, out int modeDir))
            {
                int nextIdx = ((int)opt.Mode + modeDir + ModeNames.Length) % ModeNames.Length;
                ApplyOptionChange(opt with { Mode = (AddonEdits.BooleanMode)nextIdx }, fastEligible: false);
            }
            y += rowH;

            // 2. Clearance (mm)
            DrawScrubRow(rx, y, rw, "Clearance", FieldId.Clearance, $"{opt.ClearanceMeters * 1000f:+0.#;-0.#;0} mm", 5f, 1f, 20f, mp, ev);
            y += rowH;

            // Cast Weld rows (<2 ms fast path!)
            if (isCast)
            {
                if (DrawCycleRow(rx, y, rw, "Weld profile", ProfileNames[(int)opt.WeldProfile], mp, ev, out int profDir))
                {
                    int nextProf = ((int)opt.WeldProfile + profDir + ProfileNames.Length) % ProfileNames.Length;
                    ApplyOptionChange(opt with { WeldProfile = (BooleanSeamMath.CastWeldProfile)nextProf }, fastEligible: true);
                }
                y += rowH;

                DrawScrubRow(rx, y, rw, "Cast blend", FieldId.CastRadius, $"{opt.CastRadiusMeters * 1000f:0} mm", 5f, 1f, 25f, mp, ev);
                y += rowH;

                DrawScrubRow(rx, y, rw, "Cast segs", FieldId.CastSegments, opt.CastSegments.ToString(), 1f, 1f, 1f, mp, ev);
                y += rowH;

                DrawScrubRow(rx, y, rw, "Cast smooth", FieldId.CastSmooth, $"{opt.CastSmooth * 100f:0}%", 10f, 2f, 25f, mp, ev);
                y += rowH;
            }

            // Faces fill cycler (all 5 Boolean modes including Auto Smart)
            int fillIdx = Math.Clamp((int)opt.FillMode, 0, Fill.BooleanModeNames.Length - 1);
            if (DrawCycleRow(rx, y, rw, "Faces fill", Fill.BooleanModeNames[fillIdx], mp, ev, out int fillDir))
            {
                int nextFill = (fillIdx + fillDir + Fill.BooleanModeNames.Length) % Fill.BooleanModeNames.Length;
                ApplyOptionChange(opt with { FillMode = (Fill.Mode)nextFill }, fastEligible: false);
            }
            y += rowH;

            // Clean slivers & Select seam (Union / CastWeld)
            if (isUnionLike)
            {
                if (DrawToggleRow(rx, y, rw, "Clean slivers", opt.CleanSlivers, mp, ev))
                {
                    if (Plugin.BooleanCleanSlivers != null) Plugin.BooleanCleanSlivers.Value = !opt.CleanSlivers;
                    ApplyOptionChange(opt with { CleanSlivers = !opt.CleanSlivers }, fastEligible: true);
                }
                y += rowH;

                if (DrawToggleRow(rx, y, rw, "Select seam", opt.SelectSeam, mp, ev))
                {
                    bool nextSel = !opt.SelectSeam;
                    if (Plugin.BooleanSelectSeam != null) Plugin.BooleanSelectSeam.Value = nextSel;
                    opt = opt with { SelectSeam = nextSel };
                }
                y += rowH;
            }

            // Keep cutter (live!)
            if (DrawToggleRow(rx, y, rw, "Keep cutter", opt.KeepCutter, mp, ev))
            {
                ApplyOptionChange(opt with { KeepCutter = !opt.KeepCutter }, fastEligible: false);
            }
            y += rowH;

            if (hasNotice)
                GUI.Label(new Rect(rx, y + 2f, rw, 16f), statusNotice, noticeStyle);
        });
    }

    static bool DrawCycleRow(float x, float y, float w, string label, string value, Vector2 mp, Event? ev, out int dir)
    {
        dir = 0;
        var field = new Rect(x + 104f, y + 2f, w - 104f, 22f);
        var prevBtn = new Rect(field.x, field.y, 22f, field.height);
        var nextBtn = new Rect(field.xMax - 22f, field.y, 22f, field.height);
        bool hov = field.Contains(mp);

        if (ev?.type == EventType.Repaint && SprocketGlTheme.EnsureMaterial())
        {
            bool pushed = false;
            try
            {
                GL.PushMatrix(); pushed = true;
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(field, hov ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
                    SprocketGlTheme.DrawQuad(prevBtn, prevBtn.Contains(mp) ? SprocketGlTheme.Hover : SprocketGlTheme.Field);
                    SprocketGlTheme.DrawQuad(nextBtn, nextBtn.Contains(mp) ? SprocketGlTheme.Hover : SprocketGlTheme.Field);
                    SprocketGlTheme.DrawRectOutline(field, hov ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);
                }
            }
            finally { if (pushed) GL.PopMatrix(); }
        }

        GUI.Label(new Rect(x, y, 100f, 24f), label, labelStyle);
        GUI.Label(prevBtn, "‹", btnStyle);
        GUI.Label(nextBtn, "›", btnStyle);
        GUI.Label(new Rect(prevBtn.xMax, field.y, nextBtn.xMin - prevBtn.xMax, field.height), value, valueStyle);

        if (ev?.type == EventType.MouseDown && ev.button == 0 && hov)
        {
            dir = prevBtn.Contains(mp) ? -1 : 1;
            ev.Use();
            return true;
        }
        return false;
    }

    static bool DrawToggleRow(float x, float y, float w, string label, bool isOn, Vector2 mp, Event? ev)
    {
        var field = new Rect(x + 104f, y + 2f, w - 104f, 22f);
        bool hov = field.Contains(mp);
        if (ev?.type == EventType.Repaint && SprocketGlTheme.EnsureMaterial())
        {
            bool pushed = false;
            try
            {
                GL.PushMatrix(); pushed = true;
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(field, isOn ? SprocketGlTheme.AmberFill : hov ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
                    SprocketGlTheme.DrawRectOutline(field, (isOn || hov) ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);
                }
            }
            finally { if (pushed) GL.PopMatrix(); }
        }
        GUI.Label(new Rect(x, y, 100f, 24f), label, labelStyle);
        GUI.Label(field, isOn ? "ON" : "OFF", valueStyle);
        if (ev?.type == EventType.MouseDown && ev.button == 0 && hov)
        {
            ev.Use();
            return true;
        }
        return false;
    }

    static void DrawScrubRow(float x, float y, float w, string label, FieldId fieldId, string formatted, float stepNormal, float stepFine, float stepCoarse, Vector2 mp, Event? ev)
    {
        var field = new Rect(x + 104f, y + 2f, w - 104f, 22f);
        var minusBtn = new Rect(field.x, field.y, 22f, field.height);
        var plusBtn = new Rect(field.xMax - 22f, field.y, 22f, field.height);
        var bar = new Rect(minusBtn.xMax, field.y, plusBtn.xMin - minusBtn.xMax, field.height);

        var (min, max) = FieldRange(fieldId);
        float curVal = GetFieldValue(fieldId);
        float norm01 = ToolPopupMath.Normalized01(curVal, min, max);
        bool isTyping = typingField == fieldId;
        bool isScrubbing = scrubbingField == fieldId;
        bool hov = field.Contains(mp);

        if (ev?.type == EventType.Repaint && SprocketGlTheme.EnsureMaterial())
        {
            bool pushed = false;
            try
            {
                GL.PushMatrix(); pushed = true;
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                    SprocketGlTheme.DrawScrubber(field, norm01, hov, isScrubbing, isTyping, minusBtn.Contains(mp), plusBtn.Contains(mp));
            }
            finally { if (pushed) GL.PopMatrix(); }
        }

        GUI.Label(new Rect(x, y, 100f, 24f), label, labelStyle);
        GUI.Label(minusBtn, "-", btnStyle);
        GUI.Label(plusBtn, "+", btnStyle);
        string shown = isTyping ? typingBuf.Text + "|" : formatted;
        GUI.Label(bar, shown, valueStyle);

        if (ev == null) return;
        bool shift = Keyboard.current?.shiftKey.isPressed == true;
        bool ctrl = Keyboard.current?.ctrlKey.isPressed == true;
        float step = shift ? stepFine : ctrl ? stepCoarse : stepNormal;

        if (ev.type == EventType.MouseDown && ev.button == 1 && bar.Contains(mp))
        {
            typingField = FieldId.None;
            ApplyFieldValue(fieldId, FieldDefault(fieldId));
            ev.Use();
            return;
        }
        if (ev.type == EventType.MouseDown && ev.button == 0)
        {
            if (minusBtn.Contains(mp)) { typingField = FieldId.None; ApplyFieldValue(fieldId, curVal - step); ev.Use(); return; }
            if (plusBtn.Contains(mp)) { typingField = FieldId.None; ApplyFieldValue(fieldId, curVal + step); ev.Use(); return; }
            if (bar.Contains(mp))
            {
                scrubbingField = fieldId;
                scrubStartX = mp.x;
                scrubStartVal = curVal;
                scrubMoved = false;
                ev.Use();
                return;
            }
        }
        else if (ev.type == EventType.MouseDrag && scrubbingField == fieldId)
        {
            float dx = mp.x - scrubStartX;
            if (MathF.Abs(dx) >= 4f) scrubMoved = true;
            if (scrubMoved)
            {
                float span = max - min;
                float mult = shift ? 0.2f : ctrl ? 2.5f : 1f;
                float nextVal = Math.Clamp(scrubStartVal + (dx / Math.Max(80f, bar.width)) * span * mult, min, max);
                // Live <2 ms scrub for fast-eligible Cast Weld fields
                bool fast = fieldId is FieldId.CastRadius or FieldId.CastSegments or FieldId.CastSmooth;
                if (fast) ApplyFieldValue(fieldId, nextVal);
            }
            ev.Use();
            return;
        }
        else if (ev.type == EventType.MouseUp && ev.button == 0 && scrubbingField == fieldId)
        {
            float dx = mp.x - scrubStartX;
            scrubbingField = FieldId.None;
            if (!scrubMoved)
            {
                // Click (< 4px) enters inline number typing
                typingField = fieldId;
                typingBuf.Clear();
            }
            else if (fieldId == FieldId.Clearance)
            {
                float span = max - min;
                float mult = shift ? 0.2f : ctrl ? 2.5f : 1f;
                ApplyFieldValue(fieldId, Math.Clamp(scrubStartVal + (dx / Math.Max(80f, bar.width)) * span * mult, min, max));
            }
            ev.Use();
            return;
        }
        else if (ev.type == EventType.ScrollWheel && hov)
        {
            int dir = ev.delta.y < 0 ? 1 : -1;
            ApplyFieldValue(fieldId, curVal + dir * step);
            ev.Use();
        }
    }
}
