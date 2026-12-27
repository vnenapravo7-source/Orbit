// Optional, per-scaler SIMD backend. No installation, global DLL search path
// changes or execution from the downloadable model directory.
using System;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

sealed unsafe class RaisrNative : IDisposable
{
    internal const string Resource="sTools.Raisr.bin";
    const int MaxDll=512*1024;
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern IntPtr LoadLibraryExW(string path,IntPtr file,int flags);
    [DllImport("kernel32.dll",CharSet=CharSet.Ansi,ExactSpelling=true)]
    static extern IntPtr GetProcAddress(IntPtr library,string function);
    [DllImport("kernel32.dll")] static extern bool FreeLibrary(IntPtr library);

    // Keep in sync with tools/raisr/lib.rs, repr(C), x64 only.
    [StructLayout(LayoutKind.Sequential)]
    internal struct Stripe
    {
        public float* Source,Result;
        public byte* Valid;
        public float* Filters,Scratch;
        public byte* Pixels;
        public int Stride,Width,Height,Phases,First,End,Strength,Stage;
        public float StrengthLow,StrengthHigh,CoherenceLow,CoherenceHigh;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Resize
    {
        public byte* Input,Output;
        public int* Columns,Rows;
        public float* Source,Result;
        public byte* Valid;
        public int InputStride,OutputStride,InputWidth,InputHeight,Width,Height,First,End;
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Supported();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int Execute(ref Stripe job);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int Resample(ref Resize job);
    internal Execute Batch;
    internal Resample Interpolate,InterpolateExact;
    internal float[] Filters;
    IntPtr module;
    string path;
    FileStream locked;

    static bool Valid(Stream file,byte[] hash)
    {
        file.Position=0;
        using(var sha=SHA256.Create())
        {
            byte[] digest=sha.ComputeHash(file);
            for(int i=0;i<digest.Length;i++)if(digest[i]!=hash[i])return false;
            return true;
        }
    }
    // A fixed SHA-256 prefix covers the uncompressed payload. Check both the
    // in-memory image before writing it and the deny-write handle before load.
    internal static byte[] Unpack(Stream resource,out byte[] hash)
    {
        if(resource.Length<64 || resource.Length>200*1024)throw new InvalidDataException("RAISR resource length.");
        using(var reader=new BinaryReader(resource))
        using(var target=new MemoryStream())
        {
            hash=reader.ReadBytes(32);
            using(var zip=new GZipStream(resource,CompressionMode.Decompress,true))
            {
                var chunk=new byte[16384];
                int n;
                while((n=zip.Read(chunk,0,chunk.Length))>0)
                {
                    if(target.Length+n>MaxDll)throw new InvalidDataException("RAISR resource too large.");
                    target.Write(chunk,0,n);
                }
            }
            if(target.Length<1024 || !Valid(target,hash))throw new InvalidDataException("RAISR resource checksum.");
            return target.ToArray();
        }
    }
    bool Open(Stream resource,float[] weights)
    {
        string temp=Path.GetFullPath(Path.GetTempPath());
        if(!Path.IsPathRooted(temp) || temp.StartsWith(@"\\",StringComparison.Ordinal))return false;
        for(var dir=new DirectoryInfo(temp);dir!=null;dir=dir.Parent)
            if((dir.Attributes&FileAttributes.ReparsePoint)!=0)return false;
        byte[] hash;
        var binary=Unpack(resource,out hash);
        string file=Path.Combine(temp,"sTools-raisr-"+Guid.NewGuid().ToString("N")+".dll");
        using(var output=File.Open(file,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {
            path=file;
            output.Write(binary,0,binary.Length);
        }
        locked=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(locked.Length!=binary.Length || (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0 || !Valid(locked,hash))
            throw new InvalidDataException("RAISR DLL checksum.");
        module=LoadLibraryExW(path,IntPtr.Zero,0x800); // LOAD_LIBRARY_SEARCH_SYSTEM32
        if(module==IntPtr.Zero)throw new Win32Exception(Marshal.GetLastWin32Error());
        var check=GetProcAddress(module,"stools_raisr_supported");
        var batch=GetProcAddress(module,"stools_raisr_batch");
        var resize=GetProcAddress(module,"stools_raisr_resize");
        if(check==IntPtr.Zero || batch==IntPtr.Zero || resize==IntPtr.Zero)
            throw new EntryPointNotFoundException("RAISR");
        if(((Supported)Marshal.GetDelegateForFunctionPointer(check,typeof(Supported)))()!=1)return false;
        Batch=(Execute)Marshal.GetDelegateForFunctionPointer(batch,typeof(Execute));
        Interpolate=(Resample)Marshal.GetDelegateForFunctionPointer(resize,typeof(Resample));
        var exact=GetProcAddress(module,"stools_raisr_resize_exact2");
        if(exact!=IntPtr.Zero)InterpolateExact=(Resample)Marshal.GetDelegateForFunctionPointer(exact,typeof(Resample));
        // AVX2 reads eight taps, then an overlapping group of four. The
        // repeated eighth sample has zero weight in the second group.
        Filters=new float[weights.Length/11*12];
        for(int p=0,q=0;p<weights.Length;p+=11,q+=12)
        {
            Array.Copy(weights,p,Filters,q,8);
            Array.Copy(weights,p+8,Filters,q+9,3);
        }
        return true;
    }
    internal static RaisrNative TryOpen(float[] weights)
    {
        if(Environment.OSVersion.Platform!=PlatformID.Win32NT || IntPtr.Size!=8 ||
           Marshal.SizeOf(typeof(Stripe))!=96 || Marshal.SizeOf(typeof(Resize))!=88)return null;
        using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream(Resource))
        {
            if(stream==null)return null;
            var instance=new RaisrNative();
            bool usable=false;
            try
            {
                usable=instance.Open(stream,weights);
                return usable?instance:null;
            }
            catch(Exception e)
            {
                if(!(e is IOException || e is UnauthorizedAccessException || e is Win32Exception ||
                     e is InvalidDataException || e is EntryPointNotFoundException || e is BadImageFormatException ||
                     e is System.Security.SecurityException || e is NotSupportedException))throw;
                Console.Error.WriteLine("RAISR CPU fallback: "+e.Message);
                return null;
            }
            finally { if(!usable)instance.Dispose(); }
        }
    }
    public void Dispose()
    {
        Batch=null;
        Interpolate=InterpolateExact=null;
        Filters=null;
        if(module!=IntPtr.Zero){FreeLibrary(module);module=IntPtr.Zero;}
        if(locked!=null){locked.Dispose();locked=null;}
        if(path!=null)
        {
            try {File.Delete(path);}
            catch(IOException e){Console.Error.WriteLine("RAISR cleanup: "+e.Message);}
            catch(UnauthorizedAccessException e){Console.Error.WriteLine("RAISR cleanup: "+e.Message);}
            path=null;
        }
    }
}
