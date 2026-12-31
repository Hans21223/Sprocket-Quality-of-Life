using System.Diagnostics;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.InputSystem;

namespace SprocketQoL;

/// 3D Viewport Reference Blueprints (Side / Top / Front / Rear HDRP-safe transparent unlit planes).
/// Loaded from `Documents\My Games\Sprocket\Blueprints\References\`, parented outside VehicleObject
/// serialization (zero `.blueprint` pollution, zero collider interference, auto-hidden during F8/F9 captures).
internal static class ReferenceBlueprints
{
    internal enum PlaneSlot { Side = 0, Top = 1, Front = 2, Rear = 3 }
    static readonly string[] SlotNames = { "Side", "Top", "Front", "Rear" };

    sealed class PlaneState
    {
        public readonly PlaneSlot Slot;
        public string FilePath = "";
        public bool Visible;
        public float Opacity = 0.55f;
        public bool FlipH;
        public float ScaleMeters = 6.5f;
        public Vector3 OffsetMm;
        public GameObject? Go;
        public MeshRenderer? Renderer;
        public Material? Material;
        public Texture2D? Texture;
        public float Aspect = 1.6f;

        public PlaneState(PlaneSlot slot)
        {
            Slot = slot;
            OffsetMm = slot switch
            {
                PlaneSlot.Side => new Vector3(-2600f, 1200f, 0f),
                PlaneSlot.Top => new Vector3(0f, 50f, 0f),
                PlaneSlot.Front => new Vector3(0f, 1200f, -4000f),
                _ => new Vector3(0f, 1200f, 4000f),
            };
        }
    }

    enum FieldId { None = 0, Opacity = 1, Scale = 2, OffX = 3, OffY = 4, OffZ = 5 }

    static readonly PlaneState[] planes =
    {
        new(PlaneSlot.Side),
        new(PlaneSlot.Top),
        new(PlaneSlot.Front),
        new(PlaneSlot.Rear),
    };

    static List<string> availableFiles = new();
    static int selectedSlot;
    static bool isOpen;
    static bool hiddenForCapture;
    static Vector2 popupPos = new(-1f, -1f);
    static bool draggingHeader;
    static Vector2 headerDragOffset;

    static readonly List<(Rect Rect, Action OnClick)> hitRects = new();
    static readonly List<(Rect Rect, Action<float> OnScroll)> scrollRects = new();
    static Rect lastWinRect, lastHeaderRect, lastCloseRect;
    static bool hasLayout;

    // 2-Point Scale Calibrator state
    static bool calibrating;
    static Vector3? calibPt1;
    static float calibTargetMm = 6000f;

    // Inline typing state
    static FieldId typingField = FieldId.None;
    static readonly ToolPopupMath.InlineNumberBuffer typingBuf = new();

    static GUIStyle? titleStyle, labelStyle, valueStyle, btnStyle, dimStyle;

    internal static bool IsOpen => isOpen;
    internal static bool AnyVisible => planes.Any(p => p.Visible && p.Go != null);
    internal static bool PointerOver { get; private set; }
    internal static bool BlocksHotkeys => isOpen && (typingField != FieldId.None || calibrating);

    static Vector2 MouseGuiPos()
    {
        if (Mouse.current is not { } m) return new Vector2(-1000f, -1000f);
        var p = m.position.ReadValue();
        return new Vector2(p.x, Screen.height - p.y);
    }

    static Vector2 ClampedPopupPos()
    {
        const float w = 340f, h = 320f;
        float px = popupPos.x < 0f ? 20f : popupPos.x;
        float py = popupPos.y < 0f ? Screen.height - h - 140f : popupPos.y;
        return new Vector2(
            Math.Clamp(px, 8f, Math.Max(8f, Screen.width - w - 8f)),
            Math.Clamp(py, 8f, Math.Max(8f, Screen.height - h - 8f)));
    }

    internal static string ReferencesDirectory()
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "My Games", "Sprocket", "Blueprints", "References");
        try { Directory.CreateDirectory(dir); } catch { }
        return dir;
    }

    internal static void OpenFolder()
    {
        try
        {
            string dir = ReferencesDirectory();
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception ex) { Plugin.ModLog.LogWarning("ReferenceBlueprints.OpenFolder: " + ex.Message); }
    }

    internal static void RefreshFiles()
    {
        string dir = ReferencesDirectory();
        try
        {
            availableFiles = Directory.GetFiles(dir)
                .Where(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                         || f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                         || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch { availableFiles = new(); }
    }

    internal static void Open()
    {
        RefreshFiles();
        popupPos = ClampedPopupPos();
        hitRects.Clear();
        scrollRects.Clear();
        hasLayout = false;
        isOpen = true;
        calibrating = false;
        calibPt1 = null;
        typingField = FieldId.None;
    }

    internal static void Close()
    {
        isOpen = false;
        calibrating = false;
        calibPt1 = null;
        typingField = FieldId.None;
        draggingHeader = false;
        PointerOver = false;
        hitRects.Clear();
        scrollRects.Clear();
        hasLayout = false;
    }

    internal static void HideAll()
    {
        foreach (var p in planes)
        {
            p.Visible = false;
            if (p.Go != null) p.Go.SetActive(false);
        }
        DesignEditor.Instance?.Say("3D Reference Blueprints hidden.", 3);
    }

    internal static void LeftEditor()
    {
        Close();
        foreach (var p in planes)
        {
            DestroyPlane(p);
            p.Visible = false;
        }
        hiddenForCapture = false;
    }

    static void DestroyPlane(PlaneState p)
    {
        if (p.Go != null) { UnityEngine.Object.Destroy(p.Go); p.Go = null; p.Renderer = null; }
        if (p.Material != null) { UnityEngine.Object.Destroy(p.Material); p.Material = null; }
        if (p.Texture != null) { UnityEngine.Object.Destroy(p.Texture); p.Texture = null; }
    }

    static Material CreateHdrpTransparentMaterial(Texture2D tex, float opacity)
    {
        var shader = Shader.Find("HDRP/Unlit")
            ?? Shader.Find("Universal Render Pipeline/Unlit")
            ?? Shader.Find("Unlit/Transparent")
            ?? Shader.Find("Hidden/Internal-Colored");
        var mat = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };

        // Configure HDRP/Unlit transparent blending safely
        if (mat.HasProperty("_SurfaceType")) mat.SetFloat("_SurfaceType", 1f); // Transparent
        if (mat.HasProperty("_BlendMode")) mat.SetFloat("_BlendMode", 0f);     // Alpha
        if (mat.HasProperty("_SrcBlend")) mat.SetFloat("_SrcBlend", 5f);       // SrcAlpha
        if (mat.HasProperty("_DstBlend")) mat.SetFloat("_DstBlend", 10f);      // OneMinusSrcAlpha
        if (mat.HasProperty("_ZWrite")) mat.SetFloat("_ZWrite", 0f);
        if (mat.HasProperty("_AlphaCutoffEnable")) mat.SetFloat("_AlphaCutoffEnable", 0f);
        if (mat.HasProperty("_DoubleSidedEnable")) mat.SetFloat("_DoubleSidedEnable", 1f);
        if (mat.HasProperty("_CullMode")) mat.SetFloat("_CullMode", 0f);
        if (mat.HasProperty("_Cull")) mat.SetInt("_Cull", 0);
        mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        mat.EnableKeyword("_DOUBLESIDED_ON");
        mat.renderQueue = 3000;

        if (mat.HasProperty("_UnlitColorMap")) mat.SetTexture("_UnlitColorMap", tex);
        if (mat.HasProperty("_BaseColorMap")) mat.SetTexture("_BaseColorMap", tex);
        mat.mainTexture = tex;
        ApplyMaterialOpacity(mat, opacity);
        return mat;
    }

    static void ApplyMaterialOpacity(Material mat, float opacity)
    {
        var col = new Color(1f, 1f, 1f, Math.Clamp(opacity, 0.05f, 1f));
        if (mat.HasProperty("_UnlitColor")) mat.SetColor("_UnlitColor", col);
        if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", col);
        if (mat.HasProperty("_Color")) mat.SetColor("_Color", col);
    }

    static bool LoadImageIntoPlane(PlaneState p, string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
        try
        {
            byte[] raw = File.ReadAllBytes(path);
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
            };
            var ilBytes = new Il2CppStructArray<byte>(raw);
            if (!ImageConversion.LoadImage(tex, ilBytes, markNonReadable: false))
            {
                UnityEngine.Object.Destroy(tex);
                return false;
            }
            if (p.Texture != null) UnityEngine.Object.Destroy(p.Texture);
            p.Texture = tex;
            p.FilePath = path;
            p.Aspect = tex.height > 0 ? tex.width / (float)tex.height : 1.6f;

            if (p.Go == null)
            {
                var go = GameObject.CreatePrimitive(PrimitiveType.Quad);
                go.name = "QoL_RefBlueprint_" + p.Slot;
                go.hideFlags = HideFlags.HideAndDontSave;
                if (go.GetComponent<Collider>() is { } col) UnityEngine.Object.Destroy(col);
                p.Go = go;
                p.Renderer = go.GetComponent<MeshRenderer>();
                if (p.Renderer != null)
                {
                    p.Renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    p.Renderer.receiveShadows = false;
                }
            }

            if (p.Material != null) UnityEngine.Object.Destroy(p.Material);
            p.Material = CreateHdrpTransparentMaterial(tex, p.Opacity);
            if (p.Renderer != null) p.Renderer.sharedMaterial = p.Material;

            p.Visible = true;
            SyncPlaneTransform(p);
            return true;
        }
        catch (Exception ex)
        {
            Plugin.ModLog.LogWarning($"ReferenceBlueprints.LoadImage({path}): {ex.Message}");
            DesignEditor.Instance?.Say("Could not load reference image: " + ex.Message, 5);
            return false;
        }
    }

    static void SyncPlaneTransform(PlaneState p)
    {
        if (p.Go == null) return;
        bool shouldShow = p.Visible && !hiddenForCapture;
        if (p.Go.activeSelf != shouldShow) p.Go.SetActive(shouldShow);
        if (p.Material != null) ApplyMaterialOpacity(p.Material, p.Opacity);

        float w = Math.Clamp(p.ScaleMeters, 0.2f, 50f);
        float h = w / Math.Max(0.1f, p.Aspect);
        float sx = p.FlipH ? -w : w;

        p.Go.transform.position = new Vector3(p.OffsetMm.x / 1000f, p.OffsetMm.y / 1000f, p.OffsetMm.z / 1000f);
        p.Go.transform.rotation = p.Slot switch
        {
            PlaneSlot.Side => Quaternion.Euler(0f, -90f, 0f),
            PlaneSlot.Top => Quaternion.Euler(90f, 0f, 0f),
            PlaneSlot.Front => Quaternion.Euler(0f, 180f, 0f),
            _ => Quaternion.identity,
        };
        p.Go.transform.localScale = new Vector3(sx, h, 1f);
    }

    static void FitToTankBounds(PlaneState p)
    {
        if (DesignEditor.Instance is not { IsReady: true } editor) return;
        bool any = false;
        Bounds b = default;
        foreach (var part in editor.AllParts())
        {
            if (part == null) continue;
            var renderers = part.GetComponentsInChildren<Renderer>();
            if (renderers == null) continue;
            for (int i = 0; i < renderers.Length; i++)
            {
                var r = renderers[i];
                if (r == null || !r.enabled) continue;
                if (!any) { b = r.bounds; any = true; }
                else b.Encapsulate(r.bounds);
            }
        }
        if (!any) { DesignEditor.Instance?.Say("No tank bounds found.", 3); return; }

        p.ScaleMeters = p.Slot switch
        {
            PlaneSlot.Side => Math.Clamp(b.size.z, 1f, 30f),
            PlaneSlot.Top => Math.Clamp(b.size.x, 1f, 30f),
            _ => Math.Clamp(b.size.x, 1f, 30f),
        };
        p.OffsetMm = p.Slot switch
        {
            PlaneSlot.Side => new Vector3((b.min.x - 0.5f) * 1000f, b.center.y * 1000f, b.center.z * 1000f),
            PlaneSlot.Top => new Vector3(b.center.x * 1000f, Math.Max(0.02f, b.min.y - 0.05f) * 1000f, b.center.z * 1000f),
            PlaneSlot.Front => new Vector3(b.center.x * 1000f, b.center.y * 1000f, (b.min.z - 0.5f) * 1000f),
            _ => new Vector3(b.center.x * 1000f, b.center.y * 1000f, (b.max.z + 0.5f) * 1000f),
        };
        SyncPlaneTransform(p);
        DesignEditor.Instance?.Say($"Fitted {p.Slot} blueprint to tank bounds ({p.ScaleMeters:0.00} m).", 3);
    }

    internal static void Tick()
    {
        PointerOver = false;

        // Auto-hide all reference planes during PhotoShot / DrawingSheet capture and restore immediately after
        bool cap = PhotoShot.Capturing || DrawingSheet.Capturing;
        if (cap != hiddenForCapture)
        {
            hiddenForCapture = cap;
            foreach (var p in planes)
                if (p.Go != null) p.Go.SetActive(p.Visible && !hiddenForCapture);
        }

        if (!isOpen) return;
        if (DesignEditor.Instance?.IsReady != true) { Close(); return; }

        // Window pointer hover, header drag, button/row clicks, and scroll-wheel stepping via Mouse.current
        if (Mouse.current is { } mouseInput)
        {
            Vector2 mp = MouseGuiPos();
            if (hasLayout && (lastWinRect.Contains(mp) || draggingHeader))
            {
                PointerOver = true;
                InputShield.Claim();
            }

            if (draggingHeader)
            {
                if (mouseInput.leftButton.isPressed)
                {
                    popupPos = mp - headerDragOffset;
                    popupPos = ClampedPopupPos();
                }
                else
                {
                    draggingHeader = false;
                }
            }
            else if (hasLayout && mouseInput.leftButton.wasPressedThisFrame && lastWinRect.Contains(mp))
            {
                if (lastCloseRect.Contains(mp))
                {
                    Close();
                    return;
                }
                if (lastHeaderRect.Contains(mp))
                {
                    draggingHeader = true;
                    headerDragOffset = mp - popupPos;
                    return;
                }
                for (int i = 0; i < hitRects.Count; i++)
                {
                    if (hitRects[i].Rect.Contains(mp))
                    {
                        hitRects[i].OnClick();
                        return;
                    }
                }
            }

            if (hasLayout)
            {
                float sy = mouseInput.scroll.ReadValue().y;
                if (MathF.Abs(sy) > 0.01f && lastWinRect.Contains(mp))
                {
                    for (int i = 0; i < scrollRects.Count; i++)
                    {
                        if (scrollRects[i].Rect.Contains(mp))
                        {
                            scrollRects[i].OnScroll(sy);
                            break;
                        }
                    }
                }
            }
        }

        // 2-Point Scale Calibrator click capture
        if (calibrating && Mouse.current is { } mouse && Camera.main is { } cam)
        {
            var cur = planes[selectedSlot];
            if (Keyboard.current?.escapeKey.wasPressedThisFrame == true || mouse.rightButton.wasPressedThisFrame)
            {
                calibrating = false;
                calibPt1 = null;
                DesignEditor.Instance?.Say("2-Point scale calibration cancelled.", 3);
                return;
            }
            if (cur.Go != null && mouse.leftButton.wasPressedThisFrame && !PointerOver)
            {
                var mp = mouse.position.ReadValue();
                var ray = cam.ScreenPointToRay(new Vector3(mp.x, mp.y, 0f));
                var plane = new Plane(cur.Go.transform.forward, cur.Go.transform.position);
                if (plane.Raycast(ray, out float enter) && enter > 0f)
                {
                    Vector3 hit = ray.GetPoint(enter);
                    if (!calibPt1.HasValue)
                    {
                        calibPt1 = hit;
                        DesignEditor.Instance?.Say("2-Pt Calib: click second reference point on the blueprint...", 5);
                    }
                    else
                    {
                        float measuredM = Vector3.Distance(calibPt1.Value, hit);
                        if (measuredM > 0.05f)
                        {
                            float ratio = (calibTargetMm / 1000f) / measuredM;
                            cur.ScaleMeters = Math.Clamp(cur.ScaleMeters * ratio, 0.2f, 50f);
                            SyncPlaneTransform(cur);
                            DesignEditor.Instance?.Say($"Calibrated {cur.Slot} scale to {cur.ScaleMeters:0.00} m.", 4);
                        }
                        calibrating = false;
                        calibPt1 = null;
                    }
                }
            }
            return;
        }

        // Inline numeric typing (Keyboard.current only — zero GUI.TextField)
        if (typingField != FieldId.None && Keyboard.current is { } kb)
        {
            if (kb.escapeKey.wasPressedThisFrame) { typingField = FieldId.None; typingBuf.Clear(); }
            else if (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame) CommitTyped();
            else if (kb.backspaceKey.wasPressedThisFrame) typingBuf.Backspace();
            else if (kb.minusKey.wasPressedThisFrame || kb.numpadMinusKey.wasPressedThisFrame) typingBuf.ToggleSign();
            else if (kb.periodKey.wasPressedThisFrame || kb.numpadPeriodKey.wasPressedThisFrame) typingBuf.AppendDot();
            else
            {
                for (int d = 0; d <= 9; d++)
                {
                    if (kb[(Key)((int)Key.Digit0 + d)].wasPressedThisFrame || kb[(Key)((int)Key.Numpad0 + d)].wasPressedThisFrame)
                        typingBuf.AppendDigit((char)('0' + d));
                }
            }
        }
        else if (Keyboard.current?.escapeKey.wasPressedThisFrame == true)
        {
            Close();
        }
    }

    static void CommitTyped()
    {
        var f = typingField;
        typingField = FieldId.None;
        var p = planes[selectedSlot];
        var (min, max) = f switch
        {
            FieldId.Opacity => (5f, 100f),
            FieldId.Scale => (0.2f, 50f),
            _ => (-25000f, 25000f),
        };
        if (typingBuf.TryParse(min, max, out float v))
        {
            switch (f)
            {
                case FieldId.Opacity: p.Opacity = v / 100f; break;
                case FieldId.Scale: p.ScaleMeters = v; break;
                case FieldId.OffX: p.OffsetMm.x = v; break;
                case FieldId.OffY: p.OffsetMm.y = v; break;
                case FieldId.OffZ: p.OffsetMm.z = v; break;
            }
            SyncPlaneTransform(p);
        }
        typingBuf.Clear();
    }

    static void EnsureStyles()
    {
        titleStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 12, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft, normal = { textColor = SprocketGlTheme.Amber } };
        labelStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, alignment = TextAnchor.MiddleLeft, normal = { textColor = SprocketGlTheme.Ink } };
        valueStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, normal = { textColor = SprocketGlTheme.Ink } };
        btnStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, normal = { textColor = SprocketGlTheme.Ink } };
        dimStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 10, alignment = TextAnchor.MiddleCenter, normal = { textColor = SprocketGlTheme.Dim } };
    }

    internal static void Draw()
    {
        if (!isOpen || Event.current?.type != EventType.Repaint) return;
        EnsureStyles();

        hitRects.Clear();
        scrollRects.Clear();

        float w = 340f;
        float headerH = 28f;
        float h = 320f;
        Vector2 pos = ClampedPopupPos();

        var win = new Rect(pos.x, pos.y, w, h);
        var header = new Rect(win.x, win.y, w, headerH);
        var closeBtn = new Rect(win.xMax - 28f, win.y + 3f, 22f, 22f);

        lastWinRect = win;
        lastHeaderRect = header;
        lastCloseRect = closeBtn;
        hasLayout = true;

        Vector2 mp = MouseGuiPos();

        if (SprocketGlTheme.EnsureMaterial())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(win, SprocketGlTheme.Back);
                    SprocketGlTheme.DrawQuad(header, SprocketGlTheme.Raised);
                    SprocketGlTheme.DrawRectOutline(win, SprocketGlTheme.Amber);
                    SprocketGlTheme.DrawQuad(closeBtn, closeBtn.Contains(mp) ? SprocketGlTheme.Hover : SprocketGlTheme.Field);
                }
            }
            finally { GL.PopMatrix(); }
        }

        var p = planes[selectedSlot];

        SprocketGlTheme.WithCleanGuiColor(() =>
        {
            GUI.Label(new Rect(win.x + 10f, win.y, w - 44f, headerH), "3D BLUEPRINTS", titleStyle);
            GUI.Label(closeBtn, "×", btnStyle);

            float x = win.x + 10f, rw = w - 20f, y = win.y + headerH + 8f;

            // Top utility row: Open Folder · Fit to Tank · 2-Pt Scale Calib
            float bw3 = (rw - 8f) / 3f;
            DrawButton(new Rect(x, y, bw3, 24f), "Open Folder", mp, () => { OpenFolder(); RefreshFiles(); });
            DrawButton(new Rect(x + bw3 + 4f, y, bw3, 24f), "Fit to Tank", mp, () => FitToTankBounds(p));
            DrawButton(new Rect(x + (bw3 + 4f) * 2f, y, bw3, 24f), calibrating ? "Calibrating..." : "2-Pt Calib", mp, () =>
            {
                if (p.Go == null) DesignEditor.Instance?.Say("Load an image on this plane first.", 3);
                else { calibrating = !calibrating; calibPt1 = null; if (calibrating) DesignEditor.Instance?.Say($"2-Pt Calib ({calibTargetMm:0} mm): click 2 points on the {p.Slot} plane...", 6); }
            }, calibrating);
            y += 30f;

            // Plane selector tabs: Side / Top / Front / Rear
            float tw = (rw - 12f) / 4f;
            for (int i = 0; i < 4; i++)
            {
                int slotIdx = i;
                string tabLbl = planes[i].Visible ? SlotNames[i] + " ●" : SlotNames[i];
                DrawButton(new Rect(x + i * (tw + 4f), y, tw, 24f), tabLbl, mp, () =>
                {
                    selectedSlot = slotIdx;
                    typingField = FieldId.None;
                }, i == selectedSlot);
            }
            y += 30f;

            // Image cycler
            string imgName = string.IsNullOrEmpty(p.FilePath)
                ? (availableFiles.Count == 0 ? "(No PNG/JPG in References)" : "(Click to pick image)")
                : Path.GetFileName(p.FilePath);
            DrawCycleRow(x, y, rw, "Image", imgName, mp, imgDir =>
            {
                RefreshFiles();
                if (availableFiles.Count > 0)
                {
                    int curIdx = availableFiles.FindIndex(f => string.Equals(f, p.FilePath, StringComparison.OrdinalIgnoreCase));
                    int nextIdx = curIdx < 0 ? 0 : (curIdx + imgDir + availableFiles.Count) % availableFiles.Count;
                    LoadImageIntoPlane(p, availableFiles[nextIdx]);
                }
                else DesignEditor.Instance?.Say("Drop PNG/JPG files into Documents\\My Games\\Sprocket\\Blueprints\\References", 5);
            });
            y += 26f;

            // Visible + Flip H
            float halfW = (rw - 6f) * 0.5f;
            DrawButton(new Rect(x, y, halfW, 24f), p.Visible ? "Visible: ON" : "Visible: OFF", mp, () =>
            {
                if (!p.Visible && p.Go == null && availableFiles.Count > 0) LoadImageIntoPlane(p, availableFiles[0]);
                else { p.Visible = !p.Visible; SyncPlaneTransform(p); }
            }, p.Visible);
            DrawButton(new Rect(x + halfW + 6f, y, halfW, 24f), p.FlipH ? "Flip H: ON" : "Flip H: OFF", mp, () =>
            {
                p.FlipH = !p.FlipH;
                SyncPlaneTransform(p);
            }, p.FlipH);
            y += 30f;

            // Opacity, Scale (m), X / Y / Z Offset (mm)
            DrawStepRow(x, y, rw, "Opacity", FieldId.Opacity, $"{p.Opacity * 100f:0}%", 5f, v => { p.Opacity = Math.Clamp(v / 100f, 0.05f, 1f); SyncPlaneTransform(p); }, p.Opacity * 100f, mp);
            y += 26f;
            DrawStepRow(x, y, rw, "Scale (m)", FieldId.Scale, $"{p.ScaleMeters:0.00} m", 0.25f, v => { p.ScaleMeters = Math.Clamp(v, 0.2f, 50f); SyncPlaneTransform(p); }, p.ScaleMeters, mp);
            y += 26f;
            DrawStepRow(x, y, rw, "Offset X", FieldId.OffX, $"{p.OffsetMm.x:0} mm", 100f, v => { p.OffsetMm.x = v; SyncPlaneTransform(p); }, p.OffsetMm.x, mp);
            y += 26f;
            DrawStepRow(x, y, rw, "Offset Y", FieldId.OffY, $"{p.OffsetMm.y:0} mm", 100f, v => { p.OffsetMm.y = v; SyncPlaneTransform(p); }, p.OffsetMm.y, mp);
            y += 26f;
            DrawStepRow(x, y, rw, "Offset Z", FieldId.OffZ, $"{p.OffsetMm.z:0} mm", 100f, v => { p.OffsetMm.z = v; SyncPlaneTransform(p); }, p.OffsetMm.z, mp);
            y += 28f;

            GUI.Label(new Rect(x, y, rw, 16f), "Click value to type · Auto-hides during F8/F9 captures", dimStyle);
        });
    }

    static void DrawButton(Rect rect, string text, Vector2 mp, Action onClick, bool active = false)
    {
        bool hov = rect.Contains(mp);
        if (SprocketGlTheme.EnsureMaterial())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(rect, active ? SprocketGlTheme.AmberFill : hov ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
                    SprocketGlTheme.DrawRectOutline(rect, (active || hov) ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);
                }
            }
            finally { GL.PopMatrix(); }
        }
        GUI.Label(rect, text, btnStyle);
        hitRects.Add((rect, onClick));
    }

    static void DrawCycleRow(float x, float y, float w, string label, string value, Vector2 mp, Action<int> onCycle)
    {
        var field = new Rect(x + 86f, y + 1f, w - 86f, 22f);
        var prev = new Rect(field.x, field.y, 22f, field.height);
        var next = new Rect(field.xMax - 22f, field.y, 22f, field.height);
        var rest = new Rect(prev.xMax, field.y, field.xMax - prev.xMax, field.height);
        bool hov = field.Contains(mp);
        if (SprocketGlTheme.EnsureMaterial())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(field, hov ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
                    SprocketGlTheme.DrawQuad(prev, prev.Contains(mp) ? SprocketGlTheme.Hover : SprocketGlTheme.Field);
                    SprocketGlTheme.DrawQuad(next, next.Contains(mp) ? SprocketGlTheme.Hover : SprocketGlTheme.Field);
                    SprocketGlTheme.DrawRectOutline(field, hov ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);
                }
            }
            finally { GL.PopMatrix(); }
        }
        GUI.Label(new Rect(x, y, 82f, 24f), label, labelStyle);
        GUI.Label(prev, "‹", btnStyle);
        GUI.Label(next, "›", btnStyle);
        GUI.Label(new Rect(prev.xMax + 2f, field.y, next.xMin - prev.xMax - 4f, field.height), value, valueStyle);
        hitRects.Add((prev, () => onCycle(-1)));
        hitRects.Add((rest, () => onCycle(1)));
    }

    static float StepDelta(float step)
    {
        bool shift = Keyboard.current?.shiftKey.isPressed == true;
        bool ctrl = Keyboard.current?.ctrlKey.isPressed == true;
        return step * (shift ? 0.2f : ctrl ? 5f : 1f);
    }

    static void DrawStepRow(float x, float y, float w, string label, FieldId id, string formatted, float step, Action<float> setVal, float curVal, Vector2 mp)
    {
        var field = new Rect(x + 86f, y + 1f, w - 86f, 22f);
        var minus = new Rect(field.x, field.y, 22f, field.height);
        var plus = new Rect(field.xMax - 22f, field.y, 22f, field.height);
        var mid = new Rect(minus.xMax, field.y, plus.xMin - minus.xMax, field.height);
        bool typing = typingField == id;
        bool hov = field.Contains(mp);
        if (SprocketGlTheme.EnsureMaterial())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(field, SprocketGlTheme.Field);
                    SprocketGlTheme.DrawQuad(minus, minus.Contains(mp) ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
                    SprocketGlTheme.DrawQuad(plus, plus.Contains(mp) ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
                    SprocketGlTheme.DrawRectOutline(field, (typing || hov) ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);
                }
            }
            finally { GL.PopMatrix(); }
        }
        GUI.Label(new Rect(x, y, 82f, 24f), label, labelStyle);
        GUI.Label(minus, "-", btnStyle);
        GUI.Label(plus, "+", btnStyle);
        GUI.Label(mid, typing ? typingBuf.Text + "|" : formatted, valueStyle);

        hitRects.Add((minus, () => { typingField = FieldId.None; setVal(curVal - StepDelta(step)); }));
        hitRects.Add((plus, () => { typingField = FieldId.None; setVal(curVal + StepDelta(step)); }));
        hitRects.Add((mid, () => { typingField = id; typingBuf.Clear(); }));
        scrollRects.Add((field, sy => setVal(curVal + (sy > 0f ? StepDelta(step) : -StepDelta(step)))));
    }
}
