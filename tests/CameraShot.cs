// Build with the camera module and its capture sources, /unsafe /main:CameraShotTests.
// Optional real CPU inference: CameraShotTests.exe --models <dir> <V.jpg> <palm.jpg>
// MediaPipe rps_data_sample.zip: scissors/604.jpg and paper/837.jpg.
// Only the DirectShow graph itself is replaced. No camera, microphone, system
// hotkeys, virtual-device registration, clipboard or user profile is needed.
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

public sealed partial class VideoInput
{
    internal VideoInput(Size testSize,Action signalFrame)
    {
        width=testSize.Width;height=testSize.Height;
        stride=(width*3+3)&~3;
        count=stride*height;
        pending=new byte[count];
        scratch=new byte[count];
        NegotiatedRate=30;
        sampleTime=Environment.TickCount;
        ready=signalFrame;
        signal=new Signal{Ready=Receive};
    }
    internal unsafe void FeedShot(byte[] rgb)
    {
        if(rgb.Length!=count)throw new ArgumentException("RGB24 sample size");
        fixed(byte* ptr=rgb)signal.BufferCB(0,(IntPtr)ptr,count);
    }
}

sealed partial class CameraPipeline
{
    internal CameraPipeline(Size testSize,string models,Action<string> error,Action<Pose> action,Action<GestureInfo> info)
    {
        folder=models;
        message=text=>Console.WriteLine("camera: "+text);
        failed=error;
        gestures=new GestureStream(action,()=>action(Pose.Cover),info);
        Input=new VideoInput(testSize,delegate{
            if(!stopping){Interlocked.Increment(ref captureFrames);ready.Set();}
        });
        budget=new FrameBudget(30);
        backend=new AutoBackend(30);
        worker=new Thread(Run){Name="sTools CameraShot test",IsBackground=true};
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
    }
    internal CameraOptions ShotOptions {get{return options;}}
}

partial class Tool
{
    internal static void ShotRoot(string path) {Root=path;}
    internal Tool(string path,string models):this(path)
    {
        if(models!=null){Models=models;CheckModels();Availability();}
    }
    sealed class ShotProbe
    {
        readonly Tool form;
        readonly Stopwatch time=Stopwatch.StartNew();
        readonly Size size=new Size(480,480);
        int checks,editors,commands;
        bool foreground;
        string failure;
        Color? expected;

        internal ShotProbe(Tool screen){form=screen;}
        void Check(bool success,string label)
        {
            if(!success)throw new InvalidOperationException("camera shot: "+label);
            checks++;
        }
        byte[] Sample(string file,Color color)
        {
            using(var target=new Bitmap(size.Width,size.Height,PixelFormat.Format24bppRgb))
            {
                using(var draw=Graphics.FromImage(target))
                {
                    draw.Clear(color);
                    if(file!=null)using(var image=new Bitmap(file))
                    {
                        double scale=Math.Min(size.Width/(double)image.Width,size.Height/(double)image.Height);
                        int w=(int)Math.Round(image.Width*scale),h=(int)Math.Round(image.Height*scale);
                        draw.DrawImage(image,(size.Width-w)/2,(size.Height-h)/2,w,h);
                    }
                }
                var data=target.LockBits(new Rectangle(Point.Empty,size),ImageLockMode.ReadOnly,target.PixelFormat);
                try
                {
                    var bytes=new byte[data.Stride*size.Height];
                    Marshal.Copy(data.Scan0,bytes,0,bytes.Length);
                    return bytes;
                }
                finally{target.UnlockBits(data);}
            }
        }
        void Inspect(object sender,EventArgs args)
        {
            var editor=Application.OpenForms.OfType<ShotEditor>().FirstOrDefault(f=>f.Visible);
            if(editor==null)return;
            try
            {
                editors++;
                Check(expected.HasValue,"unexpected editor (privacy, held hand or stale request)");
                Check(form.Visible==foreground && editor.Modal,"direct editor preserves camera visibility");
                var area=Screen.FromControl(editor).WorkingArea;
                Check(editor.Width<area.Width && editor.Height<area.Height,"windowed editor");
                var doc=(ShotDocument)typeof(ShotEditor).GetField("doc",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(editor);
                Check(doc.Canvas.Size==size,"source resolution");
                foreach(var p in new[]{new Point(0,0),new Point(221,241),new Point(479,479)})
                    Check(doc.Canvas.GetPixel(p.X,p.Y).ToArgb()==expected.Value.ToArgb(),"fresh pixel "+p);
                Check(form.session.ShotOptions.Preview==foreground,"one-off preview ends before modal edit");
                form.Snapshot(false);
                Check(!form.awaitingShot,"no nested snapshot during edit");
                expected=null;
            }
            catch(Exception e){failure=e.Message;}
            finally{editor.Close();}
        }
        async Task Pump(byte[] sample,int milliseconds,Func<bool> until=null,string label=null)
        {
            long end=time.ElapsedMilliseconds+milliseconds;
            do
            {
                if(failure!=null)throw new InvalidOperationException(failure);
                if(until!=null && until())return;
                if(sample!=null)form.session.Input.FeedShot(sample);
                await Task.Delay(33);
            }
            while(time.ElapsedMilliseconds<end);
            if(failure!=null)throw new InvalidOperationException(failure);
            if(until!=null)Check(until(),"timeout waiting for "+label);
        }
        internal async Task Run(string vImage,string palmImage,string sideImage)
        {
            bool real=vImage!=null;
            var old=Sample(null,Color.IndianRed);
            var fresh=Sample(null,Color.CornflowerBlue);
            var v=real?Sample(vImage,Color.Black):null;
            var palm=real?Sample(palmImage,Color.Black):null;
            form.initial=true;
            form.improve.Checked=form.mirror.Checked=false;
            form.engine.SelectedIndex=form.ai.SelectedIndex=1;
            form.targetMode.SelectedIndex=0;
            form.requested=Effect.None;
            form.palm.Checked=form.victory.Checked=real;
            form.initial=false;
            int id=++form.generation;
            form.session=new CameraPipeline(size,form.Models,error=>form.Post(id,()=>failure=error),
                pose=>form.Post(id,delegate{commands++;Console.WriteLine("pose: "+pose);form.Gesture(pose);}),
                info=>form.Post(id,()=>form.ShowGesture(info)));
            form.Configure(true);
            Check(!form.Visible && !form.session.ShotOptions.Preview,"invisible idle preview");
            Check(form.session.ShotOptions.Gestures==(real?HandActions.Palm|HandActions.Victory:HandActions.None),
                  "only explicitly selected commands active");
            using(var inspect=new System.Windows.Forms.Timer{Interval=45})
            {
                inspect.Tick+=Inspect;
                inspect.Start();
                // Simulate an existing preview from before the tray transition.
                form.mailbox.Offer(VideoInput.Convert24(old,size.Width,size.Height,size.Width*3,false,false,0,100));
                await Pump(old,1200,()=>form.preview.Frame!=null,"previous preview");
                Check(form.preview.Frame.GetPixel(2,2).ToArgb()==Color.IndianRed.ToArgb(),"old preview seeded");
                int version=form.revision;
                if(real)await Pump(v,6800,()=>form.awaitingShot,"V gesture");
                else
                {
                    // This earlier exposure has finished processing but its
                    // BeginInvoke is still in the UI queue when V is handled.
                    form.mailbox.Offer(VideoInput.Convert24(old,size.Width,size.Height,size.Width*3,false,false,0,100));
                    form.Snapshot(false);
                    await Pump(null,250);
                    Check(editors==0,"queued pre-gesture exposure rejected");
                }
                Check(form.awaitingShot && form.session.ShotOptions.Preview,"request one new frame");
                Check(form.revision==version,"request does not reset output state");
                expected=Color.CornflowerBlue;
                await Pump(fresh,3100,()=>editors==1 && !form.sending,"direct editor");
                Check(expected==null && !form.awaitingShot && !form.session.ShotOptions.Preview,"editor consumed request");
                if(real)
                {
                    await Pump(v,930);
                    Check(commands==1 && !form.awaitingShot,"held sign does not repeat");
                    await Pump(old,950);
                    if(sideImage!=null)
                    {
                        await Pump(Sample(sideImage,Color.Black),1850);
                        Check(!form.hidden && commands==1,"sideways open hand must not toggle camera");
                        await Pump(old,950);
                    }
                    await Pump(palm,5500,()=>form.hidden,"palm to hide");
                }
                else form.Black();
                Check(form.hidden && form.preview.Frame==null && form.session.ShotOptions.Hidden,"privacy clears prior frame");
                Check((form.session.ShotOptions.Gestures&HandActions.Victory)==0,"privacy disables V");
                form.Snapshot(false);
                form.Snapshot(true);
                if(real)
                {
                    await Pump(palm,1100);
                    Check(form.hidden && commands==2,"held palm cannot unlock");
                    await Pump(old,900);
                    await Pump(v,1450);
                }
                else await Pump(fresh,350);
                Check(form.hidden && !form.awaitingShot && editors==1 && form.preview.Frame==null,"private frame stays private");
                if(real)
                {
                    await Pump(old,900);
                    await Pump(palm,5100,()=>!form.hidden,"palm to restore");
                    Check(commands==3,"second palm restores output");
                }
                else form.Black();
                form.Snapshot(false);
                Check(form.awaitingShot,"new request after privacy");
                form.Black();
                await Pump(fresh,250);
                Check(!form.awaitingShot && editors==1 && form.preview.Frame==null,"privacy cancels in-flight request");
                form.Black();
                form.Snapshot(false);
                form.shotRequestAt=unchecked(Environment.TickCount-8050);
                form.Measure();
                Check(!form.awaitingShot && !form.session.ShotOptions.Preview,"timed out request drops preview");
                // Bring up the camera window without opening a device graph.
                // Privacy between cloning the frame and yielding to the dialog
                // must cancel the manual screenshot as well.
                foreground=true;
                form.Show();
                await Pump(old,2400,()=>form.preview.Frame!=null,"visible preview");
                var previous=form.preview.Frame;
                var sourceVersion=form.revision;
                form.SetEffect(Effect.Natural,true);
                form.SetEffect(Effect.Natural,false);
                form.improve.Checked=false;
                Check(form.revision==sourceVersion && form.preview.Frame==previous &&
                    form.shot.Enabled,"updating effects preserves the live preview and output");
                form.Snapshot(true);
                Check(form.sending,"manual request started");
                form.Black();
                await Pump(null,250);
                Check(!form.sending && editors==1 && form.preview.Frame==null,"privacy before dialog");
                form.Black();
                await Pump(old,2400,()=>form.preview.Frame!=null,"restored preview");
                expected=Color.IndianRed;
                form.Snapshot(true);
                await Pump(fresh,3200,()=>editors==2 && !form.sending,"manual editor");
                Check(expected==null && !form.awaitingShot,"manual frame retained while next samples arrive");
                form.Snapshot(false);
                form.session.Input.FeedShot(old);
                form.Hide();
                await Pump(null,250);
                Check(form.session==null && !form.awaitingShot && form.preview.Frame==null && editors==2,"hide without broadcast closes session");
                Check(!Directory.GetFiles(Root,"*.png",SearchOption.AllDirectories).Any(),"no file saved on close");
                Console.WriteLine("CameraShot {0} checks, {1} editors, {2} commands, {3} ms",checks,editors,commands,time.ElapsedMilliseconds);
            }
        }
    }
    internal Task RunShotProbe(string v,string palm,string side){return new ShotProbe(this).Run(v,palm,side);}
}

static class CameraShotTests
{
    [STAThread] static int Main(string[] args)
    {
        if(args.Length!=0 && ((args.Length!=4 && args.Length!=5) || args[0]!="--models"))return 2;
        string path=Path.Combine(Path.GetTempPath(),"sTools-shot-"+Guid.NewGuid().ToString("N"));
        bool models=args.Length>=4;
        try
        {
            Tool.ShotRoot(path);
            Application.EnableVisualStyles();
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            using(var form=new Tool(path,models?args[1]:null))
            {
                int status=1;
                var handle=form.Handle;
                form.BeginInvoke((Action)(async delegate{
                    try
                    {
                        await form.RunShotProbe(models?args[2]:null,models?args[3]:null,args.Length==5?args[4]:null);
                        status=0;
                    }
                    catch(Exception ex){Console.Error.WriteLine(ex);}
                    finally{Application.ExitThread();}
                }));
                Application.Run();
                return status;
            }
        }
        finally{if(Directory.Exists(path))Directory.Delete(path,true);}
    }
}
