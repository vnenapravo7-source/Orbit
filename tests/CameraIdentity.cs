using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// No camera, microphone, Start-menu shortcut, pin or real host is needed.
internal static class CameraIdentityTests
{
    static void Check(bool ok, string detail)
    {
        if (!ok) throw new Exception("Camera identity: " + detail);
    }
    static void Reject(string host)
    {
        try { CameraIdentity.Command(host); }
        catch (ArgumentException) { return; }
        throw new Exception("Camera identity accepted unsafe command");
    }

    static void Dibs(byte[] data, int start, int length, int n)
    {
        int maskStride = (n + 31) / 32 * 4;
        int maskStart = start + 40 + n * n * 4;
        Check(length == 40 + n * n * 4 + maskStride * n, "DIB length");
        Check(BitConverter.ToInt32(data, start) == 40 &&
              BitConverter.ToInt32(data, start + 4) == n &&
              BitConverter.ToInt32(data, start + 8) == n * 2 &&
              BitConverter.ToUInt16(data, start + 12) == 1 &&
              BitConverter.ToUInt16(data, start + 14) == 32, "DIB geometry");
        int orange = 0, metal = 0;
        for (int row = 0; row < n; row++)
        {
            for (int x = 0; x < n; x++)
            {
                int offset = start + 40 + (row * n + x) * 4;
                int blue = data[offset], green = data[offset + 1], red = data[offset + 2], alpha = data[offset + 3];
                bool hole = (data[maskStart + row * maskStride + x / 8] & (128 >> (x & 7))) != 0;
                Check(hole == (alpha == 0), "transparency mask and stride");
                if (x == 0 && row == 0) Check(alpha < 12, "rounded corner");
                if (alpha >= 220 && red >= 195 && blue < 115 && green < 159) orange++;
                if (alpha >= 220 && red >= 175 && green >= 170 && blue >= 160) metal++;
            }
        }
        Check(orange > n * n / 30 && metal > n * n / 30, "unreadable palette at " + n);
    }

    static void Artwork(string root)
    {
        byte[] image = CameraIdentity.IconBytes();
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 96, 128, 256 };
        using (var data = new MemoryStream(image, false))
        using (var input = new BinaryReader(data))
        {
            Check(input.ReadUInt16() == 0 && input.ReadUInt16() == 1 && input.ReadUInt16() == sizes.Length, "ICO header");
            int offset = 6 + 16 * sizes.Length;
            foreach (int n in sizes)
            {
                int dimension = n == 256 ? 0 : n;
                Check(input.ReadByte() == dimension && input.ReadByte() == dimension, "ICO dimensions");
                Check(input.ReadUInt16() == 0 && input.ReadUInt16() == 1 && input.ReadUInt16() == 32, "ICO format");
                int length = input.ReadInt32();
                Check(input.ReadInt32() == offset && length > 0 && length <= image.Length - offset, "ICO bounds");
                if (n <= 48) Dibs(image, offset, length, n);
                else
                {
                    var encoded = new byte[length];
                    Buffer.BlockCopy(image, offset, encoded, 0, length);
                    using (var png = new MemoryStream(encoded, false))
                    using (var frame = new Bitmap(png))
                    {
                        Check(frame.Width == n && frame.Height == n, "PNG geometry");
                        Check(frame.GetPixel(0, 0).A < 8 && frame.GetPixel(n / 2, n / 2).A > 240, "PNG alpha");
                    }
                }
                offset += length;
            }
            Check(offset == image.Length, "unexpected trailing bytes");
        }

        string path = CameraIdentity.SaveIcon(root, image);
        Check(path == Path.Combine(root, "sTools.Camera.ico"), "stable cache name");
        File.SetLastWriteTimeUtc(path, new DateTime(2010, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        DateTime before = File.GetLastWriteTimeUtc(path);
        Check(path == CameraIdentity.SaveIcon(root, image) && File.GetLastWriteTimeUtc(path) == before,
            "unchanged icon rewritten");
        File.WriteAllText(path, "damaged");
        Check(path == CameraIdentity.SaveIcon(root, image), "repair moved the icon");
        Check(Convert.ToBase64String(image) == Convert.ToBase64String(File.ReadAllBytes(path)), "icon repair");
        Check(Directory.GetFiles(root).Length == 1, "unexpected shortcut or partial file");
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    static extern int GetCurrentProcessExplicitAppUserModelID(out IntPtr value);
    [DllImport("ole32.dll", ExactSpelling = true)]
    static extern int PropVariantClear(ref CameraIdentity.Value value);
    static string Read(CameraIdentity.IPropertyStore properties, uint id)
    {
        var key = new CameraIdentity.Key {
            Format = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = id
        };
        CameraIdentity.Value value;
        Marshal.ThrowExceptionForHR(properties.GetValue(ref key, out value));
        try
        {
            if (value.Type == 0) return null;
            Check(value.Type == 31, "VT_LPWSTR for PKEY " + id);
            return Marshal.PtrToStringUni(value.Data);
        }
        finally { Marshal.ThrowExceptionForHR(PropVariantClear(ref value)); }
    }

    static void Properties(IntPtr window, string host, string path, bool clear)
    {
        var iid = typeof(CameraIdentity.IPropertyStore).GUID;
        CameraIdentity.IPropertyStore properties;
        Marshal.ThrowExceptionForHR(CameraIdentity.SHGetPropertyStoreForWindow(window, ref iid, out properties));
        try
        {
            if (clear)
            {
                for (uint id = 2; id <= 5; id++) Check(Read(properties, id) == null, "uncleared property " + id);
                return;
            }
            Check(Read(properties, 2) == "\"" + host + "\" --camera", "relaunch path and arguments");
            Check(Read(properties, 3) == path + ",0", "relaunch icon");
            Check(Read(properties, 4) == "sTools · Камера", "relaunch title");
            Check(Read(properties, 5) == "sTools.Desktop.Camera", "AppUserModel.ID");
        }
        finally { Marshal.ReleaseComObject(properties); }
    }

    sealed class HiddenForm : Form
    {
        internal void Recreate() { RecreateHandle(); }
    }

    static void Window(string root, string host)
    {
        IntPtr value;
        Marshal.ThrowExceptionForHR(GetCurrentProcessExplicitAppUserModelID(out value));
        try { Check(Marshal.PtrToStringUni(value) == CameraIdentity.AppId, "process AppUserModelID"); }
        finally { Marshal.FreeCoTaskMem(value); }
        int calls = 0, clears = 0;
        string path = Path.Combine(root, CameraIdentity.IconName);
        using (var form = new HiddenForm { Text = "sTools · Камера" })
        {
            CameraIdentity.Attach(form, root, 741, delegate(int pid)
            {
                Check(pid == 741, "unexpected host PID");
                calls++;
                return host;
            });
            IntPtr previous = form.Handle;
            Check(!form.Visible && form.ShowInTaskbar && form.ShowIcon && form.Icon != null &&
                form.Icon.Width == 48 && form.Icon.Height == 48, "form identity");
            Properties(previous, host, path, false);
            form.HandleDestroyed += delegate
            {
                Properties(previous, host, path, true);
                clears++;
            };
            form.Recreate();
            previous = form.Handle;
            Properties(previous, host, path, false);
        }
        Check(calls == 1 && clears == 2, "handle lifecycle");
    }

    [STAThread]
    static void Main(string[] args)
    {
        bool native = Array.IndexOf(args, "--window") >= 0;
        if (native) CameraIdentity.Begin();
        Check(Marshal.SizeOf(typeof(CameraIdentity.Key)) == 20, "PROPERTYKEY ABI");
        Check(Marshal.SizeOf(typeof(CameraIdentity.Value)) == (IntPtr.Size == 8 ? 24 : 16), "PROPVARIANT ABI");
        Check(Marshal.OffsetOf(typeof(CameraIdentity.Value), "Data").ToInt32() == 8, "PROPVARIANT data offset");
        string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "sTools Камера " + Guid.NewGuid().ToString("N")));
        string host = Path.Combine(root, "Мои программы", "sTools.exe");
        Check(CameraIdentity.Command(host) == "\"" + host + "\" --camera", "spaces and Unicode");
        Reject(null);
        Reject("camera.exe");
        Reject(host + "\" --other \"program.exe");
        Reject(host + "\nprogram.exe");
        Reject(host + ".cmd");
        try
        {
            Artwork(root);
            if (native) Window(root, host);
            Console.WriteLine(native ? "Camera application and window identity OK" : "Camera icon, ABI and relaunch command OK");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
