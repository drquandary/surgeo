using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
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
    /// <summary>
    /// Laparoscopic operations on the full body patient (every BodyParts3D part on the table). What every laparoscopy
    /// needs is made here (BuildLaparoscopic), what one operation needs comes from its <see cref="LapCase"/>
    /// (appendectomy, cholecystectomy):
    ///   * the abdominal wall (skin, muscles and the vessels in the wall) has two shapes, flat and filled with gas
    ///     (<see cref="Pneumoperitoneum"/>: the wall rises as a dome, LapLift at the middle), blended by the
    ///     "Insufflation" <see cref="MeshBlend"/>;
    ///   * the organs the case moves out of the way have two places, as they lie and slid when the table is tilted for
    ///     the operation (<see cref="OrganSlide"/>), blended by the "Table tilt" MeshBlend;
    ///   * the lining of the gas filled cavity (parietal peritoneum, <see cref="CavityLining"/>) covers the abdominal
    ///     wall, the retroperitoneum and the pelvis, so the scope sees a closed, smooth cavity and not the muscles, bones
    ///     and gaps of the BodyParts3D model;
    ///   * the case's own tissue as soft bodies;
    ///   * the camera has an <see cref="Endoscope"/>: V switches to the laparoscope's picture; the lens keeps clear of the
    ///     tissue (<see cref="ScopeClearance"/>);
    ///   * the tray of instruments, the camera port at the umbilicus and the case's working ports, the wall dents, the
    ///     port incisions and closures, the scripted surgeon and the step recogniser.
    /// The organs are classified as in the cavity (organ: bowel, liver, spleen, gall bladder, mesentery and the vessels
    /// in it) or behind the lining (wall: everything else).
    /// </summary>
    public static partial class FullBodySurgerySceneBuilder
    {
        public const string LapScenePath = "Assets/Surgeo/Scenes/FullBodyLapAppendectomy.unity";
        public const string LapAssetFolder = "Assets/Surgeo/Generated/FullBodyLap";

        /// <summary>Rise of the abdominal wall at the middle of the dome (m) at full insufflation.</summary>
        public const float LapLift = 0.05f;
        /// <summary>How far the small bowel slides (m) out of the right lower quadrant when the table tilts.</summary>
        public const float LapBowelSlide = 0.05f;
        /// <summary>Voxel size (m) of the cavity lining.</summary>
        public const float LapVoxel = 0.0025f;
        /// <summary>
        /// The lining lies at least this far (m) under the skin: the BodyParts3D wall has no rectus muscle and no
        /// preperitoneal fat, so its own depth (skin to external oblique, about 12 mm at the umbilicus) is too thin.
        /// </summary>
        public const float LapMinWall = 0.018f;
        public const string MesoappendixId = "FJ3397";
        /// <summary>BodyParts3D "pubic hair" (hair of the trunk), clipped before a laparoscopy.</summary>
        public const string ClippedHairId = "FJ2815";
        public const int MesoAlong = 28, MesoAcross = 8;

        /// <summary>
        /// Height (m) of the mesoappendix over the appendix along it (s 0 at the base, 1 at the tip), after the BodyParts3D
        /// mesoappendix: about 9 mm at the base, 35 mm a third of the way out, a few millimetres at the tip.
        /// </summary>
        public static float MesoHeight(float s) => 0.009f + 0.026f * Mathf.Exp(-((s - 0.35f) / 0.2f) * ((s - 0.35f) / 0.2f)) - 0.004f * s;

        static string _folder = AssetFolder;
        static string Folder => _folder;

        /// <summary>The laparoscopic cases by key (the command line's -surgeo-lap-case).</summary>
        public static LapCase LapCaseFor(string key)
        {
            // "data:PATH/case.json": a case made from data (LapDataCase, Phase 4b)
            if (!string.IsNullOrEmpty(key) && key.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return new LapDataCase(key.Substring(5));
            switch ((key ?? "").ToLowerInvariant())
            {
                case "chole":
                case "cholecystectomy": return new LapCholecystectomyCase();
                case "dx":
                case "biopsy":
                case "diagnostic": return new LapDiagnosticCase();
                default: return new LapAppendectomyCase();
            }
        }

        [MenuItem("Surgeo/BodyParts3D/Create Laparoscopic Appendectomy Scene", priority = 75)]
        public static void CreateLapMenu() => CreateLapCase(new LapAppendectomyCase());

        [MenuItem("Surgeo/BodyParts3D/Create Laparoscopic Cholecystectomy Scene", priority = 76)]
        public static void CreateLapCholeMenu() => CreateLapCase(new LapCholecystectomyCase());

        [MenuItem("Surgeo/BodyParts3D/Create Diagnostic Laparoscopy Scene", priority = 77)]
        public static void CreateLapDiagnosticMenu() => CreateLapCase(new LapDiagnosticCase());

        static void CreateLapCase(LapCase c)
        {
            if (!EditorUtility.DisplayDialog("Surgeo", "Create the " + c.Title.ToLowerInvariant() + " scene? It needs the BodyParts3D catalog and generates the insufflated abdominal wall, the tilted organs, the lining of the cavity and the soft bodies. The current scene must be saved first.", "Create", "Cancel")) return;
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            try { BuildLaparoscopic(c); }
            finally { EditorUtility.ClearProgressBar(); _folder = AssetFolder; }
        }

        /// <summary>
        /// Batch mode: -executeMethod Surgeo.Editor.BodyParts3D.FullBodySurgerySceneBuilder.BuildLapFromCommandLine
        /// [-surgeo-lap-case appendectomy|cholecystectomy|diagnostic] (appendectomy by default).
        /// </summary>
        public static void BuildLapFromCommandLine()
        {
            int code = 1;
            try { code = BuildLaparoscopic(LapCaseFor(SurgeoCommandLine.Value("-surgeo-lap-case"))) != null ? 0 : 1; }
            catch (Exception e) { Debug.LogException(e); }
            finally { EditorUtility.ClearProgressBar(); _folder = AssetFolder; }
            EditorApplication.Exit(code);
        }

        /// <summary>Kept for old callers: the appendectomy scene at the path.</summary>
        public static GameObject BuildLaparoscopic(string scenePath) => BuildLaparoscopic(new LapAppendectomyCase());

        // ------------------------------------------------------------------ cases

        /// <summary>A working port of a case: its name, its skin point on the flat abdomen (catalog x, y), its size.</summary>
        public struct LapPortSpec
        {
            public string Name;
            public Vector2 Skin;
            public float Diameter;
            /// <summary>Skin incision length (m).</summary>
            public float Incision;

            public LapPortSpec(string name, float x, float y, float diameter)
            {
                Name = name; Skin = new Vector2(x, y); Diameter = diameter; Incision = diameter + 0.002f;
            }
        }

        /// <summary>A group of organs moved together between two places (MeshBlend Label): which parts, how.</summary>
        public struct LapOrganMove
        {
            public string Label;
            public OrganSlide Slide;
            public Func<BodyPartEntry, bool> Parts;
            /// <summary>-surgeo-data-moves-embed 1 (FullBodySurgerySceneBuilder.MoveEmbed.cs): parts carried by their depth in the moved organs (none: null), and the lining near them.</summary>
            public Func<BodyPartEntry, bool> Embedded;
            public float EmbedNoneMm, EmbedFullMm, LiningNearMm, LiningFarMm;
        }

        /// <summary>What the shared steps of BuildLaparoscopic made, for the case's own steps.</summary>
        public sealed class LapContext
        {
            public BodyPartCatalog Catalog;
            public Transform Root;
            public Func<string, Transform> Group;
            public MeshData Skin;
            public FrontHeight Front;
            public Pneumoperitoneum Dome;
            /// <summary>The umbilicus on the flat and on the gas filled abdomen (catalog frame).</summary>
            public Vector3 Umbilicus, UmbilicusDomed;
            /// <summary>
            /// The camera port's skin point on the flat and on the gas filled abdomen (catalog frame), its trocar's name, diameter and incision (m):
            /// the umbilicus and the 12 mm umbilical port unless the case sets its own site (<see cref="LapCase.CameraPortSpec"/>, -surgeo-data-camera-port 1).
            /// </summary>
            public Vector3 CameraSite, CameraSiteDomed;
            public string CameraName = "Umbilical port 12 mm (camera)";
            public float CameraDiameter = 0.012f, CameraIncision = 0.014f;
            public List<(BodyPartEntry part, GameObject go)> StaticParts;
            public MeshBlend Insufflation, Tilt;
            /// <summary>The case's other organ moves by label (<see cref="LapCase.Moves"/>).</summary>
            public readonly Dictionary<string, MeshBlend> Moves = new Dictionary<string, MeshBlend>();
            /// <summary>Rest meshes (catalog frame) of the soft bodies: the lining runs under them and keeps clear.</summary>
            public readonly List<MeshData> SoftRest = new List<MeshData>();
            /// <summary>Rest meshes of the soft bodies the cavity opens deeper round (LapCase.LiningDeepReach), past the wall's arteries and ducts.</summary>
            public readonly List<MeshData> SoftDeepRest = new List<MeshData>();
            public readonly List<SoftBodyObject> SoftBodies = new List<SoftBodyObject>();
            public readonly List<LayeredTissueBody> LayeredBodies = new List<LayeredTissueBody>();
            /// <summary>The organ the patient assembly treats as the main one.</summary>
            public SoftBodyObject MainOrgan;
            public GameObject Lining;
            public LapDirector Director;
            public DesktopViewController View;
            public Vector3 TableTop;
            /// <summary>World point of a catalog point.</summary>
            public Vector3 W(Vector3 catalog) => Root.TransformPoint(catalog);
        }

        /// <summary>The laparoscopic set the shared steps made (tray, common instruments, ports, wall, marks).</summary>
        public sealed class LapSet
        {
            public Transform Root;
            /// <summary>Lays an instrument on the tray (the next free place) and remembers it.</summary>
            public Func<LapInstrument, LapInstrument> Lay;
            public readonly List<LapInstrument> Tools = new List<LapInstrument>();
            public LapInstrument Scalpel, Veress;
            public Transform Stylet, Tubing;
            public Trocar Camera;
            public Trocar[] Working;
            public WallDent Dent;
            public GameObject[] Incisions, Closures;
            public Vector3[] Rest, Domed;
            public ParticleSystem Smoke;
        }

        /// <summary>
        /// One laparoscopic operation: its scene, the parts it simulates as soft bodies (not placed as static parts), how
        /// the table is tilted for it (which organs slide where), its working ports, its scope views, and its surgeon
        /// (the scripted operation, <see cref="LapSurgeonBase"/>) with its instruments and step recogniser.
        /// </summary>
        public abstract class LapCase
        {
            public abstract string Key { get; }
            public abstract string Title { get; }
            public abstract string ScenePath { get; }
            public abstract string AssetFolder { get; }
            public abstract string LoggerName { get; }
            public abstract string Instructions { get; }
            /// <summary>BodyParts3D ids the case makes itself (soft bodies or replacements): not placed as static parts.</summary>
            public virtual IEnumerable<string> NotStatic => Array.Empty<string>();
            /// <summary>Part ids the dissect world needs as static organs although LapIsOrgan says no: the Bed parts a data case declares (clean mode only; none for the old cases, whose scenes stay as built).</summary>
            public virtual IEnumerable<string> WorldBedParts => Array.Empty<string>();
            public virtual Pneumoperitoneum Dome => LapDome();
            /// <summary>How the organs slide when the table is tilted for the operation.</summary>
            public abstract OrganSlide Tilt { get; }
            /// <summary>The tilt's slide for this patient (the catalog at hand): Tilt unless the case anchors it.</summary>
            public virtual OrganSlide TiltFor(LapContext x) => Tilt;
            /// <summary>The organ parts that slide with the tilt.</summary>
            public abstract bool Tilts(BodyPartEntry p);
            /// <summary>Other organ moves the operation makes (a liver lifted by the retraction of the fundus).</summary>
            public virtual LapOrganMove[] Moves(LapContext x) => Array.Empty<LapOrganMove>();
            /// <summary>The prep stain: centre (catalog x, y, z) and radius (m).</summary>
            public virtual Vector4 Prep(LapContext x) => new Vector4(x.Umbilicus.x, x.Umbilicus.y - 0.03f, x.Umbilicus.z, 0.2f);
            /// <summary>The case's soft bodies (fill SoftRest, SoftBodies, LayeredBodies, MainOrgan).</summary>
            public abstract void BuildSoft(LapContext x);
            /// <summary>Soft bodies that lie on the lining (made after it, in its final shape; same lists as BuildSoft).</summary>
            public virtual void AfterLining(LapContext x) { }
            /// <summary>Points in the gas filled cavity (catalog frame) the lining's flood starts from, besides under the umbilicus.</summary>
            public abstract IEnumerable<Vector3> CavitySeeds(LapContext x);
            public abstract LapPortSpec[] WorkingPorts(LapContext x);
            /// <summary>The camera port's own site (skin x, y on the flat abdomen), or null: at the umbilicus (the default, every case so far).</summary>
            public virtual LapPortSpec? CameraPortSpec(LapContext x) => null;
            /// <summary>Where the ports point (catalog frame): the middle of the work.</summary>
            public abstract Vector3 PortAim(LapContext x);
            /// <summary>
            /// Where the instruments and the scope work (catalog frame): the ways to them from every port are cleared of
            /// the organs the table tilt moves (<see cref="OrganCorridors"/>, in the tilt blend). None: the tilt only slides.
            /// </summary>
            public virtual Vector3[] CorridorTargets(LapContext x) => Array.Empty<Vector3>();
            /// <summary>How far (m) the cavity opens round the soft bodies for the lining (CavityLiningSettings.SoftOpenReach).</summary>
            public virtual float LiningSoftReach => 0.004f;
            /// <summary>How far (m) the cavity opens round LapContext.SoftDeepRest (CavityLiningSettings.SoftDeepReach; 0: off).</summary>
            public virtual float LiningDeepReach => 0f;
            /// <summary>
            /// When the gas goes out the lining goes back to its flat shape (the dome taken back off). Where a soft body lies
            /// against the wall (the terminal ileum, the appendix) the flat lining came down 12 to 25 mm through it, and the
            /// probe found the soft bodies behind the lining from the gas out to the end (appendectomy aw1, aw2, c5). Above 0:
            /// each lining vertex goes back from its domed place toward its flat one only until it is this far (m) in front
            /// of the soft bodies' rest surfaces. 0 (default): as before.
            /// </summary>
            public virtual float LiningFlatClearsSoft => 0f;
            /// <summary>The drape's window over the abdomen (catalog x and y).</summary>
            public virtual Rect DrapeWindow => Rect.MinMaxRect(-0.15f, 0.79f, 0.15f, 1.10f);
            public abstract LapDirector.ScopeShot[] Shots(LapContext x);
            /// <summary>Where the scope looks in its first survey (catalog frame).</summary>
            public abstract Vector3[] Survey(LapContext x);
            /// <summary>The case's instruments (laid with set.Lay), its step recogniser and its surgeon on a new object.</summary>
            public abstract LapSurgeonBase BuildSurgeon(LapContext x, LapSet set, out LapProcedure procedure);
        }

        static readonly string[] LapOrganVessels = { "superior mesenteric", "sigmoid", "colic", "ileal", "jejunal", "ileocolic", "appendicular", "gastric", "gastro", "epiploic", "hepatic", "portal", "cystic", "marginal" };

        /// <summary>True for a part that lies in the peritoneal cavity (has its own surface there), false for the wall and what lies behind the lining.</summary>
        /// <summary>
        /// -surgeo-data-moves 1: the parts the case's organ moves carry (ids; found by BuildLaparoscopic before the insufflation), which count as cavity organs
        /// although LapIsOrgan says no: a retroperitoneal part the operation frees and rolls aside (the pancreatic tail of the lateral adrenalectomy, behind the
        /// stomach as built) lies in the cavity, not under the lining, so the space it leaves opens; it is in the scope's clearance, the organs' give and the
        /// moves' blends. Empty without the switch (every scene as before).
        /// </summary>
        static readonly HashSet<string> s_CaseMoved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public static bool LapIsOrganOrMoved(BodyPartEntry p) => LapIsOrgan(p) || (p != null && p.Id != null && s_CaseMoved.Contains(p.Id));

        public static bool LapIsOrgan(BodyPartEntry p)
        {
            string n = (p.Name ?? "").ToLowerInvariant();
            if (p.Look == "Bowel" || p.Look == "Liver" || p.Look == "Spleen" || p.Look == "Bile" || p.Look == "Fat" || n.Contains("taenia")) return true;
            if (n.Contains("(ct ") && (n.StartsWith("pancreas") || n.Contains("kidney"))) return true;      // the CT patient's pancreas and kidneys: particles of the dissect world too (behind the lining)
            return (p.Look == "Artery" || p.Look == "Vein") && LapOrganVessels.Any(k => n.Contains(k)) && !n.Contains("inferior mesenteric") && !n.Contains("epigastric");
        }

        /// <summary>The small bowel and its mesentery and vessels (they slide with the table tilt).</summary>
        public static bool LapIsSmallBowel(BodyPartEntry p)
        {
            string n = (p.Name ?? "").ToLowerInvariant();
            return n.Contains("ileum") || n.Contains("jejun") || n.Contains("mesentery of small") || n.Contains("ileal") || n.Contains("jejunal") || n.Contains("superior mesenteric") || n.StartsWith("small bowel (ct");
        }

        /// <summary>The insufflated shape of the abdomen (catalog frame), centred between the pubis and the costal margin.</summary>
        public static Pneumoperitoneum LapDome() => new Pneumoperitoneum { CentreX = 0f, CentreY = 0.95f, HalfWidth = 0.14f, HalfUp = 0.15f, HalfDown = 0.15f, Lift = LapLift, Bulge = 0.012f, FrontZ = -0.19f, BackZ = -0.10f, WallDepth = 0.03f, WallFade = 0.02f };

        public static OrganSlide LapSlide() => new OrganSlide { Distance = LapBowelSlide };

        /// <summary>
        /// What a laparoscope does not see as such inside the abdomen: the white cords behind the parietal peritoneum
        /// (nerves, the ureters, the deferent ducts), the colon's taeniae as separate bands, and the vessels that run
        /// inside the omentum and the mesocolon (gastroepiploic, omental, gastric, colic, marginal vessels), which
        /// BodyParts3D has without the fat around them, so they lay bare on the organs as thick red and purple tubes.
        /// </summary>
        static bool BehindPeritoneum(BodyPartEntry p)
        {
            string n = (p.Name ?? "").ToLowerInvariant();
            if (p.Look == "Nerve" || n.Contains("nerve") || n.Contains("ureter") || n.Contains("deferent") || n.Contains("plexus") || n.Contains("ganglion")) return true;
            // The taeniae: BodyParts3D has them as bands standing off the colon (pale striped ribbons in the picture);
            // on a real colon they are part of its surface.
            if (n.Contains("taenia")) return true;
            return (p.Look == "Artery" || p.Look == "Vein") && (n.Contains("epiploic") || n.Contains("omental") || n.Contains("gastric") || n.Contains("colic") || n.Contains("marginal"));
        }

        /// <summary>
        /// Organ vessels and ducts that the peritoneum covers: those of the hepatoduodenal ligament and the liver's hilum
        /// (the portal vein and its trunks, the common hepatic artery, the hepatic artery proper and its trunks, the
        /// hepatic ducts, the gastroduodenal and pancreaticoduodenal vessels). BodyParts3D has them bare; a laparoscope
        /// sees them only as bands under a smooth peritoneum, so the lining covers them (they count as wall for it). Not
        /// their branches inside the liver (they move with it).
        /// </summary>
        public static bool LapCovered(BodyPartEntry p)
        {
            if (p.Look != "Artery" && p.Look != "Vein" && p.Look != "Bile") return false;
            string n = (p.Name ?? "").ToLowerInvariant();
            if (n.Contains("segment") || n.Contains("tributary") || n.Contains("biliary tree") || n.Contains("branch of") || n.Contains("sector") || n.Contains("hepatic vein")) return false;
            return n.Contains("portal vein") || n.Contains("common hepatic") || n.Contains("hepatic artery") || n.Contains("hepatic duct") || n.Contains("bile duct")
                || n.Contains("gastroduodenal") || n.Contains("pancreaticoduodenal");
        }

        /// <summary>
        /// Flat fat sheets that BodyParts3D has as coarse plates with cut straight edges (the mesocolon): where the
        /// operation does not move them, the peritoneum covers them (they count as wall for the lining, which wraps them
        /// as a smooth fold with the fat's tint) instead of showing a flat yellow plate in the field.
        /// </summary>
        public static bool LapCoveredSheet(BodyPartEntry p) => p.Look == "Fat" && (p.Name ?? "").ToLowerInvariant().Contains("mesocolon");

        /// <summary>
        /// Moves the points of a soft tube's centre line toward the scope (the domed umbilicus) until the wall parts the
        /// lining runs over (all but the open organs, as BuildLining sorts them) lie behind them, by clearance past the
        /// tube's radius: a tube built behind them starts behind the lining and comes out through it when it moves (the
        /// cystic artery 12 mm, the duct 5.5 mm, sd29). Along z only (sd31) left the artery up to 9 mm behind where the
        /// lining faces down, and stood the sheet 24 mm forward. Reach: how far toward the scope a wall surface counts.
        /// Weight (0 to 1, by point index): how much a point moves; the moves are smoothed after. Returns the largest (m).
        /// </summary>
        public static float InFrontOfCover(LapContext x, IList<Vec3> pts, float radius, float clearance, float reach, Func<int, float> weight, string label)
            => InFrontOfCover(x, pts, null, radius, clearance, reach, weight, label);

        /// <summary>The same for a sheet: its moves are smoothed over its triangles' edges (a line: over its neighbours).</summary>
        public static float InFrontOfCover(LapContext x, IList<Vec3> pts, IList<int> triangles, float radius, float clearance, float reach, Func<int, float> weight, string label)
        {
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-surgeo-lap-no-front") >= 0 || x.StaticParts == null || pts.Count == 0) return 0f;
            var lo = pts[0]; var hi = pts[0];
            foreach (Vec3 q in pts) { lo = Vec3.Min(lo, q); hi = Vec3.Max(hi, q); }
            float pad = radius + reach;
            Vec3 eye = CoreConvert.ToVec3(x.CameraSiteDomed);      // the scope's port (the umbilicus unless the case sets its camera port)
            var moving = new HashSet<MeshFilter>(new[] { x.Insufflation, x.Tilt }.Concat(x.Moves.Values).Where(b => b != null).SelectMany(b => b.Entries).Select(e => e.Filter));
            // The wall parts' triangles round the points (in the lining's final shape: domed and tilted).
            var tris = new List<(Vec3 a, Vec3 b, Vec3 c)>();
            Mesh Final(GameObject go)
            {
                var f = go.GetComponent<MeshFilter>();
                foreach (MeshBlend b in new[] { x.Insufflation, x.Tilt }.Concat(x.Moves.Values))
                    if (b != null) foreach (MeshBlend.Entry e in b.Entries) if (e.Filter == f) return e.To;
                return f != null ? f.sharedMesh : null;
            }
            foreach (var (part, go) in x.StaticParts)
            {
                if (part == null || go == null || part.Look == "Hair") continue;
                if (LapIsOrganOrMoved(part) && !LapCovered(part) && !(LapCoveredSheet(part) && !moving.Contains(go.GetComponent<MeshFilter>()))) continue;
                Mesh m = Final(go);
                if (m == null) continue;
                Vector3[] v = m.vertices;
                int[] t = m.triangles;
                for (int k = 0; k + 2 < t.Length; k += 3)
                {
                    Vec3 a = CoreConvert.ToVec3(v[t[k]]), b = CoreConvert.ToVec3(v[t[k + 1]]), c = CoreConvert.ToVec3(v[t[k + 2]]);
                    if (Math.Max(a.x, Math.Max(b.x, c.x)) < lo.x - pad || Math.Min(a.x, Math.Min(b.x, c.x)) > hi.x + pad) continue;
                    if (Math.Max(a.y, Math.Max(b.y, c.y)) < lo.y - pad || Math.Min(a.y, Math.Min(b.y, c.y)) > hi.y + pad) continue;
                    if (Math.Max(a.z, Math.Max(b.z, c.z)) < lo.z - pad || Math.Min(a.z, Math.Min(b.z, c.z)) > hi.z + pad) continue;
                    tris.Add((a, b, c));
                }
            }
            // The farthest wall surface between a point and the scope (rays at the centre and four points round it).
            float Front(Vec3 p, Vec3 dir)
            {
                Vec3 side = Vec3.Cross(dir, Math.Abs(dir.y) < 0.9f ? new Vec3(0f, 1f, 0f) : new Vec3(1f, 0f, 0f)).Normalized, up = Vec3.Cross(dir, side);
                float best = float.NegativeInfinity;
                for (int r = 0; r < 5; r++)
                {
                    Vec3 o = p + (r == 1 ? side : r == 2 ? side * -1f : r == 3 ? up : r == 4 ? up * -1f : new Vec3(0f)) * radius;
                    foreach (var (a, b, c) in tris)
                    {
                        Vec3 e1 = b - a, e2 = c - a, h = Vec3.Cross(dir, e2);
                        float det = Vec3.Dot(e1, h);
                        if (Math.Abs(det) < 1e-14f) continue;
                        float inv = 1f / det;
                        Vec3 sv = o - a;
                        float u = Vec3.Dot(sv, h) * inv;
                        if (u < 0f || u > 1f) continue;
                        Vec3 qv = Vec3.Cross(sv, e1);
                        float w = Vec3.Dot(dir, qv) * inv;
                        if (w < 0f || u + w > 1f) continue;
                        float tt = Vec3.Dot(e2, qv) * inv;
                        if (tt < -radius || tt > reach) continue;
                        if (tt > best) best = tt;
                    }
                }
                return best;
            }
            int n = pts.Count;
            var move = new float[n];
            var dirs = new Vec3[n];
            for (int i = 0; i < n; i++)
            {
                dirs[i] = (eye - pts[i]).Normalized;
                float f = Front(pts[i], dirs[i]);
                if (float.IsNegativeInfinity(f)) continue;
                move[i] = Math.Max(0f, f + radius + clearance) * Mathf.Clamp01(weight(i));
            }
            // Smoothed (a bend no sharper than the neighbours'), never less than what each point needs.
            var nb = new List<int>[n];
            for (int i = 0; i < n; i++) nb[i] = new List<int>();
            void Link(int a, int b) { if (a == b || nb[a].Contains(b)) return; nb[a].Add(b); nb[b].Add(a); }
            if (triangles == null) for (int i = 0; i + 1 < n; i++) Link(i, i + 1);
            else for (int k = 0; k + 2 < triangles.Count; k += 3) { Link(triangles[k], triangles[k + 1]); Link(triangles[k + 1], triangles[k + 2]); Link(triangles[k + 2], triangles[k]); }
            var smooth = (float[])move.Clone();
            for (int pass = 0; pass < (triangles == null ? 6 : 12); pass++)
            {
                var next = (float[])smooth.Clone();
                for (int i = 0; i < n; i++)
                {
                    float s = smooth[i] * 2f, w = 2f;
                    foreach (int j in nb[i]) { s += smooth[j]; w += 1f; }
                    next[i] = Math.Max(move[i], s / w * Mathf.Clamp01(weight(i) * 4f));
                }
                smooth = next;
            }
            float most = 0f; int moved = 0;
            for (int i = 0; i < n; i++)
            {
                if (smooth[i] <= 0f) continue;
                Vec3 p = pts[i];
                pts[i] = p + dirs[i] * smooth[i];
                most = Math.Max(most, smooth[i]); moved++;
            }
            Debug.Log("Surgeo: " + label + " toward the scope past the lining's wall parts: " + moved + " of " + n + " points moved, up to " + (most * 1000f).ToString("0.0") + " mm (" + tris.Count + " wall triangles).");
            return most;
        }

        /// <summary>A catalog point inside the abdomen and pelvis (behind the front wall, in front of the spine).</summary>
        static bool InAbdomen(Vector3 p) => Mathf.Abs(p.x) < 0.2f && p.y > 0.72f && p.y < 1.25f && p.z > -0.2f && p.z < 0.02f;

        /// <summary>Distance (m) to a mesh surface, per voxel (EDT of the surface voxels).</summary>
        static float[] SurfaceDistance(VoxelSpace s, Vec3[] positions, int[] triangles)
        {
            var mark = new bool[s.Count];
            MeshVoxels.MarkSurface(positions, triangles, s, mark, null, 0);
            float[] d2 = GapFill.DistanceSquared(mark, s.Nx, s.Ny, s.Nz);
            var d = new float[d2.Length];
            for (int i = 0; i < d.Length; i++) d[i] = d2[i] >= float.MaxValue ? 1f : Mathf.Sqrt(d2[i]) * s.Voxel;
            return d;
        }

        /// <summary>
        /// The scene of a laparoscopic case: the patient on the table with every BodyParts3D part (the case's soft parts
        /// and the clipped hair excepted), the prepped skin, the insufflation and the table tilt blends, the case's soft
        /// bodies, the lining of the cavity, the drape, the room and the camera, the laparoscope, the director (scope
        /// views, lens clearance), the laparoscopic set and the case's surgeon. Returns the director's object.
        /// </summary>
        public static GameObject BuildLaparoscopic(LapCase c)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            _folder = c.AssetFolder;
            if (!SurgeoLayerSetup.IsSetUp()) SurgeoLayerSetup.SetupMenu();
            BodyPartCatalog catalog = BodyParts3DCatalogBuilder.Load();
            if (catalog == null || catalog.Count == 0 || catalog.Parts.Any(p => p.Mesh == null))
                catalog = BodyParts3DCatalogBuilder.BuildCatalog(BodyParts3DCatalogBuilder.RootOf(catalog), true);
            if (catalog == null || catalog.Count == 0) { Debug.LogError("Surgeo: no BodyParts3D catalog; see SampleModels/BodyParts3D/BP3D_4.0/README.md."); return null; }
            // A CT patient (Surgeo > Patient, -surgeo-patient): its organs in place of their BodyParts3D parts.
            catalog = PatientSource.SceneCatalog(catalog);
            // The tissue materials follow their looks (the catalog keeps the material assets; their values are set
            // again here, so a changed look shows without rebuilding the catalog).
            foreach (string look in TissueMaterialLibrary.LookNames) TissueMaterialLibrary.ForTissue(look);
            BodyPartEntry skinEntry = catalog.Find(SkinId);
            if (skinEntry?.Mesh == null) { Debug.LogError("Surgeo: the laparoscopy scene needs the skin (" + SkinId + ")."); return null; }
            SurgeoRenderingSetup.EnsureReady();
            TissueMaterialLibrary.EnsureAll();
            SurgeoEditorUtil.EnsureFolder(c.AssetFolder);

            var x = new LapContext { Catalog = catalog, Dome = c.Dome };
            MeshData skin = CoreConvert.ToMeshData(skinEntry.Mesh, "Skin");
            x.Skin = skin;

            // ---- landmarks: the umbilicus is the deepest dent of the front of the skin near the midline
            FrontHeight front = FrontHeight.Of(skin.Positions, skin.Triangles, -0.20f, 0.70f, 0.002f, 201, 301);
            x.Front = front;
            Vec3 umb = front.Dent(-0.03f, 0.03f, 0.85f, 1.10f, 0.025f, out float dent);
            x.Umbilicus = CoreConvert.ToVector3(umb);
            Debug.Log("Surgeo: " + c.Title + ": umbilicus at " + x.Umbilicus.ToString("F3") + " (catalog), " + (dent * 1000f).ToString("0.0") + " mm deep.");

            // ---- scene, table, patient root
            EditorUtility.DisplayProgressBar("Surgeo", "Building the scene", 0.05f);
            Scene scene = SceneRigBuilder.NewScene();
            SceneRigBuilder.CreateGround(0f, TissueMaterialLibrary.Room("Floor"));
            var tableTop = new Vector3(0f, TableHeight, 0.45f);
            x.TableTop = tableTop;
            GameObject table = SceneRigBuilder.CreateTable(tableTop, TableSize, 0f, TissueMaterialLibrary.Room("Steel"));
            var pad = GameObject.CreatePrimitive(PrimitiveType.Cube);
            pad.name = "Table Pad";
            pad.transform.SetParent(table.transform, false);
            pad.transform.position = tableTop + new Vector3(0f, PadThickness * 0.5f, 0f);
            pad.transform.localScale = new Vector3(TableSize.x - 0.02f, PadThickness, TableSize.z - 0.02f);
            pad.GetComponent<MeshRenderer>().sharedMaterial = TissueMaterialLibrary.Room("TablePad");
            pad.isStatic = true;
            float padTop = tableTop.y + PadThickness;
            Bounds3 body = skin.ComputeBounds();
            var rootPosition = new Vector3(tableTop.x - (body.Min.y + body.Max.y) * 0.5f, padTop + 0.003f + body.Max.z, tableTop.z + (body.Min.x + body.Max.x) * 0.5f);
            var root = new GameObject(BodyPartBrowserWindow.RootName);
            root.transform.SetPositionAndRotation(rootPosition, SupineRotation);
            Transform rootT = root.transform;
            x.Root = rootT;
            Transform Group(string look)
            {
                Transform g = rootT.Find(look);
                if (g != null) return g;
                g = new GameObject(look).transform;
                g.SetParent(rootT, false);
                return g;
            }
            x.Group = Group;

            // ---- static parts (all but the case's soft bodies; the pubic hair is clipped before the prep)
            EditorUtility.DisplayProgressBar("Surgeo", "Placing the anatomy", 0.1f);
            var notStatic = new HashSet<string>(c.NotStatic, StringComparer.OrdinalIgnoreCase) { ClippedHairId };
            var staticParts = new List<(BodyPartEntry part, GameObject go)>();
            int hiddenNerves = 0;
            foreach (BodyPartEntry part in catalog.Parts.Where(p => p.Mesh != null).OrderBy(p => p.Look).ThenBy(p => p.Id))
            {
                if (notStatic.Contains(part.Id)) continue;
                // Nerves, the ureters and the deferent ducts inside the abdomen lie behind the peritoneum (on the psoas, in
                // the retroperitoneal fat): a laparoscope never sees them as bare white cords, but where the lining leaves
                // the fat open next to the mesentery they showed as such.
                if (BehindPeritoneum(part) && InAbdomen(part.Mesh.bounds.center)) { hiddenNerves++; continue; }
                GameObject go = catalog.Instantiate(part.Id, Group(part.Look));
                if (go == null) continue;
                go.isStatic = true;
                staticParts.Add((part, go));
            }
            x.StaticParts = staticParts;
            Debug.Log("Surgeo: " + staticParts.Count + " static parts; " + hiddenNerves + " nerves, ureters, deferent ducts and omental and mesocolic vessels inside the abdomen left out.");
            EditorUtility.DisplayProgressBar("Surgeo", "Keeping the parts under the skin", 0.15f);
            ConformToSkin(skin, staticParts, new MeshData());
            // Iodine on the whole abdomen.
            Material prepped = TissueMaterialLibrary.PreppedSkin(c.Prep(x));
            foreach (var (part, go) in staticParts)
                if (part.Id == SkinId && prepped != null) go.GetComponent<MeshRenderer>().sharedMaterial = prepped;

            // -surgeo-data-moves 1: the parts the case's moves carry that are not cavity organs (a part some vertex of which the move's slide shifts)
            s_CaseMoved.Clear();
            if (LapDataMoves)
            {
                foreach (LapOrganMove mv in c.Moves(x))
                    foreach (var (part, go) in staticParts)
                    {
                        if (part == null || go == null || LapIsOrgan(part) || s_CaseMoved.Contains(part.Id) || !mv.Parts(part)) continue;
                        MeshFilter mf = go.GetComponent<MeshFilter>();
                        if (mf == null || mf.sharedMesh == null) continue;
                        foreach (Vector3 v in mf.sharedMesh.vertices) if (mv.Slide.Weight(CoreConvert.ToVec3(v)) > 0f) { s_CaseMoved.Add(part.Id); break; }
                    }
                if (s_CaseMoved.Count > 0) Debug.Log("Surgeo: the case's moves carry " + s_CaseMoved.Count + " parts that are not cavity organs; they count as cavity organs (-surgeo-data-moves): " + string.Join(", ", s_CaseMoved) + ".");
            }

            // ---- insufflation: the wall parts get a domed copy (MeshBlend "Insufflation")
            EditorUtility.DisplayProgressBar("Surgeo", "The gas filled abdomen", 0.2f);
            Pneumoperitoneum dome = x.Dome;
            var depthSpace = VoxelSpace.Around(new Vec3(-0.22f, 0.70f, -0.30f), new Vec3(0.22f, 1.25f, 0.06f), 0.003f, 1);
            float[] skinDepth = SurfaceDistance(depthSpace, skin.Positions, skin.Triangles);
            var insufflation = new GameObject("Insufflation").AddComponent<MeshBlend>();
            insufflation.transform.SetParent(rootT, false);
            insufflation.Label = "Insufflation";
            x.Insufflation = insufflation;
            int domedParts = 0, domedVertices = 0;
            float maxLift = 0f;
            foreach (var (part, go) in staticParts)
            {
                if (LapIsOrganOrMoved(part) || part.Look == "Bone" || part.Look == "Cartilage" || part.Look == "Hair" || part.Look == "Tooth") continue;
                var filter = go.GetComponent<MeshFilter>();
                Mesh from = filter.sharedMesh;
                Vector3[] v = from.vertices;
                int moved = 0;
                for (int i = 0; i < v.Length; i++)
                {
                    Vec3 p = CoreConvert.ToVec3(v[i]);
                    Vec3 d = dome.Displacement(p, depthSpace.Sample(skinDepth, p));
                    if (d.LengthSq < 1e-10f) continue;
                    moved++;
                    maxLift = Mathf.Max(maxLift, d.Length);
                    v[i] += CoreConvert.ToVector3(d);
                }
                if (moved == 0) continue;
                Mesh to = UnityEngine.Object.Instantiate(from);
                to.vertices = v;
                to.RecalculateNormals();
                to.RecalculateBounds();
                to = SurgeoEditorUtil.SaveMeshAsset(to, c.AssetFolder + "/Domed", part.Id);
                insufflation.Entries.Add(new MeshBlend.Entry { Filter = filter, From = from, To = to });
                MakeBlendable(go);
                domedParts++;
                domedVertices += moved;
            }
            x.UmbilicusDomed = x.Umbilicus + CoreConvert.ToVector3(dome.Displacement(umb, 0f));
            Debug.Log("Surgeo: insufflation: " + domedParts + " wall parts, " + domedVertices + " vertices move, up to " + (maxLift * 1000f).ToString("0") + " mm; the umbilicus rises to " + x.UmbilicusDomed.ToString("F3") + ".");
            // The camera port's site: the umbilicus, or the case's own (-surgeo-data-camera-port 1, a data case's CameraPort: the lateral approach puts the scope
            // below the costal margin, where the line to the target is not through the stomach, pancreas and duodenum as it is from the navel; run colonfall_adrenal).
            // Its skin points are made as the working ports' are (DomedFront, FrontHeight.At).
            x.CameraSite = x.Umbilicus; x.CameraSiteDomed = x.UmbilicusDomed;
            LapPortSpec? camSpec = c.CameraPortSpec(x);
            if (camSpec.HasValue)
            {
                LapPortSpec cs = camSpec.Value;
                float cz = front.At(cs.Skin.x, cs.Skin.y);
                if (float.IsNaN(cz)) Debug.LogWarning("Surgeo: camera port '" + cs.Name + "' at (" + cs.Skin.x.ToString("0.000") + ", " + cs.Skin.y.ToString("0.000") + ") is off the skin's front: it stays at the umbilicus.");
                else
                {
                    x.CameraSite = new Vector3(cs.Skin.x, cs.Skin.y, cz);
                    x.CameraSiteDomed = DomedFront(front, dome, cs.Skin.x, cs.Skin.y);
                    x.CameraName = cs.Name; x.CameraDiameter = cs.Diameter; x.CameraIncision = cs.Incision;
                    Debug.Log("Surgeo: camera port '" + cs.Name + "' at " + x.CameraSite.ToString("F3") + " (catalog, flat), " + x.CameraSiteDomed.ToString("F3") + " domed, " +
                              (Vector2.Distance(new Vector2(x.CameraSite.x, x.CameraSite.y), new Vector2(x.Umbilicus.x, x.Umbilicus.y)) * 1000f).ToString("0") + " mm from the umbilicus (-surgeo-data-camera-port).");
                }
            }

            // ---- the organs that slide when the table is tilted for the operation (MeshBlend "Table tilt"), and the
            // case's other organ moves (a part moves in one blend only: the first that takes it)
            var movedFilters = new HashSet<MeshFilter>();
            int corridorParts = 0, corridorVertices = 0;
            float corridorMost = 0f;
            MeshBlend OrganBlend(string label, OrganSlide slide, Func<BodyPartEntry, bool> moves, OrganCorridors ways = null)
            {
                var blend = new GameObject(label).AddComponent<MeshBlend>();
                blend.transform.SetParent(rootT, false);
                blend.Label = label;
                int slidParts = 0;
                string folder = c.AssetFolder + "/" + label.Replace(' ', '_');
                foreach (var (part, go) in staticParts)
                {
                    if (!LapIsOrganOrMoved(part) || !moves(part)) continue;
                    var filter = go.GetComponent<MeshFilter>();
                    if (movedFilters.Contains(filter)) continue;
                    Mesh from = filter.sharedMesh;
                    Vector3[] v = from.vertices;
                    bool any = false;
                    for (int i = 0; i < v.Length; i++)
                    {
                        Vec3 sh = slide.Shift(CoreConvert.ToVec3(v[i]));
                        if (sh.LengthSq < 1e-10f) continue;
                        any = true;
                        v[i] += CoreConvert.ToVector3(sh);
                    }
                    if (ways != null && ways.Ways.Count > 0)
                    {
                        // Then out of the instruments' and the scope's ways, the loop moved aside as a whole.
                        var cv = new Vec3[v.Length];
                        for (int i = 0; i < v.Length; i++) cv[i] = CoreConvert.ToVec3(v[i]);
                        int cleared = ways.Clear(cv, from.triangles, out float most);
                        if (cleared > 0)
                        {
                            any = true;
                            for (int i = 0; i < v.Length; i++) v[i] = CoreConvert.ToVector3(cv[i]);
                            corridorParts++; corridorVertices += cleared; corridorMost = Mathf.Max(corridorMost, most);
                        }
                    }
                    if (!any) continue;
                    Mesh to = UnityEngine.Object.Instantiate(from);
                    to.vertices = v;
                    to.RecalculateNormals();
                    to.RecalculateBounds();
                    to = SurgeoEditorUtil.SaveMeshAsset(to, folder, part.Id);
                    blend.Entries.Add(new MeshBlend.Entry { Filter = filter, From = from, To = to });
                    movedFilters.Add(filter);
                    MakeBlendable(go);
                    slidParts++;
                }
                Debug.Log("Surgeo: " + label.ToLowerInvariant() + ": " + slidParts + " organ parts move, up to " + (slide.Distance * 1000f).ToString("0") + " mm.");
                return blend;
            }
            // The ways from the ports (skin, domed; the scope's at the umbilicus) to the case's work, from 3 cm in (the wall)
            // to 1.5 cm short of the target. Opt in (-surgeo-corridors): the shafts miss the bowel, but the lining then reaches
            // the cleared wall and the soft bodies went behind it more (sd5 vs sd6).
            OrganCorridors ways = null;
            Vector3[] targets = c.CorridorTargets(x);
            if (targets.Length > 0 && Array.IndexOf(Environment.GetCommandLineArgs(), "-surgeo-corridors") >= 0)
            {
                ways = new OrganCorridors { Fallback = c.TiltFor(x).Direction, Radius = 0.02f };
                var skins = new List<Vector3> { x.CameraSiteDomed };
                foreach (LapPortSpec spec in c.WorkingPorts(x)) skins.Add(DomedFront(x.Front, x.Dome, spec.Skin.x, spec.Skin.y));
                foreach (Vector3 skinPoint in skins)
                    foreach (Vector3 target in targets)
                    {
                        Vector3 d = target - skinPoint;
                        float len = d.magnitude;
                        if (len < 0.06f) continue;
                        d /= len;
                        ways.Ways.Add((CoreConvert.ToVec3(skinPoint + d * 0.03f), CoreConvert.ToVec3(target - d * 0.015f)));
                    }
            }
            // -surgeo-data-moves 1: the case's organ moves take their parts before the tilt (a part moves in one blend only), so a group
            // the procedure moves on its own (a freed colon) does not slide with the table; without it, the tilt first as before.
            LapOrganMove[] caseMoves = c.Moves(x);
            var movesFirst = new List<MeshBlend>();
            if (LapDataMoves)
                foreach (LapOrganMove move in caseMoves)
                {
                    MeshBlend b = OrganBlend(move.Label, move.Slide, move.Parts);
                    if (LapMovesEmbed) MoveEmbedded(b, move, staticParts, movedFilters, c.AssetFolder + "/" + move.Label.Replace(' ', '_'));
                    x.Moves[move.Label] = b;
                    movesFirst.Add(b);
                    Debug.Log("Surgeo: organ move '" + move.Label + "': " + b.Entries.Count + " parts, before the table tilt (-surgeo-data-moves).");
                }
            MeshBlend tilt = OrganBlend("Table tilt", c.TiltFor(x), c.Tilts, ways);
            if (ways != null) Debug.Log("Surgeo: table tilt: " + corridorParts + " organ parts (" + corridorVertices + " vertices) moved out of the " + ways.Ways.Count + " ways from the ports to the work, up to " + (corridorMost * 1000f).ToString("0") + " mm.");
            x.Tilt = tilt;
            var organBlends = new List<MeshBlend> { tilt };
            organBlends.AddRange(movesFirst);
            if (!LapDataMoves) foreach (LapOrganMove move in caseMoves)
            {
                MeshBlend b = OrganBlend(move.Label, move.Slide, move.Parts);
                x.Moves[move.Label] = b;
                organBlends.Add(b);
            }

            // ---- the case's soft bodies
            EditorUtility.DisplayProgressBar("Surgeo", "Soft tissue", 0.3f);
            c.BuildSoft(x);
            if (LapStaticDepenetrate || LapStaticContact) DepenetrateStatics(staticParts, organBlends, c.AssetFolder, movesFirst);      // FullBodySurgerySceneBuilder.StaticDepenetrate.cs / .StaticContact.cs

            // ---- the lining of the cavity, made in the final shape (domed wall, tilted organs)
            EditorUtility.DisplayProgressBar("Surgeo", "The lining of the cavity", 0.45f);
            var seeds = new List<Vector3> { x.UmbilicusDomed + new Vector3(0f, 0f, 0.035f) };
            seeds.AddRange(c.CavitySeeds(x));
            // The lining is also written as an OBJ (catalog frame) next to the editor's logs, to look at views offline.
            string liningObj = System.IO.Path.GetFullPath(System.IO.Path.Combine(Application.dataPath, "..", "Logs", System.IO.Path.GetFileNameWithoutExtension(c.ScenePath) + "_lining.obj"));
            s_LiningSoftReach = c.LiningSoftReach;
            // A9's fix (the app-world thread, 2026-11-18): opt in with -surgeo-lining-flat-clears-soft until it wins its A/B on
            // the gate; -surgeo-lining-flat-through-soft keeps it off whatever the case asks.
            s_LiningFlatClear = Array.IndexOf(Environment.GetCommandLineArgs(), "-surgeo-lining-flat-through-soft") >= 0
                                || Array.IndexOf(Environment.GetCommandLineArgs(), "-surgeo-lining-flat-clears-soft") < 0 ? 0f : c.LiningFlatClearsSoft;
            s_LiningDeepReach = Array.IndexOf(Environment.GetCommandLineArgs(), "-surgeo-lining-no-deep") >= 0 ? 0f : c.LiningDeepReach;
            s_SoftDeepRest = x.SoftDeepRest;
            GameObject lining = BuildLining(staticParts, insufflation, organBlends, x.SoftRest, skin, dome, depthSpace, skinDepth, x.UmbilicusDomed, seeds, Group("Peritoneum"), liningObj, out string liningNote);
            if (LapMovesEmbed && LapDataMoves) LiningBeforeMoves(lining, insufflation, caseMoves, movesFirst, c.AssetFolder, staticParts);
            x.Lining = lining;
            c.AfterLining(x);
            Debug.Log("Surgeo: peritoneal lining: " + liningNote);
            // The soft bodies' rest meshes next to the lining's OBJ (one object each), to measure them against it offline.
            try
            {
                var sb = new System.Text.StringBuilder();
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                int baseIndex = 1;
                foreach (MeshData m in x.SoftRest)
                {
                    sb.Append("o ").Append(string.IsNullOrEmpty(m.Name) ? "soft" : m.Name).Append('\n');
                    foreach (Vec3 p in m.Positions) sb.Append("v ").Append(p.x.ToString("F5", ci)).Append(' ').Append(p.y.ToString("F5", ci)).Append(' ').Append(p.z.ToString("F5", ci)).Append('\n');
                    for (int t = 0; t + 2 < m.Triangles.Length; t += 3) sb.Append("f ").Append(m.Triangles[t] + baseIndex).Append(' ').Append(m.Triangles[t + 1] + baseIndex).Append(' ').Append(m.Triangles[t + 2] + baseIndex).Append('\n');
                    baseIndex += m.Positions.Length;
                }
                System.IO.File.WriteAllText(System.IO.Path.ChangeExtension(liningObj, null).Replace("_lining", "_soft") + ".obj", sb.ToString());
            }
            catch (Exception e) { Debug.LogWarning("Surgeo: the soft bodies' OBJ could not be written: " + e.Message); }

            // ---- patient assembly
            var assembly = root.AddComponent<PatientAssembly>();
            assembly.Table = table.transform;
            assembly.Organ = x.MainOrgan;
            assembly.OtherSoftBodies = new List<SoftBodyObject>(x.SoftBodies.Where(b => b != null && b != x.MainOrgan));
            foreach (LayeredTissueBody l in x.LayeredBodies)
            {
                var sb = l != null ? l.GetComponent<SoftBodyObject>() : null;
                if (sb != null && sb != x.MainOrgan && !assembly.OtherSoftBodies.Contains(sb)) assembly.OtherSoftBodies.Add(sb);
            }

            // ---- drape: a laparotomy sheet with a window over the abdomen
            EditorUtility.DisplayProgressBar("Surgeo", "Draping", 0.7f);
            Rect win = c.DrapeWindow;
            Vector3 w0 = rootT.TransformPoint(new Vector3(win.xMin, win.yMin, -0.2f)), w1 = rootT.TransformPoint(new Vector3(win.xMax, win.yMax, -0.2f));
            var drapeWindow = Rect.MinMaxRect(Mathf.Min(w0.x, w1.x), Mathf.Min(w0.z, w1.z), Mathf.Max(w0.x, w1.x), Mathf.Max(w0.z, w1.z));
            Vector3 site = rootT.TransformPoint(x.UmbilicusDomed);
            var drapeRenderers = BuildFenestratedDrape(tableTop + Vector3.up * PadThickness, TableSize, drapeWindow, rootT.TransformPoint(new Vector3(0f, Mathf.Max(1.25f, win.yMax + 0.12f), 0f)).x, new[] { skin }, rootT.localToWorldMatrix);

            // ---- camera, room
            EditorUtility.DisplayProgressBar("Surgeo", "Room and camera", 0.75f);
            GameObject rig = SceneRigBuilder.CreateXRRig(new Vector3(site.x, 0f, -0.4f));
            Camera camera = rig.GetComponentInChildren<Camera>();
            string sceneName = System.IO.Path.GetFileNameWithoutExtension(c.ScenePath);
            string roomFolder = OperatingRoomBuilder.AssetFolderFor(sceneName);
            OperatingRoomBuilder.Build(tableTop, TableSize, camera, false, null, roomFolder, site, true);
            if (SurgeoHdrpSetup.IsActive)
            {
                var fieldVolume = new GameObject("Surgical Field Exposure").AddComponent<Volume>();
                fieldVolume.isGlobal = true;
                fieldVolume.priority = 20f;
                fieldVolume.sharedProfile = SurgeoHdrpSetup.EnsureSurgicalFieldProfile(AssetFolder + "/SurgicalField_Volume.asset");
            }
            var view = camera.GetComponent<DesktopViewController>();
            x.View = view;
            Vector3 bodyCentre = rootT.TransformPoint(CoreConvert.ToVector3(body.Center));
            // The surgeon stands on the patient's left (-z), the monitor at the patient's right foot.
            view.Views = new[]
            {
                new DesktopViewController.View { Name = "Surgeon", Pivot = site, Yaw = 10f, Pitch = 50f, Distance = 0.7f },
                new DesktopViewController.View { Name = "Abdomen", Pivot = site, Yaw = 0f, Pitch = 62f, Distance = 0.45f },
                new DesktopViewController.View { Name = "Full body", Pivot = bodyCentre + Vector3.up * 0.08f, Yaw = 148f, Pitch = 30f, Distance = 2.35f },
                new DesktopViewController.View { Name = "Room", Pivot = bodyCentre + Vector3.up * 0.1f, Yaw = -40f, Pitch = 24f, Distance = 3.1f },
                new DesktopViewController.View { Name = "Side", Pivot = site, Yaw = 0f, Pitch = 6f, Distance = 0.8f },
            };
            DesktopViewController.View v0 = view.Views[0];
            Quaternion camRot = Quaternion.Euler(v0.Pitch, v0.Yaw, 0f);
            camera.transform.SetPositionAndRotation(v0.Pivot - camRot * Vector3.forward * v0.Distance, camRot);

            // ---- the laparoscope and its picture
            EditorUtility.DisplayProgressBar("Surgeo", "The laparoscope", 0.8f);
            Endoscope endoscope = BuildEndoscope(camera, view, rootT, out Transform scope);

            // ---- director: command line states, scope views, lens clearance
            var directorGo = new GameObject("Laparoscopy Director");
            var director = directorGo.AddComponent<LapDirector>();
            director.Patient = rootT;
            director.Endoscope = endoscope;
            director.Scope = scope;
            director.Insufflation = insufflation;
            director.TableTilt = tilt;
            director.Moves = organBlends.Skip(1).ToArray();
            director.CameraPortSite = x.CameraSiteDomed;
            director.Shots = c.Shots(x);
            x.Director = director;
            // The lens keeps clear of the lining, the organs and the soft bodies, and sees its target (ScopeClearance).
            var clearance = directorGo.AddComponent<ScopeClearance>();
            if (lining != null && lining.GetComponent<MeshFilter>() != null) clearance.Static.Add(lining.GetComponent<MeshFilter>());
            foreach (var (part, go) in staticParts)
                if (LapIsOrganOrMoved(part) && go.GetComponent<MeshFilter>() != null) clearance.Static.Add(go.GetComponent<MeshFilter>());
            clearance.Soft.AddRange(x.SoftBodies.Where(b => b != null));
            clearance.Layered.AddRange(x.LayeredBodies.Where(b => b != null));
            director.Clearance = clearance;
            Debug.Log("Surgeo: scope clearance over " + clearance.Static.Count + " static meshes, " + clearance.Soft.Count + " soft bodies and " + clearance.Layered.Count + " layered bodies.");
            // The organs give way to the instruments' shafts (the surgeon gives it its instruments). Their renderers are
            // not batched (a batched mesh cannot change).
            var give = directorGo.AddComponent<OrganGive>();
            give.Clearance = clearance;
            give.Back = rootT.TransformDirection(Vector3.forward).normalized;
            foreach (MeshFilter f in clearance.Static)
            {
                // Not the lining: the wall dents round the ports work on it (the two took turns copying its mesh).
                if (f == null || (lining != null && f == lining.GetComponent<MeshFilter>())) continue;
                give.Organs.Add(f);
                StaticEditorFlags flags = GameObjectUtility.GetStaticEditorFlags(f.gameObject);
                GameObjectUtility.SetStaticEditorFlags(f.gameObject, flags & ~StaticEditorFlags.BatchingStatic);
            }
            // A data case's Bed parts the dissect world glues the tissue to (the kidney and psoas under the adrenal) are static organs of the
            // world though LapIsOrgan does not take them: in OrganGive.Organs (the world's list) but not in the scope clearance
            {
                var bedParts = new HashSet<string>(c.WorldBedParts ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
                if (bedParts.Count > 0)
                    foreach (var (part, go) in staticParts)
                    {
                        MeshFilter bf = go != null ? go.GetComponent<MeshFilter>() : null;
                        if (bf == null || !bedParts.Contains(part.Id) || give.Organs.Contains(bf)) continue;
                        give.Organs.Add(bf);
                        GameObjectUtility.SetStaticEditorFlags(bf.gameObject, GameObjectUtility.GetStaticEditorFlags(bf.gameObject) & ~StaticEditorFlags.BatchingStatic);
                        Debug.Log("Surgeo: data case: Bed part " + part.Id + " " + part.Name + " is a static organ of the dissect world (OrganGive only: not in the scope clearance).");
                    }
            }
            // The lining gives way too where a shaft dips under it, and the wall's parts behind it near the cavity move
            // with it (they lie behind the lining; its dent would show them otherwise).
            MeshFilter liningFilter = lining != null ? lining.GetComponent<MeshFilter>() : null;
            give.Lining = liningFilter;
            if (liningFilter != null && liningFilter.GetComponent<MeshRenderer>() != null)
            {
                Bounds near = liningFilter.GetComponent<MeshRenderer>().bounds;
                near.Expand(0.04f);
                foreach (var (part, go) in staticParts)
                {
                    if (LapIsOrganOrMoved(part) || part.Look == "Hair") continue;
                    MeshFilter f = go.GetComponent<MeshFilter>();
                    MeshRenderer r = go.GetComponent<MeshRenderer>();
                    if (f == null || f.sharedMesh == null || r == null || !r.bounds.Intersects(near)) continue;
                    give.Wall.Add(f);
                    StaticEditorFlags flags = GameObjectUtility.GetStaticEditorFlags(go);
                    GameObjectUtility.SetStaticEditorFlags(go, flags & ~StaticEditorFlags.BatchingStatic);
                }
            }
            // The CT patient's parts are drawn as CT splats (CtSplatOrgan), which read their meshes each frame: not batched (a
            // batched mesh is not readable in the player).
            foreach (var (part, go) in staticParts)
                if (go != null && go.name.Contains("(CT "))
                    GameObjectUtility.SetStaticEditorFlags(go, GameObjectUtility.GetStaticEditorFlags(go) & ~StaticEditorFlags.BatchingStatic);
            Debug.Log("Surgeo: organs that give way to the instruments: " + give.Organs.Count + "; the lining " + (liningFilter != null ? "too" : "not (none)") + ", with " + give.Wall.Count + " parts of the wall behind it.");

            var layers = root.AddComponent<AnatomyLayers>();
            layers.Patient = rootT;
            layers.Drape = drapeRenderers.ToArray();

            // ---- the laparoscopic set and the case's surgeon
            EditorUtility.DisplayProgressBar("Surgeo", "Instruments and ports", 0.85f);
            LapSurgeonBase surgeon = BuildLapSet(c, x, out LapProcedure procedure);
            Debug.Log("Surgeo: laparoscopic set: " + surgeon.Tools.Length + " instruments, " + (surgeon.WorkingPorts.Length + 1) + " ports.");

            SceneRigBuilder.CreateLogger(c.LoggerName);
            SceneRigBuilder.CreateNote(c.Title, c.Instructions + "\n" + BodyPartCatalog.Attribution + ".");

            EditorUtility.DisplayProgressBar("Surgeo", "Baking reflections", 0.9f);
            OperatingRoomBuilder.BakeReflections(roomFolder, sceneName);
            SceneRigBuilder.SaveScene(scene, c.ScenePath);
            AssetDatabase.SaveAssets();
            EditorUtility.ClearProgressBar();
            _folder = AssetFolder;
            Debug.Log("Surgeo: " + c.Title.ToLowerInvariant() + " scene with " + staticParts.Count + " static parts saved to " + c.ScenePath + " in " + clock.Elapsed.TotalSeconds.ToString("0.0") + " s.");
            return directorGo;
        }

        /// <summary>
        /// The instruments on a tray beside the table (the surgeon's side, by the legs): the scalpel, the Veress needle,
        /// the scope and the case's own; the camera port at the umbilicus and the case's working ports (out of sight
        /// until they are placed, aimed at the case's work); the wall dents (skin, wall muscles and lining), the port
        /// incision and closure decals (HDRP), the gas tubing, the energy device's smoke; then the case's surgeon and
        /// step recogniser, given all of it.
        /// </summary>
        static LapSurgeonBase BuildLapSet(LapCase c, LapContext x, out LapProcedure procedure)
        {
            Transform root = x.Root;
            LapInstrumentFactory.Begin(c.AssetFolder);
            var set = new LapSet();
            var setRoot = new GameObject("Laparoscopic set").transform;
            set.Root = setRoot;
            Vector3 cranial = root.TransformDirection(Vector3.up);
            Vector3 site = root.TransformPoint(x.UmbilicusDomed);
            Vector3 tableTop = x.TableTop;

            // Tray (Mayo stand) beside the table on the surgeon's side (-z), by the legs: two rows of instruments.
            Vector3 tray = new Vector3(site.x - 0.62f, 1.02f, tableTop.z - TableSize.z * 0.5f - 0.3f);
            Part(PrimitiveType.Cube, setRoot, "Instrument tray", tray, Quaternion.identity, new Vector3(0.5f, 0.012f, 0.38f), TissueMaterialLibrary.Room("Steel"));
            Part(PrimitiveType.Cube, setRoot, "Tray towel", tray + Vector3.up * 0.0065f, Quaternion.identity, new Vector3(0.48f, 0.002f, 0.36f), TissueMaterialLibrary.Room("Drape"));
            Part(PrimitiveType.Cylinder, setRoot, "Tray stand", new Vector3(tray.x, tray.y * 0.5f, tray.z + 0.16f), Quaternion.identity, new Vector3(0.03f, tray.y * 0.5f, 0.03f), TissueMaterialLibrary.Room("Steel"));
            float top = tray.y + 0.0085f;
            Quaternion lie = Quaternion.LookRotation(Vector3.right, Vector3.up);
            int slot = 0;
            Vector3 Slot()
            {
                int row = slot / 11, col = slot % 11;
                slot++;
                return new Vector3(tray.x - 0.2f + row * 0.012f, top + 0.006f + row * 0.012f, tray.z - 0.16f + 0.03f * col + row * 0.015f);
            }
            LapInstrument Lay(LapInstrument inst)
            {
                inst.transform.SetParent(setRoot, false);
                inst.transform.SetPositionAndRotation(Slot(), lie);
                set.Tools.Add(inst);
                return inst;
            }
            set.Lay = Lay;
            set.Scalpel = Lay(LapInstrumentFactory.Scalpel("Scalpel (11 blade)"));
            set.Veress = Lay(LapInstrumentFactory.Veress("Veress needle", out Transform stylet));
            set.Stylet = stylet;
            // The scope lies on the tray too.
            LapDirector director = x.Director;
            if (director != null && director.Scope != null)
            {
                Vector3 p = Slot();
                director.HasScopeRest = true;
                director.ScopeRestPosition = p + Vector3.up * 0.01f;
                director.ScopeRestRotation = lie;
                director.Scope.SetPositionAndRotation(director.ScopeRestPosition, director.ScopeRestRotation);
            }

            // The ports: pivots in the wall, aimed at the work.
            Vector3 aim = root.TransformPoint(c.PortAim(x));
            Trocar Port(string name, Vector3 skinLocal, float diameter, bool gas)
            {
                Trocar t = LapInstrumentFactory.Port(name, diameter, 0.015f, gas);
                t.transform.SetParent(setRoot, false);
                Vector3 skin = root.TransformPoint(skinLocal);
                Vector3 inward = (aim - skin).normalized;
                t.transform.SetPositionAndRotation(skin + inward * 0.015f, Quaternion.LookRotation(inward, cranial));
                t.Insertion = 0f;
                t.Apply();
                t.gameObject.SetActive(false);
                return t;
            }
            LapPortSpec[] specs = c.WorkingPorts(x);
            var domedSkin = new Vector3[specs.Length + 1];
            var restSkin = new Vector3[specs.Length + 1];
            var lengths = new float[specs.Length + 1];
            domedSkin[0] = x.CameraSiteDomed;
            restSkin[0] = x.CameraSite;
            lengths[0] = x.CameraIncision;
            set.Camera = Port(x.CameraName, x.CameraSiteDomed, x.CameraDiameter, true);
            set.Working = new Trocar[specs.Length];
            for (int i = 0; i < specs.Length; i++)
            {
                domedSkin[i + 1] = DomedFront(x.Front, x.Dome, specs[i].Skin.x, specs[i].Skin.y);
                float z = x.Front.At(specs[i].Skin.x, specs[i].Skin.y);
                restSkin[i + 1] = float.IsNaN(z) ? domedSkin[i + 1] : new Vector3(specs[i].Skin.x, specs[i].Skin.y, z);
                lengths[i + 1] = specs[i].Incision;
                set.Working[i] = Port(specs[i].Name, domedSkin[i + 1], specs[i].Diameter, false);
            }
            set.Rest = restSkin;
            set.Domed = domedSkin;
            Debug.Log("Surgeo: ports (catalog, on the domed skin): " + string.Join(", ", Enumerable.Range(0, domedSkin.Length).Select(i => (i == 0 ? "camera" : specs[i - 1].Name) + " " + domedSkin[i].ToString("F3"))) + ".");

            // The wall layers that dent round a needle or a trocar.
            var dent = setRoot.gameObject.AddComponent<WallDent>();
            var dentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { SkinId, "FJ1452", "FJ1452M", "FJ1448" };
            foreach (var (part, go) in x.StaticParts) if (dentIds.Contains(part.Id)) dent.Targets.Add(go.GetComponent<MeshFilter>());
            if (x.Lining != null) dent.Targets.Add(x.Lining.GetComponent<MeshFilter>());
            set.Dent = dent;

            // Gas tubing (clear, from the tap away to the insufflator).
            var tubing = new GameObject("Gas tubing").transform;
            tubing.SetParent(setRoot, false);
            Part(PrimitiveType.Cylinder, tubing, "Tube", new Vector3(0f, 0f, 0.14f), Quaternion.Euler(90f, 0f, 0f), new Vector3(0.007f, 0.14f, 0.007f), LapInstrumentFactory.Tubing);
            tubing.gameObject.SetActive(false);
            set.Tubing = tubing;

            // Port incisions and closures (they ride on the wall between the rest and the domed skin points).
            set.Incisions = new GameObject[lengths.Length];
            set.Closures = new GameObject[lengths.Length];
            if (SurgeoHdrpSetup.IsActive)
            {
                Material cutMat = LapDecals.Incision(c.AssetFolder + "/Decals"), closedMat = LapDecals.Closure(c.AssetFolder + "/Decals");
                for (int i = 0; i < lengths.Length; i++)
                {
                    set.Incisions[i] = PortDecal(setRoot, "Port incision " + i, cutMat, lengths[i], root.TransformDirection(Vector3.forward), cranial);
                    set.Closures[i] = PortDecal(setRoot, "Port dressing " + i, closedMat, lengths[i] + 0.022f, root.TransformDirection(Vector3.forward), cranial);
                }
            }

            // Smoke of the energy device.
            set.Smoke = SealerSmoke(setRoot);

            // The case's instruments, step recogniser and surgeon.
            LapSurgeonBase surgeon = c.BuildSurgeon(x, set, out procedure);
            surgeon.Director = director;
            surgeon.Room = x.View;
            surgeon.CameraPort = set.Camera;
            surgeon.WorkingPorts = set.Working;
            surgeon.Tools = set.Tools.ToArray();
            surgeon.Scalpel = set.Scalpel;
            surgeon.Veress = set.Veress;
            surgeon.VeressStylet = set.Stylet;
            surgeon.GasTubing = set.Tubing;
            surgeon.Dent = set.Dent;
            surgeon.Incisions = set.Incisions;
            surgeon.Closures = set.Closures;
            surgeon.IncisionRest = set.Rest;
            surgeon.IncisionDomed = set.Domed;
            surgeon.Smoke = set.Smoke;
            surgeon.SurveyPoints = c.Survey(x);
            if (procedure != null)
            {
                procedure.Director = director;
                procedure.CameraPort = set.Camera;
                procedure.Ports = set.Working;
            }
            return surgeon;
        }

        /// <summary>An HDRP decal at a port site (inactive): length along the body, projected along forward (into the skin).</summary>
        static GameObject PortDecal(Transform parent, string name, Material mat, float length, Vector3 forward, Vector3 cranial)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.rotation = Quaternion.LookRotation(forward, Vector3.Cross(forward, cranial));
            var d = go.AddComponent<UnityEngine.Rendering.HighDefinition.DecalProjector>();
            d.material = mat;
            d.size = new Vector3(length, length * 0.5f, 0.03f);
            d.pivot = Vector3.zero;
            d.fadeFactor = 1f;
            go.SetActive(false);
            return go;
        }

        /// <summary>The vessel sealer's plume: small grey puffs that rise and spread (HDRP unlit, transparent).</summary>
        static ParticleSystem SealerSmoke(Transform parent)
        {
            var go = new GameObject("Sealer smoke");
            go.transform.SetParent(parent, false);
            var ps = go.AddComponent<ParticleSystem>();
            ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            var main = ps.main;
            main.playOnAwake = false;
            main.loop = true;
            main.duration = 1f;
            main.startLifetime = new ParticleSystem.MinMaxCurve(0.9f, 1.6f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(0.004f, 0.012f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.003f, 0.008f);
            // A thin haze: puffs that overlap stay grey and see-through (stronger ones read as white crumpled shapes).
            main.startColor = new Color(0.85f, 0.84f, 0.82f, 0.2f);
            main.gravityModifier = -0.004f;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.maxParticles = 400;
            var emission = ps.emission;
            emission.rateOverTime = 70f;
            var shape = ps.shape;
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius = 0.002f;
            var size = ps.sizeOverLifetime;
            size.enabled = true;
            size.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 0.6f, 1f, 2.6f));
            var col = ps.colorOverLifetime;
            col.enabled = true;
            var grad = new Gradient();
            grad.SetKeys(new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) }, new[] { new GradientAlphaKey(0f, 0f), new GradientAlphaKey(0.25f, 0.2f), new GradientAlphaKey(0f, 1f) });
            col.color = grad;
            var noise = ps.noise;
            noise.enabled = true;
            noise.strength = 0.004f;
            noise.frequency = 2f;
            var r = go.GetComponent<ParticleSystemRenderer>();
            r.sharedMaterial = SmokeMaterial(Folder + "/SealerSmoke.mat");
            r.renderMode = ParticleSystemRenderMode.Billboard;
            r.shadowCastingMode = ShadowCastingMode.Off;
            return ps;
        }

        static Material SmokeMaterial(string path)
        {
            var m = AssetDatabase.LoadAssetAtPath<Material>(path);
            Shader unlit = Shader.Find("HDRP/Unlit");
            if (m == null)
            {
                m = new Material(unlit != null ? unlit : Shader.Find("Sprites/Default")) { name = "SealerSmoke" };
                AssetDatabase.CreateAsset(m, path);
            }
            // A soft round puff.
            const int n = 64;
            var tex = new Texture2D(n, n, TextureFormat.RGBA32, true);
            var px = new Color[n * n];
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float dx = (x + 0.5f) / n * 2f - 1f, dy = (y + 0.5f) / n * 2f - 1f;
                    float r = Mathf.Sqrt(dx * dx + dy * dy);
                    float a = Mathf.Clamp01(1f - r);
                    a = a * a * (0.75f + 0.25f * Mathf.PerlinNoise(x * 0.15f, y * 0.15f));
                    px[y * n + x] = new Color(1f, 1f, 1f, a);
                }
            tex.SetPixels(px);
            tex.Apply(true, false);
            Texture2D saved = BloodStainMaterials.SaveTexture(tex, System.IO.Path.ChangeExtension(path, ".png"));
            if (unlit != null)
            {
                m.SetTexture("_UnlitColorMap", saved);
                m.SetColor("_UnlitColor", new Color(0.62f, 0.62f, 0.6f, 1f));
                m.SetFloat("_SurfaceType", 1f);  // transparent
                m.SetFloat("_BlendMode", 0f);    // alpha
                m.SetFloat("_DoubleSidedEnable", 1f);
                UnityEngine.Rendering.HighDefinition.HDMaterial.ValidateMaterial(m);
            }
            EditorUtility.SetDirty(m);
            return m;
        }

        /// <summary>A static part whose mesh changes at run time (MeshBlend): not batched, dynamic geometry for ray tracing.</summary>
        static void MakeBlendable(GameObject go)
        {
            GameObjectUtility.SetStaticEditorFlags(go, 0);
            var r = go.GetComponent<MeshRenderer>();
            if (r != null) r.rayTracingMode = UnityEngine.Experimental.Rendering.RayTracingMode.DynamicGeometry;
        }

        /// <summary>The front of the skin at (x, y) after the dome (catalog frame).</summary>
        static Vector3 DomedFront(FrontHeight front, Pneumoperitoneum dome, float x, float y)
        {
            float z = front.At(x, y);
            if (float.IsNaN(z)) z = -0.18f;
            var p = new Vec3(x, y, z);
            return CoreConvert.ToVector3(p + dome.Displacement(p, 0f));
        }

        /// <summary>
        /// The parietal peritoneum: the lining of the gas filled cavity (<see cref="CavityLining"/>) over the domed wall
        /// parts and what lies behind the cavity, in the final shapes of the blends (domed wall, slid bowel); the cavity
        /// keeps LapMinWall under the skin and stays out of the thighs (below the inguinal line). Where it ends at an
        /// organ it is cut along a smooth line and its edge goes into the organ (CavityLining SmoothClip, EdgeSink): no
        /// saw edge and no dark slit into the gap behind it. Added to the
        /// insufflation blend (its flat shape is the dome taken back off; it is shown only when the abdomen is full).
        /// </summary>
        /// <summary>
        /// LapCase.LiningFlatClearsSoft: each flat lining vertex is held back on its way from the domed place to the flat
        /// one where that way meets a soft body's rest surface, clearance (m) in front of it. A vertex whose way meets a
        /// soft surface within the clearance of its domed place (it starts at or in the body) is left as it is.
        /// </summary>
        static string FlatClearsSoft(Vector3[] flat, Vector3[] domed, List<MeshData> softRest, float clearance)
        {
            var tris = new List<(Vec3 a, Vec3 b, Vec3 c)>();
            float lx = float.MaxValue, ly = float.MaxValue, lz = float.MaxValue, hx = float.MinValue, hy = float.MinValue, hz = float.MinValue;
            foreach (MeshData m in softRest)
            {
                if (m == null || m.Triangles == null) continue;
                for (int t = 0; t + 2 < m.Triangles.Length; t += 3)
                {
                    Vec3 a = m.Positions[m.Triangles[t]], b = m.Positions[m.Triangles[t + 1]], c = m.Positions[m.Triangles[t + 2]];
                    tris.Add((a, b, c));
                    foreach (Vec3 v in new[] { a, b, c })
                    {
                        lx = Math.Min(lx, v.x); ly = Math.Min(ly, v.y); lz = Math.Min(lz, v.z);
                        hx = Math.Max(hx, v.x); hy = Math.Max(hy, v.y); hz = Math.Max(hz, v.z);
                    }
                }
            }
            if (tris.Count == 0) return "no soft surfaces for the flat lining";
            // The triangles on a grid of 1 cm cells: each vertex's way is tested against the triangles near it only.
            const float cell = 0.01f;
            var grid = new Dictionary<long, List<int>>();
            long Key(int x, int y, int z) => ((long)(x + 4096) << 26) | ((long)(y + 4096) << 13) | (long)(z + 4096);
            int C(float f) => Mathf.FloorToInt(f / cell);
            for (int k = 0; k < tris.Count; k++)
            {
                var (a, b, c) = tris[k];
                for (int x = C(Math.Min(a.x, Math.Min(b.x, c.x))); x <= C(Math.Max(a.x, Math.Max(b.x, c.x))); x++)
                    for (int y = C(Math.Min(a.y, Math.Min(b.y, c.y))); y <= C(Math.Max(a.y, Math.Max(b.y, c.y))); y++)
                        for (int z = C(Math.Min(a.z, Math.Min(b.z, c.z))); z <= C(Math.Max(a.z, Math.Max(b.z, c.z))); z++)
                        {
                            long key = Key(x, y, z);
                            if (!grid.TryGetValue(key, out List<int> list)) grid[key] = list = new List<int>(8);
                            list.Add(k);
                        }
            }
            int held = 0, inside = 0;
            float most = 0f;
            var seen = new HashSet<int>();
            for (int i = 0; i < flat.Length; i++)
            {
                Vec3 p = CoreConvert.ToVec3(domed[i]), q = CoreConvert.ToVec3(flat[i]);
                Vec3 d = q - p;
                float len = (float)Math.Sqrt(Vec3.Dot(d, d));
                if (len < 1e-5f) continue;
                float pad = clearance + cell;
                if (Math.Max(p.x, q.x) < lx - pad || Math.Min(p.x, q.x) > hx + pad || Math.Max(p.y, q.y) < ly - pad || Math.Min(p.y, q.y) > hy + pad || Math.Max(p.z, q.z) < lz - pad || Math.Min(p.z, q.z) > hz + pad) continue;
                Vec3 dir = d * (1f / len);
                seen.Clear();
                float best = float.MaxValue;
                int steps = Mathf.CeilToInt((len + clearance) / (0.5f * cell)) + 1;
                for (int st = 0; st <= steps; st++)
                {
                    Vec3 at = p + dir * Math.Min(len + clearance, st * 0.5f * cell);
                    int cx = C(at.x), cy = C(at.y), cz = C(at.z);
                    for (int x = cx - 1; x <= cx + 1; x++) for (int y = cy - 1; y <= cy + 1; y++) for (int z = cz - 1; z <= cz + 1; z++)
                    {
                        if (!grid.TryGetValue(Key(x, y, z), out List<int> list)) continue;
                        foreach (int k in list)
                        {
                            if (!seen.Add(k)) continue;
                            var (a, b, c) = tris[k];
                            Vec3 e1 = b - a, e2 = c - a, h = Vec3.Cross(dir, e2);
                            float det = Vec3.Dot(e1, h);
                            if (Math.Abs(det) < 1e-14f) continue;
                            float inv = 1f / det;
                            Vec3 sv = p - a;
                            float uu = Vec3.Dot(sv, h) * inv;
                            if (uu < 0f || uu > 1f) continue;
                            Vec3 qv = Vec3.Cross(sv, e1);
                            float vv = Vec3.Dot(dir, qv) * inv;
                            if (vv < 0f || uu + vv > 1f) continue;
                            float tt = Vec3.Dot(e2, qv) * inv;
                            if (tt >= 0f && tt <= len + clearance && tt < best) best = tt;
                        }
                    }
                }
                if (best == float.MaxValue) continue;
                if (best < clearance) { inside++; continue; }
                float keep = best - clearance;
                if (keep >= len) continue;
                flat[i] = CoreConvert.ToVector3(p + dir * keep);
                held++;
                most = Math.Max(most, len - keep);
            }
            return "flat lining held in front of the soft bodies at " + held + " vertices (up to " + (most * 1000f).ToString("0.0") + " mm short of flat; " + inside + " start at a soft body, left)";
        }

        static float s_LiningSoftReach = 0.004f;
        static float s_LiningDeepReach;
        static float s_LiningFlatClear;
        /// <summary>"-surgeo-data-moves 1" (scene build; default off): a data case's organ moves (case.json Moves) are built, before the tilt.</summary>
        internal static readonly bool LapDataMoves = SurgeoCommandLine.RawValue("-surgeo-data-moves") == "1";
        /// <summary>"-surgeo-data-camera-port 1" (scene build; default off): a data case's CameraPort (case.json) is the scope's port, in place of the umbilicus.</summary>
        internal static readonly bool LapDataCamera = SurgeoCommandLine.RawValue("-surgeo-data-camera-port") == "1";
        static List<MeshData> s_SoftDeepRest;

        static GameObject BuildLining(List<(BodyPartEntry part, GameObject go)> parts, MeshBlend insufflation, List<MeshBlend> organBlends, List<MeshData> softRest, MeshData skinRest, Pneumoperitoneum dome, VoxelSpace depthSpace, float[] skinDepth, Vector3 umbilicusDomed, List<Vector3> seedPoints, Transform parent, string exportObj, out string note)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Mesh FinalMesh(GameObject go)
            {
                var f = go.GetComponent<MeshFilter>();
                foreach (MeshBlend b in new[] { insufflation }.Concat(organBlends))
                    foreach (MeshBlend.Entry e in b.Entries) if (e.Filter == f) return e.To;
                return f.sharedMesh;
            }
            var moving = new HashSet<MeshFilter>(organBlends.SelectMany(b => b.Entries).Select(e => e.Filter));
            // The domed skin, for the depth under the skin in the final shape.
            Vec3[] skinDomed = new Vec3[skinRest.VertexCount];
            for (int i = 0; i < skinDomed.Length; i++)
            {
                Vec3 p = skinRest.Positions[i];
                skinDomed[i] = p + dome.Displacement(p, depthSpace.Sample(skinDepth, p));
            }
            float[] domedDepth = SurfaceDistance(depthSpace, skinDomed, skinRest.Triangles);
            Vector3 u = umbilicusDomed;
            var s = VoxelSpace.Around(new Vec3(-0.18f, 0.745f, u.z - 0.03f), new Vec3(0.18f, 1.20f, 0.02f), LapVoxel, 1);
            var wall = new bool[s.Count];
            var organ = new bool[s.Count];
            var label = new int[s.Count];
            for (int i = 0; i < label.Length; i++) label[i] = -1;
            var looks = new List<string>();
            int wallParts = 0, organParts = 0, odd = 0;
            for (int k = 0; k < parts.Count; k++)
            {
                var (part, go) = parts[k];
                if (part.Look == "Hair") continue;
                Mesh m = FinalMesh(go);
                Vector3[] vs = m.vertices;
                var pos = new Vec3[vs.Length];
                for (int i = 0; i < vs.Length; i++) pos[i] = CoreConvert.ToVec3(vs[i]);
                if (!MeshVoxels.Overlaps(pos, s)) continue;
                int[] tris = m.triangles;
                // The peritoneum covers the vessels and ducts of the hepatoduodenal ligament (LapCovered) and the flat fat
                // sheets the operation does not move (LapCoveredSheet).
                bool isOrgan = LapIsOrganOrMoved(part) && !LapCovered(part) && !(LapCoveredSheet(part) && !moving.Contains(go.GetComponent<MeshFilter>()));
                MeshVoxels.MarkInside(pos, tris, s, isOrgan ? organ : wall, isOrgan ? null : label, k, out int oc);
                MeshVoxels.MarkSurface(pos, tris, s, isOrgan ? organ : wall, isOrgan ? null : label, k);
                odd += oc;
                if (isOrgan) organParts++; else wallParts++;
            }
            // The soft bodies move: they do not block the cavity, the lining runs on under them and keeps clear of them.
            var softVox = new bool[s.Count];
            foreach (MeshData m in softRest)
            {
                MeshVoxels.MarkInside(m.Positions, m.Triangles, s, softVox, null, 0, out _);
                MeshVoxels.MarkSurface(m.Positions, m.Triangles, s, softVox, null, 0);
            }
            // -surgeo-lining-uncover-mm R (default off; LiningUncover.cs): the covered structures near the soft bodies are organs for the lining
            HashSet<int> uncovered = LiningUncover(s, wall, organ, label, softVox, parts, k => LapIsOrganOrMoved(parts[k].part) &&
                (LapCovered(parts[k].part) || (LapCoveredSheet(parts[k].part) && !moving.Contains(parts[k].go.GetComponent<MeshFilter>()))));
            bool[] deepVox = null;
            if (s_LiningDeepReach > 0f && s_SoftDeepRest != null && s_SoftDeepRest.Count > 0)
            {
                deepVox = new bool[s.Count];
                foreach (MeshData m in s_SoftDeepRest)
                {
                    MeshVoxels.MarkInside(m.Positions, m.Triangles, s, deepVox, null, 0, out _);
                    MeshVoxels.MarkSurface(m.Positions, m.Triangles, s, deepVox, null, 0);
                }
            }
            bool Allowed(Vec3 p)
            {
                if (depthSpace.Sample(domedDepth, p) < LapMinWall) return false;
                float ax = Mathf.Abs(p.x);
                // Below the inguinal line (pubic tubercle to the anterior superior iliac spine) and in front: the thigh.
                float yIng = 0.795f + Mathf.Max(0f, ax - 0.025f) * (0.11f / 0.09f);
                return !(ax > 0.025f && p.y < yIng && p.z < -0.09f);
            }
            var seeds = seedPoints.Select(sp => CoreConvert.ToVec3(sp)).ToList();
            var settings = new CavityLiningSettings();
            settings.ClosedEnvelope = Array.IndexOf(Environment.GetCommandLineArgs(), "-surgeo-lining-closed") >= 0;
            settings.SoftOpenReach = s_LiningSoftReach;
            // The lining as it was, through the soft bodies where wall parts overlap them (to compare).
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-surgeo-lining-through-soft") >= 0) settings.SoftOpensWall = false;
            {
                string[] a = Environment.GetCommandLineArgs();
                int at = Array.IndexOf(a, "-surgeo-lining-soft-reach-mm");
                if (at >= 0 && at + 1 < a.Length && float.TryParse(a[at + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float mm)) settings.SoftOpenReach = mm * 0.001f;
            }
            // The vessels in the wall keep the lining over them where it opens round the soft bodies: the cystic duct and
            // artery run along the portal vein and hepatic artery, and the 8 mm opening showed them bare and purple (mv1).
            bool KeepCover(int k) => k >= 0 && k < parts.Count && (parts[k].part.Look == "Artery" || parts[k].part.Look == "Vein" || parts[k].part.Look == "Bile") && (uncovered == null || !uncovered.Contains(k));
            // Round the deep soft bodies only the veins keep their cover (the hepatic artery and the bile ducts may show).
            bool KeepCoverDeep(int k) => k >= 0 && k < parts.Count && parts[k].part.Look == "Vein" && (uncovered == null || !uncovered.Contains(k));
            settings.SoftDeepReach = s_LiningDeepReach;
            CavityLiningResult res = CavityLining.Build(s, wall, label, organ, seeds, settings, Allowed, softVox, KeepCover, deepVox, KeepCoverDeep);
            if (deepVox != null) Debug.Log("Surgeo: lining opened round the deep soft bodies, " + (s_LiningDeepReach * 1000f).ToString("0") + " mm: " + res.DeepOpened + " voxels.");
            note = wallParts + " wall parts, " + organParts + " organ parts and " + softRest.Count + " soft bodies in " + s.Nx + " x " + s.Ny + " x " + s.Nz + " voxels of " + (LapVoxel * 1000f).ToString("0.0") + " mm (" + odd + " columns with an odd crossing count): " + res.Note;
            if (res.Mesh == null) return null;

            // Vertex colours: what lies under the lining (the look of the nearest wall part), for the shader's tint.
            MeshData lm = res.Mesh;
            if (!string.IsNullOrEmpty(exportObj))
            {
                try
                {
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(exportObj));
                    var sb = new System.Text.StringBuilder(lm.VertexCount * 40);
                    var ci = System.Globalization.CultureInfo.InvariantCulture;
                    foreach (Vec3 p in lm.Positions) sb.Append("v ").Append(p.x.ToString("F5", ci)).Append(' ').Append(p.y.ToString("F5", ci)).Append(' ').Append(p.z.ToString("F5", ci)).Append('\n');
                    for (int t = 0; t + 2 < lm.Triangles.Length; t += 3) sb.Append("f ").Append(lm.Triangles[t] + 1).Append(' ').Append(lm.Triangles[t + 1] + 1).Append(' ').Append(lm.Triangles[t + 2] + 1).Append('\n');
                    System.IO.File.WriteAllText(exportObj, sb.ToString());
                    note += ", written to " + exportObj;
                }
                catch (Exception e) { Debug.LogWarning("Surgeo: the lining OBJ could not be written: " + e.Message); }
            }
            var colors = new Color32[lm.VertexCount];
            for (int i = 0; i < colors.Length; i++)
            {
                int l = res.VertexLabel[i];
                string look = l >= 0 && l < parts.Count ? parts[l].part.Look : "";
                float depth = res.VertexDepth[i];
                colors[i] = LiningTint(look, depth);
            }
            // The flat shape: the dome taken back off (fixed point: q = p - D(q)).
            var flat = new Vector3[lm.VertexCount];
            var domed = new Vector3[lm.VertexCount];
            for (int i = 0; i < flat.Length; i++)
            {
                Vec3 p = lm.Positions[i], q = p;
                for (int it = 0; it < 6; it++) q = p - dome.Displacement(q, depthSpace.Sample(skinDepth, q));
                flat[i] = CoreConvert.ToVector3(q);
                domed[i] = CoreConvert.ToVector3(p);
            }
            if (s_LiningFlatClear > 0f && softRest != null && softRest.Count > 0) note += ", " + FlatClearsSoft(flat, domed, softRest, s_LiningFlatClear);
            Mesh toMesh = LiningMesh(domed, lm.Triangles, colors, "PeritonealLining");
            Mesh fromMesh = LiningMesh(flat, lm.Triangles, colors, "PeritonealLining_Flat");
            toMesh = SurgeoEditorUtil.SaveMeshAsset(toMesh, Folder, "PeritonealLining");
            fromMesh = SurgeoEditorUtil.SaveMeshAsset(fromMesh, Folder, "PeritonealLining_Flat");
            var go2 = new GameObject("Parietal peritoneum (lining of the cavity)");
            go2.transform.SetParent(parent, false);
            var filter = go2.AddComponent<MeshFilter>();
            filter.sharedMesh = toMesh;
            var renderer = go2.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = PeritoneumMaterial();
            MakeBlendable(go2);
            insufflation.Entries.Add(new MeshBlend.Entry { Filter = filter, From = fromMesh, To = toMesh });
            insufflation.ShowFrom.Add(renderer);
            note += ", in " + clock.ElapsedMilliseconds + " ms";
            return go2;
        }

        static Mesh LiningMesh(Vector3[] v, int[] tris, Color32[] colors, string name)
        {
            var m = new Mesh { name = name, indexFormat = IndexFormat.UInt32 };
            m.vertices = v;
            m.triangles = tris;
            m.colors32 = colors;
            m.RecalculateNormals();
            m.RecalculateBounds();
            return m;
        }

        /// <summary>
        /// The tint of the lining from what lies under it, as a multiplier of the peritoneum's colour (rgb, 1 keeps it;
        /// the shader's _SurgeoTint) and how strongly it shows through (a: less where it lies deeper under the lining).
        /// The thin parietal peritoneum lets the colour of muscle (pink red), vessels (red, blue), fat (yellow) and bone
        /// (white) through.
        /// </summary>
        static Color32 LiningTint(string look, float depth)
        {
            Color c;
            switch (look)
            {
                case "Muscle": c = new Color(1.0f, 0.70f, 0.66f); break;
                case "Artery": c = new Color(1.0f, 0.55f, 0.52f); break;
                case "Vein": c = new Color(0.62f, 0.55f, 0.78f); break;
                case "Fat": c = new Color(1.0f, 0.95f, 0.70f); break;
                case "Bile": c = new Color(0.90f, 0.95f, 0.72f); break;
                case "Gland": c = new Color(1.0f, 0.90f, 0.74f); break;
                case "Bone": c = new Color(1.0f, 1.0f, 0.95f); break;
                case "Kidney": c = new Color(0.85f, 0.55f, 0.50f); break;
                case "Mucosa": c = new Color(1.0f, 0.85f, 0.80f); break;
                case "Tendon": c = new Color(1.0f, 0.97f, 0.93f); break;
                default: c = Color.white; break;
            }
            float strength = Mathf.Clamp01(1f - (depth - 0.004f) / 0.012f);
            return new Color(c.r, c.g, c.b, strength);
        }

        /// <summary>
        /// The parietal peritoneum: the bowel's serosa look (wet, pink, fine vessels) a little paler, with the vertex tint
        /// on (the colour of what lies under the lining, LiningTint).
        /// </summary>
        static Material PeritoneumMaterial()
        {
            Material serosa = TissueMaterialLibrary.ForTissue("Bowel");
            string path = Folder + "/Peritoneum.mat";
            var m = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (m == null)
            {
                m = new Material(serosa) { name = "Peritoneum" };
                AssetDatabase.CreateAsset(m, path);
            }
            else m.CopyPropertiesFromMaterial(serosa);
            if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", new Color(1.0f, 0.93f, 0.9f));
            if (m.HasProperty("_SurgeoTint")) m.SetVector("_SurgeoTint", new Vector4(1f, 1f, 0f, 0f));
            // The parietal peritoneum shows a sparse net of small vessels (wider apart than on fat).
            if (m.HasProperty("_SurgeoVessels")) m.SetVector("_SurgeoVessels", new Vector4(0.6f, 30f, 0.00045f, 2.3f));
            EditorUtility.SetDirty(m);
            return m;
        }

        /// <summary>
        /// The 30 degree laparoscope (10 mm): camera head, light post, shaft 33 cm, lens at the tip; the camera's
        /// Endoscope (round mask ring, scope lamp, scope volume on its own layer).
        /// </summary>
        static Endoscope BuildEndoscope(Camera camera, DesktopViewController view, Transform patient, out Transform scope)
        {
            Material steel = TissueMaterialLibrary.InstrumentSteel();
            Material head = TissueMaterialLibrary.Room("LampHousing");
            Material rubber = TissueMaterialLibrary.Room("Rubber");
            var root = new GameObject("Laparoscope 30 deg 10 mm");
            scope = root.transform;
            const float shaftLength = 0.31f, shaftStart = 0.06f, radius = 0.005f;
            // Shaft along +z from shaftStart to the tip.
            Part(PrimitiveType.Cylinder, scope, "Shaft", new Vector3(0f, 0f, shaftStart + shaftLength * 0.5f), Quaternion.Euler(90f, 0f, 0f), new Vector3(2f * radius, shaftLength * 0.5f, 2f * radius), steel);
            Part(PrimitiveType.Cylinder, scope, "Eyepiece", new Vector3(0f, 0f, shaftStart - 0.012f), Quaternion.Euler(90f, 0f, 0f), new Vector3(0.022f, 0.012f, 0.022f), steel);
            Part(PrimitiveType.Cylinder, scope, "Light post", new Vector3(0f, 0.018f, shaftStart + 0.008f), Quaternion.identity, new Vector3(0.008f, 0.012f, 0.008f), steel);
            Part(PrimitiveType.Cylinder, scope, "Camera head", new Vector3(0f, 0f, shaftStart - 0.045f), Quaternion.Euler(90f, 0f, 0f), new Vector3(0.034f, 0.03f, 0.034f), head);
            Part(PrimitiveType.Cylinder, scope, "Camera cable", new Vector3(0f, 0f, shaftStart - 0.12f), Quaternion.Euler(90f, 0f, 0f), new Vector3(0.008f, 0.06f, 0.008f), rubber);
            foreach (Collider c in root.GetComponentsInChildren<Collider>()) UnityEngine.Object.DestroyImmediate(c);
            var tip = new GameObject("Lens").transform;
            tip.SetParent(scope, false);
            tip.localPosition = new Vector3(0f, 0f, shaftStart + shaftLength);
            tip.localRotation = Quaternion.identity;

            var endoscope = camera.gameObject.AddComponent<Endoscope>();
            endoscope.Tip = tip;
            endoscope.ViewAngle = 30f;
            endoscope.Camera = camera;
            endoscope.Orbit = view;
            endoscope.Horizon = patient;
            // The front of the body (catalog -Z) is up in the picture.
            endoscope.HorizonUpLocal = new Vector3(0f, 0f, -1f);

            // The lamp: a wide spot on the lens axis, small source (2 mm light guide), crisp shadows.
            var lampGo = new GameObject("Scope Lamp");
            lampGo.transform.SetParent(camera.transform, false);
            var lamp = lampGo.AddComponent<Light>();
            lamp.type = LightType.Spot;
            lamp.spotAngle = 120f;
            lamp.innerSpotAngle = 50f;
            lamp.range = 0.6f;
            lamp.useColorTemperature = true;
            lamp.colorTemperature = 5600f;
            lamp.color = Color.white;
            lamp.shadows = LightShadows.Soft;
            lamp.shadowNearPlane = 0.002f;
            lamp.lightmapBakeType = LightmapBakeType.Realtime;
            var keep = SurgeoHdrpLight.Keep(lamp, EndoscopeSetup.ScopeLampCandela);
            keep.ShapeRadius = 0.002f;
            keep.InnerSpotPercent = 40f;
            lamp.enabled = false;
            endoscope.Lamp = lamp;

            // The round field: a black ring at the near plane (no shadows, not in the ray tracing structure).
            var maskGo = new GameObject("Scope Mask");
            maskGo.AddComponent<MeshFilter>().sharedMesh = SurgeoEditorUtil.SaveMeshAsset(Endoscope.RingMesh(), Folder, "EndoscopeMaskRing");
            var mr = maskGo.AddComponent<MeshRenderer>();
            mr.sharedMaterial = EndoscopeSetup.MaskMaterial(Folder);
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
            mr.rayTracingMode = UnityEngine.Experimental.Rendering.RayTracingMode.Off;
            maskGo.SetActive(false);
            endoscope.Mask = maskGo.transform;

            if (SurgeoHdrpSetup.IsActive)
            {
                int layer = LayerMask.NameToLayer(EndoscopeSetup.ScopeVolumeLayer);
                var volGo = new GameObject("Scope Volume");
                if (layer >= 0) volGo.layer = layer;
                var vol = volGo.AddComponent<Volume>();
                vol.isGlobal = true;
                vol.priority = 100f;
                vol.sharedProfile = EndoscopeSetup.ScopeProfile(Folder + "/Scope_Volume.asset");
                var hd = camera.gameObject.AddComponent<EndoscopeHdrp>();
                hd.RoomVolumes = 1;
                hd.ScopeVolumes = layer >= 0 ? (1 | (1 << layer)) : 1;
            }
            return endoscope;
        }
    }
}
