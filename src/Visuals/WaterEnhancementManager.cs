using System.Collections.Generic;
using System.Reflection;
using UltimateWater;
using UnityEngine;

namespace RaftAAALighting
{
    public sealed class WaterEnhancementManager
    {
        private static readonly PropertyInfo PropUnderwaterBlur =
            typeof(WaterMaterials).GetProperty("UnderwaterBlurSize", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly PropertyInfo PropUnderwaterDistortion =
            typeof(WaterMaterials).GetProperty("UnderwaterDistortionsIntensity", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldDirLightsIntensity =
            typeof(WaterMaterials).GetField("_DirectionalLightsIntensity", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldSmoothness =
            typeof(WaterMaterials).GetField("_Smoothness", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldAmbientSmoothness =
            typeof(WaterMaterials).GetField("_AmbientSmoothness", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo FieldRenderPlanar =
            typeof(PlanarReflection).GetField("_RenderPlanarReflections", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldProfilePlanarIntensity =
            typeof(WaterProfileData).GetField("_PlanarReflectionIntensity", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldProfilePlanarFlatten =
            typeof(WaterProfileData).GetField("_PlanarReflectionFlatten", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldProfileFresnelBias =
            typeof(WaterProfileData).GetField("_FresnelBias", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldProfileSpecularColor =
            typeof(WaterProfileData).GetField("_SpecularColor", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldProfileAbsorptionColor =
            typeof(WaterProfileData).GetField("_AbsorptionColor", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldProfileDiffuseColor =
            typeof(WaterProfileData).GetField("_DiffuseColor", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldProfileDepthColor =
            typeof(WaterProfileData).GetField("_DepthColor", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldProfileReflectionColor =
            typeof(WaterProfileData).GetField("_ReflectionColor", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly int PropSpecularColor = Shader.PropertyToID("_SpecColor");
        private static readonly int PropWaterSpecColor = Shader.PropertyToID("_SpecularColor");

        private sealed class ProfileSnapshot
        {
            public WaterProfileData Profile;
            public float OrigPlanarIntensity;
            public float OrigPlanarFlatten;
            public float OrigFresnelBias;
            public Color OrigSpecularColor;
            public Color OrigAbsorptionColor;
            public Color OrigDiffuseColor;
            public Color OrigDepthColor;
            public Color OrigReflectionColor;
        }

        private readonly ModConfig _cfg;
        private readonly WeatherAtmosphereTracker _weather;
        // Keyed by WaterProfileData reference so we seamlessly capture NEW profiles whenever Raft swaps weather!
        private readonly Dictionary<WaterProfileData, ProfileSnapshot> _profileSnapshots = new Dictionary<WaterProfileData, ProfileSnapshot>(16);

        private Water _water;
        private bool _captured;
        private float _nextScanTime;
        private float _nextProfileCheckTime;
        private float _lastAppliedSunVis = -1f;
        private float _lastAppliedOvercast = -1f;
        private int _lastActiveProfileHash;
        private LayerMask _cachedReflectionMask;
        private bool _reflectionMaskBuilt;
        private bool _dirty = true;
        private bool _wasEnabled = true;

        // Planar reflection throttling & per-layer distance culling (cuts planar reflection CPU+GPU cost by 50%+)
        private RenderTexture _cachedPlanarRT;
        private int _lastPlanarRenderFrame = -999;
        private Quaternion _lastPlanarCamRot = Quaternion.identity;
        private Vector3 _lastPlanarCamPos;
        private bool _planarDidRenderThisCall;
        private float[] _planarLayerCullDistances;
        private float _lastBuiltCullMaxClip = -1f;
        public int AdaptiveIntervalOverride { get; set; }
        public float AdaptiveMaxClipOverride { get; set; }

        // Original snapshots for clean Vanilla restore
        private float _origPlanarRes;
        private float _origPlanarRetinaRes;
        private bool _origReflectSkybox;
        private bool _origRenderShadows;
        private LayerMask _origReflectionMask;
        private bool _origRenderPlanarFlag;
        private bool _hasPlanar;

        private float _origIsoSSS;
        private float _origContrastSSS;
        private bool _hasSSS;

        private float _origUnderwaterBlur;
        private float _origUnderwaterDistortion;
        private float _origDirLightsIntensity;
        private float _origSmoothness;
        private float _origAmbientSmoothness;
        private bool _origPlanarKeyword;
        private bool _hasMats;

        public bool WaterDetected { get { return _water != null; } }
        public bool MirrorReflectionsActive { get; private set; }

        public WaterEnhancementManager(ModConfig cfg, WeatherAtmosphereTracker weather)
        {
            _cfg = cfg;
            _weather = weather;
        }

        public void MarkDirty()
        {
            _dirty = true;
        }

        public void OnSceneLoaded()
        {
            _water = null;
            _captured = false;
            _profileSnapshots.Clear();
            ReleaseCachedPlanarRT();
            MirrorReflectionsActive = false;
            _lastAppliedSunVis = -1f;
            _lastAppliedOvercast = -1f;
            _lastActiveProfileHash = 0;
            _reflectionMaskBuilt = false;
            _nextScanTime = Time.unscaledTime + 1.0f;
            _nextProfileCheckTime = 0f;
            _dirty = true;
        }

        private void ReleaseCachedPlanarRT()
        {
            if (_cachedPlanarRT != null)
            {
                _cachedPlanarRT.Release();
                Object.Destroy(_cachedPlanarRT);
                _cachedPlanarRT = null;
            }
            _lastPlanarRenderFrame = -999;
            _planarDidRenderThisCall = false;
        }

        /// <summary>
        /// Harmony Postfix on UltimateWater.PlanarReflection.SetCameraSettings(source, destination).
        /// CRITICAL: Keep useOcclusionCulling = false on oblique mirrored underwater reflection cameras so Unity's
        /// Umbra PVS never culls out ramps, buildings, or dome walls above the water surface!
        /// </summary>
        public void OnPlanarSetCameraSettings(Camera source, Camera destination)
        {
            if (destination == null || !_cfg.EnableWaterEnhancement.Value) return;

            QualityPreset preset = _cfg.ActivePreset.Value;
            float maxClip = preset == QualityPreset.AAAUltra ? 420f
                : (preset == QualityPreset.HighFPS144 || preset == QualityPreset.Performance ? 200f : 280f);
            if (AdaptiveMaxClipOverride > 50f)
                maxClip = Mathf.Min(maxClip, AdaptiveMaxClipOverride);
            destination.farClipPlane = source != null ? Mathf.Min(source.farClipPlane, maxClip) : maxClip;
            // Forward rendering avoids allocating a full Deferred G-Buffer for the reflection camera!
            destination.renderingPath = RenderingPath.Forward;
            destination.depthTextureMode = DepthTextureMode.None;
            destination.allowMSAA = false;
            destination.useOcclusionCulling = false;

            if (preset != QualityPreset.AAAUltra)
            {
                destination.allowHDR = false;
            }

            // Aggressive per-layer spherical distance culling for small props/items/players in reflections
            EnsurePlanarLayerCullDistances(maxClip);
            destination.layerCullDistances = _planarLayerCullDistances;
            destination.layerCullSpherical = true;
        }

        private void EnsurePlanarLayerCullDistances(float maxClip)
        {
            if (_planarLayerCullDistances != null && Mathf.Abs(_lastBuiltCullMaxClip - maxClip) < 1f)
                return;

            _lastBuiltCullMaxClip = maxClip;
            if (_planarLayerCullDistances == null)
                _planarLayerCullDistances = new float[32];

            for (int i = 0; i < 32; i++)
                _planarLayerCullDistances[i] = maxClip;

            // Trim small items, players, particles, and distant raft/island clutter aggressively in water reflections
            float detailClip = Mathf.Min(maxClip, 45f);
            _planarLayerCullDistances[10] = Mathf.Min(maxClip, 130f); // Block (raft blocks far away don't need reflection)
            _planarLayerCullDistances[11] = detailClip;               // Item
            _planarLayerCullDistances[16] = Mathf.Min(maxClip, 180f); // Obstruction (island detail props)
            _planarLayerCullDistances[19] = detailClip;               // RemotePlayer
            _planarLayerCullDistances[20] = detailClip;               // LocalPlayer
            _planarLayerCullDistances[21] = 1f;                       // Particles
        }

        /// <summary>
        /// Harmony Prefix on UltimateWater.PlanarReflection.RenderReflection(Camera camera, Camera reflectionCamera).
        /// Throttles planar reflection rendering to every N frames (reusing cached RT on skipped frames with zero flicker)
        /// while auto-refreshing immediately on fast camera turns/movement.
        /// </summary>
        public bool OnPlanarRenderReflectionPrefix(Camera sourceCamera, Camera reflectionCamera)
        {
            _planarDidRenderThisCall = false;

            if (!_cfg.EnableWaterEnhancement.Value || !_cfg.EnableWaterMirrorReflections.Value)
                return true;

            int interval = Mathf.Max(_cfg.WaterReflectionUpdateInterval.Value, AdaptiveIntervalOverride);
            if (interval <= 1 || sourceCamera == null || sourceCamera != Camera.main || reflectionCamera == null)
                return true;

            RenderTexture target = reflectionCamera.targetTexture;
            if (target == null)
                return true;

            int frame = Time.frameCount;
            int framesSinceLast = frame - _lastPlanarRenderFrame;
            bool cacheValid = _cachedPlanarRT != null
                && _cachedPlanarRT.width == target.width
                && _cachedPlanarRT.height == target.height
                && _cachedPlanarRT.format == target.format;

            if (cacheValid && framesSinceLast < interval)
            {
                // Always enforce a >= 2 frame floor so rapid 144Hz mouse flicks never collapse into per-frame double-world rendering!
                if (framesSinceLast < 2)
                {
                    Graphics.Blit(_cachedPlanarRT, target);
                    return false;
                }

                Transform camTr = sourceCamera.transform;
                float angleDelta = Quaternion.Angle(_lastPlanarCamRot, camTr.rotation);
                float posDeltaSq = (camTr.position - _lastPlanarCamPos).sqrMagnitude;

                if (angleDelta < 7.5f && posDeltaSq < 2.25f)
                {
                    Graphics.Blit(_cachedPlanarRT, target);
                    return false; // Skip expensive second world render pass!
                }
            }

            _planarDidRenderThisCall = true;
            return true;
        }

        public void OnPlanarRenderReflectionPostfix(Camera sourceCamera, Camera reflectionCamera)
        {
            if (!_planarDidRenderThisCall) return;
            _planarDidRenderThisCall = false;

            if (sourceCamera == null || reflectionCamera == null) return;
            RenderTexture target = reflectionCamera.targetTexture;
            if (target == null) return;

            if (_cachedPlanarRT == null
                || _cachedPlanarRT.width != target.width
                || _cachedPlanarRT.height != target.height
                || _cachedPlanarRT.format != target.format)
            {
                ReleaseCachedPlanarRT();
                _cachedPlanarRT = new RenderTexture(target.width, target.height, 0, target.format, RenderTextureReadWrite.Default);
                _cachedPlanarRT.name = "RaftAAA_CachedPlanarReflection";
                _cachedPlanarRT.filterMode = FilterMode.Bilinear;
                _cachedPlanarRT.wrapMode = TextureWrapMode.Clamp;
                _cachedPlanarRT.useMipMap = false;
                _cachedPlanarRT.hideFlags = HideFlags.DontSave;
                _cachedPlanarRT.Create();
            }

            Graphics.Blit(target, _cachedPlanarRT);
            _lastPlanarRenderFrame = Time.frameCount;
            _lastPlanarCamRot = sourceCamera.transform.rotation;
            _lastPlanarCamPos = sourceCamera.transform.position;
        }

        public void Tick()
        {
            bool enabled = _cfg.EnableWaterEnhancement.Value;

            if (!enabled)
            {
                if (_wasEnabled)
                {
                    Restore();
                    _wasEnabled = false;
                }
                MirrorReflectionsActive = false;
                return;
            }

            if (!_wasEnabled)
            {
                _wasEnabled = true;
                _dirty = true;
            }

            if (_water == null && Time.unscaledTime >= _nextScanTime)
            {
                _nextScanTime = Time.unscaledTime + 2.0f;
                _water = Object.FindObjectOfType<Water>();
                if (_water != null)
                {
                    CaptureOriginals();
                    _dirty = true;
                }
            }

            if (_water == null) return;

            // Detect whenever WeatherManager swaps active WaterProfileData objects (Calm -> Rain -> Fog -> Calm)!
            float now = Time.unscaledTime;
            if (now >= _nextProfileCheckTime)
            {
                _nextProfileCheckTime = now + 0.50f;
                int hash = ComputeActiveProfilesHash();
                if (hash != _lastActiveProfileHash)
                {
                    _lastActiveProfileHash = hash;
                    CaptureActiveProfiles();
                    _dirty = true;
                }

                if (_hasPlanar && _water.PlanarReflection != null && _cfg.EnableWaterMirrorReflections.Value && FieldRenderPlanar != null)
                {
                    if (!(bool)FieldRenderPlanar.GetValue(_water.PlanarReflection))
                    {
                        _dirty = true;
                    }
                }
            }

            float sunVis = _weather != null ? _weather.SunVisibility : 1f;
            float overcast = _weather != null ? _weather.StormOvercastFactor : 0f;

            if (_dirty || Mathf.Abs(sunVis - _lastAppliedSunVis) > 0.04f || Mathf.Abs(overcast - _lastAppliedOvercast) > 0.04f)
            {
                if (_dirty)
                {
                    ApplyBaseWaterSettings();
                    _dirty = false;
                }
                ApplyWeatherAndColorModulation(sunVis, overcast);
            }
        }

        private int ComputeActiveProfilesHash()
        {
            if (_water == null || _water.ProfilesManager == null || _water.ProfilesManager.Profiles == null)
                return 0;
            List<Water.WeightedProfile> list = _water.ProfilesManager.Profiles;
            int h = list.Count;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Profile != null)
                {
                    h = h * 31 + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(list[i].Profile);
                }
            }
            return h;
        }

        private void CaptureActiveProfiles()
        {
            if (_water == null || _water.ProfilesManager == null || _water.ProfilesManager.Profiles == null)
                return;
            List<Water.WeightedProfile> list = _water.ProfilesManager.Profiles;
            for (int i = 0; i < list.Count; i++)
            {
                WaterProfileData p = list[i].Profile;
                if (p == null) continue;
                if (_profileSnapshots.ContainsKey(p)) continue;

                ProfileSnapshot snap = new ProfileSnapshot { Profile = p };
                if (FieldProfilePlanarIntensity != null)
                    snap.OrigPlanarIntensity = (float)FieldProfilePlanarIntensity.GetValue(p);
                if (FieldProfilePlanarFlatten != null)
                    snap.OrigPlanarFlatten = (float)FieldProfilePlanarFlatten.GetValue(p);
                if (FieldProfileFresnelBias != null)
                    snap.OrigFresnelBias = (float)FieldProfileFresnelBias.GetValue(p);
                if (FieldProfileSpecularColor != null)
                    snap.OrigSpecularColor = (Color)FieldProfileSpecularColor.GetValue(p);
                if (FieldProfileAbsorptionColor != null)
                    snap.OrigAbsorptionColor = (Color)FieldProfileAbsorptionColor.GetValue(p);
                if (FieldProfileDiffuseColor != null)
                    snap.OrigDiffuseColor = (Color)FieldProfileDiffuseColor.GetValue(p);
                if (FieldProfileDepthColor != null)
                    snap.OrigDepthColor = (Color)FieldProfileDepthColor.GetValue(p);
                if (FieldProfileReflectionColor != null)
                    snap.OrigReflectionColor = (Color)FieldProfileReflectionColor.GetValue(p);
                _profileSnapshots[p] = snap;
            }
        }

        private void CaptureOriginals()
        {
            if (_water == null) return;

            if (_water.PlanarReflection != null)
            {
                _origPlanarRes = _water.PlanarReflection.Resolution;
                _origPlanarRetinaRes = _water.PlanarReflection.RetinaResolution;
                _origReflectSkybox = _water.PlanarReflection.ReflectSkybox;
                _origRenderShadows = _water.PlanarReflection.RenderShadows;
                _origReflectionMask = _water.PlanarReflection.ReflectionMask;
                if (FieldRenderPlanar != null)
                    _origRenderPlanarFlag = (bool)FieldRenderPlanar.GetValue(_water.PlanarReflection);
                _hasPlanar = true;
            }

            if (_water.SubsurfaceScattering != null)
            {
                _origIsoSSS = _water.SubsurfaceScattering.IsotropicScatteringIntensity;
                _origContrastSSS = _water.SubsurfaceScattering.SubsurfaceScatteringContrast;
                _hasSSS = true;
            }

            if (_water.Materials != null)
            {
                _origUnderwaterBlur = _water.Materials.UnderwaterBlurSize;
                _origUnderwaterDistortion = _water.Materials.UnderwaterDistortionsIntensity;
                if (FieldDirLightsIntensity != null)
                    _origDirLightsIntensity = (float)FieldDirLightsIntensity.GetValue(_water.Materials);
                if (FieldSmoothness != null)
                    _origSmoothness = (float)FieldSmoothness.GetValue(_water.Materials);
                if (FieldAmbientSmoothness != null)
                    _origAmbientSmoothness = (float)FieldAmbientSmoothness.GetValue(_water.Materials);
                if (_water.Materials.SurfaceMaterial != null)
                    _origPlanarKeyword = _water.Materials.SurfaceMaterial.IsKeywordEnabled("_PLANAR_REFLECTIONS");
                _hasMats = true;
            }

            _profileSnapshots.Clear();
            CaptureActiveProfiles();
            _lastActiveProfileHash = ComputeActiveProfilesHash();
            _captured = true;
        }

        private void ApplyBaseWaterSettings()
        {
            if (_water == null || !_captured) return;

            try
            {
                bool mirrorOn = _cfg.EnableWaterMirrorReflections.Value;
                float mirrorIntensity = Mathf.Clamp(_cfg.WaterMirrorIntensity.Value, 0f, 1f);

                if (_hasPlanar && _water.PlanarReflection != null)
                {
                    float res = Mathf.Clamp(_cfg.WaterReflectionResolution.Value, 0.2f, 1.0f);
                    _water.PlanarReflection.Resolution = res;
                    _water.PlanarReflection.RetinaResolution = res;
                    _water.PlanarReflection.RenderShadows = _cfg.WaterReflectionShadows.Value;

                    if (mirrorOn && mirrorIntensity > 0.01f)
                    {
                        _water.PlanarReflection.ReflectionMask = BuildWorldReflectionMask();
                        if (FieldRenderPlanar != null)
                            FieldRenderPlanar.SetValue(_water.PlanarReflection, true);
                        if (_water.Materials != null)
                            _water.Materials.SetKeyword("_PLANAR_REFLECTIONS", true);
                        MirrorReflectionsActive = true;
                    }
                    else
                    {
                        _water.PlanarReflection.ReflectionMask = _origReflectionMask;
                        if (FieldRenderPlanar != null)
                            FieldRenderPlanar.SetValue(_water.PlanarReflection, _origRenderPlanarFlag);
                        if (_water.Materials != null)
                            _water.Materials.SetKeyword("_PLANAR_REFLECTIONS", _origPlanarKeyword);
                        MirrorReflectionsActive = false;
                    }
                }

                if (_hasSSS && _water.SubsurfaceScattering != null)
                {
                    float boost = _cfg.WaterSSSBoost.Value;
                    _water.SubsurfaceScattering.IsotropicScatteringIntensity = Mathf.Clamp(_origIsoSSS * boost, 0f, 3.0f);
                    _water.SubsurfaceScattering.SubsurfaceScatteringContrast = Mathf.Clamp(_origContrastSSS * (0.9f + boost * 0.15f), 0.1f, 3.0f);
                }

                if (_hasMats && _water.Materials != null)
                {
                    if (_cfg.CrisperUnderwater.Value)
                        SetUnderwaterProps(_water.Materials, _origUnderwaterBlur * 0.72f, _origUnderwaterDistortion * 0.85f);
                    else
                        SetUnderwaterProps(_water.Materials, _origUnderwaterBlur, _origUnderwaterDistortion);
                }
            }
            catch (System.Exception ex)
            {
                RaftAAALightingPlugin.Log.LogWarning("WaterEnhancementManager.ApplyBase warning: " + ex.Message);
            }
        }

        private void ApplyWeatherAndColorModulation(float sunVis, float overcast)
        {
            if (_water == null || !_captured || !_hasMats || _water.Materials == null) return;
            _lastAppliedSunVis = sunVis;
            _lastAppliedOvercast = overcast;

            try
            {
                CaptureActiveProfiles();

                // AGGRESSIVE sun-reflection cutoff in Fog / Rain / Storm / Overcast
                float specCurve = Mathf.Clamp01((sunVis - 0.20f) / 0.80f);
                specCurve = specCurve * specCurve * specCurve;

                if (FieldDirLightsIntensity != null && _origDirLightsIntensity > 0.01f)
                {
                    float baseClear = Mathf.Clamp(_origDirLightsIntensity * 0.62f, 0.20f, 1.15f);
                    FieldDirLightsIntensity.SetValue(_water.Materials, baseClear * specCurve);
                }

                bool mirrorOn = _cfg.EnableWaterMirrorReflections.Value;
                float mirrorIntensity = mirrorOn ? Mathf.Clamp(_cfg.WaterMirrorIntensity.Value, 0f, 1f) : 0f;
                float blueStrength = Mathf.Clamp01(_cfg.SunnyOceanBlueness.Value) * sunVis;

                // Update ALL currently active WaterProfileData entries so weather changes (Calm <-> Rain <-> Fog) respond IMMEDIATELY!
                if (_water.ProfilesManager != null && _water.ProfilesManager.Profiles != null)
                {
                    List<Water.WeightedProfile> active = _water.ProfilesManager.Profiles;
                    for (int i = 0; i < active.Count; i++)
                    {
                        WaterProfileData p = active[i].Profile;
                        if (p == null) continue;
                        ProfileSnapshot snap;
                        if (!_profileSnapshots.TryGetValue(p, out snap)) continue;

                        if (FieldProfilePlanarIntensity != null)
                        {
                            // Keep strong building/raft mirror reflections in clear weather, slightly softer in heavy storms
                            float targetMirror = mirrorOn ? mirrorIntensity * Mathf.Lerp(0.55f, 1.0f, sunVis) : snap.OrigPlanarIntensity;
                            FieldProfilePlanarIntensity.SetValue(p, targetMirror);
                        }
                        if (FieldProfilePlanarFlatten != null)
                        {
                            FieldProfilePlanarFlatten.SetValue(p, mirrorOn ? 0.32f : snap.OrigPlanarFlatten);
                        }
                        if (FieldProfileFresnelBias != null)
                        {
                            FieldProfileFresnelBias.SetValue(p, mirrorOn ? Mathf.Max(snap.OrigFresnelBias, 0.06f) : snap.OrigFresnelBias);
                        }
                        if (FieldProfileSpecularColor != null)
                        {
                            Color sc = snap.OrigSpecularColor;
                            float specMul = Mathf.Lerp(0.02f, 0.85f, specCurve);
                            FieldProfileSpecularColor.SetValue(p, new Color(sc.r * specMul, sc.g * specMul, sc.b * specMul, sc.a));
                        }
                        if (FieldProfileAbsorptionColor != null)
                        {
                            // Gentle natural azure blue shift on sunny days; moody dark slate-blue in storms
                            Color a = snap.OrigAbsorptionColor;
                            Color targetAbs = new Color(
                                a.r * (1f + blueStrength * 0.30f + overcast * 0.25f),
                                a.g * (1f + blueStrength * 0.16f + overcast * 0.25f),
                                a.b * (1f - blueStrength * 0.20f + overcast * 0.15f),
                                a.a);
                            FieldProfileAbsorptionColor.SetValue(p, targetAbs);
                        }
                        if (FieldProfileDiffuseColor != null)
                        {
                            Color d = snap.OrigDiffuseColor;
                            float stormDark = 1f - overcast * 0.42f;
                            Color targetDiff = new Color(
                                d.r * (1f - blueStrength * 0.22f) * stormDark,
                                d.g * (1f - blueStrength * 0.06f) * stormDark,
                                Mathf.Clamp01((d.b * (1f + blueStrength * 0.30f) + blueStrength * 0.03f) * stormDark),
                                d.a);
                            FieldProfileDiffuseColor.SetValue(p, targetDiff);
                        }
                        if (FieldProfileDepthColor != null)
                        {
                            Color dp = snap.OrigDepthColor;
                            float stormDark = 1f - overcast * 0.45f;
                            Color targetDepth = new Color(
                                dp.r * (1f - blueStrength * 0.22f) * stormDark,
                                dp.g * (1f - blueStrength * 0.08f) * stormDark,
                                Mathf.Clamp01((dp.b * (1f + blueStrength * 0.35f) + blueStrength * 0.04f) * stormDark),
                                dp.a);
                            FieldProfileDepthColor.SetValue(p, targetDepth);
                        }
                        if (FieldProfileReflectionColor != null)
                        {
                            Color rc = snap.OrigReflectionColor;
                            float stormDark = 1f - overcast * 0.32f;
                            Color targetRefl = new Color(
                                rc.r * (1f - blueStrength * 0.10f) * stormDark,
                                rc.g * (1f - blueStrength * 0.02f) * stormDark,
                                Mathf.Clamp01(rc.b * (1f + blueStrength * 0.12f) * stormDark),
                                rc.a);
                            FieldProfileReflectionColor.SetValue(p, targetRefl);
                        }
                    }
                }

                if (_water.Materials.SurfaceMaterial != null)
                {
                    float matMul = Mathf.Lerp(0.02f, 0.85f, specCurve);
                    Color sc = new Color(matMul, matMul, matMul, 1f);
                    if (_water.Materials.SurfaceMaterial.HasProperty(PropSpecularColor))
                        _water.Materials.SurfaceMaterial.SetColor(PropSpecularColor, sc);
                    if (_water.Materials.SurfaceMaterial.HasProperty(PropWaterSpecColor))
                        _water.Materials.SurfaceMaterial.SetColor(PropWaterSpecColor, sc);
                }

                // Kill Skybox sun reflection in PlanarReflection during fog/rain/overcast
                if (_hasPlanar && _water.PlanarReflection != null)
                {
                    _water.PlanarReflection.ReflectSkybox = (sunVis > 0.45f);
                }

                // Bold smoothness shift: crisp sunny waves vs rain-pattered diffused stormy sea
                if (FieldSmoothness != null && _origSmoothness > 0.01f)
                {
                    float clearSmooth = Mathf.Clamp(_origSmoothness + 0.04f, 0.74f, 0.90f);
                    float overcastSmooth = Mathf.Clamp(_origSmoothness - 0.28f, 0.35f, 0.65f);
                    FieldSmoothness.SetValue(_water.Materials, Mathf.Lerp(overcastSmooth, clearSmooth, sunVis));
                }

                if (FieldAmbientSmoothness != null && _origAmbientSmoothness > 0.01f)
                {
                    float clearAmb = Mathf.Clamp(_origAmbientSmoothness + 0.05f, 0.68f, 0.90f);
                    float overcastAmb = Mathf.Clamp(_origAmbientSmoothness - 0.20f, 0.38f, 0.68f);
                    FieldAmbientSmoothness.SetValue(_water.Materials, Mathf.Lerp(overcastAmb, clearAmb, sunVis));
                }

                _water.Materials.UpdateSurfaceMaterial();
                if (_water.ProfilesManager != null && _water.ProfilesManager.Profiles != null && _water.ProfilesManager.Profiles.Count > 0)
                {
                    _water.ProfilesManager.SetProfiles(_water.ProfilesManager.Profiles);
                }
            }
            catch { }
        }

        private LayerMask BuildWorldReflectionMask()
        {
            if (_reflectionMaskBuilt) return _cachedReflectionMask;

            // Keep TransparentFX (layer 1) and IgnoreRaycast (layer 2) INCLUDED so glass domes, ramps, and island structures
            // reflect completely without missing meshes! Only exclude Water, UI, HandCamera, BuildQuad, and tiny dropped items.
            int exclude = (1 << 4) | (1 << 5) | (1 << 21); // Water, UI, Particles
            exclude |= LayerMasks.MASK_Water | LayerMasks.MASK_DroppedItem | LayerMasks.MASK_BuildQuad;
            int handLayer = LayerMask.NameToLayer("HandCamera");
            if (handLayer >= 0) exclude |= (1 << handLayer);

            _cachedReflectionMask = ~exclude;
            _reflectionMaskBuilt = true;
            return _cachedReflectionMask;
        }

        private void RestoreAllProfileSnapshots()
        {
            if (_water == null || _water.ProfilesManager == null) return;
            foreach (var kv in _profileSnapshots)
            {
                ProfileSnapshot s = kv.Value;
                if (s.Profile == null) continue;
                if (FieldProfilePlanarIntensity != null)
                    FieldProfilePlanarIntensity.SetValue(s.Profile, s.OrigPlanarIntensity);
                if (FieldProfilePlanarFlatten != null)
                    FieldProfilePlanarFlatten.SetValue(s.Profile, s.OrigPlanarFlatten);
                if (FieldProfileFresnelBias != null)
                    FieldProfileFresnelBias.SetValue(s.Profile, s.OrigFresnelBias);
                if (FieldProfileSpecularColor != null)
                    FieldProfileSpecularColor.SetValue(s.Profile, s.OrigSpecularColor);
                if (FieldProfileAbsorptionColor != null)
                    FieldProfileAbsorptionColor.SetValue(s.Profile, s.OrigAbsorptionColor);
                if (FieldProfileDiffuseColor != null)
                    FieldProfileDiffuseColor.SetValue(s.Profile, s.OrigDiffuseColor);
                if (FieldProfileDepthColor != null)
                    FieldProfileDepthColor.SetValue(s.Profile, s.OrigDepthColor);
                if (FieldProfileReflectionColor != null)
                    FieldProfileReflectionColor.SetValue(s.Profile, s.OrigReflectionColor);
            }
            _water.ProfilesManager.ValidateProfiles();
            if (_water.ProfilesManager.Profiles != null && _water.ProfilesManager.Profiles.Count > 0)
            {
                _water.ProfilesManager.SetProfiles(_water.ProfilesManager.Profiles);
            }
        }

        public void Restore()
        {
            ReleaseCachedPlanarRT();
            if (_water == null || !_captured) return;

            try
            {
                if (_hasPlanar && _water.PlanarReflection != null)
                {
                    _water.PlanarReflection.Resolution = _origPlanarRes;
                    _water.PlanarReflection.RetinaResolution = _origPlanarRetinaRes;
                    _water.PlanarReflection.ReflectSkybox = _origReflectSkybox;
                    _water.PlanarReflection.RenderShadows = _origRenderShadows;
                    _water.PlanarReflection.ReflectionMask = _origReflectionMask;
                    if (FieldRenderPlanar != null)
                        FieldRenderPlanar.SetValue(_water.PlanarReflection, _origRenderPlanarFlag);
                }

                RestoreAllProfileSnapshots();

                if (_hasSSS && _water.SubsurfaceScattering != null)
                {
                    _water.SubsurfaceScattering.IsotropicScatteringIntensity = _origIsoSSS;
                    _water.SubsurfaceScattering.SubsurfaceScatteringContrast = _origContrastSSS;
                }

                if (_hasMats && _water.Materials != null)
                {
                    SetUnderwaterProps(_water.Materials, _origUnderwaterBlur, _origUnderwaterDistortion);
                    if (FieldDirLightsIntensity != null)
                        FieldDirLightsIntensity.SetValue(_water.Materials, _origDirLightsIntensity);
                    if (FieldSmoothness != null)
                        FieldSmoothness.SetValue(_water.Materials, _origSmoothness);
                    if (FieldAmbientSmoothness != null)
                        FieldAmbientSmoothness.SetValue(_water.Materials, _origAmbientSmoothness);
                    _water.Materials.SetKeyword("_PLANAR_REFLECTIONS", _origPlanarKeyword);
                    _water.Materials.UpdateSurfaceMaterial();
                }

                MirrorReflectionsActive = false;
            }
            catch { }
        }

        private static void SetUnderwaterProps(WaterMaterials mats, float blur, float distortion)
        {
            if (PropUnderwaterBlur != null && PropUnderwaterBlur.CanWrite)
                PropUnderwaterBlur.SetValue(mats, blur, null);
            if (PropUnderwaterDistortion != null && PropUnderwaterDistortion.CanWrite)
                PropUnderwaterDistortion.SetValue(mats, distortion, null);
        }
    }
}
