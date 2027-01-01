using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Sprocket.MeshEditing;
using Sprocket.PartImporting;
using Sprocket.PlateMesh;
using Sprocket.PlateMesh.Operations;
using Sprocket.PlateMesh.Rivets;
using Sprocket.Transformations;
using Sprocket.UI;
using Sprocket.Vehicles.PartImporting;
using Sprocket.Vehicles.PlateStructures.Design;
using UnityEngine;
using UnityEngine.InputSystem;
using Num = System.Numerics.Vector3;

namespace SprocketQoL;

/// Blender-style mesh tools for hand-made structures (MeshPlans does the maths): Flatten (P), Loop cut (T), Inset (I),
/// Bevel (V), Smooth Edge, Fillet, Select linked flat faces (U) and Proportional editing (O); plus a 0.5 mm grid, relative snap and an orthographic view
/// (Numpad 5). Each tool runs as one of the game's own mesh edits, so Ctrl+Z undoes it, and follows the editor's Mirror.
[HarmonyPatch]
public static partial class MeshTools
{
    // ---------- running a tool as one of the game's mesh edits ----------

    // The game's Delete operation, given nothing to delete, carries a tool so it gets the game's undo and mesh rebuild.
    // Only these instances run a tool; every other Delete runs as normal.
    static readonly Dictionary<IntPtr, (DeleteOp Op, string Name, Func<EditMesh, (bool Done, string Message)> Apply, MeshTopologyEditOp Topology, EditMesh Original)> ours = new();
    static readonly Dictionary<IntPtr, IntPtr> carriedTools = new();
    static PlateStructureEditOperations? notify;

    [HarmonyPrefix, HarmonyPatch(typeof(DeleteOp), "ExecuteInternal")]
    static bool Intercept(DeleteOp __instance, EditMesh mesh)
    {
        if (!ours.TryGetValue(__instance.Pointer, out var tool)) return true;
        try
        {
            var (done, message) = tool.Apply(mesh);
            if (CloneProblem(mesh) is string problem) throw new InvalidOperationException(problem);
            Plugin.ModLog.LogInfo($"{tool.Name}: {message}");
            if (!done) notify?.NotifyError($"{tool.Name}: {message}");
        }
        catch (Exception ex)
        {
            // IL2CPP's Harmony trampoline logs and swallows managed exceptions, so
            // throwing does not abort this transaction. Reattach the untouched original
            // explicitly, and make redo point to that valid mesh instead of this candidate.
            tool.Topology.final = tool.Original;
            tool.Topology.Revert(tool.Topology.context);
            tool.Original.MarkDirty(MeshDirtyFlags.All);
            Plugin.ModLog.LogError($"{tool.Name}: edit cancelled; original mesh restored. {ex}");
            notify?.NotifyError(tool.Name + ": edit cancelled; the original shape was restored");
        }
        return false;
    }

    /// True (and says so) while the shape mustn't be changed or selected from code: a QoL window, a capture, an edit or
    /// one of the game's operations (a drag) under way.
    internal static bool Busy(PlateStructureEditor editor, string name)
    {
        if (EditorModal.BlocksInput) return true;
        var designer = DesignEditor.Instance;
        if (!DrawingSheet.Capturing && !PhotoShot.Capturing && designer?.IsBusy != true && designer?.Core?.Editor?.OperationInProgress != true) return false;
        editor.operations.NotifyError(name + ": finish the current edit or capture first");
        return true;
    }

    // The game's Execute(op, options, group) gained (onExecuted, mode) on the experimental branch (2026-11), and the old form
    // is gone there. A direct call binds to the build QoL was compiled against and is missing on the other: 1.11.1, built on
    // experimental, turned Flatten, Inset, Bevel and Smooth Edge off on stable. So it's found when first used.
    static System.Reflection.MethodInfo? executeEdit;
    static readonly Type[] executeStart = { typeof(MeshEditOp), typeof(StructureEditOperationOptions), typeof(int) };

    /// The game's Execute(op, no options, group), with the experimental branch's added arguments at their defaults.
    internal static StructureEdit? ExecuteEdit(PlateStructureEditOperations ops, MeshEditOp op, int group)
    {
        const string execute = nameof(PlateStructureEditOperations.Execute);
        executeEdit ??= typeof(PlateStructureEditOperations).GetMethod(execute, executeStart)
            ?? NativeHookAbi.LongerForm(typeof(PlateStructureEditOperations).GetMethods(), execute, executeStart)
            ?? throw new MissingMethodException("PlateStructureEditOperations.Execute(MeshEditOp, options, group)");
        var take = executeEdit.GetParameters();
        var args = new object?[take.Length];
        args[0] = op;
        args[1] = StructureEditOperationOptions.None;
        args[2] = group;
        for (int i = 3; i < take.Length; i++) args[i] = take[i].ParameterType.IsValueType ? Activator.CreateInstance(take[i].ParameterType) : null; // no callback, mode 0
        return (StructureEdit?)executeEdit.Invoke(ops, System.Reflection.BindingFlags.DoNotWrapExceptions, null, args, null);
    }

    internal static void Run(PlateStructureEditor editor, string name, Func<EditMesh, (bool, string)> apply) => Ui.Guard(name, () =>
    {
        if (dryRun) { Outline(editor, apply); return; }
        if (Busy(editor, name)) return;
        var designer = DesignEditor.Instance;
        var currentMesh = editor.meshEditor?.Mesh?.EditMesh;
        if (currentMesh == null) return;
        // Corners whose thickening points at an edge that's gone would break the game's copy of the shape: fixed first,
        // and put back as they were unless the tool goes through (Ctrl+Z goes back to the fixed shape then).
        var stale = new List<(Loop Loop, Edge Edge, ThickenMode Mode)>();
        RepairThickening(currentMesh, stale);
        void PutBack()
        {
            foreach (var (loop, edge, mode) in stale) { loop.thickenEdge = edge; loop.thickenMode = mode; }
            if (stale.Count > 0) currentMesh.MarkDirty(MeshDirtyFlags.All);
        }
        if (CloneProblem(currentMesh) is string problem)
        {
            PutBack();
            editor.operations.NotifyError(name + ": " + problem);
            Plugin.ModLog.LogError(name + ": " + problem);
            return;
        }
        var op = new DeleteOp(DeleteType.None) { Name = name };
        var topology = editor.meshEditor!.CreateTopoOp(op);
        ours[op.Pointer] = (op, name, apply, topology, currentMesh);
        var ops = notify = editor.operations;
        bool retained = false;
        try
        {
            var carried = ExecuteEdit(ops, topology, ops.GetNewGroupID());
            if (carried?.operation is { } historyOp)
            {
                carriedTools[historyOp.Pointer] = op.Pointer;
                retained = true;
                if (stale.Count > 0)
                {
                    Plugin.ModLog.LogInfo($"{name}: {stale.Count} corners' thickening pointed at an edge that's gone; set to Auto");
                    designer?.Say($"{name}: also set {stale.Count} corners to Auto thickening (their edge was gone).", 8);
                }
            }
            else { ours.Remove(op.Pointer); PutBack(); }
            editor.meshEditor.SelectFlush();
        }
        catch
        {
            topology.final = currentMesh;
            topology.Revert(topology.context);
            PutBack();
            currentMesh.MarkDirty(MeshDirtyFlags.All);
            if (!retained) ours.Remove(op.Pointer);
            throw;
        }
        finally { notify = null; }
    });

    // Keep tool callbacks for redo only as long as their native undo operation lives.
    // ReleaseInternal is invoked when the game discards/clears an operation's history.
    [HarmonyPrefix, HarmonyPatch(typeof(Operations.Operation), nameof(Operations.Operation.ReleaseInternal))]
    static void ReleaseTool(Operations.Operation __instance) => Ui.Guard("Mesh tool history", () =>
    {
        if (carriedTools.Remove(__instance.Pointer, out var tool)) ours.Remove(tool);
        ReleaseTransformHistory(__instance.Pointer, restore: false);
    });

    [HarmonyPrefix, HarmonyPatch(typeof(Operations.Operation), nameof(Operations.Operation.CancelInternal))]
    static void CancelTransformHistory(Operations.Operation __instance) => Ui.Guard("Proportional editing history",
        () => ReleaseTransformHistory(__instance.Pointer, restore: true));

    /// The mesh as indices: every face's corners (in its own turning), point positions, and what's selected.
    internal sealed class View
    {
        public readonly List<Vertex> Verts = new();
        public readonly List<Num> Pos = new();
        public readonly List<Face> Faces = new();
        public readonly List<int[]> Corners = new();
        public readonly HashSet<int> SelectedFaces = new(), SelectedPoints = new();
        public readonly List<(int A, int B)> SelectedEdges = new();
        public readonly HashSet<(int, int)> Loose = new();
        readonly Dictionary<IntPtr, int> index = new();

        public int Id(Vertex v)
        {
            if (!index.TryGetValue(v.Pointer, out int i)) { index[v.Pointer] = i = Verts.Count; Verts.Add(v); Pos.Add(HoleQuality.ToNum(v.position)); }
            return i;
        }

        public View(EditMesh mesh)
        {
            var faces = mesh.faces;
            for (int i = 0; i < faces.Count; i++)
            {
                Faces.Add(faces[i]);
                Corners.Add(HoleQuality.Corners(faces[i], Id));
                if (faces[i].HasFlag(ElementFlags.Selected)) SelectedFaces.Add(i);
            }
            var vertices = mesh.vertices;
            for (int i = 0; i < vertices.Count; i++) if (vertices[i].HasFlag(ElementFlags.Selected)) SelectedPoints.Add(Id(vertices[i]));
            var edges = mesh.edges;
            for (int i = 0; i < edges.Count; i++)
            {
                int a = Id(edges[i].v0), b = Id(edges[i].v1);
                if (edges[i].HasFlag(ElementFlags.Selected)) SelectedEdges.Add((a, b));
                if (edges[i].loop == null) Loose.Add(FaceMerge.Key(a, b));
            }
        }

        /// The corner of face `f` at point `v`, or null.
        public Loop? CornerIn(int f, int v)
        {
            int k = Array.IndexOf(Corners[f], v);
            if (k < 0) return null;
            var l = Faces[f].firstLoop;
            for (int i = 0; i < k; i++) l = l.next;
            return l;
        }
    }

    internal static float Tolerance => MeshTransformation.MirrorMaxDistance > 0 ? MeshTransformation.MirrorMaxDistance : 0.0003f;

    /// With Mirror on, the mirrored twins of these edges (both ends must have a twin, and a face must use the edge).
    static List<(int, int)> WithTwins(View v, List<(int A, int B)> edges, bool mirror)
    {
        if (!mirror) return edges;
        var twins = MeshPlans.Twins(v.Pos, edges.SelectMany(e => new[] { e.A, e.B }).Distinct(), Tolerance);
        var used = v.Corners.SelectMany(c => c.Select((p, k) => FaceMerge.Key(p, c[(k + 1) % c.Length]))).ToHashSet();
        return edges.Concat(edges.Where(e => twins.ContainsKey(e.A) && twins.ContainsKey(e.B) && used.Contains(FaceMerge.Key(twins[e.A], twins[e.B])))
                                 .Select(e => (twins[e.A], twins[e.B]))).Distinct().ToList();
    }

    internal static HashSet<int> WithTwins(View v, HashSet<int> faces, bool mirror)
    {
        if (mirror) faces.UnionWith(FaceMerge.Mirrored(v.Pos, v.Corners, faces.ToList(), Tolerance));
        return faces;
    }

    /// Takes out the plan's faces and puts in its new ones, with the game's own mesh calls. Old corners keep their face's
    /// thickness and thickening; new points blend from the corners they come from. Edges and points nothing uses go.
    internal static (bool, string) Apply(EditMesh mesh, View view, MeshPlans.Rebuild plan, string did, bool gaps = true, bool preserveBevelEdges = false, ISet<(int,int)>? roundedEdges = null, Action<List<(Face Face,int Source)>>? afterApply = null, float rivetReach = 0.05f, bool hardOuterSeams = false)
    {
        if (plan.Why != null) return (false, plan.Why);
        if (MeshPlans.Check(view.Pos, view.Corners, plan, gaps) is string broken) return (false, "not done: " + broken);
        if (MeshPlans.CreationLimit(mesh.vertices.Count, mesh.edges.Count, mesh.faces.Count, mesh.loops.Count,
                view.Corners, view.Loose, plan) is string oversized)
            return (false, "not done: " + oversized);
        var edgeSources = preserveBevelEdges ? BevelEdges.Sources(view.Pos, view.Corners, plan, roundedEdges) : null;
        var smoothing = roundedEdges == null ? null : BevelEdges.Smoothing(view.Pos, view.Corners, plan, roundedEdges, mesh.smoothAngleThreshold, hardOuterSeams);
        // Keep the authored state before creating any topology. The prototype's temporary
        // tessellation/check flags must not spread into the new chamfer or its neighbouring sides.
        const ElementFlags edgeSettings = ElementFlags.Selected | ElementFlags.Sharp | ElementFlags.AlternatePlateConnection;
        var oldEdges = new Dictionary<(int, int), (Edge Edge, ElementFlags Settings)>();
        if (preserveBevelEdges)
            foreach (var edge in mesh.edges)
            {
                var key = FaceMerge.Key(view.Id(edge.v0), view.Id(edge.v1));
                var settings = edge.flags & edgeSettings;
                // Raising the threshold for new curves must not soften an existing edge
                // that was hard solely because of the structure's old angle setting.
                if (smoothing?.OriginalHardEdges.Contains(key) == true)
                {
                    settings |= ElementFlags.Sharp;
                    edge.EnableFlag(ElementFlags.Sharp);
                }
                oldEdges[key] = (edge, settings);
            }
        if (smoothing != null) mesh.smoothAngleThreshold = smoothing.AngleDegrees;
        int old = view.Pos.Count;
        var verts = new List<Vertex>(view.Verts);
        var ids = new Dictionary<IntPtr, int>();
        for (int i = 0; i < verts.Count; i++) ids[verts[i].Pointer] = i;
        foreach (var p in plan.Points)
        {
            // CreateVertex copies its prototype's position, so place the new point after creating it.
            var at = new Vector3(p.P.X, p.P.Y, p.P.Z);
            var v = mesh.CreateVertex(verts[p.Blend[0].V], at);
            v.position = at;
            ids[v.Pointer] = verts.Count;
            verts.Add(v);
        }
        var removed = plan.Remove.ToHashSet();
        var removedFacePtrToIndex = new Dictionary<IntPtr, int>(removed.Count);
        foreach (int f in removed) removedFacePtrToIndex[view.Faces[f].Pointer] = f;
        var anyCorner = new Dictionary<int, Loop>();
        foreach (int f in plan.Remove.Concat(Enumerable.Range(0, view.Faces.Count)))
            foreach (int v in view.Corners[f]) if (!anyCorner.ContainsKey(v)) anyCorner[v] = view.CornerIn(f, v)!;
        Loop Corner(int f, int v) => view.CornerIn(f, v) ?? (anyCorner.TryGetValue(v, out var any) ? any : view.Faces[f].firstLoop);
        float Thickness(int f, int v)
        {
            if (v < old) return Corner(f, v).thickness;
            var blend = plan.Points[v - old].Blend;
            float total = blend.Sum(b => b.W);
            return total > 0 ? blend.Sum(b => b.W * Thickness(f, b.V)) / total : Corner(f, blend.Length > 0 ? blend[0].V : (old > 0 ? 0 : 0)).thickness;
        }
        Loop From(int f, int v) => Corner(f, v < old ? v : plan.Points[v - old].Blend[0].V);

        // Edges and points still in use afterwards: everything the kept and new faces touch, and loose edges.
        var keptEdges = new HashSet<(int, int)>(view.Loose);
        var keptPoints = view.Loose.SelectMany(e => new[] { e.Item1, e.Item2 }).ToHashSet();
        foreach (var c in Enumerable.Range(0, view.Faces.Count).Where(f => !removed.Contains(f)).Select(f => view.Corners[f]).Concat(plan.Add.Select(a => a.Corners)))
            for (int k = 0; k < c.Length; k++) { keptEdges.Add(FaceMerge.Key(c[k], c[(k + 1) % c.Length])); keptPoints.Add(c[k]); }

        var rivets = new RivetKeeper(mesh, removed.Select(f => view.Faces[f]));
        var made = new List<(Face Face, int Source)>();
        foreach (var nf in plan.Add)
        {
            var source = view.Faces[nf.Source];
            var vs = nf.Corners.Select(i => verts[i]).ToArray();
            var es = new Edge[vs.Length];
            for (int k = 0; k < vs.Length; k++)
            {
                var a = vs[k];
                var b = vs[(k + 1) % vs.Length];
                if (Edge.GetConnectingEdge(a, b) is { } existing) { es[k] = existing; continue; }
                if (edgeSources != null)
                {
                    var key = FaceMerge.Key(nf.Corners[k], nf.Corners[(k + 1) % vs.Length]);
                    bool inherited = edgeSources.TryGetValue(key, out var from) && oldEdges.ContainsKey(from);
                    var prototype = inherited ? oldEdges[from] : default;
                    es[k] = mesh.CreateEdge(a, b, inherited ? prototype.Edge : null);
                    es[k].flags = inherited ? prototype.Settings : ElementFlags.None;
                }
                else
                {
                    es[k] = mesh.CreateEdge(a, b, source.firstLoop.edge);
                    es[k].DisableFlag(ElementFlags.Sharp);
                }
            }
            var created = mesh.CreateFace(new Il2CppReferenceArray<Vertex>(vs), new Il2CppReferenceArray<Edge>(es), source,
                new Il2CppStructArray<ushort>(nf.Corners.Select(i => (ushort)Math.Round(Thickness(nf.Source, i))).ToArray()));
            if (created == null) throw new InvalidOperationException("a replacement face could not be created cleanly");
            // If EditMesh.CreateFace returned an existing face that was scheduled for deletion (same vertex set),
            // keep that face alive instead of letting FinishDelete destroy it out from under `made`!
            if (removedFacePtrToIndex.TryGetValue(created.Pointer, out int reusedFaceIdx))
            {
                removed.Remove(reusedFaceIdx);
                removedFacePtrToIndex.Remove(created.Pointer);
            }
            made.Add((created, nf.Source));
        }
        foreach (int f in removed)
        {
            var l = view.Faces[f].firstLoop;
            for (int k = 0; k < view.Faces[f].vertexCount; k++, l = l.next)
                if (!keptEdges.Contains(FaceMerge.Key(ids[l.vertex.Pointer], ids[l.next.vertex.Pointer]))) l.edge.EnableFlag(ElementFlags.Delete);
            view.Faces[f].EnableFlag(ElementFlags.Delete);
            foreach (int v in view.Corners[f]) if (!keptPoints.Contains(v)) verts[v].EnableFlag(ElementFlags.Delete);
        }
        foreach (var (face, source) in made)
        {
            var l = face.firstLoop;
            for (int k = 0; k < face.vertexCount; k++, l = l.next)
            {
                var from = From(source, ids[l.vertex.Pointer]);
                CopyThickening(l, from);
                // Horizontal on a face too small for a normal divides by zero in the game and crashes Play: straight in there.
                if (l.thickenMode == ThickenMode.Horizontal && TooSmallForNormal(face)) l.thickenMode = ThickenMode.AlongFaceNormal;
            }
        }
        if (smoothing != null)
            foreach (var edge in mesh.edges)
            {
                var key = FaceMerge.Key(ids[edge.v0.Pointer], ids[edge.v1.Pointer]);
                if (smoothing.HardEdges.Contains(key)) edge.EnableFlag(ElementFlags.Sharp);
                else if (smoothing.SmoothEdges.Contains(key))
                {
                    bool authoredHard = edgeSources != null && edgeSources.TryGetValue(key, out var source)
                        && oldEdges.TryGetValue(source, out var saved) && (saved.Settings & ElementFlags.Sharp) != 0
                        && roundedEdges?.Contains(source) != true;
                    if (!authoredHard) edge.DisableFlag(ElementFlags.Sharp);
                }
            }
        var (kept, lost) = rivets.Place(made.Select(m => m.Face), reach: rivetReach);
        FinishDelete(mesh);
        afterApply?.Invoke(made);
        var problems = made.Select(m =>
        {
            if (m.Face == null || m.Face.HasFlag(ElementFlags.Delete) || m.Face.firstLoop == null)
                return "face was deleted or unlinked during rebuild";
            return HoleQuality.Problem(m.Face);
        }).Where(p => p != null).Distinct().ToList();
        return (true, $"{did}: {removed.Count} faces became {made.Count}, {plan.Points.Count} new points" +
                      (rivets.Count == 0 ? "" : $", rivets {kept} kept" + (lost > 0 ? $" {lost} lost" : "")) +
                      (problems.Count == 0 ? ", mesh checks OK" : ", MESH CHECK FAILED: " + string.Join("; ", problems)));
    }

    /// Rivets on faces a tool replaces: the game drops a face's rivets with it, so where each sits is noted before the
    /// faces change, and once the new faces are made each goes onto the one it lies on (or the nearest, within `reach`:
    /// a bevel cuts a corner away). Its line links, type and flags stay. Placed before the old faces are deleted.
    internal sealed class RivetKeeper
    {
        readonly RivetMap? map;
        readonly RivetMeshLayer? layer;
        readonly List<(RivetNode Node, Num At, RivetFlags Flags, byte Profile)> moving = new();

        public RivetKeeper(EditMesh mesh, IEnumerable<Face> leaving)
        {
            var layers = mesh.layers;
            for (int i = 0; i < layers.Count && layer == null; i++) layer = layers[i]?.TryCast<RivetMeshLayer>();
            map = layer?.Map;
            if (map == null) return;
            var gone = leaving.Select(f => f.Pointer).ToHashSet();
            var nodes = map.Nodes;
            int count = nodes.Cast<Il2CppSystem.Collections.Generic.IReadOnlyCollection<RivetNode>>().Count;
            for (int i = 0; i < count; i++)
                if (nodes[i] is { face: { } f } n && gone.Contains(f.Pointer))
                    moving.Add((n, HoleQuality.ToNum(RivetMap.GetCartesianCoordinates(f, n.coord, n.faceOffset)), n.flags, n.profile));
        }

        public int Count => moving.Count;

        /// Puts the noted rivets on `made`; how many found a face and how many didn't (those go with the old faces).
        public (int Moved, int Lost) Place(IEnumerable<Face> made, float reach)
        {
            if (map == null || moving.Count == 0) return (0, 0);
            var faces = made.Where(f => f != null).Select(f => (Face: f, Corners: HoleQuality.Corners(f))).ToList();
            var still = new HashSet<IntPtr>();
            var nodes = map.Nodes;
            int count = nodes.Cast<Il2CppSystem.Collections.Generic.IReadOnlyCollection<RivetNode>>().Count;
            for (int i = 0; i < count; i++) if (nodes[i] != null) still.Add(nodes[i].Pointer);
            int moved = 0, lost = 0;
            foreach (var (node, at, flags, profile) in moving)
            {
                var best = faces.Select(f => (f.Face, Near: MeshPlans.Closest(f.Corners, at))).OrderBy(x => x.Near.Distance).FirstOrDefault();
                if (best.Face == null || best.Near.Distance > reach) { lost++; continue; }
                var p = new Vector3(best.Near.Point.X, best.Near.Point.Y, best.Near.Point.Z);
                RivetMap.GetBarycentricCoordinatesOnFace(best.Face, p, out var coord, out sbyte offset);
                if (still.Contains(node.Pointer)) map.SetPosition(node, best.Face, coord, offset);
                else map.Create(best.Face, coord, offset, flags, profile); // the game had dropped it already: a new one in its place
                moved++;
            }
            layer?.MarkModified();
            return (moved, lost);
        }
    }

    internal static bool TooSmallForNormal(Face face)
    {
        var l = face.firstLoop;
        return MeshPlans.ZeroNormal(HoleQuality.ToNum(l.vertex.position), HoleQuality.ToNum(l.next.vertex.position), HoleQuality.ToNum(l.next.next.vertex.position));
    }

    /// Copy authored corner settings; a new point cannot use its source point's edge.
    internal static void CopyThickening(Loop destination, Loop source)
    {
        destination.thickenMode = source.thickenMode;
        var edge = source.thickenEdge;
        destination.thickenEdge = edge != null && !edge.HasFlag(ElementFlags.Delete) &&
            (edge.v0.Pointer == destination.vertex.Pointer || edge.v1.Pointer == destination.vertex.Pointer) ? edge : null;
        if (destination.thickenEdge == null && destination.thickenMode == ThickenMode.AlongEdgeManual)
            destination.thickenMode = ThickenMode.AlongEdgeAuto;
    }

    /// DeleteMarked only compacts the lists. Native deletion also unlinks disk/radial
    /// cycles, so auto thickening cannot rediscover edges that no longer belong to the mesh.
    internal static int FinishDelete(EditMesh mesh)
    {
        var faces = Enumerable.Range(0, mesh.faces.Count).Select(i => mesh.faces[i]).Where(f => f.HasFlag(ElementFlags.Delete)).ToList();
        var edges = Enumerable.Range(0, mesh.edges.Count).Select(i => mesh.edges[i]).Where(e => e.HasFlag(ElementFlags.Delete)).ToList();
        var vertices = Enumerable.Range(0, mesh.vertices.Count).Select(i => mesh.vertices[i]).Where(v => v.HasFlag(ElementFlags.Delete)).ToList();
        var deletedEdges = edges.Select(e => e.Pointer).ToHashSet();
        var deletedVertices = vertices.Select(v => v.Pointer).ToHashSet();
        foreach (var edge in mesh.edges)
            if (!deletedEdges.Contains(edge.Pointer) && (deletedVertices.Contains(edge.v0.Pointer) || deletedVertices.Contains(edge.v1.Pointer)))
                throw new InvalidOperationException("a removed point is still used by a surviving edge");
        // The native helpers return early for already marked elements. Clear only the
        // planned marks first, then let the helpers perform and mark their own deletion.
        foreach (var face in faces) face.DisableFlag(ElementFlags.Delete);
        foreach (var edge in edges) edge.DisableFlag(ElementFlags.Delete);
        foreach (var vertex in vertices) vertex.DisableFlag(ElementFlags.Delete);
        foreach (var face in faces) Delete.DeleteFace(mesh, face);
        foreach (var edge in edges) Delete.DeleteEdge(mesh, edge);
        foreach (var vertex in vertices) Delete.DeleteVertex(mesh, vertex);
        int repointed = RepairThickening(mesh);
        mesh.DeleteMarked();
        repointed += RepairThickening(mesh);
        mesh.MarkDirty(MeshDirtyFlags.All);
        if (CloneProblem(mesh) is string problem) throw new InvalidOperationException(problem);
        return repointed;
    }

    /// Validate pointer membership rather than just an edge's recycled numeric index. `was`: each corner changed, as it was.
    internal static int RepairThickening(EditMesh mesh, List<(Loop Loop, Edge Edge, ThickenMode Mode)>? was = null)
    {
        var edges = Enumerable.Range(0, mesh.edges.Count).Select(i => mesh.edges[i]).Where(e => !e.HasFlag(ElementFlags.Delete)).Select(e => e.Pointer).ToHashSet();
        int repointed = 0;
        foreach (var face in mesh.faces)
        {
            if (face.HasFlag(ElementFlags.Delete)) continue;
            var l = face.firstLoop;
            for (int k = 0; k < face.vertexCount && l != null; k++, l = l.next)
                if (l.thickenEdge is { } edge && (!edges.Contains(edge.Pointer) || l.vertex == null ||
                    edge.v0 == null || edge.v1 == null || !edge.ContainsVertex(l.vertex)))
                {
                    was?.Add((l, edge, l.thickenMode));
                    l.thickenEdge = null;
                    if (l.thickenMode == ThickenMode.AlongEdgeManual) l.thickenMode = ThickenMode.AlongEdgeAuto;
                    repointed++;
                }
        }
        if (repointed > 0) mesh.MarkDirty(MeshDirtyFlags.All);
        return repointed;
    }

    /// Native Clone assumes triangles/quads and every referenced element is in these
    /// lists. Face.Validate alone cannot detect a deleted edge lingering in a disk cycle.
    internal static string? CloneProblem(EditMesh mesh)
    {
        var vertices = Enumerable.Range(0, mesh.vertices.Count).Select(i => mesh.vertices[i].Pointer).ToHashSet();
        var edges = Enumerable.Range(0, mesh.edges.Count).Select(i => mesh.edges[i].Pointer).ToHashSet();
        var faces = Enumerable.Range(0, mesh.faces.Count).Select(i => mesh.faces[i].Pointer).ToHashSet();
        var loops = Enumerable.Range(0, mesh.loops.Count).Select(i => mesh.loops[i].Pointer).ToHashSet();
        if (vertices.Count != mesh.vertices.Count || edges.Count != mesh.edges.Count || faces.Count != mesh.faces.Count || loops.Count != mesh.loops.Count)
            return "the mesh contains duplicate element references";
        if (vertices.Count > ushort.MaxValue || edges.Count > ushort.MaxValue || faces.Count > ushort.MaxValue || loops.Count > ushort.MaxValue)
            return "the mesh exceeds the game's element limit";
        foreach (var edge in mesh.edges)
        {
            if (edge.v0 == null || edge.v1 == null || !vertices.Contains(edge.v0.Pointer) || !vertices.Contains(edge.v1.Pointer))
                return "an edge references a point no longer in the mesh";
            foreach (var vertex in new[] { edge.v0, edge.v1 })
            {
                var next = edge.GetNextDiskEdge(vertex);
                var prev = edge.GetPreviousDiskEdge(vertex);
                if (next == null || prev == null || !edges.Contains(next.Pointer) || !edges.Contains(prev.Pointer) ||
                    !next.ContainsVertex(vertex) || !prev.ContainsVertex(vertex) ||
                    next.GetPreviousDiskEdge(vertex)?.Pointer != edge.Pointer || prev.GetNextDiskEdge(vertex)?.Pointer != edge.Pointer)
                    return "an edge is not correctly linked to its points";
            }
            if (edge.loop != null && (!loops.Contains(edge.loop.Pointer) || edge.loop.edge?.Pointer != edge.Pointer))
                return "an edge references a corner no longer in the mesh";
        }
        foreach (var vertex in mesh.vertices)
            if (vertex.firstEdge != null && (!edges.Contains(vertex.firstEdge.Pointer) || !vertex.firstEdge.ContainsVertex(vertex)))
                return "a point references an edge no longer in the mesh";
        var usedLoops = new HashSet<IntPtr>();
        foreach (var face in mesh.faces)
        {
            if (face.vertexCount is < 3 or > 4) return "the game requires every face to have three or four corners";
            var first = face.firstLoop;
            var loop = first;
            for (int k = 0; k < face.vertexCount; k++, loop = loop!.next)
            {
                if (loop == null || !loops.Contains(loop.Pointer) || !usedLoops.Add(loop.Pointer) || loop.face?.Pointer != face.Pointer ||
                    loop.vertex == null || !vertices.Contains(loop.vertex.Pointer) || loop.edge == null || !edges.Contains(loop.edge.Pointer))
                    return "a face references a missing or shared corner, point or edge";
                if (loop.next == null || loop.prev == null || loop.next.prev?.Pointer != loop.Pointer || loop.prev.next?.Pointer != loop.Pointer ||
                    loop.next.vertex == null || !loop.edge.ContainsVertices(loop.vertex, loop.next.vertex))
                    return "a face's corners are not correctly linked";
                if (loop.radialNext == null || loop.radialPrev == null || !loops.Contains(loop.radialNext.Pointer) || !loops.Contains(loop.radialPrev.Pointer) ||
                    loop.radialNext.edge?.Pointer != loop.edge.Pointer || loop.radialPrev.edge?.Pointer != loop.edge.Pointer ||
                    loop.radialNext.radialPrev?.Pointer != loop.Pointer || loop.radialPrev.radialNext?.Pointer != loop.Pointer)
                    return "a corner is not correctly linked to its edge";
                if (loop.thickenEdge != null && (!edges.Contains(loop.thickenEdge.Pointer) || !loop.thickenEdge.ContainsVertex(loop.vertex)))
                    return "a corner's thickening edge no longer belongs to its point";
            }
            if (loop?.Pointer != first?.Pointer) return "a face's corner cycle does not close";
        }
        return usedLoops.SetEquals(loops) ? null : "the mesh contains corners outside its faces";
    }

    // ---------- the tools ----------

    internal static MeshPlans.FlattenMode flattenMode;
    internal static readonly string[] FlattenNames = { "Mode: best-fit plane", "Mode: level (same height)", "Mode: sideways (same X)", "Mode: lengthways (same Z)" };
    internal static float insetMm = 50, bevelMm = 30;
    internal static int bevelSegments = 1;
    internal static float edgeProfilePct = 50f;
    internal static bool edgeClampOverlap = true;
    internal static float sharpCreaseDeg = 30f;
    internal static int edgeRoundingMode = 0; // 0 = Chamfer / Bevel, 1 = Smooth Bevel, 2 = True Fillet
    internal static bool LastRoundingClamped { get; private set; }
    internal static float LastRoundingAppliedMm { get; private set; }
    static readonly List<IntPtr> lastRoundedFaces = new();
    static IntPtr lastRoundedMeshPtr;
    internal static bool HasLastRoundedFaces => lastRoundedFaces.Count > 0;
    internal static float flatAngle = 5;
    static float radiusMm = 500;
    internal static float smoothMm = 30, filletRadiusMm = 30;
    internal static int smoothSegments = 4, filletSegments = 4, splitSections = 2;
    internal static bool filletAutoControls = true;
    internal static float filletControlMm = 1;
    internal static bool splitOtherDirection;
    static IntPtr lastSplitMesh;
    static List<Num[]> lastSplitFaces = new();
    static bool proportional, halfGrid;
    static float lastRadiusSeen = 500f;
    static float proportionalRingUntil;
    static bool proportionalTransforming;

    internal static bool ProportionalOn
    {
        get => proportional;
        set => proportional = value;
    }
    internal static float ProportionalRadiusMm
    {
        get => radiusMm;
        set
        {
            float clamped = Math.Clamp(value, 10f, 5000f);
            if (MathF.Abs(clamped - radiusMm) > 1e-3f) proportionalRingUntil = Time.unscaledTime + 1.5f;
            radiusMm = clamped;
            lastRadiusSeen = clamped;
        }
    }
    internal static PrecisionGeometry.FalloffShape ProportionalFalloff
    {
        get => proportionalFalloff;
        set => proportionalFalloff = value;
    }
    internal static bool HalfGridOn
    {
        get => halfGrid;
        set => halfGrid = value;
    }
    internal static void RestoreHalfGridNow() => RestoreHalfGrid();
    internal static bool HasFlashlight => flashlight != null;
    internal static bool ShadowsOff => shadowsOff;
    internal static bool OrthoOn => ortho;
    internal static float OrthoZoom
    {
        get => orthoZoom;
        set => orthoZoom = value;
    }
    internal static int OrthoBackdrop
    {
        get => backdrop;
        set => backdrop = Math.Clamp(value, 0, BackdropNames.Length - 1);
    }
    internal static void CycleFlattenMode() => flattenMode = (MeshPlans.FlattenMode)(((int)flattenMode + 1) % FlattenNames.Length);
    internal static void CycleMirrorKeep() => mirrorKeep = (MeshPlans.MirrorKeep)(((int)mirrorKeep + 1) % KeepNames.Length);

    static void Flatten(PlateStructureEditor e)
    {
        bool mirror = e.meshEditor.Symmetry, ok = false;
        var mode = flattenMode;
        Run(e, "Flatten", mesh =>
        {
            var res = ApplyFlattenToMesh(mesh, mirror, mode);
            ok = res.Done;
            return res;
        });
        if (!dryRun && ok && ToolDragAssist.WantPopup && !ToolDragAssist.IsCommitting && !ToolDragAssist.IsAdjusting)
            ToolDragAssist.OpenPopup(e, ToolId.Flatten);
    }

    static (bool Done, string Message) ApplyFlattenToMesh(EditMesh mesh, bool mirror, MeshPlans.FlattenMode mode)
    {
        var v = new View(mesh);
        var points = new HashSet<int>(v.SelectedPoints);
        foreach (int f in v.SelectedFaces) points.UnionWith(v.Corners[f]);
        if (mirror && mode == MeshPlans.FlattenMode.Sideways)
        {
            // Both sides selected: each side gets one x (the other side's is its mirror), not one x for both.
            var pairs = MeshPlans.Twins(v.Pos, points, Tolerance);
            points.ExceptWith(points.Where(p => v.Pos[p].X < 0 && pairs.TryGetValue(p, out int t) && t != p && points.Contains(t)).ToList());
        }
        Num? normal = v.SelectedFaces.Count > 0 ? v.SelectedFaces.Aggregate(Num.Zero, (s, f) => s + HoleRing.Normal(v.Corners[f].Select(p => v.Pos[p]).ToList())) : null;
        var moved = MeshPlans.Flatten(v.Pos, points, mode, normal);
        if (moved.Count == 0) return (false, "select three or more points (two to level them)");
        if (mirror)
            foreach (var (p, twin) in MeshPlans.Twins(v.Pos, points, Tolerance))
                if (!points.Contains(twin)) moved[twin] = new Num(-moved[p].X, moved[p].Y, moved[p].Z);
        if (MeshPlans.Folds(v.Pos, v.Corners, moved) is string folds) return (false, "not done: " + folds);
        foreach (var (p, at) in moved) v.Verts[p].position = new Vector3(at.X, at.Y, at.Z);
        mesh.MarkDirty(MeshDirtyFlags.All);
        return (true, $"flattened {moved.Count} points");
    }

    static void LoopCut(PlateStructureEditor e)
    {
        if (e.meshEditor.SelectType != MeshEditType.Edge) { e.operations.NotifyError("Loop cut: switch to Edges and select an edge"); return; }
        if (!dryRun && ToolDragAssist.WantDrag && !ToolDragAssist.CommitDirect && !ToolDragAssist.IsCommitting && !ToolDragAssist.IsAdjusting)
        {
            if (e.meshEditor.Mesh?.EditMesh is { } m && new View(m).SelectedEdges.Count == 0)
            { e.operations.NotifyError("Loop cut: select an edge first"); return; }
            ToolDragAssist.StartDrag(e, ToolId.LoopCut);
            return;
        }
        bool mirror = e.meshEditor.Symmetry;
        // One cut, as in Blender: the new loop is selected and the game's edge slide starts on it (Sprocket 0.2.57 and later)
        // when Interactive tool drag is off (Legacy mode), without forcing a redundant second click after live drag.
        bool slide = !dryRun && !ToolDragAssist.IsCommitting && !ToolDragAssist.IsAdjusting
            && loopCuts == 1 && (Plugin.SlideAfterCut?.Value ?? true) && SlideAssist.Available, cut = false, ok = false;
        Run(e, "Loop cut", mesh =>
        {
            var v = new View(mesh);
            if (v.SelectedEdges.Count == 0) return (false, "select an edge first");
            var before = slide ? SlideAssist.Points(mesh) : null;
            var done = Apply(mesh, v, PrecisionGeometry.LoopCuts(v.Pos, v.Corners, WithTwins(v, v.SelectedEdges, mirror), loopCuts, loopOffset / 100), "loop cut");
            ok = done.Item1;
            if (ok && before != null) cut = SlideAssist.SelectNewLoop(mesh, before, mirror);
            return done;
        });
        if (cut) SlideAssist.SlideSoon(e);
        else if (!dryRun && ok && ToolDragAssist.WantPopup && !ToolDragAssist.IsCommitting && !ToolDragAssist.IsAdjusting)
            ToolDragAssist.OpenPopup(e, ToolId.LoopCut);
    }

    static void Inset(PlateStructureEditor e)
    {
        if (!dryRun && ToolDragAssist.WantDrag && !ToolDragAssist.CommitDirect && !ToolDragAssist.IsCommitting && !ToolDragAssist.IsAdjusting)
        {
            if (e.meshEditor.Mesh?.EditMesh is { } m && new View(m).SelectedFaces.Count == 0)
            { e.operations.NotifyError("Inset: select faces first"); return; }
            ToolDragAssist.StartDrag(e, ToolId.Inset);
            return;
        }
        bool mirror = e.meshEditor.Symmetry, ok = false;
        float width = insetMm / 1000;
        Run(e, "Inset", mesh =>
        {
            var v = new View(mesh);
            var res = Apply(mesh, v, MeshPlans.Inset(v.Pos, v.Corners, WithTwins(v, new HashSet<int>(v.SelectedFaces), mirror), width), "inset");
            ok = res.Item1;
            return res;
        });
        if (!dryRun && ok && ToolDragAssist.WantPopup && !ToolDragAssist.IsCommitting && !ToolDragAssist.IsAdjusting)
            ToolDragAssist.OpenPopup(e, ToolId.Inset);
    }

    internal static float extrudeMm = 100;

    /// Extrude along normal (a Discord request: Blender's E on faces): the selected faces move out by a set distance
    /// along their own normal, with side faces to where they were. The moved faces stay selected, ready to move on.
    internal static void Extrude(PlateStructureEditor e)
    {
        if (e.meshEditor.SelectType != MeshEditType.Face) { e.operations.NotifyError("Extrude along normal: switch to Faces and select faces"); return; }
        if (!dryRun && ToolDragAssist.WantDrag && !ToolDragAssist.CommitDirect && !ToolDragAssist.IsCommitting && !ToolDragAssist.IsAdjusting)
        {
            if (e.meshEditor.Mesh?.EditMesh is { } m && new View(m).SelectedFaces.Count == 0)
            { e.operations.NotifyError("Extrude along normal: select faces first"); return; }
            ToolDragAssist.StartDrag(e, ToolId.Extrude);
            return;
        }
        bool mirror = e.meshEditor.Symmetry, ok = false;
        float distance = extrudeMm / 1000;
        Run(e, "Extrude along normal", mesh =>
        {
            var v = new View(mesh);
            var scope = WithTwins(v, new HashSet<int>(v.SelectedFaces), mirror);
            var normals = scope.ToDictionary(f => f, f => Unit(HoleRing.Normal(v.Corners[f].Select(p => v.Pos[p]).ToList())));
            var res = Apply(mesh, v, MeshPlans.Extrude(v.Pos, v.Corners, scope, distance), "extrude",
                afterApply: made =>
                {
                    // Only the moved faces stay selected (not the side walls or the points they left).
                    foreach (var (face, _) in made) Select(face, false);
                    foreach (var (face, source) in made)
                        if (Num.Dot(Unit(HoleRing.Normal(HoleQuality.Corners(face).ToList())), normals[source]) > 0.5f) Select(face, true);
                });
            ok = res.Item1;
            return res;
        });
        if (!dryRun && ok && ToolDragAssist.WantPopup && !ToolDragAssist.IsCommitting && !ToolDragAssist.IsAdjusting)
            ToolDragAssist.OpenPopup(e, ToolId.Extrude);
    }

    static Num Unit(Num n) => n.LengthSquared() > 0 ? Num.Normalize(n) : Num.Zero;

    static void Select(Face face, bool on)
    {
        if (on) face.EnableFlag(ElementFlags.Selected); else face.DisableFlag(ElementFlags.Selected);
        var l = face.firstLoop;
        for (int k = 0; k < face.vertexCount; k++, l = l.next)
        {
            if (on) { l.vertex.EnableFlag(ElementFlags.Selected); l.edge.EnableFlag(ElementFlags.Selected); }
            else { l.vertex.DisableFlag(ElementFlags.Selected); l.edge.DisableFlag(ElementFlags.Selected); }
        }
    }

    /// Pure-C# edge rounding planner (zero EditMesh dependency) used by ApplyToolToMesh AND ToolDragAssist
    /// for < 0.2 ms live drag and popup scrub wireframe previews.
    internal static MeshPlans.Rebuild PlanEdgeRoundingPure(
        ToolId tool,
        IReadOnlyList<Num> pos,
        IReadOnlyList<int[]> corners,
        IReadOnlyList<(int A, int B)> selectedEdges,
        bool mirror,
        out bool clamped,
        out float appliedMm)
    {
        clamped = false;
        appliedMm = 0f;
        if (selectedEdges == null || selectedEdges.Count == 0)
            return MeshPlans.Rebuild.Fail("select edges first");

        IEnumerable<(int A, int B)> expanded = selectedEdges;
        if (mirror)
        {
            var twins = MeshPlans.Twins(pos, selectedEdges.SelectMany(e => new[] { e.A, e.B }).Distinct(), Tolerance);
            var used = corners.SelectMany(c => c.Select((p, k) => FaceMerge.Key(p, c[(k + 1) % c.Length]))).ToHashSet();
            expanded = selectedEdges.Concat(selectedEdges
                .Where(e => twins.ContainsKey(e.A) && twins.ContainsKey(e.B) && used.Contains(FaceMerge.Key(twins[e.A], twins[e.B])))
                .Select(e => (twins[e.A], twins[e.B]))).Distinct();
        }
        var edges = expanded.Select(ed => FaceMerge.Key(ed.A, ed.B)).ToHashSet();
        if (edges.Count == 0)
            return MeshPlans.Rebuild.Fail("select edges first");

        float profile = Math.Clamp(edgeProfilePct / 100f, 0f, 1f);
        switch (tool)
        {
            case ToolId.Bevel:
            {
                int segs = Math.Clamp(bevelSegments, 1, 16);
                var plan = MeshPlans.BevelWithInfo(pos, corners, edges, bevelMm / 1000f, segs, profile, edgeClampOverlap, out float w, out clamped);
                appliedMm = w * 1000f;
                return plan;
            }
            case ToolId.SmoothEdge:
            {
                int segs = Math.Clamp(smoothSegments, 2, 16);
                var plan = MeshPlans.BevelWithInfo(pos, corners, edges, smoothMm / 1000f, segs, profile, edgeClampOverlap, out float w, out clamped);
                appliedMm = w * 1000f;
                return plan;
            }
            case ToolId.Fillet:
            {
                int segs = Math.Clamp(filletSegments, 2, 16);
                float ctrl = filletAutoControls ? filletControlMm / 1000f : 0f;
                var plan = EdgeFillet.RoundWithInfo(pos, corners, edges, filletRadiusMm / 1000f, segs, ctrl, edgeClampOverlap, out float r, out clamped);
                appliedMm = r * 1000f;
                if (plan.Why != null && plan.Why.Contains("flat faces", StringComparison.OrdinalIgnoreCase))
                {
                    plan = MeshPlans.BevelWithInfo(pos, corners, edges, filletRadiusMm / 1000f, segs, 0.5f, edgeClampOverlap, out float fw, out clamped);
                    appliedMm = fw * 1000f;
                }
                return plan;
            }
            default:
                return MeshPlans.Rebuild.Fail("unsupported rounding tool");
        }
    }

    static (bool Done, string Message) ApplyEdgeRoundingToMesh(ToolId tool, EditMesh mesh, View v, bool mirror)
    {
        if (v.SelectedEdges.Count == 0) return (false, "select edges first");
        var edges = WithTwins(v, v.SelectedEdges, mirror).Select(ed => FaceMerge.Key(ed.Item1, ed.Item2)).ToHashSet();
        var plan = PlanEdgeRoundingPure(tool, v.Pos, v.Corners, v.SelectedEdges, mirror, out bool clamped, out float appliedMm);
        if (!dryRun)
        {
            LastRoundingClamped = clamped;
            LastRoundingAppliedMm = appliedMm;
        }
        ISet<(int, int)>? roundedEdges = (tool != ToolId.Bevel || bevelSegments >= 2) ? edges : null;
        bool hardOuterSeams = tool != ToolId.Fillet && edgeProfilePct < 35f;
        string did = tool switch
        {
            ToolId.Bevel => bevelSegments >= 2 ? "bevel" : "chamfer",
            ToolId.SmoothEdge => "smooth edge",
            ToolId.Fillet => filletAutoControls ? "fillet with control edges" : "fillet",
            _ => "round edges",
        };
        if (clamped) did += $" (clamped to {appliedMm:0.#} mm)";
        var origCount = v.Pos.Count;
        return Apply(mesh, v, plan, did, preserveBevelEdges: true, roundedEdges: roundedEdges, hardOuterSeams: hardOuterSeams,
            afterApply: dryRun ? null : made =>
            {
                lastRoundedFaces.Clear();
                lastRoundedMeshPtr = mesh.Pointer;
                var removedSet = plan.Remove.ToHashSet();
                for (int i = 0; i < made.Count; i++)
                {
                    var (face, _) = made[i];
                    if (face == null || face.HasFlag(ElementFlags.Delete)) continue;
                    // Strip faces are the newly created faces whose corners are all new points (index >= origCount) or newly beveled quads/tris.
                    if (i < plan.Add.Count && plan.Add[i].Corners.All(c => c >= origCount))
                        lastRoundedFaces.Add(face.Pointer);
                }
                if (lastRoundedFaces.Count == 0)
                {
                    for (int i = 0; i < made.Count; i++)
                    {
                        var (face, src) = made[i];
                        if (face != null && !face.HasFlag(ElementFlags.Delete) && removedSet.Contains(src))
                            lastRoundedFaces.Add(face.Pointer);
                    }
                }
            });
    }

    internal static void SelectSharpCreases(PlateStructureEditor e, float minAngleDeg) => Ui.Guard("Select sharp edges", () =>
    {
        if (Busy(e, "Select sharp edges") || e.meshEditor?.Mesh?.EditMesh is not { } mesh) return;
        bool mirror = e.meshEditor.Symmetry;
        var v = new View(mesh);
        float cosMax = MathF.Cos(Math.Clamp(minAngleDeg, 1f, 179f) * (MathF.PI / 180f));

        var faceNormals = new Num[v.Corners.Count];
        for (int f = 0; f < v.Corners.Count; f++)
            faceNormals[f] = Unit(HoleRing.Normal(v.Corners[f].Select(p => v.Pos[p]).ToList()));

        var edgeFaces = new Dictionary<(int, int), List<int>>();
        for (int f = 0; f < v.Corners.Count; f++)
        {
            var c = v.Corners[f];
            for (int k = 0; k < c.Length; k++)
            {
                var key = FaceMerge.Key(c[k], c[(k + 1) % c.Length]);
                (edgeFaces.TryGetValue(key, out var list) ? list : edgeFaces[key] = new List<int>(2)).Add(f);
            }
        }

        HashSet<(int, int)>? scopeEdges = null;
        if (v.SelectedFaces.Count > 0)
        {
            scopeEdges = new HashSet<(int, int)>();
            foreach (int f in WithTwins(v, new HashSet<int>(v.SelectedFaces), mirror))
            {
                var c = v.Corners[f];
                for (int k = 0; k < c.Length; k++) scopeEdges.Add(FaceMerge.Key(c[k], c[(k + 1) % c.Length]));
            }
        }
        else if (v.SelectedEdges.Count > 0)
        {
            scopeEdges = WithTwins(v, v.SelectedEdges, mirror).Select(ed => FaceMerge.Key(ed.Item1, ed.Item2)).ToHashSet();
        }

        var sharp = new HashSet<(int, int)>();
        foreach (var (key, fs) in edgeFaces)
        {
            if (fs.Count != 2) continue;
            if (scopeEdges != null && !scopeEdges.Contains(key)) continue;
            Num n0 = faceNormals[fs[0]], n1 = faceNormals[fs[1]];
            if (n0.LengthSquared() < 0.5f || n1.LengthSquared() < 0.5f) continue;
            if (Num.Dot(n0, n1) <= cosMax) sharp.Add(key);
        }

        if (mirror && sharp.Count > 0)
        {
            foreach (var tw in WithTwins(v, sharp.ToList(), true))
                sharp.Add(FaceMerge.Key(tw.Item1, tw.Item2));
        }

        if (sharp.Count == 0)
        {
            DesignEditor.Instance?.Say($"No sharp edges found (≥ {minAngleDeg:0.#}°).", 3);
            return;
        }

        MeshSelection.SelectAsStep(e, "Select sharp edges", MeshEditType.Edge, m =>
        {
            var mv = new View(m);
            for (int i = 0; i < m.edges.Count; i++)
            {
                var ed = m.edges[i];
                if (ed == null || ed.HasFlag(ElementFlags.Delete) || ed.v0 == null || ed.v1 == null) continue;
                if (sharp.Contains(FaceMerge.Key(mv.Id(ed.v0), mv.Id(ed.v1))))
                    ed.EnableFlag(ElementFlags.Selected);
            }
        });
        e.meshEditor.SelectType = MeshEditType.Edge;
        e.meshEditor.SelectFlush();
        DesignEditor.Instance?.Say($"Selected {sharp.Count} sharp edges (≥ {minAngleDeg:0.#}°).", 4);
    });

    internal static void SelectLastRoundedFaces(PlateStructureEditor e) => Ui.Guard("Select rounded strip faces", () =>
    {
        if (Busy(e, "Select rounded strip faces") || e.meshEditor?.Mesh?.EditMesh is not { } mesh) return;
        if (lastRoundedFaces.Count == 0 || lastRoundedMeshPtr != mesh.Pointer)
        {
            DesignEditor.Instance?.Say("No recent rounded strip faces on this mesh.", 3);
            return;
        }
        var targetPtrs = new HashSet<IntPtr>(lastRoundedFaces);
        int selected = 0;
        MeshSelection.SelectAsStep(e, "Select rounded strip faces", MeshEditType.Face, m =>
        {
            for (int i = 0; i < m.faces.Count; i++)
            {
                var f = m.faces[i];
                if (f == null || f.HasFlag(ElementFlags.Delete) || !targetPtrs.Contains(f.Pointer)) continue;
                Select(f, true);
                selected++;
            }
        });
        e.meshEditor.SelectType = MeshEditType.Face;
        e.meshEditor.SelectFlush();
        DesignEditor.Instance?.Say($"Selected {selected} rounded strip faces.", 4);
    });

    internal static void Bevel(PlateStructureEditor e)
    {
        if (e.meshEditor.SelectType != MeshEditType.Edge) { e.operations.NotifyError("Bevel: switch to Edges and select edges"); return; }
        if (!dryRun && ToolDragAssist.WantDrag && !ToolDragAssist.CommitDirect && !ToolDragAssist.IsCommitting && !ToolDragAssist.IsAdjusting)
        {
            if (e.meshEditor.Mesh?.EditMesh is { } m && new View(m).SelectedEdges.Count == 0)
            { e.operations.NotifyError("Bevel: select edges first"); return; }
            ToolDragAssist.StartDrag(e, ToolId.Bevel);
            return;
        }
        bool mirror = e.meshEditor.Symmetry, ok = false;
        Run(e, "Bevel", mesh =>
        {
            var res = ApplyEdgeRoundingToMesh(ToolId.Bevel, mesh, new View(mesh), mirror);
            ok = res.Done;
            return res;
        });
        if (!dryRun && ok && ToolDragAssist.WantPopup && !ToolDragAssist.IsCommitting && !ToolDragAssist.IsAdjusting)
            ToolDragAssist.OpenPopup(e, ToolId.Bevel);
    }

    internal static void SmoothEdge(PlateStructureEditor e)
    {
        if (e.meshEditor.SelectType != MeshEditType.Edge) { e.operations.NotifyError("Smooth Edge: switch to Edges and select edges"); return; }
        if (!dryRun && ToolDragAssist.WantDrag && !ToolDragAssist.CommitDirect && !ToolDragAssist.IsCommitting && !ToolDragAssist.IsAdjusting)
        {
            if (e.meshEditor.Mesh?.EditMesh is { } m && new View(m).SelectedEdges.Count == 0)
            { e.operations.NotifyError("Smooth Edge: select edges first"); return; }
            ToolDragAssist.StartDrag(e, ToolId.SmoothEdge);
            return;
        }
        bool mirror = e.meshEditor.Symmetry, ok = false;
        Run(e, "Smooth Edge", mesh =>
        {
            var res = ApplyEdgeRoundingToMesh(ToolId.SmoothEdge, mesh, new View(mesh), mirror);
            ok = res.Done;
            return res;
        });
        if (!dryRun && ok && ToolDragAssist.WantPopup && !ToolDragAssist.IsCommitting && !ToolDragAssist.IsAdjusting)
            ToolDragAssist.OpenPopup(e, ToolId.SmoothEdge);
    }

    internal static void Fillet(PlateStructureEditor e)
    {
        if (e.meshEditor.SelectType != MeshEditType.Edge) { e.operations.NotifyError("Fillet: switch to Edges and select edges"); return; }
        if (!dryRun && ToolDragAssist.WantDrag && !ToolDragAssist.CommitDirect && !ToolDragAssist.IsCommitting && !ToolDragAssist.IsAdjusting)
        {
            if (e.meshEditor.Mesh?.EditMesh is { } m && new View(m).SelectedEdges.Count == 0)
            { e.operations.NotifyError("Fillet: select edges first"); return; }
            ToolDragAssist.StartDrag(e, ToolId.Fillet);
            return;
        }
        bool mirror = e.meshEditor.Symmetry, ok = false;
        Run(e, "Fillet", mesh =>
        {
            var res = ApplyEdgeRoundingToMesh(ToolId.Fillet, mesh, new View(mesh), mirror);
            ok = res.Done;
            return res;
        });
        if (!dryRun && ok && ToolDragAssist.WantPopup && !ToolDragAssist.IsCommitting && !ToolDragAssist.IsAdjusting)
            ToolDragAssist.OpenPopup(e, ToolId.Fillet);
    }

    internal static void SplitEdges(PlateStructureEditor e)
    {
        if (e.meshEditor.SelectType != MeshEditType.Face) { e.operations.NotifyError("Split Face: switch to Faces and select the face to split"); return; }
        if (!dryRun && ToolDragAssist.WantDrag && !ToolDragAssist.CommitDirect && !ToolDragAssist.IsCommitting && !ToolDragAssist.IsAdjusting)
        {
            if (e.meshEditor.Mesh?.EditMesh is { } m && new View(m).SelectedFaces.Count == 0)
            { e.operations.NotifyError("Split Face: select a face first"); return; }
            ToolDragAssist.StartDrag(e, ToolId.SplitFace);
            return;
        }
        bool mirror = e.meshEditor.Symmetry, ok = false; int sections = splitSections, side = splitOtherDirection ? 1 : 0;
        Run(e, "Split Face", mesh =>
        {
            var v = new View(mesh);
            var scope = WithTwins(v, new HashSet<int>(v.SelectedFaces), mirror);
            if (scope.Count == 0) return (false, "select a face first");
            var edges = scope.Select(f => (v.Corners[f][side], v.Corners[f][(side+1)%v.Corners[f].Length])).ToList();
            var res = Apply(mesh, v, EdgeSubdivision.Split(v.Pos, v.Corners, edges, sections, scope), "split face", preserveBevelEdges: true,
                afterApply: made =>
                {
                    lastSplitMesh = mesh.Pointer;
                    lastSplitFaces = made.Where(m => scope.Contains(m.Source)).Select(m => HoleQuality.Corners(m.Face)).ToList();
                });
            ok = res.Item1;
            return res;
        });
        if (!dryRun && ok && ToolDragAssist.WantPopup && !ToolDragAssist.IsCommitting && !ToolDragAssist.IsAdjusting)
            ToolDragAssist.OpenPopup(e, ToolId.SplitFace);
    }

    internal static void SelectBetweenSplits(PlateStructureEditor e) => Ui.Guard("Select between splits", () =>
    {
        // The split's result is the live shape itself (the game keeps the copy the split was made on), so it's checked
        // here: any edit step, a selection made the way the tools are made too, works on a new copy.
        var live = e.meshEditor?.Mesh?.EditMesh;
        if (live == null) return;
        if (lastSplitMesh != live.Pointer || lastSplitFaces.Count == 0) { e.operations.NotifyError("Select between splits: split a face on this structure first (or redo the split)"); return; }
        var found = new List<Face>();
        foreach (var face in live.faces)
            if (SplitFaceSelection.Matches(HoleQuality.Corners(face), lastSplitFaces)) found.Add(face);
        if (found.Count != lastSplitFaces.Count) { e.operations.NotifyError("Select between splits: the last split was changed; split again first"); return; }
        MeshSelection.SelectAsStep(e, "Select between splits", MeshEditType.Face, _ =>
        {
            foreach (var face in found)
            {
                face.EnableFlag(ElementFlags.Selected);
                var l = face.firstLoop;
                for (int k=0;k<face.vertexCount;k++,l=l.next)
                { l.vertex.EnableFlag(ElementFlags.Selected); l.edge.EnableFlag(ElementFlags.Selected); }
            }
        });
    });

    static void SelectFlat(PlateStructureEditor e)
    {
        bool mirror = e.meshEditor.Symmetry, ok = false;
        float angle = flatAngle;
        Run(e, "Select linked flat", mesh =>
        {
            var res = ApplySelectFlatToMesh(mesh, mirror, angle);
            ok = res.Done;
            return res;
        });
        if (!dryRun && ok && ToolDragAssist.WantPopup && !ToolDragAssist.IsCommitting && !ToolDragAssist.IsAdjusting)
            ToolDragAssist.OpenPopup(e, ToolId.SelectFlat);
    }

    static (bool Done, string Message) ApplySelectFlatToMesh(EditMesh mesh, bool mirror, float angle)
    {
        var v = new View(mesh);
        if (v.SelectedFaces.Count == 0) return (false, "select a face first");
        var found = MeshPlans.LinkedFlat(v.Pos, v.Corners, WithTwins(v, new HashSet<int>(v.SelectedFaces), mirror), angle);
        foreach (int f in found)
        {
            v.Faces[f].EnableFlag(ElementFlags.Selected);
            var l = v.Faces[f].firstLoop;
            for (int k = 0; k < v.Faces[f].vertexCount; k++, l = l.next) { l.vertex.EnableFlag(ElementFlags.Selected); l.edge.EnableFlag(ElementFlags.Selected); }
        }
        mesh.MarkDirty(MeshDirtyFlags.All);
        return (true, $"selected {found.Count} faces ({found.Count - v.SelectedFaces.Count} more)");
    }

    static int bridgeCuts = 4;
    static float bridgeSmooth = 100; // percent: 0 straight across, 100 about round
    static float bridgeBulge = 0;    // percent: -100 pinch .. +100 dome
    static int bridgeTwist = 0;      // -16 .. +16 steps
    static BridgeMode bridgeMode = BridgeMode.Surface;
    static float bridgeMergeFactor = 0.5f;
    static bool bridgeClosedLoft;
    static bool bridgeFlipSmooth;
    static BulgeDirection bridgeBulgeDir = BulgeDirection.Auto;
    static float bridgeStartAngle;     // degrees: -90 .. +90
    static float bridgeEndAngle;       // degrees: -90 .. +90
    static float bridgeArchMm;         // mm: -500 .. +500 (local Normal arch)
    static float bridgeSweepMm;        // mm: -500 .. +500 (local Right lateral sweep)
    static float bridgeLean;           // percent: -100 .. +100 (peak lean along span)
    static float bridgeProfile;        // percent: -100 .. +100 (crease .. round .. box)
    static bool bridgeSmoothShade = true;
    static float bridgeBootSlack = 118f; // percent: 100 .. 140
    static int bridgeBootPleats = 3;     // 0 .. 10
    static readonly string[] BridgeModeNames = { "Mode: Surface", "Mode: Spline", "Mode: Linear", "Mode: Merge / Weld", "Mode: Canvas Boot" };

    internal static int BridgeCuts { get => bridgeCuts; set => bridgeCuts = Math.Clamp(value, 0, 32); }
    internal static float BridgeSmooth { get => bridgeSmooth; set => bridgeSmooth = Math.Clamp(value, 0f, 200f); }
    internal static float BridgeBulge { get => bridgeBulge; set => bridgeBulge = Math.Clamp(value, -100f, 100f); }
    internal static int BridgeTwist { get => bridgeTwist; set => bridgeTwist = Math.Clamp(value, -16, 16); }
    internal static BridgeMode BridgeModeValue { get => bridgeMode; set => bridgeMode = value; }
    internal static float BridgeMergeFactor { get => bridgeMergeFactor; set => bridgeMergeFactor = Math.Clamp(value, 0f, 1f); }
    internal static bool BridgeClosedLoft { get => bridgeClosedLoft; set => bridgeClosedLoft = value; }
    internal static bool BridgeFlipSmooth { get => bridgeFlipSmooth; set => bridgeFlipSmooth = value; }
    internal static BulgeDirection BridgeBulgeDir { get => bridgeBulgeDir; set => bridgeBulgeDir = value; }
    internal static float BridgeStartAngle { get => bridgeStartAngle; set => bridgeStartAngle = Math.Clamp(value, -90f, 90f); }
    internal static float BridgeEndAngle { get => bridgeEndAngle; set => bridgeEndAngle = Math.Clamp(value, -90f, 90f); }
    internal static float BridgeArchMm { get => bridgeArchMm; set => bridgeArchMm = Math.Clamp(value, -500f, 500f); }
    internal static float BridgeSweepMm { get => bridgeSweepMm; set => bridgeSweepMm = Math.Clamp(value, -500f, 500f); }
    internal static float BridgeLean { get => bridgeLean; set => bridgeLean = Math.Clamp(value, -100f, 100f); }
    internal static float BridgeProfile { get => bridgeProfile; set => bridgeProfile = Math.Clamp(value, -100f, 100f); }
    internal static bool BridgeSmoothShade { get => bridgeSmoothShade; set => bridgeSmoothShade = value; }
    internal static float BridgeBootSlack { get => bridgeBootSlack; set => bridgeBootSlack = Math.Clamp(value, 100f, 140f); }
    internal static int BridgeBootPleats { get => bridgeBootPleats; set => bridgeBootPleats = Math.Clamp(value, 0, 10); }
    internal static string BridgeBulgeDirLabel => bridgeBulgeDir switch
    {
        BulgeDirection.Flip => "Flip",
        BulgeDirection.UpY => "Up (Y)",
        BulgeDirection.SideX => "Side (X)",
        BulgeDirection.ForwardZ => "Fwd (Z)",
        _ => "Auto",
    };
    internal static void StepBridgeBulgeDir(int dir) =>
        bridgeBulgeDir = (BulgeDirection)(((int)bridgeBulgeDir + (dir >= 0 ? 1 : -1) + 5) % 5);
    internal static void CycleBridgeMode() => bridgeMode = (BridgeMode)(((int)bridgeMode + 1) % BridgeModeNames.Length);
    internal static void ResetBridgeCurve()
    {
        bridgeStartAngle = 0f;
        bridgeEndAngle = 0f;
        bridgeArchMm = 0f;
        bridgeSweepMm = 0f;
        bridgeLean = 0f;
        bridgeProfile = 0f;
        bridgeBulge = 0f;
        bridgeFlipSmooth = false;
        bridgeBulgeDir = BulgeDirection.Auto;
    }

    internal static BridgeOptions CurrentBridgeOptions() => new(
        Cuts: bridgeCuts,
        Smoothness: bridgeSmooth / 100f,
        Bulge: bridgeBulge / 100f,
        Twist: bridgeTwist,
        Mode: bridgeMode,
        MergeFactor: bridgeMergeFactor,
        ClosedLoft: bridgeClosedLoft,
        FlipSmooth: bridgeFlipSmooth,
        BulgeDir: bridgeBulgeDir,
        StartAngleDeg: bridgeStartAngle,
        EndAngleDeg: bridgeEndAngle,
        ArchOffset: new Num(bridgeSweepMm / 1000f, bridgeArchMm / 1000f, bridgeLean / 100f),
        ProfileShape: bridgeProfile / 100f,
        BootSlack: bridgeBootSlack / 100f,
        BootPleats: bridgeBootPleats);

    /// Cached pre-bridge snapshot enabling 60+ FPS in-place vertex deformation during BridgeGizmo drag and popup scrub.
    sealed class BridgeDeformSnapshot
    {
        public readonly Num[] Pos;
        public readonly int[][] Corners;
        public readonly (int A, int B)[] Edges;
        public readonly int[] Faces;
        public readonly MeshEditType SelectType;
        public readonly bool Mirror;
        public readonly int BaseVertCount;
        public readonly int ExpectedNewVerts;
        public readonly BridgeLoft.StripFrame? Frame;
        public readonly Dictionary<int, int>? Twins;

        public BridgeDeformSnapshot(Num[] pos, int[][] corners, (int A, int B)[] edges, int[] faces,
            MeshEditType selectType, bool mirror, int baseVertCount, int expectedNewVerts,
            BridgeLoft.StripFrame? frame, Dictionary<int, int>? twins)
        {
            Pos = pos; Corners = corners; Edges = edges; Faces = faces;
            SelectType = selectType; Mirror = mirror;
            BaseVertCount = baseVertCount; ExpectedNewVerts = expectedNewVerts;
            Frame = frame; Twins = twins;
        }
    }

    static BridgeDeformSnapshot? lastBridgeSnapshot;
    internal static BridgeLoft.StripFrame? LastBridgeFrame => lastBridgeSnapshot?.Frame;

    /// 60+ FPS Live Clay Deformation: re-evaluates BridgeLoft on the cached pre-bridge snapshot with current
    /// Bridge options and writes `plan.Points[k].P` directly into `liveMesh.vertices[BaseVertCount + k].position`
    /// (zero topology rebuild, zero Undo churn!). Returns false if topology/vertex count changed (caller falls back).
    internal static bool TryDeformBridgeInPlace(EditMesh? liveMesh)
    {
        if (liveMesh == null || lastBridgeSnapshot is not { } snap) return false;
        if (snap.ExpectedNewVerts <= 0) return false;
        var verts = liveMesh.vertices;
        if (verts == null || verts.Count < snap.BaseVertCount + snap.ExpectedNewVerts) return false;

        var opts = CurrentBridgeOptions();
        MeshPlans.Rebuild plan = snap.SelectType == MeshEditType.Face
            ? BridgeLoft.BridgeFaces(snap.Pos, snap.Corners, snap.Faces, opts, snap.Twins)
            : BridgeLoft.BridgeEdges(snap.Pos, snap.Corners, snap.Edges, opts, snap.Twins);

        if (plan.Why != null || plan.Points.Count != snap.ExpectedNewVerts) return false;

        for (int k = 0; k < plan.Points.Count; k++)
        {
            var p = plan.Points[k].P;
            verts[snap.BaseVertCount + k].position = new Vector3(p.X, p.Y, p.Z);
        }
        liveMesh.MarkDirty(MeshDirtyFlags.Geometry);
        return true;
    }

    static void ApplyBridgeShading(EditMesh mesh, int oldVertCount, List<(Face Face, int Source)> made, bool smoothShade)
    {
        var visited = new HashSet<IntPtr>();
        foreach (var (face, _) in made)
        {
            var l = face.firstLoop;
            for (int k = 0; k < face.vertexCount && l != null; k++, l = l.next)
            {
                var edge = l.edge;
                if (edge == null || !visited.Add(edge.Pointer)) continue;
                // Interior bridge edges touch at least one newly created bridge vertex (or connect across the strip).
                bool interior = edge.v0.index >= oldVertCount || edge.v1.index >= oldVertCount;
                if (!interior) continue;
                if (smoothShade) edge.DisableFlag(ElementFlags.Sharp);
                else edge.EnableFlag(ElementFlags.Sharp);
            }
        }
    }

    /// Live 3D wireframe preview for RadialWheelMenu parametric slices (uses dryRun + Outline).
    internal static void PreviewTool(PlateStructureEditor e, Action<PlateStructureEditor> tool)
    {
        if (e?.meshEditor?.Mesh?.EditMesh is not { } mesh || !MeshSelection.TryMeshFrame(e, out var frame) || Camera.main is not { } camera) return;
        string key = $"wheel|{tool.Method.Name}|{mesh.Pointer}|{mesh.vertices.Count}|{mesh.faces.Count}|{mesh.selectedVertexCount}|{mesh.selectedEdgeCount}|{mesh.selectedFaceCount}|{e.meshEditor.Symmetry}|{bridgeCuts}|{bridgeSmooth:F0}|{bridgeBulge:F0}|{bridgeTwist}|{(int)bridgeMode}|{bridgeMergeFactor:F2}|{bridgeClosedLoft}|{bridgeFlipSmooth}|{(int)bridgeBulgeDir}|{bridgeStartAngle:F1}|{bridgeEndAngle:F1}|{bridgeArchMm:F1}|{bridgeSweepMm:F1}|{bridgeLean:F0}|{bridgeProfile:F0}|{bridgeSmoothShade}|{bridgeBootSlack:F0}|{bridgeBootPleats}|{ToolSettings.Fingerprint()}";
        if (hoverWire?.Key != key)
        {
            hoverWire = (key, Array.Empty<Vector3>(), Array.Empty<int[]>(), false);
            var split = (lastSplitMesh, lastSplitFaces);
            dryRun = true;
            try { tool(e); }
            finally { dryRun = false; (lastSplitMesh, lastSplitFaces) = split; }
        }
        if (Event.current?.type == EventType.Repaint && hoverWire is { Points.Length: > 0 } wire)
            GeometryPreview.DrawWire(camera, wire.Points, wire.Faces, frame, wire.Gone ? new Color(1, .3f, .25f) : new Color(1, .85f, .2f));
    }

    internal static float mirrorMm = 5;
    internal static MeshPlans.MirrorKeep mirrorKeep;
    internal static readonly string[] KeepNames = { "Keep: meet halfway", "Keep: right side", "Keep: left side" };

    static Num Image(Num p) => new(-p.X, p.Y, p.Z);

    /// Bridge & Loft 2.0: works in Edges mode (2 chains equal or unequal, 3+ chains multi-loop loft,
    /// Weld/Merge loops, or 1 closed loop -> Grid Fill) and Faces mode (tunnel punching & solid struts).
    internal static void Bridge(PlateStructureEditor e)
    {
        var selectType = e.meshEditor.SelectType;
        if (selectType != MeshEditType.Edge && selectType != MeshEditType.Face)
        {
            e.operations.NotifyError("Bridge: switch to Edges (select chains or a closed loop) or Faces (select 2+ faces)");
            return;
        }
        bool mirror = e.meshEditor.Symmetry, ok = false;
        var opts = CurrentBridgeOptions();
        Run(e, "Bridge", mesh =>
        {
            var v = new View(mesh);
            var res = ApplyBridgeToMesh(mesh, v, mirror, selectType, opts, captureSnapshot: !dryRun);
            ok = res.Done;
            return res;
        });
        if (!dryRun && ok && ToolDragAssist.WantPopup && !ToolDragAssist.IsCommitting && !ToolDragAssist.IsAdjusting)
            ToolDragAssist.OpenPopup(e, ToolId.Bridge);
    }

    static (bool Done, string Message) ApplyBridgeToMesh(EditMesh mesh, View v, bool mirror, MeshEditType selectType, BridgeOptions opts, bool captureSnapshot)
    {
        var twins = mirror ? MeshPlans.Twins(v.Pos, Enumerable.Range(0, v.Pos.Count), Tolerance) : null;
        MeshPlans.Rebuild plan;
        string desc;
        if (selectType == MeshEditType.Face)
        {
            if (v.SelectedFaces.Count < 2) return (false, "select at least two separate faces (or face groups) to bridge");
            plan = BridgeLoft.BridgeFaces(v.Pos, v.Corners, v.SelectedFaces, opts, twins);
            desc = $"bridge faces ({opts.Mode}, {opts.Cuts} cuts)";
        }
        else
        {
            if (v.SelectedEdges.Count == 0) return (false, "select two or more edge chains to bridge/loft, or one closed loop to Grid Fill");
            plan = BridgeLoft.BridgeEdges(v.Pos, v.Corners, v.SelectedEdges, opts, twins);
            desc = $"bridge ({opts.Mode}, {opts.Cuts} cuts, {opts.Smoothness:P0} smooth)";
        }

        int oldVertCount = v.Pos.Count;
        bool smoothShade = bridgeSmoothShade;
        var res = Apply(mesh, v, plan, desc, gaps: false, afterApply: made => ApplyBridgeShading(mesh, oldVertCount, made, smoothShade));
        if (res.Item1 && captureSnapshot)
        {
            var frame = BridgeLoft.ComputeStripFrame(v.Pos, v.Corners, v.SelectedEdges, selectType == MeshEditType.Face ? v.SelectedFaces : null, twins);
            lastBridgeSnapshot = new BridgeDeformSnapshot(
                v.Pos.ToArray(),
                v.Corners.Select(c => c.ToArray()).ToArray(),
                v.SelectedEdges.ToArray(),
                v.SelectedFaces.ToArray(),
                selectType,
                mirror,
                oldVertCount,
                plan.Points.Count,
                frame,
                twins);
        }
        return res;
    }

    /// Pure mesh application for live drag previews and popup re-execution (never touches Undo/UI directly).
    internal static (bool Done, string Message) ApplyToolToMesh(ToolId tool, EditMesh mesh, bool mirror, MeshEditType selectType = MeshEditType.Edge)
    {
        var v = new View(mesh);
        switch (tool)
        {
            case ToolId.Bevel:
            case ToolId.SmoothEdge:
            case ToolId.Fillet:
                return ApplyEdgeRoundingToMesh(tool, mesh, v, mirror);
            case ToolId.Inset:
                return Apply(mesh, v, MeshPlans.Inset(v.Pos, v.Corners, WithTwins(v, new HashSet<int>(v.SelectedFaces), mirror), insetMm / 1000f), "inset");
            case ToolId.Extrude:
                return Apply(mesh, v, MeshPlans.Extrude(v.Pos, v.Corners, WithTwins(v, new HashSet<int>(v.SelectedFaces), mirror), extrudeMm / 1000f), "extrude");
            case ToolId.LoopCut:
                if (v.SelectedEdges.Count == 0) return (false, "select an edge first");
                return Apply(mesh, v, PrecisionGeometry.LoopCuts(v.Pos, v.Corners, WithTwins(v, v.SelectedEdges, mirror), loopCuts, loopOffset / 100f), "loop cut");
            case ToolId.SplitFace:
            {
                var scope = WithTwins(v, new HashSet<int>(v.SelectedFaces), mirror);
                if (scope.Count == 0) return (false, "select a face first");
                int side = splitOtherDirection ? 1 : 0;
                var edges = scope.Select(f => (v.Corners[f][side], v.Corners[f][(side + 1) % v.Corners[f].Length])).ToList();
                return Apply(mesh, v, EdgeSubdivision.Split(v.Pos, v.Corners, edges, splitSections, scope), "split face", preserveBevelEdges: true);
            }
            case ToolId.Bridge:
                return ApplyBridgeToMesh(mesh, v, mirror, selectType, CurrentBridgeOptions(), captureSnapshot: !dryRun);
            case ToolId.GridFill:
                return ApplyGridFillToMesh(mesh, v, mirror, bridgeSmooth / 100f, bridgeTwist);
            case ToolId.Flatten:
                return ApplyFlattenToMesh(mesh, mirror, flattenMode);
            case ToolId.SelectFlat:
                return ApplySelectFlatToMesh(mesh, mirror, flatAngle);
            case ToolId.FixMirror:
                return ApplyFixMirrorToMesh(mesh, mirrorMm / 1000f, mirrorKeep);
            case ToolId.Circle:
            {
                Matrix4x4 frame = Matrix4x4.identity;
                bool hasFrame = Hotkeys.Current != null && MeshSelection.TryMeshFrame(Hotkeys.Current, out frame);
                return ApplyCircleToMesh(mesh, mirror, hasFrame, frame);
            }
            case ToolId.MergeFaces:
                return MergeFaces.ApplyToMesh(mesh, mirror);
            case ToolId.SetLength:
            {
                Matrix4x4 frame = Matrix4x4.identity;
                bool hasFrame = Hotkeys.Current != null && MeshSelection.TryMeshFrame(Hotkeys.Current, out frame);
                return ApplySetLengthToMesh(mesh, mirror, hasFrame, frame);
            }
            case ToolId.SetAngle:
                return ApplySetAngleToMesh(mesh, mirror);
            case ToolId.Symmetrize:
            {
                var vSym = new View(mesh);
                return Apply(mesh, vSym, PlanarMeshClipper.Symmetrize(vSym.Pos, vSym.Corners, symmetrizePosToNeg),
                    symmetrizePosToNeg ? "symmetrize +X → -X" : "symmetrize -X → +X", gaps: false);
            }
            case ToolId.TrisToQuads:
            {
                var vTq = new View(mesh);
                var scopeTq = vTq.SelectedFaces.Count > 0 ? WithTwins(vTq, new HashSet<int>(vTq.SelectedFaces), mirror) : null;
                return Apply(mesh, vTq, PlanarMeshClipper.TrisToQuads(vTq.Pos, vTq.Corners, scopeTq, trisToQuadsMaxAngle), "tris to quads", gaps: false, preserveBevelEdges: true);
            }
            case ToolId.PokeFace:
            {
                var vPoke = new View(mesh);
                var scopePoke = WithTwins(vPoke, new HashSet<int>(vPoke.SelectedFaces), mirror);
                if (scopePoke.Count == 0) return (false, "select faces to poke first");
                return Apply(mesh, vPoke, PlanarMeshClipper.PokeFaces(vPoke.Pos, vPoke.Corners, scopePoke, pokeOffsetMm / 1000f), "poke face", gaps: false);
            }
            case ToolId.SpinLathe:
                return CadGeneratorSessions.ApplySpinToMesh(mesh);
            case ToolId.Relax:
                return LoopAndSelectTools.ApplyRelaxToMesh(mesh, relaxIterations, relaxStrengthPct / 100f, relaxLockBoundary);
            case ToolId.ArcBend:
                return LoopAndSelectTools.ApplyArcBendToMesh(mesh, arcBendMm / 1000f, arcBendDirMode);
            case ToolId.CheckerSelect:
                return LoopAndSelectTools.ApplyCheckerSelectToMesh(mesh, checkerKeep, checkerSkip, checkerOffset);
            default:
                return (false, "unsupported tool");
        }
    }

    static (bool Done, string Message) ApplyGridFillToMesh(EditMesh mesh, View v, bool mirror, float smooth, int offset)
    {
        if (v.SelectedEdges.Count < 3) return (false, "select a closed boundary loop of edges first");
        var chains = MeshPlans.Chains(v.SelectedEdges.Select(ed => MeshPlans.Key(ed.A, ed.B)).Distinct().ToList(), out string? why);
        if (why != null) return (false, why);
        var twins = mirror ? MeshPlans.Twins(v.Pos, Enumerable.Range(0, v.Pos.Count), Tolerance) : null;
        if (chains.Count == 2 && twins != null && chains[0].Closed && chains[1].Closed
            && chains[1].Points.All(p => twins.TryGetValue(p, out int t) && chains[0].Points.Contains(t)))
            chains = new List<MeshPlans.Chain> { chains[0] };
        if (chains.Count != 1 || !chains[0].Closed)
            return (false, "select a single closed boundary loop of edges to Grid Fill");
        var plan = BridgeLoft.GridFillLoop(v.Pos, v.Corners, chains[0].Points, smooth, offset, twins);
        return Apply(mesh, v, plan, $"grid fill ({chains[0].Points.Count} edges, {smooth:P0} smooth)", gaps: false);
    }

    static (bool Done, string Message) ApplyFixMirrorToMesh(EditMesh mesh, float tolerance, MeshPlans.MirrorKeep keep)
    {
        var v = new View(mesh);
        var start = v.SelectedPoints.Count > 0 ? v.SelectedPoints.ToList() : Enumerable.Range(0, v.Pos.Count).ToList();
        var (moved, unmatched) = MeshPlans.FixMirror(v.Pos, start, tolerance, keep);
        if (MeshPlans.Folds(v.Pos, v.Corners, moved) is string folds) return (false, "not done: " + folds);
        foreach (var (p, at) in moved) v.Verts[p].position = new Vector3(at.X, at.Y, at.Z);
        if (unmatched.Count > 0)
        {
            var vertices = mesh.vertices;
            for (int i = 0; i < vertices.Count; i++) vertices[i].DisableFlag(ElementFlags.Selected);
            var edges = mesh.edges;
            for (int i = 0; i < edges.Count; i++) edges[i].DisableFlag(ElementFlags.Selected);
            var faces = mesh.faces;
            for (int i = 0; i < faces.Count; i++) faces[i].DisableFlag(ElementFlags.Selected);
            foreach (int p in unmatched) v.Verts[p].EnableFlag(ElementFlags.Selected);
        }
        mesh.MarkDirty(MeshDirtyFlags.All);
        string scope = v.SelectedPoints.Count > 0 ? "selected points" : "whole shape";
        return (true, $"{scope}: {moved.Count} points moved to match (within {mirrorMm:0.#} mm)" +
                      (unmatched.Count == 0 ? ", every point has its mirror image" : $", {unmatched.Count} have no mirror image and are selected: the sides differ there (merged, split or filled on one side only)"));
    }

    /// Commits `tool` once through `MeshTools.Run` (used by `ToolDragAssist` on drag confirm and popup adjust).
    internal static bool ExecuteToolNow(PlateStructureEditor e, ToolId tool)
    {
        bool ok = false;
        string name = tool switch
        {
            ToolId.Bevel => "Bevel",
            ToolId.SmoothEdge => "Smooth Edge",
            ToolId.Fillet => "Fillet",
            ToolId.Inset => "Inset",
            ToolId.Extrude => "Extrude along normal",
            ToolId.LoopCut => "Loop cut",
            ToolId.SplitFace => "Split Face",
            ToolId.Bridge => "Bridge",
            ToolId.GridFill => "Grid fill",
            ToolId.Flatten => "Flatten",
            ToolId.SelectFlat => "Select linked flat",
            ToolId.FixMirror => "Fix mirror",
            ToolId.Circle => "Circle",
            ToolId.MergeFaces => "Merge faces",
            ToolId.SetLength => "Set selection length",
            ToolId.SetAngle => "Set exact angle",
            ToolId.Symmetrize => "Symmetrize mesh",
            ToolId.TrisToQuads => "Tris to quads",
            ToolId.PokeFace => "Poke face",
            ToolId.SpinLathe => "Spin / Lathe",
            ToolId.Relax => "LoopTools Relax",
            ToolId.ArcBend => "LoopTools Arc Bend",
            ToolId.CheckerSelect => "Checker select",
            _ => "Tool",
        };
        if (tool == ToolId.MergeFaces) return MergeFaces.ApplyFromPopup(e);
        bool mirror = e.meshEditor.Symmetry;
        var selectType = e.meshEditor.SelectType;
        bool slideLoop = tool == ToolId.LoopCut && !ToolDragAssist.IsCommitting && !ToolDragAssist.IsAdjusting && loopCuts == 1
            && (Plugin.SlideAfterCut?.Value ?? true) && SlideAssist.Available;
        bool slid = false;
        Run(e, name, mesh =>
        {
            if (tool == ToolId.LoopCut && slideLoop)
            {
                var v = new View(mesh);
                if (v.SelectedEdges.Count == 0) return (false, "select an edge first");
                var before = SlideAssist.Points(mesh);
                var res = Apply(mesh, v, PrecisionGeometry.LoopCuts(v.Pos, v.Corners, WithTwins(v, v.SelectedEdges, mirror), loopCuts, loopOffset / 100f), "loop cut");
                ok = res.Item1;
                if (ok) slid = SlideAssist.SelectNewLoop(mesh, before, mirror);
                return res;
            }
            if (tool == ToolId.Extrude)
            {
                var v = new View(mesh);
                var scope = WithTwins(v, new HashSet<int>(v.SelectedFaces), mirror);
                var normals = scope.ToDictionary(f => f, f => Unit(HoleRing.Normal(v.Corners[f].Select(p => v.Pos[p]).ToList())));
                var res = Apply(mesh, v, MeshPlans.Extrude(v.Pos, v.Corners, scope, extrudeMm / 1000f), "extrude",
                    afterApply: made =>
                    {
                        foreach (var (face, _) in made) Select(face, false);
                        foreach (var (face, source) in made)
                            if (Num.Dot(Unit(HoleRing.Normal(HoleQuality.Corners(face).ToList())), normals[source]) > 0.5f) Select(face, true);
                    });
                ok = res.Item1;
                return res;
            }
            if (tool == ToolId.SplitFace)
            {
                var v = new View(mesh);
                var scope = WithTwins(v, new HashSet<int>(v.SelectedFaces), mirror);
                if (scope.Count == 0) return (false, "select a face first");
                int side = splitOtherDirection ? 1 : 0;
                var edges = scope.Select(f => (v.Corners[f][side], v.Corners[f][(side + 1) % v.Corners[f].Length])).ToList();
                var res = Apply(mesh, v, EdgeSubdivision.Split(v.Pos, v.Corners, edges, splitSections, scope), "split face", preserveBevelEdges: true,
                    afterApply: made =>
                    {
                        lastSplitMesh = mesh.Pointer;
                        lastSplitFaces = made.Where(m => scope.Contains(m.Source)).Select(m => HoleQuality.Corners(m.Face)).ToList();
                    });
                ok = res.Item1;
                return res;
            }
            var result = ApplyToolToMesh(tool, mesh, mirror, selectType);
            ok = result.Done;
            return result;
        });
        if (slid) SlideAssist.SlideSoon(e);
        return ok;
    }

    /// Curved Quad Grid Fill for a single closed boundary loop in Edges mode.
    internal static void GridFill(PlateStructureEditor e)
    {
        if (e.meshEditor.SelectType != MeshEditType.Edge)
        {
            e.operations.NotifyError("Grid fill: switch to Edges and select a closed boundary loop");
            return;
        }
        bool mirror = e.meshEditor.Symmetry, ok = false;
        float smooth = bridgeSmooth / 100f;
        int offset = bridgeTwist;
        Run(e, "Grid fill", mesh =>
        {
            var v = new View(mesh);
            var res = ApplyGridFillToMesh(mesh, v, mirror, smooth, offset);
            ok = res.Done;
            return res;
        });
        if (!dryRun && ok && ToolDragAssist.WantPopup && !ToolDragAssist.IsCommitting && !ToolDragAssist.IsAdjusting)
            ToolDragAssist.OpenPopup(e, ToolId.GridFill);
    }

    internal static float circleDiameterMm;      // 0 = Auto (average radius)
    internal static float circleFlattenPct = 100f; // 0..100% (100 = flat plane, <100 conforms to curved surface)
    internal static float circleTwistDeg;        // -180..+180 degrees

    static (bool Done, string Message) ApplyCircleToMesh(EditMesh mesh, bool mirror, bool hasFrame, Matrix4x4 frame)
    {
        var v = new View(mesh);
        var points = new HashSet<int>(v.SelectedPoints);
        foreach (int f in v.SelectedFaces) points.UnionWith(v.Corners[f]);
        if (points.Count < 3) return (false, "select three or more points round a loop (Alt+click an edge selects a loop)");

        // Convert world diameter (mm) to local mesh radius (0 = auto average radius).
        float localRadius = 0f;
        if (circleDiameterMm > 0.5f)
        {
            float worldR = (circleDiameterMm / 1000f) * 0.5f;
            float scale = hasFrame ? frame.lossyScale.magnitude / MathF.Sqrt(3f) : 1f;
            localRadius = scale > 1e-5f ? worldR / scale : worldR;
        }
        float flatten = Math.Clamp(circleFlattenPct / 100f, 0f, 1f);
        float twistDeg = circleTwistDeg;

        Num? NormalOf(ICollection<int> pts)
        {
            var matchingFaces = v.SelectedFaces.Where(f => v.Corners[f].Count(pts.Contains) >= 3).ToList();
            if (matchingFaces.Count == 0 && v.SelectedFaces.Count > 0)
                matchingFaces = v.SelectedFaces.Where(f => v.Corners[f].Any(pts.Contains)).ToList();
            if (matchingFaces.Count > 0)
            {
                var sum = matchingFaces.Aggregate(Num.Zero, (s, f) => s + HoleRing.Normal(v.Corners[f].Select(p => v.Pos[p]).ToList()));
                if (sum.LengthSquared() > 1e-12f) return Num.Normalize(sum);
            }
            var plateFace = v.Corners
                .Where(c => c.Count(pts.Contains) >= 3)
                .Select(c => HoleRing.Normal(c.Select(p => v.Pos[p]).ToList()))
                .FirstOrDefault(n => n.LengthSquared() > 1e-12f);
            if (plateFace.LengthSquared() > 1e-12f)
                return Num.Normalize(plateFace);
            return null;
        }

        var moved = new Dictionary<int, Num>();
        if (mirror)
        {
            var twins = MeshPlans.Twins(v.Pos, points, Tolerance);
            var posSide = points.Where(p => v.Pos[p].X > Tolerance).ToList();
            var negSide = points.Where(p => v.Pos[p].X < -Tolerance).ToList();

            bool edgesCrossCenter = v.Corners.Any(c =>
            {
                for (int k = 0; k < c.Length; k++)
                {
                    int p1 = c[k], p2 = c[(k + 1) % c.Length];
                    if (points.Contains(p1) && points.Contains(p2))
                    {
                        if ((v.Pos[p1].X > Tolerance && v.Pos[p2].X < -Tolerance) ||
                            (v.Pos[p1].X < -Tolerance && v.Pos[p2].X > Tolerance))
                            return true;
                    }
                }
                return false;
            }) || v.SelectedEdges.Any(ed =>
                (v.Pos[ed.A].X > Tolerance && v.Pos[ed.B].X < -Tolerance) ||
                (v.Pos[ed.A].X < -Tolerance && v.Pos[ed.B].X > Tolerance));

            bool crossesCenter = points.Any(p => Math.Abs(v.Pos[p].X) <= Tolerance) || edgesCrossCenter;

            if (!crossesCenter && posSide.Count >= 3)
            {
                var movedPos = MeshPlans.Circle(v.Pos, posSide, localRadius, NormalOf(posSide), flatten, twistDeg);
                if (movedPos.Count == 0) return (false, "these points lie along a line: select points round a loop");
                foreach (var (p, at) in movedPos)
                {
                    moved[p] = at;
                    if (twins.TryGetValue(p, out int twin)) moved[twin] = Image(at);
                }
            }
            else if (!crossesCenter && negSide.Count >= 3)
            {
                var movedNeg = MeshPlans.Circle(v.Pos, negSide, localRadius, NormalOf(negSide), flatten, twistDeg);
                if (movedNeg.Count == 0) return (false, "these points lie along a line: select points round a loop");
                foreach (var (p, at) in movedNeg)
                {
                    moved[p] = at;
                    if (twins.TryGetValue(p, out int twin)) moved[twin] = Image(at);
                }
            }
            else
            {
                var faceNorm = NormalOf(points);
                Num? symNormal = faceNorm is { } n && (n.Y != 0 || n.Z != 0) ? Num.Normalize(new Num(0, n.Y, n.Z)) : null;
                var movedMid = MeshPlans.Circle(v.Pos, points, localRadius, symNormal, flatten, twistDeg);
                if (movedMid.Count == 0) return (false, "these points lie along a line: select points round a loop");
                foreach (var (p, at) in movedMid) moved[p] = at;
                var midCenter = points.Aggregate(Num.Zero, (s, p) => s + v.Pos[p]) / points.Count;
                midCenter.X = 0;
                float midRadius = points.Average(p => Num.Distance(moved[p], midCenter));
                foreach (var (p, twin) in twins)
                {
                    if (twin == p) { moved[p] = new Num(0, moved[p].Y, moved[p].Z); continue; }
                    if (!points.Contains(twin)) { moved[twin] = Image(moved[p]); continue; }
                    if (p < twin) continue;
                    var meet = (moved[p] + Image(moved[twin])) / 2;
                    var dir = meet - midCenter;
                    dir.X = (moved[p].X - moved[twin].X) / 2;
                    if (dir.LengthSquared() > 1e-12f)
                    {
                        var proj = midCenter + midRadius * Num.Normalize(dir);
                        moved[p] = proj;
                        moved[twin] = Image(proj);
                    }
                    else
                    {
                        moved[p] = meet;
                        moved[twin] = Image(meet);
                    }
                }
            }
        }
        else
        {
            var movedOnce = MeshPlans.Circle(v.Pos, points, localRadius, NormalOf(points), flatten, twistDeg);
            if (movedOnce.Count == 0) return (false, "these points lie along a line: select points round a loop");
            foreach (var (p, at) in movedOnce) moved[p] = at;
        }
        if (MeshPlans.Folds(v.Pos, v.Corners, moved) is string folds) return (false, "not done: " + folds);
        foreach (var (p, at) in moved) v.Verts[p].position = new Vector3(at.X, at.Y, at.Z);
        mesh.MarkDirty(MeshDirtyFlags.All);
        var c = points.Aggregate(Num.Zero, (s, p) => s + moved[p]) / points.Count;
        return (true, $"{points.Count} points spread round a circle {Num.Distance(moved[points.First()], c) * 2000:0} mm across" + (moved.Count > points.Count ? $", {moved.Count - points.Count} mirrored" : ""));
    }

    /// Circle (LoopTools' Circle): the selected points spread evenly round a true circle.
    internal static void Circle(PlateStructureEditor e)
    {
        bool mirror = e.meshEditor.Symmetry, ok = false;
        bool hasFrame = MeshSelection.TryMeshFrame(e, out var frame);
        Run(e, "Circle", mesh =>
        {
            var res = ApplyCircleToMesh(mesh, mirror, hasFrame, frame);
            ok = res.Done;
            return res;
        });
        if (!dryRun && ok && ToolDragAssist.WantPopup && !ToolDragAssist.IsCommitting && !ToolDragAssist.IsAdjusting)
            ToolDragAssist.OpenPopup(e, ToolId.Circle);
    }

    /// Fix mirror: points nearly each other's mirror image made exactly so (and near-centre points put on the middle),
    /// so the editor's Mirror finds them again. The points left with no mirror image are selected, to show where the
    /// two sides differ.
    internal static bool symmetrizePosToNeg = true;
    internal static float trisToQuadsMaxAngle = 30f;
    internal static float pokeOffsetMm;
    internal static int relaxIterations = 5;
    internal static float relaxStrengthPct = 60f;
    internal static bool relaxLockBoundary = true;
    internal static float arcBendMm = 50f;
    internal static int arcBendDirMode;
    static readonly string[] ArcBendDirs = { "Auto Normal", "Up (Y)", "Side (X)", "Forward (Z)" };
    internal static string ArcBendDirLabel => ArcBendDirs[Math.Clamp(arcBendDirMode, 0, ArcBendDirs.Length - 1)];
    internal static void StepArcBendDir(int dir) => arcBendDirMode = (arcBendDirMode + (dir >= 0 ? 1 : -1) + ArcBendDirs.Length) % ArcBendDirs.Length;
    internal static int checkerKeep = 1, checkerSkip = 1, checkerOffset;

    internal static void RunPopupTool(PlateStructureEditor e, ToolId tool)
    {
        bool ok = ExecuteToolNow(e, tool);
        if (!dryRun && ok && ToolDragAssist.WantPopup && !ToolDragAssist.IsCommitting && !ToolDragAssist.IsAdjusting)
            ToolDragAssist.OpenPopup(e, tool);
    }

    internal static void FixMirror(PlateStructureEditor e)
    {
        float tolerance = mirrorMm / 1000;
        var keep = mirrorKeep;
        bool ok = false;
        Run(e, "Fix mirror", mesh =>
        {
            var res = ApplyFixMirrorToMesh(mesh, tolerance, keep);
            ok = res.Done;
            return res;
        });
        if (!dryRun && ok && ToolDragAssist.WantPopup && !ToolDragAssist.IsCommitting && !ToolDragAssist.IsAdjusting)
            ToolDragAssist.OpenPopup(e, ToolId.FixMirror);
    }

    // ---------- keys (from DesignEditor.Update) ----------

    internal static void Keys()
    {
        var keys = Keyboard.current;
        if (keys == null || Typing() || DrawingSheet.Capturing || PhotoShot.Capturing) return;
        var e = Hotkeys.Current;
        if (e != null && halfGrid) KeepHalfGrid(e);
        bool ctrl = keys.ctrlKey.isPressed;
        if (Keybinds.Pressed("shadows")) ToggleShadows();
        if (Keybinds.Pressed("flashlight")) ToggleFlashlight();
        if (Keybinds.Pressed("fullbright")) ToggleFullbright();
        AimFlashlight();
        PlaceFills();
        // Ctrl turns a view the other way round (unless that view's own key needs Ctrl).
        bool Other(string id) => ctrl && !Keybinds.NeedsCtrl(id);
        if (Keybinds.Pressed("front")) LookFrom(Other("front") ? Vector3.forward : Vector3.back);
        if (Keybinds.Pressed("side")) LookFrom(Other("side") ? Vector3.right : Vector3.left);
        if (Keybinds.Pressed("top")) LookFrom(Other("top") ? Vector3.up : Vector3.down);
        if (Keybinds.Pressed("opposite")) LookFrom(-(held ?? shown));
        // Plain keys only from here: Ctrl, Alt and Shift with them belong to the game (unless a key is bound with them).
        bool Plain(string id) => Keybinds.Pressed(id) && (Keybinds.NeedsCtrl(id) || !(ctrl || keys.altKey.isPressed || keys.shiftKey.isPressed));
        if (Plain("ortho")) ToggleOrtho();
        bool zoomIn = Plain("zoomIn"), zoomOut = !zoomIn && Plain("zoomOut");
        if (ortho && (zoomIn || zoomOut))
        {
            orthoZoom = Math.Clamp(orthoZoom * (zoomIn ? 1.25f : 0.8f), 0.1f, 10);
            e?.RequestRedraw(); // the panel's zoom slider follows
        }
        if (e == null) return;
        if (Plain("flatten")) Flatten(e);
        else if (Plain("loopCut")) LoopCut(e);
        else if (Plain("inset")) Inset(e);
        else if (Plain("extrudeNormal")) Extrude(e);
        else if (Plain("bevel")) Bevel(e);
        else if (Plain("selectFlat")) SelectFlat(e);
        else if (Plain("proportional"))
        {
            proportional = !proportional;
            e.RequestRedraw();
            Plugin.ModLog.LogInfo($"Proportional editing {(proportional ? "on" : "off")}");
            DesignEditor.Instance?.Say(proportional
                ? $"Proportional Editing ON ({radiusMm:0} mm, {proportionalFalloff}) — Nearby points follow moves. Press {Keybinds.Shown("proportional")} or click the ring tag to turn off."
                : "Proportional Editing OFF.", 4);
        }
        else if (Keybinds.Pressed("nextThickenEdge")) CycleThickenEdge(e);
    }

    static void CycleThickenEdge(PlateStructureEditor e) => Ui.Guard("Next thicken edge", () =>
    {
        if (Busy(e, "Next thicken edge")) return;
        var me = e.meshEditor;
        if (me == null || me.GetSelectedCount(MeshEditType.Vertex) <= 0)
        {
            DesignEditor.Instance?.Say("Select a corner point first to cycle its thicken edge.", 3);
            return;
        }
        me.CycleFaceCornerThickenEdge();
        e.RequestRedraw();
    });

    /// Typing in a text box (a part's name), or typing/dragging in ToolDragAssist / Boolean / Array / Scatter / Modeling popups: keys belong to the input, not hotkeys.
    internal static bool Typing()
    {
        if (ToolDragAssist.BlocksHotkeys || BooleanSession.BlocksHotkeys || PartPatterns.BlocksHotkeys || ScatterSession.BlocksHotkeys
            || KnifeBisectSession.BlocksHotkeys || CadGeneratorSessions.BlocksHotkeys || FlushMountSession.BlocksHotkeys
            || ShrinkwrapSession.BlocksHotkeys || ReferenceBlueprints.BlocksHotkeys || PartPaintStudio.BlocksHotkeys) return true;
        var go = UnityEngine.EventSystems.EventSystem.current?.currentSelectedGameObject;
        return go != null && (go.GetComponent<TMPro.TMP_InputField>()?.isFocused == true || go.GetComponent<UnityEngine.UI.InputField>()?.isFocused == true);
    }

    // ---------- 0.5 mm grid ----------

    static float? gridBefore;
    static MeshEditor? gridOwner;

    static void RestoreHalfGrid()
    {
        try { if (gridOwner != null && gridBefore is { } before) gridOwner.GridSize = before; }
        finally { gridOwner = null; gridBefore = null; }
    }

    [HarmonyPrefix, HarmonyPatch(typeof(MeshEditor), nameof(MeshEditor.Release))]
    static void ReleaseGrid(MeshEditor __instance) => Ui.Guard("0.5 mm grid", () =>
    {
        if (gridOwner?.Pointer == __instance.Pointer) RestoreHalfGrid();
    });

    /// Half a millimetre, in whatever unit the game's grid size is in (it shows millimetres; it may store metres).
    static void KeepHalfGrid(PlateStructureEditor e)
    {
        if (gridOwner != null && gridOwner.Pointer != e.meshEditor.Pointer) RestoreHalfGrid();
        float now = e.meshEditor.GridSize;
        float half = (gridBefore ?? now) >= 0.01f ? 0.5f : 0.0005f;
        gridOwner = e.meshEditor;
        gridBefore ??= now;
        if (Math.Abs(now - half) > half * 0.01f) e.meshEditor.GridSize = half;
    }

    // ---------- relative snap ----------

    /// The game's move with the snap applied to the move instead of to each point. The game puts every moved point on the
    /// grid, which bends a shape whose points are off it (made on a finer grid, typed in, scaled); this moves the whole
    /// selection in whole grid steps from where it started, so each point keeps its place in the shape.
    static bool RelativeMove(MeshTransformation t, Transformation op)
    {
        // As the move was first made (redo replays it), not as the setting is now.
        bool relative = sessions.TryGetValue(op.Pointer, out var kept) ? kept.Relative : Plugin.RelativeSnap?.Value == true;
        if (!relative || !(op.snap > 0) || op.blocks is not { Length: > 0 } blocks || blocks[0] is not { } block) return false;
        var move = MeshTransformation.Snap(block.worldToLocal.MultiplyVector(op.ApplyVectorAxisConstraint(op.inputValue)), op.snap);
        var mesh = t.mesh;
        var points = block.elements;
        for (int i = 0; i < points.Length; i++)
        {
            var p = points[i];
            p.location = p.initialLocation + move;
            if ((p.flag & TransformOptions.MirrorCentreX) != 0) p.location.x = 0; // a point on the centre line stays on it, as in the game's move
            points[i] = p;
            mesh.GetVertex(p.index).position = p.location;
        }
        mesh.MarkDirty(MeshDirtyFlags.Geometry);
        t.ApplyMirrorPositions(block); // the mirror images follow, as at the end of the game's move
        return true;
    }

    // ---------- shadows (F5) ----------

    static readonly UnityEngine.Rendering.HighDefinition.FrameSettingsField[] ShadowFields =
    {
        UnityEngine.Rendering.HighDefinition.FrameSettingsField.ShadowMaps,
        UnityEngine.Rendering.HighDefinition.FrameSettingsField.ContactShadows,
        UnityEngine.Rendering.HighDefinition.FrameSettingsField.ScreenSpaceShadows,
        UnityEngine.Rendering.HighDefinition.FrameSettingsField.Shadowmask,
    };
    static readonly UnityEngine.Rendering.HighDefinition.FrameSettingsField[] FullbrightAoFields =
    {
        UnityEngine.Rendering.HighDefinition.FrameSettingsField.SSAO,
        UnityEngine.Rendering.HighDefinition.FrameSettingsField.SSGI,
    };

    sealed class SavedCameraOverrides
    {
        public readonly UnityEngine.Rendering.HighDefinition.HDAdditionalCameraData Hd;
        public readonly bool WasCustom;
        public readonly Dictionary<UnityEngine.Rendering.HighDefinition.FrameSettingsField, (bool WasMasked, bool WasEnabled)> Fields = new();
        public SavedCameraOverrides(UnityEngine.Rendering.HighDefinition.HDAdditionalCameraData hd) => (Hd, WasCustom) = (hd, hd.customRenderingSettings);
    }

    static List<SavedCameraOverrides> ApplyCameraDisable(UnityEngine.Rendering.HighDefinition.FrameSettingsField[] fields)
    {
        var saved = new List<SavedCameraOverrides>();
        foreach (var o in UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<UnityEngine.Rendering.HighDefinition.HDAdditionalCameraData>()))
        {
            if (o.TryCast<UnityEngine.Rendering.HighDefinition.HDAdditionalCameraData>() is not { } hd) continue;
            var rec = new SavedCameraOverrides(hd);
            var mask = hd.renderingPathCustomFrameSettingsOverrideMask;
            foreach (var f in fields)
            {
                rec.Fields[f] = (mask.mask[(uint)f], hd.renderingPathCustomFrameSettings.IsEnabled(f));
                mask.mask[(uint)f] = true;
                hd.renderingPathCustomFrameSettings.SetEnabled(f, false);
            }
            hd.renderingPathCustomFrameSettingsOverrideMask = mask;
            hd.customRenderingSettings = true;
            saved.Add(rec);
        }
        return saved;
    }

    static void RestoreCameraDisable(List<SavedCameraOverrides> saved)
    {
        foreach (var rec in saved)
        {
            if (rec.Hd == null) continue;
            var mask = rec.Hd.renderingPathCustomFrameSettingsOverrideMask;
            foreach (var (f, (wasMasked, wasEnabled)) in rec.Fields)
            {
                mask.mask[(uint)f] = wasMasked;
                rec.Hd.renderingPathCustomFrameSettings.SetEnabled(f, wasEnabled);
            }
            rec.Hd.renderingPathCustomFrameSettingsOverrideMask = mask;
            rec.Hd.customRenderingSettings = rec.WasCustom;
        }
        saved.Clear();
    }

    // Lights whose shadows are off, with what they had, to give it back exactly.
    static readonly List<(Light Light, LightShadows Was)> shadowless = new();
    static List<SavedCameraOverrides> shadowCameras = new();
    static bool shadowsOff;

    static void ToggleShadows() => Ui.Guard("Shadows", () =>
    {
        if (shadowsOff)
        {
            foreach (var (light, was) in shadowless)
                if (light != null)
                {
                    light.GetComponent<UnityEngine.Rendering.HighDefinition.HDAdditionalLightData>()?.EnableShadows(true);
                    light.shadows = was;
                }
            shadowless.Clear();
            RestoreCameraDisable(shadowCameras);
            shadowsOff = false;
            DesignEditor.Instance?.Say("Shadows back on.", 3);
            Plugin.ModLog.LogInfo("Shadows back on");
            return;
        }
        foreach (var o in UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<Light>()))
            if (o.TryCast<Light>() is { } light && light.shadows != LightShadows.None)
            {
                shadowless.Add((light, light.shadows));
                light.GetComponent<UnityEngine.Rendering.HighDefinition.HDAdditionalLightData>()?.EnableShadows(false);
                light.shadows = LightShadows.None;
            }
        shadowCameras = ApplyCameraDisable(ShadowFields);
        shadowsOff = true;
        DesignEditor.Instance?.Say($"Shadows off ({shadowless.Count} lights, {shadowCameras.Count} cameras). Press {Keybinds.Shown("shadows")} to restore.", 3);
        Plugin.ModLog.LogInfo($"Shadows off on {shadowless.Count} lights and {shadowCameras.Count} HDRP cameras (ShadowMaps/ContactShadows/ScreenSpaceShadows disabled)");
    });

    /// A new light lights what the sun lights: the same light layers (HDRP lights only reach objects on their layers,
    /// and a new light starts on the default one). Returns its HDRP settings.
    static UnityEngine.Rendering.HighDefinition.HDAdditionalLightData LikeTheSun(Light light, Light sun)
    {
        light.cullingMask = sun.cullingMask;
        light.renderingLayerMask = sun.renderingLayerMask;
        var hd = light.GetComponent<UnityEngine.Rendering.HighDefinition.HDAdditionalLightData>() ?? light.gameObject.AddComponent<UnityEngine.Rendering.HighDefinition.HDAdditionalLightData>();
        if (sun.GetComponent<UnityEngine.Rendering.HighDefinition.HDAdditionalLightData>() is { } sunHd) hd.lightlayersMask = sunHd.lightlayersMask;
        // Not a sun in the sky: the sky dims a directional light near the horizon and blacks it out below it (so light
        // from below, from the sides and back did nearly nothing). Ours light the vehicle at full strength from anywhere.
        hd.interactsWithSky = false;
        return hd;
    }

    /// How many directional lights the renderer draws at once (lights past it are left out), 16 if it won't say.
    static int MaxDirectional()
    {
        try
        {
            if (UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline?.TryCast<UnityEngine.Rendering.HighDefinition.HDRenderPipelineAsset>() is { } asset)
                return asset.currentPlatformRenderPipelineSettings.lightLoopSettings.maxDirectionalLightsOnScreen;
        }
        catch (Exception ex) { Plugin.ModLog.LogWarning($"Fullbright: couldn't read the directional light limit: {ex.Message}"); }
        return 16;
    }

    static float SunLux(Light sun) => sun.GetComponent<UnityEngine.Rendering.HighDefinition.HDAdditionalLightData>() is { } hd ? hd.intensity : sun.intensity;

    /// The brightest directional light that isn't one of ours.
    static Light? Sun()
    {
        Light? sun = null;
        foreach (var o in UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<Light>()))
            if (o.TryCast<Light>() is { } light && light.type == LightType.Directional && !light.name.StartsWith("Quality of Life") && (sun == null || light.intensity > sun.intensity)) sun = light;
        return sun;
    }

    // ---------- fullbright (F7) ----------

    static readonly List<GameObject> fills = new();
    static GameObject? fullbrightVolumeObj;
    static UnityEngine.Rendering.HighDefinition.IndirectLightingController? fullbrightIndirect;
    static List<SavedCameraOverrides> fullbrightCameras = new();
    static (Light Sun, float WasIntensity, UnityEngine.Rendering.HighDefinition.HDAdditionalLightData? Hd, float WasHdIntensity)? dimmedSun;
    static bool fullbrightShadows; // whether fullbright turned the shadows off (then it turns them back on)
    internal static bool FullbrightOn { get { fills.RemoveAll(f => f == null); return fills.Count > 0 || fullbrightVolumeObj != null; } }
    static float FillShare => Math.Clamp((Plugin.FullbrightPercent?.Value ?? 25f) / 100f, 0.01f, 2f);
    // From every side and every corner: 14 lights surrounding the vehicle evenly.
    static readonly Vector3[] FillFrom = new[] { Vector3.down, Vector3.up, Vector3.left, Vector3.right, Vector3.forward, Vector3.back }
        .Concat(Enumerable.Range(0, 8).Select(i => new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1).normalized)).ToArray();

    /// Live update when the user moves the Fullbright (%) slider in Mod Options or Drawing Studio.
    internal static void RefreshFullbright()
    {
        if (!FullbrightOn) return;
        if (fullbrightIndirect != null)
            fullbrightIndirect.indirectDiffuseLightingMultiplier.value = 1.8f + 4.2f * FillShare;
        fillsAt = -10;
        PlaceFills();
    }

    static void FillBrightness() => RefreshFullbright();

    static void DisableFullbright(bool announce)
    {
        foreach (var f in fills) if (f != null) UnityEngine.Object.Destroy(f);
        fills.Clear();
        if (fullbrightVolumeObj != null) UnityEngine.Object.Destroy(fullbrightVolumeObj);
        fullbrightVolumeObj = null;
        fullbrightIndirect = null;
        RestoreCameraDisable(fullbrightCameras);
        if (dimmedSun is { } ds && ds.Sun != null)
        {
            if (ds.Hd != null) ds.Hd.intensity = ds.WasHdIntensity;
            ds.Sun.intensity = ds.WasIntensity;
        }
        dimmedSun = null;
        if (fullbrightShadows && shadowsOff) ToggleShadows();
        fullbrightShadows = false;
        if (announce) DesignEditor.Instance?.Say("Fullbright off", 2);
    }

    /// True uniform shadowless fullbright: disables all shadows + SSAO/SSGI, balances directional sun glare,
    /// boosts omnidirectional HDRP indirect diffuse ambient lighting, and surrounds the vehicle with 14 soft fill lights.
    internal static void ToggleFullbright() => Ui.Guard("Fullbright", () =>
    {
        fills.RemoveAll(f => f == null); // gone with a scene change
        if (FullbrightOn)
        {
            DisableFullbright(announce: true);
            return;
        }
        var sun = Sun();
        if (sun == null) { DesignEditor.Instance?.Say("Fullbright: no sun light found in this scene.", 3); return; }
        float baseSunLux = SunLux(sun);

        if (!shadowsOff)
        {
            ToggleShadows();
            fullbrightShadows = true;
        }
        fullbrightCameras = ApplyCameraDisable(FullbrightAoFields);

        // Soften the directional sun to 15% so the sun-facing side doesn't blow out compared to the opposite side.
        var sunHd = sun.GetComponent<UnityEngine.Rendering.HighDefinition.HDAdditionalLightData>();
        dimmedSun = (sun, sun.intensity, sunHd, sunHd != null ? sunHd.intensity : sun.intensity);
        if (sunHd != null) sunHd.intensity = dimmedSun.Value.WasHdIntensity * 0.15f;
        else sun.intensity = dimmedSun.Value.WasIntensity * 0.15f;

        // Global HDRP ambient boost so interiors, crevices, wheel wells, and undersides are evenly lit.
        try
        {
            var volGo = new GameObject("Quality of Life fullbright volume");
            var vol = volGo.AddComponent<UnityEngine.Rendering.Volume>();
            vol.isGlobal = true;
            vol.priority = 10000f;
            var profile = ScriptableObject.CreateInstance<UnityEngine.Rendering.VolumeProfile>();
            var ind = profile.Add<UnityEngine.Rendering.HighDefinition.IndirectLightingController>(true);
            ind.indirectDiffuseLightingMultiplier.overrideState = true;
            ind.indirectDiffuseLightingMultiplier.value = 1.8f + 4.2f * FillShare;
            vol.profile = profile;
            fullbrightVolumeObj = volGo;
            fullbrightIndirect = ind;
        }
        catch (Exception ex) { Plugin.ModLog.LogWarning($"Fullbright ambient volume skipped: {ex.Message}"); }

        // 14 shadowless point fill lights surrounding the vehicle for even diffuse lighting on every face.
        foreach (var dir in FillFrom)
        {
            var go = new GameObject("Quality of Life fill light");
            var light = go.AddComponent<Light>();
            light.type = LightType.Point;
            light.color = Color.white;
            light.shadows = LightShadows.None;
            var hd = LikeTheSun(light, sun);
            hd.EnableShadows(false);
            hd.affectSpecular = false; // avoid 14 white specular dots on glossy paint
            light.shadows = LightShadows.None;
            fills.Add(go);
        }
        fillsAt = -10;
        PlaceFills();
        DesignEditor.Instance?.Say($"Fullbright on ({MathF.Round(FillShare * 100)}%, no shadows/AO; {Keybinds.Shown("fullbright")} to turn off).", 3);
        Plugin.ModLog.LogInfo($"Fullbright on: {fills.Count} fill lights + ambient {1.8f + 4.2f * FillShare:0.0}x, sun dimmed 15% of {baseSunLux:0} lux, SSAO/SSGI/shadows off");
    });

    static float fillsAt = -10;

    /// Positions the 14 fill lights evenly around the vehicle (3× radius + 4 m away) and scales candela = lux × d².
    static void PlaceFills()
    {
        fills.RemoveAll(f => f == null);
        if (fills.Count == 0 || Time.unscaledTime - fillsAt < 2) return;
        fillsAt = Time.unscaledTime;
        var sun = dimmedSun?.Sun ?? Sun();
        if (sun == null || VehicleBounds() is not { } box) return;
        float baseLux = dimmedSun?.WasHdIntensity ?? SunLux(sun);
        float radius = Math.Max(0.5f, box.extents.magnitude), distance = 3f * radius + 4f;
        float candela = baseLux * (0.2f + 0.65f * FillShare) * distance * distance;
        for (int i = 0; i < fills.Count && i < FillFrom.Length; i++)
        {
            fills[i].transform.position = box.center - FillFrom[i] * distance;
            fills[i].GetComponent<Light>().range = 4f * (distance + radius);
            fills[i].GetComponent<UnityEngine.Rendering.HighDefinition.HDAdditionalLightData>()?.SetIntensity(candela, UnityEngine.Rendering.LightUnit.Candela);
        }
    }

    /// The box round every part of the vehicle being edited, measured at most once a second (every part's renderers:
    /// not cheap on a big tank), shared by the fill lights and the plain backdrop.
    internal static Bounds? VehicleBounds() => Boxes().All;

    /// The same without the antennas: the vehicle's own size, as measured.
    internal static Bounds? BodyBounds() => Boxes().Body;

    static IntPtr clearanceOwner;
    static float clearanceAt = -10;
    static string? clearanceCached;
    static (IntPtr Target, int Gen, int Undo) clearancePartsKey = (IntPtr.Zero, -1, -1);
    static readonly List<Sprocket.Vehicles.VehicleObject> clearanceHullParts = new();
    static readonly List<Sprocket.Vehicles.VehicleObject> clearanceTrackParts = new();
    static (IntPtr Target, int Gen, int Undo, int YStamp) clearanceKey = (IntPtr.Zero, -1, -1, 0);

    /// #3: Live ground clearance readout (lowest hull belly minus lowest track/wheel point, cached by scene gen/undo/Y-stamp).
    internal static string? GroundClearanceText()
    {
        var editor = DesignEditor.Instance;
        var target = editor?.Core?.Target?.Pointer ?? IntPtr.Zero;
        if (target == IntPtr.Zero) return null;
        if (clearanceOwner == target && Time.unscaledTime - clearanceAt < 0.5f) return clearanceCached;
        clearanceOwner = target;
        clearanceAt = Time.unscaledTime;

        int gen = VehicleSceneCache.Generation;
        int undo = editor?.VehicleUndoCount ?? -1;
        if (clearancePartsKey != (target, gen, undo))
        {
            clearancePartsKey = (target, gen, undo);
            clearanceHullParts.Clear();
            clearanceTrackParts.Clear();
            static bool UnderTurretRing(Sprocket.Vehicles.VehicleObject p)
            {
                var cur = p.GetComponent<Sprocket.Vehicles.VehicleTransform>()?.Parent?.VehicleObject;
                for (int guard = 0; cur != null && guard < 32; guard++)
                {
                    if (cur.GUID == Conversion.RingGuid) return true;
                    cur = cur.GetComponent<Sprocket.Vehicles.VehicleTransform>()?.Parent?.VehicleObject;
                }
                return false;
            }
            foreach (var part in editor!.AllParts())
            {
                if (part == null) continue;
                bool isTrack = DesignEditor.Each(part.Components).Any(c => c?.GetIl2CppType().Namespace == "Sprocket.Vehicles.Tracks");
                if (isTrack) { clearanceTrackParts.Add(part); continue; }
                if (part.GUID == Conversion.CompartmentGuid && !UnderTurretRing(part))
                    clearanceHullParts.Add(part);
            }
        }

        var stamp = new HashCode();
        for (int i = 0; i < clearanceHullParts.Count; i++)
        {
            var p = clearanceHullParts[i];
            if (p == null) continue;
            stamp.Add((int)MathF.Round(p.transform.position.y * 1000f));
            stamp.Add((int)MathF.Round(p.transform.lossyScale.y * 1000f));
        }
        for (int i = 0; i < clearanceTrackParts.Count; i++)
        {
            var p = clearanceTrackParts[i];
            if (p == null) continue;
            stamp.Add((int)MathF.Round(p.transform.position.y * 1000f));
            stamp.Add((int)MathF.Round(p.transform.lossyScale.y * 1000f));
        }
        var fullKey = (target, gen, undo, stamp.ToHashCode());
        if (clearanceKey == fullKey) return clearanceCached;
        clearanceKey = fullKey;

        float hullMinY = float.PositiveInfinity, trackMinY = float.PositiveInfinity;
        var aerials = AntennaRenderers();
        for (int i = 0; i < clearanceHullParts.Count; i++)
        {
            var part = clearanceHullParts[i];
            if (part == null) continue;
            foreach (var r in VehicleSceneCache.GetRenderers(part.gameObject))
            {
                if (r == null || aerials.Contains(r.Pointer) || !r.gameObject.activeInHierarchy || !GeometryRenderer(r) || !Drawn(r)) continue;
                hullMinY = Math.Min(hullMinY, WorldBox(r).min.y);
            }
        }
        for (int i = 0; i < clearanceTrackParts.Count; i++)
        {
            var part = clearanceTrackParts[i];
            if (part == null) continue;
            foreach (var r in VehicleSceneCache.GetRenderers(part.gameObject))
            {
                if (r == null || aerials.Contains(r.Pointer) || !r.gameObject.activeInHierarchy || !GeometryRenderer(r) || !Drawn(r)) continue;
                trackMinY = Math.Min(trackMinY, WorldBox(r).min.y);
            }
        }
        clearanceCached = FeedbackQolMath.TryGroundClearanceMm(hullMinY, trackMinY, out float mm)
            ? FeedbackQolMath.FormatGroundClearance(mm)
            : null;
        return clearanceCached;
    }

    static (Bounds? All, Bounds? Body) Boxes()
    {
        var target = DesignEditor.Instance?.Core?.Target?.Pointer ?? IntPtr.Zero;
        if (vehicleBoxOwner == target && Time.unscaledTime - vehicleBoxAt < 1) return vehicleBox;
        vehicleBoxOwner = target;
        vehicleBoxAt = Time.unscaledTime;
        var aerials = AntennaRenderers();
        var counted = new HashSet<IntPtr>();
        Bounds? all = null, body = null;
        foreach (var part in DesignEditor.Instance?.AllParts() ?? Enumerable.Empty<Sprocket.Vehicles.VehicleObject>())
            foreach (var r in part.GetComponentsInChildren<Renderer>())
            {
                if (!counted.Add(r.Pointer) || !r.gameObject.activeInHierarchy || !GeometryRenderer(r) || !Drawn(r)) continue;
                var b = WorldBox(r);
                all = Grow(all, b);
                if (!aerials.Contains(r.Pointer)) body = Grow(body, b);
            }
        return vehicleBox = (all, body);
    }

    // Each mesh's points, read once (a copy costs about 30 ms for a whole tank) and again when the mesh changes.
    static readonly Dictionary<IntPtr, (int Count, Bounds Local, Vector3[] Points)> meshPoints = new();

    /// A renderer's box in the world from its mesh's points. The renderer's own box is its mesh's box turned with the part,
    /// and for a plate on a slant that stands far taller than the plate: a tank 2.96 m tall measured 3.90 m.
    internal static Bounds WorldBox(Renderer r)
    {
        var mesh = r.TryCast<MeshRenderer>() != null ? r.GetComponent<MeshFilter>()?.sharedMesh : null;
        if (mesh == null || !mesh.isReadable || mesh.vertexCount == 0) return r.bounds;
        int count = mesh.vertexCount;
        var local = mesh.bounds;
        if (!meshPoints.TryGetValue(mesh.Pointer, out var cached) || cached.Count != count || cached.Local != local)
        {
            if (meshPoints.Count > 5000) meshPoints.Clear(); // shortcut: edits leave old meshes behind; fine for one vehicle at a time
            meshPoints[mesh.Pointer] = cached = (count, local, mesh.vertices);
        }
        var m = r.transform.localToWorldMatrix;
        float x0 = float.MaxValue, y0 = float.MaxValue, z0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue, z1 = float.MinValue;
        bool any = false;
        foreach (var p in cached.Points)
        {
            float x = m.m00 * p.x + m.m01 * p.y + m.m02 * p.z + m.m03, y = m.m10 * p.x + m.m11 * p.y + m.m12 * p.z + m.m13, z = m.m20 * p.x + m.m21 * p.y + m.m22 * p.z + m.m23;
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z)) continue;
            any = true;
            x0 = Math.Min(x0, x); y0 = Math.Min(y0, y); z0 = Math.Min(z0, z); x1 = Math.Max(x1, x); y1 = Math.Max(y1, y); z1 = Math.Max(z1, z);
        }
        return any ? new Bounds(new Vector3((x0 + x1) / 2, (y0 + y1) / 2, (z0 + z1) / 2), new Vector3(x1 - x0, y1 - y0, z1 - z0)) : r.bounds;
    }

    /// True for mesh geometry renderers (excludes particles, trails, and line renderers from bounds).
    internal static bool GeometryRenderer(Renderer r) =>
        r.TryCast<MeshRenderer>() != null || r.TryCast<SkinnedMeshRenderer>() != null;

    /// Drawn: switched on, and not a shadow-only stand-in. The others have a size too but aren't seen, so they count in
    /// no measurement.
    internal static bool Drawn(Renderer r) => r.enabled && r.shadowCastingMode != UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly;

    /// Once per orthographic view: which renderer sets each side of the measured box, and anything drawn close by that
    /// isn't part of the vehicle (so a measurement that doesn't fit what's on screen can be told apart).
    static void LogMeasuredBox(Bounds box)
    {
        var aerials = AntennaRenderers();
        var own = new HashSet<IntPtr>();
        var counted = new List<Renderer>();
        foreach (var part in DesignEditor.Instance?.AllParts() ?? Enumerable.Empty<Sprocket.Vehicles.VehicleObject>())
            foreach (var r in part.GetComponentsInChildren<Renderer>(true))
                if (own.Add(r.Pointer) && GeometryRenderer(r) && Drawn(r) && r.gameObject.activeInHierarchy && !aerials.Contains(r.Pointer)) counted.Add(r);
        if (counted.Count == 0) return;
        var boxes = counted.ToDictionary(r => r.Pointer, WorldBox);
        string Say(Renderer r) { var b = boxes.TryGetValue(r.Pointer, out var own) ? own : r.bounds; return $"{(r.transform.parent != null ? r.transform.parent.name + "/" : "")}{r.name} {b.min:F2}..{b.max:F2}"; }
        var sides = new (string Side, Func<Renderer, float> By, bool Low)[]
        {
            ("left", r => boxes[r.Pointer].min.x, true), ("right", r => boxes[r.Pointer].max.x, false), ("bottom", r => boxes[r.Pointer].min.y, true),
            ("top", r => boxes[r.Pointer].max.y, false), ("back", r => boxes[r.Pointer].min.z, true), ("front", r => boxes[r.Pointer].max.z, false),
        };
        var near = new Bounds(box.center, box.size + Vector3.one);
        var others = new List<string>();
        foreach (var o in UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<Renderer>()))
            if (o.TryCast<Renderer>() is { } r && !own.Contains(r.Pointer) && Drawn(r) && near.Intersects(r.bounds) && others.Count < 12) others.Add(Say(r));
        Plugin.ModLog.LogInfo($"Measurements: box {box.min:F2}..{box.max:F2} from {counted.Count} renderers ({own.Count - counted.Count} of the vehicle's not counted: off, shadow only or antennas); " +
                              string.Join("; ", sides.Select(s => $"{s.Side} {Say(s.Low ? counted.OrderBy(s.By).First() : counted.OrderByDescending(s.By).First())}")) +
                              $". Drawn nearby, not the vehicle's: {(others.Count > 0 ? string.Join("; ", others) : "nothing")}");
    }

    static Bounds Grow(Bounds? box, Bounds b)
    {
        if (box is not { } grown) return b;
        grown.Encapsulate(b);
        return grown;
    }

    static (IntPtr Target, int Gen, int Undo) antennaCacheKey = (IntPtr.Zero, -1, -1);
    static HashSet<IntPtr> antennaCache = new();

    /// The antennas' renderers: a whip metres tall is left out of the vehicle's measured size (and off the drawing sheet).
    /// The game's antenna parts, and anything else standing up tall and thin (a decorative whip, or one built from an
    /// add-on): over AntennaTall high and under AntennaThin across both ways.
    internal static HashSet<IntPtr> AntennaRenderers()
    {
        var editor = DesignEditor.Instance;
        var target = editor?.Core?.Target?.Pointer ?? IntPtr.Zero;
        int gen = VehicleSceneCache.Generation;
        int undo = editor?.VehicleUndoCount ?? -1;
        if (target != IntPtr.Zero && antennaCacheKey == (target, gen, undo))
            return antennaCache;
        var found = new HashSet<IntPtr>();
        foreach (var part in editor?.AllParts() ?? Enumerable.Empty<Sprocket.Vehicles.VehicleObject>())
        {
            bool antenna = DesignEditor.Each(part.Components).Any(c => c?.TryCast<Sprocket.Vehicles.RadioSystems.Antenna>() != null);
            foreach (var r in VehicleSceneCache.GetRenderers(part.gameObject))
            {
                if (r == null || !GeometryRenderer(r)) continue;
                var size = WorldBox(r).size;
                if (antenna || (size.y > AntennaTall && size.x < AntennaThin && size.z < AntennaThin)) found.Add(r.Pointer);
            }
        }
        antennaCache = found;
        antennaCacheKey = (target, gen, undo);
        return found;
    }

    const float AntennaTall = 0.5f, AntennaThin = 0.08f; // metres

    // ---------- mouse flashlight (F6) ----------

    static GameObject? flashlight;
    static Light? flashLight;
    static UnityEngine.Rendering.HighDefinition.HDAdditionalLightData? flashHd;
    static float flashLux;
    static float FlashShare => (Plugin.FlashlightPercent?.Value ?? 80) / 100f; // of the sun's light, landing on what the mouse points at

    static void ToggleFlashlight() => Ui.Guard("Flashlight", () =>
    {
        if (flashlight != null)
        {
            UnityEngine.Object.Destroy(flashlight);
            flashlight = null;
            DesignEditor.Instance?.Say("Flashlight off", 2);
            return;
        }
        var sun = Sun();
        if (sun == null) { DesignEditor.Instance?.Say("Flashlight: no sun light found in this scene.", 3); return; }
        flashlight = new GameObject("Quality of Life flashlight");
        flashLight = flashlight.AddComponent<Light>();
        flashLight.type = LightType.Spot;
        flashLight.spotAngle = 40;
        flashLight.color = sun.color;
        flashLight.useColorTemperature = sun.useColorTemperature;
        flashLight.colorTemperature = sun.colorTemperature;
        flashLight.shadows = LightShadows.None;
        flashHd = LikeTheSun(flashLight, sun);
        flashHd.EnableShadows(false);
        flashLight.shadows = LightShadows.None;
        flashLux = SunLux(sun);
        AimFlashlight();
        DesignEditor.Instance?.Say($"Flashlight on — aims at your cursor ({Keybinds.Shown("flashlight")} to turn off).", 3);
        Plugin.ModLog.LogInfo($"Flashlight on ({FlashShare:P0} of the sun's {flashLux:0} lux where it lands)");
    });

    /// From the camera along the mouse, as strong as needed to put a set share of the sun's light on what it hits
    /// (candela = lux × distance²), so it's as bright near or far.
    static void AimFlashlight()
    {
        if (flashlight == null || flashLight == null || flashHd == null) return;
        var cam = Camera.main;
        if (cam == null) return;
        var ray = Mouse.current is { } mouse ? cam.ScreenPointToRay(mouse.position.ReadValue()) : cam.ViewportPointToRay(new Vector3(0.5f, 0.5f, 0));
        float distance = Physics.Raycast(ray, out var hit, 2000f) ? hit.distance : float.MaxValue;
        if (distance == float.MaxValue) distance = (orbit?.TargetDistance ?? 10) + (ortho && orthoWhole ? PullBack : 0);
        var from = ray.origin;
        if (ortho)
        {
            // The orthographic camera stands far back: shine from where a normal view would, or the beam covers everything.
            float near = Math.Max(0.5f, orbit?.TargetDistance ?? 10);
            if (distance > near) { from += ray.direction * (distance - near); distance = near; }
        }
        flashlight.transform.SetPositionAndRotation(from, Quaternion.LookRotation(ray.direction));
        flashLight.range = distance * 1.5f + 5;
        flashHd.SetIntensity(flashLux * FlashShare * distance * distance, UnityEngine.Rendering.LightUnit.Candela);
    }

    // ---------- orthographic view ----------

    static bool ortho, orthoWhole = true, orthoLock = true, orthoLogged;
    static int arrowDraws; // since orthographic view went on or off: the size is logged once it has settled
    static float orthoZoom = 1; // on top of the orbit distance, which stops at the game's closest zoom
    static float? farBefore;
    static Camera? orthoOwner;
    static bool originalOrthographic;
    static float originalOrthoSize;
    const float PullBack = 100; // metres the camera steps back in orthographic view, so it never cuts into the vehicle
    static Sprocket.OrbitalMovementController? orbit;

    /// The editor closed: back to the game's own camera, so orthographic view doesn't carry into another screen.
    internal static void LeftEditor() => Ui.Guard("Orthographic view", () =>
    {
        sessions.Clear();
        transformHistory.Clear();
        if (ortho) ToggleOrtho();
        RestoreCloseZoom();
        RestoreHalfGrid();
        Hotkeys.LeftEditor();
        Ui.LeftEditor();
        vehicleBoxAt = -1;
        vehicleBoxOwner = IntPtr.Zero;
        vehicleBox = default;
        antennaCache.Clear();
        antennaCacheKey = (IntPtr.Zero, -1, -1);
        clearanceHullParts.Clear();
        clearanceTrackParts.Clear();
        clearancePartsKey = (IntPtr.Zero, -1, -1);
        clearanceKey = (IntPtr.Zero, -1, -1, 0);
        clearanceOwner = IntPtr.Zero;
        clearanceAt = -10;
        clearanceCached = null;
        ResetPrecisionCaches();
        if (FullbrightOn) DisableFullbright(announce: false);
        if (shadowsOff) ToggleShadows();
        if (flashlight != null) UnityEngine.Object.Destroy(flashlight);
        flashlight = null; flashLight = null; flashHd = null;
        orbit = null;
    });

    static void ToggleOrtho()
    {
        ortho = !ortho;
        arrowDraws = 0;
        measuresLogged = false;
        if (!ortho) { held = null; PutCameraBack(); }
        DesignEditor.Instance?.Say(ortho ? $"Orthographic view ON ({Keybinds.Shown("ortho")} to exit)." : "Orthographic view OFF.", 3);
        Plugin.ModLog.LogInfo($"Orthographic view {(ortho ? "on" : "off")}");
    }

    /// Perspective again, where the game put the camera, with its own far cut.
    static void PutCameraBack()
    {
        var cam = orthoOwner;
        if (cam != null)
        {
            cam.orthographic = originalOrthographic;
            cam.orthographicSize = originalOrthoSize;
            if (orbit != null) cam.transform.SetPositionAndRotation(orbit.AppliedPosition, orbit.AppliedRotation);
        }
        Backdrop(cam, plain: false);
        if (farBefore is { } far && cam != null) cam.farClipPlane = far;
        farBefore = null;
        Ground(cam, default, hide: false);
        Floor(hide: false);
        Fog(off: false);
        ArrowObserversBack();
        orthoOwner = null;
    }

    // The spawn pad and ground under the vehicle, hidden in orthographic view (the vehicle alone, as a drawing shows it).
    static readonly List<Renderer> floorHidden = new();
    static readonly List<Terrain> terrainHidden = new();
    static float floorAt = -10;
    static bool floorLogged;

    internal static void Floor(bool hide)
    {
        if (!hide)
        {
            foreach (var r in floorHidden) if (r != null) r.enabled = true;
            foreach (var t in terrainHidden) if (t != null) t.enabled = true;
            floorHidden.Clear();
            terrainHidden.Clear();
            floorAt = -10;
            floorLogged = false;
            return;
        }
        // Looked at again every 2 s: a reload brings the pad back.
        if (Time.unscaledTime - floorAt < 2) return;
        floorAt = Time.unscaledTime;
        var own = new HashSet<IntPtr>();
        Bounds? vehicle = null;
        foreach (var part in DesignEditor.Instance?.AllParts() ?? Enumerable.Empty<Sprocket.Vehicles.VehicleObject>())
            foreach (var r in part.GetComponentsInChildren<Renderer>())
            {
                own.Add(r.Pointer);
                // Only what's seen sets the vehicle's bottom: an unseen renderer lower down left the pad's blocks showing.
                if (Drawn(r)) vehicle = Grow(vehicle, WorldBox(r));
            }
        if (vehicle is not { } box) return;
        // Anything not of the vehicle, under its footprint and low: lying under it (the ground, the pad's deck) or standing
        // round its bottom (the pad's blocks and rails beside the tracks). Not the editor's own handles.
        int before = floorHidden.Count;
        var left = new List<string>();
        foreach (var o in UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<Renderer>()))
        {
            if (o.TryCast<Renderer>() is not { } r || !r.enabled || own.Contains(r.Pointer) || r.GetComponentInParent<Sprocket.Vehicles.VehicleObject>() != null) continue;
            var b = r.bounds;
            if (!(b.min.x < box.max.x && b.max.x > box.min.x && b.min.z < box.max.z && b.max.z > box.min.z) || b.max.y < box.min.y - 5 || b.min.y > box.min.y + 1) continue;
            bool handle = r.gameObject.layer == 5; // UI
            for (var t = r.transform; t != null && !handle; t = t.parent) handle = t.name.IndexOf("gizmo", StringComparison.OrdinalIgnoreCase) >= 0 || t.name.IndexOf("handle", StringComparison.OrdinalIgnoreCase) >= 0;
            bool low = b.max.y <= box.min.y + 0.25f || (b.min.y <= box.min.y + 0.3f && b.max.y <= box.min.y + 0.4f * box.size.y);
            if (low && !handle)
            {
                r.enabled = false;
                floorHidden.Add(r);
            }
            else if (left.Count < 10) left.Add($"{r.gameObject.name} ({b.min.y - box.min.y:0.00} to {b.max.y - box.min.y:0.00} m above the vehicle's bottom{(handle ? ", a handle" : "")})");
        }
        foreach (var t in Terrain.activeTerrains)
            if (t != null && t.enabled) { t.enabled = false; terrainHidden.Add(t); }
        if (floorHidden.Count > before || !floorLogged)
        {
            floorLogged = true;
            Plugin.ModLog.LogInfo($"Orthographic view: hid the floor and pad: {string.Join(", ", floorHidden.Where(r => r != null).Select(r => r.gameObject.name).Distinct())}; terrains {terrainHidden.Count}" +
                                  (left.Count > 0 ? $"; left low under the vehicle: {string.Join(", ", left)}" : ""));
        }
    }

    // The ground, hidden while looking from below: by its layer, or by its own renderers if a vehicle part shares the
    // layer (then hiding the layer would hide the part too).
    static int? groundLayer;
    static int maskBefore;
    static bool groundTried;
    static readonly List<Renderer> groundHidden = new();

    static void Ground(Camera? cam, Vector3 at, bool hide)
    {
        if (!hide)
        {
            if (groundLayer != null && cam != null) cam.cullingMask = maskBefore;
            groundLayer = null;
            foreach (var r in groundHidden) if (r != null) r.enabled = true;
            groundHidden.Clear();
            groundTried = false;
            return;
        }
        if (cam == null || groundTried) return;
        groundTried = true;
        // The first thing under the point in view that isn't part of the vehicle.
        Collider? ground = null;
        foreach (var hit in Physics.RaycastAll(at + Vector3.up * 50, Vector3.down, 1000f).OrderBy(h => h.distance))
            if (hit.collider != null && hit.collider.GetComponentInParent<Sprocket.Vehicles.VehicleObject>() == null) { ground = hit.collider; break; }
        if (ground == null) { Plugin.ModLog.LogInfo("View from below: found no ground under the vehicle"); return; }
        int layer = ground.gameObject.layer;
        bool shared = DesignEditor.Instance?.AllParts().Any(p => p.GetComponentsInChildren<Renderer>().Any(r => r.gameObject.layer == layer)) == true;
        if (!shared)
        {
            maskBefore = cam.cullingMask;
            cam.cullingMask &= ~(1 << layer);
            groundLayer = layer;
        }
        else
            foreach (var r in ground.GetComponentsInChildren<Renderer>().Concat(ground.GetComponentsInParent<Renderer>()))
                if (r.enabled) { r.enabled = false; groundHidden.Add(r); }
        Plugin.ModLog.LogInfo($"View from below: hiding the ground '{ground.gameObject.name}' " +
                              (shared ? $"({groundHidden.Count} of its renderers; a vehicle part shares its layer {layer})" : $"(layer {layer})"));
    }

    /// Each time the game's orbit camera places itself: in orthographic view the view is the size a perspective view
    /// shows at the orbit distance (zooming still works; the ground doesn't count), and, with "see the whole vehicle",
    /// the camera steps back along its view so its near cut never slices into the vehicle. An orthographic view looks
    /// the same from any distance. Set from the game's own position every time, so nothing adds up.
    [HarmonyPostfix, HarmonyPatch(typeof(Sprocket.OrbitalMovementController), nameof(Sprocket.OrbitalMovementController.ApplyInputs))]
    static void OrthoCamera(Sprocket.OrbitalMovementController __instance) => Ui.Guard("Orthographic view", () =>
    {
        if (DrawingSheet.Capturing || PhotoShot.Capturing) return;
        var cam = Camera.main;
        if (orthoOwner is not null && (orthoOwner == null || orthoOwner.Pointer != cam?.Pointer)) PutCameraBack();
        orbit = __instance;
        CloseZoom(__instance);
        if (!ortho) return;
        if (cam == null) return;
        if (orthoOwner == null)
        {
            orthoOwner = cam;
            originalOrthographic = cam.orthographic;
            originalOrthoSize = cam.orthographicSize;
        }
        if (!orthoLogged)
        {
            orthoLogged = true;
            Plugin.ModLog.LogInfo($"Orthographic view: orbit distance {__instance.Distance:0.00} m, camera {Vector3.Distance(cam.transform.position, __instance.AppliedPosition):0.000} m from where the orbit put it");
        }
        cam.orthographic = true;
        Floor(hide: true);
        Fog(off: true);
        // Sized by the zoom the player set (the target distance), not the distance the orbit is at right now: that one
        // moves a little every frame as the camera keeps out of parts, and would shake the view.
        cam.orthographicSize = Math.Max(0.005f, __instance.TargetDistance * MathF.Tan(cam.fieldOfView * MathF.PI / 360) / orthoZoom);
        float back = orthoWhole ? PullBack : 0;
        // Where the orbit is heading: it only changes when the player turns the camera, not while it's still easing.
        var aim = __instance.TargetRotation * Vector3.forward;
        if (held != null && Vector3.Angle(aim, heldAim) > 2) held = null; // the player orbited: back to snapping
        if (orthoLock || held != null)
        {
            // A view picked with Numpad 1 / 3 / 7, else the straight view nearest to where the orbit is heading; at the
            // point the orbit is heading to look at (steady: no easing or shake in it), so panning still works.
            var at = __instance.TargetPosition + aim * __instance.TargetDistance;
            var dir = held ?? Straight.OrderByDescending(d => Vector3.Dot(d, aim)).First();
            shown = dir;
            // Looking straight down or up, the vehicle's front is at the top of the screen.
            cam.transform.rotation = Quaternion.LookRotation(dir, Mathf.Abs(dir.y) > 0.5f ? Vector3.forward : Vector3.up);
            cam.transform.position = at - dir * (__instance.TargetDistance + back);
            Ground(cam, at, hide: dir.y > 0.5f); // from below, the ground is in the way
        }
        // Where the game puts the camera, set whole every time (the game doesn't always set it again, so a step taken
        // from wherever the camera is would add up and fly away), then straight back along that same view: an
        // orthographic picture doesn't change along its own view, so this can't shake either.
        else
        {
            var rotation = __instance.AppliedRotation;
            cam.transform.SetPositionAndRotation(__instance.AppliedPosition - rotation * Vector3.forward * back, rotation);
            Ground(cam, default, hide: false);
        }
        if (back > 0)
        {
            farBefore ??= cam.farClipPlane;
            cam.farClipPlane = Math.Max(farBefore.Value, __instance.Distance + back + 1000);
        }
        Backdrop(cam, plain: backdrop > 0);
    });

    // The move, turn and scale arrows are sized by how far their observer (the camera) is: in orthographic view that's
    // 100 m back, and they came out huge. They get a stand-in observer where a normal view at this zoom would stand.
    static GameObject? arrowsViewpoint;
    static readonly Dictionary<IntPtr, (Sprocket.Transformations.Gizmos.TransformGizmo Gizmo, Transform Observer)> arrowObservers = new();

    // TransformGizmoHandle.Update passes a fixed 100 m to GetAxis. The whole-view camera is
    // pulled back by 100 m in addition to its orbit distance: rings draw, but the ray stops
    // short of their colliders. Extend only orthographic picking to cover this gizmo's bounds.
    [HarmonyPrefix, HarmonyPatch(typeof(Sprocket.Transformations.Gizmos.TransformGizmo), nameof(Sprocket.Transformations.Gizmos.TransformGizmo.GetAxis))]
    static void ReachOrthoGizmo(Sprocket.Transformations.Gizmos.TransformGizmo __instance, Ray r, ref float maxDistance)
    {
        if (!ortho || Camera.main?.orthographic != true) return;
        try
        {
            var centre = __instance.transform.position;
            float radius = 0;
            var axes = __instance.axes;
            if (axes != null)
                foreach (var axis in axes)
                    if (axis?.Collider is { } collider)
                    {
                        var bounds = collider.bounds;
                        radius = Math.Max(radius, Vector3.Distance(centre, bounds.center) + bounds.extents.magnitude);
                    }
            maxDistance = GizmoPicking.Reach(maxDistance, Vector3.Distance(r.origin, centre), radius, true);
        }
        catch (Exception ex) { Ui.Guard("Orthographic gizmo picking", () => throw ex); }
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Sprocket.Transformations.Gizmos.TransformGizmo), nameof(Sprocket.Transformations.Gizmos.TransformGizmo.GetSingleAxis))]
    static void ReachSingleOrthoGizmo(Sprocket.Transformations.Gizmos.TransformGizmo __instance, Ray r, ref float maxDistance)
        => ReachOrthoGizmo(__instance, r, ref maxDistance);

    // A move turns mouse pixels into metres scaled by how deep its centre sits in the view (zFac, Blender's zfac): right
    // for a normal view, but an orthographic picture is the same size at any depth, so there every pixel moved points
    // tens of times too far (the camera stands back) and dragging an arrow jumped away. Blender uses 1 there; so does this.
    [HarmonyPostfix, HarmonyPatch(typeof(Sprocket.Transformations.Transformation), nameof(Sprocket.Transformations.Transformation.UpdateCentres))]
    static void OrthoMoveScale(Sprocket.Transformations.Transformation __instance)
    {
        var p = __instance.projection;
        if (p.m32 == 0 && p.m33 == 1) __instance.zFac = 1;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Sprocket.GizmoRendering.TransformGizmos), nameof(Sprocket.GizmoRendering.TransformGizmos.DrawTransform))]
    static void ArrowSize(float scale, Sprocket.Transformations.Gizmos.ITransformGizmo __result) => Ui.Guard("Orthographic view", () =>
    {
        if (__result?.TryCast<Sprocket.Transformations.Gizmos.TransformGizmo>() is not { } gizmo) return;
        var cam = Camera.main;
        bool log = ++arrowDraws == 30;
        string clickShapes = "";
        if (ortho && cam != null && cam.orthographic)
        {
            if (arrowsViewpoint == null) arrowsViewpoint = new GameObject("Quality of Life arrows viewpoint");
            float seen = cam.orthographicSize / MathF.Tan(cam.fieldOfView * MathF.PI / 360); // a normal view's distance at this zoom
            var stand = arrowsViewpoint.transform;
            stand.SetPositionAndRotation(gizmo.transform.position - cam.transform.forward * seen, cam.transform.rotation);
            if (gizmo.observer?.Pointer != stand.Pointer) { arrowObservers[gizmo.Pointer] = (gizmo, gizmo.observer!); gizmo.observer = stand; }
            // Drawing them sizes them by the camera itself (so they flickered big): their size from the stand-in instead.
            gizmo.transform.localScale = gizmo.ScreenScale;
            // The game turned them on at that camera size, and its physics takes transform changes only at the next physics
            // step (auto sync is off): until then their click shapes were ~50x the arrows, and a click got the big plane
            // handle instead of the arrow. Their click shapes now take the drawn size at once.
            if (log) clickShapes = $"; click shapes {ClickSpan(gizmo):0.00} m";
            Physics.SyncTransforms();
            if (log) clickShapes += $" -> {ClickSpan(gizmo):0.00} m across";
        }
        else if (arrowObservers.Remove(gizmo.Pointer, out var was)) gizmo.observer = was.Observer;
        if (!log) return;
        var o = gizmo.observer;
        Plugin.ModLog.LogInfo($"Transform arrows ({(ortho ? "orthographic" : "normal")} view): the game's size {scale:0.000}, Scale {gizmo.Scale:0.000} x {gizmo.ScaleMultiplier:0.000}, " +
                              $"screen scale {gizmo.ScreenScale.x:0.000}, drawn at {gizmo.transform.lossyScale.x:0.000}; observer '{o?.name}' " +
                              $"{(o != null ? Vector3.Distance(o.position, gizmo.transform.position) : -1):0.0} m away, camera {(cam != null ? Vector3.Distance(cam.transform.position, gizmo.transform.position) : -1):0.0} m{clickShapes}");
    });

    /// The widest click shape of an arrow set, as the physics sees it.
    static float ClickSpan(Sprocket.Transformations.Gizmos.TransformGizmo gizmo)
    {
        float span = 0;
        if (gizmo.axes is { } axes)
            foreach (var axis in axes)
                if (axis?.Collider is { } collider) span = Math.Max(span, collider.bounds.size.magnitude);
        return span;
    }

    /// Out of orthographic view: every arrow set's own observer back.
    static void ArrowObserversBack()
    {
        foreach (var (gizmo, observer) in arrowObservers.Values) if (gizmo != null) gizmo.observer = observer;
        arrowObservers.Clear();
        if (arrowsViewpoint != null) UnityEngine.Object.Destroy(arrowsViewpoint);
        arrowsViewpoint = null;
    }

    // Orthographic backdrop: the scene as it is, or plain: no sky (one colour behind) and no map (the camera draws only
    // the depth the vehicle fills, so walls, hills and the map's edge in front or behind don't show).
    static int backdrop = 1; // index into BackdropNames
    static readonly string[] BackdropNames = { "Backdrop: scene", "Backdrop: grey", "Backdrop: white", "Backdrop: black" };
    static readonly Color[] BackdropColours = { default, new(0.32f, 0.33f, 0.35f), Color.white, Color.black };
    static (UnityEngine.Rendering.HighDefinition.HDAdditionalCameraData Hd, UnityEngine.Rendering.HighDefinition.HDAdditionalCameraData.ClearColorMode Mode, Color Colour)? clearBefore;
    static float? orthoNearBefore;
    static (Bounds? All, Bounds? Body) vehicleBox;
    static IntPtr vehicleBoxOwner;
    static float vehicleBoxAt = -1;

    static void Backdrop(Camera? cam, bool plain)
    {
        if (!plain)
        {
            if (clearBefore is { } c && c.Hd != null) { c.Hd.clearColorMode = c.Mode; c.Hd.backgroundColorHDR = c.Colour; }
            clearBefore = null;
            if (orthoNearBefore is { } near && cam != null) cam.nearClipPlane = near;
            orthoNearBefore = null;
            if (!orthoWhole && farBefore is { } far && cam != null) cam.farClipPlane = far;
            return;
        }
        if (cam == null) return;
        if (cam.GetComponent<UnityEngine.Rendering.HighDefinition.HDAdditionalCameraData>() is { } hd)
        {
            clearBefore ??= (hd, hd.clearColorMode, hd.backgroundColorHDR);
            hd.clearColorMode = UnityEngine.Rendering.HighDefinition.HDAdditionalCameraData.ClearColorMode.Color;
            hd.backgroundColorHDR = BackdropColours[backdrop];
        }
        if (VehicleBounds() is not { } box) return;
        float nearest = float.MaxValue, furthest = float.MinValue;
        var position = cam.transform.position;
        var forward = cam.transform.forward;
        for (int i = 0; i < 8; i++)
        {
            float depth = Vector3.Dot(new Vector3((i & 1) == 0 ? box.min.x : box.max.x, (i & 2) == 0 ? box.min.y : box.max.y,
                (i & 4) == 0 ? box.min.z : box.max.z) - position, forward);
            nearest = Math.Min(nearest, depth); furthest = Math.Max(furthest, depth);
        }
        orthoNearBefore ??= cam.nearClipPlane;
        farBefore ??= cam.farClipPlane;
        cam.nearClipPlane = Math.Max(0.01f, nearest - 0.05f);
        cam.farClipPlane = Math.Max(cam.nearClipPlane + 0.1f, furthest + 0.05f);
    }

    // The game's height fog, off in orthographic view: the camera stands 100 m back (a haze over the vehicle), and below
    // a height the fog paints the backdrop another colour. Off for the drawing sheet too.
    static readonly List<UnityEngine.Rendering.VolumeComponent> fogsOff = new();
    internal static bool FogOff { get; private set; }

    internal static void Fog(bool off)
    {
        if (off == FogOff) return;
        FogOff = off;
        if (!off)
        {
            foreach (var f in fogsOff) if (f != null) f.active = true;
            fogsOff.Clear();
            return;
        }
        foreach (var volume in UnityEngine.Object.FindObjectsOfType<UnityEngine.Rendering.Volume>())
        {
            var parts = (volume.HasInstantiatedProfile() ? volume.profile : volume.sharedProfile)?.components;
            if (parts != null)
                for (int k = 0; k < parts.Count; k++)
                    if (parts[k] != null && parts[k].active && parts[k].TryCast<UnityEngine.Rendering.HighDefinition.Fog>() != null) { parts[k].active = false; fogsOff.Add(parts[k]); }
        }
    }

    // ---------- measurements (orthographic view) ----------

    static bool orthoMeasure = true, measuresLogged;
    static GUIStyle? measureStyle;
    static readonly Color Ink = new(1f, 0.8f, 0.15f), Shade = new(0, 0, 0, 0.7f);
    const float MeasureGap = 40; // pixels from the vehicle to its dimension lines

    /// In a straight orthographic view: the vehicle's overall size across the screen (under it) and up the screen (to its
    /// right), drawn as a drawing's dimensions, to the centimetre. Antennas left out. From the editor's OnGUI.
    internal static void DrawMeasures()
    {
        if (!ortho || !orthoMeasure || !(orthoLock || held != null)) return;
        var cam = Camera.main;
        if (cam == null || !cam.orthographic || BodyBounds() is not { } box) return;
        if (!measuresLogged) { measuresLogged = true; LogMeasuredBox(box); }
        float left = float.MaxValue, right = float.MinValue, top = float.MaxValue, bottom = float.MinValue;
        for (int i = 0; i < 8; i++)
        {
            var s = cam.WorldToScreenPoint(new Vector3((i & 1) == 0 ? box.min.x : box.max.x, (i & 2) == 0 ? box.min.y : box.max.y, (i & 4) == 0 ? box.min.z : box.max.z));
            float y = Screen.height - s.y; // the GUI's y runs down the screen
            left = Math.Min(left, s.x); right = Math.Max(right, s.x); top = Math.Min(top, y); bottom = Math.Max(bottom, y);
        }
        float across = Math.Abs(Vector3.Dot(box.size, cam.transform.right)), up = Math.Abs(Vector3.Dot(box.size, cam.transform.up));
        float under = bottom + MeasureGap, beside = right + MeasureGap;
        var bars = new[]
        {
            new Rect(left, under - 1, right - left, 2), new Rect(left - 1, under - 10, 2, 20), new Rect(right - 1, under - 10, 2, 20),
            new Rect(beside - 1, top, 2, bottom - top), new Rect(beside - 10, top - 1, 20, 2), new Rect(beside - 10, bottom - 1, 20, 2),
        };
        measureStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 18, fontStyle = FontStyle.Bold, normal = { textColor = Color.white } };
        if (Event.current?.type == EventType.Repaint && SprocketGlTheme.BeginGlPass())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                // All the dark edges first, then the lines over them (so where two lines meet, neither's edge crosses the other).
                foreach (var r in bars) SprocketGlTheme.DrawQuad(new Rect(r.x - 1, r.y - 1, r.width + 2, r.height + 2), Shade);
                foreach (var r in bars) SprocketGlTheme.DrawQuad(r, SprocketGlTheme.Amber);
            }
            finally { GL.PopMatrix(); }
        }
        SprocketGlTheme.WithCleanGuiColor(() =>
        {
            MeasureText(new Rect((left + right) / 2 - 100, under + 10, 200, 26), $"{across:0.00} m", TextAnchor.UpperCenter);
            MeasureText(new Rect(beside + 16, (top + bottom) / 2 - 13, 200, 26), $"{up:0.00} m", TextAnchor.MiddleLeft);
        });
    }

    static void MeasureText(Rect at, string text, TextAnchor anchor)
    {
        measureStyle!.alignment = anchor;
        measureStyle.normal.textColor = Shade;
        GUI.Label(new Rect(at.x + 2, at.y + 2, at.width, at.height), text, measureStyle);
        measureStyle.normal.textColor = SprocketGlTheme.Amber;
        GUI.Label(at, text, measureStyle);
    }

    // ---------- zooming in close (small parts) ----------

    static bool closeZoom = true;
    const float ClosestZoom = 0.05f; // metres from what the camera orbits
    static float? minBefore, nearBefore;
    static Sprocket.OrbitalMovementController? zoomOwner;
    static Camera? zoomCamera;

    static void RestoreCloseZoom()
    {
        if (zoomOwner != null && minBefore is { } min) zoomOwner.minDistance = min;
        if (zoomCamera != null && nearBefore is { } near)
        {
            if (ortho && orthoNearBefore != null) orthoNearBefore = near;
            else zoomCamera.nearClipPlane = near;
        }
        zoomOwner = null; zoomCamera = null;
        minBefore = null; nearBefore = null;
    }

    /// The game's orbit camera stops well short of small parts; this lets it come within a few centimetres, and the
    /// camera's near cut follows it in (only while close, so far views keep their depth precision).
    static void CloseZoom(Sprocket.OrbitalMovementController o)
    {
        var cam = Camera.main;
        if ((zoomOwner is not null && (zoomOwner == null || zoomOwner.Pointer != o.Pointer)) ||
            (zoomCamera is not null && (zoomCamera == null || zoomCamera.Pointer != cam?.Pointer))) RestoreCloseZoom();
        if (!closeZoom)
        {
            RestoreCloseZoom();
            return;
        }
        if (minBefore == null)
        {
            minBefore = o.minDistance;
            zoomOwner = o;
            Plugin.ModLog.LogInfo($"Zoom in close: the game's closest zoom was {o.minDistance:0.00} m, now {ClosestZoom:0.00} m");
        }
        o.minDistance = Math.Min(minBefore.Value, ClosestZoom);
        if (cam == null || ortho) return; // orthographic view sets its own
        zoomCamera = cam;
        nearBefore ??= cam.nearClipPlane;
        cam.nearClipPlane = Math.Clamp(o.Distance * 0.2f, Math.Min(0.005f, nearBefore.Value), nearBefore.Value);
    }

    // The straight views, as the direction the camera looks: from the front, back, right, left, and from above.
    // (From below only with Ctrl+Numpad 7: the game's orbit camera can't go under the ground.)
    static readonly Vector3[] Straight = { Vector3.back, Vector3.forward, Vector3.left, Vector3.right, Vector3.down };

    // A view picked with Numpad 1 / 3 / 7, held until the player turns the camera (the orbit's own heading then).
    static Vector3? held;
    static Vector3 shown = Vector3.back; // the straight view on screen
    static Vector3 heldAim;

    /// Numpad 1 / 3 / 7 (Ctrl: the opposite side): orthographic view from the front, the side or the top. The game's
    /// orbit camera isn't turned (it would ease back to its own heading); the view is held until you orbit.
    static void LookFrom(Vector3 dir)
    {
        if (!ortho) ToggleOrtho();
        held = dir;
        Plugin.ModLog.LogInfo($"Orthographic view held looking {dir} (Ctrl {(Keyboard.current?.ctrlKey.isPressed == true ? "held" : "not held")})");
        heldAim = orbit != null ? orbit.TargetRotation * Vector3.forward : Vector3.forward;
    }

    // ---------- proportional editing ----------

    /// One move, scale or rotate: the points it moves, the points near them that follow, and how much.
    sealed class Session
    {
        public EditMesh Mesh = null!;
        public readonly List<Vertex> Movers = new(), Near = new();
        public readonly List<Num> MoverFrom = new(), NearFrom = new();
        public readonly List<(int[] Movers, float[] Weights)> Follow = new();
        public Num[] Delta = Array.Empty<Num>();
        public Num[]? Final;
    }
    // Keep each native move and its follower state for exactly as long as its undo operation lives. Even a null
    // session records that proportional editing was off, so enabling it later cannot change an old move on redo;
    // Relative records the same for relative snap.
    static readonly Dictionary<IntPtr, (Transformation Op, Session? S, bool Relative)> sessions = new();
    static readonly Dictionary<IntPtr, MeshGeometryEditOp> transformHistory = new();

    static Session? SessionOf(IntPtr op) => sessions.TryGetValue(op, out var s) ? s.S : null;

    [HarmonyPostfix, HarmonyPatch(typeof(PlateStructureEditOperations), nameof(PlateStructureEditOperations.Execute),
        new[] { typeof(MeshEditOp), typeof(StructureEditOperationOptions), typeof(int) })]
    static void TrackTransformHistory(MeshEditOp __0, StructureEdit __result) => Ui.Guard("Proportional editing history", () =>
    {
        if (__0.TryCast<MeshGeometryEditOp>() is not { } op
            || op.mode is not (MeshGeometryEditType.Translate or MeshGeometryEditType.Rotate or MeshGeometryEditType.Scale)
            || __result?.operation is not { } wrapper) return;
        if (__result.cancelled || op.state == MeshEditOperatorState.Cancelled)
        {
            ForgetTransformation(op, restore: true);
            return;
        }
        if (wrapper.State == Operations.OperatorState.Released)
        {
            ForgetTransformation(op, restore: false);
            return;
        }
        transformHistory[wrapper.Pointer] = op;
    });

    static void ReleaseTransformHistory(IntPtr wrapper, bool restore)
    {
        if (transformHistory.Remove(wrapper, out var op)) ForgetTransformation(op, restore);
    }

    static void ForgetTransformation(MeshGeometryEditOp op, bool restore)
    {
        proportionalTransforming = false;
        if (op.transformation is { } transformation)
        {
            // Cancel may arrive directly from the controller, without another pointer update/Restore callback.
            if (restore) Put(SessionOf(transformation.Pointer), false);
            sessions.Remove(transformation.Pointer);
        }
        foreach (var key in transformHistory.Where(p => p.Value.Pointer == op.Pointer).Select(p => p.Key).ToArray())
            transformHistory.Remove(key);
    }

    [HarmonyPostfix, HarmonyPatch(typeof(MeshGeometryEditOp), nameof(MeshGeometryEditOp.Update))]
    static void TransformUpdated(MeshGeometryEditOp __instance, MeshEditOperatorState __result)
    {
        if (__result == MeshEditOperatorState.Cancelled)
            Ui.Guard("Proportional editing history", () => ForgetTransformation(__instance, restore: true));
    }

    static void Begin(MeshTransformation t, Transformation op)
    {
        if (sessions.ContainsKey(op.Pointer)) return;
        bool relative = Plugin.RelativeSnap?.Value == true;
        sessions[op.Pointer] = (op, null, relative);
        if (!proportional) return;
        proportionalTransforming = true;
        var mesh = t.mesh;
        var all = new List<Vertex>();
        var pos = new List<Num>();
        var list = mesh.vertices;
        for (int i = 0; i < list.Count; i++) { all.Add(list[i]); pos.Add(HoleQuality.ToNum(list[i].position)); }
        var moving = Enumerable.Range(0, all.Count).Where(i => all[i].HasFlag(ElementFlags.Selected)).ToHashSet();
        if (Hotkeys.Current?.meshEditor.Symmetry == true) moving.UnionWith(MeshPlans.Twins(pos, moving.ToList(), Tolerance).Values); // the game moves those too
        // Extrude leaves the new faces on their base (the points they came from): with the base following them at full
        // weight, the faces moved instead of extruding. A move off such copies leaves everything else where it is.
        if (PrecisionGeometry.OnUnmoved(pos, moving))
        {
            Plugin.ModLog.LogInfo("Proportional editing: the moving points sit on points that stay (a fresh extrusion or copy), so nothing else follows this move");
            return;
        }
        var s = new Session { Mesh = mesh };
        var slot = new Dictionary<int, int>();
        foreach (int m in moving) { slot[m] = s.Movers.Count; s.Movers.Add(all[m]); s.MoverFrom.Add(pos[m]); }
        s.Delta = new Num[s.Movers.Count];
        var influenceFaces = mesh.faces.ToArray().Select(f => HoleQuality.Corners(f, v => (int)v.index)).ToArray();
        foreach (var (v, (movers, weights)) in PrecisionGeometry.Influence(pos, influenceFaces, moving, radiusMm / 1000,
                     proportionalConnected, proportionalTopology, proportionalFalloff))
        {
            s.Near.Add(all[v]);
            s.NearFrom.Add(pos[v]);
            s.Follow.Add((movers.Select(m => slot[m]).ToArray(), weights));
        }
        sessions[op.Pointer] = (op, s, relative);
        Plugin.ModLog.LogInfo($"Proportional editing: {s.Movers.Count} points moving, {s.Near.Count} following within {radiusMm:0} mm");
    }

    static void Follow(Transformation op)
    {
        if (SessionOf(op.Pointer) is not { } s || s.Near.Count == 0) return;
        var delta = s.Delta;
        for (int i = 0; i < s.Movers.Count; i++) delta[i] = HoleQuality.ToNum(s.Movers[i].position) - s.MoverFrom[i];
        s.Final ??= new Num[s.Near.Count];
        for (int i = 0; i < s.Near.Count; i++)
        {
            var (movers, weights) = s.Follow[i];
            var d = Num.Zero;
            for (int j = 0; j < movers.Length; j++) d += weights[j] * delta[movers[j]];
            var at = s.NearFrom[i] + d;
            s.Final[i] = at;
            s.Near[i].position = new Vector3(at.X, at.Y, at.Z);
        }
        s.Mesh.MarkDirty(MeshDirtyFlags.Geometry);
    }

    static void Put(Session? s, bool final)
    {
        if (s == null || final && s.Final == null) return;
        for (int i = 0; i < s.Near.Count; i++)
        {
            var at = final ? s.Final![i] : s.NearFrom[i];
            s.Near[i].position = new Vector3(at.X, at.Y, at.Z);
        }
        s.Mesh.MarkDirty(MeshDirtyFlags.Geometry);
    }

    // One prefix for both, in this order: proportional editing notes where the points start before relative snap moves them.
    [HarmonyPrefix, HarmonyPatch(typeof(MeshTransformation), nameof(MeshTransformation.ApplyTranslation))]
    static bool MoveStart(MeshTransformation __instance, Transformation op)
    {
        Ui.Guard("Proportional editing", () => Begin(__instance, op));
        bool moved = false;
        Ui.Guard("Relative snap", () => moved = RelativeMove(__instance, op));
        return !moved; // the game's own move, unless relative snap made it
    }
    [HarmonyPrefix, HarmonyPatch(typeof(MeshTransformation), nameof(MeshTransformation.ApplyScale))]
    static void ScaleStart(MeshTransformation __instance, Transformation op) => Ui.Guard("Proportional editing", () => Begin(__instance, op));
    [HarmonyPrefix, HarmonyPatch(typeof(MeshTransformation), nameof(MeshTransformation.ApplyRotation))]
    static void RotateStart(MeshTransformation __instance, Transformation op) => Ui.Guard("Proportional editing", () => Begin(__instance, op));
    [HarmonyPostfix, HarmonyPatch(typeof(MeshTransformation), nameof(MeshTransformation.ApplyTranslation))]
    static void Moved(MeshTransformation __instance, Transformation op)
    {
        Ui.Guard("Predictive build assist", () => BuildAssist.AfterMove(__instance, op));
        Ui.Guard("Proportional editing", () => Follow(op));
    }

    internal static IEnumerable<(Vertex Vertex, Num Original)> PredictionFollowers(Transformation op)
    {
        if (SessionOf(op.Pointer) is { } s)
            for (int i = 0; i < s.Near.Count; i++) yield return (s.Near[i], s.NearFrom[i]);
    }

    // The same weighted translation as Follow, without changing native geometry.
    // Build assist uses it to validate mirrored and proportional faces together.
    internal static void PredictFollowers(Transformation op, Dictionary<int, Num> moved)
    {
        if (SessionOf(op.Pointer) is not { } s || s.Near.Count == 0) return;
        var delta = new Num[s.Movers.Count];
        for (int i = 0; i < s.Movers.Count; i++)
            delta[i] = (moved.TryGetValue(s.Movers[i].index, out var p) ? p : HoleQuality.ToNum(s.Movers[i].position)) - s.MoverFrom[i];
        for (int i = 0; i < s.Near.Count; i++)
        {
            var (movers, weights) = s.Follow[i];
            var at = s.NearFrom[i];
            for (int j = 0; j < movers.Length; j++) at += weights[j] * delta[movers[j]];
            moved[s.Near[i].index] = at;
        }
    }
    [HarmonyPostfix, HarmonyPatch(typeof(MeshTransformation), nameof(MeshTransformation.ApplyScale))]
    static void Scaled(Transformation op) => Ui.Guard("Proportional editing", () => Follow(op));
    [HarmonyPostfix, HarmonyPatch(typeof(MeshTransformation), nameof(MeshTransformation.ApplyRotation))]
    static void Rotated(Transformation op) => Ui.Guard("Proportional editing", () => Follow(op));

    // Cancelled, undone, redone: the followers go back, or forward again, with the moved points.
    [HarmonyPostfix, HarmonyPatch(typeof(MeshTransformation), nameof(MeshTransformation.Restore))]
    static void Cancelled(Transformation op) => Ui.Guard("Proportional editing", () => { proportionalTransforming = false; Put(SessionOf(op.Pointer), false); });
    [HarmonyPostfix, HarmonyPatch(typeof(MeshGeometryEditOp), nameof(MeshGeometryEditOp.Revert))]
    static void Undone(MeshGeometryEditOp __instance) => Ui.Guard("Proportional editing", () => Put(SessionOf(__instance.transformation?.Pointer ?? IntPtr.Zero), false));
    [HarmonyPostfix, HarmonyPatch(typeof(MeshGeometryEditOp), nameof(MeshGeometryEditOp.Execute))]
    static void Redone(MeshGeometryEditOp __instance) => Ui.Guard("Proportional editing", () => Put(SessionOf(__instance.transformation?.Pointer ?? IntPtr.Zero), true));

    // ---------- panel ----------

    internal static void Draw(PlateStructureEditor __instance, Panel layout) =>
        DrawForMode(__instance, layout, MeshEditType.None, showAll: true);

    internal static void DrawForMode(PlateStructureEditor __instance, Panel layout, MeshEditType selectType, bool showAll) => Ui.Inspector("Mesh tools", layout, () =>
    {
        var ui = Ui.Drawer(layout);
        if (ui == null || __instance.TryCast<FreeformPlateStructureEditor>() == null) return;
        bool isVertex = showAll || selectType == MeshEditType.Vertex;
        bool isEdge = showAll || selectType == MeshEditType.Edge;
        bool isFace = showAll || selectType == MeshEditType.Face;
        bool isCorners = showAll || selectType == MeshEditType.None;

        if (showAll)
        {
            Ui.Section(layout, "Mesh tools");
            ui.InfoField("Choose Points, Edges or Faces before selecting.\nMesh edits follow Mirror; Ctrl+Z undoes a step.", 2);
        }
        if (isVertex || isEdge || isFace)
        {
            DrawPrecision(__instance, layout, ui);
            Ui.Section(layout, "3D Modeling & Selection");
            ui.Button($"Gizmo: {TransformOrientation.CurrentLabel} ({Keybinds.Shown("gizmoSpace")})", Ui.Callback(TransformOrientation.CycleSpace),
                new Tip("Transform Gizmo Orientation", "Cycle custom transform orientation: Global, Local (part), Normal/Edge, or Stored Reference. Double-tap X·X, Y·Y, or Z·Z mid-drag to flip Global <-> Local/Normal."));
            ui.Button($"Knife cut ({Keybinds.Shown("knife")})", Ui.Callback(() => KnifeBisectSession.StartKnife(__instance)),
                new Tip("Interactive Knife", "Click points across faces to slice clean quads & tris (Ctrl: midpoint snap, Shift: 45° angle lock, Enter: cut)."));
            ui.Button("Bisect plane cut", Ui.Callback(() => KnifeBisectSession.StartBisect(__instance)),
                new Tip("Bisect Plane Cut", "Drag a 2D line across the viewport to slice the mesh with an adjustable plane and optional cap."));
            ui.Button("Rivet Studio 2.0...", Ui.Callback(() => RivetStudioSession.Open(__instance)),
                new Tip("Rivet Studio 2.0", "Generate single, double, zig-zag, or corner rivet rows on selected plates/seams, stamp 3D bolt rings (auto-fitting holes), or restyle/manage Rivet Profiles 1-8 with Ctrl+Z undo."));
            if (isEdge)
            {
                ui.Button("Pipe / Exhaust / Cable...", Ui.Callback(() => PipeGizmoSession.Start(__instance)),
                    new Tip("Pipe, Exhaust & Cable Studio 2.0", "Interactive 3D pipe/exhaust/tow-cable studio with live ● node handles, ◆ bend insertion, ⊕ tip extension, armour click-routing, 8 profiles, 7 end styles, and Ctrl+Z undo."));
                ui.Button("3D Weld Bead...", Ui.Callback(() => CadGeneratorSessions.StartWeldBead(__instance)),
                    new Tip("3D RHA Weld Bead", "Generate a Stacked-Dime, Smooth Convex, or Concave Torch weld bead along selected edges."));
                ui.Button("LoopTools: Space", Ui.Callback(() => LoopAndSelectTools.RunSpace(__instance)),
                    new Tip("LoopTools Space", "Redistribute interior vertices of selected edge chains to uniform 3D arc-length spacing."));
                ui.Button("LoopTools: Arc Bend", Ui.Callback(() => RunPopupTool(__instance, ToolId.ArcBend)),
                    new Tip("LoopTools Arc Bend", "Bend selected edge chain(s) along a smooth parabolic arch."));
                ui.Button("Select Edge Ring", Ui.Callback(() => LoopAndSelectTools.RunEdgeRing(__instance)),
                    new Tip("Select Edge Ring", "Walk opposite edges across quads from the selected edge(s)."));
            }
            if (isFace)
            {
                ui.Button("Shell / Spaced Plate...", Ui.Callback(() => CadGeneratorSessions.StartShell(__instance)),
                    new Tip("Shell / Offset Spaced Armour", "Extract a conformal spaced-armour plate or Shrink/Fatten selected faces."));
                ui.Button("Poke Face", Ui.Callback(() => RunPopupTool(__instance, ToolId.PokeFace)),
                    new Tip("Poke Face", "Split selected faces into triangles meeting at a displaced center apex."));
                ui.Button("Tris to Quads", Ui.Callback(() => RunPopupTool(__instance, ToolId.TrisToQuads)),
                    new Tip("Tris to Quads", "Pair adjacent coplanar triangles into clean convex quads."));
                ui.Button("Region → Boundary Loop", Ui.Callback(() => LoopAndSelectTools.RunBoundaryLoop(__instance)),
                    new Tip("Boundary Loop", "Convert selected faces into their outer boundary edge loop."));
            }
            if (isVertex || isEdge)
            {
                ui.Button("Spin / Lathe...", Ui.Callback(() => RunPopupTool(__instance, ToolId.SpinLathe)),
                    new Tip("Spin / Lathe", "Revolve selected profile edges or points around an axis (15°–360°)."));
            }
            ui.Button("LoopTools: Relax", Ui.Callback(() => RunPopupTool(__instance, ToolId.Relax)),
                new Tip("LoopTools Relax", "Volume-preserving Taubin smoothing for selected vertices, edges, or faces."));
            ui.Button("Shortest Path", Ui.Callback(() => LoopAndSelectTools.RunShortestPath(__instance)),
                new Tip("Shortest Path", "Select the shortest edge or face path between 2 selected vertices, edges, or faces."));
            ui.Button("Checker / Louvre Select", Ui.Callback(() => RunPopupTool(__instance, ToolId.CheckerSelect)),
                new Tip("Checker / Louvre Select", "Select a repeating Keep N / Skip M pattern along selected strips or chains."));
            ui.Button("Grow Selection", Ui.Callback(() => LoopAndSelectTools.RunGrow(__instance)),
                new Tip("Grow Selection", "Expand vertex selection by 1 topological ring."));
            ui.Button("Shrink Selection", Ui.Callback(() => LoopAndSelectTools.RunShrink(__instance)),
                new Tip("Shrink Selection", "Shrink vertex selection by 1 boundary ring."));
            ui.Button("Shrinkwrap...", Ui.Callback(() => ShrinkwrapSession.Start(__instance)),
                new Tip("Shrinkwrap / Surface Project", "Project selected vertices (or whole part) onto nearby vehicle plates with Z-fighting guard."));
            ui.Button("Symmetrize (+X ↔ -X)", Ui.Callback(() => RunPopupTool(__instance, ToolId.Symmetrize)),
                new Tip("Symmetrize Mesh", "Slice cleanly at X = 0 and mirror one half onto the other, welding centerline vertices."));
        }

        if (isVertex || isFace)
        {
            Ui.Section(layout, "Shape editing");
            if (isVertex || showAll)
            {
                var flattenTip = new Tip("Flatten", "Select three or more points or a face, then choose a mode. Level and axis modes also work with two points. Best-fit makes one flat plane; level makes one height. Sideways keeps one X position; lengthways keeps one Z position. Click the mode to change it. Mirror applies; Ctrl+Z undoes the edit.");
                ui.Button("Flatten (P)", Ui.Callback(() => Flatten(__instance)), flattenTip);
                ui.Button(FlattenNames[(int)flattenMode], Ui.Callback(() => { CycleFlattenMode(); __instance.RequestRedraw(); }), flattenTip);
            }
            if (isFace)
            {
                var insetTip = new Tip("Inset", "In Faces mode, select faces and choose a width in millimetres. Inset adds a smaller inner face with a border around it. Adjacent selected faces inset together. Mirror applies; Ctrl+Z undoes the edit.");
                ui.Slider("Inset width (mm)", insetMm, 1, 500, Ui.FloatCallback(v => insetMm = MathF.Round(v)));
                ui.Button("Inset (I)", Ui.Callback(() => Inset(__instance)), insetTip);
                var extrudeTip = new Tip("Extrude along normal", "In Faces mode, select faces and choose a distance in millimetres. The faces move out along their own normal (a negative distance pushes them in), with side faces back to where they were; joined faces move together. The moved faces stay selected. Mirror applies; Ctrl+Z undoes the edit.");
                ui.Slider("Extrude (mm)", extrudeMm, -1000, 1000, Ui.FloatCallback(v => extrudeMm = MathF.Round(v)));
                string extrudeKey = Keybinds.Shown("extrudeNormal");
                ui.Button(extrudeKey == "(none)" ? "Extrude along normal" : $"Extrude along normal ({extrudeKey})", Ui.Callback(() => Extrude(__instance)), extrudeTip);
            }
        }

        if (isEdge)
        {
            Ui.Section(layout, "Edge rounding");
            ui.Slider("Sharp angle (°)", sharpCreaseDeg, 5f, 120f, Ui.FloatCallback(v => sharpCreaseDeg = MathF.Round(v)));
            ui.Button("Select sharp edges", Ui.Callback(() => SelectSharpCreases(__instance, sharpCreaseDeg)),
                new Tip("Select sharp edges", "Selects all crease edges whose dihedral angle meets or exceeds Sharp angle (°). Scoped to current selection if any; Mirror applies."));

            int rMode = Math.Clamp(edgeRoundingMode, 0, 2);
            string rModeLabel = rMode switch
            {
                1 => "Mode: Smooth Bevel",
                2 => "Mode: True Fillet",
                _ => "Mode: Chamfer (Bevel)",
            };
            ui.Button(rModeLabel, Ui.Callback(() => { edgeRoundingMode = (rMode + 1) % 3; __instance.RequestRedraw(); }),
                new Tip("Edge rounding mode", "Cycle between Chamfer (Bevel), Smooth Bevel (profiled curve), and True Fillet (circular radius with optional control loops)."));

            var bevelTip = new Tip("Bevel", "In Edges mode, select edges to chamfer or bevel. Width is the setback in millimetres (drag or type up to 2000 mm). Mirror applies; Ctrl+Z undoes.");
            var smoothTip = new Tip("Smooth Edge", "In Edges mode, select edges to round with a custom profile (0% concave cove, 50% circular arc, 100% superellipse cast bulge). Mirror applies; Ctrl+Z undoes.");
            var filletTip = new Tip("Fillet", "In Edges mode, select edges between flat or mildly warped faces for a true circular radius fillet (auto-falls back to Smooth Bevel on curved shells). Mirror applies; Ctrl+Z undoes.");

            if (rMode == 0)
            {
                ui.Slider("Width (mm)", bevelMm, 1f, 1000f, Ui.FloatCallback(v => bevelMm = MathF.Round(v)));
                ui.Slider("Segments", bevelSegments, 1, 16, Ui.FloatCallback(v => { bevelSegments = Math.Clamp((int)MathF.Round(v), 1, 16); __instance.RequestRedraw(); }));
                if (bevelSegments >= 2)
                    ui.Slider("Profile (%)", edgeProfilePct, 0f, 100f, Ui.FloatCallback(v => edgeProfilePct = MathF.Round(v)));
                ui.ToggleField("Clamp overlap", edgeClampOverlap, Ui.BoolCallback(v => edgeClampOverlap = v),
                    "Automatically clamp width/radius to the largest legal size that fits adjacent faces instead of failing.");
                ui.Button("Bevel (V)", Ui.Callback(() => Bevel(__instance)), bevelTip);
                ui.Button("Quick: Smooth Edge", Ui.Callback(() => SmoothEdge(__instance)), smoothTip);
                ui.Button("Quick: True Fillet", Ui.Callback(() => Fillet(__instance)), filletTip);
            }
            else if (rMode == 1)
            {
                ui.Slider("Width (mm)", smoothMm, 1f, 1000f, Ui.FloatCallback(v => smoothMm = MathF.Round(v)));
                ui.Slider("Segments", smoothSegments, 2, 16, Ui.FloatCallback(v => smoothSegments = Math.Clamp((int)MathF.Round(v), 2, 16)));
                ui.Slider("Profile (%)", edgeProfilePct, 0f, 100f, Ui.FloatCallback(v => edgeProfilePct = MathF.Round(v)));
                ui.ToggleField("Clamp overlap", edgeClampOverlap, Ui.BoolCallback(v => edgeClampOverlap = v),
                    "Automatically clamp width/radius to the largest legal size that fits adjacent faces instead of failing.");
                ui.Button("Smooth Edge", Ui.Callback(() => SmoothEdge(__instance)), smoothTip);
                ui.Button("Quick: Bevel (V)", Ui.Callback(() => Bevel(__instance)), bevelTip);
                ui.Button("Quick: True Fillet", Ui.Callback(() => Fillet(__instance)), filletTip);
            }
            else
            {
                ui.Slider("Radius (mm)", filletRadiusMm, 1f, 1000f, Ui.FloatCallback(v => filletRadiusMm = MathF.Round(v)));
                ui.Slider("Segments", filletSegments, 2, 16, Ui.FloatCallback(v => filletSegments = Math.Clamp((int)MathF.Round(v), 2, 16)));
                ui.ToggleField("Clamp overlap", edgeClampOverlap, Ui.BoolCallback(v => edgeClampOverlap = v),
                    "Automatically clamp radius to the largest legal size that fits adjacent faces instead of failing.");
                ui.ToggleField("Auto controls", filletAutoControls, Ui.BoolCallback(v => { filletAutoControls = v; __instance.RequestRedraw(); }),
                    "Add support edge loops on the flat and rounded sides of a fillet to hold borders cleanly.");
                if (filletAutoControls)
                    ui.Slider("Spacing (mm)", filletControlMm, .1f, 20f, Ui.FloatCallback(v => filletControlMm = MathF.Round(v * 10f) / 10f));
                ui.Button("Fillet", Ui.Callback(() => Fillet(__instance)), filletTip);
                ui.Button("Quick: Bevel (V)", Ui.Callback(() => Bevel(__instance)), bevelTip);
                ui.Button("Quick: Smooth Edge", Ui.Callback(() => SmoothEdge(__instance)), smoothTip);
            }
        }

        if (isEdge || isFace)
        {
            Ui.Section(layout, "Subdivision");
            if (isEdge)
            {
                var loopTip = new Tip("Loop cut", "In Edges mode, select an edge. Loop cut runs through adjoining four-sided faces and adds one cut halfway across them. It stops at an open border or a triangle. Mirror applies; Ctrl+Z undoes the edit.");
                ui.Button("Loop cut (T)", Ui.Callback(() => LoopCut(__instance)), loopTip);
                ui.Slider("Loop cuts", loopCuts, 1, 16, Ui.FloatCallback(v => loopCuts = Math.Clamp((int)MathF.Round(v), 1, 16)));
                ui.Slider("Loop offset (%)", loopOffset, 1, 99, Ui.FloatCallback(v => loopOffset = Math.Clamp(v, 1, 99)));
                if (SlideAssist.Available)
                    ui.ToggleField("Slide after cut", Plugin.SlideAfterCut?.Value ?? true, Ui.BoolCallback(v => { if (Plugin.SlideAfterCut != null) Plugin.SlideAfterCut.Value = v; }),
                        "With one cut, the new loop goes straight into the game's edge slide: place it with the mouse or type an amount in percent; right-click keeps it where it was cut.");
            }
            if (isFace)
            {
                var splitTip = new Tip("Split faces", "In Faces mode, select the faces to divide. Sections sets how many equal strips to create. Direction A/B changes the cut direction on four-sided faces. The strips stay inside the selected faces; neighbouring borders stay joined using triangles and quads. Turn Mirror off to affect only one side; Ctrl+Z undoes the edit.");
                ui.Slider("Split sections", splitSections, 2, 16, Ui.FloatCallback(v => splitSections = Math.Clamp((int)MathF.Round(v), 2, 16)));
                ui.Button(splitOtherDirection ? "Split direction: B" : "Split direction: A", Ui.Callback(() => { splitOtherDirection = !splitOtherDirection; __instance.RequestRedraw(); }), splitTip);
                ui.Button("Split selected faces", Ui.Callback(() => SplitEdges(__instance)), splitTip);
                var betweenTip = new Tip("Select between splits", "Selects all faces created inside the latest split on this structure. Split faces first. If that split was undone or its faces changed, redo it or split again before using this button.");
                ui.Button("Select between splits", Ui.Callback(() => SelectBetweenSplits(__instance)), betweenTip);
            }
        }

        if (isVertex || isFace || (proportional && isEdge))
        {
            Ui.Section(layout, "Selection and movement");
            if (isFace)
            {
                var flatTip = new Tip("Select linked flat", "In Faces mode, select a starting face. Adds connected faces within the angle below. A smaller angle follows flatter surfaces; a larger angle also follows gentle bends. Mirror applies.");
                ui.Slider("Flat angle (°)", flatAngle, 0.5f, 30, Ui.FloatCallback(v => flatAngle = MathF.Round(v * 2) / 2));
                ui.Button("Select linked flat (U)", Ui.Callback(() => SelectFlat(__instance)), flatTip);
            }
            if (isVertex || proportional)
            {
                ui.ToggleField("Proportional", proportional, Ui.BoolCallback(v =>
                {
                    proportional = v;
                    __instance.RequestRedraw();
                    DesignEditor.Instance?.Say(v ? $"Proportional Editing ON ({radiusMm:0} mm, {proportionalFalloff})." : "Proportional Editing OFF.", 3);
                }), $"Proportional editing ({Keybinds.Shown("proportional")}): when moving, scaling or rotating selected points, nearby points follow. Influence fades to zero at the radius below. Mirror applies; Ctrl+Z undoes the move.");
                ui.Slider("Radius (mm)", radiusMm, 10, 5000, Ui.FloatCallback(v => ProportionalRadiusMm = MathF.Round(v)));
            }
            if (isVertex)
            {
                ui.ToggleField("Predict moves", Plugin.PredictiveBuild?.Value ?? false,
                    Ui.BoolCallback(v => { if (Plugin.PredictiveBuild != null) Plugin.PredictiveBuild.Value = v; __instance.RequestRedraw(); }),
                    $"Advanced predictive mode: previews nearby movement targets. Hold {Keybinds.Shown("applyPrediction")} to apply the shown target during a move. Settings > Mod Options > Build assist changes the range and targets.");
                ui.ToggleField("0.5 mm grid", halfGrid, Ui.BoolCallback(v =>
                {
                    halfGrid = v;
                    if (!v) RestoreHalfGrid();
                }), "Hold the snap key (normally Ctrl) while moving to snap to a 0.5 mm grid.");
                ui.ToggleField("Relative snap", Plugin.RelativeSnap?.Value ?? false, Ui.BoolCallback(v => { if (Plugin.RelativeSnap != null) Plugin.RelativeSnap.Value = v; }),
                    "Snapping a move (snap key, normally Ctrl) moves the selection in whole grid steps from where it started, instead of putting each point on the grid. A shape whose points are off the grid (made on a finer grid, typed in, scaled) keeps its shape.");
                ui.InfoField("Rotation snap: 0 uses the game's setting.", 1);
                ui.Slider("Rotation snap (°)", Plugin.RotationSnap?.Value ?? 0, 0, 90, Ui.FloatCallback(v =>
                {
                    if (Plugin.RotationSnap != null) Plugin.RotationSnap.Value = MathF.Round(v * 4) / 4; // quarter degrees: 3.75° is a 96-sided circle
                }));
            }
        }

        if (isVertex || isEdge || isFace)
        {
            Ui.Section(layout, isVertex && !isEdge && !isFace ? "Circle" : "Bridge and circle");
            if (isEdge || isFace)
            {
                string? readyHint = BridgeSelectionHint(__instance, selectType);
                ui.InfoField(readyHint ?? "Bridge / Loft: select 2+ edge chains (equal or unequal),\n2+ faces (tunnel/strut), or 1 closed loop (Grid Fill).", readyHint != null ? 1 : 2);
                var bridgeTip = new Tip("Bridge", "Edges mode: bridges 2 chains (equal or unequal vertex counts), lofts 3+ ribs, welds loops in Merge mode, or Grid Fills 1 closed loop. Faces mode: bridges 2+ face islands (punches tunnels through shells or builds solid struts). Mirror applies; Ctrl+Z undoes.");
                ui.Button(BridgeModeNames[(int)bridgeMode], Ui.Callback(() => { CycleBridgeMode(); __instance.RequestRedraw(); }), bridgeTip);
                if (bridgeMode == BridgeMode.Weld)
                {
                    ui.Slider("Merge pos (%)", bridgeMergeFactor * 100f, 0, 100, Ui.FloatCallback(v => bridgeMergeFactor = Math.Clamp(MathF.Round(v) / 100f, 0f, 1f)));
                }
                else if (bridgeMode == BridgeMode.CanvasBoot)
                {
                    ui.Slider("Bridge cuts", bridgeCuts, 2, 32, Ui.FloatCallback(v => bridgeCuts = Math.Clamp((int)Math.Round(v), 2, 32)));
                    ui.Slider("Boot slack (%)", bridgeBootSlack, 100, 140, Ui.FloatCallback(v => bridgeBootSlack = Math.Clamp(MathF.Round(v), 100f, 140f)));
                    ui.Slider("Boot pleats", bridgeBootPleats, 0, 10, Ui.FloatCallback(v => bridgeBootPleats = Math.Clamp((int)Math.Round(v), 0, 10)));
                    ui.ToggleField("Smooth shade", bridgeSmoothShade, Ui.BoolCallback(v => bridgeSmoothShade = v),
                        "On: smooth shading across interior bridge rungs. Off: crisp faceted edges.");
                }
                else
                {
                    ui.Slider("Bridge cuts", bridgeCuts, 0, 32, Ui.FloatCallback(v => bridgeCuts = (int)Math.Round(v)));
                    if (bridgeMode != BridgeMode.Linear)
                    {
                        ui.Slider("Smoothness (%)", bridgeSmooth, 0, 200, Ui.FloatCallback(v => bridgeSmooth = MathF.Round(v)));
                        ui.Slider("Start angle (°)", bridgeStartAngle, -90, 90, Ui.FloatCallback(v => bridgeStartAngle = MathF.Round(v)));
                        ui.Slider("End angle (°)", bridgeEndAngle, -90, 90, Ui.FloatCallback(v => bridgeEndAngle = MathF.Round(v)));
                        ui.ToggleField("Flip smooth dir", bridgeFlipSmooth, Ui.BoolCallback(v => bridgeFlipSmooth = v),
                            "Reverse the Hermite / spline curve tangent direction so Surface and Spline bridges bow the opposite way.");
                    }
                    ui.Slider("Arch (mm)", bridgeArchMm, -500, 500, Ui.FloatCallback(v => bridgeArchMm = MathF.Round(v)));
                    ui.Slider("Profile (%)", bridgeProfile, -100, 100, Ui.FloatCallback(v => bridgeProfile = MathF.Round(v)));
                    ui.Slider("Bulge (%)", bridgeBulge, -100, 100, Ui.FloatCallback(v => bridgeBulge = MathF.Round(v)));
                    ui.Button($"Bulge dir: {BridgeBulgeDirLabel}", Ui.Callback(() => { StepBridgeBulgeDir(1); __instance.RequestRedraw(); }),
                        new Tip("Bulge direction", "Choose which direction Bulge (%) displaces intermediate rings: Auto (outward normal), Flip (inverted normal), Up (Y), Side (X), or Forward (Z)."));
                    ui.ToggleField("Smooth shade", bridgeSmoothShade, Ui.BoolCallback(v => bridgeSmoothShade = v),
                        "On: smooth shading across interior bridge rungs. Off: crisp faceted welded armour plates.");
                    ui.ToggleField("Closed cyclic loft", bridgeClosedLoft, Ui.BoolCallback(v => bridgeClosedLoft = v),
                        "For 3+ loops, also bridge the last loop back into the first to form a closed cyclic tube.");
                    ui.Button("Reset curve", Ui.Callback(() => { ResetBridgeCurve(); __instance.RequestRedraw(); }),
                        new Tip("Reset curve", "Reset start/end angles, arch, sweep, lean, profile, and bulge back to neutral."));
                }
                ui.Slider("Twist / offset", bridgeTwist, -16, 16, Ui.FloatCallback(v => bridgeTwist = Math.Clamp((int)Math.Round(v), -16, 16)));
                ui.Button("Bridge / Loft", Ui.Callback(() => Bridge(__instance)), bridgeTip);
                if (isEdge)
                {
                    var gridTip = new Tip("Grid fill", "In Edges mode, select a single closed boundary loop to fill the hole with a smooth curved quad grid matching surrounding plate normals. Use Smoothness (%) for dome curvature and Twist / offset to rotate corner placement.");
                    ui.Button("Grid fill hole", Ui.Callback(() => GridFill(__instance)), gridTip);
                }
            }
            if (isVertex)
            {
                var circleTip = new Tip("Circle", "In Points mode, select at least three points around a loop. Circle spaces them evenly on a flat circle around their centre. To make a smoother circle, add more points with Loop cut first. Mirror applies; Ctrl+Z undoes the edit.");
                ui.Button("Circle selected points", Ui.Callback(() => Circle(__instance)), circleTip);
            }
        }

        if (isCorners)
        {
            Ui.Section(layout, "Corners");
            ui.InfoField("Smart corners picks how each Auto corner\nthickens, to meet the plates round it.", 2);
            var cornersTip = new Tip("Smart corners", "For every corner left on Auto (selected faces, or the whole shape if none are selected), tries the game's own " +
                "thickening ways: straight in, along the point, along an edge. It keeps the one whose inside corner lands nearest where this plate's inside " +
                "meets its neighbours': no plates poking through, no gaps at joints, no spikes at sharp corners. Corners set on purpose are left alone. " +
                "Saved with the design, so everyone sees the same plates. Mirror applies; Ctrl+Z undoes it.");
            ui.Button("Smart corners", Ui.Callback(() => SmartCornersTool(__instance)), cornersTip);
        }

        if (isVertex || isCorners)
        {
            Ui.Section(layout, "Mirror fixes");
            ui.InfoField("Fix mirror aligns nearly matching points.\nPoints with no matching partner are selected.", 2);
            var fixTip = new Tip("Fix mirror", "Points nearly each other's mirror image (within the distance below) are made exactly so, and points " +
                "that near the middle go onto it, so the editor's Mirror moves them together again. Selected points only, or the whole shape if none are selected. " +
                "Points left with no mirror image are selected afterwards: the two sides differ there (merged, split or filled on one side only).");
            ui.Slider("Pair gap (mm)", mirrorMm, 0.5f, 50, Ui.FloatCallback(v => mirrorMm = MathF.Round(v * 2) / 2));
            ui.Button(KeepNames[(int)mirrorKeep], Ui.Callback(() => { CycleMirrorKeep(); __instance.RequestRedraw(); }), fixTip);
            ui.Button("Fix mirror", Ui.Callback(() => FixMirror(__instance)), fixTip);
            ui.ToggleField("Mirror merges", Plugin.MirrorMerge?.Value ?? true, Ui.BoolCallback(v => { if (Plugin.MirrorMerge != null) Plugin.MirrorMerge.Value = v; }),
                "With Mirror on, the game's Merge (M) merges the mirrored points on the other side too, in the same step (Ctrl+Z undoes both).");
            ui.ToggleField("Mirror splits", Plugin.MirrorSplit?.Value ?? true, Ui.BoolCallback(v => { if (Plugin.MirrorSplit != null) Plugin.MirrorSplit.Value = v; }),
                "With Mirror on, the game's Split cuts the mirrored edge on the other side too, in the same step (Ctrl+Z undoes both). Off: it cuts one side only, as the game does.");
        }
    });

    /// Mod Options' View settings (they were the mesh panel's View and lighting section).
    static string? BridgeSelectionHint(PlateStructureEditor e, MeshEditType selectType)
    {
        var mesh = e.meshEditor?.Mesh?.EditMesh;
        if (mesh == null) return null;
        if (selectType == MeshEditType.Face)
        {
            int fc = mesh.selectedFaceCount;
            if (fc == 0) return null;
            return fc >= 2 ? $"Ready: {fc} faces selected (Bridge Faces: tunnel or strut)" : "Select at least 2 separate faces to bridge.";
        }
        if (selectType == MeshEditType.Edge)
        {
            int ec = mesh.selectedEdgeCount;
            if (ec == 0) return null;
            return ec >= 2 ? $"Ready: {ec} edges selected (Bridge / Loft / Grid Fill)" : "Select a second edge chain (or a closed loop to Grid Fill).";
        }
        return null;
    }

    internal static void DrawViewOptions(IGUIElementDrawer ui, Action<object> keep)
    {
        void Toggle(string label, bool value, Action<bool> set, string tip)
        {
            var change = Ui.BoolCallback(set);
            keep(change);
            ui.ToggleField(label, value, change, tip);
        }
        ui.InfoField($"{Keybinds.Shown("ortho")}: orthographic view. {Keybinds.Shown("front")} / {Keybinds.Shown("side")} / {Keybinds.Shown("top")}: front, side, top; with Ctrl, back and the other side.", 2);
        Toggle("Zoom in close", closeZoom, v => closeZoom = v, "Lets the camera move close to small parts for detailed editing.");
        Toggle("Straight views", orthoLock, v => orthoLock = v,
            "Orthographic view snaps to front, back, sides or top (orbiting flips between them). Off: orbit freely.");
        Toggle("Whole view", orthoWhole, v =>
        {
            orthoWhole = v;
            if (!v && ortho) { var cam = Camera.main; if (cam != null && orbit != null) cam.transform.position = orbit.AppliedPosition; }
        }, "Orthographic view: the camera steps back so it never cuts into the vehicle when you zoom in close. " +
            "Off: it stays where the game puts it, and zooming in close shows the inside.");
        Toggle("Ortho sizes", orthoMeasure, v => orthoMeasure = v,
            "Orthographic view, looking straight from the front, back, side or top: the vehicle's overall size across the screen " +
            "(under it) and up the screen (beside it), to the centimetre. Antennas aren't counted.");
        var zoom = Ui.FloatCallback(v => orthoZoom = MathF.Round(v) / 100);
        keep(zoom);
        ui.Slider("Ortho zoom (%)", orthoZoom * 100, 10, 1000, zoom);
        var pick = Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<Il2CppSystem.Action<int>>(new Action<int>(i => backdrop = i))!;
        keep(pick);
        ui.InfoField("Orthographic backdrop: scene keeps the sky and map; grey, white and black show only the vehicle.", 2);
        ui.TabGroup(pick, backdrop, BackdropNames.Select(n => n["Backdrop: ".Length..]).ToArray());
    }
}

/// Turrets can be copied with Alt and mirrored like other parts: the game's turret ring part says it can't be duplicated
/// or mirrored, and this lets it, in memory, as the game reads its part files (no game file changes). Copying a ring
/// copies everything on it too (turret body, guns, ...), each copy on the copy of its own parent.
[HarmonyPatch]
public static class TurretCopy
{
    [HarmonyPrefix, HarmonyPatch(typeof(Sprocket.VehicleDesigner.Operations.VehicleOperations), nameof(Sprocket.VehicleDesigner.Operations.VehicleOperations.Duplicate))]
    static void WholeTurret(ref Il2CppReferenceArray<Sprocket.Vehicles.ISoftVehicleObject> instances,
        out List<(Sprocket.Vehicles.VehicleObject Part, Sprocket.Vehicles.VehicleObject Parent)> __state)
    {
        // Per-call pairs survive nested duplication without retaining old parts between calls.
        var added = new List<(Sprocket.Vehicles.VehicleObject Part, Sprocket.Vehicles.VehicleObject Parent)>();
        __state = added;
        Il2CppReferenceArray<Sprocket.Vehicles.ISoftVehicleObject>? more = null;
        var given = instances;
        Ui.Guard("Turret copy", () => more = WithEverythingOnRings(given, added));
        if (more != null) instances = more;
        else added.Clear();
    }

    static Il2CppReferenceArray<Sprocket.Vehicles.ISoftVehicleObject>? WithEverythingOnRings(
        Il2CppReferenceArray<Sprocket.Vehicles.ISoftVehicleObject> instances,
        List<(Sprocket.Vehicles.VehicleObject Part, Sprocket.Vehicles.VehicleObject Parent)> added)
    {
        var sources = instances.Select(i => i?.Object).Where(o => o != null).ToList();
        if (!sources.Any(o => o!.GUID == Conversion.RingGuid)) return null;
        var have = sources.Select(o => o!.Pointer).ToHashSet();
        void Take(Sprocket.Vehicles.VehicleObject parent)
        {
            var children = parent.GetComponent<Sprocket.Vehicles.VehicleTransform>()?.Children;
            if (children == null) return;
            for (int i = 0; i < children.Cast<Il2CppSystem.Collections.Generic.IReadOnlyCollection<Sprocket.Vehicles.VehicleTransform>>().Count; i++)
                if (children[i]?.VehicleObject is { } child && have.Add(child.Pointer)) { added.Add((child, parent)); Take(child); }
        }
        foreach (var ring in sources.Where(o => o!.GUID == Conversion.RingGuid).ToList()) Take(ring!);
        if (added.Count == 0) return null;
        Plugin.ModLog.LogInfo($"Turret copy: copying {added.Count} parts on the ring too");
        return new Il2CppReferenceArray<Sprocket.Vehicles.ISoftVehicleObject>(instances.Concat(added.Select(a => a.Part.GetReference())).ToArray());
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Sprocket.VehicleDesigner.Operations.VehicleOperations), nameof(Sprocket.VehicleDesigner.Operations.VehicleOperations.Duplicate))]
    static void Reattach(Sprocket.VehicleDesigner.Operations.VehicleOperations __instance, Sprocket.Vehicles.Operations.Duplicate __result, int groupID,
        List<(Sprocket.Vehicles.VehicleObject Part, Sprocket.Vehicles.VehicleObject Parent)>? __state) => Ui.Guard("Turret copy", () =>
    {
        if (__state == null) return;
        try
        {
            if (__state.Count == 0 || __result == null) return;
            int moved = 0, missing = 0;
            foreach (var (part, parent) in __state)
            {
                var copy = __result.GetDupe(part);
                var copyParent = __result.GetDupe(parent);
                if (copy == null || copyParent == null) { missing++; continue; }
                if (copy.GetComponent<Sprocket.Vehicles.VehicleTransform>()?.Parent?.VehicleObject?.Pointer == copyParent.Pointer) continue;
                __instance.SetParent(copyParent.GetReference(), new Il2CppReferenceArray<Sprocket.Vehicles.ISoftVehicleObject>(new[] { copy.GetReference() }), groupID);
                moved++;
            }
            Plugin.ModLog.LogInfo($"Turret copy: {__state.Count} parts copied with the ring; {moved} moved onto the new ring, {__state.Count - moved - missing} already on it" +
                                  (missing > 0 ? $", {missing} copies not found" : ""));
        }
        finally { __state.Clear(); }
    });

    [HarmonyFinalizer, HarmonyPatch(typeof(Sprocket.VehicleDesigner.Operations.VehicleOperations), nameof(Sprocket.VehicleDesigner.Operations.VehicleOperations.Duplicate))]
    static Exception? ClearCopyState(Exception? __exception,
        List<(Sprocket.Vehicles.VehicleObject Part, Sprocket.Vehicles.VehicleObject Parent)>? __state)
    {
        // The original native operation can fail before its postfix runs. Keep its exception unchanged.
        __state?.Clear();
        return __exception;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PartDefinitionIO), nameof(PartDefinitionIO.DeserializePartDefinitionJSON))]
    static void AllowCopy(PartDefinition __result) => Ui.Guard("Turret copy", () =>
    {
        if (__result?.guid != Conversion.RingGuid || __result.transform == null) return;
        __result.transform.options |= PartOptions.Duplication | PartOptions.Mirroring;
        Plugin.ModLog.LogInfo("Turret copy: turret rings can be copied with Alt and mirrored");
    });

    /// What the game does when it makes a turret's mirror twin (for the log): the twin, and what's on each.
    [HarmonyPostfix, HarmonyPatch(typeof(Sprocket.VehicleDesigner.Operations.Place.PlaceOperation), nameof(Sprocket.VehicleDesigner.Operations.Place.PlaceOperation.ApplyDuplicateMirrorState))]
    static void Mirrored(Sprocket.Vehicles.VehicleTransform targetTransform, bool mirrorRequested) => Ui.Guard("Turret mirror", () =>
    {
        var part = targetTransform?.VehicleObject;
        if (part == null || part.GUID != Conversion.RingGuid) return;
        var twin = targetTransform!.Mirror;
        int Count(Sprocket.Vehicles.VehicleTransform? t) => t?.Children?.Cast<Il2CppSystem.Collections.Generic.IReadOnlyCollection<Sprocket.Vehicles.VehicleTransform>>().Count ?? -1;
        string line = $"Turret mirror: ring {(int)part.VUID} mirror requested={mirrorRequested}, mirrored={targetTransform.IsMirrored}, twin ring={(twin?.VehicleObject is { } o ? ((int)o.VUID).ToString() : "none")}, " +
                      $"parts on it {Count(targetTransform)}, on the twin {Count(twin)}";
        if (line != lastMirrorLine) Plugin.ModLog.LogInfo(lastMirrorLine = line); // called every frame while placing: new news only
    });

    static string lastMirrorLine = "";
}
