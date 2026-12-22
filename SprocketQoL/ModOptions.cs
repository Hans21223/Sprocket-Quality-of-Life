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
            case 0: General(ui, Act); return;
            case 1: ViewLight(ui); return;
            case 2: Building(ui); return;
            case 3: Selection(ui); return;
            case 4: SnapAssist(ui); return;
            case 5: QuickMenu(ui, Redraw); return;
            case 6: Photos(ui, Redraw); return;
            case 7: Keys(ui, Act, Redraw); return;
            case 8: SystemTab(ui, Redraw); return;
        }
    }

    static void General(IGUIElementDrawer ui, Func<Action, UnityAction> act)
    {
        ui.Header("Tools");
        var tip = new UITooltip("Workshop", "Manage tool presets, saved part groups, clipboard history, selection sets, and backups.");
        ui.Button($"Open Workshop ({Keybinds.Shown("workshop")})", act(WorkshopLibrary.Open), ref tip);
        var searchTip = new UITooltip("Search tools", "Search all editor tools, favourites, and recent actions.");
        ui.Button($"Search tools ({Keybinds.Shown("commandSearch")})", act(CommandPalette.Open), ref searchTip);
        var placeTip = new UITooltip("Reset positions", "Moves the QoL panel and Shortcuts box back to their default screen positions.");
        ui.Button("Reset panel & shortcuts positions", act(() =>
        {
            if (Plugin.PanelPosition != null) Plugin.PanelPosition.Value = "";
            if (Plugin.ShortcutsPosition != null) Plugin.ShortcutsPosition.Value = "";
            QolPanel.Close();
        }), ref placeTip);

        ui.Header("Interface");
        Toggle(ui, Plugin.ShowHotkeys, "Hotkeys box", "Show the Shortcuts box beside editable structure panels (F1 toggles it).");
        Toggle(ui, Plugin.RotationAngle, "Rotation angle", "Show the current rotation angle next to the cursor while rotating parts or points.");
        Toggle(ui, Plugin.PartMassMarkers, "Mass markers", "Show per-part blue mass markers when the editor's COM view filter is on.");
        Slider(ui, Plugin.UiScalePercent, "UI scale (%)", 50, 200, 5);
        Slider(ui, Plugin.DesignerCameraPercent, "Camera speed (%)", 1, 100, 1);
        if (Plugin.BackupsKept is { } backups)
        {
            var change = Ui.FloatCallback(v => backups.Value = (int)MathF.Round(v));
            keepFloats.Add(change);
            ui.Slider("Backups (0: all)", backups.Value, 0, 500, change);
        }
        ui.InfoField("Camera speed affects only the builder camera. Tool settings save automatically.", 2);
    }

    static void ViewLight(IGUIElementDrawer ui)
    {
        ui.Header("Visibility & lighting");
        Slider(ui, Plugin.HiddenPartOpacity, "Hide opacity (%)", 0, 100, 5, IsolateView.RefreshOpacity);
        Toggle(ui, Plugin.HidePartHighlight, "Hide highlight", "Hide the yellow outline and diagonal stripe overlay on selected or hovered parts.", PartHighlightToggle.ApplyNow);
        Slider(ui, Plugin.FlashlightPercent, "Flashlight (%)", 5, 300, 5);
        Slider(ui, Plugin.FullbrightPercent, "Fullbright (%)", 1, 100, 1);
        Toggle(ui, Plugin.StopNaNs, "Black box fix", "Fix black boxes caused by smoke and fire on some GPUs (enables Stop NaNs on cameras; slight GPU cost).");
        ui.InfoField("Light brightness is % of sunlight. Hide opacity 0% makes F2/F3 hidden parts completely invisible.", 2);

        ui.Header("Orthographic view");
        MeshTools.DrawViewOptions(ui, keepOther.Add);
    }

    static void Building(IGUIElementDrawer ui)
    {
        ui.Header("Snapping");
        Toggle(ui, Plugin.RelativeSnap, "Relative snap", "Move snapped points in grid steps from their starting position instead of snapping them onto the world grid.");
        Slider(ui, Plugin.RotationSnap, "Rotation snap (°)", 0, 45, 0.5f);
        Toggle(ui, Plugin.RivetPreview, "Rivet preview", "Preview rivet lines, dots, length, count, and mirrored lines while placing or moving rivets.");
        Toggle(ui, Plugin.RivetSnap, "Rivet snap", "Snap rivet lines to straight angles, nearby rivets, or parallel plate edges. Hold Alt while placing or moving rivets to disable snap.");
        ui.InfoField("Set Rotation snap to 0 for Sprocket's default step. Hold Alt while placing rivets to bypass rivet snap.", 2);

        ui.Header("Mirror");
        Toggle(ui, Plugin.MirrorMerge, "Mirror merge", "When Mirror is on, Merge (M) also merges the matching points on the other side.");
        Toggle(ui, Plugin.MirrorSplit, "Mirror split", "When Mirror is on, Split also cuts the matching edge on the other side.");
        Toggle(ui, Plugin.MirrorRivets, "Mirror rivets", "With Mirror on, rivet edits also apply to the opposite side.");
        Toggle(ui, Plugin.TurretMirror, "Turret mirror", "Keep mirrored turrets synced as you build and move them. Turn off to build asymmetric turret pairs.");

        ui.Header("Tools");
        Toggle(ui, Plugin.LegacyToolMode, "Legacy mode", "Use instant one-click mesh tools without live drag editing or floating adjust popups.", () =>
        {
            if (Plugin.LegacyToolMode?.Value == true) ToolDragAssist.CancelAll();
        });
        Toggle(ui, Plugin.InteractiveToolDrag, "Drag editing", "Preview and adjust Bevel, Smooth Edge, Fillet, Inset, Extrude, and Loop Cut by dragging the mouse before applying.");
        Toggle(ui, Plugin.ToolAdjustPopups, "Adjust popups", "Show a floating adjust popup after applying mesh tools so you can fine-tune parameters cleanly.");

        if (!SlideAssist.Available) return;
        ui.Header("Slide");
        Toggle(ui, Plugin.SlidePanel, "Slide panel", "Shows a small popup after an edge slide to tweak amount, Even, Flip, and Clamp. While sliding, type a percentage or hold Apply prediction to align.");
        Toggle(ui, Plugin.SlideAfterCut, "Slide after cut", "Automatically starts sliding a single loop cut right after creating it. Right-click keeps it centred.");
    }

    static void Selection(IGUIElementDrawer ui)
    {
        ui.Header("Point and edge selection");
        Toggle(ui, Plugin.BetterMeshPicking, "Better picking", "Select the closest visible point or edge to your cursor. Turn off for Sprocket's default picker.");
        Slider(ui, Plugin.MeshPickRadius, "Click radius (px)", 4, 30, 1);
        Slider(ui, Plugin.MeshSurfaceAllowance, "Surface (mm)", 0, 5, 0.5f);
        Toggle(ui, MeshAssistSettings.HoverHighlight, "Hover highlight", "Highlight the point or edge your click will select.");
        Toggle(ui, Plugin.HoverMeasurements, "Hover measure", "Show edge length (mm) and face slope angle (°) next to the cursor in freeform mode.");
        Toggle(ui, MeshAssistSettings.CyclePicking, "Cycle overlaps", $"Press {Keybinds.Shown("cycleSelection")} to cycle between overlapping points or edges.");
        ui.InfoField("Click radius stays the same size on screen at any zoom. Surface allowance grabs seam points slightly behind a plate (0 = visible only).", 3);
    }

    static void SnapAssist(IGUIElementDrawer ui)
    {
        ui.Header("Snap predictions");
        Toggle(ui, Plugin.PredictiveBuild, "Predict moves", "Preview nearby snap targets while moving points, edges, or faces. Hold Apply prediction to snap.");
        Slider(ui, Plugin.PredictionRadius, "Range (pixels)", 4, 40, 1);
        Toggle(ui, Plugin.PredictEdgeMidpoints, "Edge midpoints", "Suggest the midpoint of nearby edges as snap targets.");
        Toggle(ui, Plugin.PredictFaceCentres, "Face centres", "Suggest the centre of nearby faces as snap targets.");
        Toggle(ui, MeshAssistSettings.CrossPartTargets, "Other parts", "Allow snap suggestions from other plate structures on the vehicle.");
        Toggle(ui, MeshAssistSettings.EdgeSurfaceTargets, "Anywhere on edges", "Suggest the closest point anywhere along a nearby edge.");
        Toggle(ui, MeshAssistSettings.FaceSurfaceTargets, "Face surfaces", "Suggest the closest point on a nearby face.");
        ui.InfoField($"Hold {Keybinds.Shown("applyPrediction")} while moving to snap to the suggested target (rebind under Keys > Editing keys).", 2);
    }

    static void QuickMenu(IGUIElementDrawer ui, Action redraw)
    {
        ui.Header("Trigger");
        ui.InfoField("Hold the modifier and click the chosen mouse button (without dragging) to open the quick menu. Set to Off to disable.", 2);
        Choice(ui, redraw, Plugin.MenuOpens, RightClickMenu.Holds);
        Choice(ui, redraw, Plugin.MenuButton, RightClickMenu.Buttons);
        var controlsTip = new UITooltip("Base-game controls", "Change Sprocket's built-in keys and mouse buttons. Uses Apply, Accept, and Cancel.");
        var controls = Ui.Callback(() => { part = 7; keyTab = 2; Stop(); redraw(); }); keep.Add(controls);
        ui.Button("Edit base-game controls", controls, ref controlsTip);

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
    }

    static void Photos(IGUIElementDrawer ui, Action redraw)
    {
        ui.Header("F8 photo resolution");
        ui.InfoField("Choose the saved F8 photo width (long edge): 2K = 2560, 4K = 3840, 6K = 5760, 8K = 7680 px.", 2);
        Choice(ui, redraw, Plugin.PhotoResolution, PhotoOutput.Resolutions);
        ui.Header("Capture method");
        Choice(ui, redraw, Plugin.PhotoMethod, PhotoOutput.Methods);
        ui.InfoField("Render draws the scene at full resolution for sharper detail. Upscale enlarges the screen image. Screen uses your current display size.", 3);
        ui.InfoField($"Press {Keybinds.Shown("photo")} in Photo Mode to capture. Settings save immediately.", 2);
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
        Toggle(ui, Plugin.AutoUpdate, "Auto update", "Check GitHub for newer Quality of Life releases on startup and install them automatically for the next launch.");
        ui.InfoField($"Quality of Life {Plugin.Version}. {Updater.Status}", 1);
        var checkTip = new UITooltip("Check now", "Check for a newer release now. Any update installs automatically for the next launch.");
        var check = Ui.Callback(() => { Updater.Check(); redraw(); }); keep.Add(check);
        ui.Button("Check for updates now", check, ref checkTip);

        ui.Header("QoL part panel");
        ui.InfoField("Fallback side panel showing QoL sections for selected parts. Automatic only opens it if a game update breaks the built-in part panel.", 2);
        int mode = Array.IndexOf(QolPanel.Modes, QolPanel.Mode);
        var pickMode = Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<Il2CppSystem.Action<int>>(new Action<int>(i =>
        {
            if (Plugin.PanelMode != null) Plugin.PanelMode.Value = QolPanel.Modes[i];
            redraw();
        }))!;
        keepInts.Add(pickMode);
        ui.TabGroup(pickMode, Math.Max(0, mode), QolPanel.Modes);

        ui.Header("Diagnostics & hooks");
        Toggle(ui, Plugin.RecordDrives, "Record drives", "Log drivetrain physics data to BepInEx\\SprocketQoL-drives while driving (for troubleshooting).");
        var failed = Hooks.Failures.ToList();
        ui.InfoField(failed.Count == 0
            ? $"All {Hooks.Attached} game hooks are active — everything is working normally."
            : $"{Hooks.Attached} of {Hooks.Report.Count} game hooks attached. Unavailable features are listed below.", 2);
        foreach (var f in failed.Take(8)) ui.InfoField($"{f.Feature}: {f.Hook}. {f.Error}", 2, new Color(1f, 0.6f, 0.5f));
        if (failed.Count > 8) ui.InfoField($"...and {failed.Count - 8} more (BepInEx\\LogOutput.log lists them all).", 1);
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
        ui.TabGroup(pick, Math.Max(0, Array.IndexOf(choices, entry.Value)), choices);
    }

    static void Toggle(IGUIElementDrawer ui, ConfigEntry<bool>? entry, string label, string tooltip, Action? onChange = null)
    {
        if (entry == null) return;
        var change = Ui.BoolCallback(v => { entry.Value = v; onChange?.Invoke(); });
        keepBools.Add(change);
        ui.ToggleField(label, entry.Value, change, tooltip);
    }

    static void Slider(IGUIElementDrawer ui, ConfigEntry<float>? entry, string label, float min, float max, float step, Action? onChange = null)
    {
        if (entry == null) return;
        var change = Ui.FloatCallback(v => { entry.Value = MathF.Round(v / step) * step; onChange?.Invoke(); });
        keepFloats.Add(change);
        ui.Slider(label, entry.Value, min, max, change);
    }
}
