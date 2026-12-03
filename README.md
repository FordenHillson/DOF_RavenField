# MWDoF — Call of Duty: Modern Warfare 2019 Depth of Field for Ravenfield

A custom **Direct3D 11 Compute Shader (`cs_5_0`)** Depth of Field mod for **Ravenfield** (Unity `2020.3.49f1` + BepInEx 5), built to replicate the optical look of **Call of Duty: Modern Warfare 2019 (IW8 Engine)**.

## Key Features

- **Isolated Dual-Camera IW8 Compute Pipeline**:
  - **ViewModel Near-Field Semi-Transparent Bokeh (`shaders/MWDoF_ViewModel.hlsl`)**: Isolates opaque weapons & arms into an `ARGBHalf` + `D24_UNORM_S8_UINT` (24-bit Depth + 8-bit Stencil) target so rear sights, optic housings, rails, and wrists melt into smooth semi-transparent bokeh over a crisp world — while preserving `HUD/Portal` + `HUD/Additive` / `HUD/Light` holographic red dots and `Simon Mercuzot/Scope` 3D PiP lenses at 100% sharpness.
  - **World Full Near/Far Circular Bokeh (`shaders/MWDoF_World.hlsl`)**: Physical thin-lens signed CoC, 8×8 tile reduction & dilation, Karis anti-flicker prefilter with HDR specular highlight preservation, concentric circular/polygonal aperture bokeh with Jorge Jimenez Interleaved Gradient Noise (IGN), optical Cat's-Eye vignetting, and optional subtle longitudinal chromatic fringing.
- **GPU 64-Bin Linear Depth Histogram (`CS_VmDepthStats`)**: Measures actual on-screen weapon depth percentiles (`MinZ`, `P15`, `P50`, `P85`, `MaxZ`, `CenterSightZ`) in real time while filtering out far-projected parallax holo reticles (`Z > 1.6m`) and bogus muzzle transforms.
- **MW2019 Presets & Context Awareness**:
  - `MW2019 Tactical / MP` (Default): ADS & Hip-Fire ViewModel bokeh, 3D PiP Scope peripheral outer-world bokeh, Reload background bokeh, sharp world during standard gunfights.
  - `MW2019 Campaign`: Adds dynamic multi-sample world auto-focus with logarithmic rack-focus damping.
  - `Subtle Tactical` & `Custom`, plus 4 Quality Tiers (`Low 19`, `Medium 37`, `High 61`, `Ultra 91` taps).
- **Zero-Dependency Native D3D11 Bridge + HLSL Hot-Reload**:
  - Statically linked `MWDoF.Native.dll` (depends only on Windows system DLLs + `d3dcompiler_47.dll`).
  - HLSL shaders are embedded by default and can be overridden live from `BepInEx/plugins/MWDoF/shaders/` via the in-game **Hot-Reload Shaders** button.

## In-Game Controls

- **`F11`** — Open/close MWDoF configuration & Debug Visualizer UI
- **`LeftShift + F11`** — Quick toggle DoF ON/OFF
- **`Ctrl + F11`** — Dump diagnostic BMP frames (`1_worldSnapshot`, `2_vmColorBeforeDoF`, `3_vmFinalAfterDoF`)

## Repository Structure

```text
shaders/                  # IW8-inspired HLSL Compute Shaders (Common, ViewModel, World)
native/                   # C++ Direct3D 11 Compute Bridge (MWDoF.Native.dll)
src/                      # C# BepInEx Plugin (MWDoF.dll)
scripts/                  # Build, shader embedding, and offline .rfc weapon analyzer scripts
tests/native_warp_test/   # Headless Direct3D 11 WARP GPU shader & pipeline self-tests
tests/MWDoF.Tests/        # C# OpticalModel & ABI struct alignment unit tests
```

## Build & Test

Requirements (Windows x64):
- MinGW-w64 `g++` (C++17)
- .NET SDK 8.0+
- Ravenfield with BepInEx 5 installed at `C:\Program Files (x86)\Steam\steamapps\common\Ravenfield` (or override `RavenfieldDir`)

Run the unified build, deploy, and automated test script:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1
```

This embeds HLSL shaders, compiles static `MWDoF.Native.dll`, builds and deploys `MWDoF.dll` + `MWDoF.Native.dll` to `BepInEx\plugins\MWDoF\`, runs all 6 Direct3D 11 WARP GPU self-tests, and runs all 22 C# unit tests.
