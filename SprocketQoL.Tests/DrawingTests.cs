using System.IO.Compression;
using System.Numerics;
using SprocketQoL;

/// The drawing sheet's geometry, without the game: a cube shows its 12 edges and not its face diagonals, a box hidden
/// behind it shows nothing, and the PNG reads back as the picture written.
static class DrawingTests
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception("drawing: " + message); }

    /// A box as a hard-edged mesh does it: every face with its own four corners (24 corners, 12 triangles).
    static (List<Vector3> Points, List<int> Tris) Box(Vector3 centre, float size)
    {
        var points = new List<Vector3>();
        var tris = new List<int>();
        var axes = new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ };
        foreach (var n in axes.SelectMany(a => new[] { a, -a }))
        {
            var u = MathF.Abs(n.X) > 0 ? Vector3.UnitY : Vector3.UnitX;
            var v = Vector3.Cross(n, u);
            int at = points.Count;
            foreach (var (su, sv) in new[] { (-1, -1), (1, -1), (1, 1), (-1, 1) })
                points.Add(centre + (n + su * u + sv * v) * size / 2);
            tris.AddRange(new[] { at, at + 1, at + 2, at, at + 2, at + 3 });
        }
        return (points, tris);
    }

    public static void Run()
    {
        DrawingOptionsTests.Run();
        var (cp, ct) = Box(Vector3.Zero, 1);
        var cube = Drawing.Weld(cp, ct);
        Check(cube.P.Length == 8 && cube.T.Length == 36, $"cube welds to 8 corners, 12 triangles (got {cube.P.Length}, {cube.T.Length / 3})");
        Check(cube.E.Count == 18 && cube.E.Count(e => e.Crease) == 12, $"cube: 18 edges, 12 of them creases (got {cube.E.Count}, {cube.E.Count(e => e.Crease)})");
        var corrupt = Drawing.Weld(new[]{Vector3.Zero,Vector3.UnitX,Vector3.UnitY,new Vector3(float.NaN,0,0)},
            new[]{0,1,2,-1,1,2,0,1,999,0,1,3,0,1});
        Check(corrupt.T.SequenceEqual(new[]{0,1,2}) && corrupt.P.Length==3 && corrupt.N.Length==1,
            "corrupt imported triangles and NaN vertices are omitted without losing valid geometry");

        // From above, 100 px a metre: the cube's square outline, nothing inside; a small box under it hidden.
        var (bp, bt) = Box(new Vector3(0.2f, -2, 0.2f), 0.2f);
        var hidden = Drawing.Weld(bp, bt);
        var shapes = new[] { cube, hidden };
        var view = new Drawing.View(Vector3.Zero, Vector3.UnitX, Vector3.UnitZ, -Vector3.UnitY, 100, 140, 140);
        var depth = Drawing.Depths(shapes, view);
        var ink = new bool[140 * 140];
        Drawing.Lines(shapes, view, depth, ink);
        bool At(float x, float y) => ink[(int)y * 140 + (int)x];
        Check(At(20, 70) && At(120, 70) && At(70, 20) && At(70, 120), "the cube's four sides are drawn (its edges at pixels 20 and 120)");
        Check(!At(70, 70) && !At(40, 100), "nothing inside the cube's top (its face diagonals aren't creases)");
        Check(!At(80, 90) && !At(100, 90), "the box under the cube is hidden");
        Check(depth.Z[70 * 140 + 70] < -0.4f && float.IsPositiveInfinity(depth.Z[5 * 140 + 5]) && depth.Face[5 * 140 + 5] == -1, "depth: the cube's top in the middle, nothing in the corner");

        // The backdrop kept to 3 pixels round the cube.
        var all = Enumerable.Repeat(true, 140 * 140).ToArray();
        Drawing.Clip(all, depth.Z, 140, 140, 3);
        Check(all[70 * 140 + 70] && all[70 * 140 + 17] && !all[70 * 140 + 16] && !all[5 * 140 + 5], "clip: the cube and 3 pixels round it");

        // A steep-walled turret from above (its top 5 cm in on each side, over 1 m): the foot of each wall lies far
        // behind the wall a pixel in, and is still drawn all the way round.
        var (fp, ft) = Box(Vector3.Zero, 1);
        for (int i = 0; i < fp.Count; i++) if (fp[i].Y > 0) fp[i] = new Vector3(fp[i].X * 0.9f, fp[i].Y, fp[i].Z * 0.9f);
        var turret = new[] { Drawing.Weld(fp, ft) };
        var foot = new bool[140 * 140];
        Drawing.Lines(turret, view, Drawing.Depths(turret, view), foot);
        // (a sloped shape's corners aren't exact in floats: its lines may fall a pixel short of 20 or 120)
        bool Across(int y, int x) => foot[y * 140 + x] || foot[y * 140 + x - 1];
        bool Up(int y, int x) => foot[y * 140 + x] || foot[(y - 1) * 140 + x];
        var gaps = Enumerable.Range(22, 96).Where(k => !Across(k, 20) || !Across(k, 120) || !Up(20, k) || !Up(120, k)).ToList();
        Check(gaps.Count == 0, $"steep walls: their foot drawn all round (gaps at {string.Join(", ", gaps.Take(8))})");
        Check(foot[70 * 140 + 25] && !foot[70 * 140 + 70], "steep walls: the top's edge drawn too, nothing inside");

        // The outline of a drawn square.
        var solid = new bool[10 * 10];
        for (int y = 2; y < 8; y++) for (int x = 2; x < 8; x++) solid[y * 10 + x] = true;
        var edge = new bool[100];
        Drawing.Outline(solid, 10, 10, edge);
        Check(edge[2 * 10 + 4] && edge[4 * 10 + 7] && !edge[4 * 10 + 4] && !edge[0], "outline: the square's border, not its inside or outside");

        // Clean contours see a hatch sitting on a larger plate, but never a hidden part or the plate's triangles.
        var clean = new bool[140 * 140];
        Drawing.CleanContours(shapes, view, depth, clean);
        Check(!clean.Any(x => x), "clean contours: a flat top and hidden box create no interior lines");
        var (hp, ht) = Box(new Vector3(0, 0.65f, 0), 0.3f);
        var hatch = Drawing.Weld(hp, ht);
        var hatched = new[] { cube, hatch, hidden };
        var hatchDepth = Drawing.Depths(hatched, view);
        Drawing.CleanContours(hatched, view, hatchDepth, clean);
        Check(clean.Count(x => x) >= 100 && !clean[70 * 140 + 70], "clean contours: hatch border remains, centre stays clear");
        Check(Enumerable.Range(53, 4).Any(x => clean[70 * 140 + x]), "clean contours: raised hatch edge is visible inside the hull silhouette");

        // Splitting a sloping surface into meshes (including one with reversed winding) must not draw a seam.
        var planeNormal = Vector3.Normalize(view.Look - view.Right * 2);
        var surface = new[]
        {
            new Drawing.Shape { N = new[] { planeNormal }, ContourGroup = 7 },
            new Drawing.Shape { N = new[] { -planeNormal }, ContourGroup = 7 }
        };
        var planeZ = new float[140 * 140];
        var planeFaces = new int[planeZ.Length];
        for (int y = 0; y < 140; y++) for (int x = 0; x < 140; x++)
        { int p = y * 140 + x; planeZ[p] = x * 0.02f; planeFaces[p] = x < 70 ? 0 : 1; }
        Array.Clear(clean);
        Drawing.CleanContours(surface, view, (planeZ, planeFaces), clean);
        Check(!clean.Any(x => x), "clean contours: steep coplanar mesh seam and reversed winding are suppressed");
        surface[1].ContourGroup = 8;
        Drawing.CleanContours(surface, view, (planeZ, planeFaces), clean);
        Check(clean.Count(x => x) == 140, "clean contours: distinct adjoining parts get a single-pixel boundary");
        surface[1].ContourGroup = 7;
        surface[0].N[0] = view.Look;
        surface[1].N[0] = Vector3.Normalize(view.Look + view.Right * 0.2f);
        Array.Clear(planeZ); Array.Clear(clean);
        Drawing.CleanContours(surface, view, (planeZ, planeFaces), clean);
        Check(!clean.Any(x => x), "clean contours: shallow facets do not become wireframe");
        surface[1].N[0] = Vector3.Normalize(view.Look + view.Right * 2);
        Drawing.CleanContours(surface, view, (planeZ, planeFaces), clean);
        Check(clean.Count(x => x) == 140, "clean contours: strong corner remains");
        surface[1].N[0] = view.Look;
        for (int p = 0; p < planeZ.Length; p++) if (planeFaces[p] == 1) planeZ[p] = 0.02f;
        Array.Clear(clean);
        Drawing.CleanContours(surface, view, (planeZ, planeFaces), clean);
        Check(clean.Count(x => x) == 140, "clean contours: parallel surfaces with a real depth step remain outlined");
        Array.Clear(planeFaces); Array.Clear(planeZ); Array.Clear(clean);
        surface[1].ContourGroup = 8; planeFaces[70 * 140 + 70] = 1;
        Drawing.CleanContours(surface, view, (planeZ, planeFaces), clean);
        Check(!clean.Any(x => x), "clean contours: isolated subpixel noise is removed");

        // Writing: text inks inside its box only; a dimension draws its line, end marks and measure under it.
        int tw = 400, th = 200;
        var sheet = Enumerable.Repeat((byte)255, tw * th * 3).ToArray();
        bool Inked(int x, int y) => sheet[(y * tw + x) * 3] == 0;
        Drawing.Text(sheet, tw, th, "TOP 10.5 m", 10, 150, 3, 0);
        Check(Drawing.TextWidth("TOP 10.5 m", 3) == 177 && Drawing.TextHeight(3) == 21, "text size");
        var inked = Enumerable.Range(0, tw * th).Where(p => sheet[p * 3] == 0).ToList();
        Check(inked.Count > 200 && inked.All(p => p % tw >= 10 && p % tw < 10 + 177 && p / tw >= 150 && p / tw < 171), "text inks only inside its box");
        Check(Inked(10, 170) && Inked(22, 170), "T's top bar");
        Drawing.Dimension(sheet, tw, th, 50, 100, 350, 100, "3.00 m", 3, 0);
        Check(Inked(200, 100) && Inked(50, 110) && Inked(350, 90) && !Inked(200, 110), "dimension line and its end marks");
        Check(Enumerable.Range(160, 80).Any(x => Inked(x, 70)), "the measure under the line");
        if (Environment.GetEnvironmentVariable("QOL_DRAWING_PREVIEW") is { Length: > 0 } preview) Drawing.SavePng(preview, tw, th, sheet);

        // Free text as Windows draws it: inked letters, words wrapped to the width, any language; stamped only in its box.
        var one = Drawing.Words("Tiger I  88 mm KwK 36", 40, true, 2000);
        Check(one.W > 100 && one.H >= 40 && one.H < 80 && one.Ink.Max() > 200 && one.Ink.Count(a => a == 0) > one.Ink.Length / 2,
              $"words: one line of inked letters ({one.W} x {one.H})");
        var wrapped = Drawing.Words(string.Join(" ", Enumerable.Repeat("armour", 30)), 30, false, 300);
        Check(wrapped.W <= 300 && wrapped.H > 4 * 30, $"words: long text wraps within the width ({wrapped.W} x {wrapped.H})");
        var unbroken = Drawing.Words(new string('W',100),30,false,80);
        Check(unbroken.W <= 80 && unbroken.H > 60, "one long name wraps inside its column instead of overlapping or dropping characters");
        Check(Drawing.Words("Turret", 12, false, 0).W == 1, "collapsed text space remains a valid bounded bitmap");
        Check(Drawing.Words("รถถังหนัก", 30, false, 1000).Ink.Max() > 200 && Drawing.Words("", 30, false, 100).W == 0, "words: Thai letters draw; empty text is nothing");
        var page = Enumerable.Repeat((byte)255, 400 * 100 * 3).ToArray();
        Drawing.Stamp(page, 400, 100, 10, 90, one, 0);
        var dark = Enumerable.Range(0, 400 * 100).Where(p => page[p * 3] < 128).ToList();
        Check(dark.Count > 50 && dark.All(p => p % 400 >= 10 && p / 400 <= 90 && p / 400 > 90 - one.H), "stamp: letters inked inside the text's box, from its top down");

        // A 3 x 2 picture written and read back.
        var rgb = Enumerable.Range(0, 3 * 2 * 3).Select(i => (byte)(i * 10)).ToArray();
        var file = Path.Combine(Path.GetTempPath(), "qol-drawing-test.png");
        Drawing.SavePng(file, 3, 2, rgb);
        string nextPhoto=Drawing.UnusedPath(file);
        Check(nextPhoto!=file && nextPhoto.EndsWith(" (2).png",StringComparison.Ordinal), "rapid photos keep a unique path instead of replacing the previous shot");
        Check(Drawing.UnusedPath(nextPhoto)==nextPhoto,"unused photo names stay unchanged");
        var bytes = File.ReadAllBytes(file);
        Check(bytes.Take(8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }), "PNG signature");
        int ihdr = FindChunk(bytes, "IHDR", out int headerLength);
        Check(headerLength == 13 && bytes[ihdr + 8] == 8 && bytes[ihdr + 9] == 2,
              "photo output uses 8-bit opaque RGB, never the render target's particle alpha");
        int idat = FindChunk(bytes, "IDAT", out int length);
        using var unpacked = new ZLibStream(new MemoryStream(bytes, idat, length), CompressionMode.Decompress);
        var raw = new MemoryStream();
        unpacked.CopyTo(raw);
        var rows = raw.ToArray();
        Check(rows.Length == 2 * (1 + 3 * 3), $"PNG rows: 2 of 1 + 9 bytes (got {rows.Length})");
        Check(rows[1] == rgb[9] && rows[11] == rgb[0], "PNG rows go from the top (the picture's bottom row last)");
        Check(rows.Skip(1).Take(9).SequenceEqual(rgb.Skip(9)) && rows.Skip(11).SequenceEqual(rgb.Take(9)),
              "opaque photo encoding preserves every RGB value, including black, without blending or premultiplication");
        foreach (var (width,height,data) in new[] { (0,2,rgb),(-1,2,rgb),(3,2,new byte[1]),(int.MaxValue,int.MaxValue,rgb) })
        {
            bool rejected = false;
            try { Drawing.SavePng(file,width,height,data); } catch (ArgumentException) { rejected = true; }
            Check(rejected && File.ReadAllBytes(file).SequenceEqual(bytes), "invalid PNG input preserves the previous successful export");
        }
        bool blocked = false;
        using (var locked = new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read))
            try { Drawing.SavePng(file,3,2,rgb); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { blocked = true; }
        Check(blocked && File.ReadAllBytes(file).SequenceEqual(bytes), "failed PNG replacement preserves the previous export");
        Check(!Directory.GetFiles(Path.GetDirectoryName(file)!,Path.GetFileName(file)+".*.tmp").Any(), "failed save removes its temporary PNG");
        var changed = (byte[])rgb.Clone(); changed[0] = 231;
        Drawing.SavePng(file,3,2,changed);
        Check(!File.ReadAllBytes(file).SequenceEqual(bytes), "completed PNG atomically replaces the previous export");
        File.Delete(file);
        // Review CORE-06: a 1 x 1 x 20 m design at the sheet's 1738 px/m wanted a 1750 x 34772 picture; views must fit the GPU
        // (each side) and the memory (all pixels), shrinking together.
        var tall = new[] { (1f, 1f), (1f, 20f), (1f, 20f), (1f, 20f) };
        Check(Drawing.FitScale(1738, tall, 6, 16384, 40_000_000) is float fit && fit < 1738 && fit > 800
              && tall.All(v => Math.Ceiling(v.Item2 * fit) + 12 <= 16384), "a tall design's views shrink to fit the GPU's 16384 pixels");
        Check(Drawing.FitScale(1738, tall, 6, 4096, 40_000_000) is float small && tall.All(v => Math.Ceiling(v.Item2 * small) + 12 <= 4096), "and a 4096-pixel GPU");
        var big = new[] { (10f, 10f), (10f, 10f), (10f, 10f), (10f, 10f) };
        Check(Drawing.FitScale(1000, big, 6, 16384, 40_000_000) is float some && big.Sum(v => (Math.Ceiling(v.Item1 * some) + 12) * (Math.Ceiling(v.Item2 * some) + 12)) <= 40_000_000,
            "all views together stay within the pixel budget");
        Check(Drawing.FitScale(100, big, 6, 16384, 40_000_000) == 100, "a design that fits keeps its scale");
        Check(Drawing.FitScale(100, new[] { (float.NaN, 1f) }, 6, 16384, 40_000_000) == null && Drawing.FitScale(100, big, 9000, 16384, 40_000_000) == null,
            "bad sizes, or pads that alone are too big, are refused");

        // Consistent sheet layout planning across vehicle sizes, motion overlays, and wide dimension labels.
        static (float Across, float High)[] BoxExtents(float x, float y, float z) =>
            new[] { (z, x), (x, y), (z, y), (x, y) }; // top, front, side, rear
        bool[] noMotion = { false, false, false, false };
        foreach (var (name, x, y, z) in new[] { ("standard", 3f, 2.5f, 6f), ("tankette", 1.2f, 1.2f, 1.5f), ("tower", 1f, 10f, 1f), ("huge", 15f, 12f, 30f) })
        {
            var plan = Drawing.PlanSheet(BoxExtents(x, y, z), noMotion, 16384, 40_000_000);
            Check(plan != null, $"{name}: produces a valid sheet plan");
            Check(plan!.Scale > 0 && plan.Scale <= Drawing.MaxSheetScale, $"{name}: scale capped within MaxSheetScale ({plan.Scale})");
            if (plan.Scale >= 20f) Check(plan.Scale % 20f == 0f, $"{name}: scale {plan.Scale} snaps to multiple of 20 for exact 0.25m grid & 10cm ruler");
            int leftW = Math.Max(plan.Sizes[0].Width, plan.Sizes[2].Width), rightW = Math.Max(plan.Sizes[1].Width, plan.Sizes[3].Width);
            int totalW = leftW + 100 + rightW;
            Check(totalW <= Drawing.TargetSheetWidth + 8, $"{name}: view columns stay within TargetSheetWidth ({totalW})");
            Check(plan.Scale <= leftW + 100 + rightW, $"{name}: 1 m ruler fits comfortably inside sheet width");
        }
        // Motion isolation: turret arc on top view (0) only pads view 0, not front/rear/side.
        var motionExtents = new[] { (8f, 8f), (3f, 2.5f), (6f, 2.5f), (3f, 2.5f) };
        var motionPlan = Drawing.PlanSheet(motionExtents, new[] { true, false, false, false }, 16384, 40_000_000);
        Check(motionPlan != null, "motion plan succeeds");
        Check(motionPlan!.Pads[0] == Drawing.MotionViewPad && motionPlan.Pads[1] == Drawing.BaseViewPad && motionPlan.Pads[2] == Drawing.BaseViewPad && motionPlan.Pads[3] == Drawing.BaseViewPad,
            "motion padding applies only to views with motion overlays");
        int motionW = Math.Max(motionPlan.Sizes[0].Width, motionPlan.Sizes[2].Width) + 100 + Math.Max(motionPlan.Sizes[1].Width, motionPlan.Sizes[3].Width);
        Check(motionW <= Drawing.TargetSheetWidth + 8, $"motion sheet width stays within TargetSheetWidth ({motionW})");
        // Wide dimension text expands DimLeft so it never clips into the margin.
        int wideText = Drawing.TextWidth("123.45 m", 4);
        var widePlan = Drawing.PlanSheet(BoxExtents(123.45f, 10f, 50f), noMotion, 16384, 40_000_000, wideText);
        Check(widePlan != null && widePlan.DimLeft >= 50 + 12 + 10 + wideText + 16, "wide dimension label expands DimLeft cleanly");

        // --- Edge Detection 2.0 Tests ---
        TestAcuteMbtBeak();
        TestGunBarrelHorizonAndBackplate();
        TestSplitNormalGlacisCreaseAngle();
        TestMicroRivetIslandSeparation();

        Console.WriteLine("DRAWING_TESTS_OK: cube edges, hidden box, clip, steep walls, outline, clean part contours, suppressed seams/facets/noise, PNG, view budget, sheet layout, edge detection 2.0");
    }

    /// 140° acute MBT front beak nose (upper glacis tilted 70° back, lower glacis tilted 70° back -> 140° dihedral between normals!)
    /// must draw solid in Front view in BOTH CleanContours and BuildCleanFeatureMaps (old MathF.Abs erased it!).
    static void TestAcuteMbtBeak()
    {
        // Upper glacis: y = 0..0.4, z = 0.5 .. -0.6 (normal tilted +Y, +Z)
        // Lower glacis: y = -0.4..0, z = -0.6 .. 0.5 (normal tilted -Y, +Z)
        // At nose (y = 0, z = 0.5), angle between normals is ~140° (Dot ≈ -0.766).
        var pts = new List<Vector3>
        {
            // Upper glacis (2 tris)
            new(-0.8f, 0.0f,  0.5f), new( 0.8f, 0.0f,  0.5f), new( 0.8f, 0.4f, -0.6f), new(-0.8f, 0.4f, -0.6f),
            // Lower glacis (2 tris)
            new(-0.8f, -0.4f, -0.6f), new( 0.8f, -0.4f, -0.6f), new( 0.8f, 0.0f,  0.5f), new(-0.8f, 0.0f,  0.5f),
        };
        var tris = new List<int> { 0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7 };
        var beak = Drawing.Weld(pts, tris);
        var shapes = new[] { beak };
        // Front view looking along -Z (from +Z toward origin)
        var front = new Drawing.View(Vector3.Zero, Vector3.UnitX, Vector3.UnitY, -Vector3.UnitZ, 120, 240, 160);
        var depth = Drawing.Depths(shapes, front);

        var cc = new bool[240 * 160];
        Drawing.CleanContours(shapes, front, depth, cc);
        // Nose sits at y = 80 (center row), x = 24..216
        int noseHitsCC = Enumerable.Range(40, 160).Count(x => cc[79 * 240 + x] || cc[80 * 240 + x] || cc[81 * 240 + x]);
        Check(noseHitsCC >= 150, $"140° acute MBT front beak must draw solid in CleanContours (got {noseHitsCC}/160 px)");

        var solidOut = new bool[240 * 160];
        var feat = Drawing.BuildCleanFeatureMaps(shapes, front, depth, solidOut);
        int noseHitsFeat = Enumerable.Range(40, 160).Count(x =>
            feat.CreaseAngleDeg[79 * 240 + x] >= 120 || feat.CreaseAngleDeg[80 * 240 + x] >= 120 || feat.CreaseAngleDeg[81 * 240 + x] >= 120);
        Check(noseHitsFeat >= 150, $"140° acute MBT front beak must record >=120° crease in BuildCleanFeatureMaps (got {noseHitsFeat}/160 px)");
    }

    /// 24-sided 130 mm (R = 0.065 m) smooth-normal gun barrel cylinder at 180 px/m draws continuous top & bottom
    /// horizon silhouettes with zero self-occlusion and zero internal facet ribs, including 0.3 m in front of a same-group backplate.
    static void TestGunBarrelHorizonAndBackplate()
    {
        const int segs = 24;
        const float r = 0.065f;
        const float x0 = -0.6f, x1 = 0.6f;
        var pts = new List<Vector3>();
        var norms = new List<Vector3>();
        var tris = new List<int>();
        for (int i = 0; i < segs; i++)
        {
            float a0 = i * (2f * MathF.PI / segs);
            float a1 = (i + 1) * (2f * MathF.PI / segs);
            var n0 = new Vector3(0f, MathF.Sin(a0), MathF.Cos(a0));
            var n1 = new Vector3(0f, MathF.Sin(a1), MathF.Cos(a1));
            int b = pts.Count;
            pts.Add(new Vector3(x0, r * n0.Y, r * n0.Z)); norms.Add(n0);
            pts.Add(new Vector3(x1, r * n0.Y, r * n0.Z)); norms.Add(n0);
            pts.Add(new Vector3(x1, r * n1.Y, r * n1.Z)); norms.Add(n1);
            pts.Add(new Vector3(x0, r * n1.Y, r * n1.Z)); norms.Add(n1);
            tris.AddRange(new[] { b, b + 1, b + 2, b, b + 2, b + 3 });
        }
        var barrel = Drawing.Weld(pts, tris, norms);
        barrel.ContourGroup = 42;

        // Same-ContourGroup flat backplate 0.30 m behind the barrel (at z = -0.30)
        var bpPts = new List<Vector3>
        {
            new(-0.8f, -0.3f, -0.30f), new(0.8f, -0.3f, -0.30f), new(0.8f, 0.3f, -0.30f), new(-0.8f, 0.3f, -0.30f),
        };
        var bpNorms = Enumerable.Repeat(Vector3.UnitZ, 4).ToList();
        var backplate = Drawing.Weld(bpPts, new[] { 0, 1, 2, 0, 2, 3 }, bpNorms);
        backplate.ContourGroup = 42;

        var shapes = new[] { barrel, backplate };
        var sideView = new Drawing.View(Vector3.Zero, Vector3.UnitX, Vector3.UnitY, -Vector3.UnitZ, 180, 320, 160);
        var depth = Drawing.Depths(shapes, sideView);
        var solidOut = new bool[320 * 160];
        var feat = Drawing.BuildCleanFeatureMaps(shapes, sideView, depth, solidOut);

        // Barrel runs horizontally across x = 52..268 (centered at x=160), top horizon at y = 80 + 0.065*180 ≈ 91.7, bottom at y ≈ 68.3.
        int topHits = 0, botHits = 0, midRibHits = 0;
        for (int x = 65; x <= 255; x++)
        {
            bool top = Enumerable.Range(90, 4).Any(y => feat.PrimaryMask[y * 320 + x]);
            bool bot = Enumerable.Range(67, 4).Any(y => feat.PrimaryMask[y * 320 + x]);
            if (top) topHits++;
            if (bot) botHits++;
            // Center interior of barrel (y = 78..82) must have ZERO hard facet ribs (CreaseAngleDeg == 0) because barrel has smooth vertex normals!
            for (int y = 78; y <= 82; y++)
                if (feat.CreaseAngleDeg[y * 320 + x] >= 18) midRibHits++;
        }
        Check(topHits >= 185 && botHits >= 185, $"130 mm barrel top & bottom horizon silhouettes must be continuous (top={topHits}/191, bot={botHits}/191)");
        Check(midRibHits == 0, $"smooth 24-sided barrel must produce 0 internal facet ribs >= 18° (got {midRibHits})");
    }

    /// 20° split-normal glacis plate records CreaseAngleDeg ≈ 20 (>= 18, < 25).
    static void TestSplitNormalGlacisCreaseAngle()
    {
        float rad = 20f * MathF.PI / 180f;
        // Plate A: horizontal at y = 0, z = 0..0.5, normal = (0, 0, 1) (viewed from +Z -> flat facing camera)
        // Plate B: tilted 20° back from y = 0..0.5, normal = (0, -sin20, cos20)
        var nA = Vector3.UnitZ;
        var nB = new Vector3(0f, -MathF.Sin(rad), MathF.Cos(rad));
        var pts = new List<Vector3>
        {
            new(-0.5f, -0.5f, 0f), new(0.5f, -0.5f, 0f), new(0.5f, 0f, 0f), new(-0.5f, 0f, 0f),
            new(-0.5f,  0f,   0f), new(0.5f,  0f,   0f), new(0.5f, 0.5f * MathF.Cos(rad), -0.5f * MathF.Sin(rad)), new(-0.5f, 0.5f * MathF.Cos(rad), -0.5f * MathF.Sin(rad)),
        };
        var norms = new List<Vector3> { nA, nA, nA, nA, nB, nB, nB, nB };
        var tris = new List<int> { 0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7 };
        var glacis = Drawing.Weld(pts, tris, norms);

        var view = new Drawing.View(Vector3.Zero, Vector3.UnitX, Vector3.UnitY, -Vector3.UnitZ, 120, 180, 180);
        var depth = Drawing.Depths(new[] { glacis }, view);
        var feat = Drawing.BuildCleanFeatureMaps(new[] { glacis }, view, depth, new bool[180 * 180]);

        // Crease sits along y = 90, x = 35..145.
        var vals = Enumerable.Range(45, 90)
            .Select(x => Math.Max(feat.CreaseAngleDeg[89 * 180 + x], Math.Max(feat.CreaseAngleDeg[90 * 180 + x], feat.CreaseAngleDeg[91 * 180 + x])))
            .Where(v => v > 0).ToList();
        Check(vals.Count >= 80, $"20° split-normal glacis crease must be detected along seam (got {vals.Count}/90 px)");
        Check(vals.All(v => v >= 18 && v < 25), $"20° glacis crease must record CreaseAngleDeg in [18..24], got min={vals.Min()}, max={vals.Max()}");
    }

    /// Combined hull + 30 mm disconnected rivet island tags FaceIsMicroDetail = true on the rivet only,
    /// keeps the hull crease unbroken in structDepth (includeMicroDetails: false), and puts the rivet in MicroDetailMask.
    static void TestMicroRivetIslandSeparation()
    {
        var (hp, ht) = Box(Vector3.Zero, 1.0f);
        int hullTris = ht.Count / 3;
        // Add a 30 mm rivet cube sitting right on the hull's front-top crease at (0, 0.505, 0.505)
        var (rp, rt) = Box(new Vector3(0f, 0.505f, 0.505f), 0.03f);
        int baseIdx = hp.Count;
        hp.AddRange(rp);
        ht.AddRange(rt.Select(i => i + baseIdx));

        var combined = Drawing.Weld(hp, ht, vertexNormals: null, detectMicroIslands: true);
        Check(combined.FaceIsMicroDetail.Length == combined.N.Length, "FaceIsMicroDetail populated");
        for (int f = 0; f < hullTris; f++)
            Check(!combined.FaceIsMicroDetail[f], $"hull face {f} must NOT be marked micro-detail");
        for (int f = hullTris; f < combined.N.Length; f++)
            Check(combined.FaceIsMicroDetail[f], $"30 mm rivet face {f} must be marked micro-detail");

        // View from front-top diagonal looking at the hull crease where the rivet sits
        var look = Vector3.Normalize(new Vector3(0f, -0.5f, -0.866f));
        var up = Vector3.Normalize(Vector3.Cross(look, Vector3.UnitX));
        var view = new Drawing.View(Vector3.Zero, Vector3.UnitX, up, look, 140, 220, 220);
        var structDepth = Drawing.Depths(new[] { combined }, view, includeMicroDetails: false);
        var feat = Drawing.BuildCleanFeatureMaps(new[] { combined }, view, structDepth, new bool[220 * 220]);

        // Rivet must NOT appear in structDepth (no occlusion hole in hull), and MUST appear in MicroDetailMask!
        Check(feat.MicroDetailMask.Count(b => b) >= 4, $"front-visible 30 mm rivet must populate MicroDetailMask (got {feat.MicroDetailMask.Count(b => b)} px)");
        // Hull's top-front horizontal crease runs straight across x = 45..175 at the projected y of (0, 0.5, 0.5)
        var pCrease = view.Project(new Vector3(0f, 0.5f, 0.5f));
        int cy = (int)MathF.Round(pCrease.Y);
        int cx = (int)MathF.Round(pCrease.X);
        bool creaseAtRivet = Enumerable.Range(cy - 1, 3).Any(y => feat.CreaseAngleDeg[y * 220 + cx] >= 80);
        Check(creaseAtRivet, "hull crease directly behind 30 mm rivet must remain unbroken in structDepth");
    }

    static int FindChunk(byte[] png, string type, out int length)
    {
        for (int at = 8; at + 8 <= png.Length;)
        {
            length = (png[at] << 24) | (png[at + 1] << 16) | (png[at + 2] << 8) | png[at + 3];
            if (System.Text.Encoding.ASCII.GetString(png, at + 4, 4) == type) return at + 8;
            at += 12 + length;
        }
        throw new Exception("drawing: no " + type + " chunk");
    }
}
