using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.AzureSky;

namespace RaftAAALighting
{
    /// <summary>
    /// Prevents vanilla Raft rain & snow particles from passing through structural raft decks, floors, roofs,
    /// overhangs, and island buildings, while providing an O(1) shared structural heightmap for:
    /// 1) Furniture-aware wet-surface sky exposure (chests/tables/grills on a deck no longer leave dry patches beneath them!)
    /// 2) Smooth spatial dry->damp->wet transitions across open roof eaves & doorways (never leaking through closed walls)
    /// 3) Exposed horizontal deck/puddle surface sampling for DeckPuddleAndRippleManager (zero extra raycasts).
    /// </summary>
    public sealed partial class RainOcclusionManager
    {
        public struct DeckSample
        {
            public int CellX;
            public int CellZ;
            public float LocalX;
            public float LocalY;
            public float LocalZ;
            public float SkyExposure;
        }

        private const int GridSize = 48;
        private const int CellCount = GridSize * GridSize;
        private const float CellSize = 0.75f;
        private const float InvCellSize = 1f / CellSize;
        private const float NoRoofSentinel = -10000f;
        private const float RayStartHeight = 60f;
        private const float RayMaxDistance = 76f;

        private static readonly FieldInfo FieldParticleController =
            typeof(Weather_Particle).GetField("particleController", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private sealed class TrackedParticleSystem
        {
            public ParticleSystem PS;
            public bool IsSnow;
        }

        private readonly ModConfig _cfg;
        private readonly WeatherAtmosphereTracker _weather;

        private readonly float[] _roofY = new float[CellCount];
        private readonly float[] _roofNormalY = new float[CellCount];
        private readonly bool[] _isFlatDeck = new bool[CellCount];
        private readonly int[] _keyX = new int[CellCount];
        private readonly int[] _keyZ = new int[CellCount];
        private readonly float[] _stampTime = new float[CellCount];

        // Cache whether a collider belongs to non-structural furniture/prop (Placeable == true) so we never call GetComponentInParent repeatedly
        private readonly Dictionary<int, bool> _colliderIsNonShelter = new Dictionary<int, bool>(512);
        private readonly Dictionary<int, bool> _colliderIsDeckSurface = new Dictionary<int, bool>(512);
        private readonly RaycastHit[] _rayHits = new RaycastHit[16];
        private readonly float[] _skippedFurnitureY = new float[16];

        private readonly List<TrackedParticleSystem> _weatherSystems = new List<TrackedParticleSystem>(16);
        private readonly HashSet<int> _trackedPsIds = new HashSet<int>();
        private readonly List<ParticleSystem> _psScratch = new List<ParticleSystem>(8);

        private ParticleSystem.Particle[] _particleBuf = new ParticleSystem.Particle[2048];

        private Camera _mainCam;
        private Transform _anchorTransform;
        private bool _usingRaftAnchor;
        private int _roofMask;
        private int _centerCellX;
        private int _centerCellZ;
        private int _scanCursor;
        private int _validCellCount;
        private int _gridRevision;
        private float _nextDiscoveryTime;
        private bool _hasActiveWeatherParticles;

        // Live telemetry & shared state
        public int TrackedWeatherSystemCount { get { return _weatherSystems.Count; } }
        public int LastFrameCulledParticles { get; private set; }
        public int CachedRoofCells { get { return _validCellCount; } }
        public int GridRevision { get { return _gridRevision; } }
        public Transform AnchorTransform { get { return _anchorTransform; } }
        public bool IsRaftAnchored { get { return _usingRaftAnchor && _anchorTransform != null; } }

        public RainOcclusionManager(ModConfig cfg, WeatherAtmosphereTracker weather)
        {
            _cfg = cfg;
            _weather = weather;
            ClearGrid();
        }

        public void OnSceneLoaded()
        {
            _mainCam = null;
            _anchorTransform = null;
            _usingRaftAnchor = false;
            _roofMask = 0;
            _weatherSystems.Clear();
            _trackedPsIds.Clear();
            _colliderIsNonShelter.Clear();
            _colliderIsDeckSurface.Clear();
            _nextDiscoveryTime = Time.unscaledTime + 1.0f;
            _hasActiveWeatherParticles = false;
            LastFrameCulledParticles = 0;
            ClearGrid();
        }

        public void ClearGrid()
        {
            for (int i = 0; i < CellCount; i++)
            {
                _keyX[i] = int.MinValue;
                _keyZ[i] = int.MinValue;
                _roofY[i] = NoRoofSentinel;
                _roofNormalY[i] = 0f;
                _isFlatDeck[i] = false;
                _stampTime[i] = -999f;
            }
            _scanCursor = 0;
            _validCellCount = 0;
            _gridRevision++;
        }

        /// <summary>
        /// Returns true if the collider belongs to placeable furniture/props/decorations (chests, tables, grills,
        /// purifiers, beds, planters, pipes, etc.) that should NOT count as an overhead roof sheltering the deck beneath.
        /// </summary>
        public bool IsNonShelterCollider(Collider col)
        {
            if (col == null) return true;
            int cid = col.GetInstanceID();
            bool cached;
            if (_colliderIsNonShelter.TryGetValue(cid, out cached))
                return cached;

            bool nonShelter = EvaluateNonShelterCollider(col);
            if (_colliderIsNonShelter.Count > 4096) _colliderIsNonShelter.Clear();
            _colliderIsNonShelter[cid] = nonShelter;
            return nonShelter;
        }

        private static bool EvaluateNonShelterCollider(Collider col)
        {
            Block block = col.GetComponentInParent<Block>();
            if (block == null)
            {
                // Not a Raft Block -> island terrain, ship hull, building roof, cave, or BlockCollisionConsolidator
                return false;
            }

            // All furniture, machines, chests, planters, chairs, tables, beds, decorations have Placeable == true
            if (block.buildableItem != null &&
                block.buildableItem.settings_buildable != null &&
                block.buildableItem.settings_buildable.Placeable)
            {
                return true;
            }

            if (block.dpsType == DPS.Pipe)
                return true;

            // Skip thin vertical non-roof structural attachments (pillars, fences, railings, ladders, collection nets)
            if (block.buildableItem != null)
            {
                string uname = block.buildableItem.UniqueName;
                if (!string.IsNullOrEmpty(uname))
                {
                    if (uname.IndexOf("Pillar", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Fence", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Railing", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("Ladder", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uname.IndexOf("CollectionNet", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private bool IsFlatDeckCollider(Collider col, float normalUp)
        {
            if (col == null || normalUp < 0.90f) return false;
            int cid = col.GetInstanceID();
            bool cached;
            if (_colliderIsDeckSurface.TryGetValue(cid, out cached))
                return cached;

            bool isDeck = false;
            int layerBit = 1 << col.gameObject.layer;

            // 1. Consolidated raft collision mesh (handles ALL distant raft deck tiles >8m away before BoxColliders wake up!)
            if (col.GetComponent<BlockCollisionConsolidator>() != null ||
                col.GetComponentInParent<BlockCollisionConsolidator>() != null)
            {
                isDeck = true;
            }
            else if ((layerBit & (LayerMasks.MASK_Block | LayerMasks.MASK_GroundMask_Raft)) != 0)
            {
                Block b = col.GetComponentInParent<Block>();
                if (b == null)
                {
                    isDeck = true;
                }
                else
                {
                    if (b.IsWalkable() ||
                        b.dpsType == DPS.Floor ||
                        b.dpsType == DPS.Ceiling ||
                        b.dpsType == DPS.FloorAndCeiling)
                    {
                        isDeck = true;
                    }
                }
            }
            else if ((layerBit & LayerMasks.MASK_Obstruction) != 0)
            {
                // Flat man-made decks/docks/floors on story islands (e.g. Vasagatan, Tangaroa, Radio Tower)
                isDeck = true;
            }

            if (_colliderIsDeckSurface.Count > 4096) _colliderIsDeckSurface.Clear();
            _colliderIsDeckSurface[cid] = isDeck;
            return isDeck;
        }

        /// <summary>
        /// Registers all ParticleSystems owned by a Weather_Particle instance (called via Harmony hook or discovery).
        /// </summary>
        public void RegisterWeatherParticle(Weather_Particle wp)
        {
            if (wp == null) return;
            bool isSnow = wp.name != null && wp.name.IndexOf("Snow", StringComparison.OrdinalIgnoreCase) >= 0;

            ParticleController pc = FieldParticleController != null
                ? FieldParticleController.GetValue(wp) as ParticleController
                : null;

            if (pc != null)
            {
                if (pc.particleSystems != null)
                {
                    for (int i = 0; i < pc.particleSystems.Count; i++)
                    {
                        RegisterParticleSystem(pc.particleSystems[i], isSnow);
                    }
                }

                _psScratch.Clear();
                pc.GetComponentsInChildren<ParticleSystem>(true, _psScratch);
                for (int i = 0; i < _psScratch.Count; i++)
                {
                    RegisterParticleSystem(_psScratch[i], isSnow);
                }
            }
            else
            {
                _psScratch.Clear();
                wp.GetComponentsInChildren<ParticleSystem>(true, _psScratch);
                for (int i = 0; i < _psScratch.Count; i++)
                {
                    RegisterParticleSystem(_psScratch[i], isSnow);
                }
            }
        }

        public void RegisterParticleSystem(ParticleSystem ps, bool isSnow)
        {
            if (ps == null) return;
            int id = ps.GetInstanceID();
            if (!_trackedPsIds.Add(id)) return;

            bool snowHint = isSnow || (ps.name != null && ps.name.IndexOf("Snow", StringComparison.OrdinalIgnoreCase) >= 0);
            _weatherSystems.Add(new TrackedParticleSystem
            {
                PS = ps,
                IsSnow = snowHint
            });
        }

        /// <summary>
        /// Invalidates roof heightmap cells near a newly built or destroyed block so occlusion & puddles update immediately.
        /// </summary>
        public void Tick(Camera cam)
        {
            _mainCam = cam;
            if (cam == null) return;

            bool rainFixOn = _cfg.EnableRainRoofFix.Value;
            bool wetOrPuddlesNeedGrid = _weather != null && _weather.Wetness > 0.04f &&
                ((_cfg.EnableMaterialRefinement.Value && _cfg.EnableRainWetSurfaces.Value) ||
                 _cfg.EnableDeckPuddlesAndRipples.Value);

            if (!rainFixOn && !wetOrPuddlesNeedGrid)
            {
                LastFrameCulledParticles = 0;
                _hasActiveWeatherParticles = false;
                return;
            }

            float now = Time.unscaledTime;

            if (rainFixOn && now >= _nextDiscoveryTime)
            {
                _nextDiscoveryTime = _weatherSystems.Count > 0 ? now + 15.0f : now + 2.5f;
                DiscoverWeatherParticles();
            }

            _hasActiveWeatherParticles = rainFixOn && CheckAnyActiveWeatherParticles();

            // Zero raycast work when weather is completely clear and deck is completely dry!
            if (!_hasActiveWeatherParticles && !wetOrPuddlesNeedGrid)
            {
                LastFrameCulledParticles = 0;
                return;
            }

            if (_roofMask == 0)
            {
                _roofMask = BuildRoofLayerMask();
                if (_roofMask == 0) return;
            }

            Vector3 camPos = cam.transform.position;
            UpdateAnchorFrame(camPos);

            Vector3 anchorCam = _anchorTransform != null
                ? _anchorTransform.InverseTransformPoint(camPos)
                : camPos;

            _centerCellX = Mathf.FloorToInt(anchorCam.x * InvCellSize);
            _centerCellZ = Mathf.FloorToInt(anchorCam.z * InvCellSize);

            UpdateHeightmapAmortized(anchorCam.y, now);

            // Filter rain/snow particles strictly inside LateUpdate (Unity's safe main-thread particle sync point —
            // NEVER inside Camera.onPreCull where mutating ParticleSystems races Unity 2021 render jobs -> ucrtbase 0xc0000409!)
            if (rainFixOn && _hasActiveWeatherParticles && _validCellCount > 0)
            {
                FilterWeatherParticles(cam);
            }
        }

        private void FilterWeatherParticles(Camera cam)
        {
            if (cam == null) return;

            bool useAnchor = _anchorTransform != null;
            Matrix4x4 worldToAnchor = useAnchor ? _anchorTransform.worldToLocalMatrix : Matrix4x4.identity;
            Vector3 anchorCamPos = useAnchor
                ? _anchorTransform.InverseTransformPoint(cam.transform.position)
                : cam.transform.position;

            float rainBelowMargin = Mathf.Clamp(_cfg.RainOcclusionMargin.Value, 0.20f, 1.20f);
            const float rainAboveMargin = 0.14f;
            const float snowBelowMargin = 0.25f;
            const float snowAboveMargin = 0.10f;

            int totalCulled = 0;

            for (int s = _weatherSystems.Count - 1; s >= 0; s--)
            {
                TrackedParticleSystem entry = _weatherSystems[s];
                ParticleSystem ps = entry.PS;
                if (ps == null)
                {
                    _weatherSystems.RemoveAt(s);
                    continue;
                }

                if (!ps.gameObject.activeInHierarchy) continue;
                int pCount = ps.particleCount;
                if (pCount <= 0) continue;

                try
                {
                    int needed = Mathf.Max(pCount, ps.main.maxParticles);
                    if (needed > _particleBuf.Length)
                    {
                        int newSize = Mathf.NextPowerOfTwo(needed);
                        _particleBuf = new ParticleSystem.Particle[newSize];
                    }

                    int count = ps.GetParticles(_particleBuf);
                    if (count <= 0) continue;

                    ParticleSystem.MainModule main = ps.main;
                    ParticleSystemSimulationSpace simSpace = main.simulationSpace;
                    bool needsMatrix;
                    Matrix4x4 p2a;

                    if (simSpace == ParticleSystemSimulationSpace.World)
                    {
                        needsMatrix = useAnchor;
                        p2a = worldToAnchor;
                    }
                    else if (simSpace == ParticleSystemSimulationSpace.Local)
                    {
                        needsMatrix = true;
                        p2a = useAnchor
                            ? worldToAnchor * ps.transform.localToWorldMatrix
                            : ps.transform.localToWorldMatrix;
                    }
                    else
                    {
                        Transform custom = main.customSimulationSpace;
                        if (custom != null)
                        {
                            needsMatrix = true;
                            p2a = useAnchor
                                ? worldToAnchor * custom.localToWorldMatrix
                                : custom.localToWorldMatrix;
                        }
                        else
                        {
                            needsMatrix = useAnchor;
                            p2a = worldToAnchor;
                        }
                    }

                    float belowMargin = entry.IsSnow ? snowBelowMargin : rainBelowMargin;
                    float aboveMargin = entry.IsSnow ? snowAboveMargin : rainAboveMargin;
                    float camY = anchorCamPos.y;

                    int alive = count;
                    for (int i = 0; i < alive; i++)
                    {
                        Vector3 pos = needsMatrix
                            ? p2a.MultiplyPoint3x4(_particleBuf[i].position)
                            : _particleBuf[i].position;

                        int cx = Mathf.FloorToInt(pos.x * InvCellSize);
                        int cz = Mathf.FloorToInt(pos.z * InvCellSize);
                        int slot = ModGrid(cx) * GridSize + ModGrid(cz);

                        if (_keyX[slot] == cx && _keyZ[slot] == cz)
                        {
                            float roofY = _roofY[slot];
                            if (roofY > NoRoofSentinel + 1f)
                            {
                                float margin = (camY < roofY + 0.15f) ? belowMargin : aboveMargin;
                                if (pos.y <= roofY + margin)
                                {
                                    alive--;
                                    _particleBuf[i] = _particleBuf[alive];
                                    i--;
                                }
                            }
                        }
                    }

                    if (alive != count)
                    {
                        ps.SetParticles(_particleBuf, alive);
                        totalCulled += (count - alive);
                    }
                }
                catch { }
            }

            LastFrameCulledParticles = totalCulled;
        }

        private void DiscoverWeatherParticles()
        {
            if (_weather != null && _weather.SkyController != null)
            {
                AzureSkyController sky = _weather.SkyController;
                if (sky.rainParticle != null) RegisterParticleSystem(sky.rainParticle, false);
                if (sky.snowParticle != null) RegisterParticleSystem(sky.snowParticle, true);
            }

            Weather_Particle[] wps = UnityEngine.Object.FindObjectsOfType<Weather_Particle>(true);
            for (int i = 0; i < wps.Length; i++)
            {
                RegisterWeatherParticle(wps[i]);
            }
        }

        private bool CheckAnyActiveWeatherParticles()
        {
            for (int i = _weatherSystems.Count - 1; i >= 0; i--)
            {
                ParticleSystem ps = _weatherSystems[i].PS;
                if (ps == null)
                {
                    _weatherSystems.RemoveAt(i);
                    continue;
                }
                if (ps.gameObject.activeInHierarchy && (ps.isPlaying || ps.particleCount > 0))
                    return true;
            }
            return false;
        }

    }
}
