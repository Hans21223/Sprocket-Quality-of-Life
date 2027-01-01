using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SprocketQoL;

/// Blueprint edits that create or combine add-on structures. Plain JSON, no game code, so they're tested offline.
public static class AddonEdits
{
    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// A palette part in the same format as the game's cube (Parts\cubePlateStructurePart.json): a cube-sized
    /// n-sided cylinder of 5 mm plate, placed from "Addon Structures" and reshaped with the game's own tools.
    public static string RoundAddonPart(string guid, string name, int sides)
    {
        var (meshData, _) = Cylinder(0.125f, 0.25f, sides, 5);
        var src = meshData["mesh"]!;
        var faces = src["faces"]!.AsArray().Select(f => (JsonNode?)new JsonObject { ["v"] = Clone(f!["v"]), ["t"] = Clone(f["t"]) });
        var part = new JsonObject
        {
            ["v"] = "0.0", ["guid"] = guid, ["name"] = name, ["tags"] = new JsonArray("plateStructurePrefab"), ["transform"] = null,
            ["components"] = new JsonArray(new JsonObject
            {
                ["fileID"] = "plateStructurePrefab", ["type"] = "plateStructurePrefab",
                ["info"] = new JsonObject
                {
                    ["v"] = "0.0",
                    ["mesh"] = new JsonObject
                    {
                        ["v"] = "0.0", ["smoothAngle"] = meshData["smoothAngle"]!.GetValue<float>(), ["gridSize"] = 1, ["format"] = "freeform",
                        ["mesh"] = new JsonObject { ["majorVersion"] = 0, ["minorVersion"] = 0, ["vertices"] = Clone(src["vertices"]), ["faces"] = new JsonArray(faces.ToArray()) },
                    },
                },
            }),
        };
        return part.ToJsonString(Indented);
    }

    /// What an edit changes, so the game can apply it in place as one undoable step: the edited design, the mesh id of
    /// each part whose shape changed (and its face count before), parts to remove, parts to move onto a new parent,
    /// and whether in place is possible (not when a changed part shares its settings block with another part).
    public sealed record EditPlan(string DesignJson, Dictionary<int, int> MeshIds, Dictionary<int, int> OldFaces, List<int> Remove,
                                  List<(int Child, int Parent)> Reparent, bool Live, int Focus, string Summary);

    /// Whether the settings blocks of `owners` (one part, or a mirror pair) are used by no other part. A mesh shared only
    /// in the saved file (every unedited palette cube shares one) is fine: in the game each part has its own, checked when applying.
    static bool OwnsMesh(Dictionary<int, JsonObject> objects, ICollection<int> owners)
    {
        var ids = owners.Select(v => Conversion.Id(objects[v], "structureBlueprintVuid")).ToHashSet();
        return objects.All(kv => owners.Contains(kv.Key) || kv.Value["structureBlueprintVuid"] is not JsonValue id || !ids.Contains(id.GetValue<int>()));
    }

    static readonly Matrix4x4 Flip = Matrix4x4.CreateScale(-1, 1, 1);

    /// The parts the game moves in battle ("dynamic" in their part files): a turret ring, trunnions, a gun barrel.
    static readonly HashSet<string> MovingParts = new() { Conversion.RingGuid, DrawingMounts.TrunnionGuid, "c56166b7-89f3-4791-9a22-a9c3c8e8ce16" };

    /// Where the game shows the image of part `v` shown twice, `shape` being where the part itself shows: mirrored across
    /// the centre plane of its nearest moving parent (on an off-centre turret, across that turret's centre), else across
    /// the vehicle's (PlateStructure.GetMirrorMatrix: GetFirstPlaceTarget(Dynamic), else the vehicle root).
    static Matrix4x4 MirrorImage(Dictionary<int, JsonObject> objects, Dictionary<int, Matrix4x4> world, int v, Matrix4x4 shape)
    {
        for (int p = Conversion.Id(objects[v], "pvuid"); p >= 0 && objects.TryGetValue(p, out var o); p = Conversion.Id(o, "pvuid"))
            if (MovingParts.Contains(Conversion.GuidOf(o)) && Matrix4x4.Invert(world[p], out var into)) return shape * into * Flip * world[p];
        return shape * Flip;
    }

    /// Where a part's shape sits: mirrored along its own x only as the flipped one of a linked mirror twin pair. The game
    /// shows a part of its own (or one shown twice) as saved, Flipped or not: PlateStructure.Mirrored reads only the twin's
    /// runtime mark (a flags-3 add-on read as mirrored made Set origin move it by twice its box's offset).
    internal static Matrix4x4 Shape(JsonObject o, Matrix4x4 world) =>
        ((o["flags"]?.GetValue<int>() ?? 0) & 1) != 0 && o["transform"]?["mirrorVuid"] is JsonValue m && m.TryGetValue<int>(out int t)
        && t >= 0 && t != Conversion.Id(o, "vuid") ? Flip * world : world;

    /// Part `v`'s mirror twin when it really is one: linked both ways, the same mesh, and its shape the mirror image across
    /// the vehicle's centre (a link left over from moving one side with Mirror off doesn't count).
    static int? Twin(Dictionary<int, JsonObject> objects, JsonArray blocks, Dictionary<int, Matrix4x4> world, int v)
    {
        var o = objects[v];
        int? Mesh(JsonObject x) => x["structureBlueprintVuid"] is JsonValue id ? Block(blocks, id.GetValue<int>())["blueprint"]?["bodyMeshVuid"]?.GetValue<int>() : null;
        if (o["transform"]?["mirrorVuid"] is not JsonValue mv || !mv.TryGetValue<int>(out int t) || t == v || !objects.TryGetValue(t, out var twin)
            || twin["transform"]?["mirrorVuid"]?.GetValue<int>() != v || Mesh(o) is not int mesh || Mesh(twin) != mesh) return null;
        return Conversion.Near(Shape(o, world[v]) * Flip, Shape(twin, world[t])) ? t : null;
    }

    /// A part saved once that the game shows twice: marked mirrored, with no twin part. The second one (its image) is its
    /// shape reflected across the centre plane of its nearest moving parent, else the vehicle's (MirrorImage).
    static bool Imaged(Dictionary<int, JsonObject> objects, int v) =>
        ((objects[v]["flags"]?.GetValue<int>() ?? 0) & 4) != 0
        && !(objects[v]["transform"]?["mirrorVuid"] is JsonValue m && m.TryGetValue<int>(out int t) && t != v && objects.ContainsKey(t));

    /// A part stops being one of a mirror pair: no twin, and no mirrored mark (with the mark and no twin the game would
    /// show an image of it on the other side).
    internal static void Unlink(JsonObject o)
    {
        o["transform"]!["mirrorVuid"] = -1;
        o["flags"] = (o["flags"]?.GetValue<int>() ?? 0) & ~4;
    }

    /// Mirrors shape `meshData` along its own x in place, as a mirror image shows it: faces wound back outward, each
    /// face's thickening settings and rivets kept on the same corners. A part of its own can't be shown mirrored by its
    /// marks (the game mirrors a shape only for a mirror twin or an image; Flipped doesn't), so its points must be.
    static void MirrorShape(JsonObject meshData)
    {
        var source = Clone(meshData).AsObject();
        var mesh = meshData["mesh"]!.AsObject();
        foreach (var key in new[] { "vertices", "edges", "edgeFlags", "faces" }) mesh[key] = new JsonArray();
        if (meshData["rivets"] is JsonObject rivets) { rivets["profiles"] = new JsonArray(); rivets["nodes"] = new JsonArray(); }
        Append(mesh, meshData["rivets"]?.AsObject(), source["mesh"]!.AsObject(), source["rivets"]?.AsObject(), Flip);
    }

    /// Part `o` stops being shown twice: its image, `source` (its shape before the edit) placed by `imageIntoShape` (the
    /// image's place in the part's own shape coordinates), becomes part of its own shape instead, so what shows stays the same.
    static void BakeImage(JsonObject o, Matrix4x4 imageIntoShape, JsonObject meshData, JsonObject source, List<JsonObject> structures, double armour)
    {
        Append(meshData["mesh"]!.AsObject(), meshData["rivets"]?.AsObject(), source["mesh"]!.AsObject(), source["rivets"]?.AsObject(), imageIntoShape);
        foreach (var s in structures) s["armourVolume"] = s["armourVolume"]!.GetValue<double>() + armour;
        Unlink(o);
    }

    /// Face count of every part's hand-made shape in a design (parts without one are left out).
    public static Dictionary<int, int> FaceCounts(string json) =>
        PartShapes(Conversion.Parse(json)).ToDictionary(p => p.Vuid, p => p.Data["mesh"]!["faces"]!.AsArray().Count);

    /// Every part's shape as the game saves it, whatever order its points, edges and faces are listed in: each face's
    /// corners (exact positions, from the lowest), thicknesses and corner modes, the marked edges, the smoothing angle and
    /// the rivet count. A moved point, a changed thickness or corner mode, or a lost weld mark or rivet changes it.
    /// `full` false: only where the faces are, for comparing with a plan the game may tidy as it loads it.
    public static Dictionary<int, string> ShapeKeys(string json, bool full = true) =>
        PartShapes(Conversion.Parse(json)).ToDictionary(p => p.Vuid, p => ShapeKey(p.Data, full));

    static IEnumerable<(int Vuid, JsonNode Data)> PartShapes(JsonObject b)
    {
        var blocksById = b["blueprints"]!.AsArray().Where(x => x != null).ToDictionary(x => Conversion.Id(x!, "id"));
        var meshesById = b["meshes"]!.AsArray().Where(x => x != null).ToDictionary(x => Conversion.Id(x!, "vuid"));
        foreach (var (vuid, o) in Conversion.Objects(b))
        {
            var id = o["structureBlueprintVuid"];
            var mesh = (id == null ? null : blocksById.GetValueOrDefault(id.GetValue<int>()))?["blueprint"]?["bodyMeshVuid"];
            if (mesh != null && meshesById.GetValueOrDefault(mesh.GetValue<int>())?["meshData"] is { } data && data["mesh"]?["faces"] is JsonArray)
                yield return (vuid, data);
        }
    }

    static string ShapeKey(JsonNode data, bool full)
    {
        var mesh = data["mesh"]!;
        var xyz = mesh["vertices"]!.AsArray().Select(n => n!.GetValue<float>()).ToArray();
        string P(int i) => FormattableString.Invariant($"{xyz[3 * i]:R},{xyz[3 * i + 1]:R},{xyz[3 * i + 2]:R}");
        // Numbers as the game holds them (32-bit), so "5" and "5.0" agree.
        static string N(JsonNode? n) => n is JsonValue v && v.TryGetValue(out float x) ? FormattableString.Invariant($"{x:R}") : n?.ToJsonString() ?? "";
        var faces = new List<string>();
        foreach (var f in mesh["faces"]!.AsArray())
        {
            var t = f!["t"]?.AsArray();
            long modes = f["tm"]?.GetValue<long>() ?? 0; // a byte per corner; "te" (edge numbers) depends on the listing order
            var corners = f["v"]!.AsArray().Select((n, k) => full ? $"{P(n!.GetValue<int>())}/{N(t?[k])}/{(modes >> (8 * k)) & 0xFF}" : P(n!.GetValue<int>())).ToArray();
            int first = Enumerable.Range(0, corners.Length).MinBy(k => corners[k], StringComparer.Ordinal);
            faces.Add(string.Join(";", corners[first..].Concat(corners[..first])));
        }
        if (!full) return string.Join("|", faces.OrderBy(s => s, StringComparer.Ordinal));
        var ends = mesh["edges"]?.AsArray();
        var marks = new List<string>();
        if (ends != null && mesh["edgeFlags"] is JsonArray flags)
            for (int e = 0; e < flags.Count && 2 * e + 1 < ends.Count; e++)
                if (flags[e]!.GetValue<int>() is int flag and not 0)
                {
                    var (a, b) = (P(ends[2 * e]!.GetValue<int>()), P(ends[2 * e + 1]!.GetValue<int>()));
                    marks.Add((string.CompareOrdinal(a, b) < 0 ? a + "-" + b : b + "-" + a) + "=" + flag);
                }
        return string.Join("|", faces.OrderBy(s => s, StringComparer.Ordinal)) + "#" + string.Join("|", marks.OrderBy(s => s, StringComparer.Ordinal))
               + "#" + N(data["smoothAngle"]) + "#" + (data["rivets"]?["nodes"]?.AsArray().Count ?? 0);
    }

    /// The mesh number part `vuid`'s structure uses in a design.
    public static int MeshIdOf(string json, int vuid)
    {
        var b = Conversion.Parse(json);
        var block = Block(b["blueprints"]!.AsArray(), Conversion.Id(Conversion.Objects(b)[vuid], "structureBlueprintVuid"));
        return Conversion.Id(block["blueprint"]!, "bodyMeshVuid");
    }

    public enum OriginMode { WholeShapeBounds, SelectedPointsCenter, SelectedPointsBounds, BottomBase, CenterlineX0 }

    /// Blender's Origin to Geometry: part `part` (and its mirror twin) gets its origin in the middle of its shape's box.
    /// The shape stays where it shows (its points move the other way), and so do the parts attached to it.
    public static EditPlan PlanOrigin(string json, int part) => PlanOrigin(json, part, OriginMode.WholeShapeBounds);

    /// Moves the origin to the whole shape's box, bottom base, centerline X=0, the mean of the unique selected points,
    /// or their box's centre. Point IDs use the saved mesh's vertex order. A live caller can supply the complete
    /// captured vertex positions to reject a selection whose vertex order or coordinates changed before saving.
    public static EditPlan PlanOrigin(string json, int part, OriginMode mode, IReadOnlyCollection<int>? selectedPoints = null,
                                      IReadOnlyList<Vector3>? expectedPositions = null)
    {
        if (mode is not (OriginMode.WholeShapeBounds or OriginMode.SelectedPointsCenter or OriginMode.SelectedPointsBounds or OriginMode.BottomBase or OriginMode.CenterlineX0))
            throw new ArgumentOutOfRangeException(nameof(mode), "Unknown origin mode.");
        var b = Conversion.Parse(json);
        var objects = Conversion.Objects(b);
        if (!objects.TryGetValue(part, out var o) || o["structureBlueprintVuid"] == null || o.ContainsKey("mantlet"))
            throw new Exception("Only a hand-made shape (an add-on, hull or turret) has an origin to move.");
        // Validate the selection before OwnMesh clones any shared structure blocks or meshes. Missing, malformed or
        // stale selections must never quietly turn into a whole-shape origin edit.
        var block = Block(b["blueprints"]!.AsArray(), Conversion.Id(o, "structureBlueprintVuid"));
        int sourceMeshId = Conversion.Id(block["blueprint"]!, "bodyMeshVuid");
        if (MeshOf(b["meshes"]!.AsArray(), sourceMeshId)?["mesh"]?["vertices"] is not JsonArray source || source.Count < 3 || source.Count % 3 != 0)
            throw new Exception("The shape has no valid point coordinates.");
        var p = new float[source.Count];
        for (int i = 0; i < source.Count; i++)
        {
            if (source[i] is not JsonValue value || !value.TryGetValue<double>(out double coordinate))
                throw new Exception("The shape has a missing or invalid point coordinate.");
            p[i] = (float)coordinate;
            if (!float.IsFinite(p[i])) throw new Exception("The shape has a non-finite point coordinate.");
        }
        int pointCount = p.Length / 3;
        if (expectedPositions != null)
        {
            if (expectedPositions.Count != pointCount) throw new Exception("The shape changed after its points were selected; select them again.");
            for (int i = 0; i < pointCount; i++)
            {
                var expected = expectedPositions[i];
                if (!float.IsFinite(expected.X) || !float.IsFinite(expected.Y) || !float.IsFinite(expected.Z)
                    || Math.Abs((double)p[3 * i] - expected.X) > 1e-6 || Math.Abs((double)p[3 * i + 1] - expected.Y) > 1e-6
                    || Math.Abs((double)p[3 * i + 2] - expected.Z) > 1e-6)
                    throw new Exception("The shape changed after its points were selected; select them again.");
            }
        }
        int[] ids;
        if (mode is OriginMode.WholeShapeBounds or OriginMode.BottomBase or OriginMode.CenterlineX0)
            ids = Enumerable.Range(0, pointCount).ToArray();
        else
        {
            if (selectedPoints == null || selectedPoints.Count == 0) throw new Exception("Select at least one point before setting the origin.");
            ids = selectedPoints.Distinct().OrderBy(i => i).ToArray();
            if (ids.Length == 0 || ids.Any(i => i < 0 || i >= pointCount))
                throw new Exception("A selected point no longer belongs to this shape; select the points again.");
        }
        double[] min = { double.MaxValue, double.MaxValue, double.MaxValue }, max = { double.MinValue, double.MinValue, double.MinValue }, sum = new double[3];
        foreach (int id in ids)
            for (int axis = 0; axis < 3; axis++)
            {
                double coordinate = p[3 * id + axis];
                min[axis] = Math.Min(min[axis], coordinate); max[axis] = Math.Max(max[axis], coordinate); sum[axis] += coordinate;
            }
        float Centre(int axis) => (float)(mode == OriginMode.SelectedPointsCenter ? sum[axis] / ids.Length : (min[axis] + max[axis]) / 2);
        var before = Conversion.WorldMatrices(objects);
        var c = mode switch
        {
            OriginMode.BottomBase => new Vector3(Centre(0), (float)min[1], Centre(2)),
            OriginMode.CenterlineX0 => ComputeCenterlineOrigin(o, before[part], Centre(1), Centre(2)),
            _ => new Vector3(Centre(0), Centre(1), Centre(2)),
        };
        // A mirrored single part (Imaged) mirrors across its mirror plane; shifting X would drift the mirror image.
        if (Imaged(objects, part)) c.X = 0f;
        double distance = Math.Sqrt((double)c.X * c.X + (double)c.Y * c.Y + (double)c.Z * c.Z);
        string destination = mode switch
        {
            OriginMode.SelectedPointsCenter => "the centre of the selected points",
            OriginMode.SelectedPointsBounds => "the middle of the selected points' bounds",
            OriginMode.BottomBase => "the bottom base of its shape",
            OriginMode.CenterlineX0 => "the centerline (X=0)",
            _ => "the middle of its shape",
        };
        if (distance < 1e-4) throw new Exception($"The origin is already at {destination}.");
        var shifted = new float[p.Length];
        for (int i = 0; i < p.Length; i++)
        {
            shifted[i] = p[i] - (i % 3 == 0 ? c.X : i % 3 == 1 ? c.Y : c.Z);
            if (!float.IsFinite(shifted[i])) throw new Exception("Moving the origin would make the shape's point coordinates invalid.");
        }
        var group = Twin(objects, b["blueprints"]!.AsArray(), before, part) is int twin ? new[] { part, twin } : new[] { part };
        var (structures, meshData) = OwnMesh(b, objects, group, "given a new origin");
        var raw = meshData["mesh"]!["vertices"]!.AsArray();
        for (int i = 0; i < shifted.Length; i++) raw[i] = shifted[i];
        foreach (int v in group)
        {
            var shift = Vector3.Transform(c, Shape(objects[v], Matrix4x4.Identity)); // a flipped part shows its shape mirrored along x
            var t = objects[v]["transform"]!.AsObject();
            Conversion.WriteTransform(t, Matrix4x4.CreateTranslation(shift) * Conversion.Local(t));
            foreach (var child in objects.Values.Where(x => x["pvuid"]?.GetValue<int>() == v))
            {
                var ct = child["transform"]!.AsObject();
                Conversion.WriteTransform(ct, Conversion.Local(ct) * Matrix4x4.CreateTranslation(-shift));
            }
        }
        // Nothing may move: every other part where it was, and the shape where it showed.
        var after = Conversion.WorldMatrices(Conversion.Objects(b));
        foreach (var (id, matrix) in after)
            if (group.Contains(id) ? !Conversion.Near(Matrix4x4.CreateTranslation(-c) * Shape(objects[id], matrix), Shape(objects[id], before[id])) : !Conversion.Near(matrix, before[id]))
                throw new Exception($"Part {id} would move; origin unchanged.");
        var meshId = Conversion.Id(structures[0], "bodyMeshVuid");
        int faces = meshData["mesh"]!["faces"]!.AsArray().Count;
        return new EditPlan(b.ToJsonString(Indented), group.ToDictionary(v => v, _ => meshId), group.ToDictionary(v => v, _ => faces), new(), new(), false, part,
                            $"Origin of part {string.Join(" and its twin ", group)} moved {distance * 1000:0} mm to {destination}.");
    }

    static Vector3 ComputeCenterlineOrigin(JsonObject o, Matrix4x4 world, float midY, float midZ)
    {
        var shape = Shape(o, world);
        if (!Matrix4x4.Invert(shape, out var intoShape)) return new Vector3(0f, midY, midZ);
        var worldMid = Vector3.Transform(new Vector3(0f, midY, midZ), shape);
        var onCenterlineLocal = Vector3.Transform(new Vector3(0f, worldMid.Y, worldMid.Z), intoShape);
        return new Vector3(onCenterlineLocal.X, midY, midZ);
    }

    /// The most points a cloth sheet has (Cloth 2.0 async drape & PlanDrape).
    public const int MaxClothPoints = 16000;

    /// What a drape lands on: every other shape, only the picked parts (with their mirror twins), or all but those.
    public enum LandsOn { Everything, Only, AllBut }

    /// How a cloth drapes: points `Cell` apart; `Hole` the share of each cell left open, a net's mesh (0: solid cloth);
    /// `Stiffness` how hard it resists bending (0.15 drapes like canvas); what it lands on, `Parts` being the picked parts.
    /// `HoleSize` (metres): a net's holes that small, the settled sheet's cells cut into finer ones (0, or bigger than a
    /// cell's hole: one hole a cell).
    public sealed record DrapeOptions(float Cell = 0.1f, float Hole = 0, float Stiffness = 0.15f, LandsOn LandsOn = LandsOn.Everything,
                                      IReadOnlyCollection<int>? Parts = null, float HoleSize = 0);

    /// 100% pure System.Numerics snapshot prepared on the Main Thread for IL2CPP-safe background cloth simulation
    /// and instant (< 10 ms) post-drape mesh rebuilds without re-running physics.
    public sealed class PreparedDrape
    {
        public string DesignJson { get; init; } = "";
        public int PartVuid { get; init; }
        public int[] Group { get; init; } = System.Array.Empty<int>();
        public Matrix4x4 IntoShape { get; init; }
        public Vector3 Corner { get; init; }
        public Vector3 Across { get; init; }
        public Vector3 Along { get; init; }
        public List<(Vector3 A, Vector3 B, Vector3 C)> SolidTriangles { get; init; } = new();
        public List<Cloth.Capsule> Capsules { get; init; } = new();
        public float Floor { get; init; }
        public bool[]? Pinned { get; init; }
        public bool[]? ActiveMask { get; init; }
        public int ThicknessMm { get; init; } = 1;
        public Vector3 AddOnBoundsMin { get; init; }
        public Vector3 AddOnBoundsMax { get; init; }
        public Matrix4x4 ShapeMatrix { get; init; }
        public ClothNetBuilder.BootProfile? BootProfile { get; init; }
        public int TargetMeshId { get; init; }
        public ClothNetBuilder.ClothBuildOptions Options { get; init; } = new();
    }

    /// Stage A (Main Thread, < 4 ms): extracts all pure System.Numerics triangles, capsules, pins, and custom
    /// top-polygon active masks from the blueprint JSON, skipping `hiddenParts` (F2/F3).
    public static PreparedDrape PrepareDrape(
        string json,
        int part,
        ClothNetBuilder.ClothBuildOptions opt,
        LandsOn landsOn,
        IReadOnlyCollection<int>? pickedParts,
        IReadOnlyCollection<int>? hiddenParts,
        LiveShapes? live,
        IReadOnlyDictionary<int, List<(Vector3 A, Vector3 B, Vector3 C)>>? boxes,
        IReadOnlyDictionary<int, List<Cloth.Capsule>>? capsules,
        IReadOnlyList<Vector3>? selectedPinLocalPoints = null)
    {
        var b = Conversion.Parse(json);
        var objects = Conversion.Objects(b);
        if (!objects.TryGetValue(part, out var o) || Conversion.GuidOf(o) != Conversion.AddonGuid)
            throw new Exception("Only an add-on can become cloth; select one.");

        var blocks = b["blueprints"]!.AsArray();
        var meshes = b["meshes"]!.AsArray();
        var before = Conversion.WorldMatrices(objects);
        var group = Twin(objects, blocks, before, part) is int twin ? new[] { part, twin } : new[] { part };
        var (At, ImageAt, _) = Placement(objects, before, live);

        var picked = (pickedParts ?? System.Array.Empty<int>()).Where(objects.ContainsKey)
            .SelectMany(v => Twin(objects, blocks, before, v) is int t ? new[] { v, t } : new[] { v }).ToHashSet();
        var hidden = (hiddenParts ?? System.Array.Empty<int>()).ToHashSet();

        bool SkipPart(int v) =>
            group.Contains(v) || hidden.Contains(v)
            || (landsOn == LandsOn.Only ? !picked.Contains(v) : landsOn == LandsOn.AllBut && picked.Contains(v));

        var solid = new List<(Vector3 A, Vector3 B, Vector3 C)>();
        foreach (var (v, x) in objects)
        {
            if (SkipPart(v) || x["structureBlueprintVuid"] is not JsonValue id) continue;
            if (MeshOf(meshes, Conversion.Id(Block(blocks, id.GetValue<int>())["blueprint"]!, "bodyMeshVuid"))?["mesh"] is not JsonObject mesh) continue;
            var raw = mesh["vertices"]!.AsArray().Select(MeshCut.F).ToArray();
            var faces = mesh["faces"]!.AsArray().Select(f => f!["v"]!.AsArray().Select(i => i!.GetValue<int>()).ToArray()).ToList();
            foreach (var at in Imaged(objects, v) ? new[] { At(v), ImageAt(v) } : new[] { At(v) })
            {
                var w = Enumerable.Range(0, raw.Length / 3).Select(i => Vector3.Transform(new Vector3(raw[3 * i], raw[3 * i + 1], raw[3 * i + 2]), at)).ToArray();
                bool mirrored = at.GetDeterminant() < 0;
                bool open = OpenEdges(w, faces) > 0;
                foreach (var f in faces)
                    for (int k = 1; k + 1 < f.Length; k++)
                    {
                        var (a, c, e) = mirrored ? (w[f[0]], w[f[k + 1]], w[f[k]]) : (w[f[0]], w[f[k]], w[f[k + 1]]);
                        solid.Add((a, c, e));
                        if (open) solid.Add((a, e, c));
                    }
            }
        }

        foreach (var (v, tris) in boxes ?? new Dictionary<int, List<(Vector3 A, Vector3 B, Vector3 C)>>())
            if (!SkipPart(v)) solid.AddRange(tris);

        var capList = new List<Cloth.Capsule>();
        foreach (var (v, caps) in capsules ?? new Dictionary<int, List<Cloth.Capsule>>())
            if (!SkipPart(v)) capList.AddRange(caps);

        if (solid.Count == 0 && capList.Count == 0 && opt.Style is not (ClothNetBuilder.ClothStyle.CanvasBoot or ClothNetBuilder.ClothStyle.RolledTarp))
            throw new Exception(landsOn == LandsOn.Only ? "None of the selected parts has a shape for the cloth to land on." : "There's nothing for the cloth to land on.");

        float floor = float.MaxValue;
        foreach (var t in solid) floor = MathF.Min(floor, MathF.Min(t.A.Y, MathF.Min(t.B.Y, t.C.Y)));
        foreach (var c in capList) floor = MathF.Min(floor, MathF.Min(c.A.Y, c.B.Y) - c.Radius);
        if (floor == float.MaxValue) floor = 0f;

        var addonBlock = Block(blocks, Conversion.Id(o, "structureBlueprintVuid"))["blueprint"]!;
        int targetMeshId = Conversion.Id(addonBlock, "bodyMeshVuid");
        var blank = MeshOf(meshes, targetMeshId)?["mesh"] as JsonObject
            ?? throw new Exception("Only hand-made (freeform) add-ons can become cloth.");
        var p = blank["vertices"]!.AsArray().Select(MeshCut.F).ToArray();
        var localVerts = new List<Vector3>(p.Length / 3);
        Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
        for (int i = 0; i + 2 < p.Length; i += 3)
        {
            var pt = new Vector3(p[i], p[i + 1], p[i + 2]);
            localVerts.Add(pt);
            lo = Vector3.Min(lo, pt);
            hi = Vector3.Max(hi, pt);
        }
        var localFaces = blank["faces"]!.AsArray().Select(f => f!["v"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray()).ToList();

        var shape = At(part);
        if (!Matrix4x4.Invert(shape, out var intoShape)) throw new Exception("The add-on's transform can't be inverted.");

        // Transform add-on vertices into Vehicle Space and compute true horizontal XZ oriented basis
        // so rotated/tilted add-ons (even 90 deg on X) never collapse into a 5 mm ribbon!
        var vehicleVerts = new List<Vector3>(localVerts.Count);
        float maxVehY = float.MinValue;
        for (int i = 0; i < localVerts.Count; i++)
        {
            var vp = Vector3.Transform(localVerts[i], shape);
            vehicleVerts.Add(vp);
            if (vp.Y > maxVehY) maxVehY = vp.Y;
        }
        if (maxVehY == float.MinValue) maxVehY = 0f;

        Vector3 uAxis = Vector3.UnitX;
        float bestHorizLenSq = 1e-6f;
        foreach (var f in localFaces)
        {
            for (int k = 0; k < f.Length; k++)
            {
                int a = f[k], cIdx = f[(k + 1) % f.Length];
                if (a < 0 || a >= vehicleVerts.Count || cIdx < 0 || cIdx >= vehicleVerts.Count) continue;
                var d = vehicleVerts[cIdx] - vehicleVerts[a];
                var dh = new Vector3(d.X, 0f, d.Z);
                float lenSq = dh.LengthSquared();
                if (lenSq > bestHorizLenSq)
                {
                    bestHorizLenSq = lenSq;
                    uAxis = Vector3.Normalize(dh);
                }
            }
        }
        Vector3 vAxis = Vector3.Normalize(new Vector3(-uAxis.Z, 0f, uAxis.X));

        float minU = float.MaxValue, maxU = float.MinValue;
        float minV = float.MaxValue, maxV = float.MinValue;
        for (int i = 0; i < vehicleVerts.Count; i++)
        {
            var vp = vehicleVerts[i];
            float pu = vp.X * uAxis.X + vp.Z * uAxis.Z;
            float pv = vp.X * vAxis.X + vp.Z * vAxis.Z;
            if (pu < minU) minU = pu;
            if (pu > maxU) maxU = pu;
            if (pv < minV) minV = pv;
            if (pv > maxV) maxV = pv;
        }
        float spanU = MathF.Max(0.02f, maxU - minU);
        float spanV = MathF.Max(0.02f, maxV - minV);
        var corner = uAxis * minU + vAxis * minV + new Vector3(0f, maxVehY, 0f);
        var across = uAxis * spanU;
        var along = vAxis * spanV;

        // Broad-phase cull solid triangles and capsules outside the cloth's horizontal XZ envelope
        // (preserves accurate `floor` while eliminating ~90% of distant triangles on 800-part tanks).
        float cMinX = MathF.Min(MathF.Min(corner.X, corner.X + across.X), MathF.Min(corner.X + along.X, corner.X + across.X + along.X));
        float cMaxX = MathF.Max(MathF.Max(corner.X, corner.X + across.X), MathF.Max(corner.X + along.X, corner.X + across.X + along.X));
        float cMinZ = MathF.Min(MathF.Min(corner.Z, corner.Z + across.Z), MathF.Min(corner.Z + along.Z, corner.Z + across.Z + along.Z));
        float cMaxZ = MathF.Max(MathF.Max(corner.Z, corner.Z + across.Z), MathF.Max(corner.Z + along.Z, corner.Z + across.Z + along.Z));
        float reach = MathF.Max(across.Length(), along.Length()) + MathF.Max(0.5f, (corner.Y - floor) * 0.55f) + 0.35f;
        float envMinX = cMinX - reach, envMaxX = cMaxX + reach;
        float envMinZ = cMinZ - reach, envMaxZ = cMaxZ + reach;

        var culledSolid = new List<(Vector3 A, Vector3 B, Vector3 C)>(Math.Min(solid.Count, 4096));
        for (int i = 0; i < solid.Count; i++)
        {
            var t = solid[i];
            float tMaxX = MathF.Max(t.A.X, MathF.Max(t.B.X, t.C.X));
            float tMinX = MathF.Min(t.A.X, MathF.Min(t.B.X, t.C.X));
            if (tMaxX < envMinX || tMinX > envMaxX) continue;
            float tMaxZ = MathF.Max(t.A.Z, MathF.Max(t.B.Z, t.C.Z));
            float tMinZ = MathF.Min(t.A.Z, MathF.Min(t.B.Z, t.C.Z));
            if (tMaxZ < envMinZ || tMinZ > envMaxZ) continue;
            culledSolid.Add(t);
        }
        if (culledSolid.Count > 0) solid = culledSolid;

        var culledCaps = new List<Cloth.Capsule>(capList.Count);
        for (int i = 0; i < capList.Count; i++)
        {
            var c = capList[i];
            float cMaxX2 = MathF.Max(c.A.X, c.B.X) + c.Radius;
            float cMinX2 = MathF.Min(c.A.X, c.B.X) - c.Radius;
            if (cMaxX2 < envMinX || cMinX2 > envMaxX) continue;
            float cMaxZ2 = MathF.Max(c.A.Z, c.B.Z) + c.Radius;
            float cMinZ2 = MathF.Min(c.A.Z, c.B.Z) - c.Radius;
            if (cMaxZ2 < envMinZ || cMinZ2 > envMaxZ) continue;
            culledCaps.Add(c);
        }
        capList = culledCaps;

        // Extract tapered BootProfile from vehicle-space vertices along longest horizontal axis
        ClothNetBuilder.BootProfile? bootProfile = ExtractBootProfile(vehicleVerts);

        float cell = Math.Clamp(opt.Cell, 0.02f, 0.50f);
        var (cols, rows) = Cloth.Size(across.Length(), along.Length(), cell);
        if (cols * rows > MaxClothPoints)
            throw new Exception($"The cloth would have {cols * rows:N0} points; at most {MaxClothPoints:N0} are supported. Increase spacing (now {cell * 100:0} cm) or drape a smaller add-on.");

        bool[]? activeMask = opt.PreserveOutline && opt.Style is ClothNetBuilder.ClothStyle.Tarp or ClothNetBuilder.ClothStyle.CamoNet
            ? ClothNetBuilder.ExtractVehicleTopPolygonMask(vehicleVerts, localFaces, corner, across, along, cols, rows)
            : null;

        bool[]? pinned = BuildPinMask(cols, rows, corner, across, along, intoShape, opt.PinMode, activeMask, selectedPinLocalPoints, cell);
        int thickness = Math.Clamp(opt.ThicknessMm, 1, 10);

        return new PreparedDrape
        {
            DesignJson = json,
            PartVuid = part,
            Group = group,
            IntoShape = intoShape,
            Corner = corner,
            Across = across,
            Along = along,
            SolidTriangles = solid,
            Capsules = capList,
            Floor = floor,
            Pinned = pinned,
            ActiveMask = activeMask,
            ThicknessMm = thickness,
            AddOnBoundsMin = lo,
            AddOnBoundsMax = hi,
            ShapeMatrix = shape,
            BootProfile = bootProfile,
            TargetMeshId = targetMeshId,
            Options = opt with { Cell = cell, ThicknessMm = thickness },
        };
    }

    static ClothNetBuilder.BootProfile? ExtractBootProfile(IReadOnlyList<Vector3> vehicleVerts)
    {
        if (vehicleVerts.Count < 4) return null;
        Vector3 vLo = new(float.MaxValue), vHi = new(float.MinValue);
        for (int i = 0; i < vehicleVerts.Count; i++)
        {
            vLo = Vector3.Min(vLo, vehicleVerts[i]);
            vHi = Vector3.Max(vHi, vehicleVerts[i]);
        }
        float dx = vHi.X - vLo.X, dz = vHi.Z - vLo.Z;
        bool alongZ = dz >= dx;
        float mainMin = alongZ ? vLo.Z : vLo.X;
        float mainMax = alongZ ? vHi.Z : vHi.X;
        float mainSpan = mainMax - mainMin;
        if (mainSpan < 0.01f) return null;

        float sliceBand = MathF.Max(0.02f, mainSpan * 0.22f);
        static (Vector3 Center, float Rx, float Ry) MeasureSlice(
            IReadOnlyList<Vector3> verts, bool isAlongZ, float targetCoord, float band, Vector3 fallbackLo, Vector3 fallbackHi)
        {
            Vector3 sLo = new(float.MaxValue), sHi = new(float.MinValue);
            int count = 0;
            for (int i = 0; i < verts.Count; i++)
            {
                var p = verts[i];
                float c = isAlongZ ? p.Z : p.X;
                if (MathF.Abs(c - targetCoord) <= band)
                {
                    sLo = Vector3.Min(sLo, p);
                    sHi = Vector3.Max(sHi, p);
                    count++;
                }
            }
            if (count < 2) { sLo = fallbackLo; sHi = fallbackHi; }
            var center = (sLo + sHi) * 0.5f;
            if (isAlongZ) center.Z = targetCoord; else center.X = targetCoord;
            float rx = MathF.Max(0.02f, ((isAlongZ ? sHi.X - sLo.X : sHi.Z - sLo.Z)) * 0.5f);
            float ry = MathF.Max(0.02f, (sHi.Y - sLo.Y) * 0.5f);
            return (center, rx, ry);
        }

        var start = MeasureSlice(vehicleVerts, alongZ, mainMin, sliceBand, vLo, vHi);
        var end = MeasureSlice(vehicleVerts, alongZ, mainMax, sliceBand, vLo, vHi);
        return new ClothNetBuilder.BootProfile(start.Center, start.Rx, start.Ry, end.Center, end.Rx, end.Ry, alongZ);
    }

    static bool[]? BuildPinMask(
        int cols, int rows, Vector3 corner, Vector3 across, Vector3 along, Matrix4x4 intoShape,
        ClothNetBuilder.ClothPinMode mode, bool[]? activeMask, IReadOnlyList<Vector3>? selectedPinLocalPoints, float cell)
    {
        if (mode == ClothNetBuilder.ClothPinMode.FreeDrop) return null;
        int n = cols * rows;
        var pin = new bool[n];
        bool IsActive(int k) => activeMask == null || activeMask[k];

        if (mode == ClothNetBuilder.ClothPinMode.FrontEdge)
        {
            // Pin the +Z (rows - 1) border edge.
            for (int i = 0; i < cols; i++)
                if (IsActive((rows - 1) * cols + i)) pin[(rows - 1) * cols + i] = true;
            return pin;
        }
        if (mode == ClothNetBuilder.ClothPinMode.FourCorners)
        {
            int[] corners = { 0, cols - 1, (rows - 1) * cols, rows * cols - 1 };
            foreach (int c in corners) if (IsActive(c)) pin[c] = true;
            return pin;
        }
        if (mode == ClothNetBuilder.ClothPinMode.SelectedAnchors && selectedPinLocalPoints is { Count: > 0 })
        {
            float snapRadiusSq = MathF.Max(cell * 0.85f, 0.04f);
            snapRadiusSq *= snapRadiusSq;
            int count = 0;
            for (int j = 0; j < rows; j++)
                for (int i = 0; i < cols; i++)
                {
                    int k = j * cols + i;
                    if (!IsActive(k)) continue;
                    var worldPt = corner + across * (i / (cols - 1f)) + along * (j / (rows - 1f));
                    var localPt = Vector3.Transform(worldPt, intoShape);
                    for (int s = 0; s < selectedPinLocalPoints.Count; s++)
                    {
                        var sp = selectedPinLocalPoints[s];
                        float dx = localPt.X - sp.X, dz = localPt.Z - sp.Z;
                        if (dx * dx + dz * dz <= snapRadiusSq)
                        {
                            pin[k] = true;
                            count++;
                            break;
                        }
                    }
                }
            return count > 0 ? pin : null;
        }
        return null;
    }

    /// Stage B (Background Thread, 100% pure C#): runs Cloth.Drape on the PreparedDrape snapshot.
    public static Cloth.Result RunPreparedDrape(PreparedDrape prep, Func<Vector3[], int, Cloth.DrapeCommand>? onStep = null)
    {
        // RolledTarp and CanvasBoot synthesize their own 3D geometry directly in ClothNetBuilder; skip 2D sheet gravity.
        if (prep.Options.Style is ClothNetBuilder.ClothStyle.RolledTarp or ClothNetBuilder.ClothStyle.CanvasBoot)
        {
            var (cols, rows) = Cloth.Size(prep.Across.Length(), prep.Along.Length(), prep.Options.Cell);
            var pts = new Vector3[cols * rows];
            for (int j = 0; j < rows; j++)
                for (int i = 0; i < cols; i++)
                    pts[j * cols + i] = prep.Corner + prep.Across * (i / (cols - 1f)) + prep.Along * (j / (rows - 1f));
            return new Cloth.Result(pts, cols, rows, 0, true);
        }

        float gap = 0.01f + prep.ThicknessMm / 1000f;
        return Cloth.Drape(
            prep.Corner, prep.Across, prep.Along, prep.Options.Cell,
            prep.SolidTriangles, prep.Floor,
            gap: gap, maxSteps: 900, bend: prep.Options.Stiffness,
            capsules: prep.Capsules, pinned: prep.Pinned, activeMask: prep.ActiveMask,
            slack: prep.Options.Slack, wind: default, onStep: onStep);
    }

    /// Stage C (Main Thread, < 10 ms): builds the EditPlan from a cached settled Cloth.Result with optional
    /// post-drape style/pattern/thickness overrides (zero physics re-drop!).
    public static EditPlan BuildDrapePlan(PreparedDrape prep, Cloth.Result settled, ClothNetBuilder.ClothBuildOptions? overrideOpt = null)
    {
        var opt = overrideOpt ?? prep.Options;
        var b = Conversion.Parse(prep.DesignJson);
        var objects = Conversion.Objects(b);
        bool inPlace = OwnsMesh(objects, prep.Group);
        var (structures, meshData) = OwnMesh(b, objects, prep.Group, "turned into cloth");
        int facesBefore = meshData["mesh"]!["faces"]!.AsArray().Count;

        bool acrossAlongUp = Vector3.Cross(prep.Across, prep.Along).Y >= 0;
        var built = ClothNetBuilder.Build(
            settled, prep.IntoShape, acrossAlongUp, opt, prep.ActiveMask,
            prep.AddOnBoundsMin, prep.AddOnBoundsMax,
            prep.SolidTriangles, prep.Capsules, prep.Floor, prep.ShapeMatrix, prep.BootProfile);

        if (built.Faces.Count == 0)
            throw new Exception("Cloth mesh had no valid faces; adjust spacing or ragged border.");

        var fresh = MeshData(built.Vertices, built.Faces, built.ThicknessMm, 60);
        foreach (string key in new[] { "mesh", "rivets", "smoothAngle" })
        {
            var node = fresh[key];
            fresh.Remove(key);
            meshData[key] = node;
        }

        double armour = built.Faces.Sum(q => Area(built.Vertices, q)) * built.ThicknessMm / 1000.0;
        foreach (var s in structures) s["armourVolume"] = armour;
        int meshId = Conversion.Id(structures[0], "bodyMeshVuid");

        return new EditPlan(
            b.ToJsonString(Indented),
            prep.Group.ToDictionary(v => v, _ => meshId),
            prep.Group.ToDictionary(v => v, _ => facesBefore),
            new(), new(), inPlace, prep.PartVuid,
            $"{built.Summary} on part {string.Join(" and its twin ", prep.Group)} ({built.CornerCount:N0} corners, {settled.Steps} steps).");
    }

    /// Ultra-fast (< 3 ms) single-mesh JSON stub builder for live post-drape Cloth/Net popup tuning
    /// without parsing or re-serializing the full vehicle blueprint.
    public static (int TargetMeshId, string StubJson, string Summary) BuildClothMeshStub(
        PreparedDrape prep, Cloth.Result settled, ClothNetBuilder.ClothBuildOptions opt)
    {
        bool acrossAlongUp = Vector3.Cross(prep.Across, prep.Along).Y >= 0;
        var built = ClothNetBuilder.Build(
            settled, prep.IntoShape, acrossAlongUp, opt, prep.ActiveMask,
            prep.AddOnBoundsMin, prep.AddOnBoundsMax,
            prep.SolidTriangles, prep.Capsules, prep.Floor, prep.ShapeMatrix, prep.BootProfile);

        if (built.Faces.Count == 0)
            throw new Exception("Cloth mesh had no valid faces; adjust spacing or ragged border.");

        var meshData = MeshData(built.Vertices, built.Faces, built.ThicknessMm, 60);
        var stub = new JsonObject
        {
            ["objects"] = new JsonArray(),
            ["blueprints"] = new JsonArray(),
            ["meshes"] = new JsonArray(new JsonObject
            {
                ["vuid"] = (JsonNode?)prep.TargetMeshId,
                ["meshData"] = meshData,
            }),
        };
        return (prep.TargetMeshId, stub.ToJsonString(), built.Summary);
    }

    /// Blender's cloth drape: add-on `part` becomes a sheet of cloth as wide and long as its top, points `Cell` apart,
    /// dropped from there onto the vehicle's other shapes until it settles (Cloth.Drape). The shape it settles in is the
    /// add-on's new shape: one thin sheet (at most 10 mm, the add-on's own thickness if less), or a net with a hole in
    /// every cell. It goes no lower than the lowest thing it can land on. Parts the design has no shape for (hatches,
    /// periscopes, wheels, tracks) catch it as `boxes` (DesignEditor.PartBoxes, by part; none offline).
    public static EditPlan PlanDrape(string json, int part, DrapeOptions? options = null, LiveShapes? live = null,
                                     IReadOnlyDictionary<int, List<(Vector3 A, Vector3 B, Vector3 C)>>? boxes = null)
    {
        var how = options ?? new DrapeOptions();
        var b = Conversion.Parse(json);
        var objects = Conversion.Objects(b);
        if (!objects.TryGetValue(part, out var o) || Conversion.GuidOf(o) != Conversion.AddonGuid) throw new Exception("Only an add-on can become cloth; select one.");
        var blocks = b["blueprints"]!.AsArray();
        var meshes = b["meshes"]!.AsArray();
        var before = Conversion.WorldMatrices(objects);
        var group = Twin(objects, blocks, before, part) is int twin ? new[] { part, twin } : new[] { part };
        var (At, ImageAt, _) = Placement(objects, before, live);
        var picked = (how.Parts ?? System.Array.Empty<int>()).Where(objects.ContainsKey)
            .SelectMany(v => Twin(objects, blocks, before, v) is int t ? new[] { v, t } : new[] { v }).ToHashSet();

        // What it lands on: the other hand-made shapes, where they show, each face outward (a mirrored one winds the other way).
        var solid = new List<(Vector3 A, Vector3 B, Vector3 C)>();
        foreach (var (v, x) in objects)
        {
            if (group.Contains(v) || x["structureBlueprintVuid"] is not JsonValue id) continue;
            if (how.LandsOn == LandsOn.Only ? !picked.Contains(v) : how.LandsOn == LandsOn.AllBut && picked.Contains(v)) continue;
            if (MeshOf(meshes, Conversion.Id(Block(blocks, id.GetValue<int>())["blueprint"]!, "bodyMeshVuid"))?["mesh"] is not JsonObject mesh) continue;
            var raw = mesh["vertices"]!.AsArray().Select(MeshCut.F).ToArray();
            var faces = mesh["faces"]!.AsArray().Select(f => f!["v"]!.AsArray().Select(i => i!.GetValue<int>()).ToArray()).ToList();
            foreach (var at in Imaged(objects, v) ? new[] { At(v), ImageAt(v) } : new[] { At(v) })
            {
                var w = Enumerable.Range(0, raw.Length / 3).Select(i => Vector3.Transform(new Vector3(raw[3 * i], raw[3 * i + 1], raw[3 * i + 2]), at)).ToArray();
                bool mirrored = at.GetDeterminant() < 0;
                bool open = OpenEdges(w, faces) > 0; // a plate, not a closed shape: no inside, so it stops the cloth from either side
                foreach (var f in faces)
                    for (int k = 1; k + 1 < f.Length; k++)
                    {
                        var (a, c, e) = mirrored ? (w[f[0]], w[f[k + 1]], w[f[k]]) : (w[f[0]], w[f[k]], w[f[k + 1]]);
                        solid.Add((a, c, e));
                        if (open) solid.Add((a, e, c));
                    }
            }
        }
        // Parts the design has no shape for (hatches, periscopes, lights, wheels, tracks), as boxes where the game shows them.
        foreach (var (v, tris) in boxes ?? new Dictionary<int, List<(Vector3 A, Vector3 B, Vector3 C)>>())
            if (!group.Contains(v) && !(how.LandsOn == LandsOn.Only ? !picked.Contains(v) : how.LandsOn == LandsOn.AllBut && picked.Contains(v)))
                solid.AddRange(tris);
        if (solid.Count == 0) throw new Exception(how.LandsOn == LandsOn.Only ? "None of the selected parts has a shape for the cloth to land on." : "There's nothing for the cloth to land on.");
        float floor = solid.Min(t => Math.Min(t.A.Y, Math.Min(t.B.Y, t.C.Y)));

        bool inPlace = OwnsMesh(objects, group);
        var (structures, meshData) = OwnMesh(b, objects, group, "turned into cloth");
        var blank = meshData["mesh"]!.AsObject();
        int facesBefore = blank["faces"]!.AsArray().Count;
        var p = blank["vertices"]!.AsArray().Select(MeshCut.F).ToArray();
        Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
        for (int i = 0; i + 2 < p.Length; i += 3) { lo = Vector3.Min(lo, new(p[i], p[i + 1], p[i + 2])); hi = Vector3.Max(hi, new(p[i], p[i + 1], p[i + 2])); }
        int thickness = Math.Clamp((int)Math.Round(MeshCut.F(blank["faces"]?[0]?["t"]?[0])), 1, 10);
        var shape = At(part);
        if (!Matrix4x4.Invert(shape, out var intoShape)) throw new Exception("The add-on's transform can't be inverted.");
        Vector3 Top(float x, float z) => Vector3.Transform(new Vector3(x, hi.Y, z), shape);
        var corner = Top(lo.X, lo.Z);
        var (across, along) = (Top(hi.X, lo.Z) - corner, Top(lo.X, hi.Z) - corner);
        // The game counts a shape's face corners in 16 bits (see PlanMerge): 4 a cell, 16 for a net's 4 sides round its hole.
        var size = Cloth.Size(across.Length(), along.Length(), how.Cell);
        // shortcut: the drape runs on the game's main thread (about 2 µs a point per step, up to 900 steps), so the sheet is
        // capped where the game stops for a few seconds at most; run Cloth.Drape off the main thread to allow finer sheets.
        if (size.Columns * size.Rows > MaxClothPoints)
            throw new Exception($"The cloth would have {size.Columns * size.Rows:N0} points; at most {MaxClothPoints:N0} drape without the game stopping for long. Space the points further apart (now {how.Cell * 100:0} cm) or drape a smaller add-on.");
        // Small holes: the sheet drapes at its spacing, then each settled cell is cut into `split` x `split` cells, each
        // with its hole (draping at hole size would take thousands of times longer).
        int split = how.Hole > 0 && how.HoleSize > 0 ? Math.Clamp((int)MathF.Ceiling(how.Cell * how.Hole / how.HoleSize - 1e-4f), 1, 1000) : 1;
        long corners = (long)(size.Columns - 1) * (size.Rows - 1) * split * split * (how.Hole > 0 ? 16 : 4);
        if (corners > ushort.MaxValue)
            throw new Exception(split > 1
                ? $"A net with {how.Cell * how.Hole / split * 1000:0.#} mm holes this big would have {corners:N0} face corners; the game holds at most 65,535 in one part. Use bigger holes or drape a smaller add-on: at this hole size about {Math.Sqrt(ushort.MaxValue / 16.0) * how.Cell / split * 100:0} cm square fits."
                : $"The {(how.Hole > 0 ? "net" : "cloth")} would have {corners:N0} face corners; the game holds at most 65,535 in one part. Space the points further apart (now {how.Cell * 100:0} cm) or drape a smaller add-on.");
        var draped = Cloth.Drape(corner, across, along, how.Cell, solid, floor, gap: 0.01f + thickness / 1000f, bend: how.Stiffness);

        // The sheet's cells as quads, facing up as the sheet started: a cell (a, a+1, a+cols+1, a+cols) faces along
        // across x along. A net's cell is 4 quads round a hole `Hole` as wide as the cell.
        int cols = draped.Columns, rows = draped.Rows;
        bool acrossAlongUp = Vector3.Cross(across, along).Y >= 0;
        var local = draped.Points.Select(q => Vector3.Transform(q, intoShape)).ToList();
        if (split > 1)
        {
            // The finer grid, its points spread evenly across each settled cell (shared along the cells' sides).
            int fineCols = (cols - 1) * split + 1, fineRows = (rows - 1) * split + 1;
            var fine = new List<Vector3>(fineCols * fineRows);
            for (int J = 0; J < fineRows; J++)
                for (int I = 0; I < fineCols; I++)
                {
                    int i = Math.Min(I / split, cols - 2), j = Math.Min(J / split, rows - 2), a = j * cols + i;
                    float u = (I - i * split) / (float)split, w = (J - j * split) / (float)split;
                    fine.Add(Vector3.Lerp(Vector3.Lerp(local[a], local[a + 1], u), Vector3.Lerp(local[a + cols], local[a + cols + 1], u), w));
                }
            (local, cols, rows) = (fine, fineCols, fineRows);
        }
        var quads = new List<int[]>();
        for (int j = 0; j + 1 < rows; j++)
            for (int i = 0; i + 1 < cols; i++)
            {
                int a = j * cols + i;
                var cell = acrossAlongUp ? new[] { a, a + 1, a + cols + 1, a + cols } : new[] { a, a + cols, a + cols + 1, a + 1 };
                if (how.Hole <= 0) { quads.Add(cell); continue; }
                var mid = cell.Aggregate(Vector3.Zero, (s, k) => s + local[k]) / 4;
                int inner = local.Count;
                foreach (int k in cell) local.Add(mid + (local[k] - mid) * how.Hole);
                for (int k = 0; k < 4; k++) quads.Add(new[] { cell[k], cell[(k + 1) % 4], inner + (k + 1) % 4, inner + k });
            }
        var fresh = MeshData(local, quads, thickness, 60);
        foreach (string key in new[] { "mesh", "rivets", "smoothAngle" })
        {
            var node = fresh[key];
            fresh.Remove(key);
            meshData[key] = node;
        }
        double armour = quads.Sum(q => Area(local, q)) * thickness / 1000.0;
        foreach (var s in structures) s["armourVolume"] = armour;
        int meshId = Conversion.Id(structures[0], "bodyMeshVuid");
        return new EditPlan(b.ToJsonString(Indented), group.ToDictionary(v => v, _ => meshId), group.ToDictionary(v => v, _ => facesBefore), new(), new(), inPlace, part,
                            $"{(how.Hole > 0 ? $"Net with {how.Cell * how.Hole / split * 1000:0.#} mm holes" : "Cloth")} of {cols} x {rows} points draped over part {string.Join(" and its twin ", group)} in {draped.Steps} steps{(draped.Settled ? "" : " (stopped before it fully settled)")}.");
    }

    /// The mirror side of add-on `part` becomes an add-on of its own, edited apart from it: the image the game shows of a
    /// part saved once becomes a real part where the image was (with its own copy of the shape), as do the images of the
    /// add-ons on it, attached to it; a mirror twin pair stops being a pair, the twin getting its own copy of the shape.
    /// Nothing moves.
    public static EditPlan PlanRealMirror(string json, int part, LiveShapes? live = null)
    {
        var b = Conversion.Parse(json);
        var objects = Conversion.Objects(b);
        if (!objects.TryGetValue(part, out var o) || Conversion.GuidOf(o) != Conversion.AddonGuid) throw new Exception("Select a mirrored add-on: its mirror side becomes an add-on of its own.");
        var blocks = b["blueprints"]!.AsArray();
        var meshes = b["meshes"]!.AsArray();
        var before = Conversion.WorldMatrices(objects);
        var place = Placement(objects, before, live);
        var imageAt = place.ImageAt;
        var made = new Dictionary<int, Matrix4x4>(); // new part -> where it must show (its own points mirrored when that's mirrored)
        var madeFrom = new List<(int, int)>(); // source -> new part, for own paint
        string summary;
        if (o["transform"]?["mirrorVuid"] is JsonValue mv && mv.TryGetValue<int>(out int twin) && twin != part && objects.TryGetValue(twin, out var other))
        {
            // The twin shown mirrored keeps its look on its own only with its points mirrored.
            var shown = new[] { part, twin }.ToDictionary(v => v, v => place.At(v));
            Unlink(o);
            Unlink(other);
            foreach (int v in new[] { part, twin })
            {
                var (_, meshData) = OwnMesh(b, objects, new[] { v }, "given a shape of its own");
                if (shown[v].GetDeterminant() >= 0) continue;
                MirrorShape(meshData);
                objects[v]["flags"] = (objects[v]["flags"]?.GetValue<int>() ?? 0) & ~1;
            }
            summary = $"Parts {part} and {twin} are no longer mirror twins; each has its own shape.";
        }
        else if (Imaged(objects, part))
        {
            var frames = Conversion.WorldMatrices(objects, attachmentFrames: true);
            int next = NextPartId(objects);
            // `v`'s image becomes a part of its own on `parent` (whose frame is `frame`), then the images of the add-ons on `v`.
            void Real(int v, int parent, Matrix4x4 frame)
            {
                var source = objects[v];
                var image = imageAt(v);
                if (!Matrix4x4.Invert(frame, out var intoParent)) throw new Exception($"Part {parent}'s transform can't be inverted.");
                var block = Clone(Block(blocks, Conversion.Id(source, "structureBlueprintVuid"))).AsObject();
                int blockId = NextId(blocks, "id"), meshId = NextId(meshes, "vuid"), vuid = next;
                var mesh = Clone(meshes.First(m => m!["vuid"]!.GetValue<int>() == Conversion.Id(block["blueprint"]!, "bodyMeshVuid"))).AsObject();
                block["id"] = blockId;
                block["blueprint"]!["bodyMeshVuid"] = meshId;
                mesh["vuid"] = meshId;
                blocks.Add(block);
                meshes.Add(mesh);
                // An image shown mirrored: the new part gets its points mirrored and an unmirrored place (marks can't mirror it).
                bool mirrored = image.GetDeterminant() < 0;
                if (mirrored) MirrorShape(mesh["meshData"]!.AsObject());
                var w = mirrored ? Flip * image : image;
                var copy = Clone(source).AsObject();
                copy["vuid"] = vuid;
                copy["plateStructure"] = vuid + 1;
                next += 2;
                copy["pvuid"] = parent;
                copy["flags"] = (source["flags"]?.GetValue<int>() ?? 0) & ~5;
                copy["structureBlueprintVuid"] = blockId;
                copy["transform"]!["mirrorVuid"] = -1;
                Conversion.WriteTransform(copy["transform"]!.AsObject(), w * intoParent);
                b["objects"]!.AsArray().Add(copy);
                Unlink(source);
                made[vuid] = mirrored ? Flip * image : image; // its own (mirrored) points to where the image showed
                madeFrom.Add((v, vuid));
                foreach (int child in objects.Where(kv => kv.Value["pvuid"]?.GetValue<int>() == v && Conversion.GuidOf(kv.Value) == Conversion.AddonGuid
                                                          && kv.Value["structureBlueprintVuid"] != null && Imaged(objects, kv.Key)).Select(kv => kv.Key).ToList())
                    Real(child, vuid, w);
            }
            int parentOf = Conversion.Id(o, "pvuid");
            Real(part, parentOf, parentOf < 0 ? Matrix4x4.Identity : frames[parentOf]);
            summary = $"The mirror image of part {part} is now add-on {made.Keys.First()}{(made.Count > 1 ? $", with the {made.Count - 1} add-on{(made.Count == 2 ? "" : "s")} on it" : "")}, each with its own shape.";
        }
        else throw new Exception("This add-on isn't mirrored: there's no mirror side to make real.");
        BlueprintClipboard.CopyPaintOwners(blocks, madeFrom);
        var all = Conversion.Objects(b);
        var after = Conversion.WorldMatrices(all);
        foreach (var (id, matrix) in before)
            if (!Conversion.Near(after[id], matrix)) throw new Exception($"Part {id} would move; nothing changed.");
        foreach (var (id, image) in made)
            if (!Conversion.Near(Shape(all[id], after[id]), image)) throw new Exception("A new add-on wouldn't show where the mirror image was; nothing changed.");
        return new EditPlan(b.ToJsonString(Indented), new(), new(), new(), new(), false, made.Count > 0 ? made.Keys.First() : part, summary);
    }

    /// The most copies one scatter makes.
    public const int MaxScatter = 300;

    public enum ScatterSurface { UpOnly = 0, AllFaces = 1, SideWalls = 2, Sloped = 3 }

    public sealed record ScatterOptions(
        int Count = 40,
        int Seed = 0,
        float MinSpacingMeters = 0f,
        ScatterSurface Surface = ScatterSurface.UpOnly,
        bool AlignToNormal = true,
        float RandomYawDegrees = 360f,
        float TiltJitterDegrees = 0f,
        float SinkOffsetMeters = 0f);

    public sealed record ScatterPlacement(int SourceVuid, int TargetParentVuid, Matrix4x4 LocalMatrix);

    /// Scatter 2.0 pure placement engine: computes Poisson-disc anti-overlap placements over `target`'s surface
    /// with surface normal filtering, AlignToNormal vs Upright, RandomYawDegrees, TiltJitterDegrees, and SinkOffsetMeters.
    /// 100% .blueprint-persistent (no localScale). Used by ScatterSession for < 0.3 ms in-place live re-rolls!
    public static List<ScatterPlacement> ComputeScatterPlacements(
        string json, int target, IEnumerable<int> types, ScatterOptions opt, LiveShapes? live = null)
    {
        var b = Conversion.Parse(json);
        var objects = Conversion.Objects(b);
        var blocks = b["blueprints"]!.AsArray();
        var meshes = b["meshes"]!.AsArray();
        JsonObject? MeshOfPart(JsonObject x) => x["structureBlueprintVuid"] is JsonValue id
            ? MeshOf(meshes, Conversion.Id(Block(blocks, id.GetValue<int>())["blueprint"]!, "bodyMeshVuid"))?["mesh"] as JsonObject : null;
        if (!objects.TryGetValue(target, out var host) || MeshOfPart(host) is not JsonObject mesh)
            throw new Exception("Select the part to scatter over last: an add-on, hull or turret.");
        var kinds = types.Distinct().Where(v => v != target && objects.TryGetValue(v, out var x) && Conversion.GuidOf(x) == Conversion.AddonGuid && MeshOfPart(x) != null).ToList();
        if (kinds.Count == 0) throw new Exception("Select the add-ons to scatter (a leaf, a stone) first, then the part to scatter them over.");
        var world = Conversion.WorldMatrices(objects);
        if (!Matrix4x4.Invert(Conversion.WorldMatrices(objects, attachmentFrames: true)[target], out var intoTarget))
            throw new Exception("The target's transform can't be inverted.");
        var at = Placement(objects, world, live).At;
        var shape = at(target);

        var raw = mesh["vertices"]!.AsArray().Select(MeshCut.F).ToArray();
        var w = Enumerable.Range(0, raw.Length / 3).Select(i => Vector3.Transform(new Vector3(raw[3 * i], raw[3 * i + 1], raw[3 * i + 2]), shape)).ToArray();
        bool mirrored = shape.GetDeterminant() < 0;
        var tris = new List<(Vector3 A, Vector3 B, Vector3 C, Vector3 Normal)>();
        var areaTo = new List<double>();
        double total = 0;

        bool SurfaceMatches(float ny) => opt.Surface switch
        {
            ScatterSurface.UpOnly => ny >= 0.30f,
            ScatterSurface.SideWalls => MathF.Abs(ny) < 0.50f,
            ScatterSurface.Sloped => ny >= 0.15f && ny <= 0.88f,
            _ => true,
        };

        foreach (var f in mesh["faces"]!.AsArray().Select(x => x!["v"]!.AsArray().Select(i => i!.GetValue<int>()).ToArray()))
            for (int k = 1; k + 1 < f.Length; k++)
            {
                var t = mirrored ? (w[f[0]], w[f[k + 1]], w[f[k]]) : (w[f[0]], w[f[k]], w[f[k + 1]]);
                var n = Vector3.Cross(t.Item2 - t.Item1, t.Item3 - t.Item1);
                float nLen = n.Length();
                if (nLen < 1e-9f) continue;
                var unitN = n / nLen;
                if (!SurfaceMatches(unitN.Y)) continue;
                tris.Add((t.Item1, t.Item2, t.Item3, unitN));
                areaTo.Add(total += nLen * 0.5);
            }
        if (tris.Count == 0)
            throw new Exception($"No face of the target matches surface filter '{opt.Surface}'; switch to All Faces.");

        var kind = kinds.Select(v =>
        {
            var turn = at(v);
            turn.Translation = Vector3.Zero;
            if (turn.GetDeterminant() < 0) turn = Flip * turn;
            var m = MeshOfPart(objects[v])!;
            var p = m["vertices"]!.AsArray().Select(MeshCut.F).ToArray();
            float low = Enumerable.Range(0, p.Length / 3).Select(i => Vector3.Transform(new Vector3(p[3 * i], p[3 * i + 1], p[3 * i + 2]), turn).Y).DefaultIfEmpty(0).Min();
            float thick = m["faces"]!.AsArray().SelectMany(x => x!["t"]!.AsArray().Select(MeshCut.F)).DefaultIfEmpty(0).Max() / 1000f;
            return (Part: v, Turn: turn, Low: low - thick - 0.001f);
        }).ToList();

        int count = Math.Clamp(opt.Count, 1, MaxScatter);
        float minSpace = MathF.Max(0f, opt.MinSpacingMeters);
        float minSpaceSq = minSpace * minSpace;
        float yawSpanRad = Math.Clamp(opt.RandomYawDegrees, 0f, 360f) * (MathF.PI / 180f);
        float tiltMaxRad = Math.Clamp(opt.TiltJitterDegrees, 0f, 60f) * (MathF.PI / 180f);

        var random = new Random(opt.Seed);
        var acceptedSpots = new List<Vector3>(count);
        var placements = new List<ScatterPlacement>(count);
        int maxDarts = minSpace > 1e-4f ? Math.Max(count * 25, 250) : count;

        for (int dart = 0; dart < maxDarts && placements.Count < count; dart++)
        {
            int hit = areaTo.BinarySearch(random.NextDouble() * total);
            var (a, e, g, faceNormal) = tris[Math.Min(hit < 0 ? ~hit : hit, tris.Count - 1)];
            float r = MathF.Sqrt((float)random.NextDouble()), s = (float)random.NextDouble();
            var spot = a + (e - a) * (r * (1f - s)) + (g - a) * (r * s);

            if (minSpace > 1e-4f)
            {
                bool tooClose = false;
                for (int i = 0; i < acceptedSpots.Count; i++)
                    if (Vector3.DistanceSquared(acceptedSpots[i], spot) < minSpaceSq) { tooClose = true; break; }
                if (tooClose) continue;
            }
            acceptedSpots.Add(spot);

            var up = opt.AlignToNormal ? faceNormal : Vector3.UnitY;
            if (tiltMaxRad > 1e-4f)
            {
                var refAx = MathF.Abs(Vector3.Dot(up, Vector3.UnitX)) < 0.9f ? Vector3.UnitX : Vector3.UnitZ;
                var t1 = Vector3.Normalize(Vector3.Cross(up, refAx));
                var t2 = Vector3.Cross(up, t1);
                float phi = (float)(random.NextDouble() * 2.0 * Math.PI);
                var tiltAxis = t1 * MathF.Cos(phi) + t2 * MathF.Sin(phi);
                float tiltAngle = (float)(random.NextDouble() * tiltMaxRad);
                up = Vector3.Normalize(Vector3.Transform(up, Quaternion.CreateFromAxisAngle(tiltAxis, tiltAngle)));
            }

            float yaw = yawSpanRad > 1e-4f ? (float)((random.NextDouble() - 0.5) * yawSpanRad) : 0f;
            var (type, turn, low) = kind[random.Next(kind.Count)];
            var place = turn * Matrix4x4.CreateRotationY(yaw) * Upright(up) * Matrix4x4.CreateTranslation(spot - up * (low + opt.SinkOffsetMeters));
            placements.Add(new ScatterPlacement(type, target, place * intoTarget));
        }
        return placements;
    }

    /// Blender's particle scatter (instancing a collection): `count` copies of add-ons `types`, each copy's type picked
    /// at random, spread over part `target`'s shape where it shows, more on bigger faces; with `upOnly` only on faces
    /// looking up (leaves on a deck, not under the hull). Each copy stands on its face as its type stands on flat ground:
    /// its up along the face's outward side, turned at random about it, its plates just clear of the face. The copies are
    /// add-ons attached to the target, sharing their type's settings and shape. The same `seed` spreads them the same way.
    public static EditPlan PlanScatter(string json, int target, IEnumerable<int> types, int count, int seed, bool upOnly, LiveShapes? live = null)
    {
        var b = Conversion.Parse(json);
        var objects = Conversion.Objects(b);
        var blocks = b["blueprints"]!.AsArray();
        var meshes = b["meshes"]!.AsArray();
        JsonObject? MeshOfPart(JsonObject x) => x["structureBlueprintVuid"] is JsonValue id
            ? MeshOf(meshes, Conversion.Id(Block(blocks, id.GetValue<int>())["blueprint"]!, "bodyMeshVuid"))?["mesh"] as JsonObject : null;
        if (!objects.TryGetValue(target, out var host) || MeshOfPart(host) is not JsonObject mesh)
            throw new Exception("Select the part to scatter over last: an add-on, hull or turret.");
        var kinds = types.Distinct().Where(v => v != target && objects.TryGetValue(v, out var x) && Conversion.GuidOf(x) == Conversion.AddonGuid && MeshOfPart(x) != null).ToList();
        if (kinds.Count == 0) throw new Exception("Select the add-ons to scatter (a leaf, a stone) first, then the part to scatter them over.");
        var world = Conversion.WorldMatrices(objects);
        if (!Matrix4x4.Invert(Conversion.WorldMatrices(objects, attachmentFrames: true)[target], out var intoTarget)) throw new Exception("The target's transform can't be inverted.");
        var at = Placement(objects, world, live).At;
        var shape = at(target);

        // The target's faces where it shows, as triangles winding outward (a mirrored one the other way), areas summed.
        var raw = mesh["vertices"]!.AsArray().Select(MeshCut.F).ToArray();
        var w = Enumerable.Range(0, raw.Length / 3).Select(i => Vector3.Transform(new Vector3(raw[3 * i], raw[3 * i + 1], raw[3 * i + 2]), shape)).ToArray();
        bool mirrored = shape.GetDeterminant() < 0;
        var tris = new List<(Vector3 A, Vector3 B, Vector3 C)>();
        var areaTo = new List<double>();
        double total = 0;
        foreach (var f in mesh["faces"]!.AsArray().Select(x => x!["v"]!.AsArray().Select(i => i!.GetValue<int>()).ToArray()))
            for (int k = 1; k + 1 < f.Length; k++)
            {
                var t = mirrored ? (w[f[0]], w[f[k + 1]], w[f[k]]) : (w[f[0]], w[f[k]], w[f[k + 1]]);
                var n = Vector3.Cross(t.Item2 - t.Item1, t.Item3 - t.Item1);
                if (n.Length() < 1e-9f || upOnly && n.Y < 0.3f * n.Length()) continue;
                tris.Add(t);
                areaTo.Add(total += n.Length() / 2);
            }
        if (tris.Count == 0) throw new Exception(upOnly ? "No face of the target looks up; turn off \"Faces up only\"." : "The target has no faces to scatter over.");

        // Each type's turn as it shows in the world (not its place), and its lowest point's height then, less its
        // plates' thickness and a millimetre, so a copy's plates don't sink into the face. A copy is a part of its own,
        // which the game never shows mirrored: a type shown mirrored (a mirror twin) gives copies of its unmirrored self.
        var kind = kinds.Select(v =>
        {
            var turn = at(v);
            turn.Translation = Vector3.Zero;
            if (turn.GetDeterminant() < 0) turn = Flip * turn;
            var m = MeshOfPart(objects[v])!;
            var p = m["vertices"]!.AsArray().Select(MeshCut.F).ToArray();
            float low = Enumerable.Range(0, p.Length / 3).Select(i => Vector3.Transform(new Vector3(p[3 * i], p[3 * i + 1], p[3 * i + 2]), turn).Y).DefaultIfEmpty(0).Min();
            float thick = m["faces"]!.AsArray().SelectMany(x => x!["t"]!.AsArray().Select(MeshCut.F)).DefaultIfEmpty(0).Max() / 1000f;
            return (Part: v, Turn: turn, Low: low - thick - 0.001f);
        }).ToList();

        var random = new Random(seed);
        var list = b["objects"]!.AsArray();
        int next = NextPartId(objects);
        var planned = new Dictionary<int, Matrix4x4>();
        var scattered = new List<(int, int)>(); // type -> copy, for own paint
        count = Math.Clamp(count, 1, MaxScatter);
        for (int c = 0; c < count; c++)
        {
            int hit = areaTo.BinarySearch(random.NextDouble() * total);
            var (a, e, g) = tris[Math.Min(hit < 0 ? ~hit : hit, tris.Count - 1)];
            float r = MathF.Sqrt((float)random.NextDouble()), s = (float)random.NextDouble(); // even over the triangle
            var spot = a + (e - a) * (r * (1 - s)) + (g - a) * (r * s);
            var up = Vector3.Normalize(Vector3.Cross(e - a, g - a));
            var (type, turn, low) = kind[random.Next(kind.Count)];
            var place = turn * Matrix4x4.CreateRotationY((float)(random.NextDouble() * 2 * Math.PI)) * Upright(up) * Matrix4x4.CreateTranslation(spot - up * low);
            var copy = Clone(objects[type]).AsObject();
            int vuid = next++;
            copy["vuid"] = vuid;
            copy["plateStructure"] = next++;
            copy["pvuid"] = target;
            copy["flags"] = (objects[type]["flags"]?.GetValue<int>() ?? 0) & ~5; // shown once, no image; Flipped doesn't mirror a part of its own
            copy["transform"]!["mirrorVuid"] = -1;
            Conversion.WriteTransform(copy["transform"]!.AsObject(), place * intoTarget);
            list.Add(copy);
            planned[vuid] = place;
            scattered.Add((type, vuid));
        }
        BlueprintClipboard.CopyPaintOwners(b["blueprints"]!.AsArray(), scattered);
        var all = Conversion.Objects(b);
        foreach (var (id, matrix) in Conversion.WorldMatrices(all))
            if (planned.TryGetValue(id, out var want) ? !Conversion.Near(Shape(all[id], matrix), want) : !Conversion.Near(matrix, world[id]))
                throw new Exception($"Part {id} wouldn't show where planned; nothing scattered.");
        return new EditPlan(b.ToJsonString(Indented), new(), new(), new(), new(), false, target,
                            $"Scattered {count} cop{(count == 1 ? "y" : "ies")} of {kinds.Count} add-on{(kinds.Count == 1 ? "" : "s")} over part {target}.");
    }

    /// A turn taking up (+y) to the unit direction `n`.
    internal static Matrix4x4 Upright(Vector3 n)
    {
        float d = Vector3.Dot(Vector3.UnitY, n);
        if (d > 0.99999f) return Matrix4x4.Identity;
        if (d < -0.99999f) return Matrix4x4.CreateRotationX(MathF.PI);
        return Matrix4x4.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(Vector3.UnitY, n)), MathF.Acos(d));
    }

    /// Folds add-ons `others` into `target`: their faces join target's shape at the same place in the world (each keeps
    /// its armour), parts attached to them move onto target, and the emptied parts are removed.
    public static string MergeAddons(string json, int target, IEnumerable<int> others) => PlanMerge(json, target, others).DesignJson;

    public static EditPlan PlanMerge(string json, int target, IEnumerable<int> others, LiveShapes? live = null)
    {
        var b = Conversion.Parse(json);
        var objects = Conversion.Objects(b);
        var merge = others.Where(v => v != target).Distinct().ToList();
        if (merge.Count == 0) throw new Exception("Select at least one other add-on to merge.");
        foreach (var v in merge)
            if (!objects.TryGetValue(v, out var o) || Conversion.GuidOf(o) != Conversion.AddonGuid)
                throw new Exception("Only add-ons can be merged into another part; refresh your selection.");
        // Into another add-on, or into a turret or hull body (its shape then holds the add-on's too).
        if (!objects.TryGetValue(target, out var targetObject) || Conversion.GuidOf(targetObject) is not (Conversion.AddonGuid or Conversion.CompartmentGuid))
            throw new Exception("Add-ons merge into another add-on, a turret or a hull; refresh your selection.");

        var blocks = b["blueprints"]!.AsArray();
        var meshes = b["meshes"]!.AsArray();
        var before = Conversion.WorldMatrices(objects);

        // Mirror twins. With Mirror on, selecting the target selects its twin too: that one isn't merged into it.
        int? targetTwin = Twin(objects, blocks, before, target);
        if (targetTwin is int tt) merge.Remove(tt);
        if (merge.Count == 0) throw new Exception("Select at least one other add-on to merge.");
        var twin = new Dictionary<int, int>();
        foreach (int v in merge) if (Twin(objects, blocks, before, v) is int t && t != target) { twin[v] = t; twin[t] = v; }
        var newParent = new Dictionary<int, int>(); // each part that goes -> the part its attached parts move onto
        var shapes = new List<int>();               // the parts whose shapes go into the target's
        var images = new List<int>();               // parts shown twice by the game whose image goes in as well
        bool targetImaged = Imaged(objects, target), bake = false;
        bool Mirrored(int v) => twin.ContainsKey(v) || Imaged(objects, v);
        string mirror;
        if ((targetTwin != null || targetImaged) && merge.All(Mirrored))
        {
            // Mirrored into mirrored: the add-on on the target's side goes into the target's shape, and the target's twin
            // (which shares it) or image shows it mirrored on the other side, just as the add-on's twin or image looked.
            float Distance(int v) => Vector3.Distance(before[v].Translation, before[target].Translation);
            foreach (int v in merge.Select(v => twin.TryGetValue(v, out int t) && Distance(t) < Distance(v) ? t : v).Distinct())
            {
                shapes.Add(v);
                newParent[v] = target;
                if (twin.TryGetValue(v, out int t)) newParent[t] = targetTwin ?? target;
            }
            mirror = "both sides";
        }
        else if (targetTwin == null && !targetImaged)
        {
            // Into a part on the centre line (or one not mirrored): each add-on brings its twin or image, mirrored into place.
            foreach (int v in merge.Concat(merge.Where(twin.ContainsKey).Select(v => twin[v])).Distinct()) { shapes.Add(v); newParent[v] = target; }
            images.AddRange(merge.Where(v => Imaged(objects, v)));
            mirror = shapes.Count > merge.Count || images.Count > 0 ? "with twins" : "no twins";
        }
        else
        {
            // Some add-ons aren't mirrored: the target stops being mirrored and takes just the selected add-ons (with their
            // images). Its twin stays as it is; its image becomes part of its own shape.
            // A flipped part that stops being mirrored can show unflipped afterwards (seen in the game: a skirt's image,
            // made part of its shape, showed metres away), so this merge never takes the mirror mark off a flipped one.
            var unmarked = new[] { target }.Concat(targetTwin is int t2 ? new[] { t2 } : System.Array.Empty<int>())
                .Concat(merge.Where(twin.ContainsKey).Select(v => twin[v]).Where(t => !merge.Contains(t)));
            if (unmarked.Any(v => ((objects[v]["flags"]?.GetValue<int>() ?? 0) & 1) != 0))
                throw new Exception("The target is mirrored and some add-ons aren't: a flipped part would stop being mirrored. Select the add-ons' twins too (Mirror on), or merge into an unmirrored part.");
            foreach (int v in merge) { shapes.Add(v); newParent[v] = target; }
            images.AddRange(merge.Where(v => Imaged(objects, v)));
            if (targetTwin is int pair)
            {
                Unlink(targetObject);
                Unlink(objects[pair]);
                targetTwin = null;
                mirror = "target unpaired";
            }
            else { bake = true; mirror = "target's image kept in its shape"; }
        }
        var gone = newParent.Keys.ToList();
        var owners = targetTwin is int keep ? new[] { target, keep } : new[] { target };
        foreach (int start in owners)
            for (int p = Conversion.Id(objects[start], "pvuid"); objects.TryGetValue(p, out var up); p = Conversion.Id(up, "pvuid"))
                if (gone.Contains(p)) throw new Exception("Open the outermost add-on's panel and merge into that one.");
        var (At, ImageAt, differ) = Placement(objects, before, live);
        if (!Matrix4x4.Invert(At(target), out var intoTarget)) throw new Exception("The add-on's transform can't be inverted.");

        bool inPlace = OwnsMesh(objects, owners);
        var reparent = new List<(int Child, int Parent)>();
        var (targetStructures, targetMesh) = OwnMesh(b, objects, owners, "merged");
        var into = targetMesh["mesh"]!.AsObject();
        var intoRivets = targetMesh["rivets"]?.AsObject();
        int facesBefore = into["faces"]!.AsArray().Count;
        if (bake)
        {
            BakeImage(targetObject, ImageAt(target) * intoTarget, targetMesh, Clone(targetMesh).AsObject(), targetStructures, targetStructures[0]["armourVolume"]?.GetValue<double>() ?? 0);
            inPlace = false; // the game's mirrored mark changes, which only a reload shows
        }

        // Each shape as it shows in the vehicle (mirrored if flipped; an image as MirrorImage reflects it), then into
        // the target's shape (mirrored if the target is).
        foreach (var (v, image) in shapes.Select(v => (v, false)).Concat(images.Select(v => (v, true))))
        {
            var structure = Block(blocks, Conversion.Id(objects[v], "structureBlueprintVuid"))["blueprint"]!;
            var meshData = MeshOf(meshes, Conversion.Id(structure, "bodyMeshVuid"));
            var mesh = meshData?["mesh"] ?? throw new Exception("Only hand-made (freeform) add-ons can be merged.");
            Append(into, intoRivets, mesh.AsObject(), meshData!["rivets"]?.AsObject(), (image ? ImageAt(v) : At(v)) * intoTarget);
            foreach (var s in targetStructures)
                s["armourVolume"] = s["armourVolume"]!.GetValue<double>() + (structure["armourVolume"]?.GetValue<double>() ?? 0);
        }
        foreach (var (v, parent) in newParent)
        {
            if (!Matrix4x4.Invert(before[parent], out var intoParent)) throw new Exception($"Part {parent}'s transform can't be inverted.");
            var shift = before[v] * intoParent; // part v's frame expressed in its attached parts' new parent's frame
            foreach (var child in objects.Values.Where(o => Conversion.Id(o, "pvuid") == v && !gone.Contains(Conversion.Id(o, "vuid"))))
            {
                reparent.Add((Conversion.Id(child, "vuid"), parent));
                var t = child["transform"]!.AsObject();
                if (IsTranslation(shift))
                {
                    // Usual case, add-ons not rotated against each other: move the part, keep its exact rotation and scale
                    // (re-deriving Euler angles near 90 degrees loses precision).
                    var p = t["pos"]!.AsArray().Select(x => x!.GetValue<float>()).ToArray();
                    var q = Vector3.Transform(new Vector3(p[0], p[1], p[2]), shift);
                    t["pos"] = Array(q.X, q.Y, q.Z);
                    child["pvuid"] = parent;
                    continue;
                }
                try { Conversion.WriteTransform(t, before[Conversion.Id(child, "vuid")] * intoParent); }
                catch (Exception ex)
                {
                    throw new Exception($"Part {Conversion.Id(child, "vuid")} on add-on {v} can't be moved exactly onto the merged add-on ({ex.Message}); merge cancelled.");
                }
                child["pvuid"] = parent;
            }
        }

        // The game counts a shape's points, edges, faces and face corners in 16 bits. A bigger shape doesn't read back:
        // the design fails to load ("Failed to deserialize JSON"), so the merge silently did nothing (a player's log,
        // 2026-10-11: 11,200 faces into 14,300 failed every time, into 4,400 it worked).
        int points = into["vertices"]!.AsArray().Count / 3, edges = into["edges"]!.AsArray().Count / 2, faces = into["faces"]!.AsArray().Count;
        int corners = into["faces"]!.AsArray().Sum(f => f!["v"]!.AsArray().Count);
        if (Math.Max(Math.Max(points, edges), Math.Max(faces, corners)) > ushort.MaxValue)
            throw new Exception($"The merged add-on would have {faces:N0} faces ({corners:N0} corners, {points:N0} points); the game holds at most 65,535 of each in one part. Merge fewer add-ons into this one, or into a smaller one.");
        RemoveParts(b, objects, gone);
        var after = Conversion.WorldMatrices(Conversion.Objects(b));
        foreach (var (id, matrix) in after)
            if (!Conversion.Near(before[id], matrix)) throw new Exception($"Part {id} would move; merge cancelled.");
        int meshId = Conversion.Id(targetStructures[0], "bodyMeshVuid");
        return new EditPlan(b.ToJsonString(Indented), owners.ToDictionary(v => v, _ => meshId), owners.ToDictionary(v => v, _ => facesBefore),
                            gone, reparent, inPlace, target, $"target={string.Join("+", owners)}, merged={string.Join(",", shapes)}, images={string.Join(",", images)}, removed={string.Join(",", gone)}, mirror={mirror}, moved parts={reparent.Count}"
                            + differ(owners.Concat(shapes).Concat(images)));
    }

    /// Where the game really shows each part's shape (shape coordinates to vehicle space), read from the running game:
    /// saved parts by number, and the images of parts shown twice by the part they mirror. Where a part is missing the
    /// design's own maths is used.
    public sealed record LiveShapes(IReadOnlyDictionary<int, Matrix4x4> Parts, IReadOnlyDictionary<int, Matrix4x4> Images);

    public enum BooleanMode { ThroughHole = 0, Recess = 1, KeepOverlap = 2, Union = 3, CastWeld = 4, Slice = 5 }

    public sealed record BooleanOptions(
        BooleanMode Mode = BooleanMode.ThroughHole,
        Fill.Mode FillMode = Fill.Mode.Auto,
        float ClearanceMeters = 0f,
        bool KeepCutter = false,
        bool CleanSlivers = true,
        bool SelectSeam = true,
        float CastRadiusMeters = 0.025f,
        int CastSegments = 2,
        float CastSmooth = 0.50f,
        BooleanSeamMath.CastWeldProfile WeldProfile = BooleanSeamMath.CastWeldProfile.CastFillet);

    public sealed record SliceInPlaceInfo(
        int TargetVuid, int CutterVuid, int OutsideMeshId, int InsideMeshId,
        int[] TargetOwners, int[] CutterOwners, bool RemoveCutter);

    public sealed record UnionSeamCache(
        string BaseDesignJson, int TargetVuid, int TargetMeshId, int TargetFaceCount,
        int[] WeldedVerts, int InitialWeldedCount, string BaseSummary,
        Dictionary<int, int> MeshIds, Dictionary<int, int> OldFaces, List<int> Remove,
        List<(int Child, int Parent)> Reparent, bool Live,
        string? BaseMeshOnlyJson = null);

    public sealed record BooleanResult(
        EditPlan Plan, int PrimaryTargetVuid, int SeamEdgeCount,
        List<(Vector3 A, Vector3 B)>? SeamSegments, UnionSeamCache? SeamCache, SliceInPlaceInfo? SliceInfo);

    /// Unified Boolean 2.0 entry point for all 6 modes (ThroughHole, Recess, KeepOverlap, Union, CastWeld, Slice):
    /// auto-closes open-bottom cutters, applies signed Clearance offset, ephemerally caps open-ring targets for
    /// Recess/KeepOverlap/Slice winding, stitches T-junctions before Union weld, and returns cached seam/slice info.
    public static BooleanResult PlanBoolean(string json, int addon, IEnumerable<int> selected, BooleanOptions opt, LiveShapes? live = null)
    {
        var selList = selected.ToList();
        switch (opt.Mode)
        {
            case BooleanMode.ThroughHole:
            case BooleanMode.Recess:
            case BooleanMode.KeepOverlap:
            {
                bool pocket = opt.Mode == BooleanMode.Recess;
                bool keepInside = opt.Mode == BooleanMode.KeepOverlap;
                var plan = PlanCut(json, addon, selList, removeCutter: !opt.KeepCutter, pocket: pocket,
                    fill: opt.FillMode, live: live, keepInside: keepInside,
                    clearanceMeters: opt.ClearanceMeters, autoCloseCutter: true, capOpenTargetForWinding: true,
                    cleanSlivers: opt.CleanSlivers);
                int primaryTarget = plan.MeshIds.Keys.FirstOrDefault(v => v != addon, plan.Focus);
                return new BooleanResult(plan, primaryTarget, 0, null, null, null);
            }
            case BooleanMode.Union:
            case BooleanMode.CastWeld:
            {
                float radius = opt.Mode == BooleanMode.CastWeld ? opt.CastRadiusMeters : 0f;
                var seamSegs = new List<(Vector3 A, Vector3 B)>();
                var (plan, targetVuid, cache) = PlanUnionInternal(
                    json, addon, selList, opt.FillMode, live,
                    cleanSlivers: opt.CleanSlivers, seamSegmentsOut: seamSegs,
                    castBlendRadiusMeters: radius, castBlendSegments: opt.CastSegments,
                    castBlendSmooth: opt.CastSmooth, weldProfile: opt.WeldProfile,
                    keepCutter: opt.KeepCutter, clearanceMeters: opt.ClearanceMeters,
                    allowMultiSelectFallback: true);
                return new BooleanResult(plan, targetVuid, seamSegs.Count, seamSegs, cache, null);
            }
            case BooleanMode.Slice:
            {
                var (plan, sliceInfo) = PlanSliceInternal(
                    json, addon, selList, removeCutter: !opt.KeepCutter, fill: opt.FillMode,
                    live: live, clearanceMeters: opt.ClearanceMeters,
                    autoCloseCutter: true, capOpenTargetForWinding: true, allowMultiSelectFallback: true,
                    cleanSlivers: opt.CleanSlivers);
                return new BooleanResult(plan, sliceInfo.TargetVuid, 0, null, null, sliceInfo);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(opt.Mode), $"Unknown boolean mode: {opt.Mode}");
        }
    }

    /// Fast (< 2 ms) post-union seam rebuild from cached post-stitch/post-weld base state when scrubbing
    /// CastRadiusMeters, CastSegments, CastSmooth, WeldProfile, or CleanSlivers.
    public static (string DesignJson, int SeamEdgeCount, List<(Vector3 A, Vector3 B)> SeamSegments, string Summary)
        RebuildUnionSeamFromCache(UnionSeamCache cache, BooleanOptions opt)
    {
        var doc = Conversion.Parse(cache.BaseDesignJson);
        var meshData = MeshOf(doc["meshes"]!.AsArray(), cache.TargetMeshId)
            ?? throw new Exception($"Cached target mesh {cache.TargetMeshId} not found.");
        var weldedVerts = new HashSet<int>(cache.WeldedVerts);
        var seamSegments = new List<(Vector3 A, Vector3 B)>();
        float radius = opt.Mode == BooleanMode.CastWeld ? opt.CastRadiusMeters : 0f;

        var (sliversCollapsed, castFaces) = ProcessUnionSeam(
            meshData, cache.TargetFaceCount, weldedVerts,
            opt.CleanSlivers, seamSegments,
            radius, opt.CastSegments, opt.CastSmooth, opt.WeldProfile, opt.SelectSeam);

        string sliverNote = sliversCollapsed > 0 ? $" {sliversCollapsed} seam sliver{(sliversCollapsed == 1 ? "" : "s")} cleaned." : "";
        string castNote = castFaces > 0 ? $" {castFaces} cast-blend collar faces added." : "";
        string summary = $"{cache.BaseSummary}{sliverNote}{castNote}";
        return (doc.ToJsonString(Indented), seamSegments.Count, seamSegments, summary);
    }

    /// Ultra-fast (~1-2 ms) single-mesh seam rebuild for live popup scrubbing: operates ONLY on the single
    /// cached target mesh stub (~15 KB) instead of parsing/serializing the entire 800-part vehicle JSON.
    public static (string MeshOnlyJson, int SeamEdgeCount, List<(Vector3 A, Vector3 B)> SeamSegments, string Summary)
        RebuildUnionSeamMeshOnly(UnionSeamCache cache, BooleanOptions opt)
    {
        if (string.IsNullOrEmpty(cache.BaseMeshOnlyJson))
        {
            var full = RebuildUnionSeamFromCache(cache, opt);
            return (full.DesignJson, full.SeamEdgeCount, full.SeamSegments, full.Summary);
        }
        var stub = Conversion.Parse(cache.BaseMeshOnlyJson);
        var meshData = MeshOf(stub["meshes"]!.AsArray(), cache.TargetMeshId)
            ?? throw new Exception($"Cached target mesh {cache.TargetMeshId} not found.");
        var weldedVerts = new HashSet<int>(cache.WeldedVerts);
        var seamSegments = new List<(Vector3 A, Vector3 B)>();
        float radius = opt.Mode == BooleanMode.CastWeld ? opt.CastRadiusMeters : 0f;

        var (sliversCollapsed, castFaces) = ProcessUnionSeam(
            meshData, cache.TargetFaceCount, weldedVerts,
            opt.CleanSlivers, seamSegments,
            radius, opt.CastSegments, opt.CastSmooth, opt.WeldProfile, opt.SelectSeam);

        MeshPlans.HorizontalOnZeroNormal(stub, fix: true);
        string sliverNote = sliversCollapsed > 0 ? $" {sliversCollapsed} seam sliver{(sliversCollapsed == 1 ? "" : "s")} cleaned." : "";
        string castNote = castFaces > 0 ? $" {castFaces} cast-blend collar faces added." : "";
        string summary = $"{cache.BaseSummary}{sliverNote}{castNote}";
        return (stub.ToJsonString(), seamSegments.Count, seamSegments, summary);
    }

    /// Builds a tiny minimal vehicle blueprint JSON containing ONLY the specified mesh entries (~15 KB instead of 5 MB),
    /// preserving all top-level metadata keys so Sprocket's VehicleBlueprintSerializer deserializes just the changed
    /// PlateStructureMeshBlueprint(s) in ~1-2 ms.
    public static string BuildMinimalMeshStubJson(JsonObject fullDesign, IEnumerable<int> meshVuids)
    {
        var want = new HashSet<int>(meshVuids);
        var stub = new JsonObject();
        foreach (var kv in fullDesign)
        {
            if (kv.Key is "objects" or "blueprints" or "meshes" || kv.Value == null) continue;
            stub[kv.Key] = Clone(kv.Value);
        }
        stub["objects"] = new JsonArray();
        stub["blueprints"] = new JsonArray();
        var outMeshes = new JsonArray();
        if (fullDesign["meshes"] is JsonArray allMeshes)
        {
            foreach (var m in allMeshes)
                if (m?["vuid"]?.GetValue<int>() is int id && want.Contains(id))
                    outMeshes.Add(Clone(m));
        }
        stub["meshes"] = outMeshes;
        return stub.ToJsonString();
    }

    /// Zero-DOM JsonDocument extractor (~4 ms on 800-part 5 MB blueprints!) producing a pruned mini-blueprint
    /// containing ONLY the cutter add-on, target(s), their mirror twins, ancestor chains (for exact WorldMatrices),
    /// direct children of the cutter (for reparenting/keep checks), and their referenced structure blueprints & meshes.
    public static string ExtractBooleanSubBlueprint(string fullJson, int addon, IEnumerable<int> selected)
    {
        using var doc = JsonDocument.Parse(fullJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("objects", out var objsEl) || objsEl.ValueKind != JsonValueKind.Array)
            return fullJson;

        static bool TryInt(JsonElement el, string prop, out int val)
        {
            if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out val))
                return true;
            val = -1;
            return false;
        }
        static int MirrorVuidOf(JsonElement el) =>
            el.ValueKind == JsonValueKind.Object
            && el.TryGetProperty("transform", out var tr) && tr.ValueKind == JsonValueKind.Object
            && TryInt(tr, "mirrorVuid", out int mv) ? mv : -1;

        var objInfo = new Dictionary<int, (int Pvuid, int Mirror, int StructBp, int StructId, JsonElement El)>();
        foreach (var o in objsEl.EnumerateArray())
        {
            if (!TryInt(o, "vuid", out int vuid)) continue;
            TryInt(o, "pvuid", out int pvuid);
            TryInt(o, "structureBlueprintVuid", out int sbp);
            TryInt(o, "structureID", out int sid);
            objInfo[vuid] = (pvuid, MirrorVuidOf(o), sbp, sid, o);
        }
        if (!objInfo.ContainsKey(addon)) return fullJson;

        var keepObjs = new HashSet<int> { addon };
        var selList = selected.Where(objInfo.ContainsKey).Distinct().ToList();
        foreach (int s in selList) keepObjs.Add(s);

        int addonParent = objInfo[addon].Pvuid;
        if (selList.Count == 0 && objInfo.ContainsKey(addonParent))
            keepObjs.Add(addonParent);

        var seedStructs = new HashSet<int>();
        foreach (int id in keepObjs.ToList())
        {
            var info = objInfo[id];
            if (info.Mirror >= 0 && objInfo.ContainsKey(info.Mirror)) keepObjs.Add(info.Mirror);
            if (info.StructBp >= 0) seedStructs.Add(info.StructBp);
        }
        foreach (var (id, info) in objInfo)
        {
            if (info.Mirror >= 0 && keepObjs.Contains(info.Mirror)) keepObjs.Add(id);
            if (info.StructBp >= 0 && seedStructs.Contains(info.StructBp)) keepObjs.Add(id);
        }

        var cutterIds = new HashSet<int> { addon };
        int addonMirror = objInfo[addon].Mirror;
        if (addonMirror >= 0 && objInfo.ContainsKey(addonMirror)) cutterIds.Add(addonMirror);
        foreach (var (id, info) in objInfo)
            if (cutterIds.Contains(info.Pvuid)) keepObjs.Add(id);

        foreach (int id in keepObjs.ToList())
        {
            int cur = id, guard = 64;
            while (guard-- > 0 && objInfo.TryGetValue(cur, out var co))
            {
                if (co.Pvuid < 0 || !objInfo.ContainsKey(co.Pvuid) || !keepObjs.Add(co.Pvuid)) break;
                cur = co.Pvuid;
            }
        }

        var keepBlocks = new HashSet<int>();
        foreach (int id in keepObjs)
        {
            var info = objInfo[id];
            if (info.StructBp >= 0) keepBlocks.Add(info.StructBp);
            if (info.StructId >= 0) keepBlocks.Add(info.StructId);
        }

        var keepMeshes = new HashSet<int>();
        var keptBlockRaw = new List<string>();
        if (root.TryGetProperty("blueprints", out var blksEl) && blksEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var blk in blksEl.EnumerateArray())
            {
                if (!TryInt(blk, "id", out int bid) || !keepBlocks.Contains(bid)) continue;
                keptBlockRaw.Add(blk.GetRawText());
                if (blk.TryGetProperty("blueprint", out var bp) && TryInt(bp, "bodyMeshVuid", out int mid) && mid >= 0)
                    keepMeshes.Add(mid);
            }
        }

        var keptMeshRaw = new List<string>();
        if (root.TryGetProperty("meshes", out var meshesEl) && meshesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in meshesEl.EnumerateArray())
            {
                if (TryInt(m, "vuid", out int mid) && keepMeshes.Contains(mid))
                    keptMeshRaw.Add(m.GetRawText());
            }
        }

        var sb = new System.Text.StringBuilder(Math.Min(fullJson.Length, 65536));
        sb.Append('{');
        bool firstProp = true;
        void WritePropName(string name)
        {
            if (!firstProp) sb.Append(',');
            firstProp = false;
            sb.Append('"').Append(name).Append("\":");
        }

        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Name is "objects" or "blueprints" or "meshes") continue;
            WritePropName(prop.Name);
            sb.Append(prop.Value.GetRawText());
        }

        WritePropName("objects");
        sb.Append('[');
        bool first = true;
        foreach (var o in objsEl.EnumerateArray())
        {
            if (!TryInt(o, "vuid", out int vuid) || !keepObjs.Contains(vuid)) continue;
            if (!first) sb.Append(',');
            first = false;
            sb.Append(o.GetRawText());
        }
        sb.Append(']');

        WritePropName("blueprints");
        sb.Append('[');
        for (int i = 0; i < keptBlockRaw.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(keptBlockRaw[i]);
        }
        sb.Append(']');

        WritePropName("meshes");
        sb.Append('[');
        for (int i = 0; i < keptMeshRaw.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(keptMeshRaw[i]);
        }
        sb.Append(']');
        sb.Append('}');
        return sb.ToString();
    }

    /// Computes world-space intersection segments between cutter `addon` (auto-closed if open + offset by clearanceMeters)
    /// and target structure(s) for live 3D Amber viewport preview (< 0.5 ms).
    public static List<(Vector3 A, Vector3 B)> ComputeBooleanPreviewWorld(
        string json, int addon, IEnumerable<int> selected, float clearanceMeters, LiveShapes? live = null)
    {
        var allSegs = new List<(Vector3 A, Vector3 B)>();
        try
        {
            var b = Conversion.Parse(json);
            var objects = Conversion.Objects(b);
            if (!objects.TryGetValue(addon, out var cutObj) || Conversion.GuidOf(cutObj) != Conversion.AddonGuid)
                return allSegs;
            var blocks = b["blueprints"]!.AsArray();
            var before = Conversion.WorldMatrices(objects);
            var cutters = new List<int> { addon };
            if (Twin(objects, blocks, before, addon) is int twin && Conversion.GuidOf(objects[twin]) == Conversion.AddonGuid)
                cutters.Add(twin);

            bool Structure(int v) => !cutters.Contains(v) && objects.TryGetValue(v, out var o) && o["structureBlueprintVuid"] != null;
            var targets = selected.Where(Structure).Distinct().ToList();
            if (targets.Count == 0) targets = cutters.Select(c => Conversion.Id(objects[c], "pvuid")).Where(Structure).Distinct().ToList();
            if (targets.Count == 0) return allSegs;

            var place = Placement(objects, before, live);
            float skirt = MathF.Max(0.015f, MathF.Abs(clearanceMeters) + 0.015f);
            TryCloseOpenAddonForUnion(b, objects, blocks, addon, targets[0], place, skirt);

            var meshes = b["meshes"]!.AsArray();
            var cutterMeshes = new List<(List<Vector3> World, List<int[]> Faces)>();
            foreach (int c in cutters)
            {
                var m = MeshOf(meshes, Conversion.Id(Block(blocks, Conversion.Id(objects[c], "structureBlueprintVuid"))["blueprint"]!, "bodyMeshVuid"))?["mesh"] as JsonObject;
                if (m == null) continue;
                var raw = m["vertices"]!.AsArray().Select(MeshCut.F).ToArray();
                var faces = m["faces"]!.AsArray().Select(f => f!["v"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray()).ToList();
                foreach (var at in Imaged(objects, c) ? new[] { place.At(c), place.ImageAt(c) } : new[] { place.At(c) })
                {
                    var world = Enumerable.Range(0, raw.Length / 3).Select(i => Vector3.Transform(new Vector3(raw[3 * i], raw[3 * i + 1], raw[3 * i + 2]), at)).ToList();
                    if (MathF.Abs(clearanceMeters) > 1e-5f)
                        world = BooleanSeamMath.OffsetSolid(world, faces, clearanceMeters);
                    cutterMeshes.Add((world, faces));
                }
            }
            if (cutterMeshes.Count == 0) return allSegs;

            foreach (int t in targets)
            {
                var m = MeshOf(meshes, Conversion.Id(Block(blocks, Conversion.Id(objects[t], "structureBlueprintVuid"))["blueprint"]!, "bodyMeshVuid"))?["mesh"] as JsonObject;
                if (m == null) continue;
                var raw = m["vertices"]!.AsArray().Select(MeshCut.F).ToArray();
                var faces = m["faces"]!.AsArray().Select(f => f!["v"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray()).ToList();
                var tWorld = Enumerable.Range(0, raw.Length / 3).Select(i => Vector3.Transform(new Vector3(raw[3 * i], raw[3 * i + 1], raw[3 * i + 2]), place.At(t))).ToList();
                foreach (var (cWorld, cFaces) in cutterMeshes)
                    allSegs.AddRange(MeshCut.IntersectionSegments(tWorld, faces, cWorld, cFaces));
            }
        }
        catch { }
        return allSegs;
    }

    /// Boolean cut: the shape of add-on `cutter` (and its mirror twin, if any) is cut out of the other selected
    /// structures, or out of the structure it sits on when nothing else is selected. Any closed shape works. With
    /// `pocket`, the add-on's surface inside the structure becomes walls and a floor (a recess instead of a hole).
    /// A mirrored target (a twin pair sharing its shape, or a part shown twice) is cut on both sides, as the game's own
    /// shape editing does: its mirror marks are never changed. With `keepInside`, the opposite (an intersect): only what is
    /// inside the add-on stays, closed by the add-on's surface.
    public static EditPlan PlanCut(string json, int cutter, IEnumerable<int> selected, bool removeCutter, bool pocket,
                                   Fill.Mode fill = Fill.Mode.Fewest, LiveShapes? live = null, bool keepInside = false,
                                   float clearanceMeters = 0f, bool autoCloseCutter = false, bool capOpenTargetForWinding = false,
                                   bool cleanSlivers = true)
    {
        var b = Conversion.Parse(json);
        var objects = Conversion.Objects(b);
        if (!objects.TryGetValue(cutter, out var cutObj) || Conversion.GuidOf(cutObj) != Conversion.AddonGuid)
            throw new Exception("Only an add-on can cut; refresh your selection.");
        var blocks = b["blueprints"]!.AsArray();
        var before = Conversion.WorldMatrices(objects);
        var cutters = new List<int> { cutter };
        if (Twin(objects, blocks, before, cutter) is int twin && Conversion.GuidOf(objects[twin]) == Conversion.AddonGuid) cutters.Add(twin);
        bool Structure(int v) => !cutters.Contains(v) && objects.TryGetValue(v, out var o) && o["structureBlueprintVuid"] != null;
        var targets = selected.Where(Structure).Distinct().ToList();
        if (targets.Count == 0) targets = cutters.Select(c => Conversion.Id(objects[c], "pvuid")).Where(Structure).Distinct().ToList();
        if (targets.Count == 0) throw new Exception("Select the shape to cut as well (this add-on isn't sitting on one).");
        var place = Placement(objects, before, live);

        // Work on a cloned meshes copy for auto-closing the cutter when KeepCutter is on so the kept cutter stays untouched!
        JsonArray cutterMeshes = b["meshes"]!.AsArray();
        if (autoCloseCutter)
        {
            var bCutter = Conversion.Parse(json);
            var objCutter = Conversion.Objects(bCutter);
            var blkCutter = bCutter["blueprints"]!.AsArray();
            float skirt = MathF.Max(0.015f, MathF.Abs(clearanceMeters) + 0.015f);
            if (TryCloseOpenAddonForUnion(bCutter, objCutter, blkCutter, cutter, targets[0], place, skirt))
            {
                blocks = blkCutter;
                cutterMeshes = bCutter["meshes"]!.AsArray();
                objects = objCutter;
                // Keep `b` clean if removeCutter == false; only cutterShapes reads cutterMeshes.
                var (shapesClosed, mirroredClosed) = CutterShapes(objCutter, blkCutter, cutterMeshes, place, cutters, "cutting add-on");
                objects = Conversion.Objects(b);
                blocks = b["blueprints"]!.AsArray();
                var cutRes = CutTargets(b, objects, before, place, cutters, shapesClosed, mirroredClosed, targets, pocket, fill, keepInside, clearanceMeters, capOpenTargetForWinding, cleanSlivers);
                return FinishPlanCut(b, objects, before, place, cutter, cutters, removeCutter, keepInside, cutRes);
            }
        }

        var (shapes, mirroredCut) = CutterShapes(objects, blocks, cutterMeshes, place, cutters, "cutting add-on");
        var res = CutTargets(b, objects, before, place, cutters, shapes, mirroredCut, targets, pocket, fill, keepInside, clearanceMeters, capOpenTargetForWinding, cleanSlivers);
        return FinishPlanCut(b, objects, before, place, cutter, cutters, removeCutter, keepInside, res);
    }

    static EditPlan FinishPlanCut(
        JsonObject b, Dictionary<int, JsonObject> objects, Dictionary<int, Matrix4x4> before,
        (Func<int, Matrix4x4> At, Func<int, Matrix4x4> ImageAt, Func<IEnumerable<int>, string> Differ) place,
        int cutter, List<int> cutters, bool removeCutter, bool keepInside,
        (bool InPlace, Dictionary<int, int> MeshIds, Dictionary<int, int> OldFaces, List<string> Report, List<int[]> Groups) res)
    {
        var (inPlace, meshIds, oldFaces, report, groups) = res;
        if (report.Count == 0) throw new Exception("The add-on doesn't overlap the shape it would cut; move it into the plate first.");

        string removed = "";
        var remove = new List<int>();
        if (removeCutter)
        {
            if (objects.Values.Any(o => cutters.Contains(Conversion.Id(o, "pvuid")))) removed = " Kept the add-on: other parts are attached to it.";
            else { RemoveParts(b, objects, cutters); remove = cutters; removed = " Removed the cutting add-on."; }
        }
        var after = Conversion.WorldMatrices(Conversion.Objects(b));
        foreach (var (id, matrix) in after)
            if (!Conversion.Near(before[id], matrix)) throw new Exception($"Part {id} would move; cut cancelled.");
        return new EditPlan(b.ToJsonString(Indented), meshIds, oldFaces, remove, new(), inPlace, remove.Count > 0 ? meshIds.Keys.First() : cutter,
                           (keepInside ? "Kept only the overlap: " : "Cut ") + string.Join(", ", report) + "." + removed + place.Differ(cutters.Concat(groups.SelectMany(g => g))));
    }

    /// A shape to cut with, in vehicle space, with each face's thickness and thickening mode.
    sealed record CutShape(List<Vector3> World, List<int[]> Faces, List<float[]> Thickness, List<byte[]> Modes);

    /// The shapes of `cutters` (a part, with its mirror twin) where they show, with the image of a part the game shows
    /// twice; refused unless each is closed (it needs an inside to cut with). Also whether they cut mirrored (a twin pair
    /// or an image). `what` names them in a refusal.
    static (List<CutShape> Shapes, bool Mirrored) CutterShapes(Dictionary<int, JsonObject> objects, JsonArray blocks, JsonArray meshes,
        (Func<int, Matrix4x4> At, Func<int, Matrix4x4> ImageAt, Func<IEnumerable<int>, string> Differ) place, List<int> cutters, string what)
    {
        bool imaged = Imaged(objects, cutters[0]);
        var placed = cutters.Select(c => (Part: c, At: place.At(c))).ToList(); // where each shape shows
        if (imaged) placed.Add((cutters[0], place.ImageAt(cutters[0])));
        var shapes = placed.Select(pc =>
        {
            var (c, at) = pc;
            var mesh = MeshOf(meshes, Conversion.Id(Block(blocks, Conversion.Id(objects[c], "structureBlueprintVuid"))["blueprint"]!, "bodyMeshVuid"))?["mesh"]
                       ?? throw new Exception($"The {what} has no hand-made shape.");
            var raw = mesh["vertices"]!.AsArray().Select(x => MeshCut.F(x)).ToArray();
            var world = Enumerable.Range(0, raw.Length / 3).Select(i => Vector3.Transform(new Vector3(raw[3 * i], raw[3 * i + 1], raw[3 * i + 2]), at)).ToList();
            var faces = mesh["faces"]!.AsArray().Select(f => f!.AsObject()).ToList();
            if (OpenEdges(world, faces.Select(f => f["v"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray()).ToList()) is int open and > 0)
                throw new Exception($"The {what} isn't a closed shape ({open} edges have a face on one side only), so it has no inside to cut with. Close its open sides, or use a closed shape.");
            return new CutShape(world,
                    faces.Select(f => f["v"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray()).ToList(),
                    faces.Select(f => f["t"]!.AsArray().Select(x => MeshCut.F(x)).ToArray()).ToList(),
                    faces.Select(f => Enumerable.Range(0, f["v"]!.AsArray().Count).Select(k => (byte)((ulong)MeshCut.L(f["tm"]) >> (8 * k))).ToArray()).ToList());
        }).ToList();
        return (shapes, cutters.Count == 2 || imaged);
    }

    /// Cuts `targets` in design `b` with `shapes` (CutterShapes of `cutters`), as PlanCut describes; what changed, for the
    /// plan: whether in place is possible, each changed part's mesh and face count before, a line per cut shape, and the
    /// target groups.
    static (bool InPlace, Dictionary<int, int> MeshIds, Dictionary<int, int> OldFaces, List<string> Report, List<int[]> Groups) CutTargets(
        JsonObject b, Dictionary<int, JsonObject> objects, Dictionary<int, Matrix4x4> before,
        (Func<int, Matrix4x4> At, Func<int, Matrix4x4> ImageAt, Func<IEnumerable<int>, string> Differ) place,
        List<int> cutters, List<CutShape> shapes, bool mirroredCut, List<int> targets, bool pocket, Fill.Mode fill, bool keepInside,
        float clearanceMeters = 0f, bool capOpenTargetForWinding = false, bool cleanSlivers = true)
    {
        var blocks = b["blueprints"]!.AsArray();
        bool inPlace = true;
        var meshIds = new Dictionary<int, int>();
        var oldFaces = new Dictionary<int, int>();
        var report = new List<string>();
        // A mirror pair of targets shares one shape, and a target the game shows twice shares it with its image: the shape
        // is cut once and both sides show the cut. A mirrored cut uses the target's side only (the twin cutter makes the
        // other side's cut); a cut on one side looks from both sides, so the hole lands wherever the cutter is.
        var groups = new List<int[]>();
        foreach (int t in targets)
        {
            if (groups.Any(g => g.Contains(t))) continue;
            groups.Add(Twin(objects, blocks, before, t) is int tt && !cutters.Contains(tt) ? new[] { t, tt } : new[] { t });
        }
        foreach (var group in groups)
        {
            int target = group[0];
            var views = new List<Matrix4x4> { place.At(target) };
            if (!mirroredCut && group.Length == 2) views.Add(place.At(group[1]));
            else if (!mirroredCut && Imaged(objects, target)) views.Add(place.ImageAt(target));
            var solids = new List<MeshCut.Solid>();
            foreach (var view in views)
            {
                if (!Matrix4x4.Invert(view, out var intoTarget)) throw new Exception($"Part {target}'s transform can't be inverted.");
                foreach (var s in shapes.Select(s =>
                {
                    var outward = Outward(s.World.Select(p => Vector3.Transform(p, intoTarget)).ToList(), s.Faces, s.Thickness, s.Modes);
                    if (MathF.Abs(clearanceMeters) > 1e-5f)
                        outward = outward with { Verts = BooleanSeamMath.OffsetSolid(outward.Verts, outward.Faces, clearanceMeters) };
                    return outward;
                }))
                    // A cutter on the centre line looks the same from both sides: cut with it once.
                    if (!solids.Any(o => o.Verts.Count == s.Verts.Count && s.Verts.All(p => o.Verts.Any(q => Vector3.DistanceSquared(p, q) < 1e-8f)))) solids.Add(s);
            }
            inPlace &= OwnsMesh(objects, group); // a part sharing its settings with another only gets its own by reloading
            var (owned, meshData) = OwnMesh(b, objects, group, "cut");
            int facesBefore = meshData["mesh"]!["faces"]!.AsArray().Count;
            IReadOnlyList<Vector3>? windingVerts = null;
            IReadOnlyList<int[]>? windingFaces = null;
            bool windingClosed = false;
            if ((pocket || keepInside) && capOpenTargetForWinding)
                (windingVerts, windingFaces, windingClosed) = BuildClosedTargetWindingMesh(meshData);
            var changedVerts = new HashSet<int>();
            var result = MeshCut.Cut(meshData, solids, pocket, fill, keepInside, windingVerts, windingFaces, windingClosed, changedVerts);
            foreach (int t in group) oldFaces[t] = facesBefore;
            if (result.FacesCut == 0) continue;
            if (changedVerts.Count > 0)
                BooleanMeshCleaner.SanitizeMeshJson(meshData, activeVertices: changedVerts, collapseShortSlivers: cleanSlivers);
            foreach (var structure in owned)
                structure["armourVolume"] = Math.Max(0, (structure["armourVolume"]?.GetValue<double>() ?? 0) + result.ArmourChange);
            foreach (int t in group) meshIds[t] = Conversion.Id(owned[0], "bodyMeshVuid");
            report.Add($"{result.FacesCut} faces of part {string.Join(" and its twin ", group)}"
                       + (!pocket && !keepInside ? ""
                          : result.Open && result.PocketFaces == 0 ? (pocket ? " (its plates don't enclose a space there, so a plain hole: no walls)" : " (its plates don't enclose a space there, so they're only trimmed)")
                          : pocket ? $" ({result.PocketFaces} pocket plates)" : $" ({result.PocketFaces} plates from the add-on close it)")
                       + (result.RivetsMoved + result.RivetsDropped > 0 ? $", rivets {result.RivetsMoved} moved {result.RivetsDropped} removed" : ""));
        }
        return (inPlace, meshIds, oldFaces, report, groups);
    }

    /// Ephemerally caps open loops on `meshData` in memory ONLY for MeshCut's inside-structure Winding test
    /// so open-ring turrets/hulls get full Recess/KeepOverlap/Slice walls & floors without altering the real target.
    static (List<Vector3>? Verts, List<int[]>? Faces, bool Closed) BuildClosedTargetWindingMesh(JsonObject meshData)
    {
        if (meshData["mesh"] is not JsonObject mesh) return (null, null, false);
        var raw = mesh["vertices"]!.AsArray().Select(MeshCut.F).ToArray();
        var verts = new List<Vector3>(raw.Length / 3);
        for (int i = 0; i + 2 < raw.Length; i += 3)
            verts.Add(new Vector3(raw[i], raw[i + 1], raw[i + 2]));
        var faces = mesh["faces"]!.AsArray().Select(f => f!["v"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray()).ToList();
        if (OpenEdges(verts, faces) == 0) return (null, null, true);
        var thicks = faces.Select(_ => 5f).ToList();
        if (!TryCloseOpenAddonGeometry(verts, faces, thicks, Vector3.Zero, out int added, extrudeDist: 0f) || added == 0)
            return (null, null, false);
        return (verts, faces, OpenEdges(verts, faces) == 0);
    }

    /// The one shape a union or slice with add-on `addon` works on: the one other selected part with a hand-made shape,
    /// or else the shape the add-on sits on. With `allowMultiSelectFallback`, picks parent `pvuid` if selected, else first selected.
    static int OneTarget(Dictionary<int, JsonObject> objects, int addon, IEnumerable<int> selected, bool allowMultiSelectFallback = false)
    {
        if (!objects.TryGetValue(addon, out var a) || Conversion.GuidOf(a) != Conversion.AddonGuid) throw new Exception("Only an add-on can do this; refresh your selection.");
        bool Shape(int v) => v != addon && objects.TryGetValue(v, out var o) && o["structureBlueprintVuid"] != null;
        var picked = selected.Where(Shape).Distinct().ToList();
        int parent = Conversion.Id(a, "pvuid");
        if (picked.Count > 1)
        {
            if (!allowMultiSelectFallback) throw new Exception("Select only one other shape, then this add-on last.");
            return picked.Contains(parent) ? parent : picked[0];
        }
        if (picked.Count == 1) return picked[0];
        return Shape(parent) ? parent : throw new Exception("Select the other shape as well (this add-on isn't sitting on one), then this add-on last.");
    }

    /// Boolean union (Blender's Union): add-on `addon` and the shape `target` it overlaps become one shape, the outside of
    /// both: the target loses its surface inside the add-on, the add-on loses its surface inside the target (as the target
    /// was before), and what's left of the add-on joins the target (PlanMerge). Both must be closed. Mirror twins and parts
    /// shown twice go as in PlanCut and PlanMerge.
    public static EditPlan PlanUnion(string json, int addon, IEnumerable<int> selected, Fill.Mode fill = Fill.Mode.Fewest,
                                     LiveShapes? live = null, bool cleanSlivers = false, List<(Vector3 A, Vector3 B)>? seamSegmentsOut = null,
                                     float castBlendRadiusMeters = 0f, int castBlendSegments = 2, float castBlendSmooth = 0.5f,
                                     BooleanSeamMath.CastWeldProfile weldProfile = BooleanSeamMath.CastWeldProfile.CastFillet)
        => PlanUnionInternal(json, addon, selected, fill, live, cleanSlivers, seamSegmentsOut,
                             castBlendRadiusMeters, castBlendSegments, castBlendSmooth, weldProfile,
                             keepCutter: false, clearanceMeters: 0f, allowMultiSelectFallback: false).Plan;

    static (EditPlan Plan, int TargetVuid, UnionSeamCache Cache) PlanUnionInternal(
        string json, int addon, IEnumerable<int> selected, Fill.Mode fill, LiveShapes? live,
        bool cleanSlivers, List<(Vector3 A, Vector3 B)>? seamSegmentsOut,
        float castBlendRadiusMeters, int castBlendSegments, float castBlendSmooth,
        BooleanSeamMath.CastWeldProfile weldProfile, bool keepCutter, float clearanceMeters, bool allowMultiSelectFallback)
    {
        var counts = FaceCounts(json);
        var b0 = Conversion.Parse(json);
        var objects0 = Conversion.Objects(b0);
        var blocks0 = b0["blueprints"]!.AsArray();
        var before = Conversion.WorldMatrices(objects0);
        int target = OneTarget(objects0, addon, selected, allowMultiSelectFallback);
        var joined = Twin(objects0, blocks0, before, target) is int tt ? new List<int> { target, tt } : new List<int> { target };
        if (joined.Contains(addon)) throw new Exception("An add-on can't be joined with its own mirror twin.");
        var place = Placement(objects0, before, live);

        // Auto-close open-bottom add-ons (e.g. flush roof bosses with deleted bottom faces) using nearest-target-surface
        // orientation and skirt depth >= 15 mm + |clearance|.
        bool workingModified = false;
        float skirtDepth = MathF.Max(0.015f, MathF.Abs(clearanceMeters) + 0.015f);
        if (TryCloseOpenAddonForUnion(b0, objects0, blocks0, addon, target, place, skirtDepth))
            workingModified = true;

        // Apply Clearance directly to the working add-on mesh in `b0` BEFORE both cuts so the target hole
        // and the merged add-on walls share the EXACT same intersection surface (fixing 0-seam-points on Clearance != 0!).
        if (MathF.Abs(clearanceMeters) > 1e-5f)
        {
            var addonGroup = Twin(objects0, blocks0, before, addon) is int at && Conversion.GuidOf(objects0[at]) == Conversion.AddonGuid
                ? new[] { addon, at } : new[] { addon };
            var (_, ownedAddonMeshData) = OwnMesh(b0, objects0, addonGroup, "offset for union");
            var ownedAddonMesh = ownedAddonMeshData["mesh"]!.AsObject();
            var aRaw = ownedAddonMesh["vertices"]!.AsArray().Select(MeshCut.F).ToArray();
            var aVerts = Enumerable.Range(0, aRaw.Length / 3).Select(i => new Vector3(aRaw[3 * i], aRaw[3 * i + 1], aRaw[3 * i + 2])).ToList();
            var aFaces = ownedAddonMesh["faces"]!.AsArray().Select(f => f!["v"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray()).ToList();
            var offsetVerts = BooleanSeamMath.OffsetSolid(aVerts, aFaces, clearanceMeters);
            ownedAddonMesh["vertices"] = new JsonArray(offsetVerts.SelectMany(v => new[] { v.X, v.Y, v.Z }).Select(x => (JsonNode?)x).ToArray());
            workingModified = true;
        }
        string workJson = workingModified ? b0.ToJsonString(Indented) : json;

        // Ephemerally cap open loops on the target (e.g. turret ring / mantlet opening) in a cloned mesh array
        // ONLY for CutterShapes (trimming the interior of the add-on); the real target mesh in workJson stays untouched!
        var targetCutterMeshes = BuildClosedTargetCutterMeshes(b0, objects0, blocks0, joined);
        var (targetShapes, targetMirrored) = CutterShapes(objects0, blocks0, targetCutterMeshes, place, joined, "shape to join with");

        var cut = PlanCut(workJson, addon, new[] { target }, removeCutter: false, pocket: false, fill, live,
            keepInside: false, clearanceMeters: 0f, autoCloseCutter: false, capOpenTargetForWinding: false, cleanSlivers: false);
        var b = Conversion.Parse(cut.DesignJson);
        var objects = Conversion.Objects(b);
        var (_, _, _, report, _) = CutTargets(b, objects, before, place, joined, targetShapes, targetMirrored, new List<int> { addon },
            pocket: false, fill, keepInside: false, clearanceMeters: 0f, capOpenTargetForWinding: false, cleanSlivers: false);
        if (report.Count == 0) throw new Exception("The add-on doesn't overlap the shape to join with; move it into the shape first.");
        JsonObject MeshDataOf(JsonObject design) => MeshOf(design["meshes"]!.AsArray(), Conversion.Id(Block(design["blueprints"]!.AsArray(),
            Conversion.Id(Conversion.Objects(design)[target], "structureBlueprintVuid"))["blueprint"]!, "bodyMeshVuid"))!;
        JsonObject ShapeOf(JsonObject design) => MeshDataOf(design)["mesh"]!.AsObject();
        var cutTargetMesh = ShapeOf(b);
        int first = cutTargetMesh["vertices"]!.AsArray().Count / 3; // the add-on's points come after the target's
        int targetFaceCount = cutTargetMesh["faces"]!.AsArray().Count;
        var merged = PlanMerge(b.ToJsonString(Indented), target, new[] { addon }, live);
        var joinedDesign = Conversion.Parse(merged.DesignJson);

        // If KeepCutter is true, restore the original untouched cutter add-on(s) into joinedDesign and clear Remove!
        List<int> finalRemove = merged.Remove;
        List<(int Child, int Parent)> finalReparent = merged.Reparent;
        if (keepCutter && merged.Remove.Count > 0)
        {
            RestoreKeptCutters(joinedDesign, json, merged.Remove);
            finalRemove = new List<int>();
            finalReparent = new List<(int Child, int Parent)>();
        }

        var joinedMeshData = MeshDataOf(joinedDesign);
        var joinedMesh = joinedMeshData["mesh"]!.AsObject();

        // Stitch T-junctions on curved multi-facet roofs / Rectangle fill before vertex-to-vertex Weld!
        targetFaceCount = StitchSeamTJunctionsOnMesh(joinedMeshData, targetFaceCount, first);

        var weldedVerts = new HashSet<int>();
        int welded = Weld(joinedMesh, first, weldedVertsOut: weldedVerts); // the seam: where the two cut edges meet

        string baseSummary = $"Joined (union): {cut.Summary.TrimEnd('.')}; {string.Join(", ", report)}; {merged.Summary} {welded} seam points joined.";
        int targetMeshId = merged.MeshIds[target];
        var oldFacesMap = merged.MeshIds.Keys.ToDictionary(v => v, v => counts[v]);
        bool liveOk = cut.Live && merged.Live;

        // Snapshot post-stitch, post-weld base state for < 2 ms RebuildUnionSeamMeshOnly / RebuildUnionSeamFromCache!
        string meshOnlyStub = BuildMinimalMeshStubJson(joinedDesign, new[] { targetMeshId });
        var cache = new UnionSeamCache(
            joinedDesign.ToJsonString(), target, targetMeshId, targetFaceCount,
            weldedVerts.ToArray(), welded, baseSummary,
            new Dictionary<int, int>(merged.MeshIds), oldFacesMap,
            finalRemove, finalReparent, liveOk, meshOnlyStub);

        int sliversCollapsed = 0;
        int castFaces = 0;
        if (cleanSlivers || seamSegmentsOut != null || castBlendRadiusMeters > 1e-4f)
            (sliversCollapsed, castFaces) = ProcessUnionSeam(joinedMeshData, targetFaceCount, weldedVerts, cleanSlivers, seamSegmentsOut,
                castBlendRadiusMeters, castBlendSegments, castBlendSmooth, weldProfile, protectSeam: castBlendRadiusMeters > 1e-4f || seamSegmentsOut != null);

        string sliverNote = sliversCollapsed > 0 ? $" {sliversCollapsed} seam sliver{(sliversCollapsed == 1 ? "" : "s")} cleaned." : "";
        string castNote = castFaces > 0 ? $" {castFaces} cast-blend collar faces added." : "";
        var plan = merged with
        {
            DesignJson = joinedDesign.ToJsonString(Indented),
            OldFaces = oldFacesMap,
            Remove = finalRemove,
            Reparent = finalReparent,
            Live = liveOk,
            Focus = keepCutter ? addon : target,
            Summary = $"{baseSummary}{sliverNote}{castNote}",
        };
        return (plan, target, cache);
    }

    static void RestoreKeptCutters(JsonObject targetDoc, string originalJson, List<int> keptVuids)
    {
        var origDoc = Conversion.Parse(originalJson);
        var origObjects = Conversion.Objects(origDoc);
        var origBlocks = origDoc["blueprints"]!.AsArray();
        var origMeshes = origDoc["meshes"]!.AsArray();
        var dstObjects = targetDoc["objects"]!.AsArray();
        var dstBlocks = targetDoc["blueprints"]!.AsArray();
        var dstMeshes = targetDoc["meshes"]!.AsArray();
        var existingBlocks = dstBlocks.Select(x => Conversion.Id(x!, "id")).ToHashSet();
        var existingMeshes = dstMeshes.Select(x => x!["vuid"]!.GetValue<int>()).ToHashSet();

        foreach (int v in keptVuids)
        {
            if (!origObjects.TryGetValue(v, out var obj)) continue;
            dstObjects.Add(Clone(obj));
            if (obj["structureBlueprintVuid"] is JsonValue bv && bv.TryGetValue<int>(out int blockId))
            {
                if (existingBlocks.Add(blockId))
                {
                    var blk = Block(origBlocks, blockId);
                    dstBlocks.Add(Clone(blk));
                    if (blk["blueprint"]?["bodyMeshVuid"] is JsonValue mv && mv.TryGetValue<int>(out int meshId) && existingMeshes.Add(meshId))
                    {
                        var meshEntry = origMeshes.FirstOrDefault(m => m!["vuid"]?.GetValue<int>() == meshId);
                        if (meshEntry != null) dstMeshes.Add(Clone(meshEntry));
                    }
                }
            }
        }
    }

    /// Runs BooleanSeamMath.StitchSeamTJunctions on `meshData` before Weld and updates `targetFaceCount`
    /// if any Side-A face was retessellated into multiple 3-4 corner faces.
    static int StitchSeamTJunctionsOnMesh(JsonObject meshData, int targetFaceCount, int firstAddonVert)
    {
        var mesh = meshData["mesh"]!.AsObject();
        var rawVerts = mesh["vertices"]!.AsArray().Select(MeshCut.F).ToArray();
        int vertCount = rawVerts.Length / 3;
        if (firstAddonVert <= 0 || firstAddonVert >= vertCount) return targetFaceCount;

        var verts = new List<Vector3>(vertCount);
        for (int i = 0; i < vertCount; i++)
            verts.Add(new Vector3(rawVerts[3 * i], rawVerts[3 * i + 1], rawVerts[3 * i + 2]));

        var faceNodes = mesh["faces"]!.AsArray();
        var faces = new List<int[]>(faceNodes.Count);
        var faceOrigin = new List<int>(faceNodes.Count);
        for (int f = 0; f < faceNodes.Count; f++)
        {
            faces.Add(faceNodes[f]!["v"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray());
            faceOrigin.Add(f);
        }

        int splits = BooleanSeamMath.StitchSeamTJunctions(verts, faces, faceOrigin, targetFaceCount, firstAddonVert);
        if (splits == 0) return targetFaceCount;

        // Reorder faces so all Side A faces (orig < targetFaceCount) precede all Side B faces (orig >= targetFaceCount).
        var orderedFaces = new List<int[]>(faces.Count);
        var orderedOrigin = new List<int>(faces.Count);
        int newTargetFaceCount = 0;
        for (int i = 0; i < faces.Count; i++)
            if (faceOrigin[i] < targetFaceCount) { orderedFaces.Add(faces[i]); orderedOrigin.Add(faceOrigin[i]); newTargetFaceCount++; }
        for (int i = 0; i < faces.Count; i++)
            if (faceOrigin[i] >= targetFaceCount) { orderedFaces.Add(faces[i]); orderedOrigin.Add(faceOrigin[i]); }

        WriteBackSeamMesh(meshData, verts, orderedFaces, orderedOrigin);
        return newTargetFaceCount;
    }

    /// Auto-closes an open-bottom add-on for Boolean Union/Cut/Slice by chaining open boundary edges into closed loops,
    /// extruding a skirt of `skirtDepth` toward the nearest target surface, and capping the extended loops.
    static bool TryCloseOpenAddonForUnion(
        JsonObject b,
        Dictionary<int, JsonObject> objects,
        JsonArray blocks,
        int addon,
        int target,
        (Func<int, Matrix4x4> At, Func<int, Matrix4x4> ImageAt, Func<IEnumerable<int>, string> Differ) place,
        float skirtDepth = 0.015f)
    {
        var meshes = b["meshes"]!.AsArray();
        var addonMeshNode = MeshOf(meshes, Conversion.Id(Block(blocks, Conversion.Id(objects[addon], "structureBlueprintVuid"))["blueprint"]!, "bodyMeshVuid"))?["mesh"] as JsonObject;
        if (addonMeshNode == null) return false;

        var rawVerts = addonMeshNode["vertices"]!.AsArray().Select(MeshCut.F).ToArray();
        var verts = new List<Vector3>(rawVerts.Length / 3);
        for (int i = 0; i + 2 < rawVerts.Length; i += 3)
            verts.Add(new Vector3(rawVerts[i], rawVerts[i + 1], rawVerts[i + 2]));

        var faceNodes = addonMeshNode["faces"]!.AsArray();
        var faces = new List<int[]>(faceNodes.Count);
        var thicks = new List<float>(faceNodes.Count);
        foreach (var f in faceNodes)
        {
            faces.Add(f!["v"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray());
            var tArr = f["t"]?.AsArray().Select(MeshCut.F).ToArray() ?? System.Array.Empty<float>();
            thicks.Add(tArr.Length > 0 ? tArr.Average() : 5f);
        }

        if (OpenEdges(verts, faces) == 0) return false;

        // Compute nearest target surface point in addon local space (much more accurate than whole-hull centroid!).
        var addonAt = place.At(addon);
        if (!Matrix4x4.Invert(addonAt, out var intoAddon)) return false;
        var addonCenter = verts.Aggregate(Vector3.Zero, (s, v) => s + v) / Math.Max(1, verts.Count);
        var targetMeshNode = MeshOf(meshes, Conversion.Id(Block(blocks, Conversion.Id(objects[target], "structureBlueprintVuid"))["blueprint"]!, "bodyMeshVuid"))?["mesh"] as JsonObject;
        Vector3 targetRefLocal = Vector3.Zero;
        if (targetMeshNode != null)
        {
            var tRaw = targetMeshNode["vertices"]!.AsArray().Select(MeshCut.F).ToArray();
            var tAt = place.At(target);
            int cnt = tRaw.Length / 3;
            float bestDistSq = float.MaxValue;
            Vector3 sum = Vector3.Zero;
            for (int i = 0; i < cnt; i++)
            {
                var ptLocal = Vector3.Transform(Vector3.Transform(new Vector3(tRaw[3 * i], tRaw[3 * i + 1], tRaw[3 * i + 2]), tAt), intoAddon);
                sum += ptLocal;
                float d2 = Vector3.DistanceSquared(ptLocal, addonCenter);
                if (d2 < bestDistSq) { bestDistSq = d2; targetRefLocal = ptLocal; }
            }
            // Blend slightly toward centroid so a point right on the flush roof still directs into the target interior.
            if (cnt > 0 && bestDistSq < 1e-4f)
                targetRefLocal = sum / cnt;
        }

        if (!TryCloseOpenAddonGeometry(verts, faces, thicks, targetRefLocal, out int addedFaces, extrudeDist: skirtDepth))
            return false;
        if (OpenEdges(verts, faces) > 0) return false;

        // Write closed geometry onto an owned copy of the add-on mesh in `b` (working copy only).
        var addonGroup = Twin(objects, blocks, Conversion.WorldMatrices(objects), addon) is int at ? new[] { addon, at } : new[] { addon };
        var (_, ownedMeshData) = OwnMesh(b, objects, addonGroup, "closed for union");
        var ownedMesh = ownedMeshData["mesh"]!.AsObject();

        var edges = new List<(int A, int B)>();
        var seen = new HashSet<(int, int)>();
        foreach (var f in faces)
            for (int k = 0; k < f.Length; k++)
            {
                int a = f[k], c = f[(k + 1) % f.Length];
                var key = a < c ? (a, c) : (c, a);
                if (seen.Add(key)) edges.Add(key);
            }

        var oldFaceList = ownedMesh["faces"]!.AsArray().Select(f => Clone(f).AsObject()).ToList();
        var outFaces = new JsonArray();
        for (int i = 0; i < faces.Count; i++)
        {
            if (i < oldFaceList.Count)
            {
                outFaces.Add(oldFaceList[i]);
            }
            else
            {
                var poly = faces[i];
                float t = thicks[i];
                outFaces.Add(new JsonObject
                {
                    ["v"] = new JsonArray(poly.Select(v => (JsonNode?)v).ToArray()),
                    ["t"] = new JsonArray(poly.Select(_ => (JsonNode?)t).ToArray()),
                    ["tm"] = poly.Length == 4 ? 0x01010101 : 0x010101,
                    ["te"] = 0,
                });
            }
        }

        ownedMesh["vertices"] = new JsonArray(verts.SelectMany(v => new[] { v.X, v.Y, v.Z }).Select(x => (JsonNode?)x).ToArray());
        ownedMesh["edges"] = new JsonArray(edges.SelectMany(e => new[] { e.A, e.B }).Select(x => (JsonNode?)x).ToArray());
        ownedMesh["edgeFlags"] = new JsonArray(edges.Select(_ => (JsonNode?)0).ToArray());
        ownedMesh["faces"] = outFaces;
        return addedFaces > 0;
    }

    /// Returns a cloned meshes array where any open boundary loops on `joined` targets (such as turret ring
    /// or mantlet cutouts) are ephemerally capped with centroid fan triangles so `CutterShapes` receives a
    /// watertight volume to trim the add-on's interior. Never modifies `b0` or the final target mesh!
    static JsonArray BuildClosedTargetCutterMeshes(JsonObject b0, Dictionary<int, JsonObject> objects0, JsonArray blocks0, List<int> joined)
    {
        var origMeshes = b0["meshes"]!.AsArray();
        var targetMeshIds = joined
            .Select(v => Conversion.Id(Block(blocks0, Conversion.Id(objects0[v], "structureBlueprintVuid"))["blueprint"]!, "bodyMeshVuid"))
            .Distinct()
            .ToHashSet();

        bool anyOpen = false;
        foreach (int meshId in targetMeshIds)
        {
            var mNode = MeshOf(origMeshes, meshId)?["mesh"] as JsonObject;
            if (mNode == null) continue;
            var rawV = mNode["vertices"]!.AsArray().Select(MeshCut.F).ToArray();
            var verts = Enumerable.Range(0, rawV.Length / 3).Select(i => new Vector3(rawV[3 * i], rawV[3 * i + 1], rawV[3 * i + 2])).ToList();
            var faces = mNode["faces"]!.AsArray().Select(f => f!["v"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray()).ToList();
            if (OpenEdges(verts, faces) > 0) { anyOpen = true; break; }
        }
        if (!anyOpen) return origMeshes;

        var clonedMeshes = Clone(origMeshes).AsArray();
        foreach (int meshId in targetMeshIds)
        {
            var mNode = MeshOf(clonedMeshes, meshId)?["mesh"] as JsonObject;
            if (mNode == null) continue;
            var rawV = mNode["vertices"]!.AsArray().Select(MeshCut.F).ToArray();
            var verts = new List<Vector3>(rawV.Length / 3);
            for (int i = 0; i + 2 < rawV.Length; i += 3)
                verts.Add(new Vector3(rawV[i], rawV[i + 1], rawV[i + 2]));

            var faceNodes = mNode["faces"]!.AsArray();
            var faces = new List<int[]>(faceNodes.Count);
            var thicks = new List<float>(faceNodes.Count);
            foreach (var f in faceNodes)
            {
                faces.Add(f!["v"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray());
                var tArr = f["t"]?.AsArray().Select(MeshCut.F).ToArray() ?? System.Array.Empty<float>();
                thicks.Add(tArr.Length > 0 ? tArr.Average() : 5f);
            }

            if (OpenEdges(verts, faces) == 0) continue;
            if (!TryCloseOpenAddonGeometry(verts, faces, thicks, Vector3.Zero, out int added, extrudeDist: 0f) || added == 0)
                continue;

            int oldFaceCount = faceNodes.Count;
            var outFaces = new JsonArray();
            for (int i = 0; i < faces.Count; i++)
            {
                if (i < oldFaceCount)
                    outFaces.Add(Clone(faceNodes[i]));
                else
                {
                    var poly = faces[i];
                    float t = thicks[i];
                    outFaces.Add(new JsonObject
                    {
                        ["v"] = new JsonArray(poly.Select(v => (JsonNode?)v).ToArray()),
                        ["t"] = new JsonArray(poly.Select(_ => (JsonNode?)t).ToArray()),
                        ["tm"] = poly.Length == 4 ? 0x01010101 : 0x010101,
                        ["te"] = 0,
                    });
                }
            }
            mNode["vertices"] = new JsonArray(verts.SelectMany(v => new[] { v.X, v.Y, v.Z }).Select(x => (JsonNode?)x).ToArray());
            mNode["faces"] = outFaces;
        }
        return clonedMeshes;
    }

    static bool TryCloseOpenAddonGeometry(List<Vector3> verts, List<int[]> faces, List<float> faceThicks, Vector3 targetCenter, out int addedFaces, float extrudeDist = 0.015f)
    {
        addedFaces = 0;
        var directed = new Dictionary<(int A, int B), float>(); // (a, b) -> adjacent face thickness
        for (int f = 0; f < faces.Count; f++)
        {
            var poly = faces[f];
            float t = faceThicks[f];
            for (int k = 0; k < poly.Length; k++)
            {
                int a = poly[k], b = poly[(k + 1) % poly.Length];
                if (a != b) directed[(a, b)] = t;
            }
        }

        // Open boundary edges in closing direction (b -> a, opposite to existing face's a -> b).
        var outgoing = new Dictionary<int, List<(int Next, float Thick)>>();
        int openEdgeCount = 0;
        foreach (var ((a, b), thick) in directed)
        {
            if (directed.ContainsKey((b, a))) continue;
            if (!outgoing.TryGetValue(b, out var list)) outgoing[b] = list = new();
            list.Add((a, thick));
            openEdgeCount++;
        }
        if (openEdgeCount == 0) return false;

        // Chain into closed boundary loops (handles multiple loops and touching/pinched loop corners).
        var loops = new List<List<(int Vert, float Thick)>>();
        var usedEdges = new HashSet<(int, int)>();
        foreach (var (start, list) in outgoing)
        {
            foreach (var firstStep in list)
            {
                if (!usedEdges.Add((start, firstStep.Next))) continue;
                var loop = new List<(int Vert, float Thick)> { (start, firstStep.Thick) };
                int cur = firstStep.Next;
                int guard = openEdgeCount + 1;
                while (cur != start && guard-- > 0)
                {
                    if (!outgoing.TryGetValue(cur, out var nextList)) return false;
                    int pickedIdx = -1;
                    for (int i = 0; i < nextList.Count; i++)
                    {
                        if (!usedEdges.Contains((cur, nextList[i].Next))) { pickedIdx = i; break; }
                    }
                    if (pickedIdx < 0) return false;
                    var step = nextList[pickedIdx];
                    usedEdges.Add((cur, step.Next));
                    loop.Add((cur, step.Thick));
                    cur = step.Next;
                }
                if (cur != start || loop.Count < 3) return false;
                loops.Add(loop);
            }
        }

        foreach (var loop in loops)
        {
            var center = Vector3.Zero;
            var newell = Vector3.Zero;
            for (int i = 0; i < loop.Count; i++)
            {
                var p0 = verts[loop[i].Vert];
                var p1 = verts[loop[(i + 1) % loop.Count].Vert];
                center += p0;
                newell.X += (p0.Y - p1.Y) * (p0.Z + p1.Z);
                newell.Y += (p0.Z - p1.Z) * (p0.X + p1.X);
                newell.Z += (p0.X - p1.X) * (p0.Y + p1.Y);
            }
            center /= loop.Count;

            if (extrudeDist > 1e-6f)
            {
                var toTarget = targetCenter - center;
                Vector3 dir;
                if (newell.LengthSquared() > 1e-10f)
                {
                    dir = Vector3.Normalize(newell);
                    if (toTarget.LengthSquared() > 1e-8f && Vector3.Dot(dir, toTarget) < 0f)
                        dir = -dir;
                }
                else if (toTarget.LengthSquared() > 1e-8f)
                {
                    dir = Vector3.Normalize(toTarget);
                }
                else
                {
                    dir = -Vector3.UnitY;
                }

                // Extend the open boundary vertices by extrudeDist along `dir` so the add-on's side walls
                // cleanly cross the target's surface, then cap with fan triangles.
                center = Vector3.Zero;
                for (int i = 0; i < loop.Count; i++)
                {
                    int vIdx = loop[i].Vert;
                    verts[vIdx] += dir * extrudeDist;
                    center += verts[vIdx];
                }
                center /= loop.Count;
            }

            int capCenterIdx = verts.Count;
            verts.Add(center);

            for (int i = 0; i < loop.Count; i++)
            {
                int ni = (i + 1) % loop.Count;
                int u = loop[i].Vert, w = loop[ni].Vert;
                float t = loop[i].Thick;

                if (!MeshPlans.ZeroNormal(verts[u], verts[w], verts[capCenterIdx]))
                {
                    faces.Add(new[] { u, w, capCenterIdx });
                    faceThicks.Add(t);
                    addedFaces++;
                }
            }
        }
        return addedFaces > 0;
    }

    /// Identifies the welded union seam edges, optionally runs manifold-safe micro-sliver collapse via
    /// BooleanSeamMath.CollapseSeamSlivers, optionally runs adaptive CastBlendSeam, and records the
    /// resulting seam segments in local space.
    static (int Collapsed, int CastFaces) ProcessUnionSeam(JsonObject meshData, int targetFaceCount, HashSet<int> weldedVerts,
                                bool cleanSlivers, List<(Vector3 A, Vector3 B)>? seamSegmentsOut,
                                float castBlendRadiusMeters = 0f, int castBlendSegments = 2, float castBlendSmooth = 0.5f,
                                BooleanSeamMath.CastWeldProfile weldProfile = BooleanSeamMath.CastWeldProfile.CastFillet,
                                bool protectSeam = false)
    {
        var mesh = meshData["mesh"]!.AsObject();
        var rawVerts = mesh["vertices"]!.AsArray().Select(MeshCut.F).ToArray();
        int vertCount = rawVerts.Length / 3;
        var verts = new List<Vector3>(vertCount);
        for (int i = 0; i < vertCount; i++)
            verts.Add(new Vector3(rawVerts[3 * i], rawVerts[3 * i + 1], rawVerts[3 * i + 2]));

        var faceNodes = mesh["faces"]!.AsArray();
        var faces = new List<int[]>(faceNodes.Count);
        var faceOrigin = new List<int>(faceNodes.Count);
        for (int f = 0; f < faceNodes.Count; f++)
        {
            faces.Add(faceNodes[f]!["v"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray());
            faceOrigin.Add(f);
        }

        // Collect seam edges: ANY edge shared between a target face (< targetFaceCount) and an add-on face
        // (>= targetFaceCount) is a union seam edge — including edges touching T-junction vertices stitched by
        // StitchSeamTJunctions (which share vertex indices before Weld and wouldn't appear in weldedVerts!).
        static (int, int) EdgeKey(int a, int b) => a < b ? (a, b) : (b, a);
        var edgeSides = new Dictionary<(int, int), int>(); // bit 1 = target face, bit 2 = addon face
        for (int f = 0; f < faces.Count; f++)
        {
            int bit = f < targetFaceCount ? 1 : 2;
            var poly = faces[f];
            for (int k = 0; k < poly.Length; k++)
            {
                int a = poly[k], b = poly[(k + 1) % poly.Length];
                if (a == b) continue;
                var key = EdgeKey(a, b);
                edgeSides[key] = edgeSides.GetValueOrDefault(key) | bit;
            }
        }
        var seamEdges = new HashSet<(int, int)>();
        foreach (var (key, mask) in edgeSides)
            if (mask == 3) seamEdges.Add(key);
        if (seamEdges.Count == 0 && weldedVerts.Count > 0)
            foreach (var key in edgeSides.Keys)
                if (weldedVerts.Contains(key.Item1) && weldedVerts.Contains(key.Item2)) seamEdges.Add(key);

        int collapsed = 0;
        if (cleanSlivers && seamEdges.Count > 0)
            collapsed = BooleanSeamMath.CollapseSeamSlivers(verts, faces, seamEdges, 0.003f, faceOrigin);

        int castFaces = 0;
        int collarStartIdx = faces.Count;
        List<float>? collarWeights = null;
        float thickA = 5f, thickB = 5f;
        if (castBlendRadiusMeters > 1e-4f && seamEdges.Count > 0)
        {
            // Compute average thickness of Side A and Side B seam-adjacent faces for smooth collar interpolation.
            double sumA = 0, sumB = 0;
            int cntA = 0, cntB = 0;
            for (int f = 0; f < faces.Count; f++)
            {
                var poly = faces[f];
                bool touchesSeam = false;
                for (int k = 0; k < poly.Length; k++)
                    if (seamEdges.Contains(EdgeKey(poly[k], poly[(k + 1) % poly.Length]))) { touchesSeam = true; break; }
                if (!touchesSeam) continue;
                var tArr = faceNodes[faceOrigin[f]]?["t"]?.AsArray().Select(MeshCut.F).ToArray() ?? System.Array.Empty<float>();
                float avgT = tArr.Length > 0 ? tArr.Average() : 5f;
                if (faceOrigin[f] < targetFaceCount) { sumA += avgT; cntA++; }
                else { sumB += avgT; cntB++; }
            }
            if (cntA > 0) thickA = (float)(sumA / cntA);
            if (cntB > 0) thickB = (float)(sumB / cntB);
            else thickB = thickA;

            collarWeights = new List<float>();
            castFaces = BooleanSeamMath.CastBlendSeam(verts, faces, faceOrigin, targetFaceCount, seamEdges,
                castBlendRadiusMeters, castBlendSegments, castBlendSmooth, weldProfile, collarWeights);
            if (castFaces > 0)
            {
                float curSmooth = MeshCut.F(meshData["smoothAngle"]);
                meshData["smoothAngle"] = MathF.Max(curSmooth, 60f);
            }
        }

        if (collapsed > 0 || castFaces > 0)
            WriteBackSeamMesh(meshData, verts, faces, faceOrigin, collarStartIdx, collarWeights, thickA, thickB);

        if (seamSegmentsOut != null)
        {
            seamSegmentsOut.Clear();
            foreach (var (a, b) in seamEdges)
                if ((uint)a < (uint)verts.Count && (uint)b < (uint)verts.Count && a != b)
                    seamSegmentsOut.Add((verts[a], verts[b]));
        }

        // Run universal BooleanMeshCleaner scoped to seam/collar vertices while protecting seam edges when CastWeld or SelectSeam is active.
        var activeSeamVerts = new HashSet<int>(weldedVerts);
        foreach (var (a, b) in seamEdges) { activeSeamVerts.Add(a); activeSeamVerts.Add(b); }
        if (castFaces > 0)
        {
            for (int f = collarStartIdx; f < faces.Count; f++)
                foreach (int v in faces[f]) activeSeamVerts.Add(v);
        }
        if (activeSeamVerts.Count > 0)
        {
            var cleanStats = BooleanMeshCleaner.SanitizeMeshJson(
                meshData,
                activeVertices: activeSeamVerts,
                collapseShortSlivers: cleanSlivers,
                protectedEdges: (protectSeam || castBlendRadiusMeters > 1e-4f) ? seamEdges : null);
            collapsed += cleanStats.SliversCollapsed + cleanStats.RibbonsZipped + cleanStats.DegenerateFacesRemoved;
        }
        return (collapsed, castFaces);
    }

    static void WriteBackSeamMesh(JsonObject meshData, List<Vector3> verts, List<int[]> faces, List<int> faceOrigin,
                                  int collarStartIdx = int.MaxValue, List<float>? collarTWeights = null,
                                  float thickA = 5f, float thickB = 5f)
    {
        var mesh = meshData["mesh"]!.AsObject();
        var oldFaces = mesh["faces"]!.AsArray().Select(f => Clone(f).AsObject()).ToList();

        // Rebuild edges from surviving faces.
        var edges = new List<(int A, int B)>();
        var edgeSeen = new HashSet<(int, int)>();
        foreach (var poly in faces)
            for (int k = 0; k < poly.Length; k++)
            {
                var key = poly[k] < poly[(k + 1) % poly.Length]
                    ? (poly[k], poly[(k + 1) % poly.Length])
                    : (poly[(k + 1) % poly.Length], poly[k]);
                if (edgeSeen.Add(key)) edges.Add(key);
            }

        var outFaces = new JsonArray();
        var oldToNewFace = new Dictionary<int, int>(faces.Count);
        for (int i = 0; i < faces.Count; i++)
        {
            int origIdx = faceOrigin[i];
            if (i < collarStartIdx) oldToNewFace[origIdx] = i;
            var poly = faces[i];
            var node = Clone(oldFaces[origIdx]).AsObject();
            var oldT = node["t"]?.AsArray().Select(MeshCut.F).ToArray() ?? System.Array.Empty<float>();
            float fallbackT = oldT.Length > 0 ? oldT.Average() : 5f;
            node["v"] = new JsonArray(poly.Select(v => (JsonNode?)v).ToArray());

            if (i >= collarStartIdx && collarTWeights != null && (i - collarStartIdx) < collarTWeights.Count)
            {
                float w = Math.Clamp(collarTWeights[i - collarStartIdx], 0f, 1f);
                float blendedT = MathF.Round(thickA * (1f - w) + thickB * w, 1);
                node["t"] = new JsonArray(Enumerable.Range(0, poly.Length).Select(_ => (JsonNode?)blendedT).ToArray());
            }
            else
            {
                node["t"] = new JsonArray(Enumerable.Range(0, poly.Length).Select(k => (JsonNode?)(k < oldT.Length ? oldT[k] : fallbackT)).ToArray());
            }
            // Clear manual thicken edge indices since edges were rebuilt; convert Manual (4) corner modes to Auto (1).
            if (node["tm"] != null)
            {
                ulong tm = (ulong)MeshCut.L(node["tm"]), outTm = 0;
                for (int k = 0; k < Math.Min(poly.Length, 4); k++)
                {
                    ulong m = (tm >> (8 * k)) & 0xFF;
                    if (m == 4 || m == 0) m = 1;
                    outTm |= m << (8 * k);
                }
                node["tm"] = (int)outTm;
            }
            if (node["te"] != null) node["te"] = 0;
            outFaces.Add(node);
        }

        mesh["vertices"] = new JsonArray(verts.SelectMany(v => new[] { v.X, v.Y, v.Z }).Select(x => (JsonNode?)x).ToArray());
        mesh["edges"] = new JsonArray(edges.SelectMany(e => new[] { e.A, e.B }).Select(x => (JsonNode?)x).ToArray());
        mesh["edgeFlags"] = new JsonArray(edges.Select(_ => (JsonNode?)0).ToArray());
        mesh["faces"] = outFaces;

        // Remap rivets to surviving faces and drop any on collapsed sliver triangles.
        if (meshData["rivets"]?["nodes"] is JsonArray nodes)
        {
            var keptNodes = new List<int>();
            for (int i = 0; i < nodes.Count; i++)
                if (nodes[i]?["face"]?.GetValue<int>() is int fi && oldToNewFace.ContainsKey(fi))
                    keptNodes.Add(i);
            var nodeMap = keptNodes.Select((oldN, newN) => (oldN, newN)).ToDictionary(x => x.oldN, x => x.newN);
            meshData["rivets"]!["nodes"] = new JsonArray(keptNodes.Select(i =>
            {
                var n = Clone(nodes[i]).AsObject();
                n["face"] = oldToNewFace[n["face"]!.GetValue<int>()];
                foreach (var link in new[] { "next", "prev" })
                    if (n[link]?.GetValue<int>() is int to && to >= 0) n[link] = nodeMap.TryGetValue(to, out int ni) ? ni : -1;
                return (JsonNode?)n;
            }).ToArray());
        }
    }

    /// Slice (Blender's Bool Tool Slice): the shape `target` is split along add-on `addon`'s surface into two parts. The
    /// target keeps what's outside the add-on, closed by the add-on's surface (a recess cut), and a new add-on in the same
    /// place gets what's inside (the overlap). A mirrored target gives a mirrored piece. The add-on is removed with
    /// `removeCutter`.
    public static EditPlan PlanSlice(string json, int addon, IEnumerable<int> selected, bool removeCutter, Fill.Mode fill = Fill.Mode.Fewest, LiveShapes? live = null)
        => PlanSliceInternal(json, addon, selected, removeCutter, fill, live,
                             clearanceMeters: 0f, autoCloseCutter: false, capOpenTargetForWinding: false, allowMultiSelectFallback: false).Plan;

    static (EditPlan Plan, SliceInPlaceInfo Info) PlanSliceInternal(
        string json, int addon, IEnumerable<int> selected, bool removeCutter, Fill.Mode fill, LiveShapes? live,
        float clearanceMeters, bool autoCloseCutter, bool capOpenTargetForWinding, bool allowMultiSelectFallback,
        bool cleanSlivers = true)
    {
        var b = Conversion.Parse(json);
        var objects = Conversion.Objects(b);
        int target = OneTarget(objects, addon, selected, allowMultiSelectFallback);
        var shape = objects[target];
        if (shape.ContainsKey("mantlet")) throw new Exception("A mantlet can't be sliced; slice an add-on, hull or turret.");
        var blocks = b["blueprints"]!.AsArray();
        var meshes = b["meshes"]!.AsArray();
        var before = Conversion.WorldMatrices(objects);
        var owners = Twin(objects, blocks, before, target) is int tt ? new[] { target, tt } : new[] { target };
        if (owners.Contains(addon)) throw new Exception("An add-on can't slice its own mirror twin.");
        var cutterOwners = Twin(objects, blocks, before, addon) is int ct && Conversion.GuidOf(objects[ct]) == Conversion.AddonGuid
            ? new[] { addon, ct } : new[] { addon };
        // The new piece starts as a copy of the whole shape in the same place; the overlap cut below leaves its inside.
        var settings = Block(blocks, Conversion.Id(shape, "structureBlueprintVuid"))["blueprint"]!;
        int sourceMesh = Conversion.Id(settings, "bodyMeshVuid");
        var copy = Clone(meshes.FirstOrDefault(m => m!["vuid"]?.GetValue<int>() == sourceMesh) ?? throw new Exception("The shape to slice has no hand-made shape.")).AsObject();
        int copyId = NextId(meshes, "vuid");
        copy["vuid"] = copyId;
        meshes.Add(copy);
        var pieces = NewAddons(b, objects, owners, copyId, settings["armourVolume"]?.GetValue<double>() ?? 0);
        // The piece shows exactly where the shape does (same place and marks): it's cut where the game shows the shape.
        var place = Placement(objects, before, live);
        var parts = new Dictionary<int, Matrix4x4>(live?.Parts ?? new Dictionary<int, Matrix4x4>());
        var images = new Dictionary<int, Matrix4x4>(live?.Images ?? new Dictionary<int, Matrix4x4>());
        foreach (var (owner, piece) in owners.Zip(pieces))
        {
            parts[piece] = place.At(owner);
            if (Imaged(objects, owner)) images[piece] = place.ImageAt(owner);
        }
        var outside = PlanCut(b.ToJsonString(Indented), addon, new[] { target }, removeCutter: false, pocket: true, fill, live,
            keepInside: false, clearanceMeters: clearanceMeters, autoCloseCutter: autoCloseCutter, capOpenTargetForWinding: capOpenTargetForWinding, cleanSlivers: cleanSlivers);
        var inside = PlanCut(outside.DesignJson, addon, new[] { pieces[0] }, removeCutter, pocket: false, fill, new LiveShapes(parts, images),
            keepInside: true, clearanceMeters: clearanceMeters, autoCloseCutter: autoCloseCutter, capOpenTargetForWinding: capOpenTargetForWinding, cleanSlivers: cleanSlivers);
        int outsideMeshId = outside.MeshIds.GetValueOrDefault(target, sourceMesh);
        int insideMeshId = inside.MeshIds.GetValueOrDefault(pieces[0], copyId);
        var sliceInfo = new SliceInPlaceInfo(target, addon, outsideMeshId, insideMeshId, owners, cutterOwners, removeCutter);
        var plan = inside with
        {
            MeshIds = new(), OldFaces = new(), Live = false, Focus = pieces[0],
            Summary = $"Sliced part {string.Join(" and its twin ", owners)} in two: outside stays ({outside.Summary.TrimEnd('.')}), inside is new add-on {string.Join(" and its twin ", pieces)} ({inside.Summary})",
        };
        return (plan, sliceInfo);
    }

    /// Where shapes show: as the running game reports (when it did), else by the design's maths (a flipped part mirrored
    /// along its own x; an image reflected as MirrorImage says). The third function names parts where the two disagree,
    /// for the log.
    static (Func<int, Matrix4x4> At, Func<int, Matrix4x4> ImageAt, Func<IEnumerable<int>, string> Differ) Placement(
        Dictionary<int, JsonObject> objects, Dictionary<int, Matrix4x4> world, LiveShapes? live)
    {
        Matrix4x4 Model(int v) => Shape(objects[v], world[v]);
        Matrix4x4 At(int v) => live != null && live.Parts.TryGetValue(v, out var m) ? m : Model(v);
        Matrix4x4 ImageAt(int v) => live != null && live.Images.TryGetValue(v, out var m) ? m : MirrorImage(objects, world, v, At(v));
        // How far apart the two put the corners of a 1 m cube at the shape's origin.
        float Gap(Matrix4x4 a, Matrix4x4 c) => Enumerable.Range(0, 8).Select(i => new Vector3(i & 1, (i >> 1) & 1, (i >> 2) & 1))
            .Max(p => Vector3.Distance(Vector3.Transform(p, a), Vector3.Transform(p, c)));
        string Differ(IEnumerable<int> parts)
        {
            if (live == null) return "";
            var off = parts.Distinct().Where(live.Parts.ContainsKey).Select(v => (v, d: Gap(Model(v), live.Parts[v]))).Where(x => x.d > 0.001f).ToList();
            return off.Count == 0 ? " [placement: game and design maths agree]"
                : " [placement from the game; the design maths had " + string.Join(", ", off.Select(x => $"part {x.v} (flags {objects[x.v]["flags"]}) off by {x.d * 1000:0} mm")) + "]";
        }
        return (At, ImageAt, Differ);
    }

    /// Separate, as Blender's P: the faces of `part` matching `selected` (each face's corners in the shape's own
    /// coordinates, as the editor has them) move into a new add-on at the same place. The new add-on hangs where the part
    /// does (same parent, place and flip; on a hull, attached to it), so it shows exactly where the faces were. A mirror
    /// twin sharing the shape gives up the same faces to a new twin; a part the game shows twice makes one shown twice.
    public static (string Json, List<(int Source, int Added)> Parts, string Log) Separate(string json, int part, IReadOnlyList<Vector3[]> selected)
    {
        var b = Conversion.Parse(json);
        var objects = Conversion.Objects(b);
        if (!objects.TryGetValue(part, out var source) || source["structureBlueprintVuid"] == null) throw new Exception("That part has no hand-made shape; refresh your selection.");
        var blocks = b["blueprints"]!.AsArray();
        var meshes = b["meshes"]!.AsArray();
        var owners = Twin(objects, blocks, Conversion.WorldMatrices(objects), part) is int twin ? new[] { part, twin } : new[] { part };
        var (structures, meshData) = OwnMesh(b, objects, owners, "separated");
        var mesh = meshData["mesh"]!.AsObject();
        var raw = mesh["vertices"]!.AsArray().Select(x => MeshCut.F(x)).ToArray();
        var pos = Enumerable.Range(0, raw.Length / 3).Select(i => new Vector3(raw[3 * i], raw[3 * i + 1], raw[3 * i + 2])).ToList();
        var faces = mesh["faces"]!.AsArray().Select(f => f!["v"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray()).ToList();

        var moved = Matching(pos, faces, selected, out int missing);
        if (moved.Count == 0) throw new Exception("The selected faces weren't found in the saved shape; click the part again and retry.");
        if (moved.Count == faces.Count) throw new Exception("Every face is selected: leave at least one on the part (to copy the whole part, use Alt).");

        var tList = mesh["faces"]!.AsArray().Select(f => f!["t"]!.AsArray().Select(x => MeshCut.F(x)).ToArray()).ToList();
        double armour = moved.Sum(f => Area(pos, faces[f]) * tList[f].Average() / 1000.0);
        foreach (var s in structures) s["armourVolume"] = Math.Max(0, (s["armourVolume"]?.GetValue<double>() ?? 0) - armour);
        var entry = meshes.First(m => m!["vuid"]!.GetValue<int>() == Conversion.Id(structures[0], "bodyMeshVuid"))!;
        var newMesh = Clone(entry).AsObject();
        newMesh["vuid"] = NextId(meshes, "vuid");
        newMesh["meshData"] = Subset(meshData, moved.Contains, false);
        var rest = Subset(meshData, f => !moved.Contains(f), true);
        meshData["mesh"] = Clone(rest["mesh"]);
        if (rest["rivets"] is JsonNode rivets) meshData["rivets"] = Clone(rivets);
        meshes.Add(newMesh);
        var made = NewAddons(b, objects, owners, newMesh["vuid"]!.GetValue<int>(), armour);
        return (b.ToJsonString(Indented), owners.Zip(made).ToList(), $"part {string.Join(" and its twin ", owners)}: {moved.Count} of {faces.Count} faces into new add-on {string.Join(" and its twin ", made)}"
                                                    + (missing > 0 ? $" ({missing} selected faces not found)" : ""));
    }

    /// New add-ons where `owners` are (a part, or its mirror twin pair), with the shape of mesh `meshVuid` and armour volume
    /// `armour`: each hangs where its owner does (same parent, place and flip; on a hull, attached to it), with a copy of
    /// its owner's settings. Twins give twins, and a part the game shows twice gives one shown twice.
    static List<int> NewAddons(JsonObject b, Dictionary<int, JsonObject> objects, int[] owners, int meshVuid, double armour)
    {
        var blocks = b["blueprints"]!.AsArray();
        int next = NextPartId(objects);
        var made = new List<int>();
        var list = b["objects"]!.AsArray();
        var newBlocks = new Dictionary<int, int>(); // the part's settings block -> the new add-on's (twins sharing one share the copy)
        foreach (int owner in owners)
        {
            var o = objects[owner];
            int sourceBlock = Conversion.Id(o, "structureBlueprintVuid");
            if (!newBlocks.ContainsKey(sourceBlock))
            {
                var block = Clone(Block(blocks, sourceBlock)).AsObject();
                block["id"] = newBlocks[sourceBlock] = NextId(blocks, "id");
                var settings = block["blueprint"]!.AsObject();
                settings["bodyMeshVuid"] = meshVuid;
                settings["armourVolume"] = armour;
                if (Conversion.GuidOf(o) != Conversion.AddonGuid) { settings["partRepositioning"] = true; settings["collisionEnabled"] = false; } // an add-on's usual settings
                blocks.Add(block);
            }
            int flags = o["flags"]?.GetValue<int>() ?? 0;
            JsonObject transform;
            int parent = Conversion.Id(o, "pvuid");
            if (parent >= 0) transform = Clone(o["transform"]).AsObject();
            else
            {
                // The hull: nothing to hang beside, so the add-on goes on it, at its place.
                if ((flags & 1) != 0) throw new Exception("This hull is flipped; separate from an add-on instead.");
                parent = owner;
                transform = new JsonObject { ["mirrorVuid"] = -1, ["pos"] = Array(0, 0, 0), ["rot"] = Array(0, 0, 0, 0), ["scale"] = Array(1, 1, 1) };
            }
            if (owners.Length == 1 && !Imaged(objects, owner)) flags &= ~4; // mirrored only if it has a twin or an image
            transform["mirrorVuid"] = -1;
            var added = new JsonObject
            {
                ["guid"] = Conversion.AddonGuid, ["vuid"] = next++, ["pvuid"] = parent, ["flags"] = flags, ["plateStructure"] = next++,
                ["transform"] = transform, ["structureBlueprintVuid"] = newBlocks[sourceBlock],
            };
            list.Add(added);
            made.Add(added["vuid"]!.GetValue<int>());
        }
        if (made.Count == 2)
        {
            var pair = Conversion.Objects(b);
            pair[made[0]]["transform"]!["mirrorVuid"] = made[1];
            pair[made[1]]["transform"]!["mirrorVuid"] = made[0];
        }
        BlueprintClipboard.CopyPaintOwners(blocks, owners.Zip(made));
        return made;
    }

    /// The saved shape's faces matching the editor's (each by its corners, to 0.1 mm), looked up in 1 cm slices along x;
    /// `missing` counts editor faces with no match.
    static HashSet<int> Matching(IReadOnlyList<Vector3> pos, IReadOnlyList<int[]> faces, IReadOnlyList<Vector3[]> selected, out int missing)
    {
        Vector3 Middle(IEnumerable<Vector3> ps) => ps.Aggregate(Vector3.Zero, (s, p) => s + p) / ps.Count();
        var slices = Enumerable.Range(0, faces.Count).ToLookup(f => (int)MathF.Floor(Middle(faces[f].Select(i => pos[i])).X * 100));
        var found = new HashSet<int>();
        missing = 0;
        foreach (var corners in selected)
        {
            int slice = (int)MathF.Floor(Middle(corners).X * 100), before = found.Count;
            foreach (int f in Enumerable.Range(slice - 1, 3).SelectMany(s => slices[s]))
                if (faces[f].Length == corners.Length && corners.All(p => faces[f].Any(i => Vector3.DistanceSquared(p, pos[i]) < 1e-8f))) found.Add(f);
            if (found.Count == before) missing++;
        }
        return found;
    }

    /// Separate picked pieces: each piece of `part`'s shape that nothing joins to the rest (no point in common, points at
    /// the same place counting as one) with a face in `picked` becomes its own add-on in the same place, so one click on
    /// any face of a piece takes the whole piece. With every piece picked, the biggest stays on the part. One group of
    /// (part, new add-on) per piece: two with a mirror twin.
    public static (string Json, List<List<(int Source, int Added)>> Groups, string Log) SeparatePieces(string json, int part, IReadOnlyList<Vector3[]> picked)
    {
        var b = Conversion.Parse(json);
        var objects = Conversion.Objects(b);
        if (!objects.TryGetValue(part, out var source) || source["structureBlueprintVuid"] == null) throw new Exception("That part has no hand-made shape; refresh your selection.");
        var mesh = MeshOf(b["meshes"]!.AsArray(), Conversion.Id(Block(b["blueprints"]!.AsArray(), Conversion.Id(source, "structureBlueprintVuid"))["blueprint"]!, "bodyMeshVuid"))?["mesh"]
                   ?? throw new Exception("Only hand-made (freeform) shapes can be separated.");
        var raw = mesh["vertices"]!.AsArray().Select(x => MeshCut.F(x)).ToArray();
        var pos = Enumerable.Range(0, raw.Length / 3).Select(i => new Vector3(raw[3 * i], raw[3 * i + 1], raw[3 * i + 2])).ToList();
        var faces = mesh["faces"]!.AsArray().Select(f => f!["v"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray()).ToList();
        var pieces = LooseParts(pos, faces);
        if (pieces.Count < 2) throw new Exception("This shape is all one piece: nothing loose to separate (to split it, select its faces and use Separate selected).");
        var hit = Matching(pos, faces, picked, out _);
        var chosen = pieces.Where(p => p.Any(hit.Contains)).ToList();
        if (chosen.Count == 0) throw new Exception("Click a face on each piece to separate first.");
        if (chosen.Count == pieces.Count) chosen.Remove(chosen.MaxBy(p => p.Count)!); // every piece picked: the biggest stays
        var groups = new List<List<(int Source, int Added)>>();
        foreach (var piece in chosen)
        {
            var (next, parts, _) = Separate(json, part, piece.Select(f => faces[f].Select(i => pos[i]).ToArray()).ToList());
            json = next;
            groups.Add(parts);
        }
        return (json, groups, $"part {part}: {pieces.Count} loose pieces ({string.Join(", ", pieces.Select(p => p.Count))} faces), {chosen.Count} picked, " +
                              $"new add-ons {string.Join(", ", groups.Select(g => string.Join(" and ", g.Select(p => p.Added))))}");
    }

    /// The faces of a shape in pieces: faces sharing a point (or points at the same place, to 0.01 mm) are one piece.
    internal static List<List<int>> LooseParts(IReadOnlyList<Vector3> pos, IReadOnlyList<int[]> faces)
    {
        var parent = Enumerable.Range(0, faces.Count).ToArray();
        int Find(int x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
        var first = new Dictionary<(long, long, long), int>(); // a place -> the first face with a corner there
        for (int f = 0; f < faces.Count; f++)
            foreach (int v in faces[f])
            {
                var key = ((long)MathF.Round(pos[v].X * 1e5f), (long)MathF.Round(pos[v].Y * 1e5f), (long)MathF.Round(pos[v].Z * 1e5f));
                if (first.TryGetValue(key, out int g)) parent[Find(f)] = Find(g); else first[key] = f;
            }
        return Enumerable.Range(0, faces.Count).GroupBy(Find).Select(g => g.ToList()).ToList();
    }

    /// A copy of `meshData` with only the faces `keep` picks, and the points, lines, thickening and rivets they use (loose
    /// points and lines too, with `loose`). A corner thickening along a line that isn't kept goes back to Auto.
    static JsonObject Subset(JsonObject meshData, Func<int, bool> keep, bool loose)
    {
        var copy = Clone(meshData).AsObject();
        var mesh = copy["mesh"]!.AsObject();
        var raw = mesh["vertices"]!.AsArray().Select(x => MeshCut.F(x)).ToArray();
        var ends = mesh["edges"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray();
        var edgeFlags = mesh["edgeFlags"]!.AsArray();
        var faceNodes = mesh["faces"]!.AsArray();
        static (int, int) Key(int a, int b) => a < b ? (a, b) : (b, a);
        var kept = Enumerable.Range(0, faceNodes.Count).Where(keep).ToList();
        var corners = faceNodes.Select(f => f!["v"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray()).ToList();
        IEnumerable<(int, int)> Sides(int[] c) => c.Select((v, k) => Key(v, c[(k + 1) % c.Length]));
        var used = kept.SelectMany(f => Sides(corners[f])).ToHashSet();
        var anyFace = corners.SelectMany(Sides).ToHashSet();
        var points = kept.SelectMany(f => corners[f]).ToHashSet();
        var edgeMap = new Dictionary<int, int>();
        for (int e = 0; e < ends.Length / 2; e++)
        {
            var key = Key(ends[2 * e], ends[2 * e + 1]);
            if (!used.Contains(key) && !(loose && !anyFace.Contains(key))) continue;
            edgeMap[e] = edgeMap.Count;
            points.Add(key.Item1); points.Add(key.Item2);
        }
        if (loose) points.UnionWith(Enumerable.Range(0, raw.Length / 3).Except(corners.SelectMany(c => c)));
        var order = points.OrderBy(i => i).ToList();
        var renumber = order.Select((v, i) => (v, i)).ToDictionary(x => x.v, x => x.i);
        mesh["vertices"] = new JsonArray(order.SelectMany(i => new[] { raw[3 * i], raw[3 * i + 1], raw[3 * i + 2] }).Select(x => (JsonNode?)x).ToArray());
        var edgeOrder = edgeMap.OrderBy(kv => kv.Value).Select(kv => kv.Key).ToList();
        mesh["edges"] = new JsonArray(edgeOrder.SelectMany(e => new[] { renumber[ends[2 * e]], renumber[ends[2 * e + 1]] }).Select(x => (JsonNode?)x).ToArray());
        mesh["edgeFlags"] = new JsonArray(edgeOrder.Select(e => Clone(edgeFlags[e])).ToArray());

        var faceMap = new Dictionary<int, int>();
        var outFaces = new JsonArray();
        foreach (int f in kept)
        {
            var node = Clone(faceNodes[f]).AsObject();
            node["v"] = new JsonArray(corners[f].Select(v => (JsonNode?)renumber[v]).ToArray());
            // Thicken edge per corner (first four): 16 bits each, an index into the edges (0xFFFF = none), renumbered.
            if (node["te"] != null)
            {
                ulong te = (ulong)MeshCut.L(node["te"]), tm = (ulong)MeshCut.L(node["tm"]);
                for (int k = 0; k < Math.Min(corners[f].Length, 4); k++)
                {
                    ulong r = (te >> (16 * k)) & 0xFFFF;
                    if (r == 0xFFFF) continue;
                    ulong to = edgeMap.TryGetValue((int)r, out int n) ? (ulong)n : 0xFFFF;
                    te = te & ~(0xFFFFUL << (16 * k)) | to << (16 * k);
                    if (to == 0xFFFF && ((tm >> (8 * k)) & 0xFF) == 4) tm = tm & ~(0xFFUL << (8 * k)) | 1UL << (8 * k); // Manual -> Auto
                }
                node["te"] = MeshCut.Te(te);
                if (node["tm"] != null) node["tm"] = (int)tm;
            }
            faceMap[f] = outFaces.Count;
            outFaces.Add(node);
        }
        mesh["faces"] = outFaces;

        if (copy["rivets"]?["nodes"] is JsonArray nodes)
        {
            var keepNodes = Enumerable.Range(0, nodes.Count).Where(i => faceMap.ContainsKey(nodes[i]!["face"]!.GetValue<int>())).ToList();
            var nodeMap = keepNodes.Select((n, i) => (n, i)).ToDictionary(x => x.n, x => x.i);
            copy["rivets"]!["nodes"] = new JsonArray(keepNodes.Select(i =>
            {
                var n = Clone(nodes[i]).AsObject();
                n["face"] = faceMap[n["face"]!.GetValue<int>()];
                foreach (var link in new[] { "next", "prev" })
                    if (n[link]?.GetValue<int>() is int to && to >= 0) n[link] = nodeMap.TryGetValue(to, out int ni) ? ni : -1;
                return (JsonNode?)n;
            }).ToArray());
        }
        return copy;
    }

    /// How many edges of a shape have a face on one side only (0: closed). Points at the same place count as one, and an
    /// edge split on the other side by a point of its own line (the faces are still joined) counts as closed.
    internal static int OpenEdges(IReadOnlyList<Vector3> verts, IReadOnlyList<int[]> faces)
    {
        var same = new Dictionary<(long, long, long), int>();
        var rep = verts.Select((p, i) => same.TryGetValue(((long)MathF.Round(p.X * 1e5f), (long)MathF.Round(p.Y * 1e5f), (long)MathF.Round(p.Z * 1e5f)), out int r) ? r
            : same[((long)MathF.Round(p.X * 1e5f), (long)MathF.Round(p.Y * 1e5f), (long)MathF.Round(p.Z * 1e5f))] = i).ToArray();
        var sides = new HashSet<(int, int)>();
        foreach (var f in faces)
            for (int k = 0; k < f.Length; k++)
                if (rep[f[k]] != rep[f[(k + 1) % f.Length]]) sides.Add((rep[f[k]], rep[f[(k + 1) % f.Length]]));
        var open = sides.Where(s => !sides.Contains((s.Item2, s.Item1))).ToList();
        if (open.Count > 400) return open.Count; // not worth looking for split edges: it's open
        bool Covered((int A, int B) s)
        {
            var mid = (verts[s.A] + verts[s.B]) / 2;
            var dir = verts[s.B] - verts[s.A];
            return open.Any(o =>
            {
                var e = verts[o.Item2] - verts[o.Item1];
                if (Vector3.Dot(e, dir) >= 0) return false;
                float t = Vector3.Dot(mid - verts[o.Item1], e) / Math.Max(e.LengthSquared(), 1e-18f);
                return t >= -1e-6f && t <= 1 + 1e-6f && Vector3.Distance(verts[o.Item1] + e * t, mid) < 1e-5f;
            });
        }
        return open.Count(s => !Covered(s));
    }

    /// A cutting shape with its faces turned to face outward (a mirrored add-on's faces point inward).
    static MeshCut.Solid Outward(List<Vector3> verts, List<int[]> faces, List<float[]> thickness, List<byte[]> modes)
    {
        double volume = faces.Sum(f => Enumerable.Range(1, f.Length - 2).Sum(k => Vector3.Dot(verts[f[0]], Vector3.Cross(verts[f[k]], verts[f[k + 1]])) / 6.0));
        if (volume >= 0) return new MeshCut.Solid(verts, faces, thickness, modes);
        return new MeshCut.Solid(verts, faces.Select(f => f.Reverse().ToArray()).ToList(),
            thickness.Select(t => t.Reverse().ToArray()).ToList(), modes.Select(m => m.Reverse().ToArray()).ToList());
    }

    /// The structure blocks and shared mesh data of `owners` (one part, or a mirror pair sharing a mesh), copied first if
    /// other parts share them, so an edit changes these parts only.
    static (List<JsonObject> Structures, JsonObject MeshData) OwnMesh(JsonObject b, Dictionary<int, JsonObject> objects, ICollection<int> owners, string what)
    {
        var blocks = b["blueprints"]!.AsArray();
        var meshes = b["meshes"]!.AsArray();
        var structures = new List<JsonObject>();
        foreach (int id in owners.Select(v => Conversion.Id(objects[v], "structureBlueprintVuid")).Distinct().ToList())
        {
            var block = Block(blocks, id);
            var users = objects.Values.Where(o => o["structureBlueprintVuid"]?.GetValue<int>() == id).ToList();
            if (users.Any(o => !owners.Contains(Conversion.Id(o, "vuid"))))
            {
                block = Clone(block).AsObject();
                block["id"] = NextId(blocks, "id");
                blocks.Add(block);
                foreach (var o in users.Where(o => owners.Contains(Conversion.Id(o, "vuid")))) o["structureBlueprintVuid"] = block["id"]!.GetValue<int>();
            }
            structures.Add(block["blueprint"]!.AsObject());
        }
        int meshId = Conversion.Id(structures[0], "bodyMeshVuid");
        if (structures.Any(s => Conversion.Id(s, "bodyMeshVuid") != meshId)) throw new Exception("Mirror twins with different shapes can't be edited together.");
        if (blocks.Count(x => x!["type"]?.GetValue<string>() == "structure" && x["blueprint"]?["bodyMeshVuid"]?.GetValue<int>() == meshId) > structures.Count)
        {
            var copy = Clone(meshes.First(m => m!["vuid"]!.GetValue<int>() == meshId)).AsObject();
            copy["vuid"] = meshId = NextId(meshes, "vuid");
            meshes.Add(copy);
            foreach (var s in structures) s["bodyMeshVuid"] = meshId;
        }
        var meshData = MeshOf(meshes, meshId);
        if (meshData?["mesh"] is not JsonObject) throw new Exception($"Only hand-made (freeform) shapes can be {what}.");
        return (structures, meshData);
    }

    /// Removes parts, then the settings blocks and meshes only they used, and unlinks mirror twins pointing at them.
    static void RemoveParts(JsonObject b, Dictionary<int, JsonObject> objects, ICollection<int> gone)
    {
        var blocks = b["blueprints"]!.AsArray();
        var meshes = b["meshes"]!.AsArray();
        var goneBlocks = gone.Select(v => Conversion.Id(objects[v], "structureBlueprintVuid")).ToHashSet();
        var goneMeshes = goneBlocks.Select(id => Conversion.Id(Block(blocks, id)["blueprint"]!, "bodyMeshVuid")).ToHashSet();
        var list = b["objects"]!.AsArray();
        for (int i = list.Count - 1; i >= 0; i--) if (gone.Contains(Conversion.Id(list[i]!, "vuid"))) list.RemoveAt(i);
        var liveBlocks = list.SelectMany(o => o!.AsObject()).Where(kv => kv.Key.EndsWith("BlueprintVuid")).Select(kv => kv.Value!.GetValue<int>()).ToHashSet();
        for (int i = blocks.Count - 1; i >= 0; i--)
        {
            int id = Conversion.Id(blocks[i]!, "id");
            if (goneBlocks.Contains(id) && !liveBlocks.Contains(id)) blocks.RemoveAt(i);
        }
        var liveMeshes = blocks.Where(x => x!["type"]?.GetValue<string>() == "structure")
            .Select(x => x!["blueprint"]?["bodyMeshVuid"]?.GetValue<int>() ?? -1).ToHashSet();
        for (int i = meshes.Count - 1; i >= 0; i--)
        {
            int id = meshes[i]!["vuid"]!.GetValue<int>();
            if (goneMeshes.Contains(id) && !liveMeshes.Contains(id)) meshes.RemoveAt(i);
        }
        foreach (var o in list)
            if (o!["transform"]?["mirrorVuid"] is JsonValue mv && mv.TryGetValue<int>(out int mirror) && gone.Contains(mirror)) Unlink(o.AsObject());
        BlueprintClipboard.DropPaintOwners(blocks, gone);
    }

    // Adds `mesh` (vertices mapped through `m`) to `into`, keeping each face's armour, thickening settings and any rivets.
    static void Append(JsonObject into, JsonObject? intoRivets, JsonObject mesh, JsonObject? rivets, Matrix4x4 m)
    {
        var verts = into["vertices"]!.AsArray();
        int baseV = verts.Count / 3, baseE = into["edges"]!.AsArray().Count / 2, baseF = into["faces"]!.AsArray().Count;
        bool mirrored = m.GetDeterminant() < 0; // a mirrored placement turns faces inside out unless reversed
        var src = mesh["vertices"]!.AsArray().Select(x => x!.GetValue<float>()).ToArray();
        for (int i = 0; i < src.Length; i += 3)
        {
            var p = Vector3.Transform(new Vector3(src[i], src[i + 1], src[i + 2]), m);
            verts.Add((JsonNode?)p.X); verts.Add((JsonNode?)p.Y); verts.Add((JsonNode?)p.Z); // JsonNode casts, not generic Add<T>
        }
        foreach (var e in mesh["edges"]!.AsArray()) into["edges"]!.AsArray().Add((JsonNode?)(e!.GetValue<int>() + baseV));
        foreach (var f in mesh["edgeFlags"]!.AsArray()) into["edgeFlags"]!.AsArray().Add(Clone(f));
        var sizes = new List<int>();
        foreach (var face in mesh["faces"]!.AsArray())
        {
            var copy = Clone(face).AsObject();
            var v = copy["v"]!.AsArray().Select(x => x!.GetValue<int>() + baseV).ToList();
            var t = copy["t"]!.AsArray().Select(x => Clone(x)).ToList();
            int n = v.Count;
            sizes.Add(n);
            // Per corner (first four): thicken mode, a byte each, and thicken edge, 16 bits each (0xFFFF = none),
            // an index into this mesh's edges, so it moves up by the edges already there.
            int Corner(int k) => mirrored ? n - 1 - k : k;
            if (copy["tm"] != null)
            {
                ulong tm = (ulong)MeshCut.L(copy["tm"]), outTm = 0;
                for (int k = 0; k < Math.Min(n, 4); k++)
                    outTm |= (Corner(k) < 4 ? (tm >> (8 * Corner(k))) & 0xFF : 1) << (8 * k); // no setting stored: Auto
                copy["tm"] = (int)outTm;
            }
            if (copy["te"] != null)
            {
                ulong te = (ulong)MeshCut.L(copy["te"]), outTe = 0, modes = (ulong)MeshCut.L(face!["tm"]);
                for (int k = 0; k < 4; k++)
                {
                    if (k >= n) { outTe |= te & (0xFFFFUL << (16 * k)); continue; } // unused slot: as it was
                    ulong r = Corner(k) < 4 ? (te >> (16 * Corner(k))) & 0xFFFF : 0xFFFF;
                    // Saved, 0 is "none" (MeshCut.Te), except on a hand-picked (Manual, 4) corner, where it's edge 0.
                    bool manual = Corner(k) < 4 && ((modes >> (8 * Corner(k))) & 0xFF) == 4;
                    if (r != 0xFFFF && (r != 0 || manual)) r = r + (ulong)baseE < 0xFFFF ? r + (ulong)baseE : 0xFFFF;
                    outTe |= r << (16 * k);
                }
                copy["te"] = MeshCut.Te(outTe);
            }
            if (mirrored) { v.Reverse(); t.Reverse(); }
            copy["v"] = new JsonArray(v.Select(x => (JsonNode?)x).ToArray());
            copy["t"] = new JsonArray(t.ToArray());
            into["faces"]!.AsArray().Add(copy);
        }
        if (rivets == null || intoRivets == null) return;
        var profiles = intoRivets["profiles"]!.AsArray();
        int baseP = profiles.Count, baseN = intoRivets["nodes"]!.AsArray().Count;
        foreach (var p in rivets["profiles"]!.AsArray()) profiles.Add(Clone(p));
        foreach (var n in rivets["nodes"]!.AsArray())
        {
            var node = Clone(n).AsObject();
            if (mirrored) ReverseRivet(node, sizes[node["face"]!.GetValue<int>()]);
            node["face"] = node["face"]!.GetValue<int>() + baseF;
            node["profile"] = node["profile"]!.GetValue<int>() + baseP;
            foreach (var link in new[] { "next", "prev" })
                if (node[link]?.GetValue<int>() is int to && to >= 0) node[link] = to + baseN;
            intoRivets["nodes"]!.AsArray().Add(node);
        }
    }

    /// A rivet on a face whose corners were reversed (k -> n-1-k): the same spot, on the triangle of the same corners.
    static void ReverseRivet(JsonObject node, int n)
    {
        if (!MeshCut.RivetTriangles.TryGetValue(node["faceOffset"]?.GetValue<int>() ?? 0, out var old) || old.Max() >= n) return;
        var w = new[] { "u", "v", "w" }.Select(k => node[k]!.GetValue<float>()).ToArray();
        var corners = old.Select(k => n - 1 - k).ToHashSet();
        foreach (var (offset, tri) in MeshCut.RivetTriangles)
        {
            if (offset == 0 && n == 4 || !corners.SetEquals(tri)) continue; // quads use 1 for corners (0,1,2), as the game writes
            for (int j = 0; j < 3; j++) node["uvw"[j].ToString()] = w[System.Array.IndexOf(old, n - 1 - tri[j])];
            node["faceOffset"] = offset;
            return;
        }
    }

    /// A closed n-sided cylinder standing on y = 0, with the same face layout the game writes.
    internal static (JsonObject MeshData, double ArmourVolume) Cylinder(float r, float h, int n, int thicknessMm)
    {
        var verts = new List<Vector3>();
        for (int ring = 0; ring < 2; ring++)
            for (int i = 0; i < n; i++)
            {
                double a = 2 * Math.PI * i / n;
                verts.Add(new((float)(r * Math.Cos(a)), ring * h, (float)(r * Math.Sin(a))));
            }
        int bottom = verts.Count; verts.Add(new(0, 0, 0));
        int top = verts.Count; verts.Add(new(0, h, 0));
        var faces = new List<int[]>();
        for (int i = 0; i < n; i++)
        {
            int j = (i + 1) % n;
            faces.Add(new[] { i, n + i, n + j, j });   // side, facing out
            faces.Add(new[] { top, n + j, n + i });     // top cap, facing up
            faces.Add(new[] { bottom, i, j });          // bottom cap, facing down
        }
        // Smooth across the sides (360/n degrees apart) but keep the 90-degree cap edges sharp.
        float smooth = n >= 6 ? 360f / n + 1 : 0;
        return (MeshData(verts, faces, thicknessMm, smooth), faces.Sum(f => Area(verts, f)) * thicknessMm / 1000.0);
    }

    internal static JsonObject MeshData(List<Vector3> verts, List<int[]> faces, int thicknessMm, float smoothAngle,
        IReadOnlyCollection<(int A, int B)>? hardEdges = null)
    {
        var edges = new List<(int, int)>();
        var seen = new HashSet<(int, int)>();
        foreach (var f in faces)
            for (int k = 0; k < f.Length; k++)
            {
                var e = (Math.Min(f[k], f[(k + 1) % f.Length]), Math.Max(f[k], f[(k + 1) % f.Length]));
                if (seen.Add(e)) edges.Add(e);
            }
        HashSet<(int, int)>? hardSet = null;
        if (hardEdges != null && hardEdges.Count > 0)
        {
            hardSet = new HashSet<(int, int)>(hardEdges.Count);
            foreach (var (a, b) in hardEdges)
                hardSet.Add((Math.Min(a, b), Math.Max(a, b)));
        }
        return new JsonObject
        {
            ["v"] = "0.2", ["name"] = null, ["smoothAngle"] = smoothAngle, ["gridSize"] = 1, ["format"] = "freeform",
            ["mesh"] = new JsonObject
            {
                ["majorVersion"] = 0, ["minorVersion"] = 3,
                ["vertices"] = new JsonArray(verts.SelectMany(v => new[] { v.X, v.Y, v.Z }).Select(x => (JsonNode?)x).ToArray()),
                ["edges"] = new JsonArray(edges.SelectMany(e => new[] { e.Item1, e.Item2 }).Select(x => (JsonNode?)x).ToArray()),
                ["edgeFlags"] = new JsonArray(edges.Select(e => (JsonNode?)(hardSet != null && hardSet.Contains(e) ? 2 : 0)).ToArray()),
                ["faces"] = new JsonArray(faces.Select(f => (JsonNode?)new JsonObject
                {
                    ["v"] = new JsonArray(f.Select(x => (JsonNode?)x).ToArray()),
                    ["t"] = new JsonArray(f.Select(_ => (JsonNode?)thicknessMm).ToArray()),
                    ["tm"] = f.Length == 4 ? 0x01010101 : 0x010101, // one byte per corner, as the game writes
                    ["te"] = 0,
                }).ToArray()),
            },
            ["rivets"] = new JsonObject
            {
                ["profiles"] = new JsonArray(new JsonObject { ["model"] = 0, ["spacing"] = 0.1, ["diameter"] = 0.05, ["height"] = 0.025, ["padding"] = 0.04 }),
                ["nodes"] = new JsonArray(),
            },
        };
    }

    /// Points of `mesh` from `first` on (an appended shape) that lie on an earlier point (within `tolerance`) become that
    /// point, as along a union's seam, unless two corners of one face would land on one point. Sides that become one side
    /// are kept once; faces keep their settings, their thicken edges renumbered. How many points went.
    internal static int Weld(JsonObject mesh, int first, float tolerance = 1e-4f, HashSet<int>? weldedVertsOut = null)
    {
        var raw = mesh["vertices"]!.AsArray().Select(MeshCut.F).ToArray();
        int n = raw.Length / 3;
        var p = Enumerable.Range(0, n).Select(i => new Vector3(raw[3 * i], raw[3 * i + 1], raw[3 * i + 2])).ToArray();
        var faces = mesh["faces"]!.AsArray().Select(f => f!.AsObject()).ToList();
        var corners = faces.Select(f => f["v"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray()).ToList();
        var faceSets = Enumerable.Range(0, n).Select(_ => new HashSet<int>()).ToArray();
        for (int f = 0; f < corners.Count; f++) foreach (int v in corners[f]) faceSets[v].Add(f);
        (int, int, int) Cell(Vector3 q) => ((int)MathF.Floor(q.X / tolerance), (int)MathF.Floor(q.Y / tolerance), (int)MathF.Floor(q.Z / tolerance));
        var cells = new Dictionary<(int, int, int), List<int>>();
        for (int i = 0; i < Math.Min(first, n); i++) (cells.TryGetValue(Cell(p[i]), out var l) ? l : cells[Cell(p[i])] = new()).Add(i);
        var to = Enumerable.Range(0, n).ToArray();
        var weldedTargets = new HashSet<int>();
        int welded = 0;
        for (int j = first; j < n; j++)
        {
            var (cx, cy, cz) = Cell(p[j]);
            int found = -1;
            for (int dx = -1; dx <= 1 && found < 0; dx++)
                for (int dy = -1; dy <= 1 && found < 0; dy++)
                    for (int dz = -1; dz <= 1 && found < 0; dz++)
                        if (cells.TryGetValue((cx + dx, cy + dy, cz + dz), out var near))
                            found = near.FirstOrDefault(i => Vector3.Distance(p[i], p[j]) <= tolerance && !faceSets[i].Overlaps(faceSets[j]), -1);
            if (found < 0) continue;
            to[j] = found;
            weldedTargets.Add(found);
            faceSets[found].UnionWith(faceSets[j]);
            welded++;
        }
        if (welded == 0) return 0;

        // Sides: each once (the first one's flag), with old side numbers mapped for the faces' thicken edges.
        var e = mesh["edges"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray();
        var flags = mesh["edgeFlags"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray();
        var sideOf = new Dictionary<(int, int), int>();
        var sides = new List<(int A, int B, int Flag)>();
        var sideMap = new int[e.Length / 2];
        for (int s = 0; s < e.Length / 2; s++)
        {
            int a = to[e[2 * s]], c = to[e[2 * s + 1]];
            if (a == c) { sideMap[s] = 0xFFFF; continue; } // a loose side between welded points
            var key = a < c ? (a, c) : (c, a);
            if (!sideOf.TryGetValue(key, out int at)) { sideOf[key] = at = sides.Count; sides.Add((a, c, flags[s])); }
            sideMap[s] = at;
        }
        var keep = Enumerable.Range(0, n).Where(i => to[i] == i).ToList(); // the welded ones go; loose points stay
        var renumber = new Dictionary<int, int>();
        foreach (int i in keep) renumber[i] = renumber.Count;
        if (weldedVertsOut != null)
        {
            weldedVertsOut.Clear();
            foreach (int i in weldedTargets)
                if (renumber.TryGetValue(i, out int ni)) weldedVertsOut.Add(ni);
        }
        for (int f = 0; f < faces.Count; f++)
        {
            faces[f]["v"] = new JsonArray(corners[f].Select(v => (JsonNode?)renumber[to[v]]).ToArray());
            if (faces[f]["te"] is not JsonNode teNode) continue;
            ulong te = (ulong)MeshCut.L(teNode), outTe = 0;
            for (int k = 0; k < 4; k++)
            {
                ulong r = (te >> (16 * k)) & 0xFFFF;
                if (r != 0xFFFF && r < (ulong)sideMap.Length) r = (ulong)sideMap[r];
                outTe |= r << (16 * k);
            }
            faces[f]["te"] = MeshCut.Te(outTe);
        }
        mesh["vertices"] = new JsonArray(keep.SelectMany(i => new[] { p[i].X, p[i].Y, p[i].Z }).Select(x => (JsonNode?)x).ToArray());
        mesh["edges"] = new JsonArray(sides.SelectMany(s => new[] { renumber[s.A], renumber[s.B] }).Select(x => (JsonNode?)x).ToArray());
        mesh["edgeFlags"] = new JsonArray(sides.Select(s => (JsonNode?)s.Flag).ToArray());
        return welded;
    }

    static double Area(List<Vector3> v, int[] f)
    {
        var sum = Vector3.Zero;
        for (int k = 1; k < f.Length - 1; k++) sum += Vector3.Cross(v[f[k]] - v[f[0]], v[f[k + 1]] - v[f[0]]);
        return sum.Length() / 2;
    }

    internal static JsonObject Block(JsonArray blocks, int id) =>
        blocks.FirstOrDefault(x => x!["id"]?.GetValue<int>() == id)?.AsObject() ?? throw new Exception($"Settings block {id} is missing.");

    internal static JsonObject? MeshOf(JsonArray meshes, int vuid) =>
        meshes.FirstOrDefault(m => m!["vuid"]?.GetValue<int>() == vuid)?["meshData"]?.AsObject();

    static bool IsTranslation(Matrix4x4 m) =>
        new[] { m.M11 - 1, m.M22 - 1, m.M33 - 1, m.M12, m.M13, m.M21, m.M23, m.M31, m.M32 }.All(x => Math.Abs(x) < 1e-5f);

    static int NextId(JsonArray list, string key) => list.Select(x => x![key]?.GetValue<int>() ?? 0).DefaultIfEmpty(0).Max() + 1;

    /// A number for a new part (or its structure component), past every number the parts use.
    static int NextPartId(Dictionary<int, JsonObject> objects) =>
        objects.Values.SelectMany(o => o.Where(kv => kv.Value is JsonValue v && v.TryGetValue<int>(out _) && kv.Key is not ("pvuid" or "flags"))
                                         .Select(kv => kv.Value!.GetValue<int>())).DefaultIfEmpty(0).Max() + 1;

    // JsonNode.DeepClone only exists from .NET 8; the game runs mods on .NET 6.
    static JsonNode Clone(JsonNode? node) => JsonNode.Parse(node!.ToJsonString())!;

    static JsonArray Array(params float[] values) => new(values.Select(v => (JsonNode?)v).ToArray());
}
