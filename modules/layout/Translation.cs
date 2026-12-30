using System;
using System.Drawing;
using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

partial class Tool
{
    readonly string translationPath=Path.Combine(Root,"translation.json");
    TranslationOptions translation=new TranslationOptions();

    sealed class TranslationOptions
    {
        public string Endpoint { get; set; }
        public string Language { get; set; }
    }

    static Uri TranslationEndpoint(string address)
    {
        Uri uri;
        if(!Uri.TryCreate(address,UriKind.Absolute,out uri) ||
           (uri.Scheme!="https" && !(uri.Scheme=="http" && uri.IsLoopback)) ||
           uri.UserInfo.Length!=0 || uri.Fragment.Length!=0 || uri.Query.Length!=0 ||
           !uri.AbsolutePath.EndsWith("/translate",StringComparison.Ordinal))
            throw new FormatException("Укажите URL LibreTranslate, заканчивающийся на /translate. Для удалённого сервера нужен HTTPS.");
        return uri;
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
        ShortcutRow(Keys.Y,"Перевести набранное","Поставьте курсор после текста в поле ввода. Перевод заменит текст текущей строки до курсора.");
        ShortcutRow(Keys.R,"Перевести выделение","Выделите фразу и нажмите сочетание. Перевод откроется в отдельном окне.");
        ShortcutRow(Keys.O,"Перевести область экрана","Выделите область мышью. Распознанный текст будет переведён автоматически.");
        var endpoint=Entry("URL LibreTranslate",Line-26,2048);
        endpoint.Text=translation.Endpoint??"";
        var language=Entry("Код языка перевода",132,12);
        language.Text=translation.Language??"auto";
        Row(Title("Сервер LibreTranslate"));
        Row(new MediaInput(endpoint));
        Row(Description("Укажите полный адрес /translate. Текст отправляется по команде перевода или по Enter в режиме ответа. Можно указать локальный сервер.",46));
        Row(new MediaInput(language),MediaStyle.Label("auto — RU ↔ EN, или код языка, например de",462));
        Row(Choose("Сохранить",140,delegate {
            string target=language.Text.Trim().ToLowerInvariant();
            if(!System.Text.RegularExpressions.Regex.IsMatch(target,@"^(auto|[a-z]{2,3}(-[a-z]{2,4})?)$"))
                throw new FormatException("Укажите код языка или auto.");
            var address=endpoint.Text.Trim();
            var value=new TranslationOptions{
                Endpoint=address.Length==0 ? "" : TranslationEndpoint(address).AbsoluteUri,Language=target
            };
            Write(translationPath,serializer.Serialize(value));
            translation=value;
            Info(address.Length==0 ? "Перевод отключён" : "Настройки перевода сохранены");
        },true));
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

    static string TranslateRequest(Uri uri,string text,string language)
    {
        var json=new System.Web.Script.Serialization.JavaScriptSerializer{MaxJsonLength=131072};
        var bytes=Encoding.UTF8.GetBytes(json.Serialize(new {q=text,source="auto",target=language,format="text"}));
        var request=(HttpWebRequest)WebRequest.Create(uri);
        request.Method="POST";
        request.AllowAutoRedirect=false;
        request.ContentType="application/json; charset=utf-8";
        request.ContentLength=bytes.Length;
        request.Timeout=13000;
        request.ReadWriteTimeout=8000;
        using(var body=request.GetRequestStream()) body.Write(bytes,0,bytes.Length);
        using(var response=(HttpWebResponse)request.GetResponse())
        using(var input=response.GetResponseStream())
        using(var reader=new StreamReader(input,Encoding.UTF8))
        {
            if(response.StatusCode!=HttpStatusCode.OK) throw new IOException("Сервер не вернул перевод.");
            var buffer=new char[4096];
            var content=new StringBuilder();
            int size;
            while((size=reader.Read(buffer,0,buffer.Length))>0)
            {
                if(content.Length+size>131072) throw new IOException("Слишком большой ответ сервера.");
                content.Append(buffer,0,size);
            }
            var value=json.Deserialize<System.Collections.Generic.Dictionary<string,object>>(content.ToString());
            object translated;
            if(value==null || !value.TryGetValue("translatedText",out translated) ||
               String.IsNullOrWhiteSpace(translated as string))
                throw new IOException("В ответе сервера отсутствует перевод.");
            return (string)translated;
        }
    }

    Form translationResult;
    void ShowTranslation(string text)
    {
        if(translationResult!=null) translationResult.Close();
        var result=new Form{
            Text="sTools · Перевод",Width=550,Height=245,MinimumSize=new Size(320,180),
            StartPosition=FormStartPosition.CenterScreen,BackColor=MediaStyle.Surface,ForeColor=MediaStyle.Text,
            Font=Font,TopMost=true
        };
        translationResult=result;
        result.FormClosed+=delegate { if(translationResult==result) translationResult=null; };
        result.Controls.Add(new TextBox {
            Text=text,ReadOnly=true,Multiline=true,ScrollBars=ScrollBars.Vertical,Dock=DockStyle.Fill,
            BackColor=MediaStyle.Field,ForeColor=MediaStyle.Text,AccessibleName="Перевод"
        });
        var copy=new MediaButton("Копировать",150,delegate { Clipboard.SetText(text); });
        copy.Dock=DockStyle.Bottom;
        copy.AccessibleName="Копировать перевод";
        result.Controls.Add(copy);
        result.Show();
    }

    async void Translate(Keys key)
    {
        if(running || stopping) return;
        running=true;
        try
        {
            if(String.IsNullOrWhiteSpace(translation.Endpoint))
            {
                Note("Укажите адрес LibreTranslate в разделе «Перевод».");
                return;
            }
            var endpoint=TranslationEndpoint(translation.Endpoint);
            string language=translation.Language;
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
                Note(key==Keys.O ? "В области не найден текст." : "Выделите текст или поставьте курсор после строки. Для сайтов доступно расширение.");
                return;
            }
            if(source.Length>8000) throw new FormatException("За один раз можно перевести до 8000 символов.");
            if(stopping || (key!=Keys.O && window!=GetForegroundWindow())) return;
            var translated=await Task.Run(()=>TranslateRequest(endpoint,source.Trim(),TargetLanguage(language,source)));
            if(stopping) return;
            if(key==Keys.Y) await Apply(target,translated);
            else ShowTranslation(translated);
        }
        catch(Exception e) { if(!stopping) Note(e.Message); }
        finally { running=false; }
    }
}
