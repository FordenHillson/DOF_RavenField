using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace MWDoF
{
    public enum MWDoFEventId
    {
        WorldDof = 1,
        ViewModelDof = 2,
        Shutdown = 3,
        ViewModelCaptureWorld = 4
    }

    // Exact 160-byte (10 x float4) layout matching native/include/mwdof_api.h & shaders/MWDoF_Common.hlsli
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct MWDoFParamsCPU
    {
        public uint Width;
        public uint Height;
        public uint HalfWidth;
        public uint HalfHeight;

        public uint TileWidth;
        public uint TileHeight;
        public uint QualityTier;
        public uint DebugMode;

        public float NearClip;
        public float FarClip;
        public float IsReversedZ;
        public float SplitPos;

        public float FocusDistance;
        public float CocScale;
        public float MaxNearCoC;
        public float MaxFarCoC;

        public float FocusDeadband;
        public float NearStrength;
        public float FarStrength;
        public float HighlightBoost;

        public float BladeCount;
        public float BladeCurvature;
        public float CatsEyeStrength;
        public float ChromaticFringing;

        public float VmMinZ;
        public float VmFocusZ;
        public float VmMaxZ;
        public float VmNearSlope;

        public float KarisWeight;
        public float BokehGain;
        public float Aspect;
        public float Flags;

        public float InvResX;
        public float InvResY;
        public float InvHalfResX;
        public float InvHalfResY;

        public float VmNearPower;
        public float VmFarCutoffZ;
        public float VmEdgeSoftness;
        public float FrameIndex;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct MWDoFDispatchDesc
    {
        public IntPtr WorldColorTex;
        public IntPtr WorldDepthTex;
        public IntPtr WorldOutTex;
        public IntPtr VmColorTex;
        public IntPtr VmDepthTex;
        public IntPtr VmOutTex;
        public IntPtr DeviceProbeTex;
        public IntPtr DebugWorldOut;
        public IntPtr DebugVmBeforeOut;
        public IntPtr DebugVmAfterOut;
        public MWDoFParamsCPU Params;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct MWDoFVmDepthMetrics
    {
        public uint ValidPixels;
        public uint CenterPixels;
        public uint FarReticlePixels;
        public uint FrameId;

        public float MinZ;
        public float P15Z;
        public float P50Z;
        public float P85Z;

        public float P95Z;
        public float MaxZ;
        public float CenterSightZ;
        public float Reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 4)]
    public struct MWDoFStatus
    {
        public uint Initialized;
        public uint ShadersReady;
        public uint ReloadCount;
        public uint UsedExternalShaders;

        public uint LastErrorCode;
        public uint WorldPassCount;
        public uint VmPassCount;
        public uint VmUsedLiveCapture;

        public uint VmRtvFormat;
        public uint VmDsvFormat;
        public uint VmSampleCount;
        public uint Reserved;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 512)]
        public string LastErrorMsg;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string GpuName;
    }

    public static class NativeBridge
    {
        private const string NativeDllName = "MWDoF.Native.dll";

        private static bool _loadAttempted;
        private static bool _isLoaded;
        private static string _loadError = string.Empty;
        private static IntPtr _nativeModule = IntPtr.Zero;
        private static IntPtr _renderEventFunc = IntPtr.Zero;

        public static bool IsLoaded => _isLoaded && _renderEventFunc != IntPtr.Zero;
        public static string LoadError => _loadError;
        public static IntPtr RenderEventFunc => _renderEventFunc;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryW(string lpFileName);

        [DllImport(NativeDllName, CallingConvention = CallingConvention.StdCall)]
        private static extern IntPtr MWDoF_GetRenderEventFunc();

        [DllImport(NativeDllName, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        private static extern void MWDoF_SetShaderDirectory([MarshalAs(UnmanagedType.LPStr)] string utf8Dir);

        [DllImport(NativeDllName, CallingConvention = CallingConvention.StdCall)]
        private static extern void MWDoF_RequestShaderReload();

        [DllImport(NativeDllName, CallingConvention = CallingConvention.StdCall)]
        private static extern void MWDoF_GetVmDepthMetrics(out MWDoFVmDepthMetrics outMetrics);

        [DllImport(NativeDllName, CallingConvention = CallingConvention.StdCall)]
        private static extern void MWDoF_GetStatus(out MWDoFStatus outStatus);

        [DllImport(NativeDllName, CallingConvention = CallingConvention.StdCall)]
        private static extern void MWDoF_Shutdown();

        public static bool EnsureLoaded(out string pluginDir)
        {
            pluginDir = string.Empty;
            try
            {
                string asmLoc = Assembly.GetExecutingAssembly().Location;
                pluginDir = !string.IsNullOrEmpty(asmLoc) ? Path.GetDirectoryName(asmLoc) : string.Empty;
            }
            catch
            {
                pluginDir = string.Empty;
            }

            if (_loadAttempted)
            {
                return IsLoaded;
            }

            _loadAttempted = true;
            try
            {
                if (!string.IsNullOrEmpty(pluginDir))
                {
                    string candidate = Path.Combine(pluginDir, NativeDllName);
                    if (File.Exists(candidate))
                    {
                        _nativeModule = LoadLibraryW(candidate);
                        if (_nativeModule == IntPtr.Zero)
                        {
                            int err = Marshal.GetLastWin32Error();
                            _loadError = $"LoadLibraryW failed for '{candidate}' (Win32 error {err}).";
                            return false;
                        }
                    }
                }

                _renderEventFunc = MWDoF_GetRenderEventFunc();
                if (_renderEventFunc == IntPtr.Zero)
                {
                    _loadError = "MWDoF_GetRenderEventFunc returned IntPtr.Zero.";
                    return false;
                }

                if (!string.IsNullOrEmpty(pluginDir))
                {
                    string shaderDir = Path.Combine(pluginDir, "shaders");
                    MWDoF_SetShaderDirectory(shaderDir);
                }

                _isLoaded = true;
                _loadError = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                _loadError = $"Failed to initialize {NativeDllName}: {ex.Message}";
                _isLoaded = false;
                return false;
            }
        }

        public static void RequestShaderReload()
        {
            if (!IsLoaded) return;
            try { MWDoF_RequestShaderReload(); } catch { }
        }

        public static MWDoFVmDepthMetrics GetVmDepthMetrics()
        {
            if (!IsLoaded) return default;
            try
            {
                MWDoF_GetVmDepthMetrics(out MWDoFVmDepthMetrics m);
                return m;
            }
            catch
            {
                return default;
            }
        }

        public static MWDoFStatus GetStatus()
        {
            if (!IsLoaded)
            {
                return new MWDoFStatus { LastErrorMsg = _loadError ?? string.Empty, GpuName = "Unavailable" };
            }
            try
            {
                MWDoF_GetStatus(out MWDoFStatus s);
                return s;
            }
            catch (Exception ex)
            {
                return new MWDoFStatus { LastErrorMsg = ex.Message, GpuName = "Error" };
            }
        }

        public static void Shutdown()
        {
            if (!_isLoaded) return;
            try { MWDoF_Shutdown(); } catch { }
        }
    }
}
