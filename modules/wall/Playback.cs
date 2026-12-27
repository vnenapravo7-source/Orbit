using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Globalization;

partial class Tool
{
    static readonly int[] Intervals={0,5,15,30,60,180,720,1440};
    public sealed partial class Scene
    {
        public int[] Playlist=new int[0];
        public int Interval=15, NightMode=11, DayStart=420, NightStart=1260, Tint=-1;
        public bool Shuffle,DayNight,Clock,Covered;

        internal void CheckPlayback()
        {
            if(Playlist==null || Playlist.Length>Modes.Length || Playlist.Any(i=>i<0 || i>=Modes.Length) ||
                Playlist.Distinct().Count()!=Playlist.Length || !Intervals.Contains(Interval))
                throw new InvalidDataException("Проверьте список сцен и интервал.");
            if(NightMode<0 || NightMode>=Modes.Length || DayStart<0 || DayStart>=1440 ||
               NightStart<0 || NightStart>=1440 || DayNight && NightStart==DayStart)
                throw new InvalidDataException("Укажите разное время начала дня и ночи.");
            if(Tint<-1 || Tint>0xffffff)throw new InvalidDataException("Цвет должен иметь формат #RRGGBB.");
        }
        internal Color InkColor {get{return Tint<0?Colors[Palette]:Color.FromArgb(unchecked((int)0xff000000)|Tint);}}
        internal bool IsNight(DateTime local)
        {
            int m=local.Hour*60+local.Minute;
            return DayNight && (NightStart>DayStart?m>=NightStart || m<DayStart:m>=NightStart && m<DayStart);
        }
    }

    static int ReadTime(string text)
    {
        TimeSpan time;
        if(!TimeSpan.TryParseExact(text.Trim(),new[]{@"hh\:mm",@"h\:mm"},CultureInfo.InvariantCulture,out time) ||
            time.TotalMinutes<0 || time.TotalMinutes>=1440)
            throw new InvalidDataException("Укажите время в формате ЧЧ:ММ.");
        return (int)time.TotalMinutes;
    }
    static string TimeText(int minutes)
    {
        return TimeSpan.FromMinutes(minutes).ToString(@"hh\:mm",CultureInfo.InvariantCulture);
    }
    static int ReadTint(string text)
    {
        string value=text.Trim();
        if(value.Length==0)return -1;
        if(value.StartsWith("#",StringComparison.Ordinal))value=value.Substring(1);
        int color;
        if(value.Length!=6 || !value.All(Uri.IsHexDigit) ||
            !Int32.TryParse(value,NumberStyles.HexNumber,CultureInfo.InvariantCulture,out color))
            throw new InvalidDataException("Введите цвет #RRGGBB или очистите поле для выбора из палитры.");
        return color;
    }
    static bool Occluded(Scene scene,Rectangle bounds,Rectangle workArea,Rectangle foreground)
    {
        return foreground.Width>0 && foreground.Height>0 && (foreground.Contains(bounds) ||
           scene.Covered && workArea.Width>0 && workArea.Height>0 && foreground.Contains(workArea));
    }

    // Only advance after elapsed *playing* time. No periodic disk writes,
    // missed-tick loops, or jumps caused by a clock or time-zone change.
    sealed class Playback
    {
        readonly Scene scene;
        readonly int[] deck;
        readonly Random random;
        int index;
        bool intro;
        long remaining;
        long last=-1;
        internal int DayMode { get {return intro?scene.Mode:deck[index];} }
        internal int Current(DateTime local){ return scene.IsNight(local)?scene.NightMode:DayMode; }
        internal Playback(Scene settings,int seed)
        {
            scene=settings;
            deck=settings.Playlist.Length>0?(int[])settings.Playlist.Clone():new[]{scene.Mode};
            index=Array.IndexOf(deck,scene.Mode);
            intro=index<0;
            if(intro)index=0;
            random=new Random(seed);
            if(scene.Shuffle && deck.Length>1)
            {
                Exchange(index,0);index=0;
                Shuffle(intro?0:1);
            }
            remaining=scene.Interval*60000L;
        }
        void Exchange(int i,int j)
        {
            int a=deck[i];deck[i]=deck[j];deck[j]=a;
        }
        void Shuffle(int start)
        {
            for(int i=deck.Length-1;i>start;i--)Exchange(i,random.Next(start,i+1));
        }
        internal void Move(int delta)
        {
            if(delta==0)return;
            int previous=DayMode;
            bool starting=intro;
            intro=false;
            index=starting?(delta>0?0:deck.Length-1):(index+(delta>0?1:deck.Length-1))%deck.Length;
            if(!starting && delta>0 && index==0 && scene.Shuffle && deck.Length>1)
            {
                Shuffle(0);
                if(DayMode==previous)Exchange(0,random.Next(1,deck.Length));
            }
            remaining=scene.Interval*60000L;
            last=-1;
        }
        internal void Suspend(){last=-1;}
        internal int Tick(long monotonicMs,DateTime local)
        {
            if(scene.IsNight(local)){Suspend();return scene.NightMode;}
            if(scene.Interval>0 && deck.Length>1)
            {
                if(last>=0 && monotonicMs>=last)
                {
                    remaining-=monotonicMs-last;
                    if(remaining<=0)Move(1);
                }
                last=monotonicMs;
            }
            return DayMode;
        }
    }
}
