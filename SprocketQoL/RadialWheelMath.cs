using System.Text.Json;
using System.Text.Json.Nodes;

namespace SprocketQoL;

public enum WheelContext
{
    Object = 0,
    Points = 1,
    Edges = 2,
    Faces = 3,
}

public enum WheelZone
{
    Deadzone = 0,
    Inner = 1,
    Outer = 2,
    Outside = 3,
}

public readonly record struct WheelHit(WheelZone Zone, int InnerIndex, int OuterIndex);

/// Pure-C# geometry, hit testing, scroll-stepping, and persistent layout logic for the 2.0 Radial Wheel Menu
/// and its Wheel-Shaped Customizer UI. Unit-tested offline in SprocketQoL.Tests.
public static class RadialWheelMath
{
    public const int SliceCount = 8;
    public const float BaseInnerRadius = 46f;
    public const float BaseOuterRadius = 142f;
    public const float BaseSubInnerRadius = 148f;
    public const float BaseSubOuterRadius = 224f;
    public const float TapMaxSeconds = 0.22f;
    public const float TapMaxMovePx = 12f;

    /// Clamps the wheel center so the full wheel (and outer sub-ring) stays comfortably inside the viewport.
    public static (float X, float Y) ClampCenter(float x, float y, float radius, float screenW, float screenH, float margin = 12f)
    {
        float r = Math.Max(0f, radius) + margin;
        float cx = screenW <= 2 * r ? screenW * 0.5f : Math.Clamp(x, r, screenW - r);
        float cy = screenH <= 2 * r ? screenH * 0.5f : Math.Clamp(y, r, screenH - r);
        return (cx, cy);
    }

    /// Angle in radians for slice `index` center: slice 0 is straight up (-PI/2), advancing clockwise in screen coords (Y down).
    public static float SliceCenterAngle(int index, int count = SliceCount)
    {
        if (count <= 0) return -MathF.PI * 0.5f;
        float step = MathF.Tau / count;
        return -MathF.PI * 0.5f + index * step;
    }

    /// Normalizes an angle delta into (-PI, PI].
    public static float WrapDelta(float angle)
    {
        while (angle <= -MathF.PI) angle += MathF.Tau;
        while (angle > MathF.PI) angle -= MathF.Tau;
        return angle;
    }

    /// Maps screen-space vector (dx, dy) with Y-down into an inner slice index [0..count-1].
    public static int AngleToSlice(float dx, float dy, int count = SliceCount)
    {
        if (count <= 0) return -1;
        float a = MathF.Atan2(dy, dx); // 0 = right, +PI/2 = down, -PI/2 = up
        float step = MathF.Tau / count;
        // Shift so slice 0 spans [-PI/2 - step/2, -PI/2 + step/2]
        float shifted = a - (-MathF.PI * 0.5f - step * 0.5f);
        shifted %= MathF.Tau;
        if (shifted < 0) shifted += MathF.Tau;
        int idx = (int)(shifted / step);
        return Math.Clamp(idx, 0, count - 1);
    }

    /// Angular span (in radians) for each outer sub-slice wedge.
    public static float SubWedgeSpan(int subCount) => subCount <= 0 ? 0f : Math.Min(MathF.Tau / 10f, (MathF.PI * 0.85f) / Math.Max(1, subCount));

    /// Computes start and end angles for outer sub-slice `subIndex` fanned around `parentSliceIndex`.
    public static (float Start, float End) OuterWedgeAngles(int parentSliceIndex, int subIndex, int subCount, int innerCount = SliceCount)
    {
        float parentAngle = SliceCenterAngle(parentSliceIndex, innerCount);
        float span = SubWedgeSpan(subCount);
        float total = span * subCount;
        float start = parentAngle - total * 0.5f + subIndex * span;
        return (start, start + span);
    }

    /// Hit-tests cursor offset (dx, dy) from wheel center against deadzone, inner ring, and optional expanded outer sub-ring.
    public static WheelHit HitTest(float dx, float dy, int activeParentSlice, int activeSubCount, float uiScale = 1f, int innerCount = SliceCount)
    {
        float scale = Math.Clamp(uiScale, 0.5f, 2.5f);
        float r = MathF.Sqrt(dx * dx + dy * dy);
        float innerR = BaseInnerRadius * scale;
        float outerR = BaseOuterRadius * scale;
        float subInnerR = BaseSubInnerRadius * scale;
        float subOuterR = BaseSubOuterRadius * scale;

        if (r < innerR) return new WheelHit(WheelZone.Deadzone, -1, -1);

        int slice = AngleToSlice(dx, dy, innerCount);
        if (r <= outerR) return new WheelHit(WheelZone.Inner, slice, -1);

        if (activeParentSlice >= 0 && activeSubCount > 0 && r >= subInnerR * 0.96f && r <= subOuterR * 1.15f)
        {
            float angle = MathF.Atan2(dy, dx);
            float parentAngle = SliceCenterAngle(activeParentSlice, innerCount);
            float span = SubWedgeSpan(activeSubCount);
            float total = span * activeSubCount;
            float rel = WrapDelta(angle - parentAngle);
            if (MathF.Abs(rel) <= total * 0.5f)
            {
                int subIdx = (int)((rel + total * 0.5f) / span);
                subIdx = Math.Clamp(subIdx, 0, activeSubCount - 1);
                return new WheelHit(WheelZone.Outer, activeParentSlice, subIdx);
            }
        }

        // Farther out along an inner slice's direction (flick overshoot) still counts as that inner slice if no sub-ring hit
        if (r > outerR && activeSubCount <= 0)
            return new WheelHit(WheelZone.Inner, slice, -1);

        return new WheelHit(WheelZone.Outside, slice, -1);
    }

    /// Determines whether a press-release was a quick tap (keeps wheel open) vs a hold-and-flick.
    public static bool IsTap(float heldSeconds, float moveDistancePx) => heldSeconds <= TapMaxSeconds && moveDistancePx <= TapMaxMovePx;

    /// Consistent Shift (fine) / Normal / Ctrl (coarse) step multiplier for wheel scroll and sliders.
    public static float ScrollDelta(float baseStep, int wheelTicks, bool shift, bool ctrl)
    {
        if (wheelTicks == 0) return 0f;
        float mult = shift ? 0.2f : ctrl ? 5f : 1f;
        return baseStep * mult * wheelTicks;
    }

    /// Persistent 8-slice layout per WheelContext.
    public sealed class WheelLayout
    {
        public Dictionary<WheelContext, string[]> Rings { get; } = new();

        public WheelLayout()
        {
            foreach (WheelContext ctx in Enum.GetValues<WheelContext>())
                Rings[ctx] = DefaultRing(ctx);
        }

        public static string[] DefaultRing(WheelContext ctx) => ctx switch
        {
            WheelContext.Points => new[]
            {
                "mesh.flatten",
                "mesh.circle",
                "mesh.merge",
                "group.origin",
                "mesh.proportional",
                "mesh.fix_mirror",
                "group.visibility",
                "group.view",
            },
            WheelContext.Edges => new[]
            {
                "group.bridge",
                "group.fillet",
                "mesh.bevel",
                "group.loopcut",
                "mesh.smooth_edge",
                "mesh.dissolve",
                "group.visibility",
                "group.view",
            },
            WheelContext.Faces => new[]
            {
                "group.extrude",
                "mesh.inset",
                "group.bridge",
                "group.hole",
                "mesh.merge_faces",
                "mesh.select_flat",
                "mesh.separate",
                "group.visibility",
            },
            _ => new[] // WheelContext.Object
            {
                "group.boolean",
                "group.paint",
                "group.cloth",
                "group.origin",
                "obj.duplicate",
                "obj.mirror",
                "group.visibility",
                "group.view",
            },
        };

        public string GetSlice(WheelContext ctx, int index)
        {
            if (!Rings.TryGetValue(ctx, out var arr) || index < 0 || index >= arr.Length) return "";
            return arr[index] ?? "";
        }

        public void SetSlice(WheelContext ctx, int index, string actionId)
        {
            if (!Rings.TryGetValue(ctx, out var arr)) Rings[ctx] = arr = DefaultRing(ctx);
            if (index >= 0 && index < arr.Length) arr[index] = actionId ?? "";
        }

        public void Swap(WheelContext ctx, int a, int b)
        {
            if (!Rings.TryGetValue(ctx, out var arr)) return;
            if (a < 0 || b < 0 || a >= arr.Length || b >= arr.Length || a == b) return;
            (arr[a], arr[b]) = (arr[b], arr[a]);
        }

        public void Reset(WheelContext ctx) => Rings[ctx] = DefaultRing(ctx);

        public string ToJson()
        {
            var root = new JsonObject();
            foreach (var (ctx, arr) in Rings)
            {
                var ja = new JsonArray();
                foreach (var id in arr) ja.Add(id ?? "");
                root[ctx.ToString()] = ja;
            }
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
                root.WriteTo(writer);
            return System.Text.Encoding.UTF8.GetString(ms.ToArray());
        }

        public static WheelLayout FromJson(string? json)
        {
            var layout = new WheelLayout();
            if (string.IsNullOrWhiteSpace(json)) return layout;
            try
            {
                if (JsonNode.Parse(json) is not JsonObject root) return layout;
                foreach (WheelContext ctx in Enum.GetValues<WheelContext>())
                {
                    if (root[ctx.ToString()] is not JsonArray ja) continue;
                    var arr = DefaultRing(ctx);
                    for (int i = 0; i < Math.Min(SliceCount, ja.Count); i++)
                        arr[i] = ja[i]?.GetValue<string>() ?? "";
                    layout.Rings[ctx] = arr;
                }
            }
            catch { }
            return layout;
        }
    }
}
