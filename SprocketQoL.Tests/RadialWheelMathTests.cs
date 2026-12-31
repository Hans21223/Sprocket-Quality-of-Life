using SprocketQoL;

namespace SprocketQoL.Tests;

public static class RadialWheelMathTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("RadialWheelMathTests failed: " + message);
    }

    public static void Run()
    {
        // 1. HitTest: deadzone, inner ring (all 8 directions), outer sub-ring, outside, flick overshoot
        var dead = RadialWheelMath.HitTest(0f, 0f, -1, 0);
        Check(dead.Zone == WheelZone.Deadzone && dead.InnerIndex == -1 && dead.OuterIndex == -1, "center is deadzone");

        var deadEdge = RadialWheelMath.HitTest(RadialWheelMath.BaseInnerRadius - 1f, 0f, -1, 0);
        Check(deadEdge.Zone == WheelZone.Deadzone, "just inside inner radius is deadzone");

        // Slice 0 = up (0, -r), Slice 2 = right (+r, 0), Slice 4 = down (0, +r), Slice 6 = left (-r, 0)
        float midR = (RadialWheelMath.BaseInnerRadius + RadialWheelMath.BaseOuterRadius) * 0.5f;
        var up = RadialWheelMath.HitTest(0f, -midR, -1, 0);
        Check(up.Zone == WheelZone.Inner && up.InnerIndex == 0, $"up should be slice 0, got {up}");
        var right = RadialWheelMath.HitTest(midR, 0f, -1, 0);
        Check(right.Zone == WheelZone.Inner && right.InnerIndex == 2, $"right should be slice 2, got {right}");
        var down = RadialWheelMath.HitTest(0f, midR, -1, 0);
        Check(down.Zone == WheelZone.Inner && down.InnerIndex == 4, $"down should be slice 4, got {down}");
        var left = RadialWheelMath.HitTest(-midR, 0f, -1, 0);
        Check(left.Zone == WheelZone.Inner && left.InnerIndex == 6, $"left should be slice 6, got {left}");

        // Diagonals: 1 = up-right, 3 = down-right, 5 = down-left, 7 = up-left
        float diag = midR * 0.7071f;
        Check(RadialWheelMath.HitTest(diag, -diag, -1, 0).InnerIndex == 1, "up-right is slice 1");
        Check(RadialWheelMath.HitTest(diag, diag, -1, 0).InnerIndex == 3, "down-right is slice 3");
        Check(RadialWheelMath.HitTest(-diag, diag, -1, 0).InnerIndex == 5, "down-left is slice 5");
        Check(RadialWheelMath.HitTest(-diag, -diag, -1, 0).InnerIndex == 7, "up-left is slice 7");

        // Outer sub-ring hit test around slice 0 (up) with 4 sub-options
        float subMidR = (RadialWheelMath.BaseSubInnerRadius + RadialWheelMath.BaseSubOuterRadius) * 0.5f;
        for (int s = 0; s < 4; s++)
        {
            var (a0, a1) = RadialWheelMath.OuterWedgeAngles(0, s, 4);
            Check(a1 > a0, $"outer wedge {s} has positive span");
            float midAngle = (a0 + a1) * 0.5f;
            var outerHit = RadialWheelMath.HitTest(MathF.Cos(midAngle) * subMidR, MathF.Sin(midAngle) * subMidR, 0, 4);
            Check(outerHit.Zone == WheelZone.Outer && outerHit.InnerIndex == 0 && outerHit.OuterIndex == s,
                $"outer wedge {s} hit expected, got {outerHit}");
        }

        // Far outside when sub-ring is open should be Outside
        var farOut = RadialWheelMath.HitTest(0f, -RadialWheelMath.BaseSubOuterRadius * 1.5f, 0, 4);
        Check(farOut.Zone == WheelZone.Outside, $"far outside with sub-ring should be Outside, got {farOut}");

        // Flick overshoot when no sub-ring is open still selects the inner slice
        var overshoot = RadialWheelMath.HitTest(0f, -RadialWheelMath.BaseOuterRadius * 1.5f, -1, 0);
        Check(overshoot.Zone == WheelZone.Inner && overshoot.InnerIndex == 0, $"flick overshoot should hit inner slice 0, got {overshoot}");

        // 2. ClampCenter
        var clampedTL = RadialWheelMath.ClampCenter(10f, 10f, 200f, 1920f, 1080f, 12f);
        Check(MathF.Abs(clampedTL.X - 212f) < 0.01f && MathF.Abs(clampedTL.Y - 212f) < 0.01f, "top-left clamp");
        var clampedBR = RadialWheelMath.ClampCenter(1915f, 1075f, 200f, 1920f, 1080f, 12f);
        Check(MathF.Abs(clampedBR.X - (1920f - 212f)) < 0.01f && MathF.Abs(clampedBR.Y - (1080f - 212f)) < 0.01f, "bottom-right clamp");
        var clampedSmall = RadialWheelMath.ClampCenter(50f, 50f, 300f, 400f, 300f, 12f);
        Check(MathF.Abs(clampedSmall.X - 200f) < 0.01f && MathF.Abs(clampedSmall.Y - 150f) < 0.01f, "small screen centers wheel");

        // 3. IsTap
        Check(RadialWheelMath.IsTap(0.10f, 4f), "quick stationary click is tap");
        Check(RadialWheelMath.IsTap(RadialWheelMath.TapMaxSeconds, RadialWheelMath.TapMaxMovePx), "boundary tap");
        Check(!RadialWheelMath.IsTap(0.30f, 2f), "long hold is not tap");
        Check(!RadialWheelMath.IsTap(0.10f, 20f), "fast flick is not tap");

        // 4. ScrollDelta (Shift / Normal / Ctrl)
        Check(MathF.Abs(RadialWheelMath.ScrollDelta(5f, 1, shift: true, ctrl: false) - 1f) < 0.001f, "Shift fine step = 0.2x");
        Check(MathF.Abs(RadialWheelMath.ScrollDelta(5f, 1, shift: false, ctrl: false) - 5f) < 0.001f, "Normal step = 1x");
        Check(MathF.Abs(RadialWheelMath.ScrollDelta(5f, 1, shift: false, ctrl: true) - 25f) < 0.001f, "Ctrl coarse step = 5x");
        Check(MathF.Abs(RadialWheelMath.ScrollDelta(5f, -2, shift: false, ctrl: false) - (-10f)) < 0.001f, "negative ticks");
        Check(RadialWheelMath.ScrollDelta(5f, 0, shift: false, ctrl: false) == 0f, "zero ticks");

        // 5. WheelLayout: DefaultRing, Swap, SetSlice, Reset, ToJson/FromJson
        var layout = new RadialWheelMath.WheelLayout();
        foreach (WheelContext ctx in Enum.GetValues<WheelContext>())
        {
            var ring = RadialWheelMath.WheelLayout.DefaultRing(ctx);
            Check(ring.Length == RadialWheelMath.SliceCount, $"default ring {ctx} has 8 slices");
            Check(layout.GetSlice(ctx, 0) == ring[0], $"initial layout matches default for {ctx}");
        }

        string orig0 = layout.GetSlice(WheelContext.Edges, 0);
        string orig3 = layout.GetSlice(WheelContext.Edges, 3);
        layout.Swap(WheelContext.Edges, 0, 3);
        Check(layout.GetSlice(WheelContext.Edges, 0) == orig3 && layout.GetSlice(WheelContext.Edges, 3) == orig0, "Swap exchanges slices");

        layout.SetSlice(WheelContext.Faces, 2, "mesh.dissolve");
        Check(layout.GetSlice(WheelContext.Faces, 2) == "mesh.dissolve", "SetSlice updates target");

        string json = layout.ToJson();
        var reloaded = RadialWheelMath.WheelLayout.FromJson(json);
        Check(reloaded.GetSlice(WheelContext.Edges, 0) == orig3, "FromJson preserves swapped slice 0");
        Check(reloaded.GetSlice(WheelContext.Edges, 3) == orig0, "FromJson preserves swapped slice 3");
        Check(reloaded.GetSlice(WheelContext.Faces, 2) == "mesh.dissolve", "FromJson preserves custom slice");

        reloaded.Reset(WheelContext.Edges);
        Check(reloaded.GetSlice(WheelContext.Edges, 0) == orig0, "Reset restores default ring");

        var fallback = RadialWheelMath.WheelLayout.FromJson("{ invalid json");
        Check(fallback.GetSlice(WheelContext.Object, 0) == RadialWheelMath.WheelLayout.DefaultRing(WheelContext.Object)[0],
            "FromJson falls back to defaults on invalid JSON");

        Console.WriteLine("RadialWheelMathTests: OK");
    }
}
