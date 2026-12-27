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
        if(args.SequenceEqual(new[]{"--check-rtx"}))return NvidiaProbe.Worker();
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
            if(ui.vfx.Ready==Effect.None)
            {
                ui.SetBoards(new[]{"NVIDIA GeForce RTX 5080"});
                var super=ui.items.Single(x=>x.Item.Flag==Effect.NvidiaSuper);
                check(ui.rtxInfo.Text.Contains("5080") && ui.rtxInfo.Text.Contains("747") &&
                    ui.installRuntime.Visible && !ui.probeRuntime.Visible,"select the Blackwell package");
                check(super.Switch.Enabled && super.Install.Visible && super.Install.Text=="Настроить",
                    "RTX setup must remain accessible without the SDK");
                super.Switch.Checked=true;
                Application.DoEvents();
                check(!ui.Selected(Effect.NvidiaSuper) && !super.Switch.Checked &&
                    (ui.AvailableEffects()&CameraAssets.Maxine)==0,"missing SDK never claims an enabled effect");
                ui.OpenTable();
                Application.DoEvents();
                ui.SetEffect(Effect.NvidiaClean,true);
                check(!ui.table.Visible && !ui.Selected(Effect.NvidiaClean),"effect table opens setup in the inspector");
                ui.SetBoards(new[]{"NVIDIA GeForce RTX 5070","NVIDIA GeForce RTX 3090"});
                check(ui.package==null,"explicit generation on multi-GPU systems");
                ui.SetBoards(new string[0]);
                check(ui.package==null && ui.installRuntime.Visible,"no guess when adapter detection is unavailable");
                ui.SelectTab(0);
            }
            if(ui.vfx.Supports(CameraAssets.Maxine))
            {
                int engine=ui.engine.SelectedIndex;
                ui.engine.SelectedIndex=1;
                ui.SetEffect(Effect.NvidiaSuper,true);
                check(!ui.Selected(Effect.NvidiaSuper) && ui.gpuRuntime.Visible && ui.probeRuntime.Enabled,
                    "CPU mode offers an explicit GPU switch");
                ui.gpuRuntime.PerformClick();
                ui.SetEffect(Effect.NvidiaSuper,true);
                check(ui.engine.SelectedIndex==0 && ui.sharpRtx.Visible && !ui.gpuRuntime.Visible &&
                    (ui.AvailableEffects()&CameraAssets.Maxine)==Effect.NvidiaSuper,"manual GPU activation");
                var controls=ui.pages[8].Body.Controls;
                check(controls.GetChildIndex(ui.sharpRtx)==controls.GetChildIndex(ui.superMode)+1,
                    "strength follows the super resolution mode");
                ui.SetEffect(Effect.NvidiaScale,true);
                var description=ui.items.Single(x=>x.Item.Flag==Effect.NvidiaScale).Description;
                check(controls.GetChildIndex(ui.sharpRtx)==controls.GetChildIndex(description)+1 &&
                    !ui.Selected(Effect.NvidiaSuper),"strength follows Upscale after replacing SuperRes");
                ui.SetEffect(Effect.NvidiaSuper,true);
                ui.engine.SelectedIndex=1;
                check(ui.Selected(Effect.NvidiaSuper) && (ui.AvailableEffects()&CameraAssets.Maxine)==0,
                    "CPU blocks execution, remembers choice");
                ui.SetEffect(Effect.NvidiaSuper,false);
                ui.engine.SelectedIndex=engine;
                ui.SelectTab(0);
            }
            ui.devices.Set(new[]{"USB Camera"},0);
            ui.start.Enabled=true;
            ui.rate.SelectedIndex=1;
            ui.detail.Value=77;
            ui.qualityMode.SelectedIndex=1;
            ui.SetEffect(Effect.Lens,true);
            ui.lampX.Value=50;
            ui.lampY.Value=-63;
            ui.sigma.Value=28;
            ui.sharpRtx.Value=72;
            ui.EditView();ui.viewName.Text="Тест 1";ui.SaveView(false);
            check(ui.views.Count==1 && File.Exists(ui.ProfileFile),"save named view");
            ui.qualityMode.SelectedIndex=0;
            ui.targetMode.SelectedIndex=3;
            ui.detail.Value=8;
            ui.lampX.Value=-75;ui.lampY.Value=85;ui.sharpRtx.Value=14;
            ui.sigma.Value=8;
            ui.SetEffect(Effect.Lens,false);
            // Click the very same menu item that was just saved. Switching
            // through the placeholder first would mask a failed reapply.
            check(ui.profiles.SelectedIndex==1,"view stays selected while experimenting");
            ui.profiles.SelectedIndex=1;
            check(ui.detail.Value==8 && !ui.Selected(Effect.Lens),"programmatic sync preserves edits");
            ui.profiles.PerformClick();
            Application.DoEvents();
            var menu=(ContextMenuStrip)typeof(MediaChoice).GetField("menu",
                System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).GetValue(ui.profiles);
            check(menu.Visible && menu.Items.Count==2,"open saved view menu");
            menu.Items[1].PerformClick();
            menu.Close();
            Application.DoEvents();
            check(ui.ResolutionHeight==2160,"preset must keep the manually selected output");
            check(ui.detail.Value==77 && ui.Selected(Effect.Lens),"restore sliders and model choices");
            check(ui.lampX.Value==50 && ui.lampY.Value==-63 && ui.sharpRtx.Value==72,"restore lighting and RTX");
            check(ui.sigma.Value==28,"restore temporal strength");
            check(ui.items.Count==CameraTable.Features.Length-4,"all effects and four base controls in same inspector");
            check(ui.items.Select(x=>x.Item.Flag).Distinct().Count()==ui.items.Count,"unique switches");
            check(ui.qualityMode.SelectedIndex==0,"priority independent");
            check(!ui.shareStudio.Checked && !ui.shush.Checked && !ui.horns.Checked,"no new sharing");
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
                if(i==4){check(!page.Visible,"sensor controls are hidden while editing software corrections");continue;}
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
            string defaultTransmission=ui.transmission.Text;
            ui.transmission.Text=OutputDescription(2160,30,1440,false,"Новые 20,5 к/с · Повторы 8,5 · Чёрные 1");
            Application.DoEvents();
            check(ui.transmission.Bottom<=ui.keepTray.Top && ui.keepTray.Bottom<ui.pages[3].Body.Height,
                "virtual camera delivery counters do not cover the tray switch");
            ui.transmission.Text=defaultTransmission;
            ui.SelectTab(0);
            check(ui.rail.Body.Top>=-6,"jump to top");
            ui.InputFailure("Test device busy");
            Application.DoEvents();
            check(ui.recovery.Visible && ui.recovery.Controls.Count==2 && ui.session==null,"driver failure offers release and Windows access");
            check(ui.recovery.Controls.Cast<Control>().All(button=>button.Visible && button.Right<=ui.recovery.Width),"recovery actions fit");
            ui.recovery.Visible=false;
            using(var first=new Bitmap(320,180))
            using(var second=new Bitmap(320,180))
            {
                using(var g=Graphics.FromImage(first))g.Clear(Color.DarkRed);
                using(var g=Graphics.FromImage(second))g.Clear(Color.LimeGreen);
                ui.preview.Pair((Bitmap)second.Clone(),(Bitmap)first.Clone());
                ui.preview.Feedback(new GestureInfo(Pose.Wave,.65,.82,false,"Двигайте ладонью влево и вправо"));
                Application.DoEvents();
                check(ui.preview.Frame.GetPixel(10,10).G>100,"snapshot unaffected by comparison");
                bool editorOpened=false;
                using(var watchdog=new Timer{Interval=120})
                {
                    watchdog.Tick+=delegate{
                        var editor=Application.OpenForms.OfType<ShotEditor>().FirstOrDefault();
                        if(editor==null)return;
                        watchdog.Stop();
                        try
                        {
                            var doc=(ShotDocument)typeof(ShotEditor).GetField("doc",System.Reflection.BindingFlags.Instance|
                                System.Reflection.BindingFlags.NonPublic).GetValue(editor);
                            editorOpened=editor.Visible && editor.Width<Screen.FromControl(editor).WorkingArea.Width &&
                                doc.Canvas.Size==second.Size && doc.Canvas.GetPixel(10,10).G>100;
                        }
                        finally{editor.Close();}
                    };
                    watchdog.Start();
                    ui.ShowShot(ui.preview.Frame);
                }
                check(editorOpened && ui.preview.Frame.GetPixel(10,10).G>100,"camera opens a windowed editor with the processed frame and keeps the preview alive");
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
                ui.targetMode.SelectedIndex=2;
                ui.qualityMode.SelectedIndex=1;
                ui.Size=new Size(1184,778);
                ui.Location=new Point(28,20);
                ui.preview.Feedback(null);ui.inspect.SelectedIndex=0;
                ui.ShowTelemetry("Тестовый кадр","Локальный предпросмотр");
                ui.State("Потяните разделитель, чтобы сравнить обработку.");
                if(args.Length>1 && File.Exists(args[1]))
                {
                    Bitmap before;
                    using(var sample=new Bitmap(args[1]))
                        before=FrameOps.Scale(sample,new Size(720,720),true);
                    var after=(Bitmap)before.Clone();
                    var correction=new Adjustment{Contrast=ui.contrast.Value,Saturation=ui.saturation.Value,
                        Exposure=ui.exposure.Value,Detail=ui.detail.Value,AutoWhite=ui.balance.Checked};
                    new CpuEnhance().Apply(after,correction,0);
                    var folder=Path.GetDirectoryName(args[1]);
                    if(CameraAssets.X2.Installed(folder))
                    {
                        using(var model=new ResolutionKernel(Effect.Upscale,4,after.Width,after.Height,folder,false))
                            FrameOps.Replace(ref after,model.Apply(after,ui.strength.Value,()=>false));
                        ui.requested=CameraAssets.Toggle(ui.requested,Effect.Upscale,true);
                        ui.readyModels.Add(CameraAssets.X15.FileName);ui.readyModels.Add(CameraAssets.X2.FileName);
                        ui.RefreshResolutionPanel();
                    }
                    ui.devices.Set(new[]{"Тестовый кадр"},0);
                    ui.insight.Text="Тестовый кадр · "+before.Width+" × "+before.Height+" → "+after.Width+" × "+after.Height;
                    ui.preview.Pair(after,before);
                    ui.splitPreview=ui.compare.Highlighted=ui.compare.Enabled=ui.privacy.Enabled=ui.shot.Enabled=true;
                    ui.start.Enabled=false;
                }
                int page;
                if(args.Length>2 && int.TryParse(args[2],out page))ui.SelectTab(page);
                if(args.Contains("--delivery"))
                {
                    ui.componentState.Text="sTools Camera · в эфире";
                    ui.transmission.Text=OutputDescription(1440,60,1080,false,"Новые 45,5 к/с · Повторы 13,5 · Чёрные 1");
                    ui.publish.Text="Остановить передачу";
                    ui.keepTray.Enabled=ui.publish.Enabled=true;
                    ui.install.Visible=false;
                    ui.componentInfo.Text="Тестовый пример · передача видео не запущена.";
                }
                if(args.Contains("--table"))ui.OpenTable();
                if(args.Contains("--error"))ui.InputFailure("Камера недоступна · 0x80070020. Устройство занято.");
                if(args.Contains("--rtx"))
                {
                    ui.SetBoards(new[]{"NVIDIA GeForce RTX 5080"});
                    if(args.Contains("--cpu"))ui.engine.SelectedIndex=1;
                    ui.GoNvidia(Effect.NvidiaSuper);
                }
                Application.DoEvents();
                check(ui.stats.Width==ui.preview.Width,"restore telemetry width");
                using(var timeout=new Timer{Interval=230000})
                {
                    timeout.Tick+=delegate{Application.ExitThread();};
                    ui.FormClosed+=delegate{Application.ExitThread();};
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
