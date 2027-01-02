using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Web.Script.Serialization;
using System.Windows.Forms;

static class RadialTests
{
    static void Check(bool success,string label)
    {
        if(!success)throw new Exception(label);
    }
    [STAThread]
    static void Main(string[] args)
    {
        var settings=RadialSettings.Preset(0);
        Check(RadialSettings.Valid(settings),"built-in preset");
        var json=new JavaScriptSerializer();
        var copy=json.Deserialize<RadialSettings>(json.Serialize(settings));
        Check(RadialSettings.Valid(copy),"settings round trip");
        Check(copy.Entries[0].Children.Select(x=>x.Value).SequenceEqual(
            new[]{"capture","capture-window","capture-screen"}),"subactions persisted in order");
        copy.Entries[0].Children[0].Children.Add(new RadialEntry());
        Check(!RadialSettings.Valid(copy),"third level rejected");
        copy.Entries=Enumerable.Range(0,9).Select(_=>new RadialEntry()).ToList();
        Check(!RadialSettings.Valid(copy),"too many sectors rejected");
        Check(RadialPopup.Sector(-90,-112.5,360,8)==0,"first sector centered above cursor");
        Check(RadialPopup.Sector(90,-112.5,360,8)==4,"bottom sector");
        Check(RadialPopup.Sector(-20,20,160,4)==-1,"subaction arc ignores outside");
        Check(RadialPopup.Sector(179,20,160,4)==3,"last visible subaction");
        if(args.Contains("--ui"))
        {
            using(var popup=new RadialPopup(settings.Entries,new Point(450,400),420,
                Color.White,Color.FromArgb(36,30,53),Color.MediumPurple,Color.LightGray,
                SystemFonts.MessageBoxFont,_=>{ }))
            using(var timeout=new Timer { Interval=9000 })
            {
                timeout.Tick+=(s,e)=>{timeout.Stop();popup.Close();};
                timeout.Start();
                Application.Run(popup);
            }
        }
        Console.WriteLine("Radial presets, geometry and persistence verified.");
    }
}
