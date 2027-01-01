using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

// A profile is a graph in degrees Celsius and percent, not a control lease.
// The fixed point at 90 °C is a ceiling for the calculation and cannot move.
sealed class FanCurve
{
    internal const int Limit = 12;
    readonly List<int> points;
    internal int Count { get { return points.Count / 2; } }
    internal int Temperature(int index) { return points[2 * index]; }
    internal int Speed(int index) { return points[2 * index + 1]; }
    internal int[] Pack() { return points.ToArray(); }

    internal FanCurve(int[] values)
    {
        if (values == null || values.Length < 4 || values.Length > Limit * 2 || values.Length % 2 != 0)
            throw new InvalidDataException("Для кривой нужно от 2 до 12 точек.");
        points = new List<int>(values);
        int prior = 19, level = 20;
        for (int i = 0; i < Count; ++i)
        {
            if (Temperature(i) <= prior || Temperature(i) > 89 || Speed(i) < level || Speed(i) > 100)
                throw new InvalidDataException("Допустимы 20–89 °C и 20–100 %. При нагреве обороты не должны снижаться.");
            prior = Temperature(i);
            level = Speed(i);
        }
    }

    internal static FanCurve Preset(int index)
    {
        switch (index)
        {
            case 0: return new FanCurve(new[] { 40,30, 65,45, 80,80 });
            case 2: return new FanCurve(new[] { 40,45, 65,75, 80,100 });
            default: return new FanCurve(new[] { 40,35, 65,60, 80,90 });
        }
    }

    internal int At(double value)
    {
        if (Double.IsNaN(value) || Double.IsInfinity(value)) throw new ArgumentOutOfRangeException("value");
        if (value >= 90) return 100;
        int t = Temperature(0), v = Speed(0);
        if (value <= t) return v;
        for (int i = 1; i <= Count; ++i)
        {
            int next = i < Count ? Temperature(i) : 90, target = i < Count ? Speed(i) : 100;
            if (value <= next) return (int)Math.Round(v + (target - v) * (value - t) / (next - t));
            t = next;
            v = target;
        }
        return 100;
    }

    static int LimitTo(int value, int lo, int hi) { return Math.Min(hi, Math.Max(lo, value)); }

    internal void Move(int i, int t, int v)
    {
        // Clamp to the adjacent coordinates. Never change a different point.
        points[2*i] = LimitTo(t, i == 0 ? 20 : Temperature(i-1)+1, i+1 == Count ? 89 : Temperature(i+1)-1);
        points[2*i+1] = LimitTo(v, i == 0 ? 20 : Speed(i-1), i+1 == Count ? 100 : Speed(i+1));
    }

    internal int Insert(int t, int v)
    {
        if (Count >= Limit || t < 20 || t > 89) return -1;
        int i = 0;
        while (i < Count && Temperature(i) < t) ++i;
        if (i < Count && Temperature(i) == t) return -1;
        points.InsertRange(i * 2, new[] { t,v });
        Move(i,t,v);
        return i;
    }

    internal int Split()
    {
        int gap = 1, t = 0;
        for (int i = 0; i <= Count; ++i)
        {
            int lo = i == 0 ? 19 : Temperature(i-1), hi = i < Count ? Temperature(i) : 90;
            if (hi-lo > gap) { gap = hi-lo; t = lo + gap / 2; }
        }
        return Insert(t, At(t));
    }

    internal int Remove(int i)
    {
        if (Count <= 2 || i < 0 || i >= Count) return -1;
        points.RemoveRange(2*i,2);
        return Math.Min(i, Count-1);
    }
}

sealed class FanPreview
{
    public int DelaySeconds = 15, Hysteresis = 3;
    internal int Output { get; private set; }
    double reference;
    long fall = -1;
    public void Reset() { Output = 0; fall = -1; }

    internal static double? Mix(double[] readings, int mode, int expected)
    {
        if (readings == null || readings.Length == 0 || readings.Length < expected ||
            readings.Any(v => Double.IsNaN(v) || Double.IsInfinity(v) || v < -50 || v > 150)) return null;
        switch (mode)
        {
            case 0: return readings.Max();
            case 1: return readings.Average();
            case 2: return readings.Min();
            default: return null;
        }
    }

    public static int Curve(int profile, double temperature)
    {
        return FanCurve.Preset(profile).At(temperature);
    }
    public int Step(int profile, double temperature, long now)
    {
        return Calculate(FanCurve.Preset(profile), temperature, now);
    }
    internal int Calculate(FanCurve graph, double temperature, long now)
    {
        int value = graph.At(temperature);
        if (temperature >= 90 || value > Output)
        {
            Output = value;
            reference = temperature;
            fall = -1;
        }
        else if (value >= Output || temperature > reference - Hysteresis) fall = -1;
        else
        {
            if (fall < 0 || now < fall) fall = now;
            if (now - fall >= DelaySeconds * 1000)
            {
                Output = value;
                reference = temperature;
                fall = -1;
            }
        }
        return Output;
    }
}

partial class Tool
{
    public sealed class Settings
    {
        // Low / Middle / High still round-trip through old sTools backups.
        public int Low = 35, Middle = 60, High = 90, Delay = 15, Hysteresis = 3, Mix;
        public int[] Curve;
        public string[] Sensors = new string[0];

        public void Validate()
        {
            if (Low < 20 || Middle < Low || High < Middle || High > 100 ||
                Delay < 0 || Delay > 180 || Hysteresis < 0 || Hysteresis > 15 || Mix < 0 || Mix > 2 ||
                Sensors == null || Sensors.Length > 256 || Sensors.Distinct().Count() != Sensors.Length ||
                Sensors.Any(s => String.IsNullOrWhiteSpace(s) || s.Length > 512 || s.Any(Char.IsControl)))
                throw new InvalidDataException("Проверьте значения профиля и выбор датчиков.");
            Graph();
        }

        internal FanCurve Graph() { return new FanCurve(Curve ?? new[] {40,Low, 65,Middle, 80,High}); }
        internal static Settings From(FanCurve graph)
        {
            return new Settings { Curve=graph.Pack(), Low=graph.At(40), Middle=graph.At(65), High=graph.At(80) };
        }
    }
}

sealed class CoolingProfiles
{
    internal const int Limit = 24;
    readonly string path, catalog;
    readonly SortedDictionary<string,Tool.Settings> profiles =
        new SortedDictionary<string,Tool.Settings>(StringComparer.OrdinalIgnoreCase);
    internal string[] Names { get { return profiles.Keys.ToArray(); } }
    internal bool Contains(string key) { return profiles.ContainsKey(key); }
    internal Tool.Settings Get(string name) { return profiles[name]; }

    internal CoolingProfiles(string folder)
    {
        path = Path.Combine(folder,"cooling-settings.json");
        catalog = Path.Combine(folder,"cooling-presets.json");
    }

    internal static bool ValidName(string name)
    {
        return !String.IsNullOrWhiteSpace(name) && name == name.Trim() && name.Length <= 40 &&
               !name.Any(c => Char.IsControl(c) || c == '&') && !name.StartsWith("__",StringComparison.Ordinal);
    }

    static string ReadLimited(string path, int limit)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Выберите обычный файл настроек.");
        using (var stream = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            if (stream.Length > limit) throw new InvalidDataException("Слишком большой файл настроек.");
            using (var reader = new StreamReader(stream, new UTF8Encoding(false,true))) return reader.ReadToEnd();
        }
    }

    internal static string ReadConfig(string path) { return ReadLimited(path, 1024*1024); }

    static void Write(string path,object value,int limit)
    {
        string json = new JavaScriptSerializer { MaxJsonLength=limit,RecursionLimit=10 }.Serialize(value);
        if (Encoding.UTF8.GetByteCount(json) > limit)
            throw new InvalidDataException("Не хватает места в списке профилей. Уберите лишние датчики или профили.");
        string tmp = path+"."+Guid.NewGuid().ToString("N")+".new";
        try
        {
            using (var file = new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            using (var writer = new StreamWriter(file,new UTF8Encoding(false))) writer.Write(json);
            if (File.Exists(path)) File.Replace(tmp,path,null); else File.Move(tmp,path);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    internal Tool.Settings Load()
    {
        if (!File.Exists(path)) return null;
        var cfg = new JavaScriptSerializer { RecursionLimit=10 }.Deserialize<Tool.Settings>(ReadLimited(path,65536));
        if (cfg == null) throw new InvalidDataException("Пустой профиль охлаждения.");
        cfg.Validate();
        return cfg;
    }

    internal void LoadCatalog()
    {
        if (!File.Exists(catalog)) return;
        var source = new JavaScriptSerializer { RecursionLimit=10 }.
            Deserialize<Dictionary<string,Tool.Settings>>(ReadConfig(catalog));
        if (source == null || source.Count > Limit)
            throw new InvalidDataException("В каталоге должно быть не больше 24 профилей.");
        var copy = new Dictionary<string,Tool.Settings>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in source)
        {
            if (!ValidName(item.Key) || item.Value == null) throw new InvalidDataException("Проверьте имя профиля.");
            item.Value.Validate();
            copy.Add(item.Key,item.Value);
        }
        profiles.Clear();
        foreach (var item in copy) profiles.Add(item.Key,item.Value);
    }

    internal void Save(string name, Tool.Settings settings)
    {
        settings.Validate();
        if (!String.IsNullOrEmpty(name))
        {
            if (!ValidName(name)) throw new InvalidDataException("Выберите другое имя профиля до 40 знаков.");
            if (!profiles.ContainsKey(name) && profiles.Count >= Limit) throw new InvalidDataException("Уже есть 24 профиля.");
            var next = new SortedDictionary<string,Tool.Settings>(profiles,profiles.Comparer);
            next[name] = settings;
            Write(catalog,next,1024*1024);
            profiles[name] = settings;
        }
        Write(path,settings,65536);
    }

    internal void Delete(string name)
    {
        if (!profiles.ContainsKey(name)) return;
        var next = new SortedDictionary<string,Tool.Settings>(profiles,profiles.Comparer);
        next.Remove(name);
        Write(catalog,next,1024*1024);
        profiles.Remove(name);
    }

    internal int Import(IEnumerable<FanConfiguration.Entry> entries)
    {
        var next=new SortedDictionary<string,Tool.Settings>(profiles,profiles.Comparer);
        var json=new JavaScriptSerializer();
        foreach(var entry in entries)
        {
            entry.Settings.Validate();
            string stem=entry.Name.Trim().Replace("&","");
            if(stem.Length>34)stem=stem.Substring(0,34).TrimEnd();
            if(!ValidName(stem))stem="FanControl";
            string name=stem;
            string encoded=json.Serialize(entry.Settings);
            int suffix=2;
            while(next.ContainsKey(name) && json.Serialize(next[name])!=encoded)
                name=stem+" ("+(suffix++)+")";
            if(next.ContainsKey(name))continue;
            if(next.Count>=Limit)throw new InvalidDataException("Для всех кривых не хватает места. В каталоге доступно 24 профиля.");
            next.Add(name,entry.Settings);
        }
        int added=next.Count-profiles.Count;
        if(added==0)return 0;
        Write(catalog,next,1024*1024);
        foreach(var item in next)profiles[item.Key]=item.Value;
        return added;
    }
}
