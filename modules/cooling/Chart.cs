using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

sealed class FanChart : Control
{
    internal event Action<bool> Edited;
    internal FanCurve Graph { get; private set; }
    internal int Index { get; private set; }
    internal int Temperature { get { return Graph.Temperature(Index); } }
    internal int Speed { get { return Graph.Speed(Index); } }
    double? current;
    int output;
    bool dragging;
    Point origin;
    int startT,startV;

    internal FanChart()
    {
        DoubleBuffered=true;
        ResizeRedraw=true;
        SetStyle(ControlStyles.Selectable,true);
        TabStop=true;
        Cursor=Cursors.Cross;
        AccessibleName="Кривая оборотов. Стрелки меняют точку, Page Up и Page Down выбирают соседнюю.";
        Graph=FanCurve.Preset(1);
    }
    internal void SetGraph(FanCurve graph)
    {
        Graph=graph;
        Index=Graph.Count/2;
        current=null;
        Invalidate();
    }
    internal void ShowValue(double? temperature,int value)
    {
        if (current==temperature && output==value) return;
        current=temperature;
        output=value;
        Invalidate();
    }
    void Notify(bool edit)
    {
        AccessibleDescription=String.Format("Точка {0} из {1}. {2} °C, {3} %.",Index+1,Graph.Count,Temperature,Speed);
        Invalidate();
        if (Edited!=null) Edited(edit);
    }
    void SelectPoint(int i,bool edit)
    {
        if (i<0 || i>=Graph.Count) return;
        Index=i;
        Notify(edit);
    }
    internal void Change(int t,int v)
    {
        int priorT=Temperature, priorV=Speed;
        Graph.Move(Index,t,v);
        Notify(priorT!=Temperature || priorV!=Speed);
    }
    internal void AddPoint() { SelectPoint(Graph.Split(),true); }
    internal void RemovePoint() { SelectPoint(Graph.Remove(Index),true); }

    protected override bool ProcessCmdKey(ref Message msg,Keys key)
    {
        int amount=(key & Keys.Control)==0?1:5;
        switch (key & Keys.KeyCode)
        {
            case Keys.Left: Change(Temperature-amount,Speed); return true;
            case Keys.Right: Change(Temperature+amount,Speed); return true;
            case Keys.Down: Change(Temperature,Speed-amount); return true;
            case Keys.Up: Change(Temperature,Speed+amount); return true;
            case Keys.PageUp: SelectPoint(Index-1,false); return true;
            case Keys.PageDown: SelectPoint(Index+1,false); return true;
            case Keys.Insert: AddPoint(); return true;
            case Keys.Delete: RemovePoint(); return true;
        }
        return base.ProcessCmdKey(ref msg,key);
    }

    int Unit { get { return Math.Max(12,Font.Height); } }
    Rectangle Plot { get {
        int u=Unit;
        return new Rectangle(3*u,u,Math.Max(1,Width-5*u),Math.Max(1,Height-3*u));
    } }
    float X(double t) { return Plot.Left+(float)((t-20)*Plot.Width/70); }
    float Y(double value) { return Plot.Bottom-(float)(value*Plot.Height/100); }
    int AtPoint(Point pos)
    {
        int found=-1;
        double distance=Unit*Unit*0.68;
        for (int i=0;i<Graph.Count;++i)
        {
            double dx=X(Graph.Temperature(i))-pos.X, dy=Y(Graph.Speed(i))-pos.Y;
            if (dx*dx+dy*dy>=distance) continue;
            distance=dx*dx+dy*dy;
            found=i;
        }
        return found;
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (Width<Unit*10 || Height<Unit*5) return;
        Focus();
        int i=AtPoint(e.Location);
        if (e.Button==MouseButtons.Right)
        {
            if (i>=0) SelectPoint(Graph.Remove(i),true);
            return;
        }
        if (e.Button!=MouseButtons.Left) return;
        if (i<0)
        {
            int t=(int)Math.Round(20+(e.X-Plot.Left)*70.0/Plot.Width);
            int v=(int)Math.Round((Plot.Bottom-e.Y)*100.0/Plot.Height);
            if (t<20 || t>=90 || v<20 || v>100) return;
            i=Graph.Insert(t,v);
            if (i<0) return;
            SelectPoint(i,true);
        }
        else SelectPoint(i,false);
        dragging=true; Capture=true; origin=e.Location;
        startT=Temperature; startV=Speed;
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cursor=dragging || AtPoint(e.Location)>=0 ? Cursors.Hand : Cursors.Cross;
        if (!dragging || e.Button!=MouseButtons.Left) return;
        double dx=e.X-origin.X,dy=origin.Y-e.Y;
        if ((ModifierKeys&Keys.Shift)!=0)
        {
            if (Math.Abs(dx)>Math.Abs(dy)) dy=0; else dx=0;
        }
        double scale=(ModifierKeys&Keys.Control)!=0 ? 0.25 : 1;
        int t=startT+(int)Math.Round(dx*70*scale/Plot.Width), v=startV+(int)Math.Round(dy*100*scale/Plot.Height);
        if (t!=Temperature || v!=Speed) Change(t,v);
    }
    protected override void OnMouseUp(MouseEventArgs e) { dragging=false; Capture=false; base.OnMouseUp(e); }
    protected override void OnMouseCaptureChanged(EventArgs e) { if (!Capture) dragging=false; base.OnMouseCaptureChanged(e); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        int u=Unit;
        if (Width<u*10 || Height<u*5) return;
        var g=e.Graphics;
        g.SmoothingMode=SmoothingMode.AntiAlias;
        MediaStyle.Pill(g,new Rectangle(1,1,Width-3,Height-3),u,MediaStyle.Field,
            Focused ? MediaStyle.Accent : MediaStyle.Edge);
        var rect=Plot;
        using (var grid=new Pen(Color.FromArgb(34,MediaStyle.Text)))
        using (var line=new Pen(MediaStyle.Accent,Math.Max(2,u/6f)))
        using (var dot=new SolidBrush(MediaStyle.Accent))
        using (var text=new SolidBrush(MediaStyle.Text))
        using (var fill=new SolidBrush(Color.FromArgb(23,MediaStyle.Accent)))
        {
            int step=rect.Height<5*u ? 50 : 25;
            for (int v=0;v<=100;v+=step)
            {
                int y=(int)Y(v);
                g.DrawLine(grid,rect.Left,y,rect.Right,y);
                MediaStyle.Draw(g,v+"%",Font,new Rectangle(0,y-u/2,rect.Left-u/2,u),MediaStyle.Sub,TextFormatFlags.Right);
            }
            int[] ticks=rect.Width>=21*u ? new[]{20,35,50,65,80,90} : new[]{20,40,65,90};
            foreach (int t in ticks)
            {
                int x=(int)X(t);
                MediaStyle.Draw(g,t+" °C",Font,new Rectangle(x-2*u,rect.Bottom+u/3,4*u,u),MediaStyle.Sub,TextFormatFlags.HorizontalCenter);
            }
            var pts=new PointF[Graph.Count+2];
            pts[0]=new PointF(rect.Left,Y(Graph.Speed(0)));
            for (int i=0;i<Graph.Count;++i) pts[i+1]=new PointF(X(Graph.Temperature(i)),Y(Graph.Speed(i)));
            pts[pts.Length-1]=new PointF(rect.Right,rect.Top);
            using (var area=new GraphicsPath())
            {
                area.AddLines(pts);
                area.AddLine(rect.Right,rect.Bottom,rect.Left,rect.Bottom);
                area.CloseFigure();
                g.FillPath(fill,area);
            }
            g.DrawLines(line,pts);
            if (current.HasValue)
            {
                float px=X(Math.Max(20,Math.Min(90,current.Value))), py=Y(output), r=u*0.32f;
                using (var guide=new Pen(Color.FromArgb(145,MediaStyle.Text),1.5f) {DashStyle=DashStyle.Dash})
                    g.DrawLine(guide,px,rect.Top,px,rect.Bottom);
                g.FillEllipse(text,px-r,py-r,2*r,2*r);
            }
            for (int i=0;i<Graph.Count;++i)
            {
                float px=pts[i+1].X,py=pts[i+1].Y,r=u*0.34f;
                if (i==Index) g.DrawEllipse(line,px-r*1.65f,py-r*1.65f,r*3.3f,r*3.3f);
                g.FillEllipse(dot,px-r,py-r,2*r,2*r);
                g.FillEllipse(text,px-r/2,py-r/2,r,r);
            }
        }
    }
}
