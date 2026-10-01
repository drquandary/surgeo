#ifndef SURGEO_TISSUE_INPUT_INCLUDED
#define SURGEO_TISSUE_INPUT_INCLUDED

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

// One constant buffer for every pass (SRP batcher compatible).
CBUFFER_START(UnityPerMaterial)
    float4 _BaseMap_ST;
    half4 _BaseColor;
    half4 _ScatterColor;
    half4 _TransmissionColor;
    half4 _InteriorColor;
    half4 _VesselColor;
    half _Cutoff;
    float _TextureScale;
    float _MacroScale;
    half _DetailStrength;
    half _MacroStrength;
    float _BumpHeight;
    half _Smoothness;
    half _SmoothnessVariation;
    half _Wetness;
    half _CoatSmoothness;
    half _ScatterWrap;
    half _TransmissionStrength;
    half _InteriorWetness;
    half _VesselStrength;
    half _CavityStrength;
CBUFFER_END

TEXTURE2D(_BaseMap);    SAMPLER(sampler_BaseMap);
TEXTURE2D(_MaskMap);    SAMPLER(sampler_MaskMap);

#endif
