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
    Bitmap image;
    volatile bool stopping;
    int frames;
    public int SampleCount { get { return Interlocked.Exchange(ref frames,0); } }
    public StudioFeed(int index,int fps,Size output,bool bake,FrameMailbox display,Action<string> message)
    {
        mailbox=display;warning=message;this.fps=Math.Max(1,Math.Min(60,fps));
        inset=bake ? new Size(Math.Max(1,output.Width/5),Math.Max(1,output.Height/4)) : Size.Empty;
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
            finally { ready.Dispose(); mailbox.Dispose(); }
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
                Bitmap raw=link==null?input.Frame():link.Next();
                if (raw==null) continue;
                try
                {
                    if (link==null && cover.Covered(raw))
                    {
                        hidden=!hidden;
                        warning(hidden?"Объектив закрыт. Закройте его ещё раз, чтобы вернуть камеру.":"Камера включена.");
                    }
                    if (hidden) using(var g=Graphics.FromImage(raw)) g.Clear(Color.Black);
                    if (!inset.IsEmpty)
                    {
                        var fit=MediaView.Fit(raw.Size,new Rectangle(Point.Empty,inset));
                        var scaled=new Bitmap(raw,fit.Size);
                        lock(gate)
                        {
                            if (image!=null) image.Dispose();
                            if(stopping){scaled.Dispose();break;}
                            image=scaled;
                        }
                    }
                    Interlocked.Increment(ref frames);
                    mailbox.Offer(raw);
                    raw=null;
                }
                finally { if (raw!=null) raw.Dispose(); }
            }
        }
        catch(Exception ex)
        {
            if (!stopping)
            {
                lock(gate) { if (image!=null) image.Dispose(); image=null; }
                var blank=new Bitmap(16,9);
                using(var g=Graphics.FromImage(blank))g.Clear(Color.Black);
                mailbox.Offer(blank);
                warning(link==null ? "Камера недоступна. "+ex.GetBaseException().Message :
                    "Передача с камеры остановлена. Запись экрана продолжается.");
            }
        }
    }
    public void Mix(Bitmap target)
    {
        if (inset.IsEmpty) return;
        lock(gate)
        {
            if (image==null) return;
            int margin=Math.Max(2,Math.Min(target.Width,target.Height)/50);
            var box=new Rectangle(target.Width-image.Width-margin,target.Height-image.Height-margin,image.Width,image.Height);
            using (var g=Graphics.FromImage(target))
            using (var clip=MediaStyle.Round(box,Math.Max(1,box.Height/9)))
            {
                g.SetClip(clip);
                g.DrawImageUnscaled(image,box.Location);
            }
        }
    }
    public void Dispose()
    {
        stopping=true;
        ready.Set();
        mailbox.Dispose();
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
    readonly Size size;
    readonly int fps;
    readonly bool audio;
    readonly StudioFeed camera;
    readonly Action<string> status;
    readonly Action ended;
    readonly ImageCodecInfo codec=ImageCodecInfo.GetImageEncoders().First(x=>x.FormatID==ImageFormat.Jpeg.Guid);
    Project project;
    CountdownEvent warmed;
    Exception failure;
    int written,redact;
    int encoded,updates;
    bool paused,muted,disposed,started;
    volatile bool abort;
    public bool Paused { get { lock(sync) return paused; } }
    public bool Muted { get { lock(sync) return muted; } }
    public TimeSpan Elapsed { get { lock(sync) return clock.Elapsed; } }
    public int Samples { get { return Volatile.Read(ref written); } }
    public int Updates { get { return Volatile.Read(ref updates); } }
    public int Encoded { get { return Volatile.Read(ref encoded); } }
    public string Error { get { lock(write) return failure!=null?failure.GetBaseException().Message:null; } }
    public Recording(string target,Rectangle source,Size output,int rate,bool mic,StudioFeed feed,
                     Action<string> message,Action complete)
    {
        if (rate<1 || rate>60) throw new ArgumentOutOfRangeException();
        path=target;area=source;size=output;fps=rate;audio=mic;
        status=message;ended=complete;camera=feed;
        worker=new Thread(Run){Name="sTools Studio desktop",IsBackground=true};
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
    }
    public void Pause(bool value)
    {
        lock(sync)
        {
            if (paused==value) return;
            paused=value;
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
                    if (job.Changed) job.Buffer.Image.Save(bytes,codec,settings);
                    lock(write)
                    {
                        while (job.Order!=written && !abort) Monitor.Wait(write);
                        if (abort) break;
                        if (!project.Append(job.Index,job.Pointer,job.Click,bytes.GetBuffer(),checked((int)bytes.Length)))
                            throw new IOException("Не удалось добавить кадр в проект.");
                        if (job.Changed) Interlocked.Increment(ref updates);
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
    void Capture(DesktopReader reader,FrameTimer timer,StudioMicrophone microphone)
    {
        var drive=new DriveInfo(Path.GetPathRoot(path));
        int next=0,click=-fps*3,serial=0,seen=0;
        bool pressed=false;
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
        lock(sync) { started=true; if (!paused) clock.Start(); }
        while (!stopping.WaitOne(0))
        {
            long ticks;
            bool silence,wait;
            int epoch;
            lock(sync)
            {
                ticks=clock.ElapsedTicks;
                silence=muted;wait=paused;
                epoch=redact;
            }
            if (microphone!=null)
            {
                if (seen!=epoch) { microphone.RedactQueued(); seen=epoch; }
                microphone.Drain(ticks*1000/Stopwatch.Frequency,wait,silence);
            }
            if (wait) { stopping.WaitOne(20);continue; }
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
            next=n+1;
            Job job;
            if (!free.TryDequeue(out job)) continue;
            job.Changed=reader.Read(job.Buffer,camera!=null || serial==0);
            Point pointer;
            var valid=GetCursorPos(out pointer) && area.Contains(pointer);
            bool down=(GetAsyncKeyState(1)&0x8000)!=0 || (GetAsyncKeyState(2)&0x8000)!=0;
            if (down && !pressed && valid) click=n;
            pressed=down;
            job.Pointer=valid?new Point((int)((long)(pointer.X-area.X)*size.Width/area.Width),
                                         (int)((long)(pointer.Y-area.Y)*size.Height/area.Height)):new Point(-1,-1);
            job.Index=n;job.Click=click;job.Order=serial++;
            if (camera!=null) camera.Mix(job.Buffer.Image);
            jobs.Add(job);
            Interlocked.Increment(ref encoded);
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
            using (project=new Project(path,size.Width,size.Height,fps))
            try
            {
                using (var reader=new DesktopReader(area,size,status))
                using (var timer=new FrameTimer(stopping))
                using (var mic=audio?new StudioMicrophone(Path.ChangeExtension(path,".wav")):null)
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
                    if (ready==1) Capture(reader,timer,mic);
                }
            }
            finally
            {
                jobs.CompleteAdding();
                foreach(var thread in encoders)
                    if (thread!=null && thread.IsAlive) thread.Join();
                if(warmed!=null) warmed.Dispose();
                foreach (var job in slots) if (job!=null) job.Buffer.Dispose();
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
