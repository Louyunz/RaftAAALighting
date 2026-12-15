using UnityEngine;
using UnityEngine.Rendering;

namespace RaftAAALighting
{
    public sealed partial class ShadowBudgetManager
    {
        private void OnCameraPreCull(Camera cam)
        {
            if (cam == null || cam != _activeMainCam || _blendingLights.Count == 0) return;

            RestoreTempScaledLights();

            bool isLinear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            bool useGammaEncodedIntensity = isLinear && !GraphicsSettings.lightsUseLinearIntensity;

            for (int i = 0; i < _blendingLights.Count; i++)
            {
                TrackedLight entry = _blendingLights[i];
                if (entry == null || entry.Light == null) continue;
                Light l = entry.Light;
                if (!l.enabled) continue;

                float rtWeight = Mathf.Clamp01(1f - entry.CacheBlendWeight);
                float origIntensity = l.intensity;
                _tempScaledLights.Add(new ScaledLightBackup
                {
                    Light = l,
                    OriginalIntensity = origIntensity
                });

                // Energy-conserving complementary intensity for the native real-time deferred pass:
                // Native(1 - alpha) + Cached(alpha) == 100% constant brightness in both Linear & Gamma spaces!
                l.intensity = useGammaEncodedIntensity
                    ? (origIntensity * Mathf.LinearToGammaSpace(rtWeight))
                    : (origIntensity * rtWeight);
            }
        }

        private void OnCameraPostRender(Camera cam)
        {
            if (_tempScaledLights.Count > 0 && (cam == null || cam == _activeMainCam))
            {
                RestoreTempScaledLights();
            }
        }

        private void RestoreTempScaledLights()
        {
            for (int i = 0; i < _tempScaledLights.Count; i++)
            {
                ScaledLightBackup b = _tempScaledLights[i];
                if (b.Light != null)
                {
                    b.Light.intensity = b.OriginalIntensity;
                }
            }
            _tempScaledLights.Clear();
        }

        /// <summary>
        /// Runs every frame at full FPS: computes smooth spatial + temporal Real-Time <-> Cached crossfade weights,
        /// triggers pre-warming & atomic fresh bakes after animations, and populates _blendingLights for OnCameraPreCull.
        /// </summary>
        private void UpdateSmoothTransitions(Camera cam, Vector3 camPos, float now, float dt)
        {
            _blendingLights.Clear();

            bool canUseCache = _cfg.EnableCachedShadowMaps.Value &&
                               _cachedShadows != null &&
                               _cachedShadows.IsAvailable &&
                               cam.actualRenderingPath == RenderingPath.DeferredShading;

            if (_cachedShadows != null && canUseCache)
            {
                _cachedShadows.BeginFrameSelection();
            }

            float rtRadius = canUseCache ? Mathf.Clamp(_cfg.RealtimeShadowRadius.Value * Mathf.Clamp01(AdaptiveRealtimeRadiusScale), 0f, 35f) : 9999f;
            float transWidth = canUseCache ? Mathf.Clamp(_cfg.RealtimeCacheTransitionWidth.Value, 0f, 10f) : 0f;
            float rtOuterRadius = rtRadius + transWidth;
            float prewarmStartDist = Mathf.Max(0f, rtRadius - 2.0f);

            bool useSoft = _cfg.UseSoftPointShadows.Value;
            LightShadowResolution nearRes = _cfg.PointShadowResolutionNear.Value;
            bool farOpt = _cfg.EnableFarShadowOptimization.Value;
            float farOptDist = Mathf.Clamp(_cfg.FarShadowOptDistance.Value, 8f, 50f);
            float bias = _cfg.PointShadowBias.Value;
            float normalBias = _cfg.PointShadowNormalBias.Value;
            float nearPlane = _cfg.PointShadowNearPlane.Value;
            int excludeMask = GetExcludeLightLayersMask();

            int activeShadows = 0;
            int realtimeCount = 0;
            int transitionCount = 0;
            int cachedCount = 0;
            int activePasses = 0;

            foreach (var kv in _lights)
            {
                TrackedLight entry = kv.Value;
                if (entry == null || !entry.SelectedForShadow) continue;

                Light l = entry.Light;
                if (l == null) continue;

                if (!entry.IsCachedHandedOff)
                {
                    entry.GameWantsEnabled = l.enabled;
                }
                if (!entry.GameWantsEnabled || !l.gameObject.activeInHierarchy || l.intensity <= 0.01f || l.range <= 0.1f)
                {
                    DisableShadowImmediate(entry);
                    continue;
                }

                float dist = Vector3.Distance(l.transform.position, camPos);
                float surfaceDist = Mathf.Max(0f, dist - l.range);
                entry.LastSurfaceDist = surfaceDist;

                if (!canUseCache || !entry.EligibleForCache)
                {
                    // Pure real-time light (cache disabled, spotlight, or non-raft light)
                    entry.CacheBlendWeight = 0f;
                    entry.IsRealtimeTier = true;
                    if (entry.IsCachedHandedOff)
                    {
                        if (_cachedShadows != null) _cachedShadows.ReleaseLight(l);
                        l.enabled = entry.GameWantsEnabled;
                        entry.IsCachedHandedOff = false;
                        entry.HasAppliedState = false;
                    }
                    ApplyNativeShadowSettings(entry, l, surfaceDist, entry.TargetShadowStrength,
                        useSoft, nearRes, farOpt, farOptDist, bias, normalBias, nearPlane, excludeMask);
                    realtimeCount++;
                    activeShadows++;
                    activePasses += (l.type == LightType.Point ? 6 : 1);
                    continue;
                }

                // Handle door/chest/sail animation real-time promotion expiry immediately on exact frame
                bool tempRealtime = entry.TempRealtimeUntilTime > now;
                if (entry.TempRealtimeUntilTime > 0f && !tempRealtime)
                {
                    entry.TempRealtimeUntilTime = 0f;
                    _cachedShadows.MarkLightNeedsFreshBake(l);
                    entry.CacheBlendWeight = 0f; // Keep 100% native real-time during the 1-frame atomic 6-face bake!
                }

                // Compute desired cache blend weight (0 = 100% Real-Time, 1 = 100% Cached)
                float targetAlpha;
                if (tempRealtime)
                {
                    targetAlpha = 0f;
                }
                else if (entry.WantsCacheCapOverflow || rtRadius <= 0.05f)
                {
                    targetAlpha = 1f;
                }
                else if (dist <= rtRadius)
                {
                    targetAlpha = 0f;
                }
                else if (transWidth > 0.05f && dist < rtOuterRadius)
                {
                    float u = Mathf.Clamp01((dist - rtRadius) / transWidth);
                    targetAlpha = u * u * (3f - 2f * u); // SmoothStep crossfade across transition ring
                }
                else
                {
                    targetAlpha = 1f;
                }

                // Pre-warm cubemap slightly before entering the transition ring so crossfade starts immediately with zero stall,
                // and keep the existing baked cubemap active during the fast 0.10s dissolve into animation real-time!
                bool needsCacheSlot = entry.CacheBlendWeight > 0.001f ||
                    (!tempRealtime && (targetAlpha > 0.001f || (rtRadius > 0.05f && dist >= prewarmStartDist)));

                bool cacheReady = false;
                if (needsCacheSlot)
                {
                    cacheReady = _cachedShadows.AssignLightAndCheckReady(l, entry.TargetShadowStrength);
                }

                if (!cacheReady && !tempRealtime && targetAlpha > 0.001f)
                {
                    // Cubemap is baking its 6 faces on this frame -> hold native real-time at 100% (zero blink!)
                    entry.CacheBlendWeight = 0f;
                }
                else if (tempRealtime && entry.CacheBlendWeight > 0.001f)
                {
                    // Fast smooth dissolve from cached -> real-time as door/chest begins opening (~0.10s)
                    entry.CacheBlendWeight = Mathf.MoveTowards(entry.CacheBlendWeight, 0f, dt / 0.10f);
                }
                else if (cacheReady || targetAlpha <= 0.001f)
                {
                    // Smooth temporal slew tracks spatial SmoothStep cleanly and eliminates any snap when
                    // animation promotion finishes, safety cap overflows, or player teleports/changes sliders!
                    if (transWidth <= 0.05f && !tempRealtime && !entry.WantsCacheCapOverflow)
                    {
                        // User explicitly set transition width to 0m -> fast 0.12s anti-pop micro-fade
                        entry.CacheBlendWeight = Mathf.MoveTowards(entry.CacheBlendWeight, targetAlpha, dt / 0.12f);
                    }
                    else if (!entry.IsRealtimeTier && entry.CacheBlendWeight <= 0.001f && targetAlpha >= 0.999f && dist > rtOuterRadius + 3.0f)
                    {
                        // Distant light born far outside real-time radius on initial load -> direct 0-Pass handoff!
                        entry.CacheBlendWeight = 1f;
                    }
                    else
                    {
                        float rate = (targetAlpha < entry.CacheBlendWeight) ? (dt / 0.25f) : (dt / 0.35f);
                        entry.CacheBlendWeight = Mathf.MoveTowards(entry.CacheBlendWeight, targetAlpha, rate);
                    }
                }

                float alpha = entry.CacheBlendWeight;
                if (alpha >= 0.999f && cacheReady)
                {
                    // 100% Cached (0 real-time shadow passes!)
                    entry.CacheBlendWeight = 1f;
                    entry.IsRealtimeTier = false;
                    if (l.shadows != LightShadows.None)
                    {
                        l.shadows = LightShadows.None;
                        entry.AppliedShadows = LightShadows.None;
                    }
                    if (l.enabled)
                    {
                        l.enabled = false;
                    }
                    entry.IsCachedHandedOff = true;
                    _cachedShadows.SetBlendState(l, 1f, true);
                    cachedCount++;
                    activeShadows++;
                }
                else if (alpha <= 0.001f || !cacheReady)
                {
                    // 100% Real-Time (native Unity shadows, 0 cached draw!)
                    entry.CacheBlendWeight = 0f;
                    entry.IsRealtimeTier = true;
                    if (entry.IsCachedHandedOff)
                    {
                        l.enabled = entry.GameWantsEnabled;
                        entry.IsCachedHandedOff = false;
                        entry.HasAppliedState = false;
                    }
                    _cachedShadows.SetBlendState(l, 0f, false);
                    ApplyNativeShadowSettings(entry, l, surfaceDist, entry.TargetShadowStrength,
                        useSoft, nearRes, farOpt, farOptDist, bias, normalBias, nearPlane, excludeMask);
                    realtimeCount++;
                    activeShadows++;
                    activePasses += (l.type == LightType.Point ? 6 : 1);
                }
                else
                {
                    // Smooth Linear Crossfade: Native Real-Time at (1 - alpha) + Cached Cubemap at (alpha)
                    entry.IsRealtimeTier = true;
                    if (entry.IsCachedHandedOff)
                    {
                        l.enabled = entry.GameWantsEnabled;
                        entry.IsCachedHandedOff = false;
                        entry.HasAppliedState = false;
                    }
                    ApplyNativeShadowSettings(entry, l, surfaceDist, entry.TargetShadowStrength,
                        useSoft, nearRes, farOpt, farOptDist, bias, normalBias, nearPlane, excludeMask);
                    _cachedShadows.SetBlendState(l, alpha, false);
                    _blendingLights.Add(entry);
                    transitionCount++;
                    activeShadows++;
                    activePasses += (l.type == LightType.Point ? 6 : 1);
                }
            }

            ShadowCastingLights = activeShadows;
            RealtimeShadowLights = realtimeCount;
            TransitioningShadowLights = transitionCount;
            CachedShadowLights = cachedCount;
            ActiveShadowPasses = activePasses;
        }

        private void ApplyNativeShadowSettings(
            TrackedLight entry, Light l, float surfaceDist, float targetStrength,
            bool useSoft, LightShadowResolution nearRes, bool farOpt, float farOptDist,
            float bias, float normalBias, float nearPlane, int excludeMask)
        {
            LightShadows targetShadowType;
            if (!useSoft)
            {
                entry.FarHardTierActive = false;
                targetShadowType = LightShadows.Hard;
            }
            else if (farOpt)
            {
                if (!entry.FarHardTierActive && surfaceDist > farOptDist)
                    entry.FarHardTierActive = true;
                else if (entry.FarHardTierActive && surfaceDist < farOptDist - FarFilterHysteresis)
                    entry.FarHardTierActive = false;

                targetShadowType = entry.FarHardTierActive ? LightShadows.Hard : LightShadows.Soft;
            }
            else
            {
                entry.FarHardTierActive = false;
                targetShadowType = LightShadows.Soft;
            }

            LightShadowResolution targetRes;
            if (farOpt && nearRes != LightShadowResolution.Low)
            {
                float resDropDist = farOptDist + FarResExtraDistance;
                if (!entry.FarLowResTierActive && surfaceDist > resDropDist)
                    entry.FarLowResTierActive = true;
                else if (entry.FarLowResTierActive && surfaceDist < resDropDist - FarResHysteresis)
                    entry.FarLowResTierActive = false;

                targetRes = entry.FarLowResTierActive ? LightShadowResolution.Low : nearRes;
            }
            else
            {
                entry.FarLowResTierActive = false;
                targetRes = nearRes;
            }

            int targetMask = entry.IsSingularity ? (entry.OriginalCullingMask & ~excludeMask) : entry.OriginalCullingMask;

            if (!entry.HasAppliedState || entry.AppliedShadows != targetShadowType)
            {
                l.shadows = targetShadowType;
                entry.AppliedShadows = targetShadowType;
            }
            if (!entry.HasAppliedState || Mathf.Abs(entry.AppliedStrength - targetStrength) > 0.005f)
            {
                l.shadowStrength = targetStrength;
                entry.AppliedStrength = targetStrength;
            }
            if (!entry.HasAppliedState || Mathf.Abs(entry.AppliedBias - bias) > 0.0002f)
            {
                l.shadowBias = bias;
                entry.AppliedBias = bias;
            }
            if (!entry.HasAppliedState || Mathf.Abs(entry.AppliedNormalBias - normalBias) > 0.0005f)
            {
                l.shadowNormalBias = normalBias;
                entry.AppliedNormalBias = normalBias;
            }
            if (!entry.HasAppliedState || Mathf.Abs(entry.AppliedNearPlane - nearPlane) > 0.0005f)
            {
                l.shadowNearPlane = nearPlane;
                entry.AppliedNearPlane = nearPlane;
            }
            if (!entry.HasAppliedState || entry.AppliedResolution != targetRes)
            {
                l.shadowResolution = targetRes;
                entry.AppliedResolution = targetRes;
            }
            if (!entry.HasAppliedState || entry.AppliedCullingMask != targetMask)
            {
                l.cullingMask = targetMask;
                entry.AppliedCullingMask = targetMask;
            }
            entry.HasAppliedState = true;
        }

        private void DisableShadowImmediate(TrackedLight entry)
        {
            if (entry.Light != null)
            {
                if (_cachedShadows != null) _cachedShadows.ReleaseLight(entry.Light);
                if (entry.IsCachedHandedOff)
                {
                    entry.Light.enabled = entry.GameWantsEnabled;
                    entry.IsCachedHandedOff = false;
                }
                if (entry.IsManaged)
                {
                    if (entry.Light.shadows != entry.OriginalShadows)
                    {
                        entry.Light.shadows = entry.OriginalShadows;
                        entry.AppliedShadows = entry.OriginalShadows;
                    }
                    if (entry.Light.cullingMask != entry.OriginalCullingMask)
                    {
                        entry.Light.cullingMask = entry.OriginalCullingMask;
                        entry.AppliedCullingMask = entry.OriginalCullingMask;
                    }
                }
            }
            entry.IsActiveShadow = false;
            entry.SelectedForShadow = false;
            entry.EligibleForCache = false;
            entry.WantsCacheCapOverflow = false;
            entry.IsRealtimeTier = false;
            entry.CacheBlendWeight = 0f;
            entry.HoldUntilTime = 0f;
            entry.RealtimeHoldUntilTime = 0f;
            entry.TempRealtimeUntilTime = 0f;
            entry.FarHardTierActive = false;
            entry.FarLowResTierActive = false;
            entry.AppliedStrength = 0f;
            entry.HasAppliedState = false;
        }

        public void RestoreAllLights()
        {
            RestoreTempScaledLights();
            _blendingLights.Clear();
            foreach (var kv in _lights)
            {
                TrackedLight entry = kv.Value;
                if (entry.Light == null) continue;
                if (_cachedShadows != null) _cachedShadows.ReleaseLight(entry.Light);
                if (entry.IsCachedHandedOff)
                {
                    entry.Light.enabled = entry.GameWantsEnabled;
                    entry.IsCachedHandedOff = false;
                }
                if (!entry.IsManaged) continue;
                entry.Light.shadows = entry.OriginalShadows;
                entry.Light.shadowBias = entry.OriginalBias;
                entry.Light.shadowNormalBias = entry.OriginalNormalBias;
                entry.Light.shadowNearPlane = entry.OriginalNearPlane;
                entry.Light.shadowStrength = entry.OriginalStrength;
                entry.Light.shadowResolution = entry.OriginalResolution;
                entry.Light.cullingMask = entry.OriginalCullingMask;
                entry.IsManaged = false;
                entry.IsActiveShadow = false;
                entry.SelectedForShadow = false;
                entry.EligibleForCache = false;
                entry.WantsCacheCapOverflow = false;
                entry.IsRealtimeTier = false;
                entry.CacheBlendWeight = 0f;
                entry.HoldUntilTime = 0f;
                entry.RealtimeHoldUntilTime = 0f;
                entry.TempRealtimeUntilTime = 0f;
                entry.FarHardTierActive = false;
                entry.FarLowResTierActive = false;
                entry.HasAppliedState = false;
            }
            ActiveShadowPasses = 0;
            RealtimeShadowLights = 0;
            TransitioningShadowLights = 0;
            CachedShadowLights = 0;
        }

    }
}
