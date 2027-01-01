using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.PawnIo;

static class BoardRuntime
{
    const string Prefix="sTools.Cooling.Runtime.";
    static readonly Dictionary<string,Assembly> loaded=new Dictionary<string,Assembly>(StringComparer.OrdinalIgnoreCase);

    internal static void Register()
    {
        AppDomain.CurrentDomain.AssemblyResolve+=Resolve;
    }

    static Assembly Resolve(object sender,ResolveEventArgs args)
    {
        var owner=typeof(BoardRuntime).Assembly;
        var requested=new AssemblyName(args.Name);
        string name=requested.Name;
        // The CLR can omit RequestingAssembly (for example during reflection).
        // Only assemblies embedded by the cooling build can be resolved here.
        if(!owner.GetManifestResourceNames().Contains(Prefix+name+".dll"))return null;
        lock(loaded)
        {
            Assembly assembly;
            if(loaded.TryGetValue(name,out assembly))return assembly;
            using(var stream=owner.GetManifestResourceStream(Prefix+name+".dll"))
            {
                if(stream==null)return null;
                using(var bytes=new MemoryStream())
                {
                    stream.CopyTo(bytes);
                    assembly=Assembly.Load(bytes.ToArray());
                    loaded.Add(name,assembly);
                    return assembly;
                }
            }
        }
    }

    internal static bool ValidId(string id)
    {
        return id!=null && Regex.IsMatch(id,@"\Aboard:/[a-zA-Z0-9._:/-]{1,250}\z",RegexOptions.CultureInvariant);
    }
}

sealed class BoardFans : IDisposable
{
    readonly Computer computer;
    readonly List<IHardware> hardware=new List<IHardware>();
    internal bool BoardAccess { get; private set; }

    // The upstream controller sends the saved duty when entering Software
    // mode, before it sends the requested duty. Start that transition at 100%.
    internal sealed class Settings : ISettings
    {
        public bool Contains(string name){return false;}
        public string GetValue(string name,string fallback)
        {
            return name.EndsWith("/control/value",StringComparison.Ordinal)?"100":fallback;
        }
        public void SetValue(string name,string value){}
        public void Remove(string name){}
    }

    internal BoardFans()
    {
        BoardAccess=PawnIo.IsInstalled;
        computer=new Computer(new Settings()){IsMotherboardEnabled=BoardAccess,IsControllerEnabled=true,IsCpuEnabled=true};
        try
        {
            computer.Open();
            foreach(var device in computer.Hardware)Collect(device);
        }
        catch(Exception openError)
        {
            try{computer.Close();}
            catch(Exception closeError){throw new AggregateException(openError,closeError);}
            throw;
        }
    }
    void Collect(IHardware device)
    {
        hardware.Add(device);
        foreach(var child in device.SubHardware)Collect(child);
    }
    IEnumerable<ISensor> ControlSensors()
    {
        return hardware.Where(d=>d.HardwareType!=HardwareType.Cpu)
            .SelectMany(d=>d.Sensors).Where(s=>s.SensorType==SensorType.Control && s.Control!=null &&
                s.Control.MinSoftwareValue>=0 && s.Control.MinSoftwareValue<=100 && s.Control.MaxSoftwareValue==100 &&
                BoardRuntime.ValidId("board:"+s.Identifier));
    }
    static bool IsTemperature(ISensor sensor)
    {
        return sensor.SensorType==SensorType.Temperature &&
            sensor.Name.IndexOf("Distance to TjMax",StringComparison.OrdinalIgnoreCase)<0;
    }
    internal FanTarget[] Targets()
    {
        foreach(var device in hardware)device.Update();
        return ControlSensors().GroupBy(s=>s.Identifier.ToString(),StringComparer.Ordinal)
            .Where(g=>g.Count()==1).Select(g=>{
                var s=g.Single();
                return new FanTarget("board:"+g.Key,s.Hardware.Name+" · "+s.Name,0);
            }).ToArray();
    }
    internal SensorSample Read()
    {
        foreach(var device in hardware)device.Update();
        var sample=new SensorSample();
        foreach(var device in hardware)
        foreach(var s in device.Sensors)
        {
            bool fan=s.SensorType==SensorType.Fan;
            if(!fan && (!IsTemperature(s) || !s.Value.HasValue))continue;
            string id=s.Identifier.ToString();
            sample.Add(new global::Sensor{Id="LibreHardwareMonitor:"+id,SourceId=id,Name=s.Name+" · "+device.Name,
                Fan=fan,HasReading=s.Value.HasValue,Value=s.Value.GetValueOrDefault()});
        }
        if(!BoardAccess)sample.Note="Для каналов материнской платы нужен подписанный драйвер PawnIO.";
        return sample;
    }
    internal IFanHardware Open(string id)
    {
        foreach(var device in hardware)device.Update();
        var sensors=ControlSensors().Where(s=>"board:"+s.Identifier==id).Take(2).ToArray();
        if(sensors.Length!=1)throw new IOException("Канал вентилятора больше не доступен.");
        return new Channel(this,sensors[0].Control);
    }
    public void Dispose(){computer.Close();}

    sealed class Channel : IFanHardware
    {
        readonly BoardFans owner;
        readonly IControl output;
        bool touched;
        internal Channel(BoardFans owner,IControl output){this.owner=owner;this.output=output;}
        public int Count { get {return 1;} }
        public int Minimum { get {return (int)Math.Ceiling(output.MinSoftwareValue);} }
        public int Maximum { get {return (int)Math.Floor(output.MaxSoftwareValue);} }
        public int Temperature()
        {
            CheckOtherControllers();
            var cpus=owner.hardware.Where(hw=>hw.HardwareType==HardwareType.Cpu).ToArray();
            foreach(var cpu in cpus)cpu.Update();
            var temperatures=cpus.SelectMany(cpu=>cpu.Sensors)
                .Where(s=>IsTemperature(s) && s.Value.HasValue && s.Value>=1 && s.Value<=115)
                .Select(s=>s.Value.Value).ToArray();
            return temperatures.Length==0?-1:(int)Math.Ceiling(temperatures.Max());
        }
        public bool Automatic(int slot){return output.ControlMode!=ControlMode.Software;}
        static void CheckOtherControllers()
        {
            foreach(string name in new[]{"FanControl","LibreHardwareMonitor","OpenHardwareMonitor"})
            {
                var running=Process.GetProcessesByName(name);
                foreach(var process in running)process.Dispose();
                if(running.Length>0)throw new IOException("Управление остановлено. Закройте "+name+".");
            }
        }
        public void Set(int slot,int value)
        {
            touched=true;
            output.SetSoftware(value);
        }
        public void Restore(int slot)
        {
            if(touched)output.SetDefault();
        }
    }
}
