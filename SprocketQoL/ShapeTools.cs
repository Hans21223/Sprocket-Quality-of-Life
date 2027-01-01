using HarmonyLib;
using Sprocket.MeshEditing;
using Sprocket.PlateMesh;
using Sprocket.UI;
using Sprocket.Vehicles;
using Sprocket.Vehicles.PlateStructures.Design;

namespace SprocketQoL;

/// Add-on panel: "Merge add-ons" folds the other selected add-ons into this one, "Scatter" spreads copies of them over
/// it, "Cut with this add-on" cuts the add-on's shape out of the structure under it (a Boolean cut) or keeps only the
/// overlap (the opposite: an intersect), "Drape as cloth" turns it into cloth or a net, and "Mirror side" makes its
/// mirrored copy an add-on of its own.
/// (Round add-ons are palette parts in the "Round Add-on Parts" data mod, placed like the game's cube.)
[HarmonyPatch]
public static class ShapeTools
{
    internal static void Draw(PlateStructureEditor __instance, Panel layout) => Ui.Inspector("Merge and cut", layout, () =>
    {
        var part = __instance.Component.VehicleObject;
        var editor = DesignEditor.Instance;
        var ui = Ui.Drawer(layout);
        if (editor == null || ui == null || part.GUID is not (Conversion.AddonGuid or Conversion.CompartmentGuid)) return;
        int addon = (int)part.VUID;
        bool body = part.GUID == Conversion.CompartmentGuid; // a turret or hull: add-ons can merge into it
        bool hasParent = part.GetComponent<VehicleTransform>()?.Parent != null;
        var others = editor.SelectedParts(Conversion.AddonGuid).Where(v => v != addon).ToList();

        Ui.Section(layout, body ? "Merge add-ons into this" : "Merge add-ons");
        if (others.Count == 0)
        {
            ui.InfoField(body
                ? "Shift+Click add-ons first, then Shift+Click this hull/turret last to Merge or Scatter onto it."
                : $"Select at least two add-ons. {Keybinds.Shown("join")} merges them into the last selected add-on.", 2);
        }
        else
        {
            ui.InfoField($"Ready: {others.Count} selected add-on{(others.Count == 1 ? "" : "s")} will join this {(body ? "hull or turret" : "add-on")}. Ctrl+Z undoes.", 2);
            var tip = new Tip("Merge into this part", body
                ? "Keeps the add-ons' position, shape and armour, and makes them part of this hull or turret. Their interior becomes part of this compartment. Mirrored copies merge too. Ctrl+Z undoes the merge."
                : "Keeps the add-ons' position, shape and armour. Attached parts move onto this add-on. When every selected add-on has a mirror partner, those partners merge too. Ctrl+Z undoes the merge.");
            ui.Button($"Merge {others.Count} add-on{(others.Count == 1 ? "" : "s")} into this", Ui.Callback(() =>
                editor.RequestLiveEdit("Merging add-ons", $"Merged {others.Count} add-on{(others.Count == 1 ? "" : "s")} into part {addon}.", json => AddonEdits.PlanMerge(json, addon, others, editor.LiveShapes(json)))), tip);
        }

        Ui.Section(layout, "Scatter add-ons over this");
        if (others.Count == 0)
        {
            ui.InfoField("Shift+Click add-ons to scatter (e.g. foliage, stowage), then Shift+Click this target part last.", 2);
        }
        else
        {
            ui.InfoField($"Ready: scatter {others.Count} add-on template{(others.Count == 1 ? "" : "s")} onto Part #{addon} with live Seed, Spacing, Surface & Tilt tuning.", 2);
            ui.Slider("Copies", scatterCount, 1, AddonEdits.MaxScatter, Ui.FloatCallback(v => scatterCount = (int)Math.Round(v)));
            ui.ToggleField("Faces up only", scatterUp, Ui.BoolCallback(v => scatterUp = v),
                "On: copies land only where this part's faces look up (a deck, a roof), as leaves fall. Off: on every face, sides and underneath too.");
            ui.Button("Scatter the copies (Live)", Ui.Callback(() => Scatter(addon, others)), new Tip("Scatter 2.0",
                "Places copies attached to this part inside one undoable Ctrl+Z group and opens a live SCATTER popup for instant Seed Re-roll, Min Spacing, Surface filter, Align, Yaw, Tilt, and Sink/Offset tuning."));
        }

        if (!body || hasParent)
        {
            Ui.Section(layout, "Array / Repeat");
            ui.InfoField("Live 3D Linear or Radial cloner with amber ghost preview, Auto-Fit Bounds, and instant Ctrl+Z undo.", 2);
            ui.Button("Repeat / Array selected parts...", Ui.Callback(PartPatterns.Open), new Tip("Array / Repeat 2.0",
                "Opens the live 3D ARRAY / RADIAL floating popup while keeping camera orbit/pan/zoom free."));
            Ui.Section(layout, "Snap & Conform");
            ui.InfoField("Snap this part flush onto any hovered hull/turret face, cut a fitted opening for it, or shrinkwrap its mesh.", 2);
            ui.Button("Flush-Mount to Face...", Ui.Callback(() => FlushMountSession.Start(editor)), new Tip("Flush-Mount Part to Face",
                "Click any plate face on the vehicle to snap and align this part flush onto it (with Gap, Yaw, Base Axis, and Ctrl+Z undo)."));
            ui.Button("Cut Recess / Hole for This Part...", Ui.Callback(() => SpawnFittedCutterForPart(addon, launchBooleanRecess: true)), new Tip("Cut Recess / Hole for This Part",
                "Automatically creates a plate-aligned cutter box fitted to this part (with gun-barrel slab clamping) and immediately cuts a clean Recess opening into the host armour plate."));
            ui.Button("Spawn Fitted Cutter Box", Ui.Callback(() => SpawnFittedCutterForPart(addon, launchBooleanRecess: false)), new Tip("Spawn Fitted Cutter Box",
                "Creates a plate-aligned cutter add-on fitted around this part so you can inspect or tweak it before running a Boolean cut."));
            ui.Button("Shrinkwrap Add-on...", Ui.Callback(() => ShrinkwrapSession.Start(__instance)), new Tip("Shrinkwrap / Surface Project",
                "Project this add-on's vertices onto the nearest surface of other vehicle plates (with 2 mm default Z-fighting guard)."));
            ui.Button("Pipe / Exhaust / Cable Studio...", Ui.Callback(() => PipeGizmoSession.Start(__instance)), new Tip("Pipe, Exhaust & Cable Studio 2.0",
                "Launch the interactive 3D Pipe Studio to click-route exhausts, tow cables, grab handles, and hoses directly over tank armour."));
        }

        DrawPivotOriginSection(__instance, layout, editor, addon);

        if (body) return; // cutting/draping/real-mirror are for add-ons

        Ui.Section(layout, "Boolean with this add-on");
        BooleanSession.RequestPreviewThisFrame();
        var targets = editor.SelectedParts().Where(v => v != addon).ToList();
        string what = targets.Count == 0 ? "the parent structure it sits on" : $"{targets.Count} selected part{(targets.Count == 1 ? "" : "s")}";
        ui.InfoField($"Ready: Part #{addon} → {what}. Overlap amber seam preview shows live cut lines before you click.", 2);
        // Labels fit the game's label column (about 14 characters); the tooltip says the rest.
        ui.ToggleField("Keep cutter", keepCutter, Ui.BoolCallback(v => keepCutter = v),
            "Keep the cutting add-on. Off: removes this add-on after cutting. On: keeps it so you can move it and cut again.");
        ui.ToggleField("Clean slivers", Plugin.BooleanCleanSlivers?.Value ?? true, Ui.BoolCallback(v =>
        {
            if (Plugin.BooleanCleanSlivers != null) Plugin.BooleanCleanSlivers.Value = v;
        }), "Collapse tiny micro-sliver edges (< 3 mm) along Boolean Union seams so Fillet and Bevel run cleanly.");
        ui.ToggleField("Select seam", Plugin.BooleanSelectSeam?.Value ?? true, Ui.BoolCallback(v =>
        {
            if (Plugin.BooleanSelectSeam != null) Plugin.BooleanSelectSeam.Value = v;
        }), "Automatically switch to Edges mode and select the welded seam ring after a Boolean Union.");
        var fillTip = new Tip("Surrounding faces", "Click to cycle the layout around the cut. Auto (smart) keeps clean 4-quad miters on rectangular openings and switches to Rectangle Box on curved holes. Fewest points uses only existing corners. Light/Smooth fill add support rings. Rectangle box adds a rectangular border.");
        int fillIdx = Math.Clamp((int)fill, 0, Fill.BooleanModeNames.Length - 1);
        ui.Button($"Faces: {Fill.BooleanModeNames[fillIdx]}", Ui.Callback(() =>
        {
            fill = (Fill.Mode)((fillIdx + 1) % Fill.BooleanModeNames.Length);
            rectangleBox = (fill == Fill.Mode.Rectangle);
            __instance.RequestRedraw();
        }), fillTip);
        ui.Slider("Clearance (mm)", clearanceMm, -50f, 100f, Ui.FloatCallback(v => clearanceMm = MathF.Round(v)));
        ui.Button("Cut through-hole", Ui.Callback(() => Cut(addon, targets, pocket: false)), new Tip("Cut through-hole",
            "Makes an opening through every plate this add-on overlaps. Mirrored plates are cut on both sides. Ctrl+Z undoes the cut."));
        ui.Button("Cut recess (walls and floor)", Ui.Callback(() => Cut(addon, targets, pocket: true)), new Tip("Cut recess",
            "Makes a recess with walls and a floor, shaped by this add-on. The new plates inherit the add-on's armour. Works on open turrets too. Ctrl+Z undoes."));
        ui.Button("Keep only the overlap", Ui.Callback(() => Cut(addon, targets, pocket: false, keepInside: true)), new Tip("Keep only the overlap",
            "The opposite of a cut (an intersect): keeps only the part of the plates inside this add-on and removes the rest. Ctrl+Z undoes."));
        ui.Button("Join into one shape (union)", Ui.Callback(() => Union(addon, targets)), new Tip("Join (union)",
            "This add-on and the target shape become one shape (with T-junction stitching and open-target turret support). Ctrl+Z undoes."));
        ui.Button($"Weld profile: {WeldProfileNames[(int)weldProfile]}", Ui.Callback(() =>
        {
            weldProfile = (BooleanSeamMath.CastWeldProfile)(((int)weldProfile + 1) % WeldProfileNames.Length);
            __instance.RequestRedraw();
        }), new Tip("Weld profile", "Cast Fillet: smooth concave cast blend. Chamfer: flat 45° bevel collar. Weld Bead: proud convex RHA arc-weld seam."));
        ui.Slider("Cast blend (mm)", castBlendMm, 5f, 150f, Ui.FloatCallback(v => castBlendMm = MathF.Round(v)));
        ui.Slider("Cast segments", castBlendSegments, 1, 4, Ui.FloatCallback(v => castBlendSegments = (int)MathF.Round(v)));
        ui.Slider("Cast smooth (%)", castBlendSmooth, 0f, 100f, Ui.FloatCallback(v => castBlendSmooth = MathF.Round(v)));
        ui.Button("Join & cast blend (smooth weld)", Ui.Callback(() => CastBlendUnion(addon, targets)), new Tip("Join & cast blend",
            "1-click smooth cast-steel weld: joins this add-on into the target shape with T-junction stitching, perpendicular collar pullback, smooth thickness blending, and live <2 ms post-weld popup tuning. Ctrl+Z undoes."));
        ui.Button("Slice in two", Ui.Callback(() => Slice(addon, targets)), new Tip("Slice in two",
            "Splits the target shape along the add-on's surface in-place (works on Hulls, Turrets, and Add-ons with Ctrl+Z undo!)."));

        Ui.Section(layout, "Drape as cloth");
        ui.InfoField("Live 3D Cloth & Camo Net 2.0: drop a tarp, Barracuda scrim net, canvas gun boot, or rolled tarp with cinched straps. Press Space to freeze mid-fall.", 3);
        ui.Button($"Style: {ClothStyleNames[(int)clothStyle]}", Ui.Callback(() =>
        {
            clothStyle = (ClothNetBuilder.ClothStyle)(((int)clothStyle + 1) % ClothStyleNames.Length);
            clothNet = clothStyle == ClothNetBuilder.ClothStyle.CamoNet;
            __instance.RequestRedraw();
        }), new Tip("Cloth style", "Cycle between Solid Tarp (preserves add-on polygon), Camo Net 2.0, Canvas Gun Boot (pinned ends), and Rolled Tarp (conforms with cinched straps)."));

        if (clothStyle == ClothNetBuilder.ClothStyle.CamoNet)
        {
            ui.Button($"Net pattern: {NetPatternNames[(int)netPattern]}", Ui.Callback(() =>
            {
                netPattern = (ClothNetBuilder.NetPattern)(((int)netPattern + 1) % NetPatternNames.Length);
                __instance.RequestRedraw();
            }), new Tip("Net pattern", "Barracuda Scrim: draped base with 3D ruffled foliage strips and ragged border. Diamond: 45° woven net. Square: classic perforated grid."));
            ui.Slider("Scrim density (%)", scrimDensity * 100f, 0f, 100f, Ui.FloatCallback(v => scrimDensity = MathF.Round(v) / 100f));
            ui.Slider("Ragged edge (%)", raggedEdge * 100f, 0f, 100f, Ui.FloatCallback(v => raggedEdge = MathF.Round(v) / 100f));
            ui.Slider("Hole size (%)", netHole * 100, 35, 85, Ui.FloatCallback(v => { netHole = MathF.Round(v) / 100; __instance.RequestRedraw(); }));
            if (netPattern == ClothNetBuilder.NetPattern.Square)
                ui.Slider("Holes (mm)", netHoleMm, 2, 200, Ui.FloatCallback(v => { netHoleMm = MathF.Round(v); __instance.RequestRedraw(); }));
        }
        else if (clothStyle == ClothNetBuilder.ClothStyle.Tarp)
        {
            ui.ToggleField("Hem lip", clothHemLip, Ui.BoolCallback(v => clothHemLip = v),
                "Add a thin weighted hem fold along open tarp edges.");
        }
        else if (clothStyle == ClothNetBuilder.ClothStyle.CanvasBoot)
        {
            ui.Slider("Pleats", clothPleats, 2, 8, Ui.FloatCallback(v => clothPleats = Math.Clamp((int)MathF.Round(v), 2, 8)));
        }
        else if (clothStyle == ClothNetBuilder.ClothStyle.RolledTarp)
        {
            ui.Slider("Tie-down straps", clothStraps, 0, 5, Ui.FloatCallback(v => clothStraps = (int)MathF.Round(v)));
            ui.ToggleField("Rotate roll 90°", clothRotateRoll90, Ui.BoolCallback(v => clothRotateRoll90 = v),
                "Swap the roll's axis by 90° across the add-on's footprint.");
        }

        if (clothStyle != ClothNetBuilder.ClothStyle.RolledTarp)
        {
            ui.Button($"Pin mode: {PinModeNames[(int)clothPinMode]}", Ui.Callback(() =>
            {
                clothPinMode = (ClothNetBuilder.ClothPinMode)(((int)clothPinMode + 1) % PinModeNames.Length);
                __instance.RequestRedraw();
            }), new Tip("Pin mode", "Free Drop: falls freely. Selected Anchors: pins currently selected points. Front Edge / 4 Corners: pins awning or canopy anchors with 0 mm drift."));
            ui.Slider("Spacing (cm)", clothCell * 100, 4, 25, Ui.FloatCallback(v => { clothCell = MathF.Round(v) / 100; __instance.RequestRedraw(); }));
            ui.Slider("Stiffness (%)", clothStiffness * 100, 2, 100, Ui.FloatCallback(v => clothStiffness = MathF.Round(v) / 100));
            ui.Slider("Slack / wrinkles (%)", clothSlack * 100f, 100f, 140f, Ui.FloatCallback(v => clothSlack = MathF.Round(v) / 100f));
        }

        ui.Slider("Thickness (mm)", clothThicknessMm, 1, 10, Ui.FloatCallback(v => clothThicknessMm = Math.Clamp((int)MathF.Round(v), 1, 10)));
        ui.ToggleField("Skip hidden (F2/F3)", clothSkipHidden, Ui.BoolCallback(v => clothSkipHidden = v),
            "On: parts hidden with F2/F3 and whip antennas are ignored during draping so you can hide clutter and drape cleanly underneath.");
        ui.Button($"Lands on: {LandsOnNames[(int)landsOn]}", Ui.Callback(() =>
        {
            landsOn = (AddonEdits.LandsOn)(((int)landsOn + 1) % LandsOnNames.Length);
            __instance.RequestRedraw();
        }), new Tip("Lands on", "Choose what catches the cloth: Everything, Only selected parts (select targets, then cloth last), or All except selected parts."));

        int estCorners = EstimateClothCorners(__instance);
        ui.InfoField($"Corner budget: ~{estCorners:N0} / 65,535 corners · Default 1 mm lightweight fabric.", 1);
        ui.Button($"Drape {ClothStyleNames[(int)clothStyle]} (Live 3D)", Ui.Callback(() => Drape(addon)), new Tip("Drape as cloth",
            "Runs a live 3D falling cloth simulation on a background thread (RMB orbits camera freely, Space freezes mid-fall). After settling, opens an instant (<3 ms) CLOTH / NET adjust popup. Ctrl+Z undoes."));

        Ui.Section(layout, "Mirror side");
        ui.Button("Make the mirror side a real add-on", Ui.Callback(() => RealMirror(addon)), new Tip("Make the mirror side real",
            "The mirrored copy the game shows on the other side (of the tank, or of the turret it sits on) becomes an add-on of its own, to edit, move or delete apart from this one. A mirror twin pair stops being a pair, each with its own shape. Nothing moves. Mirror (symmetry) is switched off, so each side moves alone. Restore undoes it."));
    });

    /// Selects a Cloth 2.0 style and starts draping `addon` immediately (used by Radial Wheel).
    internal static void DrapeWithStyle(int addon, ClothNetBuilder.ClothStyle style)
    {
        clothStyle = style;
        clothNet = style == ClothNetBuilder.ClothStyle.CamoNet;
        Drape(addon);
    }

    static ClothNetBuilder.ClothBuildOptions BuildCurrentClothOptions()
    {
        var style = clothNet && clothStyle == ClothNetBuilder.ClothStyle.Tarp
            ? ClothNetBuilder.ClothStyle.CamoNet
            : (!clothNet && clothStyle == ClothNetBuilder.ClothStyle.CamoNet ? ClothNetBuilder.ClothStyle.Tarp : clothStyle);
        return new ClothNetBuilder.ClothBuildOptions(
            Style: style,
            Pattern: netPattern,
            PinMode: clothPinMode,
            Cell: clothCell,
            Stiffness: clothStiffness,
            Slack: clothSlack,
            HoleShare: netHole,
            HoleSizeMeters: netHoleMm / 1000f,
            ScrimDensity: scrimDensity,
            RaggedEdge: raggedEdge,
            HemLip: clothHemLip,
            StrapCount: clothStraps,
            RotateRoll90: clothRotateRoll90,
            ThicknessMm: clothThicknessMm,
            PreserveOutline: true,
            Pleats: clothPleats);
    }

    /// Drapes add-on `addon` as cloth/camo net/canvas boot/rolled tarp via ClothSession live 3D simulation.
    /// Also called by the Radial Wheel and Right-Click menu.
    internal static void Drape(int addon)
    {
        if (DesignEditor.Instance is not { } editor) return;
        var opt = BuildCurrentClothOptions();
        var picked = editor.SelectedParts().Where(v => v != addon).ToList();
        ClothSession.Start(addon, opt, landsOn, picked, clothSkipHidden);
    }

    static int EstimateClothCorners(PlateStructureEditor editor)
    {
        float spanX = 1.8f, spanZ = 1.8f;
        var mesh = editor.meshEditor?.Mesh?.EditMesh;
        if (mesh != null && mesh.vertices.Count >= 2)
        {
            float minX = float.MaxValue, maxX = float.MinValue;
            float minZ = float.MaxValue, maxZ = float.MinValue;
            int count = 0;
            for (int i = 0; i < mesh.vertices.Count; i++)
            {
                var v = mesh.vertices[i];
                if (v == null || v.HasFlag(ElementFlags.Delete)) continue;
                var p = v.position;
                if (p.x < minX) minX = p.x;
                if (p.x > maxX) maxX = p.x;
                if (p.z < minZ) minZ = p.z;
                if (p.z > maxZ) maxZ = p.z;
                count++;
            }
            if (count >= 2)
            {
                spanX = Math.Max(0.15f, maxX - minX);
                spanZ = Math.Max(0.15f, maxZ - minZ);
            }
        }
        var opt = BuildCurrentClothOptions();
        var (cols, rows) = Cloth.Size(spanX, spanZ, Math.Max(0.04f, opt.Cell));
        return ClothNetBuilder.EstimateCorners(cols, rows, opt);
    }

    static void DrawPivotOriginSection(PlateStructureEditor __instance, Panel layout, DesignEditor editor, int partVuid)
    {
        var ui = Ui.Drawer(layout);
        if (ui == null) return;
        Ui.Section(layout, "Pivot / Origin");
        ui.InfoField("Move this part's gizmo pivot in-place without moving any plates or attached parts. Ctrl+Z undoes.", 2);
        ui.Button("Center Bounds", Ui.Callback(() => ApplyOrigin(editor, partVuid, AddonEdits.OriginMode.WholeShapeBounds, null)),
            new Tip("Pivot to Center Bounds", "Centers the part's pivot at the middle of its bounding box without moving the mesh."));
        ui.Button("Bottom Base", Ui.Callback(() => ApplyOrigin(editor, partVuid, AddonEdits.OriginMode.BottomBase, null)),
            new Tip("Pivot to Bottom Base", "Places the pivot at the bottom-center (min Y, centered X/Z) so the part snaps cleanly onto roofs and decks."));
        ui.Button("Selected Hinge Points", Ui.Callback(() =>
        {
            var pts = SelectedVertexIndices(__instance);
            if (pts.Count == 0) { editor.Say("Select 1 or more points in Points mode first."); return; }
            ApplyOrigin(editor, partVuid, AddonEdits.OriginMode.SelectedPointsCenter, pts);
        }), new Tip("Pivot to Selected Hinge Points", "Places the pivot at the average of your currently selected points (ideal for hatch hinges or stowage doors)."));
        ui.Button("Centerline X=0", Ui.Callback(() => ApplyOrigin(editor, partVuid, AddonEdits.OriginMode.CenterlineX0, null)),
            new Tip("Pivot to Centerline X=0", "Aligns the pivot's X coordinate to the vehicle centerline (X = 0) while centering Y and Z."));
    }

    static List<int> SelectedVertexIndices(PlateStructureEditor editor)
    {
        var indices = new List<int>();
        var mesh = editor.meshEditor?.Mesh?.EditMesh;
        if (mesh == null) return indices;
        int idx = 0;
        for (int i = 0; i < mesh.vertices.Count; i++)
        {
            var v = mesh.vertices[i];
            if (v == null || v.HasFlag(ElementFlags.Delete)) continue;
            if (v.HasFlag(ElementFlags.Selected)) indices.Add(idx);
            idx++;
        }
        return indices;
    }

    static void ApplyOrigin(DesignEditor editor, int partVuid, AddonEdits.OriginMode mode, IReadOnlyCollection<int>? selectedPoints)
    {
        if (!editor.ApplyOriginInPlace(partVuid, mode, selectedPoints, out string? error) && !string.IsNullOrEmpty(error))
            editor.Say("Pivot / Origin: " + error, 6);
    }

    /// Copies of add-ons `types` scattered over part `target` via live ScatterSession 2.0. Also used by the
    /// right-click menu and radial wheel.
    internal static void Scatter(int target, List<int> types) =>
        ScatterSession.Start(target, types, scatterCount, scatterUp);

    /// Add-on `addon`'s mirror side becomes an add-on of its own (AddonEdits.PlanRealMirror), and the game's Mirror goes
    /// off: with it on, the game mirrors any part dragged that has no mirror (PlaceOperation.ApplyDuplicateMirrorState),
    /// so dragging either side would mirror it back over the other. Also the right-click menu's.
    internal static void RealMirror(int addon)
    {
        if (DesignEditor.Instance is not { } editor) return;
        var modes = UnityEngine.Object.FindObjectOfType<DesignerFramework.UI.TransformModeSelectUI>()?.modes;
        bool mirrorOn = modes?.Symmetry == true;
        editor.RequestLiveEdit("Making the mirror side real",
            mirrorOn ? "Done: the mirror side is its own add-on. Mirror was switched off so each side moves alone."
                     : "Done: the mirror side is its own add-on. Keep Mirror off to move each side alone.",
            json => AddonEdits.PlanRealMirror(json, addon, editor.LiveShapes(json)),
            () => { if (mirrorOn && modes!.Symmetry) modes.Symmetry = false; });
    }

    /// Recorded union seam segments in local space of the joined target structure, queued for automatic
    /// edge-loop selection once the target's PlateStructureEditor is active.
    internal static (int PartVuid, List<(System.Numerics.Vector3 A, System.Numerics.Vector3 B)> Segments)? PendingUnionSeam;

    /// Matches PendingUnionSeam against the active PlateStructureEditor's EditMesh via BooleanSeamMath.MatchSeamEdges,
    /// switches to Edges mode, selects all matched seam edges, flushes the selection, and clears PendingUnionSeam.
    internal static void TrySelectPendingUnionSeam(PlateStructureEditor? editor)
    {
        if (PendingUnionSeam is not { } pending || editor == null) return;
        var part = editor.Component?.VehicleObject;
        if (part == null || (int)part.VUID != pending.PartVuid) return;
        var meshEditor = editor.meshEditor;
        var mesh = meshEditor?.Mesh?.EditMesh;
        if (meshEditor == null || mesh == null) return;

        var vertList = new List<System.Numerics.Vector3>(mesh.vertices.Count);
        var vertMap = new Dictionary<IntPtr, int>(mesh.vertices.Count);
        for (int i = 0; i < mesh.vertices.Count; i++)
        {
            var v = mesh.vertices[i];
            if (v == null || v.HasFlag(ElementFlags.Delete)) continue;
            vertMap[v.Pointer] = vertList.Count;
            var p = v.position;
            vertList.Add(new System.Numerics.Vector3(p.x, p.y, p.z));
        }

        var edgeList = new List<(int A, int B)>(mesh.edges.Count);
        var edgeRefs = new List<Edge>(mesh.edges.Count);
        for (int i = 0; i < mesh.edges.Count; i++)
        {
            var e = mesh.edges[i];
            if (e == null || e.HasFlag(ElementFlags.Delete) || e.v0 == null || e.v1 == null) continue;
            if (!vertMap.TryGetValue(e.v0.Pointer, out int a) || !vertMap.TryGetValue(e.v1.Pointer, out int b)) continue;
            edgeList.Add((a, b));
            edgeRefs.Add(e);
        }

        var matched = BooleanSeamMath.MatchSeamEdges(vertList, edgeList, pending.Segments);
        PendingUnionSeam = null;
        if (matched.Count == 0) return;

        foreach (var v in mesh.vertices) if (v != null) v.DisableFlag(ElementFlags.Selected);
        foreach (var e in mesh.edges) if (e != null) e.DisableFlag(ElementFlags.Selected);
        foreach (var f in mesh.faces) if (f != null) f.DisableFlag(ElementFlags.Selected);
        foreach (int idx in matched) edgeRefs[idx].EnableFlag(ElementFlags.Selected);
        meshEditor.SelectType = MeshEditType.Edge;
        mesh.MarkDirty(MeshDirtyFlags.All);
        meshEditor.SelectFlush();
        DesignEditor.Instance?.Say($"Union seam selected ({matched.Count} edges) — ready for Fillet or Bevel.", 6);
    }

    internal static float ClearanceMm => clearanceMm;

    internal static AddonEdits.BooleanOptions CurrentBooleanOptions(AddonEdits.BooleanMode mode) => new(
        Mode: mode,
        FillMode: rectangleBox ? Fill.Mode.Rectangle : fill,
        ClearanceMeters: clearanceMm / 1000f,
        KeepCutter: keepCutter,
        CleanSlivers: Plugin.BooleanCleanSlivers?.Value ?? true,
        SelectSeam: Plugin.BooleanSelectSeam?.Value ?? true,
        CastRadiusMeters: Math.Clamp(castBlendMm, 5f, 150f) / 1000f,
        CastSegments: Math.Clamp(castBlendSegments, 1, 4),
        CastSmooth: Math.Clamp(castBlendSmooth, 0f, 100f) / 100f,
        WeldProfile: weldProfile);

    internal static void SyncBooleanSettings(AddonEdits.BooleanOptions o)
    {
        fill = o.FillMode;
        rectangleBox = o.FillMode == Fill.Mode.Rectangle;
        clearanceMm = MathF.Round(o.ClearanceMeters * 1000f);
        keepCutter = o.KeepCutter;
        castBlendMm = MathF.Round(o.CastRadiusMeters * 1000f);
        castBlendSegments = o.CastSegments;
        castBlendSmooth = MathF.Round(o.CastSmooth * 100f);
        weldProfile = o.WeldProfile;
    }

    /// Add-on `addon` and the one other selected shape (or the one it sits on) become one shape via BooleanSession.
    internal static void Union(int addon, List<int> targets) =>
        BooleanSession.Run(addon, targets, CurrentBooleanOptions(AddonEdits.BooleanMode.Union));

    /// 1-click Join & Cast Blend via BooleanSession (with live <2 ms post-weld popup tuning).
    internal static void CastBlendUnion(int addon, List<int> targets) =>
        BooleanSession.Run(addon, targets, CurrentBooleanOptions(AddonEdits.BooleanMode.CastWeld));

    /// Slices the target shape in two along the add-on via BooleanSession (in-place Ctrl+Z!).
    internal static void Slice(int addon, List<int> targets) =>
        BooleanSession.Run(addon, targets, CurrentBooleanOptions(AddonEdits.BooleanMode.Slice));

    /// Cuts add-on `addon`'s shape from `targets` via BooleanSession (Through-Hole, Recess, or Keep Overlap).
    internal static void Cut(int addon, List<int> targets, bool pocket, bool keepInside = false)
    {
        var mode = keepInside ? AddonEdits.BooleanMode.KeepOverlap
            : pocket ? AddonEdits.BooleanMode.Recess
            : AddonEdits.BooleanMode.ThroughHole;
        BooleanSession.Run(addon, targets, CurrentBooleanOptions(mode));
    }

    /// Compact helper strip for non-structure part panels (CannonEditor, TurretRingEditor) offering
    /// 1-click fitted recess/hole cutting and fitted cutter box spawning.
    internal static void DrawFittedCutterStrip(VehicleObject? part, Panel layout) => Ui.Inspector("Fitted cutter", layout, () =>
    {
        var editor = DesignEditor.Instance;
        var ui = Ui.Drawer(layout);
        if (editor == null || ui == null || part == null) return;
        int vuid = (int)part.VUID;
        Ui.Section(layout, "Opening cutter");
        ui.InfoField("Creates a plate-aligned cutter box fitted to this part (clamping long gun barrels) to cut a clean opening.", 2);
        ui.Button("Cut Recess / Hole for This Part...", Ui.Callback(() => SpawnFittedCutterForPart(vuid, launchBooleanRecess: true)),
            new Tip("Cut Recess / Hole for This Part", "Spawns a fitted cutter aligned to the host armour plate and immediately opens the live BOOLEAN Recess popup."));
        ui.Button("Spawn Fitted Cutter Box", Ui.Callback(() => SpawnFittedCutterForPart(vuid, launchBooleanRecess: false)),
            new Tip("Spawn Fitted Cutter Box", "Spawns a fitted cutter add-on aligned to the host armour plate without cutting yet."));
    });

    /// 1-click fitted cutter box for any non-hull part (Mantlet, Cannon, Hatch, Vision Port, Cupola, Add-on, Stowage):
    /// resolves host armour plate via TransformOrientation.TryResolveHostPlateForPart, samples the part's world mesh
    /// vertices (gun-barrel slab clamping via PartCutterBoxMath.ComputeFittedBox), spawns the closed box add-on in place,
    /// and optionally launches BooleanSession in Recess mode immediately!
    internal static void SpawnFittedCutterForPart(int partVuid, bool launchBooleanRecess)
    {
        var editor = DesignEditor.Instance;
        if (editor == null || !editor.IsReady || editor.IsBusy || editor.CaptureBlocked()) return;

        VehicleObject? part = null;
        VehicleObject? hostObj = null;
        foreach (var o in editor.AllParts())
            if ((int)o.VUID == partVuid) { part = o; break; }
        if (part == null) { editor.Say("Select a part first.", 4); return; }
        if (part.GetComponent<VehicleTransform>()?.Parent == null)
        {
            editor.Say("Select an attached part (mantlet, hatch, cupola, or add-on), not the root hull.", 5);
            return;
        }

        if (!TransformOrientation.TryResolveHostPlateForPart(partVuid, out var platePtW, out var plateNormW, out float plateThickMm, out int hostPartVuid)
            || hostPartVuid < 0 || hostPartVuid == partVuid)
        {
            editor.Say("Could not find a host armour plate behind this part.", 5);
            return;
        }

        foreach (var o in editor.AllParts())
            if ((int)o.VUID == hostPartVuid) { hostObj = o; break; }
        if (hostObj == null) { editor.Say("Host structure part not found.", 5); return; }

        // Sample world-space vertices from the selected part's MeshFilters & SkinnedMeshRenderers.
        var worldPts = new List<System.Numerics.Vector3>();
        foreach (var mf in part.GetComponentsInChildren<UnityEngine.MeshFilter>())
        {
            if (mf == null || mf.sharedMesh == null) continue;
            if (mf.GetComponentInParent<VehicleObject>()?.Pointer != part.Pointer) continue;
            var mesh = mf.sharedMesh;
            try
            {
                if (mesh.isReadable)
                {
                    var vs = mesh.vertices;
                    int step = Math.Max(1, vs.Length / 256);
                    for (int i = 0; i < vs.Length; i += step)
                    {
                        var w = mf.transform.TransformPoint(vs[i]);
                        worldPts.Add(new(w.x, w.y, w.z));
                    }
                    continue;
                }
            }
            catch { }
            var b = mesh.bounds;
            for (int i = 0; i < 8; i++)
            {
                var w = mf.transform.TransformPoint(new UnityEngine.Vector3(
                    (i & 1) != 0 ? b.max.x : b.min.x,
                    (i & 2) != 0 ? b.max.y : b.min.y,
                    (i & 4) != 0 ? b.max.z : b.min.z));
                worldPts.Add(new(w.x, w.y, w.z));
            }
        }
        foreach (var smr in part.GetComponentsInChildren<UnityEngine.SkinnedMeshRenderer>())
        {
            if (smr == null) continue;
            if (smr.GetComponentInParent<VehicleObject>()?.Pointer != part.Pointer) continue;
            var b = smr.bounds;
            for (int i = 0; i < 8; i++)
            {
                worldPts.Add(new(
                    (i & 1) != 0 ? b.max.x : b.min.x,
                    (i & 2) != 0 ? b.max.y : b.min.y,
                    (i & 4) != 0 ? b.max.z : b.min.z));
            }
        }
        if (worldPts.Count < 4)
        {
            var p = part.transform.position;
            const float r = 0.15f;
            for (int i = 0; i < 8; i++)
                worldPts.Add(new(p.x + ((i & 1) != 0 ? r : -r), p.y + ((i & 2) != 0 ? r : -r), p.z + ((i & 4) != 0 ? r : -r)));
        }

        var upHint = hostObj.transform.up;
        var spec = PartCutterBoxMath.ComputeFittedBox(
            worldPts,
            new System.Numerics.Vector3(platePtW.x, platePtW.y, platePtW.z),
            new System.Numerics.Vector3(plateNormW.x, plateNormW.y, plateNormW.z),
            new System.Numerics.Vector3(upHint.x, upHint.y, upHint.z),
            clearanceMeters: 0.005f,
            recessDepthMeters: 0.15f,
            exteriorOvershootMeters: 0.025f,
            barrelSlabFrontMeters: 0.06f,
            plateThicknessMm: Math.Clamp(plateThickMm, 5f, 200f));

        // Convert world coordinates directly into host structure's local space (where the new add-on sits at identity).
        var hostWorldToLocal = hostObj.transform.worldToLocalMatrix;
        // Row-vector System.Numerics.Matrix4x4 from Unity column-vector Matrix4x4 (transpose).
        var w2l = new System.Numerics.Matrix4x4(
            hostWorldToLocal.m00, hostWorldToLocal.m10, hostWorldToLocal.m20, hostWorldToLocal.m30,
            hostWorldToLocal.m01, hostWorldToLocal.m11, hostWorldToLocal.m21, hostWorldToLocal.m31,
            hostWorldToLocal.m02, hostWorldToLocal.m12, hostWorldToLocal.m22, hostWorldToLocal.m32,
            hostWorldToLocal.m03, hostWorldToLocal.m13, hostWorldToLocal.m23, hostWorldToLocal.m33);

        var boxMeshData = PartCutterBoxMath.BuildClosedBoxMeshData(spec, w2l);
        var rawV = boxMeshData["mesh"]!["vertices"]!.AsArray().Select(MeshCut.F).ToArray();
        var localVerts = Enumerable.Range(0, rawV.Length / 3)
            .Select(i => new System.Numerics.Vector3(rawV[3 * i], rawV[3 * i + 1], rawV[3 * i + 2])).ToList();
        var faces = boxMeshData["mesh"]!["faces"]!.AsArray()
            .Select(f => f!["v"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray()).ToList();

        int thickMm = Math.Clamp((int)MathF.Round(spec.PlateThicknessMm), 5, 200);
        if (!editor.CreateCustomAddonInPlace(
                "Spawn fitted cutter box",
                launchBooleanRecess ? "" : "Spawned fitted cutter box.",
                hostPartVuid,
                localVerts,
                faces,
                thickMm,
                smoothAngle: 35f,
                out int newCutterVuid,
                out string? error))
        {
            editor.Say("Fitted cutter: " + (error ?? "could not create cutter add-on."), 6);
            return;
        }

        if (launchBooleanRecess)
        {
            var opts = CurrentBooleanOptions(AddonEdits.BooleanMode.Recess) with { KeepCutter = false };
            BooleanSession.Run(newCutterVuid, new List<int> { hostPartVuid }, opts);
        }
    }

    static bool keepCutter;
    static bool rectangleBox;
    static Fill.Mode fill = Fill.Mode.Auto;
    static float clearanceMm;
    static BooleanSeamMath.CastWeldProfile weldProfile = BooleanSeamMath.CastWeldProfile.CastFillet;
    static readonly string[] WeldProfileNames = { "Cast Fillet", "Chamfer", "Weld Bead" };
    static float castBlendMm = 25f;
    static int castBlendSegments = 2;
    static float castBlendSmooth = 50f;
    static float clothCell = 0.1f, clothStiffness = 0.15f, netHole = 0.6f, netHoleMm = 60;
    static bool clothNet;
    static ClothNetBuilder.ClothStyle clothStyle = ClothNetBuilder.ClothStyle.Tarp;
    static ClothNetBuilder.NetPattern netPattern = ClothNetBuilder.NetPattern.BarracudaScrim;
    static ClothNetBuilder.ClothPinMode clothPinMode = ClothNetBuilder.ClothPinMode.FreeDrop;
    static float clothSlack = 1.0f, scrimDensity = 0.55f, raggedEdge = 0.35f;
    static bool clothHemLip, clothRotateRoll90, clothSkipHidden = true;
    static int clothStraps = 2, clothThicknessMm = 1, clothPleats = 4;
    static readonly string[] ClothStyleNames = { "Tarp", "Camo Net", "Canvas Boot", "Rolled Tarp" };
    static readonly string[] NetPatternNames = { "Barracuda Scrim", "Diamond", "Square" };
    static readonly string[] PinModeNames = { "Free Drop", "Selected Anchors", "Front Edge", "4 Corners" };
    static AddonEdits.LandsOn landsOn;
    static readonly string[] LandsOnNames = { "everything", "only the selected parts", "all but the selected parts" };
    static int scatterCount = 40;
    static bool scatterUp = true;
}
