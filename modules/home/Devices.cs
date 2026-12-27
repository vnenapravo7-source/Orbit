using System;
using System.IO;
using System.Drawing;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Web.Script.Serialization;
using Row=System.Collections.Generic.Dictionary<string,object>;

partial class Tool
{
    const string Power="devices.capabilities.on_off",RangeType="devices.capabilities.range",
        ColorType="devices.capabilities.color_setting",ModeType="devices.capabilities.mode",
        ToggleType="devices.capabilities.toggle";
    sealed class Target
    {
        public string Kind,Id,Name,House,Room,Location;
        public Row Data;
        public bool Scenario { get {return Kind=="scenarios";} }
        public bool Group { get {return Kind=="groups";} }
        public bool Sensor { get {return Rows(Data,"properties").Any();} }
        public bool Camera { get {return Field(Data,"type").StartsWith("devices.types.camera",StringComparison.Ordinal);} }
        public string Key {get{return Kind+"/"+Id;}}
        public string Title {get{return Location.Length==0?Name:Location+" · "+Name;}}
        public string[] Members;
        public string Status
        {
            get
            {
                if(Scenario) return Available(Data)?"Готов к запуску":"Сценарий отключён";
                var cap=Switch(Data);
                var state=State(cap);
                string sensor=Properties(Data).FirstOrDefault();
                if (state!=null) return (state.Value?"Включено":"Выключено")+
                    (sensor==null?"":" · "+sensor);
                if (sensor!=null) return sensor;
                if (cap!=null) return "Состояние неизвестно";
                string type=Field(Data,"type");
                return Camera?"Камера":Group?"Устройств в группе · "+Members.Length:
                    type.Contains(".light")?"Освещение":type.Contains(".thermostat")?"Климат":
                    type.Contains(".socket")?"Розетка":"Устройство";
            }
        }
    }
    sealed class HouseData
    {
        public readonly Dictionary<string,string> Houses=new Dictionary<string,string>(),
                                                   Rooms=new Dictionary<string,string>(),
                                                   RoomHouse=new Dictionary<string,string>();
        public readonly Dictionary<string,Target> Items=new Dictionary<string,Target>();
        public HouseData(Row data)
        {
            if(Field(data,"status")!="ok") throw new InvalidDataException("Сервис не подтвердил статус.");
            foreach(var h in Rows(data,"households"))
            {
                string id=Field(h,"id");
                if(IdValid(id)) Houses[id]=LabelOf(h,"Дом");
            }
            var byDevice=new Dictionary<string,string>();
            foreach(var room in Rows(data,"rooms"))
            {
                string id=Field(room,"id");
                if(!IdValid(id)) continue;
                Rooms[id]=LabelOf(room,"Комната");
                RoomHouse[id]=Field(room,"household_id");
                foreach(var member in Ids(room,"devices")) byDevice[member]=id;
            }
            foreach(string kind in new[]{"devices","groups","scenarios"})
            foreach(var value in Rows(data,kind))
            {
                string id=Field(value,"id");
                if(!IdValid(id)) continue;
                string room=Field(value,"room");
                if(!Rooms.ContainsKey(room) && kind=="devices" && byDevice.ContainsKey(id)) room=byDevice[id];
                string home=Field(value,"household_id");
                if(!Houses.ContainsKey(home) && RoomHouse.ContainsKey(room)) home=RoomHouse[room];
                var names=new List<string>();
                if(Houses.ContainsKey(home)) names.Add(Houses[home]);
                if(Rooms.ContainsKey(room)) names.Add(Rooms[room]);
                if(kind=="groups") names.Add("Группа");
                if(kind=="scenarios") names.Add("Сценарий");
                var target=new Target{Kind=kind,Id=id,Room=room,House=home,Name=LabelOf(value,"Без имени"),
                    Location=String.Join(" · ",names),Data=value,Members=Ids(value,"devices").Distinct().ToArray()};
                // user/info can return groups with only member IDs. Only infer
                // the basic power switch when EVERY member advertises it.
                if(target.Group && target.Members.Length>0 && target.Members.Length<=500 &&
                   !Rows(value,"capabilities").Any() && target.Members.All(member=>
                   Items.ContainsKey("devices/"+member) && Switch(Items["devices/"+member].Data)!=null))
                {
                    bool?[] states=target.Members.Select(member=>State(Switch(Items["devices/"+member].Data))).Distinct().ToArray();
                    var capability=new Row{{"type",Power}};
                    if(states.Length==1 && states[0].HasValue)
                        capability["state"]=new Row{{"instance","on"},{"value",states[0].Value}};
                    target.Data=new Row(value);
                    target.Data["capabilities"]=new[]{capability};
                }
                Items[target.Key]=target;
            }
        }
    }
    static string LabelOf(Row value,string fallback)
    {
        string name=Field(value,"name").Trim();
        if (name.Length==0) return fallback;
        return new string(name.Take(250).Select(x=>Char.IsControl(x)?' ':x).ToArray());
    }
    static bool IdValid(string id)
    {
        return !String.IsNullOrEmpty(id) && id.Length<=256 &&
            id.All(c=>Char.IsLetterOrDigit(c) || c=='_' || c=='-');
    }
    static object Value(Row row,string key)
    {
        object item;
        return row!=null && row.TryGetValue(key,out item)?item:null;
    }
    static string Field(Row row,string key){return Value(row,key) as string??"";}
    static Row Nested(Row row,string key){return Value(row,key) as Row;}
    static IEnumerable<Row> Rows(Row row,string key)
    {
        var items=Value(row,key) as System.Collections.IEnumerable;
        return items==null?Enumerable.Empty<Row>():items.OfType<Row>();
    }
    static IEnumerable<string> Ids(Row row,string key)
    {
        var items=Value(row,key) as System.Collections.IEnumerable;
        if(items==null || items is string)yield break;
        foreach(object item in items)
        {
            string id=item as string??Field(item as Row,"id");
            if(IdValid(id)) yield return id;
        }
    }
    static Row Switch(Row row)
    {
        return Rows(row,"capabilities").FirstOrDefault(cap=>Field(cap,"type")==Power);
    }
    static bool? State(Row cap)
    {
        var state=Nested(cap,"state");
        var value=Value(state,"value");
        return Field(state,"instance")=="on" && value is bool?(bool?)value:null;
    }
    static bool Available(Row scenario)
    {
        object active;
        return scenario!=null && (!scenario.TryGetValue("is_active",out active) || active is bool && (bool)active);
    }
    static bool Done(Row data,string id,string type=Power,string instance="on",bool group=false)
    {
        if (Field(data,"status")!="ok")return false;
        if(id==null)return true;
        var devices=Rows(data,"devices").ToArray();
        return devices.Length>0 && devices.All(d=>(group || Field(d,"id")==id) && !d.ContainsKey("error_code") &&
            Rows(d,"capabilities").Any(cap=>Field(cap,"type")==type &&
                Field(Nested(cap,"state"),"instance")==instance &&
                Field(Nested(Nested(cap,"state"),"action_result"),"status")=="DONE"));
    }
    static bool Confirmed(Row data,Command command)
    {
        if(!Done(data,command.Id,command.Type,command.Instance,command.Members!=null))return false;
        if(command.Members==null)return true;
        var responses=new HashSet<string>(Rows(data,"devices").Select(d=>Field(d,"id")));
        return responses.SetEquals(command.Members);
    }
    sealed class Command
    {
        public string Path,Body,Id,Type,Instance;
        public string[] Members;
        public static Command Scenario(string id)
        {
            if(!IdValid(id)) throw new ArgumentException("Неверный ID сценария.");
            return new Command{Path="scenarios/"+Uri.EscapeDataString(id)+"/actions",Body=""};
        }
        public static Command Action(Target item,string type,string instance,object value)
        {
            if (!IdValid(item.Id)) throw new ArgumentException("Неверный ID устройства.");
            var action=new[]{new {type=type,state=new {instance=instance,value=value}}};
            var ids=item.Group?item.Members:new[]{item.Id};
            if(ids.Length==0 || ids.Length>500 || ids.Any(id=>!IdValid(id)))
                throw new InvalidDataException("Проверьте состав группы.");
            var body=new {devices=ids.Select(id=>new {id=id,actions=action}).ToArray()};
            return new Command{Id=item.Id,Type=type,Instance=instance,Members=item.Group?ids:null,
                Path="devices/actions",Body=new JavaScriptSerializer().Serialize(body)};
        }
    }
    static readonly Dictionary<string,string> Values=new Dictionary<string,string>{
        {"auto","Авто"},{"cool","Охлаждение"},{"heat","Обогрев"},{"dry","Осушение"},
        {"fan_only","Вентиляция"},{"eco","Эко"},{"high","Высокая"},{"low","Низкая"},{"medium","Средняя"},
        {"quiet","Тихо"},{"turbo","Турбо"},{"normal","Обычный"},{"sleep","Сон"},{"max","Максимум"},
        {"min","Минимум"},{"horizontal","По горизонтали"},{"vertical","По вертикали"},
        {"stationary","Без движения"},{"swing","Качание"},{"on","Включено"},{"off","Выключено"},
        {"opened","Открыто"},{"closed","Закрыто"},{"detected","Обнаружено"},{"not_detected","Не обнаружено"},
        {"leak","Протечка"},{"dry_event","Сухо"},{"empty","Пусто"},{"full","Полный"},
        {"charged","Заряжено"},{"discharged","Разряжено"},{"pressed","Нажатие"},{"double_pressed","Двойное нажатие"},
        {"blue","Синий"},{"white","Белый"},{"red","Красный"},{"green","Зелёный"}};
    static readonly Dictionary<string,string> Names=new Dictionary<string,string>{
        {"temperature","Температура"},{"humidity","Влажность"},{"illumination","Освещённость"},
        {"battery_level","Заряд"},{"water_level","Вода"},{"co2_level","CO₂"},{"pm2.5_density","PM2.5"},
        {"pm1_density","PM1"},{"pm10_density","PM10"},{"tvoc","Летучие вещества"},{"voltage","Напряжение"},
        {"power","Мощность"},{"amperage","Ток"},{"pressure","Давление"},{"motion","Движение"},
        {"vibration","Вибрация"},{"open","Открытие"},{"smoke","Дым"},{"gas","Газ"},
        {"water_leak","Протечка"},{"button","Кнопка"},{"metering.electricity","Электричество"},
        {"electricity_meter","Расход энергии"},{"water_meter","Расход воды"},
        {"brightness","Яркость"},{"volume","Громкость"},{"thermostat","Климат"},{"fan_speed","Вентилятор"},
        {"swing","Направление"},{"work_speed","Скорость"},{"heat","Нагрев"},{"mode","Режим"},
        {"oscillation","Поворот"},{"ionization","Ионизация"},{"backlight","Подсветка"},
        {"mute","Без звука"},{"privacy","Приватность"},{"camera_sw_mute","Приватность камеры"},
        {"temperature_k","Температура света"},{"rgb","Цвет RGB"},{"hsv","Цвет HSV"},{"scene","Сценарий света"}};
    static readonly Dictionary<string,string> Units=new Dictionary<string,string>{
        {"unit.percent","%"},{"unit.temperature.celsius","°C"},{"unit.temperature.kelvin","К"},
        {"unit.temperature.fahrenheit","°F"},{"unit.illumination.lux","лк"},{"unit.pressure.mmhg","мм рт. ст."},
        {"unit.volt","В"},{"unit.watt","Вт"},{"unit.ampere","А"},{"unit.ppm","ppm"},
        {"unit.density.mcg_m3","мкг/м³"},{"unit.kilowatt_hour","кВт·ч"},{"unit.cubic_meter","м³"},
        {"unit.pressure.pascal","Па"},{"unit.pressure.atm","атм"}};
    static string Translate(Dictionary<string,string> names,string value)
    {
        string text;return names.TryGetValue(value,out text)?text:value;
    }
    static IEnumerable<string> Properties(Row row)
    {
        foreach(var property in Rows(row,"properties"))
        {
            var state=Nested(property,"state");
            var spec=Nested(property,"parameters");
            string code=Field(state,"instance"),unit=Field(state,"unit");
            if(code.Length==0)code=Field(spec,"instance");
            if(unit.Length==0)unit=Field(spec,"unit");
            if(code.Length==0) continue;
            var raw=Value(state,"value");
            string text=raw==null?"—":raw is bool?((bool)raw?"Да":"Нет"):
                raw is string?Translate(Values,(string)raw):Number(state,"value",0).ToString("0.##");
            yield return Translate(Names,code)+" · "+text+(unit.Length>0?" "+Translate(Units,unit):"");
        }
    }
    static decimal Number(Row row,string key,decimal fallback)
    {
        var value=Value(row,key);
        if (!(value is int || value is decimal || value is double || value is long)) return fallback;
        try { return Convert.ToDecimal(value,CultureInfo.InvariantCulture); }
        catch(OverflowException) { return fallback; }
    }
    sealed class Adjustment
    {
        public string Type,Instance,Name,Unit;
        public decimal Min,Max,Step;
        public string[] Choices,Labels;
        public Row State;
        public override string ToString(){return Name;}
    }
    static IEnumerable<Adjustment> AvailableSettings(Row row)
    {
        foreach(var cap in Rows(row,"capabilities"))
        {
            string type=Field(cap,"type");
            var spec=Nested(cap,"parameters");
            var state=Nested(cap,"state");
            string instance=Field(spec,"instance");
            if(instance.Length==0)instance=Field(state,"instance");
            if (type==RangeType && new[]{"brightness","temperature","humidity","volume"}.Contains(instance))
            {
                var range=Nested(spec,"range");
                bool light=instance=="brightness";
                decimal min=Number(range,"min",light?0:1),max=Number(range,"max",light?100:0);
                decimal step=Number(range,"precision",1);
                string unit=Translate(Units,Field(spec,"unit"));
                if(unit.Length==0)unit=instance=="temperature"?"°C":instance=="volume"?"":"%";
                if (min>=-100 && max<=1000 && max>min && step>=.001m && step<=max-min &&
                    (max-min)/step<=100000 && !Object.Equals(Value(spec,"random_access"),false))
                    yield return new Adjustment{Type=type,Instance=instance,Name=Translate(Names,instance),
                        Min=min,Max=max,Step=step,Unit=unit,State=state};
            }
            if (type==ModeType && new[]{"thermostat","fan_speed","swing","work_speed","heat","mode"}.Contains(instance))
            {
                var options=Rows(spec,"modes").Where(o=>Field(o,"value").Length>0 && Field(o,"value").Length<=48)
                    .GroupBy(o=>Field(o,"value")).Select(g=>g.First()).Take(160).ToArray();
                if(options.Length>0)
                    yield return new Adjustment{Type=type,Instance=instance,Name=Translate(Names,instance),
                        Choices=options.Select(m=>Field(m,"value")).ToArray(),
                        Labels=options.Select(m=>LabelOf(m,Translate(Values,Field(m,"value")))).ToArray(),State=state};
            }
            if(type==ToggleType && new[]{"oscillation","privacy","camera_sw_mute","mute","ionization","backlight"}.Contains(instance))
                yield return new Adjustment{Type=type,Instance=instance,Name=Translate(Names,instance),
                    Choices=new[]{"off","on"},Labels=new[]{"Выключено","Включено"},State=state};
            if(type==ColorType)
            {
                string model=Field(spec,"color_model");
                if (model=="rgb" || model=="hsv")
                    yield return new Adjustment{Type=type,Instance=model,Name=Translate(Names,model),
                        State=Field(state,"instance")==model?state:null};
                var range=Nested(spec,"temperature_k");
                decimal min=Number(range,"min",0),max=Number(range,"max",0);
                if(min>=1000 && min<max && max<=25000)
                    yield return new Adjustment{Type=type,Instance="temperature_k",Name=Names["temperature_k"],
                        Min=min,Max=max,Step=1,Unit="К",State=Field(state,"instance")=="temperature_k"?state:null};
                var scenes=Rows(Nested(spec,"color_scene"),"scenes").Select(s=>Field(s,"id"))
                    .Where(IdValid).Distinct().Take(100).ToArray();
                if(scenes.Length>0)
                    yield return new Adjustment{Type=type,Instance="scene",Name=Names["scene"],Choices=scenes,
                        Labels=scenes.Select(s=>Translate(Values,s)).ToArray(),State=state};
            }
        }
    }
    internal static Color FromHsv(int hue,int saturation,int brightness)
    {
        double h=Math.Max(0,Math.Min(359,hue))/60.0;
        double s=Math.Max(0,Math.Min(100,saturation))*.01,v=Math.Max(0,Math.Min(100,brightness))*.01;
        double c=v*s,x=c*(1-Math.Abs(h%2-1)),m=v-c;
        double r=h<1?c:h<2?x:h<4?0:h<5?x:c;
        double g=h<1?x:h<3?c:h<4?x:0;
        double b=h<2?0:h<3?x:h<5?c:x;
        return Color.FromArgb((int)Math.Round(255*(r+m)),(int)Math.Round(255*(g+m)),(int)Math.Round(255*(b+m)));
    }
}
