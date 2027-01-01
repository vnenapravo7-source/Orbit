using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Web.Script.Serialization;

sealed class FanCommand
{
    public int[] Points { get; set; }
    public double? Temperature { get; set; }
    public int Delay { get; set; }
    public int Hysteresis { get; set; }
}

// The driver settings are owned by this process, not by the cooling window.
// A forced termination of the window closes the input pipe, which releases
// the fan lease here even if the UI had no chance to run its shutdown code.
static class FanWorker
{
    const int LifetimeMilliseconds=3000;
    internal const int MaximumLine=2048;
    static readonly JavaScriptSerializer Json=new JavaScriptSerializer { MaxJsonLength=MaximumLine, RecursionLimit=6 };

    internal static string Encode(FanCommand frame) { return Json.Serialize(frame); }

    static string ReadLine(TextReader reader)
    {
        var line=new StringBuilder();
        for (;;)
        {
            int value=reader.Read();
            if (value<0) return null;
            if (value=='\n') return line.ToString();
            if (value=='\r') continue;
            if (line.Length>=MaximumLine) throw new InvalidDataException("Слишком длинная команда охлаждения.");
            line.Append((char)value);
        }
    }

    static void Write(TextWriter output,string type,string message)
    {
        try
        {
            lock (output)
            {
                output.WriteLine(type+" "+message.Replace('\r',' ').Replace('\n',' '));
                output.Flush();
            }
        }
        catch (IOException) { }
    }

    internal static int RunLease(IFanHardware gpu,int index,Process parent,TextReader input,TextWriter output)
    {
        var queue=new BlockingCollection<FanCommand>(1);
        var clock=Stopwatch.StartNew();
        var reader=new Thread(delegate()
        {
            try
            {
                string line;
                while ((line=ReadLine(input))!=null)
                {
                    var next=Json.Deserialize<FanCommand>(line);
                    if (next==null) break;
                    FanCommand ignored;
                    queue.TryTake(out ignored);
                    queue.TryAdd(next);
                }
            }
            catch (Exception e) { Write(output,"warning","Связь с окном охлаждения прервана. "+e.Message); }
            finally { queue.CompleteAdding(); }
        }) { IsBackground=true };
        reader.Start();
        FanLease lease=null;
        int exit=0;
        try
        {
            for (;;)
            {
                FanCommand frame;
                if (!queue.TryTake(out frame,LifetimeMilliseconds))
                {
                    if (!queue.IsAddingCompleted) Write(output,"warning","Управление остановлено. Окно охлаждения не отвечает.");
                    break;
                }
                if (queue.IsAddingCompleted || parent.HasExited) break;
                var curve=new FanCurve(frame.Points);
                if (lease==null) lease=new FanLease(gpu,index);
                int speed=lease.Apply(curve,frame.Temperature,frame.Delay,frame.Hysteresis,clock.ElapsedMilliseconds);
                Write(output,"active",speed.ToString(CultureInfo.InvariantCulture));
            }
        }
        catch (Exception e)
        {
            Write(output,"warning",e.Message);
            exit=1;
        }
        finally
        {
            if (lease!=null)
            {
                try { lease.Dispose(); }
                catch (Exception e) { Write(output,"error",e.Message); exit=2; }
            }
        }
        if (exit!=2) Write(output,"automatic","Управление sTools остановлено.");
        return exit;
    }

    internal static int Run(string[] args)
    {
        using (var output=new StreamWriter(Console.OpenStandardOutput(),new UTF8Encoding(false)) { AutoFlush=true })
        {
            try
            {
                int pid,index;
                if (args.Length!=4 || !Int32.TryParse(args[1],out pid) ||
                    !Int32.TryParse(args[3],out index) || index< -1 || index>15 ||
                    (!NvidiaFans.ValidId(args[2]) && !(index==0 && BoardRuntime.ValidId(args[2]))))
                    throw new ArgumentException("Неверные параметры управления охлаждением.");
                using (var parent=Process.GetProcessById(pid))
                using (var input=new StreamReader(Console.OpenStandardInput(),new UTF8Encoding(false)))
                {
                    if (parent.HasExited) return 1;
                    if(BoardRuntime.ValidId(args[2]))
                    {
                        using(var ownership=new Mutex(false,@"Local\sTools-BoardCooling"))
                        {
                            try
                            {
                                if(!ownership.WaitOne(0))throw new IOException("Охлаждением платы уже управляет другая сессия sTools.");
                            }
                            catch(AbandonedMutexException)
                            {
                                ownership.ReleaseMutex();
                                throw new IOException("Предыдущий сеанс охлаждения завершился аварийно. Проверьте прежний режим вентилятора.");
                            }
                            try{using(var board=new BoardFans())return RunLease(board.Open(args[2]),index,parent,input,output);}
                            finally{ownership.ReleaseMutex();}
                        }
                    }
                    using(var api=new NvidiaFans())return RunLease(api.Open(args[2]),index,parent,input,output);
                }
            }
            catch (Exception e) { Write(output,"warning",e.Message); return 1; }
        }
    }
}

sealed class FanControlProcess : IDisposable
{
    readonly Process process;
    readonly BlockingCollection<string> outgoing=new BlockingCollection<string>(1);
    readonly TaskHandle tasks;
    volatile string active="", warning="";
    volatile bool stopping;
    internal string Warning { get { return warning; } }
    internal string Speed { get { return active; } }
    internal bool Finished { get { return process.HasExited && tasks.ReadDone; } }
    internal bool Stopping { get { return stopping; } }

    sealed class TaskHandle
    {
        internal readonly Thread Writer, Reader;
        internal volatile bool ReadDone;
        internal TaskHandle(Thread writer,Thread reader) { Writer=writer; Reader=reader; }
    }

    internal FanControlProcess(FanTarget target)
    {
        if (!NvidiaFans.ValidId(target.Gpu) && !target.Board) throw new ArgumentException("Вентилятор недоступен.");
        using (var owner=Process.GetCurrentProcess())
        {
            var args="--fan-lease "+owner.Id.ToString(CultureInfo.InvariantCulture)+" "+target.Gpu+" "+
                target.Fan.ToString(CultureInfo.InvariantCulture);
            process=Process.Start(new ProcessStartInfo(Application.ExecutablePath,args) {
                UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,
                RedirectStandardOutput=true,StandardOutputEncoding=new UTF8Encoding(false)
            });
        }
        if (process==null) throw new InvalidOperationException("Не удалось запустить управление охлаждением.");
        tasks=new TaskHandle(new Thread(Write) { IsBackground=true },new Thread(Read) { IsBackground=true });
        tasks.Reader.Start();
        tasks.Writer.Start();
    }
    void Write()
    {
        try
        {
            using (var writer=process.StandardInput)
            {
                foreach (string message in outgoing.GetConsumingEnumerable())
                {
                    if (outgoing.IsAddingCompleted) break;
                    writer.WriteLine(message);
                    writer.Flush();
                }
            }
        }
        catch (Exception e)
        {
            if (!stopping) warning="Канал охлаждения недоступен. "+e.Message;
        }
    }
    void Read()
    {
        try
        {
            string line;
            while ((line=process.StandardOutput.ReadLine())!=null)
            {
                if (line.StartsWith("active ",StringComparison.Ordinal)) active=line.Substring(7);
                else if (line.StartsWith("warning ",StringComparison.Ordinal)) warning=line.Substring(8);
                else if (line.StartsWith("error ",StringComparison.Ordinal)) warning=line.Substring(6);
            }
            if (!stopping && warning.Length==0)
                warning="Контроллер охлаждения остановлен. Проверьте доступ к устройству.";
        }
        catch (Exception e) { if (!stopping) warning="Не удалось проверить состояние охлаждения. "+e.Message; }
        finally { tasks.ReadDone=true; }
    }
    internal void Update(FanCommand value)
    {
        if (stopping || Finished) return;
        string unused;
        outgoing.TryTake(out unused);
        outgoing.TryAdd(FanWorker.Encode(value));
    }
    internal void Stop()
    {
        if (stopping) return;
        stopping=true;
        outgoing.CompleteAdding();
    }
    public void Dispose()
    {
        Stop();
        if (tasks.Writer.Join(500) && process.WaitForExit(3400) && tasks.Reader.Join(200))
        {
            process.Dispose();
            outgoing.Dispose();
        }
        // Keep the worker alive if its hardware call is slow. It sees EOF and
        // returns the hardware to automatic mode when the driver responds.
    }
}
