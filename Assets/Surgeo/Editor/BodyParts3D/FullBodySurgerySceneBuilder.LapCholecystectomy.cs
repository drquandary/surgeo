using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Processing;
using Surgeo.Core.Tissue;
using Surgeo.Demo;
using Surgeo.Editor.Rendering;
using Surgeo.Runtime;

namespace Surgeo.Editor.BodyParts3D
{
    public static partial class FullBodySurgerySceneBuilder
    {
        public const string LapCholeScenePath = "Assets/Surgeo/Scenes/FullBodyLapCholecystectomy.unity";
        public const string LapCholeAssetFolder = "Assets/Surgeo/Generated/FullBodyLapChole";
        public const string GallbladderId = "FJ2817", CysticDuctId = "FJ3080", CommonHepaticDuctId = "FJ3079", HepaticArteryProperId = "FJ3081";

        /// <summary>
        /// The laparoscopic cholecystectomy: four ports (umbilicus 12 mm for the scope, epigastric 10 mm, right subcostal
        /// 5 mm in the midclavicular line and 5 mm in the anterior axillary line); the table tilted head up and left side
        /// down (the transverse colon, the small bowel, the stomach and the duodenum slide away from the right upper
        /// quadrant); the liver's lower edge lifted when the fundus is pushed up ("Liver lift"); the gall bladder (a hollow
        /// organ in its bed on the liver, <see cref="TissueBed"/>), its cystic duct (a fine tube held at the common hepatic
        /// duct, its end in the neck), the cystic artery and the peritoneum over Calot's triangle as soft bodies; the
        /// surgeon <see cref="LapCholeSurgeon"/>.
        /// </summary>
        public sealed class LapCholecystectomyCase : LapCase
        {
            public override string Key => "cholecystectomy";
            public override string Title => "Laparoscopic cholecystectomy";
            public override string ScenePath => PatientSource.ScenePath(LapCholeScenePath);
            public override string AssetFolder => PatientSource.AssetFolder(LapCholeAssetFolder);
            public override string LoggerName => "fullbody_lap_cholecystectomy";
            public override string Instructions =>
                "Laparoscopic cholecystectomy on the full body patient (all BodyParts3D parts on the table). P plays the operation, Backspace resets.\n" +
                "V switches between the room and the laparoscope's picture. F1 surgeon, F2 abdomen, F3 full body, F4 room; F5 to F7 scope views.\n" +
                "Simulated: the gall bladder (a hollow organ in its bed on the liver), the cystic duct, the cystic artery and the peritoneum over Calot's triangle. " +
                "The abdominal wall rises as the abdomen fills with gas; the colon and the bowel slide away when the table tilts head up; the liver's edge lifts with the fundus.";

            public override IEnumerable<string> NotStatic => new[] { GallbladderId, CysticDuctId };

            /// <summary>The dome reaches higher than for the lower abdomen: the work is under the costal margin.</summary>
            public override Pneumoperitoneum Dome
            {
                get
                {
                    Pneumoperitoneum d = LapDome();
                    d.CentreY = 0.975f;
                    d.HalfUp = 0.17f;
                    return d;
                }
            }

            /// <summary>Head up, left side down: what lies under the liver on the right slides down and to the left.</summary>
            public override OrganSlide Tilt => new OrganSlide { Direction = new Vec3(0.3f, -0.9f, 0.25f).Normalized, Distance = 0.045f, RightFull = 0.02f, RightNone = 0.10f, LowFull = 1.02f, LowNone = 0.94f };

            /// <summary>
            /// The small bowel, the transverse colon with its mesocolon, the hepatic flexure (the top of the
            /// ascending colon, the slide fading out below it), the duodenum and the stomach: what lies under the liver on
            /// the right and would cover the gall bladder.
            /// </summary>
            public override bool Tilts(BodyPartEntry p)
            {
                string n = (p.Name ?? "").ToLowerInvariant();
                return LapIsSmallBowel(p) || n.Contains("transverse colon") || n.Contains("colic flexure") || n.Contains("ascending colon") || n.Contains("mesocolon")
                    || n.StartsWith("colon (ct")
                    || n.Contains("duodenum") || n.Contains("stomach") || n.Contains("pylor");
            }

            /// <summary>The lift of the liver's lower edge when the fundus is pushed up over it (catalog frame).</summary>
            // 3.5 cm (2 cm left segment IV over the line from the epigastric port to Calot's triangle: the clip applier
            // went 15 mm into it and the organ give pushed it onto the gall bladder, c49).
            public static OrganSlide LiverLift => new OrganSlide { Direction = new Vec3(0f, 0.86f, 0.5f).Normalized, Distance = 0.035f, RightFull = 0.0f, RightNone = 0.07f, LowFull = 1.07f, LowNone = 1.16f };

            public static bool LiverMoves(BodyPartEntry p)
            {
                string n = (p.Name ?? "").ToLowerInvariant();
                if (p.Look == "Liver") return true;
                // The ducts and vessels inside the liver go with it; those of the hepatoduodenal ligament stay.
                if (p.Id == CommonHepaticDuctId || p.Id == HepaticArteryProperId || n.Contains("common hepatic") || n.Contains("trunk of portal") || n.Contains("proper")) return false;
                return (p.Look == "Bile" || p.Look == "Artery" || p.Look == "Vein") && (n.Contains("segment") || n.Contains("tributary") || n.Contains("biliary tree") || n.Contains("hepatic vein") || n.Contains("branch of") || n.Contains("sector"));
            }

            public override LapOrganMove[] Moves(LapContext x) => new[] { new LapOrganMove { Label = "Liver lift", Slide = LiverLift, Parts = LiverMoves } };

            /// <summary>Off: opening the cavity 13 mm round the artery and duct (sd29) left the portal vein showing through ragged holes; they are built in front of the covered vessels instead (InFrontOfCover).</summary>
            public override float LiningDeepReach => 0f;
            public override Rect DrapeWindow => Rect.MinMaxRect(-0.17f, 0.80f, 0.13f, 1.19f);
            public override Vector4 Prep(LapContext x) => new Vector4(x.Umbilicus.x - 0.02f, x.Umbilicus.y + 0.04f, x.Umbilicus.z, 0.24f);

            // What BuildSoft made.
            Vector3 _junction, _neck, _fundus, _gbCentre, _arteryOrigin;
            Vector3[] _line = Array.Empty<Vector3>(), _ductLine = Array.Empty<Vector3>(), _arteryLine = Array.Empty<Vector3>(), _bedLine = Array.Empty<Vector3>();
            int _neckIndex;
            LayeredTissueBody _gb, _duct, _artery, _calot;
            SoftBodyRestSupport _support;
            TissueBed _bed;
            Vector3[] _calotCuts = Array.Empty<Vector3>();

            /// <summary>
            /// The swept gall bladder wall lies up to a few millimetres inside the liver as built (the sweep's round rings
            /// against the liver's bed). Its vertices inside a liver part, or nearer than clearance to it, go in towards the
            /// centre line until they are that far out, at most 60 % of the way. The rest shape then lies against the liver, not in it: the
            /// static contact pushed the overlap out from up to 8 mm behind and turned 4,700 of the wall's 20,250 volume
            /// elements inside out within a second of the scope coming in (census, 2026-10-13).
            /// </summary>
            /// <summary>Rounds the gall bladder wall's press off the organs spreads to the vertices round it (OutOfOrgans).</summary>
            const int SquashSpread = 6;

            /// <summary>
            /// Turns the gall bladder past its neck about the neck, towards the scope, by the least angle (steps of 2
            /// degrees, at most 30) at which no vertex of its fundal half, as swept, lies inside a wall part (the parts
            /// that are not organs: the wall's muscles, the ribs, the diaphragm; a part the neck itself lies in, a shell
            /// round the body, does not count). A CT patient's gall bladder put on the atlas by its neck (ct_case_to_surgeo
            /// --anchor-at neck) kept a real neck and cystic duct at the critical view, but in two of four patients its
            /// fundus lay in the wall under the right costal margin: 8.6 and 6.9 mm behind the lining from the first look
            /// to the end, 1,416 and 1,436 counts behind the lining against 311 and 246 with the centres put together
            /// (s1233n, s1336n, w5neck). The swept wall's squash in towards its centre line (OutOfOrgans) cannot take out
            /// a fundus whose centre line itself is that near the wall. The neck, the duct and the triangle stay where they
            /// are; with nothing in the wall it does nothing (-surgeo-lap-no-fundus-swing to leave it).
            /// </summary>
            static void FundusOffWall(LapContext x, BiliaryTree.Line line)
            {
                if (Array.IndexOf(Environment.GetCommandLineArgs(), "-surgeo-lap-no-fundus-swing") >= 0 || x.StaticParts == null || x.Root == null) return;
                int nk = line.Neck, n = line.Points.Length;
                if (nk < 1 || nk >= n - 2) return;
                Vec3 neck = line.Points[nk], fundus = line.Points[n - 1], eye = CoreConvert.ToVec3(x.UmbilicusDomed);
                Vec3 along = fundus - neck;
                float len = along.Length;
                Vec3 toScope = Vec3.Cross(along, eye - neck);
                if (len < 1e-4f || toScope.Length < 1e-6f) return;
                along = along * (1f / len);
                toScope = toScope.Normalized;
                Vec3 side = Vec3.Cross(along, toScope).Normalized;
                Vec3 sight = (neck - eye).Normalized;
                // The wall parts round the gall bladder, in their final shape (domed, tilted) as InFrontOfCover takes them.
                float maxR = 0f;
                for (int i = nk; i < n; i++) maxR = Math.Max(maxR, line.Radii[i]);
                Vec3 lo = neck, hi = neck;
                for (int i = nk; i < n; i++) { lo = Vec3.Min(lo, line.Points[i]); hi = Vec3.Max(hi, line.Points[i]); }
                float pad = maxR + len * 0.55f + 0.01f;
                lo = lo - new Vec3(pad); hi = hi + new Vec3(pad);
                Mesh Final(MeshFilter f)
                {
                    foreach (MeshBlend b in new[] { x.Insufflation, x.Tilt }.Concat(x.Moves.Values))
                        if (b != null) foreach (MeshBlend.Entry e in b.Entries) if (e.Filter == f) return e.To;
                    return f.sharedMesh;
                }
                var tests = new List<(MeshInsideTest t, string name)>();
                foreach (var (part, go) in x.StaticParts)
                {
                    if (part == null || go == null || part.Look == "Hair" || LapIsOrgan(part)) continue;
                    MeshFilter f = go.GetComponent<MeshFilter>();
                    Mesh m = f != null ? Final(f) : null;
                    if (m == null) continue;
                    Vector3[] mv = m.vertices;
                    var v = new Vec3[mv.Length];
                    Vec3 bl = new Vec3(float.MaxValue), bh = new Vec3(float.MinValue);
                    for (int i = 0; i < mv.Length; i++) { v[i] = CoreConvert.ToVec3(x.Root.InverseTransformPoint(f.transform.TransformPoint(mv[i]))); bl = Vec3.Min(bl, v[i]); bh = Vec3.Max(bh, v[i]); }
                    if (bh.x < lo.x || bh.y < lo.y || bh.z < lo.z || bl.x > hi.x || bl.y > hi.y || bl.z > hi.z) continue;
                    int[] t = m.triangles;
                    var test = new MeshInsideTest { Cell = 0.01f };
                    test.Build(v, v.Length, t, t.Length);
                    if (test.Inside(neck)) continue;          // a shell round the neck (the skin, a fascia round the trunk): not wall here
                    tests.Add((test, part.Name));
                }
                if (tests.Count == 0) { Debug.Log("Surgeo: gall bladder's fundus off the wall: no wall parts near it."); return; }
                var basePts = (Vec3[])line.Points.Clone();
                Vec3 axis = toScope;
                Vec3 Turn(Vec3 p, float ang)
                {
                    Vec3 r = p - neck;
                    float c = MathF.Cos(ang), s = MathF.Sin(ang);
                    return neck + r * c + Vec3.Cross(axis, r) * s + axis * (Vec3.Dot(axis, r) * (1f - c));
                }
                var hitParts = new Dictionary<string, int>();
                int InWall(float ang, bool name)
                {
                    var pts = new List<Vec3>(); var radii = new List<float>();
                    for (int i = nk - 1; i < n; i++) { pts.Add(i > nk ? Turn(basePts[i], ang) : basePts[i]); radii.Add(line.Radii[i]); }
                    MeshData wall = HollowOrganMesh.Sweep(pts, radii, 0.002f, true, "FundusTest");
                    int count = 0;
                    foreach (Vec3 p in wall.Positions)
                    {
                        if (Vec3.Dot(p - neck, along) < 0.5f * len) continue;   // the fundal half: the neck's end barely moves
                        foreach (var (t, nm) in tests)
                            if (p.x >= t.Min.x && p.y >= t.Min.y && p.z >= t.Min.z && p.x <= t.Max.x && p.y <= t.Max.y && p.z <= t.Max.z && t.Inside(p)) { count++; if (name) hitParts[nm] = hitParts.TryGetValue(nm, out int c) ? c + 1 : 1; break; }
                    }
                    return count;
                }
                int first = InWall(0f, true);
                if (first == 0) { Debug.Log("Surgeo: gall bladder's fundus off the wall: none of its fundal half in the " + tests.Count + " wall parts near it (left as built)."); return; }
                // How far the gall bladder's fundal part keeps off the scope's line to the neck (Calot's triangle), up to 30 mm
                // (further does not hide it). Turned towards the scope only, s1336n's fundus came 25 mm towards that line, the
                // retraction lifts it 35 mm from where it starts, and the gall bladder hung between the scope and the triangle
                // from step 9: the critical view dark and hidden behind it (w10neck, 3 stills with holes).
                float Clear(float ang)
                {
                    float c = 0.03f;
                    for (int i = nk + 1; i < n; i++)
                    {
                        Vec3 p = Turn(basePts[i], ang);
                        if (Vec3.Dot(p - neck, along) < 0.3f * len) continue;
                        float t = Vec3.Dot(p - eye, sight);
                        if (t <= 0f || t >= Vec3.Distance(eye, neck)) continue;   // behind the scope or past the triangle
                        c = Math.Min(c, Math.Max(0f, Vec3.Cross(p - eye, sight).Length - line.Radii[i]));
                    }
                    return c;
                }
                float clear0 = Clear(0f);
                // Twelve ways round the gall bladder's own axis (0: towards the scope, as the first version turned it only),
                // each turned 2 degrees more at a time until out of the wall, up to 30: the fewest left in the wall, then the
                // least turn plus a degree for each mm it comes nearer the scope's line.
                int best = first, bestDeg = 0, bestWay = 0; float bestCost = float.MaxValue;
                for (int way = 0; way < 12; way++)
                {
                    float phi = way * 30f * MathF.PI / 180f;
                    axis = (toScope * MathF.Cos(phi) + side * MathF.Sin(phi)).Normalized;
                    for (int deg = 2; deg <= 30; deg += 2)
                    {
                        float ang = deg * MathF.PI / 180f;
                        int c = InWall(ang, false);
                        float cost = deg + Math.Max(0f, clear0 - Clear(ang)) * 1000f;
                        if (c < best || (c == best && c < first && cost < bestCost)) { best = c; bestDeg = deg; bestWay = way; bestCost = cost; }
                        if (c == 0) break;
                    }
                }
                axis = (toScope * MathF.Cos(bestWay * 30f * MathF.PI / 180f) + side * MathF.Sin(bestWay * 30f * MathF.PI / 180f)).Normalized;
                float a = bestDeg * MathF.PI / 180f, clear1 = Clear(a);
                for (int i = nk + 1; i < n; i++) line.Points[i] = Turn(basePts[i], a);
                Debug.Log("Surgeo: gall bladder's fundus off the wall: " + first + " vertices of its fundal half in the wall parts as built (" +
                          string.Join(", ", hitParts.OrderByDescending(kv => kv.Value).Take(4).Select(kv => kv.Key + " " + kv.Value)) + "); turned " + bestDeg +
                          " degrees about the neck, " + (bestWay * 30) + " degrees round from towards the scope, " + best + " left in them; the fundus moved " +
                          ((Vec3.Distance(line.Points[n - 1], basePts[n - 1])) * 1000f).ToString("0.0") + " mm; off the scope's line to the neck " +
                          (clear0 * 1000f).ToString("0") + " mm as built, " + (clear1 * 1000f).ToString("0") + " mm turned (counted up to 30).");
            }

            static void OutOfOrgans(MeshData wall, List<Vec3> centre, LapContext x, float clearance)
            {
                if (x.StaticParts == null || x.Root == null) { Debug.LogWarning("Surgeo: no static parts; the gall bladder wall is not moved out of the liver."); return; }
                var parts = new List<(Vec3[] v, int[] t, Bounds3 b)>();
                var region = new Bounds3(wall.Positions[0], wall.Positions[0]);
                foreach (Vec3 q in wall.Positions) { region.Min = Vec3.Min(region.Min, q); region.Max = Vec3.Max(region.Max, q); }
                region.Expand(clearance + 0.005f);
                var names = new List<string>();
                // The region in world space (its eight corners), to compare with the parts' drawn bounds.
                var worldRegion = new Bounds(x.Root.TransformPoint(CoreConvert.ToVector3(region.Min)), Vector3.zero);
                for (int k = 0; k < 8; k++)
                    worldRegion.Encapsulate(x.Root.TransformPoint(new Vector3((k & 1) == 0 ? region.Min.x : region.Max.x, (k & 2) == 0 ? region.Min.y : region.Max.y, (k & 4) == 0 ? region.Min.z : region.Max.z)));
                foreach (var (part, go) in x.StaticParts)
                {
                    if (part == null || go == null) continue;
                    // Every static organ near the wall (the liver's segments, the duodenum, the hilum's vessels): as built
                    // the wall lay inside the duodenum too, and its contact and the bed pulled one particle 11.7 mm off
                    // both its holds (census p1i).
                    if (go.GetComponent<Renderer>() == null || !go.GetComponent<Renderer>().enabled) continue;
                    MeshFilter f = go.GetComponent<MeshFilter>();
                    if (f == null || f.sharedMesh == null) continue;
                    if (x.Lining != null && go == x.Lining) continue;
                    if (!go.GetComponent<Renderer>().bounds.Intersects(worldRegion)) continue;
                    names.Add(part.Name);
                    if (f == null || f.sharedMesh == null) continue;
                    Vector3[] mv = f.sharedMesh.vertices;
                    var v = new Vec3[mv.Length];
                    for (int i = 0; i < mv.Length; i++) v[i] = CoreConvert.ToVec3(x.Root.InverseTransformPoint(f.transform.TransformPoint(mv[i])));
                    var b = new Bounds3(v[0], v[0]);
                    for (int i = 1; i < v.Length; i++) { b.Min = Vec3.Min(b.Min, v[i]); b.Max = Vec3.Max(b.Max, v[i]); }
                    parts.Add((v, f.sharedMesh.triangles, b));
                }
                // The liver's triangles near the wall in a grid (cells of 4 mm), for the distance to its surface.
                var near = new Bounds3(wall.Positions[0], wall.Positions[0]);
                foreach (Vec3 q in wall.Positions) { near.Min = Vec3.Min(near.Min, q); near.Max = Vec3.Max(near.Max, q); }
                near.Expand(clearance + 0.01f);
                const float cell = 0.004f;
                var grid = new Dictionary<long, List<(Vec3 a, Vec3 b, Vec3 c)>>();
                long Key(int i, int j, int k) => ((long)(i & 0x1FFFFF) << 42) | ((long)(j & 0x1FFFFF) << 21) | (long)(k & 0x1FFFFF);
                int C(float f) => (int)Math.Floor(f / cell);
                foreach (var (v, t, b) in parts)
                    for (int k = 0; k + 2 < t.Length; k += 3)
                    {
                        Vec3 a = v[t[k]], bb = v[t[k + 1]], c = v[t[k + 2]];
                        Vec3 lo = Vec3.Min(Vec3.Min(a, bb), c) - new Vec3(clearance), hi = Vec3.Max(Vec3.Max(a, bb), c) + new Vec3(clearance);
                        if (!new Bounds3(lo, hi).Intersects(near)) continue;
                        for (int i = C(lo.x); i <= C(hi.x); i++) for (int j = C(lo.y); j <= C(hi.y); j++) for (int l = C(lo.z); l <= C(hi.z); l++)
                        {
                            long key = Key(i, j, l);
                            if (!grid.TryGetValue(key, out var list)) grid[key] = list = new List<(Vec3, Vec3, Vec3)>();
                            list.Add((a, bb, c));
                        }
                    }
                float Gap(Vec3 p)
                {
                    float best = float.MaxValue;
                    if (grid.TryGetValue(Key(C(p.x), C(p.y), C(p.z)), out var list))
                        foreach (var tri in list) best = Math.Min(best, Vec3.Distance(p, MathUtil.ClosestPointOnTriangle(p, tri.a, tri.b, tri.c, out _)));
                    return best;
                }
                // Parity of a ray's crossings (a slightly tilted ray, so it does not run along edges). The ray can only cross
                // a triangle whose shadow on the plane across the ray covers the point's, so each part's triangles are put
                // in a grid on that plane (cells of 8 mm): a CT liver is one part of 40,000 triangles, and testing them all
                // for every vertex and every step of the search below took the build more than ten minutes.
                Vec3 d = new Vec3(0.8017f, 0.4529f, 0.3901f);
                Vec3 pu = Vec3.Cross(d, new Vec3(0f, 0f, 1f)).Normalized, pw = Vec3.Cross(d, pu).Normalized;
                const float rayCell = 0.008f;
                long RayKey(float a, float b) => ((long)(int)Math.Floor(a / rayCell) << 32) ^ (uint)(int)Math.Floor(b / rayCell);
                var rayGrids = new List<Dictionary<long, List<int>>>();
                foreach (var (v, t, b) in parts)
                {
                    var g = new Dictionary<long, List<int>>();
                    for (int k = 0; k + 2 < t.Length; k += 3)
                    {
                        float u0 = Vec3.Dot(v[t[k]], pu), u1 = Vec3.Dot(v[t[k + 1]], pu), u2 = Vec3.Dot(v[t[k + 2]], pu);
                        float w0 = Vec3.Dot(v[t[k]], pw), w1 = Vec3.Dot(v[t[k + 1]], pw), w2 = Vec3.Dot(v[t[k + 2]], pw);
                        int ia = (int)Math.Floor(Math.Min(u0, Math.Min(u1, u2)) / rayCell), ib = (int)Math.Floor(Math.Max(u0, Math.Max(u1, u2)) / rayCell);
                        int ja = (int)Math.Floor(Math.Min(w0, Math.Min(w1, w2)) / rayCell), jb = (int)Math.Floor(Math.Max(w0, Math.Max(w1, w2)) / rayCell);
                        for (int i = ia; i <= ib; i++) for (int j = ja; j <= jb; j++)
                        {
                            long key = ((long)i << 32) ^ (uint)j;
                            if (!g.TryGetValue(key, out var list)) g[key] = list = new List<int>();
                            list.Add(k);
                        }
                    }
                    rayGrids.Add(g);
                }
                bool Inside(Vec3 p)
                {
                    for (int pi = 0; pi < parts.Count; pi++)
                    {
                        var (v, t, b) = parts[pi];
                        if (p.x < b.Min.x || p.y < b.Min.y || p.z < b.Min.z || p.x > b.Max.x || p.y > b.Max.y || p.z > b.Max.z) continue;
                        if (!rayGrids[pi].TryGetValue(RayKey(Vec3.Dot(p, pu), Vec3.Dot(p, pw)), out var cellTris)) continue;
                        int hits = 0;
                        foreach (int k in cellTris)
                        {
                            Vec3 a = v[t[k]], e1 = v[t[k + 1]] - a, e2 = v[t[k + 2]] - a;
                            Vec3 q = Vec3.Cross(d, e2); float det = Vec3.Dot(e1, q);
                            if (Math.Abs(det) < 1e-14f) continue;
                            float inv = 1f / det; Vec3 s0 = p - a; float u = Vec3.Dot(s0, q) * inv;
                            if (u < 0f || u > 1f) continue;
                            Vec3 r = Vec3.Cross(s0, e1); float w = Vec3.Dot(d, r) * inv;
                            if (w < 0f || u + w > 1f) continue;
                            if (Vec3.Dot(e2, r) * inv > 0f) hits++;
                        }
                        if ((hits & 1) == 1) return true;
                    }
                    return false;
                }
                Vec3 OnLine(Vec3 p)
                {
                    Vec3 best = centre[0]; float bd = float.MaxValue;
                    for (int i = 0; i + 1 < centre.Count; i++)
                    {
                        Vec3 a = centre[i], ab = centre[i + 1] - a; float l = Vec3.Dot(ab, ab);
                        float tt = l > 0f ? Math.Max(0f, Math.Min(1f, Vec3.Dot(p - a, ab) / l)) : 0f;
                        Vec3 c = a + ab * tt; float dd = Vec3.DistanceSq(p, c);
                        if (dd < bd) { bd = dd; best = c; }
                    }
                    return best;
                }
                int moved = 0, stuck = 0; float most = 0f;
                int count = wall.Positions.Length;
                bool Clear(Vec3 q) => !Inside(q) && Gap(q) >= clearance;
                // Each vertex's least share of the way to the centre line that clears it (0: clear as built).
                var need = new float[count];
                var onLine = new Vec3[count];
                for (int i = 0; i < count; i++)
                {
                    Vec3 p = wall.Positions[i];
                    onLine[i] = OnLine(p);
                    if (Clear(p)) continue;
                    if (Vec3.Distance(p, onLine[i]) < 1e-6f) continue;
                    float lo = 0f, hi = 0.6f;
                    if (!Clear(Vec3.Lerp(p, onLine[i], hi))) { stuck++; continue; }
                    for (int it = 0; it < 14; it++) { float mid = 0.5f * (lo + hi); if (!Clear(Vec3.Lerp(p, onLine[i], mid))) lo = mid; else hi = mid; }
                    need[i] = hi;
                }
                // The shares spread to the neighbours (each at least the mean of its neighbours', SquashSpread rounds), so the
                // wall is pressed in as a smooth dent: moved alone, each vertex just clear of the organ beside it, the CT
                // patient's wall was creased into folds (1,414 of 3,169 vertices, up to 11.9 mm, scene ct1).
                var share = (float[])need.Clone();
                var nbrs = new List<int>[count];
                for (int i = 0; i < count; i++) nbrs[i] = new List<int>(6);
                int[] tri = wall.Triangles;
                for (int k = 0; k + 2 < tri.Length; k += 3)
                    for (int e = 0; e < 3; e++)
                    {
                        int a = tri[k + e], b = tri[k + (e + 1) % 3];
                        if (!nbrs[a].Contains(b)) nbrs[a].Add(b);
                        if (!nbrs[b].Contains(a)) nbrs[b].Add(a);
                    }
                var next = new float[count];
                for (int round = 0; round < SquashSpread; round++)
                {
                    for (int i = 0; i < count; i++)
                    {
                        float sum = 0f;
                        foreach (int j in nbrs[i]) sum += share[j];
                        next[i] = nbrs[i].Count > 0 ? Math.Max(need[i], sum / nbrs[i].Count) : need[i];
                    }
                    (share, next) = (next, share);
                }
                int spread = 0;
                for (int i = 0; i < count; i++)
                {
                    if (share[i] <= 0f) continue;
                    Vec3 p = wall.Positions[i];
                    Vec3 np = Vec3.Lerp(p, onLine[i], share[i]);
                    // Pressed in farther than it needs: kept only where that is clear too (a thin wall's far side may lie on an organ).
                    if (share[i] > need[i] && !Clear(np)) np = Vec3.Lerp(p, onLine[i], need[i]);
                    else if (need[i] <= 0f) spread++;
                    if (need[i] > 0f) moved++;
                    most = Math.Max(most, Vec3.Distance(p, np));
                    wall.Positions[i] = np;
                }
                Debug.Log("Surgeo: gall bladder wall off the static organs as built (at least " + (clearance * 1000f).ToString("0.0") + " mm): " + moved + " of " + wall.Positions.Length + " vertices moved in towards the centre line, " + spread + " more round them for a smooth dent (most " + (most * 1000f).ToString("0.0") + " mm); " + stuck + " still too near at 60 % of the way (left); organs " + parts.Count + ": " + string.Join(", ", names) + ".");
            }

            public override void BuildSoft(LapContext x)
            {
                BodyPartCatalog catalog = x.Catalog;
                BodyPartEntry gbEntry = catalog.Find(GallbladderId), ductEntry = catalog.Find(CysticDuctId), chdEntry = catalog.Find(CommonHepaticDuctId), haEntry = catalog.Find(HepaticArteryProperId);
                if (gbEntry?.Mesh == null || chdEntry?.Mesh == null) { Debug.LogError("Surgeo: the laparoscopic cholecystectomy needs the gall bladder and the common hepatic duct (" + GallbladderId + ", " + CommonHepaticDuctId + ")."); return; }
                MeshData gb = CoreConvert.ToMeshData(gbEntry.Mesh, "Gallbladder");
                MeshData chd = CoreConvert.ToMeshData(chdEntry.Mesh, "CommonHepaticDuct");
                MeshData duct = ductEntry?.Mesh != null ? CoreConvert.ToMeshData(ductEntry.Mesh, "CysticDuct") : null;

                // ---- landmarks: the neck (the gall bladder's end nearest the cystic duct), the junction on the common hepatic duct
                Vec3 ductCentre = duct != null ? Centre(duct.Positions) : Centre(chd.Positions);
                Vec3 neckNear = Nearest(gb.Positions, ductCentre);
                HollowOrganMesh.Centreline(gb, neckNear, 24, 3, out Vec3[] gbLine, out float[] gbRadii);
                // The duct's far end: of its vertices, the one farthest from the neck; the junction is the centre of the
                // common hepatic duct there (its vertices within 4 mm of the nearest one).
                Vec3 far = duct != null ? Farthest(duct.Positions, gbLine[0]) : Nearest(chd.Positions, gbLine[0]);
                Vec3 onChd = Nearest(chd.Positions, far);
                Vec3 junction = Centre(chd.Positions.Where(p => Vec3.Distance(p, onChd) < 0.004f));
                BiliaryTree.Line line = BiliaryTree.Build(junction, gbLine, gbRadii, 0.0018f, 0.008f, new Vec3(0f, -0.3f, -1f), 0.004f, 0.002f);
                FundusOffWall(x, line);
                // The duct up to the neck in front of the covered ducts and vessels (it lay 5.5 mm behind the lining).
                {
                    int nk = line.Neck;
                    // Its first points stay on the common hepatic duct (it was lifted off whole and ended in the open).
                    Vec3 ductRoot = line.Points[0];
                    InFrontOfCover(x, line.Points, 0.0018f, 0.004f, 0.02f, i => Mathf.Min((nk - 1 - i) / 3f, (Vec3.Distance(line.Points[i], ductRoot) - 0.002f) / 0.006f), "cystic duct");
                }
                _line = line.Points.Select(p => CoreConvert.ToVector3(p)).ToArray();
                _neckIndex = line.Neck;
                _junction = _line[0];
                _neck = _line[line.Neck];
                _fundus = _line[_line.Length - 1];
                _gbCentre = CoreConvert.ToVector3(gb.ComputeBounds().Center);
                // Two tubes, so each has a mesh fine enough for its size (one tube has the same number of vertices on every
                // ring, from its largest radius: the duct's triangles were long slivers the scissors could not divide):
                //  * the cystic duct from the junction (its open rim held there) to one point past the neck, a little
                //    narrower there, its end closed inside the gall bladder's neck and following it;
                //  * the gall bladder from one point before the neck (its open rim round the duct, a little wider) to the
                //    fundus (closed).
                int neck = line.Neck;
                var ductTubePts = line.Points.Take(Math.Min(line.Points.Length, neck + 2)).ToList();
                var ductTubeRadii = line.Radii.Take(ductTubePts.Count).ToList();
                for (int i = neck; i < ductTubeRadii.Count; i++) ductTubeRadii[i] = line.Radii[neck - 1] * 0.85f;
                _ductLine = ductTubePts.Select(p => CoreConvert.ToVector3(p)).ToArray();
                var gbTubePts = line.Points.Skip(neck - 1).ToList();
                var gbTubeRadii = line.Radii.Skip(neck - 1).ToList();
                gbTubeRadii[0] = Math.Max(gbTubeRadii[0], line.Radii[neck - 1] * 1.12f);
                gbTubeRadii[1] = Math.Max(gbTubeRadii[1], line.Radii[neck - 1] * 1.12f);
                MeshData ductWall = HollowOrganMesh.Sweep(ductTubePts, ductTubeRadii, 0.0009f, true, "CysticDuctWall");
                MeshData wall = HollowOrganMesh.Sweep(gbTubePts, gbTubeRadii, 0.002f, true, "GallbladderWall");
                // The static contact keeps a particle its radius (about 1 mm) and half the contact's thickness (1 mm) off the
                // liver: a wall built nearer was pushed off through its own 0.9 mm thickness as the contact began (4,900 of
                // its 20,250 volume elements inside out, census p1d, 2026-10-14).
                OutOfOrgans(wall, gbTubePts, x, 0.0023f);
                Debug.Log("Surgeo: biliary tube: junction " + _junction.ToString("F3") + ", cystic duct " + (line.DuctLength * 1000f).ToString("0") + " mm (" + ductWall.VertexCount + " vertices), neck " + _neck.ToString("F3") + ", fundus " + _fundus.ToString("F3") + "; gall bladder wall " + wall.VertexCount + " vertices.");

                // ---- the gall bladder wall (its neck rim free: the duct goes into it)
                var spec = new LayeredTissueSpec { Shell = true, PinRim = false, PinBottom = false, RefineEdgeLength = 0.0012f, RefineRadius = 0.0012f, ContinueRadius = 0.0015f, MinCutAdvance = 0.0006f };
                spec.Layers.Add(new TissueLayerSpec("Serosa and muscle", 0.0004f, 1, "Muscle", "Bile"));
                spec.Layers.Add(new TissueLayerSpec("Mucosa", 0.0005f, 1, "GenericSoft", "Mucosa"));
                Material bile = catalog.MaterialFor("Bile") ?? TissueMaterialLibrary.ForTissue("Bile");
                var mats = new[] { bile, TissueMaterialLibrary.ForTissue("Muscle"), TissueMaterialLibrary.ForTissue("Mucosa"), TissueMaterialLibrary.ForTissue("Mucosa") };
                ResetBloodLook(mats);
                _gb = CreateLayered("Gall bladder (hollow organ wall)", SaveMesh(wall, "GallbladderWall_Mesh"), spec, x.Group("Bile"), mats, true);
                _gb.gameObject.AddComponent<TissueBleeding>().SkinReach = 0.2f;
                // A soft hold on its rest shape (the gall bladder hangs from the liver, it does not sag); let go when it
                // comes off its bed.
                _support = _gb.gameObject.AddComponent<SoftBodyRestSupport>();
                _support.Compliance = 0.05f;
                x.LayeredBodies.Add(_gb);
                x.MainOrgan = _gb.GetComponent<SoftBodyObject>();
                x.SoftRest.Add(wall);

                // ---- the cystic duct (3.6 mm across, its wall 0.7 mm): held at the junction, its end in the neck follows
                // the gall bladder
                var dSpec = new LayeredTissueSpec { Shell = true, PinRim = true, PinBottom = false, RefineEdgeLength = 0.0009f, RefineRadius = 0.0009f, ContinueRadius = 0.0012f, MinCutAdvance = 0.0005f };
                dSpec.Layers.Add(new TissueLayerSpec("Wall", 0.0004f, 1, "Muscle", "Bile"));
                dSpec.Layers.Add(new TissueLayerSpec("Mucosa", 0.0003f, 1, "GenericSoft", "Mucosa"));
                var dMats = new[] { bile, TissueMaterialLibrary.ForTissue("Muscle"), TissueMaterialLibrary.ForTissue("Mucosa"), TissueMaterialLibrary.ForTissue("Mucosa") };
                _duct = CreateLayered("Cystic duct (hollow organ wall)", SaveMesh(ductWall, "CysticDuctWall_Mesh"), dSpec, x.Group("Bile"), dMats, true);
                _duct.gameObject.AddComponent<SoftBodyRestSupport>().Compliance = 0.05f;
                var dAnchors = _duct.gameObject.AddComponent<SheetAnchors>();
                dAnchors.Sheet = _duct.GetComponent<SoftBodyObject>();
                dAnchors.Follow = _gb.GetComponent<SoftBodyObject>();
                dAnchors.Space = x.Root;
                dAnchors.Radius = 0.0025f;
                dAnchors.Turn = true;
                // Its last 3 mm (in the neck) follow the gall bladder.
                Vector3 ductEnd = _ductLine[_ductLine.Length - 1];
                dAnchors.Linked = new[] { ductEnd, Vector3.Lerp(ductEnd, _ductLine[_ductLine.Length - 2], 0.6f) };
                x.LayeredBodies.Add(_duct);
                x.SoftRest.Add(ductWall);
                x.SoftDeepRest.Add(ductWall);

                // ---- its bed on the liver: the liver's surface within 6 mm of the gall bladder
                var bed = new List<Vector3>();
                foreach (var (part, go) in x.StaticParts)
                {
                    if (part.Look != "Liver") continue;
                    Mesh m = go.GetComponent<MeshFilter>().sharedMesh;
                    foreach (Vector3 v in m.vertices)
                    {
                        Vec3 p = CoreConvert.ToVec3(v);
                        if (p.y < 1.03f || p.y > 1.11f) continue;
                        if (NearestDistance(gb.Positions, p) < 0.006f) bed.Add(v);
                    }
                }
                _bedLine = _line.Skip(_neckIndex).ToArray();
                _bed = _gb.gameObject.AddComponent<TissueBed>();
                _bed.Layered = _gb;
                _bed.Space = x.Root;
                _bed.BedPoints = bed.ToArray();
                _bed.Line = _bedLine;
                _bed.Reach = 0.0045f;
                // The neck (Hartmann's pouch) and the fundus hang free of the liver; the body lies in the fossa. The
                // pouch's grasp, 12 % from the neck and 6 mm round, is free (at 8 % all 49 particles at the jaws lay in
                // the bed's bands, c51).
                _bed.FreeStart = 0.2f;
                _bed.FreeEnd = 0.18f;
                OrganSlide lift = LiverLift;
                _bed.LiftDirection = CoreConvert.ToVector3(lift.Direction);
                _bed.LiftDistance = lift.Distance;
                _bed.LiftRightFull = lift.RightFull; _bed.LiftRightNone = lift.RightNone; _bed.LiftLowFull = lift.LowFull; _bed.LiftLowNone = lift.LowNone;
                Debug.Log("Surgeo: gall bladder bed: " + bed.Count + " points of the liver's surface.");

                // ---- the cystic artery: from the top of the hepatic artery proper to the neck, behind and above the duct
                Vec3 haTop = haEntry?.Mesh != null ? Highest(CoreConvert.ToMeshData(haEntry.Mesh, "HA").Positions) : junction + new Vec3(0.01f, 0.025f, -0.01f);
                Vec3 arteryEnd = CoreConvert.ToVec3(_neck) + new Vec3(0f, 0.005f, 0.004f);
                Vec3[] arteryLine = BiliaryTree.Vessel(haTop, arteryEnd, new Vec3(0f, 0.3f, -1f), 0.004f, 0.0015f);
                // In front of the hepatic artery and portal vein (it lay up to 12 mm behind the lining); its end in the neck stays.
                InFrontOfCover(x, arteryLine, 0.0011f, 0.004f, 0.02f, i => Mathf.Min((Vec3.Distance(arteryLine[i], arteryEnd) - 0.004f) / 0.004f, (Vec3.Distance(arteryLine[i], haTop) - 0.002f) / 0.006f), "cystic artery");   // its first millimetres stay at the hepatic artery it rises from (it ended in the air in front of it, run dw50)
                _arteryLine = arteryLine.Select(p => CoreConvert.ToVector3(p)).ToArray();
                _arteryOrigin = _arteryLine[0];
                var arteryRadii = Enumerable.Repeat(0.0011f, arteryLine.Length).ToArray();
                MeshData arteryWall = HollowOrganMesh.Sweep(arteryLine, arteryRadii, 0.0012f, true, "CysticArtery");
                var aSpec = new LayeredTissueSpec { Shell = true, PinRim = true, PinBottom = false, RefineEdgeLength = 0.001f, RefineRadius = 0.001f, ContinueRadius = 0.0012f, MinCutAdvance = 0.0005f };
                aSpec.Layers.Add(new TissueLayerSpec("Adventitia and media", 0.0003f, 1, "Muscle", "Artery"));
                aSpec.Layers.Add(new TissueLayerSpec("Intima", 0.0002f, 1, "GenericSoft", "Artery"));
                Material artery = catalog.MaterialFor("Artery") ?? TissueMaterialLibrary.ForTissue("Artery");
                var aMats = new[] { artery, artery, artery, TissueMaterialLibrary.ForTissue("Mucosa") };
                ResetBloodLook(aMats);
                _artery = CreateLayered("Cystic artery", SaveMesh(arteryWall, "CysticArtery_Mesh"), aSpec, x.Group("Artery"), aMats, true);
                _artery.gameObject.AddComponent<TissueBleeding>().SkinReach = 0.2f;
                _artery.gameObject.AddComponent<SoftBodyRestSupport>().Compliance = 0.05f;
                var aAnchors = _artery.gameObject.AddComponent<SheetAnchors>();
                aAnchors.Sheet = _artery.GetComponent<SoftBodyObject>();
                aAnchors.Follow = _gb.GetComponent<SoftBodyObject>();
                aAnchors.Space = x.Root;
                aAnchors.Radius = 0.002f;
                aAnchors.Turn = true;
                // The artery's last 4 mm go into the gall bladder's wall at the neck: they follow it.
                aAnchors.Linked = _arteryLine.Where(p => Vector3.Distance(p, CoreConvert.ToVector3(arteryEnd)) < 0.004f).ToArray();
                x.LayeredBodies.Add(_artery);
                x.SoftRest.Add(arteryWall);
                x.SoftDeepRest.Add(arteryWall);

                // ---- the peritoneum over Calot's triangle: a sheet of fat and peritoneum from the duct up to the liver's
                // hilum, pinned at its root and at the junction, its free edge following the duct (and the neck).
                // 32 by 12 quads (cells about 1.3 by 1 mm): at 16 by 6 the sheet's buckles showed as 2 to 3 mm facets and
                // its cut strips as ragged, crinkled rims (the layered renderer draws the particles as they are).
                const int CalotAlong = 32, CalotAcross = 12;
                Vec3[] ductLine = line.Points.Take(line.Neck + 3).ToArray();
                float[] ductRadii = line.Radii.Take(line.Neck + 3).ToArray();
                // Up to the hilum level, not back into it: at (0.15, 1, 0.35) its root lay up to 25 mm behind the covered vessels
                // and moving it in front stood the sheet up into the field as a crumpled clump (sd31). -surgeo-lap-calot-back: as was.
                Vec3 calotUp = Array.IndexOf(Environment.GetCommandLineArgs(), "-surgeo-lap-calot-back") >= 0 ? new Vec3(0.15f, 1f, 0.35f) : new Vec3(0.15f, 1f, 0f);
                MesoSheet.Result sheet = MesoSheet.Build(ductLine, ductRadii, calotUp.Normalized, s => 0.011f - 0.003f * s, CalotAlong, CalotAcross, 0.25f, new Vec3(0f, 0f, 1f), 0.002f, "CalotPeritoneum");
                // In front of the covered vessels like the duct and artery it covers (its root behind the lining took the
                // sheet through it once they moved: behind_lining_new 3.5x, sd30).
                InFrontOfCover(x, sheet.Mesh.Positions, sheet.Mesh.Triangles, 0.0012f, 0.004f, 0.02f, i => 1f, "Calot's peritoneum");
                var cSpec = new LayeredTissueSpec { Shell = false, PinRim = false, PinBottom = false, AllowThroughCut = true, RefineEdgeLength = 0.0012f, RefineRadius = 0.0012f, ContinueRadius = 0.0018f, MinCutAdvance = 0.0006f };
                cSpec.Layers.Add(new TissueLayerSpec("Peritoneum", 0.0004f, 1, "Tendon", "Mucosa"));
                cSpec.Layers.Add(new TissueLayerSpec("Fat", 0.002f, 1, "Fat", "Fat"));
                Material fat = catalog.MaterialFor("Fat") ?? TissueMaterialLibrary.ForTissue("Fat");
                var cMats = new[] { fat, TissueMaterialLibrary.ForTissue("Mucosa"), fat, fat };
                ResetBloodLook(cMats);
                _calot = CreateLayered("Peritoneum over Calot's triangle", SaveMesh(sheet.Mesh, "CalotPeritoneum_Mesh"), cSpec, x.Group("Fat"), cMats, true);
                var cAnchors = _calot.gameObject.AddComponent<SheetAnchors>();
                cAnchors.Sheet = _calot.GetComponent<SoftBodyObject>();
                cAnchors.Follow = _duct.GetComponent<SoftBodyObject>();
                cAnchors.Space = x.Root;
                cAnchors.Turn = true;
                var pinned = new List<Vector3>();
                var linked = new List<Vector3>();
                var cuts = new List<Vector3>();
                const int across = CalotAcross;
                for (int i = 0; i < sheet.Mesh.VertexCount; i++)
                {
                    Vec2 st = sheet.Params[i];
                    Vector3 p = CoreConvert.ToVector3(sheet.Mesh.Positions[i]);
                    if (st.y > 0.999f || st.x < 0.001f) pinned.Add(p);
                    else if (st.y < 0.001f) linked.Add(p);
                }
                // The hook's lines: along the sheet a third and two thirds of the way up, from the neck to the junction.
                for (int k = across / 3; k <= 2 * across / 3; k += across / 3)
                    for (int a = CalotAlong; a >= 1; a -= 3 * CalotAlong / 16) cuts.Add(CoreConvert.ToVector3(sheet.Mesh.Positions[a * (across + 1) + k]));
                cAnchors.Pinned = pinned.ToArray();
                cAnchors.Linked = linked.ToArray();
                _calotCuts = cuts.ToArray();
                x.LayeredBodies.Add(_calot);
                x.SoftRest.Add(sheet.Mesh);
                Debug.Log("Surgeo: cystic artery " + _arteryLine.Length + " points from " + _arteryOrigin.ToString("F3") + "; Calot's peritoneum " + sheet.Mesh.VertexCount + " vertices (" + pinned.Count + " pinned, " + linked.Count + " on the duct), " + cuts.Count + " hook points.");
            }

            static Vec3 Centre(IEnumerable<Vec3> pts)
            {
                Vec3 s = default;
                int n = 0;
                foreach (Vec3 p in pts) { s += p; n++; }
                return n > 0 ? s * (1f / n) : s;
            }

            static Vec3 Nearest(IList<Vec3> pts, Vec3 q)
            {
                Vec3 best = pts[0];
                foreach (Vec3 p in pts) if (Vec3.DistanceSq(p, q) < Vec3.DistanceSq(best, q)) best = p;
                return best;
            }

            static Vec3 Farthest(IList<Vec3> pts, Vec3 q)
            {
                Vec3 best = pts[0];
                foreach (Vec3 p in pts) if (Vec3.DistanceSq(p, q) > Vec3.DistanceSq(best, q)) best = p;
                return best;
            }

            static Vec3 Highest(IList<Vec3> pts)
            {
                Vec3 best = pts[0];
                foreach (Vec3 p in pts) if (p.y > best.y) best = p;
                return best;
            }

            static float NearestDistance(IList<Vec3> pts, Vec3 q)
            {
                float best = float.MaxValue;
                foreach (Vec3 p in pts) best = Math.Min(best, Vec3.DistanceSq(p, q));
                return (float)Math.Sqrt(best);
            }

            public override IEnumerable<Vector3> CavitySeeds(LapContext x) => new[] { _gbCentre + new Vector3(0f, -0.01f, -0.04f), new Vector3(0f, 0.85f, -0.12f), new Vector3(0.05f, 1.05f, -0.17f) };

            public override LapPortSpec[] WorkingPorts(LapContext x) => new[]
            {
                // Epigastric, just right of the falciform; right subcostal in the midclavicular line; anterior axillary line.
                // Lower than the usual marks: the BodyParts3D liver hangs low (its edge about 9 cm under the xiphoid), and
                // from higher sites (1.13, 1.075, 1.01) the instruments' shafts went through its segments IV and V
                // (offline over the instruments' goals: 17 and 7 mm of shaft in the liver on average, 46 of 52 and 8 of 8
                // goals; from these, 0 mm, 2 of 52 and 1 of 8, and the anterior axillary 1 of 7).
                // "-surgeo-agent-ports" (at the scene's build): the working port where the agent's port planning put it
                // (AccessPlanner.ChooseSites over the tasks, offline on the baked fields, 2026-11-09): 2 cm further right
                // and 1 cm higher, clear of segment IV on every task's line.
                SurgeoCommandLine.Has("-surgeo-agent-ports") ? new LapPortSpec("Epigastric port 10 mm", -0.030f, 1.08f, 0.010f) { Incision = 0.012f } :
                new LapPortSpec("Epigastric port 10 mm", -0.012f, 1.07f, 0.010f) { Incision = 0.012f },
                new LapPortSpec("Right midclavicular port 5 mm", -0.071f, 1.015f, 0.005f) { Incision = 0.007f },
                new LapPortSpec("Right anterior axillary port 5 mm", -0.116f, 0.99f, 0.005f) { Incision = 0.007f },
            };

            public override Vector3 PortAim(LapContext x) => _neck;

            public override LapDirector.ScopeShot[] Shots(LapContext x) => new[]
            {
                new LapDirector.ScopeShot { Name = "Gall bladder", Target = _gbCentre + new Vector3(0f, 0f, -0.01f), Distance = 0.09f },
                new LapDirector.ScopeShot { Name = "Calot's triangle", Target = Vector3.Lerp(_junction, _neck, 0.5f) + new Vector3(0f, 0.004f, -0.006f), Distance = 0.06f },
                new LapDirector.ScopeShot { Name = "Liver edge", Target = _fundus + new Vector3(0.02f, 0.01f, -0.02f), Distance = 0.10f },
                new LapDirector.ScopeShot { Name = "Epigastric port", Target = DomedFront(x.Front, x.Dome, -0.012f, 1.07f) + new Vector3(0f, 0f, 0.03f), Distance = 0.08f },
                new LapDirector.ScopeShot { Name = "Left upper quadrant", Target = new Vector3(0.06f, 1.06f, -0.15f), Distance = 0.11f },
            };

            /// <summary>The survey looks at the right upper quadrant (the gall bladder under the liver), the liver's edge and the left upper quadrant.</summary>
            public override Vector3[] Survey(LapContext x) => new[] { _gbCentre + new Vector3(0f, 0f, -0.02f), _fundus + new Vector3(0.02f, 0.01f, -0.02f), new Vector3(0.06f, 1.06f, -0.15f) };

            public override LapSurgeonBase BuildSurgeon(LapContext x, LapSet set, out LapProcedure procedureOut)
            {
                LapInstrument graspLat = set.Lay(LapInstrumentFactory.Grasper("Grasper (anterior axillary port): fundus"));
                LapInstrument graspMed = set.Lay(LapInstrumentFactory.Grasper("Grasper (midclavicular port): Hartmann's pouch"));
                LapInstrument hook = set.Lay(LapInstrumentFactory.Hook("L hook electrode"));
                LapInstrument maryland = set.Lay(LapInstrumentFactory.Maryland("Maryland dissector"));
                LapInstrument clipper = set.Lay(LapInstrumentFactory.ClipApplier("Clip applier 10 mm", out Transform clip, out Transform barA, out Transform barB));
                LapInstrument scissors = set.Lay(LapInstrumentFactory.Scissors("Laparoscopic scissors"));
                LapInstrument bag = set.Lay(LapInstrumentFactory.BagIntroducer("Retrieval bag", out Transform pouch));
                LapInstrument suction = set.Lay(LapInstrumentFactory.Suction("Suction irrigation"));
                pouch.gameObject.SetActive(false);

                // The liver bed's raw surface (an HDRP decal over the fossa, shown as the gall bladder comes off it).
                GameObject bedDecal = null;
                if (SurgeoHdrpSetup.IsActive)
                {
                    Material bedMat = LapDecals.LiverBed(AssetFolder + "/Decals");
                    // Over the body and the fundus only: a box that reached the neck put the raw surface on the
                    // peritoneum over the hepatoduodenal ligament next to it (a dark patch on the lining).
                    Vector3 c = x.W(Vector3.Lerp(_neck, _fundus, 0.6f) + new Vector3(0f, 0.006f, 0.004f));
                    Vector3 along = (x.W(_fundus) - x.W(_neck)).normalized;
                    Vector3 down = x.Root.TransformDirection(new Vector3(0f, -0.6f, -0.8f)).normalized;
                    bedDecal = new GameObject("Liver bed (raw surface)");
                    bedDecal.transform.SetParent(set.Root, false);
                    bedDecal.transform.SetPositionAndRotation(c, Quaternion.LookRotation(-down, along));
                    var d = bedDecal.AddComponent<UnityEngine.Rendering.HighDefinition.DecalProjector>();
                    d.material = bedMat;
                    d.size = new Vector3(0.026f, 0.8f * Vector3.Distance(x.W(_neck), x.W(_fundus)) + 0.004f, 0.014f);
                    d.pivot = Vector3.zero;
                    d.fadeFactor = 0f;
                }

                var go = new GameObject("Laparoscopic Surgeon");
                var pieces = go.AddComponent<AppendectomyProcedure>();
                pieces.Appendix = _duct;
                pieces.LogMarkers = false;
                pieces.enabled = false;
                var procedure = go.AddComponent<LapCholecystectomyProcedure>();
                procedure.Gallbladder = _gb;
                procedure.Duct = _duct;
                procedure.Artery = _artery;
                procedure.Calot = _calot;
                procedure.Bed = _bed;
                procedure.Pieces = pieces;
                procedureOut = procedure;

                var surgeon = go.AddComponent<LapCholeSurgeon>();
                surgeon.GrasperLateral = graspLat; surgeon.GrasperMedial = graspMed; surgeon.Hook = hook; surgeon.Maryland = maryland;
                surgeon.ClipApplier = clipper; surgeon.Clip = clip; surgeon.ClipBarA = barA; surgeon.ClipBarB = barB;
                surgeon.Scissors = scissors; surgeon.Bag = bag; surgeon.BagPouch = pouch; surgeon.Suction = suction;
                surgeon.Gallbladder = _gb;
                surgeon.Duct = _duct;
                surgeon.DuctLine = _ductLine;
                surgeon.Artery = _artery;
                surgeon.Calot = _calot;
                surgeon.Bed = _bed;
                surgeon.GallbladderSupport = _support;
                surgeon.BedDecal = bedDecal;
                surgeon.Pieces = pieces;
                surgeon.Procedure = procedure;
                surgeon.BiliaryLine = _line;
                surgeon.NeckIndex = _neckIndex;
                surgeon.ArteryLine = _arteryLine;
                surgeon.CalotCuts = _calotCuts;
                if (_bed != null && x.Moves.TryGetValue("Liver lift", out MeshBlend liverLift)) _bed.Follow = liverLift;
                surgeon.LiverLift = x.Moves.TryGetValue("Liver lift", out MeshBlend ll) ? ll : null;
                return surgeon;
            }
        }
    }
}
