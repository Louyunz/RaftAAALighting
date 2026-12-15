using System;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.AzureSky;
using UnityEngine.SceneManagement;

namespace RaftAAALighting
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class RaftAAALightingPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.raft.aaalighting";
        public const string PluginName = "Raft AAA Lighting & Shadow Fix";
        public const string PluginVersion = "5.2.0";

        internal static RaftAAALightingPlugin Instance { get; private set; }
        internal static ManualLogSource Log { get; private set; }

        internal ModConfig ModCfg { get; private set; }
        internal WeatherAtmosphereTracker Weather { get; private set; }
        internal RainOcclusionManager RainOcclusion { get; private set; }
        internal DeckPuddleAndRippleManager DeckPuddles { get; private set; }
        internal ShadowBudgetManager Shadows { get; private set; }
        internal PipelineAndVisualsManager Pipeline { get; private set; }
        internal ModernPostProcessManager ModernPost { get; private set; }
        internal AtmosphereAndVolumetricsManager Atmosphere { get; private set; }
        internal VolumetricCloudManager VolumetricClouds { get; private set; }
        internal MaterialRefinementManager Materials { get; private set; }
        internal WaterEnhancementManager Water { get; private set; }
        internal VanillaEngineTurboManager VanillaTurbo { get; private set; }
        internal AdaptivePerformanceGovernor Governor { get; private set; }
        internal ConfigOverlayUI OverlayUI { get; private set; }

        private Harmony _harmony;

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            ModCfg = new ModConfig(Config);
            Weather = new WeatherAtmosphereTracker();
            RainOcclusion = new RainOcclusionManager(ModCfg, Weather);
            DeckPuddles = new DeckPuddleAndRippleManager(ModCfg, Weather, RainOcclusion);
            Shadows = new ShadowBudgetManager(ModCfg);
            Pipeline = new PipelineAndVisualsManager(ModCfg, Weather);
            ModernPost = new ModernPostProcessManager(ModCfg, Weather);
            Atmosphere = new AtmosphereAndVolumetricsManager(ModCfg, Weather, Shadows);
            VolumetricClouds = new VolumetricCloudManager(ModCfg, Weather);
            Materials = new MaterialRefinementManager(ModCfg, Weather, RainOcclusion);
            Water = new WaterEnhancementManager(ModCfg, Weather);
            VanillaTurbo = new VanillaEngineTurboManager(ModCfg);
            Governor = new AdaptivePerformanceGovernor(ModCfg, Shadows, VolumetricClouds, Water, Atmosphere, DeckPuddles);
            OverlayUI = new ConfigOverlayUI(ModCfg, Shadows, Pipeline, VolumetricClouds, Materials, Water, Weather, RainOcclusion, DeckPuddles, VanillaTurbo, Governor);

            SceneManager.sceneLoaded += OnSceneLoaded;

            _harmony = new Harmony(PluginGuid);
            try
            {
                _harmony.PatchAll(typeof(RaftLightingPatches));
                Log.LogInfo(string.Format("{0} v{1} loaded! Press {2} in-game to open lighting panel.", PluginName, PluginVersion, ModCfg.ToggleUIKey.Value));
            }
            catch (Exception ex)
            {
                Log.LogError("Failed to apply Harmony patches: " + ex);
            }
        }

        private void OnApplicationQuit()
        {
            if (OverlayUI != null) OverlayUI.FlushSave();
            if (ModCfg != null) ModCfg.SaveNow();
        }

        private void OnDestroy()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            try
            {
                if (OverlayUI != null) OverlayUI.FlushSave();
                if (ModCfg != null) ModCfg.SaveNow();
                if (Shadows != null)
                {
                    Shadows.Dispose();
                }
                if (VolumetricClouds != null)
                {
                    VolumetricClouds.Dispose();
                }
                if (Atmosphere != null)
                {
                    Atmosphere.Dispose();
                }
                if (ModernPost != null)
                {
                    ModernPost.Dispose();
                }
                CachedPointShadowManager.UnloadSharedBundle();
                if (Materials != null)
                {
                    Materials.RestoreAll();
                    Materials.DisposeGeneratedTextures();
                }
                if (DeckPuddles != null) DeckPuddles.Dispose();
                if (Water != null) Water.Restore();
                if (VanillaTurbo != null) VanillaTurbo.Dispose();
                if (_harmony != null) _harmony.UnpatchSelf();
            }
            catch { }
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            Weather.OnSceneLoaded();
            RainOcclusion.OnSceneLoaded();
            DeckPuddles.OnSceneLoaded();
            Shadows.OnSceneLoaded();
            Pipeline.OnSceneLoaded();
            ModernPost.OnSceneLoaded();
            Atmosphere.OnSceneLoaded();
            VolumetricClouds.OnSceneLoaded();
            Materials.OnSceneLoaded();
            Water.OnSceneLoaded();
            VanillaTurbo.OnSceneLoaded();
            Governor.Reset();
        }

        private void Update()
        {
            Weather.Tick();
            OverlayUI.Update();
        }

        private void LateUpdate()
        {
            Camera cam = Camera.main;
            if (cam == null) return;

            Governor.Tick();
            VanillaTurbo.Tick(cam);
            RainOcclusion.Tick(cam);
            Shadows.Tick(cam);
            ModernPost.Tick(cam);
            Atmosphere.Tick(cam);
            Pipeline.Tick(cam, Shadows.VisibleLights, Shadows.ShadowCastingLights, ModernPost.IsModernAOActive, ModernPost.IsModernUberPostActive, Atmosphere.IsFroxelFogActive);
            VolumetricClouds.Tick(cam);
            Materials.Tick(cam);
            DeckPuddles.Tick(cam);
            Water.Tick();
        }

        private void OnGUI()
        {
            OverlayUI.OnGUI();
        }
    }

    internal static class RaftLightingPatches
    {
        [HarmonyPatch(typeof(SkyManager), "HandleEnvironmentLight")]
        [HarmonyPostfix]
        private static void SkyManager_HandleEnvironmentLight_Postfix(SkyManager __instance)
        {
            var inst = RaftAAALightingPlugin.Instance;
            if (inst != null && inst.Pipeline != null)
                inst.Pipeline.OnSkyEnvironmentLightUpdated(__instance);
        }

        [HarmonyPatch(typeof(AzureSkyController), "UpdateShaderUniforms")]
        [HarmonyPostfix]
        private static void AzureSkyController_UpdateShaderUniforms_Postfix(AzureSkyController __instance)
        {
            var inst = RaftAAALightingPlugin.Instance;
            if (inst != null && inst.Pipeline != null)
            {
                bool cloudsActive = inst.VolumetricClouds != null && inst.VolumetricClouds.IsActive;
                inst.Pipeline.OnAzureSkyUniformsUpdated(__instance, cloudsActive);
            }
        }

        [HarmonyPatch(typeof(LightSingularityManager), "SetLightDefaults")]
        [HarmonyPostfix]
        private static void LightSingularityManager_SetLightDefaults_Postfix(LightSingularity singularity)
        {
            var inst = RaftAAALightingPlugin.Instance;
            if (singularity != null && singularity.LightComponent != null && inst != null && inst.Shadows != null)
                inst.Shadows.RegisterLight(singularity.LightComponent, true);
        }

        [HarmonyPatch(typeof(LightSingularity), "AverageOutSingularityPosition")]
        [HarmonyPostfix]
        private static void LightSingularity_AverageOutSingularityPosition_Postfix(LightSingularity __instance)
        {
            var inst = RaftAAALightingPlugin.Instance;
            if (inst != null && inst.Shadows != null)
            {
                inst.Shadows.NudgeSingularityAwayFromWalls(__instance);
                if (__instance != null)
                    inst.Shadows.InvalidateCachedShadowsNear(__instance.transform.position, 1.0f);
            }
        }

        [HarmonyPatch(typeof(ExtensionMethods), "SetEnabledSafe")]
        [HarmonyPrefix]
        private static bool ExtensionMethods_SetEnabledSafe_Prefix(Behaviour behaviour, bool value)
        {
            if (value && behaviour is Light)
            {
                var inst = RaftAAALightingPlugin.Instance;
                if (inst != null && inst.Shadows != null && inst.Shadows.ShouldSuppressNativeLightEnable((Light)behaviour))
                    return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(LightSingularity), "SetLightActive")]
        [HarmonyPostfix]
        private static void LightSingularity_SetLightActive_Postfix(Light p_light, bool p_value)
        {
            var inst = RaftAAALightingPlugin.Instance;
            if (inst != null && inst.Shadows != null && p_light != null)
                inst.Shadows.OnGameSetLightActive(p_light, p_value);
        }

        [HarmonyPatch(typeof(Door), "Open")]
        [HarmonyPostfix]
        private static void Door_Open_Postfix(Door __instance)
        {
            var inst = RaftAAALightingPlugin.Instance;
            if (inst != null && __instance != null)
            {
                if (inst.VanillaTurbo != null)
                    inst.VanillaTurbo.WakeAnimatorFor(__instance, 1.35f);
                if (inst.Shadows != null)
                    inst.Shadows.PromoteRealtimeForAnimationNear(__instance.transform.position, 2.5f, 0.90f);
            }
        }

        [HarmonyPatch(typeof(Door), "Close")]
        [HarmonyPostfix]
        private static void Door_Close_Postfix(Door __instance)
        {
            var inst = RaftAAALightingPlugin.Instance;
            if (inst != null && __instance != null)
            {
                if (inst.VanillaTurbo != null)
                    inst.VanillaTurbo.WakeAnimatorFor(__instance, 1.35f);
                if (inst.Shadows != null)
                    inst.Shadows.PromoteRealtimeForAnimationNear(__instance.transform.position, 2.5f, 0.90f);
            }
        }

        [HarmonyPatch(typeof(Door), "Animation_DoorClosed")]
        [HarmonyPostfix]
        private static void Door_AnimationClosed_Postfix(Door __instance)
        {
            var inst = RaftAAALightingPlugin.Instance;
            if (inst != null && inst.Shadows != null && __instance != null)
                inst.Shadows.InvalidateCachedShadowsNear(__instance.transform.position, 2.5f);
        }

        [HarmonyPatch(typeof(Storage_Small), "Open")]
        [HarmonyPostfix]
        private static void Storage_Open_Postfix(Storage_Small __instance)
        {
            var inst = RaftAAALightingPlugin.Instance;
            if (inst != null && __instance != null)
            {
                if (inst.VanillaTurbo != null)
                    inst.VanillaTurbo.WakeAnimatorFor(__instance, 1.20f);
                if (inst.Shadows != null)
                    inst.Shadows.PromoteRealtimeForAnimationNear(__instance.transform.position, 2.0f, 0.70f);
            }
        }

        [HarmonyPatch(typeof(Storage_Small), "Close")]
        [HarmonyPostfix]
        private static void Storage_Close_Postfix(Storage_Small __instance)
        {
            var inst = RaftAAALightingPlugin.Instance;
            if (inst != null && __instance != null)
            {
                if (inst.VanillaTurbo != null)
                    inst.VanillaTurbo.WakeAnimatorFor(__instance, 1.20f);
                if (inst.Shadows != null)
                    inst.Shadows.PromoteRealtimeForAnimationNear(__instance.transform.position, 2.0f, 0.70f);
            }
        }

        [HarmonyPatch(typeof(Sail), "Open")]
        [HarmonyPostfix]
        private static void Sail_Open_Postfix(Sail __instance)
        {
            var inst = RaftAAALightingPlugin.Instance;
            if (inst != null && inst.Shadows != null && __instance != null)
            {
                inst.Shadows.PromoteRealtimeForAnimationNear(__instance.transform.position, 4.0f, 1.00f);
            }
        }

        [HarmonyPatch(typeof(Sail), "Close")]
        [HarmonyPostfix]
        private static void Sail_Close_Postfix(Sail __instance)
        {
            var inst = RaftAAALightingPlugin.Instance;
            if (inst != null && inst.Shadows != null && __instance != null)
            {
                inst.Shadows.PromoteRealtimeForAnimationNear(__instance.transform.position, 4.0f, 1.00f);
            }
        }

        [HarmonyPatch(typeof(Sail), "Rotate")]
        [HarmonyPostfix]
        private static void Sail_Rotate_Postfix(Sail __instance)
        {
            var inst = RaftAAALightingPlugin.Instance;
            if (inst != null && inst.Shadows != null && __instance != null)
            {
                inst.Shadows.PromoteRealtimeForAnimationNear(__instance.transform.position, 4.0f, 0.65f);
            }
        }

        [HarmonyPatch(typeof(LightSingularityManager), "OnBlockIsCreated")]
        [HarmonyPostfix]
        private static void LightSingularityManager_OnBlockIsCreated_Postfix(Block p_block)
        {
            var inst = RaftAAALightingPlugin.Instance;
            if (p_block == null || inst == null) return;

            if (inst.Shadows != null)
                inst.Shadows.EnqueueBlock(p_block);
            if (inst.Materials != null)
                inst.Materials.EnqueueBlock(p_block);
            if (inst.VanillaTurbo != null)
                inst.VanillaTurbo.OnBlockCreated(p_block);
            if (inst.RainOcclusion != null)
                inst.RainOcclusion.InvalidateAroundWorldPoint(p_block.transform.position);
        }

        [HarmonyPatch(typeof(BlockCreator), "RemoveBlock")]
        [HarmonyPrefix]
        private static void BlockCreator_RemoveBlock_Prefix(Block block)
        {
            var inst = RaftAAALightingPlugin.Instance;
            if (block == null || inst == null) return;

            if (inst.Shadows != null)
                inst.Shadows.OnBlockRemoved(block);
            if (inst.RainOcclusion != null)
                inst.RainOcclusion.InvalidateAroundWorldPoint(block.transform.position);
        }

        [HarmonyPatch(typeof(Weather_Particle), "Awake")]
        [HarmonyPostfix]
        private static void Weather_Particle_Awake_Postfix(Weather_Particle __instance)
        {
            var inst = RaftAAALightingPlugin.Instance;
            if (__instance != null && inst != null && inst.RainOcclusion != null)
                inst.RainOcclusion.RegisterWeatherParticle(__instance);
        }

        [HarmonyPatch(typeof(Weather_Particle), "StartWeather")]
        [HarmonyPostfix]
        private static void Weather_Particle_StartWeather_Postfix(Weather_Particle __instance)
        {
            var inst = RaftAAALightingPlugin.Instance;
            if (__instance != null && inst != null && inst.RainOcclusion != null)
                inst.RainOcclusion.RegisterWeatherParticle(__instance);
        }

        [HarmonyPatch(typeof(UltimateWater.PlanarReflection), "SetCameraSettings")]
        [HarmonyPostfix]
        private static void PlanarReflection_SetCameraSettings_Postfix(Camera source, Camera destination)
        {
            var inst = RaftAAALightingPlugin.Instance;
            if (inst != null && inst.Water != null)
                inst.Water.OnPlanarSetCameraSettings(source, destination);
        }

        [HarmonyPatch(typeof(UltimateWater.PlanarReflection), "RenderReflection")]
        [HarmonyPrefix]
        private static bool PlanarReflection_RenderReflection_Prefix(Camera camera, Camera reflectionCamera)
        {
            var inst = RaftAAALightingPlugin.Instance;
            if (inst != null && inst.Water != null)
                return inst.Water.OnPlanarRenderReflectionPrefix(camera, reflectionCamera);
            return true;
        }

        [HarmonyPatch(typeof(UltimateWater.PlanarReflection), "RenderReflection")]
        [HarmonyPostfix]
        private static void PlanarReflection_RenderReflection_Postfix(Camera camera, Camera reflectionCamera)
        {
            var inst = RaftAAALightingPlugin.Instance;
            if (inst != null && inst.Water != null)
                inst.Water.OnPlanarRenderReflectionPostfix(camera, reflectionCamera);
        }

        [HarmonyPatch(typeof(GraphicsSettingsBox), "ApplyCustomProperties")]
        [HarmonyPostfix]
        private static void GraphicsSettingsBox_ApplyCustomProperties_Postfix()
        {
            var inst = RaftAAALightingPlugin.Instance;
            if (inst != null && inst.Pipeline != null)
                inst.Pipeline.MarkDirty();
        }

        [HarmonyPatch(typeof(GraphicsSettingsBox), "LoadPostEffectSettings")]
        [HarmonyPostfix]
        private static void GraphicsSettingsBox_LoadPostEffectSettings_Postfix()
        {
            var inst = RaftAAALightingPlugin.Instance;
            if (inst != null && inst.Pipeline != null)
                inst.Pipeline.MarkDirty();
        }

        [HarmonyPatch(typeof(LightFlickering), "Update")]
        [HarmonyPrefix]
        private static bool LightFlickering_Update_Prefix(LightFlickering __instance)
        {
            var inst = RaftAAALightingPlugin.Instance;
            if (inst != null && inst.VanillaTurbo != null && inst.VanillaTurbo.ShouldSkipFarLightFlicker(__instance))
                return false;
            return true;
        }

        [HarmonyPatch(typeof(LightFlickeringNonSingularity), "Update")]
        [HarmonyPrefix]
        private static bool LightFlickeringNonSingularity_Update_Prefix(LightFlickeringNonSingularity __instance)
        {
            var inst = RaftAAALightingPlugin.Instance;
            if (inst != null && inst.VanillaTurbo != null && inst.VanillaTurbo.ShouldSkipFarLightFlicker(__instance))
                return false;
            return true;
        }
    }
}
