using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

// A frameless, owner-drawn surface. Image coordinates and UI dimensions are independent.
internal sealed class ShotEditor : Form
{
    readonly ShotDocument doc;
    readonly Color surface, ink, muted, accent, panel, well, edge;
    readonly Color[] palette = { Color.FromArgb(229,68,24), Color.FromArgb(245,190,43),
        Color.FromArgb(32,166,109), Color.FromArgb(41,117,232), Color.White, Color.FromArgb(29,30,34) };
    readonly string[] labels = { "Стрелка", "Номер", "Выделить", "Обрезать", "Блюр", "Текст", "Кисть", "Рамка", "Лупа" };
    readonly string[] help = { "Протяните от начала стрелки к цели", "Щёлкните для следующего номера",
        "Обведите нужный фрагмент", "Протяните рамку нового кадра", "Выделите область для размытия",
        "Щёлкните и введите надпись", "Рисуйте левой кнопкой мыши",
        "Обведите фрагмент прямоугольником", "Протяните рамку лупы" };
    readonly Dictionary<int, Rectangle> buttons = new Dictionary<int, Rectangle>();
    const int UndoId=10, RedoId=11, CopyId=12, SaveId=13, CloseId=14, FitId=15, ColorId=20, ThinId=30, ThickId=31;
    const int FolderId=32, FillId=33, ShapeId=34, PowerId=35, AutoId=36, ZoomId=40, HandleId=64;
    const int LeftGrip=1, RightGrip=2, TopGrip=4, BottomGrip=8;
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h,int id, ref int value,int length);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
    Instrument selected;
    int grip, lensPower=2;
    Rectangle extension;
    bool mirror, roundLens=true, zoomMenu;
    readonly Action<IWin32Window> selectFolder;
    readonly Func<Bitmap,bool,Task> deliver;
    readonly Action<string> warning;
    bool submitting;
    Rectangle zoomBounds;
    string notice;
    readonly Timer noticeTime=new Timer { Interval=3200 };
    int colorIndex, weight=4, hover=-1;
    float scale=1, zoom; // 0 = fit to editor, otherwise absolute scale.
    Point pan, panStart, anchor;
    bool panning, moving;
    Point moveOffset;
    Mark pending;
    TextBox input;
    Point textAnchor;
    int selectionAnchor=-1;
    Rectangle stage, picture;
    internal Bitmap Result { get; private set; }
    internal bool SaveFile { get; private set; }

    internal ShotEditor(Bitmap image, Rectangle bounds, bool dark, Action<IWin32Window> folderPicker=null,
        Func<Bitmap,bool,Task> output=null,Action<string> showError=null)
    {
        doc = new ShotDocument(image);
        selectFolder=folderPicker;
        deliver=output;
        warning=showError;
        noticeTime.Tick+=delegate { notice=null; noticeTime.Stop(); Invalidate(); };
        surface=dark ? Color.FromArgb(27,29,33) : Color.FromArgb(233,230,226);
        ink=dark ? Color.WhiteSmoke : Color.FromArgb(38,37,40);
        muted=dark ? Color.FromArgb(187,188,194) : Color.FromArgb(98,95,96);
        accent=dark ? Color.FromArgb(255,114,72) : Color.FromArgb(199,55,14);
        panel=dark ? Color.FromArgb(42,44,49) : Color.FromArgb(249,247,244);
        well=dark ? Color.FromArgb(18,19,22) : Color.FromArgb(216,212,208);
        edge=dark ? Color.FromArgb(58,61,66) : Color.FromArgb(197,192,187);
        BackColor=surface;
        Text="sTools · Редактор снимка";
        FormBorderStyle=FormBorderStyle.None;
        StartPosition=FormStartPosition.Manual;
        AutoScaleMode=AutoScaleMode.None;
        DoubleBuffered=true;
        KeyPreview=true;
        Bounds=bounds;
        MinimumSize=Size.Empty;
        Shown+=delegate {
            Bounds=bounds;
            int round=2, mode=dark ? 1:0;
            if (Environment.OSVersion.Platform!=PlatformID.Win32NT ||
                DwmSetWindowAttribute(Handle,33,ref round,4)!=0)
            {
                using (var shape=Round(ClientRectangle,16)) Region=new Region(shape);
            }
            if (Environment.OSVersion.Platform==PlatformID.Win32NT) DwmSetWindowAttribute(Handle,20,ref mode,4);
            Activate();
        };
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed) { doc.Dispose(); noticeTime.Dispose(); }
        base.Dispose(disposing);
    }
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if(submitting && e.CloseReason==CloseReason.UserClosing) e.Cancel=true;
        base.OnFormClosing(e);
    }
    int D(float v) { return (int)Math.Round(v*scale); }
    Rectangle Rect(int x,int y,int w,int h) { return new Rectangle(D(x),D(y),D(w),D(h)); }
    void LayoutImage()
    {
        var v=doc.View;
        float fit=zoom>0 ? zoom : Math.Min(1f,Math.Min((float)(stage.Width-D(34))/v.Width,(float)(stage.Height-D(34))/v.Height));
        int w=Math.Max(1,(int)Math.Round(v.Width*fit));
        int h=Math.Max(1,(int)Math.Round(v.Height*fit));
        // Leave the expansion handles reachable when panning a magnified view.
        int limitX=Math.Max(0,(w-stage.Width+2*D(16)+1)/2);
        int limitY=Math.Max(0,(h-stage.Height+2*D(16)+1)/2);
        pan.X=Math.Max(-limitX,Math.Min(limitX,pan.X));
        pan.Y=Math.Max(-limitY,Math.Min(limitY,pan.Y));
        picture=new Rectangle(stage.Left+(stage.Width-w)/2+pan.X,stage.Top+(stage.Height-h)/2+pan.Y,w,h);
    }
    void Fit()
    {
        zoom=0; zoomMenu=false; pan=Point.Empty; LayoutImage(); Invalidate();
    }
    void ChangeZoom(float value,Point center)
    {
        Point focus=ToImage(center);
        zoom=Math.Max(.25f,Math.Min(12f,value));
        zoomMenu=false;
        LayoutImage();
        pan.X+=center.X-picture.X-(int)((double)(focus.X-doc.View.X)*picture.Width/doc.View.Width);
        pan.Y+=center.Y-picture.Y-(int)((double)(focus.Y-doc.View.Y)*picture.Height/doc.View.Height);
        LayoutImage();
        Invalidate();
    }
    void Flash(string value)
    {
        notice=value;
        noticeTime.Stop();
        noticeTime.Start();
        Invalidate();
    }
    Point ToImage(Point p)
    {
        var v=doc.View;
        return new Point(v.X + (int)Math.Round((double)v.Width * Math.Max(0,Math.Min(picture.Width,p.X-picture.X))/picture.Width),
                         v.Y + (int)Math.Round((double)v.Height * Math.Max(0,Math.Min(picture.Height,p.Y-picture.Y))/picture.Height));
    }
    static GraphicsPath Round(Rectangle r, int radius)
    {
        int d=Math.Max(1,Math.Min(Math.Min(r.Width,r.Height),radius*2));
        var path=new GraphicsPath();
        path.AddArc(r.X,r.Y,d,d,180,90); path.AddArc(r.Right-d,r.Y,d,d,270,90);
        path.AddArc(r.Right-d,r.Bottom-d,d,d,0,90); path.AddArc(r.X,r.Bottom-d,d,d,90,90);
        path.CloseFigure(); return path;
    }
    void Pill(Graphics g,Rectangle r,Color c,int radius)
    {
        using (var shape=Round(r,D(radius)))
        using (var brush=new SolidBrush(c)) g.FillPath(brush,shape);
    }
    void Label(Graphics g,string s,Rectangle r,Color c,int size,bool bold=false,bool center=true)
    {
        using (var f=new Font("Segoe UI",Math.Max(8,D(size)),bold?FontStyle.Bold:FontStyle.Regular,GraphicsUnit.Pixel))
        using (var brush=new SolidBrush(c))
        using (var fmt=new StringFormat { Alignment=center?StringAlignment.Center:StringAlignment.Near,
            LineAlignment=StringAlignment.Center, Trimming=StringTrimming.EllipsisCharacter,
            FormatFlags=StringFormatFlags.NoWrap })
            g.DrawString(s,f,brush,r,fmt);
    }
    void Command(Graphics g,int id,Rectangle r,string name,bool active=true,bool primary=false)
    {
        if (active) buttons[id]=r;
        Pill(g,r, primary ? (hover==id ? Color.FromArgb(176,45,11): Color.FromArgb(204,56,14)) :
             hover==id && active ? edge : panel,16);
        Label(g,name,r,primary?Color.White:active?ink:muted,13,true);
    }
    void Glyph(Graphics g, int id, int x, int y, Color color)
    {
        var state=g.Save();
        g.TranslateTransform(x,y); g.ScaleTransform(scale,scale);
        using (var p=new Pen(color,1.8f) { StartCap=LineCap.Round, EndCap=LineCap.Round, LineJoin=LineJoin.Round })
        using (var b=new SolidBrush(color))
        {
            switch ((Instrument)id)
            {
                case Instrument.Arrow:
                    g.DrawLine(p,2,16,16,2); g.DrawLines(p,new[] {new Point(6,2),new Point(16,2),new Point(16,12)}); break;
                case Instrument.Number:
                    g.DrawEllipse(p,1,1,16,16); g.DrawLine(p,7,8,9,6); g.DrawLine(p,9,6,9,12); break;
                case Instrument.Highlight:
                    g.DrawRectangle(p,1,3,16,12); g.DrawLine(p,5,9,13,9); break;
                case Instrument.Rectangle:
                    g.DrawRectangle(p,1,3,16,12); break;
                case Instrument.Lens:
                    g.DrawEllipse(p,1,1,12,12);
                    g.DrawLine(p,11,11,17,17);
                    g.DrawLine(p,4,7,10,7); g.DrawLine(p,7,4,7,10); break;
                case Instrument.Crop:
                    g.DrawLines(p,new[] {new Point(4,0),new Point(4,14),new Point(18,14)});
                    g.DrawLines(p,new[] {new Point(0,4),new Point(14,4),new Point(14,18)}); break;
                case Instrument.Blur:
                    for(int i=0;i<3;i++) for(int j=0;j<3;j++)
                    { int r=1+(i+j)%2; g.FillEllipse(b,3+6*i-r,3+6*j-r,r*2,r*2); }
                    break;
                case Instrument.Brush:
                    g.DrawLine(p,6,12,16,2); g.FillEllipse(b,1,11,6,6); break;
                case Instrument.Text:
                    g.DrawLine(p,2,3,16,3); g.DrawLine(p,9,3,9,16); g.DrawLine(p,6,16,12,16); break;
            }
        }
        g.Restore(state);
    }
    void DrawZoomMenu(Graphics g,int h)
    {
        const int rows=4;
        int x=12, y=h-51-rows*38-50;
        zoomBounds=Rect(x,y,286,rows*38+50);
        Pill(g,Rectangle.Inflate(zoomBounds,D(2),D(2)),edge,16);
        Pill(g,zoomBounds,panel,16);
        Command(g,AutoId,Rect(x+8,y+7,270,33),"По размеру окна",true,zoom==0);
        for(int i=0;i<rows*4;i++)
        {
            int pct=(i+1)*25;
            var cell=Rect(x+8+(i%4)*68,y+44+(i/4)*38,64,32);
            buttons[ZoomId+i]=cell;
            bool active=Math.Abs(zoom*100-pct)<.01f;
            if (active || hover==ZoomId+i) Pill(g,cell,active ? surface : well,12);
            Label(g,pct+"%",cell,active?accent:ink,13,true);
        }
    }
    string Hint()
    {
        if (hover>=0 && hover<labels.Length) return labels[hover]+"   ·   "+(hover+1);
        if (hover>=HandleId) return "Потяните наружу, чтобы расширить холст";
        if (hover==FolderId) return "Изменить папку сохранения снимков";
        if (hover==FillId) return "Новые поля при растягивании холста";
        if (hover==FitId || zoomMenu) return "Масштаб просмотра    0 — вписать в окно";
        if (hover==ThickId || hover==ThinId) return selected==Instrument.Text?"Размер текста":"Толщина линии";
        if (hover==SaveId) return "Сохранить PNG   ·   Ctrl + S";
        if (hover==CopyId) return "Скопировать без сохранения   ·   Ctrl + C";
        if (hover==UndoId) return "Отменить   ·   Ctrl + Z";
        if (hover==RedoId) return "Повторить   ·   Ctrl + Y";
        if (input!=null) return "Enter — готово    Shift + Enter — перенос";
        return labels[(int)selected]+"    "+help[(int)selected];
    }
    void Toolbar(Graphics g)
    {
        int w=(int)(ClientSize.Width/scale), h=(int)(ClientSize.Height/scale);
        using (var dot=new SolidBrush(accent)) g.FillEllipse(dot,Rect(20,25,9,9));
        Label(g,"Снимок",Rect(39,0,124,58),ink,18,true,false);
        Command(g,UndoId,Rect(w-567,12,90,34),"Отменить",doc.CanUndo || input!=null);
        Command(g,RedoId,Rect(w-470,12,96,34),"Повторить",doc.CanRedo && input==null);
        Command(g,CopyId,Rect(w-360,12,112,34),"Копировать");
        Command(g,SaveId,Rect(w-240,12,135,34),"Сохранить PNG",true,true);
        if (selectFolder!=null)
        {
            Command(g,FolderId,Rect(w-99,12,36,34),"");
            var state=g.Save();
            g.TranslateTransform(D(w-91),D(21));
            g.ScaleTransform(scale,scale);
            using (var pen=new Pen(ink,1.6f) { LineJoin=LineJoin.Round })
                g.DrawPolygon(pen,new[]{new Point(1,2),new Point(7,2),new Point(10,5),new Point(18,5),new Point(18,15),new Point(1,15)});
            g.Restore(state);
        }
        Command(g,CloseId,Rect(w-53,12,34,34),"×");
        int[] widths={98,86,114,106,82,80,80,84,77};
        int strip=213;
        foreach(int width in widths) strip+=width;
        bool compact=w<strip+20;
        if(compact)
        {
            int width=Math.Min(68,(w-240)/labels.Length);
            for(int i=0;i<labels.Length;i++) widths[i]=width;
            strip=width*labels.Length+213;
        }
        int x=(w-strip)/2,y=h-107;
        Pill(g,Rect(x,y,strip,55),panel,23);
        x+=8;
        for(int i=0;i<labels.Length;i++)
        {
            var r=Rect(x,y+7,widths[i]-3,41);
            buttons[i]=r;
            bool on=(int)selected==i;
            if (on || hover==i) Pill(g,r,on ? surface:well,17);
            Glyph(g,i,D(x+(compact?(widths[i]-21)/2:9)),D(y+18),on ? accent:ink);
            if(!compact) Label(g,labels[i],Rect(x+29,y+7,widths[i]-29,41),on?accent:ink,12,true,false);
            x+=widths[i];
        }
        x+=7;
        for (int i=0;i<palette.Length;i++)
        {
            int left=x+i%3*21,top=y+7+i/3*21;
            buttons[ColorId+i]=Rect(left,top,21,21);
            using (var b=new SolidBrush(palette[i]))
            using (var p=new Pen(i==colorIndex?ink:edge, i==colorIndex?2:1))
            {
                g.FillEllipse(b,Rect(left+4,top+4,13,13));
                g.DrawEllipse(p,Rect(left+2,top+2,17,17));
            }
        }
        x+=74;
        Command(g,ThinId,Rect(x,y+12,30,31),"−",weight>1);
        int pixels=selected==Instrument.Text?Mark.LabelPixels(weight):weight;
        Label(g,pixels+" px",Rect(x+30,y+12,52,31),ink,13,true);
        Command(g,ThickId,Rect(x+82,y+12,30,31),"+",weight<12);
        var v=doc.View;
        Command(g,FitId,Rect(15,h-41,90,30),Math.Round(100.0*picture.Width/v.Width)+" %  ▾");
        Label(g,v.Width+" × "+v.Height,Rect(114,h-47,120,40),muted,13,false,false);
        if (selected==Instrument.Lens && notice==null)
        {
            int left=(w-197)/2;
            Command(g,ShapeId,Rect(left,h-41,128,30),roundLens ? "Круглая" : "Квадратная");
            Command(g,PowerId,Rect(left+137,h-41,60,30),"× "+lensPower);
        }
        else Label(g,notice ?? Hint(),Rect(220,h-47,w-420,40),notice==null?muted:accent,13);
        Command(g,FillId,Rect(w-198,h-41,182,30),mirror ? "Края  ·  Отражение" : "Края  ·  Белые");
        if(zoomMenu) DrawZoomMenu(g,h);
    }
    void Grips(Graphics g)
    {
        var clip=g.Save();
        g.SetClip(stage);
        for(int y=0;y<3;y++) for(int x=0;x<3;x++)
        {
            int mask=(x==0?LeftGrip:x==2?RightGrip:0)|(y==0?TopGrip:y==2?BottomGrip:0);
            if (mask==0) continue;
            int px=picture.X + (x==0 ? -D(7):x==1 ? picture.Width/2:picture.Width+D(7));
            int py=picture.Y + (y==0 ? -D(7):y==1 ? picture.Height/2:picture.Height+D(7));
            if(!stage.Contains(px,py)) continue;
            int size=D(13);
            buttons[HandleId+mask]=new Rectangle(px-size/2,py-size/2,size,size);
            int w=D(x==1?18:7),h=D(y==1?18:7);
            Pill(g,new Rectangle(px-w/2,py-h/2,w,h),
                grip==mask || hover==mask+HandleId ? accent:muted,3);
        }
        if(grip!=0)
        {
            var view=doc.View;
            double sx=(double)picture.Width/view.Width,sy=(double)picture.Height/view.Height;
            var ghost=new Rectangle(picture.X+(int)Math.Round((extension.X-view.X)*sx),
                picture.Y+(int)Math.Round((extension.Y-view.Y)*sy),
                (int)Math.Round(extension.Width*sx),(int)Math.Round(extension.Height*sy));
            bool valid=ShotDocument.Fits(extension);
            using (var fill=new SolidBrush(Color.FromArgb(68,valid?Color.White:Color.Red)))
            using (var pen=new Pen(accent,2) { DashStyle=DashStyle.Dash })
            {
                var old=g.Save();
                g.ExcludeClip(picture);
                g.FillRectangle(fill,ghost);
                g.Restore(old);
                g.DrawRectangle(pen,ghost);
                var badge=new Rectangle(stage.Left+D(10),stage.Top+D(10),D(200),D(32));
                Pill(g,badge,panel,13);
                Label(g,valid?extension.Width+" × "+extension.Height+" px":"Больше 64 Мп",badge,valid?ink:accent,14,true);
            }
        }
        g.Restore(clip);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g=e.Graphics;
        float dpi=Environment.OSVersion.Platform==PlatformID.Win32NT? GetDpiForWindow(Handle):g.DpiX;
        scale=Math.Max(.4f,Math.Min(Math.Max(1,dpi/96f),Math.Min(ClientSize.Width/780f,ClientSize.Height/470f)));
        buttons.Clear();
        stage=new Rectangle(D(18),D(60),ClientSize.Width-D(36),ClientSize.Height-D(182));
        LayoutImage();
        g.SmoothingMode=SmoothingMode.AntiAlias;
        Pill(g,Rectangle.Inflate(stage,D(5),D(5)),well,14);
        var state=g.Save();
        g.SetClip(Rectangle.Intersect(stage,picture));
        g.InterpolationMode=picture.Width>doc.View.Width ? InterpolationMode.NearestNeighbor:InterpolationMode.Bilinear;
        g.PixelOffsetMode=PixelOffsetMode.Half;
        g.DrawImage(doc.Canvas,picture,doc.View,GraphicsUnit.Pixel);
        if (pending!=null)
        {
            var v=doc.View;
            float sx=(float)picture.Width/v.Width, sy=(float)picture.Height/v.Height;
            g.TranslateTransform(picture.X-sx*v.X,picture.Y-sy*v.Y); g.ScaleTransform(sx,sy);
            if(input!=null) DrawTyping(g,sx);
            else if (selected==Instrument.Crop || selected==Instrument.Blur)
            {
                using (var fill=new SolidBrush(Color.FromArgb(110,24,24,28)))
                using (var p=new Pen(Color.White,2/sx) { DashStyle=DashStyle.Dash })
                {
                    if (selected==Instrument.Crop)
                    {
                        var clip=g.Save();
                        g.ExcludeClip(pending.Box);
                        g.FillRectangle(fill,v);
                        g.Restore(clip);
                    }
                    else g.FillRectangle(fill,pending.Box);
                    g.DrawRectangle(p,pending.Box);
                }
            }
            else if (pending.Kind==Instrument.Lens) pending.DrawLens(g,doc.Canvas,v);
            else pending.Draw(g);
        }
        g.Restore(state);
        Grips(g);
        Toolbar(g);
    }
    int Hit(Point pt)
    {
        foreach (var b in buttons)
        {
            if (zoomMenu && b.Key!=FitId && (b.Key<AutoId || b.Key>=HandleId)) continue;
            if (b.Value.Contains(pt)) return b.Key;
        }
        return -1;
    }
    void FinishText(bool keep)
    {
        if (input==null) return;
        pending.Caption=input.Text;
        var old=input;
        input=null;selectionAnchor=-1;
        old.Dispose();
        if (keep) doc.Commit(pending);
        pending=null;
        Focus(); Invalidate();
    }
    void EnterText(Point location)
    {
        // Keep native keyboard, clipboard, accessibility and IME behavior.
        // Paint the characters on the image with the very same Mark as export.
        textAnchor=pending.A;
        pending.Caption="";
        input=new TextBox { Multiline=true, WordWrap=false, AcceptsReturn=true,
            MaxLength=1024, BorderStyle=BorderStyle.None,AccessibleName="Текст на снимке",
            Bounds=new Rectangle(location,new Size(100,50)),Region=new Region(Rectangle.Empty) };
        input.TextChanged+=delegate{UpdateText();};
        input.KeyUp+=delegate{Invalidate(stage);};
        Controls.Add(input); input.Focus();
        UpdateText();
    }
    static StringFormat TextStyle()
    {
        var style=new StringFormat(StringFormat.GenericTypographic);
        style.FormatFlags|=StringFormatFlags.MeasureTrailingSpaces|StringFormatFlags.NoWrap;
        return style;
    }
    void UpdateText()
    {
        if(input==null)return;
        pending.Caption=input.Text;
        pending.Weight=weight;
        pending.Color=palette[colorIndex];
        using(var g=Graphics.FromImage(doc.Canvas))
        using(var f=pending.LabelFont())
        using(var style=TextStyle())
        {
            var size=g.MeasureString(input.Text+" ",f,PointF.Empty,style);
            var view=doc.View;
            pending.A=new Point(
                Math.Max(view.Left,Math.Min(textAnchor.X,view.Right-(int)Math.Ceiling(size.Width))),
                Math.Max(view.Top,Math.Min(textAnchor.Y,view.Bottom-(int)Math.Ceiling(size.Height))));
        }
        input.Focus();
        Invalidate();
    }
    static float Prefix(Graphics g,Font f,StringFormat style,string value,int start,int count)
    {
        if(count<=0)return 0;
        return g.MeasureString(value.Substring(start,count),f,PointF.Empty,style).Width;
    }
    void DrawTyping(Graphics g,float sx)
    {
        string value=pending.Caption;
        int first=input.SelectionStart,last=first+input.SelectionLength;
        using(var f=pending.LabelFont())
        using(var style=TextStyle())
        using(var selection=new SolidBrush(Color.FromArgb(110,52,136,250)))
        {
            float y=pending.A.Y,h=f.GetHeight(g);
            for(int start=0;start<=value.Length;)
            {
                int next=value.IndexOf('\n',start);
                int end=next<0?value.Length:next;
                if(end>start && value[end-1]=='\r')end--;
                if(last>=start && first<=end)
                {
                    float x=pending.A.X+Prefix(g,f,style,value,start,Math.Max(0,first-start));
                    if(first==last)
                    {
                        float line=Math.Max(.5f,1.3f/sx);
                        g.FillRectangle(Brushes.White,x-line,y,line*3,h);
                        g.FillRectangle(Brushes.Black,x,y,line,h);
                    }
                    else
                    {
                        float right=pending.A.X+Prefix(g,f,style,value,start,Math.Min(last,end)-start);
                        g.FillRectangle(selection,x,y,Math.Max(1,right-x),h);
                    }
                }
                if(next<0 || next>=last)break;
                start=next+1;y+=h;
            }
        }
        pending.Draw(g);
    }
    int TextPosition(Point location,bool dragging)
    {
        var pt=ToImage(location);
        string value=input.Text;
        using(var g=Graphics.FromImage(doc.Canvas))
        using(var f=pending.LabelFont())
        using(var style=TextStyle())
        {
            int row=(int)Math.Floor((pt.Y-pending.A.Y)/f.GetHeight(g));
            if(row<0)return dragging?0:-1;
            int start=0;
            for(int i=0;i<row;i++)
            {
                int line=value.IndexOf('\n',start);
                if(line<0)return dragging?value.Length:-1;
                start=line+1;
            }
            int end=value.IndexOf('\n',start);
            if(end<0)end=value.Length;
            if(end>start && value[end-1]=='\r')end--;
            int x=pt.X-pending.A.X;
            if(!dragging && (x<0 || x>Prefix(g,f,style,value,start,end-start)+3))return -1;
            // Work in grapheme boundaries so dragging cannot split a surrogate
            // pair or detach a combining mark. Binary search bounds GDI work.
            var positions=System.Globalization.StringInfo.ParseCombiningCharacters(value.Substring(start,end-start));
            int low=0,high=positions.Length;
            while(low<high)
            {
                int mid=(low+high)/2;
                float left=Prefix(g,f,style,value,start,positions[mid]);
                float right=Prefix(g,f,style,value,start,mid+1<positions.Length?positions[mid+1]:end-start);
                if(x<(left+right)/2)high=mid;
                else low=mid+1;
            }
            return low==positions.Length?end:start+positions[low];
        }
    }
    async void Submit(bool save)
    {
        if (submitting) return;
        submitting=true;
        try
        {
            if(deliver==null)
            {
                Result=doc.Export();
                SaveFile=save;
            }
            else
            {
                notice=save ? "Сохранение PNG…" : "Копирование…";
                noticeTime.Stop();
                Cursor=Cursors.WaitCursor;
                Invalidate();
                using (var result=doc.Export()) await deliver(result,save);
            }
            submitting=false;
            if (!IsDisposed) DialogResult=DialogResult.OK;
        }
        catch(Exception ex)
        {
            if(!IsDisposed)
            {
                Cursor=Cursors.Default;
                Flash(save ? "Не сохранено. Проверьте папку." : "Не удалось скопировать.");
                if (!Disposing && warning!=null) warning(ex.Message);
                else Console.Error.WriteLine(ex.Message);
            }
        }
        finally { submitting=false; }
    }
    void ActionFor(int id)
    {
        if (id==CloseId) { Close(); return; }
        bool style=input!=null && ((id>=ColorId && id<ColorId+palette.Length) || id==ThinId || id==ThickId);
        if (input!=null && !style)
        {
            FinishText(id!=UndoId);
            if (id==UndoId) return;
        }
        if (id>=0 && id<labels.Length) selected=(Instrument)id;
        else if (id>=ColorId && id<ColorId+palette.Length) colorIndex=id-ColorId;
        else if (id==ThickId) weight=Math.Min(12,weight+1);
        else if (id==ThinId) weight=Math.Max(1,weight-1);
        else if (id==FitId) zoomMenu=!zoomMenu;
        else if (id==AutoId) Fit();
        else if (id>=ZoomId && id<ZoomId+16)
            ChangeZoom((id-ZoomId+1)*.25f,new Point(stage.X+stage.Width/2,stage.Y+stage.Height/2));
        else if (id==FolderId) { selectFolder(this); }
        else if (id==FillId) mirror=!mirror;
        else if (id==ShapeId) roundLens=!roundLens;
        else if (id==PowerId) lensPower=lensPower==6?2:lensPower+1;
        else if (id==UndoId || id==RedoId)
        {
            var old=doc.View;
            if (id==UndoId) doc.Undo(); else doc.Redo();
            if (doc.View!=old) Fit();
        }
        else if (id==SaveId || id==CopyId) Submit(id==SaveId);
        if(style)UpdateText();
        Invalidate();
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (submitting) return;
        if (e.Button==MouseButtons.Right) { CancelEdit(); return; }
        if (e.Button==MouseButtons.Middle && stage.Contains(e.Location) && pending==null)
        {
            anchor=e.Location; panStart=pan; panning=true; Capture=true; return;
        }
        if (e.Button!=MouseButtons.Left || panning) return;
        int id=Hit(e.Location);
        if (zoomMenu && id<0) { zoomMenu=false; Invalidate(); return; }
        if (id>=HandleId)
        {
            if(input!=null) FinishText(true);
            grip=id-HandleId;
            extension=doc.View;
            anchor=e.Location;
            Capture=true;
            return;
        }
        if (id>=0) { ActionFor(id); return; }
        if (e.Y < D(55)) { moving=true; moveOffset=e.Location; Capture=true; return; }
        if (input!=null)
        {
            int pos=TextPosition(e.Location,false);
            if(pos<0){FinishText(true);return;}
            selectionAnchor=pos;
            input.Select(pos,0);input.Focus();Capture=true;
            Invalidate(stage);return;
        }
        if (!picture.Contains(e.Location) || !stage.Contains(e.Location)) return;
        var pt=ToImage(e.Location);
        pt.X=Math.Min(doc.View.Right-1,pt.X); pt.Y=Math.Min(doc.View.Bottom-1,pt.Y);
        pending=new Mark { Kind=selected,A=pt,B=pt,Weight=weight,Color=palette[colorIndex],Number=doc.NextNumber,RoundLens=roundLens,Power=lensPower };
        if (selected==Instrument.Text) EnterText(e.Location);
        else Capture=true;
        Invalidate();
    }
    void UpdateExtent(Point point)
    {
        var area=doc.View;
        int dx=(int)Math.Round((point.X-anchor.X)*(double)area.Width/picture.Width);
        int dy=(int)Math.Round((point.Y-anchor.Y)*(double)area.Height/picture.Height);
        extension=Rectangle.FromLTRB(area.Left+((grip&LeftGrip)!=0?Math.Min(0,dx):0),
            area.Top+((grip&TopGrip)!=0?Math.Min(0,dy):0),
            area.Right+((grip&RightGrip)!=0?Math.Max(0,dx):0),
            area.Bottom+((grip&BottomGrip)!=0?Math.Max(0,dy):0));
    }
    Point Tip(Point cursor)
    {
        Point target=ToImage(cursor);
        if (pending.Kind!=Instrument.Lens) return target;
        var a=pending.A;
        int dx=target.X-a.X,dy=target.Y-a.Y;
        var view=doc.View;
        int side=Math.Min(Math.Max(Math.Abs(dx),Math.Abs(dy)),
            Math.Min(dx<0?a.X-view.Left:view.Right-a.X,dy<0?a.Y-view.Top:view.Bottom-a.Y));
        return new Point(a.X+(dx<0?-side:side),a.Y+(dy<0?-side:side));
    }
    static Cursor ResizeCursor(int mask)
    {
        if(mask==LeftGrip || mask==RightGrip) return Cursors.SizeWE;
        if(mask==TopGrip || mask==BottomGrip) return Cursors.SizeNS;
        return mask==(LeftGrip|TopGrip) || mask==(RightGrip|BottomGrip) ? Cursors.SizeNWSE:Cursors.SizeNESW;
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (submitting) return;
        if(input!=null && selectionAnchor>=0)
        {
            int pos=TextPosition(e.Location,true);
            input.Select(Math.Min(pos,selectionAnchor),Math.Abs(pos-selectionAnchor));
            Invalidate(stage);return;
        }
        if (grip!=0) { UpdateExtent(e.Location); Invalidate(stage); return; }
        if (moving) { Location=Point.Subtract(Cursor.Position, new Size(moveOffset)); return; }
        if (panning)
        {
            pan=new Point(panStart.X+e.X-anchor.X,panStart.Y+e.Y-anchor.Y);
            LayoutImage(); Invalidate(stage); return;
        }
        if (pending!=null && input==null)
        {
            pending.MoveTo(Tip(e.Location)); Invalidate(stage); return;
        }
        int next=Hit(e.Location);
        if (next!=hover) { hover=next; Invalidate(); }
        Cursor=next>=HandleId?ResizeCursor(next-HandleId):next>=0?Cursors.Hand:picture.Contains(e.Location)&&stage.Contains(e.Location)?
            selected==Instrument.Text?Cursors.IBeam:Cursors.Cross:Cursors.Default;
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        if(selectionAnchor>=0 && e.Button==MouseButtons.Left){selectionAnchor=-1;Capture=false;return;}
        if (grip!=0 && e.Button==MouseButtons.Left)
        {
            UpdateExtent(e.Location);
            grip=0; Capture=false;
            if (!ShotDocument.Fits(extension)) { Flash("Холст больше 64 Мп или 32 767 px"); return; }
            if(extension!=doc.View)
            {
                doc.Commit(new Mark { Kind=Instrument.Extend, A=extension.Location,
                    B=new Point(extension.Right,extension.Bottom),Mirror=mirror });
                Fit();
            }
            Invalidate();
            return;
        }
        if (moving) { moving=false; Capture=false; return; }
        if (panning && e.Button==MouseButtons.Middle) { panning=false; Capture=false; return; }
        if (pending==null || input!=null || e.Button!=MouseButtons.Left) return;
        pending.MoveTo(Tip(e.Location));
        Mark mark=pending; pending=null; Capture=false;
        if (mark.Kind==Instrument.Number && !doc.View.Contains(mark.B)) { Invalidate(); return; }
        if (mark.Kind==Instrument.Number) mark.A=mark.B;
        doc.Commit(mark);
        if (mark.Kind==Instrument.Crop) Fit();
        Invalidate();
    }
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if (!Capture) { moving=false; grip=0; selectionAnchor=-1; }
        if (!Capture && input==null) { panning=false; pending=null; Invalidate(); }
        base.OnMouseCaptureChanged(e);
    }
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (submitting || pending!=null || grip!=0 || panning || zoomMenu || !stage.Contains(e.Location) || e.Delta==0) return;
        float actual=(float)picture.Width/doc.View.Width;
        // A wide desktop can fit at less than 25%. A wheel-down event must
        // never enlarge it just because the first menu preset is 25%.
        if(e.Delta<0 && actual<=.2501f)
        {
            if(zoom>0 && (stage.Width-D(34)<doc.View.Width*.25f || stage.Height-D(34)<doc.View.Height*.25f))Fit();
            return;
        }
        float next=e.Delta>0 ? (float)Math.Floor(actual*4+.01f)+1 : (float)Math.Ceiling(actual*4-.01f)-1;
        ChangeZoom(next/4,e.Location);
    }
    void CancelEdit()
    {
        zoomMenu=false; grip=0;
        if (input!=null) FinishText(false);
        else { pending=null; panning=false; Capture=false; Invalidate(); }
    }
    protected override bool ProcessCmdKey(ref Message msg, Keys key)
    {
        if(submitting) return true;
        if (key==Keys.Escape)
        {
            if (pending!=null || panning || grip!=0 || zoomMenu) CancelEdit(); else Close();
            return true;
        }
        if (input!=null)
        {
            if (key==Keys.Enter) { FinishText(true); return true; }
            if (key==(Keys.Shift|Keys.Enter)) { input.SelectedText=Environment.NewLine; return true; }
            if (key!=(Keys.Control|Keys.S) && !(key==(Keys.Control|Keys.C) && input.SelectionLength==0))
                return base.ProcessCmdKey(ref msg,key);
        }
        else if (pending!=null || panning || grip!=0) return true;
        zoomMenu=false;
        if (key==(Keys.Control|Keys.Z)) ActionFor(UndoId);
        else if (key==(Keys.Control|Keys.Y) || key==(Keys.Control|Keys.Shift|Keys.Z)) ActionFor(RedoId);
        else if (key==(Keys.Control|Keys.C)) ActionFor(CopyId);
        else if (key==(Keys.Control|Keys.S) || key==Keys.Enter) ActionFor(SaveId);
        else if (key>=Keys.D1 && key<=Keys.D9) ActionFor((int)key-(int)Keys.D1);
        else if (key==Keys.D0) Fit();
        else if (key==(Keys.Control|Keys.Oemcomma) && selectFolder!=null) ActionFor(FolderId);
        else if (key==Keys.L && selected==Instrument.Lens) ActionFor(ShapeId);
        else if (key==Keys.X && selected==Instrument.Lens) ActionFor(PowerId);
        else return base.ProcessCmdKey(ref msg,key);
        return true;
    }
}
