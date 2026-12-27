using System;
using System.Runtime.InteropServices;

// Only IAudioEndpointVolume is activated after a confirmed visual gesture.
// No audio capture stream, polling thread or reference microphone.
static class DefaultMicrophone
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class Endpoints {}
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IEndpoints
    {
        void Enumerate(int direction,int mask,out IntPtr endpoints);
        void GetDefaultAudioEndpoint(int direction,int role,out IEndpoint endpoint);
        void Device([MarshalAs(UnmanagedType.LPWStr)] string name,out IEndpoint endpoint);
    }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IEndpoint
    {
        void Activate(ref Guid iid, uint cls,IntPtr options,[MarshalAs(UnmanagedType.IUnknown)] out object value);
        void Properties(int access,out IntPtr store);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }
    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IVolume
    {
        void Register();
        void Unregister();
        void Channels();
        void SetMaster();
        void SetMasterScalar();
        void GetMaster();
        void GetMasterScalar();
        void SetChannel();
        void SetChannelScalar();
        void GetChannel();
        void GetChannelScalar();
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute,IntPtr context);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }
    static void Release(object obj){if(obj!=null)Marshal.ReleaseComObject(obj);}
    static string DefaultId(IEndpoints devices)
    {
        IEndpoint current;
        devices.GetDefaultAudioEndpoint(1,1,out current);
        try {string id;current.GetId(out id);return id;}
        finally {Release(current);}
    }
    internal static bool? Toggle(Func<bool> read,Action<bool> apply,Func<bool> current)
    {
        bool target=!read();
        if(!current())return null;
        apply(target);
        bool actual=read();
        if(actual!=target)throw new InvalidOperationException("Windows не подтвердила состояние микрофона.");
        return actual;
    }

    internal static bool? ToggleDefault(Func<bool> current)
    {
        if(!current())return null;
        var devices=(IEndpoints)new Endpoints();
        IEndpoint endpoint=null;
        object raw=null;
        try
        {
            devices.GetDefaultAudioEndpoint(1,1,out endpoint);
            string id;
            endpoint.GetId(out id);
            var guid=typeof(IVolume).GUID;
            endpoint.Activate(ref guid,23,IntPtr.Zero,out raw);
            var volume=(IVolume)raw;
            return Toggle(delegate{bool muted;volume.GetMute(out muted);return muted;},
                muted=>volume.SetMute(muted,IntPtr.Zero),()=>current() && DefaultId(devices)==id);
        }
        finally {Release(raw);Release(endpoint);Release(devices);}
    }
}
