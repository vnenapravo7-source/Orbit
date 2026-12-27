using System;
using System.Drawing;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

sealed partial class CameraOptions
{
    internal PortraitRecipe Recipe;
    internal int LightX=-35,LightY=-40,LightZ=55,LightPower=68,LightWarmth=12;
    internal bool FileJob;
}

// One in-flight analysis per camera. Do not retain a queue of camera frames,
// or create a new worker per slider tick. A source change drops pending output.
sealed class LiveRetouch:IDisposable
{
    static readonly SemaphoreSlim busy=new SemaphoreSlim(1,1);
    readonly FaceAnalysis models;
    readonly Stopwatch clock=Stopwatch.StartNew();
    Task<FaceCorrection> pending;
    volatile bool stopped;
    long next,started,completed;
    int generation,submitted;
    FaceCorrection result;
    internal bool Gpu{get;private set;}
    internal LiveRetouch(string folder,bool gpu,bool fine)
    {
        models=new FaceAnalysis(folder,gpu,fine);
    }
    internal void Lost()
    {
        result=null;generation++;
    }
    static bool Matches(FaceCorrection map,PortraitRecipe recipe)
    {
        if(map==null || map.Recipe.Fine!=recipe.Fine)return false;
        for(int i=0;i<recipe.Values.Length;i++)if(map.Recipe.Values[i]!=recipe.Values[i])return false;
        return true;
    }
    internal FaceCorrection Analyze(Bitmap frame,FaceRegion region,PortraitRecipe recipe,bool quality,int tier)
    {
        long now=clock.ElapsedMilliseconds;
        if(pending!=null && pending.IsCompleted)
        {
            var task=pending;
            pending=null;
            FaceCorrection found=task.GetAwaiter().GetResult();
            if(generation==submitted)
            {
                result=Matches(found,recipe)?found:null;
                completed=started;
                Gpu=models.OnGpu;
            }
            // Yield time to applications on slower CPUs in FPS mode.
            next=quality?now:now+Math.Min(420,(now-started)/4+tier*55);
        }
        if(pending==null && now>=next && busy.Wait(0))
        {
            try
            {
                started=now;submitted=generation;
                byte[] source=region.Read(frame,recipe.Side);
                pending=Task.Run(()=>{
                    try
                    {
                        if(stopped)return null;
                        return models.Analyze(region,source,recipe,()=>stopped);
                    }
                    finally{busy.Release();}
                });
            }
            catch{busy.Release();throw;}
        }
        if(!Matches(result,recipe) || now-completed>2300 || !result.Region.Fits(region))return null;
        return result;
    }
    public void Dispose()
    {
        stopped=true;result=null;
        if(pending==null){models.Dispose();return;}
        pending.ContinueWith(done=>{
            if(done.IsFaulted)Trace.WriteLine(done.Exception.GetBaseException().Message);
            models.Dispose();
        },TaskScheduler.Default);
        pending=null;
    }
}

sealed partial class SuperResolution
{
    LiveRetouch live;
    FaceAnalysis still;
    PortraitFileDetector fileFaces;
    Relight lamp;
    void ReleasePortrait()
    {
        if(live!=null){live.Dispose();live=null;}
        if(still!=null){still.Dispose();still=null;}
        if(fileFaces!=null){fileFaces.Dispose();fileFaces=null;}
        if(lamp!=null){lamp.Dispose();lamp=null;}
    }
    RectangleF FindForFile(Bitmap image)
    {
        if(fileFaces==null)
        {
            try{fileFaces=new PortraitFileDetector(current.ModelFolder,current.Hardware);}
            catch(Exception)
            {
                if(!current.Hardware)throw;
                fileFaces=new PortraitFileDetector(current.ModelFolder,false);
            }
        }
        return fileFaces.Detect(image);
    }
    void TreatPortrait(Bitmap frame)
    {
        var flag=current.Features&CameraAssets.Retouch;
        bool light=Has(current.Features,Effect.Relight);
        if(!light && flag==0)return;
        var face=current.FileJob?FindForFile(frame):portrait==null?RectangleF.Empty:portrait.Face;
        var points=portrait==null?null:portrait.Landmarks;
        var region=new FaceRegion(frame.Size,face,points);
        float[] mesh=null;
        if(flag!=0 && (face.IsEmpty || region.Side<24))
        {
            if(live!=null)live.Lost();
            sample.Waiting|=flag;
        }
        else if(flag!=0 && CanStart(flag))
        {
            bool fine=Has(flag,Effect.BeautyFine);
            var recipe=current.Recipe??new PortraitRecipe(null,fine);
            if(!recipe.Enabled || current.Strength==0)sample.Waiting|=flag;
            else try
            {
                var t=Stopwatch.StartNew();
                FaceCorrection map;
                if(current.FileJob)
                {
                    if(still==null)still=new FaceAnalysis(current.ModelFolder,current.Hardware,fine);
                    map=still.Analyze(region,region.Read(frame,recipe.Side),recipe,Abort);
                    if(!still.OnGpu)sample.Cpu|=flag;
                }
                else
                {
                    if(live==null)live=new LiveRetouch(current.ModelFolder,current.Hardware,fine);
                    map=live.Analyze(frame,region,recipe,current.PrioritizeQuality,current.QualityTier);
                    if(!live.Gpu)sample.Cpu|=flag;
                }
                if(map==null)sample.Waiting|=flag;
                else
                {
                    var before=measure?FrameProbe.Read(frame):null;
                    map.Render(frame,region,current.Strength*.01f);
                    if(light)mesh=region.Project(map.Mesh,frame.Size);
                    Track(flag,before,frame);
                    average[flag]=t.Elapsed.TotalMilliseconds;
                }
            }
            catch(OperationCanceledException){throw;}
            catch(Exception ex){Fail(flag,ex);}
        }
        if(!light)return;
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
                current.LightPower,current.LightWarmth,mesh);
            if(warm)average[Effect.Relight]=timer.Elapsed.TotalMilliseconds;
            sample.Cpu|=Effect.Relight;
            Track(Effect.Relight,before,frame);
        }
        catch(Exception ex){Fail(Effect.Relight,ex);}
    }
}
