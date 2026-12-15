# RaftAAALighting — Architecture & AI Quick Reference

BepInEx 5 plugin for **Raft** (Unity `2021.3.45f1`, DX11 Built-in Deferred Shading).  
Read this file first to locate the exact module without scanning the entire repository.

## 1. Directory & Module Map

- **`src/Core/`**
  - `RaftAAALightingPlugin.cs`: BepInEx entry point, `Update`/`LateUpdate` tick order, and all Harmony patches (`SkyManager`, `LightSingularity*`, `ExtensionMethods.SetEnabledSafe`, `Door`, `Storage_Small`, `Sail`, `BlockCreator`, `Weather_Particle`, `PlanarReflection`, `GraphicsSettingsBox`).
  - `ModConfig.cs`: Config entries & BepInEx bindings.
  - `ModConfig.Presets.cs`: Quality presets (`Vanilla` [optimized Vanilla+ with Engine Turbo]/`HighFPS144` [2K 144Hz laptop]/`Performance`/`Balanced`/`AAAUltra`) and `MigrateLegacyConfig()`.
  - `WeatherAtmosphereTracker.cs`: Tracks rain/storm wetness and night factor from `SkyManager`/weather.
  - `VanillaEngineTurboManager.cs`: Non-destructive runtime optimizations for vanilla Raft (UltimateWater FP16 FFT & tessellation cap, main camera spherical layer culling, ocean/island adaptive sun shadowDistance, ReflectionProbe IndividualFaces slicing, idle Door/Storage_Small Animator hibernation & off-screen culling, GPU instancing, distant LightFlickering throttling).
  - `AdaptivePerformanceGovernor.cs`: Zero-flicker dynamic 144Hz frame-pacing governor smoothly scaling water reflection interval, cloud steps, realtime shadow radius, PCF distance, and puddle SSR steps to hold TargetFPS.
- **`src/Shadows/`** (Point-light anti-leak & Route B Cached Shadow Cubemaps)
  - `ShadowBudgetManager.cs`: Lifecycle, `Tick`, public APIs (`PromoteRealtimeForAnimationNear`, `RegisterLight`, `NudgeSingularityAwayFromWalls`).
  - `ShadowBudgetManager.Blocks.cs`: Structural/clutter/dynamic block classification, TwoSided upgrade & clutter shadow culling.
  - `ShadowBudgetManager.Scheduling.cs`: 4 Hz / 0.5m light filtering, spatial scoring, and budget/safety-cap selection.
  - `ShadowBudgetManager.Blending.cs`: Per-frame radius-based Real-Time ↔ Cached smooth crossfade (`CacheBlendWeight`), `Camera.onPreCull`/`onPostRender` complementary intensity scaling, native shadow property application.
  - `CachedPointShadowManager.cs`: `CachedSlot` management, atomic 6-face baking (`BakeDirtyFaces`), and `CameraEvent.AfterLighting` deferred CommandBuffer submission (`RenderAndCommit`).
  - `CachedPointShadowManager.Resources.cs`: Embedded `raftaaa_cachedshadows.bundle` loader, `RHalf` cubemap/scratch RT, bake camera setup, and unit light-sphere mesh builder.
  - `RaftShadowProxyManager.cs`: Combines static structural raft blocks into 12m×12m `ShadowsOnly` two-sided proxy chunks.
- **`src/Visuals/`**
  - `PipelineAndVisualsManager.cs`: Deferred/HDR enforcement, stable 4-cascade sun shadows, legacy PostProcessing v1 coordination (disables legacy SSAO/Bloom/ColorGrading/Vignette/Dither when ModernPost is active), TAA/FXAA, SSR, volumetric quarter-res.
  - `ModernPostProcessManager.cs`: Compute Shader XeGTAO (`BeforeImageEffectsOpaque`) + 32-bit `RGB111110Float` Dual-Kawase HDR Bloom + Single-Pass AgX/BSL/RCAS Uber-Post (`BeforeImageEffects`).
  - `AtmosphereAndVolumetricsManager.cs`: Screen-Space Contact Shadows (`BeforeImageEffectsOpaque`), 160×90×64 Compute 3D Froxel Volumetric Fog with temporal reprojection & local lantern halos (`AfterForwardAlpha`), and time-sliced 64×64 Dynamic Sky IBL Cubemap.
  - `VolumetricCloudManager.cs`: 3D Perlin-Worley raymarched clouds with 4×4 Bayer checkerboard temporal reprojection (1/16 raymarch pixels/frame) & ocean cloud shadows.
  - `MaterialRefinementManager.cs`: Lifecycle, `Tick`, pending renderer discovery & restore.
  - `MaterialRefinementManager.Wetness.cs`: Per-renderer outdoor rain wetness `MaterialPropertyBlock` updates using `RainOcclusionManager` sky exposure.
  - `MaterialRefinementManager.Textures.cs`: Shader property discovery, material classification, smooth/wet texture variants, procedural micro-detail normal generation.
  - `WaterEnhancementManager.cs`: UltimateWater planar mirror reflections (throttled cached-RT interval rendering + Forward path + per-layer spherical culling), SSS boost, azure tint, underwater clarity.
- **`src/Weather/`**
  - `RainOcclusionManager.cs`: Rain/snow particle roof culling and non-shelter collider filtering.
  - `RainOcclusionManager.Heightmap.cs`: Amortized Raft-local structural heightmap, `TrySampleSkyExposure`, and exposed flat-deck sampling.
  - `DeckPuddleAndRippleManager.cs`: Reflective rainwater puddles and animated ripple rings on exposed wet decks.
- **`src/UI/`**
  - `ConfigOverlayUI.cs`: `F10` IMGUI overlay & live telemetry bar (FPS, RT/Transition/Cached lights, baking, proxy chunks).
- **`ShaderBuilder/Assets/`** (Compiled into embedded `raftaaa_cachedshadows.bundle`)
  - `Shaders/LocalDepthCubeCaster.shader`: Two-sided Raft-local linear depth cubemap caster.
  - `Shaders/CachedPointLightDeferred.shader`: Deferred `UNITY_BRDF_PBS` point light pass with 8-tap cube-corner PCF (`FilterMode.Point`).
  - `Shaders/VolumetricClouds.shader`: 3D raymarched volumetric clouds, 4×4 checkerboard temporal reprojection (`Pass 3`), and ocean cloud shadows (`Pass 2`).
  - `Shaders/XeGTAO.compute`: Half-res Compute Shader Ground Truth Ambient Occlusion + depth-aware bilateral denoise.
  - `Shaders/ModernPostProcess.shader`: Multi-bounce XeGTAO apply, Dual-Kawase Bloom (Karis prefilter + 5-tap down + 9-tap tent up), and single-pass AgX/RCAS Uber-Post.
  - `Shaders/FroxelVolumetricFog.compute`: 160×90×64 3D Froxel media/lighting injection (sun HG scattering + up to 16 local point lights + 3D temporal reprojection) & Beer-Lambert Z-accumulation.
  - `Shaders/AtmosphereAndShadows.shader`: 12-step jittered Screen-Space Contact Shadows (`Pass 0`) and trilinear 3D Froxel Volumetric Fog composite (`Pass 1`).
  - `Editor/BuildAssetBundle.cs`: Batchmode build + DX11 6-face orientation, tilted-raft, VolumetricClouds, and ModernPostProcess/XeGTAO GPU self-tests (`BuildAssetBundle.BuildAndVerify`).

## 2. Frame Execution Order (`LateUpdate`)

1. `RainOcclusion.Tick(cam)` — updates shared raft-local heightmap & culls indoor rain particles.
2. `Shadows.Tick(cam)` — scans blocks/lights → 4 Hz `ScheduleShadows` → per-frame `UpdateSmoothTransitions` → `CachedPointShadowManager.RenderAndCommit(cam)`.
3. `Pipeline.Tick(cam, ...)` — post-processing, cascades, SSR/AO.
4. `Materials.Tick(cam)` — PBR refinement & rain wetness batches.
5. `DeckPuddles.Tick(cam)` — exposed wet deck puddles & ripples.
6. `Water.Tick()` — UltimateWater reflection & SSS settings.
7. Render callbacks: `Camera.onPreCull` temporarily scales transitioning native light intensities by `1 - alpha`; `CameraEvent.AfterLighting` adds cached lights at `alpha`; `Camera.onPostRender` restores native intensities.

## 3. Build & Verification

- **Compile & Deploy C# Plugin**:
  ```powershell
  & 'C:\Users\77578\.gemini\antigravity\scratch\RaftAAALighting\build.ps1'
  ```
  Outputs `RaftAAALighting.dll` (embedding `raftaaa_cachedshadows.bundle`) and deploys to `d:\Program Files (x86)\Steam\steamapps\common\Raft\BepInEx\plugins\RaftAAALighting.dll` (close `Raft.exe` first if file is locked).
- **Rebuild Shader AssetBundle** (only when editing `.shader` files):
  Run `D:\Program Files\Unity 2021.3.21f1\Editor\Unity.exe` in `-batchmode -quit -projectPath ...\ShaderBuilder -executeMethod BuildAssetBundle.BuildAndVerify`.
- **Live Game Testing**:
  Launch via `steam://rungameid/648800` (direct `Raft.exe` exits due to Steam DRM). In Main Menu press `F8`, click `Connect via Direct TCP` (4K physical coords `215, 242` with `SetProcessDPIAware()`). Check `BepInEx\LogOutput.log`.

## 4. Raft Engine & Unity Quirks (Do Not Regress)

- **ColorSpace & Light Intensity**: Raft runs `ColorSpace=Linear` with `GraphicsSettings.lightsUseLinearIntensity == false`. Native deferred lighting converts `color * intensity` from gamma→linear, so cached lights must use `GammaToLinearSpace(color * intensity) * alpha` and complementary native crossfade must use `origIntensity * LinearToGammaSpace(1 - alpha)`.
- **Raft Block Shaders**: Amplify shaders (`" BlockPaint"`, `"Vegetation"`, etc.) tag `RenderType="TransparentCutout"` at `renderQueue=2000`, bind albedo to `_Diffuse` (not `_MainTex`), use `_UVSwitch` (`0=UV0`, `1=UV1`), and only clip when `#pragma multi_compile __ _ALPHATEST_ON` is enabled (Tier-3 solid blocks leave `_ALPHATEST_ON` off and store non-opacity data in `_Diffuse.a`).
- **`Camera.RenderWithShader` Caveats**: Ignores `ShadowCastingMode.Off` (lamp housings must be temporarily disabled spatially during bakes), skips `ShadowCastingMode.ShadowsOnly` (proxy chunks), and requires explicit `Properties` fallback textures in the replacement shader.
- **`LightSingularity` Pooling & Flickering**: Pooled singularities teleport to new lanterns (require atomic 6-face rebakes, never reset `NextFaceToBake` mid-bake). `LightFlickering.Update()` reads `Light.intensity` every frame, so never leave `Light.intensity` modified outside `onPreCull`/`onPostRender`.
- **Layers**: Bake mask = `Default(0) | Block(10) | Obstruction(16) | BakedBlocks(18)`; exclude `Item(11)`, `RemotePlayer(19)`, `LocalPlayer(20)`, `Particles(21)`, `HandCamera(24)`.
