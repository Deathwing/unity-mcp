Shader "Islands/Cloud veil"{
SubShader {Tags{"Queue"="Transparent+10" "RenderType"="Transparent"} Blend SrcAlpha OneMinusSrcAlpha Cull Off ZWrite Off
Pass{
CGPROGRAM
#pragma vertex vert
#pragma fragment frag
#include "UnityCG.cginc"
float _Veil,_FilmTime;
struct app{float4 vertex:POSITION;float2 uv:TEXCOORD0;};
struct output{float4 pos:SV_POSITION;float2 uv:TEXCOORD0;};
output vert(app v){output o;o.pos=UnityObjectToClipPos(v.vertex);o.uv=v.uv;return o;}
float hash21(float2 p){float3 p3=frac(float3(p.xyx)*.1031);p3+=dot(p3,p3.yzx+33.33);return frac((p3.x+p3.y)*p3.z);}
float n(float2 p){float2 i=floor(p),f=frac(p);f=f*f*(3-2*f);return lerp(lerp(hash21(i),hash21(i+float2(1,0)),f.x),lerp(hash21(i+float2(0,1)),hash21(i+1),f.x),f.y);}
float4 frag(output i):SV_Target{float2 p=(i.uv-.5)*2;float2 uv=p*3+float2(_FilmTime*.13,2);float w=n(uv)*.6+n(uv*2.15)*.29+n(uv*4.3)*.11;float a=smoothstep(.04,.77,(1-dot(p,p))*.74+w-.50);float3 c=lerp(float3(.82,.71,.76),float3(1,.89,.82),w);
#ifndef UNITY_COLORSPACE_GAMMA
c=GammaToLinearSpace(c);
#endif
return float4(c,a*_Veil);}
ENDCG
}
}
}
