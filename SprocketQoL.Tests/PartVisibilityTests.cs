using SprocketQoL;

static class PartVisibilityTests
{
    public static void Run()
    {
        int checks = 0;
        void Check(bool ok, string msg) { checks++; if (!ok) throw new Exception("PartVisibilityTests: " + msg); }

        // 1. Stackable F2 hide
        var state = new PartVisibilityState();
        Check(!state.HasHidden, "starts with nothing hidden");
        Check(state.HideSelected(new[] { 10, 20 }) == 2, "hiding 2 new parts returns 2");
        Check(state.HasHidden && state.IsHidden(10) && state.IsHidden(20) && !state.IsHidden(30), "parts 10 and 20 hidden");
        Check(state.HideSelected(new[] { 20, 30 }) == 1, "stacking F2 adds only newly hidden part 30");
        Check(state.Hidden.Count == 3 && state.IsHidden(10) && state.IsHidden(20) && state.IsHidden(30), "all 3 remain hidden");
        Check(state.HideSelected(new[] { 10 }) == 0, "re-hiding already hidden part returns 0");

        // 2. F4 show all
        Check(state.ShowAll(), "ShowAll returns true when parts were hidden");
        Check(!state.HasHidden && state.Hidden.Count == 0, "ShowAll clears all hidden parts");
        Check(!state.ShowAll(), "ShowAll returns false when nothing is hidden");

        // 3. F3 isolate + toggle off + re-isolate over hidden parts
        int[] all = { 1, 2, 3, 4 };
        Check(state.IsolateSelected(all, Array.Empty<int>()) == PartVisibilityState.IsolateResult.NoOp, "isolate with empty selection and nothing hidden is NoOp");
        Check(state.IsolateSelected(all, all) == PartVisibilityState.IsolateResult.NothingToHide, "isolate with all parts selected is NothingToHide");
        Check(state.IsolateSelected(all, new[] { 2 }) == PartVisibilityState.IsolateResult.Isolated, "isolate part 2");
        Check(state.Hidden.SetEquals(new[] { 1, 3, 4 }), "parts 1, 3, 4 hidden when 2 is isolated");
        // Pressing F3 again with same selection toggles off
        Check(state.IsolateSelected(all, new[] { 2 }) == PartVisibilityState.IsolateResult.Cleared, "second F3 on same selection clears");
        Check(!state.HasHidden, "cleared after toggle off");
        // Stack F2 hide then F3 isolate a different part
        state.HideSelected(new[] { 1 });
        Check(state.IsolateSelected(all, new[] { 3 }) == PartVisibilityState.IsolateResult.Isolated, "isolate part 3 after F2 hide");
        Check(state.Hidden.SetEquals(new[] { 1, 2, 4 }), "only part 3 visible");
        // Pressing F3 with empty selection while something is hidden clears all
        Check(state.IsolateSelected(all, Array.Empty<int>()) == PartVisibilityState.IsolateResult.Cleared, "F3 with empty selection clears active hidden state");
        Check(!state.HasHidden, "cleared after empty-selection F3");
        // Pressing F3 with all parts selected while something is hidden clears all
        state.HideSelected(new[] { 1, 2 });
        Check(state.IsolateSelected(all, all) == PartVisibilityState.IsolateResult.Cleared, "F3 with all parts selected clears active hidden state");
        Check(!state.HasHidden, "cleared after all-selected F3");

        // 4. Opacity clamping & ghost mode
        Check(PartVisibilityState.ClampOpacity(-10f) == 0f, "negative opacity clamps to 0");
        Check(PartVisibilityState.ClampOpacity(0f) == 0f, "zero opacity stays 0");
        Check(PartVisibilityState.ClampOpacity(35f) == 35f, "mid opacity stays 35");
        Check(PartVisibilityState.ClampOpacity(150f) == 100f, "over-100 opacity clamps to 100");
        Check(PartVisibilityState.ClampOpacity(float.NaN) == 0f, "NaN opacity clamps to 0");
        Check(PartVisibilityState.ClampOpacity(float.PositiveInfinity) == 0f, "Infinity opacity clamps to 0");
        Check(!PartVisibilityState.IsGhostMode(0f), "0% is invisible mode, not ghost mode");
        Check(!PartVisibilityState.IsGhostMode(-5f), "negative is not ghost mode");
        Check(PartVisibilityState.IsGhostMode(1f), "1% enables ghost mode");
        Check(PartVisibilityState.IsGhostMode(50f), "50% enables ghost mode");
        Check(MathF.Abs(PartVisibilityState.OpacityAlpha(25f) - 0.25f) < 1e-6f, "25% maps to 0.25 alpha");
        Check(MathF.Abs(PartVisibilityState.OpacityAlpha(100f) - 1f) < 1e-6f, "100% maps to 1.0 alpha");

        // 5. Legacy isolate keybind migration (NumpadDivide -> F3)
        Check(PartVisibilityState.MigrateIsolateKey("NumpadDivide") == "F3", "migrates legacy NumpadDivide to F3");
        Check(PartVisibilityState.MigrateIsolateKey("numpaddivide") == "F3", "migration is case-insensitive");
        Check(PartVisibilityState.MigrateIsolateKey("F3") == "F3", "F3 stays F3");
        Check(PartVisibilityState.MigrateIsolateKey("Ctrl+H") == "Ctrl+H", "custom user keybind preserved");
        Check(PartVisibilityState.MigrateIsolateKey("") == "", "blank (unbound) stays blank");

        Console.WriteLine($"PART_VISIBILITY_TESTS_OK {checks}");
    }
}
