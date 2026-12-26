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

class Tool : Orbit
{
    readonly ComboBox languages = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList,
        ForeColor = Ink, BackColor = Surface };
    readonly TextBox text = new TextBox { Dock = DockStyle.Fill, Multiline = true, BackColor = Surface,
        ForeColor = Ink, ScrollBars = ScrollBars.Vertical };
    readonly Label status = new Label { Dock = DockStyle.Top, Height = 60 };
    readonly CheckBox hold = new CheckBox { Text = "Удерживать Ctrl + Alt + D для записи", Dock = DockStyle.Top, Height = 38 };
    readonly NotifyIcon indicator = new NotifyIcon { Icon = SystemIcons.Information, Text = "sTools · идёт запись · Ctrl + Alt + X отменяет" };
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

    protected override void StartModule()
    {
        Text = "Диктовка · Ctrl + Alt + D";
        Padding = new Padding(18);
        MinimumSize = new Size(640, 480);
        Size = new Size(720, 560);
        installed = SpeechRecognitionEngine.InstalledRecognizers()
            .Where(r => r.Culture.TwoLetterISOLanguageName == "ru" || r.Culture.TwoLetterISOLanguageName == "en").ToArray();
        foreach (var r in installed) languages.Items.Add(r.Culture.Name + " · " + r.Name);
        if (languages.Items.Count > 0) languages.SelectedIndex = 0;
        status.Text = installed.Length == 0 ? "Установите локальный распознаватель Windows Speech для русского или английского языка." :
            "В поле ввода нажмите Ctrl + Alt + D. Отмена — Ctrl + Alt + X.\nКнопка записи открывает результат здесь.";
        Controls.Add(text);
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
        Controls.Add(languages);
        var actions = new FlowLayoutPanel { Height = 60, Dock = DockStyle.Bottom };
        button = ButtonFor("Начать запись", delegate { Toggle(false); });
        cancel = ButtonFor("Отменить", Cancel);
        cancel.Enabled = false;
        actions.Controls.Add(button);
        actions.Controls.Add(cancel);
        actions.Controls.Add(ButtonFor("Скопировать", delegate {
            if (mic == null && text.TextLength > 0) Clipboard.SetText(text.Text);
        }));
        Controls.Add(actions);
        Hotkey(Keys.D, delegate { Toggle(true); });
        Hotkey(Keys.X, Cancel);
        indicator.DoubleClick += delegate { Reveal(); };
        Every(60, delegate {
            if (mic == null || stopping) return;
            if (target != IntPtr.Zero && Focus(window) != target) target = IntPtr.Zero;
            if (held && !(Down(Keys.ControlKey) && Down(Keys.Menu) && Down(Keys.D))) Stop();
        });
        VisibleChanged += delegate { if (!Visible) Cancel(); };
        Open();
    }
    async void LoadInputs()
    {
        try
        {
            var devices = await Task.Run((Func<VoiceInput.Endpoint[]>)VoiceInput.Devices);
            if (!IsDisposed) inputs.Items.AddRange(devices);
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
        if (mic == null || stopping) return;
        stopping = true;
        if (pipe != null) pipe.Finish();
        else mic.RecognizeAsyncStop();
        status.Text = "Завершение распознавания…";
    }
    void Cancel()
    {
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
        inputs.Enabled = languages.Enabled = hold.Enabled = !recording;
        noise.Enabled = !recording && inputs.SelectedIndex > 0;
    }
    void Toggle(bool hotkey)
    {
        if (mic != null) { Stop(); return; }
        if (languages.SelectedIndex < 0) { Reveal(); return; }
        window = GetForegroundWindow();
        target = hotkey && window != Handle ? Focus(window) : IntPtr.Zero;
        held = hotkey && hold.Checked;
        stopping = cancelled = false;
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
                IntPtr ignored;
                if (e.Error == null && text.TextLength > 0 && target != IntPtr.Zero &&
                    Focus(window) == target && GetForegroundWindow() == window &&
                    SendMessageTimeout(target, 0xC2, new IntPtr(1), text.Text, 2, 300, out ignored) != IntPtr.Zero)
                {
                    status.Text = "Текст передан исходному полю.";
                    return;
                }
                status.Text = e.Error != null ? e.Error.Message : text.TextLength == 0 ?
                    "Речь не распознана." : "Предпросмотр. Проверьте текст перед копированием.";
                Reveal();
            };
            text.Clear();
            mic = recognizer;
            SetRecording(true);
            status.Text = "● Запись · Ctrl + Alt + X для отмены";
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
        Console.WriteLine("Voice input filter tests passed");
    }
}
#endif
