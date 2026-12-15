Shader "RaftAAA/ReflectiveDeckPuddles"
{
    // Real-time Screen-Space Reflective Rainwater Puddles on Raft Decks:
    // - Samples _RaftAAA_PuddleSceneTex (captured at CameraEvent.BeforeForwardAlpha) + _CameraDepthTexture
    // - 16-step screen-space raymarch + 2-step binary refinement reflects walls, railings, lanterns, masts & sky!
    // - Procedural multi-layer expanding raindrop impact ripples distort reflections dynamically during rain.
    // - Physical Schlick Fresnel + damp dark water rim keeps wooden planks natural underneath while mirroring objects.
    Properties
    {
        _MainTex ("Puddle Mask Atlas", 2D) = "white" {}
        _Color ("Sky Fallback Tint", Color) = (0.35, 0.45, 0.58, 1)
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

            sampler2D _MainTex;
            sampler2D _RaftAAA_PuddleSceneTex;
            UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);

            float4 _Color;
            // x = puddleAlpha (0..1), y = rainFactor (0..1), z = intensity (0.1..1.5), w = timeSec
            float4 _PuddleParams;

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
                float2 uv        : TEXCOORD0;
                fixed4 color     : COLOR;
                float3 worldPos  : TEXCOORD1;
                float3 worldNorm : TEXCOORD2;
                float4 screenPos : TEXCOORD3;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                o.color = v.color;
                o.worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
                o.worldNorm = UnityObjectToWorldNormal(v.normal);
                o.screenPos = ComputeScreenPos(o.pos);
                return o;
            }

            float2 Hash22(float2 p)
            {
                float3 p3 = frac(float3(p.xyx) * float3(0.1031, 0.1030, 0.0973));
                p3 += dot(p3, p3.yzx + 33.33);
                return frac((p3.xx + p3.yz) * p3.zy);
            }

            // Procedural expanding concentric raindrop ripples in world XZ -> tangent-space normal perturbation
            float2 ComputeRainRipples(float2 worldXZ, float timeSec, float rainAmount)
            {
                if (rainAmount <= 0.02) return float2(0.0, 0.0);

                float2 uv = worldXZ * 1.65;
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

                        float cycle = frac(timeSec * (0.85 + rnd.x * 0.65) + rnd.y * 6.2831);
                        float2 center = neighbor + 0.18 + rnd * 0.64;
                        float2 diff = f - center;
                        float dist = length(diff);

                        float radius = cycle * 0.72;
                        float ring = dist - radius;
                        float env = exp(-abs(ring) * 26.0) * (1.0 - cycle) * smoothstep(0.0, 0.08, cycle);
                        float wave = cos(ring * 48.0) * env;
                        grad += (diff / max(dist, 0.005)) * wave;
                    }
                }

                return grad * (0.14 * rainAmount);
            }

            // 16-step screen-space raymarch reflection against _CameraDepthTexture & _RaftAAA_PuddleSceneTex
            half4 TracePuddleSSR(float3 worldPos, float3 reflDir, float startEyeZ, out float hitMask)
            {
                hitMask = 0.0;

                float3 prevPos = worldPos;
                float stepLen = 0.18;

                [loop]
                for (int s = 0; s < 16; s++)
                {
                    float3 curPos = prevPos + reflDir * stepLen;
                    stepLen *= 1.18; // Exponentially expand step size to reach walls, masts, lanterns & distant roofs

                    float4 clipPos = UnityWorldToClipPos(curPos);
                    if (clipPos.w <= 0.05) break;

                    float4 sp = ComputeScreenPos(clipPos);
                    float2 uv = sp.xy / sp.w;
                    if (any(uv < 0.005) || any(uv > 0.995)) break;

                    float rawDepth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv);
                    float sceneZ = LinearEyeDepth(rawDepth);
                    float rayZ = sp.w;

                    // Ignore sky pixels (handled cleanly by sky fallback)
                    if (Linear01Depth(rawDepth) >= 0.998)
                    {
                        prevPos = curPos;
                        continue;
                    }

                    float depthDiff = rayZ - sceneZ;
                    float thickness = max(0.28, stepLen * 1.45);
                    if (depthDiff > 0.015 && depthDiff < thickness && sceneZ > startEyeZ - 0.5)
                    {
                        // 2-step binary refinement for crisp reflected silhouettes (railings, lanterns, walls)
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
                            if (mSp.w - mSceneZ > 0.01)
                            {
                                hi = mid;
                                hitUV = mUV;
                            }
                            else
                            {
                                lo = mid;
                            }
                        }

                        // Soft fade near screen borders so reflections never hard-clip
                        float2 edge = smoothstep(0.0, 0.08, hitUV) * (1.0 - smoothstep(0.92, 1.0, hitUV));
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

                half maskTex = tex2D(_MainTex, i.uv).a;
                float shape = maskTex * i.color.a * puddleAlpha;
                if (shape <= 0.02) discard;

                // Crisp organic pool body with a soft damp outer edge
                float poolCore = smoothstep(0.14, 0.55, shape);
                float dampRim = smoothstep(0.02, 0.28, shape) * (1.0 - poolCore);

                float3 baseN = normalize(i.worldNorm);
                float2 ripGrad = ComputeRainRipples(i.worldPos.xz, _PuddleParams.w, _PuddleParams.y * poolCore);
                float3 puddleN = normalize(baseN + float3(ripGrad.x, 0.0, ripGrad.y));

                float3 viewDir = normalize(_WorldSpaceCameraPos - i.worldPos);
                float ndv = saturate(dot(puddleN, viewDir));

                // Physical Schlick Fresnel boosted slightly so puddles clearly mirror surroundings even when looking down
                float fresnel = saturate(0.16 + 0.84 * pow(1.0 - ndv, 3.4));

                float3 reflDir = reflect(-viewDir, puddleN);
                // Keep reflection ray slightly above the deck plane to avoid immediate self-intersection
                if (reflDir.y < 0.02) reflDir = normalize(float3(reflDir.x, 0.02, reflDir.z));

                float hitMask = 0.0;
                half4 ssrCol = TracePuddleSSR(i.worldPos + baseN * 0.03, reflDir, i.screenPos.w, hitMask);

                // Fallback sky/ambient reflection when SSR ray hits sky or leaves screen
                half3 skyRefl = _Color.rgb;
                half3 reflColor = lerp(skyRefl, ssrCol.rgb, (half)hitMask);

                // Subtle ripple specular sparkle under sky/lanterns
                float rippleGlint = saturate(length(ripGrad) * 2.2) * 0.14;
                reflColor += skyRefl * rippleGlint;

                // Dark wet water base + bright mirror reflection
                half3 darkWaterBase = half3(0.015h, 0.020h, 0.026h);
                half3 finalRGB = lerp(darkWaterBase, reflColor, (half)(fresnel * poolCore));

                float intensity = clamp(_PuddleParams.z, 0.2, 1.5);
                float finalAlpha = saturate((poolCore * lerp(0.42, 0.92, fresnel) + dampRim * 0.30) * intensity);

                return half4(finalRGB, finalAlpha);
            }
            ENDCG
        }
    }
    Fallback Off
}
