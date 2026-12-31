using System.Numerics;

namespace SprocketQoL;

public enum DrawingPreviewTab { Colour, Lines, SeeThrough, Blueprint }
public enum DrawingLineMode { CleanOutlines, FullWireframe, None }
public enum DrawingPaperTone { White, Cream, AgedPaper, LightGrey, Custom }
public enum DrawingStylePreset { Clean, BookPrint, VintageManual, TechnicalBlue, Custom }
public enum DrawingGridMode { Off = 0, Behind = 1, Over = 2 }

public sealed record DrawingStudioSettings(
    DrawingLineMode LineMode,
    float LineStrength,          // 0..100
    float LineDarkness,          // 0..100 (100 = black ink, 0 = light grey)
    bool SeeThroughSilhouette,
    float SeeThroughMix,         // 0..100 (50 = default 50/50)
    DrawingPaperTone PaperTone,
    float Brightness,            // -50..+50
    float Contrast,              // -50..+50
    float Saturation,            // -100..+50
    float Warmth,                // 0..100 (sepia/warm book tint)
    float PaperGrain,            // 0..100 (deterministic paper texture)
    bool BlueprintGrid,
    float GridStrength,          // 0..100
    bool ShowElevation = false,
    bool ShowTraverse = false,
    bool ShowTurretRotation = false,
    string CustomBgHex = "#FFFFFF",
    float GridDarkness = 50f,    // 0..100 (0 = faint, 100 = deep black / high contrast)
    float LineThickness = 3f,    // 1..4 px on full-res sheet (3 px matches Studio preview 1:1)
    float CreaseAngleDeg = 18f,  // 5..60° minimum crease angle in Clean outlines mode
    bool ShowRivets = false,     // crisp 1 px micro-details (< 75 mm) in Clean outlines mode
    DrawingGridMode GridMode = DrawingGridMode.Off
)
{
    public DrawingGridMode EffectiveGridMode =>
        GridMode != DrawingGridMode.Off ? GridMode : (BlueprintGrid ? DrawingGridMode.Behind : DrawingGridMode.Off);

    public static DrawingStudioSettings FromPreset(DrawingStylePreset preset) => preset switch
    {
        DrawingStylePreset.BookPrint => new(
            LineMode: DrawingLineMode.FullWireframe,
            LineStrength: 78f,
            LineDarkness: 75f,
            SeeThroughSilhouette: false,
            SeeThroughMix: 50f,
            PaperTone: DrawingPaperTone.Cream,
            Brightness: 16f,
            Contrast: -12f,
            Saturation: -32f,
            Warmth: 22f,
            PaperGrain: 38f,
            BlueprintGrid: false,
            GridStrength: 20f),

        DrawingStylePreset.VintageManual => new(
            LineMode: DrawingLineMode.FullWireframe,
            LineStrength: 88f,
            LineDarkness: 68f,
            SeeThroughSilhouette: false,
            SeeThroughMix: 50f,
            PaperTone: DrawingPaperTone.AgedPaper,
            Brightness: 12f,
            Contrast: -18f,
            Saturation: -55f,
            Warmth: 48f,
            PaperGrain: 62f,
            BlueprintGrid: false,
            GridStrength: 20f),

        DrawingStylePreset.TechnicalBlue => new(
            LineMode: DrawingLineMode.CleanOutlines,
            LineStrength: 100f,
            LineDarkness: 100f,
            SeeThroughSilhouette: true,
            SeeThroughMix: 50f,
            PaperTone: DrawingPaperTone.White,
            Brightness: 0f,
            Contrast: 0f,
            Saturation: 0f,
            Warmth: 0f,
            PaperGrain: 0f,
            BlueprintGrid: true,
            GridStrength: 28f,
            GridMode: DrawingGridMode.Behind),

        _ => new( // Clean (modern default)
            LineMode: DrawingLineMode.CleanOutlines,
            LineStrength: 100f,
            LineDarkness: 80f,
            SeeThroughSilhouette: true,
            SeeThroughMix: 50f,
            PaperTone: DrawingPaperTone.White,
            Brightness: 0f,
            Contrast: 0f,
            Saturation: 0f,
            Warmth: 0f,
            PaperGrain: 0f,
            BlueprintGrid: false,
            GridStrength: 20f),
    };
}

/// Pure, allocation-light compositing and color-grading math for Drawing Sheet Studio.
/// Shared by realtime preview, full-resolution PNG export, and offline unit tests.
public static class DrawingStudioMath
{
    public const float MinZoom = 1f;
    public const float MaxZoom = 4f;

    /// Normalized preview viewport state: Zoom in [1, 4], CenterX/CenterY in [0, 1] UV space.
    public readonly record struct PreviewViewport(float Zoom, float CenterX, float CenterY)
    {
        public static readonly PreviewViewport Fit = new(1f, 0.5f, 0.5f);
    }

    /// Clamps zoom to [MinZoom, MaxZoom] and keeps the visible UV window inside [0, 1] x [0, 1].
    public static PreviewViewport ClampViewport(PreviewViewport vp)
    {
        float zoom = float.IsFinite(vp.Zoom) ? Math.Clamp(vp.Zoom, MinZoom, MaxZoom) : MinZoom;
        float half = 0.5f / zoom;
        float cx = float.IsFinite(vp.CenterX) ? Math.Clamp(vp.CenterX, half, 1f - half) : 0.5f;
        float cy = float.IsFinite(vp.CenterY) ? Math.Clamp(vp.CenterY, half, 1f - half) : 0.5f;
        return new PreviewViewport(zoom, cx, cy);
    }

    /// Computes the bottom-up UV rectangle (U, V, Width, Height) for Unity RawImage.uvRect.
    public static (float U, float V, float Width, float Height) ViewportUvRect(PreviewViewport vp)
    {
        var c = ClampViewport(vp);
        float span = 1f / c.Zoom;
        return (c.CenterX - span * 0.5f, c.CenterY - span * 0.5f, span, span);
    }

    /// Zooms around a normalized cursor position (cursorNormX, cursorNormY in [0, 1]) so the
    /// pixel under the cursor stays anchored while zooming.
    public static PreviewViewport ZoomAt(PreviewViewport vp, float zoomFactor, float cursorNormX, float cursorNormY)
    {
        if (!float.IsFinite(zoomFactor) || zoomFactor <= 0f) return ClampViewport(vp);
        var cur = ClampViewport(vp);
        float nx = float.IsFinite(cursorNormX) ? Math.Clamp(cursorNormX, 0f, 1f) : 0.5f;
        float ny = float.IsFinite(cursorNormY) ? Math.Clamp(cursorNormY, 0f, 1f) : 0.5f;
        float curSpan = 1f / cur.Zoom;
        float imgU = (cur.CenterX - curSpan * 0.5f) + nx * curSpan;
        float imgV = (cur.CenterY - curSpan * 0.5f) + ny * curSpan;

        float nextZoom = Math.Clamp(cur.Zoom * zoomFactor, MinZoom, MaxZoom);
        float nextSpan = 1f / nextZoom;
        float nextCx = imgU + (0.5f - nx) * nextSpan;
        float nextCy = imgV + (0.5f - ny) * nextSpan;
        return ClampViewport(new PreviewViewport(nextZoom, nextCx, nextCy));
    }

    /// Pans the viewport by a drag delta expressed as a fraction of the preview stage size.
    /// Positive deltaNormX/deltaNormY drags the sheet right/up (moving the camera center left/down).
    public static PreviewViewport PanBy(PreviewViewport vp, float deltaNormX, float deltaNormY)
    {
        var cur = ClampViewport(vp);
        if (!float.IsFinite(deltaNormX) || !float.IsFinite(deltaNormY)) return cur;
        float inv = 1f / cur.Zoom;
        return ClampViewport(new PreviewViewport(cur.Zoom, cur.CenterX - deltaNormX * inv, cur.CenterY - deltaNormY * inv));
    }

    /// Converts a PreviewViewport into clamped integer pixel crop bounds for an image of size (imageWidth, imageHeight).
    public static (int X, int Y, int Width, int Height) ViewportPixelCrop(PreviewViewport vp, int imageWidth, int imageHeight)
    {
        if (imageWidth <= 0 || imageHeight <= 0) return (0, 0, 0, 0);
        var (u, v, uw, vh) = ViewportUvRect(vp);
        int x = Math.Clamp((int)MathF.Floor(u * imageWidth), 0, imageWidth - 1);
        int y = Math.Clamp((int)MathF.Floor(v * imageHeight), 0, imageHeight - 1);
        int w = Math.Clamp((int)MathF.Round(uw * imageWidth), 1, imageWidth - x);
        int h = Math.Clamp((int)MathF.Round(vh * imageHeight), 1, imageHeight - y);
        return (x, y, w, h);
    }
    /// Deterministic fast hash in [-1, 1] for stable paper grain with zero flicker across redraws.
    public static float GrainAt(int x, int y)
    {
        unchecked
        {
            uint h = (uint)(x * 374761393 + y * 668265263);
            h = (h ^ (h >> 13)) * 1274126177u;
            h ^= h >> 16;
            return (h & 0xFFFF) / 32767.5f - 1f;
        }
    }

    public static bool TryParseHexColor(string? hex, out byte r, out byte g, out byte b)
    {
        r = g = b = 255;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var s = hex.Trim();
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length == 3)
            s = $"{s[0]}{s[0]}{s[1]}{s[1]}{s[2]}{s[2]}";
        if (s.Length != 6) return false;
        if (!byte.TryParse(s.AsSpan(0, 2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out r)) return false;
        if (!byte.TryParse(s.AsSpan(2, 2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out g)) return false;
        if (!byte.TryParse(s.AsSpan(4, 2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out b)) return false;
        return true;
    }

    public static string FormatHexColor(byte r, byte g, byte b) => $"#{r:X2}{g:X2}{b:X2}";

    public static (byte R, byte G, byte B) HsvToRgb(float hDeg, float s, float v)
    {
        float h = ((hDeg % 360f) + 360f) % 360f;
        s = Math.Clamp(s, 0f, 1f);
        v = Math.Clamp(v, 0f, 1f);
        float c = v * s;
        float x = c * (1f - MathF.Abs((h / 60f) % 2f - 1f));
        float m = v - c;
        float r1, g1, b1;
        if (h < 60f) { r1 = c; g1 = x; b1 = 0f; }
        else if (h < 120f) { r1 = x; g1 = c; b1 = 0f; }
        else if (h < 180f) { r1 = 0f; g1 = c; b1 = x; }
        else if (h < 240f) { r1 = 0f; g1 = x; b1 = c; }
        else if (h < 300f) { r1 = x; g1 = 0f; b1 = c; }
        else { r1 = c; g1 = 0f; b1 = x; }
        return (ToByte(r1 + m), ToByte(g1 + m), ToByte(b1 + m));
    }

    public static (float H, float S, float V) RgbToHsv(byte r, byte g, byte b)
    {
        float fr = r / 255f, fg = g / 255f, fb = b / 255f;
        float max = MathF.Max(fr, MathF.Max(fg, fb));
        float min = MathF.Min(fr, MathF.Min(fg, fb));
        float delta = max - min;
        float h = 0f;
        if (delta > 1e-6f)
        {
            if (max == fr) h = 60f * (((fg - fb) / delta) % 6f);
            else if (max == fg) h = 60f * (((fb - fr) / delta) + 2f);
            else h = 60f * (((fr - fg) / delta) + 4f);
            if (h < 0f) h += 360f;
        }
        float s = max > 1e-6f ? delta / max : 0f;
        return (h, s, max);
    }

    public static (byte R, byte G, byte B) PaperBase(DrawingPaperTone tone, string? customBgHex = null) => tone switch
    {
        DrawingPaperTone.Cream => (246, 241, 229),
        DrawingPaperTone.AgedPaper => (234, 223, 198),
        DrawingPaperTone.LightGrey => (238, 240, 242),
        DrawingPaperTone.Custom => TryParseHexColor(customBgHex, out byte r, out byte g, out byte b) ? (r, g, b) : ((byte)255, (byte)255, (byte)255),
        _ => (255, 255, 255),
    };

    /// Computes ink grey level from LineDarkness (0..100).
    /// On light paper: 100% = 0 (deep black), 0% = 160 (light pencil).
    /// On dark paper: 0% = 85 (dim grey), 100% = 242 (crisp bright white).
    public static byte InkGrey(float darknessPercent, bool darkBackground = false)
    {
        float t = Math.Clamp(darknessPercent / 100f, 0f, 1f);
        return darkBackground
            ? (byte)MathF.Round(85f + 157f * t)
            : (byte)MathF.Round(160f * (1f - t));
    }

    /// Applies Brightness, Contrast, Saturation, Warmth/Sepia, and PaperGrain to a single RGB pixel.
    public static (byte R, byte G, byte B) GradePixel(byte r, byte g, byte b, int x, int y, DrawingStudioSettings s)
    {
        float fr = r / 255f, fg = g / 255f, fb = b / 255f;

        // Brightness (-50..+50 -> -0.35..+0.35 lift)
        float bright = Math.Clamp(s.Brightness, -50f, 50f) * 0.007f;
        fr += bright; fg += bright; fb += bright;

        // Contrast (-50..+50 -> 0.5..1.5 around 0.5)
        float contrast = 1f + Math.Clamp(s.Contrast, -50f, 50f) * 0.01f;
        fr = (fr - 0.5f) * contrast + 0.5f;
        fg = (fg - 0.5f) * contrast + 0.5f;
        fb = (fb - 0.5f) * contrast + 0.5f;

        // Saturation (-100..+50 -> 0..1.5)
        float sat = 1f + Math.Clamp(s.Saturation, -100f, 50f) * 0.01f;
        float lum = 0.299f * fr + 0.587f * fg + 0.114f * fb;
        fr = lum + (fr - lum) * sat;
        fg = lum + (fg - lum) * sat;
        fb = lum + (fb - lum) * sat;

        // Warmth / Sepia tint (0..100%)
        float warm = Math.Clamp(s.Warmth, 0f, 100f) * 0.0085f;
        if (warm > 0.0001f)
        {
            float sr = Math.Min(1f, fr * 0.393f + fg * 0.769f + fb * 0.189f);
            float sg = Math.Min(1f, fr * 0.349f + fg * 0.686f + fb * 0.168f);
            float sb = Math.Min(1f, fr * 0.272f + fg * 0.534f + fb * 0.131f);
            fr += (sr - fr) * warm;
            fg += (sg - fg) * warm;
            fb += (sb - fb) * warm;
        }

        // Paper grain (0..100% -> +/-0.055 subtle book paper texture)
        float grainAmt = Math.Clamp(s.PaperGrain, 0f, 100f) * 0.00055f;
        if (grainAmt > 0.00001f)
        {
            float n = GrainAt(x, y) * grainAmt;
            fr += n; fg += n * 0.95f; fb += n * 0.85f;
        }

        return (ToByte(fr), ToByte(fg), ToByte(fb));
    }

    public static (byte R, byte G, byte B) PaperPixel(DrawingPaperTone tone, int x, int y, float paperGrain, string? customBgHex = null)
    {
        var (pr, pg, pb) = PaperBase(tone, customBgHex);
        float grainAmt = Math.Clamp(paperGrain, 0f, 100f) * 0.00045f;
        if (grainAmt <= 0.00001f) return (pr, pg, pb);
        float n = GrainAt(x, y) * grainAmt * 255f;
        return (ClampByte(pr + n), ClampByte(pg + n * 0.95f), ClampByte(pb + n * 0.85f));
    }

    /// Computes target grid line grey level from GridDarkness (0..100).
    /// On light paper: 0% = soft grey (210), 100% = deep black (0).
    /// On dark paper: 0% = subtle mid-dark (65), 100% = crisp light (255).
    public static byte GridLineGrey(float gridDarknessPercent, bool darkBackground)
    {
        float t = float.IsFinite(gridDarknessPercent) ? Math.Clamp(gridDarknessPercent / 100f, 0f, 1f) : 0.5f;
        return darkBackground
            ? (byte)MathF.Round(65f + 190f * t)
            : (byte)MathF.Round(210f * (1f - t));
    }

    /// Dilates a 1-px line mask to the requested stroke thickness (1..4 px) for crisp full-res PNG export.
    /// Thickness 1 returns the original mask with zero allocation; 2 uses a 2x2 stamp; 3 uses a crisp 3x3 cross
    /// matching Studio preview visual weight; 4 uses a bold 3x3 square + cardinal reach.
    public static bool[] DilateMask(bool[] mask, int width, int height, int thickness)
    {
        if (thickness <= 1 || width <= 0 || height <= 0 || mask.Length != width * height) return mask;
        var dst = new bool[mask.Length];
        if (thickness == 2)
        {
            for (int y = 0; y < height; y++)
            {
                int row = y * width;
                int nextRow = y + 1 < height ? (y + 1) * width : row;
                for (int x = 0; x < width; x++)
                {
                    if (!mask[row + x]) continue;
                    dst[row + x] = true;
                    int nx = x + 1 < width ? x + 1 : x;
                    dst[row + nx] = true;
                    dst[nextRow + x] = true;
                    dst[nextRow + nx] = true;
                }
            }
            return dst;
        }
        if (thickness == 3)
        {
            for (int y = 0; y < height; y++)
            {
                int row = y * width;
                for (int x = 0; x < width; x++)
                {
                    if (!mask[row + x]) continue;
                    dst[row + x] = true;
                    if (x > 0) dst[row + x - 1] = true;
                    if (x + 1 < width) dst[row + x + 1] = true;
                    if (y > 0) dst[row - width + x] = true;
                    if (y + 1 < height) dst[row + width + x] = true;
                }
            }
            return dst;
        }
        // thickness >= 4: full 3x3 block + cardinal ±2
        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            int y0 = Math.Max(0, y - 1), y1 = Math.Min(height - 1, y + 1);
            for (int x = 0; x < width; x++)
            {
                if (!mask[row + x]) continue;
                int x0 = Math.Max(0, x - 1), x1 = Math.Min(width - 1, x + 1);
                for (int sy = y0; sy <= y1; sy++)
                {
                    int sRow = sy * width;
                    for (int sx = x0; sx <= x1; sx++) dst[sRow + sx] = true;
                }
                if (x >= 2) dst[row + x - 2] = true;
                if (x + 2 < width) dst[row + x + 2] = true;
                if (y >= 2) dst[row - 2 * width + x] = true;
                if (y + 2 < height) dst[row + 2 * width + x] = true;
            }
        }
        return dst;
    }

    /// Composites a 0.25 m minor / 1 m major (every 4th line) paper grid onto an RGB buffer beneath
    /// vehicle pixels and annotations. Visits only grid rows/columns with zero double-darkening at intersections.
    /// When `maskOut` is provided (length == width * height), skips any pixel where `maskOut[y * width + x]` is true.
    public static void ApplyPaperGrid(
        byte[] rgb, int width, int height, int gridStep,
        float gridStrengthPercent, float gridDarknessPercent, bool darkBackground, int lineWidth = 1, bool[]? maskOut = null)
    {
        if (gridStep <= 0 || width <= 0 || height <= 0 || (long)width * height * 3 != rgb.Length) return;
        float strength = float.IsFinite(gridStrengthPercent) ? Math.Clamp(gridStrengthPercent / 100f, 0f, 1f) : 0.2f;
        if (strength <= 0.0001f) return;
        int lw = Math.Clamp(lineWidth, 1, Math.Max(1, gridStep / 2));
        bool useMask = maskOut != null && maskOut.Length == width * height;

        byte lineGrey = GridLineGrey(gridDarknessPercent, darkBackground);
        float minorAlpha = strength * 0.45f;
        float majorAlpha = strength;

        static void BlendPixel(byte[] buf, int q, byte target, float a)
        {
            float inv = 1f - a;
            buf[q] = (byte)MathF.Round(buf[q] * inv + target * a);
            buf[q + 1] = (byte)MathF.Round(buf[q + 1] * inv + target * a);
            buf[q + 2] = (byte)MathF.Round(buf[q + 2] * inv + target * a);
        }

        // Pass 1: horizontal grid bands (handling major/minor intersections in one blend so intersections never double-darken)
        for (int gy = 0; gy < height; gy += gridStep)
        {
            bool rowMajor = (gy / gridStep) % 4 == 0;
            int yEnd = Math.Min(height, gy + lw);
            for (int y = gy; y < yEnd; y++)
            {
                int rowBase = y * width;
                for (int x = 0; x < width; x++)
                {
                    int p = rowBase + x;
                    if (useMask && maskOut![p]) continue;
                    bool onCol = (x % gridStep) < lw;
                    bool major = rowMajor || (onCol && (x / gridStep) % 4 == 0);
                    BlendPixel(rgb, p * 3, lineGrey, major ? majorAlpha : minorAlpha);
                }
            }
        }

        // Pass 2: vertical grid bands (skipping rows already blended in Pass 1)
        for (int gx = 0; gx < width; gx += gridStep)
        {
            bool colMajor = (gx / gridStep) % 4 == 0;
            float a = colMajor ? majorAlpha : minorAlpha;
            int xEnd = Math.Min(width, gx + lw);
            for (int y = 0; y < height; y++)
            {
                if ((y % gridStep) < lw) continue;
                int rowBase = y * width;
                for (int x = gx; x < xEnd; x++)
                {
                    int p = rowBase + x;
                    if (useMask && maskOut![p]) continue;
                    BlendPixel(rgb, p * 3, lineGrey, a);
                }
            }
        }
    }

    /// Downsamples an RGB buffer by integer step `step` (2x2 or NxN box average) for fast realtime preview.
    public static byte[] DownsampleRgb(byte[] src, int srcW, int srcH, int step, out int dstW, out int dstH)
    {
        step = Math.Max(1, step);
        dstW = Math.Max(1, (srcW + step - 1) / step);
        dstH = Math.Max(1, (srcH + step - 1) / step);
        if (step == 1) return (byte[])src.Clone();
        var dst = new byte[dstW * dstH * 3];
        for (int dy = 0; dy < dstH; dy++)
        {
            int sy0 = dy * step, sy1 = Math.Min(srcH, sy0 + step);
            for (int dx = 0; dx < dstW; dx++)
            {
                int sx0 = dx * step, sx1 = Math.Min(srcW, sx0 + step);
                int r = 0, g = 0, b = 0, count = 0;
                for (int sy = sy0; sy < sy1; sy++)
                {
                    int row = sy * srcW;
                    for (int sx = sx0; sx < sx1; sx++)
                    {
                        int idx = (row + sx) * 3;
                        r += src[idx]; g += src[idx + 1]; b += src[idx + 2];
                        count++;
                    }
                }
                int q = (dy * dstW + dx) * 3;
                dst[q] = (byte)(r / count);
                dst[q + 1] = (byte)(g / count);
                dst[q + 2] = (byte)(b / count);
            }
        }
        return dst;
    }

    /// Downsamples a boolean mask (OR-pooled so thin 1px wireframe/outline lines stay crisp in preview).
    public static bool[] DownsampleMask(bool[] src, int srcW, int srcH, int step, out int dstW, out int dstH)
    {
        step = Math.Max(1, step);
        dstW = Math.Max(1, (srcW + step - 1) / step);
        dstH = Math.Max(1, (srcH + step - 1) / step);
        if (step == 1) return (bool[])src.Clone();
        var dst = new bool[dstW * dstH];
        for (int dy = 0; dy < dstH; dy++)
        {
            int sy0 = dy * step, sy1 = Math.Min(srcH, sy0 + step);
            for (int dx = 0; dx < dstW; dx++)
            {
                int sx0 = dx * step, sx1 = Math.Min(srcW, sx0 + step);
                bool any = false;
                for (int sy = sy0; sy < sy1 && !any; sy++)
                {
                    int row = sy * srcW;
                    for (int sx = sx0; sx < sx1; sx++)
                        if (src[row + sx]) { any = true; break; }
                }
                dst[dy * dstW + dx] = any;
            }
        }
        return dst;
    }

    /// Downsamples a per-pixel byte map by taking the block maximum over each step x step cell
    /// (used for CreaseAngleDeg so live Studio threshold scrubbing stays accurate in preview).
    public static byte[] DownsampleMaxBytes(byte[] src, int srcW, int srcH, int step, out int dstW, out int dstH)
    {
        step = Math.Max(1, step);
        dstW = Math.Max(1, (srcW + step - 1) / step);
        dstH = Math.Max(1, (srcH + step - 1) / step);
        if (step == 1) return (byte[])src.Clone();
        var dst = new byte[dstW * dstH];
        for (int dy = 0; dy < dstH; dy++)
        {
            int sy0 = dy * step, sy1 = Math.Min(srcH, sy0 + step);
            for (int dx = 0; dx < dstW; dx++)
            {
                int sx0 = dx * step, sx1 = Math.Min(srcW, sx0 + step);
                byte maxVal = 0;
                for (int sy = sy0; sy < sy1; sy++)
                {
                    int row = sy * srcW;
                    for (int sx = sx0; sx < sx1; sx++)
                    {
                        byte v = src[row + sx];
                        if (v > maxVal) maxVal = v;
                    }
                }
                dst[dy * dstW + dx] = maxVal;
            }
        }
        return dst;
    }

    /// Computes a clean integer downsample factor so the realtime preview fits within `maxWidth`.
    public static int PreviewStep(int fullWidth, int maxWidth = 820) =>
        fullWidth <= maxWidth || maxWidth <= 0 ? 1 : Math.Max(1, (int)MathF.Ceiling(fullWidth / (float)maxWidth));

    /// Converts a bottom-up RGB byte buffer into RGBA32 for Unity Texture2D.LoadRawTextureData.
    public static byte[] RgbToRgba(byte[] rgb)
    {
        var rgba = new byte[(rgb.Length / 3) * 4];
        RgbToRgba(rgb, rgba);
        return rgba;
    }

    /// Zero-allocation overload: writes RGBA32 bytes into a pre-allocated destination buffer.
    public static void RgbToRgba(byte[] rgb, byte[] rgba)
    {
        int pixels = Math.Min(rgb.Length / 3, rgba.Length / 4);
        for (int p = 0; p < pixels; p++)
        {
            int s = p * 3, d = p * 4;
            rgba[d] = rgb[s];
            rgba[d + 1] = rgb[s + 1];
            rgba[d + 2] = rgb[s + 2];
            rgba[d + 3] = 255;
        }
    }

    static byte ToByte(float v) => (byte)Math.Clamp((int)MathF.Round(v * 255f), 0, 255);
    static byte ClampByte(float v) => (byte)Math.Clamp((int)MathF.Round(v), 0, 255);
}
