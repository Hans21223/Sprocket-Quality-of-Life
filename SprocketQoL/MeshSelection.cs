using HarmonyLib;
using Il2CppInterop.Runtime;
using Sprocket.MeshEditing;
using Sprocket.Factions;
using Sprocket.MeshEditing.Operations;
using Sprocket.PlateMesh;
using Sprocket.Vehicles;
using Sprocket.Vehicles.PlateStructures;
using Sprocket.Vehicles.PlateStructures.Design;
using UnityEngine;
using UnityEngine.InputSystem;
using N2 = System.Numerics.Vector2;
using N3 = System.Numerics.Vector3;

namespace SprocketQoL;

/// Changes only the hit query: native selection modes, undo, box selection and
/// transform routing continue to consume the normal SampleResult.
[HarmonyPatch]
internal static class MeshSelection
{
    static bool unavailable;
    static readonly CandidateCycle cycle = new();
    static readonly CandidateCycle partCycle = new();
    static readonly SelectionMemory selections = new();
    static SelectionSetStore? library;
    static readonly HashSet<(string Design,long Part,string Geometry)> hydrated=new();
    sealed record Hover(Vector2 A, Vector2 B, bool Edge, int Ordinal, int Count, int Frame,
        float? LengthMm = null, bool IsOccluded = false, Vector2 ClosestPixel = default, float DistancePx = 0f);
    sealed record HoveredFaceInfo(Face Face, int Frame, int Ordinal, int Count, bool IsOccluded,
        Vector2 LoopEdgeA, Vector2 LoopEdgeB, bool HasLoopEdge);
    sealed record PartOverlapHover(VehicleObject Part, string Name, int Ordinal, int Count, int Frame);

    static GUIStyle? hoverPillStyle;
    static Hover? hovered;
    static HoveredFaceInfo? hoveredFace;
    static PartOverlapHover? partOverlap;
    static EditMesh? sampledMesh;
    static MeshOperatorContext? sampledContext;
    static int ticked = -1;
    internal static int SelectionStamp { get; private set; }
    static readonly Dictionary<IntPtr,(MeshSelectOp Op,Action<EditMesh> Apply)> recalls=new();
    static readonly Dictionary<IntPtr,IntPtr> recallHistory=new();

    // Managed mesh snapshot cache (< 0.08 ms crossesNear edge projection — zero per-edge IL2CPP reads!)
    sealed class ManagedMeshSnapshot
    {
        public IntPtr MeshPtr;
        public int VertCount, EdgeCount, FaceCount, UndoCount, TransformFrame;
        public N3[] LocalVerts = Array.Empty<N3>();
        public (int V0, int V1, bool Deleted)[] LocalEdges = Array.Empty<(int, int, bool)>();
    }
    static ManagedMeshSnapshot? meshSnap;

    // Pre-allocated Physics.RaycastNonAlloc buffer for cross-part occlusion & Part-mode overlap cycling
    static readonly RaycastHit[] rayHitsBuf = new RaycastHit[16];
    static readonly List<VehicleObject> partOverlapHits = new();

    // Recalls run as DeselectAllOps: MeshSelectOp's own ExecuteSelection is empty, and the game shares that lone `ret`
    // with about 4,000 other methods, so hooking it hooked them all (a crash at start).
    [HarmonyPrefix,HarmonyPatch(typeof(DeselectAllOp),nameof(DeselectAllOp.ExecuteSelection))]
    static bool ApplyNamedSelection(MeshSelectOp __instance,MeshOperatorContext context)
    {
        SelectionStamp++;
        if(!recalls.TryGetValue(__instance.Pointer,out var recall))return true;
        Ui.Guard("Recall selection",()=>recall.Apply(context.editor.Mesh.EditMesh));
        return false;
    }
    [HarmonyPrefix,HarmonyPatch(typeof(Operations.Operation),nameof(Operations.Operation.ReleaseInternal))]
    static void ReleaseSelection(Operations.Operation __instance)
    {
        SelectionStamp++;
        if(recallHistory.Remove(__instance.Pointer,out var op))recalls.Remove(op);
    }
    [HarmonyPrefix,HarmonyPatch(typeof(Operations.Operation),nameof(Operations.Operation.CancelInternal))]
    static void CancelSelection(Operations.Operation __instance)=>ReleaseSelection(__instance);
    // Unity samples on its main thread. Reuse the native broad-phase output instead
    // of allocating a native list, or reading every element through interop, each frame.
    static readonly Il2CppSystem.Collections.Generic.List<int> candidates = new();
    readonly record struct SampleKey(int UndoCount, int SceneGen, int TransformFrame, IntPtr Mesh, IntPtr Context, ElementType Type, bool XRay,
        Vector2 Pointer, Vector2 Size, float Radius, float SurfaceAllowance, float Near, float Far,
        Matrix4x4 Projection, Matrix4x4 View, Matrix4x4 WorldToMesh, Matrix4x4 CameraToWorld, Matrix4x4 CameraProjection,
        int Vertices, int Edges, int Faces, int Loops);
    static (SampleKey Key, SampleResult Result)? lastSample;
    readonly record struct TickKey(IntPtr Mesh, MeshEditType SelectType, bool XRay, Vector2 MousePos,
        Matrix4x4 CamToWorld, Matrix4x4 CamProj, Matrix4x4 MeshToWorld,
        int VertCount, int EdgeCount, int FaceCount, int UndoCount, int SceneGen);
    static TickKey? lastTickKey;

    static ManagedMeshSnapshot GetManagedSnapshot(EditMesh mesh, int undoCount)
    {
        int vc = mesh.vertices.Count, ec = mesh.edges.Count, fc = mesh.faces.Count;
        int tf = Hotkeys.TransformFrame;
        if (meshSnap != null && meshSnap.MeshPtr == mesh.Pointer && meshSnap.VertCount == vc
            && meshSnap.EdgeCount == ec && meshSnap.FaceCount == fc
            && meshSnap.UndoCount == undoCount && meshSnap.TransformFrame == tf)
            return meshSnap;

        var verts = new N3[vc];
        for (int i = 0; i < vc; i++)
        {
            var p = mesh.vertices[i].position;
            verts[i] = new N3(p.x, p.y, p.z);
        }
        var edges = new (int V0, int V1, bool Deleted)[ec];
        for (int i = 0; i < ec; i++)
        {
            var e = mesh.edges[i];
            bool del = e.HasFlag(ElementFlags.Delete) || e.v0 == null || e.v1 == null;
            edges[i] = del ? (-1, -1, true) : (e.v0!.index, e.v1!.index, false);
        }
        return meshSnap = new ManagedMeshSnapshot
        {
            MeshPtr = mesh.Pointer,
            VertCount = vc,
            EdgeCount = ec,
            FaceCount = fc,
            UndoCount = undoCount,
            TransformFrame = tf,
            LocalVerts = verts,
            LocalEdges = edges,
        };
    }

    static int CycleStepThisFrame()
    {
        if (MeshAssistSettings.CyclePicking?.Value == false || Blocked()) return 0;
        if (Keybinds.Pressed("cycleSelection")) return 1;
        if (MeshAssistSettings.AltScrollCycle?.Value != false
            && Keyboard.current?.altKey.isPressed == true
            && Mouse.current is { } mouse)
        {
            // Yield cleanly when another interactive tool or UI is active
            if (ToolDragAssist.Active || PipeGizmoSession.Active || InputShield.Claimed
                || DesignEditor.Instance?.Core?.Editor?.OperationInProgress == true)
                return 0;
            float sy = mouse.scroll.ReadValue().y;
            if (sy > 0.01f) return -1;
            if (sy < -0.01f) return 1;
        }
        return 0;
    }

    static bool BlockedByOtherPart(Camera camera, MeshOperatorContext context, Vector2 screenPx, Vector2 size, Vector3 localTarget, IntPtr activePartPtr)
    {
        if (MeshAssistSettings.RespectOtherParts?.Value == false || activePartPtr == IntPtr.Zero) return false;
        try
        {
            var worldTarget = context.MeshToWorld.MultiplyPoint3x4(localTarget);
            var ray = camera.ViewportPointToRay(new Vector3(screenPx.x / size.x, screenPx.y / size.y, 0f));
            float dist = Vector3.Distance(ray.origin, worldTarget);
            if (!float.IsFinite(dist) || dist <= 0.02f) return false;

            int hitCount = Physics.RaycastNonAlloc(ray, rayHitsBuf, dist - 0.008f);
            if (hitCount <= 0) return false;
            var hidden = IsolateView.HiddenVuids();
            for (int i = 0; i < hitCount; i++)
            {
                var col = rayHitsBuf[i].collider;
                if (col == null) continue;
                var vo = col.GetComponentInParent<VehicleObject>();
                if (vo == null || vo.Pointer == activePartPtr) continue;
                if (hidden.Contains((int)vo.VUID)) continue;
                return true;
            }
        }
        catch { }
        return false;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(PickOp), nameof(PickOp.Sample))]
    static bool Sample(EditMesh mesh, MeshOperatorContext context, ElementType type, bool xRayMode, ref SampleResult __result)
    {
        if (unavailable || Plugin.BetterMeshPicking?.Value == false
            || type is not (ElementType.Vertex or ElementType.Edge or ElementType.Face))
        { hovered = null; hoveredFace = null; return true; }
        try
        {
            var camera = context?.Observer;
            if (mesh == null || context == null || camera == null) return true;
            if (mesh.vertices.Count > ushort.MaxValue || mesh.edges.Count > ushort.MaxValue
                || mesh.faces.Count > ushort.MaxValue || mesh.loops.Count > ushort.MaxValue) return true;
            var size = context.ScreenSize;
            var pointer = context.PointerPosition;
            if (size.x <= 0 || size.y <= 0 || !Finite(pointer.x) || !Finite(pointer.y)) return true;
            if (pointer.x < 0 || pointer.y < 0 || pointer.x >= size.x || pointer.y >= size.y) return true;
            float requested = Plugin.MeshPickRadius?.Value ?? 14;
            float radius = Finite(requested) ? Math.Clamp(requested, 4, 35) : 14;
            float near = Math.Max(1e-5f, camera.nearClipPlane), far = camera.farClipPlane;
            if (!Finite(near) || !Finite(far) || far <= near) return true;
            sampledMesh = mesh; sampledContext = context;
            const ElementType indexed = ElementType.Vertex | ElementType.Edge | ElementType.Face | ElementType.Loop;
            bool reindexed = (mesh.GetIndexDirtyFlags() & indexed) != 0;
            if (reindexed) mesh.ReIndex(indexed);
            var projection = Matrix4x4.identity;
            context.GetPerspectiveMatrix(ref projection); // P * V, without the mesh transform
            projection *= context.MeshToWorld;
            var view = context.ViewMatrix * context.MeshToWorld;
            float surfaceMm = Plugin.MeshSurfaceAllowance?.Value ?? MeshPicking.DefaultSurfaceAllowanceMm;
            int undoCount = DesignEditor.Instance?.Core?.Editor?.ops?.UndoCount ?? -1;
            var sampleKey = new SampleKey(undoCount, VehicleSceneCache.Generation, Hotkeys.TransformFrame, mesh.Pointer, context.Pointer, type, xRayMode,
                pointer, size, radius, surfaceMm, near, far, projection, view, context.WorldToMesh,
                camera.cameraToWorldMatrix, camera.projectionMatrix, mesh.vertices.Count, mesh.edges.Count, mesh.faces.Count, mesh.loops.Count);
            bool leftClick = Mouse.current?.leftButton.wasPressedThisFrame == true;
            bool rightClick = Mouse.current?.rightButton.wasPressedThisFrame == true;
            int cycleStep = CycleStepThisFrame();
            if (leftClick || rightClick) SelectionStamp++;
            // Stationary-cursor cache: skip full broad-phase + projection when view, pointer, and mesh state are unchanged.
            if (!reindexed && !leftClick && !rightClick && cycleStep == 0
                && DesignEditor.Instance?.Core?.Editor?.OperationInProgress != true
                && lastSample is { } last && last.Key.Equals(sampleKey))
            {
                if (hovered != null) hovered = hovered with { Frame = Time.frameCount };
                if (hoveredFace != null) hoveredFace = hoveredFace with { Frame = Time.frameCount };
                __result = last.Result;
                return false;
            }

            float Depth(Vector3 p) => -(view.m20 * p.x + view.m21 * p.y + view.m22 * p.z + view.m23);
            float DepthN(N3 p) => -(view.m20 * p.X + view.m21 * p.Y + view.m22 * p.Z + view.m23);
            N2 Project(Vector3 p)
            {
                float w = projection.m30 * p.x + projection.m31 * p.y + projection.m32 * p.z + projection.m33;
                float x = projection.m00 * p.x + projection.m01 * p.y + projection.m02 * p.z + projection.m03;
                float y = projection.m10 * p.x + projection.m11 * p.y + projection.m12 * p.z + projection.m13;
                return new((x / w + 1) * .5f * size.x, (y / w + 1) * .5f * size.y);
            }
            N2 ProjectN(N3 p)
            {
                float w = projection.m30 * p.X + projection.m31 * p.Y + projection.m32 * p.Z + projection.m33;
                float x = projection.m00 * p.X + projection.m01 * p.Y + projection.m02 * p.Z + projection.m03;
                float y = projection.m10 * p.X + projection.m11 * p.Y + projection.m12 * p.Z + projection.m13;
                return new((x / w + 1) * .5f * size.x, (y / w + 1) * .5f * size.y);
            }

            bool Visible(Vector3 target, MeshPicking.Hit hit, ICollection<int> own)
            {
                if (xRayMode) return true;
                var ray = camera.ViewportPointToRay(new Vector3(hit.ClosestPixel.X / size.x, hit.ClosestPixel.Y / size.y, 0));
                var origin = context.WorldToMesh.MultiplyPoint3x4(ray.origin);
                var localRay = context.WorldToMesh.MultiplyVector(ray.direction);
                float unitsPerMetre = localRay.magnitude;
                if (!Finite(unitsPerMetre) || unitsPerMetre <= 0) return false;
                var direction = localRay / unitsPerMetre;
                float distance = Vector3.Dot(target - origin, direction);
                if (!Finite(distance)) return false;
                float tolerance = Math.Max(1e-5f * unitsPerMetre, Math.Abs(distance) * 1e-6f);
                if (distance < -tolerance) return false;
                float allowance = MeshPicking.SurfaceAllowance(surfaceMm, unitsPerMetre);
                return MeshPicking.InView(distance, tolerance, own, (from, length) =>
                    MeshSampling.RaycastFaces(mesh, origin + direction * from, direction, length, out MeshSampling.ElementHit face, FaceMode.Both)
                        ? (face.index, face.distance) : null, allowance);
            }

            bool throughPlate = !xRayMode && MeshAssistSettings.ThroughPlateCycle?.Value != false && MeshAssistSettings.CyclePicking?.Value != false;
            var pickOpts = new MeshPicking.PickingOptions(
                FrontDepthPriority: MeshAssistSettings.FrontDepthPriority?.Value != false,
                DepthBiasWeight: 1.0f,
                CornerEdgeDisambiguation: true);
            IntPtr activePartPtr = Hotkeys.Current?.Component?.VehicleObject?.Pointer ?? IntPtr.Zero;
            int stackLimit = MeshAssistSettings.CyclePicking?.Value == false ? 1 : 32;

            var endpoints = new Dictionary<int, (Vector3 A, Vector3 B)>();
            MeshPicking.ScreenEdge? ProjectEdgeCoords(int id, N3 a, N3 b)
            {
                float za = DepthN(a), zb = DepthN(b);
                if (!MeshPicking.TryClipNear(za, zb, near, out var clip) || za > far && zb > far) return null;
                float from = clip.From, to = clip.To;
                if (za > far) from = Math.Max(from, (far - za) / (zb - za));
                if (zb > far) to = Math.Min(to, (far - za) / (zb - za));
                if (from > to) return null;
                var clippedA = a + (b - a) * from;
                var clippedB = a + (b - a) * to;
                var screenA = ProjectN(clippedA); var screenB = ProjectN(clippedB);
                if (!Finite(screenA.X) || !Finite(screenA.Y) || !Finite(screenB.X) || !Finite(screenB.Y)
                    || Math.Max(screenA.X, screenB.X) < pointer.x - radius || Math.Min(screenA.X, screenB.X) > pointer.x + radius
                    || Math.Max(screenA.Y, screenB.Y) < pointer.y - radius || Math.Min(screenA.Y, screenB.Y) > pointer.y + radius) return null;
                endpoints[id] = (new Vector3(a.X, a.Y, a.Z), new Vector3(b.X, b.Y, b.Z));
                return new(id, screenA, screenB, DepthN(clippedA), DepthN(clippedB), From: from, To: to);
            }
            MeshPicking.ScreenEdge? ProjectEdge(Edge edge, int id)
            {
                if (edge.HasFlag(ElementFlags.Delete) || edge.v0 == null || edge.v1 == null) return null;
                var a = edge.v0.position; var b = edge.v1.position;
                return ProjectEdgeCoords(id, new N3(a.x, a.y, a.z), new N3(b.x, b.y, b.z));
            }
            bool EdgeVisible(MeshPicking.Hit hit) => Visible(
                Vector3.LerpUnclamped(endpoints[hit.Id].A, endpoints[hit.Id].B, hit.SegmentT), hit, FacesAround(mesh, null, mesh.edges[hit.Id]).Keys);

            // Apply cross-part occlusion demotion ONLY to the winning Stage-1 candidate (zero cost when stationary)
            IReadOnlyList<MeshPicking.RankedHit> ApplyCrossPartDemotion(IReadOnlyList<MeshPicking.RankedHit> ranked, Func<MeshPicking.Hit, Vector3> localPosOf)
            {
                if (xRayMode || ranked.Count == 0 || ranked[0].IsOccluded || MeshAssistSettings.RespectOtherParts?.Value == false || activePartPtr == IntPtr.Zero)
                    return ranked;
                var top = ranked[0];
                if (!BlockedByOtherPart(camera, context, new Vector2(top.Hit.ClosestPixel.X, top.Hit.ClosestPixel.Y), size, localPosOf(top.Hit), activePartPtr))
                    return ranked;
                var list = new List<MeshPicking.RankedHit>(ranked.Count);
                for (int i = 1; i < ranked.Count; i++) list.Add(ranked[i]);
                if (throughPlate) list.Add(new MeshPicking.RankedHit(top.Hit, IsOccluded: true));
                return list;
            }

            candidates.Clear();
            var result = Empty(type);
            IReadOnlyList<MeshPicking.RankedHit> rankedHits = Array.Empty<MeshPicking.RankedHit>();
            int ordinal = -1;
            MeshPicking.RankedHit? ChooseRanked(IReadOnlyList<MeshPicking.RankedHit> stack)
            {
                rankedHits = stack;
                if (stack.Count == 0) { ordinal = -1; return null; }
                string scope = $"{DesignEditor.Instance?.Core?.Target?.Pointer}:{context.editor?.Pointer}:{mesh.Pointer}:{type}:{xRayMode}";
                ordinal = cycle.Choose(scope, new(pointer.x, pointer.y), stack.Select(h => h.Hit.Id).ToArray(), cycleStep, Time.frameCount);
                if (ordinal < 0) return null;
                var chosen = stack[ordinal];
                // Uncycled normal hover strictly returns Stage 1 (never auto-picks through-plate occluded targets unless cycled or X-Ray)
                if (chosen.IsOccluded && !cycle.HasCycled && !xRayMode)
                {
                    ordinal = -1;
                    return null;
                }
                return chosen;
            }

            if (type == ElementType.Vertex)
            {
                hoveredFace = null;
                MeshSampling.GetVerticesInRadius(mesh, ref projection, pointer, size, radius, candidates);
                var points = new List<MeshPicking.ScreenPoint>(candidates.Count);
                var positions = new Dictionary<int, Vector3>(candidates.Count);
                for (int k = 0; k < candidates.Count; k++)
                {
                    int id = candidates[k];
                    if (id < 0 || id >= mesh.vertices.Count) continue;
                    var vertex = mesh.vertices[id];
                    if (vertex.HasFlag(ElementFlags.Delete)) continue;
                    var p = vertex.position;
                    float depth = Depth(p);
                    if (depth < near || depth > far) continue;
                    positions[id] = p;
                    points.Add(new(id, Project(p), depth));
                }
                var stack = MeshPicking.RankPointStack(points, new(pointer.x, pointer.y), radius,
                    isVisible: h => Visible(positions[h.Id], h, FacesAround(mesh, mesh.vertices[h.Id], null).Keys),
                    includeOccludedLayer: throughPlate,
                    options: pickOpts,
                    limit: stackLimit);
                stack = ApplyCrossPartDemotion(stack, h => positions[h.Id]);
                var pickedRanked = ChooseRanked(stack);
                if (pickedRanked is { } pr)
                {
                    var picked = pr.Hit;
                    var at = Project(positions[picked.Id]);
                    hovered = new(new(at.X, at.Y), new(at.X, at.Y), false, ordinal, rankedHits.Count, Time.frameCount,
                        LengthMm: null, IsOccluded: pr.IsOccluded, ClosestPixel: new(at.X, at.Y), DistancePx: picked.DistancePixels);
                    result.vertexIndex = picked.Id;
                    var incidentEdges = new List<MeshPicking.ScreenEdge>();
                    var vertex = mesh.vertices[picked.Id];
                    var first = vertex.firstEdge;
                    var edge = first;
                    for (int i = 0; edge != null && i < mesh.edges.Count; i++)
                    {
                        if (ProjectEdge(edge, edge.index) is { } projected) incidentEdges.Add(projected);
                        edge = edge.GetNextDiskEdge(vertex);
                        if (edge == null || edge.Pointer == first?.Pointer) break;
                    }
                    var linkedEdge = MeshPicking.PickEdge(incidentEdges, new(pointer.x, pointer.y), radius,
                        camera.orthographic, accept: EdgeVisible);
                    if (linkedEdge is { } along) result.edgeIndex = along.Id;
                    Incident(mesh, context, ref result);
                }
            }
            else if (type == ElementType.Edge)
            {
                hoveredFace = null;
                bool crossesNear = true;
                if (context.editor?.Mesh is { } target)
                {
                    var bounds = target.LocalBounds;
                    float centre = Depth(bounds.center);
                    var extent = bounds.extents;
                    float reach = Math.Abs(view.m20) * extent.x + Math.Abs(view.m21) * extent.y + Math.Abs(view.m22) * extent.z;
                    crossesNear = !Finite(centre) || !Finite(reach) || centre - reach <= near + 1e-5f;
                }
                var edges = new List<MeshPicking.ScreenEdge>();
                if (crossesNear)
                {
                    // Zero-IL2CPP-read managed snapshot path (< 0.08 ms on 15,000-edge hulls!)
                    var snap = GetManagedSnapshot(mesh, undoCount);
                    for (int i = 0; i < snap.LocalEdges.Length; i++)
                    {
                        var (v0, v1, del) = snap.LocalEdges[i];
                        if (del || v0 < 0 || v1 < 0 || v0 >= snap.LocalVerts.Length || v1 >= snap.LocalVerts.Length) continue;
                        if (ProjectEdgeCoords(i, snap.LocalVerts[v0], snap.LocalVerts[v1]) is { } projected)
                            edges.Add(projected);
                    }
                }
                else
                {
                    MeshSampling.GetEdgesInRadius(mesh, ref projection, pointer, size, radius, candidates);
                    for (int k = 0; k < candidates.Count; k++)
                    {
                        int id = candidates[k];
                        if (id < 0 || id >= mesh.edges.Count) continue;
                        if (ProjectEdge(mesh.edges[id], id) is { } projected) edges.Add(projected);
                    }
                }
                var stack = MeshPicking.RankEdgeStack(edges, new(pointer.x, pointer.y), radius, camera.orthographic,
                    isVisible: EdgeVisible,
                    includeOccludedLayer: throughPlate,
                    options: pickOpts,
                    limit: stackLimit);
                stack = ApplyCrossPartDemotion(stack, h => Vector3.LerpUnclamped(endpoints[h.Id].A, endpoints[h.Id].B, h.SegmentT));
                var pickedRanked = ChooseRanked(stack);
                if (pickedRanked is { } pr)
                {
                    var picked = pr.Hit;
                    var projectedEdge = edges.First(e => e.Id == picked.Id);
                    var edge = mesh.edges[picked.Id];
                    var wa = context.MeshToWorld.MultiplyPoint3x4(edge.v0.position);
                    var wb = context.MeshToWorld.MultiplyPoint3x4(edge.v1.position);
                    float? lengthMm = FeedbackQolMath.HoverEdgeLengthMm(new(wa.x, wa.y, wa.z), new(wb.x, wb.y, wb.z));
                    hovered = new(new(projectedEdge.A.X, projectedEdge.A.Y), new(projectedEdge.B.X, projectedEdge.B.Y), true,
                        ordinal, rankedHits.Count, Time.frameCount, lengthMm, pr.IsOccluded,
                        new(picked.ClosestPixel.X, picked.ClosestPixel.Y), picked.DistancePixels);
                    result.edgeIndex = picked.Id;
                    result.vertexIndex = (picked.SegmentT <= .5f ? edge.v0 : edge.v1).index;
                    Incident(mesh, context, ref result);
                }
            }
            else if (type == ElementType.Face)
            {
                hovered = null;
                var ray = context.PointerRay;
                var origin = context.WorldToMesh.MultiplyPoint3x4(ray.origin);
                var localRay = context.WorldToMesh.MultiplyVector(ray.direction);
                float unitsPerMetre = localRay.magnitude;
                if (!Finite(unitsPerMetre) || unitsPerMetre <= 0f) { hoveredFace = null; __result = result; return false; }
                var dir = localRay / unitsPerMetre;
                float stepTol = Math.Max(1e-4f * unitsPerMetre, 5e-4f);

                // Raycast stacked face layers front-to-back (up to 12 layers)
                var faceLayers = new List<(int FaceId, float Dist, bool Occluded)>();
                var seenFaceIds = new HashSet<int>();
                float rayFrom = 0f;
                for (int layer = 0; layer < 12; layer++)
                {
                    if (!MeshSampling.RaycastFaces(mesh, origin + dir * rayFrom, dir, far * unitsPerMetre, out MeshSampling.ElementHit fHit, FaceMode.Both))
                        break;
                    if (fHit.index < 0 || fHit.index >= mesh.faces.Count || !Finite(fHit.distance) || fHit.distance < 0f) break;
                    float totalDist = rayFrom + fHit.distance;
                    if (seenFaceIds.Add(fHit.index))
                    {
                        bool occ = layer > 0;
                        if (layer == 0 && !xRayMode && BlockedByOtherPart(camera, context, pointer, size, origin + dir * totalDist, activePartPtr))
                            occ = true;
                        faceLayers.Add((fHit.index, totalDist, occ));
                    }
                    rayFrom = totalDist + stepTol;
                }

                // Sliver-face click rescue: if direct ray missed (or hit a distant face), check narrow bevel faces near cursor
                if (faceLayers.Count == 0)
                {
                    MeshSampling.GetEdgesInRadius(mesh, ref projection, pointer, size, MathF.Min(radius, 10f), candidates);
                    var candFaces = new HashSet<int>();
                    for (int k = 0; k < candidates.Count; k++)
                    {
                        int eid = candidates[k];
                        if (eid < 0 || eid >= mesh.edges.Count) continue;
                        foreach (var fi in FacesAround(mesh, null, mesh.edges[eid]).Keys) candFaces.Add(fi);
                    }
                    int bestSliver = -1;
                    float bestSliverDist = float.MaxValue;
                    foreach (int fi in candFaces)
                    {
                        if (fi < 0 || fi >= mesh.faces.Count) continue;
                        var f = mesh.faces[fi];
                        if (f == null || f.HasFlag(ElementFlags.Delete)) continue;
                        var c3 = HoleQuality.Corners(f, v => v.position);
                        if (c3.Length < 3) continue;
                        var c2 = new N2[c3.Length];
                        bool ok = true;
                        float avgD = 0f;
                        for (int i = 0; i < c3.Length; i++)
                        {
                            float d = Depth(c3[i]);
                            if (d < near || d > far) { ok = false; break; }
                            avgD += d;
                            c2[i] = Project(c3[i]);
                        }
                        if (!ok || !MeshPicking.IsNarrowSliverFace(c2, 6f)) continue;
                        if (MeshPicking.FindClosestPolygonEdge(c2, new(pointer.x, pointer.y), out _, out float distPx) >= 0
                            && distPx <= 6f && avgD / c3.Length < bestSliverDist)
                        {
                            bestSliverDist = avgD / c3.Length;
                            bestSliver = fi;
                        }
                    }
                    if (bestSliver >= 0) faceLayers.Add((bestSliver, bestSliverDist, false));
                }

                // Filter to Stage 1 + Stage 2 (if throughPlate).
                // In X-Ray view (cutaway), Sprocket hides front-facing exterior walls so the player sees and clicks
                // the back-facing interior walls (Dot(face.normal, dir) > 0). Prioritize back-facing inside faces first
                // so clicking in X-Ray selects the inside face (matching vanilla Sprocket), keeping cutaway outside faces
                // reachable via Alt+N / Alt+Scroll cycling.
                var eligibleFaces = new List<MeshPicking.RankedHit>(faceLayers.Count);
                if (xRayMode)
                {
                    var insideFaces = new List<MeshPicking.RankedHit>(faceLayers.Count);
                    var outsideFaces = new List<MeshPicking.RankedHit>(faceLayers.Count);
                    foreach (var (fid, dist, _) in faceLayers)
                    {
                        var f = mesh.faces[fid];
                        bool isInside = f != null && Vector3.Dot(f.normal, dir) > 0f;
                        if (isInside)
                            insideFaces.Add(new MeshPicking.RankedHit(new MeshPicking.Hit(fid, 0f, dist, 0f, new(pointer.x, pointer.y)), IsOccluded: insideFaces.Count > 0));
                        else
                            outsideFaces.Add(new MeshPicking.RankedHit(new MeshPicking.Hit(fid, 0f, dist, 0f, new(pointer.x, pointer.y)), IsOccluded: true));
                    }
                    eligibleFaces.AddRange(insideFaces);
                    eligibleFaces.AddRange(outsideFaces);
                }
                else
                {
                    foreach (var (fid, dist, occ) in faceLayers)
                    {
                        if (occ && !throughPlate) continue;
                        eligibleFaces.Add(new MeshPicking.RankedHit(new MeshPicking.Hit(fid, 0f, dist, 0f, new(pointer.x, pointer.y)), occ));
                    }
                }

                var chosenFace = ChooseRanked(eligibleFaces);
                if (chosenFace is { } cf)
                {
                    int fid = cf.Hit.Id;
                    var f = mesh.faces[fid];
                    result.faceIndex = fid;

                    // Populate ALL 5 SampleResult fields using FindClosestPolygonEdge for directional Alt+RMB face loops!
                    var loops = new List<Loop>(4);
                    var firstL = f.firstLoop;
                    var curL = firstL;
                    for (int i = 0; curL != null && i < 8; i++)
                    {
                        loops.Add(curL);
                        curL = curL.next;
                        if (curL == null || curL.Pointer == firstL?.Pointer) break;
                    }
                    var screenCorners = new N2[loops.Count];
                    for (int i = 0; i < loops.Count; i++)
                        screenCorners[i] = Project(loops[i].vertex.position);

                    int closestIdx = MeshPicking.FindClosestPolygonEdge(screenCorners, new(pointer.x, pointer.y), out float edgeT, out _);
                    Vector2 leA = default, leB = default;
                    bool hasLe = false;
                    if (closestIdx >= 0 && closestIdx < loops.Count)
                    {
                        var cl = loops[closestIdx];
                        var nl = loops[(closestIdx + 1) % loops.Count];
                        result.loopIndex = cl.index;
                        if (cl.edge != null) result.edgeIndex = cl.edge.index;
                        result.vertexIndex = (edgeT <= 0.5f ? cl.vertex : nl.vertex).index;
                        leA = new(screenCorners[closestIdx].X, screenCorners[closestIdx].Y);
                        leB = new(screenCorners[(closestIdx + 1) % loops.Count].X, screenCorners[(closestIdx + 1) % loops.Count].Y);
                        hasLe = true;
                    }
                    hoveredFace = new HoveredFaceInfo(f, Time.frameCount, ordinal, rankedHits.Count, cf.IsOccluded, leA, leB, hasLe);
                }
                else hoveredFace = null;
            }
            if (ordinal < 0 && type != ElementType.Face) hovered = null;
            __result = result;
            lastSample = (sampleKey, result);
            return false;
        }
        catch (Exception ex)
        {
            lastSample = null;
            unavailable = true;
            Plugin.ModLog.LogWarning($"Better point and edge picking is off for this session; using the game's picker. {ex}");
            return true;
        }
    }

    static bool Blocked() => DesignEditor.Instance?.IsReady != true || DesignEditor.Instance.IsBusy
        || DesignEditor.Instance.Core?.Editor?.OperationInProgress == true || InputShield.Claimed
        || EditorModal.BlocksInput
        || QolMenu.IsOpen || RightClickMenu.Open || ObjTransfer.BlocksInput || MeshTools.Typing()
        || PhotoShot.Capturing || DrawingSheet.Capturing;

    internal static void Tick() => Ui.Guard("Selection assist", () =>
    {
        if (ticked == Time.frameCount) return;
        ticked = Time.frameCount;
        if (HoverBlocked() || Ui.PointerOverGameUi()) { partOverlap = null; return; }

        // Part-Mode Overlap Cycling (outside mesh edit mode)
        var curMeshEditor = Hotkeys.Current;
        if (curMeshEditor?.meshEditor?.Mesh?.EditMesh == null)
        {
            TickPartOverlapCycle();
            return;
        }
        partOverlap = null;

        if (curMeshEditor.meshEditor.context?.operatorContext?.observer == null) return;
        // Skip forced hover raycasts while dragging/transforming or zooming/orbiting the camera (allow Alt+Scroll cycling!).
        if (DesignEditor.Instance?.Core?.Editor?.OperationInProgress == true || Time.frameCount - Hotkeys.TransformFrame <= 2) return;
        int cycleStep = CycleStepThisFrame();
        if (cycleStep == 0 && Mouse.current is { } mouse && (mouse.leftButton.isPressed || mouse.rightButton.isPressed || mouse.middleButton.isPressed
            || MathF.Abs(mouse.scroll.ReadValue().y) > 0.01f)) return;
        bool cycling = !unavailable && Plugin.BetterMeshPicking?.Value != false && MeshAssistSettings.CyclePicking?.Value != false
            && curMeshEditor.meshEditor.SelectType is MeshEditType.Vertex or MeshEditType.Edge or MeshEditType.Face;
        bool measure = Plugin.HoverMeasurements?.Value != false;
        if (MeshAssistSettings.HoverHighlight?.Value == false && !cycling && !measure) return;

        var editMesh = curMeshEditor.meshEditor.Mesh.EditMesh;
        var opCtx = curMeshEditor.meshEditor.context.operatorContext;
        var cam = opCtx.observer;
        bool xRay = curMeshEditor.operations.XRayEnabled;
        var mousePos = Mouse.current?.position.ReadValue() ?? Vector2.zero;
        int undoCount = DesignEditor.Instance?.Core?.Editor?.ops?.UndoCount ?? -1;
        TryMeshFrame(curMeshEditor, out var meshToWorld);
        var tickKey = new TickKey(editMesh.Pointer, curMeshEditor.meshEditor.SelectType, xRay, mousePos,
            cam.cameraToWorldMatrix, cam.projectionMatrix, meshToWorld,
            editMesh.vertices.Count, editMesh.edges.Count, editMesh.faces.Count, undoCount, VehicleSceneCache.Generation);
        bool clicked = Mouse.current is { } mc && (mc.leftButton.wasPressedThisFrame || mc.rightButton.wasPressedThisFrame);
        if (!clicked && cycleStep == 0 && lastTickKey is { } prevTick && prevTick.Equals(tickKey))
        {
            if (hovered != null) hovered = hovered with { Frame = Time.frameCount };
            if (hoveredFace is { } hf) hoveredFace = hf with { Frame = Time.frameCount };
            return;
        }
        lastTickKey = tickKey;
        curMeshEditor.meshEditor.Sample(xRay);
    });

    static void TickPartOverlapCycle()
    {
        if (MeshAssistSettings.PartOverlapCycle?.Value == false || Plugin.BetterMeshPicking?.Value == false
            || Blocked() || Camera.main is not { } cam || Mouse.current is not { } mouse
            || DesignEditor.Instance is not { IsReady: true } designer)
        {
            partOverlap = null;
            return;
        }

        int step = CycleStepThisFrame();
        var mp = mouse.position.ReadValue();

        // Intercept RMB to select the actively cycled overlapping part
        if (partOverlap is { } active && Time.frameCount - active.Frame <= 2 && partCycle.HasCycled
            && mouse.rightButton.wasPressedThisFrame && active.Part != null)
        {
            SelectVehiclePart(designer, active.Part);
            partOverlap = null;
            partCycle.Clear();
            return;
        }

        if (step == 0 && !partCycle.HasCycled)
        {
            partOverlap = null;
            return;
        }

        var ray = cam.ScreenPointToRay(new Vector3(mp.x, mp.y, 0f));
        int count = Physics.RaycastNonAlloc(ray, rayHitsBuf, 500f);
        if (count <= 0) { partOverlap = null; partCycle.Clear(); return; }

        // Sort front-to-back and deduplicate non-hidden VehicleObjects
        var ordered = new List<(float Dist, VehicleObject Part)>(count);
        var hidden = IsolateView.HiddenVuids();
        for (int i = 0; i < count; i++)
        {
            var col = rayHitsBuf[i].collider;
            if (col == null) continue;
            var vo = col.GetComponentInParent<VehicleObject>();
            if (vo == null || hidden.Contains((int)vo.VUID)) continue;
            ordered.Add((rayHitsBuf[i].distance, vo));
        }
        ordered.Sort((a, b) => a.Dist.CompareTo(b.Dist));

        partOverlapHits.Clear();
        var seen = new HashSet<int>();
        foreach (var (_, vo) in ordered)
            if (seen.Add((int)vo.VUID)) partOverlapHits.Add(vo);

        if (partOverlapHits.Count <= 1) { partOverlap = null; partCycle.Clear(); return; }

        string scope = $"part:{designer.Core?.Target?.Pointer}";
        int idx = partCycle.Choose(scope, new(mp.x, mp.y), partOverlapHits.Select(p => (int)p.VUID).ToArray(), step, Time.frameCount);
        if (idx < 0 || !partCycle.HasCycled) { partOverlap = null; return; }
        var chosen = partOverlapHits[idx];
        partOverlap = new PartOverlapHover(chosen, chosen.name ?? $"Part #{(int)chosen.VUID}", idx, partOverlapHits.Count, Time.frameCount);
    }

    static void SelectVehiclePart(DesignEditor designer, VehicleObject part)
    {
        try
        {
            var ops = designer.Core?.Editor?.operations;
            if (ops == null) return;
            VehicleComponent? target = null;
            foreach (var c in DesignEditor.Each(part.Components))
            {
                if (c?.TryCast<PlateStructure>() is { } ps) { target = ps; break; }
                target ??= c;
            }
            if (target != null)
                ops.Select(target, Sprocket.Vehicles.Selection.SelectionMode.Set, ops.GetNewGroupID());
        }
        catch (Exception ex) { Plugin.ModLog.LogWarning($"Part overlap select: {ex.Message}"); }
    }

    /// Fallback postfix when BetterMeshPicking is off (when on, Sample() populates hoveredFace directly).
    [HarmonyPostfix, HarmonyPatch(typeof(PickOp), nameof(PickOp.Sample))]
    static void SampledFace(EditMesh mesh, ElementType type, SampleResult __result)
    {
        if (type != ElementType.Face || mesh == null) return;
        if (hoveredFace is { } cur && cur.Frame == Time.frameCount) return;
        if (__result.faceIndex >= 0 && __result.faceIndex < mesh.faces.Count)
            hoveredFace = new HoveredFaceInfo(mesh.faces[__result.faceIndex], Time.frameCount, 0, 1, false, default, default, false);
        else hoveredFace = null;
    }

    // Hover marks wait only for QoL's own windows and captures (the game's "busy" and Unity's "over UI" checks hid
    // them while just hovering); over the game's UI they're left out in Draw.
    static bool HoverBlocked() => DesignEditor.Instance?.IsReady != true || InputShield.Claimed || EditorModal.BlocksInput || QolMenu.IsOpen
        || RightClickMenu.Open || ObjTransfer.BlocksInput || PhotoShot.Capturing || DrawingSheet.Capturing;

    static void DrawHoverPill(Vector2 pointer, string text, bool isOccluded)
    {
        hoverPillStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 12, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft, normal = { textColor = SprocketGlTheme.Ink } };
        float width = Math.Clamp(text.Length * 7.4f + 22f, 88f, 360f);
        float px = Math.Clamp(pointer.x + 16f, 8f, Math.Max(8f, Screen.width - width - 8f));
        float py = Math.Clamp(Screen.height - pointer.y + 14f, 8f, Math.Max(8f, Screen.height - 32f));
        var box = new Rect(px, py, width, 24f);
        Color accent = isOccluded ? new Color(0.30f, 0.91f, 1f, 1f) : SprocketGlTheme.Amber;

        if (SprocketGlTheme.EnsureMaterial())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(box, SprocketGlTheme.Back);
                    SprocketGlTheme.DrawQuad(new Rect(box.x + 1f, box.y + 1f, box.width - 2f, 2f), accent);
                    SprocketGlTheme.DrawRectOutline(box, SprocketGlTheme.Edge);
                }
            }
            finally { GL.PopMatrix(); }
        }
        SprocketGlTheme.WithCleanGuiColor(() => GUI.Label(new Rect(box.x + 9f, box.y + 1f, box.width - 14f, box.height), text, hoverPillStyle));
    }

    static void DrawDashedScreenLine(Vector2 a, Vector2 b, Color color, float dashLen = 6f)
    {
        Vector2 d = b - a;
        float len = d.magnitude;
        if (len < 1f) return;
        Vector2 dir = d / len;
        var segs = new List<Vector2>();
        for (float t = 0f; t < len; t += dashLen * 2f)
        {
            segs.Add(a + dir * t);
            segs.Add(a + dir * MathF.Min(len, t + dashLen));
        }
        if (segs.Count >= 2) GeometryPreview.DrawScreenLines(segs, color, 2);
    }

    internal static void Draw()
    {
        if (Event.current?.type != EventType.Repaint || HoverBlocked()) return;
        var pointer = Mouse.current?.position.ReadValue();
        if (pointer == null || Ui.PointerOverGameUi()) return;

        // Part-mode overlap cycling pill
        if (partOverlap is { } po && Time.frameCount - po.Frame <= 2)
        {
            DrawHoverPill(pointer.Value, $"Part {po.Ordinal + 1}/{po.Count}: {po.Name} · RMB to select", isOccluded: po.Ordinal > 0);
            return;
        }

        bool highlight = MeshAssistSettings.HoverHighlight?.Value != false;
        bool measure = Plugin.HoverMeasurements?.Value != false;
        bool tether = MeshAssistSettings.HoverSnapTether?.Value != false;
        bool altHeld = Keyboard.current?.altKey.isPressed == true;
        bool face = hoveredFace is { } f && Time.frameCount - f.Frame <= 1;
        if ((!highlight && !measure) || (!face && (hovered is not { } || Time.frameCount - hovered.Frame > 1))) return;

        Color gold = SprocketGlTheme.Amber;
        Color cyan = new(0.30f, 0.91f, 1f, 0.95f);

        if (face)
        {
            var hf = hoveredFace!;
            if (Hotkeys.Current is { } e && TryMeshFrame(e, out var frame) && Camera.main is { } camera)
            {
                var corners = HoleQuality.Corners(hf.Face, v => v.position);
                if (highlight)
                {
                    GeometryPreview.DrawWire(camera, corners, new[] { Enumerable.Range(0, corners.Length).ToArray() }, frame, hf.IsOccluded ? cyan : gold);
                    if (altHeld && hf.HasLoopEdge)
                        GeometryPreview.DrawScreenLines(new[] { hf.LoopEdgeA, hf.LoopEdgeB }, new Color(1f, 0.88f, 0.25f, 1f), 3);
                }
                string pill = "";
                if (hf.Count > 1)
                    pill = $"{hf.Ordinal + 1}/{hf.Count}" + (hf.IsOccluded ? " · Through plate" : "") + $" · [{Keybinds.Shown("cycleSelection")}]";
                if (measure && corners.Length >= 3)
                {
                    var world = corners.Select(c => { var w = frame.MultiplyPoint3x4(c); return new N3(w.x, w.y, w.z); }).ToArray();
                    if (FeedbackQolMath.HoverFaceSlopeDegrees(HoleRing.Normal(world)) is { } slope)
                        pill = string.IsNullOrEmpty(pill) ? $"{slope:0.#}° slope" : $"{pill} · {slope:0.#}°";
                }
                if (!string.IsNullOrEmpty(pill))
                    DrawHoverPill(pointer.Value, pill, hf.IsOccluded);
            }
            return;
        }

        var h = hovered!;
        Color col = h.IsOccluded ? cyan : gold;
        if (highlight)
        {
            // Cursor-to-target snap tether when cursor is > 3 px from snapped target
            if (tether && h.DistancePx > 3f)
                GeometryPreview.DrawScreenLines(new[] { pointer.Value, h.ClosestPixel }, new Color(col.r, col.g, col.b, 0.42f), 1);

            if (h.Edge)
            {
                if (h.IsOccluded) DrawDashedScreenLine(h.A, h.B, col, 7f);
                else GeometryPreview.DrawScreenLines(new[] { h.A, h.B }, altHeld ? new Color(1f, 0.92f, 0.35f, 1f) : col, altHeld ? 3 : 2);
            }
            else
            {
                // Crisp Battle-Editor diamond reticle (solid gold for front-visible, cyan dashed/cornered for through-plate)
                Vector2 a = h.A;
                float r = h.IsOccluded ? 8f : 7f;
                Vector2 t = a + new Vector2(0, r), b = a + new Vector2(0, -r), l = a + new Vector2(-r, 0), ri = a + new Vector2(r, 0);
                GeometryPreview.DrawScreenLines(new[] { t, ri, ri, b, b, l, l, t }, col, 2);
            }
        }

        string text = "";
        if (h.Count > 1)
            text = $"{h.Ordinal + 1}/{h.Count}" + (h.IsOccluded ? " · Through plate" : "") + $" · [{Keybinds.Shown("cycleSelection")}]";
        if (measure && h.Edge && h.LengthMm is { } mm)
            text = string.IsNullOrEmpty(text) ? $"{mm:0.#} mm" : $"{text} · {mm:0.#} mm";
        if (!string.IsNullOrEmpty(text))
            DrawHoverPill(pointer.Value, text, h.IsOccluded);
    }

    static SelectionMemory.Scope Scope(PlateStructureEditor editor, EditMesh mesh)
    {
        mesh.ReIndex(ElementType.Vertex|ElementType.Edge|ElementType.Face|ElementType.Loop);
        string design = DesignEditor.Instance?.Core?.Target?.Pointer.ToString() ?? "";
        long part = (long)editor.Component.VehicleObject.VUID;
        var edges=mesh.edges.ToArray().Select(e => ((int)e.v0.index,(int)e.v1.index)).ToArray();
        var faces=mesh.faces.ToArray().Select(f => HoleQuality.Corners(f,v => (int)v.index)).ToArray();
        var identities=mesh.vertices.ToArray().Select(v => v.Pointer.ToInt64()).ToArray();
        return new(design,part,SelectionMemory.Fingerprint(mesh.vertices.Count,edges,faces,identities));
    }
    static string Geometry(EditMesh mesh)=>SelectionMemory.GeometryFingerprint(
        mesh.vertices.ToArray().Select(v=>new System.Numerics.Vector3(v.position.x,v.position.y,v.position.z)).ToArray(),
        mesh.edges.ToArray().Select(e=>((int)e.v0.index,(int)e.v1.index)).ToArray(),
        mesh.faces.ToArray().Select(f=>HoleQuality.Corners(f,v=>(int)v.index)).ToArray());
    static string StableDesign()=>SelectionSetStore.DesignKey(FactionManager.CurrentFaction?.Directory??"",
        DesignEditor.Instance?.Core?.Target?.TryCast<Sprocket.Vehicles.Vehicle>()?.DesignInfo?.Name??"");
    internal static void LoadStorage(string bepInExRoot)
    {
        library=new SelectionSetStore(Path.Combine(bepInExRoot,"SprocketQoL","selection-sets.json"));
        if(library.LoadMessage.Length>0)Plugin.ModLog.LogWarning(library.LoadMessage);
    }
    static void EnsureLoaded(PlateStructureEditor editor,EditMesh mesh)
    {
        if(library==null)return;
        string design=StableDesign();
        if(design.Length==0)return;
        var scope=Scope(editor,mesh);string geometry=Geometry(mesh);
        // Once per shape, not per part: a set skipped because the shape had changed loads when Ctrl+Z brings that shape back.
        if(!hydrated.Add((DesignEditor.Instance?.Core?.Target?.Pointer.ToString()??"",(long)editor.Component.VehicleObject.VUID,geometry)))return;
        foreach(var item in library.ForPart(design,scope.Part))
            if(item.Geometry==geometry && Enum.IsDefined(typeof(MeshEditType),(MeshEditType)item.Mode)
                &&item.Points.All(i=>i<mesh.vertices.Count)&&item.Edges.All(i=>i<mesh.edges.Count)&&item.Faces.All(i=>i<mesh.faces.Count))
                selections.Save(item.Name,scope,item.Mode,item.Points,item.Edges,item.Faces,out _);
    }
    static bool Ready(out PlateStructureEditor editor, out EditMesh mesh)
    {
        editor=Hotkeys.Current!; mesh=editor?.meshEditor?.Mesh?.EditMesh!;
        // These APIs are explicit buttons in the selection manager, so its own
        // modal is allowed. Only raw viewport/key sampling uses Blocked().
        return editor!=null && mesh!=null && DesignEditor.Instance?.IsReady==true && !DesignEditor.Instance.IsBusy
            && DesignEditor.Instance.Core?.Editor?.OperationInProgress!=true && !PhotoShot.Capturing && !DrawingSheet.Capturing;
    }
    internal static string[] SetNames()
    {
        if (!Ready(out var editor,out var mesh)) return Array.Empty<string>();
        EnsureLoaded(editor,mesh);
        long part=(long)editor.Component.VehicleObject.VUID;
        return selections.Names(DesignEditor.Instance?.Core?.Target?.Pointer.ToString()??"",part)
            .Concat(library?.Names(StableDesign(),part)??Array.Empty<string>()).Distinct().OrderBy(n=>n,StringComparer.Ordinal).ToArray();
    }
    internal static void SaveSet(string name) => Ui.Guard("Save selection", () =>
    {
        if (!Ready(out var editor,out var mesh)) return;
        EnsureLoaded(editor,mesh);var scope=Scope(editor,mesh);int mode=(int)editor.meshEditor.SelectType;
        var points=mesh.vertices.ToArray().Where(v=>v.HasFlag(ElementFlags.Selected)).Select(v=>(int)v.index).ToArray();
        var edges=mesh.edges.ToArray().Where(v=>v.HasFlag(ElementFlags.Selected)).Select(v=>(int)v.index).ToArray();
        var faces=mesh.faces.ToArray().Where(v=>v.HasFlag(ElementFlags.Selected)).Select(v=>(int)v.index).ToArray();
        bool saved=selections.Save(name,scope,mode,points,edges,faces,out var message);
        if(saved && library!=null)
        {
            string stable=StableDesign();
            if(stable.Length>0)library.Save(new(name.Trim(),stable,scope.Part,Geometry(mesh),mode,points,edges,faces),out message);
            else message+=" Disk storage needs a named design in a faction.";
        }
        DesignEditor.Instance?.Say(message);
    });
    internal static void RecallSet(string name, bool add=false) => Ui.Guard("Recall selection", () =>
    {
        if (!Ready(out var editor,out var mesh)) return;
        EnsureLoaded(editor,mesh);
        var saved=selections.Recall(name,Scope(editor,mesh),mesh.vertices.Count,mesh.edges.Count,mesh.faces.Count,out var message);
        if (saved==null)
        {
            if(library?.Contains(name,StableDesign(),(long)editor.Component.VehicleObject.VUID)==true)
                message="This selection was saved on this part's shape before it changed (points moved, added or removed). Undo back to that shape, or reopen the unchanged design, to recall it; or save it again.";
            DesignEditor.Instance?.Say(message); return;
        }
        if(!Enum.IsDefined(typeof(MeshEditType),(MeshEditType)saved.Mode)){DesignEditor.Instance?.Say("This selection mode is not supported by this game build.");return;}
        bool done=SelectAsStep(editor,"Recall selection",(MeshEditType)saved.Mode,mesh =>
        {
            foreach(int id in saved.Points) mesh.vertices[id].EnableFlag(ElementFlags.Selected);
            foreach(int id in saved.Edges) mesh.edges[id].EnableFlag(ElementFlags.Selected);
            foreach(int id in saved.Faces) mesh.faces[id].EnableFlag(ElementFlags.Selected);
        },add);
        if(done)DesignEditor.Instance?.Say(message);
    });

    /// Everything joined to what's selected (Blender's Ctrl+L), as one selection step.
    internal static void SelectLinked(PlateStructureEditor editor) => Ui.Guard("Select linked", () =>
    {
        if (editor.meshEditor.Mesh?.EditMesh is not { } mesh) return;
        var v = new MeshTools.View(mesh);
        var seeds = v.SelectedPoints.Concat(v.SelectedFaces.SelectMany(f => v.Corners[f])).Concat(v.SelectedEdges.SelectMany(e => new[] { e.A, e.B }));
        var points = MeshPicking.Linked(v.Corners, seeds).Select(i => v.Verts[i].Pointer).ToHashSet();
        if (points.Count == 0) { editor.operations.NotifyError("Select linked: select a point, edge or face first"); return; }
        SelectAsStep(editor, "Select linked", editor.meshEditor.SelectType, m =>
        {
            foreach (var p in m.vertices) if (points.Contains(p.Pointer)) p.EnableFlag(ElementFlags.Selected);
            foreach (var e in m.edges) if (points.Contains(e.v0.Pointer) && points.Contains(e.v1.Pointer)) e.EnableFlag(ElementFlags.Selected);
            foreach (var f in m.faces) if (HoleQuality.Corners(f, p => p.Pointer).All(points.Contains)) f.EnableFlag(ElementFlags.Selected);
        }, add: true);
    });

    /// Selects with one of the game's own selection steps, so Ctrl+Z gives back the selection before: `select` marks the
    /// elements on the shape, after everything was deselected (unless `add`). False if the editor is busy.
    internal static bool SelectAsStep(PlateStructureEditor editor,string name,MeshEditType mode,Action<EditMesh> select,bool add=false)
    {
        if(MeshTools.Busy(editor,name))return false;
        // Made by the editor, which gives the step its mesh and context: one made with `new` has none, and the game's
        // selection step threw "mesh is null" before ours ran.
        var op=editor.meshEditor.DeselectAll();op.Name=name;
        recalls[op.Pointer]=(op,mesh =>
        {
            if (!add)
            {
                foreach(var v in mesh.vertices) v.DisableFlag(ElementFlags.Selected);
                foreach(var e in mesh.edges) e.DisableFlag(ElementFlags.Selected);
                foreach(var f in mesh.faces) f.DisableFlag(ElementFlags.Selected);
            }
            select(mesh);
            editor.meshEditor.SelectType=mode;
            mesh.MarkDirty(MeshDirtyFlags.All);
        });
        try
        {
            var carried=MeshTools.ExecuteEdit(editor.operations,op,editor.operations.GetNewGroupID());
            if(carried?.operation is { } wrapper && !carried.cancelled && wrapper.State!=Operations.OperatorState.Released)
                recallHistory[wrapper.Pointer]=op.Pointer;
            else recalls.Remove(op.Pointer);
            editor.meshEditor.SelectFlush();
            return true;
        }
        catch {recalls.Remove(op.Pointer);throw;}
    }
    internal static void DeleteSet(string name) => Ui.Guard("Delete selection", () =>
    {
        if (!Ready(out var editor,out var mesh)) return;
        long part=(long)editor.Component.VehicleObject.VUID;
        bool removed=selections.Delete(name,DesignEditor.Instance?.Core?.Target?.Pointer.ToString()??"",part);
        if(library!=null)
        {
            if(library.Delete(name,StableDesign(),part,out var message)||message.Length>0){DesignEditor.Instance?.Say(message);return;}
        }
        if(removed)DesignEditor.Instance?.Say($"Deleted selection '{name}' from this session.");
    });
    internal static void LeftEditor()
    {
        selections.Clear(); hydrated.Clear(); cycle.Clear(); partCycle.Clear(); recalls.Clear(); recallHistory.Clear();
        hovered = null; hoveredFace = null; partOverlap = null; sampledMesh = null; sampledContext = null; ticked = -1;
        lastSample = null; lastTickKey = null; meshSnap = null; partOverlapHits.Clear();
    }
    internal static bool TryMeshFrame(PlateStructureEditor editor, out Matrix4x4 localToWorld)
    {
        localToWorld=Matrix4x4.identity;
        if (sampledContext != null && sampledMesh != null && editor.meshEditor.Pointer == sampledContext.editor?.Pointer
            && editor.meshEditor.Mesh?.EditMesh?.Pointer == sampledMesh.Pointer)
        { localToWorld=sampledContext.MeshToWorld; return true; }
        var structure = editor.Component;
        if (structure == null) return false;
        var origin = structure.StructureToWorldSpace(Vector3.zero);
        var x = structure.StructureToWorldSpace(Vector3.right)-origin;
        var y = structure.StructureToWorldSpace(Vector3.up)-origin;
        var z = structure.StructureToWorldSpace(Vector3.forward)-origin;
        localToWorld = new Matrix4x4(new Vector4(x.x,x.y,x.z,0),new Vector4(y.x,y.y,y.z,0),new Vector4(z.x,z.y,z.z,0),new Vector4(origin.x,origin.y,origin.z,1));
        return true;
    }

    static bool Finite(float n) => float.IsFinite(n);
    static SampleResult Empty(ElementType type) => new()
        { type = type, faceIndex = -1, loopIndex = -1, vertexIndex = -1, edgeIndex = -1 };
    /// The faces at a point, keyed by face index with the face's corner at the point; or, with `edge`, along that edge.
    static Dictionary<int, Loop> FacesAround(EditMesh mesh, Vertex? vertex, Edge? edge)
    {
        var faces = new Dictionary<int, Loop>();
        void OnEdge(Edge along)
        {
            var first = along.loop;
            var loop = first;
            for (int i = 0; loop != null && i < mesh.loops.Count; i++)
            {
                var at = loop;
                if (vertex != null && at.vertex.Pointer != vertex.Pointer) at = at.next;
                if (at.face != null && !at.face.HasFlag(ElementFlags.Delete)
                    && (vertex == null || at.vertex.Pointer == vertex.Pointer)) faces.TryAdd(at.face.index, at);
                loop = loop.radialNext;
                if (loop == null || loop.Pointer == first?.Pointer) break;
            }
        }
        if (edge != null) OnEdge(edge);
        else if (vertex != null)
        {
            var first = vertex.firstEdge;
            var around = first;
            for (int i = 0; around != null && i < mesh.edges.Count; i++)
            {
                OnEdge(around);
                around = around.GetNextDiskEdge(vertex);
                if (around == null || around.Pointer == first?.Pointer) break;
            }
        }
        return faces;
    }

    static void Incident(EditMesh mesh, MeshOperatorContext context, ref SampleResult result)
    {
        var incident = result.type == ElementType.Edge ? FacesAround(mesh, null, mesh.edges[result.edgeIndex])
            : FacesAround(mesh, mesh.vertices[result.vertexIndex], null);
        // Preserve native plate-selection intent: the incident face under the cursor,
        // rather than whichever face happened to be first in an edge's radial list.
        var ray = context.PointerRay;
        var origin = context.WorldToMesh.MultiplyPoint3x4(ray.origin);
        var direction = context.WorldToMesh.MultiplyVector(ray.direction).normalized;
        Loop? chosen = null;
        float closest = float.PositiveInfinity, facing = float.NegativeInfinity;
        foreach (var pair in incident.OrderBy(p => p.Key))
        {
            if (MeshSampling.RaycastFace(mesh, pair.Key, origin, direction, float.MaxValue, out float distance, FaceMode.Both)
                && distance >= 0 && distance < closest) { chosen = pair.Value; closest = distance; }
            if (!float.IsPositiveInfinity(closest)) continue;
            float score = -Vector3.Dot(pair.Value.face.normal, direction);
            if (score > facing) { chosen = pair.Value; facing = score; }
        }
        var loop = chosen;
        if (loop?.face == null) return;
        result.faceIndex = loop.face.index;
        result.loopIndex = loop.index;
        if (result.type == ElementType.Vertex && result.edgeIndex < 0) result.edgeIndex = loop.edge.index;
    }
}
