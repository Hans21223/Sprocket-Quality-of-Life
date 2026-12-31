using SprocketQoL;

public static class PartPaint2Tests
{
    public static void Run()
    {
        int checks = 0;
        void Check(bool ok, string msg) { checks++; if (!ok) throw new Exception("PartPaint2Tests failed: " + msg); }

        // 1) ResolveFillTargets: SingleOrSweep (+ mirror + Ctrl 1-side), SamePartType, BranchSubtree, ReplaceBucket, Hidden skip
        {
            var nodes = new List<PartPaintMath.PaintPartNode>
            {
                new(1, -1, -1, "hull-guid",   0, false),
                new(2,  1,  3, "wheel-guid",  0, false),
                new(3,  1,  2, "wheel-guid",  0, false),
                new(4,  1,  5, "wheel-guid",  6, false),
                new(5,  1,  4, "wheel-guid",  6, true),  // hidden wheel
                new(6,  1, -1, "turret-guid", 7, false),
                new(7,  6, -1, "gun-guid",    7, false),
                new(8,  7, -1, "muzzle-guid", 0, false),
                new(9,  6, -1, "hatch-guid",  6, true),  // hidden child of turret
            };

            // SingleOrSweep with mirror ON
            var sMirror = PartPaintMath.ResolveFillTargets(nodes, 2, PartPaintMath.PaintFillScope.SingleOrSweep, mirrorOn: true, ctrlSingleSide: false);
            Check(sMirror.SequenceEqual(new[] { 2, 3 }), $"SingleOrSweep mirror ON -> [2,3], got [{string.Join(",", sMirror)}]");

            // SingleOrSweep with Ctrl 1-side override
            var sCtrl = PartPaintMath.ResolveFillTargets(nodes, 2, PartPaintMath.PaintFillScope.SingleOrSweep, mirrorOn: true, ctrlSingleSide: true);
            Check(sCtrl.SequenceEqual(new[] { 2 }), "SingleOrSweep Ctrl 1-side -> [2]");

            // SamePartType skips hidden wheel #5
            var sameType = PartPaintMath.ResolveFillTargets(nodes, 2, PartPaintMath.PaintFillScope.SamePartType, mirrorOn: true, ctrlSingleSide: false);
            Check(sameType.SequenceEqual(new[] { 2, 3, 4 }), $"SamePartType skips hidden #5 -> [2,3,4], got [{string.Join(",", sameType)}]");

            // BranchSubtree recurses turret -> gun -> muzzle and skips hidden hatch #9
            var branch = PartPaintMath.ResolveFillTargets(nodes, 6, PartPaintMath.PaintFillScope.BranchSubtree, mirrorOn: false, ctrlSingleSide: false);
            Check(branch.SequenceEqual(new[] { 6, 7, 8 }), $"BranchSubtree -> [6,7,8], got [{string.Join(",", branch)}]");

            // ReplaceBucket selects all visible parts currently in slot 7 (#6 and #7)
            var bucket = PartPaintMath.ResolveFillTargets(nodes, 6, PartPaintMath.PaintFillScope.ReplaceBucket, mirrorOn: false, ctrlSingleSide: false);
            Check(bucket.SequenceEqual(new[] { 6, 7 }), $"ReplaceBucket slot 7 -> [6,7], got [{string.Join(",", bucket)}]");
        }

        // 2) BuiltInStyles: 7 authentic military tank material styles with valid hex & ranges
        {
            Check(PartPaintMath.BuiltInStyles.Length == 7, $"Expected 7 BuiltInStyles, got {PartPaintMath.BuiltInStyles.Length}");
            foreach (var st in PartPaintMath.BuiltInStyles)
            {
                Check(!string.IsNullOrWhiteSpace(st.Name) && !string.IsNullOrWhiteSpace(st.ShortLabel), $"Style has name & short label: {st.Name}");
                Check(PartPaintMath.TryParseHexColor(st.Hex, out float r, out float g, out float b), $"Style {st.Name} has valid hex {st.Hex}");
                PartPaintMath.RgbToHsv(r, g, b, out float h, out float s, out float v);
                PartPaintMath.HsvToRgb(h, s, v, out float r2, out float g2, out float b2);
                Check(MathF.Abs(r - r2) < 1e-3f && MathF.Abs(g - g2) < 1e-3f && MathF.Abs(b - b2) < 1e-3f,
                    $"HSV round-trip for {st.Name}");
                Check(st.Roughness is >= 0f and <= 1f && st.Metallic is >= 0f and <= 1f, $"PBR bounds valid for {st.Name}");
            }
        }

        // 3) PaintSwatchStore JSON round-trip, Upsert, Remove
        {
            string tmpPath = Path.Combine(Path.GetTempPath(), $"qol-swatch-test-{Guid.NewGuid():N}.json");
            try
            {
                var list = new List<PartPaintMath.TankMaterialStyle>();
                var s1 = new PartPaintMath.TankMaterialStyle("Dunkelgelb", "Dunkel", "#C8B37B", 0.72f, 0.05f, 0.95f, 0.85f, 0.15f, 1.0f, "");
                var s2 = new PartPaintMath.TankMaterialStyle("4BO Green", "4BO", "#4B5638", 0.78f, 0.02f, 1.00f, 0.80f, 0.22f, 1.0f, "");
                PartPaintMath.PaintSwatchStore.Upsert(list, s1);
                PartPaintMath.PaintSwatchStore.Upsert(list, s2);
                // Upsert existing name (case-insensitive) updates in place
                var s1Updated = s1 with { Hex = "#D0BC82" };
                PartPaintMath.PaintSwatchStore.Upsert(list, s1Updated);
                Check(list.Count == 2 && list[0].Hex == "#D0BC82", "Upsert updates case-insensitively without duplicating");

                PartPaintMath.PaintSwatchStore.Save(tmpPath, list);
                var loaded = PartPaintMath.PaintSwatchStore.Load(tmpPath);
                Check(loaded.Count == 2 && loaded[0].Hex == "#D0BC82" && loaded[1].Name == "4BO Green", "PaintSwatchStore JSON round-trip");

                Check(PartPaintMath.PaintSwatchStore.Remove(loaded, "4bo green") && loaded.Count == 1, "PaintSwatchStore Remove case-insensitive");
            }
            finally
            {
                if (File.Exists(tmpPath)) File.Delete(tmpPath);
            }
        }

        // 4) InlineTextBuffer: Set, AppendChar, Backspace, Paste, MaxLength, sanitization
        {
            var buf = new PartPaintMath.InlineTextBuffer(maxLength: 10);
            buf.Set("  #7A7F85\n\t ");
            Check(buf.Text == "#7A7F85", $"InlineTextBuffer.Set sanitizes whitespace/control chars: '{buf.Text}'");
            buf.Backspace();
            buf.AppendChar('F');
            Check(buf.Text == "#7A7F8F", $"Backspace + AppendChar -> '#7A7F8F', got '{buf.Text}'");
            buf.AppendChar('@'); // disallowed char ignored
            Check(buf.Text == "#7A7F8F", "Disallowed char ignored");
            buf.Paste("Rubber Tyre Extra Long");
            Check(buf.Text.Length <= 10 && buf.Text == "Rubber Tyr", $"Paste respects MaxLength=10, got '{buf.Text}'");
            buf.Clear();
            Check(buf.Text == "", "Clear empties buffer");
        }

        Console.WriteLine($"PART_PAINT_2_TESTS_OK: {checks} checks");
    }
}
