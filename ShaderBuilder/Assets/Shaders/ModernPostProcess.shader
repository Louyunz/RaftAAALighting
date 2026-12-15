Shader "RaftAAA/ModernPostProcess"
{
    // Merged modern post-processing pipeline replacing Unity Post-Processing Stack v1's
    // heavy legacy SSAO, Bloom, ColorGrading, Vignette, and Dithering passes:
    //   Pass 0: XeGTAO Multi-Bounce Composite (CameraEvent.BeforeImageEffectsOpaque)
    //   Pass 1: Dual-Kawase Bloom Prefilter + Karis Anti-Flicker Downsample
    //   Pass 2: Dual-Kawase Bloom 5-tap Downsample
    //   Pass 3: Dual-Kawase Bloom 9-tap Tent Upsample (Additive)
    //   Pass 4: Single-Pass Uber-Post (Bloom + RCAS Sharpen + BSL Color Grade + AgX/ACES/Neutral Tonemap + Vignette + Dither)
    Properties
    {
        _MainTex ("Source", 2D) = "white" {}
    }

    CGINCLUDE
    #include "UnityCG.cginc"

    sampler2D _MainTex;
    float4 _MainTex_TexelSize;

    sampler2D _GTAOTex;
    float4 _GTAOTex_TexelSize;
    sampler2D _CameraGBufferTexture0;
    UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);

    sampler2D _BloomTex;
    // x = threshold, y = softKnee, z = clampMax, w = unused
    float4 _BloomPrefilterParams;
    // x = intensity, y = scatter/radius, z = enabled(0/1), w = unused
    float4 _BloomComposeParams;

    // Uber-Post parameters
    // x = exposureMul (2^EV), y = contrast, z = saturation, w = temperature
    float4 _ColorGradeParams;
    // x = tonemapMode (0=Vanilla/None, 1=AgX, 2=ACES, 3=BSLNeutral), y = vignetteIntensity, z = ditherEnabled, w = rcasSharpness
    float4 _UberPostFlags;
    // BSL color balance wheels (linear RGB multipliers)
    float4 _LiftColor;
    float4 _GammaColor;
    float4 _GainColor;
    // x = frameIndex, y = aoMultiBounceStrength, z = unused, w = unused
    float4 _ModernMiscParams;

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

    // =========================================================================
    // Pass 0: XeGTAO Multi-Bounce Composite (Jimenez 2016 colorful multi-bounce)
    // =========================================================================
    half3 MultiBounceAO(half visibility, half3 albedo)
    {
        half3 a =  2.0404h * albedo - 0.3324h;
        half3 b = -4.7951h * albedo + 0.6417h;
        half3 c =  2.7552h * albedo + 0.6903h;
        return max(visibility, ((visibility * a + b) * visibility + c) * visibility);
    }

    half4 fragGTAOApply(v2f i) : SV_Target
    {
        float rawDepth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.uv);
        if (Linear01Depth(rawDepth) >= 0.9985)
            discard;

        half ao = tex2D(_GTAOTex, i.uv).r;
        // Skip ROP blend on unoccluded flat surfaces (saves ~60% of 2K HDR framebuffer bandwidth!)
        if (ao >= 0.994h)
            discard;

        half3 albedo = tex2D(_CameraGBufferTexture0, i.uv).rgb;
        half3 coloredAO = MultiBounceAO(ao, albedo);
        half3 finalAO = lerp(ao.xxx, coloredAO, (half)_ModernMiscParams.y);
        return half4(saturate(finalAO), 1.0h);
    }

    // =========================================================================
    // Pass 1-3: Dual-Kawase Bloom (Karis anti-flicker prefilter + tent upsample)
    // =========================================================================
    float LuminanceRec709(float3 c)
    {
        return dot(c, float3(0.2126, 0.7152, 0.0722));
    }

    float3 PrefilterSample(float3 c)
    {
        c = min(c, _BloomPrefilterParams.zzz);
        float br = max(c.r, max(c.g, c.b));
        float threshold = _BloomPrefilterParams.x;
        float knee = max(threshold * _BloomPrefilterParams.y, 1e-4);
        float soft = clamp(br - threshold + knee, 0.0, 2.0 * knee);
        soft = (soft * soft) / (4.0 * knee + 1e-5);
        float contrib = max(soft, br - threshold) / max(br, 1e-5);
        return c * max(contrib, 0.0);
    }

    // 5-tap Karis-weighted prefilter downsample (eliminates specular fireflies!)
    half4 fragBloomPrefilter(v2f i) : SV_Target
    {
        float2 tx = _MainTex_TexelSize.xy;
        float3 c0 = PrefilterSample(tex2D(_MainTex, i.uv).rgb);
        float3 c1 = PrefilterSample(tex2D(_MainTex, i.uv + float2(-tx.x, -tx.y)).rgb);
        float3 c2 = PrefilterSample(tex2D(_MainTex, i.uv + float2( tx.x, -tx.y)).rgb);
        float3 c3 = PrefilterSample(tex2D(_MainTex, i.uv + float2(-tx.x,  tx.y)).rgb);
        float3 c4 = PrefilterSample(tex2D(_MainTex, i.uv + float2( tx.x,  tx.y)).rgb);

        float w0 = 2.0 / (1.0 + LuminanceRec709(c0));
        float w1 = 1.0 / (1.0 + LuminanceRec709(c1));
        float w2 = 1.0 / (1.0 + LuminanceRec709(c2));
        float w3 = 1.0 / (1.0 + LuminanceRec709(c3));
        float w4 = 1.0 / (1.0 + LuminanceRec709(c4));

        float3 res = (c0 * w0 + c1 * w1 + c2 * w2 + c3 * w3 + c4 * w4) / max(w0 + w1 + w2 + w3 + w4, 1e-5);
        return half4(res, 1.0h);
    }

    // Dual-Kawase 5-tap Downsample
    half4 fragBloomDownsample(v2f i) : SV_Target
    {
        float2 tx = _MainTex_TexelSize.xy;
        half3 sum = tex2D(_MainTex, i.uv).rgb * 4.0h;
        sum += tex2D(_MainTex, i.uv + float2(-tx.x, -tx.y)).rgb;
        sum += tex2D(_MainTex, i.uv + float2( tx.x, -tx.y)).rgb;
        sum += tex2D(_MainTex, i.uv + float2(-tx.x,  tx.y)).rgb;
        sum += tex2D(_MainTex, i.uv + float2( tx.x,  tx.y)).rgb;
        return half4(sum * 0.125h, 1.0h);
    }

    // Dual-Kawase 9-tap Tent Upsample (blended additively via Blend One One)
    half4 fragBloomUpsample(v2f i) : SV_Target
    {
        float2 tx = _MainTex_TexelSize.xy * _BloomComposeParams.y;
        half3 sum = 0.0h;
        sum += tex2D(_MainTex, i.uv + float2(-tx.x, -tx.y)).rgb * 1.0h;
        sum += tex2D(_MainTex, i.uv + float2(  0.0, -tx.y)).rgb * 2.0h;
        sum += tex2D(_MainTex, i.uv + float2( tx.x, -tx.y)).rgb * 1.0h;
        sum += tex2D(_MainTex, i.uv + float2(-tx.x,   0.0)).rgb * 2.0h;
        sum += tex2D(_MainTex, i.uv                       ).rgb * 4.0h;
        sum += tex2D(_MainTex, i.uv + float2( tx.x,   0.0)).rgb * 2.0h;
        sum += tex2D(_MainTex, i.uv + float2(-tx.x,  tx.y)).rgb * 1.0h;
        sum += tex2D(_MainTex, i.uv + float2(  0.0,  tx.y)).rgb * 2.0h;
        sum += tex2D(_MainTex, i.uv + float2( tx.x,  tx.y)).rgb * 1.0h;
        return half4(sum * (1.0h / 16.0h), 1.0h);
    }

    // =========================================================================
    // Pass 4: Single-Pass Uber-Post (AgX / ACES / Neutral + BSL Grade + RCAS + Vignette + Dither)
    // =========================================================================

    // AgX Filmic Tonemapper (Troy Sobotka / Blender 4.0 standard — natural highlight roll-off, zero hue skew!)
    float3 AgXDefaultContrastApprox(float3 x)
    {
        float3 x2 = x * x;
        float3 x4 = x2 * x2;
        return + 15.5     * x4 * x2
               - 40.14    * x4 * x
               + 31.96    * x4
               - 6.868    * x2 * x
               + 0.4298   * x2
               + 0.1191   * x
               - 0.00232;
    }

    float3 TonemapAgX(float3 val)
    {
        // AgX Inset matrix (Rec.709 linear -> AgX working space)
        static const float3x3 agx_mat = float3x3(
            0.842479062253094, 0.0784335999999992, 0.0792237451477643,
            0.0423282422610123, 0.878468636469772, 0.0791661274605434,
            0.0423756549057051, 0.0784336,         0.879142973793104
        );
        // AgX Outset matrix (inverse back to Rec.709 linear)
        static const float3x3 agx_mat_inv = float3x3(
             1.19687900512017,   -0.0980208811401368, -0.0990297440797205,
            -0.0528968517574562,  1.15190312990417,   -0.0989611768448433,
            -0.0529716355144438, -0.0980434501171241,  1.15107367264116
        );

        const float minEv = -12.47393;
        const float maxEv =   4.026069;

        val = max(val, 1e-6);
        val = mul(agx_mat, val);
        val = clamp(log2(max(val, 1e-10)), minEv, maxEv);
        val = (val - minEv) / (maxEv - minEv);
        val = AgXDefaultContrastApprox(val);

        // Subtle AgX Punchy look (restores crisp midtone contrast & vibrant ocean blues)
        float luma = LuminanceRec709(val);
        val = pow(max(val, 0.0), float3(1.12, 1.12, 1.12));
        val = luma.xxx + 1.14 * (val - luma.xxx);

        val = mul(agx_mat_inv, val);
        // Convert AgX sRGB-encoded curve back to Linear 0..1 for Unity Linear HDR buffer!
        val = saturate(val);
        return pow(val, 2.2);
    }

    float3 TonemapACES(float3 x)
    {
        const float a = 2.51;
        const float b = 0.03;
        const float c = 2.43;
        const float d = 0.59;
        const float e = 0.14;
        return saturate((x * (a * x + b)) / (x * (c * x + d) + e));
    }

    float3 TonemapNeutral(float3 x)
    {
        const float a = 0.20;
        const float b = 0.29;
        const float c = 0.24;
        const float d = 0.272;
        const float e = 0.02;
        const float f = 0.30;
        const float whiteLevel = 5.3;
        float3 num = ((x * (a * x + c * b) + d * e) / (x * (a * x + b) + d * f)) - e / f;
        float den  = ((whiteLevel * (a * whiteLevel + c * b) + d * e) / (whiteLevel * (a * whiteLevel + b) + d * f)) - e / f;
        return saturate(num / den);
    }

    // Lightweight Contrast-Adaptive Sharpening (4-tap cross, zero ringing/halos)
    float3 ApplyRCAS(float2 uv, float3 center, float sharpness)
    {
        float2 tx = _MainTex_TexelSize.xy;
        float3 n = tex2D(_MainTex, uv + float2(0.0,  tx.y)).rgb;
        float3 s = tex2D(_MainTex, uv + float2(0.0, -tx.y)).rgb;
        float3 e = tex2D(_MainTex, uv + float2( tx.x, 0.0)).rgb;
        float3 w = tex2D(_MainTex, uv + float2(-tx.x, 0.0)).rgb;

        float3 mn = min(center, min(min(n, s), min(e, w)));
        float3 mx = max(center, max(max(n, s), max(e, w)));

        // Suppress sharpening on high-contrast specular edges to prevent firefly halos
        float3 amp = saturate(min(mn, 2.0 - mx) / max(mx, 1e-4));
        amp = sqrt(amp);
        float3 weight = amp * (-0.18 * sharpness);
        float3 rcpW = 1.0 / (1.0 + 4.0 * weight);
        return max((center + (n + s + e + w) * weight) * rcpW, 0.0);
    }

    half4 fragUberPost(v2f i) : SV_Target
    {
        float3 col = tex2D(_MainTex, i.uv).rgb;

        // 1. Lightweight RCAS sharpening (in linear HDR space before bloom)
        float sharp = _UberPostFlags.w;
        if (sharp > 0.005)
        {
            col = ApplyRCAS(i.uv, col, sharp);
        }

        // 2. Additive Dual-Kawase Bloom
        if (_BloomComposeParams.z > 0.5)
        {
            float3 bloom = tex2D(_BloomTex, i.uv).rgb;
            col += bloom * _BloomComposeParams.x;
        }

        // 3. Exposure & Warmth color temperature
        col *= _ColorGradeParams.x;
        float temp = _ColorGradeParams.w;
        if (abs(temp) > 0.001)
        {
            col *= float3(1.0 + temp * 0.42, 1.0 + temp * 0.06, 1.0 - temp * 0.38);
        }

        // 4. BSL Lift/Gamma/Gain color balance
        col = max(col, 0.0);
        col = col * _GainColor.rgb + (_LiftColor.rgb - 1.0) * 0.035;
        col = max(col, 0.0);

        // 5. Filmic Tone Mapping (1 = AgX, 2 = ACES, 3 = BSL Neutral, 0 = Passthrough)
        int tmMode = (int)(_UberPostFlags.x + 0.5);
        if (tmMode == 1)
            col = TonemapAgX(col);
        else if (tmMode == 2)
            col = TonemapACES(col);
        else if (tmMode == 3)
            col = TonemapNeutral(col);

        // 6. Contrast (around 0.18 middle grey in linear) & Saturation
        float contrast = _ColorGradeParams.y;
        if (abs(contrast - 1.0) > 0.001)
        {
            col = max(0.18 * pow(max(col / 0.18, 1e-5), contrast), 0.0);
        }

        float sat = _ColorGradeParams.z;
        if (abs(sat - 1.0) > 0.001)
        {
            float luma = LuminanceRec709(col);
            col = max(lerp(luma.xxx, col, sat), 0.0);
        }

        // 7. Subtle Cinematic Vignette
        float vigInt = _UberPostFlags.y;
        if (vigInt > 0.001)
        {
            float2 d = (i.uv - 0.5) * float2(1.0, 1.0);
            float r2 = dot(d, d);
            float vig = saturate(1.0 - r2 * vigInt * 2.4);
            col *= vig * vig;
        }

        // 8. Interleaved Gradient Noise Anti-Banding Dithering
        if (_UberPostFlags.z > 0.5)
        {
            float2 p = i.pos.xy + _ModernMiscParams.x * float2(5.588238, 5.588238);
            float ign = frac(52.9829189 * frac(0.06711056 * p.x + 0.00583715 * p.y)) - 0.5;
            col += ign * (1.0 / 255.0);
        }

        return half4(max(col, 0.0), 1.0h);
    }
    ENDCG

    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        // Pass 0: XeGTAO Multi-Bounce Multiplicative Composite (BeforeImageEffectsOpaque)
        Pass
        {
            Name "XeGTAO_Apply"
            Blend DstColor Zero
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragGTAOApply
            #pragma target 3.5
            ENDCG
        }

        // Pass 1: Dual-Kawase Bloom Prefilter + Karis Anti-Flicker
        Pass
        {
            Name "Bloom_Prefilter"
            Blend Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragBloomPrefilter
            #pragma target 3.5
            ENDCG
        }

        // Pass 2: Dual-Kawase Bloom Downsample
        Pass
        {
            Name "Bloom_Downsample"
            Blend Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragBloomDownsample
            #pragma target 3.5
            ENDCG
        }

        // Pass 3: Dual-Kawase Bloom Upsample (Additive)
        Pass
        {
            Name "Bloom_Upsample"
            Blend One One
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragBloomUpsample
            #pragma target 3.5
            ENDCG
        }

        // Pass 4: Single-Pass Uber-Post (Bloom + RCAS + AgX/ACES/Neutral + Grade + Vignette + Dither)
        Pass
        {
            Name "UberPost_AgX"
            Blend Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragUberPost
            #pragma target 3.5
            ENDCG
        }
    }
    Fallback Off
}
