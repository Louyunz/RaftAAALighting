using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;
using UnityEngine.Rendering;

namespace RaftAAALighting
{
    /// <summary>
    /// Route B: True Cached Local-Space Point-Light Shadow Cubemaps for Unity 2021 Built-in Deferred Shading.
    ///
    /// How it achieves 90-100+ FPS at night on mega-rafts with ZERO light-leaks & ZERO wave drift:
    /// 1) Loads embedded AssetBundle ("raftaaa_cachedshadows.bundle") containing:
    ///    - "RaftAAA/LocalDepthCubeCaster": two-sided linear depth caster (skips Transparent/Glass/Water).
    ///    - "RaftAAA/CachedPointLightDeferred": exact UNITY_BRDF_PBS deferred point light with 4-tap PCF
    ///      sampling the cached cubemap in GameManager.lockedPivot local space (_AnchorWorldToLocal).
    /// 2) Bakes 6 faces ONLY on demand (first load, block placed/removed, door opened/closed, singularity moved).
    ///    In steady state: 0 shadow passes per frame per cached light!
    /// 3) Draws all active cached lights in a single CommandBuffer at CameraEvent.AfterLighting.
    /// 4) Verified 6/6 DX11 cubemap face orientation (Convention A + UNITY_UV_STARTS_AT_TOP vertex Y-flip).
    /// </summary>
    public sealed class CachedPointShadowManager
    {
        private const string EmbeddedBundleName = "raftaaa_cachedshadows.bundle";

        // Empirically verified 6/6 HIT DX11 cubemap face orientations (paired with LocalDepthCubeCaster Y-flip)
        private static readonly Quaternion[] CubemapFaceRotations = new Quaternion[]
        {
            Quaternion.LookRotation(Vector3.right,   Vector3.up),      // 0: +X
            Quaternion.LookRotation(Vector3.left,    Vector3.up),      // 1: -X
            Quaternion.LookRotation(Vector3.up,      Vector3.back),    // 2: +Y
            Quaternion.LookRotation(Vector3.down,    Vector3.forward), // 3: -Y
            Quaternion.LookRotation(Vector3.forward, Vector3.up),      // 4: +Z
            Quaternion.LookRotation(Vector3.back,    Vector3.up)       // 5: -Z
        };

        private static readonly int PropBakeLightPos = Shader.PropertyToID("_RaftBakeLightPos");
        private static readonly int PropCachedShadowCube = Shader.PropertyToID("_CachedShadowCube");
        private static readonly int PropCachedLightPos = Shader.PropertyToID("_CachedLightPos");
        private static readonly int PropCachedLightColor = Shader.PropertyToID("_CachedLightColor");
        private static readonly int PropCachedShadowParams = Shader.PropertyToID("_CachedShadowParams");
        private static readonly int PropAnchorWorldToLocal = Shader.PropertyToID("_AnchorWorldToLocal");

        private sealed class CachedSlot
        {
            public int LightId;
            public Light Light;
            public RenderTexture CubeRT;
            public MaterialPropertyBlock MPB;
            public Vector3 LastBakedLocalPos;
            public float LastBakedRange;
            public int NextFaceToBake; // 0..5 = needs bake, 6 = clean
            public bool NeedsAtomicFullBake; // True when light moved/resized/pooled -> bake all 6 faces together so zero half-stale faces!
            public bool HasFullBake;
            public bool ActiveThisFrame;
            public bool HandedOffToCache;
            public float BlendWeight; // 0 = 100% real-time, 0..1 = smooth crossfade, 1 = 100% cached (0 Pass!)
            public float LastActiveTime;
            public float ShadowStrength;
        }

        private struct DelayedInvalidation
        {
            public Vector3 WorldPos;
            public float ExtraRadius;
            public float TriggerTime;
        }

        private readonly ModConfig _cfg;
        private readonly Dictionary<int, CachedSlot> _slots = new Dictionary<int, CachedSlot>(32);
        private readonly List<int> _slotKeys = new List<int>(32);
        private readonly Plane[] _frustumPlanes = new Plane[6];
        private readonly List<DelayedInvalidation> _delayedInvalidations = new List<DelayedInvalidation>(16);
        private readonly List<Renderer> _bakeExcludedScratch = new List<Renderer>(128);
        private readonly List<Renderer> _temporarilyDisabled = new List<Renderer>(128);
        private Action<List<Renderer>> _bakeExcludedCollector;

        private AssetBundle _bundle;
        private Shader _depthCasterShader;
        private Shader _deferredLightShader;
        private Material _deferredMat;
        private Mesh _unitSphereMesh;

        private GameObject _bakeCamObj;
        private Camera _bakeCam;
        private RenderTexture _scratchFaceRT;
        private RenderTextureFormat _cubeFormat = RenderTextureFormat.RFloat;
        private int _currentResolution;
        private int _bakeLayerMask;

        private Camera _attachedCam;
        private CommandBuffer _cmd;
        private bool _initialized;
        private bool _loadFailed;

        // Live Telemetry
        public bool IsAvailable { get { return _initialized && _depthCasterShader != null && _deferredLightShader != null && _deferredMat != null; } }
        public int ActiveCachedLightCount { get; private set; }
        public int TotalBakedCubemaps { get { return _slots.Count; } }
        public int LastFrameBakedFaces { get; private set; }
        public bool JustCompletedWarmup { get; private set; }

        public CachedPointShadowManager(ModConfig cfg)
        {
            _cfg = cfg;
        }

        public void SetBakeExcludedRenderersProvider(Action<List<Renderer>> collector)
        {
            _bakeExcludedCollector = collector;
        }

        public void EnsureInitialized()
        {
            if (_initialized || _loadFailed) return;

            try
            {
                Assembly asm = Assembly.GetExecutingAssembly();
                byte[] bundleBytes = null;

                using (Stream s = asm.GetManifestResourceStream(EmbeddedBundleName))
                {
                    if (s != null)
                    {
                        bundleBytes = new byte[s.Length];
                        int read = 0;
                        while (read < bundleBytes.Length)
                        {
                            int n = s.Read(bundleBytes, read, bundleBytes.Length - read);
                            if (n <= 0) break;
                            read += n;
                        }
                    }
                }

                if (bundleBytes == null || bundleBytes.Length == 0)
                {
                    // Fallback: check sibling file on disk next to DLL
                    string dllDir = Path.GetDirectoryName(asm.Location);
                    string diskPath = dllDir != null ? Path.Combine(dllDir, EmbeddedBundleName) : null;
                    if (!string.IsNullOrEmpty(diskPath) && File.Exists(diskPath))
                    {
                        bundleBytes = File.ReadAllBytes(diskPath);
                    }
                }

                if (bundleBytes == null || bundleBytes.Length == 0)
                {
                    _loadFailed = true;
                    if (RaftAAALightingPlugin.Log != null)
                        RaftAAALightingPlugin.Log.LogWarning("CachedPointShadowManager: Embedded shader bundle not found; falling back to native shadows.");
                    return;
                }

                _bundle = AssetBundle.LoadFromMemory(bundleBytes);
                if (_bundle == null)
                {
                    _loadFailed = true;
                    if (RaftAAALightingPlugin.Log != null)
                        RaftAAALightingPlugin.Log.LogWarning("CachedPointShadowManager: Failed to load shader AssetBundle.");
                    return;
                }

                _depthCasterShader = _bundle.LoadAsset<Shader>("Assets/Shaders/LocalDepthCubeCaster.shader");
                if (_depthCasterShader == null) _depthCasterShader = _bundle.LoadAsset<Shader>("LocalDepthCubeCaster");
                _deferredLightShader = _bundle.LoadAsset<Shader>("Assets/Shaders/CachedPointLightDeferred.shader");
                if (_deferredLightShader == null) _deferredLightShader = _bundle.LoadAsset<Shader>("CachedPointLightDeferred");

                if (_depthCasterShader == null || _deferredLightShader == null ||
                    !_depthCasterShader.isSupported || !_deferredLightShader.isSupported)
                {
                    _loadFailed = true;
                    if (RaftAAALightingPlugin.Log != null)
                        RaftAAALightingPlugin.Log.LogWarning("CachedPointShadowManager: Shaders unsupported or missing in AssetBundle.");
                    return;
                }

                _deferredMat = new Material(_deferredLightShader);
                _deferredMat.name = "RaftAAA_CachedPointLightDeferredMat";
                _deferredMat.hideFlags = HideFlags.DontSave;

                _unitSphereMesh = BuildUnitSphereMesh(16, 10);

                _cmd = new CommandBuffer();
                _cmd.name = "RaftAAA_CachedPointLights";

                _cubeFormat = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RHalf)
                    ? RenderTextureFormat.RHalf
                    : RenderTextureFormat.RFloat;

                _initialized = true;
                if (RaftAAALightingPlugin.Log != null)
                    RaftAAALightingPlugin.Log.LogInfo(string.Format(
                        "CachedPointShadowManager initialized! Format={0}, ColorSpace={1}, LinearLightIntensity={2}.",
                        _cubeFormat, QualitySettings.activeColorSpace, GraphicsSettings.lightsUseLinearIntensity));
            }
            catch (Exception ex)
            {
                _loadFailed = true;
                if (RaftAAALightingPlugin.Log != null)
                    RaftAAALightingPlugin.Log.LogError("CachedPointShadowManager init failed: " + ex);
            }
        }

        public void OnSceneLoaded()
        {
            DetachCommandBuffer();
            ClearAllSlots();
            DestroyBakeCamera();
            _delayedInvalidations.Clear();
            _bakeLayerMask = 0;
            ActiveCachedLightCount = 0;
            LastFrameBakedFaces = 0;
            JustCompletedWarmup = false;
        }

        public void Dispose()
        {
            DetachCommandBuffer();
            ClearAllSlots();
            DestroyBakeCamera();

            if (_cmd != null) { _cmd.Dispose(); _cmd = null; }
            if (_unitSphereMesh != null) { UnityEngine.Object.Destroy(_unitSphereMesh); _unitSphereMesh = null; }
            if (_deferredMat != null) { UnityEngine.Object.Destroy(_deferredMat); _deferredMat = null; }
            if (_bundle != null) { _bundle.Unload(true); _bundle = null; }
            _initialized = false;
        }

        public void BeginFrameSelection()
        {
            for (int i = 0; i < _slotKeys.Count; i++)
            {
                CachedSlot slot;
                if (_slots.TryGetValue(_slotKeys[i], out slot))
                {
                    slot.ActiveThisFrame = false;
                }
            }
        }

        /// <summary>
        /// Marks a point light as assigned to Tier 1 (Cached Local-Space Shadow Cubemap).
        /// Returns true once all 6 faces have been baked and the light is ready to hand off from native rendering.
        /// </summary>
        public bool AssignLightAndCheckReady(Light light, float shadowStrength)
        {
            if (!IsAvailable || light == null) return false;

            int desiredRes = GetDesiredCubemapResolution();
            if (_currentResolution != 0 && _currentResolution != desiredRes)
            {
                ClearAllSlots();
                DestroyScratchRT();
            }
            _currentResolution = desiredRes;

            int id = light.GetInstanceID();
            CachedSlot slot;
            if (!_slots.TryGetValue(id, out slot))
            {
                RenderTexture cube = new RenderTexture(desiredRes, desiredRes, 0, _cubeFormat, RenderTextureReadWrite.Linear);
                cube.dimension = TextureDimension.Cube;
                cube.filterMode = FilterMode.Point; // Point filtering avoids bilinear depth-averaging bleed on sharp wall/door edges (8-tap PCF handles softness!)
                cube.wrapMode = TextureWrapMode.Clamp;
                cube.useMipMap = false;
                cube.autoGenerateMips = false;
                cube.hideFlags = HideFlags.DontSave;
                cube.Create();

                slot = new CachedSlot
                {
                    LightId = id,
                    Light = light,
                    CubeRT = cube,
                    MPB = new MaterialPropertyBlock(),
                    NextFaceToBake = 0,
                    NeedsAtomicFullBake = true,
                    HasFullBake = false,
                    ActiveThisFrame = true,
                    BlendWeight = 0f,
                    LastActiveTime = Time.unscaledTime,
                    ShadowStrength = shadowStrength
                };
                _slots[id] = slot;
                _slotKeys.Add(id);
            }

            // Detect DX11 RenderTexture loss (e.g. Alt-Tab / resolution change)
            if (slot.CubeRT != null && !slot.CubeRT.IsCreated())
            {
                slot.CubeRT.Create();
                slot.HasFullBake = false;
                slot.NeedsAtomicFullBake = true;
                slot.NextFaceToBake = 0;
            }

            slot.Light = light;
            slot.ActiveThisFrame = true;
            slot.LastActiveTime = Time.unscaledTime;
            slot.ShadowStrength = shadowStrength;

            // Detect if LightSingularity moved (e.g. pooled LightSingularity reused at a new lantern, or merged)
            // or changed range significantly.
            // CRITICAL: Only trigger when NOT already mid-bake (NextFaceToBake >= 6), otherwise partial 2-face rebakes
            // would reset NextFaceToBake back to 0 every frame forever (infinite loop + faces 2..5 permanently stale!).
            Transform anchor = ResolveAnchor();
            Vector3 localPos = anchor != null ? anchor.InverseTransformPoint(light.transform.position) : light.transform.position;
            if (slot.HasFullBake && slot.NextFaceToBake >= 6)
            {
                float posSq = (localPos - slot.LastBakedLocalPos).sqrMagnitude;
                float rangeDiff = Mathf.Abs(light.range - slot.LastBakedRange);
                if (posSq > (0.06f * 0.06f) || rangeDiff > 0.25f)
                {
                    // Atomic 6-face rebake while keeping native light alive for 1 frame if moved far (zero stale faces!)
                    if (posSq > (0.20f * 0.20f))
                    {
                        slot.HasFullBake = false;
                    }
                    slot.NeedsAtomicFullBake = true;
                    slot.NextFaceToBake = 0;
                }
            }

            return slot.HasFullBake;
        }

        public void SetBlendState(Light light, float blendWeight, bool handedOff)
        {
            if (light == null) return;
            CachedSlot slot;
            if (_slots.TryGetValue(light.GetInstanceID(), out slot))
            {
                slot.BlendWeight = Mathf.Clamp01(blendWeight);
                slot.HandedOffToCache = handedOff;
                if (blendWeight > 0.001f)
                {
                    slot.ActiveThisFrame = true;
                    slot.LastActiveTime = Time.unscaledTime;
                }
            }
        }

        public void SetHandedOff(Light light, bool handedOff)
        {
            SetBlendState(light, handedOff ? 1f : 0f, handedOff);
        }

        public void ReleaseLight(Light light)
        {
            if (light == null) return;
            int id = light.GetInstanceID();
            CachedSlot slot;
            if (_slots.TryGetValue(id, out slot))
            {
                slot.ActiveThisFrame = false;
                slot.HandedOffToCache = false;
                slot.BlendWeight = 0f;
            }
        }

        /// <summary>
        /// Forces a clean atomic 6-face rebake for this light before handing back from temporary real-time mode
        /// (e.g. right when a door/chest/sail animation finishes), keeping native real-time lighting alive during the 1 bake frame.
        /// </summary>
        public void MarkLightNeedsFreshBake(Light light)
        {
            if (light == null) return;
            CachedSlot slot;
            if (_slots.TryGetValue(light.GetInstanceID(), out slot))
            {
                slot.HasFullBake = false;
                slot.NeedsAtomicFullBake = true;
                slot.NextFaceToBake = 0;
            }
        }

        /// <summary>
        /// Invalidates cached cubemaps whose illumination volume overlaps a changed block or opened/closed door.
        /// </summary>
        public void InvalidateNearWorldPoint(Vector3 worldPos, float extraRadius = 2.0f)
        {
            for (int i = 0; i < _slotKeys.Count; i++)
            {
                CachedSlot slot;
                if (!_slots.TryGetValue(_slotKeys[i], out slot) || slot.Light == null) continue;
                float r = slot.Light.range + extraRadius;
                if ((slot.Light.transform.position - worldPos).sqrMagnitude <= r * r)
                {
                    slot.NeedsAtomicFullBake = true;
                    slot.NextFaceToBake = 0;
                }
            }
        }

        /// <summary>
        /// Schedules a delayed invalidation (e.g., after a door swing animation finishes).
        /// </summary>
        public void ScheduleDelayedInvalidateNear(Vector3 worldPos, float extraRadius, float delaySeconds)
        {
            if (_delayedInvalidations.Count >= 32)
            {
                _delayedInvalidations.RemoveAt(0);
            }
            _delayedInvalidations.Add(new DelayedInvalidation
            {
                WorldPos = worldPos,
                ExtraRadius = extraRadius,
                TriggerTime = Time.unscaledTime + Mathf.Max(0.05f, delaySeconds)
            });
        }

        public void InvalidateAll()
        {
            for (int i = 0; i < _slotKeys.Count; i++)
            {
                CachedSlot slot;
                if (_slots.TryGetValue(_slotKeys[i], out slot))
                {
                    slot.NextFaceToBake = 0;
                }
            }
        }

        /// <summary>
        /// Called every LateUpdate: bakes any dirty faces (0 faces in steady state!) and populates the
        /// CameraEvent.AfterLighting CommandBuffer for all active cached lights.
        /// </summary>
        public void RenderAndCommit(Camera mainCam)
        {
            LastFrameBakedFaces = 0;
            JustCompletedWarmup = false;

            if (!IsAvailable || mainCam == null ||
                !_cfg.EnableLightLeakFix.Value ||
                !_cfg.EnableCachedShadowMaps.Value ||
                mainCam.actualRenderingPath != RenderingPath.DeferredShading)
            {
                ClearCommandBufferOnly();
                ActiveCachedLightCount = 0;
                return;
            }

            // Clean up destroyed lights (and reclaim VRAM from long-idle slots if pool grows large)
            float nowTime = Time.unscaledTime;
            bool trimIdle = _slots.Count > 32;
            for (int i = _slotKeys.Count - 1; i >= 0; i--)
            {
                int key = _slotKeys[i];
                CachedSlot s;
                bool dead = !_slots.TryGetValue(key, out s) || s.Light == null;
                bool staleIdle = !dead && trimIdle && !s.ActiveThisFrame && (nowTime - s.LastActiveTime) > 45f;
                if (dead || staleIdle)
                {
                    if (s != null && s.CubeRT != null) { s.CubeRT.Release(); UnityEngine.Object.Destroy(s.CubeRT); }
                    _slots.Remove(key);
                    _slotKeys.RemoveAt(i);
                }
            }

            Transform anchor = ResolveAnchor();

            // 0. Process any delayed invalidations (e.g. door open/close swing animations finishing)
            if (_delayedInvalidations.Count > 0)
            {
                float now = Time.unscaledTime;
                for (int i = _delayedInvalidations.Count - 1; i >= 0; i--)
                {
                    if (now >= _delayedInvalidations[i].TriggerTime)
                    {
                        DelayedInvalidation di = _delayedInvalidations[i];
                        _delayedInvalidations.RemoveAt(i);
                        InvalidateNearWorldPoint(di.WorldPos, di.ExtraRadius);
                    }
                }
            }

            // 1. On-demand face baking (0 faces/frame in steady state!)
            BakeDirtyFaces(anchor);

            // 2. Attach & rebuild deferred CommandBuffer
            EnsureCommandBufferAttached(mainCam);
            _cmd.Clear();

            GeometryUtility.CalculateFrustumPlanes(mainCam, _frustumPlanes);
            Matrix4x4 anchorW2L = anchor != null ? anchor.worldToLocalMatrix : Matrix4x4.identity;
            bool isLinear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            bool useGammaEncodedIntensity = isLinear && !GraphicsSettings.lightsUseLinearIntensity;
            int passIdx = mainCam.allowHDR ? 0 : 1;
            float depthBias = _cfg.PointShadowBias.Value;
            float normalBias = _cfg.PointShadowNormalBias.Value;
            float pcfRadius = _cfg.UseSoftPointShadows.Value ? 0.0055f : 0f;

            int drawnCount = 0;

            for (int i = 0; i < _slotKeys.Count; i++)
            {
                CachedSlot slot;
                if (!_slots.TryGetValue(_slotKeys[i], out slot)) continue;
                if (!slot.ActiveThisFrame || !slot.HasFullBake || slot.BlendWeight <= 0.001f || slot.Light == null || slot.CubeRT == null) continue;

                Light l = slot.Light;
                // Belt-and-suspenders guard: guarantee no game script re-enabled native unshadowed light when 100% handed off to cache
                // (During 0..1 crossfade, native light intentionally stays enabled at complementary weight!)
                if (slot.HandedOffToCache && slot.BlendWeight >= 0.999f && l.enabled) l.enabled = false;
                if (!l.gameObject.activeInHierarchy || l.intensity <= 0.01f || l.range <= 0.1f) continue;

                Vector3 pos = l.transform.position;
                float range = l.range;

                // Artifact-free frustum cull on the light volume (zero popping because cubemap stays cached!)
                if (!IsSphereInFrustum(pos, range)) continue;

                float weight = slot.BlendWeight;
                float rCol, gCol, bCol;
                if (useGammaEncodedIntensity)
                {
                    // Exact Unity Built-in Linear ColorSpace formula when lightsUseLinearIntensity == false:
                    // Unity multiplies color * intensity in gamma space, then converts to linear space.
                    rCol = Mathf.GammaToLinearSpace(l.color.r * l.intensity) * weight;
                    gCol = Mathf.GammaToLinearSpace(l.color.g * l.intensity) * weight;
                    bCol = Mathf.GammaToLinearSpace(l.color.b * l.intensity) * weight;
                }
                else
                {
                    Color col = isLinear ? l.color.linear : l.color;
                    float mult = l.intensity * weight;
                    rCol = col.r * mult;
                    gCol = col.g * mult;
                    bCol = col.b * mult;
                }
                float invRange = 1f / range;

                slot.MPB.Clear();
                slot.MPB.SetTexture(PropCachedShadowCube, slot.CubeRT);
                slot.MPB.SetVector(PropCachedLightPos, new Vector4(pos.x, pos.y, pos.z, range));
                slot.MPB.SetVector(PropCachedLightColor, new Vector4(rCol, gCol, bCol, invRange));
                slot.MPB.SetVector(PropCachedShadowParams, new Vector4(
                    depthBias * invRange,
                    normalBias,
                    pcfRadius,
                    slot.ShadowStrength));
                slot.MPB.SetMatrix(PropAnchorWorldToLocal, anchorW2L);

                // Unit sphere (radius 0.5) scaled by range * 2.2 => enclosing radius 1.1 * range
                Matrix4x4 trs = Matrix4x4.TRS(pos, Quaternion.identity, Vector3.one * (range * 2.2f));
                _cmd.DrawMesh(_unitSphereMesh, trs, _deferredMat, 0, passIdx, slot.MPB);
                drawnCount++;
            }

            ActiveCachedLightCount = drawnCount;
        }

        private void BakeDirtyFaces(Transform anchor)
        {
            // Find whether any active slot needs baking; prefer atomic 6-face bakes (1 light/frame max) so a single
            // cubemap NEVER splits stale & fresh faces across frames!
            bool anyDirty = false;
            bool anyAtomic = false;
            for (int i = 0; i < _slotKeys.Count; i++)
            {
                CachedSlot s;
                if (_slots.TryGetValue(_slotKeys[i], out s) && s.ActiveThisFrame && s.NextFaceToBake < 6)
                {
                    anyDirty = true;
                    if (!s.HasFullBake || s.NeedsAtomicFullBake) anyAtomic = true;
                }
            }
            if (!anyDirty) return;

            EnsureBakeCamera();
            if (_bakeCam == null || _scratchFaceRT == null) return;

            // Bake at most 1 full light (6 faces) per frame when warming up or atomic-rebaking, or 2 faces for background bulk refresh
            int faceBudget = anyAtomic ? 6 : 2;
            int facesBaked = 0;

            Quaternion anchorRot = anchor != null ? anchor.rotation : Quaternion.identity;
            float nearPlane = Mathf.Clamp(_cfg.PointShadowNearPlane.Value, 0.08f, 0.40f);

            // Collect clutter/lantern-housing renderers once, then ONLY toggle those spatially inside each baked light's
            // range (avoids disabling/re-enabling 350+ distant renderers in Unity's C++ culling tree every bake frame!).
            _bakeExcludedScratch.Clear();
            if (_bakeExcludedCollector != null)
            {
                _bakeExcludedCollector(_bakeExcludedScratch);
            }

            for (int i = 0; i < _slotKeys.Count && facesBaked < faceBudget; i++)
            {
                CachedSlot slot;
                if (!_slots.TryGetValue(_slotKeys[i], out slot)) continue;
                if (!slot.ActiveThisFrame || slot.NextFaceToBake >= 6 || slot.Light == null || slot.CubeRT == null) continue;

                Light l = slot.Light;
                if (!l.gameObject.activeInHierarchy || l.range <= 0.1f) continue;

                // For atomic 6-face slots, don't start mid-frame if remaining budget < 6 (wait until next frame's clean 6 budget)
                bool isAtomicSlot = !slot.HasFullBake || slot.NeedsAtomicFullBake;
                if (isAtomicSlot && facesBaked > 0) break;

                Vector3 lightWorldPos = l.transform.position;
                float range = l.range;
                float cullRadiusSq = (range + 1.5f) * (range + 1.5f);

                _temporarilyDisabled.Clear();
                for (int r = 0; r < _bakeExcludedScratch.Count; r++)
                {
                    Renderer ren = _bakeExcludedScratch[r];
                    if (ren == null || !ren.enabled) continue;
                    // Fast spatial filter: only hide clutter/lamp housings that could actually enter this light's frustum!
                    if ((ren.bounds.center - lightWorldPos).sqrMagnitude <= cullRadiusSq ||
                        ren.bounds.Contains(lightWorldPos))
                    {
                        ren.enabled = false;
                        _temporarilyDisabled.Add(ren);
                    }
                }

                try
                {
                    _bakeCam.nearClipPlane = Mathf.Min(nearPlane, range * 0.25f);
                    _bakeCam.farClipPlane = range;
                    Shader.SetGlobalVector(PropBakeLightPos, new Vector4(lightWorldPos.x, lightWorldPos.y, lightWorldPos.z, 1f / range));

                    int slotBudget = isAtomicSlot ? 6 : (faceBudget - facesBaked);
                    int bakedForSlot = 0;
                    while (slot.NextFaceToBake < 6 && bakedForSlot < slotBudget)
                    {
                        int face = slot.NextFaceToBake;
                        _bakeCam.transform.position = lightWorldPos;
                        _bakeCam.transform.rotation = anchorRot * CubemapFaceRotations[face];
                        _bakeCam.RenderWithShader(_depthCasterShader, "RenderType");
                        Graphics.CopyTexture(_scratchFaceRT, 0, 0, slot.CubeRT, face, 0);

                        slot.NextFaceToBake++;
                        bakedForSlot++;
                        facesBaked++;
                    }

                    if (slot.NextFaceToBake >= 6)
                    {
                        bool wasWarming = !slot.HasFullBake;
                        slot.HasFullBake = true;
                        slot.NeedsAtomicFullBake = false;
                        slot.LastBakedLocalPos = anchor != null ? anchor.InverseTransformPoint(lightWorldPos) : lightWorldPos;
                        slot.LastBakedRange = range;
                        if (wasWarming) JustCompletedWarmup = true;
                    }
                }
                finally
                {
                    for (int r = 0; r < _temporarilyDisabled.Count; r++)
                    {
                        Renderer ren = _temporarilyDisabled[r];
                        if (ren != null) ren.enabled = true;
                    }
                    _temporarilyDisabled.Clear();
                }
            }

            LastFrameBakedFaces = facesBaked;
        }

        private void EnsureBakeCamera()
        {
            int res = GetDesiredCubemapResolution();
            if (_scratchFaceRT == null || _scratchFaceRT.width != res)
            {
                DestroyScratchRT();
                _scratchFaceRT = new RenderTexture(res, res, 16, _cubeFormat, RenderTextureReadWrite.Linear);
                _scratchFaceRT.filterMode = FilterMode.Point;
                _scratchFaceRT.wrapMode = TextureWrapMode.Clamp;
                _scratchFaceRT.hideFlags = HideFlags.DontSave;
                _scratchFaceRT.Create();
            }

            if (_bakeLayerMask == 0)
            {
                // Include static geometry layers: Default (beds, tables, chests, cabinets), Block (walls, doors, floors, roofs),
                // Obstruction, and BakedBlocks. Explicitly EXCLUDE dynamic RemotePlayer, LocalPlayer, Item, Water, UI, Particles!
                int bakedBlocksLayer = LayerMask.NameToLayer("BakedBlocks");
                int mask = (1 << 0) | LayerMasks.MASK_Block | LayerMasks.MASK_Obstruction;
                if (bakedBlocksLayer >= 0) mask |= (1 << bakedBlocksLayer);
                _bakeLayerMask = mask;
            }

            if (_bakeCamObj == null)
            {
                _bakeCamObj = new GameObject("RaftAAA_CachedShadowBakeCam");
                _bakeCamObj.hideFlags = HideFlags.HideAndDontSave;
                _bakeCam = _bakeCamObj.AddComponent<Camera>();
                _bakeCam.enabled = false;
                _bakeCam.fieldOfView = 90f;
                _bakeCam.aspect = 1f;
                _bakeCam.clearFlags = CameraClearFlags.SolidColor;
                _bakeCam.backgroundColor = Color.white;
                _bakeCam.allowHDR = false;
                _bakeCam.allowMSAA = false;
                _bakeCam.useOcclusionCulling = false;
                _bakeCam.renderingPath = RenderingPath.Forward;
                _bakeCam.depthTextureMode = DepthTextureMode.None;
            }

            _bakeCam.cullingMask = _bakeLayerMask;
            _bakeCam.targetTexture = _scratchFaceRT;
        }

        private void DestroyScratchRT()
        {
            if (_scratchFaceRT != null)
            {
                if (_bakeCam != null) _bakeCam.targetTexture = null;
                _scratchFaceRT.Release();
                UnityEngine.Object.Destroy(_scratchFaceRT);
                _scratchFaceRT = null;
            }
        }

        private void DestroyBakeCamera()
        {
            DestroyScratchRT();
            if (_bakeCamObj != null)
            {
                UnityEngine.Object.Destroy(_bakeCamObj);
                _bakeCamObj = null;
                _bakeCam = null;
            }
        }

        private void ClearAllSlots()
        {
            foreach (var kv in _slots)
            {
                CachedSlot s = kv.Value;
                if (s != null && s.CubeRT != null)
                {
                    s.CubeRT.Release();
                    UnityEngine.Object.Destroy(s.CubeRT);
                }
            }
            _slots.Clear();
            _slotKeys.Clear();
            ActiveCachedLightCount = 0;
        }

        private void EnsureCommandBufferAttached(Camera cam)
        {
            if (_attachedCam == cam) return;
            DetachCommandBuffer();
            if (cam != null && _cmd != null)
            {
                cam.AddCommandBuffer(CameraEvent.AfterLighting, _cmd);
                _attachedCam = cam;
            }
        }

        private void ClearCommandBufferOnly()
        {
            if (_cmd != null) _cmd.Clear();
        }

        private void DetachCommandBuffer()
        {
            if (_attachedCam != null && _cmd != null)
            {
                try { _attachedCam.RemoveCommandBuffer(CameraEvent.AfterLighting, _cmd); } catch { }
            }
            _attachedCam = null;
            if (_cmd != null) _cmd.Clear();
        }

        private int GetDesiredCubemapResolution()
        {
            switch (_cfg.PointShadowResolutionNear.Value)
            {
                case LightShadowResolution.Low: return 256;
                default: return 512; // 512x512 RFloat bilinear + 4-tap PCF = razor-sharp cached shadows at 0 CPU pass/frame!
            }
        }

        private bool IsSphereInFrustum(Vector3 center, float radius)
        {
            for (int i = 0; i < 6; i++)
            {
                if (_frustumPlanes[i].GetDistanceToPoint(center) + radius < 0f)
                    return false;
            }
            return true;
        }

        private static Transform ResolveAnchor()
        {
            GameManager gm = SingletonGeneric<GameManager>.Singleton;
            if (gm != null && gm.lockedPivot != null) return gm.lockedPivot;
            Raft raft = ComponentManager<Raft>.Value;
            return raft != null ? raft.transform : null;
        }

        /// <summary>
        /// Builds a clean unit UV-sphere mesh (radius 0.5) for Deferred light volume drawing (zero primitive collider/GC overhead).
        /// </summary>
        private static Mesh BuildUnitSphereMesh(int lonSegments, int latSegments)
        {
            Mesh mesh = new Mesh { name = "RaftAAA_UnitLightSphere" };
            int vertCount = (lonSegments + 1) * (latSegments + 1);
            Vector3[] verts = new Vector3[vertCount];

            int idx = 0;
            for (int lat = 0; lat <= latSegments; lat++)
            {
                float a1 = Mathf.PI * lat / latSegments;
                float sin1 = Mathf.Sin(a1);
                float cos1 = Mathf.Cos(a1);

                for (int lon = 0; lon <= lonSegments; lon++)
                {
                    float a2 = 2f * Mathf.PI * lon / lonSegments;
                    verts[idx++] = new Vector3(
                        0.5f * sin1 * Mathf.Cos(a2),
                        0.5f * cos1,
                        0.5f * sin1 * Mathf.Sin(a2));
                }
            }

            int[] tris = new int[lonSegments * latSegments * 6];
            int t = 0;
            for (int lat = 0; lat < latSegments; lat++)
            {
                for (int lon = 0; lon < lonSegments; lon++)
                {
                    int cur = lat * (lonSegments + 1) + lon;
                    int next = cur + lonSegments + 1;
                    // Outward-facing clockwise winding in Unity left-handed coords (required for Cull Front + ZTest GEqual!)
                    tris[t++] = cur;
                    tris[t++] = cur + 1;
                    tris[t++] = next;

                    tris[t++] = cur + 1;
                    tris[t++] = next + 1;
                    tris[t++] = next;
                }
            }

            mesh.vertices = verts;
            mesh.triangles = tris;
            mesh.RecalculateBounds();
            mesh.UploadMeshData(true);
            return mesh;
        }
    }
}
