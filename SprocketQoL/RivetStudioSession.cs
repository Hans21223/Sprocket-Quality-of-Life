using System.Globalization;
using Sprocket.MeshEditing;
using Sprocket.PlateMesh;
using Sprocket.PlateMesh.Rivets;
using Sprocket.Vehicles.PlateStructures;
using Sprocket.Vehicles.PlateStructures.Design;
using UnityEngine;
using UnityEngine.InputSystem;
using N3 = System.Numerics.Vector3;

namespace SprocketQoL;

/// Floating `RIVET STUDIO 2.0` window & 3D Viewport Stamp for procedural tank riveting:
/// - Works directly in Points / Edges / Faces / Rivets mode via `EditMesh.layers` (`RivetMeshLayer`).
/// - Tab 0 (`Plate / Seam`): Face perimeter inset (Single / Double / Zig-Zag / Corners + Narrow-Strip spine) & Edge dual-side seam rivets.
/// - Tab 1 (`Bolt Ring`): 1-click auto-fitted Hole Collar + interactive 3D Hover-and-Click Ring Stamp (`Scroll` radius, `Shift+Scroll` count).
/// - Tab 2 (`Profile / Manage`): Safe IL2CPP Profile `1..8` live editor + Restyle / Bake Auto->Manual / Clear Selected Faces.
/// Pure `SprocketGlTheme` GL + `GUI.Label` (`EventType.Repaint`-only in `Draw()`, ALL input strictly in `Tick()`).
internal static class RivetStudioSession
{
    enum TabKind { PlateSeam = 0, BoltRing = 1, ProfileManage = 2 }

    enum FieldId
    {
        None = 0,
        Profile = 1,
        InsetMm = 2,
        CreaseDeg = 3,
        RowGapMm = 4,
        RingRadiusMm = 5,
        RingCount = 6,
        RingStartDeg = 7,
        ProfModel = 8,
        ProfDiameterMm = 9,
        ProfHeightMm = 10,
        ProfSpacingMm = 11,
        ProfPaddingMm = 12,
    }

    sealed record HitBtn(Rect Rect, string Label, bool Active, bool Accent, Action OnClick);
    sealed record HitScrub(
        Rect Row, Rect Field, Rect Minus, Rect Plus,
        string Label, string ValueText, FieldId Id, float Norm,
        float Current, float Min, float Max, float NormalStep, float FineStep, float CoarseStep,
        Action<float> Setter, Action? OnCommit = null);

    static readonly string[] TabNames = { "Plate / Seam", "Bolt Ring", "Profile / Manage" };
    static readonly string[] RowStyleNames = { "Single Row", "Double Parallel", "Double Zig-Zag", "Corners Only" };
    static readonly string[] EdgeSideNames = { "Both Sides", "Side A", "Side B" };

    // Session state
    static bool active;
    static PlateStructureEditor? editorRef;
    static int sessionId = -1;
    static IntPtr meshPtr;
    static Matrix4x4 meshToWorld = Matrix4x4.identity;
    static Matrix4x4 worldToMesh = Matrix4x4.identity;
    static TabKind activeTab = TabKind.PlateSeam;

    // Shared / Tab 0 (Plate / Seam) settings
    static int profileIdx; // 0..7 (displayed as 1..8)
    static RivetBuilderMath.RivetRowStyle rowStyle = RivetBuilderMath.RivetRowStyle.SingleRow;
    static RivetBuilderMath.EdgeOffsetSide edgeSide = RivetBuilderMath.EdgeOffsetSide.Both;
    static float insetMm = 25f;
    static float creaseDeg = 15f;
    static float rowGapMm = 30f;
    static bool mirrorX = true;

    // Tab 1 (Bolt Ring) settings & auto-fit / hover stamp state
    static float ringRadiusMm = 120f;
    static int ringCount = 12;
    static float ringStartDeg;
    static bool ringConnectedLoop;
    static bool hasFittedHole;
    static N3 fittedCenter, fittedNormal;
    static bool hoverStampValid;
    static N3 hoverCenter, hoverNormal;

    // Tab 2 (Profile / Manage) working values + undo baseline
    static int profModel;
    static float profDiameterMm = 18f;
    static float profHeightMm = 8f;
    static float profSpacingMm = 50f;
    static float profPaddingMm = 10f;
    static RivetMap? profEditBeforeMap;

    // Cached preview plan
    static RivetBuilderMath.RivetPlan? previewPlan;
    static bool usingEdgesMode;
    static string statusNote = "";
    static int lastSelHash = -1;

    // Popup layout & interaction state
    static Vector2 popupPos = new(-1f, -1f);
    static Rect popupBox, headerRect, closeRect;
    static readonly List<HitBtn> hitBtns = new();
    static readonly List<HitScrub> hitScrubs = new();
    static bool draggingHeader;
    static Vector2 headerDragOffset;
    static FieldId scrubbingField = FieldId.None;
    static float scrubStartX, scrubStartVal;
    static bool scrubMoved;
    static FieldId typingField = FieldId.None;
    static readonly ToolPopupMath.InlineNumberBuffer typingBuf = new();

    static GUIStyle? titleStyle, subStyle, labelStyle, valueStyle, btnStyle, noticeStyle;

    internal static bool Active => active;
    internal static bool PointerOver { get; private set; }
    internal static bool ConsumesViewportClick =>
        Active && activeTab == TabKind.BoltRing && hoverStampValid && !PointerOver && !Ui.PointerOverGameUi();
    internal static bool BlocksHotkeys => Active && typingField != FieldId.None;

    // ---------- Public Entry Points ----------

    internal static void Open(PlateStructureEditor? e = null)
    {
        var designer = DesignEditor.Instance;
        e ??= Hotkeys.Current;
        if (designer == null || !designer.IsReady || e?.meshEditor?.Mesh?.EditMesh is not { } mesh)
        {
            designer?.Say("Rivet Studio 2.0: enter a hull, turret, or add-on structure first.", 4);
            return;
        }

        Close();
        active = true;
        editorRef = e;
        sessionId = designer.Session;
        meshPtr = mesh.Pointer;
        mirrorX = e.meshEditor.Symmetry;
        statusNote = "";
        lastSelHash = -1;

        var layer = GetOrCreateRivetLayer(mesh);
        if (RivetAssist.ActiveRivetEditor() is { } re && re.activeProfile != null)
            profileIdx = Math.Clamp((int)MathF.Round(re.activeProfile.Value), 0, 7);
        if (layer?.Map != null)
            SyncProfileFieldsFromMap(layer.Map, profileIdx);

        UpdateFrame();

        // Check if selected edges form a closed hole loop for 1-click Bolt Ring auto-fit
        var view = new MeshTools.View(mesh);
        var facePolys = ReadFacePolys(mesh);
        hasFittedHole = false;
        if (view.SelectedEdges.Count >= 3)
        {
            var edgePos = view.SelectedEdges
                .Where(ed => ed.A >= 0 && ed.A < view.Pos.Count && ed.B >= 0 && ed.B < view.Pos.Count)
                .Select(ed => (view.Pos[ed.A], view.Pos[ed.B]))
                .ToList();
            if (RivetBuilderMath.TryFitHoleRing(edgePos, facePolys, out var c, out var n, out float holeR))
            {
                hasFittedHole = true;
                fittedCenter = c;
                fittedNormal = n;
                ringRadiusMm = Math.Clamp(MathF.Round((holeR * 1000f + insetMm) / 5f) * 5f, 15f, 2000f);
                statusNote = $"Auto-fitted hole collar (R {ringRadiusMm:0} mm)";
            }
        }

        RebuildPreview();
    }

    internal static void Close()
    {
        active = false;
        editorRef = null;
        meshPtr = IntPtr.Zero;
        previewPlan = null;
        hasFittedHole = false;
        hoverStampValid = false;
        profEditBeforeMap = null;
        draggingHeader = false;
        scrubbingField = FieldId.None;
        typingField = FieldId.None;
        typingBuf.Clear();
        hitBtns.Clear();
        hitScrubs.Clear();
        statusNote = "";
        PointerOver = false;
    }

    internal static void LeftEditor() => Close();

    // ---------- Direct RivetMeshLayer & Safe IL2CPP Profile Helpers ----------

    static RivetMeshLayer? GetOrCreateRivetLayer(EditMesh mesh)
    {
        var layers = mesh.layers;
        if (layers != null)
        {
            for (int i = 0; i < layers.Count; i++)
                if (layers[i]?.TryCast<RivetMeshLayer>() is { } existing)
                    return existing;
            var created = new RivetMeshLayer(mesh);
            layers.Add(created);
            return created;
        }
        return null;
    }

    static void EnsureProfileCount(RivetMap map, int idx)
    {
        int want = Math.Clamp(idx + 1, 1, 8);
        if (map.profiles == null || map.profiles.Length < want)
            map.SetProfileCount(want);
    }

    static void SyncProfileFieldsFromMap(RivetMap map, int idx)
    {
        try
        {
            var p = map.GetProfile((byte)Math.Clamp(idx, 0, 7));
            profModel = Math.Clamp((int)p.model, 0, 7);
            profDiameterMm = float.IsFinite(p.diameter) && p.diameter > 0.001f ? MathF.Round(p.diameter * 1000f) : 18f;
            profHeightMm = float.IsFinite(p.height) && p.height > 0.0005f ? MathF.Round(p.height * 1000f) : 8f;
            profSpacingMm = float.IsFinite(p.spacing) && p.spacing > 0.002f ? MathF.Round(p.spacing * 1000f) : 50f;
            profPaddingMm = float.IsFinite(p.padding) && p.padding >= 0f ? MathF.Round(p.padding * 1000f) : 10f;
        }
        catch { }
    }

    static void ApplyProfileLive(bool recordUndo)
    {
        if (editorRef?.meshEditor?.Mesh?.EditMesh is not { } mesh) return;
        var structure = editorRef.Component?.TryCast<PlateStructure>();
        var layer = GetOrCreateRivetLayer(mesh);
        if (layer?.Map == null || structure == null) return;

        var map = layer.Map;
        var before = profEditBeforeMap ?? new RivetMap(map);
        EnsureProfileCount(map, profileIdx);
        var arr = map.profiles;
        if (arr == null || profileIdx >= arr.Length) return;

        var p = arr[profileIdx];
        p.model = (byte)Math.Clamp(profModel, 0, 7);
        p.diameter = Math.Clamp(profDiameterMm, 3f, 120f) / 1000f;
        p.height = Math.Clamp(profHeightMm, 1f, 80f) / 1000f;
        p.spacing = Math.Clamp(profSpacingMm, 5f, 500f) / 1000f;
        p.padding = Math.Clamp(profPaddingMm, 0f, 200f) / 1000f;
        arr[profileIdx] = p;
        map.Modified = true;

        if (recordUndo && DesignEditor.Instance is { } designer)
        {
            var after = new RivetMap(map);
            profEditBeforeMap = null;
            designer.Undoable(
                $"Edit Rivet Profile #{profileIdx + 1}",
                apply: () => ApplyMapSnapshot(layer, structure, after),
                undo: () => ApplyMapSnapshot(layer, structure, before));
        }
        else
        {
            layer.MarkModified();
            structure.RequestMeshRefresh();
            if (RivetAssist.ActiveRivetEditor() is { } re) re.RequiresRedraw = true;
        }
        RebuildPreview();
    }

    static void ApplyMapSnapshot(RivetMeshLayer layer, PlateStructure structure, RivetMap snap)
    {
        layer.Map = new RivetMap(snap);
        layer.Map.Modified = true;
        layer.MarkModified();
        structure.RequestMeshRefresh();
        if (RivetAssist.ActiveRivetEditor() is { } re) re.RequiresRedraw = true;
    }

    // ---------- Mesh Reading & Preview ----------

    static void UpdateFrame()
    {
        if (editorRef != null && MeshSelection.TryMeshFrame(editorRef, out var f))
        {
            meshToWorld = f;
            worldToMesh = f.inverse;
        }
    }

    internal static List<RivetBuilderMath.FacePoly> ReadFacePolys(EditMesh mesh)
    {
        int fc = mesh.faces.Count;
        var list = new List<RivetBuilderMath.FacePoly>(fc);
        for (int i = 0; i < fc; i++)
        {
            var f = mesh.faces[i];
            if (f == null || f.HasFlag(ElementFlags.Delete))
            {
                list.Add(new RivetBuilderMath.FacePoly(i, N3.UnitY, Array.Empty<N3>()));
                continue;
            }
            var corners = HoleQuality.Corners(f);
            var n = new N3(f.normal.x, f.normal.y, f.normal.z);
            if (n.LengthSquared() < 1e-10f && corners.Length >= 3)
                n = HoleRing.Normal(corners);
            n = n.LengthSquared() > 1e-10f ? N3.Normalize(n) : N3.UnitY;
            list.Add(new RivetBuilderMath.FacePoly(i, n, corners));
        }
        return list;
    }

    static Dictionary<int, List<N3>> ReadExistingFaceRivets(RivetMap? map)
    {
        var dict = new Dictionary<int, List<N3>>();
        var nodes = map?.nodes;
        if (map == null || nodes == null) return dict;
        for (int i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            if (n == null || (n.flags & RivetFlags.Delete) != 0 || n.face == null) continue;
            int fi = n.face.index;
            var p = map.GetNodePosition(i);
            (dict.TryGetValue(fi, out var list) ? list : dict[fi] = new()).Add(new N3(p.x, p.y, p.z));
        }
        return dict;
    }

    static void RebuildPreview()
    {
        previewPlan = null;
        if (editorRef?.meshEditor?.Mesh?.EditMesh is not { } mesh) return;
        var layer = GetOrCreateRivetLayer(mesh);
        var map = layer?.Map;
        var existing = ReadExistingFaceRivets(map);
        var allFaces = ReadFacePolys(mesh);

        float spacingM = Math.Clamp(profSpacingMm, 5f, 500f) / 1000f;
        float paddingM = Math.Clamp(profPaddingMm, 0f, 200f) / 1000f;
        float diamM = Math.Clamp(profDiameterMm, 3f, 120f) / 1000f;
        byte prof = (byte)Math.Clamp(profileIdx, 0, 7);

        if (activeTab == TabKind.PlateSeam)
        {
            var view = new MeshTools.View(mesh);
            if (view.SelectedFaces.Count > 0)
            {
                usingEdgesMode = false;
                previewPlan = RivetBuilderMath.BuildFacePerimeterRivets(
                    allFaces, view.SelectedFaces,
                    insetMm / 1000f, spacingM, paddingM, diamM,
                    prof, rowStyle, creaseDeg, rowGapMm / 1000f,
                    mirrorX, existing);
            }
            else if (view.SelectedEdges.Count > 0)
            {
                usingEdgesMode = true;
                var edgePos = view.SelectedEdges
                    .Where(ed => ed.A >= 0 && ed.A < view.Pos.Count && ed.B >= 0 && ed.B < view.Pos.Count)
                    .Select(ed => (view.Pos[ed.A], view.Pos[ed.B]))
                    .ToList();
                previewPlan = RivetBuilderMath.BuildEdgeSeamRivets(
                    allFaces, edgePos,
                    insetMm / 1000f, spacingM, paddingM, diamM,
                    prof, edgeSide, rowStyle, rowGapMm / 1000f,
                    mirrorX, existing);
            }
            else
            {
                usingEdgesMode = false;
            }
        }
        else if (activeTab == TabKind.BoltRing)
        {
            if (hoverStampValid)
            {
                previewPlan = RivetBuilderMath.BuildBoltRing(
                    allFaces, hoverCenter, hoverNormal,
                    ringRadiusMm / 1000f, ringCount, ringStartDeg,
                    prof, diamM, ringConnectedLoop, mirrorX, existing);
            }
            else if (hasFittedHole)
            {
                previewPlan = RivetBuilderMath.BuildBoltRing(
                    allFaces, fittedCenter, fittedNormal,
                    ringRadiusMm / 1000f, ringCount, ringStartDeg,
                    prof, diamM, ringConnectedLoop, mirrorX, existing);
            }
        }
    }

    static void CommitPlan(RivetBuilderMath.RivetPlan? plan, string label)
    {
        if (plan == null || (plan.Lines.Count == 0 && plan.Points.Count == 0))
        {
            statusNote = "Nothing to place — select faces/edges or hover a face.";
            return;
        }
        if (editorRef?.meshEditor?.Mesh?.EditMesh is not { } mesh) return;
        var structure = editorRef.Component?.TryCast<PlateStructure>();
        var layer = GetOrCreateRivetLayer(mesh);
        var designer = DesignEditor.Instance;
        if (layer?.Map == null || structure == null || designer == null) return;

        var before = new RivetMap(layer.Map);
        var after = new RivetMap(layer.Map);
        EnsureProfileCount(after, profileIdx);

        int added = 0;
        for (int i = 0; i < plan.Lines.Count; i++)
        {
            var ln = plan.Lines[i];
            if (ln.FaceIndex < 0 || ln.FaceIndex >= mesh.faces.Count) continue;
            int a = after.Add(new Vector3(ln.Start.X, ln.Start.Y, ln.Start.Z), ln.FaceIndex, false, ln.Profile);
            int b = after.Add(new Vector3(ln.End.X, ln.End.Y, ln.End.Z), ln.FaceIndex, false, ln.Profile);
            if (a >= 0 && b >= 0 && a != b) { after.Connect(a, b); added++; }
        }
        for (int i = 0; i < plan.Points.Count; i++)
        {
            var pt = plan.Points[i];
            if (pt.FaceIndex < 0 || pt.FaceIndex >= mesh.faces.Count) continue;
            if (after.Add(new Vector3(pt.Position.X, pt.Position.Y, pt.Position.Z), pt.FaceIndex, false, pt.Profile) >= 0)
                added++;
        }
        if (added == 0) { statusNote = "No valid face anchors for rivets."; return; }
        after.Reindex();
        after.Modified = true;

        bool ok = designer.Undoable(
            label,
            apply: () => ApplyMapSnapshot(layer, structure, after),
            undo: () => ApplyMapSnapshot(layer, structure, before));
        if (ok)
        {
            statusNote = $"Applied {plan.Summary}. Ctrl+Z undoes.";
            designer.Say($"Rivet Studio: {plan.Summary}. Ctrl+Z undoes.", 4);
            RebuildPreview();
        }
    }

    static HashSet<int> TargetFacesForBatch(EditMesh mesh)
    {
        var view = new MeshTools.View(mesh);
        var faces = new HashSet<int>(view.SelectedFaces);
        if (mirrorX && faces.Count > 0)
        {
            var polys = ReadFacePolys(mesh);
            var centroids = polys.Select(p => RivetBuilderMath.Centroid(p.Corners)).ToList();
            foreach (int fi in view.SelectedFaces)
            {
                if (fi < 0 || fi >= centroids.Count) continue;
                int mf = RivetMirrorMath.FindMirrorFaceWithFallback(fi, RivetMirrorMath.MirrorX(centroids[fi]), centroids, polys);
                if (mf >= 0) faces.Add(mf);
            }
        }
        return faces;
    }

    static void RestyleSelectedFaces()
    {
        if (editorRef?.meshEditor?.Mesh?.EditMesh is not { } mesh) return;
        var structure = editorRef.Component?.TryCast<PlateStructure>();
        var layer = GetOrCreateRivetLayer(mesh);
        var designer = DesignEditor.Instance;
        if (layer?.Map?.nodes == null || structure == null || designer == null) return;

        var targetFaces = TargetFacesForBatch(mesh);
        var before = new RivetMap(layer.Map);
        var after = new RivetMap(layer.Map);
        EnsureProfileCount(after, profileIdx);
        byte prof = (byte)Math.Clamp(profileIdx, 0, 7);

        int changed = 0;
        for (int i = 0; i < after.nodes.Count; i++)
        {
            var n = after.nodes[i];
            if (n == null || (n.flags & RivetFlags.Delete) != 0) continue;
            if (targetFaces.Count > 0 && (n.face == null || !targetFaces.Contains(n.face.index))) continue;
            n.profile = prof;
            changed++;
        }
        if (changed == 0) { statusNote = "No rivets found on selected faces."; return; }
        after.Modified = true;

        designer.Undoable(
            $"Restyle {changed} rivets -> Profile #{profileIdx + 1}",
            apply: () => ApplyMapSnapshot(layer, structure, after),
            undo: () => ApplyMapSnapshot(layer, structure, before));
        statusNote = $"Restyled {changed} rivets to Profile #{profileIdx + 1}.";
    }

    static void BakeAutoToManual()
    {
        if (editorRef?.meshEditor?.Mesh?.EditMesh is not { } mesh) return;
        var structure = editorRef.Component?.TryCast<PlateStructure>();
        var layer = GetOrCreateRivetLayer(mesh);
        var designer = DesignEditor.Instance;
        if (layer?.Map?.nodes == null || structure == null || designer == null) return;

        var targetFaces = TargetFacesForBatch(mesh);
        var before = new RivetMap(layer.Map);
        var after = new RivetMap(layer.Map);

        int baked = 0;
        for (int i = 0; i < after.nodes.Count; i++)
        {
            var n = after.nodes[i];
            if (n == null || (n.flags & RivetFlags.Delete) != 0 || (n.flags & RivetFlags.Auto) == 0) continue;
            if (targetFaces.Count > 0 && (n.face == null || !targetFaces.Contains(n.face.index))) continue;
            n.flags &= ~RivetFlags.Auto;
            baked++;
        }
        if (baked == 0) { statusNote = "No auto-generated rivets to bake."; return; }
        after.Modified = true;

        designer.Undoable(
            $"Bake {baked} auto rivets to manual",
            apply: () => ApplyMapSnapshot(layer, structure, after),
            undo: () => ApplyMapSnapshot(layer, structure, before));
        statusNote = $"Baked {baked} auto rivets to manual.";
    }

    static void ClearSelectedFaces()
    {
        if (editorRef?.meshEditor?.Mesh?.EditMesh is not { } mesh) return;
        var structure = editorRef.Component?.TryCast<PlateStructure>();
        var layer = GetOrCreateRivetLayer(mesh);
        var designer = DesignEditor.Instance;
        if (layer?.Map?.nodes == null || structure == null || designer == null) return;

        var targetFaces = TargetFacesForBatch(mesh);
        if (targetFaces.Count == 0) { statusNote = "Select at least 1 face first to clear."; return; }

        var before = new RivetMap(layer.Map);
        var after = new RivetMap(layer.Map);
        int removed = 0;
        for (int i = 0; i < after.nodes.Count; i++)
        {
            var n = after.nodes[i];
            if (n == null || (n.flags & RivetFlags.Delete) != 0 || n.face == null) continue;
            if (!targetFaces.Contains(n.face.index)) continue;
            after.MarkForDelete(n);
            removed++;
        }
        if (removed == 0) { statusNote = "No rivets on selected faces."; return; }
        after.DeleteMarked();
        after.ClearActiveNode();
        after.Reindex();
        after.Modified = true;

        designer.Undoable(
            $"Clear {removed} rivets on selected faces",
            apply: () => ApplyMapSnapshot(layer, structure, after),
            undo: () => ApplyMapSnapshot(layer, structure, before));
        statusNote = $"Cleared {removed} rivets on selected faces.";
        RebuildPreview();
    }

    // ---------- Tick(): ALL Input, Raycasting & Layout ----------

    static Vector2 MouseGuiPos()
    {
        if (Mouse.current is not { } m) return new Vector2(-1000f, -1000f);
        var p = m.position.ReadValue();
        return new Vector2(p.x, Screen.height - p.y);
    }

    internal static void Tick()
    {
        PointerOver = false;
        hoverStampValid = false;
        if (!active) return;

        var designer = DesignEditor.Instance;
        var curEdit = Hotkeys.Current;
        var mesh = curEdit?.meshEditor?.Mesh?.EditMesh;
        if (designer == null || !designer.IsReady || designer.Session != sessionId || curEdit == null || mesh == null || mesh.Pointer != meshPtr)
        {
            Close();
            return;
        }
        editorRef = curEdit;
        UpdateFrame();

        // Refresh preview automatically if user changes face/edge selection while Plate/Seam tab is open
        int selHash = HashCode.Combine(mesh.selectedFaceCount, mesh.selectedEdgeCount, MeshSelection.SelectionStamp);
        if (selHash != lastSelHash)
        {
            lastSelHash = selHash;
            RebuildPreview();
        }

        BuildPopupLayout();

        var kb = Keyboard.current;
        var mouse = Mouse.current;
        Vector2 mp = MouseGuiPos();

        if (typingField != FieldId.None && kb != null)
        {
            PointerOver = true;
            InputShield.Claim();
            if (kb.escapeKey.wasPressedThisFrame) { typingField = FieldId.None; typingBuf.Clear(); return; }
            if (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame) { CommitTyping(); return; }
            ToolDragAssist.FeedKeyboardToBuffer(kb, typingBuf);
            return;
        }

        if (kb?.escapeKey.wasPressedThisFrame == true) { Close(); return; }

        bool overPop = popupBox.Contains(mp) || draggingHeader || scrubbingField != FieldId.None;
        if (overPop)
        {
            PointerOver = true;
            InputShield.Claim();
        }

        if (mouse != null && HandlePopupInput(mouse, kb, mp))
            return;

        // Tab 1 (Bolt Ring): Interactive 3D Hover-and-Click Ring Stamp on any armour face!
        if (activeTab == TabKind.BoltRing && mouse != null && !overPop && !Ui.PointerOverGameUi() && Camera.main is { } cam)
        {
            var ray = cam.ScreenPointToRay(mouse.position.ReadValue());
            Vector3 localO = worldToMesh.MultiplyPoint3x4(ray.origin);
            Vector3 localV = worldToMesh.MultiplyVector(ray.direction);
            float mag = localV.magnitude;
            if (float.IsFinite(mag) && mag > 1e-6f
                && MeshSampling.RaycastFaces(mesh, localO, localV / mag, 500f, out MeshSampling.ElementHit hit, FaceMode.Both)
                && hit.index >= 0 && hit.index < mesh.faces.Count)
            {
                Vector3 hitLocal = localO + (localV / mag) * hit.distance;
                var f = mesh.faces[hit.index];
                var n = new N3(f.normal.x, f.normal.y, f.normal.z);
                if (n.LengthSquared() < 1e-10f) n = HoleRing.Normal(HoleQuality.Corners(f));
                hoverCenter = new N3(hitLocal.x, hitLocal.y, hitLocal.z);
                hoverNormal = n.LengthSquared() > 1e-10f ? N3.Normalize(n) : N3.UnitY;
                hoverStampValid = true;
                RebuildPreview();

                // Scroll adjusts radius ±5 mm; Shift+Scroll adjusts bolt count 3..48
                float sy = mouse.scroll.ReadValue().y;
                if (MathF.Abs(sy) > 0.01f)
                {
                    InputShield.Claim();
                    int dir = sy > 0f ? 1 : -1;
                    if (kb?.shiftKey.isPressed == true)
                        ringCount = Math.Clamp(ringCount + dir, 3, 48);
                    else
                        ringRadiusMm = Math.Clamp(ringRadiusMm + dir * 5f, 15f, 2000f);
                    RebuildPreview();
                }

                if (mouse.leftButton.wasPressedThisFrame)
                {
                    InputShield.Claim();
                    CommitPlan(previewPlan, $"Stamp {ringCount}-bolt ring");
                }
            }
        }
    }

    static bool HandlePopupInput(Mouse mouse, Keyboard? kb, Vector2 mp)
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
            int idx = hitScrubs.FindIndex(s => s.Id == scrubbingField);
            if (idx < 0 || !mouse.leftButton.isPressed)
            {
                var finished = scrubbingField;
                scrubbingField = FieldId.None;
                if (!scrubMoved && idx >= 0)
                {
                    typingField = finished;
                    typingBuf.Set(hitScrubs[idx].Current.ToString("0.##", CultureInfo.InvariantCulture));
                }
                else if (idx >= 0)
                {
                    hitScrubs[idx].OnCommit?.Invoke();
                }
                return true;
            }
            var sc = hitScrubs[idx];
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
            if (closeRect.Contains(mp)) { Close(); return true; }
            if (headerRect.Contains(mp))
            {
                draggingHeader = true;
                headerDragOffset = mp - new Vector2(popupBox.x, popupBox.y);
                return true;
            }
            for (int i = 0; i < hitBtns.Count; i++)
            {
                if (hitBtns[i].Rect.Contains(mp))
                {
                    hitBtns[i].OnClick();
                    return true;
                }
            }
            for (int i = 0; i < hitScrubs.Count; i++)
            {
                var sc = hitScrubs[i];
                if (!sc.Field.Contains(mp)) continue;
                if (sc.Minus.Contains(mp))
                {
                    CaptureProfileBeforeIfNeeded(sc.Id);
                    sc.Setter(ToolPopupMath.StepFloat(sc.Current, sc.NormalStep, sc.FineStep, sc.CoarseStep, shift, ctrl, -1, sc.Min, sc.Max));
                    sc.OnCommit?.Invoke();
                }
                else if (sc.Plus.Contains(mp))
                {
                    CaptureProfileBeforeIfNeeded(sc.Id);
                    sc.Setter(ToolPopupMath.StepFloat(sc.Current, sc.NormalStep, sc.FineStep, sc.CoarseStep, shift, ctrl, +1, sc.Min, sc.Max));
                    sc.OnCommit?.Invoke();
                }
                else
                {
                    CaptureProfileBeforeIfNeeded(sc.Id);
                    scrubbingField = sc.Id;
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
            for (int i = 0; i < hitScrubs.Count; i++)
            {
                var sc = hitScrubs[i];
                if (!sc.Field.Contains(mp)) continue;
                CaptureProfileBeforeIfNeeded(sc.Id);
                sc.Setter(ToolPopupMath.StepFloat(sc.Current, sc.NormalStep, sc.FineStep, sc.CoarseStep, shift, ctrl, dir, sc.Min, sc.Max));
                sc.OnCommit?.Invoke();
                return true;
            }
        }
        return true;
    }

    static void CaptureProfileBeforeIfNeeded(FieldId id)
    {
        if (id is FieldId.ProfModel or FieldId.ProfDiameterMm or FieldId.ProfHeightMm or FieldId.ProfSpacingMm or FieldId.ProfPaddingMm)
        {
            if (profEditBeforeMap == null && editorRef?.meshEditor?.Mesh?.EditMesh is { } mesh
                && GetOrCreateRivetLayer(mesh)?.Map is { } map)
                profEditBeforeMap = new RivetMap(map);
        }
    }

    static void CommitTyping()
    {
        if (typingField == FieldId.None) return;
        var f = typingField;
        typingField = FieldId.None;
        var sc = hitScrubs.FirstOrDefault(s => s.Id == f);
        if (sc != null && typingBuf.TryParse(sc.Min, sc.Max, out float v))
        {
            CaptureProfileBeforeIfNeeded(sc.Id);
            sc.Setter(v);
            sc.OnCommit?.Invoke();
        }
        typingBuf.Clear();
    }

    static void BuildPopupLayout()
    {
        hitBtns.Clear();
        hitScrubs.Clear();

        const float W = 344f, Pad = 10f, HeaderH = 26f, SubH = 18f, RowH = 23f, Gap = 4f, FooterH = 28f;
        float contentW = W - Pad * 2f;
        float labelW = 112f;
        float curY = HeaderH + SubH + 4f;

        // 3 Mode Tabs
        float tabW = (contentW - 8f) / 3f;
        for (int i = 0; i < 3; i++)
        {
            var tk = (TabKind)i;
            hitBtns.Add(new HitBtn(new Rect(Pad + i * (tabW + 4f), curY, tabW, RowH), TabNames[i], activeTab == tk, false, () =>
            {
                activeTab = tk;
                if (tk == TabKind.ProfileManage && editorRef?.meshEditor?.Mesh?.EditMesh is { } m && GetOrCreateRivetLayer(m)?.Map is { } map)
                    SyncProfileFieldsFromMap(map, profileIdx);
                RebuildPreview();
            }));
        }
        curY += RowH + Gap + 2f;

        void AddBtn(string label, bool isAct, bool isAcc, Action onClick)
        {
            hitBtns.Add(new HitBtn(new Rect(Pad, curY, contentW, RowH), label, isAct, isAcc, onClick));
            curY += RowH + Gap;
        }

        void AddScrub(string label, string valText, FieldId id, float cur, float min, float max, float nStep, float fStep, float cStep, Action<float> setter, Action? onCommit = null)
        {
            var row = new Rect(Pad, curY, contentW, RowH);
            var field = new Rect(Pad + labelW, curY, contentW - labelW, RowH);
            var minus = new Rect(field.x, field.y, 22f, field.height);
            var plus = new Rect(field.xMax - 22f, field.y, 22f, field.height);
            hitScrubs.Add(new HitScrub(row, field, minus, plus, label, valText, id,
                ToolPopupMath.Normalized01(cur, min, max), cur, min, max, nStep, fStep, cStep, setter, onCommit));
            curY += RowH + Gap;
        }

        // Profile 1..8 selector (shared across all 3 tabs)
        AddScrub("Profile (1–8)", $"#{profileIdx + 1}", FieldId.Profile, profileIdx + 1, 1f, 8f, 1f, 1f, 1f, v =>
        {
            profileIdx = Math.Clamp((int)MathF.Round(v) - 1, 0, 7);
            if (editorRef?.meshEditor?.Mesh?.EditMesh is { } m && GetOrCreateRivetLayer(m)?.Map is { } map)
                SyncProfileFieldsFromMap(map, profileIdx);
            RebuildPreview();
        });

        if (activeTab == TabKind.PlateSeam)
        {
            AddBtn($"Style:  ‹  {RowStyleNames[(int)rowStyle]}  ›", false, false, () =>
            {
                rowStyle = (RivetBuilderMath.RivetRowStyle)(((int)rowStyle + 1) % RowStyleNames.Length);
                RebuildPreview();
            });
            AddScrub("Inset (mm)", $"{insetMm:0}", FieldId.InsetMm, insetMm, 5f, 150f, 5f, 1f, 20f, v => { insetMm = MathF.Round(v); RebuildPreview(); });
            if (!usingEdgesMode)
                AddScrub("Crease (°)", $"{creaseDeg:0}°", FieldId.CreaseDeg, creaseDeg, 0f, 60f, 5f, 1f, 15f, v => { creaseDeg = MathF.Round(v); RebuildPreview(); });
            else
                AddBtn($"Edge Side:  ‹  {EdgeSideNames[(int)edgeSide]}  ›", false, false, () =>
                {
                    edgeSide = (RivetBuilderMath.EdgeOffsetSide)(((int)edgeSide + 1) % EdgeSideNames.Length);
                    RebuildPreview();
                });

            if (rowStyle is RivetBuilderMath.RivetRowStyle.DoubleParallel or RivetBuilderMath.RivetRowStyle.DoubleStaggered)
                AddScrub("Row Gap (mm)", $"{rowGapMm:0}", FieldId.RowGapMm, rowGapMm, 10f, 150f, 5f, 1f, 20f, v => { rowGapMm = MathF.Round(v); RebuildPreview(); });

            AddBtn(mirrorX ? "Mirror X:  ON" : "Mirror X:  OFF", mirrorX, false, () => { mirrorX = !mirrorX; RebuildPreview(); });
        }
        else if (activeTab == TabKind.BoltRing)
        {
            AddScrub("Radius (mm)", $"{ringRadiusMm:0}", FieldId.RingRadiusMm, ringRadiusMm, 15f, 2000f, 5f, 1f, 25f, v => { ringRadiusMm = MathF.Round(v); RebuildPreview(); });
            AddScrub("Bolt Count", ringCount.ToString(CultureInfo.InvariantCulture), FieldId.RingCount, ringCount, 3f, 48f, 1f, 1f, 4f, v => { ringCount = Math.Clamp((int)MathF.Round(v), 3, 48); RebuildPreview(); });
            AddScrub("Start Angle (°)", $"{ringStartDeg:0}°", FieldId.RingStartDeg, ringStartDeg, 0f, 360f, 15f, 1f, 45f, v => { ringStartDeg = MathF.Round(v); RebuildPreview(); });
            AddBtn(ringConnectedLoop ? "Ring Mode:  Connected Loop" : "Ring Mode:  Individual Bolts", ringConnectedLoop, false, () => { ringConnectedLoop = !ringConnectedLoop; RebuildPreview(); });
            AddBtn(mirrorX ? "Mirror X:  ON" : "Mirror X:  OFF", mirrorX, false, () => { mirrorX = !mirrorX; RebuildPreview(); });
        }
        else
        {
            AddScrub("Head Model", $"#{profModel}", FieldId.ProfModel, profModel, 0f, 7f, 1f, 1f, 1f,
                v => { profModel = Math.Clamp((int)MathF.Round(v), 0, 7); ApplyProfileLive(recordUndo: false); },
                () => ApplyProfileLive(recordUndo: true));
            AddScrub("Diameter (mm)", $"{profDiameterMm:0}", FieldId.ProfDiameterMm, profDiameterMm, 3f, 120f, 2f, 1f, 10f,
                v => { profDiameterMm = MathF.Round(v); ApplyProfileLive(recordUndo: false); },
                () => ApplyProfileLive(recordUndo: true));
            AddScrub("Height (mm)", $"{profHeightMm:0}", FieldId.ProfHeightMm, profHeightMm, 1f, 80f, 1f, 0.5f, 5f,
                v => { profHeightMm = MathF.Round(v * 2f) * 0.5f; ApplyProfileLive(recordUndo: false); },
                () => ApplyProfileLive(recordUndo: true));
            AddScrub("Spacing (mm)", $"{profSpacingMm:0}", FieldId.ProfSpacingMm, profSpacingMm, 5f, 500f, 5f, 1f, 25f,
                v => { profSpacingMm = MathF.Round(v); ApplyProfileLive(recordUndo: false); },
                () => ApplyProfileLive(recordUndo: true));
            AddScrub("Padding (mm)", $"{profPaddingMm:0}", FieldId.ProfPaddingMm, profPaddingMm, 0f, 200f, 2f, 1f, 10f,
                v => { profPaddingMm = MathF.Round(v); ApplyProfileLive(recordUndo: false); },
                () => ApplyProfileLive(recordUndo: true));

            AddBtn(mirrorX ? "Batch Mirror X:  ON" : "Batch Mirror X:  OFF", mirrorX, false, () => mirrorX = !mirrorX);
            AddBtn($"Restyle Selected Faces → Profile #{profileIdx + 1}", false, false, RestyleSelectedFaces);
            AddBtn("Bake Auto → Manual", false, false, BakeAutoToManual);
            AddBtn("Clear Selected Faces Only", false, false, ClearSelectedFaces);
        }

        if (!string.IsNullOrEmpty(statusNote)) curY += 20f;

        if (activeTab != TabKind.ProfileManage)
        {
            float applyW = contentW * 0.62f;
            hitBtns.Add(new HitBtn(new Rect(Pad, curY + 2f, applyW, FooterH),
                activeTab == TabKind.BoltRing && hasFittedHole ? "Apply Collar (Ctrl+Z)" : "Apply (Ctrl+Z)",
                false, true, () => CommitPlan(previewPlan, activeTab == TabKind.BoltRing ? "Bolt Ring" : "Rivet Studio")));
            hitBtns.Add(new HitBtn(new Rect(Pad + applyW + 6f, curY + 2f, contentW - applyW - 6f, FooterH), "Close", false, false, Close));
        }
        else
        {
            hitBtns.Add(new HitBtn(new Rect(Pad, curY + 2f, contentW, FooterH), "Done", false, true, Close));
        }

        float H = curY + FooterH + Pad;
        if (popupPos.x < 0f || popupPos.y < 0f)
            popupPos = new Vector2(Screen.width - W - 26f, MathF.Max(56f, (Screen.height - H) * 0.30f));
        popupPos.x = Math.Clamp(popupPos.x, 8f, MathF.Max(8f, Screen.width - W - 8f));
        popupPos.y = Math.Clamp(popupPos.y, 8f, MathF.Max(8f, Screen.height - H - 8f));

        popupBox = new Rect(popupPos.x, popupPos.y, W, H);
        headerRect = new Rect(popupBox.x, popupBox.y, W - 28f, HeaderH);
        closeRect = new Rect(popupBox.xMax - 26f, popupBox.y + 2f, 24f, 22f);

        static Rect Shift(Rect r, float ox, float oy) => new(r.x + ox, r.y + oy, r.width, r.height);
        for (int i = 0; i < hitBtns.Count; i++)
            hitBtns[i] = hitBtns[i] with { Rect = Shift(hitBtns[i].Rect, popupBox.x, popupBox.y) };
        for (int i = 0; i < hitScrubs.Count; i++)
        {
            var s = hitScrubs[i];
            hitScrubs[i] = s with
            {
                Row = Shift(s.Row, popupBox.x, popupBox.y),
                Field = Shift(s.Field, popupBox.x, popupBox.y),
                Minus = Shift(s.Minus, popupBox.x, popupBox.y),
                Plus = Shift(s.Plus, popupBox.x, popupBox.y),
            };
        }
    }

    // ---------- Pure EventType.Repaint Rendering ----------

    static void EnsureStyles()
    {
        titleStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 12, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft, normal = { textColor = SprocketGlTheme.Amber } };
        subStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 10, alignment = TextAnchor.MiddleLeft, normal = { textColor = SprocketGlTheme.Dim } };
        labelStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, alignment = TextAnchor.MiddleLeft, normal = { textColor = SprocketGlTheme.Ink } };
        valueStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, normal = { textColor = SprocketGlTheme.Ink } };
        btnStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, normal = { textColor = SprocketGlTheme.Ink } };
        noticeStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 10, alignment = TextAnchor.MiddleLeft, wordWrap = true, normal = { textColor = SprocketGlTheme.Dim } };
    }

    internal static void Draw()
    {
        if (!active || Event.current?.type != EventType.Repaint) return;
        EnsureStyles();
        Vector2 mp = MouseGuiPos();

        // 1. Live 3D Cyan + Amber Mirror Rivet Preview
        if (previewPlan != null && Camera.main is { } cam)
            DrawPlanPreview3D(cam, previewPlan);

        // 2. 2D GL Popup Background
        if (SprocketGlTheme.EnsureMaterial())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(popupBox, SprocketGlTheme.Back);
                    SprocketGlTheme.DrawQuad(new Rect(popupBox.x, popupBox.y, popupBox.width, 26f), SprocketGlTheme.Raised);
                    SprocketGlTheme.DrawRectOutline(popupBox, SprocketGlTheme.Edge);
                    SprocketGlTheme.DrawCornerBrackets(popupBox, SprocketGlTheme.Amber, 8f);

                    bool ch = closeRect.Contains(mp);
                    SprocketGlTheme.DrawQuad(closeRect, ch ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
                    SprocketGlTheme.DrawRectOutline(closeRect, ch ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);

                    for (int i = 0; i < hitBtns.Count; i++)
                    {
                        var b = hitBtns[i];
                        bool hov = b.Rect.Contains(mp);
                        Color fill = b.Accent
                            ? (hov ? new Color(SprocketGlTheme.Amber.r, SprocketGlTheme.Amber.g, SprocketGlTheme.Amber.b, 0.55f) : SprocketGlTheme.AmberFill)
                            : b.Active ? SprocketGlTheme.AmberFill : (hov ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
                        SprocketGlTheme.DrawQuad(b.Rect, fill);
                        SprocketGlTheme.DrawRectOutline(b.Rect, (b.Accent || b.Active || hov) ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);
                    }

                    for (int i = 0; i < hitScrubs.Count; i++)
                    {
                        var s = hitScrubs[i];
                        SprocketGlTheme.DrawScrubber(
                            s.Field, s.Norm,
                            hovered: s.Field.Contains(mp),
                            scrubbing: scrubbingField == s.Id,
                            typing: typingField == s.Id,
                            minusHover: s.Minus.Contains(mp),
                            plusHover: s.Plus.Contains(mp));
                    }
                }
            }
            finally { GL.PopMatrix(); }
        }

        // 3. IMGUI Label Pass
        SprocketGlTheme.WithCleanGuiColor(() =>
        {
            const float Pad = 10f;
            GUI.Label(new Rect(popupBox.x + Pad, popupBox.y + 3f, popupBox.width - 44f, 20f), "RIVET STUDIO 2.0", titleStyle!);
            GUI.Label(closeRect, "×", btnStyle!);

            string sub = activeTab == TabKind.BoltRing
                ? "Hover face: Scroll=radius · Shift+Scroll=count · LMB=stamp"
                : previewPlan != null
                    ? $"Preview · {previewPlan.Summary} · Profile #{profileIdx + 1}"
                    : "Select faces or edges to preview procedural rivets";
            GUI.Label(new Rect(popupBox.x + Pad, popupBox.y + 27f, popupBox.width - Pad * 2f, 18f), sub, subStyle!);

            for (int i = 0; i < hitBtns.Count; i++)
                GUI.Label(hitBtns[i].Rect, hitBtns[i].Label, btnStyle!);

            for (int i = 0; i < hitScrubs.Count; i++)
            {
                var s = hitScrubs[i];
                GUI.Label(new Rect(s.Row.x, s.Row.y, 112f, s.Row.height), s.Label, labelStyle!);
                GUI.Label(s.Minus, "−", btnStyle!);
                GUI.Label(s.Plus, "+", btnStyle!);
                string txt = typingField == s.Id ? typingBuf.Text + "|" : s.ValueText;
                GUI.Label(new Rect(s.Field.x + 22f, s.Field.y, s.Field.width - 44f, s.Field.height), txt, valueStyle!);
            }

            if (!string.IsNullOrEmpty(statusNote))
                GUI.Label(new Rect(popupBox.x + Pad, popupBox.yMax - 56f, popupBox.width - Pad * 2f, 18f), statusNote, noticeStyle!);
        });
    }

    static void DrawPlanPreview3D(Camera cam, RivetBuilderMath.RivetPlan plan)
    {
        var primaryCol = new Color(0.2f, 0.95f, 1f, 0.92f);
        var mirrorCol = new Color(1f, 0.78f, 0.25f, 0.80f);

        var primVerts = new List<Vector3>();
        var primEdges = new List<int[]>();
        var mirVerts = new List<Vector3>();
        var mirEdges = new List<int[]>();
        var primScreen = new List<Vector2>();
        var mirScreen = new List<Vector2>();

        float near = cam.nearClipPlane * 1.001f;
        float spacingM = Math.Clamp(profSpacingMm, 5f, 500f) / 1000f;
        float paddingM = Math.Clamp(profPaddingMm, 0f, 200f) / 1000f;

        void AddDot(N3 p, bool isMir)
        {
            var sp = cam.WorldToScreenPoint(meshToWorld.MultiplyPoint3x4(new Vector3(p.X, p.Y, p.Z)));
            if (sp.z <= near || !float.IsFinite(sp.x) || !float.IsFinite(sp.y)) return;
            (isMir ? mirScreen : primScreen).Add(new Vector2(sp.x, sp.y));
        }

        for (int i = 0; i < plan.Lines.Count; i++)
        {
            var ln = plan.Lines[i];
            var vList = ln.IsMirrored ? mirVerts : primVerts;
            var eList = ln.IsMirrored ? mirEdges : primEdges;
            int idx = vList.Count;
            vList.Add(new Vector3(ln.Start.X, ln.Start.Y, ln.Start.Z));
            vList.Add(new Vector3(ln.End.X, ln.End.Y, ln.End.Z));
            eList.Add(new[] { idx, idx + 1 });

            var dots = RivetAssistMath.ComputeRivetDots(ln.Start, ln.End, spacingM, paddingM);
            for (int d = 0; d < dots.Count; d++) AddDot(dots[d], ln.IsMirrored);
        }

        for (int i = 0; i < plan.Points.Count; i++)
            AddDot(plan.Points[i].Position, plan.Points[i].IsMirrored);

        if (primEdges.Count > 0) GeometryPreview.DrawWire(cam, primVerts, primEdges, meshToWorld, primaryCol);
        if (mirEdges.Count > 0) GeometryPreview.DrawWire(cam, mirVerts, mirEdges, meshToWorld, mirrorCol);

        DrawDiamonds(primScreen, primaryCol, 3.8f);
        DrawDiamonds(mirScreen, mirrorCol, 3.8f);
    }

    static void DrawDiamonds(List<Vector2> pts, Color tint, float r)
    {
        if (pts.Count == 0) return;
        var lines = new List<Vector2>(pts.Count * 8);
        for (int i = 0; i < pts.Count; i++)
        {
            var p = pts[i];
            lines.Add(new(p.x, p.y + r)); lines.Add(new(p.x + r, p.y));
            lines.Add(new(p.x + r, p.y)); lines.Add(new(p.x, p.y - r));
            lines.Add(new(p.x, p.y - r)); lines.Add(new(p.x - r, p.y));
            lines.Add(new(p.x - r, p.y)); lines.Add(new(p.x, p.y + r));
        }
        if (lines.Count >= 2) GeometryPreview.DrawScreenLines(lines, tint, 2);
    }
}
