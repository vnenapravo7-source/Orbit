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
        using(var chess=new Bitmap(72,52))
        {
            for(int y=0;y<52;y++)for(int x=0;x<72;x++)
                chess.SetPixel(x,y,(x+y)%2==0?Color.Black:Color.White);
            using(var half=FrameOps.Scale(chess,new Size(36,26),true))
            {
                Test(Math.Abs(half.GetPixel(15,15).R-128)<=1,"filter all source phases instead of dropping odd pixels");
                Test(half.GetPixel(15,15).A==255,"preserve coverage");
            }
            using(var g=Graphics.FromImage(chess))g.Clear(Color.Transparent);
            chess.SetPixel(32,26,Color.FromArgb(128,255,140,75));
            using(var resized=FrameOps.Scale(chess,new Size(83,83),true))
            {
                Test(resized.GetPixel(2,2).ToArgb()==0,"no hidden RGB");
                Test(resized.GetPixel(37,42).R>=248,"do not mix with transparent black");
            }
        }
        using(var canvas=new Bitmap(69,51))
        using(var patch=new Bitmap(33,24))
        {
            using(var g=Graphics.FromImage(canvas))g.Clear(Color.FromArgb(255,17,17,17));
            using(var g=Graphics.FromImage(patch))g.Clear(Color.White);
            canvas.SetPixel(33,23,Color.Transparent);
            SuperResolution.Feather(canvas,patch,17,13);
            Test(canvas.GetPixel(18,14).G>17 && canvas.GetPixel(18,14).G<255,"no sharp seam around neural region");
            Test(canvas.GetPixel(32,24).G==255 && canvas.GetPixel(17,14).G==17,"inference in centre, original boundary");
            Test(canvas.GetPixel(33,23).ToArgb()==0,"no resurrection outside a privacy mask");
        }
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
    static void Output()
    {
        Test(FrameOps.Fit(new Size(1280,720),1080)==new Size(1920,1080),"1.5x");
        Test(FrameOps.Fit(new Size(1280,720),1440)==new Size(2560,1440),"2K");
        Test(FrameOps.Fit(new Size(1920,1080),2160)==new Size(3840,2160),"4K");
        Test(FrameOps.Fit(new Size(480,640),1080)==new Size(1080,1440),"portrait");
        Test(CameraAssets.Factor(Effect.Upscale,720,1080)==3 && CameraAssets.Factor(Effect.Upscale,720,1440)==4,"factor");
        Test(CameraAssets.Factor(Effect.Upscale,1080,720)==2,"downscale");
        var options=new CameraOptions{FrameBudgetMs=16.67,QualityTier=0};
        Test(SuperResolution.Allow(options,10,5,false) && !SuperResolution.Allow(options,15,5,false),"frame budget");
        options.PrioritizeQuality=true;options.QualityTier=3;
        Test(SuperResolution.Allow(options,1100,1500,false),"priority overrides preset and budget");
        var mask=CameraAssets.Toggle(Effect.Night|Effect.Detail,Effect.Motion,true);
        Test(mask==(Effect.Night|Effect.Detail|Effect.Motion) && CameraAssets.Toggle(mask,Effect.Night,false)==(Effect.Detail|Effect.Motion),"independent switches");
        Test(CameraTable.Features.Select(f=>f.Flag).Distinct().Count()==27,"27 live switches, no file jobs or retouch");
        foreach(int n in new[]{16,18,19,20,25,30,33})
            Test(!CameraAssets.Has(CameraAssets.Saved,(Effect)(1L<<n)),"retired bit ignored in legacy profiles");
        var exclusive=CameraAssets.Toggle(Effect.Upscale|Effect.EspcnFast|Effect.Motion,Effect.NvidiaSuper,true);
        Test(exclusive==(Effect.NvidiaSuper|Effect.Motion),"only one live scaler runs");
        foreach(var f in CameraTable.Features)
        {
            Test(CameraAssets.Has(CameraAssets.Saved|CameraAssets.BuiltIn,f.Flag),"persisted");
            if(CameraAssets.Has(CameraAssets.Compact,f.Flag))
                Test(CameraAssets.For(f.Flag).Length>=1,"model not missing");
        }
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
    [STAThread] static int Main(string[] args)
    {
        try
        {
            if(args.Contains("--models"))ModelChecks(args[1]);
            else
            {
                string path=Path.Combine(Path.GetTempPath(),"sTools-test-"+Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(path);
                try
                {
                    if(args.Contains("--show") || args.Contains("--ui"))Tool.ResolutionUI(path,args.Contains("--show"));
                    else{Output();Kernel();}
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
            ResolutionTests.Test(!ui.Selected(Effect.MultiFrame) && ui.ResolutionHeight==1440 && ui.qualityMode.SelectedIndex==1,"reset keeps output and global priority");
            ui.size.SelectedIndex=1;ui.targetMode.SelectedIndex=1;
            ui.SetEffect(Effect.MultiFrame,true);
            ResolutionTests.Test(ui.ResolutionHeight==1080 && ui.config.OutputSelected,"equal-size input and output stay put");
            ui.targetMode.SelectedIndex=0;
            ui.SetEffect(Effect.MultiFrame,false);
            ui.SetEffect(Effect.MultiFrame,true);
            ResolutionTests.Test(ui.ResolutionHeight==0,"explicit source size wins over scale suggestion");
            using(var restored=new Tool(path))
                ResolutionTests.Test(restored.ResolutionHeight==0 && restored.config.OutputSelected,"manual choice saved before debounce");
        }
    }
}
