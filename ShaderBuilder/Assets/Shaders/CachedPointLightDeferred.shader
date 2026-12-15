Shader "RaftAAA/CachedPointLightDeferred"
{
    // Deferred point-light shading pass sampling a CACHED Raft-local-space linear depth cubemap.
    // Wave-invariant: transforms fragment vectors via _AnchorWorldToLocal (GameManager.lockedPivot) so cached
    // shadows remain 100% locked to wooden walls even when the Raft pitches and rolls on big ocean waves!
    // Uses Unity's exact UNITY_BRDF_PBS & G-Buffer layout for seamless visual parity with native real-time lights.
    Properties
    {
        _CachedShadowCube ("Cached Shadow Cubemap", CUBE) = "white" {}
    }

    CGINCLUDE
    #include "UnityCG.cginc"
    #include "UnityPBSLighting.cginc"
    #include "UnityStandardUtils.cginc"

    UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
    sampler2D _CameraGBufferTexture0; // Diffuse RGB, Occlusion A
    sampler2D _CameraGBufferTexture1; // Specular RGB, Smoothness A
    sampler2D _CameraGBufferTexture2; // World Normal RGB * 2 - 1

    samplerCUBE _CachedShadowCube;

    // xyz = light world pos, w = range
    float4 _CachedLightPos;
    // rgb = linear light color * intensity, w = invRange (1 / range)
    float4 _CachedLightColor;
    // x = depthBias01 (bias / range), y = normalBias (world meters), z = pcfRadius (local units), w = shadowStrength
    float4 _CachedShadowParams;
    // GameManager.lockedPivot.worldToLocalMatrix (rotates world vectors into wave-invariant Raft local space)
    float4x4 _AnchorWorldToLocal;

    struct appdata
    {
        float4 vertex : POSITION;
    };

    struct v2f
    {
        float4 pos : SV_POSITION;
        float4 uv : TEXCOORD0;
        float3 ray : TEXCOORD1;
    };

    v2f vert_cached(appdata v)
    {
        v2f o;
        o.pos = UnityObjectToClipPos(v.vertex);
        o.uv = ComputeScreenPos(o.pos);
        o.ray = UnityObjectToViewPos(v.vertex) * float3(-1.0, -1.0, 1.0);
        return o;
    }

    // Matches Unity Built-in _LightTextureB0 point light quadratic attenuation closely
    float ComputeUnityPointAtten(float distSq, float invRange)
    {
        float d2 = distSq * (invRange * invRange);
        if (d2 >= 1.0) return 0.0;
        float baseAtten = 1.0 / (1.0 + 25.0 * d2);
        float edgeFade = saturate((1.0 - d2) * 4.0);
        return baseAtten * edgeFade;
    }

    half SampleCachedShadow(float3 toFragWorld, float3 worldNormal, float dist, float invRange)
    {
        float depthBias01 = _CachedShadowParams.x;
        float normalBias = _CachedShadowParams.y;
        float pcfRadius = _CachedShadowParams.z;
        float strength = _CachedShadowParams.w;

        // Offset sample slightly along surface normal to eliminate self-shadow acne on walls & floors
        float3 biasedVecWorld = toFragWorld + worldNormal * normalBias;
        float3 sampleLocal = mul((float3x3)_AnchorWorldToLocal, biasedVecWorld);
        float sampleDist01 = length(biasedVecWorld) * invRange - depthBias01;

        if (pcfRadius <= 0.0001)
        {
            float stored = texCUBE(_CachedShadowCube, sampleLocal).r;
            half lit = (sampleDist01 <= stored) ? 1.0h : 0.0h;
            return lerp(1.0h, lit, (half)strength);
        }

        // 8-tap cube-corner PCF scaled by distance (paired with Point-filtered RFloat cubemap -> zero bilinear depth-bleed!)
        float r = pcfRadius * max(dist, 0.5);
        half litSum = 0.0h;
        litSum += (sampleDist01 <= texCUBE(_CachedShadowCube, sampleLocal + float3( r,  r,  r)).r) ? 0.125h : 0.0h;
        litSum += (sampleDist01 <= texCUBE(_CachedShadowCube, sampleLocal + float3(-r,  r,  r)).r) ? 0.125h : 0.0h;
        litSum += (sampleDist01 <= texCUBE(_CachedShadowCube, sampleLocal + float3( r, -r,  r)).r) ? 0.125h : 0.0h;
        litSum += (sampleDist01 <= texCUBE(_CachedShadowCube, sampleLocal + float3(-r, -r,  r)).r) ? 0.125h : 0.0h;
        litSum += (sampleDist01 <= texCUBE(_CachedShadowCube, sampleLocal + float3( r,  r, -r)).r) ? 0.125h : 0.0h;
        litSum += (sampleDist01 <= texCUBE(_CachedShadowCube, sampleLocal + float3(-r,  r, -r)).r) ? 0.125h : 0.0h;
        litSum += (sampleDist01 <= texCUBE(_CachedShadowCube, sampleLocal + float3( r, -r, -r)).r) ? 0.125h : 0.0h;
        litSum += (sampleDist01 <= texCUBE(_CachedShadowCube, sampleLocal + float3(-r, -r, -r)).r) ? 0.125h : 0.0h;
        return lerp(1.0h, litSum, (half)strength);
    }

    half4 ComputeCachedPointLight(v2f i)
    {
        float2 uv = i.uv.xy / i.uv.w;
        float rawDepth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv);
        float linear01 = Linear01Depth(rawDepth);
        if (linear01 >= 0.9999) discard;

        float3 ray = i.ray * (_ProjectionParams.z / i.ray.z);
        float3 wpos = mul(unity_CameraToWorld, float4(ray * linear01, 1.0)).xyz;

        float3 toFrag = wpos - _CachedLightPos.xyz;
        float distSq = dot(toFrag, toFrag);
        float range = _CachedLightPos.w;
        if (distSq >= range * range) discard;

        float invRange = _CachedLightColor.w;
        float atten = ComputeUnityPointAtten(distSq, invRange);
        if (atten <= 0.0005) discard;

        half4 gbuffer0 = tex2D(_CameraGBufferTexture0, uv);
        half4 gbuffer1 = tex2D(_CameraGBufferTexture1, uv);
        half4 gbuffer2 = tex2D(_CameraGBufferTexture2, uv);

        half3 normalWorld = normalize(gbuffer2.xyz * 2.0h - 1.0h);
        float dist = sqrt(max(distSq, 1e-6));
        half3 lightDir = (half3)(-toFrag / dist);

        // Fast backface early-out before cubemap shadow taps
        half ndl = dot(normalWorld, lightDir);
        if (ndl <= 0.0h) discard;

        half shadow = SampleCachedShadow(toFrag, (float3)normalWorld, dist, invRange);
        if (shadow <= 0.001h) discard;

        UnityLight light;
        light.dir = lightDir;
        light.color = (half3)_CachedLightColor.rgb * (half)(atten * shadow);

        UnityIndirect ind;
        UNITY_INITIALIZE_OUTPUT(UnityIndirect, ind);
        ind.diffuse = 0;
        ind.specular = 0;

        half oneMinusReflectivity = 1.0h - SpecularStrength(gbuffer1.rgb);
        half3 eyeVec = normalize((half3)(wpos - _WorldSpaceCameraPos));

        return UNITY_BRDF_PBS(
            gbuffer0.rgb,
            gbuffer1.rgb,
            oneMinusReflectivity,
            gbuffer1.a,
            normalWorld,
            -eyeVec,
            light,
            ind);
    }
    ENDCG

    SubShader
    {
        // Pass 0: HDR additive (Cull Front + ZTest GEqual works cleanly whether camera is inside or outside light sphere!)
        Pass
        {
            Name "HDR_CACHED_POINT"
            Cull Front
            ZWrite Off
            ZTest GEqual
            Blend One One

            CGPROGRAM
            #pragma vertex vert_cached
            #pragma fragment frag_hdr
            #pragma target 3.0

            half4 frag_hdr(v2f i) : SV_Target
            {
                return ComputeCachedPointLight(i);
            }
            ENDCG
        }

        // Pass 1: LDR logarithmic encoding fallback (Blend DstColor Zero with exp2(-color))
        Pass
        {
            Name "LDR_CACHED_POINT"
            Cull Front
            ZWrite Off
            ZTest GEqual
            Blend DstColor Zero

            CGPROGRAM
            #pragma vertex vert_cached
            #pragma fragment frag_ldr
            #pragma target 3.0

            half4 frag_ldr(v2f i) : SV_Target
            {
                half4 col = ComputeCachedPointLight(i);
                return exp2(-col);
            }
            ENDCG
        }

        // Pass 2: Diagnostic cubemap sample readback (used only by Editor build self-test)
        Pass
        {
            Name "TEST_SAMPLE_CUBE"
            Cull Off
            ZWrite Off
            ZTest Always

            CGPROGRAM
            #pragma vertex vert_test
            #pragma fragment frag_test
            #pragma target 3.0

            float4 _TestSampleDir;

            struct t_v2f { float4 pos : SV_POSITION; };

            t_v2f vert_test(float4 vertex : POSITION)
            {
                t_v2f o;
                o.pos = UnityObjectToClipPos(vertex);
                return o;
            }

            float4 frag_test(t_v2f i) : SV_Target
            {
                float v = texCUBE(_CachedShadowCube, _TestSampleDir.xyz).r;
                return float4(v, v, v, 1.0);
            }
            ENDCG
        }
    }
}
