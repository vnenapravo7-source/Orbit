using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Forms;

sealed class TimerPresetEditor : Orbit
{
    readonly List<TimerPreset> items;
    readonly Action<List<TimerPreset>> commit;
    readonly ListBox list=new ListBox { Dock=DockStyle.Fill,AccessibleName="Список пресетов",IntegralHeight=false };
    readonly TextBox name=new TextBox { MaxLength=32, AccessibleName="Название пресета" };
    readonly TextBox time=new TextBox { MaxLength=8, AccessibleName="Длительность в минутах" };
    readonly Label status=new Label { Dock=DockStyle.Bottom,Height=33,ForeColor=MediaStyle.Sub };
    readonly MediaButton delete,add;

    internal TimerPresetEditor(IReadOnlyList<TimerPreset> source,int index,Action<List<TimerPreset>> save,bool dark)
    {
        items=source.ToList();commit=save;
        BackColor=dark?Color.FromArgb(30,32,39):Color.FromArgb(237,234,228);
        ForeColor=dark?Color.FromArgb(236,238,243):Color.FromArgb(37,37,40);
        Text="Пресеты таймера";
        FormBorderStyle=FormBorderStyle.FixedToolWindow;
        StartPosition=FormStartPosition.CenterParent;
        Padding=new Padding(18,0,18,14);
        ClientSize=new Size(432,368);
        ShowInTaskbar=false;
        list.Items.AddRange(items.Cast<object>().ToArray());
        var actions=new FlowLayoutPanel { Dock=DockStyle.Bottom,Height=43,FlowDirection=FlowDirection.RightToLeft };
        var ok=new MediaButton("Сохранить",112,Save,true);
        var cancel=new MediaButton("Отмена",84,()=>DialogResult=DialogResult.Cancel);
        delete=new MediaButton("Удалить",76,Delete);
        add=new MediaButton("Добавить",88,()=> {
            list.SelectedIndex=-1;
            Fill();
            name.Focus();
        }) { Enabled=items.Count<TimerPresets.Limit };
        actions.Controls.AddRange(new Control[]{ok,cancel,delete,add});
        var fields=new TableLayoutPanel {Dock=DockStyle.Bottom,Height=69,ColumnCount=2,RowCount=2,Padding=new Padding(0,4,0,0)};
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,60));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,40));
        fields.RowStyles.Add(new RowStyle(SizeType.Absolute,24));
        fields.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        fields.Controls.Add(new Label {Text="Название", Dock=DockStyle.Fill},0,0);
        fields.Controls.Add(new Label {Text="Минуты", Dock=DockStyle.Fill},1,0);
        fields.Controls.Add(new MediaInput(name){Dock=DockStyle.Fill},0,1);
        fields.Controls.Add(new MediaInput(time){Dock=DockStyle.Fill},1,1);
        Controls.AddRange(new Control[]{list,fields,status,actions});
        list.SelectedIndexChanged+=delegate { Fill(); };
        list.SelectedIndex=index>=0 && index<items.Count?index:items.Count==TimerPresets.Limit?0:-1;
        Fill();
        AcceptButton=ok;
        CancelButton=cancel;
        Shown+=delegate { name.Focus();name.SelectAll(); };
    }

    void Fill()
    {
        int index=list.SelectedIndex;
        name.Text=index<0?"":items[index].Name;
        time.Text=(index<0?TimeSpan.FromMinutes(5):TimeSpan.FromSeconds(items[index].Seconds)).
            ToString(@"hh\:mm\:ss",CultureInfo.InvariantCulture);
        delete.Enabled=index>=0;
        MediaStyle.Status(status,index<0?"Новый пресет. До "+TimerPresets.Limit+" на круге.":"Редактируется «"+items[index].Name+"».");
    }

    void Save()
    {
        int minutes;
        bool parsed=Int32.TryParse(time.Text.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out minutes);
        var preset=new TimerPreset {Name=name.Text.Trim(),Seconds=parsed && minutes>=1 && minutes<=240?minutes*60:0};
        if(!TimerPresets.Valid(preset)) { MediaStyle.Status(status,"Укажите имя и длительность от 1 до 240 минут.");return; }
        var result=items.ToList();
        if(list.SelectedIndex>=0)result[list.SelectedIndex]=preset;
        else result.Add(preset);
        Apply(result);
    }

    void Delete()
    {
        if(list.SelectedIndex<0)return;
        var result=items.ToList();
        result.RemoveAt(list.SelectedIndex);
        Apply(result);
    }

    void Apply(List<TimerPreset> result)
    {
        try {
            commit(result);
            DialogResult=DialogResult.OK;
        }
        catch(IOException ex) { MediaStyle.Status(status,ex.Message); }
        catch(UnauthorizedAccessException ex) { MediaStyle.Status(status,ex.Message); }
    }
}
