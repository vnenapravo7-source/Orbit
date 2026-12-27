using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Security.Cryptography;
using Row=System.Collections.Generic.Dictionary<string,object>;

partial class Tool
{
    static readonly string TokenFile=Path.Combine(Root,"home-oauth.protected");
    static readonly byte[] Entropy=Encoding.UTF8.GetBytes("sTools home · Yandex IoT");
    HttpWebRequest pending;
    int session,attempts;
    DateTime refreshAt;
    bool connected,busy,stale;
    string connectionWarning="";

    void RestoreToken()
    {
        if(!File.Exists(TokenFile)) return;
        try
        {
            var info=new FileInfo(TokenFile);
            if(info.Length>16384 || (info.Attributes&FileAttributes.ReparsePoint)!=0)
                throw new InvalidDataException();
            byte[] plain=ProtectedData.Unprotect(File.ReadAllBytes(TokenFile),Entropy,DataProtectionScope.CurrentUser);
            try {token.Text=Encoding.UTF8.GetString(plain);}
            finally {Array.Clear(plain,0,plain.Length);}
            if(!ValidToken(token.Text)) throw new InvalidDataException();
            remember.Checked=true;
            BeginInvoke((Action)delegate{ if(!stopping) Send(null); });
        }
        catch(Exception)
        {
            token.Clear();
            Status("Не удалось открыть сохранённый вход. Введите токен снова.");
        }
    }
    void Remember(string secret)
    {
        string tmp=TokenFile+"."+Guid.NewGuid().ToString("N")+".tmp";
        byte[] raw=Encoding.UTF8.GetBytes(secret);
        try
        {
            var protectedToken=ProtectedData.Protect(raw,Entropy,DataProtectionScope.CurrentUser);
            File.WriteAllBytes(tmp,protectedToken);
            if(File.Exists(TokenFile))
            {
                if((File.GetAttributes(TokenFile)&FileAttributes.ReparsePoint)!=0)
                    throw new IOException("Недопустимый путь к файлу входа.");
                File.Replace(tmp,TokenFile,null);
            }
            else File.Move(tmp,TokenFile);
        }
        finally
        {
            Array.Clear(raw,0,raw.Length);
            if(File.Exists(tmp))File.Delete(tmp);
        }
    }
    void RemoveSaved()
    {
        try
        {
            if(File.Exists(TokenFile)) File.Delete(TokenFile);
            connectionWarning="";
        }
        catch(Exception) {connectionWarning="Не удалось удалить сохранённый вход. Проверьте права на home-oauth.protected.";}
    }
    static bool ValidToken(string text)
    {
        if (String.IsNullOrEmpty(text) || text.Length>4096) return false;
        foreach(char c in text) if(c<=32 || c>126 || c=='"' || c=='\\') return false;
        return true;
    }
    static Row Read(HttpWebRequest req,string body)
    {
        if(body!=null)
        {
            req.Method="POST";
            req.AllowWriteStreamBuffering=false;
            req.KeepAlive=false;
            req.ContentType="application/json";
            var bytes=Encoding.UTF8.GetBytes(body);
            req.ContentLength=bytes.Length;
            if(bytes.Length!=0)using(var output=req.GetRequestStream()) output.Write(bytes,0,bytes.Length);
        }
        using(var response=(HttpWebResponse)req.GetResponse())
        using(var input=new StreamReader(response.GetResponseStream()))
        {
            if((int)response.StatusCode/100!=2) throw new IOException("Неожиданный ответ Яндекса.");
            var text=new StringBuilder();
            var chunk=new char[16384];
            int n;
            while((n=input.Read(chunk,0,chunk.Length))>0)
            {
                if(text.Length+n>2097152)throw new IOException("Ответ Яндекса превышает 2 МБ.");
                text.Append(chunk,0,n);
            }
            return DecodeResponse(text.ToString(),body=="");
        }
    }
    static Row DecodeResponse(string text,bool scenario)
    {
        // A 2xx with no body can acknowledge a scenario request. It
        // doesn't confirm that each physical device changed state.
        if(scenario && String.IsNullOrWhiteSpace(text))return new Row{{"status","accepted"}};
        return new JavaScriptSerializer().Deserialize<Row>(text);
    }
    Task<Row> Request(string key,string endpoint,string body)
    {
        if(!ValidToken(key)) throw new InvalidDataException("Проверьте токен.");
        var request=(HttpWebRequest)WebRequest.Create("https://api.iot.yandex.net/v1.0/"+endpoint);
        request.UserAgent="sTools Home";
        request.AllowAutoRedirect=false;
        request.UseDefaultCredentials=false;
        request.Timeout=request.ReadWriteTimeout=12000;
        request.Headers["Authorization"]="Bearer "+key;
        pending=request;
        return Task.Run(()=>Read(request,body));
    }
    static string ErrorMessage(Exception error,out bool revoked)
    {
        revoked=false;
        var web=error as WebException;
        if(web==null)return "Не удалось обработать ответ Яндекса.";
        using(var response=web.Response as HttpWebResponse)
        {
            if(response==null)
            {
                if(web.Status==WebExceptionStatus.Timeout)return "Истекло время ожидания.";
                if(web.Status==WebExceptionStatus.SecureChannelFailure || web.Status==WebExceptionStatus.TrustFailure)
                    return "Не удалось установить защищённое соединение с Яндексом. Проверьте дату и сертификаты Windows.";
                return "Нет связи с Яндексом.";
            }
            revoked=response.StatusCode==HttpStatusCode.Unauthorized;
            if(revoked)return "Токен отклонён. Подключитесь снова.";
            if(response.StatusCode==HttpStatusCode.Forbidden)return "Проверьте права OAuth, iot:view и iot:control.";
            if((int)response.StatusCode==429)return "Лимит запросов Яндекса. Повторите позже.";
            return "Яндекс вернул HTTP "+(int)response.StatusCode+".";
        }
    }
    // A command may have reached a device even when the response was lost.
    // Retry only user/info, never a scene or a physical device action.
    async void Send(Command command,bool fromTray=false)
    {
        if(busy || stopping || command==null && confirming)return;
        string key=token.Text.Trim();
        if(!ValidToken(key)) { Status("Вставьте OAuth-токен без пробелов.");return; }
        int epoch=session;
        bool first=!connected;
        busy=true;
        UpdateControls();
        Status(command==null?"Обновление…":"Отправляю команду…");
        string notice="";
        bool confirmed=false;
        try
        {
            if(command!=null)
            {
                try
                {
                    var reply=await Request(key,command.Path,command.Body);
                    confirmed=Confirmed(reply,command) || command.Id==null && Field(reply,"status")=="accepted";
                    notice=!confirmed?"Не все действия подтверждены. ":
                        command.Id==null?"Запрос сценария принят. ":"Команда подтверждена. ";
                }
                catch(Exception ex)
                {
                    bool revoked;
                    notice=ErrorMessage(ex,out revoked)+" Команда не повторялась. ";
                    if(session!=epoch)return;
                    if(revoked) { Logout();Status(notice);return; }
                }
                if(session!=epoch)return;
                Status(notice+"Проверяю состояние…");
            }
            var data=await Request(key,"user/info",null);
            if(session!=epoch || stopping)return;
            var parsed=new HouseData(data);
            if(first && !remember.Checked) RemoveSaved();
            if(first && remember.Checked)
            {
                try {Remember(key);connectionWarning="";}
                catch(Exception) {connectionWarning="Сохранить вход не удалось. Токен действует до закрытия модуля.";}
            }
            attempts=0;connected=true;stale=false;
            refreshAt=DateTime.UtcNow.AddSeconds(30);
            ShowData(parsed);
            Status(notice+"Обновлено в "+DateTime.Now.ToString("HH:mm:ss"));
        }
        catch(Exception ex)
        {
            bool revoked;
            var web=ex as WebException;
            var reply=web==null?null:web.Response as HttpWebResponse;
            int code=reply==null?0:(int)reply.StatusCode;
            string message=ErrorMessage(ex,out revoked);
            if(session!=epoch)return;
            if(revoked) Logout();
            else
            {
                stale=connected || (remember.Checked && code!=403);
                attempts=Math.Min(4,attempts+1);
                int delay=new[]{2,5,15,30}[attempts-1];
                if(code==429) delay=60;
                refreshAt=DateTime.UtcNow.AddSeconds(delay);
                if(stale && automatic.Checked) message+=" Обновление через "+delay+" с.";
            }
            Status(notice+message);
        }
        finally
        {
            if(epoch==session && !stopping)
            {
                pending=null;busy=false;UpdateControls();
                if(fromTray && !confirmed && tray.Visible)
                    tray.ShowBalloonTip(4500,"sTools · Умный дом",notice.Trim(),System.Windows.Forms.ToolTipIcon.Warning);
            }
        }
    }
    void RefreshWhenDue()
    {
        if(!stopping && (connected || stale) && automatic.Checked && DateTime.UtcNow>=refreshAt &&
           !busy && !confirming && !quick.Visible )
            Send(null);
    }
    void AbortRequest()
    {
        session++;
        busy=false;
        if(pending!=null)pending.Abort();
        pending=null;
    }
}
