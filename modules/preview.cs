using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Threading.Tasks;
using System.Windows.Automation;
class Tool : Orbit
{
    [DllImport("user32.dll")]
    static extern int GetClassName(IntPtr h, StringBuilder name, int len);
    [DllImport("user32.dll")]
    static extern bool GetGUIThreadInfo(uint thread, ref GUI info);
    struct GUI
    {
        public int size, flags;
        public IntPtr active, focus, capture, menu, move, caret;
        public Rectangle rect;
    }
    static string ClassOf(IntPtr h)
    {
        var b = new StringBuilder(128);
        GetClassName(h, b, 128);
        return b.ToString();
    }
    readonly PictureBox picture = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom };
    readonly TextBox text = new TextBox { Dock = DockStyle.Fill,
                                          ReadOnly = true,
                                          Multiline = true,
                                          ScrollBars = ScrollBars.Vertical,
                                          BackColor = Surface,
                                          ForeColor = Ink,
                                          BorderStyle = BorderStyle.None };
    bool held;
    int generation;
    int index;
    string[] files = {};
    IntPtr origin;
    protected override void StartModule()
    {
        Padding = new Padding(16);
        Size = new Size(780, 540);
        KeyPreview = true;
        Controls.Add(text);
        Controls.Add(picture);
        KeyDown += (s, e) =>
        {
            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Escape)
            {
                held = true;
                Hide();
                SetForegroundWindow(origin);
                e.SuppressKeyPress = true;
            }
            else if ((e.KeyCode == Keys.Right || e.KeyCode == Keys.Left) && files.Length > 0)
            {
                index = (index + files.Length + (e.KeyCode == Keys.Right ? 1 : -1)) % files.Length;
                LoadFile(files[index]);
                e.SuppressKeyPress = true;
            }
        };
        VisibleChanged += delegate
        {
            if (!Visible)
            {
                generation++;
                Clear();
                files = new string[0];
            }
        };
        Every(32, Tick);
    }
    void Clear()
    {
        var prev = picture.Image;
        picture.Image = null;
        if (prev != null)
            prev.Dispose();
        text.Clear();
    }
    protected override void Open()
    {
        Warn("В Проводнике выделите файл и нажмите пробел. Стрелки переключают файлы, Esc закрывает просмотр.");
    }
    void Tick()
    {
        bool down = Down(Keys.Space);
        bool start = down && !held;
        held = down;
        if (!start || ContainsFocus || Down(Keys.ControlKey) || Down(Keys.Menu) || Down(Keys.ShiftKey))
            return;
        IntPtr h = GetForegroundWindow();
        if (ClassOf(h) != "CabinetWClass")
            return;
        var info = new GUI { size = Marshal.SizeOf(typeof(GUI)) };
        if (!GetGUIThreadInfo(0, ref info) || info.caret != IntPtr.Zero ||
            !new[] { "DirectUIHWND", "SysListView32" }.Contains(ClassOf(info.focus)))
            return;
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused == null || focused.Current.ControlType != ControlType.ListItem || focused.Current.IsPassword)
                return;
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
            string path = null;
            foreach (dynamic w in shell.Windows())
            {
                if ((long)w.HWND != h.ToInt64())
                    continue;
                dynamic selection = w.Document.SelectedItems();
                if (selection.Count != 1)
                    continue;
                if (path != null)
                    return;
                path = selection.Item(0).Path;
            }
            if (path == null || GetForegroundWindow() != h || path.StartsWith(@"\\") || !File.Exists(path))
                return;
            origin = h;
            files = new[] { path };
            index = 0;
            LoadFile(path);
            int version = generation;
            Task.Run(() =>
                     {
                         try
                         {
                             var names = Directory.EnumerateFiles(Path.GetDirectoryName(path))
                                             .Take(3000)
                                             .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
                                             .ToArray();
                             int i = Array.IndexOf(names, path);
                             if (i >= 0)
                                 BeginInvoke((Action)delegate {
                                     if (version == generation)
                                     {
                                         index = i;
                                         files = names;
                                     }
                                 });
                         }
                         catch (IOException)
                         {
                         }
                         catch (UnauthorizedAccessException)
                         {
                         }
                     });
        }
        catch (ElementNotAvailableException)
        {
            return;
        }
        catch (COMException e)
        {
            Text = e.Message;
        }
    }
    async void LoadFile(string path)
    {
        int version = ++generation;
        Clear();
        Text = Path.GetFileName(path) + "   ·   Orbit";
        picture.Visible = false;
        text.Visible = true;
        text.Text = "Открываю…";
        Reveal();
        try
        {
            object content = await Task.Run<object>(() => Read(path));
            if (generation != version)
            {
                if (content is Image)
                    ((Image)content).Dispose();
                return;
            }
            if (content is Image)
            {
                picture.Image = (Image)content;
                picture.Visible = true;
                text.Visible = false;
            }
            else
                text.Text = (string)content;
        }
        catch (Exception e)
        {
            if (version == generation)
                text.Text = e.Message;
        }
    }
    static object Read(string p)
    {
        var file = new FileInfo(p);
        switch (file.Extension.ToLowerInvariant())
        {
        case ".txt":
        case ".md":
        case ".log":
        case ".json":
        case ".toml":
        case ".xml":
        case ".css":
        case ".html":
        case ".csv":
        case ".rs":
        case ".py":
        case ".ini":
        case ".js":
            using (var reader = new StreamReader(p))
            {
                var buf = new char[131072];
                return new string(buf, 0, reader.ReadBlock(buf, 0, buf.Length));
            }
        case ".jpg":
        case ".jpeg":
        case ".gif":
        case ".png":
        case ".bmp":
        case ".tiff":
            if (file.Length > 48 * 1024 * 1024)
                throw new IOException("Изображение больше 48 МБ");
            using (var original = Image.FromFile(p))
            {
                if ((long)original.Width * original.Height > 32000000)
                    throw new IOException("Слишком большое разрешение");
                return new Bitmap(original);
            }
        default:
            return file.Name + "\r\n" + file.Length.ToString("N0") + " байт\r\n" + file.LastWriteTime;
        }
    }
}
