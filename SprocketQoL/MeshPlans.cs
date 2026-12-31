using System.Numerics;

namespace SprocketQoL;

/// Blender-style mesh tools for hand-made structures, planned as plain maths on point indices (tested offline):
/// Flatten, Loop cut, Inset, Bevel, and Proportional editing's falloff. MeshTools applies the plans to the game's mesh.
public static class MeshPlans
{
    /// A point a tool adds: where, and the existing points (with weights) its corner thickness blends from.
    public sealed record NewPoint(Vector3 P, (int V, float W)[] Blend);

    /// A face a tool adds: its corners (existing points, or pos.Count + i for Points[i]), turning the way `Source` did,
    /// and the old face it's made from (thickness and settings carry over).
    public sealed record NewFace(int[] Corners, int Source)
    {
        // Refined curved patches can be millimetres across even when their source plate
        // is metres across. Their physical feature area is a better degeneracy scale.
        public float? ReferenceArea { get; init; }

        /// Part of a strip joining two chains of edges (Bridge): it bends round with the strip and may face any way, so it
        /// isn't held to its source face's facing (the source only gives the settings).
        public bool Strip { get; init; }
    }

    /// Faces to take out, faces to put in, and the points they need. Points no face uses afterwards go too.
    public sealed record Rebuild(List<int> Remove, List<NewFace> Add, List<NewPoint> Points, string? Why)
    {
        public static Rebuild Fail(string why) => new(new(), new(), new(), why);
    }

    /// The game keeps each structure's points, edges, faces and face corners in 16-bit indices: one limit for all of
    /// them, used by every path that makes or loads geometry (tools, holes, merges, OBJ import).
    public const int NativeElementLimit = ushort.MaxValue;

    /// Why a structure with these many points, edges, faces and face corners can't exist in the game, or null. `what`
    /// starts the message ("this hole would make the part").
    public static string? NativeLimit(long vertices, long edges, long faces, long loops, string what)
    {
        foreach (var (count, kind) in new[] { (vertices, "points"), (edges, "edges"), (faces, "faces"), (loops, "face corners") })
            if (count > NativeElementLimit) return FormattableString.Invariant($"{what} {count:N0} {kind}, above the game's {NativeElementLimit:N0} per structure");
        return null;
    }

    /// Create Hole on one face with `corners` corners: the game adds a ring of `segments` points and, if QoL's own fill
    /// can't be used, its fan of triangles between the face's corners and the ring. Counted at its most (nothing taken
    /// for the face it deletes) and checked before the game starts: its native calls can't be stopped part way.
    public static string? HoleLimit(int vertices, int edges, int faces, int loops, int corners, int segments) =>
        NativeLimit((long)vertices + segments, (long)edges + 2L * segments + corners, (long)faces + segments + corners,
            (long)loops + 3L * (segments + corners), "this hole would make the part");

    /// The native editor stores element indices in ushorts. Apply creates the replacement
    /// topology before deleting the old one, so its peak counts must fit, not just the result.
    public static string? CreationLimit(int oldVertices, int oldEdges, int oldFaces, int oldLoops,
        IReadOnlyList<int[]> faces, IEnumerable<(int, int)> looseEdges, Rebuild plan)
    {
        if (plan.Why != null) return plan.Why;
        if (oldVertices < 0 || oldEdges < 0 || oldFaces < 0 || oldLoops < 0)
            return "the mesh has invalid element counts";
        var existingEdges = faces.SelectMany(Sides).ToHashSet();
        existingEdges.UnionWith(looseEdges.Select(e => Key(e.Item1, e.Item2)));
        long createdEdges = plan.Add.SelectMany(f => Sides(f.Corners)).Distinct().LongCount(e => !existingEdges.Contains(e));
        return NativeLimit((long)oldVertices + plan.Points.Count, oldEdges + createdEdges, (long)oldFaces + plan.Add.Count,
            oldLoops + plan.Add.Sum(f => (long)f.Corners.Length), "this edit would briefly need") is string full
            ? full + "; use fewer segments or a smaller selection" : null;
    }

    // ---------- the game's zero normal ----------

    /// Under this, the game's BuildFace gives a face no normal: the cross product of its first three corners' two sides
    /// (metres squared, so any triangle under 5 mm2, any quad corner under about 3 x 3 mm).
    public const float NativeZeroNormal = 9.99999974738e-6f;

    /// The game gives this face a zero normal. A Horizontal (16) corner on such a face divides by zero: NaN plate points,
    /// a NaN centre of mass, and PhysX crashes on Play (the 240 and N-120MBT designs, 2026-10).
    public static bool ZeroNormal(Vector3 a, Vector3 b, Vector3 c) => !(Vector3.Cross(b - a, c - a).Length() >= NativeZeroNormal);

    /// A design's Horizontal corners on zero-normal faces, counted; with `fix` each becomes straight in (along the face
    /// normal, 0), which is finite there: the change that repaired both designs. Nothing else is touched.
    public static int HorizontalOnZeroNormal(System.Text.Json.Nodes.JsonNode design, bool fix)
    {
        int found = 0;
        if (design?["meshes"] is not System.Text.Json.Nodes.JsonArray meshes) return 0;
        foreach (var m in meshes)
        {
            if (m?["meshData"]?["mesh"] is not System.Text.Json.Nodes.JsonObject mesh || mesh["vertices"] is not System.Text.Json.Nodes.JsonArray raw
                || mesh["faces"] is not System.Text.Json.Nodes.JsonArray faces) continue;
            Vector3 At(int i) => new(MeshCut.F(raw[3 * i]), MeshCut.F(raw[3 * i + 1]), MeshCut.F(raw[3 * i + 2]));
            foreach (var f in faces)
            {
                if (f?["v"] is not System.Text.Json.Nodes.JsonArray v || v.Count < 3 || f["tm"] == null) continue;
                var c = v.Select(x => x!.GetValue<int>()).ToArray();
                if (c.Any(i => i < 0 || 3 * i + 2 >= raw.Count) || !ZeroNormal(At(c[0]), At(c[1]), At(c[2]))) continue;
                ulong tm = (ulong)MeshCut.L(f["tm"]), fixedTm = tm;
                for (int k = 0; k < c.Length; k++)
                    if (((tm >> (8 * k)) & 0xff) == 16) { found++; fixedTm &= ~(0xffUL << (8 * k)); }
                if (fix && fixedTm != tm) f["tm"] = (int)fixedTm;
            }
        }
        return found;
    }

    // ---------- checks, before anything changes ----------

    /// Why a rebuild would leave the shape broken, or null: a new face repeating a corner, squashed to next to no area, or
    /// turned over against the face it's made from; edges shared by more than two faces, longer in all than before
    /// (faces laid over each other); or open edges longer in all than before (a crack: faces no longer joined). `gaps`
    /// false skips the last, for tools asked to leave points unjoined. Faces that were squashed already are left be.
    public static string? Check(IReadOnlyList<Vector3> pos, IReadOnlyList<int[]> faces, Rebuild plan, bool gaps = true)
    {
        if (plan.Why != null) return plan.Why;
        if (pos.Any(p => !Finite(p)) || faces.Any(f => f.Length < 3 || f.Any(v => v < 0 || v >= pos.Count)))
            return "the original mesh has invalid points or faces";
        if (plan.Remove.Any(f => f < 0 || f >= faces.Count) || plan.Add.Any(f => f.Source < 0 || f.Source >= faces.Count))
            return "the tool references a face that no longer exists";
        if (plan.Points.Any(p => !Finite(p.P) || p.Blend.Length == 0 || p.Blend.Any(b => b.V < 0 || b.V >= pos.Count || !float.IsFinite(b.W) || b.W < 0) || !float.IsFinite(p.Blend.Sum(b => b.W)) || p.Blend.Sum(b => b.W) <= 0))
            return "a new point or its thickness weights would be invalid";
        var at = pos.Concat(plan.Points.Select(p => p.P)).ToList();
        foreach (var nf in plan.Add)
        {
            var c = nf.Corners;
            // Native mesh duplication and blueprint loading allocate only triangle/quad corner arrays.
            if (c.Length > 4) return "a new face would have more than four corners; it must be split into triangles or quads";
            if (c.Length < 3 || c.Distinct().Count() != c.Length || c.Any(i => i < 0 || i >= at.Count)) return "a new face would repeat a corner";
            var n = Newell(at,c);
            var s = Newell(pos,faces[nf.Source]);
            if (!Finite(n) || !Finite(s) || !float.IsFinite(n.Length()) || !float.IsFinite(s.Length())) return "a face's area would be invalid";
            if (s.Length() < 1e-9f) continue; // made from a squashed face: nothing to compare with
            float referenceArea = nf.ReferenceArea ?? s.Length();
            if (!float.IsFinite(referenceArea) || referenceArea <= 0 || referenceArea > s.Length())
                return "a new face's area reference would be invalid";
            if (n.Length() < 1e-5f * referenceArea) return "a new face would be squashed to next to no area";
            if (!nf.Strip && Vector3.Dot(n, s) < -0.5f * n.Length() * s.Length()) return "a new face would be turned over";
            if (c.Length == 4 && SidesCross(at[c[0]], at[c[1]], at[c[2]], at[c[3]], n)) return "a new face's sides would cross";
        }
        var removed = plan.Remove.ToHashSet();
        var after = faces.Where((_, i) => !removed.Contains(i)).Concat(plan.Add.Select(a => a.Corners)).ToList();
        if (after.Any(f => f.Length > 4)) return "a face would have more than four corners; it must be split into triangles or quads";
        // Tolerance depends on the edited shape's size, not its distance from the origin.
        var touched = plan.Remove.Concat(plan.Add.Select(f => f.Source)).Distinct().SelectMany(f => faces[f]).Distinct().Select(v => pos[v]).ToList();
        float extent = touched.Count == 0 ? 0 : Vector3.Distance(touched.Aggregate(Vector3.Min), touched.Aggregate(Vector3.Max));
        float tolerance = 1e-5f + 1e-4f * extent;
        var beforeLengths = EdgeLengths(faces,at); var afterLengths = EdgeLengths(after,at);
        if (afterLengths.Crowded > beforeLengths.Crowded + tolerance) return "faces would be laid over each other";
        if (afterLengths.SameWay > beforeLengths.SameWay + tolerance) return "joined faces would face the same way along a shared edge";
        if (gaps && afterLengths.Open > beforeLengths.Open + tolerance) return "it would leave a crack (faces no longer joined)";
        return null;
    }

    /// Why moving points to `moved` would fold a face over or squash it flat, or null.
    public static string? Folds(IReadOnlyList<Vector3> pos, IReadOnlyList<int[]> faces, IReadOnlyDictionary<int, Vector3> moved)
    {
        Vector3 At(int v) => moved.TryGetValue(v, out var p) ? p : pos[v];
        foreach (var f in faces)
        {
            if (!f.Any(moved.ContainsKey)) continue;
            if (f.Any(v => v < 0 || v >= pos.Count || !Finite(At(v)))) return "a moved point would be invalid";
            var was = Newell(pos,f);
            var now = Vector3.Zero;
            for (int k=1;k+1<f.Length;k++) now += Vector3.Cross(At(f[k])-At(f[0]), At(f[k+1])-At(f[0]));
            if (was.Length() < 1e-8f) continue; // squashed already: not this tool's doing
            if (now.Length() < 1e-8f) return "a face would be squashed to no area";
            if (Vector3.Dot(now, was) <= 0) return "a face would fold over";
            if (f.Length == 4 && SidesCross(At(f[0]), At(f[1]), At(f[2]), At(f[3]), now)) return "a face's sides would cross";
        }
        return null;
    }

    /// Whether a quad's opposite sides cross (a bow tie), seen along `facing`: its facing summed over the two halves can
    /// still look right. Hollow-cornered (concave) quads don't cross and pass.
    internal static bool SidesCross(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 facing)
    {
        var n = Vector3.Normalize(facing);
        var u = Vector3.Normalize(Vector3.Cross(n, MathF.Abs(n.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY));
        var w = Vector3.Cross(n, u);
        Vector2 P(Vector3 p) => new(Vector3.Dot(p - a, u), Vector3.Dot(p - a, w));
        static float Turn(Vector2 o, Vector2 p, Vector2 q) => (p.X - o.X) * (q.Y - o.Y) - (p.Y - o.Y) * (q.X - o.X);
        static bool Cross(Vector2 p, Vector2 q, Vector2 r, Vector2 s) => Turn(p, q, r) * Turn(p, q, s) < 0 && Turn(r, s, p) * Turn(r, s, q) < 0;
        var (pa, pb, pc, pd) = (P(a), P(b), P(c), P(d));
        return Cross(pa, pb, pc, pd) || Cross(pb, pc, pd, pa);
    }

    /// The point of a face (its corners, fanned into triangles from the first) nearest to `p`, and how far away it is.
    public static (Vector3 Point, float Distance) Closest(IReadOnlyList<Vector3> corners, Vector3 p)
    {
        var best = (Point: corners[0], Distance: float.MaxValue);
        for (int k = 1; k + 1 < corners.Count; k++)
        {
            var q = OnTriangle(p, corners[0], corners[k], corners[k + 1]);
            float d = Vector3.Distance(p, q);
            if (d < best.Distance) best = (q, d);
        }
        return best;
    }

    // Nearest point of triangle abc to p (Ericson, Real-Time Collision Detection 5.1.5).
    static Vector3 OnTriangle(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
    {
        Vector3 ab = b - a, ac = c - a, ap = p - a;
        float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0 && d2 <= 0) return a;
        Vector3 bp = p - b;
        float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0 && d4 <= d3) return b;
        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0 && d1 >= 0 && d3 <= 0) return a + ab * (d1 / (d1 - d3));
        Vector3 cp = p - c;
        float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0 && d5 <= d6) return c;
        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0) return a + ac * (d2 / (d2 - d6));
        float va = d3 * d6 - d5 * d4;
        if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0) return b + (c - b) * ((d4 - d3) / (d4 - d3 + (d5 - d6)));
        float denom = 1 / (va + vb + vc);
        return a + ab * (vb * denom) + ac * (vc * denom);
    }

    static IEnumerable<(int, int)> Sides(int[] f) => f.Select((v, k) => v < f[(k + 1) % f.Length] ? (v, f[(k + 1) % f.Length]) : (f[(k + 1) % f.Length], v));

    static (double Crowded,double Open,double SameWay) EdgeLengths(IEnumerable<int[]> faces,IReadOnlyList<Vector3> at)
    {
        var uses=new Dictionary<(int,int),(int Count,int Turn)>();
        foreach(var f in faces) for(int k=0;k<f.Length;k++)
        {
            int a=f[k],b=f[(k+1)%f.Length]; var e=Key(a,b); var old=uses.GetValueOrDefault(e);
            uses[e]=(old.Count+1,old.Turn+(a<b?1:-1));
        }
        double crowded=0,open=0,sameWay=0;
        foreach(var (edge,use) in uses)
        {
            double length=Vector3.Distance(at[edge.Item1],at[edge.Item2]);
            if(use.Count>2) crowded+=length;
            if(use.Count==1) open+=length;
            if(use.Count==2&&use.Turn!=0) sameWay+=length;
        }
        return(crowded,open,sameWay);
    }

    // ---------- Flatten ----------

    public enum FlattenMode { BestFit, Level, Sideways, Lengthways }

    /// New positions for `points`: onto their best-fit plane (facing `normal` when faces were selected), or all at the
    /// same height (y), side (x) or length (z) position: the average of theirs. Empty if there's nothing to flatten.
    public static Dictionary<int, Vector3> Flatten(IReadOnlyList<Vector3> pos, ICollection<int> points, FlattenMode mode, Vector3? normal = null)
    {
        var result = new Dictionary<int, Vector3>();
        if (points.Count < (mode == FlattenMode.BestFit ? 3 : 2)) return result;
        var c = points.Aggregate(Vector3.Zero, (s, v) => s + pos[v]) / points.Count;
        Vector3 n = mode switch
        {
            FlattenMode.Level => Vector3.UnitY,
            FlattenMode.Sideways => Vector3.UnitX,
            FlattenMode.Lengthways => Vector3.UnitZ,
            _ => normal is { } given && given.LengthSquared() > 1e-12f ? Vector3.Normalize(given) : LeastSpread(pos, points, c),
        };
        foreach (int v in points)
            result[v] = mode switch
            {
                // Set straight to the shared value, so the points agree exactly.
                FlattenMode.Level => new Vector3(pos[v].X, c.Y, pos[v].Z),
                FlattenMode.Sideways => new Vector3(c.X, pos[v].Y, pos[v].Z),
                FlattenMode.Lengthways => new Vector3(pos[v].X, pos[v].Y, c.Z),
                _ => pos[v] - n * Vector3.Dot(pos[v] - c, n),
            };
        return result;
    }

    /// The direction the points spread least along: the covariance's smallest eigenvector,
    /// computed via Jacobi eigenvalue decomposition of the 3x3 covariance matrix.
    static Vector3 LeastSpread(IReadOnlyList<Vector3> pos, ICollection<int> points, Vector3 c)
    {
        double xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
        foreach (int pt in points)
        {
            var d = pos[pt] - c;
            xx += d.X * d.X; xy += d.X * d.Y; xz += d.X * d.Z; yy += d.Y * d.Y; yz += d.Y * d.Z; zz += d.Z * d.Z;
        }

        // 3x3 symmetric covariance matrix A and eigenvector matrix V
        double[,] a = { { xx, xy, xz }, { xy, yy, yz }, { xz, yz, zz } };
        double[,] v = { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } };

        for (int iter = 0; iter < 50; iter++)
        {
            int p = 0, q = 1;
            double max = Math.Abs(a[0, 1]);
            if (Math.Abs(a[0, 2]) > max) { max = Math.Abs(a[0, 2]); p = 0; q = 2; }
            if (Math.Abs(a[1, 2]) > max) { max = Math.Abs(a[1, 2]); p = 1; q = 2; }

            if (max < 1e-15) break;

            double app = a[p, p], aqq = a[q, q], apq = a[p, q];
            double phi = 0.5 * Math.Atan2(2.0 * apq, aqq - app);
            double cos = Math.Cos(phi), sin = Math.Sin(phi);

            for (int k = 0; k < 3; k++)
            {
                if (k != p && k != q)
                {
                    double akp = a[k, p], akq = a[k, q];
                    a[k, p] = a[p, k] = cos * akp - sin * akq;
                    a[k, q] = a[q, k] = sin * akp + cos * akq;
                }
            }
            a[p, p] = cos * cos * app - 2.0 * sin * cos * apq + sin * sin * aqq;
            a[q, q] = sin * sin * app + 2.0 * sin * cos * apq + cos * cos * aqq;
            a[p, q] = a[q, p] = 0.0;

            for (int k = 0; k < 3; k++)
            {
                double vkp = v[k, p], vkq = v[k, q];
                v[k, p] = cos * vkp - sin * vkq;
                v[k, q] = sin * vkp + cos * vkq;
            }
        }

        // Smallest eigenvalue index
        int minIdx = 0;
        double minVal = a[0, 0];
        if (a[1, 1] < minVal) { minVal = a[1, 1]; minIdx = 1; }
        if (a[2, 2] < minVal) { minVal = a[2, 2]; minIdx = 2; }

        var n = new Vector3((float)v[0, minIdx], (float)v[1, minIdx], (float)v[2, minIdx]);
        return n.LengthSquared() > 1e-12f ? Vector3.Normalize(n) : Vector3.UnitY;
    }

    // ---------- Loop cut ----------

    /// A loop through the ring of quads each start edge crosses: every edge of the ring gets a middle point and each quad
    /// is cut in two between them. The ring stops at the plate's edge, at a triangle (cut in two as well), or where it
    /// closes. Start edges already on a ring are skipped (a mirrored twin on the same ring).
    public static Rebuild LoopCut(IReadOnlyList<Vector3> pos, IReadOnlyList<int[]> faces, IEnumerable<(int A, int B)> starts)
    {
        var edgeFaces = EdgeFaces(faces);
        var mids = new Dictionary<(int, int), int>();
        var points = new List<NewPoint>();
        var cut = new Dictionary<int, int>(); // face -> its corner starting the side the ring enters by
        void Mid(int a, int b)
        {
            if (mids.ContainsKey(Key(a, b))) return;
            mids[Key(a, b)] = pos.Count + points.Count;
            points.Add(new NewPoint((pos[a] + pos[b]) / 2, new[] { (a, 0.5f), (b, 0.5f) }));
        }
        foreach (var (a0, b0) in starts)
        {
            if (!edgeFaces.TryGetValue(Key(a0, b0), out var first) || mids.ContainsKey(Key(a0, b0))) continue;
            foreach (int start in first)
            {
                int f = start;
                var e = Key(a0, b0);
                while (!cut.ContainsKey(f))
                {
                    int k = SideIndex(faces[f], e);
                    if (k < 0) break;
                    cut[f] = k;
                    Mid(e.Item1, e.Item2);
                    if (faces[f].Length != 4) break; // a triangle ends the ring
                    var q = faces[f];
                    e = Key(q[(k + 2) % 4], q[(k + 3) % 4]);
                    Mid(e.Item1, e.Item2);
                    int next = edgeFaces[e].FirstOrDefault(g => g != f, -1);
                    if (next < 0) break; // the plate's edge
                    f = next;
                }
            }
        }
        if (cut.Count == 0) return Rebuild.Fail("select an edge of a face");
        // Every face on a cut edge must be cut across it too, or it would be left with a gap.
        foreach (var edge in mids.Keys)
            foreach (int g in edgeFaces[edge])
                if (!cut.TryGetValue(g, out int k) || !CutSides(faces[g], k).Contains(edge))
                    return Rebuild.Fail("the loop would cross itself or run into a face outside the ring");
        var add = new List<NewFace>();
        foreach (var (f, k) in cut)
        {
            var c = faces[f];
            if (c.Length == 4)
            {
                int m1 = mids[Key(c[k], c[(k + 1) % 4])], m2 = mids[Key(c[(k + 2) % 4], c[(k + 3) % 4])];
                add.Add(new NewFace(new[] { c[k], m1, m2, c[(k + 3) % 4] }, f));
                add.Add(new NewFace(new[] { m1, c[(k + 1) % 4], c[(k + 2) % 4], m2 }, f));
            }
            else
            {
                int m = mids[Key(c[k], c[(k + 1) % 3])];
                add.Add(new NewFace(new[] { c[k], m, c[(k + 2) % 3] }, f));
                add.Add(new NewFace(new[] { m, c[(k + 1) % 3], c[(k + 2) % 3] }, f));
            }
        }
        return new Rebuild(cut.Keys.ToList(), add, points, null);
    }

    static IEnumerable<(int, int)> CutSides(int[] face, int k)
    {
        yield return Key(face[k], face[(k + 1) % face.Length]);
        if (face.Length == 4) yield return Key(face[(k + 2) % 4], face[(k + 3) % 4]);
    }

    // ---------- Inset ----------

    /// The selected faces shrunk inward by `width` along their surface (each outline side moves in parallel), with a ring
    /// of quads joining the old outline to the new one. Faces sharing edges inset together, around holes too.
    public static Rebuild Inset(IReadOnlyList<Vector3> pos, IReadOnlyList<int[]> faces, ICollection<int> selected, float width)
    {
        if (selected.Count == 0) return Rebuild.Fail("select faces first");
        if (!float.IsFinite(width) || width <= 0) return Rebuild.Fail("width must be positive");
        if (selected.Any(f => f < 0 || f >= faces.Count)) return Rebuild.Fail("select faces on the current mesh");
        var uses = new Dictionary<(int, int), int>();
        foreach (int f in selected)
            for (int k = 0; k < faces[f].Length; k++) uses[Key(faces[f][k], faces[f][(k + 1) % faces[f].Length])] = uses.GetValueOrDefault(Key(faces[f][k], faces[f][(k + 1) % faces[f].Length])) + 1;
        // The outline: selected faces' sides that no other selected face has, in the faces' own turning.
        var next = new Dictionary<int, int>();
        var prev = new Dictionary<int, int>();
        var owner = new List<(int A, int B, int Face)>();
        foreach (int f in selected)
            for (int k = 0; k < faces[f].Length; k++)
            {
                int a = faces[f][k], b = faces[f][(k + 1) % faces[f].Length];
                if (uses[Key(a, b)] != 1) continue;
                if (!next.TryAdd(a, b) || !prev.TryAdd(b, a)) return Rebuild.Fail("the selection touches itself at a corner");
                owner.Add((a, b, f));
            }
        if (next.Count == 0) return Rebuild.Fail("the selection is a closed shape with no outline");
        var normal = new Dictionary<int, Vector3>();
        foreach (int f in selected)
        {
            var n = Newell(pos, faces[f]);
            foreach (int v in faces[f]) if (next.ContainsKey(v)) normal[v] = normal.GetValueOrDefault(v) + n;
        }
        var inner = new Dictionary<int, int>();
        var points = new List<NewPoint>();
        foreach (var (v, b) in next)
        {
            if (!prev.TryGetValue(v, out int a)) return Rebuild.Fail("the selection's outline doesn't close");
            var n = Vector3.Normalize(normal[v]);
            Vector3 in1 = Vector3.Normalize(Vector3.Cross(n, pos[v] - pos[a])), in2 = Vector3.Normalize(Vector3.Cross(n, pos[b] - pos[v]));
            var dir = in1 + in2;
            dir = dir.LengthSquared() < 1e-8f ? in1 : Vector3.Normalize(dir);
            float along = Math.Max(0.25f, Vector3.Dot(dir, in1)); // each side moves in by `width`; sharp corners go at most 4× that
            inner[v] = pos.Count + points.Count;
            points.Add(new NewPoint(pos[v] + dir * (width / along), new[] { (v, 1f) }));
        }
        var all = pos.Concat(points.Select(p => p.P)).ToList();
        var add = new List<NewFace>();
        foreach (int f in selected)
        {
            var shrunk = faces[f].Select(v => inner.TryGetValue(v, out int w) ? w : v).ToArray();
            if (Vector3.Dot(Newell(all, shrunk), Newell(pos, faces[f])) <= 0) return Rebuild.Fail("the inset is too wide for these faces");
            add.Add(new NewFace(shrunk, f));
        }
        foreach (var (a, b, f) in owner)
        {
            // Too wide, the inner outline passes through itself: a side then points backwards.
            if (Vector3.Dot(all[inner[b]] - all[inner[a]], pos[b] - pos[a]) <= 0) return Rebuild.Fail("the inset is too wide for these faces");
            add.Add(new NewFace(new[] { a, b, inner[b], inner[a] }, f));
        }
        return new Rebuild(selected.ToList(), add, points, null);
    }

    // ---------- Extrude along normal ----------

    /// Blender's Extrude on faces, a set distance along their normal: each joined group of selected faces moves out by
    /// `distance` along the group's own (area-weighted) normal, negative pushes it in, and a side face joins each outline
    /// edge to where it was. The selected faces become the moved ones, so a closed shape stays closed.
    public static Rebuild Extrude(IReadOnlyList<Vector3> pos, IReadOnlyList<int[]> faces, ICollection<int> selected, float distance)
    {
        if (selected.Count == 0) return Rebuild.Fail("select faces first");
        if (!float.IsFinite(distance) || distance == 0) return Rebuild.Fail("the distance must not be zero");
        if (selected.Any(f => f < 0 || f >= faces.Count)) return Rebuild.Fail("select faces on the current mesh");
        var sides = new Dictionary<(int, int), List<int>>();
        foreach (int f in selected)
            for (int k = 0; k < faces[f].Length; k++)
            {
                var key = Key(faces[f][k], faces[f][(k + 1) % faces[f].Length]);
                (sides.TryGetValue(key, out var l) ? l : sides[key] = new()).Add(f);
            }
        if (sides.Values.Any(l => l.Count > 2)) return Rebuild.Fail("an edge of the selection is shared by more than two faces");
        // Groups: selected faces joined by a side move together.
        var group = selected.ToDictionary(f => f, f => f);
        int Root(int f) { while (group[f] != f) f = group[f] = group[group[f]]; return f; }
        foreach (var l in sides.Values) if (l.Count == 2 && Root(l[0]) != Root(l[1])) group[Root(l[1])] = Root(l[0]);
        var sum = new Dictionary<int, Vector3>();
        foreach (int f in selected) sum[Root(f)] = sum.GetValueOrDefault(Root(f)) + Newell(pos, faces[f]);
        var offset = new Dictionary<int, Vector3>();
        foreach (var (root, n) in sum)
        {
            if (!Finite(n) || n.Length() < 1e-9f) return Rebuild.Fail("the selected faces point opposite ways, so they have no normal to extrude along");
            offset[root] = Vector3.Normalize(n) * distance;
        }
        var moved = new Dictionary<int, int>();
        var owner = new Dictionary<int, int>();
        var points = new List<NewPoint>();
        foreach (int f in selected)
            foreach (int v in faces[f])
            {
                if (owner.TryGetValue(v, out int r)) { if (r != Root(f)) return Rebuild.Fail("two groups of selected faces touch at a point; extrude them one at a time"); continue; }
                owner[v] = Root(f);
                moved[v] = pos.Count + points.Count;
                points.Add(new NewPoint(pos[v] + offset[Root(f)], new[] { (v, 1f) }));
            }
        var add = new List<NewFace>();
        foreach (int f in selected) add.Add(new NewFace(faces[f].Select(v => moved[v]).ToArray(), f));
        foreach (int f in selected)
        {
            float source = Newell(pos, faces[f]).Length();
            for (int k = 0; k < faces[f].Length; k++)
            {
                int a = faces[f][k], b = faces[f][(k + 1) % faces[f].Length];
                if (sides[Key(a, b)].Count != 1) continue;
                // A side wall's own size: a short extrude on a big face isn't a squashed face (MeshPlans.Check).
                float wall = 2 * Vector3.Distance(pos[a], pos[b]) * Math.Abs(distance);
                add.Add(new NewFace(new[] { a, b, moved[b], moved[a] }, f) { ReferenceArea = wall > 0 && source > 0 ? Math.Min(wall, source) : null });
            }
        }
        return new Rebuild(selected.ToList(), add, points, null);
    }

    // ---------- Bevel ----------

    /// The selected edges become chamfer strips `width` wide on each side. Where bevelled edges meet, each fan of faces
    /// between them gets its own copy of the point, slid along its own edge; where three or more meet, a cap face closes
    /// the corner. A bevelled edge ending at a point with no other bevelled edge cuts the faces there in (like Blender).
    public static Rebuild Bevel(IReadOnlyList<Vector3> pos, IReadOnlyList<int[]> faces, IEnumerable<(int A, int B)> edges,
        float width, int segments = 1, float profile = 0.5f, bool clampOverlap = false)
        => BevelWithInfo(pos, faces, edges, width, segments, profile, clampOverlap, out _, out _);

    public static Rebuild BevelWithInfo(IReadOnlyList<Vector3> pos, IReadOnlyList<int[]> faces, IEnumerable<(int A, int B)> edges,
        float width, int segments, float profile, bool clampOverlap, out float appliedWidth, out bool clamped)
    {
        appliedWidth = width;
        clamped = false;
        var edgeList = edges as IReadOnlyList<(int A, int B)> ?? edges.ToList();
        var plan = BevelCore(pos, faces, edgeList, width, segments, profile);
        if (plan.Why == null || !clampOverlap || !float.IsFinite(width) || width <= 0)
            return plan;

        // Binary-search for the largest legal width in [lo, width] when clampOverlap is enabled.
        float lo = MathF.Max(1e-5f, MathF.Min(width * 0.005f, 1e-4f));
        var bestPlan = BevelCore(pos, faces, edgeList, lo, segments, profile);
        if (bestPlan.Why != null) return plan;

        float bestW = lo;
        float hi = width;
        for (int iter = 0; iter < 12; iter++)
        {
            float mid = 0.5f * (lo + hi);
            var candidate = BevelCore(pos, faces, edgeList, mid, segments, profile);
            if (candidate.Why == null)
            {
                bestPlan = candidate;
                bestW = mid;
                lo = mid;
            }
            else hi = mid;
        }
        appliedWidth = bestW;
        clamped = true;
        return bestPlan;
    }

    static Rebuild BevelCore(IReadOnlyList<Vector3> pos, IReadOnlyList<int[]> faces, IEnumerable<(int A, int B)> edges,
        float width, int segments, float profile)
    {
        if (!float.IsFinite(width) || width <= 0) return Rebuild.Fail("width must be positive");
        if (segments < 1 || segments > 16) return Rebuild.Fail("use 1 to 16 segments");
        if (pos.Any(p => !Finite(p)) || faces.Any(f => f.Length < 3 || f.Distinct().Count() != f.Length || f.Any(v => v < 0 || v >= pos.Count)))
            return Rebuild.Fail("the mesh contains invalid points or faces");
        var edgeFaces = EdgeFaces(faces);
        var sel = edges.Select(e => Key(e.A, e.B)).ToHashSet();
        if (sel.Count == 0) return Rebuild.Fail("select edges with a face on each side");
        if (sel.Any(e => !edgeFaces.TryGetValue(e,out var fs) || fs.Count != 2)) return Rebuild.Fail("each selected edge needs a face on each side");
        if (sel.Any(e => e.Item1 < 0 || e.Item2 >= pos.Count || !Finite(pos[e.Item1]) || !Finite(pos[e.Item2]) || Vector3.DistanceSquared(pos[e.Item1],pos[e.Item2]) < 1e-16f))
            return Rebuild.Fail("a selected edge is invalid or too short");
        var normals = faces.Select(f => Newell(pos,f) is var n && n.LengthSquared() > 1e-20f ? Vector3.Normalize(n) : Vector3.Zero).ToArray();
        foreach (var edge in sel)
        {
            var sides = edgeFaces[edge];
            if (sides.Any(f => normals[f].LengthSquared() < .5f)) return Rebuild.Fail("a selected edge's face has no usable area");
            if (Vector3.Dot(normals[sides[0]],normals[sides[1]]) < -.99999f)
                return Rebuild.Fail("opposite-facing sheets cannot be inflated with edge rounding; give the shell depth first");
            int a = Array.FindIndex(faces[sides[0]], v => v == edge.Item1);
            int b = Array.FindIndex(faces[sides[1]], v => v == edge.Item1);
            if ((faces[sides[0]][(a+1)%faces[sides[0]].Length] == edge.Item2) == (faces[sides[1]][(b+1)%faces[sides[1]].Length] == edge.Item2))
                return Rebuild.Fail("faces beside a selected edge have inconsistent winding");
        }
        // Auto-skip coplanar diagonals when mixed with non-coplanar corner edges (e.g. box-selecting Boolean-triangulated plates).
        var coplanar = sel.Where(e => Vector3.Dot(normals[edgeFaces[e][0]], normals[edgeFaces[e][1]]) > 0.99999f).ToList();
        if (coplanar.Count > 0 && coplanar.Count < sel.Count)
            sel.ExceptWith(coplanar);

        float prof = float.IsFinite(profile) ? Math.Clamp(profile, 0f, 1f) : 0.5f;
        bool exactCircle = prof >= 0.495f && prof <= 0.505f;
        // At a right-angle corner with circular profile, bevel width and fillet radius coincide. Reuse the
        // exact cylinder/sphere junctions instead of bending strip ends toward the old corner.
        if (segments > 1 && exactCircle && sel.All(edge => Math.Abs(Vector3.Dot(normals[edgeFaces[edge][0]],normals[edgeFaces[edge][1]])) < 1e-5f))
            return EdgeFillet.Round(pos,faces,sel,width,segments);
        var pointFaces = new Dictionary<int, List<int>>();
        for (int f = 0; f < faces.Count; f++)
            foreach (int v in faces[f])
            {
                if (!pointFaces.TryGetValue(v, out var l)) pointFaces[v] = l = new();
                l.Add(f);
            }
        var points = new List<NewPoint>();
        // How each face's corner at a bevelled point changes: one point in its place (or two, cutting the corner off).
        var corner = new Dictionary<(int Face, int Point), int[]>();
        var endsAt = new HashSet<int>(); // points where a bevel ends inside the plate and the point stays
        int Add(Vector3 p, int from)
        {
            points.Add(new NewPoint(p, new[] { (from, 1f) }));
            return pos.Count + points.Count - 1;
        }
        Vector3 Slide(int u, int w) { var d = pos[w] - pos[u]; return pos[u] + Vector3.Normalize(d) * Math.Min(width, 0.45f * d.Length()); }

        foreach (int u in sel.SelectMany(e => new[] { e.Item1, e.Item2 }).Distinct())
        {
            var around = pointFaces[u];
            var parent = around.ToDictionary(f => f, f => f);
            int Find(int x)
            {
                int root=x; while(parent[root]!=root) root=parent[root];
                while(parent[x]!=x) { int next=parent[x]; parent[x]=root; x=next; }
                return root;
            }
            foreach (int f in around)
                foreach (int w in Beside(faces[f], u))
                    if (!sel.Contains(Key(u, w)))
                        foreach (int g in edgeFaces[Key(u, w)]) if (g != f && parent.ContainsKey(g)) parent[Find(g)] = Find(f);
            var sectors = around.GroupBy(Find).Select(g => g.ToList()).ToList();
            if (sectors.Count >= 2)
            {
                foreach (var sector in sectors)
                {
                    // Slide along the sector's own edge at u; with none (one face between two bevelled edges) go into
                    // the face along the bisector; with several, along their average.
                    var own = sector.SelectMany(f => Beside(faces[f], u)).Distinct().Where(w => !sel.Contains(Key(u, w))).ToList();
                    Vector3 p;
                    if (own.Count == 1) p = Slide(u, own[0]);
                    else if (own.Count == 0)
                    {
                        var ends = Beside(faces[sector[0]], u).ToArray();
                        Vector3 e1 = Vector3.Normalize(pos[ends[0]] - pos[u]), e2 = Vector3.Normalize(pos[ends[1]] - pos[u]);
                        float half = MathF.Acos(Math.Clamp(Vector3.Dot(e1, e2), -1f, 1f)) / 2;
                        p = pos[u] + Vector3.Normalize(e1 + e2) * (width / Math.Max(0.2f, MathF.Sin(half)));
                    }
                    else p = pos[u] + Vector3.Normalize(own.Aggregate(Vector3.Zero, (s, w) => s + Vector3.Normalize(pos[w] - pos[u]))) * width;
                    if (!Finite(p)) return Rebuild.Fail("the selected corner cannot be rounded safely");
                    foreach (int face in sector) foreach (int neighbour in Beside(faces[face],u))
                    {
                        var along = pos[neighbour]-pos[u];
                        if (along.LengthSquared() < 1e-16f || Vector3.Dot(p-pos[u],along)/along.LengthSquared() >= .49f)
                            return Rebuild.Fail("rounding is too large for the adjoining faces; use a smaller width");
                    }
                    int id = Add(p, u);
                    foreach (int f in sector) corner[(f, u)] = new[] { id };
                }
                continue;
            }
            // One bevelled edge ends here, inside the plate: new points on the two faces' other edges at u. The faces
            // either side take them in place of u; the faces beyond those edges get them added; u goes if nothing
            // else keeps it (a box corner).
            var e0 = sel.First(e => e.Item1 == u || e.Item2 == u);
            var sides = edgeFaces[e0];
            var edgeOf = new Dictionary<int, int>(); // face beside the bevel -> its other edge's far point at u
            var at = new Dictionary<int, int>();     // that far point -> the new point on the edge
            foreach (int f in sides)
            {
                int x = Beside(faces[f], u).First(w => Key(u, w) != e0);
                edgeOf[f] = x;
                if (!at.ContainsKey(x)) at[x] = Add(Slide(u, x), u);
                corner[(f, u)] = new[] { at[x] };
            }
            bool cutOff = false;
            foreach (int g in around.Where(g => !sides.Contains(g)))
            {
                // g's corner at u, between its two neighbours there: add the new point on each side it shares.
                int k = Array.IndexOf(faces[g], u);
                int before = faces[g][(k - 1 + faces[g].Length) % faces[g].Length], after = faces[g][(k + 1) % faces[g].Length];
                bool hasBefore = at.ContainsKey(before), hasAfter = at.ContainsKey(after);
                if (hasBefore && hasAfter) { corner[(g, u)] = new[] { at[before], at[after] }; cutOff = true; } // box corner: u is cut off
                else if (hasBefore) corner[(g, u)] = new[] { at[before], u };
                else if (hasAfter) corner[(g, u)] = new[] { u, at[after] };
            }
            // More faces round u than a box corner: u stays, and the strip's end runs through it (else a hole is left
            // between u and the two new points).
            if (!cutOff) endsAt.Add(u);
        }

        int[] Rebuilt(int f) => faces[f].SelectMany(v => corner.TryGetValue((f, v), out var r) ? r : new[] { v }).ToArray();
        var remove = corner.Keys.Select(k => k.Face).Distinct().ToList();
        var shapes = remove.Select(f => (Corners: Rebuilt(f), Source: f)).ToList();
        // A strip along each bevelled edge between its two faces' new corners (a point where the bevel ends in a cut).
        var capSides = new Dictionary<int, List<(int From, int To)>>();
        var curves = new Dictionary<(int, int), int[]>();
        Vector3 Position(int id) => id < pos.Count ? pos[id] : points[id - pos.Count].P;
        int[] Curve(int from, int to, int u)
        {
            var key = Key(from, to);
            if (!curves.TryGetValue(key, out var path))
            {
                var p = Position(key.Item1); var q = Position(key.Item2); var control = pos[u];
                var d1 = p - control; var d2 = q - control;
                float dot = Math.Clamp(Vector3.Dot(Vector3.Normalize(d1), Vector3.Normalize(d2)), -1f, 1f);
                // Rational quadratic fillet: exact circle at profile=0.5, superellipse bulge (>0.5),
                // flattened chord (0.25..0.5), or concave cove/flute (<0.25).
                float wCircle = MathF.Sqrt(Math.Clamp((1 - dot) / 2, 0.0001f, 1));
                Vector3 apex;
                float weight;
                if (exactCircle)
                {
                    apex = control;
                    weight = wCircle;
                }
                else if (prof > 0.505f)
                {
                    float tp = (prof - 0.5f) / 0.5f;
                    apex = control;
                    weight = wCircle + tp * tp * (4.0f - wCircle);
                }
                else if (prof >= 0.25f)
                {
                    apex = control;
                    weight = MathF.Max(0.01f, wCircle * ((prof - 0.25f) / 0.25f));
                }
                else
                {
                    var mid = (p + q) * 0.5f;
                    apex = mid + (mid - control) * ((0.25f - prof) / 0.25f);
                    weight = wCircle;
                }
                path = new int[segments + 1]; path[0] = key.Item1; path[^1] = key.Item2;
                for (int s = 1; s < segments; s++)
                {
                    float t = s / (float)segments, a = (1-t)*(1-t), b = 2*weight*t*(1-t), c = t*t;
                    path[s] = Add((a*p + b*apex + c*q) / (a+b+c), u);
                }
                curves[key] = path;
            }
            return from == key.Item1 ? path : path.Reverse().ToArray();
        }
        int Origin(int id) => id < pos.Count ? id : points[id - pos.Count].Blend[0].V;
        foreach (var e in sel)
        {
            var fs = edgeFaces[e];
            int f1 = SideIndex(faces[fs[0]], e) is int k0 && faces[fs[0]][k0] == e.Item1 ? fs[0] : fs[1];
            int f2 = fs[0] == f1 ? fs[1] : fs[0];
            int a = e.Item1, b = e.Item2; // f1 runs a -> b, f2 runs b -> a
            int[] At(int f, int v) => corner.TryGetValue((f, v), out var r) ? r : new[] { v };
            if (segments > 1)
            {
                var aa = At(f1,a); var ab = At(f2,a); var ba = At(f1,b); var bb = At(f2,b);
                if (new[] { aa, ab, ba, bb }.Any(c => c.Length != 1)) return Rebuild.Fail("this junction cannot be rounded");
                var ap = Curve(aa[0], ab[0], a); var bp = Curve(ba[0], bb[0], b);
                for (int s = 0; s < segments; s++)
                    shapes.Add((new[] { bp[s], ap[s], ap[s+1], bp[s+1] }, s * 2 < segments ? f1 : f2));
                foreach (var (u, path, reverse) in new[] { (a, ap, true), (b, bp, false) })
                {
                    if (endsAt.Contains(u))
                    {
                        AddPairedEndFan(pos, faces, u, pointFaces[u], path, reverse, Position, shapes);
                    }
                    else
                    {
                        for (int s = 0; s < segments; s++)
                        {
                            int p = reverse ? path[s+1] : path[s], q = reverse ? path[s] : path[s+1];
                            if (!capSides.TryGetValue(u, out var sides)) capSides[u] = sides = new();
                            sides.Add((p,q));
                        }
                    }
                }
                continue;
            }
            // f1 runs a -> b: the strip runs b -> a along f1's side and a -> b along f2's side.
            var strip = new List<int>();
            strip.AddRange(At(f1, b).Reverse());
            strip.AddRange(At(f1, a).Reverse());
            if (endsAt.Contains(a)) strip.Add(a);
            strip.AddRange(At(f2, a).Reverse());
            strip.AddRange(At(f2, b).Reverse());
            if (endsAt.Contains(b)) strip.Add(b);
            strip = strip.Where((v, i) => v != strip[(i + 1) % strip.Count]).Distinct().ToList();
            if (strip.Count < 3) continue;
            shapes.Add((strip.ToArray(), f1));
            for (int i = 0; i < strip.Count; i++)
            {
                int p = strip[i], q = strip[(i + 1) % strip.Count];
                if (p != q && Origin(p) == Origin(q) && (p >= pos.Count || q >= pos.Count))
                {
                    if (!capSides.TryGetValue(Origin(p), out var l)) capSides[Origin(p)] = l = new();
                    l.Add((q, p)); // the cap runs the other way along the strip's side
                }
            }
        }
        if (shapes.Count == remove.Count) return Rebuild.Fail("a single bevelled edge needs a corner or the plate's edge at one end");
        // End faces share the same arc vertices as the rounded strip, so no T-junctions are left behind.
        if (segments > 1)
            for (int i = 0; i < remove.Count; i++)
            {
                var (c, source) = shapes[i];
                var expanded = new List<int>();
                for (int k = 0; k < c.Length; k++)
                {
                    int a = c[k], b = c[(k+1)%c.Length]; expanded.Add(a);
                    if (curves.TryGetValue(Key(a,b), out var path))
                        expanded.AddRange((a == path[0] ? path : path.Reverse()).Skip(1).Take(path.Length-2));
                }
                shapes[i] = (expanded.ToArray(), source);
            }
        // Where three or more bevelled edges meet, a cap closes the corner.
        foreach (var (u, sidesAtU) in capSides.Where(c => c.Value.Count >= 3))
        {
            var chain = sidesAtU.GroupBy(s => s.From).ToDictionary(g => g.Key, g => g.First().To);
            var loop = new List<int> { sidesAtU[0].From };
            while (loop.Count <= sidesAtU.Count && chain.TryGetValue(loop[^1], out int to) && to != loop[0]) loop.Add(to);
            if (loop.Count == sidesAtU.Count)
            {
                if (segments == 1) shapes.Add((loop.ToArray(), pointFaces[u][0]));
                else if (TryBuildCurvedCornerGrid(pos, faces, normals, u, pointFaces[u], sel, loop, segments, Position, Add, corner, shapes))
                    continue;
                else
                {
                    // A curved multi-edge junction is not planar. A centre fan avoids the sliver
                    // ears made by projecting its near-tangent boundary onto one flat plate.
                    int centre = Add(loop.Aggregate(Vector3.Zero, (sum,v) => sum + Position(v)) / loop.Count, u);
                    for (int k = 0; k < loop.Count; k++)
                    {
                        int p = loop[k], q = loop[(k+1)%loop.Count];
                        var n = Vector3.Cross(Position(q)-Position(p), Position(centre)-Position(p));
                        int source = pointFaces[u].OrderByDescending(f => Vector3.Dot(n, Vector3.Normalize(Newell(pos, faces[f])))).First();
                        shapes.Add((new[] { p,q,centre },source));
                    }
                }
            }
        }
        // Faces that grew past four corners are filled with triangles and quads from their own points.
        var all = pos.Concat(points.Select(p => p.P)).ToList();
        var add = new List<NewFace>();
        foreach (var (c, source) in shapes)
        {
            if (c.Length <= 4) { add.Add(new NewFace(c, source)); continue; }
            var filled = Fill.Region(all, c.ToList(), new List<List<int>>(), Newell(all, c), null);
            if (filled.Count == 0) return Rebuild.Fail("a face around the bevel couldn't be rebuilt");
            add.AddRange(filled.Select(x => new NewFace(x, source)));
        }
        if (segments > 1)
            add = add.Select(face => face with { ReferenceArea = Math.Min(width*width,Newell(pos,faces[face.Source]).Length()) }).ToList();
        var result = new Rebuild(remove, add, points, null);
        string? problem = Check(pos,faces,result);
        return problem == null ? result : Rebuild.Fail("the rounding cannot fit these faces: " + problem);
    }

    /// Pairs consecutive arc segments `[p0, p1, p2, u]` into convex non-crossing quads at an `endsAt` corner,
    /// falling back to triangles when non-convex or when `steps` is odd.
    internal static void AddPairedEndFan(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        int u,
        IReadOnlyList<int> aroundU,
        int[] path,
        bool reverse,
        Func<int, Vector3> position,
        List<(int[] Corners, int Source)> shapes)
    {
        int steps = path.Length - 1;
        int PickSource(Vector3 n) => aroundU.OrderByDescending(f =>
            Vector3.Dot(n, Newell(pos, faces[f]) is var fn && fn.LengthSquared() > 1e-20f ? Vector3.Normalize(fn) : Vector3.Zero)).First();

        int s = 0;
        while (s < steps)
        {
            if (s + 1 < steps)
            {
                int p0 = reverse ? path[steps - s] : path[s];
                int p1 = reverse ? path[steps - s - 1] : path[s + 1];
                int p2 = reverse ? path[steps - s - 2] : path[s + 2];
                var v0 = position(p0); var v1 = position(p1); var v2 = position(p2); var vu = pos[u];
                var n1 = Vector3.Cross(v1 - v0, vu - v0);
                var n2 = Vector3.Cross(v2 - v1, vu - v1);
                float l1 = n1.Length(), l2 = n2.Length();
                var nQuad = n1 + n2;
                if (l1 > 1e-10f && l2 > 1e-10f && Vector3.Dot(n1, n2) > 0.05f * l1 * l2
                    && !SidesCross(v0, v1, v2, vu, nQuad)
                    && Vector3.Dot(Vector3.Cross(v1 - v0, v2 - v0), nQuad) > 0f
                    && Vector3.Dot(Vector3.Cross(v2 - v1, vu - v1), nQuad) > 0f)
                {
                    shapes.Add((new[] { p0, p1, p2, u }, PickSource(nQuad)));
                    s += 2;
                    continue;
                }
            }
            int pa = reverse ? path[steps - s] : path[s];
            int pb = reverse ? path[steps - s - 1] : path[s + 1];
            var nt = Vector3.Cross(position(pb) - position(pa), pos[u] - position(pa));
            shapes.Add((new[] { pa, pb, u }, PickSource(nt)));
            s++;
        }
    }

    /// Builds a symmetric dent-free `steps x steps` triangular Coons-patch grid for a 3-way curved corner
    /// (`around.Count == 3`, `boundary.Count == 3 * steps`, `steps >= 2`), lifting interior points smoothly
    /// along the 3 boundary arcs while clamping convex corners strictly inside the 3 original face half-spaces.
    internal static bool TryBuildCurvedCornerGrid(
        IReadOnlyList<Vector3> pos,
        IReadOnlyList<int[]> faces,
        IReadOnlyList<Vector3> normals,
        int u,
        IReadOnlyList<int> around,
        ISet<(int, int)> sel,
        IReadOnlyList<int> boundary,
        int steps,
        Func<int, Vector3> position,
        Func<Vector3, int, int> addPoint,
        IReadOnlyDictionary<(int Face, int Point), int[]> corner,
        List<(int[] Corners, int Source)> shapes)
    {
        if (steps < 2 || around.Count != 3 || boundary.Count != 3 * steps) return false;
        if (sel.Count(e => e.Item1 == u || e.Item2 == u) != 3) return false;

        var tangentPoints = around.Select(f => corner.TryGetValue((f, u), out var c) && c.Length == 1 ? c[0] : -1).ToArray();
        if (tangentPoints.Any(v => v < 0) || tangentPoints.Distinct().Count() != 3) return false;
        int start = -1;
        for (int i = 0; i < boundary.Count; i++)
            if (boundary[i] == tangentPoints[0]) { start = i; break; }
        if (start < 0) return false;

        var loop = new int[boundary.Count];
        for (int i = 0; i < boundary.Count; i++)
            loop[i] = boundary[(start + i) % boundary.Count];
        if (!tangentPoints.Contains(loop[steps]) || !tangentPoints.Contains(loop[2 * steps])) return false;

        var p0 = position(loop[0]);
        var p1 = position(loop[steps]);
        var p2 = position(loop[2 * steps]);

        // Determine if the original 3-face corner is convex (all 3 incident edges lie behind all 3 face planes).
        var neighbours = around.SelectMany(f => Beside(faces[f], u)).Distinct().ToArray();
        bool convexCorner = neighbours.Length == 3
            && around.All(f => neighbours.All(v => Vector3.Dot(normals[f], pos[v] - pos[u]) <= 1e-4f));

        Vector3 SampleArc(int arcStart, float t)
        {
            float f = Math.Clamp(t, 0f, 1f) * steps;
            int k0 = Math.Clamp((int)MathF.Floor(f), 0, steps);
            int k1 = Math.Min(steps, k0 + 1);
            float frac = f - k0;
            int v0 = loop[(arcStart + k0) % loop.Length];
            int v1 = loop[(arcStart + k1) % loop.Length];
            return Vector3.Lerp(position(v0), position(v1), frac);
        }

        var grid = new int[steps + 1, steps + 1];
        for (int i = 0; i <= steps; i++)
            for (int j = 0; j <= steps - i; j++)
            {
                if (j == 0) grid[i, j] = loop[i];
                else if (i + j == steps) grid[i, j] = loop[steps + j];
                else if (i == 0) grid[i, j] = loop[3 * steps - j];
                else
                {
                    float b = i / (float)steps, c = j / (float)steps, a = 1f - b - c;
                    var pLin = a * p0 + b * p1 + c * p2;
                    var d01 = SampleArc(0, b / (a + b)) - (a * p0 + b * p1) / (a + b);
                    var d12 = SampleArc(steps, c / (b + c)) - (b * p1 + c * p2) / (b + c);
                    var d20 = SampleArc(2 * steps, a / (c + a)) - (c * p2 + a * p0) / (c + a);
                    // Symmetric triangular Coons patch (w = 1 on all 3 boundaries, 8/9 at center -> matches exact sphere within 0.14%).
                    float w = 1f - 3f * a * b * c;
                    var pt = pLin + w * ((a + b) * d01 + (b + c) * d12 + (c + a) * d20);

                    // For convex corners, keep every interior grid point strictly inside the 3 original half-spaces (volume <= original).
                    if (convexCorner)
                    {
                        for (int pass = 0; pass < 3; pass++)
                        {
                            for (int fi = 0; fi < 3; fi++)
                            {
                                var fn = normals[around[fi]];
                                float over = Vector3.Dot(fn, pt - pos[u]);
                                if (over > 0f) pt -= fn * (over + 1e-6f);
                            }
                        }
                    }
                    grid[i, j] = addPoint(pt, u);
                }
            }

        void Triangle(int a, int b, int c)
        {
            var n = Vector3.Cross(position(b) - position(a), position(c) - position(a));
            int source = around.OrderByDescending(f => Vector3.Dot(n, normals[f])).First();
            shapes.Add((new[] { a, b, c }, source));
        }

        for (int i = 0; i < steps; i++)
            for (int j = 0; j < steps - i; j++)
            {
                Triangle(grid[i, j], grid[i + 1, j], grid[i, j + 1]);
                if (i + j < steps - 1) Triangle(grid[i + 1, j], grid[i + 1, j + 1], grid[i, j + 1]);
            }
        return true;
    }

    /// The two corners next to `u` in a face.
    static IEnumerable<int> Beside(int[] face, int u)
    {
        int k = Array.IndexOf(face, u);
        yield return face[(k + 1) % face.Length];
        yield return face[(k - 1 + face.Length) % face.Length];
    }

    // ---------- Proportional editing ----------

    /// For each point within `radius` of the moved ones: the moved points it follows and how much. A smooth falloff with
    /// the distance to the nearest moved point, shared between nearby moved points by inverse distance squared.
    public static Dictionary<int, (int[] Moved, float[] Weights)> Falloff(IReadOnlyList<Vector3> pos, ICollection<int> moved, float radius)
    {
        var result = new Dictionary<int, (int[], float[])>();
        if (radius <= 0) return result;
        var movers = moved.ToList();
        for (int v = 0; v < pos.Count; v++)
        {
            if (moved.Contains(v)) continue;
            var near = movers.Select(m => (M: m, D: Vector3.Distance(pos[v], pos[m]))).Where(x => x.D < radius).ToList();
            if (near.Count == 0) continue;
            float x = near.Min(n => n.D) / radius;
            float fall = 1 - x * x * (3 - 2 * x); // smooth: 1 at a moved point, 0 at the radius
            var inverse = near.Select(n => 1 / (n.D * n.D + 1e-8f)).ToArray();
            float sum = inverse.Sum();
            result[v] = (near.Select(n => n.M).ToArray(), inverse.Select(w => fall * w / sum).ToArray());
        }
        return result;
    }

    // ---------- Select linked flat faces ----------

    /// Faces joined to the seeds through shared edges, each within `maxAngle` degrees of the face it's reached from
    /// (Blender's Select Linked Flat Faces).
    public static HashSet<int> LinkedFlat(IReadOnlyList<Vector3> pos, IReadOnlyList<int[]> faces, IEnumerable<int> seeds, float maxAngle)
    {
        var edgeFaces = EdgeFaces(faces);
        float cos = MathF.Cos(maxAngle * MathF.PI / 180);
        var normals = faces.Select(f => Newell(pos, f) is var n && n.LengthSquared() > 0 ? Vector3.Normalize(n) : n).ToArray();
        var found = new HashSet<int>(seeds);
        var queue = new Queue<int>(found);
        while (queue.Count > 0)
        {
            int f = queue.Dequeue();
            for (int k = 0; k < faces[f].Length; k++)
                foreach (int g in edgeFaces[Key(faces[f][k], faces[f][(k + 1) % faces[f].Length])])
                    if (!found.Contains(g) && Vector3.Dot(normals[f], normals[g]) >= cos) { found.Add(g); queue.Enqueue(g); }
        }
        return found;
    }

    // ---------- Mirror ----------

    /// For each of `points`, the point nearest its mirrored position across x = 0 (the game's Mirror plane) within
    /// `tolerance` metres, if there is one: an exact twin beats a near one, whatever order they're found in. A point on
    /// the plane is its own twin.
    public static Dictionary<int, int> Twins(IReadOnlyList<Vector3> pos, IEnumerable<int> points, float tolerance) =>
        TwinCandidates(pos, points, tolerance).ToDictionary(kv => kv.Key, kv => kv.Value[0]);

    /// Every point within `tolerance` of each of `points`' mirrored positions, nearest first (ties: lower number first).
    /// Points with none are left out.
    public static Dictionary<int, List<int>> TwinCandidates(IReadOnlyList<Vector3> pos, IEnumerable<int> points, float tolerance)
    {
        float cell = Math.Max(tolerance, 1e-5f);
        (int, int, int) Cell(Vector3 p) => ((int)MathF.Round(p.X / cell), (int)MathF.Round(p.Y / cell), (int)MathF.Round(p.Z / cell));
        var grid = new Dictionary<(int, int, int), List<int>>();
        for (int v = 0; v < pos.Count; v++)
        {
            if (!grid.TryGetValue(Cell(pos[v]), out var here)) grid[Cell(pos[v])] = here = new();
            here.Add(v);
        }
        var twins = new Dictionary<int, List<int>>();
        foreach (int v in points)
        {
            var m = new Vector3(-pos[v].X, pos[v].Y, pos[v].Z);
            var (x, y, z) = Cell(m);
            var found = new List<(float Distance, int Point)>();
            for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) for (int dz = -1; dz <= 1; dz++)
                if (grid.TryGetValue((x + dx, y + dy, z + dz), out var near))
                    foreach (int w in near) if (Vector3.Distance(pos[w], m) is float d && d <= tolerance) found.Add((d, w));
            if (found.Count > 0) twins[v] = found.OrderBy(f => f.Distance).ThenBy(f => f.Point).Select(f => f.Point).ToList();
        }
        return twins;
    }

    // ---------- Bridge ----------

    /// Bridge (Blender's Bridge Edge Loops): two chains of selected edges (open, or closed loops) joined by a strip of
    /// quads with `cuts` rows of new points across it. `smooth` 0 runs straight across; above it, the strip leaves each
    /// chain the way the face there runs on and curves round into the other (1 is about round, like Blender's
    /// smoothness). The chains' points pair up in order, the second chain turned (and a loop started) where the strip
    /// is shortest, so it doesn't twist. Each chain runs along a
    /// plate's open edges (one face each) or loose edges, and both have as many points. With `twins` (Mirror on) the
    /// mirror image is bridged too, unless the bridge is its own mirror image.
    public static Rebuild Bridge(IReadOnlyList<Vector3> pos, IReadOnlyList<int[]> faces, IEnumerable<(int A, int B)> edges, int cuts, float smooth,
                                 IReadOnlyDictionary<int, int>? twins = null) =>
        BridgeLoft.BridgeEdgesLegacy(pos, faces, edges, cuts, smooth, twins);

    /// A run of selected edges: its points in order, and whether it closes on itself.
    public sealed record Chain(List<int> Points, bool Closed);

    /// The selected edges as chains; `why` says why they can't be (a point where they branch).
    public static List<Chain> Chains(IReadOnlyList<(int, int)> edges, out string? why)
    {
        why = null;
        var next = new Dictionary<int, List<int>>();
        foreach (var (a, b) in edges)
        {
            (next.TryGetValue(a, out var la) ? la : next[a] = new()).Add(b);
            (next.TryGetValue(b, out var lb) ? lb : next[b] = new()).Add(a);
        }
        if (next.Values.Any(l => l.Count > 2)) { why = "the selected edges branch at a point: select two plain chains of edges"; return new(); }
        var chains = new List<Chain>();
        var seen = new HashSet<int>();
        // Open chains from their ends first, then what's left is closed loops.
        foreach (int start in next.Keys.Where(v => next[v].Count == 1).Concat(next.Keys.Where(v => next[v].Count == 2)).ToList())
        {
            if (seen.Contains(start)) continue;
            var run = new List<int> { start };
            seen.Add(start);
            int at = start, from = -1;
            while (true)
            {
                int to = next[at].FirstOrDefault(w => w != from && !seen.Contains(w), -1);
                if (to < 0) break;
                run.Add(to);
                seen.Add(to);
                from = at;
                at = to;
            }
            bool closed = next[start].Count == 2 && next[at].Contains(start) && run.Count > 2;
            chains.Add(new Chain(run, closed));
        }
        return chains;
    }

    internal static Vector3 Middle(IReadOnlyList<Vector3> pos, IEnumerable<int> points)
    {
        var l = points.ToList();
        return l.Aggregate(Vector3.Zero, (s, v) => s + pos[v]) / Math.Max(1, l.Count);
    }

    /// The curve from `a` (leaving along `ta`) to `b` (arriving along `tb`) at `s` from 0 to 1 (cubic Hermite).
    internal static Vector3 Hermite(Vector3 a, Vector3 ta, Vector3 b, Vector3 tb, float s)
    {
        float s2 = s * s, s3 = s2 * s;
        return (2 * s3 - 3 * s2 + 1) * a + (s3 - 2 * s2 + s) * ta + (-2 * s3 + 3 * s2) * b + (s3 - s2) * tb;
    }

    /// How a direction turns carried along the curve `at` (s from 0 to 1), only as the curve turns, never about it: the
    /// turn so far at each of `parts` + 1 even steps of s (the first none). Null where the curve doubles back on itself
    /// (a cusp), which leaves no telling; no turn for a curve of no length.
    internal static Quaternion[]? Carry(Func<float, Vector3> at, int parts)
    {
        const int fine = 32; // samples per part
        var turns = new Quaternion[parts + 1];
        var turn = turns[0] = Quaternion.Identity;
        Vector3 last = at(0), was = Vector3.Zero;
        for (int k = 1; k <= parts * fine; k++)
        {
            var next = at(k / (float)(parts * fine));
            var step = next - last;
            last = next;
            if (step.LengthSquared() > 1e-14f)
            {
                step = Vector3.Normalize(step);
                if (was != Vector3.Zero)
                {
                    float cos = Vector3.Dot(was, step);
                    if (cos < 0) return null;
                    var axis = Vector3.Cross(was, step);
                    if (axis.LengthSquared() > 1e-12f) turn = Quaternion.Concatenate(turn, Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.Acos(Math.Min(cos, 1))));
                }
                was = step;
            }
            if (k % fine == 0) turns[k / fine] = turn;
        }
        return turns;
    }

    /// How much longer than the gap a bend's end directions must be to curve round evenly, like a circle's arc, when it
    /// turns `angle` radians in all: 1 running straight, 1.17 for a right angle, 2 for a U-turn (held at 4, ~240°).
    internal static float Roundness(float angle) =>
        angle < 1e-3f ? 1 : Math.Min(4, 2 * MathF.Tan(Math.Min(angle, 4.2f) / 4) / MathF.Sin(Math.Min(angle, 4.2f) / 2));

    // ---------- Circle ----------

    /// Circle (LoopTools' Circle): the points spread evenly round a true circle on their best-fit plane, round their
    /// middle, as far out as they are on average (or `radius`, if above 0). They keep their order round the middle, and
    /// the circle is turned to move them least. Empty if there are fewer than three, or they lie along a line.
    public static Dictionary<int, Vector3> Circle(IReadOnlyList<Vector3> pos, ICollection<int> points, float radius = 0, Vector3? normal = null, float flatten = 1f, float twistDegrees = 0f)
    {
        var result = new Dictionary<int, Vector3>();
        var list = points.Distinct().ToList();
        if (list.Count < 3) return result;
        var c = Middle(pos, list);
        var n = normal is { } given && given.LengthSquared() > 1e-12f ? Vector3.Normalize(given) : LeastSpread(pos, list, c);
        Vector3 Flat(Vector3 d) => d - n * Vector3.Dot(d, n);
        int far = list.OrderByDescending(v => Flat(pos[v] - c).LengthSquared()).First();
        if (Flat(pos[far] - c).LengthSquared() < 1e-12f) return result;
        var u = Vector3.Normalize(Flat(pos[far] - c));
        var w = Vector3.Cross(n, u);
        var angle = list.ToDictionary(v => v, v => Math.Atan2(Vector3.Dot(pos[v] - c, w), Vector3.Dot(pos[v] - c, u)));
        var order = list.OrderBy(v => angle[v]).ToList();
        int count = order.Count;
        // Along a line: the points, joined in turn, enclose next to nothing.
        double area = 0;
        for (int k = 0; k < count; k++)
        {
            Vector3 a = Flat(pos[order[k]] - c), b = Flat(pos[order[(k + 1) % count]] - c);
            area += Vector3.Dot(Vector3.Cross(a, b), n) / 2;
        }
        double spread = list.Average(v => Flat(pos[v] - c).Length());
        if (Math.Abs(area) < 0.05 * spread * spread) return result;
        float r = radius > 0 ? radius : (float)spread;
        // Evenly apart, each point as near its own turn as can be: the circle's start is the circular mean of offsets.
        double sx = 0, sy = 0;
        for (int k = 0; k < count; k++)
        {
            double off = angle[order[k]] - 2 * Math.PI * k / count;
            sx += Math.Cos(off);
            sy += Math.Sin(off);
        }
        double start = Math.Atan2(sy, sx) + twistDegrees * (Math.PI / 180.0);
        float keepNormal = 1f - Math.Clamp(flatten, 0f, 1f);
        for (int k = 0; k < count; k++)
        {
            int v = order[k];
            double a = start + 2 * Math.PI * k / count;
            float dn = keepNormal > 0f ? Vector3.Dot(pos[v] - c, n) * keepNormal : 0f;
            result[v] = c + r * ((float)Math.Cos(a) * u + (float)Math.Sin(a) * w) + n * dn;
        }
        return result;
    }

    // ---------- Fix mirror ----------

    public enum MirrorKeep { Halfway, Right, Left }

    /// Fix mirror: points that are nearly each other's mirror image (within `tolerance`) made exactly so, and points
    /// within it of the centre put on it, so the editor's Mirror pairs them again (it wants them to a fraction of a
    /// millimetre). `keep` says which side stays put (+x is the vehicle's right); Halfway moves both to meet. Starting
    /// from `points` (their partners anywhere). Also returns the points left with no mirror image: the two sides differ
    /// there (merged, split or filled on one side only).
    public static (Dictionary<int, Vector3> Moved, List<int> Unmatched) FixMirror(IReadOnlyList<Vector3> pos, IEnumerable<int> points, float tolerance, MirrorKeep keep)
    {
        var start = points.Distinct().ToList();
        var moved = new Dictionary<int, Vector3>();
        var unmatched = new List<int>();
        // Each candidate pair, closest first, so every point takes its best partner.
        var candidates = new List<(float D, int R, int L)>();
        var rights = pos.Select((p, i) => i).Where(i => pos[i].X > 0).ToList();
        var lefts = pos.Select((p, i) => i).Where(i => pos[i].X < 0).ToList();
        float cell = Math.Max(tolerance, 1e-5f);
        (int, int, int) Cell(Vector3 v) => ((int)MathF.Floor(v.X / cell), (int)MathF.Floor(v.Y / cell), (int)MathF.Floor(v.Z / cell));
        var grid = new Dictionary<(int, int, int), List<int>>();
        foreach (int l in lefts) (grid.TryGetValue(Cell(pos[l]), out var here) ? here : grid[Cell(pos[l])] = new()).Add(l);
        var wanted = start.ToHashSet();
        foreach (int r in rights)
        {
            var m = new Vector3(-pos[r].X, pos[r].Y, pos[r].Z);
            var (x, y, z) = Cell(m);
            for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) for (int dz = -1; dz <= 1; dz++)
                if (grid.TryGetValue((x + dx, y + dy, z + dz), out var near))
                    foreach (int l in near)
                        if ((wanted.Contains(r) || wanted.Contains(l)) && Vector3.Distance(pos[l], m) <= tolerance) candidates.Add((Vector3.Distance(pos[l], m), r, l));
        }
        var paired = new HashSet<int>();
        foreach (var (_, r, l) in candidates.OrderBy(c => c.D))
        {
            if (paired.Contains(r) || paired.Contains(l)) continue;
            paired.Add(r);
            paired.Add(l);
            Vector3 right = pos[r], left = pos[l];
            Vector3 meet = keep switch
            {
                MirrorKeep.Right => right,
                MirrorKeep.Left => new Vector3(-left.X, left.Y, left.Z),
                _ => new Vector3((right.X - left.X) / 2, (right.Y + left.Y) / 2, (right.Z + left.Z) / 2),
            };
            if (Vector3.DistanceSquared(meet, right) > 1e-14f) moved[r] = meet;
            var image = new Vector3(-meet.X, meet.Y, meet.Z);
            if (Vector3.DistanceSquared(image, left) > 1e-14f) moved[l] = image;
        }
        foreach (int v in start)
        {
            if (paired.Contains(v)) continue;
            if (Math.Abs(pos[v].X) <= tolerance) { if (pos[v].X != 0) moved[v] = new Vector3(0, pos[v].Y, pos[v].Z); }
            else unmatched.Add(v);
        }
        return (moved, unmatched);
    }

    // ---------- Merge points ----------

    /// Merge points into `keep` (the game's M, done again for the other side under Mirror): every face using them uses
    /// `keep` instead; a side between two of them goes, and a face left with under three corners goes too. The caller
    /// moves `keep` to where the merged point belongs. Refused if a face would be pinched (two of its corners merged
    /// that aren't next to each other).
    public static Rebuild MergePoints(IReadOnlyList<Vector3> pos, IReadOnlyList<int[]> faces, ICollection<int> points, int keep)
    {
        var merged = points.Append(keep).ToHashSet();
        if (merged.Count < 2) return Rebuild.Fail("select two or more points to merge");
        if (merged.Any(v => v < 0 || v >= pos.Count)) return Rebuild.Fail("select points on the current mesh");
        var remove = new List<int>();
        var add = new List<NewFace>();
        for (int f = 0; f < faces.Count; f++)
        {
            if (!faces[f].Any(merged.Contains)) continue;
            var mapped = faces[f].Select(v => merged.Contains(v) ? keep : v).ToArray();
            var corners = mapped.Where((v, k) => v != mapped[(k + 1) % mapped.Length]).ToArray();
            if (corners.Length == 0) corners = new[] { keep };
            if (corners.Distinct().Count() != corners.Length) return Rebuild.Fail("merging these would pinch a face (two of its corners that aren't next to each other)");
            remove.Add(f);
            if (corners.Length >= 3) add.Add(new NewFace(corners, f));
        }
        return new Rebuild(remove, add, new(), null);
    }

    // ---------- helpers ----------

    internal static Dictionary<(int, int), List<int>> EdgeFaces(IReadOnlyList<int[]> faces)
    {
        var map = new Dictionary<(int, int), List<int>>();
        for (int f = 0; f < faces.Count; f++)
            for (int k = 0; k < faces[f].Length; k++)
            {
                var key = Key(faces[f][k], faces[f][(k + 1) % faces[f].Length]);
                if (!map.TryGetValue(key, out var l)) map[key] = l = new();
                l.Add(f);
            }
        return map;
    }

    /// The corner starting the face's side along `edge`, or -1.
    static int SideIndex(int[] face, (int, int) edge)
    {
        for (int k = 0; k < face.Length; k++) if (Key(face[k], face[(k + 1) % face.Length]) == edge) return k;
        return -1;
    }

    internal static Vector3 Newell(IReadOnlyList<Vector3> pos, IReadOnlyList<int> loop)
    {
        var n = Vector3.Zero;
        if (loop.Count < 3) return n;
        var origin = pos[loop[0]];
        for (int k = 1; k+1 < loop.Count; k++) n += Vector3.Cross(pos[loop[k]]-origin, pos[loop[k+1]]-origin);
        return n;
    }

    static bool Finite(Vector3 p) => float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z);

    internal static (int, int) Key(int a, int b) => a < b ? (a, b) : (b, a);
}
