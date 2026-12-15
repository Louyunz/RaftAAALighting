Shader "RaftAAA/ReflectiveDeckPuddles"
{
    // Seamless Non-Overlapping Real-Time SSR Rainwater Puddles on Raft Decks:
    // - Rendered on exact 0.75m x 0.75m non-overlapping deck tiles (Overdraw = 1.0 -> ZERO overlapping ghosting!)
    // - Organic continuous puddle shapes generated procedurally in Raft-local XZ (wave-invariant, zero seams!)
    // - 16-step screen-space raymarch + 2-step binary refinement reflects walls, fridges, lanterns, railings & sky!
    // - Multi-layer procedural expanding raindrop ripples distort reflections dynamically during rain.
    Properties
    {
        _MainTex ("Unused Fallback", 2D) = "white" {}
        _Color ("Sky Fallback Tint", Color) = (0.28, 0.36, 0.48, 1)
    }

    SubShader
    {
        Tags { "Queue"="Transparent-20" "RenderType"="Transparent" "IgnoreProjector"="True" }
        Cull Off
        ZWrite Off
        ZTest LEqual
        Offset -2, -2
        Blend SrcAlpha OneMinusSrcAlpha

        Pass
        {
            Name "ReflectiveDeckPuddles"
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5

            #include "UnityCG.cginc"

            sampler2D _RaftAAA_PuddleSceneTex;
            UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);

            float4 _Color;
            // x = puddleAlpha (0..1), y = rainFactor (0..1), z = intensity (0.1..1.5), w = timeSec
            float4 _PuddleParams;
            // x = coverage (0.1..1.0), y = unused, z = unused, w = unused
            float4 _PuddleShapeParams;

            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv     : TEXCOORD0;
                fixed4 color  : COLOR;
            };

            struct v2f
            {
                float4 pos       : SV_POSITION;
                float2 localXZ   : TEXCOORD0;
                fixed4 color     : COLOR;
                float3 worldPos  : TEXCOORD1;
                float3 worldNorm : TEXCOORD2;
                float4 screenPos : TEXCOORD3;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                // Raft-local XZ (anchored to GameManager.lockedPivot -> 100% wave-invariant!)
                o.localXZ = v.vertex.xz;
                o.color = v.color;
                o.worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
                o.worldNorm = UnityObjectToWorldNormal(v.normal);
                o.screenPos = ComputeScreenPos(o.pos);
                return o;
            }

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

            float ValueNoise(float2 p)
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

            // Continuous organic puddle heightfield in Raft-local space (zero tile seams!)
            float PuddleFBM(float2 p)
            {
                float2x2 rot = float2x2(0.80, -0.60, 0.60, 0.80);
                float v = 0.0;
                v += ValueNoise(p * 0.38) * 0.56;
                p = mul(rot, p);
                v += ValueNoise(p * 0.92 + float2(11.3, 7.1)) * 0.30;
                p = mul(rot, p);
                v += ValueNoise(p * 2.15 + float2(23.7, 19.4)) * 0.14;
                return v;
            }

            // Procedural expanding concentric raindrop ripples in Raft-local XZ
            float2 ComputeRainRipples(float2 localXZ, float timeSec, float rainAmount)
            {
                if (rainAmount <= 0.02) return float2(0.0, 0.0);

                float2 uv = localXZ * 1.55;
                float2 cell = floor(uv);
                float2 f = frac(uv);
                float2 grad = float2(0.0, 0.0);

                [unroll]
                for (int y = -1; y <= 1; y++)
                {
                    [unroll]
                    for (int x = -1; x <= 1; x++)
                    {
                        float2 neighbor = float2((float)x, (float)y);
                        float2 id = cell + neighbor;
                        float2 rnd = Hash22(id);

                        float cycle = frac(timeSec * (0.80 + rnd.x * 0.60) + rnd.y * 6.2831);
                        float2 center = neighbor + 0.18 + rnd * 0.64;
                        float2 diff = f - center;
                        float dist = length(diff);

                        float radius = cycle * 0.70;
                        float ring = dist - radius;
                        float env = exp(-abs(ring) * 28.0) * (1.0 - cycle) * smoothstep(0.0, 0.08, cycle);
                        float wave = cos(ring * 52.0) * env;
                        grad += (diff / max(dist, 0.005)) * wave;
                    }
                }

                return grad * (0.11 * rainAmount);
            }

            // Configurable screen-space raymarch reflection against _CameraDepthTexture & _RaftAAA_PuddleSceneTex
            half4 TracePuddleSSR(float3 worldPos, float3 reflDir, float startEyeZ, out float hitMask)
            {
                hitMask = 0.0;

                int maxSteps = (_PuddleShapeParams.y > 0.5) ? clamp((int)_PuddleShapeParams.y, 6, 16) : 12;
                float3 prevPos = worldPos;
                float stepLen = (maxSteps <= 10) ? 0.19 : 0.14;

                [loop]
                for (int s = 0; s < 16; s++)
                {
                    if (s >= maxSteps) break;
                    float3 curPos = prevPos + reflDir * stepLen;
                    stepLen *= 1.22;

                    float4 clipPos = UnityWorldToClipPos(curPos);
                    if (clipPos.w <= 0.05) break;

                    float4 sp = ComputeScreenPos(clipPos);
                    float2 uv = sp.xy / sp.w;
                    if (any(uv < 0.005) || any(uv > 0.995)) break;

                    float rawDepth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv);
                    if (Linear01Depth(rawDepth) >= 0.998)
                    {
                        prevPos = curPos;
                        continue;
                    }

                    float sceneZ = LinearEyeDepth(rawDepth);
                    float rayZ = sp.w;
                    float depthDiff = rayZ - sceneZ;
                    float thickness = max(0.24, stepLen * 1.40);

                    if (depthDiff > 0.012 && depthDiff < thickness && sceneZ > startEyeZ - 0.5)
                    {
                        float3 lo = prevPos;
                        float3 hi = curPos;
                        float2 hitUV = uv;

                        [unroll]
                        for (int b = 0; b < 2; b++)
                        {
                            float3 mid = (lo + hi) * 0.5;
                            float4 mClip = UnityWorldToClipPos(mid);
                            float4 mSp = ComputeScreenPos(mClip);
                            float2 mUV = mSp.xy / mSp.w;
                            float mSceneZ = LinearEyeDepth(SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, mUV));
                            if (mSp.w - mSceneZ > 0.008)
                            {
                                hi = mid;
                                hitUV = mUV;
                            }
                            else
                            {
                                lo = mid;
                            }
                        }

                        float2 edge = smoothstep(0.0, 0.07, hitUV) * (1.0 - smoothstep(0.93, 1.0, hitUV));
                        hitMask = saturate(edge.x * edge.y);
                        return tex2D(_RaftAAA_PuddleSceneTex, hitUV);
                    }

                    prevPos = curPos;
                }

                return half4(0.0, 0.0, 0.0, 0.0);
            }

            half4 frag(v2f i) : SV_Target
            {
                float puddleAlpha = _PuddleParams.x;
                if (puddleAlpha <= 0.005) discard;

                // Continuous organic puddle mask modulated smoothly by vertex eave/distance fade (i.color.a) & rain wetness
                float coverage = clamp(_PuddleShapeParams.x, 0.1, 1.0);
                float n = PuddleFBM(i.localXZ);
                float threshold = lerp(0.72, 0.34, coverage * puddleAlpha);
                float pool = smoothstep(threshold - 0.05, threshold + 0.07, n) * i.color.a;
                if (pool <= 0.015) discard;

                float3 baseN = normalize(i.worldNorm);
                float2 ripGrad = ComputeRainRipples(i.localXZ, _PuddleParams.w, _PuddleParams.y * pool);
                float3 puddleN = normalize(baseN + float3(ripGrad.x, 0.0, ripGrad.y));

                float3 viewDir = normalize(_WorldSpaceCameraPos - i.worldPos);
                float ndv = saturate(dot(puddleN, viewDir));

                // Physical Schlick Fresnel: transparent looking straight down (shows dark wet planks),
                // crisp mirror reflection at grazing angles!
                float fresnel = saturate(0.05 + 0.95 * pow(1.0 - ndv, 4.0));

                float3 reflDir = reflect(-viewDir, puddleN);
                if (reflDir.y < 0.015) reflDir = normalize(float3(reflDir.x, 0.015, reflDir.z));

                float hitMask = 0.0;
                half4 ssrCol = TracePuddleSSR(i.worldPos + baseN * 0.025, reflDir, i.screenPos.w, hitMask);

                // Subtle neutral-cool sky fallback (avoids artificial bright cyan paint when looking straight down!)
                half3 skyRefl = _Color.rgb * 0.55h;
                half3 reflColor = lerp(skyRefl, ssrCol.rgb, (half)hitMask);

                // Subtle ripple specular glint
                float rippleGlint = saturate(length(ripGrad) * 2.4) * 0.10;
                reflColor += skyRefl * rippleGlint;

                // Dark soaked wood absorption under the water film + real reflected objects on top
                half3 waterBase = half3(0.012h, 0.014h, 0.018h);
                float reflWeight = saturate(lerp(fresnel * 0.72, max(fresnel, 0.58), hitMask));
                half3 finalRGB = lerp(waterBase, reflColor, (half)reflWeight);

                float intensity = clamp(_PuddleParams.z, 0.2, 1.5);
                // Looking straight down on sky-only area -> subtle dark wet sheen (0.28);
                // Where real SSR objects or grazing sky reflect -> strong crisp mirror (up to 0.88)!
                float alphaCurve = lerp(lerp(0.24, 0.72, fresnel), lerp(0.55, 0.90, fresnel), hitMask);
                float finalAlpha = saturate(pool * alphaCurve * intensity);

                return half4(finalRGB, finalAlpha);
            }
            ENDCG
        }
    }
    Fallback Off
}
