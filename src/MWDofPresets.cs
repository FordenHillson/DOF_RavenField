namespace MWDoF
{
    public static class MWDofPresets
    {
        public static MWDofProfile GetPreset(DofPreset preset)
        {
            switch (preset)
            {
                case DofPreset.MW2019Campaign:
                    // Authentic MW2019 Campaign / Cinematic:
                    // Full dual pipeline — creamy ViewModel rear-sight/bezel semi-transparent bokeh +
                    // Dynamic World Auto-Focus + PiP Peripheral Scope Blur + Reload Background Bokeh +
                    // subtle Cat's-Eye optical vignetting & specular highlight preservation.
                    return new MWDofProfile
                    {
                        FocusSpeed = 8.5f,
                        MinFocusHip = 0.9f,
                        MinFocusAds = 0.45f,
                        MaxFocusDistance = 350f,
                        DeadzonePercent = 0.025f,
                        ScopeFovThreshold = 30f,

                        AdsViewModelEnabled = true,
                        AdsVmStrength = 1.0f,
                        AdsVmMaxCoC = 20.0f,
                        AdsVmNearSlope = 15.0f,
                        AdsVmFocusBias = 0.02f,
                        AdsVmCurvePower = 1.15f,

                        HipViewModelEnabled = true,
                        HipVmStrength = 0.65f,
                        HipVmMaxCoC = 11.0f,
                        HipVmNearSlope = 8.5f,

                        HipWorldEnabled = true,
                        HipWorldAperture = 2.8f,
                        HipWorldFocalLength = 46f,
                        HipWorldStrength = 0.70f,

                        AdsWorldEnabled = true,
                        AdsWorldAperture = 2.0f,
                        AdsWorldFocalLength = 58f,
                        AdsWorldStrength = 0.85f,

                        PipOuterBlurEnabled = true,
                        PipOuterFocusDistance = 1.25f,
                        PipOuterAperture = 1.4f,
                        PipOuterFocalLength = 85f,
                        PipOuterStrength = 1.0f,
                        PipScopeRimVmBlur = true,

                        ScopeWorldEnabled = true,
                        ScopeWorldAperture = 2.8f,
                        ScopeWorldFocalLength = 55f,
                        ScopeWorldStrength = 0.75f,

                        ReloadWorldBlurEnabled = false,
                        ReloadFocusDistance = 1.05f,
                        ReloadAperture = 1.6f,
                        ReloadFocalLength = 78f,
                        ReloadStrength = 0.95f,

                        WorldMaxNearCoC = 18.0f,
                        WorldMaxFarCoC = 20.0f,
                        FocusDeadband = 0.06f,
                        BladeCount = 7.0f,
                        BladeCurvature = 0.65f,
                        CatsEyeStrength = 0.38f,
                        ChromaticFringing = 0.12f,
                        KarisWeight = 0.85f,
                        HighlightBoost = 0.65f,
                        BokehAlphaGain = 1.12f
                    };

                case DofPreset.SubtleTactical:
                    // Competitive-friendly subtle MW2019 polish:
                    // Gentle rear-sight softness on ADS, light PiP outer blur, ultra-clean circular bokeh.
                    return new MWDofProfile
                    {
                        FocusSpeed = 12.0f,
                        MinFocusHip = 1.5f,
                        MinFocusAds = 0.6f,
                        MaxFocusDistance = 300f,
                        DeadzonePercent = 0.035f,
                        ScopeFovThreshold = 30f,

                        AdsViewModelEnabled = true,
                        AdsVmStrength = 0.75f,
                        AdsVmMaxCoC = 12.0f,
                        AdsVmNearSlope = 9.5f,
                        AdsVmFocusBias = 0.0f,
                        AdsVmCurvePower = 1.25f,

                        HipViewModelEnabled = true,
                        HipVmStrength = 0.35f,
                        HipVmMaxCoC = 6.5f,
                        HipVmNearSlope = 5.5f,

                        HipWorldEnabled = false,
                        HipWorldAperture = 4.0f,
                        HipWorldFocalLength = 42f,
                        HipWorldStrength = 0.55f,

                        AdsWorldEnabled = false,
                        AdsWorldAperture = 3.2f,
                        AdsWorldFocalLength = 50f,
                        AdsWorldStrength = 0.65f,

                        PipOuterBlurEnabled = true,
                        PipOuterFocusDistance = 1.5f,
                        PipOuterAperture = 2.0f,
                        PipOuterFocalLength = 72f,
                        PipOuterStrength = 0.80f,
                        PipScopeRimVmBlur = true,

                        ScopeWorldEnabled = false,
                        ScopeWorldAperture = 4.0f,
                        ScopeWorldFocalLength = 50f,
                        ScopeWorldStrength = 0.60f,

                        ReloadWorldBlurEnabled = false,
                        ReloadFocusDistance = 1.2f,
                        ReloadAperture = 2.2f,
                        ReloadFocalLength = 68f,
                        ReloadStrength = 0.75f,

                        WorldMaxNearCoC = 14.0f,
                        WorldMaxFarCoC = 15.0f,
                        FocusDeadband = 0.08f,
                        BladeCount = 0.0f,
                        BladeCurvature = 1.0f,
                        CatsEyeStrength = 0.18f,
                        ChromaticFringing = 0.0f,
                        KarisWeight = 0.90f,
                        HighlightBoost = 0.45f,
                        BokehAlphaGain = 1.05f
                    };

                case DofPreset.MW2019TacticalMP:
                default:
                    // Default Authentic MW2019 Multiplayer / Tactical:
                    // - Signature MW2019 ADS ViewModel semi-transparent rear-sight / optic-bezel bokeh
                    // - Subtle Hip-Fire near-receiver softness
                    // - Crisp 100% sharp World during regular Hip/ADS gunfights
                    // - 3D PiP Scope Peripheral Outer-World Circular Bokeh (lens 100% sharp!)
                    // - Reload matches Hip-Fire blur by default (with optional legacy background bokeh)
                    // - Authentic IW8 Circular Bokeh + Karis Anti-Flicker + subtle Cat's-Eye vignetting
                    return new MWDofProfile
                    {
                        FocusSpeed = 10.5f,
                        MinFocusHip = 1.0f,
                        MinFocusAds = 0.5f,
                        MaxFocusDistance = 350f,
                        DeadzonePercent = 0.025f,
                        ScopeFovThreshold = 30f,

                        AdsViewModelEnabled = true,
                        AdsVmStrength = 1.0f,
                        AdsVmMaxCoC = 18.0f,
                        AdsVmNearSlope = 13.5f,
                        AdsVmFocusBias = 0.015f,
                        AdsVmCurvePower = 1.18f,

                        HipViewModelEnabled = true,
                        HipVmStrength = 0.45f,
                        HipVmMaxCoC = 6.5f,
                        HipVmNearSlope = 5.0f,

                        HipWorldEnabled = false,
                        HipWorldAperture = 2.8f,
                        HipWorldFocalLength = 46f,
                        HipWorldStrength = 0.70f,

                        AdsWorldEnabled = false,
                        AdsWorldAperture = 2.0f,
                        AdsWorldFocalLength = 58f,
                        AdsWorldStrength = 0.85f,

                        PipOuterBlurEnabled = true,
                        PipOuterFocusDistance = 1.3f,
                        PipOuterAperture = 1.4f,
                        PipOuterFocalLength = 85f,
                        PipOuterStrength = 1.0f,
                        PipScopeRimVmBlur = true,

                        ScopeWorldEnabled = false,
                        ScopeWorldAperture = 2.8f,
                        ScopeWorldFocalLength = 55f,
                        ScopeWorldStrength = 0.75f,

                        ReloadWorldBlurEnabled = false,
                        ReloadFocusDistance = 1.1f,
                        ReloadAperture = 1.6f,
                        ReloadFocalLength = 76f,
                        ReloadStrength = 0.90f,

                        WorldMaxNearCoC = 16.0f,
                        WorldMaxFarCoC = 18.0f,
                        FocusDeadband = 0.06f,
                        BladeCount = 7.0f,
                        BladeCurvature = 0.72f,
                        CatsEyeStrength = 0.28f,
                        ChromaticFringing = 0.06f,
                        KarisWeight = 0.88f,
                        HighlightBoost = 0.55f,
                        BokehAlphaGain = 1.10f
                    };
            }
        }
    }
}
