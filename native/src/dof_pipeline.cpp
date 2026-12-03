#include "mwdof_engine.h"
#include <dxgi.h>
#include <algorithm>
#include <cmath>
#include <cstring>
#include <vector>

namespace {

inline uint32_t DivUp(uint32_t a, uint32_t b) {
    return (a + b - 1) / b;
}

// RAII guard that saves Unity's active OM RenderTargets & clears CS slots on exit.
struct D3D11StateGuard {
    ID3D11DeviceContext* ctx = nullptr;
    ID3D11RenderTargetView* savedRtvs[D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT] = {};
    ID3D11DepthStencilView* savedDsv = nullptr;

    explicit D3D11StateGuard(ID3D11DeviceContext* c) : ctx(c) {
        if (!ctx) return;
        ctx->OMGetRenderTargets(D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT, savedRtvs, &savedDsv);
        // Unbind RTV/DSV before compute dispatches so input textures bound by Unity can be read as SRVs safely.
        ID3D11RenderTargetView* nullRtvs[D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT] = {};
        ctx->OMSetRenderTargets(D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT, nullRtvs, nullptr);
    }

    ~D3D11StateGuard() {
        if (!ctx) return;
        ID3D11ShaderResourceView*  nullSrvs[8] = {};
        ID3D11UnorderedAccessView* nullUavs[4] = {};
        ID3D11Buffer*              nullCbs[2]  = {};
        ID3D11SamplerState*        nullSmps[2] = {};
        ctx->CSSetShaderResources(0, 8, nullSrvs);
        ctx->CSSetUnorderedAccessViews(0, 4, nullUavs, nullptr);
        ctx->CSSetConstantBuffers(0, 2, nullCbs);
        ctx->CSSetSamplers(0, 2, nullSmps);
        ctx->CSSetShader(nullptr, nullptr, 0);

        ctx->OMSetRenderTargets(D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT, savedRtvs, savedDsv);
        for (UINT i = 0; i < D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT; ++i) {
            SafeRelease(savedRtvs[i]);
        }
        SafeRelease(savedDsv);
    }
};

inline void UnbindCsSlots(ID3D11DeviceContext* ctx) {
    ID3D11ShaderResourceView*  nullSrvs[8] = {};
    ID3D11UnorderedAccessView* nullUavs[4] = {};
    ctx->CSSetShaderResources(0, 8, nullSrvs);
    ctx->CSSetUnorderedAccessViews(0, 4, nullUavs, nullptr);
}

} // namespace

DXGI_FORMAT ToSrvFormat(DXGI_FORMAT texFmt, bool isDepth) {
    if (isDepth) {
        switch (texFmt) {
            case DXGI_FORMAT_R24G8_TYPELESS:
            case DXGI_FORMAT_D24_UNORM_S8_UINT:
            case DXGI_FORMAT_R24_UNORM_X8_TYPELESS:
                return DXGI_FORMAT_R24_UNORM_X8_TYPELESS;
            case DXGI_FORMAT_R32_TYPELESS:
            case DXGI_FORMAT_D32_FLOAT:
            case DXGI_FORMAT_R32_FLOAT:
                return DXGI_FORMAT_R32_FLOAT;
            case DXGI_FORMAT_R32G8X24_TYPELESS:
            case DXGI_FORMAT_D32_FLOAT_S8X24_UINT:
            case DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS:
                return DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS;
            case DXGI_FORMAT_R16_TYPELESS:
            case DXGI_FORMAT_D16_UNORM:
            case DXGI_FORMAT_R16_UNORM:
                return DXGI_FORMAT_R16_UNORM;
            default:
                return texFmt;
        }
    }

    switch (texFmt) {
        case DXGI_FORMAT_R8G8B8A8_TYPELESS:
            return DXGI_FORMAT_R8G8B8A8_UNORM;
        case DXGI_FORMAT_B8G8R8A8_TYPELESS:
            return DXGI_FORMAT_B8G8R8A8_UNORM;
        case DXGI_FORMAT_R16G16B16A16_TYPELESS:
            return DXGI_FORMAT_R16G16B16A16_FLOAT;
        case DXGI_FORMAT_R10G10B10A2_TYPELESS:
            return DXGI_FORMAT_R10G10B10A2_UNORM;
        case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB:
            // Concrete UNORM_SRGB textures must use matching UNORM_SRGB SRV format in D3D11 (auto-linearizes on load/sample!).
            return DXGI_FORMAT_R8G8B8A8_UNORM_SRGB;
        case DXGI_FORMAT_B8G8R8A8_UNORM_SRGB:
            return DXGI_FORMAT_B8G8R8A8_UNORM_SRGB;
        default:
            return texFmt;
    }
}

DXGI_FORMAT ToUavFormat(DXGI_FORMAT texFmt) {
    switch (texFmt) {
        case DXGI_FORMAT_R16G16B16A16_FLOAT:
        case DXGI_FORMAT_R16G16B16A16_TYPELESS:
            return DXGI_FORMAT_R16G16B16A16_FLOAT;
        case DXGI_FORMAT_R11G11B10_FLOAT:
            return DXGI_FORMAT_R11G11B10_FLOAT;
        case DXGI_FORMAT_R10G10B10A2_UNORM:
        case DXGI_FORMAT_R10G10B10A2_TYPELESS:
            return DXGI_FORMAT_R10G10B10A2_UNORM;
        case DXGI_FORMAT_B8G8R8A8_UNORM:
        case DXGI_FORMAT_B8G8R8A8_UNORM_SRGB:
        case DXGI_FORMAT_B8G8R8A8_TYPELESS:
            return DXGI_FORMAT_B8G8R8A8_UNORM;
        case DXGI_FORMAT_R8G8B8A8_UNORM:
        case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB:
        case DXGI_FORMAT_R8G8B8A8_TYPELESS:
        default:
            return DXGI_FORMAT_R8G8B8A8_UNORM;
    }
}

bool GpuTexture2D::Ensure(ID3D11Device* dev, uint32_t w, uint32_t h, DXGI_FORMAT fmt) {
    if (tex && width == w && height == h && format == fmt) {
        return true;
    }
    Release();

    D3D11_TEXTURE2D_DESC desc = {};
    desc.Width              = w;
    desc.Height             = h;
    desc.MipLevels          = 1;
    desc.ArraySize          = 1;
    desc.Format             = fmt;
    desc.SampleDesc.Count   = 1;
    desc.SampleDesc.Quality = 0;
    desc.Usage              = D3D11_USAGE_DEFAULT;
    desc.BindFlags          = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS;

    if (FAILED(dev->CreateTexture2D(&desc, nullptr, &tex)) || !tex) {
        Release();
        return false;
    }

    D3D11_SHADER_RESOURCE_VIEW_DESC srvDesc = {};
    srvDesc.Format                    = fmt;
    srvDesc.ViewDimension             = D3D11_SRV_DIMENSION_TEXTURE2D;
    srvDesc.Texture2D.MostDetailedMip = 0;
    srvDesc.Texture2D.MipLevels       = 1;
    if (FAILED(dev->CreateShaderResourceView(tex, &srvDesc, &srv)) || !srv) {
        Release();
        return false;
    }

    D3D11_UNORDERED_ACCESS_VIEW_DESC uavDesc = {};
    uavDesc.Format             = fmt;
    uavDesc.ViewDimension      = D3D11_UAV_DIMENSION_TEXTURE2D;
    uavDesc.Texture2D.MipSlice = 0;
    if (FAILED(dev->CreateUnorderedAccessView(tex, &uavDesc, &uav)) || !uav) {
        Release();
        return false;
    }

    width = w;
    height = h;
    format = fmt;
    return true;
}

MWDoFEngine& MWDoFEngine::Instance() {
    static MWDoFEngine inst;
    return inst;
}

void MWDoFEngine::SetShaderDirectory(const char* utf8Dir) {
    SrwGuard lock(m_mutex);
    m_shaderDir = utf8Dir ? utf8Dir : "";
    m_shaders.SetExternalDirectory(m_shaderDir);
}

void MWDoFEngine::RequestShaderReload() {
    m_reloadRequested.store(true);
}

void MWDoFEngine::GetVmDepthMetrics(MWDoFVmDepthMetrics* outMetrics) {
    if (!outMetrics) return;
    SrwGuard lock(m_mutex);
    *outMetrics = m_metrics;
}

void MWDoFEngine::GetStatus(MWDoFStatus* outStatus) {
    if (!outStatus) return;
    SrwGuard lock(m_mutex);
    memset(outStatus, 0, sizeof(MWDoFStatus));
    outStatus->initialized         = (m_device != nullptr) ? 1u : 0u;
    outStatus->shadersReady        = m_shaders.IsReady() ? 1u : 0u;
    outStatus->reloadCount         = m_shaders.GetReloadCount();
    outStatus->usedExternalShaders = m_shaders.GetActive().fromExternal ? 1u : 0u;
    outStatus->lastErrorCode       = m_lastErrorCode;
    outStatus->worldPassCount      = m_worldPassCount;
    outStatus->vmPassCount         = m_vmPassCount;
    strncpy(outStatus->lastErrorMsg, m_lastErrorMsg.c_str(), sizeof(outStatus->lastErrorMsg) - 1);
    strncpy(outStatus->gpuName,      m_gpuName.c_str(),      sizeof(outStatus->gpuName) - 1);
}

void MWDoFEngine::SetError(uint32_t code, const std::string& msg) {
    SrwGuard lock(m_mutex);
    m_lastErrorCode = code;
    m_lastErrorMsg  = msg;
}

bool MWDoFEngine::EnsureDeviceFromTexture(ID3D11Texture2D* tex) {
    if (!tex) {
        SetError(1, "Null input ID3D11Texture2D pointer.");
        return false;
    }

    ID3D11Device* dev = nullptr;
    tex->GetDevice(&dev);
    if (!dev) {
        SetError(2, "ID3D11Texture2D::GetDevice returned null.");
        return false;
    }

    if (dev != m_device) {
        ReleaseAllResources();
        m_device = dev; // Keep the reference returned by GetDevice
        m_device->GetImmediateContext(&m_ctx);

        // Query GPU adapter description for telemetry
        IDXGIDevice* dxgiDev = nullptr;
        if (SUCCEEDED(m_device->QueryInterface(__uuidof(IDXGIDevice), reinterpret_cast<void**>(&dxgiDev))) && dxgiDev) {
            IDXGIAdapter* adapter = nullptr;
            if (SUCCEEDED(dxgiDev->GetAdapter(&adapter)) && adapter) {
                DXGI_ADAPTER_DESC adesc = {};
                if (SUCCEEDED(adapter->GetDesc(&adesc))) {
                    char utf8Name[128] = {};
                    WideCharToMultiByte(CP_UTF8, 0, adesc.Description, -1, utf8Name, sizeof(utf8Name) - 1, nullptr, nullptr);
                    SrwGuard lock(m_mutex);
                    m_gpuName = utf8Name;
                }
                adapter->Release();
            }
            dxgiDev->Release();
        }

        if (!EnsureCommonResources()) {
            return false;
        }

        std::string err;
        {
            SrwGuard lock(m_mutex);
            m_shaders.SetExternalDirectory(m_shaderDir);
        }
        if (!m_shaders.CompileAndSwap(m_device, err)) {
            SetError(10, err);
            return false;
        }
        SetError(0, "");
    } else {
        dev->Release();
    }

    if (m_reloadRequested.exchange(false)) {
        std::string err;
        {
            SrwGuard lock(m_mutex);
            m_shaders.SetExternalDirectory(m_shaderDir);
        }
        if (!m_shaders.CompileAndSwap(m_device, err)) {
            SetError(11, err);
            // Keep previously valid shaders active so game never goes black!
        } else {
            SetError(0, "");
        }
    }

    return m_device != nullptr && m_ctx != nullptr && m_shaders.IsReady();
}

bool MWDoFEngine::EnsureCommonResources() {
    D3D11_BUFFER_DESC cbDesc = {};
    cbDesc.ByteWidth      = sizeof(MWDoFParamsCPU);
    cbDesc.Usage          = D3D11_USAGE_DYNAMIC;
    cbDesc.BindFlags      = D3D11_BIND_CONSTANT_BUFFER;
    cbDesc.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
    if (FAILED(m_device->CreateBuffer(&cbDesc, nullptr, &m_cbuffer))) {
        SetError(20, "Failed to create constant buffer.");
        return false;
    }

    D3D11_SAMPLER_DESC smpDesc = {};
    smpDesc.AddressU = D3D11_TEXTURE_ADDRESS_CLAMP;
    smpDesc.AddressV = D3D11_TEXTURE_ADDRESS_CLAMP;
    smpDesc.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
    smpDesc.MaxLOD   = D3D11_FLOAT32_MAX;
    smpDesc.Filter   = D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT;
    if (FAILED(m_device->CreateSamplerState(&smpDesc, &m_linearClamp))) {
        SetError(21, "Failed to create linear clamp sampler.");
        return false;
    }

    smpDesc.Filter = D3D11_FILTER_MIN_MAG_MIP_POINT;
    if (FAILED(m_device->CreateSamplerState(&smpDesc, &m_pointClamp))) {
        SetError(22, "Failed to create point clamp sampler.");
        return false;
    }

    // Create GPU depth histogram structured buffer (72 uints) + double-buffered staging buffers
    D3D11_BUFFER_DESC sbDesc = {};
    sbDesc.ByteWidth           = 72 * sizeof(uint32_t);
    sbDesc.Usage               = D3D11_USAGE_DEFAULT;
    sbDesc.BindFlags           = D3D11_BIND_UNORDERED_ACCESS;
    sbDesc.MiscFlags           = D3D11_RESOURCE_MISC_BUFFER_STRUCTURED;
    sbDesc.StructureByteStride = sizeof(uint32_t);
    if (FAILED(m_device->CreateBuffer(&sbDesc, nullptr, &m_statsGpuBuf))) {
        SetError(23, "Failed to create VM depth stats GPU buffer.");
        return false;
    }

    D3D11_UNORDERED_ACCESS_VIEW_DESC sbUavDesc = {};
    sbUavDesc.Format              = DXGI_FORMAT_UNKNOWN;
    sbUavDesc.ViewDimension       = D3D11_UAV_DIMENSION_BUFFER;
    sbUavDesc.Buffer.FirstElement = 0;
    sbUavDesc.Buffer.NumElements  = 72;
    if (FAILED(m_device->CreateUnorderedAccessView(m_statsGpuBuf, &sbUavDesc, &m_statsUav))) {
        SetError(24, "Failed to create VM depth stats UAV.");
        return false;
    }

    D3D11_BUFFER_DESC stgDesc = {};
    stgDesc.ByteWidth      = 72 * sizeof(uint32_t);
    stgDesc.Usage          = D3D11_USAGE_STAGING;
    stgDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    for (int i = 0; i < 2; ++i) {
        if (FAILED(m_device->CreateBuffer(&stgDesc, nullptr, &m_statsStaging[i]))) {
            SetError(25, "Failed to create VM depth stats staging buffer.");
            return false;
        }
        m_statsHasPending[i] = false;
    }

    return true;
}

bool MWDoFEngine::EnsureViewModelResources(uint32_t w, uint32_t h, DXGI_FORMAT outFmt) {
    uint32_t hw = std::max(1u, DivUp(w, 2));
    uint32_t hh = std::max(1u, DivUp(h, 2));
    uint32_t tw = std::max(1u, DivUp(w, 8));
    uint32_t th = std::max(1u, DivUp(h, 8));

    if (m_vmCocTex.width != w || m_vmCocTex.height != h) {
        ClearSrvCache();
    }

    return m_vmCocTex.Ensure(m_device, w, h, DXGI_FORMAT_R16G16_FLOAT) &&
           m_vmTileTex.Ensure(m_device, tw, th, DXGI_FORMAT_R16G16_FLOAT) &&
           m_vmTileDilTex.Ensure(m_device, tw, th, DXGI_FORMAT_R16G16_FLOAT) &&
           m_vmHalfColorTex.Ensure(m_device, hw, hh, DXGI_FORMAT_R16G16B16A16_FLOAT) &&
           m_vmHalfCocTex.Ensure(m_device, hw, hh, DXGI_FORMAT_R16_FLOAT) &&
           m_vmBokehTex.Ensure(m_device, hw, hh, DXGI_FORMAT_R16G16B16A16_FLOAT) &&
           m_vmFillTex.Ensure(m_device, hw, hh, DXGI_FORMAT_R16G16B16A16_FLOAT) &&
           m_vmFinalOutTex.Ensure(m_device, w, h, outFmt);
}

bool MWDoFEngine::EnsureWorldResources(uint32_t w, uint32_t h, DXGI_FORMAT outFmt) {
    uint32_t hw = std::max(1u, DivUp(w, 2));
    uint32_t hh = std::max(1u, DivUp(h, 2));
    uint32_t tw = std::max(1u, DivUp(w, 8));
    uint32_t th = std::max(1u, DivUp(h, 8));

    if (m_worldCocTex.width != w || m_worldCocTex.height != h) {
        ClearSrvCache();
    }

    return m_worldCocTex.Ensure(m_device, w, h, DXGI_FORMAT_R16_FLOAT) &&
           m_worldTileTex.Ensure(m_device, tw, th, DXGI_FORMAT_R16G16B16A16_FLOAT) &&
           m_worldTileDilTex.Ensure(m_device, tw, th, DXGI_FORMAT_R16G16B16A16_FLOAT) &&
           m_worldHalfNearTex.Ensure(m_device, hw, hh, DXGI_FORMAT_R16G16B16A16_FLOAT) &&
           m_worldHalfFarTex.Ensure(m_device, hw, hh, DXGI_FORMAT_R16G16B16A16_FLOAT) &&
           m_worldHalfNearCocTex.Ensure(m_device, hw, hh, DXGI_FORMAT_R16_FLOAT) &&
           m_worldBokehNearTex.Ensure(m_device, hw, hh, DXGI_FORMAT_R16G16B16A16_FLOAT) &&
           m_worldBokehFarTex.Ensure(m_device, hw, hh, DXGI_FORMAT_R16G16B16A16_FLOAT) &&
           m_worldFillNearTex.Ensure(m_device, hw, hh, DXGI_FORMAT_R16G16B16A16_FLOAT) &&
           m_worldFillFarTex.Ensure(m_device, hw, hh, DXGI_FORMAT_R16G16B16A16_FLOAT) &&
           m_worldFinalOutTex.Ensure(m_device, w, h, outFmt);
}

ID3D11ShaderResourceView* MWDoFEngine::GetOrCreateSrv(ID3D11Texture2D* tex, bool isDepth) {
    if (!tex) return nullptr;

    D3D11_TEXTURE2D_DESC desc = {};
    tex->GetDesc(&desc);

    auto it = m_srvCache.find(tex);
    if (it != m_srvCache.end()) {
        if (it->second.texFormat == desc.Format &&
            it->second.width == desc.Width &&
            it->second.height == desc.Height &&
            it->second.srv != nullptr) {
            return it->second.srv;
        }
        SafeRelease(it->second.srv);
        m_srvCache.erase(it);
    }

    if (m_srvCache.size() >= 16) {
        ClearSrvCache();
    }

    if ((desc.BindFlags & D3D11_BIND_SHADER_RESOURCE) == 0) {
        char buf[128];
        snprintf(buf, sizeof(buf), "Texture missing D3D11_BIND_SHADER_RESOURCE (fmt=%u, bind=0x%X, depth=%d)",
                 static_cast<unsigned>(desc.Format), static_cast<unsigned>(desc.BindFlags), isDepth ? 1 : 0);
        SetError(30, buf);
        return nullptr;
    }

    D3D11_SHADER_RESOURCE_VIEW_DESC srvDesc = {};
    srvDesc.Format                    = ToSrvFormat(desc.Format, isDepth);
    srvDesc.ViewDimension             = D3D11_SRV_DIMENSION_TEXTURE2D;
    srvDesc.Texture2D.MostDetailedMip = 0;
    srvDesc.Texture2D.MipLevels       = 1;

    ID3D11ShaderResourceView* srv = nullptr;
    HRESULT hr = m_device->CreateShaderResourceView(tex, &srvDesc, &srv);
    if (FAILED(hr) || !srv) {
        char buf[160];
        snprintf(buf, sizeof(buf), "CreateShaderResourceView failed (texFmt=%u, srvFmt=%u, depth=%d, HR=0x%08X)",
                 static_cast<unsigned>(desc.Format), static_cast<unsigned>(srvDesc.Format),
                 isDepth ? 1 : 0, static_cast<unsigned>(hr));
        SetError(31, buf);
        return nullptr;
    }

    CachedSrv entry;
    entry.srv       = srv;
    entry.texFormat = desc.Format;
    entry.width     = desc.Width;
    entry.height    = desc.Height;
    m_srvCache[tex] = entry;
    return srv;
}

DXGI_FORMAT ToTypelessDepthFormat(DXGI_FORMAT texFmt) {
    switch (texFmt) {
        case DXGI_FORMAT_D24_UNORM_S8_UINT:
        case DXGI_FORMAT_R24G8_TYPELESS:
        case DXGI_FORMAT_R24_UNORM_X8_TYPELESS:
            return DXGI_FORMAT_R24G8_TYPELESS;
        case DXGI_FORMAT_D32_FLOAT:
        case DXGI_FORMAT_R32_TYPELESS:
        case DXGI_FORMAT_R32_FLOAT:
            return DXGI_FORMAT_R32_TYPELESS;
        case DXGI_FORMAT_D32_FLOAT_S8X24_UINT:
        case DXGI_FORMAT_R32G8X24_TYPELESS:
        case DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS:
            return DXGI_FORMAT_R32G8X24_TYPELESS;
        case DXGI_FORMAT_D16_UNORM:
        case DXGI_FORMAT_R16_TYPELESS:
        case DXGI_FORMAT_R16_UNORM:
            return DXGI_FORMAT_R16_TYPELESS;
        default:
            return texFmt;
    }
}

ID3D11ShaderResourceView* MWDoFEngine::GetOrCreateDepthSrvWithCopy(ID3D11Texture2D* depthTex, GpuTexture2D& copySlot) {
    if (!depthTex) return nullptr;

    D3D11_TEXTURE2D_DESC desc = {};
    depthTex->GetDesc(&desc);

    // Fast path: texture already supports D3D11_BIND_SHADER_RESOURCE
    if ((desc.BindFlags & D3D11_BIND_SHADER_RESOURCE) != 0) {
        return GetOrCreateSrv(depthTex, true);
    }

    // Fallback path for Unity D24_UNORM_S8_UINT depth-stencil buffers (which have full 8-bit Stencil
    // for HUD/Portal red dots, but may omit D3D11_BIND_SHADER_RESOURCE):
    // CopyResource into a matching typeless SRV-capable texture on GPU (~0.02ms).
    DXGI_FORMAT typelessFmt = ToTypelessDepthFormat(desc.Format);
    DXGI_FORMAT srvFmt      = ToSrvFormat(desc.Format, true);

    if (!copySlot.tex || copySlot.width != desc.Width || copySlot.height != desc.Height || copySlot.format != typelessFmt) {
        copySlot.Release();

        D3D11_TEXTURE2D_DESC cDesc = {};
        cDesc.Width              = desc.Width;
        cDesc.Height             = desc.Height;
        cDesc.MipLevels          = 1;
        cDesc.ArraySize          = 1;
        cDesc.Format             = typelessFmt;
        cDesc.SampleDesc.Count   = 1;
        cDesc.SampleDesc.Quality = 0;
        cDesc.Usage              = D3D11_USAGE_DEFAULT;
        cDesc.BindFlags          = D3D11_BIND_SHADER_RESOURCE;

        HRESULT hr = m_device->CreateTexture2D(&cDesc, nullptr, &copySlot.tex);
        if (FAILED(hr) || !copySlot.tex) {
            char buf[160];
            snprintf(buf, sizeof(buf), "CreateTexture2D depth copy failed (srcFmt=%u, typeless=%u, HR=0x%08X)",
                     static_cast<unsigned>(desc.Format), static_cast<unsigned>(typelessFmt), static_cast<unsigned>(hr));
            SetError(32, buf);
            return nullptr;
        }

        D3D11_SHADER_RESOURCE_VIEW_DESC srvDesc = {};
        srvDesc.Format                    = srvFmt;
        srvDesc.ViewDimension             = D3D11_SRV_DIMENSION_TEXTURE2D;
        srvDesc.Texture2D.MostDetailedMip = 0;
        srvDesc.Texture2D.MipLevels       = 1;

        hr = m_device->CreateShaderResourceView(copySlot.tex, &srvDesc, &copySlot.srv);
        if (FAILED(hr) || !copySlot.srv) {
            char buf[160];
            snprintf(buf, sizeof(buf), "CreateSRV depth copy failed (srcFmt=%u, srvFmt=%u, HR=0x%08X)",
                     static_cast<unsigned>(desc.Format), static_cast<unsigned>(srvFmt), static_cast<unsigned>(hr));
            SetError(33, buf);
            copySlot.Release();
            return nullptr;
        }

        copySlot.width  = desc.Width;
        copySlot.height = desc.Height;
        copySlot.format = typelessFmt;
    }

    m_ctx->CopyResource(copySlot.tex, depthTex);
    return copySlot.srv;
}

void MWDoFEngine::ClearSrvCache() {
    for (auto& kv : m_srvCache) {
        SafeRelease(kv.second.srv);
    }
    m_srvCache.clear();
}

void MWDoFEngine::UpdateConstantBuffer(const MWDoFParamsCPU& params) {
    D3D11_MAPPED_SUBRESOURCE mapped = {};
    if (SUCCEEDED(m_ctx->Map(m_cbuffer, 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped))) {
        memcpy(mapped.pData, &params, sizeof(MWDoFParamsCPU));
        m_ctx->Unmap(m_cbuffer, 0);
    }
}

void MWDoFEngine::DecodeHistogramAndStore(const uint32_t* data, float farCutoff) {
    if (!data) return;
    uint32_t totalValid = data[64];
    uint32_t minTenthMm = data[65];
    uint32_t maxTenthMm = data[66];
    uint32_t centerSum  = data[67];
    uint32_t centerCnt  = data[68];
    uint32_t farRetCnt  = data[69];

    MWDoFVmDepthMetrics m = {};
    m.validPixels      = totalValid;
    m.centerPixels     = centerCnt;
    m.farReticlePixels = farRetCnt;
    m.frameId          = m_statsFrame;

    if (totalValid > 0) {
        float cutoff = std::max(farCutoff, 1.4f);
        float span   = cutoff - 0.03f;
        m.minZ = (minTenthMm < 0x7FFFFFFFu) ? (static_cast<float>(minTenthMm) * 0.0001f) : 0.03f;
        m.maxZ = static_cast<float>(maxTenthMm) * 0.0001f;
        m.centerSightZ = (centerCnt > 0) ? (static_cast<float>(centerSum) * 0.0001f / static_cast<float>(centerCnt)) : 0.0f;

        auto percentile = [&](float frac) -> float {
            uint64_t target = static_cast<uint64_t>(std::ceil(static_cast<double>(totalValid) * frac));
            uint64_t accum  = 0;
            for (uint32_t b = 0; b < 64; ++b) {
                accum += data[b];
                if (accum >= target) {
                    return 0.03f + ((static_cast<float>(b) + 0.5f) / 64.0f) * span;
                }
            }
            return m.maxZ;
        };

        m.p15Z = percentile(0.15f);
        m.p50Z = percentile(0.50f);
        m.p85Z = percentile(0.85f);
        m.p95Z = percentile(0.95f);
    }

    SrwGuard lock(m_mutex);
    m_metrics = m;
}

int MWDoFEngine::Execute(int eventId, const MWDoFDispatchDesc* desc, bool syncReadback) {
    if (eventId == MWDOF_EVENT_SHUTDOWN) {
        ShutdownOnRenderThread();
        return 0;
    }
    if (!desc) {
        SetError(3, "Null MWDoFDispatchDesc.");
        return -1;
    }

    ID3D11Texture2D* probeTex = (eventId == MWDOF_EVENT_WORLD_DOF)
        ? static_cast<ID3D11Texture2D*>(desc->worldColorTex)
        : static_cast<ID3D11Texture2D*>(desc->vmColorTex);

    if (!EnsureDeviceFromTexture(probeTex)) {
        return -2;
    }

    D3D11StateGuard stateGuard(m_ctx);

    if (eventId == MWDOF_EVENT_WORLD_DOF) {
        return ExecuteWorldPass(*desc);
    } else if (eventId == MWDOF_EVENT_VIEWMODEL_DOF) {
        return ExecuteViewModelPass(*desc, syncReadback);
    }
    return -3;
}

int MWDoFEngine::ExecuteViewModelPass(const MWDoFDispatchDesc& desc, bool syncReadback) {
    auto* worldSnapTex = static_cast<ID3D11Texture2D*>(desc.worldColorTex);
    auto* vmColorTex   = static_cast<ID3D11Texture2D*>(desc.vmColorTex);
    auto* vmDepthTex   = static_cast<ID3D11Texture2D*>(desc.vmDepthTex);
    auto* vmOutTex     = static_cast<ID3D11Texture2D*>(desc.vmOutTex);

    if (!worldSnapTex || !vmColorTex || !vmDepthTex || !vmOutTex) {
        SetError(40, "Missing required ViewModel D3D11 texture pointer.");
        return -40;
    }

    D3D11_TEXTURE2D_DESC outDesc = {};
    vmOutTex->GetDesc(&outDesc);
    uint32_t w = outDesc.Width;
    uint32_t h = outDesc.Height;
    if (w == 0 || h == 0) return -41;

    DXGI_FORMAT outUavFmt = ToUavFormat(outDesc.Format);
    if (!EnsureViewModelResources(w, h, outUavFmt)) {
        SetError(42, "Failed to allocate ViewModel intermediate textures.");
        return -42;
    }

    ID3D11ShaderResourceView* worldSnapSrv = GetOrCreateSrv(worldSnapTex, false);
    ID3D11ShaderResourceView* vmColorSrv   = GetOrCreateSrv(vmColorTex, false);
    ID3D11ShaderResourceView* vmDepthSrv   = GetOrCreateDepthSrvWithCopy(vmDepthTex, m_vmDepthCopy);
    if (!worldSnapSrv || !vmColorSrv || !vmDepthSrv) {
        return -43;
    }

    MWDoFParamsCPU params = desc.params;
    params.width      = w;
    params.height     = h;
    params.halfWidth  = std::max(1u, DivUp(w, 2));
    params.halfHeight = std::max(1u, DivUp(h, 2));
    params.tileWidth  = std::max(1u, DivUp(w, 8));
    params.tileHeight = std::max(1u, DivUp(h, 8));
    params.aspect     = static_cast<float>(w) / static_cast<float>(h);
    params.invRes[0]  = 1.0f / static_cast<float>(w);
    params.invRes[1]  = 1.0f / static_cast<float>(h);
    params.invRes[2]  = 1.0f / static_cast<float>(params.halfWidth);
    params.invRes[3]  = 1.0f / static_cast<float>(params.halfHeight);
    UpdateConstantBuffer(params);

    const ShaderSet& sh = m_shaders.GetActive();
    ID3D11SamplerState* samplers[2] = { m_linearClamp, m_pointClamp };
    m_ctx->CSSetConstantBuffers(0, 1, &m_cbuffer);
    m_ctx->CSSetSamplers(0, 2, samplers);

    // --- Pass 0: GPU 64-bin Linear Depth Histogram (Zero-stall double-buffered readback) ---
    {
        UnbindCsSlots(m_ctx);
        m_ctx->CSSetShader(sh.csVmClearStats, nullptr, 0);
        m_ctx->CSSetUnorderedAccessViews(0, 1, &m_statsUav, nullptr);
        m_ctx->Dispatch(2, 1, 1);

        m_ctx->CSSetShader(sh.csVmDepthStats, nullptr, 0);
        m_ctx->CSSetShaderResources(0, 1, &vmDepthSrv);
        m_ctx->Dispatch(DivUp(params.halfWidth, 8), DivUp(params.halfHeight, 8), 1);
        UnbindCsSlots(m_ctx);

        uint32_t curSlot  = m_statsFrame & 1u;
        uint32_t readSlot = syncReadback ? curSlot : ((m_statsFrame + 1u) & 1u);
        m_ctx->CopyResource(m_statsStaging[curSlot], m_statsGpuBuf);
        m_statsHasPending[curSlot] = true;

        if (m_statsHasPending[readSlot]) {
            D3D11_MAPPED_SUBRESOURCE mapped = {};
            UINT mapFlags = syncReadback ? 0 : D3D11_MAP_FLAG_DO_NOT_WAIT;
            if (SUCCEEDED(m_ctx->Map(m_statsStaging[readSlot], 0, D3D11_MAP_READ, mapFlags, &mapped))) {
                DecodeHistogramAndStore(static_cast<const uint32_t*>(mapped.pData), params.vmCurveParams[1]);
                m_ctx->Unmap(m_statsStaging[readSlot], 0);
                m_statsHasPending[readSlot] = false;
            }
        }
        m_statsFrame++;
    }

    // --- Pass 1: CS_VmCoCAndMask ---
    {
        m_ctx->CSSetShader(sh.csVmCoCAndMask, nullptr, 0);
        m_ctx->CSSetShaderResources(0, 1, &vmDepthSrv);
        m_ctx->CSSetUnorderedAccessViews(0, 1, &m_vmCocTex.uav, nullptr);
        m_ctx->Dispatch(DivUp(w, 8), DivUp(h, 8), 1);
        UnbindCsSlots(m_ctx);
    }

    // --- Pass 2: CS_VmTileCoC ---
    {
        m_ctx->CSSetShader(sh.csVmTileCoC, nullptr, 0);
        m_ctx->CSSetShaderResources(0, 1, &m_vmCocTex.srv);
        m_ctx->CSSetUnorderedAccessViews(0, 1, &m_vmTileTex.uav, nullptr);
        m_ctx->Dispatch(params.tileWidth, params.tileHeight, 1);
        UnbindCsSlots(m_ctx);
    }

    // --- Pass 3: CS_VmTileDilate ---
    {
        m_ctx->CSSetShader(sh.csVmTileDilate, nullptr, 0);
        m_ctx->CSSetShaderResources(0, 1, &m_vmTileTex.srv);
        m_ctx->CSSetUnorderedAccessViews(0, 1, &m_vmTileDilTex.uav, nullptr);
        m_ctx->Dispatch(DivUp(params.tileWidth, 8), DivUp(params.tileHeight, 8), 1);
        UnbindCsSlots(m_ctx);
    }

    // --- Pass 4: CS_VmPrefilter ---
    {
        ID3D11ShaderResourceView*  srvs[2] = { vmColorSrv, m_vmCocTex.srv };
        ID3D11UnorderedAccessView* uavs[2] = { m_vmHalfColorTex.uav, m_vmHalfCocTex.uav };
        m_ctx->CSSetShader(sh.csVmPrefilter, nullptr, 0);
        m_ctx->CSSetShaderResources(0, 2, srvs);
        m_ctx->CSSetUnorderedAccessViews(0, 2, uavs, nullptr);
        m_ctx->Dispatch(DivUp(params.halfWidth, 8), DivUp(params.halfHeight, 8), 1);
        UnbindCsSlots(m_ctx);
    }

    // --- Pass 5: CS_VmBokeh ---
    {
        ID3D11ShaderResourceView* srvs[3] = { m_vmHalfColorTex.srv, m_vmHalfCocTex.srv, m_vmTileDilTex.srv };
        m_ctx->CSSetShader(sh.csVmBokeh, nullptr, 0);
        m_ctx->CSSetShaderResources(0, 3, srvs);
        m_ctx->CSSetUnorderedAccessViews(0, 1, &m_vmBokehTex.uav, nullptr);
        m_ctx->Dispatch(DivUp(params.halfWidth, 8), DivUp(params.halfHeight, 8), 1);
        UnbindCsSlots(m_ctx);
    }

    // --- Pass 6: CS_VmFloodFill ---
    {
        m_ctx->CSSetShader(sh.csVmFloodFill, nullptr, 0);
        m_ctx->CSSetShaderResources(0, 1, &m_vmBokehTex.srv);
        m_ctx->CSSetUnorderedAccessViews(0, 1, &m_vmFillTex.uav, nullptr);
        m_ctx->Dispatch(DivUp(params.halfWidth, 8), DivUp(params.halfHeight, 8), 1);
        UnbindCsSlots(m_ctx);
    }

    // --- Pass 7: CS_VmComposite ---
    {
        ID3D11ShaderResourceView* srvs[6] = {
            worldSnapSrv, vmColorSrv, m_vmCocTex.srv, m_vmFillTex.srv, m_vmTileDilTex.srv, vmDepthSrv
        };
        m_ctx->CSSetShader(sh.csVmComposite, nullptr, 0);
        m_ctx->CSSetShaderResources(0, 6, srvs);
        m_ctx->CSSetUnorderedAccessViews(0, 1, &m_vmFinalOutTex.uav, nullptr);
        m_ctx->Dispatch(DivUp(w, 8), DivUp(h, 8), 1);
        UnbindCsSlots(m_ctx);
    }

    // Copy finished composite into Unity's output texture (safe even when vmOutTex == vmColorTex or sRGB!)
    m_ctx->CopyResource(vmOutTex, m_vmFinalOutTex.tex);

    {
        SrwGuard lock(m_mutex);
        m_vmPassCount++;
    }
    return 0;
}

int MWDoFEngine::ExecuteWorldPass(const MWDoFDispatchDesc& desc) {
    auto* worldColorTex = static_cast<ID3D11Texture2D*>(desc.worldColorTex);
    auto* worldDepthTex = static_cast<ID3D11Texture2D*>(desc.worldDepthTex);
    auto* worldOutTex   = static_cast<ID3D11Texture2D*>(desc.worldOutTex);

    if (!worldColorTex || !worldDepthTex || !worldOutTex) {
        SetError(50, "Missing required World D3D11 texture pointer.");
        return -50;
    }

    D3D11_TEXTURE2D_DESC outDesc = {};
    worldOutTex->GetDesc(&outDesc);
    uint32_t w = outDesc.Width;
    uint32_t h = outDesc.Height;
    if (w == 0 || h == 0) return -51;

    DXGI_FORMAT outUavFmt = ToUavFormat(outDesc.Format);
    if (!EnsureWorldResources(w, h, outUavFmt)) {
        SetError(52, "Failed to allocate World intermediate textures.");
        return -52;
    }

    ID3D11ShaderResourceView* worldColorSrv = GetOrCreateSrv(worldColorTex, false);
    ID3D11ShaderResourceView* worldDepthSrv = GetOrCreateDepthSrvWithCopy(worldDepthTex, m_worldDepthCopy);
    if (!worldColorSrv || !worldDepthSrv) {
        return -53;
    }

    MWDoFParamsCPU params = desc.params;
    params.width      = w;
    params.height     = h;
    params.halfWidth  = std::max(1u, DivUp(w, 2));
    params.halfHeight = std::max(1u, DivUp(h, 2));
    params.tileWidth  = std::max(1u, DivUp(w, 8));
    params.tileHeight = std::max(1u, DivUp(h, 8));
    params.aspect     = static_cast<float>(w) / static_cast<float>(h);
    params.invRes[0]  = 1.0f / static_cast<float>(w);
    params.invRes[1]  = 1.0f / static_cast<float>(h);
    params.invRes[2]  = 1.0f / static_cast<float>(params.halfWidth);
    params.invRes[3]  = 1.0f / static_cast<float>(params.halfHeight);
    UpdateConstantBuffer(params);

    const ShaderSet& sh = m_shaders.GetActive();
    ID3D11SamplerState* samplers[2] = { m_linearClamp, m_pointClamp };
    m_ctx->CSSetConstantBuffers(0, 1, &m_cbuffer);
    m_ctx->CSSetSamplers(0, 2, samplers);

    // --- Pass 0: CS_WorldCoC ---
    {
        m_ctx->CSSetShader(sh.csWorldCoC, nullptr, 0);
        m_ctx->CSSetShaderResources(0, 1, &worldDepthSrv);
        m_ctx->CSSetUnorderedAccessViews(0, 1, &m_worldCocTex.uav, nullptr);
        m_ctx->Dispatch(DivUp(w, 8), DivUp(h, 8), 1);
        UnbindCsSlots(m_ctx);
    }

    // --- Pass 1: CS_WorldTileCoC ---
    {
        m_ctx->CSSetShader(sh.csWorldTileCoC, nullptr, 0);
        m_ctx->CSSetShaderResources(0, 1, &m_worldCocTex.srv);
        m_ctx->CSSetUnorderedAccessViews(0, 1, &m_worldTileTex.uav, nullptr);
        m_ctx->Dispatch(params.tileWidth, params.tileHeight, 1);
        UnbindCsSlots(m_ctx);
    }

    // --- Pass 2: CS_WorldTileDilate ---
    {
        m_ctx->CSSetShader(sh.csWorldTileDilate, nullptr, 0);
        m_ctx->CSSetShaderResources(0, 1, &m_worldTileTex.srv);
        m_ctx->CSSetUnorderedAccessViews(0, 1, &m_worldTileDilTex.uav, nullptr);
        m_ctx->Dispatch(DivUp(params.tileWidth, 8), DivUp(params.tileHeight, 8), 1);
        UnbindCsSlots(m_ctx);
    }

    // --- Pass 3: CS_WorldPrefilter ---
    {
        ID3D11ShaderResourceView*  srvs[2] = { worldColorSrv, m_worldCocTex.srv };
        ID3D11UnorderedAccessView* uavs[3] = { m_worldHalfNearTex.uav, m_worldHalfFarTex.uav, m_worldHalfNearCocTex.uav };
        m_ctx->CSSetShader(sh.csWorldPrefilter, nullptr, 0);
        m_ctx->CSSetShaderResources(0, 2, srvs);
        m_ctx->CSSetUnorderedAccessViews(0, 3, uavs, nullptr);
        m_ctx->Dispatch(DivUp(params.halfWidth, 8), DivUp(params.halfHeight, 8), 1);
        UnbindCsSlots(m_ctx);
    }

    // --- Pass 4: CS_WorldBokeh ---
    {
        ID3D11ShaderResourceView* srvs[4] = {
            m_worldHalfNearTex.srv, m_worldHalfFarTex.srv, m_worldHalfNearCocTex.srv, m_worldTileDilTex.srv
        };
        ID3D11UnorderedAccessView* uavs[2] = { m_worldBokehNearTex.uav, m_worldBokehFarTex.uav };
        m_ctx->CSSetShader(sh.csWorldBokeh, nullptr, 0);
        m_ctx->CSSetShaderResources(0, 4, srvs);
        m_ctx->CSSetUnorderedAccessViews(0, 2, uavs, nullptr);
        m_ctx->Dispatch(DivUp(params.halfWidth, 8), DivUp(params.halfHeight, 8), 1);
        UnbindCsSlots(m_ctx);
    }

    // --- Pass 5: CS_WorldFloodFill ---
    {
        ID3D11ShaderResourceView*  srvs[2] = { m_worldBokehNearTex.srv, m_worldBokehFarTex.srv };
        ID3D11UnorderedAccessView* uavs[2] = { m_worldFillNearTex.uav, m_worldFillFarTex.uav };
        m_ctx->CSSetShader(sh.csWorldFloodFill, nullptr, 0);
        m_ctx->CSSetShaderResources(0, 2, srvs);
        m_ctx->CSSetUnorderedAccessViews(0, 2, uavs, nullptr);
        m_ctx->Dispatch(DivUp(params.halfWidth, 8), DivUp(params.halfHeight, 8), 1);
        UnbindCsSlots(m_ctx);
    }

    // --- Pass 6: CS_WorldComposite ---
    {
        ID3D11ShaderResourceView* srvs[5] = {
            worldColorSrv, m_worldCocTex.srv, m_worldFillNearTex.srv, m_worldFillFarTex.srv, m_worldTileDilTex.srv
        };
        m_ctx->CSSetShader(sh.csWorldComposite, nullptr, 0);
        m_ctx->CSSetShaderResources(0, 5, srvs);
        m_ctx->CSSetUnorderedAccessViews(0, 1, &m_worldFinalOutTex.uav, nullptr);
        m_ctx->Dispatch(DivUp(w, 8), DivUp(h, 8), 1);
        UnbindCsSlots(m_ctx);
    }

    m_ctx->CopyResource(worldOutTex, m_worldFinalOutTex.tex);

    {
        SrwGuard lock(m_mutex);
        m_worldPassCount++;
    }
    return 0;
}

void MWDoFEngine::ReleaseAllResources() {
    ClearSrvCache();
    m_vmDepthCopy.Release();
    m_worldDepthCopy.Release();

    m_vmCocTex.Release();
    m_vmTileTex.Release();
    m_vmTileDilTex.Release();
    m_vmHalfColorTex.Release();
    m_vmHalfCocTex.Release();
    m_vmBokehTex.Release();
    m_vmFillTex.Release();
    m_vmFinalOutTex.Release();

    SafeRelease(m_statsUav);
    SafeRelease(m_statsGpuBuf);
    SafeRelease(m_statsStaging[0]);
    SafeRelease(m_statsStaging[1]);
    m_statsHasPending[0] = m_statsHasPending[1] = false;

    m_worldCocTex.Release();
    m_worldTileTex.Release();
    m_worldTileDilTex.Release();
    m_worldHalfNearTex.Release();
    m_worldHalfFarTex.Release();
    m_worldHalfNearCocTex.Release();
    m_worldBokehNearTex.Release();
    m_worldBokehFarTex.Release();
    m_worldFillNearTex.Release();
    m_worldFillFarTex.Release();
    m_worldFinalOutTex.Release();

    SafeRelease(m_cbuffer);
    SafeRelease(m_linearClamp);
    SafeRelease(m_pointClamp);

    m_shaders.Shutdown();

    SafeRelease(m_ctx);
    SafeRelease(m_device);
}

void MWDoFEngine::ShutdownOnRenderThread() {
    ReleaseAllResources();
}

void MWDoFEngine::Shutdown() {
    ReleaseAllResources();
}
