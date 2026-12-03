using System;

namespace MWDoF
{
    public enum DofPreset
    {
        MW2019TacticalMP = 0,
        MW2019Campaign = 1,
        SubtleTactical = 2,
        Custom = 3
    }

    public enum QualityTier
    {
        Low = 0,     // 2 rings (19 taps)
        Medium = 1,  // 3 rings (37 taps)
        High = 2,    // 4 rings (61 taps)
        Ultra = 3    // 5 rings (91 taps)
    }

    public enum DebugVisualizerMode
    {
        Final = 0,
        SplitBeforeAfter = 1,
        CocHeatmap = 2,
        ViewModelMaskDepth = 3,
        TileGrid = 4
    }

    public enum DofVisualState
    {
        Disabled = 0,
        HipFire = 1,
        AdsIronSight = 2,
        AdsRedDotHolo = 3,
        AdsMagnified3D = 4,
        AdsScope2D = 5,
        AdsScopePiP = 6,
        Reloading = 7,
        MountedTurret = 8
    }

    public enum OpticType
    {
        None = 0,
        IronSight = 1,
        RedDotHolo = 2,
        Magnified3D = 3,
        Scope2DOverlay = 4,
        ScopePiP = 5
    }

    public struct MWDofProfile
    {
        // Auto-Focus & Timing
        public float FocusSpeed;
        public float MinFocusHip;
        public float MinFocusAds;
        public float MaxFocusDistance;
        public float DeadzonePercent;
        public float ScopeFovThreshold;

        // ViewModel ADS Near-Field Bokeh (MW2019 signature rear-sight / bezel bleed)
        public bool AdsViewModelEnabled;
        public float AdsVmStrength;        // 0..1
        public float AdsVmMaxCoC;          // Full-res pixels (e.g. 16..24 @ 1080p)
        public float AdsVmNearSlope;       // Optical near ramp slope (e.g. 14..22)
        public float AdsVmFocusBias;       // -0.15..+0.25m offset around calibrated sight plane
        public float AdsVmCurvePower;      // 0.8..1.6

        // ViewModel Hip-Fire Near-Field Bokeh (subtle receiver/wrist softness)
        public bool HipViewModelEnabled;
        public float HipVmStrength;
        public float HipVmMaxCoC;
        public float HipVmNearSlope;

        // World Dynamic Auto-Focus (Hip & ADS — enabled in Campaign, off by default in Tactical/MP)
        public bool HipWorldEnabled;
        public float HipWorldAperture;     // f-stop (e.g. 2.4)
        public float HipWorldFocalLength;  // mm (e.g. 50)
        public float HipWorldStrength;     // 0..1

        public bool AdsWorldEnabled;
        public float AdsWorldAperture;
        public float AdsWorldFocalLength;
        public float AdsWorldStrength;

        // 3D PiP Scope Peripheral Outer-World Blur (ON by default like MW2019!)
        public bool PipOuterBlurEnabled;
        public float PipOuterFocusDistance;
        public float PipOuterAperture;
        public float PipOuterFocalLength;
        public float PipOuterStrength;
        public bool PipScopeRimVmBlur;     // Blur eyepiece rim while keeping PiP lens 100% sharp

        // 2D / Magnified Scope World DoF
        public bool ScopeWorldEnabled;
        public float ScopeWorldAperture;
        public float ScopeWorldFocalLength;
        public float ScopeWorldStrength;

        // Reload Background Circular Bokeh (ON by default like MW2019!)
        public bool ReloadWorldBlurEnabled;
        public float ReloadFocusDistance;
        public float ReloadAperture;
        public float ReloadFocalLength;
        public float ReloadStrength;

        // IW8 Optical & Bokeh Character
        public float WorldMaxNearCoC;      // Max near radius (full-res px @ 1080p)
        public float WorldMaxFarCoC;       // Max far radius (full-res px @ 1080p)
        public float FocusDeadband;        // 0..0.25 relative crisp band around focus
        public float BladeCount;           // 0=Pure circle, 6..9=Aperture blades
        public float BladeCurvature;       // 0=Sharp polygon, 1=Circle
        public float CatsEyeStrength;      // 0..1 optical vignetting at screen edges
        public float ChromaticFringing;    // 0..1 subtle longitudinal bokeh fringing
        public float KarisWeight;          // 0..1 anti-flicker weight
        public float HighlightBoost;       // 0..2 HDR specular bokeh energy boost
        public float BokehAlphaGain;       // 0.6..1.6 foreground semi-transparent alpha coverage gain
    }

    public struct DofFrameInput
    {
        public bool Active;
        public bool IsAiming;
        public float AimAmount;
        public bool IsReloading;
        public bool IsMountedWeapon;
        public bool IsWeaponHidden;
        public bool HasWeapon;
        public OpticType Optic;
        public float TrackedWorldDistance;
    }

    public struct DofTargetState
    {
        public DofVisualState State;

        public bool WorldActive;
        public float WorldFocusDistance;
        public float WorldAperture;
        public float WorldFocalLength;
        public float WorldStrength;

        public bool ViewModelActive;
        public float ViewModelStrength;
        public float ViewModelMaxCoC;
        public float ViewModelNearSlope;
        public float ViewModelCurvePower;
    }

    public struct DofSmoothedState
    {
        public float WorldFocusDistance;
        public float WorldAperture;
        public float WorldFocalLength;
        public float WorldStrength;

        public float ViewModelStrength;
        public float ViewModelMaxCoC;
        public float ViewModelNearSlope;
        public float ViewModelCurvePower;
        public float ViewModelFocusZ;
        public float ViewModelMinZ;
        public float ViewModelMaxZ;
    }

    public static class OpticalModel
    {
        public const float OffAperture = 32f;
        public const float OffFocalLength = 1f;
        public const float MinSafeDistance = 0.1f;
        public const float FullFrameSensorHeightMeters = 0.024f; // 35mm cinema / full-frame standard

        public static float Clamp(float value, float min, float max)
        {
            if (float.IsNaN(value) || float.IsInfinity(value)) return min;
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        public static float Clamp01(float value) => Clamp(value, 0f, 1f);

        public static float Lerp(float a, float b, float t) => a + (b - a) * Clamp01(t);

        public static float ExpDampFactor(float speed, float dt)
        {
            if (dt <= 0f || speed <= 0f) return 0f;
            return Clamp01(1f - (float)Math.Exp(-speed * dt));
        }

        public static float ExpDamp(float current, float target, float speed, float dt)
        {
            if (float.IsNaN(current) || float.IsInfinity(current)) return target;
            if (float.IsNaN(target) || float.IsInfinity(target)) return current;
            return Lerp(current, target, ExpDampFactor(speed, dt));
        }

        /// <summary>
        /// Logarithmic rack-focus damping so focus speed feels optically uniform across 1m->3m and 30m->90m.
        /// </summary>
        public static float ExpDampLogDistance(float currentDist, float targetDist, float speed, float dt)
        {
            float safeCur = Clamp(currentDist, MinSafeDistance, 10000f);
            float safeTgt = Clamp(targetDist, MinSafeDistance, 10000f);
            float t = ExpDampFactor(speed, dt);
            double logCur = Math.Log(safeCur);
            double logTgt = Math.Log(safeTgt);
            return (float)Math.Exp(logCur + (logTgt - logCur) * t);
        }

        public static float ApplyDistanceDeadzone(float previousTarget, float measuredDistance, float deadzonePercent)
        {
            float safePrev = Clamp(previousTarget, MinSafeDistance, 10000f);
            float safeMeas = Clamp(measuredDistance, MinSafeDistance, 10000f);
            if (deadzonePercent <= 0f) return safeMeas;
            float relDiff = Math.Abs(safeMeas - safePrev) / safePrev;
            return relDiff < deadzonePercent ? safePrev : safeMeas;
        }

        /// <summary>
        /// Scales full-res pixel radii proportionally to screen height relative to 1080p baseline
        /// so bokeh disc angular size is identical at 720p, 1080p, 1440p, and 4K.
        /// </summary>
        public static float ScaleRadiusForResolution(float radiusAt1080p, int screenHeight)
        {
            float scale = Clamp(screenHeight / 1080f, 0.5f, 2.5f);
            return radiusAt1080p * scale;
        }

        /// <summary>
        /// Physical thin-lens Circle of Confusion scale factor in full-res pixels:
        /// CoC_px(z) = cocScale * |z - D| / z
        /// </summary>
        public static float ComputeWorldCocScalePx(
            float focalLengthMm,
            float apertureFStop,
            float focusDistanceM,
            float strength,
            int screenHeightPx)
        {
            float s = Clamp01(strength);
            if (s <= 0.0001f) return 0f;

            float f = Clamp(focalLengthMm, 5f, 300f) * 0.001f; // meters
            float n = Clamp(apertureFStop, 0.7f, 32f);
            float d = Clamp(focusDistanceM, f + 0.05f, 2000f);

            float cocMetersAtInf = (f * f) / (n * Math.Max(d - f, 0.05f));
            float cocPx = (cocMetersAtInf / FullFrameSensorHeightMeters) * Math.Max(screenHeightPx, 360);
            return Clamp(cocPx * s, 0f, 256f);
        }

        /// <summary>
        /// Calibrates ViewModel Focus Plane Z (meters) and normalized Near-Field Slope from real GPU
        /// depth-histogram metrics (or CPU fallback bounds) across pistols, SMGs, ARs, snipers, and optics.
        /// </summary>
        public static void CalibrateViewModelOptics(
            bool hasGpuMetrics,
            float minZ,
            float p50Z,
            float p85Z,
            float p95Z,
            float maxZ,
            float centerSightZ,
            OpticType optic,
            float aimBlend,
            float baseSlope,
            float focusBiasMeters,
            float perWeaponOffsetMeters,
            out float focusZ,
            out float normalizedSlope)
        {
            float safeMin = Clamp(minZ, 0.04f, 0.90f);
            float safeMax = Clamp(maxZ, safeMin + 0.14f, 1.55f);
            float span = Math.Max(safeMax - safeMin, 0.14f);

            float baseFocus;
            if (hasGpuMetrics)
            {
                switch (optic)
                {
                    case OpticType.RedDotHolo:
                        // Focus through the reticle onto forward barrel/target so close optic bezel/housing
                        // melts into semi-transparent MW2019 bokeh while parallax reticle (Z=4..7m) stays 100% sharp.
                        baseFocus = Lerp(p85Z, p95Z, 0.65f);
                        break;

                    case OpticType.ScopePiP:
                        // Blur eyepiece/ocular rim near eye while PiP lens (QUEUE=Transparent) stays razor sharp.
                        baseFocus = Lerp(p50Z, p85Z, 0.55f);
                        break;

                    case OpticType.IronSight:
                    default:
                        // Lock onto front sight post: if center sightline depth falls cleanly in the forward half
                        // of the weapon (front sight post), blend toward it; otherwise lock to P85 (front sight zone).
                        float frontZone = Lerp(p85Z, p95Z, 0.30f);
                        if (aimBlend > 0.35f && centerSightZ > safeMin + span * 0.45f && centerSightZ <= safeMax)
                        {
                            baseFocus = Lerp(frontZone, centerSightZ, 0.45f);
                        }
                        else
                        {
                            baseFocus = frontZone;
                        }
                        break;
                }
            }
            else
            {
                baseFocus = safeMin + span * 0.85f;
            }

            focusZ = Clamp(baseFocus + focusBiasMeters + perWeaponOffsetMeters, safeMin + 0.10f, 1.65f);

            // Weapon-length normalization (calibrated against real 1911/Glock43X ~0.21-0.46m vs MW19 M4/AK ~0.75-0.95m):
            // Ensures a compact pistol's rear sight achieves smooth MW2019 bokeh without blurring its front sight,
            // while a long rifle doesn't over-blur its middle handguard.
            float effectiveSpan = Clamp(focusZ - safeMin, 0.12f, 0.85f);
            const float ReferenceRifleSpan = 0.50f;
            float lengthComp = Clamp((float)Math.Pow(ReferenceRifleSpan / effectiveSpan, 0.35), 0.72f, 1.45f);
            normalizedSlope = Clamp(baseSlope * lengthComp, 1.0f, 80.0f);
        }

        public static OpticType ClassifyOptic(
            bool hasWeapon,
            bool hasScopeObject,
            bool showScopeObject,
            bool hasAlignedPipCamera,
            bool hasHoloOrRedDotOptic,
            float aimFov,
            float scopeFovThreshold)
        {
            if (!hasWeapon) return OpticType.None;
            if (hasAlignedPipCamera) return OpticType.ScopePiP;
            if (showScopeObject) return OpticType.Scope2DOverlay;
            if (hasScopeObject && aimFov > 0.1f && aimFov <= scopeFovThreshold) return OpticType.Scope2DOverlay;
            if (aimFov > 0.1f && aimFov <= scopeFovThreshold) return OpticType.Magnified3D;
            if (hasHoloOrRedDotOptic) return OpticType.RedDotHolo;
            return OpticType.IronSight;
        }

        /// <summary>
        /// Coaxial sightline check so flipped-to-side magnifiers (e.g. AK-12 1P90) or canted backup optics
        /// never falsely trigger PiP outer-world blur when not actively aligned with the center crosshair.
        /// </summary>
        public static bool IsPipCameraAligned(
            float localX,
            float localY,
            float localZ,
            float forwardDot,
            float viewportX,
            float viewportY)
        {
            if (float.IsNaN(localX) || float.IsNaN(localY) || float.IsNaN(localZ) || float.IsNaN(forwardDot))
            {
                return false;
            }
            if (forwardDot < 0.94f) return false;
            if (localZ < -0.15f) return false;

            float lateralOffset = (float)Math.Sqrt(localX * localX + localY * localY);
            if (Math.Abs(localZ) < 0.08f)
            {
                return lateralOffset <= 0.045f;
            }

            if (lateralOffset > 0.06f) return false;
            float dx = viewportX - 0.5f;
            float dy = viewportY - 0.5f;
            return (dx * dx + dy * dy) <= (0.14f * 0.14f);
        }

        public static DofTargetState EvaluateTargets(in DofFrameInput input, in MWDofProfile cfg)
        {
            var res = new DofTargetState
            {
                State = DofVisualState.Disabled,
                WorldActive = false,
                WorldFocusDistance = Clamp(input.TrackedWorldDistance, cfg.MinFocusHip, cfg.MaxFocusDistance),
                WorldAperture = OffAperture,
                WorldFocalLength = OffFocalLength,
                WorldStrength = 0f,
                ViewModelActive = false,
                ViewModelStrength = 0f,
                ViewModelMaxCoC = cfg.HipVmMaxCoC,
                ViewModelNearSlope = cfg.HipVmNearSlope,
                ViewModelCurvePower = cfg.AdsVmCurvePower
            };

            if (!input.Active)
            {
                return res;
            }

            float aimBlend = Clamp01(input.AimAmount);
            if (input.IsAiming && aimBlend < 0.01f)
            {
                aimBlend = 1f;
            }

            // Mounted weapon turret aiming uses World DoF only (no FP viewmodel camera)
            if (input.IsMountedWeapon)
            {
                res.State = DofVisualState.MountedTurret;
                bool useWorld = cfg.AdsWorldEnabled || cfg.ScopeWorldEnabled;
                if (useWorld && aimBlend > 0.05f)
                {
                    res.WorldActive = true;
                    res.WorldFocusDistance = Clamp(input.TrackedWorldDistance, cfg.MinFocusAds, cfg.MaxFocusDistance);
                    res.WorldAperture = cfg.AdsWorldEnabled ? cfg.AdsWorldAperture : cfg.ScopeWorldAperture;
                    res.WorldFocalLength = cfg.AdsWorldEnabled ? cfg.AdsWorldFocalLength : cfg.ScopeWorldFocalLength;
                    res.WorldStrength = (cfg.AdsWorldEnabled ? cfg.AdsWorldStrength : cfg.ScopeWorldStrength) * aimBlend;
                }
                return res;
            }

            // Base Hip-Fire targets
            float hipFocus = Clamp(input.TrackedWorldDistance, cfg.MinFocusHip, cfg.MaxFocusDistance);
            float hipWorldStr = cfg.HipWorldEnabled ? Clamp01(cfg.HipWorldStrength) : 0f;
            float hipWorldAp = cfg.HipWorldAperture;
            float hipWorldFl = cfg.HipWorldFocalLength;

            bool canUseVm = input.HasWeapon && !input.IsWeaponHidden;
            float hipVmStr = (canUseVm && cfg.HipViewModelEnabled) ? Clamp01(cfg.HipVmStrength) : 0f;

            // 1. Reload DoF: matches Hip-Fire (holding weapon) by default, unless legacy ReloadWorldBlurEnabled is explicitly enabled.
            if (input.HasWeapon && input.IsReloading && aimBlend < 0.25f)
            {
                res.State = DofVisualState.Reloading;
                if (cfg.ReloadWorldBlurEnabled)
                {
                    res.WorldActive = cfg.ReloadStrength > 0.001f;
                    res.WorldFocusDistance = Clamp(cfg.ReloadFocusDistance, 0.25f, cfg.MaxFocusDistance);
                    res.WorldAperture = cfg.ReloadAperture;
                    res.WorldFocalLength = cfg.ReloadFocalLength;
                    res.WorldStrength = Clamp01(cfg.ReloadStrength);
                    // Keep weapon crisp during legacy reload background bokeh
                    res.ViewModelActive = false;
                    res.ViewModelStrength = 0f;
                }
                else
                {
                    res.WorldActive = hipWorldStr > 0.001f;
                    res.WorldFocusDistance = hipFocus;
                    res.WorldAperture = hipWorldAp;
                    res.WorldFocalLength = hipWorldFl;
                    res.WorldStrength = hipWorldStr;

                    res.ViewModelActive = hipVmStr > 0.001f;
                    res.ViewModelStrength = hipVmStr;
                    res.ViewModelMaxCoC = cfg.HipVmMaxCoC;
                    res.ViewModelNearSlope = cfg.HipVmNearSlope;
                    res.ViewModelCurvePower = cfg.AdsVmCurvePower;
                }
                return res;
            }

            if (aimBlend <= 0.001f)
            {
                res.State = DofVisualState.HipFire;
                res.WorldActive = hipWorldStr > 0.001f;
                res.WorldFocusDistance = hipFocus;
                res.WorldAperture = hipWorldAp;
                res.WorldFocalLength = hipWorldFl;
                res.WorldStrength = hipWorldStr;

                res.ViewModelActive = hipVmStr > 0.001f;
                res.ViewModelStrength = hipVmStr;
                res.ViewModelMaxCoC = cfg.HipVmMaxCoC;
                res.ViewModelNearSlope = cfg.HipVmNearSlope;
                res.ViewModelCurvePower = cfg.AdsVmCurvePower;
                return res;
            }

            // ADS target evaluation by optic type
            float adsFocus = Clamp(input.TrackedWorldDistance, cfg.MinFocusAds, cfg.MaxFocusDistance);
            float adsWorldStr = 0f;
            float adsWorldAp = cfg.AdsWorldAperture;
            float adsWorldFl = cfg.AdsWorldFocalLength;
            float adsVmStr = 0f;
            float adsVmMaxCoc = cfg.AdsVmMaxCoC;
            float adsVmSlope = cfg.AdsVmNearSlope;
            DofVisualState adsState;

            switch (input.Optic)
            {
                case OpticType.ScopePiP:
                    adsState = DofVisualState.AdsScopePiP;
                    if (cfg.PipOuterBlurEnabled)
                    {
                        adsFocus = Clamp(cfg.PipOuterFocusDistance, 0.25f, cfg.MaxFocusDistance);
                        adsWorldAp = cfg.PipOuterAperture;
                        adsWorldFl = cfg.PipOuterFocalLength;
                        adsWorldStr = Clamp01(cfg.PipOuterStrength);
                    }
                    else if (cfg.ScopeWorldEnabled)
                    {
                        adsWorldAp = cfg.ScopeWorldAperture;
                        adsWorldFl = cfg.ScopeWorldFocalLength;
                        adsWorldStr = Clamp01(cfg.ScopeWorldStrength);
                    }
                    // Keep scope eyepiece rim blur gentle (~30% strength, <= 6px) so the rim softens
                    // subtly like MW2019 without bleeding inward over the razor-sharp PiP scope lens!
                    adsVmStr = (canUseVm && cfg.AdsViewModelEnabled && cfg.PipScopeRimVmBlur)
                        ? Clamp01(cfg.AdsVmStrength * 0.30f)
                        : 0f;
                    adsVmMaxCoc = Math.Min(cfg.AdsVmMaxCoC, 6.5f);
                    adsVmSlope = cfg.AdsVmNearSlope * 0.55f;
                    break;

                case OpticType.Scope2DOverlay:
                    adsState = DofVisualState.AdsScope2D;
                    if (cfg.ScopeWorldEnabled)
                    {
                        adsWorldAp = cfg.ScopeWorldAperture;
                        adsWorldFl = cfg.ScopeWorldFocalLength;
                        adsWorldStr = Clamp01(cfg.ScopeWorldStrength);
                    }
                    adsVmStr = 0f; // 2D overlay hides the 3D viewmodel
                    break;

                case OpticType.Magnified3D:
                    adsState = DofVisualState.AdsMagnified3D;
                    if (cfg.ScopeWorldEnabled)
                    {
                        adsWorldAp = cfg.ScopeWorldAperture;
                        adsWorldFl = cfg.ScopeWorldFocalLength;
                        adsWorldStr = Clamp01(cfg.ScopeWorldStrength);
                    }
                    adsVmStr = (canUseVm && cfg.AdsViewModelEnabled) ? Clamp01(cfg.AdsVmStrength * 0.70f) : 0f;
                    break;

                case OpticType.RedDotHolo:
                    adsState = DofVisualState.AdsRedDotHolo;
                    if (cfg.AdsWorldEnabled)
                    {
                        adsWorldAp = cfg.AdsWorldAperture;
                        adsWorldFl = cfg.AdsWorldFocalLength;
                        adsWorldStr = Clamp01(cfg.AdsWorldStrength);
                    }
                    adsVmStr = (canUseVm && cfg.AdsViewModelEnabled) ? Clamp01(cfg.AdsVmStrength) : 0f;
                    break;

                case OpticType.IronSight:
                default:
                    adsState = DofVisualState.AdsIronSight;
                    if (cfg.AdsWorldEnabled)
                    {
                        adsWorldAp = cfg.AdsWorldAperture;
                        adsWorldFl = cfg.AdsWorldFocalLength;
                        adsWorldStr = Clamp01(cfg.AdsWorldStrength);
                    }
                    adsVmStr = (canUseVm && cfg.AdsViewModelEnabled) ? Clamp01(cfg.AdsVmStrength) : 0f;
                    break;
            }

            // Smoothstep ADS curve matches MW2019's snappy-yet-filmic optic pull-in
            float t = aimBlend * aimBlend * (3f - 2f * aimBlend);

            res.State = aimBlend > 0.15f ? adsState : DofVisualState.HipFire;
            res.WorldFocusDistance = Lerp(hipFocus, adsFocus, t);
            res.WorldStrength = Lerp(hipWorldStr, adsWorldStr, t);
            if (hipWorldStr <= 0.001f && adsWorldStr > 0.001f)
            {
                res.WorldAperture = adsWorldAp;
                res.WorldFocalLength = adsWorldFl;
            }
            else if (adsWorldStr <= 0.001f && hipWorldStr > 0.001f)
            {
                res.WorldAperture = hipWorldAp;
                res.WorldFocalLength = hipWorldFl;
            }
            else
            {
                res.WorldAperture = Lerp(hipWorldAp, adsWorldAp, t);
                res.WorldFocalLength = Lerp(hipWorldFl, adsWorldFl, t);
            }
            res.WorldActive = res.WorldStrength > 0.002f;

            res.ViewModelStrength = Lerp(hipVmStr, adsVmStr, t);
            res.ViewModelMaxCoC = Lerp(cfg.HipVmMaxCoC, adsVmMaxCoc, t);
            res.ViewModelNearSlope = Lerp(cfg.HipVmNearSlope, adsVmSlope, t);
            res.ViewModelCurvePower = cfg.AdsVmCurvePower;
            res.ViewModelActive = canUseVm && res.ViewModelStrength > 0.002f;
            return res;
        }

        public static DofSmoothedState StepSmoothing(
            in DofSmoothedState cur,
            in DofTargetState tgt,
            float targetVmFocusZ,
            float targetVmMinZ,
            float targetVmMaxZ,
            float focusSpeed,
            float paramSpeed,
            float dt)
        {
            return new DofSmoothedState
            {
                WorldFocusDistance = ExpDampLogDistance(cur.WorldFocusDistance, tgt.WorldFocusDistance, focusSpeed, dt),
                WorldAperture = ExpDamp(cur.WorldAperture, tgt.WorldAperture, paramSpeed, dt),
                WorldFocalLength = ExpDamp(cur.WorldFocalLength, tgt.WorldFocalLength, paramSpeed, dt),
                WorldStrength = ExpDamp(cur.WorldStrength, tgt.WorldStrength, paramSpeed, dt),

                ViewModelStrength = ExpDamp(cur.ViewModelStrength, tgt.ViewModelStrength, paramSpeed, dt),
                ViewModelMaxCoC = ExpDamp(cur.ViewModelMaxCoC, tgt.ViewModelMaxCoC, paramSpeed, dt),
                ViewModelNearSlope = ExpDamp(cur.ViewModelNearSlope, tgt.ViewModelNearSlope, paramSpeed, dt),
                ViewModelCurvePower = ExpDamp(cur.ViewModelCurvePower, tgt.ViewModelCurvePower, paramSpeed, dt),
                ViewModelFocusZ = ExpDamp(cur.ViewModelFocusZ, targetVmFocusZ, 12f, dt),
                ViewModelMinZ = ExpDamp(cur.ViewModelMinZ, targetVmMinZ, 12f, dt),
                ViewModelMaxZ = ExpDamp(cur.ViewModelMaxZ, targetVmMaxZ, 12f, dt)
            };
        }
    }
}
