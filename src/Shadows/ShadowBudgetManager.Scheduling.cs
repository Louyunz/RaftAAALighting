using UnityEngine;
using UnityEngine.Rendering;

namespace RaftAAALighting
{
    public sealed partial class ShadowBudgetManager
    {
        private void ScheduleShadows(Camera cam, Vector3 camPos, float now)
        {
            if (_lights.Count == 0)
            {
                TotalTrackedLights = 0;
                VisibleLights = 0;
                ShadowCastingLights = 0;
                RealtimeShadowLights = 0;
                TransitioningShadowLights = 0;
                CachedShadowLights = 0;
                ActiveShadowPasses = 0;
                return;
            }

            bool canUseCache = _cfg.EnableCachedShadowMaps.Value &&
                               _cachedShadows != null &&
                               _cachedShadows.IsAvailable &&
                               cam.actualRenderingPath == RenderingPath.DeferredShading;

            float maxDist = Mathf.Max(15f, _cfg.ShadowMaxDistance.Value);
            float cachedMaxDist = canUseCache ? Mathf.Max(maxDist, 120f) : maxDist;
            int totalBudget = canUseCache
                ? Mathf.Clamp(_cfg.MaxCachedShadowLights.Value, 16, 128)
                : Mathf.Clamp(_cfg.MaxShadowPointLights.Value, 0, 32);
            int realtimeCap = canUseCache
                ? Mathf.Clamp(_cfg.MaxRealtimeShadowLights.Value, 1, 16)
                : totalBudget;
            float rtRadius = canUseCache ? Mathf.Clamp(_cfg.RealtimeShadowRadius.Value * Mathf.Clamp01(AdaptiveRealtimeRadiusScale), 0f, 35f) : 9999f;
            float transWidth = canUseCache ? Mathf.Clamp(_cfg.RealtimeCacheTransitionWidth.Value, 0f, 10f) : 0f;
            float rtOuterRadius = rtRadius + transWidth;
            bool raftOnly = _cfg.RaftLightsOnly.Value;

            _deadLightKeys.Clear();
            _candidates.Clear();

            int inRangeCount = 0;

            foreach (var kv in _lights)
            {
                TrackedLight entry = kv.Value;
                Light l = entry.Light;
                if (l == null)
                {
                    _deadLightKeys.Add(kv.Key);
                    continue;
                }

                // Sync native enabled flag when we are NOT overriding it via full cache handoff
                if (!entry.IsCachedHandedOff)
                {
                    entry.GameWantsEnabled = l.enabled;
                }

                // Never hijack VolumetricLight point lights that had no vanilla shadows (avoids SHADOWS_CUBE raymarching collapse!)
                if (entry.HasVolumetricLight && entry.OriginalShadows == LightShadows.None)
                {
                    DisableShadowImmediate(entry);
                    continue;
                }

                // Skip non-Raft island/landmark decorative lights (e.g. Tangaroa's 50+ city streetlights) when RaftLightsOnly is ON
                if (raftOnly && !entry.IsRaftLight && entry.OriginalShadows == LightShadows.None)
                {
                    DisableShadowImmediate(entry);
                    continue;
                }

                if (!entry.GameWantsEnabled || !l.gameObject.activeInHierarchy || l.intensity <= 0.01f || l.range <= 0.1f)
                {
                    DisableShadowImmediate(entry);
                    continue;
                }

                Vector3 lightPos = l.transform.position;
                float dist = Vector3.Distance(lightPos, camPos);
                // Distance to the edge of the light's illuminated sphere (0 when player stands inside the light's radius!)
                float surfaceDist = Mathf.Max(0f, dist - l.range);

                bool eligibleForCache = canUseCache && l.type == LightType.Point && entry.IsRaftLight;
                float effectiveMaxDist = eligibleForCache ? cachedMaxDist : maxDist;
                float allowedDist = entry.IsActiveShadow ? (effectiveMaxDist + DistanceExitHysteresis) : effectiveMaxDist;
                if (surfaceDist > allowedDist)
                {
                    DisableShadowImmediate(entry);
                    continue;
                }

                inRangeCount++;

                bool tempRealtime = entry.TempRealtimeUntilTime > now;
                bool inRtBand = canUseCache && ((rtRadius > 0.05f && dist < rtOuterRadius) || tempRealtime);

                // Pure spatial priority (ZERO camera-forward bias so turning your head NEVER shuffles shadows!)
                float importance = Mathf.Clamp(l.intensity, 0.25f, 8f) * Mathf.Sqrt(Mathf.Clamp(l.range, 1f, 30f));
                if (entry.IsRaftLight) importance *= 1.5f;
                float score = importance / (1f + surfaceDist * 0.25f);

                // Inside real-time radius, rank purely by closeness so the MaxRealtimeShadowLights safety cap always keeps closest lights real-time
                if (inRtBand)
                {
                    score = 10000f / (1f + dist * 0.5f);
                    if (tempRealtime) score += 50000f;
                }
                else if (entry.IsActiveShadow)
                {
                    score *= ActiveScoreStickiness;
                    if (now < entry.HoldUntilTime)
                    {
                        score *= 2.0f;
                    }
                }

                _candidates.Add(new Candidate
                {
                    Entry = entry,
                    CenterDist = dist,
                    SurfaceDist = surfaceDist,
                    Score = score,
                    PriorityRealtime = inRtBand
                });
            }

            // Clean up destroyed lights
            for (int i = 0; i < _deadLightKeys.Count; i++)
            {
                _lights.Remove(_deadLightKeys[i]);
            }

            // Partial selection sort for top `totalBudget` candidates (zero allocation)
            int count = _candidates.Count;
            int selectCount = Mathf.Min(totalBudget, count);
            for (int i = 0; i < selectCount; i++)
            {
                int bestIdx = i;
                float bestScore = _candidates[i].Score;
                for (int j = i + 1; j < count; j++)
                {
                    if (_candidates[j].Score > bestScore)
                    {
                        bestScore = _candidates[j].Score;
                        bestIdx = j;
                    }
                }
                if (bestIdx != i)
                {
                    Candidate tmp = _candidates[i];
                    _candidates[i] = _candidates[bestIdx];
                    _candidates[bestIdx] = tmp;
                }
            }

            // Mark selected lights, their cache eligibility, and safety-cap overflow for dense lantern clusters
            int realtimeCapUsed = 0;
            for (int i = 0; i < selectCount; i++)
            {
                Candidate c = _candidates[i];
                TrackedLight entry = c.Entry;
                Light l = entry.Light;

                if (!entry.IsActiveShadow)
                {
                    entry.IsActiveShadow = true;
                    entry.HoldUntilTime = now + MinShadowHoldSeconds;
                }

                entry.IsManaged = true;
                entry.SelectedForShadow = true;
                entry.TargetShadowStrength = Mathf.Max(0.95f, entry.OriginalStrength);
                entry.LastSurfaceDist = c.SurfaceDist;

                bool eligibleForCache = canUseCache && l.type == LightType.Point && entry.IsRaftLight;
                entry.EligibleForCache = eligibleForCache;

                if (eligibleForCache)
                {
                    bool tempRealtime = entry.TempRealtimeUntilTime > now;
                    bool wantsRtByRadius = rtRadius > 0.05f && c.CenterDist < rtOuterRadius;
                    if (tempRealtime)
                    {
                        entry.WantsCacheCapOverflow = false;
                        realtimeCapUsed++;
                    }
                    else if (wantsRtByRadius)
                    {
                        if (realtimeCapUsed < realtimeCap)
                        {
                            entry.WantsCacheCapOverflow = false;
                            realtimeCapUsed++;
                        }
                        else
                        {
                            // Dense cluster safety cap: smoothly fall back to 0-Pass cached shadow instead of dropping FPS
                            entry.WantsCacheCapOverflow = true;
                        }
                    }
                    else
                    {
                        entry.WantsCacheCapOverflow = false;
                    }
                }
                else
                {
                    entry.WantsCacheCapOverflow = false;
                    entry.CacheBlendWeight = 0f;
                    realtimeCapUsed++;
                }
            }

            // Release shadows cleanly for lights beyond totalBudget
            for (int i = selectCount; i < count; i++)
            {
                DisableShadowImmediate(_candidates[i].Entry);
            }

            TotalTrackedLights = _lights.Count;
            VisibleLights = inRangeCount;
        }

    }
}
