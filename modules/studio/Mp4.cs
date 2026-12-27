using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

// Synchronous Media Foundation sink on the exporter MTA worker. COM slots include IUnknown.
static class Mp4
{
    [DllImport("mfplat.dll")]
    static extern int MFStartup(int version, int flags);
    [DllImport("mfplat.dll")]
    static extern int MFShutdown();
    [DllImport("mfplat.dll")]
    static extern int MFCreateMediaType(out IntPtr type);
    [DllImport("mfplat.dll")]
    static extern int MFCreateSample(out IntPtr sample);
    [DllImport("mfplat.dll")]
    static extern int MFCreateMemoryBuffer(int bytes, out IntPtr buffer);
    [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    static extern int MFCreateSinkWriterFromURL(string file, IntPtr stream, IntPtr options, out IntPtr writer);

    delegate int SetGuid(IntPtr self, ref Guid key, ref Guid value);
    delegate int Set32(IntPtr self, ref Guid key, int value);
    delegate int Set64(IntPtr self, ref Guid key, long value);
    delegate int AddStream(IntPtr self, IntPtr type, out int index);
    delegate int SetInput(IntPtr self, int index, IntPtr type, IntPtr attrs);
    delegate int WriteSample(IntPtr self, int index, IntPtr sample);
    delegate int LockBuffer(IntPtr self, out IntPtr bytes, IntPtr max, IntPtr current);
    delegate int SetLength(IntPtr self, int size);
    delegate int AddBuffer(IntPtr self, IntPtr buffer);
    delegate int Timestamp(IntPtr self, long time);
    delegate int Simple(IntPtr self);
    static T Method<T>(IntPtr obj, int slot)
        where T : class
    {
        IntPtr entry = Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * IntPtr.Size);
        return (T)(object)Marshal.GetDelegateForFunctionPointer(entry, typeof(T));
    }
    static void Check(int hr)
    {
        if (hr < 0)
            Marshal.ThrowExceptionForHR(hr, IntPtr.Zero);
    }
    static void Release(IntPtr obj)
    {
        if (obj != IntPtr.Zero)
            Marshal.Release(obj);
    }
    static readonly Guid MF_MT_MAJOR_TYPE = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    static readonly Guid MF_MT_SUBTYPE = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    static readonly Guid MF_MT_FRAME_SIZE = new Guid("1652c33d-d6b2-4012-b834-72030849a37d");
    static readonly Guid MF_MT_FRAME_RATE = new Guid("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new Guid("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    static readonly Guid MF_MT_INTERLACE_MODE = new Guid("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    static readonly Guid MF_MT_AVG_BITRATE = new Guid("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    static readonly Guid MF_MT_DEFAULT_STRIDE = new Guid("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    static readonly Guid MF_MT_AUDIO_NUM_CHANNELS = new Guid("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    static readonly Guid MF_MT_AUDIO_SAMPLES_PER_SECOND = new Guid("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    static readonly Guid MF_MT_AUDIO_BITS_PER_SAMPLE = new Guid("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    static readonly Guid MF_MT_AUDIO_AVG_BYTES_PER_SECOND = new Guid("1aab75c8-cfef-451c-ab95-ac034b8e1731");
    static readonly Guid MF_MT_AUDIO_BLOCK_ALIGNMENT = new Guid("322de230-9eeb-43bd-ab7a-ff412251541d");
    static readonly Guid MF_MT_AAC_PAYLOAD_TYPE = new Guid("bfbabe79-7434-4d1c-94f0-72a3b9e17188");
    static readonly Guid MFMediaType_Audio = new Guid("73647561-0000-0010-8000-00aa00389b71");
    static readonly Guid MFMediaType_Video = new Guid("73646976-0000-0010-8000-00aa00389b71");
    static readonly Guid MFVideoFormat_H264 = new Guid("34363248-0000-0010-8000-00aa00389b71");
    static readonly Guid MFVideoFormat_NV12 = new Guid("3231564e-0000-0010-8000-00aa00389b71");
    static readonly Guid MFAudioFormat_PCM = new Guid("00000001-0000-0010-8000-00aa00389b71");
    static readonly Guid MFAudioFormat_AAC = new Guid("00001610-0000-0010-8000-00aa00389b71");

    static void Set(IntPtr type, Guid key, Guid value)
    {
        Check(Method<SetGuid>(type, 24)(type, ref key, ref value));
    }
    static void Set(IntPtr type, Guid key, int value)
    {
        Check(Method<Set32>(type, 21)(type, ref key, value));
    }
    static void Pair(IntPtr type, Guid key, int x, int y)
    {
        Check(Method<Set64>(type, 22)(type, ref key, ((long)x << 32) | (uint)y));
    }
    static int Configure(IntPtr writer, bool video, int width, int height, int fps)
    {
        int index = 0;
        foreach (bool compressed in new[] { true, false })
        {
            IntPtr type = IntPtr.Zero;
            try
            {
                Check(MFCreateMediaType(out type));
                if (video)
                {
                    Set(type, MF_MT_MAJOR_TYPE, MFMediaType_Video);
                    Set(type, MF_MT_SUBTYPE, compressed ? MFVideoFormat_H264 : MFVideoFormat_NV12);
                    Set(type, MF_MT_INTERLACE_MODE, 2);
                    Pair(type, MF_MT_FRAME_SIZE, width, height);
                    Pair(type, MF_MT_FRAME_RATE, fps, 1);
                    Pair(type, MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
                    if (compressed)
                        Set(type, MF_MT_AVG_BITRATE, Math.Max(800000, Math.Min(36000000, width * height * fps / 6)));
                    else
                        Set(type, MF_MT_DEFAULT_STRIDE, width);
                }
                else
                {
                    Set(type, MF_MT_MAJOR_TYPE, MFMediaType_Audio);
                    Set(type, MF_MT_SUBTYPE, compressed ? MFAudioFormat_AAC : MFAudioFormat_PCM);
                    Set(type, MF_MT_AUDIO_NUM_CHANNELS, 1);
                    Set(type, MF_MT_AUDIO_SAMPLES_PER_SECOND, Movie.AudioRate);
                    Set(type, MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
                    Set(type, MF_MT_AUDIO_AVG_BYTES_PER_SECOND, compressed ? 12000 : Movie.AudioRate * 2);
                    if (compressed)
                        Set(type, MF_MT_AAC_PAYLOAD_TYPE, 0);
                    else
                        Set(type, MF_MT_AUDIO_BLOCK_ALIGNMENT, 2);
                }
                if (compressed)
                    Check(Method<AddStream>(writer, 3)(writer, type, out index));
                else
                    Check(Method<SetInput>(writer, 4)(writer, index, type, IntPtr.Zero));
            }
            finally
            {
                Release(type);
            }
        }
        return index;
    }

    // Use absolute counters, avoiding accumulated rounding error at 24 and 30 fps.
    internal static long Time(long units, int rate)
    {
        return units * 10000000L / rate;
    }
    static void Write(IntPtr writer, int index, byte[] bytes, int size, long start, long end)
    {
        IntPtr sample = IntPtr.Zero, buffer = IntPtr.Zero, ptr;
        try
        {
            Check(MFCreateMemoryBuffer(size, out buffer));
            Check(Method<LockBuffer>(buffer, 3)(buffer, out ptr, IntPtr.Zero, IntPtr.Zero));
            try
            {
                Marshal.Copy(bytes, 0, ptr, size);
            }
            finally
            {
                Check(Method<Simple>(buffer, 4)(buffer));
            }
            Check(Method<SetLength>(buffer, 6)(buffer, size));
            Check(MFCreateSample(out sample));
            Check(Method<AddBuffer>(sample, 42)(sample, buffer));
            Check(Method<Timestamp>(sample, 36)(sample, start));
            Check(Method<Timestamp>(sample, 38)(sample, end - start));
            Check(Method<WriteSample>(writer, 6)(writer, index, sample));
        }
        finally
        {
            Release(sample);
            Release(buffer);
        }
    }

    // BT.601 limited-range luma and one averaged UV pair per 2x2 block.
    internal static void Nv12(Bitmap frame, byte[] output, byte[] rows)
    {
        int w = frame.Width, h = frame.Height, uv = w * h;
        var data = frame.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < h; y += 2)
            {
                for (int j = 0; j < 2; j++)
                    Marshal.Copy(IntPtr.Add(data.Scan0, (y + j) * data.Stride), rows, j * w * 4, w * 4);
                for (int x = 0; x < w; x += 2)
                {
                    int red = 0, green = 0, blue = 0;
                    for (int j = 0; j < 2; j++)
                        for (int i = 0; i < 2; i++)
                        {
                            int p = 4 * (j * w + x + i);
                            int b = rows[p], g = rows[p + 1], r = rows[p + 2];
                            output[(y + j) * w + x + i] = (byte)(16 + ((66 * r + 129 * g + 25 * b + 128) >> 8));
                            red += r;
                            green += g;
                            blue += b;
                        }
                    output[uv++] = (byte)(128 + ((-38 * red - 74 * green + 112 * blue + 512) >> 10));
                    output[uv++] = (byte)(128 + ((112 * red - 94 * green - 18 * blue + 512) >> 10));
                }
            }
        }
        finally
        {
            frame.UnlockBits(data);
        }
    }
    static void Encode(string path, Project project, Stream pcm, int first, int last, int zoom, bool pointer,
                       bool border, Action<int> progress, Func<bool> cancel)
    {
        int w = project.Width, h = project.Height, fps = project.Fps, rate = Movie.AudioRate;
        long audioEnd = pcm == null ? 0 : Movie.SeekPcm(pcm, 2 * ((long)first * rate / fps));
        IntPtr writer = IntPtr.Zero;
        try
        {
            Check(MFCreateSinkWriterFromURL(path, IntPtr.Zero, IntPtr.Zero, out writer));
            int video = Configure(writer, true, w, h, fps);
            int audio = pcm == null ? -1 : Configure(writer, false, w, h, fps);
            Check(Method<Simple>(writer, 5)(writer));
            var image = new byte[w * h * 3 / 2];
            var rows = new byte[w * 8];
            var sound = new byte[2 * (rate / fps + 1)];
            for (int i = 0; i < last - first; i++)
            {
                if (cancel())
                    throw new OperationCanceledException();
                using (var bitmap = project.Render(first + i, zoom, pointer, border)) Nv12(bitmap, image, rows);
                Write(writer, video, image, image.Length, Time(i, fps), Time(i + 1, fps));
                if (pcm != null)
                {
                    long start = (long)i * rate / fps, end = (long)(i + 1) * rate / fps;
                    int size = 2 * (int)(end - start), offset = 0;
                    while (offset < size && pcm.Position < audioEnd)
                    {
                        int n = pcm.Read(sound, offset, (int)Math.Min(size - offset, audioEnd - pcm.Position));
                        if (n == 0)
                            break;
                        offset += n;
                    }
                    Array.Clear(sound, offset, size - offset);
                    Write(writer, audio, sound, size, Time(start, rate), Time(end, rate));
                }
                if (i % fps == 0)
                    progress(i * 100 / (last - first));
            }
            if (cancel())
                throw new OperationCanceledException();
            Check(Method<Simple>(writer, 11)(writer)); // IMFSinkWriter::Finalize
        }
        finally
        {
            Release(writer);
        }
    }
    internal static void Export(Project project, string destination, int first, int last, int zoom, bool pointer,
                                bool border, Action<int> progress, Func<bool> cancel)
    {
        if (first < 0 || last <= first || last > project.Duration)
            throw new ArgumentException("Уточните начало и конец отрезка.");
        if ((project.Width % 2) != 0 || (project.Height % 2) != 0)
            throw new InvalidDataException("Для H.264 нужны чётные размеры кадра.");
        string part = destination + "." + Guid.NewGuid().ToString("N") + ".part.mp4";
        string wav = Path.ChangeExtension(project.Name, ".wav");
        try
        {
            Check(MFStartup(0x20070, 0));
            try
            {
                using (var pcm = File.Exists(wav) ? File.OpenRead(wav) : null)
                    Encode(part, project, pcm, first, last, zoom, pointer, border, progress, cancel);
            }
            finally
            {
                Check(MFShutdown());
            }
            if (cancel())
                throw new OperationCanceledException();
            File.Move(part, destination);
        }
        finally
        {
            if (File.Exists(part))
                File.Delete(part);
        }
    }
}
