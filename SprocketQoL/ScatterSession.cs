using System.Globalization;
using UnityEngine;
using UnityEngine.InputSystem;
using Matrix = System.Numerics.Matrix4x4;

namespace SprocketQoL;

/// Scatter 2.0: Live Battle-Editor floating `SCATTER` popup with instant `< 0.3 ms` seed re-rolls and parameter tuning.
/// - Uses `AddonEdits.ComputeScatterPlacements` + `DesignEditor.CreateReplicaPoolInPlace` / `UpdateReplicaPoolTransforms`.
/// - Pure `SprocketGlTheme` GL + `GUI.Label` + `Keyboard.current`; camera orbit/pan/zoom stay 100% free via `InputShield.Claim()`.
/// - Strictly defers all vehicle mutations and Undo requests to `Tick()` (never mutates inside `OnGUI`).
internal static class ScatterSession
{
    enum FieldId
    {
        None = 0,
        Copies = 1,
        MinSpacing = 2,
        RandomYaw = 3,
        TiltJitter = 4,
        SinkOffset = 5,
    }

    static readonly string[] SurfaceNames = { "Up Only", "All Faces", "Side Walls", "Sloped" };

    // Active session state
    static bool active;
    static string sourceJson = "";
    static AddonEdits.LiveShapes? liveShapes;
    static int targetVuid = -1;
    static List<int> typeVuids = new();
    static AddonEdits.ScatterOptions opt = new();
    static DesignEditor.ReplicaPool? pool;
    static int placedCount;
    static int sessionId = -1;
    static string notice = "";

    // Update()-deferred execution queue
    static bool pendingCreate;
    static bool pendingUpdate;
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

    internal static bool Active => active;
    internal static bool PointerOver { get; private set; }
    internal static bool BlocksHotkeys => active && typingField != FieldId.None;

    internal static void Start(int target, List<int> types, int initialCount = 40, bool upOnly = true)
    {
        var editor = DesignEditor.Instance;
        if (editor == null || !editor.IsReady || editor.IsBusy || editor.CaptureBlocked()) return;
        if (types == null || types.Count == 0) { editor.Say("Select add-ons to scatter first."); return; }

        Close();
        try
        {
            sourceJson = editor.Snapshot();
            liveShapes = editor.LiveShapes(sourceJson);
            targetVuid = target;
            typeVuids = types.Distinct().ToList();
            int seed = Math.Abs(Environment.TickCount) % 10000;
            opt = new AddonEdits.ScatterOptions(
                Count: Math.Clamp(initialCount, 1, AddonEdits.MaxScatter),
                Seed: seed,
                MinSpacingMeters: 0f,
                Surface: upOnly ? AddonEdits.ScatterSurface.UpOnly : AddonEdits.ScatterSurface.AllFaces,
                AlignToNormal: true,
                RandomYawDegrees: 360f,
                TiltJitterDegrees: 0f,
                SinkOffsetMeters: 0f);

            sessionId = editor.Session;
            placedCount = 0;
            notice = "";
            active = true;
            pendingCreate = true;
        }
        catch (Exception ex)
        {
            editor.Say("Scatter: " + ex.Message, 6);
            Plugin.ModLog.LogWarning($"ScatterSession.Start: {ex.Message}");
            Close();
        }
    }

    internal static void LeftEditor() => Close();

    static void Close()
    {
        active = false;
        sourceJson = "";
        liveShapes = null;
        pool = null;
        placedCount = 0;
        notice = "";
        pendingCreate = false;
        pendingUpdate = false;
        waitingForUndo = false;
        undoBeforeCount = -1;
        undoWaitFrames = 0;
        draggingHeader = false;
        scrubbingField = FieldId.None;
        typingField = FieldId.None;
        typingBuf.Clear();
        PointerOver = false;
    }

    static List<DesignEditor.ReplicaPlacement> ComputePlacements(DesignEditor.ReplicaPool? reuseSources = null)
    {
        var raw = AddonEdits.ComputeScatterPlacements(sourceJson, targetVuid, typeVuids, opt, liveShapes);
        var list = new List<DesignEditor.ReplicaPlacement>(raw.Count);
        for (int i = 0; i < raw.Count; i++)
        {
            var r = raw[i];
            if (!Matrix.Decompose(r.LocalMatrix, out _, out var q, out var p)) continue;
            int src = (reuseSources != null && i < reuseSources.CurrentPlacements.Count)
                ? reuseSources.CurrentPlacements[i].SourceVuid
                : r.SourceVuid;
            list.Add(new DesignEditor.ReplicaPlacement(
                src,
                r.TargetParentVuid,
                new Vector3(p.X, p.Y, p.Z),
                new Quaternion(q.X, q.Y, q.Z, q.W)));
        }
        return list;
    }

    // ---------- Tick()-deferred execution (NEVER mutate vehicle inside OnGUI) ----------

    internal static void Tick()
    {
        if (!active) return;
        var editor = DesignEditor.Instance;
        if (editor == null || !editor.IsReady || editor.Session != sessionId)
        {
            Close();
            return;
        }

        if (typingField != FieldId.None)
            PollTypingKeys();
        else if (Keyboard.current?.escapeKey.wasPressedThisFrame == true)
        {
            Close();
            return;
        }

        // Auto-close cleanly if user performed Ctrl+Z or another vehicle edit outside ScatterSession
        if (pool != null && !waitingForUndo && editor.VehicleUndoCount != pool.UndoCountAfter)
        {
            Close();
            return;
        }

        if (waitingForUndo)
        {
            if (editor.OperationInProgress) return;
            if (editor.VehicleUndoCount < undoBeforeCount)
            {
                if (++undoWaitFrames < 2) return;
                waitingForUndo = false;
                pool = null;
                pendingCreate = true;
            }
            else if (++undoWaitFrames > 45)
            {
                waitingForUndo = false;
                notice = "Undo timed out — press Re-roll.";
            }
            return;
        }

        if (pendingCreate)
        {
            pendingCreate = false;
            pendingUpdate = false;
            if (editor.IsBusy) return;
            try
            {
                var placements = ComputePlacements();
                if (placements.Count == 0)
                {
                    notice = "No faces matched this surface filter / spacing.";
                    placedCount = 0;
                    return;
                }
                pool = editor.CreateReplicaPoolInPlace(
                    "Scatter add-ons",
                    $"Scattered {placements.Count} copies.",
                    placements,
                    out string? err);
                if (pool == null)
                    notice = err ?? "Scatter could not be applied.";
                else
                {
                    placedCount = placements.Count;
                    notice = "";
                }
            }
            catch (Exception ex)
            {
                notice = ex.Message;
            }
            return;
        }

        if (pendingUpdate)
        {
            pendingUpdate = false;
            if (editor.IsBusy) return;
            try
            {
                var placements = ComputePlacements(pool);
                if (placements.Count == 0)
                {
                    notice = "No faces matched this filter / spacing.";
                    return;
                }
                if (pool != null && placements.Count == pool.Copies.Count)
                {
                    if (editor.UpdateReplicaPoolTransforms(pool, placements))
                    {
                        placedCount = placements.Count;
                        notice = "";
                        return;
                    }
                }
                // Count changed (e.g. Copies tweaked or Poisson min-spacing reduced count): undo + recreate cleanly
                if (pool != null && editor.VehicleUndoCount == pool.UndoCountAfter)
                {
                    undoBeforeCount = editor.VehicleUndoCount;
                    undoWaitFrames = 0;
                    if (editor.RequestVehicleUndo())
                    {
                        waitingForUndo = true;
                        return;
                    }
                }
                pool = null;
                pendingCreate = true;
            }
            catch (Exception ex)
            {
                notice = ex.Message;
            }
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
        if (!active) { PointerOver = false; return; }
        EnsureStyles();

        const float W = 324f;
        const float Pad = 10f;
        const float HeaderH = 26f;
        const float SubH = 18f;
        const float RowH = 24f;
        const float Gap = 5f;
        const float FooterH = 28f;

        const int Rows = 8; // Seed, Copies, MinSpacing, Surface, Align, Yaw, Tilt, Sink
        float errH = string.IsNullOrEmpty(notice) ? 0f : 26f;
        float H = HeaderH + SubH + Pad + Rows * (RowH + Gap) + errH + FooterH + Pad;

        if (popupPos.x < 0f || popupPos.y < 0f)
            popupPos = new Vector2(Screen.width - W - 26f, MathF.Max(64f, (Screen.height - H) * 0.4f));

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

        float yCursor = box.y + HeaderH + SubH + 4f;
        float contentW = W - Pad * 2f;
        float labelW = 112f;
        float fieldX = box.x + Pad + labelW;
        float fieldW = contentW - labelW;

        // Seed row: [Label] [-] [Val] [Re-roll]
        float seedY = yCursor;
        var seedMinusRect = new Rect(fieldX, yCursor, 24f, RowH);
        var seedRerollRect = new Rect(fieldX + fieldW - 64f, yCursor, 64f, RowH);
        var seedValRect = new Rect(seedMinusRect.xMax + 3f, yCursor, seedRerollRect.x - seedMinusRect.xMax - 6f, RowH);
        yCursor += RowH + Gap;

        float copiesY = yCursor; var copiesField = new Rect(fieldX, yCursor, fieldW, RowH); yCursor += RowH + Gap;
        float spacingY = yCursor; var spacingField = new Rect(fieldX, yCursor, fieldW, RowH); yCursor += RowH + Gap;
        var surfaceRect = new Rect(box.x + Pad, yCursor, contentW, RowH); yCursor += RowH + Gap;
        var alignRect = new Rect(box.x + Pad, yCursor, contentW, RowH); yCursor += RowH + Gap;
        float yawY = yCursor; var yawField = new Rect(fieldX, yCursor, fieldW, RowH); yCursor += RowH + Gap;
        float tiltY = yCursor; var tiltField = new Rect(fieldX, yCursor, fieldW, RowH); yCursor += RowH + Gap;
        float sinkY = yCursor; var sinkField = new Rect(fieldX, yCursor, fieldW, RowH); yCursor += RowH + Gap;

        float errY = yCursor;
        yCursor += errH;
        var doneRect = new Rect(box.x + Pad, yCursor + 2f, contentW, FooterH);

        // Button clicks
        if (ev != null && ev.type == EventType.MouseDown && ev.button == 0)
        {
            if (closeRect.Contains(mp) || doneRect.Contains(mp)) { Close(); ev.Use(); return; }
            if (seedMinusRect.Contains(mp))
            {
                CommitTyping();
                opt = opt with { Seed = opt.Seed > 0 ? opt.Seed - 1 : 9999 };
                pendingUpdate = true;
                ev.Use();
            }
            else if (seedRerollRect.Contains(mp))
            {
                CommitTyping();
                opt = opt with { Seed = (opt.Seed + 1 + (Math.Abs(Environment.TickCount) % 97)) % 10000 };
                pendingUpdate = true;
                ev.Use();
            }
            else if (surfaceRect.Contains(mp))
            {
                CommitTyping();
                var nextSurf = (AddonEdits.ScatterSurface)(((int)opt.Surface + 1) % SurfaceNames.Length);
                opt = opt with { Surface = nextSurf };
                pendingUpdate = true;
                ev.Use();
            }
            else if (alignRect.Contains(mp))
            {
                CommitTyping();
                opt = opt with { AlignToNormal = !opt.AlignToNormal };
                pendingUpdate = true;
                ev.Use();
            }
        }

        // Scrubbers
        HandleScrubber(ev, mp, FieldId.Copies, copiesField, opt.Count, 1f, AddonEdits.MaxScatter, 5f, 1f, 20f, v =>
        {
            int next = Math.Clamp((int)MathF.Round(v), 1, AddonEdits.MaxScatter);
            if (next != opt.Count) { opt = opt with { Count = next }; pendingUpdate = true; }
        });
        HandleScrubber(ev, mp, FieldId.MinSpacing, spacingField, opt.MinSpacingMeters * 1000f, 0f, 1000f, 25f, 5f, 100f, v =>
        {
            float next = MathF.Round(v) / 1000f;
            if (MathF.Abs(next - opt.MinSpacingMeters) > 1e-4f) { opt = opt with { MinSpacingMeters = next }; pendingUpdate = true; }
        });
        HandleScrubber(ev, mp, FieldId.RandomYaw, yawField, opt.RandomYawDegrees, 0f, 360f, 15f, 1f, 45f, v =>
        {
            float next = MathF.Round(v);
            if (MathF.Abs(next - opt.RandomYawDegrees) > 1e-3f) { opt = opt with { RandomYawDegrees = next }; pendingUpdate = true; }
        });
        HandleScrubber(ev, mp, FieldId.TiltJitter, tiltField, opt.TiltJitterDegrees, 0f, 45f, 2f, 0.5f, 5f, v =>
        {
            float next = MathF.Round(v * 2f) * 0.5f;
            if (MathF.Abs(next - opt.TiltJitterDegrees) > 1e-3f) { opt = opt with { TiltJitterDegrees = next }; pendingUpdate = true; }
        });
        HandleScrubber(ev, mp, FieldId.SinkOffset, sinkField, opt.SinkOffsetMeters * 1000f, -100f, 100f, 5f, 1f, 20f, v =>
        {
            float next = MathF.Round(v) / 1000f;
            if (MathF.Abs(next - opt.SinkOffsetMeters) > 1e-4f) { opt = opt with { SinkOffsetMeters = next }; pendingUpdate = true; }
        });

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
                    DrawButtonGl(seedMinusRect, seedMinusRect.Contains(mp), accent: false);
                    SprocketGlTheme.DrawQuad(seedValRect, SprocketGlTheme.Field);
                    SprocketGlTheme.DrawRectOutline(seedValRect, SprocketGlTheme.Edge);
                    DrawButtonGl(seedRerollRect, seedRerollRect.Contains(mp), accent: true);

                    DrawFieldGl(copiesField, mp, FieldId.Copies, ToolPopupMath.Normalized01(opt.Count, 1f, AddonEdits.MaxScatter));
                    DrawFieldGl(spacingField, mp, FieldId.MinSpacing, ToolPopupMath.Normalized01(opt.MinSpacingMeters * 1000f, 0f, 1000f));
                    DrawButtonGl(surfaceRect, surfaceRect.Contains(mp), accent: false);
                    DrawButtonGl(alignRect, alignRect.Contains(mp), accent: false);
                    DrawFieldGl(yawField, mp, FieldId.RandomYaw, ToolPopupMath.Normalized01(opt.RandomYawDegrees, 0f, 360f));
                    DrawFieldGl(tiltField, mp, FieldId.TiltJitter, ToolPopupMath.Normalized01(opt.TiltJitterDegrees, 0f, 45f));
                    DrawFieldGl(sinkField, mp, FieldId.SinkOffset, ToolPopupMath.Normalized01(opt.SinkOffsetMeters * 1000f, -100f, 100f));
                    DrawButtonGl(doneRect, doneRect.Contains(mp), accent: true);
                }
            }
            finally { GL.PopMatrix(); }
        }

        // IMGUI Text Pass
        SprocketGlTheme.WithCleanGuiColor(() =>
        {
            GUI.Label(new Rect(box.x + Pad, box.y + 3f, W - 44f, 20f), "SCATTER", titleStyle!);
            GUI.Label(closeRect, "×", btnStyle!);

            string sub = $"Placed {placedCount} / {opt.Count} copies · Target #{targetVuid} · Ctrl+Z undoes";
            GUI.Label(new Rect(box.x + Pad, box.y + HeaderH + 1f, contentW, SubH), sub, subStyle!);

            GUI.Label(new Rect(box.x + Pad, seedY, labelW, RowH), "Seed", labelStyle!);
            GUI.Label(seedMinusRect, "−", btnStyle!);
            GUI.Label(seedValRect, $"#{opt.Seed}", valueStyle!);
            GUI.Label(seedRerollRect, "Re-roll", btnStyle!);

            DrawFieldLabels(box.x + Pad, copiesY, labelW, copiesField, "Copies", FieldId.Copies, opt.Count.ToString(CultureInfo.InvariantCulture));
            DrawFieldLabels(box.x + Pad, spacingY, labelW, spacingField, "Min spacing (mm)", FieldId.MinSpacing, $"{opt.MinSpacingMeters * 1000f:0}");
            GUI.Label(surfaceRect, $"Surface:  ‹  {SurfaceNames[(int)opt.Surface]}  ›", btnStyle!);
            GUI.Label(alignRect, opt.AlignToNormal ? "Align:  ‹  Normal  ›" : "Align:  ‹  Upright  ›", btnStyle!);
            DrawFieldLabels(box.x + Pad, yawY, labelW, yawField, "Random yaw (°)", FieldId.RandomYaw, $"{opt.RandomYawDegrees:0}°");
            DrawFieldLabels(box.x + Pad, tiltY, labelW, tiltField, "Tilt jitter (°)", FieldId.TiltJitter, $"{opt.TiltJitterDegrees:0.#}°");
            DrawFieldLabels(box.x + Pad, sinkY, labelW, sinkField, "Sink / Offset (mm)", FieldId.SinkOffset, $"{opt.SinkOffsetMeters * 1000f:+0;-0;0}");

            if (!string.IsNullOrEmpty(notice))
                GUI.Label(new Rect(box.x + Pad, errY, contentW, errH), notice, noticeStyle!);

            GUI.Label(doneRect, "Close", btnStyle!);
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
                if (typingBuf.TryParse(1f, AddonEdits.MaxScatter, out float c))
                {
                    int next = Math.Clamp((int)MathF.Round(c), 1, AddonEdits.MaxScatter);
                    if (next != opt.Count) { opt = opt with { Count = next }; pendingUpdate = true; }
                }
                break;
            case FieldId.MinSpacing:
                if (typingBuf.TryParse(0f, 1000f, out float sp))
                { opt = opt with { MinSpacingMeters = sp / 1000f }; pendingUpdate = true; }
                break;
            case FieldId.RandomYaw:
                if (typingBuf.TryParse(0f, 360f, out float yw))
                { opt = opt with { RandomYawDegrees = yw }; pendingUpdate = true; }
                break;
            case FieldId.TiltJitter:
                if (typingBuf.TryParse(0f, 45f, out float tl))
                { opt = opt with { TiltJitterDegrees = tl }; pendingUpdate = true; }
                break;
            case FieldId.SinkOffset:
                if (typingBuf.TryParse(-100f, 100f, out float sk))
                { opt = opt with { SinkOffsetMeters = sk / 1000f }; pendingUpdate = true; }
                break;
        }
        typingBuf.Clear();
    }
}
