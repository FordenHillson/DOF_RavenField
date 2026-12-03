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

            // 5c. Tactical MP Reload: World Bokeh ON, ViewModel OFF (gun stays crisp!)
            var tReload = OpticalModel.EvaluateTargets(new DofFrameInput
            {
                Active = true, HasWeapon = true, IsReloading = true, AimAmount = 0f,
                Optic = OpticType.IronSight, TrackedWorldDistance = 30f
            }, tac);
            Assert(tReload.State == DofVisualState.Reloading && tReload.WorldActive && !tReload.ViewModelActive,
                "Tactical/MP Reload enables World Bokeh while keeping reloading weapon razor sharp");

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

            Console.WriteLine($"Results: {_passed} passed, {_failed} failed.");
            return _failed == 0 ? 0 : 1;
        }
    }
}
