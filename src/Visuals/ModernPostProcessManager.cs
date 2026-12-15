using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace RaftAAALighting
{
    /// <summary>
    /// Modern merged post-processing pipeline replacing Unity Post-Processing Stack v1's heavy legacy passes:
    /// 1) Compute Shader XeGTAO (half-res horizon-based AO + depth-aware bilateral denoise + multi-bounce composite)
    ///    injected at CameraEvent.BeforeImageEffectsOpaque (reads Deferred G-Buffer directly, zero extra geo pass).
    /// 2) Dual-Kawase HDR Bloom (32-bit R11G11B10Float pyramid, Karis anti-flicker prefilter) +
    ///    Single-Pass Uber-Post (RCAS Sharpen + BSL Color Balance + AgX/ACES/Neutral Tonemap + Vignette + IGN Dither)
    ///    injected at CameraEvent.BeforeImageEffects.
    /// Leaves PostProcessingBehaviour strictly for TAA/FXAA (and optional SSR) so legacy SSAO/Bloom/ColorGrading cost = 0!
    /// </summary>
    public sealed class ModernPostProcessManager
    {
        private const int BloomMips = 5;

        private static readonly int IdDepthTex = Shader.PropertyToID("_DepthTex");
        private static readonly int IdGBuffer2Tex = Shader.PropertyToID("_GBuffer2Tex");
        private static readonly int IdInAORaw = Shader.PropertyToID("_InAORaw");
        private static readonly int IdOutAORaw = Shader.PropertyToID("_OutAORaw");
        private static readonly int IdOutAODenoised = Shader.PropertyToID("_OutAODenoised");
        private static readonly int IdGTAOParams = Shader.PropertyToID("_GTAOParams");
        private static readonly int IdGTAORes = Shader.PropertyToID("_GTAORes");
        private static readonly int IdGTAOProjInfo = Shader.PropertyToID("_GTAOProjInfo");
        private static readonly int IdGTAOZBufferParams = Shader.PropertyToID("_GTAOZBufferParams");
        private static readonly int IdGTAOWorldToView = Shader.PropertyToID("_GTAOWorldToView");

        private static readonly int IdGTAOTex = Shader.PropertyToID("_GTAOTex");
        private static readonly int IdBloomTex = Shader.PropertyToID("_BloomTex");
        private static readonly int IdBloomPrefilterParams = Shader.PropertyToID("_BloomPrefilterParams");
        private static readonly int IdBloomComposeParams = Shader.PropertyToID("_BloomComposeParams");
        private static readonly int IdColorGradeParams = Shader.PropertyToID("_ColorGradeParams");
        private static readonly int IdUberPostFlags = Shader.PropertyToID("_UberPostFlags");
        private static readonly int IdLiftColor = Shader.PropertyToID("_LiftColor");
        private static readonly int IdGammaColor = Shader.PropertyToID("_GammaColor");
        private static readonly int IdGainColor = Shader.PropertyToID("_GainColor");
        private static readonly int IdModernMiscParams = Shader.PropertyToID("_ModernMiscParams");

        private static readonly int IdSrcCopyRT = Shader.PropertyToID("_RaftAAA_UberSrcCopyRT");
        private static readonly int[] IdBloomDownRT = new int[BloomMips]
        {
            Shader.PropertyToID("_RaftAAA_BloomMip0"),
            Shader.PropertyToID("_RaftAAA_BloomMip1"),
            Shader.PropertyToID("_RaftAAA_BloomMip2"),
            Shader.PropertyToID("_RaftAAA_BloomMip3"),
            Shader.PropertyToID("_RaftAAA_BloomMip4")
        };

        private readonly ModConfig _cfg;
        private readonly WeatherAtmosphereTracker _weather;

        private ComputeShader _gtaoCS;
        private int _kernelGTAOMain = -1;
        private int _kernelGTAODenoise = -1;

        private Shader _postShader;
        private Material _postMat;

        private CommandBuffer _gtaoCmd;
        private CommandBuffer _postCmd;
        private Camera _attachedCam;
        private Camera _mainCam;

        private RenderTexture _aoRawRT;
        private RenderTexture _aoDenoisedRT;
        private RenderTargetIdentifier _idAoRaw;
        private RenderTargetIdentifier _idAoDenoised;

        private RenderTextureFormat _bloomFormat = RenderTextureFormat.RGB111110Float;
        private bool _initialized;
        private bool _loadFailed;
        private bool _hookedPreCull;

        private int _lastW;
        private int _lastH;
        private bool _lastGtaoBuilt;
        private bool _lastBloomBuilt;
        private int _frameIndex;

        public bool IsModernAOActive { get; private set; }
        public bool IsModernUberPostActive { get; private set; }

        public ModernPostProcessManager(ModConfig cfg, WeatherAtmosphereTracker weather)
        {
            _cfg = cfg;
            _weather = weather;
        }

        public void OnSceneLoaded()
        {
            DetachCommandBuffers();
            ReleaseGTAORTs();
            _mainCam = null;
            _lastW = 0;
            _lastH = 0;
            IsModernAOActive = false;
            IsModernUberPostActive = false;
        }

        public void Dispose()
        {
            UnhookPreCull();
            DetachCommandBuffers();
            ReleaseGTAORTs();
            if (_gtaoCmd != null) { _gtaoCmd.Dispose(); _gtaoCmd = null; }
            if (_postCmd != null) { _postCmd.Dispose(); _postCmd = null; }
            if (_postMat != null) { UnityEngine.Object.Destroy(_postMat); _postMat = null; }
            _gtaoCS = null;
            _postShader = null;
            _initialized = false;
            IsModernAOActive = false;
            IsModernUberPostActive = false;
        }

        public void Tick(Camera cam)
        {
            _mainCam = cam;

            bool masterOn = cam != null && _cfg.EnableAAAVisuals.Value && _cfg.EnableModernPostProcessing.Value;
            if (!masterOn)
            {
                IsModernAOActive = false;
                IsModernUberPostActive = false;
                DetachCommandBuffers();
                return;
            }

            EnsureInitialized();
            if (!_initialized || _loadFailed || _postMat == null)
            {
                IsModernAOActive = false;
                IsModernUberPostActive = false;
                DetachCommandBuffers();
                return;
            }

            bool isDeferred = cam.actualRenderingPath == RenderingPath.DeferredShading;
            bool wantAO = isDeferred && _cfg.EnableContactAO.Value && _gtaoCS != null && _kernelGTAOMain >= 0 && SystemInfo.supportsComputeShaders;
            bool wantUber = true;

            IsModernAOActive = wantAO;
            IsModernUberPostActive = wantUber;

            EnsurePreCullHooked();
            EnsureCommandBuffersAttached(cam);

            _frameIndex = (_frameIndex + 1) & 63;
            UpdateMaterialUniforms();
            RebuildCommandBuffersIfNeeded(cam, wantAO);
        }

        private void OnCameraPreCull(Camera cam)
        {
            if (cam == null || cam != _mainCam || !IsModernAOActive || _gtaoCS == null) return;

            int halfW = _aoRawRT != null ? _aoRawRT.width : Mathf.Max(64, cam.pixelWidth / 2);
            int halfH = _aoRawRT != null ? _aoRawRT.height : Mathf.Max(64, cam.pixelHeight / 2);

            float fovRad = cam.fieldOfView * Mathf.Deg2Rad;
            float tanHalfFovY = Mathf.Tan(fovRad * 0.5f);
            float tanHalfFovX = tanHalfFovY * cam.aspect;
            float near = Mathf.Max(cam.nearClipPlane, 0.01f);
            float far = Mathf.Max(cam.farClipPlane, near + 1f);

            // Compute exact Unity _ZBufferParams matching DX11 Reverse-Z or standard Z
            float zx, zy;
            if (SystemInfo.usesReversedZBuffer)
            {
                zx = -1f + (far / near);
                zy = 1f;
            }
            else
            {
                zx = 1f - (far / near);
                zy = far / near;
            }
            Vector4 zBufParams = new Vector4(zx, zy, zx / far, zy / far);

            // DX11 / D3D12 / Metal / Vulkan have top-left UV origin -> ndcYSign = -1.0
            float ndcYSign = SystemInfo.graphicsUVStartsAtTop ? -1f : 1f;

            _gtaoCS.SetVector(IdGTAOParams, new Vector4(_cfg.AORadius.Value, _cfg.AOIntensity.Value, ndcYSign, _frameIndex));
            _gtaoCS.SetVector(IdGTAORes, new Vector4(halfW, halfH, 1f / halfW, 1f / halfH));
            _gtaoCS.SetVector(IdGTAOProjInfo, new Vector4(tanHalfFovX, tanHalfFovY, near, far));
            _gtaoCS.SetVector(IdGTAOZBufferParams, zBufParams);
            _gtaoCS.SetMatrix(IdGTAOWorldToView, cam.worldToCameraMatrix);
        }

        private void UpdateMaterialUniforms()
        {
            if (_postMat == null) return;

            bool bloomOn = _cfg.EnableFilmicBloom.Value && _cfg.BloomIntensity.Value > 0.001f;
            float threshold = _cfg.FixHazySun.Value
                ? Mathf.Max(_cfg.BloomThreshold.Value, 1.45f)
                : _cfg.BloomThreshold.Value;
            float softKnee = _cfg.FixHazySun.Value ? 0.30f : 0.45f;
            float scatter = _cfg.FixHazySun.Value ? 0.85f : 1.05f;

            _postMat.SetVector(IdBloomPrefilterParams, new Vector4(threshold, softKnee, 12.0f, 0f));
            _postMat.SetVector(IdBloomComposeParams, new Vector4(_cfg.BloomIntensity.Value * 0.55f, scatter, bloomOn ? 1f : 0f, 0f));

            // Exposure combines user ExposureBias + night darkness & weather dimming feel
            float ev = _cfg.ExposureBias.Value;
            if (_weather != null)
            {
                ev += _weather.NightFactor * (_cfg.NightDarknessOffset.Value * 0.25f);
            }
            float exposureMul = Mathf.Pow(2f, ev);

            ColorStyle style = _cfg.ColorGradingStyle.Value;
            int tmMode = 1; // AgX default!
            if (style == ColorStyle.VanillaColor) tmMode = 0;
            else if (style == ColorStyle.ACESFilmic) tmMode = 2;
            else if (!_cfg.UseAgXToneMapping.Value) tmMode = 3; // BSL Neutral

            float contrast = (style == ColorStyle.VanillaColor) ? 1.0f : _cfg.Contrast.Value;
            float sat = (style == ColorStyle.VanillaColor) ? 1.0f : _cfg.Saturation.Value;
            float temp = (style == ColorStyle.VanillaColor) ? 0.0f : _cfg.WarmthTemperature.Value;

            _postMat.SetVector(IdColorGradeParams, new Vector4(exposureMul, contrast, sat, temp));

            float vigInt = _cfg.EnableSubtleVignette.Value ? _cfg.VignetteIntensity.Value : 0f;
            float dither = _cfg.EnableDithering.Value ? 1f : 0f;
            float rcas = _cfg.RCASSharpness.Value;
            _postMat.SetVector(IdUberPostFlags, new Vector4(tmMode, vigInt, dither, rcas));

            if (style == ColorStyle.BSLVibrant)
            {
                _postMat.SetVector(IdLiftColor, new Vector4(0.955f, 0.985f, 1.045f, 0f));
                _postMat.SetVector(IdGammaColor, new Vector4(1.002f, 1.000f, 0.994f, 0f));
                _postMat.SetVector(IdGainColor, new Vector4(1.015f, 1.000f, 0.985f, 0f));
            }
            else
            {
                _postMat.SetVector(IdLiftColor, new Vector4(1f, 1f, 1f, 0f));
                _postMat.SetVector(IdGammaColor, new Vector4(1f, 1f, 1f, 0f));
                _postMat.SetVector(IdGainColor, new Vector4(1f, 1f, 1f, 0f));
            }

            _postMat.SetVector(IdModernMiscParams, new Vector4(_frameIndex, 0.85f, 0f, 0f));
        }

        private void RebuildCommandBuffersIfNeeded(Camera cam, bool wantAO)
        {
            int w = Mathf.Max(64, cam.pixelWidth);
            int h = Mathf.Max(64, cam.pixelHeight);
            bool bloomOn = _cfg.EnableFilmicBloom.Value && _cfg.BloomIntensity.Value > 0.001f;

            bool needRebuild = (w != _lastW || h != _lastH || wantAO != _lastGtaoBuilt || bloomOn != _lastBloomBuilt
                || (_postCmd != null && _postCmd.sizeInBytes == 0));
            if (!needRebuild) return;

            _lastW = w;
            _lastH = h;
            _lastGtaoBuilt = wantAO;
            _lastBloomBuilt = bloomOn;

            // 1. XeGTAO Compute CommandBuffer (BeforeImageEffectsOpaque)
            if (_gtaoCmd != null)
            {
                _gtaoCmd.Clear();
                if (wantAO)
                {
                    int halfW = Mathf.Max(32, w / 2);
                    int halfH = Mathf.Max(32, h / 2);
                    EnsureGTAORTs(halfW, halfH);

                    int gx = (halfW + 7) / 8;
                    int gy = (halfH + 7) / 8;

                    _gtaoCmd.SetComputeTextureParam(_gtaoCS, _kernelGTAOMain, IdDepthTex, BuiltinRenderTextureType.Depth);
                    _gtaoCmd.SetComputeTextureParam(_gtaoCS, _kernelGTAOMain, IdGBuffer2Tex, BuiltinRenderTextureType.GBuffer2);
                    _gtaoCmd.SetComputeTextureParam(_gtaoCS, _kernelGTAOMain, IdOutAORaw, _idAoRaw);
                    _gtaoCmd.DispatchCompute(_gtaoCS, _kernelGTAOMain, gx, gy, 1);

                    _gtaoCmd.SetComputeTextureParam(_gtaoCS, _kernelGTAODenoise, IdInAORaw, _idAoRaw);
                    _gtaoCmd.SetComputeTextureParam(_gtaoCS, _kernelGTAODenoise, IdOutAODenoised, _idAoDenoised);
                    _gtaoCmd.DispatchCompute(_gtaoCS, _kernelGTAODenoise, gx, gy, 1);

                    _gtaoCmd.SetGlobalTexture(IdGTAOTex, _idAoDenoised);
                    _gtaoCmd.Blit(BuiltinRenderTextureType.None, BuiltinRenderTextureType.CameraTarget, _postMat, 0);
                }
            }

            // 2. Dual-Kawase Bloom + Single-Pass AgX Uber-Post CommandBuffer (BeforeImageEffects)
            if (_postCmd != null)
            {
                _postCmd.Clear();

                RenderTextureFormat hdrFmt = cam.allowHDR ? _bloomFormat : RenderTextureFormat.Default;
                _postCmd.GetTemporaryRT(IdSrcCopyRT, w, h, 0, FilterMode.Bilinear, hdrFmt, RenderTextureReadWrite.Linear);
                _postCmd.Blit(BuiltinRenderTextureType.CameraTarget, IdSrcCopyRT);

                if (bloomOn)
                {
                    int mw = Mathf.Max(16, w / 2);
                    int mh = Mathf.Max(16, h / 2);
                    int activeMips = 0;

                    for (int i = 0; i < BloomMips; i++)
                    {
                        _postCmd.GetTemporaryRT(IdBloomDownRT[i], mw, mh, 0, FilterMode.Bilinear, _bloomFormat, RenderTextureReadWrite.Linear);
                        activeMips = i + 1;
                        if (i == 0)
                            _postCmd.Blit(IdSrcCopyRT, IdBloomDownRT[0], _postMat, 1); // Karis Prefilter
                        else
                            _postCmd.Blit(IdBloomDownRT[i - 1], IdBloomDownRT[i], _postMat, 2); // 5-tap Downsample

                        mw = Mathf.Max(8, mw / 2);
                        mh = Mathf.Max(8, mh / 2);
                        if (mw <= 8 || mh <= 8) break;
                    }

                    // Dual-Kawase Additive 9-tap Tent Upsample chain
                    for (int i = activeMips - 1; i > 0; i--)
                    {
                        _postCmd.Blit(IdBloomDownRT[i], IdBloomDownRT[i - 1], _postMat, 3);
                    }

                    _postCmd.SetGlobalTexture(IdBloomTex, IdBloomDownRT[0]);
                    _postCmd.Blit(IdSrcCopyRT, BuiltinRenderTextureType.CameraTarget, _postMat, 4);

                    for (int i = 0; i < activeMips; i++)
                        _postCmd.ReleaseTemporaryRT(IdBloomDownRT[i]);
                }
                else
                {
                    _postCmd.Blit(IdSrcCopyRT, BuiltinRenderTextureType.CameraTarget, _postMat, 4);
                }

                _postCmd.ReleaseTemporaryRT(IdSrcCopyRT);
            }
        }

        private void EnsureGTAORTs(int halfW, int halfH)
        {
            if (_aoRawRT != null && _aoRawRT.width == halfW && _aoRawRT.height == halfH && _aoDenoisedRT != null)
                return;

            ReleaseGTAORTs();

            _aoRawRT = new RenderTexture(halfW, halfH, 0, RenderTextureFormat.RGHalf, RenderTextureReadWrite.Linear);
            _aoRawRT.name = "RaftAAA_XeGTAO_Raw";
            _aoRawRT.enableRandomWrite = true;
            _aoRawRT.filterMode = FilterMode.Point;
            _aoRawRT.wrapMode = TextureWrapMode.Clamp;
            _aoRawRT.useMipMap = false;
            _aoRawRT.hideFlags = HideFlags.DontSave;
            _aoRawRT.Create();

            _aoDenoisedRT = new RenderTexture(halfW, halfH, 0, RenderTextureFormat.RHalf, RenderTextureReadWrite.Linear);
            _aoDenoisedRT.name = "RaftAAA_XeGTAO_Denoised";
            _aoDenoisedRT.enableRandomWrite = true;
            _aoDenoisedRT.filterMode = FilterMode.Bilinear;
            _aoDenoisedRT.wrapMode = TextureWrapMode.Clamp;
            _aoDenoisedRT.useMipMap = false;
            _aoDenoisedRT.hideFlags = HideFlags.DontSave;
            _aoDenoisedRT.Create();

            _idAoRaw = new RenderTargetIdentifier(_aoRawRT);
            _idAoDenoised = new RenderTargetIdentifier(_aoDenoisedRT);
        }

        private void ReleaseGTAORTs()
        {
            if (_aoRawRT != null) { _aoRawRT.Release(); UnityEngine.Object.Destroy(_aoRawRT); _aoRawRT = null; }
            if (_aoDenoisedRT != null) { _aoDenoisedRT.Release(); UnityEngine.Object.Destroy(_aoDenoisedRT); _aoDenoisedRT = null; }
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

                _postShader = bundle.LoadAsset<Shader>("Assets/Shaders/ModernPostProcess.shader");
                if (_postShader == null) _postShader = bundle.LoadAsset<Shader>("ModernPostProcess");
                if (_postShader == null || !_postShader.isSupported)
                {
                    _loadFailed = true;
                    if (RaftAAALightingPlugin.Log != null)
                        RaftAAALightingPlugin.Log.LogWarning("ModernPostProcessManager: ModernPostProcess shader missing or unsupported.");
                    return;
                }

                if (SystemInfo.supportsComputeShaders)
                {
                    _gtaoCS = bundle.LoadAsset<ComputeShader>("Assets/Shaders/XeGTAO.compute");
                    if (_gtaoCS == null) _gtaoCS = bundle.LoadAsset<ComputeShader>("XeGTAO");
                    if (_gtaoCS != null)
                    {
                        _kernelGTAOMain = _gtaoCS.FindKernel("CS_XeGTAO_Main");
                        _kernelGTAODenoise = _gtaoCS.FindKernel("CS_XeGTAO_Denoise");
                    }
                }

                _bloomFormat = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RGB111110Float)
                    ? RenderTextureFormat.RGB111110Float
                    : RenderTextureFormat.ARGBHalf;

                _postMat = new Material(_postShader);
                _postMat.name = "RaftAAA_ModernPostProcessMat";
                _postMat.hideFlags = HideFlags.DontSave;

                _gtaoCmd = new CommandBuffer();
                _gtaoCmd.name = "RaftAAA_XeGTAO";

                _postCmd = new CommandBuffer();
                _postCmd.name = "RaftAAA_ModernUberPost";

                _initialized = true;
                if (RaftAAALightingPlugin.Log != null)
                    RaftAAALightingPlugin.Log.LogInfo(string.Format(
                        "ModernPostProcessManager initialized! (XeGTAO Compute={0}, BloomFmt={1}, AgX Uber-Post=ON)",
                        _gtaoCS != null && _kernelGTAOMain >= 0, _bloomFormat));
            }
            catch (Exception ex)
            {
                _loadFailed = true;
                if (RaftAAALightingPlugin.Log != null)
                    RaftAAALightingPlugin.Log.LogError("ModernPostProcessManager init failed: " + ex);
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
                if (_gtaoCmd != null)
                    cam.AddCommandBuffer(CameraEvent.BeforeImageEffectsOpaque, _gtaoCmd);
                if (_postCmd != null)
                    cam.AddCommandBuffer(CameraEvent.BeforeImageEffects, _postCmd);
                _attachedCam = cam;
                _lastW = 0; // force rebuild
            }
        }

        private void DetachCommandBuffers()
        {
            if (_attachedCam != null)
            {
                if (_gtaoCmd != null)
                {
                    try { _attachedCam.RemoveCommandBuffer(CameraEvent.BeforeImageEffectsOpaque, _gtaoCmd); } catch { }
                }
                if (_postCmd != null)
                {
                    try { _attachedCam.RemoveCommandBuffer(CameraEvent.BeforeImageEffects, _postCmd); } catch { }
                }
            }
            _attachedCam = null;
            if (_gtaoCmd != null) _gtaoCmd.Clear();
            if (_postCmd != null) _postCmd.Clear();
            _lastW = 0;
        }
    }
}
