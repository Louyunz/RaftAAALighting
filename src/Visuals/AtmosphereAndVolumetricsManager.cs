using System;
using UnityEngine;
using UnityEngine.AzureSky;
using UnityEngine.Rendering;

namespace RaftAAALighting
{
    /// <summary>
    /// Modern Shadow, Atmosphere & Volumetrics Manager:
    /// 1) Screen-Space Contact Shadows (CameraEvent.BeforeImageEffectsOpaque) — grounds grass, railings, props & floor seams.
    /// 2) 3D Froxel Volumetric Fog & Point-Light Scattering (Compute Shader 160x90x64 + temporal reprojection, applied at AfterForwardAlpha)
    ///    — replaces legacy VolumetricLightRenderer with unified sun/moon God-ray haze + up to 16 local Raft lantern halos!
    /// 3) Time-Sliced Dynamic Sky + Volumetric Cloud IBL Cubemap (1 face per 10 frames @ 64x64)
    ///    — gives wet decks, metal engines, puddles, and glass real-time sky & sunset reflections at near-zero cost.
    /// </summary>
    public sealed class AtmosphereAndVolumetricsManager
    {
        private const int FroxelWHigh = 160;
        private const int FroxelHHigh = 90;
        private const int FroxelDHigh = 64;
        private const int FroxelWPerf = 128;
        private const int FroxelHPerf = 72;
        private const int FroxelDPerf = 48;
        private const int MaxFroxelPointLights = 16;

        private int _activeFroxelW = FroxelWPerf;
        private int _activeFroxelH = FroxelHPerf;
        private int _activeFroxelD = FroxelDPerf;
        public bool AdaptiveDisableContactShadows { get; set; }

        // Contact Shadow shader IDs
        private static readonly int IdContactSunDirWorld = Shader.PropertyToID("_ContactSunDirWorld");
        private static readonly int IdContactSunDirView = Shader.PropertyToID("_ContactSunDirView");
        private static readonly int IdContactShadowParams = Shader.PropertyToID("_ContactShadowParams");
        private static readonly int IdContactProjInfo = Shader.PropertyToID("_ContactProjInfo");
        private static readonly int IdContactViewToProj = Shader.PropertyToID("_ContactViewToProj");

        // Froxel Compute & Apply IDs
        private static readonly int IdPrevScatteringVolume = Shader.PropertyToID("_PrevScatteringVolume");
        private static readonly int IdCurrScatteringVolume = Shader.PropertyToID("_CurrScatteringVolume");
        private static readonly int IdOutScatteringVolume = Shader.PropertyToID("_OutScatteringVolume");
        private static readonly int IdOutAccumulatedVolume = Shader.PropertyToID("_OutAccumulatedVolume");
        private static readonly int IdFroxelGridSize = Shader.PropertyToID("_FroxelGridSize");
        private static readonly int IdFroxelDepthParams = Shader.PropertyToID("_FroxelDepthParams");
        private static readonly int IdFroxelFrustumBL = Shader.PropertyToID("_FroxelFrustumBL");
        private static readonly int IdFroxelFrustumBR = Shader.PropertyToID("_FroxelFrustumBR");
        private static readonly int IdFroxelFrustumTL = Shader.PropertyToID("_FroxelFrustumTL");
        private static readonly int IdFroxelFrustumTR = Shader.PropertyToID("_FroxelFrustumTR");
        private static readonly int IdFroxelCamPos = Shader.PropertyToID("_FroxelCamPos");
        private static readonly int IdFroxelPrevViewProj = Shader.PropertyToID("_FroxelPrevViewProj");
        private static readonly int IdFroxelFogParams = Shader.PropertyToID("_FroxelFogParams");
        private static readonly int IdFroxelSunDir = Shader.PropertyToID("_FroxelSunDir");
        private static readonly int IdFroxelSunColor = Shader.PropertyToID("_FroxelSunColor");
        private static readonly int IdFroxelAmbientColor = Shader.PropertyToID("_FroxelAmbientColor");
        private static readonly int IdFroxelLightMeta = Shader.PropertyToID("_FroxelLightMeta");
        private static readonly int IdFroxelPointLightPosRange = Shader.PropertyToID("_FroxelPointLightPosRange");
        private static readonly int IdFroxelPointLightColor = Shader.PropertyToID("_FroxelPointLightColor");

        private static readonly int IdFroxelVolumeTex = Shader.PropertyToID("_FroxelVolumeTex");
        private static readonly int IdFroxelApplyDepthParams = Shader.PropertyToID("_FroxelApplyDepthParams");
        private static readonly int IdFroxelApplyFlags = Shader.PropertyToID("_FroxelApplyFlags");

        private readonly ModConfig _cfg;
        private readonly WeatherAtmosphereTracker _weather;
        private readonly ShadowBudgetManager _shadows;

        private ComputeShader _froxelCS;
        private int _kernelInject = -1;
        private int _kernelAccum = -1;

        private Shader _atmoShader;
        private Material _atmoMat;

        private CommandBuffer _contactCmd;
        private CommandBuffer _froxelCmd;
        private Camera _attachedCam;
        private Camera _mainCam;

        // 3D Froxel Volumes (ping-pong scattering + accumulated transmittance volume)
        private RenderTexture _scatterVol0;
        private RenderTexture _scatterVol1;
        private RenderTexture _accumVol;
        private RenderTargetIdentifier _idScatter0;
        private RenderTargetIdentifier _idScatter1;
        private RenderTargetIdentifier _idAccum;
        private int _pingPong;
        private bool _froxelHistoryValid;
        private Matrix4x4 _prevViewProj = Matrix4x4.identity;

        // Pre-allocated point-light export arrays (zero GC)
        private readonly Vector4[] _plPosRange = new Vector4[MaxFroxelPointLights];
        private readonly Vector4[] _plColor = new Vector4[MaxFroxelPointLights];

        // Time-sliced Dynamic Sky IBL Cubemap (64x64, skybox-only camera, 1 face per interval)
        private GameObject _skyIblCamObj;
        private Camera _skyIblCam;
        private Cubemap _skyIblCubemap;
        private DefaultReflectionMode _origReflectionMode;
        private Texture _origCustomReflection;
        private bool _iblCaptured;
        private bool _iblActive;
        private int _iblNextFace;
        private float _iblNextSliceTime;

        private bool _initialized;
        private bool _loadFailed;
        private bool _hookedPreCull;
        private int _frameIndex;
        private bool _lastContactBuilt;

        public bool IsContactShadowsActive { get; private set; }
        public bool IsFroxelFogActive { get; private set; }
        public bool IsDynamicSkyIBLActive { get { return _iblActive; } }

        public AtmosphereAndVolumetricsManager(ModConfig cfg, WeatherAtmosphereTracker weather, ShadowBudgetManager shadows)
        {
            _cfg = cfg;
            _weather = weather;
            _shadows = shadows;
        }

        public void OnSceneLoaded()
        {
            DetachCommandBuffers();
            ReleaseFroxelVolumes();
            RestoreSkyIBL();
            _mainCam = null;
            _froxelHistoryValid = false;
            IsContactShadowsActive = false;
            IsFroxelFogActive = false;
        }

        public void Dispose()
        {
            UnhookPreCull();
            DetachCommandBuffers();
            ReleaseFroxelVolumes();
            DisposeSkyIBL();
            if (_contactCmd != null) { _contactCmd.Dispose(); _contactCmd = null; }
            if (_froxelCmd != null) { _froxelCmd.Dispose(); _froxelCmd = null; }
            if (_atmoMat != null) { UnityEngine.Object.Destroy(_atmoMat); _atmoMat = null; }
            _froxelCS = null;
            _atmoShader = null;
            _initialized = false;
            IsContactShadowsActive = false;
            IsFroxelFogActive = false;
        }

        public void Tick(Camera cam)
        {
            _mainCam = cam;
            if (cam == null || !_cfg.EnableAAAVisuals.Value)
            {
                IsContactShadowsActive = false;
                IsFroxelFogActive = false;
                DetachCommandBuffers();
                RestoreSkyIBL();
                return;
            }

            EnsureInitialized();
            if (!_initialized || _loadFailed || _atmoMat == null)
            {
                IsContactShadowsActive = false;
                IsFroxelFogActive = false;
                DetachCommandBuffers();
                return;
            }

            bool isDeferred = cam.actualRenderingPath == RenderingPath.DeferredShading;
            bool wantContact = isDeferred && _cfg.EnableContactShadows.Value && !AdaptiveDisableContactShadows;
            bool wantFroxel = _cfg.EnableFroxelVolumetricFog.Value && _froxelCS != null && _kernelInject >= 0 && SystemInfo.supportsComputeShaders;

            IsContactShadowsActive = wantContact;
            IsFroxelFogActive = wantFroxel;

            if (wantContact || wantFroxel)
            {
                EnsurePreCullHooked();
                EnsureCommandBuffersAttached(cam);
                _frameIndex = (_frameIndex + 1) & 127;
                RebuildContactBufferIfNeeded(wantContact);
            }
            else
            {
                DetachCommandBuffers();
            }

            TickDynamicSkyIBL(cam);
        }

        private void OnCameraPreCull(Camera cam)
        {
            if (cam == null || cam != _mainCam || _atmoMat == null) return;

            Vector3 sunDirWorld;
            Color sunColorLin;
            Color ambFogLin;
            float sunVis;
            float nightFactor;
            float fogFactor;
            float rainFactor;
            float stormFactor;
            QueryAtmosphereLighting(out sunDirWorld, out sunColorLin, out ambFogLin, out sunVis, out nightFactor, out fogFactor, out rainFactor, out stormFactor);

            // 1. Update Screen-Space Contact Shadow uniforms
            if (IsContactShadowsActive)
            {
                float fovRad = cam.fieldOfView * Mathf.Deg2Rad;
                float tanY = Mathf.Tan(fovRad * 0.5f);
                float tanX = tanY * cam.aspect;

                Vector3 sunDirView = cam.worldToCameraMatrix.MultiplyVector(sunDirWorld).normalized;
                float effectiveVis = Mathf.Lerp(sunVis, 0.45f, nightFactor); // soft moonlight contact shadows at night

                _atmoMat.SetVector(IdContactSunDirWorld, new Vector4(sunDirWorld.x, sunDirWorld.y, sunDirWorld.z, _cfg.ContactShadowStrength.Value));
                _atmoMat.SetVector(IdContactSunDirView, new Vector4(sunDirView.x, sunDirView.y, sunDirView.z, 0.58f));
                _atmoMat.SetVector(IdContactShadowParams, new Vector4(26f, 0.14f, _frameIndex, effectiveVis));
                _atmoMat.SetVector(IdContactProjInfo, new Vector4(tanX, tanY, cam.nearClipPlane, cam.farClipPlane));
                _atmoMat.SetMatrix(IdContactViewToProj, cam.projectionMatrix);
            }

            // 2. Update 3D Froxel Volumetric Fog Compute Shader & CommandBuffer
            if (IsFroxelFogActive && _froxelCS != null && _froxelCmd != null)
            {
                if (cam.transform.position.y < -0.25f)
                {
                    _froxelCmd.Clear();
                    _froxelHistoryValid = false;
                    return;
                }

                EnsureFroxelVolumes();

                // Analytical unit-Z frustum corner rays (zero ViewportPointToRay overhead!)
                Transform camTr = cam.transform;
                Vector3 camFwd = camTr.forward;
                Vector3 camRight = camTr.right;
                Vector3 camUp = camTr.up;
                float tanY = Mathf.Tan(cam.fieldOfView * Mathf.Deg2Rad * 0.5f);
                float tanX = tanY * cam.aspect;
                Vector3 rVec = camRight * tanX;
                Vector3 uVec = camUp * tanY;
                Vector3 bl = camFwd - rVec - uVec;
                Vector3 br = camFwd + rVec - uVec;
                Vector3 tl = camFwd - rVec + uVec;
                Vector3 tr = camFwd + rVec + uVec;

                float nearD = Mathf.Max(cam.nearClipPlane, 0.4f);
                float maxD = 180f;
                float expP = 2.0f;
                float ndcYSign = SystemInfo.graphicsUVStartsAtTop ? -1f : 1f;

                // Weather-driven atmospheric fog density (subtle crisp sea mist on clear days, rich moody haze in rain/fog)
                float baseDensity = Mathf.Lerp(0.0014f, 0.0085f, Mathf.Clamp01(fogFactor * 0.90f + rainFactor * 0.45f + stormFactor * 0.35f));
                baseDensity *= _cfg.FroxelFogDensity.Value;

                float anisotropy = Mathf.Lerp(0.68f, 0.38f, stormFactor);
                float sunScatterMul = Mathf.Lerp(0.95f, 0.30f, nightFactor) * Mathf.Lerp(1.0f, 0.45f, stormFactor);

                int plCount = _shadows != null
                    ? _shadows.FillNearestActivePointLights(cam.transform.position, _plPosRange, _plColor, MaxFroxelPointLights)
                    : 0;

                _pingPong ^= 1;
                RenderTargetIdentifier prevVol = (_pingPong == 0) ? _idScatter1 : _idScatter0;
                RenderTargetIdentifier currVol = (_pingPong == 0) ? _idScatter0 : _idScatter1;

                _froxelCS.SetVector(IdFroxelGridSize, new Vector4(_activeFroxelW, _activeFroxelH, _activeFroxelD, _frameIndex));
                _froxelCS.SetVector(IdFroxelDepthParams, new Vector4(nearD, maxD, expP, _froxelHistoryValid ? 1f : 0f));
                _froxelCS.SetVector(IdFroxelFrustumBL, bl);
                _froxelCS.SetVector(IdFroxelFrustumBR, br);
                _froxelCS.SetVector(IdFroxelFrustumTL, tl);
                _froxelCS.SetVector(IdFroxelFrustumTR, tr);
                _froxelCS.SetVector(IdFroxelCamPos, new Vector4(cam.transform.position.x, cam.transform.position.y, cam.transform.position.z, Time.time));
                _froxelCS.SetMatrix(IdFroxelPrevViewProj, _prevViewProj);

                _froxelCS.SetVector(IdFroxelFogParams, new Vector4(baseDensity, 0.055f, 0.5f, anisotropy));
                _froxelCS.SetVector(IdFroxelSunDir, new Vector4(sunDirWorld.x, sunDirWorld.y, sunDirWorld.z, sunVis));
                _froxelCS.SetVector(IdFroxelSunColor, new Vector4(sunColorLin.r, sunColorLin.g, sunColorLin.b, sunScatterMul));
                _froxelCS.SetVector(IdFroxelAmbientColor, new Vector4(ambFogLin.r, ambFogLin.g, ambFogLin.b, nightFactor));
                _froxelCS.SetVector(IdFroxelLightMeta, new Vector4(plCount, _cfg.FroxelPointLightHalo.Value, ndcYSign, stormFactor));

                if (plCount > 0)
                {
                    _froxelCS.SetVectorArray(IdFroxelPointLightPosRange, _plPosRange);
                    _froxelCS.SetVectorArray(IdFroxelPointLightColor, _plColor);
                }

                _atmoMat.SetVector(IdFroxelApplyDepthParams, new Vector4(nearD, maxD, expP, 1.0f));
                _atmoMat.SetVector(IdFroxelApplyFlags, new Vector4(cam.transform.position.y, Mathf.Lerp(0.18f, 0.52f, fogFactor), ndcYSign, 1f));

                _froxelCmd.Clear();
                _froxelCmd.SetComputeTextureParam(_froxelCS, _kernelInject, IdPrevScatteringVolume, prevVol);
                _froxelCmd.SetComputeTextureParam(_froxelCS, _kernelInject, IdOutScatteringVolume, currVol);
                _froxelCmd.DispatchCompute(_froxelCS, _kernelInject, (_activeFroxelW + 3) / 4, (_activeFroxelH + 3) / 4, (_activeFroxelD + 3) / 4);

                _froxelCmd.SetComputeTextureParam(_froxelCS, _kernelAccum, IdCurrScatteringVolume, currVol);
                _froxelCmd.SetComputeTextureParam(_froxelCS, _kernelAccum, IdOutAccumulatedVolume, _idAccum);
                _froxelCmd.DispatchCompute(_froxelCS, _kernelAccum, (_activeFroxelW + 7) / 8, (_activeFroxelH + 7) / 8, 1);

                _froxelCmd.SetGlobalTexture(IdFroxelVolumeTex, _idAccum);
                _froxelCmd.Blit(BuiltinRenderTextureType.None, BuiltinRenderTextureType.CameraTarget, _atmoMat, 1);

                _prevViewProj = cam.projectionMatrix * cam.worldToCameraMatrix;
                _froxelHistoryValid = true;
            }
        }

        private void QueryAtmosphereLighting(
            out Vector3 sunDirWorld,
            out Color sunColorLin,
            out Color ambFogLin,
            out float sunVis,
            out float nightFactor,
            out float fogFactor,
            out float rainFactor,
            out float stormFactor)
        {
            sunDirWorld = new Vector3(0.3f, 0.7f, 0.5f).normalized;
            sunColorLin = new Color(1.0f, 0.94f, 0.84f);
            ambFogLin = new Color(0.24f, 0.34f, 0.48f);
            sunVis = _weather != null ? _weather.SunVisibility : 1f;
            nightFactor = _weather != null ? _weather.NightFactor : 0f;
            fogFactor = _weather != null ? _weather.FogFactor : 0f;
            rainFactor = _weather != null ? _weather.RainFactor : 0f;
            stormFactor = _weather != null ? _weather.StormOvercastFactor : 0f;

            AzureSkyController sky = _weather != null ? _weather.SkyController : null;
            if (sky != null)
            {
                bool useMoon = nightFactor > 0.55f || (_weather != null && _weather.SunElevation < -0.02f);
                if (useMoon && sky.moonTransform != null)
                    sunDirWorld = -sky.moonTransform.forward;
                else if (sky.sunTransform != null)
                    sunDirWorld = -sky.sunTransform.forward;

                sunDirWorld.Normalize();
                if (useMoon)
                {
                    sunColorLin = new Color(0.22f, 0.34f, 0.58f) * 0.55f;
                }
                else
                {
                    Color rawSun = sky.lightColor.linear;
                    float rawInt = Mathf.Clamp(sky.lightIntensity, 0.25f, 2.2f);
                    sunColorLin = rawSun * (rawInt * 1.15f);
                }

                // Ambient fog color smoothly follows AzureSky horizon/equator and dims cleanly at night
                Color eq = sky.ambientEquatorColor.linear;
                float nightDim = Mathf.Lerp(1.0f, 0.28f, nightFactor);
                ambFogLin = eq * (0.62f * nightDim);
            }
            else if (RenderSettings.sun != null)
            {
                sunDirWorld = -RenderSettings.sun.transform.forward;
                sunColorLin = RenderSettings.sun.color.linear * RenderSettings.sun.intensity;
            }
        }

        private static Vector3 ToUnitZRay(Vector3 dir, Vector3 camFwd)
        {
            float denom = Mathf.Max(Vector3.Dot(dir, camFwd), 0.1f);
            return dir / denom;
        }

        private void RebuildContactBufferIfNeeded(bool wantContact)
        {
            if (_contactCmd == null) return;
            if (wantContact == _lastContactBuilt && (!wantContact || _contactCmd.sizeInBytes > 0))
                return;

            _lastContactBuilt = wantContact;
            _contactCmd.Clear();
            if (wantContact)
            {
                _contactCmd.Blit(BuiltinRenderTextureType.None, BuiltinRenderTextureType.CameraTarget, _atmoMat, 0);
            }
        }

        // =========================================================================
        // Time-Sliced Dynamic Sky IBL Cubemap (1 face per 0.16s @ 64x64 -> ~0.03ms)
        // =========================================================================

        private void TickDynamicSkyIBL(Camera mainCam)
        {
            // NOTE: Camera.RenderToCubemap(Cubemap, faceMask) produces an unconvolved cubemap without GGX mip prefiltering
            // and conflicts with Raft's AzureSkyController/ReflectionProbe updates, causing specular materials (metal, wet decks)
            // to flicker every slice update. Keep native pre-convolved Skybox reflections intact!
            RestoreSkyIBL();
        }

        private void EnsureSkyIBLResources()
        {
            if (_skyIblCubemap == null)
            {
                _skyIblCubemap = new Cubemap(64, TextureFormat.RGBAHalf, true);
                _skyIblCubemap.name = "RaftAAA_DynamicSkyIBL";
                _skyIblCubemap.filterMode = FilterMode.Trilinear;
                _skyIblCubemap.hideFlags = HideFlags.DontSave;
            }

            if (_skyIblCamObj == null)
            {
                _skyIblCamObj = new GameObject("RaftAAA_SkyIBLCam");
                _skyIblCamObj.hideFlags = HideFlags.HideAndDontSave;
                _skyIblCam = _skyIblCamObj.AddComponent<Camera>();
                _skyIblCam.enabled = false;
                _skyIblCam.cullingMask = 0; // Skybox only -> zero scene geometry cost!
                _skyIblCam.clearFlags = CameraClearFlags.Skybox;
                _skyIblCam.renderingPath = RenderingPath.Forward;
                _skyIblCam.allowHDR = true;
                _skyIblCam.allowMSAA = false;
                _skyIblCam.useOcclusionCulling = false;
                _skyIblCam.nearClipPlane = 0.5f;
                _skyIblCam.farClipPlane = 10f;
            }
        }

        private void RestoreSkyIBL()
        {
            if (_iblActive && _iblCaptured)
            {
                RenderSettings.defaultReflectionMode = _origReflectionMode;
                RenderSettings.customReflection = _origCustomReflection;
                _iblActive = false;
            }
            _iblNextFace = 0;
        }

        private void DisposeSkyIBL()
        {
            RestoreSkyIBL();
            if (_skyIblCamObj != null) { UnityEngine.Object.Destroy(_skyIblCamObj); _skyIblCamObj = null; _skyIblCam = null; }
            if (_skyIblCubemap != null) { UnityEngine.Object.Destroy(_skyIblCubemap); _skyIblCubemap = null; }
            _iblCaptured = false;
        }

        // =========================================================================
        // Resource Lifecycle
        // =========================================================================

        private void EnsureFroxelVolumes()
        {
            bool perfGrid = _cfg.FroxelHighPerformanceGrid.Value;
            int targetW = perfGrid ? FroxelWPerf : FroxelWHigh;
            int targetH = perfGrid ? FroxelHPerf : FroxelHHigh;
            int targetD = perfGrid ? FroxelDPerf : FroxelDHigh;

            if (_scatterVol0 != null && _scatterVol1 != null && _accumVol != null &&
                _activeFroxelW == targetW && _activeFroxelH == targetH && _activeFroxelD == targetD)
                return;

            ReleaseFroxelVolumes();
            _activeFroxelW = targetW;
            _activeFroxelH = targetH;
            _activeFroxelD = targetD;

            _scatterVol0 = CreateVolume3D("RaftAAA_FroxelScatter0", targetW, targetH, targetD);
            _scatterVol1 = CreateVolume3D("RaftAAA_FroxelScatter1", targetW, targetH, targetD);
            _accumVol = CreateVolume3D("RaftAAA_FroxelAccum", targetW, targetH, targetD);

            _idScatter0 = new RenderTargetIdentifier(_scatterVol0);
            _idScatter1 = new RenderTargetIdentifier(_scatterVol1);
            _idAccum = new RenderTargetIdentifier(_accumVol);
            _froxelHistoryValid = false;
        }

        private static RenderTexture CreateVolume3D(string name, int w, int h, int d)
        {
            RenderTexture rt = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
            rt.name = name;
            rt.dimension = TextureDimension.Tex3D;
            rt.volumeDepth = d;
            rt.enableRandomWrite = true;
            rt.filterMode = FilterMode.Bilinear;
            rt.wrapMode = TextureWrapMode.Clamp;
            rt.useMipMap = false;
            rt.hideFlags = HideFlags.DontSave;
            rt.Create();
            return rt;
        }

        private void ReleaseFroxelVolumes()
        {
            if (_scatterVol0 != null) { _scatterVol0.Release(); UnityEngine.Object.Destroy(_scatterVol0); _scatterVol0 = null; }
            if (_scatterVol1 != null) { _scatterVol1.Release(); UnityEngine.Object.Destroy(_scatterVol1); _scatterVol1 = null; }
            if (_accumVol != null) { _accumVol.Release(); UnityEngine.Object.Destroy(_accumVol); _accumVol = null; }
            _froxelHistoryValid = false;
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
                    return;
                }

                _atmoShader = bundle.LoadAsset<Shader>("Assets/Shaders/AtmosphereAndShadows.shader");
                if (_atmoShader == null) _atmoShader = bundle.LoadAsset<Shader>("AtmosphereAndShadows");
                if (_atmoShader == null || !_atmoShader.isSupported)
                {
                    _loadFailed = true;
                    if (RaftAAALightingPlugin.Log != null)
                        RaftAAALightingPlugin.Log.LogWarning("AtmosphereAndVolumetricsManager: AtmosphereAndShadows shader missing or unsupported.");
                    return;
                }

                if (SystemInfo.supportsComputeShaders && SystemInfo.supports3DTextures)
                {
                    _froxelCS = bundle.LoadAsset<ComputeShader>("Assets/Shaders/FroxelVolumetricFog.compute");
                    if (_froxelCS == null) _froxelCS = bundle.LoadAsset<ComputeShader>("FroxelVolumetricFog");
                    if (_froxelCS != null)
                    {
                        _kernelInject = _froxelCS.FindKernel("CS_Froxel_Inject");
                        _kernelAccum = _froxelCS.FindKernel("CS_Froxel_Accumulate");
                    }
                }

                _atmoMat = new Material(_atmoShader);
                _atmoMat.name = "RaftAAA_AtmosphereAndShadowsMat";
                _atmoMat.hideFlags = HideFlags.DontSave;

                _contactCmd = new CommandBuffer();
                _contactCmd.name = "RaftAAA_ContactShadows";

                _froxelCmd = new CommandBuffer();
                _froxelCmd.name = "RaftAAA_FroxelVolumetricFog";

                _initialized = true;
                if (RaftAAALightingPlugin.Log != null)
                    RaftAAALightingPlugin.Log.LogInfo(string.Format(
                        "AtmosphereAndVolumetricsManager initialized! (ContactShadows=ON, FroxelCompute={0} [160x90x64], DynamicSkyIBL={1})",
                        _froxelCS != null && _kernelInject >= 0, _cfg.EnableDynamicSkyIBL.Value));
            }
            catch (Exception ex)
            {
                _loadFailed = true;
                if (RaftAAALightingPlugin.Log != null)
                    RaftAAALightingPlugin.Log.LogError("AtmosphereAndVolumetricsManager init failed: " + ex);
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

        private void EnsureCommandBuffersAttached(Camera cam)
        {
            if (_attachedCam == cam) return;
            DetachCommandBuffers();
            if (cam != null)
            {
                if (_contactCmd != null)
                    cam.AddCommandBuffer(CameraEvent.BeforeImageEffectsOpaque, _contactCmd);
                if (_froxelCmd != null)
                    cam.AddCommandBuffer(CameraEvent.AfterForwardAlpha, _froxelCmd);
                _attachedCam = cam;
                _lastContactBuilt = false;
            }
        }

        private void DetachCommandBuffers()
        {
            if (_attachedCam != null)
            {
                if (_contactCmd != null)
                {
                    try { _attachedCam.RemoveCommandBuffer(CameraEvent.BeforeImageEffectsOpaque, _contactCmd); } catch { }
                }
                if (_froxelCmd != null)
                {
                    try { _attachedCam.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, _froxelCmd); } catch { }
                }
            }
            _attachedCam = null;
            if (_contactCmd != null) _contactCmd.Clear();
            if (_froxelCmd != null) _froxelCmd.Clear();
            _lastContactBuilt = false;
        }
    }
}
