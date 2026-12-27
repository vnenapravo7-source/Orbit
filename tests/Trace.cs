using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Globalization;
using System.Web.Script.Serialization;

// No UAC, driver, ETW session, network or process launch is needed here.
static class TraceTests
{
    static int checks;
    static void Check(bool success,string item)
    {
        if(!success)throw new InvalidOperationException(item);
        checks++;
    }
    static void Csv(string folder)
    {
        var path=Path.Combine(folder,"sample.csv");
        File.WriteAllText(path,"ProcessID,Application,FrameTime\n2,\"abc,def\",10\n2,\"abc,def\",10\n2,\"abc,def\",NaN\n2,\"abc,def\",1");
        var log=new Recording(path);
        var first=log.Read(true);
        Check(first.Length==2 && first[1].Contains("abc,def") && log.Count==2 && log.Skipped==1,"incomplete last line");
        File.AppendAllText(path,"00\n");
        var second=log.Read(true);
        Check(second.Length==3 && log.Count==3 && second[2].Contains("Строка 5"),"completed last line");
        Check(log.Read(true)==null,"no changed rows");
        File.WriteAllText(path,"Application;CPUFrameTime\napp;2,5\n");
        Check(log.Read(true)[1].Contains("400"),"semicolon and comma decimals");
        File.WriteAllText(path,"Application,MsBetweenPresents\ngame,10");
        Check(new Recording(path).Read(false)[1].Contains("game"),"final line without newline");
        Check(Recording.Fields("\"a\"\"b\",c",',')[0]=="a\"b","escaped quotes");
        Check(Recording.Fields("\"a,b",',').Length==0,"reject unpaired quote");
        File.WriteAllText(path,"Application,FrameTime\na,1\nb,2\na,3\na,50\n");
        log=new Recording(path);log.Read(false);
        Check(log.Series.Length==2 && log.Series[0].Name=="a" && log.Series[0].SpikeCount==1,"per application");
        File.WriteAllText(path,"Application,FrameTime\n"+new string('x',380)+",12\n");
        log=new Recording(path);log.Read(false);
        Check(log.Count==1 && log.Series[0].ToString().Length<=36 && log.Series[0].Name.Length==380,"compact display of long names");
        File.WriteAllText(path,"Application,FrameTime\n"+new string('x',18000)+",12\n");
        bool bounded=false;
        try { new Recording(path).Read(false); }catch(IOException){bounded=true;}
        Check(bounded,"CSV line limit");
    }
    static void Statistics()
    {
        var data=Enumerable.Range(0,1000).Select(i=>new Recording.Frame { Name="private",Row=i+1,
            Ms=i==700?100:i%100==0?50:10 }).ToArray();
        var summary=TraceSeries.Csv("private",data,25);
        Check(summary.Median==10 && summary.SpikeCount==10,"median and count");
        Check(summary.P99==50 && summary.Low==20 && summary.Low01==10,"Stuttometer rank indices");
        Check(Math.Abs(summary.Average-1000000.0/10450)<.00001,"weighted FPS");
        summary.Apply(50);
        Check(summary.Incidents.Length==1 && summary.Incidents[0].Ms==100,"strict frame threshold");
        Check(TraceChart.Maxima(data,0,data.Length-1,36).Contains(700),"retain one-frame peak");
        Check(TraceChart.Maxima(data,623,728,1).Single()==700,"zoomed range");
        Check(!summary.Report(true).Contains("private") && summary.Report(false).Contains("private"),"export privacy");
        Check(TraceSeries.Csv("short",data.Take(99).ToArray(),25).Low==0,"1 percent minimum population");
        Check(TraceSeries.Csv("short",data.Take(999).ToArray(),25).Low01==0,"0.1 percent minimum population");
    }
    static void Bundles(string folder)
    {
        var report=new {
            trigger=new {source="DXGI",target_process="private-game.exe",reason="SPIKE",duration_ms=80.5,baseline_fps=99.0},
            attribution=new {tag="SYSTEM",process="external.exe"},
            diagnoses=new[]{new {hypothesis="DPC",confidence=.85, summary="driver activity",
                evidence=new[]{new {event_type="ISR",driver_module="driver.sys",duration_us=123}}}},
            frame_timeline=new[]{new {frame_index=39,duration_ms=11.0},new {frame_index=40,duration_ms=80.5}},
            raw_window=new[]{new {path="sensitive",pid=54321}}
        };
        var summary=new {target_process="private-game.exe",total_frames=10300,
            frametimes=new {avg_fps=111.1,low_1pct_fps=88.3,low_01pct_fps=51.2,max_frametime_ms=97.6}};
        var writer=new JavaScriptSerializer();
        var json=Path.Combine(folder,"session.json");
        var lines=Path.Combine(folder,"events.jsonl");
        File.WriteAllText(json,writer.Serialize(new {session_schema="1.1",benchmark_summary=summary,reports=new[]{report}}));
        var parsed=StutterBundle.Read(json);
        Check(parsed.IsBundle && parsed.Average==111.1 && parsed.Count==10300 && parsed.Worst==97.6,"benchmark");
        var incident=parsed.Incidents.Single();
        Check(incident.Title=="DPC" && incident.Confidence==.85 && incident.Ms==80.5,"hypothesis");
        Check(incident.Frames.Length==2 && incident.Frames[1].Ms==80.5 && incident.Details.Contains("driver.sys"),"event evidence");
        Check(!parsed.Report(true).Contains("private") && !parsed.Report(false).Contains("sensitive"),"omit raw ETW");
        File.WriteAllText(lines,writer.Serialize(new {type="header",schema_version="1.1"})+"\r\n"+
            writer.Serialize(new {type="report",report=report})+"\n"+writer.Serialize(new {type="summary",summary=summary}));
        parsed=StutterBundle.Read(lines);
        Check(parsed.Low01==51.2 && parsed.Incidents.Single().Ms==80.5,"CLI JSONL");
        File.WriteAllText(json,writer.Serialize(report));
        parsed=StutterBundle.Read(json);
        Check(parsed.Count==0 && parsed.Average==0 && parsed.SpikeCount==1,"single report without FPS");
        File.WriteAllText(json,"{}");
        bool error=false;
        try { StutterBundle.Read(json); } catch(InvalidDataException){error=true;}
        Check(error,"reject unrelated document");
    }
    static void LaunchProtocol()
    {
        Check(LiveCapture.Arguments("sTools-test",true)=="--session_name sTools-test --terminate_existing_session","session-local stop");
        Check(!LiveCapture.Arguments("sTools-test",false).Contains("existing_session"),"no interference");
        int pid;long start;Guid key;
        string time=DateTime.UtcNow.AddSeconds(-2).ToFileTimeUtc().ToString(CultureInfo.InvariantCulture);
        string id=Guid.NewGuid().ToString("N");
        string[] args={"trace.exe","123",Stuttometer.Mode,time,id};
        Check(Stuttometer.Host.ValidArguments(args,out pid,out start,out key) && pid==123 && key.ToString("N")==id,"session nonce");
        Check(!Stuttometer.Host.ValidArguments(args.Concat(new[]{"untrusted.exe"}).ToArray(),out pid,out start,out key),"reject executable argument");
        args[1]="0";Check(!Stuttometer.Host.ValidArguments(args,out pid,out start,out key),"reject PID zero");
        args[1]="12";args[3]="-1";Check(!Stuttometer.Host.ValidArguments(args,out pid,out start,out key),"reject invalid process time");
        args[3]=time;args[4]="../../temp";Check(!Stuttometer.Host.ValidArguments(args,out pid,out start,out key),"reject arbitrary path");
    }
    static int Main(string[] args)
    {
        string folder=Path.Combine(Path.GetTempPath(),"sTools-trace-test-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            Csv(folder);Statistics();Bundles(folder);LaunchProtocol();
            if(args.Length==1)
            {
                string dir=Directory.CreateDirectory(Path.Combine(folder,"Stuttometer","0.16.2")).FullName;
                File.Copy(args[0],Path.Combine(dir,"windows-x64.zip"));
                using(var package=new Stuttometer(folder))
                {
                    Check(package.Cached,"local ZIP size");
                    package.Prepare();
                    string gui=Path.Combine(dir,"app","stuttometer_gui.exe");
                    using(var file=File.OpenRead(gui))Check(Portable.Hash(file)==Stuttometer.GuiDigest,"verified GUI");
                    File.WriteAllBytes(gui,new byte[]{1,2,3});
                    package.Prepare();
                    using(var file=File.OpenRead(gui))Check(Portable.Hash(file)==Stuttometer.GuiDigest,"restore from verified archive");
                }
            }
            Console.WriteLine("Trace tests passed: "+checks);
            return 0;
        }
        catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
        finally { Directory.Delete(folder,true); }
    }
}
