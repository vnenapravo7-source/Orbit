using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Web.Script.Serialization;
using ObjectMap=System.Collections.Generic.Dictionary<string,object>;

sealed class TraceSeries
{
    internal sealed class Event
    {
        internal long Row;
        internal double Ms,Confidence;
        internal string Category,Title,Details;
        internal Recording.Frame[] Frames;
        public override string ToString() { return (Category??"")+"   "+Title+"   "+Ms.ToString("F2")+" мс"; }
    }
    internal string Name;
    internal bool IsBundle;
    internal double Average,Low,Low01,Median,P99,Worst,Limit;
    internal long Count,SpikeCount;
    internal Recording.Frame[] Frames=new Recording.Frame[0];
    internal Event[] Incidents=new Event[0];
    public override string ToString()
    {
        if(Name==null)return "Процесс";
        return Name.Length<=36?Name:Name.Substring(0,20)+"…"+Name.Substring(Name.Length-14);
    }
    internal static TraceSeries Csv(string name,Recording.Frame[] frames,double threshold)
    {
        var series=new TraceSeries{Name=name,Frames=frames,Count=frames.Length};
        if(frames.Length==0)return series;
        var sorted=frames.Select(f=>f.Ms).ToArray();
        Array.Sort(sorted);
        int n=sorted.Length;
        series.Median=(sorted[(n-1)/2]+sorted[n/2])/2;
        series.Average=1000/sorted.Average();
        series.Worst=sorted[n-1];
        // Match Stuttometer's minimum population and percentile indices.
        if(n>=100)
        {
            series.P99=sorted[n-n/100];
            series.Low=1000/series.P99;
        }
        if(n>=1000)series.Low01=1000/sorted[n-n/1000];
        series.Apply(threshold);
        return series;
    }
    internal void Apply(double threshold)
    {
        if(IsBundle)return;
        Limit=Math.Max(threshold,Median*2);
        var spikes=Frames.Where(f=>f.Ms>Limit).OrderByDescending(f=>f.Ms).ToArray();
        SpikeCount=spikes.Length;
        Incidents=spikes.Take(1500).Select(f=>new Event {
            Row=f.Row, Ms=f.Ms, Category="Строка "+f.Row,
            Title="Медиана × "+(f.Ms/Median).ToString("F1")
        }).ToArray();
    }
    internal string Description(Event item)
    {
        if(IsBundle)return item.Details;
        return Name+"\r\nСтрока "+item.Row+"    ·    "+item.Ms.ToString("F2")+" мс    ·    "+(1000/item.Ms).ToString("F1")+" FPS\r\n"+
            "Медиана "+Median.ToString("F2")+" мс    ·    порог "+Limit.ToString("F2")+" мс\r\n\r\n"+
            "В CSV есть время кадра. Для поиска причины запишите сеанс в Stuttometer с трассировкой ETW.";
    }
    internal string Report(bool anonymous)
    {
        var serializer=new JavaScriptSerializer {MaxJsonLength=16*1024*1024};
        return serializer.Serialize(new {
            source=IsBundle?"Stuttometer":"PresentMon", application=anonymous?"process":Name,
            frameCount=Count, averageFps=Available(Average), low1Percent=Available(Low), low01Percent=Available(Low01),
            medianMs=Available(Median), p99Ms=Available(P99), maxFrameMs=Available(Worst),
            thresholdMs=Available(Limit), eventCount=SpikeCount,
            events=Incidents.Select(e=>new { row=e.Row,ms=e.Ms,kind=anonymous?null:e.Category,
                hypothesis=anonymous?null:e.Title,confidence=Available(e.Confidence) }).ToArray(),
            frames=Frames.Select(f=>new {row=f.Row,ms=f.Ms,spike=IsBundle || f.Ms>Limit}).ToArray()
        });
    }
    static double? Available(double value) { return value>0?(double?)value:null; }
}

// Read only documented fields from Stuttometer's JSON report, GUI bundle
// (1.0/1.1) or CLI JSONL. Raw kernel events never appear in a local export.
static class StutterBundle
{
    const int MaxReports=4096,MaxFrames=120000;
    sealed class State
    {
        internal TraceSeries Series=new TraceSeries{IsBundle=true};
        internal readonly List<TraceSeries.Event> Entries=new List<TraceSeries.Event>();
        internal bool HasSummary,MultipleApplications;
        internal int Frames;
    }
    static object Value(ObjectMap map,string key)
    {
        object item;
        return map!=null && map.TryGetValue(key,out item)?item:null;
    }
    static ObjectMap Child(ObjectMap map,string key){return Value(map,key) as ObjectMap;}
    static IEnumerable<ObjectMap> List(ObjectMap map,string key)
    {
        var items=Value(map,key) as object[];
        return items==null?Enumerable.Empty<ObjectMap>():items.OfType<ObjectMap>();
    }
    static string Text(ObjectMap map,string key,string empty="",int cap=128)
    {
        var value=Value(map,key) as string;
        if(String.IsNullOrWhiteSpace(value))return empty;
        if(value.Length>cap)value=value.Substring(0,cap-1)+"…";
        return new string(value.Select(c=>Char.IsControl(c)?' ':c).ToArray()).Trim();
    }
    static double Number(ObjectMap map,string key)
    {
        var item=Value(map,key);
        if(item==null || item is bool)return 0;
        double n;
        if(!Double.TryParse(Convert.ToString(item,CultureInfo.InvariantCulture),NumberStyles.Float,
            CultureInfo.InvariantCulture,out n) || Double.IsNaN(n) || Double.IsInfinity(n) || n<0 || n>1e12)return 0;
        return n;
    }
    static void Name(State state,ObjectMap map)
    {
        string text=Text(map,"target_process");
        if(text.Length==0)return;
        if(state.Series.Name!=null && state.Series.Name!=text)state.MultipleApplications=true;
        state.Series.Name=text;
    }
    static void Summary(State state,ObjectMap summary)
    {
        var frames=Child(summary,"frametimes");
        if(frames==null)return;
        state.HasSummary=true;
        Name(state,summary);
        var data=state.Series;
        data.Count=(long)Number(summary,"total_frames");
        data.Average=Number(frames,"avg_fps");
        data.Low=Number(frames,"low_1pct_fps");
        data.Low01=Number(frames,"low_01pct_fps");
        data.P99=Number(frames,"p99_frametime_ms");
        data.Worst=Number(frames,"max_frametime_ms");
    }
    static void Report(State state,ObjectMap report)
    {
        var trigger=Child(report,"trigger");
        if(trigger==null)return;
        if(state.Entries.Count>=MaxReports)throw new IOException("Откройте сеанс с числом событий до 4096.");
        Name(state,trigger);
        double ms=Number(trigger,"duration_ms");
        string source=Text(trigger,"source","ETW"),reason=Text(trigger,"reason","Событие");
        var first=List(report,"diagnoses").FirstOrDefault();
        var attribution=Child(report,"attribution");
        var entry=new TraceSeries.Event { Row=state.Entries.Count+1, Ms=ms, Category=source,
            Title=Text(first,"hypothesis",reason),Confidence=Math.Min(1,Number(first,"confidence")) };
        var detail=new StringBuilder();
        detail.AppendLine(Text(trigger,"target_process","Системное событие")+"   ·   "+source+"   ·   "+reason);
        detail.AppendLine("Длительность "+ms.ToString("F2")+" мс    ·    базовый FPS "+Number(trigger,"baseline_fps").ToString("F1"));
        if(attribution!=null)detail.AppendLine("Контекст    "+Text(attribution,"tag")+"    "+Text(attribution,"process"));
        foreach(var item in List(report,"diagnoses").Take(4))
        {
            detail.AppendLine();
            detail.AppendLine(Text(item,"hypothesis")+"    ·    "+Math.Min(1,Number(item,"confidence")).ToString("P0"));
            detail.AppendLine(Text(item,"summary","",600));
            foreach(var evidence in List(item,"evidence").Take(5))
                detail.AppendLine("    "+Text(evidence,"event_type")+"   "+Text(evidence,"driver_module","",72)+
                    "   "+Number(evidence,"duration_us").ToString("F0")+" мкс");
        }
        entry.Details=detail.ToString();
        int remaining=MaxFrames-state.Frames;
        entry.Frames=List(report,"frame_timeline").Take(Math.Min(remaining,2048)).Select(f=>new Recording.Frame {
            Row=(long)Number(f,"frame_index"), Ms=Number(f,"duration_ms"), Name=state.Series.Name
        }).Where(f=>f.Ms>0 && f.Ms<60000).ToArray();
        state.Frames+=entry.Frames.Length;
        state.Entries.Add(entry);
    }
    static void Accept(State state,object root)
    {
        var array=root as object[];
        if(array!=null)
        {
            foreach(var item in array.OfType<ObjectMap>())Report(state,item);
            return;
        }
        var map=root as ObjectMap;
        if(map==null)return;
        var summary=Child(map,"benchmark_summary")??Child(map,"summary");
        if(summary!=null)Summary(state,summary);
        else if(Child(map,"frametimes")!=null)Summary(state,map);
        if(Child(map,"trigger")!=null)Report(state,map);
        else if(Child(map,"report")!=null)Report(state,Child(map,"report"));
        else foreach(var item in List(map,"reports"))Report(state,item);
    }
    internal static TraceSeries Read(string file)
    {
        const int chars=16*1024*1024;
        var serializer=new JavaScriptSerializer { MaxJsonLength=chars,RecursionLimit=32 };
        var state=new State();
        bool lines=new[]{".ndjson",".jsonl"}.Contains(Path.GetExtension(file),StringComparer.OrdinalIgnoreCase);
        using(var stream=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            if(stream.Length==0 || stream.Length>(lines?64:16)*1024*1024L)
                throw new IOException("Проверьте размер сеанса. Для JSON допустимо до 16 МиБ, для JSONL до 64 МиБ.");
            using(var reader=new StreamReader(stream,new UTF8Encoding(false,true)))
            {
                if(!lines)Accept(state,serializer.DeserializeObject(reader.ReadToEnd()));
                else
                {
                    var buffer=new char[16384];
                    var line=new StringBuilder();
                    int n;
                    while((n=reader.Read(buffer,0,buffer.Length))>0)
                    {
                        for(int i=0;i<n;i++)
                        {
                            if(buffer[i]=='\n')
                            {
                                if(line.Length!=0)Accept(state,serializer.DeserializeObject(line.ToString()));
                                line.Clear();
                            }
                            else if(buffer[i]!='\r')
                            {
                                if(line.Length>=chars)throw new IOException("Слишком длинная строка JSONL.");
                                line.Append(buffer[i]);
                            }
                        }
                    }
                    if(line.Length!=0)Accept(state,serializer.DeserializeObject(line.ToString()));
                }
            }
        }
        var series=state.Series;
        if(!state.HasSummary && state.Entries.Count==0)
            throw new InvalidDataException("Нет отчёта Stuttometer. Откройте Export JSON или файл сеанса JSONL.");
        if(series.Name==null)series.Name="Сеанс Stuttometer";
        if(state.MultipleApplications)series.Name="Несколько приложений";
        series.Incidents=state.Entries.ToArray();
        series.SpikeCount=series.Incidents.Length;
        series.Frames=series.Incidents.Select(i=>new Recording.Frame{ Name=series.Name,Row=i.Row,Ms=i.Ms }).ToArray();
        return series;
    }
}
