using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Reflection;
using Media = System.Windows.Media;
partial class Tool : Orbit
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
    sealed class Viewer : PictureBox
    {
        double zoom = 1;
        Point position, anchor;
        internal Func<int,bool> PageScroll;
        internal bool CanPan { get { return zoom > 1; } }
        internal Viewer()
        {
            Dock = DockStyle.Fill;
            DoubleBuffered = true;
            MouseWheel += (s,e) => {
                if(e.Delta!=0 && ((Control.ModifierKeys&Keys.Control)!=0 || PageScroll==null || !PageScroll(-Math.Sign(e.Delta))))
                    Zoom(e.Delta > 0 ? 1.25 : .8);
            };
            MouseDoubleClick += (s,e) => { if (e.Button==MouseButtons.Left) Zoom(0); };
            MouseDown += (s,e) => { anchor = e.Location; };
            MouseMove += (s,e) => {
                if (zoom <= 1 || e.Button != MouseButtons.Left) return;
                position.Offset(e.X - anchor.X,e.Y - anchor.Y);
                anchor = e.Location;
                Invalidate();
            };
        }
        internal void Zoom(double direction)
        {
            zoom = direction == 0 ? 1 : Math.Min(8,Math.Max(1,zoom*direction));
            if (zoom == 1) position = Point.Empty;
            Cursor = zoom > 1 ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            if (Image == null || Width == 0 || Height == 0) return;
            double scale = zoom * Math.Min((double)Width/Image.Width,(double)Height/Image.Height);
            int w = Math.Max(1,(int)(scale*Image.Width)), h = Math.Max(1,(int)(scale*Image.Height));
            int dx = Math.Max(0,(w-Width)/2), dy = Math.Max(0,(h-Height)/2);
            position.X = Math.Max(-dx,Math.Min(dx,position.X));
            position.Y = Math.Max(-dy,Math.Min(dy,position.Y));
            if (w==Image.Width && h==Image.Height)
                e.Graphics.DrawImageUnscaled(Image,(Width-w)/2+position.X,(Height-h)/2+position.Y);
            else
                e.Graphics.DrawImage(Image,new Rectangle((Width-w)/2+position.X,(Height-h)/2+position.Y,w,h));
        }
    }
    readonly Viewer picture = new Viewer();
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hwnd,int message,IntPtr wp,IntPtr lp);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd,int key,ref int value,int size);

    // Keep the content selectable without the native edit border, context
    // menu, vertical scrollbar or a second window chrome.
    sealed class DocumentText : TextBox
    {
        public DocumentText()
        {
            Dock=DockStyle.Fill;
            Multiline=true;
            ReadOnly=true;
            BorderStyle=BorderStyle.None;
            BackColor=Surface;
            ForeColor=Ink;
            ShortcutsEnabled=false;
        }
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            int lines=SystemInformation.MouseWheelScrollLines;
            if(lines<0) lines=Math.Max(1,Height/Font.Height-1);
            if(Environment.OSVersion.Platform==PlatformID.Win32NT)
                SendMessage(Handle,0xB6,IntPtr.Zero,(IntPtr)(-Math.Sign(e.Delta)*lines));
            else base.OnMouseWheel(e);
        }
        protected override void WndProc(ref Message m)
        {
            if(m.Msg!=0x7B) base.WndProc(ref m);
        }
    }
    readonly DocumentText text = new DocumentText();
    readonly Label hint = new Label { Dock=DockStyle.Fill, TextAlign=ContentAlignment.MiddleCenter,
        Padding=new Padding(28), Visible=false, UseMnemonic=false };
    bool media, picking, turning, muted=true;
    readonly Button speaker=new Button { Width=42, Height=31, FlatStyle=FlatStyle.Flat, AccessibleName="Звук", TabStop=false };
    readonly TrackBar volume=new TrackBar { Width=105, Height=30, AutoSize=false, Minimum=0, Maximum=100, Value=65, TickStyle=TickStyle.None };
    readonly FlowLayoutPanel audio=new FlowLayoutPanel { Dock=DockStyle.Bottom, Height=38, WrapContents=false, Visible=false };
    void MediaVolume()
    {
        speaker.Text=muted ? "🔇" : "🔊";
        speaker.AccessibleName=muted ? "Включить звук" : "Выключить звук";
        MediaCommand((char)(128+(muted ? 0 : volume.Value)));
    }
    void ToggleSound(){muted=!muted;MediaVolume();}
    void HideVolume(object sender,EventArgs e)
    {
        if(!audio.ClientRectangle.Contains(audio.PointToClient(Cursor.Position)))volume.Hide();
    }

    void MediaCommand(char action)
    {
        if (decoder == null || decoder.HasExited) return;
        try
        {
            decoder.StandardInput.BaseStream.WriteByte((byte)action);
            decoder.StandardInput.BaseStream.Flush();
        }
        catch (IOException e) { if (!decoder.HasExited) ShowMessage(e.Message); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int SHOpenWithDialog(IntPtr parent, ref OpenAs info);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct OpenAs { public string path, kind; public int flags; }
    Process decoder;
    int page, pages;
    bool held, escapeHeld, querying;
    int turns;
    int generation;
    int index;
    string[] files = {};
    object explorer;
    IntPtr origin;
    void Dismiss()
    {
        if(!Visible)return;
        // A different application may now own the keyboard. Never steal its focus.
        bool restore=origin!=IntPtr.Zero && GetForegroundWindow()==Handle;
        Hide();
        if(restore)SetForegroundWindow(origin);
    }
    void ShowMessage(string value)
    {
        picture.Visible=text.Visible=false;
        hint.Text=value;
        hint.Visible=true;
        Padding=Padding.Empty;
    }
    void MoveOrDismiss(object sender,MouseEventArgs e)
    {
        if(e.Button==MouseButtons.Right) { Dismiss(); return; }
        if(e.Button!=MouseButtons.Left || (sender==picture && picture.CanPan) ||
            (sender==text && ModifierKeys!=Keys.Alt)) return;
        if(Environment.OSVersion.Platform==PlatformID.Win32NT)
        {
            ReleaseCapture();
            SendMessage(Handle,0x112,(IntPtr)0xF012,IntPtr.Zero);
        }
    }
    void Fit(Size content)
    {
        var area=(origin!=IntPtr.Zero ? Screen.FromHandle(origin) : Screen.FromPoint(Cursor.Position)).WorkingArea;
        int availableWidth=Math.Max(1,area.Width*4/5), availableHeight=Math.Max(1,area.Height*4/5);
        var size=new Size(Math.Min(availableWidth,920),Math.Min(availableHeight,650));
        if(!content.IsEmpty)
        {
            double ratio=Math.Min(availableWidth/(double)content.Width,availableHeight/(double)content.Height);
            ratio=Math.Min(ratio, Math.Max(1,240d/Math.Max(content.Width,content.Height)));
            size.Width=Math.Min(availableWidth,Math.Max(64,(int)Math.Round(content.Width*ratio)));
            size.Height=Math.Min(availableHeight,Math.Max(64,(int)Math.Round(content.Height*ratio)));
        }
        Bounds=new Rectangle(area.Left+(area.Width-size.Width)/2,area.Top+(area.Height-size.Height)/2,size.Width,size.Height);
        var prior=Region;
        if(NativeCorners(this,true))Region=null;
        else using(var path=WindowOutline(0))Region=new Region(path);
        if(prior!=null)prior.Dispose();
    }
    void FitText(string content)
    {
        int line=text.Font.Height;
        int pad=Math.Max(14,line+3);
        Padding=new Padding(pad);
        if(content.Length>8192) {Fit(Size.Empty);return;}
        var flags=TextFormatFlags.NoPrefix|TextFormatFlags.WordBreak|TextFormatFlags.TextBoxControl|TextFormatFlags.ExpandTabs;
        int max=Math.Min(920-2*pad,Math.Max(420,line*42));
        var measure=TextRenderer.MeasureText(content,text.Font,new Size(max,Int32.MaxValue),flags);
        int width=Math.Min(max,Math.Max(line*22,measure.Width+line));
        int height=Math.Max(line*4,measure.Height+line);
        Fit(new Size(width+pad*2,Math.Min(650,height+pad*2)));
    }
    void Pick()
    {
        if(picking) return;
        picking=true;
        try
        {
            using (var picker=new OpenFileDialog { Title="Быстрый просмотр", CheckFileExists=true,RestoreDirectory=true })
            {
                if (picker.ShowDialog(this)!=DialogResult.OK) return;
                if (!Local(picker.FileName)) { Warn("Выберите локальный файл."); return; }
                files=new[]{picker.FileName}; index=0; explorer=null;
                LoadFile(files[0]);
            }
        }
        catch(Exception e) { Warn(e.Message); }
        finally { picking=false; }
    }
    delegate IntPtr PreviewHook(int code,IntPtr message,IntPtr data);
    [DllImport("user32.dll",SetLastError=true)] static extern IntPtr SetWindowsHookEx(int type,PreviewHook callback,IntPtr module,uint thread);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook,int code,IntPtr message,IntPtr data);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
    IntPtr keyboard;
    PreviewHook previewHook;
    System.Threading.Mutex uniquePreview;
    bool ownsPreview;
    Keys suppressed=Keys.None;
    Keys PreviewKeyCode
    {
        get { var configured=EffectiveKey(Keys.Space);return configured==Keys.None?Keys.Space:configured; }
    }

    IntPtr PreviewKey(int code,IntPtr message,IntPtr data)
    {
        if(code<0)return CallNextHookEx(keyboard,code,message,data);
        int kind=message.ToInt32();
        var key=(Keys)Marshal.ReadInt32(data);
        if(suppressed!=Keys.None && key==suppressed)
        {
            if(kind==0x101 || kind==0x105)suppressed=Keys.None;
            return new IntPtr(1);
        }
        bool isDown=kind==0x100 || kind==0x104;
        bool shortcut=key==PreviewKeyCode && CurrentModifiers()==EffectiveModifiers(Keys.Space);
        if(isDown && (Marshal.ReadInt32(data,8)&0x10)==0 && !picking && Enabled)
        {
            if(Visible && (shortcut || key==Keys.Space && CurrentModifiers()==0) &&
                (GetForegroundWindow()==Handle || GetForegroundWindow()==origin))
            {
                suppressed=key;
                BeginInvoke((Action)Dismiss);
                return new IntPtr(1);
            }
            if(shortcut && !Visible && !querying)
            {
                IntPtr source=GetForegroundWindow();
                if(CanPreview(source))
                {
                    suppressed=key;
                    held=true;
                    BeginInvoke((Action)delegate{if(!Visible && !querying && source==GetForegroundWindow())OpenSelection(source);});
                    return new IntPtr(1);
                }
            }
        }
        return CallNextHookEx(keyboard,code,message,data);
    }

    protected override void StartModule()
    {
        uniquePreview=new System.Threading.Mutex(true,@"Local\sTools.QuickPreview",out ownsPreview);
        if(!ownsPreview)throw new InvalidOperationException("Быстрый просмотр уже запущен.");
        AutoScaleMode=AutoScaleMode.None;
        FormBorderStyle=FormBorderStyle.None;
        StartPosition=FormStartPosition.Manual;
        ShowInTaskbar=false;
        TopMost=true;
        DoubleBuffered=true;
        KeyPreview=true;
        Controls.Add(hint);
        Controls.Add(text);
        Controls.Add(picture);
        audio.Controls.Add(speaker);audio.Controls.Add(volume);Controls.Add(audio);
        audio.BringToFront();
        volume.Hide();volume.AccessibleName="Громкость";
        speaker.Click+=(s,e)=>ToggleSound();
        speaker.MouseEnter+=(s,e)=>volume.Show();
        speaker.MouseLeave+=HideVolume;volume.MouseLeave+=HideVolume;audio.MouseLeave+=HideVolume;
        volume.Scroll+=(s,e)=>{muted=volume.Value==0;MediaVolume();};
        picture.PageScroll=delta=>{if(pages<=1)return false;Turn(delta);return true;};
        Deactivate+=(s,e)=>{if(!picking && Visible)Dismiss();};
        MouseDown+=MoveOrDismiss;
        hint.MouseDown+=MoveOrDismiss;
        text.MouseDown+=MoveOrDismiss;
        picture.MouseDown+=MoveOrDismiss;
        if(Environment.OSVersion.Platform==PlatformID.Win32NT)
        {
            int round=2;
            DwmSetWindowAttribute(Handle,33,ref round,sizeof(int));
        }
        VisibleChanged += delegate
        {
            if (!Visible)
            {
                // Hide may run inside ProcessCmdKey, before the next polling tick.
                held=true;
                generation++;
                Clear();
                explorer = null;
                files = new string[0];
                page=pages=0;turning=false;
            }
        };
        if(Environment.OSVersion.Platform==PlatformID.Win32NT)
        {
            previewHook=PreviewKey;
            keyboard=SetWindowsHookEx(13,previewHook,GetModuleHandle(null),0);
        }
        Every(32, Tick);
    }
    protected override bool ProcessCmdKey(ref Message message, Keys key)
    {
        if (key==Keys.Escape || key==Keys.Space ||
            ((key & Keys.KeyCode)==EffectiveKey(Keys.Space) && CurrentModifiers()==EffectiveModifiers(Keys.Space)))
        {
            // Ignore auto-repeat from the Space that opened the viewer.
            if (key != Keys.Escape && (message.LParam.ToInt64() & 0x40000000) != 0) return true;
            if(Visible && !picking && Enabled)Dismiss();
            return true;
        }
        if(key==(Keys.Control|Keys.O)) { Pick(); return true; }
        if(key==(Keys.Control|Keys.Enter) && files.Length>0)
        {
            var options=new OpenAs { path=files[index],flags=4 };
            int hr;
            picking=true;
            try {hr=SHOpenWithDialog(Handle,ref options);}
            finally {picking=false;}
            if (hr<0 && hr!=unchecked((int)0x800704C7)) Warn(Marshal.GetExceptionForHR(hr).Message);
            return true;
        }
        if(text.Visible)
        {
            if (key==(Keys.Control|Keys.A)) { text.SelectAll(); return true; }
            if (key==(Keys.Control|Keys.C)) { text.Copy(); return true; }
        }
        if(picture.Visible)
        {
            if(key==Keys.Add || key==Keys.Oemplus || key==(Keys.Shift|Keys.Oemplus)) { picture.Zoom(1.25); return true; }
            if(key==Keys.Subtract || key==Keys.OemMinus) { picture.Zoom(.8); return true; }
            if(key==Keys.D0 || key==Keys.NumPad0) { picture.Zoom(0); return true; }
            if(key==Keys.R && !media && picture.Image!=null)
            {
                turns=(turns+1)%4;
                picture.Image.RotateFlip(RotateFlipType.Rotate90FlipNone);
                picture.Zoom(0);
                Fit(picture.Image.Size);
                return true;
            }
        }
        if(media)
        {
            if(key==Keys.P) { MediaCommand('p'); return true; }
            if(key==Keys.M) { ToggleSound(); return true; }
            if(key==Keys.J || key==Keys.L) { MediaCommand(key==Keys.J ? '-' : '+'); return true; }
        }
        if (pages > 1 && (key == Keys.PageUp || key == Keys.PageDown))
        {
            Turn(key == Keys.PageUp ? -1 : 1);
            return true;
        }
        if (files.Length > 1 && (key == Keys.Left || key == Keys.Right))
        {
            int target = (index + files.Length + (key == Keys.Right ? 1 : -1)) % files.Length;
            try
            {
                dynamic view = explorer;
                dynamic folder = view.Folder;
                if (!String.Equals((string)folder.Self.Path, Path.GetDirectoryName(files[target]),
                                   StringComparison.OrdinalIgnoreCase)) return true;
                dynamic item = folder.ParseName(Path.GetFileName(files[target]));
                if (item == null || !Local(files[target])) return true;
                // Select, deselect others, scroll into view and focus the file.
                view.SelectItem(item, 1 | 4 | 8 | 16);
                index = target;
                LoadFile(files[index]);
            }
            catch (COMException e) { ShowMessage(e.Message); }
            catch (IOException e) { ShowMessage(e.Message); }
            catch (UnauthorizedAccessException e) { ShowMessage(e.Message); }
            return true;
        }
        return base.ProcessCmdKey(ref message, key);
    }
    void Clear()
    {
        var worker = decoder;
        decoder = null;
        if (worker != null)
        {
            try { if (!worker.HasExited) worker.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception error) { if (!worker.HasExited) Warn(error.Message); }
        }
        if (picture.IsDisposed) return;
        picture.Zoom(0);
        media=false;audio.Hide();volume.Hide();muted=true;
        turns=0;
        var prev = picture.Image;
        picture.Image = null;
        if (prev != null)
            prev.Dispose();
        if (!text.IsDisposed) text.Clear();
    }
    protected override void StopModule()
    {
        if(keyboard!=IntPtr.Zero){UnhookWindowsHookEx(keyboard);keyboard=IntPtr.Zero;}
        if(uniquePreview!=null)
        {
            if(ownsPreview)uniquePreview.ReleaseMutex();
            uniquePreview.Dispose();uniquePreview=null;
        }
        generation++;Clear();
    }
    void Turn(int delta)
    {
        if (!turning && files.Length != 0 && page + delta >= 0 && page + delta < pages)
        {
            turning=true;
            LoadFile(files[index], page + delta);
        }
    }
    protected override void Open()
    {
        if (Visible) { Reveal(); return; }
        Text="sTools · Быстрый просмотр";
        origin=Environment.OSVersion.Platform==PlatformID.Win32NT ? GetForegroundWindow() : IntPtr.Zero;
        Fit(new Size(600,180));
        ShowMessage("Выделите файл или папку в Проводнике и нажмите " +
            (EffectiveKey(Keys.Space)==Keys.None?"Space":HotkeyLabel(Keys.Space))+"."+
            "\r\n\r\nCtrl + O    Выбрать файл       Esc    Закрыть");
        Reveal();
    }
    // A visible preview never queries a selection. The hook consumes only
    // a preview chord when a file list in Explorer has focus.
    bool ShouldOpen(bool trigger,bool space,bool escape,uint modifiers)
    {
        bool start=trigger && !held;
        bool closeSpace=space && !held && modifiers==0;
        bool closeEscape=escape && !escapeHeld && modifiers==0;
        held=trigger || space;
        escapeHeld=escape;
        if(picking || !Enabled)return false;
        start=start && modifiers==EffectiveModifiers(Keys.Space);
        if(Visible)
        {
            if(closeEscape || closeSpace || start)Dismiss();
            return false;
        }
        return start && !querying && !ContainsFocus;
    }
    void Tick()
    {
        var key=PreviewKeyCode;
        bool space=Down(Keys.Space);
        bool trigger=key==Keys.Space?space:Down(key);
        if(suppressed!=Keys.None)return;
        if(!ShouldOpen(trigger,space,Visible && Down(Keys.Escape),CurrentModifiers()))return;
        if(keyboard!=IntPtr.Zero)return; // The hook owns opening; polling still handles dismissal.
        var window=GetForegroundWindow();
        if(CanPreview(window))OpenSelection(window);
    }
    bool CanPreview(IntPtr window)
    {
        if(!ExplorerView.Supported(ClassOf(window)))return false;
        var info=new GUI { size=Marshal.SizeOf(typeof(GUI)) };
        return GetGUIThreadInfo(0,ref info) && info.caret==IntPtr.Zero &&
            new[]{"DirectUIHWND","SysListView32"}.Contains(ClassOf(info.focus));
    }
    void OpenSelection(IntPtr h)
    {
        querying=true;
        try { PreviewExplorer(h); }
        catch (FileNotFoundException)
        {
            origin=h;
            Fit(new Size(540,180));
            ShowMessage("Компонент UI Automation недоступен. Выберите файл по Ctrl + O.");
            Reveal();
        }
        finally { querying=false; }
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    void PreviewExplorer(IntPtr h)
    {
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused == null || (focused.Current.ControlType != ControlType.ListItem &&
                focused.Current.ControlType != ControlType.DataItem) || focused.Current.IsPassword)
                return;
            dynamic document = ExplorerView.Focused(h);
            if (document == null) return;
            dynamic selection = document.SelectedItems();
            if (selection.Count != 1) return;
            string path = selection.Item(0).Path;
            if (String.IsNullOrEmpty(path) || GetForegroundWindow() != h || !Local(path) ||
                (!File.Exists(path) && !Directory.Exists(path)))
                return;
            if(Visible)return;
            explorer = document;
            origin = h;
            files = new[] { path };
            index = 0;
            LoadFile(path);
            int version = generation;
            Task.Run(() =>
                     {
                         try
                         {
                             var parent = Path.GetDirectoryName(path);
                             if (String.IsNullOrEmpty(parent)) return;
                             var names = Directory.EnumerateFileSystemEntries(parent)
                                             .Where(n => (File.GetAttributes(n) & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint | FileAttributes.Offline)) == 0)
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
        catch (IOException e) { Text = e.Message; }
        catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException e) { Text = e.Message; }
        catch (UnauthorizedAccessException e) { Text = e.Message; }
        catch (InvalidOperationException) { return; }
        catch (ElementNotAvailableException)
        {
            return;
        }
        catch (COMException e)
        {
            Text = e.Message;
        }
    }
    async void LoadFile(string path, int number = 0)
    {
        int version = ++generation;
        Clear();
        Text = Path.GetFileName(path) + "   ·   sTools";
        ShowMessage("Открываю…");
        if (!Visible) Fit(new Size(320,120));
        Reveal();
        if(version!=generation || !Visible)return;
        page = number;
        pages = 0;
        Process child = null;
        bool done = false;
        try
        {

            var start = new ProcessStartInfo(Application.ExecutablePath,
                (Environment.GetCommandLineArgs().ElementAtOrDefault(1) ?? "0") + " --decode " + Process.GetCurrentProcess().Id + " " + number + " \"" + path + "\"") {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardInput = true };
            media = !Directory.Exists(path) && IsMedia(Path.GetExtension(path).ToLowerInvariant());
            decoder = child = Process.Start(start);
            if(media){MediaVolume();audio.Show();}
            bool first = true;
            using (var input = new BinaryReader(child.StandardOutput.BaseStream))
            {
                while (generation == version)
                {
                    bool initial=first;
                    var read = Task.Run(() => Receive(input));
                    if (first)
                    {
                        first = false;
                        if (await Task.WhenAny(read, Task.Delay(30000)) != read && version == generation)
                        {
                            if (!child.HasExited) child.Kill();
                            try
                            {
                                var late = await read as Image;
                                if (late != null) late.Dispose();
                            }
                            catch (IOException) { /* Decoder was stopped before the first frame. */ }
                            throw new TimeoutException("Декодер не ответил за 30 с.");
                        }
                    }
                    var data = await read;
                    if (generation != version)
                    {
                        if (data is Image) ((Image)data).Dispose();
                        return;
                    }
                    if (data == null) { done = true; break; }
                    if (data is string)
                    {
                        if(media)
                        {
                            if(initial || !hint.Visible) Fit(new Size(540,180));
                            ShowMessage((string)data);
                        }
                        else
                        {
                            FitText((string)data);
                            hint.Visible=picture.Visible=false;
                            text.Text=(string)data;
                            text.Visible=true;
                            text.Focus();
                            text.Select(0,0);
                            text.ScrollToCaret();
                        }
                        continue;
                    }
                    var frame = (Bitmap)data;
                    if(turns!=0)frame.RotateFlip((RotateFlipType)turns);
                    var old = picture.Image;
                    picture.Image = frame;
                    if (old == null || old.Size!=frame.Size) Fit(frame.Size);
                    if (old != null) old.Dispose();
                    text.Visible=hint.Visible=false;
                    picture.Visible=true;
                    pages = (int)frame.Tag;turning=false;
                    if (pages > 1)
                    {
                        Text = Path.GetFileName(path) + "   ·   " + (page + 1) + " / " + pages;
                    }
                }
            }
        }
        catch (Exception e)
        {
            if (version == generation)
            {
                turning=false;
                Fit(new Size(560,210));
                ShowMessage("Просмотр недоступен. " + e.Message);
            }
        }
        finally
        {
            if (decoder == child && child != null)
            {
                decoder = null;
                media=false;audio.Hide();
                if (!done && !child.HasExited)
                {
                    try { child.Kill(); }
                    catch (InvalidOperationException) { /* The process exited concurrently. */ }
                    catch (System.ComponentModel.Win32Exception e) { if (!child.HasExited) Warn(e.Message); }
                }
            }
            if (child != null) child.Dispose();
        }
    }
    static bool Local(string path)
    {
        return path.Length > 3 && path[1] == ':' && path[2] == '\\' && path.IndexOf(':', 2) < 0 &&
            new DriveInfo(path.Substring(0, 3)).DriveType != DriveType.Network &&
            (File.GetAttributes(path) & (FileAttributes.Offline | FileAttributes.ReparsePoint)) == 0;
    }
    // Only bounded, uncompressed BGRA frames cross the process boundary.
    static object Receive(BinaryReader input)
    {
        int width = input.ReadInt32();
        if (width == -1) return null;
        if (width == 0)
        {
            int length = input.ReadInt32();
            if (length < 0 || length > 1024 * 1024) throw new InvalidDataException();
            var bytes = input.ReadBytes(length);
            if (bytes.Length!=length) throw new EndOfStreamException();
            return Encoding.UTF8.GetString(bytes);
        }
        int height = input.ReadInt32(), count = input.ReadInt32();
        if (width < 1 || height < 1 || (long)width * height > 32000000 || count < 0) throw new InvalidDataException();
        int size = width * height * 4;
        var pixels = input.ReadBytes(size);
        if (pixels.Length != size) throw new EndOfStreamException();
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb) { Tag = count };
        var bits = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, bitmap.PixelFormat);
        try { Marshal.Copy(pixels, 0, bits.Scan0, size); }
        finally { bitmap.UnlockBits(bits); }
        return bitmap;
    }
    static void Message(BinaryWriter output, string message)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(message);
        output.Write(0);
        output.Write(bytes.Length);
        output.Write(bytes);
        output.Flush();
    }
    static void Send(BinaryWriter output, Bitmap image, int count)
    {
        using (image)
        {
            var bits = image.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.ReadOnly,
                                      PixelFormat.Format32bppPArgb);
            try
            {
                var bytes = new byte[image.Width * image.Height * 4];
                Marshal.Copy(bits.Scan0, bytes, 0, bytes.Length);
                output.Write(image.Width);
                output.Write(image.Height);
                output.Write(count);
                output.Write(bytes);
            }
            finally { image.UnlockBits(bits); }
        }
    }
    public static bool RunDecoder(string[] args)
    {
        if (args.Length != 5 || args[1] != "--decode") return false;
        try
        {
            using (var owner = Process.GetProcessById(int.Parse(args[2])))
            using (var output = new BinaryWriter(Console.OpenStandardOutput()))
            {
                owner.Exited += delegate { Environment.Exit(0); };
                owner.EnableRaisingEvents = true;
                string path = args[4];
                try
                {
                    if (!Local(path)) throw new IOException("Требуется локальный файл.");
                    string ext = Path.GetExtension(path).ToLowerInvariant();
                    if (Directory.Exists(path)) Message(output,DirectorySummary(path));
                    else if (ext == ".gif") Gif(output,path);
                    else if (ext == ".pdf") Pdf(output, path, int.Parse(args[3]));
                    else if (IsMedia(ext))
                        Play(output, path, ext);
                    else
                    {
                        object result = Read(path);
                        if (result is Bitmap) Send(output, (Bitmap)result, 0);
                        else Message(output, (string)result);
                    }
                }
                catch (Exception e) { Message(output, "Просмотр недоступен. " + e.GetBaseException().Message); }
                output.Write(-1);
            }
        }
        catch (IOException) { return true; } // Viewer closed the pipe.
        catch (ArgumentException) { return true; } // Owner exited before startup.
        return true;
    }
    static Type Runtime(string name)
    {
        return Type.GetType("Windows." + name + ", Windows, ContentType=WindowsRuntime", true);
    }
    static object WaitFor(object operation, Type type)
    {
        var extensions = Type.GetType("System.WindowsRuntimeSystemExtensions, System.Runtime.WindowsRuntime, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089", true);
        var method = extensions.GetMethods().First(m => m.Name == "AsTask" && m.GetParameters().Length == 1 &&
            m.GetParameters()[0].ParameterType.Name == (type==null ? "IAsyncAction" : "IAsyncOperation`1"));
        if (type != null) method = method.MakeGenericMethod(type);
        var task = (Task)method.Invoke(null, new[] { operation });
        task.GetAwaiter().GetResult();
        return type == null ? null : task.GetType().GetProperty("Result").GetValue(task);
    }
    // Rasterize one page using Windows.Data.Pdf. No browser, script engine or active links.
    static void Pdf(BinaryWriter output, string path, int number)
    {
        var storage = Runtime("Storage.StorageFile");
        var pdf = Runtime("Data.Pdf.PdfDocument");
        var file = WaitFor(storage.GetMethod("GetFileFromPathAsync").Invoke(null, new object[] { path }), storage);
        var load = pdf.GetMethods().First(m => m.Name == "LoadFromFileAsync" && m.GetParameters().Length == 1);
        dynamic document = WaitFor(load.Invoke(null, new[] { file }), pdf);
        dynamic page = document.GetPage((uint)number);
        dynamic stream = Activator.CreateInstance(Runtime("Storage.Streams.InMemoryRandomAccessStream"));
        using ((IDisposable)page)
        using ((IDisposable)stream)
        {
            dynamic options = Activator.CreateInstance(Runtime("Data.Pdf.PdfPageRenderOptions"));
            double w = page.Size.Width, h = page.Size.Height;
            if (!(w > 0 && h > 0)) throw new InvalidDataException();
            options.DestinationWidth = (uint)Math.Max(1, 1800 * w / Math.Max(w, h));
            options.DestinationHeight = (uint)Math.Max(1, 1800 * h / Math.Max(w, h));
            WaitFor((object)page.RenderToStreamAsync(stream, options), null);
            stream.Seek(0UL);
            dynamic reader = Activator.CreateInstance(Runtime("Storage.Streams.DataReader"), new object[] { stream });
            using ((IDisposable)reader)
            {
                uint size = checked((uint)stream.Size);
                if (size > 32000000) throw new InvalidDataException();
                WaitFor((object)reader.LoadAsync(size), typeof(uint));
                var bytes = new byte[size];
                reader.ReadBytes(bytes);
                using (var buffer = new MemoryStream(bytes))
                using (var image = Image.FromStream(buffer))
                    Send(output, new Bitmap(image), (int)document.PageCount);
            }
        }
    }
    // Validate the frame budget on the same stream before GDI+ can allocate
    // a canvas per frame. Skip compressed data, never decompress it here.
    static void GifPalette(BinaryReader input,int packed)
    {
        if((packed&128)!=0)input.BaseStream.Seek(6L<<(packed&7),SeekOrigin.Current);
    }
    static int[] GifTiming(BinaryReader input,out int plays)
    {
        plays=1;
        string header=Encoding.ASCII.GetString(input.ReadBytes(6));
        if(header!="GIF89a" && header!="GIF87a")throw new InvalidDataException("Неверный формат GIF.");
        int w=input.ReadUInt16(),h=input.ReadUInt16();
        long pixels=(long)w*h;
        if(pixels==0 || pixels>32000000)throw new InvalidDataException("Слишком большое разрешение GIF.");
        byte fields=input.ReadByte();
        input.ReadUInt16();
        GifPalette(input,fields);
        var delays=new System.Collections.Generic.List<int>();
        int delay=100;
        for(;;)
        {
            int block=input.ReadByte();
            if(block==0x3b)break;
            if(block==0x2c)
            {
                int x=input.ReadUInt16(),y=input.ReadUInt16(),width=input.ReadUInt16(),height=input.ReadUInt16();
                if(width==0 || height==0 || x+width>w || y+height>h)
                    throw new InvalidDataException("Некорректная область кадра GIF.");
                if(delays.Count>=1000 || pixels*(delays.Count+1)>48000000)
                    throw new InvalidDataException("Слишком большая анимация GIF.");
                delays.Add(delay);
                delay=100;
                GifPalette(input,input.ReadByte());
                input.ReadByte(); // LZW code size
            }
            else if(block==0x21)
            {
                int kind=input.ReadByte();
                if(kind==0xf9)
                {
                    if(input.ReadByte()!=4)throw new InvalidDataException();
                    input.ReadByte();
                    int ticks=input.ReadUInt16();
                    delay=ticks==0?100:Math.Max(40,10*ticks);
                    input.ReadByte();
                }
                else if(kind==0xff)
                {
                    int size=input.ReadByte();
                    if(size==0)throw new InvalidDataException();
                    string app=Encoding.ASCII.GetString(input.ReadBytes(size));
                    if(app=="NETSCAPE2.0" || app=="ANIMEXTS1.0")
                    {
                        if(input.ReadByte()!=3 || input.ReadByte()!=1)throw new InvalidDataException();
                        int repeats=input.ReadUInt16();
                        plays=repeats==0?0:1+repeats;
                    }
                }
            }
            else throw new InvalidDataException("Некорректные данные GIF.");
            int length;
            while((length=input.ReadByte())!=0)input.BaseStream.Seek(length,SeekOrigin.Current);
        }
        if(delays.Count==0)throw new InvalidDataException("В GIF нет кадров.");
        return delays.ToArray();
    }
    static void Gif(BinaryWriter output,string path)
    {
        using(var file=File.OpenRead(path))
        using(var input=new BinaryReader(file))
        {
            if(file.Length>48*1024*1024)throw new IOException("Изображение больше 48 МБ");
            int plays;
            int[] delays=GifTiming(input,out plays);
            file.Position=0;
            using(var image=Image.FromStream(file,false,false))
            {
                if(delays.Length==1){Send(output,new Bitmap(image),0);return;}
                var dimension=new FrameDimension(image.FrameDimensionsList[0]);
                if(image.GetFrameCount(dimension)!=delays.Length)
                    throw new InvalidDataException("Не удалось прочитать все кадры GIF.");
                double scale=Math.Min(1,960d/Math.Max(image.Width,image.Height));
                var size=new Size(Math.Max(1,(int)(image.Width*scale)),Math.Max(1,(int)(image.Height*scale)));
                // Blocking writes provide backpressure. Only the decoder waits,
                // and it exits on viewer shutdown even during long frame delays.
                for(int pass=0;plays==0 || pass<plays;pass++)
                for(int i=0;i<delays.Length;i++)
                {
                    var clock=Stopwatch.StartNew();
                    image.SelectActiveFrame(dimension,i);
                    Send(output,new Bitmap(image,size),0);
                    output.Flush();
                    if(plays>0 && pass==plays-1 && i==delays.Length-1)return;
                    int remaining=delays[i]-(int)clock.ElapsedMilliseconds;
                    if(remaining>0)System.Threading.Thread.Sleep(remaining);
                }
            }
        }
    }

    static bool IsMedia(string ext)
    {
        return new[] { ".mp3", ".wav", ".mp4", ".m4a", ".mov" }.Contains(ext);
    }
    static void Play(BinaryWriter output, string path, string ext)
    {
        // Reject playlists, URLs and mislabelled files before invoking the platform codec.
        byte[] header = new byte[12];
        using (var file = File.OpenRead(path))
            if (file.Read(header, 0, 12) != 12) throw new InvalidDataException();
        string magic = Encoding.ASCII.GetString(header);
        bool valid = ext == ".wav" ? magic.StartsWith("RIFF") && magic.EndsWith("WAVE")
                   : ext == ".mp3" ? magic.StartsWith("ID3") || (header[0] == 255 && (header[1] & 224) == 224)
                   : magic.Substring(4, 4) == "ftyp";
        if (!valid) throw new InvalidDataException("Неизвестный контейнер.");
        var player = new Media.MediaPlayer { Volume=0 };
        using (var timer = new System.Windows.Forms.Timer { Interval = 50 })
        {
            player.MediaFailed += (s, e) => { Message(output, e.ErrorException.Message); Application.ExitThread(); };
            player.MediaEnded += delegate { Message(output, "Воспроизведение завершено"); Application.ExitThread(); };
            player.MediaOpened += delegate {
                int w = player.NaturalVideoWidth, h = player.NaturalVideoHeight;
                if (w == 0 || h == 0)
                {
                    timer.Interval = 500;
                    timer.Tick += delegate { Message(output, "▶   " + Path.GetFileName(path) + "\r\n" +
                        player.Position.ToString(@"hh\:mm\:ss")); };
                }
                else
                {
                    double scale = Math.Min(1, 800.0 / Math.Max(w, h));
                    w = Math.Max(1, (int)(w * scale));
                    h = Math.Max(1, (int)(h * scale));
                    var visual = new Media.DrawingVisual();
                    using (var dc = visual.RenderOpen()) dc.DrawVideo(player, new System.Windows.Rect(0, 0, w, h));
                    var frame = new Media.Imaging.RenderTargetBitmap(w, h, 96, 96, Media.PixelFormats.Pbgra32);
                    var bytes = new byte[w * h * 4];
                    timer.Tick += delegate {
                        frame.Render(visual);
                        frame.CopyPixels(bytes, w * 4, 0);
                        output.Write(w);
                        output.Write(h);
                        output.Write(0);
                        output.Write(bytes);
                        output.Flush();
                    };
                }
                timer.Start();
                var dispatcher = player.Dispatcher;
                bool stopped = false;
                Task.Run(delegate {
                    using (var commands = Console.OpenStandardInput())
                    {
                        int command;
                        while ((command = commands.ReadByte()) != -1)
                        {
                            int action = command;
                            dispatcher.BeginInvoke((Action)delegate {
                                if (action == 'p')
                                {
                                    stopped = !stopped;
                                    if (stopped) { player.Pause(); timer.Stop(); }
                                    else { player.Play(); timer.Start(); }
                                }
                                else if (action >= 128 && action <= 228) player.Volume = (action-128)/100.0;
                                else if (action == '-' || action == '+')
                                {
                                    double seconds = Math.Max(0,player.Position.TotalSeconds + (action == '+' ? 10 : -10));
                                    if (player.NaturalDuration.HasTimeSpan)
                                        seconds = Math.Min(seconds,player.NaturalDuration.TimeSpan.TotalSeconds);
                                    player.Position = TimeSpan.FromSeconds(seconds);
                                }
                            });
                        }
                    }
                });
            };
            try
            {
                player.Open(new Uri(path, UriKind.Absolute));
                player.Play();
                Application.Run();
            }
            finally { timer.Stop(); player.Close(); }
        }
    }
    static object Read(string p)
    {
        if (Directory.Exists(p)) return DirectorySummary(p);
        var file = new FileInfo(p);
        switch (file.Extension.ToLowerInvariant())
        {
        case ".zip":
            return ZipSummary(file);
        case ".docx":
        case ".odt":
        case ".rtf":
        case ".pptx":
        case ".xlsx":
            return OfficeText(file);
        case ".tsv":
        case ".h":
        case ".c":
        case ".hpp":
        case ".jsx":
        case ".mjs":
        case ".tsx":
        case ".ts":
        case ".vue":
        case ".kt":
        case ".go":
        case ".java":
        case ".sh":
        case ".ps1":
        case ".bat":
        case ".sql":
        case ".srt":
        case ".vtt":
        case ".cs":
        case ".yaml":
        case ".yml":
        case ".markdown":
        case ".cpp":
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
            return ReadPlain(p);
        case ".heic":
        case ".heif":
        case ".avif":
        case ".jxr":
            try { return WindowsPicture(file); }
            catch (NotSupportedException) { return "Для этого формата нужен кодек Windows. Можно открыть файл в конвертере sTools."; }
        case ".ico":
            if(file.Length>8*1024*1024)throw new IOException("Значок больше 8 МиБ.");
            using (var icon=new Icon(p,256,256))return icon.ToBitmap();
        case ".webp":
            if (file.Length > 32 * 1024 * 1024) throw new IOException("WebP больше 32 МБ");
            return DecodeWebP(File.ReadAllBytes(p));
        case ".jpg":
        case ".jpeg":
        case ".png":
        case ".bmp":
        case ".tif":
        case ".tiff":
            if (file.Length > 48 * 1024 * 1024)
                throw new IOException("Изображение больше 48 МБ");
            using (var original = Image.FromFile(p))
            {
                if ((long)original.Width * original.Height > 32000000)
                    throw new IOException("Слишком большое разрешение");
                FixOrientation(original);
                return new Bitmap(original);
            }
        default:
            return file.Name + "\r\n" + file.Length.ToString("N0") + " байт\r\n" + file.LastWriteTime;
        }
    }
}
