using System;
using System.Collections.Generic;
using System.Reflection;
using UltimateWater;
using UnityEngine;
using UnityEngine.Rendering;

namespace RaftAAALighting
{
    /// <summary>
    /// Safe, non-destructive runtime optimizations for vanilla Raft's Unity 2021 DX11 engine.
    /// Runs even in the optimized "Vanilla" preset (and all AAA presets) to help 2K 144Hz laptops
    /// maintain high FPS on mega-rafts and story islands (Tangaroa, Balboa, Varuna Point):
    /// 1) UltimateWater FP16 FFT & horizon tessellation cap (50% less water VRAM bandwidth on 128-bit GPUs).
    /// 2) Main Camera spherical layerCullDistances (culls distant DroppedItem / Item / Particles on big islands).
    /// 3) Ocean/Island adaptive directional sun shadowDistance.
    /// 4) ReflectionProbeUpdater IndividualFaces time-slicing (eliminates cubemap rebake stutter spikes).
    /// 5) Idle Door & Storage_Small Animator hibernation (0.00ms when closed, wakes instantly on Open/Close)
    ///    + CullUpdateTransforms on off-screen animal/prop Animators.
    /// 6) GPU Instancing enablement on eligible opaque shared Raft materials (when MaterialRefinement is off).
    /// 7) Distant LightFlickering CPU throttling (> 20m away).
    /// </summary>
    public sealed class VanillaEngineTurboManager
    {
        private static readonly FieldInfo FieldWqsQualityLevels =
            typeof(WaterQualitySettings).GetField("_QualityLevels", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldWqsCurrentLevel =
            typeof(WaterQualitySettings).GetField("_CurrentQualityLevel", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldRpuProbe =
            typeof(ReflectionProbeUpdater).GetField("probe", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private sealed class WaterLevelBackup
        {
            public bool AllowHighPrecisionTextures;
            public int MaxSpectrumResolution;
            public float MaxTesselationFactor;
            public int MaxTesselatedVertexCount;
        }

        private sealed class TrackedHibernatedAnimator
        {
            public Animator Anim;
            public float WakeUntilTime;
            public bool Hibernated;
        }

        private sealed class TrackedCulledAnimator
        {
            public Animator Anim;
            public AnimatorCullingMode OrigMode;
        }

        private sealed class TrackedProbe
        {
            public ReflectionProbe Probe;
            public ReflectionProbeTimeSlicingMode OrigMode;
            public int OrigMask;
        }

        private readonly ModConfig _cfg;

        // Cached camera position for ultra-fast Harmony Prefix distance checks (LightFlickering)
        internal Vector3 CachedCamPos { get; private set; }
        internal bool HasCachedCamPos { get; private set; }

        // WaterQualitySettings backup
        private WaterLevelBackup[] _origWaterLevels;
        private bool _waterTurboApplied;

        // Main Camera layerCullDistances backup
        private Camera _cullCam;
        private float[] _origCamLayerCulls;
        private bool _origCamCullSpherical;
        private bool _camCullApplied;
        private float[] _turboLayerCulls;

        // Adaptive sun shadow distance
        private float _origShadowDistance;
        private bool _shadowDistCaptured;
        private float _nextShadowCheckTime;
        private float _targetShadowDist;

        // ReflectionProbe time-slicing
        private readonly List<TrackedProbe> _probes = new List<TrackedProbe>(8);

        // Animator hibernation (Door & Storage_Small) + off-screen culling
        private readonly Dictionary<int, TrackedHibernatedAnimator> _hibernatableAnims = new Dictionary<int, TrackedHibernatedAnimator>(256);
        private readonly List<int> _hibernatableKeys = new List<int>(256);
        private readonly List<TrackedCulledAnimator> _culledAnims = new List<TrackedCulledAnimator>(256);
        private readonly HashSet<int> _seenAnimIds = new HashSet<int>();
        private readonly List<Animator> _animScratch = new List<Animator>(8);

        // GPU Instancing backup (for Vanilla preset where MaterialRefinementManager is OFF)
        private readonly Dictionary<int, Material> _instancedMats = new Dictionary<int, Material>(128);
        private readonly List<Material> _matScratch = new List<Material>(4);

        private float _nextSceneScanTime;
        private Vector3 _lastScanCamPos;
        private bool _hasInitialScan;
        private int _hibernateCursor;
        private bool _wasEnabled = true;
        private bool _dirty = true;

        // Live Telemetry
        public int HibernatedAnimatorCount { get; private set; }
        public int InstancedMaterialCount { get { return _instancedMats.Count; } }
        public float ActiveSunShadowDistance { get { return QualitySettings.shadowDistance; } }

        public VanillaEngineTurboManager(ModConfig cfg)
        {
            _cfg = cfg;
        }

        public void MarkDirty()
        {
            _dirty = true;
        }

        public void OnSceneLoaded()
        {
            RestoreAll();
            _cullCam = null;
            _camCullApplied = false;
            _waterTurboApplied = false;
            _origWaterLevels = null;
            _shadowDistCaptured = false;
            _probes.Clear();
            _hibernatableAnims.Clear();
            _hibernatableKeys.Clear();
            _culledAnims.Clear();
            _seenAnimIds.Clear();
            _instancedMats.Clear();
            HibernatedAnimatorCount = 0;
            HasCachedCamPos = false;
            _hasInitialScan = false;
            _hibernateCursor = 0;
            _nextSceneScanTime = Time.unscaledTime + 1.4f;
            _nextShadowCheckTime = 0f;
            _dirty = true;
        }

        public void Dispose()
        {
            RestoreAll();
        }

        public void OnBlockCreated(Block block)
        {
            if (block == null || !_cfg.EnableVanillaEngineTurbo.Value) return;
            if (_cfg.VanillaAnimatorHibernation.Value)
            {
                bool isHibernatable = block.GetComponentInChildren<Door>(true) != null ||
                                      block.GetComponentInChildren<Storage_Small>(true) != null;
                _animScratch.Clear();
                block.GetComponentsInChildren<Animator>(true, _animScratch);
                for (int i = 0; i < _animScratch.Count; i++)
                {
                    RegisterAnimator(_animScratch[i], isHibernatable);
                }
            }
            if (_cfg.VanillaEnableGPUInstancing.Value && !_cfg.EnableMaterialRefinement.Value)
            {
                MeshRenderer[] mrs = block.GetComponentsInChildren<MeshRenderer>(true);
                for (int i = 0; i < mrs.Length; i++)
                {
                    EnableInstancingOnRenderer(mrs[i]);
                }
            }
        }

        /// <summary>
        /// Immediately wakes a hibernated Door / Storage_Small Animator when the player interacts with it.
        /// </summary>
        public void WakeAnimatorFor(Component comp, float durationSeconds = 1.35f)
        {
            if (comp == null) return;
            float until = Time.unscaledTime + Mathf.Max(0.4f, durationSeconds);

            _animScratch.Clear();
            comp.GetComponentsInChildren<Animator>(true, _animScratch);
            for (int i = 0; i < _animScratch.Count; i++)
            {
                Animator a = _animScratch[i];
                if (a == null) continue;
                int id = a.GetInstanceID();
                TrackedHibernatedAnimator entry;
                if (!_hibernatableAnims.TryGetValue(id, out entry))
                {
                    entry = new TrackedHibernatedAnimator { Anim = a, WakeUntilTime = until, Hibernated = false };
                    _hibernatableAnims[id] = entry;
                    _hibernatableKeys.Add(id);
                    _seenAnimIds.Add(id);
                }
                else
                {
                    if (until > entry.WakeUntilTime) entry.WakeUntilTime = until;
                    if (entry.Hibernated)
                    {
                        entry.Hibernated = false;
                        HibernatedAnimatorCount = Mathf.Max(0, HibernatedAnimatorCount - 1);
                    }
                }
                if (!a.enabled) a.enabled = true;
            }
        }

        public bool ShouldSkipFarLightFlicker(Component lightComp)
        {
            if (!_cfg.EnableVanillaEngineTurbo.Value || !_cfg.VanillaThrottleFarLightFlicker.Value) return false;
            if (!HasCachedCamPos || lightComp == null) return false;
            Vector3 p = lightComp.transform.position;
            float dx = p.x - CachedCamPos.x;
            float dy = p.y - CachedCamPos.y;
            float dz = p.z - CachedCamPos.z;
            return (dx * dx + dy * dy + dz * dz) > 400f; // > 20m away
        }

        public void Tick(Camera cam)
        {
            if (cam != null)
            {
                CachedCamPos = cam.transform.position;
                HasCachedCamPos = true;
            }

            bool enabled = _cfg.EnableVanillaEngineTurbo.Value;
            if (!enabled)
            {
                if (_wasEnabled)
                {
                    RestoreAll();
                    _wasEnabled = false;
                }
                return;
            }

            if (!_wasEnabled)
            {
                _wasEnabled = true;
                _dirty = true;
            }

            float now = Time.unscaledTime;

            if (_dirty)
            {
                ApplyWaterTurbo();
                if (cam != null) ApplyCameraLayerCulling(cam);
                _dirty = false;
            }
            else if (cam != null && cam != _cullCam)
            {
                ApplyCameraLayerCulling(cam);
            }

            if (cam != null)
            {
                TickAdaptiveSunShadowDistance(cam, now);
            }

            // One-time scan after scene load + island arrival (> 95m travel) — zero periodic FindObjectsOfType stutter!
            if (now >= _nextSceneScanTime)
            {
                Vector3 cpos = cam != null ? cam.transform.position : Vector3.zero;
                if (!_hasInitialScan || (cpos - _lastScanCamPos).sqrMagnitude > (95f * 95f))
                {
                    _hasInitialScan = true;
                    _lastScanCamPos = cpos;
                    _nextSceneScanTime = now + 6.0f;
                    ScanVanillaSceneComponents();
                }
                else
                {
                    _nextSceneScanTime = now + 3.0f;
                }
            }

            if (_cfg.VanillaAnimatorHibernation.Value)
            {
                TickAnimatorHibernationBatch(now, 32);
            }
        }

        // =========================================================================
        // 1. UltimateWater FP16 FFT & Horizon Tessellation Turbo
        // =========================================================================

        private void ApplyWaterTurbo()
        {
            try
            {
                WaterQualitySettings wqs = WaterQualitySettings.Instance;
                if (wqs == null || FieldWqsQualityLevels == null) return;

                WaterQualityLevel[] levels = FieldWqsQualityLevels.GetValue(wqs) as WaterQualityLevel[];
                if (levels == null || levels.Length == 0) return;

                if (_origWaterLevels == null || _origWaterLevels.Length != levels.Length)
                {
                    _origWaterLevels = new WaterLevelBackup[levels.Length];
                    for (int i = 0; i < levels.Length; i++)
                    {
                        _origWaterLevels[i] = new WaterLevelBackup
                        {
                            AllowHighPrecisionTextures = levels[i].AllowHighPrecisionTextures,
                            MaxSpectrumResolution = levels[i].MaxSpectrumResolution,
                            MaxTesselationFactor = levels[i].MaxTesselationFactor,
                            MaxTesselatedVertexCount = levels[i].MaxTesselatedVertexCount
                        };
                    }
                }

                if (_cfg.VanillaWaterTurbo.Value)
                {
                    QualityPreset preset = _cfg.ActivePreset.Value;
                    bool aggressive = preset == QualityPreset.HighFPS144 || preset == QualityPreset.Performance;
                    int maxSpec = aggressive ? 256 : 256;
                    float maxTess = aggressive ? 6f : 8f;
                    int maxTessVerts = aggressive ? 90000 : 120000;

                    for (int i = 0; i < levels.Length; i++)
                    {
                        WaterLevelBackup orig = _origWaterLevels[i];
                        levels[i].AllowHighPrecisionTextures = false; // FP16 cuts FFT/displacement VRAM bandwidth by 50%!
                        levels[i].MaxSpectrumResolution = Mathf.Min(orig.MaxSpectrumResolution, maxSpec);
                        levels[i].MaxTesselationFactor = Mathf.Min(orig.MaxTesselationFactor, maxTess);
                        levels[i].MaxTesselatedVertexCount = Mathf.Min(orig.MaxTesselatedVertexCount, maxTessVerts);
                    }
                    FieldWqsQualityLevels.SetValue(wqs, levels);

                    int curIdx = wqs.GetQualityLevel();
                    if (curIdx >= 0 && curIdx < levels.Length)
                    {
                        if (FieldWqsCurrentLevel != null)
                            FieldWqsCurrentLevel.SetValue(wqs, levels[curIdx]);
                        wqs.SetQualityLevel(curIdx);
                    }
                    _waterTurboApplied = true;
                }
                else if (_waterTurboApplied)
                {
                    RestoreWaterTurbo();
                }
            }
            catch { }
        }

        private void RestoreWaterTurbo()
        {
            if (!_waterTurboApplied || _origWaterLevels == null) return;
            try
            {
                WaterQualitySettings wqs = WaterQualitySettings.Instance;
                if (wqs != null && FieldWqsQualityLevels != null)
                {
                    WaterQualityLevel[] levels = FieldWqsQualityLevels.GetValue(wqs) as WaterQualityLevel[];
                    if (levels != null && levels.Length == _origWaterLevels.Length)
                    {
                        for (int i = 0; i < levels.Length; i++)
                        {
                            levels[i].AllowHighPrecisionTextures = _origWaterLevels[i].AllowHighPrecisionTextures;
                            levels[i].MaxSpectrumResolution = _origWaterLevels[i].MaxSpectrumResolution;
                            levels[i].MaxTesselationFactor = _origWaterLevels[i].MaxTesselationFactor;
                            levels[i].MaxTesselatedVertexCount = _origWaterLevels[i].MaxTesselatedVertexCount;
                        }
                        FieldWqsQualityLevels.SetValue(wqs, levels);
                        int curIdx = wqs.GetQualityLevel();
                        if (curIdx >= 0 && curIdx < levels.Length)
                        {
                            if (FieldWqsCurrentLevel != null)
                                FieldWqsCurrentLevel.SetValue(wqs, levels[curIdx]);
                            wqs.SetQualityLevel(curIdx);
                        }
                    }
                }
            }
            catch { }
            _waterTurboApplied = false;
        }

        // =========================================================================
        // 2. Main Camera Spherical Layer Culling
        // =========================================================================

        private void ApplyCameraLayerCulling(Camera cam)
        {
            if (cam == null) return;

            if (!_cfg.VanillaCameraLayerCulling.Value)
            {
                RestoreCameraLayerCulling();
                return;
            }

            if (_cullCam != cam)
            {
                RestoreCameraLayerCulling();
                _cullCam = cam;
                float[] existing = cam.layerCullDistances;
                _origCamLayerCulls = existing != null ? (float[])existing.Clone() : new float[32];
                _origCamCullSpherical = cam.layerCullSpherical;
            }

            if (_turboLayerCulls == null)
            {
                _turboLayerCulls = new float[32];
            }
            for (int i = 0; i < 32; i++)
                _turboLayerCulls[i] = _origCamLayerCulls[i];

            // Only tighten tiny clutter/particle layers (never touch Block/Default/Obstruction/Water/Terrain!)
            int itemLayer = LayerMask.NameToLayer("Item");
            if (itemLayer >= 0 && itemLayer < 32) _turboLayerCulls[itemLayer] = 65f;
            else _turboLayerCulls[11] = 65f;

            int droppedLayer = LayerMask.NameToLayer("DroppedItem");
            if (droppedLayer >= 0 && droppedLayer < 32) _turboLayerCulls[droppedLayer] = 48f;

            int particlesLayer = LayerMask.NameToLayer("Particles");
            if (particlesLayer >= 0 && particlesLayer < 32) _turboLayerCulls[particlesLayer] = 95f;
            else _turboLayerCulls[21] = 95f;

            int buildQuadLayer = LayerMask.NameToLayer("BuildQuad");
            if (buildQuadLayer >= 0 && buildQuadLayer < 32) _turboLayerCulls[buildQuadLayer] = 35f;

            cam.layerCullDistances = _turboLayerCulls;
            cam.layerCullSpherical = true;
            _camCullApplied = true;
        }

        private void RestoreCameraLayerCulling()
        {
            if (_camCullApplied && _cullCam != null && _origCamLayerCulls != null)
            {
                _cullCam.layerCullDistances = _origCamLayerCulls;
                _cullCam.layerCullSpherical = _origCamCullSpherical;
            }
            _camCullApplied = false;
        }

        // =========================================================================
        // 3. Ocean/Island Adaptive Sun Shadow Distance
        // =========================================================================

        private void TickAdaptiveSunShadowDistance(Camera cam, float now)
        {
            if (!_shadowDistCaptured)
            {
                _origShadowDistance = QualitySettings.shadowDistance;
                _targetShadowDist = _origShadowDistance;
                _shadowDistCaptured = true;
            }

            if (!_cfg.VanillaAdaptiveSunShadows.Value)
            {
                if (Mathf.Abs(QualitySettings.shadowDistance - _origShadowDistance) > 0.5f)
                    QualitySettings.shadowDistance = _origShadowDistance;
                return;
            }

            if (now >= _nextShadowCheckTime)
            {
                _nextShadowCheckTime = now + 1.0f;
                Vector3 camPos = cam.transform.position;
                bool nearIsland = false;

                Terrain[] terrains = Terrain.activeTerrains;
                if (terrains != null)
                {
                    for (int i = 0; i < terrains.Length; i++)
                    {
                        Terrain t = terrains[i];
                        if (t == null || t.terrainData == null) continue;
                        Vector3 center = t.transform.position + t.terrainData.size * 0.5f;
                        float dx = center.x - camPos.x;
                        float dz = center.z - camPos.z;
                        if (dx * dx + dz * dz < (220f * 220f))
                        {
                            nearIsland = true;
                            break;
                        }
                    }
                }

                if (!nearIsland)
                {
                    Raft raft = ComponentManager<Raft>.Value;
                    if (raft == null || (camPos - raft.transform.position).sqrMagnitude > (65f * 65f))
                    {
                        nearIsland = true;
                    }
                }

                QualityPreset preset = _cfg.ActivePreset.Value;
                float oceanDist = (preset == QualityPreset.HighFPS144 || preset == QualityPreset.Performance) ? 72f : 88f;
                float islandDist = (preset == QualityPreset.HighFPS144 || preset == QualityPreset.Performance) ? 115f : 145f;
                float desired = nearIsland ? islandDist : oceanDist;
                _targetShadowDist = Mathf.Min(_origShadowDistance, desired);
            }

            float cur = QualitySettings.shadowDistance;
            if (Mathf.Abs(cur - _targetShadowDist) > 0.5f)
            {
                QualitySettings.shadowDistance = Mathf.MoveTowards(cur, _targetShadowDist, Time.unscaledDeltaTime * 35f);
            }
        }

        // =========================================================================
        // 4, 5, 6. Scene Discovery: ReflectionProbes, Animators & Vanilla Instancing
        // =========================================================================

        private void ScanVanillaSceneComponents()
        {
            // A. ReflectionProbeUpdater IndividualFaces Time-Slicing
            if (_cfg.VanillaReflectionProbeSlicing.Value)
            {
                int stripMask = (1 << 5) | (1 << 11) | (1 << 21) | LayerMasks.MASK_DroppedItem | LayerMasks.MASK_BuildQuad;
                ReflectionProbe[] allProbes = UnityEngine.Object.FindObjectsOfType<ReflectionProbe>();
                for (int i = 0; i < allProbes.Length; i++)
                {
                    ReflectionProbe rp = allProbes[i];
                    if (rp == null || rp.mode != ReflectionProbeMode.Realtime) continue;
                    bool already = false;
                    for (int k = 0; k < _probes.Count; k++)
                    {
                        if (_probes[k].Probe == rp) { already = true; break; }
                    }
                    if (!already)
                    {
                        _probes.Add(new TrackedProbe
                        {
                            Probe = rp,
                            OrigMode = rp.timeSlicingMode,
                            OrigMask = rp.cullingMask
                        });
                    }
                    rp.timeSlicingMode = ReflectionProbeTimeSlicingMode.IndividualFaces;
                    rp.cullingMask = rp.cullingMask & ~stripMask;
                }
            }

            // B. Animator Hibernation (Door & Storage_Small) + Off-screen culling
            if (_cfg.VanillaAnimatorHibernation.Value)
            {
                Door[] doors = UnityEngine.Object.FindObjectsOfType<Door>();
                for (int i = 0; i < doors.Length; i++)
                {
                    if (doors[i] == null) continue;
                    _animScratch.Clear();
                    doors[i].GetComponentsInChildren<Animator>(true, _animScratch);
                    for (int k = 0; k < _animScratch.Count; k++)
                        RegisterAnimator(_animScratch[k], true);
                }

                Storage_Small[] storages = UnityEngine.Object.FindObjectsOfType<Storage_Small>();
                for (int i = 0; i < storages.Length; i++)
                {
                    if (storages[i] == null) continue;
                    _animScratch.Clear();
                    storages[i].GetComponentsInChildren<Animator>(true, _animScratch);
                    for (int k = 0; k < _animScratch.Count; k++)
                        RegisterAnimator(_animScratch[k], true);
                }

                Animator[] allAnims = UnityEngine.Object.FindObjectsOfType<Animator>();
                for (int i = 0; i < allAnims.Length; i++)
                {
                    Animator a = allAnims[i];
                    if (a == null) continue;
                    int id = a.GetInstanceID();
                    if (_seenAnimIds.Contains(id)) continue;
                    // Never alter local player / hand / UI animators!
                    int layer = a.gameObject.layer;
                    if (layer == 5 || layer == 20 || layer == 24) continue;
                    if (a.GetComponentInParent<Network_Player>() != null) continue;
                    RegisterAnimator(a, false);
                }
            }

            // C. GPU Instancing on eligible opaque materials when MaterialRefinementManager is OFF (e.g. optimized Vanilla preset!)
            if (_cfg.VanillaEnableGPUInstancing.Value && !_cfg.EnableMaterialRefinement.Value)
            {
                MeshRenderer[] mrs = UnityEngine.Object.FindObjectsOfType<MeshRenderer>();
                for (int i = 0; i < mrs.Length; i++)
                {
                    EnableInstancingOnRenderer(mrs[i]);
                }
            }
        }

        private void RegisterAnimator(Animator anim, bool isHibernatable)
        {
            if (anim == null) return;
            int id = anim.GetInstanceID();
            if (!_seenAnimIds.Add(id)) return;

            if (isHibernatable)
            {
                _hibernatableAnims[id] = new TrackedHibernatedAnimator
                {
                    Anim = anim,
                    WakeUntilTime = Time.unscaledTime + 1.5f,
                    Hibernated = false
                };
                _hibernatableKeys.Add(id);
            }
            else if (anim.cullingMode == AnimatorCullingMode.AlwaysAnimate)
            {
                _culledAnims.Add(new TrackedCulledAnimator
                {
                    Anim = anim,
                    OrigMode = anim.cullingMode
                });
                anim.cullingMode = AnimatorCullingMode.CullUpdateTransforms;
            }
        }

        private void TickAnimatorHibernationBatch(float now, int maxPerFrame)
        {
            int count = _hibernatableKeys.Count;
            if (count == 0) return;

            int steps = Mathf.Min(count, maxPerFrame);
            for (int i = 0; i < steps; i++)
            {
                if (_hibernatableKeys.Count == 0) break;
                if (_hibernateCursor >= _hibernatableKeys.Count) _hibernateCursor = 0;

                int idx = _hibernateCursor;
                int id = _hibernatableKeys[idx];
                TrackedHibernatedAnimator entry;
                if (!_hibernatableAnims.TryGetValue(id, out entry) || entry.Anim == null)
                {
                    if (entry != null && entry.Hibernated)
                        HibernatedAnimatorCount = Mathf.Max(0, HibernatedAnimatorCount - 1);
                    _hibernatableAnims.Remove(id);
                    int last = _hibernatableKeys.Count - 1;
                    _hibernatableKeys[idx] = _hibernatableKeys[last];
                    _hibernatableKeys.RemoveAt(last);
                    continue;
                }

                if (!entry.Hibernated && now >= entry.WakeUntilTime)
                {
                    if (entry.Anim.enabled && entry.Anim.gameObject.activeInHierarchy)
                    {
                        entry.Anim.enabled = false;
                        entry.Hibernated = true;
                        HibernatedAnimatorCount++;
                    }
                }

                _hibernateCursor++;
            }
        }

        private void EnableInstancingOnRenderer(MeshRenderer mr)
        {
            if (mr == null) return;
            _matScratch.Clear();
            mr.GetSharedMaterials(_matScratch);
            for (int i = 0; i < _matScratch.Count; i++)
            {
                Material mat = _matScratch[i];
                if (mat == null || mat.enableInstancing || mat.renderQueue >= 2500) continue;
                int mid = mat.GetInstanceID();
                if (_instancedMats.ContainsKey(mid)) continue;
                Shader sh = mat.shader;
                if (sh == null) continue;
                string sname = sh.name;
                if (sname.IndexOf("Water", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    sname.IndexOf("Sky", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    sname.IndexOf("Particle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    sname.IndexOf("UI", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    sname.IndexOf("Hidden/", StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;

                mat.enableInstancing = true;
                _instancedMats[mid] = mat;
            }
        }

        public void RestoreAll()
        {
            RestoreWaterTurbo();
            RestoreCameraLayerCulling();

            if (_shadowDistCaptured)
            {
                QualitySettings.shadowDistance = _origShadowDistance;
            }

            for (int i = 0; i < _probes.Count; i++)
            {
                TrackedProbe tp = _probes[i];
                if (tp.Probe != null)
                {
                    tp.Probe.timeSlicingMode = tp.OrigMode;
                    tp.Probe.cullingMask = tp.OrigMask;
                }
            }
            _probes.Clear();

            foreach (var kv in _hibernatableAnims)
            {
                TrackedHibernatedAnimator e = kv.Value;
                if (e != null && e.Hibernated && e.Anim != null)
                {
                    e.Anim.enabled = true;
                    e.Hibernated = false;
                }
            }
            HibernatedAnimatorCount = 0;

            for (int i = 0; i < _culledAnims.Count; i++)
            {
                TrackedCulledAnimator ca = _culledAnims[i];
                if (ca.Anim != null)
                    ca.Anim.cullingMode = ca.OrigMode;
            }
            _culledAnims.Clear();
            _hibernatableAnims.Clear();
            _hibernatableKeys.Clear();
            _seenAnimIds.Clear();

            foreach (var kv in _instancedMats)
            {
                if (kv.Value != null)
                    kv.Value.enableInstancing = false;
            }
            _instancedMats.Clear();
        }
    }
}
