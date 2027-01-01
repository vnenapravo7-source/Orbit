using System;
using System.IO;
using System.Drawing;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

sealed partial class StudioEditor : Orbit
{
    const int FieldWidth=252;
    readonly Project doc;
    readonly EditorView preview=new EditorView{Placeholder="Загрузка записи…",AccessibleName="Предпросмотр записи"};
    readonly StudioTimeline timeline=new StudioTimeline();
    readonly StudioResult resultBar;
    StudioOrder order;
    const int RangePage=6;
    readonly MediaPage[] pages=new MediaPage[7];
    readonly MediaButton[] tabs=new MediaButton[6];
    readonly MediaChoice background=new MediaChoice("Цвет фона",FieldWidth,"Графит","Светлый","Море","Сирень","Закат"),
        cursor=new MediaChoice("Курсор",FieldWidth,"Скрыть курсор","Точка с подсветкой","Стрелка","Стрелка с подсветкой"),
        instrument=new MediaChoice("Инструмент",FieldWidth,"Приближение","Текст","Стрелка","Прямоугольник","Скрыть область","Пикселизация","Субтитры"),
        colour=new MediaChoice("Цвет",FieldWidth,"Оранжевый","Белый","Бирюзовый","Жёлтый","Графит"),
        annotations=new MediaChoice("Нет меток",FieldWidth);
    readonly MediaSlider zoom=new MediaSlider("Зум при клике",100,400,130,FieldWidth," %"),
        padding=new MediaSlider("Отступ",0,20,0,FieldWidth," %"),
        radius=new MediaSlider("Скругление",0,20,0,FieldWidth," %"),
        magnify=new MediaSlider("Приближение",100,400,175,FieldWidth," %"),
        duration=new MediaSlider("Длительность",1,30,3,FieldWidth," с"),
        gain=new MediaSlider("Микрофон",0,200,100,FieldWidth," %");
    readonly MediaCheck fade=new MediaCheck("Плавное начало и конец",FieldWidth),
        fixedRange=new MediaCheck("На всём отрезке",FieldWidth);
    readonly TextBox caption=new TextBox{Width=FieldWidth-18,MaxLength=250,BackColor=MediaStyle.Field,ForeColor=MediaStyle.Text,
        Margin=new Padding(5,5,3,8),AccessibleName="Текст метки"};
    readonly Label state=new Label{Dock=DockStyle.Bottom,Height=33,Padding=new Padding(5,0,4,0),
            ForeColor=MediaStyle.Sub,TextAlign=ContentAlignment.MiddleLeft},
        time=MediaStyle.Label("",182),help=MediaStyle.Label("",FieldWidth,64);
    readonly MediaButton undo,redo,save,export,play,remove;
    readonly FlowLayoutPanel bar=MediaStyle.Row(),transport=MediaStyle.Row();
    readonly Panel sidebar=new Panel{Dock=DockStyle.Right,Width=293,Padding=new Padding(10,0,0,0)};
    readonly Timer ticker=new Timer{Interval=15};
    readonly Stopwatch clock=new Stopwatch();
    readonly ToolTip hint=new ToolTip();
    readonly List<string> history=new List<string>();
    readonly FrameMailbox mailbox;
    Edition plan,renderPlan;
    string saved;
    int position,historyIndex,playStart,page;
    int[] sequence;
    bool discardOnClose,syncing,playing,exporting,fullScreen,closing,rendering,pending,dirty;
    volatile bool cancelled,shuttingDown;
    StudioSound audio;
    Task thumbnails,render,encode;
    string initialStatus;
    Rectangle normalBounds;
    readonly string[] labels={"Приближение","Текст","Стрелка","Рамка","Маска","Пиксели","Субтитры"};
    FormWindowState previousState;

    public StudioEditor(string path,string status)
    {
        doc=new Project(path);
        if(doc.Count==0)
        {
            doc.Dispose();
            throw new InvalidDataException("В проекте нет кадров.");
        }
        try
        {
            try { plan=Edition.Load(doc); }
            catch(Exception e)
            {
                status="Исходная запись открыта без правок. "+e.GetBaseException().Message;
                plan=Edition.Original(doc);
            }
            initialStatus=String.IsNullOrEmpty(doc.Missing)?status:doc.Missing;
            position=plan.First;
            Text="sTools · Редактор записи";
            Size=new Size(1110,760);
            MinimumSize=new Size(846,594);
            KeyPreview=true;
            mailbox=new FrameMailbox(this,preview.Present);
            for (int i=0;i<pages.Length;i++)
            {
                pages[i]=new MediaPage{Visible=false};
                sidebar.Controls.Add(pages[i]);
            }
            var navigation=MediaStyle.Row();
            for(int i=0;i<tabs.Length;i++)
            {
                int id=i;
                tabs[i]=Button(new[]{"Изображение","Метки","Звук","Курсор","Камера","Монтаж"}[i],81,()=>Page(id));
                navigation.Controls.Add(tabs[i]);
                if(i==2)navigation.SetFlowBreak(tabs[i],true);
            }
            sidebar.Controls.Add(navigation);
            var view=new Panel{Dock=DockStyle.Fill};
            view.Controls.AddRange(new Control[]{preview,timeline,sidebar});
            remove=Button("Удалить",121,RemoveAnnotation);
            resultBar=new StudioResult(hint);
            resultBar.Seek=index=>Safe(()=>SeekResult(index));
            BuildTools();
            bar.Controls.AddRange(new Control[]{
                undo=Button("Отменить",99,()=>History(-1)),redo=Button("Вернуть",88,()=>History(1)),
                Button("Сброс",87,ResetPlan)});
            var delivery=MediaStyle.Row();
            delivery.Dock=DockStyle.Right;
            delivery.AutoSize=false;
            delivery.Width=353;
            delivery.Controls.AddRange(new Control[]{
                save=Button("Сохранить правки",163,SavePlan),
                export=Button("Экспорт проекта",158,()=>Export(false),true)});
            var header=new Panel{Dock=DockStyle.Top,Height=48};
            bar.Dock=DockStyle.Fill;
            header.Controls.AddRange(new Control[]{bar,delivery});
            transport.Controls.AddRange(new Control[]{
                play=Button("Пуск",78,Play),time,
                chooseRange=Button("Выделить",108,()=>Page(RangePage)),
                Button("Отсюда",83,MarkStart),Button("Досюда",83,MarkEnd),
                Button("Всё",64,()=>SelectRange(0,doc.Duration)),rangeLength});
            hint.SetToolTip(chooseRange,"Тяните по кадрам для выделения. На других вкладках удерживайте Shift.");
            hint.SetToolTip(rangeLength,"Длительность выделения в исходной записи. Скорость и вырезанные части учитываются при просмотре и экспорте.");
            bar.Padding=new Padding(1,1,1,8);
            transport.Dock=DockStyle.Bottom;
            transport.Padding=new Padding(1,6,1,0);
            Controls.AddRange(new Control[]{view,transport,resultBar,state,header});
            hint.SetToolTip(undo,"Отменить правку · Ctrl + Z");
            hint.SetToolTip(redo,"Вернуть правку · Ctrl + Y");
            hint.SetToolTip(timeline,"Щелчок перемещает курсор. В режиме «Выделить» протяните мышью по кадрам. На любой вкладке действуют Shift и перетягивание границ.");
            hint.SetToolTip(save,"Файл правок хранится рядом с исходной записью. Исходные кадры не меняются.");
            hint.SetToolTip(play,"Пробел — запуск и пауза");
            hint.SetToolTip(time,"Позиция в исходной записи. Итоговое время показано под шкалой монтажа.");
            timeline.Seek=Seek;
            timeline.PreviewRange=(a,b)=>RangeLabels(a,b);
            timeline.Trim=(a,b)=>Safe(()=>SelectRange(a,b));
            timeline.Edit=(entry,a,b)=>Safe(()=>EditSpan(entry,a,b));
            timeline.FocusAt=index=>Safe(()=>FocusClick(index));
            preview.Place=(a,b)=>Safe(()=>Place(CanvasPoint(a),CanvasPoint(b)));
            preview.Resize+=delegate{if(Visible && renderPlan!=null && !shuttingDown)Render();};
            instrument.SelectedIndexChanged+=delegate{Tools();};
            annotations.SelectedIndexChanged+=delegate{
                if(!syncing && annotations.SelectedIndex>=0)Safe(()=>SelectMark(annotations.SelectedIndex,true));
            };
            fixedRange.CheckedChanged+=delegate{Tools();};
            ticker.Tick+=delegate{Safe(Tick);};
            FormClosing+=BeforeClose;
            Shown+=delegate{Initialise();};
            saved=plan.Snapshot();
            history.Add(saved);
            begin=plan.First;end=plan.Last;
            timeline.Initialise(doc);
            Sync();
            position=sequence[0];
            Page(RangePage);
        }
        catch {doc.Dispose();throw;}
    }
    void Initialise()
    {
        Render();
        Status(initialStatus??Summary());
        thumbnails=Task.Run(delegate{
            try
            {
                var speech=doc.HasMic?StudioTimeline.Wave(Path.ChangeExtension(doc.Name,".wav"),doc,()=>shuttingDown):null;
                var desktop=doc.HasWindows?StudioTimeline.Wave(EditedPcm.SystemPath(doc.Name),doc,()=>shuttingDown):null;
                if(!shuttingDown)Post(()=>timeline.SetAudio(speech,desktop));
            }
            catch(Exception e){Post(()=>Status("Нет формы звуковой волны. "+e.GetBaseException().Message));}
            try
            {
                var raw=doc.Plan(0,doc.Duration,100,false,false);
                raw.Camera=false;
                for (int i=0;i<timeline.Tiles && !shuttingDown;i++)
                {
                    int slot=i;
                    using(var frame=doc.Render((int)((long)(2*i+1)*doc.Duration/(2*timeline.Tiles)),raw,
                        MediaView.Fit(new Size(doc.Width,doc.Height),new Rectangle(0,0,144,82)).Size))
                    {
                        var small=new Bitmap(frame,144,82);
                        if (!Post(()=>timeline.SetThumbnail(slot,small))) small.Dispose();
                    }
                }
            }
            catch(Exception e) { Post(()=>Status("Миниатюры недоступны. "+e.GetBaseException().Message)); }
        });
    }
    public void ActivateEditor()
    {
        Reveal();
    }
    void Status(string value)
    {
        MediaStyle.Status(state,value);
        hint.SetToolTip(state,value);
    }
    string Stamp(int i)
    {
        double seconds=i/(double)doc.Fps;
        return TimeSpan.FromSeconds(seconds).ToString(seconds>=3600?@"hh\:mm\:ss\.ff":@"mm\:ss\.ff");
    }
    string Summary()
    {
        int count=sequence==null?plan.Last-plan.First:sequence.Length;
        var output=plan.Canvas(doc);
        return output.Width+" × "+output.Height+"   ·   "+doc.Fps+" к/с   ·   выделено "+Stamp(begin)+" — "+
            Stamp(end)+"   ·   на выходе "+Stamp(count)+"   ·   "+Path.GetFileName(doc.Name);
    }
    void Safe(Action call)
    {
        if (shuttingDown) return;
        try { call(); }
        catch(Exception ex) { StopPlayback();Status(ex.GetBaseException().Message); }
    }
    bool Post(Action callback)
    {
        if(shuttingDown) return false;
        try { BeginInvoke((Action)delegate{ Safe(callback); });return true; }
        catch(InvalidOperationException) { if(shuttingDown || !IsHandleCreated)return false;throw; }
    }
    MediaButton Button(string text,int width,Action run,bool primary=false)
    {
        return new MediaButton(text,width,()=>Safe(run),primary);
    }
    void Page(int id)
    {
        if(id==page && pages[id].Visible)pages[id].ShowStart();
        page=id;
        chooseRange.Highlighted=timeline.Selecting=id==RangePage;
        timeline.Invalidate();
        for(int i=0;i<pages.Length;i++)
        {
            if(i<tabs.Length)tabs[i].Highlighted=i==id;
            pages[i].Visible=i==id;
        }
        Tools();
    }
    void Tools()
    {
        int kind=instrument.SelectedIndex;
        magnify.Visible=kind==0;
        colour.Visible=kind>=1 && kind<=3 || kind==6;
        captionBox.Visible=kind==1 || kind==6;
        duration.Enabled=!fixedRange.Checked;
        help.Text=kind==0?"Щёлкните на кадре, чтобы выбрать центр приближения.":
            kind==1?"Введите текст и нажмите на кадр.":
            kind==2?"Проведите от начала к концу стрелки.":
            kind==4?"Выделите прямоугольник. Маска закроет содержимое чёрным.":
            kind==6?"Введите подпись и нажмите на кадр. Текст останется внизу даже при приближении.":
            kind==5?"Выделите область. Для полной защиты данных выберите маску.":"Протяните рамку на кадре.";
        preview.Drawing=(page==1 || page==4 && doc.HasCamera && plan.Camera) && !playing && !exporting;
        preview.Cursor=preview.Drawing?(page==4?Cursors.SizeAll:Cursors.Cross):Cursors.Default;
        preview.DragCamera=preview.Drawing && page==4;
        ShowTools();
    }
    void Sync()
    {
        syncing=true;
        try
        {
            zoom.Value=plan.Zoom;cursor.SelectedIndex=plan.Cursor;
            background.SelectedIndex=plan.Background;padding.Value=plan.Padding;radius.Value=plan.Radius;
            gain.Value=plan.Gain;fade.Checked=plan.Fade;
            SyncTools();
            var items=plan.Points.Select(x=>Stamp(x.First)+" · Зум "+x.Zoom+" %")
                .Concat(plan.Layers.Select(x=>Stamp(x.First)+" · "+labels[(int)x.Kind])).ToArray();
            annotations.Set(items,Math.Min(items.Length-1,Math.Max(0,selected)));
            remove.Enabled=annotations.Enabled=applyMark.Enabled=items.Length>0;
        }
        finally {syncing=false;}
        Changed(false);
        if(annotations.SelectedIndex>=0)SelectMark(annotations.SelectedIndex,false);
        else {selected=-1;Tools();}
    }
    void UpdateStyle(bool commit)
    {
        StopPlayback();
        plan.Zoom=zoom.Value;plan.Cursor=cursor.SelectedIndex;
        if (plan.Background!=background.SelectedIndex && padding.Value==0)
        {
            syncing=true;padding.Value=6;syncing=false;
        }
        plan.Background=background.SelectedIndex;plan.Padding=padding.Value;plan.Radius=radius.Value;
        plan.Gain=gain.Value;plan.Fade=fade.Checked;
        ReadTools();
        Tools();
        Changed(commit);
    }
    void Changed(bool commit)
    {
        string snapshot=plan.Snapshot();
        if (commit && history[historyIndex]!=snapshot)
        {
            history.RemoveRange(historyIndex+1,history.Count-1-historyIndex);
            history.Add(snapshot);
            if(history.Count>80) history.RemoveAt(0);
            historyIndex=history.Count-1;
        }
        if (sequence==null || renderPlan==null || renderPlan.First!=plan.First || renderPlan.Last!=plan.Last ||
            !renderPlan.Parts.Select(s=>s.First+"-"+s.Last).SequenceEqual(plan.Parts.Select(s=>s.First+"-"+s.Last)) ||
            !renderPlan.Speeds.Select(s=>s.First+"-"+s.Last+"-"+s.Percent)
                .SequenceEqual(plan.Speeds.Select(s=>s.First+"-"+s.Last+"-"+s.Percent)) ||
            renderPlan.Cuts.Count!=plan.Cuts.Count || !renderPlan.Cuts.Select(s=>s.First+"-"+s.Last)
                .SequenceEqual(plan.Cuts.Select(s=>s.First+"-"+s.Last)))
        {
            sequence=plan.Timeline(doc);
            order=new StudioOrder(plan,sequence);
            resultBar.SetPlan(order,doc.Fps);
            AlignResult();
        }
        renderPlan=Edition.Restore(snapshot,doc);
        dirty=saved!=snapshot;
        discardOnClose=false;
        Text="sTools · Редактор записи"+(dirty?"  •":"");
        undo.Enabled=historyIndex>0;
        redo.Enabled=historyIndex+1<history.Count;
        save.Enabled=dirty;
        timeline.SetPlan(plan,doc.Duration,begin,end,selected);
        SyncRange();
        Status(Summary());
        if (Visible) Render();
    }
    void Commit()
    {
        StopPlayback();
        try { plan.Timeline(doc); }
        catch
        {
            plan=Edition.Restore(history[historyIndex],doc);
            Sync();throw;
        }
        Changed(true);Sync();
    }
    void History(int direction)
    {
        StopPlayback();
        if (historyIndex+direction<0 || historyIndex+direction>=history.Count) return;
        historyIndex+=direction;
        plan=Edition.Restore(history[historyIndex],doc);
        if(renderPlan.First!=plan.First || renderPlan.Last!=plan.Last){begin=plan.First;end=plan.Last;}
        Sync();
    }
    void ResetPlan() {plan=Edition.Original(doc);begin=0;end=plan.Last;selected=-1;Commit();}
    void SavePlan()
    {
        plan.Save(doc);
        saved=plan.Snapshot();dirty=false;
        Text="sTools · Редактор записи";
        save.Enabled=false;
        Status("Правки сохранены рядом с исходной записью.");
    }
    void Trim(int a,int b)
    {
        begin=plan.First=a;end=plan.Last=b;
        position=Math.Max(a,Math.Min(position,b-1));
        Commit();
    }
    void Cut()
    {
        if (begin==0 && end==doc.Duration)
            throw new InvalidOperationException("Сначала выделите отрезок на шкале.");
        plan.Cuts.Add(new Edition.Span{First=begin,Last=end});
        begin=plan.First;end=plan.Last;
        Commit();
        Seek(sequence[SeekIndex(position)]);
    }
    void RestoreCuts() {plan.Cuts.Clear();Commit();}
    void JumpClick(int direction)
    {
        int next=doc.NextClick(position,direction);
        if(next>=0) Seek(next);
        else Status("В этом направлении больше нет кликов.");
    }
    void FocusClick(int index)
    {
        var click=doc.Find(index);
        if(click.X<0 || click.Y<0 || click.X>=doc.Width || click.Y>=doc.Height)return;
        selected=plan.Points.Count;
        plan.Points.Add(new Edition.Focus{X=click.X,Y=click.Y,First=Math.Max(0,index-doc.Fps/3),
            Last=Math.Min(doc.Duration,index+2*doc.Fps),Zoom=Math.Max(150,plan.Zoom)});
        Commit();Page(1);SelectMark(selected,true);
    }
    Edition.Span SpanAt(int index)
    {
        if (index<plan.Points.Count) return plan.Points[index];
        return plan.Layers[index-plan.Points.Count];
    }
    void RemoveAnnotation()
    {
        int i=annotations.SelectedIndex;
        if(i<0) return;
        if(i<plan.Points.Count) plan.Points.RemoveAt(i);
        else plan.Layers.RemoveAt(i-plan.Points.Count);
        Commit();
    }
    void Place(Point start,Point end)
    {
        if(playing || exporting)return;
        if(page==4){MoveCamera(start,end);return;}
        if(page!=1)return;
        Point a=plan.ToSource(doc,position,start),b=plan.ToSource(doc,position,end);
        int begin=fixedRange.Checked?this.begin:position;
        int finish=fixedRange.Checked?this.end:Math.Min(doc.Duration,position+duration.Value*doc.Fps);
        var kind=(Edition.Tool)instrument.SelectedIndex;
        if (kind==Edition.Tool.Zoom)
        {
            if(!fixedRange.Checked) begin=Math.Max(0,begin-doc.Fps/3);
            plan.Points.Add(new Edition.Focus{X=a.X,Y=a.Y,First=begin,Last=finish,Zoom=magnify.Value});
        }
        else
        {
            bool text=kind==Edition.Tool.Text || kind==Edition.Tool.Caption;
            if (text && String.IsNullOrWhiteSpace(caption.Text))
                throw new InvalidOperationException("Введите текст метки.");
            if (!text && Math.Abs(a.X-b.X)+Math.Abs(a.Y-b.Y)<4)
                throw new InvalidOperationException("Проведите мышью по кадру.");
            plan.Layers.Add(new Edition.Annotation{X=a.X,Y=a.Y,X2=b.X,Y2=b.Y,Kind=kind,
                First=begin,Last=finish,Text=text?caption.Text:null,Colour=colour.SelectedIndex});
        }
        selected=kind==Edition.Tool.Zoom?plan.Points.Count-1:plan.Points.Count+plan.Layers.Count-1;
        Commit();
    }
    void Seek(int index)
    {
        StopPlayback();
        position=Math.Max(0,Math.Min(doc.Duration-1,index));
        AlignResult();
        Render();
    }
    void AlignResult()
    {
        int at=SeekIndex(position);
        resultBar.SetPosition(at,sequence[at]==position,position<sequence[at]);
    }
    void SeekResult(int index)
    {
        StopPlayback();
        int at=Math.Max(0,Math.Min(sequence.Length-1,index));
        position=sequence[at];
        resultBar.SetPosition(at,true);
        Render();
    }
    Point CanvasPoint(Point pixel)
    {
        var image=preview.Frame;
        if(image==null)return pixel;
        var canvas=plan.Canvas(doc);
        return new Point(pixel.X*canvas.Width/image.Width,pixel.Y*canvas.Height/image.Height);
    }
    void Render()
    {
        timeline.SetPosition(position);
        if(sequence[resultBar.Current]!=position)AlignResult();
        time.Text=Stamp(position)+"  /  "+Stamp(doc.Duration);
        if(rendering || shuttingDown || exporting) { pending=true;return; }
        int frame=position;
        var options=fragmentPlan??renderPlan;
        var output=options.Canvas(doc);
        var target=MediaView.Fit(output,preview.ClientRectangle).Size;
        if(target.Width>=output.Width || target.Height>=output.Height)target=output;
        rendering=true;
        pending=false;
        render=Task.Run(delegate{
            try { mailbox.Offer(doc.Render(frame,options,target)); }
            catch(Exception ex) { Post(()=>{StopPlayback();Status(ex.GetBaseException().Message);}); }
            finally
            {
                Post(delegate{
                    rendering=false;
                    if (pending && !exporting) Render();
                });
            }
        });
    }
    int SeekIndex(int frame)
    {
        return order.IndexOfSource(frame);
    }
    Edition fragmentPlan;
    int[] playback;
    void Play()
    {
        if(playing){StopPlayback();return;}
        int start=sequence[resultBar.Current]==position?resultBar.Current:SeekIndex(position);
        StartPlayback(null,sequence,start>=sequence.Length-1?0:start);
    }
    void PlayRange()
    {
        bool stop=fragmentPlan!=null;
        StopPlayback();
        if(stop)return;
        var fragment=renderPlan.Fragment(doc,begin,end);
        StartPlayback(fragment,fragment.Timeline(doc),0);
    }
    void StartPlayback(Edition fragment,int[] frames,int start)
    {
        var options=fragment??renderPlan;
        if(EditedPcm.Available(doc,options))
            audio=new StudioSound(doc,options,frames,start,message=>Post(()=>Status(message)));
        fragmentPlan=fragment;
        playback=frames;
        playStart=start;
        position=frames[start];
        if(fragment==null)resultBar.SetPosition(start,true);
        else
        {
            AlignResult();
            Status("Просмотр отрезка  ·  "+Stamp(frames.Length)+" с учётом монтажа");
            watchRange.Text="Остановить отрезок";
        }
        playing=true;play.Text="Пауза";Tools();
        clock.Restart();ticker.Start();Render();
    }
    void Tick()
    {
        if(!playing)return;
        Advance(playStart+(int)(clock.Elapsed.TotalSeconds*doc.Fps));
    }
    void Advance(int at)
    {
        if(at>=playback.Length)
        {
            if(fragmentPlan!=null)Seek(playback[playback.Length-1]);
            else SeekResult(sequence.Length-1);
            return;
        }
        if(fragmentPlan==null && at!=resultBar.Current)resultBar.SetPosition(at,true);
        if(position!=playback[at]) {position=playback[at];Render();}
    }
    void StopPlayback()
    {
        if(!playing)return;
        playing=false;clock.Stop();ticker.Stop();play.Text="Пуск";
        if(audio!=null){audio.Dispose();audio=null;}
        if(fragmentPlan!=null)
        {
            fragmentPlan=null;
            watchRange.Text="Смотреть отрезок";
            Status(Summary());
        }
        playback=null;
        Tools();
    }
    void Fullscreen()
    {
        if(fullScreen)
        {
            TopMost=false;
            WindowState=FormWindowState.Normal;
            Bounds=normalBounds;
            WindowState=previousState;
        }
        else
        {
            previousState=WindowState;
            normalBounds=WindowState==FormWindowState.Normal?Bounds:RestoreBounds;
            var screen=Screen.FromControl(this);
            WindowState=FormWindowState.Normal;
            Bounds=screen.Bounds;
            TopMost=true;
        }
        fullScreen=!fullScreen;
    }
    void Export(bool fragment)
    {
        if (exporting) { cancelled=true;Status("Отменяю экспорт…");return; }
        StopPlayback();
        var options=fragment?renderPlan.Fragment(doc,begin,end):renderPlan;
        string title=fragment?"Экспорт отрезка · "+Stamp(options.Timeline(doc).Length):"Экспорт проекта";
        string path;
        bool mp4,gif;
        using(var dialog=new SaveFileDialog{Title=title,InitialDirectory=Path.GetDirectoryName(doc.Name),
              FileName=Path.GetFileNameWithoutExtension(doc.Name)+(fragment?"-отрезок":""),
              Filter="MP4 · H.264 / AAC|*.mp4|GIF · анимация без звука|*.gif|AVI · MJPEG / PCM|*.avi",OverwritePrompt=false})
        {
            if(dialog.ShowDialog(this)!=DialogResult.OK || shuttingDown) return;
            mp4=dialog.FilterIndex==1;gif=dialog.FilterIndex==2;
            path=Path.ChangeExtension(dialog.FileName,mp4?".mp4":gif?".gif":".avi");
            if(File.Exists(path))throw new IOException("Файл уже существует. Выберите другое имя.");
        }
        export.Text="Отменить";
        foreach(Control item in bar.Controls)if(item!=export)item.Enabled=false;
        sidebar.Enabled=timeline.Enabled=resultBar.Enabled=transport.Enabled=false;
        exporting=true;cancelled=false;Tools();Status("Подготовка видео…");
        encode=Task.Run(delegate{
            string result;
            try
            {
                Action<int> progress=n=>Post(()=>Status("Экспорт · "+n+" %"));
                if (mp4) Mp4.Export(doc,path,options,progress,()=>cancelled);
                else if(gif)StudioGif.Export(doc,path,options,progress,()=>cancelled);
                else doc.Export(path,options,progress,()=>cancelled);
                result="Сохранено · "+path;
            }
            catch(OperationCanceledException){result="Экспорт отменён.";}
            catch(Exception ex){result=(mp4?"Проверьте поддержку H.264 в Windows. ":"Ошибка экспорта. ")+ex.GetBaseException().Message;}
            Post(delegate{
                exporting=false;
                export.Text="Экспорт проекта";
                foreach(Control item in bar.Controls)item.Enabled=true;
                sidebar.Enabled=timeline.Enabled=resultBar.Enabled=transport.Enabled=true;
                Tools();Changed(false);Status(result);
                if(closing) Close();
            });
        });
    }
    void BeforeClose(object sender,FormClosingEventArgs e)
    {
        if(shuttingDown) return;
        StopPlayback();
        if (exporting)
        {
            closing=true;cancelled=true;e.Cancel=true;
            Status("Завершаю экспорт…");return;
        }
        if (dirty && !discardOnClose)
        {
            try { SavePlan(); }
            catch(Exception ex)
            {
                Status("Правки не сохранены. Повторное закрытие отменит их. "+ex.Message);
                discardOnClose=true;
                e.Cancel=true;
                return;
            }
        }
        Shutdown();
    }
    public void Shutdown()
    {
        if(shuttingDown)return;
        shuttingDown=cancelled=true;
        StopPlayback();
        if (dirty && !discardOnClose)
            try { plan.Save(doc); }
            catch(Exception ex) {Console.Error.WriteLine("Studio edit save: "+ex.Message);}
        mailbox.Dispose();
        var tasks=new[]{render,thumbnails,encode}.Where(t=>t!=null).ToArray();
        if(tasks.Length!=0 && !Task.WaitAll(tasks,1100))
            Task.WhenAll(tasks).ContinueWith(t=>doc.Dispose());
        else doc.Dispose();
    }
    protected override bool ProcessCmdKey(ref Message msg,Keys key)
    {
        if (key==Keys.F11 || key==Keys.Escape && fullScreen) {Fullscreen();return true;}
        if (key==Keys.Escape && playing) {StopPlayback();return true;}
        if (caption.Focused || exporting || inFrame.ContainsFocus || outFrame.ContainsFocus)
            return base.ProcessCmdKey(ref msg,key);
        if(key==Keys.I){Safe(MarkStart);return true;}
        if(key==Keys.O){Safe(MarkEnd);return true;}
        if(key==(Keys.Shift|Keys.Space)){Safe(PlayRange);return true;}
        if(key==Keys.Space){Safe(Play);return true;}
        if(key==(Keys.Alt|Keys.Left) || key==(Keys.Alt|Keys.Right) ||
           key==(Keys.Control|Keys.Left) || key==(Keys.Control|Keys.Right))
        {
            int direction=(key&Keys.KeyCode)==Keys.Left?-1:1;
            resultBar.Jump((key&Keys.Control)!=0 ? 2*direction : direction);
            return true;
        }
        if(key==(Keys.Control|Keys.S)){Safe(SavePlan);return true;}
        if(key==(Keys.Control|Keys.Z)){Safe(()=>History(-1));return true;}
        if(key==(Keys.Control|Keys.Y)){Safe(()=>History(1));return true;}
        return base.ProcessCmdKey(ref msg,key);
    }
    protected override void Dispose(bool disposing)
    {
        if(disposing){Shutdown();ticker.Dispose();hint.Dispose();}
        base.Dispose(disposing);
    }
}
