// Viewer for the two original GLB 2.0 models, using their embedded meshes,
// UVs, JPEG textures, vertex shading, skin weights and named bone pivots.
// The eight distinct poses are rasterized off the UI thread, then reused.
// No WPF scene graph, WebView, external texture or decoder is required.
using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Collections.Generic;
using System.Web.Script.Serialization;
using System.Linq;
using System.Runtime.InteropServices;
using Map = System.Collections.Generic.Dictionary<string, object>;

internal sealed class Model : IDisposable
{
    readonly Bitmap[] poses=new Bitmap[8];
    public readonly double Aspect;
    public Model(byte[] bytes,JavaScriptSerializer json,Func<bool> cancel)
    {
        try{
            var mesh=new Mesh(bytes,json);
            Aspect=mesh.Aspect;
            for(int i=0;i<poses.Length;i++){
                if(cancel())throw new OperationCanceledException();
                poses[i]=mesh.Render(i);
            }
        }catch{Dispose();throw;}
    }
    public Bitmap Frame(bool blink,bool left,bool right){return poses[(blink?1:0)|(left?2:0)|(right?4:0)];}
    public void Dispose(){foreach(var bitmap in poses)if(bitmap!=null)bitmap.Dispose();}

    sealed class Texture
    {
        readonly int w,h;
        readonly int[] texels;
        public Texture(byte[] data,int pos,int size)
        {
            using(var stream=new MemoryStream(data,pos,size,false))
            using(var image=new Bitmap(stream)){
                w=image.Width;h=image.Height;
                if(w>2048 || h>2048 || w<=0 || h<=0)throw new InvalidDataException("Текстура");
                texels=new int[w*h];
                var pixels=image.LockBits(new Rectangle(0,0,w,h),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
                try{for(int j=0;j<h;j++)Marshal.Copy(IntPtr.Add(pixels.Scan0,j*pixels.Stride),texels,j*w,w);}
                finally{image.UnlockBits(pixels);}
            }
        }
        public int Sample(float u,float v,float light)
        {
            int x=Math.Max(0,Math.Min(w-1,(int)(u*w)));
            int y=Math.Max(0,Math.Min(h-1,(int)(v*h)));
            int p=texels[y*w+x];
            int shade=(int)(256*Math.Min(1,Math.Max(0,light)));
            int rb=((p&0xff00ff)*shade>>8)&0xff00ff;
            int g=((p&0xff00)*shade>>8)&0xff00;
            return unchecked((int)0xff000000)|rb|g;
        }
    }
    struct Vertex{
        internal float x,y,z,u,v,shade,arm,fore;
        internal void Transform(Map node)
        {
            if(node.ContainsKey("rotation")){
                float[] q=((object[])node["rotation"]).Select(Convert.ToSingle).ToArray();
                float tx=2*(q[1]*z-q[2]*y),ty=2*(q[2]*x-q[0]*z),tz=2*(q[0]*y-q[1]*x);
                x+=q[3]*tx+q[1]*tz-q[2]*ty;
                y+=q[3]*ty+q[2]*tx-q[0]*tz;
                z+=q[3]*tz+q[0]*ty-q[1]*tx;
            }
            if(node.ContainsKey("translation")){
                object[] p=(object[])node["translation"];
                x+=Convert.ToSingle(p[0]);y+=Convert.ToSingle(p[1]);z+=Convert.ToSingle(p[2]);
            }
        }
        internal void Rotate(float sy,float sz,float angle,float weight)
        {
            float dy=y-sy,dz=z-sz;
            float sin=(float)Math.Sin(angle),cos=(float)Math.Cos(angle);
            y+=weight*((cos-1)*dy-sin*dz);
            z+=weight*(sin*dy+(cos-1)*dz);
        }
    }
    sealed class Part{
        public Texture texture;
        public string name;
        public Vertex[] verts;
        public ushort[] indices;
    }
    sealed class Mesh
    {
        readonly List<Part> parts=new List<Part>();
        readonly byte[] binary;
        readonly int offset,w,h;
        readonly Map data;
        readonly float shoulder,elbow,scale,cx,cy;
        internal double Aspect {get{return (double)h/w;}}
        static Map At(Map map,string name,int i){return (Map)((object[])map[name])[i];}
        static int Value(Map map,string name){return Convert.ToInt32(map[name]);}
        int View(int index,int minimum)
        {
            var view=At(data,"bufferViews",index);
            int start=Value(view,"byteOffset"), length=Value(view,"byteLength");
            if(start<0||length<minimum||(long)offset+start+length>binary.Length)throw new InvalidDataException("Границы GLB");
            return offset+start;
        }
        int Access(int i,int bytes,int component,out int count)
        {
            var attr=At(data,"accessors",i);
            count=Value(attr,"count");
            if(Value(attr,"componentType")!=component || count<1||count>180000)throw new InvalidDataException("Формат GLB");
            return View(Value(attr,"bufferView"),count*bytes);
        }
        float Float(int pos)
        {
            float value=BitConverter.ToSingle(binary,pos);
            if(!(Math.Abs(value)<=100))throw new InvalidDataException("Координата GLB");
            return value;
        }
        internal Mesh(byte[] bytes,JavaScriptSerializer json)
        {
            binary=bytes;
            if(bytes.Length<32 || BitConverter.ToUInt32(bytes,0)!=0x46546c67 || BitConverter.ToUInt32(bytes,4)!=2 ||
                BitConverter.ToUInt32(bytes,8)!=bytes.Length)throw new InvalidDataException("Требуется GLB 2");
            int length=BitConverter.ToInt32(bytes,12);
            if(length<=0||length>500000||length+28>bytes.Length)throw new InvalidDataException("Заголовок GLB");
            data=(Map)json.DeserializeObject(System.Text.Encoding.UTF8.GetString(bytes,20,length));
            offset=28+length;
            var materials=new Texture[3];
            for(int i=0;i<materials.Length;i++){
                var info=At(data,"images",i);
                int view=Value(info,"bufferView");
                int size=Value(At(data,"bufferViews",view),"byteLength");
                materials[i]=new Texture(bytes,View(view,1),size);
            }
            var nodes=(object[])data["nodes"];
            if(nodes.Length!=18)throw new InvalidDataException("Неизвестный скелет Sphynx");
            shoulder=Convert.ToSingle(((object[])((Map)nodes[10])["translation"])[1]);
            elbow=shoulder+Convert.ToSingle(((object[])((Map)nodes[11])["translation"])[1]);
            float x0=100,y0=100,x1=-100,y1=-100;
            for(int i=0;i<nodes.Length;i++){
                var node=(Map)nodes[i];
                if(!node.ContainsKey("mesh"))continue;
                Map primitive=At(At(data,"meshes",Value(node,"mesh")),"primitives",0);
                Map attr=(Map)primitive["attributes"];
                int count,uvCount,indices,shadeCount,weightCount=0;
                int pos=Access(Value(attr,"POSITION"),12,5126,out count);
                int uv=Access(Value(attr,"TEXCOORD_0"),8,5126,out uvCount);
                int idx=Access(Value(primitive,"indices"),2,5123,out indices);
                int color=Access(Value(attr,"COLOR_0"),12,5126,out shadeCount);
                int weights=attr.ContainsKey("WEIGHTS_0")?Access(Value(attr,"WEIGHTS_0"),16,5126,out weightCount):0;
                if(uvCount!=count || shadeCount!=count || count>25000 || indices%3!=0 || (weights>0&&weightCount!=count))
                    throw new InvalidDataException("Сетка GLB");
                var part=new Part{name=(string)node["name"],texture=materials[Value(primitive,"material")],
                    verts=new Vertex[count],indices=new ushort[indices]};
                for(int j=0;j<count;j++,pos+=12,uv+=8,color+=12){
                    var v=new Vertex{x=Float(pos),y=Float(pos+4),z=Float(pos+8),u=Float(uv),v=Float(uv+4),shade=Float(color)};
                    if(weights>0){
                        v.arm=1-Float(weights+j*16);
                        v.fore=Float(weights+j*16+8)+Float(weights+j*16+12);
                    }
                    v.Transform(node);
                    if(i>=3&&i<=7)v.Transform((Map)nodes[2]);
                    x0=Math.Min(x0,v.x);x1=Math.Max(x1,v.x);y0=Math.Min(y0,v.y);y1=Math.Max(y1,v.y);
                    part.verts[j]=v;
                }
                for(int j=0;j<indices;j++,idx+=2){
                    ushort n=BitConverter.ToUInt16(bytes,idx);
                    if(n>=count)throw new InvalidDataException("Индекс GLB");
                    part.indices[j]=n;
                }
                parts.Add(part);
            }
            if(parts.Count!=9 || !(y1>y0&&x1>x0))throw new InvalidDataException("Неизвестная модель");
            cx=(x0+x1)*.5f;cy=(y0+y1)*.5f;
            h=650;w=Math.Max(280,Math.Min(800,(int)Math.Ceiling(h*(x1-x0)/(y1-y0))));
            scale=.91f*Math.Min(w/(x1-x0),h/(y1-y0));
        }
        internal Bitmap Render(int state)
        {
            var colors=new int[w*h];
            var depth=new float[w*h];
            foreach(var part in parts){
                bool lids=part.name=="ClosedLids";
                if((lids && (state&1)==0) || part.name=="Jaw")continue;
                bool tap=part.name=="LeftForeleg"?(state&2)!=0:part.name=="RightForeleg"&&(state&4)!=0;
                Vertex[] verts=(Vertex[])part.verts.Clone();
                for(int i=0;i<verts.Length;i++){
                    var v=verts[i];
                    if(tap){
                        v.Rotate(elbow,.257f,.094f,v.fore);
                        v.Rotate(shoulder,.095f,.074f,v.arm);
                    }
                    v.x=w*.5f+(v.x-cx)*scale;
                    v.y=h*.5f-(v.y-cy)*scale;
                    v.z+=8+(lids?.002f:0);
                    verts[i]=v;
                }
                for(int i=0;i<part.indices.Length;i+=3){
                    Vertex a=verts[part.indices[i]],b=verts[part.indices[i+1]],c=verts[part.indices[i+2]];
                    float dx=b.x-a.x,dy=b.y-a.y,ex=c.x-a.x,ey=c.y-a.y;
                    float det=dx*ey-dy*ex;
                    if(Math.Abs(det)<.00001f)continue;
                    float inv=1/det;
                    int x0=Math.Max(0,(int)Math.Min(a.x,Math.Min(b.x,c.x))),x1=Math.Min(w-1,(int)Math.Max(a.x,Math.Max(b.x,c.x)));
                    int y0=Math.Max(0,(int)Math.Min(a.y,Math.Min(b.y,c.y))),y1=Math.Min(h-1,(int)Math.Max(a.y,Math.Max(b.y,c.y)));
                    for(int y=y0;y<=y1;y++)for(int x=x0;x<=x1;x++){
                        float px=x+.5f-a.x,py=y+.5f-a.y;
                        float j=(px*ey-py*ex)*inv,k=(dx*py-dy*px)*inv,l=1-j-k;
                        if(j<-.00001f||k<-.00001f||l<-.00001f)continue;
                        int off=y*w+x;
                        float z=l*a.z+j*b.z+k*c.z;
                        if(z<depth[off])continue;
                        depth[off]=z;
                        colors[off]=part.texture.Sample(l*a.u+j*b.u+k*c.u,l*a.v+j*b.v+k*c.v,l*a.shade+j*b.shade+k*c.shade);
                    }
                }
            }
            if(colors.Count(c=>c!=0)<w*h/20)throw new InvalidDataException("Пустой кадр GLB");
            var bitmap=new Bitmap(w,h,PixelFormat.Format32bppPArgb);
            var bits=bitmap.LockBits(new Rectangle(0,0,w,h),ImageLockMode.WriteOnly,bitmap.PixelFormat);
            try{Marshal.Copy(colors,0,bits.Scan0,colors.Length);}
            finally{bitmap.UnlockBits(bits);}
            return bitmap;
        }
    }
}
