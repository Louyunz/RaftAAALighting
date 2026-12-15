using UnityEngine;
using UnityEngine.Rendering;

namespace RaftAAALighting
{
    public sealed partial class ModConfig
    {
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
                    FixHazySun.Value = false;
                    EnableVolumetricClouds.Value = false;
                    EnableCloudShadows.Value = false;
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
                    FixHazySun.Value = true;
                    SunClarity.Value = 0.85f;
                    EnableVolumetricClouds.Value = true;
                    CloudResolutionScale.Value = 0.35f;
                    CloudRaymarchSteps.Value = 24;
                    EnableCloudShadows.Value = true;
                    CloudShadowStrength.Value = 0.72f;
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
                    FixHazySun.Value = true;
                    SunClarity.Value = 0.85f;
                    EnableVolumetricClouds.Value = true;
                    CloudResolutionScale.Value = 0.50f;
                    CloudRaymarchSteps.Value = 32;
                    EnableCloudShadows.Value = true;
                    CloudShadowStrength.Value = 0.78f;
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
                    FixHazySun.Value = true;
                    SunClarity.Value = 0.90f;
                    EnableVolumetricClouds.Value = true;
                    CloudResolutionScale.Value = 0.65f;
                    CloudRaymarchSteps.Value = 44;
                    EnableCloudShadows.Value = true;
                    CloudShadowStrength.Value = 0.85f;
                    break;
            }
            MigrateLegacyConfig();
            SaveNow();
        }

        private void MigrateLegacyConfig()
        {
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
            if (ConfigSchemaVersion.Value < 9)
            {
                // Auto-migrate sun shadow biases to balanced leak-free + zero-acne values
                if (SunShadowBias.Value >= 0.018f || SunShadowBias.Value <= 0.006f)
                {
                    SunShadowBias.Value = 0.010f;
                }
                if (SunShadowNormalBias.Value >= 0.12f || SunShadowNormalBias.Value <= 0.035f)
                {
                    SunShadowNormalBias.Value = 0.05f;
                }
                ConfigSchemaVersion.Value = 9;
            }
        }
    }
}
