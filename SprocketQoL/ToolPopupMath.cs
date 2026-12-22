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

    internal static int StepInt(int current, int delta, int min, int max) =>
        Math.Clamp(current + delta, min, max);

    internal static float StepFloat(float current, float step, float shiftStep, bool shift, int dir, float min, float max)
    {
        if (dir == 0) return Math.Clamp(current, min, max);
        float d = (shift ? shiftStep : step) * Math.Sign(dir);
        float next = MathF.Round((current + d) * 100f) / 100f;
        return Math.Clamp(next, min, max);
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
