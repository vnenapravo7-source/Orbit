using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// A camera window is a separate taskbar application. A pin belongs to its
// owner. Never install a shortcut, invoke a pin verb or launch a second hub.
internal sealed class CameraIdentity
{
    internal const string AppId = "sTools.Desktop.Camera";
    internal const string IconName = "sTools.Camera.ico";
    const string DefaultName = "sTools · Камера";
    const uint RelaunchCommand = 2, RelaunchIcon = 3, RelaunchDisplayName = 4, Id = 5;
    static readonly Guid Family = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct Key
    {
        internal Guid Format;
        internal uint Id;
    }
    // PROPVARIANT has a 16-byte union on 64-bit Windows (8 bytes on x86).
    [StructLayout(LayoutKind.Sequential)]
    internal struct Value
    {
        internal ushort Type, Reserved1, Reserved2, Reserved3;
        internal IntPtr Data, Rest;
    }
    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out Key key);
        [PreserveSig] int GetValue(ref Key key, out Value value);
        [PreserveSig] int SetValue(ref Key key, ref Value value);
        [PreserveSig] int Commit();
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int SetCurrentProcessExplicitAppUserModelID(string appId);
    [DllImport("shell32.dll", ExactSpelling = true)]
    internal static extern int SHGetPropertyStoreForWindow(IntPtr window, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IPropertyStore properties);

    static bool Windows { get { return Environment.OSVersion.Platform == PlatformID.Win32NT; } }
    static void Report(Exception problem)
    {
        Console.Error.WriteLine("Камера · Панель задач Windows · " + problem.Message);
    }

    // Called at process startup, before any UI (including auxiliary windows).
    internal static void Begin()
    {
        if (!Windows) return;
        try { Marshal.ThrowExceptionForHR(SetCurrentProcessExplicitAppUserModelID(AppId)); }
        catch (Exception ex) { Report(ex); }
    }

    internal static string Command(string host)
    {
        if (String.IsNullOrEmpty(host) || host.IndexOfAny(new[] {'"', '\r', '\n', '\0'}) != -1 ||
            !host.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !Path.IsPathRooted(host) ||
            (Windows && Path.GetPathRoot(host).Length < 3))
            throw new ArgumentException("Нужен полный путь к sTools.exe.");
        // Direct ShellExecute command. No cmd.exe or expansion of user text.
        return "\"" + Path.GetFullPath(host) + "\" --camera";
    }

    readonly Form form;
    readonly string name;
    string command, iconPath;
    MemoryStream iconStream;
    Icon icon;
    IntPtr registered;

    internal static void Attach(Form form, string root, int ownerPid, Func<int, string> hostPath)
    {
        if (!Windows) return;
        new CameraIdentity(form, root, ownerPid, hostPath);
    }

    CameraIdentity(Form form, string root, int ownerPid, Func<int, string> hostPath)
    {
        this.form = form;
        name = String.IsNullOrWhiteSpace(form.Text) || form.Text.StartsWith("@", StringComparison.Ordinal)
            ? DefaultName : form.Text;
        if (ownerPid > 0)
        {
            // HostPath queries the already running parent. The versioned
            // module executable and its PID must never end up in a pin.
            try { command = Command(hostPath(ownerPid)); }
            catch (Exception ex) { Report(ex); }
        }
        try
        {
            var bytes = IconBytes();
            iconStream = new MemoryStream(bytes, false);
            icon = new Icon(iconStream, 48, 48);
            form.Icon = icon;
            form.ShowIcon = true;
            iconPath = SaveIcon(root, bytes);
        }
        catch (Exception ex) { Report(ex); }

        form.ShowInTaskbar = true;
        form.HandleCreated += Created;
        form.HandleDestroyed += Destroyed;
        form.Disposed += Disposed;
        if (form.IsHandleCreated) Created(form, EventArgs.Empty);
    }

    void Created(object sender, EventArgs e)
    {
        registered = form.Handle;
        Apply(registered, false);
    }

    void Destroyed(object sender, EventArgs e)
    {
        // Use the old handle. Reading form.Handle here could recreate it.
        var old = registered;
        registered = IntPtr.Zero;
        if (old != IntPtr.Zero) Apply(old, true);
    }

    void Disposed(object sender, EventArgs e)
    {
        form.HandleCreated -= Created;
        form.HandleDestroyed -= Destroyed;
        form.Disposed -= Disposed;
        if (icon != null) icon.Dispose();
        if (iconStream != null) iconStream.Dispose();
    }

    static void Set(IPropertyStore store, uint id, string text)
    {
        var key = new Key { Format = Family, Id = id };
        var value = new Value(); // VT_EMPTY removes a property from a window.
        if (text != null)
        {
            value.Type = 31; // VT_LPWSTR
            value.Data = Marshal.StringToCoTaskMemUni(text);
        }
        try { Marshal.ThrowExceptionForHR(store.SetValue(ref key, ref value)); }
        finally { if (value.Data != IntPtr.Zero) Marshal.FreeCoTaskMem(value.Data); }
    }

    void Apply(IntPtr window, bool clear)
    {
        IPropertyStore store = null;
        try
        {
            var iid = typeof(IPropertyStore).GUID;
            Marshal.ThrowExceptionForHR(SHGetPropertyStoreForWindow(window, ref iid, out store));
            if (store == null) throw new InvalidOperationException("Свойства окна недоступны.");
            // The window store applies SetValue immediately. Windows requires
            // the relaunch command and name together and the explicit ID last.
            if (clear) Set(store, Id, null);
            if (command != null)
            {
                Set(store, RelaunchCommand, clear ? null : command);
                Set(store, RelaunchDisplayName, clear ? null : name);
                if (iconPath != null) Set(store, RelaunchIcon, clear ? null : iconPath + ",0");
            }
            if (!clear) Set(store, Id, AppId);
        }
        catch (Exception ex) { Report(ex); }
        finally { if (store != null) Marshal.ReleaseComObject(store); }
    }

    static bool Same(string path, byte[] bytes)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("Недопустимый путь к значку камеры.");
        }
        catch (FileNotFoundException) { return false; }
        using (var stream = File.OpenRead(path))
        {
            if (stream.Length != bytes.Length) return false;
            for (int i = 0; i < bytes.Length; i++)
                if (stream.ReadByte() != bytes[i]) return false;
            return true;
        }
    }

    internal static string SaveIcon(string root, byte[] bytes)
    {
        string home = Path.GetFullPath(root);
        Directory.CreateDirectory(home);
        if ((File.GetAttributes(home) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Нельзя записать значок камеры через ссылку.");
        string path = Path.Combine(home, IconName);
        if (Same(path, bytes)) return path;
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".new";
        try
        {
            using (var file = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                file.Write(bytes, 0, bytes.Length);
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }
        catch (IOException)
        {
            // A simultaneous launch may have installed the same image.
            if (!Same(path, bytes)) throw;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        return path;
    }

    // The same graphite tile, cream metal, orange shell and restrained tilt
    // as assets/stools.svg, with a large lens that stays legible at 16 px.
    static void Fill(Graphics g, int rgb, int x, int y, int w, int h, int r)
    {
        using (var ink = new SolidBrush(Color.FromArgb(255, Color.FromArgb(rgb))))
        using (var path = new GraphicsPath())
        {
            if (r == 0) { g.FillRectangle(ink, x, y, w, h); return; }
            int d = r * 2;
            if (w == d && h == d) { g.FillEllipse(ink, x, y, w, h); return; }
            path.AddArc(x, y, d, d, 180, 90);
            path.AddArc(x + w - d, y, d, d, 270, 90);
            path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            path.AddArc(x, y + h - d, d, d, 90, 90);
            path.CloseFigure();
            g.FillPath(ink, path);
        }
    }

    static Bitmap Surface(bool small)
    {
        var bitmap = new Bitmap(512, 512, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.ScaleTransform(4, 4);
            Fill(g, 0x424448, 3, 3, 122, 122, 33);
            Fill(g, 0x222429, 5, 5, 118, 118, 31);
            g.TranslateTransform(64, 64);
            g.RotateTransform(-10);
            g.TranslateTransform(-64, -64);
            Fill(g, 0xfa5523, 87, 30, 16, 11, 5);
            Fill(g, 0xf3f1ed, 36, 24, 43, 26, 10);
            Fill(g, 0xf3f1ed, 16, 36, 96, 63, 15);
            Fill(g, 0xfa5523, 16, 55, 96, 44, 15);
            Fill(g, 0xfa5523, 16, 55, 96, 18, 0);
            Fill(g, 0x222429, 26, 36, 64, 64, 32);
            Fill(g, 0xf3f1ed, 32, 42, 52, 52, 26);
            Fill(g, 0x222429, 38, 48, 40, 40, 20);
            Fill(g, 0x454954, 44, 54, 28, 28, 14);
            Fill(g, 0xf3f1ed, 45, 55, 12, 12, 6);
            Fill(g, 0x222429, 93, 42, 8, 8, 4);
            if (!small)
            {
                Fill(g, 0xfa5523, 61, 70, 7, 7, 3);
                Fill(g, 0xfff5ec, 92, 75, 12, 5, 2);
            }
        }
        return bitmap;
    }

    // Classic 32-bit DIB entries for small WinForms/Win32 icons. Store the
    // XOR bitmap bottom-up and pad every transparency-mask row to a DWORD.
    static void Dib(BinaryWriter output, Bitmap frame)
    {
        int n = frame.Width, stride = ((n + 31) / 32) * 4;
        byte[] mask = new byte[stride * n];
        output.Write(40);
        output.Write(n);
        output.Write(n * 2);
        output.Write((ushort)1);
        output.Write((ushort)32);
        output.Write(0);
        output.Write(n * n * 4);
        for (int i = 0; i < 4; i++) output.Write(0);
        for (int row = 0; row < n; row++)
        {
            for (int x = 0; x < n; x++)
            {
                Color pixel = frame.GetPixel(x, n - row - 1);
                if (pixel.A == 0) mask[row * stride + x / 8] |= (byte)(128 >> (x & 7));
                output.Write(pixel.A == 0 ? 0 : pixel.ToArgb());
            }
        }
        output.Write(mask);
    }

    internal static byte[] IconBytes()
    {
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 96, 128, 256 };
        using (var data = new MemoryStream())
        using (var output = new BinaryWriter(data))
        using (var full = Surface(false))
        using (var small = Surface(true))
        {
            output.Write((ushort)0);
            output.Write((ushort)1);
            output.Write((ushort)sizes.Length);
            data.SetLength(6 + sizes.Length * 16);
            for (int i = 0; i < sizes.Length; i++)
            {
                int n = sizes[i];
                int offset = (int)data.Length;
                data.Position = offset;
                using (var frame = new Bitmap(n, n, PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(frame))
                    {
                        g.CompositingMode = CompositingMode.SourceCopy;
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(n < 32 ? small : full, new Rectangle(0, 0, n, n));
                    }
                    if (n <= 48) Dib(output, frame);
                    else
                    {
                        // Standalone PNG stream, so GDI+ may seek from zero.
                        using (var png = new MemoryStream())
                        {
                            frame.Save(png, ImageFormat.Png);
                            output.Write(png.GetBuffer(), 0, (int)png.Length);
                        }
                    }
                }
                data.Position = 6 + i * 16;
                byte extent = (byte)(n == 256 ? 0 : n);
                output.Write(extent); output.Write(extent);
                output.Write((ushort)0);
                output.Write((ushort)1); output.Write((ushort)32);
                output.Write((int)data.Length - offset);
                output.Write(offset);
            }
            return data.ToArray();
        }
    }
}
