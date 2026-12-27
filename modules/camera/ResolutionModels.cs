using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;

// Selection and runtime availability are different sets. Adaptive limiting
// never changes a user's selection or the set of locally installed models.
[Flags]
enum Effect : long
{
    None=0, Natural=1, PortraitLight=2, Highlights=4, Flicker=8, Temporal=16,
    Noise=32, Upscale=64, Detail=128, Deblock=256, Motion=512, Night=1024,
    Framing=2048, Stabilize=4096, Lens=8192, Hair=16384, Depth=32768, RestoreFace=65536,
    Telemetry=131072, Real=262144, Swin=524288, SwinLight=1048576, MultiFrame=2097152,
    VideoMatte=1<<22, EspcnFast=1<<23, EspcnFine=1<<24, Beauty=1<<25,
    NvidiaClean=1<<26, NvidiaSuper=1<<27, NvidiaScale=1<<28,
    Dvd=1L<<29, RealVideo=1L<<30, Raisr=1L<<31, Relight=1L<<32, BeautyFine=1L<<33
}
static class CameraAssets
{
    internal const Effect HeavyScale=Effect.Real|Effect.Swin|Effect.SwinLight;
    internal const Effect Espcn=Effect.EspcnFast|Effect.EspcnFine;
    internal const Effect Retouch=Effect.Beauty|Effect.BeautyFine;
    internal const Effect Maxine=Effect.NvidiaScale|Effect.NvidiaSuper|Effect.NvidiaClean;
    internal const Effect LiveScale=Effect.Upscale|Espcn|Effect.NvidiaScale|Effect.NvidiaSuper|Effect.Raisr;
    internal const Effect StillOnly=HeavyScale|Effect.RestoreFace;
    internal const Effect Compact=Effect.Deblock|Effect.Motion|Effect.Noise|Effect.Night|Effect.Detail|Effect.Upscale;
    internal const Effect BuiltIn=Effect.Natural|Effect.Highlights|Effect.Flicker|Effect.Temporal;
    internal const Effect Saved=Effect.PortraitLight|Effect.Framing|Effect.Stabilize|Effect.Lens|Effect.Hair|Effect.Depth|
        Effect.Telemetry|Effect.MultiFrame|Compact|StillOnly|Effect.VideoMatte|Espcn|Retouch|Maxine|
        Effect.Dvd|Effect.RealVideo|Effect.Raisr|Effect.Relight;
    const string Repo="https://raw.githubusercontent.com/vnenapravo7-source/Orbit/17fd2f4e076403418bb26389972bcffa53b3690d/";
    static VisionModel Packed(string file,int bytes,string hash,int k)
    {
        return new VisionModel(file,Repo+file,bytes,hash,new long[]{1,4,1,1},"input",new[]{"residual"},new[]{k*k});
    }
    internal static readonly VisionModel Deblock = Packed("stools-camera-deblock-v1.onnx",25873,
        "32d6a9400a89434cf7c84dd2c262f6c81fc6c22b3e8c46ddb3af48b21afc1819",2);
    internal static readonly VisionModel Detail = Packed("stools-camera-detail-v1.onnx",25873,
        "c7ef93fbdacbf07a6938c383c021ab4f202543b49a95d92d4a657f13bbd5514a",2);
    internal static readonly VisionModel Motion = Packed("stools-camera-motion-v1.onnx",25873,
        "1f5f95272b13ac96b4e2703b2b79c21ec2ceaae34aebcb8deaeeffce4e7eaabe",2);
    internal static readonly VisionModel Night = Packed("stools-camera-night-v1.onnx",25873,
        "b612226a9773be55358cfb803b5f703abc5cf73d323b5088472181cd9f961d4c",2);
    internal static readonly VisionModel Noise = Packed("stools-camera-noise-v1.onnx",25873,
        "893395f14984a9efa9da80b299a68ca3527bcad949ebd5bec7ed640170abb87f",2);
    internal static readonly VisionModel X15 = Packed("stools-camera-x15-v1.onnx",28773,
        "ed72ef9d9bc8abf9bf5da4d02d27e7cc34be15fcd90885b1550c18afaf60e999",3);
    internal static readonly VisionModel X2 = Packed("stools-camera-x2-v1.onnx",32833,
        "08652dcaacfb9aaff8fdc9191c04b887c67c8a6e8df041611953b29e2bfe54f2",4);
    internal static readonly VisionModel Real = new VisionModel("real_esrgan_x2.onnx",
        "https://huggingface.co/facefusion/models-3.0.0/resolve/728b9659bd9691bf32cbf7f61af478d94b7ba81e/real_esrgan_x2.onnx",
        69552244,"5be2d62ab3b0357986efb20a19638334c0e7a2a055ccbc52c77063da0482b3bb",
        new long[]{1,3,144,144},"input",new[]{"output"},new[]{248832});
    internal static readonly VisionModel Swin = new VisionModel("swin2SR-classical-sr-x2-64.onnx",
        "https://huggingface.co/Xenova/swin2SR-classical-sr-x2-64/resolve/71e28a83cfb61f5dc95bafdeebf2815167914f2b/onnx/model.onnx",
        54428699,"6dde3fe2440543ccae7c40d175609f83c18aeaa3d8456745c4329ef97ae744bd",
        new long[]{1,3,96,96},"pixel_values",new[]{"reconstruction"},new[]{110592});
    internal static readonly VisionModel SwinLight = new VisionModel("swin2SR-lightweight-x2-64.onnx",
        "https://huggingface.co/Xenova/swin2SR-lightweight-x2-64/resolve/92a21aca5713f20faf9a87590cdfbdce2e34112c/onnx/model.onnx",
        8078888,"c2abbfe0cc8e685b5e11964970f8ebe3d24072e904fd5545a30ac31ec1e110db",
        new long[]{1,3,96,96},"pixel_values",new[]{"reconstruction"},new[]{110592});
    internal static readonly VisionModel Face = new VisionModel("gfpgan_1.4.onnx",
        "https://huggingface.co/facefusion/models-3.0.0/resolve/728b9659bd9691bf32cbf7f61af478d94b7ba81e/gfpgan_1.4.onnx",
        340299087,"accc4757b26bdb89b32b4d3500d4f79c9dff97c1dd7c7104bf9dcb95e3311385",
        new long[]{1,3,512,512},"input",new[]{"output"},new[]{786432});
    internal static VisionModel[] For(Effect effect)
    {
        switch(effect)
        {
            case Effect.Dvd:return new[]{ProModels.Runtime,ProModels.Dvd};
            case Effect.Raisr:return Raisr.Models;
            case Effect.RealVideo:return new[]{ProModels.Runtime,ProModels.RealVideo};
            case Effect.Relight:return new[]{VisionModel.Person,PortraitEngine.FaceModel};
            case Effect.VideoMatte: return new[]{VisionModel.Person,ProModels.Runtime,PortraitEngine.VideoModel};
            case Effect.EspcnFast:return new[]{ProModels.Runtime,ProModels.Fast};
            case Effect.EspcnFine:return new[]{ProModels.Runtime,ProModels.Quality};
            case Effect.Beauty:
            case Effect.BeautyFine:return new[]{ProModels.Runtime,PortraitEngine.FaceModel,ProModels.Mesh,ProModels.Skin,
                ProModels.Iris,effect==Effect.Beauty?ProModels.Quick:ProModels.Fine};
            case Effect.PortraitLight: return new[]{VisionModel.Person};
            case Effect.Noise:return new[]{Noise};
            case Effect.Detail:return new[]{Detail};
            case Effect.Motion:return new[]{Motion};
            case Effect.Deblock:return new[]{Deblock};
            case Effect.Night:return new[]{Night};
            case Effect.Upscale:return new[]{X15,X2};
            case Effect.Real:return new[]{Real};
            case Effect.Swin:return new[]{Swin};
            case Effect.SwinLight:return new[]{SwinLight};
            case Effect.Framing:return new[]{PortraitEngine.FaceModel};
            case Effect.Hair:return new[]{VisionModel.Person,PortraitEngine.HairModel};
            case Effect.Depth:return new[]{PortraitEngine.DepthModel};
            case Effect.RestoreFace:return new[]{PortraitEngine.FaceModel,Face};
            default:return new VisionModel[0];
        }
    }
    internal static int Factor(Effect effect, int height, int target)
    {
        if(effect!=Effect.Upscale || target<=height)return 2;
        return target*2<=height*3 ? 3:4;
    }
    internal static VisionModel Model(Effect effect,int k)
    {
        if(effect==Effect.Upscale)return k==3?X15:X2;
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
        // A single heavy reconstruction per still. Applying x2 repeatedly
        // changes the target resolution and degrades identity.
        if(Has(flag,HeavyScale|Effect.RealVideo))mask&=~(HeavyScale|Effect.RealVideo);
        if(Has(flag,LiveScale))mask&=~LiveScale;
        if(Has(flag,Retouch))mask&=~Retouch;
        return mask|flag;
    }
}
