using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace RaftAAALighting
{
    /// <summary>
    /// Renders translucent sky-reflecting rainwater puddles (1 draw call) and expanding raindrop
    /// impact ripple rings (1 draw call) on exposed horizontal decks, rigidly anchored to
    /// GameManager.lockedPivot so puddles & ripples pitch, roll, and bob 1:1 with the wooden planks.
    ///
    /// Shader safety:
    /// - Uses Unity's built-in zero-keyword transparent shader ("Sprites/Default" with fallbacks)
    ///   for BOTH puddles and ripples so Unity's player shader stripper can NEVER turn them into opaque black quads.
    /// - Supports full per-vertex Color32 alpha for smooth distance fade-in (zero pop-in!) and roof-eave feathering.
    /// </summary>
    public sealed class DeckPuddleAndRippleManager
    {
        private const int MaxPuddleQuads = 480;
        private const float PuddleRadiusMeters = 24f;
        private const float PuddleFadeStartMeters = 17f;
        private const float RippleRadiusMeters = 18f;

        private static readonly int PropColor = Shader.PropertyToID("_Color");
        private static readonly int PropTintColor = Shader.PropertyToID("_TintColor");
        private static readonly int PropMainTex = Shader.PropertyToID("_MainTex");
        private static readonly int PropPuddleParams = Shader.PropertyToID("_PuddleParams");
        private static readonly int PropPuddleShapeParams = Shader.PropertyToID("_PuddleShapeParams");
        private static readonly int IdPuddleSceneRT = Shader.PropertyToID("_RaftAAA_PuddleSceneTex");

        private readonly ModConfig _cfg;
        private readonly WeatherAtmosphereTracker _weather;
        private readonly RainOcclusionManager _rainOcclusion;

        private readonly List<RainOcclusionManager.DeckSample> _deckSamples = new List<RainOcclusionManager.DeckSample>(768);
        private readonly List<RainOcclusionManager.DeckSample> _puddleSamples = new List<RainOcclusionManager.DeckSample>(384);

        // Pre-allocated mesh buffers (zero per-rebuild GC)
        private readonly List<Vector3> _verts = new List<Vector3>(MaxPuddleQuads * 4);
        private readonly List<Vector3> _norms = new List<Vector3>(MaxPuddleQuads * 4);
        private readonly List<Color32> _colors = new List<Color32>(MaxPuddleQuads * 4);
        private readonly List<Vector2> _uvs = new List<Vector2>(MaxPuddleQuads * 4);
        private readonly List<int> _tris = new List<int>(MaxPuddleQuads * 6);

        private GameObject _rootObj;
        private MeshFilter _puddleFilter;
        private MeshRenderer _puddleRenderer;
        private Mesh _puddleMesh;
        private Material _puddleMat;

        private GameObject _rippleObj;
        private ParticleSystem _ripplePS;
        private ParticleSystemRenderer _rippleRenderer;
        private Material _rippleMat;

        private Texture2D _puddleMaskAtlas;
        private Texture2D _rippleRingTex;
        private bool _assetsBuilt;
        private bool _usingSSRShader;

        // Lightweight half-res scene color capture at BeforeForwardAlpha for real-time puddle SSR (zero cost when dry!)
        private CommandBuffer _sceneCopyCmd;
        private Camera _attachedSceneCam;
        private RenderTexture _puddleSceneRT;
        private int _lastCopyW;
        private int _lastCopyH;

        private Transform _currentParent;
        private Vector3 _lastBuildCamAnchorPos;
        private int _lastGridRevision = -1;
        private float _lastRebuildTime = -99f;
        private float _emitAccumulator;
        private System.Random _rng = new System.Random(1337);

        public int ActivePuddleCount { get; private set; }
        public int ActiveRippleCount { get { return _ripplePS != null ? _ripplePS.particleCount : 0; } }
        public int AdaptiveSsrStepsOverride { get; set; }

        public DeckPuddleAndRippleManager(ModConfig cfg, WeatherAtmosphereTracker weather, RainOcclusionManager rainOcclusion)
        {
            _cfg = cfg;
            _weather = weather;
            _rainOcclusion = rainOcclusion;
        }

        public void MarkDirty()
        {
            _lastGridRevision = -1;
            _lastRebuildTime = -99f;
        }

        public void OnSceneLoaded()
        {
            DetachSceneCopyCmd();
            DestroySceneObjects();
            _deckSamples.Clear();
            _puddleSamples.Clear();
            _currentParent = null;
            _lastGridRevision = -1;
            _lastRebuildTime = -99f;
            _emitAccumulator = 0f;
            ActivePuddleCount = 0;
        }

        public void Dispose()
        {
            DetachSceneCopyCmd();
            if (_sceneCopyCmd != null) { _sceneCopyCmd.Dispose(); _sceneCopyCmd = null; }
            DestroySceneObjects();

            if (_puddleMat != null) { UnityEngine.Object.Destroy(_puddleMat); _puddleMat = null; }
            if (_rippleMat != null) { UnityEngine.Object.Destroy(_rippleMat); _rippleMat = null; }
            if (_puddleMaskAtlas != null) { UnityEngine.Object.Destroy(_puddleMaskAtlas); _puddleMaskAtlas = null; }
            if (_rippleRingTex != null) { UnityEngine.Object.Destroy(_rippleRingTex); _rippleRingTex = null; }
            _assetsBuilt = false;
            _usingSSRShader = false;
        }

        private void DestroySceneObjects()
        {
            if (_puddleMesh != null) { UnityEngine.Object.Destroy(_puddleMesh); _puddleMesh = null; }
            if (_rippleObj != null) { UnityEngine.Object.Destroy(_rippleObj); _rippleObj = null; }
            if (_rootObj != null) { UnityEngine.Object.Destroy(_rootObj); _rootObj = null; }
            _puddleFilter = null;
            _puddleRenderer = null;
            _ripplePS = null;
            _rippleRenderer = null;
        }

        public void Tick(Camera cam)
        {
            if (cam == null || _weather == null || _rainOcclusion == null)
            {
                SetVisible(false);
                return;
            }

            if (!_cfg.EnableDeckPuddlesAndRipples.Value)
            {
                SetVisible(false);
                ActivePuddleCount = 0;
                return;
            }

            float wetness = Mathf.Clamp01(_weather.Wetness * _cfg.RainWetnessIntensity.Value);
            float rainFactor = _weather.RainFactor;

            // Smooth linear puddle fade-in starts once deck gets damp (> 0.08), evaporates cleanly back to 0
            float puddleAlpha = Mathf.Clamp01(Mathf.InverseLerp(0.08f, 0.85f, wetness));
            if (puddleAlpha <= 0.01f && rainFactor <= 0.05f)
            {
                SetVisible(false);
                DetachSceneCopyCmd();
                ActivePuddleCount = 0;
                return;
            }

            EnsureAssetsAndObjects();
            if (_rootObj == null || _puddleMat == null) return;

            if (_usingSSRShader && puddleAlpha > 0.01f)
            {
                EnsureSceneCopyAttached(cam);
            }
            else
            {
                DetachSceneCopyCmd();
            }

            SyncParentTransform();

            float now = Time.unscaledTime;
            Vector3 camWorld = cam.transform.position;
            Vector3 camAnchor = _currentParent != null
                ? _currentParent.InverseTransformPoint(camWorld)
                : camWorld;

            // Rebuild smoothly ahead of the player whenever they move 2.5m or new heightmap cells finish sampling
            bool movedFar = (camAnchor - _lastBuildCamAnchorPos).sqrMagnitude > (2.5f * 2.5f);
            bool gridChanged = _rainOcclusion.GridRevision != _lastGridRevision && (now - _lastRebuildTime >= 0.30f);
            bool staleRefresh = (now - _lastRebuildTime >= 2.5f);

            if (movedFar || gridChanged || staleRefresh)
            {
                RebuildPuddleMesh(camWorld, camAnchor, now);
            }

            Vector3 camFwdAnchor = _currentParent != null
                ? _currentParent.InverseTransformDirection(cam.transform.forward)
                : cam.transform.forward;
            camFwdAnchor.y = 0f;
            if (camFwdAnchor.sqrMagnitude > 0.0001f) camFwdAnchor.Normalize();

            Color skyReflectTint = ComputeSkyReflectionTint();
            UpdatePuddleMaterial(puddleAlpha, rainFactor, skyReflectTint);
            UpdateRaindropRipples(puddleAlpha, rainFactor, camAnchor, camFwdAnchor, skyReflectTint);
        }

        private void EnsureSceneCopyAttached(Camera cam)
        {
            if (cam == null) return;
            if (_sceneCopyCmd == null)
            {
                _sceneCopyCmd = new CommandBuffer();
                _sceneCopyCmd.name = "RaftAAA_PuddleSceneCopy";
            }

            if (_attachedSceneCam != cam)
            {
                DetachSceneCopyCmd();
                cam.AddCommandBuffer(CameraEvent.BeforeForwardAlpha, _sceneCopyCmd);
                _attachedSceneCam = cam;
                _lastCopyW = 0;
            }

            int hw = Mathf.Max(64, cam.pixelWidth / 2);
            int hh = Mathf.Max(64, cam.pixelHeight / 2);
            if (hw != _lastCopyW || hh != _lastCopyH || _puddleSceneRT == null || _sceneCopyCmd.sizeInBytes == 0)
            {
                _lastCopyW = hw;
                _lastCopyH = hh;
                RenderTextureFormat fmt = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RGB111110Float)
                    ? RenderTextureFormat.RGB111110Float
                    : RenderTextureFormat.ARGBHalf;

                if (_puddleSceneRT != null)
                {
                    _puddleSceneRT.Release();
                    UnityEngine.Object.Destroy(_puddleSceneRT);
                }
                _puddleSceneRT = new RenderTexture(hw, hh, 0, fmt, RenderTextureReadWrite.Linear);
                _puddleSceneRT.name = "RaftAAA_PuddleSceneRT";
                _puddleSceneRT.filterMode = FilterMode.Bilinear;
                _puddleSceneRT.wrapMode = TextureWrapMode.Clamp;
                _puddleSceneRT.useMipMap = false;
                _puddleSceneRT.hideFlags = HideFlags.DontSave;
                _puddleSceneRT.Create();

                _sceneCopyCmd.Clear();
                _sceneCopyCmd.Blit(BuiltinRenderTextureType.CameraTarget, new RenderTargetIdentifier(_puddleSceneRT));
                _sceneCopyCmd.SetGlobalTexture(IdPuddleSceneRT, new RenderTargetIdentifier(_puddleSceneRT));
            }
        }

        private void DetachSceneCopyCmd()
        {
            if (_attachedSceneCam != null && _sceneCopyCmd != null)
            {
                try { _attachedSceneCam.RemoveCommandBuffer(CameraEvent.BeforeForwardAlpha, _sceneCopyCmd); } catch { }
            }
            _attachedSceneCam = null;
            if (_sceneCopyCmd != null) _sceneCopyCmd.Clear();
            if (_puddleSceneRT != null)
            {
                _puddleSceneRT.Release();
                UnityEngine.Object.Destroy(_puddleSceneRT);
                _puddleSceneRT = null;
            }
            _lastCopyW = 0;
            _lastCopyH = 0;
        }

        private void SetVisible(bool visible)
        {
            if (_puddleRenderer != null && _puddleRenderer.enabled != visible)
            {
                _puddleRenderer.enabled = visible;
            }
            if (!visible)
            {
                _emitAccumulator = 0f;
                if (_ripplePS != null && _ripplePS.particleCount > 0)
                {
                    _ripplePS.Clear();
                }
                if (_rippleRenderer != null && _rippleRenderer.enabled)
                {
                    _rippleRenderer.enabled = false;
                }
            }
        }

        private void SyncParentTransform()
        {
            Transform desiredParent = _rainOcclusion.AnchorTransform;
            if (desiredParent != _currentParent)
            {
                _currentParent = desiredParent;
                _rootObj.transform.SetParent(_currentParent, false);
                _rootObj.transform.localPosition = Vector3.zero;
                _rootObj.transform.localRotation = Quaternion.identity;
                _rootObj.transform.localScale = Vector3.one;
                _lastGridRevision = -1;
                if (_ripplePS != null) _ripplePS.Clear();
            }
        }

        private void RebuildPuddleMesh(Vector3 camWorld, Vector3 camAnchor, float now)
        {
            _lastRebuildTime = now;
            _lastGridRevision = _rainOcclusion.GridRevision;
            _lastBuildCamAnchorPos = camAnchor;

            _rainOcclusion.CollectExposedFlatDeckCells(camWorld, PuddleRadiusMeters, _deckSamples);
            _puddleSamples.Clear();
            _verts.Clear();
            _norms.Clear();
            _colors.Clear();
            _uvs.Clear();
            _tris.Clear();

            if (_deckSamples.Count == 0)
            {
                _puddleMesh.Clear();
                if (_puddleRenderer != null) _puddleRenderer.enabled = false;
                ActivePuddleCount = 0;
                return;
            }

            float coverage = Mathf.Clamp(_cfg.DeckPuddleCoverage.Value, 0.1f, 1.0f);
            float threshold = Mathf.Lerp(0.58f, 0.14f, coverage);
            int quadCount = 0;

            for (int i = 0; i < _deckSamples.Count && quadCount < MaxPuddleQuads; i++)
            {
                RainOcclusionManager.DeckSample s = _deckSamples[i];
                if (s.SkyExposure < 0.28f) continue;

                float cluster = SmoothClusterNoise(s.CellX * 0.42f, s.CellZ * 0.42f);
                if (cluster >= threshold)
                {
                    _puddleSamples.Add(s);
                }

                float dx = s.LocalX - camAnchor.x;
                float dz = s.LocalZ - camAnchor.z;
                float dist = Mathf.Sqrt(dx * dx + dz * dz);
                float distFade = 1f - SmoothRange(PuddleFadeStartMeters, PuddleRadiusMeters, dist);
                float eaveFade = SmoothRange(0.28f, 0.96f, s.SkyExposure);
                float scaleFade = distFade * eaveFade;
                if (scaleFade < 0.04f) continue;

                if (_usingSSRShader)
                {
                    // Exact 0.75m x 0.75m NON-OVERLAPPING seamless deck tiles (Overdraw = 1.0 -> ZERO overlapping ghosting!)
                    // Organic continuous puddle boundaries are evaluated per-pixel in Raft-local XZ by ReflectiveDeckPuddles.shader.
                    const float tileHalf = 0.375f;
                    float cx = s.LocalX;
                    float cy = s.LocalY + 0.014f;
                    float cz = s.LocalZ;
                    byte aByte = (byte)Mathf.Clamp((int)(scaleFade * 255f), 0, 255);
                    if (aByte < 4) continue;

                    Color32 vCol = new Color32(255, 255, 255, aByte);
                    int vBase = _verts.Count;
                    _verts.Add(new Vector3(cx - tileHalf, cy, cz - tileHalf));
                    _verts.Add(new Vector3(cx + tileHalf, cy, cz - tileHalf));
                    _verts.Add(new Vector3(cx + tileHalf, cy, cz + tileHalf));
                    _verts.Add(new Vector3(cx - tileHalf, cy, cz + tileHalf));

                    _norms.Add(Vector3.up);
                    _norms.Add(Vector3.up);
                    _norms.Add(Vector3.up);
                    _norms.Add(Vector3.up);

                    _colors.Add(vCol);
                    _colors.Add(vCol);
                    _colors.Add(vCol);
                    _colors.Add(vCol);

                    _uvs.Add(new Vector2(0f, 0f));
                    _uvs.Add(new Vector2(1f, 0f));
                    _uvs.Add(new Vector2(1f, 1f));
                    _uvs.Add(new Vector2(0f, 1f));

                    _tris.Add(vBase + 0);
                    _tris.Add(vBase + 2);
                    _tris.Add(vBase + 1);
                    _tris.Add(vBase + 0);
                    _tris.Add(vBase + 3);
                    _tris.Add(vBase + 2);

                    quadCount++;
                    continue;
                }

                // Legacy Sprites/Default fallback path
                if (cluster < threshold) continue;

                uint h = HashCell(s.CellX, s.CellZ);
                float jx = (((h & 0xFFu) / 255f) - 0.5f) * 0.28f;
                float jz = ((((h >> 8) & 0xFFu) / 255f) - 0.5f) * 0.28f;
                float sizeJitter = 0.90f + (((h >> 16) & 0xFFu) / 255f) * 0.45f;

                float strength = Mathf.InverseLerp(threshold, 1.0f, cluster);
                float halfSize = Mathf.Lerp(0.62f, 1.05f, strength) * sizeJitter * Mathf.Lerp(0.72f, 1.0f, s.SkyExposure);

                float lcx = s.LocalX + jx;
                float lcy = s.LocalY + 0.015f + (quadCount & 3) * 0.0005f;
                float lcz = s.LocalZ + jz;

                halfSize *= Mathf.Lerp(0.20f, 1.0f, scaleFade);

                float depthAlpha = Mathf.Lerp(0.60f, 1.0f, strength) * scaleFade;
                byte laByte = (byte)Mathf.Clamp((int)(depthAlpha * 255f), 0, 255);
                if (laByte < 4) continue;

                Color32 lvCol = new Color32(255, 255, 255, laByte);

                int tile = (int)((h >> 24) & 3u);
                int rot = (int)((h >> 26) & 3u);
                float u0 = (tile & 1) * 0.5f + 0.01f;
                float v0 = ((tile >> 1) & 1) * 0.5f + 0.01f;
                float u1 = u0 + 0.48f;
                float v1 = v0 + 0.48f;

                int lvBase = _verts.Count;
                _verts.Add(new Vector3(lcx - halfSize, lcy, lcz - halfSize));
                _verts.Add(new Vector3(lcx + halfSize, lcy, lcz - halfSize));
                _verts.Add(new Vector3(lcx + halfSize, lcy, lcz + halfSize));
                _verts.Add(new Vector3(lcx - halfSize, lcy, lcz + halfSize));

                _norms.Add(Vector3.up);
                _norms.Add(Vector3.up);
                _norms.Add(Vector3.up);
                _norms.Add(Vector3.up);

                _colors.Add(lvCol);
                _colors.Add(lvCol);
                _colors.Add(lvCol);
                _colors.Add(lvCol);

                Vector2 c0 = new Vector2(u0, v0);
                Vector2 c1 = new Vector2(u1, v0);
                Vector2 c2 = new Vector2(u1, v1);
                Vector2 c3 = new Vector2(u0, v1);
                if (rot == 0) { _uvs.Add(c0); _uvs.Add(c1); _uvs.Add(c2); _uvs.Add(c3); }
                else if (rot == 1) { _uvs.Add(c1); _uvs.Add(c2); _uvs.Add(c3); _uvs.Add(c0); }
                else if (rot == 2) { _uvs.Add(c2); _uvs.Add(c3); _uvs.Add(c0); _uvs.Add(c1); }
                else { _uvs.Add(c3); _uvs.Add(c0); _uvs.Add(c1); _uvs.Add(c2); }

                _tris.Add(lvBase + 0);
                _tris.Add(lvBase + 2);
                _tris.Add(lvBase + 1);
                _tris.Add(lvBase + 0);
                _tris.Add(lvBase + 3);
                _tris.Add(lvBase + 2);

                quadCount++;
            }

            _puddleMesh.Clear();
            if (quadCount > 0)
            {
                _puddleMesh.SetVertices(_verts);
                _puddleMesh.SetNormals(_norms);
                _puddleMesh.SetColors(_colors);
                _puddleMesh.SetUVs(0, _uvs);
                _puddleMesh.SetTriangles(_tris, 0, true);
                _puddleMesh.RecalculateBounds();
            }

            ActivePuddleCount = quadCount;
        }

        private Color ComputeSkyReflectionTint()
        {
            // Derive a sky/moonlight water-reflection tint from live ambient sky & fog
            Color sky = RenderSettings.ambientSkyColor;
            Color fog = RenderSettings.fog ? RenderSettings.fogColor : sky;
            Color blended = Color.Lerp(sky, fog, 0.50f);

            float night = _weather != null ? _weather.NightFactor : 0f;
            float boost = Mathf.Lerp(1.35f, 0.72f, night);
            float minLuma = Mathf.Lerp(0.36f, 0.045f, night);

            float r = Mathf.Clamp(Mathf.Max(blended.r * boost, minLuma * 0.80f), 0.03f, 0.90f);
            float g = Mathf.Clamp(Mathf.Max(blended.g * boost, minLuma * 0.92f), 0.04f, 0.94f);
            float b = Mathf.Clamp(Mathf.Max(blended.b * boost * 1.10f, minLuma * 1.15f), 0.06f, 0.98f);
            return new Color(r, g, b, 1f);
        }

        private void UpdatePuddleMaterial(float puddleAlpha, float rainFactor, Color skyTint)
        {
            bool show = ActivePuddleCount > 0 && puddleAlpha > 0.01f;
            if (_puddleRenderer != null && _puddleRenderer.enabled != show)
            {
                _puddleRenderer.enabled = show;
            }
            if (!show) return;

            float intensity = Mathf.Clamp(_cfg.DeckPuddleIntensity.Value, 0.1f, 1.5f);

            if (_usingSSRShader)
            {
                QualityPreset preset = _cfg.ActivePreset.Value;
                int ssrSteps = preset == QualityPreset.AAAUltra ? 16
                    : (preset == QualityPreset.HighFPS144 || preset == QualityPreset.Performance ? 8 : 10);
                if (AdaptiveSsrStepsOverride > 0)
                    ssrSteps = Mathf.Min(ssrSteps, AdaptiveSsrStepsOverride);
                _puddleMat.SetColor(PropColor, skyTint.linear);
                _puddleMat.SetVector(PropPuddleParams, new Vector4(puddleAlpha, rainFactor, intensity, Time.time));
                _puddleMat.SetVector(PropPuddleShapeParams, new Vector4(Mathf.Clamp(_cfg.DeckPuddleCoverage.Value, 0.1f, 1.0f), ssrSteps, 0f, 0f));
                return;
            }

            // Fallback path (legacy Sprites/Default if shader bundle unavailable)
            float finalAlpha = Mathf.Clamp(puddleAlpha * 0.44f * intensity, 0f, 0.65f);

            if (_puddleMat.HasProperty(PropTintColor))
            {
                _puddleMat.SetColor(PropTintColor, new Color(
                    Mathf.Clamp01(skyTint.r * 0.60f),
                    Mathf.Clamp01(skyTint.g * 0.64f),
                    Mathf.Clamp01(skyTint.b * 0.70f),
                    Mathf.Clamp01(finalAlpha * 0.50f)));
            }
            else if (_puddleMat.HasProperty(PropColor))
            {
                _puddleMat.SetColor(PropColor, new Color(skyTint.r, skyTint.g, skyTint.b, finalAlpha));
            }
        }

        private void UpdateRaindropRipples(float puddleAlpha, float rainFactor, Vector3 camAnchor, Vector3 camFwdAnchor, Color skyTint)
        {
            if (_ripplePS == null) return;

            bool canEmit = _weather != null && _weather.IsActivelyRaining && rainFactor > 0.15f && puddleAlpha > 0.08f;
            if (!canEmit)
            {
                _emitAccumulator = 0f;
                if (_rippleRenderer != null && _ripplePS.particleCount == 0 && _rippleRenderer.enabled)
                {
                    _rippleRenderer.enabled = false;
                }
                return;
            }

            if (_rippleRenderer != null && !_rippleRenderer.enabled)
            {
                _rippleRenderer.enabled = true;
            }

            int poolCount = _puddleSamples.Count;
            int deckCount = _deckSamples.Count;
            if (poolCount == 0 && deckCount == 0) return;

            // Samples are ordered nearest-first by concentric rings! Focus emission on the close/visible deck around player
            int nearPoolLimit = Mathf.Min(poolCount, 180);
            int nearDeckLimit = Mathf.Min(deckCount, 280);

            float rainFade = Mathf.InverseLerp(0.15f, 0.55f, rainFactor);
            float areaFactor = Mathf.Clamp01((nearPoolLimit * 1.4f + nearDeckLimit * 0.4f) / 30f);
            float intensity = Mathf.Clamp(_cfg.DeckPuddleIntensity.Value, 0.3f, 1.5f);
            // Lively maritime downpour across wet decks & puddles, scaled smoothly by active rain strength
            float rate = Mathf.Lerp(55f, 220f, rainFactor) * areaFactor * intensity * rainFade;
            _emitAccumulator += rate * Mathf.Min(Time.deltaTime, 0.05f);

            int toEmit = Mathf.Min(24, (int)_emitAccumulator);
            if (toEmit <= 0) return;
            _emitAccumulator -= toEmit;

            float maxRippleDistSq = RippleRadiusMeters * RippleRadiusMeters;

            // Subtle moonlight glint on rainy nights (never neon-bright on dark decks!), crisp silver-white in rainy daylight
            float night = _weather != null ? _weather.NightFactor : 0f;
            float nightScale = Mathf.Lerp(0.88f, 0.28f, night);
            Color ringCol = Color.Lerp(skyTint, Color.white, Mathf.Lerp(0.72f, 0.40f, night)) * nightScale;
            byte rr = (byte)Mathf.Clamp((int)(ringCol.r * 255f), 26, 255);
            byte rg = (byte)Mathf.Clamp((int)(ringCol.g * 255f), 32, 255);
            byte rb = (byte)Mathf.Clamp((int)(ringCol.b * 255f), 44, 255);

            int attempts = toEmit * 3;
            int emitted = 0;

            for (int i = 0; i < attempts && emitted < toEmit; i++)
            {
                bool usePuddle = nearPoolLimit > 0 && (nearDeckLimit == 0 || _rng.NextDouble() < 0.72);
                // Bias index toward smaller indices (closer concentric rings) via squared random
                double u = _rng.NextDouble();
                double biased = u * u * 0.75 + u * 0.25;
                RainOcclusionManager.DeckSample sample = usePuddle
                    ? _puddleSamples[Mathf.Min(nearPoolLimit - 1, (int)(biased * nearPoolLimit))]
                    : _deckSamples[Mathf.Min(nearDeckLimit - 1, (int)(biased * nearDeckLimit))];

                float dx = sample.LocalX - camAnchor.x;
                float dz = sample.LocalZ - camAnchor.z;
                float distSq = dx * dx + dz * dz;
                if (distSq > maxRippleDistSq) continue;

                // Focus ~80% of ripples in the player's forward view hemisphere so wet decks in front are always lively!
                if (distSq > 2.25f)
                {
                    float dot = dx * camFwdAnchor.x + dz * camFwdAnchor.z;
                    if (dot < -0.15f && _rng.NextDouble() < 0.80) continue;
                }

                float dist = Mathf.Sqrt(distSq);
                float distFade = 1f - SmoothRange(12f, RippleRadiusMeters, dist);

                float jx = ((float)_rng.NextDouble() - 0.5f) * 0.65f;
                float jz = ((float)_rng.NextDouble() - 0.5f) * 0.65f;
                float size = usePuddle
                    ? (0.45f + (float)_rng.NextDouble() * 0.35f)
                    : (0.30f + (float)_rng.NextDouble() * 0.22f);
                float life = usePuddle
                    ? (0.46f + (float)_rng.NextDouble() * 0.24f)
                    : (0.32f + (float)_rng.NextDouble() * 0.18f);

                float baseAlpha = Mathf.Clamp01((usePuddle ? 0.88f : 0.60f) * distFade * intensity * rainFade);
                byte alphaByte = (byte)Mathf.Clamp((int)(baseAlpha * 255f), 0, 255);
                if (alphaByte < 8) continue;

                ParticleSystem.EmitParams ep = new ParticleSystem.EmitParams();
                ep.position = new Vector3(sample.LocalX + jx, sample.LocalY + 0.028f, sample.LocalZ + jz);
                ep.velocity = Vector3.zero;
                ep.rotation3D = new Vector3(90f, 0f, 0f);
                ep.startSize = size;
                ep.startLifetime = life;
                ep.startColor = new Color32(rr, rg, rb, alphaByte);
                _ripplePS.Emit(ep, 1);
                emitted++;
            }
        }

        private void EnsureAssetsAndObjects()
        {
            if (!_assetsBuilt)
            {
                _puddleMaskAtlas = BuildPuddleMaskAtlas();
                _rippleRingTex = BuildRippleRingTexture();

                // Prefer custom Screen-Space Reflective Puddle shader from embedded bundle!
                Shader ssrPuddleShader = null;
                AssetBundle bundle = CachedPointShadowManager.GetOrLoadSharedBundle();
                if (bundle != null)
                {
                    ssrPuddleShader = bundle.LoadAsset<Shader>("Assets/Shaders/ReflectiveDeckPuddles.shader");
                    if (ssrPuddleShader == null) ssrPuddleShader = bundle.LoadAsset<Shader>("ReflectiveDeckPuddles");
                }

                if (ssrPuddleShader != null && ssrPuddleShader.isSupported)
                {
                    _puddleMat = new Material(ssrPuddleShader);
                    _puddleMat.name = "RaftAAA_ReflectiveDeckPuddleMat";
                    _puddleMat.hideFlags = HideFlags.DontSave;
                    _puddleMat.SetTexture(PropMainTex, _puddleMaskAtlas);
                    _puddleMat.renderQueue = 2980;
                    _usingSSRShader = true;
                    if (RaftAAALightingPlugin.Log != null)
                        RaftAAALightingPlugin.Log.LogInfo("DeckPuddleAndRippleManager: Real-time SSR ReflectiveDeckPuddles shader active!");
                }
                else
                {
                    _puddleMat = CreateParticleTransparentMaterial("RaftAAA_DeckPuddleMat", _puddleMaskAtlas, false, 3000);
                    _usingSSRShader = false;
                }

                _rippleMat = CreateParticleTransparentMaterial("RaftAAA_DeckRippleMat", _rippleRingTex, true, 3010);
                _assetsBuilt = true;
            }

            if (_rootObj == null)
            {
                _rootObj = new GameObject("RaftAAA_DeckPuddles");
                _rootObj.hideFlags = HideFlags.DontSave;

                _puddleFilter = _rootObj.AddComponent<MeshFilter>();
                _puddleRenderer = _rootObj.AddComponent<MeshRenderer>();
                _puddleMesh = new Mesh { name = "RaftAAA_DeckPuddleMesh" };
                _puddleMesh.MarkDynamic();
                _puddleFilter.sharedMesh = _puddleMesh;
                _puddleRenderer.sharedMaterial = _puddleMat;
                _puddleRenderer.shadowCastingMode = ShadowCastingMode.Off;
                _puddleRenderer.receiveShadows = false;
                _puddleRenderer.enabled = false;

                // Child horizontal ripple ParticleSystem (moves & tilts with lockedPivot!)
                _rippleObj = new GameObject("RaftAAA_DeckRipples");
                _rippleObj.hideFlags = HideFlags.DontSave;
                _rippleObj.transform.SetParent(_rootObj.transform, false);

                _ripplePS = _rippleObj.AddComponent<ParticleSystem>();
                _ripplePS.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);

                ParticleSystem.MainModule main = _ripplePS.main;
                main.loop = true;
                main.playOnAwake = false;
                main.maxParticles = 384;
                main.simulationSpace = ParticleSystemSimulationSpace.Local;
                main.startSpeed = 0f;
                main.startLifetime = 0.48f;
                main.startSize = 0.42f;
                main.startRotation3D = true;

                ParticleSystem.EmissionModule emission = _ripplePS.emission;
                emission.enabled = false;

                ParticleSystem.ShapeModule shape = _ripplePS.shape;
                shape.enabled = false;

                ParticleSystem.SizeOverLifetimeModule sol = _ripplePS.sizeOverLifetime;
                sol.enabled = true;
                AnimationCurve sizeCurve = new AnimationCurve(
                    new Keyframe(0.0f, 0.14f, 0f, 2.2f),
                    new Keyframe(0.55f, 0.74f, 0.7f, 0.7f),
                    new Keyframe(1.0f, 1.0f, 0.25f, 0f)
                );
                sol.size = new ParticleSystem.MinMaxCurve(1f, sizeCurve);

                ParticleSystem.ColorOverLifetimeModule col = _ripplePS.colorOverLifetime;
                col.enabled = true;
                Gradient grad = new Gradient();
                grad.SetKeys(
                    new GradientColorKey[]
                    {
                        new GradientColorKey(Color.white, 0f),
                        new GradientColorKey(new Color(0.85f, 0.92f, 1.0f), 1f)
                    },
                    new GradientAlphaKey[]
                    {
                        new GradientAlphaKey(0.0f, 0.0f),
                        new GradientAlphaKey(0.90f, 0.15f),
                        new GradientAlphaKey(0.45f, 0.60f),
                        new GradientAlphaKey(0.0f, 1.0f)
                    }
                );
                col.color = new ParticleSystem.MinMaxGradient(grad);

                _rippleRenderer = _rippleObj.GetComponent<ParticleSystemRenderer>();
                _rippleRenderer.renderMode = ParticleSystemRenderMode.Billboard;
                _rippleRenderer.alignment = ParticleSystemRenderSpace.Local;
                _rippleRenderer.sharedMaterial = _rippleMat;
                _rippleRenderer.shadowCastingMode = ShadowCastingMode.Off;
                _rippleRenderer.receiveShadows = false;
                _rippleRenderer.sortingFudge = -1.5f;
                _rippleRenderer.enabled = false;

                _ripplePS.Play();
            }
        }

        /// <summary>
        /// Creates a 100% guaranteed-visible, zero-keyword transparent material for MeshRenderer & ParticleSystemRenderer!
        /// NOTE: Do NOT use "Sprites/Default" on MeshRenderer/ParticleSystemRenderer because Unity's Sprites/Default
        /// multiplies by per-SpriteRenderer _RendererColor (which defaults to (0,0,0,0) = completely invisible on DX11!).
        /// Instead use Legacy/Mobile Particle shaders (zero keywords, no _RendererColor, full vertex-color alpha support!).
        /// </summary>
        private static Material CreateParticleTransparentMaterial(string matName, Texture2D mainTex, bool additive, int renderQueue)
        {
            Shader sh;
            if (additive)
            {
                sh = Shader.Find("Legacy Shaders/Particles/Additive");
                if (sh == null) sh = Shader.Find("Mobile/Particles/Additive");
                if (sh == null) sh = Shader.Find("Legacy Shaders/Particles/Alpha Blended");
                if (sh == null) sh = Shader.Find("Mobile/Particles/Alpha Blended");
            }
            else
            {
                sh = Shader.Find("Legacy Shaders/Particles/Alpha Blended");
                if (sh == null) sh = Shader.Find("Mobile/Particles/Alpha Blended");
                if (sh == null) sh = Shader.Find("Unlit/Transparent");
            }
            if (sh == null) return null;

            Material mat = new Material(sh);
            mat.name = matName;
            mat.hideFlags = HideFlags.DontSave;
            mat.SetTexture(PropMainTex, mainTex);
            mat.renderQueue = renderQueue;

            if (mat.HasProperty(PropTintColor))
            {
                // Legacy Particles shaders multiply by 2.0 * _TintColor, so 0.5 = 1.0x neutral
                mat.SetColor(PropTintColor, additive
                    ? new Color(0.55f, 0.62f, 0.70f, 0.55f)
                    : new Color(0.50f, 0.55f, 0.62f, 0.45f));
            }
            else if (mat.HasProperty(PropColor))
            {
                mat.SetColor(PropColor, Color.white);
            }

            if (RaftAAALightingPlugin.Log != null)
            {
                RaftAAALightingPlugin.Log.LogInfo(matName + " initialized with shader: " + sh.name);
            }

            return mat;
        }

        /// <summary>
        /// Generates a 256x256 2x2 atlas of 4 distinct organic puddle masks:
        /// soft sky-reflective sheen in the pool interior + smooth feathered rim fading cleanly to 0 alpha before tile borders.
        /// </summary>
        private static Texture2D BuildPuddleMaskAtlas()
        {
            const int atlasSize = 256;
            const int tileSize = 128;
            Texture2D tex = new Texture2D(atlasSize, atlasSize, TextureFormat.RGBA32, true, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            tex.anisoLevel = 8;

            Color32[] px = new Color32[atlasSize * atlasSize];

            for (int ty = 0; ty < 2; ty++)
            {
                for (int tx = 0; tx < 2; tx++)
                {
                    int seed = ty * 2 + tx;
                    float p1 = seed * 1.73f + 0.4f;
                    float p2 = seed * 2.91f + 1.1f;
                    float p3 = seed * 4.17f + 2.3f;

                    for (int y = 0; y < tileSize; y++)
                    {
                        float ny = ((y + 0.5f) / tileSize) * 2f - 1f;
                        int py = ty * tileSize + y;
                        for (int x = 0; x < tileSize; x++)
                        {
                            float nx = ((x + 0.5f) / tileSize) * 2f - 1f;
                            int gx = tx * tileSize + x;

                            float r = Mathf.Sqrt(nx * nx + ny * ny);
                            float angle = Mathf.Atan2(ny, nx);

                            // Organic multi-lobe contour
                            float contour = 0.64f
                                + 0.13f * Mathf.Cos(2f * angle + p1)
                                + 0.08f * Mathf.Cos(3f * angle + p2)
                                + 0.05f * Mathf.Cos(5f * angle + p3);

                            float wobble = (SmoothClusterNoise(nx * 2.8f + seed * 7.3f, ny * 2.8f - seed * 5.1f) - 0.5f) * 0.16f;
                            float edgeDist = (contour + wobble) - r;

                            // Smooth feathered edge & guaranteed 0 alpha near tile border (zero square seams!)
                            float alpha = SmoothRange(0f, 0.28f, edgeDist);
                            float borderFade = 1f - SmoothRange(0.80f, 0.95f, Mathf.Max(Mathf.Abs(nx), Mathf.Abs(ny)));
                            alpha *= borderFade;

                            // Subtle sky-cloud reflection mottling inside the puddle + darker damp outer rim
                            float cloudMottle = 0.80f + 0.20f * SmoothClusterNoise(nx * 3.8f + seed * 3.1f, ny * 3.8f - seed * 2.4f);
                            float rimShade = Mathf.Lerp(0.68f, 1.0f, SmoothRange(0f, 0.35f, edgeDist));
                            float shade = cloudMottle * rimShade;

                            byte cr = (byte)Mathf.Clamp((int)(shade * 228f), 0, 255);
                            byte cg = (byte)Mathf.Clamp((int)(shade * 242f), 0, 255);
                            byte cb = (byte)Mathf.Clamp((int)(shade * 255f), 0, 255);
                            byte ca = (byte)Mathf.Clamp((int)(alpha * 255f), 0, 255);

                            px[py * atlasSize + gx] = new Color32(cr, cg, cb, ca);
                        }
                    }
                }
            }

            tex.SetPixels32(px);
            tex.Apply(true, true);
            return tex;
        }

        /// <summary>
        /// Generates a crisp 128x128 concentric double-ring water ripple sprite for raindrop impacts.
        /// </summary>
        private static Texture2D BuildRippleRingTexture()
        {
            const int size = 128;
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, true, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;

            Color32[] px = new Color32[size * size];

            for (int y = 0; y < size; y++)
            {
                float ny = ((y + 0.5f) / size) * 2f - 1f;
                int row = y * size;
                for (int x = 0; x < size; x++)
                {
                    float nx = ((x + 0.5f) / size) * 2f - 1f;
                    float r = Mathf.Sqrt(nx * nx + ny * ny);

                    // Primary crisp outer water crest at r = 0.76 + softer inner secondary ring at r = 0.46
                    float d1 = (r - 0.76f) / 0.068f;
                    float outerRing = Mathf.Exp(-(d1 * d1));

                    float d2 = (r - 0.46f) / 0.080f;
                    float innerRing = Mathf.Exp(-(d2 * d2)) * 0.46f;

                    float d3 = r / 0.12f;
                    float core = Mathf.Exp(-(d3 * d3)) * 0.16f;

                    float edgeFade = 1f - SmoothRange(0.84f, 0.96f, r);
                    float a = Mathf.Clamp01((outerRing + innerRing + core) * edgeFade);
                    byte v = (byte)(a * 255f);

                    // Premultiply RGB by alpha so even Blend One One fallback additive shaders never show white square quads!
                    px[row + x] = new Color32(v, v, v, v);
                }
            }

            tex.SetPixels32(px);
            tex.Apply(true, true);
            return tex;
        }

        /// <summary>
        /// GLSL-style smoothstep(edge0, edge1, x) returning 0..1 (unlike Unity's Mathf.SmoothStep(from, to, t)!).
        /// </summary>
        private static float SmoothRange(float edge0, float edge1, float x)
        {
            float t = Mathf.Clamp01((x - edge0) / (edge1 - edge0));
            return t * t * (3f - 2f * t);
        }

        private static uint HashCell(int x, int z)
        {
            unchecked
            {
                uint h = (uint)(x * 374761393) ^ (uint)(z * 668265263);
                h = (h ^ (h >> 13)) * 1274126177u;
                return h ^ (h >> 16);
            }
        }

        private static float Hash01(int x, int z)
        {
            return (HashCell(x, z) & 0xFFFFu) / 65535f;
        }

        private static float SmoothClusterNoise(float x, float z)
        {
            int ix = Mathf.FloorToInt(x);
            int iz = Mathf.FloorToInt(z);
            float fx = x - ix;
            float fz = z - iz;
            float ux = fx * fx * (3f - 2f * fx);
            float uz = fz * fz * (3f - 2f * fz);

            float a = Hash01(ix, iz);
            float b = Hash01(ix + 1, iz);
            float c = Hash01(ix, iz + 1);
            float d = Hash01(ix + 1, iz + 1);

            return Mathf.Lerp(Mathf.Lerp(a, b, ux), Mathf.Lerp(c, d, ux), uz);
        }
    }
}
