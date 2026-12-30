using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

partial class Tool : Orbit
{
    readonly PresetCountdown clock=new PresetCountdown();
    TimerPresets store;
    List<TimerPreset> presets;
    TimerDial dial;
    MediaButton classic,pause,reset;
    Label current,status;
    NotifyIcon tray;
    ContextMenuStrip trayMenu;
    ToolStripItem trayPause,trayReset;
    Icon clockIcon;
    Timer update;
    bool editorOpen;

    static Label Caption(int height,ContentAlignment align)
    {
        return new Label {Dock=DockStyle.Top,Height=height,TextAlign=align,AutoEllipsis=true};
    }

    protected override void StartModule()
    {
        Text="Таймер задач";
        ShowInTaskbar=false;
        Size=new Size(540,551);
        MinimumSize=new Size(430,440);
        Padding=new Padding(16,0,16,12);
        store=new TimerPresets(Path.Combine(Root,"timer-presets.json"));
        status=Caption(24,ContentAlignment.MiddleCenter);
        status.Dock=DockStyle.Bottom;
        status.ForeColor=MediaStyle.Sub;
        try { presets=store.Load(); }
        catch(Exception ex)
        {
            presets=TimerPresets.Defaults();
            MediaStyle.Status(status,"Пресеты. "+ex.GetBaseException().Message);
        }
        dial=new TimerDial(clock,StartPreset,PresetsDialog,()=>PresetsDialog(-1)){Dock=DockStyle.Fill};
        dial.UpdatePresets(presets);
        current=Caption(36,ContentAlignment.MiddleCenter);
        var footer=new FlowLayoutPanel {Dock=DockStyle.Bottom,AutoSize=true,WrapContents=true,Padding=new Padding(0,5,0,1)};
        pause=new MediaButton("Пауза",90,TogglePause);
        reset=new MediaButton("Сбросить",85,ResetClock);
        var settings=new MediaButton("Пресеты…",89,()=>PresetsDialog(-1));
        classic=new MediaButton("Классический журнал",179,OpenClassic);
        footer.Controls.AddRange(new Control[] {pause,reset,settings,classic});
        Controls.AddRange(new Control[]{dial,current,status,footer});
        KeyPreview=true;
        KeyDown+=(s,e)=> {
            if(e.KeyCode==Keys.Escape && !dial.Expanded)
            { Hide();e.Handled=true;e.SuppressKeyPress=true; }
            else if(e.KeyCode==Keys.E && e.Modifiers==Keys.Control)
            { PresetsDialog(-1);e.Handled=true;e.SuppressKeyPress=true; }
        };
        VisibleChanged+=delegate { if(!Visible)dial.Collapse(); };
        Hotkey(Keys.T,Open);
        SetupTray();
        if(String.IsNullOrEmpty(status.Text))MediaStyle.Status(status,"Потяните сектор наружу, чтобы открыть действия.");
        RefreshClock();
        update=Every(160,Tick);
        update.Stop();
    }

    protected override void Open()
    {
        Reveal();
        if(!editorOpen)dial.Focus();
    }

    void PresetsDialog(int index)
    {
        if(editorOpen)return;
        editorOpen=true;
        try
        {
            using(var editor=new TimerPresetEditor(presets,index,items=>{
                store.Save(items);
                presets=items;
                dial.UpdatePresets(presets);
                MediaStyle.Status(status,"Пресеты сохранены.");
            }))
                editor.ShowDialog(this);
        }
        finally { editorOpen=false;dial.Focus(); }
    }

    void StartPreset(int index)
    {
        clock.Start(presets[index]);
        update.Start();
        MediaStyle.Status(status,"");
        RefreshClock();
    }

    void TogglePause()
    {
        if(clock.Toggle())Completed();
        if(clock.Running)update.Start();
        else update.Stop();
        RefreshClock();
    }

    void ResetClock()
    {
        clock.Reset();
        update.Stop();
        MediaStyle.Status(status,"Потяните сектор наружу, чтобы открыть действия.");
        RefreshClock();
    }

    void Tick()
    {
        if(clock.Expire())Completed();
        if(clock.Preset!=null)RefreshClock();
    }

    void Completed()
    {
        update.Stop();
        if(tray!=null)
            tray.ShowBalloonTip(4500,"Таймер задач",clock.Preset.Name+" · время вышло",ToolTipIcon.Info);
    }

    void RefreshClock()
    {
        string summary=clock.Preset==null?"Выберите длительность":
            clock.Preset.Name+(clock.Finished?"  ·  Время вышло":
                "  ·  "+TimerPreset.Duration(clock.SecondsLeft)+(clock.Running?"":"  ·  Пауза"));
        if(current.Text!=summary)current.Text=summary;
        pause.Enabled=clock.Active;
        pause.Text=clock.Active && !clock.Running?"Продолжить":"Пауза";
        reset.Enabled=clock.Preset!=null;
        if(tray!=null)
        {
            trayPause.Enabled=pause.Enabled;
            trayPause.Text=pause.Text;
            trayReset.Enabled=reset.Enabled;
            string tooltip=clock.Preset==null?"sTools · Таймер задач":summary;
            if(tray.Text!=tooltip)tray.Text=tooltip.Length>63?tooltip.Substring(0,63):tooltip;
        }
        if(Visible)dial.Invalidate();
    }

    void SetupTray()
    {
        if(Environment.OSVersion.Platform!=PlatformID.Win32NT)return;
        clockIcon=ClockIcon();
        trayMenu=new ContextMenuStrip {Renderer=new MediaChoice.MenuPainter(),ForeColor=Ink,BackColor=MediaStyle.Field};
        trayMenu.Items.Add("Открыть таймер",null,(s,e)=>Open());
        trayPause=trayMenu.Items.Add("Пауза",null,(s,e)=>TogglePause());
        trayReset=trayMenu.Items.Add("Сбросить",null,(s,e)=>ResetClock());
        tray=new NotifyIcon {Icon=clockIcon,Visible=true,ContextMenuStrip=trayMenu,Text="sTools · Таймер задач"};
        tray.MouseClick+=(s,e)=>{ if(e.Button==MouseButtons.Left)Open(); };
        AppearanceChanged+=delegate { trayMenu.BackColor=MediaStyle.Field;trayMenu.ForeColor=Ink; };
    }

    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr handle);

    static Icon ClockIcon()
    {
        using(var image=new Bitmap(32,32))
        using(var g=Graphics.FromImage(image))
        using(var background=new SolidBrush(Color.FromArgb(32,42,49)))
        using(var line=new Pen(Color.FromArgb(142,222,210),2.6f))
        {
            g.SmoothingMode=SmoothingMode.AntiAlias;
            line.StartCap=line.EndCap=LineCap.Round;
            g.FillEllipse(background,1,1,30,30);
            g.DrawEllipse(line,6,6,20,20);
            g.DrawLines(line,new[]{new Point(16,10),new Point(16,16),new Point(21,19)});
            IntPtr handle=image.GetHicon();
            try { return (Icon)Icon.FromHandle(handle).Clone(); }
            finally { DestroyIcon(handle); }
        }
    }

    protected override void StopModule()
    {
        if(update!=null)update.Stop();
        if(tray!=null) { tray.Visible=false;tray.Dispose();tray=null; }
        if(trayMenu!=null) { trayMenu.Dispose();trayMenu=null; }
        if(clockIcon!=null) { clockIcon.Dispose();clockIcon=null; }
        StopClassic();
    }
}
