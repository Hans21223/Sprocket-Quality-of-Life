using System.Globalization;

namespace SprocketQoL;

/// Pure math and state-machine helpers for interactive mesh tool drag editing and floating adjust popups (zero Unity deps).
internal static class ToolPopupMath
{
    internal enum DragPhase { Idle, Dragging, Confirmed, Cancelled }

    /// Interactive drag is active only when Legacy tool mode is off and Interactive tool drag is enabled.
    internal static bool UseInteractiveDrag(bool legacyMode, bool interactiveDragEnabled) =>
        !legacyMode && interactiveDragEnabled;

    /// Floating adjust popups are active only when Legacy tool mode is off and Tool adjust popups are enabled.
    internal static bool UseAdjustPopup(bool legacyMode, bool adjustPopupsEnabled) =>
        !legacyMode && adjustPopupsEnabled;

    /// Converts horizontal mouse drag delta (pixels) into a clamped tool value (`fine` = Shift 0.2x precision).
    internal static float DragDelta(
        float startValue,
        float deltaPx,
        float sensitivity,
        bool fine,
        float min,
        float max,
        float roundStep = 1f)
    {
        if (!float.IsFinite(startValue) || !float.IsFinite(deltaPx) || !float.IsFinite(sensitivity))
            return Math.Clamp(float.IsFinite(startValue) ? startValue : min, min, max);
        float scale = fine ? 0.2f : 1f;
        float raw = startValue + deltaPx * sensitivity * scale;
        if (roundStep > 0f && float.IsFinite(roundStep))
            raw = MathF.Round(raw / roundStep) * roundStep;
        return Math.Clamp(raw, min, max);
    }

    /// Re-anchoring drag accumulator that eliminates the mid-drag Shift/Ctrl jump bug.
    /// Whenever `fine` (Shift = 0.2x) or `snap` (Ctrl = coarse grid snap) toggles mid-drag,
    /// the anchor re-pins to `(currentCursor, currentValue)` so the value never snaps back.
    internal sealed class DragAccumulator
    {
        float anchorCursor;
        float anchorValue;
        bool lastFine;
        bool lastSnap;
        bool initialized;

        public float CurrentValue { get; private set; }

        public void Start(float initialCursor, float initialValue, bool fine = false, bool snap = false)
        {
            anchorCursor = float.IsFinite(initialCursor) ? initialCursor : 0f;
            anchorValue = float.IsFinite(initialValue) ? initialValue : 0f;
            CurrentValue = anchorValue;
            lastFine = fine;
            lastSnap = snap;
            initialized = true;
        }

        public void Reanchor(float cursor, float value, bool fine = false, bool snap = false)
        {
            anchorCursor = float.IsFinite(cursor) ? cursor : 0f;
            anchorValue = float.IsFinite(value) ? value : 0f;
            CurrentValue = anchorValue;
            lastFine = fine;
            lastSnap = snap;
            initialized = true;
        }

        public float Update(
            float currentCursor,
            float sensitivity,
            bool fine,
            bool snap,
            float snapStep,
            float min,
            float max,
            float roundStep = 0.1f)
        {
            if (!initialized) Start(currentCursor, Math.Clamp(0f, min, max), fine, snap);
            if (!float.IsFinite(currentCursor) || !float.IsFinite(sensitivity))
                return Math.Clamp(CurrentValue, min, max);

            if (fine != lastFine || snap != lastSnap)
            {
                // Re-anchor at the current cursor & value so toggling Shift/Ctrl mid-drag never jumps!
                anchorCursor = currentCursor;
                anchorValue = CurrentValue;
                lastFine = fine;
                lastSnap = snap;
            }

            float scale = fine ? 0.2f : 1f;
            float raw = anchorValue + (currentCursor - anchorCursor) * sensitivity * scale;
            if (snap && snapStep > 0f && float.IsFinite(snapStep))
                raw = MathF.Round(raw / snapStep) * snapStep;
            else if (roundStep > 0f && float.IsFinite(roundStep))
                raw = MathF.Round(raw / roundStep) * roundStep;

            CurrentValue = Math.Clamp(raw, min, max);
            return CurrentValue;
        }
    }

    /// Projects a 2D mouse delta onto a screen-space projected 3D direction when `|dir| > 0.15`,
    /// falling back cleanly to horizontal `dx` when the normal points nearly straight into/out of the camera.
    internal static float ScreenAlignedDragDelta(float dx, float dy, float dirX, float dirY)
    {
        if (!float.IsFinite(dx) || !float.IsFinite(dy)) return 0f;
        if (!float.IsFinite(dirX) || !float.IsFinite(dirY)) return dx;
        float len = MathF.Sqrt(dirX * dirX + dirY * dirY);
        if (len <= 0.15f) return dx;
        return (dx * dirX + dy * dirY) / len;
    }

    /// Clamps camera-depth mm-per-pixel sensitivity to a comfortable, controllable range.
    internal static float ClampMmPerPixel(float mmPerPx) =>
        float.IsFinite(mmPerPx) ? Math.Clamp(mmPerPx, 0.05f, 4.0f) : 0.5f;

    internal static int StepInt(int current, int delta, int min, int max) =>
        Math.Clamp(current + delta, min, max);

    /// Unified modifier stepping across Live Drag, Popups, and Radial Wheel:
    /// Shift = FINE (`fineStep`), Ctrl = COARSE (`coarseStep`), neither = normal `normalStep`.
    internal static float StepFloat(
        float current,
        float normalStep,
        float fineStep,
        float coarseStep,
        bool shift,
        bool ctrl,
        int dir,
        float min,
        float max)
    {
        if (dir == 0 || !float.IsFinite(current)) return Math.Clamp(float.IsFinite(current) ? current : min, min, max);
        float step = shift ? fineStep : (ctrl ? coarseStep : normalStep);
        float next = MathF.Round((current + step * Math.Sign(dir)) * 1000f) / 1000f;
        return Math.Clamp(next, min, max);
    }

    /// Backwards-compatible overload (Shift = fine when shiftStep < step, or legacy step).
    internal static float StepFloat(float current, float step, float shiftStep, bool shift, int dir, float min, float max) =>
        StepFloat(current, step, shiftStep, step, shift, ctrl: false, dir, min, max);

    /// Maps `val` into `[0, 1]` for scrubber bar fill rendering.
    internal static float Normalized01(float val, float min, float max)
    {
        if (!float.IsFinite(val) || !float.IsFinite(min) || !float.IsFinite(max) || max <= min) return 0f;
        return Math.Clamp((val - min) / (max - min), 0f, 1f);
    }

    /// Lightweight FNV-1a checksum over vertex count, face count, and sampled coordinates (0.05 mm quantized)
    /// so external edits that move vertices without changing topology still auto-dismiss stale popups.
    internal static ulong ComputeMeshChecksum(int vertCount, int faceCount, ReadOnlySpan<float> sampleCoords)
    {
        const ulong Offset = 14695981039346656037UL;
        const ulong Prime = 1099511628211UL;
        ulong hash = Offset;
        hash = (hash ^ (ulong)(uint)vertCount) * Prime;
        hash = (hash ^ (ulong)(uint)faceCount) * Prime;
        for (int i = 0; i < sampleCoords.Length; i++)
        {
            float c = sampleCoords[i];
            int q = float.IsFinite(c) ? (int)MathF.Round(c * 20000f) : 0; // 0.05 mm resolution
            hash = (hash ^ (ulong)(uint)q) * Prime;
        }
        return hash;
    }

    /// Parses a typed numeric buffer (rejects empty, "-", ".", "-.") and clamps to `[min, max]`.
    internal static bool ParseTyped(string? buffer, float min, float max, out float value)
    {
        value = 0f;
        if (string.IsNullOrWhiteSpace(buffer)) return false;
        string trimmed = buffer.Trim();
        if (trimmed is "-" or "." or "-.") return false;
        if (!float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) || !float.IsFinite(parsed))
            return false;
        value = Math.Clamp(parsed, min, max);
        return true;
    }

    /// Reusable inline numeric text buffer for click-to-type inside popup fields and live drag HUD.
    internal sealed class InlineNumberBuffer
    {
        public string Text { get; private set; } = "";
        public bool HasText => Text.Length > 0;

        public void Clear() => Text = "";
        public void Set(string initial) => Text = initial ?? "";

        public void AppendDigit(char digit)
        {
            if (digit is < '0' or > '9' || Text.Length >= 12) return;
            Text += digit;
        }

        public void AppendDot()
        {
            if (Text.Contains('.') || Text.Length >= 12) return;
            Text += Text.TrimStart('-').Length == 0 ? "0." : ".";
        }

        public void ToggleSign()
        {
            Text = Text.StartsWith('-') ? Text[1..] : "-" + Text;
        }

        public void Backspace()
        {
            if (Text.Length > 0) Text = Text[..^1];
        }

        public bool TryParse(float min, float max, out float value) =>
            ParseTyped(Text, min, max, out value);
    }

    internal sealed class DragState
    {
        public DragPhase Phase { get; private set; } = DragPhase.Idle;
        public float Primary { get; set; }
        public int Secondary { get; set; }
        public bool PreviewValid { get; private set; } = true;
        public string Error { get; private set; } = "";
        public string Typed { get; set; } = "";

        public void Start(float initialPrimary, int initialSecondary = 0)
        {
            Phase = DragPhase.Dragging;
            Primary = initialPrimary;
            Secondary = initialSecondary;
            PreviewValid = true;
            Error = "";
            Typed = "";
        }

        public void UpdatePreview(bool valid, string? error = null)
        {
            PreviewValid = valid;
            Error = valid ? "" : (error ?? "");
        }

        public bool TryConfirm()
        {
            if (Phase != DragPhase.Dragging || !PreviewValid) return false;
            Phase = DragPhase.Confirmed;
            Typed = "";
            return true;
        }

        public void Cancel()
        {
            Phase = DragPhase.Cancelled;
            Typed = "";
            Error = "";
        }

        public void Reset()
        {
            Phase = DragPhase.Idle;
            Typed = "";
            Error = "";
            PreviewValid = true;
        }
    }
}
