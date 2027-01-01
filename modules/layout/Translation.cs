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
    readonly LocalTranslator localTranslator=new LocalTranslator(Root);
    TranslationOptions translation=new TranslationOptions();
    Task localTranslationInstall;

    sealed class TranslationOptions
    {
        public string Endpoint { get; set; }
        public string Language { get; set; }
        public bool Offline { get; set; }
    }

    static Uri TranslationEndpoint(string address)
    {
        if(String.IsNullOrWhiteSpace(address))return null;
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
        var endpointRow=new MediaInput(endpoint);
        var language=Entry("Код языка перевода",132,12);
        language.Text=translation.Language??"auto";
        var provider=new MediaChoice("Способ перевода",235,"Онлайн","Локально · RU ↔ EN");
        provider.SelectedIndex=translation.Offline?1:0;
        var model=MediaStyle.Label("",Line-26,32);
        MediaButton install=null;
        Action refresh=delegate {
            double size=LocalTranslator.DownloadBytes/1048576d;
            bool installed=localTranslator.Installed;
            model.Text=installed?"Файлы модели на компьютере":String.Format("Загрузка модели и движка · {0:F1} МиБ",size);
            install.Text=installed?"Проверить файлы":"Скачать модель";
            install.Visible=provider.SelectedIndex==1;
            model.Visible=provider.SelectedIndex==1;
            endpointRow.Visible=provider.SelectedIndex==0;
        };
        install=Choose("Скачать модель",172,async delegate {
            if(localTranslationInstall!=null)return;
            install.Enabled=false;
            try
            {
                var progress=new Progress<string>(message=>{if(!stopping)model.Text=message;});
                model.Text="Подготовка загрузки…";
                localTranslationInstall=Task.Run(()=>localTranslator.Install((done,total)=>
                    ((IProgress<string>)progress).Report("Файлы · "+done+" из "+total)));
                await localTranslationInstall;
                if(!stopping)Info("Модель RU ↔ EN готова. Выберите локальный перевод и сохраните настройки.");
            }
            catch(Exception ex){if(!stopping)Info(ex.Message);}
            finally {
                localTranslationInstall=null;
                if(!stopping){install.Enabled=true;refresh();}
            }
        });
        Row(Title("Перевод"));
        Row(provider);
        Row(endpointRow);
        Row(Description("Онлайн используется MyMemory или ваш LibreTranslate. Локальная модель RU ↔ EN оставляет текст на компьютере.",44));
        Row(install);
        Row(model);
        provider.SelectedIndexChanged+=delegate{refresh();};
        refresh();
        Row(new MediaInput(language),MediaStyle.Label("auto — RU ↔ EN, или код языка, например de",462));
        Row(Choose("Сохранить",140,delegate {
            string target=language.Text.Trim().ToLowerInvariant();
            if(!System.Text.RegularExpressions.Regex.IsMatch(target,@"^(auto|[a-z]{2,3}(-[a-z]{2,4})?)$"))
                throw new FormatException("Укажите код языка или auto.");
            var address=endpoint.Text.Trim();
            bool offline=provider.SelectedIndex==1;
            if(offline && target!="auto" && target!="en" && target!="ru")
                throw new FormatException("Для локального перевода выберите auto, ru или en.");
            var value=new TranslationOptions{
                Endpoint=offline || address.Length==0 ? address : TranslationEndpoint(address).AbsoluteUri,
                Language=target,Offline=offline
            };
            Write(translationPath,serializer.Serialize(value));
            translation=value;
            Info(offline ? "Выбран локальный перевод RU ↔ EN" : address.Length==0 ? "Выбран MyMemory" : "Настройки перевода сохранены");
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
        if(uri==null)return PublicTranslation(text,language);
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

    string TranslateWith(TranslationOptions options,string text,string language)
    {
        return options.Offline
            ? localTranslator.Translate(text,language,TargetLanguage("auto",text)=="en"?"ru":"en")
            : TranslateRequest(TranslationEndpoint(options.Endpoint),text,language);
    }


    static string PublicTranslation(string text,string language)
    {
        string source=TargetLanguage("auto",text)=="en"?"ru":"en";
        if(source==language)return text;
        var result=new StringBuilder(text.Length);
        int start=0;
        var chars=System.Globalization.StringInfo.ParseCombiningCharacters(text);
        int next=0;
        while(start<text.Length)
        {
            int best=-1,boundary=-1;
            for(;next<chars.Length;next++)
            {
                int end=next+1<chars.Length?chars[next+1]:text.Length;
                if(Encoding.UTF8.GetByteCount(text.Substring(start,end-start))>480)break;
                best=end;
                if(Char.IsWhiteSpace(text[end-1]))boundary=end;
            }
            if(best<=start)throw new FormatException("Слишком длинный фрагмент для MyMemory.");
            int take=best<text.Length && boundary>start?boundary:best;
            var part=text.Substring(start,take-start);
            string body=part.Trim();
            if(body.Length==0)result.Append(part);
            else
            {
                var endpoint="https://api.mymemory.translated.net/get?langpair="+
                    Uri.EscapeDataString(source+"|"+language)+"&q="+Uri.EscapeDataString(body);
                var request=(HttpWebRequest)WebRequest.Create(endpoint);
                request.UserAgent="sTools";
                request.AllowAutoRedirect=false;
                request.Timeout=13000;
                request.ReadWriteTimeout=8000;
                using(var response=(HttpWebResponse)request.GetResponse())
                using(var input=new StreamReader(response.GetResponseStream(),Encoding.UTF8))
                {
                    var buffer=new char[12001];
                    int length=input.ReadBlock(buffer,0,buffer.Length);
                    if(length>=buffer.Length)throw new IOException("Слишком большой ответ MyMemory.");
                    var json=new System.Web.Script.Serialization.JavaScriptSerializer{MaxJsonLength=12000};
                    var value=json.Deserialize<System.Collections.Generic.Dictionary<string,object>>(new string(buffer,0,length));
                    object code,data;
                    if(!value.TryGetValue("responseStatus",out code) || Convert.ToString(code)!="200" ||
                       !value.TryGetValue("responseData",out data))
                        throw new IOException("MyMemory отклонил запрос. Проверьте лимит перевода.");
                    var payload=data as System.Collections.Generic.Dictionary<string,object>;
                    object translated;
                    if(payload==null || !payload.TryGetValue("translatedText",out translated) ||
                       String.IsNullOrWhiteSpace(translated as string))
                        throw new IOException("MyMemory не вернул перевод.");
                    int prefix=part.IndexOf(body,StringComparison.Ordinal);
                    result.Append(part,0,prefix);
                    result.Append(WebUtility.HtmlDecode((string)translated));
                    result.Append(part,prefix+body.Length,part.Length-prefix-body.Length);
                }
            }
            start=take;
            if(start<text.Length)next=Array.BinarySearch(chars,start);
        }
        return result.ToString();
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
        var copy=new MediaButton("Копировать",112,delegate {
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
            var translated=await Task.Run(()=>TranslateWith(options,source.Trim(),TargetLanguage(options.Language,source)));
            if(stopping) return;
            if(key==Keys.Y) await Apply(target,translated);
            else ShowTranslation(translated);
        }
        catch(Exception e) { if(!stopping) Note(e.Message); }
        finally { running=false; }
    }
}
