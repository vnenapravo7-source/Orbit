using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

partial class Tool
{
    bool arrangingTiles;
    internal sealed class SceneTile : MediaButton
    {
        internal readonly int Id;
        internal int Order;
        internal Color Ink=Color.Coral;
        internal bool Play,Chosen;
        internal double Time;
        internal SceneTile(int id):base(Modes[id],160)
        {
            Id=id;
            Size=new Size(158,111);
            Margin=new Padding(5);
            AccessibleName=Modes[id];
            MouseEnter+=delegate{Play=true;};
            MouseLeave+=delegate{Play=false;};
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            if(Width<10 || Height<18)return;
            var g=e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode=SmoothingMode.AntiAlias;
            int footer=Math.Max(26,Height*31/100);
            int pad=Math.Max(6,Height/13);
            var border=Enabled && (Play || Chosen || Focused && ShowFocusCues)?MediaStyle.Accent:MediaStyle.Edge;
            MediaStyle.Pill(g,new Rectangle(1,1,Width-3,Height-3),pad+4,MediaStyle.Field,border);
            var preview=new Rectangle(pad,pad,Width-pad*2,Height-footer-pad);
            if(preview.Width>0 && preview.Height>0)
            {
                var old=g.Save();
                using(var shape=MediaStyle.Round(preview,pad))
                using(var brush=new SolidBrush(Ink))
                using(var face=new Font("Consolas",Math.Max(7,Height*.080f),FontStyle.Regular,GraphicsUnit.Pixel))
                using(var backdrop=new SolidBrush(Color.FromArgb(22,24,28)))
                using(var format=StringFormat.GenericTypographic)
                {
                    g.SetClip(shape);
                    g.FillRectangle(backdrop,preview);
                    const string glyphs="  .:-+*#@";
                    var row=new char[30];
                    for(int j=0;j<7;j++)
                    {
                        for(int i=0;i<row.Length;i++)
                            row[i]=glyphs[Brightness(Id,i,(i-15)*.29,(j-3.5)*.51,Time,glyphs.Length)];
                        g.DrawString(new string(row),face,brush,preview.Left,preview.Top+preview.Height*j/7,format);
                    }
                }
                g.Restore(old);
            }
            int labelWidth=Width-2*pad;
            if(Order>0)
            {
                labelWidth-=footer;
                string position=Order.ToString();
                var badge=new Rectangle(Width-pad-footer,Height-footer,footer,footer-1);
                MediaStyle.Draw(g,position,Font,badge,MediaStyle.Accent,TextFormatFlags.Right);
            }
            MediaStyle.Draw(g,Id==10?"Сияние":Modes[Id],Font,new Rectangle(pad,Height-footer,labelWidth,footer),
                Chosen?MediaStyle.Accent:MediaStyle.Text);
        }
    }

    sealed class OrderButton : MediaButton
    {
        readonly int dir;
        internal OrderButton(int delta,string title,int width,Action action):base("",width,action)
        {
            dir=delta;AccessibleName=title;
        }
        protected override void DrawContent(Graphics g,Color color)
        {
            int x=Width/2,y=Height/2,r=Math.Max(4,Height/7);
            using(var p=new Pen(color,Math.Max(1.7f,Height*.05f)))
            {
                if(dir==0)
                {
                    g.DrawLine(p,x-r,y-r,x+r,y+r);g.DrawLine(p,x+r,y-r,x-r,y+r);
                }
                else g.DrawLines(p,new[]{new Point(x-r,y-dir*r/2),new Point(x,y+dir*r/2),new Point(x+r,y-dir*r/2)});
            }
        }
    }

    void LayoutTiles()
    {
        if(arrangingTiles || !galleryBody.Visible || galleryBody.Body.ClientSize.Width<80)return;
        arrangingTiles=true;
        var body=galleryBody.Body;
        body.SuspendLayout();
        try
        {
            int w=body.ClientSize.Width-body.Padding.Horizontal-2;
            int pad=Math.Max((int)Font.Size/3,3);
            int cols=Math.Max(1,Math.Min(6,w/Math.Max(130,(int)Math.Round(Font.Size*12.2))));
            int h=Math.Max((int)Math.Round(Font.Size*6.8),Math.Min(galleryBody.Height/4-2*pad-3,(int)Math.Round(Font.Size*10)));
            foreach(Control c in body.Controls)
            {
                c.Margin=new Padding(pad);
                c.Size=new Size(w/cols-pad*2,h);
            }
        }
        finally {body.ResumeLayout(true);arrangingTiles=false;}
    }
    void RefreshTiles()
    {
        count.Text=queue.Count>0?"В плейлисте · "+queue.Count:"Плейлист пуст";
        queueTab.Text=queue.Count>0?"Плейлист · "+queue.Count:"Плейлист";
        foreach(Control row in queueItems.Body.Controls)
            foreach(MediaButton button in row.Controls.OfType<MediaButton>())
                if(button.Tag is int)button.Highlighted=(int)button.Tag==mode.SelectedIndex;
        foreach(SceneTile tile in galleryBody.Body.Controls)
        {
            tile.Order=queue.IndexOf(tile.Id)+1;
            tile.Chosen=editQueue.Checked?tile.Order>0:mode.SelectedIndex==tile.Id;
            tile.AccessibleDescription=tile.Order>0?"В плейлисте · "+tile.Order:"Вне плейлиста";
            if(draft!=null)tile.Ink=draft.InkColor;
            tile.Invalidate();
        }
    }
    void QueueChanged(int focus=-1)
    {
        ScheduleControls();
        var body=queueItems.Body;
        body.SuspendLayout();
        try
        {
            foreach(Control old in body.Controls.Cast<Control>().ToArray())
            {
                foreach(Control item in old.Controls)hint.SetToolTip(item,null);
                old.Dispose();
            }
            if(queue.Count==0)
                body.Controls.Add(MediaStyle.Label("Добавьте сцены из галереи или включите сразу все 20.",260,84));
            int size=Math.Max(34,(int)Math.Round(Font.Size*2.7));
            for(int i=0;i<queue.Count;i++)
            {
                int index=i;
                int id=queue[i];
                var row=new Panel{Height=size,Margin=new Padding(2,2,2,2)};
                var current=new MediaButton((i+1)+"  ·  "+Modes[id],160,delegate{PickMode(id);ShowLocal(0);})
                    {Dock=DockStyle.Fill,Tag=id,Highlighted=mode.SelectedIndex==id};
                row.Controls.Add(current);
                hint.SetToolTip(current,"Просмотр · "+Modes[id]);
                foreach(int dir in new[]{-1,1,0})
                {
                    string label=dir<0?"Выше":dir>0?"Ниже":"Удалить из плейлиста";
                    var button=new OrderButton(dir,label+" · "+Modes[id],size+6,()=>MoveEntry(index,dir))
                        {Enabled=index+dir>=0 && index+dir<queue.Count,Dock=DockStyle.Right};
                    hint.SetToolTip(button,label);
                    row.Controls.Add(button);
                }
                body.Controls.Add(row);
                body.SetFlowBreak(row,true);
            }
        }
        finally{body.ResumeLayout(true);}
        SizeQueue();
        if(focus>=0 && focus<queue.Count)queueItems.ScrollToChild(body.Controls[focus]);
        RefreshTiles();
        Changed(null,EventArgs.Empty);
    }
    void MoveEntry(int index,int dir)
    {
        if(index<0 || index>=queue.Count || index+dir<0 || index+dir>=queue.Count)return;
        int id=queue[index];
        queue.RemoveAt(index);
        if(dir!=0)queue.Insert(index+dir,id);
        QueueChanged(Math.Min(index+dir,queue.Count-1));
    }
    void SizeQueue()
    {
        var body=queueItems.Body;
        if(!queueItems.Visible || body.Width<60)return;
        body.SuspendLayout();
        try
        {
            foreach(Control row in body.Controls)
                row.Width=Math.Max(30,body.ClientSize.Width-body.Padding.Horizontal-row.Margin.Horizontal-2);
        }
        finally{body.ResumeLayout(true);}
    }
}
