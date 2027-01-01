using System;
using System.Collections.Generic;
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
    internal const int MaxSeconds=240*60;
    const int MaxBytes=8192;
    readonly string file;
    static readonly JavaScriptSerializer Json=new JavaScriptSerializer {MaxJsonLength=MaxBytes,RecursionLimit=8};

    internal TimerPresets(string path) { file=path; }

    internal static List<TimerPreset> Defaults()
    {
        return new List<TimerPreset> {
            new TimerPreset {Name="Пауза",Seconds=300},
            new TimerPreset {Name="Перерыв",Seconds=900},
            new TimerPreset {Name="Фокус",Seconds=1500},
            new TimerPreset {Name="Задача",Seconds=2700},
            new TimerPreset {Name="Час",Seconds=3600}
        };
    }

    internal static bool Valid(TimerPreset item)
    {
        return item!=null && !String.IsNullOrWhiteSpace(item.Name) && item.Name==item.Name.Trim() &&
            item.Name.Length<=32 && !item.Name.Any(Char.IsControl) && item.Seconds>=60 && item.Seconds<=MaxSeconds && item.Seconds%60==0;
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
                    if(items!=null)foreach(var preset in items)
                        if(preset!=null && preset.Seconds>0 && preset.Seconds<24*3600)
                            preset.Seconds=Math.Min(MaxSeconds,((preset.Seconds+59)/60)*60);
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
