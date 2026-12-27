using System;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

sealed partial class CameraOptions
{
    internal HandActions Gestures;
    internal GestureDelays Delays;
}

partial class Tool
{
    sealed partial class Settings
    {
        public int CoverHold=500,PalmHold=950,ShushHold=850,VictoryHold=900,HornsHold=950,FistHold=1000;
        internal void CopyDelays(Settings old)
        {
            CoverHold=old.CoverHold;
            PalmHold=old.PalmHold;
            ShushHold=old.ShushHold;
            VictoryHold=old.VictoryHold;
            HornsHold=old.HornsHold;
            FistHold=old.FistHold;
        }
    }
    static MediaSlider DelaySlider(string name,int milliseconds)
    {
        var slider=new MediaSlider("Удержание",5,50,milliseconds/50,FieldWidth);
        slider.Formatter=v=>(v*50)+" мс";
        slider.AccessibleName="Время срабатывания · "+name;
        return slider;
    }
    readonly MediaSlider waitCover=DelaySlider("Объектив",500);
    readonly MediaSlider waitPalm=DelaySlider("Ладонь",950);
    readonly MediaSlider waitShush=DelaySlider("Тшш",850);
    readonly MediaSlider waitVictory=DelaySlider("Два пальца",900);
    readonly MediaSlider waitHorns=DelaySlider("Коза",950);
    readonly MediaSlider waitFist=DelaySlider("Кулак",1000);
    void LoadDelays(Settings c)
    {
        waitCover.Value=(GestureDelays.Clamp(c.CoverHold,500)+25)/50;
        waitPalm.Value=(GestureDelays.Clamp(c.PalmHold,950)+25)/50;
        waitShush.Value=(GestureDelays.Clamp(c.ShushHold,850)+25)/50;
        waitVictory.Value=(GestureDelays.Clamp(c.VictoryHold,900)+25)/50;
        waitHorns.Value=(GestureDelays.Clamp(c.HornsHold,950)+25)/50;
        waitFist.Value=(GestureDelays.Clamp(c.FistHold,1000)+25)/50;
    }
    void SaveDelays(Settings c)
    {
        c.CoverHold=waitCover.Value*50;
        c.PalmHold=waitPalm.Value*50;
        c.ShushHold=waitShush.Value*50;
        c.VictoryHold=waitVictory.Value*50;
        c.HornsHold=waitHorns.Value*50;
        c.FistHold=waitFist.Value*50;
    }
    void DelayVisibility()
    {
        waitCover.Visible=cover.Enabled && cover.Checked;
        waitPalm.Visible=palm.Enabled && palm.Checked;
        waitShush.Visible=shush.Enabled && shush.Checked;
        waitVictory.Visible=victory.Enabled && victory.Checked;
        waitHorns.Visible=horns.Enabled && horns.Checked;
        waitFist.Visible=fist.Enabled && fist.Checked;
    }
    bool changingMicrophone,awaitingShot;
    int shotRequestAt;
    void ConfigureGestures(CameraOptions options)
    {
        options.Gestures=HandActions.None;
        options.Delays=new GestureDelays
        {
            Cover=waitCover.Value*50,
            Palm=waitPalm.Value*50,
            Shush=waitShush.Value*50,
            Victory=waitVictory.Value*50,
            Horns=waitHorns.Value*50,
            Fist=waitFist.Value*50
        };
        if(!options.Hands)return;
        // A missing background is a fail-closed output, never a request to
        // toggle manual privacy. Only an explicit privacy hold can be undone.
        if(palm.Checked && (!options.Hidden || hidden))options.Gestures|=HandActions.Palm;
        if(fist.Enabled && fist.Checked)options.Gestures|=HandActions.Fist;
        if(shush.Checked && shush.Enabled)options.Gestures|=HandActions.Shush;
        if(horns.Checked && !options.Hidden)options.Gestures|=HandActions.Horns;
        if(victory.Checked && !options.Hidden)options.Gestures|=HandActions.Victory;
        options.Hands=options.Gestures!=HandActions.None;
    }
    void HandleGesture(Pose pose)
    {
        if(session==null || !session.AcceptGesture(pose))return;
        if(pose==Pose.Cover && cover.Checked || pose==Pose.Palm && palm.Checked)Black();
        else if(pose==Pose.Shush && shush.Checked && shush.Enabled)ToggleMicrophone();
        else if(pose==Pose.Fist && fist.Enabled && fist.Checked && RecordingIndicator.Running())Command(3);
        else if(!hidden && pose==Pose.Horns && horns.Checked)Command(1);
        else if(!hidden && pose==Pose.Victory && victory.Checked)
            Snapshot(false);
    }
    async void ToggleMicrophone()
    {
        if(changingMicrophone)return;
        changingMicrophone=true;
        int id=generation;
        try
        {
            bool? muted=await Task.Run(()=>DefaultMicrophone.ToggleDefault(()=>Volatile.Read(ref generation)==id));
            if(id!=generation || IsDisposed)return;
            string result=muted==null?"Сменился микрофон. Повторите жест.":muted.Value?"Микрофон выключен":"Микрофон включён";
            State(result);
            ShowGesture(new GestureInfo(Pose.Shush,1,1,muted.HasValue,result));
        }
        catch(Exception ex)
        {
            if(id==generation && !IsDisposed)State("Проверьте микрофон по умолчанию в Windows. "+ex.GetBaseException().Message);
        }
        finally{changingMicrophone=false;}
    }
    void CancelPendingSnapshot()
    {
        awaitingShot=false;
    }
    void Snapshot(bool manual)
    {
        if(session==null || hidden || sending || awaitingShot || saving || choosing)return;
        if(manual && preview.Frame!=null)
        {
            CompletePendingSnapshot(preview.Frame);
            return;
        }
        // While hidden in the tray the preview buffer may contain an old
        // frame. Ask the pipeline for one new processed frame after the sign.
        awaitingShot=true;
        shotRequestAt=Environment.TickCount;
        shot.Enabled=false;
        State("Получаю снимок с камеры…");
        Configure(false,freshDisplay:true);
    }
    async void CompletePendingSnapshot(Bitmap frame)
    {
        if(sending || session==null || hidden)return;
        bool oneFrame=awaitingShot;
        awaitingShot=false;
        sending=true;shot.Enabled=false;
        int id=generation,version=revision;
        try
        {
            using(var owned=(Bitmap)frame.Clone())
            {
                // Leave the mailbox callback before starting a modal message
                // loop. The editor owns neither the camera nor any hotkeys.
                await Task.Yield();
                if(id!=generation || version!=revision || hidden || IsDisposed)return;
                if(oneFrame && (!Visible || WindowState==FormWindowState.Minimized))Configure(false);
                State("Снимок открыт в редакторе.");
                ShowShot(owned);
            }
        }
        catch(Exception e)
        {
            if(id==generation && !IsDisposed)State("Не удалось открыть снимок. "+e.GetBaseException().Message);
        }
        finally
        {
            sending=false;
            if(!IsDisposed)shot.Enabled=session!=null && !hidden && preview.Frame!=null;
        }
    }
}
