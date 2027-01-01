using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using HidSharp;

// Corsair Lighting Node direct reports carry one component at a time.
// The software mode is volatile, and needs a periodic commit on Node Pro.
sealed class UsbLighting : IDisposable
{
    const int Vendor=0x1b1c, Core=0x0c1a, Pro=0x0c0b, OutputSize=65, InputSize=17;
    internal const int MaximumLeds=204;
    readonly object gate=new object();
    readonly Dictionary<string,Port> listed=new Dictionary<string,Port>(StringComparer.Ordinal);
    readonly Dictionary<string,ActiveDevice> active=new Dictionary<string,ActiveDevice>(StringComparer.Ordinal);
    Timer heartbeat;
    bool closed;

    sealed class Port
    {
        internal HidDevice Device;
        internal byte Channel;
    }
    sealed class ActiveDevice : IDisposable
    {
        internal HidStream Stream;
        internal readonly Dictionary<byte,int> Channels=new Dictionary<byte,int>();
        public void Dispose() { Stream.Dispose(); }
    }

    internal LightingBridge.Device[] List()
    {
        lock(gate)
        {
            if(closed)throw new ObjectDisposedException("UsbLighting");
            listed.Clear();
            var results=new List<LightingBridge.Device>();
            int number=0;
            foreach(var device in DeviceList.Local.GetHidDevices(Vendor).Where(d=>d.ProductID==Core || d.ProductID==Pro))
            {
                if(device.GetMaxOutputReportLength()!=OutputSize || device.GetMaxInputReportLength()!=InputSize)continue;
                int channels=device.ProductID==Pro?2:1;
                string model=device.ProductID==Pro?"Corsair Lighting Node Pro":"Corsair Lighting Node Core";
                number++;
                for(byte channel=0;channel<channels;channel++)
                {
                    string id=Guid.NewGuid().ToString("N");
                    listed.Add(id,new Port{Device=device,Channel=channel});
                    results.Add(new LightingBridge.Device{id=id,name=model+" "+number+" · канал "+(channel+1)});
                }
            }
            return results.ToArray();
        }
    }

    internal void Apply(string id,int leds,byte red,byte green,byte blue,int brightness,bool enabled)
    {
        lock(gate)
        {
            Port port;
            if(closed || id==null || !listed.TryGetValue(id,out port))
                throw new IOException("Обновите список USB-контроллеров.");
            string key=port.Device.DevicePath;
            ActiveDevice connection;
            try
            {
                if(!active.TryGetValue(key,out connection))
                {
                    HidStream varStream;
                    var options=new OpenConfiguration();
                    options.SetOption(OpenOption.Exclusive,true);
                    if(!port.Device.TryOpen(options,out varStream))
                        throw new IOException("Не удалось открыть USB-контроллер. Проверьте подключение и закройте другие программы подсветки.");
                    varStream.ReadTimeout=250;
                    varStream.WriteTimeout=250;
                    connection=new ActiveDevice{Stream=varStream};
                    active.Add(key,connection);
                }
                int previous;
                connection.Channels.TryGetValue(port.Channel,out previous);
                var reports=Reports(port.Channel,leds,red,green,blue,brightness,enabled,previous);
                connection.Channels[port.Channel]=leds;
                foreach(var report in reports)Send(connection,report);
                if(heartbeat==null)heartbeat=new Timer(KeepAlive,null,4000,4000);
            }
            catch
            {
                if(active.TryGetValue(key,out connection))
                {
                    active.Remove(key);
                    Release(connection);
                }
                throw;
            }
        }
    }

    void KeepAlive(object state)
    {
        if(!Monitor.TryEnter(gate))return;
        try
        {
            foreach(var key in active.Keys.ToArray())
            {
                var connection=active[key];
                try { Send(connection,Report(0x33,0xff)); }
                catch(Exception e)
                {
                    Trace.TraceWarning("Подсветка USB: "+e.Message);
                    active.Remove(key);
                    Release(connection);
                }
            }
        }
        finally { Monitor.Exit(gate); }
    }

    static void Send(ActiveDevice connection,byte[] report)
    {
        connection.Stream.Write(report,0,report.Length);
        var reply=new byte[InputSize];
        if(connection.Stream.Read(reply,0,reply.Length)!=InputSize || reply[0]!=0)
            throw new IOException("USB-контроллер не подтвердил команду подсветки.");
    }

    static void Release(ActiveDevice connection)
    {
        using(connection)
        {
            foreach(byte channel in connection.Channels.Keys)
            {
                try { Send(connection,Report(0x38,channel,1)); }
                catch(Exception e) { Trace.TraceWarning("Возврат подсветки USB: "+e.Message); }
            }
            try { Send(connection,Report(0x33,0xff)); }
            catch(Exception e) { Trace.TraceWarning("Возврат подсветки USB: "+e.Message); }
        }
    }

    public void Dispose()
    {
        lock(gate)
        {
            closed=true;
            if(heartbeat!=null)heartbeat.Dispose();
            foreach(var connection in active.Values)Release(connection);
            active.Clear();
            listed.Clear();
        }
    }

    static byte[] Report(byte action,byte port,byte parameter=0)
    {
        var bytes=new byte[OutputSize];
        bytes[1]=action;
        bytes[2]=port;
        bytes[3]=parameter;
        return bytes;
    }

    internal static byte[][] Reports(byte port,int leds,byte red,byte green,byte blue,int brightness,bool enabled,int previous=0)
    {
        if(port>1 || leds<1 || leds>MaximumLeds || previous<0 || previous>MaximumLeds || brightness<0 || brightness>100)
            throw new ArgumentOutOfRangeException("leds","Проверьте канал, число светодиодов и яркость.");
        if(!enabled)brightness=0;
        var values=new[]{red,green,blue};
        var reports=new List<byte[]> {Report(0x38,port,2)};
        int span=Math.Max(leds,previous);
        for(int start=0;start<span;start+=50)
        {
            int length=Math.Min(50,span-start);
            for(byte component=0;component<values.Length;component++)
            {
                byte[] bytes=Report(0x32,port,(byte)start);
                bytes[4]=(byte)length;
                bytes[5]=component;
                byte value=(byte)((values[component]*brightness+50)/100);
                for(int led=0;led<length && start+led<leds;led++)bytes[6+led]=value;
                reports.Add(bytes);
            }
        }
        reports.Add(Report(0x33,0xff));
        return reports.ToArray();
    }
}
