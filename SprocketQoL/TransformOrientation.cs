using Num = System.Numerics.Vector3;
using NumMat = System.Numerics.Matrix4x4;

#if !NET8_0_OR_GREATER
using HarmonyLib;
using Sprocket.MeshEditing;
using Sprocket.PlateMesh;
using Sprocket.Transformations;
using Sprocket.Transformations.Gizmos;
using Sprocket.VehicleDesigner.Operations;
using Sprocket.Vehicles;
using Sprocket.Vehicles.PlateStructures;
using Sprocket.Vehicles.PlateStructures.Design;
using UnityEngine;
using UnityEngine.InputSystem;
#endif

namespace SprocketQoL;

public enum GizmoSpace
{
    Global = 0,
    LocalPart = 1,
    PlateAngle = 2,
    NormalOrEdge = 3,
    Reference = 4,
}

/// Pure System.Numerics math for Global / Local / Plate-Angle / Normal / Reference transform orientations
/// and crease-plate clustering. Kept Unity-free so SprocketQoL.Tests compiles and tests it directly.
public static class TransformOrientationMath
{
    public sealed record PlateCandidate(
        Num NormalWorld,
        Num OriginWorld,
        float SlopeDegFromHorizontal,
        float DistanceSq,
        int SourcePartVuid,
        int FaceIndex,
        Num[]? FaceCornersWorld = null);

    /// Computes an orthonormal right-handed 3x3 basis matrix where row 1 (Y) aligns with `primary`
    /// and rows 0 (X) / 2 (Z) are orthogonalized against `upHint` (or a stable fallback axis).
    public static NumMat ComputeBasis(Num primary, Num upHint)
    {
        Num y = primary.LengthSquared() > 1e-10f ? Num.Normalize(primary) : Num.UnitY;
        Num hint = upHint.LengthSquared() > 1e-10f ? Num.Normalize(upHint) : Num.UnitZ;
        if (MathF.Abs(Num.Dot(y, hint)) > 0.96f)
            hint = MathF.Abs(y.Y) < 0.9f ? Num.UnitY : Num.UnitX;

        Num x = Num.Cross(y, hint);
        if (x.LengthSquared() < 1e-10f)
            x = Num.Cross(y, MathF.Abs(y.X) < 0.9f ? Num.UnitX : Num.UnitZ);
        x = Num.Normalize(x);
        Num z = Num.Normalize(Num.Cross(x, y));
        // Re-orthogonalize x = y x z so (x, y, z) is strictly right-handed: det = +1
        x = Num.Normalize(Num.Cross(y, z));

        return new NumMat(
            x.X, x.Y, x.Z, 0f,
            y.X, y.Y, y.Z, 0f,
            z.X, z.Y, z.Z, 0f,
            0f, 0f, 0f, 1f);
    }

    /// Computes the Plate Frame (u, n, v) for an armour plate face:
    /// - Row 1 (Y / Green): Outward plate normal `n = Normalize(plateNormalWorld)` (sink / raise perpendicular to plate).
    /// - Row 2 (Z / Blue): Up-slope tangent `v` pointing up along the plate's slope (or `forwardHint` on horizontal roofs/bellies).
    /// - Row 0 (X / Red): Level horizontal tangent `u` across the plate, orthogonal to `n` and `v`.
    /// Note: Unity's `Quaternion.LookRotation(v, n)` produces column 1 (Y) = n, column 2 (Z) = v,
    /// column 0 (X) = Cross_LH(n, v) = Cross_RH(v, n) = u!
    public static NumMat ComputePlateBasis(Num plateNormalWorld, Num upHint, Num forwardHint = default)
    {
        Num n = plateNormalWorld.LengthSquared() > 1e-10f ? Num.Normalize(plateNormalWorld) : Num.UnitY;
        Num up = upHint.LengthSquared() > 1e-10f ? Num.Normalize(upHint) : Num.UnitY;
        Num fwd = forwardHint.LengthSquared() > 1e-10f ? Num.Normalize(forwardHint) : Num.UnitZ;

        // Project upHint onto the plate plane to obtain the up-slope tangent v.
        Num vProj = up - Num.Dot(up, n) * n;
        if (vProj.LengthSquared() < 1e-4f)
        {
            // Horizontal roof / belly plate: project forwardHint onto the plate plane instead.
            vProj = fwd - Num.Dot(fwd, n) * n;
            if (vProj.LengthSquared() < 1e-4f)
                vProj = Num.UnitX - Num.Dot(Num.UnitX, n) * n;
        }
        Num v = Num.Normalize(vProj);

        // In Unity's left-handed frame, LookRotation(v, n) has X = Cross_LH(n, v) = Cross_RH(v, n).
        // Compute right-handed u = Cross(n, v) for det = +1 in System.Numerics (and negate only when needed in Unity).
        Num u = Num.Cross(n, v);
        if (u.LengthSquared() < 1e-10f)
            u = Num.Cross(n, MathF.Abs(n.X) < 0.9f ? Num.UnitX : Num.UnitZ);
        u = Num.Normalize(u);
        v = Num.Normalize(Num.Cross(u, n));
        u = Num.Normalize(Num.Cross(n, v));

        return new NumMat(
            u.X, u.Y, u.Z, 0f,
            n.X, n.Y, n.Z, 0f,
            v.X, v.Y, v.Z, 0f,
            0f, 0f, 0f, 1f);
    }

    /// Clusters parallel/coplanar plate faces (`dot >= cos(minAngleDeg)`), keeping the nearest face
    /// per distinct plate angle sorted by `DistanceSq` ascending.
    public static List<PlateCandidate> ClusterDistinctPlates(IReadOnlyList<PlateCandidate> raw, float minAngleDeg = 1.5f)
    {
        var result = new List<PlateCandidate>();
        if (raw == null || raw.Count == 0) return result;
        float cosThresh = MathF.Cos(Math.Clamp(minAngleDeg, 0.1f, 45f) * (MathF.PI / 180f));

        var ordered = raw
            .Where(c => c.NormalWorld.LengthSquared() > 1e-8f)
            .OrderBy(c => c.DistanceSq)
            .ToList();

        foreach (var cand in ordered)
        {
            Num n = Num.Normalize(cand.NormalWorld);
            bool merged = false;
            for (int i = 0; i < result.Count; i++)
            {
                if (Num.Dot(Num.Normalize(result[i].NormalWorld), n) >= cosThresh)
                {
                    merged = true;
                    break;
                }
            }
            if (!merged) result.Add(cand with { NormalWorld = n });
        }
        return result;
    }

    /// Exact squared distance from 3D point `p` to convex/planar polygon `poly` (triangulated as a fan from poly[0]).
    public static float PointToPolygonDistanceSq(Num p, IReadOnlyList<Num> poly)
    {
        if (poly == null || poly.Count == 0) return float.PositiveInfinity;
        if (poly.Count == 1) return Num.DistanceSquared(p, poly[0]);
        if (poly.Count == 2) return PointToSegmentDistanceSq(p, poly[0], poly[1]);

        float best = float.PositiveInfinity;
        Num a = poly[0];
        for (int i = 1; i + 1 < poly.Count; i++)
        {
            float d = PointToTriangleDistanceSq(p, a, poly[i], poly[i + 1]);
            if (d < best) best = d;
        }
        return best;
    }

    static float PointToSegmentDistanceSq(Num p, Num a, Num b)
    {
        Num ab = b - a;
        float lenSq = ab.LengthSquared();
        if (lenSq <= 1e-12f) return Num.DistanceSquared(p, a);
        float t = Math.Clamp(Num.Dot(p - a, ab) / lenSq, 0f, 1f);
        return Num.DistanceSquared(p, a + ab * t);
    }

    /// Real-Time Collision Detection (Christer Ericson) exact closest point on triangle (a, b, c).
    static float PointToTriangleDistanceSq(Num p, Num a, Num b, Num c)
    {
        Num ab = b - a, ac = c - a, ap = p - a;
        float d1 = Num.Dot(ab, ap), d2 = Num.Dot(ac, ap);
        if (d1 <= 0f && d2 <= 0f) return Num.DistanceSquared(p, a);

        Num bp = p - b;
        float d3 = Num.Dot(ab, bp), d4 = Num.Dot(ac, bp);
        if (d3 >= 0f && d4 <= d3) return Num.DistanceSquared(p, b);

        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0f && d1 >= 0f && d3 <= 0f)
        {
            float v = d1 / (d1 - d3);
            return Num.DistanceSquared(p, a + ab * v);
        }

        Num cp = p - c;
        float d5 = Num.Dot(ab, cp), d6 = Num.Dot(ac, cp);
        if (d6 >= 0f && d5 <= d6) return Num.DistanceSquared(p, c);

        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0f && d2 >= 0f && d6 <= 0f)
        {
            float w = d2 / (d2 - d6);
            return Num.DistanceSquared(p, a + ac * w);
        }

        float va = d3 * d6 - d5 * d4;
        if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
        {
            float w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
            return Num.DistanceSquared(p, b + (c - b) * w);
        }

        float denom = 1f / (va + vb + vc);
        float vf = vb * denom;
        float wf = vc * denom;
        Num closest = a + ab * vf + ac * wf;
        return Num.DistanceSquared(p, closest);
    }

    /// Computes slope angle in degrees from horizontal (0° = flat roof/belly, 90° = vertical wall).
    public static float SlopeFromHorizontalDeg(Num normalWorld)
    {
        if (normalWorld.LengthSquared() < 1e-10f) return 0f;
        float absY = Math.Clamp(MathF.Abs(Num.Normalize(normalWorld).Y), 0f, 1f);
        return MathF.Acos(absY) * (180f / MathF.PI);
    }
}

#if !NET8_0_OR_GREATER
/// Plate-Angle, Local, Normal, and Reference transform gizmo orientations for BOTH
/// Vehicle Parts (Mantlets, Cannons, Hatches, Cupolas, Add-ons, Stowage, Decals) AND Mesh Sub-Elements.
[HarmonyPatch]
internal static class TransformOrientation
{
    static readonly string[] SpaceNames = { "Global", "Local", "Plate", "Normal", "Ref" };
    static GizmoSpace currentSpace = GizmoSpace.Global;
    static Vector3? referenceDirWorld;

    // Crease / multi-plate candidate cycling & zero-alloc value-struct orientation caching
    static List<TransformOrientationMath.PlateCandidate> activeCandidates = new();
    static int plateCycleIndex;
    static Quaternion lastGizmoSyncedRot = Quaternion.identity;
    static bool hadGizmoSyncedRot;

    readonly record struct MeshOrientKey(GizmoSpace Space, IntPtr MeshPtr, MeshEditType SelectType,
        int SelVerts, int SelEdges, int SelFaces, int UndoCount, int SceneGen, int SelectionStamp,
        int Qx, int Qy, int Qz, int PlateCycleIndex);
    readonly record struct MeshCandKey(IntPtr MeshPtr, MeshEditType SelectType,
        int SelVerts, int SelEdges, int SelFaces, int UndoCount, int SceneGen, int SelectionStamp);
    readonly record struct PartOrientKey(GizmoSpace Space, int Session, int UndoCount, int SceneGen,
        int ActiveVuid, int Qx, int Qy, int Qz, int PartRotHash, int PlateCycleIndex);
    readonly record struct PartCandKey(int Session, int UndoCount, int SceneGen, int ActiveVuid, int Qx, int Qy, int Qz);

    static MeshOrientKey? cachedMeshOrientKey;
    static Quaternion cachedMeshOrientRot;
    static bool cachedMeshOrientValid;
    static MeshCandKey? cachedMeshCandKey;

    static PartOrientKey? cachedPartOrientKey;
    static Quaternion cachedPartOrientRot;
    static bool cachedPartOrientValid;
    static PartCandKey? cachedPartCandKey;

    static int partMapSession = -1, partMapUndo = -1, partMapGen = -1;
    static readonly Dictionary<int, VehicleObject> partByVuid = new();

    static void InvalidateOrientationCaches()
    {
        cachedMeshOrientKey = null;
        cachedMeshCandKey = null;
        cachedPartOrientKey = null;
        cachedPartCandKey = null;
        hasCachedRot = false;
    }

    static VehicleObject? FindPartCached(DesignEditor editor, int vuid, int undoCount, int sceneGen)
    {
        if (partMapSession != editor.Session || partMapUndo != undoCount || partMapGen != sceneGen)
        {
            partByVuid.Clear();
            foreach (var p in editor.AllParts())
                if (p != null) partByVuid[(int)p.VUID] = p;
            partMapSession = editor.Session;
            partMapUndo = undoCount;
            partMapGen = sceneGen;
        }
        return partByVuid.TryGetValue(vuid, out var obj) && obj != null ? obj : null;
    }

    // Blender-style X·X / Y·Y / Z·Z double-tap state
    static Key lastAxisKey = Key.None;
    static float lastAxisTapAt = -10f;
    static bool doubleTapFlipped;
    static IntPtr activeTransformPtr = IntPtr.Zero;
    static Quaternion cachedWorldRot = Quaternion.identity;
    static bool hasCachedRot;

    // Bottom-left HUD chip state (clicks strictly handled in TickHud())
    static Rect hudSpaceRect;
    static Rect hudCycleRect;
    static GUIStyle? hudStyle;

    internal static GizmoSpace CurrentSpace
    {
        get => currentSpace;
        set
        {
            currentSpace = value;
            doubleTapFlipped = false;
            InvalidateOrientationCaches();
        }
    }

    internal static bool IsNonGlobal => currentSpace != GizmoSpace.Global;
    internal static string CurrentLabel => SpaceNames[(int)currentSpace];
    internal static int CandidatePlateCount => activeCandidates.Count;
    internal static int ActivePlateIndex => activeCandidates.Count > 0 ? ((plateCycleIndex % activeCandidates.Count) + activeCandidates.Count) % activeCandidates.Count : 0;
    internal static float ActivePlateSlopeDeg => activeCandidates.Count > 0 ? activeCandidates[ActivePlateIndex].SlopeDegFromHorizontal : 0f;
    internal static bool PointerOverHud { get; private set; }

    internal static void CycleSpace()
    {
        // Cycle Global -> Plate -> Local -> Normal -> Ref so 1 click/press of Comma activates Plate Angle immediately
        currentSpace = currentSpace switch
        {
            GizmoSpace.Global => GizmoSpace.PlateAngle,
            GizmoSpace.PlateAngle => GizmoSpace.LocalPart,
            GizmoSpace.LocalPart => GizmoSpace.NormalOrEdge,
            GizmoSpace.NormalOrEdge => referenceDirWorld.HasValue ? GizmoSpace.Reference : GizmoSpace.Global,
            _ => GizmoSpace.Global,
        };
        doubleTapFlipped = false;
        InvalidateOrientationCaches();
        TryComputeOrientation(currentSpace, null, out _);
        string msg = currentSpace == GizmoSpace.PlateAngle && activeCandidates.Count > 0
            ? $"Transform Gizmo: Plate ({ActivePlateSlopeDeg:0.0}°)"
            : $"Transform Gizmo: {CurrentLabel}";
        DesignEditor.Instance?.Say(msg, 3);
        Hotkeys.Current?.RequestRedraw();
    }

    internal static void CyclePlateCandidate()
    {
        if (activeCandidates.Count <= 1) return;
        plateCycleIndex = (ActivePlateIndex + 1) % activeCandidates.Count;
        hasCachedRot = false;
        DesignEditor.Instance?.Say($"Plate Angle {ActivePlateIndex + 1}/{CandidatePlateCount} ({ActivePlateSlopeDeg:0.0}°)", 3);
        Hotkeys.Current?.RequestRedraw();
    }

    internal static void SetSpace(GizmoSpace space)
    {
        if (space == GizmoSpace.Reference && !referenceDirWorld.HasValue) return;
        currentSpace = space;
        doubleTapFlipped = false;
        InvalidateOrientationCaches();
        if (space == GizmoSpace.Global) activeCandidates.Clear();
        else TryComputeOrientation(currentSpace, null, out _);
        string msg = currentSpace == GizmoSpace.PlateAngle && activeCandidates.Count > 0
            ? $"Transform Gizmo: Plate ({ActivePlateSlopeDeg:0.0}°)"
            : $"Transform Gizmo: {CurrentLabel}";
        DesignEditor.Instance?.Say(msg, 3);
        Hotkeys.Current?.RequestRedraw();
    }

    internal static void ResetToGlobal()
    {
        currentSpace = GizmoSpace.Global;
        doubleTapFlipped = false;
        InvalidateOrientationCaches();
        activeCandidates.Clear();
        Hotkeys.Current?.RequestRedraw();
    }

    internal static void LeftEditor()
    {
        activeCandidates.Clear();
        activeTransformPtr = IntPtr.Zero;
        InvalidateOrientationCaches();
        partByVuid.Clear();
        partMapSession = partMapUndo = partMapGen = -1;
        PointerOverHud = false;
    }

    internal static void SetReferenceFrame(Vector3 normalOrDir)
    {
        if (normalOrDir.sqrMagnitude > 1e-8f)
        {
            referenceDirWorld = normalOrDir.normalized;
            InvalidateOrientationCaches();
        }
    }

    internal static void ClearReferenceFrame()
    {
        referenceDirWorld = null;
        if (currentSpace == GizmoSpace.Reference)
            currentSpace = GizmoSpace.Global;
        InvalidateOrientationCaches();
    }

    /// Public mirror of TransformOrientationMath.ComputeBasis for callers referencing TransformOrientation directly.
    public static NumMat ComputeBasis(Num primary, Num upHint) => TransformOrientationMath.ComputeBasis(primary, upHint);

    /// Resolves the active Gizmo Space world-space orthonormal axes `(X, Y, Z)` at `pivotWorld`
    /// for custom 3D viewport gizmos such as Pipe Studio 2.0.
    internal static bool TryGetWorldAxes(Vector3? pivotWorld, out Vector3 axisX, out Vector3 axisY, out Vector3 axisZ)
    {
        var space = EffectiveSpace();
        if (space == GizmoSpace.Global)
        {
            axisX = Vector3.right;
            axisY = Vector3.up;
            axisZ = Vector3.forward;
            return true;
        }
        if (TryComputeOrientation(space, pivotWorld, out Quaternion rot))
        {
            axisX = rot * Vector3.right;
            axisY = rot * Vector3.up;
            axisZ = rot * Vector3.forward;
            return true;
        }
        axisX = Vector3.right;
        axisY = Vector3.up;
        axisZ = Vector3.forward;
        return false;
    }

    static GizmoSpace EffectiveSpace()
    {
        if (!doubleTapFlipped) return currentSpace;
        return currentSpace switch
        {
            GizmoSpace.Global => GizmoSpace.PlateAngle,
            GizmoSpace.PlateAngle => GizmoSpace.Global,
            GizmoSpace.NormalOrEdge => GizmoSpace.Global,
            _ => GizmoSpace.Global,
        };
    }

    static bool HasMeshSubSelection(out PlateStructureEditor? editor)
    {
        editor = Hotkeys.Current;
        var mesh = editor?.meshEditor?.Mesh?.EditMesh;
        if (editor == null || mesh == null) return false;
        return mesh.selectedVertexCount + mesh.selectedEdgeCount + mesh.selectedFaceCount > 0;
    }

    static Num ToNum(Vector3 v) => new(v.x, v.y, v.z);
    static Vector3 ToUnity(Num v) => new(v.X, v.Y, v.Z);

    static Quaternion BasisToQuaternion(NumMat m)
    {
        Vector3 up = new(m.M21, m.M22, m.M23);
        Vector3 fwd = new(m.M31, m.M32, m.M33);
        if (up.sqrMagnitude < 1e-8f || fwd.sqrMagnitude < 1e-8f) return Quaternion.identity;
        return Quaternion.LookRotation(fwd.normalized, up.normalized);
    }

    static PlateStructure? StructureOf(VehicleObject obj)
    {
        foreach (var c in DesignEditor.Each(obj.Components))
            if (c?.TryCast<PlateStructure>() is { Mesh: { EditMesh: not null } } ps) return ps;
        return null;
    }

    static Matrix4x4 StructureMatrix(PlateStructure ps)
    {
        Vector3 o = ps.StructureToWorldSpace(Vector3.zero);
        Vector3 ex = ps.StructureToWorldSpace(Vector3.right) - o;
        Vector3 ey = ps.StructureToWorldSpace(Vector3.up) - o;
        Vector3 ez = ps.StructureToWorldSpace(Vector3.forward) - o;
        return new Matrix4x4(
            new Vector4(ex.x, ex.y, ex.z, 0f),
            new Vector4(ey.x, ey.y, ey.z, 0f),
            new Vector4(ez.x, ez.y, ez.z, 0f),
            new Vector4(o.x, o.y, o.z, 1f));
    }

    /// Resolves the host armour plate face and average corner thickness for a selected vehicle part
    /// (used by Fit Cutter Box for Part and Plate-Angle widgets).
    internal static bool TryResolveHostPlateForPart(
        int partVuid,
        out Vector3 platePointWorld,
        out Vector3 plateNormalWorld,
        out float plateThicknessMm,
        out int hostPartVuid)
    {
        platePointWorld = Vector3.zero;
        plateNormalWorld = Vector3.up;
        plateThicknessMm = 20f;
        hostPartVuid = -1;

        if (DesignEditor.Instance is not { IsReady: true } editor) return false;
        VehicleObject? targetObj = null;
        var allParts = editor.AllParts();
        foreach (var p in allParts)
            if (p != null && (int)p.VUID == partVuid) { targetObj = p; break; }
        if (targetObj == null) return false;

        var cands = CollectHostPlatesForPart(editor, targetObj, targetObj.transform.position, out var hostMeshes);
        if (cands.Count == 0) return false;

        var best = cands[0];
        platePointWorld = ToUnity(best.OriginWorld);
        plateNormalWorld = ToUnity(best.NormalWorld).normalized;
        hostPartVuid = best.SourcePartVuid;

        if (hostMeshes.TryGetValue(best.SourcePartVuid, out var editMesh) && best.FaceIndex >= 0 && best.FaceIndex < editMesh.faces.Count)
        {
            var face = editMesh.faces[best.FaceIndex];
            if (face != null && face.vertexCount >= 3)
            {
                float sum = 0f;
                int cnt = 0;
                var loop = face.firstLoop;
                for (int k = 0; k < face.vertexCount && loop != null; k++, loop = loop.next)
                {
                    if (loop.thickness > 0) { sum += loop.thickness; cnt++; }
                }
                if (cnt > 0) plateThicknessMm = sum / cnt;
            }
        }
        return true;
    }

    static List<TransformOrientationMath.PlateCandidate> CollectHostPlatesForPart(
        DesignEditor editor,
        VehicleObject activePart,
        Vector3 pivotWorld,
        out Dictionary<int, EditMesh> hostMeshes)
    {
        hostMeshes = new();
        var raw = new List<TransformOrientationMath.PlateCandidate>();
        var selectedSet = new HashSet<int>(editor.SelectedParts());
        var hostList = new List<(VehicleObject Obj, PlateStructure Struct, bool IsParent)>();
        var seenPtrs = new HashSet<IntPtr>();

        // 1. Prioritize parent chain PlateStructure(s)
        var curT = activePart.GetComponent<VehicleTransform>()?.Parent;
        while (curT != null)
        {
            if (curT.VehicleObject is { } pObj && !selectedSet.Contains((int)pObj.VUID)
                && StructureOf(pObj) is { } pps && seenPtrs.Add(pps.Pointer))
            {
                hostList.Add((pObj, pps, true));
            }
            curT = curT.Parent;
        }

        // 2. Include any other non-selected PlateStructure whose bounds are within 0.65 m of pivotWorld
        foreach (var p in editor.AllParts())
        {
            if (p == null || selectedSet.Contains((int)p.VUID)) continue;
            if (StructureOf(p) is not { } ps || !seenPtrs.Add(ps.Pointer)) continue;
            var b = ps.Mesh.LocalBounds;
            Vector3 centerW = ps.StructureToWorldSpace(b.center);
            float maxExt = b.extents.magnitude + 0.65f;
            if ((centerW - pivotWorld).sqrMagnitude <= maxExt * maxExt)
                hostList.Add((p, ps, false));
        }

        Num pivotN = ToNum(pivotWorld);
        float bestDistSq = float.PositiveInfinity;

        foreach (var (obj, ps, isParent) in hostList)
        {
            var mesh = ps.Mesh?.EditMesh;
            if (mesh == null || mesh.faces.Count == 0) continue;
            int srcVuid = (int)obj.VUID;
            hostMeshes[srcVuid] = mesh;
            var ltw = StructureMatrix(ps);

            var faces = mesh.faces;
            for (int f = 0; f < faces.Count; f++)
            {
                var face = faces[f];
                if (face == null || face.HasFlag(ElementFlags.Delete) || face.vertexCount < 3) continue;
                var corners = new Num[face.vertexCount];
                var loop = face.firstLoop;
                Num center = Num.Zero;
                bool ok = true;
                for (int k = 0; k < face.vertexCount; k++, loop = loop?.next)
                {
                    if (loop?.vertex == null) { ok = false; break; }
                    Vector3 w = ltw.MultiplyPoint3x4(loop.vertex.position);
                    corners[k] = ToNum(w);
                    center += corners[k];
                }
                if (!ok) continue;
                center /= face.vertexCount;

                Num n = HoleRing.Normal(corners);
                if (n.LengthSquared() < 1e-10f) continue;
                n = Num.Normalize(n);

                float dSq = TransformOrientationMath.PointToPolygonDistanceSq(pivotN, corners);
                // Slight preference for direct parent structure when distances tie
                float weighted = isParent ? dSq * 0.92f : dSq;
                if (weighted < bestDistSq) bestDistSq = weighted;
                if (dSq <= 0.55f * 0.55f)
                {
                    raw.Add(new TransformOrientationMath.PlateCandidate(
                        n, center, TransformOrientationMath.SlopeFromHorizontalDeg(n), weighted, srcVuid, f, corners));
                }
            }
        }

        if (raw.Count == 0) return raw;
        float maxAllowed = MathF.Pow(MathF.Sqrt(bestDistSq) + 0.12f, 2f);
        var nearby = raw.Where(c => c.DistanceSq <= maxAllowed).ToList();
        return TransformOrientationMath.ClusterDistinctPlates(nearby, minAngleDeg: 1.5f);
    }

    static List<TransformOrientationMath.PlateCandidate> CollectMeshPlateCandidates(PlateStructureEditor editor)
    {
        var raw = new List<TransformOrientationMath.PlateCandidate>();
        var meshEditor = editor.meshEditor;
        var mesh = meshEditor?.Mesh?.EditMesh;
        if (meshEditor == null || mesh == null || !MeshSelection.TryMeshFrame(editor, out var frame)) return raw;

        int srcVuid = editor.Component?.VehicleObject is { } vo ? (int)vo.VUID : -1;
        var selVerts = new HashSet<IntPtr>();
        var selEdges = new HashSet<IntPtr>();
        var mode = meshEditor.SelectType;

        if (mode == MeshEditType.Vertex)
        {
            var verts = mesh.vertices;
            for (int i = 0; i < verts.Count; i++)
                if (verts[i] != null && verts[i].HasFlag(ElementFlags.Selected)) selVerts.Add(verts[i].Pointer);
        }
        else if (mode == MeshEditType.Edge)
        {
            var edges = mesh.edges;
            for (int i = 0; i < edges.Count; i++)
                if (edges[i] != null && edges[i].HasFlag(ElementFlags.Selected)) selEdges.Add(edges[i].Pointer);
        }

        var faces = mesh.faces;
        for (int f = 0; f < faces.Count; f++)
        {
            var face = faces[f];
            if (face == null || face.HasFlag(ElementFlags.Delete) || face.vertexCount < 3) continue;

            bool include = false;
            if (mode == MeshEditType.Face)
            {
                include = face.HasFlag(ElementFlags.Selected);
            }
            else if (mode == MeshEditType.Edge && selEdges.Count > 0)
            {
                var l = face.firstLoop;
                for (int k = 0; k < face.vertexCount && l != null; k++, l = l.next)
                    if (l.edge != null && selEdges.Contains(l.edge.Pointer)) { include = true; break; }
            }
            else if (selVerts.Count > 0)
            {
                var l = face.firstLoop;
                for (int k = 0; k < face.vertexCount && l != null; k++, l = l.next)
                    if (l.vertex != null && selVerts.Contains(l.vertex.Pointer)) { include = true; break; }
            }
            if (!include) continue;

            var corners = new Num[face.vertexCount];
            var loop = face.firstLoop;
            Num center = Num.Zero;
            bool ok = true;
            for (int k = 0; k < face.vertexCount; k++, loop = loop?.next)
            {
                if (loop?.vertex == null) { ok = false; break; }
                corners[k] = ToNum(frame.MultiplyPoint3x4(loop.vertex.position));
                center += corners[k];
            }
            if (!ok) continue;
            center /= face.vertexCount;

            Num n = HoleRing.Normal(corners);
            if (n.LengthSquared() < 1e-10f) continue;
            n = Num.Normalize(n);
            raw.Add(new TransformOrientationMath.PlateCandidate(
                n, center, TransformOrientationMath.SlopeFromHorizontalDeg(n), f * 1e-6f, srcVuid, f, corners));
        }

        return TransformOrientationMath.ClusterDistinctPlates(raw, minAngleDeg: 1.5f);
    }

    static bool TryComputeOrientation(GizmoSpace space, Vector3? selectionCentreWorld, out Quaternion worldRot)
    {
        worldRot = Quaternion.identity;
        if (space == GizmoSpace.Global) return false;

        if (space == GizmoSpace.Reference)
        {
            if (!referenceDirWorld.HasValue) return false;
            var basis = TransformOrientationMath.ComputePlateBasis(ToNum(referenceDirWorld.Value), Num.UnitY, Num.UnitZ);
            worldRot = BasisToQuaternion(basis);
            return true;
        }

        // Branch 1: Mesh sub-element editing active
        int undoCount = DesignEditor.Instance?.Core?.Editor?.ops?.UndoCount ?? -1;
        int sceneGen = VehicleSceneCache.Generation;

        if (HasMeshSubSelection(out var meshEditor) && meshEditor != null && MeshSelection.TryMeshFrame(meshEditor, out var frame))
        {
            var mesh = meshEditor.meshEditor.Mesh.EditMesh;
            var selType = meshEditor.meshEditor.SelectType;
            var c = selectionCentreWorld ?? Vector3.zero;
            int qx = (int)MathF.Round(c.x * 10000f);
            int qy = (int)MathF.Round(c.y * 10000f);
            int qz = (int)MathF.Round(c.z * 10000f);
            var orientKey = new MeshOrientKey(space, mesh.Pointer, selType,
                mesh.selectedVertexCount, mesh.selectedEdgeCount, mesh.selectedFaceCount,
                undoCount, sceneGen, MeshSelection.SelectionStamp, qx, qy, qz, plateCycleIndex);
            if (cachedMeshOrientKey is { } prevM && prevM.Equals(orientKey))
            {
                worldRot = cachedMeshOrientRot;
                return cachedMeshOrientValid;
            }

            Vector3 partUp = new(frame.m01, frame.m11, frame.m21);
            Vector3 partFwd = new(frame.m02, frame.m12, frame.m22);
            if (partUp.sqrMagnitude < 1e-8f || partFwd.sqrMagnitude < 1e-8f)
            {
                cachedMeshOrientKey = orientKey;
                cachedMeshOrientValid = false;
                return false;
            }

            bool ok;
            if (space == GizmoSpace.LocalPart)
            {
                worldRot = Quaternion.LookRotation(partFwd.normalized, partUp.normalized);
                ok = true;
            }
            else if (space == GizmoSpace.PlateAngle)
            {
                var candKey = new MeshCandKey(mesh.Pointer, selType,
                    mesh.selectedVertexCount, mesh.selectedEdgeCount, mesh.selectedFaceCount,
                    undoCount, sceneGen, MeshSelection.SelectionStamp);
                if (cachedMeshCandKey is not { } prevC || !prevC.Equals(candKey))
                {
                    cachedMeshCandKey = candKey;
                    cachedPartCandKey = null;
                    activeCandidates = CollectMeshPlateCandidates(meshEditor);
                    if (plateCycleIndex >= activeCandidates.Count) plateCycleIndex = 0;
                }
                if (activeCandidates.Count == 0)
                {
                    worldRot = Quaternion.LookRotation(partFwd.normalized, partUp.normalized);
                }
                else
                {
                    var cand = activeCandidates[ActivePlateIndex];
                    var basis = TransformOrientationMath.ComputePlateBasis(cand.NormalWorld, ToNum(partUp), ToNum(partFwd));
                    worldRot = BasisToQuaternion(basis);
                }
                ok = true;
            }
            else
            {
                ok = TryComputeMeshNormalOrEdge(meshEditor, frame, partUp, partFwd, out worldRot);
            }

            cachedMeshOrientKey = orientKey;
            cachedMeshOrientRot = worldRot;
            cachedMeshOrientValid = ok;
            return ok;
        }

        // Branch 2: Vehicle Part selection mode (Mantlets, Cannons, Hatches, Cupolas, Add-ons, Stowage, Decals)
        if (DesignEditor.Instance is not { IsReady: true } editor) return false;
        var picked = editor.SelectedParts();
        if (picked.Count == 0) return false;
        int activeVuid = picked[^1];
        var activePart = FindPartCached(editor, activeVuid, undoCount, sceneGen);
        if (activePart == null) return false;

        Vector3 pivot = selectionCentreWorld ?? activePart.transform.position;
        var partRot = activePart.transform.rotation;
        int rotHash = HashCode.Combine(
            (int)MathF.Round(partRot.x * 10000f),
            (int)MathF.Round(partRot.y * 10000f),
            (int)MathF.Round(partRot.z * 10000f),
            (int)MathF.Round(partRot.w * 10000f));
        int px = (int)MathF.Round(pivot.x * 1000f);
        int py = (int)MathF.Round(pivot.y * 1000f);
        int pz = (int)MathF.Round(pivot.z * 1000f);
        var partKey = new PartOrientKey(space, editor.Session, undoCount, sceneGen, activeVuid, px, py, pz, rotHash, plateCycleIndex);
        if (cachedPartOrientKey is { } prevP && prevP.Equals(partKey))
        {
            worldRot = cachedPartOrientRot;
            return cachedPartOrientValid;
        }

        bool partOk = false;
        if (space == GizmoSpace.LocalPart)
        {
            worldRot = partRot;
            partOk = true;
        }
        else if (space == GizmoSpace.PlateAngle || space == GizmoSpace.NormalOrEdge)
        {
            var candKey = new PartCandKey(editor.Session, undoCount, sceneGen, activeVuid, px, py, pz);
            if (cachedPartCandKey is not { } prevPC || !prevPC.Equals(candKey))
            {
                cachedPartCandKey = candKey;
                cachedMeshCandKey = null;
                activeCandidates = CollectHostPlatesForPart(editor, activePart, pivot, out _);
                if (plateCycleIndex >= activeCandidates.Count) plateCycleIndex = 0;
            }
            if (activeCandidates.Count == 0)
            {
                worldRot = partRot;
            }
            else
            {
                var cand = activeCandidates[ActivePlateIndex];
                var basis = TransformOrientationMath.ComputePlateBasis(cand.NormalWorld, Num.UnitY, ToNum(activePart.transform.forward));
                worldRot = BasisToQuaternion(basis);
            }
            partOk = true;
        }

        cachedPartOrientKey = partKey;
        cachedPartOrientRot = worldRot;
        cachedPartOrientValid = partOk;
        return partOk;
    }

    static bool TryComputeMeshNormalOrEdge(PlateStructureEditor editor, Matrix4x4 frame, Vector3 partUp, Vector3 partFwd, out Quaternion worldRot)
    {
        var meshEditor = editor.meshEditor;
        var mesh = meshEditor?.Mesh?.EditMesh;
        if (meshEditor == null || mesh == null)
        {
            worldRot = Quaternion.LookRotation(partFwd.normalized, partUp.normalized);
            return true;
        }

        Vector3 primaryWorld = Vector3.zero;
        if (meshEditor.SelectType == MeshEditType.Face)
        {
            Vector3 nSum = Vector3.zero;
            int count = 0;
            var faces = mesh.faces;
            for (int i = 0; i < faces.Count; i++)
            {
                var f = faces[i];
                if (f == null || !f.HasFlag(ElementFlags.Selected)) continue;
                var nLocal = HoleRing.Normal(HoleQuality.Corners(f));
                if (nLocal.LengthSquared() > 1e-10f)
                {
                    nSum += frame.MultiplyVector(new Vector3(nLocal.X, nLocal.Y, nLocal.Z)).normalized;
                    count++;
                }
            }
            if (count > 0 && nSum.sqrMagnitude > 1e-8f) primaryWorld = nSum.normalized;
        }
        else if (meshEditor.SelectType == MeshEditType.Edge)
        {
            Vector3 dirSum = Vector3.zero;
            var edges = mesh.edges;
            for (int i = 0; i < edges.Count; i++)
            {
                var ed = edges[i];
                if (ed == null || !ed.HasFlag(ElementFlags.Selected) || ed.v0 == null || ed.v1 == null) continue;
                Vector3 d = frame.MultiplyVector(ed.v1.position - ed.v0.position);
                if (d.sqrMagnitude > 1e-10f)
                {
                    d.Normalize();
                    if (dirSum.sqrMagnitude > 1e-8f && Vector3.Dot(dirSum, d) < 0f) d = -d;
                    dirSum += d;
                }
            }
            if (dirSum.sqrMagnitude > 1e-8f) primaryWorld = dirSum.normalized;
        }

        if (primaryWorld.sqrMagnitude < 1e-8f)
        {
            var selPtrs = new HashSet<IntPtr>();
            var verts = mesh.vertices;
            for (int i = 0; i < verts.Count; i++)
                if (verts[i] != null && verts[i].HasFlag(ElementFlags.Selected)) selPtrs.Add(verts[i].Pointer);
            if (selPtrs.Count > 0)
            {
                Vector3 nSum = Vector3.zero;
                var faces = mesh.faces;
                for (int i = 0; i < faces.Count; i++)
                {
                    var f = faces[i];
                    if (f == null) continue;
                    bool touches = false;
                    var loop = f.firstLoop;
                    for (int k = 0; k < f.vertexCount && loop != null; k++, loop = loop.next)
                        if (loop.vertex != null && selPtrs.Contains(loop.vertex.Pointer)) { touches = true; break; }
                    if (!touches) continue;
                    var nLocal = HoleRing.Normal(HoleQuality.Corners(f));
                    if (nLocal.LengthSquared() > 1e-10f)
                        nSum += frame.MultiplyVector(new Vector3(nLocal.X, nLocal.Y, nLocal.Z)).normalized;
                }
                if (nSum.sqrMagnitude > 1e-8f) primaryWorld = nSum.normalized;
            }
        }

        if (primaryWorld.sqrMagnitude < 1e-8f)
        {
            worldRot = Quaternion.LookRotation(partFwd.normalized, partUp.normalized);
            return true;
        }

        var basisN = TransformOrientationMath.ComputeBasis(ToNum(primaryWorld), ToNum(partUp.normalized));
        worldRot = BasisToQuaternion(basisN);
        return true;
    }

    static void PollDoubleTapAxis()
    {
        if (Keyboard.current is not { } kb || MeshTools.Typing()) return;
        Key pressed = Key.None;
        if (kb.xKey.wasPressedThisFrame) pressed = Key.X;
        else if (kb.yKey.wasPressedThisFrame) pressed = Key.Y;
        else if (kb.zKey.wasPressedThisFrame) pressed = Key.Z;
        if (pressed == Key.None) return;

        float now = Time.unscaledTime;
        if (pressed == lastAxisKey && now - lastAxisTapAt <= 0.45f)
        {
            doubleTapFlipped = !doubleTapFlipped;
            hasCachedRot = false;
            lastAxisKey = Key.None;
            lastAxisTapAt = -10f;
            DesignEditor.Instance?.Say($"Axis Lock: {SpaceNames[(int)EffectiveSpace()]}", 2);
        }
        else
        {
            lastAxisKey = pressed;
            lastAxisTapAt = now;
        }
    }

    static Matrix4x4 ComputeAxisProjection(Matrix4x4 space, Matrix4x4 spaceInv, ConstraintMode mode)
    {
        if ((mode & ConstraintMode.Apply) == 0)
            return Matrix4x4.identity;
        var diag = Matrix4x4.zero;
        diag.m00 = (mode & ConstraintMode.Axis0) != 0 ? 1f : 0f;
        diag.m11 = (mode & ConstraintMode.Axis1) != 0 ? 1f : 0f;
        diag.m22 = (mode & ConstraintMode.Axis2) != 0 ? 1f : 0f;
        diag.m33 = 1f;
        return space * diag * spaceInv;
    }

    static void ApplyTransformConstrain(Transformation? op, MeshGeometryEditOp? meshOp = null, Vector3? pivotHint = null, bool isNewOp = true, bool logOnce = false)
    {
        if (isNewOp)
        {
            doubleTapFlipped = false;
            hasCachedRot = false;
        }
        var space = EffectiveSpace();
        if (space == GizmoSpace.Global)
        {
            if (doubleTapFlipped && op != null)
            {
                op.inputMatrix = Matrix4x4.identity;
                op.inputMatrixInverse = Matrix4x4.identity;
                op.constrainMatrix = ComputeAxisProjection(Matrix4x4.identity, Matrix4x4.identity, op.ConstraintMode);
            }
            return;
        }
        if (!hasCachedRot)
        {
            if (TryComputeOrientation(space, pivotHint, out var rot))
            {
                cachedWorldRot = rot;
                hasCachedRot = true;
            }
        }
        if (!hasCachedRot) return;

        var r = Matrix4x4.Rotate(cachedWorldRot);
        var rInv = Matrix4x4.Rotate(Quaternion.Inverse(cachedWorldRot));
        if (op == null) return;

        activeTransformPtr = op.Pointer;
        op.inputMatrix = r;
        op.inputMatrixInverse = rInv;
        op.constrainMatrix = ComputeAxisProjection(r, rInv, op.ConstraintMode);
        if (logOnce)
            Plugin.ModLog.LogInfo($"Transform orientation: {SpaceNames[(int)space]} applied (euler={cachedWorldRot.eulerAngles}, mode={op.ConstraintMode})");
    }

    // ---------- Harmony Hooks (Part + Mesh Widgets & Operations) ----------

    // Hook 1: Rotate visual 3D gizmo arrows for BOTH Vehicle Parts and Mesh Sub-Elements
    [HarmonyPrefix, HarmonyPatch(typeof(TransformGizmoHandle), nameof(TransformGizmoHandle.Draw))]
    static void AlignGizmoHandle(Vector3 selectionCentre, ref Quaternion quaternion, out bool __state)
    {
        __state = false;
        Quaternion aligned = quaternion;
        bool changed = false;
        Ui.Guard("Transform orientation gizmo", () =>
        {
            var space = EffectiveSpace();
            if (space == GizmoSpace.Global) return;
            if (TryComputeOrientation(space, selectionCentre, out var rot))
            {
                aligned = rot;
                changed = true;
            }
        });
        if (changed)
        {
            quaternion = aligned;
            if (!hadGizmoSyncedRot || Quaternion.Angle(lastGizmoSyncedRot, aligned) > 0.05f)
            {
                lastGizmoSyncedRot = aligned;
                hadGizmoSyncedRot = true;
                __state = true;
            }
        }
    }

    // Sprocket runs with Physics.autoSyncTransforms = false; sync gizmo colliders whenever rotation changes!
    [HarmonyPostfix, HarmonyPatch(typeof(TransformGizmoHandle), nameof(TransformGizmoHandle.Draw))]
    static void SyncGizmoHandleColliders(bool __state)
    {
        if (__state) Ui.Guard("Transform orientation collider sync", Physics.SyncTransforms);
    }

    // Hook 2A: Mesh sub-element transforms (Initiate + SetupTranslate/Rotate/Resize + Update!)
    // Set InputMatrix/InputMatrixInverse AND Transformation's inputMatrix/inputMatrixInverse/constrainMatrix!
    [HarmonyPostfix, HarmonyPatch(typeof(MeshGeometryEditOp), nameof(MeshGeometryEditOp.Initiate))]
    static void AlignMeshOpStart(MeshGeometryEditOp __instance) =>
        Ui.Guard("Transform orientation mesh start", () => ApplyTransformConstrain(__instance.transformation, __instance, isNewOp: true, logOnce: true));

    [HarmonyPostfix, HarmonyPatch(typeof(MeshGeometryEditOp), nameof(MeshGeometryEditOp.SetupTranslate))]
    static void AlignMeshOpTranslate(MeshGeometryEditOp __instance, Transformation t) =>
        Ui.Guard("Transform orientation mesh translate", () => ApplyTransformConstrain(t, __instance, isNewOp: true, logOnce: true));

    [HarmonyPostfix, HarmonyPatch(typeof(MeshGeometryEditOp), nameof(MeshGeometryEditOp.SetupRotate))]
    static void AlignMeshOpRotate(MeshGeometryEditOp __instance, Transformation t) =>
        Ui.Guard("Transform orientation mesh rotate", () => ApplyTransformConstrain(t, __instance, isNewOp: true, logOnce: true));

    [HarmonyPostfix, HarmonyPatch(typeof(MeshGeometryEditOp), nameof(MeshGeometryEditOp.SetupResize))]
    static void AlignMeshOpResize(MeshGeometryEditOp __instance, Transformation t) =>
        Ui.Guard("Transform orientation mesh resize", () => ApplyTransformConstrain(t, __instance, isNewOp: true, logOnce: true));

    [HarmonyPrefix, HarmonyPatch(typeof(MeshGeometryEditOp), nameof(MeshGeometryEditOp.Update))]
    static void AlignMeshOpUpdate(MeshGeometryEditOp __instance) =>
        Ui.Guard("Transform orientation mesh update", () =>
        {
            if (__instance.transformation is { } t)
            {
                bool isNew = t.Pointer != activeTransformPtr;
                ApplyTransformConstrain(t, __instance, isNewOp: isNew, logOnce: isNew);
            }
        });

    // Hook 2B: Vehicle Part transforms (Mantlets, Cannons, Hatches, Cupolas, Add-ons, Stowage, Decals)
    [HarmonyPostfix, HarmonyPatch(typeof(TransformOperation), nameof(TransformOperation.Initiate))]
    static void AlignPartOpInitiate(TransformOperation __instance) =>
        Ui.Guard("Transform orientation part initiate", () => ApplyTransformConstrain(__instance.transformation, null, isNewOp: true, logOnce: true));

    [HarmonyPostfix, HarmonyPatch(typeof(TransformOperation), nameof(TransformOperation.SetupTranslate))]
    static void AlignPartOpTranslate(Transformation t) =>
        Ui.Guard("Transform orientation part translate", () => ApplyTransformConstrain(t, null, isNewOp: true, logOnce: true));

    [HarmonyPostfix, HarmonyPatch(typeof(TransformOperation), nameof(TransformOperation.SetupRotate))]
    static void AlignPartOpRotate(Transformation t) =>
        Ui.Guard("Transform orientation part rotate", () => ApplyTransformConstrain(t, null, isNewOp: true, logOnce: true));

    [HarmonyPostfix, HarmonyPatch(typeof(TransformOperation), nameof(TransformOperation.SetupResize))]
    static void AlignPartOpResize(Transformation t) =>
        Ui.Guard("Transform orientation part resize", () => ApplyTransformConstrain(t, null, isNewOp: true, logOnce: true));

    [HarmonyPrefix, HarmonyPatch(typeof(TransformOperation), nameof(TransformOperation.Update))]
    static void AlignPartOpUpdate(TransformOperation __instance) =>
        Ui.Guard("Transform orientation part update", () =>
        {
            if (__instance.transformation is { } t)
            {
                bool isNew = t.Pointer != activeTransformPtr;
                ApplyTransformConstrain(t, null, isNewOp: isNew, logOnce: isNew);
            }
        });

    // Hook 3: Keep inputMatrix + projection constrainMatrix locked across frame updates & handle X·X / Y·Y / Z·Z double-tap
    [HarmonyPrefix, HarmonyPatch(typeof(Transformation), nameof(Transformation.Update))]
    static void AlignOpUpdate(Transformation __instance) => Ui.Guard("Transform orientation update", () =>
    {
        if (__instance.Pointer != activeTransformPtr) return;
        PollDoubleTapAxis();
        ApplyTransformConstrain(__instance, null, isNewOp: false);
    });

    // ---------- Bottom-Left Gizmo HUD Chip & 3D Reference Face Outline ----------

    static bool HudVisible() =>
        DesignEditor.Instance?.IsReady == true
        && !PhotoShot.Capturing
        && !DrawingSheet.Capturing
        && !ObjTransfer.BlocksInput
        && !EditorModal.BlocksInput;

    /// Strictly handles hover + LMB/RMB clicks on the bottom-left Gizmo HUD chip in Update() (never OnGUI!).
    internal static void TickHud()
    {
        PointerOverHud = false;
        if (ViewportToolbar.IsActiveAndVisible || !HudVisible() || Mouse.current is not { } mouse) return;

        var mp = mouse.position.ReadValue();
        var guiPos = new Vector2(mp.x, Screen.height - mp.y);

        if (hudSpaceRect.width > 0f && hudSpaceRect.Contains(guiPos))
        {
            PointerOverHud = true;
            InputShield.Claim();
            if (mouse.leftButton.wasPressedThisFrame) CycleSpace();
            else if (mouse.rightButton.wasPressedThisFrame && currentSpace != GizmoSpace.Global)
            {
                ResetToGlobal();
                DesignEditor.Instance?.Say("Transform Gizmo: Global", 2);
            }
            return;
        }

        if (hudCycleRect.width > 0f && hudCycleRect.Contains(guiPos))
        {
            PointerOverHud = true;
            InputShield.Claim();
            if (mouse.leftButton.wasPressedThisFrame) CyclePlateCandidate();
        }
    }

    /// Renders (1) 3D Amber reference plate face outline + 80 mm normal tick when PlateAngle is active, and
    /// (2) compact Battle-Editor bottom-left Gizmo chip beside Sprocket's transform bar.
    internal static void DrawOverlay()
    {
        if (Event.current?.type != EventType.Repaint) return;
        if (!HudVisible())
        {
            hudSpaceRect = default;
            hudCycleRect = default;
            return;
        }

        // 1. 3D Reference Face Outline + 80 mm surface normal tick when PlateAngle is active
        if (EffectiveSpace() == GizmoSpace.PlateAngle && activeCandidates.Count > 0 && Camera.main is { } cam)
        {
            var cand = activeCandidates[ActivePlateIndex];
            if (cand.FaceCornersWorld is { Length: >= 3 } corners)
            {
                var pts = new List<Vector3>(corners.Length + 2);
                var edges = new List<int[]>(corners.Length + 1);
                for (int i = 0; i < corners.Length; i++)
                {
                    pts.Add(ToUnity(corners[i]));
                    edges.Add(new[] { i, (i + 1) % corners.Length });
                }
                int cIdx = pts.Count;
                Vector3 origin = ToUnity(cand.OriginWorld);
                Vector3 tip = origin + ToUnity(cand.NormalWorld).normalized * 0.08f; // 80 mm normal tick
                pts.Add(origin);
                pts.Add(tip);
                edges.Add(new[] { cIdx, cIdx + 1 });
                GeometryPreview.DrawWire(cam, pts, edges, Matrix4x4.identity, new Color(SprocketGlTheme.Amber.r, SprocketGlTheme.Amber.g, SprocketGlTheme.Amber.b, 0.78f));
            }
        }

        // 2. Compact Battle-Editor bottom-left Gizmo HUD chip (hidden when native Bottom Viewport Toolbar is active)
        if (ViewportToolbar.IsActiveAndVisible)
        {
            hudSpaceRect = default;
            hudCycleRect = default;
            return;
        }

        hudStyle ??= new GUIStyle(GUI.skin.label)
        {
            fontSize = 11,
            fontStyle = FontStyle.Bold,
            alignment = TextAnchor.MiddleCenter,
            wordWrap = false,
            normal = { textColor = SprocketGlTheme.Ink },
        };

        string mainLabel = currentSpace == GizmoSpace.PlateAngle && activeCandidates.Count > 0
            ? $"Gizmo: Plate {ActivePlateSlopeDeg:0.#}°"
            : $"Gizmo: {CurrentLabel}";
        float mainW = Math.Max(104f, hudStyle.CalcSize(new GUIContent(mainLabel)).x + 18f);
        float chipY = Math.Max(8f, Screen.height - 134f);
        hudSpaceRect = new Rect(248f, chipY, mainW, 24f);

        bool showCycle = currentSpace == GizmoSpace.PlateAngle && activeCandidates.Count > 1;
        string cycleLabel = showCycle ? $"{ActivePlateIndex + 1}/{CandidatePlateCount} ↻" : "";
        hudCycleRect = showCycle ? new Rect(hudSpaceRect.xMax + 4f, chipY, 52f, 24f) : default;

        Vector2 guiMouse = Mouse.current is { } m
            ? new Vector2(m.position.ReadValue().x, Screen.height - m.position.ReadValue().y)
            : new Vector2(-1000f, -1000f);

        if (SprocketGlTheme.EnsureMaterial())
        {
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    bool mainHov = hudSpaceRect.Contains(guiMouse);
                    bool activeAccent = currentSpace != GizmoSpace.Global;
                    SprocketGlTheme.DrawQuad(hudSpaceRect, mainHov ? SprocketGlTheme.Hover : SprocketGlTheme.Back);
                    if (activeAccent)
                        SprocketGlTheme.DrawQuad(new Rect(hudSpaceRect.x + 1f, hudSpaceRect.y + 1f, hudSpaceRect.width - 2f, 2f), SprocketGlTheme.Amber);
                    SprocketGlTheme.DrawRectOutline(hudSpaceRect, (mainHov || activeAccent) ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);

                    if (showCycle)
                    {
                        bool cycHov = hudCycleRect.Contains(guiMouse);
                        SprocketGlTheme.DrawQuad(hudCycleRect, cycHov ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
                        SprocketGlTheme.DrawRectOutline(hudCycleRect, cycHov ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);
                    }
                }
            }
            finally { GL.PopMatrix(); }
        }

        SprocketGlTheme.WithCleanGuiColor(() =>
        {
            GUI.Label(hudSpaceRect, mainLabel, hudStyle);
            if (showCycle) GUI.Label(hudCycleRect, cycleLabel, hudStyle);
        });
    }
}
#endif
