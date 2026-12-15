using System;
using System.Collections.Generic;
using UnityEngine;

namespace RaftAAALighting
{
    public sealed partial class RainOcclusionManager
    {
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

            // Sample 5x5 surrounding cells (1.50m radius = spans full adjacent 1.5m Raft planks!)
            // with smooth Gaussian weights so dry->damp->wet transitions feather softly across roof eaves & stairwells.
            float neighborOpenWeight = 0f;
            float neighborTotalWeight = 0f;
            Vector3 openDirAnchor = Vector3.zero;

            for (int dz = -2; dz <= 2; dz++)
            {
                int nz = cz + dz;
                int gz = ModGrid(nz);
                for (int dx = -2; dx <= 2; dx++)
                {
                    if (dx == 0 && dz == 0) continue;
                    int d2 = dx * dx + dz * dz;
                    if (d2 > 5) continue; // Circular 5x5 kernel (skip far corners)

                    int nx = cx + dx;
                    int slot = ModGrid(nx) * GridSize + gz;
                    if (_keyX[slot] != nx || _keyZ[slot] != nz) continue;

                    // Smooth Gaussian kernel: dist 1 -> 0.68, dist sqrt(2) -> 0.46, dist 2 -> 0.21, dist sqrt(5) -> 0.14
                    float w = Mathf.Exp(-d2 * 0.385f);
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
                // Open-sky surface: softly ramp from 0.42 right inside a tight stairwell/eave up to 1.00 fully exposed
                exposure = Mathf.Lerp(0.42f, 1.0f, neighborRatio);
                return true;
            }

            // Center is under a roof!
            // If all 5x5 neighbors are also under roof, it's deep indoors -> 100% DRY (zero raycasts)
            if (neighborRatio < 0.04f)
            {
                exposure = 0f;
                return true;
            }

            // Center is within 1.5m of an open roof boundary / stairwell / doorway.
            // Cast ONE short horizontal probe toward the open-sky direction to check if a closed solid wall blocks rain mist!
            if (openDirAnchor.sqrMagnitude > 0.001f)
            {
                Vector3 dirLocal = openDirAnchor.normalized;
                Vector3 dirWorld = _anchorTransform != null
                    ? _anchorTransform.TransformDirection(dirLocal)
                    : dirLocal;
                Vector3 probeOrigin = new Vector3(worldCenter.x, worldTopY + 0.55f, worldCenter.z);

                if (Physics.Raycast(probeOrigin, dirWorld, 1.45f, LayerMasks.MASK_Block | LayerMasks.MASK_Obstruction, QueryTriggerInteraction.Ignore))
                {
                    // Closed solid wall between this indoor floor and the outdoor rain -> keep 100% DRY!
                    exposure = 0f;
                    return true;
                }
            }

            // Open porch / stairwell border / roof eaves with no blocking wall -> soft misty damp feathering (0.08..0.52)
            exposure = Mathf.Clamp(neighborRatio * 0.68f, 0.08f, 0.52f);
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
