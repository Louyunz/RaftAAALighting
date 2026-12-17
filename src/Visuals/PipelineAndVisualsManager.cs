using System.Reflection;
using UnityEngine;
using UnityEngine.AzureSky;
using UnityEngine.PostProcessing;

namespace RaftAAALighting
{
    public sealed class PipelineAndVisualsManager
    {
        private static readonly MethodInfo MethodVlrChangeResolution =
            typeof(VolumetricLightRenderer).GetMethod("ChangeResolution", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        // AzureSky global shader uniform IDs (verified from Assembly-CSharp.dll)
        private static readonly int IdAzureKm = Shader.PropertyToID("_Azure_Km");
        private static readonly int IdAzureBm = Shader.PropertyToID("_Azure_Bm");
        private static readonly int IdAzureScattering = Shader.PropertyToID("_Azure_Scattering");
        private static readonly int IdAzureSunDiskIntensity = Shader.PropertyToID("_Azure_SunDiskIntensity");
        private static readonly int IdAzureFogBlend = Shader.PropertyToID("_Azure_FogBlend");
        private static readonly int IdAzureHeightFogBlend = Shader.PropertyToID("_Azure_HeightFogBlend");
        private static readonly int IdAzureDynCloudDensity = Shader.PropertyToID("_Azure_DynamicCloudLayer1Density");
        private static readonly int IdAzureStaticCloudIntensity = Shader.PropertyToID("_Azure_StaticCloudIntensity");

        private readonly ModConfig _cfg;
        private readonly WeatherAtmosphereTracker _weather;

        // Cached camera & profile snapshots for clean Vanilla restore
        private Camera _lastCam;
        private PostProcessingBehaviour _cachedPPB;
        private VolumetricLightRenderer _cachedVLR;
        private RenderingPath _lastActualPath = (RenderingPath)(-99);
        private RenderingPath _origRenderingPath;
        private bool _origAllowHDR;
        private bool _origAllowMSAA;
        private DepthTextureMode _origDepthMode;
        private bool _camCaptured;

        private bool _qualityCaptured;
        private ShadowProjection _origShadowProjection;
        private Vector3 _origCascade4Split;
        private int _origShadowCascades;
        private int _origPixelLightCount;
        private float _origReflectionIntensity;
        private int _origReflectionBounces;
        private bool _origVlrEnabled = true;
        private bool _vlrCaptured;

        private PostProcessingProfile _lastProfile;
        private bool _profileCaptured;
        private bool _origCGEnabled;
        private ColorGradingModel.Settings _origCGSettings;
        private bool _origBloomEnabled;
        private BloomModel.Settings _origBloomSettings;
        private bool _origAOEnabled;
        private AmbientOcclusionModel.Settings _origAOSettings;
        private bool _origAAEnabled;
        private AntialiasingModel.Settings _origAASettings;
        private bool _origDitherEnabled;
        private bool _origVignetteEnabled;
        private VignetteModel.Settings _origVignetteSettings;
        private bool _origSSREnabled;
        private ScreenSpaceReflectionModel.Settings _origSSRSettings;

        // Directional sun/moon light tracking
        private Light _sunLight;
        private float _origSunBias;
        private float _origSunNormalBias;
        private bool _sunCaptured;
        private float _nextSunScanTime;

        // Directional VolumetricLight skybox haze control
        private VolumetricLight _sunVolLight;
        private bool _sunVolCaptured;
        private float _origSunVolScattering;
        private float _origSunVolSkyboxExtinction;

        // Indoor ambient attenuation probe (7-ray hemisphere, amortized every 0.15s)
        private static readonly Vector3[] ProbeDirs = new Vector3[]
        {
            Vector3.up,
            new Vector3( 0.707f, 0.707f,  0.000f),
            new Vector3(-0.707f, 0.707f,  0.000f),
            new Vector3( 0.000f, 0.707f,  0.707f),
            new Vector3( 0.000f, 0.707f, -0.707f),
            new Vector3( 0.500f, 0.707f,  0.500f),
            new Vector3(-0.500f, 0.707f, -0.500f)
        };
        private float _nextProbeTime;
        private float _targetIndoorFactor;
        private int _lastShadowLightCount;
        public float IndoorFactor { get; private set; }
        public string ActiveRenderingPathName { get; private set; }

        private float _lastAppliedRainSSR = -1f;
        private bool _lastModernAOActive;
        private bool _lastModernUberActive;
        private bool _lastFroxelActive;
        private bool _dirty = true;

        public PipelineAndVisualsManager(ModConfig cfg, WeatherAtmosphereTracker weather)
        {
            _cfg = cfg;
            _weather = weather;
            ActiveRenderingPathName = "Unknown";
        }

        public void MarkDirty()
        {
            _dirty = true;
        }

        public void OnSceneLoaded()
        {
            _lastCam = null;
            _cachedPPB = null;
            _cachedVLR = null;
            _vlrCaptured = false;
            _lastFroxelActive = false;
            _lastActualPath = (RenderingPath)(-99);
            _camCaptured = false;
            _lastProfile = null;
            _profileCaptured = false;
            _sunLight = null;
            _sunCaptured = false;
            _sunVolLight = null;
            _sunVolCaptured = false;
            _nextSunScanTime = 0f;
            IndoorFactor = 0f;
            _targetIndoorFactor = 0f;
            _dirty = true;
        }

        public void Tick(Camera cam, int visiblePointLights, int activeShadowLights, bool modernAOActive = false, bool modernUberPostActive = false, bool froxelFogActive = false)
        {
            if (cam == null) return;
            _lastShadowLightCount = activeShadowLights;

            if (modernAOActive != _lastModernAOActive || modernUberPostActive != _lastModernUberActive || froxelFogActive != _lastFroxelActive)
            {
                _lastModernAOActive = modernAOActive;
                _lastModernUberActive = modernUberPostActive;
                _lastFroxelActive = froxelFogActive;
                _dirty = true;
            }

            if (!_qualityCaptured)
            {
                _origShadowProjection = QualitySettings.shadowProjection;
                _origCascade4Split = QualitySettings.shadowCascade4Split;
                _origShadowCascades = QualitySettings.shadowCascades;
                _origPixelLightCount = QualitySettings.pixelLightCount;
                _origReflectionIntensity = RenderSettings.reflectionIntensity;
                _origReflectionBounces = RenderSettings.reflectionBounces;
                _qualityCaptured = true;
            }

            if (cam != _lastCam)
            {
                _lastCam = cam;
                _cachedPPB = cam.GetComponent<PostProcessingBehaviour>();
                _cachedVLR = cam.GetComponent<VolumetricLightRenderer>();
                _origRenderingPath = cam.renderingPath;
                _origAllowHDR = cam.allowHDR;
                _origAllowMSAA = cam.allowMSAA;
                _origDepthMode = cam.depthTextureMode;
                _camCaptured = true;
                _dirty = true;
            }

            ApplyCameraPipeline(cam, visiblePointLights);
            ApplyDirectionalShadows();
            ApplyPostProcessing(cam);
            ApplyVolumetricOptimization(cam);
            UpdateIndoorProbe(cam);

            RenderingPath curPath = cam.actualRenderingPath;
            if (curPath != _lastActualPath)
            {
                _lastActualPath = curPath;
                ActiveRenderingPathName = curPath.ToString();
            }
            _dirty = false;
        }

        private void ApplyCameraPipeline(Camera cam, int visiblePointLights)
        {
            PipelineMode mode = _cfg.RenderingPipelineMode.Value;
            switch (mode)
            {
                case PipelineMode.KeepDefault:
                    if (_dirty && _camCaptured)
                    {
                        cam.renderingPath = _origRenderingPath;
                        cam.allowHDR = _origAllowHDR;
                        cam.allowMSAA = _origAllowMSAA;
                        cam.depthTextureMode = _origDepthMode;
                        QualitySettings.pixelLightCount = _origPixelLightCount;
                    }
                    break;

                case PipelineMode.DeferredShading:
                    if (cam.renderingPath != RenderingPath.DeferredShading)
                        cam.renderingPath = RenderingPath.DeferredShading;
                    cam.allowHDR = _cfg.EnableHDR.Value;
                    cam.allowMSAA = false; // Deferred + TAA require MSAA off
                    break;
            }

            // In DeferredShading, Unity already has G-Buffer depth & normals;
            // do NOT add DepthTextureMode.DepthNormals (it causes an extra redundant geometry pass).
            if (cam.actualRenderingPath != RenderingPath.DeferredShading)
            {
                if (_cfg.EnableAAAVisuals.Value && _cfg.EnableContactAO.Value)
                {
                    if ((cam.depthTextureMode & DepthTextureMode.DepthNormals) == 0)
                    {
                        cam.depthTextureMode |= DepthTextureMode.DepthNormals;
                    }
                }
                else if (_dirty && _camCaptured && !_cfg.EnableAAAVisuals.Value)
                {
                    cam.depthTextureMode = _origDepthMode;
                }
            }
        }

        private void ApplyDirectionalShadows()
        {
            if (_cfg.StableShadowCascades.Value)
            {
                if (QualitySettings.shadowProjection != ShadowProjection.StableFit)
                    QualitySettings.shadowProjection = ShadowProjection.StableFit;

                int targetCascades = _cfg.SunShadowCascadesMode.Value;
                if (targetCascades == 2 || targetCascades == 4)
                {
                    if (QualitySettings.shadowCascades != targetCascades)
                        QualitySettings.shadowCascades = targetCascades;
                }
                else if (_dirty && _qualityCaptured && QualitySettings.shadowCascades != _origShadowCascades)
                {
                    QualitySettings.shadowCascades = _origShadowCascades;
                }

                if (QualitySettings.shadowCascades == 4)
                {
                    // Tight Cascade 0 (4.5%) gives ultra-high texel density around the raft to prevent floor/wall sun leaks
                    Vector3 targetSplit = new Vector3(0.045f, 0.18f, 0.46f);
                    if ((QualitySettings.shadowCascade4Split - targetSplit).sqrMagnitude > 0.0001f)
                        QualitySettings.shadowCascade4Split = targetSplit;
                }
                else if (QualitySettings.shadowCascades == 2)
                {
                    // 2-cascade High-FPS split: keep 22% near cascade razor-sharp around raft (Contact Shadows cover micro-details!)
                    if (Mathf.Abs(QualitySettings.shadowCascade2Split - 0.22f) > 0.005f)
                        QualitySettings.shadowCascade2Split = 0.22f;
                }
            }
            else if (_dirty && _qualityCaptured)
            {
                QualitySettings.shadowProjection = _origShadowProjection;
                QualitySettings.shadowCascade4Split = _origCascade4Split;
                if (_cfg.SunShadowCascadesMode.Value == 2)
                    QualitySettings.shadowCascades = 2;
                else if (_cfg.SunShadowCascadesMode.Value == 4)
                    QualitySettings.shadowCascades = 4;
                else
                    QualitySettings.shadowCascades = _origShadowCascades;
            }

            // Locate main directional sun/moon light
            if (_sunLight == null && Time.unscaledTime >= _nextSunScanTime)
            {
                _nextSunScanTime = Time.unscaledTime + 2.0f;
                if (RenderSettings.sun != null)
                {
                    _sunLight = RenderSettings.sun;
                }
                else
                {
                    Light[] lights = Object.FindObjectsOfType<Light>();
                    for (int i = 0; i < lights.Length; i++)
                    {
                        if (lights[i] != null && lights[i].type == LightType.Directional && lights[i].isActiveAndEnabled)
                        {
                            _sunLight = lights[i];
                            break;
                        }
                    }
                }

                if (_sunLight != null)
                {
                    _origSunBias = _sunLight.shadowBias;
                    _origSunNormalBias = _sunLight.shadowNormalBias;
                    _sunCaptured = true;

                    _sunVolLight = _sunLight.GetComponent<VolumetricLight>();
                    if (_sunVolLight != null)
                    {
                        _origSunVolScattering = _sunVolLight.ScatteringCoef;
                        _origSunVolSkyboxExtinction = _sunVolLight.SkyboxExtinctionCoef;
                        _sunVolCaptured = true;
                    }
                }
            }

            if (_sunLight != null)
            {
                if (_cfg.StableShadowCascades.Value)
                {
                    _sunLight.shadowBias = _cfg.SunShadowBias.Value;
                    _sunLight.shadowNormalBias = _cfg.SunShadowNormalBias.Value;
                    _sunLight.shadowNearPlane = 0.10f;
                }
                else if (_dirty && _sunCaptured)
                {
                    _sunLight.shadowBias = _origSunBias;
                    _sunLight.shadowNormalBias = _origSunNormalBias;
                }

                // Fix hazy/foggy sun glare from directional VolumetricLight on clear days
                if (_sunVolLight != null && _sunVolCaptured)
                {
                    if (_cfg.FixHazySun.Value)
                    {
                        float clearness = _weather != null
                            ? Mathf.Clamp01(_weather.SunVisibility * (1f - _weather.FogFactor * 0.85f))
                            : 1f;
                        float clarity = Mathf.Clamp01(_cfg.SunClarity.Value);
                        float t = clearness * clarity;
                        _sunVolLight.ScatteringCoef = Mathf.Lerp(_origSunVolScattering, _origSunVolScattering * 0.22f, t);
                        _sunVolLight.SkyboxExtinctionCoef = Mathf.Lerp(_origSunVolSkyboxExtinction, _origSunVolSkyboxExtinction * 0.15f, t);
                    }
                    else if (_dirty)
                    {
                        _sunVolLight.ScatteringCoef = _origSunVolScattering;
                        _sunVolLight.SkyboxExtinctionCoef = _origSunVolSkyboxExtinction;
                    }
                }

                // Bold weather & night directional sun/moonlight scaling (AzureSky sets intensity fresh in Update(), so LateUpdate scale is feedback-free)
                if (_cfg.EnableAAAVisuals.Value && _weather != null && Time.deltaTime > 0f)
                {
                    float overcast = _weather.StormOvercastFactor;
                    float night = _weather.NightFactor;
                    float weatherMul = Mathf.Lerp(1.0f, 0.30f, overcast * Mathf.Clamp01(_cfg.RainWeatherDimming.Value / 0.65f));
                    float nightMul = Mathf.Lerp(1.0f, 0.55f, night * Mathf.Clamp01(-_cfg.NightDarknessOffset.Value / 0.62f));
                    _sunLight.intensity *= weatherMul * nightMul;
                    _sunLight.shadowStrength = Mathf.Lerp(1.0f, 0.38f, overcast);
                }
            }
        }

        private void ApplyPostProcessing(Camera cam)
        {
            if (_cachedPPB == null) _cachedPPB = cam.GetComponent<PostProcessingBehaviour>();
            PostProcessingBehaviour ppb = _cachedPPB;
            if (ppb == null || ppb.profile == null) return;

            PostProcessingProfile profile = ppb.profile;
            if (profile != _lastProfile)
            {
                _lastProfile = profile;
                CaptureProfileSnapshot(profile);
                _dirty = true;
            }

            float rainWet = (_weather != null && _cfg.EnableRainWetSurfaces.Value) ? _weather.Wetness : 0f;
            if (Mathf.Abs(rainWet - _lastAppliedRainSSR) > 0.08f)
            {
                _lastAppliedRainSSR = rainWet;
                _dirty = true;
            }

            if (!_dirty) return;

            if (!_cfg.EnableAAAVisuals.Value)
            {
                RestoreProfileSnapshot(profile);
                return;
            }

            bool isDeferred = cam.actualRenderingPath == RenderingPath.DeferredShading;

            // 1. Color Grading (delegated to Modern Uber-Post AgX when active -> 0 legacy cost!)
            if (profile.colorGrading != null)
            {
                if (_lastModernUberActive)
                {
                    profile.colorGrading.enabled = false;
                }
                else
                {
                    ColorStyle style = _cfg.ColorGradingStyle.Value;
                    if (style == ColorStyle.VanillaColor)
                    {
                        profile.colorGrading.enabled = _origCGEnabled;
                        profile.colorGrading.settings = _origCGSettings;
                    }
                    else
                    {
                        profile.colorGrading.enabled = true;
                        ColorGradingModel.Settings cg = profile.colorGrading.settings;
                        if (style == ColorStyle.BSLVibrant)
                        {
                            // Neutral filmic tonemapper with extended white shoulder so bright sky & sun never clip to white
                            cg.tonemapping.tonemapper = ColorGradingModel.Tonemapper.Neutral;
                            cg.tonemapping.neutralBlackIn = 0.015f;
                            cg.tonemapping.neutralWhiteIn = 14.0f;
                            cg.tonemapping.neutralBlackOut = 0.0f;
                            cg.tonemapping.neutralWhiteOut = 10.0f;
                            cg.tonemapping.neutralWhiteLevel = 4.2f;
                            cg.tonemapping.neutralWhiteClip = 12.0f;

                            cg.basic.contrast = _cfg.Contrast.Value;
                            cg.basic.saturation = _cfg.Saturation.Value;
                            cg.basic.temperature = _cfg.WarmthTemperature.Value;

                            // BSL signature color balance: crisp cool-blue shadows, rich midtones, gentle warm highlights (no highlight clip)
                            cg.colorWheels.mode = ColorGradingModel.ColorWheelMode.Linear;
                            cg.colorWheels.linear.lift = new Color(0.955f, 0.985f, 1.045f, 0.0f);
                            cg.colorWheels.linear.gamma = new Color(1.002f, 1.000f, 0.994f, 0.0f);
                            cg.colorWheels.linear.gain = new Color(1.010f, 1.000f, 0.985f, 0.0f);
                        }
                        else // ACESFilmic
                        {
                            cg.tonemapping.tonemapper = ColorGradingModel.Tonemapper.ACES;
                            cg.basic.contrast = _cfg.Contrast.Value;
                            cg.basic.saturation = _cfg.Saturation.Value;
                            cg.basic.temperature = _cfg.WarmthTemperature.Value;
                            cg.colorWheels.mode = ColorGradingModel.ColorWheelMode.Linear;
                            cg.colorWheels.linear.lift = new Color(1f, 1f, 1f, 0.025f);
                            cg.colorWheels.linear.gamma = new Color(1f, 1f, 1f, 0.01f);
                            cg.colorWheels.linear.gain = new Color(1f, 1f, 1f, 0.0f);
                        }
                        profile.colorGrading.settings = cg;
                    }
                }
            }

            // 2. Dreamy Sunlit Bloom (delegated to Modern Dual-Kawase Bloom when active -> 0 legacy cost!)
            if (profile.bloom != null)
            {
                if (_lastModernUberActive)
                {
                    profile.bloom.enabled = false;
                }
                else
                {
                    profile.bloom.enabled = _cfg.EnableFilmicBloom.Value;
                    if (_cfg.EnableFilmicBloom.Value)
                    {
                        BloomModel.Settings bs = profile.bloom.settings;
                        bs.bloom.intensity = _cfg.BloomIntensity.Value;
                        bs.bloom.threshold = _cfg.FixHazySun.Value
                            ? Mathf.Max(_cfg.BloomThreshold.Value, 1.55f)
                            : _cfg.BloomThreshold.Value;
                        bs.bloom.softKnee = _cfg.FixHazySun.Value ? 0.24f : 0.42f;
                        bs.bloom.radius = _cfg.FixHazySun.Value ? 3.1f : 4.5f;
                        bs.bloom.antiFlicker = true;
                        profile.bloom.settings = bs;
                    }
                }
            }

            // 3. Contact Ambient Occlusion (delegated to Compute XeGTAO when active -> 0 legacy SSAO cost!)
            if (profile.ambientOcclusion != null)
            {
                if (_lastModernAOActive)
                {
                    profile.ambientOcclusion.enabled = false;
                }
                else
                {
                    profile.ambientOcclusion.enabled = _cfg.EnableContactAO.Value;
                    if (_cfg.EnableContactAO.Value)
                    {
                        AmbientOcclusionModel.Settings ao = profile.ambientOcclusion.settings;
                        ao.intensity = _cfg.AOIntensity.Value;
                        ao.radius = _cfg.AORadius.Value;
                        ao.sampleCount = _cfg.ActivePreset.Value == QualityPreset.Performance
                            ? AmbientOcclusionModel.SampleCount.Lowest
                            : (_cfg.ActivePreset.Value == QualityPreset.AAAUltra
                                ? AmbientOcclusionModel.SampleCount.Medium
                                : AmbientOcclusionModel.SampleCount.Low);
                        ao.downsampling = _cfg.AODownsampling.Value;
                        ao.ambientOnly = isDeferred;
                        ao.forceForwardCompatibility = !isDeferred;
                        ao.highPrecision = false;
                        profile.ambientOcclusion.settings = ao;
                    }
                }
            }

            // 4. Anti-Aliasing (TAA / FXAA)
            if (profile.antialiasing != null)
            {
                AAMode aaMode = _cfg.AntiAliasing.Value;
                if (aaMode == AAMode.KeepDefault)
                {
                    profile.antialiasing.enabled = _origAAEnabled;
                    profile.antialiasing.settings = _origAASettings;
                }
                else if (aaMode == AAMode.FXAA)
                {
                    profile.antialiasing.enabled = true;
                    AntialiasingModel.Settings aa = profile.antialiasing.settings;
                    aa.method = AntialiasingModel.Method.Fxaa;
                    aa.fxaaSettings.preset = AntialiasingModel.FxaaPreset.Quality;
                    profile.antialiasing.settings = aa;
                }
                else if (aaMode == AAMode.TAA)
                {
                    profile.antialiasing.enabled = true;
                    AntialiasingModel.Settings aa = profile.antialiasing.settings;
                    aa.method = AntialiasingModel.Method.Taa;
                    aa.taaSettings.jitterSpread = 0.65f;
                    aa.taaSettings.sharpen = 0.35f;
                    aa.taaSettings.stationaryBlending = 0.94f;
                    aa.taaSettings.motionBlending = 0.82f;
                    profile.antialiasing.settings = aa;
                }
            }

            // 5. Dithering (handled inside Modern Uber-Post when active)
            if (profile.dithering != null)
            {
                profile.dithering.enabled = !_lastModernUberActive && _cfg.EnableDithering.Value;
            }

            // 6. Subtle Cinematic Vignette (handled inside Modern Uber-Post when active)
            if (profile.vignette != null)
            {
                if (_lastModernUberActive)
                {
                    profile.vignette.enabled = false;
                }
                else
                {
                    profile.vignette.enabled = _cfg.EnableSubtleVignette.Value;
                    if (_cfg.EnableSubtleVignette.Value)
                    {
                        VignetteModel.Settings v = profile.vignette.settings;
                        v.mode = VignetteModel.Mode.Classic;
                        v.color = Color.black;
                        v.center = new Vector2(0.5f, 0.5f);
                        v.intensity = _cfg.VignetteIntensity.Value;
                        v.smoothness = 0.45f;
                        v.roundness = 1.0f;
                        v.rounded = false;
                        profile.vignette.settings = v;
                    }
                }
            }

            // 7. Screen-Space Reflections (only when Deferred Shading is active)
            if (profile.screenSpaceReflection != null)
            {
                bool ssrActive = isDeferred && _cfg.EnableSSRInDeferred.Value;
                profile.screenSpaceReflection.enabled = ssrActive;
                if (ssrActive)
                {
                    ScreenSpaceReflectionModel.Settings ssr = profile.screenSpaceReflection.settings;
                    ssr.reflection.blendType = ScreenSpaceReflectionModel.SSRReflectionBlendType.PhysicallyBased;
                    ssr.reflection.reflectionQuality = _cfg.SSRHighQuality.Value
                        ? ScreenSpaceReflectionModel.SSRResolution.High
                        : ScreenSpaceReflectionModel.SSRResolution.Low;
                    ssr.reflection.maxDistance = _cfg.SSRMaxDistance.Value;
                    ssr.reflection.iterationCount = _cfg.SSRHighQuality.Value ? 80 : 40;
                    ssr.reflection.stepSize = _cfg.SSRHighQuality.Value ? 3 : 5;
                    ssr.reflection.widthModifier = 0.5f;
                    ssr.reflection.reflectionBlur = 1.1f;
                    ssr.reflection.reflectBackfaces = false;
                    float wetBoost = (_weather != null && _cfg.EnableRainWetSurfaces.Value)
                        ? (1f + _weather.Wetness * 0.45f)
                        : 1f;
                    ssr.intensity.reflectionMultiplier = Mathf.Clamp(_cfg.SSRIntensity.Value * wetBoost, 0.1f, 1.8f);
                    ssr.intensity.fadeDistance = _cfg.SSRMaxDistance.Value * 0.85f;
                    ssr.intensity.fresnelFade = 1.0f;
                    ssr.intensity.fresnelFadePower = 1.15f;
                    ssr.screenEdgeMask.intensity = 0.08f;
                    profile.screenSpaceReflection.settings = ssr;
                }
            }

            // 8. Global Environment Reflection Probe Boost
            if (_qualityCaptured)
            {
                RenderSettings.reflectionIntensity = Mathf.Clamp(_origReflectionIntensity * _cfg.EnvironmentReflectionBoost.Value, 0.2f, 2.0f);
                RenderSettings.reflectionBounces = _cfg.EnvironmentReflectionBoost.Value > 1.01f ? 2 : _origReflectionBounces;
            }
        }

        private void ApplyVolumetricOptimization(Camera cam)
        {
            if (!_dirty) return;
            if (_cachedVLR == null) _cachedVLR = cam.GetComponent<VolumetricLightRenderer>();
            if (_cachedVLR == null) return;

            if (!_vlrCaptured)
            {
                _origVlrEnabled = _cachedVLR.enabled;
                _vlrCaptured = true;
            }

            // CRITICAL 2K 144Hz FIX: When modern 3D Froxel Volumetric Fog is active, disable Raft's redundant
            // legacy VolumetricLightRenderer so we never pay for TWO volumetric fog pipelines simultaneously (~0.6ms saved)!
            if (_lastFroxelActive)
            {
                if (_cachedVLR.enabled)
                    _cachedVLR.enabled = false;
                return;
            }

            if (_cachedVLR.enabled != _origVlrEnabled)
            {
                _cachedVLR.enabled = _origVlrEnabled;
            }

            if (_cfg.OptimizeVolumetricResolution.Value && _cachedVLR.Resolution != VolumetricLightRenderer.VolumtericResolution.Quarter)
            {
                _cachedVLR.Resolution = VolumetricLightRenderer.VolumtericResolution.Quarter;
                // Reallocate quarter-res buffers immediately so VolumetricLightRenderer.OnRenderImage never hits a null _quarterDepthBuffer!
                if (MethodVlrChangeResolution != null && _cachedVLR.isActiveAndEnabled)
                {
                    try { MethodVlrChangeResolution.Invoke(_cachedVLR, null); } catch { }
                }
            }
        }

        private void UpdateIndoorProbe(Camera cam)
        {
            // Only cast indoor ambient rays when indoor ambient darkening is actually enabled!
            if (!_cfg.EnableAAAVisuals.Value || !_cfg.EnableIndoorAmbientDarkening.Value)
            {
                if (IndoorFactor > 0f)
                {
                    IndoorFactor = Mathf.MoveTowards(IndoorFactor, 0f, Time.unscaledDeltaTime * 3f);
                }
                return;
            }

            float now = Time.unscaledTime;
            if (now >= _nextProbeTime)
            {
                _nextProbeTime = now + 0.15f;
                Vector3 origin = cam.transform.position;
                int mask = LayerMasks.MASK_Block | LayerMasks.MASK_Obstruction;

                int hits = 0;
                bool overheadHit = false;
                for (int i = 0; i < ProbeDirs.Length; i++)
                {
                    if (Physics.Raycast(origin, ProbeDirs[i], 10f, mask, QueryTriggerInteraction.Ignore))
                    {
                        hits++;
                        if (i == 0) overheadHit = true;
                    }
                }

                // Weight overhead roof hit strongly so stepping under a solid roof feels immediately sheltered
                float raw = (float)hits / ProbeDirs.Length;
                if (overheadHit) raw = Mathf.Clamp01(raw * 0.75f + 0.30f);
                _targetIndoorFactor = raw;
            }

            IndoorFactor = Mathf.Lerp(IndoorFactor, _targetIndoorFactor, Mathf.Clamp01(Time.unscaledDeltaTime * 4.5f));
        }

        /// <summary>
        /// Called via Harmony Postfix right after AzureSkyController.UpdateShaderUniforms()
        /// to clear excessive Mie/fog haze around the sun on clear days and suppress AzureSky's
        /// flat 2D cloud veil when 3D Volumetric Clouds are active.
        /// </summary>
        public void OnAzureSkyUniformsUpdated(AzureSkyController sky, bool volumetricCloudsActive)
        {
            if (sky == null) return;

            if (_cfg.FixHazySun.Value)
            {
                float clearness = _weather != null
                    ? Mathf.Clamp01(_weather.SunVisibility * (1f - _weather.FogFactor * 0.85f))
                    : 1f;
                float clarity = Mathf.Clamp01(_cfg.SunClarity.Value);
                float t = clearness * clarity;

                if (t > 0.001f)
                {
                    // Cut milky Mie scattering veil around the sun while keeping a clean crisp aureole
                    Vector4 bm = Shader.GetGlobalVector(IdAzureBm);
                    float bmScale = Mathf.Lerp(1.0f, 0.34f, t);
                    Shader.SetGlobalVector(IdAzureBm, new Vector4(bm.x * bmScale, bm.y * bmScale, bm.z * bmScale, bm.w));

                    float km = Shader.GetGlobalFloat(IdAzureKm);
                    Shader.SetGlobalFloat(IdAzureKm, km * Mathf.Lerp(1.0f, 0.52f, t));

                    float scat = Shader.GetGlobalFloat(IdAzureScattering);
                    Shader.SetGlobalFloat(IdAzureScattering, scat * Mathf.Lerp(1.0f, 0.78f, t));

                    // Reduce clear-day sky fog-blend bleed so horizon haze doesn't wash over the sun
                    float fogBlend = Shader.GetGlobalFloat(IdAzureFogBlend);
                    Shader.SetGlobalFloat(IdAzureFogBlend, fogBlend * Mathf.Lerp(1.0f, 0.45f, t));

                    float hFogBlend = Shader.GetGlobalFloat(IdAzureHeightFogBlend);
                    Shader.SetGlobalFloat(IdAzureHeightFogBlend, hFogBlend * Mathf.Lerp(1.0f, 0.50f, t));
                }
            }

            // Boost solar disk intensity in HDR so AgX/ACES tonemapping renders a blazing radiant sun instead of a dim grey disc!
            if (_cfg.EnableAAAVisuals.Value && _cfg.EnableHDR.Value)
            {
                float clearSun = _weather != null
                    ? Mathf.Clamp01(_weather.SunVisibility * (1f - _weather.FogFactor * 0.85f) * (1f - _weather.NightFactor))
                    : 1f;
                float sunDisk = Shader.GetGlobalFloat(IdAzureSunDiskIntensity);
                if (sunDisk > 0.01f && clearSun > 0.01f)
                {
                    float hdrBoost = Mathf.Lerp(1.0f, 1.9f * Mathf.Clamp(_cfg.SunBrightness.Value, 0.5f, 3.5f), clearSun);
                    Shader.SetGlobalFloat(IdAzureSunDiskIntensity, Mathf.Min(sunDisk * hdrBoost, 7.5f));
                }
            }

            // In thick rain/fog/snow overcast, completely hide the sun disk & solar forward glare behind the clouds
            if (_weather != null)
            {
                float overcastHide = Mathf.Clamp01(Mathf.Max(_weather.StormOvercastFactor, _weather.FogFactor));
                if (overcastHide > 0.25f)
                {
                    float sunSuppress = Mathf.InverseLerp(0.25f, 0.78f, overcastHide);
                    float sunDisk = Shader.GetGlobalFloat(IdAzureSunDiskIntensity);
                    Shader.SetGlobalFloat(IdAzureSunDiskIntensity, sunDisk * (1.0f - sunSuppress));

                    Vector4 bm = Shader.GetGlobalVector(IdAzureBm);
                    float bmKeep = Mathf.Lerp(1.0f, 0.18f, sunSuppress);
                    Shader.SetGlobalVector(IdAzureBm, new Vector4(bm.x * bmKeep, bm.y * bmKeep, bm.z * bmKeep, bm.w));
                }
            }

            // When 3D Volumetric Clouds are active, cleanly hide AzureSky's flat 2D skybox cloud layer
            // (decompiled AzureSkyController: _Azure_DynamicCloudLayer1Density = Lerp(25, 0, density), so 25 = hidden!)
            if (volumetricCloudsActive)
            {
                Shader.SetGlobalFloat(IdAzureDynCloudDensity, 25.0f);
                Shader.SetGlobalFloat(IdAzureStaticCloudIntensity, 0.0f);
            }
        }

        /// <summary>
        /// Called via Harmony Postfix right after SkyManager.HandleEnvironmentLight()
        /// so Raft's per-frame postExposure & RenderSettings.ambient* updates compose cleanly with AAA visuals.
        /// </summary>
        public void OnSkyEnvironmentLightUpdated(SkyManager sky)
        {
            if (!_cfg.EnableAAAVisuals.Value || sky == null) return;

            // 1. Preserve Raft's day/night postExposure curve + apply BOLD night moonlight darkening & moody rain/fog atmosphere
            if (sky.postProcessingProfile != null && sky.postProcessingProfile.colorGrading != null)
            {
                ColorGradingModel.Settings cg = sky.postProcessingProfile.colorGrading.settings;
                float nightFactor = _weather != null ? _weather.NightFactor : 0f;
                float overcastFactor = _weather != null ? _weather.StormOvercastFactor : 0f;
                float fogFactor = _weather != null ? _weather.FogFactor : 0f;

                float nightOffset = _cfg.NightDarknessOffset.Value * nightFactor;
                float rainDimOffset = -_cfg.RainWeatherDimming.Value * overcastFactor;

                if (_cfg.ColorGradingStyle.Value != ColorStyle.VanillaColor)
                {
                    float toneComp = _cfg.ColorGradingStyle.Value == ColorStyle.ACESFilmic ? 0.05f : 0.0f;
                    cg.basic.postExposure += _cfg.ExposureBias.Value + toneComp + nightOffset + rainDimOffset;
                    // Bold weather color shift: warm golden BSL sunlight on clear days -> cool slate-blue stormy mood in rain/fog!
                    cg.basic.temperature = _cfg.WarmthTemperature.Value - (0.16f * overcastFactor);
                    cg.basic.saturation = Mathf.Clamp(_cfg.Saturation.Value - (0.26f * overcastFactor), 0.65f, 1.50f);
                    cg.basic.contrast = Mathf.Clamp(_cfg.Contrast.Value - (0.08f * fogFactor), 0.80f, 1.40f);
                    cg.tonemapping.tonemapper = _cfg.ColorGradingStyle.Value == ColorStyle.ACESFilmic
                        ? ColorGradingModel.Tonemapper.ACES
                        : ColorGradingModel.Tonemapper.Neutral;
                }
                else
                {
                    cg.basic.postExposure += nightOffset + rainDimOffset;
                }

                sky.postProcessingProfile.colorGrading.settings = cg;
            }

            // 2. Unified indoor/outdoor ambient handling
            // NOTE: Never multiply RenderSettings.ambient* by > 1.0 or add cumulatively every frame,
            // because SkyManager.HandleEnvironmentLight lerps from RenderSettings.ambient* (which would cause exponential overflow!).
            if (_cfg.EnableIndoorAmbientDarkening.Value && IndoorFactor > 0.01f)
            {
                float minFactor = Mathf.Clamp(_cfg.IndoorAmbientMinFactor.Value, 0.70f, 1.0f);
                float mul = Mathf.Lerp(1f, minFactor, IndoorFactor);
                RenderSettings.ambientSkyColor = ScaleAmbient(RenderSettings.ambientSkyColor, mul);
                RenderSettings.ambientEquatorColor = ScaleAmbient(RenderSettings.ambientEquatorColor, mul * 0.95f + 0.05f);
                RenderSettings.ambientGroundColor = ScaleAmbient(RenderSettings.ambientGroundColor, mul);
            }
        }

        private static Color ScaleAmbient(Color c, float mul)
        {
            return new Color(c.r * mul, c.g * mul, c.b * mul, c.a);
        }

        private void CaptureProfileSnapshot(PostProcessingProfile p)
        {
            if (p.colorGrading != null)
            {
                _origCGEnabled = p.colorGrading.enabled;
                _origCGSettings = p.colorGrading.settings;
            }
            if (p.bloom != null)
            {
                _origBloomEnabled = p.bloom.enabled;
                _origBloomSettings = p.bloom.settings;
            }
            if (p.ambientOcclusion != null)
            {
                _origAOEnabled = p.ambientOcclusion.enabled;
                _origAOSettings = p.ambientOcclusion.settings;
            }
            if (p.antialiasing != null)
            {
                _origAAEnabled = p.antialiasing.enabled;
                _origAASettings = p.antialiasing.settings;
            }
            if (p.dithering != null) _origDitherEnabled = p.dithering.enabled;
            if (p.vignette != null)
            {
                _origVignetteEnabled = p.vignette.enabled;
                _origVignetteSettings = p.vignette.settings;
            }
            if (p.screenSpaceReflection != null)
            {
                _origSSREnabled = p.screenSpaceReflection.enabled;
                _origSSRSettings = p.screenSpaceReflection.settings;
            }
            _profileCaptured = true;
        }

        private void RestoreProfileSnapshot(PostProcessingProfile p)
        {
            if (!_profileCaptured || p == null) return;
            if (p.colorGrading != null)
            {
                p.colorGrading.enabled = _origCGEnabled;
                p.colorGrading.settings = _origCGSettings;
            }
            if (p.bloom != null)
            {
                p.bloom.enabled = _origBloomEnabled;
                p.bloom.settings = _origBloomSettings;
            }
            if (p.ambientOcclusion != null)
            {
                p.ambientOcclusion.enabled = _origAOEnabled;
                p.ambientOcclusion.settings = _origAOSettings;
            }
            if (p.antialiasing != null)
            {
                p.antialiasing.enabled = _origAAEnabled;
                p.antialiasing.settings = _origAASettings;
            }
            if (p.dithering != null) p.dithering.enabled = _origDitherEnabled;
            if (p.vignette != null)
            {
                p.vignette.enabled = _origVignetteEnabled;
                p.vignette.settings = _origVignetteSettings;
            }
            if (p.screenSpaceReflection != null)
            {
                p.screenSpaceReflection.enabled = _origSSREnabled;
                p.screenSpaceReflection.settings = _origSSRSettings;
            }
            if (_qualityCaptured)
            {
                RenderSettings.reflectionIntensity = _origReflectionIntensity;
                RenderSettings.reflectionBounces = _origReflectionBounces;
            }
        }
    }
}
