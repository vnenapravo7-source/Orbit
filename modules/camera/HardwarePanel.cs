using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using Setting=VideoInput.Setting;

partial class Tool
{
    // Hardware and COM delegates are used only on the owning UI apartment.
    readonly List<Setting> hardware=new List<Setting>();
    readonly List<Action> hardwareViews=new List<Action>();
    readonly MediaChoice adjustmentView=new MediaChoice("Настроить",FieldWidth,"Коррекция sTools","Датчик и объектив");
    readonly Control[] softwareControls;
    bool updatingHardware;
    void ShowAdjustments()
    {
        bool sensor=adjustmentView.SelectedIndex==1;
        pages[0].Body.SuspendLayout();
        try{foreach(var control in softwareControls)control.Visible=!sensor;}
        finally{pages[0].Body.ResumeLayout();}
        pages[4].Visible=sensor;
        if(sensor)ReadHardware();
        Reflow();
    }
    double deviceRate;
    string DeviceId
    {
        get{return devices.SelectedIndex>=0 && devices.SelectedIndex<deviceIds.Count ? deviceIds[devices.SelectedIndex]:null;}
    }
    int CaptureHeight {get{return new[]{720,1080,1440,2160}[Math.Max(0,size.SelectedIndex)];}}
    string HardwareId(Setting p){return (DeviceId??devices.SelectedItem as string)+" / "+p.Name;}
    internal int AntiFlickerMode
    {
        get
        {
            var p=hardware.Find(s=>s.Index==Setting.Flicker);
            return p==null || !p.SupportsManual?-1:p.Auto?3:p.Current;
        }
    }
    internal void SetAntiFlicker(int mode)
    {
        var p=hardware.Find(s=>s.Index==Setting.Flicker);
        if(p==null || mode<0 || mode>2 || mode<p.Min || mode>p.Max)
        {
            State("Этот режим антимерцания не поддерживается камерой.");
            RefreshResolutionPanel();
            return;
        }
        ApplyHardware(p,mode,false,false);
    }
    void ClearHardware()
    {
        hardware.Clear();hardwareViews.Clear();
        var body=pages[4].Body;
        while(body.Controls.Count>0)body.Controls[0].Dispose();
        body.Controls.Add(MediaStyle.Label("Включите камеру, чтобы увидеть настройки её датчика и объектива.",FieldWidth,74));
        ShowAdjustments();
        if(config!=null)RefreshResolutionPanel();
    }
    void ShowHardware()
    {
        updatingHardware=true;
        try{foreach(var draw in hardwareViews)draw();}
        finally{updatingHardware=false;}
        RefreshResolutionPanel();
    }
    void ReadHardware()
    {
        if(hardware.Count==0 || !pages[4].Visible)return;
        foreach(var p in hardware)
        {
            if(!p.Auto)continue;
            try{p.Read();}
            catch(Exception ex)
            {
                State("Камера не вернула «"+p.Name+"». "+ex.Message);
                break;
            }
        }
        ShowHardware();
    }
    void ApplyHardware(Setting p,int value,bool automatic,bool reset)
    {
        if(updatingHardware || !hardware.Contains(p))return;
        try
        {
            if(!automatic)value=Math.Min(value,p.Limit(deviceRate));
            p.Apply(value,automatic);
            if(reset)config.Controls.Remove(HardwareId(p));
            else config.Controls[HardwareId(p)]=new HardwareValue{Value=p.Current,Auto=p.Auto};
            if(!automatic && (p.Current!=value || p.Auto))
                State("Камера изменила параметр «"+p.Name+"». Показано значение устройства.");
            Changed(false);
        }
        catch(Exception ex){State("Не удалось изменить «"+p.Name+"». "+ex.Message);}
        ShowHardware();
    }
    static string SettingValue(Setting p,int v)
    {
        if(p.Index==Setting.Exposure)return Setting.ExposureLabel(v);
        if(p.Index==Setting.WhiteBalance && v>1000)return v+" К";
        if(p.Index==Setting.Flicker)return v==1?"50 Гц":v==2?"60 Гц":v==3?"Авто":"Выкл.";
        return v.ToString();
    }
    void HardwareRow(FlowLayoutPanel page,Setting p)
    {
        if(p.Index==Setting.Flicker)
        {
            var rates=new[]{0,1,2,3}.Where(v=>v==3?p.SupportsAuto || p.Auto:v>=p.Min && v<=p.Max).ToList();
            var select=new MediaChoice("Антимерцание",138);
            select.Set(rates.Select(v=>SettingValue(p,v)),rates.IndexOf(AntiFlickerMode));
            select.SelectedIndexChanged+=delegate
            {
                if(updatingHardware || select.SelectedIndex<0)return;
                int value=rates[select.SelectedIndex];
                if(value==3)ApplyHardware(p,p.Current,true,false);else SetAntiFlicker(value);
            };
            page.Controls.Add(MediaStyle.Label("Мерцание",117));
            page.Controls.Add(select);
            hardwareViews.Add(delegate{select.SelectedIndex=rates.IndexOf(AntiFlickerMode);});
            return;
        }
        int limit=p.Limit(deviceRate);
        long count=((long)limit-p.Min)/p.Step;
        int n=(int)Math.Min(10000,Math.Max(1L,count));
        Func<int,int> tick=v=>(int)(p.Min+((count*v+n/2)/n)*p.Step);
        Func<int,int> position=v=>count==0?0:(int)((Math.Min(limit,Math.Max(v,p.Min))-(long)p.Min)*n/(count*p.Step));
        var track=new MediaSlider(p.Index==Setting.Exposure?"Выдержка":p.Name,0,n,position(Math.Min(p.Default,limit)),FieldWidth);
        track.Formatter=v=>SettingValue(p,p.Auto?p.Current:tick(v));
        track.ValueChanged+=delegate{if(!updatingHardware && track.Enabled)ApplyHardware(p,tick(track.Value),false,false);};
        var automatic=new MediaCheck("Авто",111,p.Auto);
        automatic.Enabled=p.SupportsManual && p.SupportsAuto;
        automatic.CheckedChanged+=delegate
        {
            if(!updatingHardware)ApplyHardware(p,p.Current,automatic.Checked,false);
        };
        var reset=Button("Сброс",141,()=>ApplyHardware(p,p.Default,p.SupportsAuto,true));
        page.Controls.AddRange(new Control[]{track,automatic,reset});
        hardwareViews.Add(delegate
        {
            track.Enabled=p.SupportsManual && !p.Auto && count!=0;
            track.Value=position(p.Current);track.Invalidate();
            automatic.Checked=p.Auto;
            reset.Enabled=p.SupportsManual || p.SupportsAuto;
        });
        if(p.Index==Setting.Exposure)
        {
            var info=MediaStyle.Label("",FieldWidth,64);
            page.Controls.Add(info);
            hardwareViews.Add(delegate
            {
                info.Text=p.Current>limit && p.Auto
                    ?"Автоматическая выдержка может снизить частоту кадров. Для ручной настройки выключите «Авто»."
                    :"При "+deviceRate.ToString("0.#")+" к/с предел ручной выдержки  "+Setting.ExposureLabel(limit)+".";
            });
        }
    }
    void RestoreHardware()
    {
        double negotiated=session.Input.NegotiatedRate;
        HardwarePanel(session.Input.Controls().ToArray(),
            negotiated>0 && negotiated<=240?negotiated:rate.SelectedIndex==1?60:30);
    }
    void HardwarePanel(Setting[] controls,double fps)
    {
        ClearHardware();
        var page=pages[4].Body;
        page.Controls[0].Dispose();
        deviceRate=fps;
        var unique=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var properties=new HashSet<int>();
        foreach(var p in controls)
            if(p!=null && !String.IsNullOrWhiteSpace(p.Name) && p.Step>0 && p.Min<p.Max &&
               !properties.Contains(p.Index) && unique.Add(p.Name.Trim()))
            {
                properties.Add(p.Index);
                hardware.Add(p);
            }
        if(hardware.Count==0)
        {
            page.Controls.Add(Help("Камера не передаёт параметры датчика. Выберите «Коррекция sTools»."));
            return;
        }
        if(hardware.Any(p=>p.SupportsAuto))
            page.Controls.Add(Button("Авто для всех",FieldWidth,delegate
            {
                foreach(var p in hardware)if(p.SupportsAuto)ApplyHardware(p,p.Current,true,false);
            }));
        foreach(var p in hardware)
        {
            HardwareValue value;
            string oldKey=devices.SelectedItem+" / "+p.Name;
            bool known=config.Controls.TryGetValue(HardwareId(p),out value);
            if(!known && DeviceId!=null)known=config.Controls.TryGetValue(oldKey,out value);
            if(known && value!=null && value.Value>=p.Min && value.Value<=p.Max &&
               (value.Auto?p.SupportsAuto:p.SupportsManual))
            {
                try
                {
                    p.Apply(value.Auto?value.Value:Math.Min(value.Value,p.Limit(fps)),value.Auto);
                    if(HardwareId(p)!=oldKey)
                    {
                        config.Controls[HardwareId(p)]=value;
                        config.Controls.Remove(oldKey);
                    }
                }
                catch(Exception ex){State("Не удалось восстановить «"+p.Name+"». "+ex.Message);}
            }
            HardwareRow(page,p);
        }
        page.Controls.Add(MediaStyle.Label("Настройки меняют изображение на самой камере. Доступные параметры зависят от устройства.",FieldWidth,100));
        ShowHardware();
    }
}
