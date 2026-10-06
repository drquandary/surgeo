using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Geometry;
using Surgeo.Editor.BodyParts3D;
using Surgeo.Editor.Rendering;
using UnityEditor;
using UnityEngine;

namespace Surgeo.Tests
{
    /// <summary>
    /// The look of the operating field: the HDRP surface of the tissue looks (skin dry with pores and furrows, moist
    /// tissue with wet film patches over part of it, blood and fluid wet all over, hair without film), the tissue
    /// materials without HDRP's clear coat and the prepped skin with the iodine stain (when the HDRP materials exist),
    /// and the drape window (whole cells around the incision, inside the skin patch) with its folded edge.
    /// </summary>
    public class TissueLookTests
    {
        [Test]
        public void SkinIsDryWithDetailAndMoistTissueHasBrokenFilm()
        {
            HdrpMaterials.SurfaceLook skin = HdrpMaterials.SurfaceFor("Skin", TissueMaterialLibrary.LookFor("Skin"));
            Assert.AreEqual(0f, skin.Wet.x, "no wet film on the skin");
            Assert.Greater(skin.Skin.x, 0f, "pores");
            Assert.Greater(skin.Skin.z, 0f, "furrows");
            Assert.Greater(skin.Skin.w, 0f, "colour variation");

            foreach (string look in new[] { "Bowel", "Mucosa", "Muscle", "Fat", "Liver", "Fascia", "Dermis" })
            {
                TissueMaterialLibrary.TissueLook l = TissueMaterialLibrary.LookFor(look);
                HdrpMaterials.SurfaceLook s = HdrpMaterials.SurfaceFor(look, l);
                Assert.Greater(s.Wet.x, 0.2f, look + ": wet patches");
                Assert.Less(s.Wet.x, 0.95f, look + ": not one smooth layer");
                Assert.Greater(s.Wet.y, s.Smoothness + 0.2f, look + ": the film is clearly smoother than the tissue");
                Assert.Less(s.Smoothness, l.Smoothness, look + ": the base is less smooth than the look (the coat is gone)");
                Assert.Greater(s.Wet.w, 0f, look + ": ripples in the film");
                Assert.AreEqual(0f, s.Skin.x, look + ": no pores");
            }
            Assert.AreEqual(1f, HdrpMaterials.SurfaceFor("Blood", TissueMaterialLibrary.LookFor("Blood")).Wet.x, "blood is wet all over");
            Assert.AreEqual(1f, HdrpMaterials.SurfaceFor("Fluid", TissueMaterialLibrary.LookFor("Fluid")).Wet.x, "fluid is wet all over");
            Assert.AreEqual(0f, HdrpMaterials.SurfaceFor("Hair", TissueMaterialLibrary.LookFor("Hair")).Wet.x, "hair has no film");
        }

        [Test]
        public void SerosalVesselsShowOnFatSerosaAndFasciaNotOnSkin()
        {
            Vector4 fat = HdrpMaterials.VesselsFor("Fat"), bowel = HdrpMaterials.VesselsFor("Bowel"), liver = HdrpMaterials.VesselsFor("Liver");
            Assert.Greater(fat.x, bowel.x, "fat shows its vessels most");
            Assert.Greater(bowel.x, liver.x, "serosa more than a solid organ");
            Assert.AreEqual(0f, HdrpMaterials.VesselsFor("Skin").x, "no serosal vessels on skin");
            Assert.AreEqual(0f, HdrpMaterials.VesselsFor("Bone").x, "nor on bone");
            // Widths of real small serosal vessels: a few tenths of a millimetre; a few per centimetre of surface.
            foreach (Vector4 v in new[] { fat, bowel, liver })
            {
                Assert.That(v.z, Is.InRange(0.0002f, 0.001f), "vessel width (m)");
                Assert.That(v.y, Is.InRange(20f, 80f), "vessels per metre (largest size)");
                Assert.Greater(v.w, 1.5f, "the finer sizes are finer");
            }
            Assert.Greater(HdrpMaterials.VesselColor.x, 10f * HdrpMaterials.VesselColor.y, "vessel colour is red");
        }

        [Test]
        public void TissueMaterialsHaveNoClearCoatAndThePreppedSkinIsStained()
        {
            if (!SurgeoHdrpSetup.IsActive) Assert.Ignore("HDRP is not the active pipeline.");
            var bowel = AssetDatabase.LoadAssetAtPath<Material>(TissueMaterialLibrary.MaterialFolder + "/Tissue_Bowel.mat");
            var skin = AssetDatabase.LoadAssetAtPath<Material>(TissueMaterialLibrary.MaterialFolder + "/Tissue_Skin.mat");
            var prepped = AssetDatabase.LoadAssetAtPath<Material>(TissueMaterialLibrary.MaterialFolder + "/Tissue_SkinPrepped.mat");
            if (bowel == null || skin == null || prepped == null || !bowel.HasProperty("_SurgeoWet")) Assert.Ignore("The HDRP tissue materials have not been made yet (build the full body scene).");
            foreach (Material m in new[] { bowel, skin, prepped })
            {
                Assert.AreEqual(0f, m.GetFloat("_CoatMask"), m.name + ": no clear coat");
                Assert.IsFalse(m.IsKeywordEnabled("_MATERIAL_FEATURE_CLEAR_COAT"), m.name + ": clear coat keyword off");
            }
            Assert.Greater(bowel.GetVector("_SurgeoWet").x, 0.2f, "the bowel has wet film patches");
            Assert.AreEqual(0f, skin.GetVector("_SurgeoPrep").w, "plain skin: no prep stain");
            Vector4 prep = prepped.GetVector("_SurgeoPrep");
            Assert.Greater(prep.w, 0.5f, "the prepped skin carries the stain");
            Assert.Greater(prep.x, prep.y, "orange brown: red passes most");
            Assert.Greater(prep.y, prep.z, "and blue least");
            Assert.AreEqual(skin.GetVector("_SurgeoSkin"), prepped.GetVector("_SurgeoSkin"), "the same skin detail under the stain");
            Assert.Greater(prepped.GetVector("_SurgeoPrepArea").w, 0.05f, "the stain is limited to the operating field");
            Assert.AreEqual(0f, skin.GetVector("_SurgeoPrepArea").w, "plain skin: no area");
        }

        [Test]
        public void DrapeWindowIsWholeCellsAroundTheIncisionInsideThePatch()
        {
            // A flat patch 120 mm (x) by 100 mm (z) in world space, the incision 56 mm along z through its middle.
            MeshData patch = ProceduralMeshes.Plane(0.12f, 0.1f, 6, 5, "patch");
            Bounds3 b = patch.ComputeBounds();
            Vector3 start = new Vector3(0f, 0f, -0.028f), end = new Vector3(0f, 0f, 0.028f);
            Rect w = FullBodySurgerySceneBuilder.DrapeWindow(start, end, patch, Matrix4x4.identity, out string note);
            Debug.Log("Surgeo test: patch " + b.Min + " to " + b.Max + "; window " + note);
            float cell = FullBodySurgerySceneBuilder.DrapeCell;
            Assert.AreEqual(0f, Mathf.Repeat(w.width / cell + 0.5f, 1f) - 0.5f, 1e-3f, "whole cells across");
            Assert.AreEqual(0f, Mathf.Repeat(w.height / cell + 0.5f, 1f) - 0.5f, 1e-3f, "whole cells along");
            Assert.IsTrue(w.Contains(new Vector2(start.x, start.z)) && w.Contains(new Vector2(end.x, end.z)), "the incision is in the window");
            Assert.GreaterOrEqual(w.yMax - end.z, FullBodySurgerySceneBuilder.WindowEndMargin - 0.5f * cell, "margin beyond the end");
            Assert.GreaterOrEqual(w.xMax - start.x, FullBodySurgerySceneBuilder.WindowSideMargin - 0.5f * cell, "margin beside the line");
            Assert.Greater(w.xMin, b.Min.x); Assert.Less(w.xMax, b.Max.x);
            Assert.Greater(w.yMin, b.Min.z); Assert.Less(w.yMax, b.Max.z);
        }

        [Test]
        public void WindowHemLiesOnTheSheetOutsideTheOpeningAndFacesOut()
        {
            var window = new Rect(-0.03f, -0.045f, 0.06f, 0.09f);
            const float sheet = 0.9f, r = 0.0025f;
            Mesh hem = FullBodySurgerySceneBuilder.WindowHem(window, (x, z) => sheet, 0.005f, r);
            try
            {
                Vector3[] v = hem.vertices, n = hem.normals;
                int[] t = hem.triangles;
                Assert.Greater(v.Length, 0);
                foreach (Vector3 p in v)
                {
                    Assert.GreaterOrEqual(p.y, sheet - r * 0.5f, "on the sheet (the lower part of the roll in it)");
                    Assert.LessOrEqual(p.y, sheet + r * 0.65f, "a flat roll: 0.4 times as high as wide, its lower part in the sheet");
                    // Not over the opening: at most the roll's own radius inside the window edge.
                    bool inside = p.x > window.xMin + 1e-4f && p.x < window.xMax - 1e-4f && p.z > window.yMin + 1e-4f && p.z < window.yMax - 1e-4f;
                    Assert.IsFalse(inside, "the roll lies outside the opening: " + p.ToString("F4"));
                }
                int outward = 0;
                for (int k = 0; k < t.Length; k += 3)
                {
                    Vector3 face = Vector3.Cross(v[t[k + 1]] - v[t[k]], v[t[k + 2]] - v[t[k]]);
                    Vector3 vn = n[t[k]] + n[t[k + 1]] + n[t[k + 2]];
                    if (Vector3.Dot(face, vn) > 0f) outward++;
                }
                Assert.AreEqual(t.Length / 3, outward, "every face faces out (Unity's winding)");
            }
            finally { Object.DestroyImmediate(hem); }
        }
    }
}
