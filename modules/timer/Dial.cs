using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

static class TimerDialGeometry
{
    internal const float Face=47, Inner=57, Outer=131, ActionInner=141, ActionOuter=195, Gap=3;
    internal static float Radius(PointF p) { return (float)Math.Sqrt(p.X*p.X+p.Y*p.Y); }

    internal static float Angle(PointF p)
    {
        float a=(float)(Math.Atan2(p.Y,p.X)*180/Math.PI);
        return (a+360)%360;
    }

    internal static float SectorBegin(int index,int count) { return -90+(index-.5f)*360/count; }

    internal static int Sector(PointF p,int count)
    {
        if(count==0)return -1;
        float offset=(Angle(p)-SectorBegin(0,count)+720)%360;
        return Math.Min(count-1,(int)(offset*count/360));
    }

    internal static int Action(PointF p,int index,int count)
    {
        if(index<0 || Sector(p,count)!=index || Radius(p)<ActionInner || Radius(p)>ActionOuter)return -1;
        float offset=(Angle(p)-SectorBegin(index,count)+720)%360;
        return offset<180f/count?0:1;
    }

    internal static PointF Polar(float r,float angle)
    {
        return new PointF(r*(float)Math.Cos(angle*Math.PI/180),r*(float)Math.Sin(angle*Math.PI/180));
    }
}

sealed class TimerDial : Control
{
    readonly Action<int> launch,edit;
    readonly Action openEditor;
    readonly PresetCountdown clock;
    IReadOnlyList<TimerPreset> items=new TimerPreset[0];
    int selected=-1,outer=-1;
    bool expanded,tracking,heldCenter,showActions;
    Font presetFont,actionFont,clockFont;

    internal TimerDial(PresetCountdown value,Action<int> start,Action<int> change,Action presets)
    {
        clock=value;launch=start;edit=change;openEditor=presets;
        SetStyle(ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|
            ControlStyles.UserPaint|ControlStyles.Selectable|ControlStyles.ResizeRedraw,true);
        TabStop=true;
        AccessibleName="Круговой таймер";
        AccessibleDescription="Enter открывает пресеты или запускает выбранный. Стрелки выбирают пресет, E открывает редактирование.";
        Cursor=Cursors.Hand;
    }

    internal void UpdatePresets(IReadOnlyList<TimerPreset> newItems)
    {
        items=newItems;
        if(selected>=items.Count)selected=items.Count-1;
        AccessibilityNotifyClients(AccessibleEvents.Reorder,-1);
        Invalidate();
    }

    internal void Collapse()
    {
        expanded=false;selected=outer=-1;tracking=showActions=false;
        if(Capture)Capture=false;
        AccessibilityNotifyClients(AccessibleEvents.Reorder,-1);
        Invalidate();
    }

    void Expand()
    {
        expanded=true;selected=outer=-1;
        AccessibilityNotifyClients(AccessibleEvents.Reorder,-1);
        Invalidate();
    }

    internal bool Expanded { get { return expanded; } }

    void Start(int index)
    {
        if(index>=0 && index<items.Count)launch(index);
        Collapse();
    }

    void Edit(int index)
    {
        if(index<0 || index>=items.Count) { openEditor();return; }
        Collapse();
        edit(index);
    }

    float DialScale { get { return Math.Max(.05f,Math.Min(Width,Height)/410f); } }
    PointF Here(Point p) { return new PointF((p.X-Width/2f)/DialScale,(p.Y-Height/2f)/DialScale); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if(e.Button!=MouseButtons.Left)return;
        Focus();
        PointF p=Here(e.Location);
        float radius=TimerDialGeometry.Radius(p);
        if(!expanded && radius>TimerDialGeometry.Face)return;
        bool already=expanded;
        if(!expanded)Expand();
        heldCenter=already && radius<=TimerDialGeometry.Face;
        tracking=true;showActions=false;
        Capture=true;
        Track(p);
    }

    void Track(PointF p)
    {
        float radius=TimerDialGeometry.Radius(p);
        if(items.Count==0)return;
        if(radius>=TimerDialGeometry.Inner && radius<=TimerDialGeometry.Outer)
        {
            selected=TimerDialGeometry.Sector(p,items.Count);
            outer=-1;
        }
        else if(tracking && selected>=0 && radius>=TimerDialGeometry.Outer+5 &&
            TimerDialGeometry.Sector(p,items.Count)==selected)
        {
            showActions=true;
            outer=TimerDialGeometry.Action(p,selected,items.Count);
        }
        else outer=-1;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if(expanded)Track(Here(e.Location));
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if(e.Button!=MouseButtons.Left || !tracking)return;
        PointF p=Here(e.Location);
        Track(p);
        int target=selected,action=outer;
        bool wasCenter=heldCenter;
        tracking=false;
        Capture=false;
        float radius=TimerDialGeometry.Radius(p);
        if(action==1)Edit(target);
        else if(action==0 || radius>=TimerDialGeometry.Inner && radius<=TimerDialGeometry.Outer && target>=0)
            Start(target);
        else if(radius>TimerDialGeometry.ActionOuter || wasCenter && radius<=TimerDialGeometry.Face)Collapse();
        else Invalidate();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if(!Capture && tracking) { tracking=false;outer=-1;Invalidate(); }
    }

    protected override bool IsInputKey(Keys key)
    {
        switch(key&Keys.KeyCode)
        {
            case Keys.Left:case Keys.Right:case Keys.Up:case Keys.Down:
            case Keys.Enter:case Keys.Escape:return true;
            default:return base.IsInputKey(key);
        }
    }

    internal bool HandleKey(Keys key)
    {
        switch(key)
        {
            case Keys.Left:case Keys.Up:
            case Keys.Right:case Keys.Down:
                if(!expanded)Expand();
                if(items.Count!=0)
                {
                    bool previous=key==Keys.Left || key==Keys.Up;
                    selected=selected<0?(previous?items.Count-1:0):(selected+(previous?items.Count-1:1))%items.Count;
                    AccessibilityNotifyClients(AccessibleEvents.Selection,selected+2);
                    Invalidate();
                }
                return true;
            case Keys.Enter:case Keys.Space:
                if(!expanded)Expand();
                else if(items.Count==0)openEditor();
                else if(selected>=0)Start(selected);
                else { selected=0;Invalidate(); }
                return true;
            case Keys.E:Edit(selected);return true;
            case Keys.Escape:
                if(!expanded)return false;
                Collapse();
                return true;
            default:
                if(expanded && key>=Keys.D1 && key<=Keys.D8 && (int)key-(int)Keys.D1<items.Count)
                { Start((int)key-(int)Keys.D1);return true; }
                return false;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if(e.Modifiers==Keys.None && HandleKey(e.KeyCode)) { e.Handled=true;e.SuppressKeyPress=true; }
        base.OnKeyDown(e);
    }

    static Color Canvas { get { return SystemInformation.HighContrast?SystemColors.Window:MediaStyle.Surface; } }
    static Color Field { get { return SystemInformation.HighContrast?SystemColors.Control:MediaStyle.Field; } }
    static Color Line { get { return SystemInformation.HighContrast?SystemColors.WindowText:MediaStyle.Edge; } }
    static Color Ink { get { return SystemInformation.HighContrast?SystemColors.WindowText:MediaStyle.Text; } }
    static Color Muted { get { return SystemInformation.HighContrast?SystemColors.WindowText:MediaStyle.Sub; } }
    static Color Accent { get { return SystemInformation.HighContrast?SystemColors.Highlight:MediaStyle.Accent; } }
    static Color SelectedText { get { return SystemInformation.HighContrast?SystemColors.HighlightText:MediaStyle.OnPrimary; } }

    void ClearFonts()
    {
        if(presetFont==null)return;
        presetFont.Dispose();actionFont.Dispose();clockFont.Dispose();
        presetFont=null;
    }

    protected override void OnFontChanged(EventArgs e) { ClearFonts();base.OnFontChanged(e);Invalidate(); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e);Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e);Invalidate(); }

    static RectangleF Circle(float r) { return new RectangleF(-r,-r,r*2,r*2); }

    static GraphicsPath Wedge(float inner,float outer,float start,float width)
    {
        var path=new GraphicsPath();
        path.AddArc(Circle(outer),start,width);
        path.AddArc(Circle(inner),start+width,-width);
        path.CloseFigure();
        return path;
    }

    static void Label(Graphics g,string value,Font face,Color color,PointF centre,float width)
    {
        using(var fill=new SolidBrush(color))
        using(var format=new StringFormat {
            Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center,
            Trimming=StringTrimming.EllipsisCharacter,FormatFlags=StringFormatFlags.NoWrap })
        {
            g.DrawString(value,face,fill,new RectangleF(centre.X-width/2,centre.Y-face.Height/2f,width,face.Height),format);
        }
    }

    void ArcAction(Graphics g,float start,float width,int action,string text)
    {
        using(var path=Wedge(TimerDialGeometry.ActionInner,TimerDialGeometry.ActionOuter,start+1,width-2))
        using(var fill=new SolidBrush(action==outer?Accent:Field))
        using(var edge=new Pen(action==outer?Accent:Line))
        {
            g.FillPath(fill,path);g.DrawPath(edge,path);
            Label(g,text,actionFont,action==outer?SelectedText:Ink,
                TimerDialGeometry.Polar(168,start+width/2),Math.Min(84,4.5f*width*.55f));
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g=e.Graphics;
        g.Clear(Canvas);
        g.SmoothingMode=SmoothingMode.AntiAlias;
        g.TranslateTransform(Width/2f,Height/2f);
        g.ScaleTransform(DialScale,DialScale);
        if(presetFont==null)
        {
            presetFont=AppTypeface.Create(15);
            actionFont=AppTypeface.Create(14);
            clockFont=AppTypeface.Create(23);
        }
        int count=items.Count;
        if(expanded && count>0)
        {
            float sweep=360f/count;
            for(int i=0;i<count;i++)
            {
                float start=TimerDialGeometry.SectorBegin(i,count);
                using(var path=Wedge(TimerDialGeometry.Inner,TimerDialGeometry.Outer,start+1.5f,sweep-3))
                using(var fill=new SolidBrush(i==selected?Accent:Field))
                using(var line=new Pen(i==selected?Accent:Line))
                {
                    g.FillPath(fill,path);g.DrawPath(line,path);
                    float angle=start+sweep/2;
                    var text=TimerDialGeometry.Polar(96,angle);
                    float width=count>=7?62:count>=5?82:104;
                    Color color=i==selected?SelectedText:Ink;
                    Label(g,items[i].Name,presetFont,color,new PointF(text.X,text.Y-8),width);
                    Label(g,TimerPreset.Duration(items[i].Seconds),actionFont,i==selected?color:Muted,
                        new PointF(text.X,text.Y+10),width);
                }
            }
            if(tracking && showActions && selected>=0)
            {
                float start=TimerDialGeometry.SectorBegin(selected,count);
                ArcAction(g,start,sweep/2,0,"Старт");
                ArcAction(g,start+sweep/2,sweep/2,1,"Правка");
            }
        }
        using(var fill=new SolidBrush(Field))g.FillEllipse(fill,Circle(TimerDialGeometry.Face));
        using(var edge=new Pen(Focused?Accent:Line,Focused?2:1))g.DrawEllipse(edge,Circle(TimerDialGeometry.Face));
        if(clock.Preset==null)
        {
            DrawClock(g);
            Label(g,expanded?"Свернуть":"Пресеты",actionFont,Ink,new PointF(0,23),78);
        }
        else
        {
            using(var progress=new Pen(Accent,3)){progress.StartCap=progress.EndCap=LineCap.Round;
                float arc=(float)(360*clock.Fraction);
                if(arc>0)g.DrawArc(progress,Circle(TimerDialGeometry.Face-4),-90,arc);
            }
            Label(g,TimerPreset.Duration(clock.SecondsLeft),clockFont,Ink,new PointF(0,-6),83);
            Label(g,expanded?"Свернуть":"Пресеты",actionFont,Muted,new PointF(0,18),79);
        }
    }

    void DrawClock(Graphics g)
    {
        using(var pen=new Pen(Accent,2))
        {
            pen.StartCap=pen.EndCap=LineCap.Round;
            g.DrawEllipse(pen,-13,-22,26,26);
            g.DrawLines(pen,new[]{new Point(0,-17),new Point(0,-9),new Point(6,-6)});
        }
    }

    protected override AccessibleObject CreateAccessibilityInstance() { return new DialAccess(this); }
    sealed class DialAccess : ControlAccessibleObject
    {
        readonly TimerDial dial;
        internal DialAccess(TimerDial owner):base(owner){dial=owner;}
        public override AccessibleRole Role { get { return AccessibleRole.Grouping; } }
        public override int GetChildCount() { return dial.expanded?dial.items.Count+1:1; }
        public override AccessibleObject GetChild(int index)
        {
            return index>=0 && index<GetChildCount()?new Slot(this,dial,index-1):null;
        }
    }

    sealed class Slot : AccessibleObject
    {
        readonly DialAccess parent;
        readonly TimerDial dial;
        readonly int index;
        internal Slot(DialAccess root,TimerDial target,int item){parent=root;dial=target;index=item;}
        public override AccessibleObject Parent { get { return parent; } }
        public override string Name
        {
            get {
                if(index<0)return dial.expanded?"Свернуть пресеты":"Показать пресеты";
                return index<dial.items.Count?dial.items[index].ToString():"";
            }
        }
        public override string DefaultAction { get { return index<0?"Переключить":"Запустить"; } }
        public override AccessibleRole Role { get { return AccessibleRole.PushButton; } }
        public override AccessibleStates State
        {
            get { return AccessibleStates.Focusable|(index>=0 && index==dial.selected?AccessibleStates.Selected:AccessibleStates.None); }
        }
        public override Rectangle Bounds
        {
            get {
                if(index>=dial.items.Count)return Rectangle.Empty;
                PointF p=index<0?PointF.Empty:TimerDialGeometry.Polar(96,
                    TimerDialGeometry.SectorBegin(index,dial.items.Count)+180f/dial.items.Count);
                float r=(index<0?TimerDialGeometry.Face:24)*dial.DialScale;
                int x=(int)(dial.Width/2f+p.X*dial.DialScale);
                int y=(int)(dial.Height/2f+p.Y*dial.DialScale);
                return dial.RectangleToScreen(new Rectangle(x-(int)r,y-(int)r,(int)(2*r),(int)(2*r)));
            }
        }
        public override void DoDefaultAction()
        {
            if(index<0) { if(dial.expanded)dial.Collapse();else dial.Expand(); }
            else dial.Start(index);
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if(disposing)ClearFonts();
    }
}
