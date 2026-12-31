using HarmonyLib;
using Sprocket.PlateMesh;
using Sprocket.PlateMesh.Operations;
using Sprocket.Transformations;
using UnityEngine;

namespace SprocketQoL;

/// Rotation snap angle: with a step set (Mesh tools, or the config file), turns snap to it instead of the game's own
/// step: 7.5° makes a 48-sided circle, 5° a 72-sided one. Only while the game's rotation snap is on (its key still
/// switches snapping off). The game rounds each turn to the transform's `snap` in both rotate functions (points in a
/// hand-made structure, and whole parts), and sets `snap` again every frame before them, so it's swapped just before.
/// The same two calls give the turn's angle for the readout by the mouse (Mod Options "Rotation angle"): the transform's
/// `inputValue.x` in degrees, the value TransformModes.ApplyRotate reads first, rounded to the step as the game rounds it.
[HarmonyPatch]
public static class RotationSnap
{
    static float? gameStep; // the game's own step, as first seen (logged)
    static float angle, shownAt = -1; // the turn's angle, and when a rotate call last said so

    [HarmonyPrefix, HarmonyPatch(typeof(MeshTransformation), nameof(MeshTransformation.ApplyRotation))]
    static void Points(Transformation op) => Ui.Guard("Rotation snap", () => Use(op));

    [HarmonyPrefix, HarmonyPatch(typeof(TransformModes), nameof(TransformModes.ApplyRotate))]
    static void Parts(Transformation op) => Ui.Guard("Rotation snap", () => Use(op));

    static void Use(Transformation op)
    {
        if (op == null) return;
        float step = Plugin.RotationSnap?.Value ?? 0;
        if (op.snap > 0 && step > 0) // snapping on, and QoL's step wanted instead of the game's
        {
            if (gameStep == null)
            {
                gameStep = op.snap;
                Plugin.ModLog.LogInfo($"Rotation snap: the game's step is {op.snap:0.###}°, turning in steps of {step:0.###}° instead");
            }
            op.snap = step;
        }
        float raw = op.inputValue.x;
        angle = op.snap > 0 ? MathF.Round(raw / op.snap) * op.snap : raw;
        shownAt = Time.unscaledTime;
    }

    static GUIStyle? style;

    /// From DesignEditor.OnGUI: the angle beside the mouse while a turn is under way (the rotate calls come every frame).
    internal static void DrawAngle()
    {
        if (Event.current?.type != EventType.Repaint || Time.unscaledTime - shownAt > 0.2f || !(Plugin.RotationAngle?.Value ?? true)
            || UnityEngine.InputSystem.Mouse.current is not { } mouse) return;
        style ??= new GUIStyle(GUI.skin.label) { fontSize = 13, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, normal = { textColor = SprocketGlTheme.Ink } };
        float snap = Plugin.RotationSnap?.Value ?? 0f;
        string text = snap > 0f ? $"{angle:0.##}° (Snap {snap:0.##}°)" : $"{angle:0.##}°";
        float width = Math.Max(78f, text.Length * 8.2f + 18f);
        var p = mouse.position.ReadValue();
        var box = new Rect(p.x + 18f, Screen.height - p.y + 14f, width, 24f);
        if (SprocketGlTheme.EnsureMaterial())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(box, SprocketGlTheme.Back);
                    SprocketGlTheme.DrawQuad(new Rect(box.x + 1f, box.y + 1f, box.width - 2f, 2f), SprocketGlTheme.Amber);
                    SprocketGlTheme.DrawRectOutline(box, SprocketGlTheme.Edge);
                }
            }
            finally { GL.PopMatrix(); }
        }
        SprocketGlTheme.WithCleanGuiColor(() => GUI.Label(box, text, style));
    }
}

/// With Mirror on, Merge (M) merges the mirrored points too: the game's merge leaves the other side alone (so the
/// sides stop matching and Mirror quietly stops pairing them). After the game merges the selected points, their
/// mirror images are selected and the same merge runs again, inside the same edit (Ctrl+Z undoes both); the merged
/// point is then put exactly opposite the first, and the selection put back as the game left it.
[HarmonyPatch]
public static class MirrorMerge
{
    static bool again; // inside the second, mirrored merge
    static (List<Vertex> Images, List<Vertex> Chosen)? pending;

    [HarmonyPrefix, HarmonyPatch(typeof(MergeOp), "ExecuteInternal")]
    static void Before(EditMesh mesh) => Ui.Guard("Mirror merge", () =>
    {
        pending = null;
        if (again || !(Plugin.MirrorMerge?.Value ?? true) || Hotkeys.Current is not { } editor || !editor.meshEditor.Symmetry) return;
        // Another mesh than the one being edited, unless it's the copy a hover outline runs the merge on.
        if (editor.meshEditor.Mesh?.EditMesh?.Pointer != mesh.Pointer && !MeshTools.Outlining) return;
        var v = new MeshTools.View(mesh);
        var chosen = v.SelectedPoints.ToList();
        if (chosen.Count < 2) return;
        var twins = MeshPlans.Twins(v.Pos, chosen, MeshTools.Tolerance);
        if (chosen.Any(p => !twins.ContainsKey(p)))
        {
            Note($"Mirror merge: {chosen.Count(p => !twins.ContainsKey(p))} of the points have no mirror image, so only this side merges (Fix mirror first)");
            return;
        }
        var images = chosen.Select(p => twins[p]).Distinct().ToList();
        if (images.Any(chosen.Contains)) return; // the selection is its own mirror image (points across the middle)
        pending = (images.Select(i => v.Verts[i]).ToList(), chosen.Select(i => v.Verts[i]).ToList());
    });

    [HarmonyPostfix, HarmonyPatch(typeof(MergeOp), "ExecuteInternal")]
    static void After(MergeOp __instance, EditMesh mesh) => Ui.Guard("Mirror merge", () =>
    {
        if (again || pending is not { } p) return;
        pending = null;
        var alive = Alive(mesh);
        var kept = p.Chosen.Where(x => alive.Contains(x.Pointer)).ToList();
        if (kept.Count != 1 || p.Images.Any(x => !alive.Contains(x.Pointer)))
        {
            Note($"Mirror merge: the game's merge left {kept.Count} of the points; the other side is left alone");
            return;
        }
        var at = kept[0].position;
        var selected = Selection.Save(mesh);
        Selection.Only(mesh, p.Images);
        again = true;
        try { AccessTools.Method(typeof(MergeOp), "ExecuteInternal").Invoke(__instance, new object[] { mesh }); }
        finally { again = false; selected.Restore(mesh); mesh.MarkDirty(MeshDirtyFlags.All); }
        alive = Alive(mesh);
        var image = p.Images.Where(x => alive.Contains(x.Pointer)).ToList();
        // Exactly opposite, so Mirror pairs the two merged points.
        if (image.Count == 1) image[0].position = new Vector3(-at.x, at.y, at.z);
        Note(image.Count == 1 ? $"Mirror merge: the {p.Images.Count} mirrored points merged too, at ({-at.x:0.####}, {at.y:0.####}, {at.z:0.####})"
                                               : $"Mirror merge: the game's merge of the mirrored points left {image.Count} of them");
    });

    /// Logged, except while a hover outline runs a merge or split on a copy (every hover would log it again).
    internal static void Note(string text) { if (!MeshTools.Outlining) Plugin.ModLog.LogInfo(text); }

    static HashSet<IntPtr> Alive(EditMesh mesh)
    {
        var alive = new HashSet<IntPtr>();
        var vertices = mesh.vertices;
        for (int i = 0; i < vertices.Count; i++) alive.Add(vertices[i].Pointer);
        return alive;
    }

    /// The mesh's selection: each element's Selected flag, the ordered list and the counts.
    internal sealed class Selection
    {
        readonly List<Element> flagged = new(), listed = new();
        readonly HashSet<IntPtr> selectedLoops = new();

        public static Selection Save(EditMesh mesh)
        {
            var s = new Selection();
            foreach (var e in All(mesh)) if (e.HasFlag(ElementFlags.Selected)) s.flagged.Add(e);
            var loops = mesh.loops;
            for (int i = 0; i < loops.Count; i++) if ((loops[i].flags & LoopFlags.Selected) != 0) s.selectedLoops.Add(loops[i].Pointer);
            var list = mesh.selection;
            for (int i = 0; i < list.Count; i++) s.listed.Add(list[i]);
            return s;
        }

        /// Nothing selected but these points.
        public static void Only(EditMesh mesh, List<Vertex> points)
        {
            foreach (var e in All(mesh)) e.DisableFlag(ElementFlags.Selected);
            var loops = mesh.loops;
            for (int i = 0; i < loops.Count; i++) loops[i].flags &= ~LoopFlags.Selected;
            mesh.selection.Clear();
            foreach (var v in points) { v.EnableFlag(ElementFlags.Selected); mesh.selection.Add(v); }
            mesh.selectedVertexCount = (ushort)points.Count;
            mesh.selectedEdgeCount = mesh.selectedFaceCount = mesh.selectedLoopCount = 0;
        }

        public void Restore(EditMesh mesh)
        {
            foreach (var e in All(mesh)) e.DisableFlag(ElementFlags.Selected);
            var alive = All(mesh).Select(e => e.Pointer).ToHashSet();
            foreach (var e in flagged) if (alive.Contains(e.Pointer)) e.EnableFlag(ElementFlags.Selected);
            mesh.selection.Clear();
            foreach (var e in listed) if (alive.Contains(e.Pointer)) mesh.selection.Add(e);
            // Removed elements no longer contribute to selection counters.
            static ushort Count<T>(Il2CppSystem.Collections.Generic.List<T> items) where T : Element
            {
                int count = 0;
                for (int i = 0; i < items.Count; i++) if (items[i].HasFlag(ElementFlags.Selected)) count++;
                return (ushort)Math.Min(count, ushort.MaxValue);
            }
            mesh.selectedVertexCount = Count(mesh.vertices);
            mesh.selectedEdgeCount = Count(mesh.edges);
            mesh.selectedFaceCount = Count(mesh.faces);
            int loopCount = 0;
            var loops = mesh.loops;
            for (int i = 0; i < loops.Count; i++)
            {
                if (selectedLoops.Contains(loops[i].Pointer)) { loops[i].flags |= LoopFlags.Selected; loopCount++; }
                else loops[i].flags &= ~LoopFlags.Selected;
            }
            mesh.selectedLoopCount = (ushort)Math.Min(loopCount, ushort.MaxValue);
        }

        static IEnumerable<Element> All(EditMesh mesh)
        {
            var vertices = mesh.vertices;
            for (int i = 0; i < vertices.Count; i++) yield return vertices[i];
            var edges = mesh.edges;
            for (int i = 0; i < edges.Count; i++) yield return edges[i];
            var faces = mesh.faces;
            for (int i = 0; i < faces.Count; i++) yield return faces[i];
        }
    }
}

/// With Mirror on, Split (the game's edge cut) cuts the other side too: the game turns Mirror off for it. After the
/// game splits from the selected edge, the same split runs from that edge's mirror image, inside the same edit (Ctrl+Z
/// undoes both), and the selection is put back as the game left it. A cut whose ring crosses the middle has already
/// split the mirror edge itself, so it's left as it is.
[HarmonyPatch]
public static class MirrorSplit
{
    static bool again; // inside the second, mirrored split
    static (Vertex A, Vertex B, int Edges)? pending; // the mirror edge's ends, and the edge count before the split

    [HarmonyPrefix, HarmonyPatch(typeof(SplitOp), "ExecuteInternal")]
    static void Before(EditMesh mesh) => Ui.Guard("Mirror split", () =>
    {
        pending = null;
        if (again || !(Plugin.MirrorSplit?.Value ?? true) || Hotkeys.Current is not { } editor || !editor.meshEditor.Symmetry) return;
        // Another mesh than the one being edited, unless it's the copy a hover outline runs the split on.
        if (editor.meshEditor.Mesh?.EditMesh?.Pointer != mesh.Pointer && !MeshTools.Outlining) return;
        var v = new MeshTools.View(mesh);
        if (v.SelectedEdges.Count != 1) return; // the game splits from exactly one edge
        var (a, b) = v.SelectedEdges[0];
        var twins = MeshPlans.Twins(v.Pos, new[] { a, b }, MeshTools.Tolerance);
        if (!twins.TryGetValue(a, out int ia) || !twins.TryGetValue(b, out int ib) || Between(mesh, v.Verts[ia], v.Verts[ib]) == null)
        {
            MirrorMerge.Note("Mirror split: the edge has no mirror image, so only this side splits (Fix mirror first)");
            return;
        }
        // An edge on or across the middle is its own image: one cut does both sides.
        if (FaceMerge.Key(ia, ib) != FaceMerge.Key(a, b)) pending = (v.Verts[ia], v.Verts[ib], mesh.edges.Count);
    });

    [HarmonyPostfix, HarmonyPatch(typeof(SplitOp), "ExecuteInternal")]
    static void After(SplitOp __instance, EditMesh mesh) => Ui.Guard("Mirror split", () =>
    {
        if (again || pending is not { } p) return;
        pending = null;
        // The game refused (nothing added), or its cut ran through the mirror edge too.
        if (mesh.edges.Count == p.Edges || Between(mesh, p.A, p.B) is not { } image) return;
        var selected = MirrorMerge.Selection.Save(mesh);
        MirrorMerge.Selection.Only(mesh, new List<Vertex> { p.A, p.B });
        image.EnableFlag(ElementFlags.Selected);
        mesh.selection.Add(image);
        mesh.selectedEdgeCount = 1;
        int before = mesh.edges.Count;
        again = true;
        try { AccessTools.Method(typeof(SplitOp), "ExecuteInternal").Invoke(__instance, new object[] { mesh }); }
        finally { again = false; selected.Restore(mesh); mesh.MarkDirty(MeshDirtyFlags.All); }
        MirrorMerge.Note(mesh.edges.Count > before ? "Mirror split: the mirrored edge split too" : "Mirror split: the game didn't split the mirrored edge");
    });

    static Edge? Between(EditMesh mesh, Vertex a, Vertex b)
    {
        var edges = mesh.edges;
        for (int i = 0; i < edges.Count; i++)
        {
            IntPtr v0 = edges[i].v0.Pointer, v1 = edges[i].v1.Pointer;
            if (v0 == a.Pointer && v1 == b.Pointer || v0 == b.Pointer && v1 == a.Pointer) return edges[i];
        }
        return null;
    }
}
