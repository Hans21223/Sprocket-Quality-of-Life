using System.Globalization;
using Sprocket.PlateMesh;
using Sprocket.Vehicles.PlateStructures.Design;
using UnityEngine;
using UnityEngine.InputSystem;
using Num = System.Numerics.Vector3;

namespace SprocketQoL;

/// Draggable Battle-Editor `SprocketGlTheme` floating popups + live 3D Amber wireframe preview for:
/// - `SHELL / OFFSET` (`StartShell`)
/// - `WELD BEAD` (`StartWeldBead`)
/// - `SPIN / LATHE` (`StartSpin` + `ApplySpinToMesh` helper for `ToolDragAssist`)
/// (`StartTube` routes directly to `PipeGizmoSession.Start(e)`.)
/// Pure `SprocketGlTheme` GL + `GUI.Label` + `Keyboard.current` `InlineNumberBuffer`.
/// Strictly `EventType.Repaint`-only in `Draw()` — ALL clicks, drags, scrubs, scrolls, and commits run in `Tick()`.
internal static class CadGeneratorSessions
{
    internal enum Mode
    {
        None = 0,
        Shell = 2,
        WeldBead = 3,
        Spin = 4,
    }

    enum FieldId
    {
        None = 0,
        ShellGapMm = 10,
        ShellRimMm = 11,
        ShellThickMm = 12,
        WeldWidthMm = 20,
        WeldHeightMm = 21,
        WeldPitchMm = 22,
        WeldCrossSegs = 23,
        WeldThickMm = 24,
        SpinAngleDeg = 30,
        SpinSteps = 31,
        SpinRadiusOffsetMm = 32,
    }

    sealed record HitBtn(Rect Rect, string Label, bool Accent, Action OnClick);
    sealed record HitScrub(
        Rect Row, Rect Field, Rect Minus, Rect Plus,
        string Label, string ValueText, FieldId Id, float Norm,
        float Current, float Min, float Max, float NormalStep, float FineStep, float CoarseStep,
        Action<float> Setter);

    static readonly string[] OutputNames = { "New Add-on", "In This Mesh" };
    static readonly string[] WeldStyleNames = { "Stacked-Dime", "Smooth Convex", "Concave Groove" };
    static readonly string[] LatheAxisNames = { "Part Y", "Part X", "Part Z", "Centerline X=0", "Active Edge" };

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

    static CadGenerators.GeneratedMesh? previewMesh;
    static readonly List<Vector3> previewVerts = new();
    static string notice = "";

    // Shell / Offset
    static float shellGapMm = 30f;
    static bool shellSolidifyRim = true;
    static float shellRimMm = 15f;
    static int shellThickMm = 15;
    static int shellOutputMode;

    // Weld Bead
    static CadGenerators.WeldBeadStyle weldStyle = CadGenerators.WeldBeadStyle.StackedDime;
    static float weldWidthMm = 18f;
    static float weldHeightMm = 5f;
    static float weldPitchMm = 10f;
    static int weldCrossSegs = 4;
    static int weldThickMm = 1;
    static int weldOutputMode;
    static bool weldFlipSide;
    static bool weldMirrorX;

    // Spin / Lathe (also exposed for ToolDragAssist)
    internal static CadGenerators.LatheAxis SpinAxis = CadGenerators.LatheAxis.PartY;
    internal static float SpinAngleDeg = 360f;
    internal static int SpinSteps = 16;
    internal static float SpinRadiusOffsetMm;
    internal static bool SpinAutoWeld = true;

    static bool pendingCommit;

    // Layout & interaction caches (rebuilt in Tick, read in Draw Repaint)
    static Vector2 popupPos = new(-1f, -1f);
    static Rect popupBox, headerRect, closeRect;
    static readonly List<HitBtn> hitBtns = new();
    static readonly List<HitScrub> hitScrubs = new();
    static bool draggingHeader;
    static Vector2 headerDragOffset;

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

    internal static void StartTube(PlateStructureEditor? e) => PipeGizmoSession.Start(e);
    internal static void StartShell(PlateStructureEditor? e) => Start(Mode.Shell, e);
    internal static void StartWeldBead(PlateStructureEditor? e) => Start(Mode.WeldBead, e);
    internal static void StartSpin(PlateStructureEditor? e) => Start(Mode.Spin, e);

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
        if (nextMode == Mode.WeldBead && view.SelectedEdges.Count == 0)
        {
            designer.Say("Weld Bead: select at least 1 edge chain in Edges mode first.");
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
        if (nextMode == Mode.WeldBead)
        {
            weldFlipSide = false;
            weldMirrorX = e.meshEditor.Symmetry;
        }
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
        hitBtns.Clear();
        hitScrubs.Clear();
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
                Mode.Shell => CadGenerators.ShellOffset(
                    snapPos, snapFaces, snapSelFaces,
                    shellGapMm / 1000f,
                    solidifyRim: shellOutputMode != 2 && shellSolidifyRim,
                    rimThicknessMeters: shellRimMm / 1000f).ExtractedMesh,
                Mode.WeldBead => CadGenerators.WeldBeadAlongEdges(
                    snapPos, snapFaces, snapEdges,
                    weldStyle, weldWidthMm / 1000f, weldHeightMm / 1000f,
                    weldPitchMm / 1000f, weldCrossSegs, weldFlipSide, weldMirrorX),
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

    static Vector2 MouseGuiPos()
    {
        if (Mouse.current is not { } m) return new Vector2(-1000f, -1000f);
        var p = m.position.ReadValue();
        return new Vector2(p.x, Screen.height - p.y);
    }

    // ---------- Tick(): ALL Input, Scrubbing, Dragging & Execution ----------

    internal static void Tick()
    {
        PointerOver = false;
        if (!Active) return;

        var designer = DesignEditor.Instance;
        if (designer == null || !designer.IsReady || designer.Session != sessionId || editorRef == null)
        {
            Close();
            return;
        }

        if (editorRef != null)
            MeshSelection.TryMeshFrame(editorRef, out meshToWorld);

        BuildLayout();

        var kb = Keyboard.current;
        if (typingField != FieldId.None)
        {
            PointerOver = true;
            InputShield.Claim();
            PollTypingKeys();
            return;
        }
        if (kb?.escapeKey.wasPressedThisFrame == true)
        {
            Close();
            return;
        }

        if (Mouse.current is { } mouse)
        {
            Vector2 mp = MouseGuiPos();
            bool over = popupBox.Contains(mp) || draggingHeader || scrubbingField != FieldId.None;
            PointerOver = over;
            if (over) InputShield.Claim();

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
                return;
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
                    return;
                }
                var sc = hitScrubs[idx];
                float dx = mp.x - scrubStartX;
                if (MathF.Abs(dx) > 3f) scrubMoved = true;
                if (scrubMoved)
                {
                    float sens = sc.NormalStep * 0.15f;
                    sc.Setter(ToolPopupMath.DragDelta(scrubStartVal, dx, sens, shift, sc.Min, sc.Max, sc.FineStep));
                }
                return;
            }

            if (popupBox.Contains(mp))
            {
                if (mouse.leftButton.wasPressedThisFrame)
                {
                    if (closeRect.Contains(mp)) { Close(); return; }
                    if (headerRect.Contains(mp))
                    {
                        draggingHeader = true;
                        headerDragOffset = mp - new Vector2(popupBox.x, popupBox.y);
                        return;
                    }
                    for (int i = 0; i < hitBtns.Count; i++)
                    {
                        if (hitBtns[i].Rect.Contains(mp))
                        {
                            CommitTyping();
                            hitBtns[i].OnClick();
                            break;
                        }
                    }
                    for (int i = 0; i < hitScrubs.Count; i++)
                    {
                        var sc = hitScrubs[i];
                        if (!sc.Field.Contains(mp)) continue;
                        if (sc.Minus.Contains(mp))
                        {
                            CommitTyping();
                            sc.Setter(ToolPopupMath.StepFloat(sc.Current, sc.NormalStep, sc.FineStep, sc.CoarseStep, shift, ctrl, -1, sc.Min, sc.Max));
                        }
                        else if (sc.Plus.Contains(mp))
                        {
                            CommitTyping();
                            sc.Setter(ToolPopupMath.StepFloat(sc.Current, sc.NormalStep, sc.FineStep, sc.CoarseStep, shift, ctrl, +1, sc.Min, sc.Max));
                        }
                        else
                        {
                            if (typingField != sc.Id) CommitTyping();
                            scrubbingField = sc.Id;
                            scrubStartX = mp.x;
                            scrubStartVal = sc.Current;
                            scrubMoved = false;
                        }
                        break;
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
                        CommitTyping();
                        sc.Setter(ToolPopupMath.StepFloat(sc.Current, sc.NormalStep, sc.FineStep, sc.CoarseStep, shift, ctrl, dir, sc.Min, sc.Max));
                        break;
                    }
                }
            }
        }

        if (!pendingCommit) return;
        pendingCommit = false;
        CommitInTick(designer, editorRef!);
    }

    static void BuildLayout()
    {
        hitBtns.Clear();
        hitScrubs.Clear();

        const float W = 328f, Pad = 10f, HeaderH = 26f, SubH = 18f, RowH = 24f, Gap = 5f, FooterH = 28f;
        int rowCount = mode switch
        {
            Mode.Shell => 5,
            Mode.WeldBead => 9,
            Mode.Spin => 5,
            _ => 4,
        };
        float errH = string.IsNullOrEmpty(notice) ? 0f : 28f;
        float H = HeaderH + SubH + Pad + rowCount * (RowH + Gap) + errH + FooterH + Pad;

        if (popupPos.x < 0f || popupPos.y < 0f)
            popupPos = new Vector2(Screen.width - W - 26f, MathF.Max(64f, (Screen.height - H) * 0.36f));
        popupPos.x = Math.Clamp(popupPos.x, 8f, MathF.Max(8f, Screen.width - W - 8f));
        popupPos.y = Math.Clamp(popupPos.y, 8f, MathF.Max(8f, Screen.height - H - 8f));

        popupBox = new Rect(popupPos.x, popupPos.y, W, H);
        headerRect = new Rect(popupBox.x, popupBox.y, W - 28f, HeaderH);
        closeRect = new Rect(popupBox.xMax - 26f, popupBox.y + 2f, 24f, 22f);

        float y = popupBox.y + HeaderH + SubH + 4f;
        float contentW = W - Pad * 2f;
        float labelW = 114f;
        float fieldX = popupBox.x + Pad + labelW;
        float fieldW = contentW - labelW;

        void AddBtn(string label, Action onClick)
        {
            hitBtns.Add(new HitBtn(new Rect(popupBox.x + Pad, y, contentW, RowH), label, false, onClick));
            y += RowH + Gap;
        }

        void AddScrub(string label, string valText, FieldId id, float cur, float min, float max, float nStep, float fStep, float cStep, Action<float> setter)
        {
            var row = new Rect(popupBox.x + Pad, y, contentW, RowH);
            var field = new Rect(fieldX, y, fieldW, RowH);
            var minus = new Rect(field.x, field.y, 22f, field.height);
            var plus = new Rect(field.xMax - 22f, field.y, 22f, field.height);
            hitScrubs.Add(new HitScrub(row, field, minus, plus, label, valText, id,
                ToolPopupMath.Normalized01(cur, min, max), cur, min, max, nStep, fStep, cStep, setter));
            y += RowH + Gap;
        }

        if (mode == Mode.Shell)
        {
            string shellOutLabel = shellOutputMode == 0 ? "New Add-on" : shellOutputMode == 1 ? "In This Mesh" : "Shrink/Fatten";
            AddBtn($"Output:  ‹  {shellOutLabel}  ›", () => { shellOutputMode = (shellOutputMode + 1) % 3; RecomputePreview(); });
            AddScrub("Gap / Offset (mm)", $"{shellGapMm:+0;-0;0}", FieldId.ShellGapMm, shellGapMm, -500f, 500f, 5f, 1f, 25f, v => { shellGapMm = MathF.Round(v); RecomputePreview(); });
            AddBtn(shellSolidifyRim ? "Solidify rim walls:  ON" : "Solidify rim walls:  OFF", () => { shellSolidifyRim = !shellSolidifyRim; RecomputePreview(); });
            AddScrub("Rim depth (mm)", $"{shellRimMm:0}", FieldId.ShellRimMm, shellRimMm, 2f, 250f, 5f, 1f, 20f, v => { shellRimMm = MathF.Round(v); RecomputePreview(); });
            AddScrub("Plate thick (mm)", $"{shellThickMm}", FieldId.ShellThickMm, shellThickMm, 1f, 200f, 5f, 1f, 20f, v => { shellThickMm = Math.Clamp((int)MathF.Round(v), 1, 200); });
        }
        else if (mode == Mode.WeldBead)
        {
            AddBtn($"Output:  ‹  {OutputNames[weldOutputMode]}  ›", () => { weldOutputMode = (weldOutputMode + 1) % 2; RecomputePreview(); });
            AddBtn($"Style:  ‹  {WeldStyleNames[(int)weldStyle]}  ›", () => { weldStyle = (CadGenerators.WeldBeadStyle)(((int)weldStyle + 1) % WeldStyleNames.Length); RecomputePreview(); });
            AddScrub("Width (mm)", $"{weldWidthMm:0.#}", FieldId.WeldWidthMm, weldWidthMm, 4f, 80f, 2f, 0.5f, 5f, v => { weldWidthMm = MathF.Round(v * 2f) * 0.5f; RecomputePreview(); });
            AddScrub("Height (mm)", $"{weldHeightMm:0.#}", FieldId.WeldHeightMm, weldHeightMm, 1f, 35f, 1f, 0.5f, 5f, v => { weldHeightMm = MathF.Round(v * 2f) * 0.5f; RecomputePreview(); });
            AddScrub("Ripple pitch (mm)", $"{weldPitchMm:0}", FieldId.WeldPitchMm, weldPitchMm, 4f, 40f, 2f, 1f, 5f, v => { weldPitchMm = MathF.Round(v); RecomputePreview(); });
            AddScrub("Cross segs", weldCrossSegs.ToString(CultureInfo.InvariantCulture), FieldId.WeldCrossSegs, weldCrossSegs, 2f, 6f, 1f, 1f, 1f, v => { weldCrossSegs = Math.Clamp((int)MathF.Round(v), 2, 6); RecomputePreview(); });
            AddScrub("Thick (mm)", $"{weldThickMm}", FieldId.WeldThickMm, weldThickMm, 1f, 20f, 1f, 1f, 5f, v => { weldThickMm = Math.Clamp((int)MathF.Round(v), 1, 20); });
            AddBtn(weldFlipSide ? "Side:  ‹  Flipped  ›" : "Side:  ‹  Outward  ›", () => { weldFlipSide = !weldFlipSide; RecomputePreview(); });
            AddBtn(weldMirrorX ? "Mirror X:  ON" : "Mirror X:  OFF", () => { weldMirrorX = !weldMirrorX; RecomputePreview(); });
        }
        else if (mode == Mode.Spin)
        {
            AddBtn($"Axis:  ‹  {LatheAxisNames[(int)SpinAxis]}  ›", () => { SpinAxis = (CadGenerators.LatheAxis)(((int)SpinAxis + 1) % LatheAxisNames.Length); RecomputePreview(); });
            AddScrub("Angle (°)", $"{SpinAngleDeg:0}°", FieldId.SpinAngleDeg, SpinAngleDeg, 15f, 360f, 15f, 1f, 45f, v => { SpinAngleDeg = MathF.Round(v); RecomputePreview(); });
            AddScrub("Steps", SpinSteps.ToString(CultureInfo.InvariantCulture), FieldId.SpinSteps, SpinSteps, 3f, 64f, 2f, 1f, 8f, v => { SpinSteps = Math.Clamp((int)MathF.Round(v), 3, 64); RecomputePreview(); });
            AddScrub("Radius offset (mm)", $"{SpinRadiusOffsetMm:+0;-0;0}", FieldId.SpinRadiusOffsetMm, SpinRadiusOffsetMm, -500f, 500f, 10f, 1f, 50f, v => { SpinRadiusOffsetMm = MathF.Round(v); RecomputePreview(); });
            AddBtn(SpinAutoWeld ? "Auto-weld 360°:  ON" : "Auto-weld 360°:  OFF", () => { SpinAutoWeld = !SpinAutoWeld; RecomputePreview(); });
        }

        y += errH;
        float applyW = contentW * 0.62f;
        hitBtns.Add(new HitBtn(new Rect(popupBox.x + Pad, y + 2f, applyW, FooterH), "Generate (Ctrl+Z)", true, () => pendingCommit = true));
        hitBtns.Add(new HitBtn(new Rect(popupBox.x + Pad + applyW + 6f, y + 2f, contentW - applyW - 6f, FooterH), "Cancel", false, Close));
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
            Mode.Shell => shellOutputMode == 0,
            Mode.WeldBead => weldOutputMode == 0,
            _ => false,
        };

        if (asNewAddon)
        {
            int thickMm = activeMode switch
            {
                Mode.Shell => Math.Clamp(shellThickMm, 1, 200),
                Mode.WeldBead => Math.Clamp(weldThickMm, 1, 20),
                _ => 5,
            };
            float smoothAngle = activeMode switch
            {
                Mode.WeldBead => weldStyle == CadGenerators.WeldBeadStyle.SmoothConvex ? 60f : 35f,
                _ => 30f,
            };
            string opName = activeMode switch
            {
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

        string title = activeMode switch
        {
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

    // ---------- Pure EventType.Repaint OnGUI Rendering ----------

    static void EnsureStyles()
    {
        titleStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 12, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft, normal = { textColor = SprocketGlTheme.Amber } };
        subStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 10, alignment = TextAnchor.MiddleLeft, normal = { textColor = SprocketGlTheme.Dim } };
        labelStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, alignment = TextAnchor.MiddleLeft, normal = { textColor = SprocketGlTheme.Ink } };
        valueStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, normal = { textColor = SprocketGlTheme.Ink } };
        btnStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, normal = { textColor = SprocketGlTheme.Ink } };
        noticeStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 10, alignment = TextAnchor.MiddleLeft, wordWrap = true, normal = { textColor = SprocketGlTheme.Error } };
    }

    internal static void Draw()
    {
        if (!Active || Event.current?.type != EventType.Repaint) return;
        if (previewMesh != null && previewVerts.Count > 0 && Camera.main is { } cam)
        {
            var tint = new Color(SprocketGlTheme.Amber.r, SprocketGlTheme.Amber.g, SprocketGlTheme.Amber.b, 0.85f);
            GeometryPreview.DrawWire(cam, previewVerts, previewMesh.Faces, meshToWorld, tint, maxEdges: 18_000);
        }

        EnsureStyles();
        Vector2 mp = MouseGuiPos();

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

                    DrawButtonGl(closeRect, closeRect.Contains(mp), accent: false);
                    for (int i = 0; i < hitBtns.Count; i++)
                        DrawButtonGl(hitBtns[i].Rect, hitBtns[i].Rect.Contains(mp), hitBtns[i].Accent);
                    for (int i = 0; i < hitScrubs.Count; i++)
                    {
                        var sc = hitScrubs[i];
                        SprocketGlTheme.DrawScrubber(
                            sc.Field, sc.Norm,
                            hovered: sc.Field.Contains(mp),
                            scrubbing: scrubbingField == sc.Id,
                            typing: typingField == sc.Id,
                            minusHover: sc.Minus.Contains(mp),
                            plusHover: sc.Plus.Contains(mp));
                    }
                }
            }
            finally { GL.PopMatrix(); }
        }

        SprocketGlTheme.WithCleanGuiColor(() =>
        {
            const float Pad = 10f;
            string title = mode switch
            {
                Mode.Shell => "SHELL / OFFSET",
                Mode.WeldBead => "WELD BEAD",
                Mode.Spin => "SPIN / LATHE",
                _ => "CAD GENERATOR",
            };
            GUI.Label(new Rect(popupBox.x + Pad, popupBox.y + 3f, popupBox.width - 44f, 20f), title, titleStyle!);
            GUI.Label(closeRect, "×", btnStyle!);

            string sub = previewMesh != null
                ? $"Preview · {previewMesh.Summary}"
                : "Adjust parameters — amber wireframe previews live";
            GUI.Label(new Rect(popupBox.x + Pad, popupBox.y + 27f, popupBox.width - Pad * 2f, 18f), sub, subStyle!);

            for (int i = 0; i < hitBtns.Count; i++)
                GUI.Label(hitBtns[i].Rect, hitBtns[i].Label, btnStyle!);

            for (int i = 0; i < hitScrubs.Count; i++)
            {
                var sc = hitScrubs[i];
                GUI.Label(new Rect(sc.Row.x, sc.Row.y, 114f, sc.Row.height), sc.Label, labelStyle!);
                GUI.Label(sc.Minus, "−", btnStyle!);
                GUI.Label(sc.Plus, "+", btnStyle!);
                string txt = typingField == sc.Id ? typingBuf.Text + "|" : sc.ValueText;
                GUI.Label(new Rect(sc.Field.x + 22f, sc.Field.y, sc.Field.width - 44f, sc.Field.height), txt, valueStyle!);
            }

            if (!string.IsNullOrEmpty(notice))
                GUI.Label(new Rect(popupBox.x + Pad, popupBox.yMax - 64f, popupBox.width - Pad * 2f, 26f), notice, noticeStyle!);
        });
    }

    static void DrawButtonGl(Rect r, bool hovered, bool accent)
    {
        Color fill = accent
            ? (hovered ? new Color(SprocketGlTheme.Amber.r, SprocketGlTheme.Amber.g, SprocketGlTheme.Amber.b, 0.55f) : SprocketGlTheme.AmberFill)
            : (hovered ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
        SprocketGlTheme.DrawQuad(r, fill);
        SprocketGlTheme.DrawRectOutline(r, (accent || hovered) ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);
    }

    static void PollTypingKeys()
    {
        var kb = Keyboard.current;
        if (kb == null) return;
        if (kb.escapeKey.wasPressedThisFrame) { typingField = FieldId.None; typingBuf.Clear(); return; }
        if (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame) { CommitTyping(); return; }
        ToolDragAssist.FeedKeyboardToBuffer(kb, typingBuf);
    }

    static void CommitTyping()
    {
        if (typingField == FieldId.None) return;
        var f = typingField;
        typingField = FieldId.None;
        bool previewChanged = true;
        switch (f)
        {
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
