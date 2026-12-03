#include "MWDoF_Common.hlsli"

// ============================================================================
// MW2019 (IW8) World Camera Full Near/Far Circular Bokeh Compute Pipeline
// Powers:
//   - 3D PiP Scope Peripheral Outer-World Blur
//   - Reload Background Circular Bokeh
//   - MW2019 Campaign / Cinematic Dynamic World Auto-Focus
//
// Pass 0: CS_WorldCoC       - Full-Res Physical Thin-Lens Signed CoC
// Pass 1: CS_WorldTileCoC   - 8x8 Tile Reduction (maxNear, minFar, maxFar)
// Pass 2: CS_WorldTileDilate- Tile Dilation for Near-Field Bleeding
// Pass 3: CS_WorldPrefilter - Half-Res Near/Far Split + Karis Anti-Flicker
// Pass 4: CS_WorldBokeh     - Dual-Layer Concentric Circular/Polygonal Bokeh
// Pass 5: CS_WorldFloodFill - 3x3 Hole-Fill for Near and Far Layers
// Pass 6: CS_WorldComposite - Depth-Aware Far Upsample + Near Alpha-Over
// ============================================================================

// --- PASS 0: Physical Thin-Lens Signed CoC ---
// Negative = Near-Field (in front of focus), Positive = Far-Field (behind focus)
Texture2D<float>   gWorldDepthIn : register(t0);
RWTexture2D<float> gWorldCocOut  : register(u0);

[numthreads(8, 8, 1)]
void CS_WorldCoC(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= gWidth || tid.y >= gHeight)
        return;

    float rawD = gWorldDepthIn.Load(int3(tid.xy, 0));
    float linZ = IsEmptyDepth(rawD) ? gFarClip : RawDepthToLinearEye(rawD);

    float D = max(gFocusDistance, 0.15);
    // Physical thin-lens signed CoC: (z - D) / z * cocScale
    float rawRatio = (linZ - D) / max(linZ, 0.05);

    // Apply subtle in-focus deadband around D so focused targets stay ultra sharp
    float deadband = saturate(gFocusDeadband);
    float absRatio = abs(rawRatio);
    float signedCoc = 0.0;

    if (absRatio > deadband)
    {
        float adj = (absRatio - deadband) / max(1.0 - deadband, 0.1);
        float mag = adj * gCocScale;
        if (rawRatio < 0.0)
        {
            signedCoc = -min(mag * gNearStrength, gMaxNearCoC);
        }
        else
        {
            signedCoc = min(mag * gFarStrength, gMaxFarCoC);
        }
    }

    gWorldCocOut[tid.xy] = signedCoc;
}

// --- PASS 1: 8x8 Tile CoC Reduction ---
// Output RGBA16F: r = maxNearCoC (positive mag), g = minFarCoC, b = maxFarCoC, a = maxAbsCoC
Texture2D<float>    gWorldCocIn   : register(t0);
RWTexture2D<float4> gWorldTileOut : register(u0);

groupshared float gsMaxNear[64];
groupshared float gsMinFar[64];
groupshared float gsMaxFar[64];

[numthreads(8, 8, 1)]
void CS_WorldTileCoC(uint3 gid : SV_GroupID, uint3 gtid : SV_GroupThreadID, uint3 tid : SV_DispatchThreadID)
{
    uint idx = gtid.y * 8 + gtid.x;
    float nearMag = 0.0;
    float farMag  = 0.0;
    float minFar  = 9999.0;

    if (tid.x < gWidth && tid.y < gHeight)
    {
        float c = gWorldCocIn.Load(int3(tid.xy, 0));
        if (c < 0.0) nearMag = -c;
        if (c > 0.0) farMag  =  c;
        minFar = farMag;
    }

    gsMaxNear[idx] = nearMag;
    gsMinFar[idx]  = minFar;
    gsMaxFar[idx]  = farMag;
    GroupMemoryBarrierWithGroupSync();

    [unroll]
    for (uint stride = 32; stride > 0; stride >>= 1)
    {
        if (idx < stride)
        {
            gsMaxNear[idx] = max(gsMaxNear[idx], gsMaxNear[idx + stride]);
            gsMinFar[idx]  = min(gsMinFar[idx],  gsMinFar[idx + stride]);
            gsMaxFar[idx]  = max(gsMaxFar[idx],  gsMaxFar[idx + stride]);
        }
        GroupMemoryBarrierWithGroupSync();
    }

    if (idx == 0 && gid.x < gTileWidth && gid.y < gTileHeight)
    {
        float mNear = gsMaxNear[0];
        float mFar  = gsMaxFar[0];
        gWorldTileOut[gid.xy] = float4(mNear, gsMinFar[0], mFar, max(mNear, mFar));
    }
}

// --- PASS 2: Tile Dilation ---
Texture2D<float4>   gWorldTileIn    : register(t0);
RWTexture2D<float4> gWorldTileDilOut: register(u0);

[numthreads(8, 8, 1)]
void CS_WorldTileDilate(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= gTileWidth || tid.y >= gTileHeight)
        return;

    int radius = (max(gMaxNearCoC, gMaxFarCoC) > 14.0) ? 2 : 1;
    float4 center = gWorldTileIn.Load(int3(tid.xy, 0));
    float maxNear = center.x;
    float minFar  = center.y;
    float maxFar  = center.z;

    for (int dy = -radius; dy <= radius; dy++)
    {
        int ty = clamp((int)tid.y + dy, 0, (int)gTileHeight - 1);
        for (int dx = -radius; dx <= radius; dx++)
        {
            int tx = clamp((int)tid.x + dx, 0, (int)gTileWidth - 1);
            float4 t = gWorldTileIn.Load(int3(tx, ty, 0));
            maxNear = max(maxNear, t.x);
            minFar  = min(minFar,  t.y);
            maxFar  = max(maxFar,  t.z);
        }
    }

    gWorldTileDilOut[tid.xy] = float4(maxNear, minFar, maxFar, max(maxNear, maxFar));
}

// --- PASS 3: Half-Res Prefilter (Near/Far Split + Karis Anti-Flicker) ---
Texture2D<float4>   gWorldColorIn     : register(t0);
Texture2D<float>    gWorldCocPrefIn   : register(t1);
RWTexture2D<float4> gWorldHalfNearOut : register(u0); // Premultiplied Near RGB + Near Alpha
RWTexture2D<float4> gWorldHalfFarOut  : register(u1); // Far RGB + Far CoC (half-res px)
RWTexture2D<float>  gWorldHalfNearCoc : register(u2); // Near CoC (half-res px)

[numthreads(8, 8, 1)]
void CS_WorldPrefilter(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= gHalfWidth || tid.y >= gHalfHeight)
        return;

    uint2 basePx = tid.xy * 2;
    float3 nearRgbSum = float3(0.0, 0.0, 0.0);
    float  nearAlphaSum = 0.0;
    float  nearWeightSum = 0.0;
    float  maxNearCoc = 0.0;

    float3 farRgbSum = float3(0.0, 0.0, 0.0);
    float  farWeightSum = 0.0;
    float  farCocSum = 0.0;
    float  farCount = 0.0;

    [unroll]
    for (uint oy = 0; oy < 2; oy++)
    {
        [unroll]
        for (uint ox = 0; ox < 2; ox++)
        {
            uint2 p = min(basePx + uint2(ox, oy), uint2(gWidth - 1, gHeight - 1));
            float3 col = SanitizeColor(gWorldColorIn.Load(int3(p, 0)).rgb);
            float  coc = gWorldCocPrefIn.Load(int3(p, 0));
            float  kw  = ComputeKarisWeight(col);

            // Near-Field accumulation (premultiplied by near mask so crisp midground never leaks!)
            float nearMag = max(-coc, 0.0);
            float nearMask = smoothstep(0.25, 1.5, nearMag);
            nearRgbSum    += (col * nearMask) * kw;
            nearAlphaSum  += nearMask * kw;
            nearWeightSum += kw;
            maxNearCoc     = max(maxNearCoc, nearMag);

            // Far-Field accumulation (weighted by farCoC so crisp foreground never bleeds into far blur!)
            float farMag = max(coc, 0.0);
            float farMask = smoothstep(0.2, 1.2, farMag);
            float fw = kw * farMask;
            farRgbSum    += col * fw;
            farWeightSum += fw;
            if (farMag > 0.2)
            {
                farCocSum += farMag;
                farCount  += 1.0;
            }
        }
    }

    float invNw = rcp(max(nearWeightSum, 1e-5));
    float3 outNearRgb = nearRgbSum * invNw;
    float  outNearA   = saturate(nearAlphaSum * invNw);

    float3 outFarRgb = (farWeightSum > 1e-5) ? (farRgbSum / farWeightSum) : float3(0.0, 0.0, 0.0);
    float  outFarCoc = (farCount > 0.5) ? (farCocSum / farCount) * 0.5 : 0.0;

    gWorldHalfNearOut[tid.xy] = float4(outNearRgb, outNearA);
    gWorldHalfFarOut[tid.xy]  = float4(outFarRgb, outFarCoc);
    gWorldHalfNearCoc[tid.xy] = maxNearCoc * 0.5;
}

// --- PASS 4: Dual-Layer Concentric Circular/Polygonal Bokeh Gather ---
Texture2D<float4>   gWorldHalfNearIn    : register(t0);
Texture2D<float4>   gWorldHalfFarIn     : register(t1);
Texture2D<float>    gWorldHalfNearCocIn : register(t2);
Texture2D<float4>   gWorldTileDilIn     : register(t3);
SamplerState        gWLinearClamp       : register(s0);
SamplerState        gWPointClamp        : register(s1);
RWTexture2D<float4> gWorldBokehNearOut  : register(u0);
RWTexture2D<float4> gWorldBokehFarOut   : register(u1);

[numthreads(8, 8, 1)]
void CS_WorldBokeh(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= gHalfWidth || tid.y >= gHalfHeight)
        return;

    uint2 tileCoord = min((tid.xy * 2) / 8, uint2(gTileWidth - 1, gTileHeight - 1));
    float4 tile = gWorldTileDilIn.Load(int3(tileCoord, 0));
    float tileMaxNearHalf = tile.x * 0.5;
    float tileMaxFarHalf  = tile.z * 0.5;

    if (tileMaxNearHalf <= 0.25 && tileMaxFarHalf <= 0.25)
    {
        gWorldBokehNearOut[tid.xy] = float4(0.0, 0.0, 0.0, 0.0);
        gWorldBokehFarOut[tid.xy]  = gWorldHalfFarIn.Load(int3(tid.xy, 0));
        return;
    }

    float2 uv = (float2(tid.xy) + 0.5) * gInvRes.zw;
    float2 texel = gInvRes.zw;
    uint   numRings = GetRingCountForTier(gQualityTier);
    float  invRings = rcp((float)numRings);
    float  baseAngle = InterleavedGradientNoise(float2(tid.xy) + gVmCurveParams.w * 5.588238) * MW_TWO_PI;
    float  chromaOffset = gChromaticFringing * 0.08;

    // ---- 1. FAR-FIELD CIRCULAR BOKEH ----
    float4 centerFar = gWorldHalfFarIn.Load(int3(tid.xy, 0));
    float  centerFarCoc = centerFar.a;
    float3 farOutRgb = centerFar.rgb;

    if (tileMaxFarHalf > 0.25 && centerFarCoc > 0.2)
    {
        float gatherR = centerFarCoc;
        float3 farAccum = centerFar.rgb;
        float  farW     = 1.0;

        for (uint ring = 1; ring <= numRings; ring++)
        {
            float normR = (float)ring * invRings;
            float distPx = normR * gatherR;
            uint  taps = 6 * ring;
            float angleStep = MW_TWO_PI / (float)taps;
            float ringOff = baseAngle + (float)ring * 0.5235987;

            for (uint s = 0; s < taps; s++)
            {
                float a = ringOff + (float)s * angleStep;
                float2 rawDir = float2(cos(a), sin(a));
                float2 shaped = MapApertureShape(rawDir, normR);
                float  catsEye = ComputeCatsEyeWeight(uv, rawDir, normR);

                float2 pxOff = shaped * gatherR;
                float2 sUv = clamp(uv + pxOff * texel, texel * 0.5, 1.0 - texel * 0.5);
                float4 sFar = gWorldHalfFarIn.SampleLevel(gWLinearClamp, sUv, 0);
                float  sCoc = sFar.a;

                if (chromaOffset > 0.001 && sCoc > 1.5)
                {
                    float2 uvR = clamp(uv + pxOff * (1.0 + chromaOffset) * texel, texel * 0.5, 1.0 - texel * 0.5);
                    float2 uvB = clamp(uv + pxOff * (1.0 - chromaOffset) * texel, texel * 0.5, 1.0 - texel * 0.5);
                    sFar.r = gWorldHalfFarIn.SampleLevel(gWLinearClamp, uvR, 0).r;
                    sFar.b = gWorldHalfFarIn.SampleLevel(gWLinearClamp, uvB, 0).b;
                }

                // Depth-aware Far Bokeh weight:
                // Prevent closer sharp objects (sCoc << centerFarCoc) from leaking into the far background!
                float cocMatch = smoothstep(distPx - 0.85, distPx + 0.85, sCoc);
                float depthGuard = smoothstep(0.15, 0.85, sCoc / max(centerFarCoc, 0.25));
                float w = cocMatch * depthGuard * catsEye;

                farAccum += sFar.rgb * w;
                farW     += w;
            }
        }

        farOutRgb = farAccum * rcp(max(farW, 1e-5));
    }

    // ---- 2. NEAR-FIELD GATHER-AS-SCATTER BOKEH ----
    float4 nearOut = float4(0.0, 0.0, 0.0, 0.0);
    if (tileMaxNearHalf > 0.25)
    {
        float4 centerNear = gWorldHalfNearIn.Load(int3(tid.xy, 0));
        float  centerNearCoc = gWorldHalfNearCocIn.Load(int3(tid.xy, 0));

        if (centerNear.a > 0.05 && centerNearCoc > 0.20)
        {
            float localR = max(centerNearCoc, 0.5);
            float3 nearRgb = centerNear.rgb;
            float  nearA   = centerNear.a;
            float  totalW  = 1.0;

            for (uint ring = 1; ring <= numRings; ring++)
            {
                float normR = (float)ring * invRings;
                uint  taps = 6 * ring;
                float angleStep = MW_TWO_PI / (float)taps;
                float ringOff = baseAngle + (float)ring * 0.5235987;

                for (uint s = 0; s < taps; s++)
                {
                    float a = ringOff + (float)s * angleStep;
                    float2 rawDir = float2(cos(a), sin(a));
                    float2 shaped = MapApertureShape(rawDir, normR);
                    float  catsEye = ComputeCatsEyeWeight(uv, rawDir, normR);

                    float2 pxOff = shaped * localR;
                    float2 sUv = clamp(uv + pxOff * texel, texel * 0.5, 1.0 - texel * 0.5);
                    float4 sNear = gWorldHalfNearIn.SampleLevel(gWLinearClamp, sUv, 0);

                    nearRgb += sNear.rgb * catsEye;
                    nearA   += sNear.a   * catsEye;
                    totalW  += catsEye;
                }
            }

            float invT = rcp(max(totalW, 1e-5));
            nearOut = SanitizeColor4(float4(nearRgb * invT, saturate(nearA * invT)));
        }
        else
        {
            float gatherR = tileMaxNearHalf;
            float3 nearRgb = float3(0.0, 0.0, 0.0);
            float  nearA   = 0.0;
            float  totalW  = 1.0;

            for (uint ring = 1; ring <= numRings; ring++)
            {
                float normR = (float)ring * invRings;
                float distPx = normR * gatherR;
                uint  taps = 6 * ring;
                float angleStep = MW_TWO_PI / (float)taps;
                float ringOff = baseAngle + (float)ring * 0.5235987;

                for (uint s = 0; s < taps; s++)
                {
                    float a = ringOff + (float)s * angleStep;
                    float2 rawDir = float2(cos(a), sin(a));
                    float2 shaped = MapApertureShape(rawDir, normR);
                    float  catsEye = ComputeCatsEyeWeight(uv, rawDir, normR);

                    float2 pxOff = shaped * gatherR;
                    float2 sUv = clamp(uv + pxOff * texel, texel * 0.5, 1.0 - texel * 0.5);
                    float4 sNear = gWorldHalfNearIn.SampleLevel(gWLinearClamp, sUv, 0);
                    float  sCoc  = gWorldHalfNearCocIn.SampleLevel(gWPointClamp, sUv, 0);

                    float sActive = smoothstep(0.35, 1.25, sCoc) * smoothstep(0.05, 0.35, sNear.a);
                    float overlap = smoothstep(distPx - 0.85, distPx + 0.85, sCoc) * sActive;
                    if (overlap > 0.001)
                    {
                        float ratio = gatherR / max(sCoc, 1.0);
                        float areaScale = min(ratio * ratio, 10.0);
                        float contrib = overlap * catsEye * areaScale;
                        nearRgb += sNear.rgb * contrib;
                        nearA   += sNear.a   * contrib;
                    }
                    totalW += catsEye;
                }
            }

            float invT = rcp(max(totalW, 1e-5));
            float rawA = nearA * invT * gBokehGain;
            float clmpA = min(rawA, 0.60);
            float scale = (rawA > 1e-5) ? (clmpA / rawA) : 0.0;
            nearOut = SanitizeColor4(float4((nearRgb * invT * gBokehGain) * scale, saturate(clmpA)));
        }
    }

    gWorldBokehNearOut[tid.xy] = nearOut;
    gWorldBokehFarOut[tid.xy]  = SanitizeColor4(float4(farOutRgb, centerFarCoc));
}

// --- PASS 5: 3x3 Hole-Fill for Near and Far ---
Texture2D<float4>   gWorldBokehNearIn : register(t0);
Texture2D<float4>   gWorldBokehFarIn  : register(t1);
RWTexture2D<float4> gWorldFillNearOut : register(u0);
RWTexture2D<float4> gWorldFillFarOut  : register(u1);

[numthreads(8, 8, 1)]
void CS_WorldFloodFill(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= gHalfWidth || tid.y >= gHalfHeight)
        return;

    static const float kW[3] = { 0.25, 0.5, 0.25 };
    float4 nearSum = 0.0, nearMax = 0.0;
    float3 farSum  = 0.0, farMax  = 0.0;
    float  farWSum = 0.0;
    float4 centerFar = gWorldBokehFarIn.Load(int3(tid.xy, 0));

    [unroll]
    for (int dy = -1; dy <= 1; dy++)
    {
        int py = clamp((int)tid.y + dy, 0, (int)gHalfHeight - 1);
        [unroll]
        for (int dx = -1; dx <= 1; dx++)
        {
            int px = clamp((int)tid.x + dx, 0, (int)gHalfWidth - 1);
            float w = kW[dy + 1] * kW[dx + 1];
            float4 n = gWorldBokehNearIn.Load(int3(px, py, 0));
            float4 f = gWorldBokehFarIn.Load(int3(px, py, 0));
            nearSum += n * w;
            nearMax  = max(nearMax, n);

            // Exclude zero-CoC foreground pixels from far flood-fill so no dark fringe forms around sharp edges!
            float fw = (f.a > 0.15) ? w : 0.0;
            farSum  += f.rgb * fw;
            farWSum += fw;
            if (f.a > 0.15)
            {
                farMax = max(farMax, f.rgb);
            }
        }
    }

    float3 farFilled = (farWSum > 1e-5) ? lerp(farSum / farWSum, farMax, 0.10) : centerFar.rgb;
    gWorldFillNearOut[tid.xy] = SanitizeColor4(lerp(nearSum, nearMax, 0.12));
    gWorldFillFarOut[tid.xy]  = SanitizeColor4(float4(farFilled, centerFar.a));
}

// --- PASS 6: Full-Res Depth-Aware Far Upsample + Premultiplied Near Alpha-Over Composite ---
Texture2D<float4>   gWorldOrigIn      : register(t0);
Texture2D<float>    gWorldCocCompIn   : register(t1);
Texture2D<float4>   gWorldFillNearIn  : register(t2);
Texture2D<float4>   gWorldFillFarIn   : register(t3);
Texture2D<float4>   gWorldTileCompIn  : register(t4);
SamplerState        gWCompLinear      : register(s0);
RWTexture2D<float4> gWorldFinalOut    : register(u0);

[numthreads(8, 8, 1)]
void CS_WorldComposite(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= gWidth || tid.y >= gHeight)
        return;

    float2 uv = (float2(tid.xy) + 0.5) * gInvRes.xy;
    float4 origFull = gWorldOrigIn.Load(int3(tid.xy, 0));
    float3 sharpCol = SanitizeColor(origFull.rgb);
    float  coc      = gWorldCocCompIn.Load(int3(tid.xy, 0));

    float4 farBlur  = SanitizeColor4(gWorldFillFarIn.SampleLevel(gWCompLinear, uv, 0));
    float4 nearBlur = SanitizeColor4(gWorldFillNearIn.SampleLevel(gWCompLinear, uv, 0));

    // Blend sharp world into Far-Field Bokeh strictly based on full-res Far CoC (prevents foreground halo!)
    float farBlend = smoothstep(0.5, 2.5, coc);
    float3 composed = lerp(sharpCol, farBlur.rgb, farBlend);

    // Composite Near-Field Premultiplied Alpha-Over
    composed = nearBlur.rgb + composed * saturate(1.0 - nearBlur.a);

    // Debug Visualizers (only applied here if ViewModel pass isn't overriding)
    if (gDebugMode == 1)
    {
        if (abs(uv.x - gSplitPos) < gInvRes.x * 1.5)
            composed = float3(1.0, 0.85, 0.1);
        else if (uv.x < gSplitPos)
            composed = sharpCol;
    }
    else if (gDebugMode == 2)
    {
        composed = DebugCocHeatmap(coc, max(max(gMaxNearCoC, gMaxFarCoC), 4.0));
    }
    else if (gDebugMode == 4)
    {
        uint2 tileCoord = min(tid.xy / 8, uint2(gTileWidth - 1, gTileHeight - 1));
        float4 tile = gWorldTileCompIn.Load(int3(tileCoord, 0));
        float tNorm = saturate(tile.w / max(max(gMaxNearCoC, gMaxFarCoC), 1.0));
        bool border = (tid.x % 8 == 0) || (tid.y % 8 == 0);
        float3 gridCol = lerp(sharpCol * 0.4, float3(1.0, 0.55, 0.1), tNorm * 0.75);
        composed = border ? lerp(gridCol, float3(1.0, 1.0, 1.0), 0.18) : gridCol;
    }

    gWorldFinalOut[tid.xy] = float4(SanitizeColor(composed), origFull.a);
}
