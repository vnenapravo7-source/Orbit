using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

// In-memory camera and microphone inputs only. Never open a physical device,
// create a named pipe, toggle Windows audio, or send an actual capture command.
sealed class GestureTests
{
    static int checks;
    static void Check(bool ok,string name)
    {
        if(!ok)throw new Exception(name);
        checks++;
    }

    static HandDetection Hand(float x=.42f,float y=.5f)
    {
        return new HandDetection{X=x,Y=y,Span=.15f,Upright=.95f,Confidence=.97f};
    }
    sealed class Feed
    {
        internal readonly GestureStream Track;
        internal readonly List<GestureInfo> Feedback=new List<GestureInfo>();
        internal readonly List<Pose> Queue=new List<Pose>();
        internal long Now;
        internal bool Hidden,Lens;
        internal HandActions Mask;
        internal Feed(HandActions mask,bool black=false,bool cover=false)
        {
            Track=new GestureStream(p=>Queue.Add(p),()=>Queue.Add(Pose.Cover),v=>Feedback.Add(v));
            Options(mask,black,cover);
        }
        internal void Options(HandActions mask,bool black,bool cover=false)
        {
            Mask=mask;Hidden=black;Lens=cover;
            Track.Configure(Mask,Hidden,Lens,Now);
        }
        internal void Move(Pose pose,float x=.42f,int age=0,int step=75)
        {
            Track.Observe(pose,Hand(x),pose!=Pose.None,Now-age,Now);
            Now+=step;
        }
        internal void Hold(Pose pose,int count=17,int step=75)
        {
            for(int i=0;i<count;i++)Move(pose,.42f+(i%3)*.008f,0,step);
        }
        internal void Wave()
        {
            foreach(float x in new[]{.33f,.43f,.57f,.66f,.55f,.4f,.3f,.45f,.56f})Move(Pose.Palm,x);
        }
        internal void Take(Pose expected)
        {
            Check(Queue.Count==1 && Queue[0]==expected,"single "+expected+" command");
            Check(Track.Accept(expected,Mask,Hidden,Lens,Now),"current "+expected);
            Check(!Track.Accept(expected,Mask,Hidden,Lens,Now),"consume "+expected+" once");
            Queue.Clear();
        }
    }

    static void Guide()
    {
        float x,progress;
        Check(GestureGuide.Motion(0,out x,out progress)==0 && x==1 && progress==0,"wave starts on the right");
        Check(GestureGuide.Motion(440,out x,out progress)==1 && x==0,"wave turns left");
        Check(GestureGuide.Motion(880,out x,out progress)==2 && x==1,"wave turns right");
        Check(GestureGuide.Motion(1320,out x,out progress)==3 && x==0 && progress==1,"wave ends on the left");
        Check(GestureGuide.Motion(2440,out x,out progress)==0 && x==1 && progress==0,"demo repeats");
        foreach(int delay in new[]{33,80,121,194,225})
        foreach(int direction in new[]{-1,1})
        {
            var feed=new Feed(HandActions.All);
            int count=0;
            while(feed.Now<2400)
            {
                GestureGuide.Motion(feed.Now,out x,out progress);
                feed.Move(Pose.Palm,.5f+direction*.3f*(x-.5f),0,delay);
                if(feed.Queue.Count>0){feed.Take(Pose.Wave);count++;}
            }
            Check(count==1,"demo matches detector at "+delay+" ms, direction "+direction);
        }
    }

    // Optional interactive check with a synthetic window and no camera.
    // Suitable for Windows and a Wine desktop. No system settings change.
    static void GuideVisibility()
    {
        Application.EnableVisualStyles();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        using(var form=new Form{Size=new Size(500,400),BackColor=MediaStyle.Surface})
        {
            var guide=new GestureGuide(342){Location=new Point(16,16)};
            form.Controls.Add(guide);
            form.Show();Application.DoEvents();
            bool running=guide.Animating;
            if(SystemInformation.HighContrast)Check(!running,"high contrast");
            form.Hide();Application.DoEvents();
            Check(!guide.Animating,"hidden window stops guide");
            form.Show();Application.DoEvents();
            if(running && Form.ActiveForm==form)Check(guide.Animating,"visible window resumes guide");
            guide.Visible=false;Application.DoEvents();
            Check(!guide.Animating,"hidden guide stops");
            guide.Visible=true;Application.DoEvents();
            form.WindowState=FormWindowState.Minimized;
            for(int i=0;i<5;i++){Application.DoEvents();System.Threading.Thread.Sleep(35);}
            Check(!guide.Animating,"minimized guide stops");
            form.Close();Application.DoEvents();
            Check(!guide.Animating,"closed guide stops");
            Console.WriteLine("Guide animation when visible: "+running);
        }
    }

    static void Actions()
    {
        var feed=new Feed(HandActions.All);
        feed.Hold(Pose.Palm);
        feed.Take(Pose.Palm);
        feed.Options(HandActions.Palm|HandActions.Fist,true);
        feed.Hold(Pose.Palm,33);
        Check(feed.Queue.Count==0,"a held palm cannot reveal black output");
        feed.Hold(Pose.None,3);
        feed.Hold(Pose.Palm,22);
        Check(feed.Queue.Count==0,"brief landmark loss cannot re-arm a palm");
        feed.Hold(Pose.None,8);
        feed.Hold(Pose.Palm);
        feed.Take(Pose.Palm);
        feed.Options(HandActions.All,false);
        feed.Hold(Pose.Palm,31);
        Check(feed.Queue.Count==0,"return to preview preserves the palm latch");
        Check(feed.Feedback.Exists(f=>f.Fired && f.Pose==Pose.Palm && f.Text.Contains("вернуть")),"feedback on black frames");
        Check(feed.Feedback.Exists(f=>!f.Fired && f.Progress>0 && f.Progress<1),"feedback during hold");
        Check(feed.Feedback.TrueForAll(f=>f.Progress>=0 && f.Progress<=1 && f.Confidence>=0 && f.Confidence<=1),"feedback range");

        feed=new Feed(HandActions.Palm);
        feed.Hold(Pose.Palm,9);
        feed.Options(HandActions.Palm,true);
        feed.Hold(Pose.Palm,24);
        Check(feed.Queue.Count==0,"manual privacy takes precedence");
        feed.Hold(Pose.Fist,11);
        feed.Hold(Pose.Palm);
        feed.Take(Pose.Palm);

        feed=new Feed(HandActions.Wave);
        feed.Hold(Pose.Palm,24);
        Check(feed.Queue.Count==0,"still palm cannot take a photo");
        feed.Wave();
        feed.Take(Pose.Wave);
        feed.Hold(Pose.Palm,35);
        Check(feed.Queue.Count==0,"one snapshot per wave");

        feed=new Feed(HandActions.Palm);
        feed.Wave();
        feed.Hold(Pose.Palm,28);
        Check(feed.Queue.Count==0,"no palm command after a disabled wave");
        feed.Hold(Pose.None,7);
        feed.Hold(Pose.Palm);
        feed.Take(Pose.Palm);

        feed=new Feed(HandActions.All);
        feed.Wave();
        feed.Take(Pose.Wave);
        feed.Hold(Pose.Palm,28);
        Check(feed.Queue.Count==0,"a completed wave never becomes a privacy command");

        feed=new Feed(HandActions.Fist|HandActions.Palm,true);
        feed.Wave();
        feed.Hold(Pose.Victory,23);
        Check(feed.Queue.Count==0,"no photo or recording in privacy mode");
        feed.Hold(Pose.Fist,13);
        feed.Take(Pose.Fist);

        feed=new Feed(HandActions.All);
        for(int i=0;i<20;i++)feed.Move(Pose.Victory,.4f,501);
        Check(feed.Queue.Count==0,"stale timestamps");
        feed.Hold(Pose.Victory);
        Check(!feed.Track.Accept(Pose.Victory,HandActions.None,false,false,feed.Now),"disabled before UI command");

        feed=new Feed(HandActions.All);
        feed.Hold(Pose.Fist);
        Check(!feed.Track.Accept(Pose.Fist,HandActions.All,false,false,feed.Now+1400),"UI stalled");

        feed=new Feed(HandActions.All);
        feed.Hold(Pose.Palm,12);
        feed.Options(HandActions.Fist,false);
        feed.Hold(Pose.Palm,19);
        Check(feed.Queue.Count==0,"cancel incomplete disabled gesture");
        feed.Hold(Pose.Fist);
        feed.Take(Pose.Fist);
        feed.Hold(Pose.Fist,26);
        Check(feed.Queue.Count==0,"held fist cannot pause repeatedly");

        foreach(HandActions m in Enum.GetValues(typeof(HandActions)))
        {
            if(m==HandActions.None || m==HandActions.All)continue;
            Pose wanted=m==HandActions.Wave?Pose.Wave:m==HandActions.Victory?Pose.Victory:
                        m==HandActions.Fist?Pose.Fist:Pose.Palm;
            foreach(int step in new[]{56,81,135,205})
            {
                feed=new Feed(m);
                if(wanted==Pose.Wave)feed.Wave();
                else feed.Hold(wanted,(1250+step-1)/step,step);
                feed.Take(wanted);
            }
        }
        for(int mask=0;mask<=15;mask++)
        {
            feed=new Feed((HandActions)mask);
            feed.Hold(Pose.Victory,19);
            Check(feed.Queue.Count==((mask&2)!=0?1:0),"V independent, mask "+mask);
            feed=new Feed((HandActions)mask);
            feed.Hold(Pose.Fist,19);
            Check(feed.Queue.Count==((mask&4)!=0?1:0),"fist independent, mask "+mask);
            feed=new Feed((HandActions)mask);
            feed.Wave();
            Check(feed.Queue.Count==((mask&8)!=0?1:0),"wave independent, mask "+mask);
            feed=new Feed((HandActions)mask);
            feed.Hold(Pose.Palm,19);
            Check(feed.Queue.Count==((mask&1)!=0?1:0),"palm independent, mask "+mask);
        }
    }

    static void Hands()
    {
        var latch=new GestureLatch();
        var hand=Hand();
        hand.Upright=-.75f;
        for(int i=0;i<23;i++)
            Check(latch.Observe(Pose.Palm,hand,true,HandActions.Palm,80*i)==Pose.None,"lowered hand");
        hand=Hand();
        hand.Confidence=.71f;
        for(int i=0;i<25;i++)
            Check(latch.Observe(Pose.Victory,hand,true,HandActions.Victory,2300+i*70)==Pose.None,"weak confidence");
        latch.Reset();
        for(int i=0;i<32;i++)
            Check(latch.Observe(Pose.Palm,Hand(i%2==0?.23f:.71f),true,HandActions.All,75*i)==Pose.None,"alternating hands");
        latch.Reset();
        for(int i=0;i<23;i++)
            Check(latch.Observe(Pose.Palm,Hand(.45f,.22f+.025f*i),true,HandActions.Palm,75*i)==Pose.None,"moving vertically");

        float[] points=new float[63];
        Action<int,float,float> set=(n,x,y)=>{points[n*3]=x;points[n*3+1]=y;};
        set(0,110,190);set(4,43,122);
        for(int i=0;i<4;i++)
        {
            int k=5+i*4;
            int x=83+i*20;
            set(k,x,115);set(k+1,x,84);set(k+2,x,64);set(k+3,x,49);
        }
        Check(HandPose.Classify(points,.95f)==Pose.Palm,"open fingers");
        set(4,135,131);
        Action<int,float> fold=(k,x)=>{set(k+1,x,94);set(k+2,x,107);set(k+3,x,132);};
        fold(13,123);fold(17,143);set(8,70,51);set(12,117,43);
        Check(HandPose.Classify(points,.96f)==Pose.Victory,"two fingers");
        fold(5,83);fold(9,103);set(4,100,124);
        Check(HandPose.Classify(points,.97f)==Pose.Fist,"closed fingers");
        set(4,43,60);
        Check(HandPose.Classify(points,.99f)==Pose.None,"thumb up");
        set(4,Single.PositiveInfinity,5);
        Check(HandPose.Classify(points,.99f)==Pose.None,"non-finite coordinate");
    }

    static void Lens()
    {
        using(var frame=new Bitmap(24,16))
        using(var g=Graphics.FromImage(frame))
        foreach(int fps in new[]{10,15,30,60})
        {
            var lens=new CoverGesture();
            var feed=new Feed(HandActions.Palm,false,true);
            int i=0;
            Action<Color,int> push=(color,millis)=>{
                g.Clear(color);
                for(int n=0;n<millis*fps/1000;n++)
                {
                    long now=feed.Now=i++*1000L/fps;
                    double progress,confidence;
                    bool fired=lens.Covered(frame,now,out progress,out confidence);
                    Check(!fired || confidence>.9 && progress==1,"full cover evidence");
                    feed.Track.Lens(fired,progress,confidence,now);
                }
            };
            push(Color.Black,1050);
            push(Color.White,760);
            push(Color.Black,290);
            push(Color.White,650);
            Check(feed.Queue.Count==0,"no initial black or flash "+fps);
            push(Color.Black,700);feed.Take(Pose.Cover);
            feed.Options(HandActions.Palm,true,true);
            push(Color.Black,1300);push(Color.White,850);
            Check(feed.Queue.Count==0,"a held cover and uncover never undo privacy "+fps);
            push(Color.FromArgb(86,19,10),720);
            feed.Take(Pose.Cover);
            push(Color.White,920);push(Color.Black,250);push(Color.White,800);
            Check(feed.Queue.Count==0,"short second cover ignored "+fps);
        }
    }

    static int Burst(int[] at,int length,int amplitude,int chunk,bool tone=false,bool impulse=false)
    {
        var d=new DoubleClap();
        var audio=new short[16000*5];
        var random=new Random(412);
        for(int i=0;i<audio.Length;i++)audio[i]=(short)random.Next(-110,110);
        foreach(int start in at)
            for(int i=0;i<length*16;i++)
                audio[start*16+i]=(short)(tone?amplitude*Math.Sin(.48*i):
                    impulse?(i<3?amplitude:0):random.Next(-amplitude,amplitude));
        int hit=0;
        var block=new short[chunk];
        for(int i=0;i<audio.Length;i+=chunk)
        {
            int n=Math.Min(block.Length,audio.Length-i);
            Array.Copy(audio,i,block,0,n);
            if(d.Samples(block,n))hit++;
        }
        return hit;
    }
    static void Claps()
    {
        foreach(int chunk in new[]{69,160,343,960,1733})
        {
            Check(Burst(new[]{300,680},52,13000,chunk)==1,"pair "+chunk);
            Check(Burst(new[]{300,680},47,3900,chunk)==1,"soft pair "+chunk);
            Check(Burst(new[]{300,680,2920,3300},55,13000,chunk)==2,"second pair "+chunk);
            Check(Burst(new[]{300,680,890,1150},47,13000,chunk)==1,"refractory time "+chunk);
            Check(Burst(new[]{300},55,13000,chunk)==0,"single "+chunk);
            Check(Burst(new[]{300,680},260,16000,chunk)==0,"long noise "+chunk);
            Check(Burst(new[]{300,680},49,18000,chunk,true)==0,"narrow-band "+chunk);
            Check(Burst(new[]{300,680},58,30000,chunk,false,true)==0,"mechanical impulses "+chunk);
            Check(Burst(new[]{300,380},35,12000,chunk)==0,"echo "+chunk);
            Check(Burst(new[]{300,1220},42,13000,chunk)==0,"long gap "+chunk);
        }
        var pcm=new DoubleClap();
        Check(!pcm.Samples(null,32000),"silent source");
        bool mute=false;
        int writes=0,reads=0;
        Func<bool> read=()=>{reads++;return mute;};
        Action<bool> apply=b=>{writes++;mute=b;};
        Check(ClapListener.Toggle(read,apply,()=>true)==true && mute,"mute default input");
        Check(ClapListener.Toggle(read,apply,()=>true)==false && !mute,"restore default input");
        mute=true; // User or another application changed the endpoint.
        Check(ClapListener.Toggle(read,apply,()=>true)==false && !mute,"read external state");
        Check(!ClapListener.Toggle(read,apply,()=>false).HasValue && !mute,"default changed or listener stopped");
        Check(reads==7 && writes==3,"read before and after each command");
        bool error=false;
        try {ClapListener.Toggle(read,v=>{},()=>true);}
        catch(InvalidOperationException){error=true;}
        Check(error,"reject a device that ignores SetMute");
        Check(ClapListener.Description(true,true,true).Contains("второй"),"explain silent Windows source");
        Check(!ClapListener.Description(true,false,true).Contains("второй"),"separate listener");
        var list=new List<ClapDevice>{new ClapDevice("abc","USB")};
        Check(ClapDevice.Choose(list,"abc")==1 && list[1].Id=="abc","explicit input");
        list=new List<ClapDevice>{new ClapDevice("abc","USB")};
        Check(ClapDevice.Choose(list,"gone")==2 && list[2].Id=="gone" && list[0].Id==null,
              "no fallback to an unselected physical microphone");
    }
    // Optional interoperability probe used by GestureSamples.py. It streams
    // test values only. Models, audio and image datasets stay out of the app.
    static float[] Tensor(BinaryReader reader,int length)
    {
        var bytes=reader.ReadBytes(length*4);
        if(bytes.Length!=length*4)throw new EndOfStreamException();
        var result=new float[length];
        Buffer.BlockCopy(bytes,0,result,0,bytes.Length);
        return result;
    }
    static void Send(BinaryWriter writer,float[] data)
    {
        var bytes=new byte[data.Length*4];
        Buffer.BlockCopy(data,0,bytes,0,bytes.Length);
        writer.Write(bytes);writer.Flush();
    }
    static void Samples()
    {
        var reader=new BinaryReader(Console.OpenStandardInput());
        var writer=new BinaryWriter(Console.OpenStandardOutput());
        var square=new float[192*192*3];
        var crop=new float[224*224*3];
        while(true)
        {
            int command=reader.ReadByte();
            if(command==0)return;
            int length=reader.ReadInt32();
            if(length<1 || length>2097152)throw new ArgumentOutOfRangeException();
            byte[] data=reader.ReadBytes(length);
            if(data.Length!=length)throw new EndOfStreamException();
            if(command==1)
            {
                using(var stream=new MemoryStream(data))
                using(var frame=new Bitmap(stream))
                {
                    if(frame.Width>4096 || frame.Height>4096)throw new InvalidDataException();
                    var image=new VisionImage(frame);
                    image.Input(square,false);
                    Send(writer,square);
                    HandDetection hand;
                    bool found=image.CropHand(new[]{Tensor(reader,2016*18),Tensor(reader,2016)},
                                              crop,new HandDetection(),out hand);
                    writer.Write(found);
                    writer.Flush();
                    if(!found)continue;
                    Send(writer,crop);
                    var pose=HandPose.Classify(Tensor(reader,63),reader.ReadSingle());
                    writer.Write((byte)pose);
                    writer.Write((byte)(GestureLatch.Raised(pose,hand.Upright)?pose:Pose.None));
                    writer.Flush();
                }
            }
            else if(command==2)
            {
                if((length&1)!=0)throw new InvalidDataException();
                var audio=new short[length/2];
                Buffer.BlockCopy(data,0,audio,0,length);
                var block=new short[149];
                foreach(int gain in new[]{100,25,50,175})
                    for(int offset=0;offset<160;offset+=40)
                    {
                        var detector=new DoubleClap();
                        detector.Samples(null,offset);
                        int hits=0;
                        for(int i=0;i<audio.Length;i+=block.Length)
                        {
                            int count=Math.Min(block.Length,audio.Length-i);
                            for(int j=0;j<count;j++)
                                block[j]=(short)Math.Min(32767,Math.Max(-32768,(int)audio[i+j]*gain/100));
                            if(detector.Samples(block,count))hits++;
                        }
                        writer.Write((byte)hits);
                    }
                writer.Flush();
            }
            else throw new InvalidDataException();
        }
    }
    [STAThread] static void Main(string[] args)
    {
        if(args.Length==1 && args[0]=="--samples"){Samples();return;}
        if(args.Length==1 && args[0]=="--guide")GuideVisibility();
        Guide();Actions();Hands();Lens();Claps();
        Console.WriteLine("GestureTests OK · "+checks+" checks");
    }
}
