#include "mwdof_engine.h"

namespace {

void MWDOF_STDCALL OnUnityRenderEvent(int eventId, void* data) {
    MWDoFEngine::Instance().Execute(eventId, static_cast<const MWDoFDispatchDesc*>(data), false);
}

} // namespace

extern "C" {

MWDOF_API MWDoFRenderEventFunc MWDOF_STDCALL MWDoF_GetRenderEventFunc(void) {
    return &OnUnityRenderEvent;
}

MWDOF_API void MWDOF_STDCALL MWDoF_SetShaderDirectory(const char* utf8Dir) {
    MWDoFEngine::Instance().SetShaderDirectory(utf8Dir);
}

MWDOF_API void MWDOF_STDCALL MWDoF_RequestShaderReload(void) {
    MWDoFEngine::Instance().RequestShaderReload();
}

MWDOF_API void MWDOF_STDCALL MWDoF_GetVmDepthMetrics(MWDoFVmDepthMetrics* outMetrics) {
    MWDoFEngine::Instance().GetVmDepthMetrics(outMetrics);
}

MWDOF_API void MWDOF_STDCALL MWDoF_GetStatus(MWDoFStatus* outStatus) {
    MWDoFEngine::Instance().GetStatus(outStatus);
}

MWDOF_API void MWDOF_STDCALL MWDoF_Shutdown(void) {
    MWDoFEngine::Instance().Shutdown();
}

MWDOF_API int MWDOF_STDCALL MWDoF_ExecuteDirect(int eventId, const MWDoFDispatchDesc* desc) {
    return MWDoFEngine::Instance().Execute(eventId, desc, true);
}

} // extern "C"
