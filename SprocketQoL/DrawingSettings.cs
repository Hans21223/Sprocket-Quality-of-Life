using HarmonyLib;
using Sprocket.UI;
using Sprocket.Vehicles.PlateStructures.Design;
using Sprocket.Vehicles.Turrets.Editor;
using Sprocket.Vehicles.Cannons.Editor;
using Sprocket.Vehicles.Cannons;

namespace SprocketQoL;

[HarmonyPatch]
public static class DrawingSettings
{
    internal static void Structure(PlateStructureEditor __instance, Panel layout) => Draw(layout, () => __instance.RequestRedraw());
    internal static void Ring(TurretRingEditor __instance, Panel layout) => Draw(layout, () => __instance.RequestRedraw());
    internal static void Cannon(CannonEditor __instance, Panel layout) => Draw(layout, () => __instance.RequestRedraw(), __instance.Component);

    internal static string GunKey(Cannon gun) => GunAnnotationPreferences.Key(gun.Vehicle?.DesignInfo?.Name, (int)gun.VehicleObject.VUID);

    static string? cachedLimits;
    static GunAnnotationPreferences gunLimits = new(null);

    static void Draw(Panel layout, Action redraw, Cannon? gun = null) => Ui.Inspector("Drawing sheet settings", layout, () =>
    {
        var ui = Ui.Drawer(layout);
        if (ui == null) return;
        void Toggle(string label, bool value, Action<bool> set, string help) =>
            ui.ToggleField(label, value, Ui.BoolCallback(v => { set(v); redraw(); }), help);

        Ui.Section(layout, "Drawing sheet");
        ui.InfoField($"Press {Keybinds.Shown("drawing")} to export drawing sheets to your Photos folder. Settings save automatically.", 2);

        bool lines = !(Plugin.DrawingNoWireframe?.Value ?? false);
        // Labels fit the game's label column (about 14 characters); the tooltip says the rest.
        Toggle("Drawing lines", lines,
            v => { if (Plugin.DrawingNoWireframe != null) Plugin.DrawingNoWireframe.Value = !v; },
            "Add outlines or wireframe to colour and see-through sheets. Turn off for clean renders (lines-only and blue blueprint still keep lines).");
        ui.Slider("Line strength (%)", Plugin.DrawingIntensity?.Value ?? 100, 0, 100,
            Ui.FloatCallback(v => { if (Plugin.DrawingIntensity != null) Plugin.DrawingIntensity.Value = MathF.Round(v); }));
        if (!lines) ui.InfoField("Line strength still applies to lines-only and blue blueprint sheets.", 1);
        // Shown either way: it also picks the lines-only sheet's lines.
        Toggle("Clean outlines", Plugin.DrawingColourOutline?.Value ?? true,
            v => { if (Plugin.DrawingColourOutline != null) Plugin.DrawingColourOutline.Value = v; },
            "Draw clean part outlines and sharp edges instead of full mesh wireframe on lines-only, colour, and blue blueprint sheets.");
        if (lines)
        {
            Toggle("Silhouette", Plugin.DrawingSeeThroughOutline?.Value ?? true,
                v => { if (Plugin.DrawingSeeThroughOutline != null) Plugin.DrawingSeeThroughOutline.Value = v; },
                "Draw only the outer vehicle silhouette over the see-through interior instead of full wireframe.");
        }

        Toggle("Gun elevation", Plugin.DrawingElevation?.Value ?? false,
            v => { if (Plugin.DrawingElevation != null) Plugin.DrawingElevation.Value = v; },
            "Side view: show dashed gun elevation and depression limits from the laying drive.");
        Toggle("Gun traverse", Plugin.DrawingTraverse?.Value ?? false,
            v => { if (Plugin.DrawingTraverse != null) Plugin.DrawingTraverse.Value = v; },
            "Top view: show dashed left/right gun traverse limits (great for casemates; excludes turret rotation).");
        Toggle("Turret arc", Plugin.DrawingTurretTraverse?.Value ?? false,
            v => { if (Plugin.DrawingTurretTraverse != null) Plugin.DrawingTurretTraverse.Value = v; },
            "Top view: show turret rotation limits (unrestricted turrets show a 360-degree circle).");
        if (gun != null)
        {
            string stored = Plugin.DrawingHiddenGunLimits?.Value ?? "[]";
            if (cachedLimits != stored) { gunLimits = new(stored); cachedLimits = stored; }
            string key = GunKey(gun);
            if (key.Length > 0)
                Toggle("Include gun", gunLimits.Shows(key), show =>
                {
                    // Re-read here so a delayed inspector callback cannot overwrite another gun's choice.
                    var choices = new GunAnnotationPreferences(Plugin.DrawingHiddenGunLimits?.Value);
                    choices.Set(key, show);
                    if (Plugin.DrawingHiddenGunLimits != null) Plugin.DrawingHiddenGunLimits.Value = choices.Serialize();
                }, "Include this gun in movement-limit annotations above (the gun itself always stays drawn). Saved per design.");
        }

        bool blue = Plugin.DrawingBlue?.Value ?? false;
        Toggle("Blue blueprint", blue,
            v => { if (Plugin.DrawingBlue != null) Plugin.DrawingBlue.Value = v; },
            "Also export a white-on-blue blueprint sheet.");
        if (blue)
        {
            bool grid = Plugin.DrawingGrid?.Value ?? false;
            Toggle("Blueprint grid", grid,
                v => { if (Plugin.DrawingGrid != null) Plugin.DrawingGrid.Value = v; },
                "Add a faint grid behind the blue blueprint (0.25 m minor squares, 1 m major lines).");
            if (grid)
                ui.Slider("Grid strength (%)", Plugin.DrawingGridIntensity?.Value ?? 20, 0, 100,
                    Ui.FloatCallback(v => { if (Plugin.DrawingGridIntensity != null) Plugin.DrawingGridIntensity.Value = MathF.Round(v); }));
        }
    });
}
