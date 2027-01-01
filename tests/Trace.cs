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
    static void Pacing(string folder)
    {
        string csv=Path.Combine(folder,"stutto_pacing_1_test.csv");
        string header="frame_index,relative_index,qpc_timestamp,duration_ms,offset_from_trigger_ms,is_trigger_frame,is_pacing_stall,is_relative_spike";
        File.WriteAllLines(csv,new[]{
            header,"771,-1,13402,10.2500,-10.2500,false,false,false",
            "772,0,13589,16.0000,0.0000,true,true,false",
            "773,1,13699,18.0000,18.0000,false,false,true",
            "774,2,13724,11.0000,NaN,false,true,false","775,3,13892,2000,2212,false,true,false",
            "776,4,13927,9.0000,2221,false,false,false","777,5,13962,9.0000,2230,unknown,true,false"
        });
        var source=new Recording(csv);
        source.Read(false);
        var data=source.Series.Single();
        Check(data.NativeCsv && source.Pacing && data.Count==4 && source.Pauses==1 && source.Skipped==2,"read Stuttometer CSV");
        Check(data.SpikeCount==2 && data.Incidents[0].Sample.Index==773 && data.Frames[0].Offset==-10.25,"retain source annotations and offsets");
        Check(data.Incidents[1].Title.Contains("Триггер") && data.Description(data.Incidents[1]).Contains("Относительно"),"trigger details");
        Check(data.Summary(true,data.Incidents[1]).Contains("Кадр 772"),"preserve native frame ID in anonymous summary");
        Check(data.Frames.Last().Resume && data.Worst==18 && data.Pauses==1,"drop pauses and break cadence");
        var fixedRule=new PacingProfile {Mode=PacingProfile.Rule.Fixed};
        fixedRule.Analyze(data,30);
        Check(data.SpikeCount==0 && data.Frames[1].Trigger,"custom mode does not destroy original markers");
        var regular=Enumerable.Range(0,100).Select(i=>new Recording.Frame {Name="Private",Row=i+1,Ms=i==55?20:8}).ToArray();
        var stream=TraceSeries.Csv("Private",regular,25);
        Check(stream.SpikeCount==0,"median minimum");
        var adaptive=new PacingProfile {Mode=PacingProfile.Rule.Dynamic};
        adaptive.Analyze(stream,25);
        Check(stream.Marked.SetEquals(new long[]{56}) && stream.Limit==0,"relative spike at high refresh rate");
        new PacingProfile {Mode=PacingProfile.Rule.Hybrid}.Analyze(stream,25);
        Check(stream.SpikeCount==0,"hybrid requires fixed floor too");
        foreach(var f in regular.Skip(30))f.Ms=32;
        stream=TraceSeries.Csv("Private",regular,25);
        adaptive.Analyze(stream,25);
        Check(stream.SpikeCount==4,"quarantine outliers and then adapt");
        var alternates=Enumerable.Range(0,40).Select(i=>new Recording.Frame {Name="Private",Row=i+1,Ms=8+4*(i%2)}).ToArray();
        stream=TraceSeries.Csv("Private",alternates,25);
        var jitter=new PacingProfile {Judder=true,Alternations=5};
        jitter.Analyze(stream,25);
        Check(stream.Judder==1 && stream.SpikeCount==1 && stream.Incidents.Single().Ms==12,"one event per uneven cadence episode");
        foreach(var f in alternates)f.Resume=f.Row%4==0;
        jitter.Analyze(stream,25);
        Check(stream.Judder==0,"do not join cadence episodes over pauses");
        File.WriteAllText(csv,"frame_index,duration_ms\n2,11\n");
        bool rejected=false;
        try { new Recording(csv).Read(false); }catch(IOException){rejected=true;}
        Check(rejected,"incomplete Stuttometer header");
    }

    static byte[] Card(TraceSeries data,bool hide,TraceSeries.Event incident)
    {
        using(var image=data.Card(hide,incident))
        using(var output=new MemoryStream())
        {
            Check(image.Width==1200 && image.Height==674,"diagnostic card size");
            image.Save(output,System.Drawing.Imaging.ImageFormat.Png);
            return output.ToArray();
        }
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
            stutters_detected=312,net_stall_ms=424.5,dropped_pause_frames=11,audio_glitches_detected=2,
            periodic_trend=new {detected=true,interval_sec=26.4},judder_episodes=5,unfocused_frames_excluded=84,
            culprits=new[]{new {hypothesis="private-hypothesis",top_driver="private-driver.sys",count=27,
                total_stall_ms=324.5,avg_confidence_pct=82,stall_pct=79.1}},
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
        Check(parsed.TotalStall==424.5 && parsed.AudioGlitches==2 && parsed.TrendSeconds==26.4 &&
            parsed.Judder==5 && parsed.Pauses==11 && parsed.Excluded==84,"Stuttometer session aggregates");
        Check(parsed.Reasons.Single().Module=="private-driver.sys" && parsed.Reasons[0].Share==79.1,"ranked causes");
        Check(!parsed.Summary(true,incident).Contains("private") && parsed.Summary(false,incident).Contains("private-driver.sys"),
            "Markdown export privacy");
        var png=Card(parsed,true,incident);
        parsed.Name="replacement";incident.Title="other title";incident.Category="other event";
        parsed.Reasons[0].Module="other driver";parsed.Reasons[0].Hypothesis="other cause";
        Check(png.SequenceEqual(Card(parsed,true,incident)) && !png.SequenceEqual(Card(parsed,false,incident)),
            "anonymous card cannot leak customer-specific strings");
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
        string[] args={"trace.exe","123",Stuttometer.Mode,time,id,"light"};
        Check(Stuttometer.Host.ValidArguments(args,out pid,out start,out key) && pid==123 && key.ToString("N")==id,"session nonce");
        Check(!Stuttometer.Host.ValidArguments(args.Concat(new[]{"untrusted.exe"}).ToArray(),out pid,out start,out key),"reject executable argument");
        args[5]="untrusted";Check(!Stuttometer.Host.ValidArguments(args,out pid,out start,out key),"reject unknown palette");
        args[5]="dark";Check(Stuttometer.Host.ValidArguments(args,out pid,out start,out key),"dark palette");
        args[1]="0";Check(!Stuttometer.Host.ValidArguments(args,out pid,out start,out key),"reject PID zero");
        args[1]="12";args[3]="-1";Check(!Stuttometer.Host.ValidArguments(args,out pid,out start,out key),"reject invalid process time");
        args[3]=time;args[4]="../../temp";Check(!Stuttometer.Host.ValidArguments(args,out pid,out start,out key),"reject arbitrary path");
        try { new Stuttometer.Host(args);throw new Exception("Invalid helper request was accepted."); }
        catch(IOException error)
        {
            Check(Stuttometer.StartupCode(error)==(int)Stuttometer.Stage.Parent,"report invalid helper identity separately");
        }
        Check(Stuttometer.DescribeExit(1).Contains("1") &&
            Stuttometer.DescribeExit((int)Stuttometer.Stage.Package).Contains("пакет"),"distinguish upstream exit from package startup failure");
    }
    static int Main(string[] args)
    {
        string folder=Path.Combine(Path.GetTempPath(),"sTools-trace-test-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            Csv(folder);Statistics();Pacing(folder);Bundles(folder);LaunchProtocol();
            if(args.Length==1 || args.Length==2 && args[1]=="--repair")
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
                    if(args.Length==2)
                    {
                        string cached=Path.Combine(dir,"windows-x64.zip");
                        var data=File.ReadAllBytes(cached);
                        data[data.Length-1]^=1;
                        File.WriteAllBytes(cached,data);
                        Check(package.Cached,"damaged archive has the expected size");
                        package.Prepare();
                        using(var file=File.OpenRead(cached))
                            Check(Portable.Hash(file)==Stuttometer.ArchiveDigest,"restore a damaged same-size archive");
                    }
                }
            }
            Console.WriteLine("Trace tests passed: "+checks);
            return 0;
        }
        catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
        finally { Directory.Delete(folder,true); }
    }
}
