using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

partial class Tool
{
    Target replyField;
    IntPtr replyHook;
    KeyboardEvent replyCallback;
    Timer replyWatch;
    bool replyKeyHeld;
    Target queuedReply;

    static bool SameReplyField(Target expected,Target current)
    {
        if(current==null || current.window!=expected.window || current.handle!=expected.handle ||
           current.plain!=expected.plain) return false;
        return expected.plain || SameAccessibleElement(expected,current);
    }

    bool ReplyHasFocus(Target field)
    {
        if(field==null || GetForegroundWindow()!=field.window) return false;
        uint process;
        return FocusInfo(field.window,out process).focus==field.handle;
    }

    void StopReplyMode()
    {
        replyField=null;
        queuedReply=null;
        if(replyWatch!=null) { replyWatch.Stop(); replyWatch.Dispose(); replyWatch=null; }
        if(!replyKeyHeld) ReleaseReplyHook();
    }

    void ReleaseReplyHook()
    {
        if(replyHook==IntPtr.Zero) return;
        UnhookWindowsHookEx(replyHook);
        replyHook=IntPtr.Zero;
    }

    async void ToggleReplyMode()
    {
        if(replyField!=null)
        {
            StopReplyMode();
            Note("Перевод ответа выключен");
            return;
        }
        if(running || stopping) return;
        running=true;
        try
        {
            if(String.IsNullOrWhiteSpace(translation.Endpoint))
            {
                Note("Укажите адрес LibreTranslate в разделе «Перевод».");
                return;
            }
            TranslationEndpoint(translation.Endpoint);
            var window=GetForegroundWindow();
            for(int i=0;i<100 && !HotkeyReleased(Keys.P);i++) await Task.Delay(10);
            if(stopping || !HotkeyReleased(Keys.P) || window!=GetForegroundWindow()) return;

            var field=await Snapshot(window,false,false,true);
            if(stopping || !ReplyHasFocus(field))
            {
                if(!stopping) Note("Включите режим в поддерживаемом поле сообщения. На сайтах используйте расширение.");
                return;
            }
            if(replyHook==IntPtr.Zero)
            {
                replyCallback=ReplyKey;
                replyHook=SetWindowsHookEx(13,replyCallback,GetModuleHandle(null),0);
                if(replyHook==IntPtr.Zero)
                    throw new Win32Exception(Marshal.GetLastWin32Error(),"Windows не разрешила перехват Enter.");
            }
            replyField=field;
            replyWatch=Every(250,PollReply);
            Note("Перевод ответа включён. Напишите сообщение и нажмите Enter.",field.position);
        }
        catch(Exception e) { StopReplyMode(); if(!stopping) Note(e.Message); }
        finally { running=false; }
    }

    void PollReply()
    {
        if(!ReplyHasFocus(replyField))
        {
            StopReplyMode();
            return;
        }
        var field=queuedReply;
        if(field==null) return;
        queuedReply=null;
        if(!running && !stopping) SendTranslatedReply(field);
    }

    IntPtr ReplyKey(int code,IntPtr message,IntPtr data)
    {
        if(code<0 || Marshal.ReadInt32(data)!=13 || (Marshal.ReadInt32(data,8)&0x10)!=0)
            return CallNextHookEx(replyHook,code,message,data);

        if(message==(IntPtr)0x100 && (replyKeyHeld || CurrentModifiers()==0 && ReplyHasFocus(replyField)))
        {
            replyKeyHeld=true;
            return (IntPtr)1;
        }
        if(message==(IntPtr)0x101 && replyKeyHeld)
        {
            replyKeyHeld=false;
            var field=replyField;
            if(field==null) ReleaseReplyHook();
            else if(!running && !stopping)
            {
                queuedReply=field;
                try { BeginInvoke((Action)PollReply); }
                catch(InvalidOperationException) {}
            }
            return (IntPtr)1;
        }
        return CallNextHookEx(replyHook,code,message,data);
    }

    static string ReplyLanguage(string requested)
    {
        return String.IsNullOrEmpty(requested) || requested=="auto" ? "en" : requested;
    }

    static bool AlreadyInReplyLanguage(string requested,string text)
    {
        return ReplyLanguage(requested)=="en" && !Regex.IsMatch(text,"[а-яА-ЯёЁ]");
    }

    async void SendTranslatedReply(Target field)
    {
        if(running || stopping || !ReferenceEquals(replyField,field)) return;
        running=true;
        try
        {
            var draft=await Snapshot(field.window,false,false,true);
            RequireReplyField(field,draft);
            var text=draft.text.Trim();
            if(text.Length>8000) throw new FormatException("За один раз можно перевести до 8000 символов.");

            string expected=draft.text;
            var options=translation;
            if(text.Length>0 && !AlreadyInReplyLanguage(options.Language,text))
            {
                Note("Перевожу ответ…",draft.position);
                var uri=TranslationEndpoint(options.Endpoint);
                var translated=await Task.Run(()=>TranslateRequest(uri,text,ReplyLanguage(options.Language)));
                RequireReplyField(field,await Snapshot(field.window,false,false,true));
                if(CurrentModifiers()!=0)
                    throw new InvalidOperationException("Сочетание клавиш изменилось. Нажмите Enter ещё раз.");
                await Apply(draft,translated);
                expected=translated;
            }

            var verified=await Snapshot(field.window,false,false,true);
            RequireReplyField(field,verified);
            if(!String.Equals(verified.text,expected,StringComparison.Ordinal))
                throw new InvalidOperationException("Черновик изменился. Проверьте текст и нажмите Enter ещё раз.");
            if(CurrentModifiers()!=0 || GetAsyncKeyState(13)<0 || replyKeyHeld)
                throw new InvalidOperationException("Отпустите клавиши и нажмите Enter ещё раз.");
            // Address the original field explicitly, even if another window
            // becomes foreground before its message loop receives Enter.
            const int enterDown=0x001c0001;
            const int enterUp=unchecked((int)0xc01c0001);
            if(!PostMessage(field.handle,0x100,(IntPtr)13,(IntPtr)enterDown))
                throw new Win32Exception(Marshal.GetLastWin32Error(),"Поле отклонило Enter.");
            if(!PostMessage(field.handle,0x101,(IntPtr)13,(IntPtr)enterUp))
                System.Diagnostics.Trace.TraceWarning("Поле отклонило отпускание Enter.");
        }
        catch(Exception e)
        {
            if(!stopping && ReferenceEquals(replyField,field))
                Note("Enter не передан. "+e.Message,field.position);
        }
        finally { running=false; }
    }

    void RequireReplyField(Target field,Target current)
    {
        if(stopping || !ReferenceEquals(replyField,field) ||
           !SameReplyField(field,current) || !ReplyHasFocus(field))
            throw new InvalidOperationException("Поле сообщения изменилось.");
    }
}
