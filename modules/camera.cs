using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;
using System.Diagnostics;
using System.Threading.Tasks;

class Tool : Orbit
{
    readonly ComboBox devices = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 295 };
    readonly ComboBox properties = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 155 };
    readonly PictureBox image =
        new PictureBox { BackColor = Color.Black, Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom };
    readonly Label state = new Label { Dock = DockStyle.Bottom, Height = 46, TextAlign = ContentAlignment.MiddleLeft };
    readonly CheckBox mirror = Check("Зеркало", true), gesture = Check("Закрыть ладонью", true),
                      light = Check("Слабый свет", false);
    readonly FlowLayoutPanel hardware = Bar();
    readonly CheckBox gpu = Check("GPU · шум и резкость", false);
    readonly Label gpuState = new Label { AutoSize = true, Margin = new Padding(8, 10, 5, 0) };
    readonly Label range = new Label { AutoSize = true, Margin = new Padding(6, 10, 5, 0) };
    readonly Button snapshot, refresh;
    GpuEnhance accelerator;
    bool processing;
    string empty = "Камера выключена";
    readonly CoverGesture detector = new CoverGesture();
    readonly Button connect, privacy, zoomLabel, adjust;
    readonly Stopwatch startup = new Stopwatch();
    int rotation, zoom = 100;
    VideoInput video;
    Timer timer;
    static FlowLayoutPanel Bar()
    {
        return new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, WrapContents = true };
    }
    static CheckBox Check(string text, bool value)
    {
        return new CheckBox { Text = text, Checked = value, AutoSize = true, Margin = new Padding(9, 10, 5, 0) };
    }
    Button Add(Control row, string name, int width, Action run)
    {
        var b = ButtonFor(name, run);
        b.AutoSize = false;
        b.Width = width;
        b.Height = 36;
        row.Controls.Add(b);
        return b;
    }
    public Tool()
    {
        Text = "sTools · Камера";
        Size = new Size(920, 690);
        MinimumSize = new Size(720, 580);
        var input = Bar();
        var tools = Bar();
        devices.Margin = properties.Margin = new Padding(4, 8, 4, 0);
        input.Controls.Add(devices);
        refresh = Add(input, "Обновить", 106, RefreshDevices);
        connect = Add(input, "Включить", 112, Toggle);
        privacy =
            Add(input, EffectiveKey(Keys.F9) == Keys.None ? "Чёрный кадр" : "Чёрный кадр · " + HotkeyLabel(Keys.F9),
                250, Black);
        privacy.Enabled = false;
        connect.Enabled = false;
        tools.Controls.AddRange(new Control[] { mirror, light, gesture });
        Add(tools, "Поворот", 96, () => rotation = (rotation + 1) % 4);
        zoomLabel = Add(tools, "100 %", 85,
                        () =>
                        {
                            zoom = zoom >= 200 ? 100 : zoom + 25;
                            zoomLabel.Text = zoom + " %";
                        });
        snapshot = Add(tools, "Снимок", 100, Snapshot);
        snapshot.Enabled = false;
        var filters = Bar();
        filters.Controls.AddRange(new Control[] { gpu, gpuState });
        gpuState.Text = "Фильтр выключен. Нужен Direct3D 11.";
        gpu.CheckedChanged += delegate
        {
            if (!gpu.Checked)
            {
                if (accelerator != null)
                {
                    accelerator.Dispose();
                    accelerator = null;
                }
                gpuState.Text = "Фильтр выключен";
            }
            else
                gpuState.Text = "Проверка при получении кадра…";
        };
        if (Environment.OSVersion.Platform != PlatformID.Win32NT)
        {
            gpu.Enabled = false;
            gpuState.Text = "Фильтр недоступен. Требуется Direct3D 11 в Windows.";
        }
        hardware.Controls.Add(properties);
        Add(hardware, "−", 48, () => Change(-1));
        adjust = Add(hardware, "Авто", 142, () => Change(0));
        Add(hardware, "+", 48, () => Change(1));
        Add(hardware, "Сброс", 97, () => Change(2));
        hardware.Controls.Add(range);
        hardware.Visible = false;
        properties.SelectedIndexChanged += delegate
        {
            ShowValue();
        };
        Controls.AddRange(new Control[] { image, state, hardware, filters, tools, input });
        image.Paint += EmptyPreview;
        Resize += delegate
        {
            if (WindowState == FormWindowState.Minimized && video != null)
                Disconnect();
        };
        VisibleChanged += delegate
        {
            if (!Visible)
                Disconnect();
        };
        state.Text = "Камера выключена. При закрытии окна устройство освобождается.";
    }
    void EmptyPreview(object sender, PaintEventArgs e)
    {
        if (image.Image != null || image.Height < 90 || image.Width < 120)
            return;
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        int x = image.Width / 2, y = image.Height / 2 - 24;
        using (var line = new Pen(Color.FromArgb(160, 166, 178), 2))
        {
            g.DrawRectangle(line, x - 25, y - 15, 37, 30);
            g.DrawPolygon(line, new Point[] { new Point(x + 12, y - 6), new Point(x + 26, y - 15),
                                              new Point(x + 26, y + 15), new Point(x + 12, y + 6) });
            if (video == null)
                g.DrawLine(line, x - 26, y - 23, x + 26, y + 23);
        }
        TextRenderer.DrawText(g, empty, Font, new Rectangle(10, y + 32, image.Width - 20, 48), Color.Gainsboro,
                              TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak);
    }
    protected override void StartModule()
    {
        Hotkey(Keys.F9, Black);
    }
    protected override void Open()
    {
        Reveal();
        if (video == null)
            RefreshDevices();
    }
    protected override void StopModule()
    {
        Disconnect();
    }
    void RefreshDevices()
    {
        if (video != null)
            return;
        string selected = devices.SelectedItem as string;
        devices.Items.Clear();
        connect.Enabled = false;
        try
        {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                devices.Items.AddRange(VideoInput.Names().ToArray());
            if (devices.Items.Count > 0)
            {
                devices.SelectedIndex =
                    selected != null && devices.Items.Contains(selected) ? devices.Items.IndexOf(selected) : 0;
                connect.Enabled = true;
                empty = "Готово к подключению";
                state.Text = "Выберите устройство и нажмите «Включить».";
            }
            else
            {
                empty = "Камеры не найдены";
                state.Text = "Подключите камеру, разрешите доступ в Windows и нажмите «Обновить».";
            }
        }
        catch (Exception ex)
        {
            empty = "Не удалось получить список камер";
            state.Text = ex.Message;
        }
        image.Invalidate();
    }
    void ShowValue()
    {
        var v = properties.SelectedItem as VideoInput.Setting;
        if (v == null)
            return;
        range.Text = v.Min + " … " + v.Max + "   ·   шаг " + v.Step;
        adjust.Text = (v.Auto ? "Авто · " : "") + v.Current + (v.SupportsAuto && !v.Auto ? " / Авто" : "");
    }
    void Change(int mode)
    {
        var v = properties.SelectedItem as VideoInput.Setting;
        if (v == null)
            return;
        if (mode == 0 && !v.SupportsAuto)
        {
            state.Text = "Автоматический режим этого параметра не поддерживается.";
            return;
        }
        v.Apply(mode == 2 ? v.Default : Math.Min(v.Max, Math.Max(v.Min, v.Current + mode * v.Step)),
                mode == 0 && !v.Auto);
        ShowValue();
    }
    void SetImage(Bitmap b)
    {
        var old = image.Image;
        image.Image = b;
        if (old != null)
            old.Dispose();
    }
    void Toggle()
    {
        if (video != null)
        {
            Disconnect();
            state.Text = "Камера выключена.";
            return;
        }
        if (devices.SelectedIndex < 0)
        {
            RefreshDevices();
            return;
        }
        try
        {
            video = new VideoInput(devices.SelectedIndex);
            devices.Enabled = refresh.Enabled = false;
            privacy.Enabled = true;
            empty = "Подключение…";
            image.Invalidate();
            connect.Text = "Отключить";
            properties.Items.Clear();
            properties.Items.AddRange(video.Controls().ToArray());
            if (properties.Items.Count > 0)
            {
                properties.SelectedIndex = 0;
                hardware.Visible = true;
            }
            state.Text = "Подключение…";
            startup.Restart();
            detector.Reset();
            timer = Every(40, TickFrame);
        }
        catch (Exception e)
        {
            Disconnect();
            state.Text = "Не удалось открыть камеру. Проверьте доступ и занятость устройства. " + e.Message;
        }
    }
    void Black()
    {
        if (video == null)
            return;
        Disconnect();
        state.Text = "Чёрный кадр. Камера освобождена. Для возврата нажмите «Включить».";
    }
    void Disconnect()
    {
        if (timer != null)
        {
            timer.Dispose();
            timer = null;
        }
        var device = video;
        video = null;
        empty = "Камера выключена";
        privacy.Enabled = snapshot.Enabled = false;
        refresh.Enabled = true;
        if (accelerator != null)
        {
            accelerator.Dispose();
            accelerator = null;
        }
        if (gpu.Checked)
            gpuState.Text = "Фильтр включится при следующем подключении";
        SetImage(null);
        image.BackColor = Color.Black;
        image.Refresh();
        hardware.Visible = false;
        properties.Items.Clear();
        devices.Enabled = true;
        connect.Text = "Включить";
        if (device != null)
            device.Dispose();
    }
    async void TickFrame()
    {
        if (processing || video == null)
            return;
        processing = true;
        var session = video;
        Bitmap frame = null;
        GpuEnhance filter = null;
        try
        {
            using (var src = session.Frame())
            {
                if (src == null)
                {
                    if (startup.ElapsedMilliseconds > 5000)
                        throw new TimeoutException("Нет кадров 5 секунд.");
                    return;
                }
                startup.Restart();
                if (gesture.Checked && detector.Covered(src))
                {
                    Black();
                    return;
                }
                bool useGpu = gpu.Checked, flip = mirror.Checked, gamma = light.Checked;
                int angle = rotation, magnify = zoom;
                filter = accelerator;
                accelerator = null;
                string failure = null;
                await Task.Run(delegate {
                    frame = CoverGesture.Transform(src, flip, angle, magnify, gamma);
                    if (!useGpu)
                        return;
                    try
                    {
                        if (filter == null)
                            filter = new GpuEnhance();
                        filter.Apply(frame);
                    }
                    catch (Exception ex)
                    {
                        failure = ex.GetBaseException().Message;
                    }
                });
                if (session != video || IsDisposed)
                    return;
                if (useGpu && gpu.Checked)
                {
                    if (failure == null)
                    {
                        accelerator = filter;
                        filter = null;
                        gpuState.Text = "Direct3D 11 · сглаживание шума с сохранением контуров";
                    }
                    else
                    {
                        gpu.Checked = false;
                        gpu.Enabled = false;
                        gpuState.Text = "GPU недоступен · " + failure;
                    }
                }
                SetImage(frame);
                frame = null;
                snapshot.Enabled = true;
                state.Text = "Просмотр только в sTools   ·   " + image.Image.Width + " × " + image.Image.Height +
                             (gesture.Checked ? "   ·   Для отключения закройте объектив ладонью." : "");
            }
        }
        catch (Exception e)
        {
            if (session == video && !IsDisposed)
            {
                Disconnect();
                state.Text = "Поток остановлен. " + e.Message;
            }
        }
        finally
        {
            if (filter != null)
                filter.Dispose();
            if (frame != null)
                frame.Dispose();
            processing = false;
        }
    }
    void Snapshot()
    {
        if (image.Image == null)
        {
            state.Text = "Сначала включите камеру.";
            return;
        }
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "sTools");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".png");
        image.Image.Save(file, ImageFormat.Png);
        state.Text = file;
    }
}
