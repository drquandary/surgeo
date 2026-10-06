// Surgeo: blood on the surface of Surgeo/TissueHDRP (included by SurgeoTissueLitData.hlsl).
//
// Where the blood is:
//   Tissue: the amount per vertex is in the vertex colour (LayeredTissueRenderer.ApplyBlood): r = 1 - amount / 2, and
//           g, b, a hold a fixed signature (128, 64, 191), so a mesh without vertex colours (white, black or missing
//           stream) shows no blood. The amount is about the film depth in millimetres: 0.05 a wet red film, 1 a pool.
//   Instruments: _SurgeoBloodAmount over the part of the object (object space) where
//           dot(position, _SurgeoBloodAxis.xyz) > _SurgeoBloodAxis.w, faded in over _SurgeoBloodFeather (InstrumentBlood).
//
// How it looks: the film absorbs (per channel, Beer-Lambert, _SurgeoBloodAbsorb.rgb: thin films tint the tissue red)
// and scatters back its own colour (_SurgeoBloodColor, darker in deep pools) in the share 1 - exp(-_SurgeoBloodAbsorb.w
// times the amount), which hides what is under it. Under blood the surface is smooth and wet, a pool
// fills the texture relief (the normal turns to the geometric one), metal turns dielectric, and subsurface
// scattering is reduced (crisp pool edges). The film thickness varies with a value noise in the rest frame (it stays
// on the tissue), which also makes the film edge ragged. In the raster passes the edge of the film has a small relief
// (_SurgeoBloodBump), so a pool shows its rim in the highlights.

#ifndef SURGEO_BLOOD_INCLUDED
#define SURGEO_BLOOD_INCLUDED

float SurgeoBloodHash(float3 p)
{
    p = frac(p * float3(0.1031, 0.1030, 0.0973));
    p += dot(p, p.yzx + 33.33);
    return frac((p.x + p.y) * p.z);
}

// Value noise in 0..1 with a smooth fade, one feature per unit.
float SurgeoBloodNoise(float3 p)
{
    float3 i = floor(p);
    float3 f = frac(p);
    f = f * f * (3.0 - 2.0 * f);
    float n000 = SurgeoBloodHash(i);
    float n100 = SurgeoBloodHash(i + float3(1, 0, 0));
    float n010 = SurgeoBloodHash(i + float3(0, 1, 0));
    float n110 = SurgeoBloodHash(i + float3(1, 1, 0));
    float n001 = SurgeoBloodHash(i + float3(0, 0, 1));
    float n101 = SurgeoBloodHash(i + float3(1, 0, 1));
    float n011 = SurgeoBloodHash(i + float3(0, 1, 1));
    float n111 = SurgeoBloodHash(i + float3(1, 1, 1));
    float a = lerp(lerp(n000, n100, f.x), lerp(n010, n110, f.x), f.y);
    float b = lerp(lerp(n001, n101, f.x), lerp(n011, n111, f.x), f.y);
    return lerp(a, b, f.z);
}

// The position the blood is mapped on, in metres, and the blood amount there. Tissue: the rest frame position (as
// GetLayerTexCoord), so the pattern stays on the tissue. Instruments (_SurgeoBloodAmount > 0): the object space position
// (a Unity primitive's lightmap UV1 would read as a rest frame).
void SurgeoBloodSample(FragInputs input, out float3 positionM, out float amount)
{
    bool instrument = _SurgeoBloodAmount > 0.0;
    float3 restNormalOS = float3(input.texCoord3.xy, input.texCoord1.y);
    bool hasRest = !instrument && dot(restNormalOS, restNormalOS) > 0.25;
    float4x4 o2w = GetObjectToWorldMatrix();
    float3 objectScale = float3(length(o2w._m00_m10_m20), length(o2w._m01_m11_m21), length(o2w._m02_m12_m22));
    float3 positionOS = hasRest ? float3(input.texCoord2.xy, input.texCoord1.x) : TransformWorldToObject(input.positionRWS);
    positionM = positionOS * objectScale;

    amount = 0.0;
#ifdef VARYINGS_NEED_COLOR
    float4 c = input.color;
    // With the vertex tint on, the vertex colour is a colour, not blood. The green carries the coagulation (0.502 none).
    if (_SurgeoTint.x <= 0.0 && c.g > 0.44 && abs(c.b - 0.251) < 0.06 && abs(c.a - 0.749) < 0.06)
        amount = 2.0 * saturate(1.0 - c.r);
#endif
    if (instrument)
    {
        // Instrument band: the front is ragged by the same kind of noise (the fine features).
        float front = dot(positionOS, _SurgeoBloodAxis.xyz) - _SurgeoBloodAxis.w;
        float feather = max(_SurgeoBloodFeather, 1e-4);
        float jag = (SurgeoBloodNoise(positionM * _SurgeoBloodNoise.y + 11.0) - 0.5) * feather * 2.0 * _SurgeoBloodEdgeNoise;
        amount = max(amount, _SurgeoBloodAmount * saturate((front + jag) / feather));
    }
}

// Coagulation from an energy device (vertex colour green above 0.502 with the blood signature): the tissue turns a dry
// white tan, mottled, with brown char where it is strongest; it is matte and scatters less.
float SurgeoCoagulation(FragInputs input)
{
#ifdef VARYINGS_NEED_COLOR
    float4 c = input.color;
    if (_SurgeoTint.x <= 0.0 && abs(c.b - 0.251) < 0.06 && abs(c.a - 0.749) < 0.06)
        return saturate((c.g - 0.502) / 0.49);
#endif
    return 0.0;
}

void SurgeoApplyCoagulation(FragInputs input, inout SurfaceData surfaceData)
{
    float k = SurgeoCoagulation(input);
    float3 positionM;
    float unused;
    SurgeoBloodSample(input, positionM, unused);
    float n = SurgeoBloodNoise(positionM * 900.0);
    float band = smoothstep(0.05, 0.6, k);
    float3 white = float3(0.86, 0.79, 0.68) * lerp(0.85, 1.05, n);
    float3 charred = float3(0.30, 0.18, 0.10);
    float3 coag = lerp(white, charred, smoothstep(0.75, 1.0, k * (0.75 + 0.5 * n)));
    surfaceData.baseColor = lerp(surfaceData.baseColor, coag, band * 0.9);
    surfaceData.perceptualSmoothness = lerp(surfaceData.perceptualSmoothness, 0.42, band);
    surfaceData.subsurfaceMask *= lerp(1.0, 0.3, band);
}

// Blends the blood into surfaceData. Call after the normal is set (GetNormalWS) and before GetBuiltinData.
// No dynamic branch: the raster relief uses screen space derivatives, which need the whole pixel quad.
void SurgeoApplyBlood(FragInputs input, inout SurfaceData surfaceData)
{
    float3 positionM;
    float b;
    SurgeoBloodSample(input, positionM, b);

    // Thickness varies around the per vertex amount (features of _SurgeoBloodNoise.x and .y per metre, about 4.5 and
    // 1.5 mm); the film edge becomes ragged without speckles.
    float n = lerp(SurgeoBloodNoise(positionM * _SurgeoBloodNoise.x), SurgeoBloodNoise(positionM * _SurgeoBloodNoise.y + 7.3), _SurgeoBloodNoise.z);
    float bn = b * (1.0 + _SurgeoBloodEdgeNoise * (2.0 * n - 1.0));
    float cover = smoothstep(_SurgeoBloodCover.x, _SurgeoBloodCover.y, bn);
    // Blood scatters strongly: O is the share of the light that comes back from the film itself (not from under it).
    float O = 1.0 - exp(-_SurgeoBloodAbsorb.w * bn);
    float opaque = O * cover;
    float pool = saturate(bn * 1.5) * cover;            // how much the blood fills the texture relief

    // Colour: what is under the film, absorbed per channel on the way in and out (T), seen through what the film does
    // not scatter back, plus the blood's own colour (darker in deep pools) where it does.
    float3 T = exp(-_SurgeoBloodAbsorb.rgb * bn);
    float3 bloodColor = _SurgeoBloodColor.rgb * lerp(1.0, 0.55, saturate(bn - 0.6));
    float3 filmed = surfaceData.baseColor * T * (1.0 - O) + bloodColor * O;
    surfaceData.baseColor = lerp(surfaceData.baseColor, filmed, cover);
    surfaceData.metallic *= 1.0 - opaque;
    float wet = lerp(_SurgeoBloodSmoothness - 0.06, _SurgeoBloodSmoothness, saturate(bn));
    surfaceData.perceptualSmoothness = lerp(surfaceData.perceptualSmoothness, wet, cover);
    surfaceData.ambientOcclusion = lerp(surfaceData.ambientOcclusion, 1.0, 0.6 * opaque);
    surfaceData.subsurfaceMask *= lerp(1.0, 0.35, opaque);
    surfaceData.coatMask = lerp(surfaceData.coatMask, 1.0, cover);

    float3 geomN = input.tangentToWorld[2].xyz;
    float3 nrm = normalize(lerp(surfaceData.normalWS, geomN, pool));

#if !defined(SHADER_STAGE_RAY_TRACING)
    // Relief at the film edge (height = cover * _SurgeoBloodBump), bump mapped from screen space derivatives
    // (Mikkelsen 2010, "Bump Mapping Unparametrized Surfaces on the GPU"); the tilt is limited to 1.5.
    float h = cover * _SurgeoBloodBump;
    float3 dpdx = ddx(input.positionRWS);
    float3 dpdy = ddy(input.positionRWS);
    float dhdx = ddx(h);
    float dhdy = ddy(h);
    float3 r1 = cross(dpdy, nrm);
    float3 r2 = cross(nrm, dpdx);
    float det = dot(dpdx, r1);
    float3 grad = (det < 0.0 ? -1.0 : 1.0) * (dhdx * r1 + dhdy * r2);
    float lim = 1.5 * abs(det);
    float gl = length(grad);
    grad *= gl > lim && gl > 0.0 ? lim / gl : 1.0;
    float3 bumped = abs(det) * nrm - grad;
    nrm = dot(bumped, bumped) > 1e-36 ? normalize(bumped) : nrm;
#endif
    surfaceData.normalWS = nrm;
}

#endif // SURGEO_BLOOD_INCLUDED
