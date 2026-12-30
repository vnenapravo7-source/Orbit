using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Threading;
using System.Diagnostics;
using System.Windows.Forms;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

// Process selection belongs to this hub instance. The launcher no longer
// publishes the old "history"/"tasks" events, so each monitor owns one signal.
sealed class ProcessLink : IDisposable
{
    readonly MemoryMappedFile map;
    readonly EventWaitHandle changed;
    readonly string prefix;
    internal ProcessLink(int hub,string topic)
    {
        prefix=@"Local\sTools-process-"+hub+"-";
        map=MemoryMappedFile.CreateOrOpen(prefix+topic,16);
        changed=new EventWaitHandle(false,EventResetMode.AutoReset,prefix+topic+"-changed");
    }
    internal bool Notify(string topic,int pid,long started)
    {
        if(pid<=0 || started<=0) return false;
        try
        {
            using(var signal=EventWaitHandle.OpenExisting(prefix+topic+"-changed"))
            using(var other=MemoryMappedFile.OpenExisting(prefix+topic))
            using(var data=other.CreateViewAccessor())
            {
                data.Write(8,started);
                data.Write(0,pid);
                return signal.Set();
            }
        }
        catch(WaitHandleCannotBeOpenedException) { return false; }
        catch(FileNotFoundException) { return false; }
    }
    internal bool Read(out int pid,out long started)
    {
        pid=0; started=0;
        if(!changed.WaitOne(0))return false;
        using(var selection=map.CreateViewAccessor())
        {
            pid=selection.ReadInt32(0);
            started=selection.ReadInt64(8);
            return pid>0 && started>0 && started<=DateTime.UtcNow.ToFileTimeUtc();
        }
    }
    public void Dispose() { changed.Dispose(); map.Dispose(); }
}

// Both monitors compare counters from the same creation time and PID.
// No process memory, handles, command line or connection payload is read.
struct ProcessTotals
{
    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters { internal ulong ReadCalls,WriteCalls,OtherCalls,Read,Write,Other; }
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint rights,bool inherit,int id);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr process,
        out long start,out long exit,out long kernel,out long user);
    [DllImport("kernel32.dll")] static extern bool GetProcessIoCounters(IntPtr process,out IoCounters counters);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern bool QueryFullProcessImageName(
        IntPtr process,uint flags,System.Text.StringBuilder path,ref int length);
    internal ulong Read,Write;
    internal bool HasIo;
    internal long Started;
    internal double Milliseconds;
    internal string Image;

    internal static bool Query(int pid,out ProcessTotals totals,ProcessTotals? prior=null)
    {
        totals=new ProcessTotals();
        IntPtr process=OpenProcess(0x1000,false,pid);
        if(process==IntPtr.Zero)return false;
        try
        {
            long start,exit,kernel,user;
            if(!GetProcessTimes(process,out start,out exit,out kernel,out user) || exit!=0 || start<=0)return false;
            totals.Started=start;
            totals.Milliseconds=(kernel+user)/10000d;
            // Only the live process view asks for a grouping key. It is
            // neither persisted nor trusted for launching or closing a file.
            if(prior.HasValue)
            {
                if(prior.Value.Started==start)totals.Image=prior.Value.Image;
                else
                {
                    int length=1024;
                    var image=new System.Text.StringBuilder(length);
                    if(QueryFullProcessImageName(process,0,image,ref length))totals.Image=image.ToString();
                }
            }
            IoCounters counters;
            if(GetProcessIoCounters(process,out counters))
            {
                totals.HasIo=true;
                totals.Read=counters.Read;
                totals.Write=counters.Write;
            }
            return true;
        }
        finally { CloseHandle(process); }
    }

    internal static string ExecutablePath(int pid,long started)
    {
        if(pid<=0 || started<=0)return null;
        IntPtr process=OpenProcess(0x1000,false,pid);
        if(process==IntPtr.Zero)return null;
        try
        {
            long birth,exit,kernel,user;
            if(!GetProcessTimes(process,out birth,out exit,out kernel,out user) || birth!=started || exit!=0)
                return null;
            var path=new System.Text.StringBuilder(32768);
            int length=path.Capacity;
            return QueryFullProcessImageName(process,0,path,ref length)?path.ToString():null;
        }
        finally { CloseHandle(process); }
    }

    internal static double Rate(ulong previous,ulong now,double seconds)
    {
        if(now<previous || seconds<=0 || seconds>12 || Double.IsNaN(seconds) || Double.IsInfinity(seconds))return -1;
        return (now-previous)/seconds/1048576d;
    }
}

abstract class MonitorWorkspace : Orbit
{
    const string Release="https://github.com/Ray-lea/Argus/releases/download/v0.9.2/Argus_0.9.2_x64.exe";
    const string Digest="839be7cef06f5ce3321eb036329ff177396bd10995528fd63c2571c21d61eb1f";
    const long Bytes=63747464;
    readonly string path=Path.Combine(Root,"Argus","0.9.2","Argus_0.9.2_x64.exe");
    readonly Portable package=new Portable();
    Process argus;
    MediaButton open;
    System.Windows.Forms.Timer bridgeTimer;
    protected ProcessLink bridge;
    protected bool closing;
    protected virtual void ReceiveProcess(int pid,long started) {}
    sealed class Prompt : Orbit
    {
        public Prompt(string title,string message,string accept)
        {
            Text="sTools · "+title;
            Padding=new Padding(20,0,20,18);
            FormBorderStyle=FormBorderStyle.FixedToolWindow;
            ClientSize=new Size(552,260);
            var info=new Label { Text=message,Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft,UseMnemonic=false };
            var action=new FlowLayoutPanel { Dock=DockStyle.Bottom,Height=46,FlowDirection=FlowDirection.RightToLeft };
            var ok=new MediaButton(accept,234,()=>DialogResult=DialogResult.OK,true);
            var cancel=new MediaButton("Отмена",120,()=>DialogResult=DialogResult.Cancel);
            action.Controls.AddRange(new Control[]{ok,cancel});
            Controls.Add(info);
            Controls.Add(action);
            CancelButton=cancel;
            AcceptButton=cancel;
        }
    }
    protected bool Ask(string title,string message,string accept)
    {
        using(var dialog=new Prompt(title,message,accept)) return dialog.ShowDialog(Form.ActiveForm ?? this)==DialogResult.OK;
    }
    protected MediaButton Command(string text,int width,Action run,bool primary=false)
    {
        return new MediaButton(text,width,delegate {
            try { run(); }
            catch(Exception e) { Warn(e.Message); }
        },primary);
    }
    protected MediaButton Connect(string topic)
    {
        int hub;
        if(!Int32.TryParse(Environment.GetCommandLineArgs().ElementAtOrDefault(1),out hub))
            using(var current=Process.GetCurrentProcess()) hub=current.Id;
        bridge=new ProcessLink(hub,topic);
        open=Command(Available()?"Открыть Argus":"Argus · 60,8 МиБ",174,Full,true);
        bridgeTimer=Every(160,delegate {
            int pid;long start;
            if(bridge.Read(out pid,out start)) ReceiveProcess(pid,start);
        });
        return open;
    }
    bool Available()
    {
        var file=new FileInfo(path);
        return file.Exists && file.Length==Bytes && (file.Attributes&FileAttributes.ReparsePoint)==0;
    }
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr window,int action);
    async void Full()
    {
        if(closing || !open.Enabled) return;
        try
        {
            if(argus!=null && !argus.HasExited)
            {
                argus.Refresh();
                var window=argus.MainWindowHandle;
                if(window!=IntPtr.Zero) { ShowWindowAsync(window,9); SetForegroundWindow(window); return; }
                Warn("Argus работает в трее. Откройте его по значку или нажмите Ctrl + Alt + Esc.");
                return;
            }
            bool local=Available();
            if(!Ask("Argus 0.9.2",(local?"Запустить портативный Argus?":
                "Скачать портативный Argus с GitHub (60,8 МиБ) и открыть его?")+
                "\r\n\r\nОригинал открывается отдельно. В нём доступны дерево процессов, подробные графики, история, файлы и сеть. "+
                "История sTools остаётся в этом окне.\r\n\r\nЗапуск без установки служб и драйверов. "+
                "Для системной замены диспетчера используйте защищённую установку от разработчика.",
                local?"Открыть Argus":"Скачать и открыть")) return;
            open.Enabled=false;
            open.Text=local?"Проверка…":"Загрузка…";
            await Task.Run(delegate {
                if(!local) package.Fetch(Release,Bytes,Digest,path);
                if(package.Cancelled)return;
                using(var file=File.OpenRead(path))
                    if(file.Length!=Bytes || Portable.Hash(file)!=Digest || (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
                        throw new InvalidDataException("Проверка SHA-256 Argus не пройдена. Удалите изменённый EXE и повторите.");
            });
            if(closing || IsDisposed) return;
            if(argus!=null) argus.Dispose();
            argus=Portable.Start(new ProcessStartInfo(path){UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(path)},Digest);
            await Task.Delay(750);
            if(!closing && argus.HasExited && argus.ExitCode!=0)
                Warn("Argus завершился с кодом "+argus.ExitCode+". Проверьте поддержку DirectX 11 и версию Windows.");
        }
        catch(Exception e) { if(!closing && !IsDisposed) Warn(e.Message); }
        finally
        {
            if(!closing && !IsDisposed)
            {
                open.Text=Available()?"Открыть Argus":"Argus · 60,8 МиБ";
                open.Enabled=true;
            }
        }
    }
    protected override void StopModule()
    {
        closing=true;
        package.Dispose();
        if(bridgeTimer!=null) bridgeTimer.Dispose();
        if(bridge!=null) bridge.Dispose();
        if(argus==null) return;
        using(argus)
        {
            try
            {
                // A second invocation may hand off to an independently running
                // copy and exit. Never find or terminate processes by name.
                if(!argus.HasExited) { argus.Refresh(); argus.CloseMainWindow(); }
            }
            catch(Exception e) { Console.Error.WriteLine("Argus: "+e.Message); }
        }
    }
    protected sealed class Search : UserControl
    {
        public readonly TextBox Edit=new TextBox { BorderStyle=BorderStyle.None,ForeColor=Ink,BackColor=MediaStyle.Field };
        readonly Label hint=new Label { AutoSize=false,TextAlign=ContentAlignment.MiddleLeft,ForeColor=MediaStyle.Sub,
            BackColor=MediaStyle.Field,Cursor=Cursors.IBeam,AutoEllipsis=true };
        public Search(string placeholder,int width)
        {
            DoubleBuffered=true;
            Size=new Size(width,34);
            Margin=new Padding(3,3,5,4);
            hint.Text=Edit.AccessibleName=placeholder;
            Controls.Add(hint);
            Controls.Add(Edit);
            hint.Click+=delegate { Edit.Focus(); };
            Edit.TextChanged+=delegate { hint.Visible=Edit.TextLength==0 && !Edit.Focused; };
            Edit.GotFocus+=delegate { hint.Visible=false; Invalidate(); };
            Edit.LostFocus+=delegate { hint.Visible=Edit.TextLength==0; Invalidate(); };
            Edit.KeyDown+=(s,e)=> {
                if(e.KeyCode==Keys.Escape) { Edit.Clear(); e.SuppressKeyPress=true; }
                if(e.Control && e.KeyCode==Keys.A) { Edit.SelectAll(); e.SuppressKeyPress=true; }
            };
            MouseDown+=delegate { Edit.Focus(); };
        }
        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if(Edit==null) return;
            hint.Bounds=Edit.Bounds=new Rectangle(Height,(Height-Edit.PreferredHeight)/2,
                Math.Max(1,Width-Height-14),Edit.PreferredHeight);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g=e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode=SmoothingMode.AntiAlias;
            MediaStyle.Pill(g,new Rectangle(1,1,Width-3,Height-3),Height/2,MediaStyle.Field,Edit.Focused?Accent:MediaStyle.Edge);
            int r=Height/6,x=Height*9/16,y=Height*7/16;
            using(var pen=new Pen(MediaStyle.Sub,Math.Max(1.3f,Height/22f)))
            {
                g.DrawEllipse(pen,x-r,y-r,2*r,2*r);
                g.DrawLine(pen,x+r*3/4,y+r*3/4,x+r*3/2,y+r*3/2);
            }
        }
    }
    protected sealed class Chart : Panel
    {
        internal Chart() { DoubleBuffered=true; ResizeRedraw=true; }
    }
    // One scrollable, owner-painted table shared by the live view and the
    // history. Paint visible rows only. Keep the selected process across ticks.
    protected sealed class Table<T> : Control where T:class
    {
        readonly string[] headings;
        readonly int[] proportions;
        readonly Func<T,string[]> describe;
        readonly Func<T,T,bool> match;
        readonly ToolTip hint=new ToolTip { InitialDelay=420,ReshowDelay=150,AutoPopDelay=10000 };
        readonly List<T> rows=new List<T>();
        internal Action<int> Sort {get;set;}
        internal Action Changed;
        internal Func<T,int,Color> Tint;
        int offset,hover=-1,drag,held,sortColumn=-1,selection=-1;
        string empty;
        bool ascending,scrolling;
        internal int Count { get { return rows.Count; } }
        internal T[] Snapshot() { return rows.ToArray(); }
        internal void ToStart()
        {
            offset=0;
            hover=-1;
            hint.SetToolTip(this,null);
            SelectRow(-1,false);
        }
        internal T SelectedItem { get { return selection<0 || selection>=Count?null:rows[selection]; } }
        int RowHeight { get { return Math.Max(26,Font.Height*7/4); } }
        int VisibleRows { get { return Math.Max(1,Height/RowHeight-1); } }
        int MaxOffset { get { return Math.Max(0,Count-VisibleRows); } }
        int ScrollWidth { get { return Math.Max(10,Font.Height*3/4); } }
        Rectangle Thumb
        {
            get
            {
                int available=Height-RowHeight-6;
                if(MaxOffset==0 || available<=0) return Rectangle.Empty;
                int h=Math.Min(available,Math.Max(RowHeight,available*VisibleRows/Count));
                return new Rectangle(Width-ScrollWidth,RowHeight+3+(available-h)*offset/MaxOffset,ScrollWidth-4,h);
            }
        }
        internal Table(string title,string[] names,int[] weights,Func<T,string[]> cells,Func<T,T,bool> equal)
        {
            headings=names;
            proportions=weights;
            describe=cells;
            match=equal;
            AccessibleName=title;
            AccessibleRole=AccessibleRole.Table;
            Dock=DockStyle.Fill;
            TabStop=true;
            SetStyle(ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.Selectable|
                ControlStyles.AllPaintingInWmPaint|ControlStyles.ResizeRedraw,true);
        }
        static string CsvField(string value)
        {
            value=(value??"").Replace('\t',' ').Replace('\r',' ').Replace('\n',' ');
            string clean=value.TrimStart();
            if(clean.Length>0 && "=+-@".IndexOf(clean[0])>=0)value="'"+value;
            return "\""+value.Replace("\"","\"\"")+"\"";
        }
        internal void Export(IWin32Window owner,string name)
        {
            if(Count==0) throw new InvalidOperationException("Нет строк для экспорта.");
            using(var picker=new SaveFileDialog { Filter="Таблица CSV|*.csv",DefaultExt="csv",
                OverwritePrompt=true,RestoreDirectory=true,FileName=name+"-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+".csv" })
            {
                if(picker.ShowDialog(owner)!=DialogResult.OK)return;
                string path=picker.FileName,temp=path+"."+Guid.NewGuid().ToString("N")+".part";
                try
                {
                    using(var file=File.Open(temp,FileMode.CreateNew,FileAccess.Write))
                    using(var writer=new StreamWriter(file,new System.Text.UTF8Encoding(true)))
                    {
                        writer.WriteLine(String.Join(";",headings.Select(CsvField)));
                        foreach(var row in rows)writer.WriteLine(String.Join(";",describe(row).Select(CsvField)));
                    }
                    if(File.Exists(path))File.Replace(temp,path,null);
                    else File.Move(temp,path);
                }
                finally { if(File.Exists(temp))File.Delete(temp); }
            }
        }
        internal void Replace(IEnumerable<T> items,string placeholder,int column=-1,bool up=false)
        {
            T selected=SelectedItem;
            rows.Clear();
            rows.AddRange(items);
            empty=placeholder;
            sortColumn=column;
            ascending=up;
            offset=Math.Min(offset,MaxOffset);
            hover=-1;
            SelectRow(selected==null ? -1:rows.FindIndex(row=>match(row,selected)),false);
            Invalidate();
        }
        internal void Insert(T item,int max)
        {
            rows.Insert(0,item);
            if(rows.Count>max) rows.RemoveAt(max);
            if(offset>0) offset=Math.Min(MaxOffset,offset+1);
            if(selection>=0 && ++selection>=Count) SelectRow(-1,false);
            Invalidate();
        }
        int At(int y) { return y<RowHeight?-1:y/RowHeight-1+offset; }
        int LeftOf(int index)
        {
            int sum=0;
            for(int i=0;i<index;i++)sum+=proportions[i];
            return 5+(Width-10-ScrollWidth)*sum/proportions.Sum();
        }
        void SelectRow(int index,bool scroll)
        {
            selection=index>=0 && index<Count?index:-1;
            if(scroll && selection>=0)
                offset=Math.Max(0,Math.Min(selection,Math.Max(offset,selection-VisibleRows+1)));
            AccessibleDescription=SelectedItem==null ? null : String.Join(" ",describe(SelectedItem));
            if(Changed!=null) Changed();
            Invalidate();
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g=e.Graphics;
            g.Clear(Surface);
            if(Width<100 || Height<20) return;
            g.SmoothingMode=SmoothingMode.AntiAlias;
            int h=RowHeight;
            var bounds=new Rectangle(0,0,Width-1,Height-1);
            MediaStyle.Pill(g,bounds,h/2,MediaStyle.Field,Focused?MediaStyle.Accent:MediaStyle.Field);
            int[] sides=Enumerable.Range(0,headings.Length+1).Select(LeftOf).ToArray();
            for(int i=0;i<headings.Length;i++)
            {
                var cell=new Rectangle(sides[i]+6,0,sides[i+1]-sides[i]-10,h);
                bool active=i==sortColumn;
                if(active)
                {
                    int titleWidth=TextRenderer.MeasureText(g,headings[i],Font,Size.Empty,
                        TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix|TextFormatFlags.SingleLine).Width;
                    int n=Math.Max(3,h/8),x=Math.Min(cell.Right-n,cell.Left+titleWidth+3*n),y=h/2;
                    int sign=ascending?-1:1;
                    using(var mark=new SolidBrush(MediaStyle.Accent))
                        g.FillPolygon(mark,new[]{new Point(x-n,y-sign*n),new Point(x+n,y-sign*n),new Point(x,y+sign*n)});
                    cell.Width-=n*3;
                }
                MediaStyle.Draw(g,headings[i],Font,cell,active?MediaStyle.Accent:MediaStyle.Sub);
            }
            using(var line=new Pen(MediaStyle.Edge))g.DrawLine(line,10,h,Width-12,h);
            if(Count==0) MediaStyle.Draw(g,empty??"Нет данных",Font,new Rectangle(12,h,Width-24,Height-h),MediaStyle.Sub,
                TextFormatFlags.HorizontalCenter);
            for(int i=offset;i<Math.Min(Count,offset+VisibleRows);i++)
            {
                int y=(i-offset+1)*h;
                var area=new Rectangle(4,y+1,Width-8-ScrollWidth,h-2);
                if(i==selection || i==hover || (i&1)!=0)
                {
                    Color fill=i==selection?Color.FromArgb(43,MediaStyle.Accent):i==hover?Surface:Color.FromArgb(9,Ink);
                    using(var brush=new SolidBrush(fill))
                    using(var path=MediaStyle.Round(area,7)) g.FillPath(brush,path);
                }
                var item=rows[i];
                string[] cells=describe(item);
                for(int j=0;j<cells.Length;j++)
                {
                    var r=new Rectangle(sides[j]+6,y,sides[j+1]-sides[j]-10,h);
                    var color=Tint==null?Ink:Tint(item,j);
                    MediaStyle.Draw(g,cells[j],Font,r,color);
                }
            }
            var thumb=Thumb;
            if(!thumb.IsEmpty)
                MediaStyle.Pill(g,thumb,thumb.Width/2,scrolling?MediaStyle.Accent:MediaStyle.Sub,MediaStyle.Sub);
        }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if(e.Button!=MouseButtons.Left) return;
            if(e.Y<RowHeight)
            {
                if(Sort!=null) for(int i=0;i<headings.Length;i++) if(e.X<LeftOf(i+1)) { Sort(i); break; }
                return;
            }
            if(e.X>Width-ScrollWidth-4 && MaxOffset>0)
            {
                var thumb=Thumb;
                if(thumb.Contains(e.Location)) { Capture=scrolling=true; drag=e.Y; held=offset; }
                else offset=Math.Max(0,Math.Min(MaxOffset,offset+(e.Y<thumb.Y?-VisibleRows:VisibleRows)));
                Invalidate();
                return;
            }
            SelectRow(At(e.Y),false);
        }
        protected override void OnDoubleClick(EventArgs e)
        {
            // The column header and scrollbar must not open the last selected
            // application when sorting or paging through the table.
            var location=PointToClient(Cursor.Position);
            if(location.X>=Width-ScrollWidth-4 || At(location.Y)!=selection)return;
            if(SelectedItem!=null)base.OnDoubleClick(e);
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if(scrolling)
            {
                int difference=(e.Y-drag)*MaxOffset/Math.Max(1,Height-RowHeight-6-Thumb.Height);
                offset=Math.Max(0,Math.Min(MaxOffset,held+difference));
                Invalidate();
                return;
            }
            int index=At(e.Y);
            if(hover==index) return;
            hover=index;
            hint.SetToolTip(this,index<0 || index>=Count?null:String.Join("   ·   ",describe(rows[index])));
            Invalidate();
        }
        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            if(!Capture) { scrolling=false; Invalidate(); }
            base.OnMouseCaptureChanged(e);
        }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover=-1; Invalidate(); }
        protected override void OnResize(EventArgs e) { base.OnResize(e); if(rows!=null)offset=Math.Min(offset,MaxOffset); }
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            offset=Math.Max(0,Math.Min(MaxOffset,offset-3*Math.Sign(e.Delta)));
            hover=-1;
            Invalidate();
        }
        protected override bool ProcessCmdKey(ref Message m,Keys key)
        {
            if(Count==0) return base.ProcessCmdKey(ref m,key);
            int next=selection;
            switch(key)
            {
                case Keys.Up: next--; break;
                case Keys.Down: next++; break;
                case Keys.Home: next=0; break;
                case Keys.End: next=Count-1; break;
                case Keys.PageUp: next-=VisibleRows; break;
                case Keys.PageDown: next+=VisibleRows; break;
                case Keys.Enter: if(SelectedItem!=null)base.OnDoubleClick(EventArgs.Empty); return true;
                case Keys.Control|Keys.C:
                    if(SelectedItem!=null)
                        try { Clipboard.SetText(String.Join("\t",describe(SelectedItem))); }
                        catch(ExternalException ex) { Warn(ex.Message); }
                    return true;
                default: return base.ProcessCmdKey(ref m,key);
            }
            SelectRow(Math.Max(0,Math.Min(Count-1,next)),true);
            return true;
        }
        protected override void Dispose(bool disposing) { if(disposing) hint.Dispose(); base.Dispose(disposing); }
    }
}
