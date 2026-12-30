using System;
using System.Drawing;
using System.Runtime.InteropServices;

// The compositor already owns a filtered RGBA8 texture. Enlarge that result
// before its only GPU -> CPU transfer, leaving the camera input and temporal
// history at their native resolution.
sealed partial class GpuEnhance
{
    // Match Resample.Rows, including the rounding after the horizontal pass.
    // Accumulate premultiplied colours even when matte edges are almost clear.
    // t7 is separate from the depth map at t6, which stays bound across frames.
    const string CubicCode=@"
Texture2D<float4> video : register(t0);
Texture2D<int4> taps : register(t7);
RWTexture2D<unorm float4> result : register(u0);

int4 texel(int x,int y)
{
    int4 c=(int4)(video.Load(int3(x,y,0))*255.0+0.5);
    return int4(c.rgb*c.a,c.a*256);
}
int4 row4(int4 w,int y)
{
    int x=w.x;
    return (texel(x,y)*w.y+texel(x+1,y)*w.z+texel(x+2,y)*w.w+
            texel(x+3,y)*(4096-w.y-w.z-w.w)+2048)>>12;
}
[numthreads(16,16,1)]
void Cubic(uint3 id : SV_DispatchThreadID)
{
    uint2 size=(uint2)taps.Load(int3(0,0,0)).xy;
    if(id.x>=size.x || id.y>=size.y)return;
    int4 u=taps.Load(int3(id.x+1,0,0));
    int4 v=taps.Load(int3(id.y+1,1,0));
    int y=v.x;
    int4 s=row4(u,y)*v.y+row4(u,y+1)*v.z+row4(u,y+2)*v.w+
           row4(u,y+3)*(4096-v.y-v.z-v.w);
    int a=(s.a+128)>>8;
    if(a<2048){result[id.xy]=0;return;}
    uint3 rgb=(uint3)max(s.rgb+(a>>1),0)/(uint)a;
    result[id.xy]=saturate(float4(rgb,(a+2048)>>12)/255.0);
}";

    IntPtr scaleShader,scaleInput,scaleWeights,scaleMap,scaleOutput,scaleWrite,scaleStage;
    Size scaledSize;
    bool scaleDisabled;
    string scaleError;

    internal string TakeScaleError()
    {
        string error=scaleError;
        scaleError=null;
        return error;
    }

    void FreeScale()
    {
        Release(ref scaleInput);
        Release(ref scaleMap);Release(ref scaleWeights);
        Release(ref scaleWrite);Release(ref scaleOutput);Release(ref scaleStage);
        scaledSize=Size.Empty;
    }

    bool PrepareScale(Size target)
    {
        if(scaleDisabled)return false;
        if(target==scaledSize)return !target.IsEmpty;
        FreeScale();
        if(target.IsEmpty || target.Width<width || target.Height<height ||
           target.Width==width && target.Height==height || width<4 || height<4)return false;
        try
        {
            var weights=Resample.ShaderTaps(new Size(width,height),target);
            if(scaleShader==IntPtr.Zero)scaleShader=Compile("Cubic",CubicCode);
            var create=Method<MakeTexture>(device,5);
            var readView=Method<MakeView>(device,7);
            Marshal.ThrowExceptionForHR(readView(device,output,IntPtr.Zero,out scaleInput));
            var desc=new Texture{width=weights.Length/8,height=2,levels=1,
                array=1,format=4,samples=1,bind=8};
            Marshal.ThrowExceptionForHR(create(device,ref desc,IntPtr.Zero,out scaleWeights));
            var data=GCHandle.Alloc(weights,GCHandleType.Pinned);
            try {upload(context,scaleWeights,0,IntPtr.Zero,data.AddrOfPinnedObject(),desc.width*16,0);}
            finally {data.Free();}
            Marshal.ThrowExceptionForHR(readView(device,scaleWeights,IntPtr.Zero,out scaleMap));
            desc.width=target.Width;desc.height=target.Height;desc.format=28;desc.bind=128;
            Marshal.ThrowExceptionForHR(create(device,ref desc,IntPtr.Zero,out scaleOutput));
            Marshal.ThrowExceptionForHR(Method<MakeView>(device,8)(device,scaleOutput,IntPtr.Zero,out scaleWrite));
            desc.bind=0;desc.usage=3;desc.cpu=0x20000;
            Marshal.ThrowExceptionForHR(create(device,ref desc,IntPtr.Zero,out scaleStage));
            scaledSize=target;
            return true;
        }
        catch(Exception ex)
        {
            // Keep GPU effects if only the optional scaler is unavailable.
            // SuperResolution.Process will enlarge the composed bitmap on CPU.
            FreeScale();
            scaleDisabled=true;
            scaleError=ex.GetBaseException().Message;
            return false;
        }
    }

    void DispatchScale()
    {
        IntPtr none=IntPtr.Zero;
        setOutput(context,0,1,ref none,IntPtr.Zero);
        try
        {
            setResource(context,0,1,ref scaleInput);
            setResource(context,7,1,ref scaleMap);
            setShader(context,scaleShader,IntPtr.Zero,0);
            setOutput(context,0,1,ref scaleWrite,IntPtr.Zero);
            dispatch(context,(scaledSize.Width+15)/16,(scaledSize.Height+15)/16,1);
        }
        finally
        {
            setResource(context,7,1,ref none);
            setResource(context,0,1,ref srv);
            setOutput(context,0,1,ref uav,IntPtr.Zero);
            setShader(context,shader,IntPtr.Zero,0);
        }
    }
}
