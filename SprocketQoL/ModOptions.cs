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
        if (part == 9 && UnityEngine.Object.FindObjectOfType<SettingsMenu>() is { } menu) GameControlBindings.Tick(menu);
        if (capturing == null || Keyboard.current is not { } keys) return;
        if (Keybinds.Capture(capturing, keys) != Keybinds.Captured.Nothing) { capturing = null; page.GUIRepaint = true; }
    }

    internal static void Draw(ModOptionsMenu page, IGUILayout layout)
    {
        keep.Clear(); keepBools.Clear(); keepFloats.Clear(); keepInts.Clear(); keepOther.Clear();
        if (layout.TryCast<IGUIElementDrawer>() is not { } ui) return;
        UnityAction Act(Action a) { var c = Ui.Callback(a); keep.Add(c); return c; }
        void Redraw() => page.GUIRepaint = true;

        // Short pages: the settings screen doesn't scroll, so a long page runs under its Accept / Apply buttons.
        ui.Header("Quality of Life");
        var pick = Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<Il2CppSystem.Action<int>>(new Action<int>(i => { part = i; Stop(); Redraw(); }))!;
        keepInts.Add(pick);
        ui.TabGroup(pick, part, Parts);
        if (part == 2) { Settings(ui); return; }
        if (part == 3) { Compatibility(ui, Redraw); return; }
        if (part == 4) { Photos(ui, Redraw); return; }
        if (part == 5) { RightClick(ui, Redraw); return; }
        if (part == 6) { Selection(ui); return; }
        if (part == 7) { Predictive(ui); return; }
        if (part == 8) { Workshop(ui); return; }
        if (part == 9)
        {
            if (UnityEngine.Object.FindObjectOfType<SettingsMenu>() is { } menu) GameControlBindings.Draw(ui, menu, Redraw);
            else ui.InfoField("Open the game's Settings screen to change base-game controls.", 2);
            return;
        }

        ui.InfoField(capturing != null
            ? $"Press the new key for {Keybinds.All.First(b => b.Id == capturing).Name} (with Ctrl, Shift or Alt if wanted). Esc cancels, Backspace leaves it without a key."
            : "Click a key to change it, then press the new key. Saved at once. Red: two actions share a key.", 2);
        var shared = Keybinds.Shared();
        var shownKeys = Keybinds.All.Where(b => EditingGroups.Contains(b.Group) == (part == 1)).ToArray();
        int pageCount = Math.Max(1, (shownKeys.Length + 15) / 16);
        keyPage = Math.Clamp(keyPage, 0, pageCount - 1);
        if (pageCount > 1)
        {
            var pageTip = new UITooltip("More keybindings", "Show the next page of keybindings.");
            ui.Button($"Keys page {keyPage + 1}/{pageCount} — next", Act(() => { keyPage = (keyPage + 1) % pageCount; Redraw(); }), ref pageTip);
        }
        foreach (var group in shownKeys.Skip(keyPage * 16).Take(16).GroupBy(b => b.Group))
        {
            ui.Header(group.Key);
            ui.ColumnCount = 2;
            foreach (var b in group)
            {
                string id = b.Id;
                bool clash = shared.Contains(id);
                ui.InfoField(b.Name, 1, clash ? new Color(1f, 0.5f, 0.45f) : new Color(0.85f, 0.85f, 0.82f));
                var tip = new UITooltip(b.Name, $"{b.Group}. Default: {(b.Default.Length == 0 ? "no key" : b.Default)}. Click, then press the new key.");
                ui.Button(id == capturing ? "press a key..." : Keybinds.Shown(id) + (clash ? "  (also used)" : ""), Act(() => { capturing = id; Redraw(); }), ref tip);
            }
            ui.ColumnCount = 1;
        }
        var resetTip = new UITooltip("Reset every key", "Puts every Quality of Life key back to its default.");
        ui.Button("Reset every key to its default", Act(() => { foreach (var b in Keybinds.All) Keybinds.Reset(b.Id); capturing = null; Redraw(); }), ref resetTip);
    }

    static int part;
    static int keyPage;
    static readonly string[] Parts = { "Tool keys", "Editing keys", "Settings", "Compatibility", "Photos", "Right-click menu", "Selection", "Build assist", "Workshop", "Game keys" };
    static readonly HashSet<string> EditingGroups = new() { "View", "Mesh", "Selection", "Add-ons" };
    static readonly List<Il2CppSystem.Action<int>> keepInts = new();

    static void Workshop(IGUIElementDrawer ui)
    {
        ui.Header("QoL Workshop");
        var tip = new UITooltip("Workshop", "Presets, saved part groups, clipboard history, selection sets, recovery checkpoints and diagnostics.");
        var workshop=Ui.Callback(WorkshopLibrary.Open); keep.Add(workshop);
        ui.Button($"Open Workshop ({Keybinds.Shown("workshop")})", workshop, ref tip);
        var searchTip = new UITooltip("Search tools", "Search available editor tools, favourites and recent actions.");
        var search=Ui.Callback(CommandPalette.Open); keep.Add(search);
        ui.Button($"Search tools ({Keybinds.Shown("commandSearch")})", search, ref searchTip);
        ui.Header("Builder");
        Slider(ui, Plugin.DesignerCameraPercent, "Camera speed (%)", 1, 100, 1);
        Slider(ui, Plugin.UiScalePercent, "UI scale (%)", 50, 200, 5);
        ui.InfoField("Camera speed changes only the builder camera. UI scale changes the game's panels and QoL's windows.", 2);
        ui.InfoField("Tool values are remembered across restarts. Named presets in Workshop save combinations of these settings.", 2);
        ui.InfoField("In the vehicle editor, use a structure panel's Precision and measurements section for slide, exact distances, mesh health and proportional controls.", 3);
    }

    static void Selection(IGUIElementDrawer ui)
    {
        ui.Header("Point and edge selection");
        Toggle(ui, Plugin.BetterMeshPicking, "Better picking", "Choose the closest visible point or edge to the cursor. Off restores the game's picker.");
        Slider(ui, Plugin.MeshPickRadius, "Click radius (px)", 4, 30, 1);
        Slider(ui, Plugin.MeshSurfaceAllowance, "Surface (mm)", 0, 5, 0.5f);
        Toggle(ui, MeshAssistSettings.HoverHighlight, "Hover highlight", "Shows which point or edge a click would choose.");
        Toggle(ui, MeshAssistSettings.CyclePicking, "Cycle overlaps", $"Press {Keybinds.Shown("cycleSelection")} to cycle nearby eligible targets. X-ray controls hidden geometry.");
        ui.InfoField("The click radius stays the same size on screen at any zoom. Smaller values help with dense meshes; larger values make small points and edges easier to click.", 3);
        ui.InfoField("Surface allowance helps grab points and edges tucked just behind a plate. Set it to 0 for strict visibility; deeper hidden geometry needs X-ray. Your usual selection controls still apply.", 3);
    }

    static void Predictive(IGUIElementDrawer ui)
    {
        ui.Header("Advanced predictive mode");
        Toggle(ui, Plugin.PredictiveBuild, "Predict moves", "Show nearby snap and alignment targets while moving points, edges or faces. Hold Apply prediction to use the shown target during the current move.");
        Slider(ui, Plugin.PredictionRadius, "Range (pixels)", 4, 40, 1);
        Toggle(ui, Plugin.PredictEdgeMidpoints, "Edge midpoints", "Suggest the middle of stationary edges as well as stationary points.");
        Toggle(ui, Plugin.PredictFaceCentres, "Face centres", "Suggest the centre of stationary faces as well as stationary points.");
        Toggle(ui, MeshAssistSettings.CrossPartTargets, "Other parts", "Include geometry from other plate structures in this vehicle.");
        Toggle(ui, MeshAssistSettings.EdgeSurfaceTargets, "Anywhere on edges", "Suggest the closest position along an edge.");
        Toggle(ui, MeshAssistSettings.FaceSurfaceTargets, "Face surfaces", "Suggest the closest position on a face.");
        ui.InfoField($"Move a point or face toward a target. The guide previews it; hold {Keybinds.Shown("applyPrediction")} to apply it, then confirm the move normally. Release the key to return to free movement.", 3);
        ui.InfoField("Uses your current axis locks, Mirror and X-ray setting. Ctrl+Z undoes the whole move. This suggests geometric targets; it does not move parts on its own.", 3);
        ui.InfoField("Change Apply prediction under Editing keys. Off by default.", 1);

        // What QoL adds to the editor's Mirror: off, each side is left as built (an asymmetric turret, a one-sided cut).
        ui.Header("Mirror");
        Toggle(ui, Plugin.MirrorMerge, "Mirror merge", "With the editor's Mirror on, Merge (M) merges the mirrored points too.");
        Toggle(ui, Plugin.MirrorSplit, "Mirror split", "With the editor's Mirror on, Split cuts the mirrored edge too. Off: the game's own Split, which cuts one side only.");
        Toggle(ui, Plugin.TurretMirror, "Turret mirror", "A turret placed with Mirror on gets its body, guns and parts copied onto its twin, and the pair stays mirrored as either moves. Off: build each side as you like, for an asymmetric turret.");

        // The game's edge and vertex slide (Sprocket 0.2.57 and later): while sliding, the amount shows by the mouse, digits
        // type it in percent, and holding Apply prediction lines the point up with another. Stable has no slide.
        if (!SlideAssist.Available) return;
        ui.Header("Slide");
        Toggle(ui, Plugin.SlidePanel, "Slide panel", "After an edge slide, a box to change its amount, Even, Flip and Clamp afterwards (one undo step each). While sliding: digits type the amount in percent; hold Apply prediction to line the point up with the nearest other point.");
        Toggle(ui, Plugin.SlideAfterCut, "Slide after cut", "Loop cut with one cut goes straight into the game's edge slide of the new loop: place it with the mouse or type an amount; right-click keeps it where it was cut.");
    }

    static void Photos(IGUIElementDrawer ui, Action redraw)
    {
        ui.Header("F8 photo resolution");
        ui.InfoField("Choose the saved photo size. Keeps the camera's proportions: 2K = 2560, 4K = 3840, 6K = 5760, 8K = 7680 pixels on the long edge.", 3);
        Choice(ui, redraw, Plugin.PhotoResolution, PhotoOutput.Resolutions);
        ui.Header("Capture method");
        Choice(ui, redraw, Plugin.PhotoMethod, PhotoOutput.Methods);
        ui.InfoField("Render: draws the scene at that resolution for more detail. Upscale: resizes the finished screen photo. Screen keeps the current display resolution.", 3);
        ui.InfoField($"Use {Keybinds.Shown("photo")} in photo mode. Graphics and the overlay return afterward. Settings are saved at once.", 2);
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

    static int menuSection;

    /// The editor's right-click menu: what's held to open it, and which of its items show, a section at a time.
    static void RightClick(IGUIElementDrawer ui, Action redraw)
    {
        ui.Header("Opens with");
        ui.InfoField("Hold this and right-click without dragging (a drag turns the camera). Off: no menu. In the mesh editor the game's own selection also uses Ctrl, Alt and Shift with a right click.", 2);
        Choice(ui, redraw, Plugin.MenuOpens, RightClickMenu.Holds);
        var controlsTip = new UITooltip("Base-game controls", "Change the game's own selection, modifier and mouse-button bindings. Changes use the Settings screen's Apply, Accept and Cancel buttons.");
        var controls = Ui.Callback(() => { part = 9; Stop(); redraw(); }); keep.Add(controls);
        ui.Button("Edit base-game keys and mouse buttons", controls, ref controlsTip);
        var sections = RightClickMenu.Sections.ToList();
        ui.Header("Items shown");
        var pick = Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<Il2CppSystem.Action<int>>(new Action<int>(i => { menuSection = i; redraw(); }))!;
        keepInts.Add(pick);
        menuSection = Math.Clamp(menuSection, 0, sections.Count - 1);
        ui.TabGroup(pick, menuSection, sections.Select(s => s.Key).ToArray());
        // Buttons, not checkboxes: the items' names are longer than a checkbox's label column.
        ui.ColumnCount = 2;
        foreach (var label in sections[menuSection])
        {
            string section = sections[menuSection].Key;
            bool shown = RightClickMenu.Shows(section, label);
            var flip = Ui.Callback(() => { RightClickMenu.Show(section, label, !shown); redraw(); });
            keep.Add(flip);
            var itemTip = new UITooltip(label, "Click to show or hide it in the menu. A shown item appears when it fits what's selected. Saved at once.");
            ui.Button($"{label}: {(shown ? "shown" : "hidden")}", flip, ref itemTip);
        }
        ui.ColumnCount = 1;
        var all = Ui.Callback(() => { if (Plugin.MenuHidden != null) Plugin.MenuHidden.Value = ""; redraw(); });
        keep.Add(all);
        var tip = new UITooltip("Show every item", "Puts every item back in the right-click menu.");
        ui.Button("Show every item", all, ref tip);
    }

    /// What attached to the game (a game update can rename or remove what a hook needs), and QoL's own part panel.
    static void Compatibility(IGUIElementDrawer ui, Action redraw)
    {
        var failed = Hooks.Failures.ToList();
        ui.InfoField(failed.Count == 0
            ? $"All {Hooks.Attached} of Quality of Life's hooks into the game attached: everything works as made."
            : $"{Hooks.Attached} of {Hooks.Report.Count} hooks into the game attached. The tools below whose hook didn't attach are off until Quality of Life is updated for this version of the game.", 2);
        ui.Header("Updates");
        Toggle(ui, Plugin.AutoUpdate, "Auto update", "At each game start, Quality of Life looks for a newer release for this game version on GitHub, checks it against the release's SHA-256 and installs it, with the Mod Manager's copy. The new version is used from the next start.");
        ui.InfoField($"Quality of Life {Plugin.Version}. {Updater.Status}", 1);
        var checkTip = new UITooltip("Check now", "Look for a newer release now. A found update is installed and used from the next start.");
        var check = Ui.Callback(() => { Updater.Check(); redraw(); }); keep.Add(check);
        ui.Button("Check for updates now", check, ref checkTip);
        ui.Header("QoL part panel");
        ui.InfoField("Quality of Life's own panel, on the right, with every QoL section of the selected parts. Automatic shows it only when the game's part panel can't be drawn into (after a game update changes it).", 3);
        int mode = Array.IndexOf(QolPanel.Modes, QolPanel.Mode);
        var pickMode = Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<Il2CppSystem.Action<int>>(new Action<int>(i =>
        {
            if (Plugin.PanelMode != null) Plugin.PanelMode.Value = QolPanel.Modes[i];
            redraw();
        }))!;
        keepInts.Add(pickMode);
        ui.TabGroup(pickMode, Math.Max(0, mode), QolPanel.Modes);
        ui.Header(failed.Count == 0 ? "Nothing missing" : "Not attached");
        foreach (var f in failed.Take(12)) ui.InfoField($"{f.Feature}: {f.Hook}. {f.Error}", 2, new Color(1f, 0.6f, 0.5f));
        if (failed.Count > 12) ui.InfoField($"...and {failed.Count - 12} more (BepInEx\\LogOutput.log lists them all).", 1);
    }

    static void Settings(IGUIElementDrawer ui)
    {
        var placeTip = new UITooltip("Back in place", "Puts the QoL panel back on the right and the Shortcuts box beside the part panel.");
        ui.Button("Put the QoL panel and Shortcuts box back in place", Ui.Callback(() =>
        {
            if (Plugin.PanelPosition != null) Plugin.PanelPosition.Value = "";
            if (Plugin.ShortcutsPosition != null) Plugin.ShortcutsPosition.Value = "";
            QolPanel.Close();
        }), ref placeTip);
        // Labels fit the game's label column (about 14 characters for a toggle, 17 for a slider); tooltips say the rest.
        Toggle(ui, Plugin.ShowHotkeys, "Hotkeys box", "The box listing the editing keys, beside a hand-made structure's panel (its key toggles it too).");
        Toggle(ui, Plugin.RotationAngle, "Rotation angle", "While turning a part or points with the game's rotation tool, the angle turned so far shows beside the mouse, in the game's snap steps when snap is on.");
        Toggle(ui, Plugin.PartMassMarkers, "Mass markers", "Each part's blue mass marker while the editor's COM view filter is on.");
        Toggle(ui, Plugin.RelativeSnap, "Relative snap", "Snapping a move moves the points in whole grid steps from where they start, instead of putting each point on the grid: off-grid shapes keep their shape.");
        ui.InfoField("Rotation snap 0 keeps the game's own step. Light strengths are in percent of the sun.", 1);
        Slider(ui, Plugin.RotationSnap, "Rotation snap (°)", 0, 45, 0.5f);
        Slider(ui, Plugin.HiddenPartOpacity, "Hide opacity (%)", 0, 100, 5, IsolateView.RefreshOpacity);
        Slider(ui, Plugin.FlashlightPercent, "Flashlight (%)", 5, 300, 5);
        Slider(ui, Plugin.FullbrightPercent, "Fullbright (%)", 1, 100, 1);
        if (Plugin.BackupsKept is { } backups)
        {
            var change = Ui.FloatCallback(v => backups.Value = (int)MathF.Round(v));
            keepFloats.Add(change);
            ui.Slider("Backups (0: all)", backups.Value, 0, 500, change);
        }
        Toggle(ui, Plugin.StopNaNs, "Black box fix", "On some graphics cards, smoke and fire show black boxes: bad pixels that bloom and anti-aliasing smear. This turns on the cameras' Stop NaNs, which removes them first. Costs a little GPU time.");
        Toggle(ui, Plugin.RecordDrives, "Record drives", "Diagnostics: writes your vehicle's drivetrain, every physics step, to BepInEx\\SprocketQoL-drives while you drive.");
        ui.Header("View");
        MeshTools.DrawViewOptions(ui, keepOther.Add);
    }

    static void Toggle(IGUIElementDrawer ui, ConfigEntry<bool>? entry, string label, string tooltip)
    {
        if (entry == null) return;
        var change = Ui.BoolCallback(v => entry.Value = v);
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
