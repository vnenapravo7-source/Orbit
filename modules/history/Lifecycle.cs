using System;
using System.Drawing;
using System.Globalization;

// Keep counts for the full selected period even when only the last 1500
// events can be shown. No additional references to process records are held.
sealed class RunCounts
{
    readonly int[] starts,stops;
    internal int Peak { get; private set; }
    internal RunCounts(int length) { starts=new int[length]; stops=new int[length]; }
    internal static bool IncludesHour(string hour,DateTime first,DateTime until)
    {
        DateTime time;
        if(!DateTime.TryParseExact(hour,"yyyyMMddHH",CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal,out time))return false;
        // The WMI pair may be delivered up to 30 seconds after the launch.
        // Keep the following file if the selection ends near an hour boundary.
        return time>first.AddHours(-1) && time<=until.AddMinutes(1);
    }
    internal void Add(int index,string kind)
    {
        if(index<0 || index>=starts.Length)return;
        if(kind=="Запуск")Peak=Math.Max(Peak,++starts[index]);
        if(kind=="Выход")Peak=Math.Max(Peak,++stops[index]);
    }
    internal int Total(int first,int last,bool launch)
    {
        var counts=launch?starts:stops;
        int total=0;
        for(int i=Math.Max(0,first);i<=last && i<counts.Length;++i)total+=counts[i];
        return total;
    }
    internal int Next(int current,int direction)
    {
        if(direction!=-1 && direction!=1)return -1;
        for(int i=current+direction;i>=0 && i<starts.Length;i+=direction)
            if(starts[i]!=0 || stops[i]!=0)return i;
        return -1;
    }
    internal string Summary(int first,int last)
    {
        return "↑ Запуски  "+Total(first,last,true)+"     ↓ Завершения  "+Total(first,last,false);
    }
    internal void Draw(Graphics g,int top,int width,int height,Color start,Color stop,Color axis)
    {
        if(Peak==0 || width<=0 || height<4)return;
        int middle=top+height/2;
        double scale=(height/2-1)/Math.Log(1d+Peak);
        float bar=Math.Max(1f,(float)width/starts.Length-1);
        using(var line=new Pen(axis))
        using(var up=new SolidBrush(start))
        using(var down=new SolidBrush(stop))
        {
            g.DrawLine(line,0,middle,width,middle);
            for(int i=0;i<starts.Length;i++)
            {
                float x=(float)width*i/starts.Length;
                if(starts[i]>0)
                {
                    float h=Math.Max(2,(float)(Math.Log(1d+starts[i])*scale));
                    g.FillRectangle(up,x,middle-h,bar,h);
                }
                if(stops[i]>0)
                    g.FillRectangle(down,x,middle+1,bar,Math.Max(2,(float)(Math.Log(1d+stops[i])*scale)));
            }
        }
    }
}
