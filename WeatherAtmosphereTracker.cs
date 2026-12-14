using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.AzureSky;

namespace RaftAAALighting
{
    /// <summary>
    /// Reads Raft's exact WeatherManager.currentWeather + Weather_Particle + AzureSkyController state
    /// to drive accurate rain wetness, deck ripples, ocean sun-glint culling, moody rain dimming, and darker nights.
    /// Strictly verifies active falling rain particles so clear nights, BigWaves, sky transitions, and no-weather
    /// regions NEVER falsely trigger raindrop ripples or puddles.
    /// </summary>
    public sealed class WeatherAtmosphereTracker
    {
        private static readonly FieldInfo FieldSunElevation =
            typeof(AzureSkyController).GetField("m_sunElevation", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldWpIsActive =
            typeof(Weather_Particle).GetField("isActive", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldWpParticleController =
            typeof(Weather_Particle).GetField("particleController", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldWmNoWeatherRegion =
            typeof(WeatherManager).GetField("IsInNoWeatherParticleRegion", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private WeatherManager _weatherMgr;
        private AzureSkyController _sky;
        private float _nextScanTime;
        private float _nextEvalTime;

        public AzureSkyController SkyController { get { return _sky; } }
        public WeatherManager WeatherMgr { get { return _weatherMgr; } }

        // Smoothed 0..1 factors
        public float SunVisibility { get; private set; }
        public float RainFactor { get; private set; }
        public float FogFactor { get; private set; }
        public float StormOvercastFactor { get; private set; }
        public float Wetness { get; private set; }
        public float NightFactor { get; private set; }
        public bool IsActivelyRaining { get; private set; }
        public string ActiveWeatherName { get; private set; }

        private float _targetSunVis = 1f;
        private float _targetRain;
        private float _targetFog;
        private float _targetOvercast;
        private float _targetWetness;
        private float _targetNight;

        public WeatherAtmosphereTracker()
        {
            SunVisibility = 1f;
            ActiveWeatherName = "Default";
        }

        public void OnSceneLoaded()
        {
            _weatherMgr = null;
            _sky = null;
            _nextScanTime = 0f;
            _nextEvalTime = 0f;
            SunVisibility = 1f;
            RainFactor = 0f;
            FogFactor = 0f;
            StormOvercastFactor = 0f;
            Wetness = 0f;
            NightFactor = 0f;
            IsActivelyRaining = false;
            ActiveWeatherName = "Default";
        }

        public void Tick()
        {
            float now = Time.unscaledTime;
            float dt = Mathf.Min(Time.unscaledDeltaTime, 0.1f);

            if ((_weatherMgr == null || _sky == null) && now >= _nextScanTime)
            {
                _nextScanTime = now + 2.0f;
                if (_weatherMgr == null) _weatherMgr = Object.FindObjectOfType<WeatherManager>();
                if (_sky == null) _sky = Object.FindObjectOfType<AzureSkyController>();
            }

            if (now >= _nextEvalTime)
            {
                _nextEvalTime = now + 0.20f;
                EvaluateTargets();
            }

            // Smooth transitions (rain stops cleanly in ~1.2s; wetness ramps up in ~9s when raining, evaporates dry in ~16s)
            SunVisibility = Mathf.MoveTowards(SunVisibility, _targetSunVis, dt * 0.65f);
            float rainSpeed = _targetRain > RainFactor ? 0.55f : 0.90f;
            RainFactor = Mathf.MoveTowards(RainFactor, _targetRain, dt * rainSpeed);
            FogFactor = Mathf.MoveTowards(FogFactor, _targetFog, dt * 0.45f);
            StormOvercastFactor = Mathf.MoveTowards(StormOvercastFactor, _targetOvercast, dt * 0.45f);
            NightFactor = Mathf.MoveTowards(NightFactor, _targetNight, dt * 0.50f);

            float wetSpeed = _targetWetness > Wetness ? 0.11f : 0.065f;
            Wetness = Mathf.MoveTowards(Wetness, _targetWetness, dt * wetSpeed);
        }

        private void EvaluateTargets()
        {
            float sunVis = 1f;
            float rain = 0f;
            float fog = 0f;
            float overcast = 0f;
            float wetness = 0f;
            float night = 0f;
            bool activelyRaining = false;
            string weatherName = "Clear";

            bool inNoWeatherRegion = false;
            if (_weatherMgr != null && FieldWmNoWeatherRegion != null)
            {
                try { inNoWeatherRegion = (bool)FieldWmNoWeatherRegion.GetValue(_weatherMgr); } catch { }
            }

            // 1. Direct call to Raft's public WeatherManager.GetCurrentWeatherType() & Weather_Particle state
            if (_weatherMgr != null)
            {
                UniqueWeatherType wt = _weatherMgr.GetCurrentWeatherType();
                weatherName = wt.ToString();
                switch (wt)
                {
                    case UniqueWeatherType.Fog:
                        fog = 1.0f;
                        overcast = 0.85f;
                        sunVis = 0.0f;
                        wetness = 0.10f; // light mist dampness only (strictly below puddle/ripple threshold)
                        break;
                    case UniqueWeatherType.Rain:
                        overcast = 1.0f;
                        sunVis = 0.0f;
                        if (!inNoWeatherRegion && IsWeatherParticleActivelyFalling(_weatherMgr.GetCurrentWeather()))
                        {
                            rain = 1.0f;
                            wetness = 1.0f; // soaked wet deck ONLY while raindrops are actually falling!
                            activelyRaining = true;
                        }
                        break;
                    case UniqueWeatherType.BigWaves:
                        // BigWaves in Raft is rough/windy sea with NO rain particles (can occur on clear starry nights!).
                        // Never set rain or puddle-level wetness here.
                        rain = 0.0f;
                        overcast = 0.30f;
                        sunVis = 0.65f;
                        wetness = 0.0f;
                        break;
                    case UniqueWeatherType.Snow:
                    case UniqueWeatherType.SnowRough:
                        fog = 0.85f;
                        overcast = 0.80f;
                        sunVis = 0.0f;
                        wetness = 0.10f; // snowy frost, never liquid rain puddles/ripples
                        break;
                    default:
                        // Default or Calm
                        break;
                }
            }

            // 2. AzureSkyController real-time day/night (via IsDaytime + m_sunElevation), rain particles & thunder
            if (_sky != null)
            {
                // NOTE: _sky.nightIntensity is a profile constant (~1.0), NOT current night progress!
                // Use real sun elevation & IsDaytime for accurate smooth dusk/night/dawn detection.
                if (FieldSunElevation != null)
                {
                    float sunElev = (float)FieldSunElevation.GetValue(_sky);
                    // sunElev > +0.12 = full day (0% night); sunElev < -0.08 = full night (100% night)
                    night = Mathf.Clamp01(Mathf.InverseLerp(0.12f, -0.08f, sunElev));
                }
                else
                {
                    night = _sky.IsDaytime ? 0f : 1f;
                }

                // Only trust AzureSky's built-in rainParticle if rainIntensity is genuinely > 0 and particles are actively emitting
                if (!inNoWeatherRegion &&
                    _sky.rainIntensity > 0.05f &&
                    _sky.rainParticle != null &&
                    _sky.rainParticle.gameObject.activeInHierarchy &&
                    _sky.rainParticle.isEmitting &&
                    _sky.rainParticle.particleCount > 5)
                {
                    rain = Mathf.Max(rain, Mathf.Clamp01(_sky.rainIntensity));
                    overcast = Mathf.Max(overcast, 0.95f);
                    sunVis = 0.0f;
                    wetness = Mathf.Max(wetness, 1.0f);
                    activelyRaining = true;
                    if (weatherName == "Clear" || weatherName == "Default" || weatherName == "Calm") weatherName = "Rain";
                }

                if (_sky.thunderCloudIntensity > 0.15f)
                {
                    overcast = Mathf.Max(overcast, 0.95f);
                    sunVis = 0.0f;
                }
            }

            // 3. Fallback fog density check
            if (RenderSettings.fog && RenderSettings.fogMode != FogMode.Linear && RenderSettings.fogDensity > 0.0035f)
            {
                float f = Mathf.InverseLerp(0.0035f, 0.011f, RenderSettings.fogDensity);
                fog = Mathf.Max(fog, f);
                overcast = Mathf.Max(overcast, f * 0.85f);
                sunVis = Mathf.Min(sunVis, 1f - f);
            }

            _targetSunVis = Mathf.Clamp01(sunVis);
            _targetRain = Mathf.Clamp01(rain);
            _targetFog = Mathf.Clamp01(fog);
            _targetOvercast = Mathf.Clamp01(overcast);
            _targetWetness = Mathf.Clamp01(wetness);
            _targetNight = Mathf.Clamp01(night);
            IsActivelyRaining = activelyRaining;
            ActiveWeatherName = weatherName;
        }

        /// <summary>
        /// Verifies that a Rain Weather_Particle has finished its sky transition and is actually emitting raindrops.
        /// Prevents phantom ripples during Weather_Particle.StartWeather's clear-sky blend window or after StopWeather().
        /// </summary>
        private static bool IsWeatherParticleActivelyFalling(Weather currentWeather)
        {
            if (currentWeather == null) return false;

            Weather_Particle wp = currentWeather as Weather_Particle;
            if (wp == null) return true;

            if (FieldWpIsActive != null)
            {
                try
                {
                    if (!(bool)FieldWpIsActive.GetValue(wp)) return false;
                }
                catch { }
            }

            if (FieldWpParticleController != null)
            {
                try
                {
                    ParticleController pc = FieldWpParticleController.GetValue(wp) as ParticleController;
                    if (pc == null || !pc.gameObject.activeInHierarchy) return false;

                    List<ParticleSystem> systems = pc.particleSystems;
                    if (systems != null && systems.Count > 0)
                    {
                        for (int i = 0; i < systems.Count; i++)
                        {
                            ParticleSystem ps = systems[i];
                            if (ps != null && ps.gameObject.activeInHierarchy && (ps.isEmitting || ps.particleCount > 5))
                                return true;
                        }
                        return false;
                    }
                }
                catch { }
            }

            return true;
        }
    }
}
