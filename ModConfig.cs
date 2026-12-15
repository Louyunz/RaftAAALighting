using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.Rendering;

namespace RaftAAALighting
{
    public enum QualityPreset
    {
        Vanilla = 0,
        Performance = 1,
        Balanced = 2,
        AAAUltra = 3
    }

    public enum PipelineMode
    {
        KeepDefault = 0,
        DeferredShading = 1
    }

    public enum AAMode
    {
        KeepDefault = 0,
        FXAA = 1,
        TAA = 2
    }

    public enum ColorStyle
    {
        VanillaColor = 0,
        BSLVibrant = 1,
        ACESFilmic = 2
    }

    public sealed class ModConfig
    {
        private readonly ConfigFile _config;

        // Presets & Master
        public ConfigEntry<int> ConfigSchemaVersion;
        public ConfigEntry<QualityPreset> ActivePreset;

        // 1. Wall Light-Leak Fix
        public ConfigEntry<bool> EnableLightLeakFix;
        public ConfigEntry<bool> EnableCachedShadowMaps;
        public ConfigEntry<float> RealtimeShadowRadius;
        public ConfigEntry<float> RealtimeCacheTransitionWidth;
        public ConfigEntry<int> MaxRealtimeShadowLights;
        public ConfigEntry<int> MaxCachedShadowLights;
        public ConfigEntry<bool> ForceTwoSidedStructuralShadows;
        public ConfigEntry<bool> CombineRaftShadowMeshes;
        public ConfigEntry<bool> OptimizeSmallPropShadows;
        public ConfigEntry<bool> RaftLightsOnly;
        public ConfigEntry<int> MaxShadowPointLights;
        public ConfigEntry<float> ShadowMaxDistance;
        public ConfigEntry<bool> EnableFarShadowOptimization;
        public ConfigEntry<float> FarShadowOptDistance;
        public ConfigEntry<LightShadowResolution> PointShadowResolutionNear;
        public ConfigEntry<bool> UseSoftPointShadows;
        public ConfigEntry<float> PointShadowBias;
        public ConfigEntry<float> PointShadowNormalBias;
        public ConfigEntry<float> PointShadowNearPlane;
        public ConfigEntry<bool> PreventSingularityWallClip;

        // 2. Render Pipeline & Directional Shadows
        public ConfigEntry<PipelineMode> RenderingPipelineMode;
        public ConfigEntry<bool> EnableHDR;
        public ConfigEntry<bool> StableShadowCascades;
        public ConfigEntry<float> SunShadowBias;
        public ConfigEntry<float> SunShadowNormalBias;

        // 3. AAA Visuals & Post-Processing
        public ConfigEntry<bool> EnableAAAVisuals;
        public ConfigEntry<ColorStyle> ColorGradingStyle;
        public ConfigEntry<float> ExposureBias;
        public ConfigEntry<float> Contrast;
        public ConfigEntry<float> Saturation;
        public ConfigEntry<float> WarmthTemperature;
        public ConfigEntry<float> NightDarknessOffset;
        public ConfigEntry<float> RainWeatherDimming;
        public ConfigEntry<bool> EnableRainWetSurfaces;
        public ConfigEntry<float> RainWetnessIntensity;
        public ConfigEntry<bool> EnableFilmicBloom;
        public ConfigEntry<float> BloomIntensity;
        public ConfigEntry<float> BloomThreshold;
        public ConfigEntry<bool> EnableContactAO;
        public ConfigEntry<float> AOIntensity;
        public ConfigEntry<float> AORadius;
        public ConfigEntry<bool> AODownsampling;
        public ConfigEntry<AAMode> AntiAliasing;
        public ConfigEntry<bool> EnableDithering;
        public ConfigEntry<bool> EnableSubtleVignette;
        public ConfigEntry<float> VignetteIntensity;
        public ConfigEntry<bool> EnableSSRInDeferred;
        public ConfigEntry<float> SSRIntensity;
        public ConfigEntry<float> SSRMaxDistance;
        public ConfigEntry<bool> SSRHighQuality;
        public ConfigEntry<float> EnvironmentReflectionBoost;
        public ConfigEntry<bool> EnableIndoorAmbientDarkening;
        public ConfigEntry<float> IndoorAmbientMinFactor;
        public ConfigEntry<bool> EnableFakeGIBounce;
        public ConfigEntry<float> FakeGIBounceStrength;
        public ConfigEntry<bool> OptimizeVolumetricResolution;

        // 4. PBR Material Refinement
        public ConfigEntry<bool> EnableMaterialRefinement;
        public ConfigEntry<bool> ForceAnisotropic16x;
        public ConfigEntry<float> MaterialBumpBoost;
        public ConfigEntry<float> MaterialGlossinessBoost;
        public ConfigEntry<float> MicroDetailNormalStrength;

        // 5. Water Rendering Optimization (UltimateWater)
        public ConfigEntry<bool> EnableWaterEnhancement;
        public ConfigEntry<bool> EnableWaterMirrorReflections;
        public ConfigEntry<float> WaterMirrorIntensity;
        public ConfigEntry<float> WaterReflectionResolution;
        public ConfigEntry<bool> WaterReflectionShadows;
        public ConfigEntry<float> WaterSSSBoost;
        public ConfigEntry<float> SunnyOceanBlueness;
        public ConfigEntry<bool> CrisperUnderwater;

        // 6. UI
        public ConfigEntry<KeyCode> ToggleUIKey;

        // 7. Rain & Snow Deck/Roof Occlusion + Puddles & Ripples
        public ConfigEntry<bool> EnableRainRoofFix;
        public ConfigEntry<float> RainOcclusionMargin;
        public ConfigEntry<bool> EnableDeckPuddlesAndRipples;
        public ConfigEntry<float> DeckPuddleCoverage;
        public ConfigEntry<float> DeckPuddleIntensity;

        public ModConfig(ConfigFile config)
        {
            _config = config;
            _config.SaveOnConfigSet = false; // We manage batched/debounced saves cleanly to avoid partial writes & SSD thrashing

            ConfigSchemaVersion = config.Bind("0. General", "ConfigSchemaVersion", 1,
                "Internal config migration version (auto-managed).");
            ActivePreset = config.Bind("0. General", "ActivePreset", QualityPreset.Balanced,
                "Active quality preset (Vanilla, Performance, Balanced, AAAUltra).");

            // 1. Wall Light-Leak Fix
            EnableLightLeakFix = config.Bind("1. Wall Light-Leak Fix", "EnableLightLeakFix", true,
                "Enable stable dynamic point/spot light shadows to fix lights bleeding through walls.");
            EnableCachedShadowMaps = config.Bind("1. Wall Light-Leak Fix", "EnableCachedShadowMaps", true,
                "Route B: Cache Raft local-space shadow cubemaps (0 Pass/frame in steady state, wave-invariant!) for lights outside the real-time radius.");
            RealtimeShadowRadius = config.Bind("1. Wall Light-Leak Fix", "RealtimeShadowRadius", 2.5f,
                new ConfigDescription("Radius (m) around the player where Raft point lights use live real-time dynamic shadows (0 = all cached except door/chest animations).", new AcceptableValueRange<float>(0f, 35f)));
            RealtimeCacheTransitionWidth = config.Bind("1. Wall Light-Leak Fix", "RealtimeCacheTransitionWidth", 3.5f,
                new ConfigDescription("Crossfade band width (m) between real-time dynamic shadows and cached shadow cubemaps for seamless zero-pop transitions.", new AcceptableValueRange<float>(0f, 10f)));
            MaxRealtimeShadowLights = config.Bind("1. Wall Light-Leak Fix", "MaxRealtimeShadowLights", 8,
                new ConfigDescription("Safety cap on simultaneous real-time shadow point lights inside RealtimeShadowRadius (prevents FPS drop in dense lantern clusters).", new AcceptableValueRange<int>(1, 16)));
            MaxCachedShadowLights = config.Bind("1. Wall Light-Leak Fix", "MaxCachedShadowLights", 80,
                new ConfigDescription("Maximum simultaneous 0-Pass cached shadow cubemaps on the Raft (high cap prevents distant lights from falling back to unshadowed vanilla lights).", new AcceptableValueRange<int>(16, 128)));
            ForceTwoSidedStructuralShadows = config.Bind("1. Wall Light-Leak Fix", "ForceTwoSidedStructuralShadows", true,
                "Upgrade opaque structural blocks (walls, floors, roofs, doors) to TwoSided shadow casting to seal thin-wall light leaks while excluding furniture and lamp housings.");
            CombineRaftShadowMeshes = config.Bind("1. Wall Light-Leak Fix", "CombineRaftShadowMeshes", true,
                "Combine static structural Raft blocks into 12m x 12m ShadowsOnly two-sided proxy chunks (cuts structural shadow draw calls by ~95% at night!).");
            OptimizeSmallPropShadows = config.Bind("1. Wall Light-Leak Fix", "OptimizeSmallPropShadows", true,
                "Disable shadow casting on tiny non-structural Raft clutter (pipes, crops, rugs, paintings, mugs, wires, lamps) to drastically cut CPU shadow-pass draw calls.");
            RaftLightsOnly = config.Bind("1. Wall Light-Leak Fix", "RaftLightsOnly", true,
                "Only add dynamic shadows to Raft lights (skip giant island/city decorative streetlights like Tangaroa unless they already cast shadows in vanilla).");
            MaxShadowPointLights = config.Bind("1. Wall Light-Leak Fix", "MaxShadowPointLights", 14,
                new ConfigDescription("Maximum simultaneous real-time shadow lights when Cached Shadow Maps are disabled.", new AcceptableValueRange<int>(0, 32)));
            ShadowMaxDistance = config.Bind("1. Wall Light-Leak Fix", "ShadowMaxDistance", 90f,
                new ConfigDescription("Maximum surface distance (m) for point/spot light shadows (higher prevents distant raft lights from leaking through walls).", new AcceptableValueRange<float>(15f, 160f)));
            EnableFarShadowOptimization = config.Bind("1. Wall Light-Leak Fix", "EnableFarShadowOptimization", true,
                "Optimize distant shadowed lights without light-leaks: switch to Hard PCF past FarShadowOptDistance and Low resolution past +4m (with wide 4-5m hysteresis).");
            FarShadowOptDistance = config.Bind("1. Wall Light-Leak Fix", "FarShadowOptDistance", 14f,
                new ConfigDescription("Surface distance (m) where distant point lights switch from Soft to Hard PCF shadows (resolution drops +4m further).", new AcceptableValueRange<float>(8f, 50f)));
            PointShadowResolutionNear = config.Bind("1. Wall Light-Leak Fix", "PointShadowResolutionNear", LightShadowResolution.Medium,
                "Shadow map resolution for active point/spot lights.");
            UseSoftPointShadows = config.Bind("1. Wall Light-Leak Fix", "UseSoftPointShadows", true,
                "Use soft PCF shadows on point/spot lights. Disable for extra FPS.");
            PointShadowBias = config.Bind("1. Wall Light-Leak Fix", "PointShadowBias", 0.015f,
                new ConfigDescription("Depth bias for point/spot shadows. Lower seals thin walls tighter.", new AcceptableValueRange<float>(0.002f, 0.1f)));
            PointShadowNormalBias = config.Bind("1. Wall Light-Leak Fix", "PointShadowNormalBias", 0.08f,
                new ConfigDescription("Normal bias for point/spot shadows. Lower prevents light leaking at wall corners.", new AcceptableValueRange<float>(0.0f, 0.5f)));
            PointShadowNearPlane = config.Bind("1. Wall Light-Leak Fix", "PointShadowNearPlane", 0.12f,
                new ConfigDescription("Near clip plane for point/spot shadow cameras (clears lantern cages while sealing walls).", new AcceptableValueRange<float>(0.06f, 0.40f)));
            PreventSingularityWallClip = config.Bind("1. Wall Light-Leak Fix", "PreventSingularityWallClip", true,
                "Nudge merged LightSingularity lights slightly away from structural walls if they clip too close to a wall collider.");

            // 2. Render Pipeline
            RenderingPipelineMode = config.Bind("2. Render Pipeline", "RenderingPipelineMode", PipelineMode.DeferredShading,
                "KeepDefault uses Raft's camera setting as-is. DeferredShading ensures Raft's native Deferred pipeline (required by Raft's water, fog, volumetric lights, G-Buffer AO, and SSR).");
            EnableHDR = config.Bind("2. Render Pipeline", "EnableHDR", true,
                "Ensure HDR rendering is enabled on the main camera for physically-based bloom and ACES tonemapping.");
            StableShadowCascades = config.Bind("2. Render Pipeline", "StableShadowCascades", true,
                "Use StableFit directional shadow projection and optimized 4-cascade splits to eliminate shadow shimmering.");
            SunShadowBias = config.Bind("2. Render Pipeline", "SunShadowBias", 0.02f,
                new ConfigDescription("Directional sun/moon shadow depth bias.", new AcceptableValueRange<float>(0.005f, 0.1f)));
            SunShadowNormalBias = config.Bind("2. Render Pipeline", "SunShadowNormalBias", 0.15f,
                new ConfigDescription("Directional sun/moon shadow normal bias.", new AcceptableValueRange<float>(0.0f, 0.6f)));

            // 3. AAA Visuals
            EnableAAAVisuals = config.Bind("3. AAA Visuals", "EnableAAAVisuals", true,
                "Master toggle for BSL/AAA post-processing, color grading, bloom, and contact AO.");
            ColorGradingStyle = config.Bind("3. AAA Visuals", "ColorGradingStyle", ColorStyle.BSLVibrant,
                "Color grading style: VanillaColor (keep original Raft colors), BSLVibrant (rich sunlit BSL Shaders v10 look), or ACESFilmic.");
            ExposureBias = config.Bind("3. AAA Visuals", "ExposureBias", -0.04f,
                new ConfigDescription("Additional exposure offset on top of Raft's day/night curve.", new AcceptableValueRange<float>(-1.0f, 1.0f)));
            Contrast = config.Bind("3. AAA Visuals", "Contrast", 1.06f,
                new ConfigDescription("Color contrast multiplier (BSL Vibrant default: 1.06).", new AcceptableValueRange<float>(0.75f, 1.40f)));
            Saturation = config.Bind("3. AAA Visuals", "Saturation", 1.16f,
                new ConfigDescription("Color saturation multiplier (BSL Vibrant default: 1.16).", new AcceptableValueRange<float>(0.70f, 1.50f)));
            WarmthTemperature = config.Bind("3. AAA Visuals", "WarmthTemperature", 0.04f,
                new ConfigDescription("Warm sunlit color temperature tint (BSL default: +0.04).", new AcceptableValueRange<float>(-0.20f, 0.25f)));
            NightDarknessOffset = config.Bind("3. AAA Visuals", "NightDarknessOffset", -0.62f,
                new ConfigDescription("Extra exposure reduction at night so moonlight isn't too bright and lanterns pop.", new AcceptableValueRange<float>(-1.4f, 0.2f)));
            RainWeatherDimming = config.Bind("3. AAA Visuals", "RainWeatherDimming", 0.65f,
                new ConfigDescription("How much to dim and cool overall lighting during rain, storms, and thick fog.", new AcceptableValueRange<float>(0.0f, 1.2f)));
            EnableRainWetSurfaces = config.Bind("4. PBR Materials", "EnableRainWetSurfaces", true,
                "Make wooden decks, walls, and stone glisten with wet-surface specular sheen and damp darkening during rain.");
            RainWetnessIntensity = config.Bind("4. PBR Materials", "RainWetnessIntensity", 1.0f,
                new ConfigDescription("Strength of wet-deck glossiness and damp darkening in rain.", new AcceptableValueRange<float>(0.0f, 1.2f)));
            EnableFilmicBloom = config.Bind("3. AAA Visuals", "EnableFilmicBloom", true,
                "Enable controlled HDR bloom without overexposing sky or ocean sun reflections.");
            BloomIntensity = config.Bind("3. AAA Visuals", "BloomIntensity", 0.18f,
                new ConfigDescription("Bloom intensity.", new AcceptableValueRange<float>(0.0f, 1.2f)));
            BloomThreshold = config.Bind("3. AAA Visuals", "BloomThreshold", 1.40f,
                new ConfigDescription("HDR brightness threshold for bloom (higher prevents sky/sun overexposure).", new AcceptableValueRange<float>(0.6f, 2.5f)));
            EnableContactAO = config.Bind("3. AAA Visuals", "EnableContactAO", true,
                "Enable crisp Screen-Space Ambient Occlusion for grounded contact shadows.");
            AOIntensity = config.Bind("3. AAA Visuals", "AOIntensity", 0.48f,
                new ConfigDescription("Ambient Occlusion strength.", new AcceptableValueRange<float>(0.0f, 1.5f)));
            AORadius = config.Bind("3. AAA Visuals", "AORadius", 0.38f,
                new ConfigDescription("Ambient Occlusion sampling radius.", new AcceptableValueRange<float>(0.1f, 1.2f)));
            AODownsampling = config.Bind("3. AAA Visuals", "AODownsampling", true,
                "Half-resolution AO for much better GPU performance with minimal visual loss.");
            AntiAliasing = config.Bind("3. AAA Visuals", "AntiAliasing", AAMode.TAA,
                "Anti-aliasing method: KeepDefault, FXAA (fastest), or TAA (cleanest edges & wood planks).");
            EnableDithering = config.Bind("3. AAA Visuals", "EnableDithering", true,
                "Enable subtle dithering to eliminate 8-bit sky and lighting gradient banding.");
            EnableSubtleVignette = config.Bind("3. AAA Visuals", "EnableSubtleVignette", true,
                "Enable subtle cinematic edge vignette.");
            VignetteIntensity = config.Bind("3. AAA Visuals", "VignetteIntensity", 0.08f,
                new ConfigDescription("Vignette intensity.", new AcceptableValueRange<float>(0.0f, 0.5f)));
            EnableSSRInDeferred = config.Bind("3. AAA Visuals", "EnableSSRInDeferred", true,
                "Enable Screen-Space Reflections (SSR) in DeferredShading for real-time floor/metal reflections.");
            SSRIntensity = config.Bind("3. AAA Visuals", "SSRIntensity", 0.72f,
                new ConfigDescription("SSR reflection intensity multiplier.", new AcceptableValueRange<float>(0.1f, 1.5f)));
            SSRMaxDistance = config.Bind("3. AAA Visuals", "SSRMaxDistance", 38f,
                new ConfigDescription("SSR maximum raymarch distance (m).", new AcceptableValueRange<float>(15f, 80f)));
            SSRHighQuality = config.Bind("3. AAA Visuals", "SSRHighQuality", false,
                "Use full-resolution SSR raymarching (higher GPU cost, sharpest reflections).");
            EnvironmentReflectionBoost = config.Bind("3. AAA Visuals", "EnvironmentReflectionBoost", 1.18f,
                new ConfigDescription("Environment ReflectionProbe intensity multiplier.", new AcceptableValueRange<float>(0.5f, 1.8f)));
            EnableIndoorAmbientDarkening = config.Bind("3. AAA Visuals", "EnableIndoorAmbientDarkening", false,
                "Optional: attenuate outdoor sky ambient when indoors. Kept OFF by default for 100% unified indoor/outdoor lighting.");
            IndoorAmbientMinFactor = config.Bind("3. AAA Visuals", "IndoorAmbientMinFactor", 0.78f,
                new ConfigDescription("Minimum ambient light multiplier when fully indoors (only used if EnableIndoorAmbientDarkening is ON).", new AcceptableValueRange<float>(0.60f, 1.0f)));
            EnableFakeGIBounce = config.Bind("3. AAA Visuals", "EnableFakeGIBounce", false,
                "Reserved/legacy setting (disabled by default to avoid unnecessary raycasts).");
            FakeGIBounceStrength = config.Bind("3. AAA Visuals", "FakeGIBounceStrength", 0.55f,
                new ConfigDescription("Indirect warm bounce light strength inside lit rooms.", new AcceptableValueRange<float>(0.0f, 1.5f)));
            OptimizeVolumetricResolution = config.Bind("3. AAA Visuals", "OptimizeVolumetricResolution", true,
                "Keep Raft's VolumetricLightRenderer at efficient Quarter resolution to save GPU time.");

            // 4. PBR Material Refinement
            EnableMaterialRefinement = config.Bind("4. PBR Materials", "EnableMaterialRefinement", true,
                "Enhance surface PBR response: 16x Anisotropic Filtering, normal relief, glossiness contrast, and micro-detail grain.");
            ForceAnisotropic16x = config.Bind("4. PBR Materials", "ForceAnisotropic16x", true,
                "Force 16x Anisotropic Filtering so angled planks, floors, and islands stay razor sharp.");
            MaterialBumpBoost = config.Bind("4. PBR Materials", "MaterialBumpBoost", 1.35f,
                new ConfigDescription("Normal map relief multiplier.", new AcceptableValueRange<float>(0.8f, 2.0f)));
            MaterialGlossinessBoost = config.Bind("4. PBR Materials", "MaterialGlossinessBoost", 0.80f,
                new ConfigDescription("PBR smoothness contrast boost for wood/metal surfaces under SSR and lights.", new AcceptableValueRange<float>(0.0f, 1.5f)));
            MicroDetailNormalStrength = config.Bind("4. PBR Materials", "MicroDetailNormalStrength", 0.40f,
                new ConfigDescription("Procedural micro-grain detail normal intensity on wood & stone.", new AcceptableValueRange<float>(0.0f, 0.8f)));

            // 5. Water Rendering Optimization
            EnableWaterEnhancement = config.Bind("5. Water Rendering", "EnableWaterEnhancement", true,
                "Optimize and enhance Raft's UltimateWater planar reflections, wave subsurface scattering (SSS), and underwater clarity.");
            EnableWaterMirrorReflections = config.Bind("5. Water Rendering", "EnableWaterMirrorReflections", true,
                "Enable real-time mirror planar reflections of buildings, rafts, trees, islands, and players on the ocean surface (BSL style).");
            WaterMirrorIntensity = config.Bind("5. Water Rendering", "WaterMirrorIntensity", 0.78f,
                new ConfigDescription("Ocean real-time mirror reflection strength.", new AcceptableValueRange<float>(0.0f, 1.0f)));
            WaterReflectionResolution = config.Bind("5. Water Rendering", "WaterReflectionResolution", 0.38f,
                new ConfigDescription("Ocean planar reflection resolution multiplier.", new AcceptableValueRange<float>(0.25f, 0.90f)));
            WaterReflectionShadows = config.Bind("5. Water Rendering", "WaterReflectionShadows", false,
                "Render shadows inside ocean planar reflection pass (disable for big FPS boost).");
                    WaterSSSBoost = config.Bind("5. Water Rendering", "WaterSSSBoost", 1.18f,
                new ConfigDescription("Wave crest subsurface scattering (emerald translucency) multiplier.", new AcceptableValueRange<float>(0.5f, 2.0f)));
            SunnyOceanBlueness = config.Bind("5. Water Rendering", "SunnyOceanBlueness", 0.18f,
                new ConfigDescription("Subtle azure blueness boost on the ocean during clear sunny weather (0 = vanilla blue).", new AcceptableValueRange<float>(0.0f, 1.0f)));
            CrisperUnderwater = config.Bind("5. Water Rendering", "CrisperUnderwater", true,
                "Reduce excessive underwater blur/distortion for cleaner reefs and light shafts.");

            // 6. UI
            ToggleUIKey = config.Bind("6. UI", "ToggleUIKey", KeyCode.F10,
                "Key to toggle the in-game AAA Lighting configuration overlay.");

            // 7. Rain & Snow Deck/Roof Occlusion + Puddles & Ripples
            EnableRainRoofFix = config.Bind("7. Rain Occlusion Fix", "EnableRainRoofFix", true,
                "Prevent vanilla Raft raindrops and snowflakes from passing through raft decks, floors, roofs, and island overhangs.");
            RainOcclusionMargin = config.Bind("7. Rain Occlusion Fix", "RainOcclusionMargin", 0.48f,
                new ConfigDescription("Safety height buffer (m) above ceilings when player is underneath so stretched raindrop streaks never poke through.", new AcceptableValueRange<float>(0.20f, 1.20f)));
            EnableDeckPuddlesAndRipples = config.Bind("7. Rain Occlusion Fix", "EnableDeckPuddlesAndRipples", true,
                "Render reflective rainwater puddles with animated ripple normals and raindrop impact rings on exposed wet decks.");
            DeckPuddleCoverage = config.Bind("7. Rain Occlusion Fix", "DeckPuddleCoverage", 0.55f,
                new ConfigDescription("Organic puddle pool coverage across exposed horizontal decks during rain.", new AcceptableValueRange<float>(0.15f, 1.0f)));
            DeckPuddleIntensity = config.Bind("7. Rain Occlusion Fix", "DeckPuddleIntensity", 0.95f,
                new ConfigDescription("Reflective puddle visibility and raindrop ripple intensity.", new AcceptableValueRange<float>(0.20f, 1.40f)));

            // Auto-migrate legacy config defaults so existing users get stable + fast shadows immediately
            if (ConfigSchemaVersion.Value < 2)
            {
                if (MaxShadowPointLights.Value <= 4 && ActivePreset.Value != QualityPreset.Vanilla)
                {
                    MaxShadowPointLights.Value = ActivePreset.Value == QualityPreset.Performance ? 6 : (ActivePreset.Value == QualityPreset.AAAUltra ? 16 : 10);
                }
                if (ShadowMaxDistance.Value <= 26f && ActivePreset.Value != QualityPreset.Vanilla)
                {
                    ShadowMaxDistance.Value = ActivePreset.Value == QualityPreset.Performance ? 32f : (ActivePreset.Value == QualityPreset.AAAUltra ? 65f : 45f);
                }
                if (PointShadowNearPlane.Value <= 0.085f)
                {
                    PointShadowNearPlane.Value = 0.12f;
                }
                ConfigSchemaVersion.Value = 2;
            }
            if (ConfigSchemaVersion.Value < 3)
            {
                if (FarShadowOptDistance.Value >= 23.5f && ActivePreset.Value == QualityPreset.Balanced)
                {
                    FarShadowOptDistance.Value = 14f;
                }
                ConfigSchemaVersion.Value = 3;
            }
            if (ConfigSchemaVersion.Value < 6)
            {
                if (ShadowMaxDistance.Value <= 50f && ActivePreset.Value != QualityPreset.Vanilla)
                {
                    ShadowMaxDistance.Value = ActivePreset.Value == QualityPreset.Performance ? 75f : (ActivePreset.Value == QualityPreset.AAAUltra ? 120f : 90f);
                }
                if (MaxCachedShadowLights.Value < 64 && ActivePreset.Value != QualityPreset.Vanilla)
                {
                    MaxCachedShadowLights.Value = ActivePreset.Value == QualityPreset.Performance ? 64 : (ActivePreset.Value == QualityPreset.AAAUltra ? 96 : 80);
                }
                ConfigSchemaVersion.Value = 6;
            }
            if (ConfigSchemaVersion.Value < 7)
            {
                if (Mathf.Abs(RealtimeShadowRadius.Value - 8.0f) < 0.05f && ActivePreset.Value != QualityPreset.Vanilla)
                {
                    RealtimeShadowRadius.Value = 2.5f;
                }
                ConfigSchemaVersion.Value = 7;
            }

            SaveNow();
        }

        public void SaveNow()
        {
            if (_config == null) return;
            try
            {
                _config.Save();
            }
            catch (System.Exception ex)
            {
                if (RaftAAALightingPlugin.Log != null)
                    RaftAAALightingPlugin.Log.LogError("Failed to save config: " + ex.Message);
            }
        }

        public void ApplyPreset(QualityPreset preset)
        {
            ActivePreset.Value = preset;
            switch (preset)
            {
                case QualityPreset.Vanilla:
                    EnableLightLeakFix.Value = false;
                    EnableCachedShadowMaps.Value = false;
                    ForceTwoSidedStructuralShadows.Value = false;
                    CombineRaftShadowMeshes.Value = false;
                    OptimizeSmallPropShadows.Value = false;
                    RenderingPipelineMode.Value = PipelineMode.KeepDefault;
                    StableShadowCascades.Value = false;
                    EnableAAAVisuals.Value = false;
                    EnableIndoorAmbientDarkening.Value = false;
                    EnableFakeGIBounce.Value = false;
                    EnableMaterialRefinement.Value = false;
                    EnableWaterEnhancement.Value = false;
                    EnableRainRoofFix.Value = false;
                    EnableDeckPuddlesAndRipples.Value = false;
                    break;

                case QualityPreset.Performance:
                    EnableLightLeakFix.Value = true;
                    EnableCachedShadowMaps.Value = true;
                    RealtimeShadowRadius.Value = 1.5f;
                    RealtimeCacheTransitionWidth.Value = 2.5f;
                    MaxRealtimeShadowLights.Value = 4;
                    MaxCachedShadowLights.Value = 64;
                    ForceTwoSidedStructuralShadows.Value = true;
                    CombineRaftShadowMeshes.Value = true;
                    OptimizeSmallPropShadows.Value = true;
                    RaftLightsOnly.Value = true;
                    MaxShadowPointLights.Value = 10;
                    ShadowMaxDistance.Value = 75f;
                    EnableFarShadowOptimization.Value = true;
                    FarShadowOptDistance.Value = 10f;
                    PointShadowResolutionNear.Value = LightShadowResolution.Low;
                    UseSoftPointShadows.Value = false;
                    RenderingPipelineMode.Value = PipelineMode.DeferredShading;
                    EnableHDR.Value = true;
                    StableShadowCascades.Value = true;
                    EnableAAAVisuals.Value = true;
                    ColorGradingStyle.Value = ColorStyle.BSLVibrant;
                    EnableFilmicBloom.Value = true;
                    BloomIntensity.Value = 0.16f;
                    BloomThreshold.Value = 1.45f;
                    EnableContactAO.Value = true;
                    AOIntensity.Value = 0.38f;
                    AODownsampling.Value = true;
                    AntiAliasing.Value = AAMode.FXAA;
                    EnableDithering.Value = true;
                    EnableSubtleVignette.Value = true;
                    VignetteIntensity.Value = 0.06f;
                    Contrast.Value = 1.05f;
                    Saturation.Value = 1.14f;
                    WarmthTemperature.Value = 0.03f;
                    ExposureBias.Value = -0.04f;
                    EnableSSRInDeferred.Value = false;
                    SSRHighQuality.Value = false;
                    EnvironmentReflectionBoost.Value = 1.15f;
                    EnableIndoorAmbientDarkening.Value = false;
                    IndoorAmbientMinFactor.Value = 0.80f;
                    EnableFakeGIBounce.Value = false;
                    OptimizeVolumetricResolution.Value = true;
                    EnableMaterialRefinement.Value = true;
                    ForceAnisotropic16x.Value = true;
                    MaterialBumpBoost.Value = 1.25f;
                    MaterialGlossinessBoost.Value = 0.65f;
                    MicroDetailNormalStrength.Value = 0.30f;
                    EnableWaterEnhancement.Value = true;
                    EnableWaterMirrorReflections.Value = true;
                    WaterMirrorIntensity.Value = 0.65f;
                    WaterReflectionResolution.Value = 0.28f;
                    WaterReflectionShadows.Value = false;
                    WaterSSSBoost.Value = 1.15f;
                    CrisperUnderwater.Value = true;
                    EnableRainRoofFix.Value = true;
                    EnableDeckPuddlesAndRipples.Value = true;
                    DeckPuddleCoverage.Value = 0.45f;
                    break;

                case QualityPreset.Balanced:
                    EnableLightLeakFix.Value = true;
                    EnableCachedShadowMaps.Value = true;
                    RealtimeShadowRadius.Value = 2.5f;
                    RealtimeCacheTransitionWidth.Value = 3.5f;
                    MaxRealtimeShadowLights.Value = 8;
                    MaxCachedShadowLights.Value = 80;
                    ForceTwoSidedStructuralShadows.Value = true;
                    CombineRaftShadowMeshes.Value = true;
                    OptimizeSmallPropShadows.Value = true;
                    RaftLightsOnly.Value = true;
                    MaxShadowPointLights.Value = 14;
                    ShadowMaxDistance.Value = 90f;
                    EnableFarShadowOptimization.Value = true;
                    FarShadowOptDistance.Value = 14f;
                    PointShadowResolutionNear.Value = LightShadowResolution.Medium;
                    UseSoftPointShadows.Value = true;
                    RenderingPipelineMode.Value = PipelineMode.DeferredShading;
                    EnableHDR.Value = true;
                    StableShadowCascades.Value = true;
                    EnableAAAVisuals.Value = true;
                    ColorGradingStyle.Value = ColorStyle.BSLVibrant;
                    EnableFilmicBloom.Value = true;
                    BloomIntensity.Value = 0.18f;
                    BloomThreshold.Value = 1.40f;
                    EnableContactAO.Value = true;
                    AOIntensity.Value = 0.48f;
                    AODownsampling.Value = true;
                    AntiAliasing.Value = AAMode.TAA;
                    EnableDithering.Value = true;
                    EnableSubtleVignette.Value = true;
                    VignetteIntensity.Value = 0.08f;
                    Contrast.Value = 1.06f;
                    Saturation.Value = 1.16f;
                    WarmthTemperature.Value = 0.04f;
                    ExposureBias.Value = -0.04f;
                    EnableSSRInDeferred.Value = true;
                    SSRIntensity.Value = 0.72f;
                    SSRMaxDistance.Value = 38f;
                    SSRHighQuality.Value = false;
                    EnvironmentReflectionBoost.Value = 1.20f;
                    EnableIndoorAmbientDarkening.Value = false;
                    IndoorAmbientMinFactor.Value = 0.78f;
                    EnableFakeGIBounce.Value = false;
                    OptimizeVolumetricResolution.Value = true;
                    EnableMaterialRefinement.Value = true;
                    ForceAnisotropic16x.Value = true;
                    MaterialBumpBoost.Value = 1.35f;
                    MaterialGlossinessBoost.Value = 0.80f;
                    MicroDetailNormalStrength.Value = 0.40f;
                    EnableWaterEnhancement.Value = true;
                    EnableWaterMirrorReflections.Value = true;
                    WaterMirrorIntensity.Value = 0.78f;
                    WaterReflectionResolution.Value = 0.38f;
                    WaterReflectionShadows.Value = false;
                    WaterSSSBoost.Value = 1.22f;
                    CrisperUnderwater.Value = true;
                    EnableRainRoofFix.Value = true;
                    EnableDeckPuddlesAndRipples.Value = true;
                    DeckPuddleCoverage.Value = 0.55f;
                    break;

                case QualityPreset.AAAUltra:
                    EnableLightLeakFix.Value = true;
                    EnableCachedShadowMaps.Value = true;
                    RealtimeShadowRadius.Value = 5.0f;
                    RealtimeCacheTransitionWidth.Value = 4.5f;
                    MaxRealtimeShadowLights.Value = 12;
                    MaxCachedShadowLights.Value = 96;
                    ForceTwoSidedStructuralShadows.Value = true;
                    CombineRaftShadowMeshes.Value = true;
                    OptimizeSmallPropShadows.Value = true;
                    RaftLightsOnly.Value = true;
                    MaxShadowPointLights.Value = 20;
                    ShadowMaxDistance.Value = 120f;
                    EnableFarShadowOptimization.Value = true;
                    FarShadowOptDistance.Value = 22f;
                    PointShadowResolutionNear.Value = LightShadowResolution.High;
                    UseSoftPointShadows.Value = true;
                    RenderingPipelineMode.Value = PipelineMode.DeferredShading;
                    EnableHDR.Value = true;
                    StableShadowCascades.Value = true;
                    EnableAAAVisuals.Value = true;
                    ColorGradingStyle.Value = ColorStyle.BSLVibrant;
                    EnableFilmicBloom.Value = true;
                    BloomIntensity.Value = 0.22f;
                    BloomThreshold.Value = 1.35f;
                    EnableContactAO.Value = true;
                    AOIntensity.Value = 0.55f;
                    AODownsampling.Value = false;
                    AntiAliasing.Value = AAMode.TAA;
                    EnableDithering.Value = true;
                    EnableSubtleVignette.Value = true;
                    VignetteIntensity.Value = 0.08f;
                    Contrast.Value = 1.08f;
                    Saturation.Value = 1.18f;
                    WarmthTemperature.Value = 0.05f;
                    ExposureBias.Value = -0.04f;
                    EnableSSRInDeferred.Value = true;
                    SSRIntensity.Value = 0.90f;
                    SSRMaxDistance.Value = 55f;
                    SSRHighQuality.Value = true;
                    EnvironmentReflectionBoost.Value = 1.28f;
                    EnableIndoorAmbientDarkening.Value = false;
                    IndoorAmbientMinFactor.Value = 0.78f;
                    EnableFakeGIBounce.Value = false;
                    OptimizeVolumetricResolution.Value = false;
                    EnableMaterialRefinement.Value = true;
                    ForceAnisotropic16x.Value = true;
                    MaterialBumpBoost.Value = 1.45f;
                    MaterialGlossinessBoost.Value = 0.95f;
                    MicroDetailNormalStrength.Value = 0.45f;
                    EnableWaterEnhancement.Value = true;
                    EnableWaterMirrorReflections.Value = true;
                    WaterMirrorIntensity.Value = 0.88f;
                    WaterReflectionResolution.Value = 0.55f;
                    WaterReflectionShadows.Value = true;
                    WaterSSSBoost.Value = 1.28f;
                    CrisperUnderwater.Value = true;
                    EnableRainRoofFix.Value = true;
                    EnableDeckPuddlesAndRipples.Value = true;
                    DeckPuddleCoverage.Value = 0.65f;
                    break;
            }
            // Auto-migrate legacy config defaults so existing users get stable + fast shadows immediately
            if (ConfigSchemaVersion.Value < 2)
            {
                if (MaxShadowPointLights.Value <= 4 && ActivePreset.Value != QualityPreset.Vanilla)
                {
                    MaxShadowPointLights.Value = ActivePreset.Value == QualityPreset.Performance ? 6 : (ActivePreset.Value == QualityPreset.AAAUltra ? 16 : 10);
                }
                if (ShadowMaxDistance.Value <= 26f && ActivePreset.Value != QualityPreset.Vanilla)
                {
                    ShadowMaxDistance.Value = ActivePreset.Value == QualityPreset.Performance ? 32f : (ActivePreset.Value == QualityPreset.AAAUltra ? 65f : 45f);
                }
                if (PointShadowNearPlane.Value <= 0.085f)
                {
                    PointShadowNearPlane.Value = 0.12f;
                }
                ConfigSchemaVersion.Value = 2;
            }
            if (ConfigSchemaVersion.Value < 3)
            {
                if (FarShadowOptDistance.Value >= 23.5f && ActivePreset.Value == QualityPreset.Balanced)
                {
                    FarShadowOptDistance.Value = 14f;
                }
                ConfigSchemaVersion.Value = 3;
            }
            if (ConfigSchemaVersion.Value < 6)
            {
                if (ShadowMaxDistance.Value <= 50f && ActivePreset.Value != QualityPreset.Vanilla)
                {
                    ShadowMaxDistance.Value = ActivePreset.Value == QualityPreset.Performance ? 75f : (ActivePreset.Value == QualityPreset.AAAUltra ? 120f : 90f);
                }
                if (MaxCachedShadowLights.Value < 64 && ActivePreset.Value != QualityPreset.Vanilla)
                {
                    MaxCachedShadowLights.Value = ActivePreset.Value == QualityPreset.Performance ? 64 : (ActivePreset.Value == QualityPreset.AAAUltra ? 96 : 80);
                }
                ConfigSchemaVersion.Value = 6;
            }
            if (ConfigSchemaVersion.Value < 7)
            {
                if (Mathf.Abs(RealtimeShadowRadius.Value - 8.0f) < 0.05f && ActivePreset.Value != QualityPreset.Vanilla)
                {
                    RealtimeShadowRadius.Value = 2.5f;
                }
                ConfigSchemaVersion.Value = 7;
            }

            SaveNow();
        }
    }
}
