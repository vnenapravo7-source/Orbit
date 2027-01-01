using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

partial class Tool
{
    VirtualCameraSession broadcast;
    StudioLink studio;
    bool SharingVideo {get{return studio!=null && studio.Connected;}}
    readonly MediaCheck shareStudio=new MediaCheck("Передавать в «Студию»",FieldWidth);
    Label studioInfo;
    VirtualSetup.Availability component=VirtualSetup.Availability.Unavailable;
    MediaButton publish,install,removeSource,checkSource;
    Label componentState,componentInfo,onClosing,transmission;
    readonly MediaCheck keepTray=new MediaCheck("Оставлять трансляцию в трее",FieldWidth);
    bool changing;
    NotifyIcon liveIcon;
    string outputFailure;
    bool offerDirect;
    MediaButton publishDirect,grantViewer,rejectViewer;
    Label directInfo,viewerInfo;
    DirectConsent.Viewer shownViewer;

    int BroadcastHeight
    {
        get{return VirtualFrames.ResolveHeight(ResolutionHeight,CaptureHeight,session==null?Size.Empty:session.Input.Size);}
    }
    void SyncBroadcastFormat()
    {
        if(broadcast==null || session==null || changing)return;
        int height=BroadcastHeight;
        bool fast=rate.SelectedIndex==1;
        if(broadcast.Format==VirtualFrames.Format(height,fast))return;
        // The session-only object has an immutable list of media types.
        // Replace the output, keeping the camera, effects and tray alive.
        var old=broadcast;
        broadcast=null;
        old.Dispose();
        try
        {
            Attach(height,fast,old.IsDirect);
            State("Применяю "+height+"p. При необходимости снова выберите "+broadcast.DisplayName+".");
        }
        catch(Exception ex)
        {
            StopBroadcast();
            OutputError(VirtualMedia.Describe(ex,"Смена формата"));
        }
    }

    void CreateVirtualPanel(Control body)
    {
        body.Controls.AddRange(new Control[]{
            componentState=MediaStyle.Label("sTools Camera",FieldWidth,25),
            publish=Button("Начать передачу",FieldWidth,ToggleBroadcast,true),
            transmission=Help(""),
            publishDirect=Button("Подключить DirectShow",FieldWidth,()=>BeginBroadcast(true)),
            directInfo=Help(""),
            viewerInfo=Help(""),
            grantViewer=Button("Разрешить",161,()=>DecideViewer(true),true),
            rejectViewer=Button("Отклонить",167,()=>DecideViewer(false)),
            keepTray,onClosing=Help(""),
            componentInfo=Help(""),
            install=Button("Установить · UAC",FieldWidth,()=>ChangeComponent(
                component==VirtualSetup.Availability.Missing?VirtualSetup.Action.Install:VirtualSetup.Action.Update)),
            removeSource=Button("Удалить · UAC",161,()=>ChangeComponent(VirtualSetup.Action.Remove)),
            checkSource=Button("Проверить",167,delegate{outputFailure=null;InspectComponent();}),
            shareStudio,studioInfo=Help("")
        });
        componentState.ForeColor=MediaStyle.Text;
        publish.Enabled=install.Enabled=removeSource.Enabled=false;
    }
    void DecideViewer(bool allow)
    {
        var consent=broadcast==null?null:broadcast.Consent;
        var item=shownViewer;
        if(consent==null || !consent.Decide(item,allow))return;
        State(allow?"Разрешено до остановки передачи · "+item.Title:"Запрос отклонён · "+item.Title);
        OutputControls();
    }

    void DirectControls(bool installed)
    {
        bool active=broadcast!=null && broadcast.IsDirect;
        publishDirect.Visible=installed && offerDirect && broadcast==null;
        publishDirect.Enabled=installed && session!=null && !changing;
        directInfo.Visible=active || installed && offerDirect && broadcast==null;
        directInfo.Text=active?
            "Выберите «"+DirectRegistration.Name+"» в программе для звонков. Пока вы не разрешите доступ здесь, программа увидит чёрный кадр.":
            "Для настольных программ x64 с поддержкой DirectShow. Устройство доступно только до остановки передачи.";
        var consent=active?broadcast.Consent:null;
        shownViewer=active?consent.Pending:null;
        var permitted=active?consent.Granted:null;
        var current=shownViewer??permitted;
        viewerInfo.Visible=current!=null;
        viewerInfo.Text=current==null?"":(shownViewer!=null?"Запрос видео · ":"Доступ разрешён · ")+current.Title;
        hint.SetToolTip(viewerInfo,current==null?"":current.Path);
        grantViewer.Visible=rejectViewer.Visible=shownViewer!=null;
    }
    void OutputError(string value)
    {
        outputFailure=value;
        OutputControls();
        // The panel contains the exact stage and HRESULT. The line under
        // the preview describes what still works instead of repeating it.
        State(pages[OutputSection].Expanded && session!=null?
            "Предпросмотр доступен. Видео в звонки не передаётся.":
            "Не удалось подключить sTools Camera. Подробности в разделе «Передача видео».");
    }
    void ConfigureStudio()
    {
        if(session==null || !shareStudio.Checked)
        {
            StopStudio();
            OutputControls();
            return;
        }
        if(studio!=null)return;
        int id=generation;
        StudioLink link=null;
        link=new StudioLink((on,error)=>Post(id,()=>{
            if(studio!=link)return;
            if(error!=null){StopStudio();State(error);}
            if(on && SharingVideo && Visible)WindowState=FormWindowState.Minimized;
            if(!SharingVideo && broadcast==null && WindowState==FormWindowState.Minimized)
                Disconnect();
            else Configure(false);
            OutputControls();
        }));
        studio=link;
        link.Start();
    }
    void StopStudio()
    {
        var old=studio;
        studio=null;
        if(old!=null)old.Dispose();
    }
    void InspectComponent()
    {
        try{component=VirtualSetup.Status();}
        catch(Exception ex)
        {
            component=VirtualSetup.Availability.Unavailable;
            OutputError(VirtualMedia.Describe(ex,"Проверка источника"));
            return;
        }
        OutputControls();
    }
    void OutputControls()
    {
        bool installed=component==VirtualSetup.Availability.Ready;
        bool active=broadcast!=null;
        bool missing=component==VirtualSetup.Availability.Missing;
        bool outdated=component==VirtualSetup.Availability.Outdated;
        bool direct=active && broadcast.IsDirect;
        if(!installed)offerDirect=false;
        DirectControls(installed);
        keepTray.Enabled=installed || active;
        publish.Enabled=active || installed && !changing && session!=null;
        publish.Text=active?"Остановить передачу":installed && outputFailure!=null?"Повторить запуск":"Начать передачу";
        compare.Enabled=session!=null && !hidden;
        studioInfo.Text=SharingVideo
            ? "Идёт запись с эффектами. Закрытие окна или отключение передачи уберёт камеру из записи."
            : "Без установки. Выберите «"+StudioVideo.Title+"» в «Студии записи». При старте окно камеры свернётся.";
        onClosing.Text=keepTray.Checked
            ?"После закрытия окна передача и жесты останутся включены. Остановка через красный значок в трее."
            :"Сверните окно на время звонка. Закрытие остановит передачу. Чёрный кадр действует и в звонке.";
        install.Visible=missing || outdated;
        removeSource.Visible=installed || outdated;
        install.Enabled=checkSource.Enabled=removeSource.Enabled=!changing && !active;
        install.Text=missing?"Установить источник · UAC":"Обновить источник · UAC";
        bool off=active && (hidden || broadcast.Frames.Hidden);
        componentState.Text=(direct?"DirectShow":active?broadcast.DisplayName:"sTools Camera")+" · "+(changing?"ожидание Windows":active?
            (!broadcast.Running?"подключение":off?"чёрный кадр":broadcast.Connected?"в эфире":"ожидание звонка"):
            installed?(outputFailure!=null?"передача остановлена":session==null?"включите камеру":"установлена"):
            outdated?"нужно обновление":missing?"не установлена":"недоступна");
        transmission.ForeColor=outputFailure==null?MediaStyle.Sub:MediaStyle.Accent;
        transmission.Text=outputFailure??(direct && !broadcast.Connected?"Ожидаю запрос видео · до "+broadcast.TargetHeight+"p, "+broadcast.Rate+" к/с.":active?
            OutputDescription(broadcast.TargetHeight,broadcast.Rate,broadcast.ConsumerHeight,
                off,broadcast.Delivery.Read(Environment.TickCount),broadcast.DisplayName) :
            "");
        transmission.Visible=active || outputFailure!=null;
        onClosing.Visible=false;
        studioInfo.Visible=false;
        componentInfo.Visible=!installed && !missing && !outdated;
        hint.SetToolTip(keepTray,onClosing.Text);
        hint.SetToolTip(shareStudio,studioInfo.Text);
        hint.SetToolTip(transmission,transmission.Text+(active?
            "\nПовторы и защитные чёрные кадры не входят в число новых.":""));
        if(installed)
            componentInfo.Text="Видео доступно текущему пользователю. Удаление источника потребует прав администратора.";
        else if(missing)
            componentInfo.Text="Для передачи нужен источник sTools. Установка в Program Files потребует прав администратора. Автозапуска нет.";
        else if(outdated)
            componentInfo.Text="Обновите источник. Windows запросит подтверждение. Настройки камеры сохранятся.";
        else if(component==VirtualSetup.Availability.Unsupported)
            componentInfo.Text="Нужна Windows 11 x64 с поддержкой виртуальных камер. Снимки и предпросмотр доступны отдельно.";
        else if(component==VirtualSetup.Availability.Conflict)
            componentInfo.Text="Имя источника занято другой программой. sTools не будет менять системные файлы.";
        else componentInfo.Text="Проверьте версию sTools и доступ к файлам виртуальной камеры.";
        Text="sTools · Камера"+(active || SharingVideo?(hidden?" · чёрный кадр":" · передача видео"):"");
        if(liveIcon!=null)
        {
            liveIcon.Text=componentState.Text;
            liveIcon.ContextMenuStrip.Items[1].Text=PrivacyTitle();
        }
    }
    async void ChangeComponent(VirtualSetup.Action action)
    {
        var button=action==VirtualSetup.Action.Remove?removeSource:install;
        if(changing || broadcast!=null || !button.Enabled || !button.Visible)return;
        outputFailure=null;
        changing=true;
        OutputControls();
        try
        {
            await Task.Run(()=>{DirectRegistration.Cleanup();VirtualSetup.Change(action);});
            if(!IsDisposed)State(action==VirtualSetup.Action.Install?"Источник установлен. Передача запускается отдельно.":
                action==VirtualSetup.Action.Update?"Источник обновлён. Теперь можно включить передачу.":"Источник удалён из Windows.");
        }
        catch(Exception ex)
        {
            if(!IsDisposed)OutputError(ex.GetBaseException().Message);
        }
        finally
        {
            changing=false;
            if(!IsDisposed)InspectComponent();
        }
    }
    internal static string OutputDescription(int maximum,int rate,int height,bool privacy,string speed,
        string name=VirtualCameraSession.Name)
    {
        string title="Выход до "+maximum+"p, "+rate+" к/с.";
        if(height==0)return title+" В звонке выберите "+name+".";
        return title+" Запрос "+height+"p.\n"+(privacy?"Включён чёрный кадр.":
            speed.Length==0?"Измеряю частоту…":speed);
    }
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);
    static Icon OnAir()
    {
        using(var image=new Bitmap(24,24))
        using(var g=Graphics.FromImage(image))
        {
            g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.FillEllipse(Brushes.White,1,1,21,21);
            g.FillEllipse(Brushes.OrangeRed,3,3,17,17);
            IntPtr handle=image.GetHicon();
            try{return (Icon)Icon.FromHandle(handle).Clone();}
            finally{DestroyIcon(handle);}
        }
    }
    internal static bool MayKeepTray(bool agree,bool active,bool indicator)
    {
        return agree && active && indicator;
    }
    void HideCamera()
    {
        if(!MayKeepTray(keepTray.Checked,broadcast!=null && broadcast.Running,liveIcon!=null && liveIcon.Visible))
        {
            CloseSession();
            return;
        }
        StopStudio();
        OutputControls();
        if(download!=null)download.Cancel();
        if(saveTimer.Enabled)Save();
        Configure(false);
    }
    void ShowOutput(){Reveal();SelectTab(OutputSection);}
    ContextMenuStrip BroadcastMenu()
    {
        var menu=new ContextMenuStrip{ShowImageMargin=false,ShowCheckMargin=false,
            BackColor=MediaStyle.Field,ForeColor=MediaStyle.Text,Font=Font,Renderer=new MediaChoice.MenuPainter()};
        menu.Items.Add("Открыть камеру",null,delegate{ ShowOutput(); });
        menu.Items.Add(PrivacyTitle(),null,delegate{ Black(); });
        menu.Items.Add("Остановить передачу",null,delegate{ if(broadcast!=null)ToggleBroadcast(); });
        foreach(ToolStripItem item in menu.Items)
        {
            item.AutoSize=false;
            item.Width=Math.Max(Font.Height*14,TextRenderer.MeasureText(item.Text,Font).Width+32);
            item.Height=Font.Height*2;
            item.ForeColor=MediaStyle.Text;
        }
        return menu;
    }
    void ToggleBroadcast()
    {
        if(broadcast!=null)
        {
            StopBroadcast();
            if(!Visible || WindowState==FormWindowState.Minimized && !SharingVideo)Disconnect();
            else State(outputFailure??"Передача остановлена. Остался только предпросмотр.");
            return;
        }
        BeginBroadcast(false);
    }
    void BeginBroadcast(bool direct)
    {
        if(changing || session==null || broadcast!=null || direct && !offerDirect)return;
        if(!direct)offerDirect=false;
        outputFailure=null;
        InspectComponent();
        if(component!=VirtualSetup.Availability.Ready)return;
        try
        {
            // Assign before showing, so even a failed tray registration is
            // disposed by StopBroadcast and cannot leave a hidden output.
            liveIcon=new NotifyIcon();
            liveIcon.Icon=OnAir();
            liveIcon.Text="sTools Camera · подключение";
            liveIcon.ContextMenuStrip=BroadcastMenu();
            liveIcon.Visible=true;
            liveIcon.MouseClick+=(s,e)=>{
                if(broadcast!=null && e.Button==MouseButtons.Left)ShowOutput();
            };
            Attach(BroadcastHeight,rate.SelectedIndex==1,direct);
            Configure(false);
            State("Подключаю sTools Camera. Управление доступно через красный значок в трее.");
        }
        catch(Exception ex)
        {
            StopBroadcast();
            OutputError(VirtualMedia.Describe(ex,"Подключение sTools Camera"));
        }
    }
    void Attach(int height,bool fast,bool direct)
    {
        int id=generation;
        VirtualCameraSession output=null;
        output=new VirtualCameraSession(height,fast,
            text=>Post(id,()=>{
                if(broadcast!=output)return;
                OutputControls();State(text);
                if(output.IsDirect && shownViewer!=null && liveIcon!=null && (!Visible || WindowState==FormWindowState.Minimized))
                    liveIcon.ShowBalloonTip(4500,"Запрос камеры","Подтвердите доступ в sTools · Камера.",ToolTipIcon.Info);
            }),
            text=>Post(id,()=>{
                if(broadcast!=output)return;
                if(!direct)offerDirect=output.CanOfferDirect;
                StopBroadcast();
                if(!Visible || WindowState==FormWindowState.Minimized && !SharingVideo)Disconnect();
                OutputError(text);
            }),new VirtualMedia(),direct);
        outputFailure=null;
        broadcast=output;
        OutputControls();
    }
    void StopBroadcast()
    {
        var old=broadcast;
        broadcast=null;
        if(liveIcon!=null)
        {
            var icon=liveIcon.Icon;
            var menu=liveIcon.ContextMenuStrip;
            liveIcon.Dispose();liveIcon=null;
            if(menu!=null)menu.Dispose();
            if(icon!=null)icon.Dispose();
        }
        if(old==null)return;
        try{old.Dispose();outputFailure=old.LastError;}
        finally
        {
            OutputControls();
            if(session!=null)Configure(false);
        }
    }
}
