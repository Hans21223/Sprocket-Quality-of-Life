using HarmonyLib;
using Sprocket.PlateMesh;
using Sprocket.PlateMesh.Rivets;
using Sprocket.Vehicles.PlateStructures.Design;
using Sprocket.Vehicles.PlateStructures.RivetDesign;
using UnityEngine;
using N3 = System.Numerics.Vector3;

namespace SprocketQoL;

/// #7: With Mirror (Symmetry) on, adding, moving, or deleting rivets also mirrors the edit onto the opposite side
/// inside the same native RivetEditOperation so Ctrl+Z undoes both sides together.
[HarmonyPatch]
internal static class MirrorRivets
{
    static bool mirroring;

    [HarmonyPrefix, HarmonyPatch(typeof(RivetEditOperation), nameof(RivetEditOperation.NotifyModifications))]
    static void BeforeNotify(RivetEditOperation __instance) => Ui.Guard("Mirror rivets", () =>
    {
        if (mirroring || Plugin.MirrorRivets?.Value == false) return;
        var editor = Hotkeys.Current;
        if (editor == null || !editor.meshEditor.Symmetry) return;
        var initialMap = __instance.InitialMap;
        var finalMap = __instance.FinalMap;
        var mesh = editor.meshEditor.Mesh?.EditMesh;
        if (initialMap == null || finalMap == null || mesh == null) return;

        var initialNodes = ReadNodes(initialMap);
        var finalNodes = ReadNodes(finalMap);
        var faceCentroids = ReadFaceCentroids(mesh);

        var plan = RivetMirrorMath.Compute(initialNodes, finalNodes, faceCentroids);
        if (plan.Adds.Count == 0 && plan.Connects.Count == 0 && plan.Deletes.Count == 0 && plan.Moves.Count == 0) return;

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
            // Delete in descending index order so indices don't shift under earlier deletes.
            foreach (int idx in plan.Deletes.OrderByDescending(i => i))
                finalMap.Delete(idx);
            finalMap.Reindex();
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
            if (n == null) continue;
            var p = map.GetNodePosition(i);
            int faceIdx = n.face != null ? n.face.index : -1;
            int nextIdx = n.next != null ? n.next.index : -1;
            int prevIdx = n.prev != null ? n.prev.index : -1;
            list.Add(new RivetMirrorMath.Node(i, new N3(p.x, p.y, p.z), faceIdx, n.profile, nextIdx, prevIdx));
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
