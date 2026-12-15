using System;
using UnityEngine;
using UnityEngine.AzureSky;
using UnityEngine.Rendering;

namespace RaftAAALighting
{
    /// <summary>
    /// Renders 3D raymarched volumetric clouds (Perlin-Worley 3D noise + dual-lobe Henyey-Greenstein +
    /// 3D directional self-shadowing + Beer-Powder multi-scattering + internal thunderstorm lightning)
    /// synchronized directly with Raft's decompiled WeatherManager & AzureSkyController state.
    /// Attached at CameraEvent.BeforeForwardAlpha (after skybox, before water/glass/rain/post-processing).
    /// </summary>
    public sealed class VolumetricCloudManager
    {
        private static readonly int IdTempCloudRT = Shader.PropertyToID("_RaftAAA_VolCloudHalfRT");
        private static readonly int IdCloudShapeTex = Shader.PropertyToID("_CloudShapeTex");
        private static readonly int IdFrustumBL = Shader.PropertyToID("_CloudFrustumBL");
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

        private readonly ModConfig _cfg;
        private readonly WeatherAtmosphereTracker _weather;

        private Shader _cloudShader;
        private Material _cloudMat;
        private Texture3D _shapeTex3D;
        private CommandBuffer _cmd;
        private CommandBuffer _shadowCmd;
        private Camera _attachedCam;
        private Camera _mainCam;

        private bool _initialized;
        private bool _loadFailed;
        private bool _hookedPreCull;
        private bool _lastShadowEnabled;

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
            _mainCam = null;
            _lastCmdW = 0;
            _lastCmdH = 0;
            IsActive = false;
            ReseedSession();
        }

        public void Dispose()
        {
            UnhookPreCull();
            DetachCommandBuffer();
            if (_cmd != null) { _cmd.Dispose(); _cmd = null; }
            if (_shadowCmd != null) { _shadowCmd.Dispose(); _shadowCmd = null; }
            if (_cloudMat != null) { UnityEngine.Object.Destroy(_cloudMat); _cloudMat = null; }
            if (_shapeTex3D != null) { UnityEngine.Object.Destroy(_shapeTex3D); _shapeTex3D = null; }
            _cloudShader = null;
            _initialized = false;
            IsActive = false;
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

            // Update frustum corner rays right before culling -> zero mouse-look lag!
            _cloudMat.SetVector(IdFrustumBL, cam.ViewportPointToRay(new Vector3(0f, 0f, 0f)).direction);
            _cloudMat.SetVector(IdFrustumBR, cam.ViewportPointToRay(new Vector3(1f, 0f, 0f)).direction);
            _cloudMat.SetVector(IdFrustumTL, cam.ViewportPointToRay(new Vector3(0f, 1f, 0f)).direction);
            _cloudMat.SetVector(IdFrustumTR, cam.ViewportPointToRay(new Vector3(1f, 1f, 0f)).direction);

            Vector3 pos = cam.transform.position;
            _cloudMat.SetVector(IdCamPos, new Vector4(pos.x, pos.y, pos.z, cam.farClipPlane));
            _cloudMat.SetVector(IdCamForward, cam.transform.forward);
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

            float altMin = Mathf.Clamp(920f + altOffset, 600f, 1500f);
            float altMax = altMin + Mathf.Lerp(1300f, 2150f, coverage);
            // Flat-ocean slab with smooth horizon perspective compression (no artificial Earth-curvature gap!)
            _cloudMat.SetVector(IdLayerParams, new Vector4(altMin, altMax, 0f, 85000f));
            _cloudMat.SetVector(IdWeatherParams, new Vector4(coverage, density, wispy, stormDark));

            int raySteps = _cfg.CloudRaymarchSteps.Value;
            int lightSteps = raySteps >= 40 ? 6 : (raySteps >= 28 ? 5 : 4);
            float detailStrength = raySteps >= 28 ? 1.0f : 0.65f;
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

            float silverLining = Mathf.Lerp(1.15f, 0.25f, Mathf.Max(stormDark, nightFactor));
            _cloudMat.SetVector(IdLightDir, new Vector4(lightDir.x, lightDir.y, lightDir.z, sunElev));
            _cloudMat.SetVector(IdLightColor, new Vector4(directColor.r, directColor.g, directColor.b, silverLining));
            _cloudMat.SetVector(IdAmbientTop, new Vector4(ambTop.r, ambTop.g, ambTop.b, nightFactor));
            _cloudMat.SetVector(IdAmbientBottom, new Vector4(ambBot.r, ambBot.g, ambBot.b, thunderFlash));
            _cloudMat.SetVector(IdHorizonColor, new Vector4(horizonCol.r, horizonCol.g, horizonCol.b, fogFactor));

            float shadowStrength = _cfg.EnableCloudShadows.Value ? Mathf.Clamp01(_cfg.CloudShadowStrength.Value) : 0f;
            _cloudMat.SetVector(IdShadowParams, new Vector4(shadowStrength, 2400f, 1.0f, 0f));
        }

        private void RebuildCommandBufferIfNeeded(Camera cam)
        {
            float scale = Mathf.Clamp(_cfg.CloudResolutionScale.Value, 0.25f, 1.0f);
            int w = Mathf.Max(64, Mathf.RoundToInt(cam.pixelWidth * scale));
            int h = Mathf.Max(64, Mathf.RoundToInt(cam.pixelHeight * scale));
            bool shadowOn = _cfg.EnableCloudShadows.Value;

            if (_cmd == null) return;
            bool sizeChanged = (w != _lastCmdW || h != _lastCmdH || Mathf.Abs(scale - _lastResScale) >= 0.001f || _cmd.sizeInBytes == 0);
            if (sizeChanged)
            {
                _lastCmdW = w;
                _lastCmdH = h;
                _lastResScale = scale;

                _cmd.Clear();
                _cmd.GetTemporaryRT(IdTempCloudRT, w, h, 0, FilterMode.Bilinear, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
                _cmd.Blit(BuiltinRenderTextureType.None, IdTempCloudRT, _cloudMat, 0);
                _cmd.Blit(IdTempCloudRT, BuiltinRenderTextureType.CameraTarget, _cloudMat, 1);
                _cmd.ReleaseTemporaryRT(IdTempCloudRT);
            }

            if (_shadowCmd != null && (sizeChanged || shadowOn != _lastShadowEnabled || (shadowOn && _shadowCmd.sizeInBytes == 0)))
            {
                _lastShadowEnabled = shadowOn;
                _shadowCmd.Clear();
                if (shadowOn)
                {
                    _shadowCmd.Blit(BuiltinRenderTextureType.None, BuiltinRenderTextureType.CameraTarget, _cloudMat, 2);
                }
            }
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

                        // Perlin-Worley remap (gives crisp rounded cumulus lobes with wispy outer tendrils)
                        float pw = Mathf.Clamp01(Remap(perlin, 1f - w4, 1f, 0f, 1f));
                        pw = Mathf.Clamp01(Mathf.Lerp(w4, pw, 0.55f));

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
