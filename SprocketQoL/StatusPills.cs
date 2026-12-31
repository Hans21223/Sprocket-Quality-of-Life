using UnityEngine;
using UnityEngine.InputSystem;

namespace SprocketQoL;

/// Subtle top-center Battle-Editor status pill bar shown only when Plugin.ShowStatusPills is enabled
/// AND at least one non-default editor mode is active. Strictly processes clicks/scrolls in Update() only,
/// draws only on EventType.Repaint, uses direct MeshTools/IsolateView properties (zero reflection), and
/// caches laid-out pill rects keyed by a lightweight state hash + screen size for 0 B idle repaints.
internal static class StatusPills
{
    sealed record Pill(
        string Label,
        Color Accent,
        Action OnClick,
        Action<float>? OnScroll = null,
        Action? OnRightClick = null,
        bool IsResetAll = false);

    static readonly Color WarmMuted = new(0.75f, 0.65f, 0.45f, 1f);
    static readonly Color OliveAccent = new(0.58f, 0.68f, 0.48f, 1f);

    static readonly List<(Rect Rect, Pill Pill)> drawn = new();
    static readonly List<Pill> scratchPills = new(16);
    static GUIStyle? pillStyle;

    static int cachedLayoutHash;
    static int cachedScreenW = -1, cachedScreenH = -1;
    static bool hasCachedLayout;

    internal static bool PointerOver { get; private set; }

    static string FalloffName() => MeshTools.ProportionalFalloff.ToString();

    static void CycleFalloff()
    {
        var values = Enum.GetValues<PrecisionGeometry.FalloffShape>();
        var cur = MeshTools.ProportionalFalloff;
        int idx = Array.IndexOf(values, cur);
        var next = values[(idx + 1) % values.Length];
        MeshTools.ProportionalFalloff = next;
        Hotkeys.Current?.RequestRedraw();
        DesignEditor.Instance?.Say($"Proportional falloff: {next}", 3);
    }

    /// Concise summary of active mesh/snapping/tool overrides for the top of the Quality of Life inspector card.
    internal static bool AnyMeshModeActive(out string summary)
    {
        var items = new List<string>(6);
        if (MeshTools.ProportionalOn) items.Add($"Proportional ({MeshTools.ProportionalRadiusMm:0} mm)");
        if (Plugin.PredictiveBuild?.Value == true) items.Add("Predict Snap");
        if (MeshTools.HalfGridOn) items.Add("0.5 mm Grid");
        if (Plugin.RelativeSnap?.Value == true) items.Add("Relative Snap");
        if ((Plugin.RotationSnap?.Value ?? 0f) > 0f) items.Add($"Rot Snap {Plugin.RotationSnap!.Value:0.##}°");
        if (TransformOrientation.IsNonGlobal) items.Add($"Gizmo: {TransformOrientation.CurrentLabel}");
        if (Plugin.LegacyToolMode?.Value == true) items.Add("Legacy Mode");
        summary = items.Count > 0 ? string.Join(" · ", items) : "";
        return items.Count > 0;
    }

    static bool Visible() =>
        (Plugin.ShowStatusPills?.Value ?? true)
        && DesignEditor.Instance?.IsReady == true
        && !PhotoShot.Capturing
        && !DrawingSheet.Capturing
        && !ObjTransfer.BlocksInput
        && !EditorModal.BlocksInput;

    internal static void ResetAllPublic() => ResetAllTemporaryModes();

    static void ResetAllTemporaryModes()
    {
        if (IsolateView.Active) IsolateView.ShowAllWithFeedback();
        if (MeshTools.ProportionalOn) Keybinds.Press("proportional");
        if (Plugin.PredictiveBuild?.Value == true) Plugin.PredictiveBuild.Value = false;
        if (MeshTools.HalfGridOn)
        {
            MeshTools.HalfGridOn = false;
            MeshTools.RestoreHalfGridNow();
        }
        if (Plugin.RelativeSnap?.Value == true) Plugin.RelativeSnap.Value = false;
        if ((Plugin.RotationSnap?.Value ?? 0f) > 0f) Plugin.RotationSnap!.Value = 0f;
        if (Plugin.HidePartHighlight?.Value == true) { Plugin.HidePartHighlight.Value = false; PartHighlightToggle.ApplyNow(); }
        if (Plugin.TurretPreviewAlways?.Value == true) Plugin.TurretPreviewAlways.Value = false;
        if (MeshTools.HasFlashlight) Keybinds.Press("flashlight");
        if (MeshTools.FullbrightOn) MeshTools.ToggleFullbright();
        if (MeshTools.ShadowsOff) Keybinds.Press("shadows");
        if (MeshTools.OrthoOn) Keybinds.Press("ortho");
        if (TransformOrientation.IsNonGlobal) TransformOrientation.ResetToGlobal();
        if (ReferenceBlueprints.AnyVisible) ReferenceBlueprints.HideAll();
        if (PartPaintStudio.BrushActive) PartPaintStudio.ExitBrush();
        if (Plugin.LegacyToolMode?.Value == true) Plugin.LegacyToolMode.Value = false;
        if (Plugin.RecordDrives?.Value == true) Plugin.RecordDrives.Value = false;
        Hotkeys.Current?.RequestRedraw();
        DesignEditor.Instance?.Say("All temporary QoL modes turned off.", 4);
    }

    static int ComputeStateHash()
    {
        var hc = new HashCode();
        bool barOn = ViewportToolbar.IsActiveAndVisible;
        bool hideLeft = barOn && (Plugin.BottomToolbarTransformGroup?.Value ?? true);
        bool hideRight = barOn && (Plugin.BottomToolbarViewGroup?.Value ?? true);
        hc.Add(hideLeft);
        hc.Add(hideRight);
        if (!hideRight)
        {
            hc.Add(IsolateView.Active);
            if (IsolateView.Active)
            {
                hc.Add(IsolateView.HiddenCount);
                hc.Add((int)MathF.Round(Plugin.HiddenPartOpacity?.Value ?? 0f));
            }
            hc.Add(Plugin.HidePartHighlight?.Value == true);
            hc.Add(Plugin.TurretPreviewAlways?.Value == true);
            hc.Add(MeshTools.HasFlashlight);
            hc.Add(MeshTools.FullbrightOn);
            hc.Add(MeshTools.ShadowsOff);
            hc.Add(MeshTools.OrthoOn);
        }
        if (!hideLeft)
        {
            hc.Add(MeshTools.ProportionalOn);
            if (MeshTools.ProportionalOn)
            {
                hc.Add((int)MathF.Round(MeshTools.ProportionalRadiusMm));
                hc.Add((int)MeshTools.ProportionalFalloff);
            }
            hc.Add(Plugin.PredictiveBuild?.Value == true);
            hc.Add(MeshTools.HalfGridOn);
            hc.Add(Plugin.RelativeSnap?.Value == true);
            hc.Add((int)MathF.Round((Plugin.RotationSnap?.Value ?? 0f) * 100f));
            hc.Add(TransformOrientation.IsNonGlobal);
            if (TransformOrientation.IsNonGlobal)
            {
                hc.Add((int)TransformOrientation.CurrentSpace);
                hc.Add(TransformOrientation.ActivePlateIndex);
                hc.Add(TransformOrientation.CandidatePlateCount);
                hc.Add((int)MathF.Round(TransformOrientation.ActivePlateSlopeDeg * 10f));
            }
        }
        hc.Add(Plugin.LegacyToolMode?.Value == true);
        hc.Add(KnifeBisectSession.StatusLabel);
        hc.Add(FlushMountSession.Picking);
        hc.Add(ReferenceBlueprints.AnyVisible);
        hc.Add(PartPaintStudio.BrushActive);
        if (PartPaintStudio.BrushActive) hc.Add(PartPaintStudio.ActiveBrushLabel);
        hc.Add(Plugin.RecordDrives?.Value == true);
        return hc.ToHashCode();
    }

    static void RebuildPillsAndLayout()
    {
        scratchPills.Clear();
        Color amber = SprocketGlTheme.Amber;

        bool barOn = ViewportToolbar.IsActiveAndVisible;
        bool hideLeft = barOn && (Plugin.BottomToolbarTransformGroup?.Value ?? true);
        bool hideRight = barOn && (Plugin.BottomToolbarViewGroup?.Value ?? true);

        if (!hideRight && IsolateView.Active)
        {
            int hidden = IsolateView.HiddenCount;
            float op = Plugin.HiddenPartOpacity?.Value ?? 0f;
            string opSuffix = op > 0.5f ? $" ({op:0}%)" : "";
            string label = hidden > 0
                ? $"Hidden: {hidden}{opSuffix} · {Keybinds.Shown("showAllParts")} Show"
                : $"Isolated{opSuffix} · {Keybinds.Shown("isolate")} Exit";
            scratchPills.Add(new Pill(label, amber, IsolateView.ShowAllWithFeedback, delta =>
            {
                if (Plugin.HiddenPartOpacity == null) return;
                float next = Math.Clamp(MathF.Round((Plugin.HiddenPartOpacity.Value + (delta > 0 ? 5f : -5f)) / 5f) * 5f, 0f, 60f);
                Plugin.HiddenPartOpacity.Value = next;
                IsolateView.RefreshOpacity();
            }));
        }

        if (!hideLeft && MeshTools.ProportionalOn)
        {
            float radius = MeshTools.ProportionalRadiusMm;
            string falloff = FalloffName();
            scratchPills.Add(new Pill(
                $"Proportional: {radius:0} mm ({falloff}) · {Keybinds.Shown("proportional")} Off",
                amber,
                () => Keybinds.Press("proportional"),
                delta =>
                {
                    bool fine = Keyboard.current?.shiftKey.isPressed == true;
                    float step = fine ? 10f : 50f;
                    MeshTools.ProportionalRadiusMm = Math.Clamp(MeshTools.ProportionalRadiusMm + (delta > 0 ? step : -step), 10f, 5000f);
                    Hotkeys.Current?.RequestRedraw();
                },
                CycleFalloff));
        }

        if (!hideLeft && Plugin.PredictiveBuild?.Value == true)
            scratchPills.Add(new Pill($"Predict Snap · Hold {Keybinds.Shown("applyPrediction")} · ×", amber, () =>
            {
                Plugin.PredictiveBuild.Value = false;
                Hotkeys.Current?.RequestRedraw();
            }));

        if (!hideLeft && MeshTools.HalfGridOn)
            scratchPills.Add(new Pill("0.5 mm Grid · ×", WarmMuted, () =>
            {
                MeshTools.HalfGridOn = false;
                MeshTools.RestoreHalfGridNow();
                Hotkeys.Current?.RequestRedraw();
            }));

        if (!hideLeft && Plugin.RelativeSnap?.Value == true)
            scratchPills.Add(new Pill("Relative Snap · ×", WarmMuted, () =>
            {
                Plugin.RelativeSnap.Value = false;
                Hotkeys.Current?.RequestRedraw();
            }));

        if (!hideLeft && (Plugin.RotationSnap?.Value ?? 0f) > 0f)
        {
            float step = Plugin.RotationSnap!.Value;
            scratchPills.Add(new Pill($"Rot Snap: {step:0.##}° · ×", WarmMuted,
                () => { Plugin.RotationSnap.Value = 0f; Hotkeys.Current?.RequestRedraw(); },
                delta =>
                {
                    bool fine = Keyboard.current?.shiftKey.isPressed == true;
                    float inc = fine ? 0.5f : 1f;
                    float next = Math.Clamp(MathF.Round((Plugin.RotationSnap.Value + (delta > 0 ? inc : -inc)) * 4f) / 4f, 0f, 90f);
                    Plugin.RotationSnap.Value = next;
                    Hotkeys.Current?.RequestRedraw();
                }));
        }

        if (!hideRight && Plugin.HidePartHighlight?.Value == true)
            scratchPills.Add(new Pill("Highlight Hidden · ×", amber, () =>
            {
                Plugin.HidePartHighlight.Value = false;
                PartHighlightToggle.ApplyNow();
            }));

        if (!hideRight && Plugin.TurretPreviewAlways?.Value == true)
            scratchPills.Add(new Pill("Turret Arcs: Always · ×", WarmMuted, () =>
            {
                Plugin.TurretPreviewAlways.Value = false;
            }));

        if (!hideRight && MeshTools.HasFlashlight)
            scratchPills.Add(new Pill($"Flashlight · {Keybinds.Shown("flashlight")}", WarmMuted, () => Keybinds.Press("flashlight")));

        if (!hideRight && MeshTools.FullbrightOn)
            scratchPills.Add(new Pill($"Fullbright · {Keybinds.Shown("fullbright")}", amber, MeshTools.ToggleFullbright));

        if (!hideRight && MeshTools.ShadowsOff)
            scratchPills.Add(new Pill($"No Shadows · {Keybinds.Shown("shadows")}", WarmMuted, () => Keybinds.Press("shadows")));

        if (!hideRight && MeshTools.OrthoOn)
            scratchPills.Add(new Pill($"Ortho · {Keybinds.Shown("ortho")}", OliveAccent,
                () => Keybinds.Press("ortho"),
                delta =>
                {
                    float cur = MeshTools.OrthoZoom;
                    MeshTools.OrthoZoom = Math.Clamp(cur * (delta > 0 ? 1.15f : 1f / 1.15f), 0.1f, 10f);
                    Hotkeys.Current?.RequestRedraw();
                },
                () =>
                {
                    MeshTools.OrthoBackdrop = (MeshTools.OrthoBackdrop + 1) % 4;
                    Hotkeys.Current?.RequestRedraw();
                }));

        if (Plugin.LegacyToolMode?.Value == true)
            scratchPills.Add(new Pill("Legacy Mode (Popups Off) · ×", SprocketGlTheme.Error, () =>
            {
                Plugin.LegacyToolMode.Value = false;
                DesignEditor.Instance?.Say("Legacy tool mode off — interactive drag & popups enabled.", 4);
            }));

        if (!hideLeft && TransformOrientation.IsNonGlobal)
        {
            string gizmoLabel = TransformOrientation.CurrentSpace == GizmoSpace.PlateAngle
                ? $"Gizmo: Plate {TransformOrientation.ActivePlateSlopeDeg:0.0}°"
                  + (TransformOrientation.CandidatePlateCount > 1 ? $" ({TransformOrientation.ActivePlateIndex + 1}/{TransformOrientation.CandidatePlateCount})" : "")
                  + " · [Click: Global]"
                : $"Gizmo: {TransformOrientation.CurrentLabel} · [Click: Global]";
            scratchPills.Add(new Pill(gizmoLabel, amber, TransformOrientation.ResetToGlobal,
                OnRightClick: TransformOrientation.CandidatePlateCount > 1 ? TransformOrientation.CyclePlateCandidate : null));
        }

        if (KnifeBisectSession.StatusLabel is { Length: > 0 } knifeLabel)
            scratchPills.Add(new Pill(knifeLabel, amber, KnifeBisectSession.Cancel));

        if (FlushMountSession.Picking)
            scratchPills.Add(new Pill("Flush-Mount · [Click plate · Esc: Cancel]", amber, FlushMountSession.Cancel));

        if (ReferenceBlueprints.AnyVisible)
            scratchPills.Add(new Pill("3D Blueprints · [Click: Hide]", OliveAccent, ReferenceBlueprints.HideAll));

        if (PartPaintStudio.BrushActive)
            scratchPills.Add(new Pill($"Paint Brush: {PartPaintStudio.ActiveBrushLabel} · {Keybinds.Shown("paintBrush")} Exit", amber, PartPaintStudio.ExitBrush));

        if (Plugin.RecordDrives?.Value == true)
            scratchPills.Add(new Pill("Drive Rec · ×", SprocketGlTheme.Error, () =>
            {
                Plugin.RecordDrives.Value = false;
                DesignEditor.Instance?.Say("Drive recording stopped.", 3);
            }));

        if (scratchPills.Count >= 2)
            scratchPills.Add(new Pill("↺ All Off", SprocketGlTheme.Error, ResetAllTemporaryModes, IsResetAll: true));

        drawn.Clear();
        if (scratchPills.Count == 0) return;

        EnsureStyle();
        const float padX = 11f, gapX = 6f, gapY = 4f, height = 24f, topY = 10f;
        float maxRowW = Math.Max(320f, Screen.width - 120f);

        var rows = new List<(List<(Pill Pill, float Width)> Items, float TotalW)>();
        var curRow = new List<(Pill, float)>();
        float curW = 0f;
        for (int i = 0; i < scratchPills.Count; i++)
        {
            float w = Math.Max(72f, pillStyle!.CalcSize(new GUIContent(scratchPills[i].Label)).x + padX * 2f);
            float add = (curRow.Count > 0 ? gapX : 0f) + w;
            if (curRow.Count > 0 && curW + add > maxRowW)
            {
                rows.Add((curRow, curW));
                curRow = new();
                curW = 0f;
                add = w;
            }
            curRow.Add((scratchPills[i], w));
            curW += add;
        }
        if (curRow.Count > 0) rows.Add((curRow, curW));

        float y = topY;
        for (int r = 0; r < rows.Count; r++)
        {
            var (items, totalW) = rows[r];
            float x = (Screen.width - totalW) * 0.5f;
            for (int j = 0; j < items.Count; j++)
            {
                var (pill, w) = items[j];
                drawn.Add((new Rect(x, y, w, height), pill));
                x += w + gapX;
            }
            y += height + gapY;
        }
    }

    internal static void Update()
    {
        PointerOver = false;
        if (!Visible())
        {
            if (drawn.Count > 0) drawn.Clear();
            hasCachedLayout = false;
            return;
        }
        if (drawn.Count == 0 || Mouse.current is not { } mouse) return;

        var mp = mouse.position.ReadValue();
        var guiPos = new Vector2(mp.x, Screen.height - mp.y);
        for (int i = 0; i < drawn.Count; i++)
        {
            var (rect, pill) = drawn[i];
            if (!rect.Contains(guiPos)) continue;
            PointerOver = true;
            InputShield.Claim();
            if (mouse.leftButton.wasPressedThisFrame)
            {
                try { pill.OnClick(); }
                catch (Exception ex) { Plugin.ModLog.LogWarning("StatusPills click: " + ex.Message); }
                hasCachedLayout = false;
                return;
            }
            if (pill.OnRightClick != null && mouse.rightButton.wasPressedThisFrame)
            {
                try { pill.OnRightClick(); }
                catch (Exception ex) { Plugin.ModLog.LogWarning("StatusPills right-click: " + ex.Message); }
                hasCachedLayout = false;
                return;
            }
            if (pill.OnScroll != null)
            {
                float scrollY = mouse.scroll.ReadValue().y;
                if (MathF.Abs(scrollY) > 0.01f)
                {
                    try { pill.OnScroll(scrollY); }
                    catch (Exception ex) { Plugin.ModLog.LogWarning("StatusPills scroll: " + ex.Message); }
                    hasCachedLayout = false;
                    return;
                }
            }
            return;
        }
    }

    internal static void Draw()
    {
        if (Event.current?.type != EventType.Repaint) return;

        if (!Visible())
        {
            if (drawn.Count > 0) drawn.Clear();
            hasCachedLayout = false;
            return;
        }

        int hash = ComputeStateHash();
        if (!hasCachedLayout || hash != cachedLayoutHash || cachedScreenW != Screen.width || cachedScreenH != Screen.height)
        {
            cachedLayoutHash = hash;
            cachedScreenW = Screen.width;
            cachedScreenH = Screen.height;
            hasCachedLayout = true;
            RebuildPillsAndLayout();
        }

        if (drawn.Count == 0) return;

        Vector2 guiMouse = new(-1000f, -1000f);
        if (Mouse.current is { } m)
        {
            var mp = m.position.ReadValue();
            guiMouse = new Vector2(mp.x, Screen.height - mp.y);
        }

        if (SprocketGlTheme.EnsureMaterial())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    for (int i = 0; i < drawn.Count; i++)
                    {
                        var (rect, pill) = drawn[i];
                        bool hover = rect.Contains(guiMouse);
                        var bg = hover ? SprocketGlTheme.Hover : SprocketGlTheme.Back;
                        var border = hover ? SprocketGlTheme.Amber : SprocketGlTheme.Edge;
                        var accent = hover ? SprocketGlTheme.Amber : pill.Accent;
                        SprocketGlTheme.DrawQuad(rect, bg);
                        SprocketGlTheme.DrawQuad(new Rect(rect.x + 1f, rect.y + 1f, Math.Max(0f, rect.width - 2f), 2f), accent);
                        SprocketGlTheme.DrawRectOutline(rect, border);
                    }
                }
            }
            finally { GL.PopMatrix(); }
        }

        SprocketGlTheme.WithCleanGuiColor(() =>
        {
            for (int i = 0; i < drawn.Count; i++)
                GUI.Label(drawn[i].Rect, drawn[i].Pill.Label, pillStyle);
        });
    }

    static void EnsureStyle()
    {
        pillStyle ??= new GUIStyle(GUI.skin.label)
        {
            alignment = TextAnchor.MiddleCenter,
            fontSize = 12,
            fontStyle = FontStyle.Bold,
            wordWrap = false,
            normal = { textColor = SprocketGlTheme.Ink },
        };
    }
}
