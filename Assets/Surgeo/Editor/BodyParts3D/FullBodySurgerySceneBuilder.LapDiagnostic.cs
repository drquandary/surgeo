using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Tissue;
using Surgeo.Demo;
using Surgeo.Editor.Rendering;
using Surgeo.Runtime;

namespace Surgeo.Editor.BodyParts3D
{
    public static partial class FullBodySurgerySceneBuilder
    {
        public const string LapDiagnosticScenePath = "Assets/Surgeo/Scenes/FullBodyLapDiagnostic.unity";
        public const string LapDiagnosticAssetFolder = "Assets/Surgeo/Generated/FullBodyLapDiagnostic";

        /// <summary>
        /// Diagnostic laparoscopy with a peritoneal biopsy: three ports (umbilicus 12 mm for the scope, right lower
        /// quadrant 5 mm, suprapubic 5 mm); the table tilted head down and right side down (the small bowel slides out of
        /// the left lower quadrant); a look at all four quadrants; a nodule on the parietal peritoneum of the left lateral
        /// wall (a small layered patch on the lining, its rim held) grasped, tented, cut free round its base with scissors
        /// and drawn out through the right lower port. The site is found on the lining as built (<see cref="AfterLining"/>):
        /// the lining point the scope sees from under the umbilicus, that both working ports reach through the gas and
        /// that the gas does not move, nearest the left paracolic gutter. The surgeon is <see cref="LapDiagnosticSurgeon"/>.
        /// </summary>
        public sealed class LapDiagnosticCase : LapCase
        {
            public override string Key => "diagnostic";
            public override string Title => "Diagnostic laparoscopy with peritoneal biopsy";
            public override string ScenePath => LapDiagnosticScenePath;
            public override string AssetFolder => LapDiagnosticAssetFolder;
            public override string LoggerName => "fullbody_lap_diagnostic";
            public override string Instructions =>
                "Diagnostic laparoscopy with a peritoneal biopsy on the full body patient (all BodyParts3D parts on the table). P plays the operation, Backspace resets.\n" +
                "V switches between the room and the laparoscope's picture. F1 surgeon, F2 abdomen, F3 full body, F4 room; F5 to F7 scope views.\n" +
                "Simulated: a nodule on the parietal peritoneum of the left lateral wall (grasped, tented, cut free and taken out). The abdominal wall rises as the abdomen fills with gas and the small bowel slides out of the left lower quadrant when the table tilts.";

            /// <summary>Head down, right side down: the small bowel of the left lower abdomen slides up and to the right.</summary>
            public override OrganSlide Tilt => new OrganSlide { Direction = new Vec3(-0.75f, 0.6f, 0.1f).Normalized, Distance = LapBowelSlide, RightFull = 0.02f, RightNone = -0.06f, LowFull = 0.90f, LowNone = 1.0f };
            public override bool Tilts(BodyPartEntry p) => LapIsSmallBowel(p);

            /// <summary>Where the site is looked for: the left paracolic gutter, behind the descending colon's level.</summary>
            static readonly Vector3 WantedSite = new Vector3(0.11f, 0.90f, -0.07f);
            /// <summary>The patch: radius (m) with its rim held, the ring (m) the scissors cut along, lattice spacing (m).</summary>
            const float PatchRadius = 0.014f, PatchSpacing = 0.0016f;
            /// <summary>The cut line and the held arc of the rim below it (m, along the patch's up, from its middle).</summary>
            const float CutBelow = -0.005f, PinBelow = -0.009f;
            /// <summary>Gap (m) between the lining and the patch's lower face, and the nodule's rise (m) at its middle.</summary>
            // PatchGap 0.8 mm left the cut edge 3.6 mm behind the lining once the gas was let out (dx10; the site may move 3 mm).
            const float PatchGap = 0.0016f, NoduleRise = 0.0025f;
            /// <summary>The ring (m, from the patch's middle) the scissors cut round the base on in the dissect world, and its points.</summary>
            const float RingRadius = 0.007f;
            const int RingPoints = 24;

            // What AfterLining made, for the ports, the views and the surgeon (catalog frame).
            Vector3 _site = WantedSite, _normal = new Vector3(-1f, 0f, 0f), _centre = WantedSite;
            Vector3[] _ring = Array.Empty<Vector3>(), _baseRing = Array.Empty<Vector3>();
            LayeredTissueBody _patch;
            SoftBodyRestSupport _support;

            /// <summary>Nothing before the lining: the patch lies on it (AfterLining).</summary>
            public override void BuildSoft(LapContext x) { }

            public override IEnumerable<Vector3> CavitySeeds(LapContext x) => new[] { new Vector3(0f, 0.85f, -0.12f) };

            public override void AfterLining(LapContext x)
            {
                MeshFilter liningFilter = x.Lining != null ? x.Lining.GetComponent<MeshFilter>() : null;
                if (liningFilter == null || liningFilter.sharedMesh == null) { Debug.LogError("Surgeo: the diagnostic laparoscopy needs the lining for its biopsy site."); return; }
                Mesh liningMesh = liningFilter.sharedMesh, liningFlat = null;
                foreach (MeshBlend.Entry e in x.Insufflation.Entries) if (e.Filter == liningFilter) liningFlat = e.From;
                Vector3[] lv = liningMesh.vertices, lf = liningFlat != null ? liningFlat.vertices : lv;
                int[] lt = liningMesh.triangles;

                // ---- the triangles a ray from the scope may meet: the lining and the organs in their final shapes
                var lo = new Vector3(-0.2f, 0.75f, -0.25f);
                var hi = new Vector3(0.2f, 1.15f, 0.05f);
                var tris = new List<Tri>();
                bool InBox(Vector3 a, Vector3 b, Vector3 c)
                {
                    Vector3 mn = Vector3.Min(a, Vector3.Min(b, c)), mx = Vector3.Max(a, Vector3.Max(b, c));
                    return mx.x >= lo.x && mn.x <= hi.x && mx.y >= lo.y && mn.y <= hi.y && mx.z >= lo.z && mn.z <= hi.z;
                }
                for (int k = 0; k + 2 < lt.Length; k += 3)
                    if (InBox(lv[lt[k]], lv[lt[k + 1]], lv[lt[k + 2]])) tris.Add(new Tri(lv[lt[k]], lv[lt[k + 1]], lv[lt[k + 2]], k / 3));
                int liningTris = tris.Count;
                Mesh Final(GameObject go)
                {
                    var f = go.GetComponent<MeshFilter>();
                    foreach (MeshBlend b in new[] { x.Tilt }.Concat(x.Moves.Values))
                        if (b != null) foreach (MeshBlend.Entry e in b.Entries) if (e.Filter == f) return e.To;
                    return f != null ? f.sharedMesh : null;
                }
                foreach (var (part, go) in x.StaticParts)
                {
                    if (part == null || go == null || !LapIsOrgan(part)) continue;
                    Mesh m = Final(go);
                    if (m == null || !m.bounds.Intersects(new Bounds((lo + hi) * 0.5f, hi - lo))) continue;
                    Vector3[] v = m.vertices;
                    int[] t = m.triangles;
                    for (int k = 0; k + 2 < t.Length; k += 3)
                        if (InBox(v[t[k]], v[t[k + 1]], v[t[k + 2]])) tris.Add(new Tri(v[t[k]], v[t[k + 1]], v[t[k + 2]], -1));
                }

                // ---- candidate sites: lining the scope sees from under the umbilicus, in the lower abdomen on either side,
                // that the gas hardly moves; of those, the ones both working ports (on the other side) reach through the gas
                // at a fair angle to the wall, the nearest the left paracolic gutter (dx1: only the left lower quadrant was
                // searched, one site was seen, beside the descending colon, and the scissors' shaft went through the colon).
                Vector3 eye = x.UmbilicusDomed + new Vector3(0f, 0f, 0.035f);
                var candidates = new List<(Vector3 p, Vector3 n, float score)>();
                int organFirst = 0, nothing = 0, farOff = 0, slanted = 0, moving = 0;
                for (float cx = -0.15f; cx <= 0.151f; cx += 0.02f)
                {
                    if (Mathf.Abs(cx) < 0.05f) continue;
                    for (float cy = 0.82f; cy <= 1.001f; cy += 0.02f)
                        for (float cz = -0.14f; cz <= -0.019f; cz += 0.02f)
                        {
                            Vector3 dir = (new Vector3(cx, cy, cz) - eye).normalized;
                            if (!Cast(tris, eye, dir, 0.3f, out float dist, out int hit)) { nothing++; continue; }
                            if (tris[hit].Lining < 0) { organFirst++; continue; }
                            if (dist < 0.06f || dist > 0.2f) { farOff++; continue; }
                            Tri tr = tris[hit];
                            Vector3 n = tr.Normal;
                            if (Vector3.Dot(n, dir) > 0f) n = -n;
                            if (Vector3.Dot(n, -dir) < 0.3f) { slanted++; continue; }
                            Vector3 p = eye + dir * dist;
                            // The gas must hardly move it (the lining's flat shape there is about its domed one). At 1.5 mm no site
                            // the ports reach was left (dx11).
                            int ti = tr.Lining * 3;
                            float moved = Mathf.Max((lv[lt[ti]] - lf[lt[ti]]).magnitude, Mathf.Max((lv[lt[ti + 1]] - lf[lt[ti + 1]]).magnitude, (lv[lt[ti + 2]] - lf[lt[ti + 2]]).magnitude));
                            if (moved > 0.003f) { moving++; continue; }
                            candidates.Add((p, n, (p - WantedSite).magnitude));
                        }
                }
                candidates.Sort((a, b) => a.score.CompareTo(b.score));
                bool reached = false;
                int tried = 0, blocked = 0, steep = 0;
                foreach (var (p, n, score) in candidates)
                {
                    tried++;
                    bool all = true;
                    foreach (LapPortSpec spec in PortsFor(p))
                    {
                        Vector3 skin = DomedFront(x.Front, x.Dome, spec.Skin.x, spec.Skin.y);
                        Vector3 d = p - skin;
                        float len = d.magnitude;
                        d /= len;
                        if (Vector3.Dot(d, -n) < 0.25f) { steep++; all = false; break; }
                        Vector3 from = skin + d * 0.04f;
                        float span = len - 0.04f - 0.02f;
                        if (span > 0f && Cast(tris, from, d, span, out _, out _)) { blocked++; all = false; break; }
                    }
                    if (!all) continue;
                    _site = p; _normal = n; reached = true;
                    break;
                }
                if (!reached && candidates.Count > 0) { _site = candidates[0].p; _normal = candidates[0].n; }
                _left = _site.x > 0f;
                Debug.Log("Surgeo: peritoneal biopsy site " + _site.ToString("F3") + " (catalog), normal " + _normal.ToString("F2") + ", " + (_site - WantedSite).magnitude.ToString("0.000") + " m from the gutter point; " + candidates.Count + " sites the scope sees (rays: " + organFirst + " met an organ first, " + nothing + " nothing, " + farOff + " too near or far, " + slanted + " too slanted, " + moving + " moved by the gas), " + tried + " tried (" + blocked + " blocked, " + steep + " too steep for a port), " +
                          (reached ? "both ports reach it through the gas" : candidates.Count > 0 ? "NO site both ports reach: the nearest seen taken" : "NO site seen: the gutter point taken") + " (" + liningTris + " lining and " + (tris.Count - liningTris) + " organ triangles).");

                // ---- the patch: a disc of lattice points on the lining, a nodule raised in its middle
                Vector3 nrm = _normal.normalized;
                Vector3 u = Vector3.Cross(nrm, Vector3.up);
                if (u.sqrMagnitude < 1e-6f) u = Vector3.Cross(nrm, Vector3.right);
                u.Normalize();
                Vector3 v2 = Vector3.Cross(nrm, u);
                var near = tris.Where(t => t.Lining >= 0 && (t.A - _site).sqrMagnitude < 0.04f * 0.04f).ToList();
                var specLayers = new LayeredTissueSpec { Shell = false, PinRim = false, PinBottom = false, AllowThroughCut = true, RefineEdgeLength = 0.0012f, RefineRadius = 0.0012f, ContinueRadius = 0.003f, MinCutAdvance = 0.0006f };
                specLayers.Layers.Add(new TissueLayerSpec("Peritoneum", 0.0005f, 1, "Tendon", "Fascia"));
                specLayers.Layers.Add(new TissueLayerSpec("Nodule", 0.0015f, 1, "Fat", "Fat"));
                float thick = 0.002f;
                var index = new Dictionary<(int, int), int>();
                var pos = new List<Vec3>();
                var flat = new List<Vector2>();
                int span2 = Mathf.CeilToInt(PatchRadius / PatchSpacing) + 2;
                float s3 = Mathf.Sqrt(3f) * 0.5f;
                Vector3 Surface(Vector2 q)
                {
                    Vector3 o = _site + u * q.x + v2 * q.y;
                    return Cast(near, o + nrm * 0.03f, -nrm, 0.06f, out float t, out _) ? o + nrm * (0.03f - t) : o;
                }
                for (int j = -span2; j <= span2; j++)
                    for (int i = -span2 * 2; i <= span2 * 2; i++)
                    {
                        var q = new Vector2((i + 0.5f * j) * PatchSpacing, j * s3 * PatchSpacing);
                        if (q.magnitude > PatchRadius + 1e-6f) continue;
                        float r = q.magnitude;
                        Vector3 p = Surface(q) + nrm * (PatchGap + thick + NoduleRise * Mathf.Exp(-(r / 0.005f) * (r / 0.005f)));
                        index[(i, j)] = pos.Count;
                        pos.Add(CoreConvert.ToVec3(p));
                        flat.Add(q);
                    }
                var tri = new List<int>();
                foreach (var kv in index)
                {
                    var (i, j) = kv.Key;
                    if (index.TryGetValue((i + 1, j), out int b) && index.TryGetValue((i, j + 1), out int c)) { tri.Add(kv.Value); tri.Add(b); tri.Add(c); }
                    if (index.TryGetValue((i + 1, j), out int b2) && index.TryGetValue((i + 1, j + 1), out int d2) && index.TryGetValue((i, j + 1), out int c2)) { tri.Add(b2); tri.Add(d2); tri.Add(c2); }
                }
                var patchMesh = new MeshData(pos.ToArray(), tri.ToArray(), "PeritonealNodule");
                Material fascia = TissueMaterialLibrary.ForTissue("Fascia"), fat = x.Catalog.MaterialFor("Fat") ?? TissueMaterialLibrary.ForTissue("Fat");
                var mats = new[] { fascia, fascia, fat, fat };
                ResetBloodLook(mats);
                _patch = CreateLayered("Peritoneal nodule (biopsy)", SaveMesh(patchMesh, "PeritonealNodule_Mesh"), specLayers, x.Group("Fat"), mats, true);
                _support = _patch.gameObject.AddComponent<SoftBodyRestSupport>();
                _support.Compliance = 0.05f;
                // Held at its lower edge only (the arc of the rim below the cut line): one straight cut across the base
                // then frees the nodule (the layered cutter does not join incisions that meet: a ring of cuts, an octagon
                // of crossing cuts and a # of cuts across the whole patch all left it in one piece, BiopsyRingCutTests).
                var anchors = _patch.gameObject.AddComponent<SheetAnchors>();
                anchors.Sheet = _patch.GetComponent<SoftBodyObject>();
                anchors.Space = x.Root;
                var pinned = new List<Vector3>();
                for (int m = 0; m < flat.Count; m++)
                    if (flat[m].magnitude > PatchRadius - PatchSpacing * 1.2f && flat[m].y < PinBelow) pinned.Add(CoreConvert.ToVector3(pos[m]));
                anchors.Pinned = pinned.ToArray();
                anchors.Radius = 0.0012f;
                x.LayeredBodies.Add(_patch);
                x.MainOrgan = _patch.GetComponent<SoftBodyObject>();
                x.SoftRest.Add(patchMesh);
                // The line the scissors cut along: straight across the base, from beyond the rim to beyond the rim.
                var line = new List<Vector3>();
                for (int k = 0; k <= 12; k++)
                {
                    var q = new Vector2(Mathf.Lerp(-PatchRadius - 0.003f, PatchRadius + 0.003f, k / 12f), CutBelow);
                    line.Add(Surface(q) + nrm * (PatchGap + thick));
                }
                _ring = line.ToArray();
                // The closed ring round the base (top surface), for the cut on the moving tissue in the dissect world: there a
                // closed ring of sweeps parts the lattice's blocks all round and frees the nodule.
                var ring = new List<Vector3>();
                for (int k = 0; k < RingPoints; k++)
                {
                    float ang = 2f * Mathf.PI * k / RingPoints;
                    var q = new Vector2(RingRadius * Mathf.Cos(ang), RingRadius * Mathf.Sin(ang));
                    ring.Add(Surface(q) + nrm * (PatchGap + thick + NoduleRise * Mathf.Exp(-(RingRadius / 0.005f) * (RingRadius / 0.005f))));
                }
                _baseRing = ring.ToArray();
                _centre = CoreConvert.ToVector3(pos[flat.Select((q, m) => (q.sqrMagnitude, m)).Min().m]);
                Debug.Log("Surgeo: peritoneal nodule patch " + patchMesh.VertexCount + " vertices, " + patchMesh.TriangleCount + " triangles, " + (PatchRadius * 2000f).ToString("0") + " mm across, centre " + _centre.ToString("F3") + "; " + pinned.Count + " rim points held, cut line " + (-CutBelow * 1000f).ToString("0.0") + " mm below the middle.");
            }

            readonly struct Tri
            {
                public readonly Vector3 A, B, C;
                public readonly int Lining;
                public Tri(Vector3 a, Vector3 b, Vector3 c, int lining) { A = a; B = b; C = c; Lining = lining; }
                public Vector3 Normal => Vector3.Cross(B - A, C - A).normalized;
            }

            /// <summary>The nearest triangle a ray meets within reach (Moller and Trumbore).</summary>
            static bool Cast(List<Tri> tris, Vector3 o, Vector3 d, float reach, out float dist, out int hit)
            {
                dist = reach; hit = -1;
                for (int k = 0; k < tris.Count; k++)
                {
                    Tri t = tris[k];
                    Vector3 e1 = t.B - t.A, e2 = t.C - t.A, h = Vector3.Cross(d, e2);
                    float det = Vector3.Dot(e1, h);
                    if (det > -1e-12f && det < 1e-12f) continue;
                    float inv = 1f / det;
                    Vector3 s = o - t.A;
                    float a = Vector3.Dot(s, h) * inv;
                    if (a < 0f || a > 1f) continue;
                    Vector3 q = Vector3.Cross(s, e1);
                    float b = Vector3.Dot(d, q) * inv;
                    if (b < 0f || a + b > 1f) continue;
                    float tt = Vector3.Dot(e2, q) * inv;
                    if (tt <= 1e-5f || tt >= dist) continue;
                    dist = tt; hit = k;
                }
                return hit >= 0;
            }

            /// <summary>The site is on the left (the ports on the right), else on the right (the ports on the left).</summary>
            bool _left = true;

            /// <summary>
            /// The working ports for a site: the grasper's in the lower quadrant of the other side lateral to the rectus,
            /// the scissors' suprapubic; both aim across at the wall.
            /// </summary>
            static LapPortSpec[] PortsFor(Vector3 site) => new[]
            {
                site.x > 0f ? new LapPortSpec("Right lower port 5 mm", -0.075f, 0.875f, 0.005f) { Incision = 0.007f } : new LapPortSpec("Left lower port 5 mm", 0.075f, 0.875f, 0.005f) { Incision = 0.007f },
                new LapPortSpec("Suprapubic port 5 mm", 0.0f, 0.835f, 0.005f) { Incision = 0.007f },
            };

            public override LapPortSpec[] WorkingPorts(LapContext x) => PortsFor(_left ? WantedSite : new Vector3(-WantedSite.x, WantedSite.y, WantedSite.z));

            public override Vector3 PortAim(LapContext x) => _centre;

            static readonly Vector3 RightUpper = new Vector3(-0.07f, 1.06f, -0.12f), LeftUpper = new Vector3(0.07f, 1.06f, -0.12f),
                RightLower = new Vector3(-0.07f, 0.88f, -0.10f), Pelvis = new Vector3(0f, 0.82f, -0.10f);

            public override LapDirector.ScopeShot[] Shots(LapContext x) => new[]
            {
                new LapDirector.ScopeShot { Name = "Biopsy site", Target = _centre + _normal * 0.004f, Distance = 0.07f },
                new LapDirector.ScopeShot { Name = "Right upper quadrant", Target = RightUpper, Distance = 0.11f },
                new LapDirector.ScopeShot { Name = "Left upper quadrant", Target = LeftUpper, Distance = 0.11f },
                new LapDirector.ScopeShot { Name = "Pelvis", Target = Pelvis, Distance = 0.10f },
                new LapDirector.ScopeShot { Name = "Right lower quadrant", Target = RightLower, Distance = 0.10f },
            };

            // Not the nodule itself: the line of sight to it pushed the jejunum into the patch (7 mm, dx8 and dx10).
            public override Vector3[] Survey(LapContext x) => new[] { RightUpper, Pelvis, LeftUpper };

            public override LapSurgeonBase BuildSurgeon(LapContext x, LapSet set, out LapProcedure procedureOut)
            {
                LapInstrument grasper = set.Lay(LapInstrumentFactory.Grasper(_left ? "Atraumatic grasper (right lower port)" : "Atraumatic grasper (left lower port)"));
                LapInstrument scissors = set.Lay(LapInstrumentFactory.Scissors("Laparoscopic scissors (suprapubic port)"));

                var go = new GameObject("Laparoscopic Surgeon");
                // Counts the patch's pieces (the held rim and the cut free nodule).
                var pieces = go.AddComponent<AppendectomyProcedure>();
                pieces.Appendix = _patch;
                pieces.LogMarkers = false;
                pieces.enabled = false;
                var procedure = go.AddComponent<LapDiagnosticProcedure>();
                procedure.Nodule = _patch;
                procedure.Pieces = pieces;
                procedureOut = procedure;

                var surgeon = go.AddComponent<LapDiagnosticSurgeon>();
                surgeon.Grasper = grasper;
                surgeon.Scissors = scissors;
                surgeon.Nodule = _patch;
                surgeon.NoduleSupport = _support;
                surgeon.Pieces = pieces;
                surgeon.Procedure = procedure;
                surgeon.NoduleCentre = _centre;
                surgeon.NoduleNormal = _normal;
                surgeon.CutRing = _ring;
                surgeon.BaseRing = _baseRing;
                surgeon.Quadrants = new[] { RightUpper, LeftUpper, Pelvis, _left ? RightLower : new Vector3(-RightLower.x, RightLower.y, RightLower.z) };
                surgeon.SiteOnLeft = _left;
                return surgeon;
            }
        }
    }
}
