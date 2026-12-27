using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Diagnostics;
using System.Text;
using Microsoft.Win32.SafeHandles;
class Tool : Orbit
{
    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("dwmapi.dll")]
    static extern int DwmGetWindowAttribute(IntPtr h, int attribute, out RECT r, int size);
    sealed class Overlay : Form
    {
        public Overlay() { DoubleBuffered = true; SetStyle(ControlStyles.Opaque, true); }
    }
    struct RECT
    {
        public int l, t, r, b;
    }
    readonly string folderFile = Path.Combine(Root,"capture-folder.txt");
    string Folder()
    {
        if (File.Exists(folderFile))
        {
            if (new FileInfo(folderFile).Length>32768) throw new InvalidDataException("Проверьте папку сохранения.");
            string saved=File.ReadAllText(folderFile,new UTF8Encoding(false,true)).Trim();
            if (saved.Length>0)
            {
                if (!Path.IsPathRooted(saved) || saved.IndexOfAny(Path.GetInvalidPathChars())>=0)
                    throw new IOException("Некорректная папка. Выберите другую.");
                return Path.GetFullPath(saved);
            }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),"sTools");
    }

    // Use the Windows shell's current folder dialog. Only keep the path, never
    // a screenshot, unless the user explicitly presses Save.
    [ComImport, Guid("D57C7288-D4AD-4768-BE02-9D969532D960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFolderDialog
    {
        [PreserveSig] int Show(IntPtr window);
        void SetFileTypes();
        void SetFileTypeIndex();
        void GetFileTypeIndex();
        void Advise();
        void Unadvise();
        void SetOptions(uint flags);
        void GetOptions(out uint flags);
        void SetDefaultFolder(IShellItem item);
        void SetFolder(IShellItem item);
        void GetFolder();
        void GetCurrentSelection();
        void SetFileName();
        void GetFileName();
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)]string title);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)]string text);
        void SetFileNameLabel();
        void GetResult(out IShellItem item);
    }
    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem
    {
        void BindToHandler();
        void GetParent();
        void GetDisplayName(uint flags,[MarshalAs(UnmanagedType.LPWStr)]out string path);
    }
    [DllImport("shell32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int SHCreateItemFromParsingName(string path, IntPtr context, ref Guid iid, out IShellItem result);
    bool choosing;
    void ChooseFolder(IWin32Window owner)
    {
        if (choosing) return;
        choosing=true;
        IFolderDialog picker=null;
        IShellItem current=null, selected=null;
        try
        {
            picker=(IFolderDialog)Activator.CreateInstance(Type.GetTypeFromCLSID(
                new Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7"),true));
            uint flags;
            picker.GetOptions(out flags);
            picker.SetOptions(flags|0x20|0x40|0x800|0x02000000); // folders, filesystem, existing, no recent entries
            picker.SetTitle("Папка снимков sTools");
            picker.SetOkButtonLabel("Сохранять здесь");
            var iid=typeof(IShellItem).GUID;
            string initial=Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            try { string old=Folder(); if (Directory.Exists(old)) initial=old; }
            catch(Exception e) { Console.Error.WriteLine(e.Message); }
            if (SHCreateItemFromParsingName(initial,IntPtr.Zero,ref iid,out current)==0)
                picker.SetFolder(current);
            int result=picker.Show(owner.Handle);
            if(result==unchecked((int)0x800704C7)) return;
            Marshal.ThrowExceptionForHR(result);
            picker.GetResult(out selected);
            string path;
            selected.GetDisplayName(0x80058000,out path);
            if (!Directory.Exists(path)) throw new IOException("Папка больше недоступна.");
            string temporary=folderFile+"."+Guid.NewGuid().ToString("N")+".part";
            try
            {
                using (var stream=File.Open(temporary,FileMode.CreateNew,FileAccess.Write))
                using (var text=new StreamWriter(stream,new UTF8Encoding(false))) text.Write(path);
                if (File.Exists(folderFile)) File.Replace(temporary,folderFile,null);
                else File.Move(temporary,folderFile);
            }
            finally { if(File.Exists(temporary)) File.Delete(temporary); }
        }
        catch(Exception ex) { Warn("Не удалось выбрать папку. " + ex.Message); }
        finally
        {
            if (selected!=null) Marshal.ReleaseComObject(selected);
            if (current!=null) Marshal.ReleaseComObject(current);
            if (picker!=null) Marshal.ReleaseComObject(picker);
            choosing=false;
        }
    }

    System.Threading.EventWaitHandle folderSignal;
    Timer poll;
    volatile bool stopping;
    volatile NamedPipeServerStream camera;
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out uint id);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern IntPtr OpenProcess(uint rights,bool inherit,uint pid);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool QueryFullProcessImageName(IntPtr process,uint flags,StringBuilder name,ref int length);
    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);
    static bool FromCamera(NamedPipeServerStream incoming)
    {
        uint client;
        if(!GetNamedPipeClientProcessId(incoming.SafePipeHandle,out client) || client>int.MaxValue) return false;
        string expected=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"camera.exe");
        var process=OpenProcess(0x1000,false,client);
        if(process==IntPtr.Zero) return false;
        try
        {
            var actual=new StringBuilder(32768);
            int length=actual.Capacity;
            return QueryFullProcessImageName(process,0,actual,ref length) &&
                string.Equals(expected,actual.ToString(),StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseHandle(process); }
    }
    static int Read32(byte[] bytes,int index)
    {
        return bytes[index]<<24 | bytes[index+1]<<16 | bytes[index+2]<<8 | bytes[index+3];
    }
    static Bitmap DecodeShot(byte[] bytes)
    {
        if(bytes.Length<33 || Read32(bytes,0)!=unchecked((int)0x89504E47) ||
           Read32(bytes,4)!=0x0d0a1a0a || Read32(bytes,8)!=13 || Read32(bytes,12)!=0x49484452)
            throw new InvalidDataException("Снимок камеры не является PNG.");
        int w=Read32(bytes,16),h=Read32(bytes,20);
        if(w<2 || h<2 || w>8192 || h>8192 || (long)w*h>32000000)
            throw new InvalidDataException("Снимок больше 32 Мп.");
        using (var source=new MemoryStream(bytes,false))
        using (var image=Image.FromStream(source,false,true))
        {
            if (image.Width!=w || image.Height!=h) throw new InvalidDataException("Размеры снимка не совпадают.");
            return new Bitmap(image);
        }
    }
    async void ReceiveCamera(int hub)
    {
        try
        {
            var acl=new PipeSecurity();
            using (var identity=WindowsIdentity.GetCurrent())
            {
                acl.SetAccessRuleProtection(true,false);
                acl.AddAccessRule(new PipeAccessRule(identity.User,PipeAccessRights.FullControl,AccessControlType.Allow));
            }
            while(!stopping)
            {
                using(var pipe=new NamedPipeServerStream("sTools-capture-"+hub, PipeDirection.InOut,1,
                    PipeTransmissionMode.Byte,PipeOptions.Asynchronous,65536,4096,acl))
                {
                    camera=pipe;
                    if(stopping) return;
                    await pipe.WaitForConnectionAsync().ConfigureAwait(false);
                    if(stopping) return;
                    using (var timeout=new System.Threading.Timer(delegate { pipe.Dispose(); },null,15000,-1))
                    {
                        try
                        {
                            if(!FromCamera(pipe)) { pipe.WriteByte(0); continue; }
                            byte[] bytes;
                            using(var input=new BinaryReader(pipe,Encoding.UTF8,true))
                            {
                                int length=input.ReadInt32();
                                if(length<33 || length>32*1024*1024) throw new InvalidDataException("Неверная длина PNG.");
                                bytes=input.ReadBytes(length);
                                if(bytes.Length!=length) throw new EndOfStreamException();
                            }
                            if (stopping) return;
                            using (var copy=DecodeShot(bytes))
                            {
                                // Only the UI thread can accept a new modal edit.
                                bool accepted=(bool)Invoke((Func<bool>)delegate {
                                    if(stopping || busy || saving || choosing) return false;
                                    var shot=(Bitmap)copy.Clone();
                                    busy=true;
                                    BeginInvoke((Action)delegate {
                                        if (stopping) { shot.Dispose(); busy=false; return; }
                                        try { Edit(shot); }
                                        catch (Exception e) { Warn(e.Message); }
                                    });
                                    return true;
                                });
                                pipe.WriteByte(accepted?(byte)1:(byte)0);
                                pipe.Flush();
                            }
                        }
                        catch(Exception ex)
                        {
                            if(!stopping)
                            {
                                Console.Error.WriteLine("Камера: "+ex.Message);
                                try { if(pipe.IsConnected) pipe.WriteByte(0); }
                                catch (IOException) { /* Camera cancelled. */ }
                                catch (ObjectDisposedException) { /* Timeout. */ }
                            }
                        }
                    }
                }
                camera=null;
            }
        }
        catch(Exception ex) { if(!stopping) Console.Error.WriteLine("Связь с камерой: "+ex.Message); }
        finally { camera=null; }
    }
    protected override void StopModule()
    {
        stopping=true;
        if (poll!=null) poll.Dispose();
        if (folderSignal!=null) folderSignal.Dispose();
        var pipe=camera;
        if (pipe!=null) pipe.Dispose();
    }
    protected override void StartModule()
    {
        int self;
        using(var process=Process.GetCurrentProcess()) self=process.Id;
        folderSignal=new System.Threading.EventWaitHandle(false,System.Threading.EventResetMode.AutoReset,IpcPrefix+"folder-"+self);
        poll=Every(160,delegate {
            if(!choosing && !busy && !saving && folderSignal.WaitOne(0)) ChooseFolder(this);
        });
        int hub;
        var args=Environment.GetCommandLineArgs();
        if(args.Length>1 && int.TryParse(args[1],out hub) && hub>0) ReceiveCamera(hub);
        Hotkey(Keys.S, RegionShot);
        Hotkey(Keys.F, delegate { Take(SystemInformation.VirtualScreen); });
        Hotkey(Keys.M, delegate { Take(Screen.FromPoint(Cursor.Position).Bounds); });
        Hotkey(Keys.W, delegate {
            RECT r;
            var target = GetForegroundWindow();
            if (DwmGetWindowAttribute(target, 9, out r, Marshal.SizeOf(typeof(RECT))) == 0 ||
                GetWindowRect(target, out r))
                Take(Rectangle.Intersect(SystemInformation.VirtualScreen, Rectangle.FromLTRB(r.l, r.t, r.r, r.b)));
        });
    }
    protected override void Open()
    {
        RegionShot();
    }
    void Take(Rectangle box)
    {
        if (busy || saving || choosing || box.Width < 2 || box.Height < 2)
            return;
        var bmp = new Bitmap(box.Width, box.Height, PixelFormat.Format24bppRgb);
        try
        {
            using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(box.Left, box.Top, 0, 0, box.Size);
        }
        catch { bmp.Dispose(); throw; }
        Edit(bmp);
    }
    void Edit(Bitmap image)
    {
        busy=true;
        try
        {
            var bounds=Screen.FromPoint(Cursor.Position).WorkingArea;
            int width = Math.Min(bounds.Width * 9 / 10, Math.Max(1040, image.Width + 48));
            int height = Math.Min(bounds.Height * 9 / 10, Math.Max(640, image.Height + 200));
            bounds = new Rectangle(bounds.Left+(bounds.Width-width)/2, bounds.Top+(bounds.Height-height)/2, width, height);
            using (image)
            using (var editor=new ShotEditor(image,bounds,Surface.GetBrightness()<.5,ChooseFolder,Save,Warn))
                editor.ShowDialog();
        }
        finally { busy=false; }
    }
    static void CopyResult(Bitmap image, byte[] png)
    {
        // The Windows clipboard also needs CF_BITMAP for apps that ignore PNG.
        var data=new DataObject();
        if (Environment.OSVersion.Platform==PlatformID.Win32NT)
            data.SetImage(image);
        else
            data.SetData("image/png",false,png);
        data.SetData("PNG",false,new MemoryStream(png,false));
        Clipboard.SetDataObject(data,true,5,50);
    }
    bool saving;
    static void WritePng(byte[] png, string path)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using (var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write))
                stream.Write(png,0,png.Length);
            File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    async Task Save(Bitmap image, bool saveFile)
    {
        saving=true;
        try
        {
            string dir=saveFile ? Folder() : null;
            byte[] png=await Task.Run(delegate {
                using (var stream=new MemoryStream())
                {
                    image.Save(stream,ImageFormat.Png);
                    var bytes=stream.ToArray();
                    if(saveFile)
                    {
                        Directory.CreateDirectory(dir);
                        string name=DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff")+".png";
                        WritePng(bytes,Path.Combine(dir,name));
                    }
                    return bytes;
                }
            });
            if (!saveFile && !stopping) CopyResult(image,png);
        }
        finally { saving=false; }
    }
    static Rectangle Selection(Rectangle bounds, Point origin, Point cursor)
    {
        return Rectangle.Intersect(bounds, Rectangle.FromLTRB(
            Math.Min(origin.X, cursor.X), Math.Min(origin.Y, cursor.Y),
            Math.Max(origin.X, cursor.X), Math.Max(origin.Y, cursor.Y)));
    }
    bool busy;
    void RegionShot()
    {
        if (busy || saving || choosing)
            return;
        busy = true;
        try
        {
            var screen = SystemInformation.VirtualScreen;
            Bitmap selection=null;
            using (var bmp = new Bitmap(screen.Width, screen.Height, PixelFormat.Format32bppPArgb)) using (
                var overlay = new Overlay { Text = "sTools", FormBorderStyle = FormBorderStyle.None,
                                         StartPosition = FormStartPosition.Manual, Bounds = screen, TopMost = true,
                                         Cursor = Cursors.Cross, KeyPreview = true })
            {
                using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(screen.Location, Point.Empty, screen.Size);
                Point origin = Point.Empty;
                Rectangle box = Rectangle.Empty;
                bool drag = false;
                overlay.KeyDown += (s, e) =>
                {
                    if (e.KeyCode == Keys.Escape)
                        overlay.Close();
                };
                overlay.MouseDown += (s, e) =>
                {
                    if (e.Button != MouseButtons.Left)
                    {
                        overlay.Close();
                        return;
                    }
                    origin = e.Location;
                    drag = true;
                };
                overlay.MouseMove += (s, e) =>
                {
                    if (drag)
                    {
                        Rectangle old = box;
                        box = Selection(overlay.ClientRectangle, origin, e.Location);
                        if (old == box) return;
                        var dirty = old.IsEmpty ? box : Rectangle.Union(old,box);
                        dirty.Inflate(140, Font.Height+6);
                        overlay.Invalidate(dirty);
                    }
                };
                overlay.Paint += (s, e) =>
                {
                    Rectangle clip = e.ClipRectangle;
                    e.Graphics.DrawImage(bmp, clip, clip, GraphicsUnit.Pixel);
                    var state = e.Graphics.Save();
                    e.Graphics.ExcludeClip(box);
                    using (var shade = new SolidBrush(Color.FromArgb(120, 0, 0, 0)))
                        e.Graphics.FillRectangle(shade, clip);
                    e.Graphics.Restore(state);
                    if (box.Width > 0 && box.Height > 0)
                    {
                        e.Graphics.DrawRectangle(Pens.White, Rectangle.Inflate(box,1,1));
                        using (var outline = new Pen(Color.OrangeRed,2)) e.Graphics.DrawRectangle(outline, box);
                        string label = box.Width + " × " + box.Height;
                        var size = TextRenderer.MeasureText(label, Font);
                        var display = overlay.RectangleToClient(Screen.FromPoint(Cursor.Position).Bounds);
                        int left = Math.Max(display.Left, Math.Min(display.Right - size.Width, box.Left));
                        int top = Math.Max(display.Top, Math.Min(display.Bottom - size.Height, box.Top - size.Height));
                        TextRenderer.DrawText(e.Graphics, label, Font, new Point(left, top), Color.White, Color.Black);
                    }
                };
                overlay.MouseUp += (s, e) =>
                {
                    if (e.Button != MouseButtons.Left) return;
                    if (drag)
                        box = Selection(overlay.ClientRectangle, origin, e.Location);
                    if (drag && box.Width > 1 && box.Height > 1)
                        overlay.DialogResult = DialogResult.OK;
                    else
                        overlay.Close();
                };
                if (overlay.ShowDialog() == DialogResult.OK)
                    selection=bmp.Clone(box, bmp.PixelFormat);
            }
            if (selection!=null) Edit(selection);
        }
        finally
        {
            busy = false;
        }
    }
}
