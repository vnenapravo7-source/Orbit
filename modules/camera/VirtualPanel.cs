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
    MediaButton publish,install;
    Label componentState,componentInfo,onClosing;
    readonly MediaCheck keepTray=new MediaCheck("Оставлять трансляцию в трее",FieldWidth);
    bool changing;
    NotifyIcon liveIcon;

    void CreateVirtualPanel(Control body)
    {
        body.Controls.AddRange(new Control[]{
            componentState=MediaStyle.Label("sTools Camera",FieldWidth,42),
            publish=Button("Начать передачу",FieldWidth,ToggleBroadcast,true),
            MediaStyle.Label("Для звонков выберите sTools Camera. Приложения могут выбрать меньший размер. Вывод 4K доступен до 30 к/с.",FieldWidth,100),
            keepTray,onClosing=MediaStyle.Label("",FieldWidth,84),
            componentInfo=MediaStyle.Label("",FieldWidth,92),
            install=Button("Установить · UAC",FieldWidth,ChangeComponent),
            shareStudio,studioInfo=MediaStyle.Label("",FieldWidth,108)
        });
        componentState.ForeColor=MediaStyle.Text;
        publish.Enabled=install.Enabled=false;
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
            State("Не удалось проверить источник видео. "+ex.GetBaseException().Message);
        }
        OutputControls();
    }
    void OutputControls()
    {
        bool installed=component==VirtualSetup.Availability.Ready;
        bool active=broadcast!=null;
        bool missing=component==VirtualSetup.Availability.Missing;
        bool outdated=component==VirtualSetup.Availability.Outdated;
        keepTray.Enabled=installed || active;
        publish.Enabled=active || installed && !changing && session!=null;
        publish.Text=active?"Остановить передачу":"Начать передачу";
        compare.Enabled=session!=null && !active && !SharingVideo;
        studioInfo.Text=SharingVideo
            ? "Идёт запись с эффектами. Закрытие окна или отключение передачи уберёт камеру из записи."
            : "Без установки. Выберите «"+StudioVideo.Title+"» в «Студии записи». При старте окно камеры свернётся.";
        onClosing.Text=keepTray.Checked
            ?"После закрытия окна передача и жесты останутся включены. Остановка через красный значок в трее."
            :"Сверните окно на время звонка. Закрытие остановит передачу. Чёрный кадр действует и в звонке.";
        install.Visible=installed || missing || outdated;
        install.Enabled=!changing && !active;
        install.Text=changing?"Подтвердите в Windows…":missing?"Установить · UAC":"Удалить · UAC";
        componentState.Text="sTools Camera · "+(active?(broadcast.Running?(hidden?"чёрный кадр":"в эфире"):"подключение"):
            installed?(session==null?"включите камеру":"готова"):missing?"не установлена":"недоступна");
        if(installed)
            componentInfo.Text="Видео доступно только текущему пользователю. Удаление источника из Windows потребует прав администратора.";
        else if(missing)
            componentInfo.Text="Для передачи нужен источник sTools. Установка в Program Files потребует прав администратора. Автозапуска нет.";
        else if(outdated)
            componentInfo.Text="Версия источника отличается. Удалите прежний компонент и установите заново. Настройки сохранятся.";
        else if(component==VirtualSetup.Availability.Unsupported)
            componentInfo.Text="Нужна Windows 11 x64 с поддержкой виртуальных камер. Снимки и предпросмотр доступны отдельно.";
        else if(component==VirtualSetup.Availability.Conflict)
            componentInfo.Text="Имя источника занято другой программой. sTools не будет менять системные файлы.";
        else componentInfo.Text="Проверьте версию sTools и доступ к файлам виртуальной камеры.";
        Text="sTools · Камера"+(active || SharingVideo?(hidden?" · чёрный кадр":" · передача видео"):"");
        if(liveIcon!=null)
        {
            liveIcon.Text=hidden?"sTools Camera · чёрный кадр":"sTools Camera · идёт передача";
            liveIcon.ContextMenuStrip.Items[1].Text=PrivacyTitle();
        }
    }
    async void ChangeComponent()
    {
        if(changing || broadcast!=null || !install.Enabled || !install.Visible)return;
        bool add=component==VirtualSetup.Availability.Missing;
        changing=true;
        OutputControls();
        try
        {
            await Task.Run(()=>VirtualSetup.Change(add));
            if(!IsDisposed)State(add?"Источник установлен. Передача запускается отдельно.":"Источник удалён из Windows.");
        }
        catch(Exception ex)
        {
            if(!IsDisposed)State(ex.GetBaseException().Message);
        }
        finally
        {
            changing=false;
            if(!IsDisposed)InspectComponent();
        }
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
    void ShowOutput(){Reveal();SelectTab(3);}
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
            else State("Передача остановлена. Остался только предпросмотр.");
            return;
        }
        if(changing || session==null)return;
        InspectComponent();
        if(component!=VirtualSetup.Availability.Ready)return;
        int id=generation;
        VirtualCameraSession output=null;
        try
        {
            liveIcon=new NotifyIcon{Icon=OnAir(),Text="sTools Camera · подключение",ContextMenuStrip=BroadcastMenu(),Visible=true};
            liveIcon.MouseClick+=(s,e)=>{
                if(broadcast!=output)return;
                if(e.Button==MouseButtons.Left)ShowOutput();
            };
            int height=ResolutionHeight>0?ResolutionHeight:CaptureHeight;
            output=new VirtualCameraSession(height,rate.SelectedIndex==1,
                text=>Post(id,()=>{if(broadcast==output){OutputControls();State(text);}}),
                text=>Post(id,()=>{
                    if(broadcast!=output)return;
                    StopBroadcast();
                    if(!Visible || WindowState==FormWindowState.Minimized && !SharingVideo)Disconnect();
                    State(text);
                }));
            broadcast=output;
            OutputControls();
            Configure(false);
            State("Подключаю sTools Camera. Управление доступно через красный значок в трее.");
        }
        catch
        {
            StopBroadcast();
            throw;
        }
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
        try{old.Dispose();}
        finally
        {
            OutputControls();
            if(session!=null)Configure(false);
        }
    }
}
