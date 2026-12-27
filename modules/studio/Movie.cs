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
    readonly FileStream file;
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
    public Project(string path, int width, int height, int fps)
    {
        file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
        Width = width;
        Height = height;
        Fps = fps;
        using (var w = new BinaryWriter(file, Encoding.UTF8, true))
        {
            w.Write(0x31525453);
            w.Write(width);
            w.Write(height);
            w.Write(fps);
        }
    }
    public Project(string path)
    {
        file = File.OpenRead(path);
        try
        {
            using (var r = new BinaryReader(file, Encoding.UTF8, true))
            {
                if (r.ReadInt32() != 0x31525453)
                    throw new InvalidDataException("Неизвестный проект");
                Width = r.ReadInt32();
                Height = r.ReadInt32();
                Fps = r.ReadInt32();
                if (Width < 16 || Height < 16 || Width > 3840 || Height > 2160 || Fps < 1 || Fps > 60)
                    throw new InvalidDataException("Размер проекта вне диапазона");
                while (file.Position + 20 <= file.Length)
                {
                    var e = new Frame { Index = r.ReadInt32(), X = r.ReadInt32(),      Y = r.ReadInt32(),
                                        Click = r.ReadInt32(), Length = r.ReadInt32(), Start = file.Position };
                    if (e.Index < Duration || e.Index > Fps * 3600 * 4 || e.Length < 1 || e.Length > 24000000 ||
                        e.Start + e.Length > file.Length)
                        break;
                    entries.Add(e);
                    file.Position += e.Length;
                }
            }
        }
        catch
        {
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
        if (index < Duration)
            return true;
        if (file.Position + jpeg.Length > Movie.MaxBytes)
            return false;
        using (var w = new BinaryWriter(file, Encoding.UTF8, true))
        {
            w.Write(index);
            w.Write(pointer.X);
            w.Write(pointer.Y);
            w.Write(click);
            w.Write(jpeg.Length);
            entries.Add(new Frame { Index = index, X = pointer.X, Y = pointer.Y, Click = click, Length = jpeg.Length,
                                    Start = file.Position });
            w.Write(jpeg);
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
    byte[] Read(Frame e)
    {
        file.Position = e.Start;
        using (var r = new BinaryReader(file, Encoding.UTF8, true)) return r.ReadBytes(e.Length);
    }
    public Bitmap Render(int index, int zoom, bool pointer, bool border)
    {
        Frame frame = Find(index);
        using (var stream = new MemoryStream(Read(frame))) using (var src = new Bitmap(stream))
        {
            if (src.Width != Width || src.Height != Height)
                throw new InvalidDataException("Размер кадра изменился.");
            double delta = (index - frame.Click) / (double)Fps;
            double ease = delta >= 0 && delta < 1.6 ? Math.Min(1, Math.Min(delta * 4, (1.6 - delta) * 3)) : 0;
            double scale = 1 + (zoom / 100.0 - 1) * ease * ease * (3 - 2 * ease);
            int w = (int)(Width / scale), h = (int)(Height / scale);
            Frame focus = Find(Math.Max(0, frame.Click));
            int x = Math.Max(0, Math.Min(Width - w, focus.X - w / 2)),
                y = Math.Max(0, Math.Min(Height - h, focus.Y - h / 2));
            if (pointer && frame.X >= 0 && frame.Y >= 0 && frame.X < Width && frame.Y < Height)
                using (var g = Graphics.FromImage(src))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    int rad = Math.Max(8, Width / 85);
                    using (var fill = new SolidBrush(Color.FromArgb(110, 255, 109, 59)))
                        g.FillEllipse(fill, frame.X - rad, frame.Y - rad, 2 * rad, 2 * rad);
                    g.FillEllipse(Brushes.White, frame.X - 4, frame.Y - 4, 8, 8);
                    if (delta >= 0 && delta < 0.45)
                    {
                        int k = (int)(rad * (1 + 3 * delta));
                        using (var ring = new Pen(Color.Coral, 3))
                            g.DrawEllipse(ring, frame.X - k, frame.Y - k, 2 * k, 2 * k);
                    }
                }
            var output = new Bitmap(Width, Height);
            using (var g = Graphics.FromImage(output))
            {
                int pad = border ? Math.Min(Width, Height) / 24 : 0;
                g.Clear(Color.FromArgb(32, 34, 41));
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.DrawImage(src, new Rectangle(pad, pad, Width - pad * 2, Height - pad * 2), x, y, w, h,
                            GraphicsUnit.Pixel);
            }
            return output;
        }
    }
    public void Export(string dest, int first, int last, int zoom, bool pointer, bool border, Action<int> progress,
                       Func<bool> cancel)
    {
        if (first < 0 || last <= first || last > Duration)
            throw new ArgumentException("Уточните начало и конец отрезка");
        string audio = Path.ChangeExtension(Name, ".wav");
        string part = dest + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using (var pcm = File.Exists(audio) ? File.OpenRead(audio) : null) using (
                var stream = File.Open(part, FileMode.CreateNew, FileAccess.Write,
                                       FileShare.None)) using (var avi =
                                                                   new Movie(stream, Width, Height, Fps, pcm != null))
            {
                if (pcm != null)
                    Movie.SeekPcm(pcm, 2 * ((long)first * Movie.AudioRate / Fps));
                for (int i = first; i < last; i++)
                {
                    if (cancel())
                        throw new OperationCanceledException();
                    if (zoom == 100 && !pointer && !border)
                        avi.Add(Read(Find(i)), pcm);
                    else
                        using (var img = Render(i, zoom, pointer, border)) avi.Add(Jpeg(img), pcm);
                    if ((i - first) % Fps == 0)
                        progress((i - first) * 100 / (last - first));
                }
            }
            File.Move(part, dest);
        }
        finally
        {
            if (File.Exists(part))
                File.Delete(part);
        }
    }
    public void Dispose()
    {
        file.Dispose();
    }
}
