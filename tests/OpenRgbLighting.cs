using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

static class OpenRgbLightingTest
{
    static void Check(bool success,string context)
    {
        if(!success)throw new Exception("OpenRGB SDK · "+context);
    }

    static void StringField(BinaryWriter writer,string value)
    {
        byte[] text=Encoding.UTF8.GetBytes(value+"\0");
        writer.Write((ushort)text.Length);
        writer.Write(text);
    }

    static byte[] Controller(string serial,byte[] colors,bool direct)
    {
        using(var stream=new MemoryStream())
        using(var writer=new BinaryWriter(stream))
        {
            writer.Write(0);
            writer.Write(0);
            foreach(string text in new[]{"Test board","Vendor","Description","1.0",serial,"USB port"})StringField(writer,text);
            writer.Write((ushort)1);
            writer.Write(0);
            StringField(writer,direct?"Direct":"Breathe");
            writer.Write(0);
            writer.Write(direct?32:64);
            for(int i=0;i<6;i++)writer.Write(0);
            writer.Write(direct?1:2);
            writer.Write((ushort)(direct?0:1));
            if(!direct)writer.Write(0u);
            writer.Write((ushort)1);
            StringField(writer,"Case");
            writer.Write(1);writer.Write(2);writer.Write(2);writer.Write(2);
            writer.Write((ushort)0);
            writer.Write((ushort)2);
            StringField(writer,"LED 1");writer.Write(1);
            StringField(writer,"LED 2");writer.Write(2);
            writer.Write((ushort)2);
            writer.Write(colors);
            stream.Position=0;
            writer.Write((int)stream.Length);
            return stream.ToArray();
        }
    }

    static byte[] Request(BinaryReader input,int expectedAction)
    {
        Check(Encoding.ASCII.GetString(input.ReadBytes(4))=="ORGB","request signature");
        Check(input.ReadInt32()==0 && input.ReadInt32()==expectedAction,"request target and command");
        int length=input.ReadInt32();
        Check(length>=0 && length<=64,"request length");
        byte[] data=input.ReadBytes(length);
        Check(data.Length==length,"complete request");
        return data;
    }

    static void Reply(BinaryWriter writer,int action,byte[] data)
    {
        writer.Write(Encoding.ASCII.GetBytes("ORGB"));
        writer.Write(0);writer.Write(action);writer.Write(data.Length);
        writer.Flush();
        foreach(byte value in data)writer.Write(value);
        writer.Flush();
    }

    static void Exchange(TcpListener listener,string serial,byte[] expected=null,bool direct=true,bool changed=false)
    {
        using(var client=listener.AcceptTcpClient())
        using(var stream=client.GetStream())
        using(var input=new BinaryReader(stream,Encoding.UTF8,true))
        using(var output=new BinaryWriter(stream,Encoding.UTF8,true))
        {
            stream.ReadTimeout=5000;
            Check(BitConverter.ToInt32(Request(input,40),0)==2,"negotiates backwards-compatible protocol");
            Reply(output,40,BitConverter.GetBytes(4));
            Check(Encoding.UTF8.GetString(Request(input,50))=="sTools\0","identifies sTools client");
            Request(input,0);
            Reply(output,0,BitConverter.GetBytes(1));
            Check(BitConverter.ToInt32(Request(input,1),0)==2,"requests controller in negotiated format");
            if(changed)Reply(output,100,new byte[0]);
            else Reply(output,1,Controller(serial,new byte[8],direct));
            if(expected==null)
            {
                Check(stream.ReadByte()==-1,"no writes during discovery or on stale topology");
                return;
            }
            if(!direct)
            {
                var mode=Request(input,1101);
                Check(BitConverter.ToInt32(mode,0)==mode.Length && BitConverter.ToInt32(mode,4)==0,
                    "uses the advertised mode index");
                Check(mode.Skip(mode.Length-4).SequenceEqual(expected),"sets the mode-specific color");
                Request(input,1);
                Reply(output,1,Controller(serial,new byte[8],false));
                return;
            }
            Check(Request(input,1100).Length==0,"enables direct mode");
            var update=Request(input,1050);
            Check(BitConverter.ToInt32(update,0)==update.Length && BitConverter.ToUInt16(update,4)==2,
                "sends correct update size and LED count");
            Check(update.Skip(6).SequenceEqual(expected),"scales color and applies it to both LEDs");
            Request(input,1);
            Reply(output,1,Controller(serial,expected,true));
        }
    }

    static void Reject(Action action)
    {
        try{action();}
        catch(IOException){return;}
        throw new Exception("OpenRGB accepted a stale device.");
    }

    internal static void Run()
    {
        var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        try
        {
            int port=((IPEndPoint)listener.LocalEndpoint).Port;
            var server=Task.Run(delegate
            {
                Exchange(listener,"serial");
                Exchange(listener,"serial",new byte[]{100,20,127,0,100,20,127,0});
                Exchange(listener,"serial",new byte[8]);
                Exchange(listener,"replacement");
                Exchange(listener,"serial",changed:true);
                Exchange(listener,"serial",direct:false);
                Exchange(listener,"serial",new byte[]{100,20,127,0},direct:false);
            });
            var lighting=new OpenRgbLighting(port);
            var controller=lighting.List().Single();
            Check(controller.name=="Test board","device discovered by name");
            lighting.Apply(controller.id,200,40,254,50,true);
            lighting.Apply(controller.id,200,40,254,50,false);
            Reject(()=>lighting.Apply(controller.id,200,40,254,50,true));
            Reject(()=>lighting.Apply(controller.id,200,40,254,50,true));
            controller=lighting.List().Single();
            Check(!controller.Direct && controller.Effects.Single().Name=="Breathe","discovers effects without Direct");
            lighting.Apply(controller.id,200,40,254,50,true,controller.Effects.Single());
            Check(server.Wait(6000),"SDK fixture completed");
            Console.WriteLine("OpenRGB SDK tests passed");
        }
        finally{listener.Stop();}
    }
}
