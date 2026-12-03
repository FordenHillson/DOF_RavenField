using BepInEx.Configuration;
using UnityEngine;

namespace MWDoF
{
    public sealed class MWDofMenuUi : MonoBehaviour
    {
        private MWDofConfig _config;
        private MWDofController _controller;

        private bool _isOpen;
        private int _activeTab;
        private Rect _windowRect = new Rect(30f, 30f, 540f, 650f);
        private Vector2 _scrollPos;
        private bool _wasCursorVisible;
        private CursorLockMode _prevLockState;

        private static readonly string[] TabNames =
        {
            "ViewModel",
            "World",
            "Scopes/Reload",
            "IW8 Optics",
            "Debug/Shaders"
        };

        private static readonly string[] PresetLabels =
        {
            "MW2019 Tactical",
            "MW2019 Campaign",
            "Subtle",
            "Custom"
        };

        private static readonly string[] QualityLabels =
        {
            "Low (19)",
            "Med (37)",
            "High (61)",
            "Ultra (91)"
        };

        private static readonly string[] DebugModeLabels =
        {
            "Final",
            "Split",
            "CoC Heat",
            "VM Mask/Z",
            "Tile Grid"
        };

        private GUIStyle _headerStyle;
        private GUIStyle _sectionStyle;
        private GUIStyle _toastStyle;
        private GUIStyle _telemetryStyle;
        private bool _stylesReady;

        public bool IsOpen => _isOpen;

        public void Initialize(MWDofConfig config, MWDofController controller)
        {
            _config = config;
            _controller = controller;
        }

        public void ToggleOpen()
        {
            _isOpen = !_isOpen;
            if (_isOpen)
            {
                _wasCursorVisible = Cursor.visible;
                _prevLockState = Cursor.lockState;
                Cursor.visible = true;
                Cursor.lockState = CursorLockMode.None;
            }
            else
            {
                _config?.Save();
                Cursor.visible = _wasCursorVisible;
                Cursor.lockState = _prevLockState;
            }
        }

        private void Update()
        {
            if (_isOpen && Input.GetKeyDown(KeyCode.Escape))
            {
                ToggleOpen();
            }
        }

        private void EnsureStyles()
        {
            if (_stylesReady) return;
            _stylesReady = true;

            _headerStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 14,
                fontStyle = FontStyle.Bold
            };
            _headerStyle.normal.textColor = new Color(0.95f, 0.85f, 0.35f);

            _sectionStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold
            };
            _sectionStyle.normal.textColor = new Color(0.55f, 0.88f, 1.0f);

            _toastStyle = new GUIStyle(GUI.skin.box)
            {
                fontSize = 14,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter
            };
            _toastStyle.normal.textColor = Color.white;

            _telemetryStyle = new GUIStyle(GUI.skin.box)
            {
                fontSize = 11,
                alignment = TextAnchor.UpperLeft,
                wordWrap = true
            };
            _telemetryStyle.normal.textColor = new Color(0.88f, 0.94f, 0.98f);
        }

        private void OnGUI()
        {
            if (_config == null || _controller == null) return;
            EnsureStyles();

            // Quick toast notification
            if (!string.IsNullOrEmpty(_controller.ToastMessage) && Time.unscaledTime < _controller.ToastExpireTime)
            {
                float w = 310f;
                Rect r = new Rect((Screen.width - w) * 0.5f, 24f, w, 34f);
                GUI.Box(r, _controller.ToastMessage, _toastStyle);
            }

            if (!_isOpen) return;

            Cursor.visible = true;
            Cursor.lockState = CursorLockMode.None;

            _windowRect.x = Mathf.Clamp(_windowRect.x, 0f, Mathf.Max(0f, Screen.width - _windowRect.width));
            _windowRect.y = Mathf.Clamp(_windowRect.y, 0f, Mathf.Max(0f, Screen.height - _windowRect.height));
            _windowRect = GUILayout.Window(63648020, _windowRect, DrawWindow, $"MW2019 Depth of Field v{Plugin.PluginVersion}  (IW8 D3D11 Compute)");
        }

        private void DrawWindow(int id)
        {
            MWDofDebugSnapshot dbg = _controller.DebugInfo;

            // Top master row
            GUILayout.BeginHorizontal();
            bool enabled = GUILayout.Toggle(_config.Enabled.Value, _config.Enabled.Value ? "  DoF: ENABLED" : "  DoF: DISABLED", GUI.skin.button, GUILayout.Height(26f), GUILayout.Width(150f));
            if (enabled != _config.Enabled.Value)
            {
                _config.Enabled.Value = enabled;
                _config.Save();
            }

            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Reload HLSL", GUILayout.Height(26f), GUILayout.Width(100f)))
            {
                _controller.RequestShaderReload();
            }
            if (GUILayout.Button("Save", GUILayout.Height(26f), GUILayout.Width(65f)))
            {
                _config.Save();
                _controller.ShowToast("MWDoF settings saved.");
            }
            if (GUILayout.Button("X", GUILayout.Height(26f), GUILayout.Width(30f)))
            {
                ToggleOpen();
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(6f);

            // Preset selector
            GUILayout.BeginHorizontal();
            GUILayout.Label("Preset:", GUILayout.Width(55f));
            int curPreset = (int)_config.ActivePreset.Value;
            int newPreset = GUILayout.SelectionGrid(curPreset, PresetLabels, 4);
            if (newPreset != curPreset)
            {
                _config.ApplyPreset((DofPreset)newPreset);
                _controller.ShowToast($"Preset: {PresetLabels[newPreset]}");
            }
            GUILayout.EndHorizontal();

            // Quality tier selector
            GUILayout.BeginHorizontal();
            GUILayout.Label("Quality:", GUILayout.Width(55f));
            int curQual = (int)_config.Quality.Value;
            int newQual = GUILayout.SelectionGrid(curQual, QualityLabels, 4);
            if (newQual != curQual)
            {
                _config.Quality.Value = (QualityTier)newQual;
                _config.Save();
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(6f);
            _activeTab = GUILayout.Toolbar(_activeTab, TabNames);
            GUILayout.Space(6f);

            _scrollPos = GUILayout.BeginScrollView(_scrollPos, GUILayout.ExpandHeight(true));

            switch (_activeTab)
            {
                case 0: DrawViewModelTab(dbg); break;
                case 1: DrawWorldTab(); break;
                case 2: DrawScopesReloadTab(); break;
                case 3: DrawIw8OpticsTab(); break;
                case 4: DrawDebugShadersTab(dbg); break;
            }

            GUILayout.EndScrollView();

            // Compact live status footer
            GUILayout.Space(4f);
            string statusLine = $"State: {dbg.State} | Optic: {dbg.Optic} | Weapon: {dbg.WeaponName} | GPU: {(dbg.NativeStatus.ShadersReady == 1 ? "OK" : "ERR")}";
            GUILayout.Label(statusLine);

            GUI.DragWindow(new Rect(0f, 0f, 10000f, 24f));
        }

        private void DrawViewModelTab(in MWDofDebugSnapshot dbg)
        {
            GUILayout.Label("ADS Near-Field Semi-Transparent Bokeh (MW2019 Signature)", _sectionStyle);
            DrawToggle("Enable ADS ViewModel Bokeh", _config.AdsViewModelEnabled);
            DrawSlider("ADS Strength", _config.AdsVmStrength, 0f, 1f, "F2");
            DrawSlider("ADS Max Radius (1080p px)", _config.AdsVmMaxCoC, 2f, 36f, "F1");
            DrawSlider("ADS Optical Near Slope", _config.AdsVmNearSlope, 1f, 35f, "F1");
            DrawSlider("ADS Depth Ramp Curve", _config.AdsVmCurvePower, 0.6f, 2.0f, "F2");
            DrawSlider("Global Focus Plane Bias (m)", _config.AdsVmFocusBias, -0.20f, 0.30f, "F3");

            GUILayout.Space(10f);
            GUILayout.Label("Per-Weapon Focus Plane Calibration", _sectionStyle);
            string wName = _controller.CurrentWeaponName;
            if (!string.IsNullOrEmpty(wName) && wName != "None")
            {
                float curOff = _config.GetWeaponFocusOffset(wName);
                GUILayout.Label($"Current Weapon: {wName}  (Auto FocusZ={dbg.ViewModelFocusZ:F3}m, Span=[{dbg.ViewModelMinZ:F2}..{dbg.ViewModelMaxZ:F2}]m)");
                GUILayout.BeginHorizontal();
                GUILayout.Label("Weapon Offset (m)", GUILayout.Width(175f));
                float nextOff = GUILayout.HorizontalSlider(curOff, -0.25f, 0.25f);
                GUILayout.Label(nextOff.ToString("+0.000;-0.000;0.000"), GUILayout.Width(55f));
                if (GUILayout.Button("0", GUILayout.Width(26f))) nextOff = 0f;
                GUILayout.EndHorizontal();
                if (Mathf.Abs(nextOff - curOff) > 0.0005f)
                {
                    _config.SetWeaponFocusOffset(wName, nextOff);
                }
            }
            else
            {
                GUILayout.Label("Equip a weapon in-game to calibrate its per-weapon focus offset.");
            }

            GUILayout.Space(10f);
            GUILayout.Label("Hip-Fire Near-Receiver Bokeh", _sectionStyle);
            DrawToggle("Enable Hip-Fire ViewModel Bokeh", _config.HipViewModelEnabled);
            DrawSlider("Hip Strength", _config.HipVmStrength, 0f, 1f, "F2");
            DrawSlider("Hip Max Radius (1080p px)", _config.HipVmMaxCoC, 2f, 24f, "F1");
            DrawSlider("Hip Near Slope", _config.HipVmNearSlope, 1f, 25f, "F1");
        }

        private void DrawWorldTab()
        {
            GUILayout.Label("Dynamic World Auto-Focus (MW2019 Campaign Mode)", _sectionStyle);
            DrawToggle("Enable Hip-Fire World DoF", _config.HipWorldEnabled);
            DrawSlider("Hip World Strength", _config.HipWorldStrength, 0f, 1f, "F2");
            DrawSlider("Hip Aperture (f-stop)", _config.HipWorldAperture, 1.0f, 16f, "F1");
            DrawSlider("Hip Focal Length (mm)", _config.HipWorldFocalLength, 18f, 150f, "F0");

            GUILayout.Space(8f);
            DrawToggle("Enable ADS World DoF (Irons/RedDot)", _config.AdsWorldEnabled);
            DrawSlider("ADS World Strength", _config.AdsWorldStrength, 0f, 1f, "F2");
            DrawSlider("ADS Aperture (f-stop)", _config.AdsWorldAperture, 1.0f, 16f, "F1");
            DrawSlider("ADS Focal Length (mm)", _config.AdsWorldFocalLength, 18f, 180f, "F0");

            GUILayout.Space(8f);
            GUILayout.Label("Auto-Focus Rack & Tracking", _sectionStyle);
            DrawSlider("Rack-Focus Speed", _config.FocusSpeed, 1f, 30f, "F1");
            DrawSlider("Min Focus Hip (m)", _config.MinFocusHip, 0.3f, 5f, "F2");
            DrawSlider("Min Focus ADS (m)", _config.MinFocusAds, 0.2f, 5f, "F2");
            DrawSlider("Max Focus / Sky (m)", _config.MaxFocusDistance, 50f, 1000f, "F0");
            DrawSlider("Focus Deadzone (%)", _config.DeadzonePercent, 0f, 0.15f, "F3");
        }

        private void DrawScopesReloadTab()
        {
            GUILayout.Label("3D PiP Scope Peripheral Outer-World Blur", _sectionStyle);
            DrawToggle("Enable PiP Outer-World Circular Bokeh", _config.PipOuterBlurEnabled);
            DrawToggle("Blur Scope Eyepiece Rim (Lens 100% Sharp)", _config.PipScopeRimVmBlur);
            DrawSlider("PiP Outer Strength", _config.PipOuterStrength, 0f, 1f, "F2");
            DrawSlider("PiP Outer Focus Plane (m)", _config.PipOuterFocusDistance, 0.3f, 5f, "F2");
            DrawSlider("PiP Outer Aperture (f-stop)", _config.PipOuterAperture, 0.8f, 11f, "F1");
            DrawSlider("PiP Outer Focal Length (mm)", _config.PipOuterFocalLength, 24f, 180f, "F0");

            GUILayout.Space(8f);
            GUILayout.Label("Reload Blur (Default: Same as Hip-Fire)", _sectionStyle);
            DrawToggle("Enable Legacy Reload Background Bokeh (Off = Hip-Fire Blur)", _config.ReloadWorldBlurEnabled);
            DrawSlider("Reload Strength", _config.ReloadStrength, 0f, 1f, "F2");
            DrawSlider("Reload Focus Distance (m)", _config.ReloadFocusDistance, 0.3f, 4f, "F2");
            DrawSlider("Reload Aperture (f-stop)", _config.ReloadAperture, 0.9f, 11f, "F1");
            DrawSlider("Reload Focal Length (mm)", _config.ReloadFocalLength, 24f, 150f, "F0");

            GUILayout.Space(8f);
            GUILayout.Label("2D / Magnified Scopes & Context Gating", _sectionStyle);
            DrawToggle("Enable Magnified / 2D Scope World DoF", _config.ScopeWorldEnabled);
            DrawSlider("Scope FOV Threshold (deg)", _config.ScopeFovThreshold, 15f, 50f, "F0");
            DrawToggle("Enable on Mounted Turret ADS", _config.EnableMountedWeaponAds);
            DrawToggle("Enable Inside Vehicle Cockpit", _config.EnableInVehicleCockpit);
            DrawToggle("Keep Active with Night Vision (NVG)", _config.EnableWithNightVision);
        }

        private void DrawIw8OpticsTab()
        {
            GUILayout.Label("IW8 Aperture & Circular Bokeh Character", _sectionStyle);
            DrawSlider("World Max Near Radius (px)", _config.WorldMaxNearCoC, 4f, 36f, "F1");
            DrawSlider("World Max Far Radius (px)", _config.WorldMaxFarCoC, 4f, 36f, "F1");
            DrawSlider("In-Focus Crisp Deadband", _config.FocusDeadband, 0f, 0.25f, "F3");
            DrawSlider("Aperture Blades (0=Circle, 5-9)", _config.BladeCount, 0f, 9f, "F0");
            DrawSlider("Blade Curvature (0=Poly, 1=Circle)", _config.BladeCurvature, 0f, 1f, "F2");
            DrawSlider("Optical Cat's-Eye Vignetting", _config.CatsEyeStrength, 0f, 1f, "F2");
            DrawSlider("Bokeh Chromatic Fringing", _config.ChromaticFringing, 0f, 1f, "F2");

            GUILayout.Space(8f);
            GUILayout.Label("Anti-Flicker & Specular Highlight Preservation", _sectionStyle);
            DrawSlider("Karis Anti-Flicker Weight", _config.KarisWeight, 0f, 1f, "F2");
            DrawSlider("HDR Specular Highlight Boost", _config.HighlightBoost, 0f, 2f, "F2");
            DrawSlider("Foreground Alpha Bleed Gain", _config.BokehAlphaGain, 0.6f, 1.6f, "F2");
        }

        private void DrawDebugShadersTab(in MWDofDebugSnapshot dbg)
        {
            GUILayout.Label("Debug Visualizer", _sectionStyle);
            int curDbg = (int)_config.DebugMode.Value;
            int nextDbg = GUILayout.SelectionGrid(curDbg, DebugModeLabels, 5);
            if (nextDbg != curDbg)
            {
                _config.DebugMode.Value = (DebugVisualizerMode)nextDbg;
            }

            if (_config.DebugMode.Value == DebugVisualizerMode.SplitBeforeAfter)
            {
                DrawSlider("Split Divider X", _config.DebugSplitPosition, 0.05f, 0.95f, "F2", markCustom: false);
            }

            GUILayout.Space(8f);
            GUILayout.Label("HLSL Hot-Reload & Native D3D11 Status", _sectionStyle);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Hot-Reload Shaders Now", GUILayout.Height(28f)))
            {
                _controller.RequestShaderReload();
            }
            if (GUILayout.Button("Dump Debug BMPs", GUILayout.Height(28f)))
            {
                _controller.RequestDebugDump();
            }
            if (GUILayout.Button("Inspect Weapon Optics", GUILayout.Height(28f)))
            {
                _controller.InspectActiveWeaponOptics();
            }
            if (GUILayout.Button("Reset Active Preset", GUILayout.Height(28f)))
            {
                DofPreset target = _config.ActivePreset.Value == DofPreset.Custom
                    ? DofPreset.MW2019TacticalMP
                    : _config.ActivePreset.Value;
                _config.ApplyPreset(target);
                _controller.ShowToast($"Reset preset: {target}");
            }
            GUILayout.EndHorizontal();

            MWDoFStatus st = dbg.NativeStatus;
            MWDoFVmDepthMetrics gm = dbg.GpuMetrics;
            string telemetry =
                $"GPU Adapter: {st.GpuName}\n" +
                $"Shaders Ready: {(st.ShadersReady == 1 ? "YES" : "NO")} | Source: {(st.UsedExternalShaders == 1 ? "External shaders/" : "Embedded")} | Reloads: {st.ReloadCount}\n" +
                $"Dispatches: World={st.WorldPassCount} | ViewModel={st.VmPassCount} | LiveCapture={(st.VmUsedLiveCapture == 1 ? "YES" : "NO")} | RTV={st.VmRtvFormat} DSV={st.VmDsvFormat} MSAA={st.VmSampleCount}x\n" +
                $"World Cam: {dbg.WorldCameraName} | Active={dbg.WorldActive} | Focus={dbg.WorldFocusDistance:F2}m (Hit={dbg.HitObjectName} {dbg.RawHitDistance:F1}m) | CoCScale={dbg.WorldCocScalePx:F1}px\n" +
                $"ViewModel: Active={dbg.ViewModelActive} | SightMode='{dbg.SightModeName}' | Aim={dbg.AimAmount:F2} | FOV={dbg.AimFov:F1} | PromotedOptics={dbg.PromotedOpticCount}\n" +
                $"GPU Depth Histogram: Valid={gm.ValidPixels} Center={gm.CenterPixels} FarReticles={gm.FarReticlePixels}\n" +
                $"  MinZ={gm.MinZ:F3}m | P15={gm.P15Z:F3}m | P50={gm.P50Z:F3}m | P85={gm.P85Z:F3}m | MaxZ={gm.MaxZ:F3}m | CenterZ={gm.CenterSightZ:F3}m\n" +
                $"  Calibrated FocusZ={dbg.ViewModelFocusZ:F3}m | Slope={dbg.ViewModelNearSlope:F1} | MaxCoC={dbg.ViewModelMaxCoC:F1}px";

            if (!string.IsNullOrEmpty(st.LastErrorMsg))
            {
                telemetry += $"\nLAST ERROR ({st.LastErrorCode}): {st.LastErrorMsg}";
            }

            GUILayout.Space(6f);
            GUILayout.Box(telemetry, _telemetryStyle, GUILayout.ExpandWidth(true));

            if (!string.IsNullOrEmpty(_controller.LastOpticInspectionReport))
            {
                GUILayout.Space(6f);
                GUILayout.Label("Optic Inspection Report", _sectionStyle);
                GUILayout.Box(_controller.LastOpticInspectionReport, _telemetryStyle, GUILayout.ExpandWidth(true));
            }
        }

        private void DrawToggle(string label, ConfigEntry<bool> entry)
        {
            bool val = GUILayout.Toggle(entry.Value, " " + label);
            if (val != entry.Value)
            {
                entry.Value = val;
                _config.MarkCustom();
            }
        }

        private void DrawSlider(string label, ConfigEntry<float> entry, float min, float max, string fmt, bool markCustom = true)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, GUILayout.Width(210f));
            float val = GUILayout.HorizontalSlider(entry.Value, min, max);
            GUILayout.Label(val.ToString(fmt), GUILayout.Width(52f));
            GUILayout.EndHorizontal();

            if (Mathf.Abs(val - entry.Value) > 0.0005f)
            {
                entry.Value = val;
                if (markCustom) _config.MarkCustom();
            }
        }
    }
}
