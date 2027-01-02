using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Web.Script.Serialization;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace TimerApp
{
    internal static class NativeMethods
    {
        public const int WM_NCCALCSIZE = 0x0083;
        public const int WM_NCHITTEST = 0x0084;
        public const int WM_NCLBUTTONDOWN = 0x00A1;
        public const int HTCAPTION = 2;
        public const int HTCLIENT = 1;

        public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        public const int DWMWCP_ROUND = 2;

        public static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new IntPtr(-4);

        [StructLayout(LayoutKind.Sequential)]
        public struct MARGINS
        {
            public int Left;
            public int Right;
            public int Top;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        public static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        public static extern IntPtr SetProcessDpiAwarenessContext(IntPtr value);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("dwmapi.dll")]
        public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("dwmapi.dll")]
        public static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);
    }

    internal sealed class WindowSettings
    {
        public int? x { get; set; }
        public int? y { get; set; }
        public bool topMost { get; set; }
        public bool miniMode { get; set; }
        public string theme { get; set; }
    }

    internal sealed partial class TimerForm : Form
    {
        private const int NormalLogicalWidth = 416;
        private const int NormalLogicalHeight = 720;
        private const int MiniLogicalWidth = 340;
        private const int MiniLogicalHeight = 74;

        private readonly string _wwwDir;
        private readonly string _dataPath;
        private readonly string _windowPath;
        private readonly string _userDataDir;
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };

        private WebView2 _webView;
        private bool _hideAfterWebView;
        private const int WebViewAborted = unchecked((int)0x80004004);
        private NotifyIcon _notifyIcon;
        private ContextMenuStrip _trayMenu;
        private ToolStripMenuItem _menuToggleVisibility;
        private ToolStripMenuItem _menuStartPause;
        private ToolStripMenuItem _menuStop;
        private ToolStripMenuItem _menuMiniMode;
        private ToolStripMenuItem _menuTopMost;

        private Icon _baseAppIcon;
        private Icon _dynamicTrayIcon;
        private WindowSettings _winSettings;

        private bool _isReadyForPositionSave;
        private bool _allowRealExit;
        private bool _closing;
        private bool _miniMode;
        private bool _normalTopMost;
        private string _currentTheme = "light";

        private string _trayStatus = "idle";
        private string _lastTrayIconKey;
        private string _lastTrayTooltip;

        public TimerForm(string appDir, string profile)
        {
            _wwwDir = Path.Combine(appDir, "www");
            _dataPath = Path.Combine(profile, "data.json");
            _windowPath = Path.Combine(profile, "window.json");
            _userDataDir = Path.Combine(profile, ".webview2");

            _winSettings = LoadWindowSettings();
            _currentTheme = _winSettings.theme == "dark" ? "dark" : "light";
            _normalTopMost = _winSettings.topMost;
            _miniMode = false;

            Text = "Трекер времени";
            FormBorderStyle = FormBorderStyle.Sizable;
            ControlBox = false;
            MaximizeBox = false;
            MinimizeBox = true;
            ShowInTaskbar = true;
            StartPosition = FormStartPosition.Manual;
            TopMost = _miniMode ? true : _normalTopMost;
            BackColor = GetThemeColor(_currentTheme);

            string icoPath = Path.Combine(appDir, "src", "app.ico");
            if (File.Exists(icoPath))
            {
                try { _baseAppIcon = new Icon(icoPath); } catch { }
            }
            if (_baseAppIcon == null)
            {
                try { _baseAppIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            }
            if (_baseAppIcon != null)
            {
                Icon = _baseAppIcon;
            }

            ApplyInitialSizeAndPosition();
            InitForkPanels(profile);
            InitNotifyIcon();

            Shown += (s, e) =>
            {
                ApplyDwmEffects();
                _isReadyForPositionSave = true;
                BeginInvoke(new Action(InitWebView));
            };
            LocationChanged += (s, e) =>
            {
                if (_isReadyForPositionSave && Visible && WindowState == FormWindowState.Normal)
                {
                    _winSettings.x = Left;
                    _winSettings.y = Top;
                }
            };
            FormClosing += (s, e) =>
            {
                if (!_allowRealExit && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    HideToTray();
                    return;
                }

                _closing = true;
                SaveWindowSettings();
                DisposeForkPanels();
                CleanupTrayResources();
            };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyDwmEffects();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == NativeMethods.WM_NCCALCSIZE && m.WParam != IntPtr.Zero)
            {
                // Убираем стандартную рамку и заголовок, сохраняя DWM-тень и скруглённые углы Windows 11
                m.Result = IntPtr.Zero;
                return;
            }
            if (m.Msg == NativeMethods.WM_NCHITTEST)
            {
                m.Result = (IntPtr)NativeMethods.HTCLIENT;
                return;
            }
            base.WndProc(ref m);
        }

        private void ApplyDwmEffects()
        {
            if (!IsHandleCreated) return;
            try
            {
                int roundPref = NativeMethods.DWMWCP_ROUND;
                NativeMethods.DwmSetWindowAttribute(
                    Handle,
                    NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE,
                    ref roundPref,
                    Marshal.SizeOf(typeof(int))
                );

                int darkMode = _currentTheme == "dark" ? 1 : 0;
                NativeMethods.DwmSetWindowAttribute(
                    Handle,
                    NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE,
                    ref darkMode,
                    Marshal.SizeOf(typeof(int))
                );

                var margins = new NativeMethods.MARGINS { Left = 0, Right = 0, Top = 1, Bottom = 0 };
                NativeMethods.DwmExtendFrameIntoClientArea(Handle, ref margins);
            }
            catch
            {
                // На старых сборках Windows DWM-атрибут может отсутствовать
            }
        }

        private static Color GetThemeColor(string theme)
        {
            return theme == "dark"
                ? Color.FromArgb(30, 32, 39)
                : Color.FromArgb(237, 234, 228);
        }

        private float GetDpiScale()
        {
            try
            {
                using (Graphics g = CreateGraphics())
                {
                    if (g.DpiX > 0) return g.DpiX / 96.0f;
                }
            }
            catch { }
            return 1.0f;
        }

        private Size GetWindowPixelSize(bool mini)
        {
            float scale = GetDpiScale();
            int logicalW = mini ? MiniLogicalWidth : NormalLogicalWidth;
            int logicalH = mini ? MiniLogicalHeight : NormalLogicalHeight;
            return new Size(
                (int)Math.Round(logicalW * scale),
                (int)Math.Round(logicalH * scale)
            );
        }

        private void ApplyInitialSizeAndPosition()
        {
            Size targetSize = GetWindowPixelSize(_miniMode);
            MinimumSize = targetSize;
            MaximumSize = targetSize;
            Size = targetSize;

            if (_winSettings.x.HasValue && _winSettings.y.HasValue)
            {
                var candidate = new Rectangle(_winSettings.x.Value, _winSettings.y.Value, targetSize.Width, targetSize.Height);
                if (IsVisibleOnAnyScreen(candidate))
                {
                    Location = ClampToScreen(candidate.Location, targetSize);
                    return;
                }
            }

            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(
                wa.Left + (wa.Width - targetSize.Width) / 2,
                wa.Top + (wa.Height - targetSize.Height) / 2
            );
        }

        private static Point ClampToScreen(Point pt, Size sz)
        {
            var rect = new Rectangle(pt, sz);
            Screen scr = Screen.FromRectangle(rect);
            Rectangle wa = scr.WorkingArea;

            int x = pt.X;
            int y = pt.Y;
            if (x + sz.Width > wa.Right) x = wa.Right - sz.Width;
            if (y + sz.Height > wa.Bottom) y = wa.Bottom - sz.Height;
            if (x < wa.Left) x = wa.Left;
            if (y < wa.Top) y = wa.Top;
            return new Point(x, y);
        }

        private static bool IsVisibleOnAnyScreen(Rectangle rect)
        {
            foreach (Screen scr in Screen.AllScreens)
            {
                Rectangle inter = Rectangle.Intersect(scr.WorkingArea, rect);
                if (inter.Width >= 80 && inter.Height >= 60)
                {
                    return true;
                }
            }
            return false;
        }

        private bool HasActiveRun { get { return _trayStatus == "running" || _trayStatus == "paused"; } }

        private void SetMiniMode(bool enable)
        {
            if (_miniMode == enable || enable && !HasActiveRun) return;

            bool prevReady = _isReadyForPositionSave;
            _isReadyForPositionSave = false;

            if (enable)
            {
                _normalTopMost = TopMost;
                _miniMode = true;
                TopMost = true;
            }
            else
            {
                _miniMode = false;
                TopMost = _normalTopMost;
            }

            Size targetSize = GetWindowPixelSize(_miniMode);
            MinimumSize = Size.Empty;
            MaximumSize = Size.Empty;
            Size = targetSize;
            MinimumSize = targetSize;
            MaximumSize = targetSize;

            if (WindowState == FormWindowState.Normal)
            {
                Location = ClampToScreen(Location, targetSize);
                _winSettings.x = Left;
                _winSettings.y = Top;
            }

            ApplyDwmEffects();
            _isReadyForPositionSave = prevReady;

            SaveWindowSettings();
            PostWindowState();
        }

        private void ToggleTopMost()
        {
            TopMost = !TopMost;
            if (!_miniMode)
            {
                _normalTopMost = TopMost;
            }
            SaveWindowSettings();
            PostWindowState();
        }

        private void PostWindowState()
        {
            PostToWeb(new Dictionary<string, object>
            {
                { "type", "windowState" },
                { "topMost", TopMost },
                { "miniMode", _miniMode }
            });
        }

        private void InitNotifyIcon()
        {
            _trayMenu = new ContextMenuStrip();

            _menuToggleVisibility = new ToolStripMenuItem("Спрятать в трей");
            _menuToggleVisibility.Font = new Font(_menuToggleVisibility.Font, FontStyle.Bold);
            _menuToggleVisibility.Click += (s, e) => ToggleVisibilityFromTray();

            _menuStartPause = new ToolStripMenuItem("Старт");
            _menuStartPause.Click += (s, e) => PostToWeb(new Dictionary<string, object>
            {
                { "type", "command" },
                { "action", "startPause" }
            });

            _menuStop = new ToolStripMenuItem("Стоп и сохранить");
            _menuStop.Enabled = false;
            _menuStop.Click += (s, e) => PostToWeb(new Dictionary<string, object>
            {
                { "type", "command" },
                { "action", "stop" }
            });

            _menuMiniMode = new ToolStripMenuItem("Мини-режим");
            _menuMiniMode.Click += (s, e) =>
            {
                if (!Visible) BringWindowToFront();
                SetMiniMode(!_miniMode);
            };

            _menuTopMost = new ToolStripMenuItem("Поверх всех окон");
            _menuTopMost.Click += (s, e) => ToggleTopMost();

            var menuExit = new ToolStripMenuItem("Выход");
            menuExit.Click += (s, e) => ExitApplication();

            _trayMenu.Items.Add(_menuToggleVisibility);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(_menuStartPause);
            _trayMenu.Items.Add(_menuStop);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(_menuMiniMode);
            _trayMenu.Items.Add(_menuTopMost);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add("Пресеты", null, (s, e) => ShowForkRing());
            _trayMenu.Items.Add("Карточки задач", null, (s, e) => ShowForkCards());
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(menuExit);

            _trayMenu.Opening += (s, e) => SyncTrayMenuState();

            _notifyIcon = new NotifyIcon
            {
                Icon = _baseAppIcon ?? SystemIcons.Application,
                Text = "Трекер времени",
                ContextMenuStrip = _trayMenu,
                Visible = true
            };
            _notifyIcon.MouseClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    ToggleVisibilityFromTray();
                }
            };
            _notifyIcon.BalloonTipClicked += (s, e) => BringWindowToFront();
        }

        private void SyncTrayMenuState()
        {
            bool shown = Visible && WindowState != FormWindowState.Minimized;
            _menuToggleVisibility.Text = shown ? "Спрятать в трей" : "Показать окно";

            if (_trayStatus == "running")
            {
                _menuStartPause.Text = "Пауза";
            }
            else if (_trayStatus == "paused")
            {
                _menuStartPause.Text = "Продолжить";
            }
            else
            {
                _menuStartPause.Text = "Старт";
            }

            _menuStop.Enabled = _trayStatus == "running" || _trayStatus == "paused";
            _menuMiniMode.Checked = _miniMode;
            _menuMiniMode.Enabled = _miniMode || HasActiveRun;
            _menuTopMost.Checked = TopMost;
        }

        private void ToggleVisibilityFromTray()
        {
            if (!_hideAfterWebView && Visible && WindowState != FormWindowState.Minimized)
            {
                HideToTray();
            }
            else
            {
                BringWindowToFront();
            }
        }

        internal void StartHidden()
        {
            _hideAfterWebView = true;
            Opacity = 0;
            // ShowInTaskbar recreates the WinForms HWND. Keep it stable while WebView2
            // creates its controller, including an Open command received via stdin.
        }

        private void FinishStartingHidden()
        {
            if (!_hideAfterWebView) return;
            _hideAfterWebView = false;
            Hide();
            Opacity = 1;
        }

        private void HideToTray()
        {
            SaveWindowSettings();
            Hide();
        }

        private void ExitApplication()
        {
            _allowRealExit = true;
            Close();
        }

        private void CleanupTrayResources()
        {
            if (_notifyIcon != null)
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
                _notifyIcon = null;
            }
            if (_trayMenu != null)
            {
                _trayMenu.Dispose();
                _trayMenu = null;
            }
            if (_dynamicTrayIcon != null)
            {
                _dynamicTrayIcon.Dispose();
                _dynamicTrayIcon = null;
            }
            if (_baseAppIcon != null)
            {
                _baseAppIcon.Dispose();
                _baseAppIcon = null;
            }
        }

        private async void InitWebView()
        {
            try
            {
                var env = await CoreWebView2Environment.CreateAsync(null, _userDataDir);
                if (_closing || Disposing || IsDisposed) return;
                for (int attempt = 0; ; attempt++)
                {
                    _webView = new WebView2
                    {
                        Dock = DockStyle.Fill,
                        DefaultBackgroundColor = GetThemeColor(_currentTheme)
                    };
                    Controls.Add(_webView);
                    try
                    {
                        await _webView.EnsureCoreWebView2Async(env);
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (ex.HResult != WebViewAborted || attempt != 0) throw;
                        if (_closing || Disposing || IsDisposed) return;
                        Controls.Remove(_webView);
                        _webView.Dispose();
                        _webView = null;
                        await Task.Delay(350);
                        if (_closing || Disposing || IsDisposed) return;
                    }
                }
                if (_closing || Disposing || IsDisposed) return;

                var core = _webView.CoreWebView2;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.IsZoomControlEnabled = false;
                core.Settings.AreBrowserAcceleratorKeysEnabled = false;

                core.SetVirtualHostNameToFolderMapping(
                    "app.local",
                    _wwwDir,
                    CoreWebView2HostResourceAccessKind.Allow
                );

                core.NavigationStarting += (sender, args) =>
                    args.Cancel = !String.Equals(args.Uri,"https://app.local/index.html",StringComparison.Ordinal);
                core.NewWindowRequested += (sender, args) => args.Handled = true;
                core.WebMessageReceived += OnWebMessageReceived;
                _pageError = null;
                core.Navigate("https://app.local/index.html");
                FinishStartingHidden();
            }
            catch (Exception ex)
            {
                if (_closing || Disposing || IsDisposed) return;
                _pageError = "Не удалось инициализировать WebView2: " + ex.Message;
                Console.Error.WriteLine(_pageError);
                if (_webView != null)
                {
                    Controls.Remove(_webView);
                    _webView.Dispose();
                    _webView = null;
                }
                var errorPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(24) };
                var retry = new Button { Text = "Повторить запуск", Dock = DockStyle.Top, Height = 36 };
                retry.Click += delegate {
                    Controls.Remove(errorPanel);
                    errorPanel.Dispose();
                    BeginInvoke(new Action(InitWebView));
                };
                errorPanel.Controls.Add(retry);
                errorPanel.Controls.Add(new Label {
                    Text = _pageError, Dock = DockStyle.Top, Height = 100,
                    ForeColor = _currentTheme == "dark" ? Color.WhiteSmoke : Color.Black
                });
                Controls.Add(errorPanel);
                FinishStartingHidden();
                if (_queuedPreset.HasValue)
                    MessageBox.Show(_pageError, "Трекер времени", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (_closing || Disposing || IsDisposed) return;
            try
            {
                if (!String.Equals(e.Source,"https://app.local/index.html",StringComparison.Ordinal)) return;
                var msg = _json.Deserialize<Dictionary<string, object>>(e.WebMessageAsJson);
                if (msg == null || !msg.ContainsKey("type")) return;

                string type = Convert.ToString(msg["type"]);
                switch (type)
                {
                    case "openRing":
                        ShowForkRing();
                        break;

                    case "editPresets":
                        EditForkPresets();
                        break;

                    case "savePresets":
                        SaveForkPresets(msg["items"]);
                        break;

                    case "openCards":
                        ShowForkCards();
                        break;

                    case "presetBusy":
                        ShowForkPresetBusy();
                        break;

                    case "presetStarted":
                        if (_cards == null) ShowForkCards();
                        break;

                    case "taskControlDone":
                        _pendingTaskControl = false;
                        RefreshForkCards();
                        break;

                    case "ready":
                        SendInitialState();
                        _pageReady = true;
                        RefreshForkCards();
                        SendQueuedPreset();
                        break;

                    case "drag":
                        NativeMethods.ReleaseCapture();
                        NativeMethods.SendMessage(
                            Handle,
                            NativeMethods.WM_NCLBUTTONDOWN,
                            (IntPtr)NativeMethods.HTCAPTION,
                            IntPtr.Zero
                        );
                        break;

                    case "minimize":
                        WindowState = FormWindowState.Minimized;
                        break;

                    case "close":
                        HideToTray();
                        break;

                    case "toggleTopMost":
                        ToggleTopMost();
                        break;

                    case "toggleMiniMode":
                        SetMiniMode(!_miniMode);
                        break;

                    case "setMiniMode":
                        bool targetMini = msg.ContainsKey("value") && Convert.ToBoolean(msg["value"]);
                        SetMiniMode(targetMini);
                        break;

                    case "theme":
                        string theme = msg.ContainsKey("theme") ? Convert.ToString(msg["theme"]) : "light";
                        _currentTheme = theme == "dark" ? "dark" : "light";
                        _winSettings.theme = _currentTheme;
                        BackColor = GetThemeColor(_currentTheme);
                        if (_webView != null) _webView.DefaultBackgroundColor = BackColor;
                        ApplyDwmEffects();
                        SaveWindowSettings();
                        break;

                    case "saveState":
                        if (msg.ContainsKey("state") && msg["state"] != null)
                        {
                            SaveAppState(msg["state"]);
                            UpdateForkTasks(msg["state"]);
                        }
                        break;

                    case "trayUpdate":
                        HandleTrayUpdate(msg);
                        break;

                    case "notify":
                        string title = msg.ContainsKey("title") ? Convert.ToString(msg["title"]) : "Трекер времени";
                        string body = msg.ContainsKey("body") ? Convert.ToString(msg["body"]) : "Таймер завершён.";
                        ShowSystemNotification(title, body);
                        break;
                }
            }
            catch
            {
                // Не роняем окно при некорректном сообщении
            }
        }

        private void HandleTrayUpdate(Dictionary<string, object> msg)
        {
            if (_notifyIcon == null) return;

            string status = msg.ContainsKey("status") ? Convert.ToString(msg["status"]) : "idle";
            string mode = msg.ContainsKey("mode") ? Convert.ToString(msg["mode"]) : "stopwatch";
            string badge = msg.ContainsKey("badge") ? Convert.ToString(msg["badge"]) : "";
            string tooltip = msg.ContainsKey("tooltip") ? Convert.ToString(msg["tooltip"]) : "Трекер времени";
            double progress = 0;
            if (msg.ContainsKey("progress") && msg["progress"] != null)
            {
                try { progress = Convert.ToDouble(msg["progress"]); } catch { progress = 0; }
            }
            progress = Math.Max(0.0, Math.Min(1.0, progress));

            _trayStatus = status;
            if (!HasActiveRun && _miniMode) SetMiniMode(false);

            string safeTooltip = TruncateTrayTooltip(tooltip);
            if (_lastTrayTooltip != safeTooltip)
            {
                _lastTrayTooltip = safeTooltip;
                try { _notifyIcon.Text = safeTooltip; } catch { }
            }

            int progressStep = mode == "timer" ? (int)Math.Round(progress * 36.0) : 0;
            string iconKey = status == "idle"
                ? "idle"
                : string.Format("{0}|{1}|{2}|{3}", status, mode, badge, progressStep);

            if (_lastTrayIconKey == iconKey) return;
            _lastTrayIconKey = iconKey;

            if (status == "idle")
            {
                Icon prev = _dynamicTrayIcon;
                _dynamicTrayIcon = null;
                _notifyIcon.Icon = _baseAppIcon ?? SystemIcons.Application;
                if (prev != null) prev.Dispose();
                return;
            }

            Icon nextIcon = CreateDynamicTrayIcon(status, mode, badge, progress);
            if (nextIcon != null)
            {
                Icon prev = _dynamicTrayIcon;
                _dynamicTrayIcon = nextIcon;
                _notifyIcon.Icon = nextIcon;
                if (prev != null) prev.Dispose();
            }
        }

        private static string TruncateTrayTooltip(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "Трекер времени";
            string clean = raw.Trim();
            // Ограничение WinForms NotifyIcon.Text — строго 63 символа
            if (clean.Length <= 63) return clean;
            return clean.Substring(0, 62) + "…";
        }

        private static Icon CreateDynamicTrayIcon(string status, string mode, string badge, double progress)
        {
            try
            {
                const int size = 32;
                using (var bmp = new Bitmap(size, size))
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.Clear(Color.Transparent);

                    // Контрастная круглая подложка — читается и на светлой, и на тёмной панели задач
                    using (var bgBrush = new SolidBrush(Color.FromArgb(245, 32, 35, 43)))
                    {
                        g.FillEllipse(bgBrush, 1f, 1f, size - 2f, size - 2f);
                    }

                    // Тонкий трек кольца
                    using (var trackPen = new Pen(Color.FromArgb(65, 255, 255, 255), 3.0f))
                    {
                        g.DrawEllipse(trackPen, 2.5f, 2.5f, size - 5f, size - 5f);
                    }

                    Color accent = status == "paused"
                        ? Color.FromArgb(230, 160, 69)
                        : Color.FromArgb(239, 102, 83);

                    using (var arcPen = new Pen(accent, 3.2f))
                    {
                        arcPen.StartCap = LineCap.Round;
                        arcPen.EndCap = LineCap.Round;

                        if (mode == "timer")
                        {
                            float sweep;
                            if (status == "done")
                            {
                                sweep = 360f;
                            }
                            else
                            {
                                double remaining = Math.Max(0.03, 1.0 - progress);
                                sweep = (float)(360.0 * remaining);
                            }
                            g.DrawArc(arcPen, 2.5f, 2.5f, size - 5f, size - 5f, -90f, sweep);
                        }
                        else
                        {
                            g.DrawEllipse(arcPen, 2.5f, 2.5f, size - 5f, size - 5f);
                        }
                    }

                    string text = string.IsNullOrEmpty(badge) ? "•" : badge;
                    if (text.Length > 3) text = text.Substring(0, 3);
                    float fontSize = text.Length <= 2 ? 11.5f : 9.2f;

                    using (var font = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var textBrush = new SolidBrush(Color.White))
                    using (var fmt = new StringFormat
                    {
                        Alignment = StringAlignment.Center,
                        LineAlignment = StringAlignment.Center,
                        FormatFlags = StringFormatFlags.NoWrap
                    })
                    {
                        g.DrawString(text, font, textBrush, new RectangleF(0f, 0.5f, size, size), fmt);
                    }

                    IntPtr hIcon = bmp.GetHicon();
                    try
                    {
                        using (Icon tmp = Icon.FromHandle(hIcon))
                        {
                            return (Icon)tmp.Clone();
                        }
                    }
                    finally
                    {
                        NativeMethods.DestroyIcon(hIcon);
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        private void SendInitialState()
        {
            object savedState = null;
            if (File.Exists(_dataPath))
            {
                try
                {
                    string raw = File.ReadAllText(_dataPath, Encoding.UTF8);
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        savedState = _json.DeserializeObject(raw);
                        UpdateForkTasks(savedState);
                    }
                }
                catch { }
            }

            PostToWeb(new Dictionary<string, object>
            {
                { "type", "init" },
                { "state", savedState },
                { "topMost", TopMost },
                { "miniMode", _miniMode }
            });
        }

        private void PostToWeb(object payload)
        {
            if (_webView != null && _webView.CoreWebView2 != null)
            {
                _webView.CoreWebView2.PostWebMessageAsJson(_json.Serialize(payload));
            }
        }

        private void SaveAppState(object stateObj)
        {
            try
            {
                string tmp = _dataPath + ".tmp";
                File.WriteAllText(tmp, _json.Serialize(stateObj), new UTF8Encoding(false));
                if (File.Exists(_dataPath)) File.Replace(tmp, _dataPath, null);
                else File.Move(tmp, _dataPath);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
        }

        private WindowSettings LoadWindowSettings()
        {
            if (File.Exists(_windowPath))
            {
                try
                {
                    string raw = File.ReadAllText(_windowPath, Encoding.UTF8);
                    var parsed = _json.Deserialize<WindowSettings>(raw);
                    if (parsed != null) return parsed;
                }
                catch { }
            }
            return new WindowSettings { theme = "light", topMost = false, miniMode = false };
        }

        private void SaveWindowSettings()
        {
            try
            {
                if (Visible && WindowState == FormWindowState.Normal)
                {
                    _winSettings.x = Left;
                    _winSettings.y = Top;
                }
                _winSettings.topMost = _normalTopMost;
                _winSettings.miniMode = _miniMode;
                _winSettings.theme = _currentTheme;
                File.WriteAllText(_windowPath, _json.Serialize(_winSettings), new UTF8Encoding(false));
            }
            catch { }
        }

        private void ShowSystemNotification(string title, string body)
        {
            if (_notifyIcon == null) return;
            try
            {
                _notifyIcon.Visible = true;
                _notifyIcon.ShowBalloonTip(5000, title, body, ToolTipIcon.None);
            }
            catch { }
        }

        public void BringWindowToFront()
        {
            if (InvokeRequired)
            {
                BeginInvoke((Action)BringWindowToFront);
                return;
            }
            if (_hideAfterWebView)
            {
                _hideAfterWebView = false;
                Opacity = 1;
            }
            if (WindowState == FormWindowState.Minimized)
            {
                WindowState = FormWindowState.Normal;
            }
            Show();
            BringToFront();
            Activate();
        }
    }

    internal static class Program
    {
        private const string MutexName = "Local\\sTools_TaskTimer_Fork_v1";
        private const string ShowEventName = "Local\\sTools_TaskTimer_Show_v1";

        [STAThread]
        private static void Main(string[] args)
        {
            try
            {
                NativeMethods.SetProcessDpiAwarenessContext(NativeMethods.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
            }
            catch
            {
                try { NativeMethods.SetProcessDPIAware(); } catch { }
            }

            bool createdNew;
            using (var mutex = new Mutex(true, MutexName, out createdNew))
            using (var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName))
            {
                if (!createdNew)
                {
                    // Уже запущен — сигнализируем первому экземпляру вывести окно на передний план
                    showEvent.Set();
                    return;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                string appDir = AppDomain.CurrentDomain.BaseDirectory;
                string profile = Path.GetFullPath(Path.Combine(appDir, ".."));
                var form = new TimerForm(appDir, profile);
                bool background = Array.IndexOf(args, "--background") >= 0;
                if (background) form.StartHidden();
                if (Array.IndexOf(args, "--from-stools") >= 0)
                    form.Shown += delegate { form.ListenForForkPanels(); };

                var listener = new Thread(() =>
                {
                    while (true)
                    {
                        try
                        {
                            showEvent.WaitOne();
                            if (form.IsDisposed) break;
                            form.BringWindowToFront();
                        }
                        catch
                        {
                            break;
                        }
                    }
                })
                { IsBackground = true };
                listener.Start();

                Application.Run(form);
            }
        }
    }
}
