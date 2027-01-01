using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

// The hub supplies both anonymous pipes. No named endpoint, temporary file
// or network listener. The UI never waits for a pipe read or write.
sealed class QuickCamera
{
    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int id);
    [DllImport("kernel32.dll")] static extern uint GetFileType(IntPtr handle);
    internal static QuickCamera Connect(Control owner,Action<string> receive)
    {
        if(Environment.GetEnvironmentVariable("STOOLS_CAMERA_QUICK")!="1" ||
           Environment.OSVersion.Platform!=PlatformID.Win32NT ||
           GetFileType(GetStdHandle(-10))!=3 || GetFileType(GetStdHandle(-11))!=3)return null;
        return new QuickCamera(owner,receive,Console.OpenStandardInput(),Console.OpenStandardOutput());
    }

    readonly Queue<byte[]> replies=new Queue<byte[]>();
    byte[] pending;
    volatile bool closed;
    readonly Control owner;
    readonly Action<string> receive;
    readonly Stream input,output;
    internal QuickCamera(Control owner,Action<string> receive,Stream input,Stream output)
    {
        this.owner=owner;this.receive=receive;this.input=input;this.output=output;
        new Thread(Read){IsBackground=true}.Start();
        new Thread(Write){IsBackground=true}.Start();
    }
    void Read()
    {
        try
        {
            var line=new StringBuilder();
            int b;
            while(!closed && (b=input.ReadByte())>=0)
            {
                if(b=='\n')
                {
                    string command=line.ToString().TrimEnd('\r');
                    line.Clear();
                    // At most one command waiting for the UI.
                    owner.Invoke((Action)delegate{if(!closed)receive(command);});
                }
                else if(line.Length<32)line.Append((char)b);
                else break;
            }
        }
        catch(IOException e){Console.Error.WriteLine(e.Message);}
        catch(InvalidOperationException e){Console.Error.WriteLine(e.Message);}
        finally{Close();}
    }
    void Write()
    {
        try
        {
            while(true)
            {
                byte[] packet;
                lock(replies)
                {
                    while(!closed && replies.Count==0 && pending==null)Monitor.Wait(replies);
                    if(closed)return;
                    if(replies.Count!=0)packet=replies.Dequeue();
                    else{packet=pending;pending=null;}
                }
                output.Write(packet,0,packet.Length);
                output.Flush();
            }
        }
        catch(IOException e){Console.Error.WriteLine(e.Message);}
        finally{Close();}
    }
    internal void Close()
    {
        lock(replies)
        {
            if(closed)return;
            closed=true;pending=null;replies.Clear();Monitor.PulseAll(replies);
        }
        try{owner.BeginInvoke((Action)delegate{if(!owner.IsDisposed)receive(null);});}
        catch(InvalidOperationException){if(!owner.IsDisposed && owner.IsHandleCreated)throw;}
    }
    internal void Send(byte[] packet,bool frame)
    {
        lock(replies)
        {
            if(closed)return;
            if(frame)pending=packet;
            else
            {
                pending=null;
                if(replies.Count>=32){Close();return;}
                replies.Enqueue(packet);
            }
            Monitor.Pulse(replies);
        }
    }

    internal const int Width=960,Height=540,Bytes=Width*Height*3;
    internal static unsafe void Render(Bitmap filtered,byte[] dest,int offset)
    {
        // Composite cutouts on opaque black. Never copy RGB behind alpha=0.
        using(var target=new Bitmap(Width,Height,PixelFormat.Format32bppArgb))
        {
            using(var g=Graphics.FromImage(target))
            {
                g.Clear(Color.Black);
                double scale=Math.Min((double)Width/filtered.Width,(double)Height/filtered.Height);
                int w=Math.Max(1,(int)Math.Round(filtered.Width*scale));
                int h=Math.Max(1,(int)Math.Round(filtered.Height*scale));
                g.DrawImage(filtered,new Rectangle((Width-w)/2,(Height-h)/2,w,h));
            }
            var data=target.LockBits(new Rectangle(0,0,Width,Height),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
            try
            {
                for(int y=0;y<Height;y++)
                {
                    byte* p=(byte*)data.Scan0+y*data.Stride;
                    for(int x=0;x<Width;x++,p+=4)
                    {
                        dest[offset++]=p[2];dest[offset++]=p[1];dest[offset++]=p[0];
                    }
                }
            }
            finally{target.UnlockBits(data);}
        }
    }
}

partial class Tool
{
    QuickCamera quick;
    bool quickPreview,quickOwner,quickOriginal,quickReady;
    int quickTick;
    bool QuickOnly {get{return quickOwner && !Visible && broadcast==null && !SharingVideo;}}
    int QuickStatus()
    {
        if(hidden || quickOriginal)return 4;
        if(mode.SelectedIndex>0 && !personInstalled)return 2;
        if(mode.SelectedIndex==(int)Backdrop.Picture && (photos.SelectedIndex<0 ||
           !File.Exists(config.Photos[photos.SelectedIndex])))return 4;
        if(Selected(Effect.Framing) && Missing(Effect.Framing)>0)return 3;
        return !quickPreview?0:session==null?1:quickReady?0:6;
    }
    byte[] QuickPacket(int status,Bitmap filtered=null)
    {
        int count=filtered==null?0:QuickCamera.Bytes;
        string header=String.Format(CultureInfo.InvariantCulture,"Q {0} {1} {2} {3} {4} {5} {6} {7}\n",
            status,session==null?0:1,quickPreview?1:0,Selected(Effect.Framing)?1:0,
            mode.SelectedIndex==(int)Backdrop.Blur?blur.Value:0,boostBlur.Checked?diffusion.Value:-1,count,
            Selected(Effect.VideoMatte)?1:0);
        byte[] packet=new byte[header.Length+count];
        Encoding.ASCII.GetBytes(header,0,header.Length,packet,0);
        if(filtered!=null)QuickCamera.Render(filtered,packet,header.Length);
        return packet;
    }
    void QuickFrame(Bitmap filtered)
    {
        if(!quickPreview || quick==null || session==null || hidden || quickOriginal)return;
        int now=Environment.TickCount;
        if(quickReady && unchecked((uint)(now-quickTick))<125)return;
        quickReady=true;quickTick=now;
        if(QuickStatus()==0)quick.Send(QuickPacket(0,filtered),true);
    }
    void QuickReset()
    {
        quickReady=false;
        if(quick!=null)quick.Send(QuickPacket(QuickStatus()),false);
    }
    void QuickCommand(string command)
    {
        if(command==null)quick=null;
        int status;
        try{status=QuickAction(command);}
        catch(Exception ex){Console.Error.WriteLine(ex.GetBaseException().Message);status=1;}
        if(quick!=null)
        {
            // Exactly one acknowledgement per command. Unsolicited settings
            // and frames use Q and cannot release an in-flight privacy fence.
            var reply=QuickPacket(status);
            reply[0]=(byte)'A';
            quick.Send(reply,false);
        }
    }
    static bool QuickPercent(string text,out int value)
    {
        return Int32.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out value) &&
            value<=100 && text==value.ToString(CultureInfo.InvariantCulture);
    }
    int QuickAction(string command)
    {
        if(command==null || command=="preview=0")
        {
            if(quickPreview)
            {
                quickPreview=false;quickReady=false;
                if(QuickOnly)Disconnect();
                else if(session!=null)Configure(false,freshDisplay:true);
                quickOwner=false;
            }
        }
        else if(command=="preview=1")
        {
            if(session==null)
            {
                if(recovering || changing)return 1;
                int status=QuickStatus();
                if(status>=2 && status<=4)return status;
                // Never silently switch to another physical camera if a
                // previously selected device disappeared between sessions.
                string expected=DeviceId??config.DeviceId;
                applying=true;
                try
                {
                    RefreshDevices();
                    if(!start.Enabled || devices.SelectedIndex<0)return 1;
                    if(!String.IsNullOrEmpty(expected) && expected!=DeviceId)
                    {
                        devices.Set(new string[0],-1);
                        start.Enabled=false;
                        return 1;
                    }
                }
                finally{applying=false;}
                quickOwner=!Visible;
                quickPreview=true;
                StartCamera(0);
                if(session==null){quickPreview=quickOwner=false;return 1;}
            }
            else if(!quickPreview){quickPreview=true;Configure(false,freshDisplay:true);}
        }
        else if(command=="snapshot")
        {
            if(!quickPreview || !quickReady || session==null || hidden || quickOriginal)return QuickStatus();
            Snapshot(false);
        }
        else if(command=="rvm=0" || command=="rvm=1")
        {
            bool on=command=="rvm=1";
            if(on && Missing(Effect.VideoMatte)>0)return 7;
            if(Selected(Effect.VideoMatte)!=on)SetEffect(Effect.VideoMatte,on);
        }
        else if(command=="frame=0" || command=="frame=1")
        {
            bool on=command=="frame=1";
            if(on && Missing(Effect.Framing)>0)return 3;
            if(Selected(Effect.Framing)!=on)SetEffect(Effect.Framing,on);
        }
        else if(command.StartsWith("power=",StringComparison.Ordinal))
        {
            bool enabled=command!="power=off";
            int value=diffusion.Value;
            if(enabled && command!="power=on" && !QuickPercent(command.Substring(6),out value))return 5;
            if(enabled==boostBlur.Checked && value==diffusion.Value)return QuickStatus();
            applying=true;
            try
            {
                if(enabled)diffusion.Value=value;
                boostBlur.Checked=enabled;
            }
            finally{applying=false;}
            Changed(false);
        }
        else if(command.StartsWith("blur=",StringComparison.Ordinal))
        {
            int value=blur.Value;
            if(command!="blur=on" && (!QuickPercent(command.Substring(5),out value) ||
                value!=0 && value<5))return 5;
            if(value>0 && !personInstalled)return 2;
            if(value>0 && mode.SelectedIndex==(int)Backdrop.Blur && value==blur.Value)return QuickStatus();
            if(value>0 || mode.SelectedIndex==(int)Backdrop.Blur)
            {
                bool changeMode=value==0 || mode.SelectedIndex!=(int)Backdrop.Blur;
                applying=true;
                try
                {
                    if(value>0)blur.Value=value;
                    mode.SelectedIndex=(int)(value>0?Backdrop.Blur:Backdrop.Off);
                }
                finally{applying=false;}
                Changed(changeMode);
            }
        }
        else if(command!="info")return 5;
        return QuickStatus();
    }
}
