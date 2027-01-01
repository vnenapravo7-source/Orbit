using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using System.Runtime.InteropServices;

sealed class VoiceBubble : Form
{
    [DllImport("user32.dll",SetLastError=true)]
    static extern bool SetWindowPos(IntPtr window,IntPtr after,int x,int y,int width,int height,uint flags);
    readonly Action stop,cancel;
    bool decoding;
    int peak,seconds;
    string draft="";
    Rectangle workingArea;
    int Hover=-1;
    public VoiceBubble(Action finish,Action abort)
    {
        stop=finish;cancel=abort;
        DoubleBuffered=true;
        Text="sTools · Диктовка";
        StartPosition=FormStartPosition.Manual;
        ShowInTaskbar=false;
        FormBorderStyle=FormBorderStyle.None;
        // Setting Form.TopMost before Show can activate the bubble even with
        // WS_EX_NOACTIVATE. Set the native z-order without changing focus.
        TopMost=Environment.OSVersion.Platform!=PlatformID.Win32NT;
        BackColor=MediaStyle.Surface;
        AccessibleName="Диктовка";
        SizeChanged+=delegate{MediaStyle.ShapeWindow(this,Height/2);};
    }
    protected override bool ShowWithoutActivation{get{return true;}}
    protected override CreateParams CreateParams
    {
        get
        {
            var p=base.CreateParams;
            p.ExStyle|=0x08000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            return p;
        }
    }
    internal void Present(Form owner)
    {
        Font=owner.Font;
        int h=Math.Max(42,(int)Math.Round(Font.Size*3.25));
        Size=new Size(h*6,h);
        workingArea=Screen.FromPoint(Cursor.Position).WorkingArea;
        Location=new Point(workingArea.Left+(workingArea.Width-Width)/2,workingArea.Bottom-h*2);
        Show();
        MediaStyle.ShapeWindow(this,10);
        const uint noSize=1,noMove=2,noActivate=16;
        if(Environment.OSVersion.Platform==PlatformID.Win32NT &&
            !SetWindowPos(Handle,new IntPtr(-1),0,0,0,0,noSize|noMove|noActivate))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }
    internal void ShowDraft(string value)
    {
        if(draft==value)return;
        draft=value;
        if(!Visible || workingArea.IsEmpty)return;
        int desired=String.IsNullOrEmpty(draft)?Height*6:Height*13;
        int width=Math.Max(1,Math.Min(workingArea.Width-16,desired));
        Bounds=new Rectangle(workingArea.Left+(workingArea.Width-width)/2,Top,width,Height);
        Invalidate();
    }
    internal void UpdateMeter(int percent,int elapsed,bool working)
    {
        decoding=working;
        peak=Math.Max(0,Math.Min(100,percent));
        seconds=elapsed/1000;
        AccessibleDescription=working?"Распознавание":"Запись · "+seconds+" с"+(draft.Length==0?"":" · "+draft);
        Invalidate();
    }
    int At(int x){return x>=Width-Height?2:x>=Width-2*Height && !decoding?1:0;}
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int next=At(e.X);
        Cursor=next!=0?Cursors.Hand:Cursors.Default;
        if(next!=Hover){Hover=next;Invalidate();}
    }
    protected override void OnMouseLeave(EventArgs e){base.OnMouseLeave(e);Hover=0;Invalidate();}
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if(e.Button!=MouseButtons.Left)return;
        if(At(e.X)==1)stop();
        else if(At(e.X)==2)cancel();
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g=e.Graphics;g.Clear(BackColor);
        g.SmoothingMode=SmoothingMode.AntiAlias;
        int h=Height,y=h/2,x=Width-y,r=Math.Max(5,h/8);
        MediaStyle.Pill(g,new Rectangle(1,1,Width-3,h-3),y,MediaStyle.Surface,MediaStyle.Edge);
        using(var fill=new SolidBrush(MediaStyle.Accent))g.FillEllipse(fill,y-r,y-r,2*r,2*r);
        string label=decoding?"Распознавание…":(seconds/60).ToString("00")+":"+(seconds%60).ToString("00");
        MediaStyle.Draw(g,label,Font,new Rectangle(h,0,decoding?Width-h*2:h*2,h),MediaStyle.Text);
        if(!decoding)
        {
            int left=Width-2*h;
            if(draft.Length>0)
                MediaStyle.Draw(g,draft,Font,new Rectangle(h*2+8,0,Math.Max(0,left-h*2-14),h),MediaStyle.Text);
            else using(var line=new Pen(MediaStyle.Sub,Math.Max(2,h/15)))
            {
                line.StartCap=line.EndCap=LineCap.Round;
                for(int i=0;i<8;i++)
                {
                    int cx=left-h*15/10+i*h/6;
                    int amplitude=2+(i*100<peak*8?peak*h/(i%2==0?430:580):0);
                    line.Color=i*100<peak*8?MediaStyle.Accent:MediaStyle.Edge;
                    g.DrawLine(line,cx,y-amplitude,cx,y+amplitude);
                }
            }
            MediaStyle.Pill(g,new Rectangle(x-h-r,y-r,2*r,2*r),2,
                Hover==1?MediaStyle.Accent:MediaStyle.Text,MediaStyle.Text);
        }
        using(var line=new Pen(Hover==2?MediaStyle.Accent:MediaStyle.Text,2))
        {
            g.DrawLine(line,x-r,y-r,x+r,y+r);g.DrawLine(line,x-r,y+r,x+r,y-r);
        }
    }
}

sealed class VoiceEditor : Panel
{
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h,int message,IntPtr w,IntPtr l);
    readonly TextBox edit;
    readonly Label hint=new Label{Text="Здесь появится распознанная речь.",Dock=DockStyle.Fill,
        ForeColor=MediaStyle.Sub,TextAlign=ContentAlignment.MiddleCenter};
    int start=-1,original;
    bool Native{get{return Environment.OSVersion.Platform==PlatformID.Win32NT;}}
    int Total{get{return Native?(int)SendMessage(edit.Handle,0xBA,IntPtr.Zero,IntPtr.Zero):edit.Lines.Length;}}
    int First{get{return Native?(int)SendMessage(edit.Handle,0xCE,IntPtr.Zero,IntPtr.Zero):0;}}
    int Lines{get{return Math.Max(1,edit.Height/Math.Max(1,edit.Font.Height));}}
    int Maximum{get{return Math.Max(0,Total-Lines);}}
    int Length{get{return Math.Min(edit.Height,Math.Max(25,Lines*edit.Height/Math.Max(1,Total)));}}
    int Y{get{return edit.Top+Math.Min(Maximum,First)*(edit.Height-Length)/Math.Max(1,Maximum);}}
    int Rail{get{return Math.Max(6,Padding.Right/2);}}
    internal VoiceEditor(TextBox field)
    {
        edit=field;
        DoubleBuffered=ResizeRedraw=true;
        Dock=DockStyle.Fill;
        Padding=new Padding(15);
        edit.BorderStyle=BorderStyle.None;
        edit.Dock=DockStyle.Fill;
        edit.GotFocus+=delegate{RefreshState();};
        edit.LostFocus+=delegate{RefreshState();};
        edit.TextChanged+=delegate{RefreshState();};
        edit.BackColorChanged+=delegate{hint.BackColor=edit.BackColor;};
        edit.KeyUp+=delegate{Invalidate();};
        edit.MouseUp+=delegate{Invalidate();};
        edit.MouseWheel+=(s,e)=>{
            if(Native)
            {
                var handled=e as HandledMouseEventArgs;
                if(handled!=null)handled.Handled=true;
                ScrollTo(First-e.Delta/40);
            }
        };
        hint.BackColor=edit.BackColor;
        hint.Click+=delegate{edit.Focus();};
        Controls.AddRange(new Control[]{hint,edit});
    }
    void RefreshState()
    {
        hint.Visible=edit.TextLength==0 && !edit.Focused;
        Invalidate();
    }
    void ScrollTo(int target)
    {
        if(Native)SendMessage(edit.Handle,0xB6,IntPtr.Zero,new IntPtr(Math.Max(0,Math.Min(Maximum,target))-First));
        Invalidate();
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g=e.Graphics;g.SmoothingMode=SmoothingMode.AntiAlias;
        MediaStyle.Pill(g,new Rectangle(1,1,Width-3,Height-3),15,edit.BackColor,
            edit.Focused?MediaStyle.Accent:MediaStyle.Edge);
        if(Maximum<1 || edit.Height<20)return;
        int left=edit.Right+(Padding.Right-Rail)/2;
        MediaStyle.Pill(g,new Rectangle(left,edit.Top,Rail,edit.Height),Rail,MediaStyle.Edge,MediaStyle.Edge);
        MediaStyle.Pill(g,new Rectangle(left,Y,Rail,Length),Rail,MediaStyle.Sub,MediaStyle.Sub);
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if(e.Button!=MouseButtons.Left || e.X<edit.Right || Maximum<1)return;
        if(e.Y<Y)ScrollTo(First-Lines);
        else if(e.Y>Y+Length)ScrollTo(First+Lines);
        start=e.Y;original=First;Capture=true;
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if(Capture && start>=0)ScrollTo(original+(e.Y-start)*Maximum/Math.Max(1,edit.Height-Length));
    }
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if(!Capture)start=-1;
        base.OnMouseCaptureChanged(e);
    }
}

sealed class VoiceConfirmation : Orbit
{
    internal VoiceConfirmation(string model)
    {
        Text="sTools · Удаление модели";
        StartPosition=FormStartPosition.CenterParent;
        Size=new Size(424,218);
        FormBorderStyle=FormBorderStyle.FixedToolWindow;
        var panel=MediaStyle.Row();
        var cancel=new MediaButton("Отмена",166,()=>DialogResult=DialogResult.Cancel);
        var remove=new MediaButton("Удалить",172,()=>DialogResult=DialogResult.OK,true);
        panel.Controls.AddRange(new Control[]{MediaStyle.Label("Удалить "+model+" из sTools?",356,56),cancel,remove});
        Controls.Add(panel);CancelButton=cancel;
    }
}
