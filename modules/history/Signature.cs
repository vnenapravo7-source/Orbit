using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

enum SignatureStatus { Unknown, Trusted, Unsigned, Untrusted }

sealed class SignatureCache
{
    const int Capacity=256;
    static readonly long Minute=Stopwatch.Frequency*60L;
    readonly object gate=new object();
    readonly Dictionary<string,Entry> entries=new Dictionary<string,Entry>(StringComparer.OrdinalIgnoreCase);
    readonly Func<string,SafeFileHandle,SignatureStatus> verify;
    readonly Func<long> time;
    sealed class Entry
    {
        internal FileIdentity File;
        internal SignatureStatus Status;
        internal long Checked,Expires;
    }

    internal SignatureCache():this(WindowsTrust.Verify,Stopwatch.GetTimestamp) {}
    internal SignatureCache(Func<string,SafeFileHandle,SignatureStatus> verifier,Func<long> clock)
    {
        verify=verifier;
        time=clock;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FileIdentity : IEquatable<FileIdentity>
    {
        internal uint Attributes,CreatedLow,CreatedHigh,AccessedLow,AccessedHigh,WrittenLow,WrittenHigh;
        internal uint Volume,LengthHigh,LengthLow,Links,IndexHigh,IndexLow;
        internal long Length { get {return ((long)LengthHigh<<32)|LengthLow;} }
        public bool Equals(FileIdentity other)
        {
            return Volume==other.Volume && IndexHigh==other.IndexHigh && IndexLow==other.IndexLow &&
                LengthHigh==other.LengthHigh && LengthLow==other.LengthLow &&
                CreatedHigh==other.CreatedHigh && CreatedLow==other.CreatedLow &&
                WrittenHigh==other.WrittenHigh && WrittenLow==other.WrittenLow;
        }
    }

    [DllImport("kernel32.dll")] static extern bool GetFileInformationByHandle(SafeFileHandle file,out FileIdentity identity);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern uint GetFinalPathNameByHandle(
        SafeFileHandle file,StringBuilder path,uint size,uint flags);

    internal static bool LocalExecutable(string path)
    {
        if(String.IsNullOrEmpty(path) || path.Length>32760 || !path.EndsWith(".exe",StringComparison.OrdinalIgnoreCase) ||
           path.Length<7 || !Char.IsLetter(path[0]) || path[1]!=':' || path[2]!='\\' || path.IndexOf(':',2)>=0)
            return false;
        try
        {
            var drive=new DriveInfo(Path.GetPathRoot(path));
            return drive.DriveType!=DriveType.Network && drive.DriveType!=DriveType.Unknown && drive.DriveType!=DriveType.NoRootDirectory;
        }
        catch(ArgumentException) { return false; }
        catch(IOException) { return false; }
        catch(UnauthorizedAccessException) { return false; }
    }

    internal SignatureStatus Check(string path)
    {
        if(!LocalExecutable(path))return SignatureStatus.Unknown;
        try
        {
            // Lock out replacement or writes during verification, and
            // reject a local path resolving into a remote location.
            using(var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                var final=new StringBuilder(32768);
                uint length=GetFinalPathNameByHandle(file.SafeFileHandle,final,(uint)final.Capacity,0);
                if(length==0 || length>=final.Capacity)return SignatureStatus.Unknown;
                const string prefix=@"\\?\";
                string absolute=final.ToString();
                if(!absolute.StartsWith(prefix,StringComparison.Ordinal))return SignatureStatus.Unknown;
                absolute=absolute.Substring(prefix.Length);
                FileIdentity stamp;
                if(!LocalExecutable(absolute) || !GetFileInformationByHandle(file.SafeFileHandle,out stamp) ||
                   stamp.Length<=0 || stamp.Length>512*1024*1024 || (stamp.Attributes&(uint)FileAttributes.Directory)!=0)
                    return SignatureStatus.Unknown;

                long now=time();
                lock(gate)
                {
                    Entry found;
                    if(entries.TryGetValue(absolute,out found) && now<=found.Expires && now>=found.Checked &&
                       found.File.Equals(stamp))return found.Status;
                }
                var status=verify(absolute,file.SafeFileHandle);
                lock(gate)
                {
                    if(entries.Count>=Capacity && !entries.ContainsKey(absolute))
                        entries.Remove(entries.OrderBy(item=>item.Value.Checked).First().Key);
                    entries[absolute]=new Entry { File=stamp,Status=status,Checked=now,
                        Expires=now+(status==SignatureStatus.Unknown?Minute/2:15*Minute) };
                }
                return status;
            }
        }
        catch(ArgumentException) { return SignatureStatus.Unknown; }
        catch(IOException) { return SignatureStatus.Unknown; }
        catch(UnauthorizedAccessException) { return SignatureStatus.Unknown; }
        catch(Win32Exception) { return SignatureStatus.Unknown; }
        catch(DllNotFoundException) { return SignatureStatus.Unknown; }
        catch(EntryPointNotFoundException) { return SignatureStatus.Unknown; }
    }
}

static class WindowsTrust
{
    static readonly Guid GenericVerify=new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
    const int NoSignature=unchecked((int)0x800b0100);

    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct FileInfo
    {
        internal uint Size;
        [MarshalAs(UnmanagedType.LPWStr)] internal string Path;
        internal IntPtr File,KnownSubject;
    }
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct CatalogInfo
    {
        internal uint Size,Version;
        [MarshalAs(UnmanagedType.LPWStr)] internal string Catalog,Tag,Member;
        internal IntPtr File,Hash;
        internal uint HashLength;
        internal IntPtr CatalogContext,Admin;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct TrustData
    {
        internal uint Size;
        internal IntPtr Callback,Client;
        internal uint UI,Revocation,Choice;
        internal IntPtr Subject;
        internal uint StateAction;
        internal IntPtr State,URL;
        internal uint ProviderFlags,Context;
        internal IntPtr SignatureSettings;
    }
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct CatalogPath
    {
        internal uint Size;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=260)] internal string Path;
    }

    [DllImport("wintrust.dll",ExactSpelling=true)] static extern int WinVerifyTrust(
        IntPtr window,ref Guid action,ref TrustData data);
    [DllImport("wintrust.dll",CharSet=CharSet.Unicode,ExactSpelling=true)] static extern bool CryptCATAdminAcquireContext2(
        out IntPtr admin,IntPtr subsystem,[MarshalAs(UnmanagedType.LPWStr)] string hash,IntPtr policy,uint flags);
    [DllImport("wintrust.dll",ExactSpelling=true)] static extern bool CryptCATAdminReleaseContext(IntPtr admin,uint flags);
    [DllImport("wintrust.dll",ExactSpelling=true)] static extern bool CryptCATAdminCalcHashFromFileHandle2(
        IntPtr admin,SafeFileHandle file,ref uint size,[Out] byte[] hash,uint flags);
    [DllImport("wintrust.dll",ExactSpelling=true)] static extern IntPtr CryptCATAdminEnumCatalogFromHash(
        IntPtr admin,byte[] hash,uint size,uint flags,ref IntPtr previous);
    [DllImport("wintrust.dll",ExactSpelling=true)] static extern bool CryptCATCatalogInfoFromContext(
        IntPtr catalog,ref CatalogPath info,uint flags);
    [DllImport("wintrust.dll",ExactSpelling=true)] static extern bool CryptCATAdminReleaseCatalogContext(
        IntPtr admin,IntPtr catalog,uint flags);

    static int Trust<T>(T subject,uint choice) where T:struct
    {
        IntPtr pointer=Marshal.AllocHGlobal(Marshal.SizeOf(typeof(T)));
        bool marshalled=false;
        try
        {
            Marshal.StructureToPtr(subject,pointer,false);
            marshalled=true;
            var data=new TrustData {
                Size=(uint)Marshal.SizeOf(typeof(TrustData)),UI=2,Choice=choice,Subject=pointer,StateAction=1,
                // Use cached trust information only. No UI, downloads or
                // network revocation checks from a launch notification.
                ProviderFlags=0x1000
            };
            var action=GenericVerify;
            try { return WinVerifyTrust(new IntPtr(-1),ref action,ref data); }
            finally
            {
                if(data.State!=IntPtr.Zero)
                {
                    data.StateAction=2;
                    WinVerifyTrust(new IntPtr(-1),ref action,ref data);
                }
            }
        }
        finally
        {
            if(marshalled)Marshal.DestroyStructure(pointer,typeof(T));
            Marshal.FreeHGlobal(pointer);
        }
    }

    internal static SignatureStatus Classify(int result)
    {
        switch(unchecked((uint)result))
        {
            case 0: return SignatureStatus.Trusted;
            case 0x800b0100: return SignatureStatus.Unsigned;
            case 0x80096010: // bad digest
            case 0x800b0101: // expired
            case 0x800b0109: // unknown root
            case 0x800b010c: // revoked
            case 0x800b0111: // explicit distrust
            case 0x800b0004: // subject not trusted
                return SignatureStatus.Untrusted;
            default: return SignatureStatus.Unknown;
        }
    }

    static SignatureStatus Catalog(string path,SafeFileHandle file,string algorithm)
    {
        IntPtr admin;
        if(!CryptCATAdminAcquireContext2(out admin,IntPtr.Zero,algorithm,IntPtr.Zero,0))
            return SignatureStatus.Unknown;
        try
        {
            uint size=0;
            CryptCATAdminCalcHashFromFileHandle2(admin,file,ref size,null,0);
            if(size==0 || size>64)return SignatureStatus.Unknown;
            var hash=new byte[size];
            if(!CryptCATAdminCalcHashFromFileHandle2(admin,file,ref size,hash,0) || size!=hash.Length)
                return SignatureStatus.Unknown;
            IntPtr previous=IntPtr.Zero;
            var catalog=CryptCATAdminEnumCatalogFromHash(admin,hash,size,0,ref previous);
            if(catalog==IntPtr.Zero)return SignatureStatus.Unsigned;
            try
            {
                var info=new CatalogPath { Size=(uint)Marshal.SizeOf(typeof(CatalogPath)) };
                if(!CryptCATCatalogInfoFromContext(catalog,ref info,0) || String.IsNullOrEmpty(info.Path))
                    return SignatureStatus.Unknown;
                var pinned=GCHandle.Alloc(hash,GCHandleType.Pinned);
                try
                {
                    return Classify(Trust(new CatalogInfo {
                        Size=(uint)Marshal.SizeOf(typeof(CatalogInfo)),Catalog=info.Path,
                        Tag=BitConverter.ToString(hash).Replace("-",""),Member=path,Admin=admin,
                        File=file.DangerousGetHandle(),Hash=pinned.AddrOfPinnedObject(),HashLength=size
                    },2));
                }
                finally { pinned.Free(); }
            }
            finally { CryptCATAdminReleaseCatalogContext(admin,catalog,0); }
        }
        finally { CryptCATAdminReleaseContext(admin,0); }
    }

    internal static SignatureStatus Verify(string path,SafeFileHandle file)
    {
        int result=Trust(new FileInfo {
            Size=(uint)Marshal.SizeOf(typeof(FileInfo)),Path=path,File=file.DangerousGetHandle()
        },1);
        if(result!=NoSignature)return Classify(result);
        var sha256=Catalog(path,file,"SHA256");
        if(sha256==SignatureStatus.Trusted)return sha256;
        var sha1=Catalog(path,file,"SHA1");
        if(sha1==SignatureStatus.Trusted)return sha1;
        if(sha256==SignatureStatus.Untrusted || sha1==SignatureStatus.Untrusted)return SignatureStatus.Untrusted;
        if(sha256==SignatureStatus.Unsigned && sha1==SignatureStatus.Unsigned)return SignatureStatus.Unsigned;
        return SignatureStatus.Unknown;
    }
}
