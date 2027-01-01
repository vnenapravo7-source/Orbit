using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

sealed class Sensor
{
    internal string Id, Name, SourceId;
    internal bool Fan, Percent;
    internal bool HasReading=true;
    internal double Value;
    internal string Unit { get { return Fan?(Percent?"%":"об/мин"):"°C"; } }
    internal string TrendKey { get { return Id+"\n"+Unit; } }
    internal string Reading { get { return HasReading?Value.ToString(Fan?"F0":"F1")+" "+Unit:"Нет показаний"; } }
    public override string ToString() { return Name+"   "+Reading; }
}

sealed class SensorSample
{
    internal readonly List<Sensor> Data=new List<Sensor>();
    internal string Note;

    internal void Add(Sensor s)
    {
        if (s==null || Data.Count>=512 || String.IsNullOrWhiteSpace(s.Id) || s.Id.Length>512 || s.Id.Any(Char.IsControl) ||
            String.IsNullOrWhiteSpace(s.Name) || Double.IsNaN(s.Value) ||
            (s.Fan ? s.Value<0 || s.Value>100000 : s.Value< -50 || s.Value>150) || Data.Any(item=>item.Id==s.Id)) return;
        Data.Add(s);
    }

    void Query(string provider,string query,Func<ManagementObject,Sensor> parse)
    {
        try
        {
            using (var search=new ManagementObjectSearcher("root\\"+provider,query))
            {
                search.Options.Timeout=TimeSpan.FromSeconds(2);
                using (var hits=search.Get())
                foreach (ManagementObject item in hits) using(item)
                {
                    if (Data.Count>=512) return;
                    try { Add(parse(item)); }
                    catch (FormatException) { Note="Датчик вернул неверное значение."; }
                    catch (OverflowException) { Note="Значение датчика вне диапазона."; }
                }
            }
        }
        catch (ManagementException e)
        {
            if (e.ErrorCode==ManagementStatus.AccessDenied) Note="Нет доступа к показаниям Windows.";
            else if (e.ErrorCode!=ManagementStatus.InvalidClass && e.ErrorCode!=ManagementStatus.InvalidNamespace)
                Note="Датчики Windows недоступны. "+e.Message;
        }
        catch (UnauthorizedAccessException) { Note="Нет доступа к показаниям Windows."; }
        catch (COMException e) { Note="Не удалось прочитать датчики. "+e.Message; }
    }

    static SensorSample Monitor(string provider)
    {
        var sample=new SensorSample();
        sample.Query(provider,"SELECT * FROM Sensor WHERE SensorType='Temperature' OR SensorType='Fan'",m=>
            m["Value"]==null || m["Identifier"]==null ? null : new Sensor {
                Id=provider+":"+m["Identifier"], SourceId=Convert.ToString(m["Identifier"]),Name=m["Name"]+" · "+m["Parent"],
                Fan=(string)m["SensorType"]=="Fan",Value=Convert.ToDouble(m["Value"]) });
        return sample;
    }

    static SensorSample Zones()
    {
        var sample=new SensorSample();
        sample.Query("WMI","SELECT InstanceName,CurrentTemperature FROM MSAcpi_ThermalZoneTemperature",m=>
            m["CurrentTemperature"]==null || m["InstanceName"]==null ? null : new Sensor {
                Id="WMI:"+m["InstanceName"],Name="ACPI · "+m["InstanceName"],
                Value=Convert.ToDouble(m["CurrentTemperature"])/10-273.15 });
        if (sample.Data.Count==0)
            sample.Query("CIMV2","SELECT Name,Temperature FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation",m=>
                m["Temperature"]==null || m["Name"]==null ? null : new Sensor {
                    Id="Zone:"+m["Name"],Name="Зона · "+m["Name"],Value=Convert.ToDouble(m["Temperature"])-273.15 });
        return sample;
    }

    static SensorSample Disks()
    {
        var sample=new SensorSample();
        sample.Query(@"Microsoft\Windows\Storage","SELECT DeviceId,Temperature FROM MSFT_StorageReliabilityCounter",m=>
            m["Temperature"]==null || m["DeviceId"]==null || Convert.ToInt32(m["Temperature"])<=0 ? null :
                new Sensor { Id="Disk:"+m["DeviceId"],Name="Накопитель "+m["DeviceId"],Value=Convert.ToDouble(m["Temperature"]) });
        return sample;
    }

    static SensorSample SystemFans()
    {
        var sample=new SensorSample();
        sample.Query("CIMV2","SELECT DeviceID,Name,DesiredSpeed FROM Win32_Fan",m=>
            m["DeviceID"]==null ? null : new Sensor {
                Id="Win32Fan:"+m["DeviceID"],Name=(m["Name"]??m["DeviceID"])+" · цель ACPI",
                Fan=true,HasReading=m["DesiredSpeed"]!=null,Value=Convert.ToDouble(m["DesiredSpeed"]) });
        return sample;
    }

    internal static Func<SensorSample>[] Providers()
    {
        return new Func<SensorSample>[] {
            ()=>Monitor("LibreHardwareMonitor"), ()=>Monitor("OpenHardwareMonitor"), Zones, Disks, SystemFans,
            NvidiaReadings.Read, ReadBoard
        };
    }

    static SensorSample ReadBoard()
    {
        using(var board=new BoardFans())return board.Read();
    }
}

// One outstanding operation per provider. A blocked WMI or GPU call cannot
// stall the UI, hide a healthy provider, grow a queue or revive old data.
sealed class SensorFeed
{
    internal const int MaximumAge = 12000;
    readonly Func<SensorSample> read;
    Task<SensorSample> pending;
    long started=-1, received=-1;
    internal SensorSample Current { get; private set; }
    internal bool Pending { get { return pending!=null; } }
    internal SensorFeed(Func<SensorSample> provider) { read=provider; }

    internal bool Collect(long now)
    {
        bool changed=false;
        if (pending!=null && pending.IsCompleted)
        {
            try { Current=pending.GetAwaiter().GetResult() ?? new SensorSample(); }
            catch (Exception e)
            {
                Current=new SensorSample { Note=e is NotImplementedException || e is PlatformNotSupportedException ?
                    "Этот способ чтения датчиков недоступен." : "Не удалось получить показания. "+e.Message };
            }
            pending=null;
            received=started;
            changed=true;
        }
        if (received>=0 && (now<received || now-received>MaximumAge) ||
            Current==null && pending!=null && now-started>MaximumAge)
        {
            Current=new SensorSample { Note="Истекло время ожидания датчиков." };
            received=-1;
            changed=true;
        }
        return changed;
    }

    internal void Start(long now,bool force)
    {
        if (pending==null && (force || started<0 || now-started>=5000))
        {
            started=now;
            pending=Task.Run(read);
        }
    }

    internal static double? Temperature(IEnumerable<Sensor> data,HashSet<string> required,int mode)
    {
        var values=data.Where(s=>!s.Fan && (required.Count==0 || required.Contains(s.Id)))
            .GroupBy(s=>s.Id).Select(g=>g.First().Value).ToArray();
        return FanPreview.Mix(values,mode,required.Count);
    }
}

// Read-only NVML from the Windows system directory. There are deliberately no
// manual-policy or fan-write imports. The RPM API reports the driver's target,
// not a tachometer, so it must not be used to claim that a fan is spinning.
static class NvidiaReadings
{
    [StructLayout(LayoutKind.Sequential)]
    struct Rpm { internal uint Version,Index,Speed; }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern IntPtr LoadLibraryEx(string path,IntPtr file,int flags);
    [DllImport("kernel32.dll",CharSet=CharSet.Ansi,ExactSpelling=true)] static extern IntPtr GetProcAddress(IntPtr library,string function);
    [DllImport("kernel32.dll")] static extern bool FreeLibrary(IntPtr library);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Lifecycle();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Count(out uint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int ByIndex(uint index,out IntPtr device);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl,CharSet=CharSet.Ansi)] delegate int Label(IntPtr device,StringBuilder result,uint capacity);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Temperature(IntPtr device,uint type,out uint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Fans(IntPtr device,out uint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int ReadRpm(IntPtr device,ref Rpm state);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int ReadPercent(IntPtr device,uint index,out uint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int ReadLegacyPercent(IntPtr device,out uint value);

    static T Api<T>(IntPtr dll,string symbol) where T:class
    {
        IntPtr entry=GetProcAddress(dll,symbol);
        return entry==IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer(entry,typeof(T)) as T;
    }

    internal static void AddFans(SensorSample sample,string id,string label,uint? count,
        Func<uint,uint?> rpm,Func<uint,uint?> percent,Func<uint?> legacy)
    {
        if(count==0)return;
        int previous=sample.Data.Count;
        for(uint fan=0;fan<Math.Min(16u,count.GetValueOrDefault());fan++)
        {
            uint? rotations=rpm(fan);
            uint? value=rotations ?? percent(fan);
            if(value.HasValue)sample.Add(new Sensor {Id=id+"/fan"+fan,Name="Цель "+(fan+1)+" · "+label,
                Fan=true,Percent=!rotations.HasValue,Value=value.Value});
        }
        if(sample.Data.Count!=previous)return;
        uint? aggregate=legacy();
        if(aggregate.HasValue)sample.Add(new Sensor {Id=id+"/fan-target",Name="Цель · "+label,
            Fan=true,Percent=true,Value=aggregate.Value});
    }

    internal static SensorSample Read()
    {
        var sample=new SensorSample();
        if (Environment.OSVersion.Platform!=PlatformID.Win32NT) return sample;
        string path=Path.Combine(Environment.SystemDirectory,"nvml.dll");
        if (!Path.IsPathRooted(path) || !File.Exists(path)) return sample;
        const int searchSystem32=0x800;
        IntPtr dll=LoadLibraryEx(path,IntPtr.Zero,searchSystem32);
        if (dll==IntPtr.Zero) return sample;
        try
        {
            var init=Api<Lifecycle>(dll,"nvmlInit_v2");
            var close=Api<Lifecycle>(dll,"nvmlShutdown");
            var count=Api<Count>(dll,"nvmlDeviceGetCount_v2");
            var byIndex=Api<ByIndex>(dll,"nvmlDeviceGetHandleByIndex_v2");
            var uuid=Api<Label>(dll,"nvmlDeviceGetUUID");
            var name=Api<Label>(dll,"nvmlDeviceGetName");
            var temperature=Api<Temperature>(dll,"nvmlDeviceGetTemperature");
            var fans=Api<Fans>(dll,"nvmlDeviceGetNumFans");
            var rpm=Api<ReadRpm>(dll,"nvmlDeviceGetFanSpeedRPM");
            var percent=Api<ReadPercent>(dll,"nvmlDeviceGetFanSpeed_v2");
            var legacy=Api<ReadLegacyPercent>(dll,"nvmlDeviceGetFanSpeed");
            if (init==null || close==null || count==null || byIndex==null || uuid==null || init()!=0) return sample;
            try
            {
                uint cards;
                if (count(out cards)!=0) return sample;
                for (uint i=0;i<Math.Min(cards,32u);++i)
                {
                    IntPtr gpu;
                    if (byIndex(i,out gpu)!=0 || gpu==IntPtr.Zero) continue;
                    var text=new StringBuilder(128);
                    if (uuid(gpu,text,128)!=0 || text.Length==0) continue;
                    string id="NVML:"+text;
                    text.Clear();
                    string label=name!=null && name(gpu,text,128)==0 ? text.ToString() : "NVIDIA";
                    if (cards>1) label="GPU "+(i+1)+" · "+label;
                    uint value;
                    if (temperature!=null && temperature(gpu,0,out value)==0 && value>0)
                        sample.Add(new Sensor { Id=id, Name=label, Value=value });
                    uint total;
                    uint? fanCount=fans!=null && fans(gpu,out total)==0?(uint?)total:null;
                    AddFans(sample,id,label,fanCount,fan=>{
                        var info=new Rpm { Version=0x0100000c,Index=fan };
                        return rpm!=null && rpm(gpu,ref info)==0?(uint?)info.Speed:null;
                    },fan=>{
                        uint speed;
                        return percent!=null && percent(gpu,fan,out speed)==0?(uint?)speed:null;
                    },()=>{
                        uint speed;
                        return legacy!=null && legacy(gpu,out speed)==0?(uint?)speed:null;
                    });
                }
            }
            finally { close(); }
        }
        finally { FreeLibrary(dll); }
        return sample;
    }
}
