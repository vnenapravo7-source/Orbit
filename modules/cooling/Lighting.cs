using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

sealed class LightingBridge : IDisposable
{
    static readonly Encoding Utf8=new UTF8Encoding(false,true);
    internal sealed class Reply
    {
        public Device[] devices { get; set; }
        public string error { get; set; }
        public bool applied { get; set; }
    }

    internal sealed class Device
    {
        public string id { get; set; }
        public string name { get; set; }
        internal bool Usb;
        internal bool Direct;
        internal OpenRgbLighting.Effect[] Effects;
        public override string ToString(){return String.IsNullOrWhiteSpace(name)?"RGB-устройство":name;}
    }

    readonly string host;
    internal readonly UsbLighting Usb=new UsbLighting();
    readonly SemaphoreSlim channel=new SemaphoreSlim(1,1);
    Process worker;
    internal LightingBridge(string host){this.host=host;}

    internal async Task<Reply> Ask(object request)
    {
        await channel.WaitAsync();
        try{return await Query(request);}
        finally{channel.Release();}
    }

    async Task<Reply> Query(object request)
    {
        if(worker==null || worker.HasExited)
        {
            ResetWorker();
            worker=Process.Start(new ProcessStartInfo(host,"--lighting") {
                WorkingDirectory=Path.GetDirectoryName(host),UseShellExecute=false,CreateNoWindow=true,
                RedirectStandardInput=true,RedirectStandardOutput=true,StandardOutputEncoding=Utf8
            });
        }
        var format=new JavaScriptSerializer {MaxJsonLength=131072};
        var requestBytes=Utf8.GetBytes(format.Serialize(request)+"\n");
        var output=worker.StandardInput.BaseStream;
        await output.WriteAsync(requestBytes,0,requestBytes.Length);
        await output.FlushAsync();
        var input=worker.StandardOutput.ReadLineAsync();
        if(await Task.WhenAny(input,Task.Delay(6000))!=input)
        {
            ResetWorker();
            throw new IOException("Windows слишком долго отвечает на запрос подсветки.");
        }
        string line=await input;
        if(String.IsNullOrEmpty(line))throw new IOException("Не удалось открыть «Динамическое освещение» Windows.");
        var result=format.Deserialize<Reply>(line);
        if(result==null)throw new IOException("Нет ответа от подсветки.");
        if(!String.IsNullOrEmpty(result.error))throw new IOException(result.error);
        return result;
    }

    void ResetWorker()
    {
        if(worker==null)return;
        try
        {
            if(!worker.HasExited)
            {
                worker.StandardInput.Close();
                if(!worker.WaitForExit(350))worker.Kill();
            }
        }
        catch(InvalidOperationException){}
        finally{worker.Dispose();worker=null;}
    }

    public void Dispose()
    {
        try {ResetWorker();}
        finally {Usb.Dispose();}
    }
}

sealed class LightingPanel : Panel
{
    public sealed class Preset
    {
        public string Name { get; set; }
        public int Rgb { get; set; }
        public int Brightness { get; set; }
        public bool Enabled { get; set; }
        public int UsbOrder { get; set; }
        public string Effect { get; set; }
        public override string ToString(){return Name;}
    }

    readonly LightingBridge bridge;
    readonly OpenRgbLighting openRgb=new OpenRgbLighting();
    readonly string file;
    readonly JavaScriptSerializer format=new JavaScriptSerializer {MaxJsonLength=65536};
    readonly MediaChoice device=new MediaChoice("Устройство",190){SmoothChrome=true};
    readonly MediaChoice effect=new MediaChoice("Режим OpenRGB",279){SmoothChrome=true};
    readonly MediaChoice source=new MediaChoice("Источник устройств",279,"Динамическое освещение Windows","USB · контроллеры Corsair","OpenRGB · локальный сервер"){SmoothChrome=true};
    readonly MediaSlider leds=new MediaSlider("Светодиоды на канале",1,UsbLighting.MaximumLeds,16,278,"");
    readonly MediaChoice usbOrder=new MediaChoice("Порядок каналов USB",279,"RGB","RBG","GRB","GBR","BRG","BGR"){SmoothChrome=true};
    readonly MediaChoice saved=new MediaChoice("Профиль",170){SmoothChrome=true};
    readonly MediaSlider brightness=new MediaSlider("Яркость",0,100,100,278,"%");
    readonly MediaCheck power=new MediaCheck("Включена",150,true){SmoothChrome=true};
    readonly TextBox name=new TextBox {AccessibleName="Имя профиля",Width=134,MaxLength=40};
    readonly Label state=MediaStyle.Label("",606,38);
    readonly MediaButton apply, refresh;
    readonly LightingPalette palette;
    List<Preset> profiles=new List<Preset>();
    Color color=Color.FromArgb(110,207,189);
    bool busy;

    internal LightingPanel(LightingBridge bridge,string file)
    {
        this.bridge=bridge;this.file=file;
        Padding=new Padding(14,3,14,12);
        Dock=DockStyle.Fill;
        var page=new MediaPage();
        var top=new TableLayoutPanel{Width=619,Height=330,ColumnCount=2,RowCount=1,Margin=new Padding(2,2,2,5)};
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,311));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        var deviceGroup=new FlowLayoutPanel {Dock=DockStyle.Fill,BackColor=MediaStyle.Field,Padding=new Padding(9,4,0,0),Margin=new Padding(0,0,8,0)};
        var heading=MediaStyle.Label("Устройство",270,26);
        refresh=new MediaButton("Обновить",80,Scan){SmoothChrome=true};
        apply=new MediaButton("Применить",121,Apply,true){Enabled=false,SmoothChrome=true};
        deviceGroup.Controls.AddRange(new Control[]{heading,source,device,refresh,effect,leds,usbOrder,brightness,power,apply});
        foreach(var row in new Control[]{heading,source,refresh,effect,leds,usbOrder,brightness,apply})deviceGroup.SetFlowBreak(row,true);
        top.Controls.Add(deviceGroup,0,0);
        var colorGroup=new Panel{Dock=DockStyle.Fill,BackColor=MediaStyle.Field,Margin=Padding.Empty};
        palette=new LightingPalette(color){Location=new Point(8,4)};
        palette.Changed+=next=>color=next;
        colorGroup.Controls.Add(palette);
        top.Controls.Add(colorGroup,1,0);
        var profilesHeading=MediaStyle.Label("Профили",606,26);
        var deletePreset=new MediaButton("Удалить",96,RemovePreset){SmoothChrome=true};
        page.Body.Controls.AddRange(new Control[]{top,profilesHeading,saved,new MediaInput(name),
            new MediaButton("Сохранить",117,SavePreset){SmoothChrome=true},deletePreset,state});
        foreach(var row in new Control[]{top,profilesHeading,deletePreset,state})page.Body.SetFlowBreak(row,true);
        Controls.Add(page);
        effect.Visible=leds.Visible=usbOrder.Visible=false;
        usbOrder.SelectedIndex=0;
        source.SelectedIndex=0;
        source.SelectedIndexChanged+=delegate{
            device.Set(new LightingBridge.Device[0],0);
            Scan();
        };
        device.SelectedIndexChanged+=delegate{
            var selection=device.SelectedItem as LightingBridge.Device;
            leds.Visible=usbOrder.Visible=selection!=null && selection.Usb;
            effect.Visible=selection!=null && selection.Effects!=null;
            if(effect.Visible)
            {
                var options=selection.Effects.Cast<object>();
                if(selection.Direct)options=new object[]{"Сплошной цвет"}.Concat(options);
                effect.Set(options,0);
            }
            if(selection!=null)MediaStyle.Status(state,selection.Usb?
                "Укажите число светодиодов, подключённых к выбранному каналу.":
                "Цвет и яркость применяются к выбранному устройству.");
        };
        effect.SelectedIndexChanged+=delegate{
            var mode=effect.SelectedItem as OpenRgbLighting.Effect;
            if(mode!=null)MediaStyle.Status(state,mode.ColorMode==2?"Выбранный цвет применяется к эффекту.":
                "Эффект использует цвета и параметры устройства из OpenRGB.");
        };
        saved.SelectedIndexChanged+=delegate{UsePreset();};
        try
        {
            if(File.Exists(file) && new FileInfo(file).Length<=65536)
                profiles=format.Deserialize<List<Preset>>(File.ReadAllText(file))??profiles;
        }
        catch(Exception e){MediaStyle.Status(state,e.GetBaseException().Message);}
        profiles=profiles.Where(p=>p!=null && !String.IsNullOrWhiteSpace(p.Name)).Take(24).ToList();
        Colors();
    }

    void Colors()
    {
        saved.Set(new object[]{"Профили"}.Concat(profiles),0);
    }

    void UsePreset()
    {
        var entry=saved.SelectedItem as Preset;
        if(entry==null)return;
        name.Text=entry.Name;
        palette.SetColor(Color.FromArgb(unchecked((int)0xff000000)|(entry.Rgb&0xffffff)));
        brightness.Value=Math.Max(0,Math.Min(100,entry.Brightness));
        power.Checked=entry.Enabled;
        usbOrder.SelectedIndex=Math.Max(0,Math.Min(5,entry.UsbOrder));
        if(effect.Visible && !String.IsNullOrEmpty(entry.Effect))
            for(int i=0;i<effect.Count;i++)
            {
                effect.SelectedIndex=i;
                var mode=effect.SelectedItem as OpenRgbLighting.Effect;
                if(mode!=null && mode.Name==entry.Effect)break;
                if(i==effect.Count-1 || mode==null && entry.Effect=="Сплошной цвет"){effect.SelectedIndex=0;break;}
            }
    }

    void SavePreset()
    {
        string title=name.Text.Trim();
        if(title.Length==0){MediaStyle.Status(state,"Введите имя профиля.");return;}
        var copy=new List<Preset>(profiles);
        int index=copy.FindIndex(p=>String.Equals(p.Name,title,StringComparison.CurrentCultureIgnoreCase));
        var entry=new Preset{Name=title,Rgb=color.ToArgb()&0xffffff,Brightness=brightness.Value,Enabled=power.Checked,
            UsbOrder=usbOrder.SelectedIndex,Effect=effect.Visible?Convert.ToString(effect.SelectedItem):null};
        if(index<0)
        {
            if(copy.Count==24){MediaStyle.Status(state,"Доступно до 24 профилей.");return;}
            copy.Add(entry);
        }
        else copy[index]=entry;
        Store(copy,"Профиль сохранён.");
    }

    void RemovePreset()
    {
        var entry=saved.SelectedItem as Preset;
        if(entry==null)return;
        Store(profiles.Where(p=>p!=entry).ToList(),"Профиль удалён.");
    }

    void Store(List<Preset> copy,string message)
    {
        string temporary=file+"."+Guid.NewGuid().ToString("N")+".new";
        try
        {
            var bytes=new UTF8Encoding(false).GetBytes(format.Serialize(copy));
            using(var output=File.Open(temporary,FileMode.CreateNew,FileAccess.Write))
                output.Write(bytes,0,bytes.Length);
            if(File.Exists(file))File.Replace(temporary,file,null);
            else File.Move(temporary,file);
            profiles=copy;Colors();
            MediaStyle.Status(state,message);
        }
        catch(Exception e){MediaStyle.Status(state,e.GetBaseException().Message);}
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }

    internal async void Scan()
    {
        if(busy)return;
        int provider=source.SelectedIndex;
        busy=true;source.Enabled=refresh.Enabled=apply.Enabled=false;
        try
        {
            var selection=device.SelectedItem as LightingBridge.Device;
            string previous=selection==null?null:selection.id;
            var available=new List<LightingBridge.Device>();
            string note;
            if(provider==2)
            {
                available.AddRange(await Task.Run(()=>openRgb.List()));
                note="В OpenRGB нет устройств с доступным управлением цветом или эффектами.";
            }
            else if(provider==1)
            {
                available.AddRange(await Task.Run(()=>bridge.Usb.List()));
                note="Поддерживаемые USB-контроллеры Corsair не найдены.";
            }
            else
            {
                try
                {
                    var reply=await bridge.Ask(new {action="list"});
                    if(reply.devices!=null)available.AddRange(reply.devices);
                    note="Windows не обнаружила устройства динамического освещения.";
                }
                catch(Exception e)
                {
                    note=e.GetBaseException().Message;
                    if(note.IndexOf("0x80040154",StringComparison.OrdinalIgnoreCase)>=0)
                        note="Динамическое освещение Windows недоступно в этой системе.";
                }
            }
            if(IsDisposed)return;
            device.Set(available,available.FindIndex(item=>item.id==previous));
            MediaStyle.Status(state,available.Count==0?note:"Найдено устройств и каналов: "+available.Count+".");
        }
        catch(Exception e)
        {
            if(!IsDisposed)
            {
                device.Set(new LightingBridge.Device[0],0);
                MediaStyle.Status(state,e.GetBaseException().Message);
            }
        }
        finally{busy=false;if(!IsDisposed){source.Enabled=refresh.Enabled=true;apply.Enabled=device.Count>0;}}
    }

    async void Apply()
    {
        var selected=device.SelectedItem as LightingBridge.Device;
        if(busy || selected==null)return;
        int provider=source.SelectedIndex;
        Color picked=color;
        int level=brightness.Value;
        int count=leds.Value;
        int order=usbOrder.SelectedIndex;
        bool enabled=power.Checked;
        var mode=effect.SelectedItem as OpenRgbLighting.Effect;
        busy=true;source.Enabled=refresh.Enabled=apply.Enabled=false;
        try
        {
            if(selected.Usb)
            {
                var channels=OrderChannels(picked,order);
                await Task.Run(()=>bridge.Usb.Apply(selected.id,count,channels[0],channels[1],channels[2],level,enabled));
            }
            else if(provider==2)await Task.Run(()=>openRgb.Apply(selected.id,picked.R,picked.G,picked.B,level,enabled,mode));
            else await bridge.Ask(new {action="set",id=selected.id,rgb=new[]{(int)picked.R,picked.G,picked.B},
                brightness=level,enabled=enabled});
            if(!IsDisposed)MediaStyle.Status(state,"Подсветка обновлена.");
        }
        catch(Exception e){if(!IsDisposed)MediaStyle.Status(state,e.GetBaseException().Message);}
        finally{busy=false;if(!IsDisposed){source.Enabled=refresh.Enabled=true;apply.Enabled=device.Count>0;}}
    }

    internal static byte[] OrderChannels(Color color,int index)
    {
        string[] orders={"012","021","102","120","201","210"};
        string order=orders[Math.Max(0,Math.Min(orders.Length-1,index))];
        byte[] rgb={color.R,color.G,color.B};
        return new[]{rgb[order[0]-'0'],rgb[order[1]-'0'],rgb[order[2]-'0']};
    }
}
