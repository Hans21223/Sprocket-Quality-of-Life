using System.Globalization;
using System.Text;
using Sprocket.PlateMesh;
using Sprocket.UI;
using Sprocket.Vehicles.Cannons.Editor;
using Sprocket.Vehicles.Turrets.Editor;
using Sprocket.Vehicles;
using Sprocket.Vehicles.Cannons;
using Sprocket.Vehicles.PlateStructures;
using Sprocket.Vehicles.Turrets;
using Sprocket.Vehicles.Weapons;
using UnityEngine;
using UnityEngine.InputSystem;
using M = SprocketQoL.TurretPreviewMath;
using N = System.Numerics.Vector3;

namespace SprocketQoL;

/// Turret rotation and gun depression preview (a Discord request), drawn over the editor for the selected turret or gun
/// (Mod Options: for every turret, all the time):
/// - blue: the turret's turning range, at the muzzle, with its limits (or a hull-mounted gun's own traverse);
/// - yellow: the gun's elevation fan, from full depression to full elevation;
/// - green / red: the muzzle at full depression all round the turret's range, green where the barrel clears the hull,
///   red where it would go into a plate that doesn't turn with the turret. The game doesn't stop a barrel at the hull.
/// Read-only: nothing in the editor is posed or changed. Worked out again only when the design, selection or a turret's
/// place changes.
internal static class TurretPreview
{
    sealed class Wire
    {
        internal readonly List<Vector3> Points = new();
        internal readonly List<int[]> Edges = new();
        internal void Add(N a, N b) { Edges.Add(new[] { Points.Count, Points.Count + 1 }); Points.Add(U(a)); Points.Add(U(b)); }
        internal void Path(IReadOnlyList<N> points) { for (int i = 0; i + 1 < points.Count; i++) Add(points[i], points[i + 1]); }
    }
    sealed record Obstacle(EditMesh Mesh, Matrix4x4 ToLocal, Bounds Bounds);

    static Wire turn = new(), lay = new(), clear = new(), blocked = new();
    static readonly Dictionary<int, string> clearanceByPart = new();
    static bool any;
    static bool showingUnselectedAlways;
    static Vector3? alwaysTagAnchorWorld;
    static Rect alwaysTagRect;
    static GUIStyle? alwaysTagStyle;
    static (int Session, int Undo, int SelectedHash, int GunsHash, int GunCount) fingerprint;
    static bool hasFingerprint;
    static int cachedTopoSession = -1;
    static IntPtr cachedTopoTargetPtr = IntPtr.Zero;
    static int cachedTopoUndo = -1;
    static Dictionary<int, VehicleObject> cachedParts = new();
    static Dictionary<int, DrawingMounts.Part> cachedGraph = new();
    static List<Gun> cachedGuns = new();
    static float nextLook;

    internal static void LeftEditor()
    {
        any = false;
        showingUnselectedAlways = false;
        alwaysTagAnchorWorld = null;
        alwaysTagRect = default;
        hasFingerprint = false;
        cachedTopoSession = -1;
        cachedTopoTargetPtr = IntPtr.Zero;
        cachedTopoUndo = -1;
        cachedParts.Clear();
        cachedGraph.Clear();
        cachedGuns.Clear();
        clearanceByPart.Clear();
        PointerOver = false;
    }
    static readonly Color Blue = new(.35f, .8f, 1, .9f), Yellow = new(1, .85f, .2f, .9f), Green = new(.3f, 1, .45f, .9f), Red = new(1, .3f, .25f, .95f);

    internal static bool PointerOver { get; private set; }

    /// Strictly handles hover + click on the "Turret Arcs: Always" 3D badge inside Update() (never OnGUI).
    internal static void Update()
    {
        PointerOver = false;
        if (!showingUnselectedAlways || !any || alwaysTagRect.width <= 0f
            || Plugin.TurretPreviewAlways?.Value != true || EditorModal.BlocksInput
            || Mouse.current is not { } mouse) return;
        var mp = mouse.position.ReadValue();
        var guiPos = new Vector2(mp.x, Screen.height - mp.y);
        if (!alwaysTagRect.Contains(guiPos)) return;
        PointerOver = true;
        InputShield.Claim();
        if (mouse.leftButton.wasPressedThisFrame)
        {
            Plugin.TurretPreviewAlways.Value = false;
            alwaysTagRect = default;
            showingUnselectedAlways = false;
            DesignEditor.Instance?.Say("Turret preview: Selected Only.", 3);
        }
    }

    internal static void Draw()
    {
        if (Event.current?.type != EventType.Repaint) return;
        bool always = Plugin.TurretPreviewAlways?.Value == true;
        if (!always && Plugin.TurretPreview?.Value != true || DrawingSheet.Capturing || PhotoShot.Capturing
            || EditorModal.BlocksInput || DesignEditor.Instance is not { IsReady: true } editor || Camera.main is not { } camera)
        {
            alwaysTagRect = default;
            return;
        }
        if (Time.unscaledTime >= nextLook)
        {
            nextLook = Time.unscaledTime + 0.2f;
            try { Refresh(editor, always); }
            catch { any = false; hasFingerprint = false; throw; } // Ui.Guard logs it once; nothing stale stays drawn
        }
        if (!any) { alwaysTagRect = default; return; }
        foreach (var (wire, tint) in new[] { (turn, Blue), (lay, Yellow), (clear, Green), (blocked, Red) })
            if (wire.Edges.Count > 0) GeometryPreview.DrawWire(camera, wire.Points, wire.Edges, Matrix4x4.identity, tint);

        if (showingUnselectedAlways && alwaysTagAnchorWorld is { } worldTip)
        {
            var sp = camera.WorldToScreenPoint(worldTip);
            if (sp.z > camera.nearClipPlane * 1.01f && float.IsFinite(sp.x) && float.IsFinite(sp.y))
            {
                const string label = "● Turret Arcs: Always · [Click: Selected Only]";
                alwaysTagStyle ??= new GUIStyle(GUI.skin.label)
                {
                    fontSize = 11,
                    fontStyle = FontStyle.Bold,
                    alignment = TextAnchor.MiddleCenter,
                    normal = { textColor = SprocketGlTheme.Ink },
                };
                float w = Math.Max(240f, alwaysTagStyle.CalcSize(new GUIContent(label)).x + 18f);
                float x = Math.Clamp(sp.x - w * 0.5f, 8f, Math.Max(8f, Screen.width - w - 8f));
                float y = Math.Clamp(Screen.height - sp.y - 28f, 8f, Math.Max(8f, Screen.height - 32f));
                alwaysTagRect = new Rect(x, y, w, 22f);
                bool hover = Mouse.current is { } m && alwaysTagRect.Contains(new Vector2(m.position.ReadValue().x, Screen.height - m.position.ReadValue().y));
                if (SprocketGlTheme.EnsureMaterial())
                {
                    GL.PushMatrix();
                    try
                    {
                        GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                        if (SprocketGlTheme.BeginGlPass())
                        {
                            SprocketGlTheme.DrawQuad(alwaysTagRect, hover ? SprocketGlTheme.Hover : SprocketGlTheme.Back);
                            SprocketGlTheme.DrawQuad(new Rect(alwaysTagRect.x + 1f, alwaysTagRect.y + 1f, alwaysTagRect.width - 2f, 2f), SprocketGlTheme.Amber);
                            SprocketGlTheme.DrawRectOutline(alwaysTagRect, hover ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);
                        }
                    }
                    finally { GL.PopMatrix(); }
                }
                SprocketGlTheme.WithCleanGuiColor(() => GUI.Label(alwaysTagRect, label, alwaysTagStyle));
            }
            else alwaysTagRect = default;
        }
        else alwaysTagRect = default;
    }

    /// Its switches, in the turret ring's and the gun's panels (the settings screen doesn't scroll, and is full).
    internal static void RingPanel(TurretRingEditor __instance, Panel layout) => Switches(layout, __instance.RequestRedraw, (int)__instance.Component.VehicleObject.VUID);
    internal static void GunPanel(CannonEditor __instance, Panel layout) => Switches(layout, __instance.RequestRedraw, (int)__instance.Component.VehicleObject.VUID);

    static void Switches(Panel layout, Action redraw, int partVuid) => Ui.Inspector("Turret preview", layout, () =>
    {
        var ui = Ui.Drawer(layout);
        if (ui == null) return;
        Ui.Section(layout, "Turret preview");
        ui.ToggleField("Turret preview", Plugin.TurretPreview?.Value ?? true, Ui.BoolCallback(v => { if (Plugin.TurretPreview != null) Plugin.TurretPreview.Value = v; redraw(); }),
            "Show turning range, elevation arc, and hull clearance when a turret or gun is selected.");
        ui.ToggleField("Always on", Plugin.TurretPreviewAlways?.Value ?? false, Ui.BoolCallback(v => { if (Plugin.TurretPreviewAlways != null) Plugin.TurretPreviewAlways.Value = v; redraw(); }),
            "Always show previews for every turret, not just the selected one.");
        string readout = clearanceByPart.TryGetValue(partVuid, out var note)
            ? note
            : "Hull clearance: enable preview to check barrel clearance.";
        if (Plugin.TurretMirror?.Value == false)
            readout = "Turret Mirror: OFF (mirrored turrets won't sync)\n" + readout;
        ui.InfoField(readout + "\nBlue: turn range · Yellow: elevation · Green/Red: clears/hits hull.", Plugin.TurretMirror?.Value == false ? 3 : 2);
    });

    /// One gun to preview: its mount's laying drive (null for a gun fixed to its turret) and the turret it turns with.
    sealed record Gun(int Owner, LayingDrive? Drive, Cannon Cannon, TurretRing? Ring, int RingId);

    static void Refresh(DesignEditor editor, bool always)
    {
        var selected = editor.SelectedParts();
        if (!always && selected.Count == 0) { any = false; hasFingerprint = false; return; }

        int undoCount = editor.Core?.Editor?.ops?.UndoCount ?? -1;
        IntPtr targetPtr = editor.Core?.Target?.Pointer ?? IntPtr.Zero;
        if (cachedTopoSession != editor.Session || cachedTopoTargetPtr != targetPtr || cachedTopoUndo != undoCount)
        {
            cachedParts = editor.AllParts().GroupBy(p => (int)p.VUID).ToDictionary(g => g.Key, g => g.First());
            cachedGraph = cachedParts.ToDictionary(p => p.Key, p => new DrawingMounts.Part(p.Value.VehicleTransform?.Parent?.VehicleObject is { } up ? (int)up.VUID : -1,
                p.Value.GUID == DrawingMounts.TrunnionGuid, p.Value.GUID == Conversion.RingGuid));
            int RingOf(int id)
            {
                var seen = new HashSet<int>();
                for (int p = cachedGraph.TryGetValue(id, out var first) ? first.Parent : -1; p >= 0 && seen.Add(p) && cachedGraph.TryGetValue(p, out var part); p = part.Parent)
                    if (part.Turret) return p;
                return -1;
            }
            var components = editor.AllComponents().ToList();
            var cannons = components.Select(c => c.TryCast<Cannon>()).OfType<Cannon>().GroupBy(c => (int)c.VehicleObject.VUID).ToDictionary(g => g.Key, g => g.First());
            var rings = components.Select(c => c.TryCast<TurretRing>()).OfType<TurretRing>().GroupBy(r => (int)r.VehicleObject.VUID).ToDictionary(g => g.Key, g => g.First());
            var calibres = cannons.Select(c => (Id: c.Key, Caliber: (int)(c.Value.Blueprint?.Caliber ?? 0))).ToArray();
            var rebuiltGuns = new List<Gun>();
            foreach (var drive in components.Select(c => c.TryCast<LayingDrive>()).OfType<LayingDrive>())
            {
                if (drive.Trunnions?.VehicleObject is not { } mount || drive.BlueprintSlot?.HasBlueprint != true) continue;
                int mountId = (int)mount.VUID;
                if (DrawingMounts.SelectGun(mountId, calibres, cachedGraph, _ => true) is not int gunId) continue;
                int ringId = RingOf(mountId);
                rebuiltGuns.Add(new(ringId >= 0 ? ringId : mountId, drive, cannons[gunId], rings.GetValueOrDefault(ringId), ringId));
            }
            // A turret whose gun sits on the turret itself (no mount): its turning range only.
            foreach (var (ringId, ring) in rings)
                if (!rebuiltGuns.Any(g => g.RingId == ringId) && cannons.Where(c => RingOf(c.Key) == ringId)
                        .OrderByDescending(c => c.Value.Blueprint?.Caliber ?? 0).ThenBy(c => c.Key).Select(c => c.Value).FirstOrDefault() is { } cannon)
                    rebuiltGuns.Add(new(ringId, null, cannon, ring, ringId));

            cachedGuns = rebuiltGuns;
            cachedTopoSession = editor.Session;
            cachedTopoTargetPtr = targetPtr;
            cachedTopoUndo = undoCount;
        }

        var parts = cachedParts;
        var graph = cachedGraph;
        bool Under(int id, int ancestor)
        {
            var seen = new HashSet<int>();
            for (int p = id; p >= 0 && seen.Add(p) && graph.TryGetValue(p, out var part); p = part.Parent) if (p == ancestor) return true;
            return false;
        }

        var guns = always ? cachedGuns : cachedGuns.Where(g => selected.Any(s => Under(s, g.Owner))).ToList();
        if (guns.Count == 0) { any = false; showingUnselectedAlways = false; alwaysTagAnchorWorld = null; hasFingerprint = false; return; }
        showingUnselectedAlways = always && !guns.Any(g => selected.Any(s => Under(s, g.Owner)));

        // Zero-alloc HashCode fingerprint over session, undo, selection, and gun transforms/limits.
        var selHash = new HashCode();
        selHash.Add(selected.Count);
        for (int i = 0; i < selected.Count; i++) selHash.Add(selected[i]);

        var gunHash = new HashCode();
        static void HashTransform(ref HashCode hc, Transform t)
        {
            var p = t.position; var r = t.rotation;
            hc.Add((int)MathF.Round(p.x * 10000f));
            hc.Add((int)MathF.Round(p.y * 10000f));
            hc.Add((int)MathF.Round(p.z * 10000f));
            hc.Add((int)MathF.Round(r.x * 10000f));
            hc.Add((int)MathF.Round(r.y * 10000f));
            hc.Add((int)MathF.Round(r.z * 10000f));
            hc.Add((int)MathF.Round(r.w * 10000f));
        }
        foreach (var g in guns)
        {
            gunHash.Add((int)g.Cannon.VehicleObject.VUID);
            HashTransform(ref gunHash, g.Cannon.transform);
            if (g.Drive is { } d)
            {
                HashTransform(ref gunHash, d.Trunnions.transform);
                gunHash.Add(d.BlueprintSlot.Blueprint.Elevation.Min);
                gunHash.Add(d.BlueprintSlot.Blueprint.Elevation.Max);
            }
            if (g.Ring is { } r)
            {
                HashTransform(ref gunHash, r.transform);
                if (r.motor?.TraverseBlueprintSlot is { HasBlueprint: true } slot)
                {
                    gunHash.Add(slot.Blueprint.MinAngle);
                    gunHash.Add(slot.Blueprint.MaxAngle);
                }
            }
        }
        var nextFp = (editor.Session, undoCount, selHash.ToHashCode(), gunHash.ToHashCode(), guns.Count);
        if (hasFingerprint && nextFp.Equals(fingerprint)) return;
        fingerprint = nextFp;
        hasFingerprint = true;

        turn = new(); lay = new(); clear = new(); blocked = new();
        clearanceByPart.Clear();
        var obstacles = new Dictionary<int, List<Obstacle>>();
        foreach (var g in guns)
        {
            if (!Muzzle(g.Cannon, out var muzzle)) continue;
            var traverse = g.Ring?.motor?.TraverseBlueprintSlot is { HasBlueprint: true } slot ? slot.Blueprint : null;
            N centre = g.Ring != null ? V(g.Ring.transform.position) : default, axis = g.Ring != null ? V(g.Ring.transform.up) : default;
            if (g.Drive is { } drive)
            {
                var trunnions = drive.Trunnions.transform;
                var bp = drive.BlueprintSlot.Blueprint;
                N pivot = V(trunnions.position), raise = -V(trunnions.right);
                float low = bp.Elevation.Min, high = bp.Elevation.Max;
                var fan = M.Angles(low, high, 2).Select(a => M.Turn(muzzle, pivot, raise, a)).ToArray();
                if (fan.Length > 1) { lay.Path(fan); lay.Add(pivot, fan[0]); lay.Add(pivot, fan[^1]); }
                if (g.Ring != null && traverse != null && low < 0)
                {
                    string summary = Sweep(pivot, muzzle, raise, low, centre, axis, traverse.MinAngle, traverse.MaxAngle,
                        RingRadius(g.Ring), Obstacles(g.RingId));
                    clearanceByPart[(int)g.Cannon.VehicleObject.VUID] = summary;
                    clearanceByPart[g.RingId] = summary;
                }
                else
                {
                    string summary = low >= 0
                        ? $"Hull clearance: no depression below 0° (min {low:0.#}°)"
                        : "Hull clearance: hull-mounted gun";
                    clearanceByPart[(int)g.Cannon.VehicleObject.VUID] = summary;
                    if (g.RingId >= 0) clearanceByPart[g.RingId] = summary;
                    if (g.Ring == null && bp.Azimuth.Max > bp.Azimuth.Min) // a hull-mounted gun's own traverse
                        turn.Path(M.Angles(bp.Azimuth.Min, bp.Azimuth.Max, 2).Select(a => M.Turn(muzzle, pivot, V(trunnions.up), a)).ToArray());
                }
            }
            if (traverse != null)
            {
                turn.Path(M.Angles(traverse.MinAngle, traverse.MaxAngle, 2).Select(a => M.Turn(muzzle, centre, axis, a)).ToArray());
                if (!M.Full(traverse.MinAngle, traverse.MaxAngle))
                    foreach (float limit in new float[] { traverse.MinAngle, traverse.MaxAngle })
                        turn.Add(M.Turn(V(g.Cannon.transform.position), centre, axis, limit), M.Turn(muzzle, centre, axis, limit));
            }
        }
        any = turn.Edges.Count + lay.Edges.Count + clear.Edges.Count + blocked.Edges.Count > 0;
        alwaysTagAnchorWorld = null;
        if (any)
        {
            var src = lay.Points.Count > 0 ? lay.Points : turn.Points.Count > 0 ? turn.Points : clear.Points.Count > 0 ? clear.Points : blocked.Points;
            if (src.Count > 0)
            {
                Vector3 top = src[0];
                for (int i = 1; i < src.Count; i++) if (src[i].y > top.y) top = src[i];
                alwaysTagAnchorWorld = top;
            }
        }

        List<Obstacle> Obstacles(int ringId)
        {
            if (obstacles.TryGetValue(ringId, out var list)) return list;
            obstacles[ringId] = list = new();
            foreach (var (id, part) in parts)
            {
                if (Under(id, ringId)) continue; // turns with the turret
                var structure = DesignEditor.Each(part.Components).Select(c => c?.TryCast<PlateStructure>()).FirstOrDefault(s => s?.Mesh?.EditMesh != null);
                if (structure?.Mesh?.EditMesh is not { } mesh || mesh.faces.Count == 0) continue;
                var origin = structure.StructureToWorldSpace(Vector3.zero);
                var x = structure.StructureToWorldSpace(Vector3.right) - origin;
                var y = structure.StructureToWorldSpace(Vector3.up) - origin;
                var z = structure.StructureToWorldSpace(Vector3.forward) - origin;
                var toWorld = new Matrix4x4(new(x.x, x.y, x.z, 0), new(y.x, y.y, y.z, 0), new(z.x, z.y, z.z, 0), new(origin.x, origin.y, origin.z, 1));
                if (!float.IsFinite(toWorld.determinant) || Math.Abs(toWorld.determinant) < 1e-10f) continue;
                list.Add(new(mesh, toWorld.inverse, structure.Mesh.LocalBounds));
            }
            return list;
        }
    }

    /// The muzzle all round the turret's range at full depression, 2° apart: green where the barrel, from the edge of its
    /// turret ring out, clears every plate that doesn't turn with the turret; red (with the barrel drawn) where it doesn't.
    /// Returns a 1-line clearance summary including exact safe depression and collision azimuth range.
    static string Sweep(N pivot, N muzzle, N raise, float low, N centre, N axis, float min, float max, float radius, List<Obstacle> obstacles)
    {
        N depressed = M.Turn(muzzle, pivot, raise, low);
        N? last = null;
        bool lastHit = false;
        int i = 0;
        var hitAngles = new List<float>();
        foreach (float a in M.Angles(min, max, 2))
        {
            N from = M.Turn(pivot, centre, axis, a), to = M.Turn(depressed, centre, axis, a);
            float start = M.Outside(from, to, centre, axis, radius);
            bool hit = start < 1 && Hits(obstacles, N.Lerp(from, to, start), to);
            if (hit) hitAngles.Add(a);
            if (last is { } previous) (hit || lastHit ? blocked : clear).Add(previous, to);
            if (hit && i % 3 == 0) blocked.Add(from, to);
            last = to; lastHit = hit; i++;
        }
        if (hitAngles.Count == 0)
            return $"Hull clearance: clear at max depression ({low:0.#}°)";

        // Find the shallowest (worst-case) safe depression angle across the colliding azimuths via binary search.
        float worstSafe = low;
        int stride = Math.Max(1, hitAngles.Count / 16);
        for (int k = 0; k < hitAngles.Count; k += stride)
        {
            float az = hitAngles[k];
            float lo = low, hi = 0f;
            for (int iter = 0; iter < 7; iter++)
            {
                float mid = (lo + hi) * 0.5f;
                N depMid = M.Turn(muzzle, pivot, raise, mid);
                N from = M.Turn(pivot, centre, axis, az), to = M.Turn(depMid, centre, axis, az);
                float start = M.Outside(from, to, centre, axis, radius);
                if (start < 1 && Hits(obstacles, N.Lerp(from, to, start), to)) lo = mid;
                else hi = mid;
            }
            if (hi > worstSafe) worstSafe = hi;
        }
        float minAz = hitAngles[0], maxAz = hitAngles[^1];
        string azText = M.Full(min, max) && hitAngles.Count >= 170
            ? "all azimuths"
            : $"azimuth {minAz:+0;-0;0}°..{maxAz:+0;-0;0}°";
        return $"Hull clearance: hits hull below {worstSafe:0.0}° ({azText})";
    }

    static bool Hits(List<Obstacle> obstacles, N from, N to)
    {
        foreach (var o in obstacles)
        {
            var a = o.ToLocal.MultiplyPoint3x4(U(from));
            var dir = o.ToLocal.MultiplyPoint3x4(U(to)) - a;
            float length = dir.magnitude;
            if (!(length > 1e-6f) || !float.IsFinite(length)) continue;
            dir /= length;
            if (!o.Bounds.IntersectRay(new Ray(a, dir), out float enter) || enter > length) continue;
            if (MeshSampling.RaycastFaces(o.Mesh, a, dir, length, out MeshSampling.ElementHit _, FaceMode.Both)) return true;
        }
        return false;
    }

    /// The turret ring's radius (metres), past which the barrel is over the hull rather than its own turret.
    static float RingRadius(TurretRing ring) => ring.ringRadius is var r && float.IsFinite(r) && r > 0.05f && r < 10 ? r : 0.3f;

    /// The muzzle: the middle of the barrel's farthest-forward points (as the drawing sheet finds it), else the barrel's
    /// length forward from the gun.
    static bool Muzzle(Cannon cannon, out N tip)
    {
        tip = default;
        var forward = V(cannon.transform.forward);
        var points = new List<N>();
        if (cannon.Barrel?.BarrelTransforms is { } barrel)
            foreach (var t in barrel)
                if (t != null)
                    foreach (var filter in t.GetComponentsInChildren<MeshFilter>())
                        if (filter.sharedMesh is { isReadable: true } mesh)
                        {
                            var matrix = filter.transform.localToWorldMatrix;
                            foreach (var v in mesh.vertices) points.Add(V(matrix.MultiplyPoint3x4(v)));
                        }
        if (points.Count > 0)
        {
            float end = points.Max(p => N.Dot(p, forward));
            var front = points.Where(p => end - N.Dot(p, forward) < 0.002f).ToList();
            tip = front.Aggregate(N.Zero, (s, p) => s + p) / front.Count;
            return true;
        }
        int length = cannon.Blueprint?.BarrelLength ?? 0;
        if (length <= 0) return false;
        tip = V(cannon.transform.position) + forward * (length / 1000f);
        return true;
    }

    static N V(Vector3 v) => new(v.x, v.y, v.z);
    static Vector3 U(N v) => new(v.X, v.Y, v.Z);
}
