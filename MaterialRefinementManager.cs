using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace RaftAAALighting
{
    public sealed class MaterialRefinementManager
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
            // Only do a full scene discovery sweep every 18s AND only when the pending queue is already drained
            // (newly placed raft blocks are enqueued immediately via Harmony hook)
            if (_pendingRenderers.Count == 0 && now >= _nextScanTime)
            {
                _nextScanTime = now + 18.0f;
                EnqueueSceneRenderers();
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
                ProcessOutdoorWetnessBatch(40, curWet, now, camPos, cam != null);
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

        private void ProcessOutdoorWetnessBatch(int maxPerFrame, float wetStrength, float now, Vector3 camPos, bool hasCam)
        {
            int total = _rendererKeys.Count;
            if (total == 0) return;

            const float maxWetDistSq = 42f * 42f;
            const float dryOutDistSq = 48f * 48f;

            int shelterMask = LayerMasks.MASK_Block | LayerMasks.MASK_Obstruction;
            int count = Mathf.Min(maxPerFrame, total);
            int wetRunningDelta = 0;

            for (int n = 0; n < count; n++)
            {
                if (_rendererKeys.Count == 0) break;
                if (_wetCursor >= _rendererKeys.Count) _wetCursor = 0;

                int idx = _wetCursor;
                int rid = _rendererKeys[idx];

                TrackedRendererWet entry;
                if (!_trackedRenderers.TryGetValue(rid, out entry) || entry.Renderer == null || entry.PrimaryMat == null || entry.PrimaryMat.Mat == null)
                {
                    // O(1) swap-and-pop removal of dead renderer key
                    if (entry != null && entry.IsCurrentlyWet) wetRunningDelta--;
                    _trackedRenderers.Remove(rid);
                    _seenRendererIds.Remove(rid);
                    int lastIdx = _rendererKeys.Count - 1;
                    _rendererKeys[idx] = _rendererKeys[lastIdx];
                    _rendererKeys.RemoveAt(lastIdx);
                    continue;
                }

                _wetCursor++;

                if (!entry.Renderer.enabled || !entry.Renderer.gameObject.activeInHierarchy)
                    continue;

                // Distance culling: never break batching with MaterialPropertyBlock on distant island/world objects!
                if (hasCam)
                {
                    float distSq = (entry.Renderer.bounds.center - camPos).sqrMagnitude;
                    if (distSq > maxWetDistSq)
                    {
                        if (entry.IsCurrentlyWet && distSq > dryOutDistSq)
                        {
                            ClearWetPropertyBlock(entry);
                            entry.IsCurrentlyWet = false;
                            entry.AppliedWetLevel = 0f;
                            wetRunningDelta--;
                        }
                        continue;
                    }
                }

                // Re-check smooth 0..1 sky exposure every ~3.5s (O(1) via shared furniture-aware Roof Heightmap!)
                if (now >= entry.NextShelterCheckTime)
                {
                    entry.NextShelterCheckTime = now + 3.5f;
                    entry.SkyExposure = EvaluateSkyExposure(entry.Renderer, shelterMask);
                }

                // Quantize target wetness into 6 smooth steps (0.0, 0.2, 0.4, 0.6, 0.8, 1.0) so decks transition
                // visibly across both space (roof eaves/doorways) and time (soaking & drying) without per-frame MPB churn!
                float rawTarget = wetStrength * entry.SkyExposure;
                float targetWet = rawTarget < 0.08f ? 0f : Mathf.Clamp01(Mathf.Round(rawTarget * 5f) * 0.2f);

                if (targetWet > 0.02f)
                {
                    if (!entry.IsCurrentlyWet || Mathf.Abs(targetWet - entry.AppliedWetLevel) >= 0.15f)
                    {
                        // Respect 1 texture bake/frame budget
                        if (entry.PrimaryMat.SmoothTexPropId != 0 &&
                            entry.PrimaryMat.OrigSmoothTex != null &&
                            !_texVariantCache.ContainsKey(entry.PrimaryMat.OrigSmoothTex.GetInstanceID()) &&
                            _bakesThisFrame >= 1)
                        {
                            continue;
                        }

                        ApplyWetPropertyBlock(entry, targetWet);
                        if (!entry.IsCurrentlyWet)
                        {
                            entry.IsCurrentlyWet = true;
                            wetRunningDelta++;
                        }
                        entry.AppliedWetLevel = targetWet;
                    }
                }
                else
                {
                    // Sheltered indoors or dried out -> restore clean dry material state!
                    if (entry.IsCurrentlyWet)
                    {
                        ClearWetPropertyBlock(entry);
                        entry.IsCurrentlyWet = false;
                        entry.AppliedWetLevel = 0f;
                        wetRunningDelta--;
                    }
                }
            }

            WetOutdoorRendererCount = Mathf.Max(0, WetOutdoorRendererCount + wetRunningDelta);
        }

        private void DryAllRenderersBatch(int maxPerFrame)
        {
            int dried = 0;
            int total = _rendererKeys.Count;

            while (_dryCursor < total && dried < maxPerFrame)
            {
                int rid = _rendererKeys[_dryCursor];
                _dryCursor++;

                TrackedRendererWet entry;
                if (!_trackedRenderers.TryGetValue(rid, out entry) || !entry.IsCurrentlyWet)
                    continue;

                if (entry.Renderer != null && entry.PrimaryMat != null)
                    ClearWetPropertyBlock(entry);
                entry.IsCurrentlyWet = false;
                entry.AppliedWetLevel = 0f;
                dried++;
            }

            WetOutdoorRendererCount = Mathf.Max(0, WetOutdoorRendererCount - dried);
            if (_dryCursor >= total)
            {
                _dryCursor = 0;
                _wasRainingWet = false;
                WetOutdoorRendererCount = 0;
            }
        }

        /// <summary>
        /// Evaluates smooth 0..1 sky exposure for a renderer:
        /// - Ignores placeable furniture/props so wooden decks under chests/tables/grills still get wet!
        /// - Feathers smoothly across open roof eaves & doorways while keeping closed rooms 100% dry.
        /// </summary>
        private float EvaluateSkyExposure(Renderer r, int shelterMask)
        {
            Bounds b = r.bounds;

            if (_rainOcclusion != null)
            {
                float exposure;
                bool centerExposed;
                if (_rainOcclusion.TrySampleSkyExposure(b.center, b.max.y, out exposure, out centerExposed))
                {
                    if (exposure <= 0.01f) return 0f;
                    // For floors, foundations, roofs, and furniture (<= 1.25m tall), the heightmap exposure is exact!
                    if (b.size.y <= 1.25f) return exposure;

                    // Tall vertical wall (> 1.25m): verify no structural ceiling directly caps it (ignoring furniture)
                    if (HasOverheadStructuralHit(new Vector3(b.center.x, b.center.y, b.center.z), r.transform, shelterMask))
                        return Mathf.Min(exposure, 0.25f);
                    return exposure;
                }
            }

            // Fallback (outside 36m roof heightmap): furniture-aware upward raycast
            Vector3 topOrigin = new Vector3(b.center.x, b.max.y + 0.12f, b.center.z);
            if (HasOverheadStructuralHit(topOrigin, r.transform, shelterMask))
                return 0f;

            if (b.size.y > 1.25f && HasOverheadStructuralHit(b.center, r.transform, shelterMask))
                return 0f;

            return 1f;
        }

        private bool HasOverheadStructuralHit(Vector3 origin, Transform selfTransform, int shelterMask)
        {
            int hits = Physics.RaycastNonAlloc(origin, Vector3.up, _upRayHits, 16f, shelterMask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < hits; i++)
            {
                Collider col = _upRayHits[i].collider;
                if (col == null) continue;
                Transform ht = col.transform;
                if (ht == selfTransform || ht.IsChildOf(selfTransform) || selfTransform.IsChildOf(ht))
                    continue;
                if (_rainOcclusion != null && _rainOcclusion.IsNonShelterCollider(col))
                    continue;
                return true;
            }
            return false;
        }

        private void ApplyWetPropertyBlock(TrackedRendererWet entry, float wet)
        {
            Renderer r = entry.Renderer;
            TrackedMaterial tm = entry.PrimaryMat;
            if (r == null || tm == null || tm.Mat == null) return;

            // CRITICAL: Read existing MaterialPropertyBlock FIRST to preserve all Raft paint colors & patterns!
            r.GetPropertyBlock(_mpb);

            if (tm.SmoothTexPropId != 0 && tm.OrigSmoothTex != null)
            {
                SmoothTexVariant variant = GetOrBuildSmoothTexVariant(tm.OrigSmoothTex);
                if (variant != null)
                {
                    Texture chosenTex;
                    if (wet >= 0.65f && variant.WetTex != null)
                        chosenTex = variant.WetTex;
                    else if (wet >= 0.28f && variant.DampTex != null)
                        chosenTex = variant.DampTex;
                    else
                        chosenTex = tm.OrigSmoothTex;

                    _mpb.SetTexture(tm.SmoothTexPropId, chosenTex);
                }
            }

            float bumpBoost = _cfg.MaterialBumpBoost.Value;
            float glossBoost = _cfg.MaterialGlossinessBoost.Value;

            for (int i = 0; i < tm.FloatProps.Count; i++)
            {
                PropBackup p = tm.FloatProps[i];
                switch (p.Kind)
                {
                    case FloatPropKind.Smoothness01:
                        {
                            float dryVal = tm.Mat.GetFloat(p.PropId);
                            _mpb.SetFloat(p.PropId, Mathf.Lerp(dryVal, 0.97f, wet));
                        }
                        break;
                    case FloatPropKind.SmoothnessMultiplier:
                        {
                            float dryVal = tm.Mat.GetFloat(p.PropId);
                            float wetVal = Mathf.Clamp(p.OrigValue * 3.8f, 1.8f, 4.0f);
                            _mpb.SetFloat(p.PropId, Mathf.Lerp(dryVal, wetVal, wet));
                        }
                        break;
                    case FloatPropKind.SmoothnessAdd:
                        {
                            float dryVal = tm.Mat.GetFloat(p.PropId);
                            float wetVal = Mathf.Clamp(p.OrigValue + 0.85f, 0f, 0.98f);
                            _mpb.SetFloat(p.PropId, Mathf.Lerp(dryVal, wetVal, wet));
                        }
                        break;
                    case FloatPropKind.Roughness01:
                        {
                            float dryVal = tm.Mat.GetFloat(p.PropId);
                            _mpb.SetFloat(p.PropId, Mathf.Lerp(dryVal, 0.04f, wet));
                        }
                        break;
                    case FloatPropKind.BumpScale:
                        if (p.OrigValue > 0.01f)
                        {
                            float catMul = tm.Category == SurfaceCategory.Stone ? 1.20f : 1.05f;
                            float dryBump = Mathf.Clamp(p.OrigValue * bumpBoost * catMul, 0.1f, 3.0f);
                            _mpb.SetFloat(p.PropId, Mathf.Clamp(dryBump * (1f + wet * 0.25f), 0.1f, 3.0f));
                        }
                        break;
                }
            }

            if (tm.HasColor)
            {
                float darken = tm.Category == SurfaceCategory.Metal ? (1f - wet * 0.10f) : (1f - wet * 0.24f);
                Color c = tm.OrigColor;
                _mpb.SetColor(PropColor, new Color(c.r * darken, c.g * darken, c.b * darken, c.a));
            }

            r.SetPropertyBlock(_mpb);
        }

        private void ClearWetPropertyBlock(TrackedRendererWet entry)
        {
            Renderer r = entry.Renderer;
            TrackedMaterial tm = entry.PrimaryMat;
            if (r == null || tm == null || tm.Mat == null) return;

            // Read existing MaterialPropertyBlock to keep Raft paint colors intact, and restore dry texture/floats
            r.GetPropertyBlock(_mpb);

            if (tm.SmoothTexPropId != 0 && tm.OrigSmoothTex != null)
            {
                // Always restore original full-res Metallic/PaintMask/Smoothness atlas when dry!
                _mpb.SetTexture(tm.SmoothTexPropId, tm.OrigSmoothTex);
            }

            for (int i = 0; i < tm.FloatProps.Count; i++)
            {
                PropBackup p = tm.FloatProps[i];
                _mpb.SetFloat(p.PropId, tm.Mat.GetFloat(p.PropId));
            }

            if (tm.HasColor)
            {
                _mpb.SetColor(PropColor, tm.OrigColor);
            }

            r.SetPropertyBlock(_mpb);
        }

        private static bool IsEligibleMaterial(Material mat)
        {
            if (mat.renderQueue >= 2500) return false;
            Shader sh = mat.shader;
            if (sh == null) return false;
            string sname = sh.name;
            if (sname.IndexOf("Water", StringComparison.OrdinalIgnoreCase) >= 0 ||
                sname.IndexOf("Sky", StringComparison.OrdinalIgnoreCase) >= 0 ||
                sname.IndexOf("Particle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                sname.IndexOf("Billboard", StringComparison.OrdinalIgnoreCase) >= 0 ||
                sname.IndexOf("TextMeshPro", StringComparison.OrdinalIgnoreCase) >= 0 ||
                sname.IndexOf("UI", StringComparison.OrdinalIgnoreCase) >= 0 ||
                sname.IndexOf("Hidden/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                sname.IndexOf("Unlit", StringComparison.OrdinalIgnoreCase) >= 0 ||
                sname.IndexOf("Transparent", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            return true;
        }

        private ShaderPropCache GetOrDiscoverShaderProps(Shader sh)
        {
            int sid = sh.GetInstanceID();
            ShaderPropCache cache;
            if (_shaderCache.TryGetValue(sid, out cache)) return cache;

            cache = new ShaderPropCache();
            int propCount = sh.GetPropertyCount();

            for (int i = 0; i < propCount; i++)
            {
                ShaderPropertyType ptype = sh.GetPropertyType(i);
                string pname = sh.GetPropertyName(i);
                int pid = sh.GetPropertyNameId(i);

                if (ptype == ShaderPropertyType.Texture)
                {
                    if (pid == PropBlockPaintSmoothTex || pid == PropAmplifySmoothTex || pid == PropStandardSmoothTex)
                        cache.MetallicSmoothnessTexPropId = pid;
                    else if (pid == PropDiffuse || (pid == PropMainTex && cache.DiffuseTexPropId == 0))
                        cache.DiffuseTexPropId = pid;
                    continue;
                }

                if (ptype != ShaderPropertyType.Float && ptype != ShaderPropertyType.Range)
                    continue;

                if (pid == PropMetallic)
                {
                    cache.HasFloatMetallic = true;
                }

                if (pname.Equals("_GlossyReflections", StringComparison.OrdinalIgnoreCase) ||
                    pname.IndexOf("Channel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    pname.IndexOf("Switch", StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;

                if (pname.IndexOf("Rough", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    cache.FloatProps.Add(new PropDescriptor { PropId = pid, Kind = FloatPropKind.Roughness01 });
                }
                else if (pname.IndexOf("Smooth", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         pname.IndexOf("Gloss", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (pname.IndexOf("Multipl", StringComparison.OrdinalIgnoreCase) >= 0)
                        cache.FloatProps.Add(new PropDescriptor { PropId = pid, Kind = FloatPropKind.SmoothnessMultiplier });
                    else if (pname.IndexOf("_Add", StringComparison.OrdinalIgnoreCase) >= 0)
                        cache.FloatProps.Add(new PropDescriptor { PropId = pid, Kind = FloatPropKind.SmoothnessAdd });
                    else
                        cache.FloatProps.Add(new PropDescriptor { PropId = pid, Kind = FloatPropKind.Smoothness01 });
                }
                else if (pname.IndexOf("BumpScale", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         pname.IndexOf("NormalScale", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         pname.IndexOf("NormalStrength", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         pname.IndexOf("NormalIntensity", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (pname.IndexOf("Detail", StringComparison.OrdinalIgnoreCase) < 0)
                        cache.FloatProps.Add(new PropDescriptor { PropId = pid, Kind = FloatPropKind.BumpScale });
                }
            }

            _shaderCache[sid] = cache;
            return cache;
        }

        private static SurfaceCategory ClassifyMaterial(Material mat, bool hasFloatMetallic)
        {
            string name = mat.name ?? string.Empty;
            if (name.IndexOf("Metal", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Iron", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Steel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Titanium", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Brass", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Pipe", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Engine", StringComparison.OrdinalIgnoreCase) >= 0)
                return SurfaceCategory.Metal;

            if (hasFloatMetallic && mat.GetFloat(PropMetallic) >= 0.55f)
                return SurfaceCategory.Metal;

            if (name.IndexOf("Wood", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Plank", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Raft", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Wall", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Floor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Door", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Roof", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Block", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Furniture", StringComparison.OrdinalIgnoreCase) >= 0)
                return SurfaceCategory.Wood;

            if (name.IndexOf("Rock", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Stone", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Cliff", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Sand", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Terrain", StringComparison.OrdinalIgnoreCase) >= 0)
                return SurfaceCategory.Stone;

            return SurfaceCategory.Generic;
        }

        private TrackedMaterial CaptureMaterial(Material mat)
        {
            ShaderPropCache spc = GetOrDiscoverShaderProps(mat.shader);
            Texture smoothTex = spc.MetallicSmoothnessTexPropId != 0 ? mat.GetTexture(spc.MetallicSmoothnessTexPropId) : null;
            Texture diffTex = spc.DiffuseTexPropId != 0 ? mat.GetTexture(spc.DiffuseTexPropId) : null;

            if (spc.FloatProps.Count == 0 && smoothTex == null && diffTex == null)
                return null;

            TrackedMaterial tm = new TrackedMaterial
            {
                Mat = mat,
                Category = ClassifyMaterial(mat, spc.HasFloatMetallic),
                SmoothTexPropId = spc.MetallicSmoothnessTexPropId,
                OrigSmoothTex = smoothTex,
                OrigDiffuseTex = diffTex,
                HasOcclusion = mat.HasProperty(PropOcclusionStrength),
                HasColor = mat.HasProperty(PropColor),
                HasDetailNormal = mat.HasProperty(PropDetailNormalMap) && mat.HasProperty(PropDetailNormalMapScale)
            };

            for (int i = 0; i < spc.FloatProps.Count; i++)
            {
                PropDescriptor pd = spc.FloatProps[i];
                tm.FloatProps.Add(new PropBackup
                {
                    PropId = pd.PropId,
                    Kind = pd.Kind,
                    OrigValue = mat.GetFloat(pd.PropId)
                });
            }

            if (tm.HasOcclusion) tm.OrigOcclusion = mat.GetFloat(PropOcclusionStrength);
            if (tm.HasColor) tm.OrigColor = mat.GetColor(PropColor);
            if (tm.HasDetailNormal)
            {
                tm.OrigDetailNormal = mat.GetTexture(PropDetailNormalMap);
                tm.OrigDetailScale = mat.GetFloat(PropDetailNormalMapScale);
                tm.OrigDetailKeyword = mat.IsKeywordEnabled("_DETAIL_MULX2");
                tm.OrigDetailTiling = mat.GetTextureScale(PropDetailNormalMap);
            }

            if (diffTex != null) tm.OrigAniso = diffTex.anisoLevel;
            return tm;
        }

        private SmoothTexVariant GetOrBuildSmoothTexVariant(Texture origTex)
        {
            if (origTex == null) return null;
            int id = origTex.GetInstanceID();
            SmoothTexVariant cached;
            if (_texVariantCache.TryGetValue(id, out cached)) return cached;

            try
            {
                _bakesThisFrame++;
                // Cap smoothness mask bake to 256x256 (4x faster GPU readback + CPU pass + 4x less VRAM, visually identical for smoothness masks)
                int w = Mathf.Clamp(origTex.width, 64, 256);
                int h = Mathf.Clamp(origTex.height, 64, 256);

                RenderTexture rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                Graphics.Blit(origTex, rt);

                RenderTexture prev = RenderTexture.active;
                RenderTexture.active = rt;
                Texture2D readable = new Texture2D(w, h, TextureFormat.RGBA32, true, true);
                readable.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(rt);

                Color32[] src = readable.GetPixels32();
                Color32[] dryPx = new Color32[src.Length];
                Color32[] dampPx = new Color32[src.Length];
                Color32[] wetPx = new Color32[src.Length];

                for (int i = 0; i < src.Length; i++)
                {
                    Color32 c = src[i];
                    int dryA = Mathf.Clamp((int)(c.a * 1.30f + 38f), 0, 215);
                    int dampA = Mathf.Clamp((int)(c.a * 0.80f + 130f), 135, 240);
                    int wetA = Mathf.Clamp((int)(c.a * 0.20f + 215f), 220, 255);

                    dryPx[i] = new Color32(c.r, c.g, c.b, (byte)dryA);
                    dampPx[i] = new Color32(c.r, c.g, c.b, (byte)dampA);
                    wetPx[i] = new Color32(c.r, c.g, c.b, (byte)wetA);
                }

                Texture2D dryTex = readable;
                dryTex.wrapMode = origTex.wrapMode;
                dryTex.filterMode = FilterMode.Trilinear;
                dryTex.anisoLevel = 8;
                dryTex.SetPixels32(dryPx);
                dryTex.Apply(true, true);

                Texture2D dampTex = new Texture2D(w, h, TextureFormat.RGBA32, true, true);
                dampTex.wrapMode = origTex.wrapMode;
                dampTex.filterMode = FilterMode.Trilinear;
                dampTex.anisoLevel = 8;
                dampTex.SetPixels32(dampPx);
                dampTex.Apply(true, true);

                Texture2D wetTex = new Texture2D(w, h, TextureFormat.RGBA32, true, true);
                wetTex.wrapMode = origTex.wrapMode;
                wetTex.filterMode = FilterMode.Trilinear;
                wetTex.anisoLevel = 8;
                wetTex.SetPixels32(wetPx);
                wetTex.Apply(true, true);

                cached = new SmoothTexVariant
                {
                    OrigTex = origTex,
                    DryTex = dryTex,
                    DampTex = dampTex,
                    WetTex = wetTex
                };
                _texVariantCache[id] = cached;
                return cached;
            }
            catch
            {
                _texVariantCache[id] = null;
                return null;
            }
        }

        private void ApplyDryToMaterial(TrackedMaterial tm)
        {
            Material mat = tm.Mat;
            if (mat == null) return;

            float bumpBoost = _cfg.MaterialBumpBoost.Value;
            float glossBoost = _cfg.MaterialGlossinessBoost.Value;
            float detailStrength = _cfg.MicroDetailNormalStrength.Value;

            if (tm.OrigDiffuseTex != null)
            {
                tm.OrigDiffuseTex.anisoLevel = _cfg.ForceAnisotropic16x.Value ? 16 : tm.OrigAniso;
            }

            // Keep original full-resolution Metallic/PaintMask/Smoothness texture intact in DRY state!
            // (Downsampling _MetallicRPaintMaskGSmoothnessA or double-boosting smoothness turns matte iron smelters pitch-black.)
            if (tm.SmoothTexPropId != 0 && tm.OrigSmoothTex != null)
            {
                mat.SetTexture(tm.SmoothTexPropId, tm.OrigSmoothTex);
            }

            for (int i = 0; i < tm.FloatProps.Count; i++)
            {
                PropBackup p = tm.FloatProps[i];
                switch (p.Kind)
                {
                    case FloatPropKind.BumpScale:
                        if (p.OrigValue > 0.01f)
                        {
                            float catMul = tm.Category == SurfaceCategory.Stone ? 1.20f : 1.05f;
                            mat.SetFloat(p.PropId, Mathf.Clamp(p.OrigValue * bumpBoost * catMul, 0.1f, 3.0f));
                        }
                        break;
                    case FloatPropKind.Smoothness01:
                        {
                            float dryTarget;
                            switch (tm.Category)
                            {
                                case SurfaceCategory.Metal:
                                    // Keep matte/brushed iron realistic (never mirror-black!)
                                    dryTarget = Mathf.Clamp(p.OrigValue + glossBoost * 0.08f, 0.20f, 0.68f);
                                    break;
                                case SurfaceCategory.Wood:
                                    // Higher dry wood roughness (lower smoothness) for natural matte planks & bigger dry/wet contrast
                                    dryTarget = Mathf.Clamp(p.OrigValue - 0.10f + glossBoost * 0.04f, 0.08f, 0.34f);
                                    break;
                                case SurfaceCategory.Stone:
                                    dryTarget = Mathf.Clamp(p.OrigValue + glossBoost * 0.10f, 0.14f, 0.48f);
                                    break;
                                default:
                                    dryTarget = Mathf.Clamp(p.OrigValue + glossBoost * 0.14f, 0.20f, 0.68f);
                                    break;
                            }
                            mat.SetFloat(p.PropId, dryTarget);
                        }
                        break;
                    case FloatPropKind.SmoothnessMultiplier:
                        {
                            if (tm.Category == SurfaceCategory.Wood)
                            {
                                mat.SetFloat(p.PropId, Mathf.Clamp(p.OrigValue * (0.72f + glossBoost * 0.06f), 0.18f, 0.88f));
                            }
                            else
                            {
                                float mulGain = tm.Category == SurfaceCategory.Metal ? 0.12f : 0.28f;
                                float maxMul = tm.Category == SurfaceCategory.Metal ? 1.18f : 1.50f;
                                mat.SetFloat(p.PropId, Mathf.Clamp(p.OrigValue * (1f + glossBoost * mulGain), 0.2f, maxMul));
                            }
                        }
                        break;
                    case FloatPropKind.SmoothnessAdd:
                        {
                            if (tm.Category == SurfaceCategory.Wood)
                            {
                                mat.SetFloat(p.PropId, Mathf.Clamp(p.OrigValue - 0.08f, -0.5f, 0.12f));
                            }
                            else
                            {
                                float addGain = tm.Category == SurfaceCategory.Metal ? 0.06f : 0.18f;
                                float maxAdd = tm.Category == SurfaceCategory.Metal ? 0.18f : 0.40f;
                                mat.SetFloat(p.PropId, Mathf.Clamp(p.OrigValue + glossBoost * addGain, -0.5f, maxAdd));
                            }
                        }
                        break;
                    case FloatPropKind.Roughness01:
                        {
                            if (tm.Category == SurfaceCategory.Wood)
                            {
                                // Explicitly raise dry wood roughness
                                mat.SetFloat(p.PropId, Mathf.Clamp(p.OrigValue + 0.14f, 0.50f, 0.96f));
                            }
                            else
                            {
                                float minRough = tm.Category == SurfaceCategory.Metal ? 0.28f : 0.18f;
                                float subGain = tm.Category == SurfaceCategory.Metal ? 0.06f : 0.12f;
                                mat.SetFloat(p.PropId, Mathf.Clamp(p.OrigValue - glossBoost * subGain, minRough, 0.95f));
                            }
                        }
                        break;
                }
            }

            if (tm.HasOcclusion)
                mat.SetFloat(PropOcclusionStrength, Mathf.Clamp01(tm.OrigOcclusion * 1.15f));

            if (tm.HasDetailNormal && tm.OrigDetailNormal == null && _microNormalTex != null)
            {
                bool wantsDetail = detailStrength > 0.01f && tm.Category != SurfaceCategory.Metal;
                if (wantsDetail)
                {
                    mat.SetTexture(PropDetailNormalMap, _microNormalTex);
                    mat.SetTextureScale(PropDetailNormalMap, new Vector2(8f, 8f));
                    mat.SetFloat(PropDetailNormalMapScale, detailStrength);
                    mat.EnableKeyword("_DETAIL_MULX2");
                    tm.InjectedDetail = true;
                }
                else if (tm.InjectedDetail)
                {
                    mat.SetTexture(PropDetailNormalMap, null);
                    mat.SetTextureScale(PropDetailNormalMap, tm.OrigDetailTiling);
                    mat.SetFloat(PropDetailNormalMapScale, tm.OrigDetailScale);
                    if (!tm.OrigDetailKeyword) mat.DisableKeyword("_DETAIL_MULX2");
                    tm.InjectedDetail = false;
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

        public void DisposeGeneratedTextures()
        {
            foreach (var kv in _texVariantCache)
            {
                SmoothTexVariant v = kv.Value;
                if (v == null) continue;
                if (v.DryTex != null) UnityEngine.Object.Destroy(v.DryTex);
                if (v.DampTex != null) UnityEngine.Object.Destroy(v.DampTex);
                if (v.WetTex != null) UnityEngine.Object.Destroy(v.WetTex);
            }
            _texVariantCache.Clear();

            if (_microNormalTex != null)
            {
                UnityEngine.Object.Destroy(_microNormalTex);
                _microNormalTex = null;
            }
        }

        private void EnsureMicroNormalTexture()
        {
            if (_microNormalTex != null) return;

            const int size = 128;
            float[] height = new float[size * size];

            for (int y = 0; y < size; y++)
            {
                float v = (float)y / size;
                for (int x = 0; x < size; x++)
                {
                    float u = (float)x / size;
                    float h = 0f;
                    h += 0.45f * Mathf.Sin((u * 4f + Mathf.Sin(v * Mathf.PI * 2f) * 0.15f) * Mathf.PI * 2f);
                    h += 0.30f * Mathf.Sin((u * 12f + v * 2f) * Mathf.PI * 2f);
                    h += 0.25f * HashPeriodic(x, y, size);
                    height[y * size + x] = h;
                }
            }

            _microNormalTex = new Texture2D(size, size, TextureFormat.RGBA32, true, true);
            _microNormalTex.wrapMode = TextureWrapMode.Repeat;
            _microNormalTex.filterMode = FilterMode.Trilinear;
            _microNormalTex.anisoLevel = 8;

            Color[] pixels = new Color[size * size];
            const float strength = 0.85f;
            for (int y = 0; y < size; y++)
            {
                int ym = (y - 1 + size) % size;
                int yp = (y + 1) % size;
                for (int x = 0; x < size; x++)
                {
                    int xm = (x - 1 + size) % size;
                    int xp = (x + 1) % size;

                    float dx = (height[y * size + xp] - height[y * size + xm]) * strength;
                    float dy = (height[yp * size + x] - height[ym * size + x]) * strength;
                    Vector3 n = new Vector3(-dx, -dy, 1f).normalized;

                    pixels[y * size + x] = new Color(n.x * 0.5f + 0.5f, n.y * 0.5f + 0.5f, n.z * 0.5f + 0.5f, n.x * 0.5f + 0.5f);
                }
            }

            _microNormalTex.SetPixels(pixels);
            _microNormalTex.Apply(true, true);
        }

        private static float HashPeriodic(int x, int y, int period)
        {
            int px = x % period;
            int py = y % period;
            int n = px * 374761393 + py * 668265263;
            n = (n ^ (n >> 13)) * 1274126177;
            return ((n ^ (n >> 16)) & 0x7fffffff) / 2147483647f * 2f - 1f;
        }
    }
}
