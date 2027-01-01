using BepInEx;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Sprocket.UI;
using Sprocket.VehicleDesigner;
using Sprocket.VehicleDesigner.Access;
using Sprocket.Vehicles;
using Sprocket.Vehicles.MeshGeneration;
using Sprocket.Vehicles.PlateStructures;
using Sprocket.Vehicles.PlateStructures.Design;
using UnityEngine;
using NativeTask = Il2CppSystem.Threading.Tasks.Task;

namespace SprocketQoL;

/// What a design edit produced: the new blueprint, the part to offer Restore on, and a line for the log.
public record EditResult(string Json, int FocusPart, string Log);

/// Runs QoL design edits: save the open design as JSON, change it, back both up, and have the game load the result.
/// The game has no way to change a part's type in place, and its own loader always rebuilds a valid vehicle.
public sealed class DesignEditor : MonoBehaviour
{
    internal static DesignEditor? Instance;
    private VehicleDesignerCore? core;
    private VehicleBlueprintSerializer? serializer;
    private NativeTask? pending;
    private System.Action? queued;
    private System.Action? afterEdit; // runs once the requested live edit is done (in place or reloaded)
    private Func<string, EditResult>? edit;
    private Func<string, AddonEdits.EditPlan>? liveEdit;
    // Delegates handed to one of the game's undo steps mustn't be collected while it can call them: each step's are
    // kept until the game lets the step go (UndoStepLifetime).
    private static readonly Dictionary<IntPtr, List<object>> alive = new();
    private static List<object> keeping = new();
    private string editName = "", doneMessage = "", status = "";
    private string? recoveryJson, recoveryDir;
    private IntPtr recoveryTarget;
    private readonly VehicleSession vehicles = new();
    private int requestSession, recoverySession; // the vehicle session an edit was asked for in, and its Restore's
    private bool restoring, ready, busy;
    private int waits;
    private float nextLookup, statusUntil;
    private IntPtr lastTurretTargetPtr;
    private int lastTurretUndo = -1;
    private string? cachedStubHeaderJson;
    private int cachedStubHeaderSession = -1;
    internal int LastEditedPart { get; private set; } = -1;
    private bool RecoveryBelongsHere => recoveryTarget != IntPtr.Zero && core?.Target?.Pointer == recoveryTarget && recoverySession == vehicles.Now;
    internal bool CanRestore => recoveryJson != null && !busy && RecoveryBelongsHere;
    internal bool IsReady => ready;
    internal int Session => vehicles.Now; // changes whenever another vehicle is opened or the editor is left
    internal bool IsBusy => busy;
    internal VehicleDesignerCore? Core => core;
    public DesignEditor(IntPtr pointer) : base(pointer) { Instance = this; }

    internal void Say(string text, float seconds = 6) { status = text; statusUntil = Time.unscaledTime + seconds; }

    internal bool CaptureBlocked()
    {
        if (!PhotoShot.Capturing && !DrawingSheet.Capturing) return false;
        Say("Finish the photo or drawing capture before editing the vehicle.", 4);
        return true;
    }

    internal void RequestEdit(string name, string done, Func<string, EditResult> change)
    {
        if (busy || CaptureBlocked()) return;
        Plugin.ModLog.LogInfo($"QOL requested: {name}");
        editName = name; doneMessage = done; edit = change; afterEdit = null; requestSession = vehicles.Now;
        busy = true; Say(name + "...", 30);
        queued = RunEdit; // runs from Update, outside the game's inspector drawing
    }

    /// An edit applied in place as one of the game's undoable steps (Ctrl+Z), falling back to loading the edited
    /// design when it can't be (a changed part shares its mesh, or applying in place fails). `then` runs once it's done.
    internal void RequestLiveEdit(string name, string done, Func<string, AddonEdits.EditPlan> change, System.Action? then = null)
    {
        if (busy || CaptureBlocked()) return;
        Plugin.ModLog.LogInfo($"QOL requested: {name}");
        editName = name; doneMessage = done; liveEdit = change; afterEdit = then; requestSession = vehicles.Now; captureNextClothSwaps = false;
        busy = true; Say(name + "...", 30);
        queued = RunLiveEdit;
    }

    internal void RequestClothLiveEdit(string name, string done, Func<string, AddonEdits.EditPlan> change, System.Action? then = null)
    {
        if (busy || CaptureBlocked()) return;
        Plugin.ModLog.LogInfo($"QOL requested (cloth live): {name}");
        editName = name; doneMessage = done; liveEdit = change; afterEdit = then; requestSession = vehicles.Now; captureNextClothSwaps = true;
        busy = true; Say(name + "...", 30);
        queued = RunLiveEdit;
    }

    private void AfterEdit()
    {
        var then = afterEdit;
        afterEdit = null;
        try { then?.Invoke(); }
        catch (Exception ex) { Plugin.ModLog.LogWarning($"After {editName}: {ex.Message}"); }
    }

    private Func<string, (string Json, List<List<(int Source, int Added)>> Groups, string Log)>? separate;

    /// Separate as one of the game's own steps, so Ctrl+Z undoes it: for each new add-on (a group: the part's copy, and
    /// its twin's) the game duplicates the part (and its twin), then the copies take their faces and the part keeps the
    /// rest. The result is saved to memory and checked against the planned design; if anything differs (or the part is a
    /// hull or turret, which can't be duplicated into an add-on), the planned design is loaded instead.
    internal void RequestSeparate(string name, string done, Func<string, (string Json, List<List<(int Source, int Added)>> Groups, string Log)> plan)
    {
        if (busy || CaptureBlocked()) return;
        Plugin.ModLog.LogInfo($"QOL requested: {name}");
        editName = name; doneMessage = done; separate = plan; afterEdit = null; requestSession = vehicles.Now;
        busy = true; Say(editName + "...", 30);
        queued = RunSeparate;
    }

    private void RunSeparate()
    {
        if (!EditorIdle(RunSeparate)) return;
        string original = Snapshot();
        var (planned, groups, log) = separate!(original);
        Backup(original, planned);
        Plugin.ModLog.LogInfo($"QOL_EDIT {editName}: {log}; backup={recoveryDir}");
        string? why = null;
        try { why = SeparateInPlace(original, planned, groups); }
        catch (Exception ex) { why = ex.Message; Plugin.ModLog.LogWarning($"QOL_LIVE separate: {ex}"); }
        if (why == null) { busy = false; return; }
        Plugin.ModLog.LogInfo($"QOL_LIVE separate not in place ({why}); loading the planned design instead");
        SetRecovery(original, groups[0][0].Added);
        restoring = false;
        doneMessage += " Restore undoes it.";
        IsolateView.Show();
        vehicles.Loading();
        pending = core!.Load(serializer!.DeserializeJSON(planned), Il2CppSystem.Threading.CancellationToken.None);
    }

    /// Null when done in place; else why not (nothing changed then, or the check found a difference and the planned
    /// design is about to be loaded over it).
    private string? SeparateInPlace(string original, string planned, List<List<(int Source, int Added)>> groups)
    {
        var byId = new Dictionary<int, VehicleObject>();
        foreach (var o in AllParts()) byId[(int)o.VUID] = o;
        PlateStructure StructureOf(VehicleObject o) => Each(o.Components).Select(c => c?.TryCast<PlateStructure>()).FirstOrDefault(s => s?.Mesh != null)
                                                       ?? throw new Exception($"part {(int)o.VUID} has no plate structure");
        var parts = groups[0]; // every new add-on comes from the same part (and its twin)
        var sources = parts.Select(p => byId.TryGetValue(p.Source, out var o) ? o : throw new Exception($"part {p.Source} isn't in the vehicle")).ToList();
        if (sources.Any(o => o.GUID != Conversion.AddonGuid)) return "a hull or turret can't be duplicated into an add-on";
        // The parts' live shape may be shared only with each other and the game's mirror images, or loading it changes others.
        var saved = Conversion.Objects(Conversion.Parse(original)).Keys.ToHashSet();
        var shapes = sources.Select(o => StructureOf(o).Mesh.Pointer).ToHashSet();
        foreach (var (v, o) in byId)
            if (saved.Contains(v) && !parts.Any(p => p.Source == v) && Each(o.Components).Any(c => c?.TryCast<PlateStructure>() is { Mesh: { } m } && shapes.Contains(m.Pointer)))
                return $"part {v} shares the shape";
        var before = Meshes(original);
        var after = Meshes(planned);
        var oldShape = before[AddonEdits.MeshIdOf(original, parts[0].Source)];
        var keptShape = after[AddonEdits.MeshIdOf(planned, parts[0].Source)];
        var newShapes = groups.Select(g => after[AddonEdits.MeshIdOf(planned, g[0].Added)]).ToList();

        var ops = core!.Editor.operations;
        int group = ops.GetNewGroupID();
        var refs = new Il2CppReferenceArray<ISoftVehicleObject>(sources.Select(o => o.GetReference()).ToArray());
        var dups = groups.Select(_ => ops.Duplicate(refs, DuplicateOptions.Copy, group)).ToList(); // one copy per new add-on
        List<VehicleObject> Copies(int i) => sources.Select(s => dups[i].GetDupe(s) ?? throw new Exception($"the game made no copy of part {(int)s.VUID}")).ToList();
        var copies = Enumerable.Range(0, groups.Count).Select(Copies).ToList();
        var allCopies = copies.SelectMany(c => c).ToList();
        if (allCopies.Select(c => c.Pointer).Distinct().Count() != allCopies.Count) return "the game made one copy for two pieces";
        // Parts attached to the part were copied with it: they stay on the part only.
        var extra = allCopies.SelectMany(c => Each(c.GetComponent<VehicleTransform>().Children)).Select(t => t?.VehicleObject).Where(o => o != null).Select(o => o!.GetReference()).ToArray();
        if (extra.Length > 0) ops.Destroy(new Il2CppReferenceArray<ISoftVehicleObject>(extra), group);
        string name = editName, done = doneMessage;
        var paint = PartPaint.SlotsOf(sources.Select(s => (int)s.VUID)); // the copies keep their part's own paint
        void Shapes(bool forward)
        {
            foreach (var s in sources) { StructureOf(s).Mesh.LoadBlueprint(forward ? keptShape : oldShape); StructureOf(s).RequestMeshRefresh(); }
            var copied = paint.Count == 0 ? new Dictionary<int, int>() : Enumerable.Range(0, groups.Count)
                .SelectMany(i => Copies(i).Select((c, j) => (Copy: (int)c.VUID, Source: (int)sources[j].VUID)))
                .Where(p => paint.ContainsKey(p.Source)).ToDictionary(p => p.Copy, p => forward ? paint[p.Source] : 0);
            if (!forward) { PartPaint.Put(copied, paint.Keys); return; }
            for (int i = 0; i < groups.Count; i++)
            {
                var now = Copies(i);
                PlateStructureMesh? own = null; // the copies' own shape (a twin pair's copies share it, as twins do)
                for (int j = 0; j < now.Count; j++)
                {
                    // Exactly where the part is (a copy the game offsets, as for Alt-dragging, goes back onto it).
                    var (from, to) = (sources[j].GetComponent<VehicleTransform>(), now[j].GetComponent<VehicleTransform>());
                    to.SetLocalPositionAndRotation(from.LocalPosition, from.LocalRotation);
                    // The game's copy still shares the part's shape (the game splits them only when one is edited): it
                    // gets a new one from the vehicle's shape register, or loading its faces would change the part too.
                    var structure = StructureOf(now[j]);
                    if (sources.Any(s => StructureOf(s).Mesh.Pointer == structure.Mesh.Pointer))
                        structure.Mesh = own ??= core!.Target.Cast<IVehicleGateway>().Meshes.New<PlateStructureMesh>();
                    structure.Mesh.LoadBlueprint(newShapes[i]);
                    structure.RequestMeshRefresh();
                }
                if (now.Count == 2 && now[0].GetComponent<VehicleTransform>() is { } a && now[1].GetComponent<VehicleTransform>() is { } b && a.Mirror?.Pointer != b.Pointer)
                    VehicleTransform.SetMirrors(a, b);
            }
            PartPaint.Put(copied, paint.Keys); // the copies aren't painted yet: found through their parts' painter
        }
        bool executed = false;
        var callbacks = new VehicleOperationCallbacks
        {
            Execute = Keep(DelegateSupport.ConvertDelegate<Il2CppSystem.Func<IVehicleOperatorContext, VehicleOPExecutionResult>>(
                new Func<IVehicleOperatorContext, VehicleOPExecutionResult>(_ =>
                {
                    try { Shapes(true); executed = true; return VehicleOPExecutionResult.Executed; }
                    catch (Exception ex) { Plugin.ModLog.LogError($"{name}: {ex}"); return VehicleOPExecutionResult.Cancelled; }
                }))!),
            Revert = Keep(DelegateSupport.ConvertDelegate<Il2CppSystem.Action<IVehicleOperatorContext>>(
                new Action<IVehicleOperatorContext>(_ => { try { Shapes(false); } catch (Exception ex) { Plugin.ModLog.LogError($"{name} undo: {ex}"); } }))!),
        };
        var flags = Sprocket.VehicleDesigner.Operations.VehicleOp.InternalOpToVehicleOpFlags(global::Operations.Operation.DefaultFlags)
                    | VehicleOperationFlags.Undo | VehicleOperationFlags.Redo | VehicleOperationFlags.Register;
        KeptFor(ops.CreateOp(name, ref callbacks, flags, group, VehicleOpExecutionMode.Synchronous));
        if (!executed) return "the shapes didn't go in";
        if (allCopies.Any(c => sources.Any(s => StructureOf(s).Mesh.Pointer == StructureOf(c).Mesh.Pointer))) return "a copy still shares the part's shape";

        // The check: saved now, the design must match the plan: every part's face count, and each copy placed, flipped,
        // mirrored and linked as planned.
        string check = Snapshot();
        var want = Conversion.Objects(Conversion.Parse(planned));
        var got = Conversion.Objects(Conversion.Parse(check));
        var wantFaces = AddonEdits.FaceCounts(planned);
        var gotFaces = AddonEdits.FaceCounts(check);
        var added = groups.SelectMany(g => g.Select(p => p.Added)).ToHashSet();
        var copyIds = copies.Select(g => g.Select(c => (int)c.VUID).ToList()).ToList();
        var problems = new List<string>();
        if (got.Count != want.Count) problems.Add($"{got.Count} parts, planned {want.Count}");
        foreach (var (v, n) in wantFaces.Where(kv => want.ContainsKey(kv.Key) && !added.Contains(kv.Key)))
            if (gotFaces.GetValueOrDefault(v) != n) problems.Add($"part {v} has {gotFaces.GetValueOrDefault(v)} faces, planned {n}");
        for (int i = 0; i < groups.Count; i++)
        {
            var pieces = groups[i];
            for (int j = 0; j < pieces.Count; j++)
            {
                int c = copyIds[i][j];
                var (w, g) = (want[pieces[j].Added], got.GetValueOrDefault(c));
                if (g == null) { problems.Add($"copy {c} not saved"); continue; }
                if (gotFaces.GetValueOrDefault(c) != wantFaces[pieces[j].Added]) problems.Add($"copy {c} has {gotFaces.GetValueOrDefault(c)} faces, planned {wantFaces[pieces[j].Added]}");
                if (g["pvuid"]!.GetValue<int>() != w["pvuid"]!.GetValue<int>()) problems.Add($"copy {c} hangs on {g["pvuid"]}, planned {w["pvuid"]}");
                if ((g["flags"]!.GetValue<int>() & 5) != (w["flags"]!.GetValue<int>() & 5)) problems.Add($"copy {c} flags {g["flags"]}, planned {w["flags"]}");
                if (!Conversion.Near(Conversion.Local(g["transform"]!), Conversion.Local(w["transform"]!))) problems.Add($"copy {c} placed elsewhere");
                if (pieces.Count == 2 && g["transform"]!["mirrorVuid"]!.GetValue<int>() != copyIds[i][1 - j]) problems.Add($"copy {c} not linked to its twin");
            }
            // A copy the game should show twice (mirrored mark, no twin): the structure draws its own image (its mirrored
            // meshes, across the centre), which it does when it counts itself mirrored.
            if (pieces.Count == 1 && (want[pieces[0].Added]["flags"]!.GetValue<int>() & 4) != 0 && !StructureOf(copies[i][0]).Mirrored)
                problems.Add($"copy {copyIds[i][0]} isn't shown on the other side");
        }
        if (problems.Count > 0) return "the check found: " + string.Join("; ", problems);
        // The new add-on selected, in the same step: the part's shape editor closes (its own Ctrl+Z covers shape edits
        // only), so Ctrl+Z undoes the separate straight away.
        try { ops.Select(StructureOf(copies[0][0]), Sprocket.Vehicles.Selection.SelectionMode.Set, group); }
        catch (Exception ex) { Plugin.ModLog.LogWarning($"QOL_LIVE {name}: couldn't select the new add-on: {ex.Message}"); }
        Plugin.ModLog.LogInfo($"QOL_LIVE {name}: in place, new add-ons {string.Join(", ", copyIds.Select(g => string.Join(" and ", g)))}, checked against the plan");
        Say(done + " Ctrl+Z undoes it.", 8);
        LastEditedPart = -1;
        return null;
    }

    private readonly HashSet<int> filledRings = new();
    private float nextTurretCheck;

    /// A turret placed or copied with Mirror on gets a twin ring from the game with nothing on it (the game copies only
    /// the ring): once the placing is done, the body, guns and everything else get mirrored onto it. Once per turret.
    private void FillMirroredTurrets()
    {
        if (!(Plugin.TurretMirror?.Value ?? true)) return; // off: the twin is left as built (an asymmetric turret)
        if (core?.Editor == null || core.Editor.OperationInProgress || PhotoShot.Capturing || DrawingSheet.Capturing) return;
        foreach (var part in AllParts())
        {
            if (part.GUID != Conversion.RingGuid || part.GetComponent<VehicleTransform>() is not { } ring) continue;
            var twin = ring.Mirror;
            if (twin == null) continue; // Unity's own null check: a twin just deleted counts as none
            if (!Each(ring.Children).Any() || Each(twin.Children).Any() || !filledRings.Add((int)part.VUID)) continue;
            int vuid = (int)part.VUID;
            Plugin.ModLog.LogInfo($"Turret mirror: twin ring {(int)(twin.VehicleObject?.VUID ?? default)} of ring {vuid} has nothing on it; mirroring the turret onto it");
            RequestEdit("Mirroring turret", "The mirrored turret got its body and everything on it. Restore undoes it.", json =>
            {
                var (result, count, how) = Conversion.MirrorTurret(json, vuid);
                int body = Conversion.Objects(Conversion.Parse(result))[vuid]["structureID"]?.GetValue<int>() ?? vuid;
                return new EditResult(result, body, $"ring {vuid}: {count} parts {how}");
            });
            return;
        }
    }

    private readonly Dictionary<IntPtr, (Vector3 Pos, Quaternion Rot)> turretPoses = new();
    private IntPtr turretPosesTarget;

    /// Mirrored turrets stay mirrored. The game's turret ring isn't made to be mirrored (QoL allows it,
    /// TurretCopy.AllowCopy), and moving one of a pair puts its twin off centre and slides the drives off. So after each
    /// change, the side that was moved (the one selected, else the one that changed) is mirrored onto the other: the ring
    /// across the vehicle's centre and each linked part on it onto its twin, and parts on the moved side that moved without
    /// being selected (a drive) go back where they were.
    private void KeepTurretsMirrored()
    {
        // Off: each side stays as built. Forget the poses, so switching it back on doesn't snap the sides to match until
        // one of them moves again.
        if (!(Plugin.TurretMirror?.Value ?? true)) { turretPoses.Clear(); return; }
        if (busy || core?.Editor == null || core.Editor.OperationInProgress || core.Target == null) return;
        if (turretPosesTarget != core.Target.Pointer) { turretPoses.Clear(); turretPosesTarget = core.Target.Pointer; }
        HashSet<int>? selected = null;
        var seen = new HashSet<IntPtr>();
        foreach (var part in AllParts())
        {
            if (part.GUID != Conversion.RingGuid || part.GetComponent<VehicleTransform>() is not { } a || a.Mirror is not { } b
                || !seen.Add(a.Pointer) || !seen.Add(b.Pointer)) continue;
            List<VehicleTransform> Below(VehicleTransform top)
            {
                var found = new List<VehicleTransform>();
                for (var queue = new Queue<VehicleTransform>(new[] { top }); queue.Count > 0;)
                    foreach (var c in Each(queue.Dequeue().Children)) if (c != null) { found.Add(c); queue.Enqueue(c); }
                return found;
            }
            var onB = Below(b).Select(t => t.Pointer).ToHashSet();
            var pairs = new List<(VehicleTransform A, VehicleTransform B)> { (a, b) };
            foreach (var x in Below(a)) if (x.Mirror is { } y && onB.Contains(y.Pointer)) pairs.Add((x, y));
            bool Changed(VehicleTransform t) => turretPoses.TryGetValue(t.Pointer, out var was)
                && (Vector3.Distance(was.Pos, t.LocalPosition) > 1e-4f || Quaternion.Angle(was.Rot, t.LocalRotation) > 0.01f);
            void Remember() { foreach (var (x, y) in pairs) { turretPoses[x.Pointer] = (x.LocalPosition, x.LocalRotation); turretPoses[y.Pointer] = (y.LocalPosition, y.LocalRotation); } }
            bool changedA = pairs.Any(p => Changed(p.A)), changedB = pairs.Any(p => Changed(p.B));
            if (!changedA && !changedB) { Remember(); continue; }
            selected ??= SelectedParts().ToHashSet();
            // A selected part and what it hangs from up to its ring (picking a turret body and dragging moves its ring).
            var picked = new HashSet<IntPtr>();
            foreach (var t in pairs.SelectMany(p => new[] { p.A, p.B }).Concat(Below(a)).Concat(Below(b)))
                if (t.VehicleObject is { } o && selected.Contains((int)o.VUID))
                    for (var u = t; u != null && picked.Add(u.Pointer) && u.Pointer != a.Pointer && u.Pointer != b.Pointer; u = u.Parent) { }
            bool Picked(VehicleTransform t) => picked.Contains(t.Pointer);
            bool pickedA = pairs.Any(p => Picked(p.A)), pickedB = pairs.Any(p => Picked(p.B));
            bool leadA = pickedA != pickedB ? pickedA : changedA != changedB ? changedA : true;
            var lead = pairs.Select(p => leadA ? p.A : p.B).ToList();
            var follow = pairs.Select(p => leadA ? p.B : p.A).ToList();
            // Moved by hand: what moved on that side without being picked was the game, so it goes back.
            int restored = 0;
            if (lead.Any(t => Picked(t) && Changed(t)))
                foreach (var t in lead.Where(t => !Picked(t) && Changed(t)))
                {
                    var was = turretPoses[t.Pointer];
                    t.SetLocalPositionAndRotation(was.Pos, was.Rot);
                    restored++;
                }
            (System.Numerics.Vector3, System.Numerics.Quaternion)? shared = null;
            if (a.Parent != null && b.Parent != null && a.Parent.Pointer == b.Parent.Pointer)
            {
                var (pp, pq) = (a.Parent.LocalPosition, a.Parent.LocalRotation); // the shared parent placed in the vehicle
                for (var u = a.Parent.Parent; u != null; u = u.Parent) { pp = u.LocalPosition + u.LocalRotation * pp; pq = u.LocalRotation * pq; }
                shared = (new(pp.x, pp.y, pp.z), new(pq.x, pq.y, pq.z, pq.w));
            }
            else if (a.Parent?.Mirror?.Pointer != b.Parent?.Pointer) { Remember(); continue; } // not on one parent or twin parents
            int moved = 0;
            for (int i = 0; i < pairs.Count; i++)
            {
                var (pos, rot) = Conversion.MirrorPose(new(lead[i].LocalPosition.x, lead[i].LocalPosition.y, lead[i].LocalPosition.z),
                    new(lead[i].LocalRotation.x, lead[i].LocalRotation.y, lead[i].LocalRotation.z, lead[i].LocalRotation.w), i == 0 ? shared : null);
                var want = (P: new Vector3(pos.X, pos.Y, pos.Z), Q: new Quaternion(rot.X, rot.Y, rot.Z, rot.W));
                if (Vector3.Distance(want.P, follow[i].LocalPosition) <= 1e-4f && Quaternion.Angle(want.Q, follow[i].LocalRotation) <= 0.01f) continue;
                follow[i].SetLocalPositionAndRotation(want.P, want.Q);
                moved++;
            }
            Remember();
            if (moved + restored > 0)
                Plugin.ModLog.LogInfo($"Turret mirror: ring {(int)(lead[0].VehicleObject?.VUID ?? default)} leads; {moved} parts of its twin mirrored, {restored} parts the game shifted on it put back");
        }
    }

    /// Ctrl+J, as in Blender: the selected add-ons join the last add-on, turret or hull selected (the active one).
    private void JoinHotkey()
    {
        if (!Keybinds.Pressed("join") || MeshTools.Typing() || CaptureBlocked()) return;
        var picked = SelectedParts();
        var addons = SelectedParts(Conversion.AddonGuid);
        var bodies = SelectedParts(Conversion.CompartmentGuid);
        int target = picked.LastOrDefault(v => addons.Contains(v) || bodies.Contains(v), -1);
        var others = addons.Where(v => v != target).ToList();
        if (target < 0 || others.Count == 0) { Say($"{Keybinds.Shown("join")}: select add-ons, then last the add-on, turret or hull they join.", 5); return; }
        Plugin.ModLog.LogInfo($"Ctrl+J: joining {string.Join(", ", others)} into {target} (selection order {string.Join(", ", picked)})");
        RequestLiveEdit("Merging add-ons", $"Merged {others.Count} add-on{(others.Count == 1 ? "" : "s")} into the last part selected.", json => AddonEdits.PlanMerge(json, target, others, LiveShapes(json)));
    }

    /// Attaches `children` to `parent` where they are, with the game's own operation (one undo step), like Blender's
    /// Parent to active. A child that `parent` hangs from is left out (that would loop).
    internal void ParentTo(int parent, IReadOnlyCollection<int> children)
    {
        if (!ready || busy || core?.Editor?.operations is not { } ops) return;
        var byId = new Dictionary<int, VehicleObject>();
        foreach (var o in Each(core.Target.Cast<IVehicleGateway>().ObjectReader.Items)) if (o != null) byId[(int)o.VUID] = o;
        if (!byId.TryGetValue(parent, out var to)) return;
        var above = new HashSet<int>(); // `parent` and every part it hangs from
        for (var t = to.transform; t != null; t = t.parent) if (t.GetComponent<VehicleObject>() is { } up) above.Add((int)up.VUID);
        var moving = children.Where(c => c != parent && !above.Contains(c) && byId.ContainsKey(c)).Select(c => byId[c]).ToList();
        if (moving.Count == 0) { Say("Parent to active: select the parts to attach, then last the part they attach to.", 6); return; }
        ops.SetParent(to.GetReference(), new Il2CppReferenceArray<ISoftVehicleObject>(moving.Select(c => c.GetReference()).ToArray()), ops.GetNewGroupID());
        Say($"Attached {moving.Count} part{(moving.Count == 1 ? "" : "s")} to part {parent}. Ctrl+Z undoes it.", 6);
        Plugin.ModLog.LogInfo($"Parent to active: {string.Join(", ", moving.Select(c => (int)c.VUID))} onto {parent}");
    }

    internal void RequestRestore()
    {
        if (!CanRestore || CaptureBlocked()) return;
        busy = true; Say("Restoring the design from before the last edit...", 30); requestSession = vehicles.Now;
        queued = Restore;
    }

    /// Parts currently selected in the editor, optionally only those of one part type.
    internal List<int> SelectedParts(string? guid = null)
    {
        var selection = core?.Editor?.SelectionReader;
        var found = new List<int>();
        if (selection == null) return found;
        var items = selection.Items;
        for (int i = 0; i < selection.Count; i++)
        {
            var part = items[i]?.VehicleObject;
            if (part != null && (guid == null || part.GUID == guid)) found.Add((int)part.VUID);
        }
        return found.Distinct().ToList();
    }

    /// Every part of the vehicle being edited.
    internal IEnumerable<VehicleObject> AllParts()
    {
        if (core?.Target == null) yield break;
        foreach (var part in Each(core.Target.Cast<IVehicleGateway>().ObjectReader.Items))
            if (part != null) yield return part;
    }

    /// Every component of every part of the vehicle being edited.
    internal IEnumerable<VehicleComponent> AllComponents()
    {
        if (core?.Target == null) yield break;
        foreach (var part in Each(core.Target.Cast<IVehicleGateway>().ObjectReader.Items))
            if (part != null)
                foreach (var c in Each(part.Components))
                    if (c != null) yield return c;
    }

    private bool liveShapesFailed;

    /// Where the game shows each part's shape (shape coordinates to vehicle space, by the game's own conversion), for the
    /// saved parts and the images of parts it shows twice. Null if the game won't say: edits then use the design's maths.
    /// Focused: only computes 4-point Unity transforms for parts in `savedJson` and their unsaved mirror images.
    internal AddonEdits.LiveShapes? LiveShapes(string savedJson)
    {
        if (liveShapesFailed) return null;
        try
        {
            var saved = new HashSet<int>();
            using (var doc = System.Text.Json.JsonDocument.Parse(savedJson))
            {
                if (doc.RootElement.TryGetProperty("objects", out var arr) && arr.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var el in arr.EnumerateArray())
                        if (el.TryGetProperty("vuid", out var vProp) && vProp.TryGetInt32(out int vuid))
                            saved.Add(vuid);
                }
            }
            var parts = new Dictionary<int, System.Numerics.Matrix4x4>(saved.Count);
            var byMesh = new Dictionary<IntPtr, List<int>>(saved.Count);
            var unsavedObjs = new List<VehicleObject>();
            static System.Numerics.Matrix4x4 PartMatrix(PlateStructure s, VehicleTransform t)
            {
                Vector3 At(float x, float y, float z) => t.WorldToVehicleSpace(s.StructureToWorldSpace(new Vector3(x, y, z)));
                Vector3 o = At(0, 0, 0), ex = At(1, 0, 0) - o, ey = At(0, 1, 0) - o, ez = At(0, 0, 1) - o;
                return new System.Numerics.Matrix4x4(ex.x, ex.y, ex.z, 0, ey.x, ey.y, ey.z, 0, ez.x, ez.y, ez.z, 0, o.x, o.y, o.z, 1);
            }
            foreach (var obj in AllParts())
            {
                int v = (int)obj.VUID;
                if (!saved.Contains(v)) { unsavedObjs.Add(obj); continue; }
                var s = Each(obj.Components).Select(c => c?.TryCast<PlateStructure>()).FirstOrDefault(x => x?.Mesh != null);
                var t = obj.GetComponent<VehicleTransform>();
                if (s == null || t == null) continue;
                parts[v] = PartMatrix(s, t);
                (byMesh.TryGetValue(s.Mesh.Pointer, out var list) ? list : byMesh[s.Mesh.Pointer] = new()).Add(v);
            }
            // Fast second pass: only unsaved mirror-image parts whose mesh pointer is in `byMesh`.
            var images = new Dictionary<int, System.Numerics.Matrix4x4>();
            if (byMesh.Count > 0)
            {
                foreach (var obj in unsavedObjs)
                {
                    var s = Each(obj.Components).Select(c => c?.TryCast<PlateStructure>()).FirstOrDefault(x => x?.Mesh != null);
                    if (s == null || !byMesh.TryGetValue(s.Mesh.Pointer, out var owners) || owners.Count != 1) continue;
                    var t = obj.GetComponent<VehicleTransform>();
                    if (t == null) continue;
                    images[owners[0]] = PartMatrix(s, t);
                }
            }
            return new AddonEdits.LiveShapes(parts, images);
        }
        catch (Exception ex)
        {
            liveShapesFailed = true;
            Plugin.ModLog.LogWarning($"Live part placement unavailable, using the design's maths: {ex.Message}");
            return null;
        }
    }

    /// Boxes round the parts the design has no shape for (hatches, periscopes, lights, wheels, tracks), by part, where the
    /// game shows them, in the vehicle's space as LiveShapes: each shown mesh's bounds, turned and placed as its renderer
    /// is, as triangles facing out. For the cloth to land on (AddonEdits.PlanDrape).
    internal Dictionary<int, List<(System.Numerics.Vector3 A, System.Numerics.Vector3 B, System.Numerics.Vector3 C)>> PartBoxes()
    {
        var boxes = new Dictionary<int, List<(System.Numerics.Vector3 A, System.Numerics.Vector3 B, System.Numerics.Vector3 C)>>();
        foreach (var part in AllParts())
        {
            if (Each(part.Components).Any(c => c?.TryCast<PlateStructure>() != null) || part.GetComponent<VehicleTransform>() is not { } t) continue;
            var list = new List<(System.Numerics.Vector3 A, System.Numerics.Vector3 B, System.Numerics.Vector3 C)>();
            foreach (var filter in part.GetComponentsInChildren<MeshFilter>())
            {
                if (filter.sharedMesh is not { } mesh || filter.GetComponent<MeshRenderer>() is not { enabled: true } || !filter.gameObject.activeInHierarchy
                    || filter.GetComponentInParent<VehicleObject>()?.Pointer != part.Pointer) continue; // a part on this one counts for itself
                var bounds = mesh.bounds;
                var c = new System.Numerics.Vector3[8]; // corner i: x, y, z from its bits 1, 2, 4
                for (int i = 0; i < 8; i++)
                {
                    var at = t.WorldToVehicleSpace(filter.transform.TransformPoint(new Vector3((i & 1) != 0 ? bounds.max.x : bounds.min.x,
                        (i & 2) != 0 ? bounds.max.y : bounds.min.y, (i & 4) != 0 ? bounds.max.z : bounds.min.z)));
                    c[i] = new(at.x, at.y, at.z);
                }
                var mid = c.Aggregate(System.Numerics.Vector3.Zero, (s, q) => s + q) / 8;
                foreach (int axis in new[] { 1, 2, 4 })
                    foreach (int side in new[] { 0, axis })
                    {
                        var (u, v) = axis == 1 ? (2, 4) : axis == 2 ? (1, 4) : (1, 2);
                        var q = new[] { side, side | u, side | u | v, side | v }.Select(i => c[i]).ToArray();
                        var normal = System.Numerics.Vector3.Cross(q[1] - q[0], q[2] - q[0]);
                        var outside = (q[0] + q[1] + q[2] + q[3]) / 4 - mid;
                        if (outside.LengthSquared() < 1e-12f) outside = side == 0 ? -normal : normal; // a flat mesh: its two faces face apart
                        if (System.Numerics.Vector3.Dot(normal, outside) < 0) System.Array.Reverse(q);
                        list.Add((q[0], q[1], q[2]));
                        list.Add((q[0], q[2], q[3]));
                    }
            }
            if (list.Count > 0) boxes[(int)part.VUID] = list;
        }
        return boxes;
    }

    /// Rich colliders for Cloth 2.0: excludes thin whip antennas, emits oriented Cloth.Capsule for gun barrels
    /// and roadwheels/sprockets/idlers, and OBB triangles for boxy parts (hatches, periscopes, stowage).
    internal (Dictionary<int, List<(System.Numerics.Vector3 A, System.Numerics.Vector3 B, System.Numerics.Vector3 C)>> Boxes,
              Dictionary<int, List<Cloth.Capsule>> Capsules) PartColliders()
    {
        var boxes = new Dictionary<int, List<(System.Numerics.Vector3 A, System.Numerics.Vector3 B, System.Numerics.Vector3 C)>>();
        var capsules = new Dictionary<int, List<Cloth.Capsule>>();
        foreach (var part in AllParts())
        {
            if (Each(part.Components).Any(c => c?.TryCast<PlateStructure>() != null) || part.GetComponent<VehicleTransform>() is not { } t) continue;
            string partName = part.gameObject?.name ?? "";
            if (partName.Contains("antenna", StringComparison.OrdinalIgnoreCase) || partName.Contains("aerial", StringComparison.OrdinalIgnoreCase))
                continue;

            var triList = new List<(System.Numerics.Vector3 A, System.Numerics.Vector3 B, System.Numerics.Vector3 C)>();
            var capList = new List<Cloth.Capsule>();
            foreach (var filter in part.GetComponentsInChildren<MeshFilter>())
            {
                if (filter.sharedMesh is not { } mesh || filter.GetComponent<MeshRenderer>() is not { enabled: true } || !filter.gameObject.activeInHierarchy
                    || filter.GetComponentInParent<VehicleObject>()?.Pointer != part.Pointer) continue;
                string fName = filter.gameObject.name ?? "";
                if (fName.Contains("antenna", StringComparison.OrdinalIgnoreCase) || fName.Contains("aerial", StringComparison.OrdinalIgnoreCase))
                    continue;

                var bounds = mesh.bounds;
                var c = new System.Numerics.Vector3[8];
                for (int i = 0; i < 8; i++)
                {
                    var at = t.WorldToVehicleSpace(filter.transform.TransformPoint(new Vector3(
                        (i & 1) != 0 ? bounds.max.x : bounds.min.x,
                        (i & 2) != 0 ? bounds.max.y : bounds.min.y,
                        (i & 4) != 0 ? bounds.max.z : bounds.min.z)));
                    c[i] = new(at.x, at.y, at.z);
                }

                var axX = c[1] - c[0];
                var axY = c[2] - c[0];
                var axZ = c[4] - c[0];
                float lx = axX.Length(), ly = axY.Length(), lz = axZ.Length();
                float maxL = MathF.Max(lx, MathF.Max(ly, lz));
                float minL = MathF.Min(lx, MathF.Min(ly, lz));
                float midL = lx + ly + lz - maxL - minL;
                if (maxL < 1e-4f) continue;

                // Skip thin whip antennas by aspect ratio (tall vertical whip < 35mm thick and > 0.5m tall)
                if (midL < 0.035f && maxL > 0.50f && maxL / MathF.Max(midL, 1e-4f) > 15f)
                    continue;

                var mid = (c[0] + c[7]) * 0.5f;
                bool namedBarrel = fName.Contains("barrel", StringComparison.OrdinalIgnoreCase)
                    || fName.Contains("muzzle", StringComparison.OrdinalIgnoreCase)
                    || fName.Contains("exhaust", StringComparison.OrdinalIgnoreCase)
                    || partName.Contains("cannon", StringComparison.OrdinalIgnoreCase)
                    || partName.Contains("gun", StringComparison.OrdinalIgnoreCase);
                bool roundRod = maxL > 0.45f && midL > 0.025f
                    && (midL / MathF.Max(minL, 1e-4f)) <= 1.28f
                    && (maxL / MathF.Max(midL, 1e-4f)) >= 5.0f;
                bool isBarrel = namedBarrel || roundRod;
                bool isWheel = fName.Contains("wheel", StringComparison.OrdinalIgnoreCase)
                    || fName.Contains("sprocket", StringComparison.OrdinalIgnoreCase)
                    || fName.Contains("idler", StringComparison.OrdinalIgnoreCase)
                    || fName.Contains("roller", StringComparison.OrdinalIgnoreCase);

                if (isBarrel)
                {
                    var majorAxis = lx >= ly && lx >= lz ? axX : (ly >= lz ? axY : axZ);
                    float radius = MathF.Max(0.015f, midL * 0.5f);
                    var dir = System.Numerics.Vector3.Normalize(majorAxis);
                    float halfSpan = MathF.Max(0.01f, maxL * 0.5f - radius);
                    capList.Add(new Cloth.Capsule(mid - dir * halfSpan, mid + dir * halfSpan, radius));
                    continue;
                }
                if (isWheel && maxL > 0.08f)
                {
                    var thinAxis = lx <= ly && lx <= lz ? axX : (ly <= lz ? axY : axZ);
                    float radius = MathF.Max(0.04f, maxL * 0.5f);
                    var dir = thinAxis.LengthSquared() > 1e-8f ? System.Numerics.Vector3.Normalize(thinAxis) : System.Numerics.Vector3.UnitX;
                    float halfThick = MathF.Max(0.01f, minL * 0.5f);
                    capList.Add(new Cloth.Capsule(mid - dir * halfThick, mid + dir * halfThick, radius));
                    continue;
                }

                foreach (int axis in new[] { 1, 2, 4 })
                    foreach (int side in new[] { 0, axis })
                    {
                        var (u, v) = axis == 1 ? (2, 4) : axis == 2 ? (1, 4) : (1, 2);
                        var q = new[] { side, side | u, side | u | v, side | v }.Select(i => c[i]).ToArray();
                        var normal = System.Numerics.Vector3.Cross(q[1] - q[0], q[2] - q[0]);
                        var outside = (q[0] + q[1] + q[2] + q[3]) / 4 - mid;
                        if (outside.LengthSquared() < 1e-12f) outside = side == 0 ? -normal : normal;
                        if (System.Numerics.Vector3.Dot(normal, outside) < 0) System.Array.Reverse(q);
                        triList.Add((q[0], q[1], q[2]));
                        triList.Add((q[0], q[2], q[3]));
                    }
            }
            if (triList.Count > 0) boxes[(int)part.VUID] = triList;
            if (capList.Count > 0) capsules[(int)part.VUID] = capList;
        }
        return (boxes, capsules);
    }

    /// Turret rings of every selected turret, whether its ring or its body was clicked.
    internal List<int> SelectedTurretRings()
    {
        var rings = new List<int>();
        var selection = core?.Editor?.SelectionReader;
        if (selection == null) return rings;
        var items = selection.Items;
        for (int i = 0; i < selection.Count; i++)
        {
            var component = items[i];
            var part = component?.VehicleObject;
            if (part == null) continue;
            if (part.GUID == Conversion.RingGuid) rings.Add((int)part.VUID);
            else if (component!.VehicleTransform?.Parent?.GetComponent<VehicleObject>() is { } parent && parent.GUID == Conversion.RingGuid)
                rings.Add((int)parent.VUID);
        }
        return rings.Distinct().ToList();
    }

    public void Update()
    {
        long budgetStart = FrameBudgetMonitor.Begin();
        try
        {
        // The per-frame features each on their own: one that fails (every frame) is logged once and stops no other.
        Ui.Guard("Tool preferences", ToolSettings.Tick);
        Ui.Guard("Black box fix", StopNaNs.Tick);
        Ui.Guard("UI scale", UiScale.Tick);
        if (!EditorModal.BlocksInput || QolMenu.IsOpen) Ui.Guard("QoL settings", QolMenu.Update);
        if (RadialWheelCustomizer.IsOpen) Ui.Guard("Wheel customizer", RadialWheelCustomizer.Update);
        Ui.Guard("Editor lookup", () =>
        {
            bool wasReady = ready;
            if (Time.unscaledTime >= nextLookup)
            {
                nextLookup = Time.unscaledTime + 0.5f;
                var previousCore = core?.Pointer ?? IntPtr.Zero;
                core = UnityEngine.Object.FindObjectOfType<VehicleDesignerCore>();
                if ((core?.Pointer ?? IntPtr.Zero) != previousCore) { filledRings.Clear(); liveShapesFailed = false; lastTurretTargetPtr = IntPtr.Zero; lastTurretUndo = -1; }
            }
            ready = core != null && core.HasEditor && core.editorState == VehicleDesignerCore.EditorState.Running;
            if (ready) vehicles.Saw(core!.Target?.Pointer ?? IntPtr.Zero);
            else if (wasReady) vehicles.Left();
            if (wasReady && !ready)
            {
                activeBooleanSwaps = null;
                activeClothSwaps = null;
                lastTurretTargetPtr = IntPtr.Zero;
                lastTurretUndo = -1;
                // Each on its own: one that couldn't run (1.8.6-1.8.7's Speed & acceleration on Sprocket 0.2.55.5) stopped
                // the rest, and QoL's panel sections were gone after the next visit.
                foreach (var (feature, leave) in new (string, Action)[] { ("Right-click menu", RightClickMenu.Close), ("Wheel customizer", RadialWheelCustomizer.Close), ("Mesh tools", MeshTools.LeftEditor),
                             ("Gear speeds", GearSpeeds.LeftEditor), ("Predictive build assist", BuildAssist.LeftEditor), ("Mesh selection", MeshSelection.LeftEditor),
                             ("QoL Workshop", WorkshopLibrary.LeftEditor), ("Tool search", CommandPalette.LeftEditor), ("Part patterns", PartPatterns.LeftEditor),
                             ("Own paint", PartPaint.LeftEditor), ("Paint studio", PartPaintStudio.LeftEditor), ("Transform orientation", TransformOrientation.LeftEditor), ("Bottom toolbar", ViewportToolbar.LeftEditor), ("Part highlight", PartHighlightToggle.LeftEditor), ("Tool drag assist", ToolDragAssist.LeftEditor), ("Bridge gizmo", BridgeGizmo.Cancel), ("Cloth session", ClothSession.LeftEditor), ("Boolean session", BooleanSession.LeftEditor), ("Scatter session", ScatterSession.LeftEditor), ("Knife / Bisect", KnifeBisectSession.LeftEditor), ("CAD generators", CadGeneratorSessions.LeftEditor), ("Pipe Studio", PipeGizmoSession.LeftEditor), ("Rivet Studio", RivetStudioSession.LeftEditor), ("Flush-mount", FlushMountSession.LeftEditor), ("Shrinkwrap", ShrinkwrapSession.LeftEditor), ("3D blueprints", ReferenceBlueprints.LeftEditor), ("OBJ menu", ObjTransfer.LeftEditor), ("Drawing Studio", DrawingStudio.LeftEditor), ("QoL panel", QolPanel.Close), ("Part visibility", IsolateView.LeftEditor), ("Mirror rivets", MirrorRivets.LeftEditor), ("Rivet assist", RivetAssist.LeftEditor), ("Turret preview", TurretPreview.LeftEditor) })
                    Ui.Guard(feature, leave);
            }
        });
        if (ready)
        {
            Ui.Guard("QoL Workshop", WorkshopLibrary.Update);
            Ui.Guard("Tool search", CommandPalette.Update);
            Ui.Guard("Part patterns", PartPatterns.Update);
        }
        if (!EditorModal.BlocksInput) Ui.Guard("OBJ menu", ObjTransfer.Update);
        if (ready && !busy && Updater.Pending is { } updated) { Updater.Pending = null; Say(updated, 12); }
        if (ready) Ui.Guard("Isolate view lifecycle", IsolateView.Tick);
        if (ready && !busy && !ObjTransfer.BlocksInput && !EditorModal.BlocksInput) Ui.Guard("Ctrl+J", JoinHotkey);
        if (ready && !busy && !ObjTransfer.BlocksInput && !EditorModal.BlocksInput && Time.unscaledTime >= nextTurretCheck)
        {
            nextTurretCheck = Time.unscaledTime + 0.5f;
            var targetPtr = core?.Target?.Pointer ?? IntPtr.Zero;
            int undo = VehicleUndoCount;
            bool inProgress = core?.Editor?.OperationInProgress == true;
            if (targetPtr != lastTurretTargetPtr || undo != lastTurretUndo || inProgress)
            {
                if (!inProgress)
                {
                    lastTurretTargetPtr = targetPtr;
                    lastTurretUndo = undo;
                }
                Ui.Guard("Turret mirror", FillMirroredTurrets);
                Ui.Guard("Turret mirror keep", KeepTurretsMirrored);
                Ui.Guard("Turret links", RepairTurretLinks);
            }
            Ui.Guard("Play crash guard", () => ZeroNormalGuard.Tick(core!));
            if (!busy) Ui.Guard("Design check", CheckOpenedDesign);
        }
        if (ready && !ObjTransfer.BlocksInput && !EditorModal.BlocksInput)
        {
            if (!busy && !PhotoShot.Capturing && !DrawingSheet.Capturing) Ui.Guard("Right-click menu", RightClickMenu.Update);
            if (!busy && !PhotoShot.Capturing && !DrawingSheet.Capturing) Ui.Guard("Status pills", StatusPills.Update);
            if (!PhotoShot.Capturing && !DrawingSheet.Capturing) Ui.Guard("Bottom toolbar", ViewportToolbar.Tick);
            if (!busy && !PhotoShot.Capturing && !DrawingSheet.Capturing) Ui.Guard("Boolean union seam", () => ShapeTools.TrySelectPendingUnionSeam(Hotkeys.Current));
            if (!busy && !PhotoShot.Capturing && !DrawingSheet.Capturing && !MeshTools.Typing() && Keybinds.Pressed("repeatLast")) Ui.Guard("Repeat last action", () => RightClickMenu.RepeatLast());
            if (!PhotoShot.Capturing && !DrawingSheet.Capturing) Ui.Guard("Slide", SlideAssist.Tick);
            Ui.Guard("Bridge gizmo", BridgeGizmo.Tick);
            Ui.Guard("Tool drag assist", ToolDragAssist.Tick);
            Ui.Guard("Cloth session", ClothSession.Tick);
            Ui.Guard("Boolean session", BooleanSession.Tick);
            Ui.Guard("Scatter session", ScatterSession.Tick);
            Ui.Guard("Knife / Bisect", KnifeBisectSession.Tick);
            Ui.Guard("CAD generators", CadGeneratorSessions.Tick);
            Ui.Guard("Pipe Studio", PipeGizmoSession.Tick);
            Ui.Guard("Rivet Studio", RivetStudioSession.Tick);
            Ui.Guard("Flush-mount", FlushMountSession.Tick);
            Ui.Guard("Shrinkwrap", ShrinkwrapSession.Tick);
            Ui.Guard("3D blueprints", ReferenceBlueprints.Tick);
            Ui.Guard("Paint studio", PartPaintStudio.Tick);
            Ui.Guard("Transform orientation HUD", TransformOrientation.TickHud);
            if (!busy && !PhotoShot.Capturing && !DrawingSheet.Capturing && !MeshTools.Typing() && Keybinds.Pressed("paintBrush"))
                Ui.Guard("Paint brush toggle", PartPaintStudio.Toggle);
            Ui.Guard("Turret preview", TurretPreview.Update);
            Ui.Guard("Proportional ring tag", MeshTools.UpdateProportionalRingTag);
            Ui.Guard("Rivet assist", RivetAssist.Tick);
            if (!ToolDragAssist.Active && !KnifeBisectSession.BlocksHotkeys && !CadGeneratorSessions.BlocksHotkeys && !PipeGizmoSession.BlocksHotkeys && !RivetStudioSession.BlocksHotkeys && !FlushMountSession.BlocksHotkeys && !ShrinkwrapSession.BlocksHotkeys && !ReferenceBlueprints.BlocksHotkeys)
            {
                Ui.Guard("Mesh tools keys", MeshTools.Keys);
                if (!MeshTools.Typing() && !PhotoShot.Capturing && !DrawingSheet.Capturing)
                {
                    if (Keybinds.Pressed("gizmoSpace"))
                    {
                        if (UnityEngine.InputSystem.Keyboard.current?.altKey.isPressed == true)
                            Ui.Guard("Cycle crease plate angle", TransformOrientation.CyclePlateCandidate);
                        else
                            Ui.Guard("Cycle gizmo orientation", TransformOrientation.CycleSpace);
                    }
                    if (Keybinds.PressedExact("knife") && Hotkeys.Current is { } knifeEd) Ui.Guard("Knife mode", () => KnifeBisectSession.StartKnife(knifeEd));
                }
            }
            Ui.Guard("Show only selected", IsolateView.Keys);
            Ui.Guard("Own paint", PartPaint.Tick);
            Ui.Guard("Part highlight", PartHighlightToggle.Tick);
            Ui.Guard("Hotkeys", Hotkeys.Keys);
            Ui.Guard("Part clipboard", PartClipboard.Update);
            Ui.Guard("Gear speeds", GearSpeeds.Update);
            Ui.Guard("Mesh selection", MeshSelection.Tick);
            Ui.Guard("Precision measurements", MeshTools.TickPrecision);
        }
        if (ready && !ObjTransfer.BlocksInput && (!EditorModal.BlocksInput || DrawingStudio.IsOpen) && !MeshTools.Typing()
            && Keybinds.Pressed("drawingStudio") && !Keybinds.Pressed("drawing"))
            Ui.Guard("Drawing Studio toggle", DrawingStudio.Toggle);
        if (ready) Ui.Guard("QoL panel", QolPanel.Update);
        Ui.Guard("Mouse over QoL boxes", ready ? InputShield.Update : InputShield.Release);
        // A photo being taken always runs on, to finish and put the settings and overlay back; only new ones wait for windows.
        if ((ready || PhotoShot.Capturing) && (PhotoShot.Capturing || !ObjTransfer.BlocksInput && !EditorModal.BlocksInput)) Ui.Guard("Photo", PhotoShot.Update);
        if ((ready || DrawingStudio.IsOpen) && (!EditorModal.BlocksInput || DrawingStudio.IsOpen)) Ui.Guard("Drawing Studio", DrawingStudio.Update);
        if (ready && !ObjTransfer.BlocksInput && !EditorModal.BlocksInput) Ui.Guard("Drawing sheet", DrawingSheet.Update);
        // Design edits: a failure ends the edit (so the editor isn't left busy) and says why.
        try
        {
            if (pending != null && pending.IsCompleted)
            {
                var task = pending; pending = null; busy = false;
                if (ready) vehicles.Saw(core!.Target?.Pointer ?? IntPtr.Zero); // the reload's own vehicle, before the load counts as over
                vehicles.Loaded();
                if (requestSession != vehicles.Now)
                {
                    // Another vehicle was opened while this loaded: it gets neither this edit's Restore nor its follow-up.
                    recoveryJson = null; afterEdit = null;
                    Say("Another vehicle was opened while the QoL edit loaded, so it has no Restore. Its backup is in SprocketQoLBackups.", 10);
                    Plugin.ModLog.LogWarning($"QOL_EDIT {editName}: another vehicle was opened while it loaded");
                }
                else if (task.IsFaulted || task.IsCanceled)
                {
                    Say(RecoveryBelongsHere ? "The game could not load the result. Your design from before is backed up; use Restore."
                        : "The game could not load the result. Load original.blueprint from SprocketQoLBackups to recover your previous design.", 10);
                    Plugin.ModLog.LogError(task.Exception?.ToString() ?? "Vehicle load cancelled");
                    afterEdit = null;
                }
                else
                {
                    // Our own reload creates a new Target. Another vehicle loaded
                    // by the user must never inherit this Restore button by VUID.
                    recoveryTarget = core?.Target?.Pointer ?? IntPtr.Zero;
                    recoverySession = vehicles.Now;
                    Say(restoring ? "Design restored." : doneMessage, 8);
                    Plugin.ModLog.LogInfo(restoring ? "QOL_RESTORE_OK" : $"QOL_EDIT_OK: {editName}");
                    if (restoring) afterEdit = null; else AfterEdit();
                    if (core?.Target != null && recoveryDir != null)
                        File.WriteAllText(Path.Combine(recoveryDir, "loaded-result.blueprint"), Snapshot());
                    if (restoring) LastEditedPart = -1;
                }
            }
            if (queued != null)
            {
                var action = queued; queued = null;
                action();
            }
        }
        catch (Exception ex)
        {
            busy = false; waits = 0; afterEdit = null;
            Say("Could not complete: " + ex.Message, 10);
            // The plans refuse with a plain Exception and a reason for the player: not a crash, so no stack in the log.
            if (ex.GetType() == typeof(Exception)) Plugin.ModLog.LogWarning("Could not complete: " + ex.Message);
            else Plugin.ModLog.LogError(ex);
        }
        }
        finally
        {
            FrameBudgetMonitor.End(budgetStart, Time.frameCount);
        }
    }

    internal string Snapshot()
    {
        if (core == null || !core.HasEditor || core.Target == null) throw new Exception("Open a vehicle in the editor first.");
        serializer ??= new VehicleBlueprintSerializer();
        return serializer.SerializeToJSON(serializer.ToBlueprint(core.Target.Cast<IVehicleGateway>()), true);
    }

    /// The click also reaches the game's editor; if that started an operation, wait (~2 s at 60 fps) for it to finish.
    private bool EditorIdle(System.Action retry)
    {
        if (!ready || core == null) throw new Exception("Open a vehicle in the editor first.");
        if (requestSession != vehicles.Now) throw new Exception("another vehicle was opened before the edit could run; nothing was changed.");
        if (PhotoShot.Capturing || DrawingSheet.Capturing) { queued = retry; return false; }
        if (!core.DesignIOPossible || (core.Editor != null && core.Editor.OperationInProgress))
        {
            if (waits++ == 0) Plugin.ModLog.LogInfo($"WAIT editor busy: io={core.DesignIOPossible}, op={core.Editor?.OperationInProgress}");
            if (waits > 120) { waits = 0; throw new Exception("The editor stayed busy. Click empty space to deselect, then try again."); }
            queued = retry;
            return false;
        }
        waits = 0;
        return true;
    }

    private void Backup(string original, string edited)
    {
        string dir = Path.Combine(Paths.BepInExRootPath, "SprocketQoLBackups", DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + System.Guid.NewGuid().ToString("N")[..8]);
        recoveryDir = dir;
        WriteBackupFiles(dir, original, edited, editName);
    }

    private static void WriteBackupFiles(string dir, string original, string edited, string opName)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "original.blueprint"), original);
        File.WriteAllText(Path.Combine(dir, "edited.blueprint"), edited);
        File.WriteAllText(Path.Combine(dir, "README.txt"), $"{opName}. original.blueprint is the whole design before the edit, including unsaved changes; edited.blueprint is the result. Copy either into your faction's Blueprints\\Vehicles folder to load it. No saved blueprint was overwritten.");
        string vehicleName = WorkshopStorage.TryReadBlueprintNameFast(original);
        WorkshopStorage.WriteBackupNote(dir, vehicleName, opName, pinned: false);
        PruneBackups();
    }

    /// An edited design with no Horizontal corner left on a face the game gives a zero normal (MeshPlans.ZeroNormal):
    /// an edit that cuts a small face out of a Horizontal plate would otherwise crash the game on Play.
    private static string Guarded(string json)
    {
        var design = Conversion.Parse(json);
        int corners = MeshPlans.HorizontalOnZeroNormal(design, fix: true);
        int links = Conversion.RepairTurretLinks(design);
        if (corners == 0 && links == 0) return json;
        if (corners > 0) Plugin.ModLog.LogInfo($"QOL_GUARD {corners} Horizontal corner(s) on faces too small for a normal set to straight in (they would crash Play)");
        if (links > 0) Plugin.ModLog.LogInfo($"QOL_GUARD {links} turret ring link(s) to another turret's body or motor put back on the ring's own (they would crash Play)");
        return design.ToJsonString();
    }

    private (int Session, IntPtr Target) designChecked = (-1, IntPtr.Zero);
    private (int Session, IntPtr Target) designSeen = (-1, IntPtr.Zero);
    private float designOpenedAt;

    /// Each design opened in the editor: deferred 1.0 s after opening so 800-part tanks enter the Designer
    /// with zero first-frame hitch, then logs QOL_DESIGN and repairs any Play crash risks.
    private void CheckOpenedDesign()
    {
        if (core?.Editor == null || core.Editor.OperationInProgress || !core.DesignIOPossible || core.Target == null) return;
        var key = (vehicles.Now, core.Target.Pointer);
        if (key == designChecked) return;
        if (key != designSeen)
        {
            designSeen = key;
            designOpenedAt = Time.unscaledTime;
            return;
        }
        if (Time.unscaledTime - designOpenedAt < 1.0f) return;
        designChecked = key;
        var health = Conversion.Health(Snapshot());
        Plugin.ModLog.LogInfo($"QOL_DESIGN opened {health.Summary}");
        if (health.Fixable == 0) return;
        RequestEdit("Fixing crash risks", $"Fixed what would crash Play: {health.Fixes}. Restore undoes it.",
            json => new EditResult(json, LastEditedPart, "design checked on opening")); // Guarded does the repair
    }

    /// Right before Play builds the vehicle (PlayReport): the design's state, flushed to the log file, so a crash in the
    /// game's own code (PhysX, which writes nothing) still leaves the last thing that happened.
    internal void ReportForPlay()
    {
        if (core?.Target == null) return;
        var health = Conversion.Health(Snapshot());
        string warn = health.Fixable > 0 || health.NonFinite > 0 ? " -- this is likely to crash" : "";
        Plugin.ModLog.LogInfo($"QOL_PLAY building {health.Summary}{warn}");
    }

    private (int Session, int Undo) turretLinksChecked = (-1, -1);

    /// A turret copied with Alt (TurretCopy) or loaded from a design saved that way: a ring whose motor sits on another
    /// turret while one of its own is there. The game links the copy to the original's motor and body, and Play crashes;
    /// a design edit that changes nothing lets Guarded put the links right. Once per change to the design.
    private void RepairTurretLinks()
    {
        if (core?.Editor == null || core.Editor.OperationInProgress) return;
        var now = (vehicles.Now, core.Editor.ops?.UndoCount ?? -1);
        if (now == turretLinksChecked) return;
        turretLinksChecked = now;
        Sprocket.Vehicles.VehicleObject? NearestRing(Sprocket.Vehicles.VehicleTransform? t)
        {
            for (t = t?.Parent; t != null; t = t.Parent) if (t.VehicleObject is { } o && o.GUID == Conversion.RingGuid) return o;
            return null;
        }
        bool HasOwnMotor(Sprocket.Vehicles.VehicleObject ring) => AllParts().Any(p => p.GUID == Conversion.MotorGuid
            && NearestRing(p.GetComponent<VehicleTransform>())?.Pointer == ring.Pointer);
        foreach (var part in AllParts())
        {
            if (part.GUID != Conversion.RingGuid || part.GetComponent<Sprocket.Vehicles.Turrets.TurretRing>() is not { } ring || ring.motor is not { } motor || motor == null) continue;
            if (NearestRing(motor.VehicleTransform) is not { } owner || owner.Pointer == part.Pointer || !HasOwnMotor(part)) continue;
            // Only when the saved design really repairs: a link the repair can't place would otherwise reload again and again.
            if (Conversion.RepairTurretLinks(Conversion.Parse(Snapshot())) == 0) return;
            Plugin.ModLog.LogInfo($"Turret links: ring {(int)part.VUID} drives with ring {(int)owner.VUID}'s motor though it has its own; repairing");
            RequestEdit("Repairing turret links", "The copied turret got its own motor and body (it shared the original's, which crashes Play). Restore undoes it.",
                json => new EditResult(json, (int)part.VUID, "turret links checked")); // Guarded does the repair
            return;
        }
    }

    private void SetRecovery(string original, int focus)
    {
        recoveryJson = original;
        recoveryTarget = core?.Target?.Pointer ?? IntPtr.Zero;
        recoverySession = vehicles.Now;
        LastEditedPart = focus;
    }

    /// Only the newest backups are kept (setting "Backups kept"; 0 keeps all): each is a whole design or two, and they
    /// add up. Only the mod's own backup folders (named by time and a code) are ever taken away.
    private static void PruneBackups()
    {
        int keep = Plugin.BackupsKept?.Value ?? 50;
        if (keep <= 0) return;
        try
        {
            WorkshopStorage.Prune(keep);
        }
        catch (Exception ex) { Plugin.ModLog.LogWarning($"Backups: couldn't tidy the old ones: {ex.Message}"); }
    }

    private void RunEdit()
    {
        if (!EditorIdle(RunEdit)) return;
        string original = Snapshot();
        var result = edit!(original);
        result = result with { Json = Guarded(result.Json) };
        var nativeBlueprint = serializer!.DeserializeJSON(result.Json);
        Backup(original, result.Json);
        SetRecovery(original, result.FocusPart);
        restoring = false;
        Plugin.ModLog.LogInfo($"QOL_EDIT {editName}: {result.Log}; backup={recoveryDir}");
        IsolateView.Show();
        vehicles.Loading();
        pending = core!.Load(nativeBlueprint, Il2CppSystem.Threading.CancellationToken.None);
    }

    private void RunLiveEdit()
    {
        if (!EditorIdle(RunLiveEdit)) return;
        string original = Snapshot();
        var plan = liveEdit!(original);
        plan = plan with { DesignJson = Guarded(plan.DesignJson) };
        BackupAsync(original, plan.DesignJson);
        Plugin.ModLog.LogInfo($"QOL_EDIT {editName}: {plan.Summary}; in place={plan.Live}; backup={recoveryDir}");
        if (plan.Live)
        {
            bool capCloth = captureNextClothSwaps;
            captureNextClothSwaps = false;
            try { ApplyInPlace(plan, original, skipShareTrial: true, captureClothSwaps: capCloth); busy = false; AfterEdit(); return; }
            catch (Exception ex) { Plugin.ModLog.LogWarning($"QOL_LIVE couldn't apply in place, reloading the design instead: {ex}"); }
        }
        captureNextClothSwaps = false;
        SetRecovery(original, plan.Focus);
        restoring = false;
        IsolateView.Show();
        vehicles.Loading();
        pending = core!.Load(serializer!.DeserializeJSON(plan.DesignJson), Il2CppSystem.Threading.CancellationToken.None);
    }

    sealed class MeshSwap
    {
        public readonly int Vuid;
        public readonly PlateStructure Structure;
        public readonly PlateStructureMesh Mesh;
        public readonly PlateStructureMeshBlueprint Old;
        public PlateStructureMeshBlueprint New;
        public MeshSwap(int vuid, PlateStructure structure, PlateStructureMesh mesh, PlateStructureMeshBlueprint oldBp, PlateStructureMeshBlueprint newBp) =>
            (Vuid, Structure, Mesh, Old, New) = (vuid, structure, mesh, oldBp, newBp);
    }

    private List<MeshSwap>? activeBooleanSwaps;
    private List<MeshSwap>? activeClothSwaps;
    private int activeClothSwapsSession = -1;
    private bool captureNextClothSwaps;

    internal int VehicleUndoCount => core?.Editor?.ops?.UndoCount ?? -1;
    internal bool OperationInProgress => core?.Editor?.OperationInProgress ?? false;

    /// Queues a native Ctrl+Z undo on the vehicle-level OperationController (runs safely on Sprocket's Update pump;
    /// never calls ExecuteUndo synchronously on vehicle Destroy/Select ops, which can deadlock Unity/IL2CPP).
    internal bool RequestVehicleUndo()
    {
        var ops = core?.Editor?.ops;
        if (ops == null || ops.UndoCount <= 0) return false;
        activeBooleanSwaps = null;
        activeClothSwaps = null;
        return ops.Undo();
    }

    internal sealed record ReplicaPlacement(int SourceVuid, int ParentVuid, Vector3 LocalPos, Quaternion LocalRot);

    internal sealed class ReplicaPool
    {
        public readonly List<VehicleObject> Copies = new();
        public readonly List<ReplicaPlacement> CurrentPlacements = new();
        public int UndoCountAfter = -1;
    }

    /// Creates a batch of duplicated add-on/structural parts with custom parent-local transforms inside ONE undoable
    /// VehicleOp group (< 20 ms, full Ctrl+Z / Ctrl+Y). Redo always re-applies `pool.CurrentPlacements` so subsequent
    /// live tweaks via `UpdateReplicaPoolTransforms` survive Undo/Redo cleanly.
    internal ReplicaPool? CreateReplicaPoolInPlace(
        string opName,
        string doneMsg,
        IReadOnlyList<ReplicaPlacement> placements,
        out string? error)
    {
        error = null;
        if (!ready || busy || core?.Editor?.operations is not { } ops)
        {
            error = "Editor is busy or not ready.";
            return null;
        }
        if (placements == null || placements.Count == 0)
        {
            error = "No placements requested.";
            return null;
        }
        try
        {
            var byId = new Dictionary<int, VehicleObject>();
            foreach (var o in AllParts()) byId[(int)o.VUID] = o;
            foreach (var p in placements)
            {
                if (!byId.ContainsKey(p.SourceVuid)) { error = $"Source part {p.SourceVuid} not found."; return null; }
                if (p.ParentVuid >= 0 && !byId.ContainsKey(p.ParentVuid)) { error = $"Parent part {p.ParentVuid} not found."; return null; }
            }

            int group = ops.GetNewGroupID();
            var pool = new ReplicaPool();
            foreach (var p in placements)
            {
                var src = byId[p.SourceVuid];
                var refs = new Il2CppReferenceArray<ISoftVehicleObject>(new[] { src.GetReference() });
                var dup = ops.Duplicate(refs, DuplicateOptions.Copy, group);
                var copy = dup.GetDupe(src);
                if (copy == null) { error = $"Failed to duplicate part {p.SourceVuid}."; return null; }
                if (p.ParentVuid >= 0 && byId.TryGetValue(p.ParentVuid, out var parentObj))
                {
                    var curParent = copy.GetComponent<VehicleTransform>()?.Parent?.VehicleObject;
                    if (curParent == null || curParent.Pointer != parentObj.Pointer)
                        ops.SetParent(parentObj.GetReference(), new Il2CppReferenceArray<ISoftVehicleObject>(new[] { copy.GetReference() }), group);
                }
                pool.Copies.Add(copy);
                pool.CurrentPlacements.Add(p);
            }

            void ApplyPoolTransforms()
            {
                for (int i = 0; i < pool.Copies.Count && i < pool.CurrentPlacements.Count; i++)
                {
                    var copy = pool.Copies[i];
                    if (copy == null) continue;
                    var vt = copy.GetComponent<VehicleTransform>();
                    if (vt == null) continue;
                    var pl = pool.CurrentPlacements[i];
                    vt.SetLocalPositionAndRotation(pl.LocalPos, pl.LocalRot);
                }
            }

            bool executed = false;
            var callbacks = new VehicleOperationCallbacks
            {
                Execute = Keep(DelegateSupport.ConvertDelegate<Il2CppSystem.Func<IVehicleOperatorContext, VehicleOPExecutionResult>>(
                    new Func<IVehicleOperatorContext, VehicleOPExecutionResult>(_ =>
                    {
                        try
                        {
                            ApplyPoolTransforms();
                            executed = true;
                            if (!string.IsNullOrEmpty(doneMsg)) Say(doneMsg + " Ctrl+Z undoes it.", 6);
                            return VehicleOPExecutionResult.Executed;
                        }
                        catch (Exception ex) { Plugin.ModLog.LogError($"{opName}: {ex}"); return VehicleOPExecutionResult.Cancelled; }
                    }))!),
                Revert = Keep(DelegateSupport.ConvertDelegate<Il2CppSystem.Action<IVehicleOperatorContext>>(
                    new Action<IVehicleOperatorContext>(_ => { }))!),
            };
            var flags = Sprocket.VehicleDesigner.Operations.VehicleOp.InternalOpToVehicleOpFlags(global::Operations.Operation.DefaultFlags)
                        | VehicleOperationFlags.Undo | VehicleOperationFlags.Redo | VehicleOperationFlags.Register;
            KeptFor(ops.CreateOp(opName, ref callbacks, flags, group, VehicleOpExecutionMode.Synchronous));
            if (!executed) { error = "Replica placement did not execute."; return null; }

            pool.UndoCountAfter = VehicleUndoCount;
            LastEditedPart = -1;
            return pool;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Plugin.ModLog.LogWarning($"CreateReplicaPoolInPlace({opName}) failed: {ex.Message}");
            return null;
        }
    }

    /// < 0.3 ms live transform update on an existing ReplicaPool (zero Undo/Duplicate churn).
    internal bool UpdateReplicaPoolTransforms(ReplicaPool pool, IReadOnlyList<ReplicaPlacement> placements)
    {
        if (!ready || pool == null || placements == null || pool.Copies.Count != placements.Count) return false;
        try
        {
            for (int i = 0; i < pool.Copies.Count; i++)
            {
                var copy = pool.Copies[i];
                if (copy == null) return false;
                var vt = copy.GetComponent<VehicleTransform>();
                if (vt == null) return false;
                var pl = placements[i];
                pool.CurrentPlacements[i] = pl;
                vt.SetLocalPositionAndRotation(pl.LocalPos, pl.LocalRot);
            }
            return true;
        }
        catch (Exception ex)
        {
            Plugin.ModLog.LogWarning($"UpdateReplicaPoolTransforms failed: {ex.Message}");
            return false;
        }
    }

    /// Returns true if the active vehicle currently has at least one add-on (`AddonGuid`) with a valid `PlateStructure`
    /// that can serve as a duplication template for `CreateCustomAddonInPlace`.
    internal bool HasTemplateAddon()
    {
        if (!ready || core == null) return false;
        foreach (var o in AllParts())
        {
            if (o == null || o.GUID != Conversion.AddonGuid) continue;
            if (Each(o.Components).Select(c => c?.TryCast<PlateStructure>()).Any(s => s?.Mesh != null))
                return true;
        }
        return false;
    }

    private PlateStructureMeshBlueprint? BuildSingleMeshBlueprint(
        IReadOnlyList<System.Numerics.Vector3> localVerts,
        IReadOnlyList<int[]> faces,
        int thicknessMm,
        float smoothAngle,
        IReadOnlyCollection<(int A, int B)>? hardEdges)
    {
        const int stubMeshId = 999991;
        var vertsList = localVerts as List<System.Numerics.Vector3> ?? localVerts.ToList();
        var facesList = faces as List<int[]> ?? faces.ToList();
        var meshData = AddonEdits.MeshData(vertsList, facesList, Math.Clamp(thicknessMm, 1, 500), Math.Clamp(smoothAngle, 0f, 180f), hardEdges);

        // Cache the live vehicle's exact top-level header fields (v, header.gameVersion, etc.) once per session
        // so Sprocket's VehicleBlueprintSerializer always accepts our minimal 1-mesh stub with zero version errors.
        if (cachedStubHeaderJson == null || cachedStubHeaderSession != vehicles.Now)
        {
            var liveDoc = Conversion.Parse(Snapshot());
            var headerStub = new System.Text.Json.Nodes.JsonObject();
            foreach (var kv in liveDoc)
            {
                if (kv.Key is "objects" or "blueprints" or "meshes") continue;
                headerStub[kv.Key] = kv.Value != null ? System.Text.Json.Nodes.JsonNode.Parse(kv.Value.ToJsonString()) : null;
            }
            headerStub["objects"] = new System.Text.Json.Nodes.JsonArray();
            headerStub["blueprints"] = new System.Text.Json.Nodes.JsonArray();
            headerStub["meshes"] = new System.Text.Json.Nodes.JsonArray();
            cachedStubHeaderJson = headerStub.ToJsonString();
            cachedStubHeaderSession = vehicles.Now;
        }

        var stubDoc = Conversion.Parse(cachedStubHeaderJson);
        stubDoc["meshes"] = new System.Text.Json.Nodes.JsonArray(
            new System.Text.Json.Nodes.JsonObject
            {
                ["vuid"] = stubMeshId,
                ["type"] = "plateStructureMesh",
                ["meshData"] = meshData,
            });

        serializer ??= new VehicleBlueprintSerializer();
        var found = Meshes(stubDoc.ToJsonString());
        found.TryGetValue(stubMeshId, out var meshBp);
        return meshBp;
    }

    /// Creates a brand-new procedural add-on structure (`AddonGuid`) attached to `parentPartVuid` at identity local
    /// transform (`Vector3.zero`, `Quaternion.identity`) inside ONE undoable VehicleOp group (`Ctrl+Z` / `Ctrl+Y`).
    /// Used by non-destructive CAD generators (`Pipe Studio 2.0`, `Shell / Spaced Plate`, `3D RHA Weld Bead`).
    internal bool CreateCustomAddonInPlace(
        string opName,
        string doneMsg,
        int parentPartVuid,
        IReadOnlyList<System.Numerics.Vector3> localVerts,
        IReadOnlyList<int[]> faces,
        int thicknessMm,
        float smoothAngle,
        out int createdVuid,
        out string? error,
        IReadOnlyCollection<(int A, int B)>? hardEdges = null)
    {
        createdVuid = -1;
        error = null;
        if (!ready || busy || core == null || core.Editor?.operations is not { } ops)
        {
            error = "Editor is busy or not ready.";
            return false;
        }
        if (localVerts == null || localVerts.Count < 3 || faces == null || faces.Count == 0)
        {
            error = "Generated mesh has no valid vertices or faces.";
            return false;
        }
        if (faces.Any(f => f == null || f.Length is < 3 or > 4 || f.Distinct().Count() != f.Length
                        || f.Any(i => i < 0 || i >= localVerts.Count)))
        {
            error = "Generated mesh contains invalid face corners (only 3 or 4 corners allowed).";
            return false;
        }

        try
        {
            PlateStructure? StructOf(VehicleObject o) =>
                Each(o.Components).Select(c => c?.TryCast<PlateStructure>()).FirstOrDefault(s => s?.Mesh != null);

            var byId = new Dictionary<int, VehicleObject>();
            VehicleObject? templateAddon = null;
            VehicleObject? fallbackAddon = null;
            foreach (var o in AllParts())
            {
                byId[(int)o.VUID] = o;
                if (o.GUID != Conversion.AddonGuid || StructOf(o) == null) continue;
                fallbackAddon ??= o;
                if (templateAddon == null)
                {
                    var vt = o.GetComponent<VehicleTransform>();
                    // Prefer an unmirrored, non-flipped standalone add-on so the clone inherits clean flags.
                    if (vt != null && vt.Mirror == null && !StructOf(o)!.Mirrored)
                        templateAddon = o;
                }
            }
            templateAddon ??= fallbackAddon;
            if (templateAddon == null)
            {
                error = "Place at least one add-on on the vehicle first (or switch Output to In This Mesh).";
                return false;
            }
            if (parentPartVuid >= 0 && !byId.ContainsKey(parentPartVuid))
            {
                error = $"Parent part {parentPartVuid} was not found in the vehicle.";
                return false;
            }

            // Build a tiny minimal 1-mesh blueprint stub (~2 KB) and deserialize its PlateStructureMeshBlueprint.
            var meshBp = BuildSingleMeshBlueprint(localVerts, faces, thicknessMm, smoothAngle, hardEdges);
            if (meshBp == null)
            {
                error = "Could not deserialize generated mesh blueprint.";
                return false;
            }

            int group = ops.GetNewGroupID();
            var srcRef = new Il2CppReferenceArray<ISoftVehicleObject>(new[] { templateAddon.GetReference() });
            var dup = ops.Duplicate(srcRef, DuplicateOptions.Copy, group);
            var copy = dup.GetDupe(templateAddon);
            if (copy == null)
            {
                error = "Game failed to duplicate template add-on.";
                return false;
            }

            // Strip any child parts that came along with the template add-on.
            var copyTransform = copy.GetComponent<VehicleTransform>();
            if (copyTransform != null)
            {
                var extra = Each(copyTransform.Children)
                    .Select(t => t?.VehicleObject)
                    .Where(o => o != null)
                    .Select(o => o!.GetReference())
                    .ToArray();
                if (extra.Length > 0)
                    ops.Destroy(new Il2CppReferenceArray<ISoftVehicleObject>(extra), group);
            }

            // Reparent onto `parentPartVuid` inside the same undo group.
            if (parentPartVuid >= 0 && byId.TryGetValue(parentPartVuid, out var parentObj))
            {
                var curParent = copyTransform?.Parent?.VehicleObject;
                if (curParent == null || curParent.Pointer != parentObj.Pointer)
                    ops.SetParent(parentObj.GetReference(), new Il2CppReferenceArray<ISoftVehicleObject>(new[] { copy.GetReference() }), group);
            }

            var targetBp = meshBp;
            PlateStructureMesh? ownMesh = null;
            bool executed = false;
            var callbacks = new VehicleOperationCallbacks
            {
                Execute = Keep(DelegateSupport.ConvertDelegate<Il2CppSystem.Func<IVehicleOperatorContext, VehicleOPExecutionResult>>(
                    new Func<IVehicleOperatorContext, VehicleOPExecutionResult>(_ =>
                    {
                        try
                        {
                            var vt = copy.GetComponent<VehicleTransform>();
                            if (vt != null)
                                vt.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
                            copy.transform.localScale = Vector3.one;
                            var structure = StructOf(copy);
                            if (structure == null) return VehicleOPExecutionResult.Cancelled;
                            structure.Mesh = ownMesh ??= core.Target.Cast<IVehicleGateway>().Meshes.New<PlateStructureMesh>();
                            structure.Mesh.LoadBlueprint(targetBp);
                            structure.RequestMeshRefresh();
                            executed = true;
                            if (!string.IsNullOrEmpty(doneMsg)) Say(doneMsg + " Ctrl+Z undoes it.", 6);
                            return VehicleOPExecutionResult.Executed;
                        }
                        catch (Exception ex)
                        {
                            Plugin.ModLog.LogError($"{opName}: {ex}");
                            return VehicleOPExecutionResult.Cancelled;
                        }
                    }))!),
                Revert = Keep(DelegateSupport.ConvertDelegate<Il2CppSystem.Action<IVehicleOperatorContext>>(
                    new Action<IVehicleOperatorContext>(_ => { }))!),
            };
            var flags = Sprocket.VehicleDesigner.Operations.VehicleOp.InternalOpToVehicleOpFlags(global::Operations.Operation.DefaultFlags)
                        | VehicleOperationFlags.Undo | VehicleOperationFlags.Redo | VehicleOperationFlags.Register;
            KeptFor(ops.CreateOp(opName, ref callbacks, flags, group, VehicleOpExecutionMode.Synchronous));
            if (!executed)
            {
                error = "In-place add-on creation did not execute.";
                return false;
            }

            createdVuid = (int)copy.VUID;
            LastEditedPart = -1;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Plugin.ModLog.LogWarning($"CreateCustomAddonInPlace({opName}) failed: {ex.Message}");
            return false;
        }
    }

    /// Replaces the live mesh of an existing procedural add-on (`addonVuid`) in place (< 3 ms) inside ONE undoable
    /// synchronous `VehicleOp` (`Ctrl+Z` cleanly restores the previous mesh). Used when re-editing a Pipe Studio add-on.
    internal bool UpdateCustomAddonMeshFast(
        int addonVuid,
        string opName,
        string doneMsg,
        IReadOnlyList<System.Numerics.Vector3> localVerts,
        IReadOnlyList<int[]> faces,
        int thicknessMm,
        float smoothAngle,
        out string? error,
        IReadOnlyCollection<(int A, int B)>? hardEdges = null)
    {
        error = null;
        if (!ready || busy || core == null || core.Editor?.operations is not { } ops)
        {
            error = "Editor is busy or not ready.";
            return false;
        }
        if (localVerts == null || localVerts.Count < 3 || faces == null || faces.Count == 0)
        {
            error = "Generated mesh has no valid vertices or faces.";
            return false;
        }
        if (faces.Any(f => f == null || f.Length is < 3 or > 4 || f.Distinct().Count() != f.Length
                        || f.Any(i => i < 0 || i >= localVerts.Count)))
        {
            error = "Generated mesh contains invalid face corners (only 3 or 4 corners allowed).";
            return false;
        }

        try
        {
            VehicleObject? targetPart = null;
            foreach (var o in AllParts())
            {
                if (o != null && (int)o.VUID == addonVuid) { targetPart = o; break; }
            }
            if (targetPart == null)
            {
                error = $"Add-on part {addonVuid} was not found in the vehicle.";
                return false;
            }
            var structure = Each(targetPart.Components).Select(c => c?.TryCast<PlateStructure>()).FirstOrDefault(s => s?.Mesh != null);
            if (structure?.Mesh == null)
            {
                error = $"Add-on part {addonVuid} has no plate structure mesh.";
                return false;
            }

            string original = Snapshot();
            int oldMeshId = AddonEdits.MeshIdOf(original, addonVuid);
            var beforeMap = MeshesFor(original, new[] { oldMeshId });
            if (!beforeMap.TryGetValue(oldMeshId, out var oldBp) || oldBp == null)
            {
                error = "Could not capture previous mesh blueprint for undo.";
                return false;
            }

            var newBp = BuildSingleMeshBlueprint(localVerts, faces, thicknessMm, smoothAngle, hardEdges);
            if (newBp == null)
            {
                error = "Could not deserialize updated mesh blueprint.";
                return false;
            }

            var liveMesh = structure.Mesh;
            bool executed = false;
            int group = ops.GetNewGroupID();
            var callbacks = new VehicleOperationCallbacks
            {
                Execute = Keep(DelegateSupport.ConvertDelegate<Il2CppSystem.Func<IVehicleOperatorContext, VehicleOPExecutionResult>>(
                    new Func<IVehicleOperatorContext, VehicleOPExecutionResult>(_ =>
                    {
                        try
                        {
                            liveMesh.LoadBlueprint(newBp);
                            structure.RequestMeshRefresh();
                            executed = true;
                            if (!string.IsNullOrEmpty(doneMsg)) Say(doneMsg + " Ctrl+Z undoes it.", 6);
                            return VehicleOPExecutionResult.Executed;
                        }
                        catch (Exception ex)
                        {
                            Plugin.ModLog.LogError($"{opName}: {ex}");
                            return VehicleOPExecutionResult.Cancelled;
                        }
                    }))!),
                Revert = Keep(DelegateSupport.ConvertDelegate<Il2CppSystem.Action<IVehicleOperatorContext>>(
                    new Action<IVehicleOperatorContext>(_ =>
                    {
                        try
                        {
                            liveMesh.LoadBlueprint(oldBp);
                            structure.RequestMeshRefresh();
                        }
                        catch (Exception ex) { Plugin.ModLog.LogError($"{opName} undo: {ex}"); }
                    }))!),
            };
            var flags = Sprocket.VehicleDesigner.Operations.VehicleOp.InternalOpToVehicleOpFlags(global::Operations.Operation.DefaultFlags)
                        | VehicleOperationFlags.Undo | VehicleOperationFlags.Redo | VehicleOperationFlags.Register;
            KeptFor(ops.CreateOp(opName, ref callbacks, flags, group, VehicleOpExecutionMode.Synchronous));
            if (!executed)
            {
                error = "In-place mesh update did not execute.";
                return false;
            }

            LastEditedPart = -1;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Plugin.ModLog.LogWarning($"UpdateCustomAddonMeshFast({opName}) failed: {ex.Message}");
            return false;
        }
    }

    /// 1-click undoable whole-mesh topology sanitizer (< 5 ms): runs `BooleanMeshCleaner.SanitizeMeshJson` on the
    /// active `PlateStructureEditor`'s mesh, swaps the live `PlateStructureMesh` via `LoadBlueprint` inside ONE
    /// `Undoable("Heal mesh", ...)` step, clears stale `EditMesh` selection flags, and refreshes `InspectMesh`.
    internal bool HealStructureMeshInPlace(PlateStructureEditor structEditor, out BooleanMeshCleaner.CleanStats stats, out string? error)
    {
        stats = new BooleanMeshCleaner.CleanStats(0, 0, 0, 0, 0, 0, 0, 0);
        error = null;
        if (!ready || busy || core == null || structEditor?.Component?.VehicleObject is not { } part)
        {
            error = "Editor is busy or no structure is selected.";
            return false;
        }
        var structure = structEditor.Component;
        if (structure?.Mesh == null)
        {
            error = "Selected part has no plate structure mesh.";
            return false;
        }
        int partVuid = (int)part.VUID;
        try
        {
            string original = Snapshot();
            var doc = Conversion.Parse(original);
            int meshId = AddonEdits.MeshIdOf(original, partVuid);
            var meshData = AddonEdits.MeshOf(doc["meshes"]!.AsArray(), meshId);
            if (meshData == null)
            {
                error = $"Mesh {meshId} not found in snapshot.";
                return false;
            }

            var beforeMap = MeshesFor(original, new[] { meshId });
            if (!beforeMap.TryGetValue(meshId, out var oldBp))
            {
                error = "Could not read original mesh blueprint.";
                return false;
            }

            stats = BooleanMeshCleaner.SanitizeMeshJson(meshData, activeVertices: null, collapseShortSlivers: true);
            if (!stats.AnyChanges)
            {
                Say("Mesh is already clean (0 duplicates, 0 zero-area faces).", 4);
                return true;
            }

            string stubAfter = AddonEdits.BuildMinimalMeshStubJson(doc, new[] { meshId });
            var afterMap = Meshes(stubAfter);
            if (!afterMap.TryGetValue(meshId, out var newBp))
            {
                error = "Could not deserialize healed mesh blueprint.";
                return false;
            }

            void ClearSelectionSafe()
            {
                try
                {
                    if (structure.Mesh?.EditMesh is { } em)
                    {
                        for (int i = 0; i < em.vertices.Count; i++) em.vertices[i]?.DisableFlag(Sprocket.PlateMesh.ElementFlags.Selected);
                        for (int i = 0; i < em.edges.Count; i++) em.edges[i]?.DisableFlag(Sprocket.PlateMesh.ElementFlags.Selected);
                        for (int i = 0; i < em.faces.Count; i++) em.faces[i]?.DisableFlag(Sprocket.PlateMesh.ElementFlags.Selected);
                    }
                    structEditor.meshEditor?.SelectFlush();
                }
                catch { }
            }

            var liveMesh = structure.Mesh;
            bool ok = Undoable("Heal mesh",
                apply: () =>
                {
                    ClearSelectionSafe();
                    liveMesh.LoadBlueprint(newBp);
                    structure.RequestMeshRefresh();
                    MeshTools.InspectMesh(structEditor);
                },
                undo: () =>
                {
                    ClearSelectionSafe();
                    liveMesh.LoadBlueprint(oldBp);
                    structure.RequestMeshRefresh();
                    MeshTools.InspectMesh(structEditor);
                });

            if (!ok)
            {
                error = "Could not register Heal mesh undo step.";
                return false;
            }

            Say($"Healed mesh: {stats.WeldedVertices} welded, {stats.RibbonsZipped} ribbons zipped, {stats.SliversCollapsed + stats.DegenerateFacesRemoved} slivers/degen removed, {stats.QuadsRotatedOrSplit} quads fixed, {stats.QuadsPaired} quads paired. Ctrl+Z undoes.", 7);
            Plugin.ModLog.LogInfo($"QOL_HEAL part={partVuid} stats={stats}");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Plugin.ModLog.LogWarning($"HealStructureMeshInPlace failed: {ex.Message}");
            return false;
        }
    }

    /// In-place Pivot / Origin shift (< 15 ms, full Ctrl+Z / Ctrl+Y): runs `AddonEdits.PlanOrigin`, swaps the shifted
    /// mesh blueprint and updates local transforms of the part (and its mirror twin & direct children) in ONE VehicleOp.
    /// Falls back cleanly to `RequestEdit` if the mesh is shared by unrelated parts or cannot be applied in place.
    internal bool ApplyOriginInPlace(int partVuid, AddonEdits.OriginMode mode, IReadOnlyCollection<int>? selectedPoints, out string? error)
    {
        error = null;
        if (!ready || busy || core?.Editor?.operations is not { } ops)
        {
            error = "Editor is busy or not ready.";
            return false;
        }
        try
        {
            string original = Snapshot();
            var originPlan = AddonEdits.PlanOrigin(original, partVuid, mode, selectedPoints);
            string summary = originPlan.Summary;
            string plannedJson = Guarded(originPlan.DesignJson);

            var beforeObjs = Conversion.Objects(Conversion.Parse(original));
            var afterObjs = Conversion.Objects(Conversion.Parse(plannedJson));
            var byId = new Dictionary<int, VehicleObject>();
            foreach (var o in AllParts()) byId[(int)o.VUID] = o;

            // Identify parts whose mesh or local transform changed.
            var movedParts = new List<(VehicleObject Obj, Vector3 OldPos, Quaternion OldRot, Vector3 NewPos, Quaternion NewRot)>();
            var meshChanges = new List<MeshSwap>();
            var changedMeshIds = new HashSet<int>();
            var oldMeshIds = new Dictionary<int, int>();

            foreach (var (v, afterObj) in afterObjs)
            {
                if (!beforeObjs.TryGetValue(v, out var beforeObj) || !byId.TryGetValue(v, out var liveObj)) continue;
                var oldM = Conversion.Local(beforeObj["transform"]!);
                var newM = Conversion.Local(afterObj["transform"]!);
                if (!Conversion.Near(oldM, newM))
                {
                    var vt = liveObj.GetComponent<VehicleTransform>();
                    if (vt == null) throw new Exception($"part {v} has no transform");
                    static Vector3 ReadPos(System.Text.Json.Nodes.JsonNode t)
                    {
                        var p = t["pos"]!.AsArray();
                        return new Vector3(p[0]!.GetValue<float>(), p[1]!.GetValue<float>(), p[2]!.GetValue<float>());
                    }
                    static Quaternion ReadRot(System.Text.Json.Nodes.JsonNode t)
                    {
                        var r = t["rot"]!.AsArray();
                        return Quaternion.Euler(r[0]!.GetValue<float>(), r[1]!.GetValue<float>(), r[2]!.GetValue<float>());
                    }
                    movedParts.Add((liveObj, vt.LocalPosition, vt.LocalRotation, ReadPos(afterObj["transform"]!), ReadRot(afterObj["transform"]!)));
                }
            }

            // Collect affected mesh owner(s): the part and its mirror twin if present.
            var meshOwners = new List<int> { partVuid };
            if (beforeObjs.TryGetValue(partVuid, out var po) && po["transform"]?["mirrorVuid"]?.GetValue<int>() is int twinV && beforeObjs.ContainsKey(twinV) && twinV != partVuid)
                meshOwners.Add(twinV);

            foreach (int v in meshOwners)
            {
                int oldId = AddonEdits.MeshIdOf(original, v);
                int newId = AddonEdits.MeshIdOf(plannedJson, v);
                oldMeshIds[v] = oldId;
                changedMeshIds.Add(oldId);
                changedMeshIds.Add(newId);
            }

            var beforeMeshes = MeshesFor(original, changedMeshIds);
            var afterMeshes = MeshesFor(plannedJson, changedMeshIds);

            foreach (int v in meshOwners)
            {
                if (!byId.TryGetValue(v, out var obj)) throw new Exception($"part {v} isn't in the vehicle");
                var structure = Each(obj.Components).Select(c => c?.TryCast<PlateStructure>()).FirstOrDefault(s => s?.Mesh != null)
                    ?? throw new Exception($"part {v} has no plate structure");
                int oldId = oldMeshIds[v];
                int newId = AddonEdits.MeshIdOf(plannedJson, v);
                meshChanges.Add(new MeshSwap(v, structure, structure.Mesh,
                    beforeMeshes.TryGetValue(oldId, out var oldBp) ? oldBp : throw new Exception($"mesh {oldId} missing before origin shift"),
                    afterMeshes.TryGetValue(newId, out var newBp) ? newBp : throw new Exception($"mesh {newId} missing after origin shift")));
            }

            // Verify no unrelated saved part shares the live mesh pointer.
            var changedPtrs = meshChanges.Select(c => c.Mesh.Pointer).ToHashSet();
            var ownerSet = meshOwners.ToHashSet();
            foreach (var (v, obj) in byId)
                if (beforeObjs.ContainsKey(v) && !ownerSet.Contains(v)
                    && Each(obj.Components).Any(c => c?.TryCast<PlateStructure>() is { Mesh: { } m } && changedPtrs.Contains(m.Pointer)))
                    throw new Exception($"part {v} shares the live mesh");

            BackupAsync(original, plannedJson);
            int group = ops.GetNewGroupID();
            bool executed = false;
            var callbacks = new VehicleOperationCallbacks
            {
                Execute = Keep(DelegateSupport.ConvertDelegate<Il2CppSystem.Func<IVehicleOperatorContext, VehicleOPExecutionResult>>(
                    new Func<IVehicleOperatorContext, VehicleOPExecutionResult>(_ =>
                    {
                        try
                        {
                            if (!Swap(meshChanges, true, "Set origin")) return VehicleOPExecutionResult.Cancelled;
                            foreach (var mp in movedParts) mp.Obj.GetComponent<VehicleTransform>()?.SetLocalPositionAndRotation(mp.NewPos, mp.NewRot);
                            executed = true;
                            Say($"Origin set ({summary}). Ctrl+Z undoes it.", 6);
                            return VehicleOPExecutionResult.Executed;
                        }
                        catch (Exception ex) { Plugin.ModLog.LogError($"Set origin: {ex}"); return VehicleOPExecutionResult.Cancelled; }
                    }))!),
                Revert = Keep(DelegateSupport.ConvertDelegate<Il2CppSystem.Action<IVehicleOperatorContext>>(
                    new Action<IVehicleOperatorContext>(_ =>
                    {
                        try
                        {
                            Swap(meshChanges, false, "Set origin");
                            foreach (var mp in movedParts) mp.Obj.GetComponent<VehicleTransform>()?.SetLocalPositionAndRotation(mp.OldPos, mp.OldRot);
                        }
                        catch (Exception ex) { Plugin.ModLog.LogError($"Set origin undo: {ex}"); }
                    }))!),
            };
            var flags = Sprocket.VehicleDesigner.Operations.VehicleOp.InternalOpToVehicleOpFlags(global::Operations.Operation.DefaultFlags)
                        | VehicleOperationFlags.Undo | VehicleOperationFlags.Redo | VehicleOperationFlags.Register;
            KeptFor(ops.CreateOp("Set origin", ref callbacks, flags, group, VehicleOpExecutionMode.Synchronous));
            if (!executed) throw new Exception("in-place origin shift did not execute");
            LastEditedPart = -1;
            return true;
        }
        catch (Exception ex)
        {
            Plugin.ModLog.LogWarning($"ApplyOriginInPlace fallback to reload: {ex.Message}");
            RequestEdit("Setting origin", "Origin updated. Restore undoes it.", json =>
            {
                var p = AddonEdits.PlanOrigin(json, partVuid, mode, selectedPoints);
                return new EditResult(p.DesignJson, partVuid, p.Summary);
            });
            return true;
        }
    }

    /// Writes the session backup asynchronously on a background thread so large blueprints never stall the main thread.
    private void BackupAsync(string original, string edited)
    {
        string name = editName;
        string dir = Path.Combine(Paths.BepInExRootPath, "SprocketQoLBackups", DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + System.Guid.NewGuid().ToString("N")[..8]);
        recoveryDir = dir;
        System.Threading.Tasks.Task.Run(() =>
        {
            try { WriteBackupFiles(dir, original, edited, name); }
            catch (Exception ex) { Plugin.ModLog.LogWarning($"Async backup failed: {ex.Message}"); }
        });
    }

    /// Applies a BooleanResult in-place (or via cutter duplication for Slice) as ONE VehicleOp group.
    /// Accepts `workPreJson` (pruned ~50 KB sub-blueprint for instant in-place execution) and optional `fullPreJson`
    /// (used for async background backup and rare full-reload fallback).
    internal bool ApplyBooleanSessionStep(
        AddonEdits.BooleanResult result,
        string workPreJson,
        string opName,
        string doneMsg,
        bool writeBackup,
        bool skipShareTrial,
        out string? error,
        string? fullPreJson = null,
        System.Func<AddonEdits.BooleanResult>? fullFallbackPlanner = null)
    {
        error = null;
        if (!ready || busy || core == null || core.Editor?.operations == null)
        {
            error = "Editor is busy or not ready.";
            return false;
        }
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var plan = result.Plan with { DesignJson = Guarded(result.Plan.DesignJson) };
            long tGuard = sw.ElapsedMilliseconds;
            editName = opName;
            doneMessage = doneMsg;
            if (writeBackup) BackupAsync(fullPreJson ?? workPreJson, plan.DesignJson);

            if (result.SliceInfo is { } sliceInfo)
            {
                if (TrySliceInPlace(sliceInfo, plan, workPreJson, opName, doneMsg, out string? sliceWhy))
                {
                    Plugin.ModLog.LogInfo($"QOL_BOOL {opName}: {plan.Summary}; sliceInPlace=True ({sw.ElapsedMilliseconds} ms, guard={tGuard} ms)");
                    return true;
                }
                Plugin.ModLog.LogInfo($"QOL_BOOL Slice not in place ({sliceWhy}); falling back to design reload");
                var fullRes = fullFallbackPlanner != null ? fullFallbackPlanner() : result;
                var fullPlan = fullRes.Plan with { DesignJson = Guarded(fullRes.Plan.DesignJson) };
                SetRecovery(fullPreJson ?? workPreJson, fullPlan.Focus);
                restoring = false;
                IsolateView.Show();
                vehicles.Loading();
                pending = core.Load(serializer!.DeserializeJSON(fullPlan.DesignJson), Il2CppSystem.Threading.CancellationToken.None);
                return false;
            }

            if (plan.Live)
            {
                ApplyInPlace(plan, workPreJson, skipShareTrial, captureBooleanSwaps: true);
                Plugin.ModLog.LogInfo($"QOL_BOOL {opName}: {plan.Summary}; live=True ({sw.ElapsedMilliseconds} ms, guard={tGuard} ms)");
                return true;
            }

            var reloadRes = fullFallbackPlanner != null ? fullFallbackPlanner() : result;
            var reloadPlan = reloadRes.Plan with { DesignJson = Guarded(reloadRes.Plan.DesignJson) };
            SetRecovery(fullPreJson ?? workPreJson, reloadPlan.Focus);
            restoring = false;
            IsolateView.Show();
            vehicles.Loading();
            pending = core.Load(serializer!.DeserializeJSON(reloadPlan.DesignJson), Il2CppSystem.Threading.CancellationToken.None);
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Plugin.ModLog.LogWarning($"QOL_BOOL {opName} failed: {ex.Message}");
            return false;
        }
    }

    /// Universal in-place Slice (works on Hulls, Turrets, AND Add-ons!) by duplicating the AddonGuid cutter
    /// to carry the sliced-out inside mesh while swapping the target to the outside mesh in ONE VehicleOp group.
    private bool TrySliceInPlace(
        AddonEdits.SliceInPlaceInfo info,
        AddonEdits.EditPlan plan,
        string original,
        string name,
        string done,
        out string? reason)
    {
        reason = null;
        var byId = new Dictionary<int, VehicleObject>();
        foreach (var o in Each(core!.Target.Cast<IVehicleGateway>().ObjectReader.Items)) if (o != null) byId[(int)o.VUID] = o;
        PlateStructure? StructOf(VehicleObject o) => Each(o.Components).Select(c => c?.TryCast<PlateStructure>()).FirstOrDefault(s => s?.Mesh != null);

        var targetObjs = info.TargetOwners.Where(byId.ContainsKey).Select(v => byId[v]).ToList();
        var cutterObjs = info.CutterOwners.Where(byId.ContainsKey).Select(v => byId[v]).ToList();
        if (targetObjs.Count == 0 || cutterObjs.Count == 0) { reason = "target or cutter part missing"; return false; }
        if (cutterObjs.Any(o => o.GUID != Conversion.AddonGuid)) { reason = "cutter is not an add-on"; return false; }

        int oldTargetId = AddonEdits.MeshIdOf(original, info.TargetVuid);
        var before = MeshesFor(original, new[] { oldTargetId });
        var after = MeshesFor(plan.DesignJson, new[] { info.OutsideMeshId, info.InsideMeshId });
        if (!after.TryGetValue(info.OutsideMeshId, out var outBp) || !after.TryGetValue(info.InsideMeshId, out var inBp))
        { reason = "outside or inside mesh blueprint missing"; return false; }

        if (!before.TryGetValue(oldTargetId, out var oldTargetBp)) { reason = "original target mesh missing"; return false; }

        var targetStructs = targetObjs.Select(StructOf).ToList();
        if (targetStructs.Any(s => s == null)) { reason = "target has no plate structure"; return false; }

        // Ensure target mesh is not shared by any unrelated saved part.
        var saved = Conversion.Objects(Conversion.Parse(original)).Keys.ToHashSet();
        var targetMeshPtrs = targetStructs.Select(s => s!.Mesh.Pointer).ToHashSet();
        var targetSet = info.TargetOwners.ToHashSet();
        foreach (var (v, o) in byId)
            if (saved.Contains(v) && !targetSet.Contains(v) && Each(o.Components).Any(c => c?.TryCast<PlateStructure>() is { Mesh: { } m } && targetMeshPtrs.Contains(m.Pointer)))
            { reason = $"part {v} shares the target mesh"; return false; }

        var ops = core.Editor.operations;
        int group = ops.GetNewGroupID();
        var cutterRefs = new Il2CppReferenceArray<ISoftVehicleObject>(cutterObjs.Select(o => o.GetReference()).ToArray());
        var dup = ops.Duplicate(cutterRefs, DuplicateOptions.Copy, group);
        var insideCopies = cutterObjs.Select(c => dup.GetDupe(c)).ToList();
        if (insideCopies.Any(c => c == null)) { reason = "failed to duplicate cutter for inside half"; return false; }

        // Remove any child parts that came along with the duplicated cutter.
        var extra = insideCopies.SelectMany(c => Each(c!.GetComponent<VehicleTransform>().Children))
            .Select(t => t?.VehicleObject).Where(o => o != null).Select(o => o!.GetReference()).ToArray();
        if (extra.Length > 0) ops.Destroy(new Il2CppReferenceArray<ISoftVehicleObject>(extra), group);

        // Align the duplicated inside half to the target's parent & local transform.
        for (int i = 0; i < insideCopies.Count && i < targetObjs.Count; i++)
        {
            var srcT = targetObjs[i].GetComponent<VehicleTransform>();
            var dstObj = insideCopies[i]!;
            if (srcT?.Parent?.VehicleObject is { } parentObj)
                ops.SetParent(parentObj.GetReference(), new Il2CppReferenceArray<ISoftVehicleObject>(new[] { dstObj.GetReference() }), group);
        }

        bool executed = false;
        var callbacks = new VehicleOperationCallbacks
        {
            Execute = Keep(DelegateSupport.ConvertDelegate<Il2CppSystem.Func<IVehicleOperatorContext, VehicleOPExecutionResult>>(
                new Func<IVehicleOperatorContext, VehicleOPExecutionResult>(_ =>
                {
                    try
                    {
                        foreach (var s in targetStructs) { s!.Mesh.LoadBlueprint(outBp); s.RequestMeshRefresh(); }
                        PlateStructureMesh? sharedInside = null;
                        for (int i = 0; i < insideCopies.Count; i++)
                        {
                            var dstObj = insideCopies[i]!;
                            var srcObj = targetObjs[Math.Min(i, targetObjs.Count - 1)];
                            var srcT = srcObj.GetComponent<VehicleTransform>();
                            var dstT = dstObj.GetComponent<VehicleTransform>();
                            if (srcT != null && dstT != null)
                                dstT.SetLocalPositionAndRotation(srcT.LocalPosition, srcT.LocalRotation);
                            var s = StructOf(dstObj);
                            if (s != null)
                            {
                                s.Mesh = sharedInside ??= core.Target.Cast<IVehicleGateway>().Meshes.New<PlateStructureMesh>();
                                s.Mesh.LoadBlueprint(inBp);
                                s.RequestMeshRefresh();
                            }
                        }
                        executed = true;
                        Say(done + " Ctrl+Z undoes it.", 8);
                        return VehicleOPExecutionResult.Executed;
                    }
                    catch (Exception ex) { Plugin.ModLog.LogError($"{name}: {ex}"); return VehicleOPExecutionResult.Cancelled; }
                }))!),
            Revert = Keep(DelegateSupport.ConvertDelegate<Il2CppSystem.Action<IVehicleOperatorContext>>(
                new Action<IVehicleOperatorContext>(_ =>
                {
                    try { foreach (var s in targetStructs) { s!.Mesh.LoadBlueprint(oldTargetBp); s.RequestMeshRefresh(); } }
                    catch (Exception ex) { Plugin.ModLog.LogError($"{name} undo: {ex}"); }
                }))!),
        };
        var flags = Sprocket.VehicleDesigner.Operations.VehicleOp.InternalOpToVehicleOpFlags(global::Operations.Operation.DefaultFlags)
                    | VehicleOperationFlags.Undo | VehicleOperationFlags.Redo | VehicleOperationFlags.Register;
        KeptFor(ops.CreateOp(name, ref callbacks, flags, group, VehicleOpExecutionMode.Synchronous));
        if (!executed) { reason = "slice swap did not execute"; return false; }

        if (info.RemoveCutter)
            ops.Destroy(cutterRefs, group);
        try { ops.Select(targetStructs[0]!, Sprocket.Vehicles.Selection.SelectionMode.Set, group); }
        catch { }

        activeBooleanSwaps = null;
        LastEditedPart = -1;
        return true;
    }

    /// < 2 ms fast path for Union/CastWeld seam parameter adjustments: deserializes ONLY the single rebuilt
    /// target mesh stub (~15 KB instead of the whole vehicle), swaps it in-place, and updates MeshSwap.New.
    internal bool UpdateBooleanSeamMeshFast(int targetVuid, int targetMeshId, string rebuiltMeshOrDesignJson)
    {
        if (!ready || core == null || activeBooleanSwaps == null || activeBooleanSwaps.Count == 0) return false;
        try
        {
            var meshes = MeshesFor(rebuiltMeshOrDesignJson, new[] { targetMeshId });
            if (!meshes.TryGetValue(targetMeshId, out var newBp)) return false;
            bool matched = false;
            foreach (var swap in activeBooleanSwaps)
            {
                if (swap.Vuid != targetVuid && activeBooleanSwaps.Count > 1 && swap.Mesh.Pointer != activeBooleanSwaps[0].Mesh.Pointer) continue;
                swap.New = newBp;
                swap.Mesh.LoadBlueprint(newBp);
                swap.Structure.RequestMeshRefresh();
                matched = true;
            }
            return matched;
        }
        catch (Exception ex)
        {
            Plugin.ModLog.LogWarning($"QOL_BOOL fast seam update failed: {ex.Message}");
            return false;
        }
    }

    /// < 3 ms fast path for live post-drape Cloth / Camo Net popup adjustments: deserializes ONLY the single
    /// rebuilt target mesh stub (~15 KB), swaps it in-place, and updates MeshSwap.New inside the SAME Ctrl+Z step.
    internal bool UpdateClothMeshFast(int targetVuid, int targetMeshId, string stubJson)
    {
        if (!ready || core == null || activeClothSwaps == null || activeClothSwaps.Count == 0
            || activeClothSwapsSession != vehicles.Now)
            return false;
        try
        {
            var meshes = MeshesFor(stubJson, new[] { targetMeshId });
            if (!meshes.TryGetValue(targetMeshId, out var newBp)) return false;
            bool matched = false;
            foreach (var swap in activeClothSwaps)
            {
                if (swap.Vuid != targetVuid && activeClothSwaps.Count > 1 && swap.Mesh.Pointer != activeClothSwaps[0].Mesh.Pointer) continue;
                swap.New = newBp;
                swap.Mesh.LoadBlueprint(newBp);
                swap.Structure.RequestMeshRefresh();
                matched = true;
            }
            return matched;
        }
        catch (Exception ex)
        {
            Plugin.ModLog.LogWarning($"QOL_CLOTH fast mesh update failed: {ex.Message}");
            return false;
        }
    }

    /// Swaps the parts' meshes as one of the game's own undoable operations, grouped with moving attached parts and
    /// removing parts, so Ctrl+Z and Ctrl+Y work on it like on any other edit. The meshes come from the game reading
    /// the design before and after the edit (the same reader a reload uses). Everything is checked before anything changes.
    /// A change as one of the game's own undoable steps: `apply` runs now (and again on Ctrl+Y), `undo` on Ctrl+Z.
    /// False (nothing done) when there's no editor to hold the step.
    internal bool Undoable(string name, System.Action apply, System.Action undo)
    {
        var ops = core?.Editor?.operations;
        if (ops == null) return false;
        bool done = false;
        var callbacks = new VehicleOperationCallbacks
        {
            Execute = Keep(DelegateSupport.ConvertDelegate<Il2CppSystem.Func<IVehicleOperatorContext, VehicleOPExecutionResult>>(
                new Func<IVehicleOperatorContext, VehicleOPExecutionResult>(_ =>
                {
                    try { apply(); done = true; return VehicleOPExecutionResult.Executed; }
                    catch (Exception ex) { Plugin.ModLog.LogError($"{name}: {ex}"); return VehicleOPExecutionResult.Cancelled; }
                }))!),
            Revert = Keep(DelegateSupport.ConvertDelegate<Il2CppSystem.Action<IVehicleOperatorContext>>(
                new Action<IVehicleOperatorContext>(_ =>
                {
                    try { undo(); } catch (Exception ex) { Plugin.ModLog.LogError($"{name} undo: {ex}"); }
                }))!),
        };
        var flags = Sprocket.VehicleDesigner.Operations.VehicleOp.InternalOpToVehicleOpFlags(global::Operations.Operation.DefaultFlags)
                    | VehicleOperationFlags.Undo | VehicleOperationFlags.Redo | VehicleOperationFlags.Register;
        KeptFor(ops.CreateOp(name, ref callbacks, flags, ops.GetNewGroupID(), VehicleOpExecutionMode.Synchronous));
        return done;
    }

    private void ApplyInPlace(AddonEdits.EditPlan plan, string original, bool skipShareTrial = false, bool captureBooleanSwaps = false, bool captureClothSwaps = false)
    {
        var byId = new Dictionary<int, VehicleObject>();
        foreach (var o in Each(core!.Target.Cast<IVehicleGateway>().ObjectReader.Items)) if (o != null) byId[(int)o.VUID] = o;
        var oldIds = plan.MeshIds.Keys.Select(v => AddonEdits.MeshIdOf(original, v)).Distinct().ToList();
        var newIds = plan.MeshIds.Values.Distinct().ToList();
        var before = MeshesFor(original, oldIds);
        var after = MeshesFor(plan.DesignJson, newIds);
        var changes = new List<MeshSwap>();
        foreach (var (vuid, meshId) in plan.MeshIds)
        {
            if (!byId.TryGetValue(vuid, out var obj)) throw new Exception($"part {vuid} isn't in the vehicle");
            var structure = Each(obj.Components).Select(c => c?.TryCast<PlateStructure>()).FirstOrDefault(s => s != null) ?? throw new Exception($"part {vuid} has no plate structure");
            var mesh = structure.Mesh ?? throw new Exception($"part {vuid} has no mesh");
            if (plan.OldFaces.TryGetValue(vuid, out int expected) && mesh.FaceCount != expected)
                throw new Exception($"part {vuid}'s live mesh has {mesh.FaceCount} faces, the saved design {expected}");
            // The part's shape before: its own mesh number in the original (a shared palette mesh gets a new number when edited).
            int oldId = AddonEdits.MeshIdOf(original, vuid);
            changes.Add(new MeshSwap(vuid, structure, mesh,
                before.TryGetValue(oldId, out var old) ? old : throw new Exception($"mesh {oldId} missing before the edit"),
                after.TryGetValue(meshId, out var @new) ? @new : throw new Exception($"mesh {meshId} missing after the edit")));
        }
        VehicleObject Part(int v) => byId.TryGetValue(v, out var o) ? o : throw new Exception($"part {v} isn't in the vehicle");
        CheckOnlyTargetsChange(changes, plan, original, byId, skipSnapshotTrial: skipShareTrial);
        var remove = plan.Remove.Select(v => Part(v).GetReference()).ToArray();
        var moves = plan.Reparent.GroupBy(r => r.Parent).Select(g => (Parent: Part(g.Key), Children: g.Select(r => Part(r.Child)).ToList())).ToList();

        var ops = core.Editor.operations;
        int group = ops.GetNewGroupID();
        string name = editName, done = doneMessage;
        bool executed = false;
        var removedPaint = PartPaint.SlotsOf(plan.Remove); // removed parts leave the own paint lists, and come back with Ctrl+Z
        var callbacks = new VehicleOperationCallbacks
        {
            Execute = Keep(DelegateSupport.ConvertDelegate<Il2CppSystem.Func<IVehicleOperatorContext, VehicleOPExecutionResult>>(
                new Func<IVehicleOperatorContext, VehicleOPExecutionResult>(_ =>
                {
                    executed = Swap(changes, true, name);
                    if (executed) { PartPaint.Put(removedPaint.ToDictionary(kv => kv.Key, _ => 0)); Say(done + " Ctrl+Z undoes it.", 8); }
                    return executed ? VehicleOPExecutionResult.Executed : VehicleOPExecutionResult.Cancelled;
                }))!),
            Revert = Keep(DelegateSupport.ConvertDelegate<Il2CppSystem.Action<IVehicleOperatorContext>>(
                new Action<IVehicleOperatorContext>(_ => { Swap(changes, false, name); PartPaint.Put(removedPaint); }))!),
        };
        // The game's usual flags plus undo/redo: with Register alone the step is kept in the history but Ctrl+Z skips it.
        var flags = Sprocket.VehicleDesigner.Operations.VehicleOp.InternalOpToVehicleOpFlags(global::Operations.Operation.DefaultFlags)
                    | VehicleOperationFlags.Undo | VehicleOperationFlags.Redo | VehicleOperationFlags.Register;
        var op = KeptFor(ops.CreateOp(name, ref callbacks, flags, group, VehicleOpExecutionMode.Synchronous));
        Plugin.ModLog.LogInfo($"QOL_LIVE {name}: operation created, ran now={executed}, flags={op?.Flags}");
        if (!executed) throw new Exception("the in-place change didn't go through"); // the caller reloads the design instead
        // Parts on a merged add-on move onto the one it merged into (before that add-on goes, or they'd go with it).
        foreach (var (parent, children) in moves)
        {
            var where = children.Select(c => c.transform.position).ToList();
            ops.SetParent(parent.GetReference(), new Il2CppReferenceArray<ISoftVehicleObject>(children.Select(c => c.GetReference()).ToArray()), group);
            float drift = children.Select((c, i) => (c.transform.position - where[i]).magnitude).DefaultIfEmpty(0).Max();
            Plugin.ModLog.LogInfo($"QOL_LIVE moved {children.Count} parts onto part {(int)parent.VUID}, largest shift {drift * 1000:0.#} mm");
        }
        if (remove.Length > 0)
        {
            ops.Destroy(new Il2CppReferenceArray<ISoftVehicleObject>(remove), group);
            if (byId.TryGetValue(plan.Focus, out var focusObj)
                && Each(focusObj.Components).Select(c => c?.TryCast<PlateStructure>()).FirstOrDefault(s => s != null) is { } focusStructure)
            {
                try { ops.Select(focusStructure, Sprocket.Vehicles.Selection.SelectionMode.Set, group); }
                catch (Exception ex) { Plugin.ModLog.LogWarning($"QOL_LIVE {name}: couldn't select focus part {plan.Focus}: {ex.Message}"); }
            }
        }
        activeBooleanSwaps = captureBooleanSwaps ? changes : null;
        if (captureClothSwaps) { activeClothSwaps = changes; activeClothSwapsSession = vehicles.Now; }
        else activeClothSwaps = null;
        LastEditedPart = -1; // Ctrl+Z replaces the Restore button for in-place edits
    }

    /// The plate meshes of a design, by mesh id, as the game reads them from the blueprint.
    private Dictionary<int, PlateStructureMeshBlueprint> Meshes(string designJson)
    {
        var found = new Dictionary<int, PlateStructureMeshBlueprint>();
        var blueprint = serializer!.DeserializeJSON(designJson).TryCast<Sprocket.Vehicles.Serialization.VehicleBlueprint>() ?? throw new Exception("the design didn't read back");
        foreach (var m in blueprint.Meshes)
            if (m?.Mesh?.TryCast<PlateStructureMeshBlueprint>() is { } mesh) found[m.MeshID] = mesh;
        return found;
    }

    /// Fast single/subset mesh deserializer: extracts ONLY `wantedMeshIds` into a tiny ~15 KB stub JSON so
    /// Sprocket's serializer doesn't re-deserialize all 800 parts & 60+ untouched meshes. Falls back to full `Meshes`.
    private Dictionary<int, PlateStructureMeshBlueprint> MeshesFor(string designJson, IEnumerable<int> wantedMeshIds)
    {
        var want = new HashSet<int>(wantedMeshIds);
        if (want.Count == 0) return new Dictionary<int, PlateStructureMeshBlueprint>();
        try
        {
            var doc = Conversion.Parse(designJson);
            string stub = AddonEdits.BuildMinimalMeshStubJson(doc, want);
            var found = Meshes(stub);
            if (want.All(found.ContainsKey)) return found;
        }
        catch (Exception ex)
        {
            Plugin.ModLog.LogWarning($"QOL_PERF MeshesFor stub fallback: {ex.Message}");
        }
        return Meshes(designJson);
    }

    /// A changed part's live shape may only be shared with other changed parts (its mirror twin): otherwise swapping it
    /// would change that part too. Checked on the live objects (<0.1 ms), and optionally by a full-vehicle trial swap.
    private void CheckOnlyTargetsChange(List<MeshSwap> changes, AddonEdits.EditPlan plan, string original, Dictionary<int, VehicleObject> byId, bool skipSnapshotTrial = false)
    {
        var owners = new Dictionary<IntPtr, List<int>>();
        foreach (var (vuid, obj) in byId)
            foreach (var s in Each(obj.Components).Select(c => c?.TryCast<PlateStructure>()).Where(s => s?.Mesh != null))
                (owners.TryGetValue(s!.Mesh.Pointer, out var list) ? list : owners[s.Mesh.Pointer] = new()).Add(vuid);
        // A part the game shows twice has its image as a part of its own, not saved in the design: that one follows.
        var saved = Conversion.Objects(Conversion.Parse(original)).Keys.ToHashSet();
        var sharers = changes.SelectMany(c => owners[c.Mesh.Pointer]).Where(v => !plan.MeshIds.ContainsKey(v)).Distinct().ToList();
        if (sharers.Any(saved.Contains)) throw new Exception("a changed part shares its live shape with another part");
        if (sharers.Count > 0) Plugin.ModLog.LogInfo($"QOL_LIVE the game's mirror images {string.Join(", ", sharers)} share the changed shape and follow it");
        if (skipSnapshotTrial) return;

        // Any trouble here throws: the caller then loads the planned design, which replaces whatever the trial left.
        if (!Swap(changes, true, "trial of " + editName)) throw new Exception("trial: the new shapes didn't go in");
        string trial;
        try { trial = Snapshot(); }
        finally
        {
            if (!Swap(changes, false, "trial of " + editName)) throw new Exception("trial: the old shapes didn't go back");
        }
        // Every other part exactly as it was; changed ones where the plan puts their faces (the game may tidy corner
        // settings as it loads a shape, the same as a reload would).
        var was = AddonEdits.ShapeKeys(original);
        var now = AddonEdits.ShapeKeys(trial);
        var nowFaces = AddonEdits.ShapeKeys(trial, full: false);
        var want = AddonEdits.ShapeKeys(plan.DesignJson, full: false);
        var back = AddonEdits.ShapeKeys(Snapshot());
        foreach (var (vuid, shape) in was)
        {
            bool changed = plan.MeshIds.ContainsKey(vuid);
            if (changed ? nowFaces.GetValueOrDefault(vuid) != want.GetValueOrDefault(vuid) : now.GetValueOrDefault(vuid) != shape)
                throw new Exception($"trial: part {vuid} {(changed ? "didn't take the planned shape" : "changed, though the edit isn't for it")}");
            if (back.GetValueOrDefault(vuid) != shape) throw new Exception($"trial: part {vuid} didn't go back exactly");
        }
    }

    static bool Swap(List<MeshSwap> changes, bool forward, string name)
    {
        try
        {
            foreach (var c in changes) { c.Mesh.LoadBlueprint(forward ? c.New : c.Old); c.Structure.RequestMeshRefresh(); }
            Plugin.ModLog.LogInfo($"QOL_LIVE {(forward ? "applied" : "undone")}: {name} ({string.Join(", ", changes.Select(c => c.Mesh.FaceCount + " faces"))})");
            return true;
        }
        catch (Exception ex)
        {
            Plugin.ModLog.LogError($"QOL_LIVE {(forward ? "apply" : "undo")} failed, putting the meshes back: {ex}");
            foreach (var c in changes) try { c.Mesh.LoadBlueprint(forward ? c.Old : c.New); c.Structure.RequestMeshRefresh(); } catch { }
            return false;
        }
    }

    static T Keep<T>(T value) where T : class { keeping.Add(value); return value; }

    /// The delegates kept since the last step was made now belong to step `op`.
    static IVehicleOperation? KeptFor(IVehicleOperation? op)
    {
        if (op != null) alive[op.Pointer] = keeping;
        keeping = new();
        return op;
    }

    internal static void Forget(IntPtr step) => alive.Remove(step);

    internal static IEnumerable<T> Each<T>(Il2CppSystem.Collections.Generic.IReadOnlyList<T> list)
    {
        int count = list.Cast<Il2CppSystem.Collections.Generic.IReadOnlyCollection<T>>().Count;
        for (int i = 0; i < count; i++) yield return list[i];
    }

    private void Restore()
    {
        if (PhotoShot.Capturing || DrawingSheet.Capturing) { queued = Restore; return; }
        if (recoveryJson == null || !RecoveryBelongsHere || core == null || !core.DesignIOPossible) throw new Exception("No recovery is available for this vehicle, or the editor is busy.");
        // Keep any work done after the edit before replacing it.
        File.WriteAllText(Path.Combine(recoveryDir!, "before-restore-" + DateTime.Now.ToString("HHmmssfff") + ".blueprint"), Snapshot());
        restoring = true;
        IsolateView.Show();
        vehicles.Loading();
        pending = core.Load(serializer!.DeserializeJSON(recoveryJson), Il2CppSystem.Threading.CancellationToken.None);
    }

    public void LateUpdate()
    {
        if (!ready || !IsolateView.Active) return;
        Ui.Guard("Part visibility", IsolateView.EnforceLate);
    }

    public void OnDestroy()
    {
        Ui.Guard("Part visibility", IsolateView.LeftEditor);
        Ui.Guard("Part highlight", PartHighlightToggle.LeftEditor);
        Ui.Guard("Tool drag assist", ToolDragAssist.LeftEditor);
        Ui.Guard("Bridge gizmo", BridgeGizmo.Cancel);
        Ui.Guard("Cloth session", ClothSession.LeftEditor);
        Ui.Guard("Boolean session", BooleanSession.LeftEditor);
        Ui.Guard("Part patterns", PartPatterns.LeftEditor);
        Ui.Guard("Scatter session", ScatterSession.LeftEditor);
        Ui.Guard("Knife / Bisect", KnifeBisectSession.LeftEditor);
        Ui.Guard("CAD generators", CadGeneratorSessions.LeftEditor);
        Ui.Guard("Pipe Studio", PipeGizmoSession.LeftEditor);
        Ui.Guard("Rivet Studio", RivetStudioSession.LeftEditor);
        Ui.Guard("Flush-mount", FlushMountSession.LeftEditor);
        Ui.Guard("Shrinkwrap", ShrinkwrapSession.LeftEditor);
        Ui.Guard("3D blueprints", ReferenceBlueprints.LeftEditor);
        Ui.Guard("Paint studio", PartPaintStudio.LeftEditor);
        Ui.Guard("Transform orientation", TransformOrientation.LeftEditor);
        Ui.Guard("Drawing Studio", DrawingStudio.LeftEditor);
        Ui.Guard("Wheel customizer", RadialWheelCustomizer.Close);
        Ui.Guard("Bottom toolbar", ViewportToolbar.LeftEditor);
        Ui.Guard("Mirror rivets", MirrorRivets.LeftEditor);
        Ui.Guard("Rivet assist", RivetAssist.LeftEditor);
        Ui.Guard("Turret preview", TurretPreview.LeftEditor);
        Ui.Guard("UI scale", UiScale.Restore);
        if (ReferenceEquals(Instance, this)) Instance = null;
    }

    // Result message and the hotkeys box; the controls live in the game's inspector.
    public void OnGUI()
    {
        if (PhotoShot.Capturing) return; // nothing of ours in the photo
        if (!ready && !ObjTransfer.BlocksInput && (Time.unscaledTime > statusUntil || string.IsNullOrEmpty(status))) return;
        long budgetStart = FrameBudgetMonitor.Begin();
        try
        {
            Ui.Guard("OBJ preview", ObjTransfer.DrawPreview);
            if (ready && !ObjTransfer.BlocksInput)
            {
                Ui.Guard("Status pills", StatusPills.Draw);
                Ui.Guard("Hotkeys", Hotkeys.DrawBox);
                Ui.Guard("Measurements", MeshTools.DrawMeasures);
                Ui.Guard("Predictive build assist", BuildAssist.Draw);
                Ui.Guard("Mesh selection", MeshSelection.Draw);
                Ui.Guard("Selection measurements", MeshTools.DrawSelectionMeasures);
                Ui.Guard("Create Hole preview", HoleQuality.DrawHovered);
                Ui.Guard("Tool hover outline", MeshTools.DrawHoverTool);
                Ui.Guard("Slide", SlideAssist.Draw);
                Ui.Guard("Bridge gizmo", BridgeGizmo.Draw);
                Ui.Guard("Tool drag assist", ToolDragAssist.Draw);
                Ui.Guard("Cloth session", ClothSession.Draw);
                Ui.Guard("Boolean session", BooleanSession.Draw);
                Ui.Guard("Part patterns", PartPatterns.Draw);
                Ui.Guard("Scatter session", ScatterSession.Draw);
                Ui.Guard("Knife / Bisect", KnifeBisectSession.Draw);
                Ui.Guard("CAD generators", CadGeneratorSessions.Draw);
                Ui.Guard("Pipe Studio", PipeGizmoSession.Draw);
                Ui.Guard("Rivet Studio", RivetStudioSession.Draw);
                Ui.Guard("Flush-mount", FlushMountSession.Draw);
                Ui.Guard("Shrinkwrap", ShrinkwrapSession.Draw);
                Ui.Guard("3D blueprints", ReferenceBlueprints.Draw);
                Ui.Guard("Paint studio", PartPaintStudio.Draw);
                Ui.Guard("Transform orientation overlay", TransformOrientation.DrawOverlay);
                Ui.Guard("Rotation angle", RotationSnap.DrawAngle);
                Ui.Guard("Turret preview", TurretPreview.Draw);
                Ui.Guard("Rivet assist", RivetAssist.Draw);
                Ui.Guard("Bottom toolbar tooltip", ViewportToolbar.DrawFallbackTooltip);
                Ui.Guard("Right-click menu", RightClickMenu.Draw);
            }
            if (Time.unscaledTime > statusUntil || string.IsNullOrEmpty(status)) return;
            DrawStatusToast(status);
        }
        finally
        {
            FrameBudgetMonitor.End(budgetStart, Time.frameCount);
        }
    }

    static GUIStyle? statusToastStyle;

    static void DrawStatusToast(string text)
    {
        if (Event.current?.type != EventType.Repaint) return;
        statusToastStyle ??= new GUIStyle(GUI.skin.label)
        {
            alignment = TextAnchor.MiddleCenter,
            fontSize = 13,
            fontStyle = FontStyle.Bold,
            wordWrap = true,
            normal = { textColor = SprocketGlTheme.Ink },
        };
        float width = Math.Clamp(statusToastStyle.CalcSize(new GUIContent(text)).x + 32f, 260f, Math.Min(680f, Screen.width - 40f));
        float height = Math.Max(30f, statusToastStyle.CalcHeight(new GUIContent(text), width - 20f) + 12f);
        var rect = new Rect((Screen.width - width) * 0.5f, 80f, width, height);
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
        SprocketGlTheme.WithCleanGuiColor(() => GUI.Label(new Rect(rect.x + 10f, rect.y + 4f, rect.width - 20f, rect.height - 6f), text, statusToastStyle));
    }
}

/// The delegates QoL hands to one of the game's undo steps live as long as the step: its history dropped or cleared, or the
/// step cancelled, they go (they used to be kept for the whole session).
[HarmonyPatch]
public static class UndoStepLifetime
{
    [HarmonyPostfix, HarmonyPatch(typeof(Sprocket.VehicleDesigner.Operations.VehicleOp), nameof(Sprocket.VehicleDesigner.Operations.VehicleOp.ReleaseInternal))]
    static void Released(Sprocket.VehicleDesigner.Operations.VehicleOp __instance) => DesignEditor.Forget(__instance.Pointer);

    [HarmonyPostfix, HarmonyPatch(typeof(Sprocket.VehicleDesigner.Operations.VehicleOp), nameof(Sprocket.VehicleDesigner.Operations.VehicleOp.CancelInternal))]
    static void Cancelled(Sprocket.VehicleDesigner.Operations.VehicleOp __instance) => DesignEditor.Forget(__instance.Pointer);
}

/// "Restore design before last edit" in the panel of the part the last QoL edit produced.
[HarmonyPatch]
public static class RestoreSection
{
    internal static void Draw(PlateStructureEditor __instance, Panel layout) => Ui.Inspector("Restore", layout, () =>
    {
        var editor = DesignEditor.Instance;
        var ui = Ui.Drawer(layout);
        if (editor == null || ui == null || !editor.CanRestore || editor.LastEditedPart != (int)__instance.Component.VehicleObject.VUID) return;
        Ui.Section(layout, "Undo last Quality of Life edit");
        ui.InfoField("Reloads the backup saved before the last full-vehicle QoL edit. Later changes will be lost.", 2);
        var tip = new Tip("Restore previous design", "Restores the design from before the last QoL action that reloaded the vehicle (such as turret conversion or repair). Use Ctrl+Z for normal mesh edits.");
        ui.Button("Restore previous design", Ui.Callback(editor.RequestRestore), tip);
    });
}
