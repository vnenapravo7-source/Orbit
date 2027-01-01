using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

sealed class FanTarget
{
    internal readonly string Gpu, Label;
    internal readonly int Fan;
    internal bool Board { get {return BoardRuntime.ValidId(Gpu);} }
    internal FanTarget(string gpu, string label, int fan) { Gpu=gpu; Label=label; Fan=fan; }
    public override string ToString()
    {
        return Board?Label:Fan < 0 ? Label+" · Все вентиляторы" : Label+" · Вентилятор "+(Fan+1);
    }
    internal string Key { get {return KeyFor(Gpu,Fan);} }
    internal static string KeyFor(string device,int fan) { return device+"|"+fan.ToString(CultureInfo.InvariantCulture); }
    internal static bool Valid(string device,int fan)
    {
        return NvidiaFans.ValidId(device) && fan>=-1 && fan<=15 || fan==0 && BoardRuntime.ValidId(device);
    }
    internal bool Overlaps(FanTarget other) { return Gpu==other.Gpu && (Fan==other.Fan || Fan<0 || other.Fan<0); }
    internal bool Same(FanTarget other) { return other!=null && Gpu==other.Gpu && Fan==other.Fan; }
}

interface IFanHardware
{
    int Count { get; }
    int Minimum { get; }
    int Maximum { get; }
    int Temperature();
    bool Automatic(int fan);
    void Set(int fan,int value);
    void Restore(int fan);
}

sealed class NvidiaFans : IDisposable
{
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern IntPtr LoadLibraryEx(string path,IntPtr file,int flags);
    [DllImport("kernel32.dll",CharSet=CharSet.Ansi,ExactSpelling=true)]
    static extern IntPtr GetProcAddress(IntPtr library,string function);
    [DllImport("kernel32.dll")] static extern bool FreeLibrary(IntPtr library);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Lifecycle();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int DeviceCount(out uint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int ByIndex(uint index,out IntPtr device);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl,CharSet=CharSet.Ansi)]
    delegate int ByUuid([MarshalAs(UnmanagedType.LPStr)] string uuid,out IntPtr device);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl,CharSet=CharSet.Ansi)]
    delegate int Text(IntPtr device,StringBuilder value,uint capacity);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int FanCount(IntPtr device,out uint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Range(IntPtr device,out uint min,out uint max);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int ReadSlot(IntPtr device,uint slot,out uint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int WriteSlot(IntPtr device,uint slot,uint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int ResetSlot(IntPtr device,uint slot);

    readonly IntPtr library;
    readonly Lifecycle shutdown;
    readonly DeviceCount count;
    readonly ByIndex byIndex;
    readonly ByUuid byUuid;
    readonly Text uuid,name;
    readonly FanCount fans;
    readonly Range range;
    readonly ReadSlot temperature,policy;
    readonly WriteSlot set;
    readonly ResetSlot restore;
    bool initialized;

    static T Api<T>(IntPtr dll,string symbol) where T:class
    {
        var entry=GetProcAddress(dll,symbol);
        if (entry==IntPtr.Zero)
            throw new NotSupportedException("В драйвере NVIDIA отсутствует API управления вентиляторами.");
        return (T)(object)Marshal.GetDelegateForFunctionPointer(entry,typeof(T));
    }

    internal NvidiaFans()
    {
        string path=Path.Combine(Environment.SystemDirectory,"nvml.dll");
        if (!Path.IsPathRooted(path) || !File.Exists(path))
            throw new NotSupportedException("Драйвер NVIDIA с библиотекой NVML недоступен.");
        library=LoadLibraryEx(path,IntPtr.Zero,0x800);
        if (library==IntPtr.Zero)
            throw new NotSupportedException("Не удалось открыть системную библиотеку NVIDIA NVML.");
        try
        {
            var init=Api<Lifecycle>(library,"nvmlInit_v2");
            shutdown=Api<Lifecycle>(library,"nvmlShutdown");
            count=Api<DeviceCount>(library,"nvmlDeviceGetCount_v2");
            byIndex=Api<ByIndex>(library,"nvmlDeviceGetHandleByIndex_v2");
            byUuid=Api<ByUuid>(library,"nvmlDeviceGetHandleByUUID");
            uuid=Api<Text>(library,"nvmlDeviceGetUUID");
            name=Api<Text>(library,"nvmlDeviceGetName");
            fans=Api<FanCount>(library,"nvmlDeviceGetNumFans");
            range=Api<Range>(library,"nvmlDeviceGetMinMaxFanSpeed");
            temperature=Api<ReadSlot>(library,"nvmlDeviceGetTemperature");
            policy=Api<ReadSlot>(library,"nvmlDeviceGetFanControlPolicy_v2");
            set=Api<WriteSlot>(library,"nvmlDeviceSetFanSpeed_v2");
            restore=Api<ResetSlot>(library,"nvmlDeviceSetDefaultFanSpeed_v2");
            Check(init(),"Открытие NVML");
            initialized=true;
        }
        catch
        {
            FreeLibrary(library);
            throw;
        }
    }

    static void Check(int result,string operation)
    {
        if (result==0) return;
        string why=result==3 ? "не поддерживается" :
            result==4 ? "драйвер не дал разрешение" :
            result==15 ? "видеокарта недоступна" : "код NVIDIA "+result;
        throw new InvalidOperationException(operation+" · "+why+".");
    }

    internal static bool ValidId(string value)
    {
        return value!=null && Regex.IsMatch(value,@"\AGPU-[a-fA-F0-9-]{16,64}\z",RegexOptions.CultureInvariant);
    }

    internal FanTarget[] Targets()
    {
        var result=new List<FanTarget>();
        uint cards;
        Check(count(out cards),"Поиск видеокарт NVIDIA");
        for (uint index=0;index<Math.Min(cards,32u);index++)
        {
            IntPtr device;
            if (byIndex(index,out device)!=0 || device==IntPtr.Zero) continue;
            uint total, lower, upper, degrees;
            if (fans(device,out total)!=0 || total<1 || total>16 ||
                range(device,out lower,out upper)!=0 || lower>upper || upper<70 || upper>100 ||
                temperature(device,0,out degrees)!=0 || degrees<1 || degrees>115) continue;
            var id=new StringBuilder(128);
            if (uuid(device,id,128)!=0 || !ValidId(id.ToString())) continue;
            var label=new StringBuilder(128);
            if (name(device,label,128)!=0 || label.Length==0) label.Append("NVIDIA");
            var title=cards>1 ? "GPU "+(index+1)+" · "+label : label.ToString();
            var detected=new List<FanTarget>();
            for (int fan=0;fan<total;fan++)
            {
                uint state;
                if (policy(device,(uint)fan,out state)==0)
                    detected.Add(new FanTarget(id.ToString(),title,fan));
            }
            if (total>1 && detected.Count==total) result.Add(new FanTarget(id.ToString(),title,-1));
            result.AddRange(detected);
        }
        return result.ToArray();
    }

    internal IFanHardware Open(string id)
    {
        if (!ValidId(id)) throw new ArgumentException("Неверный идентификатор видеокарты.");
        IntPtr handle;
        Check(byUuid(id,out handle),"Подключение видеокарты");
        if (handle==IntPtr.Zero) throw new InvalidOperationException("Видеокарта недоступна.");
        return new Device(this,handle);
    }

    sealed class Device : IFanHardware
    {
        readonly NvidiaFans api;
        readonly IntPtr handle;
        public int Count { get; private set; }
        public int Minimum { get; private set; }
        public int Maximum { get; private set; }

        internal Device(NvidiaFans api,IntPtr handle)
        {
            this.api=api;
            this.handle=handle;
            uint total,lower,upper;
            Check(api.fans(handle,out total),"Определение вентиляторов");
            Check(api.range(handle,out lower,out upper),"Определение допустимых оборотов");
            if (total<1 || total>16 || lower>upper || upper<70 || upper>100)
                throw new NotSupportedException("Драйвер вернул неподдерживаемый диапазон оборотов.");
            Count=(int)total;
            Minimum=(int)lower;
            Maximum=(int)upper;
        }
        public int Temperature()
        {
            uint value;
            Check(api.temperature(handle,0,out value),"Измерение температуры GPU");
            if (value<1 || value>115) throw new InvalidDataException("Показание температуры GPU вне допустимого диапазона.");
            return (int)value;
        }
        public bool Automatic(int fan)
        {
            uint value;
            Check(api.policy(handle,(uint)fan,out value),"Чтение режима вентилятора "+(fan+1));
            return value==0;
        }
        public void Set(int fan,int value)
        {
            Check(api.set(handle,(uint)fan,(uint)value),"Установка оборотов вентилятора "+(fan+1));
        }
        public void Restore(int fan)
        {
            Check(api.restore(handle,(uint)fan),"Возврат автоматики вентилятора "+(fan+1));
        }
    }

    public void Dispose()
    {
        if (!initialized) return;
        initialized=false;
        try { shutdown(); }
        finally { FreeLibrary(library); }
    }
}
