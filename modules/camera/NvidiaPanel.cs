using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

partial class Tool
{
    NvidiaSupport vfx=NvidiaSupport.Inspect();
    Label rtxInfo,rtxResult;
    MediaButton installRuntime,refreshRuntime,probeRuntime,gpuRuntime;
    RtxPackage package;
    string board="",probeText="";
    bool scanning;
    CancellationTokenSource nvidiaCheck;

    void SetupNvidia(Control.ControlCollection panel)
    {
        rtxInfo=Help("");
        rtxResult=Help("");
        rtxResult.ForeColor=MediaStyle.Text;
        installRuntime=Button("Сайт NVIDIA ↗",213,OpenNvidia);
        refreshRuntime=Button("Проверить",118,()=>RefreshNvidia(true));
        probeRuntime=Button("Тест RTX",213,TestNvidia);
        gpuRuntime=Button("Включить обработку на GPU",FieldWidth,delegate{
            engine.SelectedIndex=0;
            State("Выбрана обработка на GPU. Включите нужный эффект.");
        });
        hint.SetToolTip(installRuntime,"Открывает официальный сайт NVIDIA. Установите Video Effects вручную, если Windows подтверждает издателя.");
        hint.SetToolTip(refreshRuntime,"Обновить список видеокарт и найти пакет Video Effects после установки.");
        hint.SetToolTip(probeRuntime,"Проверить все три эффекта на тестовом кадре 720p. Камера и микрофон для теста не нужны.");
        // Only one wide button is visible next to «Проверить».
        panel.AddRange(new Control[]{rtxInfo,installRuntime,probeRuntime,refreshRuntime,gpuRuntime,rtxResult});
        Activated+=delegate{RefreshNvidia(false);};
        Shown+=delegate{ReadBoards();};
        ShowNvidia();
    }
    bool NeedsNvidia(Effect id)
    {
        return CameraAssets.Has(id,CameraAssets.Maxine) && (!vfx.Supports(id) || engine.SelectedIndex==1);
    }
    void ShowNvidia()
    {
        if(rtxInfo==null || qualityClosed)return;
        bool full=vfx.Supports(CameraAssets.Maxine);
        bool testing=nvidiaCheck!=null;
        bool cpu=engine.SelectedIndex==1;
        string title=board==""?(scanning?"Поиск видеокарты…":"Эффекты RTX"):board;
        string info=vfx.Hint;
        if(!full)
        {
            if(package==null)info+=" На сайте NVIDIA откройте Video Effects и выберите серию своей карты.";
            else info+=" Пакет для "+package+".";
        }
        else info+=cpu?" Сейчас выбран CPU.":" Для проверки выберите 720p → 1440p.";
        MediaStyle.Status(rtxInfo,title+"\n"+info);
        installRuntime.Visible=!full;
        string caption=package==null?"Сайт NVIDIA ↗":"Скачать с NVIDIA ↗";
        if(installRuntime.Text!=caption)installRuntime.Text=caption;
        probeRuntime.Visible=full;
        probeRuntime.Enabled=refreshRuntime.Enabled=!testing;
        gpuRuntime.Visible=vfx.Ready!=Effect.None && cpu;
        rtxResult.Visible=probeText!="";
        MediaStyle.Status(rtxResult,probeText);
    }
    void SetBoards(string[] names)
    {
        board=String.Join(", ",names);
        // Where two different generations are installed the SDK must be
        // chosen explicitly. Never guess based on an integrated display.
        var matches=names.Select(RtxPackage.Match).Where(p=>p!=null).Distinct().ToArray();
        package=matches.Length==1?matches[0]:null;
        ShowNvidia();
    }
    async void ReadBoards()
    {
        if(scanning || qualityClosed)return;
        scanning=true;
        try
        {
            string[] devices=await Task.Run(()=>RtxPackage.Boards());
            if(!qualityClosed)SetBoards(devices);
        }
        catch(Exception ex)
        {
            if(!qualityClosed)
            {
                SetBoards(new string[0]);
                hint.SetToolTip(rtxInfo,"Не удалось определить серию RTX. "+ex.GetBaseException().Message);
            }
        }
        finally
        {
            scanning=false;
            if(!qualityClosed){ShowNvidia();Reflow();}
        }
    }
    void RefreshNvidia(bool manual)
    {
        if(qualityClosed || initial || nvidiaCheck!=null)return;
        var found=NvidiaSupport.Inspect();
        bool changed=found.Ready!=vfx.Ready || found.Folder!=vfx.Folder || found.Hint!=vfx.Hint;
        if(!manual && !changed)return;
        vfx=found;
        probeText=manual && found.Ready==Effect.None?"Пакет пока не найден. После установки повторите проверку.":"";
        if(manual)ReadBoards();
        if(CameraAssets.Has(requested,CameraAssets.Maxine))Changed(true);
        else RefreshResolutionPanel();
        if(changed || manual)State(vfx.Hint);
        Reflow();
    }
    void GoNvidia(Effect id)
    {
        RefreshResolutionPanel();
        if(table!=null && !table.IsDisposed && table.Visible)table.Close();
        Activate();
        Reflow();
        rail.ScrollToChild(rtxInfo);
        State(!vfx.Supports(id)?vfx.Hint:"Для эффектов RTX выберите обработку на GPU или «Авто».");
    }
    void OpenNvidia()
    {
        string url=package==null?RtxPackage.Resources:package.Url;
        try
        {
            Process.Start(new ProcessStartInfo(url){UseShellExecute=true});
            probeText="Проверьте издателя в Windows. Если установка заблокирована, не обходите предупреждение.";
        }
        catch(Exception ex){probeText="Не удалось открыть сайт NVIDIA. "+ex.Message;}
        ShowNvidia();Reflow();
    }
    async void TestNvidia()
    {
        if(nvidiaCheck!=null || qualityClosed)return;
        var cancel=nvidiaCheck=new CancellationTokenSource();
        string exe=Application.ExecutablePath;
        probeText="Запускаю тест на кадре 720p…";
        ShowNvidia();Reflow();
        try{probeText=await Task.Run(()=>NvidiaProbe.Run(exe,cancel.Token));}
        catch(OperationCanceledException){probeText="Тест остановлен.";}
        catch(Exception ex){probeText="Ошибка теста. "+ex.GetBaseException().Message;}
        finally
        {
            cancel.Dispose();nvidiaCheck=null;
            if(!qualityClosed){ShowNvidia();Reflow();}
        }
    }
}
