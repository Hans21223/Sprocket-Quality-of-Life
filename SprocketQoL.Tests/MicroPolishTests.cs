using SprocketQoL;

public static class MicroPolishTests
{
    public static void Run()
    {
        int checks = 0;
        void Check(bool ok, string msg) { checks++; if (!ok) throw new Exception("MicroPolishTests failed: " + msg); }

        // 1) #RRGGBB and #RGB hex parsing
        Check(MicroPolishMath.TryParseHexColor("#FF8000", out float r, out float g, out float b), "parse #FF8000");
        Check(MathF.Abs(r - 1f) < 1e-4f && MathF.Abs(g - 128f / 255f) < 1e-4f && MathF.Abs(b - 0f) < 1e-4f, "values #FF8000");
        Check(MicroPolishMath.FormatHexColor(r, g, b) == "#FF8000", "roundtrip #FF8000");

        Check(MicroPolishMath.TryParseHexColor("  4a5d23 ", out r, out g, out b), "parse lowercase without #");
        Check(MicroPolishMath.FormatHexColor(r, g, b) == "#4A5D23", "format olive drab");

        Check(MicroPolishMath.TryParseHexColor("#0f8", out r, out g, out b), "parse shorthand #0f8");
        Check(MicroPolishMath.FormatHexColor(r, g, b) == "#00FF88", "shorthand expands #0f8 -> #00FF88");

        Check(!MicroPolishMath.TryParseHexColor("", out _, out _, out _), "reject empty");
        Check(!MicroPolishMath.TryParseHexColor(null, out _, out _, out _), "reject null");
        Check(!MicroPolishMath.TryParseHexColor("#12345", out _, out _, out _), "reject 5 chars");
        Check(!MicroPolishMath.TryParseHexColor("#1234567", out _, out _, out _), "reject 7 chars");
        Check(!MicroPolishMath.TryParseHexColor("#GGGGGG", out _, out _, out _), "reject non-hex");
        Check(MicroPolishMath.FormatHexColor(2f, -1f, float.NaN) == "#FF0000", "clamp out-of-range and NaN");

        // 2) Preset name normalization
        Check(MicroPolishMath.NormalizePresetName("  Olive Drab  ", 1) == "Olive Drab", "trim preset name");
        Check(MicroPolishMath.NormalizePresetName("   ", 3) == "Preset 3", "blank falls back to Preset N");
        Check(MicroPolishMath.NormalizePresetName(new string('A', 60), 2).Length == MicroPolishMath.MaxPresetNameLength, "cap preset name length");

        // 3) Fuzzy / initials command matching
        Check(MicroPolishMath.FuzzyMatchScore("", "Mesh", "Bevel") > 0, "empty query matches");
        Check(MicroPolishMath.FuzzyMatchScore("ean", "Mesh", "Extrude along normal") > 0, "initials ean -> Extrude along normal");
        Check(MicroPolishMath.FuzzyMatchScore("bl", "Mesh", "Bridge / Loft") > 0, "initials bl -> Bridge / Loft");
        Check(MicroPolishMath.FuzzyMatchScore("gf", "Mesh", "Grid Fill") > 0, "initials gf -> Grid Fill");
        Check(MicroPolishMath.FuzzyMatchScore("ds", "Capture", "Drawing Studio") > 0, "initials ds -> Drawing Studio");
        Check(MicroPolishMath.FuzzyMatchScore("exn", "Mesh", "Extrude along normal") > 0, "subsequence exn -> Extrude along normal");
        Check(MicroPolishMath.FuzzyMatchScore("hph", "Mod Options", "Hide part highlight") > 0, "initials hph -> Hide part highlight");
        Check(MicroPolishMath.FuzzyMatchScore("mesh bevel", "Mesh", "Bevel") > 0, "multi-word section + label");
        Check(MicroPolishMath.FuzzyMatchScore("zzz", "Mesh", "Extrude along normal") == 0, "non-match returns 0");

        int exactScore = MicroPolishMath.FuzzyMatchScore("Bevel", "Mesh", "Bevel");
        int prefixScore = MicroPolishMath.FuzzyMatchScore("Bev", "Mesh", "Bevel");
        int fuzzyScore = MicroPolishMath.FuzzyMatchScore("bvl", "Mesh", "Bevel");
        Check(exactScore > prefixScore && prefixScore > fuzzyScore && fuzzyScore > 0, "ranking: exact > prefix > fuzzy");

        Console.WriteLine($"MICRO_POLISH_TESTS_OK: {checks} checks");
    }
}
