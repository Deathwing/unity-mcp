using System.Collections.Generic;
using UnityEngine;

public partial class IslandFilm
{
    class Islet
    {
        public Transform root;
        public float rx,rz,seed;
        public float Y(float x,float z) => .32f+.27f*Mathf.Sin(x*.28f+seed)+.16f*Mathf.Cos(z*.55f+seed)+.12f*Mathf.Sin(x*.45f+z*.31f);
        public Vector3 At(float x,float z,float h=0)=>V(x,Y(x,z)+h,z);
    }
    class Growth {public Transform tr;public Vector3 at,scale;public float delay,start;public bool island;}
    static List<Growth> growth=new List<Growth>();
    static void Grow(Transform t,float delay,float start,bool island=false)=>growth.Add(new Growth{tr=t,at=t.localPosition,scale=t.localScale,delay=delay,start=start,island=island});
    static Islet Land(string name,Vector3 position,float rx,float rz,float depth,float delay,bool tall=false){
        var land=new Islet{root=Group(name,position).transform,rx=rx,rz=rz,seed=R(-2,2)};
        var top=new Surface();var rock=new Surface();int sides=26;var topRing=new Vector3[sides];
        var rings=new Vector3[5,sides];var rim=new Vector3[7,sides];var wobble=new float[sides];
        for(int i=0;i<sides;i++)wobble[i]=R(.90f,1.08f);
        for(int j=0;j<5;j++)for(int i=0;i<sides;i++){
            float a=Mathf.PI*2*i/sides+(j%2)*.036f;float r=(j+1)*.20f*wobble[i];
            var xy=Ring(a,rx*r,rz*r,0);rings[j,i]=land.At(xy.x,xy.z);
            if(j==4)topRing[i]=rings[j,i];
        }
        for(int j=0;j<5;j++)for(int i=0;i<sides;i++){
            int k=(i+1)%sides;Color c=Color.Lerp(moss,grass,R(0,1));c=Tone(c,R(.96f,1.05f));
            if(j==0)top.T(land.At(0,0),rings[j,k],rings[j,i],c);
            else {top.T(rings[j-1,i],rings[j,k],rings[j,i],c);top.T(rings[j-1,i],rings[j-1,k],rings[j,k],Tone(c,R(.98f,1.04f)));}
        }
        var ground=top.Bake("Heather plateau",land.root);ground.layer=8;ground.AddComponent<MeshCollider>().sharedMesh=ground.GetComponent<MeshFilter>().sharedMesh;
        for(int i=0;i<sides;i++){
            var edge=topRing[i];
            for(int j=0;j<7;j++){
                float[] widths={1,1.007f,1.018f,1.015f,.86f,.60f,.27f};float[] heights={0,.035f,.055f,.16f,.44f,.71f,.94f};
                float w=widths[j]*(j>3?R(.89f,1.12f):1);
                rim[j,i]=V(edge.x*w+(j>3?(j-3)*.35f:0),edge.y-depth*heights[j]*(j>2?R(.89f,1.11f):1),edge.z*w);
            }
        }
        Color[] bands={mossLight,soil,shale,slate,basalt,C("383F57")};
        for(int j=0;j<6;j++)for(int i=0;i<sides;i++){
            int k=(i+1)%sides;var c=Tone(bands[j],R(.86f,1.13f));
            rock.T(rim[j+1,i],rim[j,i],rim[j,k],c);rock.T(rim[j+1,i],rim[j,k],rim[j+1,k],Tone(c,R(.84f,1.13f)));
            if(j==5)rock.T(rim[6,i],rim[6,k],V(1.7f,-depth*1.12f,.4f),Tone(c,.92f));
        }
        // Outcrops have split vertical faces and a contrasting weathered cap.
        for(int i=0;i<sides*2;i++){
            float a=i*Mathf.PI/sides+R(-.024f,.024f);
            var e=Ring(a,rx*R(.88f,1),rz*R(.88f,1),0);
            float radius=R(.28f,.82f)*Mathf.Min(rx/7,1.55f);
            float h=R(.24f,.77f)*depth;
            var p=V(e.x,land.Y(e.x,e.z)-R(.26f,1.8f),e.z);
            rock.Rod(p-Vector3.up*h,p,radius*.65f,radius,5,Tone(slate,R(.80f,1.08f)),a);
            rock.Rod(p-Vector3.up*(h+radius*2.7f),p-Vector3.up*h,0,radius*.65f,5,basalt,a);
            rock.Drum(p,radius*.34f,radius,radius*.67f,5,Tone(shale,R(.88f,1.1f)),a);
        }
        rock.Bake("Fractured basalt and copper seam",land.root);
        Grow(land.root,delay,tall?.42f:.035f,true);return land;
    }
    static void Tree(Islet land,float x,float z,float h,float delay){
        var s=new Surface();float a=R(0,6);float width=R(.20f,.30f)*h;
        s.Drum(Vector3.zero,h*.89f,h*.052f,h*.024f,5,C("785D4D"),a);
        Color baseColor=Color.Lerp(deep,fern,R(0,1));
        for(int l=0;l<4;l++){
            float y=h*(.19f+l*.162f);float w=width*(1-l*.19f);
            var top=V(Mathf.Sin(a+l)*.035f*h,y+h*(.37f-l*.018f),0);
            for(int j=0;j<7;j++){
                float a0=a+j*Mathf.PI*2/7+l*.22f,a1=a+(j+1)*Mathf.PI*2/7+l*.22f;
                var e0=Ring(a0,w,w,y+Mathf.Sin(a0*3)*.025f*h);var e1=Ring(a1,w,w,y+Mathf.Sin(a1*3)*.025f*h);
                var notch=Ring((a0+a1)*.5f,w*.76f,w*.76f,y+.05f*h);
                var col=Tone(Color.Lerp(baseColor,fern,l*.12f),R(.88f,1.09f));
                s.T(e0,top,notch,col);s.T(notch,top,e1,Tone(col,1.05f));s.T(e0,notch,V(0,y+.045f*h,0),Tone(col,.65f));s.T(notch,e1,V(0,y+.045f*h,0),Tone(col,.65f));
            }
        }
        var g=s.Bake("Alpine fir",land.root);g.transform.localPosition=land.At(x,z,-.08f);Grow(g.transform,delay,0);
    }
    static void Meadow(Islet land,int count,bool isMain=false){
        var s=new Surface();
        for(int i=0;i<count;i++){
            var a=R(0,6.284f);float r=Mathf.Sqrt(R(0,.84f));float x=Mathf.Cos(a)*land.rx*r,z=Mathf.Sin(a)*land.rz*r;
            if(isMain&&(Mathf.Abs(z-PathZ(x))<1.6f || (z<4.2f&&x>-.5&&x<6) || (x>6&&z>-.5f)))continue;
            if(!isMain&&Mathf.Abs(z)<1.5f&&Mathf.Abs(x)<4)continue;
            if(i%4==0){
                Tree(land,x,z,R(1.5f,4.6f)*(isMain?1:.86f),R(.12f,.62f));continue;
            }
            var p=land.At(x,z,-.03f);
            if(i%5==1){
                var rad=R(.19f,.65f);var c=Tone(shale,R(.92f,1.24f));
                s.Rod(p,p+V(.09f,rad*.58f,.05f),rad,rad*.76f,6,c,a);s.Drum(p+V(.09f,rad*.58f,.05f),rad*.34f,rad*.76f,rad*.35f,6,c,a);
            }
            else {
                for(int k=0;k<6;k++){
                    var d=Ring(a+k,1,1,0);var q=p+d*.14f;float high=R(.15f,.47f);
                    s.T(q+V(-.055f,0,.032f),q+d*.16f+Vector3.up*high,q+V(.055f,0,-.032f),Color.Lerp(mossLight,fern,R(0,1)));
                    if(i%6==0)s.Drum(q+d*.16f+Vector3.up*high,.045f,.058f,.036f,5,i%2==0?gold:bone);
                }
            }
        }
        s.Bake("Tussocks and mineral outcrops",land.root);
    }
    static float PathZ(float x)=>-3.85f+.93f*Mathf.Sin(x*.35f)+x*.205f;
}
