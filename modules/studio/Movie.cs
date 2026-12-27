using System;
using System.IO;
using System.Text;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Drawing2D;
using System.Collections.Generic;
using System.Linq;

// RIFF AVI 1.0, Motion JPEG + optional mono 16-bit PCM. Every frame is seekable.
sealed class Movie : IDisposable
{
    readonly BinaryWriter w;
    readonly Stack<long> sizes = new Stack<long>();
    readonly List<Entry> index = new List<Entry>();
    struct Entry
    {
        public string Name;
        public uint Offset, Size;
    }
    readonly int fps;
    readonly long origin, framesPos, lengthPos, samplesPos;
    int frames, samples;
    public const int AudioRate = 44100;
    public const long MaxBytes = 1980000000;
    public long Position
    {
        get {
            return w.BaseStream.Position;
        }
    }
    void Id(string id)
    {
        w.Write(Encoding.ASCII.GetBytes(id));
    }
    void Begin(string name)
    {
        Id(name);
        sizes.Push(Position);
        w.Write(0);
    }
    void Patch(long pos, long value)
    {
        long end = Position;
        w.BaseStream.Position = pos;
        w.Write(checked((uint)value));
        w.BaseStream.Position = end;
    }
    void End()
    {
        long size = sizes.Pop();
        Patch(size, Position - size - 4);
        if ((Position & 1) != 0)
            w.Write((byte)0);
    }
    void List(string name)
    {
        Begin("LIST");
        Id(name);
    }
    public Movie(Stream file, int width, int height, int fps, bool sound)
    {
        this.fps = fps;
        w = new BinaryWriter(file, Encoding.ASCII, true);
        Begin("RIFF");
        Id("AVI ");
        List("hdrl");
        Begin("avih");
        w.Write(1000000 / fps);
        w.Write(0);
        w.Write(0);
        w.Write(0x10);
        framesPos = Position;
        w.Write(0);
        w.Write(0);
        w.Write(sound ? 2 : 1);
        w.Write(width * height * 3);
        w.Write(width);
        w.Write(height);
        w.Write(new byte[16]);
        End();
        List("strl");
        Begin("strh");
        Id("vids");
        Id("MJPG");
        w.Write(new byte[12]);
        w.Write(1);
        w.Write(fps);
        w.Write(0);
        lengthPos = Position;
        w.Write(0);
        w.Write(width * height * 3);
        w.Write(-1);
        w.Write(0);
        w.Write(0);
        w.Write((short)width);
        w.Write((short)height);
        End();
        Begin("strf");
        w.Write(40);
        w.Write(width);
        w.Write(height);
        w.Write((short)1);
        w.Write((short)24);
        Id("MJPG");
        w.Write(width * height * 3);
        w.Write(new byte[16]);
        End();
        End();
        if (sound)
        {
            List("strl");
            Begin("strh");
            Id("auds");
            w.Write(new byte[16]);
            w.Write(2);
            w.Write(AudioRate * 2);
            w.Write(0);
            samplesPos = Position;
            w.Write(0);
            w.Write(2 * AudioRate / fps);
            w.Write(-1);
            w.Write(2);
            w.Write(new byte[8]);
            End();
            Begin("strf");
            w.Write((short)1);
            w.Write((short)1);
            w.Write(AudioRate);
            w.Write(2 * AudioRate);
            w.Write((short)2);
            w.Write((short)16);
            End();
            End();
        }
        End();
        List("movi");
        origin = Position - 4;
    }
    void Data(string key, byte[] buffer)
    {
        index.Add(new Entry { Name = key, Offset = checked((uint)(Position - origin)), Size = (uint)buffer.Length });
        Begin(key);
        w.Write(buffer);
        End();
    }
    public void Add(byte[] jpeg, Stream pcm)
    {
        if (Position + index.Count * 16L + jpeg.Length > MaxBytes)
            throw new IOException("Видео больше 1,98 ГБ. Выберите более короткий фрагмент.");
        Data("00dc", jpeg);
        frames++;
        if (samplesPos == 0)
            return;
        int n = (int)((long)frames * AudioRate / fps) - samples;
        var block = new byte[n * 2];
        for (int p = 0; p < block.Length;)
        {
            int read = pcm.Read(block, p, block.Length - p);
            if (read == 0)
                break;
            p += read;
        }
        Data("01wb", block);
        samples += n;
    }
    public void Dispose()
    {
        End();
        Begin("idx1");
        foreach (var e in index)
        {
            Id(e.Name);
            w.Write(16);
            w.Write(e.Offset);
            w.Write(e.Size);
        }
        End();
        End();
        Patch(framesPos, frames);
        Patch(lengthPos, frames);
        if (samplesPos != 0)
            Patch(samplesPos, samples);
        w.Dispose();
    }
    // MCI stops acquiring audio while muted. Fill those wall-clock gaps on the timeline.
    public static void InsertSilence(Stream input, Stream output, IList<long> boundaries)
    {
        long end = SeekPcm(input, 0);
        var writer = new BinaryWriter(output, Encoding.ASCII, true);
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(0);
        writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(AudioRate);
        writer.Write(AudioRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(0);
        var buffer = new byte[65536];
        var zeros = new byte[buffer.Length];
        for (int i = 0; i <= boundaries.Count; i++)
        {
            long length = i == boundaries.Count ? end - input.Position :
                          2 * (boundaries[i] * AudioRate / 1000) - (output.Position - 44);
            while (length > 0)
            {
                int n = (int)Math.Min(length, buffer.Length);
                int read = i % 2 == 0 ? input.Read(buffer, 0, (int)Math.Min(n, end - input.Position)) : 0;
                if (read > 0)
                    output.Write(buffer, 0, read);
                else
                    output.Write(zeros, 0, n);
                length -= read > 0 ? read : n;
            }
        }
        int size = checked((int)output.Position);
        output.Position = 4;
        writer.Write(size - 8);
        output.Position = 40;
        writer.Write(size - 44);
        output.Position = size;
    }
    public static long SeekPcm(Stream s, long offset)
    {
        var r = new BinaryReader(s, Encoding.ASCII, true);
        if (r.ReadUInt32() != 0x46464952)
            throw new InvalidDataException("Нет WAV");
        r.ReadUInt32();
        if (r.ReadUInt32() != 0x45564157)
            throw new InvalidDataException("Нет WAV");
        bool valid = false;
        while (s.Position < s.Length - 7)
        {
            uint id = r.ReadUInt32(), size = r.ReadUInt32();
            long end = s.Position + size;
            if (end > s.Length)
                break;
            if (id == 0x20746d66 && size >= 16)
                valid = r.ReadInt16() == 1 && r.ReadInt16() == 1 && r.ReadInt32() == AudioRate &&
                        r.ReadInt32() == 2 * AudioRate && r.ReadInt16() == 2 && r.ReadInt16() == 16;
            if (valid && id == 0x61746164)
            {
                s.Position += Math.Min(offset, end - s.Position);
                return end;
            }
            s.Position = end + (size & 1);
        }
        throw new InvalidDataException("Для озвучки нужен PCM 44,1 кГц, 16 бит, моно.");
    }
}

// One append-only project per session. A clean prefix remains readable on interruption.
sealed class Project : IDisposable
{
    [Flags] internal enum Tracks { Legacy=-1, None=0, Mic=1, Windows=2, Camera=4 }
    readonly FileStream file;
    Project camera;
    readonly object wallpaperLock=new object();
    Bitmap wallpaper;
    string wallpaperId;
    readonly Tracks tracks;
    internal bool HasMic {get{return (tracks&Tracks.Mic)!=0 && File.Exists(Path.ChangeExtension(Name,".wav"));}}
    internal bool HasWindows {get{return tracks!=Tracks.Legacy && (tracks&Tracks.Windows)!=0 && File.Exists(EditedPcm.SystemPath(Name));}}
    internal bool HasCamera {get{return camera!=null && camera.Count>0;}}
    internal string Missing {get;private set;}
    internal static string CameraPath(string path){return Path.ChangeExtension(path,".stcam");}
    readonly bool repeatedFrames;
    readonly List<Frame> entries = new List<Frame>();
    public struct Frame
    {
        public int Index, X, Y, Click;
        public long Start;
        public int Length;
    }
    public int Width, Height, Fps;
    public int Count
    {
        get {
            return entries.Count;
        }
    }
    public int Duration
    {
        get {
            return entries.Count == 0 ? 0 : entries[Count - 1].Index + 1;
        }
    }
    public string Name
    {
        get {
            return file.Name;
        }
    }
    public Project(string path, int width, int height, int fps) : this(path,width,height,fps,Tracks.Legacy) {}
    internal Project(string path,int width,int height,int fps,Tracks sources)
    {
        tracks=sources;
        if (width<16 || width>3840 || height<16 || height>2160 || fps<1 || fps>60)
            throw new ArgumentOutOfRangeException();
        file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read,65536);
        repeatedFrames=true;
        Width = width;
        Height = height;
        Fps = fps;
        using (var w = new BinaryWriter(file, Encoding.UTF8, true))
        {
            w.Write(tracks==Tracks.Legacy?0x32525453:0x33525453);
            w.Write(width);
            w.Write(height);
            w.Write(fps);
            if(tracks!=Tracks.Legacy)w.Write((int)tracks);
        }
    }
    public Project(string path) : this(path,false){}
    Project(string path,bool layer)
    {
        file = File.OpenRead(path);
        try
        {
            using (var r = new BinaryReader(file, Encoding.UTF8, true))
            {
                int magic=r.ReadInt32();
                bool modern=magic==0x33525453;
                if(layer && magic!=0x32525453)throw new InvalidDataException("Неизвестный формат камеры.");
                repeatedFrames=modern || magic==0x32525453;
                if (!repeatedFrames && magic!=0x31525453)
                    throw new InvalidDataException("Неизвестный проект");
                Width = r.ReadInt32();
                Height = r.ReadInt32();
                Fps = r.ReadInt32();
                tracks=modern?(Tracks)r.ReadInt32():Tracks.Legacy;
                if(modern && (uint)tracks>7)throw new InvalidDataException("Неизвестная дорожка проекта.");
                if (Width < 16 || Height < 16 || Width > 3840 || Height > 2160 || Fps < 1 || Fps > 60)
                    throw new InvalidDataException("Размер проекта вне диапазона");
                while (file.Position + 20 <= file.Length)
                {
                    var e = new Frame { Index = r.ReadInt32(), X = r.ReadInt32(),      Y = r.ReadInt32(),
                                        Click = r.ReadInt32(), Length = r.ReadInt32(), Start = file.Position };
                    if (e.Index < Duration || e.Index > Fps * 3600 * 4 || e.Length < 0 || e.Length > 24000000 ||
                        e.Start + e.Length > file.Length) break;
                    if (e.Length==0)
                    {
                        if (!repeatedFrames || Count==0) break;
                        e.Start=entries[Count-1].Start;
                        e.Length=entries[Count-1].Length;
                    }
                    else file.Position+=e.Length;
                    entries.Add(e);
                }
            }
            if(tracks!=Tracks.Legacy)
            {
                var missing=new List<string>();
                if((tracks&Tracks.Camera)!=0)
                {
                    try
                    {
                        camera=new Project(CameraPath(Name),true);
                        if(camera.Fps!=Fps || camera.Width!=960 || camera.Height!=540 || camera.Count==0)
                        {
                            camera.Dispose();camera=null;
                        }
                    }
                    catch(IOException){camera=null;}
                    catch(InvalidDataException){camera=null;}
                    catch(UnauthorizedAccessException){camera=null;}
                    if(!HasCamera)missing.Add("камера");
                }
                if((tracks&Tracks.Mic)!=0 && !HasMic)missing.Add("микрофон");
                if((tracks&Tracks.Windows)!=0 && !HasWindows)missing.Add("звук Windows");
                if(missing.Count>0)Missing="Нет дорожек · "+String.Join(", ",missing)+". Проверьте файлы проекта.";
            }
        }
        catch
        {
            if(camera!=null)camera.Dispose();
            file.Dispose();
            throw;
        }
    }
    public static byte[] Jpeg(Bitmap bmp)
    {
        using (var s = new MemoryStream())
        {
            bmp.Save(s, ImageFormat.Jpeg);
            return s.ToArray();
        }
    }
    public bool Add(int index, Point pointer, int click, byte[] jpeg)
    {
        return Append(index,pointer,click,jpeg,jpeg==null?0:jpeg.Length);
    }
    // Projects use 64-bit stream offsets, independent of the AVI 1.0 export cap.
    public bool Append(int index, Point pointer, int click, byte[] jpeg,int length)
    {
        if (index<Duration || index>Fps*3600*4 || length<0 || length>24000000 ||
            length>0 && (jpeg==null || length>jpeg.Length) || length==0 && (!repeatedFrames || Count==0))
            return false;
        using (var w = new BinaryWriter(file, Encoding.UTF8, true))
        {
            w.Write(index); w.Write(pointer.X); w.Write(pointer.Y); w.Write(click);
            w.Write(length);
            var entry=new Frame{Index=index,X=pointer.X,Y=pointer.Y,Click=click,
                Length=length,Start=file.Position};
            if (length==0)
            {
                entry.Length=entries[Count-1].Length;
                entry.Start=entries[Count-1].Start;
            }
            else w.Write(jpeg,0,length);
            entries.Add(entry);
        }
        return true;
    }
    public Frame Find(int index)
    {
        int l = 0, r = Count;
        while (r - l > 1)
        {
            int m = (l + r) / 2;
            if (entries[m].Index <= index)
                l = m;
            else
                r = m;
        }
        return entries[l];
    }
    public int NextClick(int index,int direction)
    {
        int current=-1;
        foreach(var frame in entries)
        {
            if (frame.Click<0 || frame.Click>frame.Index || frame.Click==current) continue;
            if (direction>0 && frame.Click>index) return frame.Click;
            if (direction<0 && frame.Click>=index) break;
            current=frame.Click;
        }
        return direction<0?current:-1;
    }
    internal int[] Clicks()
    {
        return entries.Where(e=>e.Click>=0 && e.Click<=e.Index).Select(e=>e.Click).Distinct().OrderBy(i=>i).ToArray();
    }
    byte[] Read(Frame e)
    {
        lock(file)
        {
            file.Position=e.Start;
            using(var r=new BinaryReader(file,Encoding.UTF8,true))
            {
                var image=r.ReadBytes(e.Length);
                if (image.Length!=e.Length) throw new EndOfStreamException("Неполный кадр.");
                return image;
            }
        }
    }
    internal Size CameraSize(int index)
    {
        if(!HasCamera || index<camera.entries[0].Index)return Size.Empty;
        var item=camera.Find(index);
        // A stopped camera must never freeze a previously visible portrait
        // over the rest of the recording.
        if(index-item.Index>Math.Max(1,Fps/2))return Size.Empty;
        if(item.X<1 || item.Y<1 || item.X>camera.Width || item.Y>camera.Height ||
           item.Length>3000000)throw new InvalidDataException("Повреждена дорожка камеры.");
        return new Size(item.X,item.Y);
    }
    internal Bitmap CameraFrame(int index)
    {
        if(CameraSize(index).IsEmpty)return null;
        var item=camera.Find(index);
        using(var bytes=new MemoryStream(camera.Read(item)))
        using(var image=new Bitmap(bytes))
        {
            if(image.Width!=item.X || image.Height!=item.Y ||
               image.RawFormat.Guid!=ImageFormat.Jpeg.Guid && image.RawFormat.Guid!=ImageFormat.Png.Guid)
                throw new InvalidDataException("Размер или формат кадра камеры изменился.");
            return image.Clone(new Rectangle(Point.Empty,image.Size),PixelFormat.Format32bppArgb);
        }
    }
    // A project never stores or automatically dereferences an arbitrary path.
    // Imported images are normalized into one adjacent file with a random ID.
    string Asset(string id)
    {
        Guid parsed;
        if(!Guid.TryParseExact(id,"N",out parsed))throw new InvalidDataException("Проверьте имя фона.");
        return Name+"."+parsed.ToString("N")+".png";
    }
    static Bitmap DecodeBackdrop(string path)
    {
        if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0 || new FileInfo(path).Length>67108864)
            throw new InvalidDataException("Выберите локальный PNG или JPEG размером до 64 МБ.");
        using(var file=File.OpenRead(path))
        using(var image=Image.FromStream(file,false,false))
        {
            if((long)image.Width*image.Height>32000000 || image.Width>8192 || image.Height>8192 ||
                image.RawFormat.Guid!=ImageFormat.Jpeg.Guid && image.RawFormat.Guid!=ImageFormat.Png.Guid)
                throw new InvalidDataException("Нужен PNG или JPEG до 32 Мп, каждая сторона до 8192 пикселей.");
            double scale=Math.Min(1,3840.0/Math.Max(image.Width,image.Height));
            return new Bitmap(image,Math.Max(1,(int)Math.Round(image.Width*scale)),Math.Max(1,(int)Math.Round(image.Height*scale)));
        }
    }
    internal string ImportBackdrop(string selected)
    {
        string id=Guid.NewGuid().ToString("N"),dest=Asset(id),part=dest+".tmp";
        using(var image=DecodeBackdrop(selected))
        {
            try
            {
                using(var stream=new FileStream(part,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    image.Save(stream,ImageFormat.Png);
                File.Move(part,dest);
            }
            finally{if(File.Exists(part))File.Delete(part);}
        }
        return id;
    }
    internal void DrawBackdrop(Graphics g,Size output,string id)
    {
        lock(wallpaperLock)
        {
            if(wallpaperId!=id)
            {
                var next=DecodeBackdrop(Asset(id));
                if(wallpaper!=null)wallpaper.Dispose();
                wallpaper=next;wallpaperId=id;
            }
            double scale=Math.Max(output.Width/(double)wallpaper.Width,output.Height/(double)wallpaper.Height);
            int w=Math.Max(1,(int)Math.Round(output.Width/scale)),h=Math.Max(1,(int)Math.Round(output.Height/scale));
            g.InterpolationMode=InterpolationMode.Bilinear;
            g.DrawImage(wallpaper,new Rectangle(Point.Empty,output),(wallpaper.Width-w)/2,(wallpaper.Height-h)/2,w,h,GraphicsUnit.Pixel);
        }
    }
    internal Edition Plan(int first,int last,int zoom,bool pointer,bool border)
    {
        return new Edition{First=first,Last=last,Zoom=zoom,Cursor=pointer?1:0,Padding=border?4:0};
    }
    public Bitmap Render(int index,int zoom,bool pointer,bool border)
    {
        return Render(index,Plan(0,Duration,zoom,pointer,border));
    }
    public Bitmap Render(int index,Edition plan,Size preview=default(Size))
    {
        if (index<0 || index>=Duration) throw new ArgumentOutOfRangeException();
        using (var stream=new MemoryStream(Read(Find(index))))
        using (var source=new Bitmap(stream))
        {
            if (source.Width!=Width || source.Height!=Height || source.RawFormat.Guid!=ImageFormat.Jpeg.Guid)
                throw new InvalidDataException("Размер или формат кадра изменился.");
            return plan.Render(this,source,index,preview);
        }
    }
    public void Export(string dest,int first,int last,int zoom,bool pointer,bool border,Action<int> progress,
                       Func<bool> cancel)
    {
        Export(dest,Plan(first,last,zoom,pointer,border),progress,cancel);
    }
    public void Export(string dest,Edition plan,Action<int> progress,Func<bool> cancel)
    {
        int[] timeline=plan.Timeline(this);
        var output=plan.Canvas(this);
        string part=dest+"."+Guid.NewGuid().ToString("N")+".part";
        try
        {
            using(var pcm=EditedPcm.Open(this,plan,timeline.Length))
            using(var stream=File.Open(part,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            using(var avi=new Movie(stream,output.Width,output.Height,Fps,pcm!=null))
            {
                for(int i=0;i<timeline.Length;i++)
                {
                    if(cancel()) throw new OperationCanceledException();
                    int index=timeline[i];
                    using(var audio=pcm==null?null:new MemoryStream(pcm.Block,0,pcm.Read(i,index),false))
                    {
                        if (plan.Direct && (!HasCamera || !plan.Camera)) avi.Add(Read(Find(index)),audio);
                        else using(var img=Render(index,plan)) avi.Add(Jpeg(img),audio);
                    }
                    if(i%Math.Max(1,Fps/2)==0) progress(i*100/timeline.Length);
                }
            }
            if(cancel()) throw new OperationCanceledException();
            File.Move(part,dest);
        }
        finally { if(File.Exists(part)) File.Delete(part); }
    }
    public void Dispose()
    {
        if(camera!=null)camera.Dispose();
        lock(wallpaperLock){if(wallpaper!=null)wallpaper.Dispose();wallpaper=null;}
        lock(file) file.Dispose();
    }
}
