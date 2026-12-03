#pragma once

#include <stdint.h>

#ifdef _WIN32
  #ifdef MWDOF_NATIVE_EXPORTS
    #define MWDOF_API __declspec(dllexport)
  #else
    #define MWDOF_API __declspec(dllimport)
  #endif
  #define MWDOF_STDCALL __stdcall
#else
  #define MWDOF_API
  #define MWDOF_STDCALL
#endif

#ifdef __cplusplus
extern "C" {
#endif

enum MWDoFEventId {
    MWDOF_EVENT_WORLD_DOF               = 1,
    MWDOF_EVENT_VIEWMODEL_DOF           = 2,
    MWDOF_EVENT_SHUTDOWN                = 3,
    MWDOF_EVENT_VIEWMODEL_CAPTURE_WORLD = 4
};

// Exact 160-byte (10 x float4) Constant Buffer matching shaders/MWDoF_Common.hlsli
typedef struct MWDoFParamsCPU {
    uint32_t width;
    uint32_t height;
    uint32_t halfWidth;
    uint32_t halfHeight;

    uint32_t tileWidth;
    uint32_t tileHeight;
    uint32_t qualityTier;       // 0=Low, 1=Medium, 2=High, 3=Ultra
    uint32_t debugMode;         // 0=Final, 1=Split, 2=CoC, 3=MaskDepth, 4=TileGrid

    float    nearClip;
    float    farClip;
    float    isReversedZ;
    float    splitPos;

    float    focusDistance;
    float    cocScale;
    float    maxNearCoC;
    float    maxFarCoC;

    float    focusDeadband;
    float    nearStrength;
    float    farStrength;
    float    highlightBoost;

    float    bladeCount;
    float    bladeCurvature;
    float    catsEyeStrength;
    float    chromaticFringing;

    float    vmMinZ;
    float    vmFocusZ;
    float    vmMaxZ;
    float    vmNearSlope;

    float    karisWeight;
    float    bokehGain;
    float    aspect;
    float    flags;

    float    invRes[4];         // xy = 1/fullRes, zw = 1/halfRes
    float    vmCurveParams[4];  // x=nearPower, y=farCutoffZ, z=edgeSoftness, w=frameIndex
} MWDoFParamsCPU;

// Dispatch descriptor passed via CommandBuffer.IssuePluginEventAndData
typedef struct MWDoFDispatchDesc {
    void* worldColorTex;    // ID3D11Texture2D*
    void* worldDepthTex;    // ID3D11Texture2D*
    void* worldOutTex;      // ID3D11Texture2D*
    void* vmColorTex;       // ID3D11Texture2D* (optional; null => Zero-Hijack live OMGetRenderTargets mode)
    void* vmDepthTex;       // ID3D11Texture2D* (optional; null => Zero-Hijack live OMGetRenderTargets mode)
    void* vmOutTex;         // ID3D11Texture2D* (optional; null => Zero-Hijack live OMGetRenderTargets mode)
    void* deviceProbeTex;   // ID3D11Texture2D* (valid Unity texture to acquire ID3D11Device* in live mode)
    void* debugWorldOut;    // Optional ID3D11Texture2D* for Ctrl+F11 dump
    void* debugVmBeforeOut; // Optional ID3D11Texture2D* for Ctrl+F11 dump
    void* debugVmAfterOut;  // Optional ID3D11Texture2D* for Ctrl+F11 dump
    MWDoFParamsCPU params;
} MWDoFDispatchDesc;

// GPU-measured linear depth percentiles for the ViewModel weapon pixels
typedef struct MWDoFVmDepthMetrics {
    uint32_t validPixels;
    uint32_t centerPixels;
    uint32_t farReticlePixels;
    uint32_t frameId;

    float    minZ;
    float    p15Z;
    float    p50Z;
    float    p85Z;

    float    p95Z;
    float    maxZ;
    float    centerSightZ;
    float    reserved;
} MWDoFVmDepthMetrics;

typedef struct MWDoFStatus {
    uint32_t initialized;
    uint32_t shadersReady;
    uint32_t reloadCount;
    uint32_t usedExternalShaders;

    uint32_t lastErrorCode;
    uint32_t worldPassCount;
    uint32_t vmPassCount;
    uint32_t vmUsedLiveCapture;

    uint32_t vmRtvFormat;
    uint32_t vmDsvFormat;
    uint32_t vmSampleCount;
    uint32_t reserved;

    char     lastErrorMsg[512];
    char     gpuName[128];
} MWDoFStatus;

typedef void (MWDOF_STDCALL *MWDoFRenderEventFunc)(int eventId, void* data);

MWDOF_API MWDoFRenderEventFunc MWDOF_STDCALL MWDoF_GetRenderEventFunc(void);
MWDOF_API void MWDOF_STDCALL MWDoF_SetShaderDirectory(const char* utf8Dir);
MWDOF_API void MWDOF_STDCALL MWDoF_RequestShaderReload(void);
MWDOF_API void MWDOF_STDCALL MWDoF_GetVmDepthMetrics(MWDoFVmDepthMetrics* outMetrics);
MWDOF_API void MWDOF_STDCALL MWDoF_GetStatus(MWDoFStatus* outStatus);
MWDOF_API void MWDOF_STDCALL MWDoF_Shutdown(void);
MWDOF_API int  MWDOF_STDCALL MWDoF_ExecuteDirect(int eventId, const MWDoFDispatchDesc* desc);

#ifdef __cplusplus
}
#endif
