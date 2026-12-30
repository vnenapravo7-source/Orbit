using System;
using System.Collections.Generic;
using System.Drawing;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

static class TimerTests
{
    internal static void Check(bool success,string label)
    {
        if(!success)throw new Exception(label);
    }

    static void Countdown()
    {
        long time=200;
        var clock=new PresetCountdown(()=>time,100);
        var preset=new TimerPreset {Name="Перерыв",Seconds=10};
        clock.Start(preset);
        time+=342;
        Check(clock.Running && clock.SecondsLeft==7,"rounds remaining time up at subsecond precision");
        Check(!clock.Toggle() && !clock.Running,"pause");
        time+=4*60*60*100;
        Check(clock.SecondsLeft==7 && !clock.Expire(),"time spent paused is excluded");
        Check(!clock.Toggle() && clock.Running,"resume");
        time+=658;
        Check(clock.Expire() && !clock.Expire() && clock.Finished,"deadline fires once");
        clock.Reset();
        Check(clock.Preset==null && clock.SecondsLeft==0,"reset");
        clock.Start(preset);
        time+=1001;
        Check(clock.Toggle() && clock.Finished,"pause at deadline reports expiration");
        Check(TimerPreset.Duration(3600)=="1:00:00","long duration text");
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

    static void Geometry()
    {
        foreach(int count in Enumerable.Range(1,TimerPresets.Limit))
        foreach(int index in Enumerable.Range(0,count))
        {
            float begin=TimerDialGeometry.SectorBegin(index,count);
            float sweep=360f/count;
            Check(TimerDialGeometry.Sector(TimerDialGeometry.Polar(100,begin+sweep/2),count)==index,
                "sector matches the displayed preset, including wraparound");
            Check(TimerDialGeometry.Action(TimerDialGeometry.Polar(170,begin+sweep/4),index,count)==0,"outer start action");
            Check(TimerDialGeometry.Action(TimerDialGeometry.Polar(170,begin+sweep*3/4),index,count)==1,"outer edit action");
            Check(TimerDialGeometry.Action(TimerDialGeometry.Polar(100,begin+sweep/4),index,count)<0,"inside the preset ring");
        }
    }

    [STAThread]
    public static void Main(string[] args)
    {
        string path=Path.Combine(Path.GetTempPath(),"sTools-timer-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try {
            Countdown();
            Storage(path);
            Geometry();
            Console.WriteLine("Countdown, persistence and radial geometry verified.");
            if(args.Contains("--ui"))Tool.ExerciseTimer(path,args.Contains("--show"));
        }
        finally {Directory.Delete(path,true);}
    }
}

partial class Tool
{
    [DllImport("user32.dll",CharSet=CharSet.Auto)]
    static extern IntPtr SendMessage(IntPtr handle,int message,IntPtr wp,IntPtr lp);

    static void DialMouse(TimerDial dial,int message,PointF p,bool pressed)
    {
        float scale=Math.Min(dial.Width,dial.Height)/410f;
        int x=(int)Math.Round(dial.Width/2f+p.X*scale);
        int y=(int)Math.Round(dial.Height/2f+p.Y*scale);
        SendMessage(dial.Handle,message,new IntPtr(pressed?1:0),new IntPtr((y<<16)|(x&0xffff)));
    }

    internal static void ExerciseTimer(string folder,bool show)
    {
        string root=Root;
        Root=folder;
        try
        {
            Application.EnableVisualStyles();
            using(var app=new Tool())
            {
                app.StartModule();
                try
                {
                    app.Open();
                    Application.DoEvents();
                    var dial=app.dial;
                    var center=PointF.Empty;
                    DialMouse(dial,0x0201,center,true);
                    DialMouse(dial,0x0202,center,false);
                    TimerTests.Check(dial.Expanded && dial.AccessibilityObject.GetChildCount()==6,"open ring by click");
                    float angle=TimerDialGeometry.SectorBegin(2,5)+18;
                    var preset=TimerDialGeometry.Polar(100,angle);
                    var start=TimerDialGeometry.Polar(166,angle);
                    DialMouse(dial,0x0201,preset,true);
                    DialMouse(dial,0x0200,start,true);
                    if(show)VisualPause("timer-ring");
                    DialMouse(dial,0x0202,start,false);
                    TimerTests.Check(!dial.Expanded && app.clock.Running && app.clock.Preset.Seconds==900,
                        "pull toward the second ring and start the chosen preset");
                    app.pause.PerformClick();
                    TimerTests.Check(!app.clock.Running,"pause button");
                    app.pause.PerformClick();
                    TimerTests.Check(app.clock.Running,"resume button");
                    app.reset.PerformClick();
                    TimerTests.Check(app.clock.Preset==null,"reset button");
                    TimerTests.Check(dial.HandleKey(Keys.Enter) && dial.Expanded,"open ring with Enter");
                    TimerTests.Check(dial.HandleKey(Keys.Right) && dial.HandleKey(Keys.Enter) &&
                        app.clock.Preset.Seconds==60,"keyboard can select and start");
                    if(show)
                    {
                        using(var editor=new TimerPresetEditor(app.presets,2,items=>{}))
                        {
                            editor.Shown+=delegate {
                                VisualPause("timer-editor");
                                editor.DialogResult=DialogResult.Cancel;
                            };
                            editor.ShowDialog(app);
                        }
                    }
                    Console.WriteLine("Radial mouse drag, keyboard actions and playback controls verified.");
                }
                finally{app.StopModule();}
            }
        }
        finally{Root=root;}
    }

    static void VisualPause(string label)
    {
        Console.WriteLine(label);
        var elapsed=Stopwatch.StartNew();
        while(elapsed.ElapsedMilliseconds<2500)
        {
            Application.DoEvents();
            System.Threading.Thread.Sleep(20);
        }
    }
}
