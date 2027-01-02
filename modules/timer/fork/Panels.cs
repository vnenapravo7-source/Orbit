using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace TimerApp
{
    internal sealed partial class TimerForm
    {
        private TimerPresets _presetStore;
        private List<TimerPreset> _presets;
        private Form _ring;
        private TimerDial _dial;
        private TaskCards _cards;
        private System.Windows.Forms.Timer _cardClock;
        private TaskSnapshot _tasks;
        private bool _pageReady, _pendingTaskControl;
        private int? _queuedPreset;
        private string _pageError;
        private string _presetWarning;

        private void InitForkPanels(string profile)
        {
            _presetStore = new TimerPresets(Path.Combine(Path.GetDirectoryName(profile), "timer-presets.json"));
            try { _presets = _presetStore.Load(); }
            catch (Exception ex)
            {
                if (!PresetError(ex)) throw;
                Console.Error.WriteLine(ex.Message);
                _presets = TimerPresets.Defaults();
                _presetWarning = "Не удалось прочитать сохранённые пресеты. Доступны стандартные. " + ex.Message;
            }
        }

        private static bool PresetError(Exception ex)
        {
            return ex is InvalidDataException || ex is ArgumentException || ex is InvalidOperationException ||
                ex is UnauthorizedAccessException || ex is IOException || ex is InvalidCastException ||
                ex is FormatException || ex is OverflowException;
        }

        internal void ListenForForkPanels()
        {
            new Thread(() =>
            {
                try
                {
                    using (var input = Console.OpenStandardInput())
                    {
                        for (int command; (command = input.ReadByte()) != -1;)
                        {
                            switch (command)
                            {
                                case 'O': BeginInvoke((Action)BringWindowToFront); break;
                                case 'T': BeginInvoke((Action)ShowForkRing); break;
                                case 'C': BeginInvoke((Action)ShowForkCards); break;
                                case 'X': BeginInvoke((Action)ExitApplication); return;
                            }
                        }
                    }
                    BeginInvoke((Action)ExitApplication);
                }
                catch (InvalidOperationException) { }
                catch (IOException ex)
                {
                    Console.Error.WriteLine(ex.Message);
                    try { BeginInvoke((Action)ExitApplication); }
                    catch (InvalidOperationException) { }
                }
            }) { IsBackground = true }.Start();
        }

        private void ShowForkRing()
        {
            if (_ring != null && _ring.Visible) { _ring.Hide(); return; }
            if (_ring == null)
            {
                _ring = new Form {
                    Text = "Пресеты таймера", FormBorderStyle = FormBorderStyle.None,
                    ShowInTaskbar = false, TopMost = true, StartPosition = FormStartPosition.Manual,
                    KeyPreview = true, BackColor = TimerDial.MaskColor, TransparencyKey = TimerDial.MaskColor
                };
                _dial = new TimerDial(StartForkPreset) { Dock = DockStyle.Fill };
                _ring.Controls.Add(_dial);
                _ring.KeyDown += (sender, e) =>
                {
                    if (e.KeyCode == Keys.Escape) { _ring.Hide(); e.Handled = e.SuppressKeyPress = true; }
                };
                _ring.Deactivate += delegate { _ring.Hide(); };
                _ring.VisibleChanged += delegate { if (!_ring.Visible) _dial.Collapse(); };
            }
            Point cursor = Cursor.Position;
            Rectangle area = Screen.FromPoint(cursor).WorkingArea;
            int side = Math.Min(TimerDialGeometry.PopupSize * DpiAt(cursor) / 96, Math.Min(area.Width, area.Height));
            _ring.Bounds = new Rectangle(Within(cursor.X - side / 2, area.Left, area.Right - side),
                Within(cursor.Y - side / 2, area.Top, area.Bottom - side), side, side);
            using (var path = new GraphicsPath())
            {
                path.AddEllipse(0, 0, side, side);
                Region old = _ring.Region;
                _ring.Region = new Region(path);
                if (old != null) old.Dispose();
            }
            _dial.Dark = _currentTheme == "dark";
            _dial.UpdatePresets(_presets);
            _ring.Show();
            _ring.Activate();
            _dial.Focus();
            _dial.Expand();
        }

        private static int Within(int value, int lower, int upper)
        {
            return Math.Max(lower, Math.Min(value, upper));
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(Point point, uint fallback);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr monitor, int kind, out uint x, out uint y);

        private int DpiAt(Point cursor)
        {
            uint x, y;
            try
            {
                if (GetDpiForMonitor(MonitorFromPoint(cursor, 2), 0, out x, out y) == 0 && x >= 72 && x <= 480)
                    return (int)x;
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            return DeviceDpi;
        }

        private void EditForkPresets()
        {
            if (_ring != null) _ring.Hide();
            PostToWeb(new { type = "presetEditor", items = _presets, limit = TimerPresets.Limit, warning = _presetWarning });
        }

        private void SaveForkPresets(object serialized)
        {
            try
            {
                var items = _json.Deserialize<List<TimerPreset>>(_json.Serialize(serialized));
                _presetStore.Save(items);
                _presets = items;
                _presetWarning = null;
                PostToWeb(new { type = "presetSaved" });
            }
            catch (Exception ex)
            {
                if (!PresetError(ex)) throw;
                PostToWeb(new { type = "presetError", message = ex.Message });
            }
        }

        private void StartForkPreset(int index)
        {
            if (index < 0 || index >= _presets.Count) return;
            _ring.Hide();
            if (_pageError != null)
            {
                MessageBox.Show(_pageError, "Трекер времени", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            _queuedPreset = _presets[index].Seconds / 60;
            SendQueuedPreset();
        }

        private void SendQueuedPreset()
        {
            if (!_pageReady || !_queuedPreset.HasValue) return;
            PostToWeb(new { type = "forkPreset", minutes = _queuedPreset.Value });
            _queuedPreset = null;
        }

        private void ShowForkPresetBusy()
        {
            MessageBox.Show("Остановите текущий отсчёт перед запуском пресета.", "Трекер времени",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void ShowForkCards()
        {
            if (_cards == null)
            {
                _cards = new TaskCards(ControlForkTask);
                _cardClock = new System.Windows.Forms.Timer { Interval = 500 };
                _cardClock.Tick += delegate { RefreshForkCards(); };
                _cardClock.Start();
            }
            _cards.Present(Screen.FromPoint(Cursor.Position).WorkingArea, _tasks, _pageReady);
        }

        private void RefreshForkCards()
        {
            if (_cards != null) _cards.Update(_tasks, _pageReady, _pendingTaskControl);
        }

        private void UpdateForkTasks(object state)
        {
            _tasks = TaskSnapshot.Parse(state as Dictionary<string, object>);
            RefreshForkCards();
        }

        private void ControlForkTask(string id, bool stop)
        {
            if (!_pageReady || _pendingTaskControl || _tasks == null || !_tasks.IsActive(id)) return;
            _pendingTaskControl = true;
            PostToWeb(new { type = "forkTaskControl", id, status = _tasks.Status,
                started = _tasks.Started, accumulated = _tasks.Accumulated, stop });
            RefreshForkCards();
        }

        private void DisposeForkPanels()
        {
            if (_cardClock != null) _cardClock.Dispose();
            if (_cards != null) _cards.Dispose();
            if (_ring != null) _ring.Dispose();
        }
    }
}
