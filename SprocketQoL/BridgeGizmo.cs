using Sprocket.Vehicles.PlateStructures.Design;
using UnityEngine;
using UnityEngine.InputSystem;
using Num = System.Numerics.Vector3;

namespace SprocketQoL;

/// Interactive 3D Viewport Curve Gizmo for Bridge 3.0.
/// Active whenever `ToolDragAssist.ActivePopupTool == ToolId.Bridge` and `MeshTools.LastBridgeFrame` is available.
/// Renders a 2px Amber 3D spine curve, a ◆ Center Arch Handle (3D drag with N/X/Y/Z axis locks, Shift fine, RMB reset),
/// and ● Start/End Hinge Angle Levers (with automatic screen-space anti-overlap offset on short spans).
/// Drives 60+ FPS live shaded clay deformation via `MeshTools.TryDeformBridgeInPlace` while dragging and commits
/// one clean undo step via `ToolDragAssist.CommitExternalBridgeChange(e)` on mouse release.
internal static class BridgeGizmo
{
    enum HandleKind { None = 0, Arch = 1, StartAngle = 2, EndAngle = 3 }
    enum AxisLock { Free = 0, Normal = 1, X = 2, Y = 3, Z = 4 }

    const float HitRadiusPx = 14f;
    const float ShortSpanPx = 55f;

    static HandleKind hovered = HandleKind.None;
    static HandleKind active = HandleKind.None;
    static AxisLock axisLock = AxisLock.Free;

    static Vector2 dragStartMouse;
    static float dragStartArchMm, dragStartSweepMm, dragStartLean;
    static float dragStartAngle;
    static Vector3 dragPlanePointWorld;
    static Vector3 dragPlaneNormalWorld;
    static Vector3 dragStartHitWorld;
    static bool dragModified;

    static GUIStyle? badgeStyle, tipStyle;

    internal static bool Dragging => active != HandleKind.None;
    internal static bool PointerOver { get; private set; }

    internal static void Cancel()
    {
        active = HandleKind.None;
        hovered = HandleKind.None;
        axisLock = AxisLock.Free;
        PointerOver = false;
        dragModified = false;
    }

    static bool TryContext(out PlateStructureEditor editor, out BridgeLoft.StripFrame frame, out Matrix4x4 localToWorld, out Camera cam)
    {
        editor = null!;
        frame = null!;
        localToWorld = Matrix4x4.identity;
        cam = null!;
        if (ToolDragAssist.ActivePopupTool != ToolId.Bridge) return false;
        if (Hotkeys.Current is not { } e || MeshTools.LastBridgeFrame is not { } f) return false;
        if (!MeshSelection.TryMeshFrame(e, out localToWorld)) return false;
        if (Camera.main is not { } c) return false;
        editor = e;
        frame = f;
        cam = c;
        return true;
    }

    static Vector3 ToUnity(Num v) => new(v.X, v.Y, v.Z);
    static Num ToNum(Vector3 v) => new(v.x, v.y, v.z);

    static bool ProjectGui(Camera cam, Vector3 world, out Vector2 gui)
    {
        var p = cam.WorldToScreenPoint(world);
        if (p.z <= cam.nearClipPlane * 1.01f || !float.IsFinite(p.x) || !float.IsFinite(p.y))
        {
            gui = Vector2.zero;
            return false;
        }
        gui = new Vector2(p.x, Screen.height - p.y);
        return true;
    }

    static Vector3 ArchLocal(BridgeLoft.StripFrame frame)
    {
        float archM = MeshTools.BridgeArchMm / 1000f;
        float sweepM = MeshTools.BridgeSweepMm / 1000f;
        float leanM = (MeshTools.BridgeLean / 100f) * Math.Max(0.05f, frame.Gap * 0.35f);
        var p = frame.Center + frame.Normal * archM + frame.Right * sweepM + frame.Span * leanM;
        return ToUnity(p);
    }

    static void ComputeHandleScreenPositions(
        Camera cam, Matrix4x4 ltw, BridgeLoft.StripFrame frame,
        out bool archOk, out Vector2 archGui,
        out bool startOk, out Vector2 startGui, out Vector2 startPivotGui,
        out bool endOk, out Vector2 endGui, out Vector2 endPivotGui)
    {
        Vector3 archW = ltw.MultiplyPoint3x4(ArchLocal(frame));
        Vector3 startPivotW = ltw.MultiplyPoint3x4(ToUnity(frame.StartPivot));
        Vector3 endPivotW = ltw.MultiplyPoint3x4(ToUnity(frame.EndPivot));

        float leverLen = Math.Clamp(frame.Gap * 0.28f, 0.06f, 0.45f);
        float aRad = MeshTools.BridgeStartAngle * MathF.PI / 180f;
        float bRad = MeshTools.BridgeEndAngle * MathF.PI / 180f;

        Num startDir = frame.Span * MathF.Cos(aRad) + frame.Normal * MathF.Sin(aRad);
        Num endDir = -frame.Span * MathF.Cos(bRad) + frame.Normal * MathF.Sin(bRad);

        Vector3 startTipW = ltw.MultiplyPoint3x4(ToUnity(frame.StartPivot + startDir * leverLen));
        Vector3 endTipW = ltw.MultiplyPoint3x4(ToUnity(frame.EndPivot + endDir * leverLen));

        archOk = ProjectGui(cam, archW, out archGui);
        bool spOk = ProjectGui(cam, startPivotW, out startPivotGui);
        bool epOk = ProjectGui(cam, endPivotW, out endPivotGui);
        startGui = Vector2.zero;
        endGui = Vector2.zero;
        startOk = spOk && ProjectGui(cam, startTipW, out startGui);
        endOk = epOk && ProjectGui(cam, endTipW, out endGui);

        // Anti-overlap offset on short bridges (< 55 px span on screen)
        if (spOk && epOk)
        {
            Vector2 span2 = endPivotGui - startPivotGui;
            float spanPx = span2.magnitude;
            if (spanPx < ShortSpanPx)
            {
                Vector2 dir = spanPx > 1f ? span2 / spanPx : Vector2.right;
                float push = (ShortSpanPx - spanPx) * 0.6f + 16f;
                if (startOk && (startGui - archGui).magnitude < 26f)
                    startGui = startPivotGui - dir * push + new Vector2(0f, -14f);
                if (endOk && (endGui - archGui).magnitude < 26f)
                    endGui = endPivotGui + dir * push + new Vector2(0f, -14f);
            }
        }
    }

    static bool RayPlane(Camera cam, Vector2 mouseScreenUnity, Vector3 planePoint, Vector3 planeNormal, out Vector3 hit)
    {
        var ray = cam.ScreenPointToRay(new Vector3(mouseScreenUnity.x, mouseScreenUnity.y, 0f));
        float denom = Vector3.Dot(ray.direction, planeNormal);
        if (MathF.Abs(denom) < 1e-5f) { hit = planePoint; return false; }
        float t = Vector3.Dot(planePoint - ray.origin, planeNormal) / denom;
        if (t <= 0f || !float.IsFinite(t)) { hit = planePoint; return false; }
        hit = ray.origin + ray.direction * t;
        return true;
    }

    internal static void Tick()
    {
        if (!TryContext(out var editor, out var frame, out var ltw, out var cam) || Mouse.current is not { } mouse)
        {
            if (Dragging || PointerOver) Cancel();
            return;
        }

        var mp = mouse.position.ReadValue();
        var mouseGui = new Vector2(mp.x, Screen.height - mp.y);

        ComputeHandleScreenPositions(cam, ltw, frame,
            out bool archOk, out var archGui,
            out bool startOk, out var startGui, out var startPivotGui,
            out bool endOk, out var endGui, out var endPivotGui);

        // Hover hit-test with clear priority: Arch > Start > End
        HandleKind hit = HandleKind.None;
        float best = HitRadiusPx;
        if (archOk)
        {
            float d = (mouseGui - archGui).magnitude;
            if (d <= best) { best = d; hit = HandleKind.Arch; }
        }
        if (startOk)
        {
            float d = (mouseGui - startGui).magnitude;
            if (d <= best) { best = d; hit = HandleKind.StartAngle; }
        }
        if (endOk)
        {
            float d = (mouseGui - endGui).magnitude;
            if (d <= best) { best = d; hit = HandleKind.EndAngle; }
        }

        hovered = hit;
        PointerOver = hit != HandleKind.None || Dragging;

        var kb = Keyboard.current;

        if (!Dragging)
        {
            if (hit == HandleKind.None) return;
            InputShield.Claim();

            // RMB on handle resets that parameter to 0 and commits cleanly
            if (mouse.rightButton.wasPressedThisFrame)
            {
                if (hit == HandleKind.Arch)
                {
                    MeshTools.BridgeArchMm = 0f;
                    MeshTools.BridgeSweepMm = 0f;
                    MeshTools.BridgeLean = 0f;
                }
                else if (hit == HandleKind.StartAngle)
                {
                    MeshTools.BridgeStartAngle = 0f;
                }
                else if (hit == HandleKind.EndAngle)
                {
                    MeshTools.BridgeEndAngle = 0f;
                }
                if (editor.meshEditor?.Mesh?.EditMesh is { } m)
                    MeshTools.TryDeformBridgeInPlace(m);
                ToolDragAssist.CommitExternalBridgeChange(editor);
                return;
            }

            if (mouse.leftButton.wasPressedThisFrame)
            {
                active = hit;
                axisLock = AxisLock.Free;
                dragStartMouse = mouseGui;
                dragStartArchMm = MeshTools.BridgeArchMm;
                dragStartSweepMm = MeshTools.BridgeSweepMm;
                dragStartLean = MeshTools.BridgeLean;
                dragStartAngle = hit == HandleKind.StartAngle ? MeshTools.BridgeStartAngle : MeshTools.BridgeEndAngle;
                dragModified = false;

                dragPlanePointWorld = ltw.MultiplyPoint3x4(ArchLocal(frame));
                dragPlaneNormalWorld = cam.transform.forward;
                if (!RayPlane(cam, mp, dragPlanePointWorld, dragPlaneNormalWorld, out dragStartHitWorld))
                    dragStartHitWorld = dragPlanePointWorld;
            }
            return;
        }

        // Active drag
        InputShield.Claim();

        if (kb?.escapeKey.wasPressedThisFrame == true)
        {
            // Restore pre-drag values
            MeshTools.BridgeArchMm = dragStartArchMm;
            MeshTools.BridgeSweepMm = dragStartSweepMm;
            MeshTools.BridgeLean = dragStartLean;
            if (active == HandleKind.StartAngle) MeshTools.BridgeStartAngle = dragStartAngle;
            else if (active == HandleKind.EndAngle) MeshTools.BridgeEndAngle = dragStartAngle;
            if (editor.meshEditor?.Mesh?.EditMesh is { } live)
                MeshTools.TryDeformBridgeInPlace(live);
            Cancel();
            return;
        }

        // Axis lock hotkeys while dragging Arch handle
        if (active == HandleKind.Arch && kb != null)
        {
            if (kb.nKey.wasPressedThisFrame) axisLock = axisLock == AxisLock.Normal ? AxisLock.Free : AxisLock.Normal;
            else if (kb.xKey.wasPressedThisFrame) axisLock = axisLock == AxisLock.X ? AxisLock.Free : AxisLock.X;
            else if (kb.yKey.wasPressedThisFrame) axisLock = axisLock == AxisLock.Y ? AxisLock.Free : AxisLock.Y;
            else if (kb.zKey.wasPressedThisFrame) axisLock = axisLock == AxisLock.Z ? AxisLock.Free : AxisLock.Z;
        }

        bool fine = kb?.shiftKey.isPressed == true;
        float mult = fine ? 0.2f : 1f;
        bool changed = false;

        if (active == HandleKind.Arch)
        {
            if (RayPlane(cam, mp, dragPlanePointWorld, dragPlaneNormalWorld, out var hitWorld))
            {
                Vector3 worldDelta = (hitWorld - dragStartHitWorld) * mult;
                Matrix4x4 wtl = ltw.inverse;
                Vector3 localDeltaU = wtl.MultiplyVector(worldDelta);

                if (axisLock == AxisLock.X) localDeltaU = new Vector3(localDeltaU.x, 0f, 0f);
                else if (axisLock == AxisLock.Y) localDeltaU = new Vector3(0f, localDeltaU.y, 0f);
                else if (axisLock == AxisLock.Z) localDeltaU = new Vector3(0f, 0f, localDeltaU.z);

                Num ld = ToNum(localDeltaU);
                float dNormalMm = Num.Dot(ld, frame.Normal) * 1000f;
                float dRightMm = axisLock == AxisLock.Normal ? 0f : Num.Dot(ld, frame.Right) * 1000f;
                float dSpanFrac = axisLock == AxisLock.Normal ? 0f : (Num.Dot(ld, frame.Span) / Math.Max(0.05f, frame.Gap * 0.35f)) * 100f;

                float nextArch = Math.Clamp(MathF.Round((dragStartArchMm + dNormalMm) * 2f) / 2f, -500f, 500f);
                float nextSweep = Math.Clamp(MathF.Round((dragStartSweepMm + dRightMm) * 2f) / 2f, -500f, 500f);
                float nextLean = Math.Clamp(MathF.Round(dragStartLean + dSpanFrac), -100f, 100f);

                if (MathF.Abs(nextArch - MeshTools.BridgeArchMm) > 1e-3f
                    || MathF.Abs(nextSweep - MeshTools.BridgeSweepMm) > 1e-3f
                    || MathF.Abs(nextLean - MeshTools.BridgeLean) > 1e-3f)
                {
                    MeshTools.BridgeArchMm = nextArch;
                    MeshTools.BridgeSweepMm = nextSweep;
                    MeshTools.BridgeLean = nextLean;
                    changed = true;
                }
            }
        }
        else if (active is HandleKind.StartAngle or HandleKind.EndAngle)
        {
            // Project screen normal direction so dragging outward increases angle (+), inward decreases (-)
            Vector3 pivotW = ltw.MultiplyPoint3x4(ToUnity(active == HandleKind.StartAngle ? frame.StartPivot : frame.EndPivot));
            Vector3 normTipW = ltw.MultiplyPoint3x4(ToUnity((active == HandleKind.StartAngle ? frame.StartPivot : frame.EndPivot) + frame.Normal * Math.Max(0.1f, frame.Gap * 0.25f)));
            Vector2 axis2 = Vector2.down;
            if (ProjectGui(cam, pivotW, out var p0) && ProjectGui(cam, normTipW, out var p1) && (p1 - p0).magnitude > 4f)
                axis2 = (p1 - p0).normalized;

            float projPx = Vector2.Dot(mouseGui - dragStartMouse, axis2);
            float nextDeg = Math.Clamp(MathF.Round((dragStartAngle + projPx * 0.6f * mult) * 2f) / 2f, -90f, 90f);
            if (active == HandleKind.StartAngle && MathF.Abs(nextDeg - MeshTools.BridgeStartAngle) > 1e-3f)
            {
                MeshTools.BridgeStartAngle = nextDeg;
                changed = true;
            }
            else if (active == HandleKind.EndAngle && MathF.Abs(nextDeg - MeshTools.BridgeEndAngle) > 1e-3f)
            {
                MeshTools.BridgeEndAngle = nextDeg;
                changed = true;
            }
        }

        if (changed)
        {
            dragModified = true;
            if (editor.meshEditor?.Mesh?.EditMesh is { } live)
                MeshTools.TryDeformBridgeInPlace(live);
        }

        if (mouse.leftButton.wasReleasedThisFrame || !mouse.leftButton.isPressed)
        {
            bool commit = dragModified;
            active = HandleKind.None;
            axisLock = AxisLock.Free;
            dragModified = false;
            if (commit)
                ToolDragAssist.CommitExternalBridgeChange(editor);
        }
    }

    static void DrawDiamond(Vector2 c, float r, Color fill, Color border)
    {
        GL.Begin(GL.TRIANGLES);
        GL.Color(fill);
        GL.Vertex3(c.x, c.y - r, 0); GL.Vertex3(c.x + r, c.y, 0); GL.Vertex3(c.x, c.y + r, 0);
        GL.Vertex3(c.x, c.y - r, 0); GL.Vertex3(c.x, c.y + r, 0); GL.Vertex3(c.x - r, c.y, 0);
        GL.End();

        GL.Begin(GL.LINES);
        GL.Color(border);
        GL.Vertex3(c.x, c.y - r, 0); GL.Vertex3(c.x + r, c.y, 0);
        GL.Vertex3(c.x + r, c.y, 0); GL.Vertex3(c.x, c.y + r, 0);
        GL.Vertex3(c.x, c.y + r, 0); GL.Vertex3(c.x - r, c.y, 0);
        GL.Vertex3(c.x - r, c.y, 0); GL.Vertex3(c.x, c.y - r, 0);
        GL.End();
    }

    static void DrawThickLine(Vector2 a, Vector2 b, Color color)
    {
        Vector2 d = b - a;
        Vector2 perp = d.sqrMagnitude > 1e-4f ? new Vector2(-d.y, d.x).normalized * 0.6f : Vector2.up * 0.6f;
        GL.Begin(GL.LINES);
        GL.Color(color);
        GL.Vertex3(a.x, a.y, 0); GL.Vertex3(b.x, b.y, 0);
        GL.Vertex3(a.x + perp.x, a.y + perp.y, 0); GL.Vertex3(b.x + perp.x, b.y + perp.y, 0);
        GL.Vertex3(a.x - perp.x, a.y - perp.y, 0); GL.Vertex3(b.x - perp.x, b.y - perp.y, 0);
        GL.End();
    }

    static void DrawDashedLine(Vector2 a, Vector2 b, Color color, float dash = 6f)
    {
        float len = (b - a).magnitude;
        if (len < 2f) return;
        Vector2 dir = (b - a) / len;
        GL.Begin(GL.LINES);
        GL.Color(color);
        for (float t = 0f; t < len; t += dash * 2f)
        {
            float t1 = Math.Min(len, t + dash);
            Vector2 p0 = a + dir * t, p1 = a + dir * t1;
            GL.Vertex3(p0.x, p0.y, 0); GL.Vertex3(p1.x, p1.y, 0);
        }
        GL.End();
    }

    static void EnsureStyles()
    {
        badgeStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
        badgeStyle.normal.textColor = SprocketGlTheme.Ink;
        tipStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, alignment = TextAnchor.MiddleCenter };
        tipStyle.normal.textColor = SprocketGlTheme.Dim;
    }

    internal static void Draw()
    {
        if (!TryContext(out _, out var frame, out var ltw, out var cam)) return;
        EnsureStyles();

        ComputeHandleScreenPositions(cam, ltw, frame,
            out bool archOk, out var archGui,
            out bool startOk, out var startGui, out var startPivotGui,
            out bool endOk, out var endGui, out var endPivotGui);

        if (Event.current?.type == EventType.Repaint && SprocketGlTheme.EnsureMaterial())
        {
            bool pushed = false;
            try
            {
                GL.PushMatrix(); pushed = true;
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    // 2px Amber 3D spine curve projected across the bridged strip
                    Num p0 = frame.StartPivot;
                    Num p3 = frame.EndPivot;
                    Num midCtrl = ToNum(ArchLocal(frame));
                    float aRad = MeshTools.BridgeStartAngle * MathF.PI / 180f;
                    float bRad = MeshTools.BridgeEndAngle * MathF.PI / 180f;
                    float tangLen = Math.Max(0.05f, frame.Gap * 0.4f);
                    Num t0 = (frame.Span * MathF.Cos(aRad) + frame.Normal * MathF.Sin(aRad)) * tangLen;
                    Num t1 = (-frame.Span * MathF.Cos(bRad) + frame.Normal * MathF.Sin(bRad)) * tangLen;

                    const int segs = 20;
                    Vector2? prevGui = null;
                    for (int i = 0; i <= segs; i++)
                    {
                        float s = i / (float)segs;
                        float h00 = 2 * s * s * s - 3 * s * s + 1;
                        float h10 = s * s * s - 2 * s * s + s;
                        float h01 = -2 * s * s * s + 3 * s * s;
                        float h11 = s * s * s - s * s;
                        Num basePt = p0 * h00 + t0 * h10 + p3 * h01 - t1 * h11;
                        float w = MathF.Sin(MathF.PI * s);
                        Num pt = basePt + (midCtrl - frame.Center) * w;
                        if (ProjectGui(cam, ltw.MultiplyPoint3x4(ToUnity(pt)), out var curGui))
                        {
                            if (prevGui is { } prev)
                                DrawThickLine(prev, curGui, new Color(SprocketGlTheme.Amber.r, SprocketGlTheme.Amber.g, SprocketGlTheme.Amber.b, 0.85f));
                            prevGui = curGui;
                        }
                        else prevGui = null;
                    }

                    // Start & End hinge lever arms + ● handles
                    if (startOk)
                    {
                        bool hot = hovered == HandleKind.StartAngle || active == HandleKind.StartAngle;
                        DrawDashedLine(startPivotGui, startGui, hot ? SprocketGlTheme.Amber : new Color(SprocketGlTheme.Amber.r, SprocketGlTheme.Amber.g, SprocketGlTheme.Amber.b, 0.65f));
                        RadialWheelMenu.DrawDisc(startGui.x, startGui.y, hot ? 7.5f : 6f, hot ? SprocketGlTheme.Amber : SprocketGlTheme.Raised, 16);
                        RadialWheelMenu.DrawCircleOutline(startGui.x, startGui.y, hot ? 7.5f : 6f, SprocketGlTheme.Amber, 16);
                    }
                    if (endOk)
                    {
                        bool hot = hovered == HandleKind.EndAngle || active == HandleKind.EndAngle;
                        DrawDashedLine(endPivotGui, endGui, hot ? SprocketGlTheme.Amber : new Color(SprocketGlTheme.Amber.r, SprocketGlTheme.Amber.g, SprocketGlTheme.Amber.b, 0.65f));
                        RadialWheelMenu.DrawDisc(endGui.x, endGui.y, hot ? 7.5f : 6f, hot ? SprocketGlTheme.Amber : SprocketGlTheme.Raised, 16);
                        RadialWheelMenu.DrawCircleOutline(endGui.x, endGui.y, hot ? 7.5f : 6f, SprocketGlTheme.Amber, 16);
                    }

                    // ◆ Center Arch handle
                    if (archOk)
                    {
                        bool hot = hovered == HandleKind.Arch || active == HandleKind.Arch;
                        DrawDiamond(archGui, hot ? 9f : 7.5f, hot ? SprocketGlTheme.Amber : SprocketGlTheme.Raised, SprocketGlTheme.Amber);
                    }
                }
            }
            finally { if (pushed) GL.PopMatrix(); }
        }

        // Hover / Active tooltip & live degree readout badges
        HandleKind shown = active != HandleKind.None ? active : hovered;
        if (shown == HandleKind.None) return;

        Vector2 anchor = shown switch
        {
            HandleKind.Arch => archGui,
            HandleKind.StartAngle => startGui,
            _ => endGui,
        };
        string badge = shown switch
        {
            HandleKind.Arch => active == HandleKind.Arch
                ? $"Arch: {MeshTools.BridgeArchMm:+0.#;-0.#;0} mm · Sweep: {MeshTools.BridgeSweepMm:+0.#;-0.#;0} mm{(axisLock != AxisLock.Free ? $" [{axisLock}]" : "")}"
                : "Arch ◆ · Drag 3D (N:Normal, X/Y/Z:Axis, RMB:Reset)",
            HandleKind.StartAngle => active == HandleKind.StartAngle
                ? $"Start: {MeshTools.BridgeStartAngle:+0.#;-0.#;0}°"
                : $"Start Angle ● ({MeshTools.BridgeStartAngle:+0.#;-0.#;0}°) · Drag / RMB:Reset",
            _ => active == HandleKind.EndAngle
                ? $"End: {MeshTools.BridgeEndAngle:+0.#;-0.#;0}°"
                : $"End Angle ● ({MeshTools.BridgeEndAngle:+0.#;-0.#;0}°) · Drag / RMB:Reset",
        };

        float bw = Math.Clamp(badge.Length * 6.8f + 16f, 120f, 340f);
        var rect = new Rect(Math.Clamp(anchor.x - bw * 0.5f, 8f, Screen.width - bw - 8f), Math.Max(8f, anchor.y - 32f), bw, 22f);

        if (Event.current?.type == EventType.Repaint && SprocketGlTheme.EnsureMaterial())
        {
            bool pushed = false;
            try
            {
                GL.PushMatrix(); pushed = true;
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(rect, SprocketGlTheme.Back);
                    SprocketGlTheme.DrawRectOutline(rect, SprocketGlTheme.Amber);
                }
            }
            finally { if (pushed) GL.PopMatrix(); }
        }

        SprocketGlTheme.WithCleanGuiColor(() =>
        {
            GUI.Label(rect, badge, active != HandleKind.None ? badgeStyle : tipStyle);
        });
    }
}
