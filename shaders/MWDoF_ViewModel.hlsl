#include "MWDoF_Common.hlsli"

// ============================================================================
// MW2019 (IW8) Isolated ViewModel Near-Field Bokeh Compute Pipeline
//
// Pass 0: CS_VmDepthStats  - 64-bin GPU Linear Depth Histogram (0.03m..1.60m)
// Pass 1: CS_VmCoCAndMask  - Hardware Depth -> Bulletproof Alpha Mask + Near CoC
// Pass 2: CS_VmTileCoC     - 8x8 Tile Max Near CoC reduction
// Pass 3: CS_VmTileDilate  - 5x5 Tile Max Near CoC dilation (enables bleed!)
// Pass 4: CS_VmPrefilter   - Half-Res Premultiplied Alpha + Karis Anti-Flicker
// Pass 5: CS_VmBokeh       - Concentric Circular/Polygonal Gather-as-Scatter
// Pass 6: CS_VmFloodFill   - 3x3 Morphological Hole-Fill
// Pass 7: CS_VmComposite   - Full-Res Premultiplied Alpha-Over onto World
// ============================================================================

// --- PASS 0: GPU Depth Histogram & Sightline Stats ---
// Stats Buffer layout (72 uints):
//   [0..63] : 64 linear-depth histogram bins spanning [0.03m .. 1.60m]
//   [64]    : totalValidCount (pixels in [0.03m .. 1.60m])
//   [65]    : minZ_mm (atomic min in tenths of mm, init = 0x7FFFFFFF)
//   [66]    : maxZ_mm (atomic max in tenths of mm, init = 0)
//   [67]    : centerSum_mm (sum of depth in tenths of mm in central 8% sight ring)
//   [68]    : centerCount (valid pixels in central 8% sight ring)
//   [69]    : farReticleCount (valid pixels with z > 1.60m, e.g. parallax holo)
Texture2D<float>         gVmDepthIn      : register(t0);
RWStructuredBuffer<uint> gVmStatsOut     : register(u0);

[numthreads(64, 1, 1)]
void CS_VmClearStats(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x < 72)
    {
        gVmStatsOut[tid.x] = (tid.x == 65) ? 0x7FFFFFFFu : 0u;
    }
}

[numthreads(8, 8, 1)]
void CS_VmDepthStats(uint3 tid : SV_DispatchThreadID)
{
    // Sample every 2nd pixel in X and Y (quarter-res grid -> ~0.015ms!)
    uint2 px = tid.xy * 2;
    if (px.x >= gWidth || px.y >= gHeight)
        return;

    float rawD = gVmDepthIn.Load(int3(px, 0));
    if (IsEmptyDepth(rawD))
        return;

    float linZ = RawDepthToLinearEye(rawD);
    float farCutoff = max(gVmCurveParams.y, 1.4);

    if (linZ > farCutoff)
    {
        InterlockedAdd(gVmStatsOut[69], 1);
        return;
    }

    if (linZ < 0.03)
        return;

    float norm = saturate((linZ - 0.03) / (farCutoff - 0.03));
    uint bin = min((uint)(norm * 64.0), 63);
    uint zTenthMm = (uint)clamp(linZ * 10000.0, 1.0, 1000000.0);

    InterlockedAdd(gVmStatsOut[bin], 1);
    InterlockedAdd(gVmStatsOut[64], 1);
    InterlockedMin(gVmStatsOut[65], zTenthMm);
    InterlockedMax(gVmStatsOut[66], zTenthMm);

    // Central sightline window (inner 10% around crosshair) captures front sight / optic depth
    float2 uv = (float2(px) + 0.5) * gInvRes.xy;
    float2 dCenter = abs(uv - 0.5);
    if (dCenter.x <= 0.06 && dCenter.y <= 0.06)
    {
        InterlockedAdd(gVmStatsOut[67], zTenthMm);
        InterlockedAdd(gVmStatsOut[68], 1);
    }
}

// --- PASS 1: Hardware Depth -> Bulletproof Alpha Mask + Near-Field CoC ---
// Output: RG16F (r = nearCoC in full-res pixels [0..gMaxNearCoC], g = vmMask 0 or 1)
RWTexture2D<float2> gVmCocOut : register(u0);

[numthreads(8, 8, 1)]
void CS_VmCoCAndMask(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= gWidth || tid.y >= gHeight)
        return;

    float rawD = gVmDepthIn.Load(int3(tid.xy, 0));
    if (IsEmptyDepth(rawD))
    {
        gVmCocOut[tid.xy] = float2(0.0, 0.0);
        return;
    }

    float linZ = RawDepthToLinearEye(rawD);
    float focusZ = max(gVmFocusZ, 0.15);
    float deadbandZ = focusZ * saturate(gFocusDeadband);
    float startBlurZ = max(focusZ - deadbandZ, 0.06);

    float nearCoC = 0.0;
    if (linZ < startBlurZ && gNearStrength > 0.001)
    {
        // Physically-based thin-lens perspective near-field ramp:
        // CoC increases steeply as weapon parts approach the eye (rear sight / optic bezel / wrist).
        float opticalRatio = (startBlurZ - linZ) / max(linZ, 0.045);
        float curvePow = max(gVmCurveParams.x, 0.5);
        float shaped = pow(max(opticalRatio, 0.0), curvePow);
        nearCoC = min(shaped * gVmNearSlope * gNearStrength, gMaxNearCoC);
    }

    gVmCocOut[tid.xy] = float2(nearCoC, 1.0);
}

// --- PASS 2: 8x8 Tile CoC Reduction ---
Texture2D<float2>   gVmCocIn     : register(t0);
RWTexture2D<float2> gVmTileOut   : register(u0); // r = maxNearCoC, g = maxMask

groupshared float gsTileMaxCoc[64];
groupshared float gsTileMaxMask[64];

[numthreads(8, 8, 1)]
void CS_VmTileCoC(uint3 gid : SV_GroupID, uint3 gtid : SV_GroupThreadID, uint3 tid : SV_DispatchThreadID)
{
    uint idx = gtid.y * 8 + gtid.x;
    float2 val = float2(0.0, 0.0);
    if (tid.x < gWidth && tid.y < gHeight)
    {
        val = gVmCocIn.Load(int3(tid.xy, 0));
    }
    gsTileMaxCoc[idx]  = val.x;
    gsTileMaxMask[idx] = val.y;
    GroupMemoryBarrierWithGroupSync();

    [unroll]
    for (uint stride = 32; stride > 0; stride >>= 1)
    {
        if (idx < stride)
        {
            gsTileMaxCoc[idx]  = max(gsTileMaxCoc[idx],  gsTileMaxCoc[idx + stride]);
            gsTileMaxMask[idx] = max(gsTileMaxMask[idx], gsTileMaxMask[idx + stride]);
        }
        GroupMemoryBarrierWithGroupSync();
    }

    if (idx == 0 && gid.x < gTileWidth && gid.y < gTileHeight)
    {
        gVmTileOut[gid.xy] = float2(gsTileMaxCoc[0], gsTileMaxMask[0]);
    }
}

// --- PASS 3: Tile Dilation (5x5 neighborhood covers up to 24px full-res near-field bleed!) ---
Texture2D<float2>   gVmTileIn         : register(t0);
RWTexture2D<float2> gVmTileDilatedOut : register(u0);

[numthreads(8, 8, 1)]
void CS_VmTileDilate(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= gTileWidth || tid.y >= gTileHeight)
        return;

    int radius = (gMaxNearCoC > 14.0) ? 2 : 1;
    float maxCoc = 0.0;
    float maxMask = 0.0;

    for (int dy = -radius; dy <= radius; dy++)
    {
        int ty = clamp((int)tid.y + dy, 0, (int)gTileHeight - 1);
        for (int dx = -radius; dx <= radius; dx++)
        {
            int tx = clamp((int)tid.x + dx, 0, (int)gTileWidth - 1);
            float2 t = gVmTileIn.Load(int3(tx, ty, 0));
            maxCoc  = max(maxCoc,  t.x);
            maxMask = max(maxMask, t.y);
        }
    }

    gVmTileDilatedOut[tid.xy] = float2(maxCoc, maxMask);
}

// --- PASS 4: Half-Res Prefilter (Premultiplied Alpha + Karis Anti-Flicker) ---
Texture2D<float4>   gVmColorIn       : register(t0);
Texture2D<float2>   gVmCocPrefIn     : register(t1);
RWTexture2D<float4> gVmHalfColorOut  : register(u0); // Premultiplied RGB + Alpha
RWTexture2D<float>  gVmHalfCocOut    : register(u1); // Half-res near CoC (in half-res px)

[numthreads(8, 8, 1)]
void CS_VmPrefilter(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= gHalfWidth || tid.y >= gHalfHeight)
        return;

    uint2 basePx = tid.xy * 2;
    float3 accumColor  = float3(0.0, 0.0, 0.0);
    float  accumWeight = 0.0;
    float  maxCoc      = 0.0;
    float  cocSum      = 0.0;
    float  maskCount   = 0.0;

    [unroll]
    for (uint oy = 0; oy < 2; oy++)
    {
        [unroll]
        for (uint ox = 0; ox < 2; ox++)
        {
            uint2 p = min(basePx + uint2(ox, oy), uint2(gWidth - 1, gHeight - 1));
            float3 col = SanitizeColor(gVmColorIn.Load(int3(p, 0)).rgb);
            float2 cm  = gVmCocPrefIn.Load(int3(p, 0));
            float  coc = cm.x;
            float  msk = cm.y;

            if (msk > 0.5)
            {
                float w = ComputeKarisWeight(col);
                accumColor  += col * w;
                accumWeight += w;
                maxCoc = max(maxCoc, coc);
                cocSum += coc;
                maskCount += 1.0;
            }
        }
    }

    float outAlpha = maskCount * 0.25;
    float3 avgColor = (accumWeight > 1e-5) ? (accumColor / accumWeight) : float3(0.0, 0.0, 0.0);
    float3 outPremul = avgColor * outAlpha;

    // Preserve clean color normalization when mixed with empty pixels
    float avgCoc = (maskCount > 0.5) ? (cocSum / maskCount) : 0.0;
    // Slight bias toward maxCoc ensures thin rear-sight edges expand cleanly
    float halfCoc = lerp(avgCoc, maxCoc, 0.65) * 0.5;

    gVmHalfColorOut[tid.xy] = float4(outPremul, outAlpha);
    gVmHalfCocOut[tid.xy]   = halfCoc;
}

// --- PASS 5: Concentric Circular/Polygonal Near-Field Gather-as-Scatter Bokeh ---
Texture2D<float4>   gVmHalfColorIn  : register(t0);
Texture2D<float>    gVmHalfCocIn    : register(t1);
Texture2D<float2>   gVmTileDilIn    : register(t2);
SamplerState        gLinearClamp    : register(s0);
SamplerState        gPointClamp     : register(s1);
RWTexture2D<float4> gVmBokehOut     : register(u0); // Premultiplied RGBA

[numthreads(8, 8, 1)]
void CS_VmBokeh(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= gHalfWidth || tid.y >= gHalfHeight)
        return;

    uint2 tileCoord = min((tid.xy * 2) / 8, uint2(gTileWidth - 1, gTileHeight - 1));
    float2 tileInfo = gVmTileDilIn.Load(int3(tileCoord, 0));
    float tileMaxNearHalf = tileInfo.x * 0.5;

    if (tileMaxNearHalf <= 0.25)
    {
        gVmBokehOut[tid.xy] = float4(0.0, 0.0, 0.0, 0.0);
        return;
    }

    float2 uv = (float2(tid.xy) + 0.5) * gInvRes.zw;
    float4 centerCol = gVmHalfColorIn.Load(int3(tid.xy, 0));
    float  centerCoc = gVmHalfCocIn.Load(int3(tid.xy, 0));

    uint  numRings  = GetRingCountForTier(gQualityTier);
    float invRings  = rcp((float)numRings);
    float baseAngle = InterleavedGradientNoise(float2(tid.xy) + gVmCurveParams.w * 5.588238) * MW_TWO_PI;
    float2 texel    = gInvRes.zw;
    float chromaOffset = gChromaticFringing * 0.08;

    float3 finalRgb   = float3(0.0, 0.0, 0.0);
    float  finalAlpha = 0.0;

    // ------------------------------------------------------------------------
    // CASE A: Pixel lies ON the blurred weapon (centerCol.a > 0.05 && centerCoc > 0.20).
    // Gather over THIS pixel's own optical disc radius (R = centerCoc) so:
    //  1) Deep solid gun interior (distance to edge > centerCoc) hits 100% gun -> alpha = 1.0 (ZERO see-through!)
    //  2) Silhouette edge (within centerCoc of empty space) hits ~50% gun -> exact semi-transparent MW2019 edge!
    // ------------------------------------------------------------------------
    if (centerCol.a > 0.05 && centerCoc > 0.20)
    {
        float localR = max(centerCoc, 0.5);
        float3 accumRgb   = centerCol.rgb;
        float  accumAlpha = centerCol.a;
        float  totalW     = 1.0;

        for (uint ring = 1; ring <= numRings; ring++)
        {
            float normR = (float)ring * invRings;
            uint  tapsInRing = 6 * ring;
            float angleStep = MW_TWO_PI / (float)tapsInRing;
            float ringAngleOffset = baseAngle + (float)ring * 0.5235987;

            for (uint s = 0; s < tapsInRing; s++)
            {
                float a = ringAngleOffset + (float)s * angleStep;
                float2 rawDir = float2(cos(a), sin(a));
                float2 shapedOffset = MapApertureShape(rawDir, normR);
                float  catsEye = ComputeCatsEyeWeight(uv, rawDir, normR);

                float2 pxOffset = shapedOffset * localR;
                float2 sampleUv = clamp(uv + pxOffset * texel, texel * 0.5, 1.0 - texel * 0.5);

                float4 sCol = gVmHalfColorIn.SampleLevel(gLinearClamp, sampleUv, 0);
                if (chromaOffset > 0.001 && localR > 1.5 && sCol.a > 0.05)
                {
                    float2 uvR = clamp(uv + pxOffset * (1.0 + chromaOffset) * texel, texel * 0.5, 1.0 - texel * 0.5);
                    float2 uvB = clamp(uv + pxOffset * (1.0 - chromaOffset) * texel, texel * 0.5, 1.0 - texel * 0.5);
                    sCol.r = gVmHalfColorIn.SampleLevel(gLinearClamp, uvR, 0).r;
                    sCol.b = gVmHalfColorIn.SampleLevel(gLinearClamp, uvB, 0).b;
                }

                // Every gun sample inside localR contributes its premultiplied color & alpha;
                // empty background samples contribute 0 while still counting toward totalW (producing soft edges!).
                accumRgb   += sCol.rgb * catsEye;
                accumAlpha += sCol.a   * catsEye;
                totalW     += catsEye;
            }
        }

        float invT = rcp(max(totalW, 1e-5));
        finalRgb   = accumRgb * invT;
        finalAlpha = saturate(accumAlpha * invT);
    }

    // ------------------------------------------------------------------------
    // CASE B: Exterior background pixel (centerCol.a <= 0.05) OR sharp front-sight pixel
    // (centerCoc <= 0.20) where a NEARER blurry gun part (rear sight / optic bezel) bleeds over!
    // Uses area-normalized gather-as-scatter weight (gatherR / sCoc)^2 so smaller-CoC edges
    // inside a large-CoC tile still bleed continuously with zero discontinuity at the silhouette.
    // ------------------------------------------------------------------------
    if (centerCol.a <= 0.05 || centerCoc <= 0.20)
    {
        float gatherRadius = tileMaxNearHalf;
        float3 bleedRgb   = float3(0.0, 0.0, 0.0);
        float  bleedAlpha = 0.0;
        float  totalDiscW = 1.0; // center tap is non-blurry/empty, still part of disc area

        for (uint ring = 1; ring <= numRings; ring++)
        {
            float normR = (float)ring * invRings;
            float sampleDistPx = normR * gatherRadius;
            uint  tapsInRing = 6 * ring;
            float angleStep = MW_TWO_PI / (float)tapsInRing;
            float ringAngleOffset = baseAngle + (float)ring * 0.5235987;

            for (uint s = 0; s < tapsInRing; s++)
            {
                float a = ringAngleOffset + (float)s * angleStep;
                float2 rawDir = float2(cos(a), sin(a));
                float2 shapedOffset = MapApertureShape(rawDir, normR);
                float  catsEye = ComputeCatsEyeWeight(uv, rawDir, normR);

                float2 pxOffset = shapedOffset * gatherRadius;
                float2 sampleUv = clamp(uv + pxOffset * texel, texel * 0.5, 1.0 - texel * 0.5);

                float4 sCol = gVmHalfColorIn.SampleLevel(gLinearClamp, sampleUv, 0);
                float  sCoc = gVmHalfCocIn.SampleLevel(gPointClamp, sampleUv, 0);

                // Only blurry weapon pixels whose bokeh disc actually reaches this pixel contribute!
                // Sharp front sights (sCoc ~ 0) and empty pixels (sCol.a ~ 0) contribute ZERO!
                float sActive = smoothstep(0.35, 1.25, sCoc) * smoothstep(0.05, 0.35, sCol.a);
                float overlap = smoothstep(sampleDistPx - 0.85, sampleDistPx + 0.85, sCoc) * sActive;

                if (overlap > 0.001)
                {
                    // Area-preserving density normalization: compensate for sampling over gatherRadius >= sCoc
                    float ratio = gatherRadius / max(sCoc, 1.0);
                    float areaScale = min(ratio * ratio, 10.0);
                    float contrib = overlap * catsEye * areaScale;

                    if (chromaOffset > 0.001 && sCoc > 1.5)
                    {
                        float2 uvR = clamp(uv + pxOffset * (1.0 + chromaOffset) * texel, texel * 0.5, 1.0 - texel * 0.5);
                        float2 uvB = clamp(uv + pxOffset * (1.0 - chromaOffset) * texel, texel * 0.5, 1.0 - texel * 0.5);
                        sCol.r = gVmHalfColorIn.SampleLevel(gLinearClamp, uvR, 0).r;
                        sCol.b = gVmHalfColorIn.SampleLevel(gLinearClamp, uvB, 0).b;
                    }

                    bleedRgb   += sCol.rgb * contrib;
                    bleedAlpha += sCol.a   * contrib;
                }
                totalDiscW += catsEye;
            }
        }

        float invTotal = rcp(max(totalDiscW, 1e-5));
        float rawAlpha = bleedAlpha * invTotal * gBokehGain;
        float clampedAlpha = min(rawAlpha, 0.60); // Exterior scatter never turns solid opaque
        float alphaScale = (rawAlpha > 1e-5) ? (clampedAlpha / rawAlpha) : 0.0;
        finalRgb   = (bleedRgb * invTotal * gBokehGain) * alphaScale;
        finalAlpha = saturate(clampedAlpha);
    }

    gVmBokehOut[tid.xy] = SanitizeColor4(float4(finalRgb, finalAlpha));
}

// --- PASS 6: 3x3 Tent / Morphological Hole-Fill ---
Texture2D<float4>   gVmBokehIn  : register(t0);
RWTexture2D<float4> gVmFillOut  : register(u0);

[numthreads(8, 8, 1)]
void CS_VmFloodFill(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= gHalfWidth || tid.y >= gHalfHeight)
        return;

    // 3x3 Gaussian-tent filter smooths sparse concentric ring taps into creamy MW2019 bokeh
    static const float kWeights[3] = { 0.25, 0.5, 0.25 };
    float4 sum = float4(0.0, 0.0, 0.0, 0.0);
    float4 maxNeighbor = float4(0.0, 0.0, 0.0, 0.0);

    [unroll]
    for (int dy = -1; dy <= 1; dy++)
    {
        int py = clamp((int)tid.y + dy, 0, (int)gHalfHeight - 1);
        [unroll]
        for (int dx = -1; dx <= 1; dx++)
        {
            int px = clamp((int)tid.x + dx, 0, (int)gHalfWidth - 1);
            float4 c = gVmBokehIn.Load(int3(px, py, 0));
            float w = kWeights[dy + 1] * kWeights[dx + 1];
            sum += c * w;
            maxNeighbor = max(maxNeighbor, c);
        }
    }

    // Subtle morphological boost (15%) fills tiny high-radius gaps without bloating silhouettes
    float4 filled = lerp(sum, maxNeighbor, 0.12);
    gVmFillOut[tid.xy] = SanitizeColor4(filled);
}

// --- PASS 7: Full-Res Premultiplied Alpha-Over Composite onto World Snapshot ---
Texture2D<float4>   gWorldSnapIn  : register(t0);
Texture2D<float4>   gVmSharpIn    : register(t1);
Texture2D<float2>   gVmCocCompIn  : register(t2);
Texture2D<float4>   gVmBlurFillIn : register(t3);
Texture2D<float2>   gVmTileCompIn : register(t4);
Texture2D<float>    gVmDepthComp  : register(t5);
SamplerState        gCompLinear   : register(s0);
RWTexture2D<float4> gVmFinalOut   : register(u0);

[numthreads(8, 8, 1)]
void CS_VmComposite(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= gWidth || tid.y >= gHeight)
        return;

    float2 uv = (float2(tid.xy) + 0.5) * gInvRes.xy;
    float3 worldCol = SanitizeColor(gWorldSnapIn.Load(int3(tid.xy, 0)).rgb);
    float3 sharpVm  = SanitizeColor(gVmSharpIn.Load(int3(tid.xy, 0)).rgb);
    float2 cocMask  = gVmCocCompIn.Load(int3(tid.xy, 0));
    float  nearCoC  = cocMask.x;
    float  vmMask   = cocMask.y;

    // Unblurred baseline (for Before/After split view)
    float3 unblurred = lerp(worldCol, sharpVm, vmMask);

    // Sample creamy premultiplied near-field bokeh
    float4 nearBlur = SanitizeColor4(gVmBlurFillIn.SampleLevel(gCompLinear, uv, 0));

    // Physically continuous composite:
    // - On solid weapon pixels (vmMask > 0.5):
    //   * When nearCoC ~ 0 (front sight / barrel tip): sharpVm renders at 100% opacity, plus any nearer
    //     blurry rear-sight bokeh bleeding over it via premultiplied alpha-over.
    //   * As nearCoC increases across [0.5 .. 2.5]px: smoothly blends from sharpVm into nearBlur composited
    //     over worldCol. Deep inside solid gun body nearBlur.a == 1.0 (ZERO background bleed-through!),
    //     while within nearCoC pixels of the outer silhouette edge nearBlur.a tapers 1.0 -> 0.50 -> semi-transparent!
    // - On empty background pixels (vmMask == 0):
    //   * Premultiplied alpha-over composites exterior near-field bleed smoothly over crisp worldCol!
    float3 finalRgb;
    if (vmMask > 0.5)
    {
        float blurWeight = smoothstep(0.5, 2.5, nearCoC);
        float3 blurredOverWorld = nearBlur.rgb + worldCol * saturate(1.0 - nearBlur.a);
        // When pixel itself is crisp (blurWeight ~ 0), still allow a nearer blurred part (rear sight) to bleed over it
        float3 sharpWithNearBleed = nearBlur.rgb + sharpVm * saturate(1.0 - nearBlur.a);
        float3 sharpBase = (nearCoC <= 0.45) ? sharpWithNearBleed : sharpVm;
        finalRgb = lerp(sharpBase, blurredOverWorld, blurWeight);
    }
    else
    {
        finalRgb = nearBlur.rgb + worldCol * saturate(1.0 - nearBlur.a);
    }

    // Debug Visualizers
    if (gDebugMode == 1)
    {
        // Split-Screen: Left = Before (Raw), Right = After (MW2019 DoF)
        if (abs(uv.x - gSplitPos) < gInvRes.x * 1.5)
            finalRgb = float3(1.0, 0.85, 0.1);
        else if (uv.x < gSplitPos)
            finalRgb = unblurred;
    }
    else if (gDebugMode == 2)
    {
        // CoC Heatmap (Near CoC shown as Cyan->Blue; Focus=Green; World=Dimmed)
        float3 heat = (vmMask > 0.5)
            ? DebugCocHeatmap(-nearCoC, max(gMaxNearCoC, 4.0))
            : lerp(worldCol * 0.25, float3(0.15, 0.75, 1.0), nearBlur.a);
        finalRgb = heat;
    }
    else if (gDebugMode == 3)
    {
        // ViewModel Mask & Linear Depth Visualizer
        float rawD = gVmDepthComp.Load(int3(tid.xy, 0));
        float linZ = IsEmptyDepth(rawD) ? 0.0 : RawDepthToLinearEye(rawD);
        float normZ = saturate((linZ - max(gVmMinZ, 0.05)) / max(gVmFocusZ - gVmMinZ, 0.1));
        finalRgb = (vmMask > 0.5)
            ? float3(1.0 - normZ, normZ, saturate(nearCoC / max(gMaxNearCoC, 1.0)))
            : float3(0.04, 0.04, 0.06);
    }
    else if (gDebugMode == 4)
    {
        // Tile CoC Dilation Grid
        uint2 tileCoord = min(tid.xy / 8, uint2(gTileWidth - 1, gTileHeight - 1));
        float tileNear = gVmTileCompIn.Load(int3(tileCoord, 0)).x;
        float tNorm = saturate(tileNear / max(gMaxNearCoC, 1.0));
        bool border = (tid.x % 8 == 0) || (tid.y % 8 == 0);
        float3 gridCol = lerp(worldCol * 0.4, float3(0.0, 0.85, 1.0), tNorm * 0.75);
        finalRgb = border ? lerp(gridCol, float3(1.0, 1.0, 1.0), 0.18) : gridCol;
    }

    float3 outCol = SanitizeColor(finalRgb);
    if (fmod(floor(gFlags * 0.5), 2.0) > 0.5)
    {
        outCol = LinearToSRGB(outCol);
    }
    gVmFinalOut[tid.xy] = float4(outCol, 1.0);
}

// --- PASS 8A: MSAA Depth Resolve (Subsample 0 -> Single-Sample R32_FLOAT) ---
Texture2DMS<float>  gVmDepthMsIn        : register(t0);
RWTexture2D<float>  gVmDepthResolvedOut : register(u0);

[numthreads(8, 8, 1)]
void CS_VmResolveDepthMS(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= gWidth || tid.y >= gHeight)
        return;

    gVmDepthResolvedOut[tid.xy] = gVmDepthMsIn.Load(int2(tid.xy), 0);
}

// --- PASS 8B: Fullscreen Triangle Blit for MSAA / sRGB / BGRA / Non-UAV RTV Writeback ---
Texture2D<float4> gCopySrcTex : register(t0);

struct VsOutCopy
{
    float4 pos : SV_Position;
    float2 uv  : TEXCOORD0;
};

VsOutCopy VS_FullscreenTri(uint vid : SV_VertexID)
{
    VsOutCopy o;
    o.uv  = float2((vid << 1) & 2, vid & 2);
    o.pos = float4(o.uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
    return o;
}

float4 PS_CopyFinal(VsOutCopy input) : SV_Target
{
    int2 px = int2(input.pos.xy);
    return gCopySrcTex.Load(int3(px, 0));
}
