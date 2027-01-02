using System;
using System.Collections.Generic;
using System.Drawing;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using System.Windows.Forms;

static class TimerTests
{
    internal static void Check(bool success,string label)
    {
        if(!success)throw new Exception(label);
    }

    static void ForkInstall(string folder)
    {
        string profile=Path.Combine(folder,"TaskTimer");
        string fork=Path.Combine(profile,"Fork");
        string program=Path.Combine(fork,"Timer.exe");
        string script=Path.Combine(fork,"www","app.js");
        using(var package=new Portable())
        {
            string digest=Tool.PrepareFork(package,profile);
            Check(!File.Exists(Path.Combine(profile,"Timer.exe")),"upstream executable is not unpacked");
            Check(File.Exists(Path.Combine(fork,"WebView2Loader.dll")),"pinned WebView2 loader is unpacked");
            Check(File.ReadAllText(Path.Combine(fork,"www","index.html")).Contains("<dialog class=\"preset-editor\""),"preset editor inherits timer UI");
            Check(File.ReadAllText(script).Contains("forkTaskControl"),"modified task interface is used");
            File.WriteAllText(program,"partial executable");
            File.WriteAllText(script,"partial script");
            Check(Tool.PrepareFork(package,profile)==digest,"retry repairs incomplete assets");
            using(var file=File.OpenRead(program))Check(Portable.Hash(file)==digest,"installed fork digest");
            Check(File.ReadAllText(script).Contains("forkPreset"),"script is repaired");
        }
    }

    static void Storage(string folder)
    {
        string file=Path.Combine(folder,"timer-presets.json");
        var store=new TimerPresets(file);
        var items=store.Load();
        Check(items.Count==5 && items.All(TimerPresets.Valid),"five ready presets");
        items.RemoveAt(0);
        items.Add(new TimerPreset { Name="Мой фокус",Seconds=180 });
        store.Save(items);
        Check(store.Load().Last().ToString()=="Мой фокус  ·  3:00","custom preset round-trip");
        items.Clear();
        File.WriteAllText(file+".part","aborted");
        store.Save(items);
        Check(store.Load().Count==0 && !File.Exists(file+".part"),"optional empty set persists after retry");
        File.WriteAllText(file,"[] extra");
        try { store.Load();throw new Exception("malformed preset accepted"); }
        catch(ArgumentException) {}
        File.Delete(file);
    }

    static void RecoverInvalidPresets(string folder)
    {
        string profile=Path.Combine(folder,"TaskTimer");
        string fork=Path.Combine(profile,"Fork");
        string file=Path.Combine(folder,"timer-presets.json");
        ResolveEventHandler resolve=(sender,args)=>{
            string name=new AssemblyName(args.Name).Name;
            if(name!="Microsoft.Web.WebView2.Core" && name!="Microsoft.Web.WebView2.WinForms")return null;
            return Assembly.Load(File.ReadAllBytes(Path.Combine(fork,name+".dll")));
        };
        AppDomain.CurrentDomain.AssemblyResolve+=resolve;
        try { CheckInvalidPresetCases(fork,profile,file); }
        finally { AppDomain.CurrentDomain.AssemblyResolve-=resolve; }
    }

    static void CheckInvalidPresetCases(string fork,string profile,string file)
    {
        var type=Assembly.Load(File.ReadAllBytes(Path.Combine(fork,"Timer.exe"))).GetType("TimerApp.TimerForm",true);
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        var save=type.GetMethod("SaveForkPresets",flags);
        var json=new JavaScriptSerializer();
        foreach(string bad in new[]{"[{","[{\"Name\":\"\",\"Seconds\":300}]"})
        {
            File.WriteAllText(file,bad);
            using(var form=(Form)Activator.CreateInstance(type,new object[]{fork,profile}))
            {
                var presets=(System.Collections.ICollection)type.GetField("_presets",flags).GetValue(form);
                Check(presets.Count==5 && type.GetField("_presetWarning",flags).GetValue(form)!=null,
                    "invalid profile opens with the default presets and a warning");
                save.Invoke(form,new[]{json.DeserializeObject("[{\"Name\":\"\",\"Seconds\":60}]")});
                Check(File.ReadAllText(file)==bad,"invalid save preserves the original profile");
                save.Invoke(form,new[]{json.DeserializeObject("[{\"Name\":\"Focus\",\"Seconds\":60}]")});
                Check(new TimerPresets(file).Load().Single().Name=="Focus","valid save repairs the profile");
            }
        }
    }

    static TaskSnapshot TaskCardsState(string folder)
    {
        string path=Path.Combine(folder,"data.json");
        string data="{\"theme\":\"dark\",\"tasks\":[{\"id\":\"a\",\"name\":\"Проверка\"},{\"id\":\"b\",\"name\":\"Ревью\"}],"
            +"\"activeRun\":{\"mode\":\"timer\",\"taskId\":\"a\",\"status\":\"running\",\"targetMs\":60000,\"accumulatedMs\":1000,\"startedAt\":1700000000000}}";
        File.WriteAllText(path,data);
        var running=ReadTasks(path);
        Check(running!=null && running.Tasks.Count==2 && running.Theme=="dark","original tasks and theme");
        Check(running.Clock("a",1700000002000)=="00:57" && running.Clock("b",1700000002000)=="—:—","countdown belongs to one task");
        Check(running.IsActive("a") && !running.IsActive("b"),"only active task can pause and stop");
        File.WriteAllText(path,data.Replace("running","paused"));
        var paused=ReadTasks(path);
        Check(paused.Clock("a",1700000002000)=="00:59" && paused.Clock("a",1700000030000)=="00:59","paused time does not advance");
        Check(!running.MatchesRun(paused) && paused.MatchesRun(ReadTasks(path)),"stale actions cannot target a changed run");
        File.WriteAllText(path,data);
        return running;
    }

    static TaskSnapshot ReadTasks(string path)
    {
        var parsed=new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(File.ReadAllText(path));
        return TaskSnapshot.Parse(parsed);
    }

    static void TaskCardsWindow(string folder,TaskSnapshot state)
    {
        string path=Path.Combine(folder,"data.json");
        string before=File.ReadAllText(path);
        string action=null;
        using(var cards=new TaskCards((id,stop)=>action=id+(stop?":stop":":pause")))
        {
            cards.Present(Screen.PrimaryScreen.WorkingArea,state,true);
            var stack=cards.Controls.OfType<FlowLayoutPanel>().Single();
            Check(stack.Controls.Count==2 && cards.FormBorderStyle==FormBorderStyle.None,"one compact card per task");
            var active=stack.Controls[0].Controls.OfType<Button>().ToArray();
            var idle=stack.Controls[1].Controls.OfType<Button>().ToArray();
            Check(!idle.Single(b=>b.AccessibleName=="Пауза").Enabled,"idle task cannot pause");
            active.Single(b=>b.AccessibleName=="Пауза").PerformClick();
            Check(action=="a:pause","pause targets the original task ID");
            active.Single(b=>b.AccessibleName=="Скрыть карточку").PerformClick();
            Application.DoEvents();
            Check(stack.Controls.Count==1 && File.ReadAllText(path)==before,"hide leaves the source journal untouched");
            cards.Present(Screen.PrimaryScreen.WorkingArea,state,true);
            Check(stack.Controls.Count==2,"catalog restores hidden cards");
            foreach(Control card in stack.Controls.Cast<Control>().ToArray())
                card.Controls.OfType<Button>().Single(b=>b.AccessibleName=="Скрыть карточку").PerformClick();
            Application.DoEvents();
            Check(!cards.Visible,"hiding every card hides the stack");
            File.WriteAllText(path,before.Replace("\"tasks\":[","\"tasks\":[{\"id\":\"new\",\"name\":\"Новая задача\"},"));
            cards.Update(ReadTasks(path),true,false);
            Check(cards.Visible && stack.Controls.Count==1,"a new task appears after the previous cards were hidden");
        }
    }

    static void Geometry()
    {
        foreach(int count in Enumerable.Range(1,TimerPresets.Limit))
        foreach(int index in Enumerable.Range(0,count))
        {
            float begin=TimerDialGeometry.SectorBegin(index,count);
            float sweep=360f/count;
            Check(TimerDialGeometry.Sector(TimerDialGeometry.Polar(100,begin+sweep/2),count)==index,
                "sector matches the displayed preset, including wraparound");
            Check(TimerDialGeometry.LaunchZone(TimerDialGeometry.Polar(170,begin+sweep/4),index,count),"outer start action");
            Check(TimerDialGeometry.LaunchZone(TimerDialGeometry.Polar(170,begin+sweep*3/4),index,count),"full arc starts the selected preset");
            Check(!TimerDialGeometry.LaunchZone(TimerDialGeometry.Polar(100,begin+sweep/4),index,count),"inside the preset ring");
        }
    }

    [STAThread]
    public static void Main(string[] args)
    {
        string path=Path.Combine(Path.GetTempPath(),"sTools-timer-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try {
            ForkInstall(path);
            Storage(path);
            RecoverInvalidPresets(path);
            Geometry();
            var tasks=TaskCardsState(path);
            Console.WriteLine("Fork installation, preset persistence and radial geometry verified.");
            if(args.Contains("--ui"))
            {
                ExerciseTimer();
                TaskCardsWindow(path,tasks);
                Console.WriteLine("Task cards, controls and hide/restore verified.");
            }
        }
        finally {Directory.Delete(path,true);}
    }
    [DllImport("user32.dll",CharSet=CharSet.Auto)]
    static extern IntPtr SendMessage(IntPtr handle,int message,IntPtr wp,IntPtr lp);

    static void DialMouse(TimerDial dial,int message,PointF p,bool pressed)
    {
        float scale=(float)Math.Min(dial.Width,dial.Height)/TimerDialGeometry.ReferenceSize;
        int x=(int)Math.Round(dial.Width/2f+p.X*scale);
        int y=(int)Math.Round(dial.Height/2f+p.Y*scale);
        SendMessage(dial.Handle,message,new IntPtr(pressed?1:0),new IntPtr((y<<16)|(x&0xffff)));
    }

    static void ExerciseTimer()
    {
        Application.EnableVisualStyles();
        int launched=-1;
        using(var form=new Form {ClientSize=new Size(TimerDialGeometry.PopupSize,TimerDialGeometry.PopupSize)})
        using(var dial=new TimerDial(i=>launched=i){Dock=DockStyle.Fill})
        {
            form.Controls.Add(dial);
            form.Show();
            dial.UpdatePresets(TimerPresets.Defaults());
            dial.Expand();
            Check(dial.AccessibilityObject.GetChildCount()==6,"open ring from the global entry point");
            float angle=TimerDialGeometry.SectorBegin(2,5);
            var preset=TimerDialGeometry.Polar(100,angle+18);
            var start=TimerDialGeometry.Polar(166,angle+18);
            DialMouse(dial,0x0201,preset,true);
            DialMouse(dial,0x0200,start,true);
            DialMouse(dial,0x0202,start,false);
            Check(!dial.Expanded && launched==2,"outer launch dispatches exactly the chosen preset");
            Check(!dial.HandleKey(Keys.E), "the ring does not open the editor");
            Check(dial.HandleKey(Keys.Enter) && dial.Expanded,"open ring with Enter");
            Check(dial.HandleKey(Keys.Right) && dial.HandleKey(Keys.Enter) && launched==0,"keyboard selects and launches");
        }
        Console.WriteLine("Radial mouse drag and keyboard actions verified.");
    }
}
