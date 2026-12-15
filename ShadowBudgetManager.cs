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
    public sealed class ShadowBudgetManager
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

        public ShadowBudgetManager(ModConfig cfg)
        {
            _cfg = cfg;
            _cachedShadows = new CachedPointShadowManager(cfg);
            _cachedShadows.SetBakeExcludedRenderersProvider(CollectBakeExcludedRenderers);
            _handCameraLayer = LayerMask.NameToLayer("HandCamera");
            _uiLayer = LayerMask.NameToLayer("UI");
            Camera.onPreCull += OnCameraPreCull;
            Camera.onPostRender += OnCameraPostRender;
        }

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

            // Periodic amortized light discovery (every 8s; raft LightSingularities register immediately via Harmony hook)
            if (now >= _nextLightScanTime)
            {
                _nextLightScanTime = now + 8.0f;
                ScanSceneLights();
            }

            // Throttled 4 Hz / 0.5m movement scheduling for budget selection & eligibility
            Vector3 camPos = cam.transform.position;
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

        private void ScanPlacedBlocks()
        {
            List<Block> blocks = BlockCreator.GetPlacedBlocks();
            if (blocks == null) return;
            for (int i = 0; i < blocks.Count; i++)
            {
                Block b = blocks[i];
                if (b != null && _processedBlockIds.Add(b.GetInstanceID()))
                {
                    _pendingBlocks.Enqueue(b);
                }
            }
        }

        private void ProcessPendingBlocks(int maxPerFrame, bool twoSided, bool combineProxy, bool clutterOpt)
        {
            int processed = 0;
            while (_pendingBlocks.Count > 0 && processed < maxPerFrame)
            {
                Block block = _pendingBlocks.Dequeue();
                if (block == null) continue;
                processed++;

                // Ensure any non-singularity lights on placed blocks (candles, campfires, etc.) are tracked immediately
                _blockLightScratch.Clear();
                block.GetComponentsInChildren<Light>(true, _blockLightScratch);
                for (int li = 0; li < _blockLightScratch.Count; li++)
                {
                    RegisterLight(_blockLightScratch[li], false);
                }

                bool isStructural = IsStructuralEnclosureBlock(block);
                if (isStructural)
                {
                    if (!twoSided) continue;
                    bool canCombineStatic = combineProxy && !IsDynamicOrAnimatedBlock(block);

                    _mrScratch.Clear();
                    _opaqueMrScratch.Clear();
                    block.GetComponentsInChildren<MeshRenderer>(false, _mrScratch);
                    for (int i = 0; i < _mrScratch.Count; i++)
                    {
                        MeshRenderer mr = _mrScratch[i];
                        if (mr == null) continue;
                        if (_modifiedRenderers.ContainsKey(mr.GetInstanceID())) continue;
                        if (!ShouldBeTwoSidedShadowCaster(mr)) continue;

                        ShadowCastingMode mode = mr.shadowCastingMode;
                        if (mode == ShadowCastingMode.ShadowsOnly || mode == ShadowCastingMode.Off)
                            continue;

                        _opaqueMrScratch.Add(mr);
                    }

                    if (_opaqueMrScratch.Count == 0) continue;

                    // Prefer combining static structural walls/floors/foundations/roofs into 12m x 12m ShadowsOnly proxy chunks
                    if (canCombineStatic && _proxy.TryRegisterStructuralBlock(block, _opaqueMrScratch))
                    {
                        continue;
                    }

                    for (int i = 0; i < _opaqueMrScratch.Count; i++)
                    {
                        MeshRenderer mr = _opaqueMrScratch[i];
                        ShadowCastingMode mode = mr.shadowCastingMode;
                        if (mode == ShadowCastingMode.TwoSided) continue;

                        _modifiedRenderers[mr.GetInstanceID()] = new TrackedRenderer
                        {
                            Renderer = mr,
                            OriginalMode = mode,
                            IsClutterCulled = false
                        };
                        mr.shadowCastingMode = ShadowCastingMode.TwoSided;
                    }
                }
                else if (clutterOpt && IsSmallClutterOrLightFixtureBlock(block))
                {
                    // CPU Shadow-Pass Draw-Call Optimization:
                    // Disable shadow casting on tiny clutter (pipes, crops, rugs, paintings, mugs, wires, lamps)
                    // so they aren't submitted 50+ times/frame into point-light cubemap shadow passes.
                    bool isLightFixture = block.GetComponentInChildren<LightSingularityExternal>(true) != null ||
                                          block.GetComponentInChildren<Light>(true) != null;
                    _mrScratch.Clear();
                    block.GetComponentsInChildren<MeshRenderer>(false, _mrScratch);
                    for (int i = 0; i < _mrScratch.Count; i++)
                    {
                        MeshRenderer mr = _mrScratch[i];
                        if (mr == null) continue;
                        int id = mr.GetInstanceID();
                        if (_modifiedRenderers.ContainsKey(id)) continue;

                        ShadowCastingMode mode = mr.shadowCastingMode;
                        // For light fixtures (lanterns/lamps/torches), ALWAYS record even if already ShadowCastingMode.Off,
                        // so CachedPointShadowManager excludes their housing/glass during Camera.RenderWithShader bakes!
                        if (mode == ShadowCastingMode.Off && !isLightFixture) continue;

                        // Safety size check: never strip shadows from unexpectedly large meshes (> 0.85m) unless always clutter
                        if (!IsAlwaysClutterBlock(block) && mr.bounds.size.magnitude > 0.85f)
                            continue;

                        _modifiedRenderers[id] = new TrackedRenderer
                        {
                            Renderer = mr,
                            OriginalMode = mode,
                            IsClutterCulled = true
                        };
                        if (mode != ShadowCastingMode.Off)
                        {
                            mr.shadowCastingMode = ShadowCastingMode.Off;
                            CulledClutterShadowCount++;
                        }
                    }
                    // If a light fixture/lantern housing was just clutter-culled after initial bake, rebake nearby cached lights
                    if (_cachedShadows != null && isLightFixture)
                    {
                        _cachedShadows.InvalidateNearWorldPoint(block.transform.position, 2.0f);
                    }
                }
            }
        }

        private static bool IsDynamicOrAnimatedBlock(Block block)
        {
            if (block == null) return true;
            if (block.GetComponentInChildren<Animator>(true) != null) return true;

            if (block.buildableItem != null)
            {
                string uname = block.buildableItem.UniqueName;
                if (!string.IsNullOrEmpty(uname))
                {
                    if (uname.IndexOf("Door", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Gate", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Drawbridge", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Hatch", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Shutter", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Curtain", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool IsAlwaysClutterBlock(Block block)
        {
            if (block == null) return false;
            if (block.dpsType == DPS.Pipe) return true;
            if (block.GetComponentInChildren<LightSingularityExternal>(true) != null ||
                block.GetComponentInChildren<Light>(true) != null)
                return true;

            if (block.buildableItem != null)
            {
                string uname = block.buildableItem.UniqueName;
                if (!string.IsNullOrEmpty(uname))
                {
                    if (uname.IndexOf("Pipe", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Lantern", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Torch", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Lamp", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Candle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Rug", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Carpet", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Painting", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Picture", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Sign", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Calendar", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Clock", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Mug", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Cup", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Plate", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Flower", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Plant", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Crop", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Grass", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Wire", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Cable", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Battery", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Switch", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("CollectionNet", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Trophy", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Tiki", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("StringLight", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool IsSmallClutterOrLightFixtureBlock(Block block)
        {
            if (IsAlwaysClutterBlock(block)) return true;

            // Never strip shadows from storage chests/lockers/fridges (even small lid submeshes!)
            if (block != null && block.GetComponentInChildren<Storage_Small>(true) != null)
                return false;

            // Any Placeable item is eligible if its individual mesh bounds are small (< 0.85m checked per MeshRenderer)
            if (block.buildableItem != null &&
                block.buildableItem.settings_buildable != null &&
                block.buildableItem.settings_buildable.Placeable)
            {
                return true;
            }
            return false;
        }

        /// <summary>
        /// Returns true only for architectural enclosure blocks (walls, floors, foundations, ceilings, roofs, doors,
        /// stairs, ramps) that actually need TwoSided shadow casting to seal thin-wall light leaks.
        /// Explicitly excludes furniture, decorations, pipes, railings, and ALL light-emitting blocks.
        /// </summary>
        private static bool IsStructuralEnclosureBlock(Block block)
        {
            if (block == null) return false;

            // Never force TwoSided on a light fixture's own housing/cage (prevents light display removal via self-shadowing!)
            if (block.GetComponentInChildren<LightSingularityExternal>(true) != null ||
                block.GetComponentInChildren<Light>(true) != null)
            {
                return false;
            }

            if (block.dpsType == DPS.Pipe)
                return false;

            if (block.buildableItem != null)
            {
                if (block.buildableItem.settings_buildable != null &&
                    block.buildableItem.settings_buildable.Placeable)
                {
                    return false;
                }

                string uname = block.buildableItem.UniqueName;
                if (!string.IsNullOrEmpty(uname))
                {
                    if (uname.IndexOf("Pillar", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Fence", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Railing", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Ladder", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("CollectionNet", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Lantern", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Torch", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Lamp", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Candle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Sign", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Flag", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        private static bool ShouldBeTwoSidedShadowCaster(MeshRenderer mr)
        {
            Material mat = mr.sharedMaterial;
            if (mat == null) return false;

            // Skip transparent / glass / cutout foliage / particles so windows let light through
            if (mat.renderQueue >= 2450) return false;

            string shaderName = mat.shader != null ? mat.shader.name : string.Empty;
            if (shaderName.IndexOf("Transparent", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("Glass", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("Water", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("Particle", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            return true;
        }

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
            float rtRadius = canUseCache ? Mathf.Clamp(_cfg.RealtimeShadowRadius.Value, 0f, 35f) : 9999f;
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

            float rtRadius = canUseCache ? Mathf.Clamp(_cfg.RealtimeShadowRadius.Value, 0f, 35f) : 9999f;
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

        public void RestoreAllRenderers()
        {
            _proxy.RestoreAndClear();
            foreach (var kv in _modifiedRenderers)
            {
                TrackedRenderer tr = kv.Value;
                if (tr.Renderer != null)
                {
                    tr.Renderer.shadowCastingMode = tr.OriginalMode;
                }
            }
            _modifiedRenderers.Clear();
            _processedBlockIds.Clear();
            _pendingBlocks.Clear();
            CulledClutterShadowCount = 0;
        }
    }
}
