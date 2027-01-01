using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Linq;
using System.Threading.Tasks;

// DirectShow's in-box RGB converter and Sample Grabber. Only pull frames while a
// user-visible preview is running. All graph calls stay on the owning STA.
public sealed partial class VideoInput : IDisposable
{
    [ComImport, Guid("29840822-5B84-11D0-BD3B-00A0C911CE86"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface Devices
    {
        [PreserveSig]
        int Create(ref Guid category, out IEnumMoniker list, int flags);
    }
    [ComImport, Guid("55272A00-42CB-11CE-8135-00AA004BB851"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface Bag
    {
        void Read([MarshalAs(UnmanagedType.LPWStr)] string key, [MarshalAs(UnmanagedType.Struct)] out object value,
                  IntPtr log);
    }
    [ComImport, Guid("56A86895-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface Filter
    {
    }
    [ComImport, Guid("56A868A9-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface Graph
    {
        void AddFilter(Filter filter, [MarshalAs(UnmanagedType.LPWStr)] string name);
    }
    [ComImport, Guid("93E5A4E0-2D50-11D2-ABFA-00A0C9C6E38D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface Builder
    {
        void SetFiltergraph(Graph graph);
        void GetGraph();
        void SetOutput();
        [PreserveSig]
        int Find(ref Guid category, ref Guid type, Filter source, ref Guid iid,
                 [MarshalAs(UnmanagedType.Interface)] out StreamConfig config);
        void RenderStream(ref Guid category, ref Guid type, [MarshalAs(UnmanagedType.IUnknown)] object source,
                          Filter transform, Filter sink);
    }
    [ComImport, Guid("56A868B1-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface Playback
    {
        void Run();
        void Pause();
        void Stop();
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Media
    {
        public Guid type, subtype;
        public int fixedSize, temporalCompression, size;
        public Guid format;
        public IntPtr unknown;
        public int length;
        public IntPtr data;
    }
    [ComImport, Guid("6B652FFF-11FE-4FCE-92AD-0266B5D7C78F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface Grab
    {
        void OneShot(int on);
        void SetType(ref Media type);
        void Connected(out Media type);
        void Buffer(int on);
        [PreserveSig]
        int Current(ref int bytes, IntPtr data);
        void GetCurrentSample();
        void Callback(Samples callback, int method);
    }
    [ComVisible(true), Guid("0579154A-2B53-4994-B0D0-E773148EFF85"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface Samples
    {
        [PreserveSig] int SampleCB(double seconds, IntPtr sample);
        [PreserveSig] int BufferCB(double seconds, IntPtr data, int bytes);
    }
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class Signal : Samples
    {
        internal Action<IntPtr,int> Ready;
        public int SampleCB(double seconds, IntPtr sample) { return 0; }
        public int BufferCB(double seconds, IntPtr data, int bytes)
        {
            var fn=Ready;
            if (fn!=null) fn(data,bytes);
            return 0;
        }
    }
    [ComImport, Guid("C6E13340-30AC-11D0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface StreamConfig
    {
        [PreserveSig] int SetFormat(IntPtr media);
        [PreserveSig] int GetFormat(out IntPtr media);
        [PreserveSig] int GetNumberOfCapabilities(out int count, out int size);
        [PreserveSig] int GetStreamCaps(int index, out IntPtr media, IntPtr caps);
    }
    sealed class Mode
    {
        public int Index;
        public Guid Subtype;
        public long Interval, Score;
        public bool NativeRate,Compressed;
    }
    // VIDEO_STREAM_CONFIG_CAPS intervals are 100 ns units. The media type frequently
    // describes the slow preview rate even when the pin also advertises 30/60.
    internal static long RequestedInterval(long usual, long fastest, long slowest, int fps)
    {
        if (fps<1 || fps>240) return 0;
        if (fastest<=0 || slowest<fastest || slowest>1000000000L) return usual;
        return Math.Max(fastest,Math.Min(slowest,(long)Math.Round(10000000.0/fps)));
    }
    internal static long ModeScore(int width,int height,long interval,int fps,int requestedHeight,bool qualityFirst=false)
    {
        if (width<160 || height<120 || width>3840 || height>2160 || interval<41666 || interval>2000000)
            return Int64.MinValue;
        int rate=(int)Math.Round(10000000.0/interval);
        int targetWidth=requestedHeight*16/9;
        // Priority applies only when opening the physical device. Never
        // renegotiate a running stream while a call or recording is active.
        if(qualityFirst)return -(long)Math.Abs(height-requestedHeight)*1000000000L -
             Math.Abs(width-targetWidth)*10000L - Math.Abs(rate-fps);
        // Prefer requested FPS first. Within a match, choose closest dimensions.
        return -(long)Math.Abs(rate-fps)*1000000000L -
             Math.Abs(height-requestedHeight)*100000L - Math.Abs(width-targetWidth)*10L;
    }
    static void FreeMedia(IntPtr ptr,Media m)
    {
        if (m.data!=IntPtr.Zero) Marshal.FreeCoTaskMem(m.data);
        if (m.unknown!=IntPtr.Zero) Marshal.Release(m.unknown);
        Marshal.FreeCoTaskMem(ptr);
    }
    void SelectMode(Builder b, Guid capture, Guid video, Guid info, int target, int requestedHeight,bool qualityFirst)
    {
        Guid iid = typeof(StreamConfig).GUID;
        StreamConfig cfg;
        if (b.Find(ref capture, ref video, (Filter)source, ref iid, out cfg) != 0 || cfg == null)
            return;
        try { ChooseMode(cfg,info,target,requestedHeight,qualityFirst); }
        finally { Release(cfg); }
    }
    static readonly Guid Info2=new Guid("F72A76A0-EB0A-11D0-ACE4-0000C0CC16BA");
    Guid rejectedSubtype;
    bool alternate;
    static long ReadBack(StreamConfig cfg,Guid info,int target,int requestedHeight,bool qualityFirst)
    {
        IntPtr ptr;
        if(cfg.GetFormat(out ptr)!=0 || ptr==IntPtr.Zero)return Int64.MinValue;
        var m=(Media)Marshal.PtrToStructure(ptr,typeof(Media));
        try
        {
            int header=m.format==info?48:m.format==Info2?72:0;
            if(m.data==IntPtr.Zero || header==0 || m.length<header+40)return Int64.MinValue;
            int h=Marshal.ReadInt32(m.data,header+8);
            return h==Int32.MinValue?Int64.MinValue:ModeScore(Marshal.ReadInt32(m.data,header+4),
                Math.Abs(h),Marshal.ReadInt64(m.data,40),target,requestedHeight,qualityFirst);
        }
        finally { FreeMedia(ptr,m); }
    }
    static bool SetMode(StreamConfig cfg,IntPtr caps,Mode mode)
    {
        IntPtr ptr;
        if(cfg.GetStreamCaps(mode.Index,out ptr,caps)!=0 || ptr==IntPtr.Zero)return false;
        var m=(Media)Marshal.PtrToStructure(ptr,typeof(Media));
        try
        {
            if(m.data==IntPtr.Zero || m.length<48 || m.subtype!=mode.Subtype)return false;
            Marshal.WriteInt64(m.data,40,mode.Interval);
            return cfg.SetFormat(ptr)==0;
        }
        finally { FreeMedia(ptr,m); }
    }
    void ChooseMode(StreamConfig cfg,Guid info,int target,int requestedHeight,bool qualityFirst)
    {
        IntPtr caps = IntPtr.Zero;
        try
        {
            int length, size;
            if (cfg.GetNumberOfCapabilities(out length, out size) != 0 || size < 1 || size > 65536 || length > 4096)
                return;
            caps = Marshal.AllocCoTaskMem(size);
            var modes = new List<Mode>();
            for (int i = 0; i < length; i++)
            {
                IntPtr ptr;
                if (cfg.GetStreamCaps(i, out ptr, caps) != 0 || ptr == IntPtr.Zero)
                    continue;
                var m = (Media)Marshal.PtrToStructure(ptr, typeof(Media));
                try
                {
                    if (m.data==IntPtr.Zero || (rejectedSubtype!=Guid.Empty && m.subtype==rejectedSubtype)) continue;
                    int header=m.format==info ? 48 : m.format==Info2 ? 72 : 0;
                    if (header==0 || m.length<header+40) continue;
                    int w=Marshal.ReadInt32(m.data,header+4), h=Marshal.ReadInt32(m.data,header+8);
                    if (h==Int32.MinValue) continue;
                    h=Math.Abs(h);
                    long usual=Marshal.ReadInt64(m.data,40);
                    long optimal=size>=128 ? RequestedInterval(usual,Marshal.ReadInt64(caps,104),
                                                              Marshal.ReadInt64(caps,112),target) : usual;
                    foreach (long interval in new[]{optimal,usual}.Distinct())
                    {
                        long score=ModeScore(w,h,interval,target,requestedHeight,qualityFirst);
                        if (score!=Int64.MinValue)
                            modes.Add(new Mode{Index=i,Subtype=m.subtype,Interval=interval,Score=score,NativeRate=interval==usual,
                                Compressed=(long)w*h*10000000/interval>=50000000 &&
                                    m.subtype==new Guid("47504A4D-0000-0010-8000-00AA00389B71")});
                    }
                }
                finally { FreeMedia(ptr,m); }
            }
            // Prefer a supported MJPG profile over equivalent raw UVC modes
            // that can silently stall on a shared/low-bandwidth USB bus.
            Mode best=null,last=null;
            long scoreBest=Int64.MinValue;
            int accepted=0,probes=0;
            foreach (var mode in modes.OrderByDescending(option=>option.Score)
                .ThenByDescending(option=>option.Compressed).ThenByDescending(option=>option.NativeRate))
            {
                if(mode.Score<=scoreBest || best!=null && ++probes>8)break;
                if(!SetMode(cfg,caps,mode))continue;
                last=mode;
                // S_OK can mean the driver substituted another mode. Only
                // probe a better advertised choice, never reopen a live graph.
                long actual=ReadBack(cfg,info,target,requestedHeight,qualityFirst);
                if(actual==Int64.MinValue){if(best==null)best=mode;break;}
                if(actual>scoreBest){scoreBest=actual;best=mode;}
                if(actual>=mode.Score || ++accepted>=3)break;
            }
            if(best!=null)
            {
                if(best!=last && !SetMode(cfg,caps,best))best=last;
                alternate=modes.Any(m=>m.Subtype!=best.Subtype && m.Score==best.Score);
                rejectedSubtype=best.Subtype;
            }
        }
        finally { Marshal.FreeCoTaskMem(caps); }
    }
    [ComImport, Guid("C6E13360-30AC-11D0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ProcAmp
    {
        [PreserveSig]
        int Range(int id, out int min, out int max, out int step, out int def, out int caps);
        void Set(int id, int value, int flags);
        void Get(int id, out int value, out int flags);
    }
    [ComImport, Guid("C6E13370-30AC-11D0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface CameraControl
    {
        [PreserveSig]
        int Range(int id, out int min, out int max, out int step, out int def, out int caps);
        void Set(int id, int value, int flags);
        void Get(int id, out int value, out int flags);
    }
    // KSPROPERTY_VIDEOPROCAMP_S has eight-byte alignment on x64. Keep the
    // request and the returned data separate even on in-place KS drivers.
    [StructLayout(LayoutKind.Sequential,Size=40)]
    internal struct KsVideoValue
    {
        public Guid Set;
        public uint Id,Operation;
        public int Value,Flags,Capabilities;
    }
    [ComImport,Guid("28F54685-06FD-11D2-B27A-00A0C9223196"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface KsControl
    {
        [PreserveSig] int KsProperty(ref KsVideoValue request,int length,ref KsVideoValue output,
                                     int bytes,out int returned);
    }
    public sealed class Setting
    {
        public const int WhiteBalance=7,Gain=9,Exposure=14,Focus=16,Flicker=17;
        public string Name;
        public int Index,Min,Max,Step,Default,Current;
        public bool Auto, SupportsAuto, SupportsManual;
        public Action<int,bool> Apply;
        public Action Read;
        public int Limit(double fps)
        {
            if(Index!=Exposure || !(fps>0 && fps<=240))return Max;
            // DirectShow CameraControl_Exposure uses log2(seconds).
            // Preserve the driver's minimum and supported step size.
            int longest=(int)Math.Floor(Math.Log(1.0/fps,2));
            if(longest<Min)return Min;
            return Snap(Math.Min(longest,Max));
        }
        public int Snap(int value)
        {
            if(Step<1 || Max<Min)throw new InvalidOperationException("Камера вернула неверный шаг.");
            long ticks=((long)Math.Max(Min,Math.Min(Max,value))-Min)/Step;
            return (int)(Min+ticks*Step);
        }
        public static string ExposureLabel(int value)
        {
            if(value< -26 || value>10)return value.ToString();
            return value<0 ? "1/"+(1<<-value)+" с" : (1<<value)+" с";
        }
    }
    static Setting FlickerControl(KsControl ks)
    {
        if(ks==null)return null;
        var request=new KsVideoValue{Set=typeof(ProcAmp).GUID,Id=13,Operation=1};
        var p=new Setting{Name="Антимерцание",Index=Setting.Flicker,Step=1,Min=0,Max=2,Default=0};
        p.Read=delegate
        {
            var get=request;
            var result=get;
            int bytes;
            Marshal.ThrowExceptionForHR(ks.KsProperty(ref get,40,ref result,40,out bytes));
            if(bytes<36 || result.Value<0 || result.Value>3)
                throw new COMException("Недоступен режим антимерцания.");
            p.Current=result.Value;
            p.SupportsManual=(result.Capabilities&2)!=0;
            p.SupportsAuto=(result.Capabilities&1)!=0;
            p.Auto=(result.Flags&1)!=0 || result.Value==3;
        };
        p.Apply=(v,a)=>{
            if(a && !p.SupportsAuto || !a && (!p.SupportsManual || v<0 || v>2))
                throw new ArgumentOutOfRangeException();
            var set=request;
            set.Operation=2;set.Value=v;set.Flags=a?1:2;
            var result=set;
            int returned;
            Marshal.ThrowExceptionForHR(ks.KsProperty(ref set,40,ref result,40,out returned));
            p.Read();
        };
        try{p.Read();}
        catch(COMException){return null;}
        catch(ArgumentException){return null;}
        catch(NotImplementedException){return null;}
        return p.SupportsManual?p:null;
    }
    public IEnumerable<Setting> Controls()
    {
        string[] names = { "Яркость", "Контраст", "Оттенок", "Насыщенность", "Резкость", "Гамма",
                           "Цвет", "Баланс белого", "Контровой свет", "Усиление", "Панорама", "Наклон",
                           "Крен", "Зум", "Экспозиция", "Диафрагма", "Фокус", "Антимерцание" };
        var amp=source as ProcAmp;
        var cam=source as CameraControl;
        bool flicker=false;
        foreach(int i in new[]{14,9,7,17,16,8,0,1,2,3,4,5,6,10,11,12,13,15})
        {
            bool image=i<10 || i==Setting.Flicker;
            int id=i==Setting.Flicker?13:image?i:i-10;
            if(image?amp==null:cam==null) continue;
            var p=new Setting{Name=names[i],Index=i};
            try
            {
                int caps;
                int hr=image ? amp.Range(id,out p.Min,out p.Max,out p.Step,out p.Default,out caps)
                             : cam.Range(id,out p.Min,out p.Max,out p.Step,out p.Default,out caps);
                if(hr!=0 || p.Min>=p.Max || (caps&3)==0)continue;
                if(i==Setting.Flicker && (p.Min>1 || p.Max<2))continue;
                p.SupportsAuto=(caps&1)!=0;
                p.SupportsManual=(caps&2)!=0;
                p.Step=Math.Max(1,p.Step);
                p.Default=p.Snap(p.Default);
                p.Read=delegate
                {
                    int flags,value;
                    if(image)amp.Get(id,out value,out flags);
                    else cam.Get(id,out value,out flags);
                    if(value<p.Min || value>p.Max)throw new COMException("Значение вне диапазона камеры.");
                    p.Current=value;
                    p.Auto=(flags&1)!=0 || p.Index==Setting.Flicker && value==3;
                };
                p.Apply=(v,a)=>
                {
                    if(a?!p.SupportsAuto:!p.SupportsManual)throw new ArgumentOutOfRangeException();
                    int value=p.Snap(v);
                    if(image)amp.Set(id,value,a?1:2);
                    else cam.Set(id,value,a?1:2);
                    // Do not display or save a value the device silently ignored.
                    p.Read();
                };
                p.Read();
            }
            catch(COMException){continue;}
            catch(ArgumentException){continue;}
            catch(NotImplementedException){continue;}
            if(i==Setting.Flicker)flicker=true;
            yield return p;
        }
        if(!flicker)
        {
            var control=FlickerControl(source as KsControl);
            if(control!=null)yield return control;
        }
    }
    static object Make(string id)
    {
        return Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid(id), true));
    }
    static void Release(object obj)
    {
        if (obj != null)
            Marshal.ReleaseComObject(obj);
    }
    public static List<string> Names(List<string> ids=null)
    {
        var names=new List<string>();
        Enumerate(names,-1,ids,null);
        return names;
    }
    static string Key(IMoniker moniker)
    {
        string title;
        try {moniker.GetDisplayName(null,null,out title);}
        catch(COMException){return null;}
        if(String.IsNullOrEmpty(title))return null;
        using(var hash=System.Security.Cryptography.SHA256.Create())
            return Convert.ToBase64String(hash.ComputeHash(System.Text.Encoding.UTF8.GetBytes(title)));
    }
    internal static string CameraName(int number,Func<string> read)
    {
        string title=null;
        try{title=read();}
        catch(Exception ex)
        {
            if(!(ex is COMException || ex is InvalidCastException || ex is UnauthorizedAccessException ||
                ex is ArgumentException || ex is System.IO.IOException))throw;
            System.Diagnostics.Trace.WriteLine("Camera "+number+" label: "+ex.Message);
        }
        return number+" · "+(String.IsNullOrWhiteSpace(title)?"Камера":title.Trim());
    }
    static object Enumerate(List<string> names,int index,List<string> ids,string expected,bool readPath=false)
    {
        object system = Make("62BE5D10-60EB-11D0-BD3B-00A0C911CE86");
        IEnumMoniker list = null;
        try
        {
            Guid cat = new Guid("860BB310-5D01-11D0-BD3B-00A0C911CE86");
            int hr = ((Devices)system).Create(ref cat, out list, 0);
            Marshal.ThrowExceptionForHR(hr);
            if (hr != 0)
                return null;
            var m = new IMoniker[1];
            int n = 0;
            while (list.Next(1, m, IntPtr.Zero) == 0)
            {
                try
                {
                    object result;
                    if (index == n++)
                    {
                        if(expected!=null && Key(m[0])!=expected)
                            throw new InvalidOperationException("Список камер изменился. Нажмите «Обновить».");
                        if(readPath)
                        {
                            Guid bag=typeof(Bag).GUID;
                            object store=null;
                            try
                            {
                                m[0].BindToStorage(null,null,ref bag,out store);
                                object value;
                                ((Bag)store).Read("DevicePath",out value,IntPtr.Zero);
                                if(!String.IsNullOrWhiteSpace(value as string))return value;
                            }
                            catch(COMException error){System.Diagnostics.Trace.WriteLine(error.Message);}
                            finally { Release(store); }
                            string link;
                            m[0].GetDisplayName(null,null,out link);
                            return link;
                        }
                        Guid filter = new Guid("56A86895-0AD4-11CE-B03A-0020AF0BA770");
                        m[0].BindToObject(null, null, ref filter, out result);
                        return result;
                    }
                    if (names != null)
                    {
                        // Preserve the index even if this camera's property
                        // store is broken. Never shift the following devices.
                        names.Add(CameraName(n,()=>{
                            Guid bag=typeof(Bag).GUID;
                            object store=null;
                            try
                            {
                                m[0].BindToStorage(null,null,ref bag,out store);
                                if(store==null)return null;
                                object value;
                                ((Bag)store).Read("FriendlyName",out value,IntPtr.Zero);
                                return value as string;
                            }
                            finally{Release(store);}
                        }));
                        if(ids!=null)ids.Add(Key(m[0]));
                    }
                }
                finally
                {
                    Release(m[0]);
                }
            }
            return null;
        }
        finally
        {
            Release(list);
            Release(system);
        }
    }
    object graph, source, grabber, builder, sink;
    readonly object frameLock=new object();
    Signal signal;
    byte[] pending, scratch;
    bool available;
    volatile bool closing;
    Action ready;
    string frameError;
    volatile int sampleTime;
    volatile bool hasSample;
    internal bool StreamStalled
    {
        get
        {
            int age=unchecked(Environment.TickCount-sampleTime);
            return age>(hasSample?4500:8000);
        }
    }
    internal const string NoFrames="Камера перестала передавать кадры.";
    public double NegotiatedRate {get; private set;}
    int width, height, stride, count;
    bool flip, running;
    public Size Size
    {
        get {
            return new Size(width, height);
        }
    }
    public VideoInput(int index, int fps = 30, Action ready = null, int requestedHeight = 720,string expected=null,bool qualityFirst=false)
    {
        try{Connect(index,fps,ready,requestedHeight,expected,qualityFirst,requestedHeight>0);}
        catch(COMException error)
        {
            // Some capture pins accept an MJPEG/YUY2 profile but the
            // DirectShow decoder cannot connect it to RGB24. Retry only
            // on the same physical device and only on a format error.
            if(requestedHeight<=0 || String.IsNullOrEmpty(expected) || !FormatError(error.ErrorCode))throw;
            // One alternate encoding at the same rank (e.g. MJPG to YUY2)
            // before the final driver default. Preserve the device identity.
            if(alternate)
            {
                closing=false;
                try { Connect(index,fps,ready,requestedHeight,expected,qualityFirst,true); return; }
                catch(COMException retry) { if(!FormatError(retry.ErrorCode))throw; }
            }
            System.Diagnostics.Trace.WriteLine("Camera profile failed, retrying driver default. "+error.Message);
            closing=false;
            Connect(index,fps,ready,requestedHeight,expected,qualityFirst,false);
        }
    }
    internal static bool FormatError(int code)
    {
        return code==unchecked((int)0x80040200) || code==unchecked((int)0x80040201) ||
               code==unchecked((int)0x80040248) || code==unchecked((int)0x80040207) || code==unchecked((int)0x80040217) ||
               code==unchecked((int)0x80040218) || code==unchecked((int)0x8004022a);
    }
    void Connect(int index,int fps,Action ready,int requestedHeight,string expected,bool qualityFirst,bool chooseFormat)
    {
        try
        {
            source = Enumerate(null,index,null,expected);
            if (source == null)
                throw new InvalidOperationException("Камера отключена");
            graph = Make("E436EBB3-524F-11CE-9F53-0020AF0BA770");
            builder = Make("BF87B6E1-8C27-11D0-B3F0-00AA003761C5");
            grabber = Make("C1F400A0-3F08-11D3-9F0B-006008039E37");
            sink = Make("C1F400A4-3F08-11D3-9F0B-006008039E37");
            var g = (Graph)graph;
            var b = (Builder)builder;
            b.SetFiltergraph(g);
            g.AddFilter((Filter)source, "Camera");
            g.AddFilter((Filter)grabber, "RGB");
            g.AddFilter((Filter)sink, "Sink");
            var grab = (Grab)grabber;
            var capture = new Guid("FB6C4281-0353-11D1-905F-0000C0CC16BA");
            var video = new Guid("73646976-0000-0010-8000-00AA00389B71");
            var rgb = new Guid("E436EB7D-524F-11CE-9F53-0020AF0BA770");
            var info = new Guid("05589F80-C356-11CE-BF01-00AA0055595A");
            if(chooseFormat)SelectMode(b,capture,video,info,fps,requestedHeight,qualityFirst);
            Media format = new Media { type = video, subtype = rgb, format = info };
            grab.SetType(ref format);
            b.RenderStream(ref capture, ref video, source, (Filter)grabber, (Filter)sink);
            grab.Connected(out format);
            try
            {
                if (format.format != info || format.data == IntPtr.Zero || format.length < 88 ||
                    Marshal.ReadInt16(format.data, 62) != 24)
                    throw new NotSupportedException("Нет формата RGB24");
                width = Marshal.ReadInt32(format.data, 52);
                height = Marshal.ReadInt32(format.data, 56);
                flip = height > 0;
                height = Math.Abs(height);
                long interval=Marshal.ReadInt64(format.data,40);
                NegotiatedRate=interval>0 ? 10000000.0/interval : 0;
                if (width < 1 || height < 1 || width > 4096 || height > 4096 || (long)width*height>9000000)
                    throw new NotSupportedException("Размер кадра вне диапазона");
            }
            finally
            {
                Marshal.FreeCoTaskMem(format.data);
                if (format.unknown != IntPtr.Zero)
                    Marshal.Release(format.unknown);
            }
            stride = (width * 3 + 3) & ~3;
            count = stride * height;
            pending=new byte[count];
            scratch=new byte[count];
            this.ready=ready;
            signal=new Signal { Ready=Receive };
            // ISampleGrabber::GetCurrentBuffer duplicates every sample and may serialize
            // capture with the UI thread. Copy only once while BufferCB owns the memory.
            grab.Buffer(0);
            grab.Callback(signal,1);
            available=false;frameError=null;hasSample=false;sampleTime=Environment.TickCount;
            ((Playback)graph).Run();
            running = true;
        }
        catch
        {
            Dispose();
            throw;
        }
    }
    void Receive(IntPtr data,int bytes)
    {
        if (closing) return;
        try
        {
            lock(frameLock)
            {
                if (closing) return;
                if (data==IntPtr.Zero || bytes<count)
                    frameError="Размер кадра камеры изменился. Подключите устройство снова.";
                else
                {
                    Marshal.Copy(data,pending,0,count);
                    sampleTime=Environment.TickCount;hasSample=true;
                    available=true;
                }
            }
            if (ready!=null) ready();
        }
        catch (Exception e)
        {
            // No managed exception may escape an unmanaged streaming callback.
            lock(frameLock) frameError=e.Message;
        }
    }
    internal bool DiscardFrame()
    {
        lock(frameLock)
        {
            if (frameError!=null) throw new InvalidOperationException(frameError);
            bool had=available;
            available=false;
            return had;
        }
    }
    // Exactly one consumer. Swap a filled buffer under a short lock. All colour
    // conversion and geometry run on the consumer after the capture pin is free.
    public Bitmap Frame(bool mirror=false,int turns=0,int zoom=100)
    {
        lock(frameLock)
        {
            if (frameError!=null) throw new InvalidOperationException(frameError);
            if (!available || closing) return null;
            byte[] swap=pending; pending=scratch; scratch=swap;
            available=false;
        }
        return Convert24(scratch,width,height,stride,flip,mirror,turns,zoom);
    }
    static readonly ParallelOptions CameraThreads=new ParallelOptions
    {
        MaxDegreeOfParallelism=Math.Min(4,Math.Max(1,Environment.ProcessorCount-1))
    };
    static void Rows(int w,int h,Action<int> row)
    {
        if(w*h<500000)
        {
            for(int y=0;y<h;y++)row(y);
        }
        else Parallel.For(0,h,CameraThreads,row);
    }
    internal static unsafe Bitmap Convert24(byte[] data,int w,int h,int pitch,bool bottomUp,bool mirror,int turns,int zoom)
    {
        if (w<1 || h<1 || w>4096 || h>4096 || (long)w*h>9000000 ||
            pitch<w*3 || data==null || (long)pitch*h>data.Length ||
            turns<0 || turns>3 || zoom<100 || zoom>400) throw new ArgumentOutOfRangeException();
        int destW=(turns&1)==0?w:h, destH=(turns&1)==0?h:w;
        var frame=new Bitmap(destW,destH,PixelFormat.Format32bppArgb);
        try
        {
            var dst=frame.LockBits(new Rectangle(0,0,destW,destH),ImageLockMode.WriteOnly,PixelFormat.Format32bppArgb);
            try
            {
                if (dst.Scan0==IntPtr.Zero || dst.Stride<destW*4 || (long)dst.Stride*destH>Int32.MaxValue)
                    throw new InvalidOperationException("Не удалось создать кадр.");
                fixed (byte* src=data)
                {
                    // Rows joins every worker before leaving this fixed block.
                    IntPtr pixels=(IntPtr)src;
                    if (turns==0 && zoom==100)
                    {
                        int step=mirror?-1:1, start=mirror?w-1:0;
                        Rows(w,h,y=>
                        {
                            byte* at=(byte*)pixels+pitch*(bottomUp?h-1-y:y);
                            uint* row=(uint*)((byte*)dst.Scan0+y*dst.Stride)+start;
                            // Each little-endian 32-bit read includes the first
                            // byte of the next pixel. Read the last pixel bytewise
                            // so even an unpadded final scanline stays in bounds.
                            for(int x=0;x<w-1;x++,at+=3,row+=step)
                                *row=0xff000000u|*(uint*)at;
                            *row=0xff000000u|(uint)(at[0]|at[1]<<8|at[2]<<16);
                        });
                    }
                    else
                    {
                        int ox=(destW-destW*100/zoom)/2,oy=(destH-destH*100/zoom)/2;
                        Rows(destW,destH,y=>
                        {
                            uint* row=(uint*)((byte*)dst.Scan0+y*dst.Stride);
                            int v=oy+y*100/zoom;
                            for(int x=0;x<destW;x++)
                            {
                                int u=ox+x*100/zoom;
                                int sx=turns==0 ? u : turns==1 ? v : turns==2 ? w-1-u : w-1-v;
                                int sy=turns==0 ? v : turns==1 ? h-1-u : turns==2 ? h-1-v : u;
                                if (mirror) sx=w-1-sx;
                                if (bottomUp) sy=h-1-sy;
                                byte* at=(byte*)pixels+sy*pitch+sx*3;
                                row[x]=0xff000000u | (uint)(at[0] | at[1]<<8 | at[2]<<16);
                            }
                        });
                    }
                }
            }
            finally { frame.UnlockBits(dst); }
            return frame;
        }
        catch { frame.Dispose(); throw; }
    }
    public void Dispose()
    {
        closing=true;
        if (signal!=null) signal.Ready=null;
        try
        {
            if(running)
            {
                try { ((Playback)graph).Stop(); }
                finally { ((Grab)grabber).Callback(null,1); }
            }
        }
        finally
        {
            running=false;
            Release(sink); Release(grabber); Release(source); Release(builder); Release(graph);
            sink=grabber=source=builder=graph=null;
            signal=null;
        }
    }
}
