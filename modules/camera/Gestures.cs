using System;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

sealed partial class CameraOptions
{
    internal HandActions Gestures;
}

partial class Tool
{
    bool changingMicrophone,awaitingShot;
    int shotRequestAt;
    void ConfigureGestures(CameraOptions options)
    {
        options.Gestures=HandActions.None;
        if(!options.Hands)return;
        // A missing background is a fail-closed output, never a request to
        // toggle manual privacy. Only an explicit privacy hold can be undone.
        if(palm.Checked && (!options.Hidden || hidden))options.Gestures|=HandActions.Palm;
        if(fist.Checked)options.Gestures|=HandActions.Fist;
        if(shush.Checked && shush.Enabled)options.Gestures|=HandActions.Shush;
        if(horns.Checked && !options.Hidden)options.Gestures|=HandActions.Horns;
        if(victory.Checked && !options.Hidden)options.Gestures|=HandActions.Victory;
        if(wave.Checked && !options.Hidden)options.Gestures|=HandActions.Wave;
        options.Hands=options.Gestures!=HandActions.None;
    }
    void HandleGesture(Pose pose)
    {
        if(session==null || !session.AcceptGesture(pose))return;
        if(pose==Pose.Cover && cover.Checked || pose==Pose.Palm && palm.Checked)Black();
        else if(pose==Pose.Shush && shush.Checked && shush.Enabled)ToggleMicrophone();
        else if(pose==Pose.Fist && fist.Checked)Command(3);
        else if(!hidden && pose==Pose.Horns && horns.Checked)Command(1);
        else if(!hidden && (pose==Pose.Wave && wave.Checked || pose==Pose.Victory && victory.Checked))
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
