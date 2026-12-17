using System;
using UnityEngine;
using UnityEngine.AzureSky;
using UnityEngine.Rendering;

namespace RaftAAALighting
{
    public enum CloudDebugPreset
    {
        Auto = 0,
        SunnyCotton = 1,
        TyndallRays = 2,
        RollingStorm = 3,
        GoldenSunset = 4
    }

    /// <summary>
    /// Renders 3D raymarched volumetric clouds (Perlin-Worley 3D noise + dual-lobe Henyey-Greenstein +
    /// 3D directional self-shadowing + Beer-Powder multi-scattering + internal thunderstorm lightning)
    /// synchronized directly with Raft's decompiled WeatherManager & AzureSkyController state.
    /// Attached at CameraEvent.BeforeForwardAlpha (after skybox, before water/glass/rain/post-processing).
    /// </summary>
    public sealed class VolumetricCloudManager
    {
        private static readonly int IdTempCloudRT = Shader.PropertyToID("_RaftAAA_VolCloudHalfRT");
        private static readonly int IdTempGodRayRT = Shader.PropertyToID("_RaftAAA_VolCloudGodRayRT");
        private static readonly int IdCloudShapeTex = Shader.PropertyToID("_CloudShapeTex");
        private static readonly int IdCloudHistoryTex = Shader.PropertyToID("_CloudHistoryTex");
        private static readonly int IdCloudQuarterTex = Shader.PropertyToID("_CloudQuarterTex");
        private static readonly int IdCloudReprojParams = Shader.PropertyToID("_CloudReprojParams");
        private static readonly int IdCloudHalfResSize = Shader.PropertyToID("_CloudHalfResSize");
        private static readonly int IdCloudPrevViewProj = Shader.PropertyToID("_CloudPrevViewProj");
        private static readonly int IdFrustumBL = Shader.PropertyToID("_CloudFrustumBL");

        // 4x4 Bayer order (16 frames cover every pixel with maximal spatial uniformity -> 1/16 raymarch cost!)
        private static readonly int[] Bayer4x4X = { 0, 2, 0, 2, 1, 3, 1, 3, 0, 2, 0, 2, 1, 3, 1, 3 };
        private static readonly int[] Bayer4x4Y = { 0, 2, 2, 0, 1, 3, 3, 1, 1, 3, 3, 1, 0, 2, 2, 0 };
        private static readonly int IdFrustumBR = Shader.PropertyToID("_CloudFrustumBR");
        private static readonly int IdFrustumTL = Shader.PropertyToID("_CloudFrustumTL");
        private static readonly int IdFrustumTR = Shader.PropertyToID("_CloudFrustumTR");
        private static readonly int IdCamPos = Shader.PropertyToID("_CloudCamPos");
        private static readonly int IdCamForward = Shader.PropertyToID("_CloudCamForward");
        private static readonly int IdLayerParams = Shader.PropertyToID("_CloudLayerParams");
        private static readonly int IdWeatherParams = Shader.PropertyToID("_CloudWeatherParams");
        private static readonly int IdQualityParams = Shader.PropertyToID("_CloudQualityParams");
        private static readonly int IdWindTime = Shader.PropertyToID("_CloudWindTime");
        private static readonly int IdTypeParams = Shader.PropertyToID("_CloudTypeParams");
        private static readonly int IdLightDir = Shader.PropertyToID("_CloudLightDir");
        private static readonly int IdLightColor = Shader.PropertyToID("_CloudLightColor");
        private static readonly int IdAmbientTop = Shader.PropertyToID("_CloudAmbientTop");
        private static readonly int IdAmbientBottom = Shader.PropertyToID("_CloudAmbientBottom");
        private static readonly int IdHorizonColor = Shader.PropertyToID("_CloudHorizonColor");
        private static readonly int IdShadowParams = Shader.PropertyToID("_CloudShadowParams");
        private static readonly int IdCloudShadowMapTex = Shader.PropertyToID("_CloudShadowMapTex");
        private static readonly int IdCloudShadowMapBounds = Shader.PropertyToID("_CloudShadowMapBounds");
        private static readonly int IdCloudGodRayParams = Shader.PropertyToID("_CloudGodRayParams");
        private static readonly int IdCloudMaskTex = Shader.PropertyToID("_CloudMaskTex");
        private static readonly int IdCloudSunScreenPos = Shader.PropertyToID("_CloudSunScreenPos");

        private readonly ModConfig _cfg;
        private readonly WeatherAtmosphereTracker _weather;

        private Shader _cloudShader;
        private Material _cloudMat;
        private Texture3D _shapeTex3D;
        private CommandBuffer _cmd;
        private CommandBuffer _shadowCmd;
        private Camera _attachedCam;
        private Camera _mainCam;

        // 4x4 Checkerboard Temporal Reprojection persistent RTs (ping-pong history + 1/16 quarter RT)
        private RenderTexture _historyRT0;
        private RenderTexture _historyRT1;
        private RenderTexture _quarterRT;
        private RenderTexture _directCloudRT;
        private RenderTexture _cloudShadowMapRT;
        private RenderTargetIdentifier _idHistory0;
        private RenderTargetIdentifier _idHistory1;
        private RenderTargetIdentifier _idQuarter;
        private RenderTargetIdentifier _idDirectCloud;
        private RenderTargetIdentifier _idCloudShadowMap;
        private int _lastShadowMapBakeFrame = -999;
        private Vector2 _lastShadowMapCenterXZ;
        private bool _cloudShadowMapValid;
        public int AdaptiveStepOverride { get; set; }
        public CloudDebugPreset DebugPreset { get; set; }
        private Vector3 _lastLightDir = new Vector3(0.3f, 0.7f, 0.5f).normalized;
        private int _pingPong;
        private bool _historyValid;
        private bool _lastReprojEnabled;
        private Matrix4x4 _prevRotViewProj = Matrix4x4.identity;
        private int _reprojSubIndex;

        private bool _initialized;
        private bool _loadFailed;
        private bool _hookedPreCull;
        private bool _lastShadowEnabled;
        private bool _lastGodRaysEnabled;

        private int _lastCmdW;
        private int _lastCmdH;
        private float _lastResScale = -1f;
        private Vector2 _windOffset;
        private float _cloudTime;
        private int _frameIndex;
        private int _noiseSeed;
        private float _sessionTypeBiasJitter;
        private float _sessionCirrusJitter;
        private float _sessionAltoJitter;

        public bool IsActive { get; private set; }
        public float EffectiveCoverage { get; private set; }

        public VolumetricCloudManager(ModConfig cfg, WeatherAtmosphereTracker weather)
        {
            _cfg = cfg;
            _weather = weather;
            ReseedSession();
        }

        private void ReseedSession()
        {
            int seed = Guid.NewGuid().GetHashCode() ^ Environment.TickCount;
            System.Random rng = new System.Random(seed);
            _noiseSeed = rng.Next(100, 999999);
            _windOffset = new Vector2(
                (float)(rng.NextDouble() * 90000.0 - 45000.0),
                (float)(rng.NextDouble() * 90000.0 - 45000.0));
            _cloudTime = (float)(rng.NextDouble() * 600.0);
            _sessionTypeBiasJitter = (float)(rng.NextDouble() * 0.36 - 0.18);
            _sessionCirrusJitter = (float)(rng.NextDouble() * 0.35 - 0.15);
            _sessionAltoJitter = (float)(rng.NextDouble() * 0.35 - 0.15);
        }

        public void OnSceneLoaded()
        {
            DetachCommandBuffer();
            ReleaseTemporalRTs();
            _mainCam = null;
            _lastCmdW = 0;
            _lastCmdH = 0;
            _historyValid = false;
            IsActive = false;
            ReseedSession();
        }

        public void Dispose()
        {
            UnhookPreCull();
            DetachCommandBuffer();
            ReleaseTemporalRTs();
            if (_cmd != null) { _cmd.Dispose(); _cmd = null; }
            if (_shadowCmd != null) { _shadowCmd.Dispose(); _shadowCmd = null; }
            if (_cloudMat != null) { UnityEngine.Object.Destroy(_cloudMat); _cloudMat = null; }
            if (_shapeTex3D != null) { UnityEngine.Object.Destroy(_shapeTex3D); _shapeTex3D = null; }
            _cloudShader = null;
            _initialized = false;
            IsActive = false;
        }

        private void ReleaseTemporalRTs()
        {
            if (_historyRT0 != null) { _historyRT0.Release(); UnityEngine.Object.Destroy(_historyRT0); _historyRT0 = null; }
            if (_historyRT1 != null) { _historyRT1.Release(); UnityEngine.Object.Destroy(_historyRT1); _historyRT1 = null; }
            if (_quarterRT != null) { _quarterRT.Release(); UnityEngine.Object.Destroy(_quarterRT); _quarterRT = null; }
            if (_directCloudRT != null) { _directCloudRT.Release(); UnityEngine.Object.Destroy(_directCloudRT); _directCloudRT = null; }
            if (_cloudShadowMapRT != null) { _cloudShadowMapRT.Release(); UnityEngine.Object.Destroy(_cloudShadowMapRT); _cloudShadowMapRT = null; }
            _historyValid = false;
            _cloudShadowMapValid = false;
        }

        public void Tick(Camera cam)
        {
            _mainCam = cam;

            if (cam == null || !_cfg.EnableVolumetricClouds.Value)
            {
                IsActive = false;
                DetachCommandBuffer();
                return;
            }

            EnsureInitialized();
            if (!_initialized || _loadFailed || _cloudMat == null)
            {
                IsActive = false;
                DetachCommandBuffer();
                return;
            }

            // Skip raymarching when underwater to save GPU & avoid underwater horizon artifacts
            if (cam.transform.position.y < -0.35f)
            {
                IsActive = false;
                _historyValid = false;
                if (_cmd != null) _cmd.Clear();
                if (_shadowCmd != null) _shadowCmd.Clear();
                return;
            }

            EnsurePreCullHooked();
            EnsureCommandBufferAttached(cam);

            float dt = Mathf.Min(Time.deltaTime, 0.1f);
            _cloudTime += dt;
            _frameIndex = (_frameIndex + 1) & 63;

            // Integrate wind drift synchronized with Raft's internal weather wind velocity
            Vector2 windVel = _weather != null ? _weather.CloudWindVelocity : new Vector2(14f, 5f);
            float windMul = _cfg.CloudWindSpeed.Value;
            _windOffset += windVel * (windMul * dt);
            // Wrap wind offset periodically so float precision stays crisp over multi-hour sessions
            if (Mathf.Abs(_windOffset.x) > 100000f) _windOffset.x %= 100000f;
            if (Mathf.Abs(_windOffset.y) > 100000f) _windOffset.y %= 100000f;

            UpdateWeatherAndLightingUniforms();
            RebuildCommandBufferIfNeeded(cam);
            IsActive = true;
        }

        private void OnCameraPreCull(Camera cam)
        {
            if (!IsActive || cam == null || cam != _mainCam || _cloudMat == null) return;

            // Update frustum corner rays analytically right before culling -> zero mouse-look lag & zero ViewportPointToRay overhead!
            Transform camTr = cam.transform;
            Vector3 fwd = camTr.forward;
            float tanY = Mathf.Tan(cam.fieldOfView * Mathf.Deg2Rad * 0.5f);
            float tanX = tanY * cam.aspect;
            Vector3 rVec = camTr.right * tanX;
            Vector3 uVec = camTr.up * tanY;
            _cloudMat.SetVector(IdFrustumBL, (fwd - rVec - uVec).normalized);
            _cloudMat.SetVector(IdFrustumBR, (fwd + rVec - uVec).normalized);
            _cloudMat.SetVector(IdFrustumTL, (fwd - rVec + uVec).normalized);
            _cloudMat.SetVector(IdFrustumTR, (fwd + rVec + uVec).normalized);

            Vector3 pos = camTr.position;
            _cloudMat.SetVector(IdCamPos, new Vector4(pos.x, pos.y, pos.z, cam.farClipPlane));
            _cloudMat.SetVector(IdCamForward, fwd);

            // Fast 384x384 2D Cloud Shadow Map (baked every 2 frames -> shared by Cloud Shadows & Volumetric Tyndall God-Rays!)
            bool shadowOn = _cfg.EnableCloudShadows.Value;
            bool godRaysOn = _cfg.EnableCloudGodRays.Value && _cfg.CloudGodRayIntensity.Value > 0.005f;
            bool need2DShadowMap = (shadowOn && _cfg.UseFast2DCloudShadowMap.Value) || godRaysOn;

            if (_shadowCmd != null)
            {
                _shadowCmd.Clear();
                if (need2DShadowMap)
                {
                    EnsureCloudShadowMapRT();
                    const float halfExtent = 1800f;
                    int frame = Time.frameCount;
                    Vector2 curXZ = new Vector2(pos.x, pos.z);
                    bool needBake = !_cloudShadowMapValid || (frame - _lastShadowMapBakeFrame) >= 2 || (curXZ - _lastShadowMapCenterXZ).sqrMagnitude > 225f;

                    if (needBake)
                    {
                        _lastShadowMapCenterXZ = curXZ;
                        _lastShadowMapBakeFrame = frame;
                        _cloudShadowMapValid = true;
                    }

                    _cloudMat.SetTexture(IdCloudShadowMapTex, _cloudShadowMapRT);
                    _cloudMat.SetVector(IdCloudShadowMapBounds, new Vector4(_lastShadowMapCenterXZ.x, _lastShadowMapCenterXZ.y, 1f / halfExtent, 1f));

                    if (needBake)
                    {
                        _shadowCmd.Blit(BuiltinRenderTextureType.None, _idCloudShadowMap, _cloudMat, 4);
                    }
                }
                else
                {
                    _cloudMat.SetVector(IdCloudShadowMapBounds, Vector4.zero);
                }

                if (shadowOn)
                {
                    _shadowCmd.Blit(BuiltinRenderTextureType.None, BuiltinRenderTextureType.CameraTarget, _cloudMat, 2);
                }

                if (godRaysOn)
                {
                    int grW = Mathf.Max(64, cam.pixelWidth / 2);
                    int grH = Mathf.Max(64, cam.pixelHeight / 2);
                    _shadowCmd.GetTemporaryRT(IdTempGodRayRT, grW, grH, 0, FilterMode.Bilinear, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
                    _shadowCmd.Blit(BuiltinRenderTextureType.None, IdTempGodRayRT, _cloudMat, 5);
                    _shadowCmd.Blit(IdTempGodRayRT, BuiltinRenderTextureType.CameraTarget, _cloudMat, 6);
                    _shadowCmd.ReleaseTemporaryRT(IdTempGodRayRT);
                }
            }

            // Update 4x4 Checkerboard Temporal Reprojection matrices & ping-pong targets
            bool reprojOn = _cfg.EnableCloudTemporalReprojection.Value && _historyRT0 != null && _historyRT1 != null && _quarterRT != null;
            RenderTexture activeCloudMaskRT = null;
            if (reprojOn && _cmd != null)
            {
                _reprojSubIndex = (_reprojSubIndex + 1) & 15;
                int subX = Bayer4x4X[_reprojSubIndex];
                int subY = Bayer4x4Y[_reprojSubIndex];

                _pingPong ^= 1;
                RenderTexture prevRT = (_pingPong == 0) ? _historyRT1 : _historyRT0;
                RenderTexture currRT = (_pingPong == 0) ? _historyRT0 : _historyRT1;
                RenderTargetIdentifier currId = (_pingPong == 0) ? _idHistory0 : _idHistory1;
                activeCloudMaskRT = currRT;

                _cloudMat.SetTexture(IdCloudHistoryTex, prevRT);
                _cloudMat.SetTexture(IdCloudQuarterTex, _quarterRT);
                _cloudMat.SetVector(IdCloudReprojParams, new Vector4(subX, subY, _historyValid ? 1f : 0f, 1f));
                _cloudMat.SetVector(IdCloudHalfResSize, new Vector4(_lastCmdW, _lastCmdH, 1f / Mathf.Max(_lastCmdW, 1), 1f / Mathf.Max(_lastCmdH, 1)));
                _cloudMat.SetMatrix(IdCloudPrevViewProj, _prevRotViewProj);

                // Rebuild lightweight 3-Blit CommandBuffer (zero GC alloc; struct RenderTargetIdentifiers cached)
                _cmd.Clear();
                _cmd.Blit(BuiltinRenderTextureType.None, _idQuarter, _cloudMat, 0);
                _cmd.Blit(BuiltinRenderTextureType.None, currId, _cloudMat, 3);
                _cmd.Blit(currId, BuiltinRenderTextureType.CameraTarget, _cloudMat, 1);

                // Store rotation-only View*Projection for next frame's sky reprojection (immune to walk/wave translation)
                Matrix4x4 rotView = cam.worldToCameraMatrix;
                rotView.m03 = 0f;
                rotView.m13 = 0f;
                rotView.m23 = 0f;
                _prevRotViewProj = cam.projectionMatrix * rotView;
                _historyValid = true;
            }
            else
            {
                _cloudMat.SetVector(IdCloudReprojParams, Vector4.zero);
                _historyValid = false;
                activeCloudMaskRT = _directCloudRT;
            }

            // Bind rendered cloud mask & screen-space sun position for real-cloud radial Tyndall crepuscular rays (Pass 5)
            float sunDot = Vector3.Dot(fwd, _lastLightDir);
            Vector3 sunVP = cam.WorldToViewportPoint(pos + _lastLightDir * 500f);
            if (activeCloudMaskRT != null)
            {
                _cloudMat.SetTexture(IdCloudMaskTex, activeCloudMaskRT);
                _cloudMat.SetVector(IdCloudSunScreenPos, new Vector4(sunVP.x, sunVP.y, sunDot, 1f));
            }
            else
            {
                _cloudMat.SetVector(IdCloudSunScreenPos, new Vector4(sunVP.x, sunVP.y, sunDot, 0f));
            }
        }

        private void UpdateWeatherAndLightingUniforms()
        {
            AzureSkyController sky = _weather != null ? _weather.SkyController : null;

            // 1. Weather-synchronized cloud shape parameters
            float baseCov = _weather != null ? _weather.CloudCoverage : 0.36f;
            float covBias = _cfg.CloudCoverageOffset.Value;
            float coverage = Mathf.Clamp01(baseCov + covBias);
            EffectiveCoverage = coverage;

            float density = (_weather != null ? _weather.CloudDensity : 0.75f) * _cfg.CloudDensityScale.Value;
            float wispy = _weather != null ? _weather.CloudWispyFactor : 0.30f;
            float stormDark = _weather != null ? _weather.CloudDarkness : 0.0f;
            float altOffset = _weather != null ? _weather.CloudAltitudeOffset : 0.0f;
            float nightFactor = _weather != null ? _weather.NightFactor : 0.0f;
            float fogFactor = _weather != null ? _weather.FogFactor : 0.0f;
            float thunderFlash = _weather != null ? _weather.ThunderFlashIntensity : 0.0f;
            float sunElev = _weather != null ? _weather.SunElevation : 0.5f;

            float debugGodRayBoost = 1.0f;
            bool debugForceSunsetTint = false;
            if (DebugPreset != CloudDebugPreset.Auto)
            {
                switch (DebugPreset)
                {
                    case CloudDebugPreset.SunnyCotton:
                        coverage = Mathf.Clamp01(0.36f + covBias);
                        density = 1.08f * _cfg.CloudDensityScale.Value;
                        wispy = 0.22f;
                        stormDark = 0.0f;
                        altOffset = 20f;
                        fogFactor = 0.0f;
                        thunderFlash = 0.0f;
                        break;
                    case CloudDebugPreset.TyndallRays:
                        coverage = Mathf.Clamp01(0.54f + covBias);
                        density = 1.18f * _cfg.CloudDensityScale.Value;
                        wispy = 0.20f;
                        stormDark = 0.14f;
                        altOffset = -60f;
                        fogFactor = 0.0f;
                        thunderFlash = 0.0f;
                        debugGodRayBoost = 1.25f;
                        break;
                    case CloudDebugPreset.RollingStorm:
                        coverage = 0.98f;
                        density = 1.92f * _cfg.CloudDensityScale.Value;
                        wispy = 0.08f;
                        stormDark = 0.94f;
                        altOffset = -360f;
                        fogFactor = 0.18f;
                        thunderFlash = Mathf.Pow(Mathf.Max(0f, Mathf.Sin(_cloudTime * 0.9f) * Mathf.Sin(_cloudTime * 3.1f)), 16f) * 0.85f;
                        break;
                    case CloudDebugPreset.GoldenSunset:
                        coverage = Mathf.Clamp01(0.48f + covBias);
                        density = 1.12f * _cfg.CloudDensityScale.Value;
                        wispy = 0.25f;
                        stormDark = 0.10f;
                        altOffset = -40f;
                        fogFactor = 0.05f;
                        thunderFlash = 0.0f;
                        debugGodRayBoost = 1.45f;
                        debugForceSunsetTint = true;
                        break;
                }
                EffectiveCoverage = coverage;
            }

            float altMin = Mathf.Clamp(850f + altOffset, 500f, 1380f);
            float altMax = altMin + Mathf.Lerp(2100f, 3050f, coverage);
            // Flat-ocean slab with smooth horizon perspective compression (no artificial Earth-curvature gap!)
            _cloudMat.SetVector(IdLayerParams, new Vector4(altMin, altMax, 0f, 85000f));
            _cloudMat.SetVector(IdWeatherParams, new Vector4(coverage, density, wispy, stormDark));

            int raySteps = AdaptiveStepOverride > 0 ? Mathf.Min(_cfg.CloudRaymarchSteps.Value, AdaptiveStepOverride) : _cfg.CloudRaymarchSteps.Value;
            int lightSteps = raySteps >= 36 ? 4 : 3;
            float detailStrength = raySteps >= 24 ? 1.0f : 0.65f;
            float horizonFade = Mathf.Lerp(36000f, 18000f, fogFactor);
            _cloudMat.SetVector(IdQualityParams, new Vector4(raySteps, lightSteps, detailStrength, horizonFade));
            _cloudMat.SetVector(IdWindTime, new Vector4(_windOffset.x, _windOffset.y, _cloudTime, _frameIndex));

            float baseCloudType = _weather != null ? _weather.CloudTypeBias : 0.50f;
            float baseCirrusAmt = _weather != null ? _weather.CirrusAmount : 0.45f;
            float baseAltoAmt = _weather != null ? _weather.AltocumulusAmount : 0.30f;
            // Apply subtle per-session variety on non-overcast skies so every launch feels fresh
            float clearVariety = Mathf.Clamp01(1.0f - stormDark * 1.4f);
            float cloudType = Mathf.Clamp01(baseCloudType + _sessionTypeBiasJitter * clearVariety);
            float cirrusAmt = Mathf.Clamp01(baseCirrusAmt + (baseCirrusAmt > 0.05f ? _sessionCirrusJitter * clearVariety : 0f));
            float altoAmt = Mathf.Clamp01(baseAltoAmt + (baseAltoAmt > 0.05f ? _sessionAltoJitter * clearVariety : 0f));
            if (DebugPreset == CloudDebugPreset.SunnyCotton) { cloudType = 0.56f; cirrusAmt = 0.38f; altoAmt = 0.18f; }
            else if (DebugPreset == CloudDebugPreset.TyndallRays) { cloudType = 0.62f; cirrusAmt = 0.25f; altoAmt = 0.20f; }
            else if (DebugPreset == CloudDebugPreset.RollingStorm) { cloudType = 0.96f; cirrusAmt = 0.0f; altoAmt = 0.0f; }
            else if (DebugPreset == CloudDebugPreset.GoldenSunset) { cloudType = 0.58f; cirrusAmt = 0.50f; altoAmt = 0.30f; }

            float windDirRad = _weather != null ? _weather.CloudWindDirectionRad : 0.38f;
            _cloudMat.SetVector(IdTypeParams, new Vector4(cloudType, cirrusAmt, altoAmt, windDirRad));

            // 2. Real-time sun/moon direction & linear HDR sky lighting from AzureSkyController
            Vector3 lightDir = new Vector3(0.3f, 0.7f, 0.5f).normalized;
            Color directColor = new Color(1.0f, 0.96f, 0.88f);
            Color ambTop = new Color(0.32f, 0.48f, 0.76f);
            Color ambBot = new Color(0.20f, 0.28f, 0.42f);
            Color horizonCol = new Color(0.55f, 0.70f, 0.88f);

            if (sky != null)
            {
                Vector3 sunDir = sky.sunTransform != null ? -sky.sunTransform.forward : lightDir;
                Vector3 moonDir = sky.moonTransform != null ? -sky.moonTransform.forward : -sunDir;
                bool useMoon = sunElev < -0.02f || nightFactor > 0.55f;
                lightDir = useMoon ? moonDir.normalized : sunDir.normalized;
                if (lightDir.y < 0.08f)
                {
                    lightDir = new Vector3(lightDir.x, 0.08f, lightDir.z).normalized;
                }

                // Direct sun/moon color in linear space
                Color rawLight = sky.lightColor.linear;
                float rawInt = Mathf.Clamp(sky.lightIntensity, 0.20f, 2.4f);
                if (useMoon)
                {
                    // Soft moonlit silver-blue clouds (keeps clear night clouds airy & luminous, never pitch-black storm clouds!)
                    float overcastDim = Mathf.Lerp(1.0f, 0.28f, stormDark);
                    float moonLift = Mathf.Lerp(0.55f, 0.95f, Mathf.Clamp01(moonDir.y * 1.8f));
                    directColor = new Color(0.38f, 0.52f, 0.78f) * (moonLift * overcastDim);
                }
                else
                {
                    // Warm golden-amber sunset/sunrise rim when sun is low; crisp bright white-cream at midday!
                    float sunsetFactor = Mathf.Clamp01(1f - Mathf.Abs(sunElev - 0.06f) / 0.16f);
                    Color warmTint = Color.Lerp(new Color(1.05f, 1.03f, 1.00f), new Color(1.38f, 0.80f, 0.48f), sunsetFactor * 0.72f);
                    float overcastDim = Mathf.Lerp(1.0f, 0.28f, stormDark);
                    directColor = rawLight * warmTint * (rawInt * 2.15f * overcastDim);
                }

                // NOTE: sky.ambientSkyColor is ALREADY darkened by AzureSky at night!
                // Never double-darken it into pure black (0.001), which turns clear-night clouds into ink-black storm clouds.
                float stormAmbDim = Mathf.Lerp(1.0f, 0.42f, stormDark);
                ambTop = sky.ambientSkyColor.linear * (1.05f * stormAmbDim);
                ambBot = sky.ambientEquatorColor.linear * (0.88f * stormAmbDim);
                horizonCol = Color.Lerp(sky.ambientEquatorColor.linear, sky.rayleighColor.linear, 0.28f) * (1.02f * Mathf.Lerp(1.0f, 0.65f, stormDark));

                // Guarantee a gentle moonlit indigo-blue ambient floor on clear nights so clouds match the starry sky
                if (nightFactor > 0.05f)
                {
                    float clearNightAmt = nightFactor * (1.0f - stormDark * 0.85f);
                    Color nightTopFloor = new Color(0.055f, 0.085f, 0.145f) * clearNightAmt;
                    Color nightBotFloor = new Color(0.032f, 0.050f, 0.090f) * clearNightAmt;
                    Color nightHorFloor = new Color(0.038f, 0.058f, 0.100f) * clearNightAmt;
                    ambTop = new Color(Mathf.Max(ambTop.r, nightTopFloor.r), Mathf.Max(ambTop.g, nightTopFloor.g), Mathf.Max(ambTop.b, nightTopFloor.b));
                    ambBot = new Color(Mathf.Max(ambBot.r, nightBotFloor.r), Mathf.Max(ambBot.g, nightBotFloor.g), Mathf.Max(ambBot.b, nightBotFloor.b));
                    horizonCol = new Color(Mathf.Max(horizonCol.r, nightHorFloor.r), Mathf.Max(horizonCol.g, nightHorFloor.g), Mathf.Max(horizonCol.b, nightHorFloor.b));
                }
            }

            if (debugForceSunsetTint)
            {
                directColor = new Color(2.65f, 1.25f, 0.55f);
                ambTop = new Color(0.28f, 0.24f, 0.44f);
                ambBot = new Color(0.36f, 0.20f, 0.22f);
                horizonCol = new Color(0.85f, 0.45f, 0.30f);
                sunElev = Mathf.Max(sunElev, 0.18f);
                nightFactor = 0.0f;
            }
            else if (DebugPreset == CloudDebugPreset.SunnyCotton || DebugPreset == CloudDebugPreset.TyndallRays)
            {
                sunElev = Mathf.Max(sunElev, 0.32f);
                nightFactor = 0.0f;
            }

            _lastLightDir = lightDir;
            float silverLining = Mathf.Lerp(1.15f, 0.25f, Mathf.Max(stormDark, nightFactor));
            _cloudMat.SetVector(IdLightDir, new Vector4(lightDir.x, lightDir.y, lightDir.z, sunElev));
            _cloudMat.SetVector(IdLightColor, new Vector4(directColor.r, directColor.g, directColor.b, silverLining));
            _cloudMat.SetVector(IdAmbientTop, new Vector4(ambTop.r, ambTop.g, ambTop.b, nightFactor));
            _cloudMat.SetVector(IdAmbientBottom, new Vector4(ambBot.r, ambBot.g, ambBot.b, thunderFlash));
            _cloudMat.SetVector(IdHorizonColor, new Vector4(horizonCol.r, horizonCol.g, horizonCol.b, fogFactor));

            float shadowStrength = _cfg.EnableCloudShadows.Value ? Mathf.Clamp01(_cfg.CloudShadowStrength.Value) : 0f;
            _cloudMat.SetVector(IdShadowParams, new Vector4(shadowStrength, 2600f, 1.0f, 0f));

            float godRayIntensity = _cfg.EnableCloudGodRays.Value ? Mathf.Clamp(_cfg.CloudGodRayIntensity.Value * debugGodRayBoost, 0f, 3.0f) : 0f;
            _cloudMat.SetVector(IdCloudGodRayParams, new Vector4(godRayIntensity, 2400f, 1.0f, 3.0f));
        }

        private void RebuildCommandBufferIfNeeded(Camera cam)
        {
            float scale = Mathf.Clamp(_cfg.CloudResolutionScale.Value, 0.25f, 1.0f);
            int w = Mathf.Max(64, (Mathf.RoundToInt(cam.pixelWidth * scale) + 3) & ~3);
            int h = Mathf.Max(64, (Mathf.RoundToInt(cam.pixelHeight * scale) + 3) & ~3);
            bool shadowOn = _cfg.EnableCloudShadows.Value;
            bool reprojOn = _cfg.EnableCloudTemporalReprojection.Value;

            if (_cmd == null) return;
            bool sizeChanged = (w != _lastCmdW || h != _lastCmdH || Mathf.Abs(scale - _lastResScale) >= 0.001f || reprojOn != _lastReprojEnabled || _cmd.sizeInBytes == 0);
            if (sizeChanged)
            {
                _lastCmdW = w;
                _lastCmdH = h;
                _lastResScale = scale;
                _lastReprojEnabled = reprojOn;

                if (reprojOn)
                {
                    EnsureTemporalRTs(w, h);
                    _historyValid = false;
                    // OnCameraPreCull populates _cmd with ping-pong RTs every frame
                    _cmd.Clear();
                }
                else
                {
                    ReleaseTemporalRTs();
                    _directCloudRT = CreateCloudRT("RaftAAA_CloudDirect", w, h);
                    _idDirectCloud = new RenderTargetIdentifier(_directCloudRT);
                    _cloudMat.SetVector(IdCloudReprojParams, Vector4.zero);
                    _cmd.Clear();
                    _cmd.Blit(BuiltinRenderTextureType.None, _idDirectCloud, _cloudMat, 0);
                    _cmd.Blit(_idDirectCloud, BuiltinRenderTextureType.CameraTarget, _cloudMat, 1);
                }
            }

            bool godRaysOn = _cfg.EnableCloudGodRays.Value && _cfg.CloudGodRayIntensity.Value > 0.005f;
            if (_shadowCmd != null && (shadowOn != _lastShadowEnabled || godRaysOn != _lastGodRaysEnabled))
            {
                _lastShadowEnabled = shadowOn;
                _lastGodRaysEnabled = godRaysOn;
                if (!shadowOn && !godRaysOn)
                {
                    _shadowCmd.Clear();
                }
            }
        }

        private void EnsureTemporalRTs(int halfW, int halfH)
        {
            int qW = Mathf.Max(16, halfW / 4);
            int qH = Mathf.Max(16, halfH / 4);

            if (_historyRT0 != null && _historyRT0.width == halfW && _historyRT0.height == halfH
                && _historyRT1 != null && _quarterRT != null && _quarterRT.width == qW && _quarterRT.height == qH)
            {
                return;
            }

            ReleaseTemporalRTs();

            _historyRT0 = CreateCloudRT("RaftAAA_CloudHist0", halfW, halfH);
            _historyRT1 = CreateCloudRT("RaftAAA_CloudHist1", halfW, halfH);
            _quarterRT = CreateCloudRT("RaftAAA_CloudQuarter", qW, qH);

            _idHistory0 = new RenderTargetIdentifier(_historyRT0);
            _idHistory1 = new RenderTargetIdentifier(_historyRT1);
            _idQuarter = new RenderTargetIdentifier(_quarterRT);
            _historyValid = false;
        }

        private void EnsureCloudShadowMapRT()
        {
            if (_cloudShadowMapRT != null && _cloudShadowMapRT.IsCreated()) return;
            if (_cloudShadowMapRT != null) { _cloudShadowMapRT.Release(); UnityEngine.Object.Destroy(_cloudShadowMapRT); }
            RenderTextureFormat fmt = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.R8)
                ? RenderTextureFormat.R8
                : RenderTextureFormat.RHalf;
            _cloudShadowMapRT = new RenderTexture(384, 384, 0, fmt, RenderTextureReadWrite.Linear);
            _cloudShadowMapRT.name = "RaftAAA_CloudShadowMap2D";
            _cloudShadowMapRT.filterMode = FilterMode.Bilinear;
            _cloudShadowMapRT.wrapMode = TextureWrapMode.Clamp;
            _cloudShadowMapRT.useMipMap = false;
            _cloudShadowMapRT.autoGenerateMips = false;
            _cloudShadowMapRT.hideFlags = HideFlags.DontSave;
            _cloudShadowMapRT.Create();
            _idCloudShadowMap = new RenderTargetIdentifier(_cloudShadowMapRT);
            _cloudShadowMapValid = false;
        }

        private static RenderTexture CreateCloudRT(string name, int w, int h)
        {
            RenderTexture rt = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
            rt.name = name;
            rt.filterMode = FilterMode.Bilinear;
            rt.wrapMode = TextureWrapMode.Clamp;
            rt.useMipMap = false;
            rt.autoGenerateMips = false;
            rt.hideFlags = HideFlags.DontSave;
            rt.Create();
            return rt;
        }

        private void EnsureInitialized()
        {
            if (_initialized || _loadFailed) return;

            try
            {
                AssetBundle bundle = CachedPointShadowManager.GetOrLoadSharedBundle();
                if (bundle == null)
                {
                    _loadFailed = true;
                    if (RaftAAALightingPlugin.Log != null)
                        RaftAAALightingPlugin.Log.LogWarning("VolumetricCloudManager: Shared shader AssetBundle unavailable.");
                    return;
                }

                _cloudShader = bundle.LoadAsset<Shader>("Assets/Shaders/VolumetricClouds.shader");
                if (_cloudShader == null) _cloudShader = bundle.LoadAsset<Shader>("VolumetricClouds");
                if (_cloudShader == null || !_cloudShader.isSupported)
                {
                    _loadFailed = true;
                    if (RaftAAALightingPlugin.Log != null)
                        RaftAAALightingPlugin.Log.LogWarning("VolumetricCloudManager: VolumetricClouds shader missing or unsupported.");
                    return;
                }

                _shapeTex3D = GenerateTileableCloudNoise3D(64, _noiseSeed);

                _cloudMat = new Material(_cloudShader);
                _cloudMat.name = "RaftAAA_VolumetricCloudsMat";
                _cloudMat.hideFlags = HideFlags.DontSave;
                _cloudMat.SetTexture(IdCloudShapeTex, _shapeTex3D);

                _cmd = new CommandBuffer();
                _cmd.name = "RaftAAA_VolumetricClouds";

                _shadowCmd = new CommandBuffer();
                _shadowCmd.name = "RaftAAA_VolumetricCloudShadows";

                _initialized = true;
                if (RaftAAALightingPlugin.Log != null)
                    RaftAAALightingPlugin.Log.LogInfo(string.Format(
                        "VolumetricCloudManager initialized! (64^3 aperiodic Perlin-Worley 3D clouds, seed={0})", _noiseSeed));
            }
            catch (Exception ex)
            {
                _loadFailed = true;
                if (RaftAAALightingPlugin.Log != null)
                    RaftAAALightingPlugin.Log.LogError("VolumetricCloudManager init failed: " + ex);
            }
        }

        private void EnsurePreCullHooked()
        {
            if (_hookedPreCull) return;
            Camera.onPreCull += OnCameraPreCull;
            _hookedPreCull = true;
        }

        private void UnhookPreCull()
        {
            if (!_hookedPreCull) return;
            Camera.onPreCull -= OnCameraPreCull;
            _hookedPreCull = false;
        }

        private void EnsureCommandBufferAttached(Camera cam)
        {
            if (_attachedCam == cam) return;
            DetachCommandBuffer();
            if (cam != null && _cmd != null)
            {
                cam.AddCommandBuffer(CameraEvent.BeforeForwardAlpha, _cmd);
                if (_shadowCmd != null)
                    cam.AddCommandBuffer(CameraEvent.AfterForwardAlpha, _shadowCmd);
                _attachedCam = cam;
                _lastCmdW = 0; // force rebuild
            }
        }

        private void DetachCommandBuffer()
        {
            if (_attachedCam != null)
            {
                if (_cmd != null)
                {
                    try { _attachedCam.RemoveCommandBuffer(CameraEvent.BeforeForwardAlpha, _cmd); } catch { }
                }
                if (_shadowCmd != null)
                {
                    try { _attachedCam.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, _shadowCmd); } catch { }
                }
            }
            _attachedCam = null;
            if (_cmd != null) _cmd.Clear();
            if (_shadowCmd != null) _shadowCmd.Clear();
            _lastCmdW = 0;
        }

        // =========================================================================
        // Seamless Tileable 3D Perlin-Worley Noise Generator (Horizon Zero Dawn style)
        // =========================================================================

        private static Texture3D GenerateTileableCloudNoise3D(int size, int baseSeed)
        {
            Texture3D tex = new Texture3D(size, size, size, TextureFormat.RGBA32, false);
            tex.name = "RaftAAA_CloudNoise3D";
            tex.wrapMode = TextureWrapMode.Repeat;
            tex.filterMode = FilterMode.Trilinear;
            tex.hideFlags = HideFlags.DontSave;

            Color32[] pixels = new Color32[size * size * size];
            float invSize = 1f / size;

            // Pre-generate tileable cell feature points for Worley frequencies 4, 8, 12 using per-launch random seed
            Vector3[] pts4 = BuildWorleyGrid(4, baseSeed + 1337);
            Vector3[] pts8 = BuildWorleyGrid(8, baseSeed + 7331);
            Vector3[] pts12 = BuildWorleyGrid(12, baseSeed + 9187);

            int idx = 0;
            for (int z = 0; z < size; z++)
            {
                float fz = z * invSize;
                for (int y = 0; y < size; y++)
                {
                    float fy = y * invSize;
                    for (int x = 0; x < size; x++)
                    {
                        float fx = x * invSize;

                        float w4 = 1f - SampleWorley3D(fx, fy, fz, 4, pts4);
                        float w8 = 1f - SampleWorley3D(fx, fy, fz, 8, pts8);
                        float w12 = 1f - SampleWorley3D(fx, fy, fz, 12, pts12);

                        // Tileable 3D value-FBM (3 octaves) blended with Worley -> puffy billowy cumulus!
                        float perlin = TileableValueFBM(fx, fy, fz, 4, baseSeed) * 0.58f
                                     + TileableValueFBM(fx, fy, fz, 8, baseSeed + 503) * 0.28f
                                     + TileableValueFBM(fx, fy, fz, 16, baseSeed + 1009) * 0.14f;

                        // Shape Worley lobes into plumper rounded cotton-candy puffs before Perlin-Worley remap
                        float w4Plump = Mathf.SmoothStep(0.06f, 0.94f, w4);
                        float pw = Mathf.Clamp01(Remap(perlin, 1f - w4Plump, 1f, 0f, 1f));
                        pw = Mathf.Clamp01(Mathf.Lerp(w4Plump, pw, 0.50f));

                        pixels[idx++] = new Color32(
                            (byte)Mathf.Clamp(Mathf.RoundToInt(pw * 255f), 0, 255),
                            (byte)Mathf.Clamp(Mathf.RoundToInt(w4 * 255f), 0, 255),
                            (byte)Mathf.Clamp(Mathf.RoundToInt(w8 * 255f), 0, 255),
                            (byte)Mathf.Clamp(Mathf.RoundToInt(w12 * 255f), 0, 255));
                    }
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply(false, true); // makeNoLongerReadable = true to save CPU RAM
            return tex;
        }

        private static Vector3[] BuildWorleyGrid(int freq, int seed)
        {
            Vector3[] pts = new Vector3[freq * freq * freq];
            int idx = 0;
            for (int z = 0; z < freq; z++)
            {
                for (int y = 0; y < freq; y++)
                {
                    for (int x = 0; x < freq; x++)
                    {
                        pts[idx++] = new Vector3(
                            Hash01(x, y, z, seed),
                            Hash01(x, y, z, seed + 101),
                            Hash01(x, y, z, seed + 211));
                    }
                }
            }
            return pts;
        }

        private static float SampleWorley3D(float fx, float fy, float fz, int freq, Vector3[] pts)
        {
            float px = fx * freq;
            float py = fy * freq;
            float pz = fz * freq;
            int ix = Mathf.FloorToInt(px);
            int iy = Mathf.FloorToInt(py);
            int iz = Mathf.FloorToInt(pz);

            float minDistSq = 10f;
            int f2 = freq * freq;
            for (int dz = -1; dz <= 1; dz++)
            {
                int nz = (iz + dz + freq) % freq;
                int zOff = nz * f2;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int ny = (iy + dy + freq) % freq;
                    int yzOff = zOff + ny * freq;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = (ix + dx + freq) % freq;
                        Vector3 fp = pts[yzOff + nx];
                        float rx = (ix + dx) + fp.x - px;
                        float ry = (iy + dy) + fp.y - py;
                        float rz = (iz + dz) + fp.z - pz;
                        float dSq = rx * rx + ry * ry + rz * rz;
                        if (dSq < minDistSq) minDistSq = dSq;
                    }
                }
            }
            return Mathf.Clamp01(Mathf.Sqrt(minDistSq));
        }

        private static float TileableValueFBM(float fx, float fy, float fz, int freq, int baseSeed)
        {
            float px = fx * freq;
            float py = fy * freq;
            float pz = fz * freq;
            int x0 = Mathf.FloorToInt(px) % freq;
            int y0 = Mathf.FloorToInt(py) % freq;
            int z0 = Mathf.FloorToInt(pz) % freq;
            int x1 = (x0 + 1) % freq;
            int y1 = (y0 + 1) % freq;
            int z1 = (z0 + 1) % freq;

            float tx = px - Mathf.Floor(px);
            float ty = py - Mathf.Floor(py);
            float tz = pz - Mathf.Floor(pz);
            tx = tx * tx * (3f - 2f * tx);
            ty = ty * ty * (3f - 2f * ty);
            tz = tz * tz * (3f - 2f * tz);

            int seed = baseSeed + freq * 313;
            float c000 = Hash01(x0, y0, z0, seed);
            float c100 = Hash01(x1, y0, z0, seed);
            float c010 = Hash01(x0, y1, z0, seed);
            float c110 = Hash01(x1, y1, z0, seed);
            float c001 = Hash01(x0, y0, z1, seed);
            float c101 = Hash01(x1, y0, z1, seed);
            float c011 = Hash01(x0, y1, z1, seed);
            float c111 = Hash01(x1, y1, z1, seed);

            float c00 = Mathf.Lerp(c000, c100, tx);
            float c10 = Mathf.Lerp(c010, c110, tx);
            float c01 = Mathf.Lerp(c001, c101, tx);
            float c11 = Mathf.Lerp(c011, c111, tx);

            float c0 = Mathf.Lerp(c00, c10, ty);
            float c1 = Mathf.Lerp(c01, c11, ty);
            return Mathf.Lerp(c0, c1, tz);
        }

        private static float Hash01(int x, int y, int z, int seed)
        {
            uint h = (uint)(x * 374761393 + y * 668265263 + z * 2147483647 + seed * 1597334677);
            h = (h ^ (h >> 13)) * 1274126177u;
            h = h ^ (h >> 16);
            return (h & 0x00FFFFFFu) / 16777215f;
        }

        private static float Remap(float v, float lo, float hi, float nLo, float nHi)
        {
            float denom = hi - lo;
            if (Mathf.Abs(denom) < 1e-5f) return nLo;
            return nLo + (v - lo) * (nHi - nLo) / denom;
        }
    }
}
