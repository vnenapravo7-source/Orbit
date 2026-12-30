using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

sealed class TimerPreset
{
    public string Name { get; set; }
    public int Seconds { get; set; }

    internal static string Duration(int seconds)
    {
        TimeSpan time=TimeSpan.FromSeconds(seconds);
        return (seconds>=3600?time.ToString(@"h\:mm\:ss",CultureInfo.InvariantCulture):
            time.ToString(@"m\:ss",CultureInfo.InvariantCulture));
    }

    public override string ToString() { return Name+"  ·  "+Duration(Seconds); }
}

sealed class TimerPresets
{
    internal const int Limit=8;
    internal const int MaxSeconds=24*3600-1;
    const int MaxBytes=8192;
    readonly string file;
    static readonly JavaScriptSerializer Json=new JavaScriptSerializer {MaxJsonLength=MaxBytes,RecursionLimit=8};

    internal TimerPresets(string path) { file=path; }

    internal static List<TimerPreset> Defaults()
    {
        return new List<TimerPreset> {
            new TimerPreset {Name="Минута",Seconds=60},
            new TimerPreset {Name="Пауза",Seconds=300},
            new TimerPreset {Name="Перерыв",Seconds=900},
            new TimerPreset {Name="Фокус",Seconds=1500},
            new TimerPreset {Name="Час",Seconds=3600}
        };
    }

    internal static bool Valid(TimerPreset item)
    {
        return item!=null && !String.IsNullOrWhiteSpace(item.Name) && item.Name==item.Name.Trim() &&
            item.Name.Length<=32 && !item.Name.Any(Char.IsControl) && item.Seconds>0 && item.Seconds<=MaxSeconds;
    }

    static void Check(IEnumerable<TimerPreset> items)
    {
        if(items==null || items.Count()>Limit || items.Any(item=>!Valid(item)))
            throw new InvalidDataException("Проверьте название и длительность пресетов. На круге помещается до "+Limit+".");
    }

    static void RejectLink(string path)
    {
        try
        {
            if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
                throw new IOException("Файл пресетов должен быть обычным файлом.");
        }
        catch(FileNotFoundException) {}
    }

    internal List<TimerPreset> Load()
    {
        try
        {
            RejectLink(file);
            using(var stream=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                if(stream.Length>MaxBytes)throw new InvalidDataException("Файл пресетов слишком большой.");
                using(var reader=new StreamReader(stream,new UTF8Encoding(false,true)))
                {
                    var items=Json.Deserialize<List<TimerPreset>>(reader.ReadToEnd());
                    Check(items);
                    return items;
                }
            }
        }
        catch(FileNotFoundException) { return Defaults(); }
    }

    internal void Save(List<TimerPreset> items)
    {
        Check(items);
        RejectLink(file);
        string temporary=file+".part";
        RejectLink(temporary);
        // The hub starts a single timer process. A part left after a crash
        // belongs to this settings file and may be replaced on the next save.
        File.Delete(temporary);
        try
        {
            using(var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                var bytes=Encoding.UTF8.GetBytes(Json.Serialize(items));
                stream.Write(bytes,0,bytes.Length);
                stream.Flush(true);
            }
            if(File.Exists(file))File.Replace(temporary,file,null);
            else File.Move(temporary,file);
        }
        finally { File.Delete(temporary); }
    }
}

sealed class PresetCountdown
{
    readonly Func<long> time;
    readonly long frequency;
    long target,paused,total;
    internal TimerPreset Preset { get; private set; }
    internal bool Running { get; private set; }
    internal bool Finished { get; private set; }
    internal bool Active { get { return Preset!=null && !Finished; } }
    internal long TicksLeft { get { return Running?Math.Max(0,target-time()):paused; } }
    internal int SecondsLeft { get { return (int)Math.Ceiling((double)TicksLeft/frequency); } }
    internal double Fraction { get { return total==0?0:Math.Min(1,(double)TicksLeft/total); } }

    internal PresetCountdown():this(Stopwatch.GetTimestamp,Stopwatch.Frequency) {}
    internal PresetCountdown(Func<long> ticker,long ticksPerSecond)
    {
        time=ticker;
        frequency=ticksPerSecond;
    }

    internal void Start(TimerPreset preset)
    {
        Preset=preset;
        total=paused=preset.Seconds*frequency;
        Finished=false;
        Running=true;
        target=time()+total;
    }

    bool Finish()
    {
        Running=false;
        paused=0;
        Finished=true;
        return true;
    }

    internal bool Expire() { return Running && TicksLeft==0 && Finish(); }

    internal bool Toggle()
    {
        if(!Active)return false;
        if(Running)
        {
            paused=TicksLeft;
            if(paused==0)return Finish();
            Running=false;
        }
        else
        {
            target=time()+paused;
            Running=true;
        }
        return false;
    }

    internal void Reset()
    {
        Preset=null;
        Running=false;
        Finished=false;
        paused=total=0;
    }
}
