using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

// High-resolution one-shot deadlines. No Forms timer, polling spin or global
// timer-resolution change on Windows 10 1803 and newer.
sealed class FrameTimer : IDisposable
{
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern SafeWaitHandle CreateWaitableTimerEx(IntPtr security,string name,int flags,int rights);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool SetWaitableTimer(SafeWaitHandle timer,ref long relative,int period,IntPtr callback,
                                         IntPtr arg,bool resume);
    [DllImport("winmm.dll")] static extern int timeBeginPeriod(int milliseconds);
    [DllImport("winmm.dll")] static extern int timeEndPeriod(int milliseconds);
    readonly WaitHandle[] handles;
    readonly EventWaitHandle tick;
    readonly bool timerResolution;
    public FrameTimer(WaitHandle stop)
    {
        handles=new WaitHandle[]{stop,null};
        var timer=CreateWaitableTimerEx(IntPtr.Zero,null,2,0x100002);
        if (!timer.IsInvalid)
        {
            tick=new EventWaitHandle(false,EventResetMode.AutoReset);
            tick.SafeWaitHandle=timer;
            handles[1]=tick;
        }
        else { timer.Dispose();timerResolution=timeBeginPeriod(1)==0; }
    }
    public void Wait(long remaining)
    {
        if (remaining<=0) return;
        if (tick==null)
        {
            handles[0].WaitOne((int)Math.Max(1,remaining*1000/Stopwatch.Frequency));
            return;
        }
        long due=-Math.Max(1,remaining*10000000/Stopwatch.Frequency);
        if (!SetWaitableTimer(tick.SafeWaitHandle,ref due,0,IntPtr.Zero,IntPtr.Zero,false)) throw new Win32Exception();
        WaitHandle.WaitAny(handles,250);
    }
    public void Dispose()
    {
        if (tick!=null) tick.Dispose();
        if (timerResolution) timeEndPeriod(1);
    }
}

// Camera sampling has its own cadence. The overlay consumes the latest frame
// at native speed; a separate, smaller copy is made only for an explicit inset.
sealed class StudioFeed : IDisposable
{
    readonly VideoInput input;
    readonly StudioInput link;
    readonly int fps;
    readonly AutoResetEvent ready=new AutoResetEvent(false);
    readonly FrameMailbox mailbox;
    readonly Action<string> warning;
    readonly Thread worker;
    readonly object gate=new object();
    readonly Size inset;
    readonly bool detectCover;
    Bitmap image;
    long timestamp;
    volatile bool stopping;
    internal readonly StudioMeter Meter=new StudioMeter();
    public StudioFeed(int index,int fps,Size output,bool bake,FrameMailbox display,Action<string> message,bool useCover=false)
    {
        mailbox=display;warning=message;this.fps=Math.Max(1,Math.Min(60,fps));
        detectCover=useCover && index!=StudioVideo.Source;
        inset=bake ? new Size(Math.Min(960,Math.Max(192,output.Width/3)),
                             Math.Min(540,Math.Max(108,output.Height/3))) : Size.Empty;
        try
        {
            if(index==StudioVideo.Source)link=new StudioInput(inset);
            else input=new VideoInput(index,fps,delegate{if (!stopping)ready.Set();},720);
            worker=new Thread(Run){Name="sTools Studio camera",IsBackground=true};
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
        }
        catch
        {
            stopping=true;
            try { if (input!=null) input.Dispose();if(link!=null)link.Dispose(); }
            finally { ready.Dispose();if(mailbox!=null)mailbox.Dispose(); }
            throw;
        }
    }
    void Run()
    {
        var cover=new CoverGesture();
        bool hidden=false;
        long deadline=0;
        var clock=Stopwatch.StartNew();
        try
        {
            using(var timer=link==null?null:new FrameTimer(ready))
            while(!stopping)
            {
                if(link==null)
                {
                    if(!ready.WaitOne(5000))throw new TimeoutException("Поток камеры остановлен.");
                }
                else
                {
                    while(!stopping && deadline>clock.ElapsedTicks)timer.Wait(deadline-clock.ElapsedTicks);
                    long delta=Stopwatch.Frequency/fps;
                    deadline=clock.ElapsedTicks>deadline+delta ? clock.ElapsedTicks+delta : deadline+delta;
                }
                if (stopping) break;
                long taken=Stopwatch.GetTimestamp();
                Bitmap raw=link==null?input.Frame():link.Next();
                if (raw==null) continue;
                Meter.Received();
                try
                {
                    double progress,confidence;
                    if (detectCover && cover.Covered(raw,clock.ElapsedMilliseconds,out progress,out confidence))
                    {
                        hidden=!hidden;
                        warning(hidden?"Объектив закрыт. Закройте его ещё раз, чтобы вернуть камеру.":"Камера включена.");
                    }
                    if (hidden) using(var g=Graphics.FromImage(raw)) g.Clear(Color.Black);
                    if (!inset.IsEmpty)
                    {
                        var fit=MediaView.Fit(raw.Size,new Rectangle(0,0,Math.Min(raw.Width,inset.Width),
                                                                          Math.Min(raw.Height,inset.Height)));
                        var scaled=raw.Size==fit.Size?(Bitmap)raw.Clone():Scale(raw,fit.Size);
                        lock(gate)
                        {
                            if (image!=null) image.Dispose();
                            if(stopping){scaled.Dispose();break;}
                            image=scaled;timestamp=taken;
                        }
                    }
                    if(mailbox!=null)
                    {
                        var box=MediaView.Fit(raw.Size,new Rectangle(0,0,156,88));
                        if(raw.Width>box.Width)mailbox.Offer(Scale(raw,box.Size));
                        else {mailbox.Offer(raw);raw=null;}
                    }
                }
                finally { if (raw!=null) raw.Dispose(); }
            }
        }
        catch(Exception ex)
        {
            if (!stopping)
            {
                lock(gate) { if (image!=null) image.Dispose(); image=null; }
                if(mailbox!=null)
                {
                    var blank=new Bitmap(16,9);
                    using(var g=Graphics.FromImage(blank))g.Clear(Color.Black);
                    mailbox.Offer(blank);
                }
                warning(link==null ? "Камера недоступна. "+ex.GetBaseException().Message :
                    "Передача с камеры остановлена. Запись экрана продолжается.");
            }
        }
    }
    static Bitmap Scale(Bitmap source,Size output)
    {
        var result=new Bitmap(output.Width,output.Height,PixelFormat.Format32bppArgb);
        try
        {
            using(var g=Graphics.FromImage(result))
            using(var attributes=new ImageAttributes())
            {
                attributes.SetWrapMode(WrapMode.TileFlipXY);
                g.CompositingMode=CompositingMode.SourceCopy;
                g.InterpolationMode=InterpolationMode.Bilinear;
                g.PixelOffsetMode=PixelOffsetMode.Half;
                g.DrawImage(source,new Rectangle(Point.Empty,output),0,0,source.Width,source.Height,GraphicsUnit.Pixel,attributes);
            }
            return result;
        }
        catch{result.Dispose();throw;}
    }
    public Bitmap Take(long after,out long captured)
    {
        lock(gate)
        {
            captured=timestamp;
            var pending=image;image=null;
            if(pending==null || timestamp>=after)return pending;
            pending.Dispose();
            return null;
        }
    }
    public void Dispose()
    {
        stopping=true;
        ready.Set();
        if(mailbox!=null)mailbox.Dispose();
        try { if(link!=null)link.Dispose();else input.Dispose(); }
        finally
        {
            if (worker.Join(900)) ready.Dispose();
            lock(gate) { if (image!=null) image.Dispose(); image=null; }
        }
    }
}

// Slots are recycled only after the ordered writer commits a complete JPEG.
// Bounded capacity prevents a slow encoder or drive from growing memory or
// delaying the capture clock. Time stamps reflect missed deadlines.
sealed class Recording : IDisposable
{
    sealed class Job
    {
        internal ScreenBuffer Buffer;
        internal int Order,Index,Click;
        internal long Started;
        internal bool Changed;
        internal Point Pointer;
    }
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out Point point);
    readonly ConcurrentQueue<Job> free=new ConcurrentQueue<Job>();
    readonly BlockingCollection<Job> jobs=new BlockingCollection<Job>();
    readonly ManualResetEvent stopping=new ManualResetEvent(false);
    readonly Stopwatch clock=new Stopwatch();
    readonly object sync=new object(),write=new object();
    readonly Thread worker;
    readonly string path;
    readonly Rectangle area;
    readonly StudioWindow selectedWindow;
    Rectangle overlay;
    readonly Size size;
    readonly int fps;
    readonly bool audio,loopback;
    readonly System.Collections.Generic.List<Edition.Focus> marks=new System.Collections.Generic.List<Edition.Focus>();
    readonly string micName;
    readonly StudioFeed camera;
    readonly Action<string> status;
    readonly Action ended;
    readonly ImageCodecInfo codec=ImageCodecInfo.GetImageEncoders().First(x=>x.FormatID==ImageFormat.Jpeg.Guid);
    Project project;
    CountdownEvent warmed;
    Exception failure;
    int written,redact,pauseEpoch;
    long resumed;
    internal readonly StudioMeter Meter=new StudioMeter();
    bool paused,muted,windowsMuted,disposed,started;
    volatile bool abort;
    public bool Paused { get { lock(sync) return paused; } }
    public bool Muted { get { lock(sync) return muted; } }
    public bool WindowsMuted {get{lock(sync)return windowsMuted;}}
    public TimeSpan Elapsed { get { lock(sync) return clock.Elapsed; } }
    public int Samples { get { return Volatile.Read(ref written); } }
    public string Error { get { lock(write) return failure!=null?failure.GetBaseException().Message:null; } }
    public Recording(string target,Rectangle source,Size output,int rate,bool mic,StudioFeed feed,
                     Action<string> message,Action complete,bool windows=false,string microphone=null,
                     StudioWindow window=null,Rectangle controls=default(Rectangle))
    {
        if (rate<1 || rate>60) throw new ArgumentOutOfRangeException();
        path=target;area=source;size=output;fps=rate;audio=mic;
        status=message;ended=complete;camera=feed;loopback=windows;micName=microphone;
        selectedWindow=window;overlay=controls;
        worker=new Thread(Run){Name="sTools Studio desktop",IsBackground=true};
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
    }
    public void Pause(bool value)
    {
        lock(sync)
        {
            if (paused==value) return;
            paused=value;pauseEpoch++;
            if(!value)resumed=Stopwatch.GetTimestamp();
            if (started)
            {
                if (paused) clock.Stop(); else clock.Start();
            }
            redact++;
        }
    }
    public void Mute()
    {
        lock(sync) { muted=!muted;redact++; }
    }
    internal void Exclude(Rectangle bounds)
    {
        lock(sync)overlay=bounds;
    }
    Point Pointer()
    {
        Point p;
        if(!GetCursorPos(out p))return new Point(-1,-1);
        lock(sync)if(overlay.Contains(p))return new Point(-1,-1);
        if(selectedWindow!=null && !selectedWindow.Owns(p))return new Point(-1,-1);
        return StudioWindow.Map(p,selectedWindow==null?area:selectedWindow.Area(),size,selectedWindow!=null);
    }
    internal bool Mark()
    {
        Point p=Pointer();
        if(p.X<0 || p.Y<0 || stopping.WaitOne(0))return false;
        lock(sync)
        {
            if(!started || paused || marks.Count>=300)return false;
            int at=Slot(clock.ElapsedTicks,fps,Stopwatch.Frequency);
            var focus=new Edition.Focus{X=p.X,Y=p.Y,
                First=Math.Max(0,at-fps/3),Last=at+2*fps,Zoom=175};
            marks.Add(focus);
            return true;
        }
    }
    void SaveMarks()
    {
        lock(sync)
        {
            started=false;
            if(marks.Count==0 || project.Duration<1)return;
            var plan=Edition.Original(project);
            foreach(var item in marks)
            {
                item.Last=Math.Min(item.Last,project.Duration);
                if(item.First<item.Last)plan.Points.Add(item);
            }
            if(File.Exists(path+".json"))throw new IOException("Файл правок с таким именем уже существует.");
            plan.Save(project);
        }
    }
    public void MuteWindows()
    {
        lock(sync){windowsMuted=!windowsMuted;pauseEpoch++;}
    }
    public void Stop() { stopping.Set(); }
    void Fail(Exception ex)
    {
        lock(write)
        {
            if (failure==null) failure=ex;
            abort=true;stopping.Set();
            Monitor.PulseAll(write);
        }
    }
    void Encode()
    {
        try
        {
            using (var bytes=new MemoryStream(131072))
            using (var settings=new EncoderParameters(1))
            {
                settings.Param[0]=new EncoderParameter(System.Drawing.Imaging.Encoder.Quality,86L);
                // Initialise the native encoder before the recording clock starts.
                using(var blank=new Bitmap(32,32)) blank.Save(bytes,codec,settings);
                warmed.Signal();
                foreach(var job in jobs.GetConsumingEnumerable())
                {
                    if (abort) break;
                    bytes.SetLength(0);
                    if (job.Changed) job.Buffer.Encode(bytes,codec,settings);
                    lock(write)
                    {
                        while (job.Order!=written && !abort) Monitor.Wait(write);
                        if (abort) break;
                        if (!project.Append(job.Index,job.Pointer,job.Click,bytes.GetBuffer(),checked((int)bytes.Length)))
                            throw new IOException("Не удалось добавить кадр в проект.");
                        Meter.Commit(job.Started,job.Changed);
                        Interlocked.Increment(ref written);
                        Monitor.PulseAll(write);
                    }
                    free.Enqueue(job);
                }
            }
        }
        catch(Exception ex) { Fail(ex); }
    }
    public static long Deadline(int slot,int rate,long frequency)
    {
        if (slot<0 || rate<1 || frequency<1) throw new ArgumentOutOfRangeException();
        return checked((slot*frequency+rate-1)/rate);
    }
    public static int Slot(long ticks,int rate,long frequency)
    {
        if (ticks<0 || rate<1 || frequency<1) throw new ArgumentOutOfRangeException();
        return checked((int)(ticks*rate/frequency));
    }
    void Capture(DesktopReader reader,FrameTimer timer,StudioMicrophone microphone,
                 StudioLoopback system,CameraTrack inset)
    {
        var drive=new DriveInfo(Path.GetPathRoot(path));
        int next=0,click=-fps*3,serial=0,seen=0,pauseSeen=0;
        bool pressed=false,force=true;
        long checkAt=Stopwatch.Frequency;
        if (drive.AvailableFreeSpace<256L*1024*1024)
            throw new IOException("Для записи освободите хотя бы 256 МБ на диске.");
        // Prime the display driver and touch each DIB page. This is outside the
        // encoded timeline. Every submitted slot is overwritten on first use.
        foreach (var slot in free)
        {
            if(stopping.WaitOne(0)) return;
            reader.Read(slot.Buffer,true);
        }
        if (microphone!=null) microphone.Start();
        if (system!=null) system.Start();
        lock(sync) { started=true;resumed=Stopwatch.GetTimestamp();if (!paused) clock.Start(); }
        while (!stopping.WaitOne(0))
        {
            long ticks;
            bool silence,wait,muteOutput;
            int epoch,pass;
            long activeSince;
            lock(sync)
            {
                ticks=clock.ElapsedTicks;
                silence=muted;wait=paused;muteOutput=windowsMuted;
                epoch=redact;pass=pauseEpoch;activeSince=resumed;
            }
            if(system!=null)
            {
                try{system.Drain(ticks,wait || muteOutput,pauseSeen!=pass);}
                catch(COMException ex)
                {
                    status("Звук Windows остановлен. Устройство вывода отключено или занято. "+ex.Message);
                    system=null;
                }
                pauseSeen=pass;
            }
            if (microphone!=null)
            {
                if (seen!=epoch) { microphone.RedactQueued(); seen=epoch; }
                microphone.Drain(ticks*1000/Stopwatch.Frequency,wait,silence);
            }
            if (wait) { force=true;stopping.WaitOne(20);continue; }
            long due=Deadline(next,fps,Stopwatch.Frequency);
            if (ticks<due)
            {
                timer.Wait(due-ticks);
                continue;
            }
            int n=Slot(ticks,fps,Stopwatch.Frequency);
            if (n>=fps*3600*4) { status("Достигнут предел одной сессии, 4 часа.");break; }
            if (ticks>=checkAt)
            {
                if (drive.AvailableFreeSpace<256L*1024*1024)
                    throw new IOException("Запись остановлена. На диске осталось меньше 256 МБ.");
                checkAt=ticks+Stopwatch.Frequency;
            }
            Meter.Drop(n-next);
            next=n+1;
            Job job;
            if (!free.TryDequeue(out job)) {Meter.Drop(1);continue;}
            if(force)reader.Resume(activeSince);
            job.Started=Stopwatch.GetTimestamp();
            job.Changed=reader.Read(job.Buffer,force);
            force=false;
            lock(sync)
            {
                if(paused || pass!=pauseEpoch || stopping.WaitOne(0))
                {
                    force=true;free.Enqueue(job);continue;
                }
            }
            if(job.Changed)Meter.Received();
            Point pointer=Pointer();
            bool valid=pointer.X>=0 && pointer.Y>=0;
            bool down=(GetAsyncKeyState(1)&0x8000)!=0 || (GetAsyncKeyState(2)&0x8000)!=0;
            if (down && !pressed && valid) click=n;
            pressed=down;
            job.Pointer=pointer;
            job.Index=n;job.Click=click;job.Order=serial++;
            if(inset!=null)
            {
                long captured;
                var image=camera.Take(activeSince,out captured);
                inset.Offer(image,n,captured);
            }
            jobs.Add(job);
        }
        lock(sync) clock.Stop();
    }
    void Run()
    {
        try
        {
            int count=Math.Min(fps>=50?3:2,Math.Max(1,Environment.ProcessorCount/2));
            var encoders=new Thread[count];
            var slots=new Job[count+2];
            var tracks=(audio?Project.Tracks.Mic:0)|(loopback?Project.Tracks.Windows:0)|
                       (camera!=null?Project.Tracks.Camera:0);
            using (project=new Project(path,size.Width,size.Height,fps,tracks))
            try
            {
                using (var reader=new DesktopReader(area,size,status,selectedWindow))
                using (var timer=new FrameTimer(stopping))
                using (var mic=audio?new StudioMicrophone(Path.ChangeExtension(path,".wav"),micName):null)
                using (var system=loopback?new StudioLoopback(EditedPcm.SystemPath(path)):null)
                using (var inset=camera==null?null:new CameraTrack(path,fps,Fail,camera.Meter))
                {
                    for (int i=0;i<slots.Length;i++)
                    {
                        slots[i]=new Job{Buffer=new ScreenBuffer(size.Width,size.Height)};
                        free.Enqueue(slots[i]);
                    }
                    warmed=new CountdownEvent(count);
                    for (int i=0;i<count;i++)
                    {
                        encoders[i]=new Thread(Encode){IsBackground=true,Name="sTools Studio JPEG "+i};
                        encoders[i].Start();
                    }
                    int ready=WaitHandle.WaitAny(new WaitHandle[]{stopping,warmed.WaitHandle},5000);
                    if (ready==WaitHandle.WaitTimeout) throw new TimeoutException("Запуск кодировщика занял больше 5 с.");
                    if (ready==1) Capture(reader,timer,mic,system,inset);
                    if(inset!=null && inset.Dropped>0)status("Пропущено кадров в дорожке камеры · "+inset.Dropped);
                }
            }
            finally
            {
                jobs.CompleteAdding();
                foreach(var thread in encoders)
                    if (thread!=null && thread.IsAlive) thread.Join();
                if(warmed!=null) warmed.Dispose();
                foreach (var job in slots) if (job!=null) job.Buffer.Dispose();
                if(!abort)SaveMarks();
            }
        }
        catch(Exception ex) { Fail(ex); }
        finally
        {
            lock(sync) clock.Stop();
            ended();
        }
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed=true;
        stopping.Set();
        if (worker.Join(3000))
        {
            stopping.Dispose();jobs.Dispose();
        }
    }
}
