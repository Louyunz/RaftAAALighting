Shader "RaftAAA/VolumetricClouds"
{
    Properties
    {
        _MainTex ("Source", 2D) = "white" {}
        _CloudShapeTex ("Cloud Shape 3D", 3D) = "white" {}
    }

    CGINCLUDE
    #include "UnityCG.cginc"

    sampler2D _MainTex;
    float4 _MainTex_TexelSize;
    sampler3D _CloudShapeTex;
    sampler2D _CloudHistoryTex;
    sampler2D _CloudQuarterTex;
    float4 _CloudQuarterTex_TexelSize;
    sampler2D _CloudShadowMapTex;
    // Rendered volumetric cloud RT (a = transmittance: 1 = open sky, 0 = dense cloud) for screen-space Tyndall rays
    sampler2D _CloudMaskTex;
    // xy = center XZ (world), z = invHalfExtent (1 / halfExtentMeters), w = use2DShadowMap (0/1)
    float4 _CloudShadowMapBounds;
    // xy = sun screen UV (0..1), z = dot(camForward, sunDir), w = hasCloudMask (0/1)
    float4 _CloudSunScreenPos;
    UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);

    // 4x4 checkerboard temporal reprojection parameters
    // _CloudReprojParams: x = subX (0..3), y = subY (0..3), z = historyValid (0/1), w = checkerboardEnabled (0/1)
    float4 _CloudReprojParams;
    // _CloudHalfResSize: xy = (halfW, halfH), zw = (1/halfW, 1/halfH)
    float4 _CloudHalfResSize;
    // Rotation-only previous frame View*Projection matrix (camera.projectionMatrix * rotOnlyPrevView)
    float4x4 _CloudPrevViewProj;

    // Camera frustum world-space unit-Z rays (BL, BR, TL, TR) + camera forward
    float4 _CloudFrustumBL;
    float4 _CloudFrustumBR;
    float4 _CloudFrustumTL;
    float4 _CloudFrustumTR;
    float4 _CloudCamPos;     // xyz = world cam pos, w = farClip
    float4 _CloudCamForward; // xyz = cam forward, w = unused

    // Layer & march parameters
    // x = altMin (m), y = altMax (m), z = horizonBend (unused/legacy), w = maxRayDist (m)
    float4 _CloudLayerParams;
    // x = coverage (0..1), y = densityMul, z = wispyFactor (0..1), w = stormDarkness (0..1)
    float4 _CloudWeatherParams;
    // x = raySteps, y = lightSteps, z = detailStrength, w = horizonFadeDist
    float4 _CloudQualityParams;
    // xy = windOffsetXZ (m), z = timeSec, w = jitterFrameIndex
    float4 _CloudWindTime;
    // x = baseCloudType (0=stratus, 0.5=cumulus, 1=cumulonimbus), y = cirrusAmount (0..1), z = altocumulusAmount (0..1), w = windDirRad
    float4 _CloudTypeParams;

    // Lighting parameters (linear HDR)
    float4 _CloudLightDir;      // xyz = direction TO sun/moon, w = sunElevation (-1..1)
    float4 _CloudLightColor;    // rgb = linear direct sun/moon color, w = silverLiningIntensity
    float4 _CloudAmbientTop;    // rgb = linear zenith sky ambient, w = nightFactor (0..1)
    float4 _CloudAmbientBottom; // rgb = linear ground/ocean bounce ambient, w = thunderFlash (0..1)
    float4 _CloudHorizonColor;  // rgb = linear horizon fog/sky color, w = fogFactor (0..1)
    float4 _CloudShadowParams;  // x = shadowStrength (0..1), y = maxShadowDist (m), z = oceanShadowBoost, w = unused
    // x = godRayIntensity (0..2), y = maxGodRayDist (m), z = sunScatterBoost, w = shadowScale
    float4 _CloudGodRayParams;

    struct v2f
    {
        float4 pos : SV_POSITION;
        float2 uv  : TEXCOORD0;
    };

    v2f vert(appdata_img v)
    {
        v2f o;
        o.pos = UnityObjectToClipPos(v.vertex);
        o.uv  = v.texcoord.xy;
        return o;
    }

    float3 GetWorldRayDir(float2 uv)
    {
        float3 bottom = lerp(_CloudFrustumBL.xyz, _CloudFrustumBR.xyz, uv.x);
        float3 top    = lerp(_CloudFrustumTL.xyz, _CloudFrustumTR.xyz, uv.x);
        return normalize(lerp(bottom, top, uv.y));
    }

    // Interleaved Gradient Noise (fast, artifact-free temporal dithering)
    float IGN(float2 pixelPos, float frameIdx)
    {
        float2 p = pixelPos + frameIdx * float2(5.588238, 5.588238);
        return frac(52.9829189 * frac(0.06711056 * p.x + 0.00583715 * p.y));
    }

    // High-quality 2D hash (no grid/diagonal correlation)
    float Hash21(float2 p)
    {
        float3 p3 = frac(float3(p.xyx) * 0.1031);
        p3 += dot(p3, p3.yzx + 33.33);
        return frac((p3.x + p3.y) * p3.z);
    }

    float Noise2D(float2 p)
    {
        float2 i = floor(p);
        float2 f = frac(p);
        float2 u = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
        float a = Hash21(i);
        float b = Hash21(i + float2(1.0, 0.0));
        float c = Hash21(i + float2(0.0, 1.0));
        float d = Hash21(i + float2(1.0, 1.0));
        return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
    }

    float FBM2D(float2 p)
    {
        float v = 0.0;
        float a = 0.5;
        float2x2 rot = float2x2(0.80, -0.60, 0.60, 0.80);
        for (int i = 0; i < 4; i++)
        {
            v += a * Noise2D(p);
            p = mul(rot, p) * 2.13 + float2(17.3, 31.7);
            a *= 0.5;
        }
        return v;
    }

    float Remap(float v, float lo, float hi, float nLo, float nHi)
    {
        return nLo + (v - lo) * (nHi - nLo) / max(hi - lo, 1e-5);
    }

    // Flat-ocean perspective-warped ray direction:
    // Overhead (rd.y > 0.22): exact flat-plane 3D parallax.
    // Near horizon (rd.y -> 0): smoothly compresses infinite flat plane so clouds reach horizon cleanly.
    float3 GetFlatSkyRay(float3 rd)
    {
        float y = max(rd.y, 0.0);
        float horizonLift = 0.036 * exp(-y * 11.0);
        return normalize(float3(rd.x, y + horizonLift, rd.z));
    }

    // Dual-lobe Henyey-Greenstein phase function
    float HG(float cosTheta, float g)
    {
        float g2 = g * g;
        return (1.0 - g2) / (4.0 * 3.14159265 * pow(max(1.0 + g2 - 2.0 * g * cosTheta, 0.001), 1.5));
    }

    float DualPhase(float cosTheta, float silverMul, float stormDark)
    {
        float forwardAtten = saturate(1.0 - stormDark * 0.92);
        // Clamp forward HG peak so clouds near the sun show crisp silver lining without nuclear whiteout/Bloom
        float forward = min(HG(cosTheta, 0.62), 0.76) * (0.36 + 0.26 * silverMul) * forwardAtten;
        float wide    = HG(cosTheta, 0.22) * lerp(0.38, 0.20, stormDark);
        float back    = HG(cosTheta, -0.26) * 0.24;
        float iso     = 0.090 * lerp(0.50, 0.82, stormDark);
        return max(forward, wide) + back + iso;
    }

    // Clump-driven 3D dome vertical morphology:
    // - Stratus (~0.0): soft low-mid misty blanket
    // - Fair-weather Cumulus (~0.5): flat condensation base + tall rounded cotton-candy dome driven by clumpCore!
    // - Cumulonimbus / Rain Storm (~1.0): low brooding undulating base + towering convective mass + anvil crown
    float HeightGradientForType(float h, float cloudType, float clumpCore)
    {
        float stratus = smoothstep(0.0, 0.08, h) * (1.0 - smoothstep(0.24, 0.48, h));

        float domeStart = lerp(0.18, 0.52, clumpCore);
        float domeTop   = lerp(0.44, 0.94, clumpCore);
        float cumulus   = smoothstep(0.0, 0.08, h) * (1.0 - smoothstep(domeStart, domeTop, h));
        cumulus *= (1.0 + 0.16 * smoothstep(0.18, 0.65, h) * clumpCore);

        float anvil = smoothstep(0.0, 0.055, h) * (1.0 - smoothstep(0.76, 0.99, h));
        anvil += smoothstep(0.66, 0.84, h) * (1.0 - smoothstep(0.88, 0.99, h)) * 0.28;

        float lowMid = lerp(stratus, cumulus, saturate(cloudType * 2.0));
        return saturate(lerp(lowMid, anvil, saturate((cloudType - 0.5) * 2.0)));
    }

    // Aperiodic domain-warped multi-scale cloud density with dual-octave crisp 3D cauliflower erosion:
    // - Clear / Sunny: crisp, tactile cotton-candy cumulus clumps with sharp billowy silhouettes & clear sky gaps
    // - Rain / Storm: thick, heavy, boiling/rolling dark cumulonimbus with churning turbulent underbelly
    float SampleCloudDensity(float3 p, float heightFrac, bool useDetail)
    {
        float coverage   = _CloudWeatherParams.x;
        float densityMul = _CloudWeatherParams.y;
        float wispy      = _CloudWeatherParams.z;
        float stormDark  = _CloudWeatherParams.w;

        // 1. Aperiodic macro 2D weather map
        float2 advectedXZ = p.xz + _CloudWindTime.xy;
        float2 wUV = advectedXZ * 0.000105;

        float warpAnim = _CloudWindTime.z * lerp(0.006, 0.044, stormDark);
        float2 warp = float2(
            Noise2D(wUV * 1.40 + float2(7.1 + warpAnim, 13.4 - warpAnim * 0.7)) - 0.5,
            Noise2D(wUV * 1.40 + float2(43.2 - warpAnim * 0.8, 19.7 + warpAnim)) - 0.5
        );
        float2 warpedUV = wUV + warp * lerp(0.62, 0.98, stormDark);

        float bigBanks   = Noise2D(warpedUV * 0.68);
        float midBanks   = Noise2D(mul(float2x2(0.80, -0.60, 0.60, 0.80), warpedUV * 1.52) + float2(11.2, 27.9));
        float smallPuffs = Noise2D(mul(float2x2(0.54, 0.84, -0.84, 0.54), warpedUV * 3.15) + float2(5.4, 9.1));
        float macroRaw   = bigBanks * 0.48 + midBanks * 0.34 + smallPuffs * 0.18;

        // Sharpen clump contrast in clear/fair weather for distinct cotton-candy clumps with clean blue sky gaps
        float clearSharpness = saturate(1.0 - stormDark * 1.25) * (1.0 - smoothstep(0.65, 0.92, coverage));
        float macroCov = lerp(macroRaw, smoothstep(0.24, 0.78, macroRaw), clearSharpness * 0.80);

        float covSpread = lerp(0.90, 0.16, saturate(coverage * 1.15 - 0.12));
        float localCov = saturate(coverage * 1.10 + (macroCov - 0.50) * covSpread);
        if (localCov <= 0.02) return 0.0;

        float clumpCore = saturate(Remap(localCov, 0.12, 0.82, 0.0, 1.0));

        float typeField = Noise2D(warpedUV * 0.52 + float2(61.7, 23.1)) * 0.65
                        + Noise2D(warpedUV * 1.25 + float2(14.9, 82.3)) * 0.35;
        float cloudType = saturate(_CloudTypeParams.x + (typeField - 0.5) * 0.75);

        float heightGrad = HeightGradientForType(heightFrac, cloudType, clumpCore);
        if (heightGrad <= 0.001) return 0.0;

        // 2. Plump Dual-Octave Rotated 3D Perlin-Worley Shape + Storm Convective Rolling
        float2 windDirVec = float2(cos(_CloudTypeParams.w), sin(_CloudTypeParams.w));
        float2 shear = windDirVec * (heightFrac * lerp(240.0, 560.0, stormDark));

        float rollTime = _CloudWindTime.z * lerp(0.010, 0.058, stormDark);
        float2 stormRollXZ = float2(
            sin(rollTime * 1.35 + heightFrac * 3.4 + macroRaw * 4.0),
            cos(rollTime * 1.10 - heightFrac * 2.8 + bigBanks * 4.0)
        ) * (stormDark * 440.0);

        float2 worldXZ = advectedXZ + shear + warp * lerp(1100.0, 1650.0, stormDark) + stormRollXZ;

        float3 uvwA = float3(
            worldXZ.x * 0.000215,
            heightFrac * 0.92 - rollTime * (0.55 + stormDark * 0.95),
            worldXZ.y * 0.000215
        );
        float2 rotXZ = mul(float2x2(0.7986, -0.6018, 0.6018, 0.7986), worldXZ);
        float3 uvwB = float3(
            rotXZ.x * 0.000132 + 0.37,
            heightFrac * 0.66 + rollTime * (0.40 + stormDark * 0.75),
            rotXZ.y * 0.000132 + 0.71
        );

        float4 sA = tex3Dlod(_CloudShapeTex, float4(uvwA, 0));
        float4 sB = tex3Dlod(_CloudShapeTex, float4(uvwB, 0));

        float fbmA = sA.g * 0.625 + sA.b * 0.25 + sA.a * 0.125;
        float baseA = Remap(sA.r, -(1.0 - fbmA) * 0.48, 1.0, 0.0, 1.0);
        float baseB = Remap(sB.r, -(1.0 - sB.g) * 0.38, 1.0, 0.0, 1.0);

        float baseCloud = saturate(baseA * 0.62 + baseB * 0.38) * heightGrad;

        // Heavy rolling turbulent underbelly billows during rainstorms
        if (stormDark > 0.15 && heightFrac < 0.36)
        {
            float bellyMask = (1.0 - smoothstep(0.04, 0.36, heightFrac)) * stormDark;
            float bellyBillow = saturate(sA.g * 0.65 + sB.g * 0.35);
            baseCloud = saturate(baseCloud + (bellyBillow - 0.38) * 0.32 * bellyMask);
        }

        float cloudWithCov = saturate(Remap(baseCloud, 1.0 - localCov, 1.0, 0.0, 1.0));
        if (cloudWithCov <= 0.001) return 0.0;

        // 3. Dual-Octave Crisp 3D Worley Cauliflower Erosion (eliminates blurry/mushy blob look!)
        if (useDetail && _CloudQualityParams.z > 0.01)
        {
            float2 detXZ = mul(float2x2(0.6018, 0.7986, -0.7986, 0.6018), worldXZ);
            float tDet = _CloudWindTime.z * lerp(0.016, 0.050, stormDark);

            // Medium cauliflower billow octave
            float3 detUVW1 = float3(
                detXZ.x * 0.00118 + tDet,
                heightFrac * 2.90 - tDet * 0.9,
                detXZ.y * 0.00118 + tDet * 0.8
            );
            float4 d1 = tex3Dlod(_CloudShapeTex, float4(detUVW1, 0));
            float fbm1 = d1.g * 0.55 + d1.b * 0.30 + d1.a * 0.15;

            // Fine crisp cotton-tuft octave (rotated again so zero grid artifacts!)
            float2 fineXZ = mul(float2x2(0.8480, -0.5299, 0.5299, 0.8480), worldXZ);
            float3 detUVW2 = float3(
                fineXZ.x * 0.00295 - tDet * 1.3,
                heightFrac * 6.20 + tDet * 1.1,
                fineXZ.y * 0.00295 + tDet * 0.7
            );
            float4 d2 = tex3Dlod(_CloudShapeTex, float4(detUVW2, 0));
            float fbm2 = d2.b * 0.60 + d2.a * 0.40;

            float detailFBM = fbm1 * 0.66 + fbm2 * 0.34;
            float detailMod = lerp(detailFBM, 1.0 - detailFBM, saturate(heightFrac * (1.70 - wispy * 0.45)));

            float erodeStrength = lerp(0.56, 0.34, stormDark) * _CloudQualityParams.z;
            float erode = detailMod * erodeStrength * (1.0 - cloudWithCov * 0.32);
            cloudWithCov = saturate(Remap(cloudWithCov, erode, 1.0, 0.0, 1.0));

            // Crisp silhouette edge shaping: turns mushy Gaussian cloud borders into tactile fluffy cumulus puffs
            float crispEdge = smoothstep(0.03, 0.52, cloudWithCov);
            cloudWithCov = lerp(cloudWithCov, crispEdge, lerp(0.55, 0.32, stormDark));
        }

        float stormBoost = lerp(1.30, 2.05, stormDark);
        return cloudWithCov * densityMul * stormBoost * lerp(0.85, 1.45, heightFrac);
    }

    // High-altitude crisp white wispy Cirrus + dappled Altocumulus on flat high plane (~5800m)
    half4 SampleHighAltitudeClouds(float3 ro, float3 rd, float3 rdFlat, float3 lightDir, float3 directCol, float3 ambTop, float3 horizonCol)
    {
        float cirrusAmt = _CloudTypeParams.y;
        float altoAmt = _CloudTypeParams.z;
        if (cirrusAmt + altoAmt <= 0.01 || rd.y <= 0.015)
            return half4(0.0, 0.0, 0.0, 1.0);

        float tHigh = (5800.0 - ro.y) / max(rdFlat.y, 0.035);
        if (tHigh <= 0.0 || tHigh > 160000.0)
            return half4(0.0, 0.0, 0.0, 1.0);

        float3 p = ro + rdFlat * tHigh;
        float2 windSlow = _CloudWindTime.xy * 1.35;
        float ca = cos(_CloudTypeParams.w);
        float sa = sin(_CloudTypeParams.w);
        float2 rotXZ = float2(
            (p.x + windSlow.x) * ca - (p.z + windSlow.y) * sa,
            (p.x + windSlow.x) * sa + (p.z + windSlow.y) * ca
        );

        float density = 0.0;

        if (cirrusAmt > 0.01)
        {
            float2 cUV = float2(rotXZ.x * 0.000055, rotXZ.y * 0.00024);
            float macroPatch = smoothstep(0.36, 0.72, Noise2D(rotXZ * 0.000032 + float2(9.2, 4.1)));
            float warp = FBM2D(cUV * 1.45 + float2(3.1, 7.4));
            float fiber = FBM2D(cUV * float2(1.4, 3.6) + float2(warp * 1.6, -warp * 0.75));
            float fineFiber = Noise2D(cUV * float2(3.2, 9.5) + warp * 2.2);
            float cirrusMask = smoothstep(0.50, 0.82, fiber * 0.75 + fineFiber * 0.25) * macroPatch * cirrusAmt;
            density += cirrusMask * 0.36;
        }

        if (altoAmt > 0.01)
        {
            float2 aUV = (p.xz + _CloudWindTime.xy * 1.05) * 0.00018;
            float patchMask = smoothstep(0.45, 0.74, Noise2D(aUV * 0.19 + float2(11.3, 5.7)));
            float ripples = FBM2D(aUV * 2.2);
            float altoMask = smoothstep(0.50, 0.78, ripples) * patchMask * altoAmt;
            density += altoMask * 0.36;
        }

        if (density <= 0.002)
            return half4(0.0, 0.0, 0.0, 1.0);

        float elevFade = smoothstep(0.015, 0.16, rd.y);
        float distFade = exp(-tHigh / 95000.0);
        float alpha = saturate(density * elevFade * distFade);

        float cosTheta = dot(rd, lightDir);
        float phase = 0.55 + HG(cosTheta, 0.58) * 0.45;
        float3 col = directCol * phase * 0.95 + ambTop * 1.15;
        col = lerp(horizonCol, col, elevFade);

        return half4(col * alpha, 1.0 - alpha);
    }

    // Light march toward sun/moon for 3D self-shadowing with 3-octave multi-scattering
    float LightMarch(float3 pos, float3 lightDir, float altMin, float altMax, float invThickness)
    {
        int steps = min((int)_CloudQualityParams.y, 4);
        float stepSize = (altMax - altMin) * 0.145;
        float opticalDepth = 0.0;
        float3 p = pos;

        [loop]
        for (int i = 0; i < 4; i++)
        {
            if (i >= steps) break;
            float curStep = stepSize * (1.0 + i * 0.55);
            p += lightDir * curStep;
            float hFrac = (p.y - altMin) * invThickness;
            if (hFrac >= 1.0 || hFrac <= 0.0) break;
            opticalDepth += SampleCloudDensity(p, hFrac, false) * curStep * 0.0031;
        }

        float stormDark = _CloudWeatherParams.w;
        float ext0 = lerp(1.40, 2.65, stormDark);
        float oct0 = exp(-opticalDepth * ext0);
        float oct1 = exp(-opticalDepth * ext0 * 0.34) * lerp(0.46, 0.22, stormDark);
        float oct2 = exp(-opticalDepth * ext0 * 0.11) * lerp(0.20, 0.06, stormDark);
        return saturate(oct0 * 0.62 + oct1 * 0.46 + oct2 * 0.32);
    }

    half4 fragRaymarch(v2f i) : SV_Target
    {
        float2 sampleUV = i.uv;
        if (_CloudReprojParams.w > 0.5)
        {
            // Derive block coordinate from platform-consistent i.uv (NOT i.pos.xy, which is Y-flipped on DX11!)
            float2 qSize = _CloudHalfResSize.xy * 0.25;
            float2 qCoord = floor(i.uv * qSize);
            float2 targetHalfCoord = qCoord * 4.0 + _CloudReprojParams.xy + 0.5;
            sampleUV = saturate(targetHalfCoord * _CloudHalfResSize.zw);
        }

        float3 ro = _CloudCamPos.xyz;
        float3 rd = GetWorldRayDir(sampleUV);

        if (rd.y < -0.01)
            return half4(0.0, 0.0, 0.0, 1.0);

        float altMin = _CloudLayerParams.x;
        float altMax = _CloudLayerParams.y;
        float maxDist = _CloudLayerParams.w;
        float invThickness = 1.0 / max(altMax - altMin, 1.0);

        float3 rdFlat = GetFlatSkyRay(rd);
        float tStart, tEnd;
        if (ro.y < altMin)
        {
            tStart = (altMin - ro.y) / rdFlat.y;
            tEnd   = min((altMax - ro.y) / rdFlat.y, maxDist);
        }
        else if (ro.y > altMax)
        {
            tStart = (altMax - ro.y) / min(rd.y, -0.001);
            tEnd   = min((altMin - ro.y) / min(rd.y, -0.001), maxDist);
        }
        else
        {
            tStart = 0.0;
            tEnd   = min((altMax - ro.y) / rdFlat.y, maxDist);
        }

        bool occludedByScene = false;

        float3 lightDir = normalize(_CloudLightDir.xyz);
        float cosTheta = dot(rd, lightDir);
        float stormDark = _CloudWeatherParams.w;
        float phase = DualPhase(cosTheta, _CloudLightColor.w, stormDark);

        float3 directCol = _CloudLightColor.rgb;
        float3 ambTop    = _CloudAmbientTop.rgb;
        float3 ambBot    = _CloudAmbientBottom.rgb;
        float thunder    = _CloudAmbientBottom.w;

        float3 accumLight = float3(0.0, 0.0, 0.0);
        float transmittance = 1.0;
        float weightedDist = 0.0;
        float weightSum = 0.0;

        if (tEnd > tStart + 1.0)
        {
            int numSteps = (int)_CloudQualityParams.x;
            float marchLen = min(tEnd - tStart, lerp(14500.0, 22000.0, saturate(1.0 - rd.y * 5.0)));
            float stepSize = marchLen / max((float)numSteps, 1.0);

            float2 pixelPos = (_CloudReprojParams.w > 0.5)
                ? floor(sampleUV * _CloudHalfResSize.xy)
                : floor(i.uv * _ScreenParams.xy);
            float jitter = IGN(pixelPos, _CloudWindTime.w);
            float t = tStart + jitter * stepSize * 0.85;

            // Crisp cumulus extinction overhead, slightly softer near low horizon where stepSize is larger (prevents dusk/night stipple!)
            float horizonSoft = lerp(0.66, 1.0, smoothstep(0.02, 0.16, rd.y));
            float extCoeff = lerp(0.0105, 0.0185, stormDark) * horizonSoft;
            float tLimit = tStart + marchLen;

            bool inCloud = false;
            int zeroCount = 0;

            [loop]
            for (int s = 0; s < 64; s++)
            {
                if (s >= numSteps || t > tLimit || transmittance < 0.01) break;

                float3 p = ro + rdFlat * t;
                float hFrac = saturate((p.y - altMin) * invThickness);

                if (!inCloud)
                {
                    float coarseDens = SampleCloudDensity(p, hFrac, false);
                    if (coarseDens > 0.002)
                    {
                        inCloud = true;
                        zeroCount = 0;
                        t = max(tStart, t - stepSize * 1.45);
                        continue;
                    }
                    t += stepSize * 1.45;
                    continue;
                }

                float dens = SampleCloudDensity(p, hFrac, true);
                if (dens > 0.002)
                {
                    zeroCount = 0;
                    float lightEnergy = LightMarch(p, lightDir, altMin, altMax, invThickness);

                    // Beer-Powder sugar edge brightening
                    float powder = 1.0 - exp(-dens * stepSize * 0.012);
                    float powderMix = lerp(1.0, 0.58 + 0.62 * powder, saturate(cosTheta * 0.5 + 0.5) * (1.0 - stormDark * 0.78));

                    float3 directScatter = directCol * lightEnergy * phase * powderMix * lerp(2.05, 1.05, stormDark);
                    float cloudAO = lerp(0.54, 1.0, saturate(hFrac * 1.15 + 0.12)) * lerp(1.0, 0.70, saturate(dens * 0.42));
                    float3 ambient = lerp(ambBot * lerp(0.86, 0.22, stormDark), ambTop * lerp(1.18, 0.76, stormDark), saturate(hFrac * 0.82 + 0.15)) * cloudAO;

                    float3 lightningGlow = float3(0.74, 0.86, 1.08) * (thunder * 3.6 * (1.0 - hFrac * 0.45));

                    float3 sampleCol = directScatter + ambient + lightningGlow;

                    float sigma = dens * extCoeff;
                    float stepTrans = exp(-sigma * stepSize);
                    accumLight += transmittance * sampleCol * (1.0 - stepTrans);
                    transmittance *= stepTrans;

                    float w = (1.0 - stepTrans) * transmittance;
                    weightedDist += t * w;
                    weightSum += w;
                }
                else
                {
                    zeroCount++;
                    if (zeroCount >= 2)
                    {
                        inCloud = false;
                    }
                }

                t += stepSize;
            }

            if (transmittance < 0.015)
                transmittance = 0.0;
        }

        if (!occludedByScene && transmittance > 0.04)
        {
            half4 highCloud = SampleHighAltitudeClouds(ro, rd, rdFlat, lightDir, directCol, ambTop, _CloudHorizonColor.rgb);
            accumLight += transmittance * highCloud.rgb;
            transmittance *= highCloud.a;
        }

        if (transmittance > 0.998)
            return half4(0.0, 0.0, 0.0, 1.0);

        float avgDist = weightSum > 1e-5 ? (weightedDist / weightSum) : tStart;
        float horizonFadeDist = max(_CloudQualityParams.w, 12000.0);
        float distFade = 1.0 - exp(-pow(avgDist / horizonFadeDist, 1.65) * 1.25);
        float elevFade = 1.0 - smoothstep(0.0, 0.075, rd.y);
        float aerial = saturate(max(distFade, elevFade * 0.92));

        float cloudAlpha = 1.0 - transmittance;
        float3 finalRadiance = lerp(accumLight, _CloudHorizonColor.rgb * cloudAlpha, aerial * 0.86);

        // Soft HDR highlight shoulder on clouds so sun-facing cumulus retain sculpted 3D puff detail without triggering whiteout Bloom
        float maxCloudHdr = lerp(2.15, 1.15, stormDark);
        float cloudPeak = max(finalRadiance.r, max(finalRadiance.g, finalRadiance.b));
        if (cloudPeak > 1.05)
        {
            float compressed = 1.05 + (cloudPeak - 1.05) / (1.0 + (cloudPeak - 1.05) / max(maxCloudHdr - 1.05, 0.25));
            finalRadiance *= (compressed / max(cloudPeak, 1e-4));
        }

        float horizonCut = smoothstep(-0.002, 0.025, rd.y);
        finalRadiance *= horizonCut;
        float finalTrans = lerp(1.0, transmittance, horizonCut);

        return half4(max(finalRadiance, 0.0), saturate(finalTrans));
    }

    half4 fragComposite(v2f i) : SV_Target
    {
        float rawDepth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.uv);
        if (Linear01Depth(rawDepth) < 0.9985)
        {
            discard;
        }

        // Balanced 0.42-texel anti-dither tap: eliminates dusk/night pixel stipple while keeping daytime cumulus crisp
        float2 tx = _MainTex_TexelSize.xy * 0.42;
        half4 c0 = tex2D(_MainTex, i.uv + float2(-tx.x, -tx.y));
        half4 c1 = tex2D(_MainTex, i.uv + float2( tx.x, -tx.y));
        half4 c2 = tex2D(_MainTex, i.uv + float2(-tx.x,  tx.y));
        half4 c3 = tex2D(_MainTex, i.uv + float2( tx.x,  tx.y));
        half4 res = (c0 + c1 + c2 + c3) * 0.25h;
        if (res.a > 0.996h && (res.r + res.g + res.b) < 0.001h)
            discard;
        return res;
    }

    // Pass 4: Bake 2D projected cloud shadow map around camera (shared by Cloud Shadows & Volumetric Tyndall God-Rays)
    half4 fragBakeCloudShadowMap(v2f i) : SV_Target
    {
        float halfExtent = 1.0 / max(_CloudShadowMapBounds.z, 1e-6);
        float2 worldXZ = _CloudShadowMapBounds.xy + (i.uv * 2.0 - 1.0) * halfExtent;

        float3 lightDir = normalize(_CloudLightDir.xyz);
        float sunY = max(lightDir.y, 0.22);
        float altMin = _CloudLayerParams.x;
        float altMax = _CloudLayerParams.y;
        float altLow  = lerp(altMin, altMax, 0.22);
        float altHigh = lerp(altMin, altMax, 0.55);

        float shadowScale = max(_CloudGodRayParams.w, 1.0);
        float3 scaledHit = float3(worldXZ.x * shadowScale, 0.0, worldXZ.y * shadowScale);
        float3 pLow  = scaledHit + lightDir * (altLow  / sunY);
        float3 pHigh = scaledHit + lightDir * (altHigh / sunY);

        // Use detail erosion on the lower layer so 2D cloud shadows & Tyndall gaps match the REAL sky clouds 1:1
        // (without detail erosion, un-eroded base density blankets the entire ocean in dark shadow!)
        float dLow  = SampleCloudDensity(pLow,  0.25, true);
        float dHigh = SampleCloudDensity(pHigh, 0.55, false) * 0.55;
        float cloudDens = dLow * 0.72 + dHigh * 0.28;

        float rawShadow = 1.0 - exp(-cloudDens * 2.8);
        float shapedShadow = smoothstep(0.18, 0.78, rawShadow);
        return half4(shapedShadow.xxx, 1.0h);
    }

    // Pass 2: Volumetric Cloud Shadows projected onto flat ocean surface (y=0) & opaque terrain/raft
    // Uses Blend DstColor Zero (multiplicative) at CameraEvent.AfterForwardAlpha
    half4 fragCloudShadows(v2f i) : SV_Target
    {
        float strength = _CloudShadowParams.x;
        if (strength <= 0.005)
            discard;

        float sunElev = _CloudLightDir.w;
        float nightFactor = _CloudAmbientTop.w;
        float stormDark = _CloudWeatherParams.w;
        float fogFactor = _CloudHorizonColor.w;
        float visibility = smoothstep(0.04, 0.22, sunElev)
                         * (1.0 - nightFactor)
                         * (1.0 - stormDark * 0.85)
                         * (1.0 - fogFactor * 0.85);
        if (visibility <= 0.005)
            discard;

        float3 ro = _CloudCamPos.xyz;
        if (ro.y < -0.25)
            discard;

        float3 rd = GetWorldRayDir(i.uv);
        float rawDepth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.uv);
        float lin01 = Linear01Depth(rawDepth);

        // 1. Opaque geometry distance (raft, islands, cliffs)
        float sceneDist = 1e9;
        bool hasOpaque = (lin01 < 0.9985);
        if (hasOpaque)
        {
            float eyeZ = LinearEyeDepth(rawDepth);
            float cosView = max(dot(rd, _CloudCamForward.xyz), 0.15);
            sceneDist = eyeZ / cosView;
        }

        // 2. Flat ocean surface intersection (y = 0) — catches UltimateWater which doesn't write depth!
        float waterDist = 1e9;
        if (ro.y > 0.01 && rd.y < -0.0008)
        {
            waterDist = -ro.y / rd.y;
        }

        // Prevent a dark y=0 plane from cutting across the bottom floor of the raft when waves bob the raft below y=0!
        // If opaque geometry (raft floor/hull) is within 3.5m of the mathematical y=0 plane, treat as opaque raft, not water.
        bool isWater = (waterDist < sceneDist) && (!hasOpaque || (sceneDist - waterDist) > 3.5);
        float hitDist = isWater ? waterDist : sceneDist;
        float maxDist = max(_CloudShadowParams.y, 400.0);
        if (hitDist >= maxDist)
            discard;

        float3 hitPos = ro + rd * hitDist;

        // Smooth near fade for BOTH raft AND water so no dark horizontal plane ever sweeps across the raft interior/hull
        float nearFade = isWater ? smoothstep(5.5, 13.0, hitDist) : smoothstep(7.5, 16.0, hitDist);
        if (nearFade <= 0.005)
            discard;

        float shapedShadow = 0.0;
        if (_CloudShadowMapBounds.w > 0.5)
        {
            float2 mapUV = (hitPos.xz - _CloudShadowMapBounds.xy) * _CloudShadowMapBounds.z * 0.5 + 0.5;
            if (any(mapUV < 0.002) || any(mapUV > 0.998))
                discard;
            shapedShadow = tex2D(_CloudShadowMapTex, mapUV).r;
            if (shapedShadow <= 0.004)
                discard;
        }
        else
        {
            float3 lightDir = normalize(_CloudLightDir.xyz);
            float sunY = max(lightDir.y, 0.22);
            float altMin = _CloudLayerParams.x;
            float altMax = _CloudLayerParams.y;
            float altLow  = lerp(altMin, altMax, 0.22);
            float altHigh = lerp(altMin, altMax, 0.55);

            float shadowScale = max(_CloudGodRayParams.w, 1.0);
            float3 scaledHit = float3(hitPos.x * shadowScale, hitPos.y, hitPos.z * shadowScale);
            float3 pLow  = scaledHit + lightDir * ((altLow  - hitPos.y) / sunY);
            float3 pHigh = scaledHit + lightDir * ((altHigh - hitPos.y) / sunY);

            float dLow  = SampleCloudDensity(pLow,  0.25, true);
            float dHigh = SampleCloudDensity(pHigh, 0.55, false) * 0.55;
            float cloudDens = dLow * 0.72 + dHigh * 0.28;
            if (cloudDens <= 0.003)
                discard;

            float rawShadow = 1.0 - exp(-cloudDens * 2.8);
            shapedShadow = smoothstep(0.18, 0.78, rawShadow);
        }

        float distFade = 1.0 - smoothstep(maxDist * 0.35, maxDist, hitDist);
        float surfaceMul = isWater ? _CloudShadowParams.z : 0.65;
        float shadowFactor = saturate(shapedShadow * strength * visibility * nearFade * distFade * surfaceMul);
        if (shadowFactor <= 0.004)
            discard;

        // Natural tropical deep-blue cloud shadow tint (never turns sunny ocean into pitch-dark storm sea)
        float3 shadowTint = lerp(float3(1.0, 1.0, 1.0), float3(0.42, 0.54, 0.70), shadowFactor);
        return half4(shadowTint, 1.0);
    }

    // Pass 3: Crisp 4x4 Checkerboard Temporal Reprojection
    // Preserves full half-res sharpness by NOT smearing reprojected history with 1/8-res bilinear samples!
    half4 fragReproject(v2f i) : SV_Target
    {
        // Use platform-consistent i.uv so DX11 Y-flip never scrambles 4x4 rows or inverts freshBilinear!
        float2 halfCoord = floor(i.uv * _CloudHalfResSize.xy);
        float2 blockCoord = floor(halfCoord * 0.25);
        float2 localMod = halfCoord - blockCoord * 4.0;
        float2 qUV = saturate((blockCoord + 0.5) * _CloudQuarterTex_TexelSize.xy);

        bool isFreshPixel = (abs(localMod.x - _CloudReprojParams.x) < 0.25)
                         && (abs(localMod.y - _CloudReprojParams.y) < 0.25);

        half4 freshExact = tex2D(_CloudQuarterTex, qUV);
        half4 freshBilinear = tex2D(_CloudQuarterTex, i.uv);

        if (_CloudReprojParams.z < 0.5)
            return isFreshPixel ? freshExact : freshBilinear;

        float3 rd = GetWorldRayDir(i.uv);
        if (rd.y < -0.02)
            return half4(0.0, 0.0, 0.0, 1.0);

        float4 prevClip = mul(_CloudPrevViewProj, float4(rd, 1.0));
        if (prevClip.w <= 0.0001)
            return isFreshPixel ? freshExact : freshBilinear;

        float2 prevUV = (prevClip.xy / prevClip.w) * 0.5 + 0.5;
        if (any(prevUV < 0.001) || any(prevUV > 0.999))
            return isFreshPixel ? freshExact : freshBilinear;

        half4 hist = tex2D(_CloudHistoryTex, prevUV);

        // 5-tap neighborhood bounds from current quarter-res frame
        float2 qTexel = _CloudQuarterTex_TexelSize.xy;
        half4 nL = tex2D(_CloudQuarterTex, qUV + float2(-qTexel.x, 0.0));
        half4 nR = tex2D(_CloudQuarterTex, qUV + float2( qTexel.x, 0.0));
        half4 nD = tex2D(_CloudQuarterTex, qUV + float2(0.0, -qTexel.y));
        half4 nU = tex2D(_CloudQuarterTex, qUV + float2(0.0,  qTexel.y));

        half4 minC = min(freshExact, min(min(nL, nR), min(nD, nU)));
        half4 maxC = max(freshExact, max(max(nL, nR), max(nD, nU)));
        half4 pad  = (maxC - minC) * 0.30h + 0.05h;
        half4 histClamped = clamp(hist, max(minC - pad, 0.0h), maxC + pad);

        // Smooth temporal accumulation on aligned fresh pixels (zero 4x4 mosaic, crisp cumulus edges!)
        if (isFreshPixel)
            return lerp(histClamped, freshExact, 0.45h);

        return histClamped;
    }

    // Pass 5: Dual-Mechanism Volumetric Tyndall Crepuscular Rays (God-Rays)
    // 1) Screen-space radial crepuscular shafts marching through the ACTUAL volumetric cloud transmittance (_CloudMaskTex)
    //    -> crisp golden sunbeams streaming straight out of real cloud gaps around the sun!
    // 2) World-space volumetric shafts marching through _CloudShadowMapTex from cloud base to ocean surface (y=0)
    //    -> diagonal sunbeams pouring onto sunlit ocean pools even when the sun is off-screen!
    half4 fragGodRays(v2f i) : SV_Target
    {
        float intensity = _CloudGodRayParams.x;
        if (intensity <= 0.005)
            return half4(0.0, 0.0, 0.0, 0.0);

        float3 ro = _CloudCamPos.xyz;
        if (ro.y < -0.25)
            return half4(0.0, 0.0, 0.0, 0.0);

        float sunElev     = _CloudLightDir.w;
        float nightFactor = _CloudAmbientTop.w;
        float stormDark   = _CloudWeatherParams.w;
        float fogFactor   = _CloudHorizonColor.w;
        float coverage    = _CloudWeatherParams.x;

        float cloudPresence = smoothstep(0.06, 0.20, coverage) * (1.0 - smoothstep(0.88, 0.995, coverage));
        float visibility = smoothstep(0.02, 0.14, sunElev)
                         * (1.0 - nightFactor)
                         * (1.0 - stormDark * 0.85)
                         * (1.0 - fogFactor * 0.85)
                         * cloudPresence;
        if (visibility <= 0.005)
            return half4(0.0, 0.0, 0.0, 0.0);

        float3 rd = GetWorldRayDir(i.uv);
        float3 lightDir = normalize(_CloudLightDir.xyz);
        float cosTheta = dot(rd, lightDir);

        float rawDepth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.uv);
        float lin01 = Linear01Depth(rawDepth);
        float maxRayDist = max(_CloudGodRayParams.y, 1200.0);

        float sceneDist = maxRayDist;
        if (lin01 < 0.9985)
        {
            float eyeZ = LinearEyeDepth(rawDepth);
            float cosView = max(dot(rd, _CloudCamForward.xyz), 0.15);
            sceneDist = min(eyeZ / cosView, maxRayDist);
        }

        float2 pixelPos = i.pos.xy;
        float jitter = IGN(pixelPos, _CloudWindTime.w);

        float radialEnergy = 0.0;

        // --- Mechanism A: Real-Cloud Screen-Space Radial Crepuscular Rays (when looking toward sun hemisphere) ---
        if (_CloudSunScreenPos.w > 0.5 && _CloudSunScreenPos.z > 0.02 && cosTheta > 0.05)
        {
            float2 sunUV = _CloudSunScreenPos.xy;
            float2 deltaUV = (sunUV - i.uv);
            float distToSun = length(deltaUV);
            // Long-reach beams stretching cleanly from cloud gaps down across sky & sea
            float2 rayVec = deltaUV * min(1.0, 0.82 / max(distToSun, 1e-4));

            const int RADIAL_STEPS = 32;
            float2 stepUV = rayVec / (float)RADIAL_STEPS;
            float2 curUV = i.uv + stepUV * jitter;

            float decay = 1.0;
            float radialSum = 0.0;
            float weightSum = 0.0;
            float sunEdgeMask = smoothstep(0.02, 0.28, _CloudSunScreenPos.z);

            [loop]
            for (int r = 0; r < RADIAL_STEPS; r++)
            {
                curUV += stepUV;
                if (any(curUV < 0.002) || any(curUV > 0.998)) break;

                // _CloudMaskTex.a = transmittance (1 = sunlit gap between clouds, 0 = dense cloud blocking sun)
                float cloudGap = smoothstep(0.22, 0.85, tex2Dlod(_CloudMaskTex, float4(curUV, 0.0, 0.0)).a);

                float sDepth = SAMPLE_DEPTH_TEXTURE_LOD(_CameraDepthTexture, float4(curUV, 0.0, 0.0));
                float skyOpen = step(0.995, Linear01Depth(sDepth));

                // Controlled solar shaft envelope so beams stay distinct without washing out open blue sky
                float dSun = length(curUV - sunUV);
                float sunHalo = exp(-dSun * 2.55);

                radialSum += (cloudGap * skyOpen) * sunHalo * decay;
                weightSum += decay;
                decay *= 0.945;
            }

            float radialAvg = radialSum / max(weightSum, 1e-4);
            // Contrast curve sharpens individual rays vs shadowed cloud-blocked lanes while preventing sky whiteout
            float fgAllow = (lin01 >= 0.9985) ? 1.0 : smoothstep(10.0, 32.0, sceneDist);
            float angleFalloff = pow(saturate(cosTheta), 2.2);
            // Keep open-sky radial contribution gentle (~0.22 max) so AgX & Bloom never blow out the sky
            radialEnergy = pow(saturate(radialAvg), 1.45) * sunEdgeMask * fgAllow * angleFalloff * 0.28;
        }

        // --- Mechanism B: World-Space Volumetric Ocean Sunbeams (works at ALL camera angles!) ---
        float worldEnergy = 0.0;
        if (_CloudShadowMapBounds.w > 0.5)
        {
            float waterDist = maxRayDist;
            if (ro.y > 0.01 && rd.y < -0.0008)
            {
                waterDist = min(-ro.y / rd.y, maxRayDist);
            }

            float altMin = _CloudLayerParams.x;
            float cloudBaseDist = maxRayDist;
            if (rd.y > 0.002 && ro.y < altMin)
            {
                cloudBaseDist = min((altMin - ro.y) / max(rd.y, 0.025), maxRayDist);
            }

            float marchEnd = min(min(sceneDist, waterDist), cloudBaseDist);
            float marchStart = 20.0;
            if (marchEnd > marchStart + 4.0)
            {
                float sunY = max(lightDir.y, 0.18);
                float2 sunProjXZ = lightDir.xz / sunY;

                const int STEPS = 20;
                float invSteps = 1.0 / (float)STEPS;
                float marchSpan = marchEnd - marchStart;
                float accumShaft = 0.0;
                float prevT = marchStart;

                [loop]
                for (int s = 0; s < STEPS; s++)
                {
                    float u1 = ((float)s + 0.15 + jitter * 0.85) * invSteps;
                    float u2 = ((float)(s + 1)) * invSteps;
                    float tSample = marchStart + marchSpan * (u1 * u1 * 0.70 + u1 * 0.30);
                    float nextT   = marchStart + marchSpan * (u2 * u2 * 0.70 + u2 * 0.30);
                    float stepLen = max(nextT - prevT, 0.0);
                    prevT = nextT;

                    float3 p = ro + rd * tSample;
                    if (p.y < -1.0 || p.y > altMin) continue;

                    float2 projXZ = p.xz - sunProjXZ * max(p.y, 0.0);
                    float2 mapUV  = (projXZ - _CloudShadowMapBounds.xy) * _CloudShadowMapBounds.z * 0.5 + 0.5;
                    if (any(mapUV < 0.01) || any(mapUV > 0.99)) continue;

                    float2 edgeDist = min(mapUV, 1.0 - mapUV);
                    float borderFade = smoothstep(0.01, 0.14, min(edgeDist.x, edgeDist.y));

                    float cloudShadow = tex2Dlod(_CloudShadowMapTex, float4(mapUV, 0.0, 0.0)).r;
                    // Sharp contrast between sunlit beams (1.0) and cloud-shadowed air trenches (0.0)
                    float inSunbeam = pow(saturate(1.0 - cloudShadow * 1.35), 1.65);

                    float hNorm = saturate(p.y / max(altMin, 1.0));
                    float seaMistBoost = 1.0 + 1.10 * exp(-max(p.y, 0.0) / 95.0);
                    float heightFalloff = exp(-max(p.y, 0.0) / 860.0) * (1.0 - smoothstep(0.75, 1.0, hNorm));

                    float nearFade = smoothstep(20.0, 75.0, tSample);
                    float farExtinct = exp(-tSample * 0.00042);

                    accumShaft += inSunbeam * heightFalloff * seaMistBoost * borderFade * nearFade * farExtinct * (stepLen * 0.00052);
                }

                // Clamp forward-scattering peak so looking directly at the sun never triggers an HDR whiteout
                float forwardLobe = min(HG(cosTheta, 0.65), 0.72) * 0.85;
                float midLobe     = HG(cosTheta, 0.25) * 0.95;
                float sideFloor   = 0.14;
                float phase = (forwardLobe + midLobe + sideFloor) * _CloudGodRayParams.z;
                worldEnergy = accumShaft * phase * 0.42;
            }
        }

        float totalEnergy = (radialEnergy + worldEnergy) * intensity * visibility;
        if (totalEnergy <= 0.0008)
            return half4(0.0, 0.0, 0.0, 0.0);

        // Warm sunlit golden-cream tint (richer golden-amber during sunrise/sunset)
        float lowSunWarm = 1.0 - smoothstep(0.06, 0.42, sunElev);
        float3 sunTint = lerp(float3(1.04, 0.97, 0.86), float3(1.32, 0.82, 0.48), lowSunWarm * 0.72);
        // Normalize direct light luminance so midday HDR light color doesn't over-drive additive shafts
        float3 normLight = _CloudLightColor.rgb / max(1.0, max(_CloudLightColor.r, max(_CloudLightColor.g, _CloudLightColor.b)));
        float3 shaftCol = normLight * sunTint * totalEnergy;

        // Hard-bounded soft HDR shoulder (asymptote = 0.38 linear) so shafts stay crisp and silky without ever blowing out sky/Bloom
        const float MAX_SHAFT_HDR = 0.38;
        shaftCol = shaftCol / (1.0 + shaftCol / MAX_SHAFT_HDR);
        return half4(max(shaftCol, 0.0), 1.0h);
    }

    // Pass 6: Depth-aware 4-tap smooth tent additive composite for Volumetric Tyndall God-Rays
    half4 fragGodRaysComposite(v2f i) : SV_Target
    {
        float rawDepth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.uv);
        float lin01 = Linear01Depth(rawDepth);
        float fgMask = 1.0;
        if (lin01 < 0.9985)
        {
            float eyeZ = LinearEyeDepth(rawDepth);
            fgMask = smoothstep(8.0, 22.0, eyeZ);
            if (fgMask <= 0.004)
                discard;
        }

        float2 tx = _MainTex_TexelSize.xy * 0.85;
        half3 c0 = tex2D(_MainTex, i.uv + float2(-tx.x, -tx.y)).rgb;
        half3 c1 = tex2D(_MainTex, i.uv + float2( tx.x, -tx.y)).rgb;
        half3 c2 = tex2D(_MainTex, i.uv + float2(-tx.x,  tx.y)).rgb;
        half3 c3 = tex2D(_MainTex, i.uv + float2( tx.x,  tx.y)).rgb;
        half3 res = (c0 + c1 + c2 + c3) * (0.25h * (half)fgMask);
        if ((res.r + res.g + res.b) < 0.0008h)
            discard;
        return half4(res, 1.0h);
    }
    ENDCG

    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        // Pass 0: Volumetric cloud raymarch (outputs rgb = scattered radiance, a = transmittance)
        Pass
        {
            Name "VolumetricCloudRaymarch"
            Blend Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragRaymarch
            #pragma target 3.5
            ENDCG
        }

        // Pass 1: Full-res depth-aware Beer-Lambert composite onto CameraTarget (dst = rgb + dst * a)
        Pass
        {
            Name "VolumetricCloudComposite"
            Blend One SrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragComposite
            #pragma target 3.5
            ENDCG
        }

        // Pass 2: Volumetric cloud shadows projected onto ocean surface & terrain (multiplicative)
        Pass
        {
            Name "VolumetricCloudShadows"
            Blend DstColor Zero
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragCloudShadows
            #pragma target 3.5
            ENDCG
        }

        // Pass 3: 4x4 Checkerboard Temporal Reprojection (combines 1/16 fresh quarter-RT with previous history RT)
        Pass
        {
            Name "VolumetricCloudReproject"
            Blend Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragReproject
            #pragma target 3.5
            ENDCG
        }

        // Pass 4: 2D Cloud Shadow Map Bake (shared by Cloud Shadows & Volumetric Tyndall God-Rays)
        Pass
        {
            Name "VolumetricCloudShadowMapBake"
            Blend Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragBakeCloudShadowMap
            #pragma target 3.5
            ENDCG
        }

        // Pass 5: Half-res Dual-Mechanism Volumetric Tyndall Crepuscular Rays (Real-Cloud Radial + World-Space Ocean Shafts)
        Pass
        {
            Name "VolumetricCloudGodRays"
            Blend Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragGodRays
            #pragma target 3.5
            ENDCG
        }

        // Pass 6: Depth-aware 4-tap tent additive composite for Volumetric Tyndall God-Rays
        Pass
        {
            Name "VolumetricCloudGodRaysComposite"
            Blend One One
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragGodRaysComposite
            #pragma target 3.5
            ENDCG
        }
    }
    Fallback Off
}
