using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

// DXGI's performance order is not the ordinal accepted by ONNX Runtime DML.
// Resolve both in the same factory snapshot, using LUID rather than the
// display number or the GPU name. Never cache ordinals across hot-plug.
sealed class CameraAdapter : IDisposable
{
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    internal struct Description
    {
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)] internal string Name;
        internal uint Vendor,Device,Subsystem,Revision;
        internal UIntPtr Video,System,Shared;
        internal long Luid;
        internal uint Flags;
        internal bool Local {get{return (Flags&3)==0;}} // no remote / WARP
    }
    [DllImport("dxgi.dll",ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int CreateDXGIFactory1(ref Guid iid,out IntPtr factory);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int ByPreference(IntPtr factory,int i,int priority,ref Guid iid,out IntPtr adapter);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int ByIndex(IntPtr factory,int i,out IntPtr adapter);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int Read(IntPtr adapter,out Description desc);
    static T Method<T>(IntPtr obj,int slot) where T:class
    {
        return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj),
            slot*IntPtr.Size),typeof(T)) as T;
    }
    internal static int Find(Description wanted,IList<Description> normal)
    {
        if(wanted.Local)
            for(int i=0;i<normal.Count;i++)
                if(normal[i].Local && normal[i].Luid==wanted.Luid)return i;
        return -1;
    }
    // A missing IDXGIFactory6 leaves the previous Windows default intact.
    internal IntPtr Handle {get;private set;}
    internal int Index {get;private set;}
    internal string Name {get;private set;}
    internal CameraAdapter()
    {
        Name="";
        if(Environment.OSVersion.Platform!=PlatformID.Win32NT)return;
        var iid=new Guid("c1b6694f-ff09-44a9-b03c-77900a0a1d17");
        var adapterId=new Guid("29038f61-3839-4626-91fd-086879011a05");
        IntPtr factory=IntPtr.Zero;
        try
        {
            if(CreateDXGIFactory1(ref iid,out factory)<0 || factory==IntPtr.Zero)return;
            var ordered=Method<ByPreference>(factory,29);
            var ordinal=Method<ByIndex>(factory,12);
            var normal=new List<Description>();
            for(int i=0;i<64;i++)
            {
                IntPtr p=IntPtr.Zero;
                try
                {
                    if(ordinal(factory,i,out p)<0 || p==IntPtr.Zero)break;
                    Description desc;
                    if(Method<Read>(p,10)(p,out desc)<0)desc=new Description{Flags=2};
                    normal.Add(desc);
                }
                finally{if(p!=IntPtr.Zero)Marshal.Release(p);}
            }
            for(int i=0;i<normal.Count;i++)
            {
                IntPtr p=IntPtr.Zero;
                try
                {
                    if(ordered(factory,i,2,ref adapterId,out p)<0 || p==IntPtr.Zero)break;
                    Description desc;
                    if(Method<Read>(p,10)(p,out desc)<0)continue;
                    int index=Find(desc,normal);
                    if(index<0)continue;
                    Name=(desc.Name??"").Trim();
                    Index=index;
                    Handle=p;p=IntPtr.Zero;
                    return;
                }
                finally{if(p!=IntPtr.Zero)Marshal.Release(p);}
            }
        }
        catch(DllNotFoundException){Name="";}
        catch(EntryPointNotFoundException){Name="";}
        finally{if(factory!=IntPtr.Zero)Marshal.Release(factory);}
    }
    public void Dispose()
    {
        if(Handle!=IntPtr.Zero){Marshal.Release(Handle);Handle=IntPtr.Zero;}
    }
}
