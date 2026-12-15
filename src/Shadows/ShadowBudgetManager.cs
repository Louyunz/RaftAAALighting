using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace RaftAAALighting
{
    /// <summary>
    /// Manages dynamic point/spot light shadows to seal thin-wall light leaks with rock-solid stability
    /// AND high CPU/GPU performance on large decorated rafts:
    /// - NEVER runs script-side frustum culling (Unity C++ deferred pipeline culls off-screen cubemaps natively).
    /// - NEVER fades shadowStrength to 0 with distance (walls stay 100% solid at all ranges).
    /// - NEVER uses camera-forward look direction in priority scoring (turning your head never swaps shadows).
    /// - Real CPU/GPU optimizations (zero popping, zero light leaks, zero display removal):
    ///   1) Chunked 12m x 12m ShadowsOnly structural shadow proxy (combines hundreds of walls/floors/roofs into ~4-12 draw calls!).
    ///   2) Small non-structural clutter & lamp-housing shadow-caster culling (pipes, crops, rugs, paintings, lanterns, tiny props).
    ///   3) Raft-only shadow scope & VolumetricLight exclusion (prevents Tangaroa/landmark city lights from causing 60+ city passes).
    ///   4) Clean Light.cullingMask stripping utility layers (UI, HandCamera, BuildQuad, DroppedItem, TransparentFX, IgnoreRaycast).
    ///   5) Wide-hysteresis far-range Soft->Hard PCF & resolution tiering + throttled 4 Hz / 0.5m scheduling.
    /// </summary>
    public sealed partial class ShadowBudgetManager
    {
        private sealed class TrackedLight
        {
            public Light Light;
            public LightShadows OriginalShadows;
            public float OriginalBias;
            public float OriginalNormalBias;
            public float OriginalNearPlane;
            public float OriginalStrength;
            public LightShadowResolution OriginalResolution;
            public int OriginalCullingMask;
            public bool IsSingularity;
            public bool IsRaftLight;
            public bool HasVolumetricLight;
            public bool IsManaged;
            public bool GameWantsEnabled;
            public bool IsCachedHandedOff;

            // Hysteresis & smooth crossfade state (prevents ping-ponging & pop transitions)
            public bool IsActiveShadow;
            public bool SelectedForShadow;
            public bool EligibleForCache;
            public bool WantsCacheCapOverflow;
            public bool IsRealtimeTier;
            public float CacheBlendWeight; // 0 = 100% native real-time, 0..1 = linear crossfade, 1 = 100% cached (0 Pass)
            public float TargetShadowStrength;
            public float LastSurfaceDist;
            public float HoldUntilTime;
            public float RealtimeHoldUntilTime;
            public float TempRealtimeUntilTime; // Temporary smooth real-time shadow while a nearby door/chest/sail animates!
            public bool FarHardTierActive;
            public bool FarLowResTierActive;

            // Cached last-applied values to avoid dirtying Unity native Light properties every frame
            public LightShadows AppliedShadows;
            public float AppliedStrength;
            public float AppliedBias;
            public float AppliedNormalBias;
            public float AppliedNearPlane;
            public LightShadowResolution AppliedResolution;
            public int AppliedCullingMask;
            public bool HasAppliedState;
        }

        private struct Candidate
        {
            public TrackedLight Entry;
            public float CenterDist;
            public float SurfaceDist;
            public float Score;
            public bool PriorityRealtime;
        }

        private struct ScaledLightBackup
        {
            public Light Light;
            public float OriginalIntensity;
        }

        private sealed class TrackedRenderer
        {
            public Renderer Renderer;
            public ShadowCastingMode OriginalMode;
            public bool IsClutterCulled;
        }

        private const float DistanceExitHysteresis = 8.0f;
        private const float ActiveScoreStickiness = 1.40f;
        private const float MinShadowHoldSeconds = 1.50f;
        private const float FarFilterHysteresis = 4.0f;
        private const float FarResExtraDistance = 4.0f;
        private const float FarResHysteresis = 5.0f;
        private const float ScheduleIntervalSeconds = 0.25f;
        private const float ScheduleMoveThresholdSq = 0.50f * 0.50f;

        private readonly ModConfig _cfg;
        private readonly RaftShadowProxyManager _proxy = new RaftShadowProxyManager();
        private readonly CachedPointShadowManager _cachedShadows;
        private readonly Dictionary<int, TrackedLight> _lights = new Dictionary<int, TrackedLight>(128);
        private readonly List<int> _deadLightKeys = new List<int>(16);
        private readonly List<Candidate> _candidates = new List<Candidate>(64);
        private readonly List<TrackedLight> _blendingLights = new List<TrackedLight>(16);
        private readonly List<ScaledLightBackup> _tempScaledLights = new List<ScaledLightBackup>(16);
        private readonly List<Light> _blockLightScratch = new List<Light>(8);
        private readonly Collider[] _overlapBuf = new Collider[12];
        private Camera _activeMainCam;

        private readonly Dictionary<int, TrackedRenderer> _modifiedRenderers = new Dictionary<int, TrackedRenderer>(1024);
        private readonly HashSet<int> _processedBlockIds = new HashSet<int>();
        private readonly Queue<Block> _pendingBlocks = new Queue<Block>(256);
        private readonly List<MeshRenderer> _mrScratch = new List<MeshRenderer>(16);
        private readonly List<MeshRenderer> _opaqueMrScratch = new List<MeshRenderer>(16);

        private float _nextLightScanTime;
        private Vector3 _lastLightScanCamPos;
        private bool _hasInitialLightScan;
        private float _nextBlockScanTime;
        private float _nextScheduleTime;
        private Vector3 _lastScheduleCamPos;
        private bool _hasLastScheduleCamPos;
        private bool _scheduleDirty = true;
        private bool _wasEnabled = true;
        private bool _wasTwoSided = true;
        private bool _wasProxyCombined = true;
        private bool _wasClutterOpt = true;
        private bool _wasCachedShadowsOn = true;
        private bool _initialBlockScanRebaked;
        private int _handCameraLayer = -1;
        private int _uiLayer = 5;
        private int _excludeLightLayersMask;
        private bool _excludeMaskBuilt;

        // Live Telemetry
        public int TotalTrackedLights { get; private set; }
        public int VisibleLights { get; private set; }
        public int ShadowCastingLights { get; private set; }
        public int RealtimeShadowLights { get; private set; }
        public int TransitioningShadowLights { get; private set; }
        public int CachedShadowLights { get; private set; }
        public int ActiveShadowPasses { get; private set; }
        public int LastFrameBakedFaces { get { return _cachedShadows != null ? _cachedShadows.LastFrameBakedFaces : 0; } }
        public bool CachedShadowsAvailable { get { return _cachedShadows != null && _cachedShadows.IsAvailable; } }
        public int UpgradedRendererCount { get { return _modifiedRenderers.Count + _proxy.BakedRendererCount; } }
        public int ProxyBakedCount { get { return _proxy.BakedRendererCount; } }
        public int ProxyChunkCount { get { return _proxy.ActiveChunkCount; } }
        public int CulledClutterShadowCount { get; private set; }
        public float AdaptiveRealtimeRadiusScale { get; set; }
        public float AdaptivePcfMaxDistOverride
        {
            get { return _cachedShadows != null ? _cachedShadows.AdaptivePcfMaxDistOverride : -1f; }
            set { if (_cachedShadows != null) _cachedShadows.AdaptivePcfMaxDistOverride = value; }
        }

        public ShadowBudgetManager(ModConfig cfg)
        {
            _cfg = cfg;
            AdaptiveRealtimeRadiusScale = 1f;
            _cachedShadows = new CachedPointShadowManager(cfg);
            _cachedShadows.AdaptivePcfMaxDistOverride = -1f;
            _cachedShadows.SetBakeExcludedRenderersProvider(CollectBakeExcludedRenderers);
            _handCameraLayer = LayerMask.NameToLayer("HandCamera");
            _uiLayer = LayerMask.NameToLayer("UI");
            Camera.onPreCull += OnCameraPreCull;
            Camera.onPostRender += OnCameraPostRender;
        }

        private void CollectBakeExcludedRenderers(List<Renderer> outList)
        {
            foreach (var kv in _modifiedRenderers)
            {
                TrackedRenderer tr = kv.Value;
                if (tr != null && tr.IsClutterCulled && tr.Renderer != null)
                {
                    outList.Add(tr.Renderer);
                }
            }
        }

        public void MarkDirty()
        {
            _scheduleDirty = true;
        }

        public void InvalidateCachedShadowsNear(Vector3 worldPos, float extraRadius = 2.0f)
        {
            if (_cachedShadows != null) _cachedShadows.InvalidateNearWorldPoint(worldPos, extraRadius);
        }

        public void ScheduleDelayedInvalidateCachedShadowsNear(Vector3 worldPos, float extraRadius, float delaySeconds)
        {
            if (_cachedShadows != null) _cachedShadows.ScheduleDelayedInvalidateNear(worldPos, extraRadius, delaySeconds);
        }

        /// <summary>
        /// Temporarily promotes cached lights near an animating door/chest/locker/fridge/sail to smooth real-time shadows
        /// for `durationSeconds`, then automatically bakes the final pose cleanly and hands back to 0-Pass cache!
        /// </summary>
        public void PromoteRealtimeForAnimationNear(Vector3 worldPos, float extraRadius = 2.0f, float durationSeconds = 0.85f)
        {
            float until = Time.unscaledTime + Mathf.Max(0.25f, durationSeconds);
            bool anyPromoted = false;
            foreach (var kv in _lights)
            {
                TrackedLight entry = kv.Value;
                if (entry == null || entry.Light == null) continue;
                float r = entry.Light.range + extraRadius;
                if ((entry.Light.transform.position - worldPos).sqrMagnitude <= r * r)
                {
                    if (until > entry.TempRealtimeUntilTime)
                    {
                        entry.TempRealtimeUntilTime = until;
                    }
                    anyPromoted = true;
                }
            }
            if (anyPromoted)
            {
                _scheduleDirty = true;
            }
        }

        public void InvalidateAllCachedShadows()
        {
            if (_cachedShadows != null) _cachedShadows.InvalidateAll();
        }

        /// <summary>
        /// Exports up to `maxCount` nearest active Raft point lights (including 0-pass cached lights)
        /// into pre-allocated arrays for Froxel 3D volumetric fog point-light scattering (zero GC alloc).
        /// </summary>
        public int FillNearestActivePointLights(Vector3 camPos, Vector4[] posRangeOut, Vector4[] colorOut, int maxCount)
        {
            if (posRangeOut == null || colorOut == null || maxCount <= 0) return 0;
            int cap = Mathf.Min(maxCount, Mathf.Min(posRangeOut.Length, colorOut.Length));
            int count = 0;

            // Insertion-select nearest active point lights within 48m (cap <= 16 -> negligible cost)
            float[] bestDistSq = _froxelDistScratch;
            if (bestDistSq == null || bestDistSq.Length < cap)
            {
                bestDistSq = new float[cap];
                _froxelDistScratch = bestDistSq;
            }

            const float maxDistSq = 48f * 48f;
            foreach (var kv in _lights)
            {
                TrackedLight entry = kv.Value;
                if (entry == null || entry.Light == null) continue;
                Light l = entry.Light;
                if (l.type != LightType.Point) continue;

                bool active = entry.IsCachedHandedOff ? entry.GameWantsEnabled : (l.enabled && l.gameObject.activeInHierarchy);
                if (!active || l.intensity <= 0.02f || l.range <= 0.5f) continue;

                Vector3 lpos = l.transform.position;
                float dSq = (lpos - camPos).sqrMagnitude;
                if (dSq > maxDistSq) continue;

                // Match Raft's gamma->linear light intensity conversion
                Color linCol = (l.color * l.intensity).linear;
                Vector4 pr = new Vector4(lpos.x, lpos.y, lpos.z, l.range);
                Vector4 lc = new Vector4(linCol.r, linCol.g, linCol.b, 1f / Mathf.Max(l.range, 0.1f));

                if (count < cap)
                {
                    int idx = count++;
                    while (idx > 0 && dSq < bestDistSq[idx - 1])
                    {
                        bestDistSq[idx] = bestDistSq[idx - 1];
                        posRangeOut[idx] = posRangeOut[idx - 1];
                        colorOut[idx] = colorOut[idx - 1];
                        idx--;
                    }
                    bestDistSq[idx] = dSq;
                    posRangeOut[idx] = pr;
                    colorOut[idx] = lc;
                }
                else if (dSq < bestDistSq[cap - 1])
                {
                    int idx = cap - 1;
                    while (idx > 0 && dSq < bestDistSq[idx - 1])
                    {
                        bestDistSq[idx] = bestDistSq[idx - 1];
                        posRangeOut[idx] = posRangeOut[idx - 1];
                        colorOut[idx] = colorOut[idx - 1];
                        idx--;
                    }
                    bestDistSq[idx] = dSq;
                    posRangeOut[idx] = pr;
                    colorOut[idx] = lc;
                }
            }

            return count;
        }
        private float[] _froxelDistScratch;

        public bool ShouldSuppressNativeLightEnable(Light light)
        {
            if (light == null) return false;
            TrackedLight entry;
            if (_lights.TryGetValue(light.GetInstanceID(), out entry) && entry.IsCachedHandedOff)
            {
                entry.GameWantsEnabled = true;
                return true;
            }
            return false;
        }

        public void OnGameSetLightActive(Light light, bool value)
        {
            if (light == null) return;
            int id = light.GetInstanceID();
            if (!_lights.ContainsKey(id))
            {
                RegisterLight(light, true);
            }
            TrackedLight entry;
            if (_lights.TryGetValue(id, out entry))
            {
                entry.GameWantsEnabled = value;
                if (entry.IsCachedHandedOff)
                {
                    if (!value)
                    {
                        _cachedShadows.ReleaseLight(light);
                        entry.IsCachedHandedOff = false;
                        entry.CacheBlendWeight = 0f;
                        light.enabled = false;
                    }
                    else
                    {
                        // Keep native light disabled while cached renderer handles it, mark schedule dirty to refresh
                        light.enabled = false;
                    }
                }
                _scheduleDirty = true;
            }
        }

        public void OnSceneLoaded()
        {
            RestoreTempScaledLights();
            _blendingLights.Clear();
            _activeMainCam = null;
            _proxy.OnSceneLoaded();
            if (_cachedShadows != null) _cachedShadows.OnSceneLoaded();
            _lights.Clear();
            _modifiedRenderers.Clear();
            _processedBlockIds.Clear();
            _pendingBlocks.Clear();
            CulledClutterShadowCount = 0;
            ActiveShadowPasses = 0;
            RealtimeShadowLights = 0;
            TransitioningShadowLights = 0;
            CachedShadowLights = 0;
            _nextLightScanTime = Time.unscaledTime + 0.5f;
            _hasInitialLightScan = false;
            _nextBlockScanTime = Time.unscaledTime + 0.8f;
            _nextScheduleTime = 0f;
            _hasLastScheduleCamPos = false;
            _scheduleDirty = true;
            _initialBlockScanRebaked = false;
        }

        public void Dispose()
        {
            Camera.onPreCull -= OnCameraPreCull;
            Camera.onPostRender -= OnCameraPostRender;
            RestoreTempScaledLights();
            _blendingLights.Clear();
            _activeMainCam = null;
            RestoreAllLights();
            RestoreAllRenderers();
            _proxy.Dispose();
            if (_cachedShadows != null) _cachedShadows.Dispose();
        }

        public void RegisterLight(Light light, bool isSingularity = false)
        {
            if (light == null) return;
            if (light.type == LightType.Directional) return;
            if (ShouldIgnoreLight(light)) return;

            int id = light.GetInstanceID();
            if (_lights.ContainsKey(id)) return;

            bool singularity = isSingularity || light.GetComponent<LightSingularity>() != null;
            bool raftLight = singularity || IsLightOnRaft(light);
            bool hasVolumetric = light.GetComponent<VolumetricLight>() != null;

            _lights[id] = new TrackedLight
            {
                Light = light,
                OriginalShadows = light.shadows,
                OriginalBias = light.shadowBias,
                OriginalNormalBias = light.shadowNormalBias,
                OriginalNearPlane = light.shadowNearPlane,
                OriginalStrength = light.shadowStrength,
                OriginalResolution = light.shadowResolution,
                OriginalCullingMask = light.cullingMask,
                IsSingularity = singularity,
                IsRaftLight = raftLight,
                HasVolumetricLight = hasVolumetric,
                IsManaged = false,
                GameWantsEnabled = light.enabled,
                IsCachedHandedOff = false,
                IsActiveShadow = false,
                IsRealtimeTier = false,
                HoldUntilTime = 0f,
                RealtimeHoldUntilTime = 0f,
                FarHardTierActive = false,
                FarLowResTierActive = false
            };
            _scheduleDirty = true;
        }

        public void EnqueueBlock(Block block)
        {
            if (block == null) return;
            int bid = block.GetInstanceID();
            if (_processedBlockIds.Add(bid))
            {
                _pendingBlocks.Enqueue(block);
            }
            // Immediately register any non-singularity lights inside newly placed blocks (candles, lamps, etc.)
            _blockLightScratch.Clear();
            block.GetComponentsInChildren<Light>(true, _blockLightScratch);
            for (int i = 0; i < _blockLightScratch.Count; i++)
            {
                RegisterLight(_blockLightScratch[i], false);
            }
            if (_cachedShadows != null)
            {
                _cachedShadows.InvalidateNearWorldPoint(block.transform.position, 2.5f);
            }
        }

        public void OnBlockRemoved(Block block)
        {
            if (block != null)
            {
                _processedBlockIds.Remove(block.GetInstanceID());
                _proxy.NotifyBlockRemoved(block);
                if (_cachedShadows != null)
                {
                    _cachedShadows.InvalidateNearWorldPoint(block.transform.position, 2.5f);
                }
            }
        }

        public void NudgeSingularityAwayFromWalls(LightSingularity singularity)
        {
            if (!_cfg.EnableLightLeakFix.Value || !_cfg.PreventSingularityWallClip.Value) return;
            if (singularity == null || singularity.LightComponent == null) return;

            Transform tr = singularity.transform;
            Vector3 pos = tr.position;
            int mask = LayerMasks.MASK_Block;
            const float checkRadius = 0.15f;
            const float targetClearance = 0.165f;
            int hitCount = Physics.OverlapSphereNonAlloc(pos, checkRadius, _overlapBuf, mask, QueryTriggerInteraction.Ignore);
            if (hitCount <= 0) return;

            Vector3 push = Vector3.zero;
            for (int i = 0; i < hitCount; i++)
            {
                Collider col = _overlapBuf[i];
                if (col == null) continue;

                // Only nudge away from solid structural walls/floors, never from lantern housings or small furniture
                Block b = col.GetComponentInParent<Block>();
                if (b != null && !IsStructuralEnclosureBlock(b)) continue;

                Vector3 closest = col.ClosestPoint(pos);
                Vector3 delta = pos - closest;
                float dist = delta.magnitude;
                if (dist > 0.0001f && dist < checkRadius)
                {
                    push += (delta / dist) * (targetClearance - dist);
                }
            }

            if (push.sqrMagnitude > 0.00001f)
            {
                if (push.magnitude > 0.22f) push = push.normalized * 0.22f;
                tr.position = pos + push;
            }
        }

        public void Tick(Camera cam)
        {
            RestoreTempScaledLights();
            _activeMainCam = cam;
            float now = Time.unscaledTime;
            float dt = Mathf.Clamp(Time.unscaledDeltaTime, 0.0001f, 0.1f);

            // Handle master toggle off -> cleanly restore original light & renderer states
            bool enabled = _cfg.EnableLightLeakFix.Value;
            if (!enabled)
            {
                if (_wasEnabled)
                {
                    RestoreAllLights();
                    _wasEnabled = false;
                }
            }
            else if (!_wasEnabled)
            {
                _wasEnabled = true;
                _scheduleDirty = true;
            }

            bool twoSided = enabled && _cfg.ForceTwoSidedStructuralShadows.Value;
            bool combineProxy = twoSided && _cfg.CombineRaftShadowMeshes.Value;
            bool clutterOpt = enabled && _cfg.OptimizeSmallPropShadows.Value;

            // If any block-shadow optimization toggle changed, restore & re-scan cleanly
            if (twoSided != _wasTwoSided || combineProxy != _wasProxyCombined || clutterOpt != _wasClutterOpt)
            {
                RestoreAllRenderers();
                _wasTwoSided = twoSided;
                _wasProxyCombined = combineProxy;
                _wasClutterOpt = clutterOpt;
                _nextBlockScanTime = 0f;
            }

            if (twoSided || clutterOpt)
            {
                if (_pendingBlocks.Count > 0)
                {
                    ProcessPendingBlocks(64, twoSided, combineProxy, clutterOpt);
                    if (_pendingBlocks.Count == 0 && !_initialBlockScanRebaked && _processedBlockIds.Count > 0)
                    {
                        _initialBlockScanRebaked = true;
                        if (_cachedShadows != null) _cachedShadows.InvalidateAll();
                    }
                }
                else if (now >= _nextBlockScanTime)
                {
                    // Event-driven OnBlockIsCreated handles new blocks immediately; slow safety sweep catches any missed blocks
                    _nextBlockScanTime = now + 20.0f;
                    ScanPlacedBlocks();
                }

                if (combineProxy)
                {
                    _proxy.Tick(now);
                }
            }

            if (!enabled || cam == null)
            {
                _blendingLights.Clear();
                ShadowCastingLights = 0;
                RealtimeShadowLights = 0;
                TransitioningShadowLights = 0;
                CachedShadowLights = 0;
                ActiveShadowPasses = 0;
                VisibleLights = 0;
                TotalTrackedLights = _lights.Count;
                if (_cachedShadows != null) _cachedShadows.RenderAndCommit(null);
                return;
            }

            bool cachedOn = _cfg.EnableCachedShadowMaps.Value;
            if (cachedOn)
            {
                _cachedShadows.EnsureInitialized();
            }
            if (cachedOn != _wasCachedShadowsOn)
            {
                _wasCachedShadowsOn = cachedOn;
                if (!cachedOn)
                {
                    _blendingLights.Clear();
                    // Cleanly restore any lights currently handed off to cache
                    foreach (var kv in _lights)
                    {
                        TrackedLight e = kv.Value;
                        e.CacheBlendWeight = 0f;
                        if (e.Light != null)
                        {
                            _cachedShadows.ReleaseLight(e.Light);
                            if (e.IsCachedHandedOff)
                            {
                                e.Light.enabled = e.GameWantsEnabled;
                                e.IsCachedHandedOff = false;
                                e.HasAppliedState = false;
                            }
                        }
                    }
                }
                _scheduleDirty = true;
            }

            // Event-driven & island-arrival light discovery (eliminates periodic 8s FindObjectsOfType<Light>() stutter!)
            // Raft LightSingularities and placed block lights register instantaneously via Harmony hooks.
            Vector3 camPos = cam.transform.position;
            bool needLightScan = (!_hasInitialLightScan && now >= _nextLightScanTime) ||
                                 (_hasInitialLightScan && now >= _nextLightScanTime && (camPos - _lastLightScanCamPos).sqrMagnitude > (90f * 90f));
            if (needLightScan)
            {
                _hasInitialLightScan = true;
                _lastLightScanCamPos = camPos;
                _nextLightScanTime = now + 5.0f;
                ScanSceneLights();
            }

            // Throttled 4 Hz / 0.5m movement scheduling for budget selection & eligibility
            bool movedEnough = !_hasLastScheduleCamPos || (camPos - _lastScheduleCamPos).sqrMagnitude >= ScheduleMoveThresholdSq;
            if (_scheduleDirty || movedEnough || now >= _nextScheduleTime)
            {
                _scheduleDirty = false;
                _lastScheduleCamPos = camPos;
                _hasLastScheduleCamPos = true;
                _nextScheduleTime = now + ScheduleIntervalSeconds;
                ScheduleShadows(cam, camPos, now);
            }

            // Per-frame silky smooth radius-based Real-Time <-> Cached Shadow Cubemap crossfade (updates at full FPS!)
            UpdateSmoothTransitions(cam, camPos, now, dt);

            // Bake dirty cubemap faces (0 faces/frame in steady state!) and update CameraEvent.AfterLighting CommandBuffer
            _cachedShadows.RenderAndCommit(cam);
            if (_cachedShadows.JustCompletedWarmup)
            {
                _scheduleDirty = true;
            }
        }

        private bool ShouldIgnoreLight(Light light)
        {
            int layer = light.gameObject.layer;
            if (layer == _uiLayer || (_handCameraLayer >= 0 && layer == _handCameraLayer))
                return true;

            // Skip PlayerEnvironmentLightManager fill light (attached near player camera)
            if (light.GetComponentInParent<PlayerEnvironmentLightManager>() != null)
                return true;

            return false;
        }

        private static bool IsLightOnRaft(Light light)
        {
            if (light == null) return false;
            Transform t = light.transform;

            GameManager gm = SingletonGeneric<GameManager>.Singleton;
            if (gm != null && gm.lockedPivot != null && t.IsChildOf(gm.lockedPivot))
                return true;

            Raft raft = ComponentManager<Raft>.Value;
            if (raft != null && t.IsChildOf(raft.transform))
                return true;

            if (light.GetComponentInParent<Block>() != null)
                return true;

            return false;
        }

        private int GetExcludeLightLayersMask()
        {
            if (_excludeMaskBuilt) return _excludeLightLayersMask;

            int exclude = (1 << 1) | (1 << 2) | (1 << 5); // TransparentFX, IgnoreRaycast, UI
            exclude |= LayerMasks.MASK_BuildQuad | LayerMasks.MASK_DroppedItem | LayerMasks.MASK_TransparentFX;
            if (_handCameraLayer >= 0) exclude |= (1 << _handCameraLayer);

            _excludeLightLayersMask = exclude;
            _excludeMaskBuilt = true;
            return _excludeLightLayersMask;
        }

        private void ScanSceneLights()
        {
            Light[] allLights = UnityEngine.Object.FindObjectsOfType<Light>();
            for (int i = 0; i < allLights.Length; i++)
            {
                Light l = allLights[i];
                if (l != null && l.type != LightType.Directional)
                {
                    RegisterLight(l, false);
                }
            }
        }

    }
}
