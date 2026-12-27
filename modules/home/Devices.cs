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
        public Target[] Related=new Target[0];
        public bool Incomplete;
        public bool Scenario { get {return Kind=="scenarios";} }
        public bool Group { get {return Kind=="groups";} }
        public bool Offline { get { return Field(Data,"state")=="offline" || Field(Data,"status")=="offline" ||
            Field(Data,"error_code").Length>0 || Group && Related.Any(t=>t.Offline); } }
        public bool CanChange { get { return !Scenario && !Offline && !Incomplete && (!Group || Members.Length>0 && Members.Length<=500); } }
        public bool Sensor { get {return Rows(Data,"properties").Any();} }
        public bool Camera { get {return Field(Data,"type").StartsWith("devices.types.camera",StringComparison.Ordinal);} }
        public string Key {get{return Kind+"/"+Id;}}
        public string Title {get{return Location.Length==0?Name:Location+" · "+Name;}}
        public string[] Members;
        public bool InLocation(string home,string room)
        {
            if((home.Length==0 || House==home) && (room.Length==0 || Room==room))return true;
            if(!Scenario && !Group)return false;
            if(House.Length>0 && home.Length!=0 && House!=home)return false;
            if(Scenario && Related.Length==0)return true;
            return Related.Any(t=>t.InLocation(home,room));
        }
        public bool Matches(string text)
        {
            return new[]{Title,Status}.Concat(Properties(Data)).Concat(Related.Select(t=>t.Title))
                .Any(line=>line.IndexOf(text,StringComparison.CurrentCultureIgnoreCase)>=0);
        }
        public string Status
        {
            get
            {
                if(Scenario) return Available(Data)?"Готов к запуску":"Сценарий отключён";
                if(Incomplete)return "Неполный состав группы";
                if(Offline)return Group?"Часть устройств недоступна":"Нет связи";
                var cap=Switch(Data);
                var state=State(cap);
                string sensor=String.Join(" · ",Properties(Data).Take(state==null?2:1));
                if(state==null && sensor.Contains("°") && sensor.Contains(" %"))
                    sensor=sensor.Replace("Температура · ","").Replace("Влажность · ","");
                if (state!=null) return (state.Value?"Включено":"Выключено")+
                    (sensor.Length==0?"":" · "+sensor);
                if (sensor.Length!=0) return sensor;
                if (cap!=null)
                {
                    if(Group)
                    {
                        int count=Related.Count(t=>State(Switch(t.Data))==true);
                        if(count>0)return "Включено "+count+" из "+Related.Length;
                    }
                    return "Состояние неизвестно";
                }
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
                if(target.Scenario)
                {
                    var ids=Rows(value,"steps").SelectMany(s=>Ids(Nested(s,"parameters"),"items")).Distinct();
                    target.Related=ids.Select(key=>Find(key)).Where(t=>t!=null).Take(500).ToArray();
                }
                if(target.Group)
                {
                    var raw=Value(value,"devices") as System.Collections.ICollection;
                    target.Related=target.Members.Take(500).Select(key=>Find(key,true)).Where(t=>t!=null).ToArray();
                    target.Incomplete=raw==null || raw.Count!=target.Related.Length || raw.Count>500 ||
                        target.Related.Any(d=>home.Length>0 && d.House.Length>0 && d.House!=home);
                    target.Data=new Row(value);
                    var caps=Rows(value,"capabilities").Where(c=>Field(c,"type")!=Power).ToList();
                    if(target.CanChange && target.Related.All(d=>Switch(d.Data)!=null))
                    {
                        bool?[] states=target.Related.Select(member=>State(Switch(member.Data))).Distinct().ToArray();
                        var capability=new Row{{"type",Power}};
                        if(states.Length==1 && states[0].HasValue)
                            capability["state"]=new Row{{"instance","on"},{"value",states[0].Value}};
                        caps.Add(capability);
                    }
                    target.Data["capabilities"]=caps;
                }
                if(!Houses.ContainsKey(home) && target.Related.Length>0)
                {
                    string single=target.Related[0].House;
                    if(Houses.ContainsKey(single) && target.Related.All(t=>t.House==single))
                    {
                        target.House=single;
                        target.Location=Houses[single]+" · "+target.Location;
                    }
                }
                Items[target.Key]=target;
            }
        }
        Target Find(string id,bool deviceOnly=false)
        {
            Target found;
            if(Items.TryGetValue("devices/"+id,out found))return found;
            return !deviceOnly && Items.TryGetValue("groups/"+id,out found)?found:null;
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
        if(command.Id==null)return Field(data,"status")=="ok";
        var wanted=command.Members??new[]{command.Id};
        var replies=Rows(data,"devices").ToArray();
        if(replies.Length!=wanted.Length || !new HashSet<string>(replies.Select(d=>Field(d,"id"))).SetEquals(wanted))
            return false;
        return command.Changes.All(change=>Done(data,command.Id,change.Type,change.Instance,command.Members!=null)) &&
            replies.All(reply=>Rows(reply,"capabilities").All(cap=>
                Field(Nested(Nested(cap,"state"),"action_result"),"status")=="DONE"));
    }
    sealed class Change
    {
        internal readonly string Type,Instance;
        internal readonly object Value;
        internal Change(string type,string instance,object value)
        {
            Type=type;Instance=instance;Value=value;
        }
    }
    sealed class Command
    {
        public string Path,Body,Id;
        public string[] Members;
        public Change[] Changes;
        public static Command Scenario(string id)
        {
            if(!IdValid(id)) throw new ArgumentException("Неверный ID сценария.");
            return new Command{Path="scenarios/"+Uri.EscapeDataString(id)+"/actions",Body=""};
        }
        public static Command Action(Target item,string type,string instance,object value)
        {
            return Bundle(item,new[]{new Change(type,instance,value)});
        }
        public static Command Bundle(Target item,IEnumerable<Change> settings)
        {
            if (!IdValid(item.Id) || !item.CanChange)throw new ArgumentException("Устройство недоступно.");
            var changes=settings.ToArray();
            if(changes.Length==0 || changes.Length>32 || changes.Count(s=>s.Type==ColorType)>1 ||
               changes.GroupBy(s=>s.Type+"/"+s.Instance).Any(g=>g.Count()!=1))
                throw new InvalidDataException("Проверьте выбранные параметры.");
            var advertised=SettingsFor(item);
            foreach(var change in changes)
            {
                if(change.Type==Power && change.Instance=="on" && change.Value is bool && Switch(item.Data)!=null)continue;
                var match=advertised.FirstOrDefault(x=>x.Type==change.Type && x.Instance==change.Instance);
                if(match==null || !match.Valid(change.Value))throw new InvalidDataException("Параметр недоступен.");
            }
            var action=changes.Select(c=>new {type=c.Type,state=new {instance=c.Instance,value=c.Value}}).ToArray();
            var ids=item.Group?item.Members:new[]{item.Id};
            if(ids.Length==0 || ids.Length>500 || ids.Any(id=>!IdValid(id)))
                throw new InvalidDataException("Проверьте состав группы.");
            var body=new {devices=ids.Select(id=>new {id=id,actions=action}).ToArray()};
            return new Command{Id=item.Id,Changes=changes,Members=item.Group?ids:null,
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
        {"blue","Синий"},{"white","Белый"},{"red","Красный"},{"green","Зелёный"},
        {"two","Второй"},{"one","Первый"},{"three","Третий"},{"four","Четвёртый"},{"five","Пятый"},
        {"very_high","Очень высокая"},{"very_low","Очень низкая"},{"silent","Бесшумный"},
        {"day","День"},{"night","Ночь"},{"rainbow","Радуга"},{"candle","Свеча"},{"sunrise","Рассвет"},
        {"sunset","Закат"},{"ocean","Океан"},{"party","Вечеринка"},{"reading","Чтение"},
        {"alarm","Тревога"},{"normal_event","Норма"},{"long_press","Удержание"}};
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
                raw is string?Translate(Values,(string)raw):Number(state,"value",decimal.MinValue)==decimal.MinValue?
                "—":Number(state,"value",0).ToString("0.##");
            var option=Rows(spec,"events").FirstOrDefault(e=>Value(e,"value")!=null && Object.Equals(Value(e,"value"),raw));
            if(option!=null)text=LabelOf(option,text);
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
        public string Key {get{return Type+"/"+Instance;}}
        // Only offer values every group member can receive. A range is a
        // discrete grid anchored at Min, not a continuous interval.
        public bool Intersect(Adjustment other)
        {
            if(other==null || other.Key!=Key)return false;
            object a=Value(State,"value"),b=Value(other.State,"value");
            if(Instance=="hsv"?new[]{"h","s","v"}.Any(k=>!Object.Equals(Value(a as Row,k),Value(b as Row,k))):
               !Object.Equals(a,b))State=null;
            if(Choices!=null)
            {
                var ids=Enumerable.Range(0,Choices.Length).Where(i=>other.Choices.Contains(Choices[i])).ToArray();
                Choices=ids.Select(i=>Choices[i]).ToArray();
                Labels=ids.Select(i=>Labels[i]).ToArray();
                return ids.Length>0;
            }
            if(Step==0)return true;
            if(Unit!=other.Unit || other.Step<=0)return false;
            if(HasSameGrid(other))return true;
            decimal first=Min+Math.Max(0,Decimal.Ceiling((other.Min-Min)/Step))*Step;
            decimal high=Math.Min(Max,other.Max);
            while(first<=high && (first-other.Min)%other.Step!=0)first+=Step;
            if(first>=high)return false;
            decimal next=first+Step;
            while(next<=high && (next-other.Min)%other.Step!=0)next+=Step;
            // A one-value overlap isn't a useful slider.
            if(next>high)return false;
            Min=first;Step=next-first;Max=Min+Decimal.Floor((high-Min)/Step)*Step;
            return true;
        }
        bool HasSameGrid(Adjustment other)
        {
            return Min==other.Min && Max==other.Max && Step==other.Step;
        }
        public bool Valid(object raw)
        {
            if(Type==ToggleType)return raw is bool;
            if(Choices!=null)return raw is string && Choices.Contains((string)raw);
            if(Instance=="rgb")return raw is int && (int)raw>=0 && (int)raw<=0xffffff;
            if(Instance=="hsv")
            {
                var hsv=raw as Row;
                return hsv!=null && hsv.Count==3 && new[]{"h","s","v"}.All(k=>
                    Value(hsv,k) is int && (int)Value(hsv,k)>=0 && (int)Value(hsv,k)<=(k=="h"?359:100));
            }
            if(Step<=0 || !(raw is decimal || raw is int))return false;
            decimal number=Convert.ToDecimal(raw,CultureInfo.InvariantCulture);
            return number>=Min && number<=Max && (number-Min)%Step==0;
        }
    }
    static Adjustment[] SettingsFor(Target target)
    {
        if(!target.CanChange)return new Adjustment[0];
        var members=target.Group?target.Related:new[]{target};
        List<Adjustment> common=null;
        foreach(var member in members)
        {
            var items=AvailableSettings(member.Data).GroupBy(c=>c.Key)
                .Where(g=>g.Count()==1).Select(g=>g.First()).ToList();
            if(common==null)common=items;
            else common.RemoveAll(item=>!item.Intersect(items.FirstOrDefault(c=>c.Key==item.Key)));
            if(common.Count==0)break;
        }
        return common==null?new Adjustment[0]:common.ToArray();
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
