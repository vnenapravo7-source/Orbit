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
            app.meetingPath=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N")+".json");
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
    static void Check(bool success, string context)
    {
        checks++;
        if (!success) throw new Exception(context);
    }
    internal static void TestAssistant(string[] args)
    {
        if(args.Contains("--target")) {RunTarget(args[1]); return;}
        if(args.Contains("--edits")) {NativeTest(); return;}
        var before = new DateTime(2028,2,28,21,30,0);
        foreach (var value in new[]{"ghbdtn","ghbdtn ","ghbdtn   "})
        {
            string input="test "+value;
            Check(WordStart(input,input.Length)==5, "word near caret");
            Check(Hint(value)=="привет", "suggestion after space");
            Check(Swap(value)==value.Replace("ghbdtn","привет"),"preserve delimiter");
        }
        foreach (var value in new[]{"ghbdtn\t","ghbdtn\n","ghbdtn    ","  "})
            Check(WordStart(value,value.Length)==value.Length, "do not cross whitespace");
        foreach (var phrase in new[]{"завтра в 15:10","29.02 в 15:10", "29 февраля в 15:10", "2028-02-29 15:10", "tomorrow 15:10"})
            Check(ParseMeeting(phrase, before)==new DateTime(2028,2,29,15,10,0),phrase);
        Check(ParseMeeting("послезавтра в 09:00",before)==new DateTime(2028,3,1,9,0,0), "day after tomorrow");
        Check(ParseMeeting("приходи на встречу 23:10",before)==before.Date.AddHours(23).AddMinutes(10),"future today");
        Check(ParseMeeting("в пятницу в 8:30",before)==new DateTime(2028,3,3,8,30,0),"weekday");
        Check(ParseMeeting("встреча 2029-01-02T22:15",before)==new DateTime(2029,1,2,22,15,0), "ISO local date and time");
        Check(!ParseMeeting("2029-02-29T22:15",before).HasValue && !ParseMeeting("2029-01-02T22:15Z",before).HasValue,
            "do not fall back to today for invalid dates or UTC");
        Check(ParseMeeting("29 февраля в 9:15",new DateTime(2027,12,31))==new DateTime(2028,2,29,9,15,0), "upcoming leap day");
        Check(ParseMeeting("1 января в 9:15",new DateTime(2028,12,31))==new DateTime(2029,1,1,9,15,0), "next year");
        foreach(var text in new[]{"сегодня 10:00","30.02.2028 22:00","2028-02-31 22:00","встреча завтра", "не дата 32:32",
                                   "в 22:00 UTC", "21:45 GMT+2", "послезавтра 25:00", "01.01.2020 10:00", "22:01 и 22:02"})
            Check(!ParseMeeting(text,before).HasValue, "ambiguous or invalid input "+text);
        var now = before.ToUniversalTime();
        var meeting = new Meeting {Time = now.AddMinutes(25).Ticks, Minutes=10, Title="Стендап"};
        Check(!meeting.Due(now), "not due yet");
        Check(meeting.Due(now.AddMinutes(15)), "due at exact reminder time");
        Check(meeting.Due(now.AddMinutes(27)), "wake from sleep");
        Check(!meeting.Due(now.AddMinutes(90)), "skip stale reminder");
        Check(!meeting.Sent, "not sent initially");
        meeting.Sent=true;
        Check(!meeting.Due(now.AddMinutes(16)), "fires only once");
        Check(!new Meeting{Time=long.MaxValue,Minutes=5,Title="a"}.Valid, "reject time overflow");
        Check(!new Meeting{Time=now.Ticks,Minutes=-1,Title="a"}.Valid, "reject offset");
        Check(!new Meeting{Time=now.Ticks,Minutes=5,Title="a\r\nb"}.Valid, "reject newline");
        Check(!new Meeting{Time=now.Ticks,Minutes=5,Title=new string('a',1000)}.Valid, "limit title");
        Console.WriteLine("Assistant tests "+checks);
        if (!args.Contains("--view") && !args.Contains("--notify")) return;
        using (var app = new Tool()) {
            app.meetingPath=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N")+".json");
            try {
                app.StartModule();
                if (args.Contains("--notify"))
                {
                    var a = new Meeting {Time=DateTime.UtcNow.AddMinutes(9).Ticks, Minutes=10,Title="Командная встреча"};
                    var b = new Meeting {Time=DateTime.UtcNow.AddMinutes(40).Ticks, Minutes=5,Title="Позже"};
                    app.SaveSchedule(new System.Collections.Generic.List<Meeting>{a,b});
                    app.Hide();
                    var deadline=DateTime.UtcNow.AddSeconds(19);
                    while(DateTime.UtcNow<deadline && !a.Sent) {
                        Application.DoEvents();
                        System.Threading.Thread.Sleep(35);
                    }
                    Check(a.Sent && !b.Sent && !app.Visible, "timer continues when hidden");
                    Check(app.tip!=null && app.tip.Visible && app.tip.Text.Contains(a.Title), "notice");
                    var persisted=app.json.Deserialize<Meeting[]>(File.ReadAllText(app.meetingPath));
                    Check(persisted.Length==2 && persisted[0].Sent && !persisted[1].Sent,"state on disk");
                    app.SaveSchedule(new System.Collections.Generic.List<Meeting>());
                    Check(app.nextMeeting==null, "no timer when empty");
                    Console.WriteLine("Background reminder OK "+checks);
                    return;
                }
                app.PrepareMeeting(DateTime.Now.AddDays(1));
                var timer=app.Every(120000, Application.ExitThread);
                Application.Run();
                timer.Dispose();
            } finally {app.StopModule(); if (File.Exists(app.meetingPath)) File.Delete(app.meetingPath);}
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
