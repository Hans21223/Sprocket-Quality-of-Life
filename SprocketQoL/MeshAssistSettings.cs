using BepInEx.Configuration;

namespace SprocketQoL;

/// Optional additions to native picking and the hold-to-apply movement assistant.
internal static class MeshAssistSettings
{
    internal static ConfigEntry<bool>? HoverHighlight, CyclePicking, CrossPartTargets, EdgeSurfaceTargets, FaceSurfaceTargets;
    internal static ConfigEntry<bool>? FrontDepthPriority, ThroughPlateCycle, AltScrollCycle, RespectOtherParts, PartOverlapCycle, HoverSnapTether;
    internal static void Load(ConfigFile config)
    {
        MeshSelection.LoadStorage(BepInEx.Paths.BepInExRootPath);
        HoverHighlight = config.Bind("Selection", "Highlight hovered target", true, "Highlight the point or edge that a click will select.");
        CyclePicking = config.Bind("Selection", "Cycle overlapping targets", true, "Press the Cycle selection key to switch between overlapping points or edges near your cursor.");
        FrontDepthPriority = config.Bind("Selection", "Front depth priority", true, "Prefer foreground vertices and edges over distant background geometry inside the click radius.");
        ThroughPlateCycle = config.Bind("Selection", "Through-plate depth cycle", true, "Allow Cycle selection to step behind front plates (vertices, edges, faces) without turning on global X-Ray.");
        AltScrollCycle = config.Bind("Selection", "Alt + Scroll depth cycle", true, "Hold Alt and scroll the mouse wheel while hovering overlapping targets to cycle depth layers.");
        RespectOtherParts = config.Bind("Selection", "Respect other parts occlusion", true, "Prevent clicking mesh vertices hidden behind other vehicle parts (turret, mantlet, add-ons) unless cycled or in X-Ray.");
        PartOverlapCycle = config.Bind("Selection", "Cycle overlapping parts", true, "Press Cycle selection in Part mode to cycle through overlapping or interior vehicle parts under the cursor.");
        HoverSnapTether = config.Bind("Selection", "Cursor snap tether", true, "Draw a subtle line from the cursor to the exact snapped vertex or edge target.");
        CrossPartTargets = config.Bind("Build assist", "Other part targets", false, "Allow snap suggestions from other plate structures on the vehicle.");
        EdgeSurfaceTargets = config.Bind("Build assist", "Closest edge points", true, "Suggest the closest point anywhere along a nearby edge.");
        FaceSurfaceTargets = config.Bind("Build assist", "Closest face points", false, "Suggest the closest point on a nearby face. Hold Apply prediction to snap.");
    }
}
