// bonkport reference shader: instancing, structured buffers, cubemaps, texture arrays, integer math, loops,
// discard, blending and stencil state, a shader_feature keyword.
Shader "BonkRef/Features"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "white" {}
        _Cube ("Cube", CUBE) = "" {}
        _Array ("Array", 2DArray) = "" {}
        _Tint ("Tint", Color) = (1, 1, 1, 1)
        _Count ("Count", Int) = 3
        [Toggle(BONK_FEATURE_A)] _FeatureA ("Feature A", Float) = 0
    }
    SubShader
    {
        Tags { "Queue" = "Transparent" "RenderType" = "Transparent" }
        Blend SrcAlpha OneMinusSrcAlpha
        ZWrite Off
        Cull Off
        Stencil { Ref 2 Comp Always Pass Replace }
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 4.5
            #pragma multi_compile_instancing
            #pragma shader_feature_local _ BONK_FEATURE_A
            #include "UnityCG.cginc"

            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float4 tangent : TANGENT;
                float4 color : COLOR;
                float2 uv : TEXCOORD0;
                float2 uv2 : TEXCOORD1;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                float3 normal : TEXCOORD1;
                float4 color : COLOR;
                nointerpolation uint id : TEXCOORD2;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            UNITY_INSTANCING_BUFFER_START(Props)
                UNITY_DEFINE_INSTANCED_PROP(float4, _Tint)
            UNITY_INSTANCING_BUFFER_END(Props)

            sampler2D _MainTex;
            samplerCUBE _Cube;
            UNITY_DECLARE_TEX2DARRAY(_Array);
            int _Count;
            StructuredBuffer<float4> _Points;
            float4x4 _Extra[4];
            float _Weights[8];

            v2f vert(appdata v, uint vid : SV_VertexID)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_TRANSFER_INSTANCE_ID(v, o);
                float4 p = v.vertex + _Points[vid % 16] * 0.01;
                for (int k = 0; k < 4; k++) p = lerp(p, mul(_Extra[k], p), _Weights[k]);
                o.pos = UnityObjectToClipPos(p);
                o.uv = v.uv + v.uv2;
                o.normal = UnityObjectToWorldNormal(v.normal) + v.tangent.xyz * v.tangent.w;
                o.color = v.color;
                o.id = vid ^ (uint)_Count;
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(i);
                fixed4 c = tex2D(_MainTex, i.uv) * UNITY_ACCESS_INSTANCED_PROP(Props, _Tint) * i.color;
                c.rgb += texCUBE(_Cube, i.normal).rgb * 0.25;
                c.rgb *= UNITY_SAMPLE_TEX2DARRAY(_Array, float3(i.uv, (float)(i.id & 3u))).rgb;
                [loop] for (int k = 0; k < _Count; k++) c.a *= 0.9;
            #if BONK_FEATURE_A
                c.rgb = 1 - c.rgb;
            #endif
                clip(c.a - 0.01);
                return c;
            }
            ENDCG
        }
    }
}
