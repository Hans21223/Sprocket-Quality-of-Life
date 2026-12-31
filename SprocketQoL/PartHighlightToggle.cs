using Il2CppInterop.Runtime;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;

namespace SprocketQoL;

/// Toggles Sprocket's HDRP yellow selection/hover outline and diagonal stripe overlay on parts
/// without affecting clicking or part selection.
internal static class PartHighlightToggle
{
    static readonly Dictionary<IntPtr, (CustomPass Pass, bool OriginalEnabled)> savedPasses = new();
    static bool lastHidden;
    static bool loggedPasses;
    static bool sessionInitialized;
    static float nextScan;

    internal static void ApplyNow()
    {
        nextScan = 0f;
        Apply(forceScan: true);
    }

    internal static void Tick()
    {
        if (!sessionInitialized)
        {
            sessionInitialized = true;
            if (Plugin.HidePartHighlight?.Value == true)
                Plugin.HidePartHighlight.Value = false;
        }
        bool hide = Plugin.HidePartHighlight?.Value == true;
        if (hide != lastHidden)
        {
            Apply(forceScan: true);
            return;
        }
        if (hide && savedPasses.Count == 0 && Time.unscaledTime >= nextScan)
        {
            nextScan = Time.unscaledTime + 2f;
            Apply(forceScan: true);
        }
    }

    internal static void LeftEditor()
    {
        RestoreAll();
        savedPasses.Clear();
        lastHidden = false;
        loggedPasses = false;
        nextScan = 0f;
    }

    static void Apply(bool forceScan)
    {
        bool hide = Plugin.HidePartHighlight?.Value == true;
        lastHidden = hide;

        if (forceScan || (hide && savedPasses.Count == 0))
            ScanPasses();

        var dead = new List<IntPtr>();
        foreach (var (ptr, entry) in savedPasses)
        {
            try
            {
                if (entry.Pass == null) { dead.Add(ptr); continue; }
                entry.Pass.enabled = hide ? false : entry.OriginalEnabled;
            }
            catch { dead.Add(ptr); }
        }
        foreach (var ptr in dead) savedPasses.Remove(ptr);
    }

    static void RestoreAll()
    {
        foreach (var entry in savedPasses.Values)
        {
            try
            {
                if (entry.Pass != null) entry.Pass.enabled = entry.OriginalEnabled;
            }
            catch { }
        }
    }

    static void ScanPasses()
    {
        var objects = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<CustomPassVolume>());
        if (objects == null) return;

        var matchedNames = new List<string>();
        for (int i = 0; i < objects.Length; i++)
        {
            var vol = objects[i]?.TryCast<CustomPassVolume>();
            if (vol == null || vol.customPasses == null) continue;
            string volName = vol.name ?? "";
            bool volMatches = MatchesHighlightName(volName);

            for (int j = 0; j < vol.customPasses.Count; j++)
            {
                var pass = vol.customPasses[j];
                if (pass == null) continue;
                string passName = pass.name ?? "";
                if (!volMatches && !MatchesHighlightName(passName)) continue;
                if (!savedPasses.ContainsKey(pass.Pointer))
                    savedPasses[pass.Pointer] = (pass, pass.enabled);
                matchedNames.Add($"{volName}/{passName}");
            }
        }

        if (!loggedPasses && matchedNames.Count > 0)
        {
            loggedPasses = true;
            Plugin.ModLog.LogInfo($"Hide part highlight: matched {matchedNames.Count} HDRP pass(es): {string.Join(", ", matchedNames.Distinct())}");
        }
    }

    internal static bool MatchesHighlightName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        return name.Contains("Highlight", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Outline", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Select", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Hover", StringComparison.OrdinalIgnoreCase);
    }
}
