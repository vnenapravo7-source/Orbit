using System;
using System.IO;
using System.Drawing;
using System.Linq;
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
    static void Main(string[] args)
    {
        string path=Path.Combine(Path.GetTempPath(),"sTools-studio-"+Guid.NewGuid());
        Directory.CreateDirectory(path);
        try
        {
            Timebase();Session(path,args.Length==0?null:args[0]);
            Console.WriteLine("MediaStudio OK · "+checks+" checks");
        }
        finally { Directory.Delete(path,true); }
    }
}
