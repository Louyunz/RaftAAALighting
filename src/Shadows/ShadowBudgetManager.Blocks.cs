using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace RaftAAALighting
{
    public sealed partial class ShadowBudgetManager
    {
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

                // Ensure any non-singularity lights on placed blocks (candles, campfires, etc.) are tracked immediately
                _blockLightScratch.Clear();
                block.GetComponentsInChildren<Light>(true, _blockLightScratch);
                for (int li = 0; li < _blockLightScratch.Count; li++)
                {
                    RegisterLight(_blockLightScratch[li], false);
                }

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
                    bool isLightFixture = block.GetComponentInChildren<LightSingularityExternal>(true) != null ||
                                          block.GetComponentInChildren<Light>(true) != null;
                    _mrScratch.Clear();
                    block.GetComponentsInChildren<MeshRenderer>(false, _mrScratch);
                    for (int i = 0; i < _mrScratch.Count; i++)
                    {
                        MeshRenderer mr = _mrScratch[i];
                        if (mr == null) continue;
                        int id = mr.GetInstanceID();
                        if (_modifiedRenderers.ContainsKey(id)) continue;

                        ShadowCastingMode mode = mr.shadowCastingMode;
                        // For light fixtures (lanterns/lamps/torches), ALWAYS record even if already ShadowCastingMode.Off,
                        // so CachedPointShadowManager excludes their housing/glass during Camera.RenderWithShader bakes!
                        if (mode == ShadowCastingMode.Off && !isLightFixture) continue;

                        // Safety size check: never strip shadows from unexpectedly large meshes (> 0.85m) unless always clutter
                        if (!IsAlwaysClutterBlock(block) && mr.bounds.size.magnitude > 0.85f)
                            continue;

                        _modifiedRenderers[id] = new TrackedRenderer
                        {
                            Renderer = mr,
                            OriginalMode = mode,
                            IsClutterCulled = true
                        };
                        if (mode != ShadowCastingMode.Off)
                        {
                            mr.shadowCastingMode = ShadowCastingMode.Off;
                            CulledClutterShadowCount++;
                        }
                    }
                    // If a light fixture/lantern housing was just clutter-culled after initial bake, rebake nearby cached lights
                    if (_cachedShadows != null && isLightFixture)
                    {
                        _cachedShadows.InvalidateNearWorldPoint(block.transform.position, 2.0f);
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

            // Never strip shadows from storage chests/lockers/fridges (even small lid submeshes!)
            if (block != null && block.GetComponentInChildren<Storage_Small>(true) != null)
                return false;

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
