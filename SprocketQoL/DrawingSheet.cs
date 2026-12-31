using BepInEx.Unity.IL2CPP.Utils.Collections;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Sprocket.VehicleDesigner;
using Sprocket.Vehicles.Colliders;
using Sprocket.Vehicles.PlateStructures;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering.HighDefinition;
using N = System.Numerics;

namespace SprocketQoL;

/// F9 in the vehicle editor: a drawing sheet of the vehicle, laid out as a maker's drawing: from above and from the
/// front on top, from the side and from the back below, all at one scale, with a 1 m ruler. Saved three times to
/// Documents\My Games\Sprocket\Photos: in lines only (black on white), in colour (the paint, lit evenly from every
/// side, with its decals) with the same lines over it, and see-through (half the colour sheet, half the vehicle with its armour
/// off). Lines only and colour share the clean part contours by default (Clean outlines off: the wireframe), see-through
/// has the silhouette only. Drawing: no wireframe omits the colour and see-through overlays. The lines come from the vehicle's own shapes (where faces meet at an angle, open
/// edges, the outline of curved parts), with what's behind other parts left out; each view's outline comes from its
/// picture, so parts whose shapes can't be read are still outlined.
internal static class DrawingSheet
{
    const int Margin = 60;         // round the sheet
    const int Gap = 100;           // between the views
    const int DimLeft = 240;       // left of the views: the height and width dimensions and their measures
    const int DimBelow = 130;      // under a view: its length or width dimension and measure
    const int LabelHigh = 50;      // over a view: its name
    const int RulerHigh = 100;     // at the bottom: the 1 m ruler
    const long MaxViewPixels = 40_000_000; // all views together: each pixel is kept twice (armour on and off), ~16 bytes in all
    const int Letter = 4;          // pixels per font pixel
    const int BlockGap = 60;       // between the ruler and the title block (the name, guns and description) under it
    const int BlockLine = 16;      // between the title block's parts
    const int FirstSettle = 40, Settle = 12; // frames each view is left to draw fully (exposure, then anti-aliasing)
    static readonly Color Behind = new(1, 0, 1); // drawn behind the vehicle to tell it apart: no paint is this magenta

    // Each view: the way the camera looks and the sheet's up. The vehicle's front is +z, its right +x.
    static readonly (string Name, Vector3 Look, Vector3 Up)[] Views =
    {
        ("top", Vector3.down, Vector3.right),   // from above, front to the left
        ("front", Vector3.back, Vector3.up),
        ("side", Vector3.right, Vector3.up),    // its left side, front to the left
        ("rear", Vector3.forward, Vector3.up),
    };

    static bool busy;
    internal static bool Capturing => busy;

    internal static string PhotosDirectory()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games", "Sprocket", "Photos");
        Directory.CreateDirectory(dir);
        return dir;
    }

    internal static DrawingStudioSettings CurrentSettings()
    {
        bool noWire = Plugin.DrawingNoWireframe?.Value ?? false;
        bool clean = Plugin.DrawingColourOutline?.Value ?? true;
        var lineMode = noWire ? DrawingLineMode.None : clean ? DrawingLineMode.CleanOutlines : DrawingLineMode.FullWireframe;
        Enum.TryParse(Plugin.DrawingPaperTone?.Value ?? "White", true, out DrawingPaperTone tone);
        bool gridOn = Plugin.DrawingGrid?.Value ?? false;
        var gridMode = !gridOn
            ? DrawingGridMode.Off
            : string.Equals(Plugin.DrawingGridMode?.Value, "Over", StringComparison.OrdinalIgnoreCase)
                ? DrawingGridMode.Over
                : DrawingGridMode.Behind;
        return new DrawingStudioSettings(
            LineMode: lineMode,
            LineStrength: Math.Clamp(Plugin.DrawingIntensity?.Value ?? 100f, 0f, 100f),
            LineDarkness: Math.Clamp(Plugin.DrawingLineDarkness?.Value ?? 80f, 0f, 100f),
            SeeThroughSilhouette: Plugin.DrawingSeeThroughOutline?.Value ?? true,
            SeeThroughMix: Math.Clamp(Plugin.DrawingSeeThroughMix?.Value ?? 50f, 0f, 100f),
            PaperTone: tone,
            Brightness: Math.Clamp(Plugin.DrawingBrightness?.Value ?? 0f, -50f, 50f),
            Contrast: Math.Clamp(Plugin.DrawingContrast?.Value ?? 0f, -50f, 50f),
            Saturation: Math.Clamp(Plugin.DrawingSaturation?.Value ?? 0f, -100f, 50f),
            Warmth: Math.Clamp(Plugin.DrawingWarmth?.Value ?? 0f, 0f, 100f),
            PaperGrain: Math.Clamp(Plugin.DrawingPaperGrain?.Value ?? 0f, 0f, 100f),
            BlueprintGrid: gridOn,
            GridStrength: Math.Clamp(Plugin.DrawingGridIntensity?.Value ?? 20f, 0f, 100f),
            ShowElevation: Plugin.DrawingElevation?.Value ?? false,
            ShowTraverse: Plugin.DrawingTraverse?.Value ?? false,
            ShowTurretRotation: Plugin.DrawingTurretTraverse?.Value ?? false,
            CustomBgHex: Plugin.DrawingBgColor?.Value ?? "#FFFFFF",
            GridDarkness: Math.Clamp(Plugin.DrawingGridDarkness?.Value ?? 50f, 0f, 100f),
            LineThickness: Math.Clamp(Plugin.DrawingLineThickness?.Value ?? 3f, 1f, 4f),
            CreaseAngleDeg: Math.Clamp(Plugin.DrawingCreaseAngle?.Value ?? 18f, 5f, 60f),
            ShowRivets: Plugin.DrawingShowRivets?.Value ?? false,
            GridMode: gridMode);
    }

    internal static void SaveSettings(DrawingStudioSettings s, DrawingStylePreset preset)
    {
        if (Plugin.DrawingNoWireframe != null) Plugin.DrawingNoWireframe.Value = s.LineMode == DrawingLineMode.None;
        if (Plugin.DrawingColourOutline != null) Plugin.DrawingColourOutline.Value = s.LineMode == DrawingLineMode.CleanOutlines;
        if (Plugin.DrawingIntensity != null) Plugin.DrawingIntensity.Value = MathF.Round(s.LineStrength);
        if (Plugin.DrawingLineDarkness != null) Plugin.DrawingLineDarkness.Value = MathF.Round(s.LineDarkness);
        if (Plugin.DrawingSeeThroughOutline != null) Plugin.DrawingSeeThroughOutline.Value = s.SeeThroughSilhouette;
        if (Plugin.DrawingSeeThroughMix != null) Plugin.DrawingSeeThroughMix.Value = MathF.Round(s.SeeThroughMix);
        if (Plugin.DrawingPaperTone != null) Plugin.DrawingPaperTone.Value = s.PaperTone.ToString();
        if (Plugin.DrawingBgColor != null) Plugin.DrawingBgColor.Value = s.CustomBgHex;
        if (Plugin.DrawingStylePreset != null) Plugin.DrawingStylePreset.Value = preset.ToString();
        if (Plugin.DrawingBrightness != null) Plugin.DrawingBrightness.Value = MathF.Round(s.Brightness);
        if (Plugin.DrawingContrast != null) Plugin.DrawingContrast.Value = MathF.Round(s.Contrast);
        if (Plugin.DrawingSaturation != null) Plugin.DrawingSaturation.Value = MathF.Round(s.Saturation);
        if (Plugin.DrawingWarmth != null) Plugin.DrawingWarmth.Value = MathF.Round(s.Warmth);
        if (Plugin.DrawingPaperGrain != null) Plugin.DrawingPaperGrain.Value = MathF.Round(s.PaperGrain);
        var effGrid = s.EffectiveGridMode;
        if (Plugin.DrawingGrid != null) Plugin.DrawingGrid.Value = effGrid != DrawingGridMode.Off;
        if (Plugin.DrawingGridMode != null && effGrid != DrawingGridMode.Off)
            Plugin.DrawingGridMode.Value = effGrid == DrawingGridMode.Over ? "Over" : "Behind";
        if (Plugin.DrawingGridIntensity != null) Plugin.DrawingGridIntensity.Value = MathF.Round(s.GridStrength);
        if (Plugin.DrawingGridDarkness != null) Plugin.DrawingGridDarkness.Value = MathF.Round(s.GridDarkness);
        if (Plugin.DrawingLineThickness != null) Plugin.DrawingLineThickness.Value = MathF.Round(Math.Clamp(s.LineThickness, 1f, 4f));
        if (Plugin.DrawingCreaseAngle != null) Plugin.DrawingCreaseAngle.Value = MathF.Round(Math.Clamp(s.CreaseAngleDeg, 5f, 60f));
        if (Plugin.DrawingShowRivets != null) Plugin.DrawingShowRivets.Value = s.ShowRivets;
        if (Plugin.DrawingElevation != null) Plugin.DrawingElevation.Value = s.ShowElevation;
        if (Plugin.DrawingTraverse != null) Plugin.DrawingTraverse.Value = s.ShowTraverse;
        if (Plugin.DrawingTurretTraverse != null) Plugin.DrawingTurretTraverse.Value = s.ShowTurretRotation;
    }

    internal static bool CaptureForStudio(Action<CapturedSheet?> onDone)
    {
        if (busy || PhotoShot.Capturing) return false;
        if (DesignEditor.Instance is not { } editor || !editor.IsReady || editor.IsBusy || editor.Core?.Editor?.OperationInProgress == true) return false;
        busy = true;
        try { editor.StartCoroutine(Run(onDone).WrapToIl2Cpp()); return true; }
        catch { busy = false; NoHover.On = false; throw; }
    }

    internal static void Update()
    {
        if (busy || PhotoShot.Capturing || !Keybinds.Pressed("drawing") || MeshTools.Typing()) return;
        if (DesignEditor.Instance is not { } editor || !editor.IsReady || editor.IsBusy || editor.Core?.Editor?.OperationInProgress == true) return;
        busy = true;
        try { editor.StartCoroutine(Run(null).WrapToIl2Cpp()); }
        catch { busy = false; NoHover.On = false; throw; }
    }

    static System.Collections.IEnumerator Run(Action<CapturedSheet?>? studioCallback)
    {
        Sheet? sheet = null;
        CapturedSheet? captured = null;
        // The vehicle it started on: after every wait it must still be in the editor, or the capture stops (and puts
        // everything back) rather than mix in another vehicle's parts.
        int session = DesignEditor.Instance?.Session ?? -1;
        bool Same()
        {
            if (DesignEditor.Instance is { IsReady: true } editor && editor.Session == session) return true;
            Plugin.ModLog.LogWarning("Drawing sheet: the vehicle changed or the editor closed; capture stopped");
            DesignEditor.Instance?.Say("Drawing sheet cancelled: the vehicle changed.", 6);
            return false;
        }
        try
        {
            // Nothing under the mouse while the views are taken; a few frames for the editor to let go of what was.
            NoHover.On = true;
            for (int f = 0; f < 3; f++) yield return null;
            if (!Same()) yield break;
            sheet = Sheet.Begin(forStudio: studioCallback != null);
            if (sheet == null) yield break;
            // The views, then again with the armour off for the see-through sheet.
            foreach (bool inside in new[] { false, true })
            {
                if (inside) sheet.TakeArmourOff();
                for (int i = 0; i < Views.Length; i++)
                {
                    if (!sheet.Aim(i)) yield break;
                    for (int f = 0; f < (i == 0 ? FirstSettle : Settle); f++) { sheet.Hold(); yield return null; if (!Same()) yield break; }
                    if (!sheet.Grab(i, inside)) yield break;
                }
            }
            sheet.PutArmourBack(); // its shapes make the lines
            DesignEditor.Instance?.Say("Drawing sheet: drawing lines...", 10);
            yield return null; // the message shows before the work (a second or two)
            if (!Same()) yield break;
            captured = sheet.BuildCaptured(forStudio: studioCallback != null);
            if (studioCallback == null && captured != null)
                captured.Export(CurrentSettings(), singleTab: null, includeBlueprint: Plugin.DrawingBlue?.Value ?? false);
        }
        finally
        {
            sheet?.End();
            NoHover.On = false;
            busy = false;
            studioCallback?.Invoke(captured);
        }
    }

    /// The editor's hover highlight moves the part under the mouse onto a layer of its own (so it went missing from the
    /// pictures) and can turn the hull see-through; while the views are taken, the mouse is over nothing.
    [HarmonyPatch(typeof(VehicleComponentHoverer), nameof(VehicleComponentHoverer.SetHoverCandidate))]
    internal static class NoHover
    {
        internal static bool On;
        static void Prefix(ref IVehicleCollider item) { if (On) item = null!; }
    }

    /// One sheet in the making: the views' sizes on it, the camera that takes them, what it changed to take them.
    sealed class Sheet
    {
        readonly bool noWireframe = Plugin.DrawingNoWireframe?.Value ?? false;
        readonly bool seeThroughOutline = Plugin.DrawingSeeThroughOutline?.Value ?? true;
        readonly bool colourOutline = Plugin.DrawingColourOutline?.Value ?? true;
        readonly float intensity = DrawingOptions.Strength(Plugin.DrawingIntensity?.Value ?? 100);
        readonly bool elevation = Plugin.DrawingElevation?.Value ?? false, traverse = Plugin.DrawingTraverse?.Value ?? false;
        readonly bool blue = Plugin.DrawingBlue?.Value ?? false;
        readonly bool grid = Plugin.DrawingGrid?.Value ?? false;
        readonly float gridStrength = DrawingOptions.Strength(Plugin.DrawingGridIntensity?.Value ?? 20);
        readonly bool turretTraverse = Plugin.DrawingTurretTraverse?.Value ?? false;
        readonly GunAnnotationPreferences gunLimits = new(Plugin.DrawingHiddenGunLimits?.Value);
        readonly List<DrawingOptions.Ghost> elevMotion = new();
        readonly List<DrawingOptions.Ghost> travMotion = new();
        readonly List<DrawingOptions.Ghost> turretMotion = new();
        readonly Dictionary<int, (Drawing.Shape[] Shapes, N.Vector3 Tip)> barrels = new();
        Bounds box;
        Bounds frame;
        readonly Bounds[] viewFrames = new Bounds[Views.Length];
        float scale;                                   // pixels per metre, the same in every view
        int dimLeft = DimLeft;
        readonly Drawing.View[] views = new Drawing.View[Views.Length];
        readonly byte[][] colour = new byte[Views.Length][]; // RGB, rows from the bottom
        readonly bool[][] solid = new bool[Views.Length][];  // the vehicle, not the backdrop
        readonly byte[][] insideColour = new byte[Views.Length][]; // the same with the armour off
        readonly bool[][] insideSolid = new bool[Views.Length][];
        readonly List<Renderer> armour = new();              // switched off for the see-through views
        Camera? cam;
        GameObject? cameraObject;
        RenderTexture? target;
        int layers;
        int bottom = Margin;                          // where the drawing starts, over the title block
        bool fullbrightWas, fogWas, lightingCaptured;
        HashSet<IntPtr> aerials = new(); // the antennas' renderers
        // Everything else in the scene, out of sight while the views are taken: the editor's studio floor and wall
        // share the vehicle's layer, and would stand behind it.
        readonly List<Renderer> hidden = new();
        readonly List<Terrain> hiddenGround = new();
        // The vehicle's decals: on the pictures with it, off with the armour for the see-through ones.
        readonly List<DecalProjector> projectors = new();
        readonly List<DecalProjector> armourProjectors = new();
        readonly List<DecalProjector> hiddenEnvironmentProjectors = new();
        readonly List<(DecalProjector Projector, float Distance, float FadeScale)> restoredDecals = new();
        int ownLayer = -1; // the layer the vehicle is moved onto for the pictures (-1: none free, its own layers used)
        readonly Dictionary<IntPtr, (GameObject Object, int Layer)> movedLayers = new();

        static N.Vector3 V(Vector3 v) => new(v.x, v.y, v.z);

        internal static Sheet? Begin(bool forStudio = false)
        {
            var sheet = new Sheet();
            try
            {
                if (sheet.Setup(forStudio)) return sheet;
                sheet.End();
                return null;
            }
            catch (Exception ex) { Fail("could not start", ex); sheet.End(); return null; }
        }

        bool Setup(bool forStudio)
        {
            var main = Camera.main;
            // Only the vehicle, lit evenly: its own layers (no sky or the editor's handles), everything else hidden.
            var vehicle = new HashSet<IntPtr>();
            Bounds? around = null;
            // Antennas left off: a whip metres tall would set the vehicle's height and leave the views empty.
            aerials = MeshTools.AntennaRenderers();
            var vehicleParts = (DesignEditor.Instance?.AllParts() ?? Enumerable.Empty<Sprocket.Vehicles.VehicleObject>()).ToList();
            foreach (var part in vehicleParts)
                foreach (var r in part.GetComponentsInChildren<Renderer>())
                {
                    if (aerials.Contains(r.Pointer) || !r.gameObject.activeInHierarchy || !MeshTools.GeometryRenderer(r) || !MeshTools.Drawn(r)) continue;
                    if (!vehicle.Add(r.Pointer)) continue;
                    layers |= 1 << r.gameObject.layer;
                    var shape = MeshTools.WorldBox(r);
                    if (around is { } a) { a.Encapsulate(shape); around = a; } else around = shape;
                }
            if (main == null || around is not { } b) { DesignEditor.Instance?.Say("Drawing sheet: no vehicle found to draw.", 4); return false; }
            box = b;
            frame = box;
            for (int i = 0; i < Views.Length; i++) viewFrames[i] = box;
            if (forStudio || elevation || traverse) ReadGunMotion(forStudio || elevation, forStudio || traverse);
            if (forStudio || turretTraverse) ReadTurretMotion();
            var viewHasMotion = new bool[Views.Length];
            // In Studio mode, keep view bounds and px/m scale strictly tight to the vehicle itself
            // so pre-capturing 360° turret/gun sweeps for instant toggles never shrinks the sheet scale.
            if (!forStudio)
            {
                foreach (var ghost in elevMotion.Concat(travMotion).Concat(turretMotion))
                {
                    if ((uint)ghost.View >= Views.Length) continue;
                    viewHasMotion[ghost.View] = true;
                    var vf = viewFrames[ghost.View];
                    foreach (var p in ghost.Shapes.SelectMany(s => s.P).Concat(ghost.Arc).Append(ghost.Pivot).Append(ghost.Tip))
                    {
                        if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)) continue;
                        var wp = new Vector3(p.X, p.Y, p.Z);
                        frame.Encapsulate(wp);
                        vf.Encapsulate(wp);
                    }
                    viewFrames[ghost.View] = vf;
                }
            }
            var size = box.size;

            // The vehicle's decals: under its parts, or held by its decal components.
            var decalSeen = new HashSet<IntPtr>();
            void AddDecal(DecalProjector? dp)
            {
                if (dp != null && dp.enabled && dp.gameObject.activeInHierarchy && decalSeen.Add(dp.Pointer)) projectors.Add(dp);
            }
            foreach (var part in vehicleParts)
                foreach (var dp in part.GetComponentsInChildren<DecalProjector>(true)) AddDecal(dp);
            foreach (var c in DesignEditor.Instance?.AllComponents() ?? Enumerable.Empty<Sprocket.Vehicles.VehicleComponent>())
                if (c?.TryCast<Sprocket.Vehicles.AttachedBehaviours.ProjectedDecal>() is { } pd) AddDecal(pd.projector);
            foreach (var dp in projectors) layers |= 1 << dp.gameObject.layer;

            var turns = Views.Select(view => Quaternion.LookRotation(view.Look, view.Up)).ToArray();
            var extents = new (float Across, float High)[Views.Length];
            for (int i = 0; i < Views.Length; i++)
            {
                var vs = viewFrames[i].size;
                extents[i] = (Math.Abs(Vector3.Dot(vs, turns[i] * Vector3.right)), Math.Abs(Vector3.Dot(vs, turns[i] * Vector3.up)));
            }
            string FormatM(float m) => m.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + " m";
            int maxLeftLabelWidth = Math.Max(Drawing.TextWidth(FormatM(size.x), Letter), Drawing.TextWidth(FormatM(size.y), Letter));
            // Constrain both width and height, cap max scale, isolate per-view motion pads, and snap scale for crisp grid/ruler alignment.
            if (Drawing.PlanSheet(extents, viewHasMotion, Math.Min(SystemInfo.maxTextureSize, 16384), MaxViewPixels, maxLeftLabelWidth, Gap, LabelHigh, DimBelow) is not { } plan)
            { DesignEditor.Instance?.Say("Drawing sheet: vehicle is too large to capture.", 6); return false; }
            if (plan.Scale < plan.RawScale) Plugin.ModLog.LogInfo($"QOL_DRAWING views drawn at {plan.Scale:0} px/m (from {plan.RawScale:0} px/m)");
            scale = plan.Scale;
            dimLeft = plan.DimLeft;
            for (int i = 0; i < Views.Length; i++)
            {
                var (w, h) = plan.Sizes[i];
                views[i] = new Drawing.View(V(viewFrames[i].center), V(turns[i] * Vector3.right), V(turns[i] * Vector3.up), V(Views[i].Look), scale, w, h);
            }
            var used = new HashSet<int>();
            var sceneRenderers = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<Renderer>());
            foreach (var o in sceneRenderers)
                if (o.TryCast<Renderer>() is { } r)
                {
                    used.Add(r.gameObject.layer);
                    if (r.enabled && !vehicle.Contains(r.Pointer)) { r.enabled = false; hidden.Add(r); }
                }
            // Every decal's layer too (the map's included): a decal shows only to a camera that sees its layer, so the
            // pictures' layer must be one no decal is on, and only the vehicle's are moved onto it.
            foreach (var o in UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<DecalProjector>()))
                if (o.TryCast<DecalProjector>() is { } dp)
                {
                    used.Add(dp.gameObject.layer);
                    // Hide non-vehicle projectors so they don't bleed into the drawing.
                    if (dp.enabled && !decalSeen.Contains(dp.Pointer))
                    {
                        dp.enabled = false;
                        hiddenEnvironmentProjectors.Add(dp);
                    }
                }
            foreach (var t in Terrain.activeTerrains)
                if (t != null && t.enabled) { t.enabled = false; hiddenGround.Add(t); }
            // The vehicle on a layer of its own while the views are taken, and the camera sees only that: what the map
            // draws without a renderer to switch off (its grass) stays out of the pictures. Back in End.
            for (int l = 31; l >= 8 && ownLayer < 0; l--)
                if (!used.Contains(l) && string.IsNullOrEmpty(LayerMask.LayerToName(l))) ownLayer = l;
            if (ownLayer >= 0)
            {
                foreach (var o in sceneRenderers)
                    if (o.TryCast<Renderer>() is { } r && vehicle.Contains(r.Pointer) && !movedLayers.ContainsKey(r.gameObject.Pointer))
                    {
                        movedLayers[r.gameObject.Pointer] = (r.gameObject, r.gameObject.layer);
                        r.gameObject.layer = ownLayer;
                    }
                // The decals with it: the projector's own object is enough (what's under it is the vehicle's, or hidden).
                foreach (var dp in projectors)
                    if (!movedLayers.ContainsKey(dp.gameObject.Pointer))
                    {
                        movedLayers[dp.gameObject.Pointer] = (dp.gameObject, dp.gameObject.layer);
                        dp.gameObject.layer = ownLayer;
                    }
            }
            // The camera stands further back than the editor's: decals that fade with distance are drawn fully. Back in End.
            foreach (var dp in projectors)
            {
                if (dp != null)
                {
                    float origDist = dp.drawDistance;
                    float origFade = dp.fadeScale;
                    if (origDist < 200f || origFade < 1f)
                    {
                        restoredDecals.Add((dp, origDist, origFade));
                        if (origDist < 200f) dp.drawDistance = 200f;
                        if (origFade < 1f) dp.fadeScale = 1f;
                    }
                    // HDRP caches gameObject.layer; changing the layer alone does not update its decal data.
                    // Refresh even if this projector already had the required distance/fade settings.
                    dp.OnValidate();
                }
            }
            // The game's fog, off too: it stood in front of the backdrop (below hull height, and all of the view from
            // above) and hazed the paint.
            fogWas = MeshTools.FogOff;
            fullbrightWas = MeshTools.FullbrightOn;
            lightingCaptured = true;
            MeshTools.Fog(off: true);
            if (!fullbrightWas) MeshTools.ToggleFullbright();
            var go = cameraObject = new GameObject("Quality of Life drawing camera");
            cam = go.AddComponent<Camera>();
            cam.CopyFrom(main);
            if (main.GetComponent<HDAdditionalCameraData>() is { } hd)
            {
                var own = go.AddComponent<HDAdditionalCameraData>();
                hd.CopyTo(own);
                own.clearColorMode = HDAdditionalCameraData.ClearColorMode.Color;
                own.backgroundColorHDR = Behind;
                // No AA on the capture camera: keeps outer silhouette pixels crisp instead of blending with the magenta backdrop.
                own.antialiasing = HDAdditionalCameraData.AntialiasingMode.None;
                // No reflections: seen from above, the paint mirrored the sky and the map's grass round the editor.
                own.customRenderingSettings = true;
                var overrides = own.renderingPathCustomFrameSettingsOverrideMask;
                foreach (var field in new[] { FrameSettingsField.SSR, FrameSettingsField.SSGI, FrameSettingsField.ReflectionProbe, FrameSettingsField.PlanarProbe, FrameSettingsField.SkyReflection })
                {
                    overrides.mask[(uint)field] = true;
                    own.renderingPathCustomFrameSettings.SetEnabled(field, false);
                }
                // Decals on (the vehicle's are on the pictures); their layers as the game has them, so each lands only
                // where it does in the editor.
                overrides.mask[(uint)FrameSettingsField.Decals] = true;
                own.renderingPathCustomFrameSettings.SetEnabled(FrameSettingsField.Decals, true);
                overrides.mask[(uint)FrameSettingsField.DecalLayers] = true;
                own.renderingPathCustomFrameSettings.SetEnabled(FrameSettingsField.DecalLayers, false);
                own.renderingPathCustomFrameSettingsOverrideMask = overrides;
            }
            cam.orthographic = true;
            cam.cullingMask = ownLayer >= 0 ? 1 << ownLayer : layers;
            DesignEditor.Instance?.Say("Drawing sheet: capturing views...", 10);
            Plugin.ModLog.LogInfo($"QOL_DRAWING vehicle {size.x:0.00} x {size.y:0.00} x {size.z:0.00} m, {scale:0} px a metre, views " +
                                  string.Join(", ", views.Select((v, i) => $"{Views[i].Name} {v.Width}x{v.Height}")) + $", {aerials.Count} antenna pieces left out, {projectors.Count} decals, " +
                                  (ownLayer >= 0 ? $"{movedLayers.Count} objects on layer {ownLayer} for the pictures" : "no free layer: the vehicle's own layers"));
            return true;
        }

        /// Every frame the views are taken: the editor moves the part under the mouse to a highlight layer when the mouse
        /// goes over it or off it (out of the pictures), so any part it moved goes back on ours. The layer the editor last
        /// chose is the one the part gets back at the end.
        internal void Hold()
        {
            if (ownLayer < 0) return;
            List<IntPtr>? moved = null;
            foreach (var (key, (obj, _)) in movedLayers)
                if (obj != null && obj.layer != ownLayer) (moved ??= new()).Add(key);
            if (moved == null) return;
            foreach (var key in moved)
            {
                var obj = movedLayers[key].Object;
                movedLayers[key] = (obj, obj.layer);
                obj.layer = ownLayer;
            }
            foreach (var dp in projectors) if (dp != null && dp.enabled) dp.OnValidate();
        }

        /// The camera straight at view `i`, just far enough back, drawing only the depth the vehicle fills.
        internal bool Aim(int i)
        {
            try
            {
                var v = views[i];
                var look = Views[i].Look;
                var vf = viewFrames[i];
                float radius = MathF.Max(frame.extents.magnitude, vf.extents.magnitude);
                var at = vf.center - look * (radius + 10);
                cam!.transform.SetPositionAndRotation(at, Quaternion.LookRotation(look, Views[i].Up));
                cam.orthographicSize = v.Height / 2f / scale;
                cam.aspect = v.Width / (float)v.Height;
                cam.nearClipPlane = 0.1f;
                cam.farClipPlane = 10 + 2 * radius + 10f;
                if (target != null) { cam.targetTexture = null; target.Release(); UnityEngine.Object.Destroy(target); }
                target = new RenderTexture(v.Width, v.Height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                if (!target.Create()) throw new InvalidOperationException($"the GPU couldn't make a {v.Width} x {v.Height} picture");
                cam.targetTexture = target;
                return true;
            }
            catch (Exception ex) { Fail($"could not aim at the {Views[i].Name} view", ex); return false; }
        }

        /// View `i` as the camera drew it: its colours, and which pixels are the vehicle (not the magenta behind it).
        /// The armour out of the pictures: every plate structure (hull, turret, add-on) and nothing hung on it.
        internal void TakeArmourOff()
        {
            foreach (var part in DesignEditor.Instance?.AllParts() ?? Enumerable.Empty<Sprocket.Vehicles.VehicleObject>())
                foreach (var r in part.GetComponentsInChildren<Renderer>())
                    if (r.enabled && r.GetComponentInParent<Sprocket.Vehicles.VehicleObject>()?.GetComponent<PlateStructure>() != null) { r.enabled = false; armour.Add(r); }
            // The decals go with it: left on, they'd paint whatever is behind the armour.
            foreach (var dp in projectors)
                if (dp != null && dp.enabled) { dp.enabled = false; armourProjectors.Add(dp); }
        }

        internal void PutArmourBack()
        {
            foreach (var r in armour) Restore("armour renderer", () => { if (r != null) r.enabled = true; });
            armour.Clear();
            foreach (var dp in armourProjectors) Restore("armour decal", () => { if (dp != null) dp.enabled = true; });
            armourProjectors.Clear();
        }

        internal bool Grab(int i, bool inside)
        {
            Texture2D? picture = null;
            var was = RenderTexture.active;
            try
            {
                var v = views[i];
                RenderTexture.active = target;
                picture = new Texture2D(v.Width, v.Height, TextureFormat.RGBA32, 1, false);
                picture.ReadPixelsImpl(new Rect(0, 0, v.Width, v.Height), 0, 0, false);
                RenderTexture.active = was;
                var pixels = picture.GetPixels32();
                var rgb = new byte[v.Width * v.Height * 3];
                var mask = new bool[v.Width * v.Height];
                for (int p = 0; p < mask.Length; p++)
                {
                    var c = pixels[p];
                    rgb[p * 3] = c.r; rgb[p * 3 + 1] = c.g; rgb[p * 3 + 2] = c.b;
                    // The magenta behind (darker at the corners, with the game's vignette): red and blue alike, green far below.
                    int lo = Math.Min(c.r, c.b), hi = Math.Max(c.r, c.b);
                    mask[p] = !(lo > 30 && c.g < lo / 2 && hi - lo < hi * 0.35f);
                }
                (inside ? insideColour : colour)[i] = rgb;
                (inside ? insideSolid : solid)[i] = mask;
                var corner = pixels[0];
                Plugin.ModLog.LogInfo($"QOL_DRAWING {Views[i].Name}{(inside ? $" (armour off, {armour.Count} pieces)" : "")}: backdrop drawn as ({corner.r}, {corner.g}, {corner.b}), {mask.Count(m => m) * 100 / mask.Length}% of the picture is the vehicle");
                return true;
            }
            catch (Exception ex) { Fail($"could not capture the {Views[i].Name} view", ex); return false; }
            finally
            {
                Restore("active render target", () => RenderTexture.active = was);
                Restore("readback texture", () => { if (picture != null) UnityEngine.Object.Destroy(picture); });
            }
        }

        /// Builds a reusable CapturedSheet (full-res + downscaled realtime preview) for both F9 export and Drawing Studio.
        internal CapturedSheet? BuildCaptured(bool forStudio)
        {
            try
            {
                var shapes = Shapes(out int unreadable);
                var ink = new bool[Views.Length][];
                var outlines = new bool[Views.Length][];
                var primaryOutlines = new bool[Views.Length][];
                var creaseAngles = new byte[Views.Length][];
                var fineTread = new bool[Views.Length][];
                var microDetails = new bool[Views.Length][];
                for (int i = 0; i < Views.Length; i++)
                {
                    var v = views[i];
                    ink[i] = new bool[v.Width * v.Height];
                    var structDepth = Drawing.Depths(shapes, v, includeMicroDetails: false);
                    // Every shape read: the vehicle is only where they are (unread ones are only in the picture).
                    if (unreadable == 0) { Drawing.Clip(solid[i], structDepth.Z, v.Width, v.Height, 3); Drawing.Clip(insideSolid[i], structDepth.Z, v.Width, v.Height, 3); }
                    Drawing.Lines(shapes, v, structDepth, ink[i]);
                    // Keep the silhouette separate: mesh creases must not bleed into the see-through overlay.
                    outlines[i] = new bool[v.Width * v.Height];
                    Drawing.Outline(solid[i], v.Width, v.Height, outlines[i]);
                    if (forStudio || colourOutline)
                    {
                        var feat = Drawing.BuildCleanFeatureMaps(shapes, v, structDepth, outlines[i]);
                        primaryOutlines[i] = feat.PrimaryMask;
                        creaseAngles[i] = feat.CreaseAngleDeg;
                        fineTread[i] = feat.FineTreadMask;
                        microDetails[i] = feat.MicroDetailMask;
                    }
                    else
                    {
                        primaryOutlines[i] = (bool[])outlines[i].Clone();
                        creaseAngles[i] = new byte[v.Width * v.Height];
                        fineTread[i] = new bool[v.Width * v.Height];
                        microDetails[i] = new bool[v.Width * v.Height];
                    }
                    for (int p = 0; p < ink[i].Length; p++) ink[i][p] |= outlines[i][p];
                }
                int left = Math.Max(views[0].Width, views[2].Width), right = Math.Max(views[1].Width, views[3].Width);
                int low = Math.Max(views[2].Height, views[3].Height), high = Math.Max(views[0].Height, views[1].Height);
                int xLeft = Margin + dimLeft, xRight = xLeft + left + Gap;
                var block = TitleBlock(xLeft, xRight + right - xLeft);
                int blockHigh = block.Height;
                bottom = Margin + (blockHigh > 0 ? blockHigh + BlockGap : 0);
                int yLow = bottom + RulerHigh + DimBelow, yHigh = yLow + low + LabelHigh + Gap + DimBelow;
                int w = xRight + right + Margin, h = yHigh + high + LabelHigh + Margin;
                var at = new (int X, int Y)[]
                {
                    (xLeft + (left - views[0].Width) / 2, yHigh + (high - views[0].Height) / 2),
                    (xRight + (right - views[1].Width) / 2, yHigh + (high - views[1].Height) / 2),
                    (xLeft + (left - views[2].Width) / 2, yLow),
                    (xRight + (right - views[3].Width) / 2, yLow),
                };

                // Pre-render base vector annotations (dimensions, view labels, ruler, title block) once,
                // and each toggleable motion overlay (elevation, traverse, turret) as its own instant layer.
                var overlayRgb = new byte[w * h * 3];
                Array.Fill(overlayRgb, (byte)255);
                Annotate(overlayRgb, w, h, at, xLeft, yLow, yHigh, low, high);
                if (blockHigh > 0)
                {
                    Drawing.Box(overlayRgb, w, h, xLeft, Margin + blockHigh + BlockGap / 2, xRight + right, Margin + blockHigh + BlockGap / 2 + 1, 0);
                    int top = Margin + blockHigh - 1;
                    foreach (var (x, yOffset, words) in block.Items)
                        Drawing.Stamp(overlayRgb, w, h, x, top - yOffset, words, 0);
                }
                var overlayInk = new byte[w * h];
                for (int p = 0; p < overlayInk.Length; p++) overlayInk[p] = overlayRgb[p * 3];

                byte[]? RenderMotionLayer(IReadOnlyList<DrawingOptions.Ghost> layer)
                {
                    if (layer.Count == 0) return null;
                    Array.Fill(overlayRgb, (byte)255);
                    DrawingOptions.DrawMotion(layer, new[] { overlayRgb }, views, w, h, at);
                    var mask = new byte[w * h];
                    for (int p = 0; p < mask.Length; p++) mask[p] = overlayRgb[p * 3];
                    return mask;
                }
                var elevInk = RenderMotionLayer(elevMotion);
                var travInk = RenderMotionLayer(travMotion);
                var turretInk = RenderMotionLayer(turretMotion);

                string vName = !string.IsNullOrWhiteSpace(block.VehicleName)
                    ? block.VehicleName
                    : ResolveVehicleName(DesignEditor.Instance?.AllComponents(), null);
                string safeName = string.Join("_", (vName ?? "").Split(Path.GetInvalidFileNameChars())).Trim();
                if (string.IsNullOrWhiteSpace(safeName)) safeName = "Sprocket drawing";

                var viewSizes = views.Select(v => (v.Width, v.Height)).ToArray();
                int totalMotion = elevMotion.Count + travMotion.Count + turretMotion.Count;
                return new CapturedSheet(
                    safeName, w, h, scale, shapes.Count, unreadable, totalMotion,
                    viewSizes, at, colour, solid, insideColour, insideSolid, ink, outlines,
                    primaryOutlines, creaseAngles, fineTread, microDetails,
                    overlayInk, elevInk, travInk, turretInk,
                    buildPreview: forStudio);
            }
            catch (Exception ex) { Fail("could not build the sheet", ex); return null; }
        }

        static void Set(byte[] rgb, int q, byte grey) { rgb[q] = grey; rgb[q + 1] = grey; rgb[q + 2] = grey; }

        sealed class TitleBlockLayout
        {
            public int Height;
            public string VehicleName = "";
            public readonly List<(int X, int YOffset, (int W, int H, byte[] Ink) Words)> Items = new();
        }

        static string CleanName(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            raw = raw.Trim();
            if (raw.EndsWith("(Clone)", StringComparison.OrdinalIgnoreCase))
                raw = raw[..^7].Trim();
            if (raw.Equals("Vehicle", StringComparison.OrdinalIgnoreCase) || raw.Equals("Root", StringComparison.OrdinalIgnoreCase))
                return "";
            return raw;
        }

        static string ResolveVehicleName(IEnumerable<Sprocket.Vehicles.VehicleComponent>? components, System.Text.Json.Nodes.JsonNode? header)
        {
            try
            {
                if (components != null)
                {
                    foreach (var c in components)
                    {
                        if (c?.Vehicle?.DesignInfo is { } info && !string.IsNullOrWhiteSpace(info.Name))
                            return info.Name.Trim();
                    }
                }
            }
            catch { }

            try
            {
                if (DesignEditor.Instance?.Core?.Target?.TryCast<Sprocket.Vehicles.Vehicle>() is { } v && v.DesignInfo is { } info && !string.IsNullOrWhiteSpace(info.Name))
                    return info.Name.Trim();
            }
            catch { }

            try
            {
                if (DesignEditor.Instance?.AllParts() is { } parts)
                {
                    foreach (var p in parts)
                    {
                        var v = p.GetComponentInParent<Sprocket.Vehicles.Vehicle>();
                        if (v?.DesignInfo is { } info && !string.IsNullOrWhiteSpace(info.Name))
                            return info.Name.Trim();
                    }
                }
            }
            catch { }

            try
            {
                if (DesignEditor.Instance?.Core?.Target?.TryCast<Component>() is { } targetComp && !string.IsNullOrWhiteSpace(targetComp.gameObject.name))
                {
                    string cleaned = CleanName(targetComp.gameObject.name);
                    if (!string.IsNullOrWhiteSpace(cleaned)) return cleaned;
                }
            }
            catch { }

            try
            {
                if (DesignEditor.Instance?.AllParts() is { } parts)
                {
                    foreach (var p in parts)
                    {
                        string rootName = CleanName(p.transform.root.name);
                        if (!string.IsNullOrWhiteSpace(rootName)) return rootName;
                    }
                }
            }
            catch { }

            try
            {
                if (components != null)
                {
                    foreach (var c in components)
                    {
                        if (c?.Vehicle?.TryCast<Component>() is { } vComp && !string.IsNullOrWhiteSpace(vComp.gameObject.name))
                        {
                            string cleaned = CleanName(vComp.gameObject.name);
                            if (!string.IsNullOrWhiteSpace(cleaned)) return cleaned;
                        }
                    }
                }
            }
            catch { }

            try
            {
                string? hName = header?["name"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(hName)) return hName.Trim();
            }
            catch { }

            return "";
        }

        /// The title block in three columns across `totalWidth` pixels:
        /// Full-width header: vehicle name and weight (56pt bold). Column 1: horsepower and top speed (36pt).
        /// Column 2 (middle): weapons/armament (each kind of gun with caliber, name, L/length, count).
        /// Column 3 (right): vehicle description.
        /// Whatever can't be read is left out.
        static TitleBlockLayout TitleBlock(int xLeft, int totalWidth)
        {
            var layout = new TitleBlockLayout();
            try
            {
                var allComponents = DesignEditor.Instance?.AllComponents().ToList() ?? new();
                string name = "", description = "";
                System.Text.Json.Nodes.JsonNode? header = null;
                try
                {
                    if (DesignEditor.Instance is { } editor)
                        header = System.Text.Json.Nodes.JsonNode.Parse(editor.Snapshot())?["header"];
                }
                catch { }

                name = ResolveVehicleName(allComponents, header);
                layout.VehicleName = name;
                description = header?["desc"]?.GetValue<string>() ?? "";

                var guns = new List<string>();
                var seen = new HashSet<IntPtr>();
                foreach (var part in DesignEditor.Instance?.AllParts() ?? Enumerable.Empty<Sprocket.Vehicles.VehicleObject>())
                    foreach (var cannon in part.GetComponentsInChildren<Sprocket.Vehicles.Cannons.Cannon>())
                        if (seen.Add(cannon.Pointer) && cannon.Blueprint is { Caliber: > 0 } gun)
                        {
                            string called = string.IsNullOrWhiteSpace(gun.Name) || gun.Name == "Unnamed Cannon" ? "" : "  " + gun.Name.Trim();
                            guns.Add($"{gun.Caliber} mm{called}   L/{GunLength.Calibers(gun.BoreLength, gun.Caliber)}"); // as the Cannon panel shows it
                        }
                var armament = string.Join("\n", guns.GroupBy(g => g).Select(g => (g.Count() > 1 ? $"{g.Count()} × " : "") + g.Key));

                if (allComponents.Count == 0) allComponents = DesignEditor.Instance?.AllComponents().ToList() ?? new();
                var engines = allComponents.Select(c => c.TryCast<Sprocket.Vehicles.Engines.CombustionEngine>()).Where(e => e?.Blueprint != null).OfType<Sprocket.Vehicles.Engines.CombustionEngine>().ToList();
                if (engines.Count == 0 && DesignEditor.Instance != null)
                    engines = DesignEditor.Instance.AllParts().SelectMany(p => p.GetComponentsInChildren<Sprocket.Vehicles.Engines.CombustionEngine>()).Where(e => e?.Blueprint != null).ToList();
                var engine = (engines.FirstOrDefault(e => e.SelectedInPowertrain) ?? engines.FirstOrDefault())?.Blueprint;

                var gearboxes = allComponents.Select(c => c.TryCast<Sprocket.Vehicles.Transmissions.TransmissionBlock>()).OfType<Sprocket.Vehicles.Transmissions.TransmissionBlock>().ToList();
                if (gearboxes.Count == 0 && DesignEditor.Instance != null)
                    gearboxes = DesignEditor.Instance.AllParts().SelectMany(p => p.GetComponentsInChildren<Sprocket.Vehicles.Transmissions.TransmissionBlock>()).ToList();
                var gearbox = gearboxes.FirstOrDefault(t => t.SelectedInPowertrain) ?? gearboxes.FirstOrDefault();

                var tracks = allComponents.Select(c => c.TryCast<Sprocket.Vehicles.Tracks.TrackAssembly>()).Where(t => t?.BlueprintSlot?.HasBlueprint == true).OfType<Sprocket.Vehicles.Tracks.TrackAssembly>().ToList();
                if (tracks.Count == 0 && DesignEditor.Instance != null)
                    tracks = DesignEditor.Instance.AllParts().SelectMany(p => p.GetComponentsInChildren<Sprocket.Vehicles.Tracks.TrackAssembly>()).Where(t => t?.BlueprintSlot?.HasBlueprint == true).ToList();
                var track = tracks.FirstOrDefault();

                string powerText = "";
                if (engine is { MaxRPM: > 0, MaxTorque: > 0 })
                {
                    float hp = 0;
                    try
                    {
                        float idle = Math.Clamp(engine.IdleRPM, 1, Math.Max(1, engine.MaxRPM - 1)), max = Math.Max(1, engine.MaxRPM);
                        float peakKw = Enumerable.Range(0, 101)
                            .Select(k => idle + (max - idle) * k / 100f)
                            .Select(rpm => Sprocket.Engines.EngineRules.CalculatePowerAtRPM(engine.MaxTorque, rpm, max))
                            .DefaultIfEmpty(0)
                            .Max();
                        if (peakKw > 0) hp = peakKw * 1.341022f;
                    }
                    catch { }
                    if (hp <= 0) hp = engine.MaxTorque * engine.MaxRPM / 7120.54f;
                    string called = string.IsNullOrWhiteSpace(engine.Name) || engine.Name == "Unnamed Engine" || engine.Name == "Unnamed Combustion Engine" ? "" : "  " + engine.Name.Trim();
                    powerText = $"{MathF.Round(hp).ToString("0", System.Globalization.CultureInfo.InvariantCulture)} hp{called}";
                }

                string speedText = "";
                // As the Speed & acceleration panel works it out: where the drive settles on level ground in the fastest gear.
                float mass = 0;
                try { mass = (gearbox ?? (Sprocket.Vehicles.VehicleComponent?)track)?.Vehicle?.Mass ?? 0; } catch { }
                if (GearSpeeds.TopSpeeds(engine, gearbox, tracks, mass) is { Forward: > 0 } top)
                {
                    string Kmh(float v) => MathF.Round(v).ToString("0", System.Globalization.CultureInfo.InvariantCulture);
                    speedText = top.Reverse > 0 ? $"Top speed:  {Kmh(top.Forward)} km/h (forward) / {Kmh(top.Reverse)} km/h (reverse)" : $"Top speed:  {Kmh(top.Forward)} km/h";
                }

                var mobility = string.Join("\n", new[] { powerText, speedText }.Where(s => !string.IsNullOrEmpty(s)));

                const int colGap = 80;
                const int headerGap = 10;
                const int sectionGap = 20;
                int colWidth = Math.Max(100, (totalWidth - 2 * colGap) / 3);
                int col1X = xLeft;
                int col2X = xLeft + colWidth + colGap;
                int col3X = xLeft + 2 * (colWidth + colGap);
                int col3Width = Math.Max(100, (xLeft + totalWidth) - col3X);

                var col1Items = new List<(int YOffset, (int W, int H, byte[] Ink) Words)>();
                int col1High = 0;
                string weight = DrawingOptions.Weight(allComponents.FirstOrDefault(c => c.Vehicle != null)?.Vehicle?.Mass ?? 0);
                var weightWords = Drawing.Words(weight, 56, true, Math.Max(100, totalWidth / 4));
                var nameWords = Drawing.Words(name, 56, true, totalWidth - weightWords.W - 60);
                int titleHigh = Math.Max(nameWords.H, weightWords.H);
                if (titleHigh > 0)
                {
                    layout.Items.Add((xLeft, 0, nameWords));
                    layout.Items.Add((xLeft + totalWidth - weightWords.W, 0, weightWords));
                    titleHigh += sectionGap;
                }
                if (!string.IsNullOrWhiteSpace(mobility))
                {
                    if (col1High > 0) col1High += sectionGap;
                    if (Drawing.Words("MOBILITY", 36, true, colWidth) is { } mobHeaderWords)
                    {
                        col1Items.Add((col1High, mobHeaderWords));
                        col1High += mobHeaderWords.H + headerGap;
                    }
                    if (Drawing.Words(mobility, 36, false, colWidth) is { } mobWords)
                    {
                        col1Items.Add((col1High, mobWords));
                        col1High += mobWords.H;
                    }
                }

                var col2Items = new List<(int YOffset, (int W, int H, byte[] Ink) Words)>();
                int col2High = 0;
                if (!string.IsNullOrWhiteSpace(armament))
                {
                    if (Drawing.Words("WEAPONS", 36, true, colWidth) is { } gunHeaderWords)
                    {
                        col2Items.Add((col2High, gunHeaderWords));
                        col2High += gunHeaderWords.H + headerGap;
                    }
                    if (Drawing.Words(armament, 36, false, colWidth) is { } gunWords)
                    {
                        col2Items.Add((col2High, gunWords));
                        col2High += gunWords.H;
                    }
                }

                var col3Items = new List<(int YOffset, (int W, int H, byte[] Ink) Words)>();
                int col3High = 0;
                if (!string.IsNullOrWhiteSpace(description))
                {
                    if (Drawing.Words("DESCRIPTION", 36, true, col3Width) is { } descHeaderWords)
                    {
                        col3Items.Add((col3High, descHeaderWords));
                        col3High += descHeaderWords.H + headerGap;
                    }
                    if (Drawing.Words(description, 36, false, col3Width) is { } descWords)
                    {
                        col3Items.Add((col3High, descWords));
                        col3High += descWords.H;
                    }
                }

                int blockHigh = Math.Max(col1High, Math.Max(col2High, col3High));
                layout.Height = titleHigh + blockHigh;
                foreach (var (y, w) in col1Items) layout.Items.Add((col1X, titleHigh + y, w));
                foreach (var (y, w) in col2Items) layout.Items.Add((col2X, titleHigh + y, w));
                foreach (var (y, w) in col3Items) layout.Items.Add((col3X, titleHigh + y, w));

                Plugin.ModLog.LogInfo($"QOL_DRAWING title block: \"{name}\", {guns.Count} guns, {powerText}, {speedText}, {description.Length} characters of description");
            }
            catch (Exception ex) { Plugin.ModLog.LogWarning($"QOL_DRAWING no title block: {ex.Message}"); }
            return layout;
        }

        /// The sheet's writing: each view's name over it; the overall length and height beside the side view, the width
        /// beside the view from above and under the front view (to the centimetre); a 1 m ruler, ticks every 10 cm.
        void Annotate(byte[] rgb, int w, int h, (int X, int Y)[] at, int xLeft, int yLow, int yHigh, int low, int high)
        {
            for (int i = 0; i < Views.Length; i++)
            {
                string name = Views[i].Name.ToUpperInvariant();
                int labelY = (i < 2 ? yHigh + high : yLow + low) + 14;
                Drawing.Text(rgb, w, h, name, at[i].X + (views[i].Width - Drawing.TextWidth(name, Letter)) / 2, labelY, Letter, 0);
            }
            var size = box.size;
            int Px(float metres) => (int)MathF.Round(metres * scale);
            string M(float metres) => metres.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + " m"; // the pixel font has no comma
            (int x, int y) Origin(int i, float across, float highMetres)
            {
                var centre = views[i].Project(V(box.center));
                return (at[i].X + (int)MathF.Round(centre.X - across * scale / 2), at[i].Y + (int)MathF.Round(centre.Y - highMetres * scale / 2));
            }
            var side = Origin(2, size.z, size.y); var top = Origin(0, size.z, size.x); var front = Origin(1, size.x, size.y);
            Drawing.Dimension(rgb, w, h, side.x, yLow - 50, side.x + Px(size.z), yLow - 50, M(size.z), Letter, 0);
            Drawing.Dimension(rgb, w, h, xLeft - 50, side.y, xLeft - 50, side.y + Px(size.y), M(size.y), Letter, 0);
            Drawing.Dimension(rgb, w, h, xLeft - 50, top.y, xLeft - 50, top.y + Px(size.x), M(size.x), Letter, 0);
            Drawing.Dimension(rgb, w, h, front.x, yHigh - 50, front.x + Px(size.x), yHigh - 50, M(size.x), Letter, 0);
            // The ruler.
            int x0 = xLeft, y0 = bottom + 50;
            Drawing.Box(rgb, w, h, x0, y0 - 1, x0 + Px(1), y0 + 2, 0);
            for (int k = 0; k <= 10; k++)
            {
                int x = x0 + (int)MathF.Round(k * scale / 10);
                Drawing.Box(rgb, w, h, x - 1, y0, x + 1, y0 + (k % 5 == 0 ? 24 : 12), 0);
            }
            Drawing.Text(rgb, w, h, "1 m", x0 + Px(1) + 20, y0, Letter, 0);
        }

        // Read the gun and its actual laying drive without posing anything in the editor. One principal barrel per
        // trunnion keeps coaxial guns from covering the drawing in duplicate angle labels.
        void ReadGunMotion(bool readElev, bool readTrav)
        {
            var components = DesignEditor.Instance?.AllComponents().ToList() ?? new();
            var guns = components.Select(c => c.TryCast<Sprocket.Vehicles.Cannons.Cannon>()).OfType<Sprocket.Vehicles.Cannons.Cannon>()
                .GroupBy(g => (int)g.VehicleObject.VUID).ToDictionary(g => g.Key, g => g.First());
            var parts = new Dictionary<int, DrawingMounts.Part>();
            foreach (var part in DesignEditor.Instance?.AllParts() ?? Enumerable.Empty<Sprocket.Vehicles.VehicleObject>())
            {
                var parent = part.VehicleTransform?.Parent?.VehicleObject;
                parts[(int)part.VUID] = new(parent == null ? -1 : (int)parent.VUID,
                    part.GUID == DrawingMounts.TrunnionGuid, part.GUID == Conversion.RingGuid);
            }
            var candidates = guns.Select(g => (Id: g.Key, Caliber: (int)(g.Value.Blueprint?.Caliber ?? 0))).ToArray();
            var included = guns.Where(g => gunLimits.Shows(DrawingSettings.GunKey(g.Value))).Select(g => g.Key).ToHashSet();
            foreach (var drive in components.Select(c => c.TryCast<Sprocket.Vehicles.Weapons.LayingDrive>()).OfType<Sprocket.Vehicles.Weapons.LayingDrive>())
            {
                try
                {
                    var trunnions = drive.Trunnions;
                    if (trunnions == null || drive.BlueprintSlot?.HasBlueprint != true) continue;
                    int mountId = (int)trunnions.VehicleObject.VUID;
                    int? gunId = DrawingMounts.SelectGun(mountId, candidates, parts, included.Contains);
                    if (!gunId.HasValue)
                    {
                        Plugin.ModLog.LogInfo($"QOL_DRAWING mount {mountId}: no enabled gun on this mount; annotations skipped");
                        continue;
                    }
                    var cannon = guns[gunId.Value];
                    if (!TryBarrel(cannon, out var shapes, out var tip)) { Plugin.ModLog.LogWarning("QOL_DRAWING gun limits: barrel mesh unavailable; skipped this mount"); continue; }
                    var pivot = V(trunnions.transform.position);
                    var bp = drive.BlueprintSlot.Blueprint;
                    Plugin.ModLog.LogInfo($"QOL_DRAWING mount {mountId}: gun {gunId.Value}, {cannon.Blueprint?.Caliber} mm, elevation {bp.Elevation.Min} to {bp.Elevation.Max}");
                    if (readElev)
                        elevMotion.AddRange(DrawingOptions.Motion(shapes, pivot, tip, V(trunnions.transform.right), V(trunnions.transform.up),
                            bp.Elevation.Min, bp.Elevation.Max, bp.Azimuth.Min, bp.Azimuth.Max, true, false));
                    if (readTrav)
                        travMotion.AddRange(DrawingOptions.Motion(shapes, pivot, tip, V(trunnions.transform.right), V(trunnions.transform.up),
                            bp.Elevation.Min, bp.Elevation.Max, bp.Azimuth.Min, bp.Azimuth.Max, false, true));
                }
                catch (Exception ex) { Plugin.ModLog.LogWarning($"QOL_DRAWING gun limits: {ex.Message}; skipped this mount"); }
            }
            Plugin.ModLog.LogInfo($"QOL_DRAWING gun limit positions: elev={elevMotion.Count}, trav={travMotion.Count}");
        }

        // A separate ring-centred overlay, including guns mounted directly to the turret with no laying drive.
        // Use the nearest turret ancestor so a nested turret is not attributed to its outer turret as well.
        void ReadTurretMotion()
        {
            var components = DesignEditor.Instance?.AllComponents().ToList() ?? new();
            var guns = components.Select(c => c.TryCast<Sprocket.Vehicles.Cannons.Cannon>()).OfType<Sprocket.Vehicles.Cannons.Cannon>()
                .Where(g => gunLimits.Shows(DrawingSettings.GunKey(g))).ToList();
            IntPtr Owner(Sprocket.Vehicles.Cannons.Cannon cannon)
            {
                var seen = new HashSet<IntPtr>();
                for (var t = cannon.VehicleTransform; t != null && seen.Add(t.Pointer); t = t.Parent)
                    if (t.VehicleObject?.GUID == Conversion.RingGuid) return t.VehicleObject.Pointer;
                return IntPtr.Zero;
            }
            var gunsByRing = guns.ToLookup(Owner);
            foreach (var ring in components.Select(c => c.TryCast<Sprocket.Vehicles.Turrets.TurretRing>()).OfType<Sprocket.Vehicles.Turrets.TurretRing>())
            {
                try
                {
                    var slot = ring.motor?.TraverseBlueprintSlot;
                    if (slot?.HasBlueprint != true) continue;
                    var cannon = gunsByRing[ring.VehicleObject.Pointer].OrderByDescending(c => c.Blueprint?.Caliber ?? 0)
                        .ThenBy(c => c.VehicleObject.VUID).FirstOrDefault();
                    if (cannon == null || !TryBarrel(cannon, out var shapes, out var tip)) { Plugin.ModLog.LogWarning("QOL_DRAWING turret limits: unreadable barrel, skipped ring"); continue; }
                    var bp = slot.Blueprint;
                    turretMotion.AddRange(DrawingOptions.TurretMotion(shapes, V(ring.transform.position), tip, V(ring.transform.up), bp.MinAngle, bp.MaxAngle));
                    Plugin.ModLog.LogInfo($"QOL_DRAWING turret {ring.VehicleObject.VUID}: limits {bp.MinAngle} to {bp.MaxAngle} degrees");
                }
                catch (Exception ex) { Plugin.ModLog.LogWarning($"QOL_DRAWING turret limits: {ex.Message}; skipped ring"); }
            }
        }

        // Gun and turret annotations use the same read-only barrel snapshot. Read and weld
        // each native mesh once per export rather than doing it again for every overlay.
        bool TryBarrel(Sprocket.Vehicles.Cannons.Cannon cannon, out Drawing.Shape[] shapes, out N.Vector3 tip)
        {
            int id = (int)cannon.VehicleObject.VUID;
            if (barrels.TryGetValue(id, out var cached)) { shapes = cached.Shapes; tip = cached.Tip; return true; }
            shapes = Array.Empty<Drawing.Shape>(); tip = default;
            if (cannon.Barrel == null) return false;
            var collected = new List<Drawing.Shape>();
            var seen = new HashSet<IntPtr>();
            foreach (var t in cannon.Barrel.BarrelTransforms)
                if (t != null)
                    foreach (var filter in t.GetComponentsInChildren<MeshFilter>())
                        if (seen.Add(filter.Pointer) && filter.sharedMesh is { isReadable: true } mesh)
                            collected.Add(Shape(mesh, filter.transform.localToWorldMatrix));
            var points = collected.SelectMany(s => s.P).ToArray();
            if (points.Length == 0) return false;
            var forward = V(cannon.transform.forward);
            float end = points.Max(p => N.Vector3.Dot(p, forward));
            var muzzle = points.Where(p => end - N.Vector3.Dot(p, forward) < 0.002f).ToArray();
            if (muzzle.Length == 0) return false;
            tip = muzzle.Aggregate(N.Vector3.Zero, (sum,p) => sum+p) / muzzle.Length;
            shapes = collected.ToArray();
            barrels[id] = (shapes, tip);
            return true;
        }

        /// Every mesh of the vehicle as a shape (world space). Some meshes the game keeps only on the graphics card:
        /// those are counted, and drawn by their outline alone.
        List<Drawing.Shape> Shapes(out int unreadable)
        {
            unreadable = 0;
            var shapes = new List<Drawing.Shape>();
            var seen = new HashSet<IntPtr>();
            var isTrackPart = new Dictionary<IntPtr, bool>();
            bool IsTrackOwner(Sprocket.Vehicles.VehicleObject? owner)
            {
                if (owner == null) return false;
                if (isTrackPart.TryGetValue(owner.Pointer, out bool cached)) return cached;
                bool track = DesignEditor.Each(owner.Components).Any(c => c?.GetIl2CppType().Namespace == "Sprocket.Vehicles.Tracks");
                isTrackPart[owner.Pointer] = track;
                return track;
            }
            foreach (var part in DesignEditor.Instance?.AllParts() ?? Enumerable.Empty<Sprocket.Vehicles.VehicleObject>())
                foreach (var filter in part.GetComponentsInChildren<MeshFilter>())
                {
                    if (!seen.Add(filter.Pointer)) continue; // a part's children are parts too
                    var r = filter.GetComponent<Renderer>();
                    var mesh = filter.sharedMesh;
                    if (r == null || aerials.Contains(r.Pointer) || !MeshTools.Drawn(r) || !r.gameObject.activeInHierarchy || mesh == null) continue;
                    if (!mesh.isReadable) { unreadable++; continue; }
                    var ownerPart = filter.GetComponentInParent<Sprocket.Vehicles.VehicleObject>() ?? part;
                    var shape = Shape(mesh, filter.transform.localToWorldMatrix, detectMicroIslands: true);
                    shape.ContourGroup = ownerPart.VUID;
                    shape.IsFineTread = IsTrackOwner(ownerPart);
                    shapes.Add(shape);
                }
            // Crew figures (anything animated), as they stand now: they hide what's behind them and hold their place
            // in the picture. Their outline is the picture's; the lines inside a figure would only clutter it.
            foreach (var part in DesignEditor.Instance?.AllParts() ?? Enumerable.Empty<Sprocket.Vehicles.VehicleObject>())
                foreach (var skin in part.GetComponentsInChildren<SkinnedMeshRenderer>())
                {
                    if (!seen.Add(skin.Pointer) || aerials.Contains(skin.Pointer) || !MeshTools.Drawn(skin) || !skin.gameObject.activeInHierarchy) continue;
                    var posed = new Mesh();
                    try
                    {
                        skin.BakeMesh(posed, true); // with its scale; its place and turn below
                        var shape = Shape(posed, Matrix4x4.TRS(skin.transform.position, skin.transform.rotation, Vector3.one), detectMicroIslands: false);
                        shape.Edges = false;
                        shapes.Add(shape);
                    }
                    catch (Exception ex) { unreadable++; Plugin.ModLog.LogWarning($"QOL_DRAWING couldn't shape {skin.name}: {ex.Message}"); }
                    finally { UnityEngine.Object.Destroy(posed); }
                }
            return shapes;
        }

        /// A mesh (its own space) placed by `world`, as a shape.
        static Drawing.Shape Shape(Mesh mesh, Matrix4x4 world, bool detectMicroIslands = false)
        {
            var vertices = mesh.vertices;
            var triangles = mesh.triangles;
            var points = new N.Vector3[vertices.Length];
            for (int i = 0; i < points.Length; i++) points[i] = V(world.MultiplyPoint3x4(vertices[i]));
            var tris = new int[triangles.Length];
            for (int i = 0; i < tris.Length; i++) tris[i] = triangles[i];
            if (world.determinant < 0f)
            {
                for (int t = 0; t + 2 < tris.Length; t += 3)
                    (tris[t + 1], tris[t + 2]) = (tris[t + 2], tris[t + 1]);
            }
            N.Vector3[]? worldNormals = null;
            var normals = mesh.normals;
            if (normals != null && normals.Length == vertices.Length)
            {
                var normMat = world.inverse.transpose;
                worldNormals = new N.Vector3[normals.Length];
                for (int i = 0; i < normals.Length; i++)
                {
                    var wn = normMat.MultiplyVector(normals[i]);
                    float sq = wn.sqrMagnitude;
                    if (float.IsFinite(sq) && sq > 1e-12f)
                    {
                        float inv = 1f / MathF.Sqrt(sq);
                        worldNormals[i] = new N.Vector3(wn.x * inv, wn.y * inv, wn.z * inv);
                    }
                }
            }
            return Drawing.Weld(points, tris, worldNormals, detectMicroIslands);
        }

        /// Everything as it was: the camera gone, the light and the floor back.
        internal void End()
        {
            // Restore layers BEFORE re-enabling or refreshing projectors. HDRP caches the layer on registration
            // and OnValidate; doing this in the opposite order leaves the decal cached on the export-only layer.
            foreach (var (obj, layer) in movedLayers.Values)
                Restore("object layer", () => { if (obj != null) obj.layer = layer; });
            movedLayers.Clear();
            PutArmourBack();
            foreach (var dp in hiddenEnvironmentProjectors)
                Restore("environment decal", () => { if (dp != null) dp.enabled = true; });
            hiddenEnvironmentProjectors.Clear();
            foreach (var (dp, dist, fade) in restoredDecals)
            {
                Restore("decal distance", () => { if (dp != null) dp.drawDistance = dist; });
                Restore("decal fade", () => { if (dp != null) dp.fadeScale = fade; });
            }
            restoredDecals.Clear();
            // Includes projectors whose distance/fade never needed changing, and those re-enabled for geometry.
            int refreshed = 0;
            foreach (var dp in projectors)
                Restore("decal render cache", () => { if (dp != null && dp.enabled) { dp.OnValidate(); refreshed++; } });
            if (projectors.Count > 0) Plugin.ModLog.LogInfo($"QOL_DRAWING restored decal render caches after layers: {refreshed}/{projectors.Count}");
            projectors.Clear();
            foreach (var r in hidden) Restore("scene renderer", () => { if (r != null) r.enabled = true; });
            hidden.Clear();
            foreach (var t in hiddenGround) Restore("terrain", () => { if (t != null) t.enabled = true; });
            hiddenGround.Clear();
            Restore("drawing camera target", () => { if (cam != null) cam.targetTexture = null; });
            Restore("drawing camera", () => { if (cameraObject != null) UnityEngine.Object.Destroy(cameraObject); });
            Restore("render target release", () => { if (target != null) target.Release(); });
            Restore("render target", () => { if (target != null) UnityEngine.Object.Destroy(target); });
            cam = null; cameraObject = null; target = null;
            if (lightingCaptured)
            {
                Restore("fullbright", () => { if (!fullbrightWas && MeshTools.FullbrightOn) MeshTools.ToggleFullbright(); });
                Restore("fog", () => { if (!fogWas) MeshTools.Fog(off: false); });
                lightingCaptured = false;
            }
        }

        // One removed scene object or failed restoration must not prevent all remaining decals from returning.
        static void Restore(string what, Action action)
        {
            try { action(); }
            catch (Exception ex) { Plugin.ModLog.LogError($"QOL_DRAWING couldn't restore {what}: {ex}"); }
        }

        static void Fail(string what, Exception ex)
        {
            Plugin.ModLog.LogError($"QOL_DRAWING {what}: {ex}");
            DesignEditor.Instance?.Say($"Drawing sheet: {what}: {ex.Message}", 8);
        }
    }

    /// Reusable captured drawing-sheet data: supports instant downscaled realtime preview
    /// and full-resolution PNG export using the exact same compositing pipeline.
    internal sealed class CapturedSheet
    {
        internal readonly string SafeName;
        internal readonly int Width, Height;
        internal readonly float Scale;
        internal readonly int ShapeCount, UnreadableCount, MotionCount;
        readonly (int W, int H)[] viewSizes;
        readonly (int X, int Y)[] at;
        readonly byte[][] colour, insideColour;
        readonly bool[][] solid, insideSolid, ink, outlines, primaryOutlines, fineTread, microDetails;
        readonly byte[][] creaseAngles;
        readonly byte[] overlayInk;
        readonly byte[]? elevInk, travInk, turretInk;

        // Downscaled preview buffers (built once when opened in Studio for < 10 ms realtime redraws)
        internal readonly int PreviewWidth, PreviewHeight, PreviewStep;
        readonly (int W, int H)[] pViewSizes = Array.Empty<(int, int)>();
        readonly (int X, int Y)[] pAt = Array.Empty<(int, int)>();
        readonly byte[][] pColour = Array.Empty<byte[]>(), pInsideColour = Array.Empty<byte[]>();
        readonly bool[][] pSolid = Array.Empty<bool[]>(), pInsideSolid = Array.Empty<bool[]>();
        readonly bool[][] pInk = Array.Empty<bool[]>(), pOutlines = Array.Empty<bool[]>();
        readonly bool[][] pPrimaryOutlines = Array.Empty<bool[]>(), pFineTread = Array.Empty<bool[]>(), pMicroDetails = Array.Empty<bool[]>();
        readonly byte[][] pCreaseAngles = Array.Empty<byte[]>();
        readonly byte[] pOverlayInk = Array.Empty<byte>();
        readonly byte[]? pElevInk, pTravInk, pTurretInk;

        internal CapturedSheet(
            string safeName, int width, int height, float scale, int shapeCount, int unreadableCount, int motionCount,
            (int W, int H)[] viewSizes, (int X, int Y)[] at,
            byte[][] colour, bool[][] solid, byte[][] insideColour, bool[][] insideSolid,
            bool[][] ink, bool[][] outlines,
            bool[][] primaryOutlines, byte[][] creaseAngles, bool[][] fineTread, bool[][] microDetails,
            byte[] overlayInk, byte[]? elevInk, byte[]? travInk, byte[]? turretInk, bool buildPreview)
        {
            SafeName = safeName; Width = width; Height = height; Scale = scale;
            ShapeCount = shapeCount; UnreadableCount = unreadableCount; MotionCount = motionCount;
            this.viewSizes = viewSizes; this.at = at;
            this.colour = colour; this.solid = solid; this.insideColour = insideColour; this.insideSolid = insideSolid;
            this.ink = ink; this.outlines = outlines;
            this.primaryOutlines = primaryOutlines; this.creaseAngles = creaseAngles; this.fineTread = fineTread; this.microDetails = microDetails;
            this.overlayInk = overlayInk; this.elevInk = elevInk; this.travInk = travInk; this.turretInk = turretInk;

            if (!buildPreview)
            {
                PreviewStep = 1; PreviewWidth = width; PreviewHeight = height;
                return;
            }
            PreviewStep = DrawingStudioMath.PreviewStep(width, 1400);
            PreviewWidth = Math.Max(1, (width + PreviewStep - 1) / PreviewStep);
            PreviewHeight = Math.Max(1, (height + PreviewStep - 1) / PreviewStep);
            int n = viewSizes.Length;
            pViewSizes = new (int, int)[n];
            pAt = new (int, int)[n];
            pColour = new byte[n][]; pInsideColour = new byte[n][];
            pSolid = new bool[n][]; pInsideSolid = new bool[n][];
            pInk = new bool[n][]; pOutlines = new bool[n][];
            pPrimaryOutlines = new bool[n][]; pCreaseAngles = new byte[n][]; pFineTread = new bool[n][]; pMicroDetails = new bool[n][];
            for (int i = 0; i < n; i++)
            {
                var (vw, vh) = viewSizes[i];
                pAt[i] = (at[i].X / PreviewStep, at[i].Y / PreviewStep);
                pColour[i] = DrawingStudioMath.DownsampleRgb(colour[i], vw, vh, PreviewStep, out int pw, out int ph);
                pInsideColour[i] = DrawingStudioMath.DownsampleRgb(insideColour[i], vw, vh, PreviewStep, out _, out _);
                pSolid[i] = DrawingStudioMath.DownsampleMask(solid[i], vw, vh, PreviewStep, out _, out _);
                pInsideSolid[i] = DrawingStudioMath.DownsampleMask(insideSolid[i], vw, vh, PreviewStep, out _, out _);
                pInk[i] = DrawingStudioMath.DownsampleMask(ink[i], vw, vh, PreviewStep, out _, out _);
                pOutlines[i] = DrawingStudioMath.DownsampleMask(outlines[i], vw, vh, PreviewStep, out _, out _);
                pPrimaryOutlines[i] = DrawingStudioMath.DownsampleMask(primaryOutlines[i], vw, vh, PreviewStep, out _, out _);
                pCreaseAngles[i] = DrawingStudioMath.DownsampleMaxBytes(creaseAngles[i], vw, vh, PreviewStep, out _, out _);
                pFineTread[i] = DrawingStudioMath.DownsampleMask(fineTread[i], vw, vh, PreviewStep, out _, out _);
                pMicroDetails[i] = DrawingStudioMath.DownsampleMask(microDetails[i], vw, vh, PreviewStep, out _, out _);
                pViewSizes[i] = (pw, ph);
            }
            pOverlayInk = DownsampleOverlay(overlayInk, width, height, PreviewStep, PreviewWidth, PreviewHeight);
            if (elevInk != null) pElevInk = DownsampleOverlay(elevInk, width, height, PreviewStep, PreviewWidth, PreviewHeight);
            if (travInk != null) pTravInk = DownsampleOverlay(travInk, width, height, PreviewStep, PreviewWidth, PreviewHeight);
            if (turretInk != null) pTurretInk = DownsampleOverlay(turretInk, width, height, PreviewStep, PreviewWidth, PreviewHeight);
        }

        static byte[] DownsampleOverlay(byte[] src, int srcW, int srcH, int step, int dstW, int dstH)
        {
            if (step <= 1) return (byte[])src.Clone();
            var dst = new byte[dstW * dstH];
            for (int dy = 0; dy < dstH; dy++)
            {
                int sy0 = dy * step, sy1 = Math.Min(srcH, sy0 + step);
                for (int dx = 0; dx < dstW; dx++)
                {
                    int sx0 = dx * step, sx1 = Math.Min(srcW, sx0 + step);
                    byte darkest = 255;
                    for (int sy = sy0; sy < sy1; sy++)
                    {
                        int row = sy * srcW;
                        for (int sx = sx0; sx < sx1; sx++)
                            if (src[row + sx] < darkest) darkest = src[row + sx];
                    }
                    dst[dy * dstW + dx] = darkest;
                }
            }
            return dst;
        }

        internal byte[] Composite(DrawingStudioSettings s, DrawingPreviewTab tab, bool preview)
        {
            bool usePrev = preview && pOverlayInk.Length > 0;
            int w = usePrev ? PreviewWidth : Width;
            int h = usePrev ? PreviewHeight : Height;
            var vs = usePrev ? pViewSizes : viewSizes;
            var pos = usePrev ? pAt : at;
            var col = usePrev ? pColour : colour;
            var sol = usePrev ? pSolid : solid;
            var inCol = usePrev ? pInsideColour : insideColour;
            var inSol = usePrev ? pInsideSolid : insideSolid;
            var fullInk = usePrev ? pInk : ink;
            var sil = usePrev ? pOutlines : outlines;
            var primArr = usePrev ? pPrimaryOutlines : primaryOutlines;
            var creaseArr = usePrev ? pCreaseAngles : creaseAngles;
            var treadArr = usePrev ? pFineTread : fineTread;
            var microArr = usePrev ? pMicroDetails : microDetails;
            var ov = usePrev ? pOverlayInk : overlayInk;
            float sc = usePrev ? Scale / PreviewStep : Scale;

            float strength = DrawingOptions.Strength(s.LineStrength);
            bool useClean = s.LineMode == DrawingLineMode.CleanOutlines;
            bool drawLines = s.LineMode != DrawingLineMode.None;
            float mix = Math.Clamp(s.SeeThroughMix / 100f, 0f, 1f);
            bool isBlueprint = tab == DrawingPreviewTab.Blueprint;
            bool isLines = tab == DrawingPreviewTab.Lines || isBlueprint;

            var (bgR, bgG, bgB) = DrawingStudioMath.PaperBase(s.PaperTone, s.CustomBgHex);
            bool darkBg = !isBlueprint && (0.299f * bgR + 0.587f * bgG + 0.114f * bgB) < 110f;
            byte inkGrey = DrawingStudioMath.InkGrey(s.LineDarkness, darkBg);
            var rgb = new byte[w * h * 3];
            if (isBlueprint)
            {
                Array.Fill(rgb, (byte)255);
            }
            else if (s.PaperGrain <= 0.01f)
            {
                if (bgR == 255 && bgG == 255 && bgB == 255)
                {
                    Array.Fill(rgb, (byte)255);
                }
                else
                {
                    for (int q = 0; q < rgb.Length; q += 3) { rgb[q] = bgR; rgb[q + 1] = bgG; rgb[q + 2] = bgB; }
                }
            }
            else
            {
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        var (pr, pg, pb) = DrawingStudioMath.PaperPixel(s.PaperTone, x, y, s.PaperGrain, s.CustomBgHex);
                        int q = (y * w + x) * 3;
                        rgb[q] = pr; rgb[q + 1] = pg; rgb[q + 2] = pb;
                    }
            }

            int lineThick = Math.Clamp((int)MathF.Round(s.LineThickness), 1, 4);
            // Match Studio preview weight to full-res export WYSIWYG (PreviewStep ~3 means 1 px preview = 3 px full-res).
            float effStrength = usePrev && PreviewStep > 1
                ? strength * (lineThick switch { 1 => 0.45f, 2 => 0.78f, _ => 1f })
                : strength;
            int primaryDilate = usePrev ? (lineThick >= 4 ? 2 : 1) : lineThick;
            int secDilate = usePrev ? 1 : Math.Max(1, lineThick - 1);
            int treadDilate = usePrev ? 1 : (lineThick >= 4 ? 2 : 1);
            byte creaseThreshold = (byte)Math.Clamp((int)MathF.Round(s.CreaseAngleDeg), 5, 60);
            int gridLineW = usePrev ? 1 : Math.Max(1, DrawingStudioMath.PreviewStep(Width, 1400));
            var effGrid = s.EffectiveGridMode;

            // Build sheet-space vehicle silhouette mask when Grid: Behind is active so the grid stops cleanly at the tank.
            bool[]? vehicleMask = null;
            if (effGrid == DrawingGridMode.Behind)
            {
                vehicleMask = new bool[w * h];
                for (int i = 0; i < vs.Length; i++)
                {
                    var (vw, vh) = vs[i];
                    int ox = pos[i].X, oy = pos[i].Y;
                    var sBuf = sol[i];
                    var isBuf = inSol[i];
                    for (int y = 0; y < vh; y++)
                    {
                        int sy = oy + y;
                        if (sy < 0 || sy >= h) continue;
                        int dstRow = sy * w;
                        int srcRow = y * vw;
                        for (int x = 0; x < vw; x++)
                        {
                            int sx = ox + x;
                            if (sx < 0 || sx >= w) continue;
                            int p = srcRow + x;
                            if (sBuf[p] || (tab == DrawingPreviewTab.SeeThrough && isBuf[p]))
                                vehicleMask[dstRow + sx] = true;
                        }
                    }
                }
            }

            // Background grid on Colour, Lines, and See-Through sheets (drawn onto paper beneath vehicle & annotations).
            if (!isBlueprint && effGrid != DrawingGridMode.Off)
            {
                int gridStep = Math.Max(1, (int)MathF.Round(sc / 4f));
                DrawingStudioMath.ApplyPaperGrid(rgb, w, h, gridStep, s.GridStrength, s.GridDarkness, darkBg, gridLineW, vehicleMask);
            }

            for (int i = 0; i < vs.Length; i++)
            {
                var (vw, vh) = vs[i];
                int ox = pos[i].X, oy = pos[i].Y;
                var cBuf = col[i]; var sBuf = sol[i];
                var icBuf = inCol[i]; var isBuf = inSol[i];

                bool needCleanLayers = useClean && (isLines || (drawLines && tab == DrawingPreviewTab.Colour));
                bool[]? primary = null, secondary = null, tread = null, micro = null;
                bool[]? fullLineMask = null;
                if (needCleanLayers)
                {
                    primary = DrawingStudioMath.DilateMask(primArr[i], vw, vh, primaryDilate);
                    var rawCrease = creaseArr[i];
                    var secRaw = new bool[rawCrease.Length];
                    for (int p = 0; p < rawCrease.Length; p++)
                        if (rawCrease[p] >= creaseThreshold) secRaw[p] = true;
                    secondary = DrawingStudioMath.DilateMask(secRaw, vw, vh, secDilate);
                    tread = DrawingStudioMath.DilateMask(treadArr[i], vw, vh, treadDilate);
                    micro = s.ShowRivets ? microArr[i] : null;
                }
                else if (isLines || (drawLines && tab == DrawingPreviewTab.Colour))
                {
                    fullLineMask = DrawingStudioMath.DilateMask(fullInk[i], vw, vh, primaryDilate);
                }

                var rawStMask = s.SeeThroughSilhouette ? sil[i] : fullInk[i];
                var stMask = (drawLines && tab == DrawingPreviewTab.SeeThrough)
                    ? DrawingStudioMath.DilateMask(rawStMask, vw, vh, primaryDilate) : rawStMask;

                byte activeInk = isBlueprint ? (byte)0 : inkGrey;

                for (int y = 0; y < vh; y++)
                {
                    int sy = oy + y;
                    if (sy < 0 || sy >= h) continue;
                    int dstRow = sy * w;
                    int srcRow = y * vw;
                    for (int x = 0; x < vw; x++)
                    {
                        int sx = ox + x;
                        if (sx < 0 || sx >= w) continue;
                        int p = srcRow + x;
                        int q = (dstRow + sx) * 3;

                        if (isLines)
                        {
                            if (needCleanLayers)
                            {
                                if (primary![p]) DrawingOptions.Ink(rgb, q, activeInk, effStrength);
                                else if (secondary![p]) DrawingOptions.Ink(rgb, q, activeInk, usePrev ? effStrength * 0.78f : effStrength);
                                else if (tread![p]) DrawingOptions.Ink(rgb, q, activeInk, usePrev ? effStrength * 0.62f : effStrength);
                                else if (micro != null && micro[p]) DrawingOptions.Ink(rgb, q, activeInk, effStrength * 0.85f);
                            }
                            else if (fullLineMask != null && fullLineMask[p])
                            {
                                DrawingOptions.Ink(rgb, q, activeInk, effStrength);
                            }
                            continue;
                        }

                        bool hasShell = sBuf[p];
                        bool hasCore = isBuf[p];
                        if (tab == DrawingPreviewTab.Colour)
                        {
                            if (hasShell)
                            {
                                var (gr, gg, gb) = DrawingStudioMath.GradePixel(cBuf[p * 3], cBuf[p * 3 + 1], cBuf[p * 3 + 2], sx, sy, s);
                                rgb[q] = gr; rgb[q + 1] = gg; rgb[q + 2] = gb;
                            }
                            if (drawLines)
                            {
                                if (needCleanLayers)
                                {
                                    if (primary![p]) DrawingOptions.Ink(rgb, q, inkGrey, effStrength);
                                    else if (secondary![p]) DrawingOptions.Ink(rgb, q, inkGrey, usePrev ? effStrength * 0.78f : effStrength);
                                    else if (tread![p]) DrawingOptions.Ink(rgb, q, inkGrey, usePrev ? effStrength * 0.62f : effStrength);
                                    else if (micro != null && micro[p]) DrawingOptions.Ink(rgb, q, inkGrey, effStrength * 0.85f);
                                }
                                else if (fullLineMask != null && fullLineMask[p])
                                {
                                    DrawingOptions.Ink(rgb, q, inkGrey, effStrength);
                                }
                            }
                        }
                        else if (tab == DrawingPreviewTab.SeeThrough)
                        {
                            if (hasShell || hasCore)
                            {
                                byte er = hasShell ? cBuf[p * 3] : rgb[q];
                                byte eg = hasShell ? cBuf[p * 3 + 1] : rgb[q + 1];
                                byte eb = hasShell ? cBuf[p * 3 + 2] : rgb[q + 2];
                                byte ir = hasCore ? icBuf[p * 3] : rgb[q];
                                byte ig = hasCore ? icBuf[p * 3 + 1] : rgb[q + 1];
                                byte ib = hasCore ? icBuf[p * 3 + 2] : rgb[q + 2];
                                byte mr = (byte)MathF.Round(er * (1f - mix) + ir * mix);
                                byte mg = (byte)MathF.Round(eg * (1f - mix) + ig * mix);
                                byte mb = (byte)MathF.Round(eb * (1f - mix) + ib * mix);
                                var (gr, gg, gb) = DrawingStudioMath.GradePixel(mr, mg, mb, sx, sy, s);
                                rgb[q] = gr; rgb[q + 1] = gg; rgb[q + 2] = gb;
                            }
                            if (drawLines && stMask[p])
                                DrawingOptions.Ink(rgb, q, inkGrey, effStrength);
                        }
                    }
                }
            }

            // Stamp pre-rendered vector annotations (dimensions, labels, ruler, title block)
            // plus toggleable instant motion layers (gun elevation, gun traverse, turret rotation).
            void StampOverlay(byte[]? layer)
            {
                if (layer == null) return;
                for (int p = 0; p < layer.Length; p++)
                {
                    byte v = layer[p];
                    if (v >= 255) continue;
                    int q = p * 3;
                    float a = (255 - v) / 255f;
                    if (isBlueprint)
                    {
                        rgb[q] = rgb[q + 1] = rgb[q + 2] = Math.Min(rgb[q], v);
                    }
                    else if (darkBg)
                    {
                        // Light ink on dark custom backgrounds so dimensions and spec text stay crisp.
                        const float light = 238f;
                        rgb[q] = (byte)MathF.Round(rgb[q] * (1f - a) + light * a);
                        rgb[q + 1] = (byte)MathF.Round(rgb[q + 1] * (1f - a) + light * a);
                        rgb[q + 2] = (byte)MathF.Round(rgb[q + 2] * (1f - a) + light * a);
                    }
                    else
                    {
                        rgb[q] = (byte)MathF.Round(rgb[q] * (1f - a) + v * a);
                        rgb[q + 1] = (byte)MathF.Round(rgb[q + 1] * (1f - a) + v * a);
                        rgb[q + 2] = (byte)MathF.Round(rgb[q + 2] * (1f - a) + v * a);
                    }
                }
            }
            StampOverlay(ov);
            if (s.ShowElevation) StampOverlay(usePrev ? pElevInk : elevInk);
            if (s.ShowTraverse) StampOverlay(usePrev ? pTravInk : travInk);
            if (s.ShowTurretRotation) StampOverlay(usePrev ? pTurretInk : turretInk);

            if (isBlueprint)
            {
                int gridStep = effGrid != DrawingGridMode.Off ? Math.Max(1, (int)MathF.Round(sc / 4f)) : 0;
                return DrawingOptions.Blueprint(rgb, w, h, gridStep, DrawingOptions.Strength(s.GridStrength), DrawingOptions.Strength(s.GridDarkness), gridLineW, vehicleMask);
            }
            return rgb;
        }

        internal string Export(DrawingStudioSettings s, DrawingPreviewTab? singleTab, bool includeBlueprint = true)
        {
            var dir = PhotosDirectory();
            var basePath = Path.Combine(dir, SafeName);

            if (singleTab is { } tab)
            {
                string suffix = tab switch
                {
                    DrawingPreviewTab.Lines => ".png",
                    DrawingPreviewTab.Colour => " (colour).png",
                    DrawingPreviewTab.SeeThrough => " (see-through).png",
                    DrawingPreviewTab.Blueprint => " (blueprint).png",
                    _ => ".png"
                };
                string path = basePath + suffix;
                Drawing.SavePng(path, Width, Height, Composite(s, tab, preview: false));
                Plugin.ModLog.LogInfo($"QOL_DRAWING_STUDIO saved {path} ({Width}x{Height}, tab={tab}, lineMode={s.LineMode}, paper={s.PaperTone})");
                DesignEditor.Instance?.Say($"Drawing Studio exported: {Path.GetFileName(path)}", 6);
                return path;
            }

            Drawing.SavePng(basePath + ".png", Width, Height, Composite(s, DrawingPreviewTab.Lines, preview: false));
            Drawing.SavePng(basePath + " (colour).png", Width, Height, Composite(s, DrawingPreviewTab.Colour, preview: false));
            Drawing.SavePng(basePath + " (see-through).png", Width, Height, Composite(s, DrawingPreviewTab.SeeThrough, preview: false));
            if (includeBlueprint)
                Drawing.SavePng(basePath + " (blueprint).png", Width, Height, Composite(s, DrawingPreviewTab.Blueprint, preview: false));

            Plugin.ModLog.LogInfo($"QOL_DRAWING saved {basePath}.png, (colour), (see-through){(includeBlueprint ? ", (blueprint)" : "")}, {Width}x{Height}: {ShapeCount} shapes, {UnreadableCount} unreadable; lineMode={s.LineMode}, strength={s.LineStrength:0}%, paper={s.PaperTone}, grain={s.PaperGrain:0}%, motion={MotionCount}");
            DesignEditor.Instance?.Say($"Drawing sheet saved ({(includeBlueprint ? "lines, colour, see-through, blueprint" : "lines, colour, see-through")}): {SafeName}.png", 8);
            return basePath + ".png";
        }
    }
}
