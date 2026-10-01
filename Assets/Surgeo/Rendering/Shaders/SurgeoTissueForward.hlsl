#ifndef SURGEO_TISSUE_FORWARD_INCLUDED
#define SURGEO_TISSUE_FORWARD_INCLUDED

// Forward pass of Surgeo/Tissue. Soft tissue has no UVs and deforms, so every texture is sampled in the body's rest
// space (UV2 = rest position, UV3 = rest normal, written by SoftBodyRenderer) with triplanar weights from the rest
// normal: the pattern stays attached to the tissue when it stretches, moves or is cut. Relief comes from a height
// channel turned into a normal through screen space derivatives (Mikkelsen 2010, "Bump Mapping Unparametrized
// Surfaces on the GPU"), which needs no tangents and follows the deformed surface.
//
// Shading: GGX base layer (URP BRDF) plus a thin wet coat (the mucus and fluid film that makes tissue glossy) on the
// geometric normal, wrapped diffuse with a wider wrap in red than in blue (a cheap stand in for subsurface
// scattering: light that entered the tissue comes out red past the shadow line), a little back light transmission,
// and a separate colour for back faces (the inside of an opened shell or incision).
// SURGEO_QUALITY_LOW (Quest) drops the second texture octave, the relief and the transmission.

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

struct Attributes
{
    float4 positionOS : POSITION;
    float3 normalOS   : NORMAL;
    float3 restPosOS  : TEXCOORD2;
    float3 restNrmOS  : TEXCOORD3;
    UNITY_VERTEX_INPUT_INSTANCE_ID
};

struct Varyings
{
    float4 positionCS : SV_POSITION;
    float3 positionWS : TEXCOORD0;
    float3 normalWS   : TEXCOORD1;
    float3 restPos    : TEXCOORD2; // rest position, object axes, metres
    float3 restNrm    : TEXCOORD3;
    half   fogFactor  : TEXCOORD4;
    UNITY_VERTEX_INPUT_INSTANCE_ID
    UNITY_VERTEX_OUTPUT_STEREO
};

Varyings TissueVertex(Attributes input)
{
    Varyings output = (Varyings)0;
    UNITY_SETUP_INSTANCE_ID(input);
    UNITY_TRANSFER_INSTANCE_ID(input, output);
    UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);

    VertexPositionInputs pos = GetVertexPositionInputs(input.positionOS.xyz);
    output.positionCS = pos.positionCS;
    output.positionWS = pos.positionWS;
    output.normalWS = TransformObjectToWorldNormal(input.normalOS);

    // Meshes without a rest frame (rigid bodies, props) have zero UV3 and use object space instead.
    bool hasRest = dot(input.restNrmOS, input.restNrmOS) > 0.25;
    float3 restPos = hasRest ? input.restPosOS : input.positionOS.xyz;
    float3 restNrm = hasRest ? input.restNrmOS : input.normalOS;
    float4x4 m = GetObjectToWorldMatrix();
    float3 scale = float3(length(m._m00_m10_m20), length(m._m01_m11_m21), length(m._m02_m12_m22));
    output.restPos = restPos * scale;
    output.restNrm = restNrm;
    output.fogFactor = ComputeFogFactor(pos.positionCS.z);
    return output;
}

struct TissueSample
{
    half3 albedo;
    half4 mask; // r height, g smoothness variation, b cavity, a vessels
};

TissueSample SampleTriplanar(float3 p, half3 w)
{
    TissueSample s;
    half3 ax = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, p.zy).rgb;
    half3 ay = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, p.xz).rgb;
    half3 az = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, p.xy).rgb;
    half4 mx = SAMPLE_TEXTURE2D(_MaskMap, sampler_MaskMap, p.zy);
    half4 my = SAMPLE_TEXTURE2D(_MaskMap, sampler_MaskMap, p.xz);
    half4 mz = SAMPLE_TEXTURE2D(_MaskMap, sampler_MaskMap, p.xy);
    s.albedo = ax * w.x + ay * w.y + az * w.z;
    s.mask = mx * w.x + my * w.y + mz * w.z;
    return s;
}

struct TissueSurface
{
    half3 nBump;      // shading normal (with relief)
    half3 nGeom;      // geometric normal (the wet film follows this one)
    half coatMask;
    half3 wrap;       // per channel diffuse wrap
    half transmission;
};

half3 TissueDirect(BRDFData brdf, BRDFData coat, TissueSurface s, Light light, half3 V)
{
    half3 L = light.direction;
    float atten = light.distanceAttenuation;
    half shadow = light.shadowAttenuation;

    // Wrapped diffuse, energy normalised per channel.
    half NdotL = dot(s.nBump, L);
    half3 w = s.wrap;
    half3 diffTerm = saturate((NdotL + w) / ((1.0h + w) * (1.0h + w)));
    // Light that entered the tissue spreads a little into the shadow edge, more in red.
    half3 shadowS = saturate(shadow + w * 0.35h * (1.0h - shadow));
    half3 diffuse = brdf.diffuse * diffTerm * shadowS;

    half NdotLc = saturate(NdotL);
    half3 spec = brdf.specular * DirectBRDFSpecular(brdf, s.nBump, L, V) * (NdotLc * shadow);

    half NdotLg = saturate(dot(s.nGeom, L));
    half NoVg = saturate(dot(s.nGeom, V));
    half coatFresnel = kDielectricSpec.x + kDielectricSpec.a * Pow4(1.0h - NoVg);
    half coatSpec = kDielectricSpec.r * DirectBRDFSpecular(coat, s.nGeom, L, V) * (NdotLg * shadow);

    half3 result = (diffuse + spec) * (1.0h - s.coatMask * coatFresnel) + coatSpec * s.coatMask;

#if !defined(SURGEO_QUALITY_LOW)
    // Back light through thin tissue (ears, skin flaps, the edge of an organ held against a lamp).
    half3 th = normalize(L + s.nGeom * 0.4h);
    half t = pow(saturate(dot(V, -th)), 6.0h) * s.transmission;
    result += t * _TransmissionColor.rgb * lerp(0.3h, 1.0h, shadow);
#endif

    return result * light.color * atten;
}

half4 TissueFragment(Varyings input, FRONT_FACE_TYPE face : FRONT_FACE_SEMANTIC) : SV_Target
{
    UNITY_SETUP_INSTANCE_ID(input);
    UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);

    bool front = IS_FRONT_VFACE(face, true, false);
    float3 nGeom = normalize(input.normalWS);
    if (!front) nGeom = -nGeom;
    half3 V = GetWorldSpaceNormalizeViewDir(input.positionWS);

    half3 wRest = pow(abs(normalize(input.restNrm)), 4.0h);
    wRest /= max(wRest.x + wRest.y + wRest.z, 1e-4h);
    TissueSample t = SampleTriplanar(input.restPos * _TextureScale, wRest);
    half3 mean = SAMPLE_TEXTURE2D_LOD(_BaseMap, sampler_BaseMap, float2(0.5, 0.5), 16).rgb;
    half3 albedo = lerp(mean, t.albedo, _DetailStrength);
    half4 mask = t.mask;

#if !defined(SURGEO_QUALITY_LOW)
    // A second, much coarser octave breaks up the tiling and gives the organ large scale colour variation.
    TissueSample macro = SampleTriplanar(input.restPos * _MacroScale, wRest);
    albedo *= lerp(1.0h, 0.65h + 0.7h * macro.mask.r, _MacroStrength);
#endif

    albedo = lerp(albedo, _VesselColor.rgb, saturate(mask.a * _VesselStrength));
    albedo *= _BaseColor.rgb;
    half wetness = _Wetness;
    half smoothness = saturate(_Smoothness + (mask.g - 0.5h) * _SmoothnessVariation);
    if (!front)
    {
        albedo = _InteriorColor.rgb * (0.7h + 0.6h * mask.r);
        wetness = _InteriorWetness;
    }
    half occlusion = lerp(1.0h, saturate(mask.b), _CavityStrength);

    float3 nBump = nGeom;
#if !defined(SURGEO_QUALITY_LOW)
    {
        float h = mask.r * _BumpHeight;
        float3 dpdx = ddx(input.positionWS);
        float3 dpdy = ddy(input.positionWS);
        float dhdx = ddx(h);
        float dhdy = ddy(h);
        float3 r1 = cross(dpdy, nGeom);
        float3 r2 = cross(nGeom, dpdx);
        float det = dot(dpdx, r1);
        float3 grad = (det < 0.0 ? -1.0 : 1.0) * (dhdx * r1 + dhdy * r2);
        float3 bumped = abs(det) * nGeom - grad;
        if (abs(det) > 1e-14 && dot(bumped, bumped) > 1e-20) nBump = normalize(bumped);
    }
#endif

    BRDFData brdf;
    half alpha = 1.0h;
    InitializeBRDFData(albedo, 0.0h, half3(0.0h, 0.0h, 0.0h), smoothness, alpha, brdf);
    BRDFData coat;
    InitializeBRDFDataClearCoat(wetness, _CoatSmoothness, brdf, coat);

    TissueSurface s;
    s.nBump = (half3)nBump;
    s.nGeom = (half3)nGeom;
    s.coatMask = wetness;
    s.wrap = _ScatterWrap * _ScatterColor.rgb;
    s.transmission = front ? _TransmissionStrength : 0.0h;

    InputData inputData = (InputData)0;
    inputData.positionWS = input.positionWS;
    inputData.positionCS = input.positionCS;
    inputData.normalWS = nBump;
    inputData.viewDirectionWS = V;
#if defined(MAIN_LIGHT_CALCULATE_SHADOWS)
    inputData.shadowCoord = TransformWorldToShadowCoord(input.positionWS);
#else
    inputData.shadowCoord = float4(0, 0, 0, 0);
#endif
    inputData.normalizedScreenSpaceUV = GetNormalizedScreenSpaceUV(input.positionCS);
    inputData.shadowMask = half4(1, 1, 1, 1);
    inputData.fogCoord = InitializeInputDataFog(float4(input.positionWS, 1.0), input.fogFactor);

    AmbientOcclusionFactor ao = CreateAmbientOcclusionFactor(inputData.normalizedScreenSpaceUV, occlusion);

    // Indirect: ambient probe plus reflection probes for the base and the coat (URP clear coat blend).
    half3 bakedGI = SampleSH(s.nBump);
    half NoV = saturate(dot(s.nBump, V));
    half3 reflBase = GlossyEnvironmentReflection(reflect(-V, s.nBump), input.positionWS, brdf.perceptualRoughness, 1.0h, inputData.normalizedScreenSpaceUV);
    half3 indirect = bakedGI * brdf.diffuse + reflBase * EnvironmentBRDFSpecular(brdf, Pow4(1.0h - NoV));
    half NoVg = saturate(dot(s.nGeom, V));
    half coatFresnelEnv = kDielectricSpec.x + kDielectricSpec.a * Pow4(1.0h - NoVg);
    half3 reflCoat = GlossyEnvironmentReflection(reflect(-V, s.nGeom), input.positionWS, coat.perceptualRoughness, 1.0h, inputData.normalizedScreenSpaceUV);
    half3 coatEnv = reflCoat * EnvironmentBRDFSpecular(coat, Pow4(1.0h - NoVg)) * wetness;
    half3 color = (indirect * (1.0h - wetness * coatFresnelEnv) + coatEnv) * ao.indirectAmbientOcclusion;

    Light mainLight = GetMainLight(inputData, inputData.shadowMask, ao);
    color += TissueDirect(brdf, coat, s, mainLight, V);

#if defined(_ADDITIONAL_LIGHTS)
    uint pixelLightCount = GetAdditionalLightsCount();
    #if USE_FORWARD_PLUS
    [loop] for (uint lightIndex = 0; lightIndex < min(URP_FP_DIRECTIONAL_LIGHTS_COUNT, MAX_VISIBLE_LIGHTS); lightIndex++)
    {
        FORWARD_PLUS_SUBTRACTIVE_LIGHT_CHECK
        Light light = GetAdditionalLight(lightIndex, inputData, inputData.shadowMask, ao);
        color += TissueDirect(brdf, coat, s, light, V);
    }
    #endif
    LIGHT_LOOP_BEGIN(pixelLightCount)
        Light light = GetAdditionalLight(lightIndex, inputData, inputData.shadowMask, ao);
        color += TissueDirect(brdf, coat, s, light, V);
    LIGHT_LOOP_END
#endif

    color = MixFog(color, inputData.fogCoord);
    return half4(color, 1.0h);
}

#endif
