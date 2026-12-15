using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace RaftAAALighting
{
    public sealed partial class MaterialRefinementManager
    {
        private void ProcessOutdoorWetnessBatch(int maxPerFrame, float wetStrength, float now, Vector3 camPos, bool hasCam)
        {
            int total = _rendererKeys.Count;
            if (total == 0) return;

            const float maxWetDistSq = 42f * 42f;
            const float dryOutDistSq = 48f * 48f;

            int shelterMask = LayerMasks.MASK_Block | LayerMasks.MASK_Obstruction;
            int maxScan = Mathf.Min(total, 512);
            int workDone = 0;
            int wetRunningDelta = 0;

            for (int n = 0; n < maxScan && workDone < maxPerFrame; n++)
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

                if (!entry.Renderer.enabled || !entry.Renderer.gameObject.activeInHierarchy)
                {
                    _wetCursor++;
                    continue;
                }

                // Distance culling: never break batching with MaterialPropertyBlock on distant island/world objects!
                // Note: skipped distant renderers do NOT consume workDone budget so nearby raft decks update in <0.2s!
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
                            workDone++;
                        }
                        _wetCursor++;
                        continue;
                    }
                }

                // Re-check smooth 0..1 sky exposure every ~1.2s, OR immediately if previously outside the heightmap
                bool needShelterCheck = (now >= entry.NextShelterCheckTime) || !entry.UsedHeightmap;
                if (needShelterCheck)
                {
                    bool usedHm;
                    float exp = EvaluateSkyExposure(entry.Renderer, shelterMask, out usedHm);
                    if (usedHm || now >= entry.NextShelterCheckTime)
                    {
                        entry.SkyExposure = exp;
                        entry.UsedHeightmap = usedHm;
                        entry.NextShelterCheckTime = now + (usedHm ? 1.2f : 0.6f);
                    }
                    workDone++;
                }

                // Quantize target wetness into 6 smooth steps (0.0, 0.2, 0.4, 0.6, 0.8, 1.0) so decks transition
                // visibly across both space (roof eaves/doorways) and time (soaking & drying) without per-frame MPB churn!
                float rawTarget = wetStrength * entry.SkyExposure;
                float targetWet = rawTarget < 0.08f ? 0f : Mathf.Clamp01(Mathf.Round(rawTarget * 5f) * 0.2f);

                if (targetWet > 0.02f)
                {
                    if (!entry.IsCurrentlyWet || Mathf.Abs(targetWet - entry.AppliedWetLevel) >= 0.15f)
                    {
                        // Respect 1 texture bake/frame budget — BREAK without advancing _wetCursor so this block
                        // is baked immediately on the very next frame instead of waiting a full sweep!
                        if (entry.PrimaryMat.SmoothTexPropId != 0 &&
                            entry.PrimaryMat.OrigSmoothTex != null &&
                            !_texVariantCache.ContainsKey(entry.PrimaryMat.OrigSmoothTex.GetInstanceID()) &&
                            _bakesThisFrame >= 1)
                        {
                            break;
                        }

                        ApplyWetPropertyBlock(entry, targetWet);
                        if (!entry.IsCurrentlyWet)
                        {
                            entry.IsCurrentlyWet = true;
                            wetRunningDelta++;
                        }
                        entry.AppliedWetLevel = targetWet;
                        workDone++;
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
                        workDone++;
                    }
                }

                _wetCursor++;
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
        private float EvaluateSkyExposure(Renderer r, int shelterMask, out bool usedHeightmap)
        {
            Bounds b = r.bounds;
            usedHeightmap = false;

            if (_rainOcclusion != null)
            {
                float exposure;
                bool centerExposed;
                if (_rainOcclusion.TrySampleSkyExposure(b.center, b.max.y, out exposure, out centerExposed))
                {
                    usedHeightmap = true;
                    if (exposure <= 0.01f) return 0f;
                    // For floors, foundations, roofs, and furniture (<= 1.25m tall), the heightmap exposure is exact!
                    if (b.size.y <= 1.25f) return exposure;

                    // Tall vertical wall (> 1.25m): verify no structural ceiling directly caps it (ignoring furniture)
                    if (HasOverheadStructuralHit(new Vector3(b.center.x, b.center.y, b.center.z), r.transform, shelterMask))
                        return Mathf.Min(exposure, 0.25f);
                    return exposure;
                }
            }

            // Fallback (outside 36m roof heightmap): long-range 64m wave-aligned upward raycast (catches tall domes & multi-story roofs!)
            Vector3 upDir = Vector3.up;
            GameManager gm = SingletonGeneric<GameManager>.Singleton;
            if (gm != null && gm.lockedPivot != null)
            {
                upDir = gm.lockedPivot.up;
            }

            Vector3 topOrigin = b.center + upDir * (b.extents.y + 0.12f);
            if (HasOverheadStructuralHit(topOrigin, r.transform, shelterMask, upDir))
                return 0f;

            if (b.size.y > 1.25f && HasOverheadStructuralHit(b.center, r.transform, shelterMask, upDir))
                return 0f;

            return 1f;
        }

        private bool HasOverheadStructuralHit(Vector3 origin, Transform selfTransform, int shelterMask)
        {
            return HasOverheadStructuralHit(origin, selfTransform, shelterMask, Vector3.up);
        }

        private bool HasOverheadStructuralHit(Vector3 origin, Transform selfTransform, int shelterMask, Vector3 upDir)
        {
            int hits = Physics.RaycastNonAlloc(origin, upDir, _upRayHits, 64f, shelterMask, QueryTriggerInteraction.Ignore);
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

    }
}
