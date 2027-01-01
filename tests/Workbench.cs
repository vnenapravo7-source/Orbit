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
    static void CheckLiveBackground()
    {
        Action<bool,string> check=WorkbenchTests.Check;
        var blur=new CameraOptions{Background=Backdrop.Blur,Blur=48,Diffusion=75};
        var raw=new CameraOptions();
        var zero=new CameraOptions{Background=Backdrop.Blur,Diffusion=0};
        var picture=new CameraOptions{Background=Backdrop.Picture,Image="local.png"};
        var remove=new CameraOptions{Background=Backdrop.Remove};
        var hidden=new CameraOptions{Background=Backdrop.Blur,Hidden=true};
        check(blur.RequiresCut(null) && blur.RequiresCut(raw) && hidden.RequiresCut(blur) &&
            blur.RequiresCut(hidden),"flush on first frame, privacy or missing file");
        check(!blur.RequiresCut(picture) && !picture.RequiresCut(remove) &&
            !remove.RequiresCut(blur),"retain filtered video on backdrop changes");
        check(!remove.RequiresCut(zero) && !picture.RequiresCut(zero),"zero diffusion still uses the masked blur");
        foreach(var feature in new[]{Effect.Hair,Effect.VideoMatte,Effect.Depth,Effect.Framing})
        {
            var next=new CameraOptions{Background=Backdrop.Blur,Features=feature,Blur=50,Diffusion=30};
            check(!next.RequiresCut(blur) && !blur.RequiresCut(next),"hot switch "+feature);
            check(blur.CanFinish(next),"slider input does not starve the pipeline");
            next.Revision++;
            check(!blur.CanFinish(next),"reject stale version");
        }
        check(!raw.CanFinish(blur) && !blur.CanFinish(picture) && zero.CanFinish(blur) &&
            !blur.CanFinish(hidden),"discard outdated unfiltered or wrong backdrop");
        check(!blur.CanFinish(new CameraOptions{Background=Backdrop.Blur,Zoom=125}) &&
            !blur.CanFinish(new CameraOptions{Background=Backdrop.Blur,CompareSplit=true}) &&
            !blur.CanFinish(new CameraOptions{Background=Backdrop.Blur,Preview=true}),
            "never deliver an earlier geometry, comparison or preview request");
    }
    static void CheckQuick(string root)
    {
        CheckLiveBackground();
        Action<bool,string> check=WorkbenchTests.Check;
        using(var ui=new Tool(root))
        {
            check(ui.QuickAction("info")==0 && !ui.Visible && ui.session==null,"info is passive");
            foreach(string command in new[]{"","frame=2","blur=4","blur=-1","blur=101","preview=yes","blur=5x",
                "power=ON","blur=off","blur=ON","power=","power=+1","power=01","power=-1","power=101","power=Off","power=4\0","power=off\npreview=1"})
                check(ui.QuickAction(command)==5,"reject command "+command);
            check(ui.QuickAction("frame=1")==3 && ui.QuickAction("blur=48")==2 && ui.QuickAction("blur=on")==2 &&
                !ui.Selected(Effect.Framing) && ui.mode.SelectedIndex==0 &&
                ui.fetching.Count==0 && ui.download==null,"missing models never trigger downloads");
            check(ui.QuickAction("power=3")==0 && ui.boostBlur.Checked && ui.BlurPower==3 &&
                ui.mode.SelectedIndex==0 && ui.session==null && !ui.Visible && ui.fetching.Count==0,
                "passive diffusion does not start camera or change backdrop");
            check(ui.QuickAction("power=off")==0 && !ui.boostBlur.Checked && ui.diffusion.Value==3 &&
                ui.BlurPower==0,"disable preserves previous slider value");
            check(ui.QuickAction("power=on")==0 && ui.BlurPower==3 && ui.mode.SelectedIndex==0 &&
                ui.session==null && ui.QuickAction("power=off")==0,"restore diffusion without startup");
            ui.readyModels.Add(PortraitEngine.FaceModel.FileName);
            ui.personInstalled=true;
            check(ui.QuickAction("frame=1")==0 && ui.QuickAction("blur=5")==0 &&
                ui.QuickAction("blur=100")==0,"available quick controls");
            check(System.Text.Encoding.ASCII.GetString(ui.QuickPacket(0))=="Q 0 0 0 1 100 -1 0 0\n","state header");
            for(int i=0;i<=100;i++)
            {
                check(ui.QuickAction("power="+i)==0 && ui.BlurPower==i && ui.boostBlur.Checked,
                    "diffusion "+i);
                check(ui.QuickAction("blur="+Math.Max(5,100-i))==0 && ui.BlurPower==i &&
                    ui.mode.SelectedIndex==(int)Backdrop.Blur && ui.session==null,"independent radius");
            }
            check(System.Text.Encoding.ASCII.GetString(ui.QuickPacket(0))=="Q 0 0 0 1 5 100 0 0\n",
                "explicit 100 differs from off");
            check(ui.QuickAction("frame=0")==0 && ui.QuickAction("blur=0")==0 &&
                !ui.Selected(Effect.Framing) && ui.mode.SelectedIndex==0,"disable quick controls");
            check(ui.QuickAction("blur=on")==0 && ui.mode.SelectedIndex==(int)Backdrop.Blur &&
                ui.blur.Value==5 && ui.session==null,"restore radius without startup");
            check(ui.QuickAction("power=0")==0 && ui.BlurPower==0,"explicit zero");
            ui.quickReady=true;
            check(ui.QuickAction("power=off")==0 && ui.quickReady && ui.BlurPower==0 &&
                ui.QuickAction("power=on")==0 && ui.BlurPower==0,"preserve filtered preview on disable, restore zero");
            ui.mode.SelectedIndex=(int)Backdrop.Remove;
            check(ui.QuickAction("blur=0")==0 && ui.mode.SelectedIndex==(int)Backdrop.Remove,
                "disabling blur preserves background removal");
            check(ui.QuickAction("power=0")==0 && ui.mode.SelectedIndex==(int)Backdrop.Remove &&
                ui.BlurPower==0,"zero diffusion keeps removal");
            ui.hidden=true;
            check(ui.QuickAction("power=off")==4 && ui.hidden && ui.diffusion.Value==0 &&
                ui.BlurPower==0 && !ui.quickPreview,"diffusion never lifts privacy");
            check(ui.QuickAction("preview=1")==4 && !ui.quickPreview && !ui.Visible,"privacy blocks preview");
            ui.hidden=false;
            ui.quickOwner=ui.quickPreview=true;
            check(ui.QuickOnly && ui.QuickAction("preview=0")==0 && !ui.quickOwner && !ui.quickPreview,
                "release background ownership");
            using(var image=new Bitmap(180,180))
            {
                using(var g=Graphics.FromImage(image))
                {
                    g.Clear(Color.FromArgb(0,255,255,255));
                    g.FillRectangle(Brushes.Red,0,45,180,45);
                    g.FillRectangle(Brushes.Blue,0,90,180,45);
                }
                var packet=ui.QuickPacket(0,image);
                int start=Array.IndexOf(packet,(byte)10)+1;
                check(packet.Length-start==QuickCamera.Bytes,"RGB frame size");
                int top=start+3*((QuickCamera.Height/3)*QuickCamera.Width+QuickCamera.Width/2),bottom=start+3*((QuickCamera.Height*2/3)*QuickCamera.Width+QuickCamera.Width/2);
                check(packet[top]==255 && packet[top+2]==0 && packet[bottom]==0 && packet[bottom+2]==255,
                    "top down RGB order");
                check(packet[top-QuickCamera.Width*3/2]==0 && packet[start+3*(10*QuickCamera.Width+QuickCamera.Width/2)]==0,"black bars and transparent cutout");
            }
        }

    }

    internal static void CheckViews(string root,string[] args)
    {
        CheckQuick(Directory.CreateDirectory(Path.Combine(root,"quick")).FullName);
        using(var ui=new Tool(root))
        {
            Action<bool,string> check=WorkbenchTests.Check;
            ui.Show();
            Application.DoEvents();
            byte originalTheme=MintTheme.Value;
            var previewHandle=ui.preview.Handle;
            var cameraBounds=ui.Bounds;
            var selected=ui.profiles.SelectedIndex;
            var workbench=ui.rail.Parent;
            check(workbench.Visible && ui.pages.All(group=>group.Visible && !group.Expanded),
                "camera opens with the settings sections visible");
            ui.SelectTab(FrameSection);
            Application.DoEvents();
            check(workbench.Visible && workbench.Left>=ui.preview.Parent.Right &&
                ui.pages[FrameSection].Body.Visible,"frame settings open beside the preview");
            foreach(byte value in new byte[]{0xa3,0xa2,0xa0,0xa1,originalTheme})
            {
                ui.ApplyTheme(value);
                Application.DoEvents();
                check(ui.preview.Handle==previewHandle && ui.Bounds==cameraBounds &&
                    ui.profiles.SelectedIndex==selected && ui.pages[FrameSection].Expanded,
                    "live theme preserves preview, geometry, preset and inspector");
                check(ui.start.Parent!=ui.refresh.Parent && ui.refresh.Parent==ui.devices.Parent &&
                    ui.saveView.Parent==ui.profiles.Parent && ui.targetMode.Parent.Parent==workbench &&
                    ui.qualityMode.Parent.Parent==workbench && workbench.Visible,
                    "theme changes preserve the settings column and actions");
            }
            var key=new Message();
            ui.ProcessCmdKey(ref key,Keys.Escape);
            check(workbench.Visible,"Escape keeps the settings column visible");
            ui.pages[FrameSection].SetExpanded(false);
            ui.SelectTab(OutputSection);
            check(workbench.Visible && ui.pages[OutputSection].Body.Visible,
                "a direct link opens its section in the settings column");
            ui.pages[OutputSection].SetExpanded(false);
            Application.DoEvents();
            check(ui.pages.All(group=>group.Visible && !group.Expanded && !group.Body.Visible),
                "all settings stay reachable once the panel opens");
            foreach(int index in ui.navigation)
            {
                ui.SelectTab(index);Application.DoEvents();
                var group=ui.pages[index];
                check(group.Expanded && group.Body.Visible,"unfold "+index);
                group.SetExpanded(false);Application.DoEvents();
                check(!group.Body.Visible && group.Height<group.Font.Height*5,"fold "+index);
            }
            check(ui.navigation.Distinct().Count()==ui.pages.Length &&
                ui.headings.Length==ui.pages.Length && ui.summaries.Length==ui.pages.Length &&
                !ui.headings.Contains("Автокадрирование"),"every group has one landmark and a hint");
            ui.SelectTab(FrameSection);
            var framing=ui.pages[FrameSection].Body;
            check(new Control[]{ui.mirror,ui.zoom,ui.orientation,ui.frameSpeed,ui.frameFace,ui.frameZone,ui.barrel}.All(c=>c.Parent==framing) &&
                ui.items.Count(e=>e.Switch.Parent==framing && (e.Item.Flag==Effect.Framing ||
                e.Item.Flag==Effect.Lens || e.Item.Flag==Effect.Stabilize))==3,"all framing controls grouped together");
            check(ui.items.All(x=>ui.items.Count(y=>y.Item.Flag==x.Item.Flag)==1) &&
                ui.temporal.Parent==ui.pages[ColorSection].Body &&
                ui.saturation.Parent==ui.temporal.Parent,"light, colour and detail share one settings group");
            var depth=ui.items.Single(x=>x.Item.Flag==Effect.Depth);
            var background=ui.pages[BackgroundSection].Body;
            check(background.Controls.OfType<MediaCheck>().Count(c=>c.Text.Contains("расстояни") ||
                  c.Text.Contains("Глубина"))==1 && depth.Switch.Parent==background &&
                  depth.Switch.TabIndex<ui.depthAmount.TabIndex &&
                  !String.IsNullOrEmpty(depth.Switch.AccessibleDescription),"one MiDaS row before its slider with accessible help");
            check(new[]{Effect.VideoMatte,Effect.Hair}.All(effect=>{
                var row=ui.items.Single(x=>x.Item.Flag==effect);
                return row.Switch.Parent==background && !String.IsNullOrEmpty(row.Switch.AccessibleDescription);
            }),"background masks share the group without inline descriptions");
            check(CameraAssets.InstallModels().Select(model=>model.FileName).SequenceEqual(new[]{
                PortraitEngine.FaceModel.FileName,CameraAssets.Detail.FileName,CameraAssets.Motion.FileName}),
                "camera install selects all three compact models and no large models");
            var mirrorText=TextRenderer.MeasureText(ui.mirror.Text,ui.mirror.Font,Size.Empty,
                TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix|TextFormatFlags.SingleLine);
            check(mirrorText.Width<=ui.mirror.Width-2*Math.Max(14,ui.mirror.Height/2)-12 &&
                ui.mirror.Top<ui.zoom.Bottom && ui.zoom.Top<ui.mirror.Bottom,"mirror label and controls fit on one row");
            ui.devices.Set(new[]{"USB Camera"},0);
            ui.start.Enabled=true;
            ui.rate.SelectedIndex=1;
            ui.detail.Value=77;
            ui.qualityMode.SelectedIndex=1;
            ui.SetEffect(Effect.Lens,true);
            ui.frameSpeed.Value=88;ui.frameFace.Value=54;ui.frameZone.Value=23;
            ui.temporal.Value=28;
            check(ui.BlurPower==0,"old profiles keep full background defocus");
            ui.blur.Value=81;ui.boostBlur.Checked=true;ui.diffusion.Value=37;
            ui.separation.Value=80;ui.edgeStability.Value=17;ui.depthAmount.Value=64;
            ui.EditView();ui.viewName.Text="Тест 1";ui.SaveView(false);
            check(ui.views.Count==1 && File.Exists(ui.ProfileFile),"save named view");
            ui.qualityMode.SelectedIndex=0;
            ui.targetMode.SelectedIndex=3;
            ui.detail.Value=8;
            ui.frameSpeed.Value=14;ui.frameFace.Value=31;ui.frameZone.Value=0;ui.waitHorns.Value=32;
            ui.temporal.Value=8;
            ui.boostBlur.Checked=false;ui.blur.Value=25;ui.diffusion.Value=95;
            ui.separation.Value=10;ui.edgeStability.Value=32;ui.depthAmount.Value=0;
            check(ui.BlurPower==0,"disable diffusion without changing radius");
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
            check(ui.frameSpeed.Value==88 && ui.waitHorns.Value==32,"restore framing speed independently of gesture delays");
            var framingOptions=new CameraOptions();
            ui.InspectorOptions(framingOptions);
            check(framingOptions.FrameFace==54 && framingOptions.FrameZone==23 && framingOptions.FrameSpeed==88,
                "preset restores camera framing target and free zone");
            check(ui.temporal.Value==28,"restore temporal strength");
            check(ui.separation.Value==80 && ui.edgeStability.Value==17 && ui.depthAmount.Value==64,"preset restores separation, stability and distance");
            check(ui.BlurPower==37 && ui.blur.Value==81,"preset restores radius and diffusion independently");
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
            var settingsBounds=workbench.RectangleToScreen(workbench.ClientRectangle);
            var previewBounds=ui.preview.RectangleToScreen(ui.preview.ClientRectangle);
            check(settingsBounds.Left>=previewBounds.Right && settingsBounds.Bottom>=previewBounds.Bottom &&
                settingsBounds.Right==workbench.Parent.PointToScreen(new Point(workbench.Parent.ClientSize.Width,0)).X,
                "settings stay docked along the right edge beside the preview at minimum size");
            foreach(Control item in new Control[]{ui.start,ui.refresh,ui.devices,ui.rate,ui.size,
                ui.targetMode,ui.qualityMode,ui.profiles,ui.saveView})
                check(item.Visible && item.Parent.ClientRectangle.Contains(item.Bounds),
                    "minimum width clips "+item.AccessibleName+" "+item.Text);
            ui.ShowTelemetry("1280 × 720 → 2560 × 1440","вход 59,8  ·  экран 59,1 к/с  ·  7,9 мс");
            Application.DoEvents();
            check(ui.stats.Width==ui.preview.Width && ui.stats.Text.Contains("экран 59,1"),"telemetry follows the preview width");
            ui.Reflow();
            foreach(int index in ui.navigation)ui.pages[index].SetExpanded(true);
            ui.SelectTab(0);Application.DoEvents();ui.Reflow();
            int last=0;
            foreach(int i in ui.navigation)
            {
                var page=ui.pages[i];
                if(i==4)check(!page.Expanded,"sensor sliders are folded while editing software corrections");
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
            ui.OutputError("Пробная ошибка 0x80004003 при запуске камеры. Проверка повторного запуска.");
            Application.DoEvents();
            check(ui.transmission.Text.Contains("0x80004003") && !ui.state.Text.Contains("0x80004003") &&
                ui.transmission.Bottom<=ui.keepTray.Top,"error detail only once, without covering controls");
            var actual=ui.component;
            ui.component=VirtualSetup.Availability.Ready;
            ui.OutputControls();
            check(!ui.publishDirect.Visible,"text of an error alone cannot enable compatibility mode");
            ui.offerDirect=true;
            ui.OutputControls();Application.DoEvents();
            check(ui.publishDirect.Visible && !ui.publishDirect.Enabled &&
                ui.transmission.Bottom<=ui.publishDirect.Top && ui.publishDirect.Bottom<=ui.directInfo.Top &&
                ui.directInfo.Bottom<=ui.keepTray.Top && !ui.grantViewer.Visible && !ui.rejectViewer.Visible,
                "fallback is visible, below the failure message, disabled without a camera");
            ui.component=VirtualSetup.Availability.Outdated;
            ui.OutputControls();
            check(!ui.publishDirect.Visible && !ui.offerDirect,"outdated source invalidates the probe");
            ui.component=actual;
            ui.outputFailure=null;ui.OutputControls();
            ui.SelectTab(BackgroundSection);
            check(ui.rail.Body.Top>=-6,"jump to the first group");
            ui.InputFailure("Test device busy");
            Application.DoEvents();
            check(ui.recovery.Visible==(ui.DeviceId!=null) && ui.recovery.Controls.Count==1 && ui.session==null,"driver failure has a single recovery button");
            check(!ui.recovery.Visible || ui.recovery.Controls.Cast<Control>().All(button=>button.Visible && button.Right<=ui.recovery.Width),"recovery actions fit");
            ui.recovery.Visible=false;
            using(var first=new Bitmap(320,180))
            using(var second=new Bitmap(320,180))
            {
                using(var g=Graphics.FromImage(first))g.Clear(Color.DarkRed);
                using(var g=Graphics.FromImage(second))g.Clear(Color.LimeGreen);
                ui.preview.Pair((Bitmap)second.Clone(),(Bitmap)first.Clone());
                ui.preview.Feedback(new GestureInfo(Pose.Victory,.65,.82,false,"Покажите два пальца"));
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
                Point center=new Point(ui.preview.Width/2,ui.preview.Height/2);
                check(ui.preview.ZoomAt(center,60) && ui.preview.ZoomLevel==1,"partial wheel tick");
                check(ui.preview.ZoomAt(center,60) && ui.preview.ZoomLevel==2 && ui.inspect.SelectedIndex==1,"precision wheel");
                check(ui.preview.ZoomAt(center,120) && ui.preview.ZoomLevel==4 && ui.inspect.SelectedIndex==2,"wheel zoom");
                check(!ui.preview.ZoomAt(new Point(-1,-1),-120),"ignore wheel outside preview");
                check(ui.preview.ZoomAt(center,-240) && ui.preview.ZoomLevel==1 &&
                    ui.ResolutionHeight==2160 && ui.preview.Frame.Size==second.Size,"zoom is local");
                ui.inspect.SelectedIndex=1;
                check(ui.preview.ZoomLevel==2,"local zoom");
                ui.preview.Black=true;
                check(!ui.preview.ZoomAt(center,120),"ignore wheel while private");
                using(var result=new Bitmap(ui.preview.Width,ui.preview.Height))
                {
                    ui.preview.DrawToBitmap(result,ui.preview.ClientRectangle);
                    check(result.GetPixel(result.Width/2,result.Height/2).ToArgb()==Color.Black.ToArgb(),"privacy covers both frames");
                }
                ui.preview.Black=false;ui.preview.Pair(null,null);
            }
            if(args.Contains("--show"))
            {
                foreach(var group in ui.pages)group.SetExpanded(false);
                ui.rail.ShowStart();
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
                    if(CameraAssets.Detail.Installed(folder))
                    {
                        using(var model=new ResolutionKernel(Effect.Detail,2,after.Width,after.Height,folder,false))
                            FrameOps.Replace(ref after,model.Apply(after,ui.strength.Value,()=>false));
                        ui.requested=CameraAssets.Toggle(ui.requested,Effect.Detail,true);
                        ui.readyModels.Add(CameraAssets.Detail.FileName);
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
                Application.DoEvents();
                check(ui.stats.Width==ui.preview.Width,"restore preview telemetry width");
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
