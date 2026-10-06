// Surgeo: the fine surface of Surgeo/TissueHDRP (included by SurgeoTissueLitData.hlsl, after SurgeoBlood.hlsl).
//
// Three material controlled parts, each off when its strength is 0 (instruments and room materials keep them off):
//   Wet film (_SurgeoWet): a moist organ surface is not one smooth layer. Patches of the surface carry a thin film
//           (smoothness _SurgeoWet.y, the share _SurgeoWet.x of the surface, patches of about 1 / _SurgeoWet.z), with a
//           fine ripple relief (_SurgeoWet.w): the highlights break into many small bright spots, as on real tissue.
//   Skin (_SurgeoSkin): pores (small dull dips, _SurgeoSkin.y per metre, _SurgeoSkin.x deep), the fine furrows of the
//           skin surface (two crossing families of lines a few millimetres apart, _SurgeoSkin.z deep)
//           and colour variation over a few centimetres and millimetres (_SurgeoSkin.w: redder and darker spots).
//   Vessels (_SurgeoVessels, _SurgeoVesselColor): the fine net of small vessels seen through serosa, peritoneum, fat and
//           fascia: strength, vessels per metre, width (m), finer net frequency ratio; colour (linear RGB).
//   Prep stain (_SurgeoPrep, _SurgeoPrepNoise, _SurgeoPrepArea): povidone iodine painted on the skin before the
//           incision. The colour is multiplied by _SurgeoPrep.rgb (linear) with strength _SurgeoPrep.w, uneven in
//           sponge streaks (_SurgeoPrepNoise.x features per metre, .y how uneven), and the dried film is a little
//           smoother (.z), within _SurgeoPrepArea.w metres of _SurgeoPrepArea.xyz (rest frame; radius 0: everywhere).
//
// The patterns are value noise in the rest frame (they stay on the tissue when it moves). The relief is applied as a
// bump from the analytic gradient of the height, through the screen space derivatives of the rest position
// (Mikkelsen 2010, "Bump Mapping Unparametrized Surfaces on the GPU"), and fades out where a feature is smaller than
// about two pixels (no shimmer). Ray tracing passes get the colour and smoothness, not the relief.

#ifndef SURGEO_SURFACE_INCLUDED
#define SURGEO_SURFACE_INCLUDED

// Value noise (x: 0..1) and its gradient (yzw, per unit of p), cubic fade (Quilez, "value noise derivatives").
float4 SurgeoNoiseD(float3 p)
{
    float3 i = floor(p);
    float3 w = frac(p);
    float3 u = w * w * (3.0 - 2.0 * w);
    float3 du = 6.0 * w * (1.0 - w);
    float a = SurgeoBloodHash(i);
    float b = SurgeoBloodHash(i + float3(1, 0, 0));
    float c = SurgeoBloodHash(i + float3(0, 1, 0));
    float d = SurgeoBloodHash(i + float3(1, 1, 0));
    float e = SurgeoBloodHash(i + float3(0, 0, 1));
    float f = SurgeoBloodHash(i + float3(1, 0, 1));
    float g = SurgeoBloodHash(i + float3(0, 1, 1));
    float h = SurgeoBloodHash(i + float3(1, 1, 1));
    float k0 = a, k1 = b - a, k2 = c - a, k3 = e - a;
    float k4 = a - b - c + d, k5 = a - c - e + g, k6 = a - b - e + f, k7 = -a + b + c - d + e - f - g + h;
    float v = k0 + k1 * u.x + k2 * u.y + k3 * u.z + k4 * u.x * u.y + k5 * u.y * u.z + k6 * u.z * u.x + k7 * u.x * u.y * u.z;
    float3 grad = du * float3(k1 + k4 * u.y + k6 * u.z + k7 * u.y * u.z,
                              k2 + k5 * u.z + k4 * u.x + k7 * u.z * u.x,
                              k3 + k6 * u.x + k5 * u.y + k7 * u.x * u.y);
    return float4(v, grad);
}

// Visibility of a feature of size (m) at a pixel footprint (m): 0 below about one pixel, 1 from about three.
float SurgeoFeatureFade(float size, float footprint)
{
    return saturate((size / max(footprint, 1e-7) - 1.0) * 0.5);
}

// The rest frame position (m) as SurgeoBloodSample and GetLayerTexCoord take it; the object space position when the
// mesh carries no rest frame (static meshes).
float3 SurgeoSurfacePositionM(FragInputs input)
{
    float3 restNormalOS = float3(input.texCoord3.xy, input.texCoord1.y);
    bool hasRest = dot(restNormalOS, restNormalOS) > 0.25;
    float4x4 o2w = GetObjectToWorldMatrix();
    float3 objectScale = float3(length(o2w._m00_m10_m20), length(o2w._m01_m11_m21), length(o2w._m02_m12_m22));
    float3 positionOS = hasRest ? float3(input.texCoord2.xy, input.texCoord1.x) : TransformWorldToObject(input.positionRWS);
    return positionOS * objectScale;
}

// Vertex tint (_SurgeoTint.x > 0): the base colour times the vertex colour (times the gain), by the vertex alpha times
// the strength. The lining of the abdominal cavity gets the colour of what lies under it this way.
void SurgeoApplyTint(FragInputs input, inout SurfaceData surfaceData)
{
#ifdef VARYINGS_NEED_COLOR
    float4 c = input.color;
    float k = saturate(c.a * _SurgeoTint.x) * step(1e-4, _SurgeoTint.x);
    surfaceData.baseColor = lerp(surfaceData.baseColor, saturate(surfaceData.baseColor * c.rgb * _SurgeoTint.y), k);
#endif
}

// Blends the wet film, the skin detail and the prep stain into surfaceData. Call after the normal is set (GetNormalWS)
// and before the blood (SurgeoApplyBlood), so blood covers them. No derivative inside a branch.
void SurgeoApplySurface(FragInputs input, inout SurfaceData surfaceData)
{
    float3 positionM = SurgeoSurfacePositionM(input);
#if !defined(SHADER_STAGE_RAY_TRACING)
    float3 dqdx = ddx(positionM);
    float3 dqdy = ddy(positionM);
    float3 dpdx = ddx(input.positionRWS);
    float3 dpdy = ddy(input.positionRWS);
    float footprint = max(length(dqdx), length(dqdy));
#else
    float footprint = 1e-4;
#endif
    float3 gradM = 0.0; // gradient of the relief height (m per m) in the rest frame

    // ---- wet film
    if (_SurgeoWet.x > 0.0)
    {
        float patchFreq = max(_SurgeoWet.z, 1.0);
        float n = lerp(SurgeoNoiseD(positionM * patchFreq + 3.1).x, SurgeoNoiseD(positionM * patchFreq * 2.7 + 9.7).x, 0.35);
        float edge = 1.0 - _SurgeoWet.x;
        float wet = _SurgeoWet.x >= 0.999 ? 1.0 : smoothstep(edge - 0.12, edge + 0.12, n);
        surfaceData.perceptualSmoothness = lerp(surfaceData.perceptualSmoothness, _SurgeoWet.y, wet);
        // Ripples: two octaves, finer than the patches.
        float rf1 = patchFreq * 3.3, rf2 = patchFreq * 7.9;
        float4 r1 = SurgeoNoiseD(positionM * rf1 + 17.3);
        float4 r2 = SurgeoNoiseD(positionM * rf2 + 41.9);
        float a1 = _SurgeoWet.w * wet * SurgeoFeatureFade(1.0 / rf1, footprint);
        float a2 = 0.5 * _SurgeoWet.w * wet * SurgeoFeatureFade(1.0 / rf2, footprint);
        gradM += a1 * r1.yzw * rf1 + a2 * r2.yzw * rf2;
    }

    // ---- serosal vessels: the fine net of small vessels under the thin surface layer of fat, peritoneum, serosa and
    // fascia (the red lines of every laparoscopic picture). Three sizes (_SurgeoVessels.w apart in frequency); each is
    // a line of constant width (m) along an iso line of domain warped noise (distance to the line = |n - 0.5| / |grad
    // n|), its width tapering and the line fading in and out along its course (vessels dive under the surface), so
    // the lines are tortuous segments, not closed cells. A line thinner than the pixel is widened to it and made fainter
    // by the same share (no shimmer); where the noise is flat (its gradient small) no line is drawn.
    if (_SurgeoVessels.x > 0.0)
    {
        float vf = max(_SurgeoVessels.y, 1.0);
        float vw = max(_SurgeoVessels.z, 1e-6);
        float ratio = max(_SurgeoVessels.w, 1.0);
        float3 vq0 = positionM * vf;
        float3 warp = float3(SurgeoNoiseD(vq0 * 0.45 + 1.7).x, SurgeoNoiseD(vq0 * 0.45 + 8.3).x, SurgeoNoiseD(vq0 * 0.45 + 4.1).x) - 0.5;
        float3 kink = float3(SurgeoNoiseD(vq0 * 2.3 + 3.7).x, SurgeoNoiseD(vq0 * 2.3 + 9.1).x, SurgeoNoiseD(vq0 * 2.3 + 5.9).x) - 0.5;
        float vessel = 0.0;
        [unroll] for (int k = 0; k < 3; k++)
        {
            float fm = k == 0 ? 1.0 : (k == 1 ? ratio : ratio * ratio);
            float wm = k == 0 ? 1.0 : (k == 1 ? 0.6 : 0.38);
            float am = k == 0 ? 1.0 : (k == 1 ? 0.85 : 0.7);
            float seed = k == 0 ? 5.3 : (k == 1 ? 21.7 : 47.9);
            float f = vf * fm;
            float3 q = positionM * f + warp * (k == 0 ? 1.6 : 1.12) + kink * (0.22 * fm);
            float4 v = SurgeoNoiseD(q + seed);
            float gn = length(v.yzw);
            float d = abs(v.x - 0.5) / max(gn * f, 1e-3 * f);
            float wid = vw * wm * (0.55 + 0.45 * SurgeoNoiseD(positionM * f * 0.9 + seed * 0.37).x);
            float w = max(wid, 1.5 * footprint);
            float lineK = (1.0 - smoothstep(0.3 * w, w, d)) * (wid / w);
            float course = smoothstep(0.42, 0.62, SurgeoNoiseD(positionM * f * 0.55 + seed * 1.3).x);
            vessel = max(vessel, lineK * course * am * smoothstep(0.25, 0.7, gn));
        }
        surfaceData.baseColor = lerp(surfaceData.baseColor, _SurgeoVesselColor.rgb, saturate(vessel) * _SurgeoVessels.x);
    }

    // ---- skin
    if (_SurgeoSkin.x > 0.0 || _SurgeoSkin.z > 0.0 || _SurgeoSkin.w > 0.0)
    {
        // Pores: at most one per cell, inside its cell (so only the cell of the point is looked at), some cells without.
        float poreFreq = max(_SurgeoSkin.y, 1.0);
        float3 q = positionM * poreFreq;
        float3 cell = floor(q);
        float3 jitter = float3(SurgeoBloodHash(cell + 0.37), SurgeoBloodHash(cell + 5.11), SurgeoBloodHash(cell + 9.73));
        float3 centre = cell + 0.3 + 0.4 * jitter;
        float size = SurgeoBloodHash(cell + 13.7);
        float radius = 0.2 + 0.1 * size; // in cells
        float3 dq = q - centre;
        float d2 = dot(dq, dq) / (radius * radius);
        float present = step(0.3, size);
        float fall = saturate(1.0 - d2);
        float poreDepth = _SurgeoSkin.x * present * (0.5 + 0.5 * size) * SurgeoFeatureFade(2.0 * radius / poreFreq, footprint);
        float pore = fall * fall; // 1 at the centre, 0 at the rim
        // height = -poreDepth * pore; d(pore)/dq = 2 fall * (-2 dq / r^2)
        gradM += poreDepth * 4.0 * fall * dq / (radius * radius) * poreFreq;
        surfaceData.perceptualSmoothness *= 1.0 - 0.35 * pore * present;
        surfaceData.ambientOcclusion *= 1.0 - 0.25 * pore * present;

        // Furrows: the network of fine lines on skin. Two families of lines (where a stretched value noise crosses
        // 0.5), one longer along the body's x axis (the tension lines of the lower abdomen run across it), one turned
        // 55 degrees about the body's front to back axis; where they cross they make the small rhombi of real skin.
        // Lines about 0.4 mm wide where the noise changes fastest, a few millimetres apart.
        const float lineFreq = 400.0;
        const float lineWidth = 0.1;
        float3 lineScale = float3(0.45, 1.0, 1.0) * lineFreq;
        const float ca = 0.5736, sa = 0.8192; // cos and sin of 55 degrees
        float3 pr = float3(ca * positionM.x - sa * positionM.y, sa * positionM.x + ca * positionM.y, positionM.z);
        float4 la = SurgeoNoiseD(positionM * lineScale + 23.3);
        float4 la2 = SurgeoNoiseD(positionM * lineScale * 2.3 + 51.1);
        float4 lb = SurgeoNoiseD(pr * lineScale + 67.9);
        float lva = lerp(la.x, la2.x, 0.4);
        float3 lga = lerp(la.yzw * lineScale, la2.yzw * lineScale * 2.3, 0.4);
        float lvb = lb.x;
        float3 lgbr = lb.yzw * lineScale; // gradient in the turned frame; back to the body frame below
        float3 lgb = float3(ca * lgbr.x + sa * lgbr.y, -sa * lgbr.x + ca * lgbr.y, lgbr.z);
        float xa = abs(lva - 0.5) / lineWidth, xb = abs(lvb - 0.5) / lineWidth;
        float ta = saturate(xa), tb = saturate(xb);
        float fa = 1.0 - ta * ta * (3.0 - 2.0 * ta), fb = 1.0 - tb * tb * (3.0 - 2.0 * tb); // 1 on a line
        float3 dfa = xa < 1.0 ? (-6.0 * ta * (1.0 - ta) / lineWidth * sign(lva - 0.5)) * lga : 0.0;
        float3 dfb = xb < 1.0 ? (-6.0 * tb * (1.0 - tb) / lineWidth * sign(lvb - 0.5)) * lgb : 0.0;
        float furrow = fa + fb - fa * fb; // either line
        float3 dFurrow = dfa * (1.0 - fb) + dfb * (1.0 - fa);
        float lineDepth = _SurgeoSkin.z * SurgeoFeatureFade(2.0 * lineWidth / lineFreq, footprint);
        // height = -lineDepth * furrow
        gradM += -lineDepth * dFurrow;
        surfaceData.ambientOcclusion *= 1.0 - 0.1 * furrow * saturate(_SurgeoSkin.z / 0.00002);

        // Colour: redder and darker spots over centimetres and millimetres.
        float m1 = SurgeoNoiseD(positionM * 35.0 + 61.7).x;
        float m2 = SurgeoNoiseD(positionM * 160.0 + 77.3).x;
        float v = ((m1 - 0.5) * 1.4 + (m2 - 0.5) * 0.6) * _SurgeoSkin.w;
        surfaceData.baseColor *= saturate(float3(1.0 + 0.06 * v, 1.0 - 0.10 * v, 1.0 - 0.12 * v));
    }

    // ---- prep stain
    if (_SurgeoPrep.w > 0.0)
    {
        float3 streak = float3(1.0, 0.4, 1.0) * _SurgeoPrepNoise.x;
        float s1 = SurgeoNoiseD(positionM * streak + 83.9).x;
        float s2 = SurgeoNoiseD(positionM * streak * 3.1 + 97.1).x;
        float uneven = saturate(1.0 - _SurgeoPrepNoise.y * (1.0 - lerp(s1, s2, 0.35)) * 1.6);
        // The painted area: within _SurgeoPrepArea.w of its centre (rest frame, m), with a ragged edge; all of the
        // surface when the radius is 0.
        float area = 1.0;
        if (_SurgeoPrepArea.w > 0.0)
        {
            float r = _SurgeoPrepArea.w;
            float d = length(positionM - _SurgeoPrepArea.xyz) + (s1 - 0.5) * 0.25 * r;
            area = 1.0 - smoothstep(0.9 * r, r, d);
        }
        float k = _SurgeoPrep.w * uneven * area;
        surfaceData.baseColor *= lerp(1.0, _SurgeoPrep.rgb, k);
        surfaceData.perceptualSmoothness = lerp(surfaceData.perceptualSmoothness, max(surfaceData.perceptualSmoothness, _SurgeoPrepNoise.z), k);
    }

#if !defined(SHADER_STAGE_RAY_TRACING)
    // Bump: dh/dx and dh/dy from the gradient and the derivatives of the rest position; the tilt is limited to 1.
    float dhdx = dot(gradM, dqdx);
    float dhdy = dot(gradM, dqdy);
    float3 nrm = surfaceData.normalWS;
    float3 r1 = cross(dpdy, nrm);
    float3 r2 = cross(nrm, dpdx);
    float det = dot(dpdx, r1);
    float3 grad = (det < 0.0 ? -1.0 : 1.0) * (dhdx * r1 + dhdy * r2);
    float lim = abs(det);
    float gl = length(grad);
    grad *= gl > lim && gl > 0.0 ? lim / gl : 1.0;
    float3 bumped = abs(det) * nrm - grad;
    surfaceData.normalWS = dot(bumped, bumped) > 1e-36 ? normalize(bumped) : nrm;
#endif
}

#endif // SURGEO_SURFACE_INCLUDED
