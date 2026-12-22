using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Sprocket.UI;
using UnityEngine.Events;

namespace SprocketQoL;

/// Quality of Life: small editor improvements, each one a section in the game's own inspector panels.
[BepInPlugin("local.sprocket.qol", "Quality of Life", Version)]
[BepInDependency(ModApi.Guid, BepInDependency.DependencyFlags.SoftDependency)] // Sprocket Mod API, if installed (ModApi.cs)
public sealed class Plugin : BasePlugin
{
    internal const string Version = "1.13.3";
    internal static ManualLogSource ModLog = null!;
    internal static ConfigEntry<bool>? AutoUpdate;
    internal static ConfigEntry<string>? Folded;
    internal static ConfigEntry<bool>? ShowHotkeys;
    internal static ConfigEntry<bool>? SlidePanel, SlideAfterCut;
    internal static ConfigEntry<bool>? RotationAngle;
    internal static ConfigEntry<bool>? TurretPreview, TurretPreviewAlways;
    internal static ConfigEntry<bool>? PartMassMarkers;
    internal static ConfigEntry<bool>? DrawingNoWireframe;
    internal static ConfigEntry<bool>? DrawingSeeThroughOutline;
    internal static ConfigEntry<bool>? DrawingColourOutline;
    internal static ConfigEntry<float>? DrawingIntensity;
    internal static ConfigEntry<bool>? DrawingElevation, DrawingTraverse, DrawingBlue, DrawingTurretTraverse;
    internal static ConfigEntry<bool>? DrawingGrid;
    internal static ConfigEntry<float>? DrawingGridIntensity;
    internal static ConfigEntry<string>? DrawingHiddenGunLimits;
    internal static ConfigEntry<float>? HiddenPartOpacity, FlashlightPercent, FullbrightPercent, UiScalePercent;
    internal static ConfigEntry<int>? BackupsKept;
    internal static ConfigEntry<float>? RotationSnap;
    internal static ConfigEntry<bool>? MirrorMerge, MirrorSplit, MirrorRivets, TurretMirror, RelativeSnap;
    internal static ConfigEntry<bool>? RivetPreview, RivetSnap, HidePartHighlight;
    internal static ConfigEntry<bool>? LegacyToolMode, InteractiveToolDrag, ToolAdjustPopups;
    internal static ConfigEntry<bool>? BetterMeshPicking, HoverMeasurements;
    internal static ConfigEntry<float>? MeshPickRadius;
    internal static ConfigEntry<float>? MeshSurfaceAllowance;
    internal static ConfigEntry<float>? DesignerCameraPercent;
    internal static ConfigEntry<bool>? PredictiveBuild, PredictEdgeMidpoints, PredictFaceCentres;
    internal static ConfigEntry<float>? PredictionRadius;
    internal static ConfigEntry<bool>? RecordDrives, StopNaNs;
    internal static ConfigEntry<string>? PanelMode, PanelPosition, ShortcutsPosition;
    internal static ConfigEntry<string>? PhotoResolution, PhotoMethod;
    internal static ConfigEntry<string>? MenuOpens, MenuButton, MenuHidden;
    public override void Load()
    {
        ModLog = Log;
        PhotoResolution = Config.Bind("Photo", "Resolution", "Screen", new ConfigDescription(
            "F8 photo size on the long edge: Screen, 2K (2560), 4K (3840), 6K (5760), or 8K (7680). Keeps your camera aspect ratio.",
            new AcceptableValueList<string>(PhotoOutput.Resolutions)));
        PhotoMethod = Config.Bind("Photo", "Capture method", "Render", new ConfigDescription(
            "Render captures the scene directly at the chosen size for extra detail. Upscale stretches the normal screen capture.",
            new AcceptableValueList<string>(PhotoOutput.Methods)));
        DrawingNoWireframe = Config.Bind("Drawing sheet", "No wireframe", false, "Hide line overlays on F9 colour and see-through sheets. Does not affect the lines-only sheet.");
        DrawingSeeThroughOutline = Config.Bind("Drawing sheet", "See-through outline only", true, "Draw only the outer silhouette on the see-through sheet instead of full wireframe lines.");
        DrawingColourOutline = Config.Bind("Drawing sheet", "Colour outline only", true, "Draw clean part outlines and sharp edges instead of full wireframe triangulation on lines-only, colour, and blue blueprint sheets.");
        DrawingIntensity = Config.Bind("Drawing sheet", "Wireframe intensity percent", 100f, "Line opacity on F9 drawing sheets (0 to 100%). Paint, dimensions, and text stay full strength.");
        DrawingElevation = Config.Bind("Drawing sheet", "Gun elevation and depression", false, "Show dashed gun elevation and depression limits in the side view.");
        DrawingTraverse = Config.Bind("Drawing sheet", "Gun traverse", false, "Show dashed left/right gun traverse limits in the top view (useful for casemates).");
        DrawingTurretTraverse = Config.Bind("Drawing sheet", "Turret rotation", false, "Show turret rotation limits in the top view (full rotation shows as a 360-degree circle).");
        DrawingBlue = Config.Bind("Drawing sheet", "Blue blueprint", false, "Also save a white-on-blue blueprint sheet.");
        DrawingGrid = Config.Bind("Drawing sheet", "Blueprint grid", false, "Add a faint square grid behind the blue blueprint (0.25 m minor squares, 1 m major lines).");
        DrawingGridIntensity = Config.Bind("Drawing sheet", "Grid intensity percent", 20f, "Brightness of the blue blueprint background grid (0 to 100%).");
        DrawingHiddenGunLimits = Config.Bind("Drawing sheet", "Hidden gun limits", "[]", "Guns excluded from drawing sheet limit annotations (managed via 'Include gun' in the cannon panel).");
        Folded = Config.Bind("Panels", "Folded sections", "", "Collapsed Quality of Life panel sections, separated by |.");
        ShowHotkeys = Config.Bind("Panels", "Show hotkeys box", true, "Show the Shortcuts box beside editable structure panels (F1 toggles it).");
        AutoUpdate = Config.Bind("Updates", "Automatic updates", true, "Automatically check GitHub for newer Quality of Life releases on startup and install them for the next launch.");
        TurretPreview = Config.Bind("Editor", "Turret preview", true, "Show turret turning range, gun elevation arc, and hull clearance (green = clear, red = collision) when a turret or gun is selected.");
        TurretPreviewAlways = Config.Bind("Editor", "Turret preview always on", false, "Always show turret previews for every turret, not just the selected one.");
        RotationAngle = Config.Bind("Editor", "Rotation angle", true, "Show the current rotation angle next to the cursor while rotating parts or points.");
        SlidePanel = Config.Bind("Panels", "Slide panel", true, "Show a small popup after an edge slide to tweak amount, Even, Flip, and Clamp (Sprocket 0.2.57+).");
        SlideAfterCut = Config.Bind("Editor", "Slide after cut", true, "Immediately slide a single loop cut after creating it (Sprocket 0.2.57+).");
        LegacyToolMode = Config.Bind("Editor", "Legacy tool mode", false, "Use instant one-click mesh tools without live drag editing or floating adjust popups.");
        InteractiveToolDrag = Config.Bind("Editor", "Interactive tool drag", true, "Preview and adjust Bevel, Smooth Edge, Fillet, Inset, Extrude, and Loop Cut by dragging the mouse before applying.");
        ToolAdjustPopups = Config.Bind("Panels", "Tool adjust popups", true, "Show a compact floating adjust popup after applying mesh tools so you can fine-tune width, segments, cuts, or direction.");
        PartMassMarkers = Config.Bind("Panels", "Show part mass markers", true, "Show per-part blue mass markers when the editor's COM view filter is on.");
        HiddenPartOpacity = Config.Bind("Panels", "Hidden part opacity", 0f, new ConfigDescription(
            "Visibility of parts hidden with F2 or F3 (0% = completely invisible, 1-100% = see-through ghost, still click-through).",
            new AcceptableValueRange<float>(0f, 100f)));
        HidePartHighlight = Config.Bind("Panels", "Hide part highlight", false, "Hide the yellow selection and hover outline/stripe overlay on parts in the vehicle editor.");
        FlashlightPercent = Config.Bind("Panels", "Flashlight brightness", 80f, "Flashlight (F6) brightness as a percentage of sunlight.");
        FullbrightPercent = Config.Bind("Panels", "Fullbright brightness", 25f, "Fullbright (F7) light brightness as a percentage of sunlight.");
        RotationSnap = Config.Bind("Editor", "Rotation snap (degrees)", 0f, "Custom rotation snap step in degrees when rotation snap is on (0 uses Sprocket's default).");
        MirrorMerge = Config.Bind("Editor", "Mirror merge", true, "When Mirror is on, Merge (M) also merges the matching points on the other side.");
        MirrorSplit = Config.Bind("Editor", "Mirror split", true, "When Mirror is on, Split also cuts the matching edge on the other side.");
        MirrorRivets = Config.Bind("Editor", "Mirror rivets", true, "With Mirror on, adding, moving, or deleting rivets also mirrors the edit on the opposite side.");
        RivetPreview = Config.Bind("Editor", "Rivet preview", true, "Show a live preview of rivet lines, rivet spacing dots, mirrored lines, and length/count while placing or moving rivets.");
        RivetSnap = Config.Bind("Editor", "Rivet snap", true, "Snap rivet lines to straight angles (0°/45°/90°), nearby rivets, or parallel plate edges while placing or moving rivets. Hold Alt to temporarily disable snap.");
        TurretMirror = Config.Bind("Editor", "Turret mirror", true, "Keep mirrored turrets synced as you build and move them. Turn off to build asymmetric turret pairs.");
        RelativeSnap = Config.Bind("Editor", "Relative snap", false, "Move snapped points in grid steps from their starting position instead of snapping them onto the world grid.");
        BetterMeshPicking = Config.Bind("Selection", "Better point and edge picking", true,
            "Select the closest visible point or edge to your cursor instead of accidentally grabbing distant ones behind a face.");
        HoverMeasurements = Config.Bind("Selection", "Hover measurements", true,
            "Show edge length (mm) and face slope angle (°) next to the cursor while hovering over a structure.");
        MeshPickRadius = Config.Bind("Selection", "Click radius (pixels)", 12f, new ConfigDescription(
            "How close your cursor needs to be to click a point or edge, in screen pixels (stays consistent when zooming).",
            new AcceptableValueRange<float>(4, 30)));
        MeshSurfaceAllowance = Config.Bind("Selection", "Surface allowance (mm)", MeshPicking.DefaultSurfaceAllowanceMm, new ConfigDescription(
            "How far behind a plate (in mm) you can still click a nearby seam point or edge without X-ray. 0 = visible only.",
            new AcceptableValueRange<float>(0, MeshPicking.MaxSurfaceAllowanceMm)));
        PredictiveBuild = Config.Bind("Build assist", "Advanced predictive mode", false,
            "Preview nearby snap targets while moving points, edges, or faces. Hold the Apply prediction key (N by default) to snap.");
        PredictionRadius = Config.Bind("Build assist", "Suggestion radius (pixels)", 14f, new ConfigDescription(
            "Screen distance (in pixels) within which nearby snap targets are suggested.", new AcceptableValueRange<float>(4, 40)));
        PredictEdgeMidpoints = Config.Bind("Build assist", "Suggest edge midpoints", true, "Suggest the midpoint of nearby edges as snap targets.");
        PredictFaceCentres = Config.Bind("Build assist", "Suggest face centres", true, "Suggest the centre of nearby faces as snap targets.");
        BackupsKept = Config.Bind("Backups", "Backups kept", 50, "Number of automatic design backups to keep in BepInEx\\SprocketQoLBackups (0 = keep all).");
        UiScalePercent = Config.Bind("Graphics", "UI scale (percent)", 100f, "Scale Sprocket's menus, panels, and QoL windows (in percent).");
        DesignerCameraPercent = Config.Bind("Editor", "Camera speed (percent)", 100f, new ConfigDescription(
            "Scale builder camera look, pan, and zoom speed from 1% to 100% for finer control.", new AcceptableValueRange<float>(1, 100)));
        StopNaNs = Config.Bind("Graphics", "Black box fix", true, "Fix black boxes caused by smoke and fire on some GPUs (enables Stop NaNs on cameras; slight GPU cost).");
        RecordDrives = Config.Bind("Diagnostics", "Record drives", false, "Log drivetrain physics data to BepInEx\\SprocketQoL-drives while driving (for troubleshooting).");
        PanelMode = Config.Bind("Panels", "QoL panel", "Automatic", "Fallback QoL side panel: Automatic (only if game panels can't be hooked), Always, or Off.");
        PanelPosition = Config.Bind("Panels", "QoL panel position", "", "Saved screen position of the QoL panel (empty = default right side).");
        ShortcutsPosition = Config.Bind("Panels", "Shortcuts box position", "", "Saved screen position of the Shortcuts box (empty = beside the part panel).");
        MenuOpens = Config.Bind("Right-click menu", "Opens with", "Ctrl", new ConfigDescription(
            "Modifier key held with the quick menu mouse button (without dragging): Ctrl, Alt, Shift, or Off.",
            new AcceptableValueList<string>(RightClickMenu.Holds)));
        MenuButton = Config.Bind("Right-click menu", "Mouse button", "Left", new ConfigDescription(
            "Mouse button held with the modifier key to open the quick menu: Left, Right, or Middle.",
            new AcceptableValueList<string>(RightClickMenu.Buttons)));
        MenuHidden = Config.Bind("Right-click menu", "Hidden items", "", "Right-click menu items hidden by the user (Section/Item, separated by |).");
        ToolSettings.Load(Config);
        MeshTools.RegisterPrecisionSettings();
        ToolSettings.RegisterFields(typeof(HoleQuality), "Holes", "segments", "sizePercent", "cardinalPoints", "holeFill", "holePerFace");
        ToolSettings.RegisterFields(typeof(ShapeTools), "Shape tools", "keepCutter", "rectangleBox", "fill", "clothCell", "clothStiffness", "clothNet", "netHole", "netHoleMm", "landsOn", "scatterCount", "scatterUp");
        WorkshopLibrary.Initialize(Paths.BepInExRootPath);
        CommandPalette.Register(MeshTools.PrecisionCommands);
        MeshAssistSettings.Load(Config);
        Keybinds.Load(Config);
        ModOptions.Register();
        ShareWithModApi();
        AddComponent<DesignEditor>();
        AddComponent<DriveRecorder>();
        var harmony = new Harmony("local.sprocket.qol");
        var features = new[] { typeof(InspectorSection), typeof(MassMarkers), typeof(TurretDriveRepair), typeof(TurretMotorLifecycle), typeof(ShapeTools), typeof(RestoreSection), typeof(UndoStepLifetime), typeof(HoleQuality), typeof(MeshTools), typeof(MeshSelection), typeof(BuildAssist), typeof(WorkshopLibrary), typeof(MergeFaces), typeof(Hotkeys), typeof(TurretCopy), typeof(GunLength), typeof(GearSpeeds), typeof(PartPaint), typeof(PartPaint.SavedPaintLoad), typeof(ImageAddresses), typeof(DrawingSheet.NoHover), typeof(DrawingSettings), typeof(RotationSnap), typeof(MirrorMerge), typeof(MirrorSplit), typeof(ObjTransfer), typeof(ModOptions), typeof(NativePanels), typeof(RightClickMenu), typeof(PlayReport) };
        features = features.Concat(new[] { typeof(CommandPalette), typeof(PartPatterns), typeof(CameraPrecision), typeof(MirrorRivets), typeof(RivetAssist), typeof(IsolateView) }).ToArray();
        // One hook at a time: a game method a game update removed turns off that hook only (Mod Options > Compatibility).
        foreach (var feature in features) Hooks.Attach(harmony, feature);
        // The engine panel's class moved assembly in Sprocket 0.2.56: found while the game runs (EngineEditor), not named.
        Hooks.AttachPostfix(harmony, nameof(GearSpeeds), EngineEditor.Type, "CombustionEngineComponentEditor", "OnComponentRebuilt", AccessTools.Method(typeof(GearSpeeds), nameof(GearSpeeds.EngineChanged)));
        Hooks.AttachPostfix(harmony, nameof(NativePanels), EngineEditor.Type, "CombustionEngineComponentEditor", "OnGUI", AccessTools.Method(typeof(NativePanels), nameof(NativePanels.Engine)));
        // The game's edge and vertex slide exists from Sprocket 0.2.57 (experimental): found while the game runs.
        SlideAssist.Attach(harmony);
        PanelSections.Register();
        try { Updater.Start(typeof(Plugin).Assembly.Location, Paths.GameRootPath, Version, UnityEngine.Application.version); }
        catch (Exception ex) { Log.LogWarning($"QOL_UPDATE couldn't start: {ex.Message}"); }
        if (Hooks.Failures.Any()) Log.LogWarning("Quality of Life: " + Hooks.Summary());
        else Log.LogInfo("Quality of Life: " + Hooks.Summary());
        Log.LogInfo("Quality of Life loaded: Turret to Add-on, Merge add-ons, Cut with add-on, Hole quality, Merge faces, Mesh tools, Hotkeys, Turret copy, Part visibility (F2/F3/F4), Gun length, Speed & acceleration, High-res photo (F8), Drawing sheet (F9), Own paint, Bridge, Circle, Mirror helpers, Rotation snap, OBJ export / import (F10).");
    }

    /// The settings on QoL's page in the Sprocket Mod API's Mod menu, when the API is installed. The keys are in its
    /// keybinding window (Keybinds); what QoL keeps for itself (positions, folds, gun choices) stays off the page.
    void ShareWithModApi()
    {
        var own = new HashSet<string> { "Panels/Folded sections", "Panels/QoL panel position", "Panels/Shortcuts box position", "Drawing sheet/Hidden gun limits" };
        ModApi.ShareConfig(Log, Config, "Quality of Life",
            include: d => d.Section != "Keybinds" && !own.Contains(d.Section + "/" + d.Key),
            range: d => (d.Section + "/" + d.Key) switch
            {
                "Drawing sheet/Wireframe intensity percent" or "Drawing sheet/Grid intensity percent" => (0, 100, 5),
                "Panels/Hidden part opacity" => (0, 100, 5),
                "Panels/Flashlight brightness" => (0, 200, 5),
                "Panels/Fullbright brightness" => (0, 100, 5),
                "Editor/Rotation snap (degrees)" => (0, 45, 0.5),
                "Editor/Camera speed (percent)" => (1, 100, 1),
                "Selection/Click radius (pixels)" => (4, 30, 1),
                "Selection/Surface allowance (mm)" => (0, 5, 0.5),
                "Build assist/Suggestion radius (pixels)" => (4, 40, 1),
                "Backups/Backups kept" => (0, 500, 10),
                "Graphics/UI scale (percent)" => (50, 200, 5),
                _ => null,
            },
            choices: d => d.Section == "Panels" && d.Key == "QoL panel" ? new[] { ("Automatic", "Automatic"), ("Always", "Always"), ("Off", "Off") } : null);
    }
}
