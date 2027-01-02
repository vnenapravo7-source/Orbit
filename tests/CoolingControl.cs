using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

static class CoolingControlTests
{
    sealed class Hardware : IFanHardware
    {
        internal readonly bool[] Manual=new bool[3];
        internal readonly List<int> Restored=new List<int>();
        internal readonly List<int> Speeds=new List<int>();
        internal readonly ManualResetEventSlim Applied=new ManualResetEventSlim();
        internal int Degrees=49, SetFailure=-1, RestoreFailure=-1;
        public int Count { get { return Manual.Length; } }
        public int Minimum { get { return 25; } }
        public int Maximum { get { return 93; } }
        public int Temperature() { return Degrees; }
        public bool Automatic(int fan) { return !Manual[fan]; }
        public void Set(int fan,int value)
        {
            Manual[fan]=true;
            Speeds.Add(value);
            Applied.Set();
            if (SetFailure==fan) throw new InvalidOperationException("Set failed");
        }
        public void Restore(int fan)
        {
            Restored.Add(fan);
            if (RestoreFailure==fan) throw new InvalidOperationException("Restore failed");
            Manual[fan]=false;
        }
    }

    sealed class PipeInput : TextReader
    {
        readonly BlockingCollection<char> queue=new BlockingCollection<char>();
        internal void Send(string line)
        {
            foreach (char ch in line+"\n") queue.Add(ch);
        }
        internal void End() { queue.CompleteAdding(); }
        public override int Read()
        {
            char ch;
            try { ch=queue.Take(); }
            catch (InvalidOperationException) { return -1; }
            return ch;
        }
    }

    static void Check(bool success,string context)
    {
        if (!success) throw new Exception("CoolingControl: "+context);
    }

    static void ExpectFailure(Action operation,string context)
    {
        try { operation(); }
        catch (InvalidOperationException) { return; }
        throw new Exception("No failure: "+context);
    }

    const string Board0="board:/lpc/test/control/0", Board1="board:/lpc/test/control/1";
    const string Gpu="GPU-11111111-2222-3333-4444-555555555555";

    static FanCommand Command(string device,int slot,int duty)
    {
        return new FanCommand { Device=device,Fan=slot,Points=new[]{40,duty,65,duty,80,duty},Delay=15,Hysteresis=3 };
    }

    static void WaitFor(TextWriter output,string expected)
    {
        Check(SpinWait.SpinUntil(delegate { lock(output) return output.ToString().Contains(expected); },2000),
            "worker acknowledgement: "+expected);
    }

    static void VerifyPipeRelease(bool close)
    {
        var hardware=new Hardware();
        var input=new PipeInput();
        var output=new StringWriter();
        using (var owner=Process.GetCurrentProcess())
        {
            var task=Task.Run(()=>FanWorker.RunLeases(_=>hardware,owner,input,output));
            input.Send(FanWorker.Encode(new[]{Command(Gpu,1,55),Command(Gpu,2,70)}));
            WaitFor(output,"active "+Gpu+"|2 70");
            WaitFor(output,"active "+Gpu+"|1 55");
            if (close) input.End();
            Check(task.Wait(5000),"worker terminates after EOF or timeout");
            if (!close) input.End();
            Check(task.Result==0 && hardware.Restored.OrderBy(i=>i).SequenceEqual(new[]{1,2}) &&
                hardware.Manual.All(value=>!value),"pipe close or timeout restores only its own fans");
            string log=output.ToString();
            Check(log.Contains("automatic "), "acknowledges restored state");
            Check(close || log.Contains("warning "), "reports expired heartbeat");
        }
    }

    static void VerifyIndependentChannels()
    {
        var first=new Hardware();
        var second=new Hardware();
        var input=new PipeInput();
        var output=new StringWriter();
        using (var owner=Process.GetCurrentProcess())
        {
            var task=Task.Run(()=>FanWorker.RunLeases(id=>id==Board0?first:second,owner,input,output));
            input.Send(FanWorker.Encode(new[]{Command(Board0,0,45),Command(Board1,0,72)}));
            WaitFor(output,"active "+Board1+"|0 72");
            Check(first.Manual[0] && second.Manual[0],"both board channels running");
            input.Send(FanWorker.Encode(new[]{Command(Board1,0,72)}));
            WaitFor(output,"released "+Board0+"|0");
            Check(!first.Manual[0] && second.Manual[0],"stopping one channel preserves the other");
            input.End();
            Check(task.Wait(5000) && task.Result==0 && !second.Manual[0],"remaining board channel restored on EOF");
        }
    }

    static void VerifyBatchFailure(bool overlapping)
    {
        var hardware=new Hardware { SetFailure=1 };
        var input=new PipeInput();
        var output=new StringWriter();
        using (var owner=Process.GetCurrentProcess())
        {
            var task=Task.Run(()=>FanWorker.RunLeases(_=>hardware,owner,input,output));
            input.Send(FanWorker.Encode(new[]{Command(Gpu,0,55),Command(Gpu,overlapping?-1:1,70)}));
            Check(task.Wait(5000) && task.Result==1,"overlap or a driver failure stops the batch");
            input.End();
            Check(hardware.Manual.All(value=>!value),"no output stays in manual mode after a failure");
            Check(overlapping?hardware.Speeds.Count==0:hardware.Restored.OrderBy(i=>i).SequenceEqual(new[]{0,1}),
                "reject group overlap before writing or restore both affected outputs");
        }
    }

    static void VerifyGroupReplacement()
    {
        var hardware=new Hardware();
        var input=new PipeInput();
        var output=new StringWriter();
        using (var owner=Process.GetCurrentProcess())
        {
            var task=Task.Run(()=>FanWorker.RunLeases(_=>hardware,owner,input,output));
            input.Send(FanWorker.Encode(new[]{Command(Gpu,-1,52)}));
            WaitFor(output,"active "+Gpu+"|-1 52");
            Check(hardware.Manual.All(value=>value),"whole GPU group is active");
            input.Send(FanWorker.Encode(new[]{Command(Gpu,1,73)}));
            WaitFor(output,"active "+Gpu+"|1 73");
            Check(hardware.Manual.SequenceEqual(new[]{false,true,false}),"release the group before acquiring a member");
            input.End();
            Check(task.Wait(5000) && task.Result==0 && hardware.Manual.All(value=>!value),"restore the remaining GPU fan");
        }
    }

    static void VerifyUsbLightingReports()
    {
        var color=System.Drawing.Color.FromArgb(17,89,201);
        Check(LightingPanel.OrderChannels(color,0).SequenceEqual(new byte[]{17,89,201}),"default USB color order");
        Check(LightingPanel.OrderChannels(color,2).SequenceEqual(new byte[]{89,17,201}),"GRB USB channel mapping");
        Check(LightingPanel.OrderChannels(color,5).SequenceEqual(new byte[]{201,89,17}),"BGR USB channel mapping");
        int channels;
        Check(UsbLighting.CorsairModel(0x0c1a,out channels)=="Corsair Lighting Node Core" && channels==1 &&
            UsbLighting.CorsairModel(0x0c0b,out channels)=="Corsair Lighting Node Pro" && channels==2 &&
            UsbLighting.CorsairModel(0x0c1e,out channels)=="Corsair LS100" && channels==1 &&
            UsbLighting.CorsairModel(0x0c23,out channels)=="Corsair LT100" && channels==2 &&
            UsbLighting.CorsairModel(0x1d00,out channels)=="Corsair Obsidian 1000D" && channels==2 &&
            UsbLighting.CorsairModel(0x1d04,out channels)=="Corsair SPEC Omega RGB" && channels==2,
            "detect supported USB lighting models with their own channel counts");
        Check(UsbLighting.CorsairModel(0x0c10,out channels)==null && channels==0 &&
            UsbLighting.CorsairModel(0xffff,out channels)==null &&
            UsbLighting.SupportsReports(65,17) && !UsbLighting.SupportsReports(65,65),
            "reject combined fan controllers, unknown products and unrelated HID collections");
        Check(UsbLighting.PortId("usb-device-a",0)==UsbLighting.PortId("usb-device-a",0) &&
            UsbLighting.PortId("usb-device-a",0)!=UsbLighting.PortId("usb-device-a",1) &&
            UsbLighting.PortId("usb-device-a",0)!=UsbLighting.PortId("usb-device-b",0),
            "preserve a channel across scans without confusing ports or devices");
        var reports=UsbLighting.Reports(1,51,200,40,254,50,true);
        Check(reports.Length==8 && reports.All(r=>r.Length==65 && r[0]==0),"fixed-length Corsair USB reports");
        Check(reports[0][1]==0x38 && reports[0][2]==1 && reports[0][3]==2 &&
            reports[7][1]==0x33 && reports[7][2]==0xff,"enter software mode and commit");
        Check(reports[1][1]==0x32 && reports[1][2]==1 && reports[1][3]==0 && reports[1][4]==50 &&
            reports[1][6]==100 && reports[2][6]==20 && reports[3][6]==127 &&
            reports[4][3]==50 && reports[4][4]==1 && reports[4][6]==100 && reports[4][7]==0,
            "partition LEDs into component reports, scale brightness and zero padding");
        var off=UsbLighting.Reports(0,1,255,255,255,100,false);
        Check(off.Skip(1).Take(3).All(r=>r[6]==0),"off sends black rather than changing the firmware profile");
        var reduced=UsbLighting.Reports(0,1,255,255,255,100,true,3);
        Check(reduced[1][4]==3 && reduced[1][6]==255 && reduced[1][7]==0 && reduced[1][8]==0,
            "clear the former tail when reducing the LED count");
    }

    static void VerifyLightingPalette()
    {
        System.Drawing.Color color;
        Check(LightingPalette.TryHex("#43d2cd",out color) && color.R==0x43 && color.G==0xd2 && color.B==0xcd,
            "parse a pasted mixed-case hexadecimal color");
        Check(!LightingPalette.TryHex("#43D2",out color) && !LightingPalette.TryHex("#XYZ123",out color),
            "retain the chosen color while the field is incomplete or invalid");
        Check(LightingPalette.FromHsv(120,1,1).ToArgb()==System.Drawing.Color.Lime.ToArgb() &&
            LightingPalette.FromHsv(230,0,1).ToArgb()==System.Drawing.Color.White.ToArgb() &&
            LightingPalette.FromHsv(230,1,0).ToArgb()==System.Drawing.Color.Black.ToArgb(),"hue, saturation and value endpoints");
        using(var image=new System.Drawing.Bitmap(40,26))
        using(var target=System.Drawing.Graphics.FromImage(image))
        {
            var white=System.Drawing.Color.White;
            var black=System.Drawing.Color.Black;
            var bounds=new System.Drawing.Rectangle(1,1,37,23);
            MediaStyle.SmoothShape(target,image.Size,white,layer=>MediaStyle.Pill(layer,bounds,11,black,black));
            bool blended=false;
            for(int y=1;y<11;y++)
                for(int x=1;x<13;x++)
                {
                    int channel=image.GetPixel(x,y).R;
                    blended|=channel>0 && channel<255;
                }
            Check(blended && image.GetPixel(0,0).ToArgb()==white.ToArgb() &&
                image.GetPixel(20,13).ToArgb()==black.ToArgb(),"rounded controls blend edge coverage with the background");
        }
    }

    internal static void Run()
    {
        Check(BoardRuntime.ValidId("board:/lpc/controller/control/2") &&
            !BoardRuntime.ValidId("board:/x \"--other") && !BoardRuntime.ValidId("board:gpu"),
            "only exact board channel identifiers are accepted");
        BoardRuntime.Register();
        foreach(string assembly in new[]{"LibreHardwareMonitorLib, Version=0.9.6.0, Culture=neutral, PublicKeyToken=null",
            "HidSharp, Version=2.6.4.0, Culture=neutral, PublicKeyToken=null"})
            Check(String.IsNullOrEmpty(System.Reflection.Assembly.Load(assembly).Location),"hardware provider loads from the module");
        VerifyBoardStartup();
        VerifyUsbLightingReports();
        VerifyLightingPalette();
        var fixture=new FanConfiguration("{\"__VERSION__\":275,\"FanControl\":{\"Controls\":["+
            "{\"Identifier\":\"/lpc/controller/control/0\",\"NickName\":\"Pump\",\"PairedFanSensor\":{\"Identifier\":\"fan/0\"},"+
            "\"SelectedFanCurve\":{\"Name\":\"Flat\"},\"Enable\":true}],"+
            "\"FanCurves\":[{\"Name\":\"Flat\",\"Percent\":42},{\"Name\":\"Custom\",\"Percent\":70}]}}");
        var channel=fixture.Channels.Single();
        Check(channel.Id=="/lpc/controller/control/0" && channel.SensorId=="fan/0" && channel.Curve=="Flat","read the configured channel and its linked identifiers");
        var target=new FanTarget("board:"+channel.Id,"Detected channel",0);
        var other=new FanTarget("board:/lpc/other/control/0","Pump",0);
        Check(FanConfiguration.MatchTarget(channel.Id,new[]{other,target})==target &&
            FanConfiguration.MatchTarget(channel.Id,new[]{other})==null &&
            FanConfiguration.MatchTarget(channel.Id,new[]{target,target})==null &&
            FanConfiguration.MatchTarget("NVApiWrapper/0/card/control/0",new[]{target})==null,
            "only one exact identifier can select a board channel");
        Check(fixture.LinkedGraph(channel)==fixture.Graphs[0] &&
            fixture.LinkedGraph(new FanConfiguration.Channel{Curve="Flat",Hidden=true})==null,
            "open the selected channel's own curve only for visible channels");
        var ambiguous=new FanConfiguration("{\"__VERSION__\":275,\"FanControl\":{\"FanCurves\":["+
            "{\"Name\":\"Flat\",\"Percent\":42},{\"Name\":\"flat\",\"Unsupported\":true}]}}");
        Check(ambiguous.LinkedGraph(channel)==null,"reject a duplicate curve name even when only one curve is supported");
        var sensor=new Sensor {Id="Provider:fan/0",SourceId="fan/0",Fan=true};
        Check(FanConfiguration.MatchSensor(channel.SensorId,new[]{sensor},true)==sensor &&
            FanConfiguration.MatchSensor("fan/1",new[]{sensor},true)==null &&
            FanConfiguration.MatchSensor(channel.SensorId,new[]{sensor,sensor},true)==null,
            "map unambiguous exact sensor IDs only");
        string directory=Path.Combine(Path.GetTempPath(),"sTools-FanImport-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var bank=new CoolingProfiles(directory);
            bank.Save("Flat",Tool.Settings.From(FanCurve.Preset(0)));
            Check(bank.Import(fixture.Graphs)==2 && bank.Import(fixture.Graphs)==0,"import all supported curves without overwriting or duplicating");
            var loaded=new CoolingProfiles(directory);
            loaded.LoadCatalog();
            Check(loaded.Contains("Flat (2)") && loaded.Contains("Custom") && loaded.Contains("Flat"),"persist imported curves");
        }
        finally{Directory.Delete(directory,true);}
        var readings=new SensorSample();
        NvidiaReadings.AddFans(readings,"gpu-a","GPU A",3,i=>i==0?(uint?)800:null,
            i=>i==1?(uint?)36:null,()=>45);
        NvidiaReadings.AddFans(readings,"gpu-b","GPU B",null,i=>null,i=>null,()=>52);
        NvidiaReadings.AddFans(readings,"gpu-c","GPU C",0,i=>null,i=>null,()=>0);
        Check(readings.Data.Select(s=>s.Id).SequenceEqual(new[]{"gpu-a/fan0","gpu-a/fan1","gpu-b/fan-target"}) &&
            readings.Data.Select(s=>s.Reading).SequenceEqual(new[]{"800 об/мин","36 %","52 %"}),
            "use per-fan percentages when RPM is unavailable, with one target for legacy drivers");
        var curve=FanCurve.Preset(0);
        var hardware=new Hardware();
        using (var lease=new FanLease(hardware,1))
        {
            Check(hardware.Speeds.Count==0,"opening is read-only");
            Check(lease.Apply(curve,null,15,3,0)>=35,"safe minimum");
            Check(hardware.Manual.SequenceEqual(new[]{false,true,false}),"single output selected");
            hardware.Degrees=86;
            int hot=lease.Apply(curve,19,15,3,500);
            Check(hot==hardware.Maximum,"GPU safety overrides unrelated low reading and respects driver limit");
            Check(lease.Apply(curve,19,15,3,1000)==hot && hardware.Speeds.Count==2,"no redundant writes");
        }
        Check(hardware.Restored.SequenceEqual(new[]{1}),"normal release restores its fan");

        var existing=new Hardware();
        existing.Manual[2]=true;
        ExpectFailure(()=>new FanLease(existing,-1),"do not steal existing manual registration");
        Check(existing.Speeds.Count==0 && existing.Manual[2],"existing manual owner untouched");

        var partial=new Hardware { SetFailure=1 };
        using (var lease=new FanLease(partial,-1))
            ExpectFailure(()=>lease.Apply(curve,50,0,0,0),"mid-group write fails");
        Check(partial.Restored.SequenceEqual(new[]{0,1}) && partial.Manual.All(value=>!value),
            "restores written fans and the fan with incomplete acknowledgement");

        var bad=new Hardware { RestoreFailure=0 };
        var attempt=new FanLease(bad,-1);
        attempt.Apply(curve,null,0,0,0);
        ExpectFailure(attempt.Dispose,"failed restoration reported");
        Check(bad.Restored.SequenceEqual(new[]{0,0,0,1,2}) && !bad.Manual[1] && !bad.Manual[2],
            "does not skip remaining fans when one fails");

        VerifyPipeRelease(true);
        VerifyPipeRelease(false);
        VerifyIndependentChannels();
        VerifyBatchFailure(true);
        VerifyBatchFailure(false);
        VerifyGroupReplacement();
        Console.WriteLine("CoolingControl tests passed");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void VerifyBoardStartup()
    {
        var settings=new BoardFans.Settings();
        Check(settings.GetValue("/controller/control/3/control/mode","0")=="0" &&
            settings.GetValue("/controller/control/3/control/value","0")=="100",
            "leave hardware mode untouched on discovery and seed the software transition at full duty");
        settings.SetValue("/controller/control/3/control/mode","2");
        Check(settings.GetValue("/controller/control/3/control/mode","0")=="0",
            "do not persist manual mode across runs");
    }
}
