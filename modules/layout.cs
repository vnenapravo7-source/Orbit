using System;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Drawing;
using System.Windows.Automation;
class Tool : Orbit
{
    [DllImport("user32.dll")]
    static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")]
    static extern IntPtr GetClipboardOwner();
    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    static uint Pid(IntPtr h)
    {
        uint pid;
        GetWindowThreadProcessId(h, out pid);
        return pid;
    }
    protected override void StartModule()
    {
        Hotkey(Keys.L, Fix);
        Text = "sTools · Раскладка выделения   Ctrl + Alt + L";
        Padding = new Padding(12);
        var input = new TextBox { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical,
                                  ForeColor = Ink, BackColor = Surface, MaxLength = 32000 };
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Bottom };
        actions.Controls.Add(ButtonFor("RU ↔ EN", () => input.Text = Swap(input.Text)));
        actions.Controls.Add(ButtonFor("АБВ", () => input.Text = input.Text.ToUpperInvariant()));
        actions.Controls.Add(ButtonFor("абв", () => input.Text = input.Text.ToLowerInvariant()));
        actions.Controls.Add(ButtonFor("Копировать", delegate {
            if (input.TextLength > 0) Clipboard.SetText(input.Text);
        }));
        Controls.Add(input);
        Controls.Add(actions);
        VisibleChanged += delegate { if (!Visible) input.Clear(); };
    }
    protected override void Open()
    {
        Reveal();
    }
    static string Swap(string s)
    {
        string en = "qwertyuiop[]asdfghjkl;'zxcvbnm,.`", ru = "йцукенгшщзхъфывапролджэячсмитьбюё";
        string enShift = "QWERTYUIOP{}ASDFGHJKL:\"ZXCVBNM<>~";
        string ruShift = ru.ToUpperInvariant();
        bool russian = System.Text.RegularExpressions.Regex.IsMatch(s, "[а-яА-ЯёЁ]");
        string from = russian ? ru : en, to = russian ? en : ru;
        string upperFrom = russian ? ruShift : enShift, upperTo = russian ? enShift : ruShift;
        char[] chars = s.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            int shifted = upperFrom.IndexOf(chars[i]);
            if (shifted >= 0)
            {
                chars[i] = upperTo[shifted];
                continue;
            }
            int j = from.IndexOf(chars[i]);
            if (j >= 0)
                chars[i] = to[j];
        }
        return new string(chars);
    }
    static bool SameFocus(AutomationElement original)
    {
        var current = AutomationElement.FocusedElement;
        return current != null && !current.Current.IsPassword && Automation.Compare(original, current);
    }
    bool running, stopping;
    IDataObject saved;
    uint restoreAt;
    bool pending;
    void RestoreClipboard()
    {
        if (!pending) return;
        pending = false;
        var previous = saved;
        saved = null;
        if (restoreAt != GetClipboardSequenceNumber()) return;
        if (previous != null) Clipboard.SetDataObject(previous, true, 3, 25);
        else Clipboard.Clear();
    }
    protected override void StopModule()
    {
        stopping = true;
        try { RestoreClipboard(); }
        catch (ExternalException e) { System.Diagnostics.Trace.TraceError(e.Message); }
    }
    async void Fix()
    {
        if (running)
            return;
        running = true;
        try
        {
            IntPtr h = GetForegroundWindow();
            uint pid = Pid(h);
            for (int i = 0; i < 60 && (Down(Keys.ControlKey) || Down(Keys.Menu) || Down(Keys.L)); i++)
                await Task.Delay(10);
            if (stopping || GetForegroundWindow() != h || Down(Keys.ControlKey) || Down(Keys.Menu) || Down(Keys.L))
                return;
            var focused = System.Windows.Automation.AutomationElement.FocusedElement;
            if (focused == null || focused.Current.IsPassword)
                return;
            var old = Clipboard.GetDataObject();
            uint seq = GetClipboardSequenceNumber();
            SendKeys.SendWait("^c");
            for (int i = 0; i < 40 && seq == GetClipboardSequenceNumber(); i++)
                await Task.Delay(10);
            uint ours = GetClipboardSequenceNumber();
            if (seq == ours || pid == 0 || Pid(GetClipboardOwner()) != pid)
                return;
            saved = old;
            restoreAt = ours;
            pending = true;
            try
            {
                if (stopping || !Clipboard.ContainsText()) return;
                string text = Clipboard.GetText();
                if (text.Length == 0 || text.Length > 32000 || h != GetForegroundWindow() ||
                    ours != GetClipboardSequenceNumber())
                    return;
                if (!SameFocus(focused)) return;
                Clipboard.SetText(Swap(text));
                restoreAt = ours = GetClipboardSequenceNumber();
                if (h == GetForegroundWindow() && SameFocus(focused) && ours == GetClipboardSequenceNumber())
                    SendKeys.SendWait("^v");
                await Task.Delay(180);
            }
            finally
            {
                RestoreClipboard();
            }
        }
        catch (Exception error) { if (!stopping) Warn(error.Message); }
        finally
        {
            running = false;
        }
    }
}
