#ifndef MWDOF_COMMON_HLSLI
#define MWDOF_COMMON_HLSLI

static const float MW_PI     = 3.14159265359;
static const float MW_TWO_PI = 6.28318530718;

// 16-byte aligned Constant Buffer shared identically across C++, C#, and HLSL (160 bytes = 10 float4).
cbuffer MWDoFParams : register(b0)
{
    uint   gWidth;
    uint   gHeight;
    uint   gHalfWidth;
    uint   gHalfHeight;

    uint   gTileWidth;
    uint   gTileHeight;
    uint   gQualityTier;       // 0=Low(19), 1=Med(37), 2=High(61), 3=Ultra(91)
    uint   gDebugMode;         // 0=Final, 1=Split, 2=CoC, 3=MaskDepth, 4=TileGrid

    float  gNearClip;
    float  gFarClip;
    float  gIsReversedZ;       // 1.0 if D3D11 reversed-Z (near=1, far=0), else 0.0
    float  gSplitPos;          // 0..1 screen X split position for DebugMode 1

    float  gFocusDistance;     // World focus distance (meters) OR ViewModel focus plane (meters)
    float  gCocScale;          // Physical CoC scale in full-res pixels
    float  gMaxNearCoC;        // Max near blur radius (full-res pixels)
    float  gMaxFarCoC;         // Max far blur radius (full-res pixels)

    float  gFocusDeadband;     // Relative focus deadband (0..0.3)
    float  gNearStrength;      // 0..1 blend multiplier for near-field
    float  gFarStrength;       // 0..1 blend multiplier for far-field
    float  gHighlightBoost;    // 0..2 specular bokeh energy boost

    float  gBladeCount;        // 0=Circle, 5..9=Polygonal aperture blades
    float  gBladeCurvature;    // 0=Sharp polygon, 1=Fully circular
    float  gCatsEyeStrength;   // 0..1 optical vignetting cat's-eye near edges
    float  gChromaticFringing; // 0..1 subtle longitudinal bokeh chromatic fringing

    float  gVmMinZ;            // Measured ViewModel min linear Z (meters)
    float  gVmFocusZ;          // Calibrated ViewModel focus plane Z (meters)
    float  gVmMaxZ;            // Measured ViewModel max linear Z (meters)
    float  gVmNearSlope;       // ViewModel CoC ramp multiplier (pixels * m)

    float  gKarisWeight;       // 0..1 anti-flicker Karis weighting in prefilter
    float  gBokehGain;         // 0.5..2.0 bokeh alpha coverage gain for foreground bleed
    float  gAspect;            // width / height
    float  gFlags;             // Bitmask: bit0=isViewModelPass, bit1=srgbInput, bit2=disableNearBleedOverSharpVm

    float4 gInvRes;            // xy = 1/fullRes, zw = 1/halfRes
    float4 gVmCurveParams;     // x=nearPower (e.g. 1.0..1.4), y=farCutoffZ (1.6m), z=edgeSoftness, w=frameIndex
};

// Jorge Jimenez's Interleaved Gradient Noise (Call of Duty: Advanced Warfare / MW2019 IW8).
float InterleavedGradientNoise(float2 pixelCoord)
{
    float3 magic = float3(0.06711056, 0.00583715, 52.9829189);
    return frac(magic.z * frac(dot(pixelCoord, magic.xy)));
}

float Luminance(float3 c)
{
    return max(dot(c, float3(0.2126, 0.7152, 0.0722)), 0.0);
}

float3 SanitizeColor(float3 c)
{
    return (any(isnan(c)) || any(isinf(c))) ? float3(0.0, 0.0, 0.0) : clamp(c, 0.0, 64.0);
}

float4 SanitizeColor4(float4 c)
{
    return (any(isnan(c)) || any(isinf(c))) ? float4(0.0, 0.0, 0.0, 0.0) : float4(clamp(c.rgb, 0.0, 64.0), saturate(c.a));
}

float3 LinearToSRGB(float3 c)
{
    c = max(c, 0.0);
    return (c <= 0.0031308) ? (c * 12.92) : (1.055 * pow(c, 1.0 / 2.4) - 0.055);
}

bool IsEmptyDepth(float rawDepth)
{
    if (gIsReversedZ > 0.5)
        return rawDepth <= 1e-6;
    else
        return rawDepth >= (1.0 - 1e-6);
}

float RawDepthToLinearEye(float rawDepth)
{
    float n = max(gNearClip, 0.001);
    float f = max(gFarClip, n + 0.1);
    float d = saturate(rawDepth);
    if (gIsReversedZ > 0.5)
    {
        float denom = n + d * (f - n);
        return (n * f) / max(denom, 1e-6);
    }
    else
    {
        float denom = f - d * (f - n);
        return (n * f) / max(denom, 1e-6);
    }
}

// Karis + HDR specular preservation weight for anti-flicker downsampling.
float ComputeKarisWeight(float3 rgb)
{
    float luma = Luminance(rgb);
    float karis = rcp(1.0 + luma);
    float boost = 1.0 + gHighlightBoost * smoothstep(0.65, 1.8, luma);
    return lerp(1.0, karis, saturate(gKarisWeight)) * boost;
}

// Maps a unit-circle offset (dir * normRadius) to an aperture polygon with blade curvature.
float2 MapApertureShape(float2 dir, float normRadius)
{
    if (gBladeCount < 3.0 || gBladeCurvature >= 0.99)
    {
        return dir * normRadius;
    }
    float angle = atan2(dir.y, dir.x);
    float sector = MW_TWO_PI / gBladeCount;
    float localAngle = fmod(angle + MW_TWO_PI + sector * 0.5, sector) - sector * 0.5;
    float polyRadius = cos(sector * 0.5) / max(cos(localAngle), 0.2);
    // Normalize so polygon stays within unit radius
    polyRadius *= cos(sector * 0.5);
    float shaped = lerp(polyRadius, 1.0, saturate(gBladeCurvature));
    return dir * (normRadius * shaped);
}

// Optical Cat's-Eye vignetting: clips bokeh samples on the outer radial side near screen corners.
float ComputeCatsEyeWeight(float2 uv, float2 sampleDir, float normRadius)
{
    if (gCatsEyeStrength <= 0.001)
    {
        return 1.0;
    }
    float2 fromCenter = (uv - 0.5) * float2(max(gAspect, 0.5), 1.0);
    float dist = length(fromCenter);
    if (dist < 0.05)
    {
        return 1.0;
    }
    float2 radialDir = fromCenter / dist;
    float proj = dot(sampleDir * normRadius, radialDir);
    // Shift pupil clipping center outward proportionally to distance from screen center
    float clipThreshold = 1.0 - dist * gCatsEyeStrength * 0.85;
    return smoothstep(clipThreshold + 0.18, clipThreshold - 0.12, proj);
}

uint GetRingCountForTier(uint tier)
{
    if (tier == 0) return 2; // 19 taps
    if (tier == 1) return 3; // 37 taps
    if (tier == 2) return 4; // 61 taps
    return 5;                // 91 taps
}

float3 DebugCocHeatmap(float signedCoc, float maxRadius)
{
    float norm = clamp(signedCoc / max(maxRadius, 1.0), -1.0, 1.0);
    if (abs(norm) < 0.04)
    {
        return float3(0.08, 0.85, 0.25); // Crisp In-Focus = Emerald Green
    }
    else if (norm < 0.0)
    {
        // Near-Field = Deep Cyan -> Electric Blue
        float t = saturate(-norm);
        return lerp(float3(0.05, 0.75, 0.85), float3(0.15, 0.35, 1.0), t);
    }
    else
    {
        // Far-Field = Warm Amber -> Crimson Red
        float t = saturate(norm);
        return lerp(float3(0.95, 0.72, 0.12), float3(0.95, 0.15, 0.10), t);
    }
}

#endif // MWDOF_COMMON_HLSLI
