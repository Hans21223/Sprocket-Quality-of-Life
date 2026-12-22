using System.Globalization;
using System.Text;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Sprocket.Vehicles;
using Sprocket.Vehicles.AssetManagement;
using Sprocket.Vehicles.PlateStructures;
using UnityEngine;
using UnityEngine.Rendering;
using N = System.Numerics;

namespace SprocketQoL;

internal record ObjExportPart(int Id, string Name, ObjExportCategory Category, VehicleObject Part);

/// Exports player-built PlateStructure geometry without moving, rebuilding or changing any vehicle part.
/// Base-game prebuilt models, non-readable Unity asset meshes, decals, and game textures are never exported.
internal static class ObjTankExport
{
    static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    internal static bool DefaultIncluded(ObjExportCategory category) => ObjExportPolicy.DefaultIncluded(category);

    internal static List<ObjExportPart> CollectParts(DesignEditor editor)
    {
        var parts = new List<ObjExportPart>();
        var seen = new HashSet<int>();
        foreach (var part in editor.AllParts())
        {
            int id = (int)part.VUID;
            if (!seen.Add(id)) continue;
            var structure = DesignEditor.Each(part.Components).Select(c => c?.TryCast<PlateStructure>()).FirstOrDefault(s => s != null);
            if (structure == null) continue; // Base-game prebuilt parts have no PlateStructure and are excluded.
            var category = Category(part);
            if (category == null) continue;
            string name = !string.IsNullOrWhiteSpace(structure.Blueprint?.Name) ? structure.Blueprint.Name : part.name;
            if (part.IsVehicleRoot) name = "Main hull";
            if (string.IsNullOrWhiteSpace(name)) name = "Plate structure";
            parts.Add(new(id, name, category.Value, part));
        }
        return parts;
    }

    static ObjExportCategory? Category(VehicleObject part)
    {
        var componentIds = DesignEditor.Each(part.Components).Where(c => c != null).Select(c => c.ComponentTypeID);
        return ObjExportPolicy.Classify(componentIds, part.IsVehicleRoot);
    }

    internal static string Export(DesignEditor editor, IReadOnlySet<int> selectedIds, string destinationPath)
    {
        if (editor.Core?.Target == null || !editor.IsReady || editor.IsBusy)
            throw new InvalidOperationException("Open a tank in the editor before exporting.");
        string destination = Path.GetFullPath(destinationPath);
        if (!string.Equals(Path.GetExtension(destination), ".obj", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a file ending in .obj.");
        string directory = Path.GetDirectoryName(destination)!;
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("The export folder no longer exists.");
        string stem = Path.GetFileNameWithoutExtension(destination);
        if (stem.IndexOfAny(new[] { '\r', '\n', '#', '\0' }) >= 0)
            throw new ArgumentException("The export file name contains characters OBJ cannot store safely.");
        string safeStem = string.Concat(stem.Select(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-' ? c : '_'));
        if (string.IsNullOrWhiteSpace(safeStem)) safeStem = "tank";
        string mtlName = safeStem + ".mtl";
        string mtlPath = Path.Combine(directory, mtlName);
        if (File.Exists(destination) || File.Exists(mtlPath))
            throw new IOException("Choose a new export name. Existing OBJ and material files are kept.");
        var state = new ExportState(editor, selectedIds);
        state.Read(); // All native reads succeed before any file is published.
        string stage = Path.Combine(directory, ".qol-obj-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        bool mtlMoved = false, objMoved = false;
        try
        {
            File.WriteAllText(Path.Combine(stage, mtlName), state.MaterialText.ToString(), new UTF8Encoding(false));
            using (var writer = new StreamWriter(Path.Combine(stage, Path.GetFileName(destination)), false, new UTF8Encoding(false), 64 * 1024))
                ObjMeshFormat.WriteTo(new(state.Meshes.ToArray()), writer, mtlName);
            File.Move(Path.Combine(stage, mtlName), mtlPath); mtlMoved = true;
            File.Move(Path.Combine(stage, Path.GetFileName(destination)), destination); objMoved = true;
        }
        catch
        {
            if (objMoved) File.Delete(destination);
            if (mtlMoved) File.Delete(mtlPath);
            throw;
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, true);
        }
        return $"Exported {state.Meshes.Count} player-built plate structure meshes (flat colours only; base-game prebuilt models and textures are excluded). All parts keep their position and size.\n{destination}";
    }

    sealed record RawMesh(N.Vector3[] Points, N.Vector3[] Normals, N.Vector2[] UV, int[][] Faces, int[] Submeshes);

    sealed class ExportState
    {
        readonly DesignEditor editor;
        readonly IReadOnlySet<int> selected;
        readonly Dictionary<int, VehicleObject> parts;
        readonly Dictionary<IntPtr, VehicleObject> modelOwners = new();
        readonly Dictionary<IntPtr, RawMesh?> meshCache = new();
        readonly HashSet<IntPtr> seen = new(), ignored = new();
        readonly Dictionary<IntPtr, string> materials = new();
        readonly N.Matrix4x4 worldToVehicle;
        internal readonly List<ObjMeshData> Meshes = new();
        internal readonly StringBuilder MaterialText = new("# Sprocket player-built plate structure materials (flat colours only)\n");
        int vertices, faces;

        internal ExportState(DesignEditor editor, IReadOnlySet<int> selected)
        {
            this.editor = editor; this.selected = selected;
            parts = editor.AllParts().GroupBy(p => (int)p.VUID).ToDictionary(g => g.Key, g => g.First());
            var root = parts.Values.FirstOrDefault(p => p.IsVehicleRoot)?.VehicleTransform ??
                parts.Values.Select(p => p.VehicleTransform?.Root).FirstOrDefault(p => p != null);
            if (root == null) throw new InvalidOperationException("The tank's coordinate frame is unavailable.");
            Vector3 o = root.WorldToVehicleSpace(Vector3.zero);
            worldToVehicle = ObjExportGeometry.FromBasis(V(o), V(root.WorldToVehicleSpace(Vector3.right) - o),
                V(root.WorldToVehicleSpace(Vector3.up) - o), V(root.WorldToVehicleSpace(Vector3.forward) - o));
        }

        internal void Read()
        {
            // Only register render groups directly owned by a selected PlateStructure component.
            // Stock components (turret rings, engines, tracks, cannons, fittings, etc.) are never registered.
            foreach (var part in parts.Values)
            {
                if (!selected.Contains((int)part.VUID)) continue;
                foreach (var component in DesignEditor.Each(part.Components))
                    if (component?.TryCast<PlateStructure>() is { models: { } models })
                        for (int i = 0; i < models.Count; i++)
                            if (models[i] is { } group) modelOwners[group.Pointer] = part;
            }

            var gateway = editor.Core!.Target.Cast<IVehicleGateway>();
            if (gateway.RendererRegister?.Groups is { } groups)
                foreach (var group in DesignEditor.Each(groups))
                {
                    if (group == null) continue;
                    if (group.shadow?.Renderer is { } shadow) ignored.Add(shadow.Pointer);
                    if (group.lods is not { } lods) continue;
                    VehicleRenderer? chosen = null;
                    for (int i = 0; i < lods.Length; i++)
                        if (lods[i]?.Renderer is { } r)
                        {
                            ignored.Add(r.Pointer); // never export duplicate low LODs or shadow proxies
                            chosen ??= lods[i];
                        }
                    if (chosen?.Renderer is not { } renderer) continue;
                    if (!modelOwners.TryGetValue(group.Pointer, out var owner)) continue;
                    AddRenderer(renderer, owner, group.Materials);
                }

            // Fallback: MeshRenderers directly under a selected PlateStructure component.
            foreach (var part in parts.Values)
            {
                if (!selected.Contains((int)part.VUID)) continue;
                foreach (var component in DesignEditor.Each(part.Components))
                {
                    if (component?.TryCast<PlateStructure>() is not { } structure) continue;
                    foreach (var renderer in structure.GetComponentsInChildren<MeshRenderer>(true))
                    {
                        if (ignored.Contains(renderer.Pointer) || seen.Contains(renderer.Pointer)) continue;
                        if (renderer.GetComponentInParent<PlateStructure>()?.Pointer != structure.Pointer) continue;
                        AddRenderer(renderer, part, null);
                    }
                }
            }
            if (Meshes.Count == 0) throw new InvalidOperationException("The selected plate structures contain no exportable geometry.");
        }

        void AddRenderer(Renderer renderer, VehicleObject owner, Il2CppReferenceArray<VehicleMaterial>? originals)
        {
            if (!seen.Add(renderer.Pointer)) return;
            if (renderer.shadowCastingMode == ShadowCastingMode.ShadowsOnly) return;
            if (renderer.TryCast<MeshRenderer>() is null) return;
            if (renderer.GetComponent<MeshFilter>()?.sharedMesh is not { } mesh) return;
            // Only runtime-generated readable player meshes are exported; never rip non-readable GPU assets.
            if (!mesh.isReadable) return;
            AddMesh(mesh, renderer.transform.localToWorldMatrix, renderer, owner, originals);
        }

        void AddMesh(Mesh mesh, Matrix4x4 localToWorld, Renderer renderer, VehicleObject owner, Il2CppReferenceArray<VehicleMaterial>? originals)
        {
            RawMesh? raw;
            try
            {
                if (!meshCache.TryGetValue(mesh.Pointer, out raw)) meshCache[mesh.Pointer] = raw = ReadMesh(mesh);
            }
            catch (Exception ex) { throw new InvalidOperationException($"Could not read geometry for {owner.name}/{renderer.name}. No OBJ was saved: {ex.Message}", ex); }
            if (raw == null || raw.Faces.Length == 0) return;
            N.Matrix4x4 world = Matrix(localToWorld), output = world * worldToVehicle * N.Matrix4x4.CreateScale(-1, 1, 1);
            N.Matrix4x4 outputNormal = ObjExportGeometry.NormalMatrix(output);
            bool reverse = ObjExportGeometry.ReverseWinding(output);
            var points = raw.Points.Select(p => N.Vector3.Transform(p, output)).ToArray();
            var normals = raw.Normals.Length == raw.Points.Length ? raw.Normals.Select(n => ObjExportGeometry.ApplyNormalMatrix(n, outputNormal)).ToArray() : null;
            var indices = raw.Faces.Select(f => reverse ? f.Reverse().ToArray() : f.ToArray()).ToArray();
            var faceMaterials = new string[indices.Length];
            var nativeMaterials = renderer.sharedMaterials;
            var submeshMaterials = new Dictionary<int, string>();
            foreach (int s in raw.Submeshes.Distinct())
            {
                Material? material = originals != null && s < originals.Length ? originals[s]?.Material : null;
                material ??= s < nativeMaterials.Length ? nativeMaterials[s] : null;
                submeshMaterials.Add(s, MaterialName(material));
            }
            for (int f = 0; f < indices.Length; f++) faceMaterials[f] = submeshMaterials[raw.Submeshes[f]];
            var corners = indices.Select(f => f.Select(i => new ObjCorner(i, raw.UV.Length == points.Length ? i : -1, normals != null ? i : -1)).ToArray()).ToArray();
            Add(new(owner.name + "_" + ((int)owner.VUID).ToString(Invariant) + "_" + Meshes.Count.ToString(Invariant), points, indices,
                raw.UV.Length == points.Length ? raw.UV : null, normals, corners, faceMaterials));
        }

        void Add(ObjMeshData mesh)
        {
            if ((vertices += mesh.Vertices.Length) > ObjMeshFormat.MaxVertices || (faces += mesh.Faces.Length) > ObjMeshFormat.MaxFaces || Meshes.Count >= ObjMeshFormat.MaxMeshes)
                throw new InvalidOperationException("The selected geometry exceeds the OBJ import/export limits. Export fewer parts in separate files.");
            Meshes.Add(mesh);
        }

        string MaterialName(Material? material)
        {
            var key = material?.Pointer ?? IntPtr.Zero;
            if (materials.TryGetValue(key, out var existing)) return existing;
            string name = "material_" + materials.Count.ToString(Invariant);
            materials[key] = name;
            Color colour = Color.white;
            if (material != null)
            {
                foreach (string candidate in new[] { "_BaseColor", "_Color", "_BaseColour" })
                    if (material.HasColor(candidate)) { colour = material.GetColor(candidate); break; }
            }
            // Flat colour only: base-game textures are never exported.
            MaterialText.Append("\nnewmtl ").Append(name).Append("\nKa 0 0 0\nKd ").Append(F(colour.r)).Append(' ').Append(F(colour.g)).Append(' ').Append(F(colour.b))
                .Append("\nKs 0 0 0\nNs 1\nd ").Append(F(Math.Clamp(colour.a, 0, 1))).Append("\nillum 1\n");
            return name;
        }
    }

    static RawMesh? ReadMesh(Mesh mesh)
    {
        if (!mesh.isReadable) return null;
        var points = mesh.vertices.Select(V).ToArray();
        var normals = mesh.normals.Select(V).ToArray();
        var uv = mesh.uv.Select(v => new N.Vector2(v.x, v.y)).ToArray();
        if (points.Length == 0 || points.Length > ObjMeshFormat.MaxVertices)
            throw new InvalidOperationException("The mesh has no vertices or exceeds the export limit.");
        var faces = new List<int[]>(); var submeshes = new List<int>();
        for (int s = 0; s < mesh.subMeshCount; s++)
        {
            MeshTopology topology = mesh.GetTopology(s);
            if (topology is MeshTopology.Lines or MeshTopology.LineStrip or MeshTopology.Points) continue;
            int[] indices = mesh.GetIndices(s, true).ToArray();
            int count = topology == MeshTopology.Quads ? 4 : topology == MeshTopology.Triangles ? 3 : 0;
            if (count == 0 || indices.Length % count != 0) throw new InvalidOperationException("The mesh uses unsupported or incomplete polygon topology.");
            for (int i = 0; i < indices.Length; i += count)
            {
                var face = indices.Skip(i).Take(count).ToArray();
                if (face.Any(v => v < 0 || v >= points.Length)) throw new InvalidOperationException("The mesh has out-of-range face indices.");
                if (face.Distinct().Count() != count || !ObjExportGeometry.HasSurface(points, face)) continue;
                faces.Add(face); submeshes.Add(s);
            }
        }
        if (normals.Length != points.Length)
        {
            normals = new N.Vector3[points.Length];
            foreach (var face in faces)
                for (int i = 1; i < face.Length - 1; i++)
                {
                    var normal = N.Vector3.Cross(points[face[i]] - points[face[0]], points[face[i + 1]] - points[face[0]]);
                    normals[face[0]] += normal; normals[face[i]] += normal; normals[face[i + 1]] += normal;
                }
            for (int i = 0; i < normals.Length; i++)
                if (normals[i].LengthSquared() > 1e-15f) normals[i] = N.Vector3.Normalize(normals[i]);
        }
        return new(points, normals, uv, faces.ToArray(), submeshes.ToArray());
    }

    static N.Vector3 V(Vector3 p) => new(p.x, p.y, p.z);
    static N.Matrix4x4 Matrix(Matrix4x4 m) => new(m.m00, m.m10, m.m20, m.m30, m.m01, m.m11, m.m21, m.m31,
        m.m02, m.m12, m.m22, m.m32, m.m03, m.m13, m.m23, m.m33);
    static string F(float number) => number.ToString("R", Invariant);
}
