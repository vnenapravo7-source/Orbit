using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using System.Threading.Tasks;

// Local content only. Never unpack archives to disk or use metadata as file paths.
sealed class PetPack
{
    const int ManifestLimit = 65536, ImageLimit = 32 * 1024 * 1024;
    internal string Key, Name, FileName;
    internal bool First, Pointer = true, Plus;
    internal int Duration = 3000, Rows = 9;
    internal int Columns { get { return Rows == 1 ? 1 : Plus ? 24 : 8; } }

    static void Check(bool ok)
    {
        if (!ok) throw new InvalidDataException("Проверьте формат и размер пакета питомца.");
    }
    static void Regular(string path)
    {
        Check((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0);
    }
    static byte[] Limited(Stream source, int limit)
    {
        using (var output = new MemoryStream())
        {
            byte[] buffer = new byte[65536];
            int n;
            while ((n = source.Read(buffer, 0, buffer.Length)) != 0)
            {
                Check(output.Length + n <= limit);
                output.Write(buffer, 0, n);
            }
            return output.ToArray();
        }
    }
    static byte[] Read(string path, int limit)
    {
        Regular(path);
        using (var f = File.OpenRead(path))
        {
            Check(f.Length <= limit);
            return Limited(f, limit);
        }
    }
    internal static bool Safe(string entry)
    {
        return entry.Length > 0 && entry.Length <= 240 && entry.Split('/').All(p =>
            p.Length > 0 && p[0] != '-' && p[0] != ' ' && !p.EndsWith(".") && !p.EndsWith(" ") &&
            p.All(c => Char.IsLetterOrDigit(c) || "._- ()".Contains(c)));
    }
    static byte[] Tar(string archive, string member, int limit)
    {
        Check(Path.IsPathRooted(archive) && archive.IndexOf('"') < 0 && !archive.Any(Char.IsControl));
        if (member != null) Check(Safe(member) && new[] { "pet.json", "spritesheet.webp", "spritesheet.png" }.Contains(member.Split('/').Last()));
        string exe = Path.Combine(Environment.SystemDirectory, "tar.exe");
        if (!File.Exists(exe)) throw new IOException("Системный tar.exe недоступен. Выберите папку с pet.json.");
        string args = member == null ? "-tf \"" + archive + "\"" : "-xOf \"" + archive + "\" -- \"" + member + "\"";
        var info = new ProcessStartInfo(exe, args) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardInput = true
        };
        using (var child = Process.Start(info))
        {
            child.StandardInput.Close();
            try
            {
                var job = Task.Run(() => Limited(child.StandardOutput.BaseStream, limit));
                if (!job.Wait(20000) || !child.WaitForExit(2000)) throw new TimeoutException("Время чтения RAR истекло.");
                Check(child.ExitCode == 0);
                return job.Result;
            }
            finally
            {
                if (!child.HasExited) { child.Kill(); child.WaitForExit(1000); }
            }
        }
    }
    static PetPack Parse(byte[] manifest)
    {
        string json = new UTF8Encoding(false, true).GetString(manifest).TrimStart('\uFEFF');
        var map = new JavaScriptSerializer { RecursionLimit = 12, MaxJsonLength = ManifestLimit }
            .Deserialize<Dictionary<string, object>>(json);
        Check(map != null);
        Func<string, string> field = k => map.ContainsKey(k) ? Convert.ToString(map[k]) : "";
        var pet = new PetPack { Name = field("displayName"), FileName = field("spritesheetPath") };
        if (pet.Name == "") pet.Name = field("id");
        Check(!String.IsNullOrWhiteSpace(pet.Name) && pet.Name.Length <= 100 && !pet.Name.Any(Char.IsControl));
        string version = field("spriteVersion");
        if (version == "" && field("spriteVersionNumber") != "") version = "v" + field("spriteVersionNumber");
        Check(version == "" || version == "v1" || version == "v2" || version == "v2-plus" || version == "single");
        if (version == "single") pet.Rows = 1;
        pet.Plus = version == "v2-plus";
        if (pet.Plus || version == "v2") pet.Rows = 11;
        if (pet.FileName == "") pet.FileName = pet.Plus ? "spritesheet.webp" : "spritesheet.png";
        Check(pet.FileName == (pet.Plus ? "spritesheet.webp" : "spritesheet.png"));
        pet.Pointer = !map.ContainsKey("pointerAnimations") || Object.Equals(map["pointerAnimations"], true);
        pet.First = map.ContainsKey("defaultOnFirstLaunch") && Object.Equals(map["defaultOnFirstLaunch"], true);
        int ms;
        if (Int32.TryParse(field("animationDurationMs"), out ms) && ms >= 400 && ms <= 10000) pet.Duration = ms;
        return pet;
    }
    void Validate(byte[] data)
    {
        Check(data.Length >= 30 && data.Length <= ImageLimit);
        if (Plus)
        {
            Check(Encoding.ASCII.GetString(data, 0, 4) == "RIFF" && BitConverter.ToUInt32(data, 4) == data.Length - 8 &&
                  Encoding.ASCII.GetString(data, 8, 4) == "WEBP");
        }
        else
        {
            Check(data.Take(8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) &&
                Encoding.ASCII.GetString(data, 12, 4) == "IHDR" &&
                System.Net.IPAddress.NetworkToHostOrder(BitConverter.ToInt32(data, 16)) == Columns * 192 &&
                System.Net.IPAddress.NetworkToHostOrder(BitConverter.ToInt32(data, 20)) == Rows * 208);
        }
    }
    internal byte[] ImageBytes(string library)
    {
        string dir = Path.Combine(library, Key);
        Regular(dir);
        var bytes = Read(Path.Combine(dir, FileName), ImageLimit);
        Validate(bytes);
        return bytes;
    }
    static IEnumerable<string> Folders(string root)
    {
        var pending = new Queue<KeyValuePair<string, int>>();
        pending.Enqueue(new KeyValuePair<string, int>(root, 0));
        int count = 0;
        while (pending.Count > 0)
        {
            var item = pending.Dequeue();
            Regular(item.Key);
            if (File.Exists(Path.Combine(item.Key, "pet.json"))) { yield return item.Key; continue; }
            if (item.Value >= 6) continue;
            foreach (var sub in Directory.EnumerateDirectories(item.Key))
            {
                Check(++count <= 1024);
                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0)
                    pending.Enqueue(new KeyValuePair<string, int>(sub, item.Value + 1));
            }
        }
    }
    internal static List<string> Entries(string listing)
    {
        var entries = listing.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(s => Safe(s) && s.Split('/').Last() == "pet.json").ToList();
        Check(entries.Count <= 32 && entries.Distinct(StringComparer.OrdinalIgnoreCase).Count() == entries.Count);
        return entries;
    }
    internal static List<PetPack> Import(string source, string library)
    {
        bool png = !Directory.Exists(source) && String.Equals(Path.GetExtension(source), ".png", StringComparison.OrdinalIgnoreCase);
        bool rar = !Directory.Exists(source) && !png;
        List<string> paths;
        if (png) paths = new List<string> { source };
        else if (rar)
        {
            Regular(source);
            Check(new FileInfo(source).Length <= 256 * 1024 * 1024 && Path.GetExtension(source).ToLowerInvariant() == ".rar");
            paths = Entries(Encoding.UTF8.GetString(Tar(source, null, 1024 * 1024)));
        }
        else paths = Folders(source).Take(33).ToList();
        if (paths.Count == 0) throw new IOException("Нет доступных pet.json. Если tar не поддерживает архив, выберите папку.");
        Check(paths.Count <= 32);
        var pets = new List<PetPack>();
        long total = 0;
        foreach (string path in paths)
        {
            string prefix = rar ? path.Substring(0, path.Length - "pet.json".Length) : path + Path.DirectorySeparatorChar;
            Func<string, int, byte[]> get = (name, limit) => rar ? Tar(source, prefix + name, limit) : Read(prefix + name, limit);
            byte[] manifest, data;
            if (png)
            {
                data = Read(path, ImageLimit);
                Check(data.Length >= 30 && data.Take(8).SequenceEqual(new byte[] { 137,80,78,71,13,10,26,10 }));
                int w = System.Net.IPAddress.NetworkToHostOrder(BitConverter.ToInt32(data,16));
                int h = System.Net.IPAddress.NetworkToHostOrder(BitConverter.ToInt32(data,20));
                Check(w > 0 && h > 0 && w <= 4096 && h <= 4096);
                string version = w == 1536 && h == 1872 ? "v1" : w == 1536 && h == 2288 ? "v2" : "single";
                if (version == "single")
                {
                    using (var stream = new MemoryStream(data))
                    using (var image = Image.FromStream(stream, false, true))
                    using (var canvas = new Bitmap(192,208))
                    using (var output = new MemoryStream())
                    {
                        using (var g = Graphics.FromImage(canvas))
                        {
                            float scale = Math.Min(192f / w, 208f / h);
                            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                            g.DrawImage(image, (192-w*scale)/2, (208-h*scale)/2, w*scale, h*scale);
                        }
                        canvas.Save(output, ImageFormat.Png);
                        data = output.ToArray();
                    }
                }
                manifest = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(new {
                    displayName = Path.GetFileNameWithoutExtension(path), spriteVersion = version,
                    spritesheetPath = "spritesheet.png", pointerAnimations = false }));
            }
            else
            {
                manifest = get("pet.json", ManifestLimit);
                data = get(Parse(manifest).FileName, ImageLimit);
            }
            PetPack pet = Parse(manifest);
            pet.Validate(data);
            total += data.Length;
            Check(total <= 192 * 1024 * 1024);
            using (var hash = SHA256.Create())
            {
                hash.TransformBlock(manifest, 0, manifest.Length, manifest, 0);
                hash.TransformBlock(data, 0, data.Length, data, 0);
                hash.TransformFinalBlock(new byte[0], 0, 0);
                pet.Key = BitConverter.ToString(hash.Hash).Replace("-", "");
            }
            string destination = Path.Combine(library, pet.Key);
            if (!Directory.Exists(destination))
            {
                string temporary = Path.Combine(library, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(temporary);
                try
                {
                    File.WriteAllBytes(Path.Combine(temporary, "pet.json"), manifest);
                    File.WriteAllBytes(Path.Combine(temporary, pet.FileName), data);
                    Directory.Move(temporary, destination);
                }
                finally { if (Directory.Exists(temporary)) Directory.Delete(temporary, true); }
            }
            pets.Add(pet);
        }
        return pets;
    }
    internal static List<PetPack> List(string library)
    {
        var result = new List<PetPack>();
        foreach (string dir in Directory.EnumerateDirectories(library))
        {
            string key = Path.GetFileName(dir);
            if (key.Length != 64 || !key.All(Uri.IsHexDigit)) continue;
            Regular(dir);
            var pet = Parse(Read(Path.Combine(dir, "pet.json"), ManifestLimit));
            pet.Key = key;
            result.Add(pet);
        }
        return result.OrderBy(p => p.Name).ToList();
    }
#if PET_TEST
    static void Main(string[] args)
    {
        if (Safe("../pet.json") || Safe("C:/pet.json") || Safe("a/*/pet.json") || Safe("-x/pet.json") ||
            Safe("a\\pet.json") || Safe("/pet.json")) throw new Exception("Path validation");
        var packs = Folders(args[0]).Select(dir => {
            var p = Parse(Read(Path.Combine(dir, "pet.json"), ManifestLimit));
            p.Validate(Read(Path.Combine(dir, p.FileName), ImageLimit));
            return p;
        }).ToList();
        if (packs.Count != 11 || packs.Count(p => p.Plus) != 10 || packs.Count(p => p.First) != 1 ||
            packs.Count(p => !p.Pointer) != 4 || packs.Any(p => p.Rows != 11)) throw new Exception("Manifest mismatch");
        if (Entries(File.ReadAllText(args[1])).Count != 6 || Entries(File.ReadAllText(args[2])).Count != 5)
            throw new Exception("Archive manifest count");
        var sample = Folders(args[0]).First(d => File.Exists(Path.Combine(d, "spritesheet.png")));
        string library = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(library);
        try
        {
            string imagePath = Path.Combine(library, "fixture.png");
            using (var fixture = new Bitmap(90,60)) fixture.Save(imagePath, ImageFormat.Png);
            var custom = Import(imagePath, library).Single();
            if (custom.Columns != 1 || custom.Rows != 1) throw new Exception("Single image import");
            var a = Import(sample, library).Single();
            var b = Import(sample, library).Single();
            if (a.Key != b.Key || List(library).Count != 2) throw new Exception("Duplicate package");
            using (var stream = new MemoryStream(a.ImageBytes(library)))
            using (var image = Image.FromStream(stream, false, true))
                if (image.Width != 1536 || image.Height != 2288) throw new Exception("PNG dimensions");
        }
        finally { Directory.Delete(library, true); }
        Console.WriteLine("11 package descriptors, archive filters, PNG import and deduplication OK");
    }
#endif
}

// No session contents cross the SQLite boundary. A missing or newer schema
// produces "unavailable", and the normal animation remains active.
static class CodexActivity
{
#if ACTIVITY_TEST
    const string Library = "libsqlite3.so.0";
#else
    const string Library = "winsqlite3.dll";
#endif
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_open_v2(byte[] path, out IntPtr db, int flags, IntPtr vfs);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_close(IntPtr db);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_exec(IntPtr db, byte[] sql, IntPtr callback, IntPtr user, IntPtr err);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int count, out IntPtr statement, IntPtr tail);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_finalize(IntPtr statement);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_step(IntPtr statement);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_column_int(IntPtr statement, int column);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int Interrupt(IntPtr user);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern void sqlite3_progress_handler(IntPtr db, int steps, Interrupt progress, IntPtr user);

    // Split rollouts can have a separate history UUID after the desktop thread ID.
    const string Query = @"WITH recent AS (
        SELECT t.id, t.updated_at,
          CASE WHEN substr(t.rollout_path,-80,1) = '-' AND substr(t.rollout_path,-79,36) = t.id
            AND substr(t.rollout_path,-43,1) = '_' AND substr(t.rollout_path,-6) = '.jsonl'
            THEN substr(t.rollout_path,-42,36) ELSE t.id END AS history_id
        FROM main.threads AS t
        WHERE t.archived = 0 AND t.updated_at > strftime('%s','now') - 604800
          AND t.originator IN ('Codex Desktop','codex_work_desktop')
          AND t.source IN ('vscode','{""custom"":""chatgpt""}')
          AND (t.thread_source IS NULL OR t.thread_source = 'user')
          AND t.attached_thread_parent_id IS NULL
    ), activity AS (
        SELECT recent.updated_at, CASE
          WHEN u.status = 'inProgress' AND recent.updated_at > strftime('%s','now') - 86400 THEN 7
          WHEN u.status = 'failed' AND r.first_unread_turn IS NOT NULL
            AND recent.updated_at > strftime('%s','now') - 3600 THEN 5
          WHEN u.status = 'completed' AND r.first_unread_turn IS NOT NULL THEN 8 ELSE 0 END AS animation
        FROM recent LEFT JOIN main.thread_read_receipts AS r ON r.thread_id = recent.id
        JOIN history.thread_turns AS u ON u.rowid = (
            SELECT x.rowid FROM history.thread_turns AS x WHERE x.thread_id = recent.history_id
            ORDER BY x.rollout_ordinal DESC LIMIT 1)
    ) SELECT animation FROM activity WHERE animation != 0 ORDER BY updated_at DESC LIMIT 1";

    static byte[] Utf8(string value) { return Encoding.UTF8.GetBytes(value + "\0"); }
    static int Read(string home)
    {
        if (!Path.IsPathRooted(home) || home.StartsWith(@"\\") || home.StartsWith("//")) return -1;
        string folder = Path.GetFullPath(home);
        if (Environment.OSVersion.Platform == PlatformID.Win32NT &&
            new DriveInfo(Path.GetPathRoot(folder)).DriveType != DriveType.Fixed) return -1;
        if (!Directory.Exists(folder)) return -1;
        for (var dir = new DirectoryInfo(folder); dir != null; dir = dir.Parent)
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) return -1;
        string state = Path.Combine(folder, "state_5.sqlite");
        string history = Path.Combine(folder, "thread_history_1.sqlite");
        foreach (var file in new[] { state, history })
            if (!File.Exists(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) return -1;
        IntPtr db = IntPtr.Zero, stmt = IntPtr.Zero;
        var clock = Stopwatch.StartNew();
        Interrupt guard = delegate { return clock.ElapsedMilliseconds > 200 ? 1 : 0; };
        try
        {
            // SQLITE_OPEN_READONLY | SQLITE_OPEN_URI. No CREATE, busy retry, or writes.
            if (sqlite3_open_v2(Utf8(state), out db, 0x41, IntPtr.Zero) != 0) return -1;
            sqlite3_progress_handler(db, 1000, guard, IntPtr.Zero);
            string uri = new Uri(history).AbsoluteUri.Replace("'", "''");
            string setup = "PRAGMA trusted_schema=OFF; PRAGMA temp_store=MEMORY; PRAGMA query_only=ON; " +
                "ATTACH DATABASE '" + uri + "?mode=ro' AS history;";
            if (sqlite3_exec(db, Utf8(setup), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) != 0 ||
                sqlite3_prepare_v2(db, Utf8(Query), -1, out stmt, IntPtr.Zero) != 0) return -1;
            int result = sqlite3_step(stmt);
            return result == 100 ? sqlite3_column_int(stmt, 0) : result == 101 ? 0 : -1;
        }
        finally
        {
            if (stmt != IntPtr.Zero) sqlite3_finalize(stmt);
            if (db != IntPtr.Zero) sqlite3_close(db);
            GC.KeepAlive(guard);
        }
    }
    internal static int Current()
    {
        string home = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (String.IsNullOrWhiteSpace(home))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        return Read(home);
    }
#if ACTIVITY_TEST
    static void Main(string[] args)
    {
        int result = Read(args[0]);
        if (result != Int32.Parse(args[1])) throw new Exception("Unexpected animation " + result);
        Console.WriteLine("Activity " + result + " OK");
    }
#endif
}

// Original lightweight cursor companions. These shapes need no external assets.
static class Companion
{
    internal static Point Target(Point p, Rectangle bounds, Size size)
    {
        int x = p.X + 26 + size.Width > bounds.Right ? p.X - size.Width - 26 : p.X + 26;
        int y = p.Y + 18 + size.Height > bounds.Bottom ? p.Y - size.Height - 18 : p.Y + 18;
        return new Point(Math.Max(bounds.Left, Math.Min(bounds.Right - size.Width, x)),
            Math.Max(bounds.Top, Math.Min(bounds.Bottom - size.Height, y)));
    }
    internal static void Draw(Graphics g, int animal, int row, long time, int color)
    {
        float phase = (float)Math.Sin(time * Math.PI / 280);
        bool moving = row == 1 || row == 2;
        float leap = row == 4 ? (float)Math.Max(0, 1 - Math.Pow((time - 300) / 300.0, 2)) * 12 : 0;
        var state = g.Save();
        g.TranslateTransform(48, 57 - leap + (moving ? Math.Abs(phase) * 3 : 0));
        if (row == 2) g.ScaleTransform(-1,1);
        g.RotateTransform(row == 3 ? phase * 7 : row == 5 ? -10 : 0);
        Color tint = color != 0 ? Color.FromArgb(255, Color.FromArgb(color)) :
            animal == 1 ? Color.FromArgb(219, 101, 44) : animal == 2 ? Color.FromArgb(218, 198, 208) : Color.FromArgb(245, 163, 76);
        using (var fur = new SolidBrush(tint))
        using (var tail = new Pen(tint, 9))
        using (var mouth = new Pen(Color.FromArgb(62, 41, 46), 1.8f))
        {
            tail.EndCap = System.Drawing.Drawing2D.LineCap.Round;
            if (animal != 2) g.DrawBezier(tail, -15, 20, -32, 27, -42, 16, -39, phase * 6 + 4);
            g.FillEllipse(fur, -22, -5, 44, 37);
            g.FillEllipse(Brushes.FloralWhite, -12, 3, 24, 24);
            for (int side = -1; side <= 1; side += 2)
            {
                float lift = moving ? side * phase * 4 : row == 3 && side == 1 ? -14 + phase * 6 : 0;
                g.FillEllipse(fur, side * 16 - 6, 20 + lift, 13, 13);
                if (animal == 2)
                {
                    g.FillEllipse(fur, side * 14 - 7, -47, 14, 33);
                    g.FillEllipse(Brushes.MistyRose, side * 14 - 3, -43, 6, 20);
                }
                else
                {
                    int top = animal == 1 ? -42 : -35;
                    g.FillPolygon(fur, new[] { new Point(side * 28, top), new Point(side * 28, -8), new Point(side * 5, -17) });
                    g.FillPolygon(Brushes.MistyRose, new[] { new Point(side * 25, top + 7), new Point(side * 24, -16), new Point(side * 15, -20) });
                }
            }
            g.FillEllipse(fur,-30,-24,60,42);
            if (animal == 1) g.FillEllipse(Brushes.FloralWhite,-19,-2,38,19);
            for (int side = -1; side <= 1; side += 2)
            {
                float x = side * 13 + (moving ? 2 : 0);
                if (time % 4300 > 4130 || row == 5) g.DrawLine(mouth,x-3,-5,x+3,-5);
                else
                {
                    g.FillEllipse(Brushes.Black,x-3,-10,6,9);
                    g.FillEllipse(Brushes.White,x-2,-9,2,2);
                }
                g.DrawArc(mouth, side == 1 ? 0 : -7, 0,7,6,0,180);
            }
            g.FillEllipse(Brushes.Maroon,-2,-1,4,3);
        }
        g.Restore(state);
    }
    internal static void Toy(Graphics g, int toy, long time)
    {
        float wave = (float)Math.Sin(time * Math.PI / 860);
        float x = 48 + wave * 28;
        float y = 93 - Math.Abs((float)Math.Sin(time * Math.PI / 520)) * 8;
        var state = g.Save();
        g.TranslateTransform(x,y);
        using (var detail = new Pen(Color.FromArgb(249,202,183), 1.3f))
        {
            switch (toy)
            {
                case 1:
                    g.RotateTransform(wave * 100);
                    g.FillEllipse(Brushes.Crimson,-8,-8,16,16);
                    for (int i = -7; i <= 1; i += 4) g.DrawArc(detail,i,-7,8,14,-90,165);
                    break;
                case 2:
                    g.DrawBezier(detail,-7,0,-13,-5,-16,3,-19,-3);
                    g.FillEllipse(Brushes.SlateGray,-9,-5,18,10);
                    g.FillEllipse(Brushes.LightPink,0,-8,6,6);
                    g.FillEllipse(Brushes.Black,5,-2,2,2);
                    break;
                case 3:
                    g.RotateTransform(wave * 25);
                    g.FillEllipse(Brushes.Turquoise,-4,-17,8,18);
                    g.DrawLine(detail,0,-14,0,6);
                    break;
                case 4:
                    g.FillPolygon(Brushes.Coral,new[] { new Point(-12,-6), new Point(-4,0), new Point(-12,6) });
                    g.FillEllipse(Brushes.Coral,-7,-6,16,12);
                    g.FillEllipse(Brushes.Black,4,-2,2,2);
                    break;
            }
        }
        g.Restore(state);
    }
#if CURSOR_TEST
    static void Main()
    {
        var area = new Rectangle(-1920,0,1920,1080);
        var size = new Size(144,156);
        foreach (var p in new[] { new Point(-1,1079),new Point(-1920,0), new Point(-900,500) })
        {
            var box = new Rectangle(Target(p,area,size),size);
            if (!area.Contains(box) || box.Contains(p)) throw new Exception("Mouse obstruction");
        }
        using (var image = new Bitmap(96,104))
        using (var g = Graphics.FromImage(image))
        {
            for (int i = 0; i < 3; i++)
            for (int row = 0; row <= 5; row++)
            {
                g.Clear(Color.Transparent);
                Draw(g,i,row,260,0);
                Toy(g,row % 4 + 1,70);
                if (image.GetPixel(48,54).A == 0) throw new Exception("No body");
            }
        }
        Console.WriteLine("Cursor positions and synthetic companion poses OK");
    }
#endif
}

class Tool : Orbit
{
    public sealed class Options
    {
        public string Selected;
        public bool Follow, Paused, Hidden, Codex;
        public int Width = 144, X, Y, Animal, Fur, Toy;
    }
    readonly string library = Path.Combine(Root, "pets");
    readonly string config = Path.Combine(Root, "pets-settings.json");
    readonly ContextMenuStrip menu = new ContextMenuStrip();
    readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 16384, RecursionLimit = 8 };
    readonly Stopwatch clock = new Stopwatch();
    readonly string[] states = { "Покой", "Бег вправо", "Бег влево", "Приветствие", "Прыжок",
        "Ошибка", "Ожидание", "Работа", "Проверка" };
    static readonly int[] frames = { 6, 8, 8, 4, 5, 8, 6, 6, 6 };
    static readonly int[] delay = { 0, 120, 120, 140, 140, 140, 150, 120, 150 };
    static readonly int[] lastDelay = { 0, 220, 220, 280, 280, 240, 260, 220, 280 };
    static readonly int[] idle = { 1680, 660, 660, 840, 840, 1920 };
    List<PetPack> pets = new List<PetPack>();
    Options options;
    Bitmap sheet;
    PetPack pet;
    int action, previous = -1;
    long started, lookUntil, lastInput;
    bool pressed;
    int toy;
    bool busy, dragging, closing, polling;
    int activity, generation;
    Point drag, pointer;
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get { var p = base.CreateParams; p.ExStyle |= 0x80000 | 0x08000000; return p; }
    }

    protected override void StartModule()
    {
        Text = "Codex Pets · sTools";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        var area = Screen.PrimaryScreen.WorkingArea;
        options = new Options { X = area.Right - 180, Y = area.Bottom - 200 };
        Directory.CreateDirectory(library);
        if ((File.GetAttributes(library) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Для библиотеки питомцев нужна обычная локальная папка.");
        try
        {
            if (File.Exists(config) && new FileInfo(config).Length <= 16384)
                options = json.Deserialize<Options>(File.ReadAllText(config)) ?? options;
            pets = PetPack.List(library);
        }
        catch (Exception e) { Warn(e.Message); }
        Location = new Point(options.X, options.Y);
        Apply();
        Hotkey(Keys.P, delegate {
            if (!Visible) { options.Hidden = false; Show(); }
            else options.Follow = !options.Follow;
            Apply();
            Save();
        });
        MouseDown += (s, e) => {
            if (e.Button == MouseButtons.Left) { drag = e.Location; dragging = true; Capture = true; }
        };
        MouseMove += (s, e) => {
            if (dragging && e.Button == MouseButtons.Left)
            {
                options.Follow = false;
                Location = new Point(Left + e.X - drag.X, Top + e.Y - drag.Y);
            }
        };
        MouseCaptureChanged += delegate { if (!Capture) dragging = false; };
        MouseUp += (s, e) => {
            dragging = Capture = false;
            if (e.Button == MouseButtons.Right) Open();
            else { Clamp(); Save(); }
        };
        MouseDoubleClick += (s, e) => { if (e.Button == MouseButtons.Left) Play(3); };
        MouseWheel += (s, e) => { options.Width += Math.Sign(e.Delta) * 24; Apply(); Save(); };
        if (!options.Hidden) Show();
        Every(32, Tick);
        Every(3000, PollActivity);
        if (options.Selected == "builtin") return;
        var selected = pets.FirstOrDefault(p => p.Key == options.Selected) ??
            pets.FirstOrDefault(p => p.First) ?? pets.FirstOrDefault();
        if (selected != null) Choose(selected, null);
    }
    async void PollActivity()
    {
        if (closing || polling || !options.Codex || options.Paused || options.Hidden || pet == null) return;
        polling = true;
        int epoch = generation;
        int next;
        try { next = await Task.Run((Func<int>)CodexActivity.Current); }
        catch (Exception e)
        {
            if (!(e is IOException || e is UnauthorizedAccessException || e is DllNotFoundException ||
                e is EntryPointNotFoundException || e is BadImageFormatException || e is ArgumentException ||
                e is NotSupportedException || e is UriFormatException || e is System.Security.SecurityException))
                throw;
            next = -1;
        }
        finally { polling = false; }
        if (closing || generation != epoch || !options.Codex || options.Paused || options.Hidden) return;
        if (activity != next)
        {
            activity = next;
            if (action == 0) Play(0);
        }
    }
    void ToggleActivity()
    {
        if (!options.Codex && MessageBox.Show("Читать локальные статусы Codex Desktop для анимации? " +
            "Модуль проверяет две базы SQLite каждые 3 секунды. Сообщения и заголовки не запрашиваются.",
            "Codex Pets · доступ к статусам Codex", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        options.Codex = !options.Codex;
        generation++;
        activity = 0;
        Save();
        PollActivity();
    }
    void Save()
    {
        if (closing) return;
        options.X = Left;
        options.Y = Top;
        try { File.WriteAllText(config, json.Serialize(options)); }
        catch (IOException e) { Warn(e.Message); }
        catch (UnauthorizedAccessException e) { Warn(e.Message); }
    }
    void Clamp()
    {
        var area = Screen.FromRectangle(Bounds).WorkingArea;
        Location = new Point(Math.Max(area.Left, Math.Min(area.Right - Width, Left)),
            Math.Max(area.Top, Math.Min(area.Bottom - Height, Top)));
    }
    void Apply()
    {
        int width = options.Width = Math.Max(72, Math.Min(480, options.Width));
        ClientSize = new Size(width, width * 13 / 12);
        Clamp();
        if (options.Paused || options.Hidden) clock.Stop(); else clock.Start();
        previous = -1;
        Tick();
    }
    void Play(int row)
    {
        action = row;
        started = clock.ElapsedMilliseconds;
        lookUntil = 0;
        previous = -1;
    }
    static void Add(ToolStripItemCollection items, string label, Action task, bool check = false)
    {
        var entry = new ToolStripMenuItem(label.Replace("&", "&&")) { Checked = check };
        entry.Click += delegate {
            try { task(); }
            catch (Exception e) { Warn(e.Message); }
        };
        items.Add(entry);
    }
    protected override void Open()
    {
        if (options.Hidden) { options.Hidden = false; Show(); Apply(); Save(); }
        if (menu.Visible) return;
        while (menu.Items.Count > 0) menu.Items[0].Dispose();
        if (busy) menu.Items.Add(new ToolStripMenuItem("Чтение пакета…") { Enabled = false });
        else
        {
            var companions = new ToolStripMenuItem("Спутник курсора");
            string[] animals = { "Кот", "Лиса", "Кролик" };
            for (int i = 0; i < animals.Length; i++)
            {
                int index = i;
                Add(companions.DropDownItems, animals[i], delegate {
                    if (sheet != null) sheet.Dispose();
                    sheet = null;
                    pet = null;
                    options.Selected = "builtin";
                    options.Animal = index;
                    options.Follow = true;
                    options.Paused = false;
                    options.Fur = 0;
                    Play(3); Apply(); Save();
                }, pet == null && options.Animal == i);
            }
            if (pet == null) Add(companions.DropDownItems, "Цвет шерсти…", delegate {
                using (var picker = new ColorDialog { FullOpen = true })
                    if (picker.ShowDialog() == DialogResult.OK) { options.Fur = picker.Color.ToArgb(); Apply(); Save(); }
            });
            menu.Items.Add(companions);
            Add(menu.Items, "Импорт папки…", delegate {
                using (var d = new FolderBrowserDialog { Description = "Папка с pet.json или коллекцией питомцев", ShowNewFolderButton = false })
                    if (d.ShowDialog() == DialogResult.OK) Choose(null, d.SelectedPath);
            });
            Add(menu.Items, "Свой PNG…", delegate {
                using (var d = new OpenFileDialog { Filter = "PNG|*.png", RestoreDirectory = true })
                    if (d.ShowDialog() == DialogResult.OK) Choose(null, d.FileName);
            });
            Add(menu.Items, "Импорт RAR…", delegate {
                using (var d = new OpenFileDialog { Filter = "Архив питомцев|*.rar", RestoreDirectory = true })
                    if (d.ShowDialog() == DialogResult.OK) Choose(null, d.FileName);
            });
            if (pets.Count > 0)
            {
                var choose = new ToolStripMenuItem("Codex Pets · " + pets.Count);
                foreach (var p in pets)
                    Add(choose.DropDownItems, p.Name, () => Choose(p, null), p.Key == options.Selected);
                menu.Items.Add(choose);
            }
        }
        if (pet != null && pet.Rows > 1)
        {
            var actions = new ToolStripMenuItem("Анимации");
            for (int i = 0; i < states.Length; i++)
            {
                int row = i;
                Add(actions.DropDownItems, states[i], delegate { options.Paused = false; Play(row); Apply(); Save(); });
            }
            menu.Items.Add(actions);
            string label = !options.Codex ? "Реакции на Codex…" : activity < 0 ? "Codex · статусы недоступны" :
                "Codex · " + states[activity];
            Add(menu.Items, label, ToggleActivity, options.Codex);
        }
        else if (options.Codex) Add(menu.Items, "Отключить реакции на Codex", ToggleActivity);
        var scale = new ToolStripMenuItem("Масштаб");
        foreach (int width in new[] { 72, 96, 144, 192, 240, 288, 384, 480 })
            Add(scale.DropDownItems, width + " пикс.", delegate { options.Width = width; Apply(); Save(); }, options.Width == width);
        menu.Items.Add(scale);
        var toys = new ToolStripMenuItem("Игрушка при простое");
        string[] labels = { "Без игрушки", "Клубок", "Мышь", "Перо", "Рыбка", "Сюрприз" };
        for (int i = 0; i < labels.Length; i++)
        {
            int value = i;
            Add(toys.DropDownItems, labels[i], delegate { options.Toy = value; Apply(); Save(); }, options.Toy == i);
        }
        menu.Items.Add(toys);
        Add(menu.Items, "Следовать за мышью · " + HotkeyLabel(Keys.P), delegate { options.Follow = !options.Follow; Save(); }, options.Follow);
        Add(menu.Items, options.Paused ? "Продолжить" : "Пауза", delegate { options.Paused = !options.Paused; Apply(); Save(); });
        Add(menu.Items, "Скрыть", delegate { options.Hidden = true; Hide(); Apply(); Save(); });
        menu.Show(Cursor.Position);
    }
    Bitmap Decode(PetPack next)
    {
        var bytes = next.ImageBytes(library);
        Bitmap bitmap;
        if (next.Plus) bitmap = DecodeWebP(bytes);
        else
        {
            using (var input = new MemoryStream(bytes))
            using (var source = Image.FromStream(input, false, true)) bitmap = new Bitmap(source);
        }
        if (bitmap.Width != next.Columns * 192 || bitmap.Height != next.Rows * 208)
        {
            bitmap.Dispose();
            throw new InvalidDataException("Сетка изображения не соответствует версии питомца.");
        }
        return bitmap;
    }
    async void Choose(PetPack next, string source)
    {
        if (busy) return;
        busy = true;
        try
        {
            if (source != null)
            {
                var added = await Task.Run(() => PetPack.Import(source, library));
                if (closing) return;
                pets = PetPack.List(library);
                next = added.FirstOrDefault(p => p.First) ?? added.First();
            }
            var bitmap = await Task.Run(() => Decode(next));
            if (closing) { bitmap.Dispose(); return; }
            if (sheet != null) sheet.Dispose();
            sheet = bitmap;
            pet = next;
            PollActivity();
            options.Selected = pet.Key;
            Play(0);
            Apply();
            Save();
        }
        catch (Exception e) { if (!closing) Warn(e.GetBaseException().Message); }
        finally { busy = false; }
    }

    static int Legacy(int row, long time)
    {
        if (row == 0)
        {
            time %= idle.Sum();
            for (int i = 0; i < idle.Length; i++)
            {
                if (time < idle[i]) return i;
                time -= idle[i];
            }
            return 0;
        }
        int cycle = (frames[row] - 1) * delay[row] + lastDelay[row];
        return Math.Min(frames[row] - 1, (int)(time % cycle) / delay[row]);
    }
    void Tick()
    {
        if (options.Hidden || (options.Paused && previous >= 0)) return;
        long now = clock.ElapsedMilliseconds;
        var mouse = Cursor.Position;
        if (mouse != pointer && !options.Paused) { pointer = mouse; lookUntil = now + 800; lastInput = now; }
        int run = 0;
        if (options.Follow && !dragging && !options.Paused && !menu.Visible)
        {
            var a = Screen.FromPoint(mouse).WorkingArea;
            var target = Companion.Target(mouse, a, Size);
            if (Math.Abs(target.X - Left) > 5) run = target.X > Left ? 1 : 2;
            if (Location != target) Location = new Point(Left + Step(target.X - Left), Top + Step(target.Y - Top));
            bool click = Down(Keys.LButton) || Down(Keys.RButton);
            if (click && !pressed && (pet == null || pet.Pointer) && activity <= 0) Play(4);
            if (click) lastInput = now;
            pressed = click;
        }
        int row = action, col = 0;
        if (pet != null && pet.Rows == 1) row = 0;
        else if (pet != null)
        {
            long t = now - started;
            if (row != 0 && t >= (pet.Plus ? pet.Duration : 3 * ((frames[row] - 1) * delay[row] + lastDelay[row])))
            {
                Play(0);
                row = 0;
                t = 0;
            }
            if (row == 0 && run != 0) row = run;
            if (row == 0 && activity > 0) row = activity;
            int dx = mouse.X - Left - Width / 2, dy = mouse.Y - Top - Height / 2;
            if (row == 0 && pet.Rows == 11 && pet.Pointer && now < lookUntil && Math.Abs(dx) + Math.Abs(dy) > 1)
            {
                int n = pet.Columns * 2;
                int index = ((int)Math.Round(Math.Atan2(dx, -dy) * n / (2 * Math.PI)) + n) % n;
                row = 9 + index / pet.Columns;
                col = index % pet.Columns;
            }
            else col = pet.Plus ? (int)((t % pet.Duration) * 24 / pet.Duration) : Legacy(row, t);
        }
        else
        {
            if (row != 0 && now - started >= 750) { Play(0); row = 0; }
            if (row == 0) row = run;
        }
        toy = options.Follow && row == 0 && now - lastInput >= 4500 ?
            (options.Toy == 5 ? 1 + (int)(now / 7500 % 4) : options.Toy) : 0;
        int key = row * 24 + col;
        if (toy != 0 || (pet == null && row != 0)) key += 512 + (int)(now / 50 % 512) * 256;
        else if (pet == null && (now - started) % 4300 > 4130) key += 256;
        if (previous != key)
        {
            DrawFrame(col, row);
            previous = key;
        }
    }
    static int Step(int delta)
    {
        return Math.Abs(delta) < 4 ? delta : delta / 4;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct Blend { public byte Op, Flags, Alpha, Format; }
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UpdateLayeredWindow(IntPtr window, IntPtr dst, ref Point location, ref Size size, IntPtr dc,
        ref Point source, int color, ref Blend blend, int flags);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);

    void DrawFrame(int column, int row)
    {
        using (var canvas = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb))
        {
            using (var g = Graphics.FromImage(canvas))
            {
                if (sheet == null)
                {
                    g.ScaleTransform(Width / 96f, Height / 104f);
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    Companion.Draw(g, options.Animal, row, clock.ElapsedMilliseconds - started, options.Fur);
                }
                else
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    using (var frame = sheet.Clone(new Rectangle(column * 192, row * 208, 192, 208), PixelFormat.Format32bppArgb))
                        g.DrawImage(frame, new Rectangle(0, 0, Width, Height));
                }
                if (toy != 0)
                {
                    g.ResetTransform();
                    g.ScaleTransform(Width / 96f, Height / 104f);
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    Companion.Toy(g, toy, clock.ElapsedMilliseconds);
                }
            }
            IntPtr bitmap = canvas.GetHbitmap(Color.FromArgb(0)), dc = CreateCompatibleDC(IntPtr.Zero);
            IntPtr old = SelectObject(dc, bitmap);
            try
            {
                var pos = Location;
                var size = Size;
                var source = Point.Empty;
                var blend = new Blend { Alpha = 255, Format = 1 };
                if (!UpdateLayeredWindow(Handle, IntPtr.Zero, ref pos, ref size, dc, ref source, 0, ref blend, 2))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }
            finally
            {
                SelectObject(dc, old);
                DeleteObject(bitmap);
                DeleteDC(dc);
            }
        }
    }
    protected override void StopModule()
    {
        Save();
        closing = true;
        menu.Dispose();
        if (sheet != null) sheet.Dispose();
    }
}
