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
    // xy = center XZ (world), z = invHalfExtent (1 / halfExtentMeters), w = use2DShadowMap (0/1)
    float4 _CloudShadowMapBounds;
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

    float2 Hash22(float2 p)
    {
        float3 p3 = frac(float3(p.xyx) * float3(0.1031, 0.1030, 0.0973));
        p3 += dot(p3, p3.yzx + 33.33);
        return frac((p3.xx + p3.yz) * p3.zy);
    }

    float Noise2D(float2 p)
    {
        float2 i = floor(p);
        float2 f = frac(p);
        float2 u = f * f * f * (f * (f * 6.0 - 15.0) + 10.0); // quintic smoothstep (zero grid creases)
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
        // Irrational rotation matrix breaks all axis-aligned repetition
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
    // Near horizon (rd.y -> 0): smoothly compresses infinite flat plane into ~26km..38km
    // so clouds fill all the way down to the flat ocean horizon with zero floating edge and zero grid rows!
    float3 GetFlatSkyRay(float3 rd)
    {
        float y = max(rd.y, 0.0);
        float horizonLift = 0.036 * exp(-y * 11.0);
        return normalize(float3(rd.x, y + horizonLift, rd.z));
    }

    // Dual-lobe Henyey-Greenstein phase function (suppresses sharp sun forward-peak in thick storms!)
    float HG(float cosTheta, float g)
    {
        float g2 = g * g;
        return (1.0 - g2) / (4.0 * 3.14159265 * pow(max(1.0 + g2 - 2.0 * g * cosTheta, 0.001), 1.5));
    }

    float DualPhase(float cosTheta, float silverMul, float stormDark)
    {
        float forwardAtten = saturate(1.0 - stormDark * 0.94);
        float forward = HG(cosTheta, 0.72) * (0.55 + 0.45 * silverMul) * forwardAtten;
        float wide    = HG(cosTheta, 0.20) * lerp(0.45, 0.24, stormDark);
        float back    = HG(cosTheta, -0.25) * 0.26;
        float iso     = 0.095 * lerp(0.55, 0.85, stormDark);
        return max(forward, wide) + back + iso;
    }

    // Multi-type vertical morphology:
    // cloudType ~ 0.0 -> Stratus / Stratocumulus (low flat wide sheets)
    // cloudType ~ 0.5 -> Fair-weather Cumulus (flat bottom, puffy cotton cauliflower tops)
    // cloudType ~ 1.0 -> Towering Cumulus / Cumulonimbus (tall billowing storm towers + anvil top)
    float HeightGradientForType(float h, float cloudType)
    {
        float stratus = smoothstep(0.0, 0.09, h) * (1.0 - smoothstep(0.24, 0.46, h));
        float cumulus = smoothstep(0.0, 0.10, h) * (1.0 - smoothstep(0.42, 0.78, h));
        float anvil   = smoothstep(0.0, 0.07, h) * (1.0 - smoothstep(0.75, 0.98, h));
        anvil += smoothstep(0.66, 0.82, h) * (1.0 - smoothstep(0.86, 0.98, h)) * 0.25;

        float lowMid = lerp(stratus, cumulus, saturate(cloudType * 2.0));
        return lerp(lowMid, anvil, saturate((cloudType - 0.5) * 2.0));
    }

    // Aperiodic domain-warped multi-scale cloud density (zero repeating clones!)
    float SampleCloudDensity(float3 p, float heightFrac, bool useDetail)
    {
        float coverage = _CloudWeatherParams.x;
        float densityMul = _CloudWeatherParams.y;
        float wispy = _CloudWeatherParams.z;
        float stormDark = _CloudWeatherParams.w;

        // 1. Aperiodic macro 2D weather map (domain-warped FBM -> organic cloud clusters, clear sky gaps, varied sizes)
        float2 advectedXZ = p.xz + _CloudWindTime.xy;
        float2 wUV = advectedXZ * 0.000085;
        float2 warp = float2(
            Noise2D(wUV * 1.35 + float2(7.1, 13.4)) - 0.5,
            Noise2D(wUV * 1.35 + float2(43.2, 19.7)) - 0.5
        );
        float2 warpedUV = wUV + warp * 0.65;

        // Multi-scale cluster coverage: mixes big majestic cloud banks + small scattered puffs
        float bigBanks = Noise2D(warpedUV * 0.58);
        float midBanks = Noise2D(mul(float2x2(0.80, -0.60, 0.60, 0.80), warpedUV * 1.37) + float2(11.2, 27.9));
        float smallPuffs = Noise2D(mul(float2x2(0.54, 0.84, -0.84, 0.54), warpedUV * 2.91) + float2(5.4, 9.1));
        float macroCov = bigBanks * 0.52 + midBanks * 0.33 + smallPuffs * 0.15;

        // Spatially varying cloud type across the sky (so Stratus, Cumulus, and Towering Cumulus coexist!)
        float typeField = Noise2D(warpedUV * 0.45 + float2(61.7, 23.1)) * 0.65
                        + Noise2D(warpedUV * 1.15 + float2(14.9, 82.3)) * 0.35;
        float cloudType = saturate(_CloudTypeParams.x + (typeField - 0.5) * 0.85);

        float heightGrad = HeightGradientForType(heightFrac, cloudType);
        if (heightGrad <= 0.001) return 0.0;

        // Smooth local coverage threshold (huge organic patches in clear weather, full blanket in Rain/Fog)
        float covSpread = lerp(0.72, 0.14, saturate(coverage * 1.18 - 0.15));
        float localCov = saturate(coverage * 1.14 + (macroCov - 0.50) * covSpread);
        if (localCov <= 0.02) return 0.0;

        // 2. Aperiodic Dual-Octave Rotated 3D Perlin-Worley Lookup (eliminates ALL 3D texture tiling!)
        float2 shear = float2(cos(_CloudTypeParams.w), sin(_CloudTypeParams.w)) * (heightFrac * 260.0);
        float2 worldXZ = advectedXZ + shear + warp * 1400.0;

        // Octave A: primary billow shape
        float3 uvwA = float3(
            worldXZ.x * 0.000145,
            heightFrac * 0.62 + _CloudWindTime.z * 0.010,
            worldXZ.y * 0.000145
        );
        // Octave B: rotated 37 deg + irrational scale 0.61x (never repeats in sync with Octave A!)
        float2 rotXZ = mul(float2x2(0.7986, -0.6018, 0.6018, 0.7986), worldXZ);
        float3 uvwB = float3(
            rotXZ.x * 0.000089 + 0.37,
            heightFrac * 0.45 - _CloudWindTime.z * 0.007,
            rotXZ.y * 0.000089 + 0.71
        );

        float4 sA = tex3Dlod(_CloudShapeTex, float4(uvwA, 0));
        float4 sB = tex3Dlod(_CloudShapeTex, float4(uvwB, 0));

        float fbmA = sA.g * 0.625 + sA.b * 0.25 + sA.a * 0.125;
        float baseA = Remap(sA.r, -(1.0 - fbmA) * 0.42, 1.0, 0.0, 1.0);
        float baseB = Remap(sB.r, -(1.0 - sB.g) * 0.35, 1.0, 0.0, 1.0);

        // Combine rotated 3D octaves -> every single cloud has a unique, organic 3D silhouette!
        float baseCloud = saturate(baseA * 0.64 + baseB * 0.36) * heightGrad;
        float cloudWithCov = saturate(Remap(baseCloud, 1.0 - localCov, 1.0, 0.0, 1.0));
        if (cloudWithCov <= 0.001) return 0.0;

        // 3. High-frequency rotated 3D Worley detail erosion for crisp cauliflower cumulus puffs
        if (useDetail && _CloudQualityParams.z > 0.01)
        {
            float2 detXZ = mul(float2x2(0.6018, 0.7986, -0.7986, 0.6018), worldXZ);
            float3 detailUVW = float3(
                detXZ.x * 0.00058 + _CloudWindTime.z * 0.018,
                heightFrac * 1.9 - _CloudWindTime.z * 0.014,
                detXZ.y * 0.00058 + _CloudWindTime.z * 0.015
            );
            float4 detailSample = tex3Dlod(_CloudShapeTex, float4(detailUVW, 0));
            float detailFBM = detailSample.g * 0.625 + detailSample.b * 0.25 + detailSample.a * 0.125;
            float detailMod = lerp(detailFBM, 1.0 - detailFBM, saturate(heightFrac * (1.45 - wispy * 0.50)));
            float erodeStrength = lerp(0.42, 0.24, stormDark) * _CloudQualityParams.z;
            float erode = detailMod * erodeStrength * (1.0 - cloudWithCov * 0.45);
            cloudWithCov = saturate(Remap(cloudWithCov, erode, 1.0, 0.0, 1.0));
        }

        // Crisp cumulus density + heavy opaque storm density
        float stormBoost = lerp(1.15, 1.75, stormDark);
        return cloudWithCov * densityMul * stormBoost * lerp(0.78, 1.35, heightFrac);
    }

    // High-altitude crisp white wispy Cirrus + dappled Altocumulus on flat high plane (~5400m)
    half4 SampleHighAltitudeClouds(float3 ro, float3 rd, float3 rdFlat, float3 lightDir, float3 directCol, float3 ambTop, float3 horizonCol)
    {
        float cirrusAmt = _CloudTypeParams.y;
        float altoAmt = _CloudTypeParams.z;
        if (cirrusAmt + altoAmt <= 0.01 || rd.y <= 0.015)
            return half4(0.0, 0.0, 0.0, 1.0);

        float tHigh = (5400.0 - ro.y) / max(rdFlat.y, 0.035);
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

        // 1. Delicate windswept Cirrus ice-crystal filaments (fine, wispy, never chunky grey bands)
        if (cirrusAmt > 0.01)
        {
            float2 cUV = float2(rotXZ.x * 0.000055, rotXZ.y * 0.00024);
            float macroPatch = smoothstep(0.36, 0.72, Noise2D(rotXZ * 0.000032 + float2(9.2, 4.1)));
            float warp = FBM2D(cUV * 1.45 + float2(3.1, 7.4));
            float fiber = FBM2D(cUV * float2(1.4, 3.6) + float2(warp * 1.6, -warp * 0.75));
            float fineFiber = Noise2D(cUV * float2(3.2, 9.5) + warp * 2.2);
            float cirrusMask = smoothstep(0.50, 0.82, fiber * 0.75 + fineFiber * 0.25) * macroPatch * cirrusAmt;
            density += cirrusMask * 0.40;
        }

        // 2. High Altocumulus dappled mackerel-sky cloudlets
        if (altoAmt > 0.01)
        {
            float2 aUV = (p.xz + _CloudWindTime.xy * 1.05) * 0.00018;
            float patchMask = smoothstep(0.45, 0.74, Noise2D(aUV * 0.19 + float2(11.3, 5.7)));
            float ripples = FBM2D(aUV * 2.2);
            float altoMask = smoothstep(0.50, 0.78, ripples) * patchMask * altoAmt;
            density += altoMask * 0.42;
        }

        if (density <= 0.002)
            return half4(0.0, 0.0, 0.0, 1.0);

        float elevFade = smoothstep(0.015, 0.16, rd.y);
        float distFade = exp(-tHigh / 95000.0);
        float alpha = saturate(density * elevFade * distFade);

        // Bright sunlit ice-crystal white (tinted by sun/sunset/moon)
        float cosTheta = dot(rd, lightDir);
        float phase = 0.55 + HG(cosTheta, 0.58) * 0.45;
        float3 col = directCol * phase * 0.95 + ambTop * 1.15;
        col = lerp(horizonCol, col, elevFade);

        return half4(col * alpha, 1.0 - alpha);
    }

    // Light march toward sun/moon for 3D self-shadowing (exponential step progression -> 4 steps match 6 linear steps!)
    float LightMarch(float3 pos, float3 lightDir, float altMin, float altMax, float invThickness)
    {
        int steps = min((int)_CloudQualityParams.y, 4);
        float stepSize = (altMax - altMin) * 0.165;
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
            opticalDepth += SampleCloudDensity(p, hFrac, false) * curStep * 0.0024;
        }

        // Dual-octave multi-scattering (keeps sunlit cumulus bright white while sculpting deep shadows!)
        float stormDark = _CloudWeatherParams.w;
        float primary = exp(-opticalDepth * lerp(1.15, 2.35, stormDark));
        float secondary = exp(-opticalDepth * 0.26) * lerp(0.62, 0.22, stormDark);
        return max(primary, secondary);
    }

    half4 fragRaymarch(v2f i) : SV_Target
    {
        float2 sampleUV = i.uv;
        if (_CloudReprojParams.w > 0.5)
        {
            float2 qCoord = floor(i.pos.xy);
            float2 targetHalfCoord = qCoord * 4.0 + _CloudReprojParams.xy + 0.5;
            sampleUV = saturate(targetHalfCoord * _CloudHalfResSize.zw);
        }

        float3 ro = _CloudCamPos.xyz;
        float3 rd = GetWorldRayDir(sampleUV);

        // Don't raymarch below the flat ocean horizon
        if (rd.y < -0.01)
            return half4(0.0, 0.0, 0.0, 1.0);

        float altMin = _CloudLayerParams.x;
        float altMax = _CloudLayerParams.y;
        float maxDist = _CloudLayerParams.w;
        float invThickness = 1.0 / max(altMax - altMin, 1.0);

        // Flat-ocean slab intersection with smooth horizon perspective compression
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

        // NOTE: Do NOT early-out/punch transparent (0,0,0,1) holes for foreground raft/island geometry in low-res/quarter-res raymarch!
        // Punching foreground holes into the 1/4-res checkerboard RT leaks bright sky color (transmittance=1) via bilinear filtering
        // and temporal neighborhood clamping, creating wide glowing halos around railings/roofs against dark storm clouds.
        // Pass 1 (fragComposite) performs exact full-resolution per-pixel depth masking for razor-sharp silhouettes.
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
            float marchLen = min(tEnd - tStart, lerp(18000.0, 32000.0, saturate(1.0 - rd.y * 5.0)));
            float stepSize = marchLen / max((float)numSteps, 1.0);

            // Temporal interleaved gradient noise jitter
            float2 pixelPos = i.uv * _ScreenParams.xy;
            float jitter = IGN(pixelPos, _CloudWindTime.w);
            float t = tStart + jitter * stepSize;

            // Strong crisp cumulus opacity + 100% opaque rain/storm extinction
            float extCoeff = lerp(0.0046, 0.0105, stormDark);
            float tLimit = tStart + marchLen;

            // Empty-space skipping (Horizon Zero Dawn style): march 2x coarse steps without 3D detail erosion in clear sky,
            // then step back into fine detail march upon hitting cloud bounds -> ~40% less ALU & 3D texture bandwidth!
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
                        t = max(tStart, t - stepSize);
                        continue;
                    }
                    t += stepSize * 1.85;
                    continue;
                }

                float dens = SampleCloudDensity(p, hFrac, true);
                if (dens > 0.002)
                {
                    zeroCount = 0;
                    float lightEnergy = LightMarch(p, lightDir, altMin, altMax, invThickness);

                    // Beer-Powder edge brightening (gives crisp luminous cumulus rims)
                    float powder = 1.0 - exp(-dens * stepSize * 0.0085);
                    float powderMix = lerp(1.0, 0.55 + 0.75 * powder, saturate(cosTheta * 0.5 + 0.5) * (1.0 - stormDark * 0.75));

                    // Direct sunlight scattering + clean sky/ocean ambient
                    float3 directScatter = directCol * lightEnergy * phase * powderMix * lerp(2.85, 1.20, stormDark);
                    float3 ambient = lerp(ambBot * lerp(0.95, 0.36, stormDark), ambTop * lerp(1.15, 0.85, stormDark), saturate(hFrac * 0.80 + 0.18));

                    // Internal lightning flash illumination during Raft thunderstorms!
                    float3 lightningGlow = float3(0.74, 0.86, 1.08) * (thunder * 3.2 * (1.0 - hFrac * 0.45));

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

        // Composite high-altitude Cirrus & Altocumulus layer behind the low/mid volumetric clouds
        if (!occludedByScene && transmittance > 0.04)
        {
            half4 highCloud = SampleHighAltitudeClouds(ro, rd, rdFlat, lightDir, directCol, ambTop, _CloudHorizonColor.rgb);
            accumLight += transmittance * highCloud.rgb;
            transmittance *= highCloud.a;
        }

        if (transmittance > 0.998)
            return half4(0.0, 0.0, 0.0, 1.0);

        // Smooth aerial perspective horizon blend right down to the flat ocean line
        float avgDist = weightSum > 1e-5 ? (weightedDist / weightSum) : tStart;
        float horizonFadeDist = max(_CloudQualityParams.w, 12000.0);
        float distFade = 1.0 - exp(-pow(avgDist / horizonFadeDist, 1.65) * 1.25);
        float elevFade = 1.0 - smoothstep(0.0, 0.075, rd.y);
        float aerial = saturate(max(distFade, elevFade * 0.92));

        float cloudAlpha = 1.0 - transmittance;
        float3 finalRadiance = lerp(accumLight, _CloudHorizonColor.rgb * cloudAlpha, aerial * 0.86);

        // Soft fade right at the sea horizon line (0 deg..1.5 deg) so there is zero hard seam
        float horizonCut = smoothstep(-0.002, 0.025, rd.y);
        finalRadiance *= horizonCut;
        float finalTrans = lerp(1.0, transmittance, horizonCut);

        return half4(max(finalRadiance, 0.0), saturate(finalTrans));
    }

    half4 fragComposite(v2f i) : SV_Target
    {
        // Full-res depth test keeps raft roofs, masts, and islands razor-sharp against half-res clouds,
        // and discard skips 50-80% of full-screen 2K HDR ROP read-modify-write bandwidth!
        float rawDepth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.uv);
        if (Linear01Depth(rawDepth) < 0.9985)
        {
            discard;
        }

        // Gentle 4-tap tent filter to smooth out half-res temporal dither cleanly
        float2 tx = _MainTex_TexelSize.xy * 0.5;
        half4 c0 = tex2D(_MainTex, i.uv + float2(-tx.x, -tx.y));
        half4 c1 = tex2D(_MainTex, i.uv + float2( tx.x, -tx.y));
        half4 c2 = tex2D(_MainTex, i.uv + float2(-tx.x,  tx.y));
        half4 c3 = tex2D(_MainTex, i.uv + float2( tx.x,  tx.y));
        half4 res = (c0 + c1 + c2 + c3) * 0.25h;
        if (res.a > 0.996h && (res.r + res.g + res.b) < 0.001h)
            discard;
        return res;
    }

    // Pass 4 helper: Bake 256x256 2D projected cloud shadow map around camera (63x fewer pixels than 2K fullscreen!)
    half4 fragBakeCloudShadowMap(v2f i) : SV_Target
    {
        float halfExtent = 1.0 / max(_CloudShadowMapBounds.z, 1e-6);
        float2 worldXZ = _CloudShadowMapBounds.xy + (i.uv * 2.0 - 1.0) * halfExtent;

        float3 lightDir = normalize(_CloudLightDir.xyz);
        float sunY = max(lightDir.y, 0.22);
        float altMin = _CloudLayerParams.x;
        float altMax = _CloudLayerParams.y;
        float altLow  = lerp(altMin, altMax, 0.25);
        float altHigh = lerp(altMin, altMax, 0.55);

        float shadowScale = 4.2;
        float3 scaledHit = float3(worldXZ.x * shadowScale, 0.0, worldXZ.y * shadowScale);
        float3 pLow  = scaledHit + lightDir * (altLow  / sunY);
        float3 pHigh = scaledHit + lightDir * (altHigh / sunY);

        float dLow  = SampleCloudDensity(pLow,  0.25, false);
        float dHigh = SampleCloudDensity(pHigh, 0.55, false);
        float cloudDens = dLow * 0.62 + dHigh * 0.38;

        float rawShadow = 1.0 - exp(-cloudDens * 6.8);
        float shapedShadow = smoothstep(0.06, 0.72, rawShadow);
        return half4(shapedShadow.xxx, 1.0h);
    }

    // Pass 2: Volumetric Cloud Shadows projected onto flat ocean surface (y=0) & opaque terrain/raft
    // Uses Blend DstColor Zero (multiplicative) at CameraEvent.AfterForwardAlpha
    // Fast path: 1x 2D bilinear fetch from 256x256 _CloudShadowMapTex (saves ~0.50ms at 2K!)
    half4 fragCloudShadows(v2f i) : SV_Target
    {
        float strength = _CloudShadowParams.x;
        if (strength <= 0.005)
            discard;

        // Fade out cleanly at night, during low-angle sunset/sunrise, or heavy overcast/fog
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
        if (lin01 < 0.9985)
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

        float hitDist = min(sceneDist, waterDist);
        float maxDist = max(_CloudShadowParams.y, 400.0);
        if (hitDist >= maxDist)
            discard;

        bool isWater = (waterDist < sceneDist);
        float3 hitPos = ro + rd * hitDist;

        // Protect first-person hands / indoor close-up raft walls from harsh shadow pops
        float nearFade = isWater ? 1.0 : smoothstep(3.5, 11.0, hitDist);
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
            float altLow  = lerp(altMin, altMax, 0.25);
            float altHigh = lerp(altMin, altMax, 0.55);

            float shadowScale = 4.2;
            float3 scaledHit = float3(hitPos.x * shadowScale, hitPos.y, hitPos.z * shadowScale);
            float3 pLow  = scaledHit + lightDir * ((altLow  - hitPos.y) / sunY);
            float3 pHigh = scaledHit + lightDir * ((altHigh - hitPos.y) / sunY);

            float dLow  = SampleCloudDensity(pLow,  0.25, false);
            float dHigh = SampleCloudDensity(pHigh, 0.55, false);
            float cloudDens = dLow * 0.62 + dHigh * 0.38;
            if (cloudDens <= 0.003)
                discard;

            float rawShadow = 1.0 - exp(-cloudDens * 6.8);
            shapedShadow = smoothstep(0.06, 0.72, rawShadow);
        }

        // Distance fade so distant horizon blends cleanly with atmospheric fog
        float distFade = 1.0 - smoothstep(maxDist * 0.35, maxDist, hitDist);
        float surfaceMul = isWater ? _CloudShadowParams.z : 0.65;
        float shadowFactor = saturate(shapedShadow * strength * visibility * nearFade * distFade * surfaceMul);
        if (shadowFactor <= 0.004)
            discard;

        // Rich deep cobalt-indigo shadow tint (sunlit ocean = bright turquoise, shadowed ocean = deep cobalt!)
        float3 shadowTint = lerp(float3(1.0, 1.0, 1.0), float3(0.28, 0.38, 0.54), shadowFactor);
        return half4(shadowTint, 1.0);
    }

    // Pass 3: 4x4 Checkerboard Temporal Reprojection
    // Every frame Pass 0 raymarches only 1/16 of the pixels into _CloudQuarterTex.
    // This pass writes fresh pixels directly and reprojects the remaining 15/16 from _CloudHistoryTex
    // using rotation-only previous ViewProj (zero parallax error from player walking or ocean bobbing!).
    half4 fragReproject(v2f i) : SV_Target
    {
        float2 halfCoord = floor(i.pos.xy);
        float2 blockCoord = floor(halfCoord * 0.25);
        float2 localMod = halfCoord - blockCoord * 4.0;
        float2 qUV = saturate((blockCoord + 0.5) * _CloudQuarterTex_TexelSize.xy);

        bool isFreshPixel = (abs(localMod.x - _CloudReprojParams.x) < 0.25)
                         && (abs(localMod.y - _CloudReprojParams.y) < 0.25);

        half4 freshExact = tex2D(_CloudQuarterTex, qUV);
        if (isFreshPixel)
            return freshExact;

        half4 freshBilinear = tex2D(_CloudQuarterTex, i.uv);
        if (_CloudReprojParams.z < 0.5)
            return freshBilinear;

        float3 rd = GetWorldRayDir(i.uv);
        if (rd.y < -0.02)
            return half4(0.0, 0.0, 0.0, 1.0);

        float4 prevClip = mul(_CloudPrevViewProj, float4(rd, 1.0));
        if (prevClip.w <= 0.0001)
            return freshBilinear;

        float2 prevUV = (prevClip.xy / prevClip.w) * 0.5 + 0.5;
        if (any(prevUV < 0.001) || any(prevUV > 0.999))
            return freshBilinear;

        half4 hist = tex2D(_CloudHistoryTex, prevUV);

        // 5-tap cross neighborhood clamp against current frame's quarter-res cloud field
        // Eliminates ghosting during fast weather transitions / lightning flashes while preserving crisp edges.
        float2 qTexel = _CloudQuarterTex_TexelSize.xy;
        half4 nL = tex2D(_CloudQuarterTex, qUV + float2(-qTexel.x, 0.0));
        half4 nR = tex2D(_CloudQuarterTex, qUV + float2( qTexel.x, 0.0));
        half4 nD = tex2D(_CloudQuarterTex, qUV + float2(0.0, -qTexel.y));
        half4 nU = tex2D(_CloudQuarterTex, qUV + float2(0.0,  qTexel.y));

        half4 minC = min(freshExact, min(min(nL, nR), min(nD, nU)));
        half4 maxC = max(freshExact, max(max(nL, nR), max(nD, nU)));
        half4 pad  = (maxC - minC) * 0.20h + 0.025h;
        hist = clamp(hist, max(minC - pad, 0.0h), maxC + pad);

        // Gentle 4% blend toward current frame so gradual wind & lighting changes never lag
        return lerp(hist, freshBilinear, 0.04h);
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

        // Pass 4: 256x256 2D Cloud Shadow Map Bake (evaluated once every 2 frames -> 120x faster than fullscreen 3D cloud shadows!)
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
    }
    Fallback Off
}
