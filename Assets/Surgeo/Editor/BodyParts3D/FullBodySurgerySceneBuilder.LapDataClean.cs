using System;
using System.Collections.Generic;
using System.IO;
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
using SimulationMode = Surgeo.Core.Deformable.SimulationMode;

namespace Surgeo.Editor.BodyParts3D
{
    public static partial class FullBodySurgerySceneBuilder
    {
        public sealed partial class LapDataCase
        {
            // Clean mode's builders (option C) and the world's settings derived from what they made. The rest of the case,
            // its old builders and the code both share, is in FullBodySurgerySceneBuilder.LapData.cs.

            /// <summary>Clean mode's tissues by structure name (in place of _body).</summary>
            readonly Dictionary<string, WorldTissue> _world = new Dictionary<string, WorldTissue>();

            /// <summary>
            /// Clean mode (-surgeo-world-clean on the scene build, option C): the structures are made as tissues of the
            /// particle world (<see cref="WorldTissue"/>: a closed rest mesh in place, a renderer for its materials), with no
            /// old soft body, layered body, anchors or rest support. The dissect world builds from them alone.
            /// </summary>
            static bool WorldClean => Array.IndexOf(Environment.GetCommandLineArgs(), "-surgeo-world-clean") >= 0;
            /// <summary>The spacing (m) of the clean tissues' made surfaces (the rod's rings, the slab's grid and rim): their
            /// vertices ride in the world's lattice as the tissue's surface points, so no more than about 1 mm apart. The
            /// old tube wall's sweep spacing.</summary>
            const float WorldSpacing = 0.0009f;
            /// <summary>The longest edge (m) a clean organ's catalog mesh keeps: longer ones are split, as long as the
            /// diagonals of the rod's and the slab's 0.9 mm grids. The spleen's catalog mesh (FJ2561, 689 vertices, edges
            /// 5.4 mm mean and up to 31 mm) becomes 28,298 vertices with edges of 0.86 mm mean; 1.0 mm made 55,797 (offline,
            /// 2026-11-20).</summary>
            const float WorldEdge = 0.0014f;
            /// <summary>How far (m) a clean tube's end goes on into the tissue it ends at (EndAt), so their particles touch and
            /// the two share blocks (the old path linked them with SheetAnchors instead).</summary>
            const float WorldInto = 0.002f;
            /// <summary>The fine lattice's spacing (m): the world's coarse 2 mm over the default divisor 4 (-surgeo-dissect-world-fine; WriteWorldArgs raises the divisor for thinner tissue, which only makes it finer). The pin reach and the slab thickness take it from here; if the coarse spacing or the default divisor change, change this.</summary>
            const float FineH = 0.0005f;
            /// <summary>How far (m) the cut's passes 2 and 3 shift a seam sideways; the pin drop widens by it.</summary>
            const float SeamShift = 0.0015f;
            /// <summary>The world's coarse lattice spacing (m) the builder assumes (-surgeo-dissect-world 2 mm).</summary>
            const float WorldCoarseH = 0.002f;
            /// <summary>
            /// The least width (m) across a sheet for a seam and the pins to have room: the seam's place off the tissue (the join reach + 0.5 mm) and, on the
            /// pinned side of it, the pin drop (setIn: the pin reach + 2 fine spacings). One function for the trim, the per-column check and the log.
            /// </summary>
            static float SheetMinFreeWidth(float setIn) => WorldTissue.SheetJoinReach(FineH) + 0.0005f + setIn;

            /// <summary>
            /// Clean mode: the world's main tissue as the old path chose its main organ, the target when it is an organ,
            /// else the first organ made.
            /// </summary>
            void FinishClean(LapContext x)
            {
                if (_world.Count > 0 && !_world.Values.Any(t => t != null && t.Main))
                {
                    WorldTissue first = _f.Structures.Where(st => st.Builder == "organ" && _world.ContainsKey(st.Name)).Select(st => _world[st.Name]).FirstOrDefault();
                    if (first != null) { first.Main = true; Debug.Log("Surgeo: data case: clean mode: the target '" + _f.Target + "' is not an organ; '" + first.TissueName + "' is the world's main tissue."); }
                }
                Debug.Log("Surgeo: data case '" + _f.Key + "': clean mode (option C): " + _world.Count + " world tissues (" + string.Join(", ", _world.Values.Where(t => t != null).Select(t => t.TissueName + (t.Main ? " main" : "") + (t.Fine ? " fine" : "") + (t.Pinned.Length > 0 ? ", " + t.Pinned.Length + " pins of " + (t.PinRadius * 1000f).ToString("0.0") + " mm" : ""))) + "); no old soft body.");
                try { WriteWorldArgs(x); }
                catch (Exception e) { Debug.LogError("Surgeo: data case '" + _f.Key + "': the world's settings not derived: " + e); }
            }

            /// <summary>
            /// Clean mode's organ: the part's catalog mesh as a tissue of the world, where the old body lay (under its look's
            /// group, in the catalog frame), with the old body's material. Its edges are split to 1.4 mm or less (the same
            /// surface, every catalog vertex kept in place): its vertices are the tissue's surface points in the lattice.
            /// The world fills it by voxelizing it; the catalog's spleen is closed once its 22 seam vertices are welded.
            /// No rest support: the world holds it (as its main tissue, or through the blocks it shares).
            /// </summary>
            void BuildOrganClean(LapContext x, DataStructureSpec s)
            {
                BodyPartEntry e = s.Parts.Length > 0 ? PartFor(x, s.Parts[0], "organ '" + s.Name + "'") : null;
                if (e?.Mesh == null) { Debug.LogError("Surgeo: data case: organ '" + s.Name + "' has no part " + string.Join(",", s.Parts) + "."); return; }
                string look = string.IsNullOrEmpty(s.Look) ? e.Look : s.Look;
                MeshData rest = CoreConvert.ToMeshData(e.Mesh, e.Id);
                MeshData surface = SplitLongEdges(rest, WorldEdge, out int passes);
                string restNote = MeshNote(rest);
                CheckCtClosed(e, restNote, "organ '" + s.Name + "'", s.Name == _f.Target);
                Material mat = x.Catalog.MaterialFor(look) ?? TissueMaterialLibrary.ForTissue(look);
                var mats = new Material[Math.Max(1, surface.SubMeshCount)];
                for (int i = 0; i < mats.Length; i++) mats[i] = mat;
                WorldTissue t = MakeTissue(Pretty(s.Name) + " " + e.Id, s.Name, surface, Pretty(s.Name) + "_" + e.Id, x.Group(look), mats, false, "organ");
                t.Main = s.Name == _f.Target;
                x.SoftRest.Add(rest);
                _world[s.Name] = t;
                _rest[s.Name] = rest;
                _centre[s.Name] = e.Mesh.bounds.center;
                Debug.Log("Surgeo: data case: clean organ '" + s.Name + "' from " + e.Name + (t.Main ? " (the world's main tissue)" : "") + ": catalog mesh " + restNote + "; split " + passes + " times: " + MeshNote(surface) + ".");
            }

            /// <summary>
            /// Clean mode's tube: a solid rod (the world has no bore to keep: a vessel is clipped and cut, not opened) swept
            /// along the old wall's line, extent and radius, closed at both ends: Sweep's half sphere at the end, a flat
            /// disc at the start (CapStart), so the world can fill it. Where its end lies at a tissue of the world (EndAt)
            /// the line goes on about 2 mm into it, so their particles share blocks (the old path's SheetAnchors linked its
            /// last 3 mm to that body). Its start (the root, where the vessel goes on into the patient) is pinned: the
            /// line's first 3 mm, points 1 mm apart, within its radius and 1 mm (the old wall's pinned open rim and its rest
            /// support).
            /// </summary>
            void BuildTubeClean(LapContext x, DataStructureSpec s)
            {
                if (!TubeLine(x, s, out BodyPartEntry e, out List<Vec3> pts, out List<float> rad, out float lineLength)) return;
                string look = string.IsNullOrEmpty(s.Look) ? e.Look : s.Look;
                Vector3 centre = CoreConvert.ToVector3(pts[pts.Count / 2]);       // as the old path's, before the end goes on
                // the root's pins: the line's first 3 mm (catalog frame)
                var root = new List<Vector3>();
                for (int k = 0; k <= 3; k++) root.Add(CoreConvert.ToVector3(AlongLine(pts, k * 0.001f)));
                string into = "";
                // EndAt is a structure made here, or a part id of the catalog (the appendix's base at the ileocaecal junction)
                MeshData organ = null;
                if (!string.IsNullOrEmpty(s.EndAt))
                {
                    if (_world.ContainsKey(s.EndAt)) _rest.TryGetValue(s.EndAt, out organ);
                    else
                    {
                        BodyPartEntry endPart = StandInFor(x, s.EndAt, "tube '" + s.Name + "' EndAt");
                        if (endPart?.Mesh != null) organ = CoreConvert.ToMeshData(endPart.Mesh, endPart.Id);
                    }
                }
                if (organ != null)
                {
                    var inside = new MeshInsideTest { Cell = 0.01f };
                    inside.Build(organ.Positions, organ.VertexCount, organ.Triangles, organ.Triangles.Length);
                    Vec3 end = pts[pts.Count - 1], dir = (end - pts[pts.Count - 2]).Normalized;
                    float reach = -1f, turn = 0f;
                    // on along the line's own way, up to 15 mm, to where it is in the organ
                    for (int k = 0; k <= 30 && reach < 0f; k++) if (inside.Inside(end + dir * (k * 0.0005f))) reach = k * 0.0005f;
                    if (reach < 0f)
                    {
                        // the line does not run into it: toward the organ's nearest vertex instead
                        Vec3 q = organ.Positions[0];
                        foreach (Vec3 p in organ.Positions) if (Vec3.DistanceSq(p, end) < Vec3.DistanceSq(q, end)) q = p;
                        float d = Vec3.Distance(q, end);
                        if (d > 1e-6f)
                        {
                            Vec3 toward = (q - end) * (1f / d);
                            for (int k = 0; k * 0.0005f <= d + 0.006f && reach < 0f; k++) if (inside.Inside(end + toward * (k * 0.0005f))) reach = k * 0.0005f;
                            turn = (float)(Math.Acos(Math.Max(-1f, Math.Min(1f, Vec3.Dot(dir, toward)))) * 180.0 / Math.PI);
                            dir = toward;
                        }
                    }
                    if (reach >= 0f)
                    {
                        pts.Add(end + dir * (reach + WorldInto));
                        rad.Add(rad[rad.Count - 1]);
                        into = ", its end on " + ((reach + WorldInto) * 1000f).ToString("0.0") + " mm into " + s.EndAt + " (" + (reach * 1000f).ToString("0.0") + " mm to its surface" + (turn > 0f ? ", turned " + turn.ToString("0") + " degrees toward it" : "") + ")";
                    }
                    else Debug.LogWarning("Surgeo: data case: clean tube '" + s.Name + "': its end found no way into " + s.EndAt + " (none within 15 mm on, nor past its nearest vertex); left where it was, its particles may not touch the organ's.");
                }
                MeshData rod = CapStart(HollowOrganMesh.Sweep(pts, rad, WorldSpacing, true, Pretty(s.Name) + "Rod"), WorldSpacing);
                Material outer = x.Catalog.MaterialFor(look) ?? TissueMaterialLibrary.ForTissue(look);
                var mats = new[] { outer };
                ResetBloodLook(mats);
                WorldTissue t = MakeTissue(Pretty(s.Name) + " (vessel)", s.Name, rod, Pretty(s.Name) + "_Rod", x.Group(look), mats, true, "tube");
                Matrix4x4 l2w = t.transform.localToWorldMatrix;
                bool free = string.Equals(s.Root, "free", StringComparison.OrdinalIgnoreCase);
                // a free-ended tube (the appendix) has no root: its start is the tip, its base is at EndAt
                t.Pinned = free ? Array.Empty<Vector3>() : root.Select(p => l2w.MultiplyPoint3x4(p)).ToArray();
                t.PinRadius = rad[0] + 0.001f;
                // the sweep's own centre points (the path the rod was swept along, world at rest): the plan aims at these, not at bin means of the wall's points
                t.Line = LineWorld(pts.Select(CoreConvert.ToVector3).ToList(), l2w, 0.002f, 0f);
                t.LineFrames = TubeFrames(t.Line);
                Debug.Log("Surgeo: data case: clean tube '" + s.Name + "': plan centre line from the sweep, " + t.Line.Length + " points.");
                _thin[s.Name] = 2f * rad.Min();
                x.SoftRest.Add(rod);
                x.SoftDeepRest.Add(rod);
                _world[s.Name] = t;
                _rest[s.Name] = rod;
                _centre[s.Name] = centre;
                Debug.Log("Surgeo: data case: clean tube '" + s.Name + "' from " + e.Name + ": " + pts.Count + " points, " + (lineLength * (s.To - s.From) * 1000f).ToString("0") + " mm, radius " + (rad.Average() * 1000f).ToString("0.0") + " mm" + into + "; rod " + MeshNote(rod) + "; " + (free ? "its root is free (Root \"free\"): no start pins." : "its root pinned at " + t.Pinned.Length + " points within " + (t.PinRadius * 1000f).ToString("0.0") + " mm."));
            }

            // ---- CT patients (C2)

            /// <summary>The scene's catalog is a CT patient's (Generated/Patients/CASE/PatientCatalog.asset).</summary>
            // ReferenceEquals, not != null: the scene build's NewScene unloads unused assets, and the patient catalog (held only
            // from C#) is unloaded with them - its fields still work but Unity's == says null, so on w28's CT chole IsPatient was
            // false and every stand-in and Bed silently resolved to nothing
            static bool IsPatient(LapContext x) => !ReferenceEquals(x.Catalog, null) && ((x.Catalog.Source ?? "").StartsWith("CT patient", StringComparison.Ordinal) || x.Catalog.Parts.Any(IsCtPart));

            /// <summary>A part made from a CT organ (CtPatientCatalogBuilder.FromCt sets LookRule "ct:LAYER").</summary>
            static bool IsCtPart(BodyPartEntry p) => p != null && ((p.LookRule ?? "").StartsWith("ct:", StringComparison.Ordinal) || (p.Id ?? "").StartsWith("CT_", StringComparison.Ordinal) || (p.Name ?? "").Contains("(CT "));

            /// <summary>The BodyParts3D entry of an atlas id (the patient's catalog may have dropped it).</summary>
            static BodyPartEntry AtlasEntry(LapContext x, string id)
            {
                try { return BodyParts3DCatalogBuilder.Load()?.Find(id); }
                catch (Exception) { return null; }
            }

            readonly HashSet<string> _substLogged = new HashSet<string>();
            /// <summary>level 0 log, 1 warning, 2 error.</summary>
            void LogOnce(string msg, int level = 0)
            {
                if (!_substLogged.Add(msg)) return;
                if (level == 2) Debug.LogError(msg); else if (level == 1) Debug.LogWarning(msg); else Debug.Log(msg);
            }

            /// <summary>
            /// The CT part that stands in for an atlas id a patient's catalog dropped, or null. A catalog drops an id for three
            /// reasons: a multi-part rule (the liver's segments become CT_liver), IsInsideLiver (vessels and ducts in the CT
            /// liver) and the torso mask (parts in the CT body). Only the first has a stand-in: the CT part whose
            /// CtAnatomyMap rule is not New and takes the id (by the rule's Look, or its Ids). The rules take each atlas
            /// part once (Plan's taken), so the match is unique.
            /// </summary>
            BodyPartEntry CtStandIn(LapContext x, string id, BodyPartEntry atlas)
            {
                foreach (BodyPartEntry q in x.Catalog.Parts)
                {
                    if (!IsCtPart(q)) continue;
                    string layer = (q.LookRule ?? "").StartsWith("ct:", StringComparison.Ordinal) ? q.LookRule.Substring(3) : (q.Id ?? "").StartsWith("CT_", StringComparison.Ordinal) ? q.Id.Substring(3) : "";
                    Surgeo.Core.Anatomy.CtAnatomyMap.Rule rule = Surgeo.Core.Anatomy.CtAnatomyMap.RuleFor(layer);
                    if (rule == null || rule.New) continue;
                    if (rule.Look != null ? atlas.Look == rule.Look : Array.Exists(rule.Ids, i => string.Equals(i, id, StringComparison.OrdinalIgnoreCase))) return q;
                }
                return null;
            }

            /// <summary>
            /// A catalog part by atlas id, no stand-in: on a patient, the part the catalog has under that id (the CT organ that
            /// replaced it, or the atlas part the CT lacks), the CT identity logged once. Used where the part is made soft
            /// (an organ or a tube's part: NotStatic lists the raw id), so a dropped id stays "has no part".
            /// </summary>
            BodyPartEntry PartFor(LapContext x, string id, string role, bool required = true)
            {
                BodyPartEntry e = x.Catalog.Find(id);
                bool patient = IsPatient(x);
                LogOnce("Surgeo: data case: PartFor probe: catalog '" + x.Catalog.Source + "', " + x.Catalog.Parts.Count + " parts, " + x.Catalog.Parts.Count(IsCtPart) + " CT parts, FJ2817 LookRule '" + x.Catalog.Find("FJ2817")?.LookRule + "', IsPatient " + patient + ".");
                if (!patient) return e;
                if (e != null && IsCtPart(e))
                    LogOnce("Surgeo: data case: CT substitution: " + role + ": " + id + " (" + (AtlasEntry(x, id)?.Name ?? "?") + ") -> the CT part " + e.Name + ".");
                if (e == null && required)
                    LogOnce("Surgeo: data case: ERROR on the CT patient: " + role + ": part " + id + " (" + (AtlasEntry(x, id)?.Name ?? "not in the atlas") + ") is not in the patient's catalog (replaced by a CT organ of several parts, or left out by the CT body), and a part made soft has no stand-in.", 2);
                return e;
            }

            /// <summary>As PartFor, and an id a multi-part rule dropped resolves to its CT stand-in (a part the case only attaches to: a sheet's far part, a tube's EndAt, the Bed). On a patient, none is an error.</summary>
            BodyPartEntry StandInFor(LapContext x, string id, string role)
            {
                BodyPartEntry e = PartFor(x, id, role, false);
                if (e != null || !IsPatient(x)) return e;
                BodyPartEntry atlas = AtlasEntry(x, id);
                BodyPartEntry ct = atlas != null ? CtStandIn(x, id, atlas) : null;
                if (ct != null) LogOnce("Surgeo: data case: CT substitution: " + role + ": " + id + " (" + atlas.Name + ") -> " + ct.Id + " (" + ct.Name + ").");
                else LogOnce("Surgeo: data case: ERROR on the CT patient: " + role + ": part " + id + " (" + (atlas?.Name ?? "not in the atlas") + ") has no CT stand-in (left out with the liver's vessels or by the CT body).", 2);
                return ct;
            }

            /// <summary>For a position only (a landmark, a centre, Tilt Keep): the part the catalog has, else the atlas entry itself with its own mesh (the CT is in the atlas frame).</summary>
            BodyPartEntry PositionFor(LapContext x, string id, string role)
            {
                BodyPartEntry e = PartFor(x, id, role, false);
                if (e != null || !IsPatient(x)) return e;
                BodyPartEntry atlas = AtlasEntry(x, id);
                if (atlas?.Mesh != null) LogOnce("Surgeo: data case: " + role + ": " + id + " (" + atlas.Name + ") is not in the patient's catalog; the atlas part's position is used.");
                return atlas?.Mesh != null ? atlas : null;
            }

            /// <summary>A closed rest mesh is what the world voxelizes: an open CT organ is an error for the main tissue, else a warning.</summary>
            static void CheckCtClosed(BodyPartEntry e, string note, string role, bool main)
            {
                if (!IsCtPart(e) || note.EndsWith("by place closed", StringComparison.Ordinal)) return;
                string msg = "Surgeo: data case: CT part " + e.Name + " (" + role + ") is not closed by place: " + note + ".";
                if (main) Debug.LogError(msg); else Debug.LogWarning(msg);
            }

            /// <summary>
            /// A polyline of catalog-frame points taken to world (at rest, as the tissue's mesh stands): points kept at least
            /// step apart along it (its last always), the ends run on by extend (m) along their own direction there.
            /// </summary>
            static Vector3[] LineWorld(IList<Vector3> local, Matrix4x4 l2w, float step, float extend) => LineWorld(local, l2w, step, extend, null);

            /// <summary>As above; when idx is given it gets, per kept point, the index in local it came from.</summary>
            static Vector3[] LineWorld(IList<Vector3> local, Matrix4x4 l2w, float step, float extend, List<int> idx)
            {
                var keep = new List<Vector3>();
                idx?.Clear();
                for (int i = 0; i < local.Count; i++)
                {
                    Vector3 w = l2w.MultiplyPoint3x4(local[i]);
                    if (keep.Count == 0 || (w - keep[keep.Count - 1]).magnitude >= step || i == local.Count - 1)
                    {
                        // the last point replaces a kept one closer than half a step (no stub), else it is added
                        if (i == local.Count - 1 && keep.Count > 1 && (w - keep[keep.Count - 1]).magnitude < 0.5f * step) { keep[keep.Count - 1] = w; if (idx != null) idx[idx.Count - 1] = i; }
                        else { keep.Add(w); idx?.Add(i); }
                    }
                }
                if (extend > 0f && keep.Count >= 2)
                {
                    Vector3 d0 = (keep[0] - keep[1]).normalized, d1 = (keep[keep.Count - 1] - keep[keep.Count - 2]).normalized;
                    keep[0] += d0 * extend; keep[keep.Count - 1] += d1 * extend;
                }
                return keep.ToArray();
            }

            /// <summary>
            /// The tissues a sheet's grid lies wholly on: those with grid points within 1.5 mm of their mesh (or inside a closed organ) whose marked set reaches the
            /// sheet's edge with no free side (the same test BuildSheetClean's seam makes), each with the first and last marked column.
            /// </summary>
            List<(string, int, int)> FarEdgeTissues(Vec3[] grid, int rows, int cols, DataStructureSpec s)
            {
                var found = new List<(string, int, int)>();
                Vector3 gLo = Vector3.one * float.MaxValue, gHi = -gLo;
                foreach (Vec3 gv in grid) { Vector3 gp = CoreConvert.ToVector3(gv); gLo = Vector3.Min(gLo, gp); gHi = Vector3.Max(gHi, gp); }
                var gridBox = new Bounds((gLo + gHi) * 0.5f, gHi - gLo);
                foreach (var kv in _rest)
                {
                    string other = kv.Key;
                    if (other == s.Name || !_world.ContainsKey(other) || kv.Value == null || kv.Value.VertexCount == 0) continue;
                    var tp = new Vector3[kv.Value.VertexCount];
                    for (int i = 0; i < tp.Length; i++) tp[i] = CoreConvert.ToVector3(kv.Value.Positions[i]);
                    var near = new TriGrid(tp, kv.Value.Triangles, 0.0015f, gridBox);
                    bool isOrgan = _f.Structures.Any(st => st.Name == other && st.Builder == "organ");
                    int marked = 0, minR = rows, maxR = -1, minC = cols, maxC = -1; double sumR = 0, sumC = 0;
                    for (int g = 0; g < grid.Length; g++)
                    {
                        Vector3 gp = CoreConvert.ToVector3(grid[g]);
                        if (!(near.Nearest(gp) <= 0.0015f || (isOrgan && InsideMesh(gp, tp, kv.Value.Triangles)))) continue;
                        marked++; int r = g / cols, c = g % cols;
                        minR = Mathf.Min(minR, r); maxR = Mathf.Max(maxR, r); minC = Mathf.Min(minC, c); maxC = Mathf.Max(maxC, c); sumR += r; sumC += c;
                    }
                    if (marked == 0) continue;
                    bool byCol = (maxC - minC + 1) / (float)cols <= (maxR - minR + 1) / (float)rows;
                    bool high = byCol ? sumC / marked > (cols - 1) * 0.5 : sumR / marked > (rows - 1) * 0.5;
                    int m = byCol ? cols : rows;
                    int edgeB = byCol ? (high ? minC - 1 : maxC + 1) : (high ? minR - 1 : maxR + 1);
                    if (edgeB < 0 || edgeB >= m) found.Add((other, minC, maxC));
                }
                return found;
            }

            /// <summary>A sheet's SheetLines from the case's anatomy.json (the number of lines the plan takes across it; 2 when not found).</summary>
            int SheetLinesOf(DataStructureSpec s)
            {
                try
                {
                    string ap = Path.Combine(_folder, "anatomy.json");
                    if (File.Exists(ap))
                    {
                        var mm = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(ap), "\"Name\"\\s*:\\s*\"" + System.Text.RegularExpressions.Regex.Escape(s.Name) + "\"[^}]*?\"SheetLines\"\\s*:\\s*(\\d+)");
                        if (mm.Success) return Mathf.Clamp(int.Parse(mm.Groups[1].Value), 1, 6);
                    }
                }
                catch (Exception) { }
                return 2;
            }

            /// <summary>WorldTissue.LineFrames for a tube's line: per point [along (tangent), across, normal], the perpendicular pair carried along the line without twist (a tube has no across).</summary>
            static Vector3[] TubeFrames(Vector3[] line)
            {
                var f = new Vector3[line.Length * 3];
                Vector3 prevN = Vector3.zero;
                for (int i = 0; i < line.Length; i++)
                {
                    Vector3 a = (line[Mathf.Min(line.Length - 1, i + 1)] - line[Mathf.Max(0, i - 1)]);
                    a = a.sqrMagnitude > 1e-18f ? a.normalized : Vector3.right;
                    Vector3 n = prevN.sqrMagnitude > 0f ? prevN - a * Vector3.Dot(prevN, a) : (Mathf.Abs(a.y) < 0.9f ? Vector3.up : Vector3.right) - a * Vector3.Dot(Mathf.Abs(a.y) < 0.9f ? Vector3.up : Vector3.right, a);
                    n = n.sqrMagnitude > 1e-12f ? n.normalized : Vector3.Cross(a, Vector3.forward).normalized;
                    prevN = n;
                    f[3 * i] = a; f[3 * i + 1] = Vector3.Cross(a, n); f[3 * i + 2] = n;
                }
                return f;
            }

            /// <summary>
            /// SheetStations (LapData.cs) with the stations chosen for continuity. There each station took the band vertex of least gap within a step of it along the
            /// axis, whichever side of the band that was: on the gastrosplenic ligament the stations wandered across the spleen (206 mm of path for 92 mm end to end,
            /// the slab doubling back on itself: 191319 fused points). Here the picks are a shortest path over the stations (Viterbi): each pick costs its gap squared
            /// (mm) and each step its sideways move from the axis squared (mm), so the line follows the band's ridge. Offline on the ligament: 106 mm of path, 0 fused
            /// points, the mean gap 3.35 -> 3.9 mm.
            /// </summary>
            bool SheetStationsClean(LapContext x, DataStructureSpec s, out BodyPartEntry far, out Vector3[] nearPts, out Vector3[] farPts, out float leastGap, out float run)
            {
                nearPts = farPts = null; leastGap = run = 0f;
                far = s.Parts.Length > 0 ? StandInFor(x, s.Parts[0], "sheet '" + s.Name + "' part") : null;
                if (far?.Mesh == null || !_rest.TryGetValue(s.Of ?? "", out MeshData near)) { Debug.LogError("Surgeo: data case: sheet '" + s.Name + "' needs a built structure Of ('" + s.Of + "') and a part (" + string.Join(",", s.Parts) + ")."); return false; }
                Vector3[] a = near.Positions.Select(CoreConvert.ToVector3).ToArray();
                Vector3[] b = CoreConvert.ToMeshData(far.Mesh, far.Id).Positions.Select(CoreConvert.ToVector3).ToArray();
                var gap = new float[a.Length];
                var other = new int[a.Length];
                float least = float.MaxValue;
                for (int i = 0; i < a.Length; i++)
                {
                    float best = float.MaxValue; int bi = 0;
                    for (int j = 0; j < b.Length; j++) { float d = (a[i] - b[j]).sqrMagnitude; if (d < best) { best = d; bi = j; } }
                    gap[i] = Mathf.Sqrt(best); other[i] = bi;
                    least = Mathf.Min(least, gap[i]);
                }
                var band = Enumerable.Range(0, a.Length).Where(i => gap[i] <= least + s.BandMm * 1e-3f).ToList();
                if (band.Count < 4) { Debug.LogError("Surgeo: data case: sheet '" + s.Name + "': " + band.Count + " points of " + s.Of + " near " + far.Name + "."); return false; }
                Vector3 mean = Vector3.zero;
                foreach (int i in band) mean += a[i];
                mean /= band.Count;
                Vector3 axis = MainAxis(band.Select(i => a[i] - mean).ToList());
                float t0 = band.Min(i => Vector3.Dot(a[i] - mean, axis)), t1 = band.Max(i => Vector3.Dot(a[i] - mean, axis));
                int along = Mathf.Clamp(Mathf.RoundToInt((t1 - t0) / 0.003f), 4, 48);
                float step = (t1 - t0) / along;
                // the candidates of each station: the band's vertices within a step of it along the axis (else the nearest one)
                var cand = new int[along + 1][];
                for (int k = 0; k <= along; k++)
                {
                    float tk = t0 + step * k;
                    var c = band.Where(i => Mathf.Abs(Vector3.Dot(a[i] - mean, axis) - tk) <= step).ToArray();
                    cand[k] = c.Length > 0 ? c : new[] { band.OrderBy(i => Mathf.Abs(Vector3.Dot(a[i] - mean, axis) - tk)).First() };
                }
                var cost = new float[along + 1][]; var back = new int[along + 1][];
                cost[0] = cand[0].Select(i => gap[i] * 1000f).Select(g => g * g).ToArray();
                for (int k = 1; k <= along; k++)
                {
                    cost[k] = new float[cand[k].Length]; back[k] = new int[cand[k].Length];
                    for (int j = 0; j < cand[k].Length; j++)
                    {
                        float bestC = float.MaxValue; int bestI = 0;
                        for (int i = 0; i < cand[k - 1].Length; i++)
                        {
                            Vector3 dv = (a[cand[k][j]] - a[cand[k - 1][i]]) * 1000f;
                            float along2 = Vector3.Dot(dv, axis);
                            float lat2 = Mathf.Max(0f, dv.sqrMagnitude - along2 * along2);
                            float c2 = cost[k - 1][i] + lat2;
                            if (c2 < bestC) { bestC = c2; bestI = i; }
                        }
                        float g = gap[cand[k][j]] * 1000f;
                        cost[k][j] = bestC + g * g; back[k][j] = bestI;
                    }
                }
                int pickAt = 0;
                for (int j = 1; j < cost[along].Length; j++) if (cost[along][j] < cost[along][pickAt]) pickAt = j;
                nearPts = new Vector3[along + 1];
                farPts = new Vector3[along + 1];
                for (int k = along; k >= 0; k--)
                {
                    int pick = cand[k][pickAt];
                    nearPts[k] = a[pick];
                    farPts[k] = b[other[pick]];
                    if (k > 0) pickAt = back[k][pickAt];
                }
                leastGap = least;
                run = t1 - t0;
                return true;
            }

            /// <summary>The point at arc length at (m) along a polyline (its last point past its end).</summary>
            static Vec3 AlongLine(List<Vec3> line, float at)
            {
                float walked = 0f;
                for (int i = 0; i + 1 < line.Count; i++)
                {
                    float len = Vec3.Distance(line[i], line[i + 1]);
                    if (walked + len >= at) return len > 1e-9f ? line[i] + (line[i + 1] - line[i]) * ((at - walked) / len) : line[i];
                    walked += len;
                }
                return line[line.Count - 1];
            }

            /// <summary>
            /// Clean mode's sheet: the old path's surface (its stations, its run from Of's surface to the part's and its
            /// bulge into the cavity) sampled about 0.9 mm apart instead of its 7 rows of about 3 mm, thickened into a closed
            /// slab: two faces half its thickness either side along the vertex normals, stitched at the rim (Slab). The
            /// thickness is the old layers' (serosa 0.5 mm and fat 2 mm), at least 1.5 mm. Its near edge runs through Of's
            /// own surface vertices (the stations), so the slab's rim there straddles Of's surface and the world takes those
            /// fine particles into Of's blocks (a fine particle in the cube of a body's coarse block joins it), as the old
            /// path's SheetAnchors linked that edge to Of's body. (Going on 2 mm into Of along the line from the part bent
            /// the gastrosplenic slab up to 98 degrees at that edge, its faces crossing there; offline, 2026-11-20.) Its far
            /// edge (on the part, where the ligament goes on into the stomach or the wall) is pinned: its points, within
            /// 2 mm (the old SheetAnchors' pins). Where the two sides lie close the old bulge is a tall narrow arch (the
            /// gastrosplenic one 2.4 mm across under 7.8 mm), sharper at its top than the slab is thick: the slab's faces
            /// cross a little there (edges to 2.8 mm), within the cells MarkNear gives it anyway.
            /// </summary>
            void BuildSheetClean(LapContext x, DataStructureSpec s)
            {
                if (!SheetStationsClean(x, s, out BodyPartEntry far, out Vector3[] nearPts, out Vector3[] farPts, out float least, out float run)) return;
                int along = nearPts.Length - 1;
                {
                    // the stations must run one way: the path along each curve against its chord (the gastrosplenic ligament's zig-zag was 2.2 x)
                    float PathRatio(Vector3[] q) { float L = 0f; for (int i = 1; i < q.Length; i++) L += Vector3.Distance(q[i - 1], q[i]); float cd = Vector3.Distance(q[0], q[q.Length - 1]); return cd > 1e-6f ? L / cd : 1f; }
                    float rn = PathRatio(nearPts), rf = PathRatio(farPts);
                    string oneWay = "Surgeo: data case: clean sheet '" + s.Name + "': stations run " + (along + 1) + " points; path along / chord " + rn.ToString("0.00") + " (near) and " + rf.ToString("0.00") + " (far).";
                    if (rn > 1.3f || rf > 1.3f) Debug.LogError(oneWay + " More than 1.3: the stations zig-zag and the slab folds along its length.");
                    else Debug.Log(oneWay);
                }
                Vector3 cavity = Vector3.back;      // anterior (catalog frame: z posterior)
                float width = s.WidthMm * 1e-3f;
                Vector3 Near(float kf) { int k = Mathf.Min(along - 1, (int)kf); return Vector3.Lerp(nearPts[k], nearPts[k + 1], kf - k); }
                Vector3 Far(float kf) { int k = Mathf.Min(along - 1, (int)kf); return Vector3.Lerp(farPts[k], farPts[k + 1], kf - k); }
                float thick = Mathf.Max(0.0015f, FineH + 0.002f);
                // the old bulge (width minus the gap, halved, plus 2 mm) is a half-sine arch: over a gap c and height h its top turns
                // with radius c^2 / (h pi^2), and where that is under half the slab's thickness the two limbs fuse into one lump in
                // the lattice (the gastrosplenic ligament: gap 2.4 mm, 7.8 mm high). So: under 2 x (thickness + 1 mm) of gap a flat
                // bridge with at most a 2 mm arch (and no sharper a turn than the slab's own thickness allows); above it the bulge, cut
                // to the height at which the limbs at the turn stay thickness + 1 mm apart (2 R >= thickness + 1 mm).
                float apart = thick + 0.001f;
                float ArchHeight(float c, bool log, ref int nFlat, ref int nBulged, ref float maxArch, ref float minLimbs)
                {
                    float full = Mathf.Max(0f, (width - c) * 0.5f) + 0.002f;
                    bool flat = c < 2f * apart;
                    float s = flat ? thick : apart;
                    float ok = 2f * c * c / (s * Mathf.PI * Mathf.PI);
                    float h = Mathf.Min(flat ? Mathf.Min(0.002f, full) : full, ok);
                    if (log)
                    {
                        if (flat) { nFlat++; maxArch = Mathf.Max(maxArch, h); }
                        else { nBulged++; if (h > 1e-6f) minLimbs = Mathf.Min(minLimbs, 2f * c * c / (h * Mathf.PI * Mathf.PI)); }
                    }
                    return h;
                }
                int dN = 0, dB = 0; float dA = 0f, dL = float.MaxValue;
                // the old path's surface at kf stations along (0 .. along) and u across (0 on Of, 1 on the part): at whole
                // stations the old grid's points, but for the arch's height
                Vector3 At(float kf, float u)
                {
                    Vector3 n0 = Near(kf), f0 = Far(kf);
                    float bulge = ArchHeight(Vector3.Distance(n0, f0), false, ref dN, ref dB, ref dA, ref dL);
                    return Vector3.Lerp(n0, f0, u) + cavity * (bulge * Mathf.Sin(u * Mathf.PI));
                }
                // along: each station's step cut so no row's step is over the spacing, measured on the flat bridge (the lines
                // between the near and far points), not on the arch
                Vector3 Flat(float kf, float u) => Vector3.Lerp(Near(kf), Far(kf), u);
                var ks = new List<float>();
                for (int k = 0; k < along; k++)
                {
                    float most = 0f;
                    for (int j = 0; j <= 12; j++) most = Mathf.Max(most, Vector3.Distance(Flat(k, j / 12f), Flat(k + 1, j / 12f)));
                    int n = Mathf.Max(1, Mathf.CeilToInt(most / WorldSpacing));
                    for (int q = 0; q < n; q++) ks.Add(k + (float)q / n);
                }
                ks.Add(along);
                // what was done, per sheet
                int nFlat = 0, nBulged = 0; float maxArch = 0f, minLimbs = float.MaxValue;
                foreach (float kf in ks) ArchHeight(Vector3.Distance(Near(kf), Far(kf)), true, ref nFlat, ref nBulged, ref maxArch, ref minLimbs);
                string shape = (nFlat > 0 ? "flat bridge, arch " + (maxArch * 1000f).ToString("0.0") + " mm at most (" + nFlat + " of " + ks.Count + " columns, gap under " + (2f * apart * 1000f).ToString("0.0") + " mm)" : "")
                             + (nFlat > 0 && nBulged > 0 ? "; " : "")
                             + (nBulged > 0 ? "bulged, limbs >= " + (minLimbs == float.MaxValue ? "n/a" : (minLimbs * 1000f).ToString("0.0")) + " mm apart (" + nBulged + " of " + ks.Count + " columns)" : "");
                Debug.Log("Surgeo: data case: clean sheet '" + s.Name + "': " + shape + ".");
                // across: rows even in u, as many as its steepest stretch needs
                float steep = 0f;
                foreach (float kf in ks)
                    for (int j = 0; j < 48; j++) steep = Mathf.Max(steep, Vector3.Distance(At(kf, j / 48f), At(kf, (j + 1) / 48f)) * 48f);
                int across = Mathf.Max(4, Mathf.CeilToInt(steep / WorldSpacing));      // the path is now nearly the flat width; 4 rows keep a 2.4 mm gap at 0.6 mm
                int rows = across + 1, cols = ks.Count;
                var grid = new Vec3[rows * cols];
                for (int r = 0; r < rows; r++)
                    for (int c = 0; c < cols; c++) grid[r * cols + c] = CoreConvert.ToVec3(At(ks[c], (float)r / across));
                // S3 (d): a sheet narrower than the minimum free width (a join zone, a cut and a pin zone do not fit across it) is NARROW: no pins, its far side
                // glued to the far organ (its Bed), divided there by releasing that glue along a line. Otherwise a normal sheet: columns too narrow are trimmed.
                const float sheetPinRadius = 0.002f;
                float setIn = Mathf.Max(sheetPinRadius + FineH, 3f * FineH) + FineH + SeamShift + 2f * FineH;      // pin reach + 2 fine spacings (= the pin drop)
                float minFree = SheetMinFreeWidth(setIn);
                bool narrow;
                {
                    var wcol = new float[cols]; int under = 0;
                    for (int c = 0; c < cols; c++) { for (int r = 1; r < rows; r++) wcol[c] += Vec3.Distance(grid[r * cols + c], grid[(r - 1) * cols + c]); if (wcol[c] < minFree) under++; }
                    narrow = (cols - under) < 0.9f * cols;
                    bool overridden = false;      // narrow by the numbers but kept normal (no static far part): then nothing is trimmed
                    if (narrow)
                    {
                        // glue needs a static organ to hold the far side: the far part itself, or an explicit Bed of statics; else the sheet stays normal (pins + cut)
                        bool farStatic = x.StaticParts != null && x.StaticParts.Any(sp => sp.Item1 != null && sp.Item1.Mesh != null && LapIsOrgan(sp.Item1) && !IsThin(sp.Item1) && (string.Equals(sp.Item1.Id, far.Id, StringComparison.OrdinalIgnoreCase) || (s.Bed ?? Array.Empty<string>()).Any(bn => string.Equals(sp.Item1.Id, bn, StringComparison.OrdinalIgnoreCase) || string.Equals(sp.Item1.Name, bn, StringComparison.OrdinalIgnoreCase))));
                        if (!farStatic)
                        {
                            Debug.LogWarning("Surgeo: data case: clean sheet '" + s.Name + "': narrow but no static far part ('" + far.Name + "' is not a static organ the world holds, and the structure has no Bed of statics): kept as a normal sheet (pins + cut, the pin guard off its procedure lines).");
                            narrow = false; overridden = true;
                        }
                    }
                    string widths = "width across " + (wcol.Min() * 1000f).ToString("0.0") + " to " + (wcol.Max() * 1000f).ToString("0.0") + " mm, " + (cols - under) + " of " + cols + " columns reach the minimum free width " + (minFree * 1000f).ToString("0.0") + " mm (seam off the tissue + pin drop)";
                    if (narrow) Debug.Log("Surgeo: data case: clean sheet '" + s.Name + "': NARROW: " + widths + " (under 90%): no pins; its far side is glued to its far part (Bed) and divided by releasing that glue along the lines.");
                    else if (overridden) Debug.Log("Surgeo: data case: clean sheet '" + s.Name + "': " + widths + "; kept whole (narrow decision overridden: nothing trimmed).");
                    else if (under > 0)
                    {
                        int lo = 0, hi = cols - 1;
                        while (lo < hi && wcol[lo] < minFree) lo++;
                        while (hi > lo && wcol[hi] < minFree) hi--;
                        int trimmed = cols - (hi - lo + 1);
                        if (trimmed > cols * 0.2f)
                        {
                            Debug.LogWarning("Surgeo: data case: clean sheet '" + s.Name + "': " + trimmed + " of " + cols + " end columns are under the minimum free width: more than 20% would go, so none are trimmed.");
                            lo = 0; hi = cols - 1; trimmed = 0;
                        }
                        Debug.Log("Surgeo: data case: clean sheet '" + s.Name + "': normal sheet: " + widths + "; " + trimmed + " end columns trimmed, " + (under - trimmed) + " interior columns stay narrower.");
                        if (trimmed > 0)
                        {
                            ks = ks.GetRange(lo, hi - lo + 1); cols = ks.Count;
                            grid = new Vec3[rows * cols];
                            for (int r = 0; r < rows; r++)
                                for (int c = 0; c < cols; c++) grid[r * cols + c] = CoreConvert.ToVec3(At(ks[c], (float)r / across));
                        }
                    }
                    else Debug.Log("Surgeo: data case: clean sheet '" + s.Name + "': normal sheet: " + widths + ".");
                }
                MeshData slab = Slab(grid, rows, cols, thick, WorldSpacing, Pretty(s.Name) + "Slab");
                int overBy = OverusedByPlace(slab);
                // a Narrow sheet is held by glue and divided by releasing it, not by a cut: its fused points (limbs closer than thickness + 1 mm at the cleft) are not tested
                int fused = 0; float fusedD = 0f;
                if (!narrow) fused = FusedPoints(grid, rows, cols, 2f * apart, apart, out fusedD);
                else Debug.Log("Surgeo: data case: clean sheet '" + s.Name + "': narrow sheet: the fused-points test is skipped (held by glue, divided by releasing it).");
                Debug.Log("Surgeo: data case: clean sheet '" + s.Name + "': fused points " + fused + (fused > 0 ? " (closest " + (fusedD * 1000f).ToString("0.00") + " mm)" : "") + "; edges overused by place " + overBy + " (coincident stations, zero-area triangles: information only).");
                if (fused > 0) Debug.LogError("Surgeo: data case: clean sheet '" + s.Name + "': the slab folds onto itself: fused points " + fused + " (closest " + (fusedD * 1000f).ToString("0.00") + " mm; far apart along the surface, nearer in space than thickness + 1 mm = " + (apart * 1000f).ToString("0.0") + " mm) (" + shape + "); the lattice would fuse them and no cut could part the sheet. Check the gap and WidthMm.");
                string look = string.IsNullOrEmpty(s.Look) ? "Fat" : s.Look;
                Material fat = x.Catalog.MaterialFor(look) ?? TissueMaterialLibrary.ForTissue(look);
                var mats = new[] { fat };
                ResetBloodLook(mats);
                WorldTissue t = MakeTissue(Pretty(s.Name) + " (fold)", s.Name, slab, Pretty(s.Name) + "_Slab", x.Group(look), mats, true, "sheet");
                Matrix4x4 l2w = t.transform.localToWorldMatrix;
                t.Pinned = ks.Select(kf => l2w.MultiplyPoint3x4(Far(kf))).ToArray();
                t.PinRadius = 0.002f;
                t.Narrow = narrow;
                t.CutAcross = s.CutAcross;
                if (s.CutAcross) Debug.Log("Surgeo: data case: clean sheet '" + s.Name + "': CutAcross: a tube divide that touches it cuts it across its full width.");
                if (narrow) t.Pinned = new Vector3[0];     // a narrow sheet has no pins: the world's glue (its Bed, the far part) holds it
                // the slab's mid-surface rows (one per row of the grid, from Of's side to the part's): the plan's lines across it, each along the sheet
                // at one place across, 6 mm apart and 2 mm past both ends; the plan picks the rows nearest its k/(n+1) shares across (n = SheetLines)
                var rowLines = new List<Vector3[]>();
                var frames = new List<Vector3>();
                var kept = new List<int>();
                for (int r = 0; r < rows; r++)
                {
                    var row = new List<Vector3>(cols);
                    for (int c = 0; c < cols; c++) row.Add(CoreConvert.ToVector3(grid[r * cols + c]));
                    rowLines.Add(LineWorld(row, l2w, 0.006f, 0.002f, kept));
                    // each kept point's frame from the grid at its column: along (the row's run), across (the column's, Of to the part), normal = across x along
                    foreach (int c in kept)
                    {
                        Vector3 aw = l2w.MultiplyVector(row[Mathf.Min(cols - 1, c + 1)] - row[Mathf.Max(0, c - 1)]);
                        for (int w = 2; aw.sqrMagnitude < 1e-18f && w < cols; w++) aw = l2w.MultiplyVector(row[Mathf.Min(cols - 1, c + w)] - row[Mathf.Max(0, c - w)]);
                        Vector3 cw = l2w.MultiplyVector(CoreConvert.ToVector3(grid[Mathf.Min(rows - 1, r + 1) * cols + c]) - CoreConvert.ToVector3(grid[Mathf.Max(0, r - 1) * cols + c]));
                        aw = aw.sqrMagnitude > 1e-18f ? aw.normalized : Vector3.right;
                        Vector3 nw = Vector3.Cross(cw, aw);
                        if (nw.sqrMagnitude < 1e-18f) nw = Vector3.Cross(Mathf.Abs(aw.y) < 0.9f ? Vector3.up : Vector3.right, aw);
                        nw.Normalize();
                        frames.Add(aw); frames.Add(Vector3.Cross(aw, nw)); frames.Add(nw);
                    }
                }
                t.LineFrames = frames.ToArray();
                t.LineKinds = rowLines.Select(l => narrow ? "glue" : "free").ToArray();
                t.LinesFlat = rowLines.SelectMany(l => l).ToArray();
                t.LineCounts = rowLines.Select(l => l.Length).ToArray();
                t.Line = rowLines[rows / 2];     // its centre line: the middle row
                // seam_<structure>: where the sheet lies on another tissue of the case. Grid points within 1.5 mm of that tissue's mesh
                // (same catalog frame) are marked; the seam runs along the boundary of what lies within the join reach (+ 0.5 mm) of the tissue, from the marked set outward
                // onto the free side, across the rows when the set lies at an end of the run, along them when at an edge, and
                // 1.5 mm past the rim at both ends (the plan's divide runs on 2.5 mm more: 4 mm in all), points 1.2 mm apart. One line per tissue touched.
                {
                    var seamNames = new List<string>(); var seamKinds = new List<string>(); var seamLines = new List<Vector3[]>(); var touches = new List<string>();
                    var onMkSide = new bool[cols];      // a pin on the marked tissue's side of the target's seam (never kept by the fallback)
                    var dropPin = new bool[cols];       // a far-edge pin (one per column of the grid) on the specimen's side of a seam, or near enough to hold across it
                    var pinSeamD = new float[cols]; for (int c = 0; c < cols; c++) pinSeamD[c] = float.MaxValue;   // each pin's distance to the nearest seam of the target
                    // the world pins the particles within max(PinRadius + h, 3 h) of a pin (h = the fine lattice's 0.5 mm): 2.5 mm; a pin nearer a seam than that
                    // (plus 0.5 mm) holds particles on both sides of it, so the strip it should free stays held
                    // a pin within this of the seam is dropped: its radius plus a fine spacing (at least 3), one more, and SeamShift,
                    // since passes 2 and 3 of the cut shift it sideways by that much and a seam must go through
                    float pinReach = Mathf.Max(t.PinRadius + FineH, 3f * FineH) + FineH + SeamShift;
                    // a kept pin must lie more than the reach and two fine spacings off the seam (w29: the nearest kept pin sat 3.2 mm off
                    // with a 3.0 mm reach, and the strip it should free stayed held)
                    float pinDrop = pinReach + 2f * FineH;
                    // the seam stands off the tissue by the world's join reach for a sheet (WorldTissue.SheetJoinReach, particle to particle) plus 0.5 mm, both measured from the slab's two faces (its particles fill it) to the tissue's catalog surface
                    float joinReach = WorldTissue.SheetJoinReach(FineH), seamD = joinReach + 0.0005f;
                    // point-to-triangle distance on each tissue's catalog mesh (its edges are up to 14 mm: its vertices alone leave holes)
                    Vector3 gLo = Vector3.one * float.MaxValue, gHi = -gLo;
                    foreach (Vec3 gv in grid) { Vector3 gp = CoreConvert.ToVector3(gv); gLo = Vector3.Min(gLo, gp); gHi = Vector3.Max(gHi, gp); }
                    var gridBox = new Bounds((gLo + gHi) * 0.5f, gHi - gLo);
                    // S4: a tube's far end belongs to the tissue it ends in (EndAt): the grid points within the join reach of the tube's last stretch (its glue reach from the
                    // end, 3 mm at least, and the way it runs into the tissue) are marked for that tissue and not for the tube, so the end tissue's seam encloses the tube's end
                    var endStretch = new Dictionary<string, bool[]>(); var endTissueOf = new Dictionary<string, string>();
                    {
                        Matrix4x4 w2l = l2w.inverse; float joinR = WorldTissue.SheetJoinReach(FineH);
                        foreach (DataStructureSpec ts in _f.Structures)
                        {
                            if (ts.Builder != "tube" || string.IsNullOrEmpty(ts.EndAt) || !_world.ContainsKey(ts.EndAt) || !_world.TryGetValue(ts.Name, out WorldTissue tw) || tw == null || tw.Line == null || tw.Line.Length < 2) continue;
                            float stretch = Mathf.Max(tw.GlueReach, 0.003f), walked = 0f;      // the tube's glue reach from its end (3 mm at least)
                            var seg = new List<Vector3> { w2l.MultiplyPoint3x4(tw.Line[tw.Line.Length - 1]) };
                            for (int i = tw.Line.Length - 2; i >= 0 && walked < stretch; i--) { walked += Vector3.Distance(tw.Line[i], tw.Line[i + 1]); seg.Add(w2l.MultiplyPoint3x4(tw.Line[i])); }
                            Vector3[] segA = seg.ToArray(); var msk = new bool[rows * cols]; int cntE = 0;
                            for (int g = 0; g < msk.Length; g++) if (PointToLine(CoreConvert.ToVector3(grid[g]), segA) <= joinR) { msk[g] = true; cntE++; }
                            if (cntE > 0) { endStretch[ts.Name] = msk; endTissueOf[ts.Name] = ts.EndAt; Debug.Log("Surgeo: data case: clean sheet '" + s.Name + "': the end of tube '" + ts.Name + "' (its last " + (walked * 1000f).ToString("0.0") + " mm, " + cntE + " grid points within the join reach) is marked for '" + ts.EndAt + "', not for the tube."); }
                        }
                    }
                    foreach (var kv in _rest)
                    {
                        string other = kv.Key;
                        if (other == s.Name || !_world.ContainsKey(other) || kv.Value == null || kv.Value.VertexCount == 0) continue;
                        var tp = new Vector3[kv.Value.VertexCount];
                        for (int i = 0; i < tp.Length; i++) tp[i] = CoreConvert.ToVector3(kv.Value.Positions[i]);
                        var near = new TriGrid(tp, kv.Value.Triangles, 0.0015f, gridBox);
                        var nearSeam = new TriGrid(tp, kv.Value.Triangles, seamD, gridBox);
                        bool isOrgan = _f.Structures.Any(st => st.Name == other && st.Builder == "organ");   // a closed mesh: grid points inside it are marked too
                        var mark = new bool[rows * cols]; int marked = 0;
                        for (int g = 0; g < mark.Length; g++)
                        {
                            Vector3 gp = CoreConvert.ToVector3(grid[g]);
                            if (near.Nearest(gp) <= 0.0015f || (isOrgan && InsideMesh(gp, tp, kv.Value.Triangles))) { mark[g] = true; marked++; }
                        }
                        var markOrig = (bool[])mark.Clone();       // the seam's orientation and extent come from the tissue's own marks; the end stretch only moves where it walks out from
                        if (endStretch.TryGetValue(other, out bool[] esk))
                        {
                            int left = 0; for (int g = 0; g < mark.Length; g++) if (mark[g] && !esk[g]) left++;
                            if (left > 0) { for (int g = 0; g < mark.Length; g++) if (esk[g] && mark[g]) { mark[g] = false; marked--; } }
                            else Debug.Log("Surgeo: data case: clean sheet '" + s.Name + "': all of '" + other + "' marks lie in its end stretch: kept for it as well (its seam is divided by the procedure).");
                        }
                        foreach (var kvE in endStretch) if (endTissueOf[kvE.Key] == other) for (int g = 0; g < mark.Length; g++) if (kvE.Value[g] && !mark[g]) { mark[g] = true; marked++; }
                        if (marked == 0) { Debug.Log("Surgeo: data case: clean sheet '" + s.Name + "': no seam with '" + other + "' (nothing within 1.5 mm)."); continue; }
                        touches.Add(other);
                        if (narrow)
                        {
                            // glue seam: along the far (glued) edge over the columns where the sheet lies on this tissue; releasing the glue there parts the sheet from the far organ
                            int gMinC = cols, gMaxC = -1;
                            for (int g = 0; g < mark.Length; g++) if (mark[g]) { gMinC = Mathf.Min(gMinC, g % cols); gMaxC = Mathf.Max(gMaxC, g % cols); }
                            var gl = new List<Vector3>();
                            for (int c = gMinC; c <= gMaxC; c++) gl.Add(CoreConvert.ToVector3(grid[(rows - 1) * cols + c]));
                            Vector3[] glW = LineWorld(gl, l2w, 0.0012f, 0.0015f);
                            float glLen = 0f; for (int i = 1; i < glW.Length; i++) glLen += Vector3.Distance(glW[i - 1], glW[i]);
                            seamNames.Add("seam_" + other); seamLines.Add(glW); seamKinds.Add("join");     // a data tissue: dividing releases the sheet's J2 joins to it (not glue)
                            Debug.Log("Surgeo: data case: clean sheet '" + s.Name + "': join seam (kind join: releases the joins) with '" + other + "': " + marked + " grid points marked, along the far edge over columns " + gMinC + "-" + gMaxC + ", line " + (glLen * 1000f).ToString("0") + " mm, " + glW.Length + " points.");
                            continue;
                        }
                        int minR = rows, maxR = -1, minC = cols, maxC = -1; double sumR = 0, sumC = 0;
                        for (int r = 0; r < rows; r++) for (int c = 0; c < cols; c++) if (markOrig[r * cols + c]) { minR = Mathf.Min(minR, r); maxR = Mathf.Max(maxR, r); minC = Mathf.Min(minC, c); maxC = Mathf.Max(maxC, c); sumR += r; sumC += c; }
                        bool byCol = (maxC - minC + 1) / (float)cols <= (maxR - minR + 1) / (float)rows;     // the narrower extent is the one the seam crosses
                        // the side the marked set lies on, and per line of the other axis its boundary
                        int markedOrig = markOrig.Count(b => b);
                        bool high = byCol ? sumC / markedOrig > (cols - 1) * 0.5 : sumR / markedOrig > (rows - 1) * 0.5;
                        int n = byCol ? rows : cols, m = byCol ? cols : rows;
                        // distance to the tissue (within the seam's offset; none further) of every grid point; "near" = marked, inside it, or within that offset
                        var dseam = new float[rows * cols]; var isNear = new bool[rows * cols];
                        int nGrid = grid.Length;     // the slab's first nGrid vertices are its one face, the next nGrid the other, grid point for grid point
                        for (int g = 0; g < dseam.Length; g++) { dseam[g] = Mathf.Min(nearSeam.Nearest(CoreConvert.ToVector3(slab.Positions[g])), nearSeam.Nearest(CoreConvert.ToVector3(slab.Positions[nGrid + g]))); isNear[g] = mark[g] || dseam[g] < seamD; }
                        int edgeB = byCol ? (high ? minC - 1 : maxC + 1) : (high ? minR - 1 : maxR + 1);
                        if (edgeB < 0 || edgeB >= m) 
                        {
                            Debug.LogError("Surgeo: data case: clean sheet '" + s.Name + "': no free side on '" + other + "': " + marked + " grid points marked and the set reaches the sheet's edge; the sheet lies wholly on '" + other + "' and has no free band to cut. A far-edge seam is built as a fallback; widen the gap (a tent) or change the case.");
                            // no free side: the seam runs along the far (pinned) edge over the marked columns, set in from the pins by setIn; the pins beyond it stay, none are dropped
                            var feLine = new List<Vector3>(); int noRoom = 0, feStay = 0; var rowAt = new int[cols];
                            for (int c = minC; c <= maxC; c++)
                            {
                                float arcIn = 0f; int rr = rows - 1;
                                while (rr > 0 && arcIn < setIn) { arcIn += Vec3.Distance(grid[rr * cols + c], grid[(rr - 1) * cols + c]); rr--; }
                                if (arcIn < setIn) noRoom++;
                                rowAt[c] = rr; feLine.Add(CoreConvert.ToVector3(grid[rr * cols + c]));
                            }
                            // the staying side is the pinned remainder (rows beyond the seam): joined points there must be 0
                            for (int c = minC; c <= maxC; c++) for (int r = rowAt[c] + 1; r < rows; r++) if (dseam[r * cols + c] <= joinReach) feStay++;
                            Vector3[] feWorld = LineWorld(feLine, l2w, 0.0012f, 0.0015f);
                            float feLen = 0f; for (int i = 1; i < feWorld.Length; i++) feLen += Vector3.Distance(feWorld[i - 1], feWorld[i]);
                            seamNames.Add("seam_" + other); seamLines.Add(feWorld); seamKinds.Add("far-edge");
                            string fe = "Surgeo: data case: clean sheet '" + s.Name + "': far-edge seam with '" + other + "': " + marked + " grid points marked and no free side; the seam runs along the far (pinned) edge over columns " + minC + "-" + maxC + ", set in " + (setIn * 1000f).ToString("0.0") + " mm from the pins, line " + (feLen * 1000f).ToString("0") + " mm, " + feWorld.Length + " points; " + feStay + " grid points within the join reach (" + (joinReach * 1000f).ToString("0.0") + " mm) of '" + other + "' lie on the staying (pinned) side; " + noRoom + " columns without room; the pins beyond it stay.";
                            if (feStay > 0 || noRoom > 0) Debug.LogError(fe + " They would stay joined to it after the cut."); else Debug.Log(fe);
                            continue;
                        }
                        var seam = new List<Vector3>(); var bs = new int[n]; var seamAt = new bool[n]; int offEdge = 0; int step = high ? -1 : 1;
                        for (int k = 0; k < n; k++)
                        {
                            int lo = m, hi = -1;
                            for (int q = 0; q < m; q++) if (mark[byCol ? k * cols + q : q * cols + k]) { lo = Mathf.Min(lo, q); hi = Mathf.Max(hi, q); }
                            if (hi < 0) continue;
                            // from the marked set's outer end on, while still near the tissue; the seam is the first grid point beyond
                            int at = high ? lo : hi;
                            while (at + step >= 0 && at + step < m && isNear[byCol ? k * cols + at + step : (at + step) * cols + k]) at += step;
                            int b = at + step;
                            if (b < 0 || b >= m) { offEdge++; b = Mathf.Clamp(b, 0, m - 1); }
                            bs[k] = b; seamAt[k] = true;
                        }
                        int globalB = -1;
                        for (int k = 0; k < n; k++) if (seamAt[k]) globalB = globalB < 0 ? bs[k] : (high ? Mathf.Min(globalB, bs[k]) : Mathf.Max(globalB, bs[k]));
                        for (int k = 0; k < n; k++)
                        {
                            if (!seamAt[k]) bs[k] = globalB;
                            seam.Add(CoreConvert.ToVector3(grid[byCol ? k * cols + bs[k] : bs[k] * cols + k]));
                        }
                        float seamOff = float.MaxValue;     // the least distance of a seam point to the tissue, where the grid knows it (none within the offset: at least seamD)
                        for (int k = 0; k < n; k++) { float dd = dseam[byCol ? k * cols + bs[k] : bs[k] * cols + k]; seamOff = Mathf.Min(seamOff, dd == float.MaxValue ? seamD : dd); }
                        if (offEdge > 0)
                        {
                            // the middle line's arc across the sheet, for its width
                            float wArc = 0f; int mk = n / 2;
                            for (int q = 1; q < m; q++) wArc += Vector3.Distance(CoreConvert.ToVector3(grid[byCol ? mk * cols + q : q * cols + mk]), CoreConvert.ToVector3(grid[byCol ? mk * cols + q - 1 : (q - 1) * cols + mk]));
                            string procText = ""; try { string pf = Path.Combine(_folder, "procedure.json"); if (File.Exists(pf)) procText = File.ReadAllText(pf); } catch (Exception) { }
                            bool used = procText.Contains("\"seam_" + other + "\"") && procText.Contains("\"" + s.Name + "\"");
                            string narrowMsg = ("Surgeo: data case: clean sheet '" + s.Name + "': too narrow for the seam with '" + other + "'" + (used ? " (a divide_sheet step of the procedure cuts it): " : " (no step of the procedure cuts it: a warning): ")) + "on " + offEdge + " of " + n + " lines the seam's place, " + (seamD * 1000f).ToString("0.0") + " mm off '" + other + "' (join reach " + (joinReach * 1000f).ToString("0.0") + " mm + 0.5 mm), lies past the sheet's edge; the sheet is " + (wArc * 1000f).ToString("0.0") + " mm wide here. The seam is put on the edge, so pieces joined to '" + other + "' stay on both sides of it. Widen the sheet (WidthMm) or change its Of / Parts.";
                            if (used) Debug.LogError(narrowMsg); else Debug.LogWarning(narrowMsg);
                        }
                        // the check: grid points within the join reach of the tissue that lie on the staying side of the seam
                        int stay = 0;
                        for (int k = 0; k < n; k++)
                            for (int q = 0; q < m; q++)
                                if ((high ? q < bs[k] : q > bs[k]) && dseam[byCol ? k * cols + q : q * cols + k] <= joinReach) stay++;
                        string chk = "Surgeo: data case: clean sheet '" + s.Name + "': seam with '" + other + "': " + stay + " grid points within the join reach (" + (joinReach * 1000f).ToString("0.0") + " mm) of '" + other + "' lie on the staying side; seam at least " + (seamOff * 1000f).ToString("0.0") + " mm off it.";
                        if (stay > 0) Debug.LogError(chk + " They would stay joined to it after the cut."); else Debug.Log(chk);
                        // the free lines each seam leaves: grid lines between the seam and the sheet's far side of the marked tissue
                        int freeMin = int.MaxValue; for (int k = 0; k < n; k++) freeMin = Mathf.Min(freeMin, high ? bs[k] : m - 1 - bs[k]);
                        string freeTxt = "Surgeo: data case: clean sheet '" + s.Name + "': seam with '" + other + "' leaves " + freeMin + " free lines at the least.";
                        if (freeMin <= 2) Debug.LogError(freeTxt + " Too few to cut and hold on the free side."); else if (freeMin == 3) Debug.LogWarning(freeTxt); else Debug.Log(freeTxt);
                        // the hold the world would keep: the grid points whose face particles come within the join reach, and the coarse blocks (2 mm cells) they fall in
                        var joinCells = new HashSet<(int, int, int)>(); int joinPts = 0;
                        for (int g = 0; g < dseam.Length; g++)
                        {
                            if (dseam[g] > joinReach) continue;
                            joinPts++;
                            foreach (Vec3 jp in new[] { grid[g], slab.Positions[g], slab.Positions[nGrid + g] }) joinCells.Add((Mathf.FloorToInt(jp.x / WorldCoarseH), Mathf.FloorToInt(jp.y / WorldCoarseH), Mathf.FloorToInt(jp.z / WorldCoarseH)));
                        }
                        string hold = "Surgeo: data case: clean sheet '" + s.Name + "': hold on '" + other + "': " + joinPts + " grid points within the join reach, in about " + joinCells.Count + " coarse blocks.";
                        if (joinCells.Count < 4) Debug.LogWarning(hold + " Fewer than 4 blocks: the sheet may hold too little to stay attached to it."); else Debug.Log(hold);
                        Vector3[] line = LineWorld(seam, l2w, 0.0012f, 0.0015f);
                        float len = 0f; for (int i = 1; i < line.Length; i++) len += Vector3.Distance(line[i - 1], line[i]);
                        seamNames.Add("seam_" + other); seamLines.Add(line); seamKinds.Add("free-side");
                        // a sheet is pinned only where it runs on into tissue that stays: for the seam to the target (the specimen) the far-edge pins
                        // on the marked tissue's side of it (within the marked set's span), and those near enough to hold across it, are dropped
                        if (other == _f.Target)
                        {
                            var pds = new float[cols]; float nearestPin = float.MaxValue;
                            for (int c = 0; c < cols; c++) { pds[c] = PointToLine(t.Pinned[c], line); if (!byCol && c >= minC && c <= maxC) nearestPin = Mathf.Min(nearestPin, pds[c]); }     // only an along-run seam, only the pins in the marked span (a seam across the rows ends on its own pin)
                            // a seam within the pins' reach of the far edge: the sheet is too narrow there to separate a strip from the pins; none dropped
                            bool seamNarrow = nearestPin < pinReach;
                            if (seamNarrow) Debug.Log("Surgeo: data case: clean sheet '" + s.Name + "': the seam with '" + other + "' lies " + (nearestPin * 1000f).ToString("0.0") + " mm from the far edge (pin reach " + (pinReach * 1000f).ToString("0.0") + " mm): too narrow to part a strip there; no far-edge pins dropped for it.");
                            int span = Mathf.CeilToInt(pinDrop / WorldSpacing);       // the reach drop applies only within the marked span (and this margin)
                            for (int c = 0; c < cols; c++)
                            {
                                pinSeamD[c] = Mathf.Min(pinSeamD[c], pds[c]);
                                if (seamNarrow) continue;
                                bool onMarked = byCol ? (high ? c > bs[rows - 1] : c < bs[rows - 1]) : (c >= minC && c <= maxC && (high ? rows - 1 > bs[c] : rows - 1 < bs[c]));
                                bool inSpan = byCol ? (c >= minC - span && c <= maxC + span) : (c >= minC - span && c <= maxC + span);
                                if (onMarked) onMkSide[c] = true;
                                if (onMarked || (pds[c] < pinDrop && (byCol || inSpan))) dropPin[c] = true;     // a seam across the rows: every pin within the drop distance of it; along the run: within the marked span
                            }
                        }
                        Debug.Log("Surgeo: data case: clean sheet '" + s.Name + "': seam with '" + other + "': " + marked + " grid points marked, line " + (len * 1000f).ToString("0") + " mm, " + line.Length + " points (" + (byCol ? "across the rows, on the " + (high ? "lower" : "higher") + "-index side of the marked set along the run" : "along the run, on the " + (high ? "lower" : "higher") + "-index side of the marked set across it") + ").");
                    }
                    t.Touches = touches.ToArray();
                    // pins stay off every cut line: the rows the plan takes for line_1..line_n (n = the anatomy's SheetLines), none within the pin drop of one
                    var lineNear = new bool[cols];
                    {
                        int nLines = 6;
                        var named = new List<int>();      // the lines the procedure divides this sheet along (a divide_sheet step naming the sheet and "line_k")
                        try
                        {
                            string pf2 = Path.Combine(_folder, "procedure.json");
                            if (File.Exists(pf2))
                                foreach (System.Text.RegularExpressions.Match om in System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(pf2), "\\{[^{}]*\\}"))
                                {
                                    if (!om.Value.Contains("\"" + s.Name + "\"")) continue;
                                    var lm = System.Text.RegularExpressions.Regex.Match(om.Value, "\"line_(\\d+)\"");
                                    if (lm.Success) named.Add(int.Parse(lm.Groups[1].Value));
                                }
                        }
                        catch (Exception) { }
                        int onLines = 0;
                        if (t.Pinned.Length == cols)
                            foreach (int k in named.Distinct().Where(q => q >= 1 && q <= nLines))
                            {
                                Vector3[] cutLine = rowLines[Mathf.Clamp(Mathf.RoundToInt(k / (SheetLinesOf(s) + 1f) * (rows - 1)), 0, rows - 1)];
                                for (int c = 0; c < cols; c++) if (!lineNear[c] && PointToLine(t.Pinned[c], cutLine) < pinDrop) { lineNear[c] = true; dropPin[c] = true; onLines++; }
                            }
                        if (onLines > 0) Debug.Log("Surgeo: data case: clean sheet '" + s.Name + "': " + onLines + " far-edge pins lie within the pin drop (" + (pinDrop * 1000f).ToString("0.0") + " mm) of a cut line (the procedure's lines " + string.Join(",", named.Distinct()) + ") and are dropped.");
                    }
                    int dropped = 0; foreach (bool d in dropPin) if (d) dropped++;
                    int pinsBefore = t.Pinned.Length; string pinNote = "";
                    if (dropped > 0 && t.Pinned.Length == cols)
                    {
                        if (dropped == cols)
                        {
                            // never every pin: keep the three farthest from the seam, on the staying side only (the marked tissue's side is the specimen's: pinned there it holds the strip)
                            var order = Enumerable.Range(0, cols).Where(c => !onMkSide[c] && !lineNear[c]).OrderByDescending(c => pinSeamD[c]).Take(3).ToArray();
                            foreach (int c in order) dropPin[c] = false;
                            dropped = cols - order.Length;
                            Debug.LogWarning("Surgeo: data case: clean sheet '" + s.Name + "': every far-edge pin lay on the seam's wrong side or within reach of it; the " + order.Length + " farthest on the staying side are kept" + (order.Length == 0 ? " (none: the sheet is pinned nowhere)" : "") + ".");
                        }
                        float nearestKept = float.MaxValue; for (int c = 0; c < cols; c++) if (!dropPin[c]) nearestKept = Mathf.Min(nearestKept, pinSeamD[c]);
                        pinNote = nearestKept < float.MaxValue ? "; the nearest kept pin is " + (nearestKept * 1000f).ToString("0.0") + " mm from the seam (pin reach " + (pinReach * 1000f).ToString("0.0") + " mm, dropped within " + (pinDrop * 1000f).ToString("0.0") + " mm)" : "";
                        t.Pinned = t.Pinned.Where((pp, i) => !dropPin[i]).ToArray();
                    }
                    Debug.Log("Surgeo: data case: clean sheet '" + s.Name + "': touches " + (touches.Count == 0 ? "nothing" : string.Join(", ", touches)) + "; far-edge pins dropped " + dropped + ", kept " + t.Pinned.Length + " of " + pinsBefore + pinNote + (t.Pinned.Length == 0 ? (narrow ? " (narrow sheet: no pins, glued to its Bed)" : " (WARNING: the sheet is pinned nowhere)") : "") + ".");
                    // S4: no seam ends inside the sheet: each runs the sheet's whole extent (rim to rim, the rim plus 1.5 mm); here each pair's closest approach, so that two seams
                    // are seen to cross or meet (a corner left open between them would show as a gap)
                    for (int i0 = 0; i0 < seamLines.Count; i0++)
                        for (int j0 = i0 + 1; j0 < seamLines.Count; j0++)
                        {
                            float md = float.MaxValue; foreach (Vector3 q0 in seamLines[i0]) md = Mathf.Min(md, PointToLine(q0, seamLines[j0]));
                            foreach (Vector3 q0 in seamLines[j0]) md = Mathf.Min(md, PointToLine(q0, seamLines[i0]));
                            string pm = "Surgeo: data case: clean sheet '" + s.Name + "': " + seamNames[i0] + " and " + seamNames[j0] + " closest approach " + (md * 1000f).ToString("0.00") + " mm" + (md <= 0.0012f ? " (they meet: no open corner)" : " (an open corner of that width between their ends)") + ".";
                            if (md > 0.0012f) Debug.LogWarning(pm); else Debug.Log(pm);
                        }
                    t.SeamNames = seamNames.ToArray();
                    t.SeamKinds = seamKinds.ToArray();
                    t.SeamFlat = seamLines.SelectMany(l => l).ToArray();
                    t.SeamCounts = seamLines.Select(l => l.Length).ToArray();
                }
                if (narrow)
                {
                    // the glue each cut line has: grid points of the line (the rows the plan takes) whose slab faces lie within the bed reach of the far part; 0 on a line = a floating sheet
                    int nLn = 2;
                    try
                    {
                        string ap2 = Path.Combine(_folder, "anatomy.json");
                        if (File.Exists(ap2))
                        {
                            var mm2 = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(ap2), "\"Name\"\\s*:\\s*\"" + System.Text.RegularExpressions.Regex.Escape(s.Name) + "\"[^}]*?\"SheetLines\"\\s*:\\s*(\\d+)");
                            if (mm2.Success) nLn = Mathf.Clamp(int.Parse(mm2.Groups[1].Value), 1, 6);
                        }
                    }
                    catch (Exception) { }
                    Vector3 bLo = Vector3.one * float.MaxValue, bHi = -bLo;
                    foreach (Vec3 gv in grid) { Vector3 gq = CoreConvert.ToVector3(gv); bLo = Vector3.Min(bLo, gq); bHi = Vector3.Max(bHi, gq); }
                    var nBox = new Bounds((bLo + bHi) * 0.5f, bHi - bLo);
                    var fv = far.Mesh.vertices;
                    var farGrid = new TriGrid(fv, far.Mesh.triangles, BedReach, nBox);
                    int nG = grid.Length;
                    int GluePoints(int r)
                    {
                        int hit = 0;
                        for (int c = 0; c < cols; c++)
                        {
                            int g = r * cols + c;
                            if (farGrid.Nearest(CoreConvert.ToVector3(slab.Positions[g])) <= BedReach || farGrid.Nearest(CoreConvert.ToVector3(slab.Positions[nG + g])) <= BedReach || farGrid.Nearest(CoreConvert.ToVector3(grid[g])) <= BedReach) hit++;
                        }
                        return hit;
                    }
                    var perLine = new List<string>(); bool floating = false;
                    for (int k = 1; k <= nLn; k++)
                    {
                        int rr = Mathf.Clamp(Mathf.RoundToInt(k / (nLn + 1f) * (rows - 1)), 0, rows - 1); int gp = GluePoints(rr);
                        perLine.Add("line_" + k + " (row " + rr + "): " + gp + " of " + cols + " columns within " + (BedReach * 1000f).ToString("0") + " mm of '" + far.Name + "'");
                        if (gp == 0) floating = true;
                    }
                    string glueMsg = "Surgeo: data case: clean sheet '" + s.Name + "': glue to its far part '" + far.Name + "' per cut line: " + string.Join("; ", perLine) + ".";
                    if (floating) Debug.LogError(glueMsg + " A line with no glue: the sheet floats there, releasing glue along it divides nothing."); else Debug.Log(glueMsg);
                    // glue to any static organ other than the far part / the Bed: the world glues a sheet particle in a coarse block that holds a Bed-organ particle, so count the
                    // coarse blocks of the sheet within a coarse spacing of each other static organ's surface; more than ~4 would stay held to it
                    {
                        var wrong = new List<string>(); var sheetCells = new Dictionary<(int, int, int), List<Vector3>>();
                        for (int g = 0; g < nG; g++)
                            foreach (Vec3 jp in new[] { grid[g], slab.Positions[g], slab.Positions[nG + g] })
                            {
                                var ck = (Mathf.FloorToInt(jp.x / WorldCoarseH), Mathf.FloorToInt(jp.y / WorldCoarseH), Mathf.FloorToInt(jp.z / WorldCoarseH));
                                if (!sheetCells.TryGetValue(ck, out List<Vector3> cl)) { cl = new List<Vector3>(); sheetCells[ck] = cl; }
                                cl.Add(CoreConvert.ToVector3(jp));
                            }
                        var expl = s.Bed ?? Array.Empty<string>();
                        var nBox2 = new Bounds(nBox.center, nBox.size + Vector3.one * (2f * WorldCoarseH));
                        if (x.StaticParts != null)
                            foreach (var sp in x.StaticParts)
                            {
                                BodyPartEntry op = sp.Item1;
                                if (op == null || op.Mesh == null || !LapIsOrgan(op) || IsThin(op) || string.Equals(op.Id, far.Id, StringComparison.OrdinalIgnoreCase)) continue;
                                if (expl.Any(bn => string.Equals(op.Id, bn, StringComparison.OrdinalIgnoreCase) || string.Equals(op.Name, bn, StringComparison.OrdinalIgnoreCase))) continue;
                                if (!op.Mesh.bounds.Intersects(nBox2)) continue;
                                var og = new TriGrid(op.Mesh.vertices, op.Mesh.triangles, WorldCoarseH, nBox);
                                int blocks = 0;
                                foreach (var kvc in sheetCells) { foreach (Vector3 q in kvc.Value) if (og.Nearest(q) <= WorldCoarseH) { blocks++; break; } }
                                if (blocks > 0) wrong.Add(op.Name + " " + blocks);
                                if (blocks > 4) Debug.LogError("Surgeo: data case: narrow sheet '" + s.Name + "' would be glued to '" + op.Name + "' (about " + blocks + " coarse blocks, more than 4): it is not its far part, so the sheet would stay held to it after the glue to '" + far.Name + "' is released.");
                            }
                        Debug.Log("Surgeo: data case: clean sheet '" + s.Name + "': glue to static organs other than its far part '" + far.Name + "' (coarse blocks): " + (wrong.Count == 0 ? "none" : string.Join(", ", wrong)) + ".");
                    }
                    if (_rest.TryGetValue(s.Of ?? "", out MeshData ofRest))
                    {
                        var ofV = ofRest.Positions.Select(CoreConvert.ToVector3).ToArray();
                        var ofGrid = new TriGrid(ofV, ofRest.Triangles, WorldTissue.SheetJoinReach(FineH), nBox);
                        int ofJoin = 0; for (int g = 0; g < nG; g++) if (ofGrid.Nearest(CoreConvert.ToVector3(slab.Positions[g])) <= WorldTissue.SheetJoinReach(FineH) || ofGrid.Nearest(CoreConvert.ToVector3(slab.Positions[nG + g])) <= WorldTissue.SheetJoinReach(FineH)) ofJoin++;
                        Debug.Log("Surgeo: data case: clean sheet '" + s.Name + "': joins to '" + s.Of + "': " + ofJoin + " grid points within the join reach (" + (WorldTissue.SheetJoinReach(FineH) * 1000f).ToString("0.0") + " mm).");
                    }
                }
                _thin[s.Name] = thick;
                x.SoftRest.Add(slab);
                _world[s.Name] = t;
                _rest[s.Name] = slab;
                _centre[s.Name] = Vector3.Lerp(nearPts[along / 2], farPts[along / 2], 0.5f);
                Debug.Log("Surgeo: data case: clean sheet '" + s.Name + "' between " + s.Of + " and " + far.Name + ": " + (run * 1000f).ToString("0") + " mm along, gaps " + (least * 1000f).ToString("0.0") + " mm and up; a grid of " + cols + " along by " + rows + " across" + (_world.ContainsKey(s.Of) ? "" : " (" + s.Of + " is not a world tissue)") + ", " + (thick * 1000f).ToString("0.0") + " mm thick: slab " + MeshNote(slab) + "; its far edge pinned at " + t.Pinned.Length + " points within " + (t.PinRadius * 1000f).ToString("0.0") + " mm.");
            }

            // ---- clean mode's meshes (option C)

            /// <summary>
            /// A tissue of the world: a new object under the parent with an identity local transform (its mesh in the
            /// catalog frame, as the old bodies' were, so its vertices land where theirs did), its mesh saved as a readable
            /// asset in the case's World folder, a renderer with the materials (the world draws the tissue with its splats in
            /// them and turns the renderer off).
            /// </summary>
            static WorldTissue MakeTissue(string objectName, string tissueName, MeshData mesh, string assetName, Transform parent, Material[] mats, bool fine, string kind)
            {
                var go = new GameObject(objectName);
                go.transform.SetParent(parent, false);
                go.AddComponent<MeshFilter>().sharedMesh = SceneRigBuilder.SaveMesh(mesh, Folder + "/World", assetName);
                go.AddComponent<MeshRenderer>().sharedMaterials = mats;
                var t = go.AddComponent<WorldTissue>();
                t.TissueName = tissueName;
                t.Fine = fine;
                t.Kind = kind;
                return t;
            }

            /// <summary>
            /// The mesh with every edge longer than most split at its middle, again until none is (16 passes at most): the
            /// same surface, every vertex kept in place and the new ones on its edges, so no two of its vertices along an
            /// edge lie more than most apart. A triangle with one, two or three long edges is cut into two, three or four.
            /// Normals and UVs are averaged onto the new vertices, submeshes kept; the source is not changed.
            /// </summary>
            static MeshData SplitLongEdges(MeshData src, float most, out int passes)
            {
                var pos = new List<Vec3>(src.Positions);
                List<Vec3> nrm = src.HasNormals ? new List<Vec3>(src.Normals) : null;
                List<Vec2> uv = src.HasUVs ? new List<Vec2>(src.UVs) : null;
                var tris = new List<int>(src.Triangles);
                var sub = new List<int>(new int[tris.Count / 3]);
                for (int r = 0; r < src.SubMeshCount; r++)
                {
                    SubMeshRange range = src.SubMeshes[r];
                    for (int t = range.TriangleStart; t < range.TriangleStart + range.TriangleCount && t < sub.Count; t++) sub[t] = r;
                }
                float most2 = most * most;
                var mid = new Dictionary<long, int>();
                for (passes = 0; passes < 16; passes++)
                {
                    mid.Clear();
                    int Mid(int a, int b)
                    {
                        if (Vec3.DistanceSq(pos[a], pos[b]) <= most2) return -1;
                        long key = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
                        if (mid.TryGetValue(key, out int m)) return m;
                        m = pos.Count;
                        pos.Add((pos[a] + pos[b]) * 0.5f);
                        nrm?.Add((nrm[a] + nrm[b]).Normalized);
                        uv?.Add((uv[a] + uv[b]) * 0.5f);
                        mid[key] = m;
                        return m;
                    }
                    var nt = new List<int>(tris.Count * 2);
                    var ns = new List<int>(sub.Count * 2);
                    void Add(int a, int b, int c, int sm) { nt.Add(a); nt.Add(b); nt.Add(c); ns.Add(sm); }
                    for (int t = 0; t < sub.Count; t++)
                    {
                        int a = tris[3 * t], b = tris[3 * t + 1], c = tris[3 * t + 2], sm = sub[t];
                        int ab = Mid(a, b), bc = Mid(b, c), ca = Mid(c, a);
                        int split = (ab >= 0 ? 1 : 0) + (bc >= 0 ? 1 : 0) + (ca >= 0 ? 1 : 0);
                        if (split == 0) { Add(a, b, c, sm); continue; }
                        if (split == 3) { Add(a, ab, ca, sm); Add(ab, b, bc, sm); Add(ca, bc, c, sm); Add(ab, bc, ca, sm); continue; }
                        // turned (winding kept) so that one long edge is ab, or two are ab and bc
                        if (split == 1 ? bc >= 0 : ab < 0) (a, b, c, ab, bc, ca) = (b, c, a, bc, ca, ab);
                        else if (split == 1 ? ca >= 0 : bc < 0) (a, b, c, ab, bc, ca) = (c, a, b, ca, ab, bc);
                        if (split == 1) { Add(a, ab, c, sm); Add(ab, b, c, sm); continue; }
                        Add(ab, b, bc, sm);
                        if (Vec3.DistanceSq(pos[a], pos[bc]) <= Vec3.DistanceSq(pos[ab], pos[c])) { Add(a, ab, bc, sm); Add(a, bc, c, sm); }
                        else { Add(a, ab, c, sm); Add(ab, bc, c, sm); }
                    }
                    if (mid.Count == 0) break;
                    tris = nt;
                    sub = ns;
                }
                var outMesh = new MeshData(pos.ToArray(), tris.ToArray(), src.Name) { Normals = nrm?.ToArray(), UVs = uv?.ToArray(), TriangleSubMeshIds = sub.ToArray() };
                outMesh.RebuildSubMeshesFromIds(Math.Max(1, src.SubMeshCount), src.SubMeshCount > 0 ? src.SubMeshes.Select(r => r.MaterialIndex).ToArray() : null);
                return outMesh;
            }

            /// <summary>
            /// A swept tube (HollowOrganMesh.Sweep with its closed end) closed at its open start too, by a flat disc of
            /// rings no more than spacing apart down to its centre: Sweep leaves the start open (the old wall's rim was
            /// pinned there), the world fills only closed surfaces. The open rim must be Sweep's first ring (its first
            /// vertices); the disc's triangles face back along the line.
            /// </summary>
            static MeshData CapStart(MeshData tube, float spacing)
            {
                int[] tri = tube.Triangles;
                var uses = new Dictionary<long, int>();
                for (int t = 0; t + 2 < tri.Length; t += 3)
                    for (int e = 0; e < 3; e++)
                    {
                        int a = tri[t + e], b = tri[t + (e + 1) % 3];
                        long key = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
                        uses[key] = uses.TryGetValue(key, out int n) ? n + 1 : 1;
                    }
                var rim = new HashSet<int>();
                foreach (KeyValuePair<long, int> kv in uses) if (kv.Value == 1) { rim.Add((int)(kv.Key >> 32)); rim.Add((int)(kv.Key & 0xffffffffL)); }
                int seg = rim.Count;
                if (seg < 3 || 2 * seg > tube.VertexCount || Enumerable.Range(0, seg).Any(i => !rim.Contains(i)))
                    throw new InvalidOperationException("the swept tube's open rim is not its first ring (" + seg + " open vertices)");
                var pos = new List<Vec3>(tube.Positions);
                var all = new List<int>(tri);
                Vec3 c0 = Vec3.Zero, c1 = Vec3.Zero;
                for (int q = 0; q < seg; q++) { c0 += pos[q]; c1 += pos[seg + q]; }
                c0 = c0 * (1f / seg);
                c1 = c1 * (1f / seg);
                Vec3 back = (c0 - c1).Normalized;
                float r0 = 0f;
                for (int q = 0; q < seg; q++) r0 += Vec3.Distance(pos[q], c0);
                r0 /= seg;
                void Tri(int a, int b, int c)
                {
                    if (Vec3.Dot(Vec3.Cross(pos[b] - pos[a], pos[c] - pos[a]), back) < 0f) { int sw = b; b = c; c = sw; }
                    all.Add(a); all.Add(b); all.Add(c);
                }
                int rings = Math.Max(1, (int)MathF.Ceiling(r0 / spacing));
                int prev = 0;
                for (int k = 1; k < rings; k++)
                {
                    float f = 1f - (float)k / rings;
                    int start = pos.Count;
                    for (int q = 0; q < seg; q++) pos.Add(c0 + (pos[q] - c0) * f);
                    for (int q = 0; q < seg; q++)
                    {
                        int a = prev + q, b = prev + (q + 1) % seg, c = start + q, d = start + (q + 1) % seg;
                        Tri(a, b, d);
                        Tri(a, d, c);
                    }
                    prev = start;
                }
                int centre = pos.Count;
                pos.Add(c0);
                for (int q = 0; q < seg; q++) Tri(prev + q, prev + (q + 1) % seg, centre);
                return new MeshData(pos.ToArray(), all.ToArray(), tube.Name);
            }

            /// <summary>
            /// A sheet (a grid of rows by cols points, wound as the old sheet: (i0, i2, i1), (i1, i2, i3)) thickened into a
            /// closed slab: its two faces thick / 2 either side along the grid's vertex normals, and its rim stitched between
            /// them round the grid's border in levels no more than spacing apart. Wound outward throughout (the face on the
            /// normals' side as the grid, the other turned, the rim to match both).
            /// </summary>
            static MeshData Slab(Vec3[] grid, int rows, int cols, float thick, float spacing, string name)
            {
                var tris = new List<int>();
                for (int r = 0; r + 1 < rows; r++)
                    for (int c = 0; c + 1 < cols; c++)
                    {
                        int i0 = r * cols + c, i1 = i0 + 1, i2 = i0 + cols, i3 = i2 + 1;
                        tris.Add(i0); tris.Add(i2); tris.Add(i1);
                        tris.Add(i1); tris.Add(i2); tris.Add(i3);
                    }
                var sheet = new MeshData(grid, tris.ToArray(), name);
                sheet.RecalculateNormals();
                Vec3[] nrm = sheet.Normals;
                int n = grid.Length;
                float half = 0.5f * thick;
                var pos = new List<Vec3>(2 * n + 4 * (rows + cols));
                for (int i = 0; i < n; i++) pos.Add(grid[i] + nrm[i] * half);
                for (int i = 0; i < n; i++) pos.Add(grid[i] - nrm[i] * half);
                var all = new List<int>(tris);
                for (int t = 0; t < tris.Count; t += 3) { all.Add(tris[t] + n); all.Add(tris[t + 2] + n); all.Add(tris[t + 1] + n); }
                // the border, each edge a -> b the way the grid's own triangles run it: the last row on, the last column
                // back, the first row back, the first column on
                int lastRow = rows - 1, lastCol = cols - 1;
                var loop = new List<int>();
                for (int c = 0; c < lastCol; c++) loop.Add(lastRow * cols + c);
                for (int r = lastRow; r > 0; r--) loop.Add(r * cols + lastCol);
                for (int c = lastCol; c > 0; c--) loop.Add(c);
                for (int r = 0; r < lastRow; r++) loop.Add(r * cols);
                int levels = Math.Max(1, (int)MathF.Ceiling(thick / spacing));
                var at = new int[levels + 1][];
                at[0] = loop.ToArray();
                at[levels] = loop.Select(v => v + n).ToArray();
                for (int l = 1; l < levels; l++)
                {
                    at[l] = new int[loop.Count];
                    float off = half - thick * l / levels;
                    for (int i = 0; i < loop.Count; i++) { at[l][i] = pos.Count; pos.Add(grid[loop[i]] + nrm[loop[i]] * off); }
                }
                for (int i = 0; i < loop.Count; i++)
                {
                    int j = (i + 1) % loop.Count;
                    for (int l = 0; l < levels; l++)
                    {
                        int a0 = at[l][i], b0 = at[l][j], a1 = at[l + 1][i], b1 = at[l + 1][j];
                        all.Add(b0); all.Add(a0); all.Add(a1);
                        all.Add(b0); all.Add(a1); all.Add(b1);
                    }
                }
                return new MeshData(pos.ToArray(), all.ToArray(), name);
            }

            /// <summary>The edges used by more than two triangles once the vertices are welded by place (MeshNote's "overused by place").</summary>
            static int OverusedByPlace(MeshData m)
            {
                var weld = new Dictionary<(int, int, int), int>();
                var id = new int[m.VertexCount];
                for (int i = 0; i < id.Length; i++)
                {
                    Vec3 p = m.Positions[i];
                    var key = ((int)MathF.Round(p.x * 1e6f), (int)MathF.Round(p.y * 1e6f), (int)MathF.Round(p.z * 1e6f));
                    if (!weld.TryGetValue(key, out int w)) { w = weld.Count; weld[key] = w; }
                    id[i] = w;
                }
                var uses = new Dictionary<long, int>();
                int[] tri = m.Triangles;
                for (int t = 0; t + 2 < tri.Length; t += 3)
                    for (int e = 0; e < 3; e++)
                    {
                        int a = id[tri[t + e]], b = id[tri[t + (e + 1) % 3]];
                        long k = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
                        uses[k] = uses.TryGetValue(k, out int n) ? n + 1 : 1;
                    }
                int over = 0;
                foreach (int c in uses.Values) if (c > 2) over++;
                return over;
            }

            /// <summary>
            /// Fusion of a sheet's grid (the mid-surface): points far apart along the surface (more than apartAlong, by the arc lengths
            /// along a row and down a column) yet nearer in space than apartIn. A fold's limbs are such points; coincident stations
            /// (zero-area triangles) lie close along the surface too, so they do not count. Returns the number of such points
            /// and the closest such distance (m).
            /// </summary>
            static int FusedPoints(Vec3[] grid, int rows, int cols, float apartAlong, float apartIn, out float closest)
            {
                var P = new Vector3[grid.Length];
                for (int i = 0; i < P.Length; i++) P[i] = CoreConvert.ToVector3(grid[i]);
                float in2 = apartIn * apartIn; int fusedN = 0; float best = float.MaxValue;
                var dist = new Dictionary<int, float>(); var open = new List<(float, int)>();
                for (int a = 0; a < P.Length; a++)
                {
                    bool any = false;
                    for (int b = a + 1; b < P.Length && !any; b++) any = (P[a] - P[b]).sqrMagnitude < in2;
                    if (!any) continue;
                    // the surface distance from a, up to apartAlong: a shortest path over the grid's points (the four sides and both diagonals of a cell, so a sheared
                    // grid counts as the surface it is); the points it does not reach are far along the surface
                    dist.Clear(); open.Clear(); dist[a] = 0f; open.Add((0f, a));
                    while (open.Count > 0)
                    {
                        int mi = 0; for (int q = 1; q < open.Count; q++) if (open[q].Item1 < open[mi].Item1) mi = q;
                        (float du, int u) = open[mi]; open.RemoveAt(mi);
                        if (du > dist[u]) continue;
                        int ru = u / cols, cu = u % cols;
                        for (int dr = -1; dr <= 1; dr++)
                            for (int dc = -1; dc <= 1; dc++)
                            {
                                int r2 = ru + dr, c2 = cu + dc;
                                if ((dr == 0 && dc == 0) || r2 < 0 || r2 >= rows || c2 < 0 || c2 >= cols) continue;
                                int v = r2 * cols + c2; float nd = du + Vector3.Distance(P[u], P[v]);
                                if (nd <= apartAlong && (!dist.TryGetValue(v, out float prior) || nd < prior)) { dist[v] = nd; open.Add((nd, v)); }
                            }
                    }
                    for (int b = a + 1; b < P.Length; b++)
                    {
                        float d2 = (P[a] - P[b]).sqrMagnitude;
                        if (d2 >= in2 || dist.ContainsKey(b)) continue;
                        fusedN++; best = Mathf.Min(best, Mathf.Sqrt(d2));
                    }
                }
                closest = best;
                return fusedN;
            }

            /// <summary>
            /// For the log: a mesh's vertices and triangles, its mean and longest edge, and whether it is closed: every edge
            /// of two triangles, by its vertices' indices and once they are welded by place (what the world's voxelizing
            /// sees). A seam of split vertices is open by index only; vertices that lie on each other (the sheet's stations
            /// on one vertex of Of or of the part, as in the old sheet) make zero-area triangles, edges overused by place only.
            /// </summary>
            static string MeshNote(MeshData m)
            {
                var weld = new Dictionary<(int, int, int), int>();
                var id = new int[m.VertexCount];
                for (int i = 0; i < id.Length; i++)
                {
                    Vec3 p = m.Positions[i];
                    var key = ((int)MathF.Round(p.x * 1e6f), (int)MathF.Round(p.y * 1e6f), (int)MathF.Round(p.z * 1e6f));
                    if (!weld.TryGetValue(key, out int w)) { w = weld.Count; weld[key] = w; }
                    id[i] = w;
                }
                var byPlace = new Dictionary<long, int>();
                var byIndex = new Dictionary<long, int>();
                double sum = 0;
                float longest = 0f;
                int count = 0;
                int[] tri = m.Triangles;
                long Key(int u, int v) => u < v ? ((long)u << 32) | (uint)v : ((long)v << 32) | (uint)u;
                for (int t = 0; t + 2 < tri.Length; t += 3)
                    for (int e = 0; e < 3; e++)
                    {
                        int a = tri[t + e], b = tri[t + (e + 1) % 3];
                        float len = Vec3.Distance(m.Positions[a], m.Positions[b]);
                        sum += len; count++; longest = Math.Max(longest, len);
                        long kp = Key(id[a], id[b]), ki = Key(a, b);
                        byPlace[kp] = byPlace.TryGetValue(kp, out int np) ? np + 1 : 1;
                        byIndex[ki] = byIndex.TryGetValue(ki, out int ni) ? ni + 1 : 1;
                    }
                string Closed(Dictionary<long, int> uses)
                {
                    int open = 0, over = 0;
                    foreach (int c in uses.Values) { if (c == 1) open++; else if (c > 2) over++; }
                    return open == 0 && over == 0 ? "closed" : open + " open and " + over + " overused edges";
                }
                return m.VertexCount + " vertices, " + m.TriangleCount + " triangles, edges " + (count > 0 ? sum / count * 1000.0 : 0.0).ToString("0.00") + " mm mean and " + (longest * 1000f).ToString("0.00") + " mm longest, " +
                       "by index " + Closed(byIndex) + ", by place " + Closed(byPlace);
            }

            // ---- the world's settings, derived from the tissues (C1): the scene's .world.args

            /// <summary>The full extent (m) across of each fine clean tissue: a tube's smallest diameter, a sheet's slab thickness (for the fine divisor).</summary>
            readonly Dictionary<string, float> _thin = new Dictionary<string, float>();
            /// <summary>How near (m) a static part's surface must come to the main tissue's to count as its bed.</summary>
            const float BedReach = 0.003f;
            /// <summary>How near (m) a static organ's bounds must come to the data tissues' bounds to join the world.</summary>
            const float WorldReach = 0.04f;
            /// <summary>The fine lattice's most cells (the solver stops at 40 million; half of that is already heavy).</summary>
            const long FineCellsMost = 20_000_000;
            /// <summary>The fewest fine spacings the thinnest fine tissue is to be across.</summary>
            const float FineAcross = 3f;

            /// <summary>The part's name as DissectWorld.ClassOf matches it: without the FJ number, _ for a space.</summary>
            static string WorldName(BodyPartEntry p)
            {
                string n = (p.Name ?? p.Id ?? "").Trim();
                if (n.Length > 3 && n[0] == 'F' && n[1] == 'J' && char.IsDigit(n[2])) { int sp = n.IndexOf(' '); if (sp > 0) n = n.Substring(sp + 1).Trim(); }
                return n.Replace(' ', '_');
            }

            /// <summary>
            /// A CT patient's part ("Liver (CT s1233)") by its name up to the patient's tag and a star, so it matches whatever
            /// the patient's tag is (the entries the runner had by hand); an atlas part by its whole name.
            /// </summary>
            static string WorldPattern(string name)
            {
                int ct = name.IndexOf("_(CT", StringComparison.OrdinalIgnoreCase);
                return ct > 0 ? name.Substring(0, ct + 4) + "*" : name;
            }

            /// <summary>
            /// The vessels, the ducts and the fat that LapIsOrgan counts as organs: too thin for the world's lattice, and the
            /// hand-written lists never took them (the bile ducts have a look of their own; the gall bladder has it too).
            /// </summary>
            static bool IsThin(BodyPartEntry p)
            {
                string n = (p.Name ?? "").ToLowerInvariant();
                return p.Look == "Artery" || p.Look == "Vein" || p.Look == "Fat" || (p.Look == "Bile" && (n.Contains("duct") || n.Contains("tributary") || n.Contains("biliary")));
            }

            static float BoundsGap(Bounds a, Bounds b)
            {
                Vector3 d = Vector3.Max(Vector3.zero, Vector3.Max(a.min - b.max, b.min - a.max));
                return d.magnitude;
            }

            /// <summary>
            /// Derives the world's organs and the fine divisor from the tissues just made and writes them beside the scene
            /// (Assets/Surgeo/Scenes/WorldArgs~/NAME.world.args, a first comment line with the coarse spacing, then flags one to a line; Tools/Regress/regress_run.py reads it in place of
            /// the case file's World). organs: the static parts the main tissue's rest surface touches or comes within 3 mm
            /// of (its bed; none when there are none). more: any other static organ whose bounds come within 40 mm of the
            /// union of the data tissues' bounds, one body per part except the groups the hand-written lists used (the
            /// stomach with the duodenum, the colon's parts, the small bowel). Left out: the parts the structures are made
            /// from (not static), the wall and the lining (LapIsOrgan is false for them), the vessels and the fat. fine: the smallest
            /// divisor that keeps the thinnest fine tissue FineAcross spacings across, written only when it is not
            /// args_world.txt's.
            /// </summary>
            void WriteWorldArgs(LapContext x)
            {
                var log = new System.Text.StringBuilder();
                string mainName = _world.FirstOrDefault(kv => kv.Value != null && kv.Value.Main).Key;
                var all = new Bounds();
                bool anyBounds = false;
                foreach (DataStructureSpec s in _f.Structures)
                {
                    if (!_rest.TryGetValue(s.Name, out MeshData md) || md.VertexCount == 0) continue;
                    Bounds b = BoundsOf(md);
                    if (anyBounds) all.Encapsulate(b); else { all = b; anyBounds = true; }
                }
                if (!anyBounds) { Debug.LogWarning("Surgeo: data case: world settings: no tissue made, nothing derived."); return; }

                // ---- the main tissue's bed
                var bed = new List<(BodyPartEntry part, float gap)>();
                var touching = new List<(BodyPartEntry part, float gap)>();
                var skipped = new List<string>();
                MeshData mainRest = mainName != null && _rest.TryGetValue(mainName, out MeshData mr) ? mr : null;
                Vector3[] mainV = mainRest?.Positions.Select(CoreConvert.ToVector3).ToArray();
                TriGrid mainGrid = mainRest != null ? new TriGrid(mainV, mainRest.Triangles, BedReach, BoundsOf(mainRest)) : null;
                var candidates = new List<(BodyPartEntry part, float boundsGap)>();
                foreach (var (part, go) in x.StaticParts)
                {
                    // static parts are already without the parts the structures are made from (LapCase.NotStatic); a sheet's far
                    // part (the stomach for the gastrosplenic ligament) stays: it is static, and the world holds the sheet on it
                    if (part.Mesh == null || !LapIsOrgan(part)) continue;
                    if (IsThin(part)) { skipped.Add(part.Name); continue; }
                    candidates.Add((part, BoundsGap(all, part.Mesh.bounds)));
                }
                if (mainRest != null)
                {
                    Bounds mb = BoundsOf(mainRest);
                    foreach (var (part, _) in candidates)
                    {
                        if (BoundsGap(mb, part.Mesh.bounds) > BedReach) continue;
                        Vector3[] pv = part.Mesh.vertices;
                        var partGrid = new TriGrid(pv, part.Mesh.triangles, BedReach, mb);
                        float gap = float.MaxValue;
                        foreach (Vector3 p in pv) gap = Mathf.Min(gap, mainGrid.Nearest(p));
                        foreach (Vector3 p in mainV) gap = Mathf.Min(gap, partGrid.Nearest(p));
                        if (gap <= BedReach) touching.Add((part, gap));
                    }
                }
                touching = touching.OrderBy(b => b.gap).ThenBy(b => b.part.Id, StringComparer.Ordinal).ToList();
                // The bed is declared (case.json Bed: part ids or names), not guessed from the surfaces: in data mode every data
                // tissue glues to the organs of the bed, so a colon that only touches the spleen must not become one. A
                // declared part is looked up among the static organs (a CT patient's by its name).
                // the static parts a Bed entry names (the case's, or a structure's)
                // a Bed entry resolves against ALL the static parts (thin ones too: the renal vein is a Bed part though it is no candidate for the world's organs)
                var bedPool = x.StaticParts.Select(sp => sp.Item1).Where(q => q != null && q.Mesh != null).ToList();
                List<BodyPartEntry> FindBedParts(string entry, string role)
                {
                    var res = bedPool.Where(q => string.Equals(q.Id, entry, StringComparison.OrdinalIgnoreCase) || string.Equals(q.Name, entry, StringComparison.OrdinalIgnoreCase)).ToList();
                    bool entryIsId = entry.Length > 2 && entry.StartsWith("FJ", StringComparison.OrdinalIgnoreCase) && char.IsDigit(entry[2]);
                    if (res.Count == 0 && !entryIsId) res = bedPool.Where(q => (q.Name ?? "").IndexOf(entry, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                    if (res.Count == 0 && entryIsId && IsPatient(x) && x.Catalog.Find(entry) == null)
                    {
                        // an atlas id the patient's catalog dropped: its CT stand-in, if a multi-part rule took it (the liver's segments)
                        BodyPartEntry ctPart = StandInFor(x, entry, role);
                        if (ctPart != null) res = bedPool.Where(q => q.Id == ctPart.Id).ToList();
                    }
                    return res;
                }
                foreach (string d in _f.Bed ?? Array.Empty<string>())
                {
                    var found = FindBedParts(d, "Bed");
                    if (found.Count == 0)
                    {
                        string msg = "Surgeo: data case '" + _f.Key + "': Bed '" + d + "' is not a static organ of this catalog" + (IsPatient(x) ? " (the CT patient's): the case's bed does not resolve." : "; left out.");
                        if (IsPatient(x)) Debug.LogError(msg); else Debug.LogWarning(msg);
                        continue;
                    }
                    foreach (BodyPartEntry q in found) if (bed.All(b => b.part.Id != q.Id)) bed.Add((q, touching.Where(t => t.part.Id == q.Id).Select(t => t.gap).DefaultIfEmpty(-1f).First()));
                }
                // the liver is one organ: when any of its segments is the bed, the segments within reach are all glued
                var near0 = candidates.Where(c => c.boundsGap <= WorldReach).Select(c => c.part).ToList();
                if (bed.Any(b => b.part.Look == "Liver"))
                    foreach (BodyPartEntry lp in near0.Where(q => q.Look == "Liver" && bed.All(b => b.part.Id != q.Id)).ToList())
                        bed.Add((lp, BoundsGap(all, lp.Mesh.bounds)));
                var caseBedParts = bed.Select(b2 => b2.part).ToList();       // the case's top-level Bed, resolved: written to the main tissue's WorldTissue.Bed
                // ---- each tissue's own bed (WorldTissue.Bed): what the structure lists, and for a tube or sheet its own EndAt, Of and
                // far part when those are static parts (not structures of the case). A tube or sheet is glued to these alone; an
                // organ with none keeps the case's bed above.
                foreach (DataStructureSpec st in _f.Structures)
                {
                    if (!_world.TryGetValue(st.Name, out WorldTissue wt) || wt == null) continue;
                    var named = new List<string>();
                    var explicitBed = (st.Bed ?? Array.Empty<string>()).Where(e => !string.IsNullOrWhiteSpace(e)).ToList();
                    named.AddRange(explicitBed);
                    if (st.Builder == "tube") { if (!string.IsNullOrEmpty(st.EndAt) && !_world.ContainsKey(st.EndAt)) named.Add(st.EndAt); }
                    else if (st.Builder == "sheet")
                    {
                        named.AddRange(st.Parts ?? Array.Empty<string>());
                        if (!string.IsNullOrEmpty(st.Of) && !_world.ContainsKey(st.Of)) named.Add(st.Of);
                    }
                    var tBed = new List<BodyPartEntry>();
                    foreach (string nm in named)
                    {
                        var hit = FindBedParts(nm, "structure '" + st.Name + "' Bed");
                        if (hit.Count == 0 && explicitBed.Contains(nm))
                        {
                            string msg = "Surgeo: data case '" + _f.Key + "': structure '" + st.Name + "' Bed '" + nm + "' is not a static organ of this catalog" + (IsPatient(x) ? " (the CT patient's): its bed does not resolve." : "; left out.");
                            if (IsPatient(x)) Debug.LogError(msg); else Debug.LogWarning(msg);
                        }
                        foreach (BodyPartEntry q in hit) if (tBed.All(b => b.Id != q.Id)) tBed.Add(q);
                    }
                    if (tBed.Any(b => b.Look == "Liver"))
                        foreach (BodyPartEntry lp in near0.Where(q => q.Look == "Liver" && tBed.All(b => b.Id != q.Id)).ToList()) tBed.Add(lp);
                    // atlas parts by their FJ id (the world compares it exactly); a CT part by its name up to "(CT"
                    wt.Bed = tBed.Select(b => IsCtPart(b) || string.IsNullOrEmpty(b.Id) ? WorldPattern(WorldName(b)).TrimEnd('*') : b.Id).Distinct().ToArray();
                    wt.BedSet = true;
                    if (wt.Main && caseBedParts.Count > 0)
                    {
                        // the main organ's explicit Bed: the case's own list (the world then glues it to those parts only)
                        wt.Bed = wt.Bed.Concat(caseBedParts.Select(b3 => IsCtPart(b3) || string.IsNullOrEmpty(b3.Id) ? WorldPattern(WorldName(b3)).TrimEnd('*') : b3.Id)).Distinct().ToArray();
                        log.Append("main tissue '" + st.Name + "': Bed set from the case: " + string.Join(", ", caseBedParts.Select(b3 => b3.Id + " " + b3.Name)) + "\n");
                    }
                    // every resolved Bed part goes into -organs (class 1, so the world's glue stage takes it)
                    var addedBed = new List<string>(); var notAdded = new List<string>();
                    foreach (BodyPartEntry q in tBed.Concat(wt.Main ? caseBedParts : new List<BodyPartEntry>()).Distinct())
                    {
                        if (IsThin(q)) log.Append("Bed part " + q.Id + " " + q.Name + " is thin: added to the world for its Bed; may give few glue blocks\n");
                        if (st.Builder != "organ") { notAdded.Add(q.Id + " " + q.Name); continue; }      // a sheet or tube is glued by its own rule (J3 / its end), not through -organs
                        if (bed.All(b4 => b4.part.Id != q.Id)) { bed.Add((q, -1f)); addedBed.Add(q.Id + " " + q.Name); }
                    }
                    if (notAdded.Count > 0) log.Append("Bed of '" + st.Name + "' (" + st.Builder + "): glued by its own rule, not added to -organs: " + string.Join(", ", notAdded) + (char)92 + "n");
                    if (addedBed.Count > 0) log.Append("added for its Bed: '" + st.Name + "': " + string.Join(", ", addedBed) + "\n");
                    if (wt.Narrow && wt.Bed.Length == 0) Debug.LogError("Surgeo: data case: narrow sheet '" + st.Name + "' has no Bed: its far part is not a static organ the world holds, so nothing glues it (its pins are gone).");
                    // the structures it is joined to (the world joins two data tissues only where one names the other): a tube's EndAt, a sheet's Of and its seams' tissues
                    var joinedTo = new List<string>();
                    if (st.Builder == "tube" && !string.IsNullOrEmpty(st.EndAt) && _world.ContainsKey(st.EndAt)) joinedTo.Add(st.EndAt);
                    if (st.Builder == "sheet")
                    {
                        if (!string.IsNullOrEmpty(st.Of) && _world.ContainsKey(st.Of)) joinedTo.Add(st.Of);
                        foreach (string sn in wt.SeamNames ?? Array.Empty<string>())
                        {
                            string other = sn.StartsWith("seam_", StringComparison.Ordinal) ? sn.Substring(5) : sn;
                            if (_world.ContainsKey(other) && !joinedTo.Contains(other)) joinedTo.Add(other);
                        }
                    }
                    wt.JoinedTo = joinedTo.ToArray();
                    // a Root-free tube attached only at its EndAt (the appendix): glued there, not along its length
                    wt.GlueReach = st.Builder == "tube" && string.Equals(st.Root, "free", StringComparison.OrdinalIgnoreCase) && explicitBed.Count == 0 && wt.Bed.Length > 0 ? WorldInto + 0.001f : 0f;
                    log.Append("tissue bed of '" + st.Name + "' (" + st.Builder + "): " + (st.Builder == "organ" && wt.Bed.Length == 0 ? "the case's bed" : wt.Bed.Length == 0 ? "none (it only collides with the organs it lies on)" : string.Join(", ", tBed.Select(b => b.Name)) + (wt.GlueReach > 0f ? ", within " + (wt.GlueReach * 1000f).ToString("0") + " mm of it" : "")) + (wt.JoinedTo.Length > 0 ? "; joined to " + string.Join(", ", wt.JoinedTo) : "") + "\n");
                }
                var bedIds = new HashSet<string>(bed.Select(b => b.part.Id));
                // -organs matches by substring and does not read a star (OrganParts), so a CT part is its name up to the tag
                string organs = bed.Count == 0 ? "none" : string.Join(";", bed.Select(b => WorldPattern(WorldName(b.part)).TrimEnd('*')).Distinct());
                log.Append("bed of '" + (mainName ?? "no main tissue") + "', declared in case.json: " + (bed.Count == 0 ? "none" : string.Join(", ", bed.Select(b => b.part.Name + (b.gap >= 0f ? " " + (b.gap * 1000f).ToString("0.0") + " mm" : "")))) + "\n");
                var undeclared = touching.Where(t => !bedIds.Contains(t.part.Id)).ToList();
                if (undeclared.Count > 0) log.Append("touching but not declared (surface within " + (BedReach * 1000f).ToString("0") + " mm): " + string.Join(", ", undeclared.Select(t => t.part.Name + " " + (t.gap * 1000f).ToString("0.0") + " mm")) + "\n");

                // ---- the other organs within reach
                var near = candidates.Where(c => !bedIds.Contains(c.part.Id) && c.boundsGap <= WorldReach).OrderBy(c => c.boundsGap).ThenBy(c => c.part.Id, StringComparer.Ordinal).ToList();
                var groups = new List<List<string>>();          // each a body: its patterns, joined with +
                var byKey = new Dictionary<string, List<string>>();
                foreach (var (part, gap) in near)
                {
                    string n = WorldName(part), low = n.ToLowerInvariant(), pat = WorldPattern(n), key = null;
                    bool bowel = LapIsSmallBowel(part) && part.Look == "Bowel";
                    if (bowel && (low.Contains("jejun") || low.Contains("ileum"))) { key = "small bowel"; pat = low.Contains("jejun") ? "jejunum*" : "ileum*"; }
                    else if (bowel && low.StartsWith("small_bowel")) key = "small bowel";
                    else if (part.Look == "Liver") key = "liver";
                    else if (low.Contains("stomach") || low.Contains("duodenum")) key = "stomach";
                    else if (low.Contains("colon") && !low.Contains("mesocolon")) key = "colon";
                    if (key == null) { groups.Add(new List<string> { pat }); continue; }
                    if (!byKey.TryGetValue(key, out List<string> g)) { g = new List<string>(); byKey[key] = g; groups.Add(g); }
                    if (!g.Contains(pat)) g.Add(pat);
                }
                if (groups.Count > 58) { Debug.LogWarning("Surgeo: data case: world settings: " + groups.Count + " bodies; DissectWorld.ClassOf takes 58, the rest left out."); groups = groups.Take(58).ToList(); }
                string more = groups.Count == 0 ? "none" : string.Join(";", groups.Select(g => string.Join("+", g)));
                log.Append("within " + (WorldReach * 1000f).ToString("0") + " mm of the tissues' bounds: " + (near.Count == 0 ? "none" : string.Join(", ", near.Select(c => c.part.Name + " " + (c.boundsGap * 1000f).ToString("0.0") + " mm")))).Append('\n');
                if (skipped.Count > 0) log.Append("not taken (vessels, ducts and fat): " + skipped.Count + " parts\n");

                // ---- the fine lattice's divisor
                float coarse = 0.003f;
                int shared = 0;
                string[] tok = (ReadArgsWorld() ?? "").Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i + 1 < tok.Length; i++)
                {
                    if (tok[i] == "-surgeo-dissect-world" && float.TryParse(tok[i + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float mm) && mm > 0f) coarse = mm * 1e-3f;
                    if (tok[i] == "-surgeo-dissect-world-fine" && int.TryParse(tok[i + 1], out int d0)) shared = d0;
                }
                var fine = _world.Where(kv => kv.Value != null && kv.Value.Fine && _thin.ContainsKey(kv.Key)).Select(kv => kv.Key).ToList();
                string fineLine = null;
                if (fine.Count > 0)
                {
                    // _thin is each fine tissue's full extent across (a tube's diameter, a sheet's thickness)
                    string thinnest = fine.OrderBy(k => _thin[k]).First();
                    float thin = _thin[thinnest];
                    int want = Math.Max(Math.Max(2, shared), (int)Math.Ceiling(FineAcross * coarse / thin - 1e-4f));
                    Vector3 lo = Vector3.positiveInfinity, hi = Vector3.negativeInfinity;
                    foreach (string k in fine) { Bounds b = BoundsOf(_rest[k]); lo = Vector3.Min(lo, b.min); hi = Vector3.Max(hi, b.max); }
                    Vector3 ext = hi - lo;
                    long Cells(int d) { float h = coarse / d; return (long)(Mathf.CeilToInt(ext.x / h + 3f) + 4) * (Mathf.CeilToInt(ext.y / h + 3f) + 4) * (Mathf.CeilToInt(ext.z / h + 3f) + 4); }
                    // past the budget the solver throws and the world is off (DissectWorld, 40 million): the divisor comes down
                    int div = want;
                    while (div > 2 && Cells(div) > FineCellsMost) div--;
                    float hf = coarse / div;
                    log.Append("fine lattice: the thinnest fine tissue is '" + thinnest + "' (" + (thin * 1000f).ToString("0.00") + " mm across), coarse spacing " + (coarse * 1000f).ToString("0.0") + " mm, args_world.txt " + (shared > 0 ? shared.ToString() : "none") + ": wanted divisor " + want + ", taken " + div + " (" + (hf * 1000f).ToString("0.00") + " mm, " + (thin / hf).ToString("0.0") + " across), about " + (Cells(div) / 1e6).ToString("0.0") + " million cells in " + (ext.x * 1000f).ToString("0") + " x " + (ext.y * 1000f).ToString("0") + " x " + (ext.z * 1000f).ToString("0") + " mm; the divisor is for the coarse spacing h = " + (coarse * 1000f).ToString("0.0") + " mm.\n");
                    if (div < want) Debug.LogWarning("Surgeo: data case: world settings: divisor " + want + " would need " + Cells(want) + " fine cells (budget " + FineCellsMost + "); took " + div + ", the thinnest tissue is " + (thin / hf).ToString("0.0") + " spacings across.");
                    if (div != shared) fineLine = "-surgeo-dissect-world-fine " + div;
                }

                string text = "# coarse spacing (mm) the divisor was derived for: " + (coarse * 1000f).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "\n-surgeo-dissect-world-organs " + organs + "\n-surgeo-dissect-world-more " + more + "\n" + (fineLine != null ? fineLine + "\n" : "")
                    // the cut's near-the-blade margins by each particle's own lattice: the clean tubes and sheets are all on the
                    // fine one, which the coarse margins searched 14 mm round the blade (app w11: the same cut, step 10's p99
                    // 87 to 57 ms; the clean ligament's sweeps 32-82 ms each in w25)
                    + "-surgeo-dissect-world-cut-fine-reach\n"
                    // 3 substeps, not 6: w32's chole at 3 held every gate its 6-substep control held (soft_in_static 0,
                    // world_deepest 1.74 vs 1.71 mm, behind_lining and the plan the same) and its worst frame median fell
                    // from 50.9 to 40.3 ms. To be confirmed per case (w35, the baseline set with a 6-substep control).
                    + "-surgeo-dissect-world-substeps 3\n";
                string path = WorldArgsPath();
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, text);
                Debug.Log("Surgeo: data case '" + _f.Key + "': the world's settings, derived and written to " + path + ":\n" + log + text);
            }

            /// <summary>The scene's derived world flags: Scenes/WorldArgs~/NAME.world.args (a folder ending in ~ is not imported by Unity).</summary>
            string WorldArgsPath()
            {
                string scene = Path.GetFullPath(Path.Combine(Application.dataPath, "..", ScenePath));
                return Path.Combine(Path.GetDirectoryName(scene), "WorldArgs~", Path.GetFileNameWithoutExtension(scene) + ".world.args");
            }

            /// <summary>
            /// Every data-case build starts by deleting the scene's .world.args (clean or not), so a file left by an earlier
            /// build never outlives it: it is written again only when the settings were derived (WriteWorldArgs).
            /// </summary>
            void DeleteWorldArgs()
            {
                try { string path = WorldArgsPath(); if (File.Exists(path)) File.Delete(path); }
                catch (Exception e) { Debug.LogWarning("Surgeo: data case: the old .world.args could not be deleted: " + e.Message); }
            }

            /// <summary>Tools/Regress/args_world.txt's text (the shared world flags), or null when it is not there.</summary>
            static string ReadArgsWorld()
            {
                string path = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Tools", "Regress", "args_world.txt"));
                return File.Exists(path) ? File.ReadAllText(path) : null;
            }

            static Bounds BoundsOf(MeshData m)
            {
                Vector3 lo = Vector3.positiveInfinity, hi = Vector3.negativeInfinity;
                foreach (Vec3 q in m.Positions) { Vector3 p = CoreConvert.ToVector3(q); lo = Vector3.Min(lo, p); hi = Vector3.Max(hi, p); }
                var b = new Bounds();
                b.SetMinMax(lo, hi);
                return b;
            }

            /// <summary>The distance from p to a polyline.</summary>
            static float PointToLine(Vector3 p, Vector3[] line)
            {
                if (line == null || line.Length == 0) return float.MaxValue;
                if (line.Length == 1) return (p - line[0]).magnitude;
                float best = float.MaxValue;
                for (int i = 0; i + 1 < line.Length; i++)
                {
                    Vector3 ab = line[i + 1] - line[i];
                    float u = ab.sqrMagnitude > 1e-12f ? Mathf.Clamp01(Vector3.Dot(p - line[i], ab) / ab.sqrMagnitude) : 0f;
                    best = Mathf.Min(best, (p - (line[i] + ab * u)).magnitude);
                }
                return best;
            }

            /// <summary>True when p lies inside a closed mesh: a ray from it in an off-axis direction crosses its triangles an odd number of times (Moller-Trumbore).</summary>
            static bool InsideMesh(Vector3 p, Vector3[] v, int[] tris)
            {
                Vector3 d = new Vector3(0.8137f, 0.3317f, 0.4770f).normalized;
                int hits = 0;
                for (int i = 0; i + 2 < tris.Length; i += 3)
                {
                    Vector3 a = v[tris[i]], e1 = v[tris[i + 1]] - a, e2 = v[tris[i + 2]] - a;
                    Vector3 pv = Vector3.Cross(d, e2);
                    float det = Vector3.Dot(e1, pv);
                    if (Mathf.Abs(det) < 1e-14f) continue;
                    float inv = 1f / det;
                    Vector3 tv = p - a;
                    float u = Vector3.Dot(tv, pv) * inv; if (u < 0f || u > 1f) continue;
                    Vector3 qv = Vector3.Cross(tv, e1);
                    float w = Vector3.Dot(d, qv) * inv; if (w < 0f || u + w > 1f) continue;
                    if (Vector3.Dot(e2, qv) * inv > 0f) hits++;
                }
                return (hits & 1) == 1;
            }

            /// <summary>
            /// A mesh's triangles in a hash grid, for the nearest surface point of a point within reach: each triangle is in
            /// every cell its bounds, grown by reach, overlap; only the triangles that come near where (a bounds) are kept.
            /// </summary>
            sealed class TriGrid
            {
                readonly Vector3[] _v;
                readonly int[] _t;
                readonly float _cell;
                readonly float _reach;
                readonly Dictionary<long, List<int>> _at = new Dictionary<long, List<int>>();

                public TriGrid(Vector3[] v, int[] t, float reach, Bounds where)
                {
                    _v = v; _t = t; _reach = reach;
                    _cell = Math.Max(0.004f, 2f * reach);
                    Bounds area = where;
                    area.Expand(2f * reach);
                    for (int i = 0; i + 2 < t.Length; i += 3)
                    {
                        Vector3 a = v[t[i]], b = v[t[i + 1]], c = v[t[i + 2]];
                        Vector3 lo = Vector3.Min(a, Vector3.Min(b, c)) - Vector3.one * reach, hi = Vector3.Max(a, Vector3.Max(b, c)) + Vector3.one * reach;
                        if (lo.x > area.max.x || hi.x < area.min.x || lo.y > area.max.y || hi.y < area.min.y || lo.z > area.max.z || hi.z < area.min.z) continue;
                        for (int ix = Mathf.FloorToInt(lo.x / _cell); ix <= Mathf.FloorToInt(hi.x / _cell); ix++)
                            for (int iy = Mathf.FloorToInt(lo.y / _cell); iy <= Mathf.FloorToInt(hi.y / _cell); iy++)
                                for (int iz = Mathf.FloorToInt(lo.z / _cell); iz <= Mathf.FloorToInt(hi.z / _cell); iz++)
                                {
                                    long key = Key(ix, iy, iz);
                                    if (!_at.TryGetValue(key, out List<int> list)) { list = new List<int>(); _at[key] = list; }
                                    list.Add(i);
                                }
                    }
                }

                static long Key(int x, int y, int z) => ((long)(x + 1048576) << 42) | ((long)(y + 1048576) << 21) | (long)(z + 1048576);

                /// <summary>The distance (m) from p to the nearest triangle within reach, or float.MaxValue when none is.</summary>
                public float Nearest(Vector3 p)
                {
                    if (!_at.TryGetValue(Key(Mathf.FloorToInt(p.x / _cell), Mathf.FloorToInt(p.y / _cell), Mathf.FloorToInt(p.z / _cell)), out List<int> list)) return float.MaxValue;
                    float best = float.MaxValue;
                    foreach (int i in list) best = Mathf.Min(best, DistanceTo(p, _v[_t[i]], _v[_t[i + 1]], _v[_t[i + 2]]));
                    return best <= _reach ? best : float.MaxValue;
                }

                /// <summary>The distance from p to the triangle abc (the closest point by Voronoi regions, Ericson, Real-Time Collision Detection 5.1.5).</summary>
                static float DistanceTo(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
                {
                    Vector3 ab = b - a, ac = c - a, ap = p - a;
                    float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
                    if (d1 <= 0f && d2 <= 0f) return (p - a).magnitude;
                    Vector3 bp = p - b;
                    float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
                    if (d3 >= 0f && d4 <= d3) return (p - b).magnitude;
                    float vc = d1 * d4 - d3 * d2;
                    if (vc <= 0f && d1 >= 0f && d3 <= 0f) return (p - (a + ab * (d1 / (d1 - d3)))).magnitude;
                    Vector3 cp = p - c;
                    float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
                    if (d6 >= 0f && d5 <= d6) return (p - c).magnitude;
                    float vb = d5 * d2 - d1 * d6;
                    if (vb <= 0f && d2 >= 0f && d6 <= 0f) return (p - (a + ac * (d2 / (d2 - d6)))).magnitude;
                    float va = d3 * d6 - d5 * d4;
                    if (va <= 0f && d4 - d3 >= 0f && d5 - d6 >= 0f) return (p - (b + (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6))))).magnitude;
                    float denom = 1f / (va + vb + vc);
                    return (p - (a + ab * (vb * denom) + ac * (vc * denom))).magnitude;
                }
            }
        }
    }
}
