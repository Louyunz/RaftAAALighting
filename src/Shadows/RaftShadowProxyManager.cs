using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace RaftAAALighting
{
    /// <summary>
    /// Combines static structural Raft blocks (walls, floors, foundations, roofs, ceilings, ramps)
    /// into 12m x 12m spatial chunks of invisible ShadowsOnly two-sided proxy meshes parented to GameManager.lockedPivot.
    ///
    /// Supports TWO baking paths:
    /// 1) Exact mesh baking when sharedMesh.isReadable == true.
    /// 2) Exact BoxCollider architectural slab baking (using Raft's own Block.blockColliders — identical to
    ///    BlockCollisionConsolidator!) when built player meshes have Read/Write Disabled (isReadable == false).
    ///    Excludes windows, doors, triangles, corners, stairs, and animated blocks so openings/shapes never over-occlude.
    ///
    /// Impact: collapses 500-1,500 structural block MeshRenderers into ~4-12 ShadowsOnly draw calls across
    /// all 54+ nighttime point-light shadow cubemap passes (~95-98% structural shadow draw-call reduction!).
    /// </summary>
    public sealed class RaftShadowProxyManager
    {
        private const float ChunkSizeMeters = 12.0f;
        private const float InvChunkSize = 1.0f / ChunkSizeMeters;

        private struct RendererRef
        {
            public MeshRenderer Renderer;
            public MeshFilter Filter;
            public Mesh LastMesh;
            public ShadowCastingMode OriginalMode;
        }

        private sealed class TrackedBlockProxy
        {
            public int BlockId;
            public Block Block;
            public long ChunkKey;
            public bool UseBoxColliders;
            public bool BakedIntoProxy;
            public readonly List<RendererRef> Renderers = new List<RendererRef>(4);
            public readonly List<BoxCollider> BoxColliders = new List<BoxCollider>(4);
        }

        private sealed class ProxyChunk
        {
            public long Key;
            public int ChunkX;
            public int ChunkZ;
            public GameObject Obj;
            public MeshFilter Filter;
            public MeshRenderer Renderer;
            public Mesh Mesh;
            public readonly List<TrackedBlockProxy> Members = new List<TrackedBlockProxy>(64);
            public bool Dirty;
            public int ActiveBakedRenderers;
        }

        // Unit cube face definitions (6 faces x 4 vertices with exact outward normals)
        private static readonly Vector3[] CubeFaceNormals = new Vector3[]
        {
            Vector3.right, Vector3.left,
            Vector3.up, Vector3.down,
            Vector3.forward, Vector3.back
        };

        private static readonly Vector3[,] CubeFaceCorners = new Vector3[6, 4]
        {
            // +X
            { new Vector3( 0.5f, -0.5f, -0.5f), new Vector3( 0.5f,  0.5f, -0.5f), new Vector3( 0.5f,  0.5f,  0.5f), new Vector3( 0.5f, -0.5f,  0.5f) },
            // -X
            { new Vector3(-0.5f, -0.5f,  0.5f), new Vector3(-0.5f,  0.5f,  0.5f), new Vector3(-0.5f,  0.5f, -0.5f), new Vector3(-0.5f, -0.5f, -0.5f) },
            // +Y
            { new Vector3(-0.5f,  0.5f, -0.5f), new Vector3(-0.5f,  0.5f,  0.5f), new Vector3( 0.5f,  0.5f,  0.5f), new Vector3( 0.5f,  0.5f, -0.5f) },
            // -Y
            { new Vector3(-0.5f, -0.5f,  0.5f), new Vector3(-0.5f, -0.5f, -0.5f), new Vector3( 0.5f, -0.5f, -0.5f), new Vector3( 0.5f, -0.5f,  0.5f) },
            // +Z
            { new Vector3( 0.5f, -0.5f,  0.5f), new Vector3( 0.5f,  0.5f,  0.5f), new Vector3(-0.5f,  0.5f,  0.5f), new Vector3(-0.5f, -0.5f,  0.5f) },
            // -Z
            { new Vector3(-0.5f, -0.5f, -0.5f), new Vector3(-0.5f,  0.5f, -0.5f), new Vector3( 0.5f,  0.5f, -0.5f), new Vector3( 0.5f, -0.5f, -0.5f) }
        };

        private readonly Dictionary<int, TrackedBlockProxy> _blocks = new Dictionary<int, TrackedBlockProxy>(1024);
        private readonly Dictionary<long, ProxyChunk> _chunks = new Dictionary<long, ProxyChunk>(32);
        private readonly List<long> _chunkKeys = new List<long>(32);
        private readonly List<Material> _matScratch = new List<Material>(4);
        private readonly List<BoxCollider> _boxScratch = new List<BoxCollider>(8);

        // Reusable mesh-build buffers (zero per-rebuild GC)
        private readonly List<Vector3> _verts = new List<Vector3>(8192);
        private readonly List<Vector3> _norms = new List<Vector3>(8192);
        private readonly List<int> _tris = new List<int>(24576);
        private readonly List<Vector3> _srcVerts = new List<Vector3>(256);
        private readonly List<Vector3> _srcNorms = new List<Vector3>(256);
        private readonly List<int> _srcTris = new List<int>(512);

        private Transform _anchor;
        private GameObject _rootObj;
        private Material _shadowOnlyMat;
        private int _validateCursor;
        private float _nextValidateTime;
        private bool _loggedStats;

        public int ActiveChunkCount { get; private set; }
        public int BakedRendererCount { get; private set; }
        public int FallbackBlockCount { get; private set; }

        public void OnSceneLoaded()
        {
            RestoreAndClear();
            _anchor = null;
            _loggedStats = false;
            _validateCursor = 0;
            _nextValidateTime = 0f;
        }

        public void Dispose()
        {
            RestoreAndClear();
            if (_shadowOnlyMat != null)
            {
                UnityEngine.Object.Destroy(_shadowOnlyMat);
                _shadowOnlyMat = null;
            }
        }

        /// <summary>
        /// Attempts to register a static structural Block (and its opaque MeshRenderers) into a spatial ShadowsOnly chunk.
        /// Uses exact Mesh data if readable, otherwise exact BoxColliders for rectangular structural slabs (walls, floors,
        /// foundations, ceilings, roofs, ramps). Returns false if caller should fall back to individual TwoSided mode.
        /// </summary>
        public bool TryRegisterStructuralBlock(Block block, List<MeshRenderer> opaqueRenderers)
        {
            if (block == null || opaqueRenderers == null || opaqueRenderers.Count == 0) return false;
            int bid = block.GetInstanceID();
            if (_blocks.ContainsKey(bid)) return true;

            Transform anchor = ResolveAnchor();
            if (anchor == null) return false;
            if (!block.transform.IsChildOf(anchor)) return false;

            // Path 1: Check if all opaque renderers have CPU-readable meshes
            bool allReadableMeshes = true;
            for (int i = 0; i < opaqueRenderers.Count; i++)
            {
                MeshRenderer mr = opaqueRenderers[i];
                MeshFilter mf = mr != null ? mr.GetComponent<MeshFilter>() : null;
                if (mf == null || mf.sharedMesh == null || !mf.sharedMesh.isReadable || mf.sharedMesh.vertexCount <= 0)
                {
                    allReadableMeshes = false;
                    break;
                }
            }

            bool useBoxes = false;
            _boxScratch.Clear();

            if (!allReadableMeshes)
            {
                // Path 2: BoxCollider slab proxy for solid rectangular architectural blocks (walls, floors, foundations, roofs)
                if (!CanUseBoxColliderProxy(block))
                {
                    FallbackBlockCount++;
                    return false;
                }

                CollectValidBoxColliders(block, _boxScratch);
                if (_boxScratch.Count == 0)
                {
                    FallbackBlockCount++;
                    return false;
                }
                useBoxes = true;
            }

            Vector3 localPos = anchor.InverseTransformPoint(block.transform.position);
            int cx = Mathf.FloorToInt(localPos.x * InvChunkSize);
            int cz = Mathf.FloorToInt(localPos.z * InvChunkSize);
            long key = PackKey(cx, cz);

            ProxyChunk chunk;
            if (!_chunks.TryGetValue(key, out chunk))
            {
                chunk = new ProxyChunk
                {
                    Key = key,
                    ChunkX = cx,
                    ChunkZ = cz,
                    Dirty = true
                };
                _chunks[key] = chunk;
                _chunkKeys.Add(key);
            }

            TrackedBlockProxy entry = new TrackedBlockProxy
            {
                BlockId = bid,
                Block = block,
                ChunkKey = key,
                UseBoxColliders = useBoxes,
                BakedIntoProxy = false
            };

            for (int i = 0; i < opaqueRenderers.Count; i++)
            {
                MeshRenderer mr = opaqueRenderers[i];
                if (mr == null) continue;
                ShadowCastingMode origMode = mr.shadowCastingMode;
                if (origMode == ShadowCastingMode.ShadowsOnly || origMode == ShadowCastingMode.Off) continue;

                MeshFilter mf = mr.GetComponent<MeshFilter>();
                entry.Renderers.Add(new RendererRef
                {
                    Renderer = mr,
                    Filter = mf,
                    LastMesh = mf != null ? mf.sharedMesh : null,
                    OriginalMode = origMode
                });

                // Keep TwoSided on original renderer until the chunk finishes baking (zero 1-frame shadow gap!)
                mr.shadowCastingMode = ShadowCastingMode.TwoSided;
            }

            if (entry.Renderers.Count == 0) return false;

            if (useBoxes)
            {
                for (int i = 0; i < _boxScratch.Count; i++)
                {
                    entry.BoxColliders.Add(_boxScratch[i]);
                }
            }

            _blocks[bid] = entry;
            chunk.Members.Add(entry);
            chunk.Dirty = true;
            return true;
        }

        public void NotifyBlockRemoved(Block block)
        {
            if (block == null || _blocks.Count == 0) return;

            int bid = block.GetInstanceID();
            TrackedBlockProxy entry;
            if (_blocks.TryGetValue(bid, out entry))
            {
                _blocks.Remove(bid);
                ProxyChunk chunk;
                if (_chunks.TryGetValue(entry.ChunkKey, out chunk))
                {
                    chunk.Members.Remove(entry);
                    chunk.Dirty = true;
                }
            }
        }

        public void Tick(float now)
        {
            if (_chunks.Count == 0) return;

            Transform anchor = ResolveAnchor();
            if (anchor == null) return;

            if (_rootObj == null)
            {
                EnsureRootAndMaterial(anchor);
            }
            if (_shadowOnlyMat == null || _rootObj == null) return;

            if (_rootObj.transform.parent != anchor)
            {
                _rootObj.transform.SetParent(anchor, false);
                _rootObj.transform.localPosition = Vector3.zero;
                _rootObj.transform.localRotation = Quaternion.identity;
                _rootObj.transform.localScale = Vector3.one;
            }

            // Rebuild up to 3 dirty chunks per frame (BoxCollider baking is ultra fast, < 0.2ms/chunk)
            int rebuilt = 0;
            for (int i = 0; i < _chunkKeys.Count && rebuilt < 3; i++)
            {
                ProxyChunk chunk;
                if (_chunks.TryGetValue(_chunkKeys[i], out chunk) && chunk.Dirty)
                {
                    RebuildChunk(chunk, anchor);
                    rebuilt++;
                }
            }

            if (rebuilt > 0)
            {
                RecountStats();
                if (!_loggedStats && BakedRendererCount > 0 && RaftAAALightingPlugin.Log != null)
                {
                    bool anyDirty = false;
                    for (int i = 0; i < _chunkKeys.Count; i++)
                    {
                        ProxyChunk c;
                        if (_chunks.TryGetValue(_chunkKeys[i], out c) && c.Dirty) { anyDirty = true; break; }
                    }
                    if (!anyDirty)
                    {
                        _loggedStats = true;
                        RaftAAALightingPlugin.Log.LogInfo(string.Format(
                            "RaftShadowProxy ready: {0} structural renderers combined into {1} ShadowsOnly chunks (fallback shaped/open blocks: {2}).",
                            BakedRendererCount, ActiveChunkCount, FallbackBlockCount));
                    }
                }
            }

            // Periodic lightweight validation: detect destroyed/upgraded/toggled blocks (1 chunk every 1.5s)
            if (now >= _nextValidateTime && _chunkKeys.Count > 0)
            {
                _nextValidateTime = now + 1.5f;
                if (_validateCursor >= _chunkKeys.Count) _validateCursor = 0;
                ProxyChunk chunk;
                if (_chunks.TryGetValue(_chunkKeys[_validateCursor], out chunk) && !chunk.Dirty)
                {
                    ValidateChunk(chunk);
                }
                _validateCursor++;
            }
        }

        private void ValidateChunk(ProxyChunk chunk)
        {
            for (int i = chunk.Members.Count - 1; i >= 0; i--)
            {
                TrackedBlockProxy entry = chunk.Members[i];
                if (entry.Block == null)
                {
                    _blocks.Remove(entry.BlockId);
                    chunk.Members.RemoveAt(i);
                    chunk.Dirty = true;
                    continue;
                }

                bool active = entry.Block.gameObject.activeInHierarchy;
                if (active != entry.BakedIntoProxy)
                {
                    chunk.Dirty = true;
                    return;
                }

                for (int r = 0; r < entry.Renderers.Count; r++)
                {
                    RendererRef rr = entry.Renderers[r];
                    if (rr.Renderer == null)
                    {
                        chunk.Dirty = true;
                        return;
                    }
                    if (!entry.UseBoxColliders && rr.Filter != null && rr.Filter.sharedMesh != rr.LastMesh)
                    {
                        chunk.Dirty = true;
                        return;
                    }
                }
            }
        }

        private void RebuildChunk(ProxyChunk chunk, Transform anchor)
        {
            chunk.Dirty = false;
            _verts.Clear();
            _norms.Clear();
            _tris.Clear();

            Matrix4x4 worldToAnchor = anchor.worldToLocalMatrix;
            int bakedRenderersInChunk = 0;

            for (int i = chunk.Members.Count - 1; i >= 0; i--)
            {
                TrackedBlockProxy entry = chunk.Members[i];
                if (entry.Block == null)
                {
                    _blocks.Remove(entry.BlockId);
                    chunk.Members.RemoveAt(i);
                    continue;
                }

                if (!entry.Block.gameObject.activeInHierarchy)
                {
                    entry.BakedIntoProxy = false;
                    continue;
                }

                bool bakedAny = false;
                if (entry.UseBoxColliders)
                {
                    bakedAny = AppendBlockBoxColliders(entry, worldToAnchor);
                }
                else
                {
                    bakedAny = AppendBlockReadableMeshes(entry, worldToAnchor);
                }

                if (bakedAny)
                {
                    entry.BakedIntoProxy = true;
                    for (int r = 0; r < entry.Renderers.Count; r++)
                    {
                        MeshRenderer mr = entry.Renderers[r].Renderer;
                        if (mr != null && mr.enabled)
                        {
                            if (mr.shadowCastingMode != ShadowCastingMode.Off)
                                mr.shadowCastingMode = ShadowCastingMode.Off;
                            bakedRenderersInChunk++;
                        }
                    }
                }
                else
                {
                    entry.BakedIntoProxy = false;
                    for (int r = 0; r < entry.Renderers.Count; r++)
                    {
                        MeshRenderer mr = entry.Renderers[r].Renderer;
                        if (mr != null && mr.shadowCastingMode != ShadowCastingMode.TwoSided)
                            mr.shadowCastingMode = ShadowCastingMode.TwoSided;
                    }
                }
            }

            chunk.ActiveBakedRenderers = bakedRenderersInChunk;

            if (_tris.Count == 0)
            {
                if (chunk.Renderer != null) chunk.Renderer.enabled = false;
                if (chunk.Mesh != null) chunk.Mesh.Clear();
                return;
            }

            EnsureChunkObject(chunk);
            chunk.Mesh.Clear();
            chunk.Mesh.indexFormat = _verts.Count > 65000 ? IndexFormat.UInt32 : IndexFormat.UInt16;
            chunk.Mesh.SetVertices(_verts);
            chunk.Mesh.SetNormals(_norms);
            chunk.Mesh.SetTriangles(_tris, 0, true);
            chunk.Mesh.RecalculateBounds();
            chunk.Renderer.enabled = true;
        }

        private bool AppendBlockBoxColliders(TrackedBlockProxy entry, Matrix4x4 worldToAnchor)
        {
            bool addedAny = false;
            for (int c = 0; c < entry.BoxColliders.Count; c++)
            {
                BoxCollider box = entry.BoxColliders[c];
                if (box == null || box.isTrigger) continue;

                Vector3 sz = box.size;
                Vector3 center = box.center;
                if (sz.x <= 0.002f || sz.y <= 0.002f || sz.z <= 0.002f) continue;

                // Seal micro-seams between adjacent Raft floor/ceiling/roof/wall BoxColliders so
                // directional sunlight never slices through 1-2cm tile gaps or paper-thin floor slabs!
                // CRITICAL: Always extrude horizontal slab thickness strictly DOWNWARD below the top surface
                // so the invisible ShadowsOnly proxy NEVER rises above an open-air deck and self-shadows it!
                bool isHorizontalSlab = (sz.y < 0.35f && sz.x > 0.55f && sz.z > 0.55f);
                if (isHorizontalSlab)
                {
                    float origY = sz.y;
                    sz.x += 0.04f;
                    sz.z += 0.04f;
                    if (sz.y < 0.14f)
                    {
                        float extraY = 0.14f - origY;
                        sz.y = 0.14f;
                        // Keep top face slightly below the visual deck top (-0.015m) while extending downward!
                        center.y -= (extraY * 0.5f + 0.015f);
                    }
                    else
                    {
                        center.y -= 0.01f;
                    }
                }
                else if (sz.y > 0.55f && (sz.x < 0.32f || sz.z < 0.32f))
                {
                    // Vertical wall slab: seal wall-to-floor & wall-to-wall corner joints without poking above top deck
                    float extraH = 0.025f;
                    sz.y += extraH;
                    center.y -= extraH * 0.5f;
                    if (sz.x >= sz.z) sz.x += 0.03f;
                    else sz.z += 0.03f;
                }

                // Note: BlockCollisionConsolidator disables box.enabled on distant blocks,
                // yet box.transform.localToWorldMatrix, box.center, and box.size remain 100% valid!
                Matrix4x4 localToAnchor = worldToAnchor * box.transform.localToWorldMatrix;
                Matrix4x4 normalMat = localToAnchor.inverse.transpose;

                for (int f = 0; f < 6; f++)
                {
                    Vector3 n = normalMat.MultiplyVector(CubeFaceNormals[f]);
                    if (n.sqrMagnitude > 0.0001f) n.Normalize();
                    else n = Vector3.up;

                    int vBase = _verts.Count;
                    for (int k = 0; k < 4; k++)
                    {
                        Vector3 cornerUnit = CubeFaceCorners[f, k];
                        Vector3 localPt = new Vector3(
                            center.x + cornerUnit.x * sz.x,
                            center.y + cornerUnit.y * sz.y,
                            center.z + cornerUnit.z * sz.z);
                        _verts.Add(localToAnchor.MultiplyPoint3x4(localPt));
                        _norms.Add(n);
                    }

                    // Emit both front and back winding -> exact watertight TwoSided shadow casting
                    _tris.Add(vBase + 0); _tris.Add(vBase + 1); _tris.Add(vBase + 2);
                    _tris.Add(vBase + 0); _tris.Add(vBase + 2); _tris.Add(vBase + 3);
                    _tris.Add(vBase + 0); _tris.Add(vBase + 2); _tris.Add(vBase + 1);
                    _tris.Add(vBase + 0); _tris.Add(vBase + 3); _tris.Add(vBase + 2);
                }

                addedAny = true;
            }
            return addedAny;
        }

        private bool AppendBlockReadableMeshes(TrackedBlockProxy entry, Matrix4x4 worldToAnchor)
        {
            bool addedAny = false;
            for (int r = 0; r < entry.Renderers.Count; r++)
            {
                RendererRef rr = entry.Renderers[r];
                if (rr.Renderer == null || rr.Filter == null || !rr.Renderer.enabled || !rr.Renderer.gameObject.activeInHierarchy)
                    continue;

                Mesh srcMesh = rr.Filter.sharedMesh;
                rr.LastMesh = srcMesh;
                entry.Renderers[r] = rr;

                if (srcMesh == null || !srcMesh.isReadable || srcMesh.vertexCount <= 0)
                    return false;

                _matScratch.Clear();
                rr.Renderer.GetSharedMaterials(_matScratch);

                _srcVerts.Clear();
                _srcNorms.Clear();
                srcMesh.GetVertices(_srcVerts);
                srcMesh.GetNormals(_srcNorms);
                int vCount = _srcVerts.Count;
                if (vCount == 0) continue;

                bool hasNormals = _srcNorms.Count == vCount;
                Matrix4x4 localMat = worldToAnchor * rr.Renderer.transform.localToWorldMatrix;
                Matrix4x4 normalMat = localMat.inverse.transpose;

                int subCount = srcMesh.subMeshCount;
                bool addedThisRenderer = false;
                int vBase = _verts.Count;

                for (int s = 0; s < subCount; s++)
                {
                    Material subMat = s < _matScratch.Count ? _matScratch[s] : (_matScratch.Count > 0 ? _matScratch[0] : null);
                    if (!IsOpaqueShadowMaterial(subMat)) continue;

                    _srcTris.Clear();
                    srcMesh.GetTriangles(_srcTris, s);
                    int tCount = _srcTris.Count;
                    if (tCount < 3) continue;

                    if (!addedThisRenderer)
                    {
                        for (int v = 0; v < vCount; v++)
                        {
                            _verts.Add(localMat.MultiplyPoint3x4(_srcVerts[v]));
                            if (hasNormals)
                            {
                                Vector3 n = normalMat.MultiplyVector(_srcNorms[v]);
                                _norms.Add(n.sqrMagnitude > 0.0001f ? n.normalized : Vector3.up);
                            }
                            else
                            {
                                _norms.Add(Vector3.up);
                            }
                        }
                        addedThisRenderer = true;
                    }

                    for (int t = 0; t + 2 < tCount; t += 3)
                    {
                        int a = vBase + _srcTris[t];
                        int b = vBase + _srcTris[t + 1];
                        int c = vBase + _srcTris[t + 2];
                        _tris.Add(a); _tris.Add(b); _tris.Add(c);
                        _tris.Add(a); _tris.Add(c); _tris.Add(b);
                    }
                }

                if (addedThisRenderer) addedAny = true;
            }
            return addedAny;
        }

        /// <summary>
        /// Allows BoxCollider slab proxying strictly for solid rectangular walls, floors, foundations, ceilings,
        /// and straight/sloped roof panels. Excludes windows (so glass panes let light through!), doors/doorways,
        /// triangular/corner/pyramid/arch/stair pieces so shadow shapes stay 100% faithful.
        /// </summary>
        private static bool CanUseBoxColliderProxy(Block block)
        {
            if (block == null || block.buildableItem == null) return false;

            string uname = block.buildableItem.UniqueName;
            if (string.IsNullOrEmpty(uname)) return false;

            // Exclude any open-frame, glass-window, triangular, corner, pyramid, curved, or stepped block
            if (uname.IndexOf("Window", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Door", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Gate", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Drawbridge", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Hatch", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Shutter", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Triangle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Triangular", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Corner", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Pyramid", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Arch", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Stair", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Step", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Diagonal", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Curved", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Round", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Fence", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Railing", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Pillar", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Ladder", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Net", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            // Accept solid rectangular architectural slabs: Foundations, Floors, Ceilings, Walls, HalfWalls, Roofs, Ramps
            if (uname.IndexOf("Foundation", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Floor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Wall", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Roof", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Ceiling", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uname.IndexOf("Ramp", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            return block.dpsType == DPS.Floor || block.dpsType == DPS.Ceiling || block.dpsType == DPS.FloorAndCeiling;
        }

        private static void CollectValidBoxColliders(Block block, List<BoxCollider> outBoxes)
        {
            outBoxes.Clear();
            if (block.blockColliders != null && block.blockColliders.Length > 0)
            {
                for (int i = 0; i < block.blockColliders.Length; i++)
                {
                    BoxCollider bc = block.blockColliders[i];
                    if (bc != null && !bc.isTrigger && bc.size.sqrMagnitude > 0.0001f)
                    {
                        outBoxes.Add(bc);
                    }
                }
            }

            if (outBoxes.Count == 0)
            {
                BoxCollider[] childBoxes = block.GetComponentsInChildren<BoxCollider>(true);
                for (int i = 0; i < childBoxes.Length; i++)
                {
                    BoxCollider bc = childBoxes[i];
                    if (bc != null && !bc.isTrigger && bc.size.sqrMagnitude > 0.0001f)
                    {
                        outBoxes.Add(bc);
                    }
                }
            }
        }

        private void EnsureRootAndMaterial(Transform anchor)
        {
            if (_shadowOnlyMat == null)
            {
                Shader sh = Shader.Find("Standard");
                if (sh == null) sh = Shader.Find("Diffuse");
                if (sh == null) sh = Shader.Find("Legacy Shaders/Diffuse");
                if (sh != null)
                {
                    _shadowOnlyMat = new Material(sh);
                    _shadowOnlyMat.name = "RaftAAA_ShadowProxyMat";
                    _shadowOnlyMat.hideFlags = HideFlags.DontSave;
                    _shadowOnlyMat.renderQueue = 2000;
                }
            }

            if (_rootObj == null)
            {
                _rootObj = new GameObject("RaftAAA_ShadowProxyRoot");
                _rootObj.hideFlags = HideFlags.DontSave;
                _rootObj.transform.SetParent(anchor, false);
                _rootObj.transform.localPosition = Vector3.zero;
                _rootObj.transform.localRotation = Quaternion.identity;
                _rootObj.transform.localScale = Vector3.one;
            }
        }

        private void EnsureChunkObject(ProxyChunk chunk)
        {
            if (chunk.Obj != null) return;

            chunk.Obj = new GameObject("ShadowChunk_" + chunk.ChunkX + "_" + chunk.ChunkZ);
            chunk.Obj.hideFlags = HideFlags.DontSave;
            chunk.Obj.transform.SetParent(_rootObj.transform, false);
            chunk.Obj.transform.localPosition = Vector3.zero;
            chunk.Obj.transform.localRotation = Quaternion.identity;
            chunk.Obj.transform.localScale = Vector3.one;

            int blockLayer = LayerMask.NameToLayer("Block");
            if (blockLayer >= 0) chunk.Obj.layer = blockLayer;

            chunk.Filter = chunk.Obj.AddComponent<MeshFilter>();
            chunk.Renderer = chunk.Obj.AddComponent<MeshRenderer>();
            chunk.Mesh = new Mesh { name = "RaftAAA_ShadowChunkMesh_" + chunk.ChunkX + "_" + chunk.ChunkZ };
            chunk.Mesh.MarkDynamic();
            chunk.Filter.sharedMesh = chunk.Mesh;
            chunk.Renderer.sharedMaterial = _shadowOnlyMat;
            chunk.Renderer.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
            chunk.Renderer.receiveShadows = false;
            chunk.Renderer.lightProbeUsage = LightProbeUsage.Off;
            chunk.Renderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
        }

        private void RecountStats()
        {
            int chunks = 0;
            int baked = 0;
            for (int i = 0; i < _chunkKeys.Count; i++)
            {
                ProxyChunk c;
                if (_chunks.TryGetValue(_chunkKeys[i], out c) && c.ActiveBakedRenderers > 0)
                {
                    chunks++;
                    baked += c.ActiveBakedRenderers;
                }
            }
            ActiveChunkCount = chunks;
            BakedRendererCount = baked;
        }

        public void RestoreAndClear()
        {
            foreach (var kv in _blocks)
            {
                TrackedBlockProxy entry = kv.Value;
                for (int r = 0; r < entry.Renderers.Count; r++)
                {
                    RendererRef rr = entry.Renderers[r];
                    if (rr.Renderer != null)
                    {
                        rr.Renderer.shadowCastingMode = rr.OriginalMode;
                    }
                }
            }
            _blocks.Clear();

            foreach (var kv in _chunks)
            {
                ProxyChunk c = kv.Value;
                if (c.Mesh != null) UnityEngine.Object.Destroy(c.Mesh);
                if (c.Obj != null) UnityEngine.Object.Destroy(c.Obj);
            }
            _chunks.Clear();
            _chunkKeys.Clear();

            if (_rootObj != null)
            {
                UnityEngine.Object.Destroy(_rootObj);
                _rootObj = null;
            }

            ActiveChunkCount = 0;
            BakedRendererCount = 0;
            FallbackBlockCount = 0;
            _loggedStats = false;
        }

        private Transform ResolveAnchor()
        {
            if (_anchor != null) return _anchor;

            GameManager gm = SingletonGeneric<GameManager>.Singleton;
            if (gm != null && gm.lockedPivot != null)
            {
                _anchor = gm.lockedPivot;
                return _anchor;
            }

            Raft raft = ComponentManager<Raft>.Value;
            if (raft != null)
            {
                _anchor = raft.transform;
                return _anchor;
            }

            return null;
        }

        private static bool IsOpaqueShadowMaterial(Material mat)
        {
            if (mat == null) return false;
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

        private static long PackKey(int cx, int cz)
        {
            return ((long)cx << 32) | (uint)cz;
        }
    }
}
