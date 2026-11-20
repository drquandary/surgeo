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
using SimulationMode = Surgeo.Core.Deformable.SimulationMode;

namespace Surgeo.Editor.BodyParts3D
{
    public static partial class FullBodySurgerySceneBuilder
    {
        /// <summary>
        /// The laparoscopic appendectomy: three ports (umbilicus 12 mm for the scope, left lower quadrant 12 mm,
        /// suprapubic 5 mm); the table tilted head down and left side down (the small bowel slides out of the right lower
        /// quadrant); the appendix (hollow organ wall), the mesoappendix (a fold of fat, pinned at its root and following
        /// the appendix) and the terminal ileum as soft bodies; the surgeon <see cref="LapSurgeon"/>.
        /// </summary>
        public sealed class LapAppendectomyCase : LapCase
        {
            public override string Key => "appendectomy";
            public override string Title => "Laparoscopic appendectomy";
            public override string ScenePath => PatientSource.ScenePath(LapScenePath);
            public override string AssetFolder => PatientSource.AssetFolder(LapAssetFolder);
            public override string LoggerName => "fullbody_lap_appendectomy";
            public override string Instructions =>
                "Laparoscopic appendectomy on the full body patient (all BodyParts3D parts on the table). P plays the operation, Backspace resets.\n" +
                "V switches between the room and the laparoscope's picture. F1 surgeon, F2 abdomen, F3 full body, F4 room; F5 to F7 scope views.\n" +
                "Simulated: the appendix wall (a hollow organ), the mesoappendix and the terminal ileum. The abdominal wall rises as the abdomen fills with gas, the small bowel slides out of the right lower quadrant when the table tilts, and the lining of the cavity (peritoneum) covers the wall and the retroperitoneum.";

            /// <summary>
            /// The appendix, the mesoappendix and the terminal ileum are soft bodies; the appendicular artery runs inside
            /// the mesoappendix's fat (BodyParts3D has it bare, a pale cord over the fat), so it goes with the fold.
            /// </summary>
            public override IEnumerable<string> NotStatic => new[] { AppendixId, MesoappendixId, AppendicularArteryId }.Concat(IleumIds);

            public const string AppendicularArteryId = "FJ3410";
            public override OrganSlide Tilt => LapSlide();

            /// <summary>
            /// The small bowel slides away with the tilt, but not where the ileum is held at the caecum: no slide within 3 cm
            /// of the ileocaecal junction, all of it from 9 cm on (the static terminal ileum slid 5 cm into the
            /// mesoappendix and away from the soft ileum it goes on into, l48).
            /// </summary>
            public override OrganSlide TiltFor(LapContext x)
            {
                OrganSlide s = LapSlide();
                BodyPartEntry icj = x.Catalog.Find(IleocaecalJunctionId);
                if (icj?.Mesh != null)
                {
                    s.Anchor = CoreConvert.ToVec3(icj.Mesh.bounds.center);
                    s.AnchorNone = 0.03f;
                    s.AnchorFull = 0.09f;
                    // -surgeo-lap-app-anchor-mm NONE,FULL: the ramp narrower. With the small bowel in the particle world the
                    // proximal ileum's loop FJ2596, about 5 cm from the junction and 5 cm in front of the appendix on the
                    // scope's line, slid a quarter of the 5 cm (13 mm) and hid the target in every aimed frame of steps 9 to
                    // 11 (w8app's scope sight: 453 of 453, then 436 and 1,044). Opt in until it wins its A/B.
                    string[] args = Environment.GetCommandLineArgs();
                    int at = Array.IndexOf(args, "-surgeo-lap-app-anchor-mm");
                    if (at >= 0 && at + 1 < args.Length)
                    {
                        string[] two = args[at + 1].Split(',');
                        var ci = System.Globalization.CultureInfo.InvariantCulture;
                        if (two.Length == 2 && float.TryParse(two[0], System.Globalization.NumberStyles.Float, ci, out float none) && float.TryParse(two[1], System.Globalization.NumberStyles.Float, ci, out float full) && full > none && none >= 0f)
                        {
                            s.AnchorNone = none * 0.001f; s.AnchorFull = full * 0.001f;
                            Debug.Log("Surgeo: the tilt's slide leaves the ileocaecal junction: none within " + none + " mm, all from " + full + " mm (-surgeo-lap-app-anchor-mm).");
                        }
                    }
                }
                return s;
            }

            public const string IleocaecalJunctionId = "FJ2599";
            public override bool Tilts(BodyPartEntry p) => LapIsSmallBowel(p);

            // What BuildSoft made, for the ports, the views and the surgeon.
            Vector3 _base, _tip, _centre, _axis, _ileumPoint;
            LayeredTissueBody _appendix, _meso;
            SoftBodyRestSupport _support;
            readonly List<SoftBodyObject> _ileum = new List<SoftBodyObject>();
            Vector3[] _biteLine = Array.Empty<Vector3>();

            public override void BuildSoft(LapContext x)
            {
                BodyPartCatalog catalog = x.Catalog;
                BodyPartEntry appendixEntry = catalog.Find(AppendixId);
                if (appendixEntry?.Mesh == null) { Debug.LogError("Surgeo: the laparoscopic appendectomy needs the appendix (" + AppendixId + ")."); return; }
                MeshData appendix = CoreConvert.ToMeshData(appendixEntry.Mesh, "Appendix");

                // ---- the appendix wall
                EditorUtility.DisplayProgressBar("Surgeo", "The appendix wall", 0.3f);
                MeshData appendixWall = AppendixWallSurface(appendix, AppendixSpacing, out Vec3[] appendixLine, out float[] appendixRadii);
                _base = CoreConvert.ToVector3(appendixLine[0]);
                _tip = CoreConvert.ToVector3(appendixLine[appendixLine.Length - 1]);
                _centre = CoreConvert.ToVector3(appendix.ComputeBounds().Center);
                _axis = (CoreConvert.ToVector3(appendixLine[Mathf.Min(appendixLine.Length - 1, 6)]) - _base).normalized;
                LayeredTissueSpec bowelSpec = LayeredTissueSpec.BowelWall();
                bowelSpec.Layers[0].InPlanePrestretch = 0.97f;
                bowelSpec.Layers[1].InPlanePrestretch = 0.97f;
                Material bowelMat = catalog.MaterialFor(appendixEntry.Look);
                var bowelMats = new Material[bowelSpec.Layers.Count + 2];
                bowelMats[0] = bowelMat;
                for (int i = 0; i < bowelSpec.Layers.Count; i++) bowelMats[1 + i] = TissueMaterialLibrary.ForTissue(bowelSpec.Layers[i].Look);
                bowelMats[bowelMats.Length - 1] = TissueMaterialLibrary.ForTissue("Mucosa");
                ResetBloodLook(bowelMats);
                _appendix = CreateLayered("Appendix (hollow organ wall)", SaveMesh(appendixWall, "AppendixWall_Mesh"), bowelSpec, x.Group(appendixEntry.Look), bowelMats, true);
                _support = _appendix.gameObject.AddComponent<SoftBodyRestSupport>();
                _support.Compliance = 0.05f;
                _appendix.gameObject.AddComponent<TissueBleeding>().SkinReach = 0.2f;
                x.LayeredBodies.Add(_appendix);
                x.MainOrgan = _appendix.GetComponent<SoftBodyObject>();
                x.SoftRest.Add(appendixWall);

                // ---- the terminal ileum
                BuildSettings organSettings = BuildSettings.ForQuality(QualityPreset.QuestHigh);
                organSettings.Resolution = ResolutionPreset.Custom;
                organSettings.TargetSurfaceTriangles = 3000;
                organSettings.MaxParticles = 8000;
                var ileumRest = new List<MeshData>();
                foreach (string id in IleumIds)
                {
                    BodyPartEntry e = catalog.Find(id);
                    if (e?.Mesh == null) continue;
                    EditorUtility.DisplayProgressBar("Surgeo", "Generating " + e.Name, 0.35f);
                    BuildSettings ileumSettings = organSettings.Clone();
                    ileumSettings.VoxelResolution = 18;
                    SoftBodyObject b = CreateBody(e.Mesh, e.Name + " " + e.Id, "GenericSoft", SimulationMode.Volume, ileumSettings, x.Group(e.Look), catalog.MaterialFor(e.Look), false, out BuildReport r);
                    // A soft hold on its rest shape: the grasper can lift the loop out of the way of the appendix. The
                    // ileocaecal junction is held firmer (it is fixed at the caecum: at 0.12 it sagged 19 mm and 7 mm into
                    // the ileum next to it, l48), the ileum a little firmer (it sank 10 mm at its joint).
                    b.gameObject.AddComponent<SoftBodyRestSupport>().Compliance = id == IleocaecalJunctionId ? 0.02f : 0.06f;
                    LogReport(e.Name, r);
                    _ileum.Add(b);
                    x.SoftBodies.Add(b);
                    MeshData rest = CoreConvert.ToMeshData(e.Mesh, e.Id);
                    ileumRest.Add(rest);
                    x.SoftRest.Add(rest);
                }
                // The grasp point on the ileum: the ileum's rest point nearest a little above and in front of the base.
                _ileumPoint = _centre;
                float best = float.MaxValue;
                Vector3 want = _base + new Vector3(0f, 0.012f, -0.02f);
                foreach (MeshData m in ileumRest)
                    foreach (Vec3 p in m.Positions)
                    {
                        float d = (CoreConvert.ToVector3(p) - want).sqrMagnitude;
                        if (d < best) { best = d; _ileumPoint = CoreConvert.ToVector3(p); }
                    }

                // ---- the mesoappendix (in place of the BodyParts3D part): a fold of fat from the appendix up to its root on
                // the mesentery of the terminal ileum, pinned at the root and at the caecum, its free edge following the appendix.
                EditorUtility.DisplayProgressBar("Surgeo", "The mesoappendix", 0.4f);
                MesoSheet.Result mesoSheet = MesoSheet.Build(appendixLine, appendixRadii, new Vec3(0f, 1f, -0.15f).Normalized, MesoHeight, MesoAlong, MesoAcross, 0.2f, new Vec3(0f, 0f, 1f), 0.004f, "Mesoappendix");
                var mesoSpec = new LayeredTissueSpec { Shell = false, PinRim = false, PinBottom = false, AllowThroughCut = true, RefineEdgeLength = 0.0015f, RefineRadius = 0.0015f, ContinueRadius = 0.002f, MinCutAdvance = 0.0008f };
                mesoSpec.Layers.Add(new TissueLayerSpec("Serosa", 0.0005f, 1, "Tendon", "Mucosa"));
                mesoSpec.Layers.Add(new TissueLayerSpec("Fat", 0.003f, 1, "Fat", "Fat"));
                Material mesoFat = catalog.MaterialFor("Fat") ?? TissueMaterialLibrary.ForTissue("Fat");
                var mesoMats = new[] { mesoFat, TissueMaterialLibrary.ForTissue("Mucosa"), mesoFat, mesoFat };
                ResetBloodLook(mesoMats);
                _meso = CreateLayered("Mesoappendix (fat fold)", SaveMesh(mesoSheet.Mesh, "Mesoappendix_Mesh"), mesoSpec, x.Group("Fat"), mesoMats, true);
                var anchors = _meso.gameObject.AddComponent<SheetAnchors>();
                anchors.Sheet = _meso.GetComponent<SoftBodyObject>();
                anchors.Follow = _appendix.GetComponent<SoftBodyObject>();
                anchors.Space = x.Root;
                var pinned = new List<Vector3>();
                var linked = new List<Vector3>();
                for (int i = 0; i < mesoSheet.Mesh.VertexCount; i++)
                {
                    Vec2 st = mesoSheet.Params[i];
                    Vector3 p = CoreConvert.ToVector3(mesoSheet.Mesh.Positions[i]);
                    if (st.y > 0.999f || st.x < 0.001f) pinned.Add(p);
                    else if (st.y < 0.001f) linked.Add(p);
                }
                anchors.Pinned = pinned.ToArray();
                anchors.Linked = linked.ToArray();
                x.SoftRest.Add(mesoSheet.Mesh);
                x.LayeredBodies.Add(_meso);
                // The line of the sealer's bites: a quarter of the way from the appendix to the root, from the tip to the base.
                var biteLine = new List<Vector3>();
                for (int a = MesoAlong; a >= 2; a -= 3) biteLine.Add(CoreConvert.ToVector3(mesoSheet.Mesh.Positions[a * (MesoAcross + 1) + 2]));
                _biteLine = biteLine.ToArray();
                Debug.Log("Surgeo: mesoappendix sheet " + mesoSheet.Mesh.VertexCount + " vertices (" + pinned.Count + " pinned at the root and the caecum, " + linked.Count + " on the appendix), " + biteLine.Count + " points on the bite line; terminal ileum grasp point " + _ileumPoint.ToString("F3") + ".");
            }

            public override IEnumerable<Vector3> CavitySeeds(LapContext x) => new[] { _centre + new Vector3(0f, 0.01f, -0.04f), new Vector3(0f, 0.85f, -0.12f) };

            public override LapPortSpec[] WorkingPorts(LapContext x) => new[]
            {
                // Left lower quadrant, lateral to the rectus; suprapubic midline.
                new LapPortSpec("Left lower port 12 mm", 0.075f, 0.875f, 0.012f) { Incision = 0.013f },
                new LapPortSpec("Suprapubic port 5 mm", 0.0f, 0.835f, 0.005f) { Incision = 0.007f },
            };

            public override Vector3 PortAim(LapContext x) => _centre;

            /// <summary>
            /// The appendix's base (its vertex nearest the ileocaecal junction), its middle and its tip (the vertex farthest
            /// from the base), and the junction (catalog, as built): the loops, the sealer and the scissors work along it.
            /// </summary>
            /// <summary>8 mm: the lining lies behind the mesoappendix (43 % less soft behind the lining than 4 mm).</summary>
            public override float LiningSoftReach => 0.008f;
            /// <summary>The flat lining (gas out) held 2 mm in front of the ileum and the appendix that lie against the wall.</summary>
            public override float LiningFlatClearsSoft => 0.002f;

            public override Vector3[] CorridorTargets(LapContext x)
            {
                var list = new List<Vector3>();
                BodyPartEntry app = x.Catalog.Find(AppendixId), icj = x.Catalog.Find(IleocaecalJunctionId);
                Vector3 junction = icj?.Mesh != null ? icj.Mesh.bounds.center : Vector3.zero;
                if (icj?.Mesh != null) list.Add(junction);
                if (app?.Mesh != null)
                {
                    Vector3[] v = app.Mesh.vertices;
                    Vector3 centre = app.Mesh.bounds.center, from = icj?.Mesh != null ? junction : centre;
                    Vector3 baseP = centre, tipP = centre;
                    float near = float.MaxValue, far = -1f;
                    foreach (Vector3 p in v) { float d = (p - from).sqrMagnitude; if (d < near) { near = d; baseP = p; } }
                    foreach (Vector3 p in v) { float d = (p - baseP).sqrMagnitude; if (d > far) { far = d; tipP = p; } }
                    list.Add(baseP); list.Add(centre); list.Add(tipP);
                }
                return list.ToArray();
            }

            public override LapDirector.ScopeShot[] Shots(LapContext x) => new[]
            {
                new LapDirector.ScopeShot { Name = "Right lower quadrant", Target = _base + new Vector3(0.01f, 0.01f, -0.02f), Distance = 0.09f },
                new LapDirector.ScopeShot { Name = "Appendix", Target = _centre + new Vector3(0f, 0f, -0.01f), Distance = 0.06f },
                new LapDirector.ScopeShot { Name = "Pelvis", Target = new Vector3(0f, 0.82f, -0.10f), Distance = 0.10f },
                new LapDirector.ScopeShot { Name = "Left lower port", Target = DomedFront(x.Front, x.Dome, 0.075f, 0.875f) + new Vector3(0f, 0f, 0.03f), Distance = 0.08f },
                new LapDirector.ScopeShot { Name = "Upper abdomen", Target = new Vector3(-0.04f, 1.06f, -0.14f), Distance = 0.10f },
            };

            public override Vector3[] Survey(LapContext x) => new[] { _base + new Vector3(0f, 0f, -0.02f), new Vector3(0f, 0.82f, -0.10f), new Vector3(-0.04f, 1.06f, -0.14f) };

            public override LapSurgeonBase BuildSurgeon(LapContext x, LapSet set, out LapProcedure procedureOut)
            {
                LapInstrument graspL = set.Lay(LapInstrumentFactory.Grasper("Atraumatic grasper (left lower port)"));
                LapInstrument graspR = set.Lay(LapInstrumentFactory.Grasper("Atraumatic grasper (suprapubic port)"));
                LapInstrument maryland = set.Lay(LapInstrumentFactory.Maryland("Maryland dissector"));
                LapInstrument sealer = set.Lay(LapInstrumentFactory.Sealer("Vessel sealer 5 mm"));
                LapInstrument scissors = set.Lay(LapInstrumentFactory.Scissors("Laparoscopic scissors"));
                LapInstrument loopApplier = set.Lay(LapInstrumentFactory.LoopApplier("Endoloop", out Transform loop));
                LapInstrument bag = set.Lay(LapInstrumentFactory.BagIntroducer("Retrieval bag", out Transform pouch));
                LapInstrument suction = set.Lay(LapInstrumentFactory.Suction("Suction irrigation"));
                pouch.gameObject.SetActive(false);

                // Recogniser and piece counter.
                var go = new GameObject("Laparoscopic Surgeon");
                var pieces = go.AddComponent<AppendectomyProcedure>();
                pieces.Appendix = _appendix;
                pieces.LogMarkers = false;
                pieces.enabled = false;
                var procedure = go.AddComponent<LapAppendectomyProcedure>();
                procedure.Appendix = _appendix;
                procedure.Mesoappendix = _meso;
                procedure.Ileum = _ileum.ToArray();
                procedure.Pieces = pieces;
                procedureOut = procedure;

                var surgeon = go.AddComponent<LapSurgeon>();
                surgeon.GrasperLeft = graspL; surgeon.GrasperRight = graspR; surgeon.Maryland = maryland; surgeon.Sealer = sealer;
                surgeon.Scissors = scissors; surgeon.LoopApplier = loopApplier; surgeon.Loop = loop; surgeon.Bag = bag; surgeon.BagPouch = pouch;
                surgeon.Suction = suction;
                surgeon.Appendix = _appendix;
                surgeon.Mesoappendix = _meso;
                surgeon.MesoBiteLine = _biteLine;
                surgeon.AppendixSupport = _support;
                surgeon.Ileum = _ileum.ToArray();
                surgeon.Pieces = pieces;
                surgeon.Procedure = procedure;
                surgeon.AppendixBase = _base;
                surgeon.AppendixTip = _tip;
                surgeon.AppendixCentre = _centre;
                surgeon.AppendixAxis = _axis;
                surgeon.IleumPoint = _ileumPoint;
                return surgeon;
            }
        }
    }
}
