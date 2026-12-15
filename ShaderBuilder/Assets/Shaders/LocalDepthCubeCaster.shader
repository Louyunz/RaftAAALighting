Shader "RaftAAA/LocalDepthCubeCaster"
{
    // Replacement shader for baking cached local-space linear-distance shadow cubemaps.
    // Renders ONLY Opaque and TransparentCutout RenderTypes (automatically skips Transparent/Glass/Water/Particles!).
    // Uses Cull Off (TwoSided) so thin wooden raft walls seal light leaks from both sides.
    //
    // CRITICAL FOR RAFT:
    // Raft's Amplify shaders (" BlockPaint", "Vegetation", "Shimmer", "SailPaint", etc.) all tag
    // RenderType="TransparentCutout" even on solid wooden walls/floors/doors, and bind their albedo+alpha
    // texture to `_Diffuse` (NOT `_MainTex`). Declaring BOTH `_Diffuse` and `_MainTex` with "white" defaults
    // in Properties ensures missing properties fall back to alpha=1.0 instead of sampling stale GPU slots!
    Properties
    {
        _Diffuse ("Raft Diffuse (AlbedoTransparency)", 2D) = "white" {}
        _MainTex ("Unity MainTex", 2D) = "white" {}
        _Cutoff ("Alpha Cutoff", Range(0.0, 1.0)) = 0.5
        _UVSwitch ("Raft UV Switch (0=UV0, 1=UV1)", Float) = 0.0
    }

    SubShader
    {
        Tags { "RenderType"="Opaque" }
        Pass
        {
            Cull Off
            ZWrite On
            ZTest LEqual

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"

            // xyz = light world position, w = 1.0 / lightRange
            float4 _RaftBakeLightPos;

            struct appdata
            {
                float4 vertex : POSITION;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float3 worldPos : TEXCOORD0;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                #if UNITY_UV_STARTS_AT_TOP
                // Compensate for Unity DX11 RenderTexture Y-flip so Graphics.CopyTexture(face2D -> TextureCube) matches DX11 texCUBE!
                o.pos.y = -o.pos.y;
                #endif
                o.worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
                return o;
            }

            float4 frag(v2f i) : SV_Target
            {
                float dist01 = saturate(length(i.worldPos - _RaftBakeLightPos.xyz) * _RaftBakeLightPos.w);
                return float4(dist01, dist01, dist01, 1.0);
            }
            ENDCG
        }
    }

    SubShader
    {
        Tags { "RenderType"="TransparentCutout" }
        Pass
        {
            Cull Off
            ZWrite On
            ZTest LEqual

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #pragma multi_compile __ _ALPHATEST_ON
            #include "UnityCG.cginc"

            float4 _RaftBakeLightPos;
            sampler2D _Diffuse;
            float4 _Diffuse_ST;
            sampler2D _MainTex;
            float4 _MainTex_ST;
            float _Cutoff;
            float _UVSwitch;

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv0 : TEXCOORD0;
                float2 uv1 : TEXCOORD1;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float3 worldPos : TEXCOORD0;
                float2 uvDiffuse : TEXCOORD1;
                float2 uvMain : TEXCOORD2;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                #if UNITY_UV_STARTS_AT_TOP
                o.pos.y = -o.pos.y;
                #endif
                o.worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
                // Raft's Amplify " BlockPaint" uses TEXCOORD1 (uv1) for _Diffuse on Tier-3 / _UVSWITCH_ON blocks
                // while TEXCOORD0 (uv0) is the tiled paint/pattern UV!
                float2 diffUV = (_UVSwitch > 0.5) ? v.uv1 : v.uv0;
                o.uvDiffuse = TRANSFORM_TEX(diffUV, _Diffuse);
                o.uvMain = TRANSFORM_TEX(v.uv0, _MainTex);
                return o;
            }

            float4 frag(v2f i) : SV_Target
            {
                // Only alpha-clip materials that explicitly enable _ALPHATEST_ON (e.g. Vegetation, cutout fences/Standard).
                // Raft's Tier-3 " BlockPaint" walls/floors/doors tag RenderType="TransparentCutout" WITHOUT _ALPHATEST_ON
                // and have non-opacity data in _Diffuse.a, so they MUST remain 100% solid!
                #ifdef _ALPHATEST_ON
                float a = tex2D(_Diffuse, i.uvDiffuse).a * tex2D(_MainTex, i.uvMain).a;
                clip(a - min(_Cutoff, 0.99));
                #endif
                float dist01 = saturate(length(i.worldPos - _RaftBakeLightPos.xyz) * _RaftBakeLightPos.w);
                return float4(dist01, dist01, dist01, 1.0);
            }
            ENDCG
        }
    }
}
