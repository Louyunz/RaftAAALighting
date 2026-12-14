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
    public sealed class RainOcclusionManager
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
        public void InvalidateAroundWorldPoint(Vector3 worldPos, float radius = 2.5f)
        {
            if (_validCellCount == 0) return;

            Vector3 p = _anchorTransform != null
                ? _anchorTransform.InverseTransformPoint(worldPos)
                : worldPos;

            int minX = Mathf.FloorToInt((p.x - radius) * InvCellSize);
            int maxX = Mathf.FloorToInt((p.x + radius) * InvCellSize);
            int minZ = Mathf.FloorToInt((p.z - radius) * InvCellSize);
            int maxZ = Mathf.FloorToInt((p.z + radius) * InvCellSize);

            bool invalidatedAny = false;
            for (int cx = minX; cx <= maxX; cx++)
            {
                int gx = ModGrid(cx);
                for (int cz = minZ; cz <= maxZ; cz++)
                {
                    int slot = gx * GridSize + ModGrid(cz);
                    if (_keyX[slot] == cx && _keyZ[slot] == cz)
                    {
                        _keyX[slot] = int.MinValue;
                        _isFlatDeck[slot] = false;
                        _validCellCount = Mathf.Max(0, _validCellCount - 1);
                        invalidatedAny = true;
                    }
                }
            }

            if (invalidatedAny)
            {
                _gridRevision++;
            }
        }

        /// <summary>
        /// Computes a smooth 0..1 sky exposure factor for dry->damp->wet transitions:
        /// - 0.0 = sheltered indoors behind walls/under solid roof
        /// - 0.2..0.5 = semi-damp transition under open roof eaves / open doorways (blocked by closed walls!)
        /// - 0.6..0.9 = outer roof edge
        /// - 1.0 = full open-sky deck
        /// </summary>
        public bool TrySampleSkyExposure(Vector3 worldCenter, float worldTopY, out float exposure, out bool centerExposed)
        {
            exposure = 1f;
            centerExposed = true;
            if (_validCellCount == 0) return false;

            Vector3 p = _anchorTransform != null
                ? _anchorTransform.InverseTransformPoint(new Vector3(worldCenter.x, worldTopY, worldCenter.z))
                : new Vector3(worldCenter.x, worldTopY, worldCenter.z);

            int cx = Mathf.FloorToInt(p.x * InvCellSize);
            int cz = Mathf.FloorToInt(p.z * InvCellSize);
            int centerSlot = ModGrid(cx) * GridSize + ModGrid(cz);

            if (_keyX[centerSlot] != cx || _keyZ[centerSlot] != cz)
                return false;

            float topThreshold = p.y + 0.35f;
            float centerRoofY = _roofY[centerSlot];
            centerExposed = (centerRoofY <= NoRoofSentinel + 1f) || (centerRoofY <= topThreshold);

            // Sample 8 surrounding cells (0.75m radius) to compute smooth spatial dry->wet feathering near roof edges
            float neighborOpenWeight = 0f;
            float neighborTotalWeight = 0f;
            Vector3 openDirAnchor = Vector3.zero;

            for (int dz = -1; dz <= 1; dz++)
            {
                int nz = cz + dz;
                int gz = ModGrid(nz);
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dz == 0) continue;
                    int nx = cx + dx;
                    int slot = ModGrid(nx) * GridSize + gz;
                    if (_keyX[slot] != nx || _keyZ[slot] != nz) continue;

                    float w = (dx == 0 || dz == 0) ? 1.0f : 0.6f;
                    neighborTotalWeight += w;

                    float nRoof = _roofY[slot];
                    bool nOpen = (nRoof <= NoRoofSentinel + 1f) || (nRoof <= topThreshold);
                    if (nOpen)
                    {
                        neighborOpenWeight += w;
                        openDirAnchor.x += dx * w;
                        openDirAnchor.z += dz * w;
                    }
                }
            }

            float neighborRatio = neighborTotalWeight > 0.01f ? (neighborOpenWeight / neighborTotalWeight) : (centerExposed ? 1f : 0f);

            if (centerExposed)
            {
                // Open-sky surface: feather slightly from 0.62 right next to an overhang up to 1.00 fully exposed
                exposure = Mathf.Lerp(0.62f, 1.0f, neighborRatio);
                return true;
            }

            // Center is under a roof!
            // If all neighbors are also under roof, it's deep indoors -> 100% DRY (zero raycasts)
            if (neighborRatio < 0.05f)
            {
                exposure = 0f;
                return true;
            }

            // Center is right along a roof boundary (porch overhang / doorway / closed exterior wall).
            // Cast ONE short horizontal probe toward the open-sky direction to check if a closed wall blocks rain mist!
            if (openDirAnchor.sqrMagnitude > 0.001f)
            {
                Vector3 dirLocal = openDirAnchor.normalized;
                Vector3 dirWorld = _anchorTransform != null
                    ? _anchorTransform.TransformDirection(dirLocal)
                    : dirLocal;
                Vector3 probeOrigin = new Vector3(worldCenter.x, worldTopY + 0.55f, worldCenter.z);

                if (Physics.Raycast(probeOrigin, dirWorld, 0.90f, LayerMasks.MASK_Block | LayerMasks.MASK_Obstruction, QueryTriggerInteraction.Ignore))
                {
                    // Closed solid wall between this indoor floor and the outdoor rain -> keep 100% DRY!
                    exposure = 0f;
                    return true;
                }
            }

            // Open porch / roof eaves / doorway with no wall blocking -> subtle damp wind-mist transition (0.18..0.46)!
            exposure = Mathf.Clamp(neighborRatio * 0.52f, 0.16f, 0.46f);
            return true;
        }

        /// <summary>
        /// Collects cached open-sky horizontal flat deck cells around the camera for puddles & raindrop ripples
        /// with ZERO extra physics raycasts!
        /// </summary>
        public void CollectExposedFlatDeckCells(Vector3 camWorldPos, float radiusMeters, List<DeckSample> outSamples)
        {
            outSamples.Clear();
            if (_validCellCount == 0) return;

            Vector3 anchorCam = _anchorTransform != null
                ? _anchorTransform.InverseTransformPoint(camWorldPos)
                : camWorldPos;

            int radiusCells = Mathf.Min(GridSize / 2 - 1, Mathf.CeilToInt(radiusMeters * InvCellSize));
            int centerX = Mathf.FloorToInt(anchorCam.x * InvCellSize);
            int centerZ = Mathf.FloorToInt(anchorCam.z * InvCellSize);
            float maxDistSq = radiusMeters * radiusMeters;

            // Expand outward in concentric square rings (r = 0, 1, 2, ... radiusCells)
            // so cells closest to the player are ALWAYS collected first (never starved by MaxPuddleQuads on giant rafts!)
            for (int r = 0; r <= radiusCells; r++)
            {
                if (r == 0)
                {
                    TryAddFlatDeckSample(centerX, centerZ, anchorCam, maxDistSq, outSamples);
                    continue;
                }

                // Top & bottom edges of ring r
                for (int dx = -r; dx <= r; dx++)
                {
                    TryAddFlatDeckSample(centerX + dx, centerZ - r, anchorCam, maxDistSq, outSamples);
                    TryAddFlatDeckSample(centerX + dx, centerZ + r, anchorCam, maxDistSq, outSamples);
                }
                // Left & right edges of ring r (excluding corners already visited)
                for (int dz = -r + 1; dz <= r - 1; dz++)
                {
                    TryAddFlatDeckSample(centerX - r, centerZ + dz, anchorCam, maxDistSq, outSamples);
                    TryAddFlatDeckSample(centerX + r, centerZ + dz, anchorCam, maxDistSq, outSamples);
                }
            }
        }

        private void TryAddFlatDeckSample(int cx, int cz, Vector3 anchorCam, float maxDistSq, List<DeckSample> outSamples)
        {
            int slot = ModGrid(cx) * GridSize + ModGrid(cz);
            if (_keyX[slot] != cx || _keyZ[slot] != cz) return;
            if (!_isFlatDeck[slot]) return;

            float roofY = _roofY[slot];
            if (roofY <= NoRoofSentinel + 1f) return;

            // Skip decks way above or way below the player (> 6.5m vertical separation)
            if (Mathf.Abs(roofY - anchorCam.y) > 6.5f) return;

            float localX = (cx + 0.5f) * CellSize;
            float localZ = (cz + 0.5f) * CellSize;
            float dxM = localX - anchorCam.x;
            float dzM = localZ - anchorCam.z;
            if (dxM * dxM + dzM * dzM > maxDistSq) return;

            // Compute smooth exposure vs surrounding cells
            float openW = 0f;
            float totalW = 0f;
            float roofThreshold = roofY + 0.45f;

            for (int oz = -1; oz <= 1; oz++)
            {
                int nz = cz + oz;
                int ngz = ModGrid(nz);
                for (int ox = -1; ox <= 1; ox++)
                {
                    if (ox == 0 && oz == 0) continue;
                    int nx = cx + ox;
                    int nslot = ModGrid(nx) * GridSize + ngz;
                    if (_keyX[nslot] != nx || _keyZ[nslot] != nz) continue;

                    totalW += 1f;
                    float nr = _roofY[nslot];
                    if (nr <= roofThreshold) openW += 1f;
                }
            }

            float exposure = totalW > 0.5f ? Mathf.Lerp(0.45f, 1.0f, openW / totalW) : 1.0f;

            outSamples.Add(new DeckSample
            {
                CellX = cx,
                CellZ = cz,
                LocalX = localX,
                LocalY = roofY,
                LocalZ = localZ,
                SkyExposure = exposure
            });
        }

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

        private void UpdateAnchorFrame(Vector3 camPos)
        {
            Raft raft = ComponentManager<Raft>.Value;
            Transform desiredAnchor = null;

            if (raft != null)
            {
                float distSq = (camPos - raft.transform.position).sqrMagnitude;
                float threshold = _usingRaftAnchor ? (65f * 65f) : (55f * 55f);
                if (distSq <= threshold)
                {
                    desiredAnchor = ResolveRaftBlockAnchor(raft);
                }
            }

            if (desiredAnchor != _anchorTransform)
            {
                _anchorTransform = desiredAnchor;
                _usingRaftAnchor = desiredAnchor != null;
                ClearGrid();
            }
        }

        /// <summary>
        /// Resolves the exact parent Transform that all placed Raft blocks live under (GameManager.lockedPivot,
        /// which pitches, rolls, and heaves with Buoyancy.rotatePivot on ocean waves — unlike Raft.transform which stays flat!).
        /// </summary>
        private static Transform ResolveRaftBlockAnchor(Raft raft)
        {
            GameManager gm = SingletonGeneric<GameManager>.Singleton;
            if (gm != null && gm.lockedPivot != null)
                return gm.lockedPivot;

            List<Block> blocks = BlockCreator.GetPlacedBlocks();
            if (blocks != null)
            {
                for (int i = 0; i < blocks.Count; i++)
                {
                    Block b = blocks[i];
                    if (b != null && b.transform != null && b.transform.parent != null)
                        return b.transform.parent;
                }
            }

            return raft != null ? raft.transform : null;
        }

        private void UpdateHeightmapAmortized(float anchorCamY, float now)
        {
            int half = GridSize / 2;
            int minX = _centerCellX - half;
            int minZ = _centerCellZ - half;

            // Populate unseen grid cells rapidly (128 rays/frame -> full 36m x 36m grid ready in ~0.3s, zero pop-in!)
            // then drop to ultra-light 16 rays/frame steady-state background refresh
            int rayBudget = _validCellCount < CellCount ? 128 : 16;
            int raysUsed = 0;
            bool anyChanged = false;

            // Priority 1: Immediately fill missing cells in a generous 19x19 zone around the player (~14m x 14m)
            const int nearRadius = 9;
            for (int dz = -nearRadius; dz <= nearRadius && raysUsed < 128; dz++)
            {
                int cz = _centerCellZ + dz;
                int gz = ModGrid(cz);
                for (int dx = -nearRadius; dx <= nearRadius && raysUsed < 128; dx++)
                {
                    int cx = _centerCellX + dx;
                    int slot = ModGrid(cx) * GridSize + gz;
                    if (_keyX[slot] != cx || _keyZ[slot] != cz)
                    {
                        if (SampleCell(slot, cx, cz, anchorCamY, now)) anyChanged = true;
                        raysUsed++;
                    }
                }
            }

            // Priority 2: Amortized fill of remaining outer grid cells + gentle periodic refresh
            const float refreshPeriod = 4.0f;
            int inspected = 0;
            int maxInspect = 384;

            while (raysUsed < rayBudget && inspected < maxInspect)
            {
                int idx = _scanCursor;
                _scanCursor++;
                if (_scanCursor >= CellCount) _scanCursor = 0;
                inspected++;

                int localX = idx / GridSize;
                int localZ = idx - localX * GridSize;
                int cx = minX + localX;
                int cz = minZ + localZ;
                int slot = ModGrid(cx) * GridSize + ModGrid(cz);

                bool isMissing = (_keyX[slot] != cx || _keyZ[slot] != cz);
                bool isStale = !isMissing && (now - _stampTime[slot] >= refreshPeriod);

                if (isMissing || isStale)
                {
                    if (SampleCell(slot, cx, cz, anchorCamY, now)) anyChanged = true;
                    raysUsed++;
                }
            }

            if (anyChanged)
            {
                _gridRevision++;
            }
        }

        private bool SampleCell(int slot, int cx, int cz, float anchorCamY, float now)
        {
            bool wasMissing = (_keyX[slot] == int.MinValue);
            float prevRoofY = _roofY[slot];
            bool prevFlat = _isFlatDeck[slot];

            float localX = (cx + 0.5f) * CellSize;
            float localZ = (cz + 0.5f) * CellSize;

            // Cast along the anchor's local down axis (-lockedPivot.up when on Raft) so wave pitch/roll
            // never shifts horizontal columns or changes the invariant deck localY!
            Vector3 upDir;
            Vector3 rayOrigin;
            if (_anchorTransform != null)
            {
                upDir = _anchorTransform.up;
                rayOrigin = _anchorTransform.TransformPoint(new Vector3(localX, anchorCamY + RayStartHeight, localZ));
            }
            else
            {
                upDir = Vector3.up;
                rayOrigin = new Vector3(localX, anchorCamY + RayStartHeight, localZ);
            }

            int hitCount = Physics.RaycastNonAlloc(rayOrigin, -upDir, _rayHits, RayMaxDistance, _roofMask, QueryTriggerInteraction.Ignore);

            float roofY = NoRoofSentinel;
            float normalUp = 0f;
            bool isFlatDeck = false;

            if (hitCount > 0)
            {
                // Insertion-sort hits by ascending distance (top-most surface first; zero allocation)
                for (int i = 1; i < hitCount; i++)
                {
                    RaycastHit key = _rayHits[i];
                    int j = i - 1;
                    while (j >= 0 && _rayHits[j].distance > key.distance)
                    {
                        _rayHits[j + 1] = _rayHits[j];
                        j--;
                    }
                    _rayHits[j + 1] = key;
                }

                int skippedCount = 0;

                for (int i = 0; i < hitCount; i++)
                {
                    RaycastHit hit = _rayHits[i];
                    Collider col = hit.collider;
                    if (col == null) continue;

                    // Skip placeable furniture/props/decorations so chests, tables, grills, planters, etc.
                    // NEVER falsely shelter the wooden deck underneath!
                    if (IsNonShelterCollider(col))
                    {
                        if (skippedCount < _skippedFurnitureY.Length)
                        {
                            _skippedFurnitureY[skippedCount++] = hit.distance;
                        }
                        continue;
                    }

                    // If a consolidated MeshCollider hit coincides with an already-skipped furniture collider along the ray, skip it too
                    if (skippedCount > 0 && col is MeshCollider)
                    {
                        bool matchesFurniture = false;
                        for (int k = 0; k < skippedCount; k++)
                        {
                            if (Mathf.Abs(hit.distance - _skippedFurnitureY[k]) < 0.18f)
                            {
                                matchesFurniture = true;
                                break;
                            }
                        }
                        if (matchesFurniture) continue;
                    }

                    // Measure surface flatness against the anchor's up vector (works even during steep wave roll!)
                    float upDot = Vector3.Dot(hit.normal, upDir);
                    if (upDot < 0.20f) continue;

                    roofY = _anchorTransform != null
                        ? _anchorTransform.InverseTransformPoint(hit.point).y
                        : hit.point.y;
                    normalUp = upDot;
                    isFlatDeck = IsFlatDeckCollider(col, upDot);
                    break;
                }
            }

            _keyX[slot] = cx;
            _keyZ[slot] = cz;
            _roofY[slot] = roofY;
            _roofNormalY[slot] = normalUp;
            _isFlatDeck[slot] = isFlatDeck;
            _stampTime[slot] = now;

            if (wasMissing && _validCellCount < CellCount)
            {
                _validCellCount++;
            }

            return wasMissing || prevFlat != isFlatDeck || Mathf.Abs(prevRoofY - roofY) > 0.08f;
        }

        private static int ModGrid(int v)
        {
            int m = v % GridSize;
            return m < 0 ? m + GridSize : m;
        }

        private static int BuildRoofLayerMask()
        {
            int mask = LayerMasks.MASK_Block | LayerMasks.MASK_Obstruction | LayerMasks.MASK_GroundMask;
            if (mask == 0) return 0;

            int exclude = (1 << 1) | (1 << 2) | (1 << 4) | (1 << 5);
            exclude |= LayerMasks.MASK_Water;
            exclude |= LayerMasks.MASK_Item;
            exclude |= LayerMasks.MASK_DroppedItem;
            exclude |= LayerMasks.MASK_BuildQuad;
            exclude |= LayerMasks.MASK_TransparentFX;
            exclude |= LayerMasks.MASK_RemotePlayer;
            exclude |= LayerMasks.MASK_Players;

            int handLayer = LayerMask.NameToLayer("HandCamera");
            if (handLayer >= 0) exclude |= (1 << handLayer);

            return mask & ~exclude;
        }
    }
}
