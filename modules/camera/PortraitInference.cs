using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;

// The worker receives a bounded copy, never a camera sample or a Bitmap
// whose lifetime is controlled by the live capture thread.
sealed class PortraitImage
{
    internal int Width, Height, Epoch;
    internal long Time;
    internal bool Paired;
    int[] pixels,columns,mattePixels,depthPixels;
    Size matteSize;
    internal BackgroundMotion.Reference Reference;

    unsafe void Copy(BitmapData bits,int width,int height,ref int[] plane,bool smooth=false)
    {
        int w=bits.Width,h=bits.Height;
        int taps=smooth?BackgroundGuide.Footprint(w,h,width,height):1;
        if(plane==null || plane.Length<width*height)plane=new int[width*height];
        if(columns==null || columns.Length<width)columns=new int[width];
        for(int x=0;x<width;x++)columns[x]=(2*x+1)*w/(2*width);
        for(int y=0,dst=0;y<height;y++)
        {
            int row=(2*y+1)*h/(2*height);
            int* line=(int*)((byte*)bits.Scan0+row*bits.Stride);
            for(int x=0;x<width;x++)
            {
                if(taps>1)
                {
                    int center=line[columns[x]];
                    int mean=BackgroundGuide.Average((uint*)(line+columns[x]),bits.Stride/4,taps);
                    if(((uint)center>>24)==0)center=0;
                    // Preserve fine strands in the higher-resolution networks:
                    // 3/4 centre sample and 1/4 local mean, without lane carry.
                    int half=(mean&center)+(((mean^center)&0xfefefe)>>1);
                    plane[dst++]=(half&center)+(((half^center)&0xfefefe)>>1);
                    continue;
                }
                int p=line[columns[x]];
                // A PNG may contain hidden RGB under fully transparent pixels.
                plane[dst++]=((uint)p>>24)==0?0:p;
            }
        }
    }

    internal void Capture(Bitmap frame,int limit,bool matte=false,bool depth=false)
    {
        if(limit<1 || limit>640)throw new ArgumentOutOfRangeException("limit");
        int w=frame.Width,h=frame.Height;
        double scale=(double)limit/Math.Max(w,h);
        Width=Math.Max(1,(int)Math.Round(w*scale)); Height=Math.Max(1,(int)Math.Round(h*scale));
        double steps=16.0/Math.Max(w,h);
        matteSize=new Size(Math.Max(2,(int)Math.Round(w*steps))*32,
                           Math.Max(2,(int)Math.Round(h*steps))*32);
        var bits=Pixels.Lock(frame,ImageLockMode.ReadOnly);
        try
        {
            // Read each requested grid once from the same locked exposure.
            // In particular switching on a 640 px face detector must not
            // resample the 512 px hair mask or the 256 px depth input.
            if(limit==640 || !matte && !depth)Copy(bits,Width,Height,ref pixels);
            else pixels=null;
            if(matte)
            {
                if(Reference==null)Reference=new BackgroundMotion.Reference(bits);
                else Reference.Refresh(bits);
                Copy(bits,matteSize.Width,matteSize.Height,ref mattePixels,true);
            }
            else {mattePixels=null;Reference=null;}
            if(depth)
            {
                if(depthPixels==null)depthPixels=new int[256*256];
                System.Threading.Tasks.Parallel.For(0,256,Pixels.Options,delegate(int y){
                    int top=h<256?(2*y+1)*h/512:y*h/256;
                    int bottom=h<256?top+1:(y+1)*h/256;
                    for(int x=0;x<256;x++)
                    {
                        int left=w<256?(2*x+1)*w/512:x*w/256;
                        int right=w<256?left+1:(x+1)*w/256;
                        depthPixels[y*256+x]=(int)PortraitEffects.Average(bits,left,top,right,bottom);
                    }
                });
            }
            else depthPixels=null;
        }
        finally {frame.UnlockBits(bits);}
    }
    // YuNet expects BGR pixels in [0,255] and a square image with the face
    // geometry preserved. In particular do not stretch a wide webcam frame.
    internal void FaceInput(float[] dst)
    {
        const int area=640*640;
        if(dst.Length!=area*3 || Math.Max(Width,Height)!=640)throw new ArgumentException("Размер входа YuNet.");
        if(Width!=Height)Array.Clear(dst,0,dst.Length);
        int start=(640-Width)/2+640*((640-Height)/2);
        for(int y=0,i=0;y<Height;y++)
        {
            int p=start+y*640;
            for(int x=0;x<Width;x++,p++)
            {
                int c=pixels[i++];
                dst[p]=c&255;dst[p+area]=(c>>8)&255;dst[p+2*area]=(c>>16)&255;
            }
        }
    }
    // MODNet accepts sizes divisible by 32. Keep the original aspect ratio
    // as close as possible instead of feeding a distorted square portrait.
    internal Size MatteSize()
    {
        return matteSize;
    }
    // MODNet: RGB [-1,1]. RVM and MiDaS Small: RGB [0,1], with ImageNet mean and
    // variance already embedded in its exported ONNX graph.
    internal void ColorInput(float[] dst,int w,int h,bool matte)
    {
        if(w<1 || h<1 || w>512 || h>512 || dst.Length!=w*h*3)throw new ArgumentException("Размер входа модели.");
        int area=w*h;
        float gain=(matte?2f:1f)/255,bias=matte?-1f:0;
        var plane=w==matteSize.Width && h==matteSize.Height?mattePixels:w==256 && h==256?depthPixels:null;
        if(plane!=null)
        {
            for(int p=0;p<area;p++)
            {
                int c=plane[p];
                dst[p]=((c>>16)&255)*gain+bias;
                dst[p+area]=((c>>8)&255)*gain+bias;
                dst[p+2*area]=(c&255)*gain+bias;
            }
            return;
        }
        if(pixels==null)throw new InvalidOperationException("Отсутствует вход модели.");
        if(columns==null || columns.Length<w)columns=new int[w];
        for(int x=0;x<w;x++)columns[x]=(2*x+1)*Width/(2*w);
        for(int y=0,p=0;y<h;y++)
        {
            int row=(2*y+1)*Height/(2*h)*Width;
            for(int x=0;x<w;x++,p++)
            {
                int c=pixels[row+columns[x]];
                dst[p]=((c>>16)&255)*gain+bias;
                dst[p+area]=((c>>8)&255)*gain+bias;
                dst[p+2*area]=(c&255)*gain+bias;
            }
        }
    }
}

static class PortraitInference
{
    internal static double Bound(double value,double min,double max)
    {return Math.Max(min,Math.Min(max,value));}

    // A one-subject tracker only needs the strongest spatially distinct face.
    // Confidence and overlap with the previously tracked face take precedence
    // over a second person entering a distant corner of the frame.
    internal static RectangleF Face(float[][] output,int width,int height,RectangleF previous)
    {
        PointF[] unused;
        return Detect(output,width,height,previous,null,out unused);
    }

    internal static RectangleF Detect(float[][] output,int width,int height,RectangleF previous,
        PointF[] old,out PointF[] points)
    {
        if(output==null || output.Length<9 || Math.Max(width,height)!=640 || Math.Min(width,height)<1)
            throw new InvalidDataException("Проверьте выходы YuNet.");
        int padX=(640-width)/2,padY=(640-height)/2;
        double best=0;
        int winner=-1,index=-1;
        RectangleF result=RectangleF.Empty;
        for(int level=0;level<3;level++)
        {
            int step=8<<level,n=640/step;
            float[] cls=output[level],obj=output[level+3],box=output[level+6];
            if(cls.Length!=n*n || obj.Length!=n*n || box.Length!=4*n*n)
                throw new InvalidDataException("Неверный размер карты YuNet.");
            for(int i=0;i<cls.Length;i++)
            {
                if(!(cls[i]>=0 && cls[i]<=1.001f && obj[i]>=0 && obj[i]<=1.001f)) continue;
                double confidence=cls[i]*obj[i];
                if(confidence<.74*.74)continue;
                double cx=((i%n)+box[4*i])*step-padX;
                double cy=((i/n)+box[4*i+1])*step-padY;
                double w=Math.Exp(box[4*i+2])*step,h=Math.Exp(box[4*i+3])*step;
                if(!(cx>=0 && cy>=0 && cx<width && cy<height && w>=18 && h>=22 &&
                     w<=1.2*width && h<=1.25*height && w>.38*h && w<1.6*h))continue;
                float left=(float)Bound((cx-w*.5)/width,0,1),top=(float)Bound((cy-h*.5)/height,0,1);
                var candidate=RectangleF.FromLTRB(left,top,(float)Bound((cx+w*.5)/width,0,1),
                    (float)Bound((cy+h*.5)/height,0,1));
                var intersection=RectangleF.Intersect(candidate,previous);
                double area=candidate.Width*candidate.Height,overlap=intersection.Width*intersection.Height;
                double iou=overlap/Math.Max(.000001,area+previous.Width*previous.Height-overlap);
                double central=1-.28*Math.Abs(.5-cx/width);
                double score=confidence*Math.Sqrt(area)*central*(1+1.6*iou);
                if(score>best){best=score;result=candidate;winner=level;index=i;}
            }
        }
        points=new PointF[0];
        if(winner>=0 && output.Length>=12)
        {
            int step=8<<winner,n=640/step;
            var kp=output[9+winner];
            if(kp==null || kp.Length!=n*n*10)return result;
            // YuNet gives the subject's right eye, left eye, nose and the
            // right and left corners of the mouth as offsets in grid cells.
            var values=new PointF[5];
            for(int j=0;j<5;j++)
            {
                float x=((index%n+kp[10*index+j*2])*step-padX)/width;
                float y=((index/n+kp[10*index+j*2+1])*step-padY)/height;
                if(!(x>=0 && x<=1 && y>=0 && y<=1 && result.Contains(x,y)))return result;
                values[j]=new PointF(x,y);
            }
            if(Math.Abs(values[0].X-values[1].X)<result.Width*.1f)return result;
            if(old!=null && old.Length==5 && previous.IntersectsWith(result))
            {
                for(int j=0;j<5;j++)
                {
                    float dx=old[j].X-values[j].X,dy=old[j].Y-values[j].Y;
                    if(Math.Abs(dx)<result.Width*.045f && Math.Abs(dy)<result.Height*.045f)
                        values[j]=new PointF(values[j].X+dx*.42f,values[j].Y+dy*.42f);
                }
            }
            points=values;
        }
        return result;
    }

    internal static PointF[] Project(PointF[] points,RectangleF crop)
    {
        if(points.Length==0 || crop.Width<=0 || crop.Height<=0)return new PointF[0];
        if(crop==PortraitFocus.Full)return points;
        var result=new PointF[points.Length];
        for(int i=0;i<points.Length;i++)
        {
            if(!crop.Contains(points[i]))return new PointF[0];
            result[i]=new PointF((points[i].X-crop.X)/crop.Width,(points[i].Y-crop.Y)/crop.Height);
        }
        return result;
    }

    static int Coordinate(int index,int length,int size)
    {return Math.Max(0,Math.Min((length-1)*256,(index*2+1)*length*128/size-128));}

    internal static PersonMask Matte(float[] result,int width,int height,long time,PersonMask previous)
    {
        int side=Math.Max(width,height);
        if(side<192 || side>512 || width<1 || height<1 || result.Length!=width*height)
            throw new InvalidDataException("Неверный размер маски MODNet.");
        for(int i=0;i<result.Length;i++)
            if(!(result[i]>=-.001f && result[i]<=1.001f))throw new InvalidDataException("Повреждённая маска MODNet.");
        var mask=new PersonMask(time){HighRes=new byte[side*side],HighSize=side};
        byte[] before=previous!=null && previous.HighSize==side && time>=previous.Time &&
            time-previous.Time<220?previous.HighRes:null;
        int[] columns=new int[side];
        for(int x=0;x<side;x++)columns[x]=Coordinate(x,width,side);
        for(int y=0,p=0;y<side;y++)
        {
            int t=Coordinate(y,height,side),row=(t>>8)*width,next=Math.Min(row+width,(height-1)*width);
            float ry=(t&255)*(1f/256);
            for(int x=0;x<side;x++,p++)
            {
                int u=columns[x],left=u>>8,right=Math.Min(width-1,left+1);
                float rx=(u&255)*(1f/256);
                float a=result[row+left]*(1-rx)+result[row+right]*rx;
                float b=result[next+left]*(1-rx)+result[next+right]*rx;
                int value=(int)((a+(b-a)*ry)*255+.5f);
                if(value<3)value=0;
                if(value>252)value=255;
                // Keep fine fractional hair alpha. Smooth stationary edges only.
                if(before!=null && Math.Abs(value-before[p])<28)value=(3*value+2*before[p]+2)/5;
                mask.HighRes[p]=(byte)value;
            }
        }
        RefreshAlpha(mask);
        return mask;
    }
    internal static void RefreshAlpha(PersonMask mask)
    {
        int side=mask.HighSize;
        for(int y=0,p=0;y<192;y++)
        {
            int y0=Coordinate(y,side,192),a=(y0>>8)*side,b=Math.Min(a+side,(side-1)*side);
            int v=y0&255;
            for(int x=0;x<192;x++,p++)
            {
                int x0=Coordinate(x,side,192),l=x0>>8,r=Math.Min(side-1,l+1),u=x0&255;
                int top=mask.HighRes[a+l]*(256-u)+mask.HighRes[a+r]*u;
                int bottom=mask.HighRes[b+l]*(256-u)+mask.HighRes[b+r]*u;
                mask.Alpha[p]=(byte)((top*(256-v)+bottom*v+32768)>>16);
            }
        }
    }

    static int Quantile(int[] histogram,int count,int percentile)
    {
        int position=Math.Max(1,(count*percentile+99)/100);
        for(int i=0;i<histogram.Length;i++)if((position-=histogram[i])<=0)return i;
        return histogram.Length-1;
    }

    // MiDaS predicts relative inverse depth, not metres. Choose the focus
    // plane from the face (or the upper centre), then map only more distant
    // surfaces onto a smoothly increasing circle of confusion.
    internal static byte[] Defocus(float[] map,RectangleF face,byte[] previous,long age=0)
    {
        if(map.Length!=256*256)throw new InvalidDataException("Неверный размер карты MiDaS.");
        float lo=Single.PositiveInfinity,hi=Single.NegativeInfinity;
        for(int i=0;i<map.Length;i++)
        {
            float n=map[i];
            if(Single.IsNaN(n)||Single.IsInfinity(n))throw new InvalidDataException("Повреждена карта глубины.");
            if(n<lo)lo=n;if(n>hi)hi=n;
        }
        var result=new byte[map.Length];
        double span=(double)hi-lo;
        if(span<=.00001)return result;
        double scale=255/span;
        var scene=new int[256];var focus=new int[256];int count=0;
        if(face.IsEmpty)face=new RectangleF(.30f,.15f,.4f,.55f);
        int x0=(int)Bound((face.X+.23*face.Width)*256,0,255);
        int y0=(int)Bound((face.Y+.22*face.Height)*256,0,255);
        int x1=(int)Bound((face.Right-.23*face.Width)*256,x0+1,256);
        int y1=(int)Bound((face.Bottom-.16*face.Height)*256,y0+1,256);
        for(int y=0,i=0;y<256;y++)
        {
            for(int x=0;x<256;x++,i++)
            {
                int n=(int)Bound(((double)map[i]-lo)*scale+.5,0,255);
                scene[n]++;
                if(x>=x0 && x<x1 && y>=y0 && y<y1){focus[n]++;count++;}
            }
        }
        int centre=Quantile(focus,count,62);
        int spread=Quantile(scene,map.Length,96)-Quantile(scene,map.Length,4);
        if(spread<3)return result;
        double interval=1.0/spread;
        // Taper history before the engine starts fading stale maps at 320 ms.
        int history=previous!=null && previous.Length==result.Length && age>=0 && age<320
            ?(int)Math.Min(256,(320-age)*256/160):0;
        for(int i=0;i<map.Length;i++)
        {
            double gap=(centre-((double)map[i]-lo)*scale)*interval;
            double v=Bound((gap-.085)/.44,0,1);
            int amount=(int)(255*v*v*(3-2*v)+.5);
            if(history!=0)
            {
                // A hard difference threshold amplifies a one-step change.
                // Dampen small fluctuations, but release moving edges and new focus immediately.
                int delta=previous[i]-amount;
                int keep=Math.Min(160,Math.Max(0,2*(96-Math.Abs(delta))));
                keep=Math.Min(keep,8*Math.Min(amount,255-amount));
                amount+=delta*keep*history/65536;
            }
            result[i]=(byte)amount;
        }
        return result;
    }
}
