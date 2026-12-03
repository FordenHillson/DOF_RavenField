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

        public List<Renderer> OpaquePipLenses;
    }

    /// <summary>
    /// Attached to the active World camera (fpCamera / mounted turret camera).
    /// Runs IW8 World DoF when enabled and captures worldSnapshotRT for the isolated ViewModel pass.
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
    /// Isolates opaque weapon+arms into (vmColorRT, vmDepthRT) so IW8 ViewModel Near-Field Bokeh
    /// runs at AfterForwardOpaque (producing true semi-transparent foreground silhouette bleeding
    /// over worldSnapshotRT) while Unity's ForwardTransparent renders Red Dot/Holo reticles
    /// (HUD/Portal + HUD/Additive) and PiP Scope lenses (Simon Mercuzot/Scope) 100% razor sharp!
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
            _owner?.ForceRestoreViewModelCamera(_cam);
        }
    }

    public sealed class MWDofRenderRig : IDisposable
    {
        private readonly ManualLogSource _log;

        private IntPtr _worldDescPtr = IntPtr.Zero;
        private IntPtr _vmDescPtr = IntPtr.Zero;

        private CommandBuffer _cbWorldExec;
        private CommandBuffer _cbVmAfterOpaque;

        private Camera _boundWorldCam;
        private WorldCameraBridge _worldBridge;

        private Camera _boundVmCam;
        private ViewModelCameraBridge _vmBridge;
        private bool _vmCbAttached;

        // Managed RenderTextures owned by the rig
        private RenderTexture _worldOutRT;
        private RenderTexture _worldSnapshotRT;
        private RenderTexture _vmColorRT;      // Combined ARGBHalf + 24-bit Depth + 8-bit Stencil (D24_UNORM_S8_UINT)!
        private RenderTexture _vmOpaqueCopyRT; // Copy of ForwardOpaque color before DoF composite
        private RenderTexture _debugVmBeforeRT;

        private bool _dumpRequested;
        private bool _loggedCamDiagnostics;

        // Per-frame runtime state passed from Controller -> Camera callbacks
        private RenderRigFrameParams _frameParams;
        private bool _hasWorldSnapshotThisFrame;
        private int _worldSnapshotFrame = -1;
        private RenderTexture _lastWorldDest;
        private bool _vmRedirectedThisFrame;

        // Saved ViewModel camera properties restored in OnPostRender every frame
        private CameraClearFlags _savedVmClearFlags;
        private Color _savedVmBgColor;
        private bool _savedVmAllowMsaa;
        private bool _savedVmAllowHdr;
        private readonly List<Renderer> _hiddenPipLenses = new List<Renderer>(4);

        private bool _loggedReady;
        private bool _loggedNativeError;

        public bool IsReady => NativeBridge.IsLoaded;
        public string BoundWorldCameraName => _boundWorldCam != null ? _boundWorldCam.name : "None";
        public bool WorldPassActive => _frameParams.WorldActive && _boundWorldCam != null;
        public bool ViewModelPassActive => _frameParams.ViewModelActive && _boundVmCam != null;
        public int ActiveWidth => _worldSnapshotRT != null ? _worldSnapshotRT.width : Screen.width;
        public int ActiveHeight => _worldSnapshotRT != null ? _worldSnapshotRT.height : Screen.height;

        public MWDofRenderRig(ManualLogSource log)
        {
            _log = log;
            _worldDescPtr = Marshal.AllocHGlobal(Marshal.SizeOf<MWDoFDispatchDesc>());
            _vmDescPtr = Marshal.AllocHGlobal(Marshal.SizeOf<MWDoFDispatchDesc>());
            _cbWorldExec = new CommandBuffer { name = "MWDoF_WorldExec" };
            _cbVmAfterOpaque = new CommandBuffer { name = "MWDoF_ViewModelAfterOpaque" };
        }

        public bool EnsureInitialized()
        {
            if (NativeBridge.EnsureLoaded(out string pluginDir))
            {
                if (!_loggedReady)
                {
                    _loggedReady = true;
                    _log.LogInfo($"[MWDoF] Native D3D11 Compute Bridge ready (dir: {pluginDir}).");
                }
                return true;
            }

            if (!_loggedNativeError)
            {
                _loggedNativeError = true;
                _log.LogError($"[MWDoF] {NativeBridge.LoadError}");
            }
            return false;
        }

        public void PrepareFrame(Camera worldCam, Camera vmCam, in RenderRigFrameParams frameParams)
        {
            if (!EnsureInitialized())
            {
                DisableEffects();
                return;
            }

            _frameParams = frameParams;

            bool needWorldHook = worldCam != null && worldCam.enabled && (frameParams.WorldActive || frameParams.ViewModelActive);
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
            }

            bool needVmHook = vmCam != null && vmCam.enabled && vmCam.gameObject.activeInHierarchy && frameParams.ViewModelActive;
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
                // MUST disable allowHDR BEFORE Camera.Render() starts so Unity 2020.3 (Gamma)
                // renders ForwardOpaque DIRECTLY into _vmColorRT (ARGBHalf + D24S8 Stencil)
                // instead of allocating a separate internal temp HDR RT!
                if (_boundVmCam != null && _boundVmCam.allowHDR)
                {
                    _savedVmAllowHdr = true;
                    _boundVmCam.allowHDR = false;
                }
            }
            else
            {
                if (_vmBridge != null && _vmBridge.enabled)
                {
                    _vmBridge.enabled = false;
                }
                ForceRestoreViewModelCamera(_boundVmCam);
                if (_boundVmCam != null && _savedVmAllowHdr)
                {
                    _boundVmCam.allowHDR = true;
                }
                DetachVmCommandBuffer();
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
            _hasWorldSnapshotThisFrame = false;

            if (_worldBridge != null && _worldBridge.enabled)
            {
                _worldBridge.enabled = false;
            }
            if (_vmBridge != null && _vmBridge.enabled)
            {
                _vmBridge.enabled = false;
            }
            ForceRestoreViewModelCamera(_boundVmCam);
            DetachVmCommandBuffer();
        }

        internal void HandleWorldRenderImage(RenderTexture source, RenderTexture destination)
        {
            if (source == null || !IsReady || (!_frameParams.WorldActive && !_frameParams.ViewModelActive))
            {
                Graphics.Blit(source, destination);
                return;
            }

            _lastWorldDest = destination;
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
                    // When ViewModel pass is ALSO active this frame, let ViewModel composite apply DebugMode
                    // (except CoC heatmap / TileGrid if World is actively blurring) so split-screen doesn't double-apply!
                    if (_frameParams.ViewModelActive && p.DebugMode == (uint)DebugVisualizerMode.ViewModelMaskDepth)
                    {
                        p.DebugMode = 0u;
                    }

                    var desc = new MWDoFDispatchDesc
                    {
                        WorldColorTex = source.GetNativeTexturePtr(),
                        WorldDepthTex = depthTex.GetNativeTexturePtr(),
                        WorldOutTex = _worldOutRT.GetNativeTexturePtr(),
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

            if (_frameParams.ViewModelActive)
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
            _vmRedirectedThisFrame = false;
            if (vmCam == null || vmCam != _boundVmCam || !IsReady || !_frameParams.ViewModelActive)
            {
                DetachVmCommandBuffer();
                return;
            }

            if (!_hasWorldSnapshotThisFrame || _worldSnapshotRT == null || _worldSnapshotFrame != Time.frameCount)
            {
                DetachVmCommandBuffer();
                return;
            }

            int w = _worldSnapshotRT.width;
            int h = _worldSnapshotRT.height;
            if (w <= 0 || h <= 0)
            {
                DetachVmCommandBuffer();
                return;
            }

            // Combined ARGBHalf + 24-bit Depth + 8-bit STENCIL (D24_UNORM_S8_UINT):
            // Using SetTargetBuffers (keeping vmCam.targetTexture == null!) keeps fpViewModelCamera in Unity's
            // Screen Camera loop (right after fpCamera), while depth=24 on ARGBHalf gives full 8-bit Stencil
            // for HUD/Portal + HUD/Additive/Light Red Dots & Holo sights!
            EnsureRenderTexture(ref _vmColorRT, w, h, 24, RenderTextureFormat.ARGBHalf, false);
            EnsureRenderTexture(ref _vmOpaqueCopyRT, w, h, 0, RenderTextureFormat.ARGBHalf, false);

            IntPtr snapPtr = _worldSnapshotRT.GetNativeTexturePtr();
            IntPtr vmOpaquePtr = _vmOpaqueCopyRT.GetNativeTexturePtr();
            IntPtr vmOutPtr = _vmColorRT.GetNativeTexturePtr();
            IntPtr vmDepPtr = _vmColorRT.GetNativeDepthBufferPtr();
            if (snapPtr == IntPtr.Zero || vmOpaquePtr == IntPtr.Zero || vmOutPtr == IntPtr.Zero || vmDepPtr == IntPtr.Zero)
            {
                DetachVmCommandBuffer();
                return;
            }

            _savedVmClearFlags = vmCam.clearFlags;
            _savedVmBgColor = vmCam.backgroundColor;
            _savedVmAllowMsaa = vmCam.allowMSAA;

            vmCam.allowHDR = false;
            vmCam.allowMSAA = false;
            vmCam.clearFlags = CameraClearFlags.SolidColor;
            vmCam.backgroundColor = new Color(0f, 0f, 0f, 0f);
            vmCam.SetTargetBuffers(_vmColorRT.colorBuffer, _vmColorRT.depthBuffer);
            _vmRedirectedThisFrame = true;

            // Hide any rare Opaque PiP scope lens quads during ForwardOpaque so they aren't blurred;
            // we redraw them razor-sharp right after our AfterForwardOpaque ViewModel DoF composite!
            // (Standard Simon Mercuzot/Scope lenses are QUEUE=Transparent so they already render after AfterForwardOpaque.)
            _hiddenPipLenses.Clear();
            List<Renderer> opaqueLenses = _frameParams.OpaquePipLenses;
            if (opaqueLenses != null)
            {
                for (int i = 0; i < opaqueLenses.Count; i++)
                {
                    Renderer r = opaqueLenses[i];
                    if (r != null && r.enabled && r.gameObject.activeInHierarchy)
                    {
                        r.enabled = false;
                        _hiddenPipLenses.Add(r);
                    }
                }
            }

            MWDoFParamsCPU p = _frameParams.VmParams;
            p.Width = (uint)w;
            p.Height = (uint)h;
            p.NearClip = vmCam.nearClipPlane;
            p.FarClip = vmCam.farClipPlane;
            p.IsReversedZ = SystemInfo.usesReversedZBuffer ? 1f : 0f;

            var desc = new MWDoFDispatchDesc
            {
                WorldColorTex = snapPtr,
                VmColorTex = vmOpaquePtr,
                VmDepthTex = vmDepPtr,
                VmOutTex = vmOutPtr,
                Params = p
            };
            Marshal.StructureToPtr(desc, _vmDescPtr, false);

            // Build AfterForwardOpaque CommandBuffer:
            // 1) Blit(CurrentActive -> _vmOpaqueCopyRT) captures the ACTUAL rendered ForwardOpaque gun color!
            // 2) Execute all 8 ViewModel IW8 Compute Passes -> reads (_worldSnapshotRT, _vmOpaqueCopyRT, D24S8 depth)
            //    and writes (World + BlurredOpaqueWeapon) into _vmColorRT while keeping D24S8 8-bit Stencil intact!
            // 3) SetRenderTarget(_vmColorRT.colorBuffer, _vmColorRT.depthBuffer) binds BOTH color AND 8-bit Stencil
            //    so ForwardTransparent renders HUD/Portal + HUD/Additive Red Dots & Simon Mercuzot/Scope PiP razor sharp!
            _cbVmAfterOpaque.Clear();
            _cbVmAfterOpaque.Blit(BuiltinRenderTextureType.CurrentActive, _vmOpaqueCopyRT);
            if (_dumpRequested)
            {
                EnsureRenderTexture(ref _debugVmBeforeRT, w, h, 0, RenderTextureFormat.ARGBHalf, false);
                _cbVmAfterOpaque.CopyTexture(_vmOpaqueCopyRT, _debugVmBeforeRT);
            }
            _cbVmAfterOpaque.IssuePluginEventAndData(NativeBridge.RenderEventFunc, (int)MWDoFEventId.ViewModelDof, _vmDescPtr);
            _cbVmAfterOpaque.SetRenderTarget(_vmColorRT.colorBuffer, _vmColorRT.depthBuffer);

            if (!_loggedCamDiagnostics)
            {
                _loggedCamDiagnostics = true;
                LogCameraDiagnostics(vmCam);
            }

            for (int i = 0; i < _hiddenPipLenses.Count; i++)
            {
                Renderer lens = _hiddenPipLenses[i];
                if (lens == null) continue;
                Material[] mats = lens.sharedMaterials;
                if (mats == null) continue;
                for (int sub = 0; sub < mats.Length; sub++)
                {
                    if (mats[sub] != null)
                    {
                        _cbVmAfterOpaque.DrawRenderer(lens, mats[sub], sub, 0);
                    }
                }
            }

            AttachVmCommandBuffer(vmCam);
        }

        internal void HandleViewModelPostRender(Camera vmCam)
        {
            if (!_vmRedirectedThisFrame || vmCam == null)
            {
                RestoreHiddenPipLenses();
                return;
            }

            RestoreHiddenPipLenses();
            DetachVmCommandBuffer();

            // Detach SetTargetBuffers so Graphics.Blit targets the actual screen backbuffer (or _lastWorldDest)
            vmCam.targetTexture = null;
            vmCam.clearFlags = _savedVmClearFlags;
            vmCam.backgroundColor = _savedVmBgColor;
            vmCam.allowMSAA = _savedVmAllowMsaa;
            _vmRedirectedThisFrame = false;

            if (_vmColorRT != null)
            {
                Graphics.Blit(_vmColorRT, _lastWorldDest);
            }

            if (_dumpRequested)
            {
                _dumpRequested = false;
                SaveDebugDumpFrames();
            }
        }

        private void LogCameraDiagnostics(Camera vmCam)
        {
            try
            {
                Camera wc = _boundWorldCam;
                MWDoFVmDepthMetrics gm = NativeBridge.GetVmDepthMetrics();
                MWDoFStatus st = NativeBridge.GetStatus();
                _log.LogInfo(
                    $"[MWDoF Diag] ColorSpace={QualitySettings.activeColorSpace} AA={QualitySettings.antiAliasing} RevZ={SystemInfo.usesReversedZBuffer}\n" +
                    $"  WorldCam={(wc != null ? wc.name : "null")} path={(wc != null ? wc.actualRenderingPath.ToString() : "?")} hdr={(wc != null && wc.allowHDR)} msaa={(wc != null && wc.allowMSAA)} clear={(wc != null ? wc.clearFlags.ToString() : "?")} depth={(wc != null ? wc.depth : -1)} near={(wc != null ? wc.nearClipPlane : 0)} far={(wc != null ? wc.farClipPlane : 0)} snapFmt={(_worldSnapshotRT != null ? _worldSnapshotRT.format.ToString() : "null")}\n" +
                    $"  VmCam={(vmCam != null ? vmCam.name : "null")} path={(vmCam != null ? vmCam.actualRenderingPath.ToString() : "?")} hdr={(vmCam != null && vmCam.allowHDR)} msaa={_savedVmAllowMsaa} origClear={_savedVmClearFlags} depth={(vmCam != null ? vmCam.depth : -1)} near={(vmCam != null ? vmCam.nearClipPlane : 0)} far={(vmCam != null ? vmCam.farClipPlane : 0)} cull={(vmCam != null ? vmCam.cullingMask.ToString("X") : "0")} cbCount={(vmCam != null ? vmCam.commandBufferCount : 0)}\n" +
                    $"  VmParams: focusZ={_frameParams.VmParams.VmFocusZ:F3} minZ={_frameParams.VmParams.VmMinZ:F3} maxZ={_frameParams.VmParams.VmMaxZ:F3} slope={_frameParams.VmParams.VmNearSlope:F1} maxCoc={_frameParams.VmParams.MaxNearCoC:F1} nearStr={_frameParams.VmParams.NearStrength:F2}\n" +
                    $"  GpuMetrics: valid={gm.ValidPixels} center={gm.CenterPixels} farRet={gm.FarReticlePixels} minZ={gm.MinZ:F3} p50={gm.P50Z:F3} p85={gm.P85Z:F3} maxZ={gm.MaxZ:F3} centerZ={gm.CenterSightZ:F3}\n" +
                    $"  NativeStatus: ready={st.ShadersReady} ext={st.UsedExternalShaders} err={st.LastErrorCode} '{st.LastErrorMsg}' vmPasses={st.VmPassCount} worldPasses={st.WorldPassCount}");
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[MWDoF Diag] Log failed: {ex.Message}");
            }
        }

        private void SaveDebugDumpFrames()
        {
            try
            {
                string pluginDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? ".";
                string dumpDir = Path.Combine(pluginDir, "debug_dump");
                Directory.CreateDirectory(dumpDir);

                SaveRtAsRawBmp(_worldSnapshotRT, Path.Combine(dumpDir, "1_worldSnapshot.bmp"));
                SaveRtAsRawBmp(_debugVmBeforeRT, Path.Combine(dumpDir, "2_vmColorBeforeDoF.bmp"));
                SaveRtAsRawBmp(_vmColorRT, Path.Combine(dumpDir, "3_vmFinalAfterDoF.bmp"));

                LogCameraDiagnostics(_boundVmCam);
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

        internal void ForceRestoreViewModelCamera(Camera vmCam)
        {
            RestoreHiddenPipLenses();
            if (_vmRedirectedThisFrame && vmCam != null)
            {
                vmCam.targetTexture = null;
                vmCam.clearFlags = _savedVmClearFlags;
                vmCam.backgroundColor = _savedVmBgColor;
                vmCam.allowMSAA = _savedVmAllowMsaa;
                _vmRedirectedThisFrame = false;
            }
            DetachVmCommandBuffer();
        }

        private void RestoreHiddenPipLenses()
        {
            for (int i = 0; i < _hiddenPipLenses.Count; i++)
            {
                if (_hiddenPipLenses[i] != null)
                {
                    _hiddenPipLenses[i].enabled = true;
                }
            }
            _hiddenPipLenses.Clear();
        }

        private void AttachVmCommandBuffer(Camera vmCam)
        {
            if (_vmCbAttached || vmCam == null || _cbVmAfterOpaque == null) return;
            vmCam.AddCommandBuffer(CameraEvent.AfterForwardOpaque, _cbVmAfterOpaque);
            _vmCbAttached = true;
        }

        private void DetachVmCommandBuffer()
        {
            if (!_vmCbAttached) return;
            if (_boundVmCam != null && _cbVmAfterOpaque != null)
            {
                _boundVmCam.RemoveCommandBuffer(CameraEvent.AfterForwardOpaque, _cbVmAfterOpaque);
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
            _savedVmAllowHdr = newVmCam.allowHDR;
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
            ForceRestoreViewModelCamera(_boundVmCam);
            if (_boundVmCam != null && _savedVmAllowHdr)
            {
                _boundVmCam.allowHDR = true;
            }
            _savedVmAllowHdr = false;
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
            ReleaseRT(ref _vmColorRT);
            ReleaseRT(ref _vmOpaqueCopyRT);
            ReleaseRT(ref _debugVmBeforeRT);

            if (_cbWorldExec != null)
            {
                _cbWorldExec.Dispose();
                _cbWorldExec = null;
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
