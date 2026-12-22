namespace SprocketQoL;

public enum ObjExportCategory
{
    Hull, Turrets, Addons
}

/// Only player-built freeform plate structures may be exported to OBJ.
/// Base-game prebuilt models (engines, tracks, wheels, guns, crew, fittings, decals, etc.) are always excluded.
public static class ObjExportPolicy
{
    public static bool IsPlayerStructure(IEnumerable<string?> componentIds) =>
        componentIds.Any(c => string.Equals(c, "plateStructure", StringComparison.Ordinal));

    public static bool DefaultIncluded(ObjExportCategory category) => true;

    public static ObjExportCategory? Classify(IEnumerable<string?> componentIds, bool isVehicleRoot)
    {
        var components = componentIds.Where(c => c != null).ToHashSet(StringComparer.Ordinal);
        if (!components.Contains("plateStructure")) return null;
        if (isVehicleRoot) return ObjExportCategory.Hull;
        if (components.Contains("turret") || components.Contains("turretRing") || components.Contains("traverseMotor"))
            return ObjExportCategory.Turrets;
        return ObjExportCategory.Addons;
    }
}
