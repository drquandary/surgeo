Shader "Hidden/Surgeo/EndoscopeCameraHead"
{
    // The camera head of a laparoscope (see EndoscopeCameraLook): edge enhancement and sensor noise on the finished
    // picture. A full screen custom pass after post processing, at the output resolution (after DLSS).
    HLSLINCLUDE

    #pragma vertex Vert
    #pragma target 4.5
    #pragma only_renderers d3d11 vulkan

    #include "Packages/com.unity.render-pipelines.high-definition/Runtime/RenderPipeline/RenderPass/CustomPass/CustomPassCommon.hlsl"

    TEXTURE2D_X(_CameraHeadSource); // the post processed picture (EndoscopeCameraHeadPass copies it)
    float _Sharpen;      // unsharp mask amount on luma
    float _SharpenClamp; // largest change of a pixel's luma by the enhancement (perceptual units, 1 = white)
    float _NoiseFloor;   // read noise (perceptual units)
    float _ShotNoise;    // shot noise at white (grows with the square root of the signal)
    float _ChromaNoise;  // share of the noise that differs per channel

    uint3 Pcg3d(uint3 v)
    {
        v = v * 1664525u + 1013904223u;
        v.x += v.y * v.z; v.y += v.z * v.x; v.z += v.x * v.y;
        v ^= v >> 16u;
        v.x += v.y * v.z; v.y += v.z * v.x; v.z += v.x * v.y;
        return v;
    }

    // Perceptual (gamma 2) value of the post processed colour at a pixel.
    float3 LoadP(int2 p)
    {
        p = clamp(p, int2(0, 0), int2(_ScreenSize.xy) - 1);
        return sqrt(max(LOAD_TEXTURE2D_X(_CameraHeadSource, uint2(p)).rgb, 0));
    }

    float4 FullScreenPass(Varyings varyings) : SV_Target
    {
        UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(varyings);
        int2 p = int2(varyings.positionCS.xy);
        const float3 w = float3(0.2126, 0.7152, 0.0722);
        float3 c = LoadP(p);
        float l = dot(c, w);
        float ln = 0.25 * dot(LoadP(p + int2(1, 0)) + LoadP(p - int2(1, 0)) + LoadP(p + int2(0, 1)) + LoadP(p - int2(0, 1)), w);
        // Edge enhancement: luma only (no colour fringes), clamped so strong edges do not ring.
        c += clamp((l - ln) * _Sharpen, -_SharpenClamp, _SharpenClamp);

        uint frame = (uint)_FrameCount;
        float3 u = float3(Pcg3d(uint3(p, frame))) * (1.0 / 4294967296.0);
        float3 v = float3(Pcg3d(uint3(p.yx, frame + 7919u))) * (1.0 / 4294967296.0);
        float g = (u.x + u.y + u.z - 1.5) * 2.0;   // about unit variance, shared by the channels (luma noise)
        float3 g3 = (v - 0.5) * 3.4641;            // unit variance per channel (chroma noise)
        // Read noise is not added to black (the ring outside the round field stays black).
        float sigma = _NoiseFloor * saturate(l * 20.0) + _ShotNoise * sqrt(saturate(l));
        c += sigma * (g * (1.0 - _ChromaNoise) + g3 * _ChromaNoise);
        c = max(c, 0);
        return float4(c * c, 1);
    }

    ENDHLSL

    SubShader
    {
        Tags{ "RenderPipeline" = "HDRenderPipeline" }
        Pass
        {
            Name "Custom Pass 0"
            ZWrite Off
            ZTest Always
            Blend Off
            Cull Off

            HLSLPROGRAM
                #pragma fragment FullScreenPass
            ENDHLSL
        }
    }
    Fallback Off
}