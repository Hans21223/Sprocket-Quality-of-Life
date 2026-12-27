using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Sprocket.UI;
using Sprocket.Vehicles;
using Sprocket.Vehicles.AssetManagement;
using Sprocket.Vehicles.PlateStructures.Design;
using VehicleDesigner.PaintJobs;

namespace SprocketQoL;

/// Paint per part: a part can have its own paint job instead of the vehicle's. The game has spare paint slots (User 1
/// to 9) that nothing uses; the part's outside moves to one, with its own paint job ("Own paint 1", ...), edited in the
/// part's panel. Which parts use it is written in that paint job's description, so it's saved with the design and comes
/// back wherever the vehicle is built (editor, battles).
[HarmonyPatch]
public static class PartPaint
{
    internal const int NativeSlotCount = 3; // Exterior (0), Powertrain (1), Interior (2)
    internal const int First = (int)VehicleMaterialSlot.User1, Last = (int)VehicleMaterialSlot.User9;
    const string Tag = "Quality of Life parts:";
    static bool themesLogged;

    sealed record PaintSnapshot(float TintR, float TintG, float TintB, float Saturation, float Roughness, float Metallic, float Condition, float Grime, float Scale, string ColourMapUri);
    static PaintSnapshot? copiedPaint;

    static IEditableVehicleMaterialPainter Jobs(VehicleMaterialPainter p) => p.Cast<IEditableVehicleMaterialPainter>();

    // Native load replaces every non-primary saved paint with defaults when the saved slot count differs from
    // the default count. The synchronous factory receives a matching array for this one saved vehicle, keeping
    // its registered paints, colours and ownership lists. Restore the factory's defaults even when creation fails.
    // Hooking the factory also avoids detouring an IL2CPP constructor's object-allocation wrapper.
    [HarmonyPatch(typeof(PaintMain), nameof(PaintMain.Create))]
    internal static class SavedPaintLoad
    {
        sealed class LoadState
        {
            public readonly Il2CppReferenceArray<PaintJob> Original, Canonical;
            public Il2CppReferenceArray<PaintJob> Replacement;
            public readonly LoadState? Parent;
            public LoadState(Il2CppReferenceArray<PaintJob> original, Il2CppReferenceArray<PaintJob> canonical,
                             Il2CppReferenceArray<PaintJob> replacement, LoadState? parent) =>
                (Original, Canonical, Replacement, Parent) = (original, canonical, replacement, parent);
        }
        static readonly Dictionary<IntPtr, LoadState> activeLoads = new();

        [HarmonyPrefix]
        static void Before(PaintMain __instance, IVehicleGateway vehicle, out LoadState? __state)
        {
            LoadState? state = null;
            Ui.Guard("Load part paint", () =>
            {
                ownerCache.Clear(); // materials can be processed again within the same frame as a reload
                var current = __instance.defaultPaintJobs;
                if (current == null) return;
                activeLoads.TryGetValue(__instance.Pointer, out var parent);
                var defaults = parent?.Canonical ?? current;
                // A nested load can be for a different design or a new vehicle. It must not inherit the enclosing
                // vehicle's extended slot count; normalize against the actual factory defaults every time.
                if (parent != null)
                {
                    state = new LoadState(current, defaults, defaults, parent);
                    activeLoads[__instance.Pointer] = state;
                    __instance.defaultPaintJobs = defaults;
                }
                var reader = vehicle.BlueprintReader;
                if (!reader.TryGet<VehiclePaintJobsBlueprint>(out VehiclePaintJobsBlueprint savedPaints)) return;
                var ids = savedPaints?.PaintJobIDs;
                if (defaults == null || ids == null || ids.Length <= defaults.Length || ids.Length > Last + 1) return;
                bool hasOwnPaint = false;
                for (int slot = First; slot < ids.Length && !hasOwnPaint; slot++)
                    if (ids[slot] >= 0 && reader.TryGet<PaintJob>(ids[slot], out PaintJob saved))
                        hasOwnPaint = saved?.Description?.StartsWith(Tag, StringComparison.Ordinal) == true;
                var original = defaults.ToArray();
                var normalized = PartPaintPersistence.NormalizeDefaults(original, ids.Length, First, Last, hasOwnPaint);
                if (normalized == null || ReferenceEquals(normalized, original)) return;
                var replacement = new Il2CppReferenceArray<PaintJob>(normalized);
                state ??= new LoadState(current, defaults, replacement, parent);
                state.Replacement = replacement;
                activeLoads[__instance.Pointer] = state;
                __instance.defaultPaintJobs = state.Replacement;
                Plugin.ModLog.LogInfo($"Own paint: preserving {ids.Length} saved paint slots (native defaults: {defaults.Length})");
            });
            __state = state;
        }

        [HarmonyPostfix]
        static void After(IVehicleMaterialProcessor __result) => Ui.Guard("Load part paint", () =>
        {
            if (__result?.TryCast<VehicleMaterialPainter>() is not { } painter) return;
            ownerCache.Remove(painter.Pointer);
            Seen(painter);
        });

        [HarmonyFinalizer]
        static Exception? Restore(PaintMain __instance, LoadState? __state, Exception? __exception)
        {
            if (__state != null) Ui.Guard("Restore paint defaults", () =>
            {
                try
                {
                    if (__instance.defaultPaintJobs?.Pointer == __state.Replacement.Pointer)
                        __instance.defaultPaintJobs = __state.Original;
                }
                finally
                {
                    if (activeLoads.TryGetValue(__instance.Pointer, out var current) && ReferenceEquals(current, __state))
                    {
                        if (__state.Parent == null) activeLoads.Remove(__instance.Pointer);
                        else activeLoads[__instance.Pointer] = __state.Parent;
                    }
                }
            });
            return __exception;
        }
    }

    [HarmonyPrefix, HarmonyPatch(typeof(VehicleMaterialPainter), nameof(VehicleMaterialPainter.Release))]
    static void Released(VehicleMaterialPainter __instance)
    {
        ownerCache.Remove(__instance.Pointer);
        painters.RemoveAll(p => p.Pointer == __instance.Pointer);
    }

    // Every vehicle's painter seen lately, newest first. A design loaded or rebuilt gets a new one, and previews have
    // their own, so a part's painter is looked up each time: the one whose materials include the part's.
    static readonly List<VehicleMaterialPainter> painters = new();

    static void Seen(VehicleMaterialPainter p)
    {
        if (painters.Count > 0 && painters[0].Pointer == p.Pointer) return;
        painters.RemoveAll(x => x.Pointer == p.Pointer);
        painters.Insert(0, p);
        if (painters.Count > 12) painters.RemoveAt(painters.Count - 1);
    }

    static int Count<T>(Il2CppSystem.Collections.Generic.IReadOnlyList<T> list) => list.Cast<Il2CppSystem.Collections.Generic.IReadOnlyCollection<T>>().Count;

    /// The painter painting this part now, or null.
    internal static VehicleMaterialPainter? PainterOf(VehicleObject part)
    {
        var transform = part.GetComponent<VehicleTransform>();
        if (transform == null) return null;
        foreach (var p in painters.ToList())
            try
            {
                if (p.materialRegister != null && p.materialRegister.TryGetMappedMaterials(transform, out var materials) && materials != null && Count(materials) > 0) return p;
            }
            catch (Exception) { painters.Remove(p); } // released with its vehicle
        return null;
    }

    internal static VehicleMaterialPainter? PainterOf(int vuid) =>
        DesignEditor.Instance?.AllParts().FirstOrDefault(o => (int)o.VUID == vuid) is { } part ? PainterOf(part) : null;

    /// Part number -> own paint slot, read from the own paint jobs' descriptions.
    static Dictionary<int, int> Owners(VehicleMaterialPainter p)
    {
        var owners = new Dictionary<int, int>();
        var jobs = Jobs(p);
        for (int slot = First; slot < Math.Min(jobs.PaintJobCount, Last + 1); slot++)
            if (jobs.GetPaintJob(slot)?.Description is string d && d.StartsWith(Tag))
                foreach (var word in d[Tag.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    if (int.TryParse(word, out int vuid)) owners[vuid] = slot;
        return owners;
    }

    /// As each part's material is painted: a part with its own paint goes to its slot (only the outside). The
    /// vehicle's own painter holds the list, so this works for any vehicle, in the editor or in battle.
    /// (Whichever way the game paints it: a material just registered, or any repaint.)
    [HarmonyPrefix, HarmonyPatch(typeof(VehicleMaterialPainter), nameof(VehicleMaterialPainter.PaintRegisteredMaterial))]
    static void Registered(VehicleMaterialPainter __instance, VehicleMaterial item) => Place(__instance, item);

    [HarmonyPrefix, HarmonyPatch(typeof(VehicleMaterialPainter), nameof(VehicleMaterialPainter.Process), new[] { typeof(VehicleMaterial) })]
    static void Painted(VehicleMaterialPainter __instance, VehicleMaterial material) => Place(__instance, material);

    [HarmonyPrefix, HarmonyPatch(typeof(VehicleMaterialPainter), nameof(VehicleMaterialPainter.Process), new[] { typeof(VehicleMaterial), typeof(VehicleTransform) })]
    static void PaintedOn(VehicleMaterialPainter __instance, VehicleMaterial material, VehicleTransform transform) => Place(__instance, material, transform);

    static void Place(VehicleMaterialPainter painter, VehicleMaterial? item, VehicleTransform? transform = null) => Ui.Guard("Own paint", () =>
    {
        Seen(painter);
        if (item == null || item.PaintSlot != VehicleMaterialSlot.Exterior || (transform ?? item.associatedTransform)?.VehicleObject is not { } part) return;
        if (OwnersNow(painter).TryGetValue((int)part.VUID, out int slot)) item.PaintSlot = (VehicleMaterialSlot)slot;
    });

    // The game paints every material in turn (thousands on loading): the part lists are read once a frame, not each time.
    static readonly Dictionary<IntPtr, (int Frame, Dictionary<int, int> Owners)> ownerCache = new();

    static Dictionary<int, int> OwnersNow(VehicleMaterialPainter p)
    {
        int frame = UnityEngine.Time.frameCount;
        if (ownerCache.TryGetValue(p.Pointer, out var cached) && cached.Frame == frame) return cached.Owners;
        if (ownerCache.Count >= 12 && !ownerCache.ContainsKey(p.Pointer)) ownerCache.Clear();
        var owners = Owners(p);
        ownerCache[p.Pointer] = (frame, owners);
        return owners;
    }

    static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games", "Sprocket", "Paint");
    static float nextCamoScan;
    static List<string> cachedCamos = new() { "" };
    static List<string> Camos()
    {
        if (UnityEngine.Time.unscaledTime < nextCamoScan) return cachedCamos;
        nextCamoScan = UnityEngine.Time.unscaledTime + 1;
        var choices = new List<string> { "" };
        if (Directory.Exists(Folder)) choices.AddRange(Directory.GetFiles(Folder, "*.png")
            .Select(f => "Sprocket/Paint/" + Path.GetFileName(f)).OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
        return cachedCamos = choices;
    }

    internal static void Draw(PlateStructureEditor __instance, Panel layout) => Ui.Inspector("Own paint", layout, () =>
    {
        var editor = DesignEditor.Instance;
        var ui = Ui.Drawer(layout);
        if (editor == null || ui == null || PainterOf(__instance.Component.VehicleObject) is not { } p) return;
        int vuid = (int)__instance.Component.VehicleObject.VUID;
        var owners = OwnersNow(p);
        int slot = owners.GetValueOrDefault(vuid);
        int used = owners.Values.DefaultIfEmpty(First - 1).Max() - First + 1;
        var parts = editor.SelectedParts().Append(vuid).Distinct().ToList();
        Ui.Section(layout, "Own paint");

        int sharedCount = slot == 0 ? 0 : owners.Count(o => o.Value == slot);
        ui.InfoField(slot == 0
            ? $"Vehicle paint — applies to {parts.Count} selected part{(parts.Count == 1 ? "" : "s")}. Pick a preset below. Ctrl+Z undoes."
            : $"{Name(slot)} — shared by {sharedCount} part{(sharedCount == 1 ? "" : "s")} ({parts.Count} selected). Ctrl+Z undoes.", 2);

        // Direct 1-click preset selector: Vehicle + Preset 1..N (no multi-click cycling).
        int presetCount = Math.Clamp(used + 1, 1, Last - First + 1);
        void PresetButton(string label, int targetSlot, string tipBody)
        {
            bool active = slot == targetSlot && parts.All(v => owners.GetValueOrDefault(v) == targetSlot);
            var tip = new Tip(label, tipBody);
            ui.Button(active ? $"● {label}" : label, Ui.Callback(() => Ui.Guard("Own paint", () =>
            {
                if (editor.CaptureBlocked()) return;
                if (active) return;
                Commit();
                Assign(p, parts, targetSlot);
                __instance.RequestRedraw();
            })), tip);
        }
        PresetButton("Vehicle paint", 0, "Use the vehicle's primary paint on selected parts. Ctrl+Z undoes.");
        for (int i = 1; i <= presetCount; i++)
        {
            int targetSlot = First + i - 1;
            string label = i > used ? $"Preset {i} (new)" : $"Preset {i}";
            PresetButton(label, targetSlot, $"Switch selected parts to Preset {i}. Parts sharing a preset update together. Ctrl+Z undoes.");
        }

        // Quick actions: Copy paint (eyedropper), Paste paint, Reset to vehicle.
        var copyTip = new Tip("Copy paint", "Copy this part's current paint settings (colour, roughness, metallic, grime, camo) so you can paste onto another preset.");
        ui.Button("Copy paint", Ui.Callback(() => Ui.Guard("Own paint", () =>
        {
            if (Jobs(p).GetPaintJob(slot) is not { } src) return;
            copiedPaint = SnapshotOf(src);
            editor.Say($"Copied {(slot == 0 ? "vehicle paint" : Name(slot))}.", 3);
            __instance.RequestRedraw();
        })), copyTip);

        if (slot != 0 && copiedPaint is { } clip)
        {
            var pasteTip = new Tip("Paste paint", $"Apply the copied paint settings to {Name(slot)}. Ctrl+Z undoes.");
            ui.Button("Paste paint", Ui.Callback(() => Ui.Guard("Own paint", () =>
            {
                if (editor.CaptureBlocked()) return;
                Commit();
                if (Jobs(p).GetPaintJob(slot) is not { } cur) return;
                var before = SnapshotOf(cur);
                void PutSnap(PaintSnapshot s)
                {
                    if (PainterOf(vuid) is not { } q || Jobs(q).GetPaintJob(slot) is not { } j) return;
                    ApplySnapshot(j, s);
                    Repaint(q, slot);
                    Hotkeys.Current?.RequestRedraw();
                }
                if (!editor.Undoable($"{Name(slot)} paste paint", () => PutSnap(clip), () => PutSnap(before))) PutSnap(clip);
                editor.Say($"Pasted paint to {Name(slot)}. Ctrl+Z undoes.", 4);
            })), pasteTip);
        }

        if (slot != 0)
        {
            var resetTip = new Tip("Reset to vehicle", "Return selected parts to the vehicle's primary paint. Ctrl+Z undoes.");
            ui.Button("Reset to vehicle", Ui.Callback(() => Ui.Guard("Own paint", () =>
            {
                if (editor.CaptureBlocked()) return;
                Commit();
                Assign(p, parts, 0);
                __instance.RequestRedraw();
            })), resetTip);
        }

        if (owners.Count > 0 || Jobs(p).PaintJobCount > NativeSlotCount)
        {
            var stripTip = new Tip("Clear all presets (vanilla)", "Reset every part on this vehicle to vehicle paint and trim QoL paint slots back to vanilla 3 slots for sharing with unmodded players. Ctrl+Z undoes.");
            ui.Button("Clear all presets (vanilla)", Ui.Callback(() => Ui.Guard("Own paint", () =>
            {
                if (editor.CaptureBlocked()) return;
                Commit();
                ClearAllPresets(p, vuid);
                __instance.RequestRedraw();
            })), stripTip);
        }

        if (slot != 0 && Jobs(p).GetPaintJob(slot) is { } job)
        {
            // The own paint's settings, as the Paint tab has them for the vehicle's paints. Each drag is one Ctrl+Z step.
            void Slider(string label, string what, Func<PaintJob, float> get, Action<PaintJob, float> set, float min = 0, float max = 100) =>
                ui.Slider(label, get(job) * 100, min, max, Ui.FloatCallback(v => Ui.Guard("Own paint", () => Slide(vuid, slot, what, get, set, v / 100))));
            Slider("Red (%)", "red", j => j.TintR, (j, v) => j.TintR = v);
            Slider("Green (%)", "green", j => j.TintG, (j, v) => j.TintG = v);
            Slider("Blue (%)", "blue", j => j.TintB, (j, v) => j.TintB = v);
            Slider("Saturation (%)", "saturation", j => j.Saturation, (j, v) => j.Saturation = v);
            Slider("Roughness (%)", "roughness", j => j.Roughness, (j, v) => j.Roughness = v);
            Slider("Metallic (%)", "metallic", j => j.Metallic, (j, v) => j.Metallic = v);
            Slider("Condition (%)", "condition", j => j.Condition, (j, v) => j.Condition = v);
            Slider("Grime (%)", "grime", j => j.Grime, (j, v) => j.Grime = v);
            Slider("Camo scale (%)", "camo scale", j => j.Scale, (j, v) => j.Scale = v, 10, 400);

            // Camo: Prev / Next / Clear buttons with current name shown cleanly.
            var camos = Camos();
            string camo = job.ColourMapUri ?? "";
            int curIdx = Math.Max(0, camos.IndexOf(camo));
            string prevCamo = camos[(curIdx - 1 + camos.Count) % camos.Count];
            string nextCamo = camos[(curIdx + 1) % camos.Count];
            void SetCamo(string target)
            {
                if (editor.CaptureBlocked()) return;
                Commit();
                void Put(string uri)
                {
                    if (PainterOf(vuid) is not { } q || Jobs(q).GetPaintJob(slot) is not { } j) return;
                    j.ColourMapUri = uri;
                    Repaint(q, slot);
                    Hotkeys.Current?.RequestRedraw();
                }
                if (!editor.Undoable($"{Name(slot)} camo", () => Put(target), () => Put(camo))) Put(target);
            }
            ui.InfoField($"Camo: {Short(camo)}", 1);
            var prevTip = new Tip("Previous camo", $"Switch to {Short(prevCamo)}. Ctrl+Z undoes.");
            ui.Button("< Prev camo", Ui.Callback(() => Ui.Guard("Own paint", () => SetCamo(prevCamo))), prevTip);
            var nextTip = new Tip("Next camo", $"Switch to {Short(nextCamo)}. Ctrl+Z undoes.");
            ui.Button("Next camo >", Ui.Callback(() => Ui.Guard("Own paint", () => SetCamo(nextCamo))), nextTip);
            if (!string.IsNullOrEmpty(camo))
            {
                var clearCamoTip = new Tip("Clear camo", "Remove camouflage from this preset. Ctrl+Z undoes.");
                ui.Button("Clear camo", Ui.Callback(() => Ui.Guard("Own paint", () => SetCamo(""))), clearCamoTip);
            }
        }
    });

    static PaintSnapshot SnapshotOf(PaintJob j) => new(j.TintR, j.TintG, j.TintB, j.Saturation, j.Roughness, j.Metallic, j.Condition, j.Grime, j.Scale, j.ColourMapUri ?? "");

    static void ApplySnapshot(PaintJob j, PaintSnapshot s)
    {
        j.TintR = s.TintR; j.TintG = s.TintG; j.TintB = s.TintB;
        j.Saturation = s.Saturation; j.Roughness = s.Roughness; j.Metallic = s.Metallic;
        j.Condition = s.Condition; j.Grime = s.Grime; j.Scale = s.Scale;
        j.ColourMapUri = s.ColourMapUri;
    }

    /// A slider being dragged: the change shows at once; when it's left alone (or another setting is touched) the
    /// whole drag becomes one undoable step.
    sealed class Drag
    {
        public readonly int Part; // whose painter: looked up again each time
        public readonly int Slot;
        public readonly string What;
        public readonly Action<PaintJob, float> Set;
        public readonly float Old;
        public readonly IntPtr Design;
        public float New, At;
        public Drag(int part, int slot, string what, Action<PaintJob, float> set, float old)
        {
            (Part, Slot, What, Set, Old) = (part, slot, what, set, old);
            Design = DesignEditor.Instance?.Core?.Target?.Pointer ?? IntPtr.Zero;
        }
    }
    static Drag? drag;

    static void Slide(int part, int slot, string what, Func<PaintJob, float> get, Action<PaintJob, float> set, float value)
    {
        if (DesignEditor.Instance?.CaptureBlocked() == true) return;
        if (PainterOf(part) is not { } p || Jobs(p).GetPaintJob(slot) is not { } job) return;
        if (drag != null && (drag.Slot != slot || drag.What != what || drag.Part != part
            || drag.Design != (DesignEditor.Instance?.Core?.Target?.Pointer ?? IntPtr.Zero))) Commit();
        drag ??= new Drag(part, slot, what, set, get(job));
        set(job, value);
        drag.New = value;
        drag.At = UnityEngine.Time.unscaledTime;
        Repaint(p, slot);
    }

    /// From DesignEditor.Update: a slider left alone for half a second is done.
    internal static void Tick()
    {
        if (PhotoShot.Capturing || DrawingSheet.Capturing) return;
        if (drag != null && UnityEngine.Time.unscaledTime - drag.At > 0.5f) Commit();
    }

    // Never carry a pending slider drag into another editor/vehicle that reuses
    // the same part IDs. Its displayed value has already been applied.
    internal static void LeftEditor() => drag = null;

    static void Commit()
    {
        var d = drag;
        drag = null;
        if (d == null || Math.Abs(d.New - d.Old) < 1e-6f || d.Design != (DesignEditor.Instance?.Core?.Target?.Pointer ?? IntPtr.Zero)) return;
        void Put(float v)
        {
            if (d.Design != (DesignEditor.Instance?.Core?.Target?.Pointer ?? IntPtr.Zero)) return;
            if (PainterOf(d.Part) is not { } q || Jobs(q).GetPaintJob(d.Slot) is not { } j) return;
            d.Set(j, v);
            Repaint(q, d.Slot);
            Hotkeys.Current?.RequestRedraw(); // the panel's slider follows
        }
        DesignEditor.Instance?.Undoable($"{Name(d.Slot)} {d.What}", () => Put(d.New), () => Put(d.Old));
    }

    static string Short(string? uri) => string.IsNullOrEmpty(uri) ? "none" : uri.Contains('/') ? Path.GetFileNameWithoutExtension(uri) : "game camo";

    static string Name(int slot) => $"Preset {slot - First + 1}";

    /// The paint job's settings to its materials: reloaded, then every material on that slot repainted.
    static void Repaint(VehicleMaterialPainter p, int slot)
    {
        p.GetPaintJob(slot)?.PaintJobReference.MarkModified(); // saved with the design
        p.GetPaintJob(slot)?.Refresh();
        var materials = p.materialRegister.Materials;
        int count = materials.Cast<Il2CppSystem.Collections.Generic.IReadOnlyCollection<VehicleMaterial>>().Count;
        for (int i = 0; i < count; i++)
            if (materials[i] is { } m && (int)m.PaintSlot == slot && p.materialRegister.TryGetMappedTransform(m, out var t)) p.Process(m, t);
    }

    /// Gives `parts` paint `slot` (0: the vehicle's) as one undoable step: Ctrl+Z puts back each part's paint from before.
    static void Assign(VehicleMaterialPainter p, List<int> parts, int slot)
    {
        var owners = Owners(p);
        var before = parts.ToDictionary(v => v, v => owners.GetValueOrDefault(v));
        var after = parts.ToDictionary(v => v, _ => slot);
        int moved = 0;
        int any = parts[0]; // its painter when the step runs (a rebuilt design has a new one)
        if (DesignEditor.Instance?.Undoable(slot == 0 ? "Vehicle paint" : Name(slot), () => moved = SetSlots(PainterOf(any) ?? p, after),
                                            () => SetSlots(PainterOf(any) ?? p, before)) != true)
            moved = SetSlots(p, after);
        DesignEditor.Instance?.Say(moved > 0 ? $"{parts.Count} part{(parts.Count == 1 ? "" : "s")}: {(slot == 0 ? "vehicle paint" : Name(slot) + " (its colours are in this panel)")}. Ctrl+Z undoes it."
                                             : "Own paint: no paintable material found on these parts", 5);
    }

    /// The own paint slots of those of `parts` that have one (part -> slot).
    internal static Dictionary<int, int> SlotsOf(IEnumerable<int> parts)
    {
        var list = parts.ToList();
        if (list.Select(PainterOf).FirstOrDefault(p => p != null) is not { } painter) return new();
        var owners = Owners(painter);
        return list.Where(owners.ContainsKey).ToDictionary(v => v, v => owners[v]);
    }

    /// Parts to these paint slots (0: the vehicle's) from inside a QoL edit's own undoable step, so separated copies keep
    /// their part's own paint and removed parts leave the lists. Never throws into the edit.
    /// `near`: parts painted by the same painter, for when those in `slots` aren't painted yet (a copy just made: its
    /// materials come after, and then take the slot from the list).
    internal static void Put(Dictionary<int, int> slots, IEnumerable<int>? near = null) => Ui.Guard("Own paint", () =>
    {
        if (slots.Count > 0 && slots.Keys.Concat(near ?? Enumerable.Empty<int>()).Select(PainterOf).FirstOrDefault(p => p != null) is { } painter)
            SetSlots(painter, slots);
    });

    /// Each part to its paint slot (0: the vehicle's), making own paint jobs that aren't there yet, and repaints them.
    /// Returns how many materials moved.
    static int SetSlots(VehicleMaterialPainter p, Dictionary<int, int> slots)
    {
        foreach (int slot in slots.Values.Where(s => s != 0).Distinct()) EnsureJob(p, slot);
        var jobs = Jobs(p);
        // The lists of parts, one per own paint.
        var owners = Owners(p);
        foreach (var (v, slot) in slots) { if (slot == 0) owners.Remove(v); else owners[v] = slot; }
        var changed = new HashSet<int>(slots.Values.Where(s => s != 0));
        for (int s = First; s < Math.Min(jobs.PaintJobCount, Last + 1); s++)
            if (jobs.GetPaintJob(s) is { } j && (j.Description ?? "").StartsWith(Tag))
            {
                var slotOwners = owners.Where(o => o.Value == s).Select(o => o.Key).OrderBy(v => v).ToArray();
                string description = slotOwners.Length == 0 ? Tag : Tag + " " + string.Join(" ", slotOwners);
                bool modified = false;
                if (j.Description != description) { j.Description = description; modified = true; }
                // Clear stale custom camo URLs from empty presets so unmodded saves don't retain missing PNG references.
                if (slotOwners.Length == 0 && !string.IsNullOrEmpty(j.ColourMapUri)) { j.ColourMapUri = ""; modified = true; }
                if (modified) changed.Add(s); // removals matter too, including a reset to vehicle paint
            }
        ownerCache.Remove(p.Pointer); // the lists changed: read them again
        // The parts' outside materials to their slots.
        int moved = 0;
        foreach (var part in DesignEditor.Instance!.AllParts().Where(o => slots.ContainsKey((int)o.VUID)))
        {
            int slot = slots[(int)part.VUID];
            var transform = part.GetComponent<VehicleTransform>();
            if (transform == null || !p.materialRegister.TryGetMappedMaterials(transform, out var materials) || materials == null) continue;
            int count = materials.Cast<Il2CppSystem.Collections.Generic.IReadOnlyCollection<VehicleMaterial>>().Count;
            for (int i = 0; i < count; i++)
            {
                var m = materials[i];
                if (m == null || !(m.PaintSlot == VehicleMaterialSlot.Exterior || (int)m.PaintSlot >= First)) continue; // the outside only
                m.PaintSlot = slot == 0 ? VehicleMaterialSlot.Exterior : (VehicleMaterialSlot)slot;
                p.Process(m, transform);
                moved++;
            }
        }
        // Shrink PaintJobCount back down when trailing QoL slots (or all QoL slots) are no longer used.
        int trimmed = PartPaintPersistence.TrimmedSlotCount(jobs.PaintJobCount, NativeSlotCount, First, owners.Values);
        if (trimmed < jobs.PaintJobCount)
        {
            int had = jobs.PaintJobCount;
            p.SetPaintJobCount(trimmed);
            SyncPaintJobIDs(p);
            changed.RemoveWhere(s => s >= trimmed);
            Plugin.ModLog.LogInfo($"Own paint: trimmed unused slots {had} -> {trimmed} (vanilla-clean={(trimmed <= NativeSlotCount)})");
        }
        foreach (int slot in changed) Repaint(p, slot);
        Hotkeys.Current?.RequestRedraw();
        var check = Owners(p);
        Plugin.ModLog.LogInfo($"Own paint: {string.Join(", ", slots.Select(s => $"{s.Key} -> {(s.Value == 0 ? "vehicle" : Name(s.Value))}"))}, {moved} materials; " +
                              $"read back: {string.Join(",", slots.Keys.Select(v => $"{v}={check.GetValueOrDefault(v)}"))}");
        return moved;
    }

    static void ClearAllPresets(VehicleMaterialPainter p, int anyVuid)
    {
        var owners = Owners(p);
        var before = new Dictionary<int, int>(owners);
        var after = owners.Keys.ToDictionary(v => v, _ => 0);
        void Strip(VehicleMaterialPainter q)
        {
            if (after.Count > 0) SetSlots(q, after);
            else
            {
                var jobs = Jobs(q);
                if (jobs.PaintJobCount > NativeSlotCount)
                {
                    int had = jobs.PaintJobCount;
                    q.SetPaintJobCount(NativeSlotCount);
                    SyncPaintJobIDs(q);
                    ownerCache.Remove(q.Pointer);
                    Plugin.ModLog.LogInfo($"Own paint: stripped empty QoL slots {had} -> {NativeSlotCount}");
                }
            }
        }
        if (before.Count > 0)
        {
            if (DesignEditor.Instance?.Undoable("Clear all own paints", () => Strip(PainterOf(anyVuid) ?? p),
                                                () => SetSlots(PainterOf(anyVuid) ?? p, before)) != true)
                Strip(p);
        }
        else Strip(p);
        DesignEditor.Instance?.Say("Cleared all QoL paint presets (blueprint is now vanilla-clean). Save to update the file.", 6);
    }

    /// Own paint `slot`'s paint job: made if it isn't there yet (registered with the design, so it's saved, and listed
    /// in the design's paint jobs), starting as a copy of the Primary paint.
    static void EnsureJob(VehicleMaterialPainter p, int slot)
    {
        var jobs = Jobs(p);
        if (slot != 0 && jobs.PaintJobCount <= slot)
        {
            int had = jobs.PaintJobCount;
            p.SetPaintJobCount(slot + 1);
            Plugin.ModLog.LogInfo($"Own paint: paint jobs {had} -> {jobs.PaintJobCount}: " +
                                  string.Join("; ", Enumerable.Range(0, jobs.PaintJobCount).Select(i => jobs.GetPaintJob(i) is { } j ? $"{i} '{j.Name}' slot {j.Slot} '{j.ColourMapUri}'" : $"{i} none")));
        }
        if (!themesLogged)
        {
            themesLogged = true;
            var names = PaintJobDesigner.PaintThemeNames;
            var tags = PaintJobDesigner.PaintThemeTags;
            Plugin.ModLog.LogInfo($"Own paint: Paint tab themes [{(names == null ? "" : string.Join(", ", names))}], tags [{(tags == null ? "" : string.Join(", ", tags))}]");
        }
        // SetPaintJobCount can already create the default job. Both existing and freshly created references must
        // appear in the register; otherwise the live paint can be absent from the saved design's slot list.
        if (slot != 0 && p.GetPaintJob(slot) is { } loader && !loader.PaintJobReference.HasBlueprint)
        {
            var made = loader.PaintJobReference.EnsureReference();
            Plugin.ModLog.LogInfo($"Own paint: made a paint job for slot {slot} ({(made == null ? "none" : "id " + loader.PaintJobReference.BlueprintID)})");
        }
        SyncPaintJobIDs(p);
        if (slot != 0 && jobs.GetPaintJob(slot) is { } job && !(job.Description ?? "").StartsWith(Tag))
        {
            // A new own paint: named, and looking like the Primary paint until it's changed.
            var primary = jobs.GetPaintJob(0);
            job.Name = Name(slot);
            job.Description = Tag;
            ownerCache.Clear();
            job.ColourMapUri = primary.ColourMapUri;
            job.Scale = primary.Scale; job.Roughness = primary.Roughness; job.Metallic = primary.Metallic;
            job.TintR = primary.TintR; job.TintG = primary.TintG; job.TintB = primary.TintB;
            job.Saturation = primary.Saturation; job.Condition = primary.Condition; job.Grime = primary.Grime;
            p.GetPaintJob(slot)?.PaintJobReference.MarkModified();
        }
    }

    static void SyncPaintJobIDs(VehicleMaterialPainter p)
    {
        var register = p.blueprint.Blueprint;
        var ids = Enumerable.Range(0, Jobs(p).PaintJobCount)
            .Select(i => p.GetPaintJob(i) is { } loader && loader.PaintJobReference.HasBlueprint ? loader.PaintJobReference.BlueprintID : -1).ToArray();
        var previous = register.PaintJobIDs;
        if (previous != null && previous.SequenceEqual(ids)) return;
        string was = previous == null ? "" : string.Join(",", previous);
        register.PaintJobIDs = ids;
        p.blueprint.NotifyModified();
        Plugin.ModLog.LogInfo($"Own paint: paint job list [{was}] -> [{string.Join(",", ids)}]");
    }
}

/// Images the game loads by address (camo in the Paint tab, decals): each address is logged once, and a local image the
/// address doesn't find, but which is in My Games\Sprocket, is loaded from there (the address written properly, spaces
/// and accents escaped).
[HarmonyPatch]
public static class ImageAddresses
{
    static readonly HashSet<string> seen = new();

    // Where every image download gets its address, whichever game code asks (hooks on the game's own image loader
    // never ran: its small methods are compiled into their callers).
    [HarmonyPrefix, HarmonyPatch(typeof(UnityEngine.Networking.UnityWebRequestTexture), nameof(UnityEngine.Networking.UnityWebRequestTexture.GetTexture), new[] { typeof(string) })]
    static void Texture(ref string uri) { var u = uri; Ui.Guard("Image address", () => u = Fix(u)); uri = u; }

    [HarmonyPrefix, HarmonyPatch(typeof(UnityEngine.Networking.UnityWebRequestTexture), nameof(UnityEngine.Networking.UnityWebRequestTexture.GetTexture), new[] { typeof(string), typeof(bool) })]
    static void TextureReadable(ref string uri) { var u = uri; Ui.Guard("Image address", () => u = Fix(u)); uri = u; }

    [HarmonyPrefix, HarmonyPatch(typeof(UnityEngine.Networking.UnityWebRequest), nameof(UnityEngine.Networking.UnityWebRequest.url), MethodType.Setter)]
    static void Url(ref string value) { var u = value; Ui.Guard("Image address", () => u = Fix(u)); value = u; }

    /// The same address, or one for the same image in My Games\Sprocket when the address doesn't find it.
    static string Fix(string uri)
    {
        if (string.IsNullOrEmpty(uri)) return uri;
        bool fileUri = uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase);
        if (!fileUri && (uri.Contains("://") || !uri.Contains('/') && !uri.Contains('\\'))) return uri; // web or game asset: not ours to touch
        string path;
        try { path = fileUri ? new Uri(uri).LocalPath : uri; } catch (Exception) { path = uri; }
        string? found = File.Exists(path) ? path : null;
        if (found == null)
        {
            // Relative ("Sprocket/Paint/x.png") or moved: look under My Games for the same place, then the same name.
            var games = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games");
            var tail = uri.Replace('\\', '/');
            int at = tail.IndexOf("Sprocket/", StringComparison.OrdinalIgnoreCase);
            var candidate = at >= 0 ? Path.Combine(games, tail[at..].Replace('/', Path.DirectorySeparatorChar)) : "";
            if (File.Exists(candidate)) found = candidate;
            else
                // The folder the address names first: a decal's shared.png mustn't turn into a paint's of that name.
                foreach (var folder in tail.Contains("/Decals/", StringComparison.OrdinalIgnoreCase) ? new[] { "Decals", "Paint" } : new[] { "Paint", "Decals" })
                    if (Path.Combine(games, "Sprocket", folder, Path.GetFileName(path)) is var named && File.Exists(named)) { found = named; break; }
        }
        if (found == null) { Log(uri, "file not found in My Games\\Sprocket either"); return uri; }
        // Written properly (spaces and accents escaped); an address already just that stays as it is.
        var proper = new Uri(Path.GetFullPath(found)).AbsoluteUri;
        if (proper == uri) { Log(uri, null); return uri; }
        Log(uri, "loaded as " + proper);
        return proper;
    }

    static void Log(string uri, string? note)
    {
        if (seen.Add(uri)) Plugin.ModLog.LogInfo($"Image: '{uri}'{(note == null ? "" : ": " + note)}");
    }
}
