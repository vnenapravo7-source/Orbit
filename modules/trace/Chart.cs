using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

// A captured trace can contain 120,000 frames. Draw one maximum per pixel
// column so a one-frame stall cannot disappear when the view is zoomed out.
sealed class TraceChart : Control
{
    internal Action<string> Describe;
    internal Action<long> Inspect;
    internal Action Zoomed;
    Recording.Frame[] frames=new Recording.Frame[0];
    TraceSeries data;
    int first,last,anchor=-1,hover=-1;
    double limit;
    internal TraceChart()
    {
        DoubleBuffered=true;
        SetStyle(ControlStyles.ResizeRedraw,true);
        Cursor=Cursors.Cross;
        AccessibleName="Время кадров";
        AccessibleRole=AccessibleRole.Chart;
        Dock=DockStyle.Fill;
    }
    internal bool IsZoomed { get { return first!=0 || last!=frames.Length-1; } }
    internal void Fill(TraceSeries series,Recording.Frame[] sample,double threshold)
    {
        data=series; frames=sample; limit=threshold;
        ResetRange();
    }
    internal void ResetRange()
    {
        first=0; last=frames.Length-1; anchor=hover=-1; Capture=false;
        if(Describe!=null)Describe(null);
        if(Zoomed!=null)Zoomed();
        Invalidate();
    }
    int Offset { get { return Font.Height*4; } }
    int RightEdge { get { return Math.Max(Offset+1,ClientSize.Width-10); } }
    int Index(int x)
    {
        if(last<first)return -1;
        int width=RightEdge-Offset,n=last-first+1;
        if(n<=width)return Math.Min(last,Math.Max(first,first+(int)((long)(x-Offset)*n/width)));
        int i=Math.Max(0,Math.Min(width-1,x-Offset));
        int a=first+(int)((long)i*n/width),b=first+(int)((long)(i+1)*n/width);
        int peak=a;
        for(int j=a+1;j<b;j++)if(frames[j].Ms>frames[peak].Ms)peak=j;
        return peak;
    }
    float X(int index)
    {
        return Offset+(RightEdge-Offset)*(index-first+.5f)/(last-first+1);
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if(e.Button==MouseButtons.Right){ResetRange();return;}
        if(e.Button==MouseButtons.Left && frames.Length!=0)
        {
            anchor=hover=Index(e.X);
            Capture=true;
        }
    }
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if(!Capture && anchor>=0){anchor=-1;Invalidate();}
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if(anchor<0)return;
        int a=anchor,b=Index(e.X);
        anchor=-1;
        Capture=false;
        if(b<0)return;
        if(Math.Abs(a-b)<2){if(Inspect!=null)Inspect(frames[b].Row);return;}
        first=Math.Min(a,b);last=Math.Max(a,b);
        hover=-1;
        if(Describe!=null)Describe(null);
        if(Zoomed!=null)Zoomed();
        Invalidate();
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int i=Index(e.X);
        if(i==hover || i<0)return;
        hover=i;
        var sample=frames[i];
        if(Describe!=null)Describe((data!=null && data.IsBundle?"Событие "+sample.Row:sample.Location)+
            "   ·   "+sample.Ms.ToString("F2")+" мс"+
            (sample.Ms>0 && data!=null && !data.IsBundle ? "   ·   "+(1000/sample.Ms).ToString("F1")+" FPS":"")+
            (Marked(sample)?"   ·   событие":""));
        Invalidate();
    }
    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if(anchor>=0)return;
        hover=-1;
        if(Describe!=null)Describe(null);
        Invalidate();
    }
    bool Marked(Recording.Frame sample)
    {
        if(data==null && sample.Pacing)return sample.Trigger || sample.Stall || sample.Spike;
        return data!=null && !data.IsBundle ? data.Marked.Contains(sample.Row) : limit>0 && sample.Ms>limit;
    }
    internal static int[] Maxima(Recording.Frame[] values,int start,int end,int width)
    {
        if(start<0 || end<start || end>=values.Length || width<1)return new int[0];
        int count=end-start+1;
        var buckets=new int[Math.Min(count,width)];
        for(int i=0;i<buckets.Length;i++)
        {
            int a=start+(int)((long)i*count/buckets.Length),b=start+(int)((long)(i+1)*count/buckets.Length);
            int peak=a;
            for(int j=a+1;j<b;j++)if(values[j].Ms>values[peak].Ms)peak=j;
            buckets[i]=peak;
        }
        return buckets;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g=e.Graphics;
        g.Clear(BackColor);
        if(frames.Length==0 || Height<36 || Width<120)
        {
            MediaStyle.Draw(g,"Нет интервалов для графика",Font,ClientRectangle,MediaStyle.Sub,TextFormatFlags.HorizontalCenter);
            return;
        }
        int w=RightEdge-Offset,top=Font.Height/2+2,bottom=Height-top;
        if(bottom<top)return;
        int[] columns=Maxima(frames,first,last,w);
        double max=Math.Max(1,Math.Max(limit*1.14,columns.Max(i=>frames[i].Ms)*1.06));
        Func<double,float> y=t=>(float)(bottom-(bottom-top)*t/max);
        using(var line=new Pen(MediaStyle.Edge))
        using(var guide=new Pen(MediaStyle.Text))
        using(var normal=new SolidBrush(MediaStyle.Dark?Color.FromArgb(85,184,177):Color.FromArgb(14,126,126)))
        using(var spike=new SolidBrush(MediaStyle.Accent))
        using(var selection=new SolidBrush(Color.FromArgb(45,MediaStyle.Accent)))
        {
            var labels=Height<Font.Height*5?new double[]{0,max}:new double[]{0,max*.5,max};
            foreach(double value in labels)
            {
                float sy=y(value);
                g.DrawLine(line,Offset,sy,RightEdge,sy);
                string unit=value>=1000?(value/1000).ToString("0.#")+" с":value.ToString("0.#")+" мс";
                MediaStyle.Draw(g,unit,Font,new Rectangle(0,(int)sy-Font.Height/2,Offset-3,Font.Height+1),MediaStyle.Sub);
            }
            float step=w/(float)columns.Length;
            for(int i=0;i<columns.Length;i++)
            {
                var sample=frames[columns[i]];
                float center=Offset+step*(i+.5f),thickness=Math.Min(22,Math.Max(1,step-.4f));
                float h=Math.Max(1,bottom-y(sample.Ms));
                g.FillRectangle(Marked(sample)?spike:normal,center-thickness/2,bottom-h,thickness,h);
            }
            if(limit>0)
            {
                guide.DashStyle=DashStyle.Dash;
                g.DrawLine(guide,Offset,y(limit),RightEdge,y(limit));
                guide.DashStyle=DashStyle.Solid;
            }
            if(hover>=first && hover<=last)
            {
                float x=X(hover);
                if(anchor>=0)g.FillRectangle(selection,Math.Min(x,X(anchor)),top,Math.Abs(x-X(anchor)),bottom-top);
                g.DrawLine(guide,x,top,x,bottom);
            }
        }
    }
}

sealed class TraceStats : Control
{
    TraceSeries current;
    internal TraceSeries Data { set { current=value; Invalidate(); } }
    internal TraceStats() { DoubleBuffered=true;Height=70;Dock=DockStyle.Top;SetStyle(ControlStyles.ResizeRedraw,true); }
    static string Rate(double value){return value<=0?"—":value.ToString("F1");}
    protected override void OnPaint(PaintEventArgs e)
    {
        if(current==null)return;
        string[] labels={"Средний FPS","1% Low","0,1% Low","Пик, мс",current.IsBundle?"События":"Скачки"};
        string[] values={Rate(current.Average),Rate(current.Low),Rate(current.Low01),Rate(current.Worst),current.SpikeCount.ToString("N0")};
        var g=e.Graphics;g.SmoothingMode=SmoothingMode.AntiAlias;
        int w=Width/labels.Length;
        using(var number=new Font(Font.FontFamily,Font.Size*1.3f,FontStyle.Bold,Font.Unit))
        for(int i=0;i<labels.Length;i++)
        {
            var card=new Rectangle(w*i+2,3,w-7,Height-7);
            MediaStyle.Pill(g,card,12,MediaStyle.Field,MediaStyle.Field);
            MediaStyle.Draw(g,labels[i],Font,new Rectangle(card.Left+12,card.Top+3,card.Width-20,card.Height*2/5),MediaStyle.Sub);
            MediaStyle.Draw(g,values[i],number,new Rectangle(card.Left+12,card.Top+card.Height*2/5,card.Width-20,card.Height/2),
                i==4?MediaStyle.Accent:MediaStyle.Text);
        }
    }
}

// Shared by the incident list and the wrapped evidence text in its detail view.
// Keep the scrollbar visible in both themes and render only the current page.
sealed class TraceScroll : Control
{
    const TextFormatFlags Wrap=TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix|TextFormatFlags.WordBreak|
        TextFormatFlags.TextBoxControl;
    int offset,chosen=-1,drag=-1;
    readonly string text;
    TraceSeries.Event[] items=new TraceSeries.Event[0];
    internal Action<int,Graphics,Rectangle,bool> PaintRow;
    internal Action Changed;
    int unit,extent;
    int Step { get {return text==null?Math.Max(30,Font.Height*2):Math.Max(15,Font.Height);} }
    int WidthOfRail { get {return Math.Max(12,Font.Height);} }
    int MaxOffset { get {return Math.Max(0,extent-Height);} }
    internal TraceSeries.Event SelectedItem { get {return chosen>=0 && chosen<items.Length?items[chosen]:null;} }
    internal int SelectedIndex
    {
        get {return chosen;}
        set
        {
            chosen=items.Length==0?-1:Math.Max(0,Math.Min(items.Length-1,value));
            if(chosen>=0)
            {
                if(chosen*Step<offset)Scroll(chosen*Step);
                else if((chosen+1)*Step>offset+Height)Scroll((chosen+1)*Step-Height);
            }
            AccessibleDescription=SelectedItem==null?"":SelectedItem.ToString();
            if(Changed!=null)Changed();
            Invalidate();
        }
    }
    internal TraceScroll(string description=null)
    {
        text=description;
        BackColor=MediaStyle.Field;
        Dock=DockStyle.Fill;
        DoubleBuffered=true;
        SetStyle(ControlStyles.Selectable|ControlStyles.ResizeRedraw|ControlStyles.StandardDoubleClick,true);
        TabStop=true;
        AccessibleRole=text==null?AccessibleRole.List:AccessibleRole.StaticText;
        AccessibleName=text==null?"События":"Сведения";
        if(text!=null)AccessibleDescription=text;
    }
    internal void Set(TraceSeries.Event[] next)
    {
        var old=SelectedItem;
        items=next;
        chosen=old==null?-1:Array.FindIndex(items,i=>i.Row==old.Row);
        LayoutContent();
        if(chosen<0)SelectedIndex=0;
        else Invalidate();
    }
    protected override void OnFontChanged(EventArgs e){base.OnFontChanged(e);LayoutContent();}
    protected override void OnSizeChanged(EventArgs e){base.OnSizeChanged(e);LayoutContent();}
    void LayoutContent()
    {
        if(items==null)return;
        unit=Step;
        extent=text==null?items.Length*unit:24+
            TextRenderer.MeasureText(text,Font,new Size(Math.Max(10,Width-WidthOfRail-22),Int32.MaxValue),Wrap).Height;
        Scroll(offset);
    }
    void Scroll(int y){offset=Math.Max(0,Math.Min(MaxOffset,y));Invalidate();}
    Rectangle Thumb
    {
        get
        {
            int h=Math.Min(Height,Math.Max(30,(int)((long)Height*Height/Math.Max(extent,1))));
            int y=(int)((long)(Height-h)*offset/Math.Max(MaxOffset,1));
            return new Rectangle(Width-WidthOfRail+3,y+1,WidthOfRail-6,Math.Max(1,h-2));
        }
    }
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        Scroll(offset-Math.Sign(e.Delta)*Step*3);
        base.OnMouseWheel(e);
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if(e.Button!=MouseButtons.Left)return;
        Focus();
        if(e.X>=Width-WidthOfRail && MaxOffset>0)
        {
            var knob=Thumb;
            if(e.Y>=knob.Top && e.Y<=knob.Bottom){drag=e.Y-knob.Top;Capture=true;}
            else Scroll(offset+(e.Y<knob.Y?-Height:Height));
            return;
        }
        if(text==null && e.Y+offset<extent)SelectedIndex=(e.Y+offset)/Step;
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if(drag>=0)Scroll((int)((long)(e.Y-drag)*MaxOffset/Math.Max(1,Height-Thumb.Height-2)));
    }
    protected override void OnMouseUp(MouseEventArgs e){drag=-1;Capture=false;base.OnMouseUp(e);}
    protected override void OnMouseCaptureChanged(EventArgs e){if(!Capture)drag=-1;base.OnMouseCaptureChanged(e);}
    protected override bool IsInputKey(Keys key)
    {
        var code=key&Keys.KeyCode;
        return code==Keys.Up || code==Keys.Down || code==Keys.Home || code==Keys.End || code==Keys.PageUp ||
            code==Keys.PageDown || base.IsInputKey(key);
    }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        int delta=0;
        if(e.KeyCode==Keys.Down)delta=1;
        else if(e.KeyCode==Keys.Up)delta=-1;
        else if(e.KeyCode==Keys.PageUp)delta=-Math.Max(1,Height/Step);
        else if(e.KeyCode==Keys.PageDown)delta=Math.Max(1,Height/Step);
        else if(e.KeyCode==Keys.Home)delta=-extent/Step-1;
        else if(e.KeyCode==Keys.End)delta=extent/Step+1;
        else return;
        if(text==null)SelectedIndex=chosen+delta;
        else Scroll(offset+delta*Step);
        e.SuppressKeyPress=true;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g=e.Graphics;
        g.Clear(MediaStyle.Field);
        if(unit==0)LayoutContent();
        if(text!=null)
        {
            var r=new Rectangle(11,10-offset,Math.Max(10,Width-WidthOfRail-22),Math.Max(1,extent-18));
            TextRenderer.DrawText(g,text,Font,r,MediaStyle.Text,Wrap);
        }
        else if(PaintRow!=null)
        {
            for(int i=offset/unit;i<items.Length && i*unit<offset+Height;i++)
            {
                var rect=new Rectangle(0,i*unit-offset,Width-WidthOfRail,unit);
                PaintRow(i,g,rect,i==chosen);
            }
        }
        if(MaxOffset>0)
        {
            g.SmoothingMode=SmoothingMode.AntiAlias;
            var bounds=Thumb;
            MediaStyle.Pill(g,new Rectangle(bounds.X,1,bounds.Width,Height-2),bounds.Width/2,MediaStyle.Edge,MediaStyle.Edge);
            Color color=drag>=0?MediaStyle.Accent:MediaStyle.Sub;
            MediaStyle.Pill(g,bounds,bounds.Width/2,color,color);
        }
        if(Focused && ShowFocusCues)
            using(var mark=new Pen(MediaStyle.Accent,2))g.DrawLine(mark,1,1,1,Height-1);
    }
}
