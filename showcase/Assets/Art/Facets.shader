Shader "Islands/Enamel" {
SubShader { Tags { "RenderType"="Opaque" }
Pass {
Tags {"LightMode"="ForwardBase"}
Cull Off
CGPROGRAM
#pragma vertex vert
#pragma fragment frag
#pragma multi_compile_fwdbase
#pragma multi_compile_fog
#include "UnityCG.cginc"
#include "AutoLight.cginc"
struct app { float4 vertex : POSITION; float3 normal:NORMAL; float4 color:COLOR; };
struct outp {float4 pos:SV_POSITION; float3 n:TEXCOORD0; float3 w:TEXCOORD1; float4 c:COLOR; SHADOW_COORDS(2)};
outp vert(app v){outp o;o.pos=UnityObjectToClipPos(v.vertex);o.w=mul(unity_ObjectToWorld,v.vertex).xyz;o.n=UnityObjectToWorldNormal(v.normal);o.c=v.color;TRANSFER_SHADOW(o);return o;}
float4 frag(outp i):SV_Target {
 float3 n=normalize(i.n); float3 light=normalize(float3(-.72,.80,-.41));
 float diffuse=saturate(dot(n,light));float shadow=SHADOW_ATTENUATION(i);
 float3 tint=float3(.43,.51,.65)+max(n.y,0)*float3(.12,.13,.14)+diffuse*(.45+.55*shadow)*float3(.62,.54,.38);
 float3 c=lerp(i.c.rgb*tint,i.c.rgb,1-i.c.a);
 float3 eye=normalize(_WorldSpaceCameraPos-i.w);float rim=pow(1-saturate(dot(n,eye)),4)*saturate(dot(n,normalize(float3(-.8,.4,.7))));
 c+=rim*float3(.076,.040,.021)*i.c.a;
 float d=distance(i.w,_WorldSpaceCameraPos);
 c=lerp(c,float3(.72,.58,.67),saturate((d-40)*.0039)+saturate((-i.w.y-6)*.024));
 #if defined(FOG_EXP2)
 c=lerp(c,c*float3(.63,.77,.94),i.c.a);
 #endif
 #ifndef UNITY_COLORSPACE_GAMMA
 c=GammaToLinearSpace(c);
 #endif
 #if defined(FOG_EXP2)
 UNITY_CALC_FOG_FACTOR_RAW(d);
 c=lerp(unity_FogColor.rgb,c,saturate(unityFogFactor));
 #endif
 return float4(c,1);
}
ENDCG
}
UsePass "Legacy Shaders/VertexLit/SHADOWCASTER"
}
}
