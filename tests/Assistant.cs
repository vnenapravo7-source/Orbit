// Compile as the -main:AssistantTests entry point with the layout module.
using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Windows.Forms;

partial class Tool
{
    static int checks;
    static void RunTarget(string marker)
    {
        using(var target=new Form{ Text="sTools test edit",Width=500,Height=175 })
        using(var edit=new TextBox{Dock=DockStyle.Top,Text="test ghbdtn "})
        using(var timeout=new Timer{Interval=23000})
        {
            target.Controls.Add(edit);
            target.Shown+=delegate{target.Activate();edit.Focus();edit.SelectionStart=edit.TextLength;};
            edit.TextChanged+=delegate{
                if(edit.Text=="test привет ") using(var done=System.Threading.EventWaitHandle.OpenExisting(marker)) done.Set();
            };
            timeout.Tick+=delegate{target.Close();}; timeout.Start();
            Application.Run(target);
        }
    }
    static void NativeTest()
    {
        var marker="sTools-test-"+Guid.NewGuid().ToString("N");
        using(var done=new System.Threading.EventWaitHandle(false,System.Threading.EventResetMode.ManualReset,marker))
        using(var editor=Process.Start(Application.ExecutablePath,"--target "+marker))
        using(var app=new Tool())
        {
            try
            {
                app.StartModule();
                app.SetHints(true);
                var until=DateTime.UtcNow.AddSeconds(12);
                while(DateTime.UtcNow<until && (app.tip==null || app.tip.Apply==null))
                {
                    Application.DoEvents(); System.Threading.Thread.Sleep(35);
                }
                Check(app.tip!=null && app.tip.Apply!=null && app.tip.Visible,"interactive layout hint");
                Check(app.tip.Text.Contains("привет"),"hint text");
                uint owner;
                var focused=FocusInfo(GetForegroundWindow(),out owner);
                Check(focused.focus!=IntPtr.Zero && owner==editor.Id,"tip keeps edit active");
                app.InvokeOnClick(app.tip,EventArgs.Empty);
                while(DateTime.UtcNow<until && app.running)
                {
                    Application.DoEvents(); System.Threading.Thread.Sleep(35);
                }
                Check(done.WaitOne(1200),"actual edit "+app.tip.Text);
                app.SetHints(false);
                Check(app.suggest==null && !app.tip.Visible,"turn off hints");
                Console.WriteLine("Native edit OK "+checks);
            }
            finally
            {
                app.StopModule();
                if(!editor.HasExited){editor.CloseMainWindow();editor.WaitForExit(3000);}
            }
        }
    }
    static void ReplyRecipient(string marker)
    {
        using(var target=new Form { Text="sTools reply fixture",Width=500,Height=175 })
        using(var edit=new TextBox { Dock=DockStyle.Top,Multiline=true,Height=95,Text="Привет, мир!" })
        using(var timeout=new Timer { Interval=23000 })
        {
            target.Controls.Add(edit);
            target.Shown+=delegate { target.Activate(); edit.Focus(); edit.SelectionStart=edit.TextLength; };
            edit.KeyDown+=delegate(object sender,KeyEventArgs e) {
                if(e.KeyCode!=Keys.Enter || e.Modifiers!=Keys.None) return;
                e.SuppressKeyPress=true;
                var kind=edit.Text=="Hello, world!" ? "-translated" : "-original";
                using(var sent=System.Threading.EventWaitHandle.OpenExisting(marker+kind)) sent.Set();
            };
            timeout.Tick+=delegate { target.Close(); };
            timeout.Start();
            Application.Run(target);
        }
    }

    sealed class ReplyTestContext : System.Threading.SynchronizationContext
    {
        readonly System.Collections.Concurrent.ConcurrentQueue<Action> callbacks=
            new System.Collections.Concurrent.ConcurrentQueue<Action>();
        public override void Post(System.Threading.SendOrPostCallback callback,object state)
        {
            callbacks.Enqueue(()=>callback(state));
        }
        internal void Dispatch()
        {
            Action call;
            while(callbacks.TryDequeue(out call)) call();
        }
    }

    static void PumpUntil(Func<bool> done,int milliseconds)
    {
        var deadline=DateTime.UtcNow.AddMilliseconds(milliseconds);
        while(!done() && DateTime.UtcNow<deadline)
        {
            Application.DoEvents();
            var context=System.Threading.SynchronizationContext.Current as ReplyTestContext;
            if(context!=null) context.Dispatch();
            System.Threading.Thread.Sleep(20);
        }
    }

    static void ReplyTest(string endpoint,bool changeDraft)
    {
        var marker="sTools-reply-"+Guid.NewGuid().ToString("N");
        using(var translated=new System.Threading.EventWaitHandle(false,System.Threading.EventResetMode.ManualReset,marker+"-translated"))
        using(var original=new System.Threading.EventWaitHandle(false,System.Threading.EventResetMode.ManualReset,marker+"-original"))
        using(var editor=Process.Start(Application.ExecutablePath,"--reply-recipient "+marker))
        using(var app=new Tool())
        {
            try
            {
                app.StartModule();
                System.Threading.SynchronizationContext.SetSynchronizationContext(new ReplyTestContext());
                app.translation=new TranslationOptions{Endpoint=endpoint,Language="auto"};
                var window=IntPtr.Zero;
                PumpUntil(delegate {
                    uint pid;
                    var candidate=GetForegroundWindow();
                    if(FocusInfo(candidate,out pid).focus==IntPtr.Zero || pid!=editor.Id) return false;
                    window=candidate;
                    return true;
                },9000);
                Check(window!=IntPtr.Zero,"recipient focused");
                app.ToggleReplyMode();
                PumpUntil(()=>!app.running,5500);
                Check(app.replyField!=null && app.replyHook!=IntPtr.Zero && app.replyField.text=="Привет, мир!","mode attached to draft");
                var key=System.Runtime.InteropServices.Marshal.AllocHGlobal(24);
                try
                {
                    for(int i=0;i<24;i++) System.Runtime.InteropServices.Marshal.WriteByte(key,i,0);
                    System.Runtime.InteropServices.Marshal.WriteInt32(key,13);
                    Check(app.ReplyKey(0,(IntPtr)0x100,key)==(IntPtr)1,"hold original Enter");
                    Check(app.ReplyKey(0,(IntPtr)0x101,key)==(IntPtr)1,"consume Enter release");
                }
                finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(key); }
                Check(app.queuedReply!=null,"Enter queued");
                app.PollReply();
                if(changeDraft)
                {
                    PumpUntil(()=>app.running && app.tip!=null && app.tip.Text.Contains("Перевожу"),3500);
                    Check(app.running,"request started before editing draft "+(app.tip==null ? "no status" : app.tip.Text));
                    IntPtr ignored;
                    Check(PutEditText(app.replyField.handle,0xc,IntPtr.Zero,"Новый черновик",2,250,out ignored)!=IntPtr.Zero,"changed draft during request");
                }
                PumpUntil(()=>!app.running && (changeDraft || translated.WaitOne(0)),9500);
                Check(!original.WaitOne(0),"original text never sent");
                Check(translated.WaitOne(0)!=changeDraft,(changeDraft ? "changed draft never sent" : "only translated text sent")+" "+(app.tip==null ? "no status" : app.tip.Text));
                if(changeDraft)
                {
                    var current=ReadTarget(window,false,false,false,true);
                    Check(current!=null && current.text=="Новый черновик","new draft preserved");
                }
                app.ToggleReplyMode();
                Check(app.replyField==null && app.replyHook==IntPtr.Zero,"mode leaves no hook after turning off");
                Console.WriteLine("Reply mode OK "+checks);
            }
            finally
            {
                app.StopModule();
                if(!editor.HasExited){editor.CloseMainWindow();editor.WaitForExit(3000);}
            }
        }
    }

    static void Check(bool success, string context)
    {
        checks++;
        if (!success) throw new Exception(context);
    }
    internal static void TestAssistant(string[] args)
    {
        if(args.Length==2 && args[0]=="--offline")
        {
            System.Net.ServicePointManager.SecurityProtocol=System.Net.SecurityProtocolType.SystemDefault;
            var local=new LocalTranslator(args[1]);
            try
            {
                local.Install((done,total)=>Console.WriteLine("Translation files {0}/{1}",done,total));
                Check(local.Installed,"local model and runtime files");
                string english=local.Translate("Пожалуйста, пришлите мне файл завтра.","en","ru");
                string russian=local.Translate("The meeting will start tomorrow at ten.","ru","en");
                Check(english.ToLowerInvariant().Contains("tomorrow"),"offline Russian to English");
                Check(russian.ToLowerInvariant().Contains("завтра"),"offline English to Russian");
                Console.WriteLine("Local translation OK "+checks);
            }
            finally {local.Stop(null);}
            return;
        }
        if(args.Length==2 && args[0]=="--reply-recipient") { ReplyRecipient(args[1]); return; }
        if(args.Length>=2 && args[0]=="--reply") { ReplyTest(args[1],args.Contains("--change")); return; }
        if(args.Contains("--target")) {RunTarget(args[1]); return;}
        if(args.Contains("--edits")) {NativeTest(); return;}
        if(args.Length==2 && args[0]=="--translate-request")
        {
            var result=TranslateRequest(TranslationEndpoint(args[1]),"Привет, мир!","en");
            Check(result=="Hello, world!","UTF-8 request and response");
            Console.WriteLine("Translation request OK");
            return;
        }
        if(args.Contains("--settings"))
        {
            using(var app=new Tool())
            {
                app.StartModule();
                try
                {
                    Check(app.tabs.Select(t=>t.Text).SequenceEqual(new[]{"Раскладка","Перевод"}),"settings tabs");
                    app.Switch(1);
                    Check(!app.GetType().Assembly.GetManifestResourceNames().Contains("sTools.manifest.json"),
                        "browser extension is not bundled");
                    Console.WriteLine("Assistant settings OK "+checks);
                    if(args.Contains("--show"))
                    {
                        using(var close=new Timer{Interval=14000})
                        {
                            close.Tick+=delegate { app.Close(); Application.ExitThread(); };
                            close.Start();
                            Application.Run(app);
                        }
                    }
                }
                finally { app.StopModule(); }
            }
            return;
        }
        Check(ReplyLanguage("auto")=="en" && ReplyLanguage("de")=="de","outgoing target language");
        Check(AlreadyInReplyLanguage("auto","Hello") && !AlreadyInReplyLanguage("auto","Привет") &&
              !AlreadyInReplyLanguage("de","Hello"),"outgoing language bypass");
        Check(TargetLanguage("auto","привет world")=="en","auto RU→EN");
        Check(TargetLanguage("auto","hello!")=="ru","auto EN→RU");
        Check(TargetLanguage("de","привет")=="de","explicit language");
        foreach(var url in new[]{"https://example.org/api/translate","http://127.0.0.1:5000/translate"})
            Check(TranslationEndpoint(url).AbsoluteUri==url,"translation endpoint "+url);
        foreach(var url in new[]{"http://example.org/translate","https://u@a.example/translate",
                                  "https://a.example/translate?k=x","https://a.example/detect"})
        {
            try { TranslationEndpoint(url); throw new Exception("allowed unsafe address "+url); }
            catch(FormatException) { Check(true,"reject translation endpoint "+url); }
        }
        foreach (var value in new[]{"ghbdtn","ghbdtn ","ghbdtn   "})
        {
            string input="test "+value;
            Check(WordStart(input,input.Length)==5, "word near caret");
            Check(Hint(value)=="привет", "suggestion after space");
            Check(Swap(value)==value.Replace("ghbdtn","привет"),"preserve delimiter");
        }
        foreach (var value in new[]{"ghbdtn\t","ghbdtn\n","ghbdtn    ","  "})
            Check(WordStart(value,value.Length)==value.Length, "do not cross whitespace");
        bool automatic,backspace;
        ParseLayoutPreference("1",out automatic,out backspace);
        Check(automatic && !backspace,"retain the previous auto-layout setting");
        ParseLayoutPreference(LayoutPreference(false,true),out automatic,out backspace);
        Check(!automatic && backspace,"remember the Backspace preference while autocorrection is off");
        var correction=new Target{window=(IntPtr)1,handle=(IntPtr)2,plain=true,text="привет ",start=5,end=12,selection=12,selectionEnd=12};
        var after=AfterBackspace(correction);
        Check(after!=null && after.text=="привет" && after.end==11 && after.selection==11 && after.start==5,
            "undo uses the word and caret after the editor deletes the delimiter");
        var wrong=new Target{window=correction.window,handle=correction.handle,plain=true,text="приве",start=5,end=10,selection=10,selectionEnd=10};
        Check(!Match(after,wrong),"repeated Backspace cannot replace a different selection or word");
        Console.WriteLine("Assistant tests "+checks);
        if (!args.Contains("--view")) return;
        using(var app=new Tool())
        {
            app.StartModule();
            try { Application.Run(app); }
            finally { app.StopModule(); }
        }
    }
}
class AssistantTests {
    [STAThread] static int Main(string[] args) {
        try {
            Application.EnableVisualStyles();
            Console.SetError(new StreamWriter(Console.OpenStandardError(),new System.Text.UTF8Encoding(false)){AutoFlush=true});
            Tool.TestAssistant(args);
            return 0;
        } catch(Exception error) {Console.Error.WriteLine(error); return 1;}
    }
}
