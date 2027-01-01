using System;
using System.IO;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

// The editable range is independent of the output trim. Inspecting, moving
// or retiming an annotation must not silently trim or replace the movie.
sealed partial class StudioEditor
{
    int begin,end,selected=-1,activePart;
    readonly MediaChoice partChoice=new MediaChoice("Вся запись",FieldWidth);
    MediaButton earlier,later;
    readonly MediaChoice aspect=new MediaChoice("Пропорции кадра",FieldWidth,"Как в записи","16 : 9 · Горизонтально",
            "9 : 16 · Вертикально","1 : 1 · Квадрат","4 : 3 · Классика"),
        resolution=new MediaChoice("Длинная сторона",FieldWidth,"Исходный размер","До 1280 пикс.","До 1920 пикс.","До 2560 пикс.","До 3840 пикс."),
        quality=new MediaChoice("Качество MP4",FieldWidth,"MP4 · Компактный","MP4 · Стандартный","MP4 · Высокое качество"),
        clickStyle=new MediaChoice("Эффект клика",FieldWidth,"Как у курсора","Без вспышки","Кольцо","Два кольца","Прожектор","Лучи"),
        pointerTint=new MediaChoice("Цвет курсора",FieldWidth,"Оранжевый","Белый","Бирюзовый","Жёлтый","Графит"),
        cameraShape=new MediaChoice("Форма камеры",FieldWidth,"Прямоугольник","Скруглённые углы","Круг"),
        gifSize=new MediaChoice("Размер GIF",FieldWidth,"GIF · до 480 пикс.","GIF · до 720 пикс.","GIF · до 960 пикс.","GIF · до 1280 пикс.","GIF · весь размер"),
        gifRate=new MediaChoice("Кадры GIF",FieldWidth,"GIF · 10 к/с","GIF · 15 к/с","GIF · 20 к/с","GIF · 24 к/с","GIF · 30 к/с");
    readonly MediaSlider cropX=new MediaSlider("Горизонталь",0,100,50,FieldWidth," %"),
        cropY=new MediaSlider("Вертикаль",0,100,50,FieldWidth," %"),
        shadow=new MediaSlider("Тень",0,100,20,FieldWidth," %"),
        systemGain=new MediaSlider("Звук Windows",0,200,100,FieldWidth," %"),
        pointerSize=new MediaSlider("Размер",50,250,100,FieldWidth," %"),
        smoothing=new MediaSlider("Сглаживание",0,100,0,FieldWidth," %"),
        bounce=new MediaSlider("Пульсация",0,60,0,FieldWidth," %"),
        clickTime=new MediaSlider("Длительность",150,1200,420,FieldWidth," мс"),
        opacity=new MediaSlider("Подсветка",0,100,100,FieldWidth," %"),
        cameraX=new MediaSlider("По горизонтали",0,100,100,FieldWidth," %"),
        cameraY=new MediaSlider("По вертикали",0,100,100,FieldWidth," %"),
        cameraSize=new MediaSlider("Размер",8,60,20,FieldWidth," %"),
        cameraMargin=new MediaSlider("Отступ",0,12,2,FieldWidth," %"),
        captionSize=new MediaSlider("Размер текста",60,180,100,FieldWidth," %"),
        speed=new MediaSlider("Скорость",50,400,100,FieldWidth," %");
    readonly MediaCheck crop=new MediaCheck("Заполнить кадр",FieldWidth),
        keepSize=new MediaCheck("Размер не зависит от зума",FieldWidth),
        camera=new MediaCheck("Включить камеру в ролик",FieldWidth),
        mirrorCamera=new MediaCheck("Отразить по горизонтали",FieldWidth),
        followZoom=new MediaCheck("Уменьшать при зуме",FieldWidth),
        loop=new MediaCheck("Повторять GIF",FieldWidth);
    readonly Label clip=MediaStyle.Label("",FieldWidth,35);
    MediaButton applyMark,clearPicture;
    MediaInput captionBox;
    static Label Note(string text,int height=32)
    {
        return MediaStyle.Label(text,FieldWidth,height);
    }
    readonly Label rangeLength=MediaStyle.Label("",146),startTime=MediaStyle.Label("",142),
        endTime=MediaStyle.Label("",142);
    readonly NumericUpDown inFrame=FrameBox("Первый кадр"),outFrame=FrameBox("Последний кадр");
    MediaButton chooseRange,watchRange;
    bool updatingRange;
    static NumericUpDown FrameBox(string label)
    {
        return new NumericUpDown{Minimum=1,Value=1,Width=96,Margin=new Padding(5,6,4,5),
            AccessibleName=label,TextAlign=HorizontalAlignment.Center};
    }
    void BuildRange()
    {
        inFrame.Maximum=outFrame.Maximum=doc.Duration;
        inFrame.ValueChanged+=delegate{if(!updatingRange)Safe(()=>AdjustBoundary(true));};
        outFrame.ValueChanged+=delegate{if(!updatingRange)Safe(()=>AdjustBoundary(false));};
        pages[RangePage].Body.Controls.AddRange(new Control[]{
            Note("Протяните мышью по кадрам. Для точной правки введите номера кадров.",61),
            startTime,inFrame,endTime,outFrame,
            watchRange=Button("Смотреть отрезок",FieldWidth,PlayRange),
            Button("Экспорт отрезка",FieldWidth,()=>Export(true),true),
            Button("Обрезать",121,()=>Trim(begin,end)),Button("Вырезать",121,Cut),
            Note("Просмотр и экспорт учитывают обрезку, скорость и порядок частей. Исходник не меняется.",84)});
        hint.SetToolTip(inFrame,"Первый кадр включительно. Клавиша I ставит начало у курсора.");
        hint.SetToolTip(outFrame,"Последний кадр включительно. Клавиша O ставит конец у курсора.");
        hint.SetToolTip(watchRange,"Shift + пробел · просмотр выделенного отрезка с учётом монтажа");
    }
    void MarkStart(){SelectRange(position,position<end?end:doc.Duration);}
    void MarkEnd(){SelectRange(begin<=position?begin:0,position+1);}
    // The fields show inclusive frame numbers starting at one. Internally
    // ranges are zero-based and half-open, including a one-frame selection.
    void AdjustBoundary(bool start)
    {
        int frame=(int)(start?inFrame.Value:outFrame.Value)-1;
        if(start)SelectRange(frame,Math.Max(frame+1,end));
        else SelectRange(Math.Min(begin,frame),frame+1);
        Seek(frame);
    }
    void RangeLabels(int a,int b)
    {
        rangeLength.Text="Длина  "+Stamp(b-a);
        startTime.Text="От  "+Stamp(a);
        endTime.Text="До  "+Stamp(b-1);
    }
    void SyncRange()
    {
        RangeLabels(begin,end);
        updatingRange=true;
        try{inFrame.Value=begin+1;outFrame.Value=end;}
        finally{updatingRange=false;}
    }
    void BuildTools()
    {
        BuildRange();
        captionBox=new MediaInput(caption);
        fixedRange.Text="На выделенном фрагменте";
        pages[0].Body.Controls.AddRange(new Control[]{aspect,crop,cropX,cropY,background,
            Button("Свой фон…",121,SelectImage),clearPicture=Button("Убрать",121,ResetImage),
            padding,radius,shadow,Note("Экспорт"),resolution,quality});
        pages[1].Body.Controls.AddRange(new Control[]{Button("Новая метка",FieldWidth,NewAnnotation),
            instrument,magnify,captionBox,colour,duration,fixedRange,help,
            annotations,applyMark=Button("Изменить",121,ApplyAnnotation),remove,
            captionSize,Button("Импорт SRT",121,ImportCaptions),Button("Экспорт SRT",121,ExportCaptions)});
        pages[2].Body.Controls.AddRange(new Control[]{
            Note(doc.HasMic||doc.HasWindows?"Звук проекта · 44,1 кГц":"Нет звуковых дорожек"),gain,systemGain,fade,
            Note(doc.HasMic||doc.HasWindows?
                "Ноль отключает дорожку. Плавный переход длится полсекунды.":
                "Для следующей записи включите микрофон или звук Windows.",72)});
        gain.Visible=doc.HasMic;systemGain.Visible=doc.HasWindows;
        fade.Visible=doc.HasMic || doc.HasWindows;
        pages[3].Body.Controls.AddRange(new Control[]{zoom,Button("Клик назад",121,()=>JumpClick(-1)),
            Button("Вперёд",121,()=>JumpClick(1)),cursor,pointerSize,smoothing,keepSize,clickStyle,pointerTint,
            bounce,opacity,clickTime,Note("Зум 100% отключает автоматическое приближение. Ручные метки остаются.",80)});
        if(doc.HasCamera)
            pages[4].Body.Controls.AddRange(new Control[]{camera,cameraShape,cameraSize,cameraMargin,
                mirrorCamera,followZoom,cameraX,cameraY,
                Note("Перетащите камеру на кадре. Щелчок задаёт новый центр.",64)});
        else
            pages[4].Body.Controls.Add(Note("В этом проекте нет отдельной камеры. Перед новой записью выберите камеру и включите «Камера в видео».",105));
        pages[5].Body.Controls.AddRange(new Control[]{
            Button("Разделить у курсора",FieldWidth,SplitPart),partChoice,
            earlier=Button("Раньше",121,()=>MovePart(-1)),later=Button("Позже",121,()=>MovePart(1)),
            Button("Исходный порядок",FieldWidth,()=>{plan.Parts.Clear();activePart=0;Commit();Seek(sequence[0]);}),
            clip,speed,Button("Применить скорость",FieldWidth,ChangeSpeed),
            Button("Сбросить скорость",FieldWidth,()=>{plan.Speeds.Clear();speed.Value=100;Commit();}),
            Note("Зажмите Shift и протяните мышью по шкале. При смене скорости меняется тон звука.",84),
            Button("Отменить обрезку",FieldWidth,()=>Trim(0,doc.Duration)),
            Button("Вернуть вырезанные части",FieldWidth,RestoreCuts),
            Note("Экспорт анимации"),gifSize,gifRate,loop});
        partChoice.SelectedIndexChanged+=delegate{if(!syncing)Safe(()=>SelectPart(partChoice.SelectedIndex));};
        hint.SetToolTip(partChoice,"Фрагменты отображаются в порядке показа. Цифры на шкале отмечают их положение в исходной записи.");
        foreach(var slider in new[]{zoom,padding,radius,gain,cropX,cropY,shadow,systemGain,pointerSize,
            smoothing,bounce,clickTime,opacity,cameraX,cameraY,cameraSize,cameraMargin,captionSize})
        {
            slider.ValueChanged+=delegate{if(!syncing)Safe(()=>UpdateStyle(!slider.Capture));};
            slider.MouseCaptureChanged+=delegate{if(!slider.Capture && !syncing)Safe(()=>UpdateStyle(true));};
        }
        foreach(var c in new[]{background,cursor,aspect,resolution,quality,clickStyle,pointerTint,cameraShape,gifSize,gifRate})
            c.SelectedIndexChanged+=delegate{if(!syncing)Safe(()=>UpdateStyle(true));};
        foreach(var c in new[]{fade,crop,keepSize,camera,mirrorCamera,followZoom,loop})
            c.CheckedChanged+=delegate{if(!syncing)Safe(()=>UpdateStyle(true));};
        hint.SetToolTip(annotations,"Щёлкните на цветной метке над кадрами или выберите её здесь.");
        hint.SetToolTip(applyMark,"Изменить текст, цвет или степень приближения. Для изменения времени перетащите метку над кадрами.");
        hint.SetToolTip(fixedRange,"Для новой метки используйте выделение на шкале. При изменении метки её границы заменятся выделением.");
        hint.SetToolTip(crop,"Растянуть до заполнения кадра и обрезать лишнее по краям.");
    }
    void NewAnnotation()
    {
        selected=-1;
        caption.Clear();
        Tools();
        timeline.SetPlan(plan,doc.Duration,begin,end,selected);
        Status("Выберите инструмент и поставьте новую метку на видео.");
    }
    void ShowTools()
    {
        crop.Visible=plan.Aspect!=0;
        cropX.Visible=plan.Aspect!=0 && plan.Crop && doc.Width/(double)doc.Height>plan.Canvas(doc).Width/(double)plan.Canvas(doc).Height;
        cropY.Visible=plan.Aspect!=0 && plan.Crop && doc.Width/(double)doc.Height<plan.Canvas(doc).Width/(double)plan.Canvas(doc).Height;
        pointerSize.Visible=smoothing.Visible=keepSize.Visible=clickStyle.Visible=pointerTint.Visible=
            bounce.Visible=opacity.Visible=clickTime.Visible=plan.Cursor!=0;
        cameraShape.Visible=cameraSize.Visible=cameraX.Visible=cameraY.Visible=
            cameraMargin.Visible=mirrorCamera.Visible=followZoom.Visible=plan.Camera;
        clearPicture.Enabled=!String.IsNullOrEmpty(plan.Picture);
        background.Enabled=!clearPicture.Enabled;
        captionSize.Visible=instrument.SelectedIndex==6 || plan.Layers.Exists(x=>x.Kind==Edition.Tool.Caption);
        clip.Text=Stamp(begin)+" — "+Stamp(end);
    }
    void SyncTools()
    {
        aspect.SelectedIndex=plan.Aspect;resolution.SelectedIndex=plan.Resolution;quality.SelectedIndex=plan.Quality;
        crop.Checked=plan.Crop;cropX.Value=plan.CropX;cropY.Value=plan.CropY;shadow.Value=plan.Shadow;
        systemGain.Value=plan.SystemGain;keepSize.Checked=plan.KeepSize;
        pointerSize.Value=plan.PointerSize;smoothing.Value=plan.Smoothing;bounce.Value=plan.Bounce;
        clickStyle.SelectedIndex=plan.ClickStyle;clickTime.Value=plan.ClickTime;
        pointerTint.SelectedIndex=plan.PointerColour;opacity.Value=plan.Opacity;
        camera.Checked=plan.Camera;mirrorCamera.Checked=plan.MirrorCamera;followZoom.Checked=plan.FollowZoom;
        cameraX.Value=plan.CameraX;cameraY.Value=plan.CameraY;cameraSize.Value=plan.CameraSize;
        cameraMargin.Value=plan.CameraMargin;cameraShape.SelectedIndex=plan.CameraShape;
        captionSize.Value=plan.CaptionSize;loop.Checked=plan.Loop;
        gifRate.SelectedIndex=plan.GifRate;gifSize.SelectedIndex=plan.GifSize;
        activePart=Math.Max(0,Math.Min(activePart,plan.Parts.Count-1));
        partChoice.Set(plan.Parts.Select((part,i)=>(i+1)+"  ·  "+Stamp(part.First)+" — "+Stamp(part.Last)),activePart);
        partChoice.Enabled=plan.Parts.Count>0;
        earlier.Enabled=activePart>0;
        later.Enabled=activePart+1<plan.Parts.Count;
    }
    void ReadTools()
    {
        plan.Aspect=aspect.SelectedIndex;plan.Resolution=resolution.SelectedIndex;plan.Quality=quality.SelectedIndex;
        plan.Crop=crop.Checked;plan.CropX=cropX.Value;plan.CropY=cropY.Value;plan.Shadow=shadow.Value;
        plan.SystemGain=systemGain.Value;plan.KeepSize=keepSize.Checked;
        plan.PointerSize=pointerSize.Value;plan.Smoothing=smoothing.Value;plan.Bounce=bounce.Value;
        plan.ClickStyle=clickStyle.SelectedIndex;plan.ClickTime=clickTime.Value;
        plan.PointerColour=pointerTint.SelectedIndex;plan.Opacity=opacity.Value;
        plan.Camera=camera.Checked;plan.MirrorCamera=mirrorCamera.Checked;plan.FollowZoom=followZoom.Checked;
        plan.CameraX=cameraX.Value;plan.CameraY=cameraY.Value;plan.CameraSize=cameraSize.Value;
        plan.CameraMargin=cameraMargin.Value;plan.CameraShape=cameraShape.SelectedIndex;
        plan.CaptionSize=captionSize.Value;plan.Loop=loop.Checked;
        plan.GifRate=gifRate.SelectedIndex;plan.GifSize=gifSize.SelectedIndex;
    }
    void SelectRange(int a,int b)
    {
        if(a<0 || b>doc.Duration || a>=b)return;
        StopPlayback();
        begin=a;end=b;
        SyncRange();
        var rate=plan.Speeds.FirstOrDefault(x=>x.First==begin && x.Last==end);
        speed.Value=rate==null?100:rate.Percent;
        timeline.SetPlan(plan,doc.Duration,begin,end,selected);
        clip.Text=Stamp(begin)+" — "+Stamp(end);
        Status(Summary());
    }
    void ChangeSpeed()
    {
        plan.Retime(begin,end,speed.Value);
        Commit();
    }
    void SplitPart()
    {
        activePart=plan.Split(position,doc.Duration);
        Commit();
        SelectPart(activePart);
    }
    void MovePart(int offset)
    {
        plan.MovePart(activePart,activePart+offset);
        activePart+=offset;
        Commit();
        SelectPart(activePart);
        Seek(sequence[0]);
    }
    void SelectPart(int index)
    {
        if(index<0 || index>=plan.Parts.Count)return;
        activePart=index;
        earlier.Enabled=activePart>0;
        later.Enabled=activePart+1<plan.Parts.Count;
        var part=plan.Parts[index];
        SelectRange(part.First,part.Last);
        Seek(begin);
    }
    void EditSpan(Edition.Span entry,int a,int b)
    {
        if(entry==null || a<0 || b>doc.Duration || b<=a)return;
        bool moved=entry.First!=a || entry.Last!=b;
        int mark=entry is Edition.Focus?plan.Points.IndexOf((Edition.Focus)entry):
            entry is Edition.Annotation?plan.Points.Count+plan.Layers.IndexOf((Edition.Annotation)entry):-1;
        if(moved)
        {
            if(entry is Edition.Rate)
            {
                var old=(Edition.Rate)entry;
                plan.Speeds.Remove(old);
                plan.Retime(a,b,old.Percent);
            }
            else {entry.First=a;entry.Last=b;}
            selected=mark;
            Commit();
        }
        if(mark>=0)
        {
            Page(1);SelectMark(mark,true);
        }
        else
        {
            Page(5);SelectRange(a,b);Seek(a);
        }
    }
    void SelectMark(int i,bool seek)
    {
        if(i<0 || i>=plan.Points.Count+plan.Layers.Count)return;
        selected=i;
        var span=SpanAt(i);
        syncing=true;
        try
        {
            annotations.SelectedIndex=i;
            var point=span as Edition.Focus;
            var layer=span as Edition.Annotation;
            instrument.SelectedIndex=point!=null?0:(int)layer.Kind;
            if(point!=null)magnify.Value=point.Zoom;
            else {colour.SelectedIndex=layer.Colour;caption.Text=(layer.Text??"").Replace('\n',' ');}
            duration.Value=Math.Max(1,Math.Min(30,(int)Math.Round((span.Last-span.First)/(double)doc.Fps)));
            if(seek)fixedRange.Checked=false;
        }
        finally{syncing=false;}
        Tools();
        timeline.SetPlan(plan,doc.Duration,begin,end,selected);
        if(seek)Seek(span.First+Math.Min(doc.Fps/3,(span.Last-span.First-1)/2));
    }
    void ApplyAnnotation()
    {
        if(selected<0)return;
        var span=SpanAt(selected);
        var point=span as Edition.Focus;
        var layer=span as Edition.Annotation;
        if(instrument.SelectedIndex!=(point!=null?0:(int)layer.Kind))
            throw new InvalidOperationException("Выберите инструмент существующей метки или создайте новую на кадре.");
        if(layer!=null && (layer.Kind==Edition.Tool.Text || layer.Kind==Edition.Tool.Caption))
        {
            if(String.IsNullOrWhiteSpace(caption.Text))throw new InvalidOperationException("Введите текст метки.");
            layer.Text=caption.Text;
        }
        if(point!=null)point.Zoom=magnify.Value;
        else layer.Colour=colour.SelectedIndex;
        if(fixedRange.Checked){span.First=begin;span.Last=end;}
        else if(duration.Value!=Math.Max(1,Math.Min(30,(int)Math.Round((span.Last-span.First)/(double)doc.Fps))))
            span.Last=Math.Min(doc.Duration,span.First+duration.Value*doc.Fps);
        Commit();
        Seek(span.First+Math.Min(doc.Fps/3,(span.Last-span.First-1)/2));
    }
    void MoveCamera(Point a,Point b)
    {
        if(!plan.Camera || !doc.HasCamera)return;
        Size canvas=plan.Canvas(doc);
        var size=doc.CameraSize(position);
        if(size.IsEmpty)throw new InvalidOperationException("На этом кадре пока нет камеры.");
        Rectangle source,dest;
        plan.View(doc,position,out source,out dest);
        var box=plan.CameraBox(canvas,size,doc.Width/(double)source.Width);
        int margin=Math.Min(canvas.Width,canvas.Height)*plan.CameraMargin/100;
        bool moving=box.Contains(a);
        int x=moving?box.Left+b.X-a.X:b.X-box.Width/2;
        int y=moving?box.Top+b.Y-a.Y:b.Y-box.Height/2;
        plan.CameraX=Math.Max(0,Math.Min(100,(int)Math.Round((x-margin)*100.0/Math.Max(1,canvas.Width-box.Width-2*margin))));
        plan.CameraY=Math.Max(0,Math.Min(100,(int)Math.Round((y-margin)*100.0/Math.Max(1,canvas.Height-box.Height-2*margin))));
        Commit();
    }
    void SelectImage()
    {
        StopPlayback();
        using(var dialog=new OpenFileDialog{Title="Фон записи",Filter="Изображения|*.jpg;*.jpeg;*.png"})
        {
            if(dialog.ShowDialog(this)!=DialogResult.OK || shuttingDown)return;
            plan.Picture=doc.ImportBackdrop(dialog.FileName);
        }
        if(plan.Padding==0)plan.Padding=6;
        Commit();
    }
    void ResetImage(){plan.Picture=null;Commit();}
    void ImportCaptions()
    {
        StopPlayback();
        using(var dialog=new OpenFileDialog{Title="Субтитры к исходной записи",Filter="Субтитры SubRip|*.srt"})
        {
            if(dialog.ShowDialog(this)!=DialogResult.OK || shuttingDown)return;
            var list=StudioSubtitles.Read(dialog.FileName,doc.Fps,doc.Duration);
            selected=plan.Points.Count+plan.Layers.Count;
            plan.Layers.AddRange(list);
            Commit();SelectMark(selected,true);
            Status("Добавлено субтитров · "+list.Count+". Время считается от начала исходной записи.");
        }
    }
    void ExportCaptions()
    {
        StopPlayback();
        using(var dialog=new SaveFileDialog{Title="Субтитры к итоговому видео",Filter="Субтитры SubRip|*.srt",
            FileName=Path.GetFileNameWithoutExtension(doc.Name)+".srt",OverwritePrompt=false})
        {
            if(dialog.ShowDialog(this)!=DialogResult.OK || shuttingDown)return;
            StudioSubtitles.Write(Path.ChangeExtension(dialog.FileName,".srt"),doc.Fps,plan,sequence);
            Status("Субтитры сохранены с учётом скорости и вырезанных частей.");
        }
    }
}
