using System.Numerics;

namespace SprocketQoL;

/// Straight cuts propagate to opposite quad edges. Crossing cuts form a grid, never a triangulated fan.
public static class EdgeSubdivision
{
    public static MeshPlans.Rebuild Split(IReadOnlyList<Vector3> pos, IReadOnlyList<int[]> faces,
        IEnumerable<(int A,int B)> selected, int sections, ISet<int>? faceScope = null, bool keepNeighboursIntact = true)
    {
        if (sections < 2 || sections > 16) return MeshPlans.Rebuild.Fail("use 2 to 16 sections");
        if (pos.Any(p => !float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)) ||
            faces.Any(f => f.Length is not (3 or 4) || f.Distinct().Count() != f.Length || f.Any(v => v < 0 || v >= pos.Count)))
            return MeshPlans.Rebuild.Fail("the mesh contains invalid points or faces");
        if (faceScope != null && (faceScope.Count == 0 || faceScope.Any(f => f < 0 || f >= faces.Count)))
            return MeshPlans.Rebuild.Fail("select faces first");
        var uses = new Dictionary<(int,int),List<int>>();
        for (int f=0;f<faces.Count;f++)
            for (int k=0;k<faces[f].Length;k++)
            {
                var key=FaceMerge.Key(faces[f][k],faces[f][(k+1)%faces[f].Length]);
                if (!uses.TryGetValue(key,out var owners)) uses[key]=owners=new();
                owners.Add(f);
            }
        var edges=selected.Select(e=>FaceMerge.Key(e.A,e.B)).ToHashSet();
        if (edges.Count==0) return MeshPlans.Rebuild.Fail("select edges first");
        if (edges.Any(e=>!uses.ContainsKey(e))) return MeshPlans.Rebuild.Fail("select edges belonging to a face");
        if (faceScope != null && edges.Any(e => !uses[e].Any(faceScope.Contains)))
            return MeshPlans.Rebuild.Fail("select edges of the selected faces");
        var pending=new Queue<(int,int)>(edges);
        while (pending.TryDequeue(out var edge))
        {
            if (uses[edge].Count>2) return MeshPlans.Rebuild.Fail("a selected cut reaches an edge shared by more than two faces");
            foreach (int f in uses[edge])
            {
                if (faceScope != null && !faceScope.Contains(f)) continue;
                var c=faces[f];
                if (c.Length is not (3 or 4)) return MeshPlans.Rebuild.Fail("straight splits need triangle or quad faces");
                int k=Enumerable.Range(0,c.Length).First(i=>FaceMerge.Key(c[i],c[(i+1)%c.Length])==edge);
                // Triangles receive an even triangular grid so a cut never ends in a fan at their apex.
                foreach (int side in c.Length==4?new[]{(k+2)%4}:Enumerable.Range(0,3))
                {
                    var next=FaceMerge.Key(c[side],c[(side+1)%c.Length]);
                    if(edges.Add(next)) pending.Enqueue(next);
                }
            }
        }
        bool HasExternalNeighbour((int, int) edge) =>
            faceScope != null && keepNeighboursIntact && uses[edge].Any(nb => !faceScope.Contains(nb));

        var points=new List<MeshPlans.NewPoint>();
        var cuts=new Dictionary<(int,int),int[]>();
        int Add(Vector3 p,(int V,float W)[] blend)
        { int id=pos.Count+points.Count; points.Add(new(p,blend)); return id; }
        foreach(var (a,b) in edges.OrderBy(e=>e.Item1).ThenBy(e=>e.Item2))
        {
            if (HasExternalNeighbour((a, b))) continue; // leave shared boundary edges with unselected neighbours 100% intact
            if(Vector3.DistanceSquared(pos[a],pos[b])<1e-12f) return MeshPlans.Rebuild.Fail("an edge is too short to split");
            var path=new int[sections+1]; path[0]=a; path[^1]=b;
            for(int i=1;i<sections;i++)
            {
                float t=i/(float)sections;
                path[i]=Add(Vector3.Lerp(pos[a],pos[b],t),new[]{(a,1-t),(b,t)});
            }
            cuts[(a,b)]=path;
        }
        int OnEdge(int a,int b,int i,int count)
        {
            if(i==0) return a;
            if(i==count) return b;
            var key=FaceMerge.Key(a,b);
            return cuts[key][a==key.Item1?i:sections-i];
        }
        var remove=new List<int>(); var add=new List<MeshPlans.NewFace>();
        for(int f=0;f<faces.Count;f++)
        {
            var c=faces[f];
            bool Cut(int k)=>cuts.ContainsKey(FaceMerge.Key(c[k],c[(k+1)%c.Length]));
            bool Requested(int k)=>edges.Contains(FaceMerge.Key(c[k],c[(k+1)%c.Length]));
            if (faceScope != null && keepNeighboursIntact)
            {
                if (!faceScope.Contains(f)) continue;
                if (!Enumerable.Range(0, c.Length).Any(Requested)) continue;
            }
            else if (!Enumerable.Range(0, c.Length).Any(Cut)) continue;
            remove.Add(f);
            if (faceScope != null && !faceScope.Contains(f))
            {
                // Legacy neighbour-retriangulation path (only when keepNeighboursIntact == false).
                var boundary = new List<int>();
                var uvCorners = c.Length == 4
                    ? new[] { Vector3.Zero, Vector3.UnitX, new Vector3(1, 1, 0), Vector3.UnitY }
                    : new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY };
                var uv = new List<Vector3>();
                for (int k=0;k<c.Length;k++)
                {
                    int a=c[k], b=c[(k+1)%c.Length]; boundary.Add(a);
                    uv.Add(uvCorners[k]);
                    if (Cut(k)) for(int s=1;s<sections;s++)
                    {
                        boundary.Add(OnEdge(a,b,s,sections));
                        uv.Add(Vector3.Lerp(uvCorners[k], uvCorners[(k+1)%c.Length], s/(float)sections));
                    }
                }
                var normal = HoleRing.Normal(c.Select(v => pos[v]).ToList());
                bool convex = Enumerable.Range(0, c.Length).All(k =>
                    Vector3.Dot(Vector3.Cross(pos[c[(k+1)%c.Length]] - pos[c[k]],
                        pos[c[(k+2)%c.Length]] - pos[c[(k+1)%c.Length]]), normal) >= -1e-6f * normal.LengthSquared());
                var layout = convex ? uv : boundary.Select(v => v < pos.Count ? pos[v] : points[v-pos.Count].P).ToList();
                var filled = Fill.Region(layout, Enumerable.Range(0, boundary.Count).ToList(), new(), convex ? Vector3.UnitZ : normal, null);
                if (filled.Count == 0 || filled.Any(face => face.Length is not (3 or 4)))
                    return MeshPlans.Rebuild.Fail("a face beside the split couldn't be rebuilt as triangles or quads");
                add.AddRange(filled.Select(face => new MeshPlans.NewFace(face.Select(v => boundary[v]).ToArray(), f)));
                continue;
            }
            if (faceScope != null && keepNeighboursIntact && Enumerable.Range(0, c.Length).Any(k => Requested(k) && !Cut(k)))
            {
                // Split strictly INSIDE this selected face while keeping every edge shared with an unselected neighbour intact!
                if (!SplitFaceInteriorOnly(pos, c, f, sections, Requested, Cut, OnEdge, Add, add, out string? why))
                    return MeshPlans.Rebuild.Fail(why!);
                continue;
            }
            if(c.Length==4)
            {
                int nu=Cut(0)?sections:1, nv=Cut(1)?sections:1;
                var grid=new int[nu+1,nv+1];
                for(int j=0;j<=nv;j++) for(int i=0;i<=nu;i++)
                {
                    if(j==0) grid[i,j]=OnEdge(c[0],c[1],i,nu);
                    else if(j==nv) grid[i,j]=OnEdge(c[3],c[2],i,nu);
                    else if(i==0) grid[i,j]=OnEdge(c[0],c[3],j,nv);
                    else if(i==nu) grid[i,j]=OnEdge(c[1],c[2],j,nv);
                    else
                    {
                        float u=i/(float)nu,v=j/(float)nv;
                        float a=(1-u)*(1-v),b=u*(1-v),d=(1-u)*v,e=u*v;
                        grid[i,j]=Add(a*pos[c[0]]+b*pos[c[1]]+e*pos[c[2]]+d*pos[c[3]],
                            new[]{(c[0],a),(c[1],b),(c[2],e),(c[3],d)});
                    }
                }
                for(int j=0;j<nv;j++) for(int i=0;i<nu;i++)
                    add.Add(new(new[]{grid[i,j],grid[i+1,j],grid[i+1,j+1],grid[i,j+1]},f));
            }
            else
            {
                int n=sections; var grid=new int[n+1,n+1];
                for(int j=0;j<=n;j++) for(int i=0;i+j<=n;i++)
                {
                    if(j==0) grid[i,j]=OnEdge(c[0],c[1],i,n);
                    else if(i==0) grid[i,j]=OnEdge(c[0],c[2],j,n);
                    else if(i+j==n) grid[i,j]=OnEdge(c[1],c[2],j,n);
                    else
                    {
                        float u=i/(float)n,v=j/(float)n;
                        grid[i,j]=Add((1-u-v)*pos[c[0]]+u*pos[c[1]]+v*pos[c[2]],new[]{(c[0],1-u-v),(c[1],u),(c[2],v)});
                    }
                }
                for(int j=0;j<n;j++) for(int i=0;i+j<n;i++)
                {
                    add.Add(new(new[]{grid[i,j],grid[i+1,j],grid[i,j+1]},f));
                    if(i+j<n-1) add.Add(new(new[]{grid[i+1,j],grid[i+1,j+1],grid[i,j+1]},f));
                }
            }
        }
        return new(remove,add,points,null);
    }

    /// Subdivides a selected quad or triangle strictly inside its own footprint when one or more of its
    /// split edges are shared with unselected neighbours: those shared boundary edges stay 100% untouched
    /// (zero neighbours modified or triangulated) while clean interior strips/cells fill the face.
    static bool SplitFaceInteriorOnly(
        IReadOnlyList<Vector3> pos,
        int[] c,
        int faceIndex,
        int sections,
        Func<int, bool> requested,
        Func<int, bool> cut,
        Func<int, int, int, int, int> onEdge,
        Func<Vector3, (int V, float W)[], int> addPoint,
        List<MeshPlans.NewFace> add,
        out string? why)
    {
        why = null;
        if (c.Length == 3)
        {
            // Triangle: add a small inset inner triangle subdivided by `sections` or clean 1-ring frame.
            // Keep all 3 outer edges untouched when they are shared; subdivide open/internal edges normally.
            float margin = Math.Clamp(0.18f / MathF.Sqrt(sections), 0.08f, 0.22f);
            Vector3 Bary(float w0, float w1, float w2) => w0 * pos[c[0]] + w1 * pos[c[1]] + w2 * pos[c[2]];
            int[] inner = new int[3];
            for (int k = 0; k < 3; k++)
            {
                float wSelf = 1f - 2f * margin;
                float wOther = margin;
                float w0 = k == 0 ? wSelf : wOther;
                float w1 = k == 1 ? wSelf : wOther;
                float w2 = k == 2 ? wSelf : wOther;
                inner[k] = addPoint(Bary(w0, w1, w2), new[] { (c[0], w0), (c[1], w1), (c[2], w2) });
            }
            // Outer border quads/tris connecting untouched outer edges to inner triangle
            for (int k = 0; k < 3; k++)
            {
                int next = (k + 1) % 3;
                if (cut(k))
                {
                    int midPrev = c[k];
                    for (int s = 1; s <= sections; s++)
                    {
                        int cur = onEdge(c[k], c[next], s, sections);
                        if (s == 1) add.Add(new(new[] { midPrev, cur, inner[k] }, faceIndex));
                        else if (s == sections)
                        {
                            add.Add(new(new[] { midPrev, cur, inner[next] }, faceIndex));
                            add.Add(new(new[] { midPrev, inner[next], inner[k] }, faceIndex));
                        }
                        else add.Add(new(new[] { midPrev, cur, inner[k] }, faceIndex));
                        midPrev = cur;
                    }
                }
                else
                {
                    add.Add(new(new[] { c[k], c[next], inner[next], inner[k] }, faceIndex));
                }
            }
            // Subdivide inner triangle into sections x sections triangular grid
            Vector3 P0 = Bary(1f - 2f * margin, margin, margin);
            Vector3 P1 = Bary(margin, 1f - 2f * margin, margin);
            Vector3 P2 = Bary(margin, margin, 1f - 2f * margin);
            var triGrid = new int[sections + 1, sections + 1];
            for (int j = 0; j <= sections; j++)
                for (int i = 0; i + j <= sections; i++)
                {
                    if (i == 0 && j == 0) triGrid[i, j] = inner[0];
                    else if (i == sections && j == 0) triGrid[i, j] = inner[1];
                    else if (i == 0 && j == sections) triGrid[i, j] = inner[2];
                    else
                    {
                        float u = i / (float)sections, v = j / (float)sections, w = 1f - u - v;
                        Vector3 pt = w * P0 + u * P1 + v * P2;
                        float b0 = w * (1f - 2f * margin) + (u + v) * margin;
                        float b1 = u * (1f - 2f * margin) + (w + v) * margin;
                        float b2 = v * (1f - 2f * margin) + (w + u) * margin;
                        triGrid[i, j] = addPoint(pt, new[] { (c[0], b0), (c[1], b1), (c[2], b2) });
                    }
                }
            for (int j = 0; j < sections; j++)
                for (int i = 0; i + j < sections; i++)
                {
                    add.Add(new(new[] { triGrid[i, j], triGrid[i + 1, j], triGrid[i, j + 1] }, faceIndex));
                    if (i + j < sections - 1)
                        add.Add(new(new[] { triGrid[i + 1, j], triGrid[i + 1, j + 1], triGrid[i, j + 1] }, faceIndex));
                }
            return true;
        }

        // Quad [c0, c1, c2, c3]:
        // Rotate locally if only direction B (sides 1 & 3) is requested so the primary split axis is always U (sides 0 & 2).
        bool cutU = requested(0) || requested(2);
        bool cutV = requested(1) || requested(3);
        int rot = (!cutU && cutV) ? 1 : 0;
        int V(int k) => c[(k + rot) % 4];
        bool IsCut(int k) => cut((k + rot) % 4);
        bool IsReq(int k) => requested((k + rot) % 4);

        Vector3 Bilinear(float u, float v, out (int V, float W)[] blend)
        {
            float a = (1f - u) * (1f - v), b = u * (1f - v), e = u * v, d = (1f - u) * v;
            blend = new[] { (V(0), a), (V(1), b), (V(2), e), (V(3), d) };
            return a * pos[V(0)] + b * pos[V(1)] + e * pos[V(2)] + d * pos[V(3)];
        }

        // Side 0 = bottom (V0->V1), Side 1 = right (V1->V2), Side 2 = top (V2->V3), Side 3 = left (V3->V0).
        int nu = (IsReq(0) || IsReq(2)) ? sections : 1;
        int nv = (IsReq(1) || IsReq(3)) ? sections : 1;

        // For each side that is requested to split but kept intact (shared with an unselected neighbour),
        // inset the interior split row slightly away from that boundary edge so the boundary edge stays 1 single intact edge!
        bool capBottom = nu > 1 && !IsCut(0);
        bool capTop = nu > 1 && !IsCut(2);
        bool capRight = nv > 1 && !IsCut(1);
        bool capLeft = nv > 1 && !IsCut(3);

        float marginV = Math.Clamp(0.12f, 0.06f, 0.2f);
        float marginU = Math.Clamp(0.12f, 0.06f, 0.2f);

        float vStart = capBottom ? marginV : 0f;
        float vEnd = capTop ? 1f - marginV : 1f;
        float uStart = capLeft ? marginU : 0f;
        float uEnd = capRight ? 1f - marginU : 1f;

        var grid = new int[nu + 1, nv + 1];
        for (int j = 0; j <= nv; j++)
        {
            float v = vStart + (vEnd - vStart) * (j / (float)nv);
            for (int i = 0; i <= nu; i++)
            {
                float u = uStart + (uEnd - uStart) * (i / (float)nu);

                // Reuse outer corners whenever they coincide with the quad corners (0,0), (nu,0), (nu,nv), (0,nv).
                if (i == 0 && j == 0 && !capBottom && !capLeft) { grid[i, j] = V(0); continue; }
                if (i == nu && j == 0 && !capBottom && !capRight) { grid[i, j] = V(1); continue; }
                if (i == nu && j == nv && !capTop && !capRight) { grid[i, j] = V(2); continue; }
                if (i == 0 && j == nv && !capTop && !capLeft) { grid[i, j] = V(3); continue; }

                // Reuse subdivided boundary vertices on sides that WERE cut (open boundary or shared inside faceScope).
                if (j == 0 && !capBottom && IsCut(0) && !capLeft && !capRight) { grid[i, j] = onEdge(V(0), V(1), i, nu); continue; }
                if (j == nv && !capTop && IsCut(2) && !capLeft && !capRight) { grid[i, j] = onEdge(V(3), V(2), i, nu); continue; }
                if (i == 0 && !capLeft && IsCut(3) && !capBottom && !capTop) { grid[i, j] = onEdge(V(0), V(3), j, nv); continue; }
                if (i == nu && !capRight && IsCut(1) && !capBottom && !capTop) { grid[i, j] = onEdge(V(1), V(2), j, nv); continue; }

                // When only one axis is capped (e.g., capBottom/capTop with nv == 1 and no capLeft/capRight),
                // keep the endpoints (i=0 and i=nu) pinned directly to the original corners V0..V3 so left/right edges stay intact!
                if (nv == 1 && !capLeft && !capRight)
                {
                    if (i == 0 && j == 0) { grid[i, j] = V(0); continue; }
                    if (i == nu && j == 0) { grid[i, j] = V(1); continue; }
                    if (i == nu && j == nv) { grid[i, j] = V(2); continue; }
                    if (i == 0 && j == nv) { grid[i, j] = V(3); continue; }
                }

                var pt = Bilinear(u, v, out var blend);
                grid[i, j] = addPoint(pt, blend);
            }
        }

        // Emit the interior nu x nv quad strips!
        for (int j = 0; j < nv; j++)
            for (int i = 0; i < nu; i++)
                add.Add(new(new[] { grid[i, j], grid[i + 1, j], grid[i + 1, j + 1], grid[i, j + 1] }, faceIndex));

        // Helper to fan-cap a single untouched boundary edge (a -> b) to an interior chain [p0..pk].
        // When a == p0 and b == pk (typical 1-axis split), emits triangles from a and b cleanly across the middle with zero slivers!
        // When a != p0 or b != pk (2-axis split where grid corners are strictly inset), includes the corner triangles cleanly.
        void EmitBoundaryCap(int a, int b, int[] innerChain)
        {
            int k = innerChain.Length - 1; // >= 2
            int mid = k / 2;
            for (int i = 0; i < mid; i++)
                if (innerChain[i] != a && innerChain[i + 1] != a)
                    add.Add(new(new[] { a, innerChain[i + 1], innerChain[i] }, faceIndex));
            add.Add(new(new[] { a, b, innerChain[mid] }, faceIndex));
            for (int i = mid; i < k; i++)
                if (innerChain[i] != b && innerChain[i + 1] != b)
                    add.Add(new(new[] { b, innerChain[i + 1], innerChain[i] }, faceIndex));
        }

        if (capBottom)
            EmitBoundaryCap(V(0), V(1), Enumerable.Range(0, nu + 1).Select(i => grid[i, 0]).ToArray());
        if (capTop)
            EmitBoundaryCap(V(2), V(3), Enumerable.Range(0, nu + 1).Select(i => grid[nu - i, nv]).ToArray());
        if (capRight)
            EmitBoundaryCap(V(1), V(2), Enumerable.Range(0, nv + 1).Select(j => grid[nu, j]).ToArray());
        if (capLeft)
            EmitBoundaryCap(V(3), V(0), Enumerable.Range(0, nv + 1).Select(j => grid[0, nv - j]).ToArray());
        return true;
    }
}
