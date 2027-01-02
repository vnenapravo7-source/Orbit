using System;
using System.Collections.Generic;
using System.Linq;
using System.Drawing;
using System.Reflection;
using System.Web.Script.Serialization;
using System.Windows.Forms;

static class WeatherTests
{
    static void Check(bool success,string name)
    {
        if(!success)throw new Exception(name);
    }

    [STAThread] static void Main(string[] args)
    {
        var json=new JavaScriptSerializer();
        var raw=json.Deserialize<Dictionary<string,object>>(
            "{\"current\":{\"time\":\"2026-03-10T07:15\",\"temperature_2m\":-2.8,\"relative_humidity_2m\":74,\"weather_code\":2,\"wind_speed_10m\":19},"+
            "\"hourly\":{\"time\":[\"2026-03-10T06:00\",\"2026-03-10T07:00\",\"2026-03-10T08:00\"],\"temperature_2m\":[-4,-3,1],\"precipitation_probability\":[1,12,null]},"+
            "\"daily\":{\"time\":[\"2026-03-10\",\"2026-03-11\",\"2026-03-12\",\"2026-03-13\",\"2026-03-14\",\"2026-03-15\",\"2026-03-16\"],"+
            "\"temperature_2m_max\":[4,8,7,5,9,10,8],\"temperature_2m_min\":[-4,-1,1,-1,2,-1,2],"+
            "\"precipitation_probability_max\":[21,4,53,24,8,6,40],\"wind_speed_10m_max\":[19,12,16,15,19,21,17],\"relative_humidity_2m_mean\":[74,71,41,92,68,76,80]}}");
        var forecast=WeatherForecast.ReadForecast(raw);
        Check(forecast.Now.Temperature==-2.8 && forecast.Now.Humidity==74 && forecast.Now.Wind==19,"current weather values");
        Check(forecast.Now.Rain==12 && forecast.Hourly[1].Rain==null && forecast.Hourly.Length==2,"local hour and missing readings");
        Check(forecast.DailyReadings.Length==7 && forecast.DailyReadings[1].High==8,"daily temperatures");
        var seasonal=json.Deserialize<Dictionary<string,object>>("{\"time\":[\"2026-03-25\",\"2026-03-26\"],"+
            "\"temperature_2m_max\":[2,1],\"precipitation_sum_member01\":[0.2,null],"+
            "\"precipitation_sum_member02\":[0,null],\"precipitation_sum_member03\":[null,null]}");
        var days=WeatherForecast.ReadDaily(seasonal,true);
        Check(days[0].Rain==50 && days[1].Rain==null,"precipitation uses available members only");
        Check(!WeatherForecast.ValidCity(new WeatherCity {Name="Invalid",Latitude=91}),"invalid coordinates");
        using(var rendered=new Bitmap(38,42))
        {
            using(var g=Graphics.FromImage(rendered))
                WeatherDisplay.Composite(g,rendered.Size,p=>{
                    p.Clear(Color.White);
                    p.FillRectangle(Brushes.Red,0,9,38,25);
                });
            Check(rendered.GetPixel(10,4).ToArgb()==Color.White.ToArgb() &&
                rendered.GetPixel(10,12).ToArgb()==Color.Red.ToArgb() &&
                rendered.GetPixel(10,39).ToArgb()==Color.White.ToArgb(),"supersampled buffer preserves rows");
        }
        var curve=WeatherDisplay.TemperatureSegment(new PointF(10,30),new PointF(70,0));
        Check(curve[0]==new PointF(10,30) && curve.Last()==new PointF(70,0),"curve passes through observed values");
        int quarter=curve.Length/4;
        float linear=30*(1-(curve[quarter].X-10)/60);
        Check(curve[quarter].Y>linear+2 && curve.Zip(curve.Skip(1),(a,b)=>a.Y>=b.Y).All(x=>x),
            "curve is visibly smoothed and does not overshoot temperatures");
        Console.WriteLine("Weather forecasts, missing values and seasonal estimates verified.");
        if(!args.Contains("--ui"))return;
        using(var form=new Tool())
        {
            form.GetType().GetMethod("StartModule",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(form,null);
            var display=form.Controls.OfType<WeatherDisplay>().Single();
            display.Forecast=forecast;
            display.City="Москва";
            if(args.Contains("--week"))
                form.GetType().GetMethod("Page",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(form,new object[]{1});
            Application.Run(form);
        }
    }
}
