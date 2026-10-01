using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Processing;
using Surgeo.Editor;
using Surgeo.Runtime;
// UnityEngine also declares a SimulationMode (Physics.simulationMode); the alias keeps the Surgeo enum unambiguous.
using SimulationMode = Surgeo.Core.Deformable.SimulationMode;

namespace Surgeo.Tests
{
    /// <summary>
    /// EditMode tests of the editor tools. They work in a temporary folder under Assets that is deleted afterwards:
    /// the preset library creates the thirteen preset assets, the builder turns a procedural mesh into a prefab with a
    /// generated asset, the validator finds the defects of the broken scan and its fixes remove them, the importer
    /// reads sidecars, the layer setup adds the layers the hands need, and the validation scene builder generates
    /// shapes as soft bodies with saved assets.
    /// </summary>
    public class EditorToolTests
    {
        private const string TempFolder = "Assets/SurgeoTestTemp";

        [SetUp]
        public void SetUp()
        {
            SoftBodyImporter.Enabled = false;
            SurgeoEditorUtil.EnsureFolder(TempFolder);
        }

        [TearDown]
        public void TearDown()
        {
            SoftBodyImporter.Enabled = true;
            if (AssetDatabase.IsValidFolder(TempFolder)) AssetDatabase.DeleteAsset(TempFolder);
            AssetDatabase.SaveAssets();
        }

        [Test]
        public void MaterialPresetLibraryCreatesEveryPresetOnce()
        {
            string folder = TempFolder + "/Presets";
            List<SoftBodyMaterialPreset> created = MaterialPresetLibrary.CreateAll(folder);
            Assert.AreEqual(MaterialPresetData.PresetNames.Length, created.Count);
            Assert.AreEqual(13, created.Count, "thirteen presets");
            for (int i = 0; i < created.Count; i++)
            {
                Assert.IsNotNull(created[i], MaterialPresetData.PresetNames[i]);
                Assert.AreEqual(MaterialPresetData.PresetNames[i], created[i].Data.Name);
                Assert.IsTrue(AssetDatabase.Contains(created[i]), "saved as an asset");
            }
            // Second run reuses the assets (hand edits survive).
            created[0].Data.Damping = 0.42f;
            EditorUtility.SetDirty(created[0]);
            List<SoftBodyMaterialPreset> again = MaterialPresetLibrary.CreateAll(folder);
            Assert.AreSame(created[0], again[0]);
            Assert.AreEqual(0.42f, again[0].Data.Damping, 1e-6f);
            Assert.AreEqual(13, MaterialPresetLibrary.DeleteAll(folder));
        }

        [Test]
        public void BuilderCreatesPrefabWithGeneratedAsset()
        {
            MeshData data = ProceduralMeshes.IcoSphere(0.08f, 2, "builderSphere");
            Mesh mesh = CoreConvert.ToUnityMesh(data);
            var request = new SoftBodyBuildRequest { PresetName = "Rubber", Quality = QualityPreset.QuestLow, Mode = SimulationMode.Surface, Resolution = ResolutionPreset.Low, OutputFolder = TempFolder, Name = "BuiltSphere" };
            GameObject prefab = SoftBodyBuilderWindow.Build(mesh, null, request, null, out BuildReport report);
            Assert.IsTrue(report.Success, report.Summary());
            Assert.IsNotNull(prefab, "prefab created");
            Assert.AreEqual(TempFolder + "/BuiltSphere.prefab", AssetDatabase.GetAssetPath(prefab));

            var body = prefab.GetComponent<SoftBodyObject>();
            Assert.IsNotNull(body);
            Assert.IsNotNull(prefab.GetComponent<CuttableObject>());
            Assert.IsNotNull(prefab.GetComponent<MeshFilter>().sharedMesh, "mesh reference kept");
            Assert.IsTrue(AssetDatabase.Contains(prefab.GetComponent<MeshFilter>().sharedMesh), "procedural mesh saved as an asset");
            Assert.IsNotNull(body.Asset);
            Assert.IsTrue(AssetDatabase.Contains(body.Asset), "SoftBodyAsset saved beside the prefab");
            Assert.IsTrue(body.Asset.HasData);
            Assert.Greater(body.Asset.ParticleCount, 0);
            Assert.AreEqual(SimulationMode.Surface, body.Asset.Mode);
            Assert.IsNotNull(body.MaterialPreset);
            Assert.AreEqual("Rubber", body.MaterialPreset.Data.Name);
            Assert.Greater(prefab.GetComponent<MeshRenderer>().sharedMaterials.Length, 0);
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<SoftBodyAsset>(TempFolder + "/BuiltSphere_SoftBody.asset"));
        }

        [Test]
        public void ValidatorFindsDefectsAndFixesRemoveThem()
        {
            MeshData broken = ProceduralMeshes.BrokenScan();
            var settings = new BuildSettings();
            ValidationResult before = PhysicsModelValidatorWindow.Validate(broken, settings);
            Assert.Greater(before.Issues.Count, 0, "the broken scan has findings");
            Assert.IsTrue(PhysicsModelValidatorWindow.HasAnyFix(before), "some findings offer a fix");
            bool hadDuplicates = before.Has(ValidationCode.DuplicateVertices);
            bool hadDegenerate = before.Has(ValidationCode.DegenerateTriangles);
            Assert.IsTrue(hadDuplicates || hadDegenerate, "duplicates or degenerate triangles are detected");

            var log = new List<string>();
            MeshData repaired = PhysicsModelValidatorWindow.ApplyAllFixes(broken, settings, before, log);
            Assert.AreNotSame(broken, repaired, "fixes return a new mesh");
            Assert.Greater(log.Count, 0);
            ValidationResult after = PhysicsModelValidatorWindow.Validate(repaired, settings);
            if (hadDuplicates) Assert.IsFalse(after.Has(ValidationCode.DuplicateVertices), "duplicates welded");
            if (hadDegenerate) Assert.IsFalse(after.Has(ValidationCode.DegenerateTriangles), "degenerate triangles removed");
            Assert.LessOrEqual(after.Issues.Count, before.Issues.Count);
            Assert.IsTrue(repaired.ValidateIndices(out string error), error);
            Assert.AreEqual(ProceduralMeshes.BrokenScan().TriangleCount, broken.TriangleCount, "the source mesh was not modified");
            Assert.IsNull(PhysicsModelValidatorWindow.ApplyFix(broken, "NoSuchFix", settings, out _), "unknown fixes are refused");
        }

        [Test]
        public void ImporterSidecarParsesAndDefaults()
        {
            SoftBodyImportSettings parsed = SoftBodyImportSettings.Parse("{ \"preset\": \"Liver\", \"mode\": \"volume\", \"quality\": \"QuestHigh\", \"cuttable\": false, \"maxParticles\": 1234 }");
            SoftBodyBuildRequest request = parsed.ToRequest();
            Assert.AreEqual("Liver", request.PresetName);
            Assert.AreEqual(SimulationMode.Volume, request.Mode, "enum names are case insensitive");
            Assert.AreEqual(QualityPreset.QuestHigh, request.Quality);
            Assert.AreEqual(ResolutionPreset.Medium, request.Resolution, "missing fields keep their defaults");
            Assert.IsFalse(request.Cuttable);
            Assert.AreEqual(1234, request.MaxParticles);

            SoftBodyBuildRequest empty = SoftBodyImportSettings.Parse("{}").ToRequest();
            Assert.AreEqual("GenericSoft", empty.PresetName);
            Assert.AreEqual(SimulationMode.Auto, empty.Mode);
            Assert.IsTrue(empty.Cuttable);

            Assert.AreEqual("Assets/Models/liver.surgeo.json", SoftBodyImporter.SidecarPathFor("Assets/Models/liver.obj"));
            Assert.AreEqual("Assets/Models/liver.obj.surgeo.json", SoftBodyImporter.AlternativeSidecarPathFor("Assets/Models/liver.obj"));
            Assert.IsTrue(SoftBodyImporter.IsModelPath("a/b.FBX"));
            Assert.IsFalse(SoftBodyImporter.IsModelPath("a/b.png"));

            string modelPath = TempFolder + "/fake.obj";
            File.WriteAllText(modelPath, "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
            string sidecar = SoftBodyImporter.WriteSidecar(modelPath, new SoftBodyImportSettings { preset = "Fat" });
            Assert.IsTrue(File.Exists(sidecar));
            SoftBodyImportSettings read = SoftBodyImporter.ReadSidecar(modelPath);
            Assert.IsNotNull(read);
            Assert.AreEqual("Fat", read.preset);
            Assert.IsTrue(SoftBodyImporter.IsOptedIn(modelPath), "a model with a sidecar is opted in");
            File.Delete(sidecar);
            File.Delete(modelPath);
        }

        [Test]
        public void LayerSetupAddsTheHandLayers()
        {
            foreach (string layer in SurgeoLayerSetup.RequiredLayers)
            {
                SurgeoLayerSetup.TryAddLayer(layer);
                Assert.IsTrue(SurgeoLayerSetup.HasLayer(layer), layer + " exists after setup");
            }
            Assert.IsTrue(SurgeoLayerSetup.IsSetUp());
            Assert.IsFalse(SurgeoLayerSetup.TryAddLayer(SurgeoLayerSetup.PhysicsHandLayer), "adding twice is a no op");
            Assert.GreaterOrEqual(LayerMask.NameToLayer(SurgeoLayerSetup.PhysicsHandLayer), 8, "user layer slot");
        }

        [Test]
        public void ValidationShapesBecomeGeneratedSoftBodies()
        {
            Material material = SurgeoEditorUtil.CreateDefaultMaterial("TestBody", Color.white, TempFolder);
            var created = new List<GameObject>();
            try
            {
                foreach (string name in new[] { "closedSurface", "cloth" })
                {
                    SoftBodyObject body = ValidationSceneBuilder.BuildShape(name, TempFolder, QualityPreset.QuestLow, ResolutionPreset.Low, material, new Vector3(0f, 1f, 0f));
                    Assert.IsNotNull(body, name);
                    created.Add(body.gameObject);
                    Assert.IsNotNull(body.Asset, name + " asset");
                    Assert.IsTrue(body.Asset.HasData, name + " generated");
                    Assert.IsTrue(AssetDatabase.Contains(body.Asset), name + " asset saved");
                    Assert.IsNotNull(body.GetComponent<CuttableObject>());
                    Assert.IsNotNull(body.GetComponent<SoftBodyDebugDrawer>());
                    Assert.IsTrue(AssetDatabase.Contains(body.GetComponent<MeshFilter>().sharedMesh), name + " mesh saved");
                }
                Assert.AreEqual(ProceduralMeshes.ValidationSetNames.Length, 13);
                Assert.AreEqual(13, ValidationSceneBuilder.PresetByShape.Count, "a preset for every shape");
            }
            finally
            {
                for (int i = 0; i < created.Count; i++) Object.DestroyImmediate(created[i]);
            }
        }

        [Test]
        public void PatientToSceneMapsBodyAxesToTheTable()
        {
            // Body vertical (z, mm) lies along the table (x, m); the anterior side faces up; the patient's left (+x, mm)
            // goes to Unity -z, the left side of a supine patient with the head at +x in Unity's left handed axes.
            // BodyParts3D (anterior -y) is right handed, so its transform has determinant -1 (ApplyToScene then
            // reverses the triangles); a left handed source (anterior +y) keeps determinant +1.
            Transform3 negative = SurgeryDemoSceneBuilder.PatientToScene(Vec3.Zero, true);
            Vec3 up = negative.TransformVector(new Vec3(0f, -1000f, 0f));
            Vec3 along = negative.TransformVector(new Vec3(0f, 0f, 1000f));
            Vec3 left = negative.TransformVector(new Vec3(1000f, 0f, 0f));
            Assert.AreEqual(0f, Vec3.Distance(up, new Vec3(0f, 1f, 0f)), 1e-5f, "anterior (-y, mm) becomes +y (m)");
            Assert.AreEqual(0f, Vec3.Distance(along, new Vec3(1f, 0f, 0f)), 1e-5f, "body vertical becomes table x");
            Assert.AreEqual(0f, Vec3.Distance(left, new Vec3(0f, 0f, -1f)), 1e-5f, "patient's left becomes -z");
            Assert.Less(negative.Linear.Determinant, 0f, "right handed source: handedness change");
            Transform3 positive = SurgeryDemoSceneBuilder.PatientToScene(new Vec3(10f, 20f, 30f), false);
            Assert.Greater(positive.Linear.Determinant, 0f);
            Assert.AreEqual(0f, positive.TransformPoint(new Vec3(10f, 20f, 30f)).Length, 1e-6f, "the origin maps to zero");
            Vec3 up2 = positive.TransformVector(new Vec3(0f, 1000f, 0f));
            Assert.AreEqual(0f, Vec3.Distance(up2, new Vec3(0f, 1f, 0f)), 1e-5f);
            Vec3 left2 = positive.TransformVector(new Vec3(1000f, 0f, 0f));
            Assert.AreEqual(0f, Vec3.Distance(left2, new Vec3(0f, 0f, -1f)), 1e-5f);

            // ApplyToScene keeps a closed mesh outward: a triangle seen from outside keeps its outward normal.
            var tri = new MeshData { Positions = new[] { new Vec3(0f, 0f, 0f), new Vec3(1000f, 0f, 0f), new Vec3(0f, 1000f, 0f) }, Triangles = new[] { 0, 1, 2 } };
            Vec3 before = Vec3.Cross(tri.Positions[1] - tri.Positions[0], tri.Positions[2] - tri.Positions[0]); // +z (superior) in the source
            SurgeryDemoSceneBuilder.ApplyToScene(tri, negative);
            Vec3 after = Vec3.Cross(tri.Positions[tri.Triangles[1]] - tri.Positions[tri.Triangles[0]], tri.Positions[tri.Triangles[2]] - tri.Positions[tri.Triangles[0]]);
            Vec3 expected = negative.TransformVector(before).Normalized;
            // A mirroring map alone turns the winding normal inward; with the triangle order reversed it points along the
            // mapped outward direction again (Unity treats faces whose winding normal points at the viewer as front faces).
            Assert.Greater(Vec3.Dot(after.Normalized, expected), 0.99f, "faces stay outward after the handedness change");
        }
    }
}
