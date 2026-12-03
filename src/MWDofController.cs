using System;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace MWDoF
{
    public struct MWDofDebugSnapshot
    {
        public bool PluginEnabled;
        public bool NativeLoaded;
        public DofVisualState State;
        public OpticType Optic;
        public string WeaponName;
        public string SightModeName;
        public float AimAmount;
        public float AimFov;
        public bool IsReloading;
        public bool IsMountedWeapon;
        public bool IsNightVision;

        public float RawHitDistance;
        public bool IsSkyFallback;
        public string HitObjectName;
        public string WorldCameraName;

        public bool WorldActive;
        public float WorldFocusDistance;
        public float WorldAperture;
        public float WorldFocalLength;
        public float WorldStrength;
        public float WorldCocScalePx;

        public bool ViewModelActive;
        public float ViewModelStrength;
        public float ViewModelFocusZ;
        public float ViewModelMinZ;
        public float ViewModelMaxZ;
        public float ViewModelNearSlope;
        public float ViewModelMaxCoC;
        public float PerWeaponFocusOffset;
        public int PromotedOpticCount;

        public MWDoFVmDepthMetrics GpuMetrics;
        public MWDoFStatus NativeStatus;
    }

    public sealed class MWDofController : MonoBehaviour
    {
        private static readonly AccessTools.FieldRef<FpsActorController, Camera> RefOverrideCamera =
            SafeFieldRef<FpsActorController, Camera>("overrideCamera");

        private static readonly AccessTools.FieldRef<Weapon, float> RefWeaponAimAmount =
            SafeFieldRef<Weapon, float>("aimAmount");

        private static readonly AccessTools.FieldRef<Weapon, bool> RefWeaponShowScopeObject =
            SafeFieldRef<Weapon, bool>("showScopeObject");

        private static readonly AccessTools.FieldRef<Weapon, int> RefWeaponActiveSightMode =
            SafeFieldRef<Weapon, int>("activeSightModeIndex");

        private static readonly AccessTools.FieldRef<MountedWeapon, float> RefMountedAim =
            SafeFieldRef<MountedWeapon, float>("aim");

        private MWDofConfig _config;
        private ManualLogSource _log;
        private FocusTracker _focusTracker;
        private WeaponGeometryAnalyzer _weaponAnalyzer;
        private MWDofRenderRig _rig;
        private MWDofMenuUi _menuUi;

        private DofSmoothedState _smoothed;
        private bool _hasInitializedSmoothed;
        private string _currentWeaponName = string.Empty;

        public MWDofDebugSnapshot DebugInfo { get; private set; }
        public string CurrentWeaponName => _currentWeaponName;
        public string ToastMessage { get; private set; }
        public float ToastExpireTime { get; private set; }
        public string LastOpticInspectionReport { get; private set; } = string.Empty;

        public void Initialize(MWDofConfig config, ManualLogSource log, MWDofMenuUi menuUi)
        {
            _config = config;
            _log = log;
            _menuUi = menuUi;
            _focusTracker = new FocusTracker();
            _weaponAnalyzer = new WeaponGeometryAnalyzer();
            _rig = new MWDofRenderRig(log);

            _smoothed = new DofSmoothedState
            {
                WorldFocusDistance = 25f,
                WorldAperture = OpticalModel.OffAperture,
                WorldFocalLength = OpticalModel.OffFocalLength,
                WorldStrength = 0f,
                ViewModelStrength = 0f,
                ViewModelMaxCoC = 14f,
                ViewModelNearSlope = 10f,
                ViewModelCurvePower = 1.18f,
                ViewModelFocusZ = 0.65f,
                ViewModelMinZ = 0.14f,
                ViewModelMaxZ = 0.72f
            };
        }

        private void Update()
        {
            if (_config == null) return;

            KeyCode key = _config.MenuHotkey.Value;
            if (key != KeyCode.None && Input.GetKeyDown(key))
            {
                KeyCode mod = _config.ToggleModifier.Value;
                bool modifierHeld = mod != KeyCode.None &&
                    (Input.GetKey(mod) || (mod == KeyCode.LeftShift && Input.GetKey(KeyCode.RightShift)));

                bool ctrlHeld = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
                if (ctrlHeld)
                {
                    RequestDebugDump();
                }
                else if (modifierHeld)
                {
                    _config.Enabled.Value = !_config.Enabled.Value;
                    _config.Save();
                    ShowToast(_config.Enabled.Value ? "MW2019 DoF: ON" : "MW2019 DoF: OFF");
                }
                else if (_menuUi != null)
                {
                    _menuUi.ToggleOpen();
                }
            }
        }

        public void ShowToast(string message, float duration = 2.0f)
        {
            ToastMessage = message;
            ToastExpireTime = Time.unscaledTime + duration;
        }

        public void RequestShaderReload()
        {
            NativeBridge.RequestShaderReload();
            ShowToast("MWDoF: Reloading HLSL shaders...", 2.2f);
        }

        public void RequestDebugDump()
        {
            _rig?.RequestDebugDump();
            InspectActiveWeaponOptics(showToast: false);
            ShowToast("MWDoF: Saved debug_dump/*.bmp", 2.2f);
        }

        public string InspectActiveWeaponOptics(bool showToast = true)
        {
            if (_weaponAnalyzer == null) return "Analyzer unavailable.";
            var entries = _weaponAnalyzer.InspectionEntries;
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"Weapon='{_currentWeaponName}' SightMode='{_weaponAnalyzer.ActiveSightModeName}' Holo={_weaponAnalyzer.HasHoloOrRedDotOptic} Promoted={_rig?.PromotedOpticCount ?? 0}");
            if (entries.Count == 0)
            {
                sb.AppendLine("  (No transparent, promoted, or special optic materials detected)");
            }
            else
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    OpticInspectionEntry e = entries[i];
                    sb.AppendLine($"  [{e.Kind}] GO='{e.GameObjectName}' Mat='{e.MaterialName}' Sh='{e.ShaderName}' RQ={e.OriginalQueue}->{e.ActiveQueue} Passes={e.PassCount} RT={e.HasRenderTexture}");
                }
            }
            string report = sb.ToString().TrimEnd();
            LastOpticInspectionReport = report;
            _log?.LogInfo($"[MWDoF OpticInspector]\n{report}");
            if (showToast)
            {
                ShowToast($"Inspected {entries.Count} optic materials (logged)", 2.2f);
            }
            return report;
        }

        private void LateUpdate()
        {
            if (_config == null || _rig == null || _focusTracker == null || _weaponAnalyzer == null)
            {
                return;
            }

            MWDofProfile cfg = _config.ToProfile();
            float dt = Mathf.Clamp(Time.unscaledDeltaTime, 0.0001f, 0.1f);

            DofFrameInput frameInput = BuildFrameInput(
                cfg,
                out Camera worldCam,
                out Camera vmCam,
                out Weapon activeWeapon,
                out string weaponName,
                out float aimFov);

            _currentWeaponName = weaponName;
            DofTargetState targets = OpticalModel.EvaluateTargets(frameInput, cfg);

            if (!_hasInitializedSmoothed && frameInput.Active)
            {
                _smoothed.WorldFocusDistance = targets.WorldFocusDistance;
                _hasInitializedSmoothed = true;
            }

            // Read real-time GPU 64-bin depth histogram from previous ViewModel dispatch (zero GPU stall)
            MWDoFVmDepthMetrics gpuMetrics = NativeBridge.GetVmDepthMetrics();
            bool hasGpuMetrics = gpuMetrics.ValidPixels >= 120;

            float measMinZ, measMaxZ;
            if (hasGpuMetrics)
            {
                measMinZ = gpuMetrics.MinZ;
                measMaxZ = gpuMetrics.MaxZ;
            }
            else
            {
                _weaponAnalyzer.EstimateCpuFallbackBounds(vmCam, activeWeapon, out measMinZ, out measMaxZ);
            }

            float perWeaponOffset = _config.GetWeaponFocusOffset(weaponName);
            OpticalModel.CalibrateViewModelOptics(
                hasGpuMetrics,
                measMinZ,
                gpuMetrics.P50Z,
                gpuMetrics.P85Z,
                gpuMetrics.P95Z,
                measMaxZ,
                gpuMetrics.CenterSightZ,
                frameInput.Optic,
                frameInput.AimAmount,
                targets.ViewModelNearSlope,
                cfg.AdsVmFocusBias,
                perWeaponOffset,
                out float targetVmFocusZ,
                out float normalizedVmSlope);

            targets.ViewModelNearSlope = normalizedVmSlope;

            float focusSpeed = Mathf.Max(cfg.FocusSpeed, 1f);
            float paramSpeed = Mathf.Max(cfg.FocusSpeed * 1.4f, 12f);
            _smoothed = OpticalModel.StepSmoothing(
                _smoothed,
                targets,
                targetVmFocusZ,
                measMinZ,
                measMaxZ,
                focusSpeed,
                paramSpeed,
                dt);

            bool enableWorld = worldCam != null && worldCam.enabled && _smoothed.WorldStrength > 0.004f;
            bool enableVm = vmCam != null && vmCam.enabled && vmCam.gameObject.activeInHierarchy && _smoothed.ViewModelStrength > 0.004f;

            int screenH = Mathf.Max(_rig.ActiveHeight, 360);
            float worldCocScale = enableWorld
                ? OpticalModel.ComputeWorldCocScalePx(
                    _smoothed.WorldFocalLength,
                    _smoothed.WorldAperture,
                    _smoothed.WorldFocusDistance,
                    _smoothed.WorldStrength,
                    screenH)
                : 0f;

            if (!frameInput.Active && !enableWorld && !enableVm)
            {
                _rig.DisableEffects();
            }
            else
            {
                uint quality = (uint)_config.Quality.Value;
                uint debugMode = (uint)_config.DebugMode.Value;
                float splitPos = _config.DebugSplitPosition.Value;
                float frameIdx = Time.frameCount % 64;

                var worldParams = new MWDoFParamsCPU
                {
                    QualityTier = quality,
                    DebugMode = debugMode,
                    SplitPos = splitPos,
                    FocusDistance = _smoothed.WorldFocusDistance,
                    CocScale = worldCocScale,
                    MaxNearCoC = OpticalModel.ScaleRadiusForResolution(cfg.WorldMaxNearCoC, screenH),
                    MaxFarCoC = OpticalModel.ScaleRadiusForResolution(cfg.WorldMaxFarCoC, screenH),
                    FocusDeadband = cfg.FocusDeadband,
                    NearStrength = _smoothed.WorldStrength,
                    FarStrength = _smoothed.WorldStrength,
                    HighlightBoost = cfg.HighlightBoost,
                    BladeCount = cfg.BladeCount,
                    BladeCurvature = cfg.BladeCurvature,
                    CatsEyeStrength = cfg.CatsEyeStrength,
                    ChromaticFringing = cfg.ChromaticFringing,
                    KarisWeight = cfg.KarisWeight,
                    BokehGain = cfg.BokehAlphaGain,
                    VmNearPower = 1.0f,
                    VmFarCutoffZ = 1.6f,
                    VmEdgeSoftness = 1.0f,
                    FrameIndex = frameIdx
                };

                var vmParams = new MWDoFParamsCPU
                {
                    QualityTier = quality,
                    DebugMode = debugMode,
                    SplitPos = splitPos,
                    FocusDistance = _smoothed.ViewModelFocusZ,
                    CocScale = 0f,
                    MaxNearCoC = OpticalModel.ScaleRadiusForResolution(_smoothed.ViewModelMaxCoC, screenH),
                    MaxFarCoC = 0f,
                    FocusDeadband = cfg.FocusDeadband * 0.5f,
                    NearStrength = _smoothed.ViewModelStrength,
                    FarStrength = 0f,
                    HighlightBoost = cfg.HighlightBoost,
                    BladeCount = cfg.BladeCount,
                    BladeCurvature = cfg.BladeCurvature,
                    CatsEyeStrength = cfg.CatsEyeStrength * 0.7f,
                    ChromaticFringing = cfg.ChromaticFringing * 0.5f,
                    VmMinZ = _smoothed.ViewModelMinZ,
                    VmFocusZ = _smoothed.ViewModelFocusZ,
                    VmMaxZ = _smoothed.ViewModelMaxZ,
                    VmNearSlope = OpticalModel.ScaleRadiusForResolution(_smoothed.ViewModelNearSlope, screenH),
                    KarisWeight = cfg.KarisWeight,
                    BokehGain = cfg.BokehAlphaGain,
                    Flags = 1f,
                    VmNearPower = _smoothed.ViewModelCurvePower,
                    VmFarCutoffZ = 1.6f,
                    VmEdgeSoftness = 1.0f,
                    FrameIndex = frameIdx
                };

                var rigParams = new RenderRigFrameParams
                {
                    WorldActive = enableWorld,
                    ViewModelActive = enableVm,
                    WorldParams = worldParams,
                    VmParams = vmParams,
                    OpaqueOpticMaterials = _weaponAnalyzer.OpaqueOpticMaterials
                };

                _rig.PrepareFrame(worldCam, vmCam, rigParams);
            }

            DebugInfo = new MWDofDebugSnapshot
            {
                PluginEnabled = _config.Enabled.Value,
                NativeLoaded = _rig.IsReady,
                State = targets.State,
                Optic = frameInput.Optic,
                WeaponName = weaponName,
                SightModeName = _weaponAnalyzer.ActiveSightModeName,
                AimAmount = frameInput.AimAmount,
                AimFov = aimFov,
                IsReloading = frameInput.IsReloading,
                IsMountedWeapon = frameInput.IsMountedWeapon,
                IsNightVision = NightVision.isEnabled,
                RawHitDistance = _focusTracker.RawHitDistance,
                IsSkyFallback = _focusTracker.IsSkyFallback,
                HitObjectName = _focusTracker.HitObjectName,
                WorldCameraName = _rig.BoundWorldCameraName,
                WorldActive = _rig.WorldPassActive,
                WorldFocusDistance = _smoothed.WorldFocusDistance,
                WorldAperture = _smoothed.WorldAperture,
                WorldFocalLength = _smoothed.WorldFocalLength,
                WorldStrength = _smoothed.WorldStrength,
                WorldCocScalePx = worldCocScale,
                ViewModelActive = _rig.ViewModelPassActive,
                ViewModelStrength = _smoothed.ViewModelStrength,
                ViewModelFocusZ = _smoothed.ViewModelFocusZ,
                ViewModelMinZ = _smoothed.ViewModelMinZ,
                ViewModelMaxZ = _smoothed.ViewModelMaxZ,
                ViewModelNearSlope = _smoothed.ViewModelNearSlope,
                ViewModelMaxCoC = _smoothed.ViewModelMaxCoC,
                PerWeaponFocusOffset = perWeaponOffset,
                PromotedOpticCount = _rig.PromotedOpticCount,
                GpuMetrics = gpuMetrics,
                NativeStatus = NativeBridge.GetStatus()
            };
        }

        private DofFrameInput BuildFrameInput(
            in MWDofProfile cfg,
            out Camera worldCam,
            out Camera vmCam,
            out Weapon activeWeapon,
            out string weaponName,
            out float aimFov)
        {
            worldCam = null;
            vmCam = null;
            activeWeapon = null;
            weaponName = "None";
            aimFov = 0f;

            var input = new DofFrameInput
            {
                Active = false,
                TrackedWorldDistance = _smoothed.WorldFocusDistance
            };

            if (!_config.Enabled.Value) return input;
            if (IsInNonGameplayState()) return input;

            FpsActorController fps = FpsActorController.instance;
            if (fps == null || !fps.firstPerson || fps.inPhotoMode) return input;

            Actor actor = fps.actor;
            if (actor == null || actor.dead || actor.isFallingAsRagdoll) return input;

            if (NightVision.isEnabled && !_config.EnableWithNightVision.Value) return input;

            Weapon rawWeapon = actor.activeWeapon;
            activeWeapon = ResolveActiveWeapon(rawWeapon);
            MountedWeapon mounted = activeWeapon as MountedWeapon;
            bool isSeated = actor.IsSeated();
            bool isMounted = mounted != null || (activeWeapon != null && activeWeapon.IsMountedWeapon());

            Camera overrideCam = GetOverrideCamera(fps);

            bool isAimingMounted = false;
            float mountedAimAmount = 0f;
            if (isMounted && mounted != null)
            {
                mountedAimAmount = GetMountedAim(mounted);
                isAimingMounted = fps.Aiming() || mounted.aiming || mountedAimAmount > 0.1f;
            }
            else if (isMounted && activeWeapon != null)
            {
                isAimingMounted = fps.Aiming() || activeWeapon.aiming;
                mountedAimAmount = isAimingMounted ? 1f : 0f;
            }

            if (isSeated)
            {
                if (isMounted && isAimingMounted && _config.EnableMountedWeaponAds.Value)
                {
                    worldCam = ResolveMountedWorldCamera(fps, mounted, overrideCam);
                    vmCam = null;
                }
                else if (_config.EnableInVehicleCockpit.Value && overrideCam == null)
                {
                    worldCam = fps.fpCamera;
                    vmCam = fps.fpViewModelCamera;
                }
                else
                {
                    return input;
                }
            }
            else
            {
                if (overrideCam != null && overrideCam != fps.fpCamera)
                {
                    return input;
                }
                worldCam = fps.fpCamera;
                vmCam = fps.fpViewModelCamera;
            }

            if (worldCam == null || !worldCam.enabled || !worldCam.gameObject.activeInHierarchy)
            {
                return input;
            }

            bool hasWeapon = activeWeapon != null;
            weaponName = hasWeapon ? activeWeapon.name : "None";

            bool isAiming;
            float aimAmount;
            if (isMounted)
            {
                isAiming = isAimingMounted;
                aimAmount = mountedAimAmount;
            }
            else if (hasWeapon)
            {
                isAiming = activeWeapon.aiming || fps.Aiming();
                aimAmount = GetWeaponAimAmount(activeWeapon, isAiming);
            }
            else
            {
                isAiming = false;
                aimAmount = 0f;
            }

            int sightModeIdx = hasWeapon ? GetWeaponSightModeIndex(activeWeapon) : -1;
            _weaponAnalyzer.InspectWeapon(activeWeapon, sightModeIdx, _rig != null ? (Func<Material, int>)_rig.GetOriginalRenderQueue : null);

            bool hasScopeObj = hasWeapon && activeWeapon.configuration != null && activeWeapon.configuration.scopeAimObject != null;
            bool showScopeObj = hasWeapon && GetWeaponShowScopeObject(activeWeapon);
            bool hasAlignedPip = hasWeapon && (isAiming || aimAmount > 0.15f) &&
                _weaponAnalyzer.HasAlignedActivePipCamera(activeWeapon, vmCam != null ? vmCam : worldCam);
            aimFov = hasWeapon ? SafeGetAimFov(activeWeapon) : 0f;

            OpticType optic = OpticalModel.ClassifyOptic(
                hasWeapon,
                hasScopeObj,
                showScopeObj,
                hasAlignedPip,
                _weaponAnalyzer.HasHoloOrRedDotOptic,
                aimFov,
                cfg.ScopeFovThreshold);

            Transform seatedVehicleRoot = (isSeated && actor.seat != null && actor.seat.vehicle != null)
                ? actor.seat.vehicle.transform
                : null;

            float measuredDist = _focusTracker.Measure(
                worldCam,
                actor.transform,
                seatedVehicleRoot,
                isAiming || aimAmount > 0.25f,
                cfg.MaxFocusDistance,
                cfg.DeadzonePercent);

            input.Active = true;
            input.IsAiming = isAiming;
            input.AimAmount = aimAmount;
            input.IsReloading = hasWeapon && activeWeapon.reloading;
            input.IsMountedWeapon = isMounted;
            input.IsWeaponHidden = !hasWeapon || activeWeapon.isHidden || showScopeObj;
            input.HasWeapon = hasWeapon;
            input.Optic = optic;
            input.TrackedWorldDistance = measuredDist;
            return input;
        }

        private static bool IsInNonGameplayState()
        {
            try
            {
                if (GameManager.IsInMainMenu() ||
                    GameManager.IsInMapEditor() ||
                    GameManager.IsInLoadingScreen() ||
                    GameManager.IsSpectating() ||
                    GameManager.gameOver)
                {
                    return true;
                }

                if (IngameMenuUi.IsOpen() ||
                    LoadoutUi.IsOpen() ||
                    StrategyUi.IsOpen() ||
                    ScoreboardUi.IsOpenAndFocused() ||
                    ConfigFlagsUi.IsOpen())
                {
                    return true;
                }
            }
            catch
            {
                return true;
            }
            return false;
        }

        private static Weapon ResolveActiveWeapon(Weapon weapon)
        {
            if (weapon == null) return null;
            try
            {
                Weapon sub = weapon.GetActiveSubWeapon();
                return sub != null ? sub : weapon;
            }
            catch
            {
                return weapon;
            }
        }

        private static Camera ResolveMountedWorldCamera(FpsActorController fps, MountedWeapon mounted, Camera overrideCam)
        {
            if (mounted != null)
            {
                if (mounted.aimCamera != null && mounted.aimCamera.enabled && mounted.aimCamera.gameObject.activeInHierarchy)
                    return mounted.aimCamera;
                if (mounted.overrideCamera != null && mounted.overrideCamera.enabled && mounted.overrideCamera.gameObject.activeInHierarchy)
                    return mounted.overrideCamera;
            }
            if (overrideCam != null && overrideCam.enabled && overrideCam.gameObject.activeInHierarchy)
                return overrideCam;
            return fps.fpCamera;
        }

        private static Camera GetOverrideCamera(FpsActorController fps)
        {
            if (fps == null || RefOverrideCamera == null) return null;
            try { return RefOverrideCamera(fps); } catch { return null; }
        }

        private static float GetWeaponAimAmount(Weapon weapon, bool fallbackAiming)
        {
            if (weapon == null) return 0f;
            if (RefWeaponAimAmount != null)
            {
                try { return OpticalModel.Clamp01(RefWeaponAimAmount(weapon)); } catch { }
            }
            return fallbackAiming ? 1f : 0f;
        }

        private static bool GetWeaponShowScopeObject(Weapon weapon)
        {
            if (weapon == null || RefWeaponShowScopeObject == null) return false;
            try { return RefWeaponShowScopeObject(weapon); } catch { return false; }
        }

        private static int GetWeaponSightModeIndex(Weapon weapon)
        {
            if (weapon == null || RefWeaponActiveSightMode == null) return -1;
            try { return RefWeaponActiveSightMode(weapon); } catch { return -1; }
        }

        private static float GetMountedAim(MountedWeapon mounted)
        {
            if (mounted == null || RefMountedAim == null) return 0f;
            try { return OpticalModel.Clamp01(RefMountedAim(mounted)); } catch { return 0f; }
        }

        private static float SafeGetAimFov(Weapon weapon)
        {
            try { return weapon.GetAimFov(); } catch { return 55f; }
        }

        private static AccessTools.FieldRef<T, TField> SafeFieldRef<T, TField>(string fieldName)
        {
            try { return AccessTools.FieldRefAccess<T, TField>(fieldName); }
            catch { return null; }
        }

        private void OnDestroy()
        {
            _rig?.Dispose();
        }
    }
}
