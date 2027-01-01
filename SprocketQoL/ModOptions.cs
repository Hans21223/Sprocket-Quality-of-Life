using BepInEx.Configuration;
using HarmonyLib;
using Il2CppInterop.Runtime.Injection;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Sprocket.SettingConfiguration;
using Sprocket.UI;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.InputSystem;

namespace SprocketQoL;

/// "Mod Options": a tab of the game's own settings screen, after General ... Controls, drawn with the game's own
/// fields. The game makes a tab for each of its settings pages, so this is one more page (a class of the game's page
/// type, registered with the game's runtime): Quality of Life's keys (click one, press the new key) and its settings
/// that have no panel of their own. QoL settings are saved at once. The Game keys page uses native Apply / Accept /
/// Cancel semantics for base-game controls.
public sealed class ModOptionsMenu : SettingsSubMenu
{
    public ModOptionsMenu(IntPtr pointer) : base(pointer) { }

    public ModOptionsMenu() : base(ClassInjector.DerivedConstructorPointer<ModOptionsMenu>())
    {
        ClassInjector.DerivedConstructorBody(this);
        MenuName = "Mod Options";
    }

    public override void DisplayGUI(IGUILayout layout) => Ui.Guard("Mod Options", () => ModOptions.Draw(this, layout));
    public override void Update() => Ui.Guard("Mod Options", () => ModOptions.Tick(this));
    public override void ClearGUI() => ModOptions.Stop();
    public override void Apply() => Ui.Guard("Game control bindings", ModOptions.ApplyGameBindings);
    public override void Cancel() => Ui.Guard("Cancel game control bindings", ModOptions.CancelGameBindings);
}

[HarmonyPatch]
internal static class ModOptions
{
    static bool registered;
    static readonly List<ModOptionsMenu> pages = new();          // kept: the game holds them
    static readonly List<UnityAction> keep = new();              // the page's button callbacks, while it shows
    static readonly List<Il2CppSystem.Action<bool>> keepBools = new();
    static readonly List<Il2CppSystem.Action<float>> keepFloats = new();
    static readonly List<object> keepOther = new();
    static string? capturing;                                    // the action waiting for its new key

    static int part;
    static int keyTab;
    static int keyPage;
    static int menuSection;
    static readonly string[] Parts = { "General", "View & Light", "Building", "Selection", "Snap Assist", "Quick Menu", "Photos", "Keys", "System" };
    static readonly string[] KeyTabs = { "Tool keys", "Editing keys", "Game keys" };
    static readonly HashSet<string> EditingGroups = new() { "View", "Mesh", "Selection", "Add-ons" };
    static readonly List<Il2CppSystem.Action<int>> keepInts = new();

    /// The page's class made known to the game's runtime (once, before the settings screen first opens).
    internal static void Register()
    {
        try { ClassInjector.RegisterTypeInIl2Cpp<ModOptionsMenu>(); registered = true; }
        catch (Exception ex) { Plugin.ModLog.LogError($"Mod Options: couldn't add a settings tab ({ex.Message}); the keys stay in the F11 window."); }
    }

    /// Before the settings screen makes its tabs: Mod Options added to its pages (once per screen).
    [HarmonyPrefix, HarmonyPatch(typeof(SettingsMenu), nameof(SettingsMenu.SetupMenuButtons))]
    static void AddTab(SettingsMenu __instance) => Ui.Guard("Mod Options tab", () =>
    {
        var menus = __instance.subMenus;
        if (!registered || menus == null) return;
        for (int i = 0; i < menus.Length; i++) if (menus[i]?.TryCast<ModOptionsMenu>() != null) return;
        var page = new ModOptionsMenu();
        pages.Add(page);
        var more = new Il2CppReferenceArray<SettingsSubMenu>(menus.Length + 1);
        for (int i = 0; i < menus.Length; i++) more[i] = menus[i];
        more[menus.Length] = page;
        __instance.subMenus = more;
    });

    internal static void Stop() { capturing = null; GameControlBindings.Stop(); }

    internal static void ApplyGameBindings()
    {
        if (UnityEngine.Object.FindObjectOfType<SettingsMenu>() is { } menu) GameControlBindings.Apply(menu);
    }

    internal static void CancelGameBindings()
    {
        Stop();
        if (UnityEngine.Object.FindObjectOfType<SettingsMenu>() is { } menu) GameControlBindings.Cancel(menu);
    }

    /// Every frame while the page shows: a waiting key takes the next one pressed.
    internal static void Tick(ModOptionsMenu page)
    {
        if (part == 7 && keyTab == 2 && UnityEngine.Object.FindObjectOfType<SettingsMenu>() is { } menu) GameControlBindings.Tick(menu);
        if (capturing == null || Keyboard.current is not { } keys) return;
        if (Keybinds.Capture(capturing, keys) != Keybinds.Captured.Nothing) { capturing = null; page.GUIRepaint = true; }
    }

    internal static void Draw(ModOptionsMenu page, IGUILayout layout)
    {
        keep.Clear(); keepBools.Clear(); keepFloats.Clear(); keepInts.Clear(); keepOther.Clear();
        if (layout.TryCast<IGUIElementDrawer>() is not { } ui) return;
        UnityAction Act(Action a) { var c = Ui.Callback(a); keep.Add(c); return c; }
        void Redraw() => page.GUIRepaint = true;

        // Short pages: the settings screen doesn't scroll, so each tab stays compact above Accept / Apply.
        ui.Header("Quality of Life");
        part = Math.Clamp(part, 0, Parts.Length - 1);
        var pick = Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<Il2CppSystem.Action<int>>(new Action<int>(i => { part = i; Stop(); Redraw(); }))!;
        keepInts.Add(pick);
        ui.TabGroup(pick, part, Parts);

        switch (part)
        {
            case 0: General(ui, Act, Redraw); return;
            case 1: ViewLight(ui, Redraw); return;
            case 2: Building(ui, Redraw); return;
            case 3: Selection(ui, Redraw); return;
            case 4: SnapAssist(ui, Redraw); return;
            case 5: QuickMenu(ui, Redraw); return;
            case 6: Photos(ui, Act, Redraw); return;
            case 7: Keys(ui, Act, Redraw); return;
            case 8: SystemTab(ui, Redraw); return;
        }
    }

    static readonly string[] UpdateChannels = { "Stable", "Unstable" };
    static readonly string[] MenuStyles = { "Radial Wheel", "Classic List" };
    static readonly string[] InspectorLayouts = { "Tabbed", "Classic" };

    static void General(IGUIElementDrawer ui, Func<Action, UnityAction> act, Action redraw)
    {
        ui.Header("Tools");
        ui.ColumnCount = 2;
        var tip = new UITooltip("Workshop", "Manage tool presets, saved part groups, clipboard history, selection sets, and backups.");
        ui.Button($"Open Workshop ({Keybinds.Shown("workshop")})", act(WorkshopLibrary.Open), ref tip);
        var searchTip = new UITooltip("Search tools", "Search all editor tools, favourites, and recent actions.");
        ui.Button($"Search tools ({Keybinds.Shown("commandSearch")})", act(CommandPalette.Open), ref searchTip);
        var modelsTip = new UITooltip("Open Models folder", "Opens Documents\\My Games\\Sprocket\\Models in Explorer.");
        ui.Button("Open Models folder", act(ObjTransfer.OpenModelsFolder), ref modelsTip);
        var placeTip = new UITooltip("Reset positions", "Moves the QoL panel and Shortcuts box back to their default screen positions.");
        ui.Button("Reset panel positions", act(() =>
        {
            if (Plugin.PanelPosition != null) Plugin.PanelPosition.Value = "";
            if (Plugin.ShortcutsPosition != null) Plugin.ShortcutsPosition.Value = "";
            QolPanel.Close();
        }), ref placeTip);
        ui.ColumnCount = 1;

        ui.Header("Interface");
        Choice(ui, redraw, Plugin.InspectorLayout, InspectorLayouts);
        Toggle(ui, Plugin.ShowStatusPills, "Active status pills", "Show subtle clickable status pills at top-center when parts are hidden/isolated or Proportional/Fullbright/Ortho modes are active.", redraw: redraw);
        Toggle(ui, Plugin.ShowBottomToolbar, "Bottom viewport bar", "Dock native Sprocket-style QoL icon tiles beside the bottom Transform and Overlay bars (auto-hides duplicate top status pills).", redraw: redraw);
        if (Plugin.ShowBottomToolbar?.Value ?? true)
        {
            Toggle(ui, Plugin.BottomToolbarTransformGroup, "  Transform & Snap tiles", "Show Gizmo Space, Proportional, 0.5 mm Grid, Predict Snap, Relative Snap, and Rotation Snap icons beside the bottom-left Transform bar.", redraw: redraw);
            Toggle(ui, Plugin.BottomToolbarViewGroup, "  View & Lighting tiles", "Show Isolate, Ortho, Fullbright, Flashlight, Shadows, Turret Arcs, and Hide Outline icons beside the bottom-right Overlay bar.", redraw: redraw);
        }
        Toggle(ui, Plugin.ShowHotkeys, "Hotkeys box", "Show the full Shortcuts box beside editable structure panels (F1 toggles it; collapsed to [F1: Shortcuts] pill when off).", redraw: redraw);
        Toggle(ui, Plugin.RotationAngle, "Rotation angle", "Show the current rotation angle next to the cursor while rotating parts or points.", redraw: redraw);
        Toggle(ui, Plugin.PartMassMarkers, "Mass markers", "Show per-part blue mass markers when the editor's COM view filter is on.", redraw: redraw);
        Slider(ui, Plugin.UiScalePercent, "UI scale (%)", 50, 200, 5);
        Slider(ui, Plugin.DesignerCameraPercent, "Camera speed (%)", 1, 100, 1);
        if (Plugin.BackupsKept is { } backups)
        {
            var change = Ui.FloatCallback(v => backups.Value = (int)MathF.Round(v));
            keepFloats.Add(change);
            ui.Slider(Mark("Backups (0: all)", backups), backups.Value, 0, 500, change);
        }
        ResetTabButton(ui, redraw, "General", Plugin.InspectorLayout, Plugin.ShowStatusPills, Plugin.ShowBottomToolbar, Plugin.BottomToolbarTransformGroup, Plugin.BottomToolbarViewGroup, Plugin.ShowHotkeys, Plugin.RotationAngle, Plugin.PartMassMarkers, Plugin.UiScalePercent, Plugin.DesignerCameraPercent, Plugin.BackupsKept);
    }

    static void ViewLight(IGUIElementDrawer ui, Action redraw)
    {
        ui.Header("Visibility & lighting");
        Slider(ui, Plugin.HiddenPartOpacity, "Hide opacity (%)", 0, 100, 5, IsolateView.RefreshOpacity);
        Toggle(ui, Plugin.HidePartHighlight, "Hide highlight", "Hide the yellow outline and diagonal stripe overlay on selected or hovered parts.", PartHighlightToggle.ApplyNow, redraw);
        Slider(ui, Plugin.FlashlightPercent, "Flashlight (%)", 5, 300, 5);
        Slider(ui, Plugin.FullbrightPercent, "Fullbright (%)", 1, 100, 1, MeshTools.RefreshFullbright);
        Toggle(ui, Plugin.StopNaNs, "Black box fix", "Fix black boxes caused by smoke and fire on some GPUs (enables Stop NaNs on cameras; slight GPU cost).", redraw: redraw);
        ui.InfoField("Light brightness is % of sunlight. Hide opacity 0% makes F2/F3 hidden parts completely invisible.", 2);

        ui.Header("Orthographic view");
        MeshTools.DrawViewOptions(ui, keepOther.Add);
        ResetTabButton(ui, redraw, "View & Light", Plugin.HiddenPartOpacity, Plugin.HidePartHighlight, Plugin.FlashlightPercent, Plugin.FullbrightPercent, Plugin.StopNaNs);
    }

    static void Building(IGUIElementDrawer ui, Action redraw)
    {
        ui.Header("Snapping & Booleans");
        Toggle(ui, Plugin.RelativeSnap, "Relative snap", "Move snapped points in grid steps from their starting position instead of snapping them onto the world grid.", redraw: redraw);
        Slider(ui, Plugin.RotationSnap, "Rotation snap (°)", 0, 45, 0.5f);
        Toggle(ui, Plugin.RivetPreview, "Rivet preview", "Preview rivet lines, dots, length, count, and mirrored lines while placing or moving rivets.", redraw: redraw);
        Toggle(ui, Plugin.RivetSnap, "Rivet snap", "Snap rivet lines to straight angles, nearby rivets, or parallel plate edges. Hold Alt while placing or moving rivets to disable snap.", redraw: redraw);
        Toggle(ui, Plugin.BooleanCleanSlivers, "Clean seam slivers", "Collapse tiny micro-sliver edges (< 3 mm) along Boolean Union seams so Fillet and Bevel run cleanly.", redraw: redraw);
        Toggle(ui, Plugin.BooleanSelectSeam, "Select union seam", "Automatically switch to Edges mode and select the welded seam ring after a Boolean Union.", redraw: redraw);

        ui.Header("Mirror");
        Toggle(ui, Plugin.MirrorMerge, "Mirror merge", "When Mirror is on, Merge (M) also merges the matching points on the other side.", redraw: redraw);
        Toggle(ui, Plugin.MirrorSplit, "Mirror split", "When Mirror is on, Split also cuts the matching edge on the other side.", redraw: redraw);
        Toggle(ui, Plugin.MirrorRivets, "Mirror rivets", "With Mirror on, rivet edits also apply to the opposite side.", redraw: redraw);
        Toggle(ui, Plugin.TurretMirror, "Turret mirror", "Keep mirrored turrets synced as you build and move them. Turn off to build asymmetric turret pairs.", redraw: redraw);

        ui.Header("Live drag & popups");
        Toggle(ui, Plugin.LegacyToolMode, "Legacy mode", "Use instant one-click mesh tools without live drag editing or floating adjust popups.", () =>
        {
            if (Plugin.LegacyToolMode?.Value == true) ToolDragAssist.CancelAll();
        }, redraw);
        Toggle(ui, Plugin.InteractiveToolDrag, "Drag editing", "Preview and adjust Bevel, Smooth Edge, Fillet, Inset, Extrude, and Loop Cut by dragging the mouse before applying.", redraw: redraw);
        Toggle(ui, Plugin.ToolAdjustPopups, "Adjust popups", "Show a floating adjust popup after applying mesh tools so you can fine-tune parameters cleanly.", redraw: redraw);

        if (SlideAssist.Available)
        {
            ui.Header("Slide");
            Toggle(ui, Plugin.SlidePanel, "Slide panel", "Shows a small popup after an edge slide to tweak amount, Even, Flip, and Clamp.", redraw: redraw);
            Toggle(ui, Plugin.SlideAfterCut, "Slide after cut", "Automatically starts sliding a single loop cut right after creating it. Right-click keeps it centred.", redraw: redraw);
        }
        ResetTabButton(ui, redraw, "Building", Plugin.RelativeSnap, Plugin.RotationSnap, Plugin.RivetPreview, Plugin.RivetSnap, Plugin.BooleanCleanSlivers, Plugin.BooleanSelectSeam, Plugin.MirrorMerge, Plugin.MirrorSplit, Plugin.MirrorRivets, Plugin.TurretMirror, Plugin.LegacyToolMode, Plugin.InteractiveToolDrag, Plugin.ToolAdjustPopups, Plugin.SlidePanel, Plugin.SlideAfterCut);
    }

    static void Selection(IGUIElementDrawer ui, Action redraw)
    {
        ui.Header("Point, edge & face selection");
        Toggle(ui, Plugin.BetterMeshPicking, "Better picking", "Select the closest visible point, edge, or face to your cursor. Turn off for Sprocket's default picker.", redraw: redraw);
        Slider(ui, Plugin.MeshPickRadius, "Click radius (px)", 4, 35, 1);
        Slider(ui, Plugin.MeshSurfaceAllowance, "Surface (mm)", 0, 25, 0.5f);
        Toggle(ui, MeshAssistSettings.FrontDepthPriority, "Front depth priority", "Prefer foreground vertices and edges over distant background geometry inside the click radius.", redraw: redraw);
        Toggle(ui, MeshAssistSettings.ThroughPlateCycle, "Through-plate cycle", $"Allow {Keybinds.Shown("cycleSelection")} to step behind front plates without turning on global X-Ray.", redraw: redraw);
        Toggle(ui, MeshAssistSettings.AltScrollCycle, "Alt + Scroll cycle", "Hold Alt and scroll the mouse wheel while hovering overlapping targets to cycle depth layers.", redraw: redraw);
        Toggle(ui, MeshAssistSettings.RespectOtherParts, "Respect other parts", "Prevent clicking mesh vertices hidden behind other vehicle parts (turret, mantlet, add-ons) unless cycled or in X-Ray.", redraw: redraw);
        Toggle(ui, MeshAssistSettings.PartOverlapCycle, "Cycle overlapping parts", $"Press {Keybinds.Shown("cycleSelection")} in Part mode to cycle through overlapping or interior vehicle parts under the cursor.", redraw: redraw);
        Toggle(ui, MeshAssistSettings.HoverHighlight, "Hover highlight", "Highlight the point, edge, or face your click will select.", redraw: redraw);
        Toggle(ui, MeshAssistSettings.HoverSnapTether, "Cursor snap tether", "Draw a subtle line from the cursor to the exact snapped vertex or edge target.", redraw: redraw);
        Toggle(ui, Plugin.HoverMeasurements, "Hover measure", "Show edge length (mm) and face slope angle (°) next to the cursor in freeform mode.", redraw: redraw);
        Toggle(ui, MeshAssistSettings.CyclePicking, "Cycle overlaps", $"Press {Keybinds.Shown("cycleSelection")} to cycle between overlapping points, edges, or faces.", redraw: redraw);
        ui.InfoField("Click radius stays constant on screen at any zoom. Surface allowance grabs seam points slightly behind a plate (0 = visible only).", 2);
        ResetTabButton(ui, redraw, "Selection",
            Plugin.BetterMeshPicking, Plugin.MeshPickRadius, Plugin.MeshSurfaceAllowance,
            MeshAssistSettings.FrontDepthPriority, MeshAssistSettings.ThroughPlateCycle, MeshAssistSettings.AltScrollCycle,
            MeshAssistSettings.RespectOtherParts, MeshAssistSettings.PartOverlapCycle,
            MeshAssistSettings.HoverHighlight, MeshAssistSettings.HoverSnapTether, Plugin.HoverMeasurements, MeshAssistSettings.CyclePicking);
    }

    static void SnapAssist(IGUIElementDrawer ui, Action redraw)
    {
        ui.Header("Snap predictions");
        Toggle(ui, Plugin.PredictiveBuild, "Predict moves", "Preview nearby snap targets while moving points, edges, or faces. Hold Apply prediction to snap.", redraw: redraw);
        Slider(ui, Plugin.PredictionRadius, "Range (pixels)", 4, 40, 1);
        Toggle(ui, Plugin.PredictEdgeMidpoints, "Edge midpoints", "Suggest the midpoint of nearby edges as snap targets.", redraw: redraw);
        Toggle(ui, Plugin.PredictFaceCentres, "Face centres", "Suggest the centre of nearby faces as snap targets.", redraw: redraw);
        Toggle(ui, MeshAssistSettings.CrossPartTargets, "Other parts", "Allow snap suggestions from other plate structures on the vehicle.", redraw: redraw);
        Toggle(ui, MeshAssistSettings.EdgeSurfaceTargets, "Anywhere on edges", "Suggest the closest point anywhere along a nearby edge.", redraw: redraw);
        Toggle(ui, MeshAssistSettings.FaceSurfaceTargets, "Face surfaces", "Suggest the closest point on a nearby face.", redraw: redraw);
        ui.InfoField($"Hold {Keybinds.Shown("applyPrediction")} while moving to snap to the suggested target (rebind under Keys > Editing keys).", 2);
        ResetTabButton(ui, redraw, "Snap Assist", Plugin.PredictiveBuild, Plugin.PredictionRadius, Plugin.PredictEdgeMidpoints, Plugin.PredictFaceCentres, MeshAssistSettings.CrossPartTargets, MeshAssistSettings.EdgeSurfaceTargets, MeshAssistSettings.FaceSurfaceTargets);
    }

    static void QuickMenu(IGUIElementDrawer ui, Action redraw)
    {
        ui.Header("Style & trigger");
        Choice(ui, redraw, Plugin.QuickMenuStyle, MenuStyles);
        Choice(ui, redraw, Plugin.MenuOpens, RightClickMenu.Holds);
        Choice(ui, redraw, Plugin.MenuButton, RightClickMenu.Buttons);
        ui.ColumnCount = 2;
        var wheelTip = new UITooltip("Customize Wheel", "Open the visual Radial Wheel editor to drag-swap slices and bind actions per context ring.");
        var wheelCb = Ui.Callback(() => RadialWheelCustomizer.OpenWindow()); keep.Add(wheelCb);
        ui.Button("Customize Wheel...", wheelCb, ref wheelTip);
        var controlsTip = new UITooltip("Base-game controls", "Change Sprocket's built-in keys and mouse buttons. Uses Apply, Accept, and Cancel.");
        var controls = Ui.Callback(() => { part = 7; keyTab = 2; Stop(); redraw(); }); keep.Add(controls);
        ui.Button("Edit base-game controls", controls, ref controlsTip);
        ui.ColumnCount = 1;

        var sections = RightClickMenu.Sections.ToList();
        ui.Header("Items shown");
        var pick = Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<Il2CppSystem.Action<int>>(new Action<int>(i => { menuSection = i; redraw(); }))!;
        keepInts.Add(pick);
        menuSection = Math.Clamp(menuSection, 0, sections.Count - 1);
        ui.TabGroup(pick, menuSection, sections.Select(s => s.Key).ToArray());
        ui.ColumnCount = 2;
        foreach (var label in sections[menuSection])
        {
            string section = sections[menuSection].Key;
            bool shown = RightClickMenu.Shows(section, label);
            var flip = Ui.Callback(() => { RightClickMenu.Show(section, label, !shown); redraw(); });
            keep.Add(flip);
            var itemTip = new UITooltip(label, "Click to show or hide this action in the quick menu. Saves immediately.");
            ui.Button($"{label}: {(shown ? "shown" : "hidden")}", flip, ref itemTip);
        }
        ui.ColumnCount = 1;
        var all = Ui.Callback(() => { if (Plugin.MenuHidden != null) Plugin.MenuHidden.Value = ""; redraw(); });
        keep.Add(all);
        var tip = new UITooltip("Show all items", "Restore all hidden items to the quick menu.");
        ui.Button("Show all items", all, ref tip);
        ResetTabButton(ui, redraw, "Quick Menu", Plugin.QuickMenuStyle, Plugin.MenuOpens, Plugin.MenuButton, Plugin.MenuHidden);
    }

    static void Photos(IGUIElementDrawer ui, Func<Action, UnityAction> act, Action redraw)
    {
        ui.Header("F8 photo resolution");
        ui.InfoField("Choose the saved F8 photo width (long edge): 2K = 2560, 4K = 3840, 6K = 5760, 8K = 7680 px.", 2);
        Choice(ui, redraw, Plugin.PhotoResolution, PhotoOutput.Resolutions);
        ui.Header("Capture method");
        Choice(ui, redraw, Plugin.PhotoMethod, PhotoOutput.Methods);
        ui.InfoField("Render draws the scene at full resolution for sharper detail. Upscale enlarges the screen image. Screen uses your current display size.", 2);
        ui.ColumnCount = 2;
        var photosTip = new UITooltip("Open Photos folder", "Opens Documents\\My Games\\Sprocket\\Photos in Explorer.");
        ui.Button("Open Photos folder", act(PhotoShot.OpenPhotosFolder), ref photosTip);
        var modelsTip = new UITooltip("Open Models folder", "Opens Documents\\My Games\\Sprocket\\Models in Explorer.");
        ui.Button("Open Models folder", act(ObjTransfer.OpenModelsFolder), ref modelsTip);
        ui.ColumnCount = 1;
        ui.InfoField($"Press {Keybinds.Shown("photo")} in Photo Mode to capture. Settings save immediately.", 1);
        ResetTabButton(ui, redraw, "Photos", Plugin.PhotoResolution, Plugin.PhotoMethod);
    }

    static void Keys(IGUIElementDrawer ui, Func<Action, UnityAction> act, Action redraw)
    {
        keyTab = Math.Clamp(keyTab, 0, KeyTabs.Length - 1);
        var pickKey = Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<Il2CppSystem.Action<int>>(new Action<int>(i => { keyTab = i; keyPage = 0; Stop(); redraw(); }))!;
        keepInts.Add(pickKey);
        ui.TabGroup(pickKey, keyTab, KeyTabs);

        if (keyTab == 2)
        {
            if (UnityEngine.Object.FindObjectOfType<SettingsMenu>() is { } menu) GameControlBindings.Draw(ui, menu, redraw);
            else ui.InfoField("Open Settings while in the builder or driving to edit base-game controls.", 2);
            return;
        }

        ui.InfoField(capturing != null
            ? $"Press a new key for {Keybinds.All.First(b => b.Id == capturing).Name} (add Ctrl, Shift, or Alt if wanted). Esc cancels; Backspace clears."
            : "Click any key to rebind it, then press the new key. Changes save immediately. Red = shared key.", 2);
        var shared = Keybinds.Shared();
        var shownKeys = Keybinds.All.Where(b => EditingGroups.Contains(b.Group) == (keyTab == 1)).ToArray();
        int pageCount = Math.Max(1, (shownKeys.Length + 13) / 14);
        keyPage = Math.Clamp(keyPage, 0, pageCount - 1);
        if (pageCount > 1)
        {
            var pageTip = new UITooltip("More keybindings", "Show the next page of keybindings.");
            ui.Button($"Page {keyPage + 1}/{pageCount} — Next", act(() => { keyPage = (keyPage + 1) % pageCount; redraw(); }), ref pageTip);
        }
        foreach (var group in shownKeys.Skip(keyPage * 14).Take(14).GroupBy(b => b.Group))
        {
            ui.Header(group.Key);
            ui.ColumnCount = 2;
            foreach (var b in group)
            {
                string id = b.Id;
                bool clash = shared.Contains(id);
                ui.InfoField(b.Name, 1, clash ? new Color(1f, 0.5f, 0.45f) : new Color(0.85f, 0.85f, 0.82f));
                var tip = new UITooltip(b.Name, $"{b.Group}. Default: {(b.Default.Length == 0 ? "None" : b.Default)}. Click to rebind.");
                ui.Button(id == capturing ? "Press a key..." : Keybinds.Shown(id) + (clash ? " (shared)" : ""), act(() => { capturing = id; redraw(); }), ref tip);
            }
            ui.ColumnCount = 1;
        }
        var resetTip = new UITooltip("Reset all keys", "Reset all QoL keys to their defaults.");
        ui.Button("Reset all keys to defaults", act(() => { foreach (var b in Keybinds.All) Keybinds.Reset(b.Id); capturing = null; redraw(); }), ref resetTip);
    }

    static void SystemTab(IGUIElementDrawer ui, Action redraw)
    {
        ui.Header("Updates");
        Toggle(ui, Plugin.AutoUpdate, "Auto update", "Check GitHub for newer Quality of Life releases on startup and install them automatically for the next launch.", redraw: redraw);
        Choice(ui, redraw, Plugin.UpdateChannel, UpdateChannels);
        ui.InfoField($"Quality of Life {Plugin.Version} ({Plugin.UpdateChannel?.Value ?? "Stable"}). {Updater.Status}", 1);
        var checkTip = new UITooltip("Check now", "Check for a newer release now. Any update installs automatically for the next launch.");
        var check = Ui.Callback(() => { Updater.Check(); redraw(); }); keep.Add(check);
        ui.Button("Check for updates now", check, ref checkTip);

        ui.Header("QoL part panel");
        int mode = Array.IndexOf(QolPanel.Modes, QolPanel.Mode);
        var pickMode = Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<Il2CppSystem.Action<int>>(new Action<int>(i =>
        {
            if (Plugin.PanelMode != null) Plugin.PanelMode.Value = QolPanel.Modes[i];
            redraw();
        }))!;
        keepInts.Add(pickMode);
        ui.TabGroup(pickMode, Math.Max(0, mode), QolPanel.Modes);

        ui.Header("Diagnostics & hooks");
        Toggle(ui, Plugin.RecordDrives, "Record drives", "Log drivetrain physics data to BepInEx\\SprocketQoL-drives while driving (for troubleshooting).", redraw: redraw);
        ui.InfoField($"QoL frame budget: {FrameBudgetMonitor.Summary}", 1);
        var failed = Hooks.Failures.ToList();
        ui.InfoField(failed.Count == 0
            ? $"All {Hooks.Attached} game hooks are active — everything is working normally."
            : $"{Hooks.Attached} of {Hooks.Report.Count} game hooks attached. Unavailable features are listed below.", 2);
        foreach (var f in failed.Take(6)) ui.InfoField($"{f.Feature}: {f.Hook}. {f.Error}", 2, new Color(1f, 0.6f, 0.5f));
        if (failed.Count > 6) ui.InfoField($"...and {failed.Count - 6} more (BepInEx\\LogOutput.log lists them all).", 1);
        ResetTabButton(ui, redraw, "System", Plugin.AutoUpdate, Plugin.UpdateChannel, Plugin.PanelMode, Plugin.RecordDrives);
    }

    static bool IsModified(ConfigEntryBase? entry)
    {
        if (entry == null) return false;
        object? cur = entry.BoxedValue;
        object? def = entry.DefaultValue;
        if (cur is float cf && def is float df) return MathF.Abs(cf - df) > 1e-4f;
        return !Equals(cur, def);
    }

    static string Mark(string label, ConfigEntryBase? entry) => IsModified(entry) ? $"● {label}" : label;

    static void ResetTabButton(IGUIElementDrawer ui, Action redraw, string tabName, params ConfigEntryBase?[] entries)
    {
        bool anyModified = entries.Any(IsModified);
        var tip = new UITooltip("Reset tab to defaults", $"Restore all settings on the {tabName} tab to their default values.");
        var cb = Ui.Callback(() =>
        {
            foreach (var e in entries) if (e != null) e.BoxedValue = e.DefaultValue;
            PartHighlightToggle.ApplyNow();
            IsolateView.RefreshOpacity();
            redraw();
        });
        keep.Add(cb);
        ui.Button(anyModified ? "● Reset tab to defaults" : "Reset tab to defaults", cb, ref tip);
    }

    static void Choice(IGUIElementDrawer ui, Action redraw, ConfigEntry<string>? entry, string[] choices)
    {
        if (entry == null) return;
        var pick = Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<Il2CppSystem.Action<int>>(new Action<int>(i =>
        {
            if (i < 0 || i >= choices.Length) return;
            entry.Value = choices[i]; redraw();
        }))!;
        keepInts.Add(pick);
        int selected = Math.Max(0, Array.IndexOf(choices, entry.Value));
        var display = IsModified(entry)
            ? choices.Select((c, idx) => idx == selected ? $"● {c}" : c).ToArray()
            : choices;
        ui.TabGroup(pick, selected, display);
    }

    static void Toggle(IGUIElementDrawer ui, ConfigEntry<bool>? entry, string label, string tooltip, Action? onChange = null, Action? redraw = null)
    {
        if (entry == null) return;
        var change = Ui.BoolCallback(v => { entry.Value = v; onChange?.Invoke(); redraw?.Invoke(); });
        keepBools.Add(change);
        ui.ToggleField(Mark(label, entry), entry.Value, change, tooltip);
    }

    static void Slider(IGUIElementDrawer ui, ConfigEntry<float>? entry, string label, float min, float max, float step, Action? onChange = null)
    {
        if (entry == null) return;
        var change = Ui.FloatCallback(v => { entry.Value = MathF.Round(v / step) * step; onChange?.Invoke(); });
        keepFloats.Add(change);
        ui.Slider(Mark(label, entry), entry.Value, min, max, change);
    }
}
