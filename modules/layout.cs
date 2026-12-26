using System;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using System.Threading;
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
    }
    protected override void Open()
    {
        Warn("Выделите фразу в редакторе и нажмите Ctrl + Alt + L. Исправление RU ↔ EN использует буфер обмена.");
    }
    static string Swap(string s)
    {
        string en = "qwertyuiop[]asdfghjkl;'zxcvbnm,.`", ru = "йцукенгшщзхъфывапролджэячсмитьбюё";
        bool russian = System.Text.RegularExpressions.Regex.IsMatch(s, "[а-яА-ЯёЁ]");
        string from = russian ? ru : en, to = russian ? en : ru;
        char[] chars = s.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            int j = from.IndexOf(char.ToLowerInvariant(chars[i]));
            if (j >= 0)
                chars[i] = char.IsUpper(chars[i]) ? char.ToUpperInvariant(to[j]) : to[j];
        }
        return new string(chars);
    }
    bool running;
    void Fix()
    {
        if (running)
            return;
        running = true;
        try
        {
            IntPtr h = GetForegroundWindow();
            uint pid = Pid(h);
            for (int i = 0; i < 60 && (Down(Keys.ControlKey) || Down(Keys.Menu) || Down(Keys.L)); i++)
                Thread.Sleep(10);
            if (GetForegroundWindow() != h || Down(Keys.ControlKey) || Down(Keys.Menu))
                return;
            var focused = System.Windows.Automation.AutomationElement.FocusedElement;
            if (focused == null || focused.Current.IsPassword)
                return;
            var old = Clipboard.GetDataObject();
            uint seq = GetClipboardSequenceNumber();
            SendKeys.SendWait("^c");
            for (int i = 0; i < 40 && seq == GetClipboardSequenceNumber(); i++)
                Thread.Sleep(10);
            uint ours = GetClipboardSequenceNumber();
            if (seq == ours || pid == 0 || Pid(GetClipboardOwner()) != pid || !Clipboard.ContainsText())
                return;
            try
            {
                string text = Clipboard.GetText();
                if (text.Length == 0 || text.Length > 32000 || h != GetForegroundWindow() ||
                    ours != GetClipboardSequenceNumber())
                    return;
                Clipboard.SetText(Swap(text));
                ours = GetClipboardSequenceNumber();
                if (h == GetForegroundWindow())
                    SendKeys.SendWait("^v");
                Thread.Sleep(180);
            }
            finally
            {
                if (ours == GetClipboardSequenceNumber())
                {
                    if (old != null)
                        Clipboard.SetDataObject(old, true);
                    else
                        Clipboard.Clear();
                }
            }
        }
        finally
        {
            running = false;
        }
    }
}
