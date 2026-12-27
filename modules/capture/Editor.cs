using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

// A frameless, owner-drawn surface. Image coordinates and UI dimensions are independent.
internal sealed class ShotEditor : Form
{
    readonly ShotDocument doc;
    readonly Color surface, ink, muted, accent, panel, well, edge;
    readonly Color[] palette = { Color.FromArgb(229,68,24), Color.FromArgb(245,190,43),
        Color.FromArgb(32,166,109), Color.FromArgb(41,117,232), Color.White, Color.FromArgb(29,30,34) };
    readonly string[] labels = { "Стрелка", "Номер", "Выделить", "Обрезать", "Блюр", "Текст", "Кисть" };
    readonly string[] help = { "Протяните от начала стрелки к цели", "Щёлкните для следующего номера",
        "Обведите нужный фрагмент", "Протяните рамку нового кадра", "Выделите область для размытия",
        "Щёлкните в месте надписи   ·   Enter — готово", "Рисуйте левой кнопкой мыши" };
    readonly Dictionary<int, Rectangle> buttons = new Dictionary<int, Rectangle>();
    const int UndoId=10, RedoId=11, CopyId=12, SaveId=13, CloseId=14, FitId=15, ColorId=20, ThinId=30, ThickId=31;
    Instrument selected;
    int colorIndex, weight=4, hover=-1;
    float scale=1, zoom=1;
    Point pan, panStart, anchor;
    bool panning, moving;
    Point moveOffset;
    Mark pending;
    TextBox input;
    Font inputFont;
    Rectangle stage, picture;
    internal Bitmap Result { get; private set; }
    internal bool SaveFile { get; private set; }

    internal ShotEditor(Bitmap image, Rectangle bounds, bool dark)
    {
        doc = new ShotDocument(image);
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
        Shown+=delegate { Bounds=bounds; Activate(); };
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed) { doc.Dispose(); if (inputFont!=null) inputFont.Dispose(); }
        base.Dispose(disposing);
    }
    int D(float v) { return (int)Math.Round(v*scale); }
    Rectangle Rect(int x,int y,int w,int h) { return new Rectangle(D(x),D(y),D(w),D(h)); }
    void LayoutImage()
    {
        var v=doc.View;
        float fit=Math.Min(1f,Math.Min((float)stage.Width/v.Width,(float)stage.Height/v.Height));
        int w=Math.Max(1,(int)Math.Round(v.Width*fit*zoom));
        int h=Math.Max(1,(int)Math.Round(v.Height*fit*zoom));
        int limitX=Math.Max(0,(w-stage.Width+1)/2), limitY=Math.Max(0,(h-stage.Height+1)/2);
        pan.X=Math.Max(-limitX,Math.Min(limitX,pan.X));
        pan.Y=Math.Max(-limitY,Math.Min(limitY,pan.Y));
        picture=new Rectangle(stage.Left+(stage.Width-w)/2+pan.X,stage.Top+(stage.Height-h)/2+pan.Y,w,h);
    }
    void Fit()
    {
        zoom=1; pan=Point.Empty; LayoutImage(); Invalidate();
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
    void Toolbar(Graphics g)
    {
        int w=(int)(ClientSize.Width/scale), h=(int)(ClientSize.Height/scale);
        buttons.Clear();
        Label(g,"sTools",Rect(22,0,76,58),ink,21,true,false);
        Label(g,"Снимок",Rect(106,0,80,58),muted,14,false,false);
        Command(g,UndoId,Rect(w-557,12,88,34),"Отменить",doc.CanUndo || input!=null);
        Command(g,RedoId,Rect(w-462,12,94,34),"Повторить",doc.CanRedo && input==null);
        Command(g,CopyId,Rect(w-351,12,121,34),"Копировать");
        Command(g,SaveId,Rect(w-223,12,155,34),"Сохранить PNG",true,true);
        Command(g,CloseId,Rect(w-53,12,34,34),"×");
        int x=(w-904)/2, y=h-107;
        Pill(g,Rect(x,y,904,55),panel,23);
        int[] widths={106,94,118,116,82,86,92};
        x+=8;
        for(int i=0;i<labels.Length;i++)
        {
            var r=Rect(x,y+7,widths[i]-3,41);
            buttons[i]=r;
            bool on=(int)selected==i;
            if (on || hover==i) Pill(g,r,on ? surface:well,17);
            Glyph(g,i,D(x+10),D(y+18),on ? accent:ink);
            Label(g,labels[i],Rect(x+34,y+7,widths[i]-36,41),on?accent:ink,13,true,false);
            x+=widths[i];
        }
        x+=4;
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
        Label(g,weight+" px",Rect(x+30,y+12,52,31),ink,13,true);
        Command(g,ThickId,Rect(x+82,y+12,30,31),"+",weight<12);
        var v=doc.View;
        Label(g,v.Width+" × "+v.Height,Rect(20,h-47,120,40),muted,13,false,false);
        Command(g,FitId,Rect(143,h-41,74,28),Math.Round(100.0*picture.Width/v.Width)+" %");
        Label(g,help[(int)selected],Rect(227,h-47,w-430,40),muted,13);
        Label(g,"Esc  ·  Закрыть",Rect(w-168,h-47,150,40),muted,13);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g=e.Graphics;
        scale=Math.Max(.45f,Math.Min(g.DpiX/96f,Math.Min(ClientSize.Width/940f,ClientSize.Height/470f)));
        stage=new Rectangle(D(18),D(60),ClientSize.Width-D(36),ClientSize.Height-D(182));
        LayoutImage();
        g.SmoothingMode=SmoothingMode.AntiAlias;
        Pill(g,Rectangle.Inflate(stage,D(5),D(5)),well,14);
        var state=g.Save();
        g.SetClip(Rectangle.Intersect(stage,picture));
        g.InterpolationMode=picture.Width>doc.View.Width ? InterpolationMode.NearestNeighbor:InterpolationMode.Bilinear;
        g.PixelOffsetMode=PixelOffsetMode.Half;
        g.DrawImage(doc.Canvas,picture,doc.View,GraphicsUnit.Pixel);
        if (pending!=null && input==null)
        {
            var v=doc.View;
            float sx=(float)picture.Width/v.Width, sy=(float)picture.Height/v.Height;
            g.TranslateTransform(picture.X-sx*v.X,picture.Y-sy*v.Y); g.ScaleTransform(sx,sy);
            if (selected==Instrument.Crop || selected==Instrument.Blur)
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
            else pending.Draw(g);
        }
        g.Restore(state);
        Toolbar(g);
    }
    int Hit(Point pt)
    {
        foreach (var b in buttons) if (b.Value.Contains(pt)) return b.Key;
        return -1;
    }
    void FinishText(bool keep)
    {
        if (input==null) return;
        pending.Caption=input.Text;
        input.Dispose(); input=null;
        inputFont.Dispose(); inputFont=null;
        if (keep) doc.Commit(pending);
        pending=null;
        Focus(); Invalidate();
    }
    void EnterText(Point location)
    {
        float factor=(float)picture.Width/doc.View.Width;
        using (var f=pending.LabelFont()) inputFont=new Font(f.FontFamily,Math.Max(12,f.Size*factor),FontStyle.Bold,GraphicsUnit.Pixel);
        int width=Math.Min(stage.Width,Math.Max(D(150),Math.Min(D(390),stage.Right-location.X)));
        int height=Math.Min(stage.Height,Math.Max(inputFont.Height*2+8,D(58)));
        input=new TextBox { Multiline=true, WordWrap=false, AcceptsReturn=true,
            MaxLength=1024, BorderStyle=BorderStyle.None, BackColor=panel, ForeColor=ink,
            Font=inputFont, Bounds=new Rectangle(Math.Min(stage.Right-width,location.X),
                Math.Min(stage.Bottom-height,location.Y),width,height) };
        Controls.Add(input); input.Focus();
    }
    void ActionFor(int id)
    {
        if (id==CloseId) { Close(); return; }
        if (input!=null)
        {
            FinishText(id!=UndoId);
            if (id==UndoId) return;
        }
        if (id>=0 && id<labels.Length) selected=(Instrument)id;
        else if (id>=ColorId && id<ColorId+palette.Length) colorIndex=id-ColorId;
        else if (id==ThickId) weight=Math.Min(12,weight+1);
        else if (id==ThinId) weight=Math.Max(1,weight-1);
        else if (id==FitId) Fit();
        else if (id==UndoId || id==RedoId)
        {
            var old=doc.View;
            if (id==UndoId) doc.Undo(); else doc.Redo();
            if (doc.View!=old) Fit();
        }
        else if (id==SaveId || id==CopyId)
        {
            Result=doc.Export();
            SaveFile=id==SaveId;
            DialogResult=DialogResult.OK;
        }
        Invalidate();
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button==MouseButtons.Right) { CancelEdit(); return; }
        if (e.Button==MouseButtons.Middle && stage.Contains(e.Location) && pending==null)
        {
            anchor=e.Location; panStart=pan; panning=true; Capture=true; return;
        }
        if (e.Button!=MouseButtons.Left || panning) return;
        int id=Hit(e.Location);
        if (id>=0) { ActionFor(id); return; }
        if (e.Y < D(55)) { moving=true; moveOffset=e.Location; Capture=true; return; }
        if (input!=null) { FinishText(true); return; }
        if (!picture.Contains(e.Location) || !stage.Contains(e.Location)) return;
        var pt=ToImage(e.Location);
        pt.X=Math.Min(doc.View.Right-1,pt.X); pt.Y=Math.Min(doc.View.Bottom-1,pt.Y);
        pending=new Mark { Kind=selected,A=pt,B=pt,Weight=weight,Color=palette[colorIndex],Number=doc.NextNumber };
        if (selected==Instrument.Text) EnterText(e.Location);
        else Capture=true;
        Invalidate();
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (moving) { Location=Point.Subtract(Cursor.Position, new Size(moveOffset)); return; }
        if (panning)
        {
            pan=new Point(panStart.X+e.X-anchor.X,panStart.Y+e.Y-anchor.Y);
            LayoutImage(); Invalidate(stage); return;
        }
        if (pending!=null && input==null)
        {
            pending.MoveTo(ToImage(e.Location)); Invalidate(stage); return;
        }
        int next=Hit(e.Location);
        if (next!=hover) { hover=next; Invalidate(); }
        Cursor=next>=0?Cursors.Hand:picture.Contains(e.Location)&&stage.Contains(e.Location)?
            selected==Instrument.Text?Cursors.IBeam:Cursors.Cross:Cursors.Default;
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (moving) { moving=false; Capture=false; return; }
        if (panning && e.Button==MouseButtons.Middle) { panning=false; Capture=false; return; }
        if (pending==null || input!=null || e.Button!=MouseButtons.Left) return;
        Mark mark=pending; pending=null; Capture=false;
        mark.MoveTo(ToImage(e.Location));
        if (mark.Kind==Instrument.Number && !doc.View.Contains(mark.B)) { Invalidate(); return; }
        if (mark.Kind==Instrument.Number) mark.A=mark.B;
        doc.Commit(mark);
        if (mark.Kind==Instrument.Crop) Fit();
        Invalidate();
    }
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if (!Capture) moving=false;
        if (!Capture && input==null) { panning=false; pending=null; Invalidate(); }
        base.OnMouseCaptureChanged(e);
    }
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (pending!=null || !stage.Contains(e.Location)) return;
        var focus=ToImage(e.Location);
        zoom=Math.Max(1,Math.Min(12,zoom*(e.Delta>0?1.25f:.8f)));
        LayoutImage();
        pan.X+=e.X-picture.X-(int)((double)(focus.X-doc.View.X)*picture.Width/doc.View.Width);
        pan.Y+=e.Y-picture.Y-(int)((double)(focus.Y-doc.View.Y)*picture.Height/doc.View.Height);
        LayoutImage(); Invalidate();
    }
    void CancelEdit()
    {
        if (input!=null) FinishText(false);
        else { pending=null; panning=false; Capture=false; Invalidate(); }
    }
    protected override bool ProcessCmdKey(ref Message msg, Keys key)
    {
        if (key==Keys.Escape)
        {
            if (pending!=null || panning) CancelEdit(); else Close();
            return true;
        }
        if (input!=null)
        {
            if (key==Keys.Enter) { FinishText(true); return true; }
            if (key==(Keys.Shift|Keys.Enter)) { input.SelectedText=Environment.NewLine; return true; }
            if (key!=(Keys.Control|Keys.S)) return base.ProcessCmdKey(ref msg,key);
        }
        else if (pending!=null || panning) return true;
        if (key==(Keys.Control|Keys.Z)) ActionFor(UndoId);
        else if (key==(Keys.Control|Keys.Y) || key==(Keys.Control|Keys.Shift|Keys.Z)) ActionFor(RedoId);
        else if (key==(Keys.Control|Keys.C)) ActionFor(CopyId);
        else if (key==(Keys.Control|Keys.S) || key==Keys.Enter) ActionFor(SaveId);
        else if (key>=Keys.D1 && key<=Keys.D7) ActionFor((int)key-(int)Keys.D1);
        else if (key==Keys.D0) ActionFor(FitId);
        else return base.ProcessCmdKey(ref msg,key);
        return true;
    }
}
