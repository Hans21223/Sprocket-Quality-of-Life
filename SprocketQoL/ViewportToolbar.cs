using DesignerFramework.Overlays;
using DesignerFramework.UI;
using Sprocket.Selection;
using Sprocket.UI;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using static SprocketQoL.ViewportToolbarMath;

namespace SprocketQoL;

/// Native uGUI QoL Bottom Viewport Toolbar cloned directly from Sprocket's `Sprocket.UI.Tab` tiles
/// (`TransformModeSelectUI.modeButtons[0]`), docking Group A (Transform & Snap) beside the left transform bar
/// and Group B (View & Lighting) beside the right Exterior/Interior/Armour view bar.
/// Matches base-game diagonal-hatch tiles, bronze active highlight, native COM/Selection drop-up styling,
/// CanvasScaler scaling, modal Z-order, and Sprocket.Tooltip.Service native tooltips.
internal static class ViewportToolbar
{
    sealed class TileEntry
    {
        public readonly string Id;
        public readonly bool IsLeft;
        public readonly int GroupId;
        public readonly bool IsNarrow;
        public readonly IconKind DefaultIcon;
        public readonly Func<bool> IsActive;
        public readonly Func<bool>? IsVisible;
        public readonly Func<IconKind>? DynamicIcon;
        public readonly Func<(string Header, string Body)> Tooltip;
        public readonly Action OnLeftClick;
        public readonly Action? OnRightClick;
        public readonly Action<float>? OnScroll;

        public GameObject? Go;
        public RectTransform? Rect;
        public Graphic? BgGraphic;
        public Image? IconImage;
        public int LastVisualMode = -1; // 0 = normal, 1 = hover, 2 = active
        public IconKind LastIcon = (IconKind)(-1);

        public TileEntry(
            string id, bool isLeft, int groupId, IconKind icon,
            Func<bool> isActive,
            Func<(string Header, string Body)> tooltip,
            Action onLeftClick,
            Action? onRightClick = null,
            Action<float>? onScroll = null,
            Func<bool>? isVisible = null,
            Func<IconKind>? dynamicIcon = null,
            bool isNarrow = false)
        {
            Id = id; IsLeft = isLeft; GroupId = groupId; IsNarrow = isNarrow; DefaultIcon = icon;
            IsActive = isActive; Tooltip = tooltip;
            OnLeftClick = onLeftClick; OnRightClick = onRightClick; OnScroll = onScroll;
            IsVisible = isVisible; DynamicIcon = dynamicIcon;
        }
    }

    static readonly float[] RotSnapSteps = { 0f, 1f, 2.5f, 5f, 7.5f, 10f, 15f, 22.5f, 45f };
    static readonly string[] BackdropNames = { "None", "Dark", "Blueprint", "Light" };
    static readonly Color HoverIconColor = new(1f, 0.90f, 0.68f, 1f);

    // Native COM / Selection drop-up menu palette
    static readonly Color PopPanelFill = new(0.118f, 0.110f, 0.098f, 0.95f);
    static readonly Color PopPanelBorder = new(0.345f, 0.298f, 0.235f, 0.88f);
    static readonly Color PopHeaderFill = new(0.063f, 0.059f, 0.055f, 0.96f);
    static readonly Color PopHeaderBorder = new(0.051f, 0.047f, 0.043f, 0.98f);
    static readonly Color PopHeaderText = new(0.878f, 0.671f, 0.431f, 1f);       // #E0AB6E
    static readonly Color PopCheckOnFill = new(0.988f, 0.878f, 0.690f, 1f);      // #FCE0B0
    static readonly Color PopCheckOffFill = new(0.094f, 0.086f, 0.078f, 1f);
    static readonly Color PopCheckOffBorder = new(0.298f, 0.271f, 0.239f, 1f);   // #4C453D
    static readonly Color PopSliderTrack = new(0.086f, 0.082f, 0.078f, 1f);      // #161514
    static readonly Color PopSliderFill = new(0.569f, 0.431f, 0.278f, 1f);       // #916E47
    static readonly Color PopSliderThumb = new(0.988f, 0.878f, 0.690f, 1f);      // #FCE0B0
    static readonly Color PopBtnFill = new(0.145f, 0.141f, 0.133f, 1f);          // #252422
    static readonly Color PopBtnHover = new(0.208f, 0.196f, 0.180f, 1f);         // #35322E
    static readonly Color PopBtnBorder = new(0.051f, 0.047f, 0.043f, 1f);        // #0D0C0B

    enum PopoverKind { None, Left, Right }
    sealed record PopSection(Rect Rect, string Title);
    sealed record PopToggle(Rect Row, Rect CheckBox, string Label, bool Active, Action OnClick);
    sealed record PopButton(Rect Rect, string Label, bool Active, Action OnClick);
    sealed record PopSlider(Rect Track, Rect Row, string Label, string ValueText, float Fraction, Action<float> SetFraction);

    static PopoverKind openPopover = PopoverKind.None;
    static Rect popoverRect;
    static readonly List<PopSection> popSections = new();
    static readonly List<PopToggle> popToggles = new();
    static readonly List<PopButton> popButtons = new();
    static readonly List<PopSlider> popSliders = new();
    static int draggingSliderIdx = -1;
    static GUIStyle? popSectionStyle, popLabelStyle, popValStyle, popBtnStyle;

    static readonly Dictionary<IconKind, Sprite> spriteCache = new();
    static readonly List<UnityAction> keptCallbacks = new();
    static readonly List<TileEntry> leftTiles = new();
    static readonly List<TileEntry> rightTiles = new();
    static readonly List<TileEntry> activeLeftScratch = new(12);
    static readonly List<TileEntry> activeRightScratch = new(12);

    static TransformModeSelectUI? nativeTransformBar;
    static OverlaySelectUI? nativeOverlayBar;

    /// Returns Sprocket's active native transform mode index from the bottom-left bar:
    /// `0` = Scale, `1` = Move, `2` = Rotate (defaults to `1` = Move if unavailable).
    internal static int ActiveNativeTransformModeIndex
    {
        get
        {
            if (nativeTransformBar == null || nativeTransformBar.modeButtons == null) return 1;
            var arr = nativeTransformBar.modeButtons;
            for (int i = 0; i < arr.Length; i++)
                if (arr[i].button != null && arr[i].button.State == TabState.Selected)
                    return i;
            return 1;
        }
    }

    /// Reads or writes Sprocket's base-game Mirror (Symmetry) toggle from the cached native transform bar.
    internal static bool? NativeSymmetry
    {
        get => nativeTransformBar?.modes != null ? nativeTransformBar.modes.Symmetry : null;
        set
        {
            if (value.HasValue && nativeTransformBar?.modes != null)
                nativeTransformBar.modes.Symmetry = value.Value;
        }
    }
    static Canvas? barCanvas;
    static RectTransform? barParent;
    static GameObject? leftRoot;
    static GameObject? rightRoot;
    static float cachedTileSize = 32f;
    static float cachedNarrowWidth = 17f;
    static Color normalBgColor = new(0.10f, 0.10f, 0.10f, 1.0f);
    static Color hoverBgColor = new(0.22f, 0.20f, 0.18f, 1.0f);
    static Color selectedBgColor = new(0.57f, 0.43f, 0.28f, 1.0f);
    static int builtSession = -1;
    static float nextDiscoverAt;
    static float nextLayoutScanAt;
    static float cachedLeftMaxX, cachedRightMinX, cachedCenterY;
    static bool hasCachedAnchors;
    static int lastLayoutScreenW = -1, lastLayoutScreenH = -1;
    static bool lastShowLeft, lastShowRight;
    static int lastVisibilityMask = -1;
    static float barMaxScreenY = 96f;

    static TileEntry? hoveredTile;
    static float hoverEnteredAt;
    static bool nativeTooltipShown;
    static string fallbackHeader = "", fallbackBody = "";
    static Vector2 fallbackPos;
    static GUIStyle? tipHeaderStyle, tipBodyStyle;

    internal static bool PointerOver { get; private set; }
    internal static bool IsActiveAndVisible =>
        (Plugin.ShowBottomToolbar?.Value ?? true)
        && leftRoot != null && rightRoot != null
        && (leftRoot.activeInHierarchy || rightRoot.activeInHierarchy);

    static string FalloffName() => MeshTools.ProportionalFalloff.ToString();

    static void CycleFalloff()
    {
        var values = Enum.GetValues<PrecisionGeometry.FalloffShape>();
        var cur = MeshTools.ProportionalFalloff;
        var next = values[(Array.IndexOf(values, cur) + 1) % values.Length];
        MeshTools.ProportionalFalloff = next;
        Hotkeys.Current?.RequestRedraw();
        DesignEditor.Instance?.Say($"Proportional falloff: {next}", 3);
    }

    static int ActiveBarModeCount()
    {
        int c = 0;
        if (TransformOrientation.IsNonGlobal) c++;
        if (MeshTools.ProportionalOn) c++;
        if (MeshTools.HalfGridOn) c++;
        if (Plugin.PredictiveBuild?.Value == true) c++;
        if (Plugin.RelativeSnap?.Value == true) c++;
        if ((Plugin.RotationSnap?.Value ?? 0f) > 0f) c++;
        if (IsolateView.Active) c++;
        if (MeshTools.OrthoOn) c++;
        if (MeshTools.FullbrightOn) c++;
        if (MeshTools.HasFlashlight) c++;
        if (MeshTools.ShadowsOff) c++;
        if (Plugin.TurretPreviewAlways?.Value == true) c++;
        if (Plugin.HidePartHighlight?.Value == true) c++;
        return c;
    }

    static Sprite GetSprite(IconKind kind)
    {
        if (spriteCache.TryGetValue(kind, out var existing) && existing != null) return existing;
        var rgba = RenderIconRgba(kind);
        var tex = new Texture2D(IconSize, IconSize, TextureFormat.RGBA32, false)
        {
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp,
            hideFlags = HideFlags.HideAndDontSave,
        };
        tex.LoadRawTextureData(rgba);
        tex.Apply(false, false);
        var spr = Sprite.Create(tex, new Rect(0, 0, IconSize, IconSize), new Vector2(0.5f, 0.5f), 100f);
        spr.hideFlags = HideFlags.HideAndDontSave;
        spriteCache[kind] = spr;
        return spr;
    }

    static void DefineTiles()
    {
        leftTiles.Clear();
        rightTiles.Clear();

        // Group A — Transform & Snap (Left cluster beside TransformModeSelectUI)
        leftTiles.Add(new TileEntry(
            "gizmo", true, 0, IconKind.GizmoGlobal,
            () => TransformOrientation.IsNonGlobal,
            () =>
            {
                string mode = TransformOrientation.CurrentSpace == GizmoSpace.PlateAngle && TransformOrientation.CandidatePlateCount > 0
                    ? $"Plate ({TransformOrientation.ActivePlateSlopeDeg:0.0}°"
                      + (TransformOrientation.CandidatePlateCount > 1 ? $" · {TransformOrientation.ActivePlateIndex + 1}/{TransformOrientation.CandidatePlateCount}" : "") + ")"
                    : TransformOrientation.CurrentLabel;
                return ($"Gizmo Space: {mode} ({Keybinds.Shown("gizmoSpace")})",
                    "LMB: cycle Global / Plate / Local / Normal · RMB: Global · Scroll: cycle touching plates");
            },
            TransformOrientation.CycleSpace,
            () => { TransformOrientation.ResetToGlobal(); DesignEditor.Instance?.Say("Transform Gizmo: Global", 2); },
            _ => { if (TransformOrientation.CurrentSpace == GizmoSpace.PlateAngle && TransformOrientation.CandidatePlateCount > 1) TransformOrientation.CyclePlateCandidate(); },
            dynamicIcon: () => TransformOrientation.CurrentSpace switch
            {
                GizmoSpace.PlateAngle => IconKind.GizmoPlate,
                GizmoSpace.LocalPart => IconKind.GizmoLocal,
                GizmoSpace.NormalOrEdge => IconKind.GizmoNormal,
                GizmoSpace.Reference => IconKind.GizmoRef,
                _ => IconKind.GizmoGlobal,
            }));

        leftTiles.Add(new TileEntry(
            "cyclePlate", true, 0, IconKind.CyclePlate,
            () => true,
            () => ($"Cycle Crease Plate ({TransformOrientation.ActivePlateIndex + 1}/{TransformOrientation.CandidatePlateCount} · {TransformOrientation.ActivePlateSlopeDeg:0.0}°)",
                $"LMB or Alt+{Keybinds.Shown("gizmoSpace")}: switch to the next touching armour plate angle"),
            TransformOrientation.CyclePlateCandidate,
            isVisible: () => TransformOrientation.CurrentSpace == GizmoSpace.PlateAngle && TransformOrientation.CandidatePlateCount > 1));

        leftTiles.Add(new TileEntry(
            "proportional", true, 0, IconKind.Proportional,
            () => MeshTools.ProportionalOn,
            () => ($"Proportional Editing ({Keybinds.Shown("proportional")}): {(MeshTools.ProportionalOn ? $"{MeshTools.ProportionalRadiusMm:0} mm · {FalloffName()}" : "OFF")}",
                "LMB: toggle · Scroll: radius ±50 mm (Shift ±10 mm) · RMB: cycle falloff"),
            () => Keybinds.Press("proportional"),
            CycleFalloff,
            delta =>
            {
                float step = Keyboard.current?.shiftKey.isPressed == true ? 10f : 50f;
                MeshTools.ProportionalRadiusMm = Math.Clamp(MeshTools.ProportionalRadiusMm + (delta > 0 ? step : -step), 10f, 5000f);
                Hotkeys.Current?.RequestRedraw();
            }));

        leftTiles.Add(new TileEntry(
            "halfGrid", true, 1, IconKind.HalfGrid,
            () => MeshTools.HalfGridOn,
            () => ($"0.5 mm Fine Grid: {(MeshTools.HalfGridOn ? "ON" : "OFF")}",
                "LMB: toggle 0.5 mm fine grid spacing when editing structures"),
            () =>
            {
                bool next = !MeshTools.HalfGridOn;
                MeshTools.HalfGridOn = next;
                if (!next) MeshTools.RestoreHalfGridNow();
                Hotkeys.Current?.RequestRedraw();
                DesignEditor.Instance?.Say(next ? "0.5 mm fine grid ON." : "0.5 mm fine grid OFF.", 3);
            }));

        leftTiles.Add(new TileEntry(
            "predictSnap", true, 1, IconKind.PredictSnap,
            () => Plugin.PredictiveBuild?.Value == true,
            () => ($"Predictive Snap: {(Plugin.PredictiveBuild?.Value == true ? "ON" : "OFF")}",
                $"LMB: toggle nearby vertex/edge/face snap preview (hold {Keybinds.Shown("applyPrediction")} while moving)"),
            () =>
            {
                if (Plugin.PredictiveBuild == null) return;
                Plugin.PredictiveBuild.Value = !Plugin.PredictiveBuild.Value;
                Hotkeys.Current?.RequestRedraw();
                DesignEditor.Instance?.Say(Plugin.PredictiveBuild.Value ? "Predictive snap ON." : "Predictive snap OFF.", 3);
            }));

        leftTiles.Add(new TileEntry(
            "relSnap", true, 1, IconKind.RelSnap,
            () => Plugin.RelativeSnap?.Value == true,
            () => ($"Relative Grid Snap: {(Plugin.RelativeSnap?.Value == true ? "ON" : "OFF")}",
                "LMB: move points in grid increments from their starting position instead of snapping onto world grid"),
            () =>
            {
                if (Plugin.RelativeSnap == null) return;
                Plugin.RelativeSnap.Value = !Plugin.RelativeSnap.Value;
                Hotkeys.Current?.RequestRedraw();
                DesignEditor.Instance?.Say(Plugin.RelativeSnap.Value ? "Relative grid snap ON." : "Relative grid snap OFF.", 3);
            }));

        leftTiles.Add(new TileEntry(
            "rotSnap", true, 1, IconKind.RotSnap,
            () => (Plugin.RotationSnap?.Value ?? 0f) > 0f,
            () =>
            {
                float s = Plugin.RotationSnap?.Value ?? 0f;
                return ($"Custom Rotation Step: {(s > 0f ? $"{s:0.##}°" : "Vanilla")}",
                    "LMB: toggle 7.5° / Vanilla · Scroll: cycle 1°–45° · RMB: Vanilla");
            },
            () =>
            {
                if (Plugin.RotationSnap == null) return;
                Plugin.RotationSnap.Value = Plugin.RotationSnap.Value > 0f ? 0f : 7.5f;
                Hotkeys.Current?.RequestRedraw();
                DesignEditor.Instance?.Say(Plugin.RotationSnap.Value > 0f ? $"Rotation snap: {Plugin.RotationSnap.Value:0.##}°" : "Rotation snap: Vanilla", 3);
            },
            () =>
            {
                if (Plugin.RotationSnap == null) return;
                Plugin.RotationSnap.Value = 0f;
                Hotkeys.Current?.RequestRedraw();
                DesignEditor.Instance?.Say("Rotation snap: Vanilla", 2);
            },
            delta =>
            {
                if (Plugin.RotationSnap == null) return;
                float cur = Plugin.RotationSnap.Value;
                int best = 0;
                for (int i = 0; i < RotSnapSteps.Length; i++)
                    if (MathF.Abs(RotSnapSteps[i] - cur) < MathF.Abs(RotSnapSteps[best] - cur)) best = i;
                int nextIdx = Math.Clamp(best + (delta > 0 ? 1 : -1), 0, RotSnapSteps.Length - 1);
                Plugin.RotationSnap.Value = RotSnapSteps[nextIdx];
                Hotkeys.Current?.RequestRedraw();
            }));

        leftTiles.Add(new TileEntry(
            "leftDropUp", true, 1, IconKind.DropUpArrow,
            () => openPopover == PopoverKind.Left,
            () => ("Transform & Snap Settings", "LMB: open drop-up menu for Gizmo Space, Proportional radius/falloff, and Snap controls"),
            () => { openPopover = openPopover == PopoverKind.Left ? PopoverKind.None : PopoverKind.Left; draggingSliderIdx = -1; },
            dynamicIcon: () => openPopover == PopoverKind.Left ? IconKind.DropDownArrow : IconKind.DropUpArrow,
            isNarrow: true));

        leftTiles.Add(new TileEntry(
            "resetAll", true, 2, IconKind.ResetAll,
            () => false,
            () => ("Reset All QoL Modes", "LMB: turn off all active temporary QoL view, snap, and gizmo overrides"),
            StatusPills.ResetAllPublic,
            isVisible: () => ActiveBarModeCount() >= 2));

        // Group B — View & Lighting (Right cluster beside OverlaySelectUI Exterior/Interior/Armour)
        rightTiles.Add(new TileEntry(
            "isolate", false, 0, IconKind.Isolate,
            () => IsolateView.Active,
            () =>
            {
                int hidden = IsolateView.HiddenCount;
                float op = Plugin.HiddenPartOpacity?.Value ?? 0f;
                string st = IsolateView.Active ? (hidden > 0 ? $"{hidden} hidden · {op:0}% ghost" : $"Isolated · {op:0}% ghost") : "All visible";
                return ($"Isolate / Hide Parts ({Keybinds.Shown("isolate")}/{Keybinds.Shown("showAllParts")}): {st}",
                    "LMB: isolate selected (or show all) · RMB: show all · Scroll: ghost opacity 0–60%");
            },
            () =>
            {
                if (IsolateView.Active)
                    IsolateView.ShowAllWithFeedback();
                else if ((DesignEditor.Instance?.SelectedParts().Count ?? 0) == 0)
                    DesignEditor.Instance?.Say("Select part(s) first to isolate.", 3);
                else
                    Keybinds.Press("isolate");
            },
            IsolateView.ShowAllWithFeedback,
            delta =>
            {
                if (Plugin.HiddenPartOpacity == null) return;
                float next = Math.Clamp(MathF.Round((Plugin.HiddenPartOpacity.Value + (delta > 0 ? 5f : -5f)) / 5f) * 5f, 0f, 60f);
                Plugin.HiddenPartOpacity.Value = next;
                IsolateView.RefreshOpacity();
            }));

        rightTiles.Add(new TileEntry(
            "ortho", false, 0, IconKind.Ortho,
            () => MeshTools.OrthoOn,
            () => ($"Orthographic View ({Keybinds.Shown("ortho")}): {(MeshTools.OrthoOn ? "ON" : "OFF")}",
                "LMB: toggle flat orthographic projection · Scroll: zoom when Ortho is ON"),
            () => Keybinds.Press("ortho"),
            null,
            delta =>
            {
                if (!MeshTools.OrthoOn) return;
                MeshTools.OrthoZoom = Math.Clamp(MeshTools.OrthoZoom * (delta > 0 ? 1.15f : 1f / 1.15f), 0.1f, 10f);
            }));

        rightTiles.Add(new TileEntry(
            "turretArcs", false, 0, IconKind.TurretArcs,
            () => Plugin.TurretPreviewAlways?.Value == true,
            () => ($"Always-On Turret & Gun Arcs: {(Plugin.TurretPreviewAlways?.Value == true ? "ON" : "OFF")}",
                "LMB: keep turret traverse & gun elevation arcs visible on all turrets"),
            () =>
            {
                if (Plugin.TurretPreviewAlways == null) return;
                Plugin.TurretPreviewAlways.Value = !Plugin.TurretPreviewAlways.Value;
                DesignEditor.Instance?.Say(Plugin.TurretPreviewAlways.Value ? "Always-on turret arcs ON." : "Always-on turret arcs OFF.", 3);
            }));

        rightTiles.Add(new TileEntry(
            "hideOutline", false, 0, IconKind.HideOutline,
            () => Plugin.HidePartHighlight?.Value == true,
            () => ($"Hide Selection Outline: {(Plugin.HidePartHighlight?.Value == true ? "ON" : "OFF")}",
                "LMB: hide Sprocket's yellow selection & hover stripe overlay"),
            () =>
            {
                if (Plugin.HidePartHighlight == null) return;
                Plugin.HidePartHighlight.Value = !Plugin.HidePartHighlight.Value;
                PartHighlightToggle.ApplyNow();
                DesignEditor.Instance?.Say(Plugin.HidePartHighlight.Value ? "Selection highlight hidden." : "Selection highlight restored.", 3);
            }));

        rightTiles.Add(new TileEntry(
            "fullbright", false, 1, IconKind.Fullbright,
            () => MeshTools.FullbrightOn,
            () => ($"Fullbright Studio Light ({Keybinds.Shown("fullbright")}): {(MeshTools.FullbrightOn ? "ON" : "OFF")}",
                "LMB: toggle even shadow-free studio lighting"),
            MeshTools.ToggleFullbright));

        rightTiles.Add(new TileEntry(
            "flashlight", false, 1, IconKind.Flashlight,
            () => MeshTools.HasFlashlight,
            () => ($"Camera Flashlight ({Keybinds.Shown("flashlight")}): {(MeshTools.HasFlashlight ? "ON" : "OFF")}",
                "LMB: toggle camera headlamp light for dark interiors"),
            () => Keybinds.Press("flashlight")));

        rightTiles.Add(new TileEntry(
            "shadows", false, 1, IconKind.NoShadows,
            () => MeshTools.ShadowsOff,
            () => ($"Disable Shadows ({Keybinds.Shown("shadows")}): {(MeshTools.ShadowsOff ? "ON" : "OFF")}",
                "LMB: toggle sun/directional shadows off for clean plate inspection"),
            () => Keybinds.Press("shadows")));

        rightTiles.Add(new TileEntry(
            "rightDropUp", false, 1, IconKind.DropUpArrow,
            () => openPopover == PopoverKind.Right,
            () => ("View & Lighting Settings", "LMB: open drop-up menu for Ghost Opacity, Fullbright, Flashlight, and Ortho settings"),
            () => { openPopover = openPopover == PopoverKind.Right ? PopoverKind.None : PopoverKind.Right; draggingSliderIdx = -1; },
            dynamicIcon: () => openPopover == PopoverKind.Right ? IconKind.DropDownArrow : IconKind.DropUpArrow,
            isNarrow: true));
    }

    static bool TryBuild(DesignEditor editor)
    {
        if (leftRoot != null && rightRoot != null && builtSession == editor.Session) return true;
        if (Time.unscaledTime < nextDiscoverAt) return false;
        nextDiscoverAt = Time.unscaledTime + 0.5f;

        nativeTransformBar = UnityEngine.Object.FindObjectOfType<TransformModeSelectUI>();
        nativeOverlayBar = UnityEngine.Object.FindObjectOfType<OverlaySelectUI>();
        if (nativeTransformBar == null || nativeOverlayBar == null) return false;

        Tab? templateTab = null;
        Tab? fallbackTab = null;
        if (nativeTransformBar.modeButtons != null)
            for (int i = 0; i < nativeTransformBar.modeButtons.Length; i++)
            {
                var b = nativeTransformBar.modeButtons[i].button;
                if (b == null) continue;
                fallbackTab ??= b;
                if (b.State == TabState.Normal) { templateTab = b; break; }
            }
        if (templateTab == null && nativeOverlayBar.overlayButtons != null)
            for (int i = 0; i < nativeOverlayBar.overlayButtons.Length; i++)
            {
                var b = nativeOverlayBar.overlayButtons[i];
                if (b == null) continue;
                fallbackTab ??= b;
                if (b.State == TabState.Normal) { templateTab = b; break; }
            }
        templateTab ??= fallbackTab;
        if (templateTab == null) return false;

        SampleNativeTabColors(templateTab);

        barParent = FindCommonRectParent(nativeTransformBar.transform, nativeOverlayBar.transform)
            ?? nativeTransformBar.transform.parent?.TryCast<RectTransform>();
        if (barParent == null) return false;
        barCanvas = barParent.GetComponentInParent<Canvas>();

        var tmplRect = templateTab.GetComponent<RectTransform>();
        cachedTileSize = tmplRect != null && tmplRect.rect.height > 12f ? tmplRect.rect.height : 32f;
        cachedNarrowWidth = MeasureNativeArrowWidth();

        DestroyUi();
        DefineTiles();

        leftRoot = CreateContainer("QoL_ViewportBar_Left", barParent);
        rightRoot = CreateContainer("QoL_ViewportBar_Right", barParent);

        foreach (var t in leftTiles) BuildTile(t, templateTab, leftRoot.transform);
        foreach (var t in rightTiles) BuildTile(t, templateTab, rightRoot.transform);

        builtSession = editor.Session;
        lastVisibilityMask = -1;
        LayoutContainers();
        Plugin.ModLog.LogInfo($"QoL Bottom Viewport Toolbar mounted on '{barParent.name}' ({leftTiles.Count} left + {rightTiles.Count} right native Tab tiles, size={cachedTileSize:0.#}px, narrow={cachedNarrowWidth:0.#}px)");
        return true;
    }

    static float MeasureNativeArrowWidth()
    {
        float fallback = MathF.Max(14f, MathF.Round(cachedTileSize * 0.52f));
        if (nativeOverlayBar == null) return fallback;
        var selectables = nativeOverlayBar.GetComponentsInChildren<Selectable>(false);
        if (selectables != null)
        {
            for (int i = 0; i < selectables.Length; i++)
            {
                var sel = selectables[i];
                if (sel == null || !sel.gameObject.activeInHierarchy) continue;
                var rt = sel.GetComponent<RectTransform>();
                if (rt == null) continue;
                float w = rt.rect.width;
                float h = rt.rect.height;
                if (h >= cachedTileSize * 0.7f && h <= cachedTileSize * 1.4f && w >= 12f && w <= cachedTileSize * 0.65f)
                    return Math.Clamp(w, 13f, cachedTileSize * 0.6f);
            }
        }
        return fallback;
    }

    static RectTransform? FindCommonRectParent(Transform a, Transform b)
    {
        var ancestors = new HashSet<IntPtr>();
        for (var t = a.parent; t != null; t = t.parent)
            if (t.TryCast<RectTransform>() is { } rt) ancestors.Add(rt.Pointer);
        for (var t = b.parent; t != null; t = t.parent)
            if (t.TryCast<RectTransform>() is { } rt && ancestors.Contains(rt.Pointer)) return rt;
        return null;
    }

    static bool TryGetLocalBoundsIn(RectTransform root, RectTransform child, out float minX, out float maxX, out float minY, out float maxY)
    {
        minX = minY = float.PositiveInfinity;
        maxX = maxY = float.NegativeInfinity;
        var r = child.rect;
        if (r.width <= 0.1f && r.height <= 0.1f) return false;
        Span<Vector3> localCorners = stackalloc Vector3[4]
        {
            new Vector3(r.xMin, r.yMin, 0f),
            new Vector3(r.xMax, r.yMin, 0f),
            new Vector3(r.xMax, r.yMax, 0f),
            new Vector3(r.xMin, r.yMax, 0f),
        };
        for (int i = 0; i < 4; i++)
        {
            var p = root.InverseTransformPoint(child.TransformPoint(localCorners[i]));
            if (p.x < minX) minX = p.x;
            if (p.x > maxX) maxX = p.x;
            if (p.y < minY) minY = p.y;
            if (p.y > maxY) maxY = p.y;
        }
        return float.IsFinite(minX) && float.IsFinite(maxX);
    }

    static bool IsUnder(Transform? t, GameObject? root)
    {
        if (t == null || root == null) return false;
        var rt = root.transform;
        for (var cur = t; cur != null; cur = cur.parent)
            if (cur.Pointer == rt.Pointer) return true;
        return false;
    }

    static float EnclosingStripContainerHeight(Transform tr, RectTransform stopRoot)
    {
        float maxH = 0f;
        for (var cur = tr.parent; cur != null && cur.Pointer != stopRoot.Pointer; cur = cur.parent)
        {
            var rt = cur.TryCast<RectTransform>();
            if (rt != null && rt.rect.height > maxH)
                maxH = rt.rect.height;
        }
        return maxH;
    }

    /// Detects an active tall native drop-up popup under `nativeOverlayBar` (e.g., Sprocket's COM / Selection drawer)
    /// and returns its screen-space GUI rect so we can auto-close our right popover and avoid stealing clicks.
    static bool TryGetOpenNativeOverlayPopupRect(Camera? uiCam, out Rect guiRect)
    {
        guiRect = default;
        if (nativeOverlayBar == null) return false;
        var overlayTr = nativeOverlayBar.transform;
        int count = overlayTr.childCount;
        float tallThreshold = cachedTileSize * 2.5f;
        for (int i = 0; i < count; i++)
        {
            var ch = overlayTr.GetChild(i);
            if (ch == null || !ch.gameObject.activeInHierarchy) continue;
            var rt = ch.TryCast<RectTransform>();
            if (rt == null) continue;
            if (rt.rect.height > tallThreshold && rt.rect.width > 60f)
            {
                guiRect = GetRectTransformGuiRect(rt, uiCam);
                return guiRect.width > 10f && guiRect.height > 10f;
            }
            // Check one level deeper in case the popup panel is nested inside an active wrapper
            int subCount = ch.childCount;
            for (int j = 0; j < subCount; j++)
            {
                var sub = ch.GetChild(j);
                if (sub == null || !sub.gameObject.activeInHierarchy) continue;
                var srt = sub.TryCast<RectTransform>();
                if (srt != null && srt.rect.height > tallThreshold && srt.rect.width > 60f)
                {
                    guiRect = GetRectTransformGuiRect(srt, uiCam);
                    return guiRect.width > 10f && guiRect.height > 10f;
                }
            }
        }
        return false;
    }

    static Rect GetRectTransformGuiRect(RectTransform rt, Camera? uiCam)
    {
        var r = rt.rect;
        Vector3 p0 = rt.TransformPoint(new Vector3(r.xMin, r.yMin, 0f));
        Vector3 p1 = rt.TransformPoint(new Vector3(r.xMax, r.yMax, 0f));
        if (uiCam != null) { p0 = uiCam.WorldToScreenPoint(p0); p1 = uiCam.WorldToScreenPoint(p1); }
        float minX = MathF.Min(p0.x, p1.x), maxX = MathF.Max(p0.x, p1.x);
        float minY = MathF.Min(p0.y, p1.y), maxY = MathF.Max(p0.y, p1.y);
        return new Rect(minX, Screen.height - maxY, maxX - minX, maxY - minY);
    }

    static void SampleNativeTabColors(Tab template)
    {
        normalBgColor = new Color(0.10f, 0.10f, 0.10f, 1.0f);
        hoverBgColor = new Color(0.22f, 0.20f, 0.18f, 1.0f);
        selectedBgColor = new Color(0.57f, 0.43f, 0.28f, 1.0f);
        try
        {
            var cb = template.TabColours;
            if (cb.normalColor.a > 0.5f && cb.normalColor.r <= 0.20f)
                normalBgColor = cb.normalColor;
        }
        catch { }
    }

    static GameObject CreateContainer(string name, RectTransform parent)
    {
        var go = new GameObject(name);
        var rt = go.AddComponent<RectTransform>();
        rt.SetParent(parent, false);
        rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
        rt.pivot = new Vector2(0f, 0.5f);
        rt.sizeDelta = new Vector2(10f, cachedTileSize);
        return go;
    }

    static void BuildTile(TileEntry tile, Tab template, Transform parent)
    {
        var go = UnityEngine.Object.Instantiate(template.gameObject, parent, false);
        go.name = "QoL_Tile_" + tile.Id;
        go.SetActive(true);

        var tips = go.GetComponentsInChildren<Sprocket.Tooltiped>(true);
        if (tips != null)
            for (int i = 0; i < tips.Length; i++)
                if (tips[i] != null) UnityEngine.Object.DestroyImmediate(tips[i]);

        var tab = go.GetComponent<Tab>();
        if (tab == null) { UnityEngine.Object.Destroy(go); return; }

        if (tab.label != null) tab.label.gameObject.SetActive(false);
        var bgGraphic = tab.targetGraphic ?? go.GetComponent<Image>();
        var iconImg = tab.icon;
        if (iconImg != null)
        {
            iconImg.enabled = true;
            iconImg.preserveAspect = true;
            iconImg.color = Color.white;
            iconImg.sprite = GetSprite(tile.DefaultIcon);
            tile.LastIcon = tile.DefaultIcon;

            // Lock centered square icon box so narrow [▲] tiles never squish icons horizontally
            float iconBox = MathF.Round(cachedTileSize * 0.68f);
            var irt = iconImg.rectTransform;
            if (irt != null)
            {
                irt.anchorMin = irt.anchorMax = new Vector2(0.5f, 0.5f);
                irt.pivot = new Vector2(0.5f, 0.5f);
                irt.anchoredPosition = Vector2.zero;
                irt.sizeDelta = new Vector2(iconBox, iconBox);
            }
        }

        UnityEngine.Object.DestroyImmediate(tab);

        if (bgGraphic != null)
        {
            bgGraphic.canvasRenderer?.SetColor(Color.white);
            bgGraphic.color = normalBgColor;
        }

        var graphics = go.GetComponentsInChildren<Graphic>(true);
        if (graphics != null)
            for (int i = 0; i < graphics.Length; i++)
                if (graphics[i] != null) graphics[i].raycastTarget = false;

        var rt = go.GetComponent<RectTransform>();
        if (rt != null)
        {
            rt.anchorMin = rt.anchorMax = new Vector2(0f, 0.5f);
            rt.pivot = new Vector2(0f, 0.5f);
            float w = tile.IsNarrow ? cachedNarrowWidth : cachedTileSize;
            rt.sizeDelta = new Vector2(w, cachedTileSize);
        }

        tile.Go = go;
        tile.Rect = rt;
        tile.BgGraphic = bgGraphic;
        tile.IconImage = iconImg;
        tile.LastVisualMode = -1;
    }

    static int ComputeVisibilityMask(bool showLeft, bool showRight)
    {
        int mask = 0;
        int bit = 1;
        for (int i = 0; i < leftTiles.Count; i++, bit <<= 1)
            if (showLeft && leftTiles[i].Go != null && (leftTiles[i].IsVisible?.Invoke() ?? true))
                mask |= bit;
        for (int i = 0; i < rightTiles.Count; i++, bit <<= 1)
            if (showRight && rightTiles[i].Go != null && (rightTiles[i].IsVisible?.Invoke() ?? true))
                mask |= bit;
        return mask;
    }

    static void LayoutContainers()
    {
        if (barParent == null || leftRoot == null || rightRoot == null || nativeTransformBar == null || nativeOverlayBar == null) return;

        bool showLeft = Plugin.BottomToolbarTransformGroup?.Value ?? true;
        bool showRight = Plugin.BottomToolbarViewGroup?.Value ?? true;
        int visMask = ComputeVisibilityMask(showLeft, showRight);
        bool needAnchorScan = !hasCachedAnchors
            || lastLayoutScreenW != Screen.width
            || lastLayoutScreenH != Screen.height
            || Time.unscaledTime >= nextLayoutScanAt;

        if (!needAnchorScan && showLeft == lastShowLeft && showRight == lastShowRight && visMask == lastVisibilityMask)
            return;

        float leftMaxX, rightMinX, centerY;

        if (needAnchorScan)
        {
            nextLayoutScanAt = Time.unscaledTime + 0.5f;

            // 1. Seed leftMaxX and centerY strictly from nativeTransformBar.modeButtons
            leftMaxX = float.NegativeInfinity;
            centerY = 0f;
            bool gotLeft = false;
            if (nativeTransformBar.modeButtons != null)
            {
                for (int i = 0; i < nativeTransformBar.modeButtons.Length; i++)
                {
                    var rt = nativeTransformBar.modeButtons[i].button?.GetComponent<RectTransform>();
                    if (rt == null || !rt.gameObject.activeInHierarchy) continue;
                    if (!TryGetLocalBoundsIn(barParent, rt, out _, out float bx1, out float by0, out float by1)) continue;
                    if (!gotLeft) { centerY = (by0 + by1) * 0.5f; gotLeft = true; }
                    if (bx1 > leftMaxX) leftMaxX = bx1;
                }
            }
            if (!gotLeft) return;

            // 2. Seed rightMinX STRICTLY from nativeOverlayBar.overlayButtons ([Exterior], [Interior], [Armour])
            //    NEVER from nativeOverlayBar's root RectTransform or arbitrary children (prevents COM/Selection popup jump!).
            rightMinX = float.PositiveInfinity;
            bool gotRight = false;
            if (nativeOverlayBar.overlayButtons != null)
            {
                for (int i = 0; i < nativeOverlayBar.overlayButtons.Length; i++)
                {
                    var btn = nativeOverlayBar.overlayButtons[i];
                    var rt = btn?.GetComponent<RectTransform>();
                    if (rt == null || !rt.gameObject.activeInHierarchy) continue;
                    if (!TryGetLocalBoundsIn(barParent, rt, out float bx0, out _, out _, out _)) continue;
                    if (bx0 < rightMinX) rightMinX = bx0;
                    gotRight = true;
                }
            }
            if (!gotRight) return;

            // 3. Extend leftMaxX only for left-side bottom-bar strip Selectables whose container height <= 1.75 * tileSize
            float midX = barParent.rect.center.x;
            var selectables = barParent.GetComponentsInChildren<Selectable>(false);
            if (selectables != null)
            {
                for (int i = 0; i < selectables.Length; i++)
                {
                    var sel = selectables[i];
                    if (sel == null || !sel.gameObject.activeInHierarchy) continue;
                    var tr = sel.transform;
                    if (IsUnder(tr, leftRoot) || IsUnder(tr, rightRoot)) continue;
                    var rt = sel.GetComponent<RectTransform>();
                    if (rt == null) continue;
                    if (!TryGetLocalBoundsIn(barParent, rt, out float bx0, out float bx1, out float by0, out float by1)) continue;
                    float bCx = (bx0 + bx1) * 0.5f;
                    if (bCx >= midX) continue; // right anchor is locked to overlayButtons only!
                    float bW = bx1 - bx0;
                    if (bW > cachedTileSize * 6f) continue;
                    float containerH = EnclosingStripContainerHeight(tr, barParent);
                    if (!IsBottomBarStripElement(centerY, by0, by1, containerH, cachedTileSize)) continue;
                    if (bx1 > leftMaxX) leftMaxX = bx1;
                }
            }

            cachedLeftMaxX = leftMaxX;
            cachedRightMinX = rightMinX;
            cachedCenterY = centerY;
            hasCachedAnchors = true;
        }
        else
        {
            leftMaxX = cachedLeftMaxX;
            rightMinX = cachedRightMinX;
            centerY = cachedCenterY;
        }

        lastLayoutScreenW = Screen.width;
        lastLayoutScreenH = Screen.height;
        lastShowLeft = showLeft;
        lastShowRight = showRight;
        lastVisibilityMask = visMask;

        activeLeftScratch.Clear();
        if (showLeft)
            for (int i = 0; i < leftTiles.Count; i++)
                if (leftTiles[i].Go != null && (leftTiles[i].IsVisible?.Invoke() ?? true))
                    activeLeftScratch.Add(leftTiles[i]);

        activeRightScratch.Clear();
        if (showRight)
            for (int i = 0; i < rightTiles.Count; i++)
                if (rightTiles[i].Go != null && (rightTiles[i].IsVisible?.Invoke() ?? true))
                    activeRightScratch.Add(rightTiles[i]);

        const float groupGap = 8f;
        const float anchorMargin = 8f;
        const float minCenterGap = 12f;

        static float TileW(TileEntry t) => t.IsNarrow ? cachedNarrowWidth : cachedTileSize;

        static float MeasureCluster(List<TileEntry> list, int count)
        {
            float w = 0f;
            int prevGroup = -1;
            for (int i = 0; i < count && i < list.Count; i++)
            {
                if (i > 0 && list[i].GroupId != prevGroup) w += groupGap;
                w += TileW(list[i]);
                prevGroup = list[i].GroupId;
            }
            return w;
        }

        float avail = MathF.Max(0f, (rightMinX - anchorMargin) - (leftMaxX + anchorMargin) - minCenterGap);
        int visL = activeLeftScratch.Count, visR = activeRightScratch.Count;
        while (MeasureCluster(activeLeftScratch, visL) + MeasureCluster(activeRightScratch, visR) > avail && (visL > 0 || visR > 0))
        {
            if (visR >= visL && visR > 0) visR--;
            else if (visL > 0) visL--;
        }

        float leftStartX = leftMaxX + anchorMargin;
        float rightWidth = MeasureCluster(activeRightScratch, visR);
        float rightStartX = rightMinX - anchorMargin - rightWidth;

        var lrt = leftRoot.GetComponent<RectTransform>();
        lrt.localPosition = new Vector3(leftStartX, centerY, 0f);
        var rrt = rightRoot.GetComponent<RectTransform>();
        rrt.localPosition = new Vector3(rightStartX, centerY, 0f);

        static void PlaceCluster(List<TileEntry> all, List<TileEntry> active, int visCount)
        {
            float x = 0f;
            int prevGroup = -1;
            for (int i = 0; i < all.Count; i++)
            {
                var t = all[i];
                if (t.Go == null) continue;
                int idx = active.IndexOf(t);
                bool on = idx >= 0 && idx < visCount;
                if (t.Go.activeSelf != on) t.Go.SetActive(on);
            }
            for (int i = 0; i < visCount && i < active.Count; i++)
            {
                var t = active[i];
                if (i > 0 && t.GroupId != prevGroup) x += groupGap;
                if (t.Rect != null) t.Rect.anchoredPosition = new Vector2(x, 0f);
                x += TileW(t);
                prevGroup = t.GroupId;
            }
        }

        PlaceCluster(leftTiles, activeLeftScratch, visL);
        PlaceCluster(rightTiles, activeRightScratch, visR);

        // Cache barMaxScreenY (bottom-up Unity screen Y) for fast idle mouse-Y early-out in Tick()
        Camera? uiCam = barCanvas != null && barCanvas.renderMode != RenderMode.ScreenSpaceOverlay ? barCanvas.worldCamera : null;
        Vector3 topWorld = lrt.TransformPoint(new Vector3(0f, cachedTileSize * 0.5f, 0f));
        if (uiCam != null) topWorld = uiCam.WorldToScreenPoint(topWorld);
        barMaxScreenY = float.IsFinite(topWorld.y) ? MathF.Max(cachedTileSize, topWorld.y) : 96f;
    }

    internal static void Tick()
    {
        PointerOver = false;
        var editor = DesignEditor.Instance;
        bool want = (Plugin.ShowBottomToolbar?.Value ?? true)
            && editor?.IsReady == true
            && !PhotoShot.Capturing
            && !DrawingSheet.Capturing
            && !DrawingStudio.IsOpen
            && !ObjTransfer.BlocksInput
            && !EditorModal.BlocksInput;

        if (!want)
        {
            SetContainersActive(false);
            ClearHoverTooltip();
            openPopover = PopoverKind.None;
            draggingSliderIdx = -1;
            return;
        }

        if (!TryBuild(editor!)) return;
        SetContainersActive(true);
        LayoutContainers();

        var mouse = Mouse.current;
        Camera? uiCam = barCanvas != null && barCanvas.renderMode != RenderMode.ScreenSpaceOverlay ? barCanvas.worldCamera : null;

        // Native overlay drop-up mutual exclusion & click priority
        bool nativePopupOpen = TryGetOpenNativeOverlayPopupRect(uiCam, out Rect nativePopupGuiRect);
        if (nativePopupOpen && openPopover == PopoverKind.Right)
        {
            openPopover = PopoverKind.None;
            draggingSliderIdx = -1;
        }

        // 1A. Drop-up settings popover interaction
        if (openPopover != PopoverKind.None)
        {
            if (Keyboard.current?.escapeKey.wasPressedThisFrame == true)
            {
                openPopover = PopoverKind.None;
                draggingSliderIdx = -1;
            }
            else if (BuildPopoverLayout(uiCam) && mouse != null)
            {
                var mp = mouse.position.ReadValue();
                var guiPos = new Vector2(mp.x, Screen.height - mp.y);
                bool insidePop = popoverRect.Contains(guiPos);

                if (draggingSliderIdx >= 0)
                {
                    PointerOver = true;
                    InputShield.Claim();
                    if (mouse.leftButton.isPressed && draggingSliderIdx < popSliders.Count)
                    {
                        var sl = popSliders[draggingSliderIdx];
                        float frac = Math.Clamp((guiPos.x - sl.Track.x) / Math.Max(1f, sl.Track.width), 0f, 1f);
                        Ui.Guard("Bottom toolbar slider", () => sl.SetFraction(frac));
                        BuildPopoverLayout(uiCam);
                    }
                    else draggingSliderIdx = -1;
                    ClearHoverTooltip();
                    SyncTileStates(leftTiles, null);
                    SyncTileStates(rightTiles, null);
                    return;
                }

                if (insidePop)
                {
                    PointerOver = true;
                    InputShield.Claim();
                    ClearHoverTooltip();
                    if (mouse.leftButton.wasPressedThisFrame)
                    {
                        bool handled = false;
                        for (int i = 0; i < popSliders.Count; i++)
                        {
                            if (popSliders[i].Row.Contains(guiPos))
                            {
                                draggingSliderIdx = i;
                                float frac = Math.Clamp((guiPos.x - popSliders[i].Track.x) / Math.Max(1f, popSliders[i].Track.width), 0f, 1f);
                                Ui.Guard("Bottom toolbar slider", () => popSliders[i].SetFraction(frac));
                                BuildPopoverLayout(uiCam);
                                handled = true;
                                break;
                            }
                        }
                        if (!handled)
                        {
                            for (int i = 0; i < popToggles.Count; i++)
                            {
                                if (popToggles[i].Row.Contains(guiPos))
                                {
                                    var act = popToggles[i].OnClick;
                                    Ui.Guard("Bottom toolbar toggle", act);
                                    BuildPopoverLayout(uiCam);
                                    handled = true;
                                    break;
                                }
                            }
                        }
                        if (!handled)
                        {
                            for (int i = 0; i < popButtons.Count; i++)
                            {
                                if (popButtons[i].Rect.Contains(guiPos))
                                {
                                    var act = popButtons[i].OnClick;
                                    Ui.Guard("Bottom toolbar button", act);
                                    BuildPopoverLayout(uiCam);
                                    break;
                                }
                            }
                        }
                    }
                    SyncTileStates(leftTiles, null);
                    SyncTileStates(rightTiles, null);
                    return;
                }

                if (mouse.leftButton.wasPressedThisFrame)
                {
                    var maybeTile = FindHoveredTile(leftTiles, mp, uiCam) ?? FindHoveredTile(rightTiles, mp, uiCam);
                    if (maybeTile == null || !maybeTile.IsNarrow)
                    {
                        openPopover = PopoverKind.None;
                        draggingSliderIdx = -1;
                    }
                }
            }
        }

        // Fast idle early-out when cursor is above the bottom bar strip (saves 17 TransformPoint checks/frame!)
        if (mouse != null && openPopover == PopoverKind.None)
        {
            var mp = mouse.position.ReadValue();
            if (hoveredTile == null && mp.y > barMaxScreenY + 14f)
            {
                SyncTileStates(leftTiles, null);
                SyncTileStates(rightTiles, null);
                return;
            }
            if (nativePopupOpen)
            {
                var guiPos = new Vector2(mp.x, Screen.height - mp.y);
                if (nativePopupGuiRect.Contains(guiPos))
                {
                    ClearHoverTooltip();
                    SyncTileStates(leftTiles, null);
                    SyncTileStates(rightTiles, null);
                    return;
                }
            }
        }

        TileEntry? hit = null;
        if (mouse != null)
        {
            var mp = mouse.position.ReadValue();
            hit = FindHoveredTile(leftTiles, mp, uiCam) ?? FindHoveredTile(rightTiles, mp, uiCam);
        }

        if (hit == null)
        {
            ClearHoverTooltip();
            SyncTileStates(leftTiles, null);
            SyncTileStates(rightTiles, null);
            return;
        }

        PointerOver = true;
        InputShield.Claim();

        if (hoveredTile != hit)
        {
            hoveredTile = hit;
            hoverEnteredAt = Time.unscaledTime;
            nativeTooltipShown = false;
            fallbackHeader = "";
            fallbackBody = "";
        }

        if (mouse!.leftButton.wasPressedThisFrame)
        {
            Ui.Guard("Bottom toolbar click", () =>
            {
                hit.OnLeftClick();
                hit.LastVisualMode = -1;
                RefreshTooltip(hit, immediate: true);
            });
        }

        if (mouse.rightButton.wasPressedThisFrame && hit.OnRightClick != null)
        {
            Ui.Guard("Bottom toolbar right-click", () =>
            {
                hit.OnRightClick();
                hit.LastVisualMode = -1;
                RefreshTooltip(hit, immediate: true);
            });
        }

        float scrollY = mouse.scroll.ReadValue().y;
        if (MathF.Abs(scrollY) > 0.01f && hit.OnScroll != null)
        {
            Ui.Guard("Bottom toolbar scroll", () =>
            {
                hit.OnScroll(scrollY);
                RefreshTooltip(hit, immediate: true);
            });
        }

        SyncTileStates(leftTiles, hit);
        SyncTileStates(rightTiles, hit);

        float delay = 0.22f;
        try { delay = Math.Clamp(Sprocket.Tooltip.TooltipDelay, 0.1f, 0.5f); } catch { }
        if (!nativeTooltipShown && Time.unscaledTime - hoverEnteredAt >= delay)
            RefreshTooltip(hit, immediate: true);
    }

    static void SyncTileStates(List<TileEntry> list, TileEntry? hovered)
    {
        for (int i = 0; i < list.Count; i++)
        {
            var t = list[i];
            if (t.Go == null || !t.Go.activeSelf) continue;
            bool active = t.IsActive();
            bool isHov = t == hovered;
            int mode = active ? 2 : (isHov ? 1 : 0);
            if (mode != t.LastVisualMode)
            {
                if (t.BgGraphic != null)
                {
                    t.BgGraphic.canvasRenderer?.SetColor(Color.white);
                    t.BgGraphic.color = mode switch
                    {
                        2 => selectedBgColor,
                        1 => hoverBgColor,
                        _ => normalBgColor,
                    };
                }
                if (t.IconImage != null)
                    t.IconImage.color = isHov ? HoverIconColor : Color.white;
                t.LastVisualMode = mode;
            }
            if (t.IconImage != null)
            {
                var wantIcon = t.DynamicIcon?.Invoke() ?? t.DefaultIcon;
                if (wantIcon != t.LastIcon)
                {
                    t.IconImage.sprite = GetSprite(wantIcon);
                    t.LastIcon = wantIcon;
                }
            }
        }
    }

    static bool ScreenPointInRect(RectTransform rt, Vector2 screenPos, Camera? uiCam)
    {
        var r = rt.rect;
        if (r.width <= 0.1f || r.height <= 0.1f) return false;
        Vector3 p0 = rt.TransformPoint(new Vector3(r.xMin, r.yMin, 0f));
        Vector3 p1 = rt.TransformPoint(new Vector3(r.xMax, r.yMax, 0f));
        if (uiCam != null)
        {
            p0 = uiCam.WorldToScreenPoint(p0);
            p1 = uiCam.WorldToScreenPoint(p1);
        }
        float minX = MathF.Min(p0.x, p1.x), maxX = MathF.Max(p0.x, p1.x);
        float minY = MathF.Min(p0.y, p1.y), maxY = MathF.Max(p0.y, p1.y);
        return screenPos.x >= minX && screenPos.x <= maxX && screenPos.y >= minY && screenPos.y <= maxY;
    }

    static TileEntry? FindHoveredTile(List<TileEntry> list, Vector2 screenPos, Camera? uiCam)
    {
        for (int i = 0; i < list.Count; i++)
        {
            var t = list[i];
            if (t.Go == null || !t.Go.activeInHierarchy || t.Rect == null) continue;
            if (ScreenPointInRect(t.Rect, screenPos, uiCam))
                return t;
        }
        return null;
    }

    static void RefreshTooltip(TileEntry tile, bool immediate)
    {
        if (!immediate) return;
        var (header, body) = tile.Tooltip();
        try
        {
            var svc = Sprocket.Tooltip.Service;
            if (svc != null && svc.TryCast<Sprocket.Tooltip.NullTooltipService>() == null)
            {
                svc.DisplayText(header, body);
                svc.Show();
                nativeTooltipShown = true;
                fallbackHeader = "";
                return;
            }
        }
        catch { }

        fallbackHeader = header;
        fallbackBody = body;
        if (Mouse.current is { } m)
        {
            var p = m.position.ReadValue();
            fallbackPos = new Vector2(p.x, Screen.height - p.y);
        }
        nativeTooltipShown = true;
    }

    static void ClearHoverTooltip()
    {
        if (nativeTooltipShown)
        {
            try { Sprocket.Tooltip.Service?.Hide(); } catch { }
            nativeTooltipShown = false;
        }
        hoveredTile = null;
        fallbackHeader = "";
        fallbackBody = "";
    }

    static Rect GetTileScreenGuiRect(TileEntry tile, Camera? uiCam)
    {
        if (tile.Rect == null) return default;
        return GetRectTransformGuiRect(tile.Rect, uiCam);
    }

    static bool BuildPopoverLayout(Camera? uiCam)
    {
        popSections.Clear();
        popToggles.Clear();
        popButtons.Clear();
        popSliders.Clear();
        if (openPopover == PopoverKind.None) return false;

        TileEntry? anchorTile = null;
        var srcList = openPopover == PopoverKind.Left ? leftTiles : rightTiles;
        string wantId = openPopover == PopoverKind.Left ? "leftDropUp" : "rightDropUp";
        for (int i = 0; i < srcList.Count; i++)
            if (srcList[i].Id == wantId) { anchorTile = srcList[i]; break; }

        if (anchorTile?.Go == null || !anchorTile.Go.activeInHierarchy || anchorTile.Rect == null)
        {
            openPopover = PopoverKind.None;
            return false;
        }

        Rect anchor = GetTileScreenGuiRect(anchorTile, uiCam);
        float w = 258f;
        float h = openPopover == PopoverKind.Left ? 236f : 268f;
        float x = Math.Clamp(anchor.xMax - w, 8f, Math.Max(8f, Screen.width - w - 8f));
        float y = Math.Clamp(anchor.y - h - 6f, 8f, Math.Max(8f, Screen.height - h - 8f));
        popoverRect = new Rect(x, y, w, h);

        const float pad = 8f;
        float curY = y + pad;
        float innerW = w - pad * 2f;

        void AddSectionHeader(string title)
        {
            popSections.Add(new PopSection(new Rect(x + pad, curY, innerW, 24f), title));
            curY += 28f;
        }

        void AddToggleRow(string label, bool active, Action onClick)
        {
            var row = new Rect(x + pad, curY, innerW, 20f);
            var cb = new Rect(row.xMax - 16f, curY + 3f, 14f, 14f);
            popToggles.Add(new PopToggle(row, cb, label, active, onClick));
            curY += 22f;
        }

        void AddSliderRow(string label, string valText, float frac, Action<float> setFrac)
        {
            var row = new Rect(x + pad, curY, innerW, 22f);
            var track = new Rect(x + pad + 88f, curY + 7f, innerW - 140f, 8f);
            popSliders.Add(new PopSlider(track, row, label, valText, Math.Clamp(frac, 0f, 1f), setFrac));
            curY += 24f;
        }

        void AddButtonRow(params (string Label, bool Active, Action OnClick)[] items)
        {
            float gap = 4f;
            float bw = (innerW - gap * (items.Length - 1)) / Math.Max(1, items.Length);
            for (int i = 0; i < items.Length; i++)
                popButtons.Add(new PopButton(new Rect(x + pad + i * (bw + gap), curY, bw, 22f), items[i].Label, items[i].Active, items[i].OnClick));
            curY += 26f;
        }

        if (openPopover == PopoverKind.Left)
        {
            AddSectionHeader("Transform & Snap");

            AddButtonRow(
                ("Global", TransformOrientation.CurrentSpace == GizmoSpace.Global, () => TransformOrientation.SetSpace(GizmoSpace.Global)),
                ("Plate", TransformOrientation.CurrentSpace == GizmoSpace.PlateAngle, () => TransformOrientation.SetSpace(GizmoSpace.PlateAngle)),
                ("Local", TransformOrientation.CurrentSpace == GizmoSpace.LocalPart, () => TransformOrientation.SetSpace(GizmoSpace.LocalPart)),
                ("Normal", TransformOrientation.CurrentSpace == GizmoSpace.NormalOrEdge, () => TransformOrientation.SetSpace(GizmoSpace.NormalOrEdge)));

            float rad = MeshTools.ProportionalRadiusMm;
            AddSliderRow("Prop Radius", $"{rad:0} mm", (rad - 10f) / 1990f, f =>
            {
                MeshTools.ProportionalRadiusMm = MathF.Round((10f + f * 1990f) / 10f) * 10f;
                Hotkeys.Current?.RequestRedraw();
            });

            float rot = Plugin.RotationSnap?.Value ?? 0f;
            AddSliderRow("Rot Step", rot > 0f ? $"{rot:0.#}°" : "Vanilla", rot / 45f, f =>
            {
                if (Plugin.RotationSnap == null) return;
                float v = MathF.Round(f * 45f * 2f) * 0.5f;
                Plugin.RotationSnap.Value = v < 0.5f ? 0f : v;
                Hotkeys.Current?.RequestRedraw();
            });

            AddToggleRow("0.5 mm Fine Grid", MeshTools.HalfGridOn, () =>
            {
                bool next = !MeshTools.HalfGridOn;
                MeshTools.HalfGridOn = next;
                if (!next) MeshTools.RestoreHalfGridNow();
                Hotkeys.Current?.RequestRedraw();
            });
            AddToggleRow("Predictive Snap", Plugin.PredictiveBuild?.Value == true, () =>
            {
                if (Plugin.PredictiveBuild != null) Plugin.PredictiveBuild.Value = !Plugin.PredictiveBuild.Value;
                Hotkeys.Current?.RequestRedraw();
            });
            AddToggleRow("Relative Grid Snap", Plugin.RelativeSnap?.Value == true, () =>
            {
                if (Plugin.RelativeSnap != null) Plugin.RelativeSnap.Value = !Plugin.RelativeSnap.Value;
                Hotkeys.Current?.RequestRedraw();
            });

            curY += 2f;
            AddButtonRow(
                ($"Falloff: {FalloffName()}", MeshTools.ProportionalOn, CycleFalloff),
                (TransformOrientation.CandidatePlateCount > 1 ? $"Plate {TransformOrientation.ActivePlateIndex + 1}/{TransformOrientation.CandidatePlateCount}" : "Plate: Auto",
                    TransformOrientation.CandidatePlateCount > 1, TransformOrientation.CyclePlateCandidate));
            AddButtonRow(("Reset All QoL Modes", false, () => { StatusPills.ResetAllPublic(); openPopover = PopoverKind.None; }));
        }
        else
        {
            AddSectionHeader("View & Overlays");

            AddToggleRow("Always-On Turret Arcs", Plugin.TurretPreviewAlways?.Value == true, () =>
            {
                if (Plugin.TurretPreviewAlways != null) Plugin.TurretPreviewAlways.Value = !Plugin.TurretPreviewAlways.Value;
            });
            AddToggleRow("Hide Selection Outline", Plugin.HidePartHighlight?.Value == true, () =>
            {
                if (Plugin.HidePartHighlight == null) return;
                Plugin.HidePartHighlight.Value = !Plugin.HidePartHighlight.Value;
                PartHighlightToggle.ApplyNow();
            });

            float op = Plugin.HiddenPartOpacity?.Value ?? 0f;
            AddSliderRow("Ghost Opacity", $"{op:0}%", op / 60f, f =>
            {
                if (Plugin.HiddenPartOpacity == null) return;
                Plugin.HiddenPartOpacity.Value = MathF.Round(f * 60f / 5f) * 5f;
                IsolateView.RefreshOpacity();
            });

            float oz = MeshTools.OrthoZoom;
            AddSliderRow("Ortho Zoom", $"{oz:0.0}×", (oz - 0.1f) / 4.9f, f =>
            {
                MeshTools.OrthoZoom = Math.Clamp(0.1f + f * 4.9f, 0.1f, 10f);
                Hotkeys.Current?.RequestRedraw();
            });

            curY += 2f;
            AddSectionHeader("Studio Lighting");

            float fb = Plugin.FullbrightPercent?.Value ?? 25f;
            AddSliderRow("Fullbright", $"{fb:0}%", (fb - 1f) / 99f, f =>
            {
                if (Plugin.FullbrightPercent == null) return;
                Plugin.FullbrightPercent.Value = MathF.Round(1f + f * 99f);
                MeshTools.RefreshFullbright();
            });

            float fl = Plugin.FlashlightPercent?.Value ?? 80f;
            AddSliderRow("Flashlight", $"{fl:0}%", (fl - 5f) / 295f, f =>
            {
                if (Plugin.FlashlightPercent == null) return;
                Plugin.FlashlightPercent.Value = MathF.Round((5f + f * 295f) / 5f) * 5f;
            });

            curY += 2f;
            int bd = Math.Clamp(MeshTools.OrthoBackdrop, 0, BackdropNames.Length - 1);
            AddButtonRow(
                ($"Backdrop: {BackdropNames[bd]}", MeshTools.OrthoOn, () =>
                {
                    MeshTools.OrthoBackdrop = (MeshTools.OrthoBackdrop + 1) % BackdropNames.Length;
                    Hotkeys.Current?.RequestRedraw();
                }),
                ("Show All", IsolateView.Active, IsolateView.ShowAllWithFeedback));
            AddButtonRow(("Reset All QoL Modes", false, () => { StatusPills.ResetAllPublic(); openPopover = PopoverKind.None; }));
        }

        // Fit panel height tightly to content
        float finalH = (curY - y) + pad - 2f;
        y = Math.Clamp(anchor.y - finalH - 6f, 8f, Math.Max(8f, Screen.height - finalH - 8f));
        float dy = y - popoverRect.y;
        popoverRect = new Rect(x, y, w, finalH);
        if (MathF.Abs(dy) > 0.01f)
        {
            for (int i = 0; i < popSections.Count; i++)
                popSections[i] = popSections[i] with { Rect = OffsetY(popSections[i].Rect, dy) };
            for (int i = 0; i < popToggles.Count; i++)
                popToggles[i] = popToggles[i] with { Row = OffsetY(popToggles[i].Row, dy), CheckBox = OffsetY(popToggles[i].CheckBox, dy) };
            for (int i = 0; i < popSliders.Count; i++)
                popSliders[i] = popSliders[i] with { Row = OffsetY(popSliders[i].Row, dy), Track = OffsetY(popSliders[i].Track, dy) };
            for (int i = 0; i < popButtons.Count; i++)
                popButtons[i] = popButtons[i] with { Rect = OffsetY(popButtons[i].Rect, dy) };
        }
        return true;
    }

    static Rect OffsetY(Rect r, float dy) => new(r.x, r.y + dy, r.width, r.height);

    static void DrawPopover()
    {
        if (openPopover == PopoverKind.None || popoverRect.width <= 0f) return;

        popSectionStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft, normal = { textColor = PopHeaderText } };
        popLabelStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 10, alignment = TextAnchor.MiddleLeft, normal = { textColor = SprocketGlTheme.Ink } };
        popValStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 10, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleRight, normal = { textColor = PopHeaderText } };
        popBtnStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 10, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, normal = { textColor = SprocketGlTheme.Ink } };

        Vector2 guiMouse = Mouse.current is { } m
            ? new Vector2(m.position.ReadValue().x, Screen.height - m.position.ReadValue().y)
            : new Vector2(-1000f, -1000f);

        if (SprocketGlTheme.EnsureMaterial())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    // Warm translucent dark olive-charcoal native COM/Selection frame
                    SprocketGlTheme.DrawQuad(popoverRect, PopPanelFill);
                    SprocketGlTheme.DrawRectOutline(popoverRect, PopPanelBorder);

                    for (int i = 0; i < popSections.Count; i++)
                    {
                        var sec = popSections[i];
                        SprocketGlTheme.DrawQuad(sec.Rect, PopHeaderFill);
                        SprocketGlTheme.DrawRectOutline(sec.Rect, PopHeaderBorder);
                    }

                    for (int i = 0; i < popToggles.Count; i++)
                    {
                        var tg = popToggles[i];
                        if (tg.Row.Contains(guiMouse))
                            SprocketGlTheme.DrawQuad(tg.Row, new Color(1f, 1f, 1f, 0.04f));
                        SprocketGlTheme.DrawQuad(tg.CheckBox, tg.Active ? PopCheckOnFill : PopCheckOffFill);
                        SprocketGlTheme.DrawRectOutline(tg.CheckBox, tg.Active ? PopHeaderBorder : PopCheckOffBorder);
                    }

                    for (int i = 0; i < popSliders.Count; i++)
                    {
                        var sl = popSliders[i];
                        SprocketGlTheme.DrawQuad(sl.Track, PopSliderTrack);
                        float fillW = sl.Track.width * sl.Fraction;
                        if (fillW > 0.5f)
                            SprocketGlTheme.DrawQuad(new Rect(sl.Track.x, sl.Track.y, fillW, sl.Track.height), PopSliderFill);
                        SprocketGlTheme.DrawRectOutline(sl.Track, PopHeaderBorder);
                        float kx = sl.Track.x + fillW - 2f;
                        SprocketGlTheme.DrawQuad(new Rect(kx, sl.Track.y - 3f, 4f, sl.Track.height + 6f), PopSliderThumb);
                    }

                    for (int i = 0; i < popButtons.Count; i++)
                    {
                        var btn = popButtons[i];
                        bool hov = btn.Rect.Contains(guiMouse);
                        Color bg = btn.Active ? PopSliderFill : (hov ? PopBtnHover : PopBtnFill);
                        SprocketGlTheme.DrawQuad(btn.Rect, bg);
                        SprocketGlTheme.DrawRectOutline(btn.Rect, btn.Active ? PopPanelBorder : PopBtnBorder);
                    }
                }
            }
            finally { GL.PopMatrix(); }
        }

        SprocketGlTheme.WithCleanGuiColor(() =>
        {
            for (int i = 0; i < popSections.Count; i++)
            {
                var sec = popSections[i];
                GUI.Label(new Rect(sec.Rect.x + 8f, sec.Rect.y, sec.Rect.width - 16f, sec.Rect.height), sec.Title, popSectionStyle);
            }
            for (int i = 0; i < popToggles.Count; i++)
            {
                var tg = popToggles[i];
                GUI.Label(new Rect(tg.Row.x + 2f, tg.Row.y, tg.Row.width - 22f, tg.Row.height), tg.Label, popLabelStyle);
            }
            for (int i = 0; i < popSliders.Count; i++)
            {
                var sl = popSliders[i];
                GUI.Label(new Rect(sl.Row.x + 2f, sl.Row.y, 84f, sl.Row.height), sl.Label, popLabelStyle);
                GUI.Label(new Rect(sl.Track.xMax + 4f, sl.Row.y, sl.Row.xMax - sl.Track.xMax - 6f, sl.Row.height), sl.ValueText, popValStyle);
            }
            for (int i = 0; i < popButtons.Count; i++)
                GUI.Label(popButtons[i].Rect, popButtons[i].Label, popBtnStyle);
        });
    }

    internal static void DrawFallbackTooltip()
    {
        if (Event.current?.type != EventType.Repaint) return;
        DrawPopover();
        if (string.IsNullOrEmpty(fallbackHeader)) return;
        tipHeaderStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft, normal = { textColor = SprocketGlTheme.Amber } };
        tipBodyStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 10, alignment = TextAnchor.MiddleLeft, normal = { textColor = SprocketGlTheme.Ink } };

        float w = Math.Clamp(MathF.Max(fallbackHeader.Length * 7.0f, fallbackBody.Length * 5.8f) + 20f, 180f, 440f);
        float h = 38f;
        var rect = new Rect(
            Math.Clamp(fallbackPos.x - w * 0.5f, 8f, Math.Max(8f, Screen.width - w - 8f)),
            Math.Clamp(fallbackPos.y - h - 18f, 8f, Math.Max(8f, Screen.height - h - 8f)),
            w, h);

        if (SprocketGlTheme.EnsureMaterial())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(rect, SprocketGlTheme.Back);
                    SprocketGlTheme.DrawRectOutline(rect, SprocketGlTheme.Amber);
                }
            }
            finally { GL.PopMatrix(); }
        }
        SprocketGlTheme.WithCleanGuiColor(() =>
        {
            GUI.Label(new Rect(rect.x + 8f, rect.y + 3f, rect.width - 16f, 16f), fallbackHeader, tipHeaderStyle);
            GUI.Label(new Rect(rect.x + 8f, rect.y + 19f, rect.width - 16f, 15f), fallbackBody, tipBodyStyle);
        });
    }

    static void SetContainersActive(bool active)
    {
        if (leftRoot != null && leftRoot.activeSelf != active) leftRoot.SetActive(active);
        if (rightRoot != null && rightRoot.activeSelf != active) rightRoot.SetActive(active);
    }

    static void DestroyUi()
    {
        ClearHoverTooltip();
        if (leftRoot != null) { UnityEngine.Object.Destroy(leftRoot); leftRoot = null; }
        if (rightRoot != null) { UnityEngine.Object.Destroy(rightRoot); rightRoot = null; }
        leftTiles.Clear();
        rightTiles.Clear();
        keptCallbacks.Clear();
        builtSession = -1;
        hasCachedAnchors = false;
        lastVisibilityMask = -1;
        openPopover = PopoverKind.None;
        draggingSliderIdx = -1;
    }

    internal static void LeftEditor()
    {
        DestroyUi();
        nativeTransformBar = null;
        nativeOverlayBar = null;
        barCanvas = null;
        barParent = null;
        PointerOver = false;
    }
}
