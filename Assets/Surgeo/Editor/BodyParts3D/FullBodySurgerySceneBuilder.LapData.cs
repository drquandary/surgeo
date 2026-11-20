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
            }

            /// <summary>An organ: the part as a solid soft body, held softly to its rest shape.</summary>
            void BuildOrgan(LapContext x, DataStructureSpec s)
            {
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
            /// A tube: the part's centre line (from the end away from EndAt), the share From..To of it, swept as a hollow wall;
            /// its open start held (it goes on into the vessel it leaves), its closed end following EndAt's soft body.
            /// </summary>
            void BuildTube(LapContext x, DataStructureSpec s)
            {
                BodyPartEntry e = s.Parts.Length > 0 ? x.Catalog.Find(s.Parts[0]) : null;
                if (e?.Mesh == null) { Debug.LogError("Surgeo: data case: tube '" + s.Name + "' has no part " + string.Join(",", s.Parts) + "."); return; }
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
                var pts = new List<Vec3>();
                var rad = new List<float>();
                for (int i = 0; i < line.Length; i++)
                {
                    float sh = arc[i] / total;
                    if (sh < s.From - 1e-4f || sh > s.To + 1e-4f) continue;
                    pts.Add(line[i]);
                    rad.Add(s.RadiusMm > 0f ? s.RadiusMm * 1e-3f : Math.Max(0.0012f, radii[i]));
                }
                if (pts.Count < 3) { Debug.LogError("Surgeo: data case: tube '" + s.Name + "': " + pts.Count + " points of its line in " + s.From + ".." + s.To + "."); return; }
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
                Debug.Log("Surgeo: data case: tube '" + s.Name + "' from " + e.Name + ": " + pts.Count + " points, " + (arc[line.Length - 1] * (s.To - s.From) * 1000f).ToString("0") + " mm, radius " + (rad.Average() * 1000f).ToString("0.0") + " mm, " + wall.VertexCount + " vertices" + (follow != null ? ", its end following " + s.EndAt : "") + ".");
            }

            /// <summary>
            /// A sheet (a fold of peritoneum, a ligament) between the structure Of and the part Parts[0]: along the band of Of
            /// that lies nearest the part, from Of's surface to the part's, bulging into the cavity where the two lie closer
            /// than WidthMm; its edge on the part held, its edge on Of following it.
            /// </summary>
            void BuildSheet(LapContext x, DataStructureSpec s)
            {
                BodyPartEntry far = s.Parts.Length > 0 ? x.Catalog.Find(s.Parts[0]) : null;
                if (far?.Mesh == null || !_rest.TryGetValue(s.Of ?? "", out MeshData near)) { Debug.LogError("Surgeo: data case: sheet '" + s.Name + "' needs a built structure Of ('" + s.Of + "') and a part (" + string.Join(",", s.Parts) + ")."); return; }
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
                if (band.Count < 4) { Debug.LogError("Surgeo: data case: sheet '" + s.Name + "': " + band.Count + " points of " + s.Of + " near " + far.Name + "."); return; }
                // its run: the band's main axis
                Vector3 mean = Vector3.zero;
                foreach (int i in band) mean += a[i];
                mean /= band.Count;
                Vector3 axis = MainAxis(band.Select(i => a[i] - mean).ToList());
                float t0 = band.Min(i => Vector3.Dot(a[i] - mean, axis)), t1 = band.Max(i => Vector3.Dot(a[i] - mean, axis));
                int along = Mathf.Clamp(Mathf.RoundToInt((t1 - t0) / 0.003f), 4, 48), across = 6;
                float step = (t1 - t0) / along;
                var nearPts = new Vector3[along + 1];
                var farPts = new Vector3[along + 1];
                Vector3 cavity = Vector3.back;      // anterior (catalog frame: z posterior)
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
                Debug.Log("Surgeo: data case: sheet '" + s.Name + "' between " + s.Of + " and " + far.Name + ": " + ((t1 - t0) * 1000f).ToString("0") + " mm along, gaps " + (least * 1000f).ToString("0.0") + " mm and up, " + sheet.VertexCount + " vertices (" + pinned.Count + " held on " + far.Name + ", " + linked.Count + " on " + s.Of + ").");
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

            public override LapPortSpec[] WorkingPorts(LapContext x) => _f.Ports.Select(p =>
                new LapPortSpec(p.Name, p.Skin != null && p.Skin.Length > 0 ? p.Skin[0] : 0f, p.Skin != null && p.Skin.Length > 1 ? p.Skin[1] : 0.9f, p.DiameterMm * 1e-3f) { Incision = p.DiameterMm * 1e-3f + 0.002f }).ToArray();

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
