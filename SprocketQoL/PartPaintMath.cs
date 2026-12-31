using System.Globalization;
using System.Text.Json;

namespace SprocketQoL;

/// Pure C# math, smart-fill resolver, built-in tank material styles, swatch store, HSV/RGB helpers,
/// and inline text buffer for Paint Per Part 2.0 (zero Unity dependencies — offline unit-testable!).
public static class PartPaintMath
{
    public enum PaintFillScope
    {
        SingleOrSweep = 0,
        SamePartType = 1,
        BranchSubtree = 2,
        ReplaceBucket = 3,
    }

    public sealed record PaintPartNode(
        int Vuid,
        int ParentVuid,
        int MirrorVuid,
        string AssetGuid,
        int CurrentSlot,
        bool Hidden);

    public sealed record TankMaterialStyle(
        string Name,
        string ShortLabel,
        string Hex,
        float Roughness,
        float Metallic,
        float Saturation,
        float Condition,
        float Grime,
        float Scale,
        string ColourMapUri);

    /// 7 authentic military/tank material quick-styles.
    public static readonly TankMaterialStyle[] BuiltInStyles =
    {
        new("Rubber Tyre", "Rubber", "#232526", 0.88f, 0.00f, 1.00f, 0.80f, 0.25f, 1.00f, ""),
        new("Raw Steel / Weld", "Steel", "#7A7F85", 0.36f, 0.78f, 1.00f, 0.85f, 0.15f, 1.00f, ""),
        new("Rusted Exhaust", "Rust", "#5E3423", 0.92f, 0.06f, 1.00f, 0.45f, 0.48f, 1.00f, ""),
        new("Canvas / Boot", "Canvas", "#5D5A47", 0.95f, 0.00f, 1.00f, 0.75f, 0.22f, 1.00f, ""),
        new("Pioneer Wood", "Wood", "#6E4E32", 0.80f, 0.00f, 1.00f, 0.72f, 0.20f, 1.00f, ""),
        new("Brass / Optics", "Brass", "#9E8244", 0.28f, 0.85f, 1.00f, 0.92f, 0.08f, 1.00f, ""),
        new("Primer Oxide Red", "Primer", "#6B2D26", 0.78f, 0.04f, 1.00f, 0.82f, 0.18f, 1.00f, ""),
    };

    /// Deterministic smart-fill target resolver for Click/Sweep Brush, Same Part Type, Branch Subtree, and Replace Bucket.
    /// Skips hidden parts (`Hidden == true`) in batch scopes; respects `mirrorOn && !ctrlSingleSide` for paired twins.
    public static List<int> ResolveFillTargets(
        IReadOnlyList<PaintPartNode> parts,
        int targetVuid,
        PaintFillScope scope,
        bool mirrorOn,
        bool ctrlSingleSide)
    {
        var result = new List<int>();
        if (parts == null || parts.Count == 0) return result;

        var byId = new Dictionary<int, PaintPartNode>(parts.Count);
        foreach (var p in parts) byId[p.Vuid] = p;
        if (!byId.TryGetValue(targetVuid, out var root)) return result;

        var seen = new HashSet<int>();
        void AddIfVisible(int vuid)
        {
            if (byId.TryGetValue(vuid, out var node) && !node.Hidden && seen.Add(vuid))
                result.Add(vuid);
        }

        bool includeMirror = mirrorOn && !ctrlSingleSide;

        switch (scope)
        {
            case PaintFillScope.SingleOrSweep:
                AddIfVisible(root.Vuid);
                if (includeMirror && root.MirrorVuid >= 0)
                    AddIfVisible(root.MirrorVuid);
                break;

            case PaintFillScope.SamePartType:
                if (string.IsNullOrEmpty(root.AssetGuid))
                {
                    AddIfVisible(root.Vuid);
                    if (includeMirror && root.MirrorVuid >= 0) AddIfVisible(root.MirrorVuid);
                }
                else
                {
                    foreach (var p in parts)
                        if (!p.Hidden && string.Equals(p.AssetGuid, root.AssetGuid, StringComparison.OrdinalIgnoreCase))
                            if (seen.Add(p.Vuid)) result.Add(p.Vuid);
                }
                break;

            case PaintFillScope.BranchSubtree:
            {
                var children = new Dictionary<int, List<int>>();
                foreach (var p in parts)
                {
                    if (p.ParentVuid < 0) continue;
                    if (!children.TryGetValue(p.ParentVuid, out var list)) children[p.ParentVuid] = list = new();
                    list.Add(p.Vuid);
                }
                var queue = new Queue<int>();
                void Enqueue(int vuid)
                {
                    if (byId.TryGetValue(vuid, out var node) && !node.Hidden && seen.Add(vuid))
                    {
                        result.Add(vuid);
                        queue.Enqueue(vuid);
                    }
                }
                Enqueue(root.Vuid);
                if (includeMirror && root.MirrorVuid >= 0) Enqueue(root.MirrorVuid);
                while (queue.Count > 0)
                {
                    int cur = queue.Dequeue();
                    if (children.TryGetValue(cur, out var kids))
                    {
                        foreach (int kid in kids)
                        {
                            Enqueue(kid);
                            if (includeMirror && byId.TryGetValue(kid, out var kn) && kn.MirrorVuid >= 0)
                                Enqueue(kn.MirrorVuid);
                        }
                    }
                }
                break;
            }

            case PaintFillScope.ReplaceBucket:
                foreach (var p in parts)
                    if (!p.Hidden && p.CurrentSlot == root.CurrentSlot && seen.Add(p.Vuid))
                        result.Add(p.Vuid);
                break;
        }

        return result;
    }

    // ---------- HSV <-> RGB <-> #RRGGBB Helpers ----------

    public static void RgbToHsv(float r, float g, float b, out float h, out float s, out float v)
    {
        r = Math.Clamp(r, 0f, 1f);
        g = Math.Clamp(g, 0f, 1f);
        b = Math.Clamp(b, 0f, 1f);
        float max = MathF.Max(r, MathF.Max(g, b));
        float min = MathF.Min(r, MathF.Min(g, b));
        float delta = max - min;
        v = max;
        s = max > 1e-6f ? delta / max : 0f;
        if (delta <= 1e-6f) { h = 0f; return; }
        if (MathF.Abs(max - r) <= 1e-6f) h = ((g - b) / delta) % 6f;
        else if (MathF.Abs(max - g) <= 1e-6f) h = (b - r) / delta + 2f;
        else h = (r - g) / delta + 4f;
        h /= 6f;
        if (h < 0f) h += 1f;
    }

    public static void HsvToRgb(float h, float s, float v, out float r, out float g, out float b)
    {
        h = h - MathF.Floor(h);
        s = Math.Clamp(s, 0f, 1f);
        v = Math.Clamp(v, 0f, 1f);
        float c = v * s;
        float x = c * (1f - MathF.Abs((h * 6f) % 2f - 1f));
        float m = v - c;
        float r1, g1, b1;
        int sector = (int)MathF.Floor(h * 6f) % 6;
        switch (sector)
        {
            case 0: r1 = c; g1 = x; b1 = 0f; break;
            case 1: r1 = x; g1 = c; b1 = 0f; break;
            case 2: r1 = 0f; g1 = c; b1 = x; break;
            case 3: r1 = 0f; g1 = x; b1 = c; break;
            case 4: r1 = x; g1 = 0f; b1 = c; break;
            default: r1 = c; g1 = 0f; b1 = x; break;
        }
        r = Math.Clamp(r1 + m, 0f, 1f);
        g = Math.Clamp(g1 + m, 0f, 1f);
        b = Math.Clamp(b1 + m, 0f, 1f);
    }

    public static bool TryParseHexColor(string? text, out float r, out float g, out float b) =>
        MicroPolishMath.TryParseHexColor(text, out r, out g, out b);

    public static string FormatHexColor(float r, float g, float b) =>
        MicroPolishMath.FormatHexColor(r, g, b);

    // ---------- Cross-Vehicle Saved Swatch Store ----------

    public static class PaintSwatchStore
    {
        static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

        public static List<TankMaterialStyle> Load(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return new();
                string json = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(json)) return new();
                var list = JsonSerializer.Deserialize<List<TankMaterialStyle>>(json, JsonOptions);
                return list?.Where(s => s != null && !string.IsNullOrWhiteSpace(s.Name)).ToList() ?? new();
            }
            catch
            {
                return new();
            }
        }

        public static void Save(string path, IReadOnlyList<TankMaterialStyle> swatches)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(swatches ?? Array.Empty<TankMaterialStyle>(), JsonOptions);
            File.WriteAllText(path, json);
        }

        public static void Upsert(List<TankMaterialStyle> swatches, TankMaterialStyle swatch)
        {
            if (swatches == null || swatch == null || string.IsNullOrWhiteSpace(swatch.Name)) return;
            int idx = swatches.FindIndex(s => string.Equals(s.Name, swatch.Name, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) swatches[idx] = swatch;
            else swatches.Add(swatch);
        }

        public static bool Remove(List<TankMaterialStyle> swatches, string name)
        {
            if (swatches == null || string.IsNullOrWhiteSpace(name)) return false;
            int removed = swatches.RemoveAll(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
            return removed > 0;
        }
    }

    // ---------- Single-Line Editable Text Buffer (Preset Names & #RRGGBB Hex) ----------

    public sealed class InlineTextBuffer
    {
        public string Text { get; private set; } = "";
        public int MaxLength { get; set; }

        public InlineTextBuffer(int maxLength = 24) => MaxLength = Math.Max(1, maxLength);

        public void Set(string? value)
        {
            Text = Sanitize(value ?? "", MaxLength);
        }

        public void Clear() => Text = "";

        public void AppendChar(char c)
        {
            if (!IsAllowedChar(c) || Text.Length >= MaxLength) return;
            Text += c;
        }

        public void Backspace()
        {
            if (Text.Length > 0) Text = Text[..^1];
        }

        public void Paste(string? clip)
        {
            if (string.IsNullOrEmpty(clip)) return;
            string clean = Sanitize(clip, MaxLength);
            if (clean.Length > 0) Text = clean;
        }

        static bool IsAllowedChar(char c) =>
            (c >= 'a' && c <= 'z')
            || (c >= 'A' && c <= 'Z')
            || (c >= '0' && c <= '9')
            || c is '#' or ' ' or '-' or '_' or '.' or '/';

        static string Sanitize(string raw, int maxLen)
        {
            var chars = new List<char>(Math.Min(raw.Length, maxLen));
            foreach (char c in raw)
            {
                if (chars.Count >= maxLen) break;
                if (IsAllowedChar(c)) chars.Add(c);
            }
            return new string(chars.ToArray()).Trim();
        }
    }
}
