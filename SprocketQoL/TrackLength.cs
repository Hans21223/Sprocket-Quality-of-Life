using Sprocket.UI;
using Sprocket.Vehicles.Tracks;
using Sprocket.Vehicles.Tracks.Editor;
using UnityEngine;

namespace SprocketQoL;

/// Tracks: link count, belt length, ground clearance, and nominal ground pressure in the Tracks panel.
internal static class TrackLength
{
    static IntPtr pressureOwner;
    static float pressureAt = -10;
    static (string Text, float AreaM2)? pressureCached;

    internal static void Draw(TrackEditor __instance, Panel layout) => Ui.Inspector("Track length", layout, () =>
    {
        var belt = __instance.selectedBelt;
        var ui = Ui.Drawer(layout);
        if (belt == null || ui == null || !RuntimeMetrics.TryTrackLength(belt.SegmentCount, belt.SegmentPitch, out double length)) return;
        Ui.Section(layout, "Track length");
        ui.InfoField($"{belt.SegmentCount} links of {belt.SegmentPitch * 1000d:0.#} mm: {length:0.00} m a side", 1);
        if (MeshTools.GroundClearanceText() is { Length: > 0 } clearance)
            ui.InfoField($"Ground clearance: {clearance}", 1);
        if (GroundPressureInfo() is { } gp)
            ui.InfoField($"Ground pressure: {gp.Text}\nTrack contact area: {gp.AreaM2:0.00} m²", 2);
    });

    /// Total vehicle weight divided by total track ground-contact area across all tracks on the vehicle (cached 0.5 s).
    static (string Text, float AreaM2)? GroundPressureInfo()
    {
        var editor = DesignEditor.Instance;
        var target = editor?.Core?.Target?.Pointer ?? IntPtr.Zero;
        if (target == IntPtr.Zero) return null;
        if (pressureOwner == target && Time.unscaledTime - pressureAt < 0.5f) return pressureCached;
        pressureOwner = target;
        pressureAt = Time.unscaledTime;

        var seen = new HashSet<IntPtr>();
        float totalAreaM2 = 0f;
        float massKg = 0f;
        foreach (var comp in editor!.AllComponents())
        {
            var track = comp?.TryCast<TrackAssembly>();
            if (track == null || !seen.Add(track.Pointer)) continue;
            if (massKg <= 0f) try { massKg = track.Vehicle?.Mass ?? 0f; } catch { }
            var belt = track.Belt;
            if (belt == null) continue;
            float widthM = 0f;
            try { widthM = belt.Width; } catch { }
            if (!float.IsFinite(widthM) || widthM <= 0f) continue;

            float contactLengthM = EstimateContactLength(track);
            if (float.IsFinite(contactLengthM) && contactLengthM > 0f)
                totalAreaM2 += contactLengthM * widthM;
        }

        string formatted = FeedbackQolMath.FormatGroundPressure(massKg, totalAreaM2);
        pressureCached = formatted.Length > 0 ? (formatted, totalAreaM2) : null;
        return pressureCached;
    }

    /// Longitudinal ground-contact length (metres) of one track assembly from its road-wheel centers along the track's forward axis.
    static float EstimateContactLength(TrackAssembly track)
    {
        var fwd = track.transform != null ? track.transform.forward : Vector3.forward;
        if (fwd.sqrMagnitude < 1e-6f) fwd = Vector3.forward;
        else fwd.Normalize();

        float minCenter = float.PositiveInfinity, maxCenter = float.NegativeInfinity;
        float minEdge = float.PositiveInfinity, maxEdge = float.NegativeInfinity;
        if (track.Suspensions != null)
        {
            foreach (var r in track.Suspensions.GetComponentsInChildren<Renderer>())
            {
                if (r == null || !r.gameObject.activeInHierarchy || !MeshTools.GeometryRenderer(r) || !MeshTools.Drawn(r)) continue;
                var b = MeshTools.WorldBox(r);
                float c = Vector3.Dot(b.center, fwd);
                float half = MathF.Abs(fwd.x) * b.extents.x + MathF.Abs(fwd.y) * b.extents.y + MathF.Abs(fwd.z) * b.extents.z;
                minCenter = MathF.Min(minCenter, c);
                maxCenter = MathF.Max(maxCenter, c);
                minEdge = MathF.Min(minEdge, c - half);
                maxEdge = MathF.Max(maxEdge, c + half);
            }
        }
        float centerSpan = maxCenter - minCenter;
        if (float.IsFinite(centerSpan) && centerSpan > 0.05f) return centerSpan;
        float edgeSpan = maxEdge - minEdge;
        if (float.IsFinite(edgeSpan) && edgeSpan > 0.05f) return edgeSpan;

        // Fallback if suspension wheel renderers aren't available: estimate from belt bounds.
        if (track.Belt != null)
        {
            foreach (var r in track.Belt.GetComponentsInChildren<Renderer>())
            {
                if (r == null || !r.gameObject.activeInHierarchy || !MeshTools.GeometryRenderer(r) || !MeshTools.Drawn(r)) continue;
                var b = MeshTools.WorldBox(r);
                float span = 2f * (MathF.Abs(fwd.x) * b.extents.x + MathF.Abs(fwd.y) * b.extents.y + MathF.Abs(fwd.z) * b.extents.z);
                if (float.IsFinite(span) && span > 0.05f) return span * 0.75f;
            }
        }
        return 0f;
    }
}
