#pragma once

#include "../include/mwdof_api.h"
#include <d3d11.h>
#include <d3dcompiler.h>
#include <string>
#include <unordered_map>
#include <atomic>

class SrwMutex {
public:
    SrwMutex() { InitializeSRWLock(&m_lock); }
    void Lock()   { AcquireSRWLockExclusive(&m_lock); }
    void Unlock() { ReleaseSRWLockExclusive(&m_lock); }
private:
    SRWLOCK m_lock;
};

class SrwGuard {
public:
    explicit SrwGuard(SrwMutex& m) : m_mutex(m) { m_mutex.Lock(); }
    ~SrwGuard() { m_mutex.Unlock(); }
private:
    SrwMutex& m_mutex;
};

static_assert(sizeof(MWDoFParamsCPU) == 160, "MWDoFParamsCPU must match HLSL cbuffer size (160 bytes = 10 float4)");

template <typename T>
inline void SafeRelease(T*& ptr) {
    if (ptr) {
        ptr->Release();
        ptr = nullptr;
    }
}

struct GpuTexture2D {
    ID3D11Texture2D*           tex = nullptr;
    ID3D11ShaderResourceView*  srv = nullptr;
    ID3D11UnorderedAccessView* uav = nullptr;
    uint32_t                   width = 0;
    uint32_t                   height = 0;
    uint32_t                   sampleCount = 1;
    DXGI_FORMAT                format = DXGI_FORMAT_UNKNOWN;
    DXGI_FORMAT                srvFormat = DXGI_FORMAT_UNKNOWN;
    DXGI_FORMAT                uavFormat = DXGI_FORMAT_UNKNOWN;

    void Release() {
        SafeRelease(uav);
        SafeRelease(srv);
        SafeRelease(tex);
        width = height = 0;
        sampleCount = 1;
        format = DXGI_FORMAT_UNKNOWN;
        srvFormat = DXGI_FORMAT_UNKNOWN;
        uavFormat = DXGI_FORMAT_UNKNOWN;
    }

    bool Ensure(ID3D11Device* dev, uint32_t w, uint32_t h, DXGI_FORMAT fmt);
    bool EnsureTyped(ID3D11Device* dev,
                     uint32_t w,
                     uint32_t h,
                     uint32_t samples,
                     DXGI_FORMAT texFmt,
                     DXGI_FORMAT srvFmt,
                     DXGI_FORMAT uavFmt,
                     UINT extraBindFlags = 0);
};

struct ShaderSet {
    // ViewModel pipeline kernels
    ID3D11ComputeShader* csVmClearStats     = nullptr;
    ID3D11ComputeShader* csVmDepthStats     = nullptr;
    ID3D11ComputeShader* csVmCoCAndMask     = nullptr;
    ID3D11ComputeShader* csVmTileCoC        = nullptr;
    ID3D11ComputeShader* csVmTileDilate     = nullptr;
    ID3D11ComputeShader* csVmPrefilter      = nullptr;
    ID3D11ComputeShader* csVmBokeh          = nullptr;
    ID3D11ComputeShader* csVmFloodFill      = nullptr;
    ID3D11ComputeShader* csVmComposite      = nullptr;
    ID3D11ComputeShader* csVmResolveDepthMs = nullptr;

    // Fullscreen triangle copy shaders (MSAA / sRGB / BGRA / non-UAV RTV writeback)
    ID3D11VertexShader*  vsFullscreenTri    = nullptr;
    ID3D11PixelShader*   psCopyFinal        = nullptr;

    // World pipeline kernels
    ID3D11ComputeShader* csWorldCoC       = nullptr;
    ID3D11ComputeShader* csWorldTileCoC   = nullptr;
    ID3D11ComputeShader* csWorldTileDilate= nullptr;
    ID3D11ComputeShader* csWorldPrefilter = nullptr;
    ID3D11ComputeShader* csWorldBokeh     = nullptr;
    ID3D11ComputeShader* csWorldFloodFill = nullptr;
    ID3D11ComputeShader* csWorldComposite = nullptr;

    bool valid = false;
    bool fromExternal = false;

    void Release();
};

class ShaderManager {
public:
    ShaderManager() = default;
    ~ShaderManager() { Shutdown(); }

    void SetExternalDirectory(const std::string& dir);
    bool CompileAndSwap(ID3D11Device* dev, std::string& outError);
    const ShaderSet& GetActive() const { return m_active; }
    bool IsReady() const { return m_active.valid; }
    uint32_t GetReloadCount() const { return m_reloadCount; }
    void Shutdown();

private:
    bool EnsureCompilerLoaded(std::string& outError);
    bool CompileShaderBlob(const char* sourceData,
                           size_t sourceLen,
                           const char* sourceName,
                           const char* entryPoint,
                           const char* targetProfile,
                           const std::string& commonSource,
                           ID3DBlob** outBlob,
                           std::string& outError);
    bool CompileKernel(ID3D11Device* dev,
                       const char* sourceData,
                       size_t sourceLen,
                       const char* sourceName,
                       const char* entryPoint,
                       const std::string& commonSource,
                       ID3D11ComputeShader** outCs,
                       std::string& outError);
    bool CompileVertexShader(ID3D11Device* dev,
                             const char* sourceData,
                             size_t sourceLen,
                             const char* sourceName,
                             const char* entryPoint,
                             const std::string& commonSource,
                             ID3D11VertexShader** outVs,
                             std::string& outError);
    bool CompilePixelShader(ID3D11Device* dev,
                            const char* sourceData,
                            size_t sourceLen,
                            const char* sourceName,
                            const char* entryPoint,
                            const std::string& commonSource,
                            ID3D11PixelShader** outPs,
                            std::string& outError);

    HMODULE     m_d3dCompilerMod = nullptr;
    pD3DCompile m_pD3DCompile = nullptr;
    std::string m_externalDir;
    ShaderSet   m_active;
    uint32_t    m_reloadCount = 0;
};

struct CachedSrv {
    ID3D11ShaderResourceView* srv = nullptr;
    DXGI_FORMAT               texFormat = DXGI_FORMAT_UNKNOWN;
    uint32_t                  width = 0;
    uint32_t                  height = 0;
};

class MWDoFEngine {
public:
    static MWDoFEngine& Instance();

    void SetShaderDirectory(const char* utf8Dir);
    void RequestShaderReload();
    void GetVmDepthMetrics(MWDoFVmDepthMetrics* outMetrics);
    void GetStatus(MWDoFStatus* outStatus);

    int Execute(int eventId, const MWDoFDispatchDesc* desc, bool syncReadback);
    void ShutdownOnRenderThread();
    void Shutdown();

private:
    MWDoFEngine() = default;
    ~MWDoFEngine() { Shutdown(); }

    bool EnsureDeviceFromTexture(ID3D11Texture2D* tex);
    bool EnsureCommonResources();
    bool EnsureWorldResources(uint32_t w, uint32_t h, DXGI_FORMAT outFmt);
    bool EnsureViewModelResources(uint32_t w, uint32_t h, DXGI_FORMAT outTexFmt, DXGI_FORMAT outSrvFmt, DXGI_FORMAT outUavFmt);
    ID3D11ShaderResourceView* GetOrCreateSrv(ID3D11Texture2D* tex, bool isDepth);
    ID3D11ShaderResourceView* GetOrCreateDepthSrvWithCopy(ID3D11Texture2D* depthTex, GpuTexture2D& copySlot);
    void ClearSrvCache();
    void UpdateConstantBuffer(const MWDoFParamsCPU& params);
    void DecodeHistogramAndStore(const uint32_t* data, float farCutoff);
    bool BlitTextureToRtv(ID3D11ShaderResourceView* srcSrv, ID3D11RenderTargetView* dstRtv, uint32_t w, uint32_t h);
    bool BlitTextureToDebugTex(ID3D11ShaderResourceView* srcSrv, ID3D11Texture2D* dstTex);

    int ExecuteWorldPass(const MWDoFDispatchDesc& desc);
    int ExecuteViewModelCaptureWorld(ID3D11RenderTargetView* savedRtv0);
    int ExecuteViewModelPass(const MWDoFDispatchDesc& desc,
                             bool syncReadback,
                             ID3D11RenderTargetView* savedRtv0,
                             ID3D11DepthStencilView* savedDsv);

    void SetError(uint32_t code, const std::string& msg);
    void ReleaseAllResources();

    SrwMutex m_mutex;

    ID3D11Device*        m_device = nullptr;
    ID3D11DeviceContext* m_ctx = nullptr;
    ShaderManager        m_shaders;

    std::string          m_shaderDir;
    std::atomic<bool>    m_reloadRequested{false};

    // Common D3D11 objects
    ID3D11Buffer*            m_cbuffer = nullptr;
    ID3D11SamplerState*      m_linearClamp = nullptr;
    ID3D11SamplerState*      m_pointClamp = nullptr;
    ID3D11DepthStencilState* m_noDepthStencilState = nullptr;
    ID3D11BlendState*        m_opaqueBlendState = nullptr;
    ID3D11RasterizerState*   m_noCullRasterState = nullptr;

    // External texture SRV cache (keyed by ID3D11Texture2D* address; invalidated on format/dim change or shutdown)
    std::unordered_map<ID3D11Texture2D*, CachedSrv> m_srvCache;

    // Depth SRV copy fallbacks for D3D11_BIND_DEPTH_STENCIL-only textures (e.g. Unity D24S8 RenderTexture depthBuffer)
    GpuTexture2D m_vmDepthCopy;
    GpuTexture2D m_worldDepthCopy;

    // Zero-Hijack live RTV/DSV capture textures
    GpuTexture2D m_vmWorldSnapTex;
    GpuTexture2D m_vmColorCopy;
    GpuTexture2D m_vmDepthMsCopy;
    GpuTexture2D m_vmDepthResolved;
    bool         m_vmWorldSnapValid = false;
    uint32_t     m_vmWorldSnapW = 0;
    uint32_t     m_vmWorldSnapH = 0;
    DXGI_FORMAT  m_vmWorldSnapSrcFmt = DXGI_FORMAT_UNKNOWN;

    // ViewModel intermediate textures
    GpuTexture2D m_vmCocTex;          // Full-res RG16F
    GpuTexture2D m_vmTileTex;         // Tile RG16F
    GpuTexture2D m_vmTileDilTex;      // Tile RG16F
    GpuTexture2D m_vmHalfColorTex;    // Half-res RGBA16F
    GpuTexture2D m_vmHalfCocTex;      // Half-res R16F
    GpuTexture2D m_vmBokehTex;        // Half-res RGBA16F
    GpuTexture2D m_vmFillTex;         // Half-res RGBA16F
    GpuTexture2D m_vmFinalOutTex;     // Full-res matching outTex UAV format

    // ViewModel GPU depth histogram buffers (double-buffered staging for zero-stall readback)
    ID3D11Buffer*              m_statsGpuBuf = nullptr;
    ID3D11UnorderedAccessView* m_statsUav = nullptr;
    ID3D11Buffer*              m_statsStaging[2] = { nullptr, nullptr };
    uint32_t                   m_statsFrame = 0;
    bool                       m_statsHasPending[2] = { false, false };

    // World intermediate textures
    GpuTexture2D m_worldCocTex;         // Full-res R16F
    GpuTexture2D m_worldTileTex;        // Tile RGBA16F
    GpuTexture2D m_worldTileDilTex;     // Tile RGBA16F
    GpuTexture2D m_worldHalfNearTex;    // Half-res RGBA16F
    GpuTexture2D m_worldHalfFarTex;     // Half-res RGBA16F
    GpuTexture2D m_worldHalfNearCocTex; // Half-res R16F
    GpuTexture2D m_worldBokehNearTex;   // Half-res RGBA16F
    GpuTexture2D m_worldBokehFarTex;    // Half-res RGBA16F
    GpuTexture2D m_worldFillNearTex;    // Half-res RGBA16F
    GpuTexture2D m_worldFillFarTex;     // Half-res RGBA16F
    GpuTexture2D m_worldFinalOutTex;    // Full-res matching outTex UAV format

    // Telemetry & latest metrics
    MWDoFVmDepthMetrics m_metrics = {};
    uint32_t            m_lastErrorCode = 0;
    std::string         m_lastErrorMsg;
    std::string         m_gpuName;
    uint32_t            m_worldPassCount = 0;
    uint32_t            m_vmPassCount = 0;
    uint32_t            m_vmUsedLiveCapture = 0;
    uint32_t            m_vmRtvFormat = 0;
    uint32_t            m_vmDsvFormat = 0;
    uint32_t            m_vmSampleCount = 0;
};

DXGI_FORMAT ToSrvFormat(DXGI_FORMAT texFmt, bool isDepth);
DXGI_FORMAT ToUavFormat(DXGI_FORMAT texFmt);
