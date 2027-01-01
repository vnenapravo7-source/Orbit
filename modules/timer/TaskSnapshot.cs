using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;

sealed class TaskSnapshot
{
    internal sealed class Entry
    {
        internal readonly string Id, Name;
        internal Entry(string id,string name) { Id=id;Name=name; }
    }

    internal readonly List<Entry> Tasks;
    internal readonly string ActiveId, Status, Theme;
    readonly long accumulated, started, target;
    readonly bool countdown;
    internal long Started { get { return started; } }
    internal long Accumulated { get { return accumulated; } }

    TaskSnapshot(List<Entry> tasks,Dictionary<string,object> run,string theme)
    {
        Tasks=tasks;
        ActiveId=Text(run,"taskId");
        Status=Text(run,"status");
        Theme=theme;
        countdown=Text(run,"mode")=="timer";
        accumulated=Number(run,"accumulatedMs");
        started=Number(run,"startedAt");
        target=Number(run,"targetMs");
    }

    static object Value(Dictionary<string,object> data,string key)
    {
        object value;
        return data!=null && data.TryGetValue(key,out value)?value:null;
    }

    static string Text(Dictionary<string,object> data,string key)
    {
        return Value(data,key) as string;
    }

    static long Number(Dictionary<string,object> data,string key)
    {
        object value=Value(data,key);
        long number;
        // Date.now() is emitted as a JSON integer, larger than Int32.
        return (value is int || value is long) &&
            Int64.TryParse(Convert.ToString(value,CultureInfo.InvariantCulture),out number) && number>=0?number:0;
    }

    internal static TaskSnapshot Parse(Dictionary<string,object> source)
    {
        var records=Value(source,"tasks") as IList;
        if(records==null)return null;
        var ids=new HashSet<string>(StringComparer.Ordinal);
        var tasks=new List<Entry>();
        foreach(var record in records)
        {
            var task=record as Dictionary<string,object>;
            string id=Text(task,"id"),name=Text(task,"name");
            if(String.IsNullOrWhiteSpace(id) || id.Length>256 || String.IsNullOrWhiteSpace(name) || !ids.Add(id))
                continue;
            tasks.Add(new Entry(id,name.Substring(0,Math.Min(256,name.Length))));
        }
        return new TaskSnapshot(tasks,Value(source,"activeRun") as Dictionary<string,object>,Text(source,"theme"));
    }

    internal bool IsActive(string id)
    {
        return ActiveId==id && (Status=="running" || Status=="paused");
    }

    internal bool MatchesRun(TaskSnapshot other)
    {
        return other!=null && IsActive(ActiveId) && ActiveId==other.ActiveId && Status==other.Status &&
            started==other.started && accumulated==other.accumulated && target==other.target && countdown==other.countdown;
    }

    internal string Label(string id)
    {
        if(id!=ActiveId)return "В ожидании";
        if(Status=="paused")return "Пауза";
        if(Status=="running")return countdown?"Отсчёт":"Секундомер";
        return Status=="done"?"Завершено":"В ожидании";
    }

    internal string Clock(string id,long now)
    {
        if(id!=ActiveId || (!IsActive(id) && Status!="done"))return "—:—";
        long extra=Status=="running" && started>0?Math.Max(0,now-started):0;
        long elapsed=Math.Min((long)Int32.MaxValue*1000,accumulated)+extra;
        long ms=Status=="done"?0:countdown?Math.Max(0,target-elapsed):elapsed;
        long seconds=countdown?(ms/1000+(ms%1000==0?0:1)):ms/1000;
        return seconds>=3600?String.Format(CultureInfo.InvariantCulture,"{0}:{1:00}:{2:00}",seconds/3600,seconds/60%60,seconds%60):
            String.Format(CultureInfo.InvariantCulture,"{0:00}:{1:00}",seconds/60,seconds%60);
    }
}
