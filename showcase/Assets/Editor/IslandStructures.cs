using UnityEngine;

public partial class IslandFilm
{
    static Transform gate,beacon;
    static Vector3 Arc(float angle,float r,float z)=>V(Mathf.Sin(angle)*r,Mathf.Cos(angle)*r,z);
    static void Housing(Surface s,float a,float b,float ri,float ro,float thickness,Color c,float z=0){
        var v0=Arc(a,ri,z-thickness*.5f);var v1=Arc(b,ri,z-thickness*.5f);var v2=Arc(b,ro,z-thickness*.5f);var v3=Arc(a,ro,z-thickness*.5f);
        var d=Vector3.forward*thickness;
        s.Q(v0,v1,v2,v3,c);s.Q(v3+d,v2+d,v1+d,v0+d,c);s.Q(v3,v2,v2+d,v3+d,c);s.Q(v0+d,v1+d,v1,v0,c);s.Q(v0,v3,v3+d,v0+d,c);s.Q(v1+d,v2+d,v2,v1,c);
    }
    static void Portal(Islet land){
        var basePos=land.At(2.6f,.2f);var pedestal=new Surface();
        pedestal.Drum(basePos-V(0,.15f,0),.32f,4.35f,4.33f,16,slate);
        pedestal.Drum(basePos+Vector3.up*.17f,.18f,4.03f,3.98f,16,bone);
        pedestal.Drum(basePos+Vector3.up*.35f,.13f,3.79f,3.78f,16,C("A19986"));
        pedestal.Bake("Sixteen-sided plaza",land.root);
        gate=Group("Magnetosphere gate",basePos+V(0,3.92f,0),land.root).transform;gate.localRotation=Quaternion.Euler(0,24,0);
        var s=new Surface();
        for(int i=0;i<32;i++){
            float a=i*Mathf.PI/16,b=(i+1)*Mathf.PI/16;
            Housing(s,a,b,2.50f,3.72f,.60f,iron);
            Housing(s,a+.009f,b-.009f,2.91f,i%4==0?3.77f:3.64f,.82f,i%8==0?coral:(i%4==0?bone:C("9CA6A0")));
            Housing(s,a+.006f,b-.006f,2.56f,2.78f,.79f,C("538487"));
            Housing(s,a+.012f,b-.012f,2.53f,2.60f,.84f,light);
            Housing(s,a+.029f,b-.029f,2.76f,2.81f,.86f,aqua);
            Housing(s,a+.030f,b-.030f,3.30f,3.34f,.85f,C("627578"));
            if(i%2==0){
                Housing(s,a+.047f,a+.070f,3.39f,3.58f,.87f,gold);
                Housing(s,a+.083f,a+.099f,3.40f,3.51f,.87f,iron);
            }
            if(i%8<6 && i%8>1) Housing(s,a,b,3.91f,3.96f,.20f,copper,.10f);
        }
        for(int side=-1;side<=1;side+=2){
            s.Beam(V(side*3.39f,-3.39f,-.2f),V(side*2.83f,-1.7f,0),.54f,.85f,bone);
            s.Box(V(side*3.35f,-3.38f,0),V(1.0f,.26f,1.34f),iron);
            s.Box(V(side*3.36f,-3.25f,-.51f),V(.42f,.09f,.25f),gold);
        }
        s.Bake("Segmented ceramic and copper afocal ring",gate);
        var quad=GameObject.CreatePrimitive(PrimitiveType.Quad);quad.name="Polarized gate membrane";quad.transform.SetParent(gate,false);
        quad.transform.localScale=V(5.14f,5.14f,1);
        quad.GetComponent<MeshRenderer>().sharedMaterial=new Material(Shader.Find("Islands/Aperture"));
    }
    static void Tower(Islet land){
        var root=Group("Astronomical relay station",land.At(8.7f,3.2f),land.root).transform;
        var s=new Surface();Vector3 p=Vector3.zero;
        s.Drum(p-V(0,.18f,0),.38f,2.77f,2.59f,12,slate);
        s.Drum(V(0,.20f,0),.43f,2.37f,2.23f,12,bone);
        s.Drum(V(0,.63f,0),5.83f,1.69f,1.19f,12,bone);
        s.Drum(V(0,1.12f,0),.21f,1.77f,1.73f,12,coral);
        s.Drum(V(0,4.98f,0),.30f,1.39f,1.37f,12,copper);
        s.Drum(V(0,5.75f,0),.62f,1.37f,2.18f,12,iron);
        s.Drum(V(0,6.37f,0),.16f,2.27f,2.21f,12,bone);
        s.Drum(V(0,6.53f,0),.87f,1.87f,1.78f,12,C("39727A"));
        s.Drum(V(0,7.40f,0),.20f,2.08f,1.95f,12,bone);
        // Long fins keep the observatory legible at the wide camera distance.
        for(int k=0;k<8;k++){
            float a=k*Mathf.PI/4;
            s.Beam(Ring(a,2.04f,2.04f,.47f),Ring(a,1.35f,1.35f,5.48f),.22f,.28f,snow);
            s.Beam(Ring(a,1.85f,1.85f,6.48f),Ring(a,1.78f,1.78f,7.43f),.10f,.12f,gold);
            for(int j=0;j<3;j++)
                s.Beam(Ring(a+.12f,1.68f-.09f*j,1.68f-.09f*j,2.10f+j*.97f),Ring(a+.12f,1.64f-.09f*j,1.64f-.09f*j,2.61f+j*.97f),.26f,.13f,iron);
        }
        for(int j=0;j<5;j++){
            float a=Mathf.PI*.5f*j/5,b=Mathf.PI*.5f*(j+1)/5;
            float y=7.6f+1.53f*Mathf.Sin(a),h=1.53f*(Mathf.Sin(b)-Mathf.Sin(a));
            s.Drum(V(0,y,0),h,1.83f*Mathf.Cos(a),1.83f*Mathf.Cos(b),16,j%2==0?bone:snow);
            for(int i=0;i<4;i++){float ang=.23f+i*Mathf.PI/2;s.Rod(Ring(ang,1.84f*Mathf.Cos(a),1.84f*Mathf.Cos(a),y),Ring(ang,1.84f*Mathf.Cos(b),1.84f*Mathf.Cos(b),y+h),.033f,.033f,5,copper);}
        }
        s.Drum(V(0,9.12f,0),1.68f,.052f,.023f,6,iron);s.Drum(V(0,10.72f,0),.15f,.105f,.02f,8,light);
        s.Bake("Ivory relay with copper roof and ribbon windows",root);
        Grow(root,.27f,.08f);
    }
    static void Causeway(Islet land){
        var s=new Surface();int n=61;
        for(int i=0;i<n;i++){
            float x=-13.6f+i*.29f,x1=x+.30f;float z=PathZ(x),z1=PathZ(x1);
            var col=i%5==1?C("BBAB84"):C("C7B894");
            var a=land.At(x,z-.79f,.13f);var b=land.At(x,z+.79f,.13f);
            var c=land.At(x1,z1+.79f,.13f);var d=land.At(x1,z1-.79f,.13f);
            s.Q(a,b,c,d,Tone(col,R(.96f,1.04f)));
            if(i%4==0)s.Beam(a+V(0,.035f,.09f),b+V(0,.035f,-.09f),.07f,.06f,C("AB997C"));
            if(i%3==0){s.Rod(a-V(0,.03f,0),a+V(.02f,.11f,.03f),.18f,.15f,5,shale);s.Rod(b,b+V(0,.09f,0),.15f,.13f,5,shale);}
            if(i%10==0) Lamp(s,b+V(0,0,.32f),.85f);
        }
        s.Bake("Sandstone causeway",land.root);
    }
    static void Lamp(Surface s,Vector3 p,float h){
        s.Drum(p,h*.12f,.18f,.16f,6,slate);
        s.Drum(p+V(0,h*.12f,0),h*.68f,.079f,.067f,5,iron);
        s.Drum(p+V(0,h*.8f,0),h*.22f,.125f,.11f,6,light);
        s.Drum(p+V(0,h*1.02f,0),h*.08f,.15f,.08f,6,copper);
    }
    static Vector3 BridgeAt(float t){
        return Vector3.Lerp(V(-23,1.15f,-11.6f),V(-10.2f,.94f,-6.27f),t)-V(0,Mathf.Sin(t*Mathf.PI)*.74f,0);
    }
    static void Suspension(){
        var s=new Surface();var d=(BridgeAt(1)-BridgeAt(0)).normalized;
        var across=Vector3.Cross(d,Vector3.up).normalized;
        for(int i=0;i<39;i++){
            float t=i/38f;var p=BridgeAt(t);
            s.Beam(p-across*.94f,p+across*.94f,.304f,.124f,i%4==0?C("C99A72"):C("AD805F"));
            for(int j=-1;j<=1;j+=2){
                var edge=p+across*.89f*j;
                if(i==0||i==38||i==5||i==33){
                    s.Drum(edge-V(0,.21f,0),2.02f,.13f,.106f,6,coral);s.Drum(edge+V(0,1.8f,0),.10f,.14f,.10f,6,bone);
                }
                if(i%3==0)s.Rod(edge,edge+V(0,1.12f+.48f*Mathf.Pow(t*2-1,2),0),.034f,.031f,5,iron);
                if(i<38){
                    var q=BridgeAt((i+1)/38f)+across*.89f*j;var a=V(0,1.12f+.48f*Mathf.Pow(t*2-1,2),0);var b=V(0,1.12f+.48f*Mathf.Pow((i+1)/38f*2-1,2),0);
                    s.Rod(edge+a,q+b,.052f,.052f,5,gold);s.Rod(edge+a*.52f,q+b*.52f,.026f,.026f,4,copper);
                    s.Beam(edge-V(0,.12f,0),q-V(0,.12f,0),.13f,.20f,iron);
                }
            }
        }
        var g=s.Bake("Copper suspension footbridge");Grow(g.transform,.25f,.01f);
    }
}
