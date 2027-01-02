using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

sealed class WeatherCity
{
    public string Name { get; set; }
    public string Region { get; set; }
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public override string ToString() { return String.IsNullOrEmpty(Region)?Name:Name+" · "+Region; }
}

sealed class WeatherReading
{
    internal DateTime Time;
    internal double? High, Low, Temperature, Wind, Rain, Humidity;
    internal int Code;
}

sealed class WeatherForecast
{
    static readonly CultureInfo Inv=CultureInfo.InvariantCulture;
    const string Daily="temperature_2m_max,temperature_2m_min,wind_speed_10m_max,relative_humidity_2m_mean";
    const string Hours="temperature_2m,precipitation_probability";
    internal WeatherReading Now;
    internal WeatherReading[] Hourly, DailyReadings;

    static Dictionary<string,object> Request(string url)
    {
        var request=(HttpWebRequest)WebRequest.Create(url);
        request.Timeout=request.ReadWriteTimeout=7000;
        request.AutomaticDecompression=DecompressionMethods.GZip|DecompressionMethods.Deflate;
        request.UserAgent="sTools-Weather/1";
        using(var response=request.GetResponse())
        using(var stream=response.GetResponseStream())
        using(var data=new MemoryStream())
        {
            var bytes=new byte[8192];
            int count;
            while((count=stream.Read(bytes,0,bytes.Length))>0)
            {
                if(data.Length+count>2*1024*1024)throw new IOException("Слишком большой ответ сервиса погоды.");
                data.Write(bytes,0,count);
            }
            var json=new JavaScriptSerializer {MaxJsonLength=2*1024*1024,RecursionLimit=24};
            return json.Deserialize<Dictionary<string,object>>(Encoding.UTF8.GetString(data.ToArray()));
        }
    }

    static object Value(Dictionary<string,object> data,string key)
    {
        object value;
        return data!=null && data.TryGetValue(key,out value)?value:null;
    }
    static object[] ArrayValue(Dictionary<string,object> data,string key)
    {
        var value=Value(data,key);
        var array=value as object[];
        if(array!=null)return array;
        var list=value as System.Collections.IList;
        return list==null?new object[0]:list.Cast<object>().ToArray();
    }
    static double? Number(object value)
    {
        double number;
        return value!=null && Double.TryParse(Convert.ToString(value,Inv),NumberStyles.Float,Inv,out number) &&
            !Double.IsNaN(number) && !Double.IsInfinity(number)?(double?)number:null;
    }
    static double? At(Dictionary<string,object> data,string key,int index)
    {
        var values=ArrayValue(data,key);
        return index>=0 && index<values.Length?Number(values[index]):null;
    }

    internal static WeatherCity[] Search(string text)
    {
        var result=Request("https://geocoding-api.open-meteo.com/v1/search?count=10&language=ru&name="+Uri.EscapeDataString(text));
        return ArrayValue(result,"results").OfType<Dictionary<string,object>>().Select(row=>{
            return new WeatherCity {
                Name=Value(row,"name") as string,
                Region=String.Join(", ",new[]{Value(row,"admin1") as string,Value(row,"country") as string}
                    .Where(x=>!String.IsNullOrWhiteSpace(x)).Distinct()),
                Latitude=Number(Value(row,"latitude"))??Double.NaN,
                Longitude=Number(Value(row,"longitude"))??Double.NaN };
        }).Where(ValidCity).ToArray();
    }
    internal static bool ValidCity(WeatherCity city)
    {
        return city!=null && !String.IsNullOrWhiteSpace(city.Name) && city.Name.Length<120 &&
            city.Latitude>=-90 && city.Latitude<=90 && city.Longitude>=-180 && city.Longitude<=180;
    }
    static string Coordinates(WeatherCity city)
    {
        if(!ValidCity(city))throw new InvalidDataException("Проверьте выбранный город.");
        return "latitude="+city.Latitude.ToString(Inv)+"&longitude="+city.Longitude.ToString(Inv)+"&timezone=auto&wind_speed_unit=ms";
    }
    static DateTime Time(object raw)
    {
        DateTime time;
        return DateTime.TryParseExact(raw as string,new[]{"yyyy-MM-dd","yyyy-MM-dd'T'HH:mm"},Inv,
            DateTimeStyles.None,out time)?time:DateTime.MinValue;
    }

    internal static WeatherForecast Current(WeatherCity city)
    {
        return ReadForecast(Request("https://api.open-meteo.com/v1/forecast?"+Coordinates(city)+
            "&forecast_days=16&current=temperature_2m,relative_humidity_2m,weather_code,wind_speed_10m&hourly="+Hours+
            "&daily="+Daily+",precipitation_probability_max"));
    }
    internal static WeatherForecast ReadForecast(Dictionary<string,object> data)
    {
        var current=Value(data,"current") as Dictionary<string,object>;
        var hour=Value(data,"hourly") as Dictionary<string,object>;
        var time=Time(Value(current,"time"));
        var hourly=ArrayValue(hour,"time").Select((v,i)=>new WeatherReading { Time=Time(v),
            Temperature=At(hour,"temperature_2m",i),Rain=At(hour,"precipitation_probability",i) })
            .Where(x=>x.Time!=DateTime.MinValue && x.Time>=time.Date.AddHours(time.Hour)).Take(6).ToArray();
        var days=ReadDaily(Value(data,"daily") as Dictionary<string,object>,false);
        if(time==DateTime.MinValue || days.Length==0)throw new InvalidDataException("Сервис не вернул прогноз для этого города.");
        return new WeatherForecast { Now=new WeatherReading {
            Time=time,Temperature=Number(Value(current,"temperature_2m")),Wind=Number(Value(current,"wind_speed_10m")),
            Humidity=Number(Value(current,"relative_humidity_2m")),Code=(int)(Number(Value(current,"weather_code"))??-1),
            Rain=hourly.Length>0?hourly[0].Rain:null }, Hourly=hourly, DailyReadings=days };
    }
    internal static WeatherReading[] Month(WeatherCity city)
    {
        var response=Request("https://seasonal-api.open-meteo.com/v1/seasonal?"+Coordinates(city)+
            "&forecast_days=30&daily="+Daily+",precipitation_sum");
        return ReadDaily(Value(response,"daily") as Dictionary<string,object>,true);
    }
    internal static WeatherReading[] ReadDaily(Dictionary<string,object> daily,bool seasonal)
    {
        return ArrayValue(daily,"time").Take(31).Select((v,i)=>{
            double? rain=At(daily,"precipitation_probability_max",i);
            if(seasonal)
            {
                // Approximate daily probability from members with at least 0.1 mm.
                var members=daily.Keys.Where(key=>key.StartsWith("precipitation_sum_member",StringComparison.Ordinal))
                    .Select(key=>At(daily,key,i)).Where(value=>value.HasValue).ToArray();
                if(members.Length>0)rain=100.0*members.Count(value=>value.Value>=0.1)/members.Length;
            }
            return new WeatherReading { Time=Time(v), High=At(daily,"temperature_2m_max",i), Low=At(daily,"temperature_2m_min",i),
                Wind=At(daily,"wind_speed_10m_max",i),Humidity=At(daily,"relative_humidity_2m_mean",i),Rain=rain };
        }).Where(day=>day.Time!=DateTime.MinValue).ToArray();
    }
}

sealed class WeatherDisplay : Control
{
    internal WeatherForecast Forecast;
    internal WeatherReading[] Month;
    internal string City, Message;
    internal int Mode;
    internal event Action ChooseCity;
    int selected;
    readonly System.Drawing.Text.PrivateFontCollection digits=new System.Drawing.Text.PrivateFontCollection();
    FontFamily digitFace;
    GCHandle digitData;
    static readonly CultureInfo Ru=CultureInfo.GetCultureInfo("ru-RU");
    static readonly Color Ink=Color.FromArgb(34,39,43), Sub=Color.FromArgb(90,96,102), Accent=Color.FromArgb(242,111,53);
    internal WeatherDisplay()
    {
        Dock=DockStyle.Fill;
        MinimumSize=new Size(220,190);
        TabStop=true;
        AccessibleName="Экран прогноза погоды";
        SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|
            ControlStyles.ResizeRedraw|ControlStyles.Selectable,true);
        using(var resource=typeof(WeatherDisplay).Assembly.GetManifestResourceStream("sTools.WeatherDigits.ttf"))
        {
            if(resource!=null)
            using(var data=new MemoryStream())
            {
                resource.CopyTo(data);
                var bytes=data.ToArray();
                digitData=GCHandle.Alloc(bytes,GCHandleType.Pinned);
                try
                {
                    digits.AddMemoryFont(digitData.AddrOfPinnedObject(),bytes.Length);
                    digitFace=digits.Families.FirstOrDefault();
                }
                catch(ArgumentException error){Console.Error.WriteLine("Шрифт прогноза: "+error.Message);}
            }
        }
    }
    internal void ChangePage(int page)
    {
        Mode=page;selected=0;Invalidate();
    }
    WeatherReading[] Range
    {
        get
        {
            if(Forecast==null)return new WeatherReading[0];
            if(Mode==1)return Forecast.DailyReadings.Take(7).ToArray();
            if(Month==null)return Forecast.DailyReadings;
            var near=Forecast.DailyReadings.ToDictionary(x=>x.Time.Date);
            return Month.Where(day=>!near.ContainsKey(day.Time.Date)).Concat(near.Values)
                .OrderBy(day=>day.Time).Take(30).ToArray();
        }
    }
    static string Format(double? value,string suffix)
    {
        return value.HasValue?Math.Round(value.Value).ToString("0",Ru)+suffix:"—";
    }
    protected override bool IsInputKey(Keys key)
    {
        return key==Keys.Left || key==Keys.Right || base.IsInputKey(key);
    }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if(Mode==0 || e.KeyCode!=Keys.Left && e.KeyCode!=Keys.Right)return;
        SelectDay(selected+(e.KeyCode==Keys.Left?-1:1));
        e.Handled=true;
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if(e.Button==MouseButtons.Left && (Forecast==null || e.Y<34) && ChooseCity!=null)
        {
            ChooseCity();
            return;
        }
        if(Mode==0 || e.Button!=MouseButtons.Left)return;
        Focus();
        SelectDay((int)Math.Round((e.X-45.0)/(Math.Max(1,Width-90))*(Range.Length-1)));
    }
    void SelectDay(int index)
    {
        selected=Math.Max(0,Math.Min(Range.Length-1,index));
        Invalidate();
    }
    static void Label(Graphics g,string value,Font face,Brush brush,float x,float y)
    {
        g.DrawString(value??"",face,brush,x,y);
    }
    static void Symbol(Graphics g,int code,float x,float y,float size)
    {
        float c=x+size/2,m=y+size/2,r=size*.18f;
        using(var pen=new Pen(Ink,1.35f){StartCap=LineCap.Round,EndCap=LineCap.Round})
        {
            if(code<=2 && code>=0)
            {
                g.DrawEllipse(pen,c-r,m-r,r*2,r*2);
                for(int i=0;i<8;i++)
                {
                    double a=Math.PI*i/4;
                    g.DrawLine(pen,c+(float)Math.Cos(a)*r*1.35f,m+(float)Math.Sin(a)*r*1.35f,
                        c+(float)Math.Cos(a)*r*1.95f,m+(float)Math.Sin(a)*r*1.95f);
                }
                if(code==2)
                {
                    g.DrawLine(pen,x+size*.14f,y+size*.87f,x+size*.78f,y+size*.87f);
                    g.DrawLine(pen,x+size*.23f,y+size*.94f,x+size*.88f,y+size*.94f);
                }
            }
            else
            {
                g.DrawArc(pen,x+size*.1f,y+size*.32f,size*.32f,size*.37f,85,195);
                g.DrawArc(pen,x+size*.32f,y+size*.16f,size*.40f,size*.39f,175,185);
                g.DrawArc(pen,x+size*.65f,y+size*.34f,size*.26f,size*.34f,265,185);
                g.DrawLine(pen,x+size*.25f,y+size*.67f,x+size*.79f,y+size*.67f);
                if(code>=51)
                    for(int i=0;i<3;i++)
                    {
                        float at=x+size*(.32f+.17f*i);
                        if(code>=71 && code<=77)g.DrawEllipse(pen,at,y+size*.79f,2.4f,2.4f);
                        else g.DrawLine(pen,at,y+size*.77f,at-4,y+size*.86f);
                    }
            }
        }
    }
    internal static GraphicsPath Rounded(RectangleF rect,float radius)
    {
        var path=new GraphicsPath();
        float side=radius*2;
        path.AddArc(rect.X,rect.Y,side,side,180,90);
        path.AddArc(rect.Right-side,rect.Y,side,side,270,90);
        path.AddArc(rect.Right-side,rect.Bottom-side,side,side,0,90);
        path.AddArc(rect.X,rect.Bottom-side,side,side,90,90);
        path.CloseFigure();
        return path;
    }
    internal static void Composite(Graphics output,Size size,Action<Graphics> paint)
    {
        if(size.Width<2 || size.Height<2)return;
        const int scale=3;
        using(var surface=new Bitmap(size.Width*scale,size.Height*scale,PixelFormat.Format32bppPArgb))
        using(var frame=new Bitmap(size.Width,size.Height,PixelFormat.Format32bppPArgb))
        {
            using(var g=Graphics.FromImage(surface))
            {
                g.ScaleTransform(scale,scale);
                g.SmoothingMode=SmoothingMode.AntiAlias;
                g.PixelOffsetMode=PixelOffsetMode.HighQuality;
                g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.AntiAlias;
                paint(g);
            }
            var source=surface.LockBits(new Rectangle(Point.Empty,surface.Size),ImageLockMode.ReadOnly,surface.PixelFormat);
            try
            {
                var destination=frame.LockBits(new Rectangle(Point.Empty,frame.Size),ImageLockMode.WriteOnly,frame.PixelFormat);
                try
                {
                    var rows=new byte[Math.Abs(source.Stride)*scale];
                    var line=new byte[frame.Width*4];
                    for(int y=0;y<frame.Height;y++)
                    {
                        for(int row=0;row<scale;row++)
                            Marshal.Copy(IntPtr.Add(source.Scan0,(y*scale+row)*source.Stride),rows,
                                row*Math.Abs(source.Stride),Math.Abs(source.Stride));
                        for(int x=0;x<frame.Width;x++)
                            for(int c=0;c<4;c++)
                            {
                                int sum=0;
                                for(int dy=0;dy<scale;dy++)
                                    for(int dx=0;dx<scale;dx++)
                                        sum+=rows[dy*Math.Abs(source.Stride)+(x*scale+dx)*4+c];
                                line[x*4+c]=(byte)((sum+scale*scale/2)/(scale*scale));
                            }
                        Marshal.Copy(line,0,IntPtr.Add(destination.Scan0,y*destination.Stride),line.Length);
                    }
                }
                finally{frame.UnlockBits(destination);}
            }
            finally{surface.UnlockBits(source);}
            output.DrawImageUnscaled(frame,Point.Empty);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Composite(e.Graphics,ClientSize,PaintScreen);
    }
    void PaintScreen(Graphics g)
    {
        var panel=new Rectangle(0,0,Width,Height);
        if(panel.Width<30 || panel.Height<30)return;
        using(var outline=Rounded(new RectangleF(1,1,Width-2,Height-2),20))
        using(var backdrop=new LinearGradientBrush(panel,Color.FromArgb(225,229,232),Color.FromArgb(220,224,227),125))
        using(var light=new PathGradientBrush(outline) {
            CenterPoint=new PointF(Width*.54f,Height*.49f),CenterColor=Color.FromArgb(49,255,255,255),
            SurroundColors=new[]{Color.FromArgb(0,255,255,255)} })
        using(var mesh=new HatchBrush(HatchStyle.Percent05,Color.FromArgb(30,76,83,91),Color.Transparent))
        using(var ink=new SolidBrush(Ink))
        using(var sub=new SolidBrush(Sub))
        using(var accent=new SolidBrush(Accent))
        using(var mono=new Font("Consolas",9,FontStyle.Regular))
        using(var normal=new Font("Segoe UI",11,FontStyle.Regular))
        using(var heading=new Font("Segoe UI",24,FontStyle.Bold,GraphicsUnit.Pixel))
        using(var large=digitFace==null ?
            new Font("Segoe UI Light",Math.Min(120,Height*.36f),FontStyle.Regular,GraphicsUnit.Pixel) :
            new Font(digitFace,Math.Min(120,Height*.36f),FontStyle.Regular,GraphicsUnit.Pixel))
        {
            g.Clear(Color.FromArgb(235,239,242));
            g.FillPath(backdrop,outline);
            g.FillPath(light,outline);
            g.FillPath(mesh,outline);
            // Taper the bevel toward the center of the recessed panel.
            for(int i=0;i<9;i++)
            {
                var box=new RectangleF(1+i,1+i,Width-2-i*2,Height-2-i*2);
                if(box.Width<24 || box.Height<24)break;
                using(var inset=Rounded(box,20-i))
                using(var edge=new LinearGradientBrush(box,Color.FromArgb(82-i*9,108,119,130),
                    Color.FromArgb(170-i*18,255,255,255),68))
                using(var rim=new Pen(edge))g.DrawPath(rim,inset);
            }
            string place=(City??"Погода").ToUpper(Ru);
            if(place.Length>28)place=place.Substring(0,27)+"…";
            string context=Mode==0 && Forecast!=null ? Forecast.Now.Time.ToString("ddd dd",Ru).ToUpper(Ru) : "ПРОГНОЗ";
            Label(g,place+"  ·  "+context,mono,sub,32,28);
            if(Mode!=0)Label(g,"°C",mono,sub,Width-49,28);
            if(Forecast==null)
            {
                g.DrawString(Message??"Выберите город",normal,ink,new RectangleF(32,57,Width-64,Height-70));
                return;
            }
            if(Mode==0)
            {
                var now=Forecast.Now;
                Label(g,Format(now.Temperature,"°"),large,ink,22,44);
                if(now.Code>=0)Symbol(g,now.Code,Width-145,67,108);
                float y=43+large.GetHeight(g);
                Label(g,Conditions(now.Code),heading,ink,32,y);
                var today=Forecast.DailyReadings[0];
                Label(g,Format(today.High,"°")+" / "+Format(today.Low,"°"),mono,sub,Width-108,y+8);
                Reading(g,now,mono,sub,y+37);
                using(var rule=new Pen(Color.FromArgb(44,Sub)))g.DrawLine(rule,32,Height-103,Width-32,Height-103);
                float step=(Width-64f)/Math.Max(1,Forecast.Hourly.Length);
                for(int i=0;i<Forecast.Hourly.Length;i++)
                {
                    var hour=Forecast.Hourly[i];
                    float x=32+i*step;
                    Label(g,i==0?"СЕЙЧАС":hour.Time.ToString("HH:mm"),mono,sub,x,Height-88);
                    Label(g,Format(hour.Temperature,"°"),normal,ink,x,Height-66);
                    using(var track=new Pen(Color.FromArgb(50,Sub),3){StartCap=LineCap.Round,EndCap=LineCap.Round})
                        g.DrawLine(track,x+3,Height-31,x+step-10,Height-31);
                    using(var bar=new Pen(i==0?Accent:Ink,3){StartCap=LineCap.Round,EndCap=LineCap.Round})
                        g.DrawLine(bar,x+3,Height-31,x+Math.Min(step-11,23),Height-31);
                }
                return;
            }
            var range=Range;
            Label(g,range.Length==0?"Прогноз":Mode==1 && range.Length==7?"Следующие 7 дней":
                range.Length==30?"Следующие 30 дней":"Прогноз на "+range.Length+
                (range.Length%10==1 && range.Length!=11?" день":range.Length%10>=2 && range.Length%10<=4 &&
                    (range.Length<12 || range.Length>14)?" дня":" дней"),heading,ink,32,49);
            if(range.Length==0)return;
            int dayIndex=Math.Min(selected,range.Length-1);
            var active=range[dayIndex];
            Label(g,active.Time.ToString("ddd, d MMM",Ru)+"  "+Format(active.High,"°")+" / "+Format(active.Low,"°"),
                mono,ink,32,Height-52);
            Reading(g,active,mono,sub,Height-29);
            var temps=range.SelectMany(day=>new[]{day.High,day.Low}).Where(x=>x.HasValue).Select(x=>x.Value).ToArray();
            if(temps.Length==0)return;
            float left=45,width=Width-90,top=114,bottom=Height-104;
            if(bottom<=top)return;
            double low=temps.Min()-3,span=temps.Max()-low+3;
            Func<double,float> ordinate=t=>bottom-(float)((t-low)/span)*(bottom-top);
            using(var baseLine=new Pen(Color.FromArgb(19,Sub)))
            using(var maximum=new Pen(Ink,2.7f){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round})
            using(var minimum=new Pen(Color.FromArgb(155,Sub),1.9f){DashPattern=new[]{1f,3.3f},DashCap=DashCap.Round})
            using(var paper=new SolidBrush(Color.FromArgb(225,227,229)))
            {
                for(int i=0;i<4;i++)
                {
                    float y=top+(bottom-top)*i/3;
                    g.DrawLine(baseLine,left,y,left+width,y);
                }
                var marks=new[]{true,false};
                foreach(bool high in marks)
                {
                    var points=new PointF?[range.Length];
                    for(int i=0;i<range.Length;i++)
                    {
                        var value=high?range[i].High:range[i].Low;
                        if(value.HasValue)points[i]=new PointF(left+width*i/Math.Max(1,range.Length-1),ordinate(value.Value));
                    }
                    using(var curve=new GraphicsPath())
                    {
                        for(int i=1;i<points.Length;i++)
                        {
                            if(!points[i-1].HasValue || !points[i].HasValue){curve.StartFigure();continue;}
                            var start=points[i-1].Value;
                            var end=points[i].Value;
                            curve.AddLines(TemperatureSegment(start,end));
                        }
                        if(curve.PointCount>0)g.DrawPath(high?maximum:minimum,curve);
                    }
                    if(!high)continue;
                    for(int i=0;i<points.Length;i++)
                    {
                        if(!points[i].HasValue || Mode!=1 && i!=dayIndex)continue;
                        var point=points[i].Value;
                        g.FillEllipse(i==dayIndex?accent:paper,point.X-4.7f,point.Y-4.7f,9.4f,9.4f);
                        if(i!=dayIndex)g.DrawEllipse(maximum,point.X-4.7f,point.Y-4.7f,9.4f,9.4f);
                        if(Width>335 || i==dayIndex)Label(g,Format(range[i].High,"°"),normal,ink,point.X-12,point.Y-27);
                    }
                }
            }
            for(int i=0;i<range.Length;i++)
                if(Mode==1 || i==range.Length-1 || i%7==0 && i<range.Length-3)
                {
                    float x=left+width*i/Math.Max(1,range.Length-1);
                    string day=range[i].Time.ToString(Mode==1?"ddd":"dd",Ru).ToUpper(Ru);
                    using(var center=new StringFormat {Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center})
                    {
                        if(i==dayIndex)
                        {
                            using(var chip=Rounded(new RectangleF(x-17,bottom+12,34,19),9))g.FillPath(accent,chip);
                            g.DrawString(day,mono,Brushes.White,new PointF(x,bottom+21),center);
                        }
                        else g.DrawString(day,mono,sub,new PointF(x,bottom+21),center);
                    }
                }
            if(Mode==2)Label(g,Message??"Доступно "+range.Length+" дней",mono,sub,32,81);
        }
    }
    internal static PointF[] TemperatureSegment(PointF start,PointF end)
    {
        int steps=Math.Max(4,(int)Math.Ceiling((end.X-start.X)*.65f));
        var samples=new PointF[steps+1];
        for(int i=0;i<=steps;i++)
        {
            float t=(float)i/steps;
            float smooth=t*t*(3-2*t);
            samples[i]=new PointF(start.X+(end.X-start.X)*t,start.Y+(end.Y-start.Y)*smooth);
        }
        return samples;
    }
    static string Conditions(int code)
    {
        if(code<0)return "Сегодня";
        if(code==0)return "Ясно";
        if(code<=2)return "Переменная облачность";
        if(code==3)return "Пасмурно";
        if(code<=48)return "Туман";
        if(code<=57)return "Морось";
        if(code<=67)return "Дождь";
        if(code<=77 || code==85 || code==86)return "Снег";
        if(code<=82)return "Ливень";
        return "Гроза";
    }
    void Reading(Graphics g,WeatherReading sample,Font font,Brush brush,float y)
    {
        string[] labels={"Ветер "+Format(sample.Wind," м/с"),"Осадки "+Format(sample.Rain,"%"),"Влажность "+Format(sample.Humidity,"%")};
        float step=(Width-64f)/3;
        for(int i=0;i<labels.Length;i++)Label(g,labels[i],font,brush,32+step*i,y);
    }
    protected override void Dispose(bool disposing)
    {
        if(disposing)
        {
            if(digitFace!=null){digitFace.Dispose();digitFace=null;}
            digits.Dispose();
            if(digitData.IsAllocated)digitData.Free();
        }
        base.Dispose(disposing);
    }
}

sealed class WeatherTab : Button
{
    readonly int style;
    internal bool Selected;
    bool held;
    internal WeatherTab(string title,int index)
    {
        Text=title;
        style=index;
        Dock=DockStyle.Fill;
        FlatStyle=FlatStyle.Flat;
        Margin=new Padding(2,0,2,0);
        SetStyle(ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,true);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        WeatherDisplay.Composite(e.Graphics,ClientSize,PaintButton);
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if(e.Button==MouseButtons.Left){held=true;Invalidate();}
        base.OnMouseDown(e);
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        held=false;Invalidate();
        base.OnMouseUp(e);
    }
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        held=false;Invalidate();
        base.OnMouseCaptureChanged(e);
    }
    void PaintButton(Graphics g)
    {
        g.Clear(Color.FromArgb(232,236,238));
        var bounds=new Rectangle(2,2,Width-4,Height-9);
        if(bounds.Width<29 || bounds.Height<20)return;
        bool inset=Selected || held;
        var ink=Color.FromArgb(39,44,49);
        var accent=Color.FromArgb(227,95,42);
        using(var frame=WeatherDisplay.Rounded(bounds,15))
        using(var shade=new LinearGradientBrush(bounds,inset?Color.FromArgb(214,217,220):Color.FromArgb(236,239,241),
            Color.FromArgb(232,235,237),90))
        using(var icon=new Pen(ink,1.1f){StartCap=LineCap.Round,EndCap=LineCap.Round})
        using(var spot=new SolidBrush(accent))
        using(var text=new SolidBrush(ink))
        using(var face=new Font("Segoe UI",16,FontStyle.Bold,GraphicsUnit.Pixel))
        using(var label=new StringFormat {LineAlignment=StringAlignment.Center,Trimming=StringTrimming.EllipsisCharacter,
            FormatFlags=StringFormatFlags.NoWrap,Alignment=style==3?StringAlignment.Center:StringAlignment.Near})
        {
            for(int i=3;i>=1;i--)
            {
                var box=Rectangle.Inflate(bounds,i,i);
                box.Offset(0,inset?0:3);
                using(var shadow=WeatherDisplay.Rounded(box,15+i))
                using(var brush=new SolidBrush(inset?Color.FromArgb(25,255,255,255):Color.FromArgb(18,96,109,122)))
                    g.FillPath(brush,shadow);
            }
            g.FillPath(shade,frame);
            for(int i=0;i<4;i++)
            {
                var bevel=Rectangle.Inflate(bounds,-i,-i);
                using(var edge=new LinearGradientBrush(bevel,
                    inset?Color.FromArgb(84-i*18,133,141,151):Color.FromArgb(160-i*32,255,255,255),
                    inset?Color.FromArgb(185-i*33,255,255,255):Color.FromArgb(35-i*8,103,116,132),74))
                using(var stroke=new Pen(edge))
                using(var path=WeatherDisplay.Rounded(bevel,15-i))g.DrawPath(stroke,path);
            }
            if(Focused && ShowFocusCues)
            using(var outline=new Pen(Color.FromArgb(130,46,71,90),1))
            using(var focus=WeatherDisplay.Rounded(Rectangle.Inflate(bounds,-4,-4),8))g.DrawPath(outline,focus);
            int middle=bounds.Y+bounds.Height/2;
            int y=middle-5;
            if(style==3)
            {
                g.DrawString(Text,face,text,bounds,label);
                return;
            }
            if(style==0)
            {
                g.DrawArc(icon,11,y,9,9,182,154);
                g.DrawLine(icon,15,y-3,15,y-1);
                g.DrawLine(icon,11,y-1,12,y+1);
                g.DrawArc(icon,13,y+4,10,6,175,180);
                g.DrawLine(icon,13,y+10,23,y+10);
            }
            else
            {
                g.DrawRectangle(icon,10,y,12,10);
                g.DrawLine(icon,10,y+3,22,y+3);
                g.DrawLine(icon,13,y-2,13,y+1);
                g.DrawLine(icon,19,y-2,19,y+1);
                if(style==2)g.DrawLine(icon,12,y+7,20,y+7);
            }
            if(Selected)g.FillEllipse(spot,bounds.Right-13,middle-2.5f,5,5);
            else using(var mark=new Pen(Color.FromArgb(124,130,135),.8f))
                g.DrawEllipse(mark,bounds.Right-13,middle-2.5f,5,5);
            g.DrawString(Text,face,text,new RectangleF(30,bounds.Y,bounds.Width-47,bounds.Height),label);
        }
    }
}

sealed class WeatherPin : CheckBox
{
    internal WeatherPin()
    {
        AutoSize=false;
        Cursor=Cursors.Hand;
        SetStyle(ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer,true);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(BackColor);
        e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
        int y=(Height-17)/2;
        using(var path=WeatherDisplay.Rounded(new Rectangle(1,y,31,17),8))
        using(var track=new SolidBrush(Checked?Color.FromArgb(235,111,55):Color.FromArgb(183,191,197)))
            e.Graphics.FillPath(track,path);
        e.Graphics.FillEllipse(Brushes.White,Checked?17:3,y+2,13,13);
        TextRenderer.DrawText(e.Graphics,Text,Font,new Rectangle(40,0,Width-40,Height),
            ForeColor,TextFormatFlags.VerticalCenter|TextFormatFlags.NoPadding);
        if(Focused && ShowFocusCues)ControlPaint.DrawFocusRectangle(e.Graphics,ClientRectangle);
    }
}

sealed class Tool : Orbit
{
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window,int attribute,ref int value,int length);
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr window,uint message,IntPtr wparam,IntPtr lparam);
    public sealed class Settings
    {
        public WeatherCity City { get; set; }
        public bool Top { get; set; }
    }
    readonly JavaScriptSerializer json=new JavaScriptSerializer {MaxJsonLength=8192};
    readonly string file=Path.Combine(Root,"weather.json");
    readonly WeatherDisplay screen=new WeatherDisplay();
    readonly TextBox query=new TextBox {Width=134,MaxLength=88,AccessibleName="Поиск города"};
    readonly ListBox cities=new ListBox {AccessibleName="Результаты поиска",BorderStyle=BorderStyle.None,IntegralHeight=false,DrawMode=DrawMode.OwnerDrawFixed};
    readonly Label state=new Label {Dock=DockStyle.Top,Height=25,AutoEllipsis=true};
    Panel cityPanel;
    ToolTip tips;
    readonly WeatherTab[] tabs=new WeatherTab[3];
    Settings settings=new Settings();
    bool initialized, populating, finding, loadingMonth;
    WeatherCity displayedCity;
    int revision;
    DateTime updated;

    protected override void StartModule()
    {
        Text="sTools · Погода";
        FormBorderStyle=FormBorderStyle.None;
        StartPosition=FormStartPosition.CenterScreen;
        ClientSize=new Size(452,469);
        MinimumSize=new Size(420,440);
        MaximizeBox=false;
        DoubleBuffered=true;
        Padding=new Padding(19,19,19,15);
        try { if(File.Exists(file) && new FileInfo(file).Length<=8192)settings=json.Deserialize<Settings>(File.ReadAllText(file))??settings; }
        catch(Exception e){ state.Text=e.Message; }
        TopMost=settings.Top;
        var pin=new WeatherPin { Text="Поверх окон",Checked=settings.Top,Bounds=new Rectangle(23,244,187,38) };
        pin.CheckedChanged+=(s,e)=>{TopMost=settings.Top=pin.Checked;Save();};
        var find=new WeatherTab("Найти",3){Dock=DockStyle.None,Bounds=new Rectangle(257,56,112,38)};
        find.Click+=(s,e)=>SearchCity();
        query.KeyDown+=(s,e)=>{if(e.KeyCode==Keys.Enter){e.SuppressKeyPress=true;SearchCity();}};
        var refresh=new WeatherTab("Обновить",3){Dock=DockStyle.None,Bounds=new Rectangle(257,244,112,38)};
        refresh.Click+=(s,e)=>RefreshWeather();
        cityPanel=new Panel {Size=new Size(390,294),BackColor=Color.FromArgb(230,234,236),
            Font=new Font("Segoe UI",10,FontStyle.Regular),ForeColor=Color.FromArgb(39,44,49),Visible=false};
        var title=new Label {Text="Город и настройки",AutoSize=true,Location=new Point(20,19),
            Font=new Font("Segoe UI",13,FontStyle.Bold)};
        var close=new WeatherTab("×",3){Dock=DockStyle.None,Bounds=new Rectangle(332,9,38,34),AccessibleName="Закрыть настройки погоды"};
        close.Click+=(s,e)=>cityPanel.Hide();
        var input=new Panel {Location=new Point(22,59),Size=new Size(223,31),BackColor=Color.FromArgb(248,250,251),Padding=new Padding(8,6,8,2)};
        using(var field=WeatherDisplay.Rounded(input.ClientRectangle,9))input.Region=new Region(field);
        query.BorderStyle=BorderStyle.None;
        query.Dock=DockStyle.Fill;
        query.BackColor=input.BackColor;
        input.Controls.Add(query);
        cities.SetBounds(22,123,345,108);
        cities.ItemHeight=28;
        cities.BackColor=Color.FromArgb(240,243,244);
        using(var results=WeatherDisplay.Rounded(cities.ClientRectangle,9))cities.Region=new Region(results);
        cities.ForeColor=cityPanel.ForeColor;
        cities.DrawItem+=delegate(object sender,DrawItemEventArgs e) {
            if(e.Index<0)return;
            using(var fill=new SolidBrush((e.State&DrawItemState.Selected)!=0?Color.FromArgb(252,227,211):cities.BackColor))
                e.Graphics.FillRectangle(fill,e.Bounds);
            TextRenderer.DrawText(e.Graphics,cities.Items[e.Index].ToString(),cities.Font,
                Rectangle.Inflate(e.Bounds,-8,0),cities.ForeColor,TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis);
        };
        state.Dock=DockStyle.None;
        state.SetBounds(22,99,345,22);
        state.Text="Введите название города";
        cityPanel.Controls.AddRange(new Control[]{title,close,input,find,cities,pin,refresh,state});
        cityPanel.Paint+=(s,e)=>{
            e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
            using(var edge=new Pen(Color.FromArgb(246,249,250)))
            using(var border=WeatherDisplay.Rounded(Rectangle.Inflate(cityPanel.ClientRectangle,-1,-1),16))
                e.Graphics.DrawPath(edge,border);
        };
        using(var outline=WeatherDisplay.Rounded(cityPanel.ClientRectangle,16))cityPanel.Region=new Region(outline);
        tips=new ToolTip();
        tips.SetToolTip(screen,"Нажмите на название города для выбора");
        var commands=new ContextMenuStrip();
        commands.Items.Add("Выбрать город…",null,(s,e)=>BeginInvoke((Action)(()=>ShowOptions(screen))));
        var keep=(ToolStripMenuItem)commands.Items.Add("Поверх окон",null,(s,e)=>pin.Checked=!pin.Checked);
        commands.Items.Add("Обновить прогноз",null,(s,e)=>RefreshWeather());
        commands.Items.Add(new ToolStripSeparator());
        commands.Items.Add("← В каталог sTools",null,(s,e)=>{ReturnToCatalogue();Hide();});
        commands.Items.Add("Закрыть",null,(s,e)=>Close());
        commands.Opening+=(s,e)=>keep.Checked=TopMost;
        ContextMenuStrip=screen.ContextMenuStrip=commands;
        screen.ChooseCity+=()=>ShowOptions(screen);
        Action selectCity=()=>{
            var city=cities.SelectedItem as WeatherCity;
            if(populating || city==null)return;
            settings.City=city;cityPanel.Hide();Save();RefreshWeather();
        };
        cities.MouseClick+=(s,e)=>{if(cities.IndexFromPoint(e.Location)>=0)selectCity();};
        cities.KeyDown+=(s,e)=>{if(e.KeyCode==Keys.Enter){e.SuppressKeyPress=true;selectCity();}};
        var nav=new TableLayoutPanel {Dock=DockStyle.Bottom,Height=66,ColumnCount=3,RowCount=1,
            Padding=new Padding(0,10,0,0),BackColor=Color.FromArgb(232,236,238)};
        string[] labels={"Сегодня","Неделя","Месяц"};
        for(int i=0;i<tabs.Length;i++)
        {
            int index=i;
            var button=tabs[i]=new WeatherTab(labels[i],i);
            button.Click+=(s,e)=>Page(index);
            nav.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100f/3));
            nav.Controls.Add(button,i,0);
        }
        Controls.AddRange(new Control[]{screen,nav,cityPanel});
        Hotkey(Keys.W,Open);
        Shown+=(s,e)=>{
            if(Environment.OSVersion.Platform!=PlatformID.Win32NT)return;
            int round=2;
            try{DwmSetWindowAttribute(Handle,33,ref round,sizeof(int));}
            catch(EntryPointNotFoundException){}
        };
        Page(0);
        Every(60000,delegate {
            if(Visible && WeatherForecast.ValidCity(settings.City) && (DateTime.UtcNow-updated).TotalMinutes>=15)
                RefreshWeather();
        });
    }
    protected override void OnPaintBackground(PaintEventArgs e)
    {
        var bounds=ClientRectangle;
        if(bounds.Width<2 || bounds.Height<2)return;
        using(var fill=new LinearGradientBrush(bounds,Color.FromArgb(242,245,246),Color.FromArgb(226,230,232),115))
            e.Graphics.FillRectangle(fill,bounds);
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if(e.Button==MouseButtons.Left && Environment.OSVersion.Platform==PlatformID.Win32NT)
        {
            ReleaseCapture();
            SendMessage(Handle,0x00a1,new IntPtr(2),IntPtr.Zero);
        }
    }
    protected override bool ProcessCmdKey(ref Message message,Keys key)
    {
        if(key==(Keys.Control|Keys.L)){ShowOptions(screen);return true;}
        if(key==Keys.Escape){if(cityPanel.Visible)cityPanel.Hide();else Close();return true;}
        return base.ProcessCmdKey(ref message,key);
    }
    protected override void Open()
    {
        Reveal();
        if(initialized)return;
        initialized=true;
        if(!WeatherForecast.ValidCity(settings.City))return;
        populating=true;cities.Items.Add(settings.City);cities.SelectedIndex=0;populating=false;
        RefreshWeather();
    }
    void ShowOptions(Control anchor)
    {
        if(cityPanel.Visible){cityPanel.Hide();return;}
        cityPanel.Location=new Point((ClientSize.Width-cityPanel.Width)/2,42);
        cityPanel.Show();
        cityPanel.BringToFront();
        query.Focus();
    }
    protected override void StopModule()
    {
        if(ContextMenuStrip!=null)ContextMenuStrip.Dispose();
        if(tips!=null)tips.Dispose();
    }

    void Page(int index)
    {
        screen.ChangePage(index);
        for(int i=0;i<tabs.Length;i++)
        {
            tabs[i].Selected=i==index;
            tabs[i].Invalidate();
        }
        if(index==2)RefreshMonth();
    }

    async void SearchCity()
    {
        string name=query.Text.Trim();
        if(finding || name.Length<2)return;
        finding=true;
        state.Text="Поиск города…";
        try
        {
            var found=await Task.Run(()=>WeatherForecast.Search(name));
            if(IsDisposed)return;
            populating=true;
            try
            {
                cities.Items.Clear();cities.Items.AddRange(found);
                state.Text=found.Length==0?"Город не найден":"Выберите город из списка";
                if(found.Length>0){cities.SelectedIndex=0;cities.Focus();}
            }
            finally{populating=false;}
        }
        catch(Exception e){if(!IsDisposed)state.Text="Поиск города. "+e.GetBaseException().Message;}
        finally{finding=false;}
    }

    async void RefreshWeather()
    {
        var city=settings.City;
        if(!WeatherForecast.ValidCity(city))return;
        int token=++revision;
        loadingMonth=false;
        updated=DateTime.UtcNow;
        bool same=ReferenceEquals(displayedCity,city) && screen.Forecast!=null;
        if(!same){screen.Forecast=null;screen.Month=null;ReportCardReading(-1);}
        displayedCity=city;
        screen.City=city.Name;screen.Message="Загрузка прогноза…";screen.Invalidate();
        state.Text=screen.Message;
        try
        {
            var fresh=await Task.Run(()=>WeatherForecast.Current(city));
            if(IsDisposed || revision!=token)return;
            screen.Forecast=fresh;
            if(screen.Month!=null && screen.Month[0].Time.Date!=fresh.DailyReadings[0].Time.Date)screen.Month=null;
            screen.Message=screen.Month==null?null:"Дни 17–30 · сезонная оценка";
            ReportCardReading(fresh.Now.Temperature.HasValue?(int)Math.Round(fresh.Now.Temperature.Value)+100:-1);
            state.Text="Open-Meteo · обновлено "+DateTime.Now.ToString("HH:mm");
            screen.Invalidate();
            if(screen.Mode==2)RefreshMonth();
        }
        catch(Exception e)
        {
            if(IsDisposed || revision!=token)return;
            state.Text=screen.Message="Прогноз недоступен. "+e.GetBaseException().Message;
            screen.Invalidate();
        }
    }

    async void RefreshMonth()
    {
        var city=settings.City;
        if(screen.Forecast==null || !WeatherForecast.ValidCity(city) || loadingMonth || screen.Month!=null)return;
        int token=revision;
        loadingMonth=true;
        screen.Message="Загрузка сезонной оценки…";
        screen.Invalidate();
        try
        {
            var plan=await Task.Run(()=>WeatherForecast.Month(city));
            if(IsDisposed || token!=revision)return;
            if(plan.Length==0)throw new InvalidDataException("Сезонных данных для города нет.");
            screen.Month=plan;
            screen.Message="Дни 17–30 · сезонная оценка";
        }
        catch(Exception e)
        {
            if(token==revision && !IsDisposed)
            {
                screen.Message="Доступно "+screen.Forecast.DailyReadings.Length+" дней";
                state.Text=e.GetBaseException().Message;
            }
        }
        finally
        {
            if(token==revision && !IsDisposed){loadingMonth=false;screen.Invalidate();}
        }
    }

    void Save()
    {
        string temporary=file+"."+Guid.NewGuid().ToString("N")+".new";
        try
        {
            using(var output=File.Open(temporary,FileMode.CreateNew,FileAccess.Write))
            using(var writer=new StreamWriter(output))writer.Write(json.Serialize(settings));
            if(File.Exists(file))File.Replace(temporary,file,null);
            else File.Move(temporary,file);
        }
        catch(Exception e){state.Text=e.GetBaseException().Message;}
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
}
