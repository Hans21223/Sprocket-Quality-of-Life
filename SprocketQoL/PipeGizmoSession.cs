using System.Globalization;
using Sprocket.PlateMesh;
using Sprocket.Vehicles;
using Sprocket.Vehicles.PlateStructures;
using Sprocket.Vehicles.PlateStructures.Design;
using UnityEngine;
using UnityEngine.InputSystem;
using Num = System.Numerics.Vector3;
using static SprocketQoL.PipeBuilderMath;

namespace SprocketQoL;

/// Interactive 3D Viewport Gizmo & Floating Studio for Pipe, Exhaust & Cable Studio 2.0.
/// - Strictly `EventType.Repaint`-only in `Draw()` (zero `OnGUI` state mutations or stripped Unity 6 IMGUI calls).
/// - All 3D handle hits/drags (`●` spine nodes, `◆` midpoint inserts, `⊕` tip extends, `Shift+Click` / Click-Route
///   armour surface placement) and all popup clicks/drags/scrubs/scrolls run exclusively in `Tick()` (`Update()`).
internal static class PipeGizmoSession
{
    enum OutputMode { NewAddon = 0, InThisMesh = 1, UpdatePipe = 2 }
    enum HandleKind { None = 0, Node = 1, Midpoint = 2, TipExtend = 3 }
    enum DragAxisLock { Free = 0, X = 1, Y = 2, Z = 3, Normal = 4, Surface = 5 }
    enum GizmoMode { Scale = 0, Move = 1, Rotate = 2 }

    enum FieldId
    {
        None = 0,
        DiameterMm = 1,
        Sides = 2,
        BendMm = 3,
        SagMm = 4,
        SpanSegs = 5,
        WallMm = 6,
        BoreMm = 7,
        PitchMm = 8,
        Aspect = 9,
        Clamps = 10,
    }

    readonly record struct HandleRef(HandleKind Kind, int BranchIndex, int Index, bool IsEndTip, Vector2 ScreenGui, Vector3 LocalPos);

    sealed record NodeUndoState(List<PipeNode> Nodes, List<PipeBranch> Branches, int SelectedNode, int ActiveBranch);

    sealed record PipeProjectSnapshot(
        int ParentPartVuid,
        List<PipeNode> Nodes,
        List<PipeBranch> Branches,
        PipeSettings Settings);

    sealed record PopHitBtn(Rect Rect, string Label, bool Active, bool Accent, Action OnClick);
    sealed record PopHitScrub(
        Rect Row, Rect Field, Rect Minus, Rect Plus,
        string Label, string ValueText, FieldId FieldId, float Norm,
        float Current, float Min, float Max, float NormalStep, float FineStep, float CoarseStep,
        Action<float> Setter);

    static readonly string[] ProfileNames =
    {
        "Round", "Hollow Exhaust", "Box Duct", "D-Profile Trim",
        "Corrugated Hose", "Twisted Cable", "Finned Pipe", "Channel Bar",
    };
    static readonly string[] PathNames = { "Mandrel Bent", "Smooth Spline", "Catenary Sag" };
    static readonly string[] EndNames =
    {
        "Flat Cap", "Hollow Bore", "Rounded Dome", "Slash Cut 45°",
        "Flared Bell", "Bolted Flange", "Tow Eye Loop",
    };

    const float NodeHitRadius = 13f;
    const float MidHitRadius = 11f;
    const float TipHitRadius = 13f;

    // Re-editable session memory (addonVuid -> saved spine & settings)
    static readonly Dictionary<int, PipeProjectSnapshot> savedProjects = new();
    static int savedProjectsSession = -1;

    // Active session state
    static bool active;
    static PlateStructureEditor? editorRef;
    static int parentPartVuid = -1;
    static int editingAddonVuid = -1;
    static int sessionId = -1;
    static Matrix4x4 meshToWorld = Matrix4x4.identity;
    static Matrix4x4 worldToMesh = Matrix4x4.identity;

    static List<PipeNode> nodes = new();
    static List<PipeBranch> branches = new();
    static PipeSettings settings = new();
    static OutputMode outputMode = OutputMode.NewAddon;
    static int selectedNode = -1;
    static int activeBranch;
    static bool clickRouteMode;
    static string infoNote = "";
    static string errorNote = "";

    // In-session Ctrl+Z / Ctrl+Y undo stacks
    static readonly List<NodeUndoState> undoStack = new();
    static readonly List<NodeUndoState> redoStack = new();

    // Cached preview geometry
    static PipeBuildResult? previewResult;
    static readonly List<Vector3> previewVerts = new();

    // 3D Handle interaction state
    static readonly List<HandleRef> handles = new();
    static HandleRef hoveredHandle;
    static bool draggingHandle;
    static int dragNodeIndex = -1;
    static Vector3 dragPlaneNormalW;
    static Vector3 dragPlaneOriginW;
    static Vector3 dragStartLocal;
    static Vector3 dragStartHitW;
    static DragAxisLock dragLock = DragAxisLock.Free;

    // Native [Scale] / [Move] / [Rotate] 3D Transform Widget state on selectedNode
    static GizmoMode activeGizmoMode = GizmoMode.Move;
    static bool gizmoVisible;
    static Vector3 gizmoOriginW;
    static Vector2 gizmoOriginGui;
    static float gizmoLenW = 0.25f;
    static readonly Vector3[] gizmoAxesW = new Vector3[3];
    static readonly Vector2[] gizmoTipsGui = new Vector2[3];
    static readonly bool[] gizmoAxisValid = new bool[3];
    static readonly Vector2[][] gizmoRingPts = { new Vector2[37], new Vector2[37], new Vector2[37] };
    static readonly int[] gizmoRingCounts = new int[3];
    static int hoveredGizmoAxis = -1; // 0 = X, 1 = Y, 2 = Z
    static int draggingGizmoAxis = -1;
    static GizmoMode draggingGizmoKind = GizmoMode.Move;
    static float gizmoDragStartParam;
    static float gizmoDragStartScale;
    static float gizmoDragStartDiam;
    static float gizmoDragStartAngleScreen;
    static float gizmoDragStartProfileRot;
    static float gizmoDragStartSlashAngle;
    static float gizmoDragAccumDeg;
    static float gizmoRotateSign = 1f;
    static bool gizmoRotateWholeBranch;
    static readonly List<(int NodeIdx, PipeNode Initial)> gizmoRotateDownstream = new();
    static string gizmoHudText = "";

    static readonly Color AxisRed = new(0.95f, 0.27f, 0.24f, 0.96f);
    static readonly Color AxisGreen = new(0.32f, 0.88f, 0.36f, 0.96f);
    static readonly Color AxisBlue = new(0.30f, 0.62f, 0.98f, 0.96f);
    static readonly Color AxisHover = new(1.00f, 0.92f, 0.55f, 1.00f);
    static readonly Color[] AxisColors = { AxisRed, AxisGreen, AxisBlue };
    static readonly string[] AxisNames = { "X", "Y", "Z" };

    // Floating popup layout & interaction state (rebuilt in Tick, drawn pure Repaint in Draw)
    static Vector2 popupPos = new(-1f, -1f);
    static Rect popupBox, headerRect, closeRect;
    static readonly List<PopHitBtn> popButtons = new();
    static readonly List<PopHitScrub> popScrubs = new();
    static bool draggingHeader;
    static Vector2 headerDragOffset;
    static FieldId scrubbingField = FieldId.None;
    static float scrubStartX, scrubStartVal;
    static bool scrubMoved;
    static FieldId typingField = FieldId.None;
    static readonly ToolPopupMath.InlineNumberBuffer typingBuf = new();

    static GUIStyle? titleStyle, subStyle, labelStyle, valueStyle, btnStyle, noticeStyle, hudStyle;

    internal static bool Active => active;
    internal static bool PointerOver { get; private set; }
    internal static bool ConsumesViewportClick =>
        Active && (draggingHandle || draggingGizmoAxis >= 0 || hoveredGizmoAxis >= 0 || hoveredHandle.Kind != HandleKind.None || clickRouteMode
            || (Keyboard.current?.shiftKey.isPressed == true && !PointerOver && !Ui.PointerOverGameUi()));
    internal static bool BlocksHotkeys => Active && (typingField != FieldId.None || draggingHandle || draggingGizmoAxis >= 0);

    // ---------- Public Entry Points ----------

    internal static void Start(PlateStructureEditor? e = null)
    {
        var designer = DesignEditor.Instance;
        if (designer == null || !designer.IsReady || designer.IsBusy) return;

        if (savedProjectsSession != designer.Session)
        {
            savedProjects.Clear();
            savedProjectsSession = designer.Session;
        }

        e ??= Hotkeys.Current;
        Cancel();

        int targetVuid = -1;
        if (e?.Component?.VehicleObject is { } activeVo)
            targetVuid = (int)activeVo.VUID;
        else if (designer.SelectedParts() is { Count: > 0 } sel)
            targetVuid = sel[^1];
        else
        {
            foreach (var p in designer.AllParts()) { targetVuid = (int)p.VUID; break; }
        }
        if (targetVuid < 0)
        {
            designer.Say("Pipe Studio: select a part or hull first.", 4);
            return;
        }

        active = true;
        sessionId = designer.Session;
        editorRef = e;
        editingAddonVuid = -1;
        clickRouteMode = false;
        infoNote = "";
        errorNote = "";
        undoStack.Clear();
        redoStack.Clear();

        // 1. Re-edit an existing pipe add-on from this session?
        if (savedProjects.TryGetValue(targetVuid, out var saved))
        {
            editingAddonVuid = targetVuid;
            parentPartVuid = saved.ParentPartVuid;
            nodes = CloneNodes(saved.Nodes);
            branches = CloneBranches(saved.Branches);
            settings = saved.Settings;
            outputMode = OutputMode.UpdatePipe;
            selectedNode = nodes.Count > 0 ? nodes.Count - 1 : -1;
            activeBranch = 0;
            ResolveFrame(designer, e, parentPartVuid);
            infoNote = $"Re-editing Pipe Add-on #{editingAddonVuid} (live <3 ms update)";
            RecomputePreview();
            return;
        }

        parentPartVuid = targetVuid;
        ResolveFrame(designer, e, parentPartVuid);

        // 2. Seed initial spine from active EditMesh selection (Edges -> 2+ Faces/Pts -> 1 Face/Pt -> Click-Route)
        nodes = new List<PipeNode>();
        branches = new List<PipeBranch>();

        if (e?.meshEditor?.Mesh?.EditMesh is { } mesh)
        {
            var view = new MeshTools.View(mesh);
            if (view.SelectedEdges.Count > 0)
                SeedFromSelectedEdges(view);
            else if (view.SelectedFaces.Count >= 2)
                SeedFromSelectedFaces(view);
            else if (view.SelectedPoints.Count >= 2)
                SeedFromSelectedPoints(view);
            else if (view.SelectedFaces.Count == 1)
                SeedFromSingleFace(view);
            else if (view.SelectedPoints.Count == 1)
                SeedFromSinglePoint(view);
        }

        if (nodes.Count < 2)
        {
            clickRouteMode = true;
            infoNote = "Click on tank armour to place pipe nodes (Shift+Click anytime)";
        }

        selectedNode = nodes.Count > 0 ? nodes.Count - 1 : -1;
        activeBranch = Math.Max(0, branches.Count - 1);

        // Zero-addon vehicle fallback
        if (!designer.HasTemplateAddon() && editorRef != null)
        {
            outputMode = OutputMode.InThisMesh;
            infoNote = "No add-ons yet: inserting into active mesh";
        }
        else
        {
            outputMode = OutputMode.NewAddon;
        }

        RecomputePreview();
    }

    internal static void Cancel()
    {
        active = false;
        editorRef = null;
        parentPartVuid = -1;
        editingAddonVuid = -1;
        nodes.Clear();
        branches.Clear();
        undoStack.Clear();
        redoStack.Clear();
        handles.Clear();
        previewResult = null;
        previewVerts.Clear();
        hoveredHandle = default;
        draggingHandle = false;
        dragNodeIndex = -1;
        dragLock = DragAxisLock.Free;
        gizmoVisible = false;
        hoveredGizmoAxis = -1;
        draggingGizmoAxis = -1;
        gizmoHudText = "";
        gizmoRotateDownstream.Clear();
        draggingHeader = false;
        scrubbingField = FieldId.None;
        typingField = FieldId.None;
        typingBuf.Clear();
        popButtons.Clear();
        popScrubs.Clear();
        PointerOver = false;
        clickRouteMode = false;
        infoNote = "";
        errorNote = "";
    }

    internal static void LeftEditor()
    {
        Cancel();
        savedProjects.Clear();
        savedProjectsSession = -1;
    }

    // ---------- Spine Seeding ----------

    static void ResolveFrame(DesignEditor designer, PlateStructureEditor? e, int partVuid)
    {
        if (e != null && (int)(e.Component?.VehicleObject?.VUID ?? 0) == partVuid && MeshSelection.TryMeshFrame(e, out var f))
        {
            meshToWorld = f;
            worldToMesh = f.inverse;
            return;
        }
        foreach (var part in designer.AllParts())
        {
            if ((int)part.VUID != partVuid) continue;
            var ps = part.GetComponent<PlateStructure>();
            if (ps != null)
            {
                Vector3 o = ps.StructureToWorldSpace(Vector3.zero);
                Vector3 ex = ps.StructureToWorldSpace(Vector3.right) - o;
                Vector3 ey = ps.StructureToWorldSpace(Vector3.up) - o;
                Vector3 ez = ps.StructureToWorldSpace(Vector3.forward) - o;
                var m = Matrix4x4.identity;
                m.SetColumn(0, new Vector4(ex.x, ex.y, ex.z, 0f));
                m.SetColumn(1, new Vector4(ey.x, ey.y, ey.z, 0f));
                m.SetColumn(2, new Vector4(ez.x, ez.y, ez.z, 0f));
                m.SetColumn(3, new Vector4(o.x, o.y, o.z, 1f));
                meshToWorld = m;
                worldToMesh = m.inverse;
                return;
            }
            meshToWorld = part.transform.localToWorldMatrix;
            worldToMesh = part.transform.worldToLocalMatrix;
            return;
        }
        meshToWorld = Matrix4x4.identity;
        worldToMesh = Matrix4x4.identity;
    }

    static void SeedFromSelectedEdges(MeshTools.View view)
    {
        // Build adjacency across selected edges; supports simple chains, closed loops, and branching T-junction trees!
        var adj = new Dictionary<int, List<int>>();
        var edgeSet = new HashSet<(int, int)>();
        foreach (var (a, b) in view.SelectedEdges)
        {
            if (a == b || a < 0 || b < 0 || a >= view.Pos.Count || b >= view.Pos.Count) continue;
            var key = a < b ? (a, b) : (b, a);
            if (!edgeSet.Add(key)) continue;
            (adj.TryGetValue(a, out var la) ? la : adj[a] = new()).Add(b);
            (adj.TryGetValue(b, out var lb) ? lb : adj[b] = new()).Add(a);
        }
        if (edgeSet.Count == 0) return;

        var vertToNode = new Dictionary<int, int>();
        int GetNode(int vi)
        {
            if (vertToNode.TryGetValue(vi, out int idx)) return idx;
            idx = nodes.Count;
            nodes.Add(new PipeNode(view.Pos[vi]));
            vertToNode[vi] = idx;
            return idx;
        }

        var usedEdges = new HashSet<(int, int)>();
        static (int, int) Key(int a, int b) => a < b ? (a, b) : (b, a);

        void TraceFrom(int startV, int nextV)
        {
            var chain = new List<int> { GetNode(startV) };
            int prev = startV, cur = nextV;
            usedEdges.Add(Key(prev, cur));
            while (true)
            {
                chain.Add(GetNode(cur));
                if (cur == startV) break;
                var nbrs = adj[cur];
                if (nbrs.Count != 2) break; // stop at endpoint (deg 1) or junction (deg >= 3)
                int nxt = nbrs[0] == prev ? nbrs[1] : nbrs[0];
                if (!usedEdges.Add(Key(cur, nxt))) break;
                prev = cur;
                cur = nxt;
            }
            bool closed = chain.Count >= 4 && chain[0] == chain[^1];
            if (closed) chain.RemoveAt(chain.Count - 1);
            if (chain.Count >= 2)
                branches.Add(new PipeBranch(chain, closed));
        }

        // First trace all branches starting from degree != 2 vertices (endpoints & junctions)
        foreach (var (v, nbrs) in adj)
        {
            if (nbrs.Count == 2) continue;
            foreach (int nb in nbrs)
                if (!usedEdges.Contains(Key(v, nb)))
                    TraceFrom(v, nb);
        }

        // Then trace any remaining pure closed loops (all degree == 2)
        foreach (var (a, b) in edgeSet)
            if (!usedEdges.Contains((a, b)))
                TraceFrom(a, b);
    }

    static void SeedFromSelectedFaces(MeshTools.View view)
    {
        var centers = new List<(Num Pos, Num Normal)>();
        foreach (int fi in view.SelectedFaces)
        {
            var cs = view.Corners[fi];
            if (cs.Length < 3) continue;
            Num sum = Num.Zero;
            for (int i = 0; i < cs.Length; i++) sum += view.Pos[cs[i]];
            Num c = sum / cs.Length;
            Num n = HoleRing.Normal(cs.Select(idx => view.Pos[idx]).ToList());
            if (n.LengthSquared() < 1e-8f) n = Num.UnitY;
            else n = Num.Normalize(n);
            centers.Add((c, n));
        }
        if (centers.Count < 2) return;
        var idxList = new List<int>();
        if (centers.Count == 2)
        {
            float dist = Num.Distance(centers[0].Pos, centers[1].Pos);
            float stub = Math.Clamp(dist * 0.25f, 0.04f, 0.22f);
            nodes.Add(new PipeNode(centers[0].Pos, 1f, centers[0].Normal));
            nodes.Add(new PipeNode(centers[0].Pos + centers[0].Normal * stub, 1f, centers[0].Normal));
            nodes.Add(new PipeNode(centers[1].Pos + centers[1].Normal * stub, 1f, centers[1].Normal));
            nodes.Add(new PipeNode(centers[1].Pos, 1f, centers[1].Normal));
            idxList.AddRange(new[] { 0, 1, 2, 3 });
        }
        else
        {
            for (int i = 0; i < centers.Count; i++)
            {
                nodes.Add(new PipeNode(centers[i].Pos, 1f, centers[i].Normal));
                idxList.Add(i);
            }
        }
        branches.Add(new PipeBranch(idxList, Closed: false));
    }

    static void SeedFromSelectedPoints(MeshTools.View view)
    {
        var idxList = new List<int>();
        foreach (int pi in view.SelectedPoints)
        {
            if (pi < 0 || pi >= view.Pos.Count) continue;
            idxList.Add(nodes.Count);
            nodes.Add(new PipeNode(view.Pos[pi]));
        }
        if (idxList.Count >= 2)
            branches.Add(new PipeBranch(idxList, Closed: false));
    }

    static void SeedFromSingleFace(MeshTools.View view)
    {
        int fi = view.SelectedFaces.First();
        var cs = view.Corners[fi];
        if (cs.Length < 3) return;
        Num sum = Num.Zero;
        for (int i = 0; i < cs.Length; i++) sum += view.Pos[cs[i]];
        Num c = sum / cs.Length;
        Num n = HoleRing.Normal(cs.Select(idx => view.Pos[idx]).ToList());
        n = n.LengthSquared() > 1e-8f ? Num.Normalize(n) : Num.UnitY;
        nodes.Add(new PipeNode(c, 1f, n));
        nodes.Add(new PipeNode(c + n * 0.25f, 1f, n));
        branches.Add(new PipeBranch(new List<int> { 0, 1 }, Closed: false));
    }

    static void SeedFromSinglePoint(MeshTools.View view)
    {
        int pi = view.SelectedPoints.First();
        if (pi < 0 || pi >= view.Pos.Count) return;
        Num p = view.Pos[pi];
        nodes.Add(new PipeNode(p, 1f, Num.UnitY));
        nodes.Add(new PipeNode(p + Num.UnitY * 0.25f, 1f, Num.UnitY));
        branches.Add(new PipeBranch(new List<int> { 0, 1 }, Closed: false));
    }

    // ---------- Undo / Redo & Preview ----------

    static List<PipeNode> CloneNodes(IReadOnlyList<PipeNode> src) => src.Select(n => n with { }).ToList();
    static List<PipeBranch> CloneBranches(IReadOnlyList<PipeBranch> src) => src.Select(b => new PipeBranch(new List<int>(b.NodeIndices), b.Closed)).ToList();

    static void PushUndo()
    {
        if (undoStack.Count >= 48) undoStack.RemoveAt(0);
        undoStack.Add(new NodeUndoState(CloneNodes(nodes), CloneBranches(branches), selectedNode, activeBranch));
        redoStack.Clear();
    }

    static void PerformUndo()
    {
        if (undoStack.Count == 0) return;
        redoStack.Add(new NodeUndoState(CloneNodes(nodes), CloneBranches(branches), selectedNode, activeBranch));
        var prev = undoStack[^1];
        undoStack.RemoveAt(undoStack.Count - 1);
        nodes = prev.Nodes;
        branches = prev.Branches;
        selectedNode = prev.SelectedNode;
        activeBranch = prev.ActiveBranch;
        RecomputePreview();
    }

    static void PerformRedo()
    {
        if (redoStack.Count == 0) return;
        undoStack.Add(new NodeUndoState(CloneNodes(nodes), CloneBranches(branches), selectedNode, activeBranch));
        var next = redoStack[^1];
        redoStack.RemoveAt(redoStack.Count - 1);
        nodes = next.Nodes;
        branches = next.Branches;
        selectedNode = next.SelectedNode;
        activeBranch = next.ActiveBranch;
        RecomputePreview();
    }

    static void RecomputePreview()
    {
        previewVerts.Clear();
        errorNote = "";
        if (nodes.Count < 2 || branches.Count == 0)
        {
            previewResult = null;
            return;
        }
        try
        {
            var res = PipeBuilderMath.Build(nodes, branches, settings);
            if (!string.IsNullOrEmpty(res.Error))
            {
                errorNote = res.Error;
                previewResult = null;
                return;
            }
            previewResult = res;
            for (int i = 0; i < res.Vertices.Count; i++)
            {
                var v = res.Vertices[i];
                previewVerts.Add(new Vector3(v.X, v.Y, v.Z));
            }
        }
        catch (Exception ex)
        {
            errorNote = ex.Message;
            previewResult = null;
        }
    }

    // ---------- Update() / Tick() Interaction ----------

    static Vector2 MouseGuiPos()
    {
        if (Mouse.current is not { } m) return new Vector2(-1000f, -1000f);
        var p = m.position.ReadValue();
        return new Vector2(p.x, Screen.height - p.y);
    }

    static bool TryWorldToGui(Camera cam, Vector3 worldPos, out Vector2 gui)
    {
        Vector3 sp = cam.WorldToScreenPoint(worldPos);
        if (sp.z <= 0.01f) { gui = default; return false; }
        gui = new Vector2(sp.x, Screen.height - sp.y);
        return true;
    }

    static void RebuildHandleCache(Camera? cam)
    {
        handles.Clear();
        if (cam == null) return;

        // 1. ● Spine Nodes
        for (int i = 0; i < nodes.Count; i++)
        {
            var lp = new Vector3(nodes[i].Position.X, nodes[i].Position.Y, nodes[i].Position.Z);
            if (TryWorldToGui(cam, meshToWorld.MultiplyPoint3x4(lp), out var g))
                handles.Add(new HandleRef(HandleKind.Node, -1, i, false, g, lp));
        }

        // 2. ◆ Midpoint Bend Handles & ⊕ Tip Extend Handles
        for (int bi = 0; bi < branches.Count; bi++)
        {
            var br = branches[bi];
            int cnt = br.NodeIndices.Count;
            if (cnt < 2) continue;

            int spans = br.Closed ? cnt : cnt - 1;
            for (int si = 0; si < spans; si++)
            {
                int a = br.NodeIndices[si];
                int b = br.NodeIndices[(si + 1) % cnt];
                if (a < 0 || a >= nodes.Count || b < 0 || b >= nodes.Count) continue;
                Num mid = (nodes[a].Position + nodes[b].Position) * 0.5f;
                var lp = new Vector3(mid.X, mid.Y, mid.Z);
                if (TryWorldToGui(cam, meshToWorld.MultiplyPoint3x4(lp), out var g))
                    handles.Add(new HandleRef(HandleKind.Midpoint, bi, si, false, g, lp));
            }

            if (!br.Closed)
            {
                // Start tip ⊕
                int i0 = br.NodeIndices[0], i1 = br.NodeIndices[1];
                if (i0 >= 0 && i0 < nodes.Count && i1 >= 0 && i1 < nodes.Count)
                {
                    Num dir = nodes[i0].Position - nodes[i1].Position;
                    dir = dir.LengthSquared() > 1e-8f ? Num.Normalize(dir) : -Num.UnitZ;
                    Num tip = nodes[i0].Position + dir * 0.08f;
                    var lp = new Vector3(tip.X, tip.Y, tip.Z);
                    if (TryWorldToGui(cam, meshToWorld.MultiplyPoint3x4(lp), out var g))
                        handles.Add(new HandleRef(HandleKind.TipExtend, bi, 0, false, g, lp));
                }
                // End tip ⊕
                int j0 = br.NodeIndices[^1], j1 = br.NodeIndices[^2];
                if (j0 >= 0 && j0 < nodes.Count && j1 >= 0 && j1 < nodes.Count)
                {
                    Num dir = nodes[j0].Position - nodes[j1].Position;
                    dir = dir.LengthSquared() > 1e-8f ? Num.Normalize(dir) : Num.UnitZ;
                    Num tip = nodes[j0].Position + dir * 0.08f;
                    var lp = new Vector3(tip.X, tip.Y, tip.Z);
                    if (TryWorldToGui(cam, meshToWorld.MultiplyPoint3x4(lp), out var g))
                        handles.Add(new HandleRef(HandleKind.TipExtend, bi, cnt - 1, true, g, lp));
                }
            }
        }
    }

    static HandleRef PickHandle(Vector2 guiPos)
    {
        HandleRef best = default;
        float bestDist = float.MaxValue;
        for (int i = 0; i < handles.Count; i++)
        {
            var h = handles[i];
            float r = h.Kind == HandleKind.Node ? NodeHitRadius : h.Kind == HandleKind.Midpoint ? MidHitRadius : TipHitRadius;
            float d = Vector2.Distance(guiPos, h.ScreenGui);
            // Nodes take priority over overlapping midpoints/tips
            float bias = h.Kind == HandleKind.Node ? 0f : 3f;
            if (d <= r && d + bias < bestDist)
            {
                bestDist = d + bias;
                best = h;
            }
        }
        return best;
    }

    static bool TryRaycastArmourSurface(Camera cam, Vector2 screenPosBottomLeft, float surfaceLift, out Num localPos, out Num localNorm)
    {
        localPos = default;
        localNorm = Num.UnitY;
        var ray = cam.ScreenPointToRay(new Vector3(screenPosBottomLeft.x, screenPosBottomLeft.y, 0f));
        if (!Physics.Raycast(ray, out RaycastHit hit, 200f)) return false;
        Vector3 liftedW = hit.point + hit.normal * surfaceLift;
        Vector3 lp = worldToMesh.MultiplyPoint3x4(liftedW);
        Vector3 ln = worldToMesh.MultiplyVector(hit.normal);
        if (ln.sqrMagnitude > 1e-6f) ln.Normalize();
        else ln = Vector3.up;
        localPos = new Num(lp.x, lp.y, lp.z);
        localNorm = new Num(ln.x, ln.y, ln.z);
        return true;
    }

    static void BeginNodeDrag(Camera cam, int nodeIdx, Vector2 mouseBottomLeft)
    {
        if (nodeIdx < 0 || nodeIdx >= nodes.Count) return;
        selectedNode = nodeIdx;
        draggingHandle = true;
        dragNodeIndex = nodeIdx;
        dragLock = DragAxisLock.Free;
        var lp = new Vector3(nodes[nodeIdx].Position.X, nodes[nodeIdx].Position.Y, nodes[nodeIdx].Position.Z);
        dragStartLocal = lp;
        dragPlaneOriginW = meshToWorld.MultiplyPoint3x4(lp);
        dragPlaneNormalW = -cam.transform.forward;
        var plane = new Plane(dragPlaneNormalW, dragPlaneOriginW);
        var ray = cam.ScreenPointToRay(new Vector3(mouseBottomLeft.x, mouseBottomLeft.y, 0f));
        dragStartHitW = plane.Raycast(ray, out float enter) ? ray.GetPoint(enter) : dragPlaneOriginW;
    }

    internal static void Tick()
    {
        PointerOver = false;
        if (!active) return;

        var designer = DesignEditor.Instance;
        if (designer == null || !designer.IsReady || designer.Session != sessionId)
        {
            Cancel();
            return;
        }

        ResolveFrame(designer, editorRef, parentPartVuid);
        BuildPopupLayout();

        var kb = Keyboard.current;
        var mouse = Mouse.current;
        Vector2 mpGui = MouseGuiPos();

        // Inline numeric typing
        if (typingField != FieldId.None && kb != null)
        {
            PointerOver = true;
            InputShield.Claim();
            PollTypingKeys(kb);
            return;
        }

        // Escape cancels drag first, then Click-Route, then Studio
        if (kb?.escapeKey.wasPressedThisFrame == true)
        {
            if (draggingGizmoAxis >= 0) { CancelGizmoDrag(undo: true); return; }
            if (draggingHandle) { draggingHandle = false; dragNodeIndex = -1; PerformUndo(); return; }
            if (clickRouteMode) { clickRouteMode = false; return; }
            Cancel();
            return;
        }

        // Sync active [Scale] [Move] [Rotate] mode directly from Sprocket's bottom-left transform bar
        if (draggingGizmoAxis < 0)
            activeGizmoMode = (GizmoMode)Math.Clamp(ViewportToolbar.ActiveNativeTransformModeIndex, 0, 2);

        // In-session Ctrl+Z / Ctrl+Y node undo/redo
        if (kb != null && kb.ctrlKey.isPressed && !draggingHandle && draggingGizmoAxis < 0)
        {
            if (kb.zKey.wasPressedThisFrame) { PerformUndo(); return; }
            if (kb.yKey.wasPressedThisFrame) { PerformRedo(); return; }
        }

        // Popup pointer / drag / scrub / click / scroll handling
        bool overPop = popupBox.Contains(mpGui) || draggingHeader || scrubbingField != FieldId.None;
        if (overPop)
        {
            PointerOver = true;
            InputShield.Claim();
        }

        if (mouse != null && HandlePopupInput(mouse, kb, mpGui, designer))
            return;

        // 3D Viewport Handle & Transform Gizmo interaction
        var cam = Camera.main;
        RebuildHandleCache(cam);
        RebuildTransformGizmo(cam);
        if (cam == null || mouse == null) return;

        Vector2 mpScreen = mouse.position.ReadValue();

        if (draggingGizmoAxis >= 0)
        {
            PointerOver = true;
            InputShield.Claim();
            UpdateGizmoDrag(cam, mouse, kb, mpScreen, mpGui);
            return;
        }

        if (draggingHandle)
        {
            PointerOver = true;
            InputShield.Claim();

            // Live axis / surface lock hotkeys during drag
            if (kb != null)
            {
                if (kb.xKey.wasPressedThisFrame) dragLock = dragLock == DragAxisLock.X ? DragAxisLock.Free : DragAxisLock.X;
                else if (kb.yKey.wasPressedThisFrame) dragLock = dragLock == DragAxisLock.Y ? DragAxisLock.Free : DragAxisLock.Y;
                else if (kb.zKey.wasPressedThisFrame) dragLock = dragLock == DragAxisLock.Z ? DragAxisLock.Free : DragAxisLock.Z;
                else if (kb.nKey.wasPressedThisFrame) dragLock = dragLock == DragAxisLock.Normal ? DragAxisLock.Free : DragAxisLock.Normal;
                else if (kb.sKey.wasPressedThisFrame) dragLock = dragLock == DragAxisLock.Surface ? DragAxisLock.Free : DragAxisLock.Surface;
            }

            if (mouse.rightButton.wasPressedThisFrame)
            {
                draggingHandle = false;
                dragNodeIndex = -1;
                PerformUndo();
                return;
            }

            if (!mouse.leftButton.isPressed)
            {
                draggingHandle = false;
                dragNodeIndex = -1;
                dragLock = DragAxisLock.Free;
                return;
            }

            if (dragNodeIndex >= 0 && dragNodeIndex < nodes.Count)
            {
                bool surfaceGlide = dragLock == DragAxisLock.Surface || (kb?.altKey.isPressed == true);
                if (surfaceGlide)
                {
                    float lift = settings.DiameterMeters * 0.5f * nodes[dragNodeIndex].RadiusScale + 0.002f;
                    if (TryRaycastArmourSurface(cam, mpScreen, lift, out Num lp, out Num ln))
                    {
                        nodes[dragNodeIndex] = nodes[dragNodeIndex] with { Position = lp, SurfaceNormal = ln };
                        RecomputePreview();
                    }
                }
                else
                {
                    var plane = new Plane(dragPlaneNormalW, dragPlaneOriginW);
                    var ray = cam.ScreenPointToRay(new Vector3(mpScreen.x, mpScreen.y, 0f));
                    if (plane.Raycast(ray, out float enter))
                    {
                        Vector3 deltaW = ray.GetPoint(enter) - dragStartHitW;
                        if (kb?.shiftKey.isPressed == true) deltaW *= 0.25f;
                        Vector3 deltaL = worldToMesh.MultiplyVector(deltaW);
                        if (dragLock == DragAxisLock.X) deltaL = new Vector3(deltaL.x, 0f, 0f);
                        else if (dragLock == DragAxisLock.Y) deltaL = new Vector3(0f, deltaL.y, 0f);
                        else if (dragLock == DragAxisLock.Z) deltaL = new Vector3(0f, 0f, deltaL.z);
                        else if (dragLock == DragAxisLock.Normal)
                        {
                            Num n = nodes[dragNodeIndex].SurfaceNormal ?? Num.UnitY;
                            Vector3 nv = new Vector3(n.X, n.Y, n.Z).normalized;
                            deltaL = nv * Vector3.Dot(deltaL, nv);
                        }
                        Vector3 np = dragStartLocal + deltaL;
                        nodes[dragNodeIndex] = nodes[dragNodeIndex] with { Position = new Num(np.x, np.y, np.z) };
                        RecomputePreview();
                    }
                }
            }
            return;
        }

        if (overPop || Ui.PointerOverGameUi())
        {
            hoveredHandle = default;
            hoveredGizmoAxis = -1;
            return;
        }

        // Hit-test 3D Transform Widget (Move arrows / Scale stems / Rotate rings) on selectedNode
        hoveredGizmoAxis = PickTransformGizmoAxis(mpGui);
        if (hoveredGizmoAxis >= 0)
        {
            hoveredHandle = default;
            PointerOver = true;
            InputShield.Claim();
            if (mouse.leftButton.wasPressedThisFrame)
            {
                BeginGizmoDrag(cam, hoveredGizmoAxis, mpScreen, mpGui, kb);
                return;
            }
            return;
        }

        hoveredHandle = PickHandle(mpGui);
        if (hoveredHandle.Kind != HandleKind.None)
        {
            PointerOver = true;
            InputShield.Claim();

            // Scroll on ● node scales RadiusScale (0.25x..3.0x)
            if (hoveredHandle.Kind == HandleKind.Node)
            {
                float sy = mouse.scroll.ReadValue().y;
                if (MathF.Abs(sy) > 0.01f)
                {
                    PushUndo();
                    int ni = hoveredHandle.Index;
                    float nextScale = Math.Clamp(MathF.Round((nodes[ni].RadiusScale + (sy > 0f ? 0.1f : -0.1f)) * 10f) / 10f, 0.25f, 3.0f);
                    nodes[ni] = nodes[ni] with { RadiusScale = nextScale };
                    selectedNode = ni;
                    RecomputePreview();
                    return;
                }

                // RMB on ● node resets flare or deletes interior node
                if (mouse.rightButton.wasPressedThisFrame)
                {
                    int ni = hoveredHandle.Index;
                    if (MathF.Abs(nodes[ni].RadiusScale - 1f) > 0.01f)
                    {
                        PushUndo();
                        nodes[ni] = nodes[ni] with { RadiusScale = 1f };
                        RecomputePreview();
                    }
                    else
                    {
                        TryRemoveInteriorNode(ni);
                    }
                    return;
                }
            }

            if (mouse.leftButton.wasPressedThisFrame)
            {
                if (hoveredHandle.Kind == HandleKind.Node)
                {
                    PushUndo();
                    BeginNodeDrag(cam, hoveredHandle.Index, mpScreen);
                }
                else if (hoveredHandle.Kind == HandleKind.Midpoint)
                {
                    PushUndo();
                    int bi = hoveredHandle.BranchIndex;
                    int si = hoveredHandle.Index;
                    var br = branches[bi];
                    int a = br.NodeIndices[si];
                    int b = br.NodeIndices[(si + 1) % br.NodeIndices.Count];
                    Num midP = (nodes[a].Position + nodes[b].Position) * 0.5f;
                    float midS = (nodes[a].RadiusScale + nodes[b].RadiusScale) * 0.5f;
                    int newIdx = nodes.Count;
                    nodes.Add(new PipeNode(midP, midS, nodes[a].SurfaceNormal));
                    br.NodeIndices.Insert(si + 1, newIdx);
                    activeBranch = bi;
                    RecomputePreview();
                    BeginNodeDrag(cam, newIdx, mpScreen);
                }
                else if (hoveredHandle.Kind == HandleKind.TipExtend)
                {
                    PushUndo();
                    int bi = hoveredHandle.BranchIndex;
                    var br = branches[bi];
                    int refIdx = hoveredHandle.IsEndTip ? br.NodeIndices[^1] : br.NodeIndices[0];
                    int newIdx = nodes.Count;
                    var lp = hoveredHandle.LocalPos;
                    nodes.Add(new PipeNode(new Num(lp.x, lp.y, lp.z), nodes[refIdx].RadiusScale, nodes[refIdx].SurfaceNormal));
                    if (hoveredHandle.IsEndTip) br.NodeIndices.Add(newIdx);
                    else br.NodeIndices.Insert(0, newIdx);
                    activeBranch = bi;
                    RecomputePreview();
                    BeginNodeDrag(cam, newIdx, mpScreen);
                }
                return;
            }
        }

        // Shift+Left-Click (NEVER Ctrl+Click!) OR plain Left-Click in Click-Route mode appends surface node
        bool wantRouteClick = mouse.leftButton.wasPressedThisFrame
            && (clickRouteMode || (kb?.shiftKey.isPressed == true && !kb.ctrlKey.isPressed && !kb.altKey.isPressed));
        if (wantRouteClick)
        {
            InputShield.Claim();
            float lift = settings.DiameterMeters * 0.5f + 0.002f;
            if (TryRaycastArmourSurface(cam, mpScreen, lift, out Num lp, out Num ln))
            {
                PushUndo();
                int newIdx = nodes.Count;
                nodes.Add(new PipeNode(lp, 1f, ln));
                if (branches.Count == 0)
                {
                    branches.Add(new PipeBranch(new List<int> { newIdx }, Closed: false));
                    activeBranch = 0;
                }
                else
                {
                    activeBranch = Math.Clamp(activeBranch, 0, branches.Count - 1);
                    branches[activeBranch].NodeIndices.Add(newIdx);
                }
                selectedNode = newIdx;
                RecomputePreview();
            }
        }
    }

    static void CancelGizmoDrag(bool undo)
    {
        draggingGizmoAxis = -1;
        gizmoHudText = "";
        gizmoRotateDownstream.Clear();
        if (undo) PerformUndo();
    }

    static float WorldUnitsForPixels(Camera cam, Vector3 worldPos, float targetPixels)
    {
        float dist = Vector3.Dot(worldPos - cam.transform.position, cam.transform.forward);
        if (dist <= 0.05f) dist = 0.05f;
        float worldHeightAtDist = cam.orthographic
            ? cam.orthographicSize * 2f
            : 2f * dist * MathF.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
        return Math.Clamp(worldHeightAtDist * (targetPixels / MathF.Max(1f, Screen.height)), 0.03f, 5f);
    }

    static void RebuildTransformGizmo(Camera? cam)
    {
        gizmoVisible = false;
        gizmoAxisValid[0] = gizmoAxisValid[1] = gizmoAxisValid[2] = false;
        gizmoRingCounts[0] = gizmoRingCounts[1] = gizmoRingCounts[2] = 0;

        if (cam == null || selectedNode < 0 || selectedNode >= nodes.Count) return;

        var lp = new Vector3(nodes[selectedNode].Position.X, nodes[selectedNode].Position.Y, nodes[selectedNode].Position.Z);
        gizmoOriginW = meshToWorld.MultiplyPoint3x4(lp);
        if (!TryWorldToGui(cam, gizmoOriginW, out gizmoOriginGui)) return;

        gizmoLenW = WorldUnitsForPixels(cam, gizmoOriginW, 68f);

        bool useGlobal = TransformOrientation.CurrentSpace == GizmoSpace.Global;
        gizmoAxesW[0] = useGlobal ? Vector3.right : meshToWorld.MultiplyVector(Vector3.right).normalized;
        gizmoAxesW[1] = useGlobal ? Vector3.up : meshToWorld.MultiplyVector(Vector3.up).normalized;
        gizmoAxesW[2] = useGlobal ? Vector3.forward : meshToWorld.MultiplyVector(Vector3.forward).normalized;
        if (gizmoAxesW[0].sqrMagnitude < 1e-6f) gizmoAxesW[0] = Vector3.right;
        if (gizmoAxesW[1].sqrMagnitude < 1e-6f) gizmoAxesW[1] = Vector3.up;
        if (gizmoAxesW[2].sqrMagnitude < 1e-6f) gizmoAxesW[2] = Vector3.forward;

        gizmoVisible = true;
        if (activeGizmoMode == GizmoMode.Rotate)
        {
            const int Segs = 36;
            float ringR = gizmoLenW * 0.92f;
            for (int a = 0; a < 3; a++)
            {
                Vector3 u = gizmoAxesW[(a + 1) % 3] * ringR;
                Vector3 v = gizmoAxesW[(a + 2) % 3] * ringR;
                int count = 0;
                for (int s = 0; s <= Segs; s++)
                {
                    float ang = (float)s / Segs * MathF.PI * 2f;
                    Vector3 wp = gizmoOriginW + u * MathF.Cos(ang) + v * MathF.Sin(ang);
                    if (TryWorldToGui(cam, wp, out var g))
                        gizmoRingPts[a][count++] = g;
                }
                gizmoRingCounts[a] = count;
                gizmoAxisValid[a] = count >= 8;
            }
        }
        else
        {
            for (int a = 0; a < 3; a++)
            {
                Vector3 tipW = gizmoOriginW + gizmoAxesW[a] * gizmoLenW;
                if (TryWorldToGui(cam, tipW, out var tipGui) && Vector2.Distance(gizmoOriginGui, tipGui) >= 8f)
                {
                    gizmoTipsGui[a] = tipGui;
                    gizmoAxisValid[a] = true;
                }
            }
        }
    }

    static float DistPointToSegment2D(Vector2 p, Vector2 a, Vector2 b)
    {
        Vector2 ab = b - a;
        float lenSq = ab.sqrMagnitude;
        if (lenSq < 1e-5f) return Vector2.Distance(p, a);
        float t = Math.Clamp(Vector2.Dot(p - a, ab) / lenSq, 0f, 1f);
        return Vector2.Distance(p, a + ab * t);
    }

    static int PickTransformGizmoAxis(Vector2 guiPos)
    {
        if (!gizmoVisible) return -1;
        // Keep inner center free for direct ● node grab
        if (Vector2.Distance(guiPos, gizmoOriginGui) <= NodeHitRadius) return -1;

        int bestAxis = -1;
        float bestDist = 11f;
        if (activeGizmoMode == GizmoMode.Rotate)
        {
            for (int a = 0; a < 3; a++)
            {
                int cnt = gizmoRingCounts[a];
                if (cnt < 2) continue;
                var pts = gizmoRingPts[a];
                for (int i = 0; i < cnt - 1; i++)
                {
                    float d = DistPointToSegment2D(guiPos, pts[i], pts[i + 1]);
                    if (d < bestDist) { bestDist = d; bestAxis = a; }
                }
            }
        }
        else
        {
            for (int a = 0; a < 3; a++)
            {
                if (!gizmoAxisValid[a]) continue;
                // Exclude inner 12px near origin so center node stays easy to grab
                Vector2 dir = (gizmoTipsGui[a] - gizmoOriginGui).normalized;
                Vector2 start = gizmoOriginGui + dir * 12f;
                float d = DistPointToSegment2D(guiPos, start, gizmoTipsGui[a]);
                float tipD = Vector2.Distance(guiPos, gizmoTipsGui[a]);
                float eff = MathF.Min(d, tipD * 0.85f);
                if (eff < bestDist) { bestDist = eff; bestAxis = a; }
            }
        }
        return bestAxis;
    }

    /// Closest parameter `t` along 3D line `origin + axis * t` to camera ray `ray`.
    static float ClosestParamOnAxis(Ray ray, Vector3 origin, Vector3 axis)
    {
        Vector3 w0 = origin - ray.origin;
        float b = Vector3.Dot(axis, ray.direction);
        float d = Vector3.Dot(axis, w0);
        float e = Vector3.Dot(ray.direction, w0);
        float denom = 1f - b * b;
        if (MathF.Abs(denom) < 1e-4f) return 0f;
        return (b * e - d) / denom;
    }

    static void BeginGizmoDrag(Camera cam, int axisIdx, Vector2 mpScreen, Vector2 mpGui, Keyboard? kb)
    {
        if (selectedNode < 0 || selectedNode >= nodes.Count) return;
        PushUndo();
        draggingGizmoAxis = axisIdx;
        draggingGizmoKind = activeGizmoMode;
        dragNodeIndex = selectedNode;
        var lp = new Vector3(nodes[selectedNode].Position.X, nodes[selectedNode].Position.Y, nodes[selectedNode].Position.Z);
        dragStartLocal = lp;
        gizmoHudText = "";

        var ray = cam.ScreenPointToRay(new Vector3(mpScreen.x, mpScreen.y, 0f));
        if (draggingGizmoKind == GizmoMode.Move)
        {
            gizmoDragStartParam = ClosestParamOnAxis(ray, gizmoOriginW, gizmoAxesW[axisIdx]);
        }
        else if (draggingGizmoKind == GizmoMode.Scale)
        {
            gizmoDragStartParam = ClosestParamOnAxis(ray, gizmoOriginW, gizmoAxesW[axisIdx]);
            gizmoDragStartScale = nodes[selectedNode].RadiusScale;
            gizmoDragStartDiam = settings.DiameterMeters;
        }
        else // Rotate
        {
            Vector2 v = mpGui - gizmoOriginGui;
            gizmoDragStartAngleScreen = MathF.Atan2(v.y, v.x) * Mathf.Rad2Deg;
            gizmoDragAccumDeg = 0f;
            gizmoDragStartProfileRot = settings.ProfileRotDeg;
            gizmoDragStartSlashAngle = settings.SlashAngleDeg;
            // Match visual clockwise screen drag to right-handed world rotation around axisW
            gizmoRotateSign = Vector3.Dot(gizmoAxesW[axisIdx], cam.transform.forward) >= 0f ? 1f : -1f;

            // Collect downstream nodes in the branch containing selectedNode
            gizmoRotateDownstream.Clear();
            bool forceTwist = kb?.shiftKey.isPressed == true;
            if (!forceTwist)
            {
                for (int bi = 0; bi < branches.Count; bi++)
                {
                    var br = branches[bi];
                    int pos = br.NodeIndices.IndexOf(selectedNode);
                    if (pos < 0 || pos >= br.NodeIndices.Count - 1) continue;
                    var seen = new HashSet<int> { selectedNode };
                    for (int k = pos + 1; k < br.NodeIndices.Count; k++)
                    {
                        int ni = br.NodeIndices[k];
                        if (ni >= 0 && ni < nodes.Count && seen.Add(ni))
                            gizmoRotateDownstream.Add((ni, nodes[ni]));
                    }
                    break;
                }
            }
            gizmoRotateWholeBranch = gizmoRotateDownstream.Count > 0;
        }
    }

    static void UpdateGizmoDrag(Camera cam, Mouse mouse, Keyboard? kb, Vector2 mpScreen, Vector2 mpGui)
    {
        if (mouse.rightButton.wasPressedThisFrame)
        {
            CancelGizmoDrag(undo: true);
            return;
        }
        if (!mouse.leftButton.isPressed)
        {
            CancelGizmoDrag(undo: false);
            return;
        }
        if (dragNodeIndex < 0 || dragNodeIndex >= nodes.Count || draggingGizmoAxis < 0 || draggingGizmoAxis > 2)
        {
            CancelGizmoDrag(undo: false);
            return;
        }

        bool shift = kb?.shiftKey.isPressed == true;
        bool ctrl = kb?.ctrlKey.isPressed == true;
        var ray = cam.ScreenPointToRay(new Vector3(mpScreen.x, mpScreen.y, 0f));

        if (draggingGizmoKind == GizmoMode.Move)
        {
            float tNow = ClosestParamOnAxis(ray, gizmoOriginW, gizmoAxesW[draggingGizmoAxis]);
            float deltaW = tNow - gizmoDragStartParam;
            if (shift) deltaW *= 0.25f;
            if (ctrl) deltaW = MathF.Round(deltaW / 0.01f) * 0.01f; // 10mm snap on Ctrl
            Vector3 deltaL = worldToMesh.MultiplyVector(gizmoAxesW[draggingGizmoAxis] * deltaW);
            Vector3 np = dragStartLocal + deltaL;
            nodes[dragNodeIndex] = nodes[dragNodeIndex] with { Position = new Num(np.x, np.y, np.z) };
            gizmoHudText = $"MOVE {AxisNames[draggingGizmoAxis]} {deltaW * 1000f:+0;-0;0} mm";
            RecomputePreview();
        }
        else if (draggingGizmoKind == GizmoMode.Scale)
        {
            float tNow = ClosestParamOnAxis(ray, gizmoOriginW, gizmoAxesW[draggingGizmoAxis]);
            float deltaW = tNow - gizmoDragStartParam;
            float factor = Math.Clamp(1f + deltaW / MathF.Max(0.05f, gizmoLenW), 0.15f, 4.0f);
            if (shift)
            {
                float newDiam = Math.Clamp(MathF.Round(gizmoDragStartDiam * factor * 1000f) / 1000f, 0.004f, 0.500f);
                settings = settings with { DiameterMeters = newDiam };
                gizmoHudText = $"PIPE Ø {newDiam * 1000f:0.#} mm";
            }
            else
            {
                float nextScale = Math.Clamp(MathF.Round(gizmoDragStartScale * factor * 20f) / 20f, 0.25f, 3.0f);
                nodes[dragNodeIndex] = nodes[dragNodeIndex] with { RadiusScale = nextScale };
                float effMm = settings.DiameterMeters * nextScale * 1000f;
                gizmoHudText = $"NODE Ø {effMm:0.#} mm ({nextScale:0.00}×)";
            }
            RecomputePreview();
        }
        else // Rotate
        {
            Vector2 v = mpGui - gizmoOriginGui;
            if (v.sqrMagnitude < 16f) return;
            float curAng = MathF.Atan2(v.y, v.x) * Mathf.Rad2Deg;
            float step = Mathf.DeltaAngle(gizmoDragStartAngleScreen, curAng);
            gizmoDragStartAngleScreen = curAng;
            gizmoDragAccumDeg += step * gizmoRotateSign;

            float appliedDeg = gizmoDragAccumDeg;
            if (ctrl)
            {
                float snap = shift ? 5f : 15f;
                appliedDeg = MathF.Round(appliedDeg / snap) * snap;
            }

            if (gizmoRotateWholeBranch && gizmoRotateDownstream.Count > 0)
            {
                Vector3 axisL = worldToMesh.MultiplyVector(gizmoAxesW[draggingGizmoAxis]);
                if (axisL.sqrMagnitude < 1e-6f) axisL = Vector3.up;
                else axisL.Normalize();
                Quaternion rotL = Quaternion.AngleAxis(appliedDeg, axisL);
                for (int i = 0; i < gizmoRotateDownstream.Count; i++)
                {
                    var (ni, initNode) = gizmoRotateDownstream[i];
                    if (ni < 0 || ni >= nodes.Count) continue;
                    Vector3 rel = new Vector3(initNode.Position.X, initNode.Position.Y, initNode.Position.Z) - dragStartLocal;
                    Vector3 rotP = dragStartLocal + rotL * rel;
                    Num? rotN = initNode.SurfaceNormal;
                    if (rotN.HasValue)
                    {
                        Vector3 rn = rotL * new Vector3(rotN.Value.X, rotN.Value.Y, rotN.Value.Z);
                        rotN = new Num(rn.x, rn.y, rn.z);
                    }
                    nodes[ni] = initNode with { Position = new Num(rotP.x, rotP.y, rotP.z), SurfaceNormal = rotN };
                }
                gizmoHudText = $"BEND {AxisNames[draggingGizmoAxis]} {appliedDeg:+0.#;-0.#;0}°";
            }
            else
            {
                float newRot = ((gizmoDragStartProfileRot + appliedDeg) % 360f + 360f) % 360f;
                settings = settings with { ProfileRotDeg = newRot };
                gizmoHudText = $"TWIST {appliedDeg:+0.#;-0.#;0}° ({newRot:0}°)";
            }
            RecomputePreview();
        }
    }

    static void TryRemoveInteriorNode(int nodeIdx)
    {
        for (int bi = 0; bi < branches.Count; bi++)
        {
            var br = branches[bi];
            int pos = br.NodeIndices.IndexOf(nodeIdx);
            if (pos < 0 || br.NodeIndices.Count < 3) continue;
            if (!br.Closed && (pos == 0 || pos == br.NodeIndices.Count - 1)) continue;
            PushUndo();
            br.NodeIndices.RemoveAt(pos);
            if (selectedNode == nodeIdx) selectedNode = br.NodeIndices[Math.Clamp(pos - 1, 0, br.NodeIndices.Count - 1)];
            RecomputePreview();
            return;
        }
    }

    static void AddBranchFromSelected()
    {
        if (nodes.Count == 0) return;
        int anchor = selectedNode >= 0 && selectedNode < nodes.Count ? selectedNode : nodes.Count - 1;
        PushUndo();
        Num dir = nodes[anchor].SurfaceNormal ?? Num.UnitY;
        if (dir.LengthSquared() < 1e-6f) dir = Num.UnitY;
        else dir = Num.Normalize(dir);
        int tipIdx = nodes.Count;
        nodes.Add(new PipeNode(nodes[anchor].Position + dir * 0.18f, nodes[anchor].RadiusScale, dir));
        branches.Add(new PipeBranch(new List<int> { anchor, tipIdx }, Closed: false));
        activeBranch = branches.Count - 1;
        selectedNode = tipIdx;
        RecomputePreview();
    }

    static void ToggleCloseLoop()
    {
        if (branches.Count == 0) return;
        activeBranch = Math.Clamp(activeBranch, 0, branches.Count - 1);
        var br = branches[activeBranch];
        if (br.NodeIndices.Count < 3) return;
        PushUndo();
        branches[activeBranch] = br with { Closed = !br.Closed };
        RecomputePreview();
    }

    static void CommitApply(DesignEditor designer)
    {
        RecomputePreview();
        if (previewResult == null || previewResult.Faces.Count == 0)
        {
            errorNote = string.IsNullOrEmpty(errorNote) ? "Place at least 2 nodes first." : errorNote;
            return;
        }

        var res = previewResult;
        if (outputMode == OutputMode.UpdatePipe && editingAddonVuid >= 0)
        {
            if (!designer.UpdateCustomAddonMeshFast(
                    editingAddonVuid, "Update Pipe", res.Summary,
                    res.Vertices, res.Faces, res.RecommendedPlateThickMm, res.RecommendedSmoothAngle,
                    out string? err, res.HardEdges))
            {
                errorNote = err ?? "Could not update pipe add-on.";
                return;
            }
            savedProjects[editingAddonVuid] = new PipeProjectSnapshot(parentPartVuid, CloneNodes(nodes), CloneBranches(branches), settings);
            Cancel();
            return;
        }

        if (outputMode == OutputMode.NewAddon)
        {
            if (!designer.CreateCustomAddonInPlace(
                    "Pipe Studio 2.0", res.Summary, parentPartVuid,
                    res.Vertices, res.Faces, res.RecommendedPlateThickMm, res.RecommendedSmoothAngle,
                    out int createdVuid, out string? err, res.HardEdges))
            {
                errorNote = err ?? "Could not create pipe add-on.";
                return;
            }
            if (createdVuid >= 0)
                savedProjects[createdVuid] = new PipeProjectSnapshot(parentPartVuid, CloneNodes(nodes), CloneBranches(branches), settings);
            Cancel();
            return;
        }

        // In This Mesh
        if (editorRef == null)
        {
            errorNote = "Enter structure edit mode to insert In This Mesh.";
            return;
        }
        var gen = new CadGenerators.GeneratedMesh(res.Vertices, res.Faces, res.Summary);
        MeshTools.Run(editorRef, "Pipe Studio 2.0", mesh =>
        {
            var view = new MeshTools.View(mesh);
            int srcFace = view.SelectedFaces.Count > 0 ? view.SelectedFaces.First() : 0;
            int anchorV = view.SelectedEdges.Count > 0 ? view.SelectedEdges[0].A
                : view.SelectedPoints.Count > 0 ? view.SelectedPoints.First() : 0;
            var plan = CadGenerators.ToRebuild(view.Pos, view.Corners, gen, srcFace, anchorV);
            return MeshTools.Apply(mesh, view, plan, res.Summary, gaps: false);
        });
        Cancel();
    }

    // ---------- Floating Popup Layout & Input (Tick) ----------

    static bool HandlePopupInput(Mouse mouse, Keyboard? kb, Vector2 mp, DesignEditor designer)
    {
        bool shift = kb?.shiftKey.isPressed == true;
        bool ctrl = kb?.ctrlKey.isPressed == true;

        if (draggingHeader)
        {
            if (mouse.leftButton.isPressed)
            {
                popupPos = mp - headerDragOffset;
                popupPos.x = Math.Clamp(popupPos.x, 8f, MathF.Max(8f, Screen.width - popupBox.width - 8f));
                popupPos.y = Math.Clamp(popupPos.y, 8f, MathF.Max(8f, Screen.height - popupBox.height - 8f));
            }
            else draggingHeader = false;
            return true;
        }

        if (scrubbingField != FieldId.None)
        {
            int idx = popScrubs.FindIndex(s => s.FieldId == scrubbingField);
            if (idx < 0 || !mouse.leftButton.isPressed)
            {
                var finished = scrubbingField;
                scrubbingField = FieldId.None;
                if (!scrubMoved && idx >= 0)
                {
                    typingField = finished;
                    typingBuf.Set(popScrubs[idx].Current.ToString("0.##", CultureInfo.InvariantCulture));
                }
                return true;
            }
            var sc = popScrubs[idx];
            float dx = mp.x - scrubStartX;
            if (MathF.Abs(dx) > 3f) scrubMoved = true;
            if (scrubMoved)
            {
                float sens = sc.NormalStep * 0.15f;
                sc.Setter(ToolPopupMath.DragDelta(scrubStartVal, dx, sens, shift, sc.Min, sc.Max, sc.FineStep));
            }
            return true;
        }

        if (!popupBox.Contains(mp)) return false;

        if (mouse.leftButton.wasPressedThisFrame)
        {
            if (closeRect.Contains(mp)) { Cancel(); return true; }
            if (headerRect.Contains(mp))
            {
                draggingHeader = true;
                headerDragOffset = mp - new Vector2(popupBox.x, popupBox.y);
                return true;
            }
            for (int i = 0; i < popButtons.Count; i++)
            {
                if (popButtons[i].Rect.Contains(mp))
                {
                    popButtons[i].OnClick();
                    return true;
                }
            }
            for (int i = 0; i < popScrubs.Count; i++)
            {
                var sc = popScrubs[i];
                if (!sc.Field.Contains(mp)) continue;
                if (sc.Minus.Contains(mp))
                    sc.Setter(ToolPopupMath.StepFloat(sc.Current, sc.NormalStep, sc.FineStep, sc.CoarseStep, shift, ctrl, -1, sc.Min, sc.Max));
                else if (sc.Plus.Contains(mp))
                    sc.Setter(ToolPopupMath.StepFloat(sc.Current, sc.NormalStep, sc.FineStep, sc.CoarseStep, shift, ctrl, +1, sc.Min, sc.Max));
                else
                {
                    scrubbingField = sc.FieldId;
                    scrubStartX = mp.x;
                    scrubStartVal = sc.Current;
                    scrubMoved = false;
                }
                return true;
            }
        }

        float sy = mouse.scroll.ReadValue().y;
        if (MathF.Abs(sy) > 0.01f)
        {
            int dir = sy > 0f ? 1 : -1;
            for (int i = 0; i < popScrubs.Count; i++)
            {
                var sc = popScrubs[i];
                if (!sc.Field.Contains(mp)) continue;
                sc.Setter(ToolPopupMath.StepFloat(sc.Current, sc.NormalStep, sc.FineStep, sc.CoarseStep, shift, ctrl, dir, sc.Min, sc.Max));
                return true;
            }
        }
        return true;
    }

    static void BuildPopupLayout()
    {
        popButtons.Clear();
        popScrubs.Clear();

        const float W = 342f, Pad = 10f, HeaderH = 26f, SubH = 18f, RowH = 23f, Gap = 4f, FooterH = 28f;
        float contentW = W - Pad * 2f;
        float labelW = 114f;
        float fieldX = 0f; // offset after popupPos resolved

        // Measure dynamic height by building in local Y then shifting by popupPos
        float curY = HeaderH + SubH + 4f;
        bool hasInfo = !string.IsNullOrEmpty(infoNote) || !string.IsNullOrEmpty(errorNote);

        // Helper to lay out buttons & scrubbers relative to (0, 0), then offset to (px, py)
        void AddFullBtn(string label, bool isActive, bool isAccent, Action onClick)
        {
            popButtons.Add(new PopHitBtn(new Rect(Pad, curY, contentW, RowH), label, isActive, isAccent, onClick));
            curY += RowH + Gap;
        }

        void AddHalfBtns(string l1, bool a1, Action c1, string l2, bool a2, Action c2)
        {
            float hw = (contentW - 4f) * 0.5f;
            popButtons.Add(new PopHitBtn(new Rect(Pad, curY, hw, RowH), l1, a1, false, c1));
            popButtons.Add(new PopHitBtn(new Rect(Pad + hw + 4f, curY, hw, RowH), l2, a2, false, c2));
            curY += RowH + Gap;
        }

        void AddThirdBtns(string l1, bool a1, Action c1, string l2, bool a2, Action c2, string l3, bool a3, Action c3)
        {
            float tw = (contentW - 8f) / 3f;
            popButtons.Add(new PopHitBtn(new Rect(Pad, curY, tw, RowH), l1, a1, false, c1));
            popButtons.Add(new PopHitBtn(new Rect(Pad + tw + 4f, curY, tw, RowH), l2, a2, false, c2));
            popButtons.Add(new PopHitBtn(new Rect(Pad + (tw + 4f) * 2f, curY, tw, RowH), l3, a3, false, c3));
            curY += RowH + Gap;
        }

        void AddScrub(string label, string valText, FieldId id, float cur, float min, float max, float nStep, float fStep, float cStep, Action<float> setter)
        {
            fieldX = Pad + labelW;
            float fw = contentW - labelW;
            var row = new Rect(Pad, curY, contentW, RowH);
            var field = new Rect(fieldX, curY, fw, RowH);
            var minus = new Rect(field.x, field.y, 22f, field.height);
            var plus = new Rect(field.xMax - 22f, field.y, 22f, field.height);
            popScrubs.Add(new PopHitScrub(row, field, minus, plus, label, valText, id,
                ToolPopupMath.Normalized01(cur, min, max), cur, min, max, nStep, fStep, cStep, setter));
            curY += RowH + Gap;
        }

        string outLbl = outputMode switch
        {
            OutputMode.UpdatePipe => $"Update Pipe #{editingAddonVuid}",
            OutputMode.InThisMesh => "In This Mesh",
            _ => "New Add-on",
        };
        AddFullBtn($"Output:  ‹  {outLbl}  ›", false, false, () =>
        {
            if (editingAddonVuid >= 0)
                outputMode = outputMode == OutputMode.UpdatePipe ? OutputMode.NewAddon : OutputMode.UpdatePipe;
            else
                outputMode = outputMode == OutputMode.NewAddon && editorRef != null ? OutputMode.InThisMesh : OutputMode.NewAddon;
        });

        AddFullBtn($"Profile:  ‹  {ProfileNames[(int)settings.Profile]}  ›", false, false, () =>
        {
            settings = settings with { Profile = (PipeProfileKind)(((int)settings.Profile + 1) % ProfileNames.Length) };
            RecomputePreview();
        });

        AddFullBtn($"Path:  ‹  {PathNames[(int)settings.PathMode]}  ›", false, false, () =>
        {
            settings = settings with { PathMode = (PipePathMode)(((int)settings.PathMode + 1) % PathNames.Length) };
            RecomputePreview();
        });

        AddHalfBtns(
            $"Start: {EndNames[(int)settings.StartEnd]}", false, () =>
            {
                settings = settings with { StartEnd = (PipeEndStyle)(((int)settings.StartEnd + 1) % EndNames.Length) };
                RecomputePreview();
            },
            $"End: {EndNames[(int)settings.EndEnd]}", false, () =>
            {
                settings = settings with { EndEnd = (PipeEndStyle)(((int)settings.EndEnd + 1) % EndNames.Length) };
                RecomputePreview();
            });

        float diamMm = settings.DiameterMeters * 1000f;
        AddScrub("Diameter (mm)", $"{diamMm:0.#}", FieldId.DiameterMm, diamMm, 4f, 500f, 5f, 1f, 25f, v =>
        {
            settings = settings with { DiameterMeters = Math.Clamp(MathF.Round(v), 4f, 500f) / 1000f };
            RecomputePreview();
        });

        AddScrub("Sides", settings.Sides.ToString(CultureInfo.InvariantCulture), FieldId.Sides, settings.Sides, 4f, 24f, 1f, 1f, 2f, v =>
        {
            settings = settings with { Sides = Math.Clamp((int)MathF.Round(v), 4, 24) };
            RecomputePreview();
        });

        if (settings.PathMode == PipePathMode.MandrelBent)
        {
            float bendMm = settings.BendRadiusMeters * 1000f;
            AddScrub("Bend rad (mm)", $"{bendMm:0}", FieldId.BendMm, bendMm, 0f, 400f, 10f, 2f, 50f, v =>
            {
                settings = settings with { BendRadiusMeters = Math.Clamp(MathF.Round(v), 0f, 400f) / 1000f };
                RecomputePreview();
            });
        }
        else if (settings.PathMode == PipePathMode.CatenarySag)
        {
            float sagMm = settings.SagMeters * 1000f;
            AddScrub("Catenary sag", $"{sagMm:0} mm", FieldId.SagMm, sagMm, 0f, 500f, 10f, 2f, 50f, v =>
            {
                settings = settings with { SagMeters = Math.Clamp(MathF.Round(v), 0f, 500f) / 1000f };
                RecomputePreview();
            });
        }
        else
        {
            AddScrub("Spline steps", settings.SpanSegments.ToString(CultureInfo.InvariantCulture), FieldId.SpanSegs, settings.SpanSegments, 2f, 16f, 1f, 1f, 2f, v =>
            {
                settings = settings with { SpanSegments = Math.Clamp((int)MathF.Round(v), 2, 16) };
                RecomputePreview();
            });
        }

        // Contextual profile parameters
        if (settings.Profile == PipeProfileKind.HollowExhaust || settings.StartEnd == PipeEndStyle.HollowBore || settings.EndEnd == PipeEndStyle.HollowBore)
        {
            float wallMm = settings.WallThicknessMeters * 1000f;
            AddScrub("Wall (mm)", $"{wallMm:0.#}", FieldId.WallMm, wallMm, 1f, 50f, 1f, 0.5f, 5f, v =>
            {
                settings = settings with { WallThicknessMeters = Math.Clamp(v, 1f, 50f) / 1000f };
                RecomputePreview();
            });
            float boreMm = settings.BoreDepthMeters * 1000f;
            AddScrub("Bore depth", $"{boreMm:0} mm", FieldId.BoreMm, boreMm, 10f, 400f, 10f, 2f, 50f, v =>
            {
                settings = settings with { BoreDepthMeters = Math.Clamp(MathF.Round(v), 10f, 400f) / 1000f };
                RecomputePreview();
            });
        }
        else if (settings.Profile is PipeProfileKind.CorrugatedHose or PipeProfileKind.FinnedPipe)
        {
            float pitchMm = settings.CorrugationPitchMeters * 1000f;
            AddScrub("Pitch (mm)", $"{pitchMm:0}", FieldId.PitchMm, pitchMm, 8f, 120f, 2f, 1f, 10f, v =>
            {
                settings = settings with { CorrugationPitchMeters = Math.Clamp(MathF.Round(v), 8f, 120f) / 1000f };
                RecomputePreview();
            });
        }
        else if (settings.Profile is PipeProfileKind.BoxDuct or PipeProfileKind.DProfileTrim or PipeProfileKind.ChannelAngleBar)
        {
            AddScrub("Aspect (W/H)", $"{settings.AspectRatio:0.00}", FieldId.Aspect, settings.AspectRatio, 0.25f, 4.0f, 0.1f, 0.05f, 0.5f, v =>
            {
                settings = settings with { AspectRatio = Math.Clamp(MathF.Round(v * 20f) / 20f, 0.25f, 4.0f) };
                RecomputePreview();
            });
        }

        AddScrub("Clamps", settings.ClampCount.ToString(CultureInfo.InvariantCulture), FieldId.Clamps, settings.ClampCount, 0f, 12f, 1f, 1f, 2f, v =>
        {
            settings = settings with { ClampCount = Math.Clamp((int)MathF.Round(v), 0, 12) };
            RecomputePreview();
        });

        AddFullBtn(settings.MirrorX ? "Mirror X:  ON" : "Mirror X:  OFF", settings.MirrorX, false, () =>
        {
            settings = settings with { MirrorX = !settings.MirrorX };
            RecomputePreview();
        });

        bool isClosed = branches.Count > 0 && branches[Math.Clamp(activeBranch, 0, branches.Count - 1)].Closed;
        AddThirdBtns(
            clickRouteMode ? "+ Route: ON" : "+ Click-Route", clickRouteMode, () => clickRouteMode = !clickRouteMode,
            "+ Branch", false, AddBranchFromSelected,
            isClosed ? "Open Loop" : "Close Loop", isClosed, ToggleCloseLoop);

        if (hasInfo) curY += 20f;

        float applyW = contentW * 0.62f;
        popButtons.Add(new PopHitBtn(new Rect(Pad, curY + 2f, applyW, FooterH), "Apply (Ctrl+Z)", false, true, () =>
        {
            if (DesignEditor.Instance is { } d) CommitApply(d);
        }));
        popButtons.Add(new PopHitBtn(new Rect(Pad + applyW + 6f, curY + 2f, contentW - applyW - 6f, FooterH), "Cancel", false, false, Cancel));

        float H = curY + FooterH + Pad;
        if (popupPos.x < 0f || popupPos.y < 0f)
            popupPos = new Vector2(Screen.width - W - 26f, MathF.Max(56f, (Screen.height - H) * 0.30f));
        popupPos.x = Math.Clamp(popupPos.x, 8f, MathF.Max(8f, Screen.width - W - 8f));
        popupPos.y = Math.Clamp(popupPos.y, 8f, MathF.Max(8f, Screen.height - H - 8f));

        popupBox = new Rect(popupPos.x, popupPos.y, W, H);
        headerRect = new Rect(popupBox.x, popupBox.y, W - 28f, HeaderH);
        closeRect = new Rect(popupBox.xMax - 26f, popupBox.y + 2f, 24f, 22f);

        static Rect Shift(Rect r, float ox, float oy) => new(r.x + ox, r.y + oy, r.width, r.height);
        for (int i = 0; i < popButtons.Count; i++)
            popButtons[i] = popButtons[i] with { Rect = Shift(popButtons[i].Rect, popupBox.x, popupBox.y) };
        for (int i = 0; i < popScrubs.Count; i++)
        {
            var s = popScrubs[i];
            popScrubs[i] = s with
            {
                Row = Shift(s.Row, popupBox.x, popupBox.y),
                Field = Shift(s.Field, popupBox.x, popupBox.y),
                Minus = Shift(s.Minus, popupBox.x, popupBox.y),
                Plus = Shift(s.Plus, popupBox.x, popupBox.y),
            };
        }
    }

    static void PollTypingKeys(Keyboard kb)
    {
        if (kb.escapeKey.wasPressedThisFrame) { typingField = FieldId.None; typingBuf.Clear(); return; }
        if (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame) { CommitTyping(); return; }
        ToolDragAssist.FeedKeyboardToBuffer(kb, typingBuf);
    }

    static void CommitTyping()
    {
        if (typingField == FieldId.None) return;
        var f = typingField;
        typingField = FieldId.None;
        var sc = popScrubs.FirstOrDefault(s => s.FieldId == f);
        if (sc != null && typingBuf.TryParse(sc.Min, sc.Max, out float v))
            sc.Setter(v);
        typingBuf.Clear();
    }

    // ---------- Pure EventType.Repaint Drawing ----------

    static void EnsureStyles()
    {
        titleStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 12, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft, normal = { textColor = SprocketGlTheme.Amber } };
        subStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 10, alignment = TextAnchor.MiddleLeft, normal = { textColor = SprocketGlTheme.Dim } };
        labelStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, alignment = TextAnchor.MiddleLeft, normal = { textColor = SprocketGlTheme.Ink } };
        valueStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, normal = { textColor = SprocketGlTheme.Ink } };
        btnStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, normal = { textColor = SprocketGlTheme.Ink } };
        noticeStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 10, alignment = TextAnchor.MiddleLeft, wordWrap = true, normal = { textColor = SprocketGlTheme.Error } };
        hudStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, normal = { textColor = SprocketGlTheme.Ink } };
    }

    internal static void Draw()
    {
        if (!active || Event.current?.type != EventType.Repaint) return;
        EnsureStyles();
        Vector2 mp = MouseGuiPos();

        // 1. Live 3D Amber Pipe Wireframe
        if (previewResult != null && previewVerts.Count > 0 && Camera.main is { } cam)
        {
            var tint = new Color(SprocketGlTheme.Amber.r, SprocketGlTheme.Amber.g, SprocketGlTheme.Amber.b, 0.85f);
            GeometryPreview.DrawWire(cam, previewVerts, previewResult.Faces, meshToWorld, tint, maxEdges: 24_000);
        }

        // 2. 2D GL Pass: 3D Handle Markers + Floating Studio Popup
        if (SprocketGlTheme.EnsureMaterial())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    DrawHandlesGl();
                    DrawTransformGizmoGl();
                    DrawPopupGl(mp);
                }
            }
            finally { GL.PopMatrix(); }
        }

        // 3. IMGUI Label Pass
        SprocketGlTheme.WithCleanGuiColor(() =>
        {
            DrawHandleLabels();
            DrawPopupLabels();
        });
    }

    static void DrawHandlesGl()
    {
        for (int i = 0; i < handles.Count; i++)
        {
            var h = handles[i];
            bool isHov = h.Kind == hoveredHandle.Kind && h.BranchIndex == hoveredHandle.BranchIndex
                      && h.Index == hoveredHandle.Index && h.IsEndTip == hoveredHandle.IsEndTip;
            bool isSel = h.Kind == HandleKind.Node && h.Index == selectedNode;
            if (h.Kind == HandleKind.Node)
            {
                float r = isSel || isHov ? 7f : 5.5f;
                var box = new Rect(h.ScreenGui.x - r, h.ScreenGui.y - r, r * 2f, r * 2f);
                SprocketGlTheme.DrawQuad(box, isSel || isHov ? SprocketGlTheme.Amber : SprocketGlTheme.Back);
                SprocketGlTheme.DrawRectOutline(box, SprocketGlTheme.Ink);
            }
            else if (h.Kind == HandleKind.Midpoint)
            {
                float r = isHov ? 5.5f : 4f;
                var box = new Rect(h.ScreenGui.x - r, h.ScreenGui.y - r, r * 2f, r * 2f);
                SprocketGlTheme.DrawQuad(box, isHov ? SprocketGlTheme.Amber : SprocketGlTheme.Raised);
                SprocketGlTheme.DrawRectOutline(box, SprocketGlTheme.Amber);
            }
            else
            {
                float r = isHov ? 7.5f : 6f;
                var box = new Rect(h.ScreenGui.x - r, h.ScreenGui.y - r, r * 2f, r * 2f);
                SprocketGlTheme.DrawQuad(box, isHov ? SprocketGlTheme.AmberFill : SprocketGlTheme.Back);
                SprocketGlTheme.DrawRectOutline(box, SprocketGlTheme.Amber);
            }
        }
    }

    static void DrawThickLine2D(Vector2 a, Vector2 b, float width, Color color)
    {
        Vector2 d = b - a;
        float len = d.magnitude;
        if (len < 0.5f) return;
        Vector2 n = new Vector2(-d.y, d.x) / len * (width * 0.5f);
        GL.Begin(GL.QUADS);
        GL.Color(color);
        GL.Vertex3(a.x - n.x, a.y - n.y, 0);
        GL.Vertex3(a.x + n.x, a.y + n.y, 0);
        GL.Vertex3(b.x + n.x, b.y + n.y, 0);
        GL.Vertex3(b.x - n.x, b.y - n.y, 0);
        GL.End();
    }

    static void DrawTransformGizmoGl()
    {
        if (!gizmoVisible) return;
        if (activeGizmoMode == GizmoMode.Rotate)
        {
            for (int a = 0; a < 3; a++)
            {
                int cnt = gizmoRingCounts[a];
                if (cnt < 2) continue;
                bool activeAxis = draggingGizmoAxis == a || (draggingGizmoAxis < 0 && hoveredGizmoAxis == a);
                Color col = activeAxis ? AxisHover : AxisColors[a];
                float w = activeAxis ? 3.0f : 2.0f;
                var pts = gizmoRingPts[a];
                for (int i = 0; i < cnt - 1; i++)
                    DrawThickLine2D(pts[i], pts[i + 1], w, col);
            }
            return;
        }

        // Move (arrows) or Scale (square cube caps)
        for (int a = 0; a < 3; a++)
        {
            if (!gizmoAxisValid[a]) continue;
            bool activeAxis = draggingGizmoAxis == a || (draggingGizmoAxis < 0 && hoveredGizmoAxis == a);
            Color col = activeAxis ? AxisHover : AxisColors[a];
            float w = activeAxis ? 3.2f : 2.2f;
            Vector2 tip = gizmoTipsGui[a];
            Vector2 dir = (tip - gizmoOriginGui).normalized;
            Vector2 start = gizmoOriginGui + dir * 9f;
            DrawThickLine2D(start, tip, w, col);

            if (activeGizmoMode == GizmoMode.Move)
            {
                Vector2 perp = new(-dir.y, dir.x);
                Vector2 tipEnd = tip + dir * 9f;
                Vector2 baseL = tip - dir * 2f + perp * 4.8f;
                Vector2 baseR = tip - dir * 2f - perp * 4.8f;
                GL.Begin(GL.TRIANGLES);
                GL.Color(col);
                GL.Vertex3(tipEnd.x, tipEnd.y, 0);
                GL.Vertex3(baseL.x, baseL.y, 0);
                GL.Vertex3(baseR.x, baseR.y, 0);
                GL.End();
            }
            else // Scale square cap
            {
                float half = activeAxis ? 5.2f : 4.2f;
                var cap = new Rect(tip.x - half, tip.y - half, half * 2f, half * 2f);
                SprocketGlTheme.DrawQuad(cap, col);
                SprocketGlTheme.DrawRectOutline(cap, SprocketGlTheme.Back);
            }
        }
    }

    static void DrawHandleLabels()
    {
        for (int i = 0; i < handles.Count; i++)
        {
            var h = handles[i];
            if (h.Kind == HandleKind.TipExtend)
                GUI.Label(new Rect(h.ScreenGui.x - 8f, h.ScreenGui.y - 8f, 16f, 16f), "+", hudStyle!);
            else if (h.Kind == HandleKind.Node && h.Index == selectedNode && h.Index < nodes.Count && MathF.Abs(nodes[h.Index].RadiusScale - 1f) > 0.01f)
                GUI.Label(new Rect(h.ScreenGui.x + 10f, h.ScreenGui.y - 10f, 52f, 18f), $"{nodes[h.Index].RadiusScale:0.0}×", hudStyle!);
        }

        if (gizmoVisible && activeGizmoMode != GizmoMode.Rotate)
        {
            for (int a = 0; a < 3; a++)
            {
                if (!gizmoAxisValid[a]) continue;
                Vector2 dir = (gizmoTipsGui[a] - gizmoOriginGui).normalized;
                Vector2 lblPos = gizmoTipsGui[a] + dir * 14f;
                GUI.Label(new Rect(lblPos.x - 8f, lblPos.y - 9f, 16f, 18f), AxisNames[a], hudStyle!);
            }
        }

        if (draggingGizmoAxis >= 0 && !string.IsNullOrEmpty(gizmoHudText))
        {
            var mp = MouseGuiPos();
            GUI.Label(new Rect(mp.x + 14f, mp.y - 12f, 170f, 20f), gizmoHudText, titleStyle!);
        }
        else if (draggingHandle && dragLock != DragAxisLock.Free)
        {
            var mp = MouseGuiPos();
            string lockTag = dragLock switch
            {
                DragAxisLock.X => "LOCK X",
                DragAxisLock.Y => "LOCK Y",
                DragAxisLock.Z => "LOCK Z",
                DragAxisLock.Normal => "LOCK NORMAL",
                DragAxisLock.Surface => "SURFACE GLIDE",
                _ => "",
            };
            GUI.Label(new Rect(mp.x + 14f, mp.y - 10f, 110f, 20f), lockTag, titleStyle!);
        }
    }

    static void DrawPopupGl(Vector2 mp)
    {
        SprocketGlTheme.DrawQuad(popupBox, SprocketGlTheme.Back);
        SprocketGlTheme.DrawQuad(new Rect(popupBox.x, popupBox.y, popupBox.width, 26f), SprocketGlTheme.Raised);
        SprocketGlTheme.DrawRectOutline(popupBox, SprocketGlTheme.Edge);
        SprocketGlTheme.DrawCornerBrackets(popupBox, SprocketGlTheme.Amber, 8f);

        bool closeHov = closeRect.Contains(mp);
        SprocketGlTheme.DrawQuad(closeRect, closeHov ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
        SprocketGlTheme.DrawRectOutline(closeRect, closeHov ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);

        for (int i = 0; i < popButtons.Count; i++)
        {
            var b = popButtons[i];
            bool hov = b.Rect.Contains(mp);
            Color fill = b.Accent
                ? (hov ? new Color(SprocketGlTheme.Amber.r, SprocketGlTheme.Amber.g, SprocketGlTheme.Amber.b, 0.55f) : SprocketGlTheme.AmberFill)
                : b.Active ? SprocketGlTheme.AmberFill : (hov ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
            SprocketGlTheme.DrawQuad(b.Rect, fill);
            SprocketGlTheme.DrawRectOutline(b.Rect, (b.Accent || b.Active || hov) ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);
        }

        for (int i = 0; i < popScrubs.Count; i++)
        {
            var s = popScrubs[i];
            SprocketGlTheme.DrawScrubber(
                s.Field, s.Norm,
                hovered: s.Field.Contains(mp),
                scrubbing: scrubbingField == s.FieldId,
                typing: typingField == s.FieldId,
                minusHover: s.Minus.Contains(mp),
                plusHover: s.Plus.Contains(mp));
        }
    }

    static void DrawPopupLabels()
    {
        const float Pad = 10f;
        GUI.Label(new Rect(popupBox.x + Pad, popupBox.y + 3f, popupBox.width - 44f, 20f), "PIPE STUDIO 2.0", titleStyle!);
        GUI.Label(closeRect, "×", btnStyle!);

        string modeTag = activeGizmoMode switch
        {
            GizmoMode.Scale => "Scale",
            GizmoMode.Rotate => "Rotate",
            _ => "Move",
        };
        string sub = previewResult != null
            ? $"{modeTag} · {previewResult.Summary}"
            : $"{modeTag} · Drag X/Y/Z gizmo or ● nodes · Shift+Click armour";
        GUI.Label(new Rect(popupBox.x + Pad, popupBox.y + 27f, popupBox.width - Pad * 2f, 18f), sub, subStyle!);

        for (int i = 0; i < popButtons.Count; i++)
            GUI.Label(popButtons[i].Rect, popButtons[i].Label, btnStyle!);

        for (int i = 0; i < popScrubs.Count; i++)
        {
            var s = popScrubs[i];
            GUI.Label(new Rect(s.Row.x, s.Row.y, 114f, s.Row.height), s.Label, labelStyle!);
            GUI.Label(s.Minus, "−", btnStyle!);
            GUI.Label(s.Plus, "+", btnStyle!);
            string txt = typingField == s.FieldId ? typingBuf.Text + "|" : s.ValueText;
            GUI.Label(new Rect(s.Field.x + 22f, s.Field.y, s.Field.width - 44f, s.Field.height), txt, valueStyle!);
        }

        string note = !string.IsNullOrEmpty(errorNote) ? errorNote : infoNote;
        if (!string.IsNullOrEmpty(note))
        {
            noticeStyle!.normal.textColor = !string.IsNullOrEmpty(errorNote) ? SprocketGlTheme.Error : SprocketGlTheme.Dim;
            GUI.Label(new Rect(popupBox.x + Pad, popupBox.yMax - 56f, popupBox.width - Pad * 2f, 18f), note, noticeStyle);
        }
    }
}
