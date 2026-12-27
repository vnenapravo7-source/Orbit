using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows.Forms;

sealed partial class CameraOptions
{
    internal string ClapDevice;
    internal HandActions Gestures;
}

partial class Tool
{
    sealed partial class Settings
    {
        public string ClapDevice;
    }

    readonly MediaChoice clapInput=new MediaChoice("Источник хлопков",FieldWidth);
    bool fillingClapDevices;
    int clapRefresh;

    void AttachClapSelector(Control parent,int insertAfter)
    {
        var title=MediaStyle.Label("Источник хлопков",FieldWidth-120);
        var refreshInput=Button("Обновить",106,RefreshClapDevices);
        var controls=new Control[]{title,refreshInput,clapInput};
        foreach(var control in controls)
        {
            parent.Controls.Add(control);
            parent.Controls.SetChildIndex(control,insertAfter++);
        }
        FillClapDevices(new List<ClapDevice>());
        clapInput.SelectedIndexChanged+=delegate
        {
            if(fillingClapDevices || initial)return;
            var selected=clapInput.SelectedItem as ClapDevice;
            if(selected==null)return;
            config.ClapDevice=selected.Id;
            hint.SetToolTip(clapInput,selected.Name);
            Changed(false);
        };
        hint.SetToolTip(title,"Слушать хлопки можно через другой микрофон. Переключается всегда микрофон Windows по умолчанию.");
        Action visibility=delegate{
            foreach(var control in controls)control.Visible=clap.Checked;
            if(!clap.Checked){clapRefresh++;return;}
            if(IsHandleCreated)RefreshClapDevices();
        };
        clap.CheckedChanged+=delegate{visibility();};
        Shown+=delegate{visibility();};
        visibility();
    }

    void FillClapDevices(List<ClapDevice> inputs)
    {
        int selected=ClapDevice.Choose(inputs,config.ClapDevice);
        fillingClapDevices=true;
        try
        {
            clapInput.Set(inputs,selected);
            hint.SetToolTip(clapInput,inputs[selected].Name+
                ". Выбранный источник слышит хлопки. Переключается только основной микрофон Windows.");
        }
        finally {fillingClapDevices=false;}
    }

    async void RefreshClapDevices()
    {
        int request=++clapRefresh;
        try
        {
            var list=await Task.Run(()=>ClapListener.Devices());
            if(!IsDisposed && request==clapRefresh)FillClapDevices(list);
        }
        catch(Exception ex)
        {
            if(!IsDisposed && request==clapRefresh)
                State("Не удалось получить список микрофонов. "+ex.GetBaseException().Message);
        }
    }

    void ConfigureGestures(CameraOptions options)
    {
        options.ClapDevice=config.ClapDevice;
        options.Gestures=HandActions.None;
        if(!options.Hands)return;
        // A missing background is a fail-closed output, never a request to
        // toggle manual privacy. Only an explicit privacy hold can be undone.
        if(palm.Checked && (!options.Hidden || hidden))options.Gestures|=HandActions.Palm;
        if(fist.Checked)options.Gestures|=HandActions.Fist;
        if(victory.Checked && !options.Hidden)options.Gestures|=HandActions.Victory;
        if(wave.Checked && !options.Hidden)options.Gestures|=HandActions.Wave;
        options.Hands=options.Gestures!=HandActions.None;
    }

    void HandleGesture(Pose pose)
    {
        if(session==null || !session.AcceptGesture(pose))return;
        if(pose==Pose.Cover && cover.Checked || pose==Pose.Palm && palm.Checked)Black();
        else if(pose==Pose.Fist && fist.Checked)Command(2);
        else if(!hidden && pose==Pose.Wave && wave.Checked)Snapshot(false);
        else if(!hidden && pose==Pose.Victory && victory.Checked)Command(1);
    }
}
