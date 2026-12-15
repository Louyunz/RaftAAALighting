using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace RaftAAALighting
{
    public sealed partial class MaterialRefinementManager
    {
        private enum SurfaceCategory
        {
            Generic = 0,
            Wood = 1,
            Metal = 2,
            Stone = 3
        }

        private enum FloatPropKind
        {
            Smoothness01,
            SmoothnessMultiplier,
            SmoothnessAdd,
            Roughness01,
            BumpScale
        }

        private sealed class PropDescriptor
        {
            public int PropId;
            public FloatPropKind Kind;
        }

        private sealed class ShaderPropCache
        {
            public List<PropDescriptor> FloatProps = new List<PropDescriptor>(4);
            public int MetallicSmoothnessTexPropId;
            public int DiffuseTexPropId;
            public bool HasFloatMetallic;
        }

        private sealed class PropBackup
        {
            public int PropId;
            public FloatPropKind Kind;
            public float OrigValue;
        }

        private sealed class SmoothTexVariant
        {
            public Texture OrigTex;
            public Texture2D DryTex;
            public Texture2D DampTex;
            public Texture2D WetTex;
        }

        private sealed class TrackedMaterial
        {
            public Material Mat;
            public SurfaceCategory Category;
            public List<PropBackup> FloatProps = new List<PropBackup>(4);
            public int SmoothTexPropId;
            public Texture OrigSmoothTex;
            public bool HasOcclusion;
            public float OrigOcclusion;
            public bool HasColor;
            public Color OrigColor;
            public bool HasDetailNormal;
            public Texture OrigDetailNormal;
            public float OrigDetailScale;
            public bool OrigDetailKeyword;
            public Vector2 OrigDetailTiling;
            public bool InjectedDetail;
            public int OrigAniso;
            public bool OrigEnableInstancing;
            public Texture OrigDiffuseTex;
        }

        private sealed class TrackedRendererWet
        {
            public Renderer Renderer;
            public TrackedMaterial PrimaryMat;
            public bool IsCurrentlyWet;
            public float AppliedWetLevel;
            public float SkyExposure;
            public float NextShelterCheckTime;
            public bool UsedHeightmap;
        }

        private static readonly int PropMetallic = Shader.PropertyToID("_Metallic");
        private static readonly int PropOcclusionStrength = Shader.PropertyToID("_OcclusionStrength");
        private static readonly int PropDetailNormalMap = Shader.PropertyToID("_DetailNormalMap");
        private static readonly int PropDetailNormalMapScale = Shader.PropertyToID("_DetailNormalMapScale");
        private static readonly int PropMainTex = Shader.PropertyToID("_MainTex");
        private static readonly int PropDiffuse = Shader.PropertyToID("_Diffuse");
        private static readonly int PropColor = Shader.PropertyToID("_Color");
        private static readonly int PropBlockPaintSmoothTex = Shader.PropertyToID("_MetallicRPaintMaskGSmoothnessA");
        private static readonly int PropAmplifySmoothTex = Shader.PropertyToID("_MetallicRSmoothnessA");
        private static readonly int PropStandardSmoothTex = Shader.PropertyToID("_MetallicGlossMap");

        private readonly ModConfig _cfg;
        private readonly WeatherAtmosphereTracker _weather;
        private readonly RainOcclusionManager _rainOcclusion;
        private readonly Dictionary<int, ShaderPropCache> _shaderCache = new Dictionary<int, ShaderPropCache>(64);
        private readonly Dictionary<int, SmoothTexVariant> _texVariantCache = new Dictionary<int, SmoothTexVariant>(64);
        private readonly Dictionary<int, TrackedMaterial> _tracked = new Dictionary<int, TrackedMaterial>(512);
        private readonly Dictionary<int, TrackedRendererWet> _trackedRenderers = new Dictionary<int, TrackedRendererWet>(2048);
        private readonly HashSet<int> _seenRendererIds = new HashSet<int>();
        private readonly List<int> _rendererKeys = new List<int>(2048);
        private readonly Queue<Renderer> _pendingRenderers = new Queue<Renderer>(512);
        private readonly List<MeshRenderer> _blockMrScratch = new List<MeshRenderer>(16);
        private readonly List<Material> _matScratch = new List<Material>(4);
        private readonly RaycastHit[] _upRayHits = new RaycastHit[8];
        private readonly MaterialPropertyBlock _mpb = new MaterialPropertyBlock();

        private Texture2D _microNormalTex;
        private AnisotropicFiltering _origAnisoMode;
        private bool _anisoCaptured;
        private float _nextScanTime;
        private Vector3 _lastScanCamPos;
        private bool _hasInitialScan;
        private int _wetCursor;
        private int _dryCursor;
        private int _bakesThisFrame;
        private bool _wasRainingWet;
        private bool _dirty = true;
        private bool _wasEnabled = true;

        public int RefinedMaterialCount { get { return _tracked.Count; } }
        public int WetAtlasCount { get { return _texVariantCache.Count; } }
        public int WetOutdoorRendererCount { get; private set; }

        public MaterialRefinementManager(ModConfig cfg, WeatherAtmosphereTracker weather, RainOcclusionManager rainOcclusion)
        {
            _cfg = cfg;
            _weather = weather;
            _rainOcclusion = rainOcclusion;
        }

        public void MarkDirty()
        {
            _dirty = true;
        }

        public void EnqueueBlock(Block block)
        {
            if (block == null || !_cfg.EnableMaterialRefinement.Value) return;
            _blockMrScratch.Clear();
            block.GetComponentsInChildren<MeshRenderer>(false, _blockMrScratch);
            for (int i = 0; i < _blockMrScratch.Count; i++)
            {
                MeshRenderer mr = _blockMrScratch[i];
                if (mr != null && _seenRendererIds.Add(mr.GetInstanceID()))
                {
                    _pendingRenderers.Enqueue(mr);
                }
            }
        }

        public void OnSceneLoaded()
        {
            _tracked.Clear();
            _trackedRenderers.Clear();
            _seenRendererIds.Clear();
            _rendererKeys.Clear();
            _pendingRenderers.Clear();
            _wetCursor = 0;
            _dryCursor = 0;
            _wasRainingWet = false;
            WetOutdoorRendererCount = 0;
            _nextScanTime = Time.unscaledTime + 1.0f;
            _hasInitialScan = false;
            _dirty = true;
        }

        public void Tick(Camera cam)
        {
            _bakesThisFrame = 0;

            if (!_anisoCaptured)
            {
                _origAnisoMode = QualitySettings.anisotropicFiltering;
                _anisoCaptured = true;
            }

            bool enabled = _cfg.EnableMaterialRefinement.Value;

            if (!enabled)
            {
                if (_wasEnabled)
                {
                    RestoreAll();
                    _wasEnabled = false;
                }
                WetOutdoorRendererCount = 0;
                return;
            }

            if (!_wasEnabled)
            {
                _wasEnabled = true;
                _dirty = true;
            }

            // 16x Anisotropic Filtering
            if (_cfg.ForceAnisotropic16x.Value)
            {
                if (QualitySettings.anisotropicFiltering != AnisotropicFiltering.ForceEnable)
                    QualitySettings.anisotropicFiltering = AnisotropicFiltering.ForceEnable;
            }
            else if (_dirty && _anisoCaptured)
            {
                QualitySettings.anisotropicFiltering = _origAnisoMode;
            }

            EnsureMicroNormalTexture();

            float now = Time.unscaledTime;
            // Island-arrival discovery ONLY (eliminates periodic 18s FindObjectsOfType<MeshRenderer>() 5-12ms stutter!):
            // Newly placed raft blocks enqueue instantaneously via Harmony OnBlockIsCreated hook.
            if (_pendingRenderers.Count == 0 && now >= _nextScanTime)
            {
                Vector3 cpos = cam != null ? cam.transform.position : Vector3.zero;
                if (!_hasInitialScan || (cpos - _lastScanCamPos).sqrMagnitude > (90f * 90f))
                {
                    _hasInitialScan = true;
                    _lastScanCamPos = cpos;
                    _nextScanTime = now + 6.0f;
                    EnqueueSceneRenderers();
                }
                else
                {
                    _nextScanTime = now + 3.0f;
                }
            }

            if (_pendingRenderers.Count > 0)
            {
                ProcessPendingRenderers(48);
            }

            if (_dirty)
            {
                ReapplyAllDryMaterials();
                _dirty = false;
            }

            // Roof-aware per-renderer rain wetness via MaterialPropertyBlock:
            // Indoor / ceiling-covered blocks stay 100% DRY; open eaves feather smoothly; open-sky decks & walls glisten WET!
            float curWet = (_weather != null && _cfg.EnableRainWetSurfaces.Value)
                ? Mathf.Clamp01(_weather.Wetness * _cfg.RainWetnessIntensity.Value)
                : 0f;
            bool isRainingWet = curWet > 0.03f;

            if (isRainingWet)
            {
                _wasRainingWet = true;
                _dryCursor = 0;
                Vector3 camPos = cam != null ? cam.transform.position : Vector3.zero;
                ProcessOutdoorWetnessBatch(96, curWet, now, camPos, cam != null);
            }
            else if (_wasRainingWet)
            {
                // Fully dried out -> restore any remaining wetted renderers cleanly using O(N) cursor
                DryAllRenderersBatch(96);
            }
        }

        private void EnqueueSceneRenderers()
        {
            MeshRenderer[] renderers = UnityEngine.Object.FindObjectsOfType<MeshRenderer>();
            for (int i = 0; i < renderers.Length; i++)
            {
                MeshRenderer r = renderers[i];
                if (r != null && _seenRendererIds.Add(r.GetInstanceID()))
                {
                    _pendingRenderers.Enqueue(r);
                }
            }
        }

        private void ProcessPendingRenderers(int maxPerFrame)
        {
            int processed = 0;
            while (_pendingRenderers.Count > 0 && processed < maxPerFrame)
            {
                Renderer r = _pendingRenderers.Dequeue();
                if (r == null) continue;

                _matScratch.Clear();
                r.GetSharedMaterials(_matScratch);
                TrackedMaterial primaryTm = null;

                for (int i = 0; i < _matScratch.Count; i++)
                {
                    Material mat = _matScratch[i];
                    if (mat == null) continue;
                    int id = mat.GetInstanceID();
                    TrackedMaterial tm;
                    if (!_tracked.TryGetValue(id, out tm))
                    {
                        if (!IsEligibleMaterial(mat)) continue;
                        tm = CaptureMaterial(mat);
                        if (tm == null) continue;

                        _tracked[id] = tm;
                        ApplyDryToMaterial(tm);
                    }
                    if (primaryTm == null) primaryTm = tm;
                }

                processed++;

                // Track eligible renderer for roof-aware outdoor rain wetness
                if (primaryTm != null)
                {
                    int rid = r.GetInstanceID();
                    if (!_trackedRenderers.ContainsKey(rid))
                    {
                        _trackedRenderers[rid] = new TrackedRendererWet
                        {
                            Renderer = r,
                            PrimaryMat = primaryTm,
                            IsCurrentlyWet = false,
                            AppliedWetLevel = 0f,
                            SkyExposure = 1f,
                            NextShelterCheckTime = 0f
                        };
                        _rendererKeys.Add(rid);
                    }
                }
            }
        }

        private void ReapplyAllDryMaterials()
        {
            foreach (var kv in _tracked)
            {
                if (kv.Value.Mat != null)
                {
                    ApplyDryToMaterial(kv.Value);
                }
            }
        }

        public void RestoreAll()
        {
            if (_anisoCaptured)
            {
                QualitySettings.anisotropicFiltering = _origAnisoMode;
            }

            // First restore shared materials
            foreach (var kv in _tracked)
            {
                TrackedMaterial tm = kv.Value;
                if (tm.Mat == null) continue;
                if (tm.SmoothTexPropId != 0 && tm.OrigSmoothTex != null)
                    tm.Mat.SetTexture(tm.SmoothTexPropId, tm.OrigSmoothTex);
                for (int i = 0; i < tm.FloatProps.Count; i++)
                    tm.Mat.SetFloat(tm.FloatProps[i].PropId, tm.FloatProps[i].OrigValue);
                if (tm.HasOcclusion) tm.Mat.SetFloat(PropOcclusionStrength, tm.OrigOcclusion);
                if (tm.HasColor) tm.Mat.SetColor(PropColor, tm.OrigColor);
                if (tm.HasDetailNormal && tm.InjectedDetail)
                {
                    tm.Mat.SetTexture(PropDetailNormalMap, tm.OrigDetailNormal);
                    tm.Mat.SetTextureScale(PropDetailNormalMap, tm.OrigDetailTiling);
                    tm.Mat.SetFloat(PropDetailNormalMapScale, tm.OrigDetailScale);
                    if (tm.OrigDetailKeyword) tm.Mat.EnableKeyword("_DETAIL_MULX2");
                    else tm.Mat.DisableKeyword("_DETAIL_MULX2");
                    tm.InjectedDetail = false;
                }
                if (tm.OrigDiffuseTex != null)
                {
                    tm.OrigDiffuseTex.anisoLevel = tm.OrigAniso;
                }
                if (tm.Mat.enableInstancing != tm.OrigEnableInstancing)
                {
                    tm.Mat.enableInstancing = tm.OrigEnableInstancing;
                }
            }

            // Then clear any wetted renderer overrides
            for (int i = 0; i < _rendererKeys.Count; i++)
            {
                TrackedRendererWet entry;
                if (_trackedRenderers.TryGetValue(_rendererKeys[i], out entry) && entry.IsCurrentlyWet)
                {
                    ClearWetPropertyBlock(entry);
                    entry.IsCurrentlyWet = false;
                    entry.AppliedWetLevel = 0f;
                }
            }
            _wasRainingWet = false;
            WetOutdoorRendererCount = 0;
        }

    }
}
