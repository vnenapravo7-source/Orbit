using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Drawing;
using System.Windows.Forms;

partial class Tool
{
    static string Swap(string s)
    {
        const string en="qwertyuiop[]asdfghjkl;'zxcvbnm,.\u0060QWERTYUIOP{}ASDFGHJKL:\"ZXCVBNM<>~@#$^&/?";
        const string ru="йцукенгшщзхъфывапролджэячсмитьбюёЙЦУКЕНГШЩЗХЪФЫВАПРОЛДЖЭЯЧСМИТЬБЮЁ\"№;:?.,";
        bool russian=Regex.IsMatch(s,"[а-яА-ЯёЁ]");
        string from=russian?ru:en, to=russian?en:ru;
        char[] chars=s.ToCharArray();
        for(int i=0;i<chars.Length;i++)
        {
            int j=from.IndexOf(chars[i]);
            if(j>=0) chars[i]=to[j];
        }
        return new string(chars);
    }
    static string Hint(string text)
    {
        text=text.TrimEnd(' ');
        if(text.Length<3 || text.Length>32 || text.Any(Char.IsDigit)) return null;
        string fixedText=Swap(text);
        // Only suggest high confidence corrections. Never type automatically.
        return Regex.IsMatch(fixedText,@"^(привет|спасибо|здравствуйте|добрый|пожалуйста|почему|сегодня|завтра|как|дела|можно|будет|нужно|хорошо|работает|сейчас|сделать|проверить|очень|здесь|если|открыть|помоги|hello|thanks|please|thank|good|test|windows|what|where|with|from|when|your|today|sorry|work|this|help|message|file|download|update|settings)[.!?,]*$",RegexOptions.IgnoreCase)
            ? fixedText:null;
    }
    sealed class Tip : Form
    {
        internal Action Apply;
        public Tip()
        {
            FormBorderStyle=FormBorderStyle.None; StartPosition=FormStartPosition.Manual;
            TopMost=true; ShowInTaskbar=false; DoubleBuffered=true;
            Font=new Font("Segoe UI",10.5f);
            BackColor=MediaStyle.Field; ForeColor=MediaStyle.Text;
            Click+=delegate { var run=Apply; Apply=null; Hide(); if(run!=null)run(); };
        }
        protected override bool ShowWithoutActivation { get {return true;} }
        protected override CreateParams CreateParams
        {
            get {var p=base.CreateParams; p.ExStyle|=0x08000000|0x80;return p;}
        }
        protected override void WndProc(ref Message message)
        {
            // A click must leave the input caret in its original application.
            if(message.Msg==0x21) {message.Result=(IntPtr)3;return;} // MA_NOACTIVATE
            base.WndProc(ref message);
        }
        public void Present(string title,Point point)
        {
            var area=Screen.FromPoint(point).WorkingArea;
            Text=title;
            int width=Math.Min(area.Width-10,Math.Min(420,TextRenderer.MeasureText(title,Font).Width+38));
            var h=TextRenderer.MeasureText(title,Font,new Size(Math.Max(1,width-24),180),TextFormatFlags.WordBreak).Height+20;
            int x=Math.Max(area.Left+5,Math.Min(area.Right-5-width,point.X));
            int y=point.Y+h>area.Bottom-5 ? point.Y-h-32 : point.Y;
            Bounds=new Rectangle(x,Math.Max(area.Top+5,y),width,h);
            MediaStyle.ShapeWindow(this,13);
            Invalidate();
            if(!Visible)
            {
                var previous=GetForegroundWindow();
                Show();
                // Some window managers activate even a WS_EX_NOACTIVATE tool
                // window while it is being shown. Never take focus from a third app.
                if(previous!=IntPtr.Zero && GetForegroundWindow()==Handle)
                    SetForegroundWindow(previous);
            }
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            MediaStyle.Pill(e.Graphics,new Rectangle(0,0,Width-1,Height-1),13,BackColor,MediaStyle.Edge);
            TextRenderer.DrawText(e.Graphics,Text,Font,Rectangle.Inflate(ClientRectangle,-12,-4),ForeColor,
                TextFormatFlags.VerticalCenter|TextFormatFlags.WordBreak|TextFormatFlags.NoPrefix|TextFormatFlags.EndEllipsis);
        }
    }
    Tip tip;
    Timer autoHide, suggest;
    void Note(string label) { Note(label,Cursor.Position); }
    void Note(string label,Point point)
    {
        if(stopping) return;
        if(tip==null)
        {
            tip=new Tip();
            autoHide=new Timer {Interval=3600};
            autoHide.Tick+=delegate {autoHide.Stop();tip.Close();tip.Dispose();tip=null;autoHide.Dispose();autoHide=null;};
        }
        tip.Apply=null;
        tip.Cursor=Cursors.Default;
        autoHide.Stop(); autoHide.Interval=3600; tip.Present(label,point); autoHide.Start();
    }
    IntPtr lastWindow;
    int lastX=-1,lastY=-1;
    bool checking;
    void SetHints(bool on)
    {
        if(suggest!=null) {suggest.Stop();suggest.Dispose();suggest=null;}
        if(tip!=null && tip.Apply!=null){tip.Apply=null;tip.Hide();}
        lastWindow=IntPtr.Zero;
        lastCorrection=null;
        if(on) suggest=Every(480,Suggest);
    }
    async void Suggest()
    {
        if(running || checking || stopping || CurrentModifiers()!=0) return;
        var window=GetForegroundWindow();
        uint pid;
        var info=FocusInfo(window,out pid);
        if(info.caret==IntPtr.Zero) { lastWindow=IntPtr.Zero; lastCorrection=null; return; }
        if(lastWindow==info.focus && lastX==info.left && lastY==info.top) return;
        lastWindow=info.focus; lastX=info.left; lastY=info.top;
        checking=true;
        try
        {
            var target=await Task.Run(()=>ReadTarget(window,true,true));
            if(stopping || suggest==null || target==null || GetForegroundWindow()!=window ||
               (tip!=null && tip.Visible && tip.Apply==null)) return;
            var hint=Hint(target.text);
            if(hint!=null && !autoLayout)
            {
                Note(hint+"   ·   "+HotkeyLabel(Keys.L),target.position);
                tip.Cursor=Cursors.Hand;
                tip.Apply=()=>ApplyLater(target,Swap(target.text));
            }
            else if(tip!=null && tip.Apply!=null){tip.Apply=null;tip.Hide();}
        }
        catch(Exception e) { System.Diagnostics.Trace.TraceWarning("Подсказка недоступна. "+e.GetType().Name); }
        finally {checking=false;}
    }
    async void ApplyLater(Target target,string text)
    {
        if(stopping || running) return;
        running=true;
        try
        {
            await Task.Delay(100);
            if(!stopping) await Apply(target,text);
        }
        catch(Exception e){if(!stopping)Note(e.Message);}
        finally {running=false;}
    }
    protected override void StopModule()
    {
        stopping=true;
        WatchLayout(false);
        StopReplyMode();
        SetHints(false);
        if(autoHide!=null) autoHide.Dispose();
        if(tip!=null) tip.Dispose();
        if(translationResult!=null) translationResult.Close();
        try {RestoreClipboard();}
        catch(ExternalException e){System.Diagnostics.Trace.TraceError(e.Message);}
    }
}
