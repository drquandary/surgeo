// Surgeo/Tissue: wet, subsurface scattering soft tissue for the Universal Render Pipeline.
// See SurgeoTissueForward.hlsl for the shading model. Textures are procedural (Surgeo > Rendering > Create Tissue
// Materials) and are mapped in the body's rest space, so meshes need no UVs.
Shader "Surgeo/Tissue"
{
    Properties
    {
        [MainTexture] _BaseMap("Albedo (tileable)", 2D) = "white" {}
        [MainColor] _BaseColor("Tint", Color) = (1, 1, 1, 1)
        _MaskMap("Mask (R height, G smoothness, B cavity, A vessels)", 2D) = "gray" {}
        _TextureScale("Texture tiles per metre", Float) = 14
        _DetailStrength("Detail contrast", Range(0, 1.5)) = 1
        _MacroScale("Macro tiles per metre", Float) = 2.3
        _MacroStrength("Macro variation", Range(0, 1)) = 0.35
        _BumpHeight("Relief height (m)", Range(0, 0.003)) = 0.0006
        _Smoothness("Smoothness", Range(0, 1)) = 0.45
        _SmoothnessVariation("Smoothness variation", Range(0, 1)) = 0.3
        _Wetness("Wet film", Range(0, 1)) = 0.8
        _CoatSmoothness("Wet film smoothness", Range(0, 1)) = 0.93
        _ScatterColor("Scatter wrap per channel", Color) = (1, 0.38, 0.25, 1)
        _ScatterWrap("Scatter amount", Range(0, 1.5)) = 0.7
        [HDR] _TransmissionColor("Transmission colour", Color) = (0.9, 0.18, 0.08, 1)
        _TransmissionStrength("Transmission", Range(0, 2)) = 0.35
        _VesselColor("Vessel colour", Color) = (0.35, 0.05, 0.07, 1)
        _VesselStrength("Vessels", Range(0, 1)) = 0.5
        _CavityStrength("Cavity occlusion", Range(0, 1)) = 0.6
        _InteriorColor("Inside colour (back faces)", Color) = (0.55, 0.1, 0.09, 1)
        _InteriorWetness("Inside wet film", Range(0, 1)) = 1
        [Enum(UnityEngine.Rendering.CullMode)] _Cull("Cull", Float) = 0
        [HideInInspector] _Cutoff("Alpha cutoff", Float) = 0.5
    }

    SubShader
    {
        Tags { "RenderType" = "Opaque" "RenderPipeline" = "UniversalPipeline" "Queue" = "Geometry" }
        LOD 300

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }
            Cull [_Cull]
            ZWrite On

            HLSLPROGRAM
            #pragma target 3.0
            #pragma vertex TissueVertex
            #pragma fragment TissueFragment

            #pragma multi_compile _ SURGEO_QUALITY_LOW
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile _ _ADDITIONAL_LIGHTS_VERTEX _ADDITIONAL_LIGHTS
            #pragma multi_compile_fragment _ _ADDITIONAL_LIGHT_SHADOWS
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_BLENDING
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_BOX_PROJECTION
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
            #pragma multi_compile_fragment _ _SCREEN_SPACE_OCCLUSION
            #pragma multi_compile_fragment _ _LIGHT_COOKIES
            #pragma multi_compile _ _LIGHT_LAYERS
            #pragma multi_compile _ _FORWARD_PLUS
            #include_with_pragmas "Packages/com.unity.render-pipelines.core/ShaderLibrary/FoveatedRenderingKeywords.hlsl"
            #pragma multi_compile_fog
            #pragma multi_compile_instancing

            #include "SurgeoTissueInput.hlsl"
            #include "SurgeoTissueForward.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }
            ZWrite On
            ZTest LEqual
            ColorMask 0
            Cull [_Cull]

            HLSLPROGRAM
            #pragma target 3.0
            #pragma vertex ShadowPassVertex
            #pragma fragment ShadowPassFragment
            #pragma multi_compile_instancing
            #pragma multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW

            #include "SurgeoTissueInput.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/Shaders/ShadowCasterPass.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }
            ZWrite On
            ColorMask R
            Cull [_Cull]

            HLSLPROGRAM
            #pragma target 3.0
            #pragma vertex DepthOnlyVertex
            #pragma fragment DepthOnlyFragment
            #pragma multi_compile_instancing

            #include "SurgeoTissueInput.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/Shaders/DepthOnlyPass.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode" = "DepthNormals" }
            ZWrite On
            Cull [_Cull]

            HLSLPROGRAM
            #pragma target 3.0
            #pragma vertex DepthNormalsVertex
            #pragma fragment DepthNormalsFragment
            #pragma multi_compile_instancing

            #include "SurgeoTissueInput.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/Shaders/DepthNormalsPass.hlsl"
            ENDHLSL
        }
    }

    FallBack "Hidden/Universal Render Pipeline/FallbackError"
}
