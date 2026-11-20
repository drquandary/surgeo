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
    /// <summary>A laparoscopic case as data (case.json, Phase 4b of Docs/PLAN-ONE-WORLD.md): read by <see cref="FullBodySurgerySceneBuilder.LapDataCase"/>.</summary>
    [Serializable]
    public sealed class DataCaseFile
    {
        public string Key = "", Title = "", Instructions = "";
        /// <summary>The structure the ports aim at and the views look at first.</summary>
        public string Target = "";
        public DataTiltSpec Tilt = new DataTiltSpec();
        public DataPortSpec[] Ports = Array.Empty<DataPortSpec>();
        public DataStructureSpec[] Structures = Array.Empty<DataStructureSpec>();
        /// <summary>The instruments laid on the tray, by kind, in order: grasper, maryland, hook, sealer, scissors, clip_applier, loop_applier, bag, suction.</summary>
        public string[] Tools = Array.Empty<string>();
        public DataShotSpec[] Shots = Array.Empty<DataShotSpec>();
    }

    [Serializable]
    public sealed class DataTiltSpec
    {
        /// <summary>Where the sliding organs go (catalog frame: x the patient's left, y cranial, z posterior), and how far (mm).</summary>
        public float[] Direction = { 0.75f, 0.6f, 0.1f };
        public float DistanceMm = 50f;
        /// <summary>The slide's fade across the body (m): full at RightFull, none at RightNone (x), full at LowFull, none at LowNone (y).</summary>
        public float RightFull = -0.02f, RightNone = 0.06f, LowFull = 0.90f, LowNone = 1.0f;
        /// <summary>What slides: small_bowel, or words a part's name contains (transverse colon, descending colon, ...).</summary>
        public string[] Slides = { "small_bowel" };
    }

    [Serializable]
    public sealed class DataPortSpec
    {
        public string Name = "";
        /// <summary>Where on the skin (catalog frame, m): x the patient's left, y the height.</summary>
        public float[] Skin = { 0f, 0.9f };
        public float DiameterMm = 5f;
    }

    [Serializable]
    public sealed class DataStructureSpec
    {
        public string Name = "";
        /// <summary>organ (a solid soft body of a part), tube (a hollow wall along a part's centre line) or sheet (a fold between two parts).</summary>
        public string Builder = "organ";
        /// <summary>The parts (BodyParts3D ids) it is made of: an organ's or a tube's part; a sheet: the part on its far side.</summary>
        public string[] Parts = Array.Empty<string>();
        /// <summary>The look (material); none: the part's.</summary>
        public string Look = "";
        /// <summary>A tube: the part of the part's centre line it is made of (shares, from its start).</summary>
        public float From = 0f, To = 1f;
        /// <summary>A tube: the structure (or part id) its end lies at; its line starts at the far end. Its last 3 mm follow that structure when it is soft.</summary>
        public string EndAt = "";
        /// <summary>
        /// A tube with no part of its own (the atlas has no cystic artery): its line through landmarks, from its root to its
        /// end, each "PART" (the part's centre), "PART@top" or "PART@bottom" (its highest or lowest vertex), "PART@nearest:REF"
        /// (its vertex nearest REF's centre, REF a part or a structure) or a structure's name (its centre). Straight between
        /// them, 1 mm apart; its radius RadiusMm (1 mm when 0). When set, Parts is not used for its line.
        /// </summary>
        public string[] Path = Array.Empty<string>();
        /// <summary>A tube: its radius (mm; 0: the part's own) and its wall (mm).</summary>
        public float RadiusMm = 0f, WallMm = 0.7f;
        /// <summary>A sheet: the structure on its near side (its edge there follows it).</summary>
        public string Of = "";
        /// <summary>A sheet: its least width (mm; it bulges into the cavity where the two sides lie closer) and the band of the near side it runs along (mm past the nearest gap).</summary>
        public float WidthMm = 12f, BandMm = 15f;
        /// <summary>How softly it is held to its rest shape (the hold lets go where it is freed).</summary>
        public float Compliance = 0.05f;
    }

    [Serializable]
    public sealed class DataShotSpec
    {
        public string Name = "";
        /// <summary>A structure's name (its centre) or a part id.</summary>
        public string At = "";
        public float[] OffsetMm = { 0f, 0f, -10f };
        public float DistanceMm = 80f;
    }

    public static partial class FullBodySurgerySceneBuilder
    {
        /// <summary>
        /// A laparoscopic operation from data: case.json (what is soft and how it is made, the tilt, the ports, the
        /// instruments, the views) with anatomy.json and procedure.json beside it (the procedure's names and steps, carried
        /// by the <see cref="LapDataSurgeon"/>). "-surgeo-lap-case data:PATH/case.json". No C# per case: three builders
        /// make the soft structures (organ, tube, sheet) out of BodyParts3D parts, or a CT patient's parts in their place.
        /// </summary>
        public sealed class LapDataCase : LapCase
        {
            readonly DataCaseFile _f;
            readonly string _folder;
            public LapDataCase(string path)
            {
                string full = Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(Application.dataPath, "..", path));
                _folder = Path.GetDirectoryName(full);
                _f = JsonUtility.FromJson<DataCaseFile>(File.ReadAllText(full));
                if (string.IsNullOrEmpty(_f.Key)) _f.Key = Path.GetFileName(_folder);
                Debug.Log("Surgeo: data case '" + _f.Key + "' (" + _f.Title + ") from " + full + ": " + _f.Structures.Length + " structures, " + _f.Ports.Length + " ports, " + _f.Tools.Length + " instruments.");
            }

            public override string Key => _f.Key;
            public override string Title => _f.Title;
            // a CT patient's build goes to its own _CT_case paths (it overwrote the atlas case's scene, run w7splct)
            public override string ScenePath => PatientSource.ScenePath("Assets/Surgeo/Scenes/FullBodyLapData_" + _f.Key + ".unity");
            public override string AssetFolder => PatientSource.AssetFolder("Assets/Surgeo/Generated/FullBodyLapData_" + _f.Key);
            public override string LoggerName => "fullbody_lap_data_" + _f.Key;
            public override string Instructions => string.IsNullOrEmpty(_f.Instructions) ? _f.Title + " (made from data). P plays the operation, Backspace resets." : _f.Instructions;

            public override IEnumerable<string> NotStatic => _f.Structures.Where(s => s.Builder != "sheet").SelectMany(s => s.Parts);

            public override OrganSlide Tilt
            {
                get
                {
                    DataTiltSpec t = _f.Tilt ?? new DataTiltSpec();
                    Vec3 d = t.Direction != null && t.Direction.Length == 3 ? new Vec3(t.Direction[0], t.Direction[1], t.Direction[2]).Normalized : new Vec3(0.75f, 0.6f, 0.1f).Normalized;
                    return new OrganSlide { Direction = d, Distance = t.DistanceMm * 1e-3f, RightFull = t.RightFull, RightNone = t.RightNone, LowFull = t.LowFull, LowNone = t.LowNone };
                }
            }

            public override bool Tilts(BodyPartEntry p)
            {
                string n = (p.Name ?? "").ToLowerInvariant();
                foreach (string s in (_f.Tilt ?? new DataTiltSpec()).Slides ?? Array.Empty<string>())
                {
                    if (s == "small_bowel") { if (LapIsSmallBowel(p)) return true; }
                    else if (!string.IsNullOrEmpty(s) && n.Contains(s.ToLowerInvariant())) return true;
                }
                return false;
            }

            // What BuildSoft made (catalog frame), for the ports, the views and the surgeon.
            readonly Dictionary<string, Vector3> _centre = new Dictionary<string, Vector3>();
            readonly Dictionary<string, SoftBodyObject> _body = new Dictionary<string, SoftBodyObject>();
            readonly Dictionary<string, MeshData> _rest = new Dictionary<string, MeshData>();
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

            Vector3 CentreOf(LapContext x, string what)
            {
                if (!string.IsNullOrEmpty(what) && _centre.TryGetValue(what, out Vector3 c)) return c;
                BodyPartEntry e = string.IsNullOrEmpty(what) ? null : x.Catalog.Find(what);
                if (e?.Mesh != null) return e.Mesh.bounds.center;
                return new Vector3(0f, 0.95f, -0.12f);
            }

            Vector3 TargetCentre(LapContext x) => CentreOf(x, _f.Target);

            static Vector3 Mm(float[] a) => a != null && a.Length == 3 ? new Vector3(a[0], a[1], a[2]) * 1e-3f : Vector3.zero;

            public override void BuildSoft(LapContext x)
            {
                foreach (DataStructureSpec s in _f.Structures)
                {
                    EditorUtility.DisplayProgressBar("Surgeo", "Making " + s.Name, 0.35f);
                    try
                    {
                        switch (s.Builder)
                        {
                            case "organ": BuildOrgan(x, s); break;
                            case "tube": BuildTube(x, s); break;
                            case "sheet": BuildSheet(x, s); break;
                            default: Debug.LogError("Surgeo: data case '" + _f.Key + "': structure '" + s.Name + "' has no builder '" + s.Builder + "' (organ, tube or sheet)."); break;
                        }
                    }
                    catch (Exception e) { Debug.LogError("Surgeo: data case '" + _f.Key + "': '" + s.Name + "' not made: " + e); }
                }
                if (WorldClean) FinishClean();
            }

            /// <summary>
            /// Clean mode: the world's main tissue as the old path chose its main organ, the target when it is an organ,
            /// else the first organ made.
            /// </summary>
            void FinishClean()
            {
                if (_world.Count > 0 && !_world.Values.Any(t => t != null && t.Main))
                {
                    WorldTissue first = _f.Structures.Where(st => st.Builder == "organ" && _world.ContainsKey(st.Name)).Select(st => _world[st.Name]).FirstOrDefault();
                    if (first != null) { first.Main = true; Debug.Log("Surgeo: data case: clean mode: the target '" + _f.Target + "' is not an organ; '" + first.TissueName + "' is the world's main tissue."); }
                }
                Debug.Log("Surgeo: data case '" + _f.Key + "': clean mode (option C): " + _world.Count + " world tissues (" + string.Join(", ", _world.Values.Where(t => t != null).Select(t => t.TissueName + (t.Main ? " main" : "") + (t.Fine ? " fine" : "") + (t.Pinned.Length > 0 ? ", " + t.Pinned.Length + " pins of " + (t.PinRadius * 1000f).ToString("0.0") + " mm" : ""))) + "); no old soft body.");
            }

            /// <summary>An organ: the part as a solid soft body, held softly to its rest shape.</summary>
            void BuildOrgan(LapContext x, DataStructureSpec s)
            {
                if (WorldClean) { BuildOrganClean(x, s); return; }
                BodyPartEntry e = s.Parts.Length > 0 ? x.Catalog.Find(s.Parts[0]) : null;
                if (e?.Mesh == null) { Debug.LogError("Surgeo: data case: organ '" + s.Name + "' has no part " + string.Join(",", s.Parts) + "."); return; }
                BuildSettings settings = BuildSettings.ForQuality(QualityPreset.QuestHigh);
                settings.Resolution = ResolutionPreset.Custom;
                settings.TargetSurfaceTriangles = 3000;
                settings.MaxParticles = 8000;
                settings.VoxelResolution = 18;
                string look = string.IsNullOrEmpty(s.Look) ? e.Look : s.Look;
                SoftBodyObject b = CreateBody(e.Mesh, Pretty(s.Name) + " " + e.Id, "GenericSoft", SimulationMode.Volume, settings, x.Group(look), x.Catalog.MaterialFor(look), false, out BuildReport r);
                b.gameObject.AddComponent<SoftBodyRestSupport>().Compliance = s.Compliance;
                LogReport(s.Name, r);
                x.SoftBodies.Add(b);
                MeshData rest = CoreConvert.ToMeshData(e.Mesh, e.Id);
                x.SoftRest.Add(rest);
                if (s.Name == _f.Target || x.MainOrgan == null) x.MainOrgan = b;
                _body[s.Name] = b;
                _rest[s.Name] = rest;
                _centre[s.Name] = e.Mesh.bounds.center;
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
                BodyPartEntry e = s.Parts.Length > 0 ? x.Catalog.Find(s.Parts[0]) : null;
                if (e?.Mesh == null) { Debug.LogError("Surgeo: data case: organ '" + s.Name + "' has no part " + string.Join(",", s.Parts) + "."); return; }
                string look = string.IsNullOrEmpty(s.Look) ? e.Look : s.Look;
                MeshData rest = CoreConvert.ToMeshData(e.Mesh, e.Id);
                MeshData surface = SplitLongEdges(rest, WorldEdge, out int passes);
                Material mat = x.Catalog.MaterialFor(look) ?? TissueMaterialLibrary.ForTissue(look);
                var mats = new Material[Math.Max(1, surface.SubMeshCount)];
                for (int i = 0; i < mats.Length; i++) mats[i] = mat;
                WorldTissue t = MakeTissue(Pretty(s.Name) + " " + e.Id, s.Name, surface, Pretty(s.Name) + "_" + e.Id, x.Group(look), mats, false);
                t.Main = s.Name == _f.Target;
                x.SoftRest.Add(rest);
                _world[s.Name] = t;
                _rest[s.Name] = rest;
                _centre[s.Name] = e.Mesh.bounds.center;
                Debug.Log("Surgeo: data case: clean organ '" + s.Name + "' from " + e.Name + (t.Main ? " (the world's main tissue)" : "") + ": catalog mesh " + MeshNote(rest) + "; split " + passes + " times: " + MeshNote(surface) + ".");
            }

            /// <summary>
            /// A tube: the part's centre line (from the end away from EndAt), the share From..To of it, swept as a hollow wall;
            /// its open start held (it goes on into the vessel it leaves), its closed end following EndAt's soft body.
            /// </summary>
            void BuildTube(LapContext x, DataStructureSpec s)
            {
                if (WorldClean) { BuildTubeClean(x, s); return; }
                if (!TubeLine(x, s, out BodyPartEntry e, out List<Vec3> pts, out List<float> rad, out float lineLength)) return;
                MeshData wall = HollowOrganMesh.Sweep(pts, rad, 0.0009f, true, Pretty(s.Name) + "Wall");
                string look = string.IsNullOrEmpty(s.Look) ? e.Look : s.Look;
                var spec = new LayeredTissueSpec { Shell = true, PinRim = true, PinBottom = false, RefineEdgeLength = 0.0009f, RefineRadius = 0.0009f, ContinueRadius = 0.0012f, MinCutAdvance = 0.0005f };
                spec.Layers.Add(new TissueLayerSpec("Wall", Math.Max(0.0002f, s.WallMm * 1e-3f * 0.6f), 1, "Muscle", look));
                spec.Layers.Add(new TissueLayerSpec("Intima", Math.Max(0.0002f, s.WallMm * 1e-3f * 0.4f), 1, "GenericSoft", "Mucosa"));
                Material outer = x.Catalog.MaterialFor(look) ?? TissueMaterialLibrary.ForTissue(look);
                var mats = new[] { outer, TissueMaterialLibrary.ForTissue("Muscle"), TissueMaterialLibrary.ForTissue("Mucosa"), TissueMaterialLibrary.ForTissue("Mucosa") };
                ResetBloodLook(mats);
                LayeredTissueBody tube = CreateLayered(Pretty(s.Name) + " (vessel wall)", SaveMesh(wall, Pretty(s.Name) + "Wall_Mesh"), spec, x.Group(look), mats, true);
                tube.gameObject.AddComponent<SoftBodyRestSupport>().Compliance = s.Compliance;
                if (_body.TryGetValue(s.EndAt ?? "", out SoftBodyObject follow) && follow != null)
                {
                    var anchors = tube.gameObject.AddComponent<SheetAnchors>();
                    anchors.Sheet = tube.GetComponent<SoftBodyObject>();
                    anchors.Follow = follow;
                    anchors.Space = x.Root;
                    anchors.Radius = 0.0025f;
                    anchors.Turn = true;
                    Vector3 last = CoreConvert.ToVector3(pts[pts.Count - 1]);
                    anchors.Linked = new[] { last, Vector3.Lerp(last, CoreConvert.ToVector3(pts[pts.Count - 2]), 0.6f) };
                }
                x.LayeredBodies.Add(tube);
                x.SoftRest.Add(wall);
                x.SoftDeepRest.Add(wall);
                _body[s.Name] = tube.GetComponent<SoftBodyObject>();
                _rest[s.Name] = wall;
                _centre[s.Name] = CoreConvert.ToVector3(pts[pts.Count / 2]);
                Debug.Log("Surgeo: data case: tube '" + s.Name + "' from " + e.Name + ": " + pts.Count + " points, " + (lineLength * (s.To - s.From) * 1000f).ToString("0") + " mm, radius " + (rad.Average() * 1000f).ToString("0.0") + " mm, " + wall.VertexCount + " vertices" + (follow != null ? ", its end following " + s.EndAt : "") + ".");
            }

            /// <summary>
            /// A tube's line (both paths): the part's centre line from the end away from EndAt, the share From..To of it by
            /// arc length, with its radius at each point (RadiusMm, or the part's own); lineLength is the whole line's.
            /// </summary>
            /// <summary>A landmark of a tube's Path (catalog frame); its part's entry when it names one.</summary>
            Vector3? Landmark(LapContext x, string spec, out BodyPartEntry part)
            {
                part = null;
                if (string.IsNullOrEmpty(spec)) return null;
                int at = spec.IndexOf('@');
                string id = at > 0 ? spec.Substring(0, at) : spec, how = at > 0 ? spec.Substring(at + 1) : "";
                part = x.Catalog.Find(id);
                if (part?.Mesh == null) { part = null; return _centre.TryGetValue(id, out Vector3 c) ? c : (Vector3?)null; }
                Vector3[] v = part.Mesh.vertices;
                if (how == "" || v.Length == 0) return part.Mesh.bounds.center;
                Vector3 best = v[0];
                if (how == "top" || how == "bottom")
                {
                    foreach (Vector3 q in v) if (how == "top" ? q.y > best.y : q.y < best.y) best = q;
                    return best;
                }
                if (how.StartsWith("nearest:"))
                {
                    Vector3 to = CentreOf(x, how.Substring(8));
                    float bd = float.MaxValue;
                    foreach (Vector3 q in v) { float d = (q - to).sqrMagnitude; if (d < bd) { bd = d; best = q; } }
                    return best;
                }
                Debug.LogWarning("Surgeo: data case: landmark '" + spec + "': '" + how + "' is not top, bottom or nearest:REF; its part's centre.");
                return part.Mesh.bounds.center;
            }

            bool TubeLine(LapContext x, DataStructureSpec s, out BodyPartEntry e, out List<Vec3> pts, out List<float> rad, out float lineLength)
            {
                pts = null; rad = null; lineLength = 0f;
                if (s.Path != null && s.Path.Length >= 2)
                {
                    // through its landmarks, 1 mm apart
                    e = null;
                    var marks = new List<Vector3>();
                    foreach (string mark in s.Path)
                    {
                        Vector3? p = Landmark(x, mark, out BodyPartEntry pe);
                        if (!p.HasValue) { Debug.LogError("Surgeo: data case: tube '" + s.Name + "': landmark '" + mark + "' not found."); return false; }
                        if (e == null) e = pe;
                        marks.Add(p.Value);
                    }
                    pts = new List<Vec3>(); rad = new List<float>();
                    float r = (s.RadiusMm > 0f ? s.RadiusMm : 1f) * 1e-3f;
                    for (int k = 0; k + 1 < marks.Count; k++)
                    {
                        float len = Vector3.Distance(marks[k], marks[k + 1]);
                        int n = Math.Max(1, Mathf.CeilToInt(len / 0.001f));
                        for (int i = 0; i < n; i++) { pts.Add(CoreConvert.ToVec3(Vector3.Lerp(marks[k], marks[k + 1], (float)i / n))); rad.Add(r); }
                        lineLength += len;
                    }
                    pts.Add(CoreConvert.ToVec3(marks[marks.Count - 1])); rad.Add(r);
                    if (e == null) e = new BodyPartEntry { Id = s.Name, Name = s.Name, Look = string.IsNullOrEmpty(s.Look) ? "Artery" : s.Look };
                    return pts.Count >= 3;
                }
                e = s.Parts.Length > 0 ? x.Catalog.Find(s.Parts[0]) : null;
                if (e?.Mesh == null) { Debug.LogError("Surgeo: data case: tube '" + s.Name + "' has no part " + string.Join(",", s.Parts) + "."); return false; }
                MeshData m = CoreConvert.ToMeshData(e.Mesh, e.Id);
                Vector3 endAt = CentreOf(x, s.EndAt);
                // The line starts at the vertex farthest from where it ends.
                Vec3 start = m.Positions[0];
                float far = -1f;
                foreach (Vec3 p in m.Positions) { float d = (CoreConvert.ToVector3(p) - endAt).sqrMagnitude; if (d > far) { far = d; start = p; } }
                HollowOrganMesh.Centreline(m, start, 32, 3, out Vec3[] line, out float[] radii);
                // The part From..To of it, by arc length.
                var arc = new float[line.Length];
                for (int i = 1; i < line.Length; i++) arc[i] = arc[i - 1] + (line[i] - line[i - 1]).Length;
                float total = Math.Max(1e-6f, arc[line.Length - 1]);
                pts = new List<Vec3>();
                rad = new List<float>();
                for (int i = 0; i < line.Length; i++)
                {
                    float sh = arc[i] / total;
                    if (sh < s.From - 1e-4f || sh > s.To + 1e-4f) continue;
                    pts.Add(line[i]);
                    rad.Add(s.RadiusMm > 0f ? s.RadiusMm * 1e-3f : Math.Max(0.0012f, radii[i]));
                }
                if (pts.Count < 3) { Debug.LogError("Surgeo: data case: tube '" + s.Name + "': " + pts.Count + " points of its line in " + s.From + ".." + s.To + "."); return false; }
                lineLength = arc[line.Length - 1];
                return true;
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
                if (!string.IsNullOrEmpty(s.EndAt) && _world.ContainsKey(s.EndAt) && _rest.TryGetValue(s.EndAt, out MeshData organ))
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
                WorldTissue t = MakeTissue(Pretty(s.Name) + " (vessel)", s.Name, rod, Pretty(s.Name) + "_Rod", x.Group(look), mats, true);
                Matrix4x4 l2w = t.transform.localToWorldMatrix;
                t.Pinned = root.Select(p => l2w.MultiplyPoint3x4(p)).ToArray();
                t.PinRadius = rad[0] + 0.001f;
                x.SoftRest.Add(rod);
                x.SoftDeepRest.Add(rod);
                _world[s.Name] = t;
                _rest[s.Name] = rod;
                _centre[s.Name] = centre;
                Debug.Log("Surgeo: data case: clean tube '" + s.Name + "' from " + e.Name + ": " + pts.Count + " points, " + (lineLength * (s.To - s.From) * 1000f).ToString("0") + " mm, radius " + (rad.Average() * 1000f).ToString("0.0") + " mm" + into + "; rod " + MeshNote(rod) + "; its root pinned at " + t.Pinned.Length + " points within " + (t.PinRadius * 1000f).ToString("0.0") + " mm.");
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
            /// A sheet (a fold of peritoneum, a ligament) between the structure Of and the part Parts[0]: along the band of Of
            /// that lies nearest the part, from Of's surface to the part's, bulging into the cavity where the two lie closer
            /// than WidthMm; its edge on the part held, its edge on Of following it.
            /// </summary>
            void BuildSheet(LapContext x, DataStructureSpec s)
            {
                if (WorldClean) { BuildSheetClean(x, s); return; }
                if (!SheetStations(x, s, out BodyPartEntry far, out Vector3[] nearPts, out Vector3[] farPts, out float least, out float run)) return;
                int along = nearPts.Length - 1, across = 6;
                Vector3 cavity = Vector3.back;      // anterior (catalog frame: z posterior)
                var pos = new List<Vec3>();
                var pinned = new List<Vector3>();
                var linked = new List<Vector3>();
                float width = s.WidthMm * 1e-3f;
                for (int j = 0; j <= across; j++)
                    for (int k = 0; k <= along; k++)
                    {
                        float u = (float)j / across;
                        float span = Vector3.Distance(nearPts[k], farPts[k]);
                        float bulge = Mathf.Max(0f, (width - span) * 0.5f) + 0.002f;
                        Vector3 p = Vector3.Lerp(nearPts[k], farPts[k], u) + cavity * (bulge * Mathf.Sin(u * Mathf.PI));
                        pos.Add(CoreConvert.ToVec3(p));
                        if (j == across) pinned.Add(p);
                        else if (j == 0) linked.Add(p);
                    }
                var tris = new List<int>();
                int W = along + 1;
                for (int j = 0; j < across; j++)
                    for (int k = 0; k < along; k++)
                    {
                        int i0 = j * W + k, i1 = i0 + 1, i2 = i0 + W, i3 = i2 + 1;
                        tris.Add(i0); tris.Add(i2); tris.Add(i1);
                        tris.Add(i1); tris.Add(i2); tris.Add(i3);
                    }
                MeshData sheet = MeshData.FromLists(pos, tris, Pretty(s.Name));
                string look = string.IsNullOrEmpty(s.Look) ? "Fat" : s.Look;
                var spec = new LayeredTissueSpec { Shell = false, PinRim = false, PinBottom = false, AllowThroughCut = true, RefineEdgeLength = 0.0015f, RefineRadius = 0.0015f, ContinueRadius = 0.002f, MinCutAdvance = 0.0008f };
                spec.Layers.Add(new TissueLayerSpec("Serosa", 0.0005f, 1, "Tendon", "Mucosa"));
                spec.Layers.Add(new TissueLayerSpec("Fat", 0.002f, 1, "Fat", look));
                Material fat = x.Catalog.MaterialFor(look) ?? TissueMaterialLibrary.ForTissue(look);
                var mats = new[] { fat, TissueMaterialLibrary.ForTissue("Mucosa"), fat, fat };
                ResetBloodLook(mats);
                LayeredTissueBody body = CreateLayered(Pretty(s.Name) + " (fold)", SaveMesh(sheet, Pretty(s.Name) + "_Mesh"), spec, x.Group(look), mats, true);
                var anchors = body.gameObject.AddComponent<SheetAnchors>();
                anchors.Sheet = body.GetComponent<SoftBodyObject>();
                anchors.Follow = _body.TryGetValue(s.Of, out SoftBodyObject of) ? of : null;
                anchors.Space = x.Root;
                anchors.Pinned = pinned.ToArray();
                anchors.Linked = linked.ToArray();
                x.SoftRest.Add(sheet);
                x.LayeredBodies.Add(body);
                _body[s.Name] = body.GetComponent<SoftBodyObject>();
                _rest[s.Name] = sheet;
                _centre[s.Name] = Vector3.Lerp(nearPts[along / 2], farPts[along / 2], 0.5f);
                Debug.Log("Surgeo: data case: sheet '" + s.Name + "' between " + s.Of + " and " + far.Name + ": " + (run * 1000f).ToString("0") + " mm along, gaps " + (least * 1000f).ToString("0.0") + " mm and up, " + sheet.VertexCount + " vertices (" + pinned.Count + " held on " + far.Name + ", " + linked.Count + " on " + s.Of + ").");
            }

            /// <summary>
            /// A sheet's stations (both paths): the band of Of's rest vertices that lie within BandMm of the least gap to the
            /// part, run along its main axis in steps of about 3 mm (4 to 48); at each the band's vertex nearest the part
            /// (nearPts, on Of) and the part's vertex nearest that (farPts). run: the band's length along the axis (m).
            /// </summary>
            bool SheetStations(LapContext x, DataStructureSpec s, out BodyPartEntry far, out Vector3[] nearPts, out Vector3[] farPts, out float leastGap, out float run)
            {
                nearPts = farPts = null; leastGap = run = 0f;
                far = s.Parts.Length > 0 ? x.Catalog.Find(s.Parts[0]) : null;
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
                // its run: the band's main axis
                Vector3 mean = Vector3.zero;
                foreach (int i in band) mean += a[i];
                mean /= band.Count;
                Vector3 axis = MainAxis(band.Select(i => a[i] - mean).ToList());
                float t0 = band.Min(i => Vector3.Dot(a[i] - mean, axis)), t1 = band.Max(i => Vector3.Dot(a[i] - mean, axis));
                int along = Mathf.Clamp(Mathf.RoundToInt((t1 - t0) / 0.003f), 4, 48);
                float step = (t1 - t0) / along;
                nearPts = new Vector3[along + 1];
                farPts = new Vector3[along + 1];
                for (int k = 0; k <= along; k++)
                {
                    float tk = t0 + step * k;
                    int pick = -1;
                    foreach (int i in band)
                    {
                        if (Mathf.Abs(Vector3.Dot(a[i] - mean, axis) - tk) > step) continue;
                        if (pick < 0 || gap[i] < gap[pick]) pick = i;
                    }
                    if (pick < 0) pick = band.OrderBy(i => Mathf.Abs(Vector3.Dot(a[i] - mean, axis) - tk)).First();
                    nearPts[k] = a[pick];
                    farPts[k] = b[other[pick]];
                }
                leastGap = least;
                run = t1 - t0;
                return true;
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
                if (!SheetStations(x, s, out BodyPartEntry far, out Vector3[] nearPts, out Vector3[] farPts, out float least, out float run)) return;
                int along = nearPts.Length - 1;
                Vector3 cavity = Vector3.back;      // anterior (catalog frame: z posterior)
                float width = s.WidthMm * 1e-3f;
                Vector3 Near(float kf) { int k = Mathf.Min(along - 1, (int)kf); return Vector3.Lerp(nearPts[k], nearPts[k + 1], kf - k); }
                Vector3 Far(float kf) { int k = Mathf.Min(along - 1, (int)kf); return Vector3.Lerp(farPts[k], farPts[k + 1], kf - k); }
                // the old path's surface at kf stations along (0 .. along) and u across (0 on Of, 1 on the part): at whole
                // stations the old grid's points themselves
                Vector3 At(float kf, float u)
                {
                    Vector3 n0 = Near(kf), f0 = Far(kf);
                    float bulge = Mathf.Max(0f, (width - Vector3.Distance(n0, f0)) * 0.5f) + 0.002f;
                    return Vector3.Lerp(n0, f0, u) + cavity * (bulge * Mathf.Sin(u * Mathf.PI));
                }
                // along: each station's step cut so no row's step is over the spacing
                var ks = new List<float>();
                for (int k = 0; k < along; k++)
                {
                    float most = 0f;
                    for (int j = 0; j <= 12; j++) most = Mathf.Max(most, Vector3.Distance(At(k, j / 12f), At(k + 1, j / 12f)));
                    int n = Mathf.Max(1, Mathf.CeilToInt(most / WorldSpacing));
                    for (int q = 0; q < n; q++) ks.Add(k + (float)q / n);
                }
                ks.Add(along);
                // across: rows even in u, as many as its steepest stretch needs
                float steep = 0f;
                foreach (float kf in ks)
                    for (int j = 0; j < 48; j++) steep = Mathf.Max(steep, Vector3.Distance(At(kf, j / 48f), At(kf, (j + 1) / 48f)) * 48f);
                int across = Mathf.Max(6, Mathf.CeilToInt(steep / WorldSpacing));
                int rows = across + 1, cols = ks.Count;
                var grid = new Vec3[rows * cols];
                for (int r = 0; r < rows; r++)
                    for (int c = 0; c < cols; c++) grid[r * cols + c] = CoreConvert.ToVec3(At(ks[c], (float)r / across));
                float thick = Mathf.Max(0.0015f, 0.0005f + 0.002f);
                MeshData slab = Slab(grid, rows, cols, thick, WorldSpacing, Pretty(s.Name) + "Slab");
                string look = string.IsNullOrEmpty(s.Look) ? "Fat" : s.Look;
                Material fat = x.Catalog.MaterialFor(look) ?? TissueMaterialLibrary.ForTissue(look);
                var mats = new[] { fat };
                ResetBloodLook(mats);
                WorldTissue t = MakeTissue(Pretty(s.Name) + " (fold)", s.Name, slab, Pretty(s.Name) + "_Slab", x.Group(look), mats, true);
                Matrix4x4 l2w = t.transform.localToWorldMatrix;
                t.Pinned = ks.Select(kf => l2w.MultiplyPoint3x4(Far(kf))).ToArray();
                t.PinRadius = 0.002f;
                x.SoftRest.Add(slab);
                _world[s.Name] = t;
                _rest[s.Name] = slab;
                _centre[s.Name] = Vector3.Lerp(nearPts[along / 2], farPts[along / 2], 0.5f);
                Debug.Log("Surgeo: data case: clean sheet '" + s.Name + "' between " + s.Of + " and " + far.Name + ": " + (run * 1000f).ToString("0") + " mm along, gaps " + (least * 1000f).ToString("0.0") + " mm and up; a grid of " + cols + " along by " + rows + " across" + (_world.ContainsKey(s.Of) ? "" : " (" + s.Of + " is not a world tissue)") + ", " + (thick * 1000f).ToString("0.0") + " mm thick: slab " + MeshNote(slab) + "; its far edge pinned at " + t.Pinned.Length + " points within " + (t.PinRadius * 1000f).ToString("0.0") + " mm.");
            }

            static Vector3 MainAxis(List<Vector3> d)
            {
                double xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
                foreach (Vector3 v in d) { xx += v.x * v.x; xy += v.x * v.y; xz += v.x * v.z; yy += v.y * v.y; yz += v.y * v.z; zz += v.z * v.z; }
                Vector3 a = new Vector3(0.577f, 0.577f, 0.577f);
                for (int it = 0; it < 60; it++)
                {
                    a = new Vector3((float)(xx * a.x + xy * a.y + xz * a.z), (float)(xy * a.x + yy * a.y + yz * a.z), (float)(xz * a.x + yz * a.y + zz * a.z));
                    if (a.sqrMagnitude < 1e-30f) return Vector3.right;
                    a.Normalize();
                }
                return a;
            }

            /// <summary>A structure's name for scene objects: gastrosplenic_ligament as "Gastrosplenic ligament".</summary>
            static string Pretty(string name)
            {
                string s = (name ?? "").Replace('_', ' ').Trim();
                return s.Length > 0 ? char.ToUpperInvariant(s[0]) + s.Substring(1) : s;
            }

            // ---- clean mode's meshes (option C)

            /// <summary>
            /// A tissue of the world: a new object under the parent with an identity local transform (its mesh in the
            /// catalog frame, as the old bodies' were, so its vertices land where theirs did), its mesh saved as a readable
            /// asset in the case's World folder, a renderer with the materials (the world draws the tissue with its splats in
            /// them and turns the renderer off).
            /// </summary>
            static WorldTissue MakeTissue(string objectName, string tissueName, MeshData mesh, string assetName, Transform parent, Material[] mats, bool fine)
            {
                var go = new GameObject(objectName);
                go.transform.SetParent(parent, false);
                go.AddComponent<MeshFilter>().sharedMesh = SceneRigBuilder.SaveMesh(mesh, Folder + "/World", assetName);
                go.AddComponent<MeshRenderer>().sharedMaterials = mats;
                var t = go.AddComponent<WorldTissue>();
                t.TissueName = tissueName;
                t.Fine = fine;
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

            public override IEnumerable<Vector3> CavitySeeds(LapContext x) => new[] { TargetCentre(x) + new Vector3(0f, -0.01f, -0.04f), new Vector3(0f, 0.85f, -0.12f) };

            public override LapPortSpec[] WorkingPorts(LapContext x)
            {
                // -surgeo-data-auto-ports (scene build): the sites chosen against the anatomy once the lining is made (the
                // ports are read for the trocars after it); before it (the corridors' early look) the case's own sites.
                if (Array.IndexOf(Environment.GetCommandLineArgs(), "-surgeo-data-auto-ports") >= 0 && x.Lining != null)
                {
                    _auto ??= AutoPorts(x);
                    if (_auto != null) return _auto;
                }
                return _f.Ports.Select(p =>
                    new LapPortSpec(p.Name, p.Skin != null && p.Skin.Length > 0 ? p.Skin[0] : 0f, p.Skin != null && p.Skin.Length > 1 ? p.Skin[1] : 0.9f, p.DiameterMm * 1e-3f) { Incision = p.DiameterMm * 1e-3f + 0.002f }).ToArray();
            }

            LapPortSpec[] _auto;

            /// <summary>
            /// The working ports' sites chosen against the anatomy as it lies for the work (the organs that are not soft in
            /// their tilted shape): over the domed lining's front (its most anterior point in each 1 cm column, within 17 cm
            /// of the target across and 6 cm or more from the umbilicus), each site costs the millimetres of the lines to the
            /// case's structures that run in those organs (from 2 cm in, past the wall, to 12 mm short of the structure's
            /// centre), twice the degrees by which a line comes in more than 50 degrees off the wall's inward normal, and
            /// the millimetres a line is longer than 220 or shorter than 80. The case's ports, largest first, take the
            /// cheapest sites 6 cm or more apart; the second on the other side of the scope's line to the target from the
            /// first (the instruments come in from both sides of the picture) unless that side costs 200 more. The
            /// splenectomy's first ports, the cholecystectomy's mirrored, had 112 to 214 mm of stomach on the epigastric
            /// port's lines and the lateral ports' shafts along the wall (w9spl); scored offline the same way, sites below the
            /// costal margin and nearer the midline were clear.
            /// </summary>
            LapPortSpec[] AutoPorts(LapContext x)
            {
                if (x.StaticParts == null || x.Root == null || _f.Ports.Length == 0) return null;
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                Vector3 target = TargetCentre(x), umb = x.Umbilicus;
                var goals = new List<(string name, Vector3 at, float weight)>();
                foreach (DataStructureSpec st in _f.Structures) goals.Add((st.Name, CentreOf(x, st.Name), st.Name == _f.Target ? 2f : 1f));
                if (goals.Count == 0) goals.Add((_f.Target, target, 1f));
                Mesh Final(MeshFilter f)
                {
                    foreach (MeshBlend b in new[] { x.Insufflation, x.Tilt }.Concat(x.Moves.Values))
                        if (b != null) foreach (MeshBlend.Entry e in b.Entries) if (e.Filter == f) return e.To;
                    return f.sharedMesh;
                }
                Vector3 W(Transform tr, Vector3 v) => x.Root.InverseTransformPoint(tr.TransformPoint(v));
                // the organs that may lie on the lines (bounds over the work's region), as built or slid by the tilt
                Vector3 lo = Vector3.Min(target, umb) - new Vector3(0.2f, 0.12f, 0.15f), hi = Vector3.Max(target, umb) + new Vector3(0.2f, 0.12f, 0.1f);
                var tests = new List<(MeshInsideTest t, string name)>();
                foreach (var (part, go) in x.StaticParts)
                {
                    if (part == null || go == null || !LapIsOrgan(part)) continue;
                    Renderer r = go.GetComponent<Renderer>();
                    MeshFilter f = go.GetComponent<MeshFilter>();
                    if (r == null || !r.enabled || f == null) continue;
                    Mesh m = Final(f);
                    if (m == null) continue;
                    Vector3[] mv = m.vertices;
                    var v = new Vec3[mv.Length];
                    Vector3 bl = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), bh = -bl;
                    for (int i = 0; i < mv.Length; i++) { Vector3 w = W(f.transform, mv[i]); v[i] = CoreConvert.ToVec3(w); bl = Vector3.Min(bl, w); bh = Vector3.Max(bh, w); }
                    if (bh.x < lo.x || bh.y < lo.y || bh.z < lo.z || bl.x > hi.x || bl.y > hi.y || bl.z > hi.z) continue;
                    var test = new MeshInsideTest { Cell = 0.01f };
                    int[] tri = m.triangles;
                    test.Build(v, v.Length, tri, tri.Length);
                    tests.Add((test, part.Name));
                }
                // the sites: the domed lining's front
                MeshFilter lf = x.Lining.GetComponent<MeshFilter>();
                Mesh lm = lf != null ? Final(lf) : null;
                if (lm == null) return null;
                var cols = new Dictionary<(int, int), Vector3>();
                foreach (Vector3 v0 in lm.vertices)
                {
                    Vector3 v = W(lf.transform, v0);
                    if (v.y < 0.84f || v.y > 1.12f || Mathf.Abs(v.x - target.x) > 0.17f) continue;
                    var k = (Mathf.FloorToInt(v.x / 0.01f), Mathf.FloorToInt(v.y / 0.01f));
                    if (!cols.TryGetValue(k, out Vector3 o) || v.z < o.z) cols[k] = v;
                }
                Vector3 Inward((int, int) k)
                {
                    float F((int, int) kk, float fallback) => cols.TryGetValue(kk, out Vector3 q) ? q.z : fallback;
                    float z0 = cols[k].z;
                    float dzdx = (F((k.Item1 + 1, k.Item2), z0) - F((k.Item1 - 1, k.Item2), z0)) / 0.02f;
                    float dzdy = (F((k.Item1, k.Item2 + 1), z0) - F((k.Item1, k.Item2 - 1), z0)) / 0.02f;
                    return new Vector3(-dzdx, -dzdy, 1f).normalized;
                }
                float InOrgans(Vector3 a, Vector3 b)
                {
                    Vector3 d = b - a; float len = d.magnitude; if (len < 1e-4f) return 0f;
                    Vector3 u = d / len; float inside = 0f;
                    for (float t = 0.02f; t <= len - 0.012f; t += 0.003f)
                    {
                        Vec3 p = CoreConvert.ToVec3(a + u * t);
                        foreach (var (test, _) in tests)
                            if (p.x >= test.Min.x && p.y >= test.Min.y && p.z >= test.Min.z && p.x <= test.Max.x && p.y <= test.Max.y && p.z <= test.Max.z && test.Inside(p)) { inside += 0.003f; break; }
                    }
                    return inside;
                }
                var scored = new List<(float cost, Vector3 at, string why)>();
                foreach (var kv in cols)
                {
                    Vector3 c = kv.Value;
                    if (Vector2.Distance(new Vector2(c.x, c.y), new Vector2(umb.x, umb.y)) < 0.06f) continue;
                    Vector3 n = Inward(kv.Key);
                    float cost = 0f; var why = new System.Text.StringBuilder();
                    foreach (var (name, at, wgt) in goals)
                    {
                        Vector3 d = at - c; float len = d.magnitude;
                        float entry = Vector3.Angle(d, n), blocked = InOrgans(c, at) * 1000f, lmm = len * 1000f;
                        cost += wgt * (blocked + 2f * Mathf.Max(0f, entry - 50f) + Mathf.Max(0f, lmm - 220f) + Mathf.Max(0f, 80f - lmm));
                        why.Append(name + " " + blocked.ToString("0") + " mm in organs, " + entry.ToString("0") + " deg, " + lmm.ToString("0") + " mm; ");
                    }
                    scored.Add((cost, c, why.ToString()));
                }
                if (scored.Count == 0) return null;
                scored.Sort((a, b) => a.cost.CompareTo(b.cost));
                // which side of the scope's line to the target a site lies on (seen from the front)
                Vector3 view = target - umb;
                float Side(Vector3 c) => Mathf.Sign(Vector3.Dot(Vector3.Cross(view, Vector3.back), c - umb));
                var order = _f.Ports.Select((p, i) => (p, i)).OrderByDescending(pi => pi.p.DiameterMm).ToList();
                var chosen = new List<(DataPortSpec p, Vector3 at, float cost, string why)>();
                foreach (var (p, _) in order)
                {
                    var free = scored.Where(sc => !chosen.Any(ch => Vector2.Distance(new Vector2(ch.at.x, ch.at.y), new Vector2(sc.at.x, sc.at.y)) < 0.06f)).ToList();
                    if (free.Count == 0) return null;
                    var pick = free[0];
                    if (chosen.Count == 1)
                    {
                        int k = free.FindIndex(sc => Side(sc.at) != Side(chosen[0].at));
                        if (k >= 0 && free[k].cost <= free[0].cost + 200f) pick = free[k];
                    }
                    chosen.Add((p, pick.at, pick.cost, pick.why));
                }
                var specs = new LapPortSpec[_f.Ports.Length];
                for (int i = 0; i < _f.Ports.Length; i++)
                {
                    var ch = chosen.First(c => ReferenceEquals(c.p, _f.Ports[i]));
                    specs[i] = new LapPortSpec(ch.p.Name, ch.at.x, ch.at.y, ch.p.DiameterMm * 1e-3f) { Incision = ch.p.DiameterMm * 1e-3f + 0.002f };
                    Debug.Log("Surgeo: data case: port '" + ch.p.Name + "' put at (" + ch.at.x.ToString("0.000") + ", " + ch.at.y.ToString("0.000") + ") on the skin (was (" +
                              (ch.p.Skin != null && ch.p.Skin.Length > 1 ? ch.p.Skin[0].ToString("0.000") + ", " + ch.p.Skin[1].ToString("0.000") : "none") + ")), cost " + ch.cost.ToString("0") + ": " + ch.why);
                }
                Debug.Log("Surgeo: data case: " + specs.Length + " ports chosen over " + scored.Count + " sites against " + tests.Count + " organs in " + ((System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("0") + " ms.");
                return specs;
            }

            public override Vector3 PortAim(LapContext x) => TargetCentre(x);

            public override LapDirector.ScopeShot[] Shots(LapContext x)
            {
                var list = new List<LapDirector.ScopeShot> { new LapDirector.ScopeShot { Name = Pretty(_f.Target), Target = TargetCentre(x) + new Vector3(0f, 0f, -0.01f), Distance = 0.09f } };
                foreach (DataShotSpec s in _f.Shots) list.Add(new LapDirector.ScopeShot { Name = s.Name, Target = CentreOf(x, s.At) + Mm(s.OffsetMm), Distance = s.DistanceMm * 1e-3f });
                return list.ToArray();
            }

            public override Vector3[] Survey(LapContext x) => new[] { TargetCentre(x) + new Vector3(0f, 0f, -0.02f), new Vector3(0f, 0.82f, -0.10f), new Vector3(0f, 1.06f, -0.14f) };

            public override LapSurgeonBase BuildSurgeon(LapContext x, LapSet set, out LapProcedure procedure)
            {
                procedure = null;
                Transform clip = null, pouch = null;
                var counts = new Dictionary<string, int>();
                string Named(string kind, string what) { counts[kind] = counts.TryGetValue(kind, out int c) ? c + 1 : 1; return what + " " + counts[kind]; }
                foreach (string kind in _f.Tools)
                {
                    switch (kind)
                    {
                        case "grasper": set.Lay(LapInstrumentFactory.Grasper(Named(kind, "Atraumatic grasper"))); break;
                        case "maryland": set.Lay(LapInstrumentFactory.Maryland(Named(kind, "Maryland dissector"))); break;
                        case "hook": set.Lay(LapInstrumentFactory.Hook(Named(kind, "L hook electrode"))); break;
                        case "sealer": set.Lay(LapInstrumentFactory.Sealer(Named(kind, "Vessel sealer 5 mm"))); break;
                        case "scissors": set.Lay(LapInstrumentFactory.Scissors(Named(kind, "Laparoscopic scissors"))); break;
                        case "clip_applier":
                        {
                            LapInstrument applier = set.Lay(LapInstrumentFactory.ClipApplier(Named(kind, "Clip applier 10 mm"), out Transform c, out _, out _));
                            if (clip == null) clip = c;
                            break;
                        }
                        case "loop_applier": set.Lay(LapInstrumentFactory.LoopApplier(Named(kind, "Endoloop"), out _)); break;
                        case "bag":
                        {
                            set.Lay(LapInstrumentFactory.BagIntroducer(Named(kind, "Retrieval bag"), out Transform p));
                            if (pouch == null) { pouch = p; p.gameObject.SetActive(false); }
                            break;
                        }
                        case "suction": set.Lay(LapInstrumentFactory.Suction(Named(kind, "Suction irrigation"))); break;
                        default: Debug.LogError("Surgeo: data case '" + _f.Key + "': no instrument of kind '" + kind + "'."); break;
                    }
                }
                var go = new GameObject("Laparoscopic Surgeon (" + _f.Key + ")");
                var surgeon = go.AddComponent<LapDataSurgeon>();
                surgeon.CaseTitle = _f.Title;
                string anatomy = Path.Combine(_folder, "anatomy.json"), proc = Path.Combine(_folder, "procedure.json");
                surgeon.AnatomyJson = File.Exists(anatomy) ? File.ReadAllText(anatomy) : "";
                surgeon.ProcedureJson = File.Exists(proc) ? File.ReadAllText(proc) : "";
                surgeon.Clip = clip;
                surgeon.BagPouch = pouch;
                if (surgeon.AnatomyJson.Length == 0 || surgeon.ProcedureJson.Length == 0) Debug.LogError("Surgeo: data case '" + _f.Key + "': anatomy.json or procedure.json missing in " + _folder + ".");
                return surgeon;
            }
        }
    }
}
