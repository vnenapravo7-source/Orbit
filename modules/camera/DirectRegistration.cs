using System;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

// Per-user registration of the second COM class in the verified, installed
// source. All device-specific keys are volatile. A named lease prevents a
// competing sTools instance from removing an active session after a crash.
sealed class DirectRegistration : IDisposable
{
    internal const string Name="sTools Camera (DirectShow)";
    internal const string Id="{5C51CEB0-AA65-485B-9799-36E72BD33602}";
    const string Root=@"Software\Classes\CLSID\", Class=Root+Id,
        Category=@"{860BB310-5D01-11D0-BD3B-00A0C911CE86}",
        Instances=Category+@"\Instance", Instance=Root+Instances+@"\"+Id;
    Mutex lease;
    byte[] token;
    bool ownsClass,ownsDevice,ownsCategory,ownsInstances;
    DirectRegistration(){}
    internal static string PipeName(Guid channel){return "sTools.Direct."+channel.ToString("N");}
    static Mutex Lease()
    {
        bool created;
        using(var user=WindowsIdentity.GetCurrent())
        {
            var gate=new Mutex(false,@"Global\sTools.Direct."+user.User.Value,out created);
            if(created)return gate;
            gate.Dispose();
            return null;
        }
    }
    static RegistryKey User(){return RegistryKey.OpenBaseKey(RegistryHive.CurrentUser,RegistryView.Registry64);}
    static RegistryKey View(){return RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot,RegistryView.Registry64);}
    static IOException Conflict(){return new IOException("Windows не подтвердила регистрацию sTools Camera (DirectShow).");}
    static bool Exists(RegistryKey root,string path)
    {
        using(var key=root.OpenSubKey(path))return key!=null;
    }
    static string[] Children(RegistryKey root,string path)
    {
        using(var key=root.OpenSubKey(path))return key==null?new string[0]:key.GetSubKeyNames();
    }
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode)]
    static extern int RegCreateKeyEx(SafeRegistryHandle parent,string path,int reserved,IntPtr cls,
        int options,int access,IntPtr security,out SafeRegistryHandle key,out int disposition);
    static RegistryKey New(RegistryKey root,string path)
    {
        // Require REG_CREATED_NEW_KEY atomically. Never reuse an empty key
        // installed by somebody else between the discovery and create calls.
        int disposition;
        SafeRegistryHandle key;
        int code=RegCreateKeyEx(root.Handle,path,0,IntPtr.Zero,1,0x2011f,IntPtr.Zero,out key,out disposition);
        if(code!=0)throw new System.ComponentModel.Win32Exception(code);
        if(disposition!=1){key.Dispose();throw Conflict();}
        return RegistryKey.FromHandle(key,RegistryView.Registry64);
    }
    static bool Text(RegistryKey key,string name,string expected)
    {
        return key!=null && Object.Equals(key.GetValue(name,null,RegistryValueOptions.DoNotExpandEnvironmentNames),expected)
            && key.GetValueKind(name)==RegistryValueKind.String;
    }
    static bool Device(RegistryKey key)
    {
        return Text(key,"CLSID",Id) && Text(key,"FriendlyName",Name) && key.ValueCount==2 && key.SubKeyCount==0;
    }
    static byte[] Token(Guid channel,uint pid,uint session,uint format)
    {
        if(channel==Guid.Empty || pid==0 || session==0 || format>6)throw new ArgumentException();
        return channel.ToByteArray().Concat(BitConverter.GetBytes(pid)).Concat(BitConverter.GetBytes(session))
            .Concat(BitConverter.GetBytes(format)).ToArray();
    }
    internal static DirectRegistration Start(Guid channel,uint pid,uint session,uint format)
    {
        var item=new DirectRegistration{token=Token(channel,pid,session,format)};
        item.lease=Lease();
        if(item.lease==null)throw new IOException("sTools Camera (DirectShow) уже используется.");
        try
        {
            string path;
            if(VirtualSetup.Status(out path)!=VirtualSetup.Availability.Ready)throw Conflict();
            using(var user=User())
            using(var view=View())
            {
                Remove(user,null,true);
                if(Exists(user,Instance) || Exists(view,@"CLSID\"+Id) || Exists(view,@"CLSID\"+Instances+@"\"+Id))throw Conflict();
                var parents=Children(view,@"CLSID\"+Category);
                var before=Children(view,@"CLSID\"+Instances);
                using(var key=New(user,Class))
                {
                    item.ownsClass=true;
                    key.SetValue("",Name);
                    key.SetValue("Session",item.token);
                    using(var server=New(key,"InprocServer32"))
                    {
                        server.SetValue("",path);server.SetValue("ThreadingModel","Both");
                    }
                }
                if(!Exists(user,Root+Category))using(New(user,Root+Category))item.ownsCategory=true;
                if(!Exists(user,Root+Instances))using(New(user,Root+Instances))item.ownsInstances=true;
                using(var device=New(user,Instance))
                {
                    item.ownsDevice=true;
                    device.SetValue("FriendlyName",Name);
                    device.SetValue("CLSID",Id);
                }
                using(var server=view.OpenSubKey(@"CLSID\"+Id+@"\InprocServer32"))
                using(var device=view.OpenSubKey(@"CLSID\"+Instances+@"\"+Id))
                    if(!Text(server,"",path) || !Text(server,"ThreadingModel","Both") || !Device(device) ||
                        parents.Except(Children(view,@"CLSID\"+Category),StringComparer.OrdinalIgnoreCase).Any() ||
                        before.Except(Children(view,@"CLSID\"+Instances),StringComparer.OrdinalIgnoreCase).Any())
                        throw Conflict();
            }
            return item;
        }
        catch{item.Dispose();throw;}
    }
    static void Remove(RegistryKey root,byte[] expected,bool ownsDevice)
    {
        using(var key=root.OpenSubKey(Class))
        {
            if(key==null)return;
            var stored=key.GetValue("Session") as byte[];
            bool partial=expected!=null && (key.ValueCount==0 || (key.ValueCount==1 && Text(key,"",Name)));
            if(!partial && (!Text(key,"",Name) || stored==null || stored.Length!=28 || key.ValueCount!=2 ||
                (expected!=null && !expected.SequenceEqual(stored))))throw Conflict();
            using(var server=key.OpenSubKey("InprocServer32"))
            {
                if(key.SubKeyCount!=(server==null?0:1))throw Conflict();
                if(server!=null)
                {
                    bool path=VirtualSetup.IsSource(server.GetValue("",null,RegistryValueOptions.DoNotExpandEnvironmentNames)
                        as string,VirtualSetup.Destination()) && server.GetValueKind("")==RegistryValueKind.String;
                    bool pending=expected!=null && (server.ValueCount==0 || (server.ValueCount==1 && path));
                    if(server.SubKeyCount!=0 || (!pending && (!path || server.ValueCount!=2 ||
                        !Text(server,"ThreadingModel","Both"))))throw Conflict();
                }
            }
        }
        if(ownsDevice)
        {
            using(var device=root.OpenSubKey(Instance))
                if(device!=null && !Device(device) && !(expected!=null && device.SubKeyCount==0 &&
                    (device.ValueCount==0 || (device.ValueCount==1 && Text(device,"FriendlyName",Name)))))throw Conflict();
            root.DeleteSubKey(Instance,false);
        }
        root.DeleteSubKey(Class+@"\InprocServer32",false);
        root.DeleteSubKey(Class,false);
    }
    static void Empty(RegistryKey root,string path)
    {
        using(var key=root.OpenSubKey(path))
            if(key==null || key.SubKeyCount!=0 || key.ValueCount!=0)return;
        root.DeleteSubKey(path,false);
    }
    internal static void Cleanup()
    {
        using(var gate=Lease())
            if(gate!=null)using(var user=User())Remove(user,null,true);
    }
    public void Dispose()
    {
        var gate=Interlocked.Exchange(ref lease,null);
        if(gate==null)return;
        using(gate)
        using(var user=User())
        {
            if(ownsClass)Remove(user,token,ownsDevice);
            if(ownsInstances)Empty(user,Root+Instances);
            if(ownsCategory)Empty(user,Root+Category);
        }
    }
}
