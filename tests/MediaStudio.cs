using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

// Build with the studio module sources and /unsafe /main:MediaStudio.
static class MediaStudio
{
    static int checks;
    static void Check(bool value,string label)
    {
        if (!value) throw new Exception("studio: "+label);
        checks++;
    }
    static void Timebase()
    {
        var meter=new StudioMeter();
        meter.Received();
        meter.Commit(System.Diagnostics.Stopwatch.GetTimestamp(),true);
        var prior=meter.Sample();
        meter.Received();
        meter.Received();
        long start=System.Diagnostics.Stopwatch.GetTimestamp()-System.Diagnostics.Stopwatch.Frequency/10;
        meter.Commit(start,true);
        for(int i=1;i<60;i++)meter.Commit(start,false);
        var delta=meter.Sample().Since(prior);
        Check(delta.Received==2 && delta.Written==60 && delta.Fresh==1 &&
              delta.Speed(1)=="1" && delta.DelayMs>95 && !delta.Overloaded,
              "unchanged screen references are not new captured frames");
        Check(delta.Line("Экран",1,true).Contains("повторов 59") &&
              delta.Line("Камера",1,false).Contains("предпросмотр"),"preview and committed rates");
        meter.Drop(4);
        Check(meter.Sample().Since(prior).Overloaded,"overload indicator");
        Check(meter.Sample().Since(meter.Sample()).DelayMs==0,"empty interval after pause");
        foreach(int fps in new[]{15,24,30,60})
        foreach(long hz in new long[]{10000000,3580019,1000000000})
        foreach(int slot in new[]{0,1,3,11,fps*60,4*3600*fps})
        {
            long t=Recording.Deadline(slot,fps,hz);
            Check(Recording.Slot(t,fps,hz)==slot,"absolute deadline");
            if (t>0) Check(Recording.Slot(t-1,fps,hz)==slot-1,"no early frame");
        }
        Check(Mp4.Time(864000,60)==144000000000L,"4 h at 60 fps");
        Check(Tool.CameraSource(0,false)==-1 && Tool.CameraSource(-1,false)==-1,"disabled camera");
        Check(Tool.CameraSource(1,true)==StudioVideo.Source && Tool.CameraSource(1,false)==StudioVideo.Source,"processed feed");
        Check(Tool.CameraSource(2,false)==0 && Tool.CameraSource(4,false)==2,"physical indices");
        Check(Tool.CameraSource(2,true)==-1,"gesture never reopens physical camera");
        var client=new Rectangle(-910,160,1000,500);
        Check(StudioWindow.Map(new Point(-410,410),client,new Size(800,800),true)==new Point(400,400),"window center");
        Check(StudioWindow.Map(client.Location,client,new Size(800,800),true)==new Point(0,200),"letterbox resize");
        Check(StudioWindow.Map(client.Location,client,new Size(800,800),false)==Point.Empty,"area capture");
        Check(StudioWindow.Map(new Point(310,410),client,new Size(800,800),true)==new Point(-1,-1),"pointer outside window");
        Check(StudioOverlay.Fit(new Rectangle(-1920,0,1920,1040),new Size(330,58),new Point(-54,999))==
            new Point(-330,982),"controls remain on secondary screen");
        var sample=new byte[]{1,1,0,1,0,25,50,100,128};
        var size=StudioVideo.Read(sample,StudioVideo.Limit(1));
        using(var frame=StudioInput.Decode(sample,size))
        {
            var p=frame.GetPixel(0,0);
            Check(p.A==128 && Math.Abs(p.R-199)<=1 && Math.Abs(p.G-100)<=1,"premultiplied frame decoding");
        }
        foreach(var bad in new[]{new byte[4],new byte[]{1,2,0,0,0},new byte[]{1,255,255,1,0}})
        {
            try{StudioVideo.Read(bad,StudioVideo.Limit(1));throw new Exception("invalid frame");}
            catch(InvalidDataException){checks++;}
        }
        try{StudioInput.Decode(sample,new Size(4,4));throw new Exception("truncated pixels");}
        catch(InvalidDataException){checks++;}
        try{StudioVideo.Limit(4);throw new Exception("unsupported frame mode");}
        catch(InvalidDataException){checks++;}
        var area=new Rectangle(-3440,-360,3440,1440);
        Check(Tool.OutputSize(area,2)==area.Size,"native ultra-wide");
        var hd=Tool.OutputSize(area,0);
        Check(hd.Width==1280 && (hd.Height&1)==0 && hd.Height<=720,"even 720p crop");
        using(var odd=new Bitmap(3,5))
        {
            try {Mp4.Nv12(odd,new byte[100],new byte[100]);throw new Exception("odd NV12");}
            catch(ArgumentException) {checks++;}
        }
    }
    static unsafe void Frames()
    {
        DesktopDuplication.CheckRefresh(Check);
        foreach(int width in new[]{16,17,18,19,66,1366,1920,3840})
        {
            int height=width==3840?2160:61;
            int bytes=width*height*4,stride=(width*3+3)&~3;
            var data=new byte[bytes+16];
            var rng=new Random(width);
            rng.NextBytes(data);
            var expected=new byte[width*4];
            Buffer.BlockCopy(data,8+(height-1)*width*4,expected,0,expected.Length);
            for(int i=0;i<8;i++)data[i]=data[i+8+bytes]=0x9a;
            fixed(byte* ptr=&data[8])
            {
                try
                {
                    ScreenBuffer.Pack((IntPtr)ptr,bytes-1,width,height);
                    throw new Exception("accepted undersized DIB");
                }
                catch(ArgumentOutOfRangeException){checks++;}
                ScreenBuffer.Pack((IntPtr)ptr,bytes,width,height);
            }
            int at=8+stride*(height-1);
            bool matches=true;
            for(int x=0;x<width;x++)
                for(int c=0;c<3;c++)
                    matches&=data[at+3*x+c]==expected[4*x+c];
            for(int i=width*3;i<stride;i++)matches&=data[at+i]==0;
            Check(matches,"JPEG blue, green, red and padding "+width);
            for(int i=0;i<8;i++)Check(data[i]==0x9a && data[i+8+bytes]==0x9a,"DIB guard bytes");
        }
        if(Environment.OSVersion.Platform!=PlatformID.Win32NT)return;
        var codec=ImageCodecInfo.GetImageEncoders().First(x=>x.FormatID==ImageFormat.Jpeg.Guid);
        using(var settings=new EncoderParameters(1))
        using(var old=new MemoryStream())
        using(var next=new MemoryStream())
        using(var image=new ScreenBuffer(514,278))
        {
            settings.Param[0]=new EncoderParameter(System.Drawing.Imaging.Encoder.Quality,86L);
            var bytes=new byte[image.Width*image.Height*4];
            for(int i=0;i<4;i++)
            {
                new Random(123+i).NextBytes(bytes);
                Marshal.Copy(bytes,0,image.Data,bytes.Length);
                old.SetLength(0);next.SetLength(0);
                using(var rgba=new Bitmap(image.Width,image.Height,4*image.Width,PixelFormat.Format32bppRgb,image.Data))
                    rgba.Save(old,codec,settings);
                image.Encode(next,codec,settings);
                old.Position=next.Position=0;
                using(var expected=new Bitmap(old))
                using(var actual=new Bitmap(next))
                {
                    Check(actual.Size==expected.Size,"reused DIB geometry");
                    for(int y=0;y<image.Height;y+=21)for(int x=0;x<image.Width;x+=23)
                        Check(actual.GetPixel(x,y)==expected.GetPixel(x,y),"JPEG colour and row order");
                }
            }
        }
    }
    static void Sound(string path)
    {
        const int n=Movie.AudioRate*2;
        using(var wav=new BinaryWriter(File.Create(path)))
        {
            wav.Write(Encoding.ASCII.GetBytes("RIFF"));
            wav.Write(36+n*2);wav.Write(Encoding.ASCII.GetBytes("WAVEfmt "));wav.Write(16);
            wav.Write((short)1);wav.Write((short)1);wav.Write(Movie.AudioRate);wav.Write(Movie.AudioRate*2);
            wav.Write((short)2);wav.Write((short)16);wav.Write(Encoding.ASCII.GetBytes("data"));
            wav.Write(n*2);
            for(int i=0;i<n;i++) wav.Write((short)(i<Movie.AudioRate?1000:24000));
        }
        using(var source=new EditedPcm(File.OpenRead(path),60,120,200,false))
        {
            Check(source.Read(0,0)==1470 && BitConverter.ToInt16(source.Block,0)==2000,"PCM gain");
            source.Read(2,65);
            Check(BitConverter.ToInt16(source.Block,0)==32767,"PCM clipping and cut");
        }
        using(var source=new EditedPcm(File.OpenRead(path),24,48,100,true))
        {
            int samples=0;
            for(int i=0;i<48;i++)
            {
                int nbytes=source.Read(i,i);
                if (i==0)Check(BitConverter.ToInt16(source.Block,0)==0,"fade in");
                if (i==47)Check(BitConverter.ToInt16(source.Block,nbytes-2)==0,"fade out");
                samples+=nbytes/2;
            }
            Check(samples==n,"sample rounding");
        }
    }
    static void Session(string folder,string copy)
    {
        string path=Path.Combine(folder,"video.strec"),avi=Path.Combine(folder,"edit.avi");
        using(var project=new Project(path,320,180,60))
        using(var image=new Bitmap(320,180))
        using(var g=Graphics.FromImage(image))
        {
            Check(!project.Add(0,Point.Empty,-1,null),"first frame requires pixels");
            g.Clear(Color.Red);
            var first=Project.Jpeg(image);
            g.Clear(Color.Blue);
            var second=Project.Jpeg(image);
            for(int i=0;i<120;i++)
                Check(project.Add(i,new Point(44+i,60),i<30?-1:i<90?30:90,
                    i==0?first:i==60?second:null),"repeat frame");
            Check(!project.Add(2,Point.Empty,0,first),"old timestamp");
        }
        Sound(Path.ChangeExtension(path,".wav"));
        using(var project=new Project(path))
        {
            Check(project.Count==120 && project.Duration==120,"STR2 project");
            Check(project.Find(59).Start==project.Find(0).Start && project.Find(60).Start!=project.Find(59).Start,
                "reference unchanged desktop");
            Check(project.NextClick(35,1)==90 && project.NextClick(90,-1)==30,"click navigation");
            var edit=Edition.Original(project);
            edit.Zoom=100;edit.Cursor=0;
            edit.First=10;edit.Last=110;
            edit.Cuts.Add(new Edition.Span{First=25,Last=45});
            edit.Cuts.Add(new Edition.Span{First=35,Last=65});
            int[] frames=edit.Timeline(project);
            Check(frames.Length==60 && frames[0]==10 && frames[14]==24 && frames[15]==65 && frames[59]==109,
                "overlapping cuts");
            edit.Layers.Add(new Edition.Annotation{First=70,Last=95,Kind=Edition.Tool.Mask,X=110,Y=30,X2=150,Y2=80});
            edit.Points.Add(new Edition.Focus{First=10,Last=24,X=160,Y=90,Zoom=200});
            edit.Save(project);
            var restored=Edition.Load(project);
            Check(restored.Snapshot()==edit.Snapshot(),"edit roundtrip");
            Check(restored.ToSource(project,17,new Point(160,90))==new Point(160,90),"zoom anchor");
            using(var before=project.Render(68,edit))
            using(var after=project.Render(80,edit))
            {
                Check(before.GetPixel(120,40).B>245 && after.GetPixel(120,40).B<10,"timed mask");
                Check(after.GetPixel(290,100).B>245,"unmasked pixels");
            }
            edit.Layers.Add(new Edition.Annotation{First=65,Last=90,Kind=Edition.Tool.Pixelate,
                X=200,Y=30,X2=240,Y2=90});
            edit.Padding=5;edit.Radius=6;edit.Background=4;edit.Gain=80;edit.Fade=true;
            project.Export(avi,edit,p=>{},()=>false);
            Check(File.Exists(avi) && new FileInfo(avi).Length>88200,"edited AVI");
            if (copy!=null) File.Copy(avi,copy,true);
            edit.Cuts.Add(new Edition.Span{First=0,Last=120});
            try { edit.Timeline(project);throw new Exception("empty timeline"); }
            catch(InvalidDataException) {checks++;}
            try { Edition.Restore("{\"First\":0,\"Last\":5,\"Cursor\":7}",project);throw new Exception("bad sidecar");}
            catch(InvalidDataException) {checks++;}
        }
        using(var file=new BinaryWriter(File.Open(path,FileMode.Append)))
        {
            file.Write(120);file.Write(45);file.Write(37);file.Write(30);file.Write(1200);file.Write(8);
        }
        using(var recovered=new Project(path))Check(recovered.Count==120,"ignore interrupted final sample");
        using(var file=new BinaryWriter(File.Open(path,FileMode.Open)))
            file.Write(0x31525453);
        using(var legacy=new Project(path))Check(legacy.Count==1,"STR1 still readable");
    }
    static void Loopback()
    {
        foreach(int hz in new[]{8000,16000,22050,44100,48000,96000,192000})
        foreach(int bits in new[]{16,24,32})
        {
            int n=bits/8;
            var input=new byte[hz*2*n];
            for(int i=0;i<hz;i++)
            {
                input[2*i*n+n-1]=32;
                input[(2*i+1)*n+n-1]=16;
            }
            var convert=new StudioLoopback.Converter(2,hz,bits,false,n*2);
            var buffer=new byte[convert.Capacity(617)*2];
            int samples=0;
            for(int i=0;i<hz;i+=617)
            {
                int count=Math.Min(617,hz-i);
                samples+=convert.Convert(input,count,buffer)/2;
                Check(BitConverter.ToInt16(buffer,0)==6144,"PCM downmix "+hz+"/"+bits);
            }
            Check(samples==44100,"one second converted "+hz+"/"+bits);
            convert.Reset();
            convert.Convert(null,300,buffer);
            Check(BitConverter.ToInt16(buffer,0)==0,"mute resets history");
        }
        var floating=new StudioLoopback.Converter(2,44100,32,true,8);
        var stereo=new byte[16];
        foreach(int i in new[]{0,4})Buffer.BlockCopy(BitConverter.GetBytes(.5f),0,stereo,i,4);
        Buffer.BlockCopy(BitConverter.GetBytes(Single.NaN),0,stereo,8,4);
        var output=new byte[4];
        Check(floating.Convert(stereo,2,output)==4 && BitConverter.ToInt16(output,0)==16384 &&
            BitConverter.ToInt16(output,2)==0,"float conversion and silence");
        try{floating.Convert(stereo,3,output);throw new Exception("incomplete packet accepted");}
        catch(InvalidDataException){checks++;}
        Check(StudioLoopback.SampleStart(44100,5000000,5100000,441)==43659,"loopback aligned packet");
        Check(StudioLoopback.SampleStart(44100,5000000,5200000,441)==43218,"loopback stale packet");
        Check(StudioLoopback.SampleStart(50,0,5100000,441)==0,"initial silence");
    }
    static void MultiTrack(string folder,string gif,bool ui)
    {
        string path=Path.Combine(folder,"overlay.strec");
        using(var project=new Project(path,320,180,60,Project.Tracks.Mic|Project.Tracks.Camera|Project.Tracks.Windows))
        using(var source=new Bitmap(320,180))
        using(var g=Graphics.FromImage(source))
        {
            var random=new Random(14);
            g.Clear(Color.FromArgb(32,32,32));
            var plain=Project.Jpeg(source);
            for(int y=0;y<180;y++)
                for(int x=0;x<320;x++)
                    source.SetPixel(x,y,Color.FromArgb(random.Next(0x1000000)|unchecked((int)0xff000000)));
            var detail=Project.Jpeg(source);
            for(int i=0;i<120;i++)
            {
                var pointer=new Point(i<65?i+30+(i==30?60:0):160,90);
                Check(project.Add(i,pointer,i<65?-1:65,i==0?plain:i==90?detail:null),"STR3 screen sample");
            }
        }
        Exception failed=null;
        var cameraRate=new StudioMeter();
        using(var track=new CameraTrack(path,60,e=>failed=e,cameraRate))
        {
            var opaque=new Bitmap(96,54);
            using(var g=Graphics.FromImage(opaque)){g.Clear(Color.Red);g.FillRectangle(Brushes.Blue,48,0,48,54);}
            Check(!CameraTrack.HasAlpha(opaque),"opaque camera");
            track.Offer(opaque,0);
            var transparent=new Bitmap(96,54);
            using(var g=Graphics.FromImage(transparent)){g.Clear(Color.Transparent);g.FillRectangle(Brushes.Aqua,30,0,60,54);}
            Check(CameraTrack.HasAlpha(transparent),"transparent camera");
            track.Offer(transparent,32);
        }
        Check(failed==null,"camera writer "+failed);
        Check(cameraRate.Sample().Written==2 && cameraRate.Sample().Fresh==2 &&
            cameraRate.Sample().Dropped==0,"camera meter counts saved frames");
        Sound(Path.ChangeExtension(path,".wav"));
        Sound(EditedPcm.SystemPath(path));
        using(var project=new Project(path))
        {
            Check(project.Missing==null && project.HasCamera && project.HasWindows && project.HasMic,"three independent tracks");
            Check(project.Clicks().SequenceEqual(new[]{65}),"hand-off click index");
            using(var c=project.CameraFrame(30))Check(c!=null && c.GetPixel(20,30).R>245,"JPEG camera hold");
            using(var c=project.CameraFrame(32))Check(c!=null && c.GetPixel(1,1).A==0 &&
                c.GetPixel(40,1).A==255 && c.GetPixel(40,1).B==255,"transparent camera roundtrip");
            Check(project.CameraFrame(65)==null,"no stale camera after source loss");
            var edit=Edition.Original(project);
            edit.CameraSize=30;edit.CameraShape=0;edit.Zoom=100;edit.Cursor=0;
            var box=edit.CameraBox(edit.Canvas(project),project.CameraSize(0),1);
            using(var frame=project.Render(0,edit))Check(frame.GetPixel(box.X+12,box.Y+16).R>235,"camera appears");
            edit.MirrorCamera=true;
            using(var frame=project.Render(0,edit))Check(frame.GetPixel(box.X+12,box.Y+16).B>235,"camera mirrored");
            edit.Camera=false;
            using(var frame=project.Render(0,edit))Check(frame.GetPixel(box.X+12,box.Y+16).B<55,"camera removable");
            edit.Smoothing=100;
            Check(edit.CursorAt(project,30).X<79 && edit.CursorAt(project,65).X==160,"pointer smoothing and click anchor");
            edit.Aspect=2;
            Size canvas=edit.Canvas(project);
            Check(canvas.Width==180 && canvas.Height==320,"portrait dimensions");
            edit.Resolution=4;
            canvas=edit.Canvas(project);
            Check(canvas.Width==2160 && canvas.Height==3840,"portrait UHD");
            edit.Aspect=3;
            Check(edit.Canvas(project)==new Size(2160,2160),"bounded square output");
            using(var small=project.Render(18,edit,new Size(300,300)))
                Check(small.Size==new Size(300,300) && edit.Canvas(project).Width==2160,"preview does not change export");
            edit.Aspect=2;edit.Resolution=0;edit.Crop=true;edit.CropX=100;
            Rectangle src,dst;
            edit.View(project,0,out src,out dst);
            Check(src.X==219 && src.Right==320 && dst.Width==180,"crop follows source");
            Check(edit.ToSource(project,0,new Point(5,70))==new Point(221,39),"crop mapping");
            edit.Aspect=0;edit.Crop=false;
            edit.Gain=100;edit.SystemGain=50;
            using(var sound=EditedPcm.Open(project,edit,120))
            {
                sound.Read(0,0);
                Check(BitConverter.ToInt16(sound.Block,0)==1500,"independent system and mic gains");
                sound.Read(62,62);
                Check(BitConverter.ToInt16(sound.Block,0)==32767,"mixed saturation");
            }
            edit.Gain=0;edit.SystemGain=0;
            Check(!EditedPcm.Available(project,edit),"no output with both tracks muted");
            edit.SystemGain=100;
            Check(EditedPcm.Available(project,edit),"system-only sound");
            edit.Retime(0,60,200);edit.Retime(60,120,50);
            var sequence=edit.Timeline(project);
            Check(sequence.Length==150 && sequence[29]==58 && sequence[30]==60 && sequence[31]==60,"per-range speed");
            var order=new StudioOrder(edit,sequence);
            Check(order.Length==150 && order.IndexOfSource(60)==30 && order.IndexOfSource(59)==30 &&
                order.Jump(30,1)==31 && order.Jump(31,-1)==30,"output index preserves slow-motion repeats");
            edit.Retime(10,30,100);
            Check(edit.Speeds.Count==3 && edit.Speeds[0].Last==10 && edit.Speeds[1].First==30,"speed split");
            edit.Retime(0,120,400);
            edit.Cuts.Add(new Edition.Span{First=59,Last=61});
            sequence=edit.Timeline(project);
            Check(sequence[14]==56 && sequence[15]==61 && sequence[16]==65,"accelerated edit clamps to cuts");
            using(var sound=EditedPcm.Open(project,edit,sequence.Length))
            {
                int count=sound.Read(14,sequence[14]);
                Check(BitConverter.ToInt16(sound.Block,count-2)==1000,"no next-segment samples");
                sound.Read(15,sequence[15]);
                Check(BitConverter.ToInt16(sound.Block,0)==24000,"sound resumes on cut boundary");
            }
            var peaks=StudioTimeline.Wave(EditedPcm.SystemPath(path),project,()=>false);
            Check(peaks[955]>peaks[11] && peaks[11]>0,"waveform amplitude");
            edit=Edition.Original(project);edit.Zoom=100;edit.Cursor=0;edit.Camera=false;
            string photo=Path.Combine(folder,"sample.png");
            using(var pic=new Bitmap(64,64))
            {
                using(var graphics=Graphics.FromImage(pic))graphics.Clear(Color.FromArgb(11,222,128));
                pic.Save(photo,System.Drawing.Imaging.ImageFormat.Png);
            }
            edit.Picture=project.ImportBackdrop(photo);
            edit.Padding=10;
            File.Delete(photo);
            using(var frame=project.Render(5,edit))Check(frame.GetPixel(7,7).G>210,"project-local background");
            edit.Save(project);
            Check(Edition.Load(project).Snapshot()==edit.Snapshot(),"backdrop roundtrip");
            edit.Picture=@"\\remote\image.png";
            try{edit.Validate(project);throw new Exception("project accepted external path");}
            catch(InvalidDataException){checks++;}
            edit.Picture=null;edit.Padding=0;
            string srt=Path.Combine(folder,"input.srt"),dest=Path.Combine(folder,"draft.srt");
            File.WriteAllText(srt,"1\r\n00:00:00,000 --> 00:00:01,000\r\nПервая\r\nстрока\r\n\r\n2\r\n00:00:01.000 --> 00:00:02.000\r\nВторая\r\n");
            edit.Layers=StudioSubtitles.Read(srt,60,120);
            Check(edit.Layers.Count==2 && edit.Layers[0].Text=="Первая строка","subtitle parse");
            edit.Retime(0,60,200);edit.Cuts.Add(new Edition.Span{First=75,Last=90});
            StudioSubtitles.Write(dest,60,edit,edit.Timeline(project));
            var cues=StudioSubtitles.Read(dest,60,120);
            Check(cues[0].First==0 && cues[0].Last==30 && cues[1].First==30 && cues[1].Last==75,"subtitle retiming");
            var split=Edition.Restore(edit.Snapshot(),project);
            Check(split.Split(60,120)==1,"split position");
            split.MovePart(1,0);
            int[] sorted=split.Timeline(project);
            Check(sorted.Length==75 && sorted[0]==60 && sorted[14]==74 && sorted[15]==90 &&
                sorted[44]==119 && sorted[45]==0 && sorted[74]==58,"reordered cuts and speed");
            string unchanged=split.Snapshot();
            var fragment=split.Fragment(project,51,92);
            int[] selectedFrames=fragment.Timeline(project);
            Check(selectedFrames.SequenceEqual(Enumerable.Range(60,15).Concat(new[]{90,91,51,53,55,57,59})),
                "range respects cuts, order, and speed starting on an odd frame");
            Check(split.Snapshot()==unchanged,"selection leaves the original edit intact");
            var shortClip=fragment.Fragment(project,0,52);
            Check(shortClip.Timeline(project).SequenceEqual(new[]{51}),"one frame and prior trim");
            try{split.Fragment(project,75,90).Timeline(project);throw new Exception("excluded range exported");}
            catch(InvalidDataException){checks++;}
            try{fragment.Fragment(project,92,101);throw new Exception("previous trim bypassed");}
            catch(InvalidDataException){checks++;}
            using(var sound=EditedPcm.Open(project,fragment,selectedFrames.Length))
            {
                int n=sound.Read(selectedFrames.Length-1,59);
                Check(BitConverter.ToInt16(sound.Block,n-2)==2000,"selection audio ends at the segment boundary");
            }
            string export=Path.Combine(folder,"fragment.avi");
            project.Export(export,fragment,n=>{},()=>false);
            using(var file=new BinaryReader(File.OpenRead(export)))
            {
                file.BaseStream.Position=48;
                Check(file.ReadInt32()==selectedFrames.Length,"exported AVI frame count");
            }
            Check(split.Snapshot()==unchanged,"fragment export leaves the original edit intact");
            var pieces=new StudioOrder(split,sorted);
            Check(pieces.Parts==3 && pieces.Start(0)==0 && pieces.Start(1)==15 && pieces.Start(2)==45 &&
                pieces.Jump(0,2)==15 && pieces.Jump(15,2)==45 && pieces.Jump(45,2)==74 &&
                pieces.Jump(45,-2)==15 && pieces.Jump(46,-2)==45 && pieces.Jump(0,-2)==0,
                "jump to reordered fragments and cut boundaries");
            for(int frame=0;frame<project.Duration;frame++)
            {
                int next=sorted.Where(value=>value>=frame).DefaultIfEmpty(sorted.Last()).Min();
                Check(pieces.IndexOfSource(frame)==Array.IndexOf(sorted,next),"source lookup "+frame);
            }
            using(var mixed=EditedPcm.Open(project,split,sorted.Length))
            {
                mixed.Read(44,119);Check(BitConverter.ToInt16(mixed.Block,0)==32767,"PCM before reordered boundary");
                mixed.Read(45,0);Check(BitConverter.ToInt16(mixed.Block,0)==2000,"PCM after reordered boundary");
            }
            string moved=Path.Combine(folder,"moved.srt");
            StudioSubtitles.Write(moved,60,split,sorted);
            var phrases=StudioSubtitles.Read(moved,60,120);
            Check(phrases[0].Text=="Вторая" && phrases[0].Last==45 && phrases[1].Text=="Первая строка" &&
                phrases[1].First==45 && phrases[1].Last==75,"subtitle order");
            split.Parts[0].First--;
            try{split.Validate(project);throw new Exception("accepted overlapping source portions");}
            catch(InvalidDataException){checks++;}
            using(var captioned=project.Render(17,edit))
            {
                int pixels=0;
                for(int y=90;y<180;y++)for(int x=10;x<310;x+=2)if(captioned.GetPixel(x,y).R>135)pixels++;
                Check(pixels>5,"captions render after crop");
            }
            edit.GifRate=2;edit.GifSize=0;
            var movie=Path.Combine(folder,"out.gif");
            StudioGif.Export(project,movie,edit,n=>{},()=>false);
            var bytes=File.ReadAllBytes(movie);
            Check(Encoding.ASCII.GetString(bytes,0,6)=="GIF89a" && bytes[bytes.Length-1]==0x3b &&
                Encoding.ASCII.GetString(bytes,784,11)=="NETSCAPE2.0","GIF89a loop");
            if(gif!=null)File.Copy(movie,gif,true);
            using(var output=Image.FromFile(movie))
            {
                Check(output.Width==320 && output.Height==180,"animated GIF size");
                int frames=output.GetFrameCount(System.Drawing.Imaging.FrameDimension.Time);
                Check(frames==25,"animated GIF timing");
                // Frame 15 refreshes the noisy screen. Later unchanged frames
                // are 1x1 GIF deltas, returned uncomposited by some GDI+ builds.
                output.SelectActiveFrame(System.Drawing.Imaging.FrameDimension.Time,15);
                var tile=(Bitmap)output;
                Check(Enumerable.Range(0,250).Select(i=>tile.GetPixel(10+i,25).ToArgb()).Distinct().Count()>40,
                    "LZW dictionary reset");
            }
            bool stop=false;
            string cancelled=Path.Combine(folder,"stop.gif");
            try{StudioGif.Export(project,cancelled,edit,n=>stop=true,()=>stop);throw new Exception("GIF cancel");}
            catch(OperationCanceledException){checks++;}
            Check(!File.Exists(cancelled) && Directory.GetFiles(folder,"stop.gif.*").Length==0,"no partial GIF");
            edit.GifSize=3;edit.Loop=false;
            edit.Camera=true;edit.Cursor=3;edit.CameraShape=2;
            edit.Points.Add(new Edition.Focus{First=4,Last=25,Zoom=180,X=128,Y=90});
            edit.Save(project);
        }
        if(ui)StudioEditor.CheckUi(path,Check);
        File.Delete(EditedPcm.SystemPath(path));
        using(var incomplete=new Project(path))Check(incomplete.Missing!=null && !incomplete.HasWindows,"missing companion");
        string empty=Path.Combine(folder,"muted.strec");
        using(var noTracks=new Project(empty,320,180,30,Project.Tracks.None))
            noTracks.Add(0,Point.Empty,-1,new byte[]{1,2,3});
        File.Copy(Path.ChangeExtension(path,".wav"),Path.ChangeExtension(empty,".wav"));
        using(var noTracks=new Project(empty))Check(!noTracks.HasMic,"ignore unrelated adjacent WAV");
    }

    [STAThread] static void Main(string[] args)
    {
        string path=Path.Combine(Path.GetTempPath(),"sTools-studio-"+Guid.NewGuid());
        Directory.CreateDirectory(path);
        try
        {
            Timebase();Frames();Loopback();
            Session(path,args.Length==0 || args[0].StartsWith("--")?null:args[0]);
            MultiTrack(path,args.Length>1 && !args[1].StartsWith("--")?args[1]:null,args.Contains("--ui"));
            Console.WriteLine("MediaStudio OK · "+checks+" checks");
        }
        finally { Directory.Delete(path,true); }
    }
}

sealed partial class DesktopDuplication
{
    DesktopDuplication(){}
    internal static void CheckRefresh(Action<bool,string> check)
    {
        using(var test=new DesktopDuplication())
        {
            long frequency=System.Diagnostics.Stopwatch.Frequency;
            foreach(long stamp in new[]{frequency,frequency+1,60*frequency+32})
            {
                test.valid=true;
                test.IgnoreBefore(stamp);
                check(!test.valid && test.after>=stamp*(10000000.0/frequency),
                    "warming, pause and resume invalidate stale window texture");
            }
        }
    }
}

partial class Tool
{
    internal static void CheckRecorderUi(Action<bool,string> check)
    {
        using(var form=new Tool())
        {
            form.Show();
            form.cameras.Set(new[]{"Без камеры","sTools","Webcam"},0);
            foreach(int selected in new[]{0,2})
            foreach(bool microphone in new[]{false,true})
            {
                form.cameras.SelectedIndex=selected;
                form.sound.Checked=microphone;
                form.Size=form.MinimumSize;
                System.Windows.Forms.Application.DoEvents();
                check(form.open.Parent.Bottom<=form.state.Top && form.folderButton.Right<form.folderButton.Parent.Width &&
                    form.cover.Visible==(selected==2) && form.microphones.Visible==microphone,"recorder minimum bounds");
            }
            form.Close();
        }
    }
}

sealed partial class StudioTimeline
{
    internal void DragFrames(int from,int to)
    {
        int y=(Start+StripBottom)/2;
        var left=System.Windows.Forms.MouseButtons.Left;
        OnMouseDown(new System.Windows.Forms.MouseEventArgs(left,1,At(from),y,0));
        OnMouseMove(new System.Windows.Forms.MouseEventArgs(left,0,At(to),y,0));
        OnMouseUp(new System.Windows.Forms.MouseEventArgs(left,1,At(to),y,0));
    }
}

sealed partial class StudioEditor
{
    internal static void CheckUi(string path,Action<bool,string> check)
    {
        System.Windows.Forms.Application.EnableVisualStyles();
        System.Windows.Forms.Application.SetUnhandledExceptionMode(System.Windows.Forms.UnhandledExceptionMode.ThrowException);
        Tool.CheckRecorderUi(check);
        using(var window=new StudioEditor(path,null))
        {
            window.ActivateEditor();
            var pump=(Action)delegate{System.Windows.Forms.Application.DoEvents();};
            pump();
            var bounds=window.Bounds;
            window.Fullscreen();pump();
            check(window.Bounds==System.Windows.Forms.Screen.FromControl(window).Bounds,"full editor");
            window.Fullscreen();pump();check(window.Bounds==bounds,"restore editor");
            window.Size=window.MinimumSize;pump();
            check(window.timeline.Bottom<=window.resultBar.Top && window.resultBar.Bottom<=window.state.Top &&
                window.resultBar.Controls.Count==4 && window.resultBar.Controls.Cast<System.Windows.Forms.Control>()
                .All(button=>window.resultBar.ClientRectangle.Contains(button.Bounds)),"output controls at minimum size");
            check(window.preview.Height>90 && window.preview.Right<=window.sidebar.Left &&
                window.timeline.Right<=window.sidebar.Left && window.preview.Bottom<=window.timeline.Top &&
                window.transport.Controls.Cast<System.Windows.Forms.Control>().All(c=>window.transport.ClientRectangle.Contains(c.Bounds)),
                "preview and selection controls fit at minimum size");
            window.Bounds=bounds;pump();
            string clean=window.plan.Snapshot();
            window.timeline.DragFrames(68,18);pump();
            check(window.begin==18 && window.end==69 && window.inFrame.Value==19 && window.outFrame.Value==69,
                "reverse drag with inclusive endpoints");
            window.timeline.DragFrames(35,35);
            check(window.position==35 && window.begin==18 && window.end==69,"click seeks without clearing selection");
            window.timeline.DragFrames(18,23);
            window.timeline.DragFrames(69,72);
            check(window.begin==23 && window.end==72,"adjust both handles");
            window.inFrame.Value=26;window.outFrame.Value=26;
            check(window.begin==25 && window.end==26 && window.position==25,"one frame via both numeric fields");
            window.timeline.DragFrames(32,70);
            check(window.begin==32 && window.end==71 && !window.dirty && clean==window.plan.Snapshot(),
                "forward drag without edit or save");
            if(Environment.GetCommandLineArgs().Contains("--show"))
            {
                var demo=System.Diagnostics.Stopwatch.StartNew();
                while(demo.ElapsedMilliseconds<18000){pump();System.Threading.Thread.Sleep(15);}
            }
            window.plan.Gain=window.plan.SystemGain=0;window.Sync();
            window.PlayRange();
            int[] selected=window.renderPlan.Fragment(window.doc,32,71).Timeline(window.doc);
            check(window.playing && window.playback.SequenceEqual(selected) && window.position==selected[0],
                "selection playback uses export frames");
            window.Advance(selected.Length);
            check(!window.playing && window.position==selected.Last() && window.fragmentPlan==null,
                "stop on last selected frame");
            window.plan=Edition.Restore(clean,window.doc);window.Sync();
            window.SelectRange(0,window.doc.Duration);window.SeekResult(0);
            for(int i=0;i<6;i++)
            {
                window.Page(i);pump();
                check(window.pages[i].Visible && window.pages[i].Width>window.captionBox.Width,"page "+i);
            }
            window.Page(4);
            window.Place(new Point(310,174),new Point(45,28));pump();
            check(window.plan.CameraX<30 && window.plan.CameraY<30,"move camera");
            window.History(-1);
            check(window.plan.CameraX==100 && window.plan.CameraY==100,"undo camera");
            window.Page(2);
            window.gain.Value=25;window.systemGain.Value=12;
            check(window.plan.Gain==25 && window.plan.SystemGain==12,"separate tracks");
            window.Page(1);
            window.EditSpan(window.plan.Points[0],8,42);
            window.magnify.Value=215;window.ApplyAnnotation();
            check(window.plan.Points[0].First==8 && window.plan.Points[0].Last==42 &&
                window.plan.Points[0].Zoom==215,"move resize and edit marker");
            window.SelectRange(30,60);
            int before=window.sequence.Length;
            window.speed.Value=100;window.ChangeSpeed();
            check(window.sequence.Length>before && window.plan.First==0 && window.plan.Last==120,"change selected rate");
            window.SelectRange(45,60);window.Cut();
            check(Array.IndexOf(window.sequence,45)==-1 && window.sequence[0]==0,"cut without trim");
            window.Seek(55);window.resultBar.Jump(1);
            check(window.position==60,"step from an excluded frame to the next surviving edge");
            window.Seek(55);window.resultBar.Jump(-1);
            check(window.position==44,"step from an excluded frame to the previous surviving edge");
            window.Trim(5,70);
            check(window.sequence[0]==5 && window.sequence.Last()<70,"explicit trim");
            window.Seek(0);window.resultBar.Jump(1);
            check(window.position==5,"enter first retained frame after trimming the intro");
            window.Seek(99);window.resultBar.Jump(-1);
            check(window.position==window.sequence.Last(),"enter last retained frame after trimming the end");
            window.History(-1);check(window.plan.Last==120,"undo trim");
            window.Seek(60);window.SplitPart();window.MovePart(-1);
            check(window.sequence[0]==60 && window.SeekIndex(60)==0 && window.SeekIndex(0)>0,"piece order preview");
            window.SeekResult(0);
            window.resultBar.Jump(1);
            check(window.resultBar.Current==1 && window.position==window.sequence[1],"step final frame");
            window.resultBar.Jump(2);
            check(window.resultBar.Current==window.order.Start(1) &&
                window.position==window.sequence[window.resultBar.Current],"jump output at cut");
            window.resultBar.Jump(-2);
            check(window.resultBar.Current==0 && window.position==60,"jump back to reordered start");
            window.Seek(90);
            check(window.resultBar.Current==window.SeekIndex(90),"sync source and result");
            window.SeekResult(window.sequence.Length);
            check(window.resultBar.Current==window.sequence.Length-1 && window.position==window.sequence.Last(),"last output frame");
            window.SavePlan();
            check(Edition.Load(window.doc).Snapshot()==window.plan.Snapshot(),"reopen all edits");
            window.Close();pump();
        }
        int actions=0;
        using(var panel=new StudioOverlay(new Point(40,40),true,true,()=>actions+=1,()=>actions+=2,()=>actions+=4,()=>actions+=8))
        {
            panel.Show();System.Windows.Forms.Application.DoEvents();
            panel.SetStats("00:02:14","59,8 к/с",true,true,"Test",true);
            check(panel.Width<=340 && panel.Height<=60 && !panel.ShowInTaskbar && panel.TopMost &&
                panel.FormBorderStyle==System.Windows.Forms.FormBorderStyle.None && panel.Camera!=null &&
                panel.Region!=null && !panel.Region.IsVisible(0,0),"compact rounded panel");
            var size=panel.Size;
            panel.SetStats("00:02:14","57 / 30 к/с",false,false,"1920 × 1080 · цель 60 к/с\n"+
                "Экран · получено 58 к/с · записано 57 к/с · 9 мс · пропущено 3\n"+
                "Камера · получено 30 к/с · записано 30 к/с · 18 мс",false,true);
            panel.ShowDetails(true);
            System.Windows.Forms.Application.DoEvents();
            var fact=panel.Controls.OfType<System.Windows.Forms.Label>().Single(x=>x.AccessibleName=="Показатели экрана и камеры");
            check(fact.Visible && panel.ClientRectangle.Contains(fact.Bounds) &&
                fact.Height>=3*fact.Font.Height && fact.Text.Contains("30 к/с"),"integrated recording details");
            panel.ShowDetails(false);
            check(panel.Size==size && !fact.Visible,"compact recording controls restored");
            foreach(var button in panel.Controls.OfType<System.Windows.Forms.Button>())button.PerformClick();
            check(actions==15,"overlay buttons");
        }
    }
}
