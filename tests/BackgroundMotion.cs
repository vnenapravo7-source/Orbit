using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

// No webcam, ONNX files, GPU or network needed. --gpu explicitly enables
// D3D11 validation on Windows. The video frames and photo are synthetic.
static class BackgroundMotionTests
{
    static int checks;
    static void Check(bool success,string label)
    {
        if(!success)throw new Exception(label);
        checks++;
    }

    static Bitmap Image(int w,int h,Func<int,int,int> color)
    {
        var bitmap=new Bitmap(w,h,PixelFormat.Format32bppArgb);
        var bits=Pixels.Lock(bitmap,ImageLockMode.WriteOnly);
        try
        {
            var row=new int[w];
            for(int y=0;y<h;y++)
            {
                for(int x=0;x<w;x++)row[x]=unchecked((int)0xff000000)|color(x,y);
                Marshal.Copy(row,0,IntPtr.Add(bits.Scan0,y*bits.Stride),w);
            }
        }
        finally{bitmap.UnlockBits(bits);}
        return bitmap;
    }

    static PersonMask Mask(Bitmap old,int n,Func<int,int,int> alpha)
    {
        var mask=new PersonMask(47){HighSize=n,HighRes=new byte[n*n]};
        for(int y=0,p=0;y<n;y++)
        for(int x=0;x<n;x++,p++)mask.HighRes[p]=(byte)alpha(x,y);
        PortraitInference.RefreshAlpha(mask);
        var bits=Pixels.Lock(old,ImageLockMode.ReadOnly);
        try{mask.Reference=new BackgroundMotion.Reference(bits);}
        finally{old.UnlockBits(bits);}
        return mask;
    }

    // Opposite motion of the face and the hand. The thin tufts extend
    // above the ellipse so a global translation cannot pass this check.
    static int Part(double x,double y,double shift)
    {
        double u=x-.40-shift,v=y-.38+shift*.4;
        bool head=u*u/.0169+v*v/.04<=1;
        double px=x-.745+shift*1.15,py=y-.43+shift*.30;
        bool hand=px*px/.0025+py*py/.0064<=1;
        bool hair=Math.Abs(u)<.112 && v>-.255 && v<-.075 &&
                  Math.Abs(u+.002*Math.Cos(v*37))%.023<.006;
        return hair || (head && v<-.11)?2:hand?3:head?1:0;
    }
    static Bitmap Scene(int width,int height,double shift)
    {
        return Image(width,height,(x,y)=>{
            int part=Part((x+.5)/width,(y+.5)/height,shift);
            return part==0?0x305491:part==2?0x261d1b:0xde875d;
        });
    }

    static void Movement(int side)
    {
        const int w=641,h=363;
        var motion=new BackgroundMotion();
        var mixer=new BackdropMixer();
        using(var reference=Scene(w,h,0))
        {
            var old=Mask(reference,side,(x,y)=>Part((x+.5)/side,(y+.5)/side,0)>0?255:0);
            var original=(byte[])old.Matte.Clone();
            foreach(double step in new[]{.057,-.083,.022})
            using(var target=Scene(w,h,step))
            {
                var tracked=motion.Follow(target,old);
                Check(tracked!=null && tracked.Time==old.Time && tracked.Side==side,"age and geometry");
                long before=0,after=0,gone=0,trail=0,fingers=0,hand=0,strands=0,hair=0;
                for(int y=0,p=0;y<side;y++)
                for(int x=0;x<side;x++,p++)
                {
                    if(original[p]!=old.Matte[p])throw new Exception("inference buffer mutated");
                    int region=Part((x+.5)/side,(y+.5)/side,step);
                    int a=tracked.Matte[p],truth=region==0?0:255;
                    before+=Math.Abs(truth-original[p]);after+=Math.Abs(truth-a);
                    if(truth==0 && original[p]==255){gone+=255;trail+=a;}
                    if(region==3){fingers+=255;hand+=a;}
                    if(region==2){strands+=255;hair+=a;}
                }
                Console.WriteLine("Matte {0}, shift {1:P1}, error {2:P1} of baseline, trail {3:P1}, hand {4:P1}, hair {5:P1}",
                    side,step,(double)after/before,(double)trail/gone,(double)hand/fingers,(double)hair/strands);
                Check(before>0 && after<before*.28,"motion improves current-frame opacity");
                Check(gone>0 && trail<gone*.12,"no stale outline");
                Check(fingers>0 && hand>fingers*.84,"independently moving hand");
                Check(strands>0 && hair>strands*.72,"hair supported by colour evidence");
                mixer.Apply(target,Backdrop.Remove,tracked,null,0);
                Check(target.GetPixel(0,0).ToArgb()==0,"no hidden RGB");
                Check(target.GetPixel((int)((.745-step*1.15)*w),(int)((.43-step*.3)*h)).A>230,
                    "row cache follows every frame, including direction changes");
            }
        }
    }

    static void Fallback()
    {
        var tracking=new BackgroundMotion();
        using(var original=Image(384,384,(x,y)=>x>=96 && x<172?0x767676:0x6a6a6a))
        using(var moved=Image(384,384,(x,y)=>x>=135 && x<211?0x767676:0x6a6a6a))
        {
            var source=Mask(original,384,(x,y)=>x>=96 && x<172?255:0);
            var fresh=Mask(moved,384,(x,y)=>x>=135 && x<211?255:0);
            var only=tracking.Follow(moved,source);
            Check(only.Matte[115]==255 && only.Matte[194]==0,"colour ambiguity preserves the model");
            fresh.Reference.Tick=Environment.TickCount;
            source.Reference.Tick=unchecked(fresh.Reference.Tick-110);
            var better=tracking.Follow(moved,source,fresh);
            Check(better.Matte[115]==0 && better.Matte[194]==255,"fresh semantic support for low contrast");
            fresh.Reference.Tick=unchecked(source.Reference.Tick-10);
            Check(tracking.Follow(moved,source,fresh).Matte[115]==255,"older prior cannot overwrite the mask");
            using(var other=new Bitmap(384,383))
                Check(tracking.Follow(other,source)==null,"reject old format");
            using(var cut=Image(384,384,(x,y)=>0xffffff))
            {
                // Use a deep black -> white cut, not a modest lighting change.
                using(var dark=Image(384,384,(x,y)=>0))
                    Check(tracking.Follow(cut,Mask(dark,384,(x,y)=>255))==null,"skip severe scene cut");
            }
            Check(tracking.Follow(moved,null)==null,"no invented foreground");
        }
        foreach(var size in new[]{new Size(1,1),new Size(63,79),new Size(105,287)})
        using(var image=Image(size.Width,size.Height,(x,y)=>0x526372))
        {
            var steady=Mask(image,512,(x,y)=>128);
            Check(Array.TrueForAll(tracking.Follow(image,steady).Matte,a=>a==128),"constant fractional mask on "+size);
        }
    }

    sealed class Fake : PortraitEngine.IEvaluator
    {
        public float[][] Evaluate(float[] input){return new[]{new float[input.Length/3]};}
        public void Dispose(){}
    }
    static void Anchors()
    {
        using(var red=Image(177,95,(x,y)=>0xff0000))
        using(var blue=Image(177,95,(x,y)=>0x0000ff))
        {
            var pp=new VisionImage(red).Segment(new float[192*192*2],0,null);
            Check(pp.Reference!=null && pp.Reference.Rgb[0]==0xff0000,"PP-HumanSeg reference");
            foreach(bool video in new[]{false,true})
            using(var engine=new PortraitEngine(null,delegate(VisionModel model,bool gpu){return new Fake();}))
            {
                engine.Update(false,!video,false,false,0,false,video);
                engine.Submit(red);
                PersonMask first=null,second=null;
                Check(SpinWait.SpinUntil(()=>(first=engine.Refine(null))!=null,2000),"publish first matte");
                Check(first.Reference!=null && first.Reference.Rgb[0]==0xff0000,"RGB reference");
                Check(SpinWait.SpinUntil(()=>{
                    engine.Submit(blue);
                    second=engine.Refine(null);
                    return second!=null && second!=first;
                },2000),"publish second matte");
                Check(second.Reference.Rgb[0]==0x0000ff && first.Reference.Rgb[0]==0xff0000,
                      "mutating a reused capture slot cannot affect "+(video?"RVM":"MODNet"));
            }
        }
    }

    static void Apply(GpuEnhance gpu,BackdropMixer cpu,Bitmap frame,Backdrop mode,PersonMask mask,string file)
    {
        if(gpu==null)cpu.Apply(frame,mode,mask,file,100);
        else gpu.Apply(frame,null,0,mode,mask,file,100);
    }
    static int Gradient(int x){return Math.Max(0,Math.Min(255,(x-188)*32));}
    static void Compositing(GpuEnhance gpu)
    {
        var mixer=new BackdropMixer();
        // Six columns of red foreground are labelled as uncertain by the
        // synthetic model. Check the original wall outside that band.
        using(var scene=Image(512,288,(x,y)=>x>=256?0xff0000:0x0000ff))
        {
            var mask=Mask(scene,512,(x,y)=>x<256?0:x<262?95:255);
            Apply(gpu,mixer,scene,Backdrop.Blur,mask,null);
            int spill=0;
            for(int x=228;x<253;x++)spill=Math.Max(spill,(int)scene.GetPixel(x,144).R);
            Console.WriteLine("{0} maximum uncertain-edge red spill {1}/255",gpu==null?"CPU":"D3D11",spill);
            Check(spill<=3 && scene.GetPixel(240,144).B>250,"background-only blur");
            Check(scene.GetPixel(320,144).R==255,"solid foreground remains intact");
        }
        using(var bars=Image(513,279,(x,y)=>((x+y)&1)==0?0xffffff:0))
        {
            var mask=Mask(bars,384,(x,y)=>0);
            Apply(gpu,mixer,bars,Backdrop.Blur,mask,null);
            Check(Math.Abs(bars.GetPixel(257,145).G-128)<8,"reject periodic sampling aliases");
        }
        string name=Path.Combine(Path.GetTempPath(),"sTools-motion-"+Guid.NewGuid().ToString("N")+".png");
        bool created=false;
        try
        {
            using(var bg=Image(20,25,(x,y)=>0x0000ff))
            using(var file=new FileStream(name,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {created=true;bg.Save(file,ImageFormat.Png);}
            using(var input=Image(384,384,(x,y)=>(Gradient(x)<<16)|((255-Gradient(x))<<8)))
            using(var baseline=(Bitmap)input.Clone())
            {
                var mask=Mask(input,384,(x,y)=>Gradient(x));
                var adjusted=new BackgroundMotion().Follow(input,mask,null,true);
                Apply(gpu,mixer,baseline,Backdrop.Picture,mask,name);
                Apply(gpu,mixer,input,Backdrop.Picture,adjusted,name);
                var edge=input.GetPixel(192,190);
                int prior=baseline.GetPixel(192,190).G;
                Console.WriteLine("Old wall in transition {0}/255 -> {1}/255",prior,edge.G);
                Check(prior>40 && edge.G<prior*.55 && edge.R>88,"suppress original wall on replacement");
                Check(input.GetPixel(350,190).R==255 && input.GetPixel(40,190).B>250,
                      "new picture and foreground are not recoloured");
            }
        }
        finally{if(created)File.Delete(name);}
    }

    static int Texture(int x,int y)
    {
        int a=(int)(120+54*Math.Sin(.066*x+.032*y)+42*Math.Cos(.081*y-.017*x));
        int b=(int)(105+71*Math.Sin(.112*x-.033*y)+21*Math.Cos(.077*y-.103*x));
        return (a<<16)|(b<<8)|((a+b)>>1);
    }
    static int Shift(double y)
    {
        return (int)Math.Round(-12+42*Math.Min(1,Math.Max(0,(.45-y)/.17)));
    }
    // A textured subject moves independently of its shoulders. A global
    // translation and projecting all colour differences onto alpha both fail.
    static void TextureMotion()
    {
        const int w=864,h=576,side=384;
        var motion=new BackgroundMotion();
        using(var reference=Image(w,h,(x,y)=>x>=w/4 && x<3*w/4?Texture(x,y):0x514171))
        {
            var source=Mask(reference,side,(x,y)=>x>=side/4 && x<3*side/4?255:0);
            using(var background=Image(w,h,(x,y)=>x>=w/4 && x<3*w/4?Texture(x,y):Texture(y,x)))
            {
                var stable=motion.Follow(background,source);
                Check(stable!=null && System.Linq.Enumerable.SequenceEqual(stable.Matte,source.Matte),
                    "a moving monitor behind a stationary person cannot change their contour");
            }
            using(var current=Image(w,h,(x,y)=>{
                int u=x-Shift((y+.5)/h);
                return u>=w/4 && u<3*w/4?Texture(u,y):0x514171;
            }))
            {
                int[] before=new int[w*h],after=new int[w*h];
                var bits=Pixels.Lock(current,ImageLockMode.ReadOnly);
                try{Pixels.Copy(bits,before);}finally{current.UnlockBits(bits);}
                var tracked=motion.Follow(current,source);
                bits=Pixels.Lock(current,ImageLockMode.ReadOnly);
                try{Pixels.Copy(bits,after);}finally{current.UnlockBits(bits);}
                Check(System.Linq.Enumerable.SequenceEqual(before,after),"defocus cannot repaint camera RGB");
                int errors=0,stale=0,holes=0;
                for(int y=0,k=0;y<side;y++)
                for(int x=0;x<side;x++,k++)
                {
                    double u=x+.5-Shift((y+.5)/side)*side/(double)w;
                    int truth=u>=side/4 && u<3*side/4?255:0;
                    if(source.Matte[k]!=truth)stale++;
                    if(Math.Abs(tracked.Matte[k]-truth)>96)errors++;
                    if(u>side/4+4 && u<3*side/4-4 && tracked.Matte[k]<224)holes++;
                }
                Console.WriteLine("Texture: {0} stale pixels, {1} after, {2} holes",stale,errors,holes);
                Check(errors<stale/4 && holes==0,"match moving upper and lower body independently");
            }
        }
    }

    static void ExposedEdge()
    {
        const int w=864,h=576,n=384,step=54;
        foreach(bool left in new[]{true,false})
        using(var reference=Image(w,h,(x,y)=>(left?x<w/3:x>=2*w/3)?Texture(x,y):0x514171))
        using(var frame=Image(w,h,(x,y)=>{
            int u=x+(left?-step:step);
            return (left?u>=0 && u<w/3:u>=2*w/3 && u<w)?Texture(u,y):0x514171;
        }))
        {
            var source=Mask(reference,n,(x,y)=>(left?x<n/3:x>=2*n/3)?255:0);
            var blurred=new BackgroundMotion().Follow(frame,source);
            int exposed=0;
            for(int y=0;y<n;y++)
            for(int x=0;x<24;x++)if(blurred.Matte[y*n+(left?x:n-1-x)]>0)exposed++;
            Check(exposed==0,"defocus must not retain an edge after the subject moves away");
            var mask=new BackgroundMotion().Follow(frame,source,null,true);
            int leaked=0,holes=0;
            for(int y=0;y<n;y++)
            for(int x=0;x<n;x++)
            {
                int opacity=mask.Matte[y*n+(left?x:n-1-x)];
                if(x<24 && opacity>0)leaked++;
                if(x>=24 && x<152 && opacity<192)holes++;
            }
            Check(leaked==0 && holes==0,"a newly visible strip cannot inherit a solid edge");
            new BackdropMixer().Apply(frame,Backdrop.Remove,mask,null,0);
            Check(frame.GetPixel(left?20:w-20,100).ToArgb()==0,"no hidden RGB on revealed wall");
        }
    }

    static void StationaryHem()
    {
        // The textured upper body moves up but the shirt still fills the
        // bottom of the frame. Extrapolating the head vector opens a hole.
        const int w=864,h=576,n=384;
        Func<int,int,int> color=(x,y)=>x<w/4 || x>=w*3/4?0x514171:
            y>h*3/4?0x884433:Texture(x,y);
        using(var reference=Image(w,h,color))
        using(var frame=Image(w,h,(x,y)=>color(x,y+9)))
        {
            var source=Mask(reference,n,(x,y)=>x>=n/4 && x<n*3/4?255:0);
            var mask=new BackgroundMotion().Follow(frame,source);
            int holes=0;
            for(int y=n-6;y<n;y++)
            for(int x=n/3;x<n*2/3;x++)
                if(mask.Matte[y*n+x]<225)holes++;
            Check(holes==0,"a moving head must not blur a stationary shirt at the frame edge: "+holes);
        }
    }

    static void WeakSupport(GpuEnhance gpu)
    {
        // A small semi-transparent patch surrounded by the person has
        // almost no colour weight. Rounding support to zero makes it black.
        var mixer=new BackdropMixer();
        using(var uniform=Image(768,432,(x,y)=>0x909090))
        {
            var mask=Mask(uniform,384,(x,y)=>Math.Abs(x-192)<12 && Math.Abs(y-192)<16?132:255);
            Apply(gpu,mixer,uniform,Backdrop.Blur,mask,null);
            int deviation=0;
            for(int y=196;y<235;y++)
            for(int x=360;x<410;x++)
                deviation=Math.Max(deviation,Math.Abs(uniform.GetPixel(x,y).R-144));
            Console.WriteLine("Weak support drift: "+deviation);
            Check(deviation<=3,"defocus on an even wall must not paint dark patches");
        }
    }


    static void SeparateHand(GpuEnhance gpu,bool withRecent)
    {
        const int w=864,h=576,n=384,step=54;
        using(var reference=Image(w,h,(x,y)=>x>=w/4 && x<w/2?Texture(x,y):x>=660 && x<720 && y>=225 && y<285 ? 0xfeb266 : 0x514171))
        using(var current=Image(w,h,(x,y)=>x>=w/4+step && x<w/2+step?Texture(x-step,y):x>=660-step && x<720-step && y>=225 && y<285 ? 0xfeb266:0x514171)){
            var source=Mask(reference,n,(x,y)=>x>=n/4 && x<n/2 || x>=293 && x<320 && y>=150 && y<190 ?255:0);
            var fresh=Mask(current,n,(x,y)=>x>=n/4+24 && x<n/2+24 || x>=269 && x<296 && y>=150 && y<190?255:0);
            var motion=new BackgroundMotion();
            fresh.Reference.Tick=Environment.TickCount;
            source.Reference.Tick=unchecked(fresh.Reference.Tick-110);
            var mask=motion.Follow(current,source,withRecent?fresh:null,true);
            int spill=0,hand=0;
            for(int y=150;y<190;y++)for(int x=269;x<344;x++){
                int a=mask.Matte[y*n+x];
                if(x>=317 && x<344 && a>192)spill++;
                if(x>=269 && x<296 && a>192)hand++;
            }
            Console.WriteLine("Separate hand opaque: "+hand+" / 1080; uncovered wall opaque: "+spill+" / 1080");
            Check(hand>=1026 && spill<22,"an untextured hand cannot inherit the pullover's displacement");
            Apply(gpu,new BackdropMixer(),current,Backdrop.Remove,mask,null);
            Check(current.GetPixel(735,251).ToArgb()==0,"moving hand must not expose the old wall");
        }
    }

    static void Slit(GpuEnhance gpu)
    {
        // A thin gap between fingers may fall between all four reduced taps.
        using(var reference=Image(1280,720,(x,y)=>y>=295 && y<=296 && x%2==0?0xffffff:0))
        {
            var mask=Mask(reference,512,(x,y)=>y==210?0:255);
            Apply(gpu,new BackdropMixer(),reference,Backdrop.Blur,mask,null);
            int even=reference.GetPixel(640,295).R,odd=reference.GetPixel(641,295).R;
            Console.WriteLine("Slit contrast: "+even+" / "+odd);
            Check(Math.Abs(even-odd)<150 && odd>=20 && even<=200,"thin aperture must not reveal raw stripes");
            Check(reference.GetPixel(640,270).R==0,"solid foreground must not absorb the gap");
        }
    }

    static void WallLighting()
    {
        const int n=384;
        using(var reference=Image(864,576,(x,y)=>x>=288 && x<576?0x8c8c8c:0x646464))
        using(var current=Image(864,576,(x,y)=>0x8c8c8c))
        {
            var source=Mask(reference,n,(x,y)=>x>=128 && x<256?255:0);
            var motion=new BackgroundMotion();
            var mask=motion.Follow(current,source);
            Check(mask!=null && System.Linq.Enumerable.SequenceEqual(mask.Matte,source.Matte),
                "lighting the wall must not erase a stationary subject");
            var fresh=Mask(current,n,(x,y)=>x>=128 && x<256?255:0);
            source.Reference.Tick=unchecked(fresh.Reference.Tick-85);
            mask=motion.Follow(current,source,fresh,true);
            Check(mask!=null && System.Linq.Enumerable.SequenceEqual(mask.Matte,source.Matte),
                "a newer exposure must preserve a stationary subject during replacement");
        }
    }

    // At 1440p a patterned background was classified as opaque dots up
    // to 340 camera pixels away from the head. Move the pattern by one
    // camera pixel as the subject's exposure changes.
    static void FalseForeground(int n)
    {
        const int w=2560,h=1440;
        using(var reference=Image(w,h,(x,y)=>0x010101*(x>=960 && x<1600 || (x+7*y)%11==0?195:60)))
        {
            var source=Mask(reference,n,(x,y)=>x>=3*n/8 && x<5*n/8?255:0);
            var motion=new BackgroundMotion();
            for(int phase=0;phase<=2;phase++)
            using(var target=Image(w,h,(x,y)=>0x010101*(x>=960 && x<1600?150:(x+7*y+phase)%11==0?195:60)))
            {
                var mask=motion.Follow(target,source);
                int specks=0,holes=0;
                for(int y=0,p=0;y<n;y++)
                for(int x=0;x<n;x++,p++)
                {
                    if(x<3*n/8-2 || x>=5*n/8+2){if(mask.Matte[p]>32)specks++;}
                    else if(x>3*n/8+2 && x<5*n/8-2 && mask.Matte[p]<220)holes++;
                }
                Console.WriteLine("Texture phase {0} grid {1}: {2} false foreground, {3} holes",phase,n,specks,holes);
                Check(specks==0 && holes==0,"periodic background cannot borrow the foreground");
            }
        }
    }

    // RVM can leave a disconnected, high-contrast line hundreds of
    // pixels long but one sample wide on a periodic background. The same
    // width at a connected tuft of hair must remain intact.
    static void StripeRemnants()
    {
        foreach(int n in new[]{384,512})
        using(var frame=Image(640,360,(x,y)=>0xa3a3a3))
        {
            int half=n/2;
            var raw=Mask(frame,n,(x,y)=>x==12 && y<170 || y==8 && x>half?153:
                x>=half-40 && x<half+40 && y>=half?255:
                x==half+8 && y>=half-120?185:
                x==y && x>40 && x<half-30?191:0);
            var clean=new BackgroundMotion().Follow(frame,raw,null,false,0,0);
            Check(clean.Matte[55*n+12]==0 && clean.Matte[8*n+half+57]==0,
                "drop an isolated scanline regardless of its total opacity");
            Check(clean.Matte[(half-55)*n+half+8]==185 && clean.Matte[72*n+72]==191,
                "preserve connected and oblique strands");
        }
    }

    static void StillContours()
    {
        StripeRemnants();
        const int n=384;
        using(var frame=Image(768,432,(x,y)=>0x808080))
        {
            var motion=new BackgroundMotion();
            int raw=0,filtered=0,prior=0;
            for(int i=0;i<15;i++)
            {
                int a=(i&1)==0?80:168;
                var original=Mask(frame,n,(x,y)=>
                  x>=145 && x<=250 && y>=70 || x==188 && y>=16 || x==110 && y>=90 && y<=120 ||
                  (Math.Abs(x-54)<=10 && Math.Abs(y-193)<=18) || (x==80 && y==40)?255:
                  x==144 && y>=70?a:0);
                int j=40*n+80;
                var shown=motion.Follow(frame,original);
                Check(original.Matte[j]==255 && shown.Matte[j]==0,"no single-pixel island, immutable ML output");
                Check(shown.Matte[17*n+188]==255 && shown.Matte[193*n+54]==255,"connected hair and independent hand survive");
                int value=shown.Matte[120*n+144];
                if(i>0){raw+=88;filtered+=Math.Abs(value-prior);}
                prior=value;
            }
            Check(filtered<raw*.45,"stationary contour flicker reduced");
            var empty=Mask(frame,n,(x,y)=>0);
            Check(Array.TrueForAll(motion.Follow(frame,empty).Matte,a=>a==0),"no trailing opacity after person leaves");
        }
    }

    // The camera renders at 30/60 Hz and the matte arrives at 7-15 Hz.
    // Re-projecting one result onto the same scene is not another inference.
    static void ObservationCadence()
    {
        const int n=384;
        using(var frame=Image(768,432,(x,y)=>0x808080))
        {
            var once=new BackgroundMotion();
            var repeated=new BackgroundMotion();
            int worst=0,oscillation=0;
            for(int i=0;i<12;i++)
            {
                int alpha=(i&1)==0?80:168;
                var source=Mask(frame,n,(x,y)=>x>144 && x<250?255:x==144?alpha:0);
                int p=120*n+144;
                int expected=once.Follow(frame,source).Matte[p];
                int first=repeated.Follow(frame,source).Matte[p],actual=first;
                for(int k=0;k<2+i%5;k++)actual=repeated.Follow(frame,source).Matte[p];
                worst=Math.Max(worst,Math.Abs(actual-expected));
                oscillation=Math.Max(oscillation,Math.Abs(first-actual));
            }
            Console.WriteLine("Repeated observation: worst shift {0}, within-result drift {1}",worst,oscillation);
            Check(worst<=1 && oscillation<=1,"render rate cannot amplify a stationary contour");
        }
    }

    static void PairedExposures()
    {
        var blur=new CameraOptions{Background=Backdrop.Blur,PrioritizeQuality=true};
        var slider=new CameraOptions{Background=Backdrop.Blur,PrioritizeQuality=true,Blur=77};
        Check(blur.PairMatte && !new CameraOptions{PrioritizeQuality=true}.PairMatte &&
            !new CameraOptions{Background=Backdrop.Remove}.PairMatte &&
            !new CameraOptions{Background=Backdrop.Blur,PrioritizeQuality=true,Hidden=true}.PairMatte,
            "only live quality backgrounds keep an exposure");
        foreach(var mode in new[]{Backdrop.Blur,Backdrop.Remove,Backdrop.Picture})
        using(var queue=new MatteFrame())
        {
            Check(new CameraOptions{Background=mode,PrioritizeQuality=true}.PairMatte,"pair all background modes");
            var tracking=new BackgroundMotion();
            PersonMask last=null;
            for(int t=0;t<27;t++)
            {
                int left=28+(int)(19*Math.Sin(t*.9));
                Bitmap sample=Image(384,216,(x,y)=>x/2>=left && x/2<left+80?0x797979:0x747474);
                var next=Mask(sample,192,(x,y)=>x>=left && x<left+80?255:0);
                if(t==12)queue.Reconfigure(blur,slider);
                bool ready=queue.Take(ref sample,t*33);
                Check(ready==(t!=0) && ready==(sample!=null),"one exposure of warmup, no slider stalls");
                if(ready)using(sample)
                {
                    var exact=tracking.Follow(sample,last,last,mode!=Backdrop.Blur);
                    Check(exact!=null,"previous capture and inference available");
                    int error=0;
                    for(int x=0;x<192;x++)
                        if((sample.GetPixel(2*x,109).R>118)!=(exact.Alpha[96*192+x]>=128))error++;
                    Check(error<2,"low-contrast fast movement aligned with its own inference "+mode+" t="+t+" loss="+error);
                }
                last=next;
            }
        }
        foreach(var change in new[]{
            new CameraOptions{Background=Backdrop.Blur,PrioritizeQuality=true,Hidden=true},
            new CameraOptions{Background=Backdrop.Blur,PrioritizeQuality=true,Revision=8},
            new CameraOptions{Background=Backdrop.Blur,PrioritizeQuality=true,Zoom=125},
            new CameraOptions{Background=Backdrop.Blur,PrioritizeQuality=true,Flip=true},
            new CameraOptions{Background=Backdrop.Blur,PrioritizeQuality=true,VisionGpu=true},
            new CameraOptions{Background=Backdrop.Blur,PrioritizeQuality=true,Preview=true},
            new CameraOptions{Background=Backdrop.Picture,PrioritizeQuality=true},
            new CameraOptions{Background=Backdrop.Blur},new CameraOptions()})
        using(var queue=new MatteFrame())
        {
            var sample=new Bitmap(72,40);
            Check(!queue.Take(ref sample,1),"arm pairing");
            queue.Reconfigure(blur,change);
            sample=new Bitmap(72,40);
            Check(!queue.Take(ref sample,2),"old raw exposure cannot cross a privacy, output or geometry change");
            sample=new Bitmap(40,72);
            Check(!queue.Take(ref sample,3),"size mismatch is dropped");
            for(int t=1;t<=3;t++)
            {
                var slow=sample=new Bitmap(40,72);
                Check(queue.Take(ref sample,3+150*t) && sample==slow,"stalls do not replay old frames or halve slow streams");
                slow.Dispose();
            }
            sample=new Bitmap(40,72);
            Check(!queue.Take(ref sample,485),"fast input recovers after a stall");
            queue.Clear();
        }
    }

    static void DelayedMatting()
    {
        var cadence=new PortraitEngine.MatteCadence();
        var compact=new PersonMask(95000);
        var precise=new PersonMask(0);
        Check(cadence.Select(null,null,0)==null,"no unmasked output at startup");
        Check(cadence.Select(precise,compact,280)==precise,"initial refinement");
        Check(cadence.Select(precise,compact,481)==compact,"immediate fallback on expiry");
        for(int i=1;i<=6;i++)
        {
            precise=new PersonMask(i*280);
            for(int step=0;step<280;step+=17+i)
                Check(cadence.Select(precise,compact,precise.Time+280+step)==compact,
                      "sporadic slow result cannot flash the precise mask");
        }
        Check(cadence.Select(precise,null,precise.Time+559)==null,"expired result remains unusable");
        precise=new PersonMask(1960);
        Check(cadence.Select(precise,compact,2240)==compact,"slow result stays on compact");
        precise=new PersonMask(2210);
        Check(cadence.Select(precise,compact,2270)==compact,"one fast sample is not recovery");
        Check(cadence.Select(precise,compact,2285)==compact,"repainting cannot count as recovery");
        Check(cadence.Select(precise,null,2286)==precise,"fresh precision available without compact fallback");
        precise=new PersonMask(2300);
        Check(cadence.Select(precise,compact,2350)==precise,"sustained recovery restores precision");
        Check(cadence.Select(precise,compact,2800)==compact,"second outage");
        cadence.Reset();
        var restarted=new PersonMask(0);
        Check(cadence.Select(restarted,compact,50)==restarted,"new camera epoch clears recovery");
    }

    static void OpaqueDisagreement()
    {
        const int n=384;
        using(var frame=Image(768,432,(x,y)=>x<236?0x292f42:0x9caab2))
        using(var moved=Image(768,432,(x,y)=>x>84 && x<158 && y<170?0xdea774:
            x<236?0x292f42:0x9caab2))
        {
            Func<int,int,int> subject=(x,y)=>x>=144 && x<246 && y>=70?255:0;
            // Both networks agree on the face. Only the larger one sees a
            // tall static object, and an isolated hand to the right.
            var source=Mask(frame,n,(x,y)=>x>40 && x<90 && y<220 ||
                x>290 && x<332 && y>91 && y<152?255:subject(x,y));
            int backdrop=64*n+60,face=108*n+192,hand=130*n+310;
            foreach(int strength in new[]{0,50,100})
            {
                var tracker=new BackgroundMotion();
                var guide=Mask(frame,n,subject);
                for(int i=0;i<8;i++)
                    Check(tracker.Follow(frame,source,guide,false,strength,0).Matte[backdrop]==255,
                        "one compact observation is not a consensus");
                for(int i=0;i<7;i++)
                {
                    guide=Mask(frame,n,subject);
                    source.Reference.Tick=unchecked(guide.Reference.Tick-190);
                    var output=tracker.Follow(frame,source,guide,false,strength,0);
                    Check(output.Matte[face]==255 && output.Matte[hand]==255,"protect face and hand");
                    if(i==6)Check(output.Matte[backdrop]==(strength==0?255:strength==50?64:0),
                        "adjustable sustained background contradiction");
                }
                if(strength>0)
                    Check(tracker.Follow(frame,source,guide,false,99,100).Matte[backdrop]<10,
                        "slider changes do not flash an already rejected object");
                var arriving=Mask(moved,n,(x,y)=>x>40 && x<90 && y<220?255:subject(x,y));
                Check(tracker.Follow(moved,arriving,guide,false,99,100).Matte[backdrop]==255,
                    "release immediately when a hand enters");
                guide.Reference.Tick=unchecked(Environment.TickCount-600);
                Check(tracker.Follow(frame,source,guide,false,strength,0).Matte[backdrop]==255,
                    "ignore an expired compact observation");
            }
        }
    }

    static void CutoutObjects(GpuEnhance gpu)
    {
        const int n=384;
        using(var frame=Image(n,n,(x,y)=>0xa46e40))
        {
            Func<int,int,int> subject=(x,y)=>x>=144 && x<246 && y>=70?255:
                x>=138 && x<144 && y>=70?113:0;
            var source=Mask(frame,n,(x,y)=>x>40 && x<89 && y<210 ||
                x>290 && x<332 && y>91 && y<152?255:subject(x,y));
            var tracker=new BackgroundMotion();
            PersonMask matte=null;
            for(int i=0;i<8;i++)
            {
                var guide=Mask(frame,n,subject);
                source.Reference.Tick=guide.Reference.Tick;
                using(var copy=(Bitmap)frame.Clone())
                    matte=tracker.Follow(copy,source,guide,true,0,0);
            }
            Check(matte.Matte[64*n+60]==0 && matte.Matte[64*n+88]==0,
                "remove static disagreement through its outer edge");
            Check(matte.Matte[110*n+140]==113 && matte.Matte[130*n+310]==255,
                "retain translucent hair and isolated hand");
            var mixer=new BackdropMixer();
            using(var cut=(Bitmap)frame.Clone())
            {
                Apply(gpu,mixer,cut,Backdrop.Remove,matte,null);
                Check(cut.GetPixel(60,64).ToArgb()==0 && cut.GetPixel(140,110).A==113,
                    "no hidden RGB behind removed object, keep soft alpha");
            }
            using(var photo=(Bitmap)frame.Clone())
            {
                var ready=new int[n*n];
                for(int k=0;k<ready.Length;k++)ready[k]=unchecked((int)0xff2050ae);
                if(gpu==null)mixer.Apply(photo,Backdrop.Picture,matte,"ready.png",0,0,ready);
                else gpu.Apply(photo,null,new FrameTone(),Backdrop.Picture,matte,"ready.png",0,0,ready);
                Check(photo.GetPixel(60,64).ToArgb()==ready[0] &&
                    photo.GetPixel(310,130)==frame.GetPixel(310,130),"replace object only");
            }
        }
    }

    static void StaticEdge()
    {
        const int n=384;
        using(var frame=Image(n,n,(x,y)=>0x804830))
        {
            var source=Mask(frame,n,(x,y)=>x>=40 && x<92 && y<214 ||
                x>=144 && x<246 && y>=70?255:0);
            var tracker=new BackgroundMotion();
            foreach(int strength in new[]{50,70,100})
            {
                PersonMask result=null;
                for(int i=0;i<8;i++)
                {
                    var guide=Mask(frame,n,(x,y)=>x>=144 && x<246 && y>=70?255:0);
                    // One row of less certain background inside a tall
                    // disagreement should not remain as a sharp bar.
                    for(int x=54;x<70;x++)guide.Matte[66*n+x]=guide.Matte[67*n+x]=115;
                    PortraitInference.RefreshAlpha(guide);
                    source.Reference.Tick=guide.Reference.Tick;
                    result=tracker.Follow(frame,source,guide,false,strength,0);
                }
                int level=result.Matte[56*n+60];
                Check(result.Matte[66*n+60]==level,"no one-cell bar inside the rejected object");
                Check(result.Matte[56*n+91]==level,"partial edge strength applied exactly once");
                Check(result.Matte[95*n+190]==255,"no change to agreed foreground");
            }
        }
    }

    static void Controls()
    {
        const int n=384;
        using(var frame=Image(768,432,(x,y)=>x>=320 && x<496?0xdead90:
            x>=220 && x<320?0x303540:0x9caab2))
        {
            // A strip of chair reaches the shoulder on the right, but the
            // same fabric is exposed above and below it. A separate opaque
            // hand must survive, even when absent from the compact model.
            var source=Mask(frame,n,(x,y)=>x>=160 && x<248 && y>=70 ||
                x>=61 && x<79 && y>=120 && y<170?255:
                x>=110 && x<160 && y>=130 && y<166?177:0);
            var guide=Mask(frame,n,(x,y)=>x>=160 && x<248 && y>=70?255:0);
            var tracker=new BackgroundMotion();
            int p=n*145+138;
            int first=tracker.Follow(frame,source,null,false,0,0).Matte[p];
            int middle=tracker.Follow(frame,source,null,false,40,0).Matte[p];
            var strong=tracker.Follow(frame,source,null,false,100,0);
            Check(first==177 && middle<first && strong.Matte[p]<middle,"connected chair control");
            Check(strong.Matte[145*n+70]==255 && strong.Matte[145*n+190]==255,"hand and face survive");
            // A different-colour patch has no colour path to known
            // background. Only an independent and current vote can trim it.
            var uncertain=Mask(frame,n,(x,y)=>x>=160 && x<248?255:
                x>=110 && x<160?175:0);
            guide.Reference.Tick=uncertain.Reference.Tick=Environment.TickCount;
            int alone=tracker.Follow(frame,uncertain,null,false,70,0).Matte[p];
            int fused=tracker.Follow(frame,uncertain,guide,false,70,0).Matte[p];
            guide.Reference.Tick=unchecked(uncertain.Reference.Tick-400);
            int expired=tracker.Follow(frame,uncertain,guide,false,70,0).Matte[p];
            Check(alone==175 && fused<alone && expired==alone,"require a current compact vote");
            Check(uncertain.Matte[p]==175,"fusion preserves original model");
            var cutout=tracker.Follow(frame,source,null,true,100,100);
            Check(cutout.Matte[p]==177,"replacement keeps its matte");
        }
        using(var frame=Image(768,432,(x,y)=>0x808080))
        {
            var a=Mask(frame,n,(x,y)=>x<175?0:x==175?90:255);
            var b=Mask(frame,n,(x,y)=>x<175?0:x==175?166:255);
            var gone=Mask(frame,n,(x,y)=>0);
            int prev=256;
            foreach(int strength in new[]{0,50,100})
            {
                var tracker=new BackgroundMotion();
                tracker.Follow(frame,a,null,false,0,strength);
                int blended=tracker.Follow(frame,b,null,false,0,strength).Matte[110*n+175];
                Check(blended<prev && (strength!=0 || blended==166),"adjustable edge history");
                prev=blended;
                Check(tracker.Follow(frame,gone,null,false,0,strength).Matte[110*n+175]==0,
                      "full release at every stability");
            }
            // Fresh models can disagree even with an unchanged exposure.
            // One model update gets one vote, regardless of preview FPS.
            var edge=Mask(frame,n,(x,y)=>x<175?0:255);
            var held=new BackgroundMotion();
            a.Reference.Tick=edge.Reference.Tick=Environment.TickCount;
            held.Follow(frame,a,null,false,0,100);
            int next=held.Follow(frame,edge,null,false,0,100).Matte[110*n+175];
            Check(next>90 && next<150,"static edge tolerates a large inference jump");
            Check(next==held.Follow(frame,edge,null,false,0,100).Matte[110*n+175],
                  "repainting does not undo a large edge correction");
        }
    }

    static void CutoutTimeline()
    {
        const int n=384;
        using(var reference=Image(n,n,(x,y)=>0x747474))
        using(var arrived=Image(n,n,(x,y)=>x>=128 && x<210?0xdead90:0x747474))
        foreach(bool cutout in new[]{false,true})
        {
            var tracker=new BackgroundMotion();
            int p=155*n+151,prior=0,rough=0,actual=0,peak=0;
            // Each inference carries a different estimate at the same
            // silhouette and an occasional short branch at its outer edge.
            for(int i=0;i<18;i++)
            {
                int value=(i&1)==0?86:173;
                var m=Mask(reference,n,(x,y)=>x>=152?255:x==151?value:
                    i%4==1 && x>=143 && y>=160 && y<170?255:0);
                var next=tracker.Follow(reference,m,null,cutout,0,50);
                int seen=next.Matte[p];
                if(i>0){actual+=Math.Abs(seen-prior);rough+=87;}
                peak=Math.Max(peak,(int)next.Matte[164*n+145]);
                prior=seen;
                var repeat=tracker.Follow(reference,m,null,cutout,0,50);
                Check(repeat.Matte[p]==seen && m.Matte[p]==value,"keep one vote and never touch input");
            }
            Console.WriteLine("Static {0} jitter {1}/{2}, flash {3}",cutout?"cutout":"blur",actual,rough,peak);
            Check(actual<rough/3 && peak<25,"stabilize cutouts and reject one-frame flash");
            var moved=Mask(arrived,n,(x,y)=>x>=128?255:0);
            Check(tracker.Follow(arrived,moved,null,cutout,0,50).Matte[164*n+145]==255,
                "fresh movement must not wait for a second estimate");
            var clear=Mask(reference,n,(x,y)=>0);
            Check(Array.TrueForAll(tracker.Follow(reference,clear,null,cutout,0,50).Matte,a=>a==0),
                "no previous silhouette after exit");
            var still=Mask(reference,n,(x,y)=>x>=150?255:0);
            Check(tracker.Follow(reference,still,null,!cutout,0,50).Matte[p]==255,
                "reset history when switching from blur to cutout or back");
        }
    }

    // A delayed portrait model temporarily yields the same exposure to
    // a compact model. Their grids and capture times need not agree.
    static void SwitchMaskResolution()
    {
        using(var room=Image(768,432,(x,y)=>0x747474))
        using(var moving=Image(768,432,(x,y)=>x>440 && x<570?0xde8941:0x747474))
        foreach(bool cut in new[]{false,true})
        {
            var tracking=new BackgroundMotion();
            int previous=0,jumps=0;
            for(int i=0;i<14;i++)
            {
                int n=(i&1)==0?384:512,v=n==384?82:182;
                var mask=Mask(room,n,(x,y)=>x<n/2?0:v);
                // Include one inversion of delivery order and tick wrap.
                mask.Reference.Tick=unchecked(Int32.MaxValue-60+i*50-(n==512?120:0));
                int pos=n/2*n+2*n/3;
                var result=tracking.Follow(room,mask,null,cut,0,50);
                int alpha=result.Matte[pos];
                Check(result.Side==n && mask.Matte[pos]==v,"grid switch retains native resolution and input");
                if(i>0)jumps+=Math.Abs(alpha-previous);
                Check(tracking.Follow(room,mask,null,cut,0,50).Matte[pos]==alpha,
                    "one vote for a repeated frame after a grid switch");
                previous=alpha;
            }
            Check(jumps<360,"delayed portrait frames cannot pulse between two grid sizes");
            var appears=Mask(moving,384,(x,y)=>x>=192?255:0);
            appears.Reference.Tick=unchecked(Int32.MaxValue+650);
            Check(tracking.Follow(moving,appears,null,cut,0,50).Matte[192*384+256]==255,
                "release history immediately on motion at a grid switch");
            var exit=Mask(room,512,(x,y)=>0);
            exit.Reference.Tick=unchecked(Int32.MaxValue+700);
            Check(Array.TrueForAll(tracking.Follow(room,exit,null,cut,0,50).Matte,x=>x==0),
                "no hidden alpha on an empty fallback");
            var late=Mask(room,384,(x,y)=>x>=192?176:0);
            late.Reference.Tick=unchecked(exit.Reference.Tick-400);
            Check(tracking.Follow(room,late,null,cut,0,50).Matte[192*384+256]==176,
                "ignore stale history from a different grid");
            var released=Mask(room,512,(x,y)=>x>=256?75:0);
            released.Reference.Tick=unchecked(late.Reference.Tick+50);
            Check(tracking.Follow(room,released,null,cut,0,0).Matte[256*512+340]==75,
                "zero stability does not blend model outputs");
            tracking.Follow(room,null);
            Check(tracking.Follow(room,late,null,cut,0,50).Matte[192*384+256]==176,
                "recycling an old grid cannot restore invalidated history");
        }
    }

    static void DetachedFragments()
    {
        const int n=384;
        using(var room=Image(n,n,(x,y)=>0x858585))
        using(var moved=Image(n,n,(x,y)=>x>=34 && x<64 && y<50?0xecba98:0x858585))
        foreach(bool cut in new[]{true,false})
        {
            Func<int,int,int> body=(x,y)=>x>=130 && x<232 && y>=70?255:0;
            Func<int,int,int> detailed=(x,y)=>x>=34 && x<64 && y<50?149:
                x>=274 && x<300 && y>=86 && y<116?255:body(x,y);
            int patch=n*30+50,hand=n*100+287;
            var tracking=new BackgroundMotion();
            var mask=Mask(room,n,detailed);
            var guide=Mask(room,n,body);
            int first=tracking.Follow(room,mask,guide,cut,50,0).Matte[patch];
            Check(cut?first==149:first>0,"blur may attenuate the region on the first frame");
            for(int i=0;i<3;i++)
                Check(tracking.Follow(room,mask,guide,cut,50,0).Matte[patch]==first,
                    "repeating a single compact estimate cannot erase detail");
            for(int i=0;i<5;i++)
            {
                var now=Mask(room,n,body);
                mask.Reference.Tick=now.Reference.Tick;
                var result=tracking.Follow(room,mask,now,cut,50,0);
                Check(result.Matte[hand]==255,"protect a detached dense hand without a compact vote");
                if(i==4)Check(result.Matte[patch]==0 && mask.Matte[patch]==149,
                    "clear a persistent discarded fragment without changing the model");
            }
            var entered=Mask(moved,n,detailed);
            Check(tracking.Follow(moved,entered,Mask(room,n,body),cut,50,0).Matte[patch]>128,
                "release veto immediately when a new hand enters");
            var noBody=Mask(room,n,(x,y)=>0);
            Check(tracking.Follow(room,mask,noBody,cut,50,0).Matte[patch]>0,
                "never erase a subject on an empty second model");
        }
    }

    // A narrow sleeve and the wall have nearly the same colour. A moving
    // seam passes beside the sample. It cannot safely seed a path to the
    // wall using the older network prediction.
    static void MovingSleeve()
    {
        const int n=384;
        using(var reference=Image(2*n,2*n,(x,y)=>x>=300 && x<496?0xe09b74:
            x>=170 && x<300 && y>=180 && y<460?0x283241:0x9caab2))
        using(var now=Image(2*n,2*n,(x,y)=>x>=300 && x<496?0xe09b74:
            x>=259 && x<268 && y>=236 && y<292?0x75889d:
            x>=170 && x<300 && y>=180 && y<460?0x283241:0x9caab2))
        foreach(bool cut in new[]{false,true})
        {
            var tracking=new BackgroundMotion();
            Func<int,int,int> shape=(x,y)=>x>=150 && x<248 ||
                x>=128 && x<150 && y>=120 && y<144?255:0;
            var network=Mask(reference,n,shape);
            int sleeve=135*n+136;
            var result=tracking.Follow(now,network,network,cut);
            Check(result.Matte[sleeve]>220,"protect the moving sleeve beside the seam");
            Check(result.Matte[135*n+109]<10,"keep the distant wall clear during motion");
            var next=Mask(now,n,shape);
            result=tracking.Follow(now,next,next,cut);
            Check(result.Matte[sleeve]>220,"keep motion protection across a new prediction");
            Check(network.Matte[sleeve]==255,"motion correction must not alter the prediction");
        }
    }

    // At 60 Hz one fresh compact result may arrive just 16 ms after a
    // portrait result. A new sleeve can cross the edge in that time.
    static void RecoveredHand()
    {
        const int n=384;
        using(var room=Image(n,n,(x,y)=>x>=96 && x<182?0x393246:0x848582))
        using(var frame=Image(n,n,(x,y)=>x>=96 && x<182?0x393246:
            x>=182 && x<242 && y>=150 && y<258?0xb28465:0x848582))
        foreach(bool cut in new[]{false,true})
        {
            Func<int,int,int> shape=(x,y)=>x>=96 && x<182 ||
                x>=182 && x<242 && y>=150 && y<258?255:0;
            var partial=Mask(frame,n,(x,y)=>x<211?shape(x,y):0);
            var none=Mask(frame,n,(x,y)=>x>=96 && x<182?255:0);
            var current=Mask(frame,n,shape);
            var stale=Mask(room,n,shape);
            current.Recovered=new byte[192*192];
            for(int y=75;y<129;y++)
            for(int x=91;x<121;x++)current.Recovered[y*192+x]=255;
            // Same exposure, but a second compact-only patch touches the
            // opposite shoulder. The real hand cannot confirm this patch.
            for(int y=46;y<68;y++)
            for(int x=27;x<48;x++)current.Recovered[y*192+x]=255;
            stale.Recovered=(byte[])current.Recovered.Clone();
            int now=Environment.TickCount;
            partial.Reference.Tick=none.Reference.Tick=current.Reference.Tick=stale.Reference.Tick=now;
            int tip=200*n+227;
            var match=new BackgroundMotion().Follow(frame,partial,current,cut);
            Check(match.Matte[tip]>224,"aligned proposal completes hand");
            Check(match.Matte[114*n+73]<8,"hand cannot confirm unrelated background");
            var unmatched=new BackgroundMotion().Follow(frame,partial,stale,cut);
            Check(unmatched.Matte[tip]<8,"no projection across exposures");
            var unrelated=new BackgroundMotion().Follow(frame,none,current,cut);
            Check(unrelated.Matte[tip]<8,"require detailed support for a proposal");
            Check(partial.Matte[tip]==0 && current.Matte[tip]==255,"no changes to inference output");
        }
    }

    static void CurrentGuide()
    {
        const int n=384;
        using(var room=Image(n,n,(x,y)=>x>=96 && x<182?0x393246:0x848582))
        using(var moving=Image(n,n,(x,y)=>x>=96 && x<182?0x393246:
            x>=182 && x<242 && y>=150 && y<258?0xb28465:0x848582))
        foreach(bool cut in new[]{false,true})
        {
            Func<int,int,int> shape=(x,y)=>x>=96 && x<182 ||
                x>=182 && x<242 && y>=150 && y<258?255:0;
            var source=Mask(room,n,(x,y)=>x>=96 && x<182?255:0);
            var target=Mask(moving,n,shape);
            int arm=205*n+216;
            var precise=Mask(room,n,(x,y)=>x>=96 && x<210?255:0);
            target.Reference.Tick=Environment.TickCount;
            precise.Reference.Tick=unchecked(target.Reference.Tick-16);
            var result=new BackgroundMotion().Follow(moving,precise,target,cut);
            Check(result.Matte[arm]>188,"a confirmed new sleeve survives a one-frame portrait lag");
            Check(precise.Matte[arm]==0 && target.Matte[arm]==255,"the sources stay immutable");
            var stale=Mask(room,n,shape);
            stale.Reference.Tick=target.Reference.Tick;
            var rejected=new BackgroundMotion().Follow(moving,precise,stale,cut);
            Check(rejected.Matte[arm]<48,"a recent timestamp cannot prove the guide belongs to this image");
            target.Reference.Tick=unchecked(precise.Reference.Tick-1);
            rejected=new BackgroundMotion().Follow(moving,precise,target,cut);
            Check(rejected.Matte[arm]<48,"do not trust a guide older than the portrait");
            target.Reference.Tick=Environment.TickCount;
            // A colour-based correction carves out an opaque part of a
            // moving arm. The original prediction still supports it.
            var tracker=new BackgroundMotion();
            tracker.Follow(room,source,source,cut);
            for(int j=199;j<=212;j++)
            for(int i=214;i<219;i++)target.Matte[j*n+i]=0;
            result=tracker.Follow(moving,target,target,cut);
            Check(result.Matte[arm]>188,"reject a colour-only hole inside a moving forearm");
            Check(target.Matte[arm]==0,"never edit the high-resolution prediction in place");
        }
    }

    static void CompactContour()
    {
        const int n=384;
        using(var frame=Image(2*n,2*n,(x,y)=>x>=300 && x<496?0xe09b74:
            x>=170 && x<300 && y>=180 && y<460?0x283241:0x9caab2))
        foreach(bool cutout in new[]{false,true})
        {
            var tracker=new BackgroundMotion();
            // The compact network alone marked a strip of the chair as
            // completely opaque. Its colour continues into the room below.
            var mask=Mask(frame,n,(x,y)=>x>=150 && x<248 ||
                x>=128 && x<150 && y>=120 && y<144?255:0);
            var matte=tracker.Follow(frame,mask,mask,cutout);
            int k=135*n+137;
            Check(mask.Matte[k]==255 && matte.Matte[k]<60,"trim a continuous chair without a second network");
            Check(matte.Matte[135*n+152]==255,"no chair-shaped step on the face");
            if(!cutout)Check(tracker.Follow(frame,mask,mask,false,0).Matte[k]==255,
                "zero separation restores the original compact prediction");
        }
        // The contour normal crosses a real colour edge. Sampling the
        // camera should move an uncertain prediction towards the correct side.
        using(var frame=Image(2*n,2*n,(x,y)=>x>=360?0xa64c22:0x162c7c))
        {
            var mask=Mask(frame,n,(x,y)=>x<179?0:x<181?128:255);
            var edge=new BackgroundMotion().Follow(frame,mask,null,false,0,0);
            Check(edge.Matte[190*n+179]<110 && edge.Matte[190*n+180]>146,"match a raw subpixel edge");
        }
    }

    static void SensorTexture()
    {
        var signal=new float[3*192*192];
        var high=new float[3*512*288];
        for(int phase=0;phase<2;phase++)
        using(var frame=Image(2048,1152,(x,y)=>(x+phase)%2==0?0xff0000:0x0000ff))
        {
            new VisionImage(frame,true).Input(signal,true);
            Check(Math.Abs(signal[0])<.01 && signal[192*192]==-1 && Math.Abs(signal[2*192*192])<.01,
                "compact input rejects periodic colour aliases");
            var sample=new PortraitImage();
            sample.Capture(frame,512,true);
            sample.ColorInput(high,512,288,false);
            Check(high[0]>.1 && high[0]<.9 && high[512*288]==0 && Math.Abs(high[0]+high[2*512*288]-1)<.01,
                "portrait input retains a bounded local mixture");
        }
    }

    static unsafe void SamplingLanes()
    {
        const int stride=7;
        uint* pixels=stackalloc uint[4*stride];
        var random=new Random(10493);
        int errors=0;
        foreach(int taps in new[]{2,4})
        for(int sample=0;sample<500;sample++)
        {
            int area=taps*taps,r=0,g=0,b=0;
            for(int y=0;y<taps;y++)for(int x=0;x<taps;x++)
            {
                int alpha=sample%2==0?255:random.Next(3)*125;
                int c=random.Next(1<<24);
                pixels[y*stride+x+1]=((uint)alpha<<24)|(uint)c;
                if(alpha==0)continue;
                r+=c>>16;g+=(c>>8)&255;b+=c&255;
            }
            int expected=(((r+area/2)/area)<<16)|(((g+area/2)/area)<<8)|((b+area/2)/area);
            int actual=BackgroundGuide.Average(pixels+1+(stride+1)*(taps/2),stride,taps);
            if(expected!=actual)errors++;
        }
        Check(errors==0,"packed RGB matches scalar average including hidden and unaligned pixels");
    }

    static void StillAccessoriesDuringMotion()
    {
        const int n=384;
        Func<int,int,bool> head=(x,y)=>x>=153 && x<232 && y>=78 && y<158;
        Func<int,int,bool> jacket=(x,y)=>x>=175 && x<238 && y>=152;
        Func<int,int,bool> ear=(x,y)=>x>=139 && x<156 && y>=100 && y<134;
        Func<int,int,bool> band=(x,y)=>y>=69 && y<81 &&
            (x>=151 && x<176 || x>=207 && x<233);
        Func<int,int,bool> elbow=(x,y)=>x>=161 && x<175 && y>=199 && y<225;
        Func<int,int,bool> strand=(x,y)=>x>=186 && x<201 && y>=72 && y<78;
        Func<int,int,bool,bool,int> colour=(x,y,shift,gone)=>
            !gone && (ear(x,y) || band(x,y))?0x172b32:!gone && elbow(x,y)?0x686249:
            strand(x,y)?0x1e1914: head(x,y)?0xcf8866: jacket(x,y)?0x686249:
            y>=165 && y<244 && x>=(shift?312:270) && x<(shift?350:308)?0xa45528:0xd6e0e5;
        Func<int,int,bool,bool,int,int> alpha=(x,y,shift,missed,hair)=>
            strand(x,y)?hair: head(x,y) || jacket(x,y) || !missed && (ear(x,y) || band(x,y) || elbow(x,y)) ||
            y>=165 && y<244 && x>=(shift?312:270) && x<(shift?350:308)?255:0;

        using(var room=Image(n,n,(x,y)=>colour(x,y,false,false)))
        using(var sameAccessories=Image(n,n,(x,y)=>colour(x,y,true,false)))
        using(var revealed=Image(n,n,(x,y)=>colour(x,y,false,true)))
        foreach(bool cutout in new[]{false,true})
        {
            var tracker=new BackgroundMotion();
            int cup=110*n+146,headband=74*n+163,tip=214*n+166,wisp=75*n+192;
            var confident=Mask(room,n,(x,y)=>alpha(x,y,false,false,58));
            tracker.Follow(room,confident,null,cutout,0,50);
            var jumped=Mask(sameAccessories,n,(x,y)=>alpha(x,y,true,true,228));
            var result=tracker.Follow(sameAccessories,jumped,null,cutout,0,50);
            Check(result.Matte[cup]>183 && result.Matte[headband]>183 && result.Matte[tip]>183,
                "hold one supported earcup, headband and elbow miss while the other arm moves");
            Check(result.Matte[wisp]<139,"do not admit the whole static hair spike");
            Check(result.Matte[215*n+330]==255 && result.Matte[215*n+285]==0,
                "real moving hand is kept and its old position is cleared");
            var repeated=tracker.Follow(sameAccessories,jumped,null,cutout,0,50);
            Check(repeated.Matte[cup]>183,"display frequency is not a second dropout vote");
            var missedAgain=Mask(sameAccessories,n,(x,y)=>alpha(x,y,true,true,228));
            var released=tracker.Follow(sameAccessories,missedAgain,null,cutout,0,50);
            Check(released.Matte[cup]==0 && released.Matte[headband]==0 && released.Matte[tip]==0,
                "two missing estimates release unsupported parts");
            tracker.Follow(room,confident,null,cutout,0,50);
            var clear=Mask(revealed,n,(x,y)=>alpha(x,y,false,true,58));
            var gone=tracker.Follow(revealed,clear,null,cutout,0,50);
            Check(gone.Matte[cup]==0 && gone.Matte[headband]==0 && gone.Matte[tip]==0,
                "actual exposure change releases previous silhouette immediately");
        }
    }

    static void DefocusWithDistantBackground(GpuEnhance gpu)
    {
        const int n=384;
        var cpu=new BackdropMixer();
        var depth=new byte[256*256];
        for(int i=0;i<depth.Length;i++)depth[i]=(byte)(i%256);
        using(var original=Image(n,n,(x,y)=>x<28?0x1044eb:0xef3826))
        {
            // The camera is almost filled by red fabric. The uncertain
            // interior nominally contributes small support, but cannot
            // become the background colour at the distant centre.
            var mask=Mask(original,n,(x,y)=>x<28?0:x>240 && x<320?130:255);
            foreach(int radius in new[]{6,30,58,100})
            using(var output=(Bitmap)original.Clone())
            {
                if(gpu==null)cpu.Apply(output,Backdrop.Blur,mask,null,radius,0,null,depth,100);
                else gpu.Apply(output,null,new FrameTone(),Backdrop.Blur,mask,null,radius,0,null,depth,100);
                var uncertain=output.GetPixel(284,180);
                Check(uncertain.R<164 && uncertain.B>116,
                    "real blue background extends behind sparse foreground at radius "+radius+
                    " (R "+uncertain.R+", B "+uncertain.B+")");
                Check(output.GetPixel(216,180).R==239,"opaque foreground unchanged at radius "+radius);
            }
        }
    }

    static void Benchmark()
    {
        using(var original=Scene(1280,720,0))
        using(var next=Scene(1280,720,.06))
        {
            var source=Mask(original,512,(x,y)=>Part((x+.5)/512,(y+.5)/512,0)>0?255:0);
            var motion=new BackgroundMotion();
            var timer=new Stopwatch();
            for(int i=0;i<34;i++)
            using(var input=(Bitmap)next.Clone())
            {
                if(i>=4)timer.Start();
                motion.Follow(input,source);
                timer.Stop();
            }
            Console.WriteLine("Motion 720p mean {0:F2} ms",timer.Elapsed.TotalMilliseconds/30);
        }
    }

    public static void Main(string[] args)
    {
        CutoutTimeline();CompactContour();SwitchMaskResolution();PairedExposures();
        Controls();StaticEdge();OpaqueDisagreement();DetachedFragments();CutoutObjects(null);SensorTexture();SamplingLanes();ObservationCadence();DelayedMatting();
        FalseForeground(384);FalseForeground(512);StillContours();MovingSleeve();CurrentGuide();RecoveredHand();
        StillAccessoriesDuringMotion();DefocusWithDistantBackground(null);
        Slit(null);SeparateHand(null,false);SeparateHand(null,true);
        WallLighting();Movement(384);Movement(512);Fallback();Anchors();Compositing(null);WeakSupport(null);TextureMotion();ExposedEdge();StationaryHem();
        if(Array.IndexOf(args,"--gpu")>=0)using(var gpu=new GpuEnhance()){CutoutObjects(gpu);Compositing(gpu);WeakSupport(gpu);Slit(gpu);SeparateHand(gpu,true);DefocusWithDistantBackground(gpu);}
        if(Array.IndexOf(args,"--bench")>=0)Benchmark();
        Console.WriteLine("BackgroundMotion: "+checks+" checks passed");
    }
}
