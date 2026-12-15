Shader "Islands/Alpenglow" {
Properties { _Squall ("Squall", Range(0, 1)) = 0 }
SubShader {Tags {"Queue"="Background" "RenderType"="Background" "PreviewType"="Skybox"} Cull Off ZWrite Off
Pass {
CGPROGRAM
#pragma vertex vert
#pragma fragment frag
#include "UnityCG.cginc"
float _FilmTime;
float _Squall;
struct app {float4 vertex:POSITION;};
struct output {float4 pos:SV_POSITION; float3 ray:TEXCOORD0;};
output vert(app v){output o;o.pos=UnityObjectToClipPos(v.vertex);o.ray=v.vertex.xyz;return o;}
float hash21(float2 p){float3 p3=frac(float3(p.xyx)*.1031);p3+=dot(p3,p3.yzx+33.33);return frac((p3.x+p3.y)*p3.z);}
float noise(float2 p){float2 i=floor(p),f=frac(p);f=f*f*(3-2*f);return lerp(lerp(hash21(i),hash21(i+float2(1,0)),f.x),lerp(hash21(i+float2(0,1)),hash21(i+1),f.x),f.y);}
float fbm(float2 p){float n=noise(p)*.54;p=float2(p.x*1.7-p.y,p.y*1.7+p.x)+13;n+=noise(p)*.26;p=p*2.08+31;n+=noise(p)*.13;p=p*2.14;n+=noise(p)*.07;return n;}
float3 cloud(float3 c,float3 rd,float h,float freq,float offset,float weight){
 float t=(h-_WorldSpaceCameraPos.y)/min(-.0001,rd.y);float2 p=(_WorldSpaceCameraPos.xz+t*rd.xz)*freq+float2(offset+_FilmTime*.006,offset*2);
 float den=fbm(p);float base=smoothstep(.33,.64,den);
 float3 ink=lerp(float3(.64,.57,.72),float3(.88,.76,.76),saturate(den*1.55-.22));
 float3 col=lerp(ink,float3(1,.87,.76),smoothstep(.41,.70,den));
 col+=float3(.14,.08,.04)*(fbm(p-float2(.20,.11))-den);
 return lerp(c,col,base*weight*smoothstep(-.012,-.14,rd.y));
}
float4 frag(output i):SV_Target{
 float3 rd=normalize(i.ray);float y=rd.y;
 float3 c=lerp(float3(1,.77,.62),float3(.95,.60,.59),smoothstep(-.05,.14,y));
 c=lerp(c,float3(.48,.49,.68),smoothstep(.09,.43,y));
 c=lerp(c,float3(.20,.31,.52),smoothstep(.39,.85,y));
 float2 cirrus=rd.xz/max(y+.12,.035)*float2(2.2,5);
 float wisps=fbm(cirrus*1.4+float2(1+_FilmTime*.005,4));c=lerp(c,float3(1,.81,.72),smoothstep(.51,.76,wisps)*smoothstep(.01,.13,y)*.56);
 float3 sun=normalize(float3(-.48,.126,.87));float d=length(rd-sun);
 c+=float3(.16,.055,.013)*exp(-d*6);c=lerp(c,float3(1,.92,.75),smoothstep(.052,.049,d)*.98);
 float a=atan2(rd.x,rd.z);float mountain=-.038+.026*noise(float2(a*22,2))+.029*noise(float2(a*11,5))+.014*noise(float2(a*78,2));
 c=lerp(c,float3(.81,.64,.71),smoothstep(mountain+.001,mountain-.002,y)*.80);
 float mountain2=-.070+.036*noise(float2(a*18,23))+.023*noise(float2(a*41,12));
 c=lerp(c,float3(.73,.61,.72),smoothstep(mountain2+.001,mountain2-.002,y)*.85);
 c=lerp(c,float3(.77,.69,.79),smoothstep(-.04,-.2,y));
 c=cloud(c,rd,-30,.035,3,.94);c=cloud(c,rd,-17,.048,16,.91); c=cloud(c,rd,-10,.055,7,.80);
 if (_Squall > 0) {
   float value = saturate((dot(c,float3(.26,.55,.19))-.48)*2.1);
   float3 storm = lerp(float3(.08,.14,.24),float3(.46,.61,.72),value);
   storm += float3(.19,.12,.08)*exp(-abs(y+.01)*14);
   c=lerp(c,storm,_Squall);
 }
 #ifndef UNITY_COLORSPACE_GAMMA
 c=GammaToLinearSpace(c);
 #endif
 return float4(c,1);
}
ENDCG
}
}
}
