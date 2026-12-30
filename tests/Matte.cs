using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

// No camera, microphone, downloads, display capture or driver changes.
// Optional tensor folders and native GPU checks are selected explicitly.
static class MatteTests
{
    const int Size=384,Area=192*192;
    static int checks;
    static void Check(bool success,string label)
    {
        if(!success)throw new InvalidOperationException("Matte: "+label);
        checks++;
    }
    static void Put(Bitmap image,int[] values)
    {
        var data=Pixels.Lock(image,ImageLockMode.WriteOnly);
        try
        {
            for(int y=0;y<image.Height;y++)
                Marshal.Copy(values,y*image.Width,IntPtr.Add(data.Scan0,y*data.Stride),image.Width);
        }
        finally { image.UnlockBits(data); }
    }
    static int[] PixelsOf(Bitmap image)
    {
        var data=Pixels.Lock(image,ImageLockMode.ReadOnly);
        try { var result=new int[image.Width*image.Height];Pixels.Copy(data,result);return result; }
        finally { image.UnlockBits(data); }
    }
    static double Edge(double y)
    {
        return 192+48*Math.Sin(y*.04)+7*Math.Cos(y*.29);
    }
    static void Input()
    {
        var data=new float[3*Area];
        using(var image=new Bitmap(257,145))
        {
            using(var g=Graphics.FromImage(image))g.Clear(Color.FromArgb(8,129,244));
            new VisionImage(image).Input(data,true);
        }
        Check(Math.Abs(data[0]-(16.0/255-1))<.0001 && Math.Abs(data[Area]-(258.0/255-1))<.0001 &&
            Math.Abs(data[3*Area-1]-(488.0/255-1))<.0001,"PPHumanSeg RGB planes and normalisation");
        var neutral=new byte[]{0,0,0,255,255,255};
        BackgroundGuide.Input(neutral,2,1,data);
        Check(data[95]<0 && data[96]>0 && data[96]-data[95]<.03,"bilinear transition");
        using(var image=new Bitmap(1,1))
        {
            var mask=new VisionImage(image).Segment(new float[Area*2],0,null);
            Check(mask.HighSize==384 && Array.TrueForAll(mask.HighRes,v=>v==0),"one-pixel image and empty silhouette");
        }
    }
    static void Contour()
    {
        var source=new int[Size*Size];
        var scores=new float[2*Area];
        for(int y=0;y<Size;y++)
        for(int x=0;x<Size;x++)
        {
            double d=(x+.5)-Edge(y+.5);
            // A soft low-resolution transition, with two narrow, isolated
            // strands on the high-resolution side of the silhouette.
            bool hair=y>27 && y<350 && (Math.Abs(d+3)<.66 || Math.Abs(d+5)<.51);
            source[y*Size+x]=d>=0 || hair?unchecked((int)0xff403226):unchecked((int)0xffb5cce5);
            if((x&1)==0 && (y&1)==0)
                scores[Area+y/2*192+x/2]=(float)Math.Max(0,Math.Min(1,.5+(x+1-Edge(y+1))/18));
        }
        using(var frame=new Bitmap(Size,Size))
        {
            Put(frame,source);
            var view=new VisionImage(frame);
            var before=new PersonMask(scores,50,null);
            var after=view.Segment(scores,50,null);
            Check(after.Side==384 && after.Matte.Length==Size*Size,"guided high-resolution mask");
            var mixer=new BackdropMixer();
            mixer.Apply(frame,Backdrop.Remove,before,null,0);
            var baseline=PixelsOf(frame);
            Put(frame,source);
            mixer.Apply(frame,Backdrop.Remove,after,null,0);
            var refined=PixelsOf(frame);
            long prior=0,current=0;int total=0;
            for(int i=0;i<source.Length;i++)
            {
                if(Math.Abs(i%Size+.5-Edge(i/Size+.5))>8)continue;
                int truth=(source[i]&255)<60?255:0;
                prior+=Math.Abs((int)((uint)baseline[i]>>24)-truth);
                current+=Math.Abs((int)((uint)refined[i]>>24)-truth);
                total++;
            }
            Console.WriteLine("Contour MAE /255: bilinear {0:F3}, guided {1:F3} ({2} band pixels)",
                (double)prior/total,(double)current/total,total);
            Check(current<prior*.65,"colour-guided contour improves soft edge");
            Check(refined[0]==0 && refined[Size-1]==source[Size-1],"background RGB removed, opaque source intact");
        }
    }
    static void Motion()
    {
        var data=new float[2*Area];
        for(int i=Area;i<data.Length;i++)data[i]=1;
        var prior=new PersonMask(data,20,null);
        Array.Clear(data,0,data.Length);
        var changed=new PersonMask(data,55,prior);
        Check(changed.Alpha[0]==0,"no trailing foreground when a subject moves away");
        data[Area]=.48f;
        var a=new PersonMask(data,80,null);
        data[Area]=.52f;
        var b=new PersonMask(data,112,a);
        var unfiltered=new PersonMask(data,112,null);
        Check(Math.Abs(b.Alpha[0]-a.Alpha[0])<Math.Abs(unfiltered.Alpha[0]-a.Alpha[0]),"stationary contour jitter");
        Check(new PersonMask(data,1000,a).Alpha[0]==unfiltered.Alpha[0],"discard old estimates");
        data[Area]=Single.NaN;
        Check(new PersonMask(data,114,b).Alpha[0]==0,"invalid foreground rejected");
    }
    static void OpticalControls(GpuEnhance gpu)
    {
        const int w=384,h=216;
        var mixer=new BackdropMixer();
        int[] source=new int[w*h];
        var distance=new byte[256*256];
        for(int i=0;i<distance.Length;i++)distance[i]=(byte)(i/256>=128?255:0);
        var mask=new PersonMask(10);
        for(int i=0;i<mask.Matte.Length;i++)mask.Matte[i]=i%192<96?(byte)0:(byte)255;
        for(int i=0;i<source.Length;i++)
        {
            int v=(i%64<32?32:168)+(i%4<2?0:56);
            source[i]=unchecked((int)0xff000000)|(i%w<w/2?v*0x010101:0xcc3344);
        }
        using(var frame=new Bitmap(w,h,PixelFormat.Format32bppArgb))
        {
            Func<int,int,int[]> render=(power,depth)=>{
                Put(frame,source);
                if(gpu==null)mixer.Apply(frame,Backdrop.Blur,mask,null,31,power,null,distance,depth);
                else gpu.Apply(frame,null,new FrameTone(),Backdrop.Blur,mask,null,31,power,null,distance,depth);
                return PixelsOf(frame);
            };
            int bg=60*w+82;
            int[] normal=render(0,0);
            Check(Math.Abs((normal[bg]&255)-(normal[bg+2]&255))<7,"radius works even at 0% extra diffusion");
            Func<int[],int,int> contrast=(pixels,y)=>Math.Abs((pixels[y*w+80]&255)-(pixels[y*w+112]&255));
            int baseline=contrast(normal,60);
            int previous=baseline;
            Check(baseline>60,"baseline detail survives on a broad stripe");
            foreach(int power in new[]{15,50,80,100})
            {
                int[] next=render(power,0);
                int local=contrast(next,60);
                Check(local<previous,"extra diffusion reduces background contrast at "+power+"%, got "+local);
                Check(next[108*w+288]==source[108*w+288],"diffusion leaves the subject intact");
                previous=local;
            }
            Check(previous<=6,"maximum diffusion is almost uniform");
            int[] variable=render(0,100);
            int near=contrast(variable,60),far=contrast(variable,156);
            Check(Math.Abs(near-baseline)<=2,"MiDaS keeps near blur unchanged "+near+" vs "+baseline);
            Check(far<near-12,"MiDaS defocuses the far plane "+far+" vs "+near);
            var half=render(0,50);
            Check(contrast(half,156)>far && contrast(half,156)<near,"intermediate depth");
            Check(variable[160*w+288]==source[160*w+288],"depth never defocuses the person");
            Check(contrast(render(0,0),156)==baseline,"releasing depth restores base blur");
            Console.WriteLine((gpu==null?"CPU":"D3D11")+" blur contrast "+baseline+" -> "+previous+
                ", depth near "+near+", mid "+contrast(half,156)+", far "+far);
            Put(frame,source);
            if(gpu==null)mixer.Apply(frame,Backdrop.Remove,mask,null,84,0);
            else gpu.Apply(frame,null,0,Backdrop.Remove,mask,null,84,0);
            Check(PixelsOf(frame)[bg]==0,"removal ignores partial blur");
            var ready=new int[w*h];
            for(int i=0;i<ready.Length;i++)ready[i]=unchecked((int)0xff2972b5);
            Put(frame,source);
            if(gpu==null)mixer.Apply(frame,Backdrop.Picture,mask,"prepared.png",84,0,ready);
            else gpu.Apply(frame,null,new FrameTone(),Backdrop.Picture,mask,"prepared.png",84,0,ready);
            var replaced=PixelsOf(frame);
            Check(replaced[bg]==ready[bg] && replaced[108*w+288]==source[108*w+288],
                "use the prepared picture without reopening it or mixing raw pixels");
        }
    }
    static void PictureLoading()
    {
        int started=0,errors=0;
        using(var resume=new ManualResetEvent(false))
        {
            var photos=new BackdropPhoto((path,w,h)=>{
                Interlocked.Increment(ref started);
                if(path=="old" && !resume.WaitOne(3000))throw new TimeoutException();
                if(path=="bad")throw new InvalidDataException("corrupt");
                return new[]{path=="new"?2:1,w,h};
            });
            Action<string> note=m=>{if(m.EndsWith("corrupt"))errors++;else throw new Exception(m);};
            Check(photos.Read("old",640,360,note)==null,"read off video thread");
            Check(SpinWait.SpinUntil(()=>Volatile.Read(ref started)==1,1500),"decoder started");
            for(int i=0;i<50;i++)
                Check(photos.Read("old"+i,640,360,note)==null,"loading stays private");
            Check(started==1,"one outstanding read regardless of input frequency");
            resume.Set();
            int[] current=null;
            Check(SpinWait.SpinUntil(()=>(current=photos.Read("new",640,360,note))!=null,3000)
                && current[0]==2 && started==2,"superseded picture cannot surface");
            Check(current==photos.Read("new",640,360,note),"share one decoded image");
            Check(SpinWait.SpinUntil(()=>(current=photos.Read("new",360,640,note))!=null,3000)
                && current[1]==360 && current[2]==640,"orientation change");
            Check(SpinWait.SpinUntil(()=>photos.Read("bad",360,640,note)==null && errors>0,3000),
                "corrupt background is reported, not displayed");
            for(int i=0;i<15;i++)photos.Read("bad",360,640,note);
            Check(errors==1 && started==4,"no retry or error flood");
            photos.Clear();
            Check(SpinWait.SpinUntil(()=>photos.Read("new",640,360,note)!=null,3000)
                && started==5,"load again after leaving photo mode");
        }
    }

    static void Occlusion(GpuEnhance gpu)
    {
        const int width=768,height=432;
        var scores=new float[Area*2];
        for(int i=0;i<Area;i++)scores[i+Area]=(i%192<96)?0:1;
        var mask=new PersonMask(scores,0,null);
        var data=new int[width*height];
        for(int y=0;y<height;y++)
        for(int x=0;x<width;x++)data[y*width+x]=x>=width/2?unchecked((int)0xffff0000):unchecked((int)0xff0000ff);
        var mixer=new BackdropMixer();
        using(var image=new Bitmap(width,height))
        {
            Put(image,data);
            if(gpu==null)mixer.Apply(image,Backdrop.Blur,mask,null,100);
            else gpu.Apply(image,null,0,Backdrop.Blur,mask,null,100);
            var result=PixelsOf(image);
            int spill=0;
            for(int x=width/2-48;x<width/2-2;x++)
                spill=Math.Max(spill,(result[height/2*width+x]>>16)&255);
            Console.WriteLine("{0} maximum foreground spill /255: {1}",gpu==null?"CPU":"GPU",spill);
            Check(spill<=3,"foreground cannot bleed into a blurred blue wall");
            Check((result[height/2*width+width/2+8]&0xffffff)==0xff0000,"foreground is unchanged");
            foreach(int side in new[]{384,512,192})
            {
                var next=new PersonMask(10);
                if(side>192) { next.HighSize=side;next.HighRes=new byte[side*side]; }
                for(int i=0;i<side*side;i++)next.Matte[i]=i%side>=side/2?(byte)255:(byte)0;
                Put(image,data);
                if(gpu==null)mixer.Apply(image,Backdrop.Blur,next,null,80);
                else gpu.Apply(image,null,0,Backdrop.Blur,next,null,80);
                Check(image.GetPixel(width/2-9,24).R<=3 && image.GetPixel(width/2+10,24).R==255,
                    "matte transition without changing background mode "+side);
            }
        }
    }
    sealed class Fake : PortraitEngine.IEvaluator
    {
        readonly Func<float[],float[][]> run;
        readonly Action closed;
        internal Fake(Func<float[],float[][]> task,Action exit){run=task;closed=exit;}
        public float[][] Evaluate(float[] data){return run(data);}
        public void Dispose(){closed();}
    }
    static void Fallback()
    {
        int failures=0,video=0,hair=0,disposed=0;
        var fallback=new PersonMask(0);
        using(var frame=new Bitmap(320,180))
        using(var engine=new PortraitEngine(x=>Interlocked.Increment(ref failures),delegate(VisionModel model,bool gpu){
            if(model.InputName=="src")
            {
                Interlocked.Increment(ref video);
                if(gpu)throw new NotSupportedException("no GPU");
                return new Fake(delegate(float[] data){
                    if(data[0]<.90 || data[288*512]>.01 || data[2*288*512]>.01)
                        throw new InvalidDataException("RGB input");
                    var alpha=new float[model.Lengths[0]];alpha[0]=1;
                    return new[]{alpha};
                },()=>Interlocked.Increment(ref disposed));
            }
            Interlocked.Increment(ref hair);
            throw new InvalidOperationException();
        }))
        {
            using(var paint=Graphics.FromImage(frame))paint.Clear(Color.Red);
            engine.Update(false,true,false,false,0,false,true,true);
            engine.Submit(frame);
            Check(SpinWait.SpinUntil(()=>engine.Refine(null)!=null,2500),"RVM fallback to CPU");
            Check(failures==1 && video==2 && hair==0 && engine.Refine(null).HighRes[0]==255,
                "GPU selection, RGB layout and no duplicate MODNet pass");
            engine.Update(false,false,false,false,1);
            Check(SpinWait.SpinUntil(()=>disposed==1,1200) && engine.Refine(fallback)==fallback,"disabled video session released");
        }
        using(var frame=new Bitmap(160,90))
        using(var engine=new PortraitEngine(null,delegate(VisionModel model,bool hardware){
            if(model.InputName=="src")throw new FileNotFoundException();
            return new Fake(input=>new[]{new float[model.Lengths[0]]},delegate{});
        }))
        {
            engine.Update(false,true,false,false,0,false,true);
            engine.Submit(frame);
            Check(SpinWait.SpinUntil(()=>engine.Refine(null)!=null,2000),"MODNet fallback when RVM absent");
            engine.Update(false,false,false,false,0,false,true);
            engine.Submit(frame);
            Check(engine.Refine(fallback)==fallback,"default segmenter retained while loading");
        }
    }
    static void Save(string file,float[] input)
    {
        var buffer=new byte[input.Length*4];
        Buffer.BlockCopy(input,0,buffer,0,buffer.Length);
        using(var stream=File.Open(file,FileMode.CreateNew,FileAccess.Write))stream.Write(buffer,0,buffer.Length);
    }
    static float[] Read(string file,int n)
    {
        Check(new FileInfo(file).Length==(long)n*4,"reference tensor size "+Path.GetFileName(file));
        var data=new float[n];
        Buffer.BlockCopy(File.ReadAllBytes(file),0,data,0,data.Length*4);
        return data;
    }
    static void SecondView()
    {
        var budget=new MatteBudget();
        Check(budget.Begin(31,11),"30 Hz starts with a complete mask");
        budget.Complete(31,46);
        Check(budget.Begin(31,9),"allow one late result");
        budget.Complete(31,42);
        Check(budget.Begin(31,10),"ignore short spikes");
        budget.Complete(31,36);
        int trials=0;
        for(int i=0;i<70;i++)
        {
            if(!budget.Begin(31,14))continue;
            trials++;
            budget.Complete(31,42);
        }
        Check(trials>0 && trials<=4,"persistent load uses sparse probes");
        bool restored=false;
        for(int i=0;i<48;i++)
        {
            if(!budget.Begin(31,12))continue;
            budget.Complete(31,23);
            if(!budget.Begin(31,12))continue;
            restored=true;
            budget.Complete(31,24);
            break;
        }
        Check(restored,"return to a balanced backend even if primary stays above 29 percent");
        for(int i=0;i<8;i++)
        {
            Check(budget.Begin(31,13),"keep the extra view under budget");
            budget.Complete(31,26);
        }
        Check(!budget.Begin(0,6),"frame priority always single pass");
        for(int i=0;i<8;i++)Check(!budget.Begin(15,9),"keep up with 60 Hz");
        Check(!budget.Begin(15,4) && !budget.Begin(15,4) && budget.Begin(15,4),"fast 60 Hz backend");

        const int n=192;
        var context=new MatteContext();
        var rgb=new float[3*Area];
        var scores=new float[2*Area];
        var primary=new PersonMask(20);
        for(int y=0,p=0;y<n;y++)
        for(int x=0;x<n;x++,p++)
        {
            bool body=x>=48 && x<100 && y>=44 && y<151;
            bool sleeve=x>=100 && x<116 && y>=74 && y<102;
            if(body)primary.Alpha[p]=255;
            rgb[p]=body || sleeve?.9f:-.6f;
            rgb[p+Area]=.35f;
            rgb[p+2*Area]=body || sleeve?-.25f:.75f;
            // Secondary sees the sleeve and also makes two mistakes.
            // A strip of wall touches the subject on the left. A separate
            // patch to the right has no contact with the subject.
            double u=(x-42+.5)*192/108,v=(y-42+.5)*192/108;
            if(u>=48 && u<100 && v>=44 && v<151 ||
               u>=100 && u<116 && v>=74 && v<102 ||
               u>=32 && u<48 && v>=60 && v<116 ||
               u>=127 && u<142 && v>=74 && v<110)scores[p+Area]=1;
        }
        float[] scaled=context.Input(rgb);
        Check(scaled[0]==rgb[0] && scaled[Area-1]==rgb[Area-1] &&
            Math.Abs(scaled[Area+46]-.35f)<.001f && scaled[n*95+92]>.8f,"context projection");
        Check(context.Repair(primary,scores,rgb),"recover attached sleeve");
        Check(primary.Alpha[n*88+109]>220 && primary.Recovered[n*88+109]>220,"supported foreground");
        Check(primary.Alpha[n*84+42]==0 && primary.Alpha[n*84+133]==0,"no chair or floating patch");
        Check(primary.Alpha[n*84+60]==255 && primary.Recovered[n*84+60]==0,"leave solid original untouched");
        var blank=new PersonMask(30);
        Check(!context.Repair(blank,scores,rgb) && blank.Recovered==null,"no new silhouette");
        Array.Clear(scores,0,scores.Length);
        Check(!context.Repair(blank,scores,rgb) && Array.TrueForAll(blank.Alpha,v=>v==0),"no carryover");
    }

    static void Actual(string folder,string mode)
    {
        var video=PortraitEngine.VideoModel;
        Check(video.Installed(folder),"verified RVM file");
        var image=new PortraitImage();
        var low=new float[Area*3];
        using(var portrait=new Bitmap(Path.Combine(folder,"portrait.jpg")))
        {
            image.Capture(portrait,512,true);
            new VisionImage(portrait).Input(low,true);
        }
        Size size=image.MatteSize();
        int n=size.Width*size.Height;
        var tensor=new float[n*3];
        image.ColorInput(tensor,size.Width,size.Height,false);
        Check(Array.TrueForAll(tensor,x=>x>=0 && x<=1),"normalised RVM input");
        if(mode=="--prepare")
        {
            Save(Path.Combine(folder,"rvm.input"),tensor);
            Save(Path.Combine(folder,"pph.input"),low);
            Console.WriteLine("RVM input [1,3,{0},{1}]",size.Height,size.Width);
            return;
        }
        bool native=mode=="--winml" || mode=="--winml-gpu";
        var spec=video.ForFrame(new long[]{1,3,size.Height,size.Width},n);
        using(var evaluator=native?new PortraitEngine.Evaluator(folder,spec,mode=="--winml-gpu"):null)
        {
            float[] first=null;
            for(int i=0;i<3;i++)
            {
                var alpha=native?evaluator.Evaluate(tensor)[0]:Read(Path.Combine(folder,"rvm-"+i+".f32"),n);
                var result=PortraitInference.Matte(alpha,size.Width,size.Height,40*i,null);
                Check(Array.Exists(result.HighRes,a=>a>240) && Array.Exists(result.HighRes,a=>a<8) &&
                    Array.Exists(result.HighRes,a=>a>22 && a<210),"foreground, wall and soft edge");
                if(first==null)first=(float[])alpha.Clone();
                else Check(Array.Exists(Difference(alpha,first),x=>x>.001f),"recurrent outputs change");
            }
            if(native)
            {
                evaluator.Reset();
                var fresh=evaluator.Evaluate(tensor)[0];
                Check(Array.TrueForAll(Difference(fresh,first),x=>x<.02f),"reset removes recurrent history");
                var detailed=(float[])evaluator.VideoInput(tensor,true)[0].Clone();
                Check(Array.Exists(Difference(detailed,first),x=>x>.04f),"quality changes recurrent grid");
                var restored=evaluator.VideoInput(tensor,false)[0];
                Check(Array.TrueForAll(Difference(restored,first),x=>x<.02f),"grid switch releases all old tensors");
            }
        }
    }
    static float[] Difference(float[] a,float[] b)
    {
        var result=new float[a.Length];
        for(int i=0;i<a.Length;i++)result[i]=Math.Abs(a[i]-b[i]);
        return result;
    }
    // The same frame must reach a given model unchanged when another
    // model is enabled. Otherwise turning on light can move a hair edge.
    // Moving periodic detail by a single camera pixel must not change
    // the average colour of the wall. Exercise both uniform and mixed tiles.
    static void BlurSampling(int width,int height,int amount,int period,bool vertical)
    {
        var mask=new PersonMask(0);
        for(int i=0;i<mask.Alpha.Length;i++)
            mask.Alpha[i]=(byte)(i%192<96?0:i%192<144?128:255);
        var mixer=new BackdropMixer();
        using(var frame=new Bitmap(width,height))
        {
            var input=new int[width*height];
            for(int phase=0;phase<=1;phase++)
            {
                for(int y=0,k=0;y<height;y++)
                for(int x=0;x<width;x++,k++)
                {
                    bool light=((vertical?x:y)+phase)%period<period/2;
                    input[k]=unchecked((int)0xff000000)|(light?0xf06020:0x1080c0);
                }
                Put(frame,input);
                mixer.Apply(frame,Backdrop.Blur,mask,null,amount);
                var output=PixelsOf(frame);
                int errors=0;
                for(int y=height/3;y<height*2/3;y++)
                for(int x=width/6;x<width*7/8;x++)
                {
                    if(Math.Abs(x-width/2)<width/10 || Math.Abs(x-width*3/4)<width/10)continue;
                    int i=y*width+x;
                    int expected=x<width/2?0x807070:x>=width*3/4?input[i]:
                        (input[i]&255)==32?0xb86848:0x487898;
                    if((output[i]>>24)!=-1 || (output[i]&0xffffff)!=(expected&0xffffff))errors++;
                }
                Check(errors==0,"blur phase "+phase+" at "+width+" period "+period+" amount "+amount);
            }
        }
    }

    static void Sampling()
    {
        foreach(var size in new[]{new Size(410,512),new Size(1279,721),new Size(481,302),new Size(2048,1152)})
        using(var frame=new Bitmap(size.Width,size.Height))
        {
            var input=new int[frame.Width*frame.Height];
            var rng=new Random(420);
            for(int i=0;i<input.Length;i++)
                input[i]=(i%13==0?0:unchecked((int)0xff000000))|rng.Next(1<<24);
            Put(frame,input);
            var image=new PortraitImage();
            image.Capture(frame,512,true);
            Size s=image.MatteSize();
            var matte=new float[3*s.Width*s.Height];
            var depth=new float[3*256*256];
            image.ColorInput(matte,s.Width,s.Height,true);
            image.Capture(frame,256,false,true);
            image.ColorInput(depth,256,256,false);
            image.Capture(frame,640,true,true);
            var together=new float[matte.Length];
            var combined=new float[depth.Length];
            Check(image.MatteSize()==s,"stable matte size with YuNet");
            image.ColorInput(together,s.Width,s.Height,true);
            image.ColorInput(combined,256,256,false);
            Check(Array.TrueForAll(Difference(matte,together),x=>x==0),"unchanged MODNet input with lighting");
            Check(Array.TrueForAll(Difference(depth,combined),x=>x==0),"unchanged MiDaS input with lighting");
            image.ColorInput(together,s.Width,s.Height,false);
            for(int y=0;y<s.Height;y+=47)for(int x=0;x<s.Width;x+=47)
            {
                int px=(2*x+1)*frame.Width/(2*s.Width),py=(2*y+1)*frame.Height/(2*s.Height);
                int rgb=input[py*frame.Width+px],i=y*s.Width+x;
                int red=rgb>>24==0?0:(rgb>>16)&255;
                int ratio=Math.Min(frame.Width/s.Width,frame.Height/s.Height);
                if(ratio>=2)
                {
                    int r=ratio>=4?2:1,area=4*r*r,sum=0;
                    for(int j=py-r;j<py+r;j++)
                    for(int k=px-r;k<px+r;k++)
                    {
                        int c=input[j*frame.Width+k];
                        if(c>>24!=0)sum+=(c>>16)&255;
                    }
                    int average=(sum+area/2)/area;
                    red=(3*red+average)/4;
                }
                Check(Math.Abs(together[i]-red/255f)<.00001f && Math.Abs(matte[i]-(red*2/255f-1))<.00001f,
                    "same source grid and hidden RGB for RVM and MODNet");
            }
        }
    }

    static int Changed(int[] a,int[] b)
    {
        Check(a.Length==b.Length,"same camera dimensions");
        int n=0;
        for(int i=0;i<a.Length;i++)if(a[i]!=b[i])n++;
        return n;
    }
    static int[] Render(string folder,Bitmap original,PersonMask fallback,Backdrop background,
        Effect flags,int blur=70,bool bypass=false)
    {
        var options=new CameraOptions{
            ModelFolder=folder, Features=flags, Background=background, PrioritizeQuality=true,
            Strength=80,
            FrameBudgetMs=33,Report=new QualityReport(),CompareOriginal=bypass,Blur=blur,
            Image=Path.Combine(folder,"astronaut.png")
        };
        var expected=flags;
        if(background!=Backdrop.Off && background!=Backdrop.Blur)expected&=~Effect.Depth;
        if(CameraAssets.Has(flags,Effect.VideoMatte))expected&=~Effect.Hair;
        var mixer=new BackdropMixer();
        var clock=Stopwatch.StartNew();
        using(var pipeline=new SuperResolution(s=>Console.WriteLine("Notice: "+s)))
        {
            while(clock.ElapsedMilliseconds<18000)
            {
                Bitmap frame=(Bitmap)original.Clone();
                try
                {
                    var currentMask=pipeline.RefineMask(frame,options,
                        background!=Backdrop.Off?fallback:null);
                    if(background!=Backdrop.Off)mixer.Apply(frame,background,currentMask,options.Image,blur,0,null,
                        pipeline.BackgroundDepth,pipeline.BackgroundDepthAmount);
                    if(bypass)return PixelsOf(frame);
                    int[] before=background==Backdrop.Remove?PixelsOf(frame):null;
                    pipeline.Process(ref frame,options);
                    var report=options.Report.Current;
                    if(report!=null && report.Failed!=0)throw new InvalidOperationException("Failed: "+report.Failed);
                    if(report!=null && (report.Applied&expected)==expected &&
                        (!CameraAssets.Has(expected,Effect.Framing) || !report.Face.IsEmpty))
                    {
                        if(CameraAssets.Has(flags,Effect.Hair) && CameraAssets.Has(flags,Effect.VideoMatte))
                            Check(CameraAssets.Has(report.Standby,Effect.Hair),"MODNet reserved when RVM active");
                        if(CameraAssets.Has(expected,Effect.VideoMatte|Effect.Hair))
                            Check(currentMask!=fallback && currentMask.Side==512,"real refined matte");
                        var result=PixelsOf(frame);
                        Check(!Array.Exists(result,p=>p>>24==0 && p!=0),"no source RGB under removed pixels");
                        if(before!=null && !CameraAssets.Has(flags,Effect.Framing))
                        {
                            int diff=0;
                            for(int i=0;i<before.Length;i++)if((before[i]>>24)!=(result[i]>>24))diff++;
                            Check(diff==0,"pipeline preserves selected matte");
                        }
                        Console.WriteLine("{0} {1} {2} ms",background,flags,clock.ElapsedMilliseconds);
                        return result;
                    }
                }
                finally{frame.Dispose();}
                Thread.Sleep(35);
            }
        }
        throw new TimeoutException("No fresh result: "+flags);
    }

    // Optional real-model comparison. Re-clone one exposure for every pass
    // including the warm-up frames. Do not write originals, masks or renders.
    static void StaticShoulder(string folder)
    {
        // Same 16:9 sampling and independent PP/RVM sessions as preview.
        // The flag touches the left shoulder but must not become a sleeve.
        const int w=640,h=360;
        using(var frame=new Bitmap(w,h))
        using(var net=new WinModel(folder,VisionModel.Person,false))
        using(var video=new PortraitEngine.Evaluator(folder,PortraitEngine.VideoModel.ForFrame(
            new long[]{1,3,288,512},288*512),false))
        {
            using(var g=Graphics.FromImage(frame))
            using(var source=new Bitmap(Path.Combine(folder,"astronaut.png")))
            {
                for(int x=0;x<w;x+=2)g.FillRectangle(x%4==0?Brushes.White:Brushes.Black,x,0,2,h);
                g.DrawImage(source,140,0,h,h);
            }
            var tracking=new BackgroundMotion();
            var context=new MatteContext();
            var low=new float[3*Area];
            var high=new float[3*512*288];
            PersonMask basic=null;
            long flag=0,face=0,pixels=0;
            for(int i=0;i<32;i++)
            {
                var input=new VisionImage(frame,true);
                var image=new PortraitImage();
                image.Capture(frame,512,true);
                input.Input(low,true);
                image.ColorInput(high,512,288,false);
                basic=input.Segment(net.Evaluate(low)[0],i*33,basic,context,net,low);
                var mask=PortraitInference.Matte(video.VideoInput(high,true)[0],512,288,i*33,null);
                mask.Reference=image.Reference;
                mask.Reference.Tick=basic.Reference.Tick=Environment.TickCount;
                // Follow may unmix colours in the output, not the next input.
                using(var copy=(Bitmap)frame.Clone())
                {
                    var result=tracking.Follow(copy,mask,basic,true);
                    if(i<24)continue;
                    for(int y=40;y<75;y++)
                    for(int x=43;x<58;x++)
                    {
                        flag+=result.Alpha[y*192+x];
                        face+=result.Alpha[(y-12)*192+x+40];
                        pixels++;
                    }
                }
            }
            Console.WriteLine("Static shoulder: wall {0}/255, face {1}/255",flag/pixels,face/pixels);
            Check(flag<8*pixels && face>225*pixels,"preserve the face without a flag on the shoulder");
        }
    }

    static void Pairs(string folder)
    {
        StaticShoulder(folder);
        using(var file=new Bitmap(Path.Combine(folder,"portrait.jpg")))
        using(var input=FrameOps.Scale(file,new Size(410,512),true))
        {
            var image=new VisionImage(input);
            var tensor=new float[3*Area];
            image.Input(tensor,true);
            PersonMask basic;
            using(var net=new WinModel(folder,VisionModel.Person,false))
                basic=image.Segment(net.Evaluate(tensor)[0],10,null);
            Check(basic.Side==384,"real PP-HumanSeg result");
            var original=PixelsOf(input);
            var off=Render(folder,input,basic,Backdrop.Off,Effect.None);
            Check(Changed(original,off)==0,"all effects off");
            var all=Effect.Depth|Effect.VideoMatte|Effect.Hair|Effect.Framing;
            Check(Changed(original,Render(folder,input,basic,Backdrop.Off,all,70,true))==0,"original preview");
            var remove=Render(folder,input,basic,Backdrop.Remove,Effect.None);
            Check(Array.Exists(remove,p=>p==0) && Array.Exists(remove,p=>p>>24==-1),"foreground cutout");
            var blur=Render(folder,input,basic,Backdrop.Blur,Effect.None);
            Check(Changed(off,blur)>1000,"blur enabled");
            Check(Changed(blur,Render(folder,input,basic,Backdrop.Blur,Effect.None,6))>1000,"blur strength");
            Check(Changed(blur,Render(folder,input,basic,Backdrop.Blur,Effect.Depth))>100,"MiDaS controls the background blur");
            Check(Changed(off,Render(folder,input,basic,Backdrop.Picture,Effect.None))>1000,"background replaced");
            foreach(var model in new[]{Effect.Hair,Effect.VideoMatte})
            {
                var matte=Render(folder,input,basic,Backdrop.Remove,model);
                Check(Changed(matte,remove)>100,"mask refinement "+model);
                var picture=Render(folder,input,basic,Backdrop.Picture,model);
                Check(Changed(matte,picture)>1000 && Array.TrueForAll(picture,p=>(p>>24)==-1),
                    "background fills full frame "+model);
            }
            foreach(var effect in new[]{Effect.Depth,Effect.Framing})
                Check(Changed(off,Render(folder,input,basic,Backdrop.Off,effect))>1000,"enabled "+effect);
            Check(Changed(blur,Render(folder,input,basic,Backdrop.Blur,all))>1000,"portrait combination");
            Check(Changed(original,PixelsOf(input))==0,"reference untouched");
        }
    }

    [MTAThread]
    public static void Main(string[] args)
    {
        Input();Contour();Motion();Occlusion(null);OpticalControls(null);PictureLoading();Fallback();Sampling();SecondView();
        BlurSampling(799,601,48,4,true);
        BlurSampling(1280,720,5,4,false);
        BlurSampling(2560,1440,48,8,true);
        BlurSampling(2577,1451,80,16,false);
        if(args.Length==1 && args[0]=="--gpu")using(var gpu=new GpuEnhance()){Occlusion(gpu);OpticalControls(gpu);}
        else if(args.Length==1)Actual(args[0],"");
        else if(args.Length==2 && args[0]=="--pairs")Pairs(args[1]);
        else if(args.Length==2)Actual(args[1],args[0]);
        Console.WriteLine("Matte: "+checks+" checks passed");
    }
}
