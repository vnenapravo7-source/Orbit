using System;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Microsoft.Win32;

// The compatibility camera is a separate, local DirectShow endpoint.
// An enumerator or a web browser probing it must not receive camera pixels.
// Permission is scoped to a single process lifetime and a single broadcast.
sealed class DirectConsent
{
    internal sealed class Viewer
    {
        internal readonly uint Pid;
        internal readonly long Started;
        internal readonly string Path;
        internal Viewer(uint pid,long started,string path){Pid=pid;Started=started;Path=path;}
        internal bool Same(Viewer peer)
        {
            return peer!=null && peer.Pid==Pid && peer.Started==Started &&
                String.Equals(peer.Path,Path,StringComparison.OrdinalIgnoreCase);
        }
        internal string Title{get{return System.IO.Path.GetFileName(Path)+" · PID "+Pid;}}
    }
    readonly object gate=new object();
    Viewer pending,granted,denied;
    readonly Action<string> changed;
    internal DirectConsent(Action<string> notify){changed=notify;}
    internal Viewer Pending{get{lock(gate)return pending;}}
    internal Viewer Granted{get{lock(gate)return granted;}}

    // Resolve the identity from the named-pipe endpoint, never from a
    // process name or ID supplied in the video request.
    [DllImport("kernel32.dll")]
    static extern SafeProcessHandle OpenProcess(uint access,bool inherit,uint pid);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]
    static extern bool QueryFullProcessImageName(SafeProcessHandle process,uint flags,StringBuilder name,ref int length);
    [DllImport("kernel32.dll")]
    static extern bool GetProcessTimes(SafeProcessHandle process,out long created,out long exited,out long kernel,out long user);
    [DllImport("kernel32.dll")]
    static extern uint WaitForSingleObject(SafeProcessHandle process,uint milliseconds);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int GetPackageFamilyName(SafeProcessHandle process,ref uint length,IntPtr name);
    [DllImport("kernel32.dll")]
    static extern uint GetCurrentProcessId();
    [DllImport("kernel32.dll")]
    static extern bool ProcessIdToSessionId(uint pid,out uint id);
    [DllImport("advapi32.dll")]
    static extern bool OpenProcessToken(SafeProcessHandle process,uint access,out SafeAccessTokenHandle token);

    internal static Viewer Identify(uint pid,uint session)
    {
        uint ours,actual;
        if(pid==0 || pid==GetCurrentProcessId() || session==0 ||
           !ProcessIdToSessionId(GetCurrentProcessId(),out ours) || ours!=session ||
           !ProcessIdToSessionId(pid,out actual) || actual!=session)return null;
        using(var handle=OpenProcess(0x101000,false,pid)) // SYNCHRONIZE | QUERY_LIMITED_INFORMATION
        {
            if(handle.IsInvalid)return null;
            long time,exited,kernel,user;
            if(!GetProcessTimes(handle,out time,out exited,out kernel,out user) || time<=0)return null;
            // Only unpackaged desktop apps. Packaged apps require per-app
            // capability broker decisions and must use the Windows camera.
            uint required=0;
            if(GetPackageFamilyName(handle,ref required,IntPtr.Zero)!=15700)return null; // APPMODEL_ERROR_NO_PACKAGE
            SafeAccessTokenHandle token;
            if(!OpenProcessToken(handle,8,out token))return null; // TOKEN_QUERY
            using(token)
            using(var target=new WindowsIdentity(token.DangerousGetHandle()))
            using(var self=WindowsIdentity.GetCurrent())
                if(self.User==null || !self.User.Equals(target.User))return null;
            int length=32768;
            var name=new StringBuilder(length);
            if(!QueryFullProcessImageName(handle,0,name,ref length))return null;
            string path=name.ToString();
            if(length<4 || !Path.IsPathRooted(path) || path[1]!=':' || String.IsNullOrEmpty(Path.GetFileName(path)))return null;
            return WaitForSingleObject(handle,0)==258?new Viewer(pid,time,path):null;
        }
    }

    // Only read Windows policy. Explicit denial always wins, including
    // desktop-wide settings and the per-process camera capability.
    internal static bool AllowedValue(object value)
    {return value==null || String.Equals(value as string,"Allow",StringComparison.OrdinalIgnoreCase);}
    static object Value(RegistryKey parent,string path,string name)
    {
        using(var key=parent.OpenSubKey(path))
            return key==null?null:key.GetValue(name,null,RegistryValueOptions.DoNotExpandEnvironmentNames);
    }
    internal static bool Allowed(string executable=null)
    {
        const string cam=@"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\webcam";
        const string apps=cam+@"\NonPackaged";
        using(var machine=RegistryKey.OpenBaseKey(RegistryHive.LocalMachine,RegistryView.Registry64))
        using(var user=RegistryKey.OpenBaseKey(RegistryHive.CurrentUser,RegistryView.Registry64))
        {
            object hardware=Value(machine,@"SOFTWARE\Policies\Microsoft\Camera","AllowCamera");
            object software=Value(machine,@"SOFTWARE\Policies\Microsoft\Windows\AppPrivacy","LetAppsAccessCamera");
            if(hardware!=null && !object.Equals(hardware,1))return false;
            if(software!=null && !object.Equals(software,0) && !object.Equals(software,1))return false;
            foreach(var root in new[]{machine,user})
            {
                if(!AllowedValue(Value(root,cam,"Value")) || !AllowedValue(Value(root,apps,"Value")))return false;
                if(executable!=null && !AllowedValue(Value(root,apps+@"\"+executable.Replace('\\','#'),"Value")))return false;
            }
        }
        return true;
    }
    internal static void Require(string executable=null)
    {
        if(!Allowed(executable))throw new UnauthorizedAccessException("Доступ к камере запрещён в Windows. Передача остановлена.");
    }

    internal bool Request(Viewer item)
    {
        lock(gate)
        {
            if(item==null || item.Pid==0 || item.Started<=0 || String.IsNullOrEmpty(item.Path))return false;
            if(item.Same(granted))return true;
            if(item.Same(denied) || item.Same(pending))return false;
            // Do not change the identity behind an already visible button.
            if(pending!=null)return false;
            pending=item;
        }
        changed("Подтвердите доступ к видео в разделе «Передача видео».");
        return false;
    }
    internal bool Decide(Viewer shown,bool allow)
    {
        lock(gate)
        {
            if(shown==null || pending!=shown)return false;
            pending=null;
            if(allow){granted=shown;denied=null;}
            else denied=shown;
            return true;
        }
    }
    internal bool IsGranted(Viewer item)
    {
        lock(gate)return item!=null && item.Same(granted);
    }
    internal void Revoke()
    {
        lock(gate){granted=null;pending=null;denied=null;}
    }
}
