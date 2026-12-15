Shader "Islands/Aperture" {
SubShader {Tags {"RenderType"="Opaque" "Queue"="Geometry+10"} Cull Off
Pass {
CGPROGRAM
#pragma vertex vert
#pragma fragment frag
#include "UnityCG.cginc"
float _FilmTime,_Opening;
struct app {float4 vertex:POSITION;float2 uv:TEXCOORD0;};
struct output {float4 pos:SV_POSITION;float2 uv:TEXCOORD0;};
output vert(app v){output o;o.pos=UnityObjectToClipPos(v.vertex);o.uv=v.uv*2-1;return o;}
float4 frag(output i):SV_Target{
 float2 p=i.uv;float r=length(p);clip(1-r);clip(_Opening-r+.007);
 float a=atan2(p.y,p.x);float t=_FilmTime;
 float w=sin(a*4-r*4+t*.6)+.5*sin(a*7+r*10-t*.3);
 float blade=smoothstep(.35,.9,sin(r*32+w*1.6-t*1.9));float gleam=pow(saturate(1-abs(sin(r*35+sin(a*5)*1.8-t*2))),9);
 float3 c=lerp(float3(.057,.18,.27),float3(.12,.58,.67),.4+.50*(p.y*.5+.5)+.1*sin(w));
 c=lerp(c,float3(.21,.80,.80),blade*.39);c+=gleam*float3(.05,.13,.14);
 float core=exp(-r*4);c=lerp(c,float3(.92,.98,.85),core*.91);
 float ring=max(smoothstep(.86,1,r),smoothstep(.050,.002,abs(r-_Opening)));c=lerp(c,float3(.71,1,.94),ring*.94);
 #ifndef UNITY_COLORSPACE_GAMMA
 c=GammaToLinearSpace(c);
 #endif
 return float4(c,1);
}
ENDCG
}
}
}
