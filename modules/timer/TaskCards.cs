using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

sealed class TaskCards : Form
{
    sealed class Key : Button
    {
        readonly char symbol;
        internal bool Lit=true;
        internal Key(char symbol,string label,Action action)
        {
            this.symbol=symbol;
            Size=new Size(27,27);
            AccessibleName=label;
            FlatStyle=FlatStyle.Flat;
            FlatAppearance.BorderSize=0;
            Cursor=Cursors.Hand;
            Click+=delegate { action(); };
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g=e.Graphics;
            g.Clear(BackColor);
            if(!Lit && !Focused)return;
            g.SmoothingMode=SmoothingMode.AntiAlias;
            int x=Width/2,y=Height/2;
            Color color=Enabled?ForeColor:Color.FromArgb(110,ForeColor);
            using(var bg=new SolidBrush(Color.FromArgb(Enabled?26:10,ForeColor)))
            using(var ink=new SolidBrush(color))
            using(var pen=new Pen(color,1.5f))
            {
                g.FillEllipse(bg,2,2,Width-4,Height-4);
                if(symbol=='x')
                {
                    g.DrawLine(pen,x-3,y-3,x+3,y+3);
                    g.DrawLine(pen,x+3,y-3,x-3,y+3);
                }
                else if(symbol=='s')g.FillRectangle(ink,x-4,y-4,8,8);
                else if(AccessibleName=="Продолжить")g.FillPolygon(ink,new[]{
                    new Point(x-3,y-4),new Point(x-3,y+4),new Point(x+4,y)});
                else
                {
                    g.FillRectangle(ink,x-4,y-4,3,8);
                    g.FillRectangle(ink,x+1,y-4,3,8);
                }
            }
        }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e);Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e);Invalidate(); }
    }

    sealed class Card : Panel
    {
        readonly Label name, status, clock;
        readonly Key pause, stop, close;
        internal Card(Action<bool> command,Action dismiss)
        {
            Height=57;
            Margin=new Padding(0,0,0,6);
            DoubleBuffered=true;
            name=new Label { AutoEllipsis=true,Location=new Point(10,6),Height=20 };
            status=new Label { Location=new Point(10,28),Height=19,AutoEllipsis=true };
            clock=new Label { Height=20,Width=68,TextAlign=ContentAlignment.TopRight };
            pause=new Key('p',"Пауза",()=>command(false));
            stop=new Key('s',"Стоп и сохранить",()=>command(true));
            close=new Key('x',"Скрыть карточку",dismiss) { Lit=false };
            Controls.AddRange(new Control[]{name,status,clock,pause,stop,close});
            MouseEnter+=Hover;
            MouseLeave+=Hover;
            foreach(Control child in Controls) { child.MouseEnter+=Hover;child.MouseLeave+=Hover; }
            Resize+=delegate {
                close.Location=new Point(Width-29,3);
                stop.Location=new Point(Width-33,27);
                pause.Location=new Point(Width-64,27);
                clock.Location=new Point(Width-101,7);
                name.Width=Math.Max(0,Width-114);
                status.Width=Math.Max(0,Width-83);
            };
        }

        void Hover(object sender,EventArgs e)
        {
            close.Lit=ClientRectangle.Contains(PointToClient(Cursor.Position));
            close.Invalidate();
        }

        internal void Update(TaskSnapshot.Entry task,TaskSnapshot state,bool dark,bool live,bool busy,long now)
        {
            BackColor=SystemInformation.HighContrast?SystemColors.Control:
                dark?Color.FromArgb(37,40,49):Color.FromArgb(251,249,245);
            ForeColor=SystemInformation.HighContrast?SystemColors.ControlText:
                dark?Color.FromArgb(236,238,243):Color.FromArgb(37,37,40);
            foreach(Control child in Controls) {child.BackColor=BackColor;child.ForeColor=ForeColor;}
            name.Text=task.Name;
            AccessibleName=task.Name;
            status.Text=live?state.Label(task.Id):"Трекер не запущен";
            clock.Text=live?state.Clock(task.Id,now):"—:—";
            pause.AccessibleName=state.Status=="paused" && state.IsActive(task.Id)?"Продолжить":"Пауза";
            pause.Enabled=stop.Enabled=live && !busy && state.IsActive(task.Id);
            pause.Invalidate();
        }
    }

    readonly Dictionary<string,Card> cards=new Dictionary<string,Card>(StringComparer.Ordinal);
    readonly HashSet<string> hidden=new HashSet<string>(StringComparer.Ordinal);
    readonly FlowLayoutPanel list;
    readonly Label notice;
    readonly Action<string,bool> command;
    Rectangle area;
    TaskSnapshot state;
    bool live,busy;
    string error;
    internal TaskCards(Action<string,bool> command)
    {
        this.command=command;
        Text="sTools · Карточки задач";
        FormBorderStyle=FormBorderStyle.None;
        ShowInTaskbar=false;
        TopMost=true;
        StartPosition=FormStartPosition.Manual;
        Padding=new Padding(7);
        Font=AppTypeface.Create(13);
        list=new FlowLayoutPanel { Dock=DockStyle.Fill, FlowDirection=FlowDirection.TopDown, WrapContents=false, AutoScroll=true };
        notice=new Label { Dock=DockStyle.Bottom,Height=33,Padding=new Padding(5,2,5,0),AutoEllipsis=true,Visible=false };
        Controls.Add(list);
        Controls.Add(notice);
        SizeChanged+=delegate { MediaStyle.ShapeWindow(this,13); };
    }

    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get { var p=base.CreateParams;p.ExStyle|=0x80|0x08000000;return p; }
    }

    internal void Present(Rectangle screen,TaskSnapshot snapshot,bool running)
    {
        area=screen;
        hidden.Clear();
        error=null;
        Update(snapshot,running,false);
    }

    internal void Report(string message) { error=message; }
    internal void Update(TaskSnapshot snapshot,bool running,bool pending)
    {
        if(snapshot!=null)state=snapshot;
        live=running;
        busy=pending || snapshot==null;
        var entries=state==null?new TaskSnapshot.Entry[0]:state.Tasks.Where(task=>!hidden.Contains(task.Id)).ToArray();
        var keep=new HashSet<string>(entries.Select(task=>task.Id),StringComparer.Ordinal);
        foreach(string id in cards.Keys.Where(id=>!keep.Contains(id)).ToArray())
        {
            cards[id].Dispose();
            cards.Remove(id);
        }
        if(entries.Length==0 && hidden.Count!=0) { Hide();return; }
        bool dark=state!=null && state.Theme=="dark";
        BackColor=SystemInformation.HighContrast?SystemColors.Window:
            dark?Color.FromArgb(30,32,39):Color.FromArgb(237,234,228);
        notice.BackColor=BackColor;
        notice.ForeColor=SystemInformation.HighContrast?SystemColors.WindowText:
            dark?Color.FromArgb(236,238,243):Color.FromArgb(37,37,40);
        notice.Text=error ?? (entries.Length==0?"Задачи появятся после сохранения в Task Timer.":"");
        bool showNotice=notice.Text.Length!=0;
        notice.Visible=showNotice;
        int maximum=Math.Max(90,Math.Min(388,area.Height-24));
        int height=Math.Min(maximum,14+entries.Length*63+(showNotice?notice.Height:0));
        Width=Math.Min(305,area.Width-16);
        Height=height;
        Location=new Point(area.Right-Width-10,area.Bottom-Height-10);
        long now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        list.SuspendLayout();
        try
        {
            for(int i=0;i<entries.Length;i++)
            {
                var entry=entries[i];
                Card card;
                if(!cards.TryGetValue(entry.Id,out card))
                {
                    string id=entry.Id;
                    card=new Card(stop=>command(id,stop),()=> {
                        hidden.Add(id);
                        BeginInvoke((Action)(()=> { if(!IsDisposed)Update(state,live,busy); }));
                    });
                    cards.Add(id,card);
                    list.Controls.Add(card);
                }
                if(list.Controls.GetChildIndex(card)!=i)list.Controls.SetChildIndex(card,i);
                card.Width=Width-14-(14+entries.Length*63+(showNotice?notice.Height:0)>maximum?SystemInformation.VerticalScrollBarWidth:0);
                card.Update(entry,state,dark,live,busy,now);
            }
        }
        finally { list.ResumeLayout(); }
        if(!Visible)Show();
    }
}
