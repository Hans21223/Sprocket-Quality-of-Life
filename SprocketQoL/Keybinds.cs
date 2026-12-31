using BepInEx.Configuration;
using UnityEngine.InputSystem;

namespace SprocketQoL;

/// Every Quality of Life key, changeable in the QoL settings window (F11, or the main menu's Quality of Life button)
/// and saved in the config file's [Keybinds] section as text: a key name such as F9, P or Numpad1, with Ctrl+, Shift+
/// or Alt+ in front if it needs them. Empty: no key.
internal static class Keybinds
{
    internal sealed record Bind(string Id, string Group, string Name, string Default);

    internal static readonly Bind[] All =
    {
        new("menu", "Quality of Life", "QoL keys window", "F11"),
        new("workshop", "Quality of Life", "Open QoL Workshop", "Ctrl+Shift+Space"),
        new("commandSearch", "Quality of Life", "Search tools", "Ctrl+Space"),
        new("paintBrush", "Quality of Life", "Paint Brush & Part Paint Studio", "Alt+P"),
        new("hotkeys", "Panels", "Toggle shortcuts box", "F1"),
        new("hideParts", "View", "Hide selected parts", "F2"),
        new("isolate", "View", "Isolate selected parts", "F3"),
        new("showAllParts", "View", "Show all hidden parts", "F4"),
        new("shadows", "Lighting", "Shadows", "F5"),
        new("flashlight", "Lighting", "Flashlight", "F6"),
        new("fullbright", "Lighting", "Fullbright", "F7"),
        new("photo", "Capture", "High-res photo (Photo Mode)", "F8"),
        new("drawingStudio", "Capture", "Drawing Studio", "F9"),
        new("drawing", "Capture", "Drawing sheet (quick export)", "Shift+F9"),
        new("obj", "Models", "OBJ export / import menu", "F10"),
        new("front", "View", "Front view (Ctrl: rear)", "Numpad1"),
        new("side", "View", "Right view (Ctrl: left)", "Numpad3"),
        new("top", "View", "Top view (Ctrl: bottom)", "Numpad7"),
        new("opposite", "View", "Opposite view", "Numpad9"),
        new("ortho", "View", "Orthographic view", "Numpad5"),
        new("zoomIn", "View", "Orthographic zoom in", "NumpadPlus"),
        new("zoomOut", "View", "Orthographic zoom out", "NumpadMinus"),
        new("flatten", "Mesh", "Flatten", "P"),
        new("knife", "Mesh", "Knife cut", "K"),
        new("loopCut", "Mesh", "Loop cut", "T"),
        new("inset", "Mesh", "Inset", "I"),
        new("extrudeNormal", "Mesh", "Extrude along normal", ""), // no default: the game's own extrude is E, with any modifier
        new("bevel", "Mesh", "Bevel", "V"),
        new("repeatLast", "Mesh", "Repeat last quick-menu action", "Shift+R"),
        new("nextThickenEdge", "Mesh", "Cycle corner thicken edge", "Shift+E"),
        new("selectFlat", "Selection", "Select linked flat faces", "U"),
        new("proportional", "Selection", "Proportional editing", "O"),
        new("gizmoSpace", "Selection", "Cycle gizmo orientation (Global/Local/Normal)", "Comma"),
        new("applyPrediction", "Mesh", "Apply prediction (hold)", "N"),
        new("cycleSelection", "Selection", "Cycle overlapping targets", "Alt+N"),
        new("cyclePrediction", "Mesh", "Cycle predicted targets", "Shift+N"),
        new("join", "Add-ons", "Merge into last selected add-on", "Ctrl+J"),
    };

    static readonly Dictionary<string, ConfigEntry<string>> entries = new();
    static readonly Dictionary<string, (Key Key, bool Ctrl, bool Shift, bool Alt)> parsed = new();
    // With the Sprocket Mod API installed: each key's action in its keybinding window (ModApi.cs), and when they were
    // last compared with the config.
    static readonly Dictionary<string, object> api = new();
    static float comparedAt;

    internal static void Load(ConfigFile config)
    {
        foreach (var b in All)
        {
            entries[b.Id] = config.Bind("Keybinds", b.Id, b.Default,
                $"{b.Group}: {b.Name}. Example: F9, P, or Numpad1 (optional Ctrl+, Shift+, Alt+). Leave blank for none.");
            if (b.Id == "isolate")
            {
                string migrated = PartVisibilityState.MigrateIsolateKey(entries[b.Id].Value);
                if (!string.Equals(migrated, entries[b.Id].Value, StringComparison.Ordinal))
                {
                    entries[b.Id].Value = migrated;
                    Plugin.ModLog.LogInfo("Keybinds: migrated legacy isolate key NumpadDivide -> F3");
                }
            }
            parsed[b.Id] = Parse(entries[b.Id].Value);
        }
        if (entries.TryGetValue("drawing", out var drawEntry) && entries.TryGetValue("drawingStudio", out var studioEntry)
            && Same(drawEntry.Value, "F9") && Same(studioEntry.Value, "Shift+F9"))
        {
            studioEntry.Value = "F9";
            drawEntry.Value = "Shift+F9";
            parsed["drawingStudio"] = Parse(studioEntry.Value);
            parsed["drawing"] = Parse(drawEntry.Value);
            Plugin.ModLog.LogInfo("Keybinds: migrated Drawing Studio -> F9 and quick Drawing sheet -> Shift+F9");
        }
        foreach (var b in All)
        {
            int where = b.Id == "menu" ? ModApi.Designer | ModApi.Gameplay | ModApi.MainMenu | ModApi.OtherMenu
                      : b.Id == "photo" ? ModApi.Designer | ModApi.Gameplay : ModApi.Designer;
            if (ModApi.RegisterKey(Plugin.ModLog, b.Id, b.Name, b.Group, b.Default, where) is not { } handle) continue;
            api[b.Id] = handle;
            // A key changed in QoL's window before the API was installed carries over; a key rebound in the API's
            // window is QoL's from then on.
            var theirs = ModApi.KeyText(handle);
            if ((b.Id == "isolate" && Same(theirs, "NumpadDivide"))
                || (b.Id == "drawingStudio" && Same(theirs, "Shift+F9"))
                || (b.Id == "drawing" && Same(theirs, "F9")))
            {
                ModApi.SetKeyText(handle, entries[b.Id].Value);
                continue;
            }
            if (theirs == null || Same(theirs, entries[b.Id].Value)) continue;
            if (Same(theirs, b.Default)) ModApi.SetKeyText(handle, entries[b.Id].Value);
            else Adopt(b.Id, theirs);
        }
        if (api.Count > 0) Plugin.ModLog.LogInfo($"Keys: {api.Count} in the Sprocket Mod API's keybinding window");
    }

    static bool Same(string? a, string? b) => Parse(a) == Parse(b);

    static void Adopt(string id, string text)
    {
        entries[id].Value = text;
        parsed[id] = Parse(text);
    }

    /// Keys rebound in the Mod API's window, into the config (once a second): what QoL shows and saves follows them.
    static void Compare()
    {
        if (api.Count == 0 || UnityEngine.Time.unscaledTime - comparedAt < 1) return;
        comparedAt = UnityEngine.Time.unscaledTime;
        foreach (var (id, handle) in api)
            if (ModApi.KeyText(handle) is { } text && !Same(text, entries[id].Value)) Adopt(id, text);
    }

    /// "Ctrl+Shift+J" -> J with Ctrl and Shift; an unknown key name -> no key.
    internal static (Key Key, bool Ctrl, bool Shift, bool Alt) Parse(string? text)
    {
        bool ctrl = false, shift = false, alt = false;
        var key = Key.None;
        foreach (var part in (text ?? "").Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Equals("Ctrl", StringComparison.OrdinalIgnoreCase)) ctrl = true;
            else if (part.Equals("Shift", StringComparison.OrdinalIgnoreCase)) shift = true;
            else if (part.Equals("Alt", StringComparison.OrdinalIgnoreCase)) alt = true;
            else if (Enum.TryParse<Key>(part, true, out var k)) key = k;
        }
        return (key, ctrl, shift, alt);
    }

    internal static string Format(Key key, bool ctrl, bool shift, bool alt) =>
        key == Key.None ? "" : $"{(ctrl ? "Ctrl+" : "")}{(shift ? "Shift+" : "")}{(alt ? "Alt+" : "")}{key}";

    /// The key as shown in panels and the hotkeys box ("Numpad 1", "Ctrl+J"), or "(none)".
    internal static string Shown(string id)
    {
        // The API names a key either side takes as both ("Left Ctrl + Right Ctrl + J"), which reads as holding both.
        if (api.TryGetValue(id, out var handle)) return ModApi.KeyShown(handle).Replace("Unbound", "(none)").Replace("Left Ctrl + Right Ctrl", "Ctrl")
            .Replace("Left Shift + Right Shift", "Shift").Replace("Left Alt + Right Alt", "Alt");
        var text = entries.TryGetValue(id, out var e) ? e.Value : All.FirstOrDefault(b => b.Id == id)?.Default ?? "";
        if (string.IsNullOrWhiteSpace(text)) return "(none)";
        return text.Replace("NumpadPlus", "Numpad +").Replace("NumpadMinus", "Numpad -").Replace("Numpad", "Numpad ").Replace("Numpad  ", "Numpad ");
    }

    internal static void Set(string id, string text)
    {
        if (!entries.TryGetValue(id, out var e)) return;
        e.Value = text;
        parsed[id] = Parse(text);
        if (api.TryGetValue(id, out var handle)) ModApi.SetKeyText(handle, text);
    }

    internal static void Reset(string id) { if (All.FirstOrDefault(b => b.Id == id) is { } b) Set(id, b.Default); }

    static readonly HashSet<string> pressedIds = new();
    static int pressedFrame = -1; // presses queued for next frame (multiple Press() calls in one frame all fire)

    /// Runs the action as if its key went down: next frame, so whichever tool reads the key sees it however its update
    /// is ordered against the menu's.
    internal static void Press(string id)
    {
        int next = UnityEngine.Time.frameCount + 1;
        if (pressedFrame != next) { pressedIds.Clear(); pressedFrame = next; }
        pressedIds.Add(id);
    }

    /// The action's key went down this frame, with the modifiers it needs held (others may be held too: tools that
    /// read Ctrl as "the other way" check it themselves).
    internal static bool Pressed(string id)
    {
        if (SlideAssist.Sliding) return false; // digits and the numpad type the slide's amount then
        if (pressedFrame == UnityEngine.Time.frameCount && pressedIds.Contains(id)) return true;
        if (api.TryGetValue(id, out var handle)) { Compare(); return ModApi.KeyPressed(handle); }
        if (!parsed.TryGetValue(id, out var k) || k.Key == Key.None || Keyboard.current is not { } keys) return false;
        try
        {
            if (!keys[k.Key].wasPressedThisFrame) return false;
        }
        catch (Exception) { return false; } // a key this keyboard doesn't have
        return (!k.Ctrl || keys.ctrlKey.isPressed) && (!k.Shift || keys.shiftKey.isPressed) && (!k.Alt || keys.altKey.isPressed);
    }

    /// Like Pressed(id), but rejects unrequested Ctrl/Shift/Alt modifiers so plain keys (e.g. K) never fire on Ctrl+K/Alt+K.
    internal static bool PressedExact(string id)
    {
        if (SlideAssist.Sliding) return false;
        if (pressedFrame == UnityEngine.Time.frameCount && pressedIds.Contains(id)) return true;
        if (!parsed.TryGetValue(id, out var k) || k.Key == Key.None || Keyboard.current is not { } keys) return false;
        if (api.TryGetValue(id, out var handle))
        {
            Compare();
            if (!ModApi.KeyPressed(handle)) return false;
            return keys.ctrlKey.isPressed == k.Ctrl && keys.shiftKey.isPressed == k.Shift && keys.altKey.isPressed == k.Alt;
        }
        try
        {
            if (!keys[k.Key].wasPressedThisFrame) return false;
        }
        catch (Exception) { return false; }
        return keys.ctrlKey.isPressed == k.Ctrl && keys.shiftKey.isPressed == k.Shift && keys.altKey.isPressed == k.Alt;
    }

    /// Whether the action's own binding asks for Ctrl (then Ctrl can't also mean "the other way").
    internal static bool NeedsCtrl(string id) => parsed.TryGetValue(id, out var k) && k.Ctrl;

    /// A held action, with the same configured modifiers and optional API bindings.
    internal static bool Held(string id)
    {
        if (api.TryGetValue(id, out var handle)) { Compare(); return ModApi.KeyHeld(handle); }
        if (!parsed.TryGetValue(id, out var k) || k.Key == Key.None || Keyboard.current is not { } keys) return false;
        try
        {
            return keys[k.Key].isPressed && (!k.Ctrl || keys.ctrlKey.isPressed)
                && (!k.Shift || keys.shiftKey.isPressed) && (!k.Alt || keys.altKey.isPressed);
        }
        catch (Exception) { return false; }
    }

    internal enum Captured { Nothing, Cancelled, Cleared, Set }

    static readonly Key[] Modifiers = { Key.LeftCtrl, Key.RightCtrl, Key.LeftShift, Key.RightShift, Key.LeftAlt, Key.RightAlt, Key.LeftMeta, Key.RightMeta, Key.ContextMenu };

    /// Waiting for a new key for `id`: Esc cancels, Backspace leaves it without a key, any other key (with the Ctrl,
    /// Shift and Alt held) becomes its key.
    internal static Captured Capture(string id, Keyboard keys)
    {
        if (keys.escapeKey.wasPressedThisFrame) return Captured.Cancelled;
        if (keys.backspaceKey.wasPressedThisFrame) { Set(id, ""); return Captured.Cleared; }
        foreach (Key k in Enum.GetValues(typeof(Key)))
        {
            if (k == Key.None || Modifiers.Contains(k)) continue;
            bool down;
            try { down = keys[k].wasPressedThisFrame; } catch (Exception) { continue; } // a key this keyboard doesn't have
            if (!down) continue;
            Set(id, Format(k, keys.ctrlKey.isPressed, keys.shiftKey.isPressed, keys.altKey.isPressed));
            Plugin.ModLog.LogInfo($"Keys: {id} is now {Shown(id)}");
            return Captured.Set;
        }
        return Captured.Nothing;
    }

    /// The actions whose keys are also another's (none counted twice for "no key").
    internal static HashSet<string> Shared() =>
        All.GroupBy(b => Shown(b.Id)).Where(g => g.Key != "(none)" && g.Count() > 1).SelectMany(g => g.Select(b => b.Id)).ToHashSet();
}
