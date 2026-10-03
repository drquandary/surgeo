using System.IO;
using Surgeo.Runtime;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;

namespace Surgeo.Editor.Rendering
{
    /// <summary>
    /// The HDRP decal materials that draw blood stains (BloodStainDecals): the splat atlases of BloodSplatTextures saved
    /// as textures, a pool material (glossy, smooths the surface under it), a soaked drape material and a soaked gauze
    /// material (matte, keep the weave's relief).
    /// </summary>
    public static class BloodStainMaterials
    {
        public const string DecalShader = "HDRP/Decal";

        public static (Material film, Material cloth, Material swab) Ensure(string folder)
        {
            SurgeoEditorUtil.EnsureFolder(folder);
            Texture2D filmTex = SaveTexture(BloodSplatTextures.Make(BloodSplatTextures.Look.Pool), folder + "/BloodStainFilm.png");
            Texture2D clothTex = SaveTexture(BloodSplatTextures.Make(BloodSplatTextures.Look.Drape), folder + "/BloodStainCloth.png");
            Texture2D swabTex = SaveTexture(BloodSplatTextures.Make(BloodSplatTextures.Look.Gauze), folder + "/BloodStainSwab.png");
            Material film = Decal(folder + "/BloodStainFilm.mat", filmTex, 0.9f, true);
            Material cloth = Decal(folder + "/BloodStainCloth.mat", clothTex, 0.3f, false);
            Material swab = Decal(folder + "/BloodStainSwab.mat", swabTex, 0.35f, false);
            AssetDatabase.SaveAssets();
            return (film, cloth, swab);
        }

        private static Texture2D SaveTexture(Texture2D t, string path)
        {
            File.WriteAllBytes(path, t.EncodeToPNG());
            Object.DestroyImmediate(t);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            if (AssetImporter.GetAtPath(path) is TextureImporter imp)
            {
                imp.textureType = TextureImporterType.Default;
                imp.sRGBTexture = true;
                imp.alphaSource = TextureImporterAlphaSource.FromInput;
                imp.alphaIsTransparency = true;
                imp.wrapMode = TextureWrapMode.Clamp;
                imp.mipmapEnabled = true;
                imp.textureCompression = TextureImporterCompression.CompressedHQ;
                imp.SaveAndReimport();
            }
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        private static Material Decal(string path, Texture2D tex, float smoothness, bool affectNormal)
        {
            Shader shader = Shader.Find(DecalShader);
            if (shader == null) { Debug.LogError("Surgeo: no " + DecalShader + " shader (HDRP not installed?); no blood stain material."); return null; }
            Material m = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (m == null)
            {
                m = new Material(shader) { name = Path.GetFileNameWithoutExtension(path) };
                AssetDatabase.CreateAsset(m, path);
            }
            else m.shader = shader;
            m.SetTexture("_BaseColorMap", tex);
            m.SetColor("_BaseColor", Color.white);
            m.SetFloat("_AffectAlbedo", 1f);
            m.SetFloat("_AffectNormal", affectNormal ? 1f : 0f);
            m.SetFloat("_AffectSmoothness", 1f);
            m.SetFloat("_AffectMetal", 0f);
            m.SetFloat("_AffectAO", 0f);
            m.SetFloat("_AffectEmission", 0f);
            m.SetFloat("_Smoothness", smoothness);
            m.SetFloat("_Metallic", 0f);
            m.SetFloat("_MaskBlendSrc", 1f);   // smoothness opacity from the colour's alpha
            m.SetFloat("_NormalBlendSrc", 1f); // normal opacity from the colour's alpha
            m.SetFloat("_DecalBlend", 1f);
            HDMaterial.ValidateMaterial(m);
            EditorUtility.SetDirty(m);
            return m;
        }
    }
}
