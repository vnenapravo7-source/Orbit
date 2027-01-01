using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

// KuroCat owns the window, WebView2, model animation, keyboard and tray.
// sTools owns acquisition and the lifetime of the particular process it starts.
internal static class Sphynx
{
    internal const string Version = "sphynx-5.2.5-r5";
    internal const string Archive = "KuroCat-Sphynx-Windows-x64-selected.zip";
    internal const long Size = 10446485;
    internal const string Digest = "edf0b366b835ad2599aa10eaa7923c4cf3b507a459c3e7d179faa1daa7dbb564";
    internal const string Source = "https://raw.githubusercontent.com/vnenapravo7-source/Orbit/d69317885d1906c71d3d3ae5604a18468ad3034b/" + Archive;
    internal const string Mirror = "https://github.com/vnenapravo7-source/Orbit/raw/d69317885d1906c71d3d3ae5604a18468ad3034b/" + Archive;
    const string Executable = "KuroCat.exe";
    const string RemovedBreed = "sphynx-spare-2d";
    static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

    sealed class Skin
    {
        internal readonly string File, Breed, Legacy;
        internal Skin(string name, string breed, string legacy)
        {
            File = "Sphynx-" + name + ".json";
            Breed = breed;
            Legacy = "sphynx-" + legacy + ".json";
        }
    }
    static readonly Skin[] Skins = {
        new Skin("Portrait", "sphynx-real-2d", "A5D98453A8D8063F"),
        new Skin("Upright", "sphynx-upright-2d", "2CB67E65C43952F3")
    };

    internal sealed class Launch
    {
        internal readonly ProcessStartInfo Info;
        internal readonly string Hash;
        internal Launch(string exe, string hash, string profile, string webview)
        {
            Hash = hash;
            Info = new ProcessStartInfo(exe) {
                UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)
            };
            // r5 config.rs uses std::env::var("APPDATA"). Never edit the user's
            // standalone KuroCat profile or change the hub's environment.
            Info.EnvironmentVariables["APPDATA"] = profile;
            Info.EnvironmentVariables["WEBVIEW2_USER_DATA_FOLDER"] = webview;
        }
    }

    static void Check(Portable p)
    {
        if (p.Cancelled) throw new OperationCanceledException();
    }

    static string Folder(string parent, string name)
    {
        string path = Path.Combine(parent, name);
        Portable.DirectoryFor(path);
        return path;
    }

    static bool Regular(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new IOException("Ожидался обычный файл в папке Сфинкса.");
            return true;
        }
        catch (FileNotFoundException) { return false; }
    }

    internal static bool RetryHttp(int status)
    {
        return status == 403 || status == 404 || status == 408 || status == 410 ||
            status == 429 || (status >= 500 && status <= 599);
    }

    // Some networks return an HTTP error on the human-readable release URL,
    // yet serve the same public asset through GitHub's alternate raw URL.
    // Retry once only for a transport error. A local I/O error, a certificate
    // failure or an unexpected file must still stop the installation.
    internal static void Acquire(Portable p, Action<string> fetch)
    {
        Check(p);
        try { fetch(Source); return; }
        catch (Portable.CurlFailure ex)
        {
            // DNS, connect, HTTP (--fail), timeout, empty reply, receive.
            if (ex.Code != 6 && ex.Code != 7 && ex.Code != 22 && ex.Code != 28 &&
                ex.Code != 52 && ex.Code != 56) throw;
        }
        catch (WebException ex)
        {
            using (var response = ex.Response as HttpWebResponse)
            {
                if (ex.Status == WebExceptionStatus.ProtocolError)
                {
                    if (response == null || !RetryHttp((int)response.StatusCode)) throw;
                }
                else if (ex.Status != WebExceptionStatus.Timeout && ex.Status != WebExceptionStatus.ConnectFailure &&
                    ex.Status != WebExceptionStatus.NameResolutionFailure && ex.Status != WebExceptionStatus.ReceiveFailure)
                    throw;
            }
        }
        Check(p);
        fetch(Mirror);
    }

    internal static string Download(Portable p, string root)
    {
        Check(p);
        string home = Folder(root, "KuroCat");
        string path = Path.Combine(Folder(home, Version), Archive);
        Regular(path);
        Acquire(p, delegate(string url) { p.Fetch(url, Size, Digest, path); });
        return path;
    }

    // Only the first launch reads the pre-r5 adapter. KuroCat subsequently
    // saves and restores its own settings, including the selected 2D/3D mode.
    public sealed class Legacy
    {
        public int? X { get; set; }
        public int? Y { get; set; }
        public int Width { get; set; }
        public int Alpha { get; set; }
        public bool Through { get; set; }
        public bool Keyboard { get; set; }
        public bool Model { get; set; }
        public string Preset { get; set; }
    }

    internal static string Seed(string root)
    {
        var json = new JavaScriptSerializer { MaxJsonLength = 65536, RecursionLimit = 12 };
        Legacy old = null;
        string config = Path.Combine(root, "sphynx-settings.json");
        if (Regular(config) && new FileInfo(config).Length <= 65536)
        {
            try { old = json.Deserialize<Legacy>(File.ReadAllText(config)); }
            catch (Exception ex)
            {
                if (!(ex is ArgumentException || ex is InvalidOperationException || ex is FormatException ||
                      ex is OverflowException || ex is InvalidCastException)) throw;
                Console.Error.WriteLine("Сфинкс · Ошибка прежних настроек. Исходный файл сохранён. Применены стандартные параметры.");
            }
        }
        Skin choice = Skins[0];
        if (old != null)
            foreach (var skin in Skins)
                if (String.Equals(old.Preset, skin.Legacy, StringComparison.OrdinalIgnoreCase)) choice = skin;

        // A missing settings.json makes upstream enable system autostart and
        // MCP on first run. Seed all fields required by AppSettings in 5.2.5.
        return json.Serialize(new {
            x = old == null ? (int?)null : old.X,
            y = old == null ? (int?)null : old.Y,
            scale = old == null || old.Width <= 0 ? 1.0 : Math.Max(0.2, Math.Min(2.0, old.Width / 420.0)),
            opacity = old == null || old.Alpha <= 0 ? 1.0 : Math.Max(0.2, Math.Min(1.0, old.Alpha / 100.0)),
            alwaysOnTop = true, clickThroughLocked = old != null && old.Through,
            showKeyBubbles = old != null && old.Keyboard, soundEnabled = false,
            autostart = false, autostartAdmin = false, mcpEnabled = false, obsEnabled = false,
            liveCaptureEnabled = false, privacyPasswordGuard = true, language = "ru-RU",
            catBreed = choice.Breed,
            renderMode = old != null && old.Model && choice == Skins[0] &&
                !String.Equals(old.Preset,"sphynx-1A09F0859ABB9427.json",StringComparison.OrdinalIgnoreCase) ? "3d" : "2d"
        });
    }

    static void Write(Portable p, string path, bool replace, Action<Stream> fill)
    {
        Check(p);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".new";
        try
        {
            using (var output = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                fill(output);
            Check(p);
            if (replace && Regular(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    static void NewText(Portable p, string path, string content)
    {
        byte[] bytes = Utf8.GetBytes(content);
        Write(p, path, false, delegate(Stream output) { output.Write(bytes, 0, bytes.Length); });
    }

    static JavaScriptSerializer WardrobeJson()
    {
        return new JavaScriptSerializer {MaxJsonLength=12*1024*1024, RecursionLimit=48};
    }

    static void EditJson<T>(Portable p,string path,Predicate<T> change) where T:class
    {
        if(!Regular(path) || new FileInfo(path).Length>12*1024*1024)return;
        var format=WardrobeJson();
        T data;
        try {data=format.Deserialize<T>(File.ReadAllText(path,Utf8));}
        catch(ArgumentException e){Console.Error.WriteLine("Гардероб Сфинкса · "+e.Message);return;}
        catch(InvalidOperationException e){Console.Error.WriteLine("Гардероб Сфинкса · "+e.Message);return;}
        if(data==null || !change(data))return;
        byte[] bytes=Utf8.GetBytes(format.Serialize(data));
        Write(p,path,true,output=>output.Write(bytes,0,bytes.Length));
    }

    static bool KeepSeated2D(Dictionary<string,object> model)
    {
        bool removed=model.Remove("glb3d") | model.Remove("procedural3d") | model.Remove("customParts3D");
        if(!model.ContainsKey("id"))return removed;
        object preferred, dimensions;
        if(!removed && model.TryGetValue("preferredMode",out preferred) && (preferred as string)=="2d" &&
            model.TryGetValue("dimensions",out dimensions) && dimensions is IEnumerable &&
            ((IEnumerable)dimensions).Cast<object>().SequenceEqual(new object[]{"2d"}))return false;
        model["dimensions"]=new[]{"2d"};
        model["preferredMode"]="2d";
        return true;
    }

    static void TrimWardrobe(Portable p,string data,string drop,string dressed,string config)
    {
        string seated=Skins[1].Breed;
        EditJson<Dictionary<string,object>>(p,Path.Combine(data,"wardrobe.json"), delegate(Dictionary<string,object> state) {
            object raw;
            if(!state.TryGetValue("importedSkins",out raw) || !(raw is IEnumerable))return false;
            var kept=new List<object>();
            bool changed=false;
            foreach(var item in (IEnumerable)raw)
            {
                var entry=item as Dictionary<string,object>;
                object id;
                if(entry!=null && entry.TryGetValue("id",out id))
                {
                    if((id as string)==RemovedBreed){changed=true;continue;}
                    if((id as string)==seated)
                    {
                        changed|=KeepSeated2D(entry);
                        foreach(string key in new[]{"hasGlb3D","hasProcedural3D","hasCustomParts3D"})
                        {
                            object current;
                            if(!entry.TryGetValue(key,out current) || !Object.Equals(current,false))
                            {entry[key]=false;changed=true;}
                        }
                        changed|=entry.Remove("hasGlb3d") | entry.Remove("hasProcedural3d") | entry.Remove("hasCustomParts3d");
                    }
                }
                kept.Add(item);
            }
            if(changed)state["importedSkins"]=kept;
            return changed;
        });
        EditJson<List<Dictionary<string,object>>>(p,Path.Combine(data,"cats.json"), cats=>
            cats.RemoveAll(cat=>cat.ContainsKey("id") && (cat["id"] as string)==RemovedBreed)!=0);
        EditJson<Dictionary<string,object>>(p,config, delegate(Dictionary<string,object> state) {
            object breed,mode;
            if(!state.TryGetValue("catBreed",out breed))return false;
            if((breed as string)==RemovedBreed)state["catBreed"]=Skins[0].Breed;
            else if((breed as string)!=seated || state.TryGetValue("renderMode",out mode) && (mode as string)=="2d")return false;
            state["renderMode"]="2d";
            return true;
        });
        EditJson<Dictionary<string,object>>(p,Path.Combine(dressed,seated+".json"),KeepSeated2D);
        string removed=Path.Combine(dressed,RemovedBreed+".json");
        if(Regular(removed))File.Delete(removed);
        foreach(string prefix in new[]{"sTools-r5-0-","sTools-r5-1-"})
            foreach(string suffix in new[]{"",".imported"})
            {
                EditJson<Dictionary<string,object>>(p,Path.Combine(drop,prefix+Skins[1].File+suffix),KeepSeated2D);
                removed=Path.Combine(drop,prefix+"Sphynx-Backup.json"+suffix);
                if(Regular(removed))File.Delete(removed);
            }
    }

    static string InstallExecutable(Portable p, ZipArchiveEntry entry, string target)
    {
        // The trust source is the entry in the open, verified ZIP, never
        // an adjacent launcher, manifest or previously extracted file.
        string hash;
        using (var source = entry.Open()) hash = p.CheckedHash(source);
        if (Regular(target))
            using (var current = File.OpenRead(target))
                if (current.Length == entry.Length && p.CheckedHash(current) == hash) return hash;
        Write(p, target, true, delegate(Stream output)
        {
            byte[] buffer = new byte[65536];
            using (var source = entry.Open())
            {
                int n;
                while ((n = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    Check(p);
                    if (output.Length + n > entry.Length) throw new InvalidDataException("Повреждён KuroCat.exe.");
                    output.Write(buffer, 0, n);
                }
            }
            if (output.Length != entry.Length) throw new InvalidDataException("Повреждён KuroCat.exe.");
        });
        return hash;
    }

    static Dictionary<string, ZipArchiveEntry> Contents(ZipArchive zip)
    {
        if (zip.Entries.Count > 64) throw new InvalidDataException("Слишком много файлов KuroCat.");
        var result = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        long limit = 128L * 1024 * 1024;
        foreach (var entry in zip.Entries)
        {
            string key = Portable.Members(entry.FullName);
            if (entry.FullName.EndsWith("/") || entry.FullName.EndsWith("\\")) continue;
            // Accept both a flat ZIP and a parent directory, including
            // the owner's Backup/Sphynx-Backup.json subdirectory.
            string name = key.Substring(key.LastIndexOf('/') + 1);
            bool exe = String.Equals(name, Executable, StringComparison.OrdinalIgnoreCase);
            if (!exe && !name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
            limit -= entry.Length;
            if (entry.Length < 1 || entry.Length > (exe ? 96 : 12) * 1024 * 1024 || limit < 0)
                throw new InvalidDataException("Повреждённый архив Сфинкса.");
            if (!exe && !Array.Exists(Skins, skin => String.Equals(skin.File, name, StringComparison.OrdinalIgnoreCase)))
            {
                // Accept ordering prefixes in release filenames. The owner
                // keeps the package id before the inline payload in all three.
                char[] prefix = new char[4096];
                string head;
                using (var stream = entry.Open())
                using (var reader = new StreamReader(stream, Utf8, true))
                    head = new string(prefix, 0, reader.ReadBlock(prefix, 0, prefix.Length));
                var id = Regex.Match(head, @"""id""\s*:\s*""([a-z0-9-]+)""");
                var known = Array.Find(Skins, skin => id.Success && skin.Breed == id.Groups[1].Value);
                if (known == null) continue;
                name = known.File;
            }
            if (result.ContainsKey(name)) throw new InvalidDataException("Повторяющийся файл " + name);
            result.Add(name, entry);
        }
        if (!result.ContainsKey(Executable)) throw new InvalidDataException("В архиве отсутствует KuroCat.exe.");
        foreach (var skin in Skins)
            if (!result.ContainsKey(skin.File)) throw new InvalidDataException("В архиве отсутствует " + skin.File);
        return result;
    }

    static void Dress(Portable p, string root, string profile, Dictionary<string, ZipArchiveEntry> entries)
    {
        string data = Folder(profile, "kuro-cat-pet");
        string drop = Folder(data, "dropin-packs");
        string dressed = Folder(data, "wardrobe-skins");
        string config = Path.Combine(data, "settings.json");
        bool first = !Regular(config);
        if (first) NewText(p, config, Seed(root));
        TrimWardrobe(p,data,drop,dressed,config);

        // r5 sorts drop-ins by name. Its final import selects the accessory
        // and animation assets irrespective of activateOnImport. Stage the
        // selected skin LAST, so the loadout matches the visible breed.
        string seed = new FileInfo(config).Length <= 1024 * 1024 ? File.ReadAllText(config) : "";
        var match = Regex.Match(seed, @"""catBreed""\s*:\s*""([a-z0-9-]+)""");
        string chosen = match.Success ? match.Groups[1].Value : Skins[0].Breed;
        bool allowPortrait = first && chosen == Skins[0].Breed && !seed.Contains("\"renderMode\":\"3d\"");
        foreach (var skin in Skins)
        {
            Check(p);
            if (Regular(Path.Combine(dressed, skin.Breed + ".json"))) continue;
            string normal = Path.Combine(drop, "sTools-r5-0-" + skin.File);
            string last = Path.Combine(drop, "sTools-r5-1-" + skin.File);
            if (Regular(normal) || Regular(last) || Regular(normal + ".imported") || Regular(last + ".imported")) continue;
            string path = chosen == skin.Breed ? last : normal;
            string json;
            using (var stream = entries[skin.File].Open())
            using (var reader = new StreamReader(stream, Utf8, true)) json = reader.ReadToEnd();
            if (!Regex.IsMatch(json, @"""kind""\s*:\s*""kurocat_skin_package""") ||
                !Regex.IsMatch(json, @"""id""\s*:\s*""" + skin.Breed + "\"") ||
                !Regex.IsMatch(json, @"""sprite2d""\s*:") ||
                (skin == Skins[0] && !Regex.IsMatch(json, @"""glb3d""\s*:")))
                throw new InvalidDataException("Отсутствуют исходные данные модели " + skin.File);
            // Preserve a migrated selection. Only the temporary import flag
            // changes. All native textures, sprite layers and GLBs stay intact.
            if (!allowPortrait)
                json = Regex.Replace(json, @"(""activateOnImport""\s*:\s*)true", "$1false");
            if(skin==Skins[1])
            {
                var format=WardrobeJson();
                var seated=format.Deserialize<Dictionary<string,object>>(json);
                KeepSeated2D(seated);
                json=format.Serialize(seated);
            }
            NewText(p, path, json);
        }
    }

    internal static Launch Prepare(Portable p, string root, string path, string digest)
    {
        Check(p);
        if (!Regular(path)) throw new FileNotFoundException("Архив Сфинкса не найден.");
        using (var input = File.OpenRead(path))
        {
            if (p.CheckedHash(input) != digest) throw new InvalidDataException("Архив Сфинкса изменился. Запуск отменён.");
            input.Position = 0;
            using (var zip = new ZipArchive(input, ZipArchiveMode.Read))
            {
                var entries = Contents(zip);
                string home = Folder(root, "KuroCat");
                string target = Path.Combine(Folder(Folder(home, Version), "app"), Executable);
                string hash = InstallExecutable(p, entries[Executable], target);
                string profile = Folder(home, "Profile");
                Dress(p, root, profile, entries);
                Check(p);
                return new Launch(target, hash, profile, Folder(profile, "WebView2"));
            }
        }
    }
}

class Tool : Orbit
{
    readonly Portable package = new Portable();
    Process child;
    Timer watch;
    Task<Sphynx.Launch> loading;
    bool pending;
    const string MutexName = @"Local\KuroCat.SingleInstance.Mutex";
    const string WakeName = @"Local\KuroCat.ShowExisting.Event";

    internal static void Preload(Portable p) { Sphynx.Download(p, Root); }

    internal static void RequireAvailable(string mutex)
    {
        try
        {
            using (System.Threading.Mutex.OpenExisting(mutex, MutexRights.Synchronize))
                throw new IOException("Закройте уже запущенный KuroCat через трей и включите Сфинкса снова.");
        }
        catch (System.Threading.WaitHandleCannotBeOpenedException) { }
    }

    protected override async void StartModule()
    {
        try
        {
            await Task.Yield();
            if (package.Cancelled || IsDisposed) return;
            RequireAvailable(MutexName);
            loading = Task.Run(delegate
            {
                string zip = Sphynx.Download(package, Root);
                return Sphynx.Prepare(package, Root, zip, Sphynx.Digest);
            });
            var launch = await loading;
            if (package.Cancelled || IsDisposed) return;
            RequireAvailable(MutexName);
            child = Portable.Start(launch.Info, launch.Hash);
            watch = Every(400, delegate
            {
                if (child.HasExited)
                {
                    if (child.ExitCode != 0)
                        Console.Error.WriteLine("Сфинкс · KuroCat завершился с кодом " + child.ExitCode + ". Проверьте WebView2 Runtime.");
                    Environment.ExitCode = child.ExitCode;
                    Application.ExitThread();
                }
                else if (pending) ShowPet();
            });
        }
        catch (Exception ex)
        {
            if (package.Cancelled || IsDisposed) return;
            Console.Error.WriteLine("Сфинкс · " + ex.Message);
            Environment.ExitCode = 1;
            Application.ExitThread();
        }
    }

    delegate bool Callback(IntPtr window, IntPtr state);
    [DllImport("user32.dll")] static extern bool EnumWindows(Callback callback, IntPtr state);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetWindowText(IntPtr window, StringBuilder title, int size);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr window, uint message, IntPtr w, IntPtr l);

    internal static IntPtr PetWindow(int process)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows(delegate(IntPtr window, IntPtr state)
        {
            uint pid;
            if (GetWindowThreadProcessId(window, out pid) == 0 || pid != process) return true;
            var title = new StringBuilder(96);
            if (GetWindowText(window, title, title.Capacity) == 0 || title.ToString() != "KuroCat") return true;
            found = window;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    protected override void Open()
    {
        pending = true;
        ShowPet();
    }

    void ShowPet()
    {
        if (package.Cancelled || child == null) return;
        try { if (Wake(child, WakeName)) pending = false; }
        catch (UnauthorizedAccessException ex)
        {
            pending = false;
            Console.Error.WriteLine("Сфинкс · Не удалось показать окно. " + ex.Message);
        }
    }

    internal static bool Wake(Process process, string name)
    {
        if (process.HasExited || PetWindow(process.Id) == IntPtr.Zero) return false;
        try
        {
            using (var wake = System.Threading.EventWaitHandle.OpenExisting(name, EventWaitHandleRights.Modify))
            {
                PassActivation(process);
                return wake.Set();
            }
        }
        catch (System.Threading.WaitHandleCannotBeOpenedException) { return false; } // Native listener starting.
    }

    protected override void StopModule()
    {
        package.Dispose();
        if (watch != null) watch.Dispose();
        // Allow Portable's cancellation handler to stop curl and remove its
        // partial file even when the owner goes away in the middle of a fetch.
        if (loading != null && !loading.IsCompleted)
        {
            try { loading.Wait(2000); }
            catch (AggregateException ex)
            {
                foreach (var error in ex.Flatten().InnerExceptions)
                    if (!(error is OperationCanceledException)) Console.Error.WriteLine("Сфинкс · " + error.Message);
            }
        }
        if (child != null) using (child) StopPet(child);
    }

    internal static void StopPet(Process process)
    {
        // Never stop by process name. r5 owns a kill-on-close WebView2 job.
        // Leave time for its exit handler to flush state before the hub timeout.
        for (int i = 0; i < 16 && !process.HasExited; i++)
        {
            IntPtr window = PetWindow(process.Id);
            if (window != IntPtr.Zero && PostMessage(window, 0x0010, IntPtr.Zero, IntPtr.Zero)) break;
            process.WaitForExit(60);
        }
        if (process.WaitForExit(2400)) return;
        try { process.Kill(); }
        catch (InvalidOperationException) { if (!process.HasExited) throw; }
        if (!process.WaitForExit(700)) throw new TimeoutException("KuroCat не завершился.");
    }
}
