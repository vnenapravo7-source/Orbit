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
        internal void MoveOpenHand()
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

    static void Timing()
    {
        foreach(int delay in new[]{250,500,950,1450,2500})
        foreach(Pose pose in new[]{Pose.Palm,Pose.Shush,Pose.Fist,Pose.Victory,Pose.Horns})
        {
            var feed=new Feed(HandActions.All);
            var custom=new GestureDelays{Palm=delay,Fist=delay,Victory=delay,Shush=delay,Horns=delay};
            feed.Track.Configure(feed.Mask,false,false,0,custom);
            feed.Hold(pose,delay/50,50);
            Check(feed.Queue.Count==0,"premature "+pose+" "+delay);
            feed.Move(pose,step:50);
            feed.Take(pose);
            feed.Hold(pose,60,50);
            Check(feed.Queue.Count==0,"held "+pose+" "+delay);
        }
        var pick=new GestureDelays{Palm=0,Fist=5000,Victory=39,Horns=750,Cover=1600,Shush=1950};
        Check(pick.Milliseconds(Pose.Palm)>0 && pick.Milliseconds(Pose.Fist)==2500 &&
            pick.Milliseconds(Pose.Victory)==250 && pick.Milliseconds(Pose.Horns)==750 &&
            pick.Milliseconds(Pose.Cover)==1600 && pick.Milliseconds(Pose.Shush)==1950,"bound each hold independently");
        var waiting=new Feed(HandActions.Fist);
        waiting.Hold(Pose.Fist,10);
        waiting.Track.Configure(waiting.Mask,false,false,waiting.Now,pick);
        waiting.Hold(Pose.Fist,14);
        Check(waiting.Queue.Count==0,"retiming restarts hold");
    }
    static void FistZone()
    {
        var size=new Size(1280,720);
        var face=new RectangleF(.4f,.24f,.2f,.4f);
        var points=new float[63];
        for(int i=0;i<21;i++){points[3*i]=86+(i%5)*12;points[3*i+1]=80+(i/5)*15;}
        foreach(int x in new[]{620,408,846})
            Check(!PoseGeometry.FistOutside(points,new HandProjection(x,340,0,-1,224),size,face),
                "fist at face or near cheek "+x);
        var away=new HandProjection(260,340,0,-1,224);
        Check(PoseGeometry.FistOutside(points,away,size,face),"fist clear of face");
        Check(!PoseGeometry.FistOutside(points,away,size,RectangleF.Empty),"require a face before stop");
        points[9]=Single.NaN;
        Check(!PoseGeometry.FistOutside(points,away,size,face),"all joints must be located");
        var feed=new Feed(HandActions.Fist);
        var hand=Hand();hand.Suppressed=true;
        feed.Hold(Pose.Fist,11);
        feed.Feedback.Clear();
        for(int i=0;i<45;i++)
        {
            feed.Track.Observe(Pose.Fist,hand,true,feed.Now,feed.Now);
            feed.Now+=75;
        }
        Check(feed.Feedback.TrueForAll(f=>f.Progress==0 && !f.Fired),"no candidate next to face");
        feed.Hold(Pose.Fist,8);
        Check(feed.Queue.Count==0,"fist must hold again after leaving face");
        feed.Hold(Pose.Fist,8);
        feed.Take(Pose.Fist);
    }
    static void GuideVisibility()
    {
        using(var guide=new GesturePairGuide(342))
        using(var bitmap=new Bitmap(guide.Width,guide.Height))
        {
            guide.DrawToBitmap(bitmap,guide.ClientRectangle);
            Check(guide.AccessibleDescription.Contains("мизинец") &&
                guide.AccessibleDescription.Contains("губ"),"accessible gesture guide");
        }
    }
    static void Actions()
    {
        foreach(var mask in new[]{HandActions.Palm,HandActions.Victory,HandActions.Horns})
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

        feed=new Feed(HandActions.All);
        for(int i=0;i<6;i++)feed.MoveOpenHand();
        Check(feed.Queue.Count==0,"moving a palm is never a command");

        feed=new Feed(HandActions.Fist|HandActions.Palm,true);
        feed.MoveOpenHand();
        feed.Hold(Pose.Victory,23);
        Check(feed.Queue.Count==0,"no photo or recording in privacy mode");
        feed.Hold(Pose.Fist,17);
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
            Pose wanted=m==HandActions.Victory?Pose.Victory:
                        m==HandActions.Fist?Pose.Fist:m==HandActions.Shush?Pose.Shush:
                        m==HandActions.Horns?Pose.Horns:Pose.Palm;
            foreach(int step in new[]{56,81,135,205})
            {
                feed=new Feed(m);
                feed.Hold(wanted,(1250+step-1)/step,step);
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
            feed.MoveOpenHand();
            Check(feed.Queue.Count==0,"no motion action, mask "+mask);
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
        feed.Hold(Pose.Horns);feed.Hold(Pose.None,9);feed.Hold(Pose.Victory);feed.MoveOpenHand();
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
        Timing();FistZone();Actions();Hands();Lips();Lens();Microphone();
        Console.WriteLine("GestureTests OK · "+checks+" checks");
    }
}
