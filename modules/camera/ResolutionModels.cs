using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

// Selection and runtime availability are different sets. Adaptive limiting
// never changes a user's selection or the set of locally installed models.
[Flags]
enum Effect : long
{
    // Do not recycle bits from retired filters. Old presets are masked on read.
    None=0, Natural=1, Highlights=4, Flicker=8, Temporal=16,
    Detail=128, Motion=512, Framing=2048, Stabilize=4096, Lens=8192,
    Hair=16384, Depth=32768, Telemetry=131072, MultiFrame=2097152, VideoMatte=1<<22
}
static class CameraAssets
{
    internal const Effect Compact=Effect.Motion|Effect.Detail;
    internal const Effect BuiltIn=Effect.Natural|Effect.Highlights|Effect.Flicker|Effect.Temporal;
    internal const Effect Saved=Effect.Framing|Effect.Stabilize|Effect.Lens|Effect.Hair|Effect.Depth|
        Effect.Telemetry|Effect.MultiFrame|Compact|Effect.VideoMatte;
    const string Repo="https://raw.githubusercontent.com/vnenapravo7-source/Orbit/83f41437c9324937c0ddaa823603a437400fae4c/";
    static VisionModel Packed(string file,int bytes,string hash,int k)
    {
        return new VisionModel(file,Repo+file,bytes,hash,new long[]{1,4,1,1},"input",new[]{"residual"},new[]{k*k});
    }
    internal static readonly VisionModel Detail = Packed("stools-camera-detail-v1.onnx",25873,
        "c7ef93fbdacbf07a6938c383c021ab4f202543b49a95d92d4a657f13bbd5514a",2);
    internal static readonly VisionModel Motion = Packed("stools-camera-motion-v1.onnx",25873,
        "1f5f95272b13ac96b4e2703b2b79c21ec2ceaae34aebcb8deaeeffce4e7eaabe",2);
    internal static IEnumerable<VisionModel> InstallModels()
    {
        return new[]{Effect.Framing,Effect.Detail,Effect.Motion,Effect.Depth,Effect.Hair,Effect.VideoMatte}
            .SelectMany(For).Concat(new[]{VisionModel.Palm,VisionModel.Hand})
            .Distinct().Where(model=>model.SizeBytes<1000000);
    }
    internal static void Preload(string folder,CancellationToken cancel)
    {
        foreach(var model in InstallModels())model.Fetch(folder,cancel);
    }
    internal static VisionModel[] For(Effect effect)
    {
        switch(effect)
        {
            case Effect.VideoMatte: return new[]{VisionModel.Person,ProModels.Runtime,PortraitEngine.VideoModel};
            case Effect.Detail:return new[]{Detail};
            case Effect.Motion:return new[]{Motion};
            case Effect.Framing:return new[]{PortraitEngine.FaceModel};
            case Effect.Hair:return new[]{VisionModel.Person,PortraitEngine.HairModel};
            case Effect.Depth:return new[]{PortraitEngine.DepthModel};
            default:return new VisionModel[0];
        }
    }
    internal static VisionModel Model(Effect effect,int k)
    {
        if(k!=2 || (effect!=Effect.Detail && effect!=Effect.Motion))
            throw new ArgumentOutOfRangeException("effect");
        return For(effect).Single();
    }
    internal static string Size(long bytes)
    {
        if(bytes==0)return "Встроено";
        return bytes<1048576 ? ((bytes+1023)/1024)+" КиБ" : (bytes/1048576d).ToString("0.#")+" МиБ";
    }
    internal static bool Has(Effect mask, Effect flag) {return (mask&flag)!=Effect.None;}
    internal static Effect Toggle(Effect mask,Effect flag,bool on)
    {
        if(!on) return mask&~flag;
        return (mask|flag)&(Saved|BuiltIn);
    }
}
