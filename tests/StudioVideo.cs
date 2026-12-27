// Optional integration test. Build with /unsafe with camera/{MediaUi,StudioLink}.cs
// and studio/StudioInput.cs, then run as camera.exe, studio.exe, and a negative
// probe (any other name) in a private directory. No real device is opened.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;

static class StudioVideoTest
{
    static int connected,closed;
    static volatile string fault;
    static void Check(bool state,string text)
    {
        if(!state)throw new Exception(text);
    }
    static void Camera()
    {
        StudioLink link=null;
        link=new StudioLink((on,error)=>{
            if(error!=null)fault=error;
            else if(on){link.Update(1,false);Interlocked.Increment(ref connected);}
            else Interlocked.Increment(ref closed);
        });
        using(link)
        using(var image=new Bitmap(3840,2160))
        {
            using(var g=Graphics.FromImage(image))g.Clear(Color.OrangeRed);
            link.Update(1,false);
            link.Start();
            Console.WriteLine("Server ready");
            var clock=Stopwatch.StartNew();
            int video=0,sequence=0;
            long hide=-1;
            while(clock.ElapsedMilliseconds<18000 && Thread.VolatileRead(ref closed)<3)
            {
                if(fault!=null)throw new Exception(fault);
                if(hide>=0 && clock.ElapsedMilliseconds-hide>=260)
                {
                    link.Update(3,false);
                    hide=-1;
                }
                if(link.NeedsFrame)
                {
                    int number=Thread.VolatileRead(ref connected);
                    if(number>video){video=number;sequence=0;hide=-1;}
                    if(sequence++==6)
                    {
                        link.Update(2,true);
                        hide=clock.ElapsedMilliseconds;
                    }
                    else link.Offer(image,sequence<=6?1:3);
                }
                else Thread.Sleep(1);
            }
            Check(connected==3 && closed==3,"peer validation, expected 3 sessions, got "+connected+" / "+closed);
            Console.WriteLine("StudioVideo server OK");
        }
    }
    static void Studio()
    {
        int quality=0;
        foreach(Size inset in new[]{Size.Empty,new Size(384,270),new Size(768,540)})
        {
            Size expected=StudioVideo.Limit(++quality);
            using(var stream=new StudioInput(inset))
            {
                int count=0;
                bool black=false;
                var clock=Stopwatch.StartNew();
                while(clock.ElapsedMilliseconds<3500 && count<18)
                {
                    using(var frame=stream.Next())
                    {
                        var color=frame.GetPixel(frame.Width/2,frame.Height/2);
                        if(color.ToArgb()==Color.Black.ToArgb())
                        {
                            Check(count==6,"privacy transition "+quality+" #"+count);
                            black=true;
                            Thread.Sleep(10);
                        }
                        else
                        {
                            Check(frame.Size==expected,"incorrect size: "+frame.Size);
                            Check(color.ToArgb()==Color.OrangeRed.ToArgb(),"unexpected pixel: "+color);
                            count++;
                        }
                    }
                }
                Check(black && count==18,"no resume after privacy");
                Console.WriteLine("StudioVideo client {0} frames {1} ms {2}",expected,count,clock.ElapsedMilliseconds);
            }
            Thread.Sleep(100);
        }
    }
    public static void Main(string[] args)
    {
        if(args[1]=="server")Camera();
        else if(args[1]=="client")Studio();
        else
        {
            try{using(new StudioInput(Size.Empty))throw new Exception("Wrong client accepted");}
            catch(IOException ex){Console.WriteLine("Rejected unrecognised client: "+ex.GetBaseException().Message);}
        }
    }
}
