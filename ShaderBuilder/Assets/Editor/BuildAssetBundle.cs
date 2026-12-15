using System;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

public static class BuildAssetBundle
{
    [MenuItem("RaftAAA/Build & Verify Cached Shadow Bundle")]
    public static void BuildFromMenu()
    {
        BuildInternal(false);
    }

    public static void BuildAndVerify()
    {
        BuildInternal(true);
    }

    private static void BuildInternal(bool exitWhenDone)
    {
        try
        {
            Debug.Log("[RaftAAA Builder] Starting DX11 6-face cubemap orientation self-test...");
            VerifyCubemapFaceOrientations();
            Debug.Log("[RaftAAA Builder] Starting DX11 DeferredShading HDR end-to-end lighting + shadow + wave test...");
            VerifyDeferredLightingEndToEnd();
            Debug.Log("[RaftAAA Builder] Starting DX11 VolumetricClouds DeferredShading HDR self-test...");
            VerifyVolumetricCloudsEndToEnd();
            Debug.Log("[RaftAAA Builder] Starting DX11 ModernPostProcess (XeGTAO Compute + Dual-Kawase Bloom + AgX) self-test...");
            VerifyModernPostProcessEndToEnd();
            Debug.Log("[RaftAAA Builder] Starting DX11 AtmosphereAndShadows (ContactShadows + 3D Froxel Volumetric Fog) self-test...");
            VerifyAtmosphereAndVolumetricsEndToEnd();

            string bundleName = "raftaaa_cachedshadows.bundle";
            string outDir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", ".."));
            string tempOutDir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "BuiltBundles"));
            if (!Directory.Exists(tempOutDir)) Directory.CreateDirectory(tempOutDir);

            AssetBundleBuild[] builds = new AssetBundleBuild[1];
            builds[0].assetBundleName = bundleName;
            builds[0].assetNames = new string[]
            {
                "Assets/Shaders/LocalDepthCubeCaster.shader",
                "Assets/Shaders/CachedPointLightDeferred.shader",
                "Assets/Shaders/VolumetricClouds.shader",
                "Assets/Shaders/XeGTAO.compute",
                "Assets/Shaders/ModernPostProcess.shader",
                "Assets/Shaders/FroxelVolumetricFog.compute",
                "Assets/Shaders/AtmosphereAndShadows.shader",
                "Assets/Shaders/ReflectiveDeckPuddles.shader"
            };

            AssetBundleManifest manifest = BuildPipeline.BuildAssetBundles(
                tempOutDir,
                builds,
                BuildAssetBundleOptions.ChunkBasedCompression | BuildAssetBundleOptions.ForceRebuildAssetBundle,
                BuildTarget.StandaloneWindows64);

            if (manifest == null)
            {
                Debug.LogError("[RaftAAA Builder] BuildAssetBundles returned null!");
                if (exitWhenDone) EditorApplication.Exit(1);
                return;
            }

            string builtFile = Path.Combine(tempOutDir, bundleName);
            string destFile = Path.Combine(outDir, bundleName);
            File.Copy(builtFile, destFile, true);
            Debug.Log("[RaftAAA Builder] SUCCESS! Built & copied bundle to: " + destFile + " (" + new FileInfo(destFile).Length + " bytes)");
            if (exitWhenDone) EditorApplication.Exit(0);
        }
        catch (Exception ex)
        {
            Debug.LogError("[RaftAAA Builder] FAILED: " + ex);
            if (exitWhenDone) EditorApplication.Exit(1);
        }
    }

    private static void VerifyCubemapFaceOrientations()
    {
        if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
        {
            Debug.Log("[RaftAAA Builder] Null graphics device (-nographics); skipping GPU face test.");
            return;
        }

        Shader caster = Shader.Find("RaftAAA/LocalDepthCubeCaster");
        Shader deferred = Shader.Find("RaftAAA/CachedPointLightDeferred");
        if (caster == null || deferred == null)
            throw new Exception("Could not find custom shaders for verification!");

        // Place 6 distinct test spheres slightly off-center on each axis so we verify BOTH horizontal AND vertical orientation!
        Vector3[] targets = new Vector3[]
        {
            new Vector3( 3.0f,  0.9f, -0.6f), // +X face (off-center +Y, -Z)
            new Vector3(-3.0f,  0.9f,  0.6f), // -X face (off-center +Y, +Z)
            new Vector3( 0.6f,  3.0f, -0.9f), // +Y face (off-center +X, -Z)
            new Vector3( 0.6f, -3.0f,  0.9f), // -Y face (off-center +X, +Z)
            new Vector3( 0.6f,  0.9f,  3.0f), // +Z face (off-center +X, +Y)
            new Vector3(-0.6f,  0.9f, -3.0f)  // -Z face (off-center -X, +Y)
        };

        GameObject[] spheres = new GameObject[targets.Length];
        for (int i = 0; i < targets.Length; i++)
        {
            spheres[i] = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            spheres[i].transform.position = targets[i];
            spheres[i].transform.localScale = Vector3.one * 0.6f;
        }

        GameObject camObj = new GameObject("TestBakeCam");
        Camera cam = camObj.AddComponent<Camera>();
        cam.enabled = false;
        cam.fieldOfView = 90f;
        cam.aspect = 1f;
        cam.nearClipPlane = 0.1f;
        cam.farClipPlane = 10f;
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = Color.white;
        cam.allowHDR = false;
        cam.allowMSAA = false;

        RenderTexture faceRT = new RenderTexture(128, 128, 16, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear);
        faceRT.Create();
        RenderTexture cubeRT = new RenderTexture(128, 128, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear);
        cubeRT.dimension = TextureDimension.Cube;
        cubeRT.Create();

        // Test BOTH candidate up-vector conventions to log definitively which matches DX11 Graphics.CopyTexture!
        Quaternion[][] conventions = new Quaternion[][]
        {
            // Convention A: standard DX11 top = +camUp (if CopyTexture copies top-to-top)
            new Quaternion[]
            {
                Quaternion.LookRotation(Vector3.right,   Vector3.up),
                Quaternion.LookRotation(Vector3.left,    Vector3.up),
                Quaternion.LookRotation(Vector3.up,      Vector3.back),
                Quaternion.LookRotation(Vector3.down,    Vector3.forward),
                Quaternion.LookRotation(Vector3.forward, Vector3.up),
                Quaternion.LookRotation(Vector3.back,    Vector3.up)
            },
            // Convention B: Y-flipped up (if Unity RenderTexture Y-flip makes CopyTexture row 0 = -camUp)
            new Quaternion[]
            {
                Quaternion.LookRotation(Vector3.right,   Vector3.down),
                Quaternion.LookRotation(Vector3.left,    Vector3.down),
                Quaternion.LookRotation(Vector3.up,      Vector3.forward),
                Quaternion.LookRotation(Vector3.down,    Vector3.back),
                Quaternion.LookRotation(Vector3.forward, Vector3.down),
                Quaternion.LookRotation(Vector3.back,    Vector3.down)
            }
        };

        Material testMat = new Material(deferred);
        RenderTexture sampleRT = new RenderTexture(4, 4, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
        sampleRT.Create();
        Texture2D readTex = new Texture2D(4, 4, TextureFormat.RGBAFloat, false, true);

        Shader.SetGlobalVector("_RaftBakeLightPos", new Vector4(0f, 0f, 0f, 1f / 10f));
        cam.targetTexture = faceRT;

        // Also place a sphere straight down +X (3,0,0) to verify faceRT renders & CopyTexture copies!
        GameObject centerSphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        centerSphere.transform.position = new Vector3(3.0f, 0f, 0f);
        centerSphere.transform.localScale = Vector3.one * 1.2f;

        cam.transform.position = Vector3.zero;
        cam.transform.rotation = Quaternion.LookRotation(Vector3.right, Vector3.up);
        cam.RenderWithShader(caster, "RenderType");
        Texture2D faceRead = new Texture2D(128, 128, TextureFormat.RFloat, false, true);
        RenderTexture prev0 = RenderTexture.active;
        RenderTexture.active = faceRT;
        faceRead.ReadPixels(new Rect(0, 0, 128, 128), 0, 0);
        RenderTexture.active = prev0;
        Debug.Log(string.Format("[RaftAAA FaceTest] faceRT(+X centerSphere) center={0:F3}, corner={1:F3}",
            faceRead.GetPixel(64, 64).r, faceRead.GetPixel(2, 2).r));
        UnityEngine.Object.DestroyImmediate(centerSphere);
        UnityEngine.Object.DestroyImmediate(faceRead);

        for (int c = 0; c < conventions.Length; c++)
        {
            for (int f = 0; f < 6; f++)
            {
                cam.transform.position = Vector3.zero;
                cam.transform.rotation = conventions[c][f];
                cam.RenderWithShader(caster, "RenderType");
                Graphics.CopyTexture(faceRT, 0, 0, cubeRT, f, 0);
            }

            testMat.SetTexture("_CachedShadowCube", cubeRT);
            int hits = 0;
            for (int i = 0; i < targets.Length; i++)
            {
                testMat.SetVector("_TestSampleDir", new Vector4(targets[i].x, targets[i].y, targets[i].z, 0f));
                Graphics.Blit(Texture2D.whiteTexture, sampleRT, testMat, 2);
                RenderTexture prev = RenderTexture.active;
                RenderTexture.active = sampleRT;
                readTex.ReadPixels(new Rect(0, 0, 4, 4), 0, 0);
                RenderTexture.active = prev;
                float val = readTex.GetPixel(2, 2).r;
                bool hit = val < 0.45f; // sphere is at ~3.1m / 10m = 0.31
                if (hit) hits++;
                Debug.Log(string.Format("[RaftAAA FaceTest] Conv={0} Target#{1} ({2}) -> sampled={3:F3} ({4})",
                    c == 0 ? "A(up=+Y)" : "B(up=-Y)", i, targets[i], val, hit ? "HIT" : "MISS"));
            }
            Debug.Log(string.Format("[RaftAAA FaceTest] Convention {0}: {1}/6 HIT", c == 0 ? "A(up=+Y)" : "B(up=-Y)", hits));
        }

        UnityEngine.Object.DestroyImmediate(readTex);
        sampleRT.Release();
        faceRT.Release();
        cubeRT.Release();
        UnityEngine.Object.DestroyImmediate(testMat);
        UnityEngine.Object.DestroyImmediate(camObj);
        for (int i = 0; i < spheres.Length; i++) UnityEngine.Object.DestroyImmediate(spheres[i]);
    }

    private static void VerifyDeferredLightingEndToEnd()
    {
        if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return;

        Shader caster = Shader.Find("RaftAAA/LocalDepthCubeCaster");
        Shader deferred = Shader.Find("RaftAAA/CachedPointLightDeferred");

        // Create a pivoted raft room with a floor and a dividing wall at X=0:
        // Light at (-2, 1.5, 0) range=8, floor at Y=0 from X=-5..+5.
        // Left side of wall (X=-2) MUST be brightly lit; right side of wall (X=+2) MUST be dark (shadowed)!
        GameObject anchor = new GameObject("TestRaftAnchor");
        GameObject floor = GameObject.CreatePrimitive(PrimitiveType.Cube);
        floor.transform.SetParent(anchor.transform, false);
        floor.transform.localPosition = new Vector3(0f, -0.1f, 0f);
        floor.transform.localScale = new Vector3(12f, 0.2f, 12f);

        GameObject wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
        wall.transform.SetParent(anchor.transform, false);
        wall.transform.localPosition = new Vector3(0f, 1.5f, 0f);
        wall.transform.localScale = new Vector3(0.2f, 3.0f, 12f);

        // Bake cached shadow cubemap at anchor rotation = identity, light local pos = (-2, 1.5, 0)
        Vector3 lightLocalPos = new Vector3(-2f, 1.5f, 0f);
        float lightRange = 10f;

        GameObject bakeCamObj = new GameObject("TestDeferredBakeCam");
        Camera bakeCam = bakeCamObj.AddComponent<Camera>();
        bakeCam.enabled = false;
        bakeCam.fieldOfView = 90f;
        bakeCam.aspect = 1f;
        bakeCam.nearClipPlane = 0.12f;
        bakeCam.farClipPlane = lightRange;
        bakeCam.clearFlags = CameraClearFlags.SolidColor;
        bakeCam.backgroundColor = Color.white;
        bakeCam.allowHDR = false;
        bakeCam.allowMSAA = false;

        RenderTexture faceRT = new RenderTexture(256, 256, 16, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear);
        faceRT.Create();
        RenderTexture cubeRT = new RenderTexture(256, 256, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear);
        cubeRT.dimension = TextureDimension.Cube;
        cubeRT.filterMode = FilterMode.Bilinear;
        cubeRT.Create();

        Quaternion[] faceRots = new Quaternion[]
        {
            Quaternion.LookRotation(Vector3.right,   Vector3.up),
            Quaternion.LookRotation(Vector3.left,    Vector3.up),
            Quaternion.LookRotation(Vector3.up,      Vector3.back),
            Quaternion.LookRotation(Vector3.down,    Vector3.forward),
            Quaternion.LookRotation(Vector3.forward, Vector3.up),
            Quaternion.LookRotation(Vector3.back,    Vector3.up)
        };

        bakeCam.targetTexture = faceRT;
        Vector3 bakedWorldPos = anchor.transform.TransformPoint(lightLocalPos);
        Shader.SetGlobalVector("_RaftBakeLightPos", new Vector4(bakedWorldPos.x, bakedWorldPos.y, bakedWorldPos.z, 1f / lightRange));
        for (int f = 0; f < 6; f++)
        {
            bakeCam.transform.position = bakedWorldPos;
            bakeCam.transform.rotation = anchor.transform.rotation * faceRots[f];
            bakeCam.RenderWithShader(caster, "RenderType");
            Graphics.CopyTexture(faceRT, 0, 0, cubeRT, f, 0);
        }

        // Now tilt the raft by (14 deg pitch, -11 deg roll) to test wave-invariance WITHOUT re-baking!
        anchor.transform.rotation = Quaternion.Euler(14f, 8f, -11f);
        anchor.transform.position = new Vector3(0.5f, 0.3f, -0.4f);

        // Set up DeferredShading HDR main camera looking down at the tilted floor across the wall
        GameObject mainCamObj = new GameObject("TestDeferredMainCam");
        Camera mainCam = mainCamObj.AddComponent<Camera>();
        mainCam.enabled = false;
        mainCam.renderingPath = RenderingPath.DeferredShading;
        mainCam.allowHDR = true;
        mainCam.allowMSAA = false;
        mainCam.clearFlags = CameraClearFlags.SolidColor;
        mainCam.backgroundColor = Color.black;
        mainCam.nearClipPlane = 0.1f;
        mainCam.farClipPlane = 100f;
        mainCam.fieldOfView = 60f;
        mainCam.aspect = 1f;

        RenderSettings.ambientMode = AmbientMode.Flat;
        RenderSettings.ambientLight = Color.black;

        RenderTexture outRT = new RenderTexture(128, 128, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
        outRT.Create();
        mainCam.targetTexture = outRT;

        // Build outward-facing unit sphere (radius 0.5)
        Mesh sphereMesh = BuildOutwardUnitSphere(16, 10);
        Material defMat = new Material(deferred);
        MaterialPropertyBlock mpb = new MaterialPropertyBlock();
        CommandBuffer cmd = new CommandBuffer();
        cmd.name = "TestCachedPointLight";
        mainCam.AddCommandBuffer(CameraEvent.AfterLighting, cmd);

        // Test BOTH camera OUTSIDE sphere (elevated at local (0, 12, -5)) AND INSIDE sphere (at local (-1, 3.5, -2.5))
        Vector3[] camLocalPositions = new Vector3[]
        {
            new Vector3(0f, 11.5f, -5.0f), // Outside sphere (dist > 10m)
            new Vector3(0f, 5.5f, -3.5f)   // Inside sphere (dist < 10m)
        };
        string[] camLabels = new string[] { "OUTSIDE_SPHERE", "INSIDE_SPHERE" };

        Texture2D readTex = new Texture2D(128, 128, TextureFormat.RGBAFloat, false, true);

        for (int c = 0; c < camLocalPositions.Length; c++)
        {
            Vector3 camW = anchor.transform.TransformPoint(camLocalPositions[c]);
            Vector3 lookTarget = anchor.transform.TransformPoint(new Vector3(0f, 0f, 0f));
            mainCam.transform.position = camW;
            mainCam.transform.LookAt(lookTarget, anchor.transform.up);

            Vector3 lightW = anchor.transform.TransformPoint(lightLocalPos);
            cmd.Clear();
            mpb.Clear();
            mpb.SetTexture("_CachedShadowCube", cubeRT);
            mpb.SetVector("_CachedLightPos", new Vector4(lightW.x, lightW.y, lightW.z, lightRange));
            mpb.SetVector("_CachedLightColor", new Vector4(3.0f, 2.5f, 2.0f, 1f / lightRange));
            mpb.SetVector("_CachedShadowParams", new Vector4(0.015f / lightRange, 0.08f, 0.0085f, 1.0f));
            mpb.SetMatrix("_AnchorWorldToLocal", anchor.transform.worldToLocalMatrix);
            cmd.DrawMesh(sphereMesh, Matrix4x4.TRS(lightW, Quaternion.identity, Vector3.one * (lightRange * 2.2f)), defMat, 0, 0, mpb);

            mainCam.Render();

            RenderTexture prev = RenderTexture.active;
            RenderTexture.active = outRT;
            readTex.ReadPixels(new Rect(0, 0, 128, 128), 0, 0);
            RenderTexture.active = prev;

            // Project lit floor point (-2, 0, 0) and shadowed floor point (+2, 0, 0) to screen pixels!
            Vector3 litPtW = anchor.transform.TransformPoint(new Vector3(-2.0f, 0.0f, 0.0f));
            Vector3 shdPtW = anchor.transform.TransformPoint(new Vector3( 2.0f, 0.0f, 0.0f));
            Vector3 litVP = mainCam.WorldToViewportPoint(litPtW);
            Vector3 shdVP = mainCam.WorldToViewportPoint(shdPtW);
            Color litCol = readTex.GetPixel(Mathf.Clamp((int)(litVP.x * 128), 0, 127), Mathf.Clamp((int)(litVP.y * 128), 0, 127));
            Color shdCol = readTex.GetPixel(Mathf.Clamp((int)(shdVP.x * 128), 0, 127), Mathf.Clamp((int)(shdVP.y * 128), 0, 127));

            Debug.Log(string.Format("[RaftAAA DeferredTest] {0} (tilted 14deg/11deg): LIT_SIDE=({1:F3},{2:F3},{3:F3}) SHADOW_SIDE=({4:F3},{5:F3},{6:F3}) -> {7}",
                camLabels[c], litCol.r, litCol.g, litCol.b, shdCol.r, shdCol.g, shdCol.b,
                (litCol.r > 0.05f && shdCol.r < 0.01f) ? "PASS!" : "FAIL!"));
        }

        mainCam.RemoveCommandBuffer(CameraEvent.AfterLighting, cmd);
        cmd.Dispose();
        UnityEngine.Object.DestroyImmediate(readTex);
        outRT.Release();
        faceRT.Release();
        cubeRT.Release();
        UnityEngine.Object.DestroyImmediate(sphereMesh);
        UnityEngine.Object.DestroyImmediate(defMat);
        UnityEngine.Object.DestroyImmediate(mainCamObj);
        UnityEngine.Object.DestroyImmediate(bakeCamObj);
        UnityEngine.Object.DestroyImmediate(anchor);
    }

    private static void VerifyVolumetricCloudsEndToEnd()
    {
        if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return;

        Shader cloudShader = Shader.Find("RaftAAA/VolumetricClouds");
        if (cloudShader == null || !cloudShader.isSupported)
            throw new Exception("RaftAAA/VolumetricClouds shader missing or unsupported!");

        // Create a simple uniform 3D noise texture (all 1.0) so clouds are guaranteed dense across the sky
        Texture3D tex3d = new Texture3D(4, 4, 4, TextureFormat.RGBA32, false);
        Color32[] cols = new Color32[64];
        for (int i = 0; i < cols.Length; i++) cols[i] = new Color32(255, 255, 255, 255);
        tex3d.SetPixels32(cols);
        tex3d.Apply(false, false);

        Material mat = new Material(cloudShader);
        mat.SetTexture("_CloudShapeTex", tex3d);

        // Place an opaque black cube in the lower-center foreground to verify depth occlusion!
        GameObject occluder = GameObject.CreatePrimitive(PrimitiveType.Cube);
        occluder.transform.position = new Vector3(0f, 0f, 4f);
        occluder.transform.localScale = new Vector3(1.8f, 1.8f, 1.8f);

        GameObject camObj = new GameObject("TestCloudCam");
        Camera cam = camObj.AddComponent<Camera>();
        cam.enabled = false;
        cam.renderingPath = RenderingPath.DeferredShading;
        cam.allowHDR = true;
        cam.allowMSAA = false;
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = new Color(0.05f, 0.12f, 0.25f, 1f);
        cam.nearClipPlane = 0.1f;
        cam.farClipPlane = 1000f;
        cam.fieldOfView = 60f;
        cam.aspect = 1f;
        cam.transform.position = Vector3.zero;
        cam.transform.rotation = Quaternion.Euler(-25f, 0f, 0f); // look up into sky

        RenderSettings.ambientMode = AmbientMode.Flat;
        RenderSettings.ambientLight = Color.black;

        RenderTexture outRT = new RenderTexture(128, 128, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
        outRT.Create();
        cam.targetTexture = outRT;

        mat.SetVector("_CloudFrustumBL", cam.ViewportPointToRay(new Vector3(0f, 0f, 0f)).direction);
        mat.SetVector("_CloudFrustumBR", cam.ViewportPointToRay(new Vector3(1f, 0f, 0f)).direction);
        mat.SetVector("_CloudFrustumTL", cam.ViewportPointToRay(new Vector3(0f, 1f, 0f)).direction);
        mat.SetVector("_CloudFrustumTR", cam.ViewportPointToRay(new Vector3(1f, 1f, 0f)).direction);
        mat.SetVector("_CloudCamPos", new Vector4(0f, 0f, 0f, 1000f));
        mat.SetVector("_CloudCamForward", cam.transform.forward);
        mat.SetVector("_CloudLayerParams", new Vector4(960f, 2600f, 1200000f, 120000f));
        mat.SetVector("_CloudWeatherParams", new Vector4(0.85f, 1.0f, 0.2f, 0.0f));
        mat.SetVector("_CloudQualityParams", new Vector4(24f, 4f, 0.0f, 45000f));
        mat.SetVector("_CloudWindTime", new Vector4(0f, 0f, 1f, 0f));
        mat.SetVector("_CloudTypeParams", new Vector4(0.5f, 0.3f, 0.2f, 0.4f));
        mat.SetVector("_CloudLightDir", new Vector4(0.3f, 0.8f, 0.5f, 0.8f));
        mat.SetVector("_CloudLightColor", new Vector4(2.0f, 1.9f, 1.7f, 1.0f));
        mat.SetVector("_CloudAmbientTop", new Vector4(0.4f, 0.55f, 0.8f, 0f));
        mat.SetVector("_CloudAmbientBottom", new Vector4(0.25f, 0.35f, 0.5f, 0f));
        mat.SetVector("_CloudHorizonColor", new Vector4(0.5f, 0.65f, 0.85f, 0f));
        mat.SetVector("_CloudShadowParams", new Vector4(0.85f, 2400f, 1.0f, 0f));

        int tempId = Shader.PropertyToID("_TestCloudHalfRT");
        CommandBuffer cmd = new CommandBuffer();
        cmd.name = "TestVolumetricClouds";
        cmd.GetTemporaryRT(tempId, 64, 64, 0, FilterMode.Bilinear, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
        cmd.Blit(BuiltinRenderTextureType.None, tempId, mat, 0);
        cmd.Blit(tempId, BuiltinRenderTextureType.CameraTarget, mat, 1);
        cmd.ReleaseTemporaryRT(tempId);
        cam.AddCommandBuffer(CameraEvent.BeforeForwardAlpha, cmd);

        cam.Render();

        Texture2D readTex = new Texture2D(128, 128, TextureFormat.RGBAFloat, false, true);
        RenderTexture prev = RenderTexture.active;
        RenderTexture.active = outRT;
        readTex.ReadPixels(new Rect(0, 0, 128, 128), 0, 0);
        RenderTexture.active = prev;

        // Top-center pixel = open sky with clouds; cube projected pixel = occluded foreground!
        Color skyCloudCol = readTex.GetPixel(64, 110);
        Vector3 cubeVP = cam.WorldToViewportPoint(occluder.transform.position);
        Color cubeCol = readTex.GetPixel(Mathf.Clamp((int)(cubeVP.x * 128), 0, 127), Mathf.Clamp((int)(cubeVP.y * 128), 0, 127));

        bool pass = skyCloudCol.r > 0.25f && cubeCol.r < 0.08f;
        Debug.Log(string.Format("[RaftAAA CloudTest] SKY_CLOUD=({0:F3},{1:F3},{2:F3}) OCCLUDED_CUBE=({3:F3},{4:F3},{5:F3}) -> {6}",
            skyCloudCol.r, skyCloudCol.g, skyCloudCol.b, cubeCol.r, cubeCol.g, cubeCol.b, pass ? "PASS!" : "FAIL!"));

        cam.RemoveCommandBuffer(CameraEvent.BeforeForwardAlpha, cmd);

        // Verify Pass 2 (VolumetricCloudShadows) darkens ocean plane pixels at AfterForwardAlpha!
        cam.transform.position = new Vector3(0f, 10f, 0f);
        cam.transform.rotation = Quaternion.Euler(20f, 0f, 0f); // look down at ocean y=0
        cam.backgroundColor = new Color(0.20f, 0.60f, 0.80f, 1f);
        mat.SetVector("_CloudFrustumBL", cam.ViewportPointToRay(new Vector3(0f, 0f, 0f)).direction);
        mat.SetVector("_CloudFrustumBR", cam.ViewportPointToRay(new Vector3(1f, 0f, 0f)).direction);
        mat.SetVector("_CloudFrustumTL", cam.ViewportPointToRay(new Vector3(0f, 1f, 0f)).direction);
        mat.SetVector("_CloudFrustumTR", cam.ViewportPointToRay(new Vector3(1f, 1f, 0f)).direction);
        mat.SetVector("_CloudCamPos", new Vector4(0f, 10f, 0f, 1000f));
        mat.SetVector("_CloudCamForward", cam.transform.forward);

        CommandBuffer shdCmd = new CommandBuffer();
        shdCmd.name = "TestCloudShadows";
        shdCmd.Blit(BuiltinRenderTextureType.None, BuiltinRenderTextureType.CameraTarget, mat, 2);
        cam.AddCommandBuffer(CameraEvent.AfterForwardAlpha, shdCmd);
        cam.Render();

        RenderTexture.active = outRT;
        readTex.ReadPixels(new Rect(0, 0, 128, 128), 0, 0);
        RenderTexture.active = prev;
        Color oceanShadowCol = readTex.GetPixel(64, 32);
        bool shdPass = oceanShadowCol.g < 0.45f; // darkened from 0.60 by cloud shadow!
        Debug.Log(string.Format("[RaftAAA CloudShadowTest] OCEAN_SHADOW=({0:F3},{1:F3},{2:F3}) (orig=0.20,0.60,0.80) -> {3}",
            oceanShadowCol.r, oceanShadowCol.g, oceanShadowCol.b, shdPass ? "PASS!" : "FAIL!"));
        cam.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, shdCmd);
        shdCmd.Dispose();
        pass = pass && shdPass;
        cmd.Dispose();
        UnityEngine.Object.DestroyImmediate(readTex);
        outRT.Release();
        UnityEngine.Object.DestroyImmediate(mat);
        UnityEngine.Object.DestroyImmediate(tex3d);
        UnityEngine.Object.DestroyImmediate(camObj);
        UnityEngine.Object.DestroyImmediate(occluder);

        if (!pass) throw new Exception("VolumetricClouds DX11 self-test failed!");
    }

    private static void VerifyModernPostProcessEndToEnd()
    {
        if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
        {
            Debug.Log("[RaftAAA Builder] Null graphics device (-nographics); skipping ModernPostProcess GPU test.");
            return;
        }

        ComputeShader gtaoCS = AssetDatabase.LoadAssetAtPath<ComputeShader>("Assets/Shaders/XeGTAO.compute");
        Shader postShader = Shader.Find("RaftAAA/ModernPostProcess");
        if (gtaoCS == null) throw new Exception("XeGTAO.compute could not be loaded!");
        if (postShader == null || !postShader.isSupported) throw new Exception("ModernPostProcess shader missing or unsupported!");

        int kMain = gtaoCS.FindKernel("CS_XeGTAO_Main");
        int kDenoise = gtaoCS.FindKernel("CS_XeGTAO_Denoise");
        if (kMain < 0 || kDenoise < 0) throw new Exception("XeGTAO kernels missing!");

        // Create a simple 90-degree corner (floor + back wall) lit by a bright directional light
        GameObject floor = GameObject.CreatePrimitive(PrimitiveType.Cube);
        floor.transform.position = new Vector3(0f, -0.5f, 4f);
        floor.transform.localScale = new Vector3(10f, 1f, 10f);

        GameObject wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
        wall.transform.position = new Vector3(0f, 2f, 6f);
        wall.transform.localScale = new Vector3(10f, 5f, 1f);

        GameObject lightObj = new GameObject("VerifySun");
        Light sun = lightObj.AddComponent<Light>();
        sun.type = LightType.Directional;
        sun.intensity = 2.5f;
        sun.color = Color.white;
        lightObj.transform.rotation = Quaternion.Euler(45f, -30f, 0f);

        GameObject camObj = new GameObject("ModernPostVerifyCam");
        Camera cam = camObj.AddComponent<Camera>();
        cam.transform.position = new Vector3(0f, 1.5f, 1.0f);
        cam.transform.LookAt(new Vector3(0f, 0.5f, 6.0f));
        cam.renderingPath = RenderingPath.DeferredShading;
        cam.allowHDR = true;
        cam.allowMSAA = false;
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = new Color(0.25f, 0.45f, 0.85f, 1f);
        cam.nearClipPlane = 0.2f;
        cam.farClipPlane = 100f;

        const int W = 256;
        const int H = 256;
        const int HW = 128;
        const int HH = 128;

        RenderTexture outRT = new RenderTexture(W, H, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
        outRT.Create();
        cam.targetTexture = outRT;

        RenderTexture aoRaw = new RenderTexture(HW, HH, 0, RenderTextureFormat.RGHalf, RenderTextureReadWrite.Linear);
        aoRaw.enableRandomWrite = true;
        aoRaw.Create();

        RenderTexture aoDenoised = new RenderTexture(HW, HH, 0, RenderTextureFormat.RHalf, RenderTextureReadWrite.Linear);
        aoDenoised.enableRandomWrite = true;
        aoDenoised.Create();

        Material postMat = new Material(postShader);
        postMat.SetVector("_BloomPrefilterParams", new Vector4(1.0f, 0.4f, 12.0f, 0f));
        postMat.SetVector("_BloomComposeParams", new Vector4(0.18f, 0.9f, 1f, 0f));
        postMat.SetVector("_ColorGradeParams", new Vector4(1.0f, 1.06f, 1.15f, 0.04f));
        postMat.SetVector("_UberPostFlags", new Vector4(1f, 0.08f, 1f, 0.25f));
        postMat.SetVector("_LiftColor", new Vector4(0.96f, 0.99f, 1.04f, 0f));
        postMat.SetVector("_GammaColor", new Vector4(1f, 1f, 1f, 0f));
        postMat.SetVector("_GainColor", new Vector4(1.01f, 1f, 0.99f, 0f));
        postMat.SetVector("_ModernMiscParams", new Vector4(1f, 0.85f, 0f, 0f));

        float fovRad = cam.fieldOfView * Mathf.Deg2Rad;
        float tanY = Mathf.Tan(fovRad * 0.5f);
        float tanX = tanY * cam.aspect;
        float zx = SystemInfo.usesReversedZBuffer ? (-1f + cam.farClipPlane / cam.nearClipPlane) : (1f - cam.farClipPlane / cam.nearClipPlane);
        float zy = SystemInfo.usesReversedZBuffer ? 1f : (cam.farClipPlane / cam.nearClipPlane);
        float ndcYSign = SystemInfo.graphicsUVStartsAtTop ? -1f : 1f;

        gtaoCS.SetVector("_GTAOParams", new Vector4(0.8f, 1.0f, ndcYSign, 1f));
        gtaoCS.SetVector("_GTAORes", new Vector4(HW, HH, 1f / HW, 1f / HH));
        gtaoCS.SetVector("_GTAOProjInfo", new Vector4(tanX, tanY, cam.nearClipPlane, cam.farClipPlane));
        gtaoCS.SetVector("_GTAOZBufferParams", new Vector4(zx, zy, zx / cam.farClipPlane, zy / cam.farClipPlane));
        gtaoCS.SetMatrix("_GTAOWorldToView", cam.worldToCameraMatrix);

        CommandBuffer gtaoCmd = new CommandBuffer();
        gtaoCmd.SetComputeTextureParam(gtaoCS, kMain, "_DepthTex", BuiltinRenderTextureType.Depth);
        gtaoCmd.SetComputeTextureParam(gtaoCS, kMain, "_GBuffer2Tex", BuiltinRenderTextureType.GBuffer2);
        gtaoCmd.SetComputeTextureParam(gtaoCS, kMain, "_OutAORaw", aoRaw);
        gtaoCmd.DispatchCompute(gtaoCS, kMain, (HW + 7) / 8, (HH + 7) / 8, 1);
        gtaoCmd.SetComputeTextureParam(gtaoCS, kDenoise, "_InAORaw", aoRaw);
        gtaoCmd.SetComputeTextureParam(gtaoCS, kDenoise, "_OutAODenoised", aoDenoised);
        gtaoCmd.DispatchCompute(gtaoCS, kDenoise, (HW + 7) / 8, (HH + 7) / 8, 1);
        gtaoCmd.SetGlobalTexture("_GTAOTex", aoDenoised);
        gtaoCmd.Blit(BuiltinRenderTextureType.None, BuiltinRenderTextureType.CameraTarget, postMat, 0);

        int idSrc = Shader.PropertyToID("_VerifySrc");
        int idM0 = Shader.PropertyToID("_VerifyM0");
        int idM1 = Shader.PropertyToID("_VerifyM1");
        CommandBuffer postCmd = new CommandBuffer();
        postCmd.GetTemporaryRT(idSrc, W, H, 0, FilterMode.Bilinear, RenderTextureFormat.RGB111110Float, RenderTextureReadWrite.Linear);
        postCmd.GetTemporaryRT(idM0, HW, HH, 0, FilterMode.Bilinear, RenderTextureFormat.RGB111110Float, RenderTextureReadWrite.Linear);
        postCmd.GetTemporaryRT(idM1, HW / 2, HH / 2, 0, FilterMode.Bilinear, RenderTextureFormat.RGB111110Float, RenderTextureReadWrite.Linear);
        postCmd.Blit(BuiltinRenderTextureType.CameraTarget, idSrc);
        postCmd.Blit(idSrc, idM0, postMat, 1);
        postCmd.Blit(idM0, idM1, postMat, 2);
        postCmd.Blit(idM1, idM0, postMat, 3);
        postCmd.SetGlobalTexture("_BloomTex", idM0);
        postCmd.Blit(idSrc, BuiltinRenderTextureType.CameraTarget, postMat, 4);
        postCmd.ReleaseTemporaryRT(idM1);
        postCmd.ReleaseTemporaryRT(idM0);
        postCmd.ReleaseTemporaryRT(idSrc);

        cam.AddCommandBuffer(CameraEvent.BeforeImageEffectsOpaque, gtaoCmd);
        cam.AddCommandBuffer(CameraEvent.BeforeImageEffects, postCmd);
        cam.Render();

        // Read back final output and verify no NaN and valid non-black tonemapped values
        RenderTexture prev = RenderTexture.active;
        RenderTexture.active = outRT;
        Texture2D readTex = new Texture2D(W, H, TextureFormat.RGBAHalf, false, true);
        readTex.ReadPixels(new Rect(0, 0, W, H), 0, 0);
        readTex.Apply();
        Color centerPx = readTex.GetPixel(W / 2, H / 2);
        Color skyPx = readTex.GetPixel(W / 2, H - 8);

        RenderTexture.active = aoDenoised;
        Texture2D aoTex = new Texture2D(HW, HH, TextureFormat.RGBAHalf, false, true);
        aoTex.ReadPixels(new Rect(0, 0, HW, HH), 0, 0);
        aoTex.Apply();
        float minAO = 1f, maxAO = 0f;
        for (int y = 0; y < HH; y += 2)
        {
            for (int x = 0; x < HW; x += 2)
            {
                float v = aoTex.GetPixel(x, y).r;
                if (float.IsNaN(v) || float.IsInfinity(v))
                    throw new Exception("XeGTAO produced NaN/Inf!");
                if (v < minAO) minAO = v;
                if (v > maxAO) maxAO = v;
            }
        }
        RenderTexture.active = prev;

        bool pass = !float.IsNaN(centerPx.r) && !float.IsNaN(skyPx.r)
            && centerPx.r > 0.01f && centerPx.r < 1.5f
            && minAO < 0.92f && maxAO > 0.95f;

        Debug.Log(string.Format(
            "[RaftAAA Builder] ModernPostProcess DX11 test: center={0}, sky={1}, XeGTAO range=[{2:F3}..{3:F3}] -> {4}",
            centerPx, skyPx, minAO, maxAO, pass ? "PASS" : "FAIL"));

        cam.RemoveCommandBuffer(CameraEvent.BeforeImageEffectsOpaque, gtaoCmd);
        cam.RemoveCommandBuffer(CameraEvent.BeforeImageEffects, postCmd);
        gtaoCmd.Dispose();
        postCmd.Dispose();
        UnityEngine.Object.DestroyImmediate(readTex);
        UnityEngine.Object.DestroyImmediate(aoTex);
        UnityEngine.Object.DestroyImmediate(postMat);
        aoRaw.Release(); UnityEngine.Object.DestroyImmediate(aoRaw);
        aoDenoised.Release(); UnityEngine.Object.DestroyImmediate(aoDenoised);
        outRT.Release(); UnityEngine.Object.DestroyImmediate(outRT);
        UnityEngine.Object.DestroyImmediate(camObj);
        UnityEngine.Object.DestroyImmediate(lightObj);
        UnityEngine.Object.DestroyImmediate(wall);
        UnityEngine.Object.DestroyImmediate(floor);

        if (!pass) throw new Exception("ModernPostProcess DX11 self-test failed!");
    }

    private static void VerifyAtmosphereAndVolumetricsEndToEnd()
    {
        if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
        {
            Debug.Log("[RaftAAA Builder] Null graphics device (-nographics); skipping Atmosphere/Froxel GPU test.");
            return;
        }

        ComputeShader froxelCS = AssetDatabase.LoadAssetAtPath<ComputeShader>("Assets/Shaders/FroxelVolumetricFog.compute");
        Shader atmoShader = Shader.Find("RaftAAA/AtmosphereAndShadows");
        if (froxelCS == null) throw new Exception("FroxelVolumetricFog.compute could not be loaded!");
        if (atmoShader == null || !atmoShader.isSupported) throw new Exception("AtmosphereAndShadows shader missing or unsupported!");

        int kInject = froxelCS.FindKernel("CS_Froxel_Inject");
        int kAccum = froxelCS.FindKernel("CS_Froxel_Accumulate");
        if (kInject < 0 || kAccum < 0) throw new Exception("Froxel kernels missing!");

        GameObject floor = GameObject.CreatePrimitive(PrimitiveType.Cube);
        floor.transform.position = new Vector3(0f, -0.5f, 8f);
        floor.transform.localScale = new Vector3(12f, 1f, 12f);

        GameObject post = GameObject.CreatePrimitive(PrimitiveType.Cube);
        post.transform.position = new Vector3(0f, 0.5f, 5f);
        post.transform.localScale = new Vector3(0.3f, 1.5f, 0.3f);

        GameObject camObj = new GameObject("FroxelVerifyCam");
        Camera cam = camObj.AddComponent<Camera>();
        cam.transform.position = new Vector3(0f, 1.6f, 0f);
        cam.transform.LookAt(new Vector3(0f, 0.8f, 8f));
        cam.renderingPath = RenderingPath.DeferredShading;
        cam.allowHDR = true;
        cam.allowMSAA = false;
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = new Color(0.15f, 0.25f, 0.45f, 1f);
        cam.nearClipPlane = 0.2f;
        cam.farClipPlane = 200f;

        const int W = 256, H = 256;
        const int FW = 32, FH = 18, FD = 16;

        RenderTexture outRT = new RenderTexture(W, H, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
        outRT.Create();
        cam.targetTexture = outRT;

        RenderTexture volScatter = new RenderTexture(FW, FH, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
        volScatter.dimension = TextureDimension.Tex3D;
        volScatter.volumeDepth = FD;
        volScatter.enableRandomWrite = true;
        volScatter.Create();

        RenderTexture volAccum = new RenderTexture(FW, FH, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
        volAccum.dimension = TextureDimension.Tex3D;
        volAccum.volumeDepth = FD;
        volAccum.enableRandomWrite = true;
        volAccum.Create();

        Material mat = new Material(atmoShader);
        Vector3 sunWorld = new Vector3(0.3f, 0.5f, 0.8f).normalized;
        Vector3 sunView = cam.worldToCameraMatrix.MultiplyVector(sunWorld).normalized;
        float tanY = Mathf.Tan(cam.fieldOfView * Mathf.Deg2Rad * 0.5f);
        float tanX = tanY * cam.aspect;
        float ndcYSign = SystemInfo.graphicsUVStartsAtTop ? -1f : 1f;

        mat.SetVector("_ContactSunDirWorld", new Vector4(sunWorld.x, sunWorld.y, sunWorld.z, 0.7f));
        mat.SetVector("_ContactSunDirView", new Vector4(sunView.x, sunView.y, sunView.z, 0.6f));
        mat.SetVector("_ContactShadowParams", new Vector4(25f, 0.15f, 1f, 1f));
        mat.SetVector("_ContactProjInfo", new Vector4(tanX, tanY, cam.nearClipPlane, cam.farClipPlane));
        mat.SetMatrix("_ContactViewToProj", cam.projectionMatrix);
        mat.SetVector("_FroxelApplyDepthParams", new Vector4(0.4f, 120f, 2f, 1f));
        mat.SetVector("_FroxelApplyFlags", new Vector4(cam.transform.position.y, 0.35f, ndcYSign, 1f));

        Vector3 fwd = cam.transform.forward;
        Vector3 bl = cam.ViewportPointToRay(new Vector3(0, 0, 0)).direction; bl /= Mathf.Max(Vector3.Dot(bl, fwd), 0.1f);
        Vector3 br = cam.ViewportPointToRay(new Vector3(1, 0, 0)).direction; br /= Mathf.Max(Vector3.Dot(br, fwd), 0.1f);
        Vector3 tl = cam.ViewportPointToRay(new Vector3(0, 1, 0)).direction; tl /= Mathf.Max(Vector3.Dot(tl, fwd), 0.1f);
        Vector3 tr = cam.ViewportPointToRay(new Vector3(1, 1, 0)).direction; tr /= Mathf.Max(Vector3.Dot(tr, fwd), 0.1f);

        froxelCS.SetVector("_FroxelGridSize", new Vector4(FW, FH, FD, 1f));
        froxelCS.SetVector("_FroxelDepthParams", new Vector4(0.4f, 120f, 2f, 0f));
        froxelCS.SetVector("_FroxelFrustumBL", bl);
        froxelCS.SetVector("_FroxelFrustumBR", br);
        froxelCS.SetVector("_FroxelFrustumTL", tl);
        froxelCS.SetVector("_FroxelFrustumTR", tr);
        froxelCS.SetVector("_FroxelCamPos", new Vector4(0f, 1.6f, 0f, 1f));
        froxelCS.SetMatrix("_FroxelPrevViewProj", Matrix4x4.identity);
        froxelCS.SetVector("_FroxelFogParams", new Vector4(0.01f, 0.05f, 0f, 0.65f));
        froxelCS.SetVector("_FroxelSunDir", new Vector4(sunWorld.x, sunWorld.y, sunWorld.z, 1f));
        froxelCS.SetVector("_FroxelSunColor", new Vector4(1.2f, 1.0f, 0.8f, 1.0f));
        froxelCS.SetVector("_FroxelAmbientColor", new Vector4(0.2f, 0.3f, 0.45f, 0f));
        froxelCS.SetVector("_FroxelLightMeta", new Vector4(1f, 1.2f, ndcYSign, 0f));
        froxelCS.SetVectorArray("_FroxelPointLightPosRange", new Vector4[] { new Vector4(0f, 1.5f, 5f, 10f) });
        froxelCS.SetVectorArray("_FroxelPointLightColor", new Vector4[] { new Vector4(2.5f, 1.4f, 0.6f, 0.1f) });

        CommandBuffer contactCmd = new CommandBuffer();
        contactCmd.Blit(BuiltinRenderTextureType.None, BuiltinRenderTextureType.CameraTarget, mat, 0);

        CommandBuffer froxelCmd = new CommandBuffer();
        froxelCmd.SetComputeTextureParam(froxelCS, kInject, "_PrevScatteringVolume", volScatter);
        froxelCmd.SetComputeTextureParam(froxelCS, kInject, "_OutScatteringVolume", volScatter);
        froxelCmd.DispatchCompute(froxelCS, kInject, (FW + 3) / 4, (FH + 3) / 4, (FD + 3) / 4);
        froxelCmd.SetComputeTextureParam(froxelCS, kAccum, "_CurrScatteringVolume", volScatter);
        froxelCmd.SetComputeTextureParam(froxelCS, kAccum, "_OutAccumulatedVolume", volAccum);
        froxelCmd.DispatchCompute(froxelCS, kAccum, (FW + 7) / 8, (FH + 7) / 8, 1);
        froxelCmd.SetGlobalTexture("_FroxelVolumeTex", volAccum);
        froxelCmd.Blit(BuiltinRenderTextureType.None, BuiltinRenderTextureType.CameraTarget, mat, 1);

        cam.AddCommandBuffer(CameraEvent.BeforeImageEffectsOpaque, contactCmd);
        cam.AddCommandBuffer(CameraEvent.AfterForwardAlpha, froxelCmd);
        cam.Render();

        RenderTexture prev = RenderTexture.active;
        RenderTexture.active = outRT;
        Texture2D readTex = new Texture2D(W, H, TextureFormat.RGBAHalf, false, true);
        readTex.ReadPixels(new Rect(0, 0, W, H), 0, 0);
        readTex.Apply();
        Color centerPx = readTex.GetPixel(W / 2, H / 2);
        Color skyPx = readTex.GetPixel(W / 2, H - 8);
        RenderTexture.active = prev;

        bool pass = !float.IsNaN(centerPx.r) && !float.IsNaN(skyPx.r)
            && !float.IsInfinity(centerPx.r) && skyPx.b > 0.10f;

        Debug.Log(string.Format(
            "[RaftAAA Builder] AtmosphereAndShadows DX11 test: center={0}, sky={1} -> {2}",
            centerPx, skyPx, pass ? "PASS" : "FAIL"));

        cam.RemoveCommandBuffer(CameraEvent.BeforeImageEffectsOpaque, contactCmd);
        cam.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, froxelCmd);
        contactCmd.Dispose();
        froxelCmd.Dispose();
        UnityEngine.Object.DestroyImmediate(readTex);
        UnityEngine.Object.DestroyImmediate(mat);
        volScatter.Release(); UnityEngine.Object.DestroyImmediate(volScatter);
        volAccum.Release(); UnityEngine.Object.DestroyImmediate(volAccum);
        outRT.Release(); UnityEngine.Object.DestroyImmediate(outRT);
        UnityEngine.Object.DestroyImmediate(camObj);
        UnityEngine.Object.DestroyImmediate(post);
        UnityEngine.Object.DestroyImmediate(floor);

        if (!pass) throw new Exception("AtmosphereAndShadows DX11 self-test failed!");
    }

    private static Mesh BuildOutwardUnitSphere(int lonSegments, int latSegments)
    {
        Mesh mesh = new Mesh();
        Vector3[] verts = new Vector3[(lonSegments + 1) * (latSegments + 1)];
        int idx = 0;
        for (int lat = 0; lat <= latSegments; lat++)
        {
            float a1 = Mathf.PI * lat / latSegments;
            float sin1 = Mathf.Sin(a1);
            float cos1 = Mathf.Cos(a1);
            for (int lon = 0; lon <= lonSegments; lon++)
            {
                float a2 = 2f * Mathf.PI * lon / lonSegments;
                verts[idx++] = new Vector3(0.5f * sin1 * Mathf.Cos(a2), 0.5f * cos1, 0.5f * sin1 * Mathf.Sin(a2));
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
                // Outward-facing clockwise winding in Unity left-handed coords
                tris[t++] = cur; tris[t++] = cur + 1; tris[t++] = next;
                tris[t++] = cur + 1; tris[t++] = next + 1; tris[t++] = next;
            }
        }
        mesh.vertices = verts;
        mesh.triangles = tris;
        mesh.RecalculateBounds();
        return mesh;
    }
}
