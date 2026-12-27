using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Windows.Forms;
using System.Threading;

static class ResolutionTests
{
    static int checks;
    internal static void Test(bool ok,string name)
    {
        checks++;
        if(!ok)throw new Exception(name);
    }
    static void Kernel()
    {
        foreach(int k in new[]{2,3,4})
        using(var model=new ResolutionKernel(k==2?Effect.Detail:Effect.Upscale,k,645,399))
        using(var frame=new Bitmap(645,399))
        {
            using(var g=Graphics.FromImage(frame))
            {
                g.Clear(Color.FromArgb(97,97,97));
                g.FillRectangle(Brushes.White,8,7,5,6);
            }
            int calls=0;
            using(var result=model.Run(frame,100,input=>{
                calls++;
                Test(input.Length==332*204*4 && input[0]>-.25 && input[0]<-.23,"packed luma");
                var residual=new float[input.Length*k*k/4];
                for(int i=0;i<residual.Length;i++)residual[i]=.125f;
                return residual;
            },()=>false))
            {
                Test(calls==4,"tiling, last row and column");
                Test(result.Size==new Size((645*k+1)/2,(399*k+1)/2),"odd dimensions");
                var pixel=result.GetPixel(300*k,120*k);
                Test(pixel.R==105 && pixel.R==pixel.B && pixel.A==255,"residual scale and colour");
                Test(result.GetPixel(320*k,192*k).R==105,"seam");
            }
            try{model.Run(frame,100,input=>null,()=>true);Test(false,"cancellation");}
            catch(OperationCanceledException){Test(frame.GetPixel(7,23).R==97,"bitmap released");}
            try{model.Run(frame,100,input=>new float[4],()=>false);Test(false,"unchecked tensor");}
            catch(InvalidDataException){Test(frame.GetPixel(7,23).R==97,"bad output unlocked");}
        }
        using(var frame=new Bitmap(29,31))
        using(var model=new ResolutionKernel(Effect.Detail,2,29,31))
        {
            frame.SetPixel(4,4,Color.Fuchsia);
            using(var result=model.Run(frame,51,input=>input,()=>false))
                Test(result.GetPixel(0,0).ToArgb()==0 && result.GetPixel(4,4).A>0,"matte retained");
        }
    }
    static void Big()
    {
        using(var image=new Bitmap(123,143))
        using(var result=new Bitmap(246,286))
        {
            using(var g=Graphics.FromImage(image))g.Clear(Color.FromArgb(209,120,31));
            using(var g=Graphics.FromImage(result))g.Clear(Color.LightBlue);
            result.SetPixel(9,8,Color.Transparent);
            int steps=0;
            HighQuality.Reconstruct(image,result,96,100,input=>{
                Test(Math.Abs(input[0]-209/255f)<.001 && Math.Abs(input[96*96*2]-31/255f)<.001,"RGB order");
                var rgb=new float[input.Length*4];
                for(int i=0;i<rgb.Length;i++)rgb[i]=input[i/4];
                return rgb;
            },(n,total)=>{steps=n;Test(total==9,"tile count");},CancellationToken.None);
            Test(result.GetPixel(9,8).ToArgb()==0,"no hidden colour");
            Test(steps==9,"last patch");
            for(int y=0;y<286;y+=11)
            for(int x=0;x<246;x+=19)
                Test(result.GetPixel(x,y)==Color.FromArgb(209,120,31),"tile overlap");
            HighQuality.Restore(result,new RectangleF(.25f,.25f,.5f,.5f),100,img=>{
                Test(img.Length==3*512*512 && Math.Abs(img[256*512+256]-.639)<.01,"GFPGAN normalization");
                return new float[img.Length];
            });
            Test(result.GetPixel(123,143).R==128 && result.GetPixel(221,152).R==209,"face feathered");
            Test(result.GetPixel(9,8).A==0,"transparent outside face");
        }
        using(var test=new Bitmap(2,2))
        using(var dest=new Bitmap(4,4))
        {
            try{HighQuality.Reconstruct(test,dest,144,75,arr=>null,(x,y)=>{},new CancellationToken(true));
                Test(false,"ignored cancellation");}
            catch(OperationCanceledException){Test(dest.GetPixel(0,0).A==0,"cancel released");}
        }
    }
    static void Output()
    {
        Test(FrameOps.Fit(new Size(1280,720),1080)==new Size(1920,1080),"1.5x");
        Test(FrameOps.Fit(new Size(1280,720),1440)==new Size(2560,1440),"2K");
        Test(FrameOps.Fit(new Size(1920,1080),2160)==new Size(3840,2160),"4K");
        Test(FrameOps.Fit(new Size(480,640),1080)==new Size(1080,1440),"portrait");
        Test(HighQuality.Output(new Size(1200,680),0,Effect.Real)==new Size(2400,1360),"native 2x");
        Test(HighQuality.Output(new Size(1920,1080),0,Effect.RestoreFace)==new Size(1920,1080),"restore only");
        Test(HighQuality.Output(new Size(2880,1620),0,Effect.Real)==new Size(3840,2160),"bounded 2x");
        Test(CameraAssets.Factor(Effect.Upscale,720,1080)==3 && CameraAssets.Factor(Effect.Upscale,720,1440)==4,"factor");
        Test(CameraAssets.Factor(Effect.Upscale,1080,720)==2,"downscale");
        var options=new CameraOptions{FrameBudgetMs=16.67,QualityTier=0};
        Test(SuperResolution.Allow(options,10,5,false) && !SuperResolution.Allow(options,15,5,false),"frame budget");
        options.PrioritizeQuality=true;options.QualityTier=3;
        Test(SuperResolution.Allow(options,1100,1500,false),"priority overrides preset and budget");
        var mask=CameraAssets.Toggle(Effect.Night|Effect.Detail|Effect.Real,Effect.Swin,true);
        Test(mask==(Effect.Night|Effect.Detail|Effect.Swin) && CameraAssets.Toggle(mask,Effect.Night,false)==(Effect.Detail|Effect.Swin),"independent switches");
        Test(CameraTable.Features.Select(f=>f.Flag).Distinct().Count()==34,"34 selectable entries");
        var exclusive=CameraAssets.Toggle(Effect.Upscale|Effect.EspcnFast|Effect.Motion,Effect.NvidiaSuper,true);
        Test(exclusive==(Effect.NvidiaSuper|Effect.Motion),"only one live scaler runs");
        foreach(var f in CameraTable.Features)
        {
            Test(CameraAssets.Has(CameraAssets.Saved|CameraAssets.BuiltIn,f.Flag),"persisted");
            if(CameraAssets.Has(CameraAssets.StillOnly|CameraAssets.Compact,f.Flag))
                Test(CameraAssets.For(f.Flag).Length>=1,"model not missing");
        }
        var fmt=new Conversion.MovieSize("YUV4MPEG2 W1920 H1080 F60000:1001 Ip A1:1 C420mpeg2");
        Test(fmt.Rate=="60000/1001" && fmt.Size.Width==1920,"preserve fractional rate");
        foreach(string value in new[]{"","YUV4MPEG2 W99999 H10 F1:1","YUV4MPEG2 W40 H80 F30:0","YUV4MPEG2 W41 H30 F24:1"})
            try{new Conversion.MovieSize(value);Test(false,"invalid movie format");}
            catch(InvalidDataException){Test(true,"invalid header reported");}
        using(var live=new SuperResolution(s=>{throw new Exception(s);}))
        {
            var o=new CameraOptions{Report=new QualityReport(),Strength=74,Features=Effect.Stabilize|Effect.MultiFrame|Effect.Lens,Lens=12,PrioritizeQuality=true};
            for(int i=0;i<6;i++)
            {
                Bitmap b=new Bitmap(160,94);
                using(var g=Graphics.FromImage(b)){g.Clear(Color.DarkGray);g.FillRectangle(Brushes.Orange,20+i*3,45,17,17);}
                try
                {
                    live.Process(ref b,o);
                    Test(o.Report.Current.Paused==0 && o.Report.Current.Width==160,"combined effects");
                }
                finally{b.Dispose();}
            }
            o.PrioritizeQuality=false;o.QualityTier=3;
            Bitmap frame=new Bitmap(123,83);
            try
            {
                live.Process(ref frame,o);
                Test(o.Report.Current.Paused==o.Features,"degradation visible");
                o.Hidden=true;live.Process(ref frame,o);
                Test(o.Report.Current==null,"hidden clears buffers");
            }
            finally{frame.Dispose();}
        }
    }
    static void Files(string path)
    {
        using(var convert=new Conversion(path))
        {
            var settings=new CameraOptions{TargetHeight=1080,Strength=70};
            string src=Path.Combine(path,"source.png"),dest=Path.Combine(path,"result.png");
            using(var image=new Bitmap(160,90))
            {
                image.SetPixel(12,9,Color.Blue);
                image.Save(src,ImageFormat.Png);
            }
            var hash=File.ReadAllBytes(src);
            FileQuality.Save(src,dest,false,settings,text=>{},convert,CancellationToken.None);
            using(var img=new Bitmap(dest))Test(img.Width==1920 && img.Height==1080 && img.GetPixel(0,0).A==0,"file upscaled with alpha");
            try{FileQuality.Save(src,src,false,settings,text=>{},convert,CancellationToken.None);Test(false,"source overwrite");}
            catch(IOException){Test(hash.SequenceEqual(File.ReadAllBytes(src)),"original preserved");}
            var saved=File.ReadAllBytes(dest);
            try{FileQuality.Save(src,dest,false,settings,text=>{},convert,new CancellationToken(true));Test(false,"cancel save");}
            catch(OperationCanceledException){Test(saved.SequenceEqual(File.ReadAllBytes(dest)) && Directory.GetFiles(path,"*.part").Length==0,"cancel leaves destination");}
        }
    }
    static void Movie(string path)
    {
        using(var codecs=new Conversion(path))
        {
            if(!codecs.Installed)codecs.InstallArchive(Path.Combine(path,"ffmpeg.zip"));
            var o=new CameraOptions{Features=Effect.Lens,Strength=50,Lens=18,TargetHeight=1080};
            string src=Path.Combine(path,"shot.mp4"),dest=Path.Combine(path,"answer.mp4");
            string message=FileQuality.Save(src,dest,true,o,Console.WriteLine,codecs,CancellationToken.None);
            Console.WriteLine(message);
            Test(File.Exists(dest) && new FileInfo(dest).Length>1000,"output video");
            var stop=new CancellationTokenSource();
            var prev=File.ReadAllBytes(dest);
            try
            {
                FileQuality.Save(src,dest,true,o,s=>stop.Cancel(),codecs,stop.Token);
                Test(false,"movie cancellation");
            }
            catch(OperationCanceledException)
            {
                Test(!Directory.GetFiles(path,"*.part").Any() && prev.SequenceEqual(File.ReadAllBytes(dest)),"video preserved");
            }
        }
    }
    [STAThread] static int Main(string[] args)
    {
        try
        {
            if(args.Contains("--movie"))Movie(args[1]);
            else if(args.Contains("--models"))ModelChecks(args[1]);
            else
            {
                string path=Path.Combine(Path.GetTempPath(),"sTools-test-"+Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(path);
                try
                {
                    if(args.Contains("--show") || args.Contains("--ui"))Tool.ResolutionUI(path,args.Contains("--show"));
                    else{Output();Kernel();Big();Files(path);}
                }
                finally{Directory.Delete(path,true);}
            }
            Console.WriteLine("Camera quality checks · "+checks);
            return 0;
        }
        catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
    }
    static void ModelChecks(string path)
    {
        foreach(var entry in CameraTable.Features)
        foreach(var model in CameraAssets.For(entry.Flag))
        {
            string file=Path.Combine(path,model.FileName);
            if(!File.Exists(file))throw new FileNotFoundException(file);
            using(var stream=model.Verified(path))Test(stream.Length==model.SizeBytes,"size and SHA");
            Console.WriteLine(model.FileName);
        }
    }
}

partial class Tool
{
    internal static void ResolutionUI(string path,bool review)
    {
        Application.EnableVisualStyles();
        using(var ui=new Tool(path))
        {
            ui.Show();ui.SelectTab(5);ui.OpenTable();
            Application.DoEvents();
            ui.SetEffect(Effect.MultiFrame,true);
            ui.SetEffect(Effect.Natural,true);
            ui.SetEffect(Effect.Lens,true);
            ui.qualityMode.SelectedIndex=1;ui.targetMode.SelectedIndex=2;
            if(!review)
            {
                ui.table.Size=ui.table.MinimumSize;
                Application.DoEvents();
                var body=ui.table.Controls.OfType<MediaPage>().Single().Body;
                int last=CameraTable.Features.Length-1;
                ResolutionTests.Test(body.Controls.Count==last+1 && body.Controls[last].Bottom<=body.Height,"last effect reachable");
                ui.table.Size=new Size(880,674);
                Application.DoEvents();
                ResolutionTests.Test(body.Controls[last].Bottom<=body.Height,"restore table bounds");
            }
            if(review)
            {
                using(var timer=new System.Windows.Forms.Timer{Interval=140000})
                {
                    timer.Tick+=delegate{Application.ExitThread();};
                    timer.Start();
                    Application.Run();
                }
            }
            else
            {
                ui.Hide();
                ResolutionTests.Test(!ui.table.Visible,"table hidden with parent");
            }
        }
        if(!review)using(var ui=new Tool(path))
        {
            ResolutionTests.Test(ui.qualityMode.SelectedIndex==1 && ui.ResolutionHeight==1440,"priority persisted");
            ResolutionTests.Test(ui.Selected(Effect.Natural) && ui.Selected(Effect.MultiFrame) && ui.Selected(Effect.Lens),"saved selection");
            ui.ResetEffects();
            ResolutionTests.Test(!ui.Selected(Effect.MultiFrame) && ui.ResolutionHeight==0 && ui.qualityMode.SelectedIndex==0,"reset");
        }
    }
}
