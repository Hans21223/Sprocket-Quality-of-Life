using System.Globalization;
using System.Text.Json.Nodes;
using Sprocket.Vehicles;
using UnityEngine;
using UnityEngine.InputSystem;
using Num = System.Numerics.Vector3;
using Matrix = System.Numerics.Matrix4x4;

namespace SprocketQoL;

/// PartPatterns 2.0: Live 3D Amber wireframe cloner with a compact draggable Battle-Editor floating popup.
/// - Non-turret arrays use `< 20 ms` in-place `CreateReplicaPoolInPlace` + `< 0.5 ms` live `UpdateReplicaPoolTransforms`
///   with full Ctrl+Z / Ctrl+Y undo.
/// - Turret-ring arrays fall back cleanly to `RequestEdit` so `Guarded()` repairs turret links.
/// - Never calls `InputLease.Take`; camera orbit/pan/zoom stay 100% free via `InputShield.Claim()` on hover only.
/// - Pure `SprocketGlTheme` GL + `GUI.Label` + `Keyboard.current` (zero stripped IMGUI calls).
internal static class PartPatterns
{
    enum FieldId
    {
        None = 0,
        Copies = 1,
        StepX = 2,
        StepY = 3,
        StepZ = 4,
        Sweep = 5,
        Radius = 6,
    }

    static readonly string[] AxisNames = { "X", "Y", "Z" };
    static readonly string[] CenterNames = { "Selection", "Parent", "Vehicle X=0" };

    // Persisted settings (kept compatible with ToolSettings)
    static int count = 4, axis = 1;
    static float x = 0.25f, y, z, sweep = 360f, radius = 1f, centreX, centreY, centreZ;
    static bool radial, rotate = true;
    static int centerMode; // 0 = Selection, 1 = Parent, 2 = Vehicle X=0

    // Active session state
    static bool open;
    static string source = "", message = "";
    static int[] selection = Array.Empty<int>();
    static int[] rootSelection = Array.Empty<int>();
    static readonly Dictionary<int, (int ParentVuid, Matrix OrigWorld, Matrix InvParentWorld)> rootInfo = new();
    static bool hasTurretRing;
    static IntPtr target;
    static int partCount;
    static Num pivot, parentPivot;
    static Matrix[] transforms = Array.Empty<Matrix>();

    // Live 3D wireframe ghost geometry (vehicle space, precomputed on Open)
    static readonly List<Vector3> ghostVerts = new();
    static readonly List<int[]> ghostFaces = new();
    static UnityEngine.Matrix4x4 vehicleToWorld = UnityEngine.Matrix4x4.identity;

    // Live in-place ReplicaPool state (for non-turret arrays)
    static DesignEditor.ReplicaPool? activePool;
    static bool pendingApply;
    static bool pendingPoolUpdate;
    static bool pendingPoolRecreate;
    static bool waitingForUndo;
    static int undoBeforeCount = -1;
    static int undoWaitFrames;

    // Draggable Battle-Editor popup state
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

    static GUIStyle? titleStyle, subStyle, labelStyle, valueStyle, btnStyle, noticeStyle;

    internal static bool IsOpen => open;
    internal static bool BlocksInput => false; // Camera orbit/pan/zoom stay 100% free!
    internal static bool PointerOver { get; private set; }
    internal static bool BlocksHotkeys => open && typingField != FieldId.None;
    internal static IReadOnlyList<Matrix> PreviewTransforms => transforms;
    internal static string SourceJson => source;
    internal static IReadOnlyList<int> SelectedPartIds => selection;

    static PartPatterns() => ToolSettings.RegisterFields(
        typeof(PartPatterns),
        "Part patterns",
        nameof(count), nameof(axis), nameof(x), nameof(y), nameof(z),
        nameof(sweep), nameof(radius), nameof(radial), nameof(rotate));

    internal static void Open()
    {
        var editor = DesignEditor.Instance;
        if (EditorModal.BlocksInput || editor?.IsReady != true || editor.IsBusy
            || ObjTransfer.IsOpen || WorkshopLibrary.IsOpen || CommandPalette.IsOpen || QolMenu.IsOpen
            || editor.OperationInProgress || editor.CaptureBlocked())
            return;

        if (open) { Close(); return; }

        selection = editor.SelectedParts().ToArray();
        if (selection.Length == 0) { editor.Say("Select attached parts to repeat first."); return; }

        source = editor.Snapshot();
        var doc = Conversion.Parse(source);
        var objects = Conversion.Objects(doc);
        if (selection.Any(id => !objects.ContainsKey(id) || Conversion.Id(objects[id], "pvuid") < 0))
        {
            editor.Say("Select attached parts rather than the main hull.");
            return;
        }

        pivot = PartPatternMath.SelectionPivot(source, selection);
        parentPivot = PartPatternMath.ParentPivot(source, selection);
        var copy = BlueprintClipboard.Copy(source, selection);
        partCount = copy.Count;

        // Determine selection roots & check if any part/descendant is a turret ring (requires Guarded RepairTurretLinks)
        var chosen = selection.ToHashSet();
        rootSelection = selection.Where(id => !chosen.Contains(Conversion.Id(objects[id], "pvuid"))).ToArray();
        var matrices = Conversion.WorldMatrices(objects);
        rootInfo.Clear();
        foreach (int id in rootSelection)
        {
            int pvuid = Conversion.Id(objects[id], "pvuid");
            var invParent = Matrix.Identity;
            if (pvuid >= 0 && matrices.TryGetValue(pvuid, out var pm))
                Matrix.Invert(pm, out invParent);
            rootInfo[id] = (pvuid, matrices[id], invParent);
        }

        hasTurretRing = ContainsTurretRing(objects, chosen);
        BuildGhostGeometry(doc, objects, matrices, selection);
        UpdateVehicleToWorld(editor, matrices);

        centerMode = 0;
        centreX = pivot.X; centreY = pivot.Y; centreZ = pivot.Z;
        count = Math.Clamp(count, 1, 64);
        axis = Math.Clamp(axis, 0, 2);
        message = "";
        target = editor.Core!.Target.Pointer;
        activePool = null;
        pendingApply = false;
        pendingPoolUpdate = false;
        pendingPoolRecreate = false;
        waitingForUndo = false;
        typingField = FieldId.None;
        typingBuf.Clear();
        scrubbingField = FieldId.None;
        draggingHeader = false;
        open = true;

        RightClickMenu.Close();
        RecomputeTransforms();
    }

    static bool ContainsTurretRing(Dictionary<int, JsonObject> objects, HashSet<int> roots)
    {
        var queue = new Queue<int>(roots);
        var visited = new HashSet<int>(roots);
        while (queue.Count > 0)
        {
            int id = queue.Dequeue();
            if (objects.TryGetValue(id, out var o) && Conversion.GuidOf(o) == Conversion.RingGuid)
                return true;
            foreach (var (cid, co) in objects)
                if (Conversion.Id(co, "pvuid") == id && visited.Add(cid))
                    queue.Enqueue(cid);
        }
        return false;
    }

    static void BuildGhostGeometry(JsonObject doc, Dictionary<int, JsonObject> objects, Dictionary<int, Matrix> matrices, int[] selectedIds)
    {
        ghostVerts.Clear();
        ghostFaces.Clear();
        var blocks = doc["blueprints"] as JsonArray;
        var meshes = doc["meshes"] as JsonArray;

        foreach (int id in selectedIds)
        {
            if (!objects.TryGetValue(id, out var o) || !matrices.TryGetValue(id, out var w)) continue;
            var lo = new Num(float.MaxValue);
            var hi = new Num(float.MinValue);
            bool anyVerts = false;

            if (blocks != null && meshes != null && o["structureBlueprintVuid"] is JsonValue sv && sv.TryGetValue<int>(out int blockId))
            {
                var blk = blocks.FirstOrDefault(x => x?["id"]?.GetValue<int>() == blockId);
                if (blk?["blueprint"]?["bodyMeshVuid"] is JsonValue mv && mv.TryGetValue<int>(out int meshId))
                {
                    var meshNode = AddonEdits.MeshOf(meshes, meshId)?["mesh"] as JsonObject;
                    if (meshNode?["vertices"] is JsonArray raw && raw.Count >= 3)
                    {
                        var shape = AddonEdits.Shape(o, w);
                        for (int i = 0; i + 2 < raw.Count; i += 3)
                        {
                            var pt = Num.Transform(new Num(MeshCut.F(raw[i]), MeshCut.F(raw[i + 1]), MeshCut.F(raw[i + 2])), shape);
                            lo = Num.Min(lo, pt);
                            hi = Num.Max(hi, pt);
                            anyVerts = true;
                        }
                    }
                }
            }

            if (!anyVerts)
            {
                var p = w.Translation;
                lo = p - new Num(0.08f);
                hi = p + new Num(0.08f);
            }

            int b = ghostVerts.Count;
            ghostVerts.Add(new Vector3(lo.X, lo.Y, lo.Z));
            ghostVerts.Add(new Vector3(hi.X, lo.Y, lo.Z));
            ghostVerts.Add(new Vector3(hi.X, hi.Y, lo.Z));
            ghostVerts.Add(new Vector3(lo.X, hi.Y, lo.Z));
            ghostVerts.Add(new Vector3(lo.X, lo.Y, hi.Z));
            ghostVerts.Add(new Vector3(hi.X, lo.Y, hi.Z));
            ghostVerts.Add(new Vector3(hi.X, hi.Y, hi.Z));
            ghostVerts.Add(new Vector3(lo.X, hi.Y, hi.Z));

            ghostFaces.Add(new[] { b + 0, b + 1, b + 2, b + 3 });
            ghostFaces.Add(new[] { b + 4, b + 5, b + 6, b + 7 });
            ghostFaces.Add(new[] { b + 0, b + 1, b + 5, b + 4 });
            ghostFaces.Add(new[] { b + 2, b + 3, b + 7, b + 6 });
            ghostFaces.Add(new[] { b + 1, b + 2, b + 6, b + 5 });
            ghostFaces.Add(new[] { b + 3, b + 0, b + 4, b + 7 });
        }
    }

    static void UpdateVehicleToWorld(DesignEditor editor, Dictionary<int, Matrix> matrices)
    {
        vehicleToWorld = UnityEngine.Matrix4x4.identity;
        try
        {
            foreach (var obj in editor.AllParts())
            {
                int id = (int)obj.VUID;
                if (!matrices.TryGetValue(id, out var bm)) continue;
                var partLocalToWorld = obj.transform.localToWorldMatrix;
                var partInVehicle = ToUnityMatrix(bm);
                vehicleToWorld = partLocalToWorld * partInVehicle.inverse;
                return;
            }
        }
        catch { vehicleToWorld = UnityEngine.Matrix4x4.identity; }
    }

    static void Close()
    {
        open = false;
        transforms = Array.Empty<Matrix>();
        activePool = null;
        pendingApply = false;
        pendingPoolUpdate = false;
        pendingPoolRecreate = false;
        waitingForUndo = false;
        draggingHeader = false;
        scrubbingField = FieldId.None;
        typingField = FieldId.None;
        typingBuf.Clear();
        PointerOver = false;
        ToolSettings.Flush();
    }

    internal static void LeftEditor()
    {
        Close();
        target = IntPtr.Zero;
        source = "";
        selection = Array.Empty<int>();
        rootSelection = Array.Empty<int>();
        rootInfo.Clear();
        ghostVerts.Clear();
        ghostFaces.Clear();
    }

    static PartPatternMath.Options CurrentOptions() => new(
        radial ? PartPatternMath.Pattern.Radial : PartPatternMath.Pattern.Linear,
        count,
        new Num(x, y, z),
        axis == 0 ? Num.UnitX : axis == 1 ? Num.UnitY : Num.UnitZ,
        sweep,
        new Num(centreX, centreY, centreZ),
        radius,
        rotate);

    static void RecomputeTransforms()
    {
        try
        {
            if ((long)partCount * count > 5000)
                throw new ArgumentException("A pattern may add at most 5,000 parts, including attached components.");
            transforms = PartPatternMath.Transforms(CurrentOptions(), pivot);
            message = "";
        }
        catch (Exception ex)
        {
            transforms = Array.Empty<Matrix>();
            message = ex.Message;
        }
    }

    static void OnParamChanged(bool countChanged)
    {
        RecomputeTransforms();
        if (activePool != null && transforms.Length > 0)
        {
            if (countChanged || transforms.Length * rootSelection.Length != activePool.Copies.Count)
                pendingPoolRecreate = true;
            else
                pendingPoolUpdate = true;
        }
    }

    static List<DesignEditor.ReplicaPlacement> BuildReplicaPlacements()
    {
        var list = new List<DesignEditor.ReplicaPlacement>(transforms.Length * rootSelection.Length);
        foreach (var t in transforms)
        {
            foreach (int id in rootSelection)
            {
                if (!rootInfo.TryGetValue(id, out var info)) continue;
                var world = info.OrigWorld * t;
                var local = world * info.InvParentWorld;
                if (!Matrix.Decompose(local, out _, out var q, out var p)) continue;
                list.Add(new DesignEditor.ReplicaPlacement(
                    id,
                    info.ParentVuid,
                    new Vector3(p.X, p.Y, p.Z),
                    new Quaternion(q.X, q.Y, q.Z, q.W)));
            }
        }
        return list;
    }

    // ---------- Update()-deferred execution (NEVER mutate vehicle inside OnGUI) ----------

    internal static void Update()
    {
        if (!open) return;
        var editor = DesignEditor.Instance;
        if (editor?.IsReady != true || editor.Core?.Target?.Pointer != target)
        {
            Close();
            return;
        }

        // Handle inline number typing from Keyboard.current
        if (typingField != FieldId.None)
            PollTypingKeys();
        else if (Keyboard.current?.escapeKey.wasPressedThisFrame == true)
        {
            Close();
            return;
        }

        // If user externally undid or edited while a live pool was active, detach pool cleanly
        if (activePool != null && !waitingForUndo && editor.VehicleUndoCount != activePool.UndoCountAfter)
            activePool = null;

        // Pending async undo before recreating pool with a new copy count
        if (waitingForUndo)
        {
            if (editor.OperationInProgress) return;
            if (editor.VehicleUndoCount < undoBeforeCount)
            {
                if (++undoWaitFrames < 2) return;
                waitingForUndo = false;
                activePool = null;
                pendingApply = true;
            }
            else if (++undoWaitFrames > 45)
            {
                waitingForUndo = false;
                activePool = null;
                message = "Undo timed out — click Apply Pattern again.";
            }
            return;
        }

        if (pendingPoolRecreate)
        {
            pendingPoolRecreate = false;
            pendingPoolUpdate = false;
            if (activePool != null && editor.VehicleUndoCount == activePool.UndoCountAfter)
            {
                undoBeforeCount = editor.VehicleUndoCount;
                undoWaitFrames = 0;
                if (editor.RequestVehicleUndo())
                {
                    waitingForUndo = true;
                    return;
                }
            }
            activePool = null;
            pendingApply = true;
        }

        if (pendingPoolUpdate)
        {
            pendingPoolUpdate = false;
            if (activePool != null && transforms.Length > 0)
            {
                var placements = BuildReplicaPlacements();
                if (!editor.UpdateReplicaPoolTransforms(activePool, placements))
                    message = "Live update failed — click Apply Pattern.";
            }
        }

        if (pendingApply)
        {
            pendingApply = false;
            RecomputeTransforms();
            if (transforms.Length == 0 || editor.IsBusy) return;

            if (hasTurretRing)
            {
                var options = CurrentOptions();
                var ids = selection.ToArray();
                Close();
                editor.RequestEdit("Repeating parts", "Created part pattern. Restore undoes it.", json =>
                {
                    var plan = PartPatternMath.Apply(json, ids, options);
                    return new EditResult(plan.Json, plan.FocusVuid, $"added {plan.AddedParts} parts in {options.Copies} groups");
                });
                return;
            }

            var placements = BuildReplicaPlacements();
            string doneMsg = $"Created {(radial ? "radial" : "linear")} pattern ({count} copies).";
            activePool = editor.CreateReplicaPoolInPlace("Part pattern", doneMsg, placements, out string? err);
            if (activePool == null)
                message = err ?? "Could not create pattern in place.";
            else
                message = "";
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
        noticeStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 10, alignment = TextAnchor.MiddleLeft, wordWrap = true };
        noticeStyle.normal.textColor = SprocketGlTheme.Error;
    }

    internal static void Draw()
    {
        if (!open) { PointerOver = false; return; }
        DrawGhostPreview3D();
        EnsureStyles();
        DrawPopup();
    }

    static void DrawGhostPreview3D()
    {
        if (activePool != null || transforms.Length == 0 || ghostVerts.Count == 0 || Event.current?.type != EventType.Repaint) return;
        if (Camera.main is not { } cam) return;

        var tint = new Color(SprocketGlTheme.Amber.r, SprocketGlTheme.Amber.g, SprocketGlTheme.Amber.b, 0.78f);
        int perCopyEdges = Math.Max(12, 16000 / Math.Max(1, transforms.Length));
        for (int i = 0; i < transforms.Length; i++)
        {
            var mat = vehicleToWorld * ToUnityMatrix(transforms[i]);
            GeometryPreview.DrawWire(cam, ghostVerts, ghostFaces, mat, tint, perCopyEdges);
        }
    }

    static void DrawPopup()
    {
        const float W = 324f;
        const float Pad = 10f;
        const float HeaderH = 26f;
        const float SubH = 18f;
        const float RowH = 24f;
        const float Gap = 5f;
        const float FooterH = 28f;

        int rows = radial ? 7 : 6; // Mode, Copies, + mode rows
        float errH = string.IsNullOrEmpty(message) ? 0f : 30f;
        float H = HeaderH + SubH + Pad + rows * (RowH + Gap) + errH + FooterH + Pad;

        if (popupPos.x < 0f || popupPos.y < 0f)
            popupPos = new Vector2(Screen.width - W - 26f, MathF.Max(64f, (Screen.height - H) * 0.35f));

        popupPos.x = Math.Clamp(popupPos.x, 8f, MathF.Max(8f, Screen.width - W - 8f));
        popupPos.y = Math.Clamp(popupPos.y, 8f, MathF.Max(8f, Screen.height - H - 8f));

        var box = new Rect(popupPos.x, popupPos.y, W, H);
        var ev = Event.current;
        Vector2 mp = ev?.mousePosition ?? Vector2.zero;

        bool over = box.Contains(mp) || draggingHeader || scrubbingField != FieldId.None;
        PointerOver = over;
        if (over) InputShield.Claim();

        var headerRect = new Rect(box.x, box.y, W - 28f, HeaderH);
        var closeRect = new Rect(box.xMax - 26f, box.y + 2f, 24f, 22f);

        // Header drag handling
        if (ev != null)
        {
            if (ev.type == EventType.MouseDown && ev.button == 0 && headerRect.Contains(mp))
            {
                draggingHeader = true;
                headerDragOffset = mp - popupPos;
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

        // Layout rects
        float yCursor = box.y + HeaderH + SubH + 4f;
        float contentW = W - Pad * 2f;
        float labelW = 104f;
        float fieldX = box.x + Pad + labelW;
        float fieldW = contentW - labelW;

        var modeRect = new Rect(box.x + Pad, yCursor, contentW, RowH); yCursor += RowH + Gap;
        var copiesField = new Rect(fieldX, yCursor, fieldW, RowH); float copiesY = yCursor; yCursor += RowH + Gap;

        Rect stepXField = default, stepYField = default, stepZField = default, autoFitRect = default;
        float stepXY = 0f, stepYY = 0f, stepZY = 0f;
        Rect centerRect = default, axisRect = default, sweepField = default, radiusField = default, rotRect = default;
        float sweepY = 0f, radiusY = 0f;

        if (!radial)
        {
            stepXY = yCursor; stepXField = new Rect(fieldX, yCursor, fieldW, RowH); yCursor += RowH + Gap;
            stepYY = yCursor; stepYField = new Rect(fieldX, yCursor, fieldW, RowH); yCursor += RowH + Gap;
            stepZY = yCursor; stepZField = new Rect(fieldX, yCursor, fieldW, RowH); yCursor += RowH + Gap;
            autoFitRect = new Rect(box.x + Pad, yCursor, contentW, RowH); yCursor += RowH + Gap;
        }
        else
        {
            centerRect = new Rect(box.x + Pad, yCursor, contentW, RowH); yCursor += RowH + Gap;
            axisRect = new Rect(box.x + Pad, yCursor, contentW, RowH); yCursor += RowH + Gap;
            sweepY = yCursor; sweepField = new Rect(fieldX, yCursor, fieldW, RowH); yCursor += RowH + Gap;
            radiusY = yCursor; radiusField = new Rect(fieldX, yCursor, fieldW, RowH); yCursor += RowH + Gap;
            rotRect = new Rect(box.x + Pad, yCursor, contentW, RowH); yCursor += RowH + Gap;
        }

        float errY = yCursor;
        yCursor += errH;

        float btnHalf = (contentW - 6f) * 0.5f;
        var applyRect = new Rect(box.x + Pad, yCursor + 2f, activePool != null ? contentW : btnHalf + 24f, FooterH);
        var cancelRect = new Rect(applyRect.xMax + 6f, yCursor + 2f, contentW - applyRect.width - 6f, FooterH);

        // Handle button clicks & scrubbers
        if (ev != null && ev.type == EventType.MouseDown && ev.button == 0)
        {
            if (closeRect.Contains(mp)) { Close(); ev.Use(); return; }
            if (modeRect.Contains(mp)) { CommitTyping(); radial = !radial; OnParamChanged(countChanged: false); ev.Use(); }
            else if (!radial && autoFitRect.Contains(mp))
            {
                CommitTyping();
                var (sx, sy, sz) = PartPatternMath.AutoFitBoundsStep(source, selection);
                // Place auto-fit step along the dominant currently non-zero axis (defaults to X)
                float ax = MathF.Abs(x), ay = MathF.Abs(y), az = MathF.Abs(z);
                if (az > ax && az >= ay) { x = 0f; y = 0f; z = MathF.Round(sz * 1000f) / 1000f * (z < 0f ? -1f : 1f); }
                else if (ay > ax && ay > az) { x = 0f; y = MathF.Round(sy * 1000f) / 1000f * (y < 0f ? -1f : 1f); z = 0f; }
                else { x = MathF.Round(sx * 1000f) / 1000f * (x < 0f ? -1f : 1f); y = 0f; z = 0f; }
                OnParamChanged(countChanged: false);
                ev.Use();
            }
            else if (radial && centerRect.Contains(mp))
            {
                CommitTyping();
                centerMode = (centerMode + 1) % 3;
                var c = centerMode == 0 ? pivot : centerMode == 1 ? parentPivot : Num.Zero;
                centreX = c.X; centreY = c.Y; centreZ = c.Z;
                OnParamChanged(countChanged: false);
                ev.Use();
            }
            else if (radial && axisRect.Contains(mp)) { CommitTyping(); axis = (axis + 1) % 3; OnParamChanged(countChanged: false); ev.Use(); }
            else if (radial && rotRect.Contains(mp)) { CommitTyping(); rotate = !rotate; OnParamChanged(countChanged: false); ev.Use(); }
            else if (applyRect.Contains(mp))
            {
                CommitTyping();
                if (activePool != null) Close();
                else pendingApply = true;
                ev.Use();
            }
            else if (activePool == null && cancelRect.Contains(mp))
            {
                Close();
                ev.Use();
                return;
            }
        }

        HandleScrubber(ev, mp, FieldId.Copies, copiesField, count, 1f, 64f, 1f, 1f, 5f, v =>
        {
            int next = Math.Clamp((int)MathF.Round(v), 1, 64);
            if (next != count) { count = next; OnParamChanged(countChanged: true); }
        });

        if (!radial)
        {
            HandleScrubber(ev, mp, FieldId.StepX, stepXField, x * 1000f, -5000f, 5000f, 10f, 1f, 100f, v =>
            { x = MathF.Round(v) / 1000f; OnParamChanged(countChanged: false); });
            HandleScrubber(ev, mp, FieldId.StepY, stepYField, y * 1000f, -5000f, 5000f, 10f, 1f, 100f, v =>
            { y = MathF.Round(v) / 1000f; OnParamChanged(countChanged: false); });
            HandleScrubber(ev, mp, FieldId.StepZ, stepZField, z * 1000f, -5000f, 5000f, 10f, 1f, 100f, v =>
            { z = MathF.Round(v) / 1000f; OnParamChanged(countChanged: false); });
        }
        else
        {
            HandleScrubber(ev, mp, FieldId.Sweep, sweepField, sweep, -360f, 360f, 15f, 1f, 45f, v =>
            { sweep = MathF.Round(v); OnParamChanged(countChanged: false); });
            HandleScrubber(ev, mp, FieldId.Radius, radiusField, radius * 1000f, 0f, 5000f, 25f, 5f, 100f, v =>
            { radius = MathF.Round(v) / 1000f; OnParamChanged(countChanged: false); });
        }

        // GL Background Pass
        if (ev?.type == EventType.Repaint && SprocketGlTheme.EnsureMaterial())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(box, SprocketGlTheme.Back);
                    SprocketGlTheme.DrawQuad(new Rect(box.x, box.y, W, HeaderH), SprocketGlTheme.Raised);
                    SprocketGlTheme.DrawRectOutline(box, SprocketGlTheme.Edge);
                    SprocketGlTheme.DrawCornerBrackets(box, SprocketGlTheme.Amber, 8f);

                    DrawButtonGl(closeRect, closeRect.Contains(mp), accent: false);
                    DrawButtonGl(modeRect, modeRect.Contains(mp), accent: false);
                    DrawFieldGl(copiesField, mp, FieldId.Copies, ToolPopupMath.Normalized01(count, 1f, 64f));

                    if (!radial)
                    {
                        DrawFieldGl(stepXField, mp, FieldId.StepX, ToolPopupMath.Normalized01(x * 1000f, -1000f, 1000f));
                        DrawFieldGl(stepYField, mp, FieldId.StepY, ToolPopupMath.Normalized01(y * 1000f, -1000f, 1000f));
                        DrawFieldGl(stepZField, mp, FieldId.StepZ, ToolPopupMath.Normalized01(z * 1000f, -1000f, 1000f));
                        DrawButtonGl(autoFitRect, autoFitRect.Contains(mp), accent: false);
                    }
                    else
                    {
                        DrawButtonGl(centerRect, centerRect.Contains(mp), accent: false);
                        DrawButtonGl(axisRect, axisRect.Contains(mp), accent: false);
                        DrawFieldGl(sweepField, mp, FieldId.Sweep, ToolPopupMath.Normalized01(sweep, -360f, 360f));
                        DrawFieldGl(radiusField, mp, FieldId.Radius, ToolPopupMath.Normalized01(radius * 1000f, 0f, 3000f));
                        DrawButtonGl(rotRect, rotRect.Contains(mp), accent: false);
                    }

                    DrawButtonGl(applyRect, applyRect.Contains(mp), accent: true);
                    if (activePool == null) DrawButtonGl(cancelRect, cancelRect.Contains(mp), accent: false);
                }
            }
            finally { GL.PopMatrix(); }
        }

        // IMGUI Text Pass (GUI.Label only)
        SprocketGlTheme.WithCleanGuiColor(() =>
        {
            GUI.Label(new Rect(box.x + Pad, box.y + 3f, W - 44f, 20f), "ARRAY / RADIAL", titleStyle!);
            GUI.Label(closeRect, "×", btnStyle!);

            string sub = activePool != null
                ? $"LIVE · {count} copies ({partCount * count} parts) · Ctrl+Z undoes"
                : $"Preview · {count} copies ({partCount * count} added parts)";
            GUI.Label(new Rect(box.x + Pad, box.y + HeaderH + 1f, contentW, SubH), sub, subStyle!);

            GUI.Label(modeRect, radial ? "Mode:  ‹  Radial  ›" : "Mode:  ‹  Linear  ›", btnStyle!);
            DrawFieldLabels(box.x + Pad, copiesY, labelW, copiesField, "Copies", FieldId.Copies, count.ToString(CultureInfo.InvariantCulture));

            if (!radial)
            {
                DrawFieldLabels(box.x + Pad, stepXY, labelW, stepXField, "Step X (mm)", FieldId.StepX, $"{x * 1000f:0}");
                DrawFieldLabels(box.x + Pad, stepYY, labelW, stepYField, "Step Y (mm)", FieldId.StepY, $"{y * 1000f:0}");
                DrawFieldLabels(box.x + Pad, stepZY, labelW, stepZField, "Step Z (mm)", FieldId.StepZ, $"{z * 1000f:0}");
                GUI.Label(autoFitRect, "Auto-Fit Bounds", btnStyle!);
            }
            else
            {
                GUI.Label(centerRect, $"Center:  ‹  {CenterNames[centerMode]}  ›", btnStyle!);
                GUI.Label(axisRect, $"Axis:  ‹  {AxisNames[Math.Clamp(axis, 0, 2)]}  ›", btnStyle!);
                DrawFieldLabels(box.x + Pad, sweepY, labelW, sweepField, "Sweep (°)", FieldId.Sweep, $"{sweep:0}°");
                DrawFieldLabels(box.x + Pad, radiusY, labelW, radiusField, "Radius (mm)", FieldId.Radius, $"{radius * 1000f:0}");
                GUI.Label(rotRect, rotate ? "Rotate copies:  ON" : "Rotate copies:  OFF", btnStyle!);
            }

            if (!string.IsNullOrEmpty(message))
                GUI.Label(new Rect(box.x + Pad, errY, contentW, errH), message, noticeStyle!);

            GUI.Label(applyRect, activePool != null ? "Done (Keep Copies)" : "Apply Pattern", btnStyle!);
            if (activePool == null) GUI.Label(cancelRect, "Close", btnStyle!);
        });
    }

    static void DrawButtonGl(Rect r, bool hovered, bool accent)
    {
        Color fill = accent
            ? (hovered ? new Color(SprocketGlTheme.Amber.r, SprocketGlTheme.Amber.g, SprocketGlTheme.Amber.b, 0.55f) : SprocketGlTheme.AmberFill)
            : (hovered ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
        SprocketGlTheme.DrawQuad(r, fill);
        SprocketGlTheme.DrawRectOutline(r, (accent || hovered) ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);
    }

    static void DrawFieldGl(Rect field, Vector2 mp, FieldId id, float norm01)
    {
        var minus = new Rect(field.x, field.y, 22f, field.height);
        var plus = new Rect(field.xMax - 22f, field.y, 22f, field.height);
        SprocketGlTheme.DrawScrubber(
            field, norm01,
            hovered: field.Contains(mp),
            scrubbing: scrubbingField == id,
            typing: typingField == id,
            minusHover: minus.Contains(mp),
            plusHover: plus.Contains(mp));
    }

    static void DrawFieldLabels(float lx, float yPos, float lw, Rect field, string label, FieldId id, string display)
    {
        GUI.Label(new Rect(lx, yPos, lw, field.height), label, labelStyle!);
        GUI.Label(new Rect(field.x, yPos, 22f, field.height), "−", btnStyle!);
        GUI.Label(new Rect(field.xMax - 22f, yPos, 22f, field.height), "+", btnStyle!);
        string txt = typingField == id ? typingBuf.Text + "|" : display;
        GUI.Label(new Rect(field.x + 22f, yPos, field.width - 44f, field.height), txt, valueStyle!);
    }

    static void HandleScrubber(
        Event? ev, Vector2 mp, FieldId id, Rect field,
        float current, float min, float max,
        float normalStep, float fineStep, float coarseStep,
        Action<float> setter)
    {
        if (ev == null) return;
        var minus = new Rect(field.x, field.y, 22f, field.height);
        var plus = new Rect(field.xMax - 22f, field.y, 22f, field.height);
        var bar = new Rect(field.x + 22f, field.y, field.width - 44f, field.height);
        bool shift = ev.shift;
        bool ctrl = ev.control;

        if (ev.type == EventType.MouseDown && ev.button == 0)
        {
            if (minus.Contains(mp))
            {
                CommitTyping();
                setter(ToolPopupMath.StepFloat(current, normalStep, fineStep, coarseStep, shift, ctrl, -1, min, max));
                ev.Use();
            }
            else if (plus.Contains(mp))
            {
                CommitTyping();
                setter(ToolPopupMath.StepFloat(current, normalStep, fineStep, coarseStep, shift, ctrl, +1, min, max));
                ev.Use();
            }
            else if (bar.Contains(mp))
            {
                if (typingField != id) CommitTyping();
                scrubbingField = id;
                scrubStartX = mp.x;
                scrubStartVal = current;
                scrubMoved = false;
                ev.Use();
            }
        }
        else if (ev.type == EventType.MouseDrag && scrubbingField == id)
        {
            float dx = mp.x - scrubStartX;
            if (MathF.Abs(dx) > 3f) scrubMoved = true;
            if (scrubMoved)
            {
                float sens = normalStep * 0.15f;
                float next = ToolPopupMath.DragDelta(scrubStartVal, dx, sens, shift, min, max, fineStep);
                setter(next);
            }
            ev.Use();
        }
        else if (ev.type == EventType.MouseUp && scrubbingField == id)
        {
            scrubbingField = FieldId.None;
            if (!scrubMoved)
            {
                typingField = id;
                typingBuf.Set(current.ToString("0.##", CultureInfo.InvariantCulture));
            }
            ev.Use();
        }
        else if (ev.type == EventType.ScrollWheel && field.Contains(mp))
        {
            CommitTyping();
            int dir = ev.delta.y < 0f ? +1 : -1;
            setter(ToolPopupMath.StepFloat(current, normalStep, fineStep, coarseStep, shift, ctrl, dir, min, max));
            ev.Use();
        }
    }

    static void PollTypingKeys()
    {
        var kb = Keyboard.current;
        if (kb == null) return;
        if (kb.escapeKey.wasPressedThisFrame) { typingField = FieldId.None; typingBuf.Clear(); return; }
        if (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame) { CommitTyping(); return; }
        if (kb.backspaceKey.wasPressedThisFrame) typingBuf.Backspace();
        if (kb.minusKey.wasPressedThisFrame || kb.numpadMinusKey.wasPressedThisFrame) typingBuf.ToggleSign();
        if (kb.periodKey.wasPressedThisFrame || kb.numpadPeriodKey.wasPressedThisFrame) typingBuf.AppendDot();

        if (kb.digit0Key.wasPressedThisFrame || kb.numpad0Key.wasPressedThisFrame) typingBuf.AppendDigit('0');
        if (kb.digit1Key.wasPressedThisFrame || kb.numpad1Key.wasPressedThisFrame) typingBuf.AppendDigit('1');
        if (kb.digit2Key.wasPressedThisFrame || kb.numpad2Key.wasPressedThisFrame) typingBuf.AppendDigit('2');
        if (kb.digit3Key.wasPressedThisFrame || kb.numpad3Key.wasPressedThisFrame) typingBuf.AppendDigit('3');
        if (kb.digit4Key.wasPressedThisFrame || kb.numpad4Key.wasPressedThisFrame) typingBuf.AppendDigit('4');
        if (kb.digit5Key.wasPressedThisFrame || kb.numpad5Key.wasPressedThisFrame) typingBuf.AppendDigit('5');
        if (kb.digit6Key.wasPressedThisFrame || kb.numpad6Key.wasPressedThisFrame) typingBuf.AppendDigit('6');
        if (kb.digit7Key.wasPressedThisFrame || kb.numpad7Key.wasPressedThisFrame) typingBuf.AppendDigit('7');
        if (kb.digit8Key.wasPressedThisFrame || kb.numpad8Key.wasPressedThisFrame) typingBuf.AppendDigit('8');
        if (kb.digit9Key.wasPressedThisFrame || kb.numpad9Key.wasPressedThisFrame) typingBuf.AppendDigit('9');
    }

    static void CommitTyping()
    {
        if (typingField == FieldId.None) return;
        var f = typingField;
        typingField = FieldId.None;
        switch (f)
        {
            case FieldId.Copies:
                if (typingBuf.TryParse(1f, 64f, out float c))
                {
                    int next = Math.Clamp((int)MathF.Round(c), 1, 64);
                    if (next != count) { count = next; OnParamChanged(countChanged: true); }
                }
                break;
            case FieldId.StepX:
                if (typingBuf.TryParse(-5000f, 5000f, out float sx)) { x = sx / 1000f; OnParamChanged(false); }
                break;
            case FieldId.StepY:
                if (typingBuf.TryParse(-5000f, 5000f, out float sy)) { y = sy / 1000f; OnParamChanged(false); }
                break;
            case FieldId.StepZ:
                if (typingBuf.TryParse(-5000f, 5000f, out float sz)) { z = sz / 1000f; OnParamChanged(false); }
                break;
            case FieldId.Sweep:
                if (typingBuf.TryParse(-360f, 360f, out float sw)) { sweep = sw; OnParamChanged(false); }
                break;
            case FieldId.Radius:
                if (typingBuf.TryParse(0f, 5000f, out float r)) { radius = r / 1000f; OnParamChanged(false); }
                break;
        }
        typingBuf.Clear();
    }

    static UnityEngine.Matrix4x4 ToUnityMatrix(Matrix m)
    {
        var u = new UnityEngine.Matrix4x4();
        u.SetColumn(0, new Vector4(m.M11, m.M12, m.M13, m.M14));
        u.SetColumn(1, new Vector4(m.M21, m.M22, m.M23, m.M24));
        u.SetColumn(2, new Vector4(m.M31, m.M32, m.M33, m.M34));
        u.SetColumn(3, new Vector4(m.M41, m.M42, m.M43, m.M44));
        return u;
    }
}
