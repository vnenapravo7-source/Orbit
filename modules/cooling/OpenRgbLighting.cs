using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;

// OpenRGB SDK uses a little-endian ORGB header. Target v2, which has
// controller metadata and per-LED colors without newer optional extensions.
sealed class OpenRgbLighting
{
    const int Count=0, Controller=1, Version=40, ClientName=50, TopologyChanged=100,
        UpdateLeds=1050, DirectMode=1100, ProtocolVersion=2;
    const int MaxControllers=64, MaxPacket=1024*1024;
    readonly int port;
    readonly Dictionary<string,ControllerInfo> listed=new Dictionary<string,ControllerInfo>();

    internal OpenRgbLighting(int port=6742) { this.port=port; }

    internal LightingBridge.Device[] List()
    {
        listed.Clear();
        var discovered=new List<ControllerInfo>();
        using(var session=new Connection(port))
        {
            int count=session.Scalar(Count,new byte[0]);
            if(count<0 || count>MaxControllers)throw new IOException("Слишком много устройств OpenRGB.");
            for(int index=0;index<count;index++)
            {
                var info=session.GetController(index);
                discovered.Add(info);
            }
        }
        var result=new List<LightingBridge.Device>();
        foreach(var group in discovered.GroupBy(info=>info.Identity,StringComparer.Ordinal))
        {
            if(group.Count()!=1)continue;
            var info=group.Single();
            if(!info.Direct || info.Leds==0)continue;
            string id=Guid.NewGuid().ToString("N");
            listed.Add(id,info);
            result.Add(new LightingBridge.Device {id=id,name=info.Name});
        }
        return result.ToArray();
    }

    internal void Apply(string id,byte red,byte green,byte blue,int brightness,bool enabled)
    {
        ControllerInfo old;
        if(!listed.TryGetValue(id,out old) || brightness<0 || brightness>100)
            throw new IOException("Обновите список устройств OpenRGB.");
        if(!enabled)brightness=0;
        var color=new[]{Scale(red,brightness),Scale(green,brightness),Scale(blue,brightness), (byte)0};
        using(var session=new Connection(port))
        {
            int count=session.Scalar(Count,new byte[0]);
            if(count!=old.ControllerCount || old.Index>=count || !old.Same(session.GetController(old.Index)))
                throw new IOException("Список устройств OpenRGB изменился. Нажмите «Найти».");
            if(session.Pending)throw new IOException("Устройства OpenRGB изменились. Нажмите «Найти».");
            session.Send(old.Index,DirectMode,new byte[0]);
            var payload=new byte[6+4*old.Leds];
            Buffer.BlockCopy(BitConverter.GetBytes(payload.Length),0,payload,0,4);
            Buffer.BlockCopy(BitConverter.GetBytes((ushort)old.Leds),0,payload,4,2);
            for(int led=0;led<old.Leds;led++)Buffer.BlockCopy(color,0,payload,6+4*led,4);
            session.Send(old.Index,UpdateLeds,payload);
            var current=session.GetController(old.Index);
            if(!old.Same(current) || !current.Matches(color))
                throw new IOException("OpenRGB не подтвердил цвет. Обновите список устройств.");
        }
    }

    static byte Scale(byte value,int brightness) { return (byte)((value*brightness+50)/100); }

    sealed class ControllerInfo
    {
        internal readonly string Name;
        internal readonly string Identity;
        internal readonly int Index,Leds,ControllerCount;
        internal readonly bool Direct;
        readonly byte[] colors;

        internal ControllerInfo(int index,int total,byte[] packet,int version)
        {
            Index=index;ControllerCount=total;
            using(var reader=new BinaryReader(new MemoryStream(packet,false),Encoding.UTF8))
            {
                if(reader.ReadInt32()!=packet.Length)throw Invalid();
                int type=reader.ReadInt32();
                Name=ReadString(reader);
                string vendor=version>=1?ReadString(reader):"";
                string description=ReadString(reader), firmware=ReadString(reader);
                string serial=ReadString(reader), location=ReadString(reader);
                Identity=String.Join("\0",new[]{type.ToString(),Name,vendor,description,firmware,serial,location});
                int modes=reader.ReadUInt16();
                reader.ReadInt32(); // Active mode.
                for(int i=0;i<modes;i++)
                {
                    string name=ReadString(reader);
                    reader.ReadInt32();
                    int flags=reader.ReadInt32();
                    ReadBytes(reader,24);
                    int colorMode=reader.ReadInt32();
                    Direct|=name.Equals("Direct",StringComparison.OrdinalIgnoreCase) && (flags&32)!=0 && colorMode==1;
                    ReadBytes(reader,4*reader.ReadUInt16());
                }
                int zones=reader.ReadUInt16();
                for(int i=0;i<zones;i++)
                {
                    ReadString(reader);
                    ReadBytes(reader,16);
                    ReadBytes(reader,reader.ReadUInt16());
                }
                Leds=reader.ReadUInt16();
                for(int i=0;i<Leds;i++)
                {
                    ReadString(reader);
                    reader.ReadInt32();
                }
                int count=reader.ReadUInt16();
                if(count!=Leds)throw Invalid();
                colors=ReadBytes(reader,4*count);
                if(reader.BaseStream.Position!=reader.BaseStream.Length)throw Invalid();
            }
        }

        internal bool Same(ControllerInfo other)
        {
            return other.Direct && Leds==other.Leds && Identity==other.Identity;
        }
        internal bool Matches(byte[] rgb)
        {
            for(int i=0;i<colors.Length;i+=4)
                if(colors[i]!=rgb[0] || colors[i+1]!=rgb[1] || colors[i+2]!=rgb[2])return false;
            return true;
        }
    }

    static byte[] ReadBytes(BinaryReader reader,int length)
    {
        byte[] bytes=reader.ReadBytes(length);
        if(bytes.Length!=length)throw Invalid();
        return bytes;
    }
    static string ReadString(BinaryReader reader)
    {
        byte[] bytes=ReadBytes(reader,reader.ReadUInt16());
        return Encoding.UTF8.GetString(bytes).TrimEnd('\0');
    }
    static IOException Invalid() { return new IOException("OpenRGB вернул некорректный ответ."); }

    sealed class Connection : IDisposable
    {
        readonly TcpClient client=new TcpClient(AddressFamily.InterNetwork);
        readonly Stopwatch elapsed=Stopwatch.StartNew();
        readonly NetworkStream stream;
        readonly int version;
        int count;
        internal bool Pending { get {return stream.DataAvailable;} }

        internal Connection(int port)
        {
            try
            {
                var connecting=client.ConnectAsync(IPAddress.Loopback,port);
                if(!connecting.Wait(750))throw new IOException("Локальный SDK-сервер OpenRGB не отвечает.");
                stream=client.GetStream();
                version=Math.Min(ProtocolVersion,Scalar(Version,BitConverter.GetBytes(ProtocolVersion)));
                if(version<1)throw new IOException("Нужен SDK-сервер OpenRGB с протоколом версии 1 или новее.");
                Send(0,ClientName,Encoding.UTF8.GetBytes("sTools\0"));
            }
            catch(AggregateException e)
            {
                client.Close();
                throw new IOException("Запустите SDK-сервер OpenRGB на этом компьютере.",e.GetBaseException());
            }
            catch { client.Close(); throw; }
        }

        internal int Scalar(int action,byte[] request)
        {
            byte[] data=Ask(0,action,request);
            if(data.Length!=4)throw Invalid();
            int value=BitConverter.ToInt32(data,0);
            if(action==Count)count=value;
            return value;
        }

        internal ControllerInfo GetController(int index)
        {
            return new ControllerInfo(index,count,Ask(index,Controller,BitConverter.GetBytes(version)),version);
        }

        byte[] Ask(int index,int action,byte[] request)
        {
            Send(index,action,request);
            byte[] header=Read(16);
            if(header[0]!=79 || header[1]!=82 || header[2]!=71 || header[3]!=66)throw Invalid();
            int response=BitConverter.ToInt32(header,8);
            if(response==TopologyChanged)throw new IOException("Устройства OpenRGB изменились. Нажмите «Найти».");
            int size=BitConverter.ToInt32(header,12);
            if(size<0 || size>MaxPacket || response!=action || BitConverter.ToInt32(header,4)!=index)throw Invalid();
            return Read(size);
        }

        internal void Send(int index,int action,byte[] payload)
        {
            using(var buffer=new MemoryStream())
            using(var writer=new BinaryWriter(buffer))
            {
                writer.Write(new byte[]{79,82,71,66});
                writer.Write(index);
                writer.Write(action);
                writer.Write(payload.Length);
                writer.Write(payload);
                byte[] packet=buffer.ToArray();
                stream.WriteTimeout=Remaining();
                stream.Write(packet,0,packet.Length);
            }
        }

        byte[] Read(int size)
        {
            var data=new byte[size];
            for(int offset=0;offset<size;)
            {
                stream.ReadTimeout=Remaining();
                int read=stream.Read(data,offset,size-offset);
                if(read==0)throw Invalid();
                offset+=read;
            }
            return data;
        }

        int Remaining()
        {
            long left=4000-elapsed.ElapsedMilliseconds;
            if(left<=0)throw new IOException("Локальный SDK-сервер OpenRGB слишком долго отвечает.");
            return (int)left;
        }

        public void Dispose() { client.Close(); }
    }
}
