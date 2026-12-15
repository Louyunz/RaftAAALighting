using System;
using System.IO;
using System.Reflection;
using UnityEngine;
using UnityEngine.Rendering;

namespace RaftAAALighting
{
    public sealed partial class CachedPointShadowManager
    {
        private static AssetBundle _sharedBundle;
        private static bool _sharedBundleLoadFailed;

        internal static AssetBundle GetOrLoadSharedBundle()
        {
            if (_sharedBundle != null) return _sharedBundle;
            if (_sharedBundleLoadFailed) return null;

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
                    string dllDir = Path.GetDirectoryName(asm.Location);
                    string diskPath = dllDir != null ? Path.Combine(dllDir, EmbeddedBundleName) : null;
                    if (!string.IsNullOrEmpty(diskPath) && File.Exists(diskPath))
                    {
                        bundleBytes = File.ReadAllBytes(diskPath);
                    }
                }

                if (bundleBytes == null || bundleBytes.Length == 0)
                {
                    _sharedBundleLoadFailed = true;
                    return null;
                }

                _sharedBundle = AssetBundle.LoadFromMemory(bundleBytes);
                if (_sharedBundle == null)
                {
                    _sharedBundleLoadFailed = true;
                }
                return _sharedBundle;
            }
            catch (Exception ex)
            {
                _sharedBundleLoadFailed = true;
                if (RaftAAALightingPlugin.Log != null)
                    RaftAAALightingPlugin.Log.LogError("Shared shader AssetBundle load failed: " + ex);
                return null;
            }
        }

        internal static void UnloadSharedBundle()
        {
            if (_sharedBundle != null)
            {
                _sharedBundle.Unload(true);
                _sharedBundle = null;
            }
            _sharedBundleLoadFailed = false;
        }

        public void EnsureInitialized()
        {
            if (_initialized || _loadFailed) return;

            try
            {
                _bundle = GetOrLoadSharedBundle();
                if (_bundle == null)
                {
                    _loadFailed = true;
                    if (RaftAAALightingPlugin.Log != null)
                        RaftAAALightingPlugin.Log.LogWarning("CachedPointShadowManager: Embedded shader bundle not found; falling back to native shadows.");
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
            _bundle = null;
            _initialized = false;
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
