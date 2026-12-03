using System;
using System.Runtime.InteropServices;
using MWDoF;

namespace MWDoF.Tests
{
    internal static class Program
    {
        private static int _passed;
        private static int _failed;

        private static void Assert(bool cond, string name, string detail = "")
        {
            if (cond)
            {
                _passed++;
            }
            else
            {
                _failed++;
                Console.WriteLine($"FAIL: {name} {detail}");
            }
        }

        private static int Main()
        {
            Console.WriteLine("=== MWDoF OpticalModel & ABI Unit Tests ===");

            // 1. Exact ABI Struct Layout Size Alignment with C++ (mwdof_api.h) & HLSL (MWDoF_Common.hlsli)
            int paramsSize = Marshal.SizeOf<MWDoFParamsCPU>();
            Assert(paramsSize == 160, "MWDoFParamsCPU size == 160 bytes", $"(actual={paramsSize})");
            int metricsSize = Marshal.SizeOf<MWDoFVmDepthMetrics>();
            Assert(metricsSize == 48, "MWDoFVmDepthMetrics size == 48 bytes", $"(actual={metricsSize})");

            // 2. Physical Thin-Lens World CoC Scaling
            float coc50_f2 = OpticalModel.ComputeWorldCocScalePx(50f, 2.0f, 10f, 1.0f, 1080);
            float coc85_f14 = OpticalModel.ComputeWorldCocScalePx(85f, 1.4f, 10f, 1.0f, 1080);
            float coc50_f2_4k = OpticalModel.ComputeWorldCocScalePx(50f, 2.0f, 10f, 1.0f, 2160);
            float cocZero = OpticalModel.ComputeWorldCocScalePx(50f, 2.0f, 10f, 0.0f, 1080);
            Assert(coc50_f2 > 4f && coc50_f2 < 40f, "Thin-lens 50mm f/2 @10m CoC in realistic px range", $"(val={coc50_f2:F2})");
            Assert(coc85_f14 > coc50_f2 * 3.0f, "85mm f/1.4 produces significantly stronger bokeh than 50mm f/2");
            Assert(Math.Abs(coc50_f2_4k - coc50_f2 * 2f) < 0.01f, "CoC pixel scale scales linearly with vertical resolution");
            Assert(cocZero == 0f, "Zero strength produces zero CoC");

            // 3. ViewModel Calibration against REAL inspected Ravenfield Workshop weapons
            //    a) M1911 Remake (real gunZ = [0.20m .. 0.41m], short pistol!)
            OpticalModel.CalibrateViewModelOptics(
                hasGpuMetrics: true,
                minZ: 0.20f, p50Z: 0.30f, p85Z: 0.38f, p95Z: 0.40f, maxZ: 0.41f, centerSightZ: 0.39f,
                optic: OpticType.IronSight, aimBlend: 1f, baseSlope: 13.5f, focusBiasMeters: 0.015f, perWeaponOffsetMeters: 0f,
                out float m1911Focus, out float m1911Slope);
            Assert(m1911Focus >= 0.37f && m1911Focus <= 0.43f, "M1911 pistol iron sight focus locks to front sight", $"(focus={m1911Focus:F3})");
            Assert(m1911Slope > 13.5f, "Compact pistol receives short-weapon slope normalization", $"(slope={m1911Slope:F2})");

            //    b) MW19 M4 Iron Sight (real gunZ = [0.12m .. 0.755m])
            OpticalModel.CalibrateViewModelOptics(
                hasGpuMetrics: true,
                minZ: 0.12f, p50Z: 0.42f, p85Z: 0.67f, p95Z: 0.73f, maxZ: 0.755f, centerSightZ: 0.66f,
                optic: OpticType.IronSight, aimBlend: 1f, baseSlope: 13.5f, focusBiasMeters: 0.015f, perWeaponOffsetMeters: 0f,
                out float m4IronFocus, out float m4IronSlope);
            Assert(m4IronFocus >= 0.65f && m4IronFocus <= 0.74f, "MW19 M4 iron focus locks to front sight post", $"(focus={m4IronFocus:F3})");
            Assert(m4IronSlope >= 11f && m4IronSlope <= 15f, "MW19 M4 slope stays balanced", $"(slope={m4IronSlope:F2})");

            //    c) MW19 M4 Holo Sight (HUD/Portal + HUD/Additive at Z=7.25m filtered out!)
            OpticalModel.CalibrateViewModelOptics(
                hasGpuMetrics: true,
                minZ: 0.12f, p50Z: 0.40f, p85Z: 0.68f, p95Z: 0.74f, maxZ: 0.755f, centerSightZ: 0.31f,
                optic: OpticType.RedDotHolo, aimBlend: 1f, baseSlope: 13.5f, focusBiasMeters: 0.015f, perWeaponOffsetMeters: 0f,
                out float m4HoloFocus, out _);
            Assert(m4HoloFocus > 0.70f, "MW19 M4 Holo focuses past optic housing so housing at 0.31m melts softly", $"(focus={m4HoloFocus:F3})");

            //    d) Per-weapon offset applies cleanly
            OpticalModel.CalibrateViewModelOptics(
                hasGpuMetrics: true,
                minZ: 0.12f, p50Z: 0.42f, p85Z: 0.67f, p95Z: 0.73f, maxZ: 0.755f, centerSightZ: 0.66f,
                optic: OpticType.IronSight, aimBlend: 1f, baseSlope: 13.5f, focusBiasMeters: 0.015f, perWeaponOffsetMeters: 0.10f,
                out float m4OffsetFocus, out _);
            Assert(Math.Abs((m4OffsetFocus - m4IronFocus) - 0.10f) < 0.005f, "Per-weapon focus offset shifts focus plane accurately");

            // 4. Coaxial PiP Alignment (AK-12 1P90 folded magnifier vs aligned ACOG)
            Assert(OpticalModel.IsPipCameraAligned(0.01f, -0.01f, 0.38f, 0.999f, 0.50f, 0.50f), "Coaxial ACOG PiP camera detected");
            Assert(!OpticalModel.IsPipCameraAligned(0.11f, -0.04f, 0.38f, 0.999f, 0.68f, 0.46f), "Folded-to-side magnifier rejected");
            Assert(!OpticalModel.IsPipCameraAligned(0.01f, 0.01f, 0.38f, 0.70f, 0.50f, 0.50f), "Canted/angled camera rejected");

            // 5. State Machine Verification across MW2019 Presets
            MWDofProfile tac = MWDofPresets.GetPreset(DofPreset.MW2019TacticalMP);
            MWDofProfile camp = MWDofPresets.GetPreset(DofPreset.MW2019Campaign);

            // 5a. Tactical MP ADS Iron: ViewModel ON, World OFF
            var tAdsIron = OpticalModel.EvaluateTargets(new DofFrameInput
            {
                Active = true, HasWeapon = true, IsAiming = true, AimAmount = 1f,
                Optic = OpticType.IronSight, TrackedWorldDistance = 40f
            }, tac);
            Assert(tAdsIron.State == DofVisualState.AdsIronSight && tAdsIron.ViewModelActive && !tAdsIron.WorldActive,
                "Tactical/MP ADS Iron activates ViewModel DoF and keeps World 100% sharp");

            // 5b. Tactical MP ADS 3D PiP Scope: Outer World Blur ON + Eyepiece Rim Blur ON!
            var tAdsPip = OpticalModel.EvaluateTargets(new DofFrameInput
            {
                Active = true, HasWeapon = true, IsAiming = true, AimAmount = 1f,
                Optic = OpticType.ScopePiP, TrackedWorldDistance = 80f
            }, tac);
            Assert(tAdsPip.State == DofVisualState.AdsScopePiP && tAdsPip.WorldActive && tAdsPip.ViewModelActive,
                "Tactical/MP ADS PiP enables Peripheral Outer-World Blur and Eyepiece Rim Blur");

            // 5c. Tactical MP Reload: matches Hip-Fire blur by default (ViewModel Hip ON, World OFF!)
            var tHip = OpticalModel.EvaluateTargets(new DofFrameInput
            {
                Active = true, HasWeapon = true, IsReloading = false, AimAmount = 0f,
                Optic = OpticType.IronSight, TrackedWorldDistance = 30f
            }, tac);
            var tReload = OpticalModel.EvaluateTargets(new DofFrameInput
            {
                Active = true, HasWeapon = true, IsReloading = true, AimAmount = 0f,
                Optic = OpticType.IronSight, TrackedWorldDistance = 30f
            }, tac);
            Assert(tReload.State == DofVisualState.Reloading && !tReload.WorldActive && tReload.ViewModelActive &&
                   tReload.ViewModelStrength == tHip.ViewModelStrength &&
                   tReload.ViewModelMaxCoC == tHip.ViewModelMaxCoC &&
                   tReload.ViewModelNearSlope == tHip.ViewModelNearSlope,
                "Tactical/MP Reload matches Hip-Fire blur by default (ViewModel Hip ON, World OFF)");

            // 5c-2. Campaign Reload matches Campaign Hip-Fire (both Hip World & Hip ViewModel ON)
            var cHip = OpticalModel.EvaluateTargets(new DofFrameInput
            {
                Active = true, HasWeapon = true, IsReloading = false, AimAmount = 0f,
                Optic = OpticType.IronSight, TrackedWorldDistance = 30f
            }, camp);
            var cReload = OpticalModel.EvaluateTargets(new DofFrameInput
            {
                Active = true, HasWeapon = true, IsReloading = true, AimAmount = 0f,
                Optic = OpticType.IronSight, TrackedWorldDistance = 30f
            }, camp);
            Assert(cReload.State == DofVisualState.Reloading && cReload.WorldActive && cReload.ViewModelActive &&
                   cReload.WorldStrength == cHip.WorldStrength && cReload.ViewModelStrength == cHip.ViewModelStrength,
                "Campaign Reload matches Campaign Hip-Fire targets");

            // 5c-3. Explicit ReloadWorldBlurEnabled = true still activates legacy reload background bokeh
            MWDofProfile legacyReload = tac;
            legacyReload.ReloadWorldBlurEnabled = true;
            var tLegacyReload = OpticalModel.EvaluateTargets(new DofFrameInput
            {
                Active = true, HasWeapon = true, IsReloading = true, AimAmount = 0f,
                Optic = OpticType.IronSight, TrackedWorldDistance = 30f
            }, legacyReload);
            Assert(tLegacyReload.State == DofVisualState.Reloading && tLegacyReload.WorldActive && !tLegacyReload.ViewModelActive,
                "Explicit ReloadWorldBlurEnabled=true activates legacy reload background bokeh");

            // 5d. Campaign ADS RedDot: BOTH World Auto-Focus AND ViewModel Near-Field ON!
            var cAdsHolo = OpticalModel.EvaluateTargets(new DofFrameInput
            {
                Active = true, HasWeapon = true, IsAiming = true, AimAmount = 1f,
                Optic = OpticType.RedDotHolo, TrackedWorldDistance = 25f
            }, camp);
            Assert(cAdsHolo.State == DofVisualState.AdsRedDotHolo && cAdsHolo.WorldActive && cAdsHolo.ViewModelActive,
                "MW2019 Campaign ADS RedDot enables BOTH Dynamic World Auto-Focus and ViewModel Near-Field");

            // 6. Logarithmic Rack-Focus & Deadzone & NaN safety
            float d1 = OpticalModel.ExpDampLogDistance(2f, 20f, 10f, 0.05f);
            Assert(d1 > 2f && d1 < 20f, "Logarithmic rack-focus moves smoothly toward target");
            float dzHold = OpticalModel.ApplyDistanceDeadzone(20f, 20.3f, 0.03f);
            float dzMove = OpticalModel.ApplyDistanceDeadzone(20f, 22.0f, 0.03f);
            Assert(dzHold == 20f && dzMove == 22.0f, "Relative deadzone suppresses jitter while tracking real focus shifts");
            Assert(OpticalModel.Clamp(float.NaN, 1f, 10f) == 1f, "Clamp guards against NaN");

            // 7. Universal Optic Shader & Queue Promotion Classifier
            Assert(OpticShaderClassifier.ClassifyMaterial("Custom/ParallaxScope", "T34_Scope", "Render Texture", 2000, true, false, false)
                   == OpticMaterialKind.PromotedOpaquePipLens,
                "Custom/ParallaxScope at RQ=2000 with _RenderTexture promoted");
            Assert(OpticShaderClassifier.ClassifyMaterial("Custom/ParallaxScope", "Malcolm", "Lens", 2500, true, false, false)
                   == OpticMaterialKind.PromotedOpaquePipLens,
                "Custom/ParallaxScope at RQ=2500 promoted (<= 2500 boundary)");
            Assert(OpticShaderClassifier.ClassifyMaterial("Custom/LeMParallaxScope", "warner swasey", "Scope", 2000, true, false, false)
                   == OpticMaterialKind.PromotedOpaquePipLens,
                "Custom/LeMParallaxScope at RQ=2000 promoted");
            Assert(OpticShaderClassifier.ClassifyMaterial("Simon Mercuzot/Scope", "RPG28", "CS_LR4_GLASS", 0, true, false, false)
                   == OpticMaterialKind.PromotedOpaquePipLens,
                "Simon Mercuzot/Scope with customRQ=0 promoted so both zoom and reticle passes render");
            Assert(OpticShaderClassifier.ClassifyMaterial("Simon Mercuzot/Scope", "acog2", "Scope_Glass", 3000, true, false, false)
                   == OpticMaterialKind.NativeTransparent,
                "Simon Mercuzot/Scope at RQ=3000 stays NativeTransparent");
            Assert(OpticShaderClassifier.ClassifyMaterial("HUD/Portal", "HUD Glass 2", "Sight_glass", 3000, false, false, false)
                   == OpticMaterialKind.NativeTransparent,
                "HUD/Portal at RQ=3000 stays NativeTransparent");
            Assert(OpticShaderClassifier.ClassifyMaterial("HUD/Portal", "HUD Glass 2", "Sight_glass", 2000, false, false, false)
                   == OpticMaterialKind.PromotedOpaqueOpticShader,
                "HUD/Portal forced to RQ<=2500 gets promoted");
            Assert(OpticShaderClassifier.IsHoloOrRedDotMaterial("HUD/Additive", "Holo Sight2") &&
                   OpticShaderClassifier.IsHoloOrRedDotMaterial("HUD/Light", "KAR98 SCope material") &&
                   OpticShaderClassifier.IsHoloOrRedDotMaterial("Simon Mercuzot/RedDot", "HOLO 2", true),
                "Holo/RedDot detector covers HUD/Additive, HUD/Light, and Simon Mercuzot/RedDot");
            Assert(OpticShaderClassifier.ClassifyMaterial("Standard", "m16a4acogrec", "ACOG", 2450, false, false, false)
                   == OpticMaterialKind.PromotedOpaqueReticle,
                "Cutout Standard reticle m16a4acogrec (RQ=2450) promoted");
            Assert(OpticShaderClassifier.ClassifyMaterial("Standard", "T_RPG_28_Reticle 1", "28", 2000, false, false, false)
                   == OpticMaterialKind.PromotedOpaqueReticle,
                "Opaque Standard dedicated reticle T_RPG_28_Reticle promoted");
            Assert(OpticShaderClassifier.ClassifyMaterial("Standard", "LR4 BLACK", "RPG28_scope", 2000, false, true, false)
                   == OpticMaterialKind.OpaqueGunBody,
                "Body-shared metal scope tube NOT promoted (keeps MW2019 bokeh blur)");
            Assert(OpticShaderClassifier.ClassifyMaterial("Unlit/Color", "Scope_inside", "ACCU", 2000, false, false, false)
                   == OpticMaterialKind.OpaqueGunBody,
                "Opaque dark interior Scope_inside (Unlit/Color) NOT promoted");
            Assert(OpticShaderClassifier.ClassifyMaterial("Unlit/Color", "HUD_Red", "Dot", 2000, false, false, false)
                   == OpticMaterialKind.PromotedOpaqueReticle,
                "Opaque Unlit/Color HUD_Red dot promoted");
            Assert(OpticShaderClassifier.ClassifyMaterial("Custom/ParallaxScope", "ArmsReticle", "Arms", 2000, false, false, true)
                   == OpticMaterialKind.OpaqueGunBody,
                "Arms renderer never promoted");

            Console.WriteLine($"Results: {_passed} passed, {_failed} failed.");
            return _failed == 0 ? 0 : 1;
        }
    }
}
