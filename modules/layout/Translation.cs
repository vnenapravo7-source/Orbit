using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

partial class Tool
{
    readonly string translationPath=Path.Combine(Root,"translation.json");
    readonly LocalTranslator localTranslator=new LocalTranslator(Root);
    TranslationOptions translation=new TranslationOptions();
    Task localTranslationInstall;

    sealed class TranslationOptions
    {
        public bool PreviewSelection { get; set; }
    }

    void TranslationSettings()
    {
        Tab("Перевод",110);
        if(File.Exists(translationPath))
        {
            try { translation=serializer.Deserialize<TranslationOptions>(File.ReadAllText(translationPath))??translation; }
            catch(Exception e) { Row(Description("Настройки перевода не прочитаны. "+e.Message)); }
        }
        ShortcutRow(Keys.P,"Перевод ответа перед отправкой","Включите режим в поле сообщения, напишите ответ и нажмите Enter. Повторное нажатие хоткея выключает режим.");
        ShortcutRow(Keys.Y,"Перевести набранное","Перевод заменит текст текущей строки до курсора.");
        ShortcutRow(Keys.R,"Перевести выделение","Перевод заменит выделенный текст. Для чтения результата включите предпросмотр.");
        ShortcutRow(Keys.O,"Перевести область экрана","Выделите область мышью. Распознанный текст будет переведён автоматически.");
        var preview=new MediaCheck("Показывать перевод выделения в окне",Line-26){Checked=translation.PreviewSelection};
        preview.CheckedChanged+=delegate {
            var value=new TranslationOptions{PreviewSelection=preview.Checked};
            try {Write(translationPath,serializer.Serialize(value));translation=value;}
            catch(Exception ex){Info(ex.Message);}
        };
        Row(preview);
        Row(Description(String.Format("Перевод RU ↔ EN выполняется на компьютере. Модели и движок ({0:F0} МиБ) скачаются при первом переводе.",
            LocalTranslator.DownloadBytes/1048576d),52));
    }

    async Task EnsureTranslation()
    {
        if(localTranslator.Installed)return;
        if(localTranslationInstall==null)
        {
            Note("Загружаю модели перевода RU ↔ EN…");
            localTranslationInstall=Task.Run(()=>localTranslator.Install((done,total)=>{}));
        }
        try {await localTranslationInstall;}
        finally {localTranslationInstall=null;}
    }

    void RegisterTranslation()
    {
        Hotkey(Keys.P,ToggleReplyMode);
        Hotkey(Keys.Y,()=>Translate(Keys.Y));
        Hotkey(Keys.R,()=>Translate(Keys.R));
        Hotkey(Keys.O,()=>Translate(Keys.O));
    }

    static string TargetLanguage(string requested,string text)
    {
        if(!String.IsNullOrEmpty(requested) && requested!="auto") return requested;
        int cyrillic=0,latin=0;
        foreach(char ch in text)
        {
            if((ch>='А' && ch<='я') || ch=='Ё' || ch=='ё') cyrillic++;
            else if((ch>='a' && ch<='z') || (ch>='A' && ch<='Z')) latin++;
        }
        return cyrillic>0 && cyrillic>=latin ? "en" : "ru";
    }

    string TranslateWith(string text,string language)
    {
        return localTranslator.Translate(text,language,TargetLanguage("auto",text)=="en"?"ru":"en");
    }

    Form translationResult;
    void ShowTranslation(string text)
    {
        if(translationResult!=null)translationResult.Close();
        var area=Screen.FromPoint(Cursor.Position).WorkingArea;
        int width=Math.Min(440,area.Width-20);
        int height=Math.Min(310,Math.Max(166,100+TextRenderer.MeasureText(text,Font,
            new Size(width-40,210),TextFormatFlags.WordBreak|TextFormatFlags.NoPrefix).Height));
        height=Math.Min(height,area.Height-20);
        var point=Cursor.Position;
        var result=new Form { Text="sTools · Перевод",AccessibleName="Перевод",TopMost=true,
            ShowInTaskbar=false,FormBorderStyle=FormBorderStyle.None,StartPosition=FormStartPosition.Manual,
            Size=new Size(width,height),Padding=new Padding(14,10,14,10),Font=Font,BackColor=MediaStyle.Surface,
            ForeColor=MediaStyle.Text,Location=new Point(
                Math.Max(area.Left+10,Math.Min(point.X,area.Right-width-10)),
                Math.Max(area.Top+10,Math.Min(point.Y+12,area.Bottom-height-10))) };
        translationResult=result;
        result.FormClosed+=delegate { if(translationResult==result)translationResult=null; };
        var body=new TextBox {Text=text,ReadOnly=true,Multiline=true,ScrollBars=ScrollBars.Vertical,
            Dock=DockStyle.Fill,BorderStyle=BorderStyle.None,BackColor=MediaStyle.Field,
            ForeColor=MediaStyle.Text,AccessibleName="Результат перевода"};
        var actions=new FlowLayoutPanel {Dock=DockStyle.Bottom,Height=42,Padding=new Padding(0,5,0,0)};
        var copy=new MediaButton("Копировать",136,delegate {
            try { Clipboard.SetText(text);result.Close(); }
            catch(System.Runtime.InteropServices.ExternalException) { Note("Буфер обмена занят. Повторите копирование."); }
        },true);
        var close=new MediaButton("Закрыть",87,result.Close) {DialogResult=DialogResult.Cancel};
        actions.Controls.Add(copy);
        actions.Controls.Add(close);
        result.Controls.Add(body);
        result.Controls.Add(actions);
        result.Controls.Add(new Label {Text="Перевод",Dock=DockStyle.Top,Height=27,TextAlign=ContentAlignment.TopLeft});
        result.AcceptButton=copy;
        result.CancelButton=close;
        result.Shown+=delegate { body.Select(0,0);copy.Focus(); };
        result.Paint+=(s,e)=>MediaStyle.Pill(e.Graphics,new Rectangle(1,1,result.Width-3,result.Height-3),
            14,result.BackColor,MediaStyle.Edge);
        MediaStyle.ShapeWindow(result,14);
        result.Show();
    }

    async void Translate(Keys key)
    {
        if(running || stopping) return;
        running=true;
        try
        {
            var options=translation;
            var window=GetForegroundWindow();
            for(int i=0;i<100 && !HotkeyReleased(key);i++) await Task.Delay(10);
            if(stopping || !HotkeyReleased(key) || window!=GetForegroundWindow()) return;
            Target target=null;
            string source;
            if(key==Keys.O)
            {
                using(var region=new TranslationRegion(Screen.FromPoint(Cursor.Position).Bounds))
                {
                    if(region.ShowDialog()!=DialogResult.OK) return;
                    using(var image=region.SelectedImage()) source=await Task.Run(()=>ReadScreenText(image));
                }
            }
            else
            {
                target=await Snapshot(window,false,key==Keys.Y);
                source=target==null ? null : target.text;
            }
            if(String.IsNullOrWhiteSpace(source))
            {
                Note(key==Keys.O ? "В области не найден текст." : "Выделите текст или поставьте курсор после строки. Убедитесь, что поле ввода поддерживает выделение.");
                return;
            }
            if(source.Length>8000) throw new FormatException("За один раз можно перевести до 8000 символов.");
            if(stopping || (key!=Keys.O && window!=GetForegroundWindow())) return;
            await EnsureTranslation();
            if(stopping || (key!=Keys.O && window!=GetForegroundWindow()))return;
            var translated=await Task.Run(()=>TranslateWith(source.Trim(),TargetLanguage("auto",source)));
            if(stopping) return;
            if(key==Keys.Y || key==Keys.R && !options.PreviewSelection && target.writable) await Apply(target,translated);
            else ShowTranslation(translated);
        }
        catch(Exception e) { if(!stopping) Note(e.Message); }
        finally { running=false; }
    }
}
