using System.Globalization;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Sprocket.Factions;
using Sprocket.UI;
using Sprocket.VehicleDesigner;
using Sprocket.Vehicles.PlateStructures.Design;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace SprocketQoL;

/// A modal, native UI menu. Its raycast shield and suspended designer action maps keep clicks and typing
/// in the menu from changing the tank. No IMGUI input or assumptions about the game's inspector layout.
[HarmonyPatch]
public static class ObjTransfer
{
    static GameObject? canvasObject, panel, rows;
    static readonly List<UnityAction> listeners = new();
    static readonly List<UnityAction> rowListeners = new();
    static readonly List<UnityAction<string>> textListeners = new();
    static readonly List<InputActionMap> suspended = new();
    static readonly Dictionary<ObjExportCategory, TextMeshProUGUI> categoryLabels = new();
    static List<ObjExportPart> parts = new();
    static readonly HashSet<int> selected = new();
    static TextMeshProUGUI? summary, pageLabel, categoryFilterLabel, messageLabel;
    static Button? previous, next, exportButton;
    static TMP_FontAsset? font;
    static IntPtr target;
    static IntPtr inputTarget, inputEditor;
    static bool importTab, rebuild, rebuildRows, dialog;
    static int page, releaseAt, factionIndex;
    static string search = "", message = "", directory = "", importPath = "";
    static string blueprintName = "", factionDirectory = "";
    static readonly List<(string Name, string Directory)> factions = new();
    static ObjExportCategory? filter;
    static ObjDocument? imported;
    static Task<string?>? picker;
    static Action<string>? picked;
    static float importScale = 1, armourMm = 10;
    static ObjImportUnits importUnits;
    static ObjUpAxis importUp;
    static GeometryPreview? preview;
    static RectTransform? previewRect;
    static RawImage? previewImage;
    static TextMeshProUGUI? dimensionsLabel;
    static TextMeshProUGUI? loadingLabel;
    static Task<ObjDocument>? importReader;
    static CancellationTokenSource? importCancellation;
    static long readCharacters;
    static int importVersion, readerVersion, orbitFrame;
    static bool orbitDragging;
    static Action? queued;
    const int PageSize = 12;
    const int LargeImport = 50_000; // faces; the largest structures known to work in the game have about 30,000
    internal static bool IsOpen => canvasObject != null;
    internal static bool BlocksInput => IsOpen || dialog || Time.frameCount <= releaseAt || QolMenu.IsOpen;

    [HarmonyPrefix, HarmonyPatch(typeof(VehicleEditor), nameof(VehicleEditor.UpdatePointerOperators))]
    static bool BlockPointer() => !BlocksInput;

    internal static string ModelsFolder =>
        directory.Length > 0 ? directory : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games", "Sprocket", "Models");

    internal static void OpenModelsFolder()
    {
        try
        {
            string dir = ModelsFolder;
            Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Plugin.ModLog.LogWarning($"Open Models folder failed: {ex.Message}");
            DesignEditor.Instance?.Say("Could not open Models folder: " + ex.Message, 5);
        }
    }

    internal static void Inspector(Panel layout) => Ui.Inspector("OBJ transfer", layout, () =>
    {
        var ui = Ui.Drawer(layout);
        if (ui == null) return;
        Ui.Section(layout, "OBJ export / import");
        ui.InfoField($"Export your player-built plate structures or import an OBJ model. {Keybinds.Shown("obj")} opens the menu.", 2);
        var tip = new Tip("OBJ export and import", "Export player-built plate structures (hull, turrets, add-on structures) or import an editable plate structure into your chosen faction's library. Base-game prebuilt models and textures are excluded.");
        ui.Button($"OBJ export / import ({Keybinds.Shown("obj")})", Ui.Callback(() => queued = Open), tip);
        var folderTip = new Tip("Open Models folder", "Opens Documents\\My Games\\Sprocket\\Models in Explorer.");
        ui.Button("Open Models folder", Ui.Callback(OpenModelsFolder), folderTip);
    });

    internal static void Update()
    {
        if (importReader?.IsCompleted == true)
        {
            var task = importReader;
            bool current = IsOpen && readerVersion == importVersion;
            importReader = null; importCancellation?.Dispose(); importCancellation = null;
            try
            {
                var document = task.GetAwaiter().GetResult();
                if (current)
                {
                    imported = document; importScale = 1; armourMm = 10;
                    importUnits = ObjImportUnits.Metres; importUp = ObjUpAxis.Y;
                    blueprintName = ObjPlateFiles.BlueprintName(Path.GetFileNameWithoutExtension(importPath));
                    preview?.Dispose(); preview = new GeometryPreview(); preview.ResetView();
                    message = ""; rebuild = true;
                }
            }
            catch (OperationCanceledException) { if (current) { message = "OBJ reading cancelled; no blueprint was saved."; rebuild = true; } }
            catch (Exception ex) { if (current) Failed(ex); }
        }
        if (picker?.IsCompleted == true)
        {
            var task = picker; var completion = picked;
            picker = null; picked = null; dialog = false;
            try
            {
                var path = task.GetAwaiter().GetResult();
                if (IsOpen && DesignEditor.Instance?.Core?.Target?.Pointer == target && path != null) completion?.Invoke(path);
            }
            catch (Exception ex) { Failed(ex); }
        }
        if (!IsOpen && !dialog && Time.frameCount > releaseAt) RestoreInputs();
        if (IsOpen && (DesignEditor.Instance?.IsReady != true || DesignEditor.Instance.Core?.Target?.Pointer != target))
        { Close(); return; }
        var keys = Keyboard.current;
        if (IsOpen && !dialog)
        {
            if (Keybinds.Pressed("obj") || keys?.escapeKey.wasPressedThisFrame == true)
            { Close(); return; }
        }
        else if (!dialog && Keybinds.Pressed("obj") && DesignEditor.Instance?.IsReady == true && !MeshTools.Typing()) Open();
        if (queued != null)
        {
            var action = queued; queued = null;
            try { action(); }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }
        if (!IsOpen) return;
        if (importReader != null && loadingLabel != null)
            loadingLabel.text = $"Reading model… {Interlocked.Read(ref readCharacters) / (1024.0 * 1024.0):N1} MiB of text processed.\nYou can cancel or close this menu.";
        if (rebuild) { rebuild = false; BuildPanel(); }
        else if (rebuildRows && !importTab) { rebuildRows = false; RefreshRows(); }
    }

    internal static void LeftEditor() { Close(); RestoreInputs(); imported = null; }

    static void Failed(Exception ex)
    {
        message = ex.Message;
        Plugin.ModLog.LogError($"OBJ transfer: {ex}");
        DesignEditor.Instance?.Say("OBJ: " + message, 10);
        if (IsOpen) rebuild = true;
    }

    static bool Ready()
    {
        var editor = DesignEditor.Instance;
        if (editor?.IsReady != true) { editor?.Say("Open a tank in the editor first."); return false; }
        if (editor.IsBusy || editor.Core?.Editor?.OperationInProgress == true || editor.Core?.DesignIOPossible != true)
        { editor.Say("Finish the current editor action, then open the OBJ menu."); return false; }
        return !editor.CaptureBlocked();
    }

    static void Open()
    {
        if (IsOpen || !Ready()) return;
        target = DesignEditor.Instance!.Core!.Target.Pointer;
        parts = ObjTankExport.CollectParts(DesignEditor.Instance).OrderBy(p => p.Category).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Id).ToList();
        Defaults(); search = ""; filter = null; page = 0; message = "";
        imported = null; importPath = ""; importTab = false;
        FindFactions();
        if (directory.Length == 0) directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games", "Sprocket", "Models");
        try
        {
            SuspendInputs();
            font = NativeUi.Font();
            if (font == null) throw new InvalidOperationException("The game's UI font is not ready; try again after selecting a structure.");
            canvasObject = NativeUi.Canvas("QoL OBJ menu");
            BuildPanel();
        }
        catch { Close(); throw; }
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
            // UI uses its own maps; only designer maps are suspended, with their exact prior enabled state retained.
            foreach (string name in new[] { "Core", "MeshEdit", "Camera" })
                if (asset.FindActionMap(name, false) is { enabled: true } map && !suspended.Any(m => m.Pointer == map.Pointer))
                { suspended.Add(map); map.Disable(); }
        }
    }

    static void RestoreInputs()
    {
        var editor = DesignEditor.Instance;
        // A load or scene transition takes ownership of its new controls. Do not revive old maps there.
        if (editor?.IsReady == true && editor.Core?.Target?.Pointer == inputTarget && editor.Core?.Editor?.Pointer == inputEditor)
            foreach (var map in suspended)
                try { map.Enable(); } catch (Exception ex) { Plugin.ModLog.LogWarning($"OBJ menu: could not restore an old input map: {ex.Message}"); }
        suspended.Clear();
        inputTarget = inputEditor = IntPtr.Zero;
    }

    static void Close()
    {
        importVersion++; importCancellation?.Cancel();
        preview?.Dispose(); preview = null; previewRect = null; previewImage = null; dimensionsLabel = loadingLabel = null;
        orbitDragging = false;
        if (canvasObject != null) { canvasObject.SetActive(false); UnityEngine.Object.Destroy(canvasObject); }
        canvasObject = panel = rows = null; font = null; target = IntPtr.Zero;
        summary = pageLabel = categoryFilterLabel = messageLabel = null;
        previous = next = exportButton = null;
        categoryLabels.Clear(); listeners.Clear(); rowListeners.Clear(); textListeners.Clear();
        parts.Clear(); selected.Clear(); imported = null; queued = null;
        rebuild = rebuildRows = false;
        releaseAt = Time.frameCount + 2; // the final close/import click must not fall through into the editor
    }

    static void Defaults()
    { selected.Clear(); foreach (var p in parts) if (ObjTankExport.DefaultIncluded(p.Category)) selected.Add(p.Id); }

    static string Title(ObjExportCategory category) => category switch
    {
        ObjExportCategory.Hull => "Main hull",
        ObjExportCategory.Turrets => "Turrets",
        ObjExportCategory.Addons => "Add-on structures",
        _ => category.ToString(),
    };

    static void BuildPanel()
    {
        if (panel != null) { panel.SetActive(false); UnityEngine.Object.Destroy(panel); }
        rows = null;
        previewRect = null; previewImage = null; dimensionsLabel = loadingLabel = null;
        listeners.Clear(); rowListeners.Clear(); textListeners.Clear(); categoryLabels.Clear();
        summary = pageLabel = categoryFilterLabel = messageLabel = null; previous = next = exportButton = null;
        var rect = Node("OBJ menu panel", canvasObject!.transform, 0, 0, 1080, 730);
        rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0.5f, 0.5f);
        panel = rect.gameObject;
        panel.AddComponent<Image>().color = new Color(0.08f, 0.09f, 0.105f, 1);
        Label(panel.transform, "OBJ export and import", 22, 14, 850, 30, 24);
        Click(panel.transform, $"Close ({Keybinds.Shown("obj")} / Esc)", 882, 12, 176, 34, Close);
        Click(panel.transform, "Export tank", 22, 60, 170, 34, () => { importTab = false; rebuild = true; });
        Click(panel.transform, "Import model", 202, 60, 170, 34, () => { importTab = true; rebuild = true; });
        Click(panel.transform, "Open Models folder", 862, 60, 196, 34, OpenModelsFolder);
        if (importTab) BuildImport(); else BuildExport();
        messageLabel = Label(panel.transform, message, 22, 674, 1036, 45, 15);
    }

    static void BuildExport()
    {
        Label(panel!.transform, "Each checked part stays in the same tank position. OBJ uses metres and Y-up.", 22, 105, 1030, 30, 17);
        Label(panel.transform, "Export categories", 22, 142, 278, 30, 19);
        float y = 176;
        foreach (var category in Enum.GetValues<ObjExportCategory>())
        {
            var c = category;
            var button = Click(panel.transform, "", 22, y, 278, 32, () =>
            {
                var ids = parts.Where(p => p.Category == c).Select(p => p.Id).ToArray();
                bool all = ids.All(selected.Contains);
                foreach (int id in ids) { if (all) selected.Remove(id); else selected.Add(id); }
                rebuildRows = true;
            });
            categoryLabels[category] = button.GetComponentInChildren<TextMeshProUGUI>();
            y += 36;
        }
        Label(panel.transform, "Only player-built plate structures can be exported. Base-game prebuilt models, decals and textures are excluded.", 22, 542, 278, 68, 15);
        Click(panel.transform, "Defaults", 22, 616, 88, 32, () => { Defaults(); rebuildRows = true; });
        Click(panel.transform, "All", 117, 616, 88, 32, () => { selected.Clear(); foreach (var p in parts) selected.Add(p.Id); rebuildRows = true; });
        Click(panel.transform, "None", 212, 616, 88, 32, () => { selected.Clear(); rebuildRows = true; });
        TextInput(panel.transform, search, "Search parts…", 322, 142, 432, 34, value => { search = value; page = 0; rebuildRows = true; });
        var filterButton = Click(panel.transform, "", 764, 142, 294, 34, () =>
        {
            var categories = Enum.GetValues<ObjExportCategory>();
            int index = filter == null ? -1 : Array.IndexOf(categories, filter.Value);
            filter = index + 1 >= categories.Length ? null : categories[index + 1];
            page = 0; rebuildRows = true;
        });
        categoryFilterLabel = filterButton.GetComponentInChildren<TextMeshProUGUI>();
        summary = Label(panel.transform, "", 322, 180, 734, 27, 16);
        previous = Click(panel.transform, "Previous", 322, 616, 92, 32, () => { page--; rebuildRows = true; });
        next = Click(panel.transform, "Next", 420, 616, 92, 32, () => { page++; rebuildRows = true; });
        pageLabel = Label(panel.transform, "", 524, 616, 172, 32, 15);
        Click(panel.transform, "Use editor selection", 708, 616, 176, 32, () =>
        {
            var editorSelection = DesignEditor.Instance!.SelectedParts().ToHashSet();
            selected.Clear(); foreach (var p in parts) if (editorSelection.Contains(p.Id)) selected.Add(p.Id);
            rebuildRows = true;
        });
        exportButton = Click(panel.transform, "Export OBJ…", 894, 616, 164, 32, () => queued = Export);
        RefreshRows();
    }

    static void RefreshRows()
    {
        if (rows != null) { rows.SetActive(false); UnityEngine.Object.Destroy(rows); }
        rowListeners.Clear();
        var list = parts.Where(p => (filter == null || p.Category == filter) &&
            (search.Length == 0 || p.Name.Contains(search, StringComparison.OrdinalIgnoreCase) || p.Id.ToString(CultureInfo.InvariantCulture).Contains(search))).ToArray();
        int pages = Math.Max(1, (list.Length + PageSize - 1) / PageSize);
        page = Math.Clamp(page, 0, pages - 1);
        rows = Node("Parts", panel!.transform, 322, 214, 736, 396).gameObject;
        for (int i = page * PageSize; i < Math.Min(list.Length, (page + 1) * PageSize); i++)
        {
            var p = list[i];
            Click(rows.transform, $"{(selected.Contains(p.Id) ? "[x]" : "[ ]")}  {p.Name}  ·  #{p.Id}", 0, (i % PageSize) * 32, 736, 29,
                () => { if (!selected.Add(p.Id)) selected.Remove(p.Id); rebuildRows = true; }, leftAligned: true, row: true);
        }
        if (list.Length == 0) Label(rows.transform, "No matching parts. Try another search or category.", 0, 12, 730, 45, 16);
        summary!.text = $"{selected.Count} / {parts.Count} parts selected   ·   {list.Length} shown in this filter";
        pageLabel!.text = $"Page {page + 1} / {pages}";
        categoryFilterLabel!.text = filter == null ? "Category: all (click to cycle)" : Title(filter.Value) + " (next)";
        previous!.interactable = page > 0; next!.interactable = page + 1 < pages;
        exportButton!.interactable = selected.Count > 0;
        foreach (var (category, label) in categoryLabels)
        {
            var group = parts.Where(p => p.Category == category).ToArray();
            int count = group.Count(p => selected.Contains(p.Id));
            label.text = $"{(count == 0 ? "[ ]" : count == group.Length ? "[x]" : "[-]")} {Title(category)} ({count}/{group.Length})";
        }
    }

    static void BuildImport()
    {
        Label(panel!.transform, "Import OBJ to your Plate Structures library", 22, 112, 1000, 35, 22);
        Label(panel.transform, "Save in faction", 22, 158, 140, 34, 17);
        var before = Click(panel.transform, "Previous", 170, 156, 105, 36, () => ChangeFaction(-1));
        var after = Click(panel.transform, "Next", 949, 156, 109, 36, () => ChangeFaction(1));
        before.interactable = after.interactable = factions.Count > 1;
        Label(panel.transform, factions.Count == 0 ? "No faction found. Create a faction in the game first." : factions[factionIndex].Name, 288, 158, 650, 36, 18);
        // Shown, not checked: a faction deleted while the menu is open is reported when saving, not by a broken panel.
        Label(panel.transform, factions.Count == 0 ? "" : Path.Combine(factionDirectory, "Blueprints", "Plate Structures"), 22, 202, 1036, 30, 15);
        var choose = Click(panel.transform, "Choose OBJ file…", 22, 240, 210, 40, () => queued = ChooseImport);
        choose.interactable = importReader == null;
        Label(panel.transform, importPath.Length == 0 ? "No file selected" : importPath, 250, 240, 808, 45, 16);
        if (importReader != null)
        {
            loadingLabel = Label(panel.transform, "Reading model in bounded chunks… You can cancel or close this menu.", 22, 300, 1000, 60, 19);
            Click(panel.transform, "Cancel reading", 22, 370, 210, 36, () => importCancellation?.Cancel());
            return;
        }
        if (imported != null)
        {
            int vertices = imported.Meshes.Sum(m => m.Vertices.Length), faces = imported.Meshes.Sum(m => m.Faces.Length);
            Label(panel.transform, $"{imported.Meshes.Length} objects   ·   {vertices:N0} vertices   ·   {faces:N0} faces", 22, 292, 1036, 28, 18);
            Label(panel.transform, "Blueprint name", 22, 335, 500, 26, 17);
            TextInput(panel.transform, blueprintName, "Model name", 22, 365, 500, 34, value => blueprintName = value);
            Label(panel.transform, "Source units", 22, 413, 220, 32, 17);
            Click(panel.transform, importUnits + " (change)", 250, 411, 272, 34, () => { importUnits = (ObjImportUnits)(((int)importUnits + 1) % 3); rebuild = true; });
            Label(panel.transform, "Source up axis", 22, 457, 220, 32, 17);
            Click(panel.transform, importUp + "-up (change)", 250, 455, 272, 34, () => { importUp = (ObjUpAxis)(((int)importUp + 1) % 3); rebuild = true; });
            Label(panel.transform, "Additional scale", 22, 501, 220, 32, 17);
            TextInput(panel.transform, Shown(importScale), "1", 250, 499, 272, 34, value => { importScale = Number(value); RefreshPreview(); });
            Label(panel.transform, "Plate thickness (whole mm)", 22, 545, 220, 32, 17);
            TextInput(panel.transform, Shown(armourMm), "10", 250, 543, 272, 34, value => armourMm = Number(value));
            Click(panel.transform, "←", 550, 308, 44, 27, () => preview?.Orbit(-15, 0));
            Click(panel.transform, "→", 600, 308, 44, 27, () => preview?.Orbit(15, 0));
            Click(panel.transform, "↑", 650, 308, 44, 27, () => preview?.Orbit(0, -15));
            Click(panel.transform, "↓", 700, 308, 44, 27, () => preview?.Orbit(0, 15));
            Click(panel.transform, "Reset view", 756, 308, 135, 27, () => preview?.ResetView());
            previewRect = Node("Model wire preview", panel.transform, 550, 343, 508, 250);
            previewImage = previewRect.gameObject.AddComponent<RawImage>();
            dimensionsLabel = Label(panel.transform, "", 550, 600, 508, 64, 15);
            RefreshPreview();
            Label(panel.transform, "Geometry only; textures, paint and working mechanisms are not imported. Drag the preview to rotate. Existing blueprints are preserved.", 22, 584, 500, 30, 13);
            var save = Click(panel.transform, "Save plate structure", 22, 616, 300, 36, () => queued = Import);
            save.interactable = factions.Count > 0;
        }
        else Label(panel.transform, "Choose an OBJ model to preview its geometry, dimensions, units and up axis before saving an editable structure.", 22, 320, 1036, 100, 19);
    }

    static void RefreshPreview()
    {
        if (imported == null || previewImage == null || dimensionsLabel == null) return;
        try
        {
            preview ??= new GeometryPreview();
            preview.Set(imported, importScale, importUnits, importUp);
            previewImage.texture = preview.Texture;
            dimensionsLabel.text = preview.Description;
        }
        catch (Exception ex)
        { previewImage.texture = null; dimensionsLabel.text = "Preview unavailable: " + ex.Message; }
    }

    internal static void DrawPreview()
    {
        if (Event.current?.type != EventType.Repaint || orbitFrame == Time.frameCount) return;
        orbitFrame = Time.frameCount;
        var mouse = Mouse.current;
        if (!IsOpen || !importTab || dialog || previewRect == null || preview == null || mouse == null) { orbitDragging = false; return; }
        if (mouse.leftButton.wasPressedThisFrame && RectTransformUtility.RectangleContainsScreenPoint(previewRect, mouse.position.ReadValue(), null)) orbitDragging = true;
        if (!mouse.leftButton.isPressed) { orbitDragging = false; return; }
        if (orbitDragging)
        {
            var delta = mouse.delta.ReadValue();
            if (delta.sqrMagnitude > 0) preview.Orbit(delta.x * .3f, delta.y * .3f);
        }
    }

    /// A typed number, with a comma or a point for the decimals; NaN when it isn't one.
    static float Number(string text) =>
        float.TryParse(text.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : float.NaN;

    static string Shown(float value) => float.IsNaN(value) ? "" : value.ToString("G", CultureInfo.InvariantCulture);

    static void FindFactions()
    {
        factions.Clear();
        foreach (var faction in FactionIO.GetAllFactions())
        {
            string path = faction.Directory;
            if (Directory.Exists(path) && !factions.Any(f => string.Equals(f.Directory, path, StringComparison.OrdinalIgnoreCase)))
                factions.Add((faction.Name, path));
        }
        var current = FactionManager.CurrentFaction;
        if (current != null && Directory.Exists(current.Directory) &&
            !factions.Any(f => string.Equals(f.Directory, current.Directory, StringComparison.OrdinalIgnoreCase)))
            factions.Add((current.Name, current.Directory));
        factions.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        // Keep a deliberate selection on reopening; otherwise start with the game's active faction.
        factionIndex = factions.FindIndex(f => string.Equals(f.Directory, factionDirectory, StringComparison.OrdinalIgnoreCase));
        if (factionIndex < 0) factionIndex = factions.FindIndex(f => string.Equals(f.Directory, current?.Directory, StringComparison.OrdinalIgnoreCase));
        if (factionIndex < 0) factionIndex = 0;
        factionDirectory = factions.Count == 0 ? "" : factions[factionIndex].Directory;
    }

    static void ChangeFaction(int direction)
    {
        if (factions.Count == 0) return;
        factionIndex = (factionIndex + direction + factions.Count) % factions.Count;
        factionDirectory = factions[factionIndex].Directory;
        rebuild = true;
    }

    static void Export()
    {
        var editor = DesignEditor.Instance!;
        if (editor.IsBusy || editor.CaptureBlocked()) return;
        if (selected.Count == 0) throw new InvalidOperationException("Select at least one part to export.");
        Directory.CreateDirectory(directory);
        string name = Conversion.Parse(editor.Snapshot())["header"]?["name"]?.GetValue<string>() ?? "Tank";
        name = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var ids = selected.ToHashSet();
        picker = ObjFilePicker.SaveAsync(directory, $"{name}-{DateTime.Now:yyyyMMdd-HHmmss}.obj");
        dialog = true;
        picked = path =>
        {
            directory = Path.GetDirectoryName(path)!;
            message = ObjTankExport.Export(editor, ids, path);
            Plugin.ModLog.LogInfo("QOL_OBJ_EXPORT: " + message + "; path=" + path);
            editor.Say(message, 10); rebuild = true;
        };
    }

    static void ChooseImport()
    {
        Directory.CreateDirectory(directory);
        picker = ObjFilePicker.OpenAsync(directory);
        dialog = true;
        picked = path =>
        {
            // Parse fully before saving a structure. Never trust mtllib paths or run external programs.
            if (importReader != null) return;
            imported = null; preview?.Dispose(); preview = null;
            importPath = path; directory = Path.GetDirectoryName(path)!;
            importCancellation = new CancellationTokenSource();
            var cancellation = importCancellation.Token;
            readerVersion = ++importVersion; Interlocked.Exchange(ref readCharacters, 0);
            importReader = Task.Run(() =>
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, FileOptions.SequentialScan);
                using var reader = new StreamReader(file, System.Text.Encoding.UTF8, true, 8192);
                return ObjMeshFormat.Read(reader, cancellation, chars => Interlocked.Exchange(ref readCharacters, chars));
            });
            message = ""; rebuild = true;
        };
    }

    static void Import()
    {
        var editor = DesignEditor.Instance!;
        if (editor.IsBusy || editor.CaptureBlocked() || imported == null) return;
        if (!float.IsFinite(importScale) || importScale <= 0 || importScale > 1000)
            throw new FormatException("Enter a scale greater than 0 and at most 1000.");
        if (!float.IsFinite(armourMm) || armourMm < 1 || armourMm > 1000 || armourMm != MathF.Truncate(armourMm))
            throw new FormatException("Enter a plate thickness in whole mm, between 1 and 1000.");
        var document = imported;
        float scale = importScale, thickness = armourMm;
        if (factions.Count == 0) throw new FormatException("Choose an existing faction first.");
        string name = ObjPlateFiles.BlueprintName(blueprintName);
        // Validate and serialize all geometry before publishing a library file. No tank snapshot or edit is needed.
        var result = ObjBlueprintImport.Build(document, name, scale, thickness, sourceUnits: importUnits, sourceUp: importUp);
        string path = ObjPlateFiles.Save(factionDirectory, name, result.Json);
        message = $"Saved {result.ObjectCount} objects ({result.FaceCount:N0} faces) as {Path.GetFileName(path)} in faction {factions[factionIndex].Name}." +
                  (result.SkippedFaces > 0 ? $" Left out {result.SkippedFaces:N0} faces with no area." : "") +
                  (result.FaceCount > LargeImport ? " This is a very large structure: the game may be slow to open or edit it." : "");
        Plugin.ModLog.LogInfo($"QOL_OBJ_IMPORT: {message}; vertices={result.VertexCount}; faces={result.FaceCount}; skipped={result.SkippedFaces}; path={path}");
        editor.Say(message, 10); rebuild = true;
    }

    static RectTransform Node(string name, Transform parent, float x, float y, float width, float height) => NativeUi.Node(name, parent, x, y, width, height);

    static TextMeshProUGUI Label(Transform parent, string text, float x, float y, float width, float height, float size) =>
        NativeUi.Label(font, parent, text, x, y, width, height, size);

    static Button Click(Transform parent, string label, float x, float y, float width, float height, Action action, bool leftAligned = false, bool row = false) =>
        NativeUi.Click(font, row ? rowListeners : listeners, parent, label, x, y, width, height, action, leftAligned);

    static void TextInput(Transform parent, string text, string placeholder, float x, float y, float width, float height, Action<string> change)
    {
        var rect = Node("Text input", parent, x, y, width, height);
        var background = rect.gameObject.AddComponent<Image>();
        background.color = new Color(0.12f, 0.13f, 0.15f);
        var field = rect.gameObject.AddComponent<TMP_InputField>();
        field.targetGraphic = background;
        var viewport = Node("Clipped text viewport", rect, 8, 5, width - 16, height - 10);
        viewport.gameObject.AddComponent<RectMask2D>();
        field.textViewport = viewport;
        var value = Label(viewport, "", 0, 0, width - 16, height - 10, 16);
        value.enableWordWrapping = false; value.overflowMode = TextOverflowModes.Overflow;
        field.textComponent = value;
        var hint = Label(viewport, placeholder, 0, 0, width - 16, height - 10, 16);
        hint.color = new Color(0.6f, 0.63f, 0.68f);
        field.placeholder = hint; field.lineType = TMP_InputField.LineType.SingleLine;
        field.SetTextWithoutNotify(text);
        var callback = DelegateSupport.ConvertDelegate<UnityAction<string>>(change)!;
        textListeners.Add(callback); field.onValueChanged.AddListener(callback);
    }
}
