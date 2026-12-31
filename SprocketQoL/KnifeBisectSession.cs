using System.Globalization;
using Sprocket.MeshEditing;
using Sprocket.PlateMesh;
using Sprocket.Vehicles.PlateStructures.Design;
using UnityEngine;
using UnityEngine.InputSystem;
using Num = System.Numerics.Vector3;

namespace SprocketQoL;

/// Interactive Knife (`K`) cutting session and 2D-line Bisect Plane Cut session + floating `BISECT` popup.
/// Uses pure `SprocketGlTheme` GL rendering + `GUI.Label` (zero stripped Unity 6 IMGUI calls, zero `GUI.Box`).
internal static class KnifeBisectSession
{
    enum SessionMode { None, Knife, BisectDrag, BisectPopup }

    sealed record KnifeNode(int FaceIndex, Vector3 LocalPos, Vector2 ScreenGui, bool SnappedMid);

    static SessionMode mode = SessionMode.None;
    static PlateStructureEditor? activeEditor;
    static IntPtr activeMeshPtr;

    // Knife state
    static readonly List<KnifeNode> knifeNodes = new();
    static KnifeNode? knifeHover;

    // Bisect state
    static Vector2 bisectStartGui, bisectEndGui;
    static bool bisectDragging;
    static Num bisectPlanePoint, bisectPlaneNormal, bisectBaseNormal, bisectTiltAxis;
    static int[]? bisectScopeFaces;
    static PlanarMeshClipper.BisectKeep bisectKeep = PlanarMeshClipper.BisectKeep.SplitBoth;
    static bool bisectCapHole;
    static float bisectOffsetMm;
    static float bisectTiltDeg;

    // Bisect popup UI state
    static Vector2? popupPos;
    static Vector2? headerGrab;
    static int typingRow = -1;
    static readonly ToolPopupMath.InlineNumberBuffer typingBuf = new();
    static int scrubRow = -1;
    static float scrubStartX, scrubStartVal;
    static bool scrubMoved;
    static int popupUndoCount = -1;

    static GUIStyle? hudStyle, subStyle, labelStyle, valueStyle, titleStyle, iconStyle;

    internal static bool Active => mode != SessionMode.None;
    internal static bool PointerOver { get; private set; }
    internal static bool BlocksHotkeys => mode == SessionMode.Knife || mode == SessionMode.BisectDrag || typingRow >= 0;
    internal static string? StatusLabel => mode switch
    {
        SessionMode.Knife => "Knife Mode · [Enter: Cut · Esc: Cancel]",
        SessionMode.BisectDrag => "Bisect Mode · Drag Cut Line · [Esc: Cancel]",
        _ => null,
    };

    internal static void StartKnife(PlateStructureEditor e)
    {
        if (e?.meshEditor?.Mesh?.EditMesh is not { } mesh) return;
        Cancel();
        ToolDragAssist.CancelAll();
        activeEditor = e;
        activeMeshPtr = mesh.Pointer;
        mode = SessionMode.Knife;
        knifeNodes.Clear();
        knifeHover = null;
        DesignEditor.Instance?.Say("Knife Mode: click points across faces (Ctrl: midpoint, Shift: 45°). Enter/Space to cut, Esc/RMB to cancel.", 4);
    }

    internal static void StartBisect(PlateStructureEditor e)
    {
        if (e?.meshEditor?.Mesh?.EditMesh is not { } mesh) return;
        Cancel();
        ToolDragAssist.CancelAll();
        activeEditor = e;
        activeMeshPtr = mesh.Pointer;
        mode = SessionMode.BisectDrag;
        bisectDragging = false;
        bisectKeep = PlanarMeshClipper.BisectKeep.SplitBoth;
        bisectCapHole = false;
        bisectOffsetMm = 0f;
        bisectTiltDeg = 0f;
        DesignEditor.Instance?.Say("Bisect Mode: click & drag a cut line across the viewport. Esc/RMB to cancel.", 4);
    }

    internal static void Cancel()
    {
        mode = SessionMode.None;
        activeEditor = null;
        activeMeshPtr = IntPtr.Zero;
        knifeNodes.Clear();
        knifeHover = null;
        bisectDragging = false;
        headerGrab = null;
        typingRow = -1;
        typingBuf.Clear();
        scrubRow = -1;
        PointerOver = false;
    }

    internal static void LeftEditor() => Cancel();

    // ---------- Update() Input & Execution ----------

    internal static void Tick()
    {
        PointerOver = false;
        if (mode == SessionMode.None) return;
        if (DrawingSheet.Capturing || PhotoShot.Capturing || EditorModal.BlocksInput
            || RadialWheelMenu.Open || RadialWheelCustomizer.IsOpen || DrawingStudio.IsOpen)
        {
            if (mode is SessionMode.Knife or SessionMode.BisectDrag) Cancel();
            return;
        }

        var e = Hotkeys.Current;
        var mesh = e?.meshEditor?.Mesh?.EditMesh;
        if (e == null || mesh == null) { Cancel(); return; }
        activeEditor = e;

        if (mode == SessionMode.Knife) { TickKnife(e, mesh); return; }
        if (mode == SessionMode.BisectDrag) { TickBisectDrag(e, mesh); return; }
        if (mode == SessionMode.BisectPopup) { TickBisectPopup(e); return; }
    }

    static void TickKnife(PlateStructureEditor e, EditMesh mesh)
    {
        var kb = Keyboard.current;
        var mouse = Mouse.current;
        if (kb?.escapeKey.wasPressedThisFrame == true || mouse?.rightButton.wasPressedThisFrame == true)
        {
            Cancel();
            DesignEditor.Instance?.Say("Knife cancelled.", 2);
            return;
        }

        if (kb != null && (kb[Key.Enter].wasPressedThisFrame || kb[Key.NumpadEnter].wasPressedThisFrame || kb[Key.Space].wasPressedThisFrame))
        {
            CommitKnife(e);
            return;
        }

        if (kb?.backspaceKey.wasPressedThisFrame == true && knifeNodes.Count > 0)
            knifeNodes.RemoveAt(knifeNodes.Count - 1);

        knifeHover = null;
        if (mouse == null || Camera.main is not { } cam || !MeshSelection.TryMeshFrame(e, out var meshToWorld)) return;
        if (Ui.PointerOverGameUi()) return;

        var mp = mouse.position.ReadValue();
        var guiPos = new Vector2(mp.x, Screen.height - mp.y);

        // Shift = 45-degree screen-angle lock from last placed knife node.
        if (kb?.shiftKey.isPressed == true && knifeNodes.Count > 0)
        {
            var prev = knifeNodes[^1].ScreenGui;
            var d = guiPos - prev;
            if (d.sqrMagnitude > 16f)
            {
                float ang = MathF.Round(MathF.Atan2(d.y, d.x) / (MathF.PI / 4f)) * (MathF.PI / 4f);
                float len = d.magnitude;
                guiPos = prev + new Vector2(MathF.Cos(ang) * len, MathF.Sin(ang) * len);
                mp = new Vector2(guiPos.x, Screen.height - guiPos.y);
            }
        }

        var ray = cam.ScreenPointToRay(mp);
        var worldToMesh = meshToWorld.inverse;
        var localOrigin = worldToMesh.MultiplyPoint3x4(ray.origin);
        var localDirVec = worldToMesh.MultiplyVector(ray.direction);
        float mag = localDirVec.magnitude;
        if (mag < 1e-6f) return;
        var localDir = localDirVec / mag;

        if (MeshSampling.RaycastFaces(mesh, localOrigin, localDir, 500f, out MeshSampling.ElementHit hit, FaceMode.Both))
        {
            PointerOver = true;
            InputShield.Claim();
            Vector3 hitLocal = localOrigin + localDir * hit.distance;
            bool snappedMid = false;

            // Snap to nearest edge / corner (Ctrl snaps to exact edge midpoint!).
            if (hit.index >= 0 && hit.index < mesh.faces.Count)
            {
                var face = mesh.faces[hit.index];
                var corners = HoleQuality.Corners(face, v => v.position);
                bool wantMid = kb?.ctrlKey.isPressed == true;
                float bestD = wantMid ? 0.12f : 0.025f;
                Vector3 bestPt = hitLocal;
                for (int k = 0; k < corners.Length; k++)
                {
                    Vector3 a = corners[k], b = corners[(k + 1) % corners.Length];
                    if (wantMid)
                    {
                        Vector3 mid = (a + b) * 0.5f;
                        float dm = Vector3.Distance(hitLocal, mid);
                        if (dm < bestD) { bestD = dm; bestPt = mid; snappedMid = true; }
                    }
                    else
                    {
                        float da = Vector3.Distance(hitLocal, a);
                        if (da < bestD) { bestD = da; bestPt = a; }
                        var ab = b - a;
                        float len2 = ab.sqrMagnitude;
                        if (len2 > 1e-10f)
                        {
                            float t = Math.Clamp(Vector3.Dot(hitLocal - a, ab) / len2, 0f, 1f);
                            Vector3 onEdge = a + ab * t;
                            float de = Vector3.Distance(hitLocal, onEdge);
                            if (de < bestD) { bestD = de; bestPt = onEdge; }
                        }
                    }
                }
                hitLocal = bestPt;
            }

            Vector3 worldPt = meshToWorld.MultiplyPoint3x4(hitLocal);
            Vector3 sp = cam.WorldToScreenPoint(worldPt);
            knifeHover = new KnifeNode(hit.index, hitLocal, new Vector2(sp.x, Screen.height - sp.y), snappedMid);

            if (mouse.leftButton.wasPressedThisFrame)
                knifeNodes.Add(knifeHover);
        }
    }

    static void CommitKnife(PlateStructureEditor e)
    {
        if (knifeNodes.Count < 2)
        {
            Cancel();
            DesignEditor.Instance?.Say("Knife: click at least 2 points across a face.", 3);
            return;
        }
        var nodesCopy = knifeNodes.ToList();
        var cam = Camera.main;
        bool hasFrame = MeshSelection.TryMeshFrame(e, out var meshToWorld);
        var worldToMesh = hasFrame ? meshToWorld.inverse : Matrix4x4.identity;
        Vector3 camLocalDir = cam != null
            ? worldToMesh.MultiplyVector(cam.transform.forward).normalized
            : Vector3.forward;

        Cancel();
        MeshTools.Run(e, "Knife cut", mesh =>
        {
            var v = new MeshTools.View(mesh);
            var segments = new List<(int FaceIndex, Num EnterPoint, Num ExitPoint)>();
            var camDir = HoleQuality.ToNum(camLocalDir);
            if (camDir.LengthSquared() < 1e-8f) camDir = Num.UnitZ;
            camDir = Num.Normalize(camDir);

            for (int i = 0; i + 1 < nodesCopy.Count; i++)
            {
                var a = nodesCopy[i];
                var b = nodesCopy[i + 1];
                var ea = HoleQuality.ToNum(a.LocalPos);
                var eb = HoleQuality.ToNum(b.LocalPos);
                var ab = eb - ea;
                float abLen = ab.Length();
                if (abLen < 1e-5f) continue;

                // Single-face cut: direct segment on that face.
                if (a.FaceIndex == b.FaceIndex && a.FaceIndex >= 0 && a.FaceIndex < v.Corners.Count)
                {
                    segments.Add((a.FaceIndex, ea, eb));
                    continue;
                }

                // Multi-face cut: intersect the camera-aligned cut plane through (ea, eb) with every face
                // lying within the segment span [ea .. eb] so Knife cuts cleanly across any number of faces!
                var planeN = Num.Cross(ab, camDir);
                if (planeN.LengthSquared() < 1e-10f)
                {
                    var fallbackUp = MathF.Abs(ab.Y / abLen) < 0.9f ? Num.UnitY : Num.UnitX;
                    planeN = Num.Cross(ab, fallbackUp);
                }
                if (planeN.LengthSquared() < 1e-10f) continue;
                planeN = Num.Normalize(planeN);
                var abDir = ab / abLen;

                for (int f = 0; f < v.Corners.Count; f++)
                {
                    var c = v.Corners[f];
                    if (c.Length < 3) continue;
                    // Quick bounding rejection along abDir & perpendicular distance to segment.
                    var hits = new List<Num>(4);
                    for (int k = 0; k < c.Length; k++)
                    {
                        var p0 = v.Pos[c[k]];
                        var p1 = v.Pos[c[(k + 1) % c.Length]];
                        float d0 = Num.Dot(p0 - ea, planeN);
                        float d1 = Num.Dot(p1 - ea, planeN);
                        if (MathF.Abs(d0) <= 1e-5f) hits.Add(p0);
                        else if ((d0 > 0f && d1 < 0f) || (d0 < 0f && d1 > 0f))
                        {
                            float t = d0 / (d0 - d1);
                            hits.Add(p0 + (p1 - p0) * t);
                        }
                    }
                    // Include clicked endpoint(s) if this is an endpoint face.
                    if (f == a.FaceIndex) hits.Add(ea);
                    if (f == b.FaceIndex) hits.Add(eb);
                    if (hits.Count < 2) continue;

                    // Keep only hits whose projection along ab lies within [-2mm .. abLen + 2mm] and near the ray.
                    var filtered = new List<(float S, Num P)>(hits.Count);
                    foreach (var hp in hits)
                    {
                        float s = Num.Dot(hp - ea, abDir);
                        if (s < -0.002f || s > abLen + 0.002f) continue;
                        var closestOnSeg = ea + abDir * Math.Clamp(s, 0f, abLen);
                        // Allow depth along camera view, reject faces far laterally from the cut line.
                        var diff = hp - closestOnSeg;
                        float alongCam = Num.Dot(diff, camDir);
                        float lateralSq = (diff - camDir * alongCam).LengthSquared();
                        if (lateralSq > 0.02f * 0.02f) continue;
                        filtered.Add((s, hp));
                    }
                    if (filtered.Count < 2) continue;
                    filtered.Sort((x, y) => x.S.CompareTo(y.S));
                    var pEnter = filtered[0].P;
                    var pExit = filtered[^1].P;
                    if (Num.DistanceSquared(pEnter, pExit) > 1e-8f)
                        segments.Add((f, pEnter, pExit));
                }
            }

            var plan = PlanarMeshClipper.KnifeCut(v.Pos, v.Corners, segments);
            return MeshTools.Apply(mesh, v, plan, "knife cut", gaps: false);
        });
    }

    static void TickBisectDrag(PlateStructureEditor e, EditMesh mesh)
    {
        var kb = Keyboard.current;
        var mouse = Mouse.current;
        if (kb?.escapeKey.wasPressedThisFrame == true || mouse?.rightButton.wasPressedThisFrame == true)
        {
            Cancel();
            DesignEditor.Instance?.Say("Bisect cancelled.", 2);
            return;
        }
        if (mouse == null || Camera.main is not { } cam || !MeshSelection.TryMeshFrame(e, out var meshToWorld)) return;
        if (!bisectDragging && Ui.PointerOverGameUi()) return;

        PointerOver = true;
        InputShield.Claim();
        var mp = mouse.position.ReadValue();
        var gui = new Vector2(mp.x, Screen.height - mp.y);

        if (mouse.leftButton.wasPressedThisFrame)
        {
            bisectDragging = true;
            bisectStartGui = gui;
            bisectEndGui = gui;
            return;
        }
        if (bisectDragging)
        {
            bisectEndGui = gui;
            if (kb?.shiftKey.isPressed == true)
            {
                var d = bisectEndGui - bisectStartGui;
                if (d.sqrMagnitude > 16f)
                {
                    float ang = MathF.Round(MathF.Atan2(d.y, d.x) / (MathF.PI / 4f)) * (MathF.PI / 4f);
                    bisectEndGui = bisectStartGui + new Vector2(MathF.Cos(ang) * d.magnitude, MathF.Sin(ang) * d.magnitude);
                }
            }
            if (!mouse.leftButton.isPressed)
            {
                bisectDragging = false;
                if (Vector2.Distance(bisectStartGui, bisectEndGui) < 12f) return;

                // Convert 2D screen line into a 3D cut plane through the mesh center in local mesh space.
                var r0 = cam.ScreenPointToRay(new Vector2(bisectStartGui.x, Screen.height - bisectStartGui.y));
                var r1 = cam.ScreenPointToRay(new Vector2(bisectEndGui.x, Screen.height - bisectEndGui.y));
                Vector3 meshCenterWorld = meshToWorld.MultiplyPoint3x4(ComputeMeshCenter(mesh));
                float depth = MathF.Max(0.2f, Vector3.Dot(meshCenterWorld - cam.transform.position, cam.transform.forward));
                Vector3 p0 = r0.origin + r0.direction * depth;
                Vector3 p1 = r1.origin + r1.direction * depth;
                Vector3 lineDirWorld = (p1 - p0).normalized;
                Vector3 viewDirWorld = cam.transform.forward;
                Vector3 normalWorld = Vector3.Cross(lineDirWorld, viewDirWorld).normalized;
                if (normalWorld.sqrMagnitude < 1e-6f) { Cancel(); return; }

                var w2m = meshToWorld.inverse;
                bisectPlanePoint = HoleQuality.ToNum(w2m.MultiplyPoint3x4(p0));
                bisectBaseNormal = Num.Normalize(HoleQuality.ToNum(w2m.MultiplyVector(normalWorld)));
                bisectTiltAxis = Num.Normalize(HoleQuality.ToNum(w2m.MultiplyVector(lineDirWorld)));
                bisectPlaneNormal = bisectBaseNormal;

                var v = new MeshTools.View(mesh);
                bisectScopeFaces = v.SelectedFaces.Count > 0 ? v.SelectedFaces.ToArray() : null;

                if (ExecuteBisectNow(e))
                {
                    mode = SessionMode.BisectPopup;
                    popupUndoCount = MeshUndoCount(e);
                }
                else Cancel();
            }
        }
    }

    static bool ExecuteBisectNow(PlateStructureEditor e)
    {
        // Compute tilted & offset plane.
        float rad = bisectTiltDeg * (MathF.PI / 180f);
        var q = System.Numerics.Quaternion.CreateFromAxisAngle(bisectTiltAxis.LengthSquared() > 1e-6f ? bisectTiltAxis : Num.UnitZ, rad);
        var n = Num.Normalize(Num.Transform(bisectBaseNormal, q));
        var pt = bisectPlanePoint + n * (bisectOffsetMm / 1000f);
        bisectPlaneNormal = n;

        bool ok = false;
        MeshTools.Run(e, "Bisect", mesh =>
        {
            var v = new MeshTools.View(mesh);
            var plan = PlanarMeshClipper.Bisect(v.Pos, v.Corners, bisectScopeFaces, pt, n, bisectKeep, bisectCapHole);
            var res = MeshTools.Apply(mesh, v, plan, $"bisect ({bisectKeep})", gaps: false);
            ok = res.Item1;
            return res;
        });
        return ok;
    }

    static void ReapplyBisect(PlateStructureEditor e, Action mutate)
    {
        if (DesignEditor.Instance?.IsBusy == true) return;
        var prevKeep = bisectKeep;
        bool prevCap = bisectCapHole;
        float prevOff = bisectOffsetMm;
        float prevTilt = bisectTiltDeg;
        mutate();
        if (!TryMeshUndo(e))
        {
            bisectKeep = prevKeep; bisectCapHole = prevCap; bisectOffsetMm = prevOff; bisectTiltDeg = prevTilt;
            return;
        }
        if (!ExecuteBisectNow(e))
        {
            TryMeshRedo(e);
            bisectKeep = prevKeep; bisectCapHole = prevCap; bisectOffsetMm = prevOff; bisectTiltDeg = prevTilt;
            return;
        }
        popupUndoCount = MeshUndoCount(e);
        e.RequestRedraw();
    }

    static void TickBisectPopup(PlateStructureEditor e)
    {
        int curUndo = MeshUndoCount(e);
        if (popupUndoCount >= 0 && curUndo >= 0 && curUndo != popupUndoCount) { Cancel(); return; }

        var kb = Keyboard.current;
        if (typingRow >= 0 && kb != null)
        {
            PointerOver = true;
            InputShield.Claim();
            if (kb.escapeKey.wasPressedThisFrame) { typingRow = -1; typingBuf.Clear(); return; }
            if (kb[Key.Enter].wasPressedThisFrame || kb[Key.NumpadEnter].wasPressedThisFrame)
            {
                float min = typingRow == 2 ? -2000f : -90f;
                float max = typingRow == 2 ? 2000f : 90f;
                if (typingBuf.TryParse(min, max, out float val))
                    ReapplyBisect(e, () => { if (typingRow == 2) bisectOffsetMm = val; else bisectTiltDeg = val; });
                typingRow = -1;
                typingBuf.Clear();
                return;
            }
            FeedKeyboardToBuffer(kb, typingBuf);
            return;
        }
        if (kb?.escapeKey.wasPressedThisFrame == true) { Cancel(); return; }
        if (Mouse.current is not { } m) return;

        var mp = m.position.ReadValue();
        var gui = new Vector2(mp.x, Screen.height - mp.y);
        var box = PopupRect();
        PointerOver = box.Contains(gui) || headerGrab != null || scrubRow >= 0;

        if (headerGrab is { } grab)
        {
            InputShield.Claim();
            if (!m.leftButton.isPressed) { headerGrab = null; return; }
            popupPos = new Vector2(
                Math.Clamp(gui.x - grab.x, 4f, Math.Max(4f, Screen.width - box.width - 4f)),
                Math.Clamp(gui.y - grab.y, 4f, Math.Max(4f, Screen.height - box.height - 4f)));
            return;
        }

        if (scrubRow >= 0)
        {
            InputShield.Claim();
            float dx = gui.x - scrubStartX;
            if (!scrubMoved && MathF.Abs(dx) >= 4f) scrubMoved = true;
            if (!m.leftButton.isPressed)
            {
                int r = scrubRow;
                scrubRow = -1;
                if (!scrubMoved)
                {
                    typingRow = r;
                    typingBuf.Set(r == 2 ? bisectOffsetMm.ToString("0.#", CultureInfo.InvariantCulture) : bisectTiltDeg.ToString("0.#", CultureInfo.InvariantCulture));
                }
                else
                {
                    bool fine = kb?.shiftKey.isPressed == true;
                    float step = r == 2 ? (fine ? 1f : 10f) : (fine ? 0.5f : 2f);
                    float next = scrubStartVal + (dx / 8f) * step;
                    ReapplyBisect(e, () =>
                    {
                        if (r == 2) bisectOffsetMm = Math.Clamp(MathF.Round(next), -2000f, 2000f);
                        else bisectTiltDeg = Math.Clamp(MathF.Round(next * 2f) / 2f, -90f, 90f);
                    });
                }
                scrubMoved = false;
            }
            return;
        }

        if (!box.Contains(gui)) return;
        InputShield.Claim();

        var closeR = new Rect(box.xMax - 26f, box.y + 1f, 25f, 25f);
        var undoR = new Rect(box.xMax - 52f, box.y + 1f, 25f, 25f);
        var headR = new Rect(box.x, box.y, box.width, 26f);

        if (m.leftButton.wasPressedThisFrame)
        {
            if (closeR.Contains(gui)) { Cancel(); return; }
            if (undoR.Contains(gui)) { TryMeshUndo(e); Cancel(); e.RequestRedraw(); return; }
            if (headR.Contains(gui)) { headerGrab = gui - new Vector2(box.x, box.y); return; }

            for (int i = 0; i < 4; i++)
            {
                var rr = RowRect(box, i);
                if (!rr.Contains(gui)) continue;
                if (i == 0) // Keep mode
                {
                    var f = FieldRect(rr);
                    int dir = new Rect(f.x, f.y, 24f, f.height).Contains(gui) ? -1 : 1;
                    ReapplyBisect(e, () => bisectKeep = (PlanarMeshClipper.BisectKeep)(((int)bisectKeep + dir + 3) % 3));
                }
                else if (i == 1) // Cap hole toggle
                {
                    ReapplyBisect(e, () => bisectCapHole = !bisectCapHole);
                }
                else // Float row (2: Offset, 3: Tilt)
                {
                    var f = FieldRect(rr);
                    var minus = new Rect(f.x, f.y, 24f, f.height);
                    var plus = new Rect(f.xMax - 24f, f.y, 24f, f.height);
                    bool fine = kb?.shiftKey.isPressed == true;
                    float step = i == 2 ? (fine ? 1f : 10f) : (fine ? 1f : 5f);
                    if (minus.Contains(gui)) ReapplyBisect(e, () => { if (i == 2) bisectOffsetMm = Math.Clamp(bisectOffsetMm - step, -2000f, 2000f); else bisectTiltDeg = Math.Clamp(bisectTiltDeg - step, -90f, 90f); });
                    else if (plus.Contains(gui)) ReapplyBisect(e, () => { if (i == 2) bisectOffsetMm = Math.Clamp(bisectOffsetMm + step, -2000f, 2000f); else bisectTiltDeg = Math.Clamp(bisectTiltDeg + step, -90f, 90f); });
                    else if (f.Contains(gui)) { scrubRow = i; scrubStartX = gui.x; scrubStartVal = i == 2 ? bisectOffsetMm : bisectTiltDeg; scrubMoved = false; }
                }
                return;
            }
        }
        else if (m.rightButton.wasPressedThisFrame)
        {
            if (headR.Contains(gui)) { popupPos = null; return; }
            for (int i = 2; i < 4; i++)
                if (FieldRect(RowRect(box, i)).Contains(gui))
                {
                    ReapplyBisect(e, () => { if (i == 2) bisectOffsetMm = 0f; else bisectTiltDeg = 0f; });
                    return;
                }
        }
        else
        {
            float sy = m.scroll.ReadValue().y;
            if (MathF.Abs(sy) > 0.01f)
            {
                int dir = sy > 0 ? 1 : -1;
                bool fine = kb?.shiftKey.isPressed == true;
                for (int i = 2; i < 4; i++)
                    if (RowRect(box, i).Contains(gui))
                    {
                        float step = i == 2 ? (fine ? 1f : 10f) : (fine ? 1f : 5f);
                        ReapplyBisect(e, () => { if (i == 2) bisectOffsetMm = Math.Clamp(bisectOffsetMm + dir * step, -2000f, 2000f); else bisectTiltDeg = Math.Clamp(bisectTiltDeg + dir * step, -90f, 90f); });
                        return;
                    }
            }
        }
    }

    // ---------- OnGUI() Pure SprocketGlTheme Rendering ----------

    static Rect PopupRect()
    {
        const float w = 280f, h = 26f + 4 * 24f + 16f;
        if (popupPos is { } p) return new Rect(Math.Clamp(p.x, 4f, Math.Max(4f, Screen.width - w - 4f)), Math.Clamp(p.y, 4f, Math.Max(4f, Screen.height - h - 4f)), w, h);
        return new Rect(14f, Math.Max(48f, Screen.height - h - 210f), w, h);
    }
    static Rect RowRect(Rect box, int i) => new(box.x + 8f, box.y + 34f + i * 24f, box.width - 16f, 24f);
    static Rect FieldRect(Rect row) => new(row.x + row.width * 0.44f, row.y + 2f, row.width * 0.56f, row.height - 4f);

    internal static void Draw()
    {
        if (mode == SessionMode.None || Event.current?.type != EventType.Repaint) return;
        if (DrawingSheet.Capturing || PhotoShot.Capturing || EditorModal.BlocksInput) return;

        if (mode == SessionMode.Knife) { DrawKnifeOverlay(); return; }
        if (mode == SessionMode.BisectDrag) { DrawBisectDragOverlay(); return; }
        if (mode == SessionMode.BisectPopup) { DrawBisectPopup(); return; }
    }

    static void DrawKnifeOverlay()
    {
        if (activeEditor != null && Camera.main is { } cam && MeshSelection.TryMeshFrame(activeEditor, out var frame))
        {
            var pts = new List<Vector3>(knifeNodes.Count + 1);
            foreach (var n in knifeNodes) pts.Add(n.LocalPos);
            if (knifeHover != null) pts.Add(knifeHover.LocalPos);
            if (pts.Count >= 2)
            {
                var segs = new List<int[]>(pts.Count - 1);
                for (int i = 0; i + 1 < pts.Count; i++) segs.Add(new[] { i, i + 1 });
                GeometryPreview.DrawWire(cam, pts, segs, frame, SprocketGlTheme.Amber);
            }
        }

        if (SprocketGlTheme.BeginGlPass())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                foreach (var n in knifeNodes)
                    SprocketGlTheme.DrawQuad(new Rect(n.ScreenGui.x - 4f, n.ScreenGui.y - 4f, 8f, 8f), SprocketGlTheme.Amber);
                if (knifeHover != null)
                {
                    var col = knifeHover.SnappedMid ? new Color(0.35f, 0.95f, 0.55f, 1f) : SprocketGlTheme.Ink;
                    SprocketGlTheme.DrawQuad(new Rect(knifeHover.ScreenGui.x - 4f, knifeHover.ScreenGui.y - 4f, 8f, 8f), col);
                }
            }
            finally { GL.PopMatrix(); }
        }
        DrawTopHud($"KNIFE CUT · {knifeNodes.Count} point{(knifeNodes.Count == 1 ? "" : "s")}",
            "LMB: place point · Ctrl: edge midpoint · Shift: 45° · Backspace: undo pt · Enter/Space: Cut · Esc/RMB: Cancel");
    }

    static void DrawBisectDragOverlay()
    {
        if (bisectDragging && SprocketGlTheme.BeginGlPass())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                GL.Begin(GL.LINES);
                GL.Color(SprocketGlTheme.Amber);
                GL.Vertex3(bisectStartGui.x, bisectStartGui.y, 0);
                GL.Vertex3(bisectEndGui.x, bisectEndGui.y, 0);
                GL.End();
                SprocketGlTheme.DrawQuad(new Rect(bisectStartGui.x - 4f, bisectStartGui.y - 4f, 8f, 8f), SprocketGlTheme.Amber);
                SprocketGlTheme.DrawQuad(new Rect(bisectEndGui.x - 4f, bisectEndGui.y - 4f, 8f, 8f), SprocketGlTheme.Ink);
            }
            finally { GL.PopMatrix(); }
        }
        DrawTopHud("BISECT PLANE CUT", "Click & drag a cut line across the viewport · Shift: 45° snap · Esc/RMB: Cancel");
    }

    static void DrawTopHud(string title, string hint)
    {
        hudStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 13, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, normal = { textColor = SprocketGlTheme.Amber } };
        subStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, alignment = TextAnchor.MiddleCenter, normal = { textColor = SprocketGlTheme.Ink } };
        float w = Math.Clamp(Math.Max(title.Length, hint.Length) * 6.4f + 36f, 340f, 640f);
        var rect = new Rect((Screen.width - w) * 0.5f, 44f, w, 44f);
        if (SprocketGlTheme.BeginGlPass())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                SprocketGlTheme.DrawQuad(rect, SprocketGlTheme.Back);
                SprocketGlTheme.DrawQuad(new Rect(rect.x + 1f, rect.y + 1f, rect.width - 2f, 2f), SprocketGlTheme.Amber);
                SprocketGlTheme.DrawRectOutline(rect, SprocketGlTheme.Edge);
            }
            finally { GL.PopMatrix(); }
        }
        SprocketGlTheme.WithCleanGuiColor(() =>
        {
            GUI.Label(new Rect(rect.x, rect.y + 4f, rect.width, 18f), title, hudStyle);
            GUI.Label(new Rect(rect.x, rect.y + 22f, rect.width, 18f), hint, subStyle);
        });
    }

    static void DrawBisectPopup()
    {
        labelStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 12, alignment = TextAnchor.MiddleLeft, normal = { textColor = SprocketGlTheme.Ink } };
        valueStyle ??= new GUIStyle(labelStyle) { alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold };
        titleStyle ??= new GUIStyle(labelStyle) { fontSize = 12, fontStyle = FontStyle.Bold, normal = { textColor = SprocketGlTheme.Amber } };
        iconStyle ??= new GUIStyle(labelStyle) { fontSize = 12, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, normal = { textColor = SprocketGlTheme.Dim } };

        var box = PopupRect();
        Vector2 guiMouse = new(-1000f, -1000f);
        if (Mouse.current is { } pm) { var mp = pm.position.ReadValue(); guiMouse = new Vector2(mp.x, Screen.height - mp.y); }

        string keepLabel = bisectKeep switch
        {
            PlanarMeshClipper.BisectKeep.ClearPositive => "Clear Outer",
            PlanarMeshClipper.BisectKeep.ClearNegative => "Clear Inner",
            _ => "Split Both",
        };

        if (SprocketGlTheme.BeginGlPass())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                SprocketGlTheme.DrawQuad(box, SprocketGlTheme.Back);
                SprocketGlTheme.DrawQuad(new Rect(box.x + 1f, box.y + 1f, box.width - 2f, 2f), SprocketGlTheme.Amber);
                SprocketGlTheme.DrawQuad(new Rect(box.x + 8f, box.y + 26f, box.width - 16f, 1f), SprocketGlTheme.Edge);
                SprocketGlTheme.DrawRectOutline(box, SprocketGlTheme.Edge);

                // Row 0: Keep choice
                var f0 = FieldRect(RowRect(box, 0));
                SprocketGlTheme.DrawScrubber(f0, 0f, f0.Contains(guiMouse), false, false, new Rect(f0.x, f0.y, 24f, f0.height).Contains(guiMouse), new Rect(f0.xMax - 24f, f0.y, 24f, f0.height).Contains(guiMouse));

                // Row 1: Cap hole toggle
                var r1 = RowRect(box, 1);
                var chk = new Rect(r1.x, r1.y + 4f, 16f, 16f);
                SprocketGlTheme.DrawQuad(chk, bisectCapHole ? SprocketGlTheme.Amber : SprocketGlTheme.Field);
                SprocketGlTheme.DrawRectOutline(chk, bisectCapHole ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);

                // Row 2: Offset (mm)
                var f2 = FieldRect(RowRect(box, 2));
                SprocketGlTheme.DrawScrubber(f2, ToolPopupMath.Normalized01(bisectOffsetMm, -500f, 500f), f2.Contains(guiMouse), scrubRow == 2 && scrubMoved, typingRow == 2,
                    new Rect(f2.x, f2.y, 24f, f2.height).Contains(guiMouse), new Rect(f2.xMax - 24f, f2.y, 24f, f2.height).Contains(guiMouse));

                // Row 3: Tilt (deg)
                var f3 = FieldRect(RowRect(box, 3));
                SprocketGlTheme.DrawScrubber(f3, ToolPopupMath.Normalized01(bisectTiltDeg, -90f, 90f), f3.Contains(guiMouse), scrubRow == 3 && scrubMoved, typingRow == 3,
                    new Rect(f3.x, f3.y, 24f, f3.height).Contains(guiMouse), new Rect(f3.xMax - 24f, f3.y, 24f, f3.height).Contains(guiMouse));
            }
            finally { GL.PopMatrix(); }
        }

        SprocketGlTheme.WithCleanGuiColor(() =>
        {
            GUI.Label(new Rect(box.x + 10f, box.y + 2f, box.width - 66f, 24f), "BISECT", titleStyle);
            GUI.Label(new Rect(box.xMax - 52f, box.y + 1f, 25f, 25f), "↺", iconStyle);
            GUI.Label(new Rect(box.xMax - 26f, box.y + 1f, 25f, 25f), "×", iconStyle);

            var r0 = RowRect(box, 0); var f0 = FieldRect(r0);
            GUI.Label(r0, "Keep", labelStyle);
            GUI.Label(new Rect(f0.x, f0.y, 24f, f0.height), "‹", valueStyle);
            GUI.Label(f0, keepLabel, valueStyle);
            GUI.Label(new Rect(f0.xMax - 24f, f0.y, 24f, f0.height), "›", valueStyle);

            var r1 = RowRect(box, 1);
            GUI.Label(new Rect(r1.x + 24f, r1.y, r1.width - 24f, r1.height), "Cap cut hole", labelStyle);

            var r2 = RowRect(box, 2); var f2 = FieldRect(r2);
            GUI.Label(r2, "Offset (mm)", labelStyle);
            GUI.Label(new Rect(f2.x, f2.y, 24f, f2.height), "-", valueStyle);
            GUI.Label(f2, typingRow == 2 ? typingBuf.Text + "|" : bisectOffsetMm.ToString("0.#", CultureInfo.InvariantCulture), valueStyle);
            GUI.Label(new Rect(f2.xMax - 24f, f2.y, 24f, f2.height), "+", valueStyle);

            var r3 = RowRect(box, 3); var f3 = FieldRect(r3);
            GUI.Label(r3, "Tilt (°)", labelStyle);
            GUI.Label(new Rect(f3.x, f3.y, 24f, f3.height), "-", valueStyle);
            GUI.Label(f3, typingRow == 3 ? typingBuf.Text + "|" : bisectTiltDeg.ToString("0.#", CultureInfo.InvariantCulture), valueStyle);
            GUI.Label(new Rect(f3.xMax - 24f, f3.y, 24f, f3.height), "+", valueStyle);
        });
    }

    static Vector3 ComputeMeshCenter(EditMesh mesh)
    {
        var verts = mesh.vertices;
        if (verts == null || verts.Count == 0) return Vector3.zero;
        var sum = Vector3.zero;
        for (int i = 0; i < verts.Count; i++) sum += verts[i].position;
        return sum / verts.Count;
    }

    static int MeshUndoCount(PlateStructureEditor? e) =>
        e?.opControl?.TryCast<global::Operations.OperationController>()?.UndoCount ?? -1;

    static bool TryMeshUndo(PlateStructureEditor e)
    {
        var local = e?.opControl;
        if (local == null) return false;
        if (local.TryCast<global::Operations.OperationController>() is { } concrete)
        {
            int before = concrete.UndoCount;
            if (before <= 0) return false;
            concrete.ExecuteUndo(false);
            return concrete.UndoCount < before;
        }
        return local.Undo();
    }

    static void TryMeshRedo(PlateStructureEditor e)
    {
        var local = e?.opControl;
        if (local == null) return;
        if (local.TryCast<global::Operations.OperationController>() is { } concrete) concrete.ExecuteRedo();
        else local.Redo();
    }

    static readonly Key[] digits = { Key.Digit0, Key.Digit1, Key.Digit2, Key.Digit3, Key.Digit4, Key.Digit5, Key.Digit6, Key.Digit7, Key.Digit8, Key.Digit9 };
    static readonly Key[] numpad = { Key.Numpad0, Key.Numpad1, Key.Numpad2, Key.Numpad3, Key.Numpad4, Key.Numpad5, Key.Numpad6, Key.Numpad7, Key.Numpad8, Key.Numpad9 };

    static void FeedKeyboardToBuffer(Keyboard kb, ToolPopupMath.InlineNumberBuffer buf)
    {
        for (int i = 0; i < 10; i++)
            if (kb[digits[i]].wasPressedThisFrame || kb[numpad[i]].wasPressedThisFrame) buf.AppendDigit((char)('0' + i));
        if (kb[Key.Period].wasPressedThisFrame || kb[Key.NumpadPeriod].wasPressedThisFrame || kb[Key.Comma].wasPressedThisFrame) buf.AppendDot();
        if (kb[Key.Minus].wasPressedThisFrame || kb[Key.NumpadMinus].wasPressedThisFrame) buf.ToggleSign();
        if (kb[Key.Backspace].wasPressedThisFrame) buf.Backspace();
    }
}
