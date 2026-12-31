using System.Globalization;
using Sprocket.PlateMesh;
using Sprocket.Vehicles.PlateStructures.Design;
using UnityEngine;
using UnityEngine.InputSystem;
using Num = System.Numerics.Vector3;

namespace SprocketQoL;

/// Draggable Battle-Editor `SprocketGlTheme` floating popups + live 3D Amber wireframe preview for:
/// - `TUBE / PIPE` (`StartTube`)
/// - `SHELL / OFFSET` (`StartShell`)
/// - `WELD BEAD` (`StartWeldBead`)
/// - `SPIN / LATHE` (`StartSpin` + `ApplySpinToMesh` helper for `ToolDragAssist`)
/// Pure `SprocketGlTheme` GL + `GUI.Label` + `Keyboard.current` `InlineNumberBuffer`.
/// Strictly defers all vehicle/mesh mutations to `Tick()` (`Update()`, NEVER `OnGUI()`).
internal static class CadGeneratorSessions
{
    internal enum Mode
    {
        None = 0,
        Tube = 1,
        Shell = 2,
        WeldBead = 3,
        Spin = 4,
    }

    enum FieldId
    {
        None = 0,
        // Tube
        TubeDiameter = 1,
        TubeSides = 2,
        TubeFilletMm = 3,
        TubeFilletSegs = 4,
        TubeRotDeg = 5,
        TubeWallMm = 6,
        // Shell
        ShellGapMm = 10,
        ShellRimMm = 11,
        ShellThickMm = 12,
        // Weld Bead
        WeldWidthMm = 20,
        WeldHeightMm = 21,
        WeldPitchMm = 22,
        WeldCrossSegs = 23,
        WeldThickMm = 24,
        // Spin / Lathe
        SpinAngleDeg = 30,
        SpinSteps = 31,
        SpinRadiusOffsetMm = 32,
    }

    static readonly string[] OutputNames = { "New Add-on", "In This Mesh" };
    static readonly string[] WeldStyleNames = { "Stacked-Dime", "Smooth Convex", "Concave Groove" };
    static readonly string[] LatheAxisNames = { "Part Y", "Part X", "Part Z", "Centerline X=0", "Active Edge" };

    // Active session state
    static Mode mode = Mode.None;
    static PlateStructureEditor? editorRef;
    static int parentPartVuid = -1;
    static int sessionId = -1;
    static Matrix4x4 meshToWorld = Matrix4x4.identity;
    static List<Num> snapPos = new();
    static List<int[]> snapFaces = new();
    static List<(int A, int B)> snapEdges = new();
    static HashSet<int> snapSelFaces = new();
    static HashSet<int> snapSelPts = new();

    // Cached 3D Amber preview geometry
    static CadGenerators.GeneratedMesh? previewMesh;
    static readonly List<Vector3> previewVerts = new();
    static string notice = "";

    // Persisted tool parameters
    // Tube / Pipe
    static float tubeDiameterMm = 40f;
    static int tubeSides = 8;
    static float tubeFilletMm = 20f;
    static int tubeFilletSegs = 2;
    static float tubeRotDeg;
    static int tubeWallMm = 3;
    static bool tubeCapEnds = true;
    static int tubeOutputMode; // 0 = New Add-on, 1 = In This Mesh

    // Shell / Offset
    static float shellGapMm = 30f;
    static bool shellSolidifyRim = true;
    static float shellRimMm = 15f;
    static int shellThickMm = 15;
    static int shellOutputMode; // 0 = New Add-on, 1 = In This Mesh, 2 = Shrink/Fatten In-Place

    // Weld Bead
    static CadGenerators.WeldBeadStyle weldStyle = CadGenerators.WeldBeadStyle.StackedDime;
    static float weldWidthMm = 18f;
    static float weldHeightMm = 5f;
    static float weldPitchMm = 10f;
    static int weldCrossSegs = 4;
    static int weldThickMm = 1;
    static int weldOutputMode; // 0 = New Add-on (1 mm non-destructive), 1 = In This Mesh

    // Spin / Lathe (also exposed for ToolDragAssist)
    internal static CadGenerators.LatheAxis SpinAxis = CadGenerators.LatheAxis.PartY;
    internal static float SpinAngleDeg = 360f;
    internal static int SpinSteps = 16;
    internal static float SpinRadiusOffsetMm;
    internal static bool SpinAutoWeld = true;

    // Update()-deferred execution flag
    static bool pendingCommit;

    // Draggable Battle-Editor popup state
    static Vector2 popupPos = new(-1f, -1f);
    static bool draggingHeader;
    static Vector2 headerDragOffset;

    // Value-bar scrub & inline typing state
    static FieldId scrubbingField = FieldId.None;
    static float scrubStartX;
    static float scrubStartVal;
    static bool scrubMoved;
    static FieldId typingField = FieldId.None;
    static readonly ToolPopupMath.InlineNumberBuffer typingBuf = new();

    static GUIStyle? titleStyle, subStyle, labelStyle, valueStyle, btnStyle, noticeStyle;

    internal static bool Active => mode != Mode.None;
    internal static bool PointerOver { get; private set; }
    internal static bool BlocksHotkeys => Active && typingField != FieldId.None;

    // ---------- Public Entry Points ----------

    internal static void StartTube(PlateStructureEditor? e) => Start(Mode.Tube, e);
    internal static void StartShell(PlateStructureEditor? e) => Start(Mode.Shell, e);
    internal static void StartWeldBead(PlateStructureEditor? e) => Start(Mode.WeldBead, e);
    internal static void StartSpin(PlateStructureEditor? e) => Start(Mode.Spin, e);

    /// Helper for `ToolDragAssist` / `MeshTools` to apply Spin / Lathe directly into an `EditMesh`.
    internal static (bool Done, string Message) ApplySpinToMesh(EditMesh mesh)
    {
        var view = new MeshTools.View(mesh);
        var plan = CadGenerators.SpinLathe(
            view.Pos, view.Corners, view.SelectedEdges, view.SelectedPoints,
            SpinAxis, SpinAngleDeg, SpinSteps, SpinRadiusOffsetMm / 1000f, SpinAutoWeld);
        return MeshTools.Apply(mesh, view, plan, $"Spun {SpinSteps} steps ({SpinAngleDeg:0.#}°).", gaps: false);
    }

    static void Start(Mode nextMode, PlateStructureEditor? e)
    {
        var designer = DesignEditor.Instance;
        if (designer == null || !designer.IsReady || designer.IsBusy || e?.meshEditor?.Mesh?.EditMesh is not { } mesh)
            return;

        var part = e.Component?.VehicleObject;
        if (part == null) return;

        var view = new MeshTools.View(mesh);
        if ((nextMode == Mode.Tube || nextMode == Mode.WeldBead) && view.SelectedEdges.Count == 0)
        {
            designer.Say(nextMode == Mode.Tube
                ? "Tube / Pipe: select at least 1 edge chain in Edges mode first."
                : "Weld Bead: select at least 1 edge chain in Edges mode first.");
            return;
        }
        if (nextMode == Mode.Shell && view.SelectedFaces.Count == 0)
        {
            designer.Say("Shell / Offset: select at least 1 face in Faces mode first.");
            return;
        }
        if (nextMode == Mode.Spin && view.SelectedEdges.Count == 0 && view.SelectedPoints.Count < 2)
        {
            designer.Say("Spin / Lathe: select profile edges (or 2+ points) first.");
            return;
        }

        Close();
        mode = nextMode;
        editorRef = e;
        parentPartVuid = (int)part.VUID;
        sessionId = designer.Session;
        snapPos = new List<Num>(view.Pos);
        snapFaces = view.Corners.Select(c => c.ToArray()).ToList();
        snapEdges = new List<(int A, int B)>(view.SelectedEdges);
        snapSelFaces = new HashSet<int>(view.SelectedFaces);
        snapSelPts = new HashSet<int>(view.SelectedPoints);
        MeshSelection.TryMeshFrame(e, out meshToWorld);
        RecomputePreview();
    }

    internal static void LeftEditor() => Close();

    static void Close()
    {
        mode = Mode.None;
        editorRef = null;
        parentPartVuid = -1;
        previewMesh = null;
        previewVerts.Clear();
        notice = "";
        pendingCommit = false;
        draggingHeader = false;
        scrubbingField = FieldId.None;
        typingField = FieldId.None;
        typingBuf.Clear();
        PointerOver = false;
    }

    static void RecomputePreview()
    {
        previewVerts.Clear();
        notice = "";
        try
        {
            previewMesh = mode switch
            {
                Mode.Tube => CadGenerators.TubeAlongEdges(
                    snapPos, snapEdges,
                    tubeDiameterMm / 1000f, tubeSides,
                    tubeFilletMm / 1000f, tubeFilletSegs,
                    tubeCapEnds, tubeRotDeg),
                Mode.Shell => CadGenerators.ShellOffset(
                    snapPos, snapFaces, snapSelFaces,
                    shellGapMm / 1000f,
                    solidifyRim: shellOutputMode != 2 && shellSolidifyRim,
                    rimThicknessMeters: shellRimMm / 1000f).ExtractedMesh,
                Mode.WeldBead => CadGenerators.WeldBeadAlongEdges(
                    snapPos, snapFaces, snapEdges,
                    weldStyle, weldWidthMm / 1000f, weldHeightMm / 1000f,
                    weldPitchMm / 1000f, weldCrossSegs),
                Mode.Spin => CadGenerators.SpinLatheMesh(
                    snapPos, snapEdges, snapSelPts,
                    SpinAxis, SpinAngleDeg, SpinSteps,
                    SpinRadiusOffsetMm / 1000f, SpinAutoWeld),
                _ => null,
            };

            if (previewMesh != null && !string.IsNullOrEmpty(previewMesh.Error))
            {
                notice = previewMesh.Error;
                previewMesh = null;
                return;
            }

            if (previewMesh != null)
            {
                foreach (var v in previewMesh.Vertices)
                    previewVerts.Add(new Vector3(v.X, v.Y, v.Z));
            }
        }
        catch (Exception ex)
        {
            notice = ex.Message;
            previewMesh = null;
        }
    }

    // ---------- Tick()-deferred execution (NEVER mutate inside OnGUI) ----------

    internal static void Tick()
    {
        if (!Active) return;
        var designer = DesignEditor.Instance;
        if (designer == null || !designer.IsReady || designer.Session != sessionId || editorRef == null)
        {
            Close();
            return;
        }

        if (typingField != FieldId.None)
            PollTypingKeys();
        else if (Keyboard.current?.escapeKey.wasPressedThisFrame == true)
        {
            Close();
            return;
        }

        if (editorRef != null)
            MeshSelection.TryMeshFrame(editorRef, out meshToWorld);

        if (!pendingCommit) return;
        pendingCommit = false;
        CommitInTick(designer, editorRef!);
    }

    static void CommitInTick(DesignEditor designer, PlateStructureEditor e)
    {
        RecomputePreview();
        if (previewMesh == null)
        {
            if (string.IsNullOrEmpty(notice)) notice = "Nothing to generate.";
            return;
        }

        var gen = previewMesh;
        var activeMode = mode;

        if (activeMode == Mode.Spin)
        {
            MeshTools.Run(e, "Spin / Lathe", mesh => ApplySpinToMesh(mesh));
            Close();
            return;
        }

        // Shell Shrink/Fatten in-place vertex move
        if (activeMode == Mode.Shell && shellOutputMode == 2)
        {
            float gap = shellGapMm / 1000f;
            MeshTools.Run(e, "Shrink / Fatten", mesh =>
            {
                var view = new MeshTools.View(mesh);
                var res = CadGenerators.ShellOffset(view.Pos, view.Corners, view.SelectedFaces, gap, solidifyRim: false);
                if (!string.IsNullOrEmpty(res.Error)) return (false, res.Error);
                foreach (var (vi, np) in res.InPlaceMoves)
                    if (vi >= 0 && vi < view.Verts.Count)
                        view.Verts[vi].position = new Vector3(np.X, np.Y, np.Z);
                mesh.MarkDirty(MeshDirtyFlags.All);
                return (true, $"Shrunk / fattened {res.InPlaceMoves.Count} points ({shellGapMm:+0;-0;0} mm).");
            });
            Close();
            return;
        }

        bool asNewAddon = activeMode switch
        {
            Mode.Tube => tubeOutputMode == 0,
            Mode.Shell => shellOutputMode == 0,
            Mode.WeldBead => weldOutputMode == 0,
            _ => false,
        };

        if (asNewAddon)
        {
            int thickMm = activeMode switch
            {
                Mode.Tube => Math.Clamp(tubeWallMm, 1, 50),
                Mode.Shell => Math.Clamp(shellThickMm, 1, 200),
                Mode.WeldBead => Math.Clamp(weldThickMm, 1, 20),
                _ => 5,
            };
            float smoothAngle = activeMode switch
            {
                Mode.Tube => 45f,
                Mode.WeldBead => weldStyle == CadGenerators.WeldBeadStyle.SmoothConvex ? 60f : 35f,
                _ => 30f,
            };
            string opName = activeMode switch
            {
                Mode.Tube => "Tube / Pipe",
                Mode.Shell => "Spaced armour plate",
                Mode.WeldBead => "3D weld bead",
                _ => "CAD generator",
            };

            if (!designer.CreateCustomAddonInPlace(
                    opName, gen.Summary, parentPartVuid,
                    gen.Vertices, gen.Faces, thickMm, smoothAngle,
                    out _, out string? err))
            {
                notice = err ?? $"Could not create {opName} add-on.";
                return;
            }
            Close();
            return;
        }

        // In This Mesh mode: insert generated faces into active EditMesh via MeshTools.Run (Ctrl+Z undoable)
        string title = activeMode switch
        {
            Mode.Tube => "Tube / Pipe",
            Mode.Shell => "Shell / Offset",
            Mode.WeldBead => "3D weld bead",
            _ => "CAD generator",
        };
        MeshTools.Run(e, title, mesh =>
        {
            var view = new MeshTools.View(mesh);
            int srcFace = view.SelectedFaces.Count > 0 ? view.SelectedFaces.First() : 0;
            int anchorV = view.SelectedEdges.Count > 0 ? view.SelectedEdges[0].A
                : view.SelectedPoints.Count > 0 ? view.SelectedPoints.First() : 0;
            var plan = CadGenerators.ToRebuild(view.Pos, view.Corners, gen, srcFace, anchorV);
            return MeshTools.Apply(mesh, view, plan, gen.Summary, gaps: false);
        });
        Close();
    }

    // ---------- OnGUI Rendering ----------

    static void EnsureStyles()
    {
        titleStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 12, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft };
        titleStyle.normal.textColor = SprocketGlTheme.Amber;
        subStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 10, alignment = TextAnchor.MiddleLeft };
        subStyle.normal.textColor = SprocketGlTheme.Dim;
        labelStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, alignment = TextAnchor.MiddleLeft };
        labelStyle.normal.textColor = SprocketGlTheme.Ink;
        valueStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
        valueStyle.normal.textColor = SprocketGlTheme.Ink;
        btnStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
        btnStyle.normal.textColor = SprocketGlTheme.Ink;
        noticeStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 10, alignment = TextAnchor.MiddleLeft, wordWrap = true };
        noticeStyle.normal.textColor = SprocketGlTheme.Error;
    }

    internal static void Draw()
    {
        if (!Active) { PointerOver = false; return; }
        DrawPreview3D();
        EnsureStyles();
        DrawPopup();
    }

    static void DrawPreview3D()
    {
        if (previewMesh == null || previewVerts.Count == 0 || Event.current?.type != EventType.Repaint) return;
        if (Camera.main is not { } cam) return;
        var tint = new Color(SprocketGlTheme.Amber.r, SprocketGlTheme.Amber.g, SprocketGlTheme.Amber.b, 0.85f);
        GeometryPreview.DrawWire(cam, previewVerts, previewMesh.Faces, meshToWorld, tint, maxEdges: 18_000);
    }

    static void DrawPopup()
    {
        const float W = 328f;
        const float Pad = 10f;
        const float HeaderH = 26f;
        const float SubH = 18f;
        const float RowH = 24f;
        const float Gap = 5f;
        const float FooterH = 28f;

        int rowCount = mode switch
        {
            Mode.Tube => 8,
            Mode.Shell => 5,
            Mode.WeldBead => 7,
            Mode.Spin => 5,
            _ => 4,
        };
        float errH = string.IsNullOrEmpty(notice) ? 0f : 28f;
        float H = HeaderH + SubH + Pad + rowCount * (RowH + Gap) + errH + FooterH + Pad;

        if (popupPos.x < 0f || popupPos.y < 0f)
            popupPos = new Vector2(Screen.width - W - 26f, MathF.Max(64f, (Screen.height - H) * 0.36f));

        popupPos.x = Math.Clamp(popupPos.x, 8f, MathF.Max(8f, Screen.width - W - 8f));
        popupPos.y = Math.Clamp(popupPos.y, 8f, MathF.Max(8f, Screen.height - H - 8f));

        var box = new Rect(popupPos.x, popupPos.y, W, H);
        var ev = Event.current;
        Vector2 mp = ev?.mousePosition ?? Vector2.zero;

        bool over = box.Contains(mp) || draggingHeader || scrubbingField != FieldId.None;
        PointerOver = over;
        if (over) InputShield.Claim();

        var headerRect = new Rect(box.x, box.y, W - 28f, HeaderH);
        var closeRect = new Rect(box.xMax - 26f, box.y + 2f, 24f, 22f);

        if (ev != null)
        {
            if (ev.type == EventType.MouseDown && ev.button == 0 && headerRect.Contains(mp))
            {
                draggingHeader = true;
                headerDragOffset = mp - popupPos;
                ev.Use();
            }
            else if (ev.type == EventType.MouseDrag && draggingHeader)
            {
                popupPos = mp - headerDragOffset;
                ev.Use();
            }
            else if (ev.type == EventType.MouseUp && draggingHeader)
            {
                draggingHeader = false;
                ev.Use();
            }
        }

        float y = box.y + HeaderH + SubH + 4f;
        float contentW = W - Pad * 2f;
        float labelW = 114f;
        float fieldX = box.x + Pad + labelW;
        float fieldW = contentW - labelW;

        var rows = new List<(bool IsButton, string Label, string ValueText, Rect Rect, FieldId Field, float Norm)>();

        if (mode == Mode.Tube)
        {
            AddBtn(rows, box.x + Pad, ref y, contentW, RowH, Gap, $"Output:  ‹  {OutputNames[tubeOutputMode]}  ›", () => { tubeOutputMode = (tubeOutputMode + 1) % 2; RecomputePreview(); }, ev, mp);
            AddScrub(rows, fieldX, ref y, fieldW, RowH, Gap, "Diameter (mm)", $"{tubeDiameterMm:0.#}", FieldId.TubeDiameter, tubeDiameterMm, 4f, 500f, 5f, 1f, 25f, ev, mp, v => { tubeDiameterMm = MathF.Round(v); RecomputePreview(); });
            AddScrub(rows, fieldX, ref y, fieldW, RowH, Gap, "Sides", tubeSides.ToString(CultureInfo.InvariantCulture), FieldId.TubeSides, tubeSides, 4f, 16f, 1f, 1f, 2f, ev, mp, v => { tubeSides = Math.Clamp((int)MathF.Round(v), 4, 16); RecomputePreview(); });
            AddScrub(rows, fieldX, ref y, fieldW, RowH, Gap, "Bend fillet (mm)", $"{tubeFilletMm:0}", FieldId.TubeFilletMm, tubeFilletMm, 0f, 200f, 5f, 1f, 25f, ev, mp, v => { tubeFilletMm = MathF.Round(v); RecomputePreview(); });
            AddScrub(rows, fieldX, ref y, fieldW, RowH, Gap, "Fillet segs", tubeFilletSegs.ToString(CultureInfo.InvariantCulture), FieldId.TubeFilletSegs, tubeFilletSegs, 0f, 6f, 1f, 1f, 2f, ev, mp, v => { tubeFilletSegs = Math.Clamp((int)MathF.Round(v), 0, 6); RecomputePreview(); });
            AddScrub(rows, fieldX, ref y, fieldW, RowH, Gap, "Profile rot (°)", $"{tubeRotDeg:0}°", FieldId.TubeRotDeg, tubeRotDeg, -180f, 180f, 15f, 1f, 45f, ev, mp, v => { tubeRotDeg = MathF.Round(v); RecomputePreview(); });
            AddScrub(rows, fieldX, ref y, fieldW, RowH, Gap, "Wall (mm)", $"{tubeWallMm}", FieldId.TubeWallMm, tubeWallMm, 1f, 50f, 1f, 1f, 5f, ev, mp, v => { tubeWallMm = Math.Clamp((int)MathF.Round(v), 1, 50); });
            AddBtn(rows, box.x + Pad, ref y, contentW, RowH, Gap, tubeCapEnds ? "Cap ends:  ON" : "Cap ends:  OFF", () => { tubeCapEnds = !tubeCapEnds; RecomputePreview(); }, ev, mp);
        }
        else if (mode == Mode.Shell)
        {
            string shellOutLabel = shellOutputMode == 0 ? "New Add-on" : shellOutputMode == 1 ? "In This Mesh" : "Shrink/Fatten";
            AddBtn(rows, box.x + Pad, ref y, contentW, RowH, Gap, $"Output:  ‹  {shellOutLabel}  ›", () => { shellOutputMode = (shellOutputMode + 1) % 3; RecomputePreview(); }, ev, mp);
            AddScrub(rows, fieldX, ref y, fieldW, RowH, Gap, "Gap / Offset (mm)", $"{shellGapMm:+0;-0;0}", FieldId.ShellGapMm, shellGapMm, -500f, 500f, 5f, 1f, 25f, ev, mp, v => { shellGapMm = MathF.Round(v); RecomputePreview(); });
            AddBtn(rows, box.x + Pad, ref y, contentW, RowH, Gap, shellSolidifyRim ? "Solidify rim walls:  ON" : "Solidify rim walls:  OFF", () => { shellSolidifyRim = !shellSolidifyRim; RecomputePreview(); }, ev, mp);
            AddScrub(rows, fieldX, ref y, fieldW, RowH, Gap, "Rim depth (mm)", $"{shellRimMm:0}", FieldId.ShellRimMm, shellRimMm, 2f, 250f, 5f, 1f, 20f, ev, mp, v => { shellRimMm = MathF.Round(v); RecomputePreview(); });
            AddScrub(rows, fieldX, ref y, fieldW, RowH, Gap, "Plate thick (mm)", $"{shellThickMm}", FieldId.ShellThickMm, shellThickMm, 1f, 200f, 5f, 1f, 20f, ev, mp, v => { shellThickMm = Math.Clamp((int)MathF.Round(v), 1, 200); });
        }
        else if (mode == Mode.WeldBead)
        {
            AddBtn(rows, box.x + Pad, ref y, contentW, RowH, Gap, $"Output:  ‹  {OutputNames[weldOutputMode]}  ›", () => { weldOutputMode = (weldOutputMode + 1) % 2; RecomputePreview(); }, ev, mp);
            AddBtn(rows, box.x + Pad, ref y, contentW, RowH, Gap, $"Style:  ‹  {WeldStyleNames[(int)weldStyle]}  ›", () => { weldStyle = (CadGenerators.WeldBeadStyle)(((int)weldStyle + 1) % WeldStyleNames.Length); RecomputePreview(); }, ev, mp);
            AddScrub(rows, fieldX, ref y, fieldW, RowH, Gap, "Width (mm)", $"{weldWidthMm:0.#}", FieldId.WeldWidthMm, weldWidthMm, 4f, 80f, 2f, 0.5f, 5f, ev, mp, v => { weldWidthMm = MathF.Round(v * 2f) * 0.5f; RecomputePreview(); });
            AddScrub(rows, fieldX, ref y, fieldW, RowH, Gap, "Height (mm)", $"{weldHeightMm:0.#}", FieldId.WeldHeightMm, weldHeightMm, 1f, 35f, 1f, 0.5f, 5f, ev, mp, v => { weldHeightMm = MathF.Round(v * 2f) * 0.5f; RecomputePreview(); });
            AddScrub(rows, fieldX, ref y, fieldW, RowH, Gap, "Ripple pitch (mm)", $"{weldPitchMm:0}", FieldId.WeldPitchMm, weldPitchMm, 4f, 40f, 2f, 1f, 5f, ev, mp, v => { weldPitchMm = MathF.Round(v); RecomputePreview(); });
            AddScrub(rows, fieldX, ref y, fieldW, RowH, Gap, "Cross segs", weldCrossSegs.ToString(CultureInfo.InvariantCulture), FieldId.WeldCrossSegs, weldCrossSegs, 2f, 6f, 1f, 1f, 1f, ev, mp, v => { weldCrossSegs = Math.Clamp((int)MathF.Round(v), 2, 6); RecomputePreview(); });
            AddScrub(rows, fieldX, ref y, fieldW, RowH, Gap, "Thick (mm)", $"{weldThickMm}", FieldId.WeldThickMm, weldThickMm, 1f, 20f, 1f, 1f, 5f, ev, mp, v => { weldThickMm = Math.Clamp((int)MathF.Round(v), 1, 20); });
        }
        else if (mode == Mode.Spin)
        {
            AddBtn(rows, box.x + Pad, ref y, contentW, RowH, Gap, $"Axis:  ‹  {LatheAxisNames[(int)SpinAxis]}  ›", () => { SpinAxis = (CadGenerators.LatheAxis)(((int)SpinAxis + 1) % LatheAxisNames.Length); RecomputePreview(); }, ev, mp);
            AddScrub(rows, fieldX, ref y, fieldW, RowH, Gap, "Angle (°)", $"{SpinAngleDeg:0}°", FieldId.SpinAngleDeg, SpinAngleDeg, 15f, 360f, 15f, 1f, 45f, ev, mp, v => { SpinAngleDeg = MathF.Round(v); RecomputePreview(); });
            AddScrub(rows, fieldX, ref y, fieldW, RowH, Gap, "Steps", SpinSteps.ToString(CultureInfo.InvariantCulture), FieldId.SpinSteps, SpinSteps, 3f, 64f, 2f, 1f, 8f, ev, mp, v => { SpinSteps = Math.Clamp((int)MathF.Round(v), 3, 64); RecomputePreview(); });
            AddScrub(rows, fieldX, ref y, fieldW, RowH, Gap, "Radius offset (mm)", $"{SpinRadiusOffsetMm:+0;-0;0}", FieldId.SpinRadiusOffsetMm, SpinRadiusOffsetMm, -500f, 500f, 10f, 1f, 50f, ev, mp, v => { SpinRadiusOffsetMm = MathF.Round(v); RecomputePreview(); });
            AddBtn(rows, box.x + Pad, ref y, contentW, RowH, Gap, SpinAutoWeld ? "Auto-weld 360°:  ON" : "Auto-weld 360°:  OFF", () => { SpinAutoWeld = !SpinAutoWeld; RecomputePreview(); }, ev, mp);
        }

        float errY = y;
        y += errH;
        float applyW = contentW * 0.62f;
        var applyRect = new Rect(box.x + Pad, y + 2f, applyW, FooterH);
        var cancelRect = new Rect(applyRect.xMax + 6f, y + 2f, contentW - applyW - 6f, FooterH);

        if (ev != null && ev.type == EventType.MouseDown && ev.button == 0)
        {
            if (closeRect.Contains(mp) || cancelRect.Contains(mp)) { Close(); ev.Use(); return; }
            if (applyRect.Contains(mp)) { CommitTyping(); pendingCommit = true; ev.Use(); }
        }

        // GL Background Pass
        if (ev?.type == EventType.Repaint && SprocketGlTheme.EnsureMaterial())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(box, SprocketGlTheme.Back);
                    SprocketGlTheme.DrawQuad(new Rect(box.x, box.y, W, HeaderH), SprocketGlTheme.Raised);
                    SprocketGlTheme.DrawRectOutline(box, SprocketGlTheme.Edge);
                    SprocketGlTheme.DrawCornerBrackets(box, SprocketGlTheme.Amber, 8f);

                    DrawButtonGl(closeRect, closeRect.Contains(mp), accent: false);
                    foreach (var row in rows)
                    {
                        if (row.IsButton)
                            DrawButtonGl(row.Rect, row.Rect.Contains(mp), accent: false);
                        else
                            DrawFieldGl(row.Rect, mp, row.Field, row.Norm);
                    }
                    DrawButtonGl(applyRect, applyRect.Contains(mp), accent: true);
                    DrawButtonGl(cancelRect, cancelRect.Contains(mp), accent: false);
                }
            }
            finally { GL.PopMatrix(); }
        }

        // IMGUI Text Pass
        SprocketGlTheme.WithCleanGuiColor(() =>
        {
            string title = mode switch
            {
                Mode.Tube => "TUBE / PIPE",
                Mode.Shell => "SHELL / OFFSET",
                Mode.WeldBead => "WELD BEAD",
                Mode.Spin => "SPIN / LATHE",
                _ => "CAD GENERATOR",
            };
            GUI.Label(new Rect(box.x + Pad, box.y + 3f, W - 44f, 20f), title, titleStyle!);
            GUI.Label(closeRect, "×", btnStyle!);

            string sub = previewMesh != null
                ? $"Preview · {previewMesh.Summary}"
                : "Adjust parameters — amber wireframe previews live";
            GUI.Label(new Rect(box.x + Pad, box.y + HeaderH + 1f, contentW, SubH), sub, subStyle!);

            foreach (var row in rows)
            {
                if (row.IsButton)
                    GUI.Label(row.Rect, row.Label, btnStyle!);
                else
                    DrawFieldLabels(box.x + Pad, row.Rect.y, labelW, row.Rect, row.Label, row.Field, row.ValueText);
            }

            if (!string.IsNullOrEmpty(notice))
                GUI.Label(new Rect(box.x + Pad, errY, contentW, errH), notice, noticeStyle!);

            GUI.Label(applyRect, "Generate (Ctrl+Z)", btnStyle!);
            GUI.Label(cancelRect, "Cancel", btnStyle!);
        });
    }

    static void AddBtn(
        List<(bool IsButton, string Label, string ValueText, Rect Rect, FieldId Field, float Norm)> rows,
        float x, ref float y, float w, float h, float gap,
        string label, Action onClick, Event? ev, Vector2 mp)
    {
        var r = new Rect(x, y, w, h);
        y += h + gap;
        rows.Add((true, label, "", r, FieldId.None, 0f));
        if (ev != null && ev.type == EventType.MouseDown && ev.button == 0 && r.Contains(mp))
        {
            CommitTyping();
            onClick();
            ev.Use();
        }
    }

    static void AddScrub(
        List<(bool IsButton, string Label, string ValueText, Rect Rect, FieldId Field, float Norm)> rows,
        float fieldX, ref float y, float fieldW, float h, float gap,
        string label, string valueText, FieldId id,
        float current, float min, float max,
        float normalStep, float fineStep, float coarseStep,
        Event? ev, Vector2 mp, Action<float> setter)
    {
        var field = new Rect(fieldX, y, fieldW, h);
        y += h + gap;
        rows.Add((false, label, valueText, field, id, ToolPopupMath.Normalized01(current, min, max)));
        HandleScrubber(ev, mp, id, field, current, min, max, normalStep, fineStep, coarseStep, setter);
    }

    static void DrawButtonGl(Rect r, bool hovered, bool accent)
    {
        Color fill = accent
            ? (hovered ? new Color(SprocketGlTheme.Amber.r, SprocketGlTheme.Amber.g, SprocketGlTheme.Amber.b, 0.55f) : SprocketGlTheme.AmberFill)
            : (hovered ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
        SprocketGlTheme.DrawQuad(r, fill);
        SprocketGlTheme.DrawRectOutline(r, (accent || hovered) ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);
    }

    static void DrawFieldGl(Rect field, Vector2 mp, FieldId id, float norm01)
    {
        var minus = new Rect(field.x, field.y, 22f, field.height);
        var plus = new Rect(field.xMax - 22f, field.y, 22f, field.height);
        SprocketGlTheme.DrawScrubber(
            field, norm01,
            hovered: field.Contains(mp),
            scrubbing: scrubbingField == id,
            typing: typingField == id,
            minusHover: minus.Contains(mp),
            plusHover: plus.Contains(mp));
    }

    static void DrawFieldLabels(float lx, float yPos, float lw, Rect field, string label, FieldId id, string display)
    {
        GUI.Label(new Rect(lx, yPos, lw, field.height), label, labelStyle!);
        GUI.Label(new Rect(field.x, yPos, 22f, field.height), "−", btnStyle!);
        GUI.Label(new Rect(field.xMax - 22f, yPos, 22f, field.height), "+", btnStyle!);
        string txt = typingField == id ? typingBuf.Text + "|" : display;
        GUI.Label(new Rect(field.x + 22f, yPos, field.width - 44f, field.height), txt, valueStyle!);
    }

    static void HandleScrubber(
        Event? ev, Vector2 mp, FieldId id, Rect field,
        float current, float min, float max,
        float normalStep, float fineStep, float coarseStep,
        Action<float> setter)
    {
        if (ev == null) return;
        var minus = new Rect(field.x, field.y, 22f, field.height);
        var plus = new Rect(field.xMax - 22f, field.y, 22f, field.height);
        var bar = new Rect(field.x + 22f, field.y, field.width - 44f, field.height);
        bool shift = ev.shift;
        bool ctrl = ev.control;

        if (ev.type == EventType.MouseDown && ev.button == 0)
        {
            if (minus.Contains(mp))
            {
                CommitTyping();
                setter(ToolPopupMath.StepFloat(current, normalStep, fineStep, coarseStep, shift, ctrl, -1, min, max));
                ev.Use();
            }
            else if (plus.Contains(mp))
            {
                CommitTyping();
                setter(ToolPopupMath.StepFloat(current, normalStep, fineStep, coarseStep, shift, ctrl, +1, min, max));
                ev.Use();
            }
            else if (bar.Contains(mp))
            {
                if (typingField != id) CommitTyping();
                scrubbingField = id;
                scrubStartX = mp.x;
                scrubStartVal = current;
                scrubMoved = false;
                ev.Use();
            }
        }
        else if (ev.type == EventType.MouseDrag && scrubbingField == id)
        {
            float dx = mp.x - scrubStartX;
            if (MathF.Abs(dx) > 3f) scrubMoved = true;
            if (scrubMoved)
            {
                float sens = normalStep * 0.15f;
                setter(ToolPopupMath.DragDelta(scrubStartVal, dx, sens, shift, min, max, fineStep));
            }
            ev.Use();
        }
        else if (ev.type == EventType.MouseUp && scrubbingField == id)
        {
            scrubbingField = FieldId.None;
            if (!scrubMoved)
            {
                typingField = id;
                typingBuf.Set(current.ToString("0.##", CultureInfo.InvariantCulture));
            }
            ev.Use();
        }
        else if (ev.type == EventType.ScrollWheel && field.Contains(mp))
        {
            CommitTyping();
            int dir = ev.delta.y < 0f ? +1 : -1;
            setter(ToolPopupMath.StepFloat(current, normalStep, fineStep, coarseStep, shift, ctrl, dir, min, max));
            ev.Use();
        }
    }

    static void PollTypingKeys()
    {
        var kb = Keyboard.current;
        if (kb == null) return;
        if (kb.escapeKey.wasPressedThisFrame) { typingField = FieldId.None; typingBuf.Clear(); return; }
        if (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame) { CommitTyping(); return; }
        if (kb.backspaceKey.wasPressedThisFrame) typingBuf.Backspace();
        if (kb.minusKey.wasPressedThisFrame || kb.numpadMinusKey.wasPressedThisFrame) typingBuf.ToggleSign();
        if (kb.periodKey.wasPressedThisFrame || kb.numpadPeriodKey.wasPressedThisFrame) typingBuf.AppendDot();

        if (kb.digit0Key.wasPressedThisFrame || kb.numpad0Key.wasPressedThisFrame) typingBuf.AppendDigit('0');
        if (kb.digit1Key.wasPressedThisFrame || kb.numpad1Key.wasPressedThisFrame) typingBuf.AppendDigit('1');
        if (kb.digit2Key.wasPressedThisFrame || kb.numpad2Key.wasPressedThisFrame) typingBuf.AppendDigit('2');
        if (kb.digit3Key.wasPressedThisFrame || kb.numpad3Key.wasPressedThisFrame) typingBuf.AppendDigit('3');
        if (kb.digit4Key.wasPressedThisFrame || kb.numpad4Key.wasPressedThisFrame) typingBuf.AppendDigit('4');
        if (kb.digit5Key.wasPressedThisFrame || kb.numpad5Key.wasPressedThisFrame) typingBuf.AppendDigit('5');
        if (kb.digit6Key.wasPressedThisFrame || kb.numpad6Key.wasPressedThisFrame) typingBuf.AppendDigit('6');
        if (kb.digit7Key.wasPressedThisFrame || kb.numpad7Key.wasPressedThisFrame) typingBuf.AppendDigit('7');
        if (kb.digit8Key.wasPressedThisFrame || kb.numpad8Key.wasPressedThisFrame) typingBuf.AppendDigit('8');
        if (kb.digit9Key.wasPressedThisFrame || kb.numpad9Key.wasPressedThisFrame) typingBuf.AppendDigit('9');
    }

    static void CommitTyping()
    {
        if (typingField == FieldId.None) return;
        var f = typingField;
        typingField = FieldId.None;
        bool previewChanged = true;
        switch (f)
        {
            case FieldId.TubeDiameter: if (typingBuf.TryParse(4f, 500f, out float td)) tubeDiameterMm = td; break;
            case FieldId.TubeSides: if (typingBuf.TryParse(4f, 16f, out float ts)) tubeSides = Math.Clamp((int)MathF.Round(ts), 4, 16); break;
            case FieldId.TubeFilletMm: if (typingBuf.TryParse(0f, 200f, out float tf)) tubeFilletMm = tf; break;
            case FieldId.TubeFilletSegs: if (typingBuf.TryParse(0f, 6f, out float tfs)) tubeFilletSegs = Math.Clamp((int)MathF.Round(tfs), 0, 6); break;
            case FieldId.TubeRotDeg: if (typingBuf.TryParse(-180f, 180f, out float tr)) tubeRotDeg = tr; break;
            case FieldId.TubeWallMm: if (typingBuf.TryParse(1f, 50f, out float tw)) tubeWallMm = Math.Clamp((int)MathF.Round(tw), 1, 50); previewChanged = false; break;

            case FieldId.ShellGapMm: if (typingBuf.TryParse(-500f, 500f, out float sg)) shellGapMm = sg; break;
            case FieldId.ShellRimMm: if (typingBuf.TryParse(2f, 250f, out float sr)) shellRimMm = sr; break;
            case FieldId.ShellThickMm: if (typingBuf.TryParse(1f, 200f, out float st)) shellThickMm = Math.Clamp((int)MathF.Round(st), 1, 200); previewChanged = false; break;

            case FieldId.WeldWidthMm: if (typingBuf.TryParse(4f, 80f, out float ww)) weldWidthMm = ww; break;
            case FieldId.WeldHeightMm: if (typingBuf.TryParse(1f, 35f, out float wh)) weldHeightMm = wh; break;
            case FieldId.WeldPitchMm: if (typingBuf.TryParse(4f, 40f, out float wp)) weldPitchMm = wp; break;
            case FieldId.WeldCrossSegs: if (typingBuf.TryParse(2f, 6f, out float wc)) weldCrossSegs = Math.Clamp((int)MathF.Round(wc), 2, 6); break;
            case FieldId.WeldThickMm: if (typingBuf.TryParse(1f, 20f, out float wt)) weldThickMm = Math.Clamp((int)MathF.Round(wt), 1, 20); previewChanged = false; break;

            case FieldId.SpinAngleDeg: if (typingBuf.TryParse(15f, 360f, out float sa)) SpinAngleDeg = sa; break;
            case FieldId.SpinSteps: if (typingBuf.TryParse(3f, 64f, out float ss)) SpinSteps = Math.Clamp((int)MathF.Round(ss), 3, 64); break;
            case FieldId.SpinRadiusOffsetMm: if (typingBuf.TryParse(-500f, 500f, out float sro)) SpinRadiusOffsetMm = sro; break;
        }
        typingBuf.Clear();
        if (previewChanged) RecomputePreview();
    }
}
