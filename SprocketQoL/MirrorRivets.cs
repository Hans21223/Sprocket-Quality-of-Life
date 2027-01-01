using HarmonyLib;
using Operations;
using Sprocket.PlateMesh;
using Sprocket.PlateMesh.Rivets;
using Sprocket.Vehicles.PlateStructures;
using Sprocket.Vehicles.PlateStructures.Design;
using Sprocket.Vehicles.PlateStructures.RivetDesign;
using UnityEngine;
using N3 = System.Numerics.Vector3;

namespace SprocketQoL;

/// #7: With Mirror (Symmetry) on, adding, moving, or deleting rivets mirrors the edit onto the opposite side
/// ONCE when the interactive rivet operation completes, inside the same native Ctrl+Z step.
[HarmonyPatch]
internal static class MirrorRivets
{
    static readonly HashSet<IntPtr> appliedOps = new();
    static readonly HashSet<IntPtr> finishedOps = new();
    static bool mirroring;
    static bool loggedMirror;

    internal static void LeftEditor()
    {
        appliedOps.Clear();
        finishedOps.Clear();
        loggedMirror = false;
    }

    static void MarkFinished(IntPtr ptr)
    {
        if (finishedOps.Count > 256) finishedOps.Clear();
        finishedOps.Add(ptr);
    }

    [HarmonyPrefix, HarmonyPatch(typeof(AddRivetLineOperation), nameof(AddRivetLineOperation.Finish))]
    static void BeforeAddFinish(AddRivetLineOperation __instance)
    {
        if (__instance != null) MarkFinished(__instance.Pointer);
    }

    [HarmonyPrefix, HarmonyPatch(typeof(RivetTransformOperation), nameof(RivetTransformOperation.Finish))]
    static void BeforeTransformFinish(RivetTransformOperation __instance)
    {
        if (__instance != null) MarkFinished(__instance.Pointer);
    }

    // Runs right before Sprocket commits FinalMap to RivetLayer — strictly gated to COMPLETED interactive ops only.
    [HarmonyPrefix, HarmonyPatch(typeof(RivetEditOperation), nameof(RivetEditOperation.NotifyModifications))]
    static void BeforeNotify(RivetEditOperation __instance)
    {
        if (__instance == null || mirroring || !IsCompletedInteractiveOp(__instance)) return;
        MirrorCompleted(__instance, fromNotify: true);
    }

    // Fallback in case an interactive op returns Executed without a trailing NotifyModifications call.
    [HarmonyPostfix, HarmonyPatch(typeof(RivetEditOperation), nameof(RivetEditOperation.UpdateStart))]
    static void AfterUpdateStart(RivetEditOperation __instance, UpdateResult __result)
    {
        if (__result == UpdateResult.Executed) MirrorCompleted(__instance, fromNotify: false);
    }

    [HarmonyPostfix, HarmonyPatch(typeof(RivetEditOperation), nameof(RivetEditOperation.Update))]
    static void AfterUpdate(RivetEditOperation __instance, UpdateResult __result)
    {
        if (__result == UpdateResult.Executed) MirrorCompleted(__instance, fromNotify: false);
    }

    static bool IsCompletedInteractiveOp(RivetEditOperation op)
    {
        if (op.cancelled) return false;
        if (op.TryCast<AddRivetLineOperation>() is { } add)
            return add.finishRequested || finishedOps.Contains(op.Pointer);
        if (op.TryCast<RivetTransformOperation>() is { } move)
            return move.OperationState == RivetTransformOperation.State.Finished || finishedOps.Contains(op.Pointer);
        if (op.TryCast<DeleteRivetOperation>() is { } del)
            return !del.Running;
        return false;
    }

    static void MirrorCompleted(RivetEditOperation op, bool fromNotify) => Ui.Guard("Mirror rivets", () =>
    {
        if (mirroring || op == null || op.cancelled || Plugin.MirrorRivets?.Value == false) return;
        // Only mirror interactive user rivet operations (never GenerateRivetsOperation / ClearGeneratedRivetsOperation).
        if (op.TryCast<AddRivetLineOperation>() == null
            && op.TryCast<DeleteRivetOperation>() == null
            && op.TryCast<RivetTransformOperation>() == null)
            return;

        // Already mirrored this operation instance (also prevents double-mirror on Redo).
        if (appliedOps.Contains(op.Pointer)) return;

        var editor = Hotkeys.Current;
        if (editor == null || !editor.meshEditor.Symmetry) return;
        var initialMap = op.InitialMap;
        var finalMap = op.FinalMap;
        var mesh = editor.meshEditor.Mesh?.EditMesh;
        if (initialMap == null || finalMap == null || mesh == null) return;

        var initialNodes = ReadNodes(initialMap);
        var finalNodes = ReadNodes(finalMap);
        var faceCentroids = ReadFaceCentroids(mesh);
        var facePolys = RivetStudioSession.ReadFacePolys(mesh);

        var plan = RivetMirrorMath.Compute(initialNodes, finalNodes, faceCentroids, allFaces: facePolys);
        if (plan.Adds.Count == 0 && plan.Connects.Count == 0 && plan.Deletes.Count == 0 && plan.Moves.Count == 0) return;

        // Hard once-per-operation guard: record only once a real non-empty mirror plan is about to apply.
        if (appliedOps.Count > 256) appliedOps.Clear();
        if (!appliedOps.Add(op.Pointer)) return;

        mirroring = true;
        try
        {
            var newIndices = new int[plan.Adds.Count];
            for (int i = 0; i < plan.Adds.Count; i++)
            {
                var a = plan.Adds[i];
                var pos = new Vector3(a.MirroredPos.X, a.MirroredPos.Y, a.MirroredPos.Z);
                newIndices[i] = finalMap.Add(pos, a.MirroredFaceIndex, false, a.Profile);
            }
            foreach (var c in plan.Connects)
            {
                int a = c.AIsNew ? newIndices[c.A] : c.A;
                int b = c.BIsNew ? newIndices[c.B] : c.B;
                if (a >= 0 && b >= 0 && a != b) finalMap.Connect(a, b);
            }
            foreach (var m in plan.Moves)
            {
                var pos = new Vector3(m.MirroredPos.X, m.MirroredPos.Y, m.MirroredPos.Z);
                finalMap.SetPosition(m.PartnerIndex, pos, m.MirroredFaceIndex);
            }
            // Delete via MarkForDelete + DeleteMarked so indices never shift under earlier deletes.
            if (plan.Deletes.Count > 0 && finalMap.nodes != null)
            {
                foreach (int idx in plan.Deletes)
                    if (idx >= 0 && idx < finalMap.nodes.Count && finalMap.nodes[idx] is { } dn)
                        finalMap.MarkForDelete(dn);
                finalMap.DeleteMarked();
            }
            finalMap.Reindex();

            if (!fromNotify)
                op.NotifyModifications();

            // Also sync live RivetLayer & refresh the plate structure mesh so mirrored rivets appear immediately.
            var layer = RivetAssist.ActiveRivetEditor()?.RivetLayer;
            if (layer != null)
            {
                if (!fromNotify && (layer.Map == null || layer.Map.Pointer != finalMap.Pointer))
                    layer.Map = new RivetMap(finalMap);
                layer.MarkModified();
            }
            editor.Component?.TryCast<PlateStructure>()?.RequestMeshRefresh();

            if (!loggedMirror)
            {
                loggedMirror = true;
                Plugin.ModLog.LogInfo($"Mirror rivets: mirrored +{plan.Adds.Count}/-{plan.Deletes.Count}/~{plan.Moves.Count}");
            }
        }
        finally { mirroring = false; }
    });

    static List<RivetMirrorMath.Node> ReadNodes(RivetMap map)
    {
        var list = new List<RivetMirrorMath.Node>();
        var nodes = map.nodes;
        if (nodes == null) return list;
        for (int i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            if (n == null || (n.flags & RivetFlags.Delete) != 0) continue;
            bool isAuto = (n.flags & RivetFlags.Auto) != 0;
            var p = map.GetNodePosition(i);
            int faceIdx = n.face != null ? n.face.index : -1;
            int nextIdx = n.next != null ? n.next.index : -1;
            int prevIdx = n.prev != null ? n.prev.index : -1;
            list.Add(new RivetMirrorMath.Node(i, new N3(p.x, p.y, p.z), faceIdx, n.profile, nextIdx, prevIdx, isAuto));
        }
        return list;
    }

    static List<N3> ReadFaceCentroids(EditMesh mesh)
    {
        var list = new List<N3>(mesh.faces.Count);
        for (int i = 0; i < mesh.faces.Count; i++)
        {
            var corners = HoleQuality.Corners(mesh.faces[i], v => HoleQuality.ToNum(v.position));
            var c = corners.Length > 0 ? corners.Aggregate(N3.Zero, (a, p) => a + p) / corners.Length : N3.Zero;
            list.Add(c);
        }
        return list;
    }
}
