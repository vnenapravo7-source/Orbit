using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Windows.Forms;
using System.Collections.Generic;

static class WorkbenchTests
{
    internal static int Checks;
    internal static void Check(bool success,string label)
    {
        if(!success)throw new Exception(label);
        Checks++;
    }
    [STAThread] static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Tool.CheckViews(root,args);
            Console.WriteLine("Camera workbench "+Checks);
            return 0;
        }
        catch(Exception e){Console.Error.WriteLine(e);return 1;}
        finally{Directory.Delete(root,true);}
    }
}

partial class Tool
{
    internal static void CheckViews(string root,string[] args)
    {
        using(var ui=new Tool(root))
        {
            Action<bool,string> check=WorkbenchTests.Check;
            ui.Show();
            Application.DoEvents();
            ui.devices.Set(new[]{"USB Camera"},0);
            ui.start.Enabled=true;
            ui.rate.SelectedIndex=1;
            ui.detail.Value=77;
            ui.qualityMode.SelectedIndex=1;
            ui.SetEffect(Effect.Lens,true);
            ui.lampX.Value=50;
            ui.lampY.Value=-63;
            ui.portraitControls[11].Value=147;
            ui.portraitControls[1].Value=36;
            ui.sigma.Value=28;
            ui.sharpRtx.Value=72;
            ui.EditView();ui.viewName.Text="Тест 1";ui.SaveView(false);
            check(ui.views.Count==1 && File.Exists(ui.ProfileFile),"save named view");
            ui.qualityMode.SelectedIndex=0;
            ui.detail.Value=8;
            ui.lampX.Value=-75;ui.lampY.Value=85;ui.sharpRtx.Value=14;
            ui.sigma.Value=8;ui.beautyProfile.SelectedIndex=0;
            ui.SetEffect(Effect.Lens,false);
            ui.profiles.SelectedIndex=0;ui.profiles.SelectedIndex=1;
            check(ui.detail.Value==77 && ui.Selected(Effect.Lens),"restore sliders and model choices");
            check(ui.lampX.Value==50 && ui.lampY.Value==-63 && ui.sharpRtx.Value==72,"restore lighting and RTX");
            check(ui.sigma.Value==28 && ui.portraitControls[11].Value==147 && ui.portraitControls[1].Value==36 &&
                  ui.beautyProfile.SelectedIndex==4,"restore temporal and manual portrait");
            check(ui.items.Count==CameraTable.Features.Length-4,"all effects and four base controls in same inspector");
            check(ui.items.Select(x=>x.Item.Flag).Distinct().Count()==ui.items.Count,"unique switches");
            check(ui.qualityMode.SelectedIndex==0,"priority independent");
            check(!ui.shareStudio.Checked && !ui.clap.Checked,"no new sharing");
            ui.EditView();ui.viewName.Text="Тест 1";ui.SaveView(false);
            check(ui.views.Count==1,"no duplicate");
            ui.viewName.Text="Естественный свет";ui.SaveView(true);
            check(ui.views.Count==1 && ui.views[0].Name=="Естественный свет","replace view");
            ui.Save();
            ui.profiles.SelectedIndex=0;
            ui.ApplyView(ui.views[0]);
            ui.Size=ui.MinimumSize;
            Application.DoEvents();
            ui.ShowTelemetry("1280 × 720 → 2560 × 1440","вход 59,8  ·  экран 59,1 к/с  ·  7,9 мс");
            Application.DoEvents();
            check(ui.stats.Width==ui.preview.Width && ui.stats.Height>=ui.stats.Font.Height*2,"two-line telemetry at minimum width");
            ui.Reflow();
            int last=0;
            foreach(int i in ui.navigation)
            {
                var page=ui.pages[i];
                check(page.Visible && page.Top>=last && page.Width<=ui.rail.Body.Width,"one visible rail at "+i);
                last=page.Bottom;
                foreach(Control item in page.Body.Controls)if(item.Visible)
                {
                    check(item.Right<=page.Body.Width && item.Bottom<=page.Body.Height,
                        "overflow "+i+" "+item.Text+" "+item.Bounds+" vs "+page.Body.Size);
                }
            }
            ui.SelectTab(3);
            Application.DoEvents();
            check(ui.pages[3].Bottom+ui.rail.Body.Top<=ui.rail.Height+ui.pages[3].Height,"jump to output");
            ui.SelectTab(0);
            check(ui.rail.Body.Top>=-6,"jump to top");
            using(var first=new Bitmap(320,180))
            using(var second=new Bitmap(320,180))
            {
                using(var g=Graphics.FromImage(first))g.Clear(Color.DarkRed);
                using(var g=Graphics.FromImage(second))g.Clear(Color.LimeGreen);
                ui.preview.Pair((Bitmap)second.Clone(),(Bitmap)first.Clone());
                ui.preview.Feedback(new GestureInfo(Pose.Wave,.65,.82,false,"Двигайте ладонью влево и вправо"));
                Application.DoEvents();
                check(ui.preview.Frame.GetPixel(10,10).G>100,"snapshot unaffected by comparison");
                ui.inspect.SelectedIndex=1;
                check(ui.preview.ZoomLevel==2,"local zoom");
                ui.preview.Black=true;
                using(var result=new Bitmap(ui.preview.Width,ui.preview.Height))
                {
                    ui.preview.DrawToBitmap(result,ui.preview.ClientRectangle);
                    check(result.GetPixel(result.Width/2,result.Height/2).ToArgb()==Color.Black.ToArgb(),"privacy covers both frames");
                }
                ui.preview.Black=false;ui.preview.Pair(null,null);
            }
            if(args.Contains("--show"))
            {
                ui.Size=new Size(1184,778);
                ui.Location=new Point(28,20);
                ui.preview.Feedback(null);ui.inspect.SelectedIndex=0;
                ui.ShowTelemetry("Тестовый кадр","Локальный предпросмотр");
                ui.State("Потяните разделитель, чтобы сравнить обработку.");
                if(args.Length>1 && File.Exists(args[1]))
                {
                    var before=new Bitmap(args[1]);
                    var after=(Bitmap)before.Clone();
                    var correction=new Adjustment{Contrast=ui.contrast.Value,Saturation=ui.saturation.Value,
                        Exposure=ui.exposure.Value,Detail=ui.detail.Value,AutoWhite=ui.balance.Checked};
                    new CpuEnhance().Apply(after,correction,0);
                    ui.devices.Set(new[]{"Тестовый кадр"},0);
                    ui.insight.Text="Коррекция меняет "+FrameProbe.Changed(FrameProbe.Read(before),FrameProbe.Read(after))+"% точек кадра";
                    ui.preview.Pair(after,before);
                    ui.splitPreview=ui.compare.Highlighted=ui.compare.Enabled=ui.privacy.Enabled=ui.shot.Enabled=true;
                    ui.start.Enabled=false;
                }
                int page;
                if(args.Length>2 && int.TryParse(args[2],out page))ui.SelectTab(page);
                Application.DoEvents();
                check(ui.stats.Width==ui.preview.Width,"restore telemetry width");
                using(var timeout=new Timer{Interval=230000})
                {
                    timeout.Tick+=delegate{Application.ExitThread();};
                    timeout.Start();Application.Run();
                }
            }
        }
        using(var restored=new Tool(root))
        {
            WorkbenchTests.Check(restored.views.Count==1 && restored.views[0].Name=="Естественный свет","persisted views");
            restored.profiles.SelectedIndex=1;
            restored.EditView();restored.RemoveView();restored.RemoveView();
            WorkbenchTests.Check(restored.views.Count==0,"delete named preset");
        }
    }
}
