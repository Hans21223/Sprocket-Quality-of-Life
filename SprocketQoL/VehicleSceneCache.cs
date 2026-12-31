using HarmonyLib;
using Sprocket.PlateMesh;
using Sprocket.VehicleDesigner;
using Sprocket.Vehicles;
using Sprocket.Vehicles.PlateStructures;
using UnityEngine;

namespace SprocketQoL;

/// Event-invalidated per-vehicle cache of renderers, colliders, and local bounds so high-part-count
/// vehicles (460+ parts) avoid per-frame GetComponentsInChildren / FindObjectsOfType hierarchy scans.
[HarmonyPatch]
internal static class VehicleSceneCache
{
    sealed class PartEntry
    {
        public Renderer[] Renderers = Array.Empty<Renderer>();
        public Collider[] Colliders = Array.Empty<Collider>();
        public Bounds LocalBounds;
        public bool HasBounds;
    }

    static IntPtr vehiclePtr;
    static int generation;
    static readonly Dictionary<IntPtr, PartEntry> parts = new();

    internal static int Generation => generation;

    internal static void Invalidate()
    {
        parts.Clear();
        generation++;
    }

    internal static void InvalidateObject(GameObject? go)
    {
        if (go == null) return;
        parts.Remove(go.Pointer);
        generation++;
    }

    internal static void TrackVehicle(Vehicle? v)
    {
        IntPtr p = v == null ? IntPtr.Zero : v.Pointer;
        if (p != vehiclePtr)
        {
            vehiclePtr = p;
            parts.Clear();
            generation++;
        }
    }

    static PartEntry Ensure(GameObject go)
    {
        IntPtr key = go.Pointer;
        if (parts.TryGetValue(key, out var entry)) return entry;
        var rs = go.GetComponentsInChildren<Renderer>(true);
        var cs = go.GetComponentsInChildren<Collider>(true);
        var rList = new List<Renderer>(rs?.Length ?? 0);
        if (rs != null) foreach (var r in rs) if (r != null) rList.Add(r);
        var cList = new List<Collider>(cs?.Length ?? 0);
        if (cs != null) foreach (var c in cs) if (c != null) cList.Add(c);
        var local = new Bounds();
        bool has = false;
        var inv = go.transform.worldToLocalMatrix;
        foreach (var r in rList)
        {
            if (r == null || !r.enabled) continue;
            var wb = r.bounds;
            if (wb.size.sqrMagnitude <= 1e-10f) continue;
            var c0 = inv.MultiplyPoint3x4(wb.center);
            var ext = wb.extents;
            var lb = new Bounds(c0, ext * 2f);
            if (!has) { local = lb; has = true; } else local.Encapsulate(lb);
        }
        entry = new PartEntry
        {
            Renderers = rList.ToArray(),
            Colliders = cList.ToArray(),
            LocalBounds = local,
            HasBounds = has,
        };
        parts[key] = entry;
        return entry;
    }

    internal static Renderer[] GetRenderers(GameObject? go) => go == null ? Array.Empty<Renderer>() : Ensure(go).Renderers;
    internal static Collider[] GetColliders(GameObject? go) => go == null ? Array.Empty<Collider>() : Ensure(go).Colliders;

    internal static bool TryGetWorldBounds(GameObject? go, out Bounds world)
    {
        world = default;
        if (go == null) return false;
        var e = Ensure(go);
        if (!e.HasBounds) return false;
        var m = go.transform.localToWorldMatrix;
        var center = m.MultiplyPoint3x4(e.LocalBounds.center);
        var ext = e.LocalBounds.extents;
        var ax = m.MultiplyVector(new Vector3(ext.x, 0, 0));
        var ay = m.MultiplyVector(new Vector3(0, ext.y, 0));
        var az = m.MultiplyVector(new Vector3(0, 0, ext.z));
        var wExt = new Vector3(
            Mathf.Abs(ax.x) + Mathf.Abs(ay.x) + Mathf.Abs(az.x),
            Mathf.Abs(ax.y) + Mathf.Abs(ay.y) + Mathf.Abs(az.y),
            Mathf.Abs(ax.z) + Mathf.Abs(ay.z) + Mathf.Abs(az.z));
        world = new Bounds(center, wExt * 2f);
        return true;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlateStructure), nameof(PlateStructure.SyncMesh))]
    static void OnPlateSynced(PlateStructure __instance) => InvalidateObject(__instance?.gameObject);

    [HarmonyPostfix, HarmonyPatch(typeof(VehicleEditor), nameof(VehicleEditor.ApplyOverlay))]
    static void OnOverlayApplied() => Invalidate();
}
