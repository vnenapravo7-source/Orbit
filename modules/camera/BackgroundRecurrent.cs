using System;

// RVM-MobileNetV3 takes one RGB image, four recurrent tensors and a fixed
// downsampling ratio. Keep the four tensors on their original WinML device.
// Only the alpha result crosses the ABI as a managed array. In particular,
// don't copy the network's predicted foreground colour into the user's frame.
sealed partial class WinModel
{
    static readonly float[] InitialState={0f},HalfResolution={.5f};
    static readonly long[] EmptyStateShape={1,1,1,1},ScalarShape={1};
    static readonly string[] StateInputs={"r1i","r2i","r3i","r4i"};
    static readonly string[] StateOutputs={"r1o","r2o","r3o","r4o"};

    void BindValue(string name,IntPtr value)
    {
        IntPtr key=Handle(name);
        try { Check(Method<Bind>(binding,6)(binding,key,value)); }
        finally { WindowsDeleteString(key); }
    }
    void BindArray(string name,long[] shape,float[] data)
    {
        IntPtr tensor=IntPtr.Zero;
        try
        {
            Check(Method<Tensor>(tensorClass,6)(tensorClass,shape.Length,shape,data.Length,data,out tensor));
            BindValue(name,tensor);
        }
        finally { Free(ref tensor); }
    }
    internal static void ClearStates(IntPtr[] states)
    {
        if(states!=null)for(int i=0;i<states.Length;i++)Free(ref states[i]);
    }
    internal void ResetVideo(IntPtr[] states)
    {
        ClearStates(states);
        if(portable!=null)portable.ClearVideo();
    }
    internal float[][] VideoFrame(float[] rgb,IntPtr[] states)
    {
        if(!initialized && portable==null)throw new ObjectDisposedException("WinModel");
        if(states==null || states.Length!=4 || spec.OutputNames.Length!=1 || spec.OutputNames[0]!="pha" ||
           spec.Shape.Length!=4 || rgb.Length!=checked(3*spec.Shape[2]*spec.Shape[3]))
            throw new ArgumentException("Размер входа RVM.");
        if(portable!=null)return portable.VideoFrame(rgb);
        IntPtr result=IntPtr.Zero,map=IntPtr.Zero;
        var next=new IntPtr[4];
        try
        {
            Check(Method<Reset>(binding,8)(binding));
            BindArray(spec.InputName,spec.Shape,rgb);
            BindArray("downsample_ratio",ScalarShape,HalfResolution);
            for(int i=0;i<4;i++)
            {
                if(states[i]==IntPtr.Zero)BindArray(StateInputs[i],EmptyStateShape,InitialState);
                else BindValue(StateInputs[i],states[i]);
            }
            Check(Method<Pair>(session,11)(session,binding,IntPtr.Zero,out result));
            int hr;
            Check(Method<Number>(result,7)(result,out hr)); Check(hr);
            Check(Method<Get>(result,9)(result,out map));
            Read(map,0);
            for(int i=0;i<4;i++)
            {
                IntPtr key=Handle(StateOutputs[i]);
                try { Check(Method<Make>(map,6)(map,key,out next[i])); }
                finally { WindowsDeleteString(key); }
                if(next[i]==IntPtr.Zero)throw new InvalidOperationException("Модель RVM вернула пустое состояние.");
            }
            // Publish a complete set only. A partial failure must never mix
            // the recurrent state of different frames.
            ClearStates(states);
            Array.Copy(next,states,4);
            Array.Clear(next,0,4);
            return results;
        }
        finally { ClearStates(next);Free(ref map);Free(ref result); }
    }
}
