using System;
using System.Speech.Recognition;
using System.Windows.Forms;
using System.Linq;
using System.Drawing;
using System.Text;
using System.Runtime.InteropServices;

using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Speech.AudioFormat;

sealed class VoiceInput : Stream
{
    internal sealed class Endpoint
    {
        public string Id, Name;
        public override string ToString() { return Name; }
    }
    static Process Launch(string arguments)
    {
        string exe = Environment.GetEnvironmentVariable("ORBIT_AUDIO");
        string digest = Environment.GetEnvironmentVariable("ORBIT_AUDIO_SHA256");
        string expected = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "audio.exe");
        if (String.IsNullOrEmpty(exe) || !String.Equals(Path.GetFullPath(exe), expected, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Недоступен модуль звука.");
        using (var file = new FileStream(expected, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var sha = SHA256.Create())
        {
            string hash = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");
            if (!String.Equals(hash, digest, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Контрольная сумма модуля звука не совпадает.");
            return Process.Start(new ProcessStartInfo(expected, arguments) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardInput = true
            });
        }
    }
    internal static Endpoint[] Devices()
    {
        using (var proc = Launch(@"""{\""key\"":\""\"",\""action\"":\""\"",\""value\"":0}"""))
        {
            try
            {
                proc.StandardInput.Close();
                var read = Task.Run(() => {
                    using (var reader = new StreamReader(proc.StandardOutput.BaseStream, Encoding.UTF8))
                    {
                        char[] data = new char[1048577];
                        int n = reader.ReadBlock(data, 0, data.Length);
                        if (n == data.Length) throw new IOException("Слишком большой список входов.");
                        return new string(data, 0, n);
                    }
                });
                if (!read.Wait(8000) || !proc.WaitForExit(500)) throw new TimeoutException("Входы не ответили.");
                return Parse(read.Result);
            }
            finally { if (!proc.HasExited) proc.Kill(); }
        }
    }
    internal static Endpoint[] Parse(string data)
    {
        var result = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(data);
        object rows;
        if (result == null || !result.TryGetValue("Ok", out rows) || !(rows is System.Collections.IEnumerable))
            throw new IOException("Не удалось получить список входов sTools.");
        var inputs = new List<Endpoint>();
        foreach (var row in ((System.Collections.IEnumerable)rows).OfType<System.Collections.IList>())
        {
            if (row.Count < 2) continue;
            var id = row[0] as string;
            if (id == null || !id.StartsWith("in:", StringComparison.Ordinal) || id.Length <= 3 ||
                id.Contains('"') || id.EndsWith("\\") || id.Any(Char.IsControl)) continue;
            inputs.Add(new Endpoint { Id = id, Name = "sTools · " + row[1] });
        }
        return inputs.ToArray();
    }
    readonly Process process;
    readonly Stream pcm;
    long pos;
    bool disposed;
    volatile bool requested;
    internal volatile bool Failed;
    internal VoiceInput(string key, int noise)
    {
        process = Launch("voice \"" + key + "\" " + noise);
        pcm = process.StandardOutput.BaseStream;
    }
    internal void Finish()
    {
        if (requested) return;
        requested = true;
        try { process.StandardInput.Close(); }
        finally
        {
            if (!process.WaitForExit(350)) { process.Kill(); process.WaitForExit(500); }
        }
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed)
        {
            disposed = true;
            try { Finish(); }
            finally { pcm.Dispose(); process.Dispose(); }
        }
        base.Dispose(disposing);
    }
    // Speech's IStream adapter queries Length and Position even for live PCM.
    public override long Length { get { return Int64.MaxValue; } }
    public override long Position { get { return pos; } set { Seek(value, SeekOrigin.Begin); } }
    public override bool CanRead { get { return true; } }
    public override bool CanWrite { get { return false; } }
    public override bool CanSeek { get { return false; } }
    public override long Seek(long offset, SeekOrigin origin)
    {
        if ((origin == SeekOrigin.Current && offset == 0) || (origin == SeekOrigin.Begin && offset == pos))
            return pos;
        throw new NotSupportedException();
    }
    public override void Flush() { }
    public override void SetLength(long value) { throw new NotSupportedException(); }
    public override void Write(byte[] data, int offset, int count) { throw new NotSupportedException(); }
    public override int Read(byte[] data, int offset, int count)
    {
        int n = 0;
        while (n < count)
        {
            int read = pcm.Read(data, offset + n, count - n);
            if (read == 0) { if (!requested) Failed = true; break; }
            n += read;
        }
        pos += n;
        return n;
    }
}

static class LocalSpeech
{
    internal sealed class Asset
    {
        public readonly string Name, Hash, Url;
        public readonly int Size;
        public Asset(string name, int size, string hash) {
            Name = name; Size = size; Hash = hash;
            Url = name.EndsWith(".zip") ? "https://github.com/ggml-org/whisper.cpp/releases/download/b5907/whisper-bin-x64.zip" :
                "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/" + name;
        }
        public void Verify(Stream input)
        {
            using (var sha = SHA256.Create())
                if (input.Length != Size || BitConverter.ToString(sha.ComputeHash(input)).Replace("-","").ToLowerInvariant() != Hash)
                    throw new InvalidDataException("Проверка SHA-256 не пройдена · " + Name);
            input.Position = 0;
        }
        internal static bool Allowed(Uri uri)
        {
            if(uri.Scheme!=Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length!=0) return false;
            string host=uri.IdnHost.ToLowerInvariant();
            return host=="github.com" || host=="release-assets.githubusercontent.com" ||
                host=="objects.githubusercontent.com" || host=="huggingface.co" ||
                host.EndsWith(".hf.co",StringComparison.Ordinal) || host.EndsWith(".huggingface.co",StringComparison.Ordinal);
        }
        static System.Net.WebResponse Download(Uri uri, System.Threading.CancellationToken stop)
        {
            for(int i=0;i<6 && Allowed(uri);i++) {
                stop.ThrowIfCancellationRequested();
                var request=(System.Net.HttpWebRequest)System.Net.WebRequest.Create(uri);
                request.Timeout=request.ReadWriteTimeout=30000;
                request.UserAgent="sTools";
                request.AllowAutoRedirect=false;
                request.UseDefaultCredentials=false;
                using(stop.Register(request.Abort)) {
                    var response=(System.Net.HttpWebResponse)request.GetResponse();
                    if(response.StatusCode==System.Net.HttpStatusCode.OK) return response;
                    using(response) {
                        Uri next;
                        if((int)response.StatusCode<300 || (int)response.StatusCode>=400 ||
                            !Uri.TryCreate(uri,response.Headers["Location"],out next)) break;
                        uri=next;
                    }
                }
            }
            throw new IOException("Недопустимое перенаправление при загрузке.");
        }
        public void Install(string folder, string source, System.Threading.CancellationToken stop, Action<int> progress)
        {
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, Name), temp = path + "." + Guid.NewGuid().ToString("N");
            if(source==null && File.Exists(path)) {
                using(var existing=File.OpenRead(path)) {
                    try { Verify(existing); return; }
                    catch(InvalidDataException) { progress(0); } // Replace a damaged copy only after verification.
                }
            }
            try {
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)) {
                    using (var response = source==null ? Download(new Uri(Url),stop) : null)
                    using (var registration = stop.Register(delegate { if (response!=null) response.Close(); }))
                    using (var input = response == null ? File.OpenRead(source) : response.GetResponseStream()) {
                        var buffer = new byte[65536];
                        int n, percent = -1;
                        while ((n = input.Read(buffer,0,buffer.Length)) != 0) {
                            stop.ThrowIfCancellationRequested();
                            if (output.Length + n > Size) throw new InvalidDataException("Файл больше ожидаемого.");
                            output.Write(buffer,0,n);
                            int next = (int)(output.Length*100/Size);
                            if (next != percent) progress(percent=next);
                        }
                    }
                    output.Position=0;
                    Verify(output);
                }
                stop.ThrowIfCancellationRequested();
                if (File.Exists(path)) File.Replace(temp,path,null);
                else File.Move(temp,path);
            } finally { File.Delete(temp); }
        }
    }
    internal static readonly Asset Engine = new Asset("whisper-b5907.zip",9168428,"ecca07b277d943e9b9f4712856a144b857271a6b333104e511e1988e80db582b");
    internal static readonly Asset[] Models = {
        new Asset("ggml-tiny.bin",77691713,"be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21"),
        new Asset("ggml-base.bin",147951465,"60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe"),
        new Asset("ggml-small.bin",487601967,"1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b")
    };
    internal static void Extract(string archive, string work)
    {
        using (var input = File.OpenRead(archive)) {
            Engine.Verify(input);
            using (var zip = new System.IO.Compression.ZipArchive(input)) {
                foreach (var entry in zip.Entries) {
                    if (entry.FullName != "Release/" + entry.Name ||
                        !(entry.Name == "whisper-cli.exe" || entry.Name == "whisper.dll" || entry.Name == "ggml.dll" ||
                          entry.Name == "ggml-base.dll" || System.Text.RegularExpressions.Regex.IsMatch(entry.Name, @"^ggml-cpu-[a-z0-9]+\.dll$"))) continue;
                    using (var src = entry.Open())
                    using (var dest = new FileStream(Path.Combine(work,entry.Name),FileMode.CreateNew,FileAccess.Write))
                        src.CopyTo(dest);
                }
            }
        }
    }
    internal static byte[] Wave(byte[] pcm, int count)
    {
        using (var ms=new MemoryStream())
        using (var writer=new BinaryWriter(ms)) {
            int length=count/6*2;
            writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(length+36);
            writer.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); writer.Write(16); writer.Write((short)1); writer.Write((short)1);
            writer.Write(16000); writer.Write(32000); writer.Write((short)2); writer.Write((short)16);
            writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(length);
            for (int i=0;i+5<count;i+=6)
                writer.Write((short)((BitConverter.ToInt16(pcm,i)+BitConverter.ToInt16(pcm,i+2)+BitConverter.ToInt16(pcm,i+4))/3));
            return ms.ToArray();
        }
    }
    internal static string Run(string folder, Asset model, string lang, byte[] wav, System.Threading.CancellationToken stop)
    {
        string work=Path.Combine(folder,Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try {
            string path=Path.Combine(folder, model.Name);
            using (var input=File.OpenRead(path)) {
                model.Verify(input);
                stop.ThrowIfCancellationRequested();
                Extract(Path.Combine(folder,Engine.Name),work);
                var info = new ProcessStartInfo(Path.Combine(work,"whisper-cli.exe"), "-m ..\\" + model.Name + " -f - -l "+lang+" -nt -np") {
                    WorkingDirectory=work, UseShellExecute=false, CreateNoWindow=true,
                    RedirectStandardInput=true, RedirectStandardOutput=true, StandardOutputEncoding=Encoding.UTF8
                };
                info.EnvironmentVariables["PATH"]=Environment.SystemDirectory;
                info.EnvironmentVariables.Remove("GGML_BACKEND_PATH");
                stop.ThrowIfCancellationRequested();
                using (var process=Process.Start(info))
                using (var timer=System.Threading.CancellationTokenSource.CreateLinkedTokenSource(stop)) {
                    timer.CancelAfter(120000);
                    using (timer.Token.Register(delegate { try { if(!process.HasExited) process.Kill(); } catch(InvalidOperationException) {} catch(System.ComponentModel.Win32Exception e) { Trace.TraceError("Whisper stop: "+e.NativeErrorCode); } })) {
                        try {
                            var output = process.StandardOutput.ReadToEndAsync();
                            process.StandardInput.BaseStream.Write(wav,0,wav.Length);
                            process.StandardInput.Close();
                            process.WaitForExit();
                            stop.ThrowIfCancellationRequested();
                            if (timer.IsCancellationRequested) throw new TimeoutException("Время распознавания истекло.");
                            if (process.ExitCode!=0) throw new IOException("Сбой Whisper. Проверьте Visual C++ Redistributable x64 и модель.");
                            return output.GetAwaiter().GetResult().Trim();
                        } finally {
                            if (!process.HasExited) { process.Kill(); process.WaitForExit(1000); }
                        }
                    }
                }
            }
        } finally { Directory.Delete(work,true); }
    }
}

class Tool : Orbit
{
    readonly ComboBox languages = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList,
        ForeColor = Ink, BackColor = Surface };
    readonly TextBox text = new TextBox { Dock = DockStyle.Fill, Multiline = true, BackColor = Surface,
        ForeColor = Ink, ScrollBars = ScrollBars.Vertical };
    readonly Label status = new Label { Dock = DockStyle.Top, Height = 60 };
    readonly CheckBox hold = new CheckBox { Dock = DockStyle.Top, Height = 38 };
    readonly NotifyIcon indicator = new NotifyIcon { Icon = SystemIcons.Information, Text = "sTools · идёт запись" };
    readonly ComboBox inputs = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList,
        ForeColor = Ink, BackColor = Surface };
    readonly NumericUpDown noise = new NumericUpDown { Minimum = 0, Maximum = 100, Value = 50, Width = 75,
        ForeColor = Ink, BackColor = Surface, Enabled = false };
    VoiceInput pipe;
    SpeechRecognitionEngine mic;
    RecognizerInfo[] installed;
    Button button, cancel;
    IntPtr target, window;
    bool stopping, held, cancelled;

    [StructLayout(LayoutKind.Sequential)]
    struct GuiInfo
    {
        public int size, flags;
        public IntPtr active, focus, capture, menu, move, caret;
        public int left, top, right, bottom;
    }
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr handle, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder name, int count);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int Style(IntPtr h, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr param, string value, uint flags, uint ms, out IntPtr result);

    // Only native editable, non-password controls can receive EM_REPLACESEL.
    // Unknown controls (including browsers) stay in preview; never synthesize global input.
    static IntPtr Focus(IntPtr owner)
    {
        if (owner == IntPtr.Zero || owner != GetForegroundWindow()) return IntPtr.Zero;
        var info = new GuiInfo { size = Marshal.SizeOf(typeof(GuiInfo)) };
        uint pid, editPid;
        uint thread = GetWindowThreadProcessId(owner, out pid);
        if (thread == 0 || !GetGUIThreadInfo(thread, ref info) || info.active != owner ||
            info.focus == IntPtr.Zero || GetWindowThreadProcessId(info.focus, out editPid) != thread ||
            editPid != pid || info.menu != IntPtr.Zero) return IntPtr.Zero;
        var name = new StringBuilder(128);
        GetClassName(info.focus, name, name.Capacity);
        string cls = name.ToString().ToUpperInvariant();
        if (cls != "EDIT" && cls != "RICHEDIT20W" && cls != "RICHEDIT50W") return IntPtr.Zero;
        int style = Style(info.focus, -16);
        IntPtr password;
        if (style == 0 || (style & (0x20 | 0x800 | 0x08000000)) != 0 ||
            SendMessageTimeout(info.focus, 0xD2, IntPtr.Zero, null, 2, 150, out password) == IntPtr.Zero ||
            password != IntPtr.Zero) return IntPtr.Zero;
        return info.focus;
    }

    readonly string folder = Path.Combine(Root,"voice-models");
    readonly FlowLayoutPanel catalog = new FlowLayoutPanel { Dock=DockStyle.Top, AutoSize=true };
    readonly ComboBox locale = new ComboBox { Width=68, Margin=new Padding(3,11,8,3), DropDownStyle=ComboBoxStyle.DropDownList };
    System.Threading.CancellationTokenSource job;
    bool capturing;
    DateTime deadline;
    int ModelIndex { get { return languages.SelectedIndex - installed.Length; } }
    void SaveChoice(object sender, EventArgs e)
    {
        try {
            Directory.CreateDirectory(folder);
            File.WriteAllLines(Path.Combine(folder,"preferences.txt"),new[]{languages.Text,locale.Text,hold.Checked?"hold":"toggle"});
        } catch (IOException error) { status.Text=error.Message; }
        catch (UnauthorizedAccessException error) { status.Text=error.Message; }
    }
    void ShowModel()
    {
        catalog.Visible=ModelIndex>=0;
        if (ModelIndex<0)
        {
            status.Text="Windows Speech   ·   Запись " + HotkeyLabel(Keys.D) + "   ·   Отмена " + HotkeyLabel(Keys.X);
            return;
        }
        var model=LocalSpeech.Models[ModelIndex];
        bool ready=File.Exists(Path.Combine(folder,model.Name)) && File.Exists(Path.Combine(folder,LocalSpeech.Engine.Name));
        status.Text=(ready ? "Установлено · " : "Выберите загрузку или локальные файлы · ") + model.Name +
            "\nДля Whisper включите модуль звука и выберите вход sTools.";
        if(inputs.SelectedIndex==0 && inputs.Items.Count>1) inputs.SelectedIndex=1;
    }
    async void Install(bool local)
    {
        if (job!=null || mic!=null || ModelIndex<0) return;
        var model=LocalSpeech.Models[ModelIndex];
        string source=null, runtime=null;
        if (local) {
            using (var dialog=new OpenFileDialog()) {
                dialog.Title="Модель "+model.Name; dialog.Filter="Whisper|*.bin";
                if(dialog.ShowDialog(this)!=DialogResult.OK) return;
                source=dialog.FileName;
                dialog.Title="Движок whisper-bin-x64.zip · b5907"; dialog.Filter="Whisper b5907|*.zip";
                if(dialog.ShowDialog(this)!=DialogResult.OK) return;
                runtime=dialog.FileName;
            }
        }
        if (job!=null || mic!=null) return;
        var cts=job=new System.Threading.CancellationTokenSource();
        button.Enabled=languages.Enabled=catalog.Enabled=false;
        cancel.Enabled=true;
        var progress=new Progress<string>(s=>{ if(job==cts && !IsDisposed) status.Text=s; }) as IProgress<string>;
        try {
            await Task.Run(delegate {
                LocalSpeech.Engine.Install(folder,runtime,cts.Token,n=>progress.Report("whisper.cpp · "+n+" %"));
                model.Install(folder,source,cts.Token,n=>progress.Report(model.Name+" · "+n+" %"));
            });
            if(!IsDisposed) ShowModel();
        } catch(Exception e) {
            if(!IsDisposed) status.Text=cts.IsCancellationRequested ? "Установка отменена." : e.GetBaseException().Message;
        } finally {
            job=null; cts.Dispose();
            if(!IsDisposed) { button.Enabled=languages.Enabled=catalog.Enabled=true; cancel.Enabled=false; }
        }
    }
    async void RecordLocal()
    {
        var input=inputs.SelectedItem as VoiceInput.Endpoint;
        var model=LocalSpeech.Models[ModelIndex];
        if(input==null || !File.Exists(Path.Combine(folder,model.Name)) || !File.Exists(Path.Combine(folder,LocalSpeech.Engine.Name))) {
            Reveal(); ShowModel(); return;
        }
        var cts=job=new System.Threading.CancellationTokenSource();
        try {
            var stream=pipe=new VoiceInput(input.Id,(int)noise.Value);
            text.Clear(); capturing=true; SetRecording(true);
            deadline=DateTime.UtcNow.AddSeconds(90);
            status.Text="● Запись · до 90 с · отмена "+HotkeyLabel(Keys.X);
            var pcm=new byte[96000*90];
            int count=await Task.Run(delegate {
                int n=0, read;
                while(n<pcm.Length && (read=stream.Read(pcm,n,Math.Min(4096,pcm.Length-n)))>0) n+=read;
                return n;
            });
            cts.Token.ThrowIfCancellationRequested();
            capturing=false;
            ReleasePipe();
            indicator.Visible=false;
            button.Enabled=false;
            if(stream.Failed || count<9600) throw new IOException("Слишком короткая запись или микрофон недоступен.");
            status.Text="Локальное распознавание · "+model.Name;
            string language=locale.SelectedIndex==0 ? "ru":"en";
            string result=await Task.Run(()=>LocalSpeech.Run(folder,model,language,LocalSpeech.Wave(pcm,count),cts.Token));
            cts.Token.ThrowIfCancellationRequested();
            text.Text=result;
            Deliver(null);
        } catch(Exception e) {
            if (!IsDisposed) {
                status.Text=cts.IsCancellationRequested ? "Запись отменена." : e.GetBaseException().Message;
                if (!cts.IsCancellationRequested) Reveal();
            }
        } finally {
            capturing=false;
            job=null; cts.Dispose();
            ReleasePipe();
            if(!IsDisposed) { button.Enabled=true; SetRecording(false); }
        }
    }
    void Deliver(Exception error)
    {
        IntPtr ignored;
        if (error == null && text.TextLength > 0 && target != IntPtr.Zero &&
            Focus(window) == target && GetForegroundWindow() == window &&
            SendMessageTimeout(target, 0xC2, new IntPtr(1), text.Text, 2, 300, out ignored) != IntPtr.Zero)
        {
            status.Text = "Текст передан исходному полю.";
            return;
        }
        status.Text = error != null ? error.Message : text.TextLength == 0 ?
            "Речь не распознана." : "Предпросмотр. Проверьте текст перед копированием.";
        Reveal();
    }
    Label Heading(string name)
    {
        return new Label { Text=name, Dock=DockStyle.Top, Height=34,
            TextAlign=ContentAlignment.MiddleLeft, ForeColor=Accent };
    }
    protected override void StartModule()
    {
        string start = HotkeyLabel(Keys.D), cancelKey = HotkeyLabel(Keys.X);
        Text = "Диктовка · " + start;
        hold.Enabled = EffectiveKey(Keys.D) != Keys.None;
        hold.Text = hold.Enabled ? "Удерживать " + start + " для записи" : "Сочетание для записи отключено";
        string tooltip = "sTools · идёт запись · отмена " + cancelKey;
        indicator.Text = tooltip.Substring(0, Math.Min(63, tooltip.Length));
        Padding = new Padding(18);
        MinimumSize = new Size(640, 480);
        Size = new Size(720, 620);
        try {
            installed = SpeechRecognitionEngine.InstalledRecognizers()
            .Where(r => r.Culture.TwoLetterISOLanguageName == "ru" || r.Culture.TwoLetterISOLanguageName == "en").ToArray();
        }
        catch (COMException) { installed=new RecognizerInfo[0]; }
        catch (PlatformNotSupportedException) { installed=new RecognizerInfo[0]; }
        foreach (var r in installed) languages.Items.Add(r.Culture.Name + " · " + r.Name);
        foreach(var model in LocalSpeech.Models)
            languages.Items.Add("Whisper · "+model.Name+" · "+(model.Size/1000000.0).ToString("F1")+" МБ + движок 9,2 МБ");
        locale.Items.AddRange(new[] { "RU","EN" }); locale.SelectedIndex=0;
        catalog.Controls.Add(locale);
        catalog.Controls.Add(ButtonFor("Скачать",delegate { Install(false); }));
        catalog.Controls.Add(ButtonFor("Импорт BIN + ZIP",delegate { Install(true); }));
        catalog.Controls.Add(ButtonFor("Удалить",delegate {
            if(job!=null || mic!=null || ModelIndex<0) return;
            var model=LocalSpeech.Models[ModelIndex];
            if(MessageBox.Show(this,"Удалить "+model.Name+" из sTools?",Text,MessageBoxButtons.YesNo)!=DialogResult.Yes) return;
            File.Delete(Path.Combine(folder,model.Name));
            ShowModel();
        }));
        languages.SelectedIndexChanged+=delegate { ShowModel(); };
        status.Text = installed.Length == 0 ? "Установите локальный распознаватель Windows Speech для русского или английского языка." :
            "Запись · " + start + "     Отмена · " + cancelKey + "\nКнопка записи открывает результат здесь.";
        var transcript=new Panel { Dock=DockStyle.Fill, BackColor=Surface, Padding=new Padding(8) };
        transcript.Controls.Add(text);
        Controls.Add(transcript);
        Controls.Add(status);
        Controls.Add(hold);
        inputs.Items.Add("Системный микрофон · Windows Speech");
        inputs.SelectedIndex = 0;
        inputs.SelectedIndexChanged += delegate { noise.Enabled = mic == null && inputs.SelectedIndex > 0; };
        if (!String.IsNullOrEmpty(Environment.GetEnvironmentVariable("ORBIT_AUDIO")))
        {
            var processing = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 40 };
            processing.Controls.Add(new Label { Text = "Шумоподавление sTools, %", AutoSize = true, Anchor = AnchorStyles.Left });
            processing.Controls.Add(noise);
            Controls.Add(processing);
            LoadInputs();
        }
        Controls.Add(inputs);
        Controls.Add(Heading("Микрофон"));
        Controls.Add(catalog);
        Controls.Add(languages);
        Controls.Add(Heading("Распознавание речи"));
        var saved=Path.Combine(folder,"preferences.txt");
        string[] values = File.Exists(saved) && new FileInfo(saved).Length<1024 ? File.ReadAllLines(saved) : new string[0];
        int index=values.Length>0 ? languages.Items.IndexOf(values[0]) : -1;
        locale.SelectedIndex=values.Length>1 && values[1]=="EN" ? 1 : 0;
        hold.Checked=hold.Enabled && values.Length>2 && values[2]=="hold";
        languages.SelectedIndex=Math.Max(0,index);
        languages.SelectedIndexChanged+=SaveChoice;
        locale.SelectedIndexChanged+=SaveChoice;
        hold.CheckedChanged+=SaveChoice;
        var actions = new FlowLayoutPanel { AutoSize=true, Padding=new Padding(0,8,0,0), Dock = DockStyle.Bottom };
        button = ButtonFor("Начать запись", delegate { Toggle(false); });
        cancel = ButtonFor("Отменить", Cancel);
        cancel.Enabled = false;
        actions.Controls.Add(button);
        actions.Controls.Add(cancel);
        actions.Controls.Add(ButtonFor("Скопировать", delegate {
            if (mic == null && job==null && text.TextLength > 0) Clipboard.SetText(text.Text);
        }));
        Controls.Add(actions);
        Hotkey(Keys.D, delegate { Toggle(true); });
        Hotkey(Keys.X, Cancel);
        indicator.DoubleClick += delegate { Reveal(); };
        Every(60, delegate {
            if (mic == null && job == null) return;
            if (target != IntPtr.Zero && Focus(window) != target) target = IntPtr.Zero;
            if (!stopping && (capturing && DateTime.UtcNow>=deadline || held && !HotkeyDown(Keys.D))) Stop();
        });
        VisibleChanged += delegate { if (!Visible) Cancel(); };
        Open();
    }
    async void LoadInputs()
    {
        try
        {
            var devices = await Task.Run((Func<VoiceInput.Endpoint[]>)VoiceInput.Devices);
            if (!IsDisposed) { inputs.Items.AddRange(devices); if (job==null && ModelIndex>=0) ShowModel(); }
        }
        catch (Exception e)
        {
            if (!IsDisposed && mic == null) status.Text = e.GetBaseException().Message + " Доступен системный микрофон.";
        }
    }
    void ReleasePipe()
    {
        var stream = pipe;
        pipe = null;
        if (stream != null) stream.Dispose();
    }
    void Stop()
    {
        if (capturing && !stopping) {
            stopping=true;
            pipe.Finish();
            return;
        }
        if (mic == null || stopping) return;
        stopping = true;
        if (pipe != null) pipe.Finish();
        else mic.RecognizeAsyncStop();
        status.Text = "Завершение распознавания…";
    }
    void Cancel()
    {
        if (job!=null) {
            target=IntPtr.Zero;
            job.Cancel();
            if (capturing) Stop();
            return;
        }
        if (mic == null || cancelled) return;
        cancelled = true;
        target = IntPtr.Zero;
        text.Clear();
        if (!stopping)
        {
            stopping = true;
            if (pipe != null) pipe.Finish();
            else mic.RecognizeAsyncCancel();
        }
    }
    void SetRecording(bool recording)
    {
        indicator.Visible = recording;
        button.Text = recording ? "Остановить запись" : "Начать запись";
        cancel.Enabled = text.ReadOnly = recording;
        inputs.Enabled = languages.Enabled = catalog.Enabled = !recording;
        hold.Enabled=!recording && EffectiveKey(Keys.D)!=Keys.None;
        noise.Enabled = !recording && inputs.SelectedIndex > 0;
    }
    void Toggle(bool hotkey)
    {
        if (mic != null || job != null) { Stop(); return; }
        if (OwnedForms.Any(f=>f.Visible)) return;
        if (languages.SelectedIndex < 0) { Reveal(); return; }
        window = GetForegroundWindow();
        target = hotkey && window != Handle ? Focus(window) : IntPtr.Zero;
        held = hotkey && hold.Checked;
        stopping = cancelled = false;
        if(ModelIndex>=0) { RecordLocal(); return; }
        var recognizer = new SpeechRecognitionEngine(installed[languages.SelectedIndex]);
        try
        {
            recognizer.LoadGrammar(new DictationGrammar());
            var endpoint = inputs.SelectedItem as VoiceInput.Endpoint;
            if (endpoint == null) recognizer.SetInputToDefaultAudioDevice();
            else
            {
                pipe = new VoiceInput(endpoint.Id, (int)noise.Value);
                recognizer.SetInputToAudioStream(pipe, new SpeechAudioFormatInfo(48000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
            }
            recognizer.SpeechRecognized += (s, e) => {
                if (mic == recognizer && !cancelled && e.Result != null)
                    text.AppendText((text.TextLength == 0 ? "" : " ") + e.Result.Text);
            };
            recognizer.RecognizeCompleted += (s, e) => {
                if (mic != recognizer) return;
                mic = null;
                SetRecording(false);
                bool failed = pipe != null && pipe.Failed;
                try { ReleasePipe(); }
                finally { recognizer.Dispose(); }
                if (cancelled || e.Cancelled) { text.Clear(); status.Text = "Запись отменена."; return; }
                if (failed)
                {
                    status.Text = "Аудиопоток sTools прерван. Проверьте микрофон и разрешения Windows.";
                    Reveal();
                    return;
                }
                Deliver(e.Error);
            };
            text.Clear();
            mic = recognizer;
            SetRecording(true);
            status.Text = "● Запись · отмена " + HotkeyLabel(Keys.X);
            recognizer.RecognizeAsync(RecognizeMode.Multiple);
        }
        catch
        {
            mic = null;
            SetRecording(false);
            try { ReleasePipe(); }
            finally { recognizer.Dispose(); }
            throw;
        }
    }
    protected override void StopModule()
    {
        if(job!=null) job.Cancel();
        var active = mic;
        mic = null;
        indicator.Dispose();
        try { ReleasePipe(); }
        finally { if (active != null) active.Dispose(); }
    }
}
#if VOICE_TEST
static class VoiceTest
{
    static void Main()
    {
        var devices = VoiceInput.Parse(@"{""Ok"":[[""in:device"",""Microphone"",10,true],[""out:device"",""Speaker"",10,false],[""in:a\""b"",""invalid"",0,false]]}");
        if (devices.Length != 1 || devices[0].Id != "in:device") throw new Exception("Invalid endpoint");
        bool rejected = false;
        try { VoiceInput.Parse(@"{""Err"":""unavailable""}"); }
        catch (IOException) { rejected = true; }
        if (!rejected) throw new Exception("Error accepted");
        if (!LocalSpeech.Asset.Allowed(new Uri(LocalSpeech.Engine.Url)) ||
            LocalSpeech.Asset.Allowed(new Uri("http://github.com/download")) ||
            LocalSpeech.Asset.Allowed(new Uri("https://hf.co.example.com/file")) ||
            LocalSpeech.Asset.Allowed(new Uri("https://user@github.com/file")) ||
            !LocalSpeech.Models.All(m=>LocalSpeech.Asset.Allowed(new Uri(m.Url)))) throw new Exception("URL policy");
        var wav=LocalSpeech.Wave(new byte[96000],96000);
        if(wav.Length!=32044 || BitConverter.ToInt32(wav,24)!=16000 || BitConverter.ToInt32(wav,40)!=32000) throw new Exception("WAV");
        try { LocalSpeech.Engine.Verify(new MemoryStream(wav)); throw new Exception("hash"); } catch(InvalidDataException) {}
        if(Environment.GetEnvironmentVariable("VOICE_TEST_ZIP")!=null) {
            string dir=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"))).FullName;
            try {
                LocalSpeech.Engine.Install(dir, Environment.GetEnvironmentVariable("VOICE_TEST_ZIP"), System.Threading.CancellationToken.None,n=>{});
                LocalSpeech.Engine.Install(dir,null,System.Threading.CancellationToken.None,n=>{throw new Exception("cache");});
                LocalSpeech.Extract(Path.Combine(dir,LocalSpeech.Engine.Name),dir);
                File.Delete(Path.Combine(dir,LocalSpeech.Engine.Name));
                if (Directory.GetFiles(dir).Length!=13 || Directory.GetFiles(dir,"*.exe").Length!=1) throw new Exception("archive");
            } finally { Directory.Delete(dir,true); }
        }
        Console.WriteLine("Voice endpoint, PCM and integrity tests passed");
    }
}
#endif
