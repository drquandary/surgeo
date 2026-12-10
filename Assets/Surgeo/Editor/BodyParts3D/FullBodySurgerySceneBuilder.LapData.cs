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
        /// <summary>The case's other organ moves (-surgeo-data-moves 1), each a procedure effect of its Label.</summary>
        public DataMoveSpec[] Moves = Array.Empty<DataMoveSpec>();
        public DataPortSpec[] Ports = Array.Empty<DataPortSpec>();
        /// <summary>
        /// The scope's port (-surgeo-data-camera-port 1, scene build): its name, skin site and size, as a working port's. No Name (the default): the
        /// umbilical 12 mm port. With -surgeo-data-auto-ports the working ports keep 6 cm from it and take sides of its line to the target.
        /// </summary>
        public DataPortSpec CameraPort = new DataPortSpec { Name = "" };
        public DataStructureSpec[] Structures = Array.Empty<DataStructureSpec>();
        /// <summary>
        /// The bed of the main tissue: the static parts it lies on (part ids, or catalog names, found among the static organs
        /// so a CT patient's work too). In clean mode they are the world's glued organs (-surgeo-dissect-world-organs); none
        /// (the default) is "none". A liver segment brings in the other liver segments within reach.
        /// </summary>
        public string[] Bed = Array.Empty<string>();
        /// <summary>The instruments laid on the tray, by kind, in order: grasper, maryland, hook, sealer, scissors, clip_applier, loop_applier, bag, suction.</summary>
        public string[] Tools = Array.Empty<string>();
        public DataShotSpec[] Shots = Array.Empty<DataShotSpec>();
    }

    [Serializable]
    public sealed class DataTiltSpec
    {
        /// <summary>Where the sliding organs go (catalog frame: x the patient's left, y cranial, z posterior), and how far (mm).</summary>
        public float[] Direction = { 0.75f, 0.6f, 0.1f };
        /// <summary>
        /// A part the slide leaves in place (a part id; empty: none): none of the sliding organs move within KeepNoneMm of its
        /// centre, all of them from KeepFullMm on (the appendectomy keeps the small bowel still at the ileocaecal junction).
        /// </summary>
        public string Keep = "";
        public float KeepNoneMm = 30f, KeepFullMm = 90f;
        public float DistanceMm = 50f;
        /// <summary>The slide's fade across the body (m): full at RightFull, none at RightNone (x), full at LowFull, none at LowNone (y).</summary>
        public float RightFull = -0.02f, RightNone = 0.06f, LowFull = 0.90f, LowNone = 1.0f;
        /// <summary>What slides: small_bowel, or words a part's name contains (transverse colon, descending colon, ...).</summary>
        public string[] Slides = { "small_bowel" };
    }

    /// <summary>
    /// An organ move of the case (-surgeo-data-moves 1, scene build and play): a group of organs slid between two places by its own
    /// MeshBlend, run by the procedure's {"Verb": "effect", "Effect": Label} (a freed colon falling away from the field; the case's
    /// WANTED.md item 6). Same fields as the tilt's slide; with the switch its parts are taken before the tilt's (a part moves in one
    /// blend only), so the tilt no longer slides them.
    /// </summary>
    [Serializable]
    public sealed class DataMoveSpec
    {
        public string Label = "";
        public float[] Direction = { 0.75f, 0.6f, 0.1f };
        public float DistanceMm = 50f;
        public float RightFull = -0.02f, RightNone = 0.06f, LowFull = 0.90f, LowNone = 1.0f;
        /// <summary>What moves: small_bowel, or words a part's name contains, as the tilt's Slides.</summary>
        public string[] Slides = Array.Empty<string>();
        /// <summary>
        /// -surgeo-data-moves-embed 1 (scene build): parts (words their names contain) carried by the move as deep as they lie in its organs
        /// at rest, none of it at EmbedNoneMm in, all from EmbedFullMm in (the trunks in the liver go up with it, their parts outside stay);
        /// the lining within LiningNearMm of the moved organs in their final place is made before the move (none of it from LiningFarMm).
        /// </summary>
        public string[] Embedded = Array.Empty<string>();
        public float EmbedNoneMm = 1f, EmbedFullMm = 6f, LiningNearMm = 10f, LiningFarMm = 30f;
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
        /// <summary>A tube: "pinned" (default: its start, the root, is held where the vessel goes on into the patient) or "free" (no start pins: the appendix's tip is free, its base is at EndAt).</summary>
        public string Root = "pinned";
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
        /// <summary>
        /// The static parts it is truly attached to (part ids or catalog names, found as the case's Bed is). Clean mode: a tube
        /// or sheet is glued to these and to its own EndAt, Of and far part (a static part) only, and just lies against the other
        /// organs it touches; an organ with none keeps the case's Bed.
        /// </summary>
        public string[] Bed = Array.Empty<string>();
        /// <summary>A sheet: when a tube it touches is divided, this sheet is cut across its full width at that share, not only inside the tube's square (default false). A sheet only.</summary>
        public bool CutAcross;
        /// <summary>How softly it is held to its rest shape (the hold lets go where it is freed).</summary>
        public float Compliance = 0.05f;
        /// <summary>
        /// -surgeo-data-route 1 (scene build; FullBodySurgerySceneBuilder.LapDataRoute.cs): a tube with a RouteRoot is made along a line
        /// found outside the anatomy instead of its part's centre line or its Path: from a clear point of the part RouteRoot (the vessel
        /// it leaves) to a clear point of its EndAt organ within RouteNeckMm of that organ's neck (the end of its long axis nearer the
        /// root part), RouteMinMm long at least, kept RouteClearMm (surface to surface) off EndAt, the root part and each of RouteAround
        /// (part ids or names found as the Bed is, or structures made before it; "NAME:MM" sets that one's own clearance).
        /// </summary>
        public string RouteRoot = "";
        public string[] RouteAround = Array.Empty<string>();
        public float RouteClearMm = 1.5f, RouteMinMm = 20f, RouteNeckMm = 12f;
        /// <summary>-surgeo-data-route 1, an organ: the static vessels and ducts (Artery, Vein, Bile looks) that lie in it or within this (mm) of it are moved out to this far (0: none).</summary>
        public float ClearStaticsMm = 0f;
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
        public sealed partial class LapDataCase : LapCase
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
            /// <summary>Clean mode: the case's Bed and every structure's, as part ids (names resolve to nothing here and are left to the world's args).</summary>
            public override IEnumerable<string> WorldBedParts => !WorldClean ? Array.Empty<string>()
                : (_f.Bed ?? Array.Empty<string>()).Concat(_f.Structures.SelectMany(s => s.Bed ?? Array.Empty<string>())).Where(b => !string.IsNullOrWhiteSpace(b)).Distinct().ToArray();

            public override OrganSlide Tilt
            {
                get
                {
                    DataTiltSpec t = _f.Tilt ?? new DataTiltSpec();
                    Vec3 d = t.Direction != null && t.Direction.Length == 3 ? new Vec3(t.Direction[0], t.Direction[1], t.Direction[2]).Normalized : new Vec3(0.75f, 0.6f, 0.1f).Normalized;
                    return new OrganSlide { Direction = d, Distance = t.DistanceMm * 1e-3f, RightFull = t.RightFull, RightNone = t.RightNone, LowFull = t.LowFull, LowNone = t.LowNone };
                }
            }

            /// <summary>The tilt's slide, with the bowel held still near the Keep part when the case names one (what the appendectomy's TiltFor did in C#).</summary>
            public override OrganSlide TiltFor(LapContext x)
            {
                OrganSlide s = Tilt;
                DataTiltSpec t = _f.Tilt ?? new DataTiltSpec();
                if (string.IsNullOrEmpty(t.Keep)) return s;
                BodyPartEntry keep = PositionFor(x, t.Keep, "Tilt Keep");
                if (keep?.Mesh == null) { Debug.LogWarning("Surgeo: data case '" + _f.Key + "': Tilt.Keep '" + t.Keep + "' is not a part of this catalog; the slide has no anchor."); return s; }
                s.Anchor = CoreConvert.ToVec3(keep.Mesh.bounds.center);
                s.AnchorNone = t.KeepNoneMm * 1e-3f;
                s.AnchorFull = t.KeepFullMm * 1e-3f;
                Debug.Log("Surgeo: data case '" + _f.Key + "': the slide keeps still within " + t.KeepNoneMm.ToString("0") + " mm of " + keep.Name + " (" + keep.Id + "), all of it from " + t.KeepFullMm.ToString("0") + " mm.");
                return s;
            }

            public override bool Tilts(BodyPartEntry p) => SlidesOf(p, (_f.Tilt ?? new DataTiltSpec()).Slides);

            static bool SlidesOf(BodyPartEntry p, string[] slides)
            {
                string n = (p.Name ?? "").ToLowerInvariant();
                foreach (string s in slides ?? Array.Empty<string>())
                {
                    if (s == "small_bowel") { if (LapIsSmallBowel(p)) return true; }
                    else if (!string.IsNullOrEmpty(s) && n.Contains(s.ToLowerInvariant())) return true;
                }
                return false;
            }

            /// <summary>The case's organ moves from data, with -surgeo-data-moves 1 (none without it: the build as before).</summary>
            public override LapOrganMove[] Moves(LapContext x)
            {
                if (!LapDataMoves || _f.Moves == null) return Array.Empty<LapOrganMove>();
                var list = new List<LapOrganMove>();
                foreach (DataMoveSpec m in _f.Moves)
                {
                    if (m == null || string.IsNullOrEmpty(m.Label)) continue;
                    Vec3 d = m.Direction != null && m.Direction.Length == 3 ? new Vec3(m.Direction[0], m.Direction[1], m.Direction[2]).Normalized : new Vec3(0.75f, 0.6f, 0.1f).Normalized;
                    string[] slides = m.Slides;
                    string[] embedded = m.Embedded;
                    list.Add(new LapOrganMove
                    {
                        Label = m.Label,
                        Slide = new OrganSlide { Direction = d, Distance = m.DistanceMm * 1e-3f, RightFull = m.RightFull, RightNone = m.RightNone, LowFull = m.LowFull, LowNone = m.LowNone },
                        Parts = p => SlidesOf(p, slides),
                        Embedded = LapMovesEmbed && embedded != null && embedded.Length > 0 ? (Func<BodyPartEntry, bool>)(p => SlidesOf(p, embedded)) : null,
                        EmbedNoneMm = m.EmbedNoneMm, EmbedFullMm = m.EmbedFullMm, LiningNearMm = m.LiningNearMm, LiningFarMm = m.LiningFarMm
                    });
                    Debug.Log("Surgeo: data case '" + _f.Key + "': organ move '" + m.Label + "' (" + string.Join(", ", slides ?? Array.Empty<string>()) + "), " + m.DistanceMm.ToString("0") + " mm.");
                }
                return list.ToArray();
            }

            // What BuildSoft made (catalog frame), for the ports, the views and the surgeon.
            readonly Dictionary<string, Vector3> _centre = new Dictionary<string, Vector3>();
            readonly Dictionary<string, SoftBodyObject> _body = new Dictionary<string, SoftBodyObject>();
            readonly Dictionary<string, MeshData> _rest = new Dictionary<string, MeshData>();

            Vector3 CentreOf(LapContext x, string what)
            {
                if (!string.IsNullOrEmpty(what) && _centre.TryGetValue(what, out Vector3 c)) return c;
                BodyPartEntry e = string.IsNullOrEmpty(what) ? null : PositionFor(x, what, "position");
                if (e?.Mesh != null) return e.Mesh.bounds.center;
                return new Vector3(0f, 0.95f, -0.12f);
            }

            Vector3 TargetCentre(LapContext x) => CentreOf(x, _f.Target);

            static Vector3 Mm(float[] a) => a != null && a.Length == 3 ? new Vector3(a[0], a[1], a[2]) * 1e-3f : Vector3.zero;

            public override void BuildSoft(LapContext x)
            {
                DeleteWorldArgs();
                foreach (DataStructureSpec s in _f.Structures)
                {
                    EditorUtility.DisplayProgressBar("Surgeo", "Making " + s.Name, 0.35f);
                    try
                    {
                        switch (s.Builder)
                        {
                            case "organ": BuildOrgan(x, s); if (DataRoute) RouteClearStatics(x, s); break;      // -surgeo-data-route (LapDataRoute.cs)
                            case "tube": BuildTube(x, s); break;
                            case "sheet": BuildSheet(x, s); break;
                            default: Debug.LogError("Surgeo: data case '" + _f.Key + "': structure '" + s.Name + "' has no builder '" + s.Builder + "' (organ, tube or sheet)."); break;
                        }
                    }
                    catch (Exception e) { Debug.LogError("Surgeo: data case '" + _f.Key + "': '" + s.Name + "' not made: " + e); }
                }
                if (WorldClean) FinishClean(x);
            }

            /// <summary>An organ: the part as a solid soft body, held softly to its rest shape.</summary>
            void BuildOrgan(LapContext x, DataStructureSpec s)
            {
                if (WorldClean) { BuildOrganClean(x, s); return; }
                BodyPartEntry e = s.Parts.Length > 0 ? PartFor(x, s.Parts[0], "organ '" + s.Name + "'") : null;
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
                part = PositionFor(x, id, "landmark");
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
                // -surgeo-data-route 1: a line found outside the anatomy (LapDataRoute.cs); when none is found, the part's or the Path's as before
                if (DataRoute && !string.IsNullOrEmpty(s.RouteRoot) && RouteLine(x, s, out e, out pts, out rad, out lineLength)) return true;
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
                e = s.Parts.Length > 0 ? PartFor(x, s.Parts[0], "tube '" + s.Name + "'") : null;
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

            /// <summary>-surgeo-data-camera-port 1: the case's CameraPort, if it names one (its sites as the working ports': catalog x, y on the skin).</summary>
            public override LapPortSpec? CameraPortSpec(LapContext x)
            {
                DataPortSpec p = _f.CameraPort;
                if (!LapDataCamera || p == null || string.IsNullOrEmpty(p.Name)) return null;
                return new LapPortSpec(p.Name, p.Skin != null && p.Skin.Length > 0 ? p.Skin[0] : 0f, p.Skin != null && p.Skin.Length > 1 ? p.Skin[1] : 0.9f, p.DiameterMm * 1e-3f) { Incision = p.DiameterMm * 1e-3f + 0.002f };
            }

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
                // umb: the camera port's skin point (the umbilicus unless -surgeo-data-camera-port moved it): the sites keep 6 cm from it and take sides of its line to the target
                Vector3 target = TargetCentre(x), umb = x.CameraSite;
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
                    if (part == null || go == null || !LapIsOrganOrMoved(part)) continue;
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
