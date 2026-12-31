using System.Diagnostics;
using System.Runtime.InteropServices;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Sprocket.VehicleDesigner;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace SprocketQoL;

/// Interactive Drawing Sheet Studio with realtime preview, style presets (Clean, Book Print, Vintage Manual,
/// Technical Blueprint), expanded tone/line/paper settings, and full-resolution PNG export.
[HarmonyPatch]
public static class DrawingStudio
{
    static GameObject? canvasObject, panel;
    static readonly List<UnityAction> listeners = new();
    static readonly List<UnityAction<float>> sliderListeners = new();
    static readonly List<UnityAction<string>> textListeners = new();
    static readonly List<InputActionMap> suspended = new();
    static TMP_FontAsset? font;
    static IntPtr target, inputTarget, inputEditor;
    static int releaseAt;
    static bool capturingForStudio, rebuild, dirtyPreview;
    static float nextPreviewAt;

    static DrawingSheet.CapturedSheet? captured;
    static Texture2D? previewTex;
    static byte[]? rgbaBuffer;
    static Il2CppStructArray<byte>? uploadBuffer;
    static RawImage? previewImage;
    static RectTransform? previewRect;
    static TextMeshProUGUI? statusLabel, zoomLabel;
    static readonly Dictionary<string, TextMeshProUGUI> valueLabels = new();

    // Background color picker & hex code UI state
    static bool pickerOpen;
    static bool draggingSv, draggingHue;
    static float pickerH, pickerS, pickerV = 1f;
    static RectTransform? pickerRect, svRect, hueRect, svCursorRect, hueCursorRect;
    static RawImage? svImage, hueImage;
    static Texture2D? svTex, hueTex;
    static Image? bgSwatchImg, pickerPreviewImg;
    static TMP_InputField? hexInput;
    static TextMeshProUGUI? pickerRgbLabel;
    static readonly (string Name, string Hex)[] QuickBgSwatches =
    {
        ("White", "#FFFFFF"),
        ("Cream", "#F6F1E5"),
        ("Aged", "#EADFC6"),
        ("Grey", "#EEF0F2"),
        ("Blueprint", "#1B3B6F"),
        ("Slate", "#1E242B"),
        ("Olive", "#2B3026"),
        ("Black", "#121414"),
    };

    static DrawingPreviewTab activeTab = DrawingPreviewTab.Colour;
    static DrawingStylePreset activePreset = DrawingStylePreset.Clean;
    static DrawingStudioSettings settings = DrawingStudioSettings.FromPreset(DrawingStylePreset.Clean);
    static DrawingStudioMath.PreviewViewport viewport = DrawingStudioMath.PreviewViewport.Fit;
    static bool draggingStage;
    static Vector2 lastMousePos;
    static float lastClickTime = -1f;
    static string statusMessage = "";

    internal static bool IsOpen => canvasObject != null;
    internal static bool BlocksInput => IsOpen || capturingForStudio || Time.frameCount <= releaseAt;

    [HarmonyPrefix, HarmonyPatch(typeof(VehicleEditor), nameof(VehicleEditor.UpdatePointerOperators))]
    static bool BlockPointer() => !BlocksInput;

    internal static void Toggle()
    {
        if (IsOpen) Close();
        else Open();
    }

    internal static void OpenPhotosFolder()
    {
        try
        {
            string dir = DrawingSheet.PhotosDirectory();
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            statusMessage = "Couldn't open Photos folder: " + ex.Message;
            if (statusLabel != null) statusLabel.text = statusMessage;
            Plugin.ModLog.LogWarning($"Drawing Studio OpenPhotosFolder: {ex.Message}");
        }
    }

    internal static void Open()
    {
        if (IsOpen || capturingForStudio) return;
        var editor = DesignEditor.Instance;
        if (editor?.IsReady != true || editor.IsBusy || editor.Core?.Editor?.OperationInProgress == true || DrawingSheet.Capturing || PhotoShot.Capturing)
        {
            editor?.Say("Finish the current editor action or capture before opening Drawing Studio.");
            return;
        }
        target = editor.Core!.Target.Pointer;
        settings = DrawingSheet.CurrentSettings();
        SyncPickerFromSettings();
        pickerOpen = false;
        draggingSv = draggingHue = false;
        Enum.TryParse(Plugin.DrawingStylePreset?.Value ?? "Clean", true, out activePreset);
        viewport = DrawingStudioMath.PreviewViewport.Fit;
        draggingStage = false;
        statusMessage = "Capturing 4 orthographic views for realtime preview...";
        StartCapture();
    }

    static void StartCapture()
    {
        // Hide the modal while the camera captures the live vehicle so the UI never blocks or stalls.
        if (canvasObject != null) canvasObject.SetActive(false);
        capturingForStudio = true;
        if (!DrawingSheet.CaptureForStudio(OnCaptured))
        {
            capturingForStudio = false;
            if (canvasObject != null) canvasObject.SetActive(true);
            DesignEditor.Instance?.Say("Drawing Studio: couldn't start capture right now.", 5);
        }
    }

    static void OnCaptured(DrawingSheet.CapturedSheet? sheet)
    {
        capturingForStudio = false;
        if (sheet == null || DesignEditor.Instance?.IsReady != true || DesignEditor.Instance.Core?.Target?.Pointer != target)
        {
            Close();
            return;
        }
        captured = sheet;
        statusMessage = $"Ready · {sheet.Width}×{sheet.Height} px ({sheet.Scale:0} px/m) · Preview {sheet.PreviewWidth}×{sheet.PreviewHeight}";
        if (!IsOpen)
        {
            try
            {
                SuspendInputs();
                font = NativeUi.Font();
                if (font == null) throw new InvalidOperationException("The game's UI font is not ready; try again after selecting a structure.");
                canvasObject = NativeUi.Canvas("QoL Drawing Studio");
                BuildPanel();
            }
            catch (Exception ex)
            {
                Plugin.ModLog.LogError($"Drawing Studio: {ex}");
                Close();
                return;
            }
        }
        else
        {
            canvasObject!.SetActive(true);
            rebuild = true;
        }
        dirtyPreview = true;
        nextPreviewAt = 0f;
    }

    internal static void Update()
    {
        if (!IsOpen && !capturingForStudio && Time.frameCount > releaseAt) RestoreInputs();
        if (!IsOpen) return;
        if (DesignEditor.Instance?.IsReady != true || DesignEditor.Instance.Core?.Target?.Pointer != target)
        {
            Close();
            return;
        }
        if (Keyboard.current?.escapeKey.wasPressedThisFrame == true && !capturingForStudio)
        {
            if (hexInput != null && hexInput.isFocused)
            {
                UnityEngine.EventSystems.EventSystem.current?.SetSelectedGameObject(null);
            }
            else if (pickerOpen)
            {
                pickerOpen = false;
                draggingSv = draggingHue = false;
                rebuild = true;
            }
            else
            {
                Close();
                return;
            }
        }
        if (!capturingForStudio)
        {
            HandleColorPickerInput();
            HandleStageNavigation();
        }
        if (rebuild)
        {
            rebuild = false;
            BuildPanel();
            dirtyPreview = true;
            nextPreviewAt = 0f;
        }
        if (dirtyPreview && Time.unscaledTime >= nextPreviewAt)
        {
            dirtyPreview = false;
            RefreshPreview();
        }
    }

    static void HandleStageNavigation()
    {
        if (previewRect == null || previewImage == null || Mouse.current == null) return;
        var mouse = Mouse.current;
        var mousePos = mouse.position.ReadValue();
        bool overPicker = pickerOpen && pickerRect != null && RectTransformUtility.RectangleContainsScreenPoint(pickerRect, mousePos);
        bool overStage = !overPicker && !draggingSv && !draggingHue && RectTransformUtility.RectangleContainsScreenPoint(previewRect, mousePos);

        if (overStage)
        {
            float scrollY = mouse.scroll.ReadValue().y;
            if (MathF.Abs(scrollY) > 0.01f &&
                RectTransformUtility.ScreenPointToLocalPointInRectangle(previewRect, mousePos, null, out var localPt))
            {
                var r = previewRect.rect;
                float nx = (localPt.x - r.xMin) / MathF.Max(1f, r.width);
                float ny = (localPt.y - r.yMin) / MathF.Max(1f, r.height);
                float factor = scrollY > 0f ? 1.18f : (1f / 1.18f);
                viewport = DrawingStudioMath.ZoomAt(viewport, factor, nx, ny);
                ApplyViewportUv();
            }
        }

        if (mouse.leftButton.wasPressedThisFrame && overStage)
        {
            float now = Time.unscaledTime;
            if (now - lastClickTime < 0.3f)
            {
                ResetZoom();
                lastClickTime = -1f;
                draggingStage = false;
            }
            else
            {
                lastClickTime = now;
                draggingStage = viewport.Zoom > 1.001f;
                lastMousePos = mousePos;
            }
        }

        if (draggingStage)
        {
            if (mouse.leftButton.isPressed)
            {
                var delta = mousePos - lastMousePos;
                lastMousePos = mousePos;
                if (delta.sqrMagnitude > 0.01f)
                {
                    var r = previewRect.rect;
                    viewport = DrawingStudioMath.PanBy(viewport, delta.x / MathF.Max(1f, r.width), delta.y / MathF.Max(1f, r.height));
                    ApplyViewportUv();
                }
            }
            else
            {
                draggingStage = false;
            }
        }
    }

    static void ResetZoom()
    {
        viewport = DrawingStudioMath.PreviewViewport.Fit;
        draggingStage = false;
        ApplyViewportUv();
    }

    static void ApplyViewportUv()
    {
        if (previewImage != null)
        {
            var (u, v, w, h) = DrawingStudioMath.ViewportUvRect(viewport);
            previewImage.uvRect = new Rect(u, v, w, h);
        }
        if (zoomLabel != null)
            zoomLabel.text = viewport.Zoom <= 1.01f ? "Zoom 1.0×" : $"Reset {viewport.Zoom:0.0}×";
    }

    internal static void LeftEditor()
    {
        Close();
        RestoreInputs();
    }

    static void Close()
    {
        if (canvasObject != null) { canvasObject.SetActive(false); UnityEngine.Object.Destroy(canvasObject); }
        if (previewTex != null) { UnityEngine.Object.Destroy(previewTex); previewTex = null; }
        if (svTex != null) { UnityEngine.Object.Destroy(svTex); svTex = null; }
        if (hueTex != null) { UnityEngine.Object.Destroy(hueTex); hueTex = null; }
        canvasObject = panel = null;
        previewImage = null; previewRect = null; statusLabel = null; zoomLabel = null; font = null;
        pickerRect = svRect = hueRect = svCursorRect = hueCursorRect = null;
        svImage = hueImage = null; bgSwatchImg = pickerPreviewImg = null; hexInput = null; pickerRgbLabel = null;
        pickerOpen = draggingSv = draggingHue = false;
        rgbaBuffer = null; uploadBuffer = null;
        viewport = DrawingStudioMath.PreviewViewport.Fit;
        draggingStage = false; lastClickTime = -1f;
        listeners.Clear(); sliderListeners.Clear(); textListeners.Clear(); valueLabels.Clear();
        captured = null; target = IntPtr.Zero;
        capturingForStudio = rebuild = dirtyPreview = false;
        releaseAt = Time.frameCount + 2;
    }

    static void SuspendInputs()
    {
        if (suspended.Count > 0) return;
        inputTarget = DesignEditor.Instance?.Core?.Target?.Pointer ?? IntPtr.Zero;
        inputEditor = DesignEditor.Instance?.Core?.Editor?.Pointer ?? IntPtr.Zero;
        foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppType.Of<InputActionAsset>()))
        {
            var asset = o.TryCast<InputActionAsset>();
            if (asset?.FindActionMap("MeshEdit", false) == null) continue;
            foreach (string name in new[] { "Core", "MeshEdit", "Camera" })
                if (asset.FindActionMap(name, false) is { enabled: true } map && !suspended.Any(m => m.Pointer == map.Pointer))
                { suspended.Add(map); map.Disable(); }
        }
    }

    static void RestoreInputs()
    {
        var editor = DesignEditor.Instance;
        if (editor?.IsReady == true && editor.Core?.Target?.Pointer == inputTarget && editor.Core?.Editor?.Pointer == inputEditor)
            foreach (var map in suspended)
                try { map.Enable(); } catch { }
        suspended.Clear();
        inputTarget = inputEditor = IntPtr.Zero;
    }

    static void ApplySetting(DrawingStudioSettings next, DrawingStylePreset preset = DrawingStylePreset.Custom, bool rebuildUi = false)
    {
        settings = next;
        activePreset = preset;
        DrawingSheet.SaveSettings(settings, activePreset);
        dirtyPreview = true;
        nextPreviewAt = Time.unscaledTime + 0.02f; // 50 Hz max during continuous slider drag
        if (rebuildUi) rebuild = true;
    }

    static void RefreshPreview()
    {
        if (captured == null || previewImage == null || previewRect == null) return;
        try
        {
            var rgb = captured.Composite(settings, activeTab, preview: true);
            int pw = captured.PreviewWidth, ph = captured.PreviewHeight;
            if (previewTex == null || previewTex.width != pw || previewTex.height != ph)
            {
                if (previewTex != null) UnityEngine.Object.Destroy(previewTex);
                previewTex = new Texture2D(pw, ph, TextureFormat.RGBA32, false);
                previewTex.filterMode = FilterMode.Bilinear;
                previewTex.wrapMode = TextureWrapMode.Clamp;
            }
            int byteCount = pw * ph * 4;
            if (rgbaBuffer == null || rgbaBuffer.Length != byteCount)
                rgbaBuffer = new byte[byteCount];
            DrawingStudioMath.RgbToRgba(rgb, rgbaBuffer);

            if (uploadBuffer == null || uploadBuffer.Length != byteCount)
                uploadBuffer = new Il2CppStructArray<byte>(byteCount);
            // Copy directly into the reusable IL2CPP array backing storage (4 * IntPtr.Size header) for zero-GC uploads.
            Marshal.Copy(rgbaBuffer, 0, IntPtr.Add(uploadBuffer.Pointer, 4 * IntPtr.Size), byteCount);
            previewTex.LoadRawTextureData(uploadBuffer);
            previewTex.Apply(false, false);
            previewImage.texture = previewTex;
            ApplyViewportUv();

            // Aspect-fit inside the 676x576 preview stage
            const float boxW = 676f, boxH = 576f;
            float aspect = pw / (float)Math.Max(1, ph);
            float drawW = boxW, drawH = boxW / aspect;
            if (drawH > boxH) { drawH = boxH; drawW = boxH * aspect; }
            previewRect.anchoredPosition = new Vector2(18f + (boxW - drawW) * 0.5f, -(96f + (boxH - drawH) * 0.5f));
            previewRect.sizeDelta = new Vector2(drawW, drawH);
        }
        catch (Exception ex)
        {
            statusMessage = "Preview error: " + ex.Message;
            if (statusLabel != null) statusLabel.text = statusMessage;
            Plugin.ModLog.LogError($"Drawing Studio preview: {ex}");
        }
    }

    // Authentic Sprocket base-game palette (matched directly to Battle Editor Ui.cs):
    // near-black olive-tinted panels, crisp white/dim text, 10% hairline edges, and Sprocket's signature amber accent.
    static readonly Color ColBack     = new(0.020f, 0.022f, 0.021f, 0.99f);
    static readonly Color ColSidebar  = new(0.055f, 0.058f, 0.056f, 1.00f);
    static readonly Color ColStage    = new(0.015f, 0.017f, 0.016f, 1.00f);
    static readonly Color ColRaised   = new(0.120f, 0.122f, 0.120f, 0.96f);
    static readonly Color ColHover    = new(0.200f, 0.202f, 0.198f, 1.00f);
    static readonly Color ColPressed  = new(0.070f, 0.072f, 0.070f, 1.00f);
    static readonly Color ColField    = new(0.200f, 0.200f, 0.200f, 0.92f);
    static readonly Color ColEdge     = new(1.000f, 1.000f, 1.000f, 0.10f);
    static readonly Color ColTitleLn  = new(1.000f, 1.000f, 1.000f, 0.35f);
    static readonly Color ColInk      = new(0.950f, 0.950f, 0.930f, 1.00f);
    static readonly Color ColDim      = new(0.620f, 0.620f, 0.600f, 1.00f);
    static readonly Color ColAmber    = new(0.930f, 0.620f, 0.300f, 1.00f);
    static readonly Color ColAmberBar = new(0.930f, 0.620f, 0.300f, 0.32f);
    static readonly Color ColClear    = new(0.000f, 0.000f, 0.000f, 0.00f);

    static void BuildPanel()
    {
        if (panel != null) { panel.SetActive(false); UnityEngine.Object.Destroy(panel); }
        listeners.Clear(); sliderListeners.Clear(); textListeners.Clear(); valueLabels.Clear();
        previewImage = null; previewRect = null; statusLabel = null; zoomLabel = null;
        pickerRect = svRect = hueRect = svCursorRect = hueCursorRect = null;
        svImage = hueImage = null; bgSwatchImg = pickerPreviewImg = null; hexInput = null; pickerRgbLabel = null;

        var rect = NativeUi.Node("Drawing Studio Panel", canvasObject!.transform, 0, 0, 1084, 736);
        rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0.5f, 0.5f);
        panel = rect.gameObject;
        panel.AddComponent<Image>().color = ColBack;
        AddBorder(panel.transform, 1084, 736, ColEdge);

        // Header: uppercase Sprocket title over thin 35% white line
        var hdr = NativeUi.Label(font, panel.transform, "DRAWING SHEET STUDIO", 18, 10, 320, 26, 20);
        hdr.color = ColInk;
        hdr.characterSpacing = 2f;
        var subHdr = NativeUi.Label(font, panel.transform, "SCROLL TO ZOOM · DRAG TO PAN", 312, 16, 200, 18, 11);
        subHdr.color = ColDim;
        subHdr.characterSpacing = 2f;
        var titleLine = NativeUi.Node("TitleLine", panel.transform, 18, 41, 1048, 1);
        var tlImg = titleLine.gameObject.AddComponent<Image>();
        tlImg.color = ColTitleLn; tlImg.raycastTarget = false;

        var zoomBtn = Btn(viewport.Zoom <= 1.01f ? "Zoom 1.0×" : $"Reset {viewport.Zoom:0.0}×", 522, 9, 98, 28, ResetZoom);
        zoomLabel = zoomBtn.GetComponentInChildren<TextMeshProUGUI>();
        Btn("Photos", 626, 9, 86, 28, OpenPhotosFolder);
        Btn("Re-capture", 718, 9, 104, 28, () => StartCapture());
        Btn("Reset", 828, 9, 74, 28, () =>
        {
            var clean = DrawingStudioSettings.FromPreset(DrawingStylePreset.Clean) with
            {
                ShowElevation = settings.ShowElevation,
                ShowTraverse = settings.ShowTraverse,
                ShowTurretRotation = settings.ShowTurretRotation,
            };
            ApplySetting(clean, DrawingStylePreset.Clean, rebuildUi: true);
            statusMessage = "Reset to Clean defaults.";
        });
        Btn("Close (Esc)", 908, 9, 158, 28, Close);

        // Left: Sheet View Tabs (Sprocket bracketed tabs)
        TabBtn("Colour", DrawingPreviewTab.Colour, 18, 48, 166);
        TabBtn("Lines", DrawingPreviewTab.Lines, 188, 48, 166);
        TabBtn("See-through", DrawingPreviewTab.SeeThrough, 358, 48, 166);
        TabBtn("Blueprint", DrawingPreviewTab.Blueprint, 528, 48, 166);

        // Left: Preview backdrop + hairline edge + RawImage
        var stage = NativeUi.Node("Preview Stage", panel.transform, 18, 84, 676, 592);
        stage.gameObject.AddComponent<Image>().color = ColStage;
        AddBorder(stage, 676, 592, ColEdge);
        previewRect = NativeUi.Node("Live Preview", panel.transform, 18, 96, 676, 576);
        previewImage = previewRect.gameObject.AddComponent<RawImage>();

        // Bottom-left status
        statusLabel = NativeUi.Label(font, panel.transform, statusMessage, 18, 686, 676, 36, 13);
        statusLabel.color = ColDim;

        // Right: Sidebar card (x = 702, y = 48, w = 364, h = 628)
        var sidebar = NativeUi.Node("Sidebar", panel.transform, 702, 48, 364, 628);
        sidebar.gameObject.AddComponent<Image>().color = ColSidebar;
        AddBorder(sidebar, 364, 628, ColEdge);

        // Right: Settings Column (x = 712, w = 344)
        float rx = 712, rw = 344, y = 56;
        Section("Style presets", rx, ref y, rw);
        float pw = 82;
        PresetBtn("Clean", DrawingStylePreset.Clean, rx, y, pw);
        PresetBtn("Book Print", DrawingStylePreset.BookPrint, rx + 87, y, pw);
        PresetBtn("Vintage", DrawingStylePreset.VintageManual, rx + 174, y, pw);
        PresetBtn("Blueprint", DrawingStylePreset.TechnicalBlue, rx + 261, y, pw);
        y += 32;

        Section("Lines & overlays", rx, ref y, rw);
        string lineText = settings.LineMode switch
        {
            DrawingLineMode.CleanOutlines => "Lines: Clean",
            DrawingLineMode.FullWireframe => "Lines: Full",
            _ => "Lines: Off"
        };
        Btn(lineText, rx, y, 132, 24, () =>
        {
            var nextMode = (DrawingLineMode)(((int)settings.LineMode + 1) % 3);
            ApplySetting(settings with { LineMode = nextMode }, rebuildUi: true);
        });
        Btn(settings.ShowRivets ? "Rivets: ON" : "Rivets: OFF", rx + 136, y, 102, 24, () =>
            ApplySetting(settings with { ShowRivets = !settings.ShowRivets }, rebuildUi: true), selected: settings.ShowRivets);
        Btn(settings.SeeThroughSilhouette ? "X-ray: Silh." : "X-ray: Wire", rx + 242, y, 102, 24, () =>
            ApplySetting(settings with { SeeThroughSilhouette = !settings.SeeThroughSilhouette }, rebuildUi: true));
        y += 28;

        SliderRow("Line strength", "%", rx, ref y, rw, 0, 100, settings.LineStrength, v => ApplySetting(settings with { LineStrength = v }));
        SliderRow("Line darkness", "%", rx, ref y, rw, 0, 100, settings.LineDarkness, v => ApplySetting(settings with { LineDarkness = v }));
        SliderRow("Line thickness", " px", rx, ref y, rw, 1, 4, settings.LineThickness, v => ApplySetting(settings with { LineThickness = MathF.Round(v) }));
        SliderRow("Crease angle", "°", rx, ref y, rw, 5, 60, settings.CreaseAngleDeg, v => ApplySetting(settings with { CreaseAngleDeg = MathF.Round(v) }));
        SliderRow("See-through mix", "%", rx, ref y, rw, 0, 100, settings.SeeThroughMix, v => ApplySetting(settings with { SeeThroughMix = v }));

        Section("Tone & book print", rx, ref y, rw);
        Btn($"Paper: {settings.PaperTone}", rx, y, 169, 24, () =>
        {
            var nextTone = (DrawingPaperTone)(((int)settings.PaperTone + 1) % 5);
            if (nextTone != DrawingPaperTone.Custom)
            {
                var (br, bg, bb) = DrawingStudioMath.PaperBase(nextTone);
                var nextHex = DrawingStudioMath.FormatHexColor(br, bg, bb);
                ApplySetting(settings with { PaperTone = nextTone, CustomBgHex = nextHex }, rebuildUi: true);
                SyncPickerFromSettings();
            }
            else
            {
                ApplySetting(settings with { PaperTone = DrawingPaperTone.Custom }, rebuildUi: true);
            }
        });
        var curGrid = settings.EffectiveGridMode;
        string gridLabel = curGrid switch
        {
            DrawingGridMode.Behind => "Grid: Behind",
            DrawingGridMode.Over => "Grid: Over",
            _ => "Grid: OFF",
        };
        Btn(gridLabel, rx + 175, y, 169, 24, () =>
        {
            var nextGrid = curGrid switch
            {
                DrawingGridMode.Off => DrawingGridMode.Behind,
                DrawingGridMode.Behind => DrawingGridMode.Over,
                _ => DrawingGridMode.Off,
            };
            ApplySetting(settings with { GridMode = nextGrid, BlueprintGrid = nextGrid != DrawingGridMode.Off }, rebuildUi: true);
        }, selected: curGrid != DrawingGridMode.Off);
        y += 28;

        BuildBgColorRow(rx, ref y, rw);

        SliderRow("Brightness", "", rx, ref y, rw, -50, 50, settings.Brightness, v => ApplySetting(settings with { Brightness = v }));
        SliderRow("Contrast", "", rx, ref y, rw, -50, 50, settings.Contrast, v => ApplySetting(settings with { Contrast = v }));
        SliderRow("Saturation", "", rx, ref y, rw, -100, 50, settings.Saturation, v => ApplySetting(settings with { Saturation = v }));
        SliderRow("Warmth (sepia)", "%", rx, ref y, rw, 0, 100, settings.Warmth, v => ApplySetting(settings with { Warmth = v }));
        SliderRow("Paper grain", "%", rx, ref y, rw, 0, 100, settings.PaperGrain, v => ApplySetting(settings with { PaperGrain = v }));
        SliderRow("Grid strength", "%", rx, ref y, rw, 0, 100, settings.GridStrength, v => ApplySetting(settings with { GridStrength = v }));
        SliderRow("Grid darkness", "%", rx, ref y, rw, 0, 100, settings.GridDarkness, v => ApplySetting(settings with { GridDarkness = v }));

        Section("Annotations (instant)", rx, ref y, rw);
        bool elev = settings.ShowElevation;
        bool trav = settings.ShowTraverse;
        bool turr = settings.ShowTurretRotation;
        Btn(elev ? "Gun elev: ON" : "Gun elev: OFF", rx, y, 111, 24, () =>
            ApplySetting(settings with { ShowElevation = !elev }, activePreset, rebuildUi: true), selected: elev);
        Btn(trav ? "Gun trav: ON" : "Gun trav: OFF", rx + 116, y, 111, 24, () =>
            ApplySetting(settings with { ShowTraverse = !trav }, activePreset, rebuildUi: true), selected: trav);
        Btn(turr ? "Turret: ON" : "Turret: OFF", rx + 232, y, 112, 24, () =>
            ApplySetting(settings with { ShowTurretRotation = !turr }, activePreset, rebuildUi: true), selected: turr);
        y += 28;

        Section("Capture lighting (re-capture)", rx, ref y, rw);
        SliderRow("Fullbright", "%", rx, ref y, rw, 5, 100, Plugin.FullbrightPercent?.Value ?? 25f, v =>
        {
            if (Plugin.FullbrightPercent != null) Plugin.FullbrightPercent.Value = MathF.Round(v);
            MeshTools.RefreshFullbright();
        });

        // Primary export buttons (Battle Editor Look.Primary: Raised + Amber uppercase text + Amber corner brackets)
        Btn($"Export {activeTab} PNG", 702, 684, 179, 34, () => Export(single: true), primary: true);
        Btn("Export All 4 PNGs", 887, 684, 179, 34, () => Export(single: false), primary: true);

        if (pickerOpen) BuildColorPickerPopover();
    }

    static (byte R, byte G, byte B) ActiveBgRgb() => DrawingStudioMath.PaperBase(settings.PaperTone, settings.CustomBgHex);

    static void SyncPickerFromSettings()
    {
        var (r, g, b) = ActiveBgRgb();
        (pickerH, pickerS, pickerV) = DrawingStudioMath.RgbToHsv(r, g, b);
    }

    static void SetCustomBgRgb(byte r, byte g, byte b, bool updateHexField = true, bool updateSvTexture = false)
    {
        string hex = DrawingStudioMath.FormatHexColor(r, g, b);
        var col = new Color32(r, g, b, 255);
        if (bgSwatchImg != null) bgSwatchImg.color = col;
        if (pickerPreviewImg != null) pickerPreviewImg.color = col;
        if (pickerRgbLabel != null) pickerRgbLabel.text = $"R {r}  ·  G {g}  ·  B {b}";
        if (updateHexField && hexInput != null) hexInput.SetTextWithoutNotify(hex);
        if (updateSvTexture) UpdateSvTexture();
        UpdatePickerCursors();
        ApplySetting(settings with { PaperTone = DrawingPaperTone.Custom, CustomBgHex = hex }, DrawingStylePreset.Custom, rebuildUi: false);
    }

    static void BuildBgColorRow(float x, ref float y, float w)
    {
        var lbl = NativeUi.Label(font, panel!.transform, "Bg color", x, y + 1, 76, 20, 12);
        lbl.alignment = TextAlignmentOptions.MidlineLeft;
        lbl.color = ColInk;

        var (br, bg, bb) = ActiveBgRgb();
        string curHex = DrawingStudioMath.FormatHexColor(br, bg, bb);

        // Live color swatch button (toggles picker popover)
        var swBtn = NativeUi.Click(font, listeners, panel.transform, "", x + 80, y, 30, 22, () =>
        {
            pickerOpen = !pickerOpen;
            if (pickerOpen) SyncPickerFromSettings();
            rebuild = true;
        });
        bgSwatchImg = swBtn.targetGraphic as Image;
        if (bgSwatchImg != null) bgSwatchImg.color = new Color32(br, bg, bb, 255);
        var scb = swBtn.colors;
        scb.normalColor = scb.highlightedColor = scb.selectedColor = scb.pressedColor = Color.white;
        swBtn.colors = scb;
        AddBorder(swBtn.transform, 30, 22, pickerOpen ? ColAmber : ColTitleLn);

        // Editable hex color code box (#RRGGBB)
        float hx = x + 116, hw = w - 196;
        var fieldNode = NativeUi.Node("BgHexInput", panel.transform, hx, y, hw, 22);
        var fieldBg = fieldNode.gameObject.AddComponent<Image>();
        fieldBg.color = ColField;
        AddBorder(fieldNode, hw, 22, ColEdge);

        var input = fieldNode.gameObject.AddComponent<TMP_InputField>();
        input.targetGraphic = fieldBg;
        var viewportNode = NativeUi.Node("TextArea", fieldNode, 6, 1, hw - 12, 20);
        viewportNode.gameObject.AddComponent<RectMask2D>();
        input.textViewport = viewportNode;
        var txt = NativeUi.Label(font, viewportNode, "", 0, 0, hw - 12, 20, 12);
        txt.alignment = TextAlignmentOptions.MidlineLeft;
        txt.color = ColInk;
        txt.enableWordWrapping = false;
        txt.overflowMode = TextOverflowModes.Overflow;
        input.textComponent = txt;
        input.lineType = TMP_InputField.LineType.SingleLine;
        input.characterLimit = 9;
        input.SetTextWithoutNotify(curHex);
        hexInput = input;

        var hexCb = DelegateSupport.ConvertDelegate<UnityAction<string>>((Action<string>)(val =>
        {
            if (!DrawingStudioMath.TryParseHexColor(val, out byte r, out byte g, out byte b)) return;
            (pickerH, pickerS, pickerV) = DrawingStudioMath.RgbToHsv(r, g, b);
            SetCustomBgRgb(r, g, b, updateHexField: false, updateSvTexture: pickerOpen);
        }))!;
        textListeners.Add(hexCb);
        input.onValueChanged.AddListener(hexCb);

        // Pick... toggle button
        Btn(pickerOpen ? "Close" : "Pick...", x + w - 74, y, 74, 22, () =>
        {
            pickerOpen = !pickerOpen;
            if (pickerOpen) SyncPickerFromSettings();
            rebuild = true;
        }, selected: pickerOpen);

        y += 27;
    }

    static void BuildColorPickerPopover()
    {
        const float pw = 248f, ph = 266f;
        float px = 446f, py = 186f;
        pickerRect = NativeUi.Node("BgColorPickerPopover", panel!.transform, px, py, pw, ph);
        pickerRect.gameObject.AddComponent<Image>().color = new Color(0.045f, 0.048f, 0.046f, 1f);
        AddBorder(pickerRect, pw, ph, ColAmber);

        var title = NativeUi.Label(font, pickerRect, "BACKGROUND COLOR", 10, 7, 170, 18, 11);
        title.color = ColAmber;
        title.fontStyle = FontStyles.Bold;
        title.characterSpacing = 2.5f;

        var closeBtn = NativeUi.Click(font, listeners, pickerRect, "×", pw - 26, 4, 22, 20, () =>
        {
            pickerOpen = false;
            draggingSv = draggingHue = false;
            rebuild = true;
        });
        if (closeBtn.targetGraphic is Image cImg) cImg.color = Color.white;
        var ccb = closeBtn.colors;
        ccb.normalColor = ColRaised; ccb.highlightedColor = ColHover; ccb.pressedColor = ColPressed; ccb.selectedColor = ColRaised;
        closeBtn.colors = ccb;
        if (closeBtn.GetComponentInChildren<TextMeshProUGUI>() is { } cTxt) { cTxt.fontSize = 14; cTxt.color = ColInk; }

        // 2D Saturation x Value square (194 x 144)
        EnsureHueTexture();
        UpdateSvTexture();
        svRect = NativeUi.Node("SvSquare", pickerRect, 10, 30, 194, 144);
        svImage = svRect.gameObject.AddComponent<RawImage>();
        svImage.texture = svTex;
        AddBorder(svRect, 194, 144, ColTitleLn);

        // Crosshair dot inside SV square
        svCursorRect = NativeUi.Node("SvCursor", svRect, 0, 0, 10, 10);
        svCursorRect.anchorMin = svCursorRect.anchorMax = Vector2.zero;
        svCursorRect.pivot = new Vector2(0.5f, 0.5f);
        var svCurBg = svCursorRect.gameObject.AddComponent<Image>();
        svCurBg.color = new Color(0f, 0f, 0f, 0.65f);
        svCurBg.raycastTarget = false;
        AddBorder(svCursorRect, 10, 10, Color.white);

        // Vertical Rainbow Hue bar (24 x 144)
        hueRect = NativeUi.Node("HueBar", pickerRect, 214, 30, 24, 144);
        hueImage = hueRect.gameObject.AddComponent<RawImage>();
        hueImage.texture = hueTex;
        AddBorder(hueRect, 24, 144, ColTitleLn);

        hueCursorRect = NativeUi.Node("HueCursor", hueRect, 0, 0, 28, 4);
        hueCursorRect.anchorMin = new Vector2(0.5f, 0f);
        hueCursorRect.anchorMax = new Vector2(0.5f, 0f);
        hueCursorRect.pivot = new Vector2(0.5f, 0.5f);
        var hueCurImg = hueCursorRect.gameObject.AddComponent<Image>();
        hueCurImg.color = Color.white;
        hueCurImg.raycastTarget = false;

        // 8 Quick Preset Swatches
        float sx = 10f, sy = 182f;
        for (int i = 0; i < QuickBgSwatches.Length; i++)
        {
            string swatchHex = QuickBgSwatches[i].Hex;
            DrawingStudioMath.TryParseHexColor(swatchHex, out byte sr, out byte sg, out byte sb);
            var sbBtn = NativeUi.Click(font, listeners, pickerRect, "", sx + i * 29f, sy, 25, 22, () =>
            {
                (pickerH, pickerS, pickerV) = DrawingStudioMath.RgbToHsv(sr, sg, sb);
                SetCustomBgRgb(sr, sg, sb, updateHexField: true, updateSvTexture: true);
            });
            if (sbBtn.targetGraphic is Image sImg) sImg.color = new Color32(sr, sg, sb, 255);
            var sc = sbBtn.colors;
            sc.normalColor = sc.highlightedColor = sc.selectedColor = sc.pressedColor = Color.white;
            sbBtn.colors = sc;
            AddBorder(sbBtn.transform, 25, 22, ColTitleLn);
        }

        // Bottom live preview chip + RGB readout + Done
        var (ar, ag, ab) = ActiveBgRgb();
        var prevNode = NativeUi.Node("PickerPreview", pickerRect, 10, 214, 34, 40);
        pickerPreviewImg = prevNode.gameObject.AddComponent<Image>();
        pickerPreviewImg.color = new Color32(ar, ag, ab, 255);
        pickerPreviewImg.raycastTarget = false;
        AddBorder(prevNode, 34, 40, ColTitleLn);

        pickerRgbLabel = NativeUi.Label(font, pickerRect, $"R {ar}  ·  G {ag}  ·  B {ab}", 52, 216, 128, 18, 11);
        pickerRgbLabel.color = ColInk;
        var hintLbl = NativeUi.Label(font, pickerRect, "Drag square or hue bar", 52, 236, 128, 16, 10);
        hintLbl.color = ColDim;

        var doneBtn = NativeUi.Click(font, listeners, pickerRect, "DONE", pw - 66, 222, 56, 26, () =>
        {
            pickerOpen = false;
            draggingSv = draggingHue = false;
            rebuild = true;
        });
        if (doneBtn.targetGraphic is Image dImg) dImg.color = Color.white;
        var dcb = doneBtn.colors;
        dcb.normalColor = ColRaised; dcb.highlightedColor = ColHover; dcb.pressedColor = ColPressed; dcb.selectedColor = ColRaised;
        doneBtn.colors = dcb;
        AddBrackets(doneBtn.transform, 56, 26, ColAmber, 5f, 1.5f);
        if (doneBtn.GetComponentInChildren<TextMeshProUGUI>() is { } dTxt)
        {
            dTxt.fontSize = 11; dTxt.color = ColAmber; dTxt.fontStyle = FontStyles.Bold; dTxt.characterSpacing = 1.5f;
        }

        UpdatePickerCursors();
    }

    static void EnsureHueTexture()
    {
        if (hueTex != null) return;
        const int w = 1, h = 128;
        hueTex = new Texture2D(w, h, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
        var bytes = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            float hue = (1f - y / (float)(h - 1)) * 360f;
            var (r, g, b) = DrawingStudioMath.HsvToRgb(hue, 1f, 1f);
            int q = y * 4;
            bytes[q] = r; bytes[q + 1] = g; bytes[q + 2] = b; bytes[q + 3] = 255;
        }
        var arr = new Il2CppStructArray<byte>(bytes.Length);
        Marshal.Copy(bytes, 0, IntPtr.Add(arr.Pointer, 4 * IntPtr.Size), bytes.Length);
        hueTex.LoadRawTextureData(arr);
        hueTex.Apply(false, false);
    }

    static void UpdateSvTexture()
    {
        const int w = 64, h = 64;
        if (svTex == null)
            svTex = new Texture2D(w, h, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
        var bytes = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            float v = y / (float)(h - 1);
            for (int x = 0; x < w; x++)
            {
                float s = x / (float)(w - 1);
                var (r, g, b) = DrawingStudioMath.HsvToRgb(pickerH, s, v);
                int q = (y * w + x) * 4;
                bytes[q] = r; bytes[q + 1] = g; bytes[q + 2] = b; bytes[q + 3] = 255;
            }
        }
        var arr = new Il2CppStructArray<byte>(bytes.Length);
        Marshal.Copy(bytes, 0, IntPtr.Add(arr.Pointer, 4 * IntPtr.Size), bytes.Length);
        svTex.LoadRawTextureData(arr);
        svTex.Apply(false, false);
        if (svImage != null) svImage.texture = svTex;
    }

    static void UpdatePickerCursors()
    {
        if (svCursorRect != null && svRect != null)
        {
            float w = svRect.rect.width > 1f ? svRect.rect.width : svRect.sizeDelta.x;
            float h = svRect.rect.height > 1f ? svRect.rect.height : svRect.sizeDelta.y;
            svCursorRect.anchoredPosition = new Vector2(Math.Clamp(pickerS, 0f, 1f) * w, Math.Clamp(pickerV, 0f, 1f) * h);
        }
        if (hueCursorRect != null && hueRect != null)
        {
            float h = hueRect.rect.height > 1f ? hueRect.rect.height : hueRect.sizeDelta.y;
            float ny = 1f - Math.Clamp(pickerH / 360f, 0f, 1f);
            hueCursorRect.anchoredPosition = new Vector2(0f, ny * h);
        }
    }

    static void HandleColorPickerInput()
    {
        if (!pickerOpen || Mouse.current is not { } mouse) return;
        var mp = mouse.position.ReadValue();
        if (mouse.leftButton.wasPressedThisFrame)
        {
            if (svRect != null && RectTransformUtility.RectangleContainsScreenPoint(svRect, mp))
                draggingSv = true;
            else if (hueRect != null && RectTransformUtility.RectangleContainsScreenPoint(hueRect, mp))
                draggingHue = true;
        }
        if (!mouse.leftButton.isPressed)
        {
            draggingSv = draggingHue = false;
            return;
        }
        if (draggingSv && svRect != null && RectTransformUtility.ScreenPointToLocalPointInRectangle(svRect, mp, null, out var svLocal))
        {
            var r = svRect.rect;
            pickerS = Math.Clamp((svLocal.x - r.xMin) / MathF.Max(1f, r.width), 0f, 1f);
            pickerV = Math.Clamp((svLocal.y - r.yMin) / MathF.Max(1f, r.height), 0f, 1f);
            var (cr, cg, cb) = DrawingStudioMath.HsvToRgb(pickerH, pickerS, pickerV);
            SetCustomBgRgb(cr, cg, cb, updateHexField: true, updateSvTexture: false);
        }
        else if (draggingHue && hueRect != null && RectTransformUtility.ScreenPointToLocalPointInRectangle(hueRect, mp, null, out var hueLocal))
        {
            var r = hueRect.rect;
            float ny = Math.Clamp((hueLocal.y - r.yMin) / MathF.Max(1f, r.height), 0f, 1f);
            pickerH = (1f - ny) * 359.9f;
            var (cr, cg, cb) = DrawingStudioMath.HsvToRgb(pickerH, pickerS, pickerV);
            SetCustomBgRgb(cr, cg, cb, updateHexField: true, updateSvTexture: true);
        }
    }

    static void AddBorder(Transform parent, float w, float h, Color color)
    {
        void Edge(string name, float x, float y, float ew, float eh)
        {
            var r = NativeUi.Node(name, parent, x, y, ew, eh);
            var img = r.gameObject.AddComponent<Image>();
            img.color = color;
            img.raycastTarget = false;
        }
        Edge("BTop", 0, 0, w, 1);
        Edge("BBot", 0, h - 1, w, 1);
        Edge("BLef", 0, 0, 1, h);
        Edge("BRig", w - 1, 0, 1, h);
    }

    /// Sprocket's signature 4-corner bracket mark (from Battle Editor Ui.Brackets).
    static void AddBrackets(Transform parent, float w, float h, Color color, float length = 6f, float thickness = 1.5f)
    {
        void Bar(string name, float x, float y, float bw, float bh)
        {
            var r = NativeUi.Node(name, parent, x, y, bw, bh);
            var img = r.gameObject.AddComponent<Image>();
            img.color = color;
            img.raycastTarget = false;
        }
        // Top-left
        Bar("TLH", 0, 0, length, thickness); Bar("TLV", 0, 0, thickness, length);
        // Top-right
        Bar("TRH", w - length, 0, length, thickness); Bar("TRV", w - thickness, 0, thickness, length);
        // Bottom-left
        Bar("BLH", 0, h - thickness, length, thickness); Bar("BLV", 0, h - length, thickness, length);
        // Bottom-right
        Bar("BRH", w - length, h - thickness, length, thickness); Bar("BRV", w - thickness, h - length, thickness, length);
    }

    static void Export(bool single)
    {
        if (captured == null) return;
        try
        {
            DrawingSheet.SaveSettings(settings, activePreset);
            string path = captured.Export(settings, single ? activeTab : null, includeBlueprint: true);
            statusMessage = single ? $"Saved {Path.GetFileName(path)} to Photos." : $"Saved all 4 sheets ({captured.SafeName}) to Photos.";
            if (statusLabel != null) statusLabel.text = statusMessage;
        }
        catch (Exception ex)
        {
            statusMessage = "Export failed: " + ex.Message;
            if (statusLabel != null) statusLabel.text = statusMessage;
            Plugin.ModLog.LogError($"Drawing Studio export: {ex}");
        }
    }

    static void Section(string title, float x, ref float y, float w)
    {
        var lbl = NativeUi.Label(font, panel!.transform, title.ToUpperInvariant(), x, y, w, 16, 11);
        lbl.color = ColAmber;
        lbl.fontStyle = FontStyles.Bold;
        lbl.characterSpacing = 3.5f;
        var line = NativeUi.Node("SecLine", panel.transform, x, y + 17, w, 1);
        var img = line.gameObject.AddComponent<Image>();
        img.color = ColEdge; img.raycastTarget = false;
        y += 21;
    }

    static void TabBtn(string label, DrawingPreviewTab tab, float x, float y, float w)
    {
        bool on = activeTab == tab;
        var b = NativeUi.Click(font, listeners, panel!.transform, label.ToUpperInvariant(), x, y, w, 28, () =>
        {
            if (activeTab == tab) return;
            activeTab = tab;
            rebuild = true;
        });
        if (b.targetGraphic is Image img) img.color = Color.white;
        var cb = b.colors;
        cb.normalColor = on ? new Color(1f, 1f, 1f, 0.05f) : ColClear;
        cb.highlightedColor = new Color(1f, 1f, 1f, 0.08f);
        cb.selectedColor = cb.normalColor;
        cb.pressedColor = ColPressed;
        cb.colorMultiplier = 1f;
        cb.fadeDuration = 0.05f;
        b.colors = cb;
        if (on) AddBrackets(b.transform, w, 28, ColAmber, 7f, 1.5f);
        if (b.GetComponentInChildren<TextMeshProUGUI>() is { } txt)
        {
            txt.fontSize = 13;
            txt.color = on ? ColInk : ColDim;
            txt.fontStyle = on ? FontStyles.Bold : FontStyles.Normal;
            txt.characterSpacing = 2f;
        }
    }

    static void PresetBtn(string label, DrawingStylePreset preset, float x, float y, float w)
    {
        bool on = activePreset == preset;
        Btn(label, x, y, w, 26, () =>
        {
            var next = DrawingStudioSettings.FromPreset(preset) with
            {
                ShowElevation = settings.ShowElevation,
                ShowTraverse = settings.ShowTraverse,
                ShowTurretRotation = settings.ShowTurretRotation,
            };
            if (preset == DrawingStylePreset.TechnicalBlue) activeTab = DrawingPreviewTab.Blueprint;
            else if (activeTab == DrawingPreviewTab.Blueprint) activeTab = DrawingPreviewTab.Colour;
            ApplySetting(next, preset, rebuildUi: true);
            statusMessage = $"Applied {label} preset.";
        }, selected: on);
    }

    static Button Btn(string label, float x, float y, float w, float h, Action onClick, bool primary = false, bool selected = false)
    {
        var b = NativeUi.Click(font, listeners, panel!.transform, primary ? label.ToUpperInvariant() : label, x, y, w, h, onClick);
        if (b.targetGraphic is Image img) img.color = Color.white;
        var cb = b.colors;
        cb.normalColor = selected ? ColHover : ColRaised;
        cb.highlightedColor = ColHover;
        cb.selectedColor = cb.normalColor;
        cb.pressedColor = ColPressed;
        cb.colorMultiplier = 1f;
        cb.fadeDuration = 0.05f;
        b.colors = cb;
        if (primary) AddBrackets(b.transform, w, h, ColAmber, 6f, 2f);
        else if (selected) AddBrackets(b.transform, w, h, ColAmber, 5f, 1.5f);
        else AddBorder(b.transform, w, h, ColEdge);
        if (b.GetComponentInChildren<TextMeshProUGUI>() is { } txt)
        {
            txt.fontSize = 13;
            txt.color = primary ? ColAmber : ColInk;
            txt.fontStyle = primary || selected ? FontStyles.Bold : FontStyles.Normal;
            if (primary) txt.characterSpacing = 2f;
        }
        return b;
    }

    /// Battle Editor / base-game Sprocket value bar slider: full flat Field bar, subtle translucent amber fill,
    /// and a crisp 3 px vertical amber needle (no chunky square thumb).
    static void SliderRow(string label, string unit, float x, ref float y, float w, float min, float max, float current, Action<float> onChange)
    {
        var title = NativeUi.Label(font, panel!.transform, label, x, y, 126, 20, 12);
        title.alignment = TextAlignmentOptions.MidlineLeft;
        title.color = ColInk;

        var valLabel = NativeUi.Label(font, panel.transform, $"{MathF.Round(current)}{unit}", x + w - 42, y, 42, 20, 12);
        valLabel.alignment = TextAlignmentOptions.MidlineRight;
        valLabel.color = ColDim;
        valueLabels[label] = valLabel;

        float sx = x + 128, sw = w - 174;
        var sRect = NativeUi.Node($"Slider_{label}", panel.transform, sx, y + 1, sw, 18);

        // Full-height matte dark Field track (Battle Editor Ui.Slider style)
        var bg = NativeUi.Node("Bg", sRect, 0, 0, sw, 18);
        bg.gameObject.AddComponent<Image>().color = ColField;
        AddBorder(bg, sw, 18, ColEdge);

        var fillArea = NativeUi.Node("FillArea", sRect, 0, 0, sw, 18);
        fillArea.anchorMin = Vector2.zero; fillArea.anchorMax = Vector2.one;
        fillArea.offsetMin = Vector2.zero; fillArea.offsetMax = Vector2.zero;
        var fill = NativeUi.Node("Fill", fillArea, 0, 0, 0, 18);
        fill.anchorMin = Vector2.zero; fill.anchorMax = Vector2.one; fill.sizeDelta = Vector2.zero;
        fill.gameObject.AddComponent<Image>().color = ColAmberBar;

        // Crisp 3px vertical amber needle centered strictly inside the 18px track
        // (Unity Slider stretches handle anchorMin.y=0..anchorMax.y=1, so sizeDelta.y = -4 insets 2px top & bottom = 14px).
        var handleArea = NativeUi.Node("HandleArea", sRect, 0, 0, sw, 18);
        handleArea.anchorMin = Vector2.zero; handleArea.anchorMax = Vector2.one;
        handleArea.offsetMin = new Vector2(3, 0); handleArea.offsetMax = new Vector2(-3, 0);
        var handle = NativeUi.Node("Handle", handleArea, 0, 0, 3, 0);
        handle.anchorMin = new Vector2(0, 0);
        handle.anchorMax = new Vector2(0, 1);
        handle.pivot = new Vector2(0.5f, 0.5f);
        handle.anchoredPosition = Vector2.zero;
        handle.sizeDelta = new Vector2(3f, -4f);
        var handleImg = handle.gameObject.AddComponent<Image>();
        handleImg.color = ColAmber;

        var slider = sRect.gameObject.AddComponent<Slider>();
        slider.minValue = min; slider.maxValue = max; slider.wholeNumbers = true;
        slider.fillRect = fill; slider.handleRect = handle; slider.targetGraphic = handleImg;
        slider.SetValueWithoutNotify(Math.Clamp(MathF.Round(current), min, max));

        var cb = DelegateSupport.ConvertDelegate<UnityAction<float>>((Action<float>)(v =>
        {
            if (valueLabels.TryGetValue(label, out var vl) && vl != null) vl.text = $"{MathF.Round(v)}{unit}";
            onChange(v);
        }))!;
        sliderListeners.Add(cb);
        slider.onValueChanged.AddListener(cb);

        y += 23;
    }
}
