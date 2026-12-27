using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

// DirectShow's in-box RGB converter and Sample Grabber. Only pull frames while a
// user-visible preview is running. All graph calls stay on the owning STA.
public sealed class VideoInput : IDisposable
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
        public Action Ready;
        public int SampleCB(double seconds, IntPtr sample) { return 0; }
        public int BufferCB(double seconds, IntPtr data, int bytes)
        {
            Ready();
            return 0;
        }
    }
    [ComImport, Guid("C6E13340-30AC-11D0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface StreamConfig
    {
        [PreserveSig] int SetFormat(IntPtr media);
        void GetFormat();
        [PreserveSig] int GetNumberOfCapabilities(out int count, out int size);
        [PreserveSig] int GetStreamCaps(int index, out IntPtr media, IntPtr caps);
    }
    // Choose a mode advertised by the capture pin. Preserve driver defaults on unsupported devices.
    void SelectMode(Builder b, Guid capture, Guid video, Guid info, int target)
    {
        Guid iid = typeof(StreamConfig).GUID;
        StreamConfig cfg;
        if (b.Find(ref capture, ref video, (Filter)source, ref iid, out cfg) != 0 || cfg == null)
            return;
        IntPtr caps = IntPtr.Zero;
        try
        {
            int length, size;
            if (cfg.GetNumberOfCapabilities(out length, out size) != 0 || size < 1 || size > 65536 || length > 4096)
                return;
            caps = Marshal.AllocCoTaskMem(size);
            long best = 0;
            for (int i = 0; i < length; i++)
            {
                IntPtr ptr;
                if (cfg.GetStreamCaps(i, out ptr, caps) != 0 || ptr == IntPtr.Zero)
                    continue;
                var m = (Media)Marshal.PtrToStructure(ptr, typeof(Media));
                try
                {
                    if (m.format != info || m.length < 88 || m.data == IntPtr.Zero)
                        continue;
                    int w = Marshal.ReadInt32(m.data, 52), h = Math.Abs(Marshal.ReadInt32(m.data, 56));
                    long interval = Marshal.ReadInt64(m.data, 40);
                    if (interval <= 0 || w < 320 || h < 240 || w > 1920 || h > 1080)
                        continue;
                    int rate = (int)Math.Round(10000000.0 / interval);
                    if (rate > target || rate < 15)
                        continue;
                    long score = rate * 10000000L + w * h;
                    if (score > best && cfg.SetFormat(ptr) == 0)
                        best = score;
                }
                finally
                {
                    Marshal.FreeCoTaskMem(m.data);
                    if (m.unknown != IntPtr.Zero) Marshal.Release(m.unknown);
                    Marshal.FreeCoTaskMem(ptr);
                }
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(caps);
            Release(cfg);
        }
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
    public sealed class Setting
    {
        public string Name;
        public int Min, Max, Step, Default, Current;
        public bool Auto, SupportsAuto;
        public Action<int, bool> Apply;
        public override string ToString()
        {
            return Name;
        }
    }
    public IEnumerable<Setting> Controls()
    {
        string[] names = { "Яркость",  "Контраст",      "Оттенок",        "Насыщенность", "Резкость", "Гамма",
                           "Монохром", "Баланс белого", "Контровой свет", "Усиление",     "Панорама", "Наклон",
                           "Крен",     "Зум",           "Экспозиция",     "Диафрагма",    "Фокус" };
        var amp = source as ProcAmp;
        var cam = source as CameraControl;
        for (int i = 0; i < names.Length; i++)
        {
            int flags, caps;
            bool image = i < 10;
            int id = image ? i : i - 10;
            if (image ? amp == null : cam == null)
                continue;
            var p = new Setting { Name = names[i] };
            try
            {
                int hr = image ? amp.Range(id, out p.Min, out p.Max, out p.Step, out p.Default, out caps)
                               : cam.Range(id, out p.Min, out p.Max, out p.Step, out p.Default, out caps);
                if (hr != 0 || p.Min >= p.Max || (caps & 2) == 0)
                    continue;
                if (image)
                    amp.Get(id, out p.Current, out flags);
                else
                    cam.Get(id, out p.Current, out flags);
                p.Auto = (flags & 1) != 0;
                p.SupportsAuto = (caps & 1) != 0;
                p.Step = Math.Max(1, p.Step);
                p.Apply = (v, a) =>
                {
                    if (image)
                        amp.Set(id, v, a ? 1 : 2);
                    else
                        cam.Set(id, v, a ? 1 : 2);
                    p.Current = v;
                    p.Auto = a;
                };
            }
            catch (COMException)
            {
                continue;
            }
            yield return p;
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
    public static List<string> Names()
    {
        var names = new List<string>();
        Enumerate(names, -1);
        return names;
    }
    static object Enumerate(List<string> names, int index)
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
                        Guid filter = new Guid("56A86895-0AD4-11CE-B03A-0020AF0BA770");
                        m[0].BindToObject(null, null, ref filter, out result);
                        return result;
                    }
                    if (names != null)
                    {
                        Guid bag = typeof(Bag).GUID;
                        m[0].BindToStorage(null, null, ref bag, out result);
                        try
                        {
                            object value;
                            ((Bag)result).Read("FriendlyName", out value, IntPtr.Zero);
                            names.Add(n + " · " + value);
                        }
                        finally
                        {
                            Release(result);
                        }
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
    IntPtr pixels;
    int width, height, stride, count;
    bool flip, running;
    public Size Size
    {
        get {
            return new Size(width, height);
        }
    }
    public VideoInput(int index, int fps = 30, Action ready = null)
    {
        try
        {
            source = Enumerate(null, index);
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
            SelectMode(b, capture, video, info, fps);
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
                if (width < 1 || height < 1 || width > 8192 || height > 8192)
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
            pixels = Marshal.AllocCoTaskMem(count);
            grab.Buffer(1);
            if (ready != null)
                grab.Callback(new Signal { Ready = ready }, 1);
            ((Playback)graph).Run();
            running = true;
        }
        catch
        {
            Dispose();
            throw;
        }
    }
    public Bitmap Frame()
    {
        int n = count;
        int hr = ((Grab)grabber).Current(ref n, pixels);
        if (hr == unchecked((int)0x80040227) || hr == unchecked((int)0x80004005))
            return null;
        Marshal.ThrowExceptionForHR(hr);
        if (n != count)
            throw new InvalidOperationException("Формат камеры изменился. Подключите снова.");
        using (var view =
                   new Bitmap(width, height, flip ? -stride : stride, PixelFormat.Format24bppRgb,
                              flip ? IntPtr.Add(pixels, (height - 1) * stride) : pixels)) return new Bitmap(view);
    }
    public void Dispose()
    {
        try
        {
            if (running)
                ((Playback)graph).Stop();
        }
        finally
        {
            running = false;
            Release(sink);
            Release(grabber);
            Release(source);
            Release(builder);
            Release(graph);
            sink = grabber = source = builder = graph = null;
            Marshal.FreeCoTaskMem(pixels);
            pixels = IntPtr.Zero;
        }
    }
}
