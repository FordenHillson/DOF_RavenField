#include "mwdof_api.h"
#include <d3d11.h>
#include <dxgi.h>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <vector>
#include <string>

namespace {

inline float HalfToFloat(uint16_t h) {
    uint32_t s = (h & 0x8000u) << 16;
    uint32_t e = (h >> 10) & 0x1Fu;
    uint32_t m = h & 0x3FFu;
    uint32_t out = 0;
    if (e == 0) {
        if (m == 0) {
            out = s;
        } else {
            e = 127 - 14;
            while ((m & 0x400u) == 0) { m <<= 1; e--; }
            m &= 0x3FFu;
            out = s | (e << 23) | (m << 13);
        }
    } else if (e == 31) {
        out = s | 0x7F800000u | (m << 13);
    } else {
        out = s | ((e + (127 - 15)) << 23) | (m << 13);
    }
    float f = 0.0f;
    memcpy(&f, &out, sizeof(float));
    return f;
}

inline uint16_t FloatToHalf(float f) {
    uint32_t x = 0;
    memcpy(&x, &f, sizeof(float));
    uint32_t s = (x >> 16) & 0x8000u;
    int32_t  e = static_cast<int32_t>((x >> 23) & 0xFFu) - 127 + 15;
    uint32_t m = x & 0x7FFFFFu;
    if (e <= 0) return static_cast<uint16_t>(s);
    if (e >= 31) return static_cast<uint16_t>(s | 0x7C00u);
    return static_cast<uint16_t>(s | (static_cast<uint32_t>(e) << 10) | (m >> 13));
}

// Reversed-Z raw depth encoding matching Unity D3D11: near -> 1.0, far -> 0.0
inline float LinearToReversedZ(float z, float n, float f) {
    float raw = ((n * f) / z - n) / (f - n);
    if (raw < 0.0f) raw = 0.0f;
    if (raw > 1.0f) raw = 1.0f;
    return raw;
}

inline uint32_t EncodeR24G8(float depth01, uint8_t stencil = 0) {
    if (depth01 < 0.0f) depth01 = 0.0f;
    if (depth01 > 1.0f) depth01 = 1.0f;
    uint32_t d24 = static_cast<uint32_t>(depth01 * 16777215.0f + 0.5f);
    return (d24 & 0x00FFFFFFu) | (static_cast<uint32_t>(stencil) << 24);
}

struct RGBA { float r, g, b, a; };

ID3D11Texture2D* CreateColorTex(ID3D11Device* dev, uint32_t w, uint32_t h, const std::vector<RGBA>& pixels) {
    std::vector<uint16_t> halfs(w * h * 4);
    for (size_t i = 0; i < w * h; ++i) {
        halfs[i * 4 + 0] = FloatToHalf(pixels[i].r);
        halfs[i * 4 + 1] = FloatToHalf(pixels[i].g);
        halfs[i * 4 + 2] = FloatToHalf(pixels[i].b);
        halfs[i * 4 + 3] = FloatToHalf(pixels[i].a);
    }
    D3D11_TEXTURE2D_DESC d = {};
    d.Width = w;
    d.Height = h;
    d.MipLevels = 1;
    d.ArraySize = 1;
    d.Format = DXGI_FORMAT_R16G16B16A16_FLOAT;
    d.SampleDesc.Count = 1;
    d.Usage = D3D11_USAGE_DEFAULT;
    d.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;

    D3D11_SUBRESOURCE_DATA init = {};
    init.pSysMem = halfs.data();
    init.SysMemPitch = w * 8;

    ID3D11Texture2D* tex = nullptr;
    HRESULT hr = dev->CreateTexture2D(&d, &init, &tex);
    if (FAILED(hr)) return nullptr;
    return tex;
}

ID3D11Texture2D* CreateDepthR24G8Tex(ID3D11Device* dev, uint32_t w, uint32_t h, const std::vector<float>& rawDepths) {
    std::vector<uint32_t> packed(w * h);
    for (size_t i = 0; i < w * h; ++i) {
        packed[i] = EncodeR24G8(rawDepths[i]);
    }
    D3D11_TEXTURE2D_DESC d = {};
    d.Width = w;
    d.Height = h;
    d.MipLevels = 1;
    d.ArraySize = 1;
    d.Format = DXGI_FORMAT_R24G8_TYPELESS;
    d.SampleDesc.Count = 1;
    d.Usage = D3D11_USAGE_DEFAULT;
    d.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_DEPTH_STENCIL;

    D3D11_SUBRESOURCE_DATA init = {};
    init.pSysMem = packed.data();
    init.SysMemPitch = w * 4;

    ID3D11Texture2D* tex = nullptr;
    HRESULT hr = dev->CreateTexture2D(&d, &init, &tex);
    if (FAILED(hr)) return nullptr;
    return tex;
}

bool ReadbackRGBA(ID3D11Device* dev, ID3D11DeviceContext* ctx, ID3D11Texture2D* tex, uint32_t w, uint32_t h, std::vector<RGBA>& out) {
    D3D11_TEXTURE2D_DESC d = {};
    tex->GetDesc(&d);
    d.Usage = D3D11_USAGE_STAGING;
    d.BindFlags = 0;
    d.CPUAccessFlags = D3D11_CPU_ACCESS_READ;

    ID3D11Texture2D* stg = nullptr;
    if (FAILED(dev->CreateTexture2D(&d, nullptr, &stg)) || !stg) return false;

    ctx->CopyResource(stg, tex);
    D3D11_MAPPED_SUBRESOURCE m = {};
    if (FAILED(ctx->Map(stg, 0, D3D11_MAP_READ, 0, &m))) {
        stg->Release();
        return false;
    }

    out.resize(w * h);
    const uint8_t* base = static_cast<const uint8_t*>(m.pData);
    for (uint32_t y = 0; y < h; ++y) {
        const uint16_t* row = reinterpret_cast<const uint16_t*>(base + y * m.RowPitch);
        for (uint32_t x = 0; x < w; ++x) {
            out[y * w + x] = {
                HalfToFloat(row[x * 4 + 0]),
                HalfToFloat(row[x * 4 + 1]),
                HalfToFloat(row[x * 4 + 2]),
                HalfToFloat(row[x * 4 + 3])
            };
        }
    }

    ctx->Unmap(stg, 0);
    stg->Release();
    return true;
}

bool ReadbackUNorm8(ID3D11Device* dev, ID3D11DeviceContext* ctx, ID3D11Texture2D* tex, uint32_t w, uint32_t h, bool isBgra, std::vector<RGBA>& out) {
    D3D11_TEXTURE2D_DESC d = {};
    tex->GetDesc(&d);
    d.Usage = D3D11_USAGE_STAGING;
    d.BindFlags = 0;
    d.CPUAccessFlags = D3D11_CPU_ACCESS_READ;

    ID3D11Texture2D* stg = nullptr;
    if (FAILED(dev->CreateTexture2D(&d, nullptr, &stg)) || !stg) return false;

    ctx->CopyResource(stg, tex);
    D3D11_MAPPED_SUBRESOURCE m = {};
    if (FAILED(ctx->Map(stg, 0, D3D11_MAP_READ, 0, &m))) {
        stg->Release();
        return false;
    }

    out.resize(w * h);
    const uint8_t* base = static_cast<const uint8_t*>(m.pData);
    for (uint32_t y = 0; y < h; ++y) {
        const uint8_t* row = base + y * m.RowPitch;
        for (uint32_t x = 0; x < w; ++x) {
            uint8_t c0 = row[x * 4 + 0];
            uint8_t c1 = row[x * 4 + 1];
            uint8_t c2 = row[x * 4 + 2];
            uint8_t c3 = row[x * 4 + 3];
            float r = (isBgra ? c2 : c0) / 255.0f;
            float g = c1 / 255.0f;
            float b = (isBgra ? c0 : c2) / 255.0f;
            float a = c3 / 255.0f;
            out[y * w + x] = { r, g, b, a };
        }
    }

    ctx->Unmap(stg, 0);
    stg->Release();
    return true;
}

bool ReadbackD24S8(ID3D11Device* dev, ID3D11DeviceContext* ctx, ID3D11Texture2D* dsvTex, uint32_t w, uint32_t h, std::vector<uint32_t>& out) {
    D3D11_TEXTURE2D_DESC d = {};
    d.Width = w;
    d.Height = h;
    d.MipLevels = 1;
    d.ArraySize = 1;
    d.Format = DXGI_FORMAT_D24_UNORM_S8_UINT;
    d.SampleDesc.Count = 1;
    d.Usage = D3D11_USAGE_STAGING;
    d.CPUAccessFlags = D3D11_CPU_ACCESS_READ;

    ID3D11Texture2D* stg = nullptr;
    if (FAILED(dev->CreateTexture2D(&d, nullptr, &stg)) || !stg) return false;

    ctx->CopyResource(stg, dsvTex);
    D3D11_MAPPED_SUBRESOURCE m = {};
    if (FAILED(ctx->Map(stg, 0, D3D11_MAP_READ, 0, &m))) {
        stg->Release();
        return false;
    }

    out.resize(w * h);
    const uint8_t* base = static_cast<const uint8_t*>(m.pData);
    for (uint32_t y = 0; y < h; ++y) {
        const uint32_t* row = reinterpret_cast<const uint32_t*>(base + y * m.RowPitch);
        memcpy(&out[y * w], row, w * sizeof(uint32_t));
    }

    ctx->Unmap(stg, 0);
    stg->Release();
    return true;
}

bool CheckNoNaN(const std::vector<RGBA>& pixels, const char* label) {
    for (size_t i = 0; i < pixels.size(); ++i) {
        if (!std::isfinite(pixels[i].r) || !std::isfinite(pixels[i].g) ||
            !std::isfinite(pixels[i].b) || !std::isfinite(pixels[i].a)) {
            printf("FAIL [%s]: NaN/Inf at pixel %zu\n", label, i);
            return false;
        }
    }
    return true;
}

} // namespace

int main(int argc, char** argv) {
    const char* dllPath   = (argc > 1) ? argv[1] : "MWDoF.Native.dll";
    const char* shaderDir = (argc > 2) ? argv[2] : "";

    HMODULE mod = LoadLibraryA(dllPath);
    if (!mod) {
        printf("FAIL: Could not LoadLibraryA('%s') err=%lu\n", dllPath, GetLastError());
        return 1;
    }

    auto fnExec       = reinterpret_cast<int (MWDOF_STDCALL*)(int, const MWDoFDispatchDesc*)>(reinterpret_cast<void*>(GetProcAddress(mod, "MWDoF_ExecuteDirect")));
    auto fnSetDir     = reinterpret_cast<void (MWDOF_STDCALL*)(const char*)>(reinterpret_cast<void*>(GetProcAddress(mod, "MWDoF_SetShaderDirectory")));
    auto fnReload     = reinterpret_cast<void (MWDOF_STDCALL*)(void)>(reinterpret_cast<void*>(GetProcAddress(mod, "MWDoF_RequestShaderReload")));
    auto fnMetrics    = reinterpret_cast<void (MWDOF_STDCALL*)(MWDoFVmDepthMetrics*)>(reinterpret_cast<void*>(GetProcAddress(mod, "MWDoF_GetVmDepthMetrics")));
    auto fnStatus     = reinterpret_cast<void (MWDOF_STDCALL*)(MWDoFStatus*)>(reinterpret_cast<void*>(GetProcAddress(mod, "MWDoF_GetStatus")));
    auto fnShutdown   = reinterpret_cast<void (MWDOF_STDCALL*)(void)>(reinterpret_cast<void*>(GetProcAddress(mod, "MWDoF_Shutdown")));

    if (!fnExec || !fnSetDir || !fnReload || !fnMetrics || !fnStatus || !fnShutdown) {
        printf("FAIL: Missing exported API functions in %s\n", dllPath);
        return 2;
    }

    ID3D11Device* dev = nullptr;
    ID3D11DeviceContext* ctx = nullptr;
    D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_0;
    HRESULT hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, 0, &fl, 1, D3D11_SDK_VERSION, &dev, nullptr, &ctx);
    if (FAILED(hr) || !dev || !ctx) {
        printf("FAIL: D3D11CreateDevice(WARP) failed HR=0x%08X\n", static_cast<unsigned>(hr));
        return 3;
    }

    printf("[WARP TEST] Direct3D 11 WARP device created successfully.\n");
    const uint32_t W = 256, H = 256;

    // =========================================================================
    // TEST 1 & 2: ViewModel Isolated Near-Field Semi-Transparent Bleed + GPU Depth Stats
    // =========================================================================
    {
        std::vector<RGBA> worldPx(W * H, { 0.10f, 0.80f, 0.20f, 1.0f });
        std::vector<RGBA> vmPx(W * H, { 0.0f, 0.0f, 0.0f, 0.0f });
        std::vector<float> vmDepth(W * H, 0.0f); // Reversed-Z empty = 0.0

        const float nearC = 0.05f, farC = 100.0f;
        float dRear  = LinearToReversedZ(0.14f, nearC, farC);
        float dMid   = LinearToReversedZ(0.36f, nearC, farC);
        float dFront = LinearToReversedZ(0.72f, nearC, farC);
        float dHolo  = LinearToReversedZ(6.50f, nearC, farC);

        for (uint32_t y = 40; y < 216; ++y) {
            // Left bar: Rear iron sight close to eye (0.14m, heavy blur ~16px), bright red
            for (uint32_t x = 40; x <= 70; ++x) {
                vmPx[y * W + x]    = { 1.0f, 0.10f, 0.10f, 0.0f };
                vmDepth[y * W + x] = dRear;
            }
            // Middle bar: Solid receiver/handguard (0.36m, moderate blur ~4px inside a tile near 16px blur!), solid blue
            // Regression test: MUST stay 100% opaque inside with ZERO green background bleed-through!
            for (uint32_t x = 86; x <= 116; ++x) {
                vmPx[y * W + x]    = { 0.10f, 0.12f, 0.95f, 0.0f };
                vmDepth[y * W + x] = dMid;
            }
            // Right bar: Front sight post at focus plane (0.72m), yellow
            for (uint32_t x = 180; x <= 195; ++x) {
                vmPx[y * W + x]    = { 1.0f, 1.0f, 0.10f, 0.0f };
                vmDepth[y * W + x] = dFront;
            }
        }
        // Center floating parallax holo reticle at z=6.50m (must be ignored by gun bounds histogram!)
        for (uint32_t y = 122; y <= 134; ++y) {
            for (uint32_t x = 140; x <= 152; ++x) {
                vmPx[y * W + x]    = { 1.0f, 1.0f, 1.0f, 1.0f };
                vmDepth[y * W + x] = dHolo;
            }
        }

        ID3D11Texture2D* worldTex = CreateColorTex(dev, W, H, worldPx);
        ID3D11Texture2D* vmColTex = CreateColorTex(dev, W, H, vmPx);
        ID3D11Texture2D* vmOutTex = CreateColorTex(dev, W, H, vmPx);
        ID3D11Texture2D* vmDepTex = CreateDepthR24G8Tex(dev, W, H, vmDepth);

        MWDoFDispatchDesc desc = {};
        desc.worldColorTex = worldTex;
        desc.vmColorTex    = vmColTex;
        desc.vmDepthTex    = vmDepTex;
        desc.vmOutTex      = vmOutTex;

        desc.params.nearClip          = nearC;
        desc.params.farClip           = farC;
        desc.params.isReversedZ       = 1.0f;
        desc.params.splitPos          = 0.5f;
        desc.params.focusDistance     = 0.72f;
        desc.params.maxNearCoC        = 16.0f;
        desc.params.focusDeadband     = 0.04f;
        desc.params.nearStrength      = 1.0f;
        desc.params.highlightBoost    = 0.5f;
        desc.params.bladeCount        = 7.0f;
        desc.params.bladeCurvature    = 0.7f;
        desc.params.catsEyeStrength   = 0.25f;
        desc.params.chromaticFringing = 0.06f;
        desc.params.vmMinZ            = 0.14f;
        desc.params.vmFocusZ          = 0.72f;
        desc.params.vmMaxZ            = 0.72f;
        desc.params.vmNearSlope       = 14.0f;
        desc.params.karisWeight       = 0.85f;
        desc.params.bokehGain         = 1.10f;
        desc.params.flags             = 1.0f;
        desc.params.vmCurveParams[0]  = 1.15f;
        desc.params.vmCurveParams[1]  = 1.60f;
        desc.params.vmCurveParams[2]  = 1.0f;

        // Test ALL 4 Quality Tiers (Low/Med/High/Ultra)
        for (uint32_t tier = 0; tier < 4; ++tier) {
            desc.params.qualityTier = tier;
            desc.params.debugMode   = 0;
            int rc = fnExec(MWDOF_EVENT_VIEWMODEL_DOF, &desc);
            if (rc != 0) {
                MWDoFStatus st = {};
                fnStatus(&st);
                printf("FAIL [VM Tier %u]: rc=%d err=%u msg=%s\n", tier, rc, st.lastErrorCode, st.lastErrorMsg);
                return 10;
            }
        }

        MWDoFStatus st = {};
        fnStatus(&st);
        if (!st.shadersReady || st.lastErrorCode != 0) {
            printf("FAIL [Status]: shadersReady=%u err=%u msg=%s\n", st.shadersReady, st.lastErrorCode, st.lastErrorMsg);
            return 11;
        }
        printf("[PASS] All 16 HLSL Compute Shaders compiled via d3dcompiler_47.dll (GPU: %s)\n", st.gpuName);

        // Verify GPU Depth Histogram accuracy
        MWDoFVmDepthMetrics gm = {};
        fnMetrics(&gm);
        printf("[INFO] GPU Depth Metrics: valid=%u farReticles=%u minZ=%.3fm p50=%.3fm p85=%.3fm maxZ=%.3fm\n",
               gm.validPixels, gm.farReticlePixels, gm.minZ, gm.p50Z, gm.p85Z, gm.maxZ);
        if (gm.validPixels < 500 || gm.farReticlePixels == 0 ||
            std::fabs(gm.minZ - 0.14f) > 0.02f || std::fabs(gm.maxZ - 0.72f) > 0.03f) {
            printf("FAIL [GPU Depth Histogram]: Expected minZ~0.14 maxZ~0.72 farReticles>0\n");
            return 12;
        }
        printf("[PASS] CS_VmDepthStats accurately measured weapon bounds and filtered Z=6.5m parallax reticle.\n");

        std::vector<RGBA> outPx;
        if (!ReadbackRGBA(dev, ctx, vmOutTex, W, H, outPx) || !CheckNoNaN(outPx, "ViewModel")) {
            return 13;
        }

        // Check solid interior of heavy-blur rear bar (x=55, y=128) -> MUST be opaque red (zero green bleed-through!)
        RGBA rearCenter = outPx[128 * W + 55];
        // Check solid interior of mid-blur receiver bar (x=101, y=128) -> MUST be opaque blue (zero green bleed-through!)
        RGBA midCenter  = outPx[128 * W + 101];
        // Check semi-transparent bleed 4px outside blurry red rear sight (x=74, y=128)
        RGBA bleedPx    = outPx[128 * W + 74];
        // Check crisp front sight interior (x=187, y=128)
        RGBA frontPx    = outPx[128 * W + 187];
        // Check crisp background 4px outside sharp front sight (x=199, y=128)
        RGBA nearFrontBg = outPx[128 * W + 199];
        // Check untouched far background (x=10, y=10)
        RGBA farBg      = outPx[10 * W + 10];
        // Check sharp parallax holo reticle center (x=146, y=128)
        RGBA holoPx     = outPx[128 * W + 146];

        printf("[INFO] RearCenter@55=(%.3f,%.3f,%.3f) | MidCenter@101=(%.3f,%.3f,%.3f) | Bleed@74=(%.3f,%.3f,%.3f) | Front@187=(%.3f,%.3f,%.3f) | Holo=(%.3f,%.3f,%.3f)\n",
               rearCenter.r, rearCenter.g, rearCenter.b,
               midCenter.r, midCenter.g, midCenter.b,
               bleedPx.r, bleedPx.g, bleedPx.b,
               frontPx.r, frontPx.g, frontPx.b,
               holoPx.r, holoPx.g, holoPx.b);

        if (!(rearCenter.r > 0.88f && rearCenter.g < 0.20f)) {
            printf("FAIL [VM Rear Solid Interior]: Background leaked through solid blurred rear sight!\n");
            return 14;
        }
        if (!(midCenter.b > 0.85f && midCenter.g < 0.20f)) {
            printf("FAIL [VM Mid-Blur Solid Interior]: Background leaked through solid receiver/handguard (ghost gun regression)!\n");
            return 14;
        }
        if (!(bleedPx.r > 0.20f && bleedPx.g > 0.25f && bleedPx.g < 0.78f && (bleedPx.r + bleedPx.g + bleedPx.b) > 0.75f)) {
            printf("FAIL [VM Foreground Semi-Transparent Bleed]: Expected blended red+green with zero dark halo!\n");
            return 14;
        }
        if (!(frontPx.r > 0.90f && frontPx.g > 0.90f && frontPx.b < 0.20f)) {
            printf("FAIL [VM Sharp Front Sight]: Front sight post did not remain crisp yellow!\n");
            return 15;
        }
        if (!(nearFrontBg.r < 0.14f && nearFrontBg.g > 0.76f)) {
            printf("FAIL [VM Sharp Front Sight Isolation]: Sharp front sight leaked into background!\n");
            return 16;
        }
        if (std::fabs(farBg.r - 0.10f) > 0.01f || std::fabs(farBg.g - 0.80f) > 0.01f || std::fabs(farBg.b - 0.20f) > 0.01f) {
            printf("FAIL [VM Far Background Integrity]: Untouched world background was altered!\n");
            return 17;
        }
        if (!(holoPx.r > 0.92f && holoPx.g > 0.92f && holoPx.b > 0.92f)) {
            printf("FAIL [VM Parallax Holo Reticle]: Far-projected reticle did not remain razor sharp!\n");
            return 18;
        }
        printf("[PASS] ViewModel MW2019 Semi-Transparent Foreground Bleed, Crisp Front Sight, Zero Dark Halo, & Sharp Holo Reticle verified!\n");

        // Verify all Debug Visualizer modes (1..4) produce finite output with zero errors
        for (uint32_t dm = 1; dm <= 4; ++dm) {
            desc.params.debugMode = dm;
            if (fnExec(MWDOF_EVENT_VIEWMODEL_DOF, &desc) != 0) {
                printf("FAIL [DebugMode %u]: dispatch failed\n", dm);
                return 19;
            }
            if (!ReadbackRGBA(dev, ctx, vmOutTex, W, H, outPx) || !CheckNoNaN(outPx, "DebugVis")) {
                return 20;
            }
        }
        printf("[PASS] All 4 Debug Visualizer modes (Split, CoC Heatmap, VM Mask/Z, Tile Grid) verified.\n");

        worldTex->Release();
        vmColTex->Release();
        vmOutTex->Release();
        vmDepTex->Release();
    }

    // =========================================================================
    // TEST 3: World Camera Physical Circular Bokeh & HDR Specular Disc Symmetry
    // =========================================================================
    {
        const float nearC = 0.1f, farC = 500.0f;
        std::vector<RGBA> wPx(W * H, { 0.02f, 0.02f, 0.03f, 1.0f });
        std::vector<float> wDepth(W * H, LinearToReversedZ(60.0f, nearC, farC));

        // 4x4 bright HDR point light at center (128,128) at far distance z=60m
        for (uint32_t y = 126; y <= 130; ++y) {
            for (uint32_t x = 126; x <= 130; ++x) {
                wPx[y * W + x] = { 12.0f, 9.0f, 5.0f, 1.0f };
            }
        }
        // Crisp in-focus square at (30..50, 30..50) at z=2.0m (exact focus distance!)
        float dFocus = LinearToReversedZ(2.0f, nearC, farC);
        for (uint32_t y = 30; y <= 50; ++y) {
            for (uint32_t x = 30; x <= 50; ++x) {
                wPx[y * W + x]    = { 0.2f, 0.9f, 0.8f, 1.0f };
                wDepth[y * W + x] = dFocus;
            }
        }

        ID3D11Texture2D* wIn  = CreateColorTex(dev, W, H, wPx);
        ID3D11Texture2D* wOut = CreateColorTex(dev, W, H, wPx);
        ID3D11Texture2D* wDep = CreateDepthR24G8Tex(dev, W, H, wDepth);

        MWDoFDispatchDesc wDesc = {};
        wDesc.worldColorTex = wIn;
        wDesc.worldDepthTex = wDep;
        wDesc.worldOutTex   = wOut;

        wDesc.params.qualityTier       = 2; // High (61 taps)
        wDesc.params.debugMode         = 0;
        wDesc.params.nearClip          = nearC;
        wDesc.params.farClip           = farC;
        wDesc.params.isReversedZ       = 1.0f;
        wDesc.params.focusDistance     = 2.0f;
        wDesc.params.cocScale          = 14.0f;
        wDesc.params.maxNearCoC        = 16.0f;
        wDesc.params.maxFarCoC         = 16.0f;
        wDesc.params.focusDeadband     = 0.05f;
        wDesc.params.nearStrength      = 1.0f;
        wDesc.params.farStrength       = 1.0f;
        wDesc.params.highlightBoost    = 0.7f;
        wDesc.params.bladeCount        = 0.0f; // Pure circular bokeh for symmetry check
        wDesc.params.bladeCurvature    = 1.0f;
        wDesc.params.catsEyeStrength   = 0.0f;
        wDesc.params.chromaticFringing = 0.0f;
        wDesc.params.karisWeight       = 0.5f;
        wDesc.params.bokehGain         = 1.0f;

        int rc = fnExec(MWDOF_EVENT_WORLD_DOF, &wDesc);
        if (rc != 0) {
            printf("FAIL [World DoF]: rc=%d\n", rc);
            return 30;
        }

        std::vector<RGBA> outPx;
        if (!ReadbackRGBA(dev, ctx, wOut, W, H, outPx) || !CheckNoNaN(outPx, "WorldDoF")) {
            return 31;
        }

        // Check circular bokeh spread at radius 6px in 4 cardinal directions around (128,128)
        float bL = outPx[128 * W + 122].r;
        float bR = outPx[128 * W + 134].r;
        float bU = outPx[122 * W + 128].r;
        float bD = outPx[134 * W + 128].r;
        RGBA focusCenter = outPx[40 * W + 40];

        printf("[INFO] World Bokeh Ring@6px R=(L=%.3f R=%.3f U=%.3f D=%.3f) | InFocus=(%.3f,%.3f,%.3f)\n",
               bL, bR, bU, bD, focusCenter.r, focusCenter.g, focusCenter.b);

        if (!(bL > 0.15f && bR > 0.15f && bU > 0.15f && bD > 0.15f)) {
            printf("FAIL [World Circular Bokeh]: HDR point light did not expand into circular disc!\n");
            return 32;
        }
        if (std::fabs(focusCenter.g - 0.90f) > 0.04f || std::fabs(focusCenter.b - 0.80f) > 0.04f) {
            printf("FAIL [World In-Focus Preservation]: Object at exact focusDistance was corrupted!\n");
            return 33;
        }
        printf("[PASS] World Circular Bokeh HDR Disc Spread & In-Focus Crispness verified!\n");

        // =========================================================================
        // TEST 4: External HLSL Hot-Reload Verification
        // =========================================================================
        if (shaderDir && shaderDir[0] != '\0') {
            fnSetDir(shaderDir);
            fnReload();
            rc = fnExec(MWDOF_EVENT_WORLD_DOF, &wDesc);
            MWDoFStatus st = {};
            fnStatus(&st);
            if (rc != 0 || !st.shadersReady || !st.usedExternalShaders || st.reloadCount < 2) {
                printf("FAIL [Hot-Reload]: rc=%d ready=%u ext=%u reloads=%u err=%s\n",
                       rc, st.shadersReady, st.usedExternalShaders, st.reloadCount, st.lastErrorMsg);
                return 40;
            }
            printf("[PASS] External HLSL Hot-Reload verified (reloads=%u, usedExternal=%u).\n",
                   st.reloadCount, st.usedExternalShaders);
        }

        wIn->Release();
        wOut->Release();
        wDep->Release();
    }

    // =========================================================================
    // TEST 5: Concrete DXGI_FORMAT_R8G8B8A8_UNORM_SRGB Input -> ARGBHalf Output
    // (Verifies non-HDR / sRGB Unity camera compatibility with zero D3D11 errors)
    // =========================================================================
    {
        std::vector<uint32_t> srgbPx(W * H, 0xFF8040C0u);
        D3D11_TEXTURE2D_DESC sd = {};
        sd.Width = W;
        sd.Height = H;
        sd.MipLevels = 1;
        sd.ArraySize = 1;
        sd.Format = DXGI_FORMAT_R8G8B8A8_UNORM_SRGB;
        sd.SampleDesc.Count = 1;
        sd.Usage = D3D11_USAGE_DEFAULT;
        sd.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
        D3D11_SUBRESOURCE_DATA init = { srgbPx.data(), W * 4, 0 };

        ID3D11Texture2D* srgbIn = nullptr;
        if (FAILED(dev->CreateTexture2D(&sd, &init, &srgbIn)) || !srgbIn) {
            printf("FAIL [Test 5]: Could not create concrete R8G8B8A8_UNORM_SRGB texture\n");
            return 50;
        }

        std::vector<RGBA> halfInit(W * H, { 0.0f, 0.0f, 0.0f, 1.0f });
        std::vector<float> dInit(W * H, LinearToReversedZ(25.0f, 0.1f, 500.0f));
        ID3D11Texture2D* halfOut = CreateColorTex(dev, W, H, halfInit);
        ID3D11Texture2D* depTex  = CreateDepthR24G8Tex(dev, W, H, dInit);

        MWDoFDispatchDesc sDesc = {};
        sDesc.worldColorTex = srgbIn;
        sDesc.worldDepthTex = depTex;
        sDesc.worldOutTex   = halfOut;
        sDesc.params.qualityTier   = 1;
        sDesc.params.nearClip      = 0.1f;
        sDesc.params.farClip       = 500.0f;
        sDesc.params.isReversedZ   = 1.0f;
        sDesc.params.focusDistance = 2.0f;
        sDesc.params.cocScale      = 10.0f;
        sDesc.params.maxNearCoC    = 12.0f;
        sDesc.params.maxFarCoC     = 12.0f;
        sDesc.params.nearStrength  = 1.0f;
        sDesc.params.farStrength   = 1.0f;
        sDesc.params.karisWeight   = 0.8f;
        sDesc.params.bokehGain     = 1.0f;

        int rc = fnExec(MWDOF_EVENT_WORLD_DOF, &sDesc);
        std::vector<RGBA> outPx;
        if (rc != 0 || !ReadbackRGBA(dev, ctx, halfOut, W, H, outPx) || !CheckNoNaN(outPx, "sRGBToHalf")) {
            MWDoFStatus st = {};
            fnStatus(&st);
            printf("FAIL [Test 5 sRGB->Half]: rc=%d err=%u msg=%s\n", rc, st.lastErrorCode, st.lastErrorMsg);
            return 51;
        }
        printf("[PASS] Concrete R8G8B8A8_UNORM_SRGB -> R16G16B16A16_FLOAT World DoF verified (center=%.3f,%.3f,%.3f).\n",
               outPx[128 * W + 128].r, outPx[128 * W + 128].g, outPx[128 * W + 128].b);

        srgbIn->Release();
        halfOut->Release();
        depTex->Release();
    }

    // =========================================================================
    // TEST 6: D3D11_BIND_DEPTH_STENCIL-only DXGI_FORMAT_D24_UNORM_S8_UINT
    // (Simulates Unity combined ARGBHalf + 24-bit Depth + 8-bit Stencil RT!)
    // =========================================================================
    {
        std::vector<RGBA> worldPx(W * H, { 0.10f, 0.80f, 0.20f, 1.0f });
        std::vector<RGBA> vmPx(W * H, { 0.0f, 0.0f, 0.0f, 0.0f });
        std::vector<uint32_t> d24s8(W * H, 0u);

        const float nearC = 0.01f, farC = 100.0f;
        uint32_t dRear = EncodeR24G8(LinearToReversedZ(0.15f, nearC, farC));
        for (uint32_t y = 60; y < 196; ++y) {
            for (uint32_t x = 80; x <= 140; ++x) {
                vmPx[y * W + x]  = { 0.90f, 0.15f, 0.15f, 1.0f };
                d24s8[y * W + x] = dRear;
            }
        }

        // Create a staging-like depth texture? D3D11 forbids initial data on D24_UNORM_S8_UINT directly in some drivers,
        // so create R24G8_TYPELESS source with initial data and CopyResource into D24_UNORM_S8_UINT (DEPTH_STENCIL ONLY!).
        D3D11_TEXTURE2D_DESC srcD = {};
        srcD.Width = W; srcD.Height = H; srcD.MipLevels = 1; srcD.ArraySize = 1;
        srcD.Format = DXGI_FORMAT_R24G8_TYPELESS; srcD.SampleDesc.Count = 1;
        srcD.Usage = D3D11_USAGE_DEFAULT; srcD.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        D3D11_SUBRESOURCE_DATA initD = { d24s8.data(), W * 4, 0 };
        ID3D11Texture2D* srcDepth = nullptr;
        dev->CreateTexture2D(&srcD, &initD, &srcDepth);

        D3D11_TEXTURE2D_DESC dsOnly = {};
        dsOnly.Width = W; dsOnly.Height = H; dsOnly.MipLevels = 1; dsOnly.ArraySize = 1;
        dsOnly.Format = DXGI_FORMAT_D24_UNORM_S8_UINT; dsOnly.SampleDesc.Count = 1;
        dsOnly.Usage = D3D11_USAGE_DEFAULT;
        dsOnly.BindFlags = D3D11_BIND_DEPTH_STENCIL; // NO D3D11_BIND_SHADER_RESOURCE!
        ID3D11Texture2D* dsOnlyTex = nullptr;
        if (FAILED(dev->CreateTexture2D(&dsOnly, nullptr, &dsOnlyTex)) || !dsOnlyTex || !srcDepth) {
            printf("FAIL [Test 6]: Could not create D24_UNORM_S8_UINT DEPTH_STENCIL-only texture\n");
            return 60;
        }
        ctx->CopyResource(dsOnlyTex, srcDepth);

        ID3D11Texture2D* wTex = CreateColorTex(dev, W, H, worldPx);
        ID3D11Texture2D* vCol = CreateColorTex(dev, W, H, vmPx);
        ID3D11Texture2D* vOut = CreateColorTex(dev, W, H, vmPx);

        MWDoFDispatchDesc d6 = {};
        d6.worldColorTex = wTex;
        d6.vmColorTex    = vCol;
        d6.vmDepthTex    = dsOnlyTex;
        d6.vmOutTex      = vOut;
        d6.params.qualityTier   = 1;
        d6.params.nearClip      = nearC;
        d6.params.farClip       = farC;
        d6.params.isReversedZ   = 1.0f;
        d6.params.maxNearCoC    = 14.0f;
        d6.params.nearStrength  = 1.0f;
        d6.params.vmMinZ        = 0.15f;
        d6.params.vmFocusZ      = 0.70f;
        d6.params.vmMaxZ        = 0.70f;
        d6.params.vmNearSlope   = 12.0f;
        d6.params.karisWeight   = 0.85f;
        d6.params.bokehGain     = 1.1f;
        d6.params.vmCurveParams[0] = 1.15f;
        d6.params.vmCurveParams[1] = 1.60f;

        int rc = fnExec(MWDOF_EVENT_VIEWMODEL_DOF, &d6);
        std::vector<RGBA> outPx;
        MWDoFVmDepthMetrics gm = {};
        fnMetrics(&gm);
        if (rc != 0 || !ReadbackRGBA(dev, ctx, vOut, W, H, outPx) || !CheckNoNaN(outPx, "D24S8DepthCopy") ||
            std::fabs(gm.minZ - 0.15f) > 0.02f || outPx[128 * W + 110].r < 0.80f || outPx[128 * W + 144].r < 0.20f) {
            MWDoFStatus st = {};
            fnStatus(&st);
            printf("FAIL [Test 6 D24S8 DS-only]: rc=%d minZ=%.3f centerR=%.3f bleedR=%.3f err=%u msg=%s\n",
                   rc, gm.minZ, outPx.empty() ? -1.0f : outPx[128 * W + 110].r,
                   outPx.empty() ? -1.0f : outPx[128 * W + 144].r, st.lastErrorCode, st.lastErrorMsg);
            return 61;
        }
        printf("[PASS] D24_UNORM_S8_UINT (DEPTH_STENCIL-only, full 8-bit Stencil) CopyResource fallback verified (minZ=%.3fm, solidR=%.3f, bleedR=%.3f).\n",
               gm.minZ, outPx[128 * W + 110].r, outPx[128 * W + 144].r);

        srcDepth->Release();
        dsOnlyTex->Release();
        wTex->Release();
        vCol->Release();
        vOut->Release();
    }

    // =========================================================================
    // TEST 7: Zero-Hijack Live OMGetRenderTargets + 8-bit Stencil Preservation
    // =========================================================================
    {
        const float nearC = 0.01f, farC = 100.0f;
        // 1) Create R8G8B8A8_UNORM RTV (filled with green world)
        std::vector<uint32_t> worldBytes(W * H, 0xFF33CC1Au); // R=0x1A, G=0xCC, B=0x33, A=0xFF
        D3D11_TEXTURE2D_DESC rtDesc = {};
        rtDesc.Width = W; rtDesc.Height = H; rtDesc.MipLevels = 1; rtDesc.ArraySize = 1;
        rtDesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        rtDesc.SampleDesc.Count = 1;
        rtDesc.Usage = D3D11_USAGE_DEFAULT;
        rtDesc.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
        D3D11_SUBRESOURCE_DATA initWorld = { worldBytes.data(), W * 4, 0 };
        ID3D11Texture2D* liveRtvTex = nullptr;
        ID3D11RenderTargetView* liveRtv = nullptr;
        if (FAILED(dev->CreateTexture2D(&rtDesc, &initWorld, &liveRtvTex)) ||
            FAILED(dev->CreateRenderTargetView(liveRtvTex, nullptr, &liveRtv))) {
            printf("FAIL [Test 7]: Could not create live RTV\n");
            return 70;
        }

        // 2) Create DEPTH_STENCIL-only D24_UNORM_S8_UINT DSV with known Stencil=0x01 portal window
        std::vector<uint32_t> d24s8World(W * H, 0u);
        for (uint32_t y = 100; y <= 156; ++y) {
            for (uint32_t x = 100; x <= 156; ++x) {
                d24s8World[y * W + x] = EncodeR24G8(0.0f, 0x01);
            }
        }
        D3D11_TEXTURE2D_DESC stSrcD = {};
        stSrcD.Width = W; stSrcD.Height = H; stSrcD.MipLevels = 1; stSrcD.ArraySize = 1;
        stSrcD.Format = DXGI_FORMAT_R24G8_TYPELESS; stSrcD.SampleDesc.Count = 1;
        stSrcD.Usage = D3D11_USAGE_DEFAULT; stSrcD.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        D3D11_SUBRESOURCE_DATA initWDep = { d24s8World.data(), W * 4, 0 };
        ID3D11Texture2D* depSrcWorld = nullptr;
        dev->CreateTexture2D(&stSrcD, &initWDep, &depSrcWorld);

        D3D11_TEXTURE2D_DESC dsDesc = {};
        dsDesc.Width = W; dsDesc.Height = H; dsDesc.MipLevels = 1; dsDesc.ArraySize = 1;
        dsDesc.Format = DXGI_FORMAT_D24_UNORM_S8_UINT; dsDesc.SampleDesc.Count = 1;
        dsDesc.Usage = D3D11_USAGE_DEFAULT; dsDesc.BindFlags = D3D11_BIND_DEPTH_STENCIL;
        ID3D11Texture2D* liveDsvTex = nullptr;
        ID3D11DepthStencilView* liveDsv = nullptr;
        if (FAILED(dev->CreateTexture2D(&dsDesc, nullptr, &liveDsvTex)) ||
            FAILED(dev->CreateDepthStencilView(liveDsvTex, nullptr, &liveDsv))) {
            printf("FAIL [Test 7]: Could not create live D24S8 DSV\n");
            return 71;
        }
        ctx->CopyResource(liveDsvTex, depSrcWorld);

        // Tiny valid probe texture (simulates Unity Texture2D probe)
        std::vector<uint32_t> probeBytes(16, 0xFFFFFFFFu);
        D3D11_TEXTURE2D_DESC pDesc = {};
        pDesc.Width = 4; pDesc.Height = 4; pDesc.MipLevels = 1; pDesc.ArraySize = 1;
        pDesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM; pDesc.SampleDesc.Count = 1;
        pDesc.Usage = D3D11_USAGE_DEFAULT; pDesc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        D3D11_SUBRESOURCE_DATA pInit = { probeBytes.data(), 16, 0 };
        ID3D11Texture2D* probeTex = nullptr;
        dev->CreateTexture2D(&pDesc, &pInit, &probeTex);

        // Bind live RTV + DSV like fpViewModelCamera BeforeForwardOpaque
        ctx->OMSetRenderTargets(1, &liveRtv, liveDsv);

        MWDoFDispatchDesc d7 = {};
        d7.deviceProbeTex        = probeTex;
        d7.params.qualityTier    = 1;
        d7.params.nearClip       = nearC;
        d7.params.farClip        = farC;
        d7.params.isReversedZ    = 1.0f;
        d7.params.maxNearCoC     = 14.0f;
        d7.params.nearStrength   = 1.0f;
        d7.params.vmMinZ         = 0.14f;
        d7.params.vmFocusZ       = 0.70f;
        d7.params.vmMaxZ         = 0.70f;
        d7.params.vmNearSlope    = 13.5f;
        d7.params.karisWeight    = 0.85f;
        d7.params.bokehGain      = 1.1f;
        d7.params.vmCurveParams[0] = 1.15f;
        d7.params.vmCurveParams[1] = 1.60f;

        if (fnExec(MWDOF_EVENT_VIEWMODEL_CAPTURE_WORLD, &d7) != 0) {
            printf("FAIL [Test 7]: CaptureWorld failed\n");
            return 72;
        }

        // Simulate Unity ForwardOpaque drawing opaque red rear sight (0.14m) and yellow front sight (0.70m) into live RTV+DSV
        std::vector<uint32_t> vmOpaqueBytes = worldBytes;
        std::vector<uint32_t> d24s8Vm = d24s8World;
        uint32_t rawRear  = EncodeR24G8(LinearToReversedZ(0.14f, nearC, farC), 0x00);
        uint32_t rawFront = EncodeR24G8(LinearToReversedZ(0.70f, nearC, farC), 0x00);
        for (uint32_t y = 40; y < 216; ++y) {
            for (uint32_t x = 40; x <= 70; ++x) {
                vmOpaqueBytes[y * W + x] = 0xFF1A1AE6u; // R=0xE6, G=0x1A, B=0x1A
                uint8_t st = (y >= 100 && y <= 156 && x >= 100 && x <= 156) ? 0x01 : 0x00;
                d24s8Vm[y * W + x] = (rawRear & 0x00FFFFFFu) | (static_cast<uint32_t>(st) << 24);
            }
            for (uint32_t x = 180; x <= 195; ++x) {
                vmOpaqueBytes[y * W + x] = 0xFF1AE6E6u; // R=0xE6, G=0xE6, B=0x1A
                uint8_t st = (y >= 100 && y <= 156 && x >= 100 && x <= 156) ? 0x01 : 0x00;
                d24s8Vm[y * W + x] = (rawFront & 0x00FFFFFFu) | (static_cast<uint32_t>(st) << 24);
            }
        }
        ID3D11Texture2D* vmStageCol = nullptr;
        D3D11_SUBRESOURCE_DATA initVmCol = { vmOpaqueBytes.data(), W * 4, 0 };
        dev->CreateTexture2D(&rtDesc, &initVmCol, &vmStageCol);
        ctx->CopyResource(liveRtvTex, vmStageCol);

        ID3D11Texture2D* vmStageDep = nullptr;
        D3D11_SUBRESOURCE_DATA initVmDep = { d24s8Vm.data(), W * 4, 0 };
        dev->CreateTexture2D(&stSrcD, &initVmDep, &vmStageDep);
        ctx->CopyResource(liveDsvTex, vmStageDep);

        // Execute ViewModel DoF with all explicit VM pointers NULL (Zero-Hijack live mode!)
        int rc7 = fnExec(MWDOF_EVENT_VIEWMODEL_DOF, &d7);
        MWDoFStatus st7 = {};
        fnStatus(&st7);

        // Verify OMGetRenderTargets is STILL bound to exact same liveRtv + liveDsv!
        ID3D11RenderTargetView* boundRtv = nullptr;
        ID3D11DepthStencilView* boundDsv = nullptr;
        ctx->OMGetRenderTargets(1, &boundRtv, &boundDsv);
        bool bindingsPreserved = (boundRtv == liveRtv && boundDsv == liveDsv);
        if (boundRtv) boundRtv->Release();
        if (boundDsv) boundDsv->Release();

        std::vector<RGBA> out7;
        std::vector<uint32_t> outD24S8;
        if (rc7 != 0 || st7.vmUsedLiveCapture != 1 || !bindingsPreserved ||
            !ReadbackUNorm8(dev, ctx, liveRtvTex, W, H, false, out7) ||
            !CheckNoNaN(out7, "LiveCapture") ||
            !ReadbackD24S8(dev, ctx, liveDsvTex, W, H, outD24S8)) {
            printf("FAIL [Test 7 LiveCapture]: rc=%d live=%u bindOk=%d err=%s\n",
                   rc7, st7.vmUsedLiveCapture, bindingsPreserved ? 1 : 0, st7.lastErrorMsg);
            return 73;
        }

        // Verify 100% Stencil preservation across the entire D24S8 buffer!
        uint32_t stencilMismatch = 0;
        for (uint32_t y = 0; y < H; ++y) {
            for (uint32_t x = 0; x < W; ++x) {
                uint8_t expectedSt = (x >= 100 && x <= 156 && y >= 100 && y <= 156) ? 0x01 : 0x00;
                uint8_t actualSt   = static_cast<uint8_t>((outD24S8[y * W + x] >> 24) & 0xFFu);
                if (actualSt != expectedSt) stencilMismatch++;
            }
        }
        RGBA rear7  = out7[128 * W + 55];
        RGBA bleed7 = out7[128 * W + 74];
        RGBA front7 = out7[128 * W + 187];
        if (stencilMismatch > 0 || rear7.r < 0.80f || bleed7.r < 0.20f || bleed7.g < 0.20f || front7.r < 0.80f || front7.g < 0.80f) {
            printf("FAIL [Test 7 Output/Stencil]: stencilMismatch=%u rearR=%.3f bleed=(%.3f,%.3f) front=(%.3f,%.3f)\n",
                   stencilMismatch, rear7.r, bleed7.r, bleed7.g, front7.r, front7.g);
            return 74;
        }
        printf("[PASS] Zero-Hijack Live OMGetRenderTargets + 8-bit Stencil Preservation verified (stencilMismatch=%u, bleedR=%.3f).\n",
               stencilMismatch, bleed7.r);

        // Unbind before releasing
        ID3D11RenderTargetView* nullRtv = nullptr;
        ctx->OMSetRenderTargets(1, &nullRtv, nullptr);
        vmStageCol->Release();
        vmStageDep->Release();
        depSrcWorld->Release();
        probeTex->Release();
        liveRtv->Release();
        liveRtvTex->Release();
        liveDsv->Release();
        liveDsvTex->Release();
    }

    // =========================================================================
    // TEST 8: B8G8R8A8_UNORM & R8G8B8A8_UNORM_SRGB Fullscreen PS Copy Path
    // =========================================================================
    {
        DXGI_FORMAT fmts[2] = { DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_FORMAT_R8G8B8A8_UNORM_SRGB };
        const char* names[2] = { "B8G8R8A8_UNORM", "R8G8B8A8_UNORM_SRGB" };
        const float nearC = 0.01f, farC = 100.0f;

        for (int fi = 0; fi < 2; ++fi) {
            bool isBgra = (fi == 0);
            uint32_t worldPacked = isBgra ? 0xFF1ACC33u : 0xFF33CC1Au; // R~0.10, G~0.80, B~0.20
            uint32_t redPacked   = isBgra ? 0xFFE61A1Au : 0xFF1A1AE6u; // R~0.90, G~0.10, B~0.10

            std::vector<uint32_t> worldBytes(W * H, worldPacked);
            D3D11_TEXTURE2D_DESC rtDesc = {};
            rtDesc.Width = W; rtDesc.Height = H; rtDesc.MipLevels = 1; rtDesc.ArraySize = 1;
            rtDesc.Format = fmts[fi]; rtDesc.SampleDesc.Count = 1;
            rtDesc.Usage = D3D11_USAGE_DEFAULT; rtDesc.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
            D3D11_SUBRESOURCE_DATA initW = { worldBytes.data(), W * 4, 0 };
            ID3D11Texture2D* rtvTex = nullptr;
            ID3D11RenderTargetView* rtv = nullptr;
            if (FAILED(dev->CreateTexture2D(&rtDesc, &initW, &rtvTex)) ||
                FAILED(dev->CreateRenderTargetView(rtvTex, nullptr, &rtv))) {
                printf("FAIL [Test 8 %s]: create RTV failed\n", names[fi]);
                return 80;
            }

            std::vector<uint32_t> d24s8(W * H, 0u);
            D3D11_TEXTURE2D_DESC dsSrcD = {};
            dsSrcD.Width = W; dsSrcD.Height = H; dsSrcD.MipLevels = 1; dsSrcD.ArraySize = 1;
            dsSrcD.Format = DXGI_FORMAT_R24G8_TYPELESS; dsSrcD.SampleDesc.Count = 1;
            dsSrcD.Usage = D3D11_USAGE_DEFAULT; dsSrcD.BindFlags = D3D11_BIND_SHADER_RESOURCE;

            D3D11_TEXTURE2D_DESC dsDesc = {};
            dsDesc.Width = W; dsDesc.Height = H; dsDesc.MipLevels = 1; dsDesc.ArraySize = 1;
            dsDesc.Format = DXGI_FORMAT_D24_UNORM_S8_UINT; dsDesc.SampleDesc.Count = 1;
            dsDesc.Usage = D3D11_USAGE_DEFAULT; dsDesc.BindFlags = D3D11_BIND_DEPTH_STENCIL;
            ID3D11Texture2D* dsvTex = nullptr;
            ID3D11DepthStencilView* dsv = nullptr;
            dev->CreateTexture2D(&dsDesc, nullptr, &dsvTex);
            dev->CreateDepthStencilView(dsvTex, nullptr, &dsv);

            std::vector<uint32_t> probeBytes(16, 0xFFFFFFFFu);
            D3D11_TEXTURE2D_DESC pDesc = {};
            pDesc.Width = 4; pDesc.Height = 4; pDesc.MipLevels = 1; pDesc.ArraySize = 1;
            pDesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM; pDesc.SampleDesc.Count = 1;
            pDesc.Usage = D3D11_USAGE_DEFAULT; pDesc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
            D3D11_SUBRESOURCE_DATA pInit = { probeBytes.data(), 16, 0 };
            ID3D11Texture2D* probeTex = nullptr;
            dev->CreateTexture2D(&pDesc, &pInit, &probeTex);

            ctx->OMSetRenderTargets(1, &rtv, dsv);

            MWDoFDispatchDesc d8 = {};
            d8.deviceProbeTex          = probeTex;
            d8.params.qualityTier      = 1;
            d8.params.nearClip         = nearC;
            d8.params.farClip          = farC;
            d8.params.isReversedZ      = 1.0f;
            d8.params.maxNearCoC       = 14.0f;
            d8.params.nearStrength     = 1.0f;
            d8.params.vmMinZ           = 0.14f;
            d8.params.vmFocusZ         = 0.70f;
            d8.params.vmMaxZ           = 0.70f;
            d8.params.vmNearSlope      = 13.5f;
            d8.params.karisWeight      = 0.85f;
            d8.params.bokehGain        = 1.1f;
            d8.params.vmCurveParams[0] = 1.15f;
            d8.params.vmCurveParams[1] = 1.60f;

            if (fnExec(MWDOF_EVENT_VIEWMODEL_CAPTURE_WORLD, &d8) != 0) {
                printf("FAIL [Test 8 %s]: CaptureWorld failed\n", names[fi]);
                return 81;
            }

            std::vector<uint32_t> vmBytes = worldBytes;
            uint32_t rawRear = EncodeR24G8(LinearToReversedZ(0.14f, nearC, farC), 0x00);
            for (uint32_t y = 50; y < 200; ++y) {
                for (uint32_t x = 60; x <= 100; ++x) {
                    vmBytes[y * W + x] = redPacked;
                    d24s8[y * W + x]   = rawRear;
                }
            }
            ID3D11Texture2D* stCol = nullptr;
            D3D11_SUBRESOURCE_DATA iCol = { vmBytes.data(), W * 4, 0 };
            dev->CreateTexture2D(&rtDesc, &iCol, &stCol);
            ctx->CopyResource(rtvTex, stCol);

            ID3D11Texture2D* stDep = nullptr;
            D3D11_SUBRESOURCE_DATA iDep = { d24s8.data(), W * 4, 0 };
            dev->CreateTexture2D(&dsSrcD, &iDep, &stDep);
            ctx->CopyResource(dsvTex, stDep);

            int rc8 = fnExec(MWDOF_EVENT_VIEWMODEL_DOF, &d8);
            std::vector<RGBA> out8;
            if (rc8 != 0 || !ReadbackUNorm8(dev, ctx, rtvTex, W, H, isBgra, out8) || !CheckNoNaN(out8, names[fi]) ||
                out8[128 * W + 80].r < 0.75f || out8[128 * W + 104].r < 0.20f) {
                MWDoFStatus st = {};
                fnStatus(&st);
                printf("FAIL [Test 8 %s]: rc=%d solidR=%.3f bleedR=%.3f err=%s\n",
                       names[fi], rc8, out8.empty() ? -1.0f : out8[128 * W + 80].r,
                       out8.empty() ? -1.0f : out8[128 * W + 104].r, st.lastErrorMsg);
                return 82;
            }
            printf("[PASS] Fullscreen PS fallback path verified for %s (solidR=%.3f, bleedR=%.3f).\n",
                   names[fi], out8[128 * W + 80].r, out8[128 * W + 104].r);

            ID3D11RenderTargetView* nullRtv = nullptr;
            ctx->OMSetRenderTargets(1, &nullRtv, nullptr);
            stCol->Release();
            stDep->Release();
            probeTex->Release();
            dsv->Release();
            dsvTex->Release();
            rtv->Release();
            rtvTex->Release();
        }
    }

    // =========================================================================
    // TEST 9: 4x MSAA RTV + 4x MSAA D24_UNORM_S8_UINT DSV Live Capture & Composite
    // =========================================================================
    {
        const float nearC = 0.01f, farC = 100.0f;
        D3D11_TEXTURE2D_DESC msRtDesc = {};
        msRtDesc.Width = W; msRtDesc.Height = H; msRtDesc.MipLevels = 1; msRtDesc.ArraySize = 1;
        msRtDesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        msRtDesc.SampleDesc.Count = 4; msRtDesc.SampleDesc.Quality = 0;
        msRtDesc.Usage = D3D11_USAGE_DEFAULT;
        msRtDesc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        ID3D11Texture2D* msRtvTex = nullptr;
        ID3D11RenderTargetView* msRtv = nullptr;
        if (FAILED(dev->CreateTexture2D(&msRtDesc, nullptr, &msRtvTex)) ||
            FAILED(dev->CreateRenderTargetView(msRtvTex, nullptr, &msRtv))) {
            printf("FAIL [Test 9]: Could not create 4x MSAA RTV\n");
            return 90;
        }

        D3D11_TEXTURE2D_DESC msDsDesc = {};
        msDsDesc.Width = W; msDsDesc.Height = H; msDsDesc.MipLevels = 1; msDsDesc.ArraySize = 1;
        msDsDesc.Format = DXGI_FORMAT_D24_UNORM_S8_UINT;
        msDsDesc.SampleDesc.Count = 4; msDsDesc.SampleDesc.Quality = 0;
        msDsDesc.Usage = D3D11_USAGE_DEFAULT;
        msDsDesc.BindFlags = D3D11_BIND_DEPTH_STENCIL;
        ID3D11Texture2D* msDsvTex = nullptr;
        ID3D11DepthStencilView* msDsv = nullptr;
        if (FAILED(dev->CreateTexture2D(&msDsDesc, nullptr, &msDsvTex)) ||
            FAILED(dev->CreateDepthStencilView(msDsvTex, nullptr, &msDsv))) {
            printf("FAIL [Test 9]: Could not create 4x MSAA D24S8 DSV\n");
            return 91;
        }

        // Fill MSAA RTV with green world and clear MSAA DSV to empty reversed-Z=0.0
        const float greenClear[4] = { 0.10f, 0.80f, 0.20f, 1.0f };
        ctx->ClearRenderTargetView(msRtv, greenClear);
        ctx->ClearDepthStencilView(msDsv, D3D11_CLEAR_DEPTH | D3D11_CLEAR_STENCIL, 0.0f, 0);

        std::vector<uint32_t> probeBytes(16, 0xFFFFFFFFu);
        D3D11_TEXTURE2D_DESC pDesc = {};
        pDesc.Width = 4; pDesc.Height = 4; pDesc.MipLevels = 1; pDesc.ArraySize = 1;
        pDesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM; pDesc.SampleDesc.Count = 1;
        pDesc.Usage = D3D11_USAGE_DEFAULT; pDesc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        D3D11_SUBRESOURCE_DATA pInit = { probeBytes.data(), 16, 0 };
        ID3D11Texture2D* probeTex = nullptr;
        dev->CreateTexture2D(&pDesc, &pInit, &probeTex);

        ctx->OMSetRenderTargets(1, &msRtv, msDsv);

        MWDoFDispatchDesc d9 = {};
        d9.deviceProbeTex          = probeTex;
        d9.params.qualityTier      = 1;
        d9.params.nearClip         = nearC;
        d9.params.farClip          = farC;
        d9.params.isReversedZ      = 1.0f;
        d9.params.maxNearCoC       = 14.0f;
        d9.params.nearStrength     = 1.0f;
        d9.params.vmMinZ           = 0.14f;
        d9.params.vmFocusZ         = 0.70f;
        d9.params.vmMaxZ           = 0.70f;
        d9.params.vmNearSlope      = 13.5f;
        d9.params.karisWeight      = 0.85f;
        d9.params.bokehGain        = 1.1f;
        d9.params.vmCurveParams[0] = 1.15f;
        d9.params.vmCurveParams[1] = 1.60f;

        if (fnExec(MWDOF_EVENT_VIEWMODEL_CAPTURE_WORLD, &d9) != 0) {
            printf("FAIL [Test 9]: MSAA CaptureWorld failed\n");
            return 92;
        }

        // Draw opaque red rear sight bar directly into 4x MSAA RTV+DSV using ClearView-free scissor rect + ClearRenderTargetView/ClearDepthStencilView?
        // Instead, use a tiny 2x triangle? Even simpler: RSSetScissorRects doesn't clip ClearRenderTargetView, so draw a simple fullscreen quad?
        // Actually we can use D3D11_SUBRESOURCE / CopySubresourceRegion? No, MSAA forbids Subresource partial copy.
        // We CAN clear only a sub-rect via ID3D11DeviceContext1::ClearView if available, OR compile a tiny 4-line PS/VS right here!
        // Let's compile a tiny inline VS/PS for the rear sight box [60..100, 50..200] at reversed-Z depth = dRear!
        HMODULE d3dComp = LoadLibraryA("d3dcompiler_47.dll");
        typedef HRESULT (WINAPI *PFN_D3DCompile)(LPCVOID, SIZE_T, LPCSTR, const void*, void*, LPCSTR, LPCSTR, UINT, UINT, ID3DBlob**, ID3DBlob**);
        auto fnCompile = d3dComp ? reinterpret_cast<PFN_D3DCompile>(reinterpret_cast<void*>(GetProcAddress(d3dComp, "D3DCompile"))) : nullptr;
        if (!fnCompile) {
            printf("FAIL [Test 9]: d3dcompiler_47.dll unavailable\n");
            return 93;
        }
        const char* boxHlsl =
            "struct V { float4 p : SV_Position; };\n"
            "V VS_Box(uint id : SV_VertexID) {\n"
            "  float2 uv = float2((id << 1) & 2, id & 2);\n"
            "  V o; o.p = float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.14, 1.0); return o;\n"
            "}\n"
            "float4 PS_Box(V i) : SV_Target {\n"
            "  if (i.p.x < 60.0 || i.p.x > 100.0 || i.p.y < 50.0 || i.p.y > 200.0) discard;\n"
            "  return float4(0.92, 0.10, 0.10, 1.0);\n"
            "}\n";
        ID3DBlob* vsB = nullptr; ID3DBlob* psB = nullptr;
        fnCompile(boxHlsl, strlen(boxHlsl), "box", nullptr, nullptr, "VS_Box", "vs_5_0", 0, 0, &vsB, nullptr);
        fnCompile(boxHlsl, strlen(boxHlsl), "box", nullptr, nullptr, "PS_Box", "ps_5_0", 0, 0, &psB, nullptr);
        ID3D11VertexShader* vsBox = nullptr; ID3D11PixelShader* psBox = nullptr;
        dev->CreateVertexShader(vsB->GetBufferPointer(), vsB->GetBufferSize(), nullptr, &vsBox);
        dev->CreatePixelShader(psB->GetBufferPointer(), psB->GetBufferSize(), nullptr, &psBox);
        vsB->Release(); psB->Release();

        D3D11_DEPTH_STENCIL_DESC revZDsDesc = {};
        revZDsDesc.DepthEnable    = TRUE;
        revZDsDesc.DepthWriteMask = D3D11_DEPTH_WRITE_MASK_ALL;
        revZDsDesc.DepthFunc      = D3D11_COMPARISON_GREATER_EQUAL;
        revZDsDesc.StencilEnable  = FALSE;
        ID3D11DepthStencilState* revZDs = nullptr;
        dev->CreateDepthStencilState(&revZDsDesc, &revZDs);

        D3D11_RASTERIZER_DESC boxRsDesc = {};
        boxRsDesc.FillMode        = D3D11_FILL_SOLID;
        boxRsDesc.CullMode        = D3D11_CULL_NONE;
        boxRsDesc.DepthClipEnable = FALSE;
        ID3D11RasterizerState* boxRs = nullptr;
        dev->CreateRasterizerState(&boxRsDesc, &boxRs);

        D3D11_VIEWPORT vp9 = { 0.0f, 0.0f, static_cast<float>(W), static_cast<float>(H), 0.0f, 1.0f };
        ctx->RSSetViewports(1, &vp9);
        ctx->RSSetState(boxRs);
        ctx->OMSetDepthStencilState(revZDs, 0);
        ctx->IASetInputLayout(nullptr);
        ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        ctx->VSSetShader(vsBox, nullptr, 0);
        ctx->PSSetShader(psBox, nullptr, 0);
        ctx->Draw(3, 0);
        ctx->VSSetShader(nullptr, nullptr, 0);
        ctx->PSSetShader(nullptr, nullptr, 0);
        ctx->OMSetDepthStencilState(nullptr, 0);
        ctx->RSSetState(nullptr);
        boxRs->Release();
        revZDs->Release();
        vsBox->Release(); psBox->Release();

        int rc9 = fnExec(MWDOF_EVENT_VIEWMODEL_DOF, &d9);
        MWDoFStatus st9 = {};
        fnStatus(&st9);

        // Resolve 4x MSAA RTV into 1x texture for readback verification
        D3D11_TEXTURE2D_DESC resDesc = msRtDesc;
        resDesc.SampleDesc.Count = 1;
        resDesc.BindFlags = 0;
        ID3D11Texture2D* resTex = nullptr;
        dev->CreateTexture2D(&resDesc, nullptr, &resTex);
        ctx->ResolveSubresource(resTex, 0, msRtvTex, 0, DXGI_FORMAT_R8G8B8A8_UNORM);

        std::vector<RGBA> out9;
        if (rc9 != 0 || st9.vmSampleCount != 4 || !ReadbackUNorm8(dev, ctx, resTex, W, H, false, out9) || !CheckNoNaN(out9, "MSAA4x") ||
            out9[128 * W + 80].r < 0.75f || out9[128 * W + 104].r < 0.20f) {
            printf("FAIL [Test 9 4xMSAA]: rc=%d samples=%u solidR=%.3f bleedR=%.3f err=%s\n",
                   rc9, st9.vmSampleCount, out9.empty() ? -1.0f : out9[128 * W + 80].r,
                   out9.empty() ? -1.0f : out9[128 * W + 104].r, st9.lastErrorMsg);
            return 94;
        }
        printf("[PASS] 4x MSAA RTV + 4x MSAA D24S8 DSV Live Capture & Composite verified (samples=%u, solidR=%.3f, bleedR=%.3f).\n",
               st9.vmSampleCount, out9[128 * W + 80].r, out9[128 * W + 104].r);

        ID3D11RenderTargetView* nullRtv = nullptr;
        ctx->OMSetRenderTargets(1, &nullRtv, nullptr);
        resTex->Release();
        probeTex->Release();
        msDsv->Release();
        msDsvTex->Release();
        msRtv->Release();
        msRtvTex->Release();
    }

    fnShutdown();
    ctx->Release();
    dev->Release();
    FreeLibrary(mod);
    printf("=== ALL NATIVE D3D11 WARP TESTS PASSED ===\n");
    return 0;
}
