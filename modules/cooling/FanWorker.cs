using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Web.Script.Serialization;

sealed class FanCommand
{
    public string Device { get; set; }
    public int Fan { get; set; }
    internal string Key { get {return FanTarget.KeyFor(Device,Fan);} }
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
    internal const int MaximumChannels=32;
    const int MaximumLine=65536;
    static readonly JavaScriptSerializer Json=new JavaScriptSerializer { MaxJsonLength=MaximumLine, RecursionLimit=6 };

    internal static string Encode(FanCommand[] frame) { return Json.Serialize(frame); }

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

    internal static int RunLeases(Func<string,IFanHardware> open,Process parent,TextReader input,TextWriter output)
    {
        var queue=new BlockingCollection<FanCommand[]>(1);
        var clock=Stopwatch.StartNew();
        var reader=new Thread(delegate()
        {
            try
            {
                string line;
                while ((line=ReadLine(input))!=null)
                {
                    var next=Json.Deserialize<FanCommand[]>(line);
                    if (next==null) throw new InvalidDataException("Нет списка каналов.");
                    FanCommand[] ignored;
                    queue.TryTake(out ignored);
                    queue.TryAdd(next);
                }
            }
            catch (Exception e) { Write(output,"warning","Связь с окном охлаждения прервана. "+e.Message); }
            finally { queue.CompleteAdding(); }
        }) { IsBackground=true };
        reader.Start();
        var leases=new Dictionary<string,FanLease>(StringComparer.Ordinal);
        int exit=0;
        try
        {
            for (;;)
            {
                FanCommand[] frame;
                if (!queue.TryTake(out frame,LifetimeMilliseconds))
                {
                    if (!queue.IsAddingCompleted) Write(output,"warning","Управление остановлено. Окно охлаждения не отвечает.");
                    break;
                }
                if (queue.IsAddingCompleted || parent.HasExited) break;
                var keys=new HashSet<string>(StringComparer.Ordinal);
                if (frame.Length>MaximumChannels || frame.Any(command=>
                    command==null || !FanTarget.Valid(command.Device,command.Fan) || !keys.Add(command.Key)) ||
                    frame.GroupBy(command=>command.Device,StringComparer.Ordinal).Any(group=>
                        group.Count()>1 && group.Any(command=>command.Fan<0)))
                    throw new InvalidDataException("Управление остановлено. Неверный или пересекающийся набор вентиляторов.");

                foreach (string key in leases.Keys.Where(key=>!keys.Contains(key)).ToArray())
                {
                    leases[key].Dispose();
                    leases.Remove(key);
                    Write(output,"released",key);
                }
                foreach (var command in frame)
                {
                    var curve=new FanCurve(command.Points);
                    FanLease lease;
                    if (!leases.TryGetValue(command.Key,out lease))
                    {
                        lease=new FanLease(open(command.Device),command.Fan);
                        leases.Add(command.Key,lease);
                    }
                    int speed=lease.Apply(curve,command.Temperature,command.Delay,command.Hysteresis,clock.ElapsedMilliseconds);
                    Write(output,"active",command.Key+" "+speed.ToString(CultureInfo.InvariantCulture));
                }
            }
        }
        catch (Exception e)
        {
            Write(output,"warning",e.Message);
            exit=1;
        }
        finally
        {
            foreach (var lease in leases.Values)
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
                int pid;
                if (args.Length!=2 || !Int32.TryParse(args[1],out pid))
                    throw new ArgumentException("Неверные параметры управления охлаждением.");
                using (var parent=Process.GetProcessById(pid))
                using (var input=new StreamReader(Console.OpenStandardInput(),new UTF8Encoding(false)))
                using (var ownership=new Mutex(false,@"Local\sTools-BoardCooling"))
                {
                    if (parent.HasExited) return 1;
                    try
                    {
                        if (!ownership.WaitOne(0)) throw new IOException("Охлаждением уже управляет другая сессия sTools.");
                    }
                    catch (AbandonedMutexException)
                    {
                        ownership.ReleaseMutex();
                        throw new IOException("Предыдущий сеанс управления завершился аварийно. Проверьте прежний режим вентиляторов.");
                    }
                    BoardFans board=null;
                    NvidiaFans nvidia=null;
                    try
                    {
                        return RunLeases(id=>
                        {
                            if (BoardRuntime.ValidId(id))
                            {
                                if (board==null) board=new BoardFans();
                                return board.Open(id);
                            }
                            if (nvidia==null) nvidia=new NvidiaFans();
                            return nvidia.Open(id);
                        },parent,input,output);
                    }
                    finally
                    {
                        try { if (board!=null) board.Dispose(); }
                        finally
                        {
                            try { if (nvidia!=null) nvidia.Dispose(); }
                            finally { ownership.ReleaseMutex(); }
                        }
                    }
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
    readonly ConcurrentDictionary<string,string> speeds=new ConcurrentDictionary<string,string>(StringComparer.Ordinal);
    volatile string warning="";
    volatile bool stopping;
    internal string Warning { get { return warning; } }
    internal string Speed(FanTarget target)
    {
        string speed;
        return speeds.TryGetValue(target.Key,out speed)?speed:"";
    }
    internal bool Finished { get { return process.HasExited && tasks.ReadDone; } }
    internal bool Stopping { get { return stopping; } }

    sealed class TaskHandle
    {
        internal readonly Thread Writer, Reader;
        internal volatile bool ReadDone;
        internal TaskHandle(Thread writer,Thread reader) { Writer=writer; Reader=reader; }
    }

    internal FanControlProcess()
    {
        using (var owner=Process.GetCurrentProcess())
        {
            var args="--fan-lease "+owner.Id.ToString(CultureInfo.InvariantCulture);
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
                if (line.StartsWith("active ",StringComparison.Ordinal))
                {
                    int split=line.IndexOf(' ',7);
                    if (split>7) speeds[line.Substring(7,split-7)]=line.Substring(split+1);
                }
                else if (line.StartsWith("released ",StringComparison.Ordinal))
                {
                    string removed;
                    speeds.TryRemove(line.Substring(9),out removed);
                }
                else if (line.StartsWith("warning ",StringComparison.Ordinal)) warning=line.Substring(8);
                else if (line.StartsWith("error ",StringComparison.Ordinal)) warning=line.Substring(6);
            }
            if (!stopping && warning.Length==0)
                warning="Контроллер охлаждения остановлен. Проверьте доступ к устройству.";
        }
        catch (Exception e) { if (!stopping) warning="Не удалось проверить состояние охлаждения. "+e.Message; }
        finally { tasks.ReadDone=true; }
    }
    internal void Update(FanCommand[] value)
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
