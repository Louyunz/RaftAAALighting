Shader "RaftAAA/AtmosphereAndShadows"
{
    // Modern Shadow & Atmosphere Passes:
    //   Pass 0: Screen-Space Contact Shadows (CameraEvent.BeforeImageEffectsOpaque, Blend DstColor Zero)
    //           Eliminates "floating" grass, railings, props, and floor-seam shadow bias gaps.
    //   Pass 1: 3D Froxel Volumetric Fog Apply (CameraEvent.AfterForwardAlpha, Blend One SrcAlpha)
    //           Applies trilinearly-filtered 3D Froxel scattering & extinction seamlessly over Raft, ocean & islands.
    Properties
    {
        _MainTex ("Source", 2D) = "white" {}
    }

    CGINCLUDE
    #include "UnityCG.cginc"

    UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
    sampler2D _CameraGBufferTexture2; // World Normal RGB * 2 - 1

    // Contact Shadow uniforms
    // xyz = world direction TO sun/moon, w = intensity (0..1)
    float4 _ContactSunDirWorld;
    // xyz = view-space direction TO sun/moon, w = maxRayLength (m)
    float4 _ContactSunDirView;
    // x = maxDistance (m), y = thickness (m), z = frameIndex, w = skyVisibility (0..1)
    float4 _ContactShadowParams;
    // x = tanHalfFovX, y = tanHalfFovY, z = nearClip, w = farClip
    float4 _ContactProjInfo;
    float4x4 _ContactViewToProj;

    // Froxel Fog uniforms
    sampler3D _FroxelVolumeTex;
    // x = nearDist, y = maxDist, z = expPower, w = intensityMul
    float4 _FroxelApplyDepthParams;
    // x = camPosY, y = skyFogWeight (0..1), z = ndcYSign (-1 DX11, +1 GL), w = enabled
    float4 _FroxelApplyFlags;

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

    float IGN(float2 pos, float frameIdx)
    {
        float2 p = pos + frameIdx * float2(5.588238, 5.588238);
        return frac(52.9829189 * frac(0.06711056 * p.x + 0.00583715 * p.y));
    }

    // =========================================================================
    // Pass 0: Screen-Space Contact Shadows (8-step clip-space linear raymarch + ROP discard)
    // =========================================================================
    half4 fragContactShadows(v2f i) : SV_Target
    {
        float intensity = _ContactSunDirWorld.w * _ContactShadowParams.w;
        if (intensity <= 0.005)
            discard;

        float rawDepth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.uv);
        float lin01 = Linear01Depth(rawDepth);
        if (lin01 >= 0.9985)
            discard;

        float viewZ = LinearEyeDepth(rawDepth);
        float maxDist = _ContactShadowParams.x;
        if (viewZ >= maxDist || viewZ <= _ContactProjInfo.z * 1.1)
            discard;

        // Skip backfaces (already in diffuse shadow -> avoids double-darkening!)
        float3 worldNormal = normalize(tex2D(_CameraGBufferTexture2, i.uv).xyz * 2.0 - 1.0);
        float ndl = dot(worldNormal, _ContactSunDirWorld.xyz);
        if (ndl <= 0.03)
            discard;

        // Reconstruct Unity view-space position (+X right, +Y up, -Z forward)
        float2 ndc = i.uv * 2.0 - 1.0;
        float3 viewPos = float3(ndc.x * _ContactProjInfo.x * viewZ, ndc.y * _ContactProjInfo.y * viewZ, -viewZ);

        // Adaptive ray length grows gently with distance so far props still ground cleanly
        float rayLen = _ContactSunDirView.w * lerp(0.55, 1.35, saturate(viewZ / maxDist));
        float3 rayDir = _ContactSunDirView.xyz;

        const int STEPS = 8;
        float stepSize = rayLen / (float)STEPS;
        float jitter = IGN(i.pos.xy, _ContactShadowParams.z);

        // Project start & end ONCE into clip space (eliminates 8 per-step 4x4 matrix multiplies!)
        float3 startPos = viewPos + rayDir * (stepSize * (0.35 + jitter * 0.65));
        float3 endPos   = startPos + rayDir * (rayLen - stepSize);
        float4 clipStart = mul(_ContactViewToProj, float4(startPos, 1.0));
        float4 clipEnd   = mul(_ContactViewToProj, float4(endPos, 1.0));
        if (clipStart.w <= 0.001) discard;

        float thickness = _ContactShadowParams.y * lerp(0.75, 2.2, saturate(viewZ / maxDist));
        float invStepsMinus1 = 1.0 / (float)(STEPS - 1);

        float occ = 0.0;
        [unroll]
        for (int s = 0; s < STEPS; s++)
        {
            float fracT = (float)s * invStepsMinus1;
            float4 clipPos = lerp(clipStart, clipEnd, fracT);
            if (clipPos.w <= 0.001) break;

            float2 sampleUV = (clipPos.xy / clipPos.w) * 0.5 + 0.5;
            if (any(sampleUV < 0.002) || any(sampleUV > 0.998)) break;

            float sampleRawDepth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, sampleUV);
            float sceneZ = LinearEyeDepth(sampleRawDepth);
            float rayZ = -lerp(startPos.z, endPos.z, fracT);

            float depthDiff = rayZ - sceneZ;
            if (depthDiff > 0.012 && depthDiff < thickness)
            {
                float stepFade = 1.0 - ((float)s / (float)STEPS);
                float thickFade = 1.0 - smoothstep(thickness * 0.65, thickness, depthDiff);
                occ = max(occ, stepFade * thickFade);
                if (occ > 0.92) break;
            }
        }

        if (occ <= 0.005)
            discard;

        // Smooth distance & grazing-angle fade
        float distFade = 1.0 - smoothstep(maxDist * 0.65, maxDist, viewZ);
        float ndlFade = smoothstep(0.03, 0.18, ndl);
        float shadow = 1.0 - saturate(occ * intensity * distFade * ndlFade);
        if (shadow >= 0.996)
            discard;
        return half4(shadow.xxx, 1.0h);
    }

    // =========================================================================
    // Pass 1: 3D Froxel Volumetric Fog Composite (Blend One SrcAlpha)
    // =========================================================================
    half4 fragFroxelFogApply(v2f i) : SV_Target
    {
        if (_FroxelApplyFlags.w < 0.5 || _FroxelApplyFlags.x < -0.25)
            return half4(0.0h, 0.0h, 0.0h, 1.0h);

        float rawDepth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.uv);
        float lin01 = Linear01Depth(rawDepth);
        float nearD = _FroxelApplyDepthParams.x;
        float maxD  = _FroxelApplyDepthParams.y;
        float expP  = _FroxelApplyDepthParams.z;

        bool isSky = (lin01 >= 0.9985);
        float eyeZ = isSky ? maxD : LinearEyeDepth(rawDepth);

        float t = saturate((eyeZ - nearD) / max(maxD - nearD, 1e-4));
        float sliceW = pow(t, 1.0 / max(expP, 1e-4));

        // Match compute shader texture V orientation (DX11 top-left UV origin)
        float vCoord = (_FroxelApplyFlags.z < 0.0) ? (1.0 - i.uv.y) : i.uv.y;
        float4 fog = tex3D(_FroxelVolumeTex, float3(i.uv.x, vCoord, sliceW));

        // Gently attenuate on pure sky pixels so distant volumetric clouds keep their crisp contrast
        float strength = _FroxelApplyDepthParams.w * (isSky ? _FroxelApplyFlags.y : 1.0);
        float3 scatter = fog.rgb * strength;
        float trans = lerp(1.0, saturate(fog.a), strength);
        if (trans > 0.997 && (scatter.r + scatter.g + scatter.b) < 0.0008)
            discard;

        return half4(max(scatter, 0.0), saturate(trans));
    }
    ENDCG

    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        // Pass 0: Screen-Space Contact Shadows (BeforeImageEffectsOpaque)
        Pass
        {
            Name "ContactShadows"
            Blend DstColor Zero
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragContactShadows
            #pragma target 3.5
            ENDCG
        }

        // Pass 1: 3D Froxel Volumetric Fog Composite (AfterForwardAlpha)
        Pass
        {
            Name "FroxelFogApply"
            Blend One SrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragFroxelFogApply
            #pragma target 3.5
            ENDCG
        }
    }
    Fallback Off
}
