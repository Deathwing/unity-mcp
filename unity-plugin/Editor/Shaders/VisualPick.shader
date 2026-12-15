Shader "Hidden/UnityMCP/VisualPick"
{
    Properties
    {
        _UnityMCPVisualPickCull ("Cull", Float) = 2
    }
    SubShader
    {
        Pass
        {
            Cull [_UnityMCPVisualPickCull]
            ZWrite On
            ZTest LEqual
            Blend Off

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"

            float _UnityMCPVisualPickId;
            float4x4 _UnityMCPVisualPickView;
            float4x4 _UnityMCPVisualPickProjection;

            struct VertexOutput
            {
                float4 position : SV_POSITION;
                float3 viewPosition : TEXCOORD0;
            };

            VertexOutput vert(float4 vertex : POSITION)
            {
                VertexOutput output;
                float4 view = mul(_UnityMCPVisualPickView, mul(unity_ObjectToWorld, vertex));
                output.position = mul(_UnityMCPVisualPickProjection, view);
                output.viewPosition = view.xyz;
                return output;
            }

            // ID zero is the clear value. The other channels store the
            // interpolated view-space surface, independent of depth-buffer encoding.
            float4 frag(VertexOutput input) : SV_Target
            {
                return float4(_UnityMCPVisualPickId, input.viewPosition);
            }
            ENDCG
        }
    }
    Fallback Off
}
