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
        private static readonly FieldInfo FieldThunderLightingIntensity =
            typeof(AzureSkyController).GetField("m_thunderLightingIntensity", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo FieldWpIsActive =
            typeof(Weather_Particle).GetField("isActive", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldWpParticleController =
            typeof(Weather_Particle).GetField("particleController", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldWmNoWeatherRegion =
            typeof(WeatherManager).GetField("IsInNoWeatherParticleRegion", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldWmChangingWeather =
            typeof(WeatherManager).GetField("changingWeather", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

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
        public UniqueWeatherType CurrentWeatherType { get; private set; }

        // Synchronized internal Raft weather -> Volumetric Cloud parameters
        public float SunElevation { get; private set; }
        public float CloudCoverage { get; private set; }
        public float CloudDensity { get; private set; }
        public float CloudDarkness { get; private set; }
        public float CloudAltitudeOffset { get; private set; }
        public float CloudWispyFactor { get; private set; }
        public float CloudTypeBias { get; private set; }
        public float CirrusAmount { get; private set; }
        public float AltocumulusAmount { get; private set; }
        public Vector2 CloudWindVelocity { get; private set; }
        public float CloudWindDirectionRad { get; private set; }
        public float ThunderFlashIntensity { get; private set; }
        public bool IsWeatherTransitioning { get; private set; }

        private float _targetSunVis = 1f;
        private float _targetRain;
        private float _targetFog;
        private float _targetOvercast;
        private float _targetWetness;
        private float _targetNight;

        private float _targetCloudCoverage = 0.38f;
        private float _targetCloudDensity = 0.98f;
        private float _targetCloudDarkness = 0.0f;
        private float _targetCloudAltOffset = 0.0f;
        private float _targetCloudWispy = 0.24f;
        private float _targetCloudTypeBias = 0.56f;
        private float _targetCirrusAmount = 0.42f;
        private float _targetAltocumulusAmount = 0.28f;
        private Vector2 _targetWindVelocity = new Vector2(85f, 35f);
        private float _targetWindDirRad = 0.38f;

        public WeatherAtmosphereTracker()
        {
            SunVisibility = 1f;
            ActiveWeatherName = "Default";
            CurrentWeatherType = UniqueWeatherType.Default;
            SunElevation = 0.5f;
            CloudCoverage = 0.42f;
            CloudDensity = 0.85f;
            CloudDarkness = 0.0f;
            CloudAltitudeOffset = 0.0f;
            CloudWispyFactor = 0.30f;
            CloudTypeBias = 0.50f;
            CirrusAmount = 0.45f;
            AltocumulusAmount = 0.30f;
            CloudWindVelocity = new Vector2(85f, 35f);
            CloudWindDirectionRad = 0.38f;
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
            CurrentWeatherType = UniqueWeatherType.Default;
            SunElevation = 0.5f;
            CloudCoverage = 0.42f;
            CloudDensity = 0.85f;
            CloudDarkness = 0.0f;
            CloudAltitudeOffset = 0.0f;
            CloudWispyFactor = 0.30f;
            CloudTypeBias = 0.50f;
            CirrusAmount = 0.45f;
            AltocumulusAmount = 0.30f;
            CloudWindVelocity = new Vector2(85f, 35f);
            CloudWindDirectionRad = 0.38f;
            ThunderFlashIntensity = 0f;
            IsWeatherTransitioning = false;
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

            // Per-frame fast lightning flash & sun elevation sync directly from AzureSkyController
            if (_sky != null)
            {
                float thunderFlash = 0f;
                if (FieldThunderLightingIntensity != null)
                {
                    try { thunderFlash = (float)FieldThunderLightingIntensity.GetValue(_sky); } catch { }
                }
                ThunderFlashIntensity = Mathf.Clamp01(thunderFlash * Mathf.Max(_sky.thunderCloudIntensity, 0.35f));

                if (FieldSunElevation != null)
                {
                    try { SunElevation = (float)FieldSunElevation.GetValue(_sky); } catch { }
                }
            }
            else
            {
                ThunderFlashIntensity = 0f;
            }

            // Smooth transitions (rain stops cleanly in ~1.2s; wetness ramps up in ~9s when raining, evaporates dry in ~16s)
            SunVisibility = Mathf.MoveTowards(SunVisibility, _targetSunVis, dt * 0.65f);
            float rainSpeed = _targetRain > RainFactor ? 0.55f : 0.90f;
            RainFactor = Mathf.MoveTowards(RainFactor, _targetRain, dt * rainSpeed);
            FogFactor = Mathf.MoveTowards(FogFactor, _targetFog, dt * 0.45f);
            StormOvercastFactor = Mathf.MoveTowards(StormOvercastFactor, _targetOvercast, dt * 0.45f);
            NightFactor = Mathf.MoveTowards(NightFactor, _targetNight, dt * 0.50f);

            // Smooth linear wetness ramp (~22s from bone-dry to fully soaked in rain; ~33s gradual drying after rain stops)
            float wetSpeed = _targetWetness > Wetness ? 0.045f : 0.030f;
            Wetness = Mathf.MoveTowards(Wetness, _targetWetness, dt * wetSpeed);

            // Smooth volumetric cloud weather transitions (matches Raft's organic sky transition feel)
            float cloudLerpSpeed = IsWeatherTransitioning ? 0.14f : 0.22f;
            CloudCoverage = Mathf.MoveTowards(CloudCoverage, _targetCloudCoverage, dt * cloudLerpSpeed);
            CloudDensity = Mathf.MoveTowards(CloudDensity, _targetCloudDensity, dt * cloudLerpSpeed);
            CloudDarkness = Mathf.MoveTowards(CloudDarkness, _targetCloudDarkness, dt * cloudLerpSpeed);
            CloudAltitudeOffset = Mathf.MoveTowards(CloudAltitudeOffset, _targetCloudAltOffset, dt * 120f);
            CloudWispyFactor = Mathf.MoveTowards(CloudWispyFactor, _targetCloudWispy, dt * 0.25f);
            CloudTypeBias = Mathf.MoveTowards(CloudTypeBias, _targetCloudTypeBias, dt * 0.20f);
            CirrusAmount = Mathf.MoveTowards(CirrusAmount, _targetCirrusAmount, dt * 0.22f);
            AltocumulusAmount = Mathf.MoveTowards(AltocumulusAmount, _targetAltocumulusAmount, dt * 0.22f);
            CloudWindVelocity = Vector2.MoveTowards(CloudWindVelocity, _targetWindVelocity, dt * 45f);
            CloudWindDirectionRad = Mathf.LerpAngle(CloudWindDirectionRad * Mathf.Rad2Deg, _targetWindDirRad * Mathf.Rad2Deg, dt * 0.6f) * Mathf.Deg2Rad;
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
            UniqueWeatherType wt = UniqueWeatherType.Default;
            bool transitioning = false;

            // Default clear-sky tropical cumulus + high cirrus/altocumulus targets
            float cloudCov = 0.42f;
            float cloudDens = 0.85f;
            float cloudDark = 0.0f;
            float cloudAlt = 0.0f;
            float cloudWispy = 0.30f;
            float cloudType = 0.50f;  // 0=Stratus, 0.5=Cumulus, 1.0=Cumulonimbus
            float cirrusAmt = 0.48f;
            float altoAmt = 0.32f;
            float windMag = 92.0f;    // World-space drift at ~1000m altitude (visibly drifting across the sky!)
            float windDirDeg = 22.0f;

            bool inNoWeatherRegion = false;
            if (_weatherMgr != null && FieldWmNoWeatherRegion != null)
            {
                try { inNoWeatherRegion = (bool)FieldWmNoWeatherRegion.GetValue(_weatherMgr); } catch { }
            }
            if (_weatherMgr != null && FieldWmChangingWeather != null)
            {
                try { transitioning = (bool)FieldWmChangingWeather.GetValue(_weatherMgr); } catch { }
            }

            // 1. Direct call to Raft's public WeatherManager.GetCurrentWeatherType() & Weather_Particle state
            if (_weatherMgr != null)
            {
                wt = _weatherMgr.GetCurrentWeatherType();
                weatherName = wt.ToString();
                switch (wt)
                {
                    case UniqueWeatherType.Calm:
                        // Calm sea: distinct puffy cotton-candy cumulus clumps + sunlit gaps + graceful high cirrus
                        cloudCov = 0.30f;
                        cloudDens = 0.92f;
                        cloudDark = 0.0f;
                        cloudAlt = 110f;
                        cloudWispy = 0.28f;
                        cloudType = 0.52f;
                        cirrusAmt = 0.55f;
                        altoAmt = 0.22f;
                        windMag = 68.0f;
                        break;
                    case UniqueWeatherType.Fog:
                        fog = 1.0f;
                        overcast = 0.85f;
                        sunVis = 0.0f;
                        wetness = 0.10f; // light mist dampness only (strictly below puddle/ripple threshold)
                        // Fog weather: low, soft, misty stratus cloud blanket reaching the horizon
                        cloudCov = 0.88f;
                        cloudDens = 1.15f;
                        cloudDark = 0.50f;
                        cloudAlt = -320f;
                        cloudWispy = 0.55f;
                        cloudType = 0.12f; // Stratus
                        cirrusAmt = 0.0f;
                        altoAmt = 0.0f;
                        windMag = 52.0f;
                        break;
                    case UniqueWeatherType.Rain:
                        overcast = 1.0f;
                        sunVis = 0.0f;
                        // Heavy, low, rolling dark storm cumulonimbus overcast (blocks sun completely!)
                        cloudCov = 0.98f;
                        cloudDens = 1.85f;
                        cloudDark = 0.92f;
                        cloudAlt = -350f;
                        cloudWispy = 0.08f;
                        cloudType = 0.96f; // Towering Rolling Cumulonimbus
                        cirrusAmt = 0.0f;
                        altoAmt = 0.0f;
                        windMag = 235.0f;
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
                        // Dramatic fast-moving broken towering cumulus with dramatic sunbeams
                        cloudCov = 0.62f;
                        cloudDens = 1.22f;
                        cloudDark = 0.38f;
                        cloudAlt = -110f;
                        cloudWispy = 0.20f;
                        cloudType = 0.78f; // Towering cumulus + turbulent billows
                        cirrusAmt = 0.35f;
                        altoAmt = 0.45f;
                        windMag = 190.0f;
                        break;
                    case UniqueWeatherType.Snow:
                    case UniqueWeatherType.SnowRough:
                        fog = 0.85f;
                        overcast = 0.80f;
                        sunVis = 0.0f;
                        wetness = 0.10f; // snowy frost, never liquid rain puddles/ripples
                        // Thick pale-cool polar nimbostratus
                        cloudCov = wt == UniqueWeatherType.SnowRough ? 0.96f : 0.90f;
                        cloudDens = wt == UniqueWeatherType.SnowRough ? 1.45f : 1.25f;
                        cloudDark = 0.55f;
                        cloudAlt = -260f;
                        cloudWispy = 0.28f;
                        cloudType = 0.25f; // Nimbostratus / Stratus
                        cirrusAmt = 0.0f;
                        altoAmt = 0.10f;
                        windMag = wt == UniqueWeatherType.SnowRough ? 165.0f : 95.0f;
                        break;
                    default:
                        // Default weather: plump tropical cotton-candy cumulus clumps + clear gaps for Tyndall sunbeams
                        cloudCov = 0.38f;
                        cloudDens = 0.98f;
                        cloudDark = 0.0f;
                        cloudAlt = 0f;
                        cloudWispy = 0.24f;
                        cloudType = 0.56f;
                        cirrusAmt = 0.42f;
                        altoAmt = 0.28f;
                        windMag = 92.0f;
                        break;
                }
            }

            // 2. AzureSkyController real-time day/night, wind, cloud density, rain & thunder sync
            if (_sky != null)
            {
                if (_sky.isBlendingWeathers || _sky.isBlendingSpecialWeather)
                    transitioning = true;

                // NOTE: _sky.nightIntensity is a profile constant (~1.0), NOT current night progress!
                // Use real sun elevation & IsDaytime for accurate smooth dusk/night/dawn detection.
                if (FieldSunElevation != null)
                {
                    float sunElev = (float)FieldSunElevation.GetValue(_sky);
                    SunElevation = sunElev;
                    // sunElev > +0.12 = full day (0% night); sunElev < -0.08 = full night (100% night)
                    night = Mathf.Clamp01(Mathf.InverseLerp(0.12f, -0.08f, sunElev));
                }
                else
                {
                    night = _sky.IsDaytime ? 0f : 1f;
                }

                // Sync wind speed & direction directly from AzureSkyController (scaled to cloud-layer advection speed)
                float azureWind = Mathf.Max(_sky.windSpeed * 130f, _sky.dynamicCloudLayer1Speed * 420f);
                if (azureWind > 10f)
                {
                    windMag = Mathf.Lerp(windMag, Mathf.Clamp(azureWind, 55f, 240f), 0.50f);
                }
                if (Mathf.Abs(_sky.windDirection) > 0.001f || Mathf.Abs(_sky.dynamicCloudLayer1Direction) > 0.001f)
                {
                    windDirDeg = Mathf.Abs(_sky.windDirection) > 0.001f
                        ? _sky.windDirection * 360f
                        : _sky.dynamicCloudLayer1Direction * 360f;
                }

                // Modulate cloud coverage gently with AzureSky's blended profile ONLY during weather transitions
                // (never let night-time profile curves inflate clear-sky clouds into night overcast!)
                if (transitioning && wt != UniqueWeatherType.Calm && wt != UniqueWeatherType.Default)
                {
                    float azureCov = Mathf.Clamp01(Mathf.Max(_sky.covarage, _sky.dynamicCloudLayer1Density));
                    if (azureCov > 0.01f)
                    {
                        cloudCov = Mathf.Lerp(cloudCov, Mathf.Clamp(azureCov * 0.95f + 0.15f, 0.28f, 0.98f), 0.20f);
                    }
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
                    cloudCov = Mathf.Max(cloudCov, 0.98f);
                    cloudDens = Mathf.Max(cloudDens, 1.85f);
                    cloudDark = Mathf.Max(cloudDark, 0.92f);
                    cloudAlt = Mathf.Min(cloudAlt, -350f);
                    cloudType = Mathf.Max(cloudType, 0.96f);
                    cirrusAmt = 0f;
                    altoAmt = 0f;
                    if (weatherName == "Clear" || weatherName == "Default" || weatherName == "Calm") weatherName = "Rain";
                }

                // NOTE: _sky.thunderCloudIntensity is an AzureSky profile constant (lightning flash brightness multiplier
                // used in `1 + m_thunderLightingIntensity * thunderCloudIntensity`), NOT a live thunderstorm indicator!
                // Never use _sky.thunderCloudIntensity to force overcast or cloudCov — doing so turns clear nights into 96% storm clouds!
            }

            // 3. Fallback fog density check ONLY when WeatherManager is unavailable
            // (Raft increases RenderSettings.fogDensity at night even in clear weather, which would falsely trigger overcast!)
            if (_weatherMgr == null && RenderSettings.fog && RenderSettings.fogMode != FogMode.Linear && RenderSettings.fogDensity > 0.0035f)
            {
                float f = Mathf.InverseLerp(0.0035f, 0.011f, RenderSettings.fogDensity);
                fog = Mathf.Max(fog, f);
                overcast = Mathf.Max(overcast, f * 0.85f);
                sunVis = Mathf.Min(sunVis, 1f - f);
                cloudCov = Mathf.Max(cloudCov, Mathf.Lerp(cloudCov, 0.88f, f));
            }

            // On clear nights, keep sky wide open & crisp so stars and moon shine cleanly (never heavy dark night clouds)
            if (night > 0.05f && overcast < 0.35f)
            {
                float clearNight = night * (1f - overcast);
                cloudCov *= Mathf.Lerp(1.0f, 0.52f, clearNight);
                cloudDens *= Mathf.Lerp(1.0f, 0.58f, clearNight);
                cirrusAmt *= Mathf.Lerp(1.0f, 0.18f, clearNight);
                altoAmt *= Mathf.Lerp(1.0f, 0.12f, clearNight);
            }

            float rad = windDirDeg * Mathf.Deg2Rad;
            _targetWindDirRad = rad;
            _targetWindVelocity = new Vector2(Mathf.Cos(rad) * windMag, Mathf.Sin(rad) * windMag);
            _targetCloudCoverage = Mathf.Clamp01(cloudCov);
            _targetCloudDensity = Mathf.Clamp(cloudDens, 0.3f, 2.2f);
            _targetCloudDarkness = Mathf.Clamp01(cloudDark);
            _targetCloudAltOffset = cloudAlt;
            _targetCloudWispy = Mathf.Clamp01(cloudWispy);
            _targetCloudTypeBias = Mathf.Clamp01(cloudType);
            _targetCirrusAmount = Mathf.Clamp01(cirrusAmt);
            _targetAltocumulusAmount = Mathf.Clamp01(altoAmt);

            _targetSunVis = Mathf.Clamp01(sunVis);
            _targetRain = Mathf.Clamp01(rain);
            _targetFog = Mathf.Clamp01(fog);
            _targetOvercast = Mathf.Clamp01(overcast);
            _targetWetness = Mathf.Clamp01(wetness);
            _targetNight = Mathf.Clamp01(night);
            IsActivelyRaining = activelyRaining;
            ActiveWeatherName = weatherName;
            CurrentWeatherType = wt;
            IsWeatherTransitioning = transitioning;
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
