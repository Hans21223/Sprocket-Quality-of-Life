using System.Threading;
using System.Threading.Tasks;
using Sprocket.PlateMesh;
using Sprocket.Vehicles;
using Sprocket.Vehicles.PlateStructures.Design;
using UnityEngine;
using UnityEngine.InputSystem;
using Num = System.Numerics.Vector3;

namespace SprocketQoL;

/// 3-Stage IL2CPP-Safe Async Live 3D Falling Cloth Simulation + Cached <3 ms Post-Drape Floating Adjust Popup.
/// - Stage A (Main Thread): Snapshots pure-C# triangles, capsules, hidden parts, and pin vertices via `AddonEdits.PrepareDrape`.
/// - Stage B (Background `Task.Run`): Runs `AddonEdits.RunPreparedDrape` publishing lock-free `Interlocked.Exchange` frames
///   while keeping RMB Camera Orbit, MMB Pan, and Scroll Zoom 100% live!
/// - Stage C (Main Thread): Applies `AddonEdits.BuildDrapePlan` via `RequestClothLiveEdit` (1 `Ctrl+Z` undo step) and opens
///   a cached Battle-Editor `CLOTH / NET` floating adjust popup where Style/Pattern/Scrim/Ragged/Hole/Seed/Hem/Pleats/Slack/Straps/Thickness
///   update in-place in <3 ms via `UpdateClothMeshFast` without re-running gravity or reloading the vehicle.
internal static class ClothSession
{
    static readonly string[] StyleNames = { "Tarp", "Camo Net", "Canvas Boot", "Rolled Tarp" };
    static readonly string[] PatternNames = { "Barracuda Scrim", "Diamond", "Square" };

    // Running simulation state
    static AddonEdits.PreparedDrape? activePrep;
    static ClothNetBuilder.ClothBuildOptions activeOpt = new();
    static AddonEdits.LandsOn activeLandsOn;
    static List<int> activePicked = new();
    static bool activeSkipHidden = true;
    static int activeAddonVuid = -1;

    static Task<Cloth.Result>? simTask;
    static int volatileCommand; // 0 = Continue, 1 = FreezeNow, 2 = Cancel
    static int volatileStep;
    static Num[]? latestPoints;
    static Vector3[]? wirePoints;
    static int[][]? wireFaces;
    static int wireCols, wireRows;
    static bool[]? wireMaskRef;
    static Matrix4x4 simVehicleToWorld = Matrix4x4.identity;

    // Cached post-drape adjust popup state
    static bool popupOpen;
    static AddonEdits.PreparedDrape? cachedPrep;
    static Cloth.Result? cachedSettled;
    static ClothNetBuilder.ClothBuildOptions popupOpt = new();
    static Vector2 popupPos = new(-1f, -1f);
    static bool draggingHeader;
    static Vector2 headerDragOffset;
    static bool collapsed;
    static string popupStatus = "";

    // Cached clickable HUD / popup rects (rebuilt on Repaint, dispatched strictly in Tick)
    static Rect hudFreezeRect, hudRestartRect, hudCancelRect;
    static readonly List<(Rect Rect, Action OnClick)> hitButtons = new();
    static readonly List<(Rect Rect, Action<int> OnScroll)> scrollRows = new();
    static Rect winRect, headerRect, collapseBtn, closeBtn;
    static bool hasPopupLayout;
    static GUIStyle? titleStyle, labelStyle, btnStyle, dimStyle;

    internal static bool Active => simTask != null || popupOpen;
    internal static bool PointerOver { get; private set; }

    static Vector2 MouseGuiPos()
    {
        if (Mouse.current is not { } m) return new Vector2(-1000f, -1000f);
        var p = m.position.ReadValue();
        return new Vector2(p.x, Screen.height - p.y);
    }

    internal static void LeftEditor()
    {
        Cancel();
        ClosePopup();
    }

    internal static void Cancel()
    {
        Interlocked.Exchange(ref volatileCommand, (int)Cloth.DrapeCommand.Cancel);
        simTask = null;
        activePrep = null;
        latestPoints = null;
        wirePoints = null;
        wireFaces = null;
        wireMaskRef = null;
        PointerOver = false;
    }

    static void ClosePopup()
    {
        popupOpen = false;
        cachedPrep = null;
        cachedSettled = null;
        draggingHeader = false;
        popupStatus = "";
        hitButtons.Clear();
        scrollRows.Clear();
        hasPopupLayout = false;
        PointerOver = false;
    }

    /// Starts Stage A (Main Thread snapshot) -> Stage B (Background async cloth fall).
    internal static void Start(
        int addonVuid,
        ClothNetBuilder.ClothBuildOptions opt,
        AddonEdits.LandsOn landsOn,
        List<int> pickedParts,
        bool skipHidden = true)
    {
        var editor = DesignEditor.Instance;
        if (editor == null || !editor.IsReady || editor.IsBusy || editor.CaptureBlocked()) return;

        Cancel();
        ClosePopup();

        try
        {
            // Stage A: Main Thread pure-C# snapshot (<4 ms)
            string json = editor.Snapshot();
            var live = editor.LiveShapes(json);
            var (boxes, capsules) = editor.PartColliders();
            var hidden = skipHidden ? IsolateView.HiddenVuids() : null;
            var pinPts = CollectSelectedPinLocalPoints(addonVuid);

            var prep = AddonEdits.PrepareDrape(json, addonVuid, opt, landsOn, pickedParts, hidden, live, boxes, capsules, pinPts);

            activeAddonVuid = addonVuid;
            activeOpt = opt;
            activeLandsOn = landsOn;
            activePicked = pickedParts.ToList();
            activeSkipHidden = skipHidden;
            activePrep = prep;

            // Compute Vehicle-to-World matrix for live 3D wireframe rendering
            simVehicleToWorld = FindVehicleToWorldMatrix(addonVuid);

            Interlocked.Exchange(ref volatileCommand, (int)Cloth.DrapeCommand.Continue);
            Interlocked.Exchange(ref volatileStep, 0);
            Interlocked.Exchange(ref latestPoints, null);
            wirePoints = null;
            wireFaces = null;
            wireMaskRef = null;

            simTask = Task.Run(() => AddonEdits.RunPreparedDrape(prep, (pts, step) =>
            {
                Interlocked.Exchange(ref volatileStep, step);
                var copy = new Num[pts.Length];
                Array.Copy(pts, copy, pts.Length);
                Interlocked.Exchange(ref latestPoints, copy);
                return (Cloth.DrapeCommand)Volatile.Read(ref volatileCommand);
            }));
        }
        catch (Exception ex)
        {
            editor.Say("Cloth drape: " + ex.Message, 6);
            Plugin.ModLog.LogWarning($"ClothSession.Start failed: {ex.Message}");
            Cancel();
        }
    }

    static List<Num>? CollectSelectedPinLocalPoints(int addonVuid)
    {
        if (Hotkeys.Current is not { } e || e.Component?.VehicleObject is not { } vo || (int)vo.VUID != addonVuid)
            return null;
        var mesh = e.meshEditor?.Mesh?.EditMesh;
        if (mesh == null) return null;
        var list = new List<Num>();
        var verts = mesh.vertices;
        for (int i = 0; i < verts.Count; i++)
        {
            var v = verts[i];
            if (v != null && v.HasFlag(ElementFlags.Selected))
                list.Add(HoleQuality.ToNum(v.position));
        }
        return list.Count > 0 ? list : null;
    }

    static Matrix4x4 FindVehicleToWorldMatrix(int vuid)
    {
        if (DesignEditor.Instance is { } editor)
        {
            foreach (var part in editor.AllParts())
            {
                if ((int)part.VUID == vuid && part.GetComponent<VehicleTransform>() is { } vt)
                {
                    Vector3 o = vt.VehicleToWorldSpace(Vector3.zero);
                    Vector3 ex = vt.VehicleToWorldSpace(Vector3.right) - o;
                    Vector3 ey = vt.VehicleToWorldSpace(Vector3.up) - o;
                    Vector3 ez = vt.VehicleToWorldSpace(Vector3.forward) - o;
                    var m = Matrix4x4.identity;
                    m.SetColumn(0, new Vector4(ex.x, ex.y, ex.z, 0f));
                    m.SetColumn(1, new Vector4(ey.x, ey.y, ey.z, 0f));
                    m.SetColumn(2, new Vector4(ez.x, ez.y, ez.z, 0f));
                    m.SetColumn(3, new Vector4(o.x, o.y, o.z, 1f));
                    return m;
                }
            }
        }
        return Matrix4x4.identity;
    }

    static void FinishSimulation(AddonEdits.PreparedDrape prep, Cloth.Result settled)
    {
        simTask = null;
        activePrep = null;
        latestPoints = null;

        int cmd = Volatile.Read(ref volatileCommand);
        if (cmd == (int)Cloth.DrapeCommand.Cancel)
        {
            DesignEditor.Instance?.Say("Cloth drape cancelled.", 3);
            return;
        }

        // Cache settled surface for instant (<3 ms) post-drape popup tweaks
        cachedPrep = prep;
        cachedSettled = settled;
        popupOpt = activeOpt;
        popupOpen = true;
        collapsed = false;
        hitButtons.Clear();
        scrollRows.Clear();
        hasPopupLayout = false;
        ApplyInitialPlan();
    }

    static void ApplyInitialPlan()
    {
        if (cachedPrep == null || cachedSettled == null || DesignEditor.Instance is not { IsReady: true } editor) return;
        var prep = cachedPrep;
        var settled = cachedSettled;
        var opt = popupOpt;
        popupStatus = "";
        string title = opt.Style switch
        {
            ClothNetBuilder.ClothStyle.CamoNet => "Applying camo net",
            ClothNetBuilder.ClothStyle.CanvasBoot => "Applying canvas boot",
            ClothNetBuilder.ClothStyle.RolledTarp => "Applying rolled tarp",
            _ => "Applying draped tarp",
        };
        string done = $"{StyleNames[(int)opt.Style]} applied ({opt.ThicknessMm} mm). Tweak live in the CLOTH / NET popup!";
        editor.RequestClothLiveEdit(title, done, _ => AddonEdits.BuildDrapePlan(prep, settled, opt));
    }

    static void ApplyFastPopupUpdate()
    {
        if (cachedPrep == null || cachedSettled == null || DesignEditor.Instance is not { IsReady: true } editor) return;
        try
        {
            var (meshId, stubJson, _) = AddonEdits.BuildClothMeshStub(cachedPrep, cachedSettled, popupOpt);
            if (editor.UpdateClothMeshFast(cachedPrep.PartVuid, meshId, stubJson))
                popupStatus = "";
            else
                popupStatus = "Waiting for initial mesh swap...";
        }
        catch (Exception ex)
        {
            popupStatus = ex.Message;
            Plugin.ModLog.LogWarning("ClothSession.ApplyFastPopupUpdate: " + ex.Message);
        }
    }

    static int PopupRowCount() => popupOpt.Style switch
    {
        ClothNetBuilder.ClothStyle.CamoNet => popupOpt.Pattern == ClothNetBuilder.NetPattern.Diamond ? 6 : 7,
        ClothNetBuilder.ClothStyle.CanvasBoot => 5,
        ClothNetBuilder.ClothStyle.RolledTarp => 4,
        _ => 3,
    };

    static Vector2 ClampedPopupPos(float w, float h)
    {
        float px = popupPos.x < 0f ? Screen.width - w - 340f : popupPos.x;
        float py = popupPos.y < 0f ? Screen.height - h - 180f : popupPos.y;
        return new Vector2(
            Math.Clamp(px, 8f, Math.Max(8f, Screen.width - w - 8f)),
            Math.Clamp(py, 8f, Math.Max(8f, Screen.height - h - 8f)));
    }

    internal static void Tick()
    {
        PointerOver = false;

        // Stage B: Active async simulation
        if (simTask != null && activePrep != null)
        {
            var kb = Keyboard.current;
            var mouse = Mouse.current;
            Vector2 mouseGui = MouseGuiPos();

            bool overHud = hudFreezeRect.Contains(mouseGui) || hudRestartRect.Contains(mouseGui) || hudCancelRect.Contains(mouseGui);
            PointerOver = overHud;
            if (overHud) InputShield.Claim();

            if (kb?.escapeKey.wasPressedThisFrame == true || (overHud && hudCancelRect.Contains(mouseGui) && mouse?.leftButton.wasPressedThisFrame == true))
            {
                Cancel();
                DesignEditor.Instance?.Say("Cloth drape cancelled.", 3);
                return;
            }
            if (kb?.spaceKey.wasPressedThisFrame == true || kb?.enterKey.wasPressedThisFrame == true
                || (overHud && hudFreezeRect.Contains(mouseGui) && mouse?.leftButton.wasPressedThisFrame == true))
            {
                Interlocked.Exchange(ref volatileCommand, (int)Cloth.DrapeCommand.FreezeNow);
            }
            if (overHud && hudRestartRect.Contains(mouseGui) && mouse?.leftButton.wasPressedThisFrame == true)
            {
                Start(activeAddonVuid, activeOpt, activeLandsOn, activePicked, activeSkipHidden);
                return;
            }

            if (simTask.IsCompleted)
            {
                var task = simTask;
                var prep = activePrep;
                if (task.IsFaulted)
                {
                    Plugin.ModLog.LogWarning($"ClothSession simulation error: {task.Exception?.InnerException?.Message ?? task.Exception?.Message}");
                    DesignEditor.Instance?.Say("Cloth drape failed: " + (task.Exception?.InnerException?.Message ?? "error"), 6);
                    Cancel();
                }
                else
                {
                    FinishSimulation(prep, task.Result);
                }
            }
            return;
        }

        // Stage C: Cached Post-Drape Floating Adjust Popup (all input handled strictly in Tick)
        if (!popupOpen) return;
        if (DesignEditor.Instance?.IsReady != true) { ClosePopup(); return; }
        if (Keyboard.current?.escapeKey.wasPressedThisFrame == true) { ClosePopup(); return; }

        if (Mouse.current is { } m && hasPopupLayout)
        {
            Vector2 mp = MouseGuiPos();
            bool over = winRect.Contains(mp) || draggingHeader;
            if (over)
            {
                PointerOver = true;
                InputShield.Claim();
            }

            if (draggingHeader)
            {
                if (m.leftButton.isPressed)
                {
                    popupPos = mp - headerDragOffset;
                    popupPos = ClampedPopupPos(winRect.width, winRect.height);
                }
                else
                    draggingHeader = false;
            }
            else if (m.leftButton.wasPressedThisFrame && winRect.Contains(mp))
            {
                if (closeBtn.Contains(mp)) { ClosePopup(); return; }
                if (collapseBtn.Contains(mp)) { collapsed = !collapsed; return; }
                if (headerRect.Contains(mp))
                {
                    draggingHeader = true;
                    headerDragOffset = mp - new Vector2(winRect.x, winRect.y);
                    return;
                }
                for (int i = 0; i < hitButtons.Count; i++)
                {
                    if (hitButtons[i].Rect.Contains(mp))
                    {
                        hitButtons[i].OnClick();
                        return;
                    }
                }
            }

            float sy = m.scroll.ReadValue().y;
            if (MathF.Abs(sy) > 0.01f && winRect.Contains(mp))
            {
                int dir = sy > 0f ? 1 : -1;
                for (int i = 0; i < scrollRows.Count; i++)
                {
                    if (scrollRows[i].Rect.Contains(mp))
                    {
                        scrollRows[i].OnScroll(dir);
                        break;
                    }
                }
            }
        }
    }

    static void EnsureStyles()
    {
        titleStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 12, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft };
        titleStyle.normal.textColor = SprocketGlTheme.Amber;
        labelStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, alignment = TextAnchor.MiddleLeft };
        labelStyle.normal.textColor = SprocketGlTheme.Ink;
        btnStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
        btnStyle.normal.textColor = SprocketGlTheme.Ink;
        dimStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, alignment = TextAnchor.MiddleCenter };
        dimStyle.normal.textColor = SprocketGlTheme.Dim;
    }

    static void EnsureWireTopology(int pointCount, AddonEdits.PreparedDrape prep)
    {
        var (cols, rows) = Cloth.Size(prep.Across.Length(), prep.Along.Length(), Math.Max(0.02f, prep.Options.Cell));
        if (cols * rows != pointCount)
        {
            cols = Math.Max(2, (int)MathF.Sqrt(pointCount));
            rows = Math.Max(2, pointCount / cols);
        }
        bool[]? mask = prep.ActiveMask is { Length: > 0 } m && m.Length == pointCount ? m : null;
        if (wireFaces != null && wireCols == cols && wireRows == rows && ReferenceEquals(wireMaskRef, mask)) return;
        wireCols = cols;
        wireRows = rows;
        wireMaskRef = mask;
        var faces = new List<int[]>((cols - 1) * (rows - 1));
        for (int r = 0; r < rows - 1; r++)
            for (int c = 0; c < cols - 1; c++)
            {
                int i = r * cols + c;
                int i1 = i + 1, i2 = i + cols + 1, i3 = i + cols;
                if (i2 >= pointCount) continue;
                if (mask != null && (!mask[i] || !mask[i1] || !mask[i2] || !mask[i3])) continue;
                faces.Add(new[] { i, i1, i2, i3 });
            }
        wireFaces = faces.ToArray();
    }

    internal static void Draw()
    {
        if (!Active || Event.current?.type != EventType.Repaint) return;
        EnsureStyles();

        if (simTask != null && activePrep != null)
        {
            DrawLiveSimulation();
            return;
        }
        if (popupOpen)
            DrawPostDrapePopup();
    }

    static void DrawLiveSimulation()
    {
        // Render falling cloth wireframe in world space using Vehicle-to-World matrix
        var pts = Volatile.Read(ref latestPoints);
        if (pts != null && pts.Length >= 4 && Camera.main is { } cam)
        {
            if (wirePoints == null || wirePoints.Length != pts.Length)
                wirePoints = new Vector3[pts.Length];
            for (int i = 0; i < pts.Length; i++)
                wirePoints[i] = new Vector3(pts[i].X, pts[i].Y, pts[i].Z);
            EnsureWireTopology(pts.Length, activePrep!);
            GeometryPreview.DrawWire(cam, wirePoints, wireFaces!, simVehicleToWorld, SprocketGlTheme.Amber, maxEdges: 12000);
        }

        // Top-center Battle-Editor HUD bar
        float barW = 540f, barH = 34f;
        var bar = new Rect((Screen.width - barW) * 0.5f, 44f, barW, barH);
        hudFreezeRect = new Rect(bar.xMax - 274f, bar.y + 5f, 122f, 24f);
        hudRestartRect = new Rect(bar.xMax - 146f, bar.y + 5f, 68f, 24f);
        hudCancelRect = new Rect(bar.xMax - 72f, bar.y + 5f, 64f, 24f);

        Vector2 mouseGui = MouseGuiPos();

        if (SprocketGlTheme.EnsureMaterial())
        {
            bool pushed = false;
            try
            {
                GL.PushMatrix(); pushed = true;
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(bar, SprocketGlTheme.Back);
                    SprocketGlTheme.DrawRectOutline(bar, SprocketGlTheme.Amber);

                    SprocketGlTheme.DrawQuad(hudFreezeRect, hudFreezeRect.Contains(mouseGui) ? SprocketGlTheme.Amber : SprocketGlTheme.Raised);
                    SprocketGlTheme.DrawRectOutline(hudFreezeRect, SprocketGlTheme.Amber);

                    SprocketGlTheme.DrawQuad(hudRestartRect, hudRestartRect.Contains(mouseGui) ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
                    SprocketGlTheme.DrawRectOutline(hudRestartRect, SprocketGlTheme.Edge);

                    SprocketGlTheme.DrawQuad(hudCancelRect, hudCancelRect.Contains(mouseGui) ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
                    SprocketGlTheme.DrawRectOutline(hudCancelRect, SprocketGlTheme.Edge);
                }
            }
            finally { if (pushed) GL.PopMatrix(); }
        }

        int step = Volatile.Read(ref volatileStep);
        string modeTitle = StyleNames[(int)activeOpt.Style].ToUpperInvariant();
        SprocketGlTheme.WithCleanGuiColor(() =>
        {
            GUI.Label(new Rect(bar.x + 12f, bar.y, 250f, barH), $"DRAPING {modeTitle} · Step {step}/900", titleStyle);
            GUI.Label(hudFreezeRect, "Space: Freeze Here", btnStyle);
            GUI.Label(hudRestartRect, "↺ Restart", btnStyle);
            GUI.Label(hudCancelRect, "Esc", btnStyle);
        });
    }

    static void DrawPostDrapePopup()
    {
        hitButtons.Clear();
        scrollRows.Clear();

        float w = 310f;
        int rows = collapsed ? 0 : PopupRowCount();
        float headerH = 28f;
        float rowH = 26f;
        float h = headerH + (collapsed ? 0f : rows * rowH + 46f);

        Vector2 pos = ClampedPopupPos(w, h);
        winRect = new Rect(pos.x, pos.y, w, h);
        headerRect = new Rect(winRect.x, winRect.y, winRect.width, headerH);
        collapseBtn = new Rect(winRect.xMax - 54f, winRect.y + 3f, 22f, 22f);
        closeBtn = new Rect(winRect.xMax - 28f, winRect.y + 3f, 22f, 22f);
        hasPopupLayout = true;

        Vector2 mp = MouseGuiPos();

        if (SprocketGlTheme.EnsureMaterial())
        {
            bool pushed = false;
            try
            {
                GL.PushMatrix(); pushed = true;
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(winRect, SprocketGlTheme.Back);
                    SprocketGlTheme.DrawQuad(headerRect, SprocketGlTheme.Raised);
                    SprocketGlTheme.DrawRectOutline(winRect, SprocketGlTheme.Amber);
                    SprocketGlTheme.DrawQuad(collapseBtn, collapseBtn.Contains(mp) ? SprocketGlTheme.Hover : SprocketGlTheme.Field);
                    SprocketGlTheme.DrawQuad(closeBtn, closeBtn.Contains(mp) ? SprocketGlTheme.Hover : SprocketGlTheme.Field);
                }
            }
            finally { if (pushed) GL.PopMatrix(); }
        }

        SprocketGlTheme.WithCleanGuiColor(() =>
        {
            GUI.Label(new Rect(winRect.x + 10f, winRect.y, winRect.width - 70f, headerH), "CLOTH / NET  (INSTANT)", titleStyle);
            GUI.Label(collapseBtn, collapsed ? "▸" : "▾", btnStyle);
            GUI.Label(closeBtn, "×", btnStyle);

            if (collapsed) return;

            float x = winRect.x + 10f, rw = w - 20f, y = winRect.y + headerH + 6f;

            // Style cycler
            DrawChoiceRow(x, y, rw, "Style", StyleNames[(int)popupOpt.Style], mp, () =>
            {
                popupOpt = popupOpt with { Style = (ClothNetBuilder.ClothStyle)(((int)popupOpt.Style + 1) % StyleNames.Length) };
                ApplyFastPopupUpdate();
            });
            y += rowH;

            if (popupOpt.Style == ClothNetBuilder.ClothStyle.Tarp)
            {
                DrawChoiceRow(x, y, rw, "Hem lip", popupOpt.HemLip ? "ON" : "OFF", mp, () =>
                {
                    popupOpt = popupOpt with { HemLip = !popupOpt.HemLip };
                    ApplyFastPopupUpdate();
                });
                y += rowH;
            }
            else if (popupOpt.Style == ClothNetBuilder.ClothStyle.CamoNet)
            {
                DrawChoiceRow(x, y, rw, "Pattern", PatternNames[(int)popupOpt.Pattern], mp, () =>
                {
                    popupOpt = popupOpt with { Pattern = (ClothNetBuilder.NetPattern)(((int)popupOpt.Pattern + 1) % PatternNames.Length) };
                    ApplyFastPopupUpdate();
                });
                y += rowH;

                if (popupOpt.Pattern == ClothNetBuilder.NetPattern.BarracudaScrim)
                {
                    DrawStepRow(x, y, rw, "Scrim %", $"{popupOpt.ScrimDensity * 100f:0}%", mp, d =>
                    {
                        popupOpt = popupOpt with { ScrimDensity = Math.Clamp(popupOpt.ScrimDensity + d * 0.10f, 0f, 1f) };
                        ApplyFastPopupUpdate();
                    });
                    y += rowH;
                }

                DrawStepRow(x, y, rw, "Ragged %", $"{popupOpt.RaggedEdge * 100f:0}%", mp, d =>
                {
                    popupOpt = popupOpt with { RaggedEdge = Math.Clamp(popupOpt.RaggedEdge + d * 0.10f, 0f, 1f) };
                    ApplyFastPopupUpdate();
                });
                y += rowH;

                DrawStepRow(x, y, rw, "Hole %", $"{popupOpt.HoleShare * 100f:0}%", mp, d =>
                {
                    popupOpt = popupOpt with { HoleShare = Math.Clamp(popupOpt.HoleShare + d * 0.05f, 0.35f, 0.85f) };
                    ApplyFastPopupUpdate();
                });
                y += rowH;

                if (popupOpt.Pattern == ClothNetBuilder.NetPattern.Square)
                {
                    int holeMm = Math.Clamp((int)MathF.Round(popupOpt.HoleSizeMeters * 1000f), 2, 200);
                    DrawStepRow(x, y, rw, "Holes (mm)", $"{holeMm} mm", mp, d =>
                    {
                        int next = Math.Clamp((int)MathF.Round(popupOpt.HoleSizeMeters * 1000f) + d * 5, 2, 200);
                        popupOpt = popupOpt with { HoleSizeMeters = next / 1000f };
                        ApplyFastPopupUpdate();
                    });
                    y += rowH;
                }

                DrawStepRow(x, y, rw, "Seed", $"🎲 {popupOpt.Seed}", mp, d =>
                {
                    popupOpt = popupOpt with { Seed = popupOpt.Seed + d };
                    ApplyFastPopupUpdate();
                });
                y += rowH;
            }
            else if (popupOpt.Style == ClothNetBuilder.ClothStyle.CanvasBoot)
            {
                DrawStepRow(x, y, rw, "Pleats", popupOpt.Pleats.ToString(), mp, d =>
                {
                    popupOpt = popupOpt with { Pleats = Math.Clamp(popupOpt.Pleats + d, 2, 8) };
                    ApplyFastPopupUpdate();
                });
                y += rowH;

                DrawStepRow(x, y, rw, "Slack %", $"{popupOpt.Slack * 100f:0}%", mp, d =>
                {
                    popupOpt = popupOpt with { Slack = Math.Clamp(popupOpt.Slack + d * 0.05f, 1.0f, 1.4f) };
                    ApplyFastPopupUpdate();
                });
                y += rowH;

                DrawChoiceRow(x, y, rw, "Flip Axis 90°", popupOpt.RotateRoll90 ? "ON" : "OFF", mp, () =>
                {
                    popupOpt = popupOpt with { RotateRoll90 = !popupOpt.RotateRoll90 };
                    ApplyFastPopupUpdate();
                });
                y += rowH;
            }
            else if (popupOpt.Style == ClothNetBuilder.ClothStyle.RolledTarp)
            {
                DrawStepRow(x, y, rw, "Straps", popupOpt.StrapCount.ToString(), mp, d =>
                {
                    popupOpt = popupOpt with { StrapCount = Math.Clamp(popupOpt.StrapCount + d, 0, 5) };
                    ApplyFastPopupUpdate();
                });
                y += rowH;

                DrawChoiceRow(x, y, rw, "Rotate 90°", popupOpt.RotateRoll90 ? "ON" : "OFF", mp, () =>
                {
                    popupOpt = popupOpt with { RotateRoll90 = !popupOpt.RotateRoll90 };
                    ApplyFastPopupUpdate();
                });
                y += rowH;
            }

            // Thickness (1..10 mm)
            DrawStepRow(x, y, rw, "Thickness", $"{popupOpt.ThicknessMm} mm", mp, d =>
            {
                popupOpt = popupOpt with { ThicknessMm = Math.Clamp(popupOpt.ThicknessMm + d, 1, 10) };
                ApplyFastPopupUpdate();
            });
            y += rowH;

            // Re-drape button
            var redrapeRect = new Rect(x, y + 4f, rw, 24f);
            if (SprocketGlTheme.EnsureMaterial())
            {
                bool pushed = false;
                try
                {
                    GL.PushMatrix(); pushed = true;
                    GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                    if (SprocketGlTheme.BeginGlPass())
                    {
                        SprocketGlTheme.DrawQuad(redrapeRect, redrapeRect.Contains(mp) ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
                        SprocketGlTheme.DrawRectOutline(redrapeRect, SprocketGlTheme.Amber);
                    }
                }
                finally { if (pushed) GL.PopMatrix(); }
            }
            GUI.Label(redrapeRect, "↺ Re-drape (drop physics again)", btnStyle);
            hitButtons.Add((redrapeRect, () => Start(activeAddonVuid, popupOpt, activeLandsOn, activePicked, activeSkipHidden)));

            if (!string.IsNullOrEmpty(popupStatus))
                GUI.Label(new Rect(x, redrapeRect.yMax + 2f, rw, 16f), popupStatus, dimStyle);
        });
    }

    static void DrawChoiceRow(float x, float y, float w, string label, string value, Vector2 mp, Action onClick)
    {
        var btn = new Rect(x + 106f, y + 2f, w - 106f, 22f);
        if (SprocketGlTheme.EnsureMaterial())
        {
            bool pushed = false;
            try
            {
                GL.PushMatrix(); pushed = true;
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    bool hov = btn.Contains(mp);
                    SprocketGlTheme.DrawQuad(btn, hov ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
                    SprocketGlTheme.DrawRectOutline(btn, hov ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);
                }
            }
            finally { if (pushed) GL.PopMatrix(); }
        }
        GUI.Label(new Rect(x, y, 102f, 24f), label, labelStyle);
        GUI.Label(btn, value, btnStyle);
        hitButtons.Add((btn, onClick));
    }

    static void DrawStepRow(float x, float y, float w, string label, string value, Vector2 mp, Action<int> onStep)
    {
        var field = new Rect(x + 106f, y + 2f, w - 106f, 22f);
        var minus = new Rect(field.x, field.y, 24f, field.height);
        var plus = new Rect(field.xMax - 24f, field.y, 24f, field.height);
        if (SprocketGlTheme.EnsureMaterial())
        {
            bool pushed = false;
            try
            {
                GL.PushMatrix(); pushed = true;
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(field, SprocketGlTheme.Field);
                    SprocketGlTheme.DrawQuad(minus, minus.Contains(mp) ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
                    SprocketGlTheme.DrawQuad(plus, plus.Contains(mp) ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
                    SprocketGlTheme.DrawRectOutline(field, field.Contains(mp) ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);
                }
            }
            finally { if (pushed) GL.PopMatrix(); }
        }
        GUI.Label(new Rect(x, y, 102f, 24f), label, labelStyle);
        GUI.Label(minus, "-", btnStyle);
        GUI.Label(plus, "+", btnStyle);
        GUI.Label(new Rect(minus.xMax, field.y, plus.xMin - minus.xMax, field.height), value, btnStyle);

        hitButtons.Add((minus, () => onStep(-1)));
        hitButtons.Add((plus, () => onStep(1)));
        scrollRows.Add((field, onStep));
    }
}
