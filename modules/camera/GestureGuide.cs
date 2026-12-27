using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

// Show the hard-to-distinguish finger positions even while the camera is off.
sealed class GesturePairGuide : Control
{
    internal GesturePairGuide(int width)
    {
        DoubleBuffered=true;
        ResizeRedraw=true;
        TabStop=false;
        AccessibleRole=AccessibleRole.Graphic;
        AccessibleName="Тшш и коза";
        AccessibleDescription="Палец вертикально у губ. Для знака козы выпрямите указательный палец и мизинец.";
        Size=new Size(width,97);
        Margin=new Padding(3,0,5,9);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        if(Width<100 || Height<45)return;
        var g=e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode=SmoothingMode.AntiAlias;
        int d=Height;
        MediaStyle.Pill(g,new Rectangle(1,1,Width-3,d-3),Math.Max(4,d/7),MediaStyle.Field,MediaStyle.Edge);
        using(var divider=new Pen(MediaStyle.Edge,Math.Max(1f,d/85f)))
            g.DrawLine(divider,Width/2,d/6,Width/2,d-d/6);
        for(int i=0;i<2;i++)
        {
            int left=i*Width/2,w=Width/2,side=Math.Min(w/2,d*42/97);
            GestureSymbol.Draw(g,i==0?Pose.Shush:Pose.Horns,
                new Rectangle(left+(w-side)/2,d/12,side,side),MediaStyle.Accent);
            int top=d*54/97;
            var text=new Rectangle(left+4,top,w-8,d-top-3);
            TextRenderer.DrawText(g,i==0?"Палец у губ\nвертикально":"Указательный\nи мизинец",Font,
                text,MediaStyle.Text,TextFormatFlags.HorizontalCenter|TextFormatFlags.NoPrefix|TextFormatFlags.EndEllipsis);
        }
    }
}

// A demonstration only. Live recognition feedback is drawn on the preview.
// Never start the camera or the gesture recognizer to display this guide.
sealed class GestureGuide : Control
{
    const int Step=440,Period=3*Step+1120;
    readonly Stopwatch clock=new Stopwatch();
    readonly Timer timer=new Timer{Interval=33};
    Control viewport;
    Form owner;
    bool animate;
    internal bool Animating { get{return timer.Enabled;} }

    [DllImport("user32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern bool SystemParametersInfoW(uint action,uint unused,out int enabled,uint flags);

    internal GestureGuide(int width)
    {
        DoubleBuffered=true;
        ResizeRedraw=true;
        TabStop=false;
        AccessibleRole=AccessibleRole.Graphic;
        AccessibleName="Пример взмаха ладонью";
        AccessibleDescription="Проведите открытой ладонью влево, вправо и ещё раз влево.";
        Size=new Size(width,78);
        Margin=new Padding(3,0,5,9);
        timer.Tick+=delegate{
            if(!Exposed())Stop();
            else Invalidate();
        };
    }

    bool Exposed()
    {
        if(!animate || !Visible || !IsHandleCreated || IsDisposed || owner==null ||
           !owner.Visible || Form.ActiveForm!=owner || owner.WindowState==FormWindowState.Minimized)return false;
        Rectangle r=ClientRectangle;
        for(Control c=this;c!=owner;c=c.Parent)
        {
            if(c.Parent==null)return false;
            r.Offset(c.Location);
            r.Intersect(c.Parent.ClientRectangle);
            if(r.Width<Width/2 || r.Height<Height/2)return false;
        }
        return SystemInformation.VirtualScreen.IntersectsWith(owner.RectangleToScreen(r));
    }

    void Stop()
    {
        timer.Stop();
        clock.Reset();
    }
    void Pause(object sender,EventArgs e)
    {
        if(!clock.IsRunning)return;
        Stop();
        if(IsHandleCreated && !IsDisposed && Visible)Invalidate();
    }
    void RefreshMotion(object sender,EventArgs e)
    {
        if(!Exposed()){Stop();return;}
        if(!clock.IsRunning){clock.Restart();timer.Start();Invalidate();}
    }
    void PreferenceChanged(object sender,UserPreferenceChangedEventArgs e)
    {
        if(IsDisposed || !IsHandleCreated)return;
        if(InvokeRequired)
        {
            try {BeginInvoke((Action)ReadPreferences);}
            catch(InvalidOperationException){if(IsHandleCreated && !IsDisposed)throw;}
        }
        else ReadPreferences();
    }
    void ReadPreferences()
    {
        if(IsDisposed || !IsHandleCreated)return;
        int value;
        animate=Environment.OSVersion.Platform==PlatformID.Win32NT && !SystemInformation.HighContrast &&
            SystemParametersInfoW(0x1042,0,out value,0) && value!=0; // SPI_GETCLIENTAREAANIMATION
        RefreshMotion(null,EventArgs.Empty);
        Invalidate();
    }
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        owner=FindForm();
        if(owner!=null)
        {
            owner.Resize+=RefreshMotion;
            owner.LocationChanged+=RefreshMotion;
            owner.VisibleChanged+=RefreshMotion;
            owner.Activated+=RefreshMotion;
            owner.Deactivate+=Pause;
        }
        for(Control p=Parent;p!=null;p=p.Parent)
        {
            var page=p as MediaPage;
            if(page==null)continue;
            viewport=page.Body;
            viewport.LocationChanged+=RefreshMotion;
            break;
        }
        if(Environment.OSVersion.Platform==PlatformID.Win32NT)
            SystemEvents.UserPreferenceChanged+=PreferenceChanged;
        ReadPreferences();
    }
    protected override void OnHandleDestroyed(EventArgs e)
    {
        Stop();
        if(owner!=null)
        {
            owner.Resize-=RefreshMotion;
            owner.LocationChanged-=RefreshMotion;
            owner.VisibleChanged-=RefreshMotion;
            owner.Activated-=RefreshMotion;
            owner.Deactivate-=Pause;
            owner=null;
        }
        if(viewport!=null){viewport.LocationChanged-=RefreshMotion;viewport=null;}
        if(Environment.OSVersion.Platform==PlatformID.Win32NT)
            SystemEvents.UserPreferenceChanged-=PreferenceChanged;
        base.OnHandleDestroyed(e);
    }
    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if(IsHandleCreated)RefreshMotion(this,e);
    }
    protected override void Dispose(bool disposing)
    {
        if(disposing)Stop();
        base.Dispose(disposing);
        if(disposing)timer.Dispose();
    }

    internal static int Motion(long milliseconds,out float position,out float progress)
    {
        int now=(int)(milliseconds%Period);
        if(now>=3*Step){position=0;progress=1;return 3;}
        int phase=now/Step;
        progress=(now%Step)/(float)Step;
        float ease=progress*progress*(3-2*progress);
        position=phase==1?ease:1-ease;
        return phase;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if(Width<60 || Height<18)return;
        if(!clock.IsRunning && animate)RefreshMotion(this,e);
        var g=e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode=SmoothingMode.AntiAlias;
        int d=Height;
        float unit=d/78f;
        MediaStyle.Pill(g,new Rectangle(1,1,Width-3,d-3),Math.Max(4,d/6),MediaStyle.Field,MediaStyle.Edge);
        float pos=.5f,progress=0;
        int phase=clock.IsRunning?Motion(clock.ElapsedMilliseconds,out pos,out progress):-1;
        int start=Width/6,end=Width-start,center=(int)(start+(end-start)*pos);
        int size=(int)(31*unit),line=(int)(23*unit),dot=Math.Max(4,(int)(6*unit));
        using(var path=new Pen(MediaStyle.Edge,Math.Max(1f,1.4f*unit)))
        using(var arrow=new Pen(MediaStyle.Accent,Math.Max(1f,1.8f*unit)))
        using(var brush=new SolidBrush(MediaStyle.Field))
        {
            arrow.StartCap=arrow.EndCap=LineCap.Round;
            g.DrawLine(path,start,line,end,line);
            for(int index=0;index<2;index++)
            {
                int x=index==0?start:end;
                g.FillEllipse(brush,x-dot/2,line-dot/2,dot,dot);
                g.DrawEllipse(path,x-dot/2,line-dot/2,dot,dot);
            }
            int pad=(int)(3*unit);
            g.FillRectangle(brush,center-size/2-pad,line-size/2,size+2*pad,size);
            GestureSymbol.Draw(g,Pose.Wave,new Rectangle(center-size/2,line-size/2,size,size),MediaStyle.Accent);
            for(int i=0;i<3;i++)
            {
                int left=i*Width/3,right=(i+1)*Width/3;
                int mid=(left+right)/2;
                float y=54*unit;
                int symbol=(int)(16*unit),gap=(int)(9*unit);
                int text=Math.Min(right-left-symbol-3*gap,(int)(59*unit));
                int x=mid-(text+symbol+gap)/2;
                bool active=phase==i || phase<0;
                arrow.Color=active?MediaStyle.Accent:MediaStyle.Sub;
                float tip=i==1?x+symbol:x,tail=i==1?x:x+symbol,back=(i==1?-5:5)*unit;
                g.DrawLine(arrow,tail,y,tip,y);
                g.DrawLine(arrow,tip,y,tip+back,y-4*unit);
                g.DrawLine(arrow,tip,y,tip+back,y+4*unit);
                var rect=new Rectangle(x+symbol+gap,(int)y-Font.Height/2,text,Font.Height+1);
                MediaStyle.Draw(g,i==1?"Вправо":"Влево",Font,rect,active?MediaStyle.Text:MediaStyle.Sub);
                float travelled=phase>i?1:phase==i?progress:0;
                if(travelled>0)
                {
                    float a=left+14*unit,b=right-14*unit;
                    arrow.Color=MediaStyle.Accent;
                    g.DrawLine(arrow,a,69*unit,a+(b-a)*travelled,69*unit);
                }
            }
        }
    }
}
