using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

// A normal owned modeless window. All controls use the same theme, DPI policy,
// keyboard handling and scroll rail as the live camera preview.
sealed class CameraTable : Orbit
{
    internal sealed class Entry
    {
        internal readonly Effect Flag;
        internal readonly string Name,Description;
        internal Entry(Effect flag,string name,string description)
        { Flag=flag;Name=name;Description=description; }
    }
    internal static readonly Entry[] Features={
        new Entry(Effect.Natural,"Цвет кожи и баланс белого","Компенсация оттенка лампы или экрана"),
        new Entry(Effect.PortraitLight,"Свет на лице","Мягкая подсветка человека отдельно от фона"),
        new Entry(Effect.Highlights,"Защита светлых участков","Смягчение ярких бликов и контрового света"),
        new Entry(Effect.Flicker,"Антимерцание","Частота ламп в настройках устройства"),
        new Entry(Effect.Temporal,"Временной шумодав","Снижает шум между кадрами с учётом движения"),
        new Entry(Effect.Noise,"Нейрошумодав","Уменьшает зерно до увеличения изображения"),
        new Entry(Effect.Upscale,"Сверхразрешение","Нейросети ×1,5 и ×2 для выбранного размера"),
        new Entry(Effect.EspcnFast,"ESPCN · быстро","Увеличивает детали в цвете до ×2"),
        new Entry(Effect.EspcnFine,"ESPCN · точно","Более сложная сеть для мелкого текста и лица"),
        new Entry(Effect.NvidiaClean,"RTX · очистка","Убирает артефакты сжатия до увеличения"),
        new Entry(Effect.NvidiaSuper,"RTX · Super Resolution","Восстановление деталей через NVIDIA Maxine"),
        new Entry(Effect.NvidiaScale,"RTX · Upscale","Масштабирование с настройкой резкости"),
        new Entry(Effect.Beauty,"Ретушь · 384","Тон, текстура кожи и глаза · быстрее"),
        new Entry(Effect.BeautyFine,"Ретушь · 512","Детальный анализ крупного плана вместо 384"),
        new Entry(Effect.VideoMatte,"Видеомаска RVM","Стабильные края человека при движении"),
        new Entry(Effect.Relight,"Направленный свет","Виртуальная лампа над лицом и плечами"),
        new Entry(Effect.Raisr,"Intel RAISR","Увеличение ×1,5 или ×2 на CPU"),
        new Entry(Effect.Dvd,"FastDVDnet","Подавление шума по пяти кадрам"),
        new Entry(Effect.RealVideo,"RealBasicVSR","Восстановление по трём кадрам записи · до 4K"),
        new Entry(Effect.MultiFrame,"Детали в движении","Совмещает соседние кадры и уменьшает рябь"),
        new Entry(Effect.Detail,"Восстановление деталей","Чётче мелкая фактура и контуры"),
        new Entry(Effect.Deblock,"Коррекция MJPEG","Смягчает блоки после сжатия камеры"),
        new Entry(Effect.Motion,"Коррекция смаза","Компенсирует небольшой линейный смаз"),
        new Entry(Effect.Night,"Нейроосветление","Для очень тёмных помещений"),
        new Entry(Effect.Framing,"Автокадрирование","Плавно удерживает лицо в центре"),
        new Entry(Effect.Stabilize,"Стабилизация","Компенсирует дрожание, слегка обрезает края"),
        new Entry(Effect.Lens,"Коррекция объектива","Выпрямляет края широкоугольного кадра"),
        new Entry(Effect.Hair,"Маска волос","Более точное выделение для раздела «Фон»"),
        new Entry(Effect.Depth,"Глубина резкости","Меняет размытие в зависимости от расстояния"),
        new Entry(Effect.Telemetry,"Статистика","Скорость, задержка и размер кадра"),
        new Entry(Effect.Real,"Real-ESRGAN ×2","Снимки и файлы · фактура и микроконтраст"),
        new Entry(Effect.Swin,"Swin2SR ×2","Снимки и файлы · восстановление текстур"),
        new Entry(Effect.SwinLight,"Swin2SR Light ×2","Снимки и файлы · облегчённый вариант"),
        new Entry(Effect.RestoreFace,"GFPGAN 1.4","Может изменить черты лица на фото и видео")
    };
    sealed class Line : Panel
    {
        internal readonly MediaCheck Toggle;
        internal readonly Label Title,Description,SizeLabel,Status;
        internal readonly MediaButton Fetch;
        internal readonly Entry Spec;
        internal bool editing;
        internal Line(Entry spec, Action<Effect,bool> change,Action<Effect> fetch)
        {
            Spec=spec;
            DoubleBuffered=ResizeRedraw=true;
            Margin=new Padding(0,0,0,2);
            Height=62;
            Toggle=new MediaCheck("",48){AccessibleName=spec.Name};
            Toggle.CheckedChanged+=delegate{if(!editing)change(spec.Flag,Toggle.Checked);};
            Title=MediaStyle.Label(spec.Name,300);
            Title.ForeColor=MediaStyle.Text;
            Description=MediaStyle.Label(spec.Description,300);
            SizeLabel=MediaStyle.Label("",88);
            Status=MediaStyle.Label("",120);
            Fetch=new MediaButton("Скачать",100,()=>fetch(spec.Flag)){AccessibleName="Пакет · "+spec.Name};
            Title.Cursor=Description.Cursor=Cursors.Hand;
            Title.Click+=delegate{if(Toggle.Enabled)Toggle.Checked=!Toggle.Checked;};
            Description.Click+=delegate{if(Toggle.Enabled)Toggle.Checked=!Toggle.Checked;};
            Controls.AddRange(new Control[]{Toggle,Title,Description,SizeLabel,Status,Fetch});
            SizeChanged+=delegate{Arrange();};
        }
        internal void Arrange()
        {
            if(Width<400)return;
            int u=Math.Max(62,Font.Height*3+5);
            int toggle=u*5/6,right=u*19/10,state=u*21/10,size=u*3/2;
            int x=Width-right-state-size-8;
            int textWidth=Math.Max(64,x-toggle-4);
            var flags=TextFormatFlags.WordBreak|TextFormatFlags.NoPrefix;
            int title=Math.Max(u*2/5,TextRenderer.MeasureText(Title.Text,Title.Font,new Size(textWidth,400),flags).Height+2);
            int details=Math.Max(u*2/5,TextRenderer.MeasureText(Description.Text,Description.Font,new Size(textWidth,400),flags).Height+4);
            int row=Math.Max(u,title+details+9);
            if(Height!=row)Height=row;
            Toggle.SetBounds(3,(row-u*5/9)/2,toggle-4,u*5/9);
            Title.SetBounds(toggle,3,textWidth,title);
            Description.SetBounds(toggle,3+title,textWidth,row-title-8);
            SizeLabel.SetBounds(x,2,size,row-4);
            Status.SetBounds(x+size,2,state,row-4);
            Fetch.SetBounds(x+size+state,(row-u*3/5)/2,right,u*3/5);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using(var pen=new Pen(MediaStyle.Edge))e.Graphics.DrawLine(pen,3,Height-1,Width-8,Height-1);
        }
    }
    readonly List<Line> lines=new List<Line>();
    readonly MediaPage list=new MediaPage();
    readonly MediaChoice priority,output;
    readonly Label caption,foot;
    readonly ToolTip hint=new ToolTip{AutoPopDelay=10000};
    bool editing;
    internal CameraTable(Action<Effect,bool> change,Action<Effect> fetch,Action<int,int> configure,Action clear)
    {
        Size=new Size(880,674);MinimumSize=new Size(715,455);
        Text="sTools · Качество камеры";
        var top=MediaStyle.Row();
        priority=new MediaChoice("Приоритет",161,"Кадры","Качество");
        output=new MediaChoice("Размер на выходе",201,Tool.OutputLabels);
        var reset=new MediaButton("Сбросить",108,clear);
        top.Controls.AddRange(new Control[]{
            MediaStyle.Label("Приоритет",89),priority,MediaStyle.Label("Выход",58),output,reset});
        var labels=new Panel{Height=34,Dock=DockStyle.Top};
        caption=MediaStyle.Label("Эффект",200);
        var size=MediaStyle.Label("Докачка",100);
        var status=MediaStyle.Label("Состояние",120);
        var file=MediaStyle.Label("Пакет",105);
        labels.Controls.AddRange(new Control[]{caption,size,status,file});
        foot=MediaStyle.Label("",500,54);foot.Dock=DockStyle.Bottom;
        list.Body.WrapContents=false;list.Body.FlowDirection=FlowDirection.TopDown;
        foreach(var spec in Features)
        {
            var line=new Line(spec,change,fetch);
            lines.Add(line);
            list.Body.Controls.Add(line);
            hint.SetToolTip(line.Title,spec.Name+" · "+spec.Description);
            hint.SetToolTip(line.Description,spec.Description);
        }
        Action arrange=delegate{
            if(lines.Count==0 || list.Body.Width<400)return;
            foreach(var r in lines){r.Width=list.Body.Width-5;r.Arrange();}
            Line first=lines[0];
            caption.SetBounds(first.Title.Left,0,first.Title.Width,labels.Height);
            size.SetBounds(first.SizeLabel.Left,0,first.SizeLabel.Width,labels.Height);
            status.SetBounds(first.Status.Left,0,first.Status.Width,labels.Height);
            file.SetBounds(first.Fetch.Left+8,0,first.Fetch.Width-8,labels.Height);
        };
        list.Body.SizeChanged+=delegate{arrange();};
        Shown+=delegate{arrange();};
        priority.SelectedIndexChanged+=delegate{if(!editing)configure(priority.SelectedIndex,output.SelectedIndex);};
        output.SelectedIndexChanged+=delegate{if(!editing)configure(priority.SelectedIndex,output.SelectedIndex);};
        Controls.Add(list);Controls.Add(foot);Controls.Add(labels);Controls.Add(top);
        KeyPreview=true;
        KeyDown+=(s,e)=>{if(e.KeyCode==Keys.Escape){Close();e.Handled=true;}};
    }
    internal void UpdateState(int mode,int target,string note,Func<Effect,bool> enabled,
        Func<Effect,string> status,Func<Effect,long> missing,Func<Effect,bool> busy,
        Func<Effect,int> progress,bool flicker,Func<Effect,bool> needsSetup)
    {
        editing=true;priority.SelectedIndex=mode;output.SelectedIndex=target;editing=false;
        MediaStyle.Status(foot,note);
        foreach(var line in lines)
        {
            Effect id=line.Spec.Flag;
            line.editing=true;
            line.Toggle.Checked=enabled(id);
            string state=status(id);
            bool nvidia=CameraAssets.Has(id,CameraAssets.Maxine);
            bool setup=needsSetup(id);
            line.Toggle.Enabled=id!=Effect.Flicker || flicker;
            line.editing=false;
            long bytes=missing(id);
            bool loading=busy(id);
            bool loaded=bytes==0 && CameraAssets.For(id).Length>0;
            line.SizeLabel.Text=nvidia?"NVIDIA":loaded?"На диске":CameraAssets.Size(bytes);
            line.Status.Text=state;
            line.Status.ForeColor=enabled(id)?MediaStyle.Accent:MediaStyle.Sub;
            line.Fetch.Visible=setup || bytes>0 || loading;
            line.Fetch.Text=setup?"Настроить":loading?"Стоп · "+progress(id)+"%":"Скачать";
            hint.SetToolTip(line.Status,state);
            if(loaded || bytes>0)hint.SetToolTip(line.SizeLabel,
                "Размер пакета · "+CameraAssets.Size(CameraAssets.For(id).Sum(m=>(long)m.SizeBytes)));
        }
    }
    protected override void Dispose(bool disposing)
    {
        if(disposing)hint.Dispose();
        base.Dispose(disposing);
    }
}
