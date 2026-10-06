using System;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace Surgeo.Editor.Rendering
{
    /// <summary>
    /// The HDRP versions of the Surgeo materials (SurgeoHdrpSetup). Tissue looks use Surgeo/TissueHDRP (HDRP Lit with
    /// rest frame triplanar mapping): subsurface scattering with the look's diffusion profile (SurgeoHdrpSetup.FamilyFor),
    /// the wet film as patches with ripples (SurgeoSurface.hlsl, no clear coat; <see cref="SurfaceFor"/>), skin pores,
    /// furrows and colour variation, and the Surgeo/Tissue textures baked into HDRP's layout:
    ///   base colour: the albedo with the vessels of the mask (alpha) blended in, as Surgeo/Tissue does;
    ///   mask map: R metallic 0, G ambient occlusion (the cavity channel), B detail mask 0, A smoothness (the
    ///             smoothness variation channel; the look's smoothness and variation become the remap range);
    ///   normal map: from the height channel (central differences at the reference relief ReferenceBumpHeight and the
    ///               texture scale of the looks), scaled per look with Lit's normal scale.
    /// Room materials (URP Lit) become HDRP Lit with the same colours, maps, metallic and smoothness.
    /// The baked textures sit beside the Surgeo/Tissue ones ("..._HDRP_Base.png", "_HDRP_Mask.png", "_HDRP_Normal.png") and
    /// are rebuilt when missing or older than their source.
    /// </summary>
    public static class HdrpMaterials
    {
        public const string TissueShader = "Surgeo/TissueHDRP";
        public const string LitShader = "HDRP/Lit";
        /// <summary>Relief height the normal maps are baked for (metres); a look's BumpHeight scales it (Lit _NormalScale).</summary>
        public const float ReferenceBumpHeight = 0.0006f;
        /// <summary>Texture tiles per metre the normal maps are baked for (the looks' TextureScale).</summary>
        public const float ReferenceTextureScale = 14f;

        // ------------------------------------------------------------------ tissue

        /// <summary>Makes material an HDRP tissue material of a look, from its Surgeo/Tissue textures and look values.</summary>
        public static void Tissue(Material material, string look, Texture2D albedo, Texture2D mask, TissueMaterialLibrary.TissueLook l)
        {
            Shader shader = Shader.Find(TissueShader);
            if (shader == null) { Debug.LogError("Surgeo: shader " + TissueShader + " not found (Assets/Surgeo/Rendering/HDRP)."); return; }
            if (material.shader != shader) material.shader = shader;
            material.shaderKeywords = new string[0];

            Texture2D baseMap = BakeBase(look, albedo, mask, l);
            Texture2D hdrpMask = BakeMask(mask);
            Texture2D normal = BakeNormal(mask);

            material.SetTexture("_BaseColorMap", baseMap);
            material.SetColor("_BaseColor", l.Tint);
            material.SetTexture("_MaskMap", hdrpMask);
            material.SetFloat("_Metallic", 0f);
            material.SetFloat("_MetallicRemapMin", 0f);
            material.SetFloat("_MetallicRemapMax", 0f);
            SurfaceLook surface = SurfaceFor(look, l);
            material.SetFloat("_SmoothnessRemapMin", Mathf.Clamp01(surface.Smoothness - 0.5f * l.SmoothnessVariation));
            material.SetFloat("_SmoothnessRemapMax", Mathf.Clamp01(surface.Smoothness + 0.5f * l.SmoothnessVariation));
            material.SetFloat("_AORemapMin", Mathf.Clamp01(1f - l.CavityStrength));
            material.SetFloat("_AORemapMax", 1f);
            material.SetTexture("_NormalMap", normal);
            material.SetFloat("_NormalScale", Mathf.Clamp(l.BumpHeight / ReferenceBumpHeight, 0f, 8f));

            // Rest frame triplanar mapping in object space (metres): tiles per metre are the texture scale.
            material.SetFloat("_UVBase", 5f);                 // Triplanar
            material.SetFloat("_ObjectSpaceUVMapping", 1f);
            material.SetTextureScale("_BaseColorMap", new Vector2(l.TextureScale, l.TextureScale));
            material.SetTextureOffset("_BaseColorMap", Vector2.zero);
            material.SetFloat("_TexWorldScale", 1f);

            ScatterFamily(material, look, l);
            // No clear coat: HDRP's coat is a fixed, very smooth layer (perceptual smoothness 0.9, Lit.hlsl) over the
            // whole surface, which made wet organs look wrapped in plastic and put white sparkles on the skin. The wet
            // look is the film patches with ripples of SurgeoSurface.hlsl instead.
            material.SetFloat("_CoatMask", 0f);
            material.SetVector("_SurgeoWet", surface.Wet);
            material.SetVector("_SurgeoSkin", surface.Skin);
            material.SetVector("_SurgeoVessels", surface.Vessels);
            material.SetVector("_SurgeoVesselColor", VesselColor);
            material.SetVector("_SurgeoPrep", new Vector4(TissueMaterialLibrary.PrepStain.x, TissueMaterialLibrary.PrepStain.y, TissueMaterialLibrary.PrepStain.z, 0f));
            material.SetVector("_SurgeoPrepNoise", new Vector4(60f, 0.5f, 0.48f, 0f));
            material.SetVector("_SurgeoPrepArea", Vector4.zero);
            material.SetFloat("_DoubleSidedEnable", 1f);
            material.SetFloat("_DoubleSidedNormalMode", 0f); // Flip: the inside of an opened shell is lit from inside
            material.SetFloat("_ReceivesSSR", 1f);
            material.SetFloat("_EnableGeometricSpecularAA", 1f); // thin wet highlights on small triangles
            ResetBloodLook(material);
            Validate(material);
            material.enableInstancing = true;
            EditorUtility.SetDirty(material);
        }

        /// <summary>The HDRP surface of a look: base smoothness, wet film (SurgeoSurface.hlsl _SurgeoWet) and skin detail (_SurgeoSkin).</summary>
        public struct SurfaceLook
        {
            public float Smoothness;
            public Vector4 Wet, Skin;
            /// <summary>Serosal vessels (SurgeoSurface.hlsl _SurgeoVessels): strength, per metre, width (m), size ratio.</summary>
            public Vector4 Vessels;
        }

        /// <summary>Colour (linear) of the small vessels seen through serosa, fat and fascia: a saturated mid red.</summary>
        public static readonly Vector4 VesselColor = new Vector4(0.5f, 0.016f, 0.014f, 0f);

        /// <summary>
        /// The serosal vessel net of a look: strength, vessels per metre (the largest size; the finer two are 2.3 and 5.3
        /// times as many), width of the largest (m). Fat (mesentery, omentum, mesoappendix) shows them most, then fascia,
        /// the bowel's serosa and the peritoneum; solid organs a little; elsewhere none. Set against 27 frames of a
        /// laparoscopic operation (fine red lines one or two pixels wide over fat and fascia).
        /// </summary>
        public static Vector4 VesselsFor(string look)
        {
            switch (look)
            {
                case "Fat": return new Vector4(0.9f, 40f, 0.0005f, 2.3f);
                case "Fascia":
                case "Dermis": return new Vector4(0.7f, 35f, 0.0004f, 2.3f);
                case "Bowel": return new Vector4(0.6f, 40f, 0.0004f, 2.3f);
                case "Bile": return new Vector4(0.5f, 45f, 0.0003f, 2.3f);
                case "Muscle":
                case "Heart": return new Vector4(0.2f, 35f, 0.0004f, 2.3f);
                case "Liver":
                case "Spleen":
                case "Kidney":
                case "Gland": return new Vector4(0.15f, 40f, 0.0003f, 2.3f);
                default: return Vector4.zero;
            }
        }

        /// <summary>
        /// HDRP surface values of a look. Moist tissue: the base a little less smooth than the look's (the coat is gone)
        /// and wet film patches (smoothness 0.88, ripples 30 micrometres) over a share of the surface that grows with the
        /// look's wetness (70 % of it, at most 90 %; blood, fluid and the eye are wet all over). The earlier 0.86 and 20
        /// micrometres gave about a tenth of the share of small white glints of real laparoscopic frames. Skin: dry (no
        /// film), with pores 40 micrometres deep, furrows 12 micrometres deep and colour variation. Hair and teeth: no
        /// film. Values tuned by eye and against real frames.
        /// </summary>
        public static SurfaceLook SurfaceFor(string look, TissueMaterialLibrary.TissueLook l)
        {
            const float wetSmoothness = 0.88f, patchesPerMetre = 450f, ripple = 0.00003f;
            var s = new SurfaceLook { Smoothness = Mathf.Max(0.25f, l.Smoothness - 0.12f), Skin = new Vector4(0f, 1400f, 0f, 0f), Vessels = VesselsFor(look) };
            float cover = Mathf.Clamp(l.Wetness * 0.7f, 0f, 0.9f);
            switch (look)
            {
                case "Skin":
                    s.Smoothness = 0.36f;
                    cover = 0f;
                    s.Skin = new Vector4(0.00004f, 1400f, 0.000012f, 1f);
                    break;
                case "Hair":
                case "Tooth":
                    s.Smoothness = l.Smoothness;
                    cover = 0f;
                    break;
                case "Blood":
                case "Fluid":
                case "Eye":
                    s.Smoothness = l.Smoothness;
                    cover = 1f;
                    break;
                case "Liver":
                case "Spleen":
                case "Bile":
                    // A smooth capsule (Glisson's, the spleen's) or a thin smooth serosa (the gall bladder) under the
                    // film: through a laparoscope they shine more than the bowel's serosa.
                    s.Smoothness = Mathf.Max(s.Smoothness, l.Smoothness - 0.03f);
                    cover = Mathf.Max(cover, 0.85f);
                    break;
            }
            s.Wet = new Vector4(cover, wetSmoothness, patchesPerMetre, cover > 0f ? ripple : 0f);
            return s;
        }

        static void ScatterFamily(Material material, string look, TissueMaterialLibrary.TissueLook l)
        {
            SurgeoHdrpSetup.ScatterFamily? family = SurgeoHdrpSetup.FamilyFor(look);
            DiffusionProfileSettings profile = family.HasValue ? SurgeoHdrpSetup.Profile(family.Value) : null;
            if (profile == null)
            {
                material.SetFloat("_MaterialID", 1f); // Standard
                return;
            }
            material.SetFloat("_MaterialID", 0f);     // Subsurface scattering
            HDMaterial.SetDiffusionProfile(material, profile);
            material.SetFloat("_SubsurfaceMask", 1f);
            material.SetFloat("_TransmissionEnable", l.TransmissionStrength > 0.01f ? 1f : 0f);
            material.SetFloat("_TransmissionMask", Mathf.Clamp01(l.TransmissionStrength * 2f));
            // Thickness (0..1 of the remap) for transmission: thin tissue lets more light through.
            material.SetFloat("_Thickness", 0.6f);
            material.SetVector("_ThicknessRemap", new Vector4(0f, 1f, 0f, 0f));
        }

        /// <summary>The blood look properties of Surgeo/TissueHDRP (SurgeoBlood.hlsl); the shader's defaults are the look, except the colour (BloodColor).</summary>
        public static readonly string[] BloodLookProperties = { "_SurgeoBloodColor", "_SurgeoBloodAbsorb", "_SurgeoBloodSmoothness", "_SurgeoBloodBump", "_SurgeoBloodEdgeNoise", "_SurgeoBloodNoise", "_SurgeoBloodCover" };

        /// <summary>
        /// Colour of thick blood (sRGB) on every Surgeo/TissueHDRP material: darker than the shader's default (0.44,
        /// 0.04, 0.05), which looked bright and jelly like under the surgical field lamps (3 October 2026, compared with
        /// -surgeo-blood-look Color=0.36:0.03:0.04 step picture by step picture).
        /// </summary>
        public static readonly Color BloodColor = new Color(0.36f, 0.03f, 0.04f, 1f);

        /// <summary>
        /// Sets the blood look of a material to the shader's defaults (a material keeps the values it was saved with, so
        /// a changed default in the shader reaches the materials only through this), with the colour BloodColor.
        /// </summary>
        public static void ResetBloodLook(Material m)
        {
            Shader sh = m.shader;
            if (sh == null) return;
            foreach (string name in BloodLookProperties)
            {
                int i = sh.FindPropertyIndex(name);
                if (i < 0) continue;
                switch (sh.GetPropertyType(i))
                {
                    case ShaderPropertyType.Color: m.SetColor(name, (Color)sh.GetPropertyDefaultVectorValue(i)); break;
                    case ShaderPropertyType.Vector: m.SetVector(name, sh.GetPropertyDefaultVectorValue(i)); break;
                    case ShaderPropertyType.Float:
                    case ShaderPropertyType.Range: m.SetFloat(name, sh.GetPropertyDefaultFloatValue(i)); break;
                }
            }
            if (m.HasProperty("_SurgeoBloodColor")) m.SetColor("_SurgeoBloodColor", BloodColor);
        }

        // ------------------------------------------------------------------ room and generic Lit

        /// <summary>
        /// Plain steel (no maps) on Surgeo/TissueHDRP, so an instrument part can carry blood (SurgeoBlood.hlsl band,
        /// InstrumentBlood). Standard material, UV0 mapping, single sided; the blood band starts off.
        /// </summary>
        public static void InstrumentSteel(Material target, Color color, float metallic, float smoothness)
        {
            Shader shader = Shader.Find(TissueShader);
            if (shader == null) { Debug.LogError("Surgeo: shader " + TissueShader + " not found (Assets/Surgeo/Rendering/HDRP)."); return; }
            if (target.shader != shader) target.shader = shader;
            target.shaderKeywords = new string[0];
            target.SetColor("_BaseColor", color);
            target.SetTexture("_BaseColorMap", null);
            target.SetTexture("_MaskMap", null);
            target.SetTexture("_NormalMap", null);
            target.SetFloat("_Metallic", metallic);
            target.SetFloat("_Smoothness", smoothness);
            target.SetFloat("_UVBase", 0f); // UV0
            target.SetFloat("_MaterialID", 1f); // Standard
            target.SetFloat("_CoatMask", 0f);
            target.SetFloat("_DoubleSidedEnable", 0f);
            target.SetFloat("_EnableGeometricSpecularAA", 1f);
            target.SetFloat("_SurgeoBloodAmount", 0f);
            target.SetVector("_SurgeoWet", Vector4.zero);
            target.SetVector("_SurgeoSkin", new Vector4(0f, 1400f, 0f, 0f));
            target.SetVector("_SurgeoVessels", Vector4.zero);
            target.SetVector("_SurgeoPrep", new Vector4(TissueMaterialLibrary.PrepStain.x, TissueMaterialLibrary.PrepStain.y, TissueMaterialLibrary.PrepStain.z, 0f));
            ResetBloodLook(target);
            Validate(target);
            target.enableInstancing = false; // every bloody part gets its own copy at run time
            EditorUtility.SetDirty(target);
        }

        /// <summary>Copies a URP Lit material's look into target as HDRP Lit (target may be the same material).</summary>
        public static void FromUrpLit(Material urp, Material target)
        {
            Shader lit = Shader.Find(LitShader);
            if (lit == null) { Debug.LogError("Surgeo: shader " + LitShader + " not found (is HDRP installed?)."); return; }
            Color color = Get(urp, "_BaseColor", Get(urp, "_Color", Color.white));
            Texture baseMap = GetTex(urp, "_BaseMap") ?? GetTex(urp, "_MainTex");
            Vector2 tiling = urp.HasProperty("_BaseMap") ? urp.GetTextureScale("_BaseMap") : Vector2.one;
            Texture bump = GetTex(urp, "_BumpMap");
            float bumpScale = Get(urp, "_BumpScale", 1f);
            float metallic = Get(urp, "_Metallic", 0f);
            float smoothness = Get(urp, "_Smoothness", Get(urp, "_Glossiness", 0.5f));
            Texture metalGloss = GetTex(urp, "_MetallicGlossMap");
            bool emissive = urp.IsKeywordEnabled("_EMISSION") || (urp.HasProperty("_EmissionColor") && urp.GetColor("_EmissionColor").maxColorComponent > 0.001f);
            Color emission = urp.HasProperty("_EmissionColor") ? urp.GetColor("_EmissionColor") : Color.black;
            bool twoSided = urp.HasProperty("_Cull") && Mathf.Approximately(urp.GetFloat("_Cull"), (float)CullMode.Off);
            bool instancing = urp.enableInstancing;

            if (target.shader != lit) target.shader = lit;
            target.shaderKeywords = new string[0];
            target.SetColor("_BaseColor", color);
            target.SetTexture("_BaseColorMap", baseMap);
            target.SetTextureScale("_BaseColorMap", tiling);
            target.SetTexture("_NormalMap", bump);
            target.SetFloat("_NormalScale", bumpScale);
            target.SetFloat("_Metallic", metallic);
            target.SetFloat("_Smoothness", smoothness);
            if (metalGloss != null)
            {
                // URP metallic gloss: R metallic, A smoothness (times _Smoothness); HDRP mask: R metallic, G AO, A smoothness.
                target.SetTexture("_MaskMap", metalGloss);
                target.SetFloat("_MetallicRemapMin", 0f);
                target.SetFloat("_MetallicRemapMax", metallic);
                target.SetFloat("_SmoothnessRemapMin", 0f);
                target.SetFloat("_SmoothnessRemapMax", smoothness);
                target.SetFloat("_AORemapMin", 1f);  // the map's G channel is not occlusion
                target.SetFloat("_AORemapMax", 1f);
            }
            else target.SetTexture("_MaskMap", null);
            target.SetFloat("_MaterialID", 1f); // Standard
            target.SetFloat("_DoubleSidedEnable", twoSided ? 1f : 0f);
            // URP shows emission as is; HDRP's fixed exposure (SurgeoHdrpSetup) multiplies by about pi.
            HDMaterial.SetUseEmissiveIntensity(target, false);
            HDMaterial.SetEmissiveColor(target, emissive ? emission / Mathf.PI : Color.black);
            target.SetFloat("_EnableGeometricSpecularAA", 1f);
            Validate(target);
            target.enableInstancing = instancing;
            EditorUtility.SetDirty(target);
        }

        /// <summary>
        /// Converts every material under folder that still uses URP Lit or Surgeo/Tissue (scene and prop materials the
        /// library does not own) to HDRP. Surgeo/Tissue ones become HDRP tissue with their own look values. Returns the
        /// number converted.
        /// </summary>
        public static int ConvertFolder(string folder)
        {
            int n = 0;
            foreach (string guid in AssetDatabase.FindAssets("t:Material", new[] { folder }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                var m = AssetDatabase.LoadAssetAtPath<Material>(path);
                if (m == null || m.shader == null) continue;
                if (m.shader.name == SurgeoEditorUtil.UrpLitShader) { FromUrpLit(m, m); n++; }
                else if (m.shader.name == TissueMaterialLibrary.TissueShaderName)
                {
                    TissueMaterialLibrary.TissueLook l = LookFromMaterial(m);
                    var albedo = m.GetTexture("_BaseMap") as Texture2D;
                    var mask = m.GetTexture("_MaskMap") as Texture2D;
                    string look = m.name.StartsWith("Tissue_") ? m.name.Substring(7) : m.name;
                    if (albedo != null && mask != null) { Tissue(m, look, albedo, mask, l); n++; }
                }
            }
            if (n > 0) AssetDatabase.SaveAssets();
            return n;
        }

        static TissueMaterialLibrary.TissueLook LookFromMaterial(Material m) => new TissueMaterialLibrary.TissueLook
        {
            Tint = Get(m, "_BaseColor", Color.white),
            Vessel = Get(m, "_VesselColor", new Color(0.33f, 0.04f, 0.06f)),
            VesselStrength = Get(m, "_VesselStrength", 0.4f),
            TextureScale = Get(m, "_TextureScale", 14f),
            BumpHeight = Get(m, "_BumpHeight", 0.0006f),
            Smoothness = Get(m, "_Smoothness", 0.45f),
            SmoothnessVariation = Get(m, "_SmoothnessVariation", 0.3f),
            Wetness = Get(m, "_Wetness", 0.8f),
            TransmissionStrength = Get(m, "_TransmissionStrength", 0.35f),
            CavityStrength = Get(m, "_CavityStrength", 0.6f),
            DetailStrength = Get(m, "_DetailStrength", 1f),
        };

        /// <summary>HDRP/Lit, for new materials while HDRP is active.</summary>
        public static Shader LitShaderOrNull() => Shader.Find(LitShader);

        // ------------------------------------------------------------------ validation

        static MethodInfo _litValidate;

        /// <summary>
        /// Sets HDRP's keywords, passes and stencil from the material's properties. HDMaterial.ValidateMaterial only knows
        /// HDRP's own shaders, so the Lit validation (LitAPI.ValidateMaterial, internal) is called for the Lit copy.
        /// </summary>
        public static void Validate(Material material)
        {
            if (material.shader != null && material.shader.name == LitShader) { HDMaterial.ValidateMaterial(material); return; }
            if (_litValidate == null)
            {
                Type api = typeof(HDRenderPipeline).Assembly.GetType("UnityEngine.Rendering.HighDefinition.LitAPI");
                _litValidate = api?.GetMethod("ValidateMaterial", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            }
            if (_litValidate == null) { Debug.LogWarning("Surgeo: HDRP LitAPI.ValidateMaterial not found (HDRP version change?); " + material.name + " not validated."); return; }
            _litValidate.Invoke(null, new object[] { material });
        }

        // ------------------------------------------------------------------ baking

        static Texture2D BakeBase(string look, Texture2D albedo, Texture2D mask, TissueMaterialLibrary.TissueLook l)
        {
            string a = AssetDatabase.GetAssetPath(albedo), m = AssetDatabase.GetAssetPath(mask);
            string outPath = TissueMaterialLibrary.TextureFolder + "/" + look + "_HDRP_Base.png";
            if (!Stale(outPath, a, m)) return Load(outPath);
            Color32[] ca = ReadPng(a, out int w, out int h), cm = ReadPng(m, out int w2, out int h2);
            if (ca == null || cm == null) return albedo;
            var outc = new Color32[w * h];
            // The mean colour Surgeo/Tissue lerps toward with DetailStrength below 1.
            double mr = 0, mg = 0, mb = 0;
            for (int i = 0; i < ca.Length; i++) { mr += ca[i].r; mg += ca[i].g; mb += ca[i].b; }
            Color mean = new Color((float)(mr / ca.Length / 255.0), (float)(mg / ca.Length / 255.0), (float)(mb / ca.Length / 255.0));
            Color vessel = l.Vessel.linear;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    Color c = ca[y * w + x];
                    Color k = cm[(y * h2 / h) * w2 + (x * w2 / w)];
                    Color lin = Color.Lerp(mean, c, l.DetailStrength).linear;
                    lin = Color.Lerp(lin, vessel, Mathf.Clamp01(k.a * l.VesselStrength));
                    Color s = lin.gamma;
                    outc[y * w + x] = new Color(s.r, s.g, s.b, 1f);
                }
            return WritePng(outPath, outc, w, h, TextureImporterType.Default, true);
        }

        static Texture2D BakeMask(Texture2D mask)
        {
            string m = AssetDatabase.GetAssetPath(mask);
            string outPath = TissueMaterialLibrary.TextureFolder + "/" + Path.GetFileNameWithoutExtension(m) + "_HDRP_Mask.png";
            if (!Stale(outPath, m)) return Load(outPath);
            Color32[] cm = ReadPng(m, out int w, out int h);
            if (cm == null) return null;
            var outc = new Color32[w * h];
            for (int i = 0; i < cm.Length; i++) outc[i] = new Color32(0, cm[i].b, 0, cm[i].g); // metal, AO (cavity), detail, smoothness
            return WritePng(outPath, outc, w, h, TextureImporterType.Default, false);
        }

        static Texture2D BakeNormal(Texture2D mask)
        {
            string m = AssetDatabase.GetAssetPath(mask);
            string outPath = TissueMaterialLibrary.TextureFolder + "/" + Path.GetFileNameWithoutExtension(m) + "_HDRP_Normal.png";
            if (!Stale(outPath, m)) return Load(outPath);
            Color32[] cm = ReadPng(m, out int w, out int h);
            if (cm == null) return null;
            // Height (metres) per texel: the R channel times the reference relief; texel size at the reference scale.
            float texel = 1f / (ReferenceTextureScale * w);
            float k = ReferenceBumpHeight / 255f / (2f * texel);
            var outc = new Color32[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int xm = (x + w - 1) % w, xp = (x + 1) % w, ym = (y + h - 1) % h, yp = (y + 1) % h;
                    float dx = (cm[y * w + xp].r - cm[y * w + xm].r) * k;
                    float dy = (cm[yp * w + x].r - cm[ym * w + x].r) * k;
                    Vector3 n = new Vector3(-dx, -dy, 1f).normalized;
                    outc[y * w + x] = new Color(n.x * 0.5f + 0.5f, n.y * 0.5f + 0.5f, n.z * 0.5f + 0.5f, 1f);
                }
            return WritePng(outPath, outc, w, h, TextureImporterType.NormalMap, false);
        }

        static bool Stale(string outPath, params string[] sources)
        {
            string full = Full(outPath);
            if (!File.Exists(full)) return true;
            DateTime t = File.GetLastWriteTimeUtc(full);
            foreach (string s in sources) if (!string.IsNullOrEmpty(s) && File.Exists(Full(s)) && File.GetLastWriteTimeUtc(Full(s)) > t) return true;
            return Load(outPath) == null;
        }

        /// <summary>Reads a PNG (or JPG) file as raw bytes (no colour conversion), bottom row first.</summary>
        static Color32[] ReadPng(string assetPath, out int w, out int h)
        {
            w = h = 0;
            if (string.IsNullOrEmpty(assetPath) || !File.Exists(Full(assetPath))) return null;
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false, true);
            try
            {
                if (!tex.LoadImage(File.ReadAllBytes(Full(assetPath)), false)) return null;
                w = tex.width; h = tex.height;
                return tex.GetPixels32();
            }
            finally { UnityEngine.Object.DestroyImmediate(tex); }
        }

        static Texture2D WritePng(string assetPath, Color32[] pixels, int w, int h, TextureImporterType type, bool srgb)
        {
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false, true);
            try
            {
                tex.SetPixels32(pixels);
                tex.Apply(false, false);
                File.WriteAllBytes(Full(assetPath), tex.EncodeToPNG());
            }
            finally { UnityEngine.Object.DestroyImmediate(tex); }
            AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate);
            var importer = AssetImporter.GetAtPath(assetPath) as TextureImporter;
            if (importer != null)
            {
                importer.textureType = type;
                importer.sRGBTexture = srgb;
                importer.mipmapEnabled = true;
                importer.wrapMode = TextureWrapMode.Repeat;
                importer.filterMode = FilterMode.Trilinear;
                importer.anisoLevel = 8;
                importer.maxTextureSize = Math.Max(w, h);
                importer.textureCompression = type == TextureImporterType.Default && srgb ? TextureImporterCompression.Compressed : TextureImporterCompression.CompressedHQ;
                importer.SaveAndReimport();
            }
            return Load(assetPath);
        }

        static Texture2D Load(string path) => AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        static string Full(string assetPath) => Path.Combine(SurgeoEditorUtil.RepoRoot(), assetPath);
        static Color Get(Material m, string p, Color d) => m.HasProperty(p) ? m.GetColor(p) : d;
        static float Get(Material m, string p, float d) => m.HasProperty(p) ? m.GetFloat(p) : d;
        static Texture GetTex(Material m, string p) => m.HasProperty(p) ? m.GetTexture(p) : null;
    }
}
