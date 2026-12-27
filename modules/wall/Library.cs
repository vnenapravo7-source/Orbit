using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;

partial class Tool
{
    readonly Panel editor=new Panel{Dock=DockStyle.Fill},gallery=new Panel{Dock=DockStyle.Fill},
        queuePanel=new Panel{Dock=DockStyle.Fill};
    readonly MediaPage galleryBody=new MediaPage(),queueItems=new MediaPage();
    readonly MediaButton galleryTab=new MediaButton("Галерея · 20",152),queueTab=new MediaButton("Плейлист",130),
        previous=new MediaButton("Назад",94),nextMode=new MediaButton("Дальше",102);
    readonly MediaCheck covered=new MediaCheck("Пауза за развёрнутым окном",282),
        clock=new MediaCheck("Часы и дата",281),
        shuffle=new MediaCheck("Вперемешку",286),dayNight=new MediaCheck("Отдельная сцена ночью",286),
        editQueue=new MediaCheck("Добавлять в плейлист",236);
    readonly TextBox dayStart=new TextBox{Width=115,MaxLength=5,AccessibleName="Начало дня"},
        nightStart=new TextBox{Width=115,MaxLength=5,AccessibleName="Начало ночи"},
        tint=new TextBox{Width=260,MaxLength=7,AccessibleName="Цвет в формате #RRGGBB"};
    readonly MediaChoice night=new MediaChoice("Ночная сцена",286,Modes),period=new MediaChoice("Смена сцены",286,
        "Вручную","Через 5 минут","Через 15 минут","Через 30 минут","Каждый час","Каждые 3 часа","Каждые 12 часов","Каждые сутки");
    readonly List<int> queue=new List<int>();
    readonly Label count=MediaStyle.Label("",330,34);
    readonly System.Diagnostics.Stopwatch elapsed=System.Diagnostics.Stopwatch.StartNew();
    int tab;

    void ConfigureLibrary()
    {
        galleryTab.Click+=delegate{ShowLocal(1);};
        queueTab.Click+=delegate{ShowLocal(2);};
        previous.Click+=delegate{Navigate(-1);};
        nextMode.Click+=delegate{Navigate(1);};
        hint.SetToolTip(previous,"Предыдущая сцена в предпросмотре");
        hint.SetToolTip(nextMode,"Следующая сцена в предпросмотре");
        hint.SetToolTip(tint,"Например, #75C3FF. Очистите поле, чтобы вернуть цвет палитры.");
        hint.SetToolTip(covered,"Приостанавливать анимацию на мониторе, пока активное окно занимает всю рабочую область.");
        var title=MediaStyle.Row();
        title.Controls.AddRange(new Control[]{editQueue,count});
        gallery.Controls.AddRange(new Control[]{galleryBody,title});
        foreach(int i in Enumerable.Range(0,Modes.Length))
        {
            var tile=new SceneTile(i);
            hint.SetToolTip(tile,Modes[i]);
            tile.Click+=delegate
            {
                if(editQueue.Checked)
                {
                    if(!queue.Remove(i))
                    {
                        queue.Add(i);
                        if(queue.Count==1)PickMode(i);
                    }
                    QueueChanged();
                }
                else {PickMode(i);ShowLocal(0);}
            };
            galleryBody.Body.Controls.Add(tile);
        }
        galleryBody.Body.Resize+=delegate{LayoutTiles();};
        galleryBody.VisibleChanged+=delegate{if(galleryBody.Visible)LayoutTiles();};
        editQueue.CheckedChanged+=delegate{RefreshTiles();};
        var toolbar=MediaStyle.Row();
        toolbar.Controls.AddRange(new Control[]{
            new MediaButton("Добавить",114,delegate{editQueue.Checked=true;ShowLocal(1);}),
            new MediaButton("Все",70,delegate{queue.Clear();queue.AddRange(Enumerable.Range(0,Modes.Length));QueueChanged();}),
            new MediaButton("Очистить",108,delegate{queue.Clear();QueueChanged();})
        });
        var list=new Panel{Dock=DockStyle.Fill};
        list.Controls.AddRange(new Control[]{queueItems,toolbar});
        queueItems.Body.Resize+=delegate{SizeQueue();};
        queueItems.VisibleChanged+=delegate{if(queueItems.Visible)SizeQueue();};
        var settings=new MediaPage{Dock=DockStyle.Right,Width=320};
        settings.Body.Controls.AddRange(new Control[]{
            MediaStyle.Label("Смена сцен",285,25),period,shuffle,
            MediaStyle.Label("Во время паузы и ночного режима очередь сохраняет позицию.",286,54),
            dayNight,MediaStyle.Label("Начало дня",137,22),MediaStyle.Label("Начало ночи",137,22),
            new MediaInput(dayStart),new MediaInput(nightStart),MediaStyle.Label("Ночная сцена",285,25),night,
            MediaStyle.Label("Укажите местное время в формате ЧЧ:ММ. Ночью играет одна сцена.",288,62)
        });
        queuePanel.Controls.AddRange(new Control[]{list,settings});
        clock.CheckedChanged+=Changed;covered.CheckedChanged+=Changed;tint.TextChanged+=Changed;
        dayStart.TextChanged+=Changed;nightStart.TextChanged+=Changed;
        period.SelectedIndexChanged+=Changed;shuffle.CheckedChanged+=Changed;
        dayNight.CheckedChanged+=delegate{ScheduleControls();Changed(null,EventArgs.Empty);};
        night.SelectedIndexChanged+=Changed;
    }

    void ShowLocal(int index)
    {
        tab=index;
        external=index==3;
        catalog.Visible=external;
        local.Visible=!external;
        quick.Highlighted=editor.Visible=index==0;
        galleryTab.Highlighted=gallery.Visible=index==1;
        queueTab.Highlighted=queuePanel.Visible=index==2;
        original.Highlighted=external;
        previous.Visible=nextMode.Visible=index==0;
        if(index==1)
        {
            LayoutTiles();RefreshTiles();
            Report("Выберите сцену для просмотра или включите добавление в плейлист.");
        }
        if(index==2)
        {
            SizeQueue();
            Report("Меняйте порядок и время показа. Для сохранения нажмите «Применить».");
        }
        if(index==0 && draft!=null)Report(PreviewStatus(draft));
    }
    void ChangeColor(object sender,EventArgs e)
    {
        if(updating)return;
        if(tint.Text.Length>0)tint.Clear();
        else Changed(null,EventArgs.Empty);
    }
    void PickMode(int id)
    {
        updating=true;
        mode.SelectedIndex=id;
        updating=false;
        Changed(null,EventArgs.Empty);
    }
    void Navigate(int delta)
    {
        int id=sample==null?mode.SelectedIndex:sample.Player.DayMode;
        if(queue.Count<2)PickMode((id+Modes.Length+delta)%Modes.Length);
        else
        {
            int index=queue.IndexOf(id);
            if(index<0)index=delta>0?-1:0;
            PickMode(queue[(index+delta+queue.Count)%queue.Count]);
        }
    }
    string PreviewStatus(Scene scene)
    {
        string label=scene.IsNight(DateTime.Now)?"Ночь · "+Modes[scene.NightMode]:"Предпросмотр · "+Modes[scene.Mode];
        if(queue.Count>0)label+=" · в плейлисте "+queue.Count;
        return label+" · для сохранения нажмите «Применить».";
    }
    void ScheduleControls()
    {
        period.Enabled=shuffle.Enabled=queue.Count>=2;
        nightStart.Enabled=dayStart.Enabled=night.Enabled=dayNight.Checked;
    }
    void LoadSchedule(Scene scene)
    {
        queue.Clear();queue.AddRange(scene.Playlist);
        period.SelectedIndex=Array.IndexOf(Intervals,scene.Interval);
        shuffle.Checked=scene.Shuffle;
        dayNight.Checked=scene.DayNight;
        night.SelectedIndex=scene.NightMode;
        dayStart.Text=TimeText(scene.DayStart);
        nightStart.Text=TimeText(scene.NightStart);
        clock.Checked=scene.Clock;
        covered.Checked=scene.Covered;
        tint.Text=scene.Tint<0?"":"#"+scene.Tint.ToString("X6");
        QueueChanged();
    }
    void CaptureSchedule(Scene scene)
    {
        if(period.SelectedIndex<0)throw new InvalidDataException("Выберите интервал.");
        scene.Playlist=queue.ToArray();
        scene.Interval=Intervals[period.SelectedIndex];
        scene.Shuffle=shuffle.Checked;
        scene.DayNight=dayNight.Checked;
        scene.NightMode=night.SelectedIndex;
        try {scene.DayStart=ReadTime(dayStart.Text);scene.NightStart=ReadTime(nightStart.Text);}
        catch(InvalidDataException)
        {
            if(scene.DayNight)throw;
            scene.DayStart=420;scene.NightStart=1260;
        }
        scene.Clock=clock.Checked;
        scene.Covered=covered.Checked;
        scene.Tint=ReadTint(tint.Text);
    }
    void Snapshot()
    {
        var scene=Draft();
        var screen=screens.FirstOrDefault(x=>AllScreens || x.DeviceName==Monitor);
        if(screen==null)throw new InvalidOperationException("Сначала выберите монитор.");
        var size=screen.Bounds.Size;
        if(size.Width<1 || size.Height<1 || (long)size.Width*size.Height>36000000)
            throw new InvalidDataException("Размер снимка превышает 36 мегапикселей.");
        using(var picker=new SaveFileDialog{Filter="PNG|*.png",DefaultExt="png",FileName="sTools-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+".png"})
        {
            if(picker.ShowDialog(this)!=DialogResult.OK)return;
            using(var image=Still(size,scene,sample))image.Save(picker.FileName,ImageFormat.Png);
            Report("Сохранён кадр обоев · "+size.Width+" × "+size.Height);
        }
    }
    static Bitmap Still(Size size,Scene scene,Canvas sample)
    {
        // The text path writes opaque RGB through a GDI device context.
        // An ARGB surface would interpret a GDI glyph's high byte as alpha.
        var image=new Bitmap(size.Width,size.Height,PixelFormat.Format32bppRgb);
        try
        {
            using(var page=new Canvas(scene))
            using(var g=Graphics.FromImage(image))
            {
                if(sample!=null){page.Mode=sample.Mode;page.phase=sample.phase;}
                page.Draw(g,size);
            }
            return image;
        }
        catch {image.Dispose();throw;}
    }
}
