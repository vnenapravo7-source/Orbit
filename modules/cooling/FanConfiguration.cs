using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using Map = System.Collections.Generic.Dictionary<string,object>;

// FanControl stores complete per-machine configurations. A portable graph
// cannot safely stand in for the user's sensor identifiers or calibration.
// Parse JSON data only. Never load a selected file as an executable profile.
sealed class FanConfiguration
{
    const int MaxBytes = 1024*1024;
    readonly Map root, app;
    readonly int version;
    readonly HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> duplicateNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    readonly SortedSet<string> sources = new SortedSet<string>(StringComparer.Ordinal);
    readonly List<Entry> graphs = new List<Entry>();
    readonly List<Channel> channels = new List<Channel>();
    internal int Version { get { return version; } }
    internal bool CanExport { get { return version >= 270 && version <= 291 && root.ContainsKey("FanControl") && sources.Count > 0; } }
    internal string[] Sources { get { return sources.ToArray(); } }
    internal Entry[] Graphs { get { return graphs.ToArray(); } }
    internal Channel[] Channels { get { return channels.ToArray(); } }
    internal int CurveCount { get { return Items(app,"FanCurves").Length; } }
    internal sealed class Entry
    {
        internal string Name,Kind,Source;
        internal Tool.Settings Settings;
        internal bool Adjusted;
        public override string ToString() { return Name+" · "+Kind; }
    }
    internal sealed class Channel
    {
        internal string Name, Id, SensorId, Curve;
        internal bool Hidden;
        public override string ToString(){return Name+(Hidden?" · скрыт":"");}
    }

    internal static Sensor MatchSensor(string source,IEnumerable<Sensor> available,bool fan)
    {
        if(String.IsNullOrEmpty(source))return null;
        var matches=available.Where(s=>s.Fan==fan &&
            (s.Id==source || s.SourceId==source)).Take(2).ToArray();
        return matches.Length==1?matches[0]:null;
    }

    internal static FanTarget MatchTarget(string id,IEnumerable<FanTarget> available)
    {
        if(String.IsNullOrEmpty(id))return null;
        // The board provider uses the same hardware identifier with a local prefix.
        // NVIDIA's other providers can enumerate cards in a different order.
        var matches=available.Where(target=>target.Board && target.Gpu=="board:"+id &&
            target.Fan==0).Take(2).ToArray();
        return matches.Length==1?matches[0]:null;
    }

    internal Entry LinkedGraph(Channel channel)
    {
        if(channel==null || channel.Hidden || channel.Curve==null ||
            duplicateNames.Contains(channel.Curve))return null;
        return graphs.FirstOrDefault(graph=>String.Equals(graph.Name,channel.Curve,StringComparison.OrdinalIgnoreCase));
    }

    static JavaScriptSerializer Json()
    {
        return new JavaScriptSerializer { MaxJsonLength=MaxBytes, RecursionLimit=32 };
    }
    static InvalidDataException Bad()
    {
        return new InvalidDataException("Выберите сохранённую конфигурацию FanControl в формате JSON.");
    }
    static Map Dict(object obj)
    {
        var result = obj as Map;
        if (result == null) throw Bad();
        return result;
    }
    static object Value(Map obj,string key)
    {
        object item;
        return obj.TryGetValue(key,out item) ? item : null;
    }
    static object[] Items(Map obj,string key)
    {
        var result = Value(obj,key) as object[];
        if (result == null || result.Length > 1024) throw Bad();
        return result;
    }
    static double Number(object raw)
    {
        double n;
        if (raw == null || !Double.TryParse(Convert.ToString(raw,CultureInfo.InvariantCulture),NumberStyles.Float,
            CultureInfo.InvariantCulture,out n) || Double.IsNaN(n) || Double.IsInfinity(n)) throw Bad();
        return n;
    }
    static string Source(object obj)
    {
        var row = obj as Map;
        var id = row == null ? null : Value(row,"Identifier") as string;
        if (String.IsNullOrWhiteSpace(id) || id.Length > 512 || id.Any(Char.IsControl)) return "";
        return id;
    }
    static string SafeText(object raw)
    {
        var name=raw as string;
        return String.IsNullOrWhiteSpace(name) || name.Length>128 || name.Any(Char.IsControl)?null:name;
    }
    static void CheckData(object value)
    {
        var node = value as Map;
        if (node != null)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in node)
            {
                if (!keys.Add(item.Key) || item.Key.StartsWith("$",StringComparison.Ordinal) ||
                    item.Key.Equals("__type",StringComparison.OrdinalIgnoreCase)) throw Bad();
                CheckData(item.Value);
            }
        }
        var array = value as object[];
        if (array != null) foreach (var item in array) CheckData(item);
    }
    internal FanConfiguration(string text)
    {
        if (String.IsNullOrEmpty(text) || text.Length > MaxBytes) throw Bad();
        root = Dict(Json().DeserializeObject(text));
        CheckData(root);
        if (!Int32.TryParse(Convert.ToString(Value(root,"__VERSION__"),CultureInfo.InvariantCulture),
            NumberStyles.None,CultureInfo.InvariantCulture,out version) || version < 100 || version > 291)
            throw new InvalidDataException("Эта версия FanControl не поддерживается. Нужен файл из выпуска до 291 включительно.");
        app = Dict(Value(root,"FanControl") ?? Value(root,"Main"));
        if(Value(app,"Controls")!=null)
        {
            var identifiers=new HashSet<string>(StringComparer.Ordinal);
            foreach(var raw in Items(app,"Controls"))
            {
                var row=Dict(raw);
                string id=Source(row);
                if(id.Length==0 || !identifiers.Add(id))continue;
                var curve=Value(row,"SelectedFanCurve") as Map;
                channels.Add(new Channel{Id=id,Name=SafeText(Value(row,"NickName"))??id,
                    SensorId=Source(Value(row,"PairedFanSensor")),Curve=curve==null?null:SafeText(Value(curve,"Name")),
                    Hidden=Object.Equals(Value(row,"IsHidden"),true)});
            }
        }
        foreach (var key in new[]{"TemperatureSensors","CustomSensors"})
        {
            if (Value(app,key)==null) continue;
            foreach (var row in Items(app,key)) sources.Add(Source(row));
        }
        foreach (var row in Items(app,"FanCurves"))
        {
            var item = Dict(row);
            string id = Source(Value(item,"SelectedTempSource"));
            sources.Add(id);
            string name = Value(item,"Name") as string;
            if (String.IsNullOrWhiteSpace(name) || name.Length > 128 || name.Any(Char.IsControl)) continue;
            if(!names.Add(name))duplicateNames.Add(name);
            try
            {
                var curve = ReadGraph(item,name,id);
                if (curve != null) graphs.Add(curve);
            }
            catch (InvalidDataException) { /* An unsupported curve must not hide valid ones. */ }
        }
        sources.Remove("");
    }

    static int ReadBounded(Map node,string key,int min,int max,int fallback,Entry entry)
    {
        if (Value(node,key)==null) return fallback;
        double raw = Number(node[key]);
        int adjusted = (int)Math.Max(min,Math.Min(max,Math.Round(raw)));
        if (raw != adjusted) entry.Adjusted=true;
        return adjusted;
    }

    static Entry ReadGraph(Map item,string name,string source)
    {
        if (Value(item,"CommandMode") != null && Number(item["CommandMode"]) != 0) return null;
        var entry = new Entry { Name=name, Source=source };
        var pairs = new List<double[]>();
        if (Value(item,"Points") != null)
        {
            entry.Kind="график";
            if (Value(item,"MaximumCommand") != null && Number(item["MaximumCommand"]) != 100) return null;
            foreach (var point in Items(item,"Points"))
            {
                var parts = (point as string ?? "").Split(',');
                if (parts.Length != 2) throw Bad();
                pairs.Add(new[] {Number(parts[0]),Number(parts[1])});
            }
        }
        else if (Value(item,"MinimumFanSpeed") != null)
        {
            entry.Kind="линия";
            pairs.Add(new[] {Number(Value(item,"MinimumTemperature")), Number(item["MinimumFanSpeed"])});
            pairs.Add(new[] {Number(Value(item,"MaximumTemperature")), Number(Value(item,"MaximumFanSpeed"))});
        }
        else if (Value(item,"Percent") != null)
        {
            entry.Kind="постоянная";
            double value=Number(item["Percent"]);
            pairs.Add(new[] {20.0,value});
            pairs.Add(new[] {89.0,value});
        }
        else return null;
        if (pairs.Count < 2) return null;
        var points = new List<int>();
        double previous = Double.NegativeInfinity, previousSpeed = 0;
        foreach (double[] point in pairs)
        {
            double t = point[0], v = point[1];
            if (t <= previous || t < -50 || t > 200 || v < previousSpeed || v > 100) return null;
            previous=t;
            previousSpeed=v;
            if (t == 90 && v == 100 && points.Count >= 4) continue;
            int x = (int)Math.Max(20,Math.Min(89,Math.Floor(t)));
            int y = (int)Math.Max(20,Math.Ceiling(v));
            if (x != t || y != v) entry.Adjusted=true;
            if (points.Count >= 2 && points[points.Count-2] == x)
            {
                points[points.Count-1]=y;
                entry.Adjusted=true;
            }
            else { points.Add(x); points.Add(y); }
        }
        if (points.Count < 4 || points.Count > FanCurve.Limit*2) return null;
        if (previousSpeed < 100 || previous > 90) entry.Adjusted=true;
        var cfg = Tool.Settings.From(new FanCurve(points.ToArray()));
        var hysteresis = Value(item,"HysteresisConfig") as Map;
        if (hysteresis != null)
        {
            cfg.Delay=ReadBounded(hysteresis,"ResponseTimeDown",0,180,15,entry);
            cfg.Hysteresis=ReadBounded(hysteresis,"HysteresisValueDown",0,15,3,entry);
            if (Number(Value(hysteresis,"ResponseTimeUp") ?? 0) > 0 ||
                Number(Value(hysteresis,"HysteresisValueUp") ?? 0) > 0) entry.Adjusted=true;
        }
        else
        {
            cfg.Delay=ReadBounded(item,"SelectedResponseTime",0,180,15,entry);
            cfg.Hysteresis=ReadBounded(item,"SelectedHysteresis",0,15,3,entry);
            entry.Adjusted=true;
        }
        cfg.Validate();
        entry.Settings=cfg;
        return entry;
    }

    internal string Export(string name,string source,Tool.Settings settings)
    {
        if (!CanExport || !sources.Contains(source))
            throw new InvalidDataException("Выберите датчик из конфигурации FanControl 270–291.");
        if (!CoolingProfiles.ValidName(name) || names.Contains(name))
            throw new InvalidDataException("Укажите новое имя кривой до 40 знаков. Имя не должно совпадать с уже существующим.");
        settings.Validate();
        var copy = Dict(Json().DeserializeObject(Json().Serialize(root)));
        var target = Dict(copy["FanControl"]);
        if (Value(copy,"Sensors")==null || Value(copy,"MainWindow")==null || Items(target,"FanCurves").Length >= 1024)
            throw Bad();
        // User explicitly loads the copy, selects a control, then activates it
        // inside FanControl. Do not copy any active output flags into that file.
        foreach (var raw in Items(target,"Controls"))
        {
            var ctl=Dict(raw);
            if (!(Value(ctl,"Enable") is bool) || !(Value(ctl,"ManualControl") is bool)) throw Bad();
            ctl["Enable"]=false;
            ctl["ManualControl"]=false;
            ctl["ForceApply"]=false;
        }
        var graph=settings.Graph();
        var points=new List<string>();
        for (int i=0;i<graph.Count;++i)
            points.Add(String.Format(CultureInfo.InvariantCulture,"{0},{1}",graph.Temperature(i),graph.Speed(i)));
        points.Add("90,100");
        var curves = Items(target,"FanCurves").ToList();
        curves.Add(new Map {
            {"Name",name},{"IsHidden",false},{"CommandMode",0},
            {"SelectedTempSource",new Map{{"Identifier",source}}},{"Points",points.ToArray()},
            {"MaximumTemperature",100},{"MinimumTemperature",20},{"MaximumCommand",100},
            {"HysteresisConfig",new Map {
                {"ResponseTimeUp",0},{"ResponseTimeDown",settings.Delay},
                {"HysteresisValueUp",0},{"HysteresisValueDown",settings.Hysteresis},
                {"IgnoreHysteresisAtLimits",true}
            }}
        });
        target["FanCurves"]=curves.ToArray();
        string result=Json().Serialize(copy);
        if (Encoding.UTF8.GetByteCount(result) > MaxBytes) throw Bad();
        return result;
    }

    internal static void SaveCopy(string path,string json)
    {
        if (!String.Equals(Path.GetExtension(path),".json",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Файл должен иметь расширение .json.");
        using (var file = new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        using (var writer = new StreamWriter(file,new UTF8Encoding(false))) writer.Write(json);
    }
}
