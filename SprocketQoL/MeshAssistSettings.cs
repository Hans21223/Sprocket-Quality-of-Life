using BepInEx.Configuration;

namespace SprocketQoL;

/// Optional additions to native picking and the hold-to-apply movement assistant.
internal static class MeshAssistSettings
{
    internal static ConfigEntry<bool>? HoverHighlight, CyclePicking, CrossPartTargets, EdgeSurfaceTargets, FaceSurfaceTargets;
    internal static void Load(ConfigFile config)
    {
        MeshSelection.LoadStorage(BepInEx.Paths.BepInExRootPath);
        HoverHighlight = config.Bind("Selection", "Highlight hovered target", true, "Highlight the point or edge that a click will select.");
        CyclePicking = config.Bind("Selection", "Cycle overlapping targets", true, "Press the Cycle selection key to switch between overlapping points or edges near your cursor.");
        CrossPartTargets = config.Bind("Build assist", "Other part targets", false, "Allow snap suggestions from other plate structures on the vehicle.");
        EdgeSurfaceTargets = config.Bind("Build assist", "Closest edge points", true, "Suggest the closest point anywhere along a nearby edge.");
        FaceSurfaceTargets = config.Bind("Build assist", "Closest face points", false, "Suggest the closest point on a nearby face. Hold Apply prediction to snap.");
    }
}
