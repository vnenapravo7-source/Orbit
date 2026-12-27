using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Windows.Forms;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Text;
using System.Collections.Generic;

class Tool : Orbit
{
    internal static Bitmap WebP(byte[] data) { return DecodeWebP(data); }
    // Used by the offline regression checks. This path never downloads files.
    internal static void ConvertFiles(string[] paths,string ext)
    {
        using(var batch=new Conversion(Root)) batch.Run(ConvertSource.Inspect(paths),ext,false);
    }
    sealed class Consent : Orbit
    {
        internal Consent(bool retry,bool repair)
        {
            Text="sTools · Кодеки";
            FormBorderStyle=FormBorderStyle.FixedToolWindow;
            Padding=new Padding(20,0,20,16);
            ClientSize=new Size(500,208);
            TopMost=true;
            var caption=new Label { Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft,Text=
                (repair?"Проверка FFmpeg не пройдена. Для восстановления нужен исходный пакет.":
                 retry?"Windows не смогла преобразовать видео. Можно повторить с FFmpeg.":
                    "Для этого формата нужен FFmpeg 9.1.")+
                "\r\n\r\nСкачать один раз с GitHub (GyanD, 114 МиБ)? Файлы останутся на компьютере. "+
                "Установка в систему не требуется." };
            var actions=new FlowLayoutPanel { Dock=DockStyle.Bottom,Height=50,FlowDirection=FlowDirection.RightToLeft };
            var yes=ButtonFor("Скачать и продолжить",()=>DialogResult=DialogResult.OK);
            var no=ButtonFor("Отмена",()=>DialogResult=DialogResult.Cancel);
            actions.Controls.Add(yes);
            actions.Controls.Add(no);
            Controls.Add(caption);
            Controls.Add(actions);
            AcceptButton=yes;
            CancelButton=no;
        }
    }
    sealed class Activity : Orbit
    {
        internal readonly Label Status=new Label { Text="Подготовка…",Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft };
        internal Activity(Action cancel)
        {
            Text="sTools · Конвертация";
            FormBorderStyle=FormBorderStyle.FixedToolWindow;
            Padding=new Padding(18,0,18,14);
            ClientSize=new Size(458,68);
            var button=ButtonFor("Отмена",cancel);
            button.Dock=DockStyle.Right;
            Controls.Add(Status);
            Controls.Add(button);
            CancelButton=button;
            FormClosing+=(s,e)=> { if(e.CloseReason==CloseReason.UserClosing) { e.Cancel=true; cancel(); } };
        }
        internal void Display() { Reveal(); }
    }

    sealed class Receipt : Form
    {
        readonly Timer lifetime=new Timer { Interval=3200 };
        internal Receipt(string message)
        {
            DoubleBuffered=true;
            TopMost=true;
            ShowInTaskbar=false;
            StartPosition=FormStartPosition.Manual;
            FormBorderStyle=FormBorderStyle.None;
            BackColor=Surface;
            ForeColor=Ink;
            Font=new Font("Segoe UI",10.5f);
            var screen=Screen.FromPoint(Cursor.Position).WorkingArea;
            ClientSize=new Size(Math.Min(screen.Width-24,Math.Max(370,Font.Height*20)),Math.Max(78,Font.Height*4));
            Location=new Point(screen.Right-Width-12,screen.Bottom-Height-12);
            using(var path=new System.Drawing.Drawing2D.GraphicsPath())
            {
                const int d=32;
                path.AddArc(0,0,d,d,180,90);
                path.AddArc(Width-d,0,d,d,270,90);
                path.AddArc(Width-d,Height-d,d,d,0,90);
                path.AddArc(0,Height-d,d,d,90,90);
                path.CloseFigure();
                Region=new Region(path);
            }
            var body=new Label { Text=message,UseMnemonic=false,Dock=DockStyle.Fill,Padding=new Padding(20,0,20,0),
                TextAlign=ContentAlignment.MiddleLeft };
            body.Click+=delegate { Close(); };
            Controls.Add(body);
            lifetime.Tick+=delegate { Close(); };
            FormClosed+=delegate { lifetime.Dispose(); };
            lifetime.Start();
        }
        protected override bool ShowWithoutActivation { get { return true; } }
    }
    Receipt receipt;
    ConvertSource[] sources;
    string[] formats=new string[0];
    string note;
    int highlighted=-1;
    bool held,pressed,dragPopup,picking,stopping;
    Point start;
    DateTime release;
    Conversion current;
    Activity activity;
    Timer dragTimer;
    System.Threading.Thread worker;

    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    static extern int GetClassName(IntPtr hwnd,StringBuilder text,int count);
    static bool FromExplorer()
    {
        if(Environment.OSVersion.Platform!=PlatformID.Win32NT) return false;
        var name=new StringBuilder(80);
        GetClassName(GetForegroundWindow(),name,name.Capacity);
        return ExplorerView.Supported(name.ToString());
    }
    static string[] ExplorerSelection()
    {
        if(!FromExplorer()) return null;
        IntPtr foreground=GetForegroundWindow();
        try
        {
            dynamic document=ExplorerView.Focused(foreground);
            if(document==null)return null;
            var paths=new List<string>();
            dynamic items=document.SelectedItems();
            if(items.Count<1 || items.Count>100) return null;
            for(int i=0;i<items.Count;i++)
            {
                dynamic item=items.Item(i);
                if((bool)item.IsFolder) return null;
                paths.Add((string)item.Path);
            }
            return GetForegroundWindow()==foreground && paths.Count>0 ? paths.ToArray() : null;
        }
        catch(COMException) { return null; }
        catch(Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return null; }
    }

    protected override bool ShowWithoutActivation { get { return dragPopup; } }
    protected override void StartModule()
    {
        Text="sTools · Конвертер";
        TopMost=true;
        FormBorderStyle=FormBorderStyle.None;
        ShowInTaskbar=false;
        StartPosition=FormStartPosition.Manual;
        AutoScaleMode=AutoScaleMode.None;
        DoubleBuffered=true;
        AllowDrop=true;
        MouseMove+=(s,e)=>Highlight(e.Location);
        MouseClick+=(s,e)=>{
            if(e.Button!=MouseButtons.Left) { Dismiss(); return; }
            int value=Sector(e.X,e.Y);
            if(value<0) PickFiles(); else Choose(value);
        };
        DragEnter+=(s,e)=>{
            if(current!=null || picking || !e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effect=DragDropEffects.None; return; }
            try { SetSources(e.Data.GetData(DataFormats.FileDrop) as string[]); }
            catch(Exception ex) { ResetChoice(ex.Message); }
            DragPosition(s,e);
        };
        DragOver+=DragPosition;
        DragLeave+=delegate { highlighted=-1; Invalidate(); };
        DragDrop+=(s,e)=>{
            DragPosition(s,e);
            if(e.Effect!=DragDropEffects.Copy || sources==null) { Dismiss(); return; }
            dragPopup=false;
            if(highlighted<0) { Activate(); return; }
            int value=highlighted;
            BeginInvoke((Action)delegate { Choose(value); });
        };
        Hotkey(Keys.C,Open);
        dragTimer=Every(50,WatchDrag);
    }
    protected override void StopModule()
    {
        stopping=true;
        if(dragTimer!=null){dragTimer.Dispose();dragTimer=null;}
        if(current!=null) current.Cancel();
        if(worker!=null && worker.IsAlive) worker.Join(3500);
        if(receipt!=null) receipt.Close();
        if(activity!=null) activity.Dispose();
    }
    protected override bool ProcessCmdKey(ref Message m,Keys key)
    {
        if(key==Keys.Escape) { Dismiss(); return true; }
        if(key==(Keys.Control|Keys.O)) { PickFiles(); return true; }
        if(formats.Length>0)
        {
            if(key==Keys.Enter) { if(highlighted>=0) Choose(highlighted); return true; }
            if(key==Keys.Right || key==Keys.Down || key==Keys.Left || key==Keys.Up)
            {
                int direction=key==Keys.Right || key==Keys.Down ? 1 : -1;
                if(highlighted<0) highlighted=direction==1?0:formats.Length-1;
                else highlighted=(highlighted+formats.Length+direction)%formats.Length;
                Invalidate();
                return true;
            }
        }
        return base.ProcessCmdKey(ref m,key);
    }
    void ResetChoice(string message)
    {
        note=message;
        sources=null;
        formats=new string[0];
        highlighted=-1;
        AccessibleName=message;
        Invalidate();
    }
    void Dismiss()
    {
        dragPopup=false;
        Hide();
        ResetChoice(null);
    }
    void SetSources(string[] paths)
    {
        var items=ConvertSource.Inspect(paths);
        formats=ConvertSource.CommonTargets(items);
        sources=items;
        note=null;
        highlighted=-1;
        AccessibleName="Исходный формат "+SourceName()+". Выберите стрелками и нажмите Enter. "+string.Join(", ",formats);
        Invalidate();
    }
    string SourceName()
    {
        return sources.All(item=>item.Format==sources[0].Format) ? sources[0].Format :
            sources.Length+" файлов";
    }
    protected override void Open()
    {
        if(stopping || picking) return;
        if(current!=null) { if(activity!=null) activity.Display(); return; }
        if(Visible) { Reveal(); return; }
        var paths=ExplorerSelection();
        if(paths==null) { PickFiles(); return; }
        try { SetSources(paths); ShowWheel(); }
        catch(Exception ex) { Warn(ex.Message); }
    }
    void PickFiles()
    {
        if(current!=null || picking) return;
        picking=true;
        dragPopup=false;
        try
        {
            using(var picker=new OpenFileDialog {
                Title="Выберите файлы для конвертации",Multiselect=true,CheckFileExists=true,RestoreDirectory=true,
                Filter="Все файлы|*.*|Изображения|*.png;*.jpg;*.jpeg;*.heic;*.heif;*.avif;*.gif;*.bmp;*.tif;*.tiff;*.ico;*.webp;*.tga;*.ppm;*.pgm"+
                    "|Видео и аудио|*.mp4;*.mov;*.avi;*.mkv;*.wmv;*.m4v;*.webm;*.ts;*.m2ts;*.flv;*.ogv;*.3gp;*.3g2;*.mpg;*.mpeg;*.vob;*.mp3;*.mp2;*.m4a;*.m4b;*.mka;*.wma;*.wav;*.flac;*.ogg;*.opus;*.aac"+
                    "|Документы|*.docx;*.xlsx;*.pptx;*.odt;*.txt;*.md;*.csv;*.tsv;*.rtf;*.html;*.htm;*.pdf;*.log;*.json;*.xml" })
            {
                if(picker.ShowDialog(this)!=DialogResult.OK) return;
                SetSources(picker.FileNames);
                ShowWheel();
            }
        }
        catch(Exception ex) { Warn(ex.Message); }
        finally { picking=false; }
    }
    void ShowWheel()
    {
        Point cursor=Cursor.Position;
        Rectangle r=Screen.FromPoint(cursor).WorkingArea;
        int size=Math.Min(Math.Max(430,Font.Height*23),Math.Min(r.Width,r.Height));
        ClientSize=new Size(size,size);
        using(var path=new System.Drawing.Drawing2D.GraphicsPath())
        {
            path.AddEllipse(ClientRectangle);
            Region=new Region(path);
        }
        Location=new Point(Math.Max(r.Left,Math.Min(r.Right-Width,cursor.X-Width/2)),
            Math.Max(r.Top,Math.Min(r.Bottom-Height,cursor.Y-Height/2)));
        Show();
        if(!dragPopup) { Activate(); SetForegroundWindow(Handle); }
    }
    void WatchDrag()
    {
        if(picking || current!=null) return;
        bool down=Down(Keys.LButton);
        if(down && !pressed) start=Cursor.Position;
        pressed=down;
        bool now=down && Down(Keys.ControlKey) &&
            (Math.Abs(start.X-Cursor.Position.X)>6 || Math.Abs(start.Y-Cursor.Position.Y)>6);
        if(down) release=DateTime.UtcNow.AddMilliseconds(170);
        if(dragPopup && ((!down && DateTime.UtcNow>release) || Down(Keys.Escape))) Dismiss();
        if(!held && now && !Visible && FromExplorer() && !Down(Keys.Escape))
        {
            ResetChoice("Перетащите файл");
            dragPopup=true;
            ShowWheel();
        }
        held=now;
    }
    void DragPosition(object sender,DragEventArgs e)
    {
        Highlight(PointToClient(new Point(e.X,e.Y)));
        e.Effect=current==null && sources!=null && (e.AllowedEffect&DragDropEffects.Copy)!=0 &&
            e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
    }
    int Sector(int x,int y)
    {
        if(formats.Length==0) return -1;
        double radius=ClientSize.Width/2.0;
        double dx=x-radius,dy=y-radius,distance=Math.Sqrt(dx*dx+dy*dy);
        if(distance<radius*.50 || distance>=radius) return -1;
        double angle=Math.Atan2(dy,dx)+Math.PI/2+Math.PI/formats.Length;
        if(angle<0) angle+=Math.PI*2;
        return (int)(angle*formats.Length/(2*Math.PI))%formats.Length;
    }
    void Highlight(Point point)
    {
        int value=Sector(point.X,point.Y);
        if(value!=highlighted) { highlighted=value; Invalidate(); }
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g=e.Graphics;
        g.Clear(Surface);
        g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        int size=ClientSize.Width,center=size/2;
        bool dark=Surface.GetBrightness()<.5f;
        Color quiet=dark ? Color.FromArgb(188,190,195):Color.FromArgb(91,89,90);
        const TextFormatFlags middle=TextFormatFlags.NoPrefix|TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter;
        if(formats.Length==0)
        {
            TextRenderer.DrawText(g,note,Font,new Rectangle(size/6,size/4,size*2/3,size/2),Ink,middle|TextFormatFlags.WordBreak);
            return;
        }
        float step=360f/formats.Length;
        using(var ordinary=new SolidBrush(dark ? Color.FromArgb(44,47,53):Color.White))
        using(var chosen=new SolidBrush(Accent))
        using(var background=new SolidBrush(Surface))
        using(var bold=new Font(Font,FontStyle.Bold))
        {
            for(int i=0;i<formats.Length;i++)
                g.FillPie(i==highlighted?chosen:ordinary,5,5,size-10,size-10,i*step-90-step/2+.6f,step-1.2f);
            g.FillEllipse(background,size*.25f,size*.25f,size*.50f,size*.50f);
            for(int i=0;i<formats.Length;i++)
            {
                double angle=(i*step-90)*Math.PI/180;
                var point=new Point(center+(int)(Math.Cos(angle)*size*.37),center+(int)(Math.Sin(angle)*size*.37));
                var label=new Rectangle(point.X-size/10,point.Y-size/16,size/5,size/8);
                TextRenderer.DrawText(g,formats[i],Font,label,i==highlighted ? dark?Color.Black:Color.White : Ink,
                    middle|TextFormatFlags.SingleLine);
            }
            int line=Font.Height+7;
            var title=new Rectangle(size*29/100,center-line*3/2,size*42/100,line);
            string file=sources.Length==1?sources[0].File.Name:"Выбрано файлов "+sources.Length;
            TextRenderer.DrawText(g,file,Font,title,quiet,middle|TextFormatFlags.SingleLine|TextFormatFlags.EndEllipsis);
            title.Y+=line;
            string target=highlighted<0?"":" → "+formats[highlighted];
            TextRenderer.DrawText(g,SourceName()+target,bold,title,Ink,middle|TextFormatFlags.SingleLine|TextFormatFlags.NoPadding|TextFormatFlags.EndEllipsis);
            title.Y+=line;
            string action=highlighted<0 ? "Выберите формат" : sources[0].Kind==ContentKind.Pdf ? "Все страницы" :
                sources.Any(item=>item.Format=="XLSX") ? "1-й видимый лист" :
                sources.Any(item=>item.Format=="PPTX") ? "Текст слайдов" :
                formats[highlighted]=="XLSX" ? "Ячейки как текст" :
                formats[highlighted]=="CSV" ? "Через запятую" :
                formats[highlighted]=="TSV" ? "Табуляция" :
                sources[0].Kind==ContentKind.Video && ConvertSource.AudioTarget(formats[highlighted]) ? "Извлечь звук" :
                sources[0].Kind==ContentKind.Video && formats[highlighted]=="GIF" ? "Без звука" :
                sources[0].Kind==ContentKind.Document ? "Только текст" : "Преобразовать";
            TextRenderer.DrawText(g,action,Font,title,quiet,middle|TextFormatFlags.SingleLine|TextFormatFlags.NoPadding|TextFormatFlags.EndEllipsis);
        }
    }

    bool Confirm(bool retry,bool repair=false)
    {
        using(var dialog=new Consent(retry,repair)) return dialog.ShowDialog()==DialogResult.OK;
    }
    Task Run(ConvertSource[] files,string target,bool install)
    {
        var done=new TaskCompletionSource<bool>();
        worker=new System.Threading.Thread(delegate()
        {
            try
            {
                current.Run(files,target,install);
                done.SetResult(true);
            }
            catch(Exception ex) { done.SetException(ex); }
        }) { IsBackground=true };
        worker.SetApartmentState(System.Threading.ApartmentState.STA);
        worker.Start();
        return done.Task;
    }
    async void Choose(int value)
    {
        if(current!=null || value<0 || value>=formats.Length) return;
        string target=formats[value];
        var files=sources;
        Dismiss();
        current=new Conversion(Root);
        try
        {
            Conversion.Preflight(files,target);
            bool present=current.Installed;
            bool required=files.Any(item=>item.NeedsCodec(target));
            bool repair=present && (required || files[0].Kind==ContentKind.Video) &&
                !await Task.Run(current.CheckInstallation);
            bool install=repair || (!present && required);
            if(stopping || (install && !Confirm(false,repair))) return;
            activity=new Activity(current.Cancel);
            current.Progress=message=>{
                if(!stopping && IsHandleCreated)
                    BeginInvoke((Action)delegate { if(activity!=null && !activity.IsDisposed) activity.Status.Text=message; });
            };
            using(var delay=new Timer{Interval=400})
            {
                delay.Tick+=delegate { delay.Stop(); activity.Display(); };
                delay.Start();
                try { await Run(files,target,install); }
                catch(NativeCodecException)
                {
                    if(current.Installed || files[0].Kind!=ContentKind.Video || stopping) throw;
                    delay.Stop();
                    activity.Hide();
                    if(!Confirm(true)) return;
                    activity.Display();
                    await Run(files,target,true);
                }
                finally { delay.Stop(); }
            }
            activity.Hide();
            if(!stopping)
            {
                if(receipt!=null) receipt.Close();
                receipt=new Receipt(files[0].Kind==ContentKind.Pdf ?
                    "Страницы сохранены в папках рядом с документами." :
                    "Копии .orbit."+target.ToLowerInvariant()+" сохранены рядом с оригиналами.");
                receipt.Show();
            }
        }
        catch(OperationCanceledException) { /* User stopped the current operation. */ }
        catch(Exception ex) { if(!stopping) Warn(ex.GetBaseException().Message); }
        finally
        {
            if(activity!=null) activity.Dispose();
            activity=null;
            worker=null;
            current.Dispose();
            current=null;
        }
    }
}
