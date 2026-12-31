using System.Globalization;

namespace SprocketQoL;

/// Pure helpers for Phase 6 micro-polishes: #RRGGBB hex colour parsing/formatting,
/// Own Paint preset name normalization, and fuzzy/initials command matching.
internal static class MicroPolishMath
{
    internal const int MaxPresetNameLength = 32;

    /// Parses "#RRGGBB", "RRGGBB", "#RGB", or "RGB" into normalized [0, 1] floats.
    internal static bool TryParseHexColor(string? input, out float r, out float g, out float b)
    {
        r = g = b = 0f;
        if (string.IsNullOrWhiteSpace(input)) return false;
        var s = input.Trim();
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length == 3)
        {
            if (!TryHexNibble(s[0], out int rn) || !TryHexNibble(s[1], out int gn) || !TryHexNibble(s[2], out int bn))
                return false;
            r = (rn * 17) / 255f;
            g = (gn * 17) / 255f;
            b = (bn * 17) / 255f;
            return true;
        }
        if (s.Length != 6) return false;
        if (!byte.TryParse(s[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte rb)
            || !byte.TryParse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte gb)
            || !byte.TryParse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte bb))
            return false;
        r = rb / 255f;
        g = gb / 255f;
        b = bb / 255f;
        return true;
    }

    static bool TryHexNibble(char c, out int value)
    {
        if (c is >= '0' and <= '9') { value = c - '0'; return true; }
        if (c is >= 'a' and <= 'f') { value = c - 'a' + 10; return true; }
        if (c is >= 'A' and <= 'F') { value = c - 'A' + 10; return true; }
        value = 0;
        return false;
    }

    /// Formats normalized [0, 1] RGB floats as "#RRGGBB". Clamps out-of-range and non-finite inputs.
    internal static string FormatHexColor(float r, float g, float b)
    {
        static byte Byte(float v) => (byte)Math.Clamp((int)MathF.Round((float.IsFinite(v) ? v : 0f) * 255f), 0, 255);
        return $"#{Byte(r):X2}{Byte(g):X2}{Byte(b):X2}";
    }

    /// Normalizes a user-entered Own Paint preset name; falls back to "Preset N" when blank.
    internal static string NormalizePresetName(string? name, int oneBasedPresetNumber)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0) return $"Preset {Math.Max(1, oneBasedPresetNumber)}";
        return trimmed.Length <= MaxPresetNameLength ? trimmed : trimmed[..MaxPresetNameLength].TrimEnd();
    }

    /// Scores how well `query` matches a command's `section` and `label`.
    /// Returns 0 for no match, or a positive score (higher = stronger match).
    /// Supports exact/prefix/substring, word-initials ("ean" -> "Extrude along normal", "bl" -> "Bridge / Loft",
    /// "gf" -> "Grid Fill", "ds" -> "Drawing Studio"), and ordered fuzzy subsequence matching.
    internal static int FuzzyMatchScore(string? query, string section, string label)
    {
        if (string.IsNullOrWhiteSpace(query)) return 1;
        var tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) return 1;

        int total = 0;
        string combined = string.IsNullOrEmpty(section) ? label : section + " " + label;
        foreach (var token in tokens)
        {
            int score = ScoreToken(token, label, combined);
            if (score <= 0) return 0;
            total += score;
        }
        return total;
    }

    static int ScoreToken(string token, string label, string combined)
    {
        if (label.Equals(token, StringComparison.OrdinalIgnoreCase)) return 1000;
        if (label.StartsWith(token, StringComparison.OrdinalIgnoreCase)) return 600;

        int labelIdx = label.IndexOf(token, StringComparison.OrdinalIgnoreCase);
        if (labelIdx >= 0)
        {
            bool wordStart = labelIdx == 0 || !char.IsLetterOrDigit(label[labelIdx - 1]);
            return wordStart ? 450 - Math.Min(labelIdx, 50) : 320 - Math.Min(labelIdx, 50);
        }

        int initials = ScoreInitials(token, label);
        if (initials > 0) return initials;

        int combinedIdx = combined.IndexOf(token, StringComparison.OrdinalIgnoreCase);
        if (combinedIdx >= 0)
        {
            bool wordStart = combinedIdx == 0 || !char.IsLetterOrDigit(combined[combinedIdx - 1]);
            return wordStart ? 260 : 200;
        }

        int labelFuzzy = ScoreSubsequence(token, label);
        if (labelFuzzy > 0) return labelFuzzy;

        int combinedInitials = ScoreInitials(token, combined);
        if (combinedInitials > 0) return combinedInitials - 40;

        int combinedFuzzy = ScoreSubsequence(token, combined);
        return combinedFuzzy > 0 ? Math.Max(10, combinedFuzzy - 60) : 0;
    }

    static int ScoreInitials(string token, string text)
    {
        if (token.Length < 2) return 0;
        // Collect word-start characters (letters/digits following non-alphanumeric or camelCase transitions).
        Span<char> starts = stackalloc char[64];
        int count = 0;
        for (int i = 0; i < text.Length && count < starts.Length; i++)
        {
            char c = text[i];
            if (!char.IsLetterOrDigit(c)) continue;
            bool isStart = i == 0
                || !char.IsLetterOrDigit(text[i - 1])
                || (char.IsUpper(c) && char.IsLower(text[i - 1]));
            if (isStart) starts[count++] = char.ToLowerInvariant(c);
        }
        if (count < token.Length) return 0;

        int ti = 0, firstMatch = -1, gaps = 0, prevMatch = -1;
        for (int i = 0; i < count && ti < token.Length; i++)
        {
            if (starts[i] == char.ToLowerInvariant(token[ti]))
            {
                if (firstMatch < 0) firstMatch = i;
                if (prevMatch >= 0) gaps += i - prevMatch - 1;
                prevMatch = i;
                ti++;
            }
        }
        if (ti < token.Length) return 0;
        int bonus = (firstMatch == 0 ? 50 : 0) + (gaps == 0 ? 40 : 0) + (count == token.Length ? 30 : 0);
        return Math.Max(180, 290 + bonus - gaps * 12 - firstMatch * 6);
    }

    static int ScoreSubsequence(string token, string text)
    {
        int ti = 0, prev = -1, score = 0, consecutive = 0;
        for (int i = 0; i < text.Length && ti < token.Length; i++)
        {
            if (char.ToLowerInvariant(text[i]) != char.ToLowerInvariant(token[ti])) continue;
            bool wordStart = i == 0 || !char.IsLetterOrDigit(text[i - 1]) || (char.IsUpper(text[i]) && char.IsLower(text[i - 1]));
            if (prev == i - 1) consecutive++;
            else consecutive = 0;
            score += 12 + (wordStart ? 18 : 0) + consecutive * 6;
            if (prev >= 0 && i - prev > 1) score -= Math.Min(8, i - prev - 1);
            prev = i;
            ti++;
        }
        if (ti < token.Length) return 0;
        return Math.Max(40, Math.Min(230, 80 + score));
    }
}
