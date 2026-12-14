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

            // Hysteresis state (prevents ping-ponging & resolution/filter flicker)
            public bool IsActiveShadow;
            public float HoldUntilTime;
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
            public float SurfaceDist;
            public float Score;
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
        private readonly Dictionary<int, TrackedLight> _lights = new Dictionary<int, TrackedLight>(128);
        private readonly List<int> _deadLightKeys = new List<int>(16);
        private readonly List<Candidate> _candidates = new List<Candidate>(64);
        private readonly Collider[] _overlapBuf = new Collider[12];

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
        private int _handCameraLayer = -1;
        private int _uiLayer = 5;
        private int _excludeLightLayersMask;
        private bool _excludeMaskBuilt;

        // Live Telemetry
        public int TotalTrackedLights { get; private set; }
        public int VisibleLights { get; private set; }
        public int ShadowCastingLights { get; private set; }
        public int ActiveShadowPasses { get; private set; }
        public int UpgradedRendererCount { get { return _modifiedRenderers.Count + _proxy.BakedRendererCount; } }
        public int ProxyBakedCount { get { return _proxy.BakedRendererCount; } }
        public int ProxyChunkCount { get { return _proxy.ActiveChunkCount; } }
        public int CulledClutterShadowCount { get; private set; }

        public ShadowBudgetManager(ModConfig cfg)
        {
            _cfg = cfg;
            _handCameraLayer = LayerMask.NameToLayer("HandCamera");
            _uiLayer = LayerMask.NameToLayer("UI");
        }

        public void MarkDirty()
        {
            _scheduleDirty = true;
        }

        public void OnSceneLoaded()
        {
            _proxy.OnSceneLoaded();
            _lights.Clear();
            _modifiedRenderers.Clear();
            _processedBlockIds.Clear();
            _pendingBlocks.Clear();
            CulledClutterShadowCount = 0;
            ActiveShadowPasses = 0;
            _nextLightScanTime = Time.unscaledTime + 0.5f;
            _nextBlockScanTime = Time.unscaledTime + 0.8f;
            _nextScheduleTime = 0f;
            _hasLastScheduleCamPos = false;
            _scheduleDirty = true;
        }

        public void Dispose()
        {
            RestoreAllLights();
            RestoreAllRenderers();
            _proxy.Dispose();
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
                IsActiveShadow = false,
                HoldUntilTime = 0f,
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
        }

        public void OnBlockRemoved(Block block)
        {
            if (block != null)
            {
                _processedBlockIds.Remove(block.GetInstanceID());
                _proxy.NotifyBlockRemoved(block);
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
            float now = Time.unscaledTime;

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
                ShadowCastingLights = 0;
                ActiveShadowPasses = 0;
                VisibleLights = 0;
                TotalTrackedLights = _lights.Count;
                return;
            }

            // Periodic amortized light discovery (every 8s; raft LightSingularities register immediately via Harmony hook)
            if (now >= _nextLightScanTime)
            {
                _nextLightScanTime = now + 8.0f;
                ScanSceneLights();
            }

            // Throttled 4 Hz / 0.5m movement scheduling (zero per-frame frustum or property churn!)
            Vector3 camPos = cam.transform.position;
            bool movedEnough = !_hasLastScheduleCamPos || (camPos - _lastScheduleCamPos).sqrMagnitude >= ScheduleMoveThresholdSq;
            if (_scheduleDirty || movedEnough || now >= _nextScheduleTime)
            {
                _scheduleDirty = false;
                _lastScheduleCamPos = camPos;
                _hasLastScheduleCamPos = true;
                _nextScheduleTime = now + ScheduleIntervalSeconds;
                ScheduleShadows(camPos, now);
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
                    _mrScratch.Clear();
                    block.GetComponentsInChildren<MeshRenderer>(false, _mrScratch);
                    for (int i = 0; i < _mrScratch.Count; i++)
                    {
                        MeshRenderer mr = _mrScratch[i];
                        if (mr == null) continue;
                        int id = mr.GetInstanceID();
                        if (_modifiedRenderers.ContainsKey(id)) continue;

                        ShadowCastingMode mode = mr.shadowCastingMode;
                        if (mode == ShadowCastingMode.Off) continue;

                        // Safety size check: never strip shadows from unexpectedly large meshes (> 1.4m) unless it's a pipe/crop/lamp/rug/net
                        if (!IsAlwaysClutterBlock(block) && mr.bounds.size.magnitude > 0.85f)
                            continue;

                        _modifiedRenderers[id] = new TrackedRenderer
                        {
                            Renderer = mr,
                            OriginalMode = mode,
                            IsClutterCulled = true
                        };
                        mr.shadowCastingMode = ShadowCastingMode.Off;
                        CulledClutterShadowCount++;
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

        private void ScheduleShadows(Vector3 camPos, float now)
        {
            if (_lights.Count == 0)
            {
                TotalTrackedLights = 0;
                VisibleLights = 0;
                ShadowCastingLights = 0;
                ActiveShadowPasses = 0;
                return;
            }

            float maxDist = Mathf.Max(15f, _cfg.ShadowMaxDistance.Value);
            float exitDist = maxDist + DistanceExitHysteresis;
            int budget = Mathf.Clamp(_cfg.MaxShadowPointLights.Value, 0, 32);
            bool raftOnly = _cfg.RaftLightsOnly.Value;
            bool useSoft = _cfg.UseSoftPointShadows.Value;
            LightShadowResolution nearRes = _cfg.PointShadowResolutionNear.Value;
            bool farOpt = _cfg.EnableFarShadowOptimization.Value;
            float farOptDist = Mathf.Clamp(_cfg.FarShadowOptDistance.Value, 8f, 50f);
            float bias = _cfg.PointShadowBias.Value;
            float normalBias = _cfg.PointShadowNormalBias.Value;
            float nearPlane = _cfg.PointShadowNearPlane.Value;
            int excludeMask = GetExcludeLightLayersMask();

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

                if (!l.enabled || !l.gameObject.activeInHierarchy || l.intensity <= 0.01f || l.range <= 0.1f)
                {
                    DisableShadowImmediate(entry);
                    continue;
                }

                Vector3 lightPos = l.transform.position;
                float dist = Vector3.Distance(lightPos, camPos);
                // Distance to the edge of the light's illuminated sphere (0 when player stands inside the light's radius!)
                float surfaceDist = Mathf.Max(0f, dist - l.range);

                float allowedDist = entry.IsActiveShadow ? exitDist : maxDist;
                if (surfaceDist > allowedDist)
                {
                    DisableShadowImmediate(entry);
                    continue;
                }

                inRangeCount++;

                // Pure spatial priority (ZERO camera-forward bias so turning your head NEVER shuffles shadows!)
                float importance = Mathf.Clamp(l.intensity, 0.25f, 8f) * Mathf.Sqrt(Mathf.Clamp(l.range, 1f, 30f));
                if (entry.IsRaftLight) importance *= 1.5f;
                float score = importance / (1f + surfaceDist * 0.25f);

                // Strong hysteresis for already-active shadow lights prevents ping-pong churn when walking
                if (entry.IsActiveShadow)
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
                    SurfaceDist = surfaceDist,
                    Score = score
                });
            }

            // Clean up destroyed lights
            for (int i = 0; i < _deadLightKeys.Count; i++)
            {
                _lights.Remove(_deadLightKeys[i]);
            }

            // Partial selection sort for top `budget` candidates (zero allocation)
            int count = _candidates.Count;
            int selectCount = Mathf.Min(budget, count);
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

            // Apply rock-solid full-strength shadows for top `selectCount` lights
            int activeShadows = 0;
            int activePasses = 0;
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

                // Artifact-free far-distance optimizations (wide hysteresis deadbands, zero light-leaks!)
                LightShadows targetShadowType;
                if (!useSoft)
                {
                    entry.FarHardTierActive = false;
                    targetShadowType = LightShadows.Hard;
                }
                else if (farOpt)
                {
                    if (!entry.FarHardTierActive && c.SurfaceDist > farOptDist)
                        entry.FarHardTierActive = true;
                    else if (entry.FarHardTierActive && c.SurfaceDist < farOptDist - FarFilterHysteresis)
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
                    if (!entry.FarLowResTierActive && c.SurfaceDist > resDropDist)
                        entry.FarLowResTierActive = true;
                    else if (entry.FarLowResTierActive && c.SurfaceDist < resDropDist - FarResHysteresis)
                        entry.FarLowResTierActive = false;

                    targetRes = entry.FarLowResTierActive ? LightShadowResolution.Low : nearRes;
                }
                else
                {
                    entry.FarLowResTierActive = false;
                    targetRes = nearRes;
                }

                // Always keep FULL shadow strength (never fade shadows to 0 while the light stays on!)
                float targetStrength = Mathf.Max(0.95f, entry.OriginalStrength);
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
                activeShadows++;
                activePasses += (l.type == LightType.Point ? 6 : 1);
            }

            // Release shadows cleanly for lights beyond budget
            for (int i = selectCount; i < count; i++)
            {
                DisableShadowImmediate(_candidates[i].Entry);
            }

            TotalTrackedLights = _lights.Count;
            VisibleLights = inRangeCount;
            ShadowCastingLights = activeShadows;
            ActiveShadowPasses = activePasses;
        }

        private static void DisableShadowImmediate(TrackedLight entry)
        {
            if (entry.IsManaged && entry.Light != null)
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
            entry.IsActiveShadow = false;
            entry.HoldUntilTime = 0f;
            entry.FarHardTierActive = false;
            entry.FarLowResTierActive = false;
            entry.AppliedStrength = 0f;
            entry.HasAppliedState = false;
        }

        public void RestoreAllLights()
        {
            foreach (var kv in _lights)
            {
                TrackedLight entry = kv.Value;
                if (entry.Light == null || !entry.IsManaged) continue;
                entry.Light.shadows = entry.OriginalShadows;
                entry.Light.shadowBias = entry.OriginalBias;
                entry.Light.shadowNormalBias = entry.OriginalNormalBias;
                entry.Light.shadowNearPlane = entry.OriginalNearPlane;
                entry.Light.shadowStrength = entry.OriginalStrength;
                entry.Light.shadowResolution = entry.OriginalResolution;
                entry.Light.cullingMask = entry.OriginalCullingMask;
                entry.IsManaged = false;
                entry.IsActiveShadow = false;
                entry.HoldUntilTime = 0f;
                entry.FarHardTierActive = false;
                entry.FarLowResTierActive = false;
                entry.HasAppliedState = false;
            }
            ActiveShadowPasses = 0;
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
