using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

// Default run is offline. The optional release ZIP is inspected, never run.
// --window uses a hidden test peer with unique event names on an isolated desktop.
internal static class SphynxTests
{
    static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
    static void Check(bool ok, string detail)
    {
        if (!ok) throw new Exception("Sphynx: " + detail);
    }
    static void Refuses<T>(Action action, string detail) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("Sphynx accepted " + detail);
    }
    static string Hash(string path)
    {
        using (var file = File.OpenRead(path)) return Portable.Hash(file);
    }
    static void Entry(ZipArchive zip, string key, string text)
    {
        using (var stream = zip.CreateEntry(key).Open())
        using (var output = new StreamWriter(stream, Utf8)) output.Write(text);
    }
    static string Pack(string id, bool model, bool active)
    {
        return "{\"kind\":\"kurocat_skin_package\",\"id\":\"" + id + "\",\"sprite2d\":{}" +
            (model ? ",\"glb3d\":{\"dataUrl\":\"untouched\"}" : "") +
            ",\"activateOnImport\": " + (active ? "true" : "false") + "}";
    }
    static string Sample(string root, string bad)
    {
        string path = Path.Combine(root, "sample-" + bad + ".zip");
        using (var output = File.Create(path))
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
        {
            Entry(zip, @"release\KuroCat.exe", "dummy bytes");
            Entry(zip, "release/Sphynx-Portrait.json", Pack("sphynx-real-2d", true, true));
            Entry(zip, "release/Backup/02-Sphynx-Backup.json", Pack("sphynx-spare-2d", false, false));
            if (bad != "missing") Entry(zip, "release/Sphynx-Upright.json", Pack("sphynx-upright-2d", bad != "glb", false));
            if (bad == "duplicate") Entry(zip, "extra/kurocat.EXE", "other");
            if (bad == "traversal") Entry(zip, "../other.exe", "other");
        }
        return path;
    }
    static Dictionary<string, object> Read(string json)
    {
        return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
    }
    static void Migration(string root)
    {
        string legacy = Path.Combine(root, "sphynx-settings.json");
        var defaults = Read(Sphynx.Seed(root));
        Check((string)defaults["catBreed"] == "sphynx-real-2d" && (string)defaults["renderMode"] == "2d", "default skin");
        Check(defaults["x"] == null && defaults["y"] == null, "native initial position");
        foreach (var name in new[] {"autostart", "autostartAdmin", "mcpEnabled", "obsEnabled", "liveCaptureEnabled"})
            Check(!(bool)defaults[name], name);
        string[] hashes = { "A5D98453A8D8063F", "1A09F0859ABB9427", "2CB67E65C43952F3" };
        string[] breeds = { "sphynx-real-2d", "sphynx-spare-2d", "sphynx-upright-2d" };
        for (int i = 0; i < hashes.Length; i++)
            foreach (bool model in new[] {false, true})
            {
                string raw = new JavaScriptSerializer().Serialize(new {
                    X = -120, Y = 77, Width = 315, Alpha = 80, Through = true, Keyboard = true,
                    Preset = "sphynx-" + hashes[i] + ".json", Model = model
                });
                File.WriteAllText(legacy, raw);
                var state = Read(Sphynx.Seed(root));
                Check((string)state["catBreed"] == breeds[i], "migrate " + hashes[i]);
                Check((string)state["renderMode"] == (i != 1 && model ? "3d" : "2d"), "mode");
                Check((int)state["x"] == -120 && (int)state["y"] == 77 && (bool)state["clickThroughLocked"], "placement");
                Check(Convert.ToDouble(state["scale"], CultureInfo.InvariantCulture) == 0.75 &&
                      Convert.ToDouble(state["opacity"], CultureInfo.InvariantCulture) == 0.8, "appearance");
                Check(File.ReadAllText(legacy) == raw, "legacy file changed");
            }
    }
    static void Install(Portable p, string root, string zip, string digest, bool migrated)
    {
        string prior = Environment.GetEnvironmentVariable("APPDATA");
        string profile = Path.Combine(root, "KuroCat", "Profile");
        string data = Path.Combine(profile, "kuro-cat-pet");
        string folder = Path.Combine(data, "dropin-packs");
        string config = Path.Combine(data, "settings.json");
        var ticket = Sphynx.Prepare(p, root, zip, digest);
        string exe = Path.Combine(root, "KuroCat", Sphynx.Version, "app", "KuroCat.exe");
        Check(ticket.Info.FileName == exe && ticket.Info.WorkingDirectory == Path.GetDirectoryName(exe) &&
            !ticket.Info.UseShellExecute && ticket.Info.Arguments == "", "launch command");
        Check(ticket.Info.EnvironmentVariables["APPDATA"] == profile &&
            ticket.Info.EnvironmentVariables["WEBVIEW2_USER_DATA_FOLDER"] == Path.Combine(profile, "WebView2") &&
            Environment.GetEnvironmentVariable("APPDATA") == prior, "environment isolation");
        Check(Hash(exe) == ticket.Hash && Hash(zip) == digest, "verified executable");
        string[] packs = Directory.GetFiles(folder, "*.json");
        Array.Sort(packs, StringComparer.Ordinal);
        Check(packs.Length == 3 && packs[2].EndsWith(migrated ? "Upright.json" : "Portrait.json"), "active skin imported last");
        int variants = 0;
        foreach (string path in packs)
        {
            string json = File.ReadAllText(path);
            variants += json.Contains("\"glb3d\"") ? 2 : 1;
            if (migrated && path.EndsWith("Portrait.json"))
                Check(!(bool)Read(json)["activateOnImport"] && json.Contains("untouched"), "preserve selected 3D loadout");
            File.Move(path, path + ".imported");
        }
        Check(variants == 5, "five variants");
        string custom = "{\"catBreed\":\"custom\",\"renderMode\":\"2d\",\"scale\":0.6}";
        File.WriteAllText(config, custom);
        File.WriteAllText(exe, "broken file"); // same size as synthetic EXE
        var repaired = Sphynx.Prepare(p, root, zip, digest);
        Check(Hash(exe) == ticket.Hash && repaired.Hash == ticket.Hash, "repair damaged executable");
        Check(File.ReadAllText(config) == custom && Directory.GetFiles(folder, "*.json").Length == 0,
            "preserve settings and skip repeated import");
        Console.WriteLine("KuroCat.exe SHA-256 " + ticket.Hash);
    }

    static int Peer(string name)
    {
        using (var mutex = new Mutex(false, name + "-mutex"))
        using (var wake = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-wake"))
        using (var ready = EventWaitHandle.OpenExisting(name + "-ready"))
        using (var form = new Form { Text = "KuroCat", ShowInTaskbar = false, Opacity = 0 })
        {
            form.Shown += delegate { ready.Set(); };
            Application.Run(form);
            return wake.WaitOne(0) ? 0 : 7;
        }
    }

    static void Window()
    {
        string name = @"Local\sTools-SphynxTest-" + Guid.NewGuid().ToString("N");
        Tool.RequireAvailable(name + "-mutex");
        using (var ready = new EventWaitHandle(false, EventResetMode.ManualReset, name + "-ready"))
        using (var peer = Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--peer " + name)
            { UseShellExecute = false, CreateNoWindow = true }))
        {
            try
            {
                Check(ready.WaitOne(10000), "peer startup");
                Refuses<IOException>(delegate { Tool.RequireAvailable(name + "-mutex"); }, "second instance");
                Check(Tool.Wake(peer, name + "-wake"), "wake owned peer");
                Tool.StopPet(peer);
                Check(peer.HasExited && peer.ExitCode == 0, "graceful exit");
            }
            finally { if (!peer.HasExited) { peer.Kill(); peer.WaitForExit(1000); } }
        }
        Tool.RequireAvailable(name + "-mutex");
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--peer") return Peer(args[1]);
        string root = Path.Combine(Path.GetTempPath(), "sTools-Sphynx-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using (var p = new Portable())
            {
                Migration(root);
                string zip = Sample(root, "");
                string digest = Hash(zip);
                Refuses<InvalidDataException>(delegate { Sphynx.Prepare(p, root, zip, "invalid"); }, "changed archive");
                Check(!Directory.Exists(Path.Combine(root, "KuroCat")), "unverified file unpacked");
                Install(p, root, zip, digest, true);
                string fresh = Directory.CreateDirectory(Path.Combine(root, "fresh")).FullName;
                Install(p, fresh, zip, digest, false);
                foreach (string bad in new[] {"missing", "duplicate", "traversal", "glb"})
                {
                    string malformed = Sample(root, bad);
                    string isolated = Directory.CreateDirectory(Path.Combine(root, bad)).FullName;
                    Refuses<InvalidDataException>(delegate { Sphynx.Prepare(p, isolated, malformed, Hash(malformed)); }, bad);
                }
                Check(!File.Exists(Path.Combine(root, "other.exe")), "unsafe path");
                foreach (string arg in args)
                {
                    if (arg == "--window") { Window(); continue; }
                    Check(new FileInfo(arg).Length == Sphynx.Size && Hash(arg) == Sphynx.Digest, "wrong upstream ZIP");
                    string release = Directory.CreateDirectory(Path.Combine(root, "release")).FullName;
                    string cache = Directory.CreateDirectory(Path.Combine(release, "KuroCat", Sphynx.Version)).FullName;
                    string archive = Path.Combine(cache, Sphynx.Archive);
                    File.Copy(arg, archive);
                    Check(Sphynx.Download(p, release) == archive, "reuse pinned preload");
                    Check(!Directory.Exists(Path.Combine(release, "KuroCat", "Profile")), "preload created profile");
                    Install(p, release, archive, Sphynx.Digest, false);
                }
                p.Dispose();
                Refuses<OperationCanceledException>(delegate { Sphynx.Prepare(p, root, zip, digest); }, "cancelled installation");
                Refuses<OperationCanceledException>(delegate { Sphynx.Download(p, root); }, "cancelled fetch");
            }
            Console.WriteLine("Sphynx OK");
            return 0;
        }
        finally { Directory.Delete(root, true); }
    }
}
