using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

// A frame in the edited result need not have the same timestamp as its
// source. At 50% the same source frame occurs twice. Reordered parts also
// make a global binary search invalid. Search only within monotonic spans.
sealed class StudioOrder
{
    readonly int[] frames;
    readonly int[] starts;
    internal int Length {get{return frames.Length;}}
    internal int Parts {get{return starts.Length;}}
    internal int Start(int part){return starts[part];}
    internal StudioOrder(Edition edit,int[] timeline)
    {
        if(timeline==null || timeline.Length==0)throw new ArgumentException("Нет кадров для воспроизведения.");
        frames=timeline;
        var breaks=new HashSet<int>();
        foreach(var cut in edit.Cuts)breaks.Add(cut.Last);
        foreach(var part in edit.Parts)breaks.Add(part.First);
        var list=new List<int>{0};
        for(int i=1;i<frames.Length;i++)
            if(frames[i]<frames[i-1] || (frames[i]!=frames[i-1] && breaks.Contains(frames[i])))list.Add(i);
        starts=list.ToArray();
    }
    internal int IndexOfSource(int frame)
    {
        int nearest=-1;
        for(int i=0;i<starts.Length;i++)
        {
            int lo=starts[i],hi=(i+1==starts.Length?frames.Length:starts[i+1])-1;
            if(frames[hi]<frame)continue;
            while(lo<hi)
            {
                int mid=lo+(hi-lo)/2;
                if(frames[mid]<frame)lo=mid+1;else hi=mid;
            }
            if(frames[lo]==frame)return lo;
            if(nearest<0 || frames[lo]<frames[nearest])nearest=lo;
        }
        return nearest<0?Length-1:nearest;
    }
    internal int Jump(int at,int command)
    {
        if(command==-2)
        {
            for(int i=starts.Length-1;i>=0;i--)if(starts[i]<at)return starts[i];
            return 0;
        }
        if(command==2)
        {
            foreach(int start in starts)if(start>at)return start;
            return Length-1;
        }
        return Math.Max(0,Math.Min(Length-1,at+command));
    }
}

// This short, read-only strip represents the actual export order. Source
// handles and annotation edits remain on the existing timeline above it.
sealed class StudioResult : Control
{
    sealed class Step : MediaButton
    {
        readonly int move;
        internal Step(int command,string label,Action jump):base(label,34,jump)
        {
            move=command;
            AccessibleName=label;
        }
        protected override void DrawContent(Graphics g,Color color)
        {
            int d=Math.Sign(move),x=Width/2,y=Height/2,r=Math.Max(4,Height/6);
            bool edge=Math.Abs(move)>1;
            int center=edge?x-d:x+d;
            using(var pen=new Pen(color,Math.Max(1.6f,Height/16f)))
            {
                pen.StartCap=pen.EndCap=LineCap.Round;
                pen.LineJoin=LineJoin.Round;
                g.DrawLines(pen,new[]{new Point(center-d*r/2,y-r),new Point(center+d*r/2,y),
                    new Point(center-d*r/2,y+r)});
                if(edge)g.DrawLine(pen,x+d*(r+1),y-r,x+d*(r+1),y+r);
            }
        }
    }

    readonly Step[] steps=new Step[4];
    StudioOrder order;
    int position,rate;
    bool retained,missingBefore;
    internal Action<int> Seek;
    internal int Current {get{return position;}}
    internal StudioResult(ToolTip hint)
    {
        Dock=DockStyle.Bottom;
        Height=41;
        AccessibleName="Шкала итогового видео";
        AccessibleRole=AccessibleRole.Slider;
        Cursor=Cursors.Hand;
        TabStop=true;
        DoubleBuffered=true;
        ResizeRedraw=true;
        string[] labels={"Предыдущая граница фрагмента","Предыдущий кадр","Следующий кадр","Следующая граница фрагмента"};
        int[] commands={-2,-1,1,2};
        for(int i=0;i<steps.Length;i++)
        {
            int command=commands[i];
            steps[i]=new Step(command,labels[i],()=>Jump(command));
            hint.SetToolTip(steps[i],labels[i]+(Math.Abs(command)==2?" · Ctrl + ":" · Alt + ")+(command<0?"←":"→"));
            Controls.Add(steps[i]);
        }
        hint.SetToolTip(this,"Итоговое время с учётом вырезанных и переставленных фрагментов, замедления и ускорения.");
    }
    int Buttons {get{return Math.Max(20,Height-3);}}
    int TextWidth {get{return Height*5;}}
    int Start {get{return Height*2;}}
    int End {get{return Math.Max(Start+1,Width-4*Buttons-TextWidth);}}
    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if(steps==null)return;
        for(int i=0;i<steps.Length;i++)
            if(steps[i]!=null)steps[i].Bounds=new Rectangle(Width-(4-i)*Buttons,4,Buttons-3,Math.Max(16,Height-8));
    }
    internal void SetPlan(StudioOrder value,int fps)
    {
        order=value;rate=fps;
        SetPosition(Math.Min(position,order.Length-1),true);
        Invalidate();
    }
    internal void SetPosition(int index,bool exact,bool before=true)
    {
        if(order==null)return;
        position=Math.Max(0,Math.Min(order.Length-1,index));
        retained=exact;missingBefore=!exact && before;
        AccessibleDescription=exact?"Кадр "+(position+1)+" из "+order.Length:"Этого кадра нет в итоговом видео.";
        for(int i=0;i<steps.Length;i++)steps[i].Enabled=i<2?position>0:position+1<order.Length;
        if(!retained)steps[missingBefore?2:1].Enabled=true;
        Invalidate();
    }
    internal void Jump(int command)
    {
        if(order==null || Seek==null)return;
        // When the user clicks inside a cut or a skipped fast-motion frame,
        // the cursor is between output frames. Do not skip its nearest edge.
        bool edge=!retained && (missingBefore?command==1:command==-1);
        Seek(edge?position:order.Jump(position,command));
    }
    int At(int frame)
    {
        return Start+(int)((long)(End-Start)*frame/Math.Max(1,order.Length-1));
    }
    void Scrub(int x)
    {
        int offset=Math.Max(0,Math.Min(End-Start,x-Start));
        if(Seek!=null)Seek((int)Math.Round(offset*(double)(order.Length-1)/(End-Start)));
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if(order==null || e.Button!=MouseButtons.Left || e.X<Start-6 || e.X>End+6)return;
        Focus();Capture=true;Scrub(e.X);
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if(Capture && order!=null)Scrub(e.X);
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        Capture=false;
        base.OnMouseUp(e);
    }
    protected override bool ProcessCmdKey(ref Message msg,Keys key)
    {
        if(order!=null && Seek!=null)
        {
            if(key==Keys.Left || key==Keys.Right){Jump(key==Keys.Left?-1:1);return true;}
            if(key==Keys.Home || key==Keys.End){Seek(key==Keys.Home?0:order.Length-1);return true;}
        }
        return base.ProcessCmdKey(ref msg,key);
    }
    string Stamp(int i)
    {
        return TimeSpan.FromSeconds(i/(double)rate).ToString(order.Length>=3600*rate?@"hh\:mm\:ss\.ff":@"mm\:ss\.ff");
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g=e.Graphics;
        g.Clear(BackColor);
        if(order==null||Height<15)return;
        g.SmoothingMode=SmoothingMode.AntiAlias;
        MediaStyle.Draw(g,"Итог",Font,new Rectangle(3,0,Start-6,Height),MediaStyle.Text);
        int h=Math.Max(8,Height/3),y=(Height-h)/2,head=At(position);
        MediaStyle.Pill(g,new Rectangle(Start,y,End-Start,h),h/2,MediaStyle.Field,MediaStyle.Edge);
        if(retained && head>Start+2)
            MediaStyle.Pill(g,new Rectangle(Start,y,head-Start,h),Math.Min(h/2,(head-Start)/2),MediaStyle.Primary,MediaStyle.Primary);
        using(var line=new Pen(MediaStyle.Text,Math.Max(1,Height/25f)))
        {
            int last=Start;
            for(int i=1;i<order.Parts;i++)
            {
                int x=At(order.Start(i));
                if(x-last<3)continue;
                g.DrawLine(line,x,y-1,x,y+h+1);
                last=x;
            }
            if(retained)
            {
                using(var brush=new SolidBrush(MediaStyle.Text))g.FillEllipse(brush,head-h/2,Height/2-h/2,h,h);
            }
            else g.DrawEllipse(line,head-h/2,Height/2-h/2,h,h);
        }
        string text=retained ? Stamp(position)+" / "+Stamp(order.Length) : "Кадр вне монтажа";
        MediaStyle.Draw(g,text,Font,new Rectangle(End+6,0,TextWidth-10,Height),MediaStyle.Text,
            TextFormatFlags.HorizontalCenter);
        if(Focused && ShowFocusCues)ControlPaint.DrawFocusRectangle(g,new Rectangle(1,1,End+6,Height-2));
    }
}
