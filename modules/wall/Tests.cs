#if WALL_TEST
using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Web.Script.Serialization;

partial class Tool
{
    static int checks;
    static void Check(bool value,string label)
    {
        if(!value)throw new Exception(label);
        checks++;
    }
    static void Reject(Action action)
    {
        try{action();}catch(InvalidDataException){checks++;return;}
        throw new Exception("Invalid wallpaper accepted");
    }
    static void CheckPlayback()
    {
        var scene=new Scene{Playlist=new[]{0,5,14},Interval=5,Mode=0,NightMode=17,DayNight=true};
        var day=new DateTime(2026,1,1,12,30,0);
        var night=new DateTime(2026,1,1,22,10,0);
        var player=new Playback(scene,23);
        Check(player.Tick(0,day)==0 && player.Tick(299999,day)==0,"Early advance");
        Check(player.Tick(300000,day)==5 && player.Tick(300001,day)==5,"Periodic advance");
        Check(player.Tick(345000,day)==5 && player.Tick(350000,night)==17,"Night");
        Check(player.Tick(4000000,day)==5 && player.Tick(4255000,day)==14,"Resume day");
        player.Suspend();
        Check(player.Tick(8500000,day)==14 && player.Tick(8800000,day)==0,"Resume without skipping");
        player.Move(-1);
        Check(player.DayMode==14,"Previous wraps");
        scene.Interval=0;
        var manual=new Playback(scene,50);
        Check(manual.Tick(0,day)==0 && manual.Tick(1000000000,day)==0,"Manual");
        scene.Mode=3;
        var intro=new Playback(scene,33);
        Check(intro.DayMode==3,"First selection");
        intro.Move(1);Check(intro.DayMode==0,"Playlist starts after selection");
        scene.Mode=0;scene.Interval=5;scene.Shuffle=true;
        for(int seed=0;seed<48;seed++)
        {
            var random=new Playback(scene,seed);
            int last=-1;
            for(int cycle=0;cycle<6;cycle++)
            {
                var entries=new int[scene.Playlist.Length];
                for(int i=0;i<entries.Length;i++)
                {
                    entries[i]=random.DayMode;
                    Check(entries[i]!=last,"Shuffle repeat");
                    last=entries[i];random.Move(1);
                }
                Check(entries.OrderBy(x=>x).SequenceEqual(scene.Playlist),"Shuffle missing scene");
            }
        }
        foreach(int start in new[]{0,330,420,1200,1439})
        foreach(int end in new[]{0,60,370,1040,1370})
        {
            if(start==end)continue;
            scene.DayStart=start;scene.NightStart=end;
            for(int minute=0;minute<1440;minute++)
            {
                var local=day.Date.AddMinutes(minute);
                bool dayTime=(minute+1440-start)%1440<(end+1440-start)%1440;
                Check(scene.IsNight(local)!=dayTime,"Overnight schedule");
                Check(ReadTime(TimeText(minute))==minute,"Stored local time");
            }
        }
        foreach(string value in new[]{"24:00","10:60","10:0","-1:00","12","a:b",""})Reject(()=>ReadTime(value));
        foreach(string value in new[]{"#123","-1","#FFx000","1234567","A A A A"})Reject(()=>ReadTint(value));
        Check(ReadTint(" #fA8080 ")==0xfa8080 && ReadTint("")==-1,"Tint");
        foreach(var invalid in new[]{new Scene{DayNight=true,NightStart=420},new Scene{DayStart=-1},new Scene{NightMode=30},
            new Scene{Playlist=null},new Scene{Playlist=new[]{1,1}},new Scene{Playlist=new[]{0,20}},
            new Scene{Playlist=new[]{-1}},new Scene{Interval=1},new Scene{Tint=0x1000000}})Reject(invalid.Validate);
        var data=new JavaScriptSerializer();
        var legacy=data.Deserialize<Scene>("{\"Mode\":2,\"Palette\":7}");
        legacy.Validate();
        Check(legacy.Playlist.Length==0 && !legacy.Clock && !legacy.DayNight && legacy.Tint==-1,"Legacy");
        scene.Tint=0xbffccb;scene.Clock=true;scene.Covered=true;
        var saved=data.Deserialize<Scene>(data.Serialize(scene));saved.Validate();
        Check(saved.Clock && saved.Covered && saved.Playlist.SequenceEqual(scene.Playlist) && saved.InkColor.G==252,"Storage");
        var bounds=new Rectangle(-1920,0,1920,1080);
        var work=new Rectangle(-1920,0,1920,1032);
        Check(Occluded(legacy,bounds,work,bounds) && !Occluded(legacy,bounds,work,work) &&
           Occluded(saved,bounds,work,work) && !Occluded(saved,bounds,work,new Rectangle(0,0,1920,1080)),"Screen occlusion");
        using(var file=new MemoryStream())
        {
            using(var image=Still(new Size(321,185),saved,null))image.Save(file,ImageFormat.Png);
            file.Position=0;
            using(var bitmap=new Bitmap(file))
            {
                int visible=0;
                for(int y=0;y<185;y+=2)for(int x=0;x<321;x+=2)
                {
                    var color=bitmap.GetPixel(x,y);
                    Check(color.A==255,"Unexpected alpha");
                    if(color.G>64)visible++;
                }
                Check(visible>36 && visible<14500,"No rendered glyphs or clock");
            }
        }
        Console.WriteLine("Wallpaper timeline, shuffle, mixed monitors, import and RGB tests passed · "+checks);
    }
}
#endif
