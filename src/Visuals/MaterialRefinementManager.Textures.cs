using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace RaftAAALighting
{
    public sealed partial class MaterialRefinementManager
    {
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
            tm.OrigEnableInstancing = mat.enableInstancing;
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

            // Enable DX11 GPU Instancing on eligible opaque shared Raft materials (pipes, fences, unpainted planks, props)
            if (_cfg.EnableVanillaEngineTurbo.Value && _cfg.VanillaEnableGPUInstancing.Value)
            {
                if (!mat.enableInstancing) mat.enableInstancing = true;
            }
            else if (mat.enableInstancing != tm.OrigEnableInstancing)
            {
                mat.enableInstancing = tm.OrigEnableInstancing;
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
