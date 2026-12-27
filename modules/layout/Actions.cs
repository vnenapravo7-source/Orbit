using System;
using System.Collections.Generic;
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
    ContextMenuStrip palette;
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
        if(on) suggest=Every(480,Suggest);
    }
    async void Suggest()
    {
        if(running || checking || stopping || CurrentModifiers()!=0) return;
        var window=GetForegroundWindow();
        uint pid;
        var info=FocusInfo(window,out pid);
        if(info.caret==IntPtr.Zero || (lastWindow==info.focus && lastX==info.left && lastY==info.top)) return;
        lastWindow=info.focus; lastX=info.left; lastY=info.top;
        checking=true;
        try
        {
            var target=await Task.Run(()=>ReadTarget(window,true,true));
            if(stopping || suggest==null || target==null || GetForegroundWindow()!=window ||
               (tip!=null && tip.Visible && tip.Apply==null)) return;
            var hint=Hint(target.text);
            if(hint!=null)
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
    sealed class MenuColors : ToolStripProfessionalRenderer
    {
        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) {e.Graphics.Clear(MediaStyle.Field);}
        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using(var pen=new Pen(MediaStyle.Edge))e.Graphics.DrawRectangle(pen,0,0,e.ToolStrip.Width-1,e.ToolStrip.Height-1);
        }
        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if(e.Item.Selected)
            {
                e.Graphics.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                MediaStyle.Pill(e.Graphics,new Rectangle(1,1,e.Item.Width-2,e.Item.Height-3),9,MediaStyle.Surface,MediaStyle.Edge);
            }
        }
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor=e.Item.Selected?MediaStyle.Accent:MediaStyle.Text; base.OnRenderItemText(e);
        }
    }
    void ShowTools(Target target)
    {
        if(palette!=null) {palette.Close();palette.Dispose();}
        if(tip!=null)tip.Hide();
        palette=new ContextMenuStrip {Font=Font,BackColor=MediaStyle.Field,ForeColor=Ink,
            Renderer=new MenuColors(),ShowImageMargin=false,Padding=new Padding(5)};
        var rows=palette.Items;
        if(target.text.Length>0)
        {
            AddAction(rows,"Исправить раскладку",()=>ApplyLater(target,Swap(target.text)));
            AddAction(rows,"ВЕРХНИЙ РЕГИСТР",()=>ApplyLater(target,target.text.ToUpperInvariant()));
            AddAction(rows,"нижний регистр",()=>ApplyLater(target,target.text.ToLowerInvariant()));
            AddAction(rows,"Убрать лишние пробелы",()=>ApplyLater(target,Regex.Replace(target.text,@"[ \t]+"," ").Trim()));
            AddAction(rows,"Пояснить сообщение",()=>Note(Explain(target.text)));
            var meeting=ParseMeeting(target.text,DateTime.Now);
            if(meeting.HasValue)
                AddAction(rows,"Напомнить о встрече   "+meeting.Value.ToString("dd.MM   HH:mm"),()=>PrepareMeeting(meeting.Value));
        }
        if(entries.Count>0)
        {
            if(rows.Count>0) rows.Add(new ToolStripSeparator());
            string value;
            if(entries.TryGetValue(target.text,out value)) AddAction(rows,"Раскрыть сокращение",()=>ApplyLater(target,Expand(value,"",DateTime.Now)));
            var sub=new ToolStripMenuItem("Вставить шаблон"){ForeColor=Ink,Padding=new Padding(6,5,6,5)};
            sub.DropDown.Renderer=palette.Renderer; sub.DropDown.BackColor=MediaStyle.Field;
            foreach(var pair in entries.OrderBy(p=>p.Key))
            {
                var item=pair;
                AddAction(sub.DropDownItems,item.Key.Replace("&","&&"),()=>{
                    bool noSelection=target.plain?target.selection==target.end:target.selection==0;
                    string template=Expand(item.Value,noSelection?"":target.text,DateTime.Now);
                    if(noSelection && target.text!=item.Key) template=target.text+template;
                    ApplyLater(target,template);
                });
            }
            rows.Add(sub);
        }
        AddAction(rows,"Настройки помощника",Open);
        palette.Closed+=delegate {var m=palette; if(!stopping) BeginInvoke((Action)delegate{ if(m!=null && m==palette && !m.Visible){m.Dispose();palette=null;} });};
        palette.Show(target.position);
    }
    static void AddAction(ToolStripItemCollection items,string name,Action action)
    {
        var item=new ToolStripMenuItem(name){ForeColor=MediaStyle.Text,Padding=new Padding(8,5,8,5)};
        item.Click+=delegate {try{action();}catch(Exception e){Warn(e.Message);}};
        items.Add(item);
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
        SetHints(false);
        if(nextMeeting!=null){nextMeeting.Dispose();nextMeeting=null;}
        if(palette!=null) palette.Dispose();
        if(autoHide!=null) autoHide.Dispose();
        if(tip!=null) tip.Dispose();
        try {RestoreClipboard();}
        catch(ExternalException e){System.Diagnostics.Trace.TraceError(e.Message);}
    }
}
