using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

sealed class ProfileDialog : Orbit
{
    readonly TextBox edit=new TextBox { MaxLength=40, AccessibleName="Имя профиля" };
    internal string NameValue { get { return edit.Text.Trim(); } }

    internal ProfileDialog(CoolingProfiles profiles,string initial,bool remove)
    {
        Text=remove ? "Удалить профиль" : "Сохранить профиль";
        FormBorderStyle=FormBorderStyle.FixedToolWindow;
        Padding=new Padding(18,0,18,14);
        ClientSize=new Size(504,remove?144:191);
        edit.Text=initial;
        var note=new Label { Dock=DockStyle.Fill, TextAlign=ContentAlignment.MiddleLeft,UseMnemonic=false };
        var name=new MediaInput(edit) { Dock=DockStyle.Top,Visible=!remove };
        Action explain=delegate {
            note.Text=remove ? "Удалить «"+initial+"» из списка? Текущая кривая останется открытой." :
                NameValue.Length==0 ? "Без имени сохранится только текущая кривая. Она откроется при запуске." :
                profiles.Contains(NameValue) ? "Это имя уже есть. Сохранение заменит профиль и запомнит текущую кривую." :
                    "Будут сохранены кривая, задержка, гистерезис и выбранные датчики.";
        };
        var row=new FlowLayoutPanel { Dock=DockStyle.Bottom,Height=46,FlowDirection=FlowDirection.RightToLeft };
        var ok=new MediaButton(remove?"Удалить":"Сохранить",150,delegate {
            if (!remove && NameValue.Length>0 && !CoolingProfiles.ValidName(NameValue))
            {
                note.Text="Укажите имя до 40 знаков без & и служебных символов.";
                return;
            }
            DialogResult=DialogResult.OK;
        },true);
        var cancel=new MediaButton("Отмена",114,()=>DialogResult=DialogResult.Cancel);
        row.Controls.AddRange(new Control[]{ok,cancel});
        Controls.AddRange(new Control[]{note,name,row});
        CancelButton=cancel;
        AcceptButton=remove ? cancel : ok;
        edit.TextChanged+=delegate { explain(); ok.Text=profiles.Contains(NameValue) ? "Заменить" : "Сохранить"; };
        if (profiles.Contains(NameValue) && !remove) ok.Text="Заменить";
        explain();
        if (!remove) Shown+=delegate { edit.Focus(); edit.SelectAll(); };
    }
}

sealed class FanExchange : Orbit
{
    readonly FanConfiguration file;
    readonly string folder;
    readonly Tool.Settings current;
    readonly TextBox name=new TextBox { Text="sTools", MaxLength=40, AccessibleName="Имя новой кривой" };
    readonly MediaChoice input=new MediaChoice("Кривая из файла",400);
    readonly MediaChoice channels=new MediaChoice("Вентилятор из файла",400);
    readonly MediaChoice source=new MediaChoice("Датчик в FanControl",400);
    readonly Label importNote=Caption(54),exportNote=Caption(60),channelNote=Caption(65);
    readonly Sensor[] available;
    readonly FanTarget[] targets;
    readonly MediaButton openChannel;
    internal FanConfiguration.Entry[] Imported { get; private set; }
    internal bool OpenSelected { get; private set; }
    internal string OpenChannelId { get; private set; }
    internal string Exported { get; private set; }

    static Label Caption(int height)
    {
        return new Label { UseMnemonic=false, Dock=DockStyle.Top, Height=height, AutoEllipsis=true,
            TextAlign=ContentAlignment.MiddleLeft, ForeColor=MediaStyle.Sub };
    }
    static Control Pair(string caption,Control field)
    {
        var row=new Panel { Dock=DockStyle.Top,Height=43,Padding=new Padding(0,3,0,3) };
        var label=Caption(35);
        label.Text=caption;
        label.Width=161;
        label.Dock=DockStyle.Left;
        field.Dock=DockStyle.Fill;
        row.Controls.AddRange(new Control[]{field,label});
        return row;
    }
    internal FanExchange(string path,Tool.Settings settings,Sensor[] available,FanTarget[] targets)
    {
        this.available=available;
        this.targets=targets;
        current=settings;
        folder=Path.GetDirectoryName(path);
        file=new FanConfiguration(CoolingProfiles.ReadConfig(path));
        Text="Кривые FanControl "+file.Version;
        FormBorderStyle=FormBorderStyle.FixedToolWindow;
        Padding=new Padding(20,0,20,16);
        ClientSize=new Size(636,616);
        var head=Caption(34);
        head.ForeColor=Ink;
        head.Text="Кривые · "+file.Graphs.Length+" из "+file.CurveCount+"   ·   Каналы в файле · "+file.Channels.Length;
        input.Set(file.Graphs,0);
        input.Enabled=input.Count>0;
        input.SelectedIndexChanged+=delegate { Describe(); };
        var import=new MediaButton("Открыть в sTools",183,delegate {
            var graph=input.SelectedItem as FanConfiguration.Entry;
            if (graph==null) return;
            Imported=new[]{graph};
            OpenSelected=true;
            DialogResult=DialogResult.OK;
        }) { Enabled=input.Enabled };
        var importAll=new MediaButton("Импортировать все",186,delegate{
            Imported=file.Graphs;
            DialogResult=DialogResult.OK;
        },true){Enabled=input.Enabled};
        var importBar=new FlowLayoutPanel { Dock=DockStyle.Top,Height=46,FlowDirection=FlowDirection.RightToLeft };
        importBar.Controls.AddRange(new Control[]{import,importAll});
        channels.Set(file.Channels,0);
        channels.Enabled=channels.Count>0;
        channels.SelectedIndexChanged+=delegate{DescribeChannel();};
        openChannel=new MediaButton("Открыть канал и кривую",229,delegate {
            var channel=channels.SelectedItem as FanConfiguration.Channel;
            var graph=file.LinkedGraph(channel);
            if(graph==null || FanConfiguration.MatchTarget(channel.Id,targets)==null)return;
            OpenChannelId=channel.Id;
            Imported=new[]{graph};
            OpenSelected=true;
            DialogResult=DialogResult.OK;
        });
        var channelBar=new FlowLayoutPanel { Dock=DockStyle.Top,Height=46,FlowDirection=FlowDirection.RightToLeft };
        channelBar.Controls.Add(openChannel);
        var section=Caption(40);
        section.ForeColor=Ink;
        section.Text="Добавить текущую кривую sTools в копию файла";
        source.Set(file.Sources,0);
        name.Enabled=source.Enabled=file.CanExport;
        string why=file.Version<270 ? "Для записи копии нужен файл FanControl 270–291." :
            "В файле нет датчиков температуры. Сначала сохраните в FanControl кривую с датчиком.";
        exportNote.Text=file.CanExport ?
            "Выберите источник в FanControl. В копии все выходы отключены. Для управления укажите кривую и включите нужные вентиляторы в FanControl." : why;
        var row=new FlowLayoutPanel { Dock=DockStyle.Bottom,Height=46,FlowDirection=FlowDirection.RightToLeft };
        var create=new MediaButton("Сохранить копию",188,SaveCopy,true) { Enabled=file.CanExport };
        var cancel=new MediaButton("Закрыть",116,()=>DialogResult=DialogResult.Cancel);
        row.Controls.AddRange(new Control[]{create,cancel});
        Controls.AddRange(new Control[]{exportNote,Pair("Датчик",source),Pair("Имя кривой",new MediaInput(name)),
            section,importBar,importNote,Pair("Кривая из файла",input),
            channelBar,channelNote,Pair("Канал из файла",channels),head,row});
        CancelButton=cancel;
        Describe();
        DescribeChannel();
    }
    void DescribeChannel()
    {
        var channel=channels.SelectedItem as FanConfiguration.Channel;
        openChannel.Enabled=false;
        if(channel==null){channelNote.Text="В файле нет каналов с идентификатором.";return;}
        var sensor=FanConfiguration.MatchSensor(channel.SensorId,available,true);
        var target=FanConfiguration.MatchTarget(channel.Id,targets);
        var graph=file.LinkedGraph(channel);
        openChannel.Enabled=target!=null && graph!=null;
        channelNote.Text="Кривая · "+(channel.Curve??"нет")+"   ·   "+
            (channel.SensorId.Length==0?"Датчик не назначен":
                sensor==null?"Парный датчик сейчас не найден":"Датчик · "+sensor.Reading)+
            "\r\n"+(target==null?"Управляемый канал не сопоставлен":target.ToString())+
            (target!=null && graph==null?" · Нет однозначной совместимой кривой":"")+
            "\r\n"+channel.Id;
    }
    void Describe()
    {
        var graph=input.SelectedItem as FanConfiguration.Entry;
        if (graph==null)
        {
            importNote.Text="Можно импортировать график, линию или постоянный процент. В файле нет совместимой кривой.";
            return;
        }
        importNote.Text="Точек в кривой — "+graph.Settings.Graph().Count+". "+
            (graph.Source.Length==0?"":FanConfiguration.MatchSensor(graph.Source,available,false)==null?
                "Исходный датчик не найден. ":"Найден исходный датчик. ")+
            (graph.Adjusted ?
                "Адаптация до целых значений, от 20 %. Рост без задержки, с 90 °C всегда 100 %." :
                "Исходная конфигурация останется без изменений.");
    }
    void SaveCopy()
    {
        try
        {
            string json=file.Export(name.Text.Trim(),source.SelectedItem as string,current);
            using (var dialog=new SaveFileDialog { Filter="Профиль FanControl (*.json)|*.json",
                FileName="sTools-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+".json", DefaultExt="json",
                Title="Новая конфигурация FanControl", InitialDirectory=folder, RestoreDirectory=true,OverwritePrompt=false })
            {
                if (dialog.ShowDialog(this)!=DialogResult.OK) return;
                if (File.Exists(dialog.FileName)) throw new IOException("Выберите новое имя. sTools не заменяет конфигурации FanControl.");
                FanConfiguration.SaveCopy(dialog.FileName,json);
                Exported=dialog.FileName;
                DialogResult=DialogResult.OK;
            }
        }
        catch (Exception e) { Warn(e.Message); }
    }
}
