using System;
using System.Drawing;
using System.Diagnostics;

sealed partial class CameraOptions
{
    internal int LightX=-35,LightY=-40,LightZ=55,LightPower=68,LightWarmth=12;
}

sealed partial class SuperResolution
{
    Relight lamp;
    void ReleasePortrait()
    {
        if(lamp!=null){lamp.Dispose();lamp=null;}
    }
    void TreatPortrait(Bitmap frame)
    {
        if(!Has(current.Features,Effect.Relight))return;
        var face=portrait==null?RectangleF.Empty:portrait.Face;
        var points=portrait==null?null:portrait.Landmarks;
        if((face.IsEmpty && current.Mask==null) || current.LightPower==0)
        {
            sample.Waiting|=Effect.Relight;return;
        }
        if(!CanStart(Effect.Relight))return;
        try
        {
            var before=measure?FrameProbe.Read(frame):null;
            bool warm=lamp!=null;
            if(!warm)lamp=new Relight();
            var timer=Stopwatch.StartNew();
            lamp.Apply(frame,current.Mask,face,points,current.LightX,current.LightY,current.LightZ,
                current.LightPower,current.LightWarmth,null);
            if(warm)average[Effect.Relight]=timer.Elapsed.TotalMilliseconds;
            sample.Cpu|=Effect.Relight;
            Track(Effect.Relight,before,frame);
        }
        catch(Exception ex){Fail(Effect.Relight,ex);}
    }
}
