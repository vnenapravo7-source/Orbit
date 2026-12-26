using System;
using System.Speech.Recognition;
using System.Windows.Forms;
using System.Linq;
class Tool : Orbit
{
    readonly ComboBox languages = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList };
    readonly TextBox text = new TextBox { Dock = DockStyle.Fill, Multiline = true, BackColor = Surface, ForeColor = Ink,
                                          ScrollBars = ScrollBars.Vertical };
    SpeechRecognitionEngine mic;
    Button button;
    protected override void StartModule()
    {
        Text = "Диктовка · Ctrl + Alt + D";
        Padding = new Padding(18);
        foreach (var r in SpeechRecognitionEngine.InstalledRecognizers())
            languages.Items.Add(r.Culture.Name + " · " + r.Name);
        if (languages.Items.Count > 0)
            languages.SelectedIndex = 0;
        Controls.Add(text);
        Controls.Add(languages);
        var actions = new FlowLayoutPanel { Height = 58, Dock = DockStyle.Bottom };
        button = ButtonFor("Начать запись", Toggle);
        actions.Controls.Add(button);
        actions.Controls.Add(ButtonFor("Скопировать", delegate {
            if (text.TextLength > 0)
                Clipboard.SetText(text.Text);
        }));
        Controls.Add(actions);
        Hotkey(Keys.D, Toggle);
        VisibleChanged += delegate
        {
            if (!Visible && mic != null)
                mic.RecognizeAsyncCancel();
        };
        Open();
    }
    void Toggle()
    {
        if (mic != null)
        {
            mic.RecognizeAsyncStop();
            return;
        }
        if (languages.SelectedIndex < 0)
        {
            Warn("Нет локальных распознавателей Windows Speech. Установите речевой пакет Windows.");
            return;
        }
        Reveal();
        text.Clear();
        var recognizer =
            new SpeechRecognitionEngine(SpeechRecognitionEngine.InstalledRecognizers()[languages.SelectedIndex]);
        try
        {
            recognizer.LoadGrammar(new DictationGrammar());
            recognizer.SetInputToDefaultAudioDevice();
            recognizer.SpeechRecognized += (s, e) =>
            {
                if (e.Result != null)
                    text.AppendText(e.Result.Text + " ");
            };
            recognizer.RecognizeCompleted += (s, e) =>
            {
                mic = null;
                button.Text = "Начать запись";
                recognizer.Dispose();
                if (e.Error != null)
                    Warn(e.Error.Message);
            };
            recognizer.RecognizeAsync(RecognizeMode.Multiple);
            mic = recognizer;
            button.Text = "Остановить запись";
        }
        catch
        {
            recognizer.Dispose();
            throw;
        }
    }
    protected override void StopModule()
    {
        if (mic != null)
            mic.Dispose();
    }
}
