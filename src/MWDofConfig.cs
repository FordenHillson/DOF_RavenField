using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using BepInEx.Configuration;
using UnityEngine;

namespace MWDoF
{
    public sealed class MWDofConfig
    {
        private readonly ConfigFile _file;
        private readonly Dictionary<string, float> _weaponFocusOffsets = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);

        // General
        public ConfigEntry<bool> Enabled { get; }
        public ConfigEntry<DofPreset> ActivePreset { get; }
        public ConfigEntry<QualityTier> Quality { get; }
        public ConfigEntry<KeyCode> MenuHotkey { get; }
        public ConfigEntry<KeyCode> ToggleModifier { get; }

        // Context gating (per user design agreement)
        public ConfigEntry<bool> EnableInVehicleCockpit { get; }
        public ConfigEntry<bool> EnableMountedWeaponAds { get; }
        public ConfigEntry<bool> EnableWithNightVision { get; }

        // ViewModel ADS & Hip
        public ConfigEntry<bool> AdsViewModelEnabled { get; }
        public ConfigEntry<float> AdsVmStrength { get; }
        public ConfigEntry<float> AdsVmMaxCoC { get; }
        public ConfigEntry<float> AdsVmNearSlope { get; }
        public ConfigEntry<float> AdsVmFocusBias { get; }
        public ConfigEntry<float> AdsVmCurvePower { get; }

        public ConfigEntry<bool> HipViewModelEnabled { get; }
        public ConfigEntry<float> HipVmStrength { get; }
        public ConfigEntry<float> HipVmMaxCoC { get; }
        public ConfigEntry<float> HipVmNearSlope { get; }

        // World Dynamic Auto-Focus
        public ConfigEntry<float> FocusSpeed { get; }
        public ConfigEntry<float> MinFocusHip { get; }
        public ConfigEntry<float> MinFocusAds { get; }
        public ConfigEntry<float> MaxFocusDistance { get; }
        public ConfigEntry<float> DeadzonePercent { get; }
        public ConfigEntry<float> ScopeFovThreshold { get; }

        public ConfigEntry<bool> HipWorldEnabled { get; }
        public ConfigEntry<float> HipWorldAperture { get; }
        public ConfigEntry<float> HipWorldFocalLength { get; }
        public ConfigEntry<float> HipWorldStrength { get; }

        public ConfigEntry<bool> AdsWorldEnabled { get; }
        public ConfigEntry<float> AdsWorldAperture { get; }
        public ConfigEntry<float> AdsWorldFocalLength { get; }
        public ConfigEntry<float> AdsWorldStrength { get; }

        // Scopes & Reload
        public ConfigEntry<bool> PipOuterBlurEnabled { get; }
        public ConfigEntry<float> PipOuterFocusDistance { get; }
        public ConfigEntry<float> PipOuterAperture { get; }
        public ConfigEntry<float> PipOuterFocalLength { get; }
        public ConfigEntry<float> PipOuterStrength { get; }
        public ConfigEntry<bool> PipScopeRimVmBlur { get; }

        public ConfigEntry<bool> ScopeWorldEnabled { get; }
        public ConfigEntry<float> ScopeWorldAperture { get; }
        public ConfigEntry<float> ScopeWorldFocalLength { get; }
        public ConfigEntry<float> ScopeWorldStrength { get; }

        public ConfigEntry<bool> ReloadWorldBlurEnabled { get; }
        public ConfigEntry<float> ReloadFocusDistance { get; }
        public ConfigEntry<float> ReloadAperture { get; }
        public ConfigEntry<float> ReloadFocalLength { get; }
        public ConfigEntry<float> ReloadStrength { get; }

        // IW8 Optics & Bokeh
        public ConfigEntry<float> WorldMaxNearCoC { get; }
        public ConfigEntry<float> WorldMaxFarCoC { get; }
        public ConfigEntry<float> FocusDeadband { get; }
        public ConfigEntry<float> BladeCount { get; }
        public ConfigEntry<float> BladeCurvature { get; }
        public ConfigEntry<float> CatsEyeStrength { get; }
        public ConfigEntry<float> ChromaticFringing { get; }
        public ConfigEntry<float> KarisWeight { get; }
        public ConfigEntry<float> HighlightBoost { get; }
        public ConfigEntry<float> BokehAlphaGain { get; }

        // Debug & Per-weapon overrides
        public ConfigEntry<DebugVisualizerMode> DebugMode { get; }
        public ConfigEntry<float> DebugSplitPosition { get; }
        public ConfigEntry<string> PerWeaponOffsetsSerialized { get; }

        public MWDofConfig(ConfigFile file)
        {
            _file = file;
            MWDofProfile d = MWDofPresets.GetPreset(DofPreset.MW2019TacticalMP);

            Enabled = file.Bind("01_General", "Enabled", true, "Master toggle for MW2019 Depth of Field.");
            ActivePreset = file.Bind("01_General", "ActivePreset", DofPreset.MW2019TacticalMP, "Active MW2019 DoF preset.");
            Quality = file.Bind("01_General", "QualityTier", QualityTier.Medium, "Bokeh ring quality tier (Low=19, Medium=37, High=61, Ultra=91 taps).");
            MenuHotkey = file.Bind("01_General", "MenuHotkey", KeyCode.F11, "Hotkey to toggle the MWDoF configuration menu.");
            ToggleModifier = file.Bind("01_General", "ToggleModifier", KeyCode.LeftShift, "Hold this modifier + MenuHotkey to quickly toggle DoF ON/OFF.");

            EnableInVehicleCockpit = file.Bind("01_General", "EnableInVehicleCockpit", false, "Enable DoF while driving or riding inside a vehicle cockpit.");
            EnableMountedWeaponAds = file.Bind("01_General", "EnableMountedWeaponAds", true, "Enable World DoF while aiming mounted turrets.");
            EnableWithNightVision = file.Bind("01_General", "EnableWithNightVision", true, "Allow DoF to remain active while Night Vision Goggles (NVG) are enabled.");

            AdsViewModelEnabled = file.Bind("02_ViewModel", "AdsViewModelEnabled", d.AdsViewModelEnabled, "Enable MW2019 near-field semi-transparent bokeh on weapon during ADS.");
            AdsVmStrength = file.Bind("02_ViewModel", "AdsVmStrength", d.AdsVmStrength, new ConfigDescription("ADS ViewModel blur strength.", new AcceptableValueRange<float>(0f, 1f)));
            AdsVmMaxCoC = file.Bind("02_ViewModel", "AdsVmMaxCoC", d.AdsVmMaxCoC, new ConfigDescription("Max ADS ViewModel blur radius in 1080p pixels.", new AcceptableValueRange<float>(2f, 36f)));
            AdsVmNearSlope = file.Bind("02_ViewModel", "AdsVmNearSlope", d.AdsVmNearSlope, new ConfigDescription("ADS ViewModel near-field optical ramp slope.", new AcceptableValueRange<float>(1f, 40f)));
            AdsVmFocusBias = file.Bind("02_ViewModel", "AdsVmFocusBias", d.AdsVmFocusBias, new ConfigDescription("Global offset (meters) added to calibrated ViewModel focus plane.", new AcceptableValueRange<float>(-0.25f, 0.35f)));
            AdsVmCurvePower = file.Bind("02_ViewModel", "AdsVmCurvePower", d.AdsVmCurvePower, new ConfigDescription("Near-field depth ramp curve exponent.", new AcceptableValueRange<float>(0.6f, 2.0f)));

            HipViewModelEnabled = file.Bind("02_ViewModel", "HipViewModelEnabled", d.HipViewModelEnabled, "Enable subtle near-receiver ViewModel blur during hip-fire.");
            HipVmStrength = file.Bind("02_ViewModel", "HipVmStrength", d.HipVmStrength, new ConfigDescription("Hip-fire ViewModel blur strength.", new AcceptableValueRange<float>(0f, 1f)));
            HipVmMaxCoC = file.Bind("02_ViewModel", "HipVmMaxCoC", d.HipVmMaxCoC, new ConfigDescription("Max hip-fire ViewModel blur radius (1080p px).", new AcceptableValueRange<float>(2f, 28f)));
            HipVmNearSlope = file.Bind("02_ViewModel", "HipVmNearSlope", d.HipVmNearSlope, new ConfigDescription("Hip-fire ViewModel near-field ramp slope.", new AcceptableValueRange<float>(1f, 30f)));

            FocusSpeed = file.Bind("03_WorldAutoFocus", "FocusSpeed", d.FocusSpeed, new ConfigDescription("Logarithmic rack-focus speed.", new AcceptableValueRange<float>(1f, 30f)));
            MinFocusHip = file.Bind("03_WorldAutoFocus", "MinFocusHip", d.MinFocusHip, new ConfigDescription("Minimum hip-fire focus distance (m).", new AcceptableValueRange<float>(0.3f, 5f)));
            MinFocusAds = file.Bind("03_WorldAutoFocus", "MinFocusAds", d.MinFocusAds, new ConfigDescription("Minimum ADS focus distance (m).", new AcceptableValueRange<float>(0.2f, 5f)));
            MaxFocusDistance = file.Bind("03_WorldAutoFocus", "MaxFocusDistance", d.MaxFocusDistance, new ConfigDescription("Maximum auto-focus distance / sky fallback (m).", new AcceptableValueRange<float>(50f, 1000f)));
            DeadzonePercent = file.Bind("03_WorldAutoFocus", "DeadzonePercent", d.DeadzonePercent, new ConfigDescription("Relative focus deadzone to prevent micro-jitter.", new AcceptableValueRange<float>(0f, 0.15f)));
            ScopeFovThreshold = file.Bind("03_WorldAutoFocus", "ScopeFovThreshold", d.ScopeFovThreshold, new ConfigDescription("Aim FOV threshold (deg) separating reflex/irons from magnified scopes.", new AcceptableValueRange<float>(15f, 50f)));

            HipWorldEnabled = file.Bind("03_WorldAutoFocus", "HipWorldEnabled", d.HipWorldEnabled, "Enable dynamic World DoF during hip-fire (MW2019 Campaign style).");
            HipWorldAperture = file.Bind("03_WorldAutoFocus", "HipWorldAperture", d.HipWorldAperture, new ConfigDescription("Hip-fire World aperture f-stop.", new AcceptableValueRange<float>(1.0f, 16f)));
            HipWorldFocalLength = file.Bind("03_WorldAutoFocus", "HipWorldFocalLength", d.HipWorldFocalLength, new ConfigDescription("Hip-fire World focal length (mm).", new AcceptableValueRange<float>(18f, 150f)));
            HipWorldStrength = file.Bind("03_WorldAutoFocus", "HipWorldStrength", d.HipWorldStrength, new ConfigDescription("Hip-fire World DoF strength.", new AcceptableValueRange<float>(0f, 1f)));

            AdsWorldEnabled = file.Bind("03_WorldAutoFocus", "AdsWorldEnabled", d.AdsWorldEnabled, "Enable dynamic World DoF while aiming ironsights / red dots.");
            AdsWorldAperture = file.Bind("03_WorldAutoFocus", "AdsWorldAperture", d.AdsWorldAperture, new ConfigDescription("ADS World aperture f-stop.", new AcceptableValueRange<float>(1.0f, 16f)));
            AdsWorldFocalLength = file.Bind("03_WorldAutoFocus", "AdsWorldFocalLength", d.AdsWorldFocalLength, new ConfigDescription("ADS World focal length (mm).", new AcceptableValueRange<float>(18f, 180f)));
            AdsWorldStrength = file.Bind("03_WorldAutoFocus", "AdsWorldStrength", d.AdsWorldStrength, new ConfigDescription("ADS World DoF strength.", new AcceptableValueRange<float>(0f, 1f)));

            PipOuterBlurEnabled = file.Bind("04_ScopesAndReload", "PipOuterBlurEnabled", d.PipOuterBlurEnabled, "Enable MW2019 peripheral outer-world circular bokeh around 3D PiP scopes.");
            PipOuterFocusDistance = file.Bind("04_ScopesAndReload", "PipOuterFocusDistance", d.PipOuterFocusDistance, new ConfigDescription("Focus plane for outer-world PiP blur (m).", new AcceptableValueRange<float>(0.3f, 5f)));
            PipOuterAperture = file.Bind("04_ScopesAndReload", "PipOuterAperture", d.PipOuterAperture, new ConfigDescription("PiP outer-world aperture f-stop.", new AcceptableValueRange<float>(0.8f, 11f)));
            PipOuterFocalLength = file.Bind("04_ScopesAndReload", "PipOuterFocalLength", d.PipOuterFocalLength, new ConfigDescription("PiP outer-world focal length (mm).", new AcceptableValueRange<float>(24f, 180f)));
            PipOuterStrength = file.Bind("04_ScopesAndReload", "PipOuterStrength", d.PipOuterStrength, new ConfigDescription("PiP outer-world blur strength.", new AcceptableValueRange<float>(0f, 1f)));
            PipScopeRimVmBlur = file.Bind("04_ScopesAndReload", "PipScopeRimVmBlur", d.PipScopeRimVmBlur, "Softly blur scope eyepiece rim while keeping PiP lens 100% sharp.");

            ScopeWorldEnabled = file.Bind("04_ScopesAndReload", "ScopeWorldEnabled", d.ScopeWorldEnabled, "Enable World DoF for magnified 2D / non-PiP scopes.");
            ScopeWorldAperture = file.Bind("04_ScopesAndReload", "ScopeWorldAperture", d.ScopeWorldAperture, new ConfigDescription("Magnified scope World aperture f-stop.", new AcceptableValueRange<float>(1.0f, 16f)));
            ScopeWorldFocalLength = file.Bind("04_ScopesAndReload", "ScopeWorldFocalLength", d.ScopeWorldFocalLength, new ConfigDescription("Magnified scope World focal length (mm).", new AcceptableValueRange<float>(20f, 180f)));
            ScopeWorldStrength = file.Bind("04_ScopesAndReload", "ScopeWorldStrength", d.ScopeWorldStrength, new ConfigDescription("Magnified scope World DoF strength.", new AcceptableValueRange<float>(0f, 1f)));

            ReloadWorldBlurEnabled = file.Bind("04_ScopesAndReload", "ReloadBackgroundBokeh", d.ReloadWorldBlurEnabled, "Legacy: rack-focus onto weapon and blur background during reload (OFF = blur identically to holding weapon / Hip-Fire).");
            ReloadFocusDistance = file.Bind("04_ScopesAndReload", "ReloadFocusDistance", d.ReloadFocusDistance, new ConfigDescription("Reload focus distance (m).", new AcceptableValueRange<float>(0.3f, 4f)));
            ReloadAperture = file.Bind("04_ScopesAndReload", "ReloadAperture", d.ReloadAperture, new ConfigDescription("Reload background aperture f-stop.", new AcceptableValueRange<float>(0.9f, 11f)));
            ReloadFocalLength = file.Bind("04_ScopesAndReload", "ReloadFocalLength", d.ReloadFocalLength, new ConfigDescription("Reload background focal length (mm).", new AcceptableValueRange<float>(24f, 150f)));
            ReloadStrength = file.Bind("04_ScopesAndReload", "ReloadStrength", d.ReloadStrength, new ConfigDescription("Reload background blur strength.", new AcceptableValueRange<float>(0f, 1f)));

            WorldMaxNearCoC = file.Bind("05_IW8Optics", "WorldMaxNearCoC", d.WorldMaxNearCoC, new ConfigDescription("Max World near-field bokeh radius (1080p px).", new AcceptableValueRange<float>(4f, 36f)));
            WorldMaxFarCoC = file.Bind("05_IW8Optics", "WorldMaxFarCoC", d.WorldMaxFarCoC, new ConfigDescription("Max World far-field bokeh radius (1080p px).", new AcceptableValueRange<float>(4f, 36f)));
            FocusDeadband = file.Bind("05_IW8Optics", "FocusDeadband", d.FocusDeadband, new ConfigDescription("Crisp in-focus deadband around focus plane.", new AcceptableValueRange<float>(0f, 0.25f)));
            BladeCount = file.Bind("05_IW8Optics", "BladeCount", d.BladeCount, new ConfigDescription("Aperture blades (0=Circle, 5..9=Polygonal).", new AcceptableValueRange<float>(0f, 9f)));
            BladeCurvature = file.Bind("05_IW8Optics", "BladeCurvature", d.BladeCurvature, new ConfigDescription("Blade curvature (0=Sharp polygon, 1=Circle).", new AcceptableValueRange<float>(0f, 1f)));
            CatsEyeStrength = file.Bind("05_IW8Optics", "CatsEyeStrength", d.CatsEyeStrength, new ConfigDescription("Optical Cat's-Eye vignetting near screen edges.", new AcceptableValueRange<float>(0f, 1f)));
            ChromaticFringing = file.Bind("05_IW8Optics", "ChromaticFringing", d.ChromaticFringing, new ConfigDescription("Subtle longitudinal bokeh chromatic fringing.", new AcceptableValueRange<float>(0f, 1f)));
            KarisWeight = file.Bind("05_IW8Optics", "KarisWeight", d.KarisWeight, new ConfigDescription("Karis average anti-flicker weight.", new AcceptableValueRange<float>(0f, 1f)));
            HighlightBoost = file.Bind("05_IW8Optics", "HighlightBoost", d.HighlightBoost, new ConfigDescription("HDR specular bokeh highlight preservation boost.", new AcceptableValueRange<float>(0f, 2f)));
            BokehAlphaGain = file.Bind("05_IW8Optics", "BokehAlphaGain", d.BokehAlphaGain, new ConfigDescription("Foreground semi-transparent alpha coverage gain.", new AcceptableValueRange<float>(0.6f, 1.6f)));

            DebugMode = file.Bind("06_Debug", "DebugVisualizerMode", DebugVisualizerMode.Final, "Debug visualization mode.");
            DebugSplitPosition = file.Bind("06_Debug", "DebugSplitPosition", 0.5f, new ConfigDescription("Split-screen X divider position (0..1).", new AcceptableValueRange<float>(0.05f, 0.95f)));
            PerWeaponOffsetsSerialized = file.Bind("06_Debug", "PerWeaponFocusOffsets", "", "Saved per-weapon ViewModel focus plane offsets (WeaponName=offset;...).");

            ParsePerWeaponOffsets();
        }

        public void ApplyPreset(DofPreset preset)
        {
            if (preset == DofPreset.Custom)
            {
                ActivePreset.Value = DofPreset.Custom;
                return;
            }

            MWDofProfile p = MWDofPresets.GetPreset(preset);
            ActivePreset.Value = preset;

            FocusSpeed.Value = p.FocusSpeed;
            MinFocusHip.Value = p.MinFocusHip;
            MinFocusAds.Value = p.MinFocusAds;
            MaxFocusDistance.Value = p.MaxFocusDistance;
            DeadzonePercent.Value = p.DeadzonePercent;
            ScopeFovThreshold.Value = p.ScopeFovThreshold;

            AdsViewModelEnabled.Value = p.AdsViewModelEnabled;
            AdsVmStrength.Value = p.AdsVmStrength;
            AdsVmMaxCoC.Value = p.AdsVmMaxCoC;
            AdsVmNearSlope.Value = p.AdsVmNearSlope;
            AdsVmFocusBias.Value = p.AdsVmFocusBias;
            AdsVmCurvePower.Value = p.AdsVmCurvePower;

            HipViewModelEnabled.Value = p.HipViewModelEnabled;
            HipVmStrength.Value = p.HipVmStrength;
            HipVmMaxCoC.Value = p.HipVmMaxCoC;
            HipVmNearSlope.Value = p.HipVmNearSlope;

            HipWorldEnabled.Value = p.HipWorldEnabled;
            HipWorldAperture.Value = p.HipWorldAperture;
            HipWorldFocalLength.Value = p.HipWorldFocalLength;
            HipWorldStrength.Value = p.HipWorldStrength;

            AdsWorldEnabled.Value = p.AdsWorldEnabled;
            AdsWorldAperture.Value = p.AdsWorldAperture;
            AdsWorldFocalLength.Value = p.AdsWorldFocalLength;
            AdsWorldStrength.Value = p.AdsWorldStrength;

            PipOuterBlurEnabled.Value = p.PipOuterBlurEnabled;
            PipOuterFocusDistance.Value = p.PipOuterFocusDistance;
            PipOuterAperture.Value = p.PipOuterAperture;
            PipOuterFocalLength.Value = p.PipOuterFocalLength;
            PipOuterStrength.Value = p.PipOuterStrength;
            PipScopeRimVmBlur.Value = p.PipScopeRimVmBlur;

            ScopeWorldEnabled.Value = p.ScopeWorldEnabled;
            ScopeWorldAperture.Value = p.ScopeWorldAperture;
            ScopeWorldFocalLength.Value = p.ScopeWorldFocalLength;
            ScopeWorldStrength.Value = p.ScopeWorldStrength;

            ReloadWorldBlurEnabled.Value = p.ReloadWorldBlurEnabled;
            ReloadFocusDistance.Value = p.ReloadFocusDistance;
            ReloadAperture.Value = p.ReloadAperture;
            ReloadFocalLength.Value = p.ReloadFocalLength;
            ReloadStrength.Value = p.ReloadStrength;

            WorldMaxNearCoC.Value = p.WorldMaxNearCoC;
            WorldMaxFarCoC.Value = p.WorldMaxFarCoC;
            FocusDeadband.Value = p.FocusDeadband;
            BladeCount.Value = p.BladeCount;
            BladeCurvature.Value = p.BladeCurvature;
            CatsEyeStrength.Value = p.CatsEyeStrength;
            ChromaticFringing.Value = p.ChromaticFringing;
            KarisWeight.Value = p.KarisWeight;
            HighlightBoost.Value = p.HighlightBoost;
            BokehAlphaGain.Value = p.BokehAlphaGain;

            Save();
        }

        public MWDofProfile ToProfile()
        {
            return new MWDofProfile
            {
                FocusSpeed = FocusSpeed.Value,
                MinFocusHip = MinFocusHip.Value,
                MinFocusAds = MinFocusAds.Value,
                MaxFocusDistance = MaxFocusDistance.Value,
                DeadzonePercent = DeadzonePercent.Value,
                ScopeFovThreshold = ScopeFovThreshold.Value,

                AdsViewModelEnabled = AdsViewModelEnabled.Value,
                AdsVmStrength = AdsVmStrength.Value,
                AdsVmMaxCoC = AdsVmMaxCoC.Value,
                AdsVmNearSlope = AdsVmNearSlope.Value,
                AdsVmFocusBias = AdsVmFocusBias.Value,
                AdsVmCurvePower = AdsVmCurvePower.Value,

                HipViewModelEnabled = HipViewModelEnabled.Value,
                HipVmStrength = HipVmStrength.Value,
                HipVmMaxCoC = HipVmMaxCoC.Value,
                HipVmNearSlope = HipVmNearSlope.Value,

                HipWorldEnabled = HipWorldEnabled.Value,
                HipWorldAperture = HipWorldAperture.Value,
                HipWorldFocalLength = HipWorldFocalLength.Value,
                HipWorldStrength = HipWorldStrength.Value,

                AdsWorldEnabled = AdsWorldEnabled.Value,
                AdsWorldAperture = AdsWorldAperture.Value,
                AdsWorldFocalLength = AdsWorldFocalLength.Value,
                AdsWorldStrength = AdsWorldStrength.Value,

                PipOuterBlurEnabled = PipOuterBlurEnabled.Value,
                PipOuterFocusDistance = PipOuterFocusDistance.Value,
                PipOuterAperture = PipOuterAperture.Value,
                PipOuterFocalLength = PipOuterFocalLength.Value,
                PipOuterStrength = PipOuterStrength.Value,
                PipScopeRimVmBlur = PipScopeRimVmBlur.Value,

                ScopeWorldEnabled = ScopeWorldEnabled.Value,
                ScopeWorldAperture = ScopeWorldAperture.Value,
                ScopeWorldFocalLength = ScopeWorldFocalLength.Value,
                ScopeWorldStrength = ScopeWorldStrength.Value,

                ReloadWorldBlurEnabled = ReloadWorldBlurEnabled.Value,
                ReloadFocusDistance = ReloadFocusDistance.Value,
                ReloadAperture = ReloadAperture.Value,
                ReloadFocalLength = ReloadFocalLength.Value,
                ReloadStrength = ReloadStrength.Value,

                WorldMaxNearCoC = WorldMaxNearCoC.Value,
                WorldMaxFarCoC = WorldMaxFarCoC.Value,
                FocusDeadband = FocusDeadband.Value,
                BladeCount = BladeCount.Value,
                BladeCurvature = BladeCurvature.Value,
                CatsEyeStrength = CatsEyeStrength.Value,
                ChromaticFringing = ChromaticFringing.Value,
                KarisWeight = KarisWeight.Value,
                HighlightBoost = HighlightBoost.Value,
                BokehAlphaGain = BokehAlphaGain.Value
            };
        }

        public float GetWeaponFocusOffset(string weaponName)
        {
            if (string.IsNullOrEmpty(weaponName)) return 0f;
            return _weaponFocusOffsets.TryGetValue(weaponName, out float val) ? val : 0f;
        }

        public void SetWeaponFocusOffset(string weaponName, float offsetMeters)
        {
            if (string.IsNullOrEmpty(weaponName)) return;
            float clamped = OpticalModel.Clamp(offsetMeters, -0.30f, 0.30f);
            if (Math.Abs(clamped) < 0.0005f)
            {
                _weaponFocusOffsets.Remove(weaponName);
            }
            else
            {
                _weaponFocusOffsets[weaponName] = clamped;
            }
            SerializePerWeaponOffsets();
        }

        private void ParsePerWeaponOffsets()
        {
            _weaponFocusOffsets.Clear();
            string raw = PerWeaponOffsetsSerialized.Value;
            if (string.IsNullOrEmpty(raw)) return;
            string[] pairs = raw.Split(';');
            for (int i = 0; i < pairs.Length; i++)
            {
                string p = pairs[i];
                int eq = p.IndexOf('=');
                if (eq <= 0 || eq >= p.Length - 1) continue;
                string key = p.Substring(0, eq).Trim();
                string valStr = p.Substring(eq + 1).Trim();
                if (float.TryParse(valStr, NumberStyles.Float, CultureInfo.InvariantCulture, out float v))
                {
                    _weaponFocusOffsets[key] = OpticalModel.Clamp(v, -0.30f, 0.30f);
                }
            }
        }

        private void SerializePerWeaponOffsets()
        {
            var sb = new StringBuilder();
            bool first = true;
            foreach (var kv in _weaponFocusOffsets)
            {
                if (!first) sb.Append(';');
                first = false;
                sb.Append(kv.Key.Replace(";", "").Replace("=", ""));
                sb.Append('=');
                sb.Append(kv.Value.ToString("F3", CultureInfo.InvariantCulture));
            }
            PerWeaponOffsetsSerialized.Value = sb.ToString();
        }

        public void MarkCustom()
        {
            if (ActivePreset.Value != DofPreset.Custom)
            {
                ActivePreset.Value = DofPreset.Custom;
            }
        }

        public void Save()
        {
            try { _file.Save(); } catch { }
        }
    }
}
