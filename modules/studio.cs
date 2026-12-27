using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

class Tool : Orbit
{
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    static extern int mciSendString(string command, StringBuilder result, int length, IntPtr callback);
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    static extern bool mciGetErrorString(int code, StringBuilder text, int length);
    static void Mci(string command)
    {
        int error = mciSendString(command, null, 0, IntPtr.Zero);
        if (error != 0)
        {
            var message = new StringBuilder(512);
            mciGetErrorString(error, message, 512);
            throw new InvalidOperationException("Микрофон · " + message);
        }
    }
    readonly string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "sTools");
    readonly PictureBox image = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom,
                                                 BackColor = Color.FromArgb(22, 24, 28) };
    readonly Label state = new Label { Dock = DockStyle.Bottom, Height = 42, TextAlign = ContentAlignment.MiddleLeft,
                                       AutoEllipsis = true };
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint value);
    [DllImport("user32.dll")] static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint value);
    Form overlay;
    PictureBox live;
    Button overlayPause, overlayMic;
    bool muted;
    readonly System.Collections.Generic.List<long> silence = new System.Collections.Generic.List<long>();
    readonly CheckBox bake = Option("Камера в видео");
    readonly Stopwatch clock = new Stopwatch();
    readonly TrackBar seek =
        new TrackBar { Dock = DockStyle.Bottom, Height = 36, TickStyle = TickStyle.None, AutoSize = false };
    readonly ComboBox monitors = Choice(220), cameras = Choice(190), rates = Choice(92), scale = Choice(117);
    readonly CheckBox sound = Option("Микрофон"), cursor = Option("Указатель"), border = Option("Рамка");
    readonly FlowLayoutPanel captureBar = Row(), editBar = Row(), runBar = Row();
    readonly Button record, pause, play, save, area;
    readonly Timer timer = new Timer();
    readonly CoverGesture gesture = new CoverGesture();
    VideoInput video;
    Bitmap source;
    bool mic, paused, playing, exporting, hasAudio;
    volatile bool cancel;
    Project doc;
    int start, end, click, previous;
    Rectangle selection, bounds;
    bool recording
    {
        get {
            return source != null;
        }
    }
    static ComboBox Choice(int width)
    {
        return new ComboBox { Width = width, DropDownStyle = ComboBoxStyle.DropDownList,
                              Margin = new Padding(3, 8, 3, 0) };
    }
    static FlowLayoutPanel Row()
    {
        return new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, WrapContents = true };
    }
    static CheckBox Option(string label)
    {
        return new CheckBox { AutoSize = true, Text = label, Margin = new Padding(7, 11, 3, 0) };
    }
    Button Add(Control row, string title, int width, Action run)
    {
        var b = ButtonFor(title, run);
        b.AutoSize = false;
        b.Size = new Size(width, 36);
        row.Controls.Add(b);
        return b;
    }
    public Tool()
    {
        Text = "sTools · Студия записи";
        Size = new Size(942, 675);
        MinimumSize = new Size(860, 525);
        captureBar.Controls.Add(monitors);
        area = Add(captureBar, "Область", 110, Pick);
        monitors.SelectedIndexChanged += delegate
        {
            selection = Rectangle.Empty;
            area.Text = "Область";
        };
        rates.Items.AddRange(new[] { "15 к/с", "24 к/с", "30 к/с", "60 к/с" });
        rates.SelectedIndex = 2;
        cameras.Items.Add("Без камеры");
        cameras.SelectedIndex = 0;
        captureBar.Controls.AddRange(new Control[] { rates, cameras, sound, bake });
        record = Add(runBar, "Запись · " + HotkeyLabel(Keys.F10), 195, Toggle);
        pause = Add(runBar, "Пауза", 119, Pause);
        pause.Enabled = false;
        Add(runBar, "Открыть проект", 149, OpenProject);
        Add(runBar, "Папка записей", 147,
            () =>
            {
                Directory.CreateDirectory(folder);
                Process.Start("explorer.exe", "\"" + folder + "\"");
            });
        save = Add(runBar, "Экспорт…", 118, Export);
        Add(runBar, "Обновить", 103, Devices);
        save.Enabled = false;
        editBar.Dock = DockStyle.Bottom;
        play = Add(editBar, "Просмотр", 112, Play);
        Add(editBar, "Начало", 98,
            () =>
            {
                start = seek.Value;
                if (end <= start)
                    end = doc.Duration;
                Preview();
            });
        Add(editBar, "Конец", 88,
            () =>
            {
                end = seek.Value + 1;
                if (start >= end)
                    start = 0;
                Preview();
            });
        Add(editBar, "Весь ролик", 117,
            () =>
            {
                start = 0;
                end = doc.Duration;
                Preview();
            });
        scale.Items.AddRange(new[] { "Без зума", "Зум 1,3×", "Зум 1,6×", "Зум 2×" });
        scale.SelectedIndex = 1;
        cursor.Checked = true;
        editBar.Controls.AddRange(new Control[] { scale, cursor, border });
        scale.SelectedIndexChanged += delegate
        {
            Preview();
        };
        border.CheckedChanged += delegate
        {
            Preview();
        };
        cursor.CheckedChanged += delegate
        {
            Preview();
        };
        seek.Scroll += delegate
        {
            StopPlayback();
            Preview();
        };
        editBar.Enabled = seek.Enabled = false;
        Controls.AddRange(new Control[] { image, seek, editBar, state, runBar, captureBar });
        state.Text = "Выберите экран или область. Зум по кликам и рамку можно изменить перед экспортом.";
        timer.Tick += delegate
        {
            try
            {
                TickFrame();
            }
            catch (Exception e)
            {
                Finish();
                state.Text = e.Message;
            }
        };
        VisibleChanged += delegate
        {
            if (!Visible && WindowState != FormWindowState.Minimized)
            {
                StopPlayback();
                if (recording)
                    Finish();
            }
        };
        FormClosing += delegate
        {
            if (recording)
                Finish();
        };
    }
    protected override void StartModule()
    {
        Hotkey(Keys.F10, Toggle);
    }
    protected override void Open()
    {
        Reveal();
        if (!recording && monitors.Items.Count == 0)
            Devices();
    }
    protected override void StopModule()
    {
        cancel = true;
        Finish();
        timer.Dispose();
        if (doc != null && !exporting)
            doc.Dispose();
    }
    void Devices()
    {
        if (recording || exporting)
            return;
        monitors.Items.Clear();
        int i = 0;
        foreach (var s in Screen.AllScreens)
            monitors.Items.Add("Экран " + (++i) + "   ·   " + s.Bounds.Width + " × " + s.Bounds.Height);
        if (i > 0)
            monitors.SelectedIndex = 0;
        cameras.Items.Clear();
        cameras.Items.Add("Без камеры");
        cameras.SelectedIndex = 0;
        if (Environment.OSVersion.Platform == PlatformID.Win32NT)
        {
            try
            {
                cameras.Items.AddRange(VideoInput.Names().ToArray());
            }
            catch (Exception ex)
            {
                state.Text = "Камера недоступна. Можно записывать экран. " + ex.Message;
            }
        }
    }
    void Pick()
    {
        if (!selection.IsEmpty)
        {
            selection = Rectangle.Empty;
            area.Text = "Область";
            return;
        }
        using (var pane = new Selector())
        {
            if (pane.ShowDialog(this) != DialogResult.OK)
                return;
            selection = pane.Chosen;
            area.Text = "Сбросить";
            state.Text = "Область " + selection;
        }
    }
    void Toggle()
    {
        if (exporting || !Enabled)
            return;
        if (recording)
        {
            Finish();
            Reveal();
            return;
        }
        if (!Visible)
        {
            Open();
            state.Text = "Проверьте источник. Для начала нажмите «Запись».";
            return;
        }
        if (monitors.SelectedIndex < 0 || monitors.SelectedIndex >= Screen.AllScreens.Length)
        {
            Devices();
            return;
        }
        StopPlayback();
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".strec");
        bounds = selection.IsEmpty ? Screen.AllScreens[monitors.SelectedIndex].Bounds : selection;
        if (!SystemInformation.VirtualScreen.Contains(bounds))
            throw new InvalidOperationException("Заново выберите экран.");
        int fps = new[] { 15, 24, 30, 60 }[rates.SelectedIndex];
        double ratio = Math.Min(1, Math.Min(1920.0 / bounds.Width, 1080.0 / bounds.Height));
        int width = (int)(bounds.Width * ratio) & ~1, height = (int)(bounds.Height * ratio) & ~1;
        if (width < 16 || height < 16)
            throw new InvalidOperationException("Выберите область поменьше по ширине или побольше по высоте.");
        try
        {
            muted = false;
            silence.Clear();
            source = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb);
            if (cameras.SelectedIndex > 0)
            {
                video = new VideoInput(cameras.SelectedIndex - 1, fps);
                gesture.Reset();
            }
            if (sound.Checked)
            {
                Mci("open new type waveaudio alias stoolsMic");
                mic = true;
                Mci("set stoolsMic time format milliseconds");
                Mci("set stoolsMic format tag pcm channels 1 samplespersec 44100 bitspersample 16 alignment 2 " +
                    "bytespersec 88200");
            }
            var next = new Project(file, width, height, fps);
            if (doc != null)
                doc.Dispose();
            doc = next;
            if (mic)
            {
                Mci("record stoolsMic");
                hasAudio = true;
            }
            click = -fps * 3;
            previous = 0;
            paused = false;
            captureBar.Enabled = editBar.Enabled = seek.Enabled = save.Enabled = false;
            pause.Enabled = true;
            record.Text = "Стоп · " + HotkeyLabel(Keys.F10);
            Text = "● Запись экрана · sTools";
            SetImage(null);
            WindowState = FormWindowState.Minimized;
            ShowOverlay();
            clock.Restart();
            timer.Interval = Math.Max(10, 500 / fps);
            timer.Start();
        }
        catch
        {
            Finish();
            throw;
        }
    }
    void ShowOverlay()
    {
        var panel = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Surface,
                                        ForeColor = Ink, Padding = new Padding(6) };
        if (video != null)
        {
            live = new PictureBox { Size = new Size(108, 66), BackColor = Color.Black,
                                    SizeMode = PictureBoxSizeMode.Zoom };
            panel.Controls.Add(live);
        }
        overlayPause = Add(panel, "Пауза", 144, Pause);
        if (mic)
        {
            overlayMic = Add(panel, "Микр. вкл", 128, delegate {
                if (!paused)
                    Mci(muted ? "resume stoolsMic" : "pause stoolsMic");
                silence.Add(clock.ElapsedMilliseconds);
                muted = !muted;
                overlayMic.Text = muted ? "Микр. выкл" : "Микр. вкл";
            });
        }
        Add(panel, "Стоп", 94, Toggle);
        overlay = new Form { FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false, TopMost = true,
                             StartPosition = FormStartPosition.Manual, Font = Font, BackColor = Surface,
                             AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        overlay.Controls.Add(panel);
        overlay.Location = new Point(bounds.Left + 14, bounds.Top + 14);
        uint affinity;
        if (!SetWindowDisplayAffinity(overlay.Handle, 0x11) ||
            !GetWindowDisplayAffinity(overlay.Handle, out affinity) || affinity != 0x11)
        {
            CloseOverlay();
            return;
        }
        overlay.FormClosing += delegate(object sender, FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing && recording)
            {
                e.Cancel = true;
                BeginInvoke((Action)Toggle);
            }
        };
        overlay.Show();
    }
    void CloseOverlay()
    {
        if (live != null && live.Image != null)
            live.Image.Dispose();
        if (overlay != null)
            overlay.Dispose();
        overlay = null;
        overlayPause = overlayMic = null;
        live = null;
    }
    void Pause()
    {
        if (!recording)
            return;
        if (mic && !muted)
            Mci(paused ? "resume stoolsMic" : "pause stoolsMic");
        paused = !paused;
        if (paused)
        {
            timer.Stop();
            clock.Stop();
        }
        else
        {
            clock.Start();
            timer.Start();
            WindowState = FormWindowState.Minimized;
        }
        pause.Text = paused ? "Продолжить" : "Пауза";
        if (overlayPause != null) overlayPause.Text = pause.Text;
        Text = paused ? "Пауза · sTools" : "● Запись экрана · sTools";
    }
    void TickFrame()
    {
        if (playing)
        {
            if (seek.Value + 1 >= end)
            {
                StopPlayback();
                return;
            }
            seek.Value++;
            Preview();
            return;
        }
        if (!recording || paused)
            return;
        int n = (int)(clock.ElapsedMilliseconds * doc.Fps / 1000);
        if (n < doc.Duration)
            return;
        if (n > doc.Fps * 3600 * 4)
        {
            Finish();
            Reveal();
            return;
        }
        using (var g = Graphics.FromImage(source))
            g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
        var pointer = Cursor.Position;
        int pressed = (Down(Keys.LButton) || Down(Keys.RButton)) ? 1 : 0;
        if (pressed != 0 && previous == 0 && bounds.Contains(pointer))
            click = n;
        previous = pressed;
        Point relative = new Point((pointer.X - bounds.X) * doc.Width / bounds.Width,
                                   (pointer.Y - bounds.Y) * doc.Height / bounds.Height);
        using (var scaled = source.Width == doc.Width && source.Height == doc.Height
                            ? null : new Bitmap(doc.Width, doc.Height))
        {
            var frame = scaled ?? source;
            using (var g = Graphics.FromImage(frame))
            {
                g.InterpolationMode = InterpolationMode.Bilinear;
                if (scaled != null)
                    g.DrawImage(source, 0, 0, frame.Width, frame.Height);
                if (video != null || (bake.Checked && cameras.SelectedIndex > 0))
                {
                    int w = frame.Width / 5, h = Math.Min(frame.Height / 3, w * 3 / 4);
                    var box = new Rectangle(frame.Width - w - 12, frame.Height - h - 12, w, h);
                    if (bake.Checked) g.FillRectangle(Brushes.Black, box);
                    if (video != null)
                        using (var cam = video.Frame())
                        {
                            if (cam != null && gesture.Covered(cam))
                            {
                                video.Dispose();
                                video = null;
                                if (live != null && live.Image != null)
                                {
                                    live.Image.Dispose();
                                    live.Image = null;
                                }
                            }
                            else if (cam != null)
                            {
                                int cw = Math.Min(w, h * cam.Width / cam.Height),
                                    ch = Math.Min(h, w * cam.Height / cam.Width);
                                if (live != null && n % Math.Max(1, doc.Fps / 15) == 0)
                                {
                                    var old = live.Image;
                                    live.Image = new Bitmap(cam, cw, ch);
                                    if (old != null) old.Dispose();
                                }
                                if (bake.Checked) g.DrawImage(cam, box.Left + (w - cw) / 2, box.Top + (h - ch) / 2, cw, ch);
                            }
                        }
                }
            }
            if (!doc.Add(n, relative, click, Project.Jpeg(frame)))
            {
                Finish();
                Reveal();
                state.Text = "Достигнут лимит проекта 1,98 ГБ. Выберите отрезок для экспорта.";
                return;
            }
        }
        state.Text = "● " + clock.Elapsed.ToString(@"hh\:mm\:ss") + "   ·   " + doc.Width + " × " + doc.Height +
                     "   ·   Стоп по " + HotkeyLabel(Keys.F10);
    }
    void Finish()
    {
        StopPlayback();
        if (!recording)
            return;
        timer.Stop();
        clock.Stop();
        CloseOverlay();
        if (muted)
            silence.Add(clock.ElapsedMilliseconds);
        source.Dispose();
        source = null;
        string failure = null;
        if (video != null)
        {
            try
            {
                video.Dispose();
            }
            catch (COMException e)
            {
                failure = e.Message;
            }
            finally
            {
                video = null;
            }
        }
        if (mic)
        {
            try
            {
                if (hasAudio)
                    Mci("stop stoolsMic");
                if (hasAudio && doc != null && doc.Count > 0)
                {
                    string wav = Path.ChangeExtension(doc.Name, ".wav");
                    if (silence.Count == 0)
                        Mci("save stoolsMic \"" + wav + "\"");
                    else
                    {
                        string temp = wav + ".raw.wav";
                        Mci("save stoolsMic \"" + temp + "\"");
                        using (var input = File.OpenRead(temp))
                        using (var output = File.Create(wav))
                            Movie.InsertSilence(input, output, silence);
                        File.Delete(temp);
                    }
                }
            }
            catch (Exception e)
            {
                failure = e.Message;
            }
            finally
            {
                mic = hasAudio = false;
                try
                {
                    Mci("close stoolsMic");
                }
                catch (InvalidOperationException e)
                {
                    failure = e.Message;
                }
            }
        }
        Text = "sTools · Студия записи";
        captureBar.Enabled = true;
        record.Text = "Запись · " + HotkeyLabel(Keys.F10);
        pause.Text = "Пауза";
        pause.Enabled = false;
        Setup();
        if (failure != null)
            state.Text = failure;
    }
    void Setup()
    {
        bool ok = doc != null && doc.Count > 0;
        save.Enabled = seek.Enabled = editBar.Enabled = ok;
        if (ok)
        {
            start = 0;
            end = doc.Duration;
            seek.Minimum = 0;
            seek.Maximum = end - 1;
            seek.Value = 0;
            Preview();
        }
    }
    void OpenProject()
    {
        if (recording || exporting)
            return;
        StopPlayback();
        using (var dialog = new OpenFileDialog { InitialDirectory = folder, Filter = "Проекты sTools|*.strec" })
        {
            if (dialog.ShowDialog(this) != DialogResult.OK)
                return;
            var next = new Project(dialog.FileName);
            if (next.Count == 0)
            {
                next.Dispose();
                throw new InvalidDataException("Нет записанных кадров");
            }
            if (doc != null)
                doc.Dispose();
            doc = next;
            Setup();
        }
    }
    void Play()
    {
        if (playing)
        {
            StopPlayback();
            return;
        }
        if (seek.Value < start || seek.Value >= end - 1)
            seek.Value = start;
        Preview();
        timer.Interval = 1000 / doc.Fps;
        playing = true;
        play.Text = "Стоп";
        timer.Start();
    }
    void StopPlayback()
    {
        if (playing)
        {
            timer.Stop();
            playing = false;
            play.Text = "Просмотр";
        }
    }
    int ZoomValue
    {
        get {
            return new[] { 100, 130, 160, 200 }[scale.SelectedIndex];
        }
    }
    void SetImage(Bitmap b)
    {
        var old = image.Image;
        image.Image = b;
        if (old != null)
            old.Dispose();
    }
    void Preview()
    {
        if (doc == null || recording || exporting || doc.Count == 0)
            return;
        SetImage(doc.Render(seek.Value, ZoomValue, cursor.Checked, border.Checked));
        state.Text =
            String.Format("{0:0.00} с   ·   Отрезок  {1:0.00} — {2:0.00} с   ·   {3}", (double)seek.Value / doc.Fps,
                          (double)start / doc.Fps, (double)end / doc.Fps, doc.Name);
    }
    async void Export()
    {
        if (exporting)
        {
            cancel = true;
            return;
        }
        StopPlayback();
        bool mp4;
        string path;
        try
        {
            Directory.CreateDirectory(folder);
            using (var dialog = new SaveFileDialog { Title = "Экспорт отрезка", InitialDirectory = folder,
                                                     FileName = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"),
                                                     Filter = "MP4 · H.264 / AAC|*.mp4|AVI · MJPEG / PCM|*.avi",
                                                     AddExtension = true, OverwritePrompt = false })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK || recording || exporting)
                    return;
                mp4 = dialog.FilterIndex == 1;
                path = Path.ChangeExtension(dialog.FileName, mp4 ? ".mp4" : ".avi");
                if (File.Exists(path))
                {
                    state.Text = "Файл уже существует. Выберите новое имя.";
                    return;
                }
            }
        }
        catch (Exception e)
        {
            state.Text = e.Message;
            return;
        }
        cancel = false;
        exporting = true;
        var zoom = ZoomValue;
        bool pointer = cursor.Checked, edge = border.Checked;
        save.Text = "Отменить";
        seek.Enabled = editBar.Enabled = record.Enabled = captureBar.Enabled = false;
        try
        {
            Action<int> progress = p => BeginInvoke((Action)(() => state.Text = "Экспорт · " + p + " %"));
            await Task.Run(() =>
                           {
                               if (mp4)
                                   Mp4.Export(doc, path, start, end, zoom, pointer, edge, progress, () => cancel);
                               else
                                   doc.Export(path, start, end, zoom, pointer, edge, progress, () => cancel);
                           });
            state.Text = "Сохранено · " + path;
        }
        catch (OperationCanceledException)
        {
            state.Text = "Экспорт отменён";
        }
        catch (Exception e)
        {
            state.Text = (mp4 ? "MP4 недоступен. Попробуйте AVI. " : "Не удалось экспортировать. ") + e.Message;
        }
        finally
        {
            exporting = false;
            save.Text = "Экспорт…";
            seek.Enabled = editBar.Enabled = record.Enabled = captureBar.Enabled = true;
        }
    }
}
sealed class Selector : Form
{
    Point anchor;
    public Rectangle Chosen;
    public Selector()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = SystemInformation.VirtualScreen;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        Opacity = .45;
        BackColor = Color.Black;
        Cursor = Cursors.Cross;
        KeyDown += (s, e) =>
        {
            if (e.KeyCode == Keys.Escape)
                Close();
        };
        MouseDown += (s, e) =>
        {
            if (e.Button == MouseButtons.Left)
                anchor = e.Location;
            else
                Close();
        };
        MouseMove += (s, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                Chosen = new Rectangle(Math.Min(anchor.X, e.X), Math.Min(anchor.Y, e.Y), Math.Abs(anchor.X - e.X),
                                       Math.Abs(anchor.Y - e.Y));
                Invalidate();
            }
        };
        MouseUp += (s, e) =>
        {
            if (Chosen.Width >= 64 && Chosen.Height >= 64)
            {
                Chosen.Offset(Left, Top);
                DialogResult = DialogResult.OK;
            }
            else
                Close();
        };
        Paint += (s, e) =>
        { e.Graphics.FillRectangle(Brushes.OrangeRed, Chosen); };
    }
}
