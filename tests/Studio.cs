using System;
using System.IO;
using System.Drawing;
using System.Text;
static class StudioTests
{
    static void Check(bool success)
    {
        if (!success)
            throw new Exception("studio regression");
    }
    static void Main(string[] args)
    {
        string dir = Path.Combine(Path.GetTempPath(), "sTools-test-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "clip.strec"), avi = Path.Combine(dir, "video.avi");
        try
        {
            foreach (int fps in new[] { 15, 24, 30 })
                Check(Mp4.Time(14400L * fps, fps) == 144000000000L);
            using (var test = new Bitmap(4, 4)) using (var g = Graphics.FromImage(test))
            {
                var nv12 = new byte[24];
                g.Clear(Color.Red);
                Mp4.Nv12(test, nv12, new byte[32]);
                Check(nv12[0] > 74 && nv12[0] < 90 && nv12[16] < 128 && nv12[17] > 200);
                g.Clear(Color.Blue);
                Mp4.Nv12(test, nv12, new byte[32]);
                Check(nv12[0] < 60 && nv12[16] > 200 && nv12[17] < 128);
            }
            var detect = new CoverGesture();
            using (var img = new Bitmap(320, 180)) using (var g = Graphics.FromImage(img))
            {
                g.Clear(Color.Black);
                for (int i = 0; i < 15; i++)
                    Check(!detect.Covered(img));
                g.Clear(Color.White);
                for (int i = 0; i < 5; i++)
                    Check(!detect.Covered(img));
                g.Clear(Color.Black);
                for (int i = 0; i < 4; i++)
                    Check(!detect.Covered(img));
                Check(detect.Covered(img));
                using (var b = CoverGesture.Transform(img, true, 1, 125, true))
                    Check(b.Height == 320 && b.Width == 180);
            }
            using (var session = new Project(path, 320, 180, 15)) using (var frame = new Bitmap(320, 180)) using (
                var g = Graphics.FromImage(frame))
            {
                for (int i = 0; i < 45; i++)
                {
                    if (i == 17)
                        continue;
                    g.Clear(Color.SlateBlue);
                    g.FillRectangle(Brushes.Coral, i * 5, 60, 55, 55);
                    Check(session.Add(i, new Point(i * 5, 78), i < 10 ? -40 : 10, Project.Jpeg(frame)));
                }
            }
            using (var w = new BinaryWriter(File.Create(Path.ChangeExtension(path, ".wav"))))
            {
                int size = 44100 * 2 * 3;
                w.Write(Encoding.ASCII.GetBytes("RIFF"));
                w.Write(size + 36);
                w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                w.Write(16);
                w.Write((short)1);
                w.Write((short)1);
                w.Write(44100);
                w.Write(88200);
                w.Write((short)2);
                w.Write((short)16);
                w.Write(Encoding.ASCII.GetBytes("data"));
                w.Write(size);
                w.Write(new byte[size]);
            }
            using (var s = new Project(path))
            {
                Check(s.Count == 44 && s.Duration == 45 && s.Find(17).Index == 16);
                try
                {
                    s.Export(avi, 0, 45, 100, false, false,
                             i =>
                             {},
                             () => true);
                    throw new Exception("cancel");
                }
                catch (OperationCanceledException)
                {
                }
                Check(!File.Exists(avi) && Directory.GetFiles(dir, "*.part").Length == 0);
                s.Export(avi, 5, 35, 160, true, true,
                         i =>
                         {},
                         () => false);
                Check(new FileInfo(avi).Length > 1000);
                if (args.Length > 0)
                    File.Copy(avi, args[0], true);
            }
            Console.WriteLine("Studio test passed");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
