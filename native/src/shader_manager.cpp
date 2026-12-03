#include "mwdof_engine.h"
#include "../generated/embedded_shaders.h"
#include <fstream>
#include <sstream>
#include <cstring>

namespace {

bool ReadFileToString(const std::string& path, std::string& out) {
    std::ifstream ifs(path, std::ios::in | std::ios::binary);
    if (!ifs.is_open()) return false;
    std::ostringstream oss;
    oss << ifs.rdbuf();
    out = oss.str();
    return !out.empty();
}

class MemoryIncludeHandler final : public ID3DInclude {
public:
    explicit MemoryIncludeHandler(const std::string& commonSrc) : m_common(commonSrc) {}

    HRESULT __stdcall Open(D3D_INCLUDE_TYPE /*IncludeType*/,
                           LPCSTR pFileName,
                           LPCVOID /*pParentData*/,
                           LPCVOID* ppData,
                           UINT* pBytes) override {
        if (!pFileName || !ppData || !pBytes) return E_INVALIDARG;
        std::string name(pFileName);
        if (name.find("MWDoF_Common.hlsli") != std::string::npos) {
            *ppData = m_common.data();
            *pBytes = static_cast<UINT>(m_common.size());
            return S_OK;
        }
        return E_FAIL;
    }

    HRESULT __stdcall Close(LPCVOID /*pData*/) override {
        return S_OK;
    }

private:
    const std::string& m_common;
};

} // namespace

void ShaderSet::Release() {
    SafeRelease(csVmClearStats);
    SafeRelease(csVmDepthStats);
    SafeRelease(csVmCoCAndMask);
    SafeRelease(csVmTileCoC);
    SafeRelease(csVmTileDilate);
    SafeRelease(csVmPrefilter);
    SafeRelease(csVmBokeh);
    SafeRelease(csVmFloodFill);
    SafeRelease(csVmComposite);
    SafeRelease(csVmResolveDepthMs);
    SafeRelease(vsFullscreenTri);
    SafeRelease(psCopyFinal);

    SafeRelease(csWorldCoC);
    SafeRelease(csWorldTileCoC);
    SafeRelease(csWorldTileDilate);
    SafeRelease(csWorldPrefilter);
    SafeRelease(csWorldBokeh);
    SafeRelease(csWorldFloodFill);
    SafeRelease(csWorldComposite);

    valid = false;
    fromExternal = false;
}

void ShaderManager::SetExternalDirectory(const std::string& dir) {
    m_externalDir = dir;
}

bool ShaderManager::EnsureCompilerLoaded(std::string& outError) {
    if (m_pD3DCompile) return true;
    m_d3dCompilerMod = LoadLibraryA("d3dcompiler_47.dll");
    if (!m_d3dCompilerMod) {
        outError = "Failed to load d3dcompiler_47.dll from Windows system directory.";
        return false;
    }
    FARPROC proc = GetProcAddress(m_d3dCompilerMod, "D3DCompile");
    m_pD3DCompile = reinterpret_cast<pD3DCompile>(reinterpret_cast<void*>(proc));
    if (!m_pD3DCompile) {
        outError = "Failed to resolve D3DCompile export in d3dcompiler_47.dll.";
        return false;
    }
    return true;
}

bool ShaderManager::CompileShaderBlob(const char* sourceData,
                                      size_t sourceLen,
                                      const char* sourceName,
                                      const char* entryPoint,
                                      const char* targetProfile,
                                      const std::string& commonSource,
                                      ID3DBlob** outBlob,
                                      std::string& outError) {
    MemoryIncludeHandler includeHandler(commonSource);
    ID3DBlob* errBlob  = nullptr;

    UINT flags = D3DCOMPILE_OPTIMIZATION_LEVEL3 | D3DCOMPILE_ENABLE_STRICTNESS;
    HRESULT hr = m_pD3DCompile(
        sourceData,
        sourceLen,
        sourceName,
        nullptr,
        &includeHandler,
        entryPoint,
        targetProfile,
        flags,
        0,
        outBlob,
        &errBlob
    );

    if (FAILED(hr) || !*outBlob) {
        std::string errMsg = std::string("HLSL compile failed [") + sourceName + ":" + entryPoint + "]: ";
        if (errBlob && errBlob->GetBufferPointer()) {
            errMsg.append(static_cast<const char*>(errBlob->GetBufferPointer()), errBlob->GetBufferSize());
        } else {
            char hex[32];
            snprintf(hex, sizeof(hex), "HRESULT=0x%08X", static_cast<unsigned int>(hr));
            errMsg += hex;
        }
        outError = errMsg;
        SafeRelease(errBlob);
        SafeRelease(*outBlob);
        return false;
    }

    SafeRelease(errBlob);
    return true;
}

bool ShaderManager::CompileKernel(ID3D11Device* dev,
                                  const char* sourceData,
                                  size_t sourceLen,
                                  const char* sourceName,
                                  const char* entryPoint,
                                  const std::string& commonSource,
                                  ID3D11ComputeShader** outCs,
                                  std::string& outError) {
    ID3DBlob* bytecode = nullptr;
    if (!CompileShaderBlob(sourceData, sourceLen, sourceName, entryPoint, "cs_5_0", commonSource, &bytecode, outError)) {
        return false;
    }

    HRESULT hr = dev->CreateComputeShader(bytecode->GetBufferPointer(), bytecode->GetBufferSize(), nullptr, outCs);
    SafeRelease(bytecode);

    if (FAILED(hr) || !*outCs) {
        char hex[64];
        snprintf(hex, sizeof(hex), "CreateComputeShader failed [%s:%s] HR=0x%08X",
                 sourceName, entryPoint, static_cast<unsigned int>(hr));
        outError = hex;
        return false;
    }

    return true;
}

bool ShaderManager::CompileVertexShader(ID3D11Device* dev,
                                        const char* sourceData,
                                        size_t sourceLen,
                                        const char* sourceName,
                                        const char* entryPoint,
                                        const std::string& commonSource,
                                        ID3D11VertexShader** outVs,
                                        std::string& outError) {
    ID3DBlob* bytecode = nullptr;
    if (!CompileShaderBlob(sourceData, sourceLen, sourceName, entryPoint, "vs_5_0", commonSource, &bytecode, outError)) {
        return false;
    }

    HRESULT hr = dev->CreateVertexShader(bytecode->GetBufferPointer(), bytecode->GetBufferSize(), nullptr, outVs);
    SafeRelease(bytecode);

    if (FAILED(hr) || !*outVs) {
        char hex[64];
        snprintf(hex, sizeof(hex), "CreateVertexShader failed [%s:%s] HR=0x%08X",
                 sourceName, entryPoint, static_cast<unsigned int>(hr));
        outError = hex;
        return false;
    }

    return true;
}

bool ShaderManager::CompilePixelShader(ID3D11Device* dev,
                                       const char* sourceData,
                                       size_t sourceLen,
                                       const char* sourceName,
                                       const char* entryPoint,
                                       const std::string& commonSource,
                                       ID3D11PixelShader** outPs,
                                       std::string& outError) {
    ID3DBlob* bytecode = nullptr;
    if (!CompileShaderBlob(sourceData, sourceLen, sourceName, entryPoint, "ps_5_0", commonSource, &bytecode, outError)) {
        return false;
    }

    HRESULT hr = dev->CreatePixelShader(bytecode->GetBufferPointer(), bytecode->GetBufferSize(), nullptr, outPs);
    SafeRelease(bytecode);

    if (FAILED(hr) || !*outPs) {
        char hex[64];
        snprintf(hex, sizeof(hex), "CreatePixelShader failed [%s:%s] HR=0x%08X",
                 sourceName, entryPoint, static_cast<unsigned int>(hr));
        outError = hex;
        return false;
    }

    return true;
}

bool ShaderManager::CompileAndSwap(ID3D11Device* dev, std::string& outError) {
    if (!dev) {
        outError = "Null D3D11 device.";
        return false;
    }
    if (!EnsureCompilerLoaded(outError)) {
        return false;
    }

    std::string commonSrc(reinterpret_cast<const char*>(kEmbedded_Common), kEmbedded_Common_Len);
    std::string vmSrc(reinterpret_cast<const char*>(kEmbedded_ViewModel), kEmbedded_ViewModel_Len);
    std::string worldSrc(reinterpret_cast<const char*>(kEmbedded_World), kEmbedded_World_Len);
    bool usedExternal = false;

    if (!m_externalDir.empty()) {
        std::string sep = (m_externalDir.back() == '\\' || m_externalDir.back() == '/') ? "" : "\\";
        std::string extCommon, extVm, extWorld;
        if (ReadFileToString(m_externalDir + sep + "MWDoF_Common.hlsli", extCommon)) {
            commonSrc = extCommon;
            usedExternal = true;
        }
        if (ReadFileToString(m_externalDir + sep + "MWDoF_ViewModel.hlsl", extVm)) {
            vmSrc = extVm;
            usedExternal = true;
        }
        if (ReadFileToString(m_externalDir + sep + "MWDoF_World.hlsl", extWorld)) {
            worldSrc = extWorld;
            usedExternal = true;
        }
    }

    ShaderSet candidate;
    candidate.fromExternal = usedExternal;

    auto compileVm = [&](const char* ep, ID3D11ComputeShader** dst) -> bool {
        return CompileKernel(dev, vmSrc.data(), vmSrc.size(), "MWDoF_ViewModel.hlsl", ep, commonSrc, dst, outError);
    };
    auto compileWorld = [&](const char* ep, ID3D11ComputeShader** dst) -> bool {
        return CompileKernel(dev, worldSrc.data(), worldSrc.size(), "MWDoF_World.hlsl", ep, commonSrc, dst, outError);
    };

    bool ok =
        compileVm("CS_VmClearStats",  &candidate.csVmClearStats) &&
        compileVm("CS_VmDepthStats",  &candidate.csVmDepthStats) &&
        compileVm("CS_VmCoCAndMask",  &candidate.csVmCoCAndMask) &&
        compileVm("CS_VmTileCoC",     &candidate.csVmTileCoC)    &&
        compileVm("CS_VmTileDilate",  &candidate.csVmTileDilate) &&
        compileVm("CS_VmPrefilter",   &candidate.csVmPrefilter)  &&
        compileVm("CS_VmBokeh",       &candidate.csVmBokeh)      &&
        compileVm("CS_VmFloodFill",      &candidate.csVmFloodFill)      &&
        compileVm("CS_VmComposite",      &candidate.csVmComposite)      &&
        compileVm("CS_VmResolveDepthMS", &candidate.csVmResolveDepthMs) &&
        CompileVertexShader(dev, vmSrc.data(), vmSrc.size(), "MWDoF_ViewModel.hlsl", "VS_FullscreenTri", commonSrc, &candidate.vsFullscreenTri, outError) &&
        CompilePixelShader(dev, vmSrc.data(), vmSrc.size(), "MWDoF_ViewModel.hlsl", "PS_CopyFinal", commonSrc, &candidate.psCopyFinal, outError) &&
        compileWorld("CS_WorldCoC",       &candidate.csWorldCoC)       &&
        compileWorld("CS_WorldTileCoC",   &candidate.csWorldTileCoC)   &&
        compileWorld("CS_WorldTileDilate",&candidate.csWorldTileDilate)&&
        compileWorld("CS_WorldPrefilter", &candidate.csWorldPrefilter) &&
        compileWorld("CS_WorldBokeh",     &candidate.csWorldBokeh)     &&
        compileWorld("CS_WorldFloodFill", &candidate.csWorldFloodFill) &&
        compileWorld("CS_WorldComposite", &candidate.csWorldComposite);

    if (!ok) {
        candidate.Release();
        return false;
    }

    candidate.valid = true;
    m_active.Release();
    m_active = candidate;
    m_reloadCount++;
    outError.clear();
    return true;
}

void ShaderManager::Shutdown() {
    m_active.Release();
    if (m_d3dCompilerMod) {
        FreeLibrary(m_d3dCompilerMod);
        m_d3dCompilerMod = nullptr;
        m_pD3DCompile = nullptr;
    }
}
