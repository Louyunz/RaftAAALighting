using UnityEngine;
using UnityEngine.Rendering;

namespace RaftAAALighting
{
    public sealed class ConfigOverlayUI
    {
        private readonly ModConfig _cfg;
        private readonly ShadowBudgetManager _shadows;
        private readonly PipelineAndVisualsManager _pipeline;
        private readonly VolumetricCloudManager _clouds;
        private readonly MaterialRefinementManager _materials;
        private readonly WaterEnhancementManager _water;
        private readonly WeatherAtmosphereTracker _weather;
        private readonly RainOcclusionManager _rainOcclusion;
        private readonly DeckPuddleAndRippleManager _puddles;
        private readonly VanillaEngineTurboManager _vanillaTurbo;
        private readonly AdaptivePerformanceGovernor _governor;

        private bool _visible;
        private Rect _windowRect = new Rect(24f, 24f, 470f, 700f);
        private Vector2 _scrollPos;
        private CursorLockMode _prevLockMode;
        private bool _prevCursorVisible;

        // Smoothed FPS counter & debounced auto-save state
        private float _smoothedDt = 0.016f;
        private bool _pendingSave;
        private float _saveAtTime;
        private float _savedBannerUntil;

        private GUIStyle _headerStyle;
        private GUIStyle _telemetryStyle;
        private GUIStyle _activeBtnStyle;
        private bool _stylesInit;

        public bool IsVisible { get { return _visible; } }

        public ConfigOverlayUI(
            ModConfig cfg,
            ShadowBudgetManager shadows,
            PipelineAndVisualsManager pipeline,
            VolumetricCloudManager clouds,
            MaterialRefinementManager materials,
            WaterEnhancementManager water,
            WeatherAtmosphereTracker weather,
            RainOcclusionManager rainOcclusion,
            DeckPuddleAndRippleManager puddles,
            VanillaEngineTurboManager vanillaTurbo,
            AdaptivePerformanceGovernor governor)
        {
            _cfg = cfg;
            _shadows = shadows;
            _pipeline = pipeline;
            _clouds = clouds;
            _materials = materials;
            _water = water;
            _weather = weather;
            _rainOcclusion = rainOcclusion;
            _puddles = puddles;
            _vanillaTurbo = vanillaTurbo;
            _governor = governor;
        }

        public void Update()
        {
            float dt = Time.unscaledDeltaTime;
            if (dt > 0.0001f && dt < 0.5f)
            {
                _smoothedDt = Mathf.Lerp(_smoothedDt, dt, 0.08f);
            }

            if (Input.GetKeyDown(_cfg.ToggleUIKey.Value))
            {
                SetVisible(!_visible);
            }

            if (_pendingSave && Time.unscaledTime >= _saveAtTime)
            {
                FlushSave();
            }
        }

        public void FlushSave()
        {
            if (!_pendingSave) return;
            _pendingSave = false;
            _cfg.SaveNow();
            _savedBannerUntil = Time.unscaledTime + 2.0f;
        }

        private void ScheduleSave(bool immediate)
        {
            if (immediate)
            {
                _pendingSave = false;
                _cfg.SaveNow();
                _savedBannerUntil = Time.unscaledTime + 2.0f;
            }
            else
            {
                _pendingSave = true;
                _saveAtTime = Time.unscaledTime + 0.35f;
            }
        }

        private void SetVisible(bool show)
        {
            if (_visible == show) return;
            _visible = show;
            if (_visible)
            {
                _prevLockMode = Cursor.lockState;
                _prevCursorVisible = Cursor.visible;
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
            }
            else
            {
                FlushSave();
                Cursor.lockState = _prevLockMode;
                Cursor.visible = _prevCursorVisible;
            }
        }

        public void OnGUI()
        {
            if (!_visible) return;
            EnsureStyles();

            // Keep cursor usable while panel is open
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;

            Color prevBg = GUI.backgroundColor;
            GUI.backgroundColor = new Color(0.10f, 0.12f, 0.15f, 0.94f);
            string saveHint = _pendingSave
                ? " [保存中...]"
                : (Time.unscaledTime < _savedBannerUntil ? " [已自动保存]" : "");
            _windowRect = GUI.Window(849201, _windowRect, DrawWindow, "Raft AAA Lighting v5.2.0" + saveHint + "  [F10 关闭]");
            GUI.backgroundColor = prevBg;
        }

        private void EnsureStyles()
        {
            if (_stylesInit) return;
            _headerStyle = new GUIStyle(GUI.skin.label)
            {
                fontStyle = FontStyle.Bold,
                fontSize = 13
            };
            _headerStyle.normal.textColor = new Color(0.95f, 0.78f, 0.38f);

            _telemetryStyle = new GUIStyle(GUI.skin.box)
            {
                alignment = TextAnchor.MiddleLeft,
                fontSize = 11
            };
            _telemetryStyle.normal.textColor = new Color(0.75f, 0.95f, 0.85f);

            _activeBtnStyle = new GUIStyle(GUI.skin.button)
            {
                fontStyle = FontStyle.Bold
            };
            _activeBtnStyle.normal.textColor = new Color(0.45f, 1.0f, 0.65f);

            _stylesInit = true;
        }

        private void DrawWindow(int id)
        {
            float fps = _smoothedDt > 0.0001f ? (1f / _smoothedDt) : 0f;
            float ms = _smoothedDt * 1000f;

            // Telemetry bar
            GUILayout.Box(
                string.Format(
                    "FPS: {0:F0} ({1:F1} ms)  |  管线: {2}  |  护航: T{17}({18:F0}%)  |  休眠动画:{19}\n实时阴影: {5}灯({6}Pass)  |  过渡: {7}灯  |  缓存: {8}灯(0Pass, 烘焙:{9})\n合并代理: {10}块({11}区)  |  杂物减负: {12}  |  天气:{3} 云:{4:F0}% 湿:{13:F0}% 夜:{14:F0}%  |  积水:{15} 涟漪:{16}",
                    fps, ms, _pipeline.ActiveRenderingPathName,
                    _weather != null ? _weather.ActiveWeatherName : "?",
                    _clouds != null && _clouds.IsActive ? _clouds.EffectiveCoverage * 100f : (_weather != null ? _weather.CloudCoverage * 100f : 0f),
                    _shadows.RealtimeShadowLights, _shadows.ActiveShadowPasses,
                    _shadows.TransitioningShadowLights,
                    _shadows.CachedShadowLights, _shadows.LastFrameBakedFaces,
                    _shadows.ProxyBakedCount, _shadows.ProxyChunkCount,
                    _shadows.CulledClutterShadowCount,
                    _weather != null ? _weather.Wetness * 100f : 0f,
                    _weather != null ? _weather.NightFactor * 100f : 0f,
                    _puddles != null ? _puddles.ActivePuddleCount : 0,
                    _puddles != null ? _puddles.ActiveRippleCount : 0,
                    _governor != null ? _governor.ActiveTier : 0,
                    _governor != null ? _governor.StressLevel * 100f : 0f,
                    _vanillaTurbo != null ? _vanillaTurbo.HibernatedAnimatorCount : 0),
                _telemetryStyle);

            GUILayout.Space(4f);
            GUILayout.Label("画质预设 / Quality Presets", _headerStyle);
            GUILayout.BeginHorizontal();
            DrawPresetButton("优化原版", QualityPreset.Vanilla);
            DrawPresetButton("2K 144Hz", QualityPreset.HighFPS144);
            DrawPresetButton("性能 Perf", QualityPreset.Performance);
            DrawPresetButton("均衡 AAA", QualityPreset.Balanced);
            DrawPresetButton("极致 Ultra", QualityPreset.AAAUltra);
            GUILayout.EndHorizontal();

            GUILayout.Space(6f);
            _scrollPos = GUILayout.BeginScrollView(_scrollPos, false, true);

            // Section 1: Wall Light-Leak Fix
            GUILayout.Label("1. 光源穿墙修复 / Wall Light-Leak Fix", _headerStyle);
            bool changed = false;
            bool shadowChanged = false;

            shadowChanged |= DrawToggle("启用动态点光源阴影 (修复穿墙)", _cfg.EnableLightLeakFix);
            shadowChanged |= DrawToggle("混合静态阴影贴图缓存 (本地空间0Pass, 极大提帧)", _cfg.EnableCachedShadowMaps);
            if (_cfg.EnableCachedShadowMaps.Value)
            {
                shadowChanged |= DrawFloatSlider("附近实时阴影半径 (m, 0=全缓存)", _cfg.RealtimeShadowRadius, 0f, 35f);
                shadowChanged |= DrawFloatSlider("实时↔缓存平滑过渡距离 (m)", _cfg.RealtimeCacheTransitionWidth, 0f, 10f);
                shadowChanged |= DrawIntSlider("实时阴影光源数上限 (防扎堆掉帧)", _cfg.MaxRealtimeShadowLights, 1, 16);
                shadowChanged |= DrawIntSlider("最大缓存阴影光源数 (防远处穿墙)", _cfg.MaxCachedShadowLights, 16, 128);
                if (GUILayout.Button("手动刷新全部缓存阴影贴图 (Rebake Cache)"))
                {
                    if (_shadows != null) _shadows.InvalidateAllCachedShadows();
                }
            }
            else
            {
                shadowChanged |= DrawIntSlider("最大同时阴影光源数 (原生视锥剔除)", _cfg.MaxShadowPointLights, 0, 32);
            }
            shadowChanged |= DrawToggle("建筑双面阴影投射 (仅结构墙体/地板)", _cfg.ForceTwoSidedStructuralShadows);
            shadowChanged |= DrawToggle("合并木筏结构阴影网格 (大幅降CPU开销)", _cfg.CombineRaftShadowMeshes);
            shadowChanged |= DrawToggle("小型杂物/管道/作物/灯具免投阴影 (提帧)", _cfg.OptimizeSmallPropShadows);
            shadowChanged |= DrawToggle("仅木筏光源启用阴影 (跳过岛屿装饰路灯)", _cfg.RaftLightsOnly);
            shadowChanged |= DrawToggle("柔和点光源阴影 (Soft Shadows)", _cfg.UseSoftPointShadows);
            shadowChanged |= DrawToggle("远距离阴影无闪烁优化 (远光转硬影/降分辨率)", _cfg.EnableFarShadowOptimization);
            shadowChanged |= DrawToggle("防止合并光源嵌入墙体", _cfg.PreventSingularityWallClip);
            shadowChanged |= DrawFloatSlider("阴影最大有效距离 (m, 无淡出漏光)", _cfg.ShadowMaxDistance, 15f, 160f);
            shadowChanged |= DrawFloatSlider("远距离优化起始距离 (m)", _cfg.FarShadowOptDistance, 8f, 50f);
            shadowChanged |= DrawFloatSlider("阴影深度偏移 (Bias)", _cfg.PointShadowBias, 0.003f, 0.06f);
            shadowChanged |= DrawFloatSlider("阴影法线偏移 (Normal Bias)", _cfg.PointShadowNormalBias, 0.0f, 0.35f);
            shadowChanged |= DrawFloatSlider("阴影近裁剪面 (防灯笼自遮挡)", _cfg.PointShadowNearPlane, 0.06f, 0.30f);

            GUILayout.BeginHorizontal();
            GUILayout.Label("点光源阴影分辨率:", GUILayout.Width(135f));
            if (DrawEnumButton("Low", _cfg.PointShadowResolutionNear.Value == LightShadowResolution.Low))
            { _cfg.PointShadowResolutionNear.Value = LightShadowResolution.Low; shadowChanged = true; }
            if (DrawEnumButton("Med", _cfg.PointShadowResolutionNear.Value == LightShadowResolution.Medium))
            { _cfg.PointShadowResolutionNear.Value = LightShadowResolution.Medium; shadowChanged = true; }
            if (DrawEnumButton("High", _cfg.PointShadowResolutionNear.Value == LightShadowResolution.High))
            { _cfg.PointShadowResolutionNear.Value = LightShadowResolution.High; shadowChanged = true; }
            GUILayout.EndHorizontal();

            changed |= shadowChanged;

            GUILayout.Space(8f);
            GUILayout.Label("2. 渲染管线与太阳光影 / Render Pipeline", _headerStyle);

            GUILayout.BeginHorizontal();
            GUILayout.Label("渲染路径:", GUILayout.Width(85f));
            if (DrawEnumButton("默认 Native", _cfg.RenderingPipelineMode.Value == PipelineMode.KeepDefault))
            { _cfg.RenderingPipelineMode.Value = PipelineMode.KeepDefault; changed = true; }
            if (DrawEnumButton("Deferred 延迟 (推荐)", _cfg.RenderingPipelineMode.Value == PipelineMode.DeferredShading))
            { _cfg.RenderingPipelineMode.Value = PipelineMode.DeferredShading; changed = true; }
            GUILayout.EndHorizontal();

            changed |= DrawToggle("启用 HDR 高动态范围渲染", _cfg.EnableHDR);
            changed |= DrawToggle("稳定级联太阳阴影 (消除边缘抖动)", _cfg.StableShadowCascades);
            changed |= DrawToggle("体积光 1/4 分辨率优化 (省GPU)", _cfg.OptimizeVolumetricResolution);

            GUILayout.Space(8f);
            GUILayout.Label("3. BSL 光影调色与后期 / BSL Visuals", _headerStyle);

            changed |= DrawToggle("启用 3A/BSL 后期画质增强", _cfg.EnableAAAVisuals);

            GUILayout.BeginHorizontal();
            GUILayout.Label("调色风格:", GUILayout.Width(80f));
            if (DrawEnumButton("原版色调", _cfg.ColorGradingStyle.Value == ColorStyle.VanillaColor))
            { _cfg.ColorGradingStyle.Value = ColorStyle.VanillaColor; changed = true; }
            if (DrawEnumButton("BSL鲜明(推荐)", _cfg.ColorGradingStyle.Value == ColorStyle.BSLVibrant))
            { _cfg.ColorGradingStyle.Value = ColorStyle.BSLVibrant; changed = true; }
            if (DrawEnumButton("电影ACES", _cfg.ColorGradingStyle.Value == ColorStyle.ACESFilmic))
            { _cfg.ColorGradingStyle.Value = ColorStyle.ACESFilmic; changed = true; }
            GUILayout.EndHorizontal();

            changed |= DrawFloatSlider("曝光偏移 (Exposure Bias)", _cfg.ExposureBias, -0.5f, 0.5f);
            changed |= DrawFloatSlider("对比度 (Contrast)", _cfg.Contrast, 0.80f, 1.35f);
            changed |= DrawFloatSlider("饱和度 (Saturation)", _cfg.Saturation, 0.80f, 1.45f);
            changed |= DrawFloatSlider("阳光暖色温 (Warmth)", _cfg.WarmthTemperature, -0.15f, 0.20f);
            changed |= DrawFloatSlider("夜间月光压暗 (Night Darkness)", _cfg.NightDarknessOffset, -1.4f, 0.1f);
            changed |= DrawFloatSlider("雨雾阴天压暗 (Rain/Fog Dim)", _cfg.RainWeatherDimming, 0.0f, 1.2f);

            changed |= DrawToggle("物理 HDR 辉光 (Filmic Bloom)", _cfg.EnableFilmicBloom);
            changed |= DrawFloatSlider("辉光强度 (Bloom)", _cfg.BloomIntensity, 0.0f, 0.9f);

            changed |= DrawToggle("接触环境光遮蔽 (Contact SSAO)", _cfg.EnableContactAO);
            changed |= DrawFloatSlider("AO 强度", _cfg.AOIntensity, 0.0f, 1.3f);
            changed |= DrawToggle("AO 半分辨率加速 (推荐)", _cfg.AODownsampling);

            GUILayout.BeginHorizontal();
            GUILayout.Label("抗锯齿 AA:", GUILayout.Width(85f));
            if (DrawEnumButton("默认", _cfg.AntiAliasing.Value == AAMode.KeepDefault))
            { _cfg.AntiAliasing.Value = AAMode.KeepDefault; changed = true; }
            if (DrawEnumButton("FXAA", _cfg.AntiAliasing.Value == AAMode.FXAA))
            { _cfg.AntiAliasing.Value = AAMode.FXAA; changed = true; }
            if (DrawEnumButton("TAA", _cfg.AntiAliasing.Value == AAMode.TAA))
            { _cfg.AntiAliasing.Value = AAMode.TAA; changed = true; }
            GUILayout.EndHorizontal();

            changed |= DrawToggle("室内动态环境光衰减 (室内更有层次感)", _cfg.EnableIndoorAmbientDarkening);
            changed |= DrawFloatSlider("室内最低环境光比例", _cfg.IndoorAmbientMinFactor, 0.20f, 0.95f);
            changed |= DrawToggle("去色带抖动 (Dithering)", _cfg.EnableDithering);
            changed |= DrawToggle("轻微电影暗角 (Vignette)", _cfg.EnableSubtleVignette);

            GUILayout.Space(8f);
            GUILayout.Label("4. 表面反射系统 / Surface Reflections", _headerStyle);
            changed |= DrawToggle("屏幕空间实时反射 (SSR)", _cfg.EnableSSRInDeferred);
            changed |= DrawToggle("高精 SSR 光线步进 (Ultra)", _cfg.SSRHighQuality);
            changed |= DrawFloatSlider("SSR 反射强度", _cfg.SSRIntensity, 0.1f, 1.5f);
            changed |= DrawFloatSlider("SSR 最大反射距离 (m)", _cfg.SSRMaxDistance, 15f, 80f);
            changed |= DrawFloatSlider("环境反射探针增强", _cfg.EnvironmentReflectionBoost, 0.5f, 1.8f);

            GUILayout.Space(8f);
            GUILayout.Label("5. PBR 物体表面材质精细化 / PBR Materials", _headerStyle);
            bool matChanged = false;
            matChanged |= DrawToggle("启用 PBR 材质精细化", _cfg.EnableMaterialRefinement);
            matChanged |= DrawToggle("强制 16x 各向异性过滤 (斜看木板不模糊)", _cfg.ForceAnisotropic16x);
            matChanged |= DrawFloatSlider("法线凹凸立体感 (Bump)", _cfg.MaterialBumpBoost, 0.8f, 2.0f);
            matChanged |= DrawFloatSlider("表面微光泽对比 (SSR/金属感)", _cfg.MaterialGlossinessBoost, 0.0f, 1.5f);
            matChanged |= DrawFloatSlider("微细节法线纹理强度 (木纹/石粒)", _cfg.MicroDetailNormalStrength, 0.0f, 0.8f);
            matChanged |= DrawToggle("雨天甲板湿漉漉反光 (Wet Deck)", _cfg.EnableRainWetSurfaces);
            matChanged |= DrawFloatSlider("雨天潮湿反光强度", _cfg.RainWetnessIntensity, 0.0f, 1.2f);

            GUILayout.Space(8f);
            GUILayout.Label("6. UltimateWater 海面镜面反射与优化 / BSL Water", _headerStyle);
            bool waterChanged = false;
            waterChanged |= DrawToggle("启用水体画质与性能优化", _cfg.EnableWaterEnhancement);
            waterChanged |= DrawToggle("开启海面实时镜面反射 (倒映建筑/木筏/人物)", _cfg.EnableWaterMirrorReflections);
            waterChanged |= DrawFloatSlider("海面镜面倒影强度", _cfg.WaterMirrorIntensity, 0.0f, 1.0f);
            waterChanged |= DrawFloatSlider("海面平面反射分辨率", _cfg.WaterReflectionResolution, 0.25f, 0.90f);
            waterChanged |= DrawToggle("海面反射内渲染阴影 (关闭大幅提帧)", _cfg.WaterReflectionShadows);
            waterChanged |= DrawFloatSlider("海浪波峰透光感 (SSS)", _cfg.WaterSSSBoost, 0.5f, 2.2f);
            waterChanged |= DrawFloatSlider("晴天海面蓝度 (Azure Blue)", _cfg.SunnyOceanBlueness, 0.0f, 1.0f);
            waterChanged |= DrawToggle("水下清晰化 (减少过度模糊)", _cfg.CrisperUnderwater);

            GUILayout.Space(8f);
            GUILayout.Label("7. 雨雪遮挡、积水与水花涟漪 / Rain, Puddles & Ripples", _headerStyle);
            bool puddleChanged = false;
            changed |= DrawToggle("启用甲板/屋顶遮雨修复 (防止雨雪穿甲板)", _cfg.EnableRainRoofFix);
            changed |= DrawFloatSlider("屋顶防穿模缓冲高度 (m)", _cfg.RainOcclusionMargin, 0.20f, 1.20f);
            puddleChanged |= DrawToggle("湿甲板反射积水与雨滴涟漪 (Puddles & Ripples)", _cfg.EnableDeckPuddlesAndRipples);
            puddleChanged |= DrawFloatSlider("甲板积水覆盖率 (Coverage)", _cfg.DeckPuddleCoverage, 0.15f, 1.0f);
            puddleChanged |= DrawFloatSlider("积水与涟漪强度 (Intensity)", _cfg.DeckPuddleIntensity, 0.20f, 1.40f);

            GUILayout.Space(8f);
            GUILayout.Label("8. 3D 体积云与太阳清晰度 / Volumetric Clouds & Sun", _headerStyle);
            changed |= DrawToggle("修复太阳雾蒙蒙 (消除过度Mie雾霾与眩光)", _cfg.FixHazySun);
            changed |= DrawFloatSlider("晴天太阳与天空通透度 (Sun Clarity)", _cfg.SunClarity, 0.0f, 1.0f);
            changed |= DrawFloatSlider("HDR 太阳圆盘亮度 (Sun Brightness)", _cfg.SunBrightness, 0.5f, 3.5f);
            changed |= DrawToggle("启用 3D 体积云 (自动同步游戏内部天气/雷暴/风速)", _cfg.EnableVolumetricClouds);
            if (_cfg.EnableVolumetricClouds.Value)
            {
                if (_clouds != null)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("体积云预设:", GUILayout.Width(76f));
                    if (DrawEnumButton("自动", _clouds.DebugPreset == CloudDebugPreset.Auto)) _clouds.DebugPreset = CloudDebugPreset.Auto;
                    if (DrawEnumButton("棉花糖", _clouds.DebugPreset == CloudDebugPreset.SunnyCotton)) _clouds.DebugPreset = CloudDebugPreset.SunnyCotton;
                    if (DrawEnumButton("耶稣光", _clouds.DebugPreset == CloudDebugPreset.TyndallRays)) _clouds.DebugPreset = CloudDebugPreset.TyndallRays;
                    if (DrawEnumButton("翻滚乌云", _clouds.DebugPreset == CloudDebugPreset.RollingStorm)) _clouds.DebugPreset = CloudDebugPreset.RollingStorm;
                    if (DrawEnumButton("火烧云", _clouds.DebugPreset == CloudDebugPreset.GoldenSunset)) _clouds.DebugPreset = CloudDebugPreset.GoldenSunset;
                    GUILayout.EndHorizontal();
                }
                changed |= DrawToggle("4x4 棋盘时域重投影 (关闭可得原生最锐画质)", _cfg.EnableCloudTemporalReprojection);
                changed |= DrawFloatSlider("体积云渲染分辨率 (推荐 0.50 半分辨率)", _cfg.CloudResolutionScale, 0.25f, 1.0f);
                changed |= DrawIntSlider("光线步进精度 (Steps)", _cfg.CloudRaymarchSteps, 16, 56);
                changed |= DrawFloatSlider("云量手动微调 (0=完全按天气同步)", _cfg.CloudCoverageOffset, -0.35f, 0.35f);
                changed |= DrawFloatSlider("云层厚度密度 (Density)", _cfg.CloudDensityScale, 0.40f, 1.80f);
                changed |= DrawFloatSlider("云层风速倍率 (Wind Speed)", _cfg.CloudWindSpeed, 0.0f, 3.0f);
                changed |= DrawToggle("云层向海面与岛屿投射实时阴影 (Cloud Shadows)", _cfg.EnableCloudShadows);
                if (_cfg.EnableCloudShadows.Value)
                {
                    changed |= DrawToggle("384x384 2D 快速云影贴图 (2K提帧~0.5ms)", _cfg.UseFast2DCloudShadowMap);
                    changed |= DrawFloatSlider("海面云影强度 (Shadow Strength)", _cfg.CloudShadowStrength, 0.0f, 1.0f);
                }
                changed |= DrawToggle("云隙阳光丁达尔效应 / 耶稣光 (Tyndall God-Rays)", _cfg.EnableCloudGodRays);
                if (_cfg.EnableCloudGodRays.Value)
                {
                    changed |= DrawFloatSlider("丁达尔光柱强度 (God-Ray Intensity)", _cfg.CloudGodRayIntensity, 0.0f, 2.0f);
                }
            }

            GUILayout.Space(8f);
            GUILayout.Label("9. 2K 144Hz 极限优化与原版引擎加速 / 144Hz & Vanilla Turbo", _headerStyle);
            bool turboChanged = false;
            changed |= DrawToggle("3D Froxel 体积雾高性能网格 (128x72x48, 省52%显存带宽)", _cfg.FroxelHighPerformanceGrid);
            changed |= DrawToggle("启用 144Hz 自适应帧率护航 (动态稳帧, 零闪烁)", _cfg.EnableAdaptive144HzGovernor);
            if (_cfg.EnableAdaptive144HzGovernor.Value)
            {
                changed |= DrawIntSlider("护航目标帧率 (Target FPS)", _cfg.AdaptiveTargetFPS, 60, 240);
            }
            shadowChanged |= DrawFloatSlider("缓存阴影4-Tap柔影距离 (m, 超出转1-Tap)", _cfg.CachedShadowSoftPcfMaxDistance, 0f, 30f);
            waterChanged |= DrawIntSlider("海面平面反射刷新间隔 (帧, 推荐2~3)", _cfg.WaterReflectionUpdateInterval, 1, 4);

            GUILayout.BeginHorizontal();
            GUILayout.Label("太阳级联阴影:", GUILayout.Width(95f));
            if (DrawEnumButton("自动", _cfg.SunShadowCascadesMode.Value == 0))
            { _cfg.SunShadowCascadesMode.Value = 0; changed = true; }
            if (DrawEnumButton("2级(高刷)", _cfg.SunShadowCascadesMode.Value == 2))
            { _cfg.SunShadowCascadesMode.Value = 2; changed = true; }
            if (DrawEnumButton("4级(极致)", _cfg.SunShadowCascadesMode.Value == 4))
            { _cfg.SunShadowCascadesMode.Value = 4; changed = true; }
            GUILayout.EndHorizontal();

            turboChanged |= DrawToggle("启用原版 Raft 引擎底层加速 (优化原版预设也生效!)", _cfg.EnableVanillaEngineTurbo);
            if (_cfg.EnableVanillaEngineTurbo.Value)
            {
                turboChanged |= DrawToggle("原版海浪 FP16 半精度 + 远海曲面细分减负", _cfg.VanillaWaterTurbo);
                turboChanged |= DrawToggle("主相机碎物件分层球形裁剪 (大岛降DrawCall)", _cfg.VanillaCameraLayerCulling);
                turboChanged |= DrawToggle("太阳阴影距离海/岛自适应 (海上更锐且更省)", _cfg.VanillaAdaptiveSunShadows);
                turboChanged |= DrawToggle("静止门/箱子动画器休眠 + 屏幕外骨骼剔除", _cfg.VanillaAnimatorHibernation);
                turboChanged |= DrawToggle("环境反射探针分片更新 (消除周期掉帧毛刺)", _cfg.VanillaReflectionProbeSlicing);
                turboChanged |= DrawToggle("共享材质 GPU Instancing 合批加速", _cfg.VanillaEnableGPUInstancing);
                turboChanged |= DrawToggle("远距火把/灯笼闪烁 CPU 节流 (>20m)", _cfg.VanillaThrottleFarLightFlicker);
            }

            GUILayout.EndScrollView();

            if (shadowChanged && _shadows != null) _shadows.MarkDirty();
            if (changed) _pipeline.MarkDirty();
            if (matChanged || turboChanged) _materials.MarkDirty();
            if (waterChanged) _water.MarkDirty();
            if (puddleChanged && _puddles != null) _puddles.MarkDirty();
            if (turboChanged && _vanillaTurbo != null) _vanillaTurbo.MarkDirty();
            if (changed || matChanged || waterChanged || puddleChanged || turboChanged)
            {
                ScheduleSave(false);
            }

            GUI.DragWindow(new Rect(0f, 0f, 10000f, 24f));
        }

        private void DrawPresetButton(string label, QualityPreset preset)
        {
            bool active = _cfg.ActivePreset.Value == preset;
            if (GUILayout.Button(label, active ? _activeBtnStyle : GUI.skin.button))
            {
                _cfg.ApplyPreset(preset);
                if (_shadows != null) _shadows.MarkDirty();
                _pipeline.MarkDirty();
                _materials.MarkDirty();
                _water.MarkDirty();
                if (_puddles != null) _puddles.MarkDirty();
                if (_vanillaTurbo != null) _vanillaTurbo.MarkDirty();
                if (_governor != null) _governor.Reset();
                ScheduleSave(true);
            }
        }

        private bool DrawEnumButton(string label, bool active)
        {
            return GUILayout.Button(label, active ? _activeBtnStyle : GUI.skin.button);
        }

        private static bool DrawToggle(string label, BepInEx.Configuration.ConfigEntry<bool> entry)
        {
            bool prev = entry.Value;
            bool next = GUILayout.Toggle(prev, " " + label);
            if (next != prev)
            {
                entry.Value = next;
                return true;
            }
            return false;
        }

        private static bool DrawIntSlider(string label, BepInEx.Configuration.ConfigEntry<int> entry, int min, int max)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(string.Format("{0}: {1}", label, entry.Value), GUILayout.Width(240f));
            int next = Mathf.RoundToInt(GUILayout.HorizontalSlider(entry.Value, min, max));
            GUILayout.EndHorizontal();
            if (next != entry.Value)
            {
                entry.Value = next;
                return true;
            }
            return false;
        }

        private static bool DrawFloatSlider(string label, BepInEx.Configuration.ConfigEntry<float> entry, float min, float max)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(string.Format("{0}: {1:F2}", label, entry.Value), GUILayout.Width(240f));
            float next = GUILayout.HorizontalSlider(entry.Value, min, max);
            GUILayout.EndHorizontal();
            if (Mathf.Abs(next - entry.Value) > 0.001f)
            {
                entry.Value = next;
                return true;
            }
            return false;
        }
    }
}
