using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Num = System.Numerics.Vector3;
using NumQuat = System.Numerics.Quaternion;
using NumMat = System.Numerics.Matrix4x4;

#if !NET8_0_OR_GREATER
using Sprocket.MeshEditing;
using Sprocket.PlateMesh;
using Sprocket.Vehicles;
using Sprocket.Vehicles.PlateStructures;
using Sprocket.Vehicles.PlateStructures.Design;
using UnityEngine;
using UnityEngine.InputSystem;
#endif

namespace SprocketQoL;

public enum ShrinkwrapMode
{
    NearestSurface = 0,
    VertexNormal = 1,
    AxisY = 2,
    AxisX = 3,
    AxisZ = 4,
}

/// Pure System.Numerics geometry math for Shrinkwrap (#12) and Flush-Mount (#11).
/// Public static so SprocketQoL.Tests can link and unit-test offline without UnityEngine.
public static class SurfaceConformMath
{
    /// Exact closest point on triangle ABC to point P (Ericson Voronoi-region test).
    public static Num ClosestPointOnTriangle(Num p, Num a, Num b, Num c)
    {
        var ab = b - a;
        var ac = c - a;
        var ap = p - a;

        float d1 = Num.Dot(ab, ap);
        float d2 = Num.Dot(ac, ap);
        if (d1 <= 0f && d2 <= 0f) return a;

        var bp = p - b;
        float d3 = Num.Dot(ab, bp);
        float d4 = Num.Dot(ac, bp);
        if (d3 >= 0f && d4 <= d3) return b;

        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0f && d1 >= 0f && d3 <= 0f)
        {
            float v = d1 / (d1 - d3);
            return a + ab * v;
        }

        var cp = p - c;
        float d5 = Num.Dot(ab, cp);
        float d6 = Num.Dot(ac, cp);
        if (d6 >= 0f && d5 <= d6) return c;

        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0f && d2 >= 0f && d6 <= 0f)
        {
            float w = d2 / (d2 - d6);
            return a + ac * w;
        }

        float va = d3 * d6 - d5 * d4;
        if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
        {
            float w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
            return b + (c - b) * w;
        }

        float denom = 1f / (va + vb + vc);
        float v2 = vb * denom;
        float w2 = vc * denom;
        return a + ab * v2 + ac * w2;
    }

    /// Double-sided line-triangle intersection (Möller-Trumbore). Returns true if the infinite line
    /// origin + t * dir intersects triangle ABC, outputting signed distance t.
    public static bool LineTriangleIntersect(Num origin, Num dir, Num a, Num b, Num c, out float t)
    {
        t = 0f;
        var e1 = b - a;
        var e2 = c - a;
        var h = Num.Cross(dir, e2);
        float det = Num.Dot(e1, h);
        if (MathF.Abs(det) < 1e-8f) return false;

        float invDet = 1f / det;
        var s = origin - a;
        float u = invDet * Num.Dot(s, h);
        if (u < -1e-5f || u > 1f + 1e-5f) return false;

        var q = Num.Cross(s, e1);
        float v = invDet * Num.Dot(dir, q);
        if (v < -1e-5f || u + v > 1f + 1e-5f) return false;

        t = invDet * Num.Dot(e2, q);
        return float.IsFinite(t);
    }

    readonly struct TriBounds
    {
        public readonly Num A, B, C, Normal, Min, Max;
        public TriBounds(Num a, Num b, Num c)
        {
            A = a; B = b; C = c;
            var cross = Num.Cross(b - a, c - a);
            float lenSq = cross.LengthSquared();
            Normal = lenSq > 1e-12f ? cross / MathF.Sqrt(lenSq) : new Num(0f, 1f, 0f);
            Min = Num.Min(a, Num.Min(b, c));
            Max = Num.Max(a, Num.Max(b, c));
        }

        public float MinDistSqToPoint(Num p)
        {
            float dx = p.X < Min.X ? Min.X - p.X : (p.X > Max.X ? p.X - Max.X : 0f);
            float dy = p.Y < Min.Y ? Min.Y - p.Y : (p.Y > Max.Y ? p.Y - Max.Y : 0f);
            float dz = p.Z < Min.Z ? Min.Z - p.Z : (p.Z > Max.Z ? p.Z - Max.Z : 0f);
            return dx * dx + dy * dy + dz * dz;
        }
    }

    /// Projects source vertices at `indices` onto `targetTris` using `mode`, applying `offsetMeters`
    /// along the hit surface normal (default 2 mm Z-fighting guard) and blending `smoothFactor` [0..1]
    /// back toward the original vertex positions.
    public static Dictionary<int, Num> ProjectOntoTriangles(
        IReadOnlyList<Num> sourceVerts,
        ICollection<int> indices,
        IReadOnlyList<(Num A, Num B, Num C)> targetTris,
        ShrinkwrapMode mode,
        float offsetMeters = 0.002f,
        float smoothFactor = 0f) =>
        ProjectOntoTriangles(sourceVerts, indices, targetTris, mode, offsetMeters, smoothFactor, vertexNormals: null);

    /// Overload accepting optional per-vertex normals for `ShrinkwrapMode.VertexNormal`.
    public static Dictionary<int, Num> ProjectOntoTriangles(
        IReadOnlyList<Num> sourceVerts,
        ICollection<int> indices,
        IReadOnlyList<(Num A, Num B, Num C)> targetTris,
        ShrinkwrapMode mode,
        float offsetMeters,
        float smoothFactor,
        IReadOnlyList<Num>? vertexNormals)
    {
        var result = new Dictionary<int, Num>();
        if (sourceVerts == null || sourceVerts.Count == 0 || indices == null || indices.Count == 0
            || targetTris == null || targetTris.Count == 0)
            return result;

        float blend = Math.Clamp(smoothFactor, 0f, 1f);
        var tris = new List<TriBounds>(targetTris.Count);
        for (int i = 0; i < targetTris.Count; i++)
        {
            var (a, b, c) = targetTris[i];
            if (Num.Cross(b - a, c - a).LengthSquared() <= 1e-12f) continue;
            tris.Add(new TriBounds(a, b, c));
        }
        if (tris.Count == 0) return result;

        // Compute source centroid as fallback outward direction if VertexNormal mode has no supplied normals.
        Num sourceCentroid = Num.Zero;
        if (mode == ShrinkwrapMode.VertexNormal && vertexNormals == null)
        {
            int cnt = 0;
            foreach (int idx in indices)
                if (idx >= 0 && idx < sourceVerts.Count) { sourceCentroid += sourceVerts[idx]; cnt++; }
            if (cnt > 0) sourceCentroid /= cnt;
        }

        Num FindNearest(Num p, out Num hitNormal)
        {
            float bestSq = float.PositiveInfinity;
            Num bestPt = p;
            Num bestN = new Num(0f, 1f, 0f);

            for (int i = 0; i < tris.Count; i++)
            {
                var tb = tris[i];
                if (tb.MinDistSqToPoint(p) >= bestSq) continue;
                var q = ClosestPointOnTriangle(p, tb.A, tb.B, tb.C);
                float dSq = Num.DistanceSquared(p, q);
                if (dSq < bestSq)
                {
                    bestSq = dSq;
                    bestPt = q;
                    bestN = tb.Normal;
                }
            }

            // Orient normal toward the source vertex so positive offset stays outside the surface.
            var diff = p - bestPt;
            if (diff.LengthSquared() > 1e-10f && Num.Dot(bestN, diff) < 0f)
                bestN = -bestN;

            hitNormal = bestN;
            return bestPt;
        }

        foreach (int idx in indices)
        {
            if (idx < 0 || idx >= sourceVerts.Count || result.ContainsKey(idx)) continue;
            var p = sourceVerts[idx];

            Num hitPt;
            Num hitN;

            if (mode == ShrinkwrapMode.NearestSurface)
            {
                hitPt = FindNearest(p, out hitN);
            }
            else
            {
                Num dir = mode switch
                {
                    ShrinkwrapMode.AxisY => new Num(0f, 1f, 0f),
                    ShrinkwrapMode.AxisX => new Num(1f, 0f, 0f),
                    ShrinkwrapMode.AxisZ => new Num(0f, 0f, 1f),
                    ShrinkwrapMode.VertexNormal =>
                        (vertexNormals != null && idx < vertexNormals.Count && vertexNormals[idx].LengthSquared() > 1e-10f)
                            ? Num.Normalize(vertexNormals[idx])
                            : ((p - sourceCentroid).LengthSquared() > 1e-10f
                                ? Num.Normalize(p - sourceCentroid)
                                : new Num(0f, 1f, 0f)),
                    _ => new Num(0f, 1f, 0f),
                };

                float bestAbsT = float.PositiveInfinity;
                float bestT = 0f;
                Num bestN = dir;
                bool found = false;

                for (int i = 0; i < tris.Count; i++)
                {
                    var tb = tris[i];
                    if (LineTriangleIntersect(p, dir, tb.A, tb.B, tb.C, out float t))
                    {
                        float absT = MathF.Abs(t);
                        if (absT < bestAbsT)
                        {
                            bestAbsT = absT;
                            bestT = t;
                            bestN = tb.Normal;
                            found = true;
                        }
                    }
                }

                if (found)
                {
                    hitPt = p + dir * bestT;
                    // Orient normal toward p if away, or along +dir if coplanar.
                    var diff = p - hitPt;
                    if (diff.LengthSquared() > 1e-10f)
                    {
                        if (Num.Dot(bestN, diff) < 0f) bestN = -bestN;
                    }
                    else if (Num.Dot(bestN, dir) < 0f)
                    {
                        bestN = -bestN;
                    }
                    hitN = bestN;
                }
                else
                {
                    // Fallback to nearest surface so vertices outside the projection silhouette never fly away.
                    hitPt = FindNearest(p, out hitN);
                }
            }

            var projected = hitPt + hitN * offsetMeters;
            var finalPos = blend > 1e-5f ? Num.Lerp(projected, p, blend) : projected;
            if (float.IsFinite(finalPos.X) && float.IsFinite(finalPos.Y) && float.IsFinite(finalPos.Z))
                result[idx] = finalPos;
        }

        return result;
    }

    static NumQuat FromToRotation(Num from, Num to)
    {
        from = Num.Normalize(from);
        to = Num.Normalize(to);
        float dot = Math.Clamp(Num.Dot(from, to), -1f, 1f);
        if (dot > 0.99999f) return NumQuat.Identity;
        if (dot < -0.99999f)
        {
            var ortho = MathF.Abs(from.X) < 0.9f ? new Num(1f, 0f, 0f) : new Num(0f, 0f, 1f);
            var axis = Num.Normalize(Num.Cross(from, ortho));
            return NumQuat.CreateFromAxisAngle(axis, MathF.PI);
        }
        var c = Num.Cross(from, to);
        float s = MathF.Sqrt((1f + dot) * 2f);
        float invS = 1f / s;
        return NumQuat.Normalize(new NumQuat(c.X * invS, c.Y * invS, c.Z * invS, s * 0.5f));
    }

    /// Computes world position & rotation so a part's chosen base face sits flush on `hitPoint`
    /// with outward normal `hitNormal`, rotated by `yawDeg` around the surface normal and spaced by `gapMeters`.
    /// baseAxisMode: 0=Bottom (-Y), 1=Back (-Z), 2=Front (+Z), 3=Left (-X), 4=Right (+X), 5=Top (+Y).
    public static (Num WorldPos, NumQuat WorldRot) ComputeFlushMount(
        Num hitPoint,
        Num hitNormal,
        Num partLocalBoundsMin,
        Num partLocalBoundsMax,
        int baseAxisMode,
        float yawDeg,
        float gapMeters,
        bool flipNormal)
    {
        var n = hitNormal.LengthSquared() > 1e-10f ? Num.Normalize(hitNormal) : new Num(0f, 1f, 0f);
        if (flipNormal) n = -n;

        var center = (partLocalBoundsMin + partLocalBoundsMax) * 0.5f;

        // localOutAxis points outward from the resting base face (aligned to n).
        // localContact is the center point of the resting base face in part-local coordinates.
        Num localOutAxis;
        Num localContact;
        switch (baseAxisMode)
        {
            case 1: // Back (-Z) sits on surface, +Z points outward
                localOutAxis = new Num(0f, 0f, 1f);
                localContact = new Num(center.X, center.Y, partLocalBoundsMin.Z);
                break;
            case 2: // Front (+Z) sits on surface, -Z points outward
                localOutAxis = new Num(0f, 0f, -1f);
                localContact = new Num(center.X, center.Y, partLocalBoundsMax.Z);
                break;
            case 3: // Left (-X) sits on surface, +X points outward
                localOutAxis = new Num(1f, 0f, 0f);
                localContact = new Num(partLocalBoundsMin.X, center.Y, center.Z);
                break;
            case 4: // Right (+X) sits on surface, -X points outward
                localOutAxis = new Num(-1f, 0f, 0f);
                localContact = new Num(partLocalBoundsMax.X, center.Y, center.Z);
                break;
            case 5: // Top (+Y) sits on surface, -Y points outward
                localOutAxis = new Num(0f, -1f, 0f);
                localContact = new Num(center.X, partLocalBoundsMax.Y, center.Z);
                break;
            default: // 0: Bottom (-Y) sits on surface, +Y points outward
                localOutAxis = new Num(0f, 1f, 0f);
                localContact = new Num(center.X, partLocalBoundsMin.Y, center.Z);
                break;
        }

        var qAlign = FromToRotation(localOutAxis, n);
        var qYaw = NumQuat.CreateFromAxisAngle(n, yawDeg * (MathF.PI / 180f));
        var worldRot = NumQuat.Normalize(qYaw * qAlign);

        // Place part so worldPos + Rotate(localContact, worldRot) == hitPoint + n * gapMeters.
        var rotatedContact = Num.Transform(localContact, worldRot);
        var worldPos = hitPoint + n * gapMeters - rotatedContact;
        return (worldPos, worldRot);
    }
}

#if !NET8_0_OR_GREATER

/// Live Flush-Mount Part to Face session (#11):
/// 1) Hover-pick any non-selected, non-hidden plate face with live 3D Amber ghost preview.
/// 2) Click to commit in-place via DesignEditor.Undoable (1 Ctrl+Z step) and open FLUSH MOUNT popup.
internal static class FlushMountSession
{
    enum FieldId { None, GapMm, YawDeg }

    sealed class PartEntry
    {
        public VehicleObject Obj = null!;
        public VehicleTransform Vt = null!;
        public int Vuid;
        public Vector3 OldLocalPos;
        public Quaternion OldLocalRot;
        public Vector3 TargetLocalPos;
        public Quaternion TargetLocalRot;
        public Vector3 OffsetFromPrimaryPos;
        public Quaternion OffsetFromPrimaryRot;
    }

    static readonly string[] BaseAxisNames = { "Bottom (-Y)", "Back (-Z)", "Front (+Z)", "Left (-X)", "Right (+X)", "Top (+Y)" };
    static readonly int[][] BoxFaces =
    {
        new[] { 0, 1, 2, 3 }, new[] { 4, 5, 6, 7 },
        new[] { 0, 1, 5, 4 }, new[] { 2, 3, 7, 6 },
        new[] { 1, 2, 6, 5 }, new[] { 3, 0, 4, 7 },
    };

    static bool active;
    static bool picking;
    static int sessionId = -1;
    static readonly List<PartEntry> parts = new();
    static readonly HashSet<int> selectedVuids = new();
    static Num localMin = new(-0.15f, -0.15f, -0.15f);
    static Num localMax = new(0.15f, 0.15f, 0.15f);
    static Vector3[] boxVerts = Array.Empty<Vector3>();

    static bool hasHoverHit;
    static Num hoverHitPoint;
    static Num hoverHitNormal;

    static Num committedHitPoint;
    static Num committedHitNormal;
    static int undoCountAfter = -1;
    static bool pendingUpdate;
    static bool pendingCommit;
    static string notice = "";

    static float gapMm;
    static float yawDeg;
    static int baseAxisMode;
    static bool flipNormal;

    // Popup drag/scrub/type state
    static Vector2 popupPos = new(-1f, -1f);
    static bool draggingHeader;
    static Vector2 headerDragOffset;
    static FieldId scrubbingField = FieldId.None;
    static float scrubStartX;
    static float scrubStartVal;
    static bool scrubMoved;
    static FieldId typingField = FieldId.None;
    static readonly ToolPopupMath.InlineNumberBuffer typingBuf = new();

    static GUIStyle? titleStyle;
    static GUIStyle? subStyle;
    static GUIStyle? labelStyle;
    static GUIStyle? valueStyle;
    static GUIStyle? btnStyle;
    static GUIStyle? hudStyle;
    static GUIStyle? noticeStyle;

    internal static bool Active => active;
    internal static bool Picking => active && picking;
    internal static bool PointerOver { get; private set; }
    internal static bool BlocksHotkeys => active && (picking || typingField != FieldId.None);

    internal static void Start(DesignEditor editor)
    {
        if (editor == null || !editor.IsReady) return;
        Cancel();

        var sel = editor.SelectedParts();
        if (sel.Count == 0)
        {
            editor.Say("Flush-Mount: select one or more parts first.", 4f);
            return;
        }

        var selSet = new HashSet<int>(sel);
        var byVuid = new Dictionary<int, VehicleObject>();
        foreach (var obj in editor.AllParts())
            if (obj != null && selSet.Contains((int)obj.VUID))
                byVuid[(int)obj.VUID] = obj;

        parts.Clear();
        selectedVuids.Clear();
        foreach (int vuid in sel)
        {
            if (!byVuid.TryGetValue(vuid, out var obj)) continue;
            var vt = obj.GetComponent<VehicleTransform>();
            if (vt == null) continue;
            parts.Add(new PartEntry
            {
                Obj = obj,
                Vt = vt,
                Vuid = vuid,
                OldLocalPos = vt.LocalPosition,
                OldLocalRot = vt.LocalRotation,
                TargetLocalPos = vt.LocalPosition,
                TargetLocalRot = vt.LocalRotation,
            });
            selectedVuids.Add(vuid);
        }

        if (parts.Count == 0)
        {
            editor.Say("Flush-Mount: selected parts have no editable transform.", 4f);
            return;
        }

        // Record relative offsets to primary part so multi-part selections move rigidly together.
        var primaryTf = parts[0].Obj.transform;
        var invPrimaryRot = Quaternion.Inverse(primaryTf.rotation);
        for (int i = 0; i < parts.Count; i++)
        {
            var tf = parts[i].Obj.transform;
            parts[i].OffsetFromPrimaryPos = invPrimaryRot * (tf.position - primaryTf.position);
            parts[i].OffsetFromPrimaryRot = invPrimaryRot * tf.rotation;
        }

        ComputePrimaryLocalBounds(parts[0].Obj, out localMin, out localMax);
        RebuildBoxVerts();

        sessionId = editor.Session;
        active = true;
        picking = true;
        hasHoverHit = false;
        pendingCommit = false;
        pendingUpdate = false;
        undoCountAfter = -1;
        notice = "";
        gapMm = 0f;
        yawDeg = 0f;
        baseAxisMode = 0;
        flipNormal = false;
    }

    internal static void Cancel()
    {
        active = false;
        picking = false;
        hasHoverHit = false;
        pendingCommit = false;
        pendingUpdate = false;
        undoCountAfter = -1;
        notice = "";
        parts.Clear();
        selectedVuids.Clear();
        draggingHeader = false;
        scrubbingField = FieldId.None;
        typingField = FieldId.None;
        typingBuf.Clear();
        PointerOver = false;
    }

    internal static void LeftEditor() => Cancel();

    static void ComputePrimaryLocalBounds(VehicleObject obj, out Num min, out Num max)
    {
        var structure = FindPlateStructure(obj);
        var editMesh = structure?.Mesh?.EditMesh;
        if (structure != null && editMesh != null && editMesh.vertices.Count > 0)
        {
            var invObj = obj.transform.worldToLocalMatrix;
            min = new Num(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            max = new Num(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
            int count = editMesh.vertices.Count;
            bool any = false;
            for (int i = 0; i < count; i++)
            {
                var v = editMesh.vertices[i];
                if (v == null || v.HasFlag(ElementFlags.Delete)) continue;
                var w = structure.StructureToWorldSpace(v.position);
                var l = invObj.MultiplyPoint3x4(w);
                var n = new Num(l.x, l.y, l.z);
                min = Num.Min(min, n);
                max = Num.Max(max, n);
                any = true;
            }
            if (any && float.IsFinite(min.X) && float.IsFinite(max.X)) return;
        }

        // Fallback to MeshFilter bounds or a 300 mm reference cube.
        var mf = obj.GetComponentInChildren<MeshFilter>();
        if (mf?.sharedMesh is { } mesh)
        {
            var b = mesh.bounds;
            min = new Num(b.min.x, b.min.y, b.min.z);
            max = new Num(b.max.x, b.max.y, b.max.z);
            return;
        }

        min = new Num(-0.15f, -0.15f, -0.15f);
        max = new Num(0.15f, 0.15f, 0.15f);
    }

    static void RebuildBoxVerts()
    {
        boxVerts = new[]
        {
            new Vector3(localMin.X, localMin.Y, localMin.Z),
            new Vector3(localMax.X, localMin.Y, localMin.Z),
            new Vector3(localMax.X, localMin.Y, localMax.Z),
            new Vector3(localMin.X, localMin.Y, localMax.Z),
            new Vector3(localMin.X, localMax.Y, localMin.Z),
            new Vector3(localMax.X, localMax.Y, localMin.Z),
            new Vector3(localMax.X, localMax.Y, localMax.Z),
            new Vector3(localMin.X, localMax.Y, localMax.Z),
        };
    }

    static PlateStructure? FindPlateStructure(VehicleObject obj)
    {
        var comps = obj.Components;
        if (comps == null) return null;
        int n = comps.Cast<Il2CppSystem.Collections.Generic.IReadOnlyCollection<VehicleComponent>>().Count;
        for (int i = 0; i < n; i++)
            if (comps[i]?.TryCast<PlateStructure>() is { } ps) return ps;
        return null;
    }

    static Matrix4x4 StructureToWorldMatrix(PlateStructure structure)
    {
        var o = structure.StructureToWorldSpace(Vector3.zero);
        var x = structure.StructureToWorldSpace(Vector3.right) - o;
        var y = structure.StructureToWorldSpace(Vector3.up) - o;
        var z = structure.StructureToWorldSpace(Vector3.forward) - o;
        return new Matrix4x4(
            new Vector4(x.x, x.y, x.z, 0f),
            new Vector4(y.x, y.y, y.z, 0f),
            new Vector4(z.x, z.y, z.z, 0f),
            new Vector4(o.x, o.y, o.z, 1f));
    }

    static bool RaycastVehiclePlates(DesignEditor editor, out Num hitPoint, out Num hitNormal)
    {
        hitPoint = Num.Zero;
        hitNormal = new Num(0f, 1f, 0f);

        var cam = Camera.main;
        var mouse = Mouse.current;
        if (cam == null || mouse == null) return false;

        var screenPos = mouse.position.ReadValue();
        var ray = cam.ScreenPointToRay(new Vector3(screenPos.x, screenPos.y, 0f));
        var hidden = IsolateView.HiddenVuids();

        float bestWorldDist = float.PositiveInfinity;
        bool found = false;

        foreach (var obj in editor.AllParts())
        {
            if (obj == null) continue;
            int vuid = (int)obj.VUID;
            if (selectedVuids.Contains(vuid) || hidden.Contains(vuid)) continue;

            var structure = FindPlateStructure(obj);
            var mesh = structure?.Mesh?.EditMesh;
            if (structure == null || mesh == null || mesh.faces.Count == 0) continue;

            var localToWorld = StructureToWorldMatrix(structure);
            if (MathF.Abs(localToWorld.determinant) < 1e-10f) continue;
            var worldToLocal = localToWorld.inverse;

            var localOrigin = worldToLocal.MultiplyPoint3x4(ray.origin);
            var localDirRaw = worldToLocal.MultiplyVector(ray.direction);
            float scale = localDirRaw.magnitude;
            if (!float.IsFinite(scale) || scale <= 1e-8f) continue;
            var localDir = localDirRaw / scale;

            if (!MeshSampling.RaycastFaces(mesh, localOrigin, localDir, 500f, out MeshSampling.ElementHit hit, FaceMode.Both))
                continue;
            if (hit.index < 0 || hit.index >= mesh.faces.Count || !float.IsFinite(hit.distance) || hit.distance < 0f)
                continue;

            var localHit = localOrigin + localDir * hit.distance;
            var worldHit = localToWorld.MultiplyPoint3x4(localHit);
            float worldDist = Vector3.Distance(ray.origin, worldHit);
            if (worldDist >= bestWorldDist) continue;

            var face = mesh.faces[hit.index];
            var localN = face.normal;
            var worldN = localToWorld.MultiplyVector(localN).normalized;
            // Face the camera so back-face clicks still mount on the visible side.
            if (Vector3.Dot(worldN, ray.direction) > 0f) worldN = -worldN;

            bestWorldDist = worldDist;
            hitPoint = new Num(worldHit.x, worldHit.y, worldHit.z);
            hitNormal = new Num(worldN.x, worldN.y, worldN.z);
            found = true;
        }

        return found;
    }

    static void ComputeTargetsFor(Num hitPt, Num hitN)
    {
        var (wPosNum, wRotNum) = SurfaceConformMath.ComputeFlushMount(
            hitPt, hitN, localMin, localMax, baseAxisMode, yawDeg, gapMm / 1000f, flipNormal);

        var primaryWorldPos = new Vector3(wPosNum.X, wPosNum.Y, wPosNum.Z);
        var primaryWorldRot = new Quaternion(wRotNum.X, wRotNum.Y, wRotNum.Z, wRotNum.W);

        for (int i = 0; i < parts.Count; i++)
        {
            var p = parts[i];
            var worldPos = i == 0 ? primaryWorldPos : primaryWorldPos + primaryWorldRot * p.OffsetFromPrimaryPos;
            var worldRot = i == 0 ? primaryWorldRot : primaryWorldRot * p.OffsetFromPrimaryRot;

            var parentTf = p.Vt.Parent != null ? p.Vt.Parent.transform : p.Vt.transform.parent;
            if (parentTf != null)
            {
                p.TargetLocalPos = parentTf.InverseTransformPoint(worldPos);
                p.TargetLocalRot = Quaternion.Inverse(parentTf.rotation) * worldRot;
            }
            else
            {
                p.TargetLocalPos = worldPos;
                p.TargetLocalRot = worldRot;
            }
        }
    }

    static void ApplyCurrentTargets()
    {
        for (int i = 0; i < parts.Count; i++)
        {
            var p = parts[i];
            if (p.Vt != null)
                p.Vt.SetLocalPositionAndRotation(p.TargetLocalPos, p.TargetLocalRot);
        }
    }

    internal static void Tick()
    {
        if (!active) return;
        var editor = DesignEditor.Instance;
        if (editor == null || !editor.IsReady || editor.Session != sessionId)
        {
            Cancel();
            return;
        }

        if (picking)
        {
            InputShield.Claim();

            if (Keyboard.current?.escapeKey.wasPressedThisFrame == true
                || Mouse.current?.rightButton.wasPressedThisFrame == true)
            {
                Cancel();
                return;
            }

            hasHoverHit = RaycastVehiclePlates(editor, out hoverHitPoint, out hoverHitNormal);

            if (hasHoverHit && Mouse.current?.leftButton.wasPressedThisFrame == true)
            {
                committedHitPoint = hoverHitPoint;
                committedHitNormal = hoverHitNormal;
                pendingCommit = true;
            }

            if (pendingCommit && !editor.IsBusy)
            {
                pendingCommit = false;
                // Snapshot pre-mount poses right before committing.
                for (int i = 0; i < parts.Count; i++)
                {
                    if (parts[i].Vt != null)
                    {
                        parts[i].OldLocalPos = parts[i].Vt.LocalPosition;
                        parts[i].OldLocalRot = parts[i].Vt.LocalRotation;
                    }
                }
                ComputeTargetsFor(committedHitPoint, committedHitNormal);

                // Capture snapshot list for the Undoable closure.
                var snapshot = parts.ToList();
                bool ok = editor.Undoable(
                    "Flush-mount part",
                    apply: () =>
                    {
                        for (int i = 0; i < snapshot.Count; i++)
                            if (snapshot[i].Vt != null)
                                snapshot[i].Vt.SetLocalPositionAndRotation(snapshot[i].TargetLocalPos, snapshot[i].TargetLocalRot);
                    },
                    undo: () =>
                    {
                        for (int i = 0; i < snapshot.Count; i++)
                            if (snapshot[i].Vt != null)
                                snapshot[i].Vt.SetLocalPositionAndRotation(snapshot[i].OldLocalPos, snapshot[i].OldLocalRot);
                    });

                if (ok)
                {
                    undoCountAfter = editor.VehicleUndoCount;
                    picking = false;
                    notice = "";
                }
                else
                {
                    notice = "Could not commit flush-mount operation.";
                }
            }
            return;
        }

        // Popup phase
        if (typingField != FieldId.None)
            PollTypingKeys();
        else if (Keyboard.current?.escapeKey.wasPressedThisFrame == true)
        {
            Cancel();
            return;
        }

        if (undoCountAfter >= 0 && editor.VehicleUndoCount != undoCountAfter)
        {
            Cancel();
            return;
        }

        if (pendingUpdate && !editor.IsBusy)
        {
            pendingUpdate = false;
            ComputeTargetsFor(committedHitPoint, committedHitNormal);
            ApplyCurrentTargets();
        }
    }

    static void EnsureStyles()
    {
        titleStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 12, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft };
        titleStyle.normal.textColor = SprocketGlTheme.Amber;
        subStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 10, alignment = TextAnchor.MiddleLeft };
        subStyle.normal.textColor = SprocketGlTheme.Dim;
        labelStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, alignment = TextAnchor.MiddleLeft };
        labelStyle.normal.textColor = SprocketGlTheme.Ink;
        valueStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
        valueStyle.normal.textColor = SprocketGlTheme.Ink;
        btnStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
        btnStyle.normal.textColor = SprocketGlTheme.Ink;
        hudStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 12, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
        hudStyle.normal.textColor = SprocketGlTheme.Amber;
        noticeStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 10, alignment = TextAnchor.MiddleLeft, wordWrap = true };
        noticeStyle.normal.textColor = SprocketGlTheme.Error;
    }

    internal static void Draw()
    {
        if (!active) { PointerOver = false; return; }
        EnsureStyles();

        var ev = Event.current;

        if (picking)
        {
            PointerOver = false;
            InputShield.Claim();

            if (hasHoverHit && Camera.main is { } cam && boxVerts.Length == 8)
            {
                var (wPos, wRot) = SurfaceConformMath.ComputeFlushMount(
                    hoverHitPoint, hoverHitNormal, localMin, localMax, baseAxisMode, yawDeg, gapMm / 1000f, flipNormal);
                var ghostMatrix = Matrix4x4.TRS(
                    new Vector3(wPos.X, wPos.Y, wPos.Z),
                    new Quaternion(wRot.X, wRot.Y, wRot.Z, wRot.W),
                    Vector3.one);
                GeometryPreview.DrawWire(cam, boxVerts, BoxFaces, ghostMatrix, SprocketGlTheme.Amber);
            }

            // Sleek top-center HUD prompt using SprocketGlTheme GL quads.
            float bw = 420f, bh = 28f;
            var banner = new Rect((Screen.width - bw) * 0.5f, 18f, bw, bh);
            if (ev?.type == EventType.Repaint)
            {
                GL.PushMatrix();
                GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
                if (SprocketGlTheme.BeginGlPass())
                {
                    SprocketGlTheme.DrawQuad(banner, SprocketGlTheme.Back);
                    SprocketGlTheme.DrawRectOutline(banner, SprocketGlTheme.Amber);
                }
                GL.PopMatrix();
            }
            SprocketGlTheme.WithCleanGuiColor(() =>
                GUI.Label(banner, "FLUSH MOUNT · Click any plate face to snap  [Esc / RMB: Cancel]", hudStyle!));
            return;
        }

        // Draggable FLUSH MOUNT popup
        const float W = 310f;
        const float Pad = 10f;
        const float HeaderH = 26f;
        const float SubH = 18f;
        const float RowH = 24f;
        const float Gap = 5f;
        const float FooterH = 28f;
        const int Rows = 4; // Gap mm, Yaw deg, Base Axis, Flip

        float errH = string.IsNullOrEmpty(notice) ? 0f : 24f;
        float H = HeaderH + SubH + Pad + Rows * (RowH + Gap) + errH + FooterH + Pad;

        if (popupPos.x < 0f || popupPos.y < 0f)
            popupPos = new Vector2(Screen.width - W - 26f, MathF.Max(64f, (Screen.height - H) * 0.42f));

        popupPos.x = Math.Clamp(popupPos.x, 8f, MathF.Max(8f, Screen.width - W - 8f));
        popupPos.y = Math.Clamp(popupPos.y, 8f, MathF.Max(8f, Screen.height - H - 8f));

        var box = new Rect(popupPos.x, popupPos.y, W, H);
        Vector2 mp = ev?.mousePosition ?? Vector2.zero;

        bool over = box.Contains(mp) || draggingHeader || scrubbingField != FieldId.None;
        PointerOver = over;
        if (over) InputShield.Claim();

        var headerRect = new Rect(box.x, box.y, W - 28f, HeaderH);
        var closeRect = new Rect(box.xMax - 26f, box.y + 2f, 24f, 22f);

        if (ev != null)
        {
            if (ev.type == EventType.MouseDown && ev.button == 0 && headerRect.Contains(mp))
            {
                draggingHeader = true;
                headerDragOffset = mp - popupPos;
                ev.Use();
            }
            else if (ev.type == EventType.MouseDrag && draggingHeader)
            {
                popupPos = mp - headerDragOffset;
                ev.Use();
            }
            else if (ev.type == EventType.MouseUp && draggingHeader)
            {
                draggingHeader = false;
                ev.Use();
            }
        }

        float y = box.y + HeaderH + SubH + 4f;
        float contentW = W - Pad * 2f;
        float labelW = 96f;
        float fieldX = box.x + Pad + labelW;
        float fieldW = contentW - labelW;

        float gapY = y; var gapField = new Rect(fieldX, y, fieldW, RowH); y += RowH + Gap;
        float yawY = y; var yawField = new Rect(fieldX, y, fieldW, RowH); y += RowH + Gap;

        float axisY = y;
        var axisPrevRect = new Rect(fieldX, y, 24f, RowH);
        var axisNextRect = new Rect(fieldX + fieldW - 24f, y, 24f, RowH);
        var axisValRect = new Rect(axisPrevRect.xMax + 3f, y, fieldW - 54f, RowH);
        y += RowH + Gap;

        float flipY = y;
        var flipRect = new Rect(fieldX, y, fieldW, RowH);
        y += RowH + Gap;

        float noticeY = y;
        if (errH > 0f) y += errH;

        var repickRect = new Rect(box.x + Pad, y + 2f, 110f, FooterH - 4f);
        var doneRect = new Rect(box.xMax - Pad - 84f, y + 2f, 84f, FooterH - 4f);

        if (ev != null)
        {
            if (ev.type == EventType.MouseDown && ev.button == 0)
            {
                if (closeRect.Contains(mp) || doneRect.Contains(mp)) { Cancel(); ev.Use(); return; }
                if (repickRect.Contains(mp)) { picking = true; hasHoverHit = false; ev.Use(); return; }
                if (axisPrevRect.Contains(mp))
                {
                    baseAxisMode = (baseAxisMode + BaseAxisNames.Length - 1) % BaseAxisNames.Length;
                    pendingUpdate = true;
                    ev.Use();
                }
                else if (axisNextRect.Contains(mp) || axisValRect.Contains(mp))
                {
                    baseAxisMode = (baseAxisMode + 1) % BaseAxisNames.Length;
                    pendingUpdate = true;
                    ev.Use();
                }
                else if (flipRect.Contains(mp))
                {
                    flipNormal = !flipNormal;
                    pendingUpdate = true;
                    ev.Use();
                }
            }

            HandleScrubber(ev, mp, FieldId.GapMm, gapField, gapMm, -200f, 500f, 1f, 0.1f, 10f, v => { gapMm = v; pendingUpdate = true; });
            HandleScrubber(ev, mp, FieldId.YawDeg, yawField, yawDeg, -180f, 180f, 5f, 1f, 15f, v => { yawDeg = v; pendingUpdate = true; });
        }

        if (ev?.type == EventType.Repaint)
        {
            GL.PushMatrix();
            GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
            if (SprocketGlTheme.BeginGlPass())
            {
                SprocketGlTheme.DrawQuad(box, SprocketGlTheme.Back);
                SprocketGlTheme.DrawQuad(new Rect(box.x, box.y, W, HeaderH), SprocketGlTheme.Raised);
                SprocketGlTheme.DrawQuad(new Rect(box.x + 1f, box.y + HeaderH, W - 2f, 1f), SprocketGlTheme.Edge);
                SprocketGlTheme.DrawRectOutline(box, SprocketGlTheme.Edge);
                SprocketGlTheme.DrawCornerBrackets(box, SprocketGlTheme.Amber, 8f);

                DrawButtonBg(closeRect, closeRect.Contains(mp), false);
                DrawScrubberBg(gapField, FieldId.GapMm, gapMm, -200f, 500f, mp);
                DrawScrubberBg(yawField, FieldId.YawDeg, yawDeg, -180f, 180f, mp);
                DrawButtonBg(axisPrevRect, axisPrevRect.Contains(mp), false);
                DrawButtonBg(axisValRect, axisValRect.Contains(mp), false);
                DrawButtonBg(axisNextRect, axisNextRect.Contains(mp), false);
                DrawButtonBg(flipRect, flipRect.Contains(mp), flipNormal);
                DrawButtonBg(repickRect, repickRect.Contains(mp), false);
                DrawButtonBg(doneRect, doneRect.Contains(mp), true);
            }
            GL.PopMatrix();
        }

        SprocketGlTheme.WithCleanGuiColor(() =>
        {
            GUI.Label(new Rect(box.x + Pad, box.y, W - 40f, HeaderH), "FLUSH MOUNT", titleStyle!);
            GUI.Label(closeRect, "✕", btnStyle!);
            GUI.Label(new Rect(box.x + Pad, box.y + HeaderH + 1f, W - Pad * 2f, SubH),
                $"{parts.Count} part{(parts.Count == 1 ? "" : "s")} mounted · Ctrl+Z undoes", subStyle!);

            GUI.Label(new Rect(box.x + Pad, gapY, labelW, RowH), "Gap (mm)", labelStyle!);
            DrawScrubberLabels(gapField, FieldId.GapMm, $"{gapMm:0.#} mm");

            GUI.Label(new Rect(box.x + Pad, yawY, labelW, RowH), "Yaw (°)", labelStyle!);
            DrawScrubberLabels(yawField, FieldId.YawDeg, $"{yawDeg:0.#}°");

            GUI.Label(new Rect(box.x + Pad, axisY, labelW, RowH), "Base Axis", labelStyle!);
            GUI.Label(axisPrevRect, "‹", btnStyle!);
            GUI.Label(axisValRect, BaseAxisNames[baseAxisMode], valueStyle!);
            GUI.Label(axisNextRect, "›", btnStyle!);

            GUI.Label(new Rect(box.x + Pad, flipY, labelW, RowH), "Flip Normal", labelStyle!);
            GUI.Label(flipRect, flipNormal ? "ON (Flipped)" : "OFF (Outward)", valueStyle!);

            if (errH > 0f)
                GUI.Label(new Rect(box.x + Pad, noticeY, contentW, errH), notice, noticeStyle!);

            GUI.Label(repickRect, "Re-pick Face", btnStyle!);
            GUI.Label(doneRect, "Done", btnStyle!);
        });
    }

    static void DrawButtonBg(Rect r, bool hovered, bool accent)
    {
        var fill = accent
            ? (hovered ? new Color(SprocketGlTheme.Amber.r, SprocketGlTheme.Amber.g, SprocketGlTheme.Amber.b, 0.48f) : SprocketGlTheme.AmberFill)
            : (hovered ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
        SprocketGlTheme.DrawQuad(r, fill);
        SprocketGlTheme.DrawRectOutline(r, accent ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);
    }

    static void DrawScrubberBg(Rect field, FieldId id, float val, float min, float max, Vector2 mp)
    {
        var minus = new Rect(field.x, field.y, 22f, field.height);
        var plus = new Rect(field.xMax - 22f, field.y, 22f, field.height);
        var bar = new Rect(minus.xMax, field.y, field.width - 44f, field.height);
        float fill = max > min ? Math.Clamp((val - min) / (max - min), 0f, 1f) : 0f;
        SprocketGlTheme.DrawScrubber(field, fill, bar.Contains(mp), scrubbingField == id, typingField == id, minus.Contains(mp), plus.Contains(mp));
    }

    static void DrawScrubberLabels(Rect field, FieldId id, string formatted)
    {
        var minus = new Rect(field.x, field.y, 22f, field.height);
        var plus = new Rect(field.xMax - 22f, field.y, 22f, field.height);
        var bar = new Rect(minus.xMax + 2f, field.y, field.width - 48f, field.height);
        GUI.Label(minus, "−", btnStyle!);
        GUI.Label(plus, "+", btnStyle!);
        string text = typingField == id ? typingBuf.Text + "▎" : formatted;
        GUI.Label(bar, text, valueStyle!);
    }

    static void HandleScrubber(
        Event ev, Vector2 mp, FieldId id, Rect field,
        float current, float min, float max,
        float normalStep, float fineStep, float coarseStep,
        Action<float> setter)
    {
        var minus = new Rect(field.x, field.y, 22f, field.height);
        var plus = new Rect(field.xMax - 22f, field.y, 22f, field.height);
        var bar = new Rect(minus.xMax + 2f, field.y, field.width - 48f, field.height);
        bool shift = ev.shift, ctrl = ev.control;

        if (ev.type == EventType.MouseDown && ev.button == 0)
        {
            if (minus.Contains(mp))
            {
                CommitTyping();
                setter(ToolPopupMath.StepFloat(current, normalStep, fineStep, coarseStep, shift, ctrl, -1, min, max));
                ev.Use();
            }
            else if (plus.Contains(mp))
            {
                CommitTyping();
                setter(ToolPopupMath.StepFloat(current, normalStep, fineStep, coarseStep, shift, ctrl, +1, min, max));
                ev.Use();
            }
            else if (bar.Contains(mp))
            {
                if (typingField != id) CommitTyping();
                scrubbingField = id;
                scrubStartX = mp.x;
                scrubStartVal = current;
                scrubMoved = false;
                ev.Use();
            }
        }
        else if (ev.type == EventType.MouseDrag && scrubbingField == id)
        {
            float dx = mp.x - scrubStartX;
            if (MathF.Abs(dx) > 3f) scrubMoved = true;
            if (scrubMoved)
            {
                float sens = normalStep * 0.15f;
                setter(ToolPopupMath.DragDelta(scrubStartVal, dx, sens, shift, min, max, fineStep));
            }
            ev.Use();
        }
        else if (ev.type == EventType.MouseUp && scrubbingField == id)
        {
            scrubbingField = FieldId.None;
            if (!scrubMoved)
            {
                typingField = id;
                typingBuf.Set(current.ToString("0.##", CultureInfo.InvariantCulture));
            }
            ev.Use();
        }
        else if (ev.type == EventType.ScrollWheel && field.Contains(mp))
        {
            CommitTyping();
            int dir = ev.delta.y < 0f ? +1 : -1;
            setter(ToolPopupMath.StepFloat(current, normalStep, fineStep, coarseStep, shift, ctrl, dir, min, max));
            ev.Use();
        }
    }

    static void PollTypingKeys()
    {
        var kb = Keyboard.current;
        if (kb == null) return;
        if (kb.escapeKey.wasPressedThisFrame) { typingField = FieldId.None; typingBuf.Clear(); return; }
        if (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame) { CommitTyping(); return; }
        if (kb.backspaceKey.wasPressedThisFrame) typingBuf.Backspace();
        if (kb.minusKey.wasPressedThisFrame || kb.numpadMinusKey.wasPressedThisFrame) typingBuf.ToggleSign();
        if (kb.periodKey.wasPressedThisFrame || kb.numpadPeriodKey.wasPressedThisFrame) typingBuf.AppendDot();

        if (kb.digit0Key.wasPressedThisFrame || kb.numpad0Key.wasPressedThisFrame) typingBuf.AppendDigit('0');
        if (kb.digit1Key.wasPressedThisFrame || kb.numpad1Key.wasPressedThisFrame) typingBuf.AppendDigit('1');
        if (kb.digit2Key.wasPressedThisFrame || kb.numpad2Key.wasPressedThisFrame) typingBuf.AppendDigit('2');
        if (kb.digit3Key.wasPressedThisFrame || kb.numpad3Key.wasPressedThisFrame) typingBuf.AppendDigit('3');
        if (kb.digit4Key.wasPressedThisFrame || kb.numpad4Key.wasPressedThisFrame) typingBuf.AppendDigit('4');
        if (kb.digit5Key.wasPressedThisFrame || kb.numpad5Key.wasPressedThisFrame) typingBuf.AppendDigit('5');
        if (kb.digit6Key.wasPressedThisFrame || kb.numpad6Key.wasPressedThisFrame) typingBuf.AppendDigit('6');
        if (kb.digit7Key.wasPressedThisFrame || kb.numpad7Key.wasPressedThisFrame) typingBuf.AppendDigit('7');
        if (kb.digit8Key.wasPressedThisFrame || kb.numpad8Key.wasPressedThisFrame) typingBuf.AppendDigit('8');
        if (kb.digit9Key.wasPressedThisFrame || kb.numpad9Key.wasPressedThisFrame) typingBuf.AppendDigit('9');
    }

    static void CommitTyping()
    {
        if (typingField == FieldId.None) return;
        var f = typingField;
        typingField = FieldId.None;
        switch (f)
        {
            case FieldId.GapMm:
                if (typingBuf.TryParse(-200f, 500f, out float g)) { gapMm = g; pendingUpdate = true; }
                break;
            case FieldId.YawDeg:
                if (typingBuf.TryParse(-180f, 180f, out float y)) { yawDeg = y; pendingUpdate = true; }
                break;
        }
        typingBuf.Clear();
    }
}

/// Live Shrinkwrap / Surface Project session (#12):
/// Projects selected vertices (or entire add-on mesh) onto other non-hidden vehicle plates
/// with a draggable SHRINKWRAP popup (Mode, Offset mm, Smooth %). All mesh edits & undos run in Tick().
internal static class ShrinkwrapSession
{
    enum FieldId { None, OffsetMm, SmoothPct }

    static readonly string[] ModeNames = { "Nearest Surface", "Vertex Normal", "Axis Y", "Axis X", "Axis Z" };

    static bool active;
    static int sessionId = -1;
    static PlateStructureEditor? activeEditor;
    static readonly List<(Num A, Num B, Num C)> targetTris = new();
    static readonly List<int> targetVertexIndices = new();

    static ShrinkwrapMode mode = ShrinkwrapMode.NearestSurface;
    static float offsetMm = 2f;
    static float smoothPct;

    static bool hasApplied;
    static int undoCountAfter = -1;
    static bool pendingApply;
    static int lastProjectedCount;
    static string notice = "";

    // Popup drag/scrub/type state
    static Vector2 popupPos = new(-1f, -1f);
    static bool draggingHeader;
    static Vector2 headerDragOffset;
    static FieldId scrubbingField = FieldId.None;
    static float scrubStartX;
    static float scrubStartVal;
    static bool scrubMoved;
    static FieldId typingField = FieldId.None;
    static readonly ToolPopupMath.InlineNumberBuffer typingBuf = new();

    static GUIStyle? titleStyle;
    static GUIStyle? subStyle;
    static GUIStyle? labelStyle;
    static GUIStyle? valueStyle;
    static GUIStyle? btnStyle;
    static GUIStyle? noticeStyle;

    internal static bool Active => active;
    internal static bool PointerOver { get; private set; }
    internal static bool BlocksHotkeys => active && typingField != FieldId.None;

    static global::Operations.OperationController? MeshOpController(PlateStructureEditor? e) =>
        e?.opControl?.TryCast<global::Operations.OperationController>();

    static int MeshUndoCount(PlateStructureEditor? e) =>
        MeshOpController(e)?.UndoCount ?? -1;

    static PlateStructure? FindPlateStructure(VehicleObject obj)
    {
        var comps = obj.Components;
        if (comps == null) return null;
        int n = comps.Cast<Il2CppSystem.Collections.Generic.IReadOnlyCollection<VehicleComponent>>().Count;
        for (int i = 0; i < n; i++)
            if (comps[i]?.TryCast<PlateStructure>() is { } ps) return ps;
        return null;
    }

    static Matrix4x4 StructureToWorldMatrix(PlateStructure structure)
    {
        var o = structure.StructureToWorldSpace(Vector3.zero);
        var x = structure.StructureToWorldSpace(Vector3.right) - o;
        var y = structure.StructureToWorldSpace(Vector3.up) - o;
        var z = structure.StructureToWorldSpace(Vector3.forward) - o;
        return new Matrix4x4(
            new Vector4(x.x, x.y, x.z, 0f),
            new Vector4(y.x, y.y, y.z, 0f),
            new Vector4(z.x, z.y, z.z, 0f),
            new Vector4(o.x, o.y, o.z, 1f));
    }

    internal static void Start(PlateStructureEditor e)
    {
        var editor = DesignEditor.Instance;
        var liveMesh = e?.meshEditor?.Mesh?.EditMesh;
        if (editor == null || !editor.IsReady || e == null || liveMesh == null) return;

        if (!MeshSelection.TryMeshFrame(e, out var activeToWorld) || MathF.Abs(activeToWorld.determinant) < 1e-10f)
        {
            e.operations.NotifyError("Shrinkwrap: could not read active plate transform");
            return;
        }
        var worldToActive = activeToWorld.inverse;

        // Gather triangles from all OTHER visible PlateStructures transformed into active mesh-local space.
        var tris = new List<(Num A, Num B, Num C)>();
        var hidden = IsolateView.HiddenVuids();
        IntPtr activeMeshPtr = liveMesh.Pointer;

        foreach (var obj in editor.AllParts())
        {
            if (obj == null) continue;
            if (hidden.Contains((int)obj.VUID)) continue;

            var structure = FindPlateStructure(obj);
            var mesh = structure?.Mesh?.EditMesh;
            if (structure == null || mesh == null || mesh.Pointer == activeMeshPtr || mesh.faces.Count == 0)
                continue;

            var otherToWorld = StructureToWorldMatrix(structure);
            var otherToActive = worldToActive * otherToWorld;

            for (int f = 0; f < mesh.faces.Count; f++)
            {
                var face = mesh.faces[f];
                if (face == null || face.HasFlag(ElementFlags.Delete) || face.vertexCount < 3) continue;
                var l = face.firstLoop;
                if (l == null) continue;

                var p0w = otherToActive.MultiplyPoint3x4(l.vertex.position);
                var p0 = new Num(p0w.x, p0w.y, p0w.z);
                var prevLoop = l.next;
                for (int k = 1; k + 1 < face.vertexCount && prevLoop?.next != null; k++, prevLoop = prevLoop.next)
                {
                    var p1w = otherToActive.MultiplyPoint3x4(prevLoop.vertex.position);
                    var p2w = otherToActive.MultiplyPoint3x4(prevLoop.next.vertex.position);
                    tris.Add((p0, new Num(p1w.x, p1w.y, p1w.z), new Num(p2w.x, p2w.y, p2w.z)));
                }
            }
        }

        if (tris.Count == 0)
        {
            e.operations.NotifyError("Shrinkwrap: no other visible plates to project onto");
            return;
        }

        var view = new MeshTools.View(liveMesh);
        var indices = view.SelectedPoints.Count > 0
            ? view.SelectedPoints.ToList()
            : Enumerable.Range(0, view.Verts.Count).ToList();

        if (indices.Count == 0)
        {
            e.operations.NotifyError("Shrinkwrap: active mesh has no vertices");
            return;
        }

        Close();
        active = true;
        sessionId = editor.Session;
        activeEditor = e;
        targetTris.Clear();
        targetTris.AddRange(tris);
        targetVertexIndices.Clear();
        targetVertexIndices.AddRange(indices);

        mode = ShrinkwrapMode.NearestSurface;
        offsetMm = 2f;
        smoothPct = 0f;
        hasApplied = false;
        undoCountAfter = -1;
        pendingApply = true;
        lastProjectedCount = 0;
        notice = "";
    }

    internal static void LeftEditor() => Close();

    static void Close()
    {
        active = false;
        activeEditor = null;
        targetTris.Clear();
        targetVertexIndices.Clear();
        hasApplied = false;
        undoCountAfter = -1;
        pendingApply = false;
        notice = "";
        draggingHeader = false;
        scrubbingField = FieldId.None;
        typingField = FieldId.None;
        typingBuf.Clear();
        PointerOver = false;
    }

    static Num[] ComputeVertexNormals(MeshTools.View v)
    {
        var normals = new Num[v.Pos.Count];
        for (int f = 0; f < v.Corners.Count; f++)
        {
            var fc = v.Corners[f];
            if (fc.Length < 3) continue;
            Num fn = Num.Zero;
            for (int k = 0; k < fc.Length; k++)
            {
                var pa = v.Pos[fc[k]];
                var pb = v.Pos[fc[(k + 1) % fc.Length]];
                fn += new Num(
                    (pa.Y - pb.Y) * (pa.Z + pb.Z),
                    (pa.Z - pb.Z) * (pa.X + pb.X),
                    (pa.X - pb.X) * (pa.Y + pb.Y));
            }
            if (fn.LengthSquared() <= 1e-12f) continue;
            fn = Num.Normalize(fn);
            for (int k = 0; k < fc.Length; k++) normals[fc[k]] += fn;
        }
        for (int i = 0; i < normals.Length; i++)
            if (normals[i].LengthSquared() > 1e-12f) normals[i] = Num.Normalize(normals[i]);
        return normals;
    }

    internal static void Tick()
    {
        if (!active) return;
        var editor = DesignEditor.Instance;
        var cur = Hotkeys.Current;
        if (editor == null || !editor.IsReady || editor.Session != sessionId
            || activeEditor == null || cur == null || cur.Pointer != activeEditor.Pointer)
        {
            Close();
            return;
        }

        if (typingField != FieldId.None)
            PollTypingKeys();
        else if (Keyboard.current?.escapeKey.wasPressedThisFrame == true)
        {
            Close();
            return;
        }

        if (!pendingApply && hasApplied)
        {
            int curUndo = MeshUndoCount(activeEditor);
            if (undoCountAfter >= 0 && curUndo >= 0 && curUndo != undoCountAfter)
            {
                Close();
                return;
            }
        }

        if (pendingApply)
        {
            pendingApply = false;
            try
            {
                // Re-adjusting: cleanly undo the previous Shrinkwrap step inside Tick() first.
                if (hasApplied)
                {
                    int curUndo = MeshUndoCount(activeEditor);
                    if (undoCountAfter >= 0 && curUndo == undoCountAfter && activeEditor.opControl != null)
                        activeEditor.opControl.Undo();
                    hasApplied = false;
                }

                var m = mode;
                float offMeters = offsetMm / 1000f;
                float smooth = Math.Clamp(smoothPct / 100f, 0f, 1f);
                int movedCount = 0;

                MeshTools.Run(activeEditor, "Shrinkwrap", mesh =>
                {
                    var v = new MeshTools.View(mesh);
                    var indices = targetVertexIndices.Where(i => i >= 0 && i < v.Verts.Count).ToList();
                    if (indices.Count == 0) return (false, "no vertices to project");

                    var vertNormals = m == ShrinkwrapMode.VertexNormal ? ComputeVertexNormals(v) : null;
                    var moved = SurfaceConformMath.ProjectOntoTriangles(
                        v.Pos, indices, targetTris, m, offMeters, smooth, vertNormals);

                    if (moved.Count == 0) return (false, "projection produced no vertex moves");

                    foreach (var (idx, p) in moved)
                        v.Verts[idx].position = new Vector3(p.X, p.Y, p.Z);

                    mesh.MarkDirty(MeshDirtyFlags.All);
                    movedCount = moved.Count;
                    return (true, $"shrinkwrapped {moved.Count} vertices ({ModeNames[(int)m]}, {offsetMm:0.#} mm)");
                });

                if (movedCount > 0)
                {
                    hasApplied = true;
                    lastProjectedCount = movedCount;
                    undoCountAfter = MeshUndoCount(activeEditor);
                    notice = "";
                }
                else
                {
                    notice = "No vertices were projected.";
                }
            }
            catch (Exception ex)
            {
                notice = ex.Message;
            }
        }
    }

    static void EnsureStyles()
    {
        titleStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 12, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft };
        titleStyle.normal.textColor = SprocketGlTheme.Amber;
        subStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 10, alignment = TextAnchor.MiddleLeft };
        subStyle.normal.textColor = SprocketGlTheme.Dim;
        labelStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, alignment = TextAnchor.MiddleLeft };
        labelStyle.normal.textColor = SprocketGlTheme.Ink;
        valueStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
        valueStyle.normal.textColor = SprocketGlTheme.Ink;
        btnStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
        btnStyle.normal.textColor = SprocketGlTheme.Ink;
        noticeStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 10, alignment = TextAnchor.MiddleLeft, wordWrap = true };
        noticeStyle.normal.textColor = SprocketGlTheme.Error;
    }

    internal static void Draw()
    {
        if (!active) { PointerOver = false; return; }
        EnsureStyles();

        const float W = 310f;
        const float Pad = 10f;
        const float HeaderH = 26f;
        const float SubH = 18f;
        const float RowH = 24f;
        const float Gap = 5f;
        const float FooterH = 28f;
        const int Rows = 3; // Mode, Offset mm, Smooth %

        float errH = string.IsNullOrEmpty(notice) ? 0f : 24f;
        float H = HeaderH + SubH + Pad + Rows * (RowH + Gap) + errH + FooterH + Pad;

        if (popupPos.x < 0f || popupPos.y < 0f)
            popupPos = new Vector2(Screen.width - W - 26f, MathF.Max(64f, (Screen.height - H) * 0.45f));

        popupPos.x = Math.Clamp(popupPos.x, 8f, MathF.Max(8f, Screen.width - W - 8f));
        popupPos.y = Math.Clamp(popupPos.y, 8f, MathF.Max(8f, Screen.height - H - 8f));

        var box = new Rect(popupPos.x, popupPos.y, W, H);
        var ev = Event.current;
        Vector2 mp = ev?.mousePosition ?? Vector2.zero;

        bool over = box.Contains(mp) || draggingHeader || scrubbingField != FieldId.None;
        PointerOver = over;
        if (over) InputShield.Claim();

        var headerRect = new Rect(box.x, box.y, W - 28f, HeaderH);
        var closeRect = new Rect(box.xMax - 26f, box.y + 2f, 24f, 22f);

        if (ev != null)
        {
            if (ev.type == EventType.MouseDown && ev.button == 0 && headerRect.Contains(mp))
            {
                draggingHeader = true;
                headerDragOffset = mp - popupPos;
                ev.Use();
            }
            else if (ev.type == EventType.MouseDrag && draggingHeader)
            {
                popupPos = mp - headerDragOffset;
                ev.Use();
            }
            else if (ev.type == EventType.MouseUp && draggingHeader)
            {
                draggingHeader = false;
                ev.Use();
            }
        }

        float y = box.y + HeaderH + SubH + 4f;
        float contentW = W - Pad * 2f;
        float labelW = 96f;
        float fieldX = box.x + Pad + labelW;
        float fieldW = contentW - labelW;

        float modeY = y;
        var modePrevRect = new Rect(fieldX, y, 24f, RowH);
        var modeNextRect = new Rect(fieldX + fieldW - 24f, y, 24f, RowH);
        var modeValRect = new Rect(modePrevRect.xMax + 3f, y, fieldW - 54f, RowH);
        y += RowH + Gap;

        float offY = y; var offField = new Rect(fieldX, y, fieldW, RowH); y += RowH + Gap;
        float smY = y; var smField = new Rect(fieldX, y, fieldW, RowH); y += RowH + Gap;

        float noticeY = y;
        if (errH > 0f) y += errH;

        var doneRect = new Rect(box.xMax - Pad - 84f, y + 2f, 84f, FooterH - 4f);

        if (ev != null)
        {
            if (ev.type == EventType.MouseDown && ev.button == 0)
            {
                if (closeRect.Contains(mp) || doneRect.Contains(mp)) { Close(); ev.Use(); return; }
                if (modePrevRect.Contains(mp))
                {
                    mode = (ShrinkwrapMode)(((int)mode + ModeNames.Length - 1) % ModeNames.Length);
                    pendingApply = true;
                    ev.Use();
                }
                else if (modeNextRect.Contains(mp) || modeValRect.Contains(mp))
                {
                    mode = (ShrinkwrapMode)(((int)mode + 1) % ModeNames.Length);
                    pendingApply = true;
                    ev.Use();
                }
            }

            HandleScrubber(ev, mp, FieldId.OffsetMm, offField, offsetMm, -50f, 100f, 1f, 0.2f, 5f, v => { offsetMm = v; pendingApply = true; });
            HandleScrubber(ev, mp, FieldId.SmoothPct, smField, smoothPct, 0f, 100f, 5f, 1f, 15f, v => { smoothPct = v; pendingApply = true; });
        }

        if (ev?.type == EventType.Repaint)
        {
            GL.PushMatrix();
            GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
            if (SprocketGlTheme.BeginGlPass())
            {
                SprocketGlTheme.DrawQuad(box, SprocketGlTheme.Back);
                SprocketGlTheme.DrawQuad(new Rect(box.x, box.y, W, HeaderH), SprocketGlTheme.Raised);
                SprocketGlTheme.DrawQuad(new Rect(box.x + 1f, box.y + HeaderH, W - 2f, 1f), SprocketGlTheme.Edge);
                SprocketGlTheme.DrawRectOutline(box, SprocketGlTheme.Edge);
                SprocketGlTheme.DrawCornerBrackets(box, SprocketGlTheme.Amber, 8f);

                DrawButtonBg(closeRect, closeRect.Contains(mp), false);
                DrawButtonBg(modePrevRect, modePrevRect.Contains(mp), false);
                DrawButtonBg(modeValRect, modeValRect.Contains(mp), false);
                DrawButtonBg(modeNextRect, modeNextRect.Contains(mp), false);
                DrawScrubberBg(offField, FieldId.OffsetMm, offsetMm, -50f, 100f, mp);
                DrawScrubberBg(smField, FieldId.SmoothPct, smoothPct, 0f, 100f, mp);
                DrawButtonBg(doneRect, doneRect.Contains(mp), true);
            }
            GL.PopMatrix();
        }

        SprocketGlTheme.WithCleanGuiColor(() =>
        {
            GUI.Label(new Rect(box.x + Pad, box.y, W - 40f, HeaderH), "SHRINKWRAP", titleStyle!);
            GUI.Label(closeRect, "✕", btnStyle!);
            GUI.Label(new Rect(box.x + Pad, box.y + HeaderH + 1f, W - Pad * 2f, SubH),
                $"{lastProjectedCount} verts → {targetTris.Count:N0} target tris · Ctrl+Z undoes", subStyle!);

            GUI.Label(new Rect(box.x + Pad, modeY, labelW, RowH), "Mode", labelStyle!);
            GUI.Label(modePrevRect, "‹", btnStyle!);
            GUI.Label(modeValRect, ModeNames[(int)mode], valueStyle!);
            GUI.Label(modeNextRect, "›", btnStyle!);

            GUI.Label(new Rect(box.x + Pad, offY, labelW, RowH), "Offset (mm)", labelStyle!);
            DrawScrubberLabels(offField, FieldId.OffsetMm, $"{offsetMm:0.#} mm");

            GUI.Label(new Rect(box.x + Pad, smY, labelW, RowH), "Smooth (%)", labelStyle!);
            DrawScrubberLabels(smField, FieldId.SmoothPct, $"{smoothPct:0}%");

            if (errH > 0f)
                GUI.Label(new Rect(box.x + Pad, noticeY, contentW, errH), notice, noticeStyle!);

            GUI.Label(doneRect, "Done", btnStyle!);
        });
    }

    static void DrawButtonBg(Rect r, bool hovered, bool accent)
    {
        var fill = accent
            ? (hovered ? new Color(SprocketGlTheme.Amber.r, SprocketGlTheme.Amber.g, SprocketGlTheme.Amber.b, 0.48f) : SprocketGlTheme.AmberFill)
            : (hovered ? SprocketGlTheme.Hover : SprocketGlTheme.Raised);
        SprocketGlTheme.DrawQuad(r, fill);
        SprocketGlTheme.DrawRectOutline(r, accent ? SprocketGlTheme.Amber : SprocketGlTheme.Edge);
    }

    static void DrawScrubberBg(Rect field, FieldId id, float val, float min, float max, Vector2 mp)
    {
        var minus = new Rect(field.x, field.y, 22f, field.height);
        var plus = new Rect(field.xMax - 22f, field.y, 22f, field.height);
        var bar = new Rect(minus.xMax, field.y, field.width - 44f, field.height);
        float fill = max > min ? Math.Clamp((val - min) / (max - min), 0f, 1f) : 0f;
        SprocketGlTheme.DrawScrubber(field, fill, bar.Contains(mp), scrubbingField == id, typingField == id, minus.Contains(mp), plus.Contains(mp));
    }

    static void DrawScrubberLabels(Rect field, FieldId id, string formatted)
    {
        var minus = new Rect(field.x, field.y, 22f, field.height);
        var plus = new Rect(field.xMax - 22f, field.y, 22f, field.height);
        var bar = new Rect(minus.xMax + 2f, field.y, field.width - 48f, field.height);
        GUI.Label(minus, "−", btnStyle!);
        GUI.Label(plus, "+", btnStyle!);
        string text = typingField == id ? typingBuf.Text + "▎" : formatted;
        GUI.Label(bar, text, valueStyle!);
    }

    static void HandleScrubber(
        Event ev, Vector2 mp, FieldId id, Rect field,
        float current, float min, float max,
        float normalStep, float fineStep, float coarseStep,
        Action<float> setter)
    {
        var minus = new Rect(field.x, field.y, 22f, field.height);
        var plus = new Rect(field.xMax - 22f, field.y, 22f, field.height);
        var bar = new Rect(minus.xMax + 2f, field.y, field.width - 48f, field.height);
        bool shift = ev.shift, ctrl = ev.control;

        if (ev.type == EventType.MouseDown && ev.button == 0)
        {
            if (minus.Contains(mp))
            {
                CommitTyping();
                setter(ToolPopupMath.StepFloat(current, normalStep, fineStep, coarseStep, shift, ctrl, -1, min, max));
                ev.Use();
            }
            else if (plus.Contains(mp))
            {
                CommitTyping();
                setter(ToolPopupMath.StepFloat(current, normalStep, fineStep, coarseStep, shift, ctrl, +1, min, max));
                ev.Use();
            }
            else if (bar.Contains(mp))
            {
                if (typingField != id) CommitTyping();
                scrubbingField = id;
                scrubStartX = mp.x;
                scrubStartVal = current;
                scrubMoved = false;
                ev.Use();
            }
        }
        else if (ev.type == EventType.MouseDrag && scrubbingField == id)
        {
            float dx = mp.x - scrubStartX;
            if (MathF.Abs(dx) > 3f) scrubMoved = true;
            if (scrubMoved)
            {
                float sens = normalStep * 0.15f;
                setter(ToolPopupMath.DragDelta(scrubStartVal, dx, sens, shift, min, max, fineStep));
            }
            ev.Use();
        }
        else if (ev.type == EventType.MouseUp && scrubbingField == id)
        {
            scrubbingField = FieldId.None;
            if (!scrubMoved)
            {
                typingField = id;
                typingBuf.Set(current.ToString("0.##", CultureInfo.InvariantCulture));
            }
            ev.Use();
        }
        else if (ev.type == EventType.ScrollWheel && field.Contains(mp))
        {
            CommitTyping();
            int dir = ev.delta.y < 0f ? +1 : -1;
            setter(ToolPopupMath.StepFloat(current, normalStep, fineStep, coarseStep, shift, ctrl, dir, min, max));
            ev.Use();
        }
    }

    static void PollTypingKeys()
    {
        var kb = Keyboard.current;
        if (kb == null) return;
        if (kb.escapeKey.wasPressedThisFrame) { typingField = FieldId.None; typingBuf.Clear(); return; }
        if (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame) { CommitTyping(); return; }
        if (kb.backspaceKey.wasPressedThisFrame) typingBuf.Backspace();
        if (kb.minusKey.wasPressedThisFrame || kb.numpadMinusKey.wasPressedThisFrame) typingBuf.ToggleSign();
        if (kb.periodKey.wasPressedThisFrame || kb.numpadPeriodKey.wasPressedThisFrame) typingBuf.AppendDot();

        if (kb.digit0Key.wasPressedThisFrame || kb.numpad0Key.wasPressedThisFrame) typingBuf.AppendDigit('0');
        if (kb.digit1Key.wasPressedThisFrame || kb.numpad1Key.wasPressedThisFrame) typingBuf.AppendDigit('1');
        if (kb.digit2Key.wasPressedThisFrame || kb.numpad2Key.wasPressedThisFrame) typingBuf.AppendDigit('2');
        if (kb.digit3Key.wasPressedThisFrame || kb.numpad3Key.wasPressedThisFrame) typingBuf.AppendDigit('3');
        if (kb.digit4Key.wasPressedThisFrame || kb.numpad4Key.wasPressedThisFrame) typingBuf.AppendDigit('4');
        if (kb.digit5Key.wasPressedThisFrame || kb.numpad5Key.wasPressedThisFrame) typingBuf.AppendDigit('5');
        if (kb.digit6Key.wasPressedThisFrame || kb.numpad6Key.wasPressedThisFrame) typingBuf.AppendDigit('6');
        if (kb.digit7Key.wasPressedThisFrame || kb.numpad7Key.wasPressedThisFrame) typingBuf.AppendDigit('7');
        if (kb.digit8Key.wasPressedThisFrame || kb.numpad8Key.wasPressedThisFrame) typingBuf.AppendDigit('8');
        if (kb.digit9Key.wasPressedThisFrame || kb.numpad9Key.wasPressedThisFrame) typingBuf.AppendDigit('9');
    }

    static void CommitTyping()
    {
        if (typingField == FieldId.None) return;
        var f = typingField;
        typingField = FieldId.None;
        switch (f)
        {
            case FieldId.OffsetMm:
                if (typingBuf.TryParse(-50f, 100f, out float o)) { offsetMm = o; pendingApply = true; }
                break;
            case FieldId.SmoothPct:
                if (typingBuf.TryParse(0f, 100f, out float s)) { smoothPct = s; pendingApply = true; }
                break;
        }
        typingBuf.Clear();
    }
}
#endif
