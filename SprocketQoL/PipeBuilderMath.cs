using System.Numerics;

namespace SprocketQoL;

/// Pure-C# (System.Numerics, zero UnityEngine dependency) geometry synthesis engine for
/// Pipe, Exhaust & Cable Studio 2.0.
/// Supports 8 cross-section profiles, 3 path interpolation modes, 7 end treatments,
/// multi-branch T-junctions / exhaust manifolds, parallel-transport twist-free frames,
/// closed-loop holonomy cancellation, inner-bend anti-kink clamping, fittings, and MirrorX.
public static class PipeBuilderMath
{
    public enum PipeProfileKind
    {
        Round = 0,
        HollowExhaust = 1,
        BoxDuct = 2,
        DProfileTrim = 3,
        CorrugatedHose = 4,
        TwistedTowCable = 5,
        FinnedPipe = 6,
        ChannelAngleBar = 7,
    }

    public enum PipePathMode
    {
        MandrelBent = 0,
        SmoothSpline = 1,
        CatenarySag = 2,
        SharpMiter = 3,
    }

    public enum PipeEndStyle
    {
        FlatCap = 0,
        HollowBore = 1,
        RoundedDome = 2,
        SlashCut45 = 3,
        FlaredBell = 4,
        BoltedFlange = 5,
        TowEyeLoop = 6,
    }

    public sealed record PipeNode(Vector3 Position, float RadiusScale = 1f, Vector3? SurfaceNormal = null);

    public sealed record PipeBranch(List<int> NodeIndices, bool Closed = false);

    public sealed record PipeSettings(
        PipeProfileKind Profile = PipeProfileKind.Round,
        PipePathMode PathMode = PipePathMode.SmoothSpline,
        PipeEndStyle StartEnd = PipeEndStyle.FlatCap,
        PipeEndStyle EndEnd = PipeEndStyle.FlatCap,
        float DiameterMeters = 0.05f,
        int Sides = 10,
        float AspectRatio = 1f,
        float BendRadiusMeters = 0.06f,
        int SpanSegments = 6,
        float SagMeters = 0f,
        float WallThicknessMeters = 0.005f,
        float BoreDepthMeters = 0.08f,
        float CorrugationPitchMeters = 0.025f,
        float CorrugationDepth = 0.22f,
        float SlashAngleDeg = 45f,
        float ProfileRotDeg = 0f,
        int ClampCount = 0,
        bool EndFlanges = false,
        bool JunctionCollars = true,
        bool MirrorX = false);

    public sealed record PipeBuildResult(
        List<Vector3> Vertices,
        List<int[]> Faces,
        HashSet<(int A, int B)> HardEdges,
        int RecommendedPlateThickMm,
        float RecommendedSmoothAngle,
        List<List<Vector3>> SampledSpines,
        string Summary,
        string? Error = null);

    static (int, int) EdgeKey(int a, int b) => a < b ? (a, b) : (b, a);

    /// Clamps PlateMesh inward backing thickness so closed pipes and double-walled hollow exhausts/channels
    /// never self-intersect when Sprocket thickens plates inward.
    public static int ComputeSafeBackingThicknessMm(PipeSettings settings, float minRadiusScale)
    {
        float safeScale = float.IsFinite(minRadiusScale) ? Math.Clamp(minRadiusScale, 0.1f, 10f) : 1f;
        float diamMm = float.IsFinite(settings.DiameterMeters) ? MathF.Max(4f, settings.DiameterMeters * 1000f) : 50f;
        float minRadiusMm = diamMm * 0.5f * safeScale;
        bool doubleWalled = settings.Profile is PipeProfileKind.HollowExhaust or PipeProfileKind.ChannelAngleBar
                            || settings.StartEnd == PipeEndStyle.HollowBore
                            || settings.EndEnd == PipeEndStyle.HollowBore;
        if (doubleWalled)
        {
            float wallMm = float.IsFinite(settings.WallThicknessMeters) ? MathF.Max(1f, settings.WallThicknessMeters * 1000f) : 5f;
            int maxWall = Math.Clamp((int)MathF.Floor(wallMm * 0.35f), 1, 2);
            int maxRad = Math.Max(1, (int)MathF.Floor(minRadiusMm * 0.42f));
            return Math.Min(maxWall, maxRad);
        }
        return Math.Clamp((int)MathF.Floor(minRadiusMm * 0.42f), 1, 20);
    }

    /// Samples a single branch spine according to MandrelBent, SmoothSpline (centripetal Catmull-Rom), or CatenarySag.
    public static List<Vector3> SampleBranchSpine(
        IReadOnlyList<PipeNode> nodes,
        PipeBranch branch,
        PipeSettings settings,
        out List<float> radiusScales,
        out List<Vector3?> surfaceNormals,
        Func<Vector3, Vector3>? antiClipPush = null)
    {
        radiusScales = new List<float>();
        surfaceNormals = new List<Vector3?>();
        var rawPts = new List<Vector3>();
        var rawScales = new List<float>();
        var rawNorms = new List<Vector3?>();

        if (branch.NodeIndices == null || branch.NodeIndices.Count < 2) return rawPts;
        foreach (int idx in branch.NodeIndices)
        {
            if ((uint)idx >= (uint)nodes.Count) continue;
            var nd = nodes[idx];
            if (!IsFinite(nd.Position)) continue;
            if (rawPts.Count > 0 && Vector3.DistanceSquared(rawPts[^1], nd.Position) < 1e-10f) continue;
            rawPts.Add(nd.Position);
            rawScales.Add(float.IsFinite(nd.RadiusScale) ? Math.Clamp(nd.RadiusScale, 0.15f, 5f) : 1f);
            rawNorms.Add(nd.SurfaceNormal is { } sn && sn.LengthSquared() > 1e-8f ? Vector3.Normalize(sn) : null);
        }
        bool closed = branch.Closed && rawPts.Count >= 3;
        if (closed && Vector3.DistanceSquared(rawPts[0], rawPts[^1]) < 1e-10f)
        {
            rawPts.RemoveAt(rawPts.Count - 1);
            rawScales.RemoveAt(rawScales.Count - 1);
            rawNorms.RemoveAt(rawNorms.Count - 1);
            if (rawPts.Count < 3) closed = false;
        }
        if (rawPts.Count < 2) return new List<Vector3>();

        int spanSegs = Math.Clamp(settings.SpanSegments, 2, 24);
        var outPts = new List<Vector3>();
        var outScales = new List<float>();
        var outNorms = new List<Vector3?>();

        void Emit(Vector3 p, float sc, Vector3? sn)
        {
            if (outPts.Count > 0 && Vector3.DistanceSquared(outPts[^1], p) < 1e-10f) return;
            outPts.Add(p);
            outScales.Add(sc);
            outNorms.Add(sn);
        }

        static Vector3? BlendNormal(Vector3? a, Vector3? b, float t)
        {
            if (a == null && b == null) return null;
            if (a == null) return b;
            if (b == null) return a;
            var v = Vector3.Lerp(a.Value, b.Value, t);
            return v.LengthSquared() > 1e-8f ? Vector3.Normalize(v) : a;
        }

        if (settings.PathMode == PipePathMode.SharpMiter)
        {
            for (int i = 0; i < rawPts.Count; i++)
                Emit(rawPts[i], rawScales[i], rawNorms[i]);
        }
        else if (settings.PathMode == PipePathMode.MandrelBent)
        {
            int n = rawPts.Count;
            float baseRadius = MathF.Max(0.002f, (float.IsFinite(settings.DiameterMeters) ? settings.DiameterMeters : 0.05f) * 0.5f);
            float aspect = float.IsFinite(settings.AspectRatio) ? Math.Clamp(settings.AspectRatio, 0.25f, 4f) : 1f;
            float bendReq = float.IsFinite(settings.BendRadiusMeters) ? MathF.Max(0f, settings.BendRadiusMeters) : 0.06f;
            if (!closed) Emit(rawPts[0], rawScales[0], rawNorms[0]);

            int firstCorner = closed ? 0 : 1;
            int lastCorner = closed ? n - 1 : n - 2;
            for (int i = firstCorner; i <= lastCorner; i++)
            {
                int iPrev = (i - 1 + n) % n;
                int iNext = (i + 1) % n;
                var prev = rawPts[iPrev];
                var curr = rawPts[i];
                var next = rawPts[iNext];
                var vPrev = prev - curr;
                var vNext = next - curr;
                float lPrev = vPrev.Length(), lNext = vNext.Length();
                if (lPrev > 1e-5f && lNext > 1e-5f)
                {
                    var dPrev = vPrev / lPrev;
                    var dNext = vNext / lNext;
                    var uIn = -dPrev;
                    var uOut = dNext;
                    float theta = MathF.Acos(Math.Clamp(Vector3.Dot(uIn, uOut), -1f, 1f));
                    float thetaDeg = theta * (180f / MathF.PI);
                    if (thetaDeg > 1f && thetaDeg < 178f)
                    {
                        float rLocal = baseRadius * rawScales[i];
                        float rEff = MathF.Max(bendReq, 1.15f * rLocal * MathF.Max(1f, aspect));
                        float halfTan = MathF.Tan(theta * 0.5f);
                        float tMax = 0.48f * MathF.Min(lPrev, lNext);
                        float rArc = MathF.Min(rEff, tMax / MathF.Max(1e-4f, halfTan));
                        float trim = rArc * halfTan;
                        var bisec = dPrev + dNext;
                        if (trim > 1e-4f && rArc > 1e-4f && bisec.LengthSquared() > 1e-10f)
                        {
                            bisec = Vector3.Normalize(bisec);
                            var pIn = curr + dPrev * trim;
                            var pOut = curr + dNext * trim;
                            float centerDist = rArc / MathF.Max(1e-4f, MathF.Cos(theta * 0.5f));
                            var arcCenter = curr + bisec * centerDist;
                            var rVec0 = pIn - arcCenter;
                            var rVec1 = pOut - arcCenter;
                            var uArc = Vector3.Normalize(rVec0);
                            var vRaw = rVec1 - uArc * Vector3.Dot(rVec1, uArc);
                            if (vRaw.LengthSquared() > 1e-10f)
                            {
                                var vArc = Vector3.Normalize(vRaw);
                                float sIn = Lerp(rawScales[i], rawScales[iPrev], trim / lPrev);
                                float sOut = Lerp(rawScales[i], rawScales[iNext], trim / lNext);
                                var nIn = BlendNormal(rawNorms[i], rawNorms[iPrev], trim / lPrev);
                                var nOut = BlendNormal(rawNorms[i], rawNorms[iNext], trim / lNext);
                                int arcSteps = Math.Max(spanSegs, (int)MathF.Ceiling(thetaDeg / 12f));
                                for (int k = 0; k <= arcSteps; k++)
                                {
                                    float frac = k / (float)arcSteps;
                                    float ang = theta * frac;
                                    var pt = arcCenter + (uArc * MathF.Cos(ang) + vArc * MathF.Sin(ang)) * rArc;
                                    Emit(pt, Lerp(sIn, sOut, frac), BlendNormal(nIn, nOut, frac));
                                }
                                continue;
                            }
                        }
                    }
                }
                Emit(curr, rawScales[i], rawNorms[i]);
            }
            if (!closed) Emit(rawPts[^1], rawScales[^1], rawNorms[^1]);
        }
        else
        {
            // Centripetal Catmull-Rom (alpha = 0.5f) for SmoothSpline & CatenarySag
            int n = rawPts.Count;
            int spanCount = closed ? n : n - 1;
            float sag = settings.PathMode == PipePathMode.CatenarySag && float.IsFinite(settings.SagMeters) ? settings.SagMeters : 0f;

            Vector3 GetPt(int idx)
            {
                if (closed) return rawPts[(idx % n + n) % n];
                if (idx < 0) return 2f * rawPts[0] - rawPts[1];
                if (idx >= n) return 2f * rawPts[n - 1] - rawPts[n - 2];
                return rawPts[idx];
            }

            for (int sp = 0; sp < spanCount; sp++)
            {
                int i0 = sp, i1 = (sp + 1) % n;
                var p0 = GetPt(sp - 1);
                var p1 = GetPt(sp);
                var p2 = GetPt(sp + 1);
                var p3 = GetPt(sp + 2);
                int startK = sp == 0 ? 0 : 1;
                int endK = (closed && sp == spanCount - 1) ? spanSegs - 1 : spanSegs;
                for (int k = startK; k <= endK; k++)
                {
                    float t = k / (float)spanSegs;
                    var pt = settings.PathMode == PipePathMode.CatenarySag && n == 2
                        ? Vector3.Lerp(p1, p2, t)
                        : EvalCentripetalCatmullRom(p0, p1, p2, p3, t);
                    if (MathF.Abs(sag) > 1e-5f)
                        pt -= Vector3.UnitY * (sag * 4f * t * (1f - t));
                    Emit(pt, Lerp(rawScales[i0], rawScales[i1], t), BlendNormal(rawNorms[i0], rawNorms[i1], t));
                }
            }
        }

        if (closed && outPts.Count > 2 && Vector3.DistanceSquared(outPts[0], outPts[^1]) < 1e-10f)
        {
            outPts.RemoveAt(outPts.Count - 1);
            outScales.RemoveAt(outScales.Count - 1);
            outNorms.RemoveAt(outNorms.Count - 1);
        }

        if (antiClipPush != null)
        {
            for (int i = 0; i < outPts.Count; i++)
            {
                var pushed = antiClipPush(outPts[i]);
                if (IsFinite(pushed)) outPts[i] = pushed;
            }
        }

        radiusScales = outScales;
        surfaceNormals = outNorms;
        return outPts;
    }

    static Vector3 EvalCentripetalCatmullRom(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float u)
    {
        static float Knot(float prev, Vector3 a, Vector3 b) => prev + MathF.Sqrt(MathF.Max(1e-6f, Vector3.Distance(a, b)));
        float t0 = 0f;
        float t1 = Knot(t0, p0, p1);
        float t2 = Knot(t1, p1, p2);
        float t3 = Knot(t2, p2, p3);
        float t = t1 + (t2 - t1) * u;

        static Vector3 SafeLerp(Vector3 a, Vector3 b, float ta, float tb, float tv)
        {
            float den = tb - ta;
            return MathF.Abs(den) < 1e-6f ? a : ((tb - tv) / den) * a + ((tv - ta) / den) * b;
        }
        var a1 = SafeLerp(p0, p1, t0, t1, t);
        var a2 = SafeLerp(p1, p2, t1, t2, t);
        var a3 = SafeLerp(p2, p3, t2, t3, t);
        var b1 = SafeLerp(a1, a2, t0, t2, t);
        var b2 = SafeLerp(a2, a3, t1, t3, t);
        return SafeLerp(b1, b2, t1, t2, t);
    }

    /// Builds a complete multi-branch pipe / exhaust / cable mesh with hard edges, end treatments, fittings, and optional MirrorX.
    public static PipeBuildResult Build(
        IReadOnlyList<PipeNode> nodes,
        IReadOnlyList<PipeBranch> branches,
        PipeSettings settings,
        Func<Vector3, Vector3>? antiClipPush = null)
    {
        if (nodes == null || nodes.Count < 2 || branches == null || branches.Count == 0)
            return Fail("Pipe needs at least 2 nodes and 1 branch.");

        float baseRadius = MathF.Max(0.002f, (float.IsFinite(settings.DiameterMeters) ? settings.DiameterMeters : 0.05f) * 0.5f);
        float aspect = float.IsFinite(settings.AspectRatio) ? Math.Clamp(settings.AspectRatio, 0.25f, 4f) : 1f;
        float wall = float.IsFinite(settings.WallThicknessMeters) ? Math.Clamp(settings.WallThicknessMeters, 0.0015f, baseRadius * 0.65f) : 0.005f;
        float boreDepth = float.IsFinite(settings.BoreDepthMeters) ? Math.Clamp(settings.BoreDepthMeters, 0.01f, 0.5f) : 0.08f;
        float rotRad = (float.IsFinite(settings.ProfileRotDeg) ? settings.ProfileRotDeg : 0f) * (MathF.PI / 180f);

        var verts = new List<Vector3>();
        var rawFaces = new List<int[]>();
        var hardEdges = new HashSet<(int A, int B)>();
        var sampledSpines = new List<List<Vector3>>();
        float minScaleSeen = float.MaxValue;

        // Track node incident degree across branches for JunctionCollars.
        var nodeDegree = new Dictionary<int, int>();
        foreach (var br in branches)
        {
            if (br.NodeIndices == null) continue;
            int cnt = br.NodeIndices.Count;
            for (int i = 0; i < cnt; i++)
            {
                int id = br.NodeIndices[i];
                int inc = (i > 0 || br.Closed ? 1 : 0) + (i + 1 < cnt || br.Closed ? 1 : 0);
                nodeDegree[id] = nodeDegree.GetValueOrDefault(id) + inc;
            }
        }

        var (prof2D, profHard) = BuildProfile2D(settings, aspect, wall / baseRadius);
        int profCount = prof2D.Length;

        foreach (var branch in branches)
        {
            var spine = SampleBranchSpine(nodes, branch, settings, out var scales, out var sNorms, antiClipPush);
            if (spine.Count < 2) continue;
            bool closed = branch.Closed && spine.Count >= 3;

            // Resample spine for CorrugatedHose so alternating peak/valley rings follow CorrugationPitchMeters.
            if (settings.Profile == PipeProfileKind.CorrugatedHose)
                ResampleSpineForCorrugation(ref spine, ref scales, ref sNorms, closed, settings);

            sampledSpines.Add(spine);
            foreach (float sc in scales) if (sc < minScaleSeen) minScaleSeen = sc;

            // Compute arc lengths & parallel-transport frames with closed-loop holonomy twist cancellation.
            int rc = spine.Count;
            var arcLen = new float[rc];
            for (int i = 1; i < rc; i++) arcLen[i] = arcLen[i - 1] + Vector3.Distance(spine[i - 1], spine[i]);
            float totalLen = arcLen[^1] + (closed ? Vector3.Distance(spine[^1], spine[0]) : 0f);
            if (totalLen < 1e-5f) continue;

            var tangents = ComputeTangents(spine, closed);
            ComputeParallelTransportFrames(spine, tangents, sNorms, arcLen, totalLen, closed, rotRad, out var normals, out var binormals);

            // Emit swept rings with 3D bend-plane bisector miter compensation (preserving perpendicular width 1.00x).
            var ringStarts = new int[rc];
            float corrDepth = Math.Clamp(settings.CorrugationDepth, 0.04f, 0.45f);
            float helixPitch = MathF.Max(0.01f, 3.2f * baseRadius * 2f);
            float maxMiter = settings.PathMode == PipePathMode.SharpMiter ? 2.0f : 1.42f;

            for (int i = 0; i < rc; i++)
            {
                float rLocal = baseRadius * scales[i];
                if (settings.Profile == PipeProfileKind.CorrugatedHose)
                    rLocal *= (i & 1) == 0 ? (1f + corrDepth) : (1f - corrDepth);

                float twistAngle = settings.Profile == PipeProfileKind.TwistedTowCable
                    ? (arcLen[i] / helixPitch) * MathF.PI * 2f : 0f;
                float ct = MathF.Cos(twistAngle), st = MathF.Sin(twistAngle);
                var nAxis = normals[i] * ct + binormals[i] * st;
                var bAxis = -normals[i] * st + binormals[i] * ct;

                // 3D bend-plane bisector miter compensation: stretches ONLY the bend-plane component by 1/cos(dTheta/2).
                Vector3 bPlane = Vector3.Zero;
                float miterScale = 1f;
                if (closed || (i > 0 && i + 1 < rc))
                {
                    int iPrev = (i - 1 + rc) % rc;
                    int iNext = (i + 1) % rc;
                    var vIn = spine[i] - spine[iPrev];
                    var vOut = spine[iNext] - spine[i];
                    float lIn = vIn.Length(), lOut = vOut.Length();
                    if (lIn > 1e-5f && lOut > 1e-5f)
                    {
                        var uIn = vIn / lIn;
                        var uOut = vOut / lOut;
                        float dTheta = MathF.Acos(Math.Clamp(Vector3.Dot(uIn, uOut), -1f, 1f));
                        if (dTheta > 1e-3f)
                        {
                            var turnVec = uOut - uIn;
                            turnVec -= tangents[i] * Vector3.Dot(turnVec, tangents[i]);
                            if (turnVec.LengthSquared() > 1e-10f)
                            {
                                bPlane = Vector3.Normalize(turnVec);
                                miterScale = MathF.Min(1f / MathF.Max(0.45f, MathF.Cos(dTheta * 0.5f)), maxMiter);
                            }
                        }
                    }
                }

                // Slash-cut miter offset on start/end ring if requested.
                float slashTan = 0f;
                if (!closed && ((i == 0 && settings.StartEnd == PipeEndStyle.SlashCut45) || (i == rc - 1 && settings.EndEnd == PipeEndStyle.SlashCut45)))
                {
                    float sDeg = Math.Clamp(settings.SlashAngleDeg, 5f, 65f);
                    slashTan = MathF.Tan(sDeg * (MathF.PI / 180f));
                }

                ringStarts[i] = verts.Count;
                for (int k = 0; k < profCount; k++)
                {
                    var off = nAxis * (prof2D[k].X * rLocal) + bAxis * (prof2D[k].Y * rLocal);
                    if (miterScale > 1.0001f)
                    {
                        float proj = Vector3.Dot(off, bPlane);
                        off += bPlane * (proj * (miterScale - 1f));
                    }
                    if (slashTan > 0f)
                    {
                        float adjLen = i == 0 ? Vector3.Distance(spine[0], spine[1]) : Vector3.Distance(spine[^1], spine[^2]);
                        float shift = Math.Clamp(prof2D[k].X * rLocal * slashTan, -adjLen * 0.42f, adjLen * 0.42f);
                        off += tangents[i] * (i == 0 ? -shift : shift);
                    }
                    verts.Add(spine[i] + off);
                }
            }

            // SharpMiter: mark all circumferential profile edges around every interior/closed corner ring as Hard.
            if (settings.PathMode == PipePathMode.SharpMiter)
            {
                int firstMiter = closed ? 0 : 1;
                int lastMiter = closed ? rc - 1 : rc - 2;
                for (int i = firstMiter; i <= lastMiter; i++)
                {
                    int r0 = ringStarts[i];
                    for (int k = 0; k < profCount; k++)
                        hardEdges.Add(EdgeKey(r0 + k, r0 + (k + 1) % profCount));
                }
            }

            // Longitudinal ring non-crossing projection (open & closed loops): eliminates backward-crossing inner quads
            // on extreme hairpin bends WITHOUT shrinking radial wall thickness (multi-pass until crossing-free).
            int segCount = closed ? rc : rc - 1;
            for (int pass = 0; pass < 12; pass++)
            {
                bool anyFixed = false;
                for (int i = 0; i < segCount; i++)
                {
                    int iNext = (i + 1) % rc;
                    var segVec = spine[iNext] - spine[i];
                    float segLen = segVec.Length();
                    if (segLen < 1e-6f) continue;
                    var segT = segVec / segLen;
                    int r0 = ringStarts[i];
                    int r1 = ringStarts[iNext];
                    for (int k = 0; k < profCount; k++)
                    {
                        int v0 = r0 + k, v1 = r1 + k;
                        if (Vector3.Dot(verts[v1] - verts[v0], segT) < 0f)
                        {
                            var avg = 0.5f * (verts[v0] + verts[v1]);
                            verts[v0] = avg - segT * 1e-4f;
                            verts[v1] = avg + segT * 1e-4f;
                            anyFixed = true;
                        }
                    }
                }
                if (!anyFixed) break;
            }

            // Connect rings into outward-wound quads (Cross(b-a, d-a) points outward).
            for (int i = 0; i < segCount; i++)
            {
                int r0 = ringStarts[i];
                int r1 = ringStarts[(i + 1) % rc];
                for (int k = 0; k < profCount; k++)
                {
                    int nk = (k + 1) % profCount;
                    int a = r0 + k, b = r0 + nk, c = r1 + nk, d = r1 + k;
                    rawFaces.Add(new[] { a, b, c, d });
                    if (profHard[k]) hardEdges.Add(EdgeKey(a, d));
                }
            }

            // Cooling fins for FinnedPipe profile.
            if (settings.Profile == PipeProfileKind.FinnedPipe && totalLen > 0.04f)
            {
                float finPitch = MathF.Max(0.015f, settings.CorrugationPitchMeters);
                int finCount = Math.Clamp((int)MathF.Floor(totalLen / finPitch) - 1, 2, 24);
                float finThick = MathF.Min(finPitch * 0.28f, baseRadius * 0.35f);
                for (int fi = 1; fi <= finCount; fi++)
                {
                    float frac = fi / (float)(finCount + 1);
                    SampleFrameAt(spine, tangents, normals, binormals, scales, arcLen, totalLen, frac,
                        out var fc, out var ft, out var fn, out var fb, out float fsc);
                    AppendCollar(verts, rawFaces, hardEdges, fc, ft, fn, fb, baseRadius * fsc * 0.98f, baseRadius * fsc * 1.48f, finThick, Math.Clamp(settings.Sides, 6, 18));
                }
            }

            // Mounting strap clamps along spine.
            int clamps = Math.Clamp(settings.ClampCount, 0, 12);
            if (clamps > 0 && totalLen > 0.04f)
            {
                float clampW = MathF.Max(0.012f, MathF.Min(baseRadius * 0.7f, totalLen / (clamps * 4f)));
                for (int ci = 0; ci < clamps; ci++)
                {
                    float frac = (ci + 1f) / (clamps + 1f);
                    SampleFrameAt(spine, tangents, normals, binormals, scales, arcLen, totalLen, frac,
                        out var cc, out var ct, out var cn, out var cb, out float csc);
                    AppendCollar(verts, rawFaces, hardEdges, cc, ct, cn, cb, baseRadius * csc * 0.98f, baseRadius * csc * 1.18f, clampW, Math.Clamp(settings.Sides, 8, 18));
                }
            }

            // End flanges near open ends.
            if (!closed && settings.EndFlanges && totalLen > 0.04f)
            {
                foreach (float frac in new[] { 0.04f, 0.96f })
                {
                    SampleFrameAt(spine, tangents, normals, binormals, scales, arcLen, totalLen, frac,
                        out var fc, out var ft, out var fn, out var fb, out float fsc);
                    AppendCollar(verts, rawFaces, hardEdges, fc, ft, fn, fb, baseRadius * fsc * 0.98f, baseRadius * fsc * 1.38f, MathF.Max(0.010f, baseRadius * 0.35f), Math.Clamp(settings.Sides, 8, 18));
                }
            }

            // Open-end treatments (7 styles + HollowExhaust default bore).
            if (!closed)
            {
                var startStyle = settings.Profile == PipeProfileKind.HollowExhaust && settings.StartEnd == PipeEndStyle.FlatCap
                    ? PipeEndStyle.HollowBore : settings.StartEnd;
                var endStyle = settings.Profile == PipeProfileKind.HollowExhaust && settings.EndEnd == PipeEndStyle.FlatCap
                    ? PipeEndStyle.HollowBore : settings.EndEnd;

                ApplyEndStyle(verts, rawFaces, hardEdges, ringStarts[0], profCount, prof2D,
                    spine[0], -tangents[0], normals[0], binormals[0], baseRadius * scales[0], wall, boreDepth, startStyle, isStart: true);
                ApplyEndStyle(verts, rawFaces, hardEdges, ringStarts[^1], profCount, prof2D,
                    spine[^1], tangents[^1], normals[^1], binormals[^1], baseRadius * scales[^1], wall, boreDepth, endStyle, isStart: false);
            }
        }

        // Welded junction sleeve collars at shared multi-branch nodes (degree >= 3).
        if (settings.JunctionCollars)
        {
            foreach (var (nodeIdx, deg) in nodeDegree)
            {
                if (deg < 3 || (uint)nodeIdx >= (uint)nodes.Count) continue;
                var nd = nodes[nodeIdx];
                float rJunc = baseRadius * Math.Clamp(nd.RadiusScale, 0.2f, 5f) * 1.18f;
                AppendJunctionSphere(verts, rawFaces, nd.Position, rJunc, latSegs: 6, lonSegs: 10);
            }
        }

        // MirrorX: add -X mirrored copy with reversed face winding so outward normals are preserved!
        if (settings.MirrorX && verts.Count > 0)
        {
            int vOff = verts.Count;
            int fCount = rawFaces.Count;
            for (int i = 0; i < vOff; i++)
                verts.Add(new Vector3(-verts[i].X, verts[i].Y, verts[i].Z));
            for (int i = 0; i < fCount; i++)
            {
                var f = rawFaces[i];
                var mf = new int[f.Length];
                for (int k = 0; k < f.Length; k++)
                    mf[k] = f[f.Length - 1 - k] + vOff;
                rawFaces.Add(mf);
            }
            var mirroredHard = new List<(int, int)>(hardEdges.Count);
            foreach (var (a, b) in hardEdges)
                mirroredHard.Add(EdgeKey(a + vOff, b + vOff));
            foreach (var e in mirroredHard) hardEdges.Add(e);
        }

        // Validate every face against MeshPlans.ZeroNormal (3 or 4 corners strictly).
        var validFaces = new List<int[]>(rawFaces.Count);
        foreach (var f in rawFaces)
        {
            if (f.Length < 3 || f.Length > 4) continue;
            bool ok = true;
            for (int k = 0; k < f.Length; k++)
                if ((uint)f[k] >= (uint)verts.Count || !IsFinite(verts[f[k]])) { ok = false; break; }
            if (!ok) continue;
            if (MeshPlans.ZeroNormal(verts[f[0]], verts[f[1]], verts[f[2]])) continue;
            if (f.Length == 4 && MeshPlans.ZeroNormal(verts[f[0]], verts[f[2]], verts[f[3]]))
            {
                validFaces.Add(new[] { f[0], f[1], f[2] });
                continue;
            }
            validFaces.Add(f);
        }

        if (validFaces.Count == 0)
            return Fail("Pipe geometry collapsed; increase diameter or node spacing.");

        int safeThick = ComputeSafeBackingThicknessMm(settings, minScaleSeen < float.MaxValue ? minScaleSeen : 1f);
        float smoothAngle = settings.Profile is PipeProfileKind.BoxDuct or PipeProfileKind.ChannelAngleBar ? 35f : 60f;
        string summary = $"{settings.Profile} ({settings.DiameterMeters * 1000f:0} mm, {validFaces.Count} faces, {safeThick} mm backing)";
        return new PipeBuildResult(verts, validFaces, hardEdges, safeThick, smoothAngle, sampledSpines, summary);
    }

    static PipeBuildResult Fail(string err) =>
        new(new List<Vector3>(), new List<int[]>(), new HashSet<(int, int)>(), 1, 60f, new List<List<Vector3>>(), err, err);

    static (Vector2[] Pts, bool[] Hard) BuildProfile2D(PipeSettings s, float aspect, float wallFrac)
    {
        switch (s.Profile)
        {
            case PipeProfileKind.BoxDuct:
            {
                float hw = aspect, hh = 1f;
                if (s.Sides <= 6)
                {
                    var pts = new[] { new Vector2(-hw, -hh), new Vector2(hw, -hh), new Vector2(hw, hh), new Vector2(-hw, hh) };
                    return (pts, new[] { true, true, true, true });
                }
                float b = 0.14f;
                var bpts = new[]
                {
                    new Vector2(-hw + b * hw, -hh), new Vector2(hw - b * hw, -hh),
                    new Vector2(hw, -hh + b * hh),  new Vector2(hw, hh - b * hh),
                    new Vector2(hw - b * hw, hh),   new Vector2(-hw + b * hw, hh),
                    new Vector2(-hw, hh - b * hh),  new Vector2(-hw, -hh + b * hh),
                };
                return (bpts, new[] { true, true, true, true, true, true, true, true });
            }
            case PipeProfileKind.DProfileTrim:
            {
                int domeSegs = Math.Clamp(s.Sides, 4, 16);
                var list = new List<Vector2>(domeSegs + 2);
                var hard = new List<bool>(domeSegs + 2);
                // Flat back at X = -0.55, curved dome on +X side (aligned with SurfaceNormal).
                for (int i = 0; i <= domeSegs; i++)
                {
                    float a = -MathF.PI * 0.5f + MathF.PI * (i / (float)domeSegs);
                    list.Add(new Vector2(-0.55f + 1.55f * MathF.Cos(a), MathF.Sin(a) * aspect));
                    hard.Add(i == 0 || i == domeSegs);
                }
                return (list.ToArray(), hard.ToArray());
            }
            case PipeProfileKind.TwistedTowCable:
            {
                int segs = Math.Clamp(Math.Max(12, s.Sides), 12, 24);
                var pts = new Vector2[segs];
                var hard = new bool[segs];
                for (int i = 0; i < segs; i++)
                {
                    float a = i * (2f * MathF.PI / segs);
                    float r = 1f + 0.14f * MathF.Cos(6f * a);
                    pts[i] = new Vector2(MathF.Cos(a) * r, MathF.Sin(a) * r);
                }
                return (pts, hard);
            }
            case PipeProfileKind.ChannelAngleBar:
            {
                float hw = aspect, hh = 1f;
                float wt = Math.Clamp(wallFrac, 0.16f, 0.45f);
                // Thick-walled U-channel structural bar (8 vertices, all sharp corners).
                var pts = new[]
                {
                    new Vector2(-hw, -hh),
                    new Vector2( hw, -hh),
                    new Vector2( hw,  hh),
                    new Vector2( hw - wt * hw, hh),
                    new Vector2( hw - wt * hw, -hh + wt * hh),
                    new Vector2(-hw + wt * hw, -hh + wt * hh),
                    new Vector2(-hw + wt * hw,  hh),
                    new Vector2(-hw,  hh),
                };
                return (pts, new[] { true, true, true, true, true, true, true, true });
            }
            default:
            {
                int segs = Math.Clamp(s.Sides, 4, 24);
                var pts = new Vector2[segs];
                var hard = new bool[segs];
                for (int i = 0; i < segs; i++)
                {
                    float a = i * (2f * MathF.PI / segs);
                    pts[i] = new Vector2(MathF.Cos(a) * aspect, MathF.Sin(a));
                }
                return (pts, hard);
            }
        }
    }

    static void ResampleSpineForCorrugation(
        ref List<Vector3> spine, ref List<float> scales, ref List<Vector3?> norms, bool closed, PipeSettings s)
    {
        int n = spine.Count;
        var arc = new float[n];
        for (int i = 1; i < n; i++) arc[i] = arc[i - 1] + Vector3.Distance(spine[i - 1], spine[i]);
        float total = arc[^1] + (closed ? Vector3.Distance(spine[^1], spine[0]) : 0f);
        if (total < 1e-4f) return;

        float halfPitch = MathF.Max(0.005f, (float.IsFinite(s.CorrugationPitchMeters) ? s.CorrugationPitchMeters : 0.025f) * 0.5f);
        int targetCount = Math.Clamp((int)MathF.Round(total / halfPitch) + 1, 6, 64);
        if (closed && (targetCount & 1) == 1) targetCount++;

        var nSpine = new List<Vector3>(targetCount);
        var nScales = new List<float>(targetCount);
        var nNorms = new List<Vector3?>(targetCount);

        for (int i = 0; i < targetCount; i++)
        {
            float d = closed ? (i / (float)targetCount) * total : (i / (float)(targetCount - 1)) * total;
            int seg = 0;
            while (seg + 1 < n && arc[seg + 1] < d) seg++;
            int next = (seg + 1) % n;
            float segLen = seg + 1 < n ? arc[seg + 1] - arc[seg] : Vector3.Distance(spine[^1], spine[0]);
            float u = segLen > 1e-6f ? Math.Clamp((d - arc[seg]) / segLen, 0f, 1f) : 0f;
            nSpine.Add(Vector3.Lerp(spine[seg], spine[next], u));
            nScales.Add(Lerp(scales[seg], scales[next], u));
            nNorms.Add(norms[seg] ?? norms[next]);
        }
        spine = nSpine;
        scales = nScales;
        norms = nNorms;
    }

    static Vector3[] ComputeTangents(List<Vector3> spine, bool closed)
    {
        int n = spine.Count;
        var tang = new Vector3[n];
        for (int i = 0; i < n; i++)
        {
            Vector3 d;
            if (closed) d = spine[(i + 1) % n] - spine[(i - 1 + n) % n];
            else if (i == 0) d = spine[1] - spine[0];
            else if (i == n - 1) d = spine[n - 1] - spine[n - 2];
            else d = spine[i + 1] - spine[i - 1];
            tang[i] = d.LengthSquared() > 1e-10f ? Vector3.Normalize(d) : Vector3.UnitZ;
        }
        return tang;
    }

    static void ComputeParallelTransportFrames(
        List<Vector3> spine, Vector3[] tangents, List<Vector3?> sNorms, float[] arcLen, float totalLen,
        bool closed, float rotRad, out Vector3[] normals, out Vector3[] binormals)
    {
        int n = spine.Count;
        normals = new Vector3[n];
        binormals = new Vector3[n];

        var t0 = tangents[0];
        Vector3 n0;
        if (sNorms[0] is { } sn)
        {
            n0 = sn - t0 * Vector3.Dot(sn, t0);
            if (n0.LengthSquared() < 1e-6f) n0 = FallbackPerp(t0);
            else n0 = Vector3.Normalize(n0);
        }
        else n0 = FallbackPerp(t0);

        normals[0] = n0;
        binormals[0] = Vector3.Normalize(Vector3.Cross(t0, n0));

        for (int i = 1; i < n; i++)
        {
            var prevT = tangents[i - 1];
            var curT = tangents[i];
            var prevN = normals[i - 1];
            var nextN = TransportVector(prevN, prevT, curT);
            nextN -= curT * Vector3.Dot(nextN, curT);
            nextN = nextN.LengthSquared() > 1e-8f ? Vector3.Normalize(nextN) : FallbackPerp(curT);
            normals[i] = nextN;
            binormals[i] = Vector3.Normalize(Vector3.Cross(curT, nextN));
        }

        // Closed-loop holonomy twist cancellation so ring (n-1) -> ring 0 welds with 0 deg seam twist!
        if (closed && totalLen > 1e-5f)
        {
            var endN = TransportVector(normals[^1], tangents[^1], tangents[0]);
            endN -= tangents[0] * Vector3.Dot(endN, tangents[0]);
            if (endN.LengthSquared() > 1e-8f)
            {
                endN = Vector3.Normalize(endN);
                float sinA = Vector3.Dot(Vector3.Cross(normals[0], endN), tangents[0]);
                float cosA = Math.Clamp(Vector3.Dot(normals[0], endN), -1f, 1f);
                float deltaTheta = MathF.Atan2(sinA, cosA);
                if (MathF.Abs(deltaTheta) > 1e-5f)
                {
                    for (int i = 1; i < n; i++)
                    {
                        float corr = -deltaTheta * (arcLen[i] / totalLen);
                        float c = MathF.Cos(corr), s = MathF.Sin(corr);
                        var nn = normals[i] * c + binormals[i] * s;
                        var nb = -normals[i] * s + binormals[i] * c;
                        normals[i] = Vector3.Normalize(nn);
                        binormals[i] = Vector3.Normalize(nb);
                    }
                }
            }
        }

        if (MathF.Abs(rotRad) > 1e-5f)
        {
            float c = MathF.Cos(rotRad), s = MathF.Sin(rotRad);
            for (int i = 0; i < n; i++)
            {
                var nn = normals[i] * c + binormals[i] * s;
                var nb = -normals[i] * s + binormals[i] * c;
                normals[i] = nn;
                binormals[i] = nb;
            }
        }
    }

    static Vector3 TransportVector(Vector3 v, Vector3 fromT, Vector3 toT)
    {
        var axis = Vector3.Cross(fromT, toT);
        float s = axis.Length();
        if (s < 1e-6f) return v;
        float angle = MathF.Atan2(s, Math.Clamp(Vector3.Dot(fromT, toT), -1f, 1f));
        return Vector3.Transform(v, Quaternion.CreateFromAxisAngle(axis / s, angle));
    }

    static Vector3 FallbackPerp(Vector3 t)
    {
        var up = MathF.Abs(Vector3.Dot(t, Vector3.UnitY)) > 0.92f ? Vector3.UnitX : Vector3.UnitY;
        return Vector3.Normalize(Vector3.Cross(up, t));
    }

    static void SampleFrameAt(
        List<Vector3> spine, Vector3[] tangents, Vector3[] normals, Vector3[] binormals, List<float> scales,
        float[] arcLen, float totalLen, float frac,
        out Vector3 pos, out Vector3 t, out Vector3 n, out Vector3 b, out float sc)
    {
        float target = Math.Clamp(frac, 0f, 1f) * arcLen[^1];
        int i = 0;
        while (i + 1 < spine.Count && arcLen[i + 1] < target) i++;
        int j = Math.Min(spine.Count - 1, i + 1);
        float len = arcLen[j] - arcLen[i];
        float u = len > 1e-6f ? Math.Clamp((target - arcLen[i]) / len, 0f, 1f) : 0f;
        pos = Vector3.Lerp(spine[i], spine[j], u);
        t = Vector3.Normalize(Vector3.Lerp(tangents[i], tangents[j], u));
        n = Vector3.Lerp(normals[i], normals[j], u);
        n -= t * Vector3.Dot(n, t);
        n = n.LengthSquared() > 1e-8f ? Vector3.Normalize(n) : FallbackPerp(t);
        b = Vector3.Normalize(Vector3.Cross(t, n));
        sc = Lerp(scales[i], scales[j], u);
    }

    static void ApplyEndStyle(
        List<Vector3> verts, List<int[]> faces, HashSet<(int, int)> hardEdges,
        int rimStart, int profCount, Vector2[] prof2D,
        Vector3 center, Vector3 outDir, Vector3 nAxis, Vector3 bAxis,
        float radius, float wall, float boreDepth, PipeEndStyle style, bool isStart)
    {
        void AddRimHard(int startIdx)
        {
            for (int k = 0; k < profCount; k++)
                hardEdges.Add(EdgeKey(startIdx + k, startIdx + (k + 1) % profCount));
        }

        void AddFlatCap(int ringIdx, Vector3 capCenter, bool flip)
        {
            AddRimHard(ringIdx);
            if (profCount == 4)
            {
                faces.Add(flip
                    ? new[] { ringIdx, ringIdx + 3, ringIdx + 2, ringIdx + 1 }
                    : new[] { ringIdx, ringIdx + 1, ringIdx + 2, ringIdx + 3 });
                return;
            }
            int cIdx = verts.Count;
            verts.Add(capCenter);
            for (int k = 0; k < profCount; k++)
            {
                int nk = (k + 1) % profCount;
                faces.Add(flip ? new[] { cIdx, ringIdx + nk, ringIdx + k } : new[] { cIdx, ringIdx + k, ringIdx + nk });
            }
        }

        // Note: on the tube, ring0->ring1 has outward normal = Cross(b-a, d-a) where a->b is +k around prof2D.
        // At start (outDir = -tangents[0]), cap facing outDir needs reversed k order (flip = false if Cross(prof0, prof1) == +tangent).
        // Let's check: prof2D goes CCW in (N, B), Cross(N, B) = +T.
        // So at end (outDir = +T), CCW cap (k -> k+1) faces +T (outward)! At start (outDir = -T), CW cap (k+1 -> k) faces -T (outward)!
        bool capFlip = isStart;

        switch (style)
        {
            case PipeEndStyle.HollowBore:
            {
                AddRimHard(rimStart);
                float innerScale = Math.Clamp((radius - wall) / MathF.Max(radius, 1e-4f), 0.20f, 0.92f);
                int innerRim = verts.Count;
                for (int k = 0; k < profCount; k++)
                    verts.Add(Vector3.Lerp(center, verts[rimStart + k], innerScale));
                AddRimHard(innerRim);

                int innerBack = verts.Count;
                var backCenter = center - outDir * boreDepth;
                for (int k = 0; k < profCount; k++)
                    verts.Add(verts[innerRim + k] - outDir * boreDepth);

                for (int k = 0; k < profCount; k++)
                {
                    int nk = (k + 1) % profCount;
                    // End lip quad facing outDir
                    faces.Add(capFlip
                        ? new[] { rimStart + nk, rimStart + k, innerRim + k, innerRim + nk }
                        : new[] { rimStart + k, rimStart + nk, innerRim + nk, innerRim + k });
                    // Inner bore wall facing inward toward centerline
                    faces.Add(capFlip
                        ? new[] { innerRim + nk, innerRim + k, innerBack + k, innerBack + nk }
                        : new[] { innerRim + k, innerRim + nk, innerBack + nk, innerBack + k });
                }
                // Recessed baffle cap at bottom of bore facing outDir
                AddFlatCap(innerBack, backCenter, capFlip);
                break;
            }
            case PipeEndStyle.RoundedDome:
            {
                int prevRing = rimStart;
                for (int r = 1; r <= 2; r++)
                {
                    float a = (r / 3f) * (MathF.PI * 0.5f);
                    float radScale = MathF.Cos(a);
                    float axOff = MathF.Sin(a) * radius;
                    int curRing = verts.Count;
                    for (int k = 0; k < profCount; k++)
                        verts.Add(center + outDir * axOff + (verts[rimStart + k] - center) * radScale);
                    for (int k = 0; k < profCount; k++)
                    {
                        int nk = (k + 1) % profCount;
                        faces.Add(capFlip
                            ? new[] { prevRing + nk, prevRing + k, curRing + k, curRing + nk }
                            : new[] { prevRing + k, prevRing + nk, curRing + nk, curRing + k });
                    }
                    prevRing = curRing;
                }
                int pole = verts.Count;
                verts.Add(center + outDir * radius);
                for (int k = 0; k < profCount; k++)
                {
                    int nk = (k + 1) % profCount;
                    faces.Add(capFlip ? new[] { pole, prevRing + nk, prevRing + k } : new[] { pole, prevRing + k, prevRing + nk });
                }
                break;
            }
            case PipeEndStyle.FlaredBell:
            {
                int prevRing = rimStart;
                float[] scales = { 1.18f, 1.38f };
                float[] offs = { radius * 0.30f, radius * 0.65f };
                for (int r = 0; r < 2; r++)
                {
                    int curRing = verts.Count;
                    for (int k = 0; k < profCount; k++)
                        verts.Add(center + outDir * offs[r] + (verts[rimStart + k] - center) * scales[r]);
                    for (int k = 0; k < profCount; k++)
                    {
                        int nk = (k + 1) % profCount;
                        faces.Add(capFlip
                            ? new[] { prevRing + nk, prevRing + k, curRing + k, curRing + nk }
                            : new[] { prevRing + k, prevRing + nk, curRing + nk, curRing + k });
                    }
                    prevRing = curRing;
                }
                AddFlatCap(prevRing, center + outDir * offs[^1], capFlip);
                break;
            }
            case PipeEndStyle.BoltedFlange:
            {
                float flangeLen = MathF.Max(0.010f, radius * 0.38f);
                AppendCollar(verts, faces, hardEdges, center + outDir * (flangeLen * 0.5f), outDir, nAxis, bAxis, radius * 0.96f, radius * 1.48f, flangeLen, Math.Clamp(profCount, 6, 18));
                AddFlatCap(rimStart, center, capFlip);
                break;
            }
            case PipeEndStyle.TowEyeLoop:
            {
                // Crimped ferrule collar + closed teardrop eye loop extending 2.4 * radius past the end.
                float ferruleLen = MathF.Max(0.016f, radius * 0.85f);
                AppendCollar(verts, faces, hardEdges, center + outDir * (ferruleLen * 0.5f), outDir, nAxis, bAxis, radius * 0.95f, radius * 1.24f, ferruleLen, Math.Clamp(profCount, 8, 16));
                AddFlatCap(rimStart, center, capFlip);

                int loopSegs = 12;
                int tubeSegs = 6;
                float eyeLen = radius * 2.2f;
                float eyeW = radius * 1.15f;
                float wireR = MathF.Max(0.004f, radius * 0.36f);
                var eyeBase = center + outDir * (ferruleLen * 0.9f);
                var eyeSpine = new List<Vector3>(loopSegs);
                for (int i = 0; i < loopSegs; i++)
                {
                    float a = i * (2f * MathF.PI / loopSegs);
                    float along = eyeLen * 0.5f * (1f - MathF.Cos(a));
                    float across = eyeW * MathF.Sin(a) * (0.65f + 0.35f * (along / MathF.Max(eyeLen, 1e-4f)));
                    eyeSpine.Add(eyeBase + outDir * along + nAxis * across);
                }
                var eTang = ComputeTangents(eyeSpine, closed: true);
                var eyeRingStart = new int[loopSegs];
                for (int i = 0; i < loopSegs; i++)
                {
                    var eb = Vector3.Normalize(Vector3.Cross(eTang[i], bAxis));
                    eyeRingStart[i] = verts.Count;
                    for (int k = 0; k < tubeSegs; k++)
                    {
                        float th = k * (2f * MathF.PI / tubeSegs);
                        verts.Add(eyeSpine[i] + (eb * MathF.Cos(th) + bAxis * MathF.Sin(th)) * wireR);
                    }
                }
                for (int i = 0; i < loopSegs; i++)
                {
                    int r0 = eyeRingStart[i], r1 = eyeRingStart[(i + 1) % loopSegs];
                    for (int k = 0; k < tubeSegs; k++)
                    {
                        int nk = (k + 1) % tubeSegs;
                        faces.Add(new[] { r0 + k, r0 + nk, r1 + nk, r1 + k });
                    }
                }
                break;
            }
            default: // FlatCap & SlashCut45
            {
                var avgCenter = Vector3.Zero;
                for (int k = 0; k < profCount; k++) avgCenter += verts[rimStart + k];
                avgCenter /= profCount;
                AddFlatCap(rimStart, avgCenter, capFlip);
                break;
            }
        }
    }

    static void AppendCollar(
        List<Vector3> verts, List<int[]> faces, HashSet<(int, int)> hardEdges,
        Vector3 center, Vector3 axis, Vector3 nAxis, Vector3 bAxis,
        float rInner, float rOuter, float width, int segs)
    {
        float hw = width * 0.5f;
        var c0 = center - axis * hw;
        var c1 = center + axis * hw;
        int i0 = verts.Count;
        for (int k = 0; k < segs; k++)
        {
            float a = k * (2f * MathF.PI / segs);
            var dir = nAxis * MathF.Cos(a) + bAxis * MathF.Sin(a);
            verts.Add(c0 + dir * rInner);
        }
        int o0 = verts.Count;
        for (int k = 0; k < segs; k++)
        {
            float a = k * (2f * MathF.PI / segs);
            var dir = nAxis * MathF.Cos(a) + bAxis * MathF.Sin(a);
            verts.Add(c0 + dir * rOuter);
        }
        int o1 = verts.Count;
        for (int k = 0; k < segs; k++)
        {
            float a = k * (2f * MathF.PI / segs);
            var dir = nAxis * MathF.Cos(a) + bAxis * MathF.Sin(a);
            verts.Add(c1 + dir * rOuter);
        }
        int i1 = verts.Count;
        for (int k = 0; k < segs; k++)
        {
            float a = k * (2f * MathF.PI / segs);
            var dir = nAxis * MathF.Cos(a) + bAxis * MathF.Sin(a);
            verts.Add(c1 + dir * rInner);
        }
        for (int k = 0; k < segs; k++)
        {
            int nk = (k + 1) % segs;
            faces.Add(new[] { i0 + nk, i0 + k, o0 + k, o0 + nk }); // start annular face (-axis)
            faces.Add(new[] { o0 + k, o0 + nk, o1 + nk, o1 + k }); // outer cylinder wall
            faces.Add(new[] { o1 + k, o1 + nk, i1 + nk, i1 + k }); // end annular face (+axis)
            hardEdges.Add(EdgeKey(o0 + k, o0 + nk));
            hardEdges.Add(EdgeKey(o1 + k, o1 + nk));
        }
    }

    static void AppendJunctionSphere(List<Vector3> verts, List<int[]> faces, Vector3 center, float radius, int latSegs, int lonSegs)
    {
        int south = verts.Count;
        verts.Add(center - Vector3.UnitY * radius);
        var ringStarts = new int[latSegs - 1];
        for (int lat = 1; lat < latSegs; lat++)
        {
            float phi = -MathF.PI * 0.5f + MathF.PI * (lat / (float)latSegs);
            float y = MathF.Sin(phi) * radius;
            float r = MathF.Cos(phi) * radius;
            ringStarts[lat - 1] = verts.Count;
            for (int lon = 0; lon < lonSegs; lon++)
            {
                float th = lon * (2f * MathF.PI / lonSegs);
                verts.Add(center + new Vector3(MathF.Cos(th) * r, y, MathF.Sin(th) * r));
            }
        }
        int north = verts.Count;
        verts.Add(center + Vector3.UnitY * radius);

        for (int lon = 0; lon < lonSegs; lon++)
        {
            int nlon = (lon + 1) % lonSegs;
            faces.Add(new[] { south, ringStarts[0] + lon, ringStarts[0] + nlon });
            faces.Add(new[] { north, ringStarts[^1] + nlon, ringStarts[^1] + lon });
        }
        for (int lat = 0; lat + 1 < ringStarts.Length; lat++)
        {
            int r0 = ringStarts[lat], r1 = ringStarts[lat + 1];
            for (int lon = 0; lon < lonSegs; lon++)
            {
                int nlon = (lon + 1) % lonSegs;
                faces.Add(new[] { r0 + lon, r1 + lon, r1 + nlon, r0 + nlon });
            }
        }
    }

    static float Lerp(float a, float b, float t) => a + (b - a) * t;
    static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
