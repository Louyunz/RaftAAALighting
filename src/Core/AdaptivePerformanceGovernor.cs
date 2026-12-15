using UnityEngine;

namespace RaftAAALighting
{
    /// <summary>
    /// Zero-flicker Dynamic 144Hz Frame-Pacing Governor for 2K Laptop GPUs (e.g. RTX 4070 Laptop).
    /// Continuously monitors smoothed frame time vs TargetFPS (default 144 -> 6.94ms) and applies
    /// smooth, shader-variant-free scaling to reflection interval, cloud steps, realtime shadow radius,
    /// PCF soft distance, and puddle SSR steps whenever heavy scenes (mega-rafts, night storms, Tangaroa)
    /// threaten to dip below target FPS.
    /// </summary>
    public sealed class AdaptivePerformanceGovernor
    {
        private readonly ModConfig _cfg;
        private readonly ShadowBudgetManager _shadows;
        private readonly VolumetricCloudManager _clouds;
        private readonly WaterEnhancementManager _water;
        private readonly AtmosphereAndVolumetricsManager _atmosphere;
        private readonly DeckPuddleAndRippleManager _puddles;

        private float _smoothedMs = 6.94f;
        private float _stress; // 0.0 = full headroom, 1.0 = max 144Hz protection
        private float _belowBudgetTimer;

        public float SmoothedFrameMs { get { return _smoothedMs; } }
        public float StressLevel { get { return _stress; } }
        public int ActiveTier { get; private set; }

        public AdaptivePerformanceGovernor(
            ModConfig cfg,
            ShadowBudgetManager shadows,
            VolumetricCloudManager clouds,
            WaterEnhancementManager water,
            AtmosphereAndVolumetricsManager atmosphere,
            DeckPuddleAndRippleManager puddles)
        {
            _cfg = cfg;
            _shadows = shadows;
            _clouds = clouds;
            _water = water;
            _atmosphere = atmosphere;
            _puddles = puddles;
        }

        public void Reset()
        {
            _stress = 0f;
            _belowBudgetTimer = 0f;
            ActiveTier = 0;
            ClearOverrides();
        }

        public void Tick()
        {
            float dt = Time.unscaledDeltaTime;
            if (dt > 0.0005f && dt < 0.25f)
            {
                float frameMs = dt * 1000f;
                _smoothedMs = Mathf.Lerp(_smoothedMs, frameMs, 0.10f);
            }

            if (!_cfg.EnableAdaptive144HzGovernor.Value || _cfg.ActivePreset.Value == QualityPreset.Vanilla)
            {
                if (_stress > 0.001f || ActiveTier != 0)
                {
                    Reset();
                }
                return;
            }

            float targetFps = Mathf.Clamp(_cfg.AdaptiveTargetFPS.Value, 60, 240);
            float targetMs = 1000f / targetFps;
            float highThresh = targetMs * 1.03f; // e.g. 7.15ms at 144Hz
            float lowThresh = targetMs * 0.86f;  // e.g. 5.97ms at 144Hz (hysteresis prevents oscillation!)

            if (_smoothedMs > highThresh)
            {
                _belowBudgetTimer = 0f;
                float overshoot = Mathf.Clamp01((_smoothedMs - highThresh) / (targetMs * 0.65f));
                float rate = Mathf.Lerp(0.18f, 0.55f, overshoot);
                _stress = Mathf.Clamp01(_stress + dt * rate);
            }
            else if (_smoothedMs < lowThresh)
            {
                _belowBudgetTimer += dt;
                if (_belowBudgetTimer > 1.2f)
                {
                    _stress = Mathf.Clamp01(_stress - dt * 0.14f);
                }
            }
            else
            {
                _belowBudgetTimer = 0f;
            }

            ApplyOverrides();
        }

        private void ApplyOverrides()
        {
            if (_stress < 0.12f)
            {
                ActiveTier = 0;
                ClearOverrides();
                return;
            }

            // Tier 1 (0.12..0.40): Invisible to the eye — stretch water reflection interval & trim distant PCF/cloud steps
            if (_water != null)
            {
                _water.AdaptiveIntervalOverride = _stress >= 0.65f ? 4 : (_stress >= 0.35f ? 3 : 2);
                _water.AdaptiveMaxClipOverride = Mathf.Lerp(240f, 120f, _stress);
            }

            if (_clouds != null)
            {
                _clouds.AdaptiveStepOverride = _stress >= 0.55f ? 18 : (_stress >= 0.25f ? 22 : 26);
            }

            if (_shadows != null)
            {
                // Smoothly pull RealtimeShadowRadius down to 0m (100% 0-Pass cached shadows!) between stress 0.35..0.65
                float rtScale = 1f - Mathf.InverseLerp(0.30f, 0.65f, _stress);
                _shadows.AdaptiveRealtimeRadiusScale = rtScale;
                _shadows.AdaptivePcfMaxDistOverride = Mathf.Lerp(10f, 3.5f, _stress);
            }

            if (_puddles != null)
            {
                _puddles.AdaptiveSsrStepsOverride = _stress >= 0.50f ? 6 : 8;
            }

            if (_atmosphere != null)
            {
                _atmosphere.AdaptiveDisableContactShadows = _stress >= 0.82f;
            }

            if (_stress >= 0.80f) ActiveTier = 3;
            else if (_stress >= 0.45f) ActiveTier = 2;
            else ActiveTier = 1;
        }

        private void ClearOverrides()
        {
            if (_water != null)
            {
                _water.AdaptiveIntervalOverride = 0;
                _water.AdaptiveMaxClipOverride = 0f;
            }
            if (_clouds != null) _clouds.AdaptiveStepOverride = 0;
            if (_shadows != null)
            {
                _shadows.AdaptiveRealtimeRadiusScale = 1f;
                _shadows.AdaptivePcfMaxDistOverride = -1f;
            }
            if (_puddles != null) _puddles.AdaptiveSsrStepsOverride = 0;
            if (_atmosphere != null) _atmosphere.AdaptiveDisableContactShadows = false;
        }
    }
}
