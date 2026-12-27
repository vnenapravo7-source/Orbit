using System;
using System.Drawing;

// Invert the exact rotation and scale used for the palm crop. A normalised
// index fingertip alone says nothing about which part of the face it covers.
struct HandProjection
{
    readonly double x,y,dx,dy,size;
    internal HandProjection(double x,double y,double dx,double dy,double size)
    {this.x=x;this.y=y;this.dx=dx;this.dy=dy;this.size=size;}

    internal PointF Pixel(float[] points,int index)
    {
        double u=(points[index*3]/224.0-.5)*size,v=(points[index*3+1]/224.0-.5)*size;
        return new PointF((float)(x-dy*u-dx*v),(float)(y+dx*u-dy*v));
    }
}

sealed partial class VisionImage
{
    // Match PortraitImage.FaceInput in the same unmirrored coordinate system
    // as the hand. This buffer is allocated only for a possible shush.
    internal Size MouthInput(float[] dst)
    {
        const int area=640*640;
        if(dst==null || dst.Length!=area*3)throw new ArgumentException("Размер входа YuNet.");
        double scale=640.0/Math.Max(Width,Height);
        int w=Math.Max(1,(int)Math.Round(Width*scale)),h=Math.Max(1,(int)Math.Round(Height*scale));
        if(w!=h)Array.Clear(dst,0,dst.Length);
        int start=(640-w)/2+640*((640-h)/2);
        for(int y=0;y<h;y++)
        {
            int row=(2*y+1)*Height/(2*h)*Width,p=start+640*y;
            for(int x=0;x<w;x++,p++)
            {
                int i=(row+(2*x+1)*Width/(2*w))*3;
                dst[p]=rgb[i+2];dst[p+area]=rgb[i+1];dst[p+2*area]=rgb[i];
            }
        }
        return new Size(w,h);
    }
}

static class PoseGeometry
{
    static double Length(double x,double y){return Math.Sqrt(x*x+y*y);}

    // true = a vertical index across the centre of the lips, false = definitely
    // elsewhere, null = ambiguous. Lost landmarks must never re-arm a toggle.
    internal static bool? IsShush(float[] hand,HandProjection crop,Size frame,
        RectangleF face,PointF[] landmarks)
    {
        if(hand==null || hand.Length!=63 || frame.Width<1 || frame.Height<1 ||
           landmarks==null || landmarks.Length!=5 || !(face.Left>=0 && face.Top>=0 &&
           face.Right<=1 && face.Bottom<=1))return null;
        double w=frame.Width,h=frame.Height,fw=w*face.Width,fh=h*face.Height;
        if(!(fw>=22 && fh>=28))return null;
        foreach(var point in landmarks)
            if(!face.Contains(point))return null;
        double ex=(landmarks[1].X-landmarks[0].X)*w,ey=(landmarks[1].Y-landmarks[0].Y)*h;
        double eye=Length(ex,ey),lip=Length((landmarks[4].X-landmarks[3].X)*w,
                                            (landmarks[4].Y-landmarks[3].Y)*h);
        if(!(ex>.15*fw && eye<.8*fw && lip>.1*fw && lip<.75*fw))return null;
        double mouthX=(landmarks[3].X+landmarks[4].X)*w*.5;
        double mouthY=(landmarks[3].Y+landmarks[4].Y)*h*.5;
        double eyeY=(landmarks[0].Y+landmarks[1].Y)*h*.5,noseY=landmarks[2].Y*h;
        if(!(mouthY>eyeY+.15*fh && noseY>eyeY && mouthY>noseY &&
             mouthY>face.Top*h+.48*fh && mouthY<face.Top*h+.95*fh))return null;

        var knuckle=crop.Pixel(hand,5);
        var joint=crop.Pixel(hand,6);
        var tip=crop.Pixel(hand,8);
        double dx=tip.X-knuckle.X,dy=tip.Y-knuckle.Y,len=Length(dx,dy);
        if(!(len>0 && tip.X>=0 && tip.Y>=0 && tip.X<w && tip.Y<h))return null;
        if(-dy<.68*len || len<.12*fh || len>.91*fh)return false;
        // Project the centre onto the finger axis in pixels, never in the
        // normalised rectangular image (which would distort camera angles).
        double mx=mouthX-knuckle.X,my=mouthY-knuckle.Y;
        double t=(dx*mx+dy*my)/(len*len),offset=Math.Abs(dx*my-dy*mx)/len;
        if(offset>.22*fw || t<.05 || t>1.36)return false;
        if(t<.27 || t>1.12 || tip.Y<eyeY+.02*fh || len<.16*fh || len>.8*fh ||
           (dx*ey-dy*ex)<.79*len*eye || offset>Math.Min(.17*fw,.61*lip))return null;
        // An extended index can still bend slightly. Reject a finger that
        // touches a cheek and only intersects the mouth in its extrapolation.
        double jx=tip.X-joint.X,jy=tip.Y-joint.Y,jlen=Length(jx,jy);
        if(!(jlen>.27*len && jlen<.92*len && -jy>.59*jlen &&
             Math.Abs(jx*(mouthY-tip.Y)-jy*(mouthX-tip.X))<.18*fw*jlen))return null;
        return true;
    }

    // A resting chin, mouth or cheek should never stop a recording. Require
    // a detected face and the whole fist beyond a face-relative safety margin.
    internal static bool FistOutside(float[] points,HandProjection crop,Size size,RectangleF face)
    {
        if(points==null || points.Length!=63 || size.Width<1 || size.Height<1 ||
           !(face.Left>=0 && face.Top>=0 && face.Right<=1 && face.Bottom<=1 &&
             face.Width*size.Width>=22 && face.Height*size.Height>=28))return false;
        var zone=new RectangleF(face.X*size.Width,face.Y*size.Height,face.Width*size.Width,face.Height*size.Height);
        zone.Inflate(zone.Width*.38f,zone.Height*.28f);
        float left=Single.MaxValue,right=Single.MinValue,top=Single.MaxValue,bottom=Single.MinValue;
        for(int i=0;i<21;i++)
        {
            var p=crop.Pixel(points,i);
            if(!(p.X>0 && p.Y>0 && p.X<size.Width && p.Y<size.Height))return false;
            left=Math.Min(left,p.X);right=Math.Max(right,p.X);
            top=Math.Min(top,p.Y);bottom=Math.Max(bottom,p.Y);
        }
        return right-left>9 && bottom-top>9 && (right<zone.Left || left>zone.Right ||
            bottom<zone.Top || top>zone.Bottom);
    }

    internal static bool? Match(float[][] outputs,Size input,VisionImage photo,HandProjection crop,float[] points)
    {
        PointF[] landmarks;
        var face=PortraitInference.Detect(outputs,input.Width,input.Height,RectangleF.Empty,null,out landmarks);
        return IsShush(points,crop,new Size(photo.Width,photo.Height),face,landmarks);
    }
}

// Owned by the hands worker only. YuNet is never downloaded here, and a
// missing face model only disables gestures that require a face reference.
sealed class MouthLocator : IDisposable
{
    readonly string folder;
    readonly Action<string> message;
    readonly float[] input=new float[640*640*3];
    WinModel model;
    bool gpu;
    long retry;
    internal MouthLocator(string directory,bool hardware,Action<string> notify)
    {folder=directory;gpu=hardware;message=notify;}

    internal bool? Check(VisionImage photo,HandProjection crop,float[] points,long now,bool fist=false)
    {
        if(now<retry)return null;
        Size size=photo.MouthInput(input);
        for(;;)
        {
            try
            {
                if(model==null)model=new WinModel(folder,PortraitEngine.FaceModel,gpu);
                var result=model.Evaluate(input);
                if(fist)
                {
                    PointF[] landmarks;
                    var face=PortraitInference.Detect(result,size.Width,size.Height,RectangleF.Empty,null,out landmarks);
                    return landmarks!=null && landmarks.Length==5 &&
                        PoseGeometry.FistOutside(points,crop,new Size(photo.Width,photo.Height),face);
                }
                return PoseGeometry.Match(result,size,photo,crop,points);
            }
            catch(Exception e)
            {
                ReleaseModel();
                if(gpu)
                {
                    gpu=false;
                    message("Определение лица переключено на CPU. "+e.GetBaseException().Message);
                    continue;
                }
                retry=now+15000;
                message("Жесты «Тшш» и «Кулак» временно недоступны. "+e.GetBaseException().Message);
                return null;
            }
        }
    }
    internal bool FistAway(VisionImage photo,HandProjection crop,float[] points,long now)
    {
        return Check(photo,crop,points,now,true)==true;
    }
    void ReleaseModel()
    {
        if(model!=null)model.Dispose();
        model=null;
    }
    public void Dispose()
    {
        ReleaseModel();
        Array.Clear(input,0,input.Length);
    }
}
