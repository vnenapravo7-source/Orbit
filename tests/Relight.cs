using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Diagnostics;

static class RelightTests
{
    static int checks;
    static void Check(bool test,string name)
    {
        if(!test)throw new Exception("Relight: "+name);
        checks++;
    }
    static Bitmap Grey(int w=321,int h=241,int level=118)
    {
        var image=new Bitmap(w,h,PixelFormat.Format32bppArgb);
        using(var g=Graphics.FromImage(image))g.Clear(Color.FromArgb(level,level,level));
        return image;
    }
    static PersonMask Subject(bool full=false,int side=192)
    {
        var mask=new PersonMask(0);
        if(side!=192){mask.HighRes=new byte[side*side];mask.HighSize=side;}
        var p=mask.Matte;
        for(int y=0,k=0;y<side;y++)
            for(int x=0;x<side;x++,k++)
            {
                double u=(x+.5)/side-.5,v=(y+.5)/side-.5;
                p[k]=full || u*u/.097+v*v/.195<=1?(byte)255:(byte)0;
            }
        return mask;
    }
    static readonly RectangleF Box=new RectangleF(.29f,.19f,.42f,.62f);
    static PointF[] Five(float turn=0)
    {
        return new[]{new PointF(.4f,.42f),new PointF(.6f,.42f),
            new PointF(.5f+turn,.51f),new PointF(.44f,.61f),new PointF(.56f,.61f)};
    }
    static float[] Mesh(float shift)
    {
        var mesh=new float[478*3];
        for(int i=0;i<468;i++)
        {
            double t=i*2.39996323,r=Math.Sqrt((i+.5)/468);
            double x=Math.Cos(t)*r,y=Math.Sin(t)*r;
            mesh[i*3]=(float)(.5+.205*x);
            mesh[i*3+1]=(float)(.5+.297*y);
            mesh[i*3+2]=(float)(-.11*Math.Sqrt(1-r*r)+.034*x+shift);
        }
        return mesh;
    }
    static int Channel(Bitmap b,int x,int y){return b.GetPixel(x,y).R;}
    static int[] Read(Bitmap b)
    {
        var data=Pixels.Lock(b,ImageLockMode.ReadOnly);
        try
        {
            var pixels=new int[b.Width*b.Height];
            Pixels.Copy(data,pixels);
            return pixels;
        }
        finally {b.UnlockBits(data);}
    }
    static int Difference(Bitmap a,Bitmap b)
    {
        int changed=0;
        var p=Read(a);var q=Read(b);
        for(int i=0;i<p.Length;i++)if(p[i]!=q[i])changed++;
        return changed;
    }
    static void Geometry()
    {
        var mask=Subject();
        using(var effect=new Relight())
        using(var left=Grey())
        using(var right=Grey())
        using(var top=Grey())
        using(var bottom=Grey())
        {
            effect.Apply(left,mask,RectangleF.Empty,null,-66,0,33,90,0);
            effect.Apply(right,mask,RectangleF.Empty,null,66,0,33,90,0);
            effect.Apply(top,mask,RectangleF.Empty,null,0,-68,37,96,0);
            effect.Apply(bottom,mask,RectangleF.Empty,null,0,68,37,96,0);
            Check(Channel(left,86,120)>Channel(left,234,120)+20,"left-facing surface");
            Check(Channel(right,234,120)>Channel(right,86,120)+20,"right-facing surface");
            Check(Channel(top,160,40)>Channel(top,160,200)+20,"upward normals");
            Check(Channel(bottom,160,200)>Channel(bottom,160,40)+20,"downward normals");
            Check(Channel(left,86,120)>118 && Channel(left,234,120)<118,"light and shadow");
            Check(Channel(right,5,120)==118 && Channel(left,316,5)==118,"unlit background");
            for(int y=10;y<241;y+=14)
                for(int x=8;x<321;x+=19)
                {
                    Color c=left.GetPixel(x,y);
                    Check(c.R==c.G && c.G==c.B,"neutral color");
                    Check(Math.Abs(c.R-Channel(right,320-x,y))<=5,"bilateral symmetry "+x+","+y+" "+c.R+" / "+Channel(right,320-x,y));
                }
            using(var near=Grey())using(var far=Grey())
            {
                var full=Subject(true);
                effect.Apply(near,full,RectangleF.Empty,null,0,0,0,100,0);
                effect.Apply(far,full,RectangleF.Empty,null,0,0,100,100,0);
                Check(Channel(near,160,120)>Channel(near,280,120)+22,"local falloff");
                Check(Channel(far,280,120)>Channel(near,280,120),"far source spreads");
            }
        }
    }
    static void FaceShape()
    {
        using(var effect=new Relight())
        using(var face=Grey())
        using(var turned=Grey())
        using(var plain=Grey())
        using(var mesh=Grey())
        using(var moved=Grey())
        using(var invalid=Grey())
        using(var fallback=Grey())
        {
            var mask=Subject(true);
            effect.Apply(plain,mask,RectangleF.Empty,null,-52,-12,60,95,0);
            effect.Apply(face,mask,Box,Five(),-52,-12,60,95,0);
            effect.Apply(turned,mask,Box,Five(.073f),-52,-12,60,95,0);
            Check(Difference(face,plain)>2500,"five-point face geometry");
            Check(Difference(face,turned)>1050,"turn affects the light");
            effect.Apply(mesh,mask,Box,Five(),-52,-12,60,95,0,Mesh(0));
            effect.Apply(moved,mask,Box,Five(),-52,-12,60,95,0,Mesh(.27f));
            Check(Difference(mesh,face)>3200,"depth changes normals");
            Check(Difference(mesh,moved)<400,"mesh depth offset independence");
            float[] bad=Mesh(0);
            bad[112]=Single.NaN;
            effect.Apply(invalid,mask,Box,Five(),-52,-12,60,95,0,bad);
            Check(Difference(invalid,face)==0,"invalid mesh falls back to face");
            effect.Apply(fallback,null,Box,null,0,0,71,100,0);
            Check(Channel(fallback,159,120)>130 && Channel(fallback,1,1)==118,"face-only fallback");
        }
    }
    static void ColorAndSafety()
    {
        using(var effect=new Relight())
        using(var orig=Grey())using(var warm=Grey())using(var cold=Grey())
        using(var untouched=Grey())using(var reset=Grey())using(var partial=Grey())
        {
            var mask=Subject(true,512);
            effect.Apply(warm,mask,RectangleF.Empty,null,0,0,58,100,100);
            effect.Apply(cold,mask,RectangleF.Empty,null,0,0,58,100,-100);
            Color r=warm.GetPixel(160,120),b=cold.GetPixel(160,120);
            Check(r.R>r.G && r.G>r.B,"warm");
            Check(b.R<b.G && b.G<b.B,"cold");
            Check(r.R-r.B>=14 && b.B-b.R>=14,"temperature range");
            effect.Apply(untouched,mask,Box,Five(),0,0,0,0,100);
            Check(Difference(untouched,orig)==0,"zero power bypass");
            effect.Apply(untouched,null,RectangleF.Empty,null,1,2,3,100,35);
            Check(Difference(untouched,orig)==0,"no target");
            effect.Apply(untouched,new PersonMask(0),Box,Five(),0,0,66,100,20);
            Check(Difference(untouched,orig)==0,"respect empty matte");
            effect.Apply(partial,mask,RectangleF.Empty,null,0,0,58,30,100);
            Check(Channel(partial,160,120)>118 && Channel(partial,160,120)<r.R,"power");
            effect.Dispose();
            effect.Apply(reset,mask,RectangleF.Empty,null,0,0,58,100,100);
            Check(Difference(warm,reset)==0,"session reset");
            Check(Difference(orig,partial)>0,"stable earlier frames");

            using(var tiny=Grey(1,1))
            {
                effect.Apply(tiny,mask,RectangleF.Empty,null,Int32.MinValue,Int32.MaxValue,500,140,-990);
                Check(tiny.GetPixel(0,0).A==255,"tiny frame and clamped settings");
            }
            using(var rotated=Grey(137,317))
            {
                rotated.SetPixel(68,159,Color.FromArgb(98,200,170,160));
                rotated.SetPixel(68,163,Color.FromArgb(0,198,120,31));
                effect.Apply(rotated,mask,Box,Five(),0,0,80,74,57);
                Check(rotated.GetPixel(68,159).A==98,"partial alpha");
                Check(rotated.GetPixel(68,163).ToArgb()==0,"no hidden RGB");
            }
            using(var range=Grey(256,48))
            {
                for(int i=0;i<256;i++)range.SetPixel(i,24,Color.FromArgb(i,i,i));
                effect.Apply(range,mask,RectangleF.Empty,null,0,0,100,100,100);
                for(int i=1;i<255;i++)
                {
                    Color value=range.GetPixel(i,24);
                    Check(value.R>0 && value.R<255 && value.G>0 && value.G<255 &&
                        value.B>0 && value.B<255,"no additional clipping");
                }
            }
            using(var white=Grey(118,105,255))using(var black=Grey(118,105,0))
            {
                effect.Apply(white,mask,Box,Five(),-34,-31,63,100,-50);
                effect.Apply(black,mask,Box,Five(),-34,-31,63,100,50);
                Check(white.GetPixel(59,50).ToArgb()==Color.White.ToArgb(),"protect whites");
                Check(black.GetPixel(59,50).ToArgb()==Color.Black.ToArgb(),"protect blacks");
            }
        }
    }
    static void Edges()
    {
        const int width=805,height=440,side=512;
        var matte=Subject(true,side);
        using(var effect=new Relight())
        using(var source=Grey(width,height))
        {
            for(int y=0;y<side;y++)
                for(int x=0;x<side;x++)
                    if(x>=235+y/7 || x>=167 && x<171 && y>=160 && y<=370)
                        matte.HighRes[y*side+x]=0;
            effect.Apply(source,matte,RectangleF.Empty,null,-8,-24,67,92,38);
            var pixels=Read(source);
            int changed=0,bleed=0;
            for(int y=0,k=0;y<height;y++)
                for(int x=0;x<width;x++,k++)
                {
                    if((pixels[k]&255)==118)continue;
                    int u=(2*x+1)*side/(2*width),v=(2*y+1)*side/(2*height);
                    if(matte.HighRes[v*side+u]==0)bleed++;
                    changed++;
                }
            Check(changed>50000,"foreground illumination");
            Check(bleed==0,"matte background altered at "+bleed+" pixels");
        }
    }
    static void Timing()
    {
        var mesh=Mesh(0);
        var points=Five();
        var a=Subject(false,512);
        var b=Subject(false,512);
        foreach(int width in new[]{1280,1920,2560,3840})
        using(var frame=Grey(width,width*9/16))
        using(var effect=new Relight())
        {
            var times=new double[30];
            foreach(int mode in new[]{0,1,2})
            {
                for(int i=-5;i<times.Length;i++)
                {
                    long start=Stopwatch.GetTimestamp();
                    effect.Apply(frame,mode==0 || i%2==0?a:b,Box,points,-48,-40,47,45,21,mode==2?mesh:null);
                    if(i>=0)times[i]=1000.0*(Stopwatch.GetTimestamp()-start)/Stopwatch.Frequency;
                }
                Array.Sort(times);
                Console.WriteLine("{0}p {1} · median {2:F2} ms · p90 {3:F2} ms",frame.Height,
                    new[]{"reused matte","updated matte","updated matte + mesh"}[mode],times[15],times[26]);
            }
        }
    }
    static void Main(string[] args)
    {
        Geometry();FaceShape();ColorAndSafety();Edges();
        Console.WriteLine("RelightTests OK · "+checks+" checks");
        if(Array.IndexOf(args,"--timing")>=0)Timing();
    }
}
