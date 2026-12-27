using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

// In-memory camera and endpoint state only. Never open a physical device,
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
        foreach(var mask in new[]{HandActions.Palm,HandActions.Wave,HandActions.Victory,HandActions.Horns})
        {
            var cue=new Feed(mask);
            var hand=Hand();hand.Upright=0;
            var pose=mask==HandActions.Victory?Pose.Victory:mask==HandActions.Horns?Pose.Horns:Pose.Palm;
            for(int i=0;i<18;i++)cue.Track.Observe(pose,hand,true,80*i,80*i);
            Check(cue.Queue.Count==0 && cue.Feedback.Exists(f=>!f.Fired && f.Progress==0 &&
                f.Text.Contains("вверх")),"horizontal hand prompts without executing "+mask);
            cue.Feedback.Clear();
            cue.Track.Observe(Pose.None,hand,false,1900,1900);
            cue.Track.Observe(Pose.Fist,hand,true,2000,2000);
            Check(cue.Feedback.TrueForAll(f=>String.IsNullOrEmpty(f.Text)),"do not prompt for other actions");
        }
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
        Check(feed.Queue.Count==0,"held fist cannot repeatedly finish recording");

        foreach(HandActions m in Enum.GetValues(typeof(HandActions)))
        {
            if(m==HandActions.None || m==HandActions.All)continue;
            Pose wanted=m==HandActions.Wave?Pose.Wave:m==HandActions.Victory?Pose.Victory:
                        m==HandActions.Fist?Pose.Fist:m==HandActions.Shush?Pose.Shush:
                        m==HandActions.Horns?Pose.Horns:Pose.Palm;
            foreach(int step in new[]{56,81,135,205})
            {
                feed=new Feed(m);
                if(wanted==Pose.Wave)feed.Wave();
                else feed.Hold(wanted,(1250+step-1)/step,step);
                feed.Take(wanted);
            }
        }
        for(int mask=0;mask<=(int)HandActions.All;mask++)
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
            feed=new Feed((HandActions)mask);
            feed.Hold(Pose.Shush,19);
            Check(feed.Queue.Count==((mask&16)!=0?1:0),"shush independent, mask "+mask);
            feed=new Feed((HandActions)mask);
            feed.Hold(Pose.Horns,19);
            Check(feed.Queue.Count==((mask&32)!=0?1:0),"horns independent, mask "+mask);
        }
        foreach(bool hidden in new[]{true,false})
        {
            feed=new Feed(HandActions.All,hidden);
            Check(feed.Track.Tracks(HandActions.Shush),"shush enabled");
            feed.Hold(Pose.Shush);
            feed.Take(Pose.Shush);
            feed.Hold(Pose.Shush,27);
            Check(feed.Queue.Count==0,"a held finger cannot unmute");
            var ambiguous=Hand();
            ambiguous.UncertainRelease=true;
            for(int i=0;i<20;i++)
            {
                feed.Track.Observe(Pose.None,ambiguous,true,feed.Now,feed.Now);
                feed.Now+=90;
            }
            feed.Hold(Pose.Shush);
            Check(feed.Queue.Count==0,"missing face is not a release");
            feed.Hold(Pose.None,5);
            feed.Hold(Pose.Shush);
            Check(feed.Queue.Count==0,"partial occlusion is not a release");
            feed.Hold(Pose.None,9);
            feed.Hold(Pose.Shush);
            feed.Take(Pose.Shush);
            feed.Options(HandActions.All,!hidden);
            feed.Hold(Pose.Shush);
            Check(feed.Queue.Count==0,"a privacy change is not a release");
            for(int i=0;i<9;i++)
            {
                feed.Track.Observe(Pose.None,Hand(),true,feed.Now,feed.Now);
                feed.Now+=70;
            }
            feed.Hold(Pose.Shush);
            feed.Take(Pose.Shush);
            feed.Options(HandActions.Palm,false);
            Check(!feed.Track.Tracks(HandActions.Shush),"release face model when disabled");
            feed.Hold(Pose.Shush,30);
            Check(feed.Queue.Count==0,"disabled command ignored");
        }
        feed=new Feed(HandActions.All,true);
        feed.Hold(Pose.Horns);feed.Hold(Pose.None,9);feed.Hold(Pose.Victory);feed.Wave();
        Check(feed.Queue.Count==0,"black output rejects recording and pictures even with all flags");
        feed.Hold(Pose.Fist);feed.Take(Pose.Fist);
        feed=new Feed(HandActions.Horns);
        feed.Hold(Pose.Horns,8);feed.Hold(Pose.None,9);
        Check(feed.Queue.Count==0,"a brief horns sign cannot start recording");
        feed.Hold(Pose.Horns);feed.Take(Pose.Horns);
        feed.Hold(Pose.Horns,28);
        Check(feed.Queue.Count==0,"one recording per sign");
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
        set(4,99,122);
        set(6,80,85);set(7,76,63);set(8,70,43);
        Check(HandPose.Classify(points,.99f)==Pose.None && HandPose.IndexCandidate(points,.99f),
            "an index by itself cannot operate the microphone");
        set(18,147,92);set(19,151,73);set(20,157,58);
        Check(HandPose.Classify(points,.99f)==Pose.Horns && !HandPose.IndexCandidate(points,.99f),
            "index and little finger are not V or shush");
        for(int i=0;i<21;i++)points[3*i]=224-points[3*i];
        Check(HandPose.Classify(points,.99f)==Pose.Horns,"mirrored horns");
        var proposal=new HandDetection{WeakProposal=true,Confidence=.65f};
        bool index;
        Check(HandPose.Assess(points,.85f,ref proposal,out index)==Pose.None && !index,
            "weak palm proposal requires a confident hand model");
        Check(HandPose.Assess(points,.98f,ref proposal,out index)==Pose.Horns && !index,
            "strong finger evidence recovers an edge-on hand");
        set(10,121,88);set(11,121,61);set(12,121,48);
        Check(HandPose.Classify(points,.99f)!=Pose.Horns,"third finger disqualifies horns");
        Check(!HandPose.IndexCandidate(null,.99f) && !HandPose.IndexCandidate(points,float.NaN),
            "missing landmarks or confidence cannot mute");
    }

    static void Lips()
    {
        var hand=new float[63];
        hand[15]=hand[18]=hand[24]=112;
        hand[16]=132;hand[19]=114;hand[25]=90;
        foreach(var frame in new[]{new Size(224,224),new Size(448,252),new Size(252,448)})
        foreach(double angle in new[]{-.29,0,.29})
        {
            int x=frame.Width/2,y=frame.Height/2;
            double c=Math.Cos(angle),s=Math.Sin(angle);
            Func<int,int,PointF> point=(a,b)=>new PointF(
                (float)((x+c*a-s*b)/frame.Width),(float)((y+s*a+c*b)/frame.Height));
            var face=new RectangleF((x-55)/(float)frame.Width,(y-88)/(float)frame.Height,
                                    110f/frame.Width,126f/frame.Height);
            var landmarks=new[]{point(-21,-44),point(21,-44),point(0,-20),point(-16,-2),point(16,-2)};
            var projection=new HandProjection(x,y,s,-c,224);
            Check(PoseGeometry.IsShush(hand,projection,frame,face,landmarks)==true,
                  "index across lips "+frame+" at "+angle);
            Check(PoseGeometry.IsShush(hand,projection,frame,face,null)==null &&
                  PoseGeometry.IsShush(hand,projection,frame,face,new PointF[5])==null,"no usable face");
            Check(PoseGeometry.IsShush(hand,new HandProjection(x+31,y,s,-c,224),frame,face,landmarks)!=true,
                "cheek");
            Check(PoseGeometry.IsShush(hand,new HandProjection(x,y+47,s,-c,224),frame,face,landmarks)!=true,
                "finger below the chin");
            Check(PoseGeometry.IsShush(hand,new HandProjection(x,y-38,s,-c,224),frame,face,landmarks)!=true,
                "finger over eyes");
            Check(PoseGeometry.IsShush(hand,new HandProjection(x,y,1,0,224),frame,face,landmarks)!=true,
                "sideways finger");
            Check(PoseGeometry.IsShush(hand,new HandProjection(x,y,0,1,224),frame,face,landmarks)!=true,
                "pointing down");
            landmarks[4]=new PointF(float.NaN,0);
            Check(PoseGeometry.IsShush(hand,projection,frame,face,landmarks)==null,"bad landmarks");
        }
        var tensor=new float[640*640*3];
        const int area=640*640;
        foreach(var original in new[]{new Size(640,640),new Size(640,360),new Size(360,640)})
        using(var picture=new Bitmap(original.Width,original.Height))
        using(var g=Graphics.FromImage(picture))
        {
            g.Clear(Color.FromArgb(33,101,176));
            var image=new VisionImage(picture);
            Size size=image.MouthInput(tensor);
            Check(size==original,"aspect ratio and letterbox");
            int mid=320*640+320;
            Check(tensor[mid]==176 && tensor[mid+area]==101 && tensor[mid+2*area]==33,"YuNet BGR planes");
            Check(size.Width==size.Height || tensor[0]==0 && tensor[area]==0 && tensor[2*area]==0,
                  "no previous frame in padding");
        }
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

    static void Microphone()
    {
        bool mute=false;
        int writes=0,reads=0;
        Func<bool> read=()=>{reads++;return mute;};
        Action<bool> apply=b=>{writes++;mute=b;};
        Check(DefaultMicrophone.Toggle(read,apply,()=>true)==true && mute,"mute default input");
        Check(DefaultMicrophone.Toggle(read,apply,()=>true)==false && !mute,"restore default input");
        mute=true; // User or another application changed the endpoint.
        Check(DefaultMicrophone.Toggle(read,apply,()=>true)==false && !mute,"read external state");
        Check(!DefaultMicrophone.Toggle(read,apply,()=>false).HasValue && !mute,"default changed or gesture disabled");
        Check(reads==7 && writes==3,"read before and after each command");
        bool error=false;
        try {DefaultMicrophone.Toggle(read,v=>{},()=>true);}
        catch(InvalidOperationException){error=true;}
        Check(error,"reject a device that ignores SetMute");
    }
    // Optional interoperability probe used by GestureSamples.py. It streams
    // test values only. Models and image datasets stay out of the app.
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
        var mouth=new float[640*640*3];
        while(true)
        {
            int command=reader.ReadByte();
            if(command==0)return;
            int length=reader.ReadInt32();
            if(length<1 || length>2097152)throw new ArgumentOutOfRangeException();
            byte[] data=reader.ReadBytes(length);
            if(data.Length!=length)throw new EndOfStreamException();
            if(command==1 || command==2)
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
                                              crop,new HandDetection(),out hand,command==2);
                    writer.Write(found);
                    writer.Flush();
                    if(!found)continue;
                    Send(writer,crop);
                    var points=Tensor(reader,63);
                    float certainty=reader.ReadSingle();
                    bool index;
                    var pose=HandPose.Assess(points,certainty,ref hand,out index);
                    if(command==2)
                    {
                        writer.Write(index);
                        writer.Flush();
                        if(index)
                        {
                            Size size=image.MouthInput(mouth);
                            Send(writer,mouth);
                            var lengths=PortraitEngine.FaceModel.Lengths;
                            var outputs=new float[lengths.Length][];
                            for(int k=0;k<lengths.Length;k++)outputs[k]=Tensor(reader,lengths[k]);
                            if(PoseGeometry.Match(outputs,size,image,hand.Projection,points)==true)pose=Pose.Shush;
                        }
                    }
                    writer.Write((byte)pose);
                    writer.Write((byte)(GestureLatch.Raised(pose,hand.Upright)?pose:Pose.None));
                    writer.Flush();
                }
            }
            else throw new InvalidDataException();
        }
    }
    [STAThread] static void Main(string[] args)
    {
        if(args.Length==1 && args[0]=="--samples"){Samples();return;}
        if(args.Length==1 && args[0]=="--guide")GuideVisibility();
        Guide();Actions();Hands();Lips();Lens();Microphone();
        Console.WriteLine("GestureTests OK · "+checks+" checks");
    }
}
