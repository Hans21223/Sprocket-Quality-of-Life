namespace SprocketQoL;

/// Pure part-visibility state machine shared by F2 (Hide selected), F3 (Isolate selected) and F4 (Show all).
internal sealed class PartVisibilityState
{
    internal enum IsolateResult { NoOp, Cleared, Isolated, NothingToHide }

    readonly HashSet<int> hidden = new();

    internal IReadOnlySet<int> Hidden => hidden;
    internal bool HasHidden => hidden.Count > 0;
    internal bool IsHidden(int vuid) => hidden.Contains(vuid);

    /// Stackably hides the given part VUIDs without unhiding any previously hidden parts.
    /// Returns the number of newly hidden parts.
    internal int HideSelected(IEnumerable<int> selected)
    {
        int added = 0;
        foreach (int id in selected)
            if (hidden.Add(id)) added++;
        return added;
    }

    /// Isolates the selected parts by hiding every other part in the design.
    /// If the exact same set is already isolated (or nothing is selected while parts are hidden), clears all hidden parts.
    internal IsolateResult IsolateSelected(IEnumerable<int> allParts, IEnumerable<int> selected)
    {
        var keep = selected.ToHashSet();
        if (keep.Count == 0)
        {
            if (hidden.Count > 0) { hidden.Clear(); return IsolateResult.Cleared; }
            return IsolateResult.NoOp;
        }
        var targetHidden = new HashSet<int>();
        foreach (int id in allParts)
            if (!keep.Contains(id)) targetHidden.Add(id);
        if (targetHidden.Count == 0)
        {
            if (hidden.Count > 0) { hidden.Clear(); return IsolateResult.Cleared; }
            return IsolateResult.NothingToHide;
        }
        if (hidden.SetEquals(targetHidden))
        {
            hidden.Clear();
            return IsolateResult.Cleared;
        }
        hidden.Clear();
        hidden.UnionWith(targetHidden);
        return IsolateResult.Isolated;
    }

    /// Unhides all parts. Returns true if anything was hidden.
    internal bool ShowAll()
    {
        if (hidden.Count == 0) return false;
        hidden.Clear();
        return true;
    }

    internal static float ClampOpacity(float percent) =>
        float.IsFinite(percent) ? Math.Clamp(percent, 0f, 100f) : 0f;

    internal static bool IsGhostMode(float percent) => ClampOpacity(percent) > 0f;

    internal static float OpacityAlpha(float percent) => ClampOpacity(percent) / 100f;

    /// Upgrades the pre-1.12.2 default isolate binding ("NumpadDivide") to "F3" so upgrading users get F3 automatically.
    internal static string MigrateIsolateKey(string? current) =>
        string.Equals(current?.Trim(), "NumpadDivide", StringComparison.OrdinalIgnoreCase) ? "F3" : (current ?? "");
}
