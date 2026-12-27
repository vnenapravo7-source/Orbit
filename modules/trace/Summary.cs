using System;
using System.IO;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Linq;
using System.Text;
using System.Windows.Forms;

sealed partial class TraceSeries
{
    static string Value(double n) { return n>0?n.ToString("0.#"):"—"; }
    static string Literal(string value)
    {
        return "\u0060"+(value??"").Replace('\u0060','\u2032').Replace('\r',' ').Replace('\n',' ')+"\u0060";
    }
    string PositionOf(Event item)
    {
        return IsBundle || item.Sample==null?"Событие "+item.Row:item.Sample.Location;
    }
    internal string Summary(bool anonymous,Event selected)
    {
        var summary=new StringBuilder("## sTools · Анализ FPS · "+Source);
        summary.AppendLine();
        if(!anonymous)summary.AppendLine("Приложение  "+Literal(Name));
        if(Profile!=null)summary.AppendLine("Метод  "+Profile.Title+(Limit>0?"   ·   "+Value(Limit)+" мс":""));
        summary.AppendLine();
        summary.AppendLine("- Кадров  "+(Count>0?Count.ToString("N0"):"—"));
        summary.AppendLine("- Средний FPS  "+Value(Average)+"    ·    1% Low  "+Value(Low)+"    ·    0,1% Low  "+Value(Low01));
        summary.AppendLine("- P99  "+Value(P99)+" мс    ·    Максимум  "+Value(Worst)+" мс");
        summary.AppendLine("- Событий в списке  "+SpikeCount.ToString("N0"));
        if(HasSummary)
        {
            summary.AppendLine("- Скачков в сеансе  "+Stutters.ToString("N0")+"    ·    Чистое время задержек  "+TotalStall.ToString("F1")+" мс");
            summary.AppendLine("- Сбоев звука  "+AudioGlitches+"    ·    Пропущено пауз  "+Pauses+"    ·    Вне фокуса  "+Excluded);
        }
        else if(Pauses>0)summary.AppendLine("- Пауз от двух секунд  "+Pauses);
        if(TrendSeconds>0)summary.AppendLine("- Повторяющийся интервал  "+TrendSeconds.ToString("0.##")+" с");
        if(Judder>0)summary.AppendLine("- Эпизодов неравномерного ритма  "+Judder);
        if(selected!=null)
        {
            summary.AppendLine();
            summary.AppendLine("### "+PositionOf(selected)+"   ·   "+selected.Ms.ToString("F2")+" мс");
            if(!anonymous)summary.AppendLine((IsBundle?Literal(selected.Category)+"    ":"")+Literal(selected.Title));
            if(selected.Confidence>0)summary.AppendLine("Уверенность гипотезы  "+selected.Confidence.ToString("P0"));
        }
        if(Reasons.Length>0)
        {
            summary.AppendLine();
            summary.AppendLine("### Гипотезы Stuttometer");
            int i=0;
            foreach(var reason in Reasons)
            {
                i++;
                string text=anonymous?"Группа "+i:Literal(reason.Hypothesis)+(String.IsNullOrEmpty(reason.Module)?"":"   "+Literal(reason.Module));
                summary.AppendLine("- "+text+"    ·    случаев "+reason.Count+"    ·    "+reason.TimeMs.ToString("F1")+" мс    ·    "+
                    reason.Share.ToString("0.#")+" % времени задержек    ·    уверенность "+reason.Confidence.ToString("0.#")+" %");
            }
        }
        if(!IsBundle)summary.AppendLine("\r\nCSV показывает длительности кадров. Для установления причин нужна трассировка.");
        return summary.ToString();
    }

    static void Label(Graphics g,string value,Font font,Color color,int x,int y,int width,int height)
    {
        using(var brush=new SolidBrush(color))
        using(var format=new StringFormat(StringFormatFlags.NoWrap) { LineAlignment=StringAlignment.Center,Trimming=StringTrimming.EllipsisCharacter })
            g.DrawString(value,font,brush,new RectangleF(x,y,width,height),format);
    }

    internal Bitmap Card(bool anonymous,Event selected)
    {
        var image=new Bitmap(1200,674,PixelFormat.Format32bppArgb);
        try
        {
            using(var g=Graphics.FromImage(image))
            using(var title=new Font("Segoe UI",39,FontStyle.Bold,GraphicsUnit.Pixel))
            using(var metric=new Font("Segoe UI",34,FontStyle.Bold,GraphicsUnit.Pixel))
            using(var label=new Font("Segoe UI",23,FontStyle.Regular,GraphicsUnit.Pixel))
            using(var sub=new Font("Segoe UI",20,FontStyle.Regular,GraphicsUnit.Pixel))
            using(var grid=new Pen(MediaStyle.Edge))
            using(var accent=new SolidBrush(MediaStyle.Accent))
            using(var normal=new SolidBrush(MediaStyle.Dark?Color.FromArgb(78,182,172):Color.Teal))
            {
                g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
                g.SmoothingMode=SmoothingMode.AntiAlias;
                g.Clear(MediaStyle.Surface);
                g.FillEllipse(accent,44,40,17,17);
                Label(g,"sTools   /   Анализ FPS   /   "+Source,label,MediaStyle.Sub,75,28,1080,39);
                string identity=anonymous ? (selected==null?"Сводка сеанса":"Отдельное событие") : Name;
                Label(g,identity,title,MediaStyle.Text,40,76,1120,62);
                string[] headings={"Средний FPS","1% Low","0,1% Low","Пик, мс","События"};
                string[] numbers={Value(Average),Value(Low),Value(Low01),Value(Worst),SpikeCount.ToString("N0")};
                for(int i=0;i<5;++i)
                {
                    int x=44+i*225;
                    MediaStyle.Pill(g,new Rectangle(x,157,212,109),18,MediaStyle.Field,MediaStyle.Edge);
                    Label(g,headings[i],sub,MediaStyle.Sub,x+14,168,184,30);
                    Label(g,numbers[i],metric,i==4?MediaStyle.Accent:MediaStyle.Text,x+14,198,184,55);
                }
                Recording.Frame[] frames=Frames;
                if(selected!=null)
                {
                    if(IsBundle && selected.Frames!=null && selected.Frames.Length>0)frames=selected.Frames;
                    else if(!IsBundle)
                    {
                        int position=Array.FindIndex(Frames,x=>x.Row==selected.Row);
                        if(position>=0)frames=Frames.Skip(Math.Max(0,position-75)).Take(151).ToArray();
                    }
                }
                if(frames.Length>0)
                {
                    bool events=IsBundle && ReferenceEquals(frames,Frames);
                    string chartTitle=events?"Длительность событий":"Длительность кадров";
                    double max=Math.Max(.01,frames.Max(f=>f.Ms));
                    Label(g,chartTitle+"   ·   до "+max.ToString("0.##")+" мс",label,MediaStyle.Text,42,284,1110,39);
                    int[] indices=TraceChart.Maxima(frames,0,frames.Length-1,230);
                    float step=1110f/indices.Length;
                    for(int i=0;i<4;i++)g.DrawLine(grid,44,337+52*i,1154,337+52*i);
                    for(int i=0;i<indices.Length;i++)
                    {
                        var frame=frames[indices[i]];
                        float height=Math.Max(2,(float)(156*frame.Ms/max));
                        float width=Math.Min(36,Math.Max(1,step-1));
                        bool highlighted=events?selected==null || selected.Row==frame.Row:IsBundle?frame.Trigger || frame.Stall || frame.Spike:Marked.Contains(frame.Row);
                        g.FillRectangle(highlighted?accent:normal,44+(i+.5f)*step-width/2,493-height,width,height);
                    }
                }
                else
                {
                    Label(g,"Сводка без покадровой записи",label,MediaStyle.Sub,44,284,1110,36);
                    int i=0;
                    foreach(var cause in Reasons.Take(3))
                    {
                        int y=333+50*i++;
                        string text=anonymous?"Группа "+i:cause.Hypothesis+"   "+cause.Module;
                        Label(g,text,label,MediaStyle.Text,44,y,710,38);
                        Label(g,cause.TimeMs.ToString("F1")+" мс   ·   "+cause.Share.ToString("0.#")+" %",label,MediaStyle.Accent,776,y,375,38);
                    }
                }
                string major=selected!=null ? PositionOf(selected)+"    ·    "+selected.Ms.ToString("F2")+" мс"+
                    (selected.Confidence>0?"    ·    уверенность "+selected.Confidence.ToString("P0"):"") :
                    (Count>0?"Кадров  "+Count.ToString("N0"):"Нет общей сводки FPS")+
                    (HasSummary?"    ·    Задержки  "+TotalStall.ToString("F1")+" мс":"")+(Judder>0?"    ·    Нарушений ритма  "+Judder:"");
                Label(g,major,label,MediaStyle.Text,42,524,1110,44);
                string minor=selected!=null && !anonymous?(IsBundle?selected.Category+"    ·    ":"")+selected.Title:
                    Reasons.Length>0 && !anonymous?"Гипотеза    "+Reasons[0].Hypothesis+"    "+Reasons[0].Module:
                    IsBundle?"Гипотезы основаны на событиях трассировки.":"По данным CSV причину задержки определить нельзя.";
                Label(g,minor,sub,MediaStyle.Sub,42,572,1110,40);
                Label(g,anonymous?"Без имён приложений и драйверов":"Содержит названия приложений или текст отчёта",sub,MediaStyle.Accent,42,613,1110,34);
            }
            return image;
        }
        catch { image.Dispose();throw; }
    }
}

sealed class TraceSummary : Orbit
{
    readonly TraceSeries series;
    readonly TraceSeries.Event selected;
    readonly PictureBox preview=new PictureBox { Dock=DockStyle.Fill,SizeMode=PictureBoxSizeMode.Zoom,AccessibleName="Карточка отчёта" };
    readonly MediaCheck anonymous=new MediaCheck("Без имён",131,true);
    readonly MediaChoice mode=new MediaChoice("Представление",153,"Карточка","Текст");
    readonly Label state=new Label { Dock=DockStyle.Bottom,Height=34,UseMnemonic=false,AutoEllipsis=true,
        ForeColor=MediaStyle.Sub,TextAlign=ContentAlignment.MiddleLeft };
    readonly Panel body=new Panel { Dock=DockStyle.Fill };
    TraceScroll text;

    internal TraceSummary(TraceSeries data,TraceSeries.Event incident,bool redact)
    {
        series=data;
        selected=incident;
        Text=selected==null?"Сводка сеанса":"Карточка события";
        Size=new Size(963,683);
        MinimumSize=new Size(758,520);
        Padding=new Padding(17);
        var row=MediaStyle.Row();
        row.Controls.AddRange(new Control[]{mode,anonymous,
            new MediaButton("Копировать",134,Copy),
            new MediaButton("Сохранить PNG",168,Save,true),
            new MediaButton("Закрыть",94,Close)});
        body.Controls.Add(preview);
        Controls.AddRange(new Control[]{body,state,row});
        anonymous.Checked=redact;
        mode.SelectedIndexChanged+=delegate { RefreshCard(); };
        anonymous.CheckedChanged+=delegate { RefreshCard(); };
        KeyPreview=true;
        KeyDown+=(s,e)=> {
            if(e.KeyCode==Keys.Escape) { e.SuppressKeyPress=true; Close(); }
            if(e.Control && e.KeyCode==Keys.C) { e.SuppressKeyPress=true; Copy(); }
        };
        RefreshCard();
    }

    void RefreshCard()
    {
        var image=series.Card(anonymous.Checked,selected);
        var old=preview.Image;
        preview.Image=image;
        if(old!=null)old.Dispose();
        if(text!=null){body.Controls.Remove(text);text.Dispose();text=null;}
        preview.Visible=mode.SelectedIndex==0;
        if(mode.SelectedIndex==1)
        {
            text=new TraceScroll(series.Summary(anonymous.Checked,selected));
            body.Controls.Add(text);
            text.BringToFront();
        }
        state.Text=anonymous.Checked?"Имена скрыты. Ctrl + C копирует выбранное представление.":
            "В отчёте могут быть имена приложений, драйверов и другие данные исходного файла.";
    }
    void Copy()
    {
        try
        {
            if(mode.SelectedIndex==0) Clipboard.SetImage(preview.Image);
            else Clipboard.SetText(series.Summary(anonymous.Checked,selected));
            state.Text=mode.SelectedIndex==0?"Карточка скопирована.":"Текст скопирован.";
        }
        catch(Exception e) { Warn(e.Message); }
    }
    void Save()
    {
        using(var picker=new SaveFileDialog { Filter="Карточка PNG|*.png",DefaultExt="png",RestoreDirectory=true,
            FileName="sTools-FPS-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+".png",OverwritePrompt=true })
        {
            try
            {
                if(picker.ShowDialog(this)!=DialogResult.OK)return;
                string path=picker.FileName;
                if(!String.Equals(Path.GetExtension(path),".png",StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Сохраните изображение с расширением PNG.");
                string temp=path+"."+Guid.NewGuid().ToString("N")+".new";
                try
                {
                    preview.Image.Save(temp,ImageFormat.Png);
                    if(File.Exists(path))File.Replace(temp,path,null);else File.Move(temp,path);
                }
                finally { if(File.Exists(temp))File.Delete(temp); }
                state.Text="Карточка сохранена   ·   "+Path.GetFileName(path);
            }
            catch(Exception e) { Warn(e.Message); }
        }
    }
    protected override void Dispose(bool disposing)
    {
        if(disposing && preview.Image!=null){preview.Image.Dispose();preview.Image=null;}
        base.Dispose(disposing);
    }
}
