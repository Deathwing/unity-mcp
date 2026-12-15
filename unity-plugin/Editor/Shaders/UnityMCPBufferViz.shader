// UnityMCP buffer visualization — used by capture_buffers.
//
// Drawn per renderer through CommandBuffer.DrawRenderer + Graphics.ExecuteCommandBuffer
// (outside any render pipeline's frame loop), so the same plain-CG pass works under
// Built-in, URP and HDRP. View/projection come from globals set by the tool
// (_UMCP_View = camera.worldToCameraMatrix, _UMCP_Proj = GPU projection for a
// render texture); only the per-draw object matrices come from the engine.
//
// _Mode 0: depth   → r = linear eye depth (world units), g = distance to the eye
// _Mode 1: normals → rgb = view-space normal * 0.5 + 0.5 (facing the camera)
// _Mode 2: normals → rgb = world-space normal * 0.5 + 0.5 (facing the camera)
// alpha is 1 wherever geometry was drawn; the target is cleared to alpha 0.
Shader "Hidden/UnityMCP/BufferViz"
{
    Properties
    {
        _Mode ("Mode", Float) = 0
    }
    SubShader
    {
        Tags { "RenderType" = "Opaque" }
        Pass
        {
            ZWrite On
            ZTest LEqual
            Cull Off

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"

            float4x4 _UMCP_View;
            float4x4 _UMCP_Proj;
            float _Mode;

            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float3 viewPos : TEXCOORD0;
                float3 viewNormal : TEXCOORD1;
                float3 worldNormal : TEXCOORD2;
            };

            v2f vert(appdata v)
            {
                v2f o;
                float4 world = mul(unity_ObjectToWorld, float4(v.vertex.xyz, 1.0));
                float4 view = mul(_UMCP_View, world);
                o.pos = mul(_UMCP_Proj, view);
                o.viewPos = view.xyz;
                float3 wn = normalize(mul(v.normal, (float3x3)unity_WorldToObject));
                o.worldNormal = wn;
                o.viewNormal = mul((float3x3)_UMCP_View, wn);
                return o;
            }

            float4 frag(v2f i) : SV_Target
            {
                if (_Mode < 0.5)
                    return float4(-i.viewPos.z, length(i.viewPos), 0.0, 1.0);

                float3 vn = normalize(i.viewNormal);
                // Flip back faces toward the eye (Cull Off; winding-independent).
                float s = dot(vn, -i.viewPos) < 0.0 ? -1.0 : 1.0;
                float3 n = (_Mode < 1.5 ? vn : normalize(i.worldNormal)) * s;
                return float4(n * 0.5 + 0.5, 1.0);
            }
            ENDCG
        }
    }
    Fallback Off
}
