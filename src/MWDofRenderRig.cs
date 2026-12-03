using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Rendering;

namespace MWDoF
{
    public struct RenderRigFrameParams
    {
        public bool WorldActive;
        public bool ViewModelActive;

        public MWDoFParamsCPU WorldParams;
        public MWDoFParamsCPU VmParams;

        public List<Material> OpaqueOpticMaterials;
    }

    /// <summary>
    /// Attached to the active World camera (fpCamera / mounted turret camera) only when World DoF
    /// or fallback world snapshot capture is needed.
    /// </summary>
    internal sealed class WorldCameraBridge : MonoBehaviour
    {
        private MWDofRenderRig _owner;

        internal void Bind(MWDofRenderRig owner)
        {
            _owner = owner;
        }

        private void OnRenderImage(RenderTexture source, RenderTexture destination)
        {
            if (_owner == null)
            {
                Graphics.Blit(source, destination);
                return;
            }
            _owner.HandleWorldRenderImage(source, destination);
        }
    }

    /// <summary>
    /// Attached to fpViewModelCamera.
    /// Uses a Zero-Hijack Native Backbuffer Pipeline (BeforeForwardOpaque + AfterForwardOpaque):
    /// never overrides SetTargetBuffers, clearFlags, allowHDR, allowMSAA, or post-render Blits.
    /// Every shader with renderQueue > 2500 (Stencil HUD/Portal + HUD/Additive, Simon Mercuzot/Scope & RedDot,
    /// GrabPass optics, promoted opaque-queue PiP lenses/reticles at RQ=2550) renders 100% natively!
    /// </summary>
    internal sealed class ViewModelCameraBridge : MonoBehaviour
    {
        private MWDofRenderRig _owner;
        private Camera _cam;

        internal void Bind(MWDofRenderRig owner, Camera cam)
        {
            _owner = owner;
            _cam = cam;
        }

        private void OnPreCull()
        {
            _owner?.HandleViewModelPreCull(_cam);
        }

        private void OnPostRender()
        {
            _owner?.HandleViewModelPostRender(_cam);
        }

        private void OnDisable()
        {
            _owner?.OnViewModelBridgeDisabled(_cam);
        }
    }

    public sealed class MWDofRenderRig : IDisposable
    {
        private readonly ManualLogSource _log;

        private IntPtr _worldDescPtr = IntPtr.Zero;
        private IntPtr _vmDescPtr = IntPtr.Zero;

        private CommandBuffer _cbWorldExec;
        private CommandBuffer _cbVmBeforeOpaque;
        private CommandBuffer _cbVmAfterOpaque;

        private Camera _boundWorldCam;
        private WorldCameraBridge _worldBridge;

        private Camera _boundVmCam;
        private ViewModelCameraBridge _vmBridge;
        private bool _vmCbAttached;

        // Tiny valid GPU texture used strictly to resolve ID3D11Device* on Frame 1 in Zero-Hijack live mode
        private Texture2D _deviceProbeTex;
        private IntPtr _deviceProbePtr = IntPtr.Zero;

        // Managed RenderTextures owned by the rig (World DoF + optional fallback + Ctrl+F11 debug dumps)
        private RenderTexture _worldOutRT;
        private RenderTexture _worldSnapshotRT;
        private RenderTexture _debugWorldDumpRT;
        private RenderTexture _debugVmBeforeRT;
        private RenderTexture _debugVmAfterRT;

        private bool _dumpRequested;
        private bool _dumpArmedThisFrame;
        private bool _loggedCamDiagnostics;

        // Per-frame runtime state passed from Controller -> Camera callbacks
        private RenderRigFrameParams _frameParams;
        private bool _needWorldSnapshotFallback;
        private bool _hasWorldSnapshotThisFrame;
        private int _worldSnapshotFrame = -1;

        // Safe material renderQueue promotion (<= 2500 -> 2550) with guaranteed restoration
        private readonly Dictionary<Material, int> _promotedMaterials = new Dictionary<Material, int>(16);
        private readonly List<Material> _tempRestoreKeys = new List<Material>(16);
        private readonly HashSet<Material> _desiredPromotedSet = new HashSet<Material>();

        private bool _loggedReady;
        private bool _loggedNativeError;

        public bool IsReady => NativeBridge.IsLoaded;
        public string BoundWorldCameraName => _boundWorldCam != null ? _boundWorldCam.name : "None";
        public bool WorldPassActive => _frameParams.WorldActive && _boundWorldCam != null;
        public bool ViewModelPassActive => _frameParams.ViewModelActive && _boundVmCam != null;
        public int PromotedOpticCount => _promotedMaterials.Count;

        public int ActiveWidth
        {
            get
            {
                if (_boundVmCam != null && _boundVmCam.pixelWidth > 0) return _boundVmCam.pixelWidth;
                if (_boundWorldCam != null && _boundWorldCam.pixelWidth > 0) return _boundWorldCam.pixelWidth;
                if (_worldSnapshotRT != null) return _worldSnapshotRT.width;
                return Screen.width;
            }
        }

        public int ActiveHeight
        {
            get
            {
                if (_boundVmCam != null && _boundVmCam.pixelHeight > 0) return _boundVmCam.pixelHeight;
                if (_boundWorldCam != null && _boundWorldCam.pixelHeight > 0) return _boundWorldCam.pixelHeight;
                if (_worldSnapshotRT != null) return _worldSnapshotRT.height;
                return Screen.height;
            }
        }

        public MWDofRenderRig(ManualLogSource log)
        {
            _log = log;
            _worldDescPtr = Marshal.AllocHGlobal(Marshal.SizeOf<MWDoFDispatchDesc>());
            _vmDescPtr = Marshal.AllocHGlobal(Marshal.SizeOf<MWDoFDispatchDesc>());
            _cbWorldExec = new CommandBuffer { name = "MWDoF_WorldExec" };
            _cbVmBeforeOpaque = new CommandBuffer { name = "MWDoF_ViewModelCaptureWorld" };
            _cbVmAfterOpaque = new CommandBuffer { name = "MWDoF_ViewModelAfterOpaque" };
        }

        public int GetOriginalRenderQueue(Material mat)
        {
            if (mat == null) return -1;
            return _promotedMaterials.TryGetValue(mat, out int origRq) ? origRq : mat.renderQueue;
        }

        public bool EnsureInitialized()
        {
            if (!NativeBridge.EnsureLoaded(out string pluginDir))
            {
                if (!_loggedNativeError)
                {
                    _loggedNativeError = true;
                    _log.LogError($"[MWDoF] {NativeBridge.LoadError}");
                }
                return false;
            }

            if (_deviceProbeTex == null)
            {
                _deviceProbeTex = new Texture2D(4, 4, TextureFormat.RGBA32, false, false)
                {
                    hideFlags = HideFlags.HideAndDontSave
                };
                _deviceProbeTex.Apply(false, true);
                _deviceProbePtr = _deviceProbeTex.GetNativeTexturePtr();
            }

            if (!_loggedReady)
            {
                _loggedReady = true;
                _log.LogInfo($"[MWDoF] Native D3D11 Compute Bridge ready (Zero-Hijack mode, dir: {pluginDir}).");
            }
            return true;
        }

        public void PrepareFrame(Camera worldCam, Camera vmCam, in RenderRigFrameParams frameParams)
        {
            if (!EnsureInitialized())
            {
                DisableEffects();
                return;
            }

            _frameParams = frameParams;

            bool needVmHook = vmCam != null && vmCam.enabled && vmCam.gameObject.activeInHierarchy && frameParams.ViewModelActive;
            _needWorldSnapshotFallback = needVmHook &&
                vmCam.clearFlags != CameraClearFlags.Depth &&
                vmCam.clearFlags != CameraClearFlags.Nothing;

            bool needWorldHook = worldCam != null && worldCam.enabled && (frameParams.WorldActive || _needWorldSnapshotFallback);
            if (needWorldHook)
            {
                if (worldCam != _boundWorldCam)
                {
                    BindWorldCamera(worldCam);
                }
                if (_worldBridge != null && !_worldBridge.enabled)
                {
                    _worldBridge.enabled = true;
                }
                if (frameParams.WorldActive && (_boundWorldCam.depthTextureMode & DepthTextureMode.Depth) == 0)
                {
                    _boundWorldCam.depthTextureMode |= DepthTextureMode.Depth;
                }
            }
            else if (_worldBridge != null && _worldBridge.enabled)
            {
                _worldBridge.enabled = false;
                _hasWorldSnapshotThisFrame = false;
            }

            if (needVmHook)
            {
                if (vmCam != _boundVmCam)
                {
                    BindViewModelCamera(vmCam);
                }
                if (_vmBridge != null && !_vmBridge.enabled)
                {
                    _vmBridge.enabled = true;
                }
                SyncPromotedOpticMaterials(frameParams.OpaqueOpticMaterials);
            }
            else
            {
                if (_vmBridge != null && _vmBridge.enabled)
                {
                    _vmBridge.enabled = false;
                }
                DetachVmCommandBuffers();
                RestoreAllPromotedMaterials();
            }
        }

        public void RequestDebugDump()
        {
            _dumpRequested = true;
            _loggedCamDiagnostics = false;
        }

        public void DisableEffects()
        {
            _frameParams.WorldActive = false;
            _frameParams.ViewModelActive = false;
            _needWorldSnapshotFallback = false;
            _hasWorldSnapshotThisFrame = false;

            if (_worldBridge != null && _worldBridge.enabled)
            {
                _worldBridge.enabled = false;
            }
            if (_vmBridge != null && _vmBridge.enabled)
            {
                _vmBridge.enabled = false;
            }
            DetachVmCommandBuffers();
            RestoreAllPromotedMaterials();
        }

        internal void HandleWorldRenderImage(RenderTexture source, RenderTexture destination)
        {
            if (source == null || !IsReady || (!_frameParams.WorldActive && !_needWorldSnapshotFallback))
            {
                Graphics.Blit(source, destination);
                return;
            }

            RenderTexture worldFinal = source;

            if (_frameParams.WorldActive)
            {
                Texture depthTex = Shader.GetGlobalTexture("_CameraDepthTexture");
                if (depthTex != null)
                {
                    // Always use linear ARGBHalf (DXGI_FORMAT_R16G16B16A16_FLOAT) for UAV/HDR safety across all camera modes.
                    EnsureRenderTexture(ref _worldOutRT, source.width, source.height, 0, RenderTextureFormat.ARGBHalf, false);

                    MWDoFParamsCPU p = _frameParams.WorldParams;
                    p.Width = (uint)source.width;
                    p.Height = (uint)source.height;
                    p.NearClip = _boundWorldCam != null ? _boundWorldCam.nearClipPlane : 0.1f;
                    p.FarClip = _boundWorldCam != null ? _boundWorldCam.farClipPlane : 1000f;
                    p.IsReversedZ = SystemInfo.usesReversedZBuffer ? 1f : 0f;
                    if (_frameParams.ViewModelActive && p.DebugMode == (uint)DebugVisualizerMode.ViewModelMaskDepth)
                    {
                        p.DebugMode = 0u;
                    }

                    var desc = new MWDoFDispatchDesc
                    {
                        WorldColorTex = source.GetNativeTexturePtr(),
                        WorldDepthTex = depthTex.GetNativeTexturePtr(),
                        WorldOutTex = _worldOutRT.GetNativeTexturePtr(),
                        DeviceProbeTex = _deviceProbePtr,
                        Params = p
                    };

                    if (desc.WorldColorTex != IntPtr.Zero && desc.WorldDepthTex != IntPtr.Zero && desc.WorldOutTex != IntPtr.Zero)
                    {
                        Marshal.StructureToPtr(desc, _worldDescPtr, false);
                        _cbWorldExec.Clear();
                        _cbWorldExec.IssuePluginEventAndData(NativeBridge.RenderEventFunc, (int)MWDoFEventId.WorldDof, _worldDescPtr);
                        Graphics.ExecuteCommandBuffer(_cbWorldExec);
                        worldFinal = _worldOutRT;
                    }
                }
            }

            if (_needWorldSnapshotFallback)
            {
                EnsureRenderTexture(ref _worldSnapshotRT, worldFinal.width, worldFinal.height, 0, RenderTextureFormat.ARGBHalf, false);
                if (worldFinal.format == RenderTextureFormat.ARGBHalf && worldFinal.antiAliasing == 1)
                {
                    Graphics.CopyTexture(worldFinal, _worldSnapshotRT);
                }
                else
                {
                    Graphics.Blit(worldFinal, _worldSnapshotRT);
                }
                _hasWorldSnapshotThisFrame = true;
                _worldSnapshotFrame = Time.frameCount;
            }
            else
            {
                _hasWorldSnapshotThisFrame = false;
            }

            Graphics.Blit(worldFinal, destination);
        }

        internal void HandleViewModelPreCull(Camera vmCam)
        {
            _dumpArmedThisFrame = false;
            if (vmCam == null || vmCam != _boundVmCam || !IsReady || !_frameParams.ViewModelActive)
            {
                DetachVmCommandBuffers();
                return;
            }

            int w = vmCam.pixelWidth > 0 ? vmCam.pixelWidth : Screen.width;
            int h = vmCam.pixelHeight > 0 ? vmCam.pixelHeight : Screen.height;
            if (w <= 0 || h <= 0)
            {
                DetachVmCommandBuffers();
                return;
            }

            IntPtr fallbackWorldPtr = IntPtr.Zero;
            if (_needWorldSnapshotFallback && _hasWorldSnapshotThisFrame &&
                _worldSnapshotRT != null && _worldSnapshotFrame == Time.frameCount)
            {
                fallbackWorldPtr = _worldSnapshotRT.GetNativeTexturePtr();
            }

            IntPtr dbgWorldPtr = IntPtr.Zero;
            IntPtr dbgBeforePtr = IntPtr.Zero;
            IntPtr dbgAfterPtr = IntPtr.Zero;
            if (_dumpRequested)
            {
                EnsureRenderTexture(ref _debugWorldDumpRT, w, h, 0, RenderTextureFormat.ARGBHalf, false);
                EnsureRenderTexture(ref _debugVmBeforeRT, w, h, 0, RenderTextureFormat.ARGBHalf, false);
                EnsureRenderTexture(ref _debugVmAfterRT, w, h, 0, RenderTextureFormat.ARGBHalf, false);
                dbgWorldPtr = _debugWorldDumpRT.GetNativeTexturePtr();
                dbgBeforePtr = _debugVmBeforeRT.GetNativeTexturePtr();
                dbgAfterPtr = _debugVmAfterRT.GetNativeTexturePtr();
                _dumpArmedThisFrame = true;
            }

            MWDoFParamsCPU p = _frameParams.VmParams;
            p.Width = (uint)w;
            p.Height = (uint)h;
            p.NearClip = vmCam.nearClipPlane;
            p.FarClip = vmCam.farClipPlane;
            p.IsReversedZ = SystemInfo.usesReversedZBuffer ? 1f : 0f;

            var desc = new MWDoFDispatchDesc
            {
                WorldColorTex = fallbackWorldPtr,
                VmColorTex = IntPtr.Zero,
                VmDepthTex = IntPtr.Zero,
                VmOutTex = IntPtr.Zero,
                DeviceProbeTex = _deviceProbePtr,
                DebugWorldOut = dbgWorldPtr,
                DebugVmBeforeOut = dbgBeforePtr,
                DebugVmAfterOut = dbgAfterPtr,
                Params = p
            };
            Marshal.StructureToPtr(desc, _vmDescPtr, false);

            // Zero-Hijack Native Pipeline:
            // 1) BeforeForwardOpaque: bind CameraTarget and snapshot live World RTV[0] -> m_vmWorldSnapTex.
            // 2) ForwardOpaque (RQ <= 2500): Unity renders opaque gun+arms natively onto live RTV+D24S8.
            // 3) AfterForwardOpaque: native D3D11 reads live RTV[0] + DSV (leaving 8-bit Stencil untouched!),
            //    computes 8 IW8 passes, and writes composite back into live RTV[0].
            // 4) ForwardTransparent (RQ > 2500): Unity renders promoted optics (2550) & all transparent
            //    reticles/portals/scopes (3000+) 100% natively!
            _cbVmBeforeOpaque.Clear();
            _cbVmBeforeOpaque.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            _cbVmBeforeOpaque.IssuePluginEventAndData(NativeBridge.RenderEventFunc, (int)MWDoFEventId.ViewModelCaptureWorld, _vmDescPtr);

            _cbVmAfterOpaque.Clear();
            _cbVmAfterOpaque.IssuePluginEventAndData(NativeBridge.RenderEventFunc, (int)MWDoFEventId.ViewModelDof, _vmDescPtr);

            if (!_loggedCamDiagnostics)
            {
                _loggedCamDiagnostics = true;
                LogCameraDiagnostics(vmCam);
            }

            AttachVmCommandBuffers(vmCam);
        }

        internal void HandleViewModelPostRender(Camera vmCam)
        {
            if (_dumpRequested && _dumpArmedThisFrame)
            {
                _dumpRequested = false;
                _dumpArmedThisFrame = false;
                SaveDebugDumpFrames(vmCam);
            }
        }

        internal void OnViewModelBridgeDisabled(Camera vmCam)
        {
            DetachVmCommandBuffers();
            RestoreAllPromotedMaterials();
        }

        private void SyncPromotedOpticMaterials(List<Material> desired)
        {
            _desiredPromotedSet.Clear();
            if (desired != null)
            {
                for (int i = 0; i < desired.Count; i++)
                {
                    Material mat = desired[i];
                    if (mat != null)
                    {
                        _desiredPromotedSet.Add(mat);
                    }
                }
            }

            if (_promotedMaterials.Count > 0)
            {
                _tempRestoreKeys.Clear();
                foreach (var kv in _promotedMaterials)
                {
                    Material mat = kv.Key;
                    if (mat == null || !_desiredPromotedSet.Contains(mat))
                    {
                        _tempRestoreKeys.Add(mat);
                    }
                }
                for (int i = 0; i < _tempRestoreKeys.Count; i++)
                {
                    Material mat = _tempRestoreKeys[i];
                    if (mat != null && _promotedMaterials.TryGetValue(mat, out int origRq))
                    {
                        mat.renderQueue = origRq;
                    }
                    _promotedMaterials.Remove(mat);
                }
                _tempRestoreKeys.Clear();
            }

            foreach (Material mat in _desiredPromotedSet)
            {
                if (!_promotedMaterials.ContainsKey(mat))
                {
                    _promotedMaterials[mat] = mat.renderQueue;
                }
                if (mat.renderQueue != OpticShaderClassifier.PromotedOpticRenderQueue)
                {
                    mat.renderQueue = OpticShaderClassifier.PromotedOpticRenderQueue;
                }
            }
            _desiredPromotedSet.Clear();
        }

        private void RestoreAllPromotedMaterials()
        {
            if (_promotedMaterials.Count == 0) return;
            foreach (var kv in _promotedMaterials)
            {
                if (kv.Key != null)
                {
                    kv.Key.renderQueue = kv.Value;
                }
            }
            _promotedMaterials.Clear();
        }

        private void LogCameraDiagnostics(Camera vmCam)
        {
            try
            {
                Camera wc = _boundWorldCam;
                MWDoFVmDepthMetrics gm = NativeBridge.GetVmDepthMetrics();
                MWDoFStatus st = NativeBridge.GetStatus();
                _log.LogInfo(
                    $"[MWDoF Diag] ColorSpace={QualitySettings.activeColorSpace} AA={QualitySettings.antiAliasing} RevZ={SystemInfo.usesReversedZBuffer} PromotedOptics={_promotedMaterials.Count}\n" +
                    $"  WorldCam={(wc != null ? wc.name : "null")} hooked={(_worldBridge != null && _worldBridge.enabled)} hdr={(wc != null && wc.allowHDR)} msaa={(wc != null && wc.allowMSAA)}\n" +
                    $"  VmCam={(vmCam != null ? vmCam.name : "null")} path={(vmCam != null ? vmCam.actualRenderingPath.ToString() : "?")} hdr={(vmCam != null && vmCam.allowHDR)} msaa={(vmCam != null && vmCam.allowMSAA)} clear={(vmCam != null ? vmCam.clearFlags.ToString() : "?")} depth={(vmCam != null ? vmCam.depth : -1)} near={(vmCam != null ? vmCam.nearClipPlane : 0)} far={(vmCam != null ? vmCam.farClipPlane : 0)}\n" +
                    $"  VmParams: focusZ={_frameParams.VmParams.VmFocusZ:F3} minZ={_frameParams.VmParams.VmMinZ:F3} maxZ={_frameParams.VmParams.VmMaxZ:F3} slope={_frameParams.VmParams.VmNearSlope:F1} maxCoc={_frameParams.VmParams.MaxNearCoC:F1} nearStr={_frameParams.VmParams.NearStrength:F2}\n" +
                    $"  GpuMetrics: valid={gm.ValidPixels} center={gm.CenterPixels} farRet={gm.FarReticlePixels} minZ={gm.MinZ:F3} p50={gm.P50Z:F3} p85={gm.P85Z:F3} maxZ={gm.MaxZ:F3} centerZ={gm.CenterSightZ:F3}\n" +
                    $"  NativeStatus: ready={st.ShadersReady} ext={st.UsedExternalShaders} live={st.VmUsedLiveCapture} rtvFmt={st.VmRtvFormat} dsvFmt={st.VmDsvFormat} samples={st.VmSampleCount} err={st.LastErrorCode} '{st.LastErrorMsg}' vmPasses={st.VmPassCount} worldPasses={st.WorldPassCount}");
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[MWDoF Diag] Log failed: {ex.Message}");
            }
        }

        private void SaveDebugDumpFrames(Camera vmCam)
        {
            try
            {
                string pluginDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? ".";
                string dumpDir = Path.Combine(pluginDir, "debug_dump");
                Directory.CreateDirectory(dumpDir);

                SaveRtAsRawBmp(_debugWorldDumpRT, Path.Combine(dumpDir, "1_worldSnapshot.bmp"));
                SaveRtAsRawBmp(_debugVmBeforeRT, Path.Combine(dumpDir, "2_vmColorBeforeDoF.bmp"));
                SaveRtAsRawBmp(_debugVmAfterRT, Path.Combine(dumpDir, "3_vmFinalAfterDoF.bmp"));

                LogCameraDiagnostics(vmCam != null ? vmCam : _boundVmCam);
                _log.LogInfo($"[MWDoF Diag] Saved 3 debug BMP frames -> {dumpDir}");
            }
            catch (Exception ex)
            {
                _log.LogError($"[MWDoF Diag] SaveDebugDumpFrames failed: {ex.Message}");
            }
        }

        private static void SaveRtAsRawBmp(RenderTexture rt, string filePath)
        {
            if (rt == null || !rt.IsCreated()) return;
            int w = rt.width;
            int h = rt.height;
            RenderTexture tmp = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            RenderTexture prev = RenderTexture.active;
            try
            {
                Graphics.Blit(rt, tmp);
                RenderTexture.active = tmp;
                Texture2D tex = new Texture2D(w, h, TextureFormat.RGB24, false);
                tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                tex.Apply();
                Color32[] pixels = tex.GetPixels32();
                UnityEngine.Object.Destroy(tex);

                // Write uncompressed 24-bit BMP (zero dependency on ImageConversionModule!)
                int rowStride = (w * 3 + 3) & ~3;
                int imgSize = rowStride * h;
                byte[] buf = new byte[54 + imgSize];
                buf[0] = (byte)'B'; buf[1] = (byte)'M';
                WriteInt32(buf, 2, buf.Length);
                WriteInt32(buf, 10, 54);
                WriteInt32(buf, 14, 40);
                WriteInt32(buf, 18, w);
                WriteInt32(buf, 22, h);
                buf[26] = 1; buf[28] = 24;
                WriteInt32(buf, 34, imgSize);

                for (int y = 0; y < h; y++)
                {
                    int dstRow = 54 + y * rowStride;
                    int srcRow = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        Color32 c = pixels[srcRow + x];
                        buf[dstRow + x * 3 + 0] = c.b;
                        buf[dstRow + x * 3 + 1] = c.g;
                        buf[dstRow + x * 3 + 2] = c.r;
                    }
                }
                File.WriteAllBytes(filePath, buf);
            }
            finally
            {
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(tmp);
            }
        }

        private static void WriteInt32(byte[] b, int offset, int v)
        {
            b[offset + 0] = (byte)(v & 0xFF);
            b[offset + 1] = (byte)((v >> 8) & 0xFF);
            b[offset + 2] = (byte)((v >> 16) & 0xFF);
            b[offset + 3] = (byte)((v >> 24) & 0xFF);
        }

        private void AttachVmCommandBuffers(Camera vmCam)
        {
            if (_vmCbAttached || vmCam == null || _cbVmBeforeOpaque == null || _cbVmAfterOpaque == null) return;
            vmCam.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, _cbVmBeforeOpaque);
            vmCam.AddCommandBuffer(CameraEvent.AfterForwardOpaque, _cbVmAfterOpaque);
            _vmCbAttached = true;
        }

        private void DetachVmCommandBuffers()
        {
            if (!_vmCbAttached) return;
            if (_boundVmCam != null)
            {
                if (_cbVmBeforeOpaque != null)
                {
                    _boundVmCam.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, _cbVmBeforeOpaque);
                }
                if (_cbVmAfterOpaque != null)
                {
                    _boundVmCam.RemoveCommandBuffer(CameraEvent.AfterForwardOpaque, _cbVmAfterOpaque);
                }
            }
            _vmCbAttached = false;
        }

        private void BindWorldCamera(Camera newCam)
        {
            UnbindWorldCamera();
            if (newCam == null) return;

            _boundWorldCam = newCam;
            _worldBridge = newCam.GetComponent<WorldCameraBridge>();
            if (_worldBridge == null)
            {
                _worldBridge = newCam.gameObject.AddComponent<WorldCameraBridge>();
                _worldBridge.hideFlags = HideFlags.HideAndDontSave;
            }
            _worldBridge.Bind(this);
            _worldBridge.enabled = true;
        }

        private void UnbindWorldCamera()
        {
            if (_worldBridge != null)
            {
                _worldBridge.Bind(null);
                UnityEngine.Object.Destroy(_worldBridge);
                _worldBridge = null;
            }
            _boundWorldCam = null;
        }

        private void BindViewModelCamera(Camera newVmCam)
        {
            UnbindViewModelCamera();
            if (newVmCam == null) return;

            _boundVmCam = newVmCam;
            _vmBridge = newVmCam.GetComponent<ViewModelCameraBridge>();
            if (_vmBridge == null)
            {
                _vmBridge = newVmCam.gameObject.AddComponent<ViewModelCameraBridge>();
                _vmBridge.hideFlags = HideFlags.HideAndDontSave;
            }
            _vmBridge.Bind(this, newVmCam);
            _vmBridge.enabled = true;
        }

        private void UnbindViewModelCamera()
        {
            DetachVmCommandBuffers();
            RestoreAllPromotedMaterials();
            if (_vmBridge != null)
            {
                _vmBridge.Bind(null, null);
                UnityEngine.Object.Destroy(_vmBridge);
                _vmBridge = null;
            }
            _boundVmCam = null;
        }

        private static void EnsureRenderTexture(ref RenderTexture rt, int w, int h, int depth, RenderTextureFormat format, bool srgb)
        {
            if (rt != null && rt.width == w && rt.height == h && rt.depth == depth && rt.format == format && rt.sRGB == srgb && rt.IsCreated())
            {
                return;
            }

            if (rt != null)
            {
                rt.Release();
                UnityEngine.Object.Destroy(rt);
                rt = null;
            }

            var desc = new RenderTextureDescriptor(w, h, format, depth)
            {
                msaaSamples = 1,
                useMipMap = false,
                autoGenerateMips = false,
                sRGB = srgb
            };
            rt = new RenderTexture(desc)
            {
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };
            rt.Create();
        }

        private static void ReleaseRT(ref RenderTexture rt)
        {
            if (rt != null)
            {
                rt.Release();
                UnityEngine.Object.Destroy(rt);
                rt = null;
            }
        }

        public void Dispose()
        {
            DisableEffects();
            UnbindWorldCamera();
            UnbindViewModelCamera();

            ReleaseRT(ref _worldOutRT);
            ReleaseRT(ref _worldSnapshotRT);
            ReleaseRT(ref _debugWorldDumpRT);
            ReleaseRT(ref _debugVmBeforeRT);
            ReleaseRT(ref _debugVmAfterRT);

            if (_deviceProbeTex != null)
            {
                UnityEngine.Object.Destroy(_deviceProbeTex);
                _deviceProbeTex = null;
                _deviceProbePtr = IntPtr.Zero;
            }

            if (_cbWorldExec != null)
            {
                _cbWorldExec.Dispose();
                _cbWorldExec = null;
            }
            if (_cbVmBeforeOpaque != null)
            {
                _cbVmBeforeOpaque.Dispose();
                _cbVmBeforeOpaque = null;
            }
            if (_cbVmAfterOpaque != null)
            {
                _cbVmAfterOpaque.Dispose();
                _cbVmAfterOpaque = null;
            }

            if (_worldDescPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_worldDescPtr);
                _worldDescPtr = IntPtr.Zero;
            }
            if (_vmDescPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_vmDescPtr);
                _vmDescPtr = IntPtr.Zero;
            }

            NativeBridge.Shutdown();
        }
    }
}
