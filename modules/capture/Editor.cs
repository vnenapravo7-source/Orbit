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
    internal sealed class Theme
    {
        internal Color Surface {get;set;}
        internal Color Ink {get;set;}
        internal Color Muted {get;set;}
        internal Color Accent {get;set;}
        internal Color Panel {get;set;}
        internal Color Well {get;set;}
        internal Color Edge {get;set;}
        internal Color Primary {get;set;}
        internal Color OnPrimary {get;set;}
    }
    Theme theme;
    readonly ShotDocument doc;
    Color surface, ink, muted, accent, panel, well, edge;
    readonly Color[] palette = { Color.FromArgb(229,68,24), Color.FromArgb(245,190,43),
        Color.FromArgb(32,166,109), Color.FromArgb(41,117,232), Color.White, Color.FromArgb(29,30,34) };
    readonly string[] labels = { "Стрелка", "Номер", "Выделить", "Обрезать", "Блюр", "Текст", "Кисть", "Рамка", "Лупа", "Указатель" };
    readonly string[] help = { "Протяните от начала стрелки к цели", "Щёлкните для следующего номера",
        "Обведите нужный фрагмент", "Протяните рамку нового кадра", "Выделите область для размытия",
        "Щёлкните и введите надпись", "Рисуйте левой кнопкой мыши",
        "Обведите фрагмент прямоугольником", "Выделите фрагмент для увеличения", "Выберите и перетащите объект" };
    readonly Dictionary<int, Rectangle> buttons = new Dictionary<int, Rectangle>();
    const int UndoId=10, RedoId=11, CopyId=12, SaveId=13, CloseId=14, FitId=15, ColorId=20, ThinId=30, ThickId=31;
    const int FolderId=32, FillId=33, ShapeId=34, PowerId=35, AutoId=36, ZoomId=40, HandleId=64;
    const int EditId=37, RemoveId=38, BoldId=39, AcceptId=56, CancelId=57;
    [DllImport("user32.dll")] static extern uint GetCaretBlinkTime();
    readonly Timer blink=new Timer();
    int active=-1, editing=-1, outputPercent=100;
    bool dragging, movingSample, resizingLens, caret=true, bold;
    Mark preview;
    const int LeftGrip=1, RightGrip=2, TopGrip=4, BottomGrip=8;
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h,int id, ref int value,int length);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
    Instrument selected=Instrument.Pointer;
    int grip, lensPower=2;
    Rectangle extension;
    bool fillEdges, roundLens=true, zoomMenu;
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
    // The sample survives between gestures. Neither phase changes the document.
    Mark lensDraft;
    bool showLens;
    Point lensPress;
    Point fixedLensCorner;
    TextBox input;
    Point textAnchor;
    int selectionAnchor=-1;
    Rectangle stage, picture;
    internal Bitmap Result { get; private set; }
    internal bool SaveFile { get; private set; }

    internal void ApplyAppearance(bool dark,Theme theme)
    {
        surface=dark ? Color.FromArgb(27,29,33) : Color.FromArgb(233,230,226);
        ink=dark ? Color.WhiteSmoke : Color.FromArgb(38,37,40);
        muted=dark ? Color.FromArgb(187,188,194) : Color.FromArgb(98,95,96);
        accent=dark ? Color.FromArgb(255,114,72) : Color.FromArgb(199,55,14);
        panel=dark ? Color.FromArgb(42,44,49) : Color.FromArgb(249,247,244);
        well=dark ? Color.FromArgb(18,19,22) : Color.FromArgb(216,212,208);
        edge=dark ? Color.FromArgb(58,61,66) : Color.FromArgb(197,192,187);
        this.theme=theme;
        if(theme!=null)
        {
            surface=theme.Surface;ink=theme.Ink;muted=theme.Muted;accent=theme.Accent;
            panel=theme.Panel;well=theme.Well;edge=theme.Edge;
        }
        BackColor=surface;
        Invalidate();
    }

    internal ShotEditor(Bitmap image, Rectangle bounds, bool dark, Action<IWin32Window> folderPicker=null,
        Func<Bitmap,bool,Task> output=null,Action<string> showError=null,Theme theme=null)
    {
        doc = new ShotDocument(image);
        while(outputPercent>25 && doc.OutputSize(outputPercent).IsEmpty)outputPercent-=25;
        selectFolder=folderPicker;
        deliver=output;
        warning=showError;
        noticeTime.Tick+=delegate { notice=null; noticeTime.Stop(); Invalidate(); };
        blink.Tick+=delegate {
            if(input!=null && Visible && ContainsFocus && input.SelectionLength==0)
            {caret=!caret;Invalidate(stage);}
        };
        ApplyAppearance(dark,theme);
        Text="sTools · Редактор снимка";
        FormBorderStyle=FormBorderStyle.None;
        StartPosition=FormStartPosition.Manual;
        AutoScaleMode=AutoScaleMode.None;
        DoubleBuffered=true;
        KeyPreview=true;
        SetStyle(ControlStyles.StandardClick|ControlStyles.StandardDoubleClick,true);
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
        if (disposing && !IsDisposed) { blink.Dispose(); doc.Dispose(); noticeTime.Dispose(); }
        base.Dispose(disposing);
    }
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if(submitting && e.CloseReason==CloseReason.UserClosing) e.Cancel=true;
        if(!e.Cancel && dragging)EndMove(false);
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
        Color fill=hover==id && active?edge:panel;
        Color text=active?ink:muted;
        if(primary)
        {
            fill=theme!=null ? (hover==id?accent:theme.Primary) :
                (hover==id?Color.FromArgb(176,45,11):Color.FromArgb(204,56,14));
            text=theme!=null?theme.OnPrimary:Color.White;
        }
        Pill(g,r,fill,16);
        Label(g,name,r,text,13,true);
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
                case Instrument.Pointer:
                    g.DrawPolygon(p,new[]{new Point(2,1),new Point(3,16),new Point(7,12),
                        new Point(11,18),new Point(14,16),new Point(10,10),new Point(17,9)});break;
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
        Command(g,AutoId,Rect(x+8,y+7,270,33),"Размер PNG и копии  ·  100 %",true,outputPercent==100);
        for(int i=0;i<rows*4;i++)
        {
            int pct=(i+1)*25;
            var cell=Rect(x+8+(i%4)*68,y+44+(i/4)*38,64,32);
            bool allowed=!doc.OutputSize(pct).IsEmpty;
            if(allowed)buttons[ZoomId+i]=cell;
            bool on=outputPercent==pct;
            if(on || hover==ZoomId+i)Pill(g,cell,on?surface:well,12);
            Label(g,pct+"%",cell,on?accent:allowed?ink:muted,13,allowed);
        }
    }
    string Hint()
    {
        if(hover==(int)Instrument.Pointer)return "Указатель  ·  V  ·  Выбрать и переместить";
        if (hover>=0 && hover<labels.Length) return labels[hover]+"   ·   "+(hover+1);
        if (hover>=HandleId) return "Потяните наружу, чтобы расширить холст";
        if (hover==FolderId) return "Изменить папку сохранения снимков";
        if(hover==FillId)return "Белые поля или продолжение фона и линий";
        if(hover==FitId || zoomMenu)return "Размер PNG и копии  ·  просмотр колесом";
        if(hover==ThickId || hover==ThinId)return ActiveKind()==Instrument.Text?"Размер текста":"Толщина линии";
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
        if(selected==Instrument.Lens)
        {
            string step=lensDraft==null?"1/2   Обведите фрагмент":
                w<900?"2/2   Укажите место и размер":"2/2   Щёлкните для вставки или задайте размер мышью";
            if(lensDraft!=null && w>=900 && w<995)step="2/2   Щелчок — место, протягивание — размер";
            Label(g,step,Rect(15,0,w-586,58),ink,12,true,false);
        }
        else
        {
            using (var dot=new SolidBrush(accent)) g.FillEllipse(dot,Rect(20,25,9,9));
            Label(g,"Снимок",Rect(39,0,110,58),ink,18,true,false);
        }
        if(w>=1010 && selected!=Instrument.Lens)
        {
            string tip=input!=null?"Shift + Enter  ·  новая строка":ActiveKind()==Instrument.Lens?
                "Shift + сдвиг  ·  сменить источник":
                active>=0 && ActiveKind()==Instrument.Text?"Двойной щелчок  ·  правка текста":
                active>=0?"Alt + щелчок  ·  объект под ним":
                "V  ·  указатель     0  ·  в окно";
            Label(g,tip,Rect(144,0,w-724,58),muted,12,false,false);
        }
        Command(g,UndoId,Rect(w-567,12,90,34),"Отменить",doc.CanUndo || input!=null || lensDraft!=null);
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
        int[] widths={98,86,114,106,82,80,80,84,77,118};
        int strip=213;
        foreach(int width in widths)strip+=width;
        bool compact=w<strip+20;
        if(compact)
        {
            int width=Math.Min(68,(w-240)/labels.Length);
            for(int i=0;i<labels.Length;i++)widths[i]=width;
            strip=width*labels.Length+213;
        }
        int x=(w-strip)/2,y=h-107;
        Pill(g,Rect(x,y,strip,55),panel,23);
        x+=8;
        // Put the pointer first while preserving all numeric shortcuts.
        for(int slot=0;slot<labels.Length;slot++)
        {
            int i=slot==0?(int)Instrument.Pointer:slot-1;
            var r=Rect(x,y+7,widths[i]-3,41);
            buttons[i]=r;
            bool on=(int)selected==i;
            if(on || hover==i)Pill(g,r,on?surface:well,17);
            Glyph(g,i,D(x+(compact?(widths[i]-21)/2:9)),D(y+18),on?accent:ink);
            if(!compact)Label(g,labels[i],Rect(x+29,y+7,widths[i]-29,41),on?accent:ink,12,true,false);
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
        var kind=ActiveKind();
        int pixels=kind==Instrument.Text?Mark.LabelPixels(weight):weight;
        Label(g,pixels+" px",Rect(x+30,y+12,52,31),ink,13,true);
        Command(g,ThickId,Rect(x+82,y+12,30,31),"+",weight<12);
        var size=doc.OutputSize(outputPercent);
        Command(g,FitId,Rect(15,h-41,96,30),outputPercent+" %  ▾");
        Label(g,size.Width+" × "+size.Height,Rect(121,h-47,120,40),muted,13,false,false);
        int middle=(w+38)/2;
        if(notice!=null)Label(g,notice,Rect(241,h-47,w-448,40),accent,13);
        else if(input!=null)
        {
            Command(g,BoldId,Rect(middle-147,h-41,94,30),"Жирный",true,bold);
            Command(g,AcceptId,Rect(middle-45,h-41,88,30),"Готово",true,true);
            Command(g,CancelId,Rect(middle+51,h-41,96,30),"Отмена");
        }
        else if(kind==Instrument.Lens)
        {
            int left=middle-(active<0?64:116);
            Command(g,ShapeId,Rect(left,h-41,128,30),roundLens?"Круглая":"Квадратная");
            if(active>=0)Command(g,RemoveId,Rect(left+136,h-41,96,30),"Удалить");
        }
        else if(active>=0)
        {
            if(kind==Instrument.Text)
            {
                Command(g,BoldId,Rect(middle-157,h-41,90,30),"Жирный",true,bold);
                Command(g,EditId,Rect(middle-59,h-41,110,30),"Изменить");
            }
            else Label(g,labels[(int)kind]+"   ·   Сдвиг ← ↑ ↓ →",Rect(middle-157,h-47,208,40),muted,12);
            Command(g,RemoveId,Rect(middle+59,h-41,96,30),"Удалить");
        }
        else Label(g,Hint(),Rect(241,h-47,w-448,40),muted,13);
        Command(g,FillId,Rect(w-198,h-41,182,30),fillEdges?"Дорисовать края":"Белые края");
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
    Instrument ActiveKind()
    {
        if(input!=null)return Instrument.Text;
        return active<0?selected:doc.At(active).Kind;
    }
    void SelectObject(int index)
    {
        active=index;
        if(index<0)return;
        var item=doc.At(index);
        int colour=Array.IndexOf(palette,item.Color);
        if(colour>=0)colorIndex=colour;
        weight=item.Weight;
        if(item.Kind==Instrument.Text)bold=item.Bold;
        if(item.Kind==Instrument.Lens){roundLens=item.RoundLens;lensPower=item.Power;}
    }
    void Restyle()
    {
        if(active<0)return;
        var old=doc.At(active);
        var value=old.Copy();
        value.Color=palette[colorIndex];
        value.Weight=weight;
        if(value.Kind==Instrument.Text)value.Bold=bold;
        if(value.Kind==Instrument.Lens)
        {
            value.Power=lensPower;value.RoundLens=roundLens;
            if(old.Power!=lensPower)
            {
                var box=old.Box;
                value.ResizeLens(doc.View,new Point(box.X+box.Width/2,box.Y+box.Height/2));
            }
        }
        if(value.Weight!=old.Weight || value.Color!=old.Color || value.Bold!=old.Bold ||
           value.Power!=old.Power || value.RoundLens!=old.RoundLens)doc.Replace(active,value);
    }
    static void Guide(Graphics g,Rectangle bounds,float pixel,Color colour,bool round=false)
    {
        if(bounds.Width<1 || bounds.Height<1)return;
        using(var line=new Pen(Color.FromArgb(176,0,0,0),2.6f*pixel))
        using(var light=new Pen(colour,1.35f*pixel){DashStyle=DashStyle.Dash})
        {
            if(round){g.DrawEllipse(line,bounds);g.DrawEllipse(light,bounds);}
            else{g.DrawRectangle(line,bounds);g.DrawRectangle(light,bounds);}
        }
    }
    void PaintSelection(Graphics g,float pixel)
    {
        if(input!=null)return;
        var item=preview??(active<0?pending??lensDraft:doc.At(active));
        if(item==null)return;
        if(item.Kind==Instrument.Lens)
        {
            var sample=item.Source(doc.View);
            Guide(g,sample,pixel,Color.White);
            if(preview!=null || pending!=null || lensDraft!=null)item.ConnectLens(g,doc.View,1.4f*pixel);
            float x=sample.X+sample.Width/2f,y=sample.Y+sample.Height/2f;
            using(var target=new Pen(accent,1.6f*pixel))
            {
                g.DrawLine(target,x-4*pixel,y,x+4*pixel,y);
                g.DrawLine(target,x,y-4*pixel,x,y+4*pixel);
            }
        }
        if(active<0)return;
        var bounds=preview==null?doc.Bounds(active):Rectangle.Intersect(item.Bounds(g),item.Limit(doc.View));
        int pad=Math.Max(1,(int)Math.Ceiling(3*pixel));
        Guide(g,Rectangle.Inflate(bounds,pad,pad),pixel,accent);
        if(item.Kind==Instrument.Lens)
            using(var fill=new SolidBrush(accent))
                foreach(var corner in LensCorners(item.Box))
                    g.FillRectangle(fill,corner.X-3*pixel,corner.Y-3*pixel,6*pixel,6*pixel);
    }
    static Point[] LensCorners(Rectangle box)
    {
        return new[]{box.Location,new Point(box.Right,box.Top),
            new Point(box.Left,box.Bottom),new Point(box.Right,box.Bottom)};
    }
    int LensGrip(Point at)
    {
        if(active<0 || picture.Width==0 || doc.At(active).Kind!=Instrument.Lens || !stage.Contains(at))return -1;
        var box=doc.At(active).Box;
        var corners=LensCorners(box);
        var point=ToImage(at);
        int radius=Math.Max(2,(int)Math.Ceiling(8*scale*doc.View.Width/picture.Width));
        for(int i=0;i<corners.Length;i++)
            if(Math.Abs(corners[i].X-point.X)<=radius && Math.Abs(corners[i].Y-point.Y)<=radius)return i;
        return -1;
    }
    void MoveObject(Point at)
    {
        var next=resizingLens?doc.At(active).ResizePlacedLens(fixedLensCorner,at,doc.View):
            doc.Moved(active,at.X-anchor.X,at.Y-anchor.Y,movingSample);
        if(next==doc.At(active) && preview==null)return;
        if(preview==null)doc.Render(active);
        preview=next;
        Invalidate(stage);
    }
    void EndMove(bool keep)
    {
        dragging=false;
        resizingLens=false;
        if(preview!=null)
        {
            var value=preview;
            preview=null;
            if(keep && value!=doc.At(active))doc.Replace(active,value);
            else doc.Render();
        }
        movingSample=false;
        Invalidate();
    }
    void BeginEdit()
    {
        if(active<0 || doc.At(active).Kind!=Instrument.Text)return;
        editing=active;
        pending=doc.At(active).Copy();
        doc.Render(active);
        EnterText(new Point(picture.X+(int)((pending.A.X-doc.View.X)*(double)picture.Width/doc.View.Width),
                            picture.Y+(int)((pending.A.Y-doc.View.Y)*(double)picture.Height/doc.View.Height)));
    }
    void Nudge(int dx,int dy)
    {
        var value=doc.Moved(active,dx,dy);
        doc.Replace(active,value);
        Invalidate(stage);
    }
    void CheckOutput()
    {
        if(!doc.OutputSize(outputPercent).IsEmpty)return;
        outputPercent=100;
        while(outputPercent>25 && doc.OutputSize(outputPercent).IsEmpty)outputPercent-=25;
        Flash("Предел размера · выбрано "+outputPercent+" %");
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
        if(pending!=null || lensDraft!=null || active>=0)
        {
            var v=doc.View;
            float sx=(float)picture.Width/v.Width,sy=(float)picture.Height/v.Height;
            g.TranslateTransform(picture.X-sx*v.X,picture.Y-sy*v.Y);g.ScaleTransform(sx,sy);
            var mark=preview??pending??(showLens?lensDraft:null);
            if(input!=null)DrawTyping(g,sx);
            else if(mark!=null)
            {
                var clip=g.Save();
                g.SetClip(mark.Limit(v),CombineMode.Intersect);
                if(mark.Kind==Instrument.Crop || mark.Kind==Instrument.Blur)
                {
                    using(var fill=new SolidBrush(Color.FromArgb(110,24,24,28)))
                    {
                        if(mark.Kind==Instrument.Crop)
                        {
                            var shade=g.Save();
                            g.ExcludeClip(mark.Box);g.FillRectangle(fill,v);g.Restore(shade);
                        }
                        else g.FillRectangle(fill,mark.Box);
                        Guide(g,mark.Box,1/sx,Color.White);
                    }
                }
                else if(mark.Kind==Instrument.Lens)
                {
                    if(preview!=null || lensDraft!=null)mark.DrawLens(g,doc.Canvas,v,Point.Empty);
                }
                else mark.Draw(g);
                g.Restore(clip);
            }
            PaintSelection(g,1/sx);
        }
        g.Restore(state);
        Grips(g);
        Toolbar(g);
    }
    int Hit(Point pt)
    {
        foreach (var b in buttons)
        {
            if(zoomMenu && b.Key!=FitId && b.Key!=AutoId && (b.Key<ZoomId || b.Key>=ZoomId+16))continue;
            if (b.Value.Contains(pt)) return b.Key;
        }
        return -1;
    }
    void FinishText(bool keep)
    {
        if(input==null)return;
        pending.Caption=input.Text;
        var old=input;
        input=null;selectionAnchor=-1;blink.Stop();
        old.Dispose();
        if(editing>=0)
        {
            var previous=doc.At(editing);
            if(keep && pending.Valid && (pending.Caption!=previous.Caption || pending.Bold!=previous.Bold ||
                pending.Color!=previous.Color || pending.Weight!=previous.Weight || pending.A!=previous.A))
                doc.Replace(editing,pending);
            else doc.Render();
            SelectObject(editing);
            editing=-1;
        }
        else if(keep && pending.Valid)
        {
            doc.Commit(pending);
            selected=Instrument.Pointer;
            SelectObject(doc.Count-1);
        }
        pending=null;
        Focus();Invalidate();
    }
    void EnterText(Point location)
    {
        // Keep native keyboard, clipboard, accessibility and IME behavior.
        // Paint just the characters and caret, with no floating textbox.
        textAnchor=pending.A;
        input=new TextBox{Multiline=true,WordWrap=false,AcceptsReturn=true,
            MaxLength=1024,BorderStyle=BorderStyle.None,AccessibleName="Текст на снимке",
            Text=pending.Caption??"",Bounds=new Rectangle(location,new Size(100,50)),Region=new Region(Rectangle.Empty)};
        input.TextChanged+=delegate{UpdateText();};
        input.KeyUp+=delegate{caret=true;Invalidate(stage);};
        Controls.Add(input);input.Focus();input.Select(input.TextLength,0);
        caret=true;
        uint interval=Environment.OSVersion.Platform==PlatformID.Win32NT?GetCaretBlinkTime():500u;
        if(interval>0 && interval<60000)
        {
            blink.Interval=Math.Max(120,(int)interval);
            blink.Start();
        }
        UpdateText();
    }
    static StringFormat TextStyle(){return Mark.TextStyle();}
    void UpdateText()
    {
        if(input==null)return;
        pending.Caption=input.Text;
        pending.Weight=weight;
        pending.Color=palette[colorIndex];
        pending.Bold=bold;caret=true;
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
                        if(caret && ContainsFocus)
                        {
                            float line=Math.Max(.55f,1.4f/sx);
                            int px=Math.Max(0,Math.Min(doc.Canvas.Width-1,(int)x));
                            int py=Math.Max(0,Math.Min(doc.Canvas.Height-1,(int)(y+h/2)));
                            var background=doc.Canvas.GetPixel(px,py);
                            g.FillRectangle(background.GetBrightness()>.53f?Brushes.Black:Brushes.White,x,y,line,h);
                        }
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
        if(value.Length>0)pending.Draw(g);
        else
        {
            using(var f=pending.LabelFont())
            using(var style=TextStyle())
            using(var hint=new SolidBrush(Color.FromArgb(166,pending.Color)))
                g.DrawString("Введите текст…",f,hint,pending.A.X+3/sx,pending.A.Y,style);
        }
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
                Result=doc.Export(outputPercent);
                SaveFile=save;
            }
            else
            {
                notice=save ? "Сохранение PNG…" : "Копирование…";
                noticeTime.Stop();
                Cursor=Cursors.WaitCursor;
                Invalidate();
                using (var result=doc.Export(outputPercent)) await deliver(result,save);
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
        if(id==CloseId){Close();return;}
        if(id==AcceptId || id==CancelId){FinishText(id==AcceptId);return;}
        bool style=id>=ColorId && id<ColorId+palette.Length || id==ThinId || id==ThickId ||
            id==BoldId || id==ShapeId || id==PowerId;
        if(lensDraft!=null && !style && (id<labels.Length || id==UndoId || id==RedoId ||
            id==CopyId || id==SaveId))
        {
            lensDraft=null;
            Invalidate();
            if(id==UndoId || id==RedoId)return;
        }
        if(input!=null && !style)
        {
            FinishText(id!=UndoId);
            if(id==UndoId)return;
        }
        if(id>=0 && id<labels.Length)
        {
            selected=(Instrument)id;
            SelectObject(-1);
        }
        else if(id>=ColorId && id<ColorId+palette.Length)colorIndex=id-ColorId;
        else if(id==ThickId)weight=Math.Min(12,weight+1);
        else if(id==ThinId)weight=Math.Max(1,weight-1);
        else if(id==BoldId)bold=!bold;
        else if(id==EditId)BeginEdit();
        else if(id==RemoveId && active>=0){doc.Delete(active);SelectObject(-1);}
        else if(id==FitId)zoomMenu=!zoomMenu;
        else if(id==AutoId){outputPercent=100;zoomMenu=false;}
        else if(id>=ZoomId && id<ZoomId+16)
        {
            int value=(id-ZoomId+1)*25;
            if(!doc.OutputSize(value).IsEmpty)outputPercent=value;
            zoomMenu=false;
        }
        else if(id==FolderId && selectFolder!=null)selectFolder(this);
        else if(id==FillId)fillEdges=!fillEdges;
        else if(id==ShapeId)roundLens=!roundLens;
        else if(id==PowerId)lensPower=lensPower==6?1:lensPower+1;
        else if(id==UndoId || id==RedoId)
        {
            SelectObject(-1);
            var old=doc.View;
            if(id==UndoId)doc.Undo();else doc.Redo();
            if(doc.View!=old)Fit();
            CheckOutput();
        }
        else if(id==SaveId || id==CopyId)Submit(id==SaveId);
        if(style)
        {
            if(input!=null)UpdateText();
            else if(lensDraft!=null)
            {
                lensDraft.RoundLens=roundLens;
                lensDraft.Color=palette[colorIndex];
                lensDraft.Weight=weight;
                lensDraft.Power=lensPower;
                var box=lensDraft.Box;
                lensDraft.ResizeLens(doc.View,new Point(box.X+box.Width/2,box.Y+box.Height/2));
            }
            else Restyle();
        }
        Invalidate();
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (submitting) return;
        if (e.Button==MouseButtons.Right) { CancelEdit(); return; }
        if (e.Button==MouseButtons.Middle && !dragging && grip==0 && stage.Contains(e.Location) && pending==null)
        {
            showLens=false;
            anchor=e.Location; panStart=pan; panning=true; Capture=true; return;
        }
        if (e.Button!=MouseButtons.Left || panning || dragging || grip!=0 || pending!=null && input==null) return;
        int id=Hit(e.Location);
        if (zoomMenu && id<0) { zoomMenu=false; Invalidate(); return; }
        int lensGrip=LensGrip(e.Location);
        if(lensGrip>=0)
        {
            fixedLensCorner=LensCorners(doc.At(active).Box)[3-lensGrip];
            resizingLens=dragging=true;
            Capture=true;
            return;
        }
        if (id>=HandleId)
        {
            if(input!=null) FinishText(true);
            SelectObject(-1);
            lensDraft=null;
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
        if(selected==Instrument.Pointer || selected==Instrument.Text)
        {
            int tolerance=Math.Max(2,(int)Math.Ceiling(4*scale*doc.View.Width/picture.Width));
            bool shift=(ModifierKeys&Keys.Shift)!=0;
            bool sample=shift && active>=0 && doc.At(active).Kind==Instrument.Lens &&
                doc.At(active).Source(doc.View).Contains(pt);
            int found=sample?active:doc.Pick(pt,tolerance,(ModifierKeys&Keys.Alt)!=0?active:-1);
            if(selected==Instrument.Pointer || found>=0 && doc.At(found).Kind==Instrument.Text)
            {
                SelectObject(found);
                if(found>=0)
                {
                    bool edit=doc.At(active).Kind==Instrument.Text && (selected==Instrument.Text || e.Clicks>1);
                    selected=Instrument.Pointer;
                    if(edit)BeginEdit();
                    else
                    {
                        anchor=pt;dragging=true;
                        movingSample=shift && doc.At(found).Kind==Instrument.Lens;
                        Capture=true;
                    }
                }
                Invalidate();return;
            }
        }
        SelectObject(-1);
        if(lensDraft!=null)
        {
            anchor=pt;
            lensPress=e.Location;
            pending=lensDraft.Copy();
            pending.ResizeLens(doc.View,pt);
            Capture=true;Invalidate();return;
        }
        pending=new Mark{Kind=selected,A=pt,B=pt,Weight=weight,Color=palette[colorIndex],
            Number=doc.NextNumber,RoundLens=roundLens,Power=lensPower,Bold=bold};
        if(selected==Instrument.Text)EnterText(e.Location);
        else
        {
            if(selected==Instrument.Lens){anchor=pt;pending.SetLens(pt,pt,doc.View);}
            Capture=true;
        }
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
    void PreviewLens(Point cursor)
    {
        if(lensDraft==null)return;
        showLens=picture.Contains(cursor) && stage.Contains(cursor);
        if(showLens)lensDraft.ResizeLens(doc.View,ToImage(cursor));
        Invalidate(stage);
    }
    void UpdateDrawing(Point cursor)
    {
        Point target=ToImage(cursor);
        if(lensDraft!=null)
        {
            pending.Power=lensPower;
            // Click tolerance is in screen pixels, independent of image zoom.
            if(Math.Max(Math.Abs(cursor.X-lensPress.X),Math.Abs(cursor.Y-lensPress.Y))<D(4))
                pending.ResizeLens(doc.View,anchor);
            else pending.PlaceLens(anchor,target,doc.View);
        }
        else if(pending.Kind==Instrument.Lens)pending.SetLens(anchor,target,doc.View);
        else pending.MoveTo(target);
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
        if(dragging){MoveObject(ToImage(e.Location));return;}
        if (pending!=null && input==null)
        {
            UpdateDrawing(e.Location);
            if(pending.Kind==Instrument.Lens)Invalidate();else Invalidate(stage);
            return;
        }
        PreviewLens(e.Location);
        int next=Hit(e.Location);
        if (next!=hover) { hover=next; Invalidate(); }
        int lensGrip=LensGrip(e.Location);
        if(lensGrip>=0)Cursor=lensGrip%3==0?Cursors.SizeNWSE:Cursors.SizeNESW;
        else if(next>=HandleId)Cursor=ResizeCursor(next-HandleId);
        else if(next>=0)Cursor=Cursors.Hand;
        else if(!picture.Contains(e.Location) || !stage.Contains(e.Location))Cursor=Cursors.Default;
        else if(selected==Instrument.Pointer)Cursor=doc.Pick(ToImage(e.Location),3)>=0?Cursors.SizeAll:Cursors.Default;
        else Cursor=selected==Instrument.Text?Cursors.IBeam:Cursors.Cross;
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        if(selectionAnchor>=0 && e.Button==MouseButtons.Left){selectionAnchor=-1;Capture=false;return;}
        if(dragging && e.Button==MouseButtons.Left)
        {
            MoveObject(ToImage(e.Location));
            EndMove(true);Capture=false;return;
        }
        if (grip!=0 && e.Button==MouseButtons.Left)
        {
            UpdateExtent(e.Location);
            grip=0; Capture=false;
            if (!ShotDocument.Fits(extension)) { Flash("Холст больше 64 Мп или 32 767 px"); return; }
            if(extension!=doc.View)
            {
                doc.Commit(new Mark { Kind=Instrument.Extend, A=extension.Location,
                    B=new Point(extension.Right,extension.Bottom),ContinueEdges=fillEdges });
                CheckOutput();Fit();
            }
            Invalidate();
            return;
        }
        if (moving) { moving=false; Capture=false; return; }
        if (panning && e.Button==MouseButtons.Middle) { panning=false; Capture=false; return; }
        if (pending==null || input!=null || e.Button!=MouseButtons.Left) return;
        UpdateDrawing(e.Location);
        Mark mark=pending; pending=null; Capture=false;
        if (mark.Kind==Instrument.Number && !doc.View.Contains(mark.B)) { Invalidate(); return; }
        if (mark.Kind==Instrument.Number) mark.A=mark.B;
        if(mark.Kind==Instrument.Lens && lensDraft==null)
        {
            if(mark.Valid){lensDraft=mark;showLens=false;}
            else Flash("Для лупы нужно хотя бы 6 × 6 px");
            Invalidate();return;
        }
        lensDraft=null;
        doc.Commit(mark);
        if(mark.Kind==Instrument.Crop){CheckOutput();Fit();}
        else if(mark.Kind==Instrument.Lens && mark.Valid)
        {
            selected=Instrument.Pointer;
            SelectObject(doc.Count-1);
        }
        Invalidate();
    }
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if(!Capture && dragging)EndMove(false);
        if(!Capture){moving=false;grip=0;selectionAnchor=-1;}
        if (!Capture && input==null) { panning=false; pending=null; Invalidate(); }
        base.OnMouseCaptureChanged(e);
    }
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (submitting || pending!=null || dragging || grip!=0 || panning || zoomMenu || !stage.Contains(e.Location) || e.Delta==0) return;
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
        PreviewLens(e.Location);
    }
    void CancelEdit()
    {
        zoomMenu=false;grip=0;lensDraft=null;
        if(input!=null)FinishText(false);
        else
        {
            if(dragging)EndMove(false);
            else if(pending==null && !panning)SelectObject(-1);
            pending=null;panning=false;Capture=false;Invalidate();
        }
    }
    protected override bool ProcessCmdKey(ref Message msg,Keys key)
    {
        if(submitting)return true;
        if(key==Keys.Escape)
        {
            if(zoomMenu){zoomMenu=false;Invalidate();}
            else if(pending!=null || lensDraft!=null || dragging || panning || active>=0 || grip!=0)CancelEdit();
            else Close();
            return true;
        }
        if(input!=null)
        {
            if(key==Keys.Enter){FinishText(true);return true;}
            if(key==(Keys.Shift|Keys.Enter)){input.SelectedText=Environment.NewLine;return true;}
            if(key==(Keys.Control|Keys.B)){ActionFor(BoldId);return true;}
            if(key!=(Keys.Control|Keys.S) && !(key==(Keys.Control|Keys.C) && input.SelectionLength==0))
                return base.ProcessCmdKey(ref msg,key);
        }
        else if(pending!=null || dragging || panning || grip!=0)return true;
        zoomMenu=false;
        Keys direction=key&~Keys.Shift;
        if(key==(Keys.Control|Keys.Z))ActionFor(UndoId);
        else if(key==(Keys.Control|Keys.Y) || key==(Keys.Control|Keys.Shift|Keys.Z))ActionFor(RedoId);
        else if(key==(Keys.Control|Keys.C))ActionFor(CopyId);
        else if(key==(Keys.Control|Keys.S) || key==Keys.Enter)ActionFor(SaveId);
        else if(key>=Keys.D1 && key<=Keys.D9)ActionFor((int)key-(int)Keys.D1);
        else if(key==Keys.V)ActionFor((int)Instrument.Pointer);
        else if(key==Keys.D0){showLens=false;Fit();}
        else if(key==(Keys.Control|Keys.Oemcomma) && selectFolder!=null)ActionFor(FolderId);
        else if(key==Keys.L && ActiveKind()==Instrument.Lens)ActionFor(ShapeId);
        else if(key==Keys.X && ActiveKind()==Instrument.Lens)ActionFor(PowerId);
        else if(key==(Keys.Control|Keys.B) && ActiveKind()==Instrument.Text)ActionFor(BoldId);
        else if(key==Keys.F2 && active>=0 && ActiveKind()==Instrument.Text)ActionFor(EditId);
        else if((key==Keys.Delete || key==Keys.Back) && active>=0)ActionFor(RemoveId);
        else if(active>=0 && (direction==Keys.Left || direction==Keys.Right ||
                             direction==Keys.Up || direction==Keys.Down))
        {
            int amount=(key&Keys.Shift)!=0?10:1;
            Nudge(direction==Keys.Left?-amount:direction==Keys.Right?amount:0,
                  direction==Keys.Up?-amount:direction==Keys.Down?amount:0);
        }
        else return base.ProcessCmdKey(ref msg,key);
        return true;
    }
}
