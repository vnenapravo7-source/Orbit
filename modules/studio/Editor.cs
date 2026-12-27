using System;
using System.IO;
using System.Drawing;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

sealed class StudioEditor : Orbit
{
    const int FieldWidth=252;
    readonly Project doc;
    readonly EditorView preview=new EditorView{Placeholder="Загрузка записи…",AccessibleName="Предпросмотр записи"};
    readonly StudioTimeline timeline=new StudioTimeline();
    readonly MediaPage[] pages=new MediaPage[3];
    readonly MediaButton[] tabs=new MediaButton[3];
    readonly MediaChoice background=new MediaChoice("Цвет фона",FieldWidth,"Графит","Светлый","Море","Сирень","Закат"),
        cursor=new MediaChoice("Курсор",FieldWidth,"Скрыть курсор","Точка с подсветкой","Стрелка","Стрелка с подсветкой"),
        instrument=new MediaChoice("Инструмент",FieldWidth,"Приближение","Текст","Стрелка","Прямоугольник","Скрыть область","Пикселизация"),
        colour=new MediaChoice("Цвет",FieldWidth,"Оранжевый","Белый","Бирюзовый","Жёлтый","Графит"),
        annotations=new MediaChoice("Нет меток",FieldWidth);
    readonly MediaSlider zoom=new MediaSlider("Зум при клике",100,300,130,FieldWidth," %"),
        padding=new MediaSlider("Отступ",0,20,0,FieldWidth," %"),
        radius=new MediaSlider("Скругление",0,20,0,FieldWidth," %"),
        magnify=new MediaSlider("Приближение",110,400,175,FieldWidth," %"),
        duration=new MediaSlider("Длительность",1,30,3,FieldWidth," с"),
        gain=new MediaSlider("Громкость",0,200,100,FieldWidth," %");
    readonly MediaCheck fade=new MediaCheck("Плавное начало и конец",FieldWidth),
        fixedRange=new MediaCheck("На всём отрезке",FieldWidth);
    readonly TextBox caption=new TextBox{Width=FieldWidth,MaxLength=250,BorderStyle=BorderStyle.FixedSingle,
        Margin=new Padding(5,5,3,8),AccessibleName="Текст метки"};
    readonly Label state=new Label{Dock=DockStyle.Bottom,Height=33,Padding=new Padding(5,0,4,0),
            ForeColor=MediaStyle.Sub,TextAlign=ContentAlignment.MiddleLeft},
        time=MediaStyle.Label("",182),help=MediaStyle.Label("",FieldWidth,64);
    readonly MediaButton undo,redo,full,save,export,play,remove;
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
    readonly string[] labels={"Приближение","Текст","Стрелка","Рамка","Маска","Пиксели"};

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
            initialStatus=status;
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
                tabs[i]=Button(new[]{"Кадр","Метки","Звук"}[i],81,()=>Page(id));
                navigation.Controls.Add(tabs[i]);
            }
            sidebar.Controls.Add(navigation);
            var view=new Panel{Dock=DockStyle.Fill};
            view.Controls.AddRange(new Control[]{preview,sidebar});
            pages[0].Body.Controls.AddRange(new Control[]{
                zoom,cursor,MediaStyle.Label("Оформление",FieldWidth),background,padding,radius,
                Button("Предыдущий клик",FieldWidth,()=>JumpClick(-1)),
                Button("Следующий клик",FieldWidth,()=>JumpClick(1)),
                MediaStyle.Label("Перетаскивайте края выделения на шкале, чтобы обрезать запись.",FieldWidth,66)});
            pages[1].Body.Controls.AddRange(new Control[]{
                instrument,magnify,caption,colour,duration,fixedRange,help,
                MediaStyle.Label("На шкале",FieldWidth),annotations,
                remove=Button("Удалить метку",FieldWidth,RemoveAnnotation)});
            pages[2].Body.Controls.AddRange(new Control[]{
                MediaStyle.Label(File.Exists(Path.ChangeExtension(path,".wav"))?"Микрофон · 44,1 кГц":"Нет звуковой дорожки",FieldWidth),
                gain,fade,MediaStyle.Label("При 0 % ролик экспортируется без звука. Плавный переход занимает полсекунды.",FieldWidth,85)});
            gain.Enabled=fade.Enabled=File.Exists(Path.ChangeExtension(path,".wav"));
            bar.Controls.AddRange(new Control[]{
                undo=Button("Назад",83,()=>History(-1)),redo=Button("Вперёд",88,()=>History(1)),
                Button("Сброс",87,ResetPlan),
                save=Button("Сохранить правки",165,SavePlan),
                full=Button("На весь экран · F11",185,Fullscreen),
                export=Button("Экспорт",116,Export,true)});
            transport.Controls.AddRange(new Control[]{
                play=Button("Пуск",94,Play),time,
                Button("Начало",88,()=>Trim(position,position<plan.Last?plan.Last:doc.Duration)),
                Button("Конец",80,()=>Trim(position>=plan.First?plan.First:0,position+1)),
                Button("Вырезать",102,Cut),
                Button("Весь ролик",115,()=>Trim(0,doc.Duration)),
                Button("Вернуть вырезы",155,RestoreCuts)});
            bar.Padding=new Padding(1,1,1,8);
            transport.Dock=DockStyle.Bottom;
            transport.Padding=new Padding(1,6,1,0);
            Controls.AddRange(new Control[]{view,transport,timeline,state,bar});
            hint.SetToolTip(undo,"Отменить правку · Ctrl + Z");
            hint.SetToolTip(redo,"Вернуть правку · Ctrl + Y");
            hint.SetToolTip(timeline,"Фиолетовый — зум, зелёный — метки, штриховка — вырезанные части.");
            hint.SetToolTip(save,"Файл правок хранится рядом с исходной записью. Исходные кадры не меняются.");
            hint.SetToolTip(play,"Пробел — запуск и пауза");
            timeline.Seek=Seek;
            timeline.Trim=(a,b)=>Safe(()=>Trim(a,b));
            preview.Place=(a,b)=>Safe(()=>Place(a,b));
            foreach(var slider in new[]{zoom,padding,radius,gain})
            {
                slider.ValueChanged+=delegate{if(!syncing) Safe(()=>UpdateStyle(!slider.Capture));};
                slider.MouseCaptureChanged+=delegate{if(!slider.Capture && !syncing)Safe(()=>UpdateStyle(true));};
            }
            foreach (var choice in new[]{background,cursor})
                choice.SelectedIndexChanged+=delegate{ if(!syncing) Safe(()=>UpdateStyle(true)); };
            fade.CheckedChanged+=delegate{ if(!syncing) Safe(()=>UpdateStyle(true)); };
            instrument.SelectedIndexChanged+=delegate{Tools();};
            annotations.SelectedIndexChanged+=delegate{
                if(!syncing && annotations.SelectedIndex>=0)
                    Seek(SpanAt(annotations.SelectedIndex).First);
            };
            fixedRange.CheckedChanged+=delegate{Tools();};
            ticker.Tick+=delegate{Safe(Tick);};
            FormClosing+=BeforeClose;
            Shown+=delegate{Initialise();};
            saved=plan.Snapshot();
            history.Add(saved);
            Sync();
            Page(0);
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
                var raw=doc.Plan(0,doc.Duration,100,false,false);
                for (int i=0;i<timeline.Tiles && !shuttingDown;i++)
                {
                    int slot=i;
                    using(var frame=doc.Render((int)((long)(2*i+1)*doc.Duration/(2*timeline.Tiles)),raw))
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
        if (!Visible || WindowState==FormWindowState.Minimized) Reveal();
        else Activate();
    }
    void Status(string value)
    {
        MediaStyle.Status(state,value);
        hint.SetToolTip(state,value);
    }
    string Stamp(int i)
    {
        double seconds=i/(double)doc.Fps;
        return TimeSpan.FromSeconds(seconds).ToString(seconds>=3600?@"hh\:mm\:ss\.f":@"mm\:ss\.f");
    }
    string Summary()
    {
        int count=sequence==null?plan.Last-plan.First:sequence.Length;
        return doc.Width+" × "+doc.Height+"   ·   "+doc.Fps+" к/с   ·   "+Stamp(plan.First)+" — "+
            Stamp(plan.Last)+"   ·   на выходе "+Stamp(count)+"   ·   "+Path.GetFileName(doc.Name);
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
        page=id;
        for(int i=0;i<pages.Length;i++)
        {
            tabs[i].Highlighted=i==id;
            pages[i].Visible=i==id;
        }
        Tools();
    }
    void Tools()
    {
        int kind=instrument.SelectedIndex;
        magnify.Visible=kind==0;
        colour.Visible=kind>=1 && kind<=3;
        caption.Visible=kind==1;
        duration.Enabled=!fixedRange.Checked;
        help.Text=kind==0?"Щёлкните на кадре, чтобы выбрать центр приближения.":
            kind==1?"Введите текст и нажмите на кадр.":
            kind==2?"Проведите от начала к концу стрелки.":
            kind==4?"Выделите прямоугольник. Маска закроет содержимое чёрным.":
            kind==5?"Выделите область. Для полной защиты данных выберите маску.":"Протяните рамку на кадре.";
        preview.Drawing=page==1 && !playing && !exporting;
        preview.Cursor=preview.Drawing?Cursors.Cross:Cursors.Default;
    }
    void Sync()
    {
        syncing=true;
        try
        {
            zoom.Value=plan.Zoom;cursor.SelectedIndex=plan.Cursor;
            background.SelectedIndex=plan.Background;padding.Value=plan.Padding;radius.Value=plan.Radius;
            gain.Value=plan.Gain;fade.Checked=plan.Fade;
            var items=plan.Points.Select(x=>Stamp(x.First)+" · Зум "+x.Zoom+" %")
                .Concat(plan.Layers.Select(x=>Stamp(x.First)+" · "+labels[(int)x.Kind])).ToArray();
            annotations.Set(items,items.Length-1);
            remove.Enabled=annotations.Enabled=items.Length>0;
        }
        finally {syncing=false;}
        Changed(false);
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
            renderPlan.Cuts.Count!=plan.Cuts.Count || !renderPlan.Cuts.Select(s=>s.First+"-"+s.Last)
                .SequenceEqual(plan.Cuts.Select(s=>s.First+"-"+s.Last)))
            sequence=plan.Timeline(doc);
        renderPlan=Edition.Restore(snapshot,doc);
        dirty=saved!=snapshot;
        discardOnClose=false;
        Text="sTools · Редактор записи"+(dirty?"  •":"");
        undo.Enabled=historyIndex>0;
        redo.Enabled=historyIndex+1<history.Count;
        save.Enabled=dirty;
        timeline.SetPlan(plan,doc.Duration);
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
        Sync();
    }
    void ResetPlan() {plan=Edition.Original(doc);Commit();}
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
        plan.First=a;plan.Last=b;
        position=Math.Max(a,Math.Min(position,b-1));
        Commit();
    }
    void Cut()
    {
        if (plan.First==0 && plan.Last==doc.Duration)
            throw new InvalidOperationException("Сначала выделите отрезок на шкале.");
        plan.Cuts.Add(new Edition.Span{First=plan.First,Last=plan.Last});
        plan.First=0;plan.Last=doc.Duration;
        Commit();
        int i=Array.BinarySearch(sequence,position);
        Seek(sequence[Math.Min(sequence.Length-1,i<0?~i:i)]);
    }
    void RestoreCuts() {plan.Cuts.Clear();Commit();}
    void JumpClick(int direction)
    {
        int next=doc.NextClick(position,direction);
        if(next>=0) Seek(next);
        else Status("В этом направлении больше нет кликов.");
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
        if(page!=1 || playing || exporting) return;
        Point a=plan.ToSource(doc,position,start),b=plan.ToSource(doc,position,end);
        int begin=fixedRange.Checked?plan.First:position;
        int finish=fixedRange.Checked?plan.Last:Math.Min(doc.Duration,position+duration.Value*doc.Fps);
        var kind=(Edition.Tool)instrument.SelectedIndex;
        if (kind==Edition.Tool.Zoom)
        {
            if(!fixedRange.Checked) begin=Math.Max(0,begin-doc.Fps/3);
            plan.Points.Add(new Edition.Focus{X=a.X,Y=a.Y,First=begin,Last=finish,Zoom=magnify.Value});
        }
        else
        {
            if (kind==Edition.Tool.Text && String.IsNullOrWhiteSpace(caption.Text))
                throw new InvalidOperationException("Введите текст метки.");
            if (kind!=Edition.Tool.Text && Math.Abs(a.X-b.X)+Math.Abs(a.Y-b.Y)<4)
                throw new InvalidOperationException("Проведите мышью по кадру.");
            plan.Layers.Add(new Edition.Annotation{X=a.X,Y=a.Y,X2=b.X,Y2=b.Y,Kind=kind,
                First=begin,Last=finish,Text=kind==Edition.Tool.Text?caption.Text:null,Colour=colour.SelectedIndex});
        }
        Commit();
        syncing=true;
        annotations.SelectedIndex=kind==Edition.Tool.Zoom?plan.Points.Count-1:annotations.Count-1;
        syncing=false;
    }
    void Seek(int index)
    {
        StopPlayback();
        position=Math.Max(0,Math.Min(doc.Duration-1,index));
        Render();
    }
    void Render()
    {
        timeline.SetPosition(position);
        time.Text=Stamp(position)+"  /  "+Stamp(doc.Duration);
        if(rendering || shuttingDown || exporting) { pending=true;return; }
        int frame=position;
        var options=renderPlan;
        rendering=true;
        pending=false;
        render=Task.Run(delegate{
            try { mailbox.Offer(doc.Render(frame,options)); }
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
    void Play()
    {
        if(playing) { StopPlayback();return; }
        int at=Array.BinarySearch(sequence,position);
        playStart=at>=0?at:~at;
        if(playStart>=sequence.Length-1) playStart=0;
        position=sequence[playStart];
        if (plan.Gain!=0 && File.Exists(Path.ChangeExtension(doc.Name,".wav")))
            audio=new StudioSound(doc,renderPlan,sequence,playStart,message=>Post(()=>Status(message)));
        playing=true;play.Text="Пауза";Tools();
        clock.Restart();ticker.Start();Render();
    }
    void Tick()
    {
        if(!playing) return;
        int at=playStart+(int)(clock.Elapsed.TotalSeconds*doc.Fps);
        if(at>=sequence.Length)
        {
            StopPlayback();position=sequence[sequence.Length-1];Render();return;
        }
        if(position!=sequence[at]) {position=sequence[at];Render();}
    }
    void StopPlayback()
    {
        if(!playing) return;
        playing=false;clock.Stop();ticker.Stop();play.Text="Пуск";
        if(audio!=null){audio.Dispose();audio=null;}
        Tools();
    }
    void Fullscreen()
    {
        if(fullScreen)
        {
            TopMost=false;
            WindowState=FormWindowState.Normal;
            Bounds=normalBounds;
            full.Text="На весь экран · F11";
        }
        else
        {
            normalBounds=Bounds;
            Bounds=Screen.FromControl(this).Bounds;
            TopMost=true;
            full.Text="В окне · F11";
        }
        fullScreen=!fullScreen;
    }
    void Export()
    {
        if (exporting) { cancelled=true;Status("Отменяю экспорт…");return; }
        StopPlayback();
        string path;
        bool mp4;
        using(var dialog=new SaveFileDialog{Title="Экспорт записи",InitialDirectory=Path.GetDirectoryName(doc.Name),
              FileName=Path.GetFileNameWithoutExtension(doc.Name),
              Filter="MP4 · H.264 / AAC|*.mp4|AVI · MJPEG / PCM|*.avi",OverwritePrompt=false})
        {
            if(dialog.ShowDialog(this)!=DialogResult.OK || shuttingDown) return;
            mp4=dialog.FilterIndex==1;
            path=Path.ChangeExtension(dialog.FileName,mp4?".mp4":".avi");
            if(File.Exists(path))throw new IOException("Файл уже существует. Выберите другое имя.");
        }
        export.Text="Отменить";
        foreach(Control item in bar.Controls)if(item!=export)item.Enabled=false;
        sidebar.Enabled=timeline.Enabled=transport.Enabled=false;
        exporting=true;cancelled=false;Tools();Status("Подготовка видео…");
        var options=renderPlan;
        encode=Task.Run(delegate{
            string result;
            try
            {
                Action<int> progress=n=>Post(()=>Status("Экспорт · "+n+" %"));
                if (mp4) Mp4.Export(doc,path,options,progress,()=>cancelled);
                else doc.Export(path,options,progress,()=>cancelled);
                result="Сохранено · "+path;
            }
            catch(OperationCanceledException){result="Экспорт отменён.";}
            catch(Exception ex){result=(mp4?"Проверьте поддержку H.264 в Windows. ":"Ошибка экспорта. ")+ex.GetBaseException().Message;}
            Post(delegate{
                exporting=false;
                export.Text="Экспорт";
                foreach(Control item in bar.Controls)item.Enabled=true;
                sidebar.Enabled=timeline.Enabled=transport.Enabled=true;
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
        if (caption.Focused || exporting) return base.ProcessCmdKey(ref msg,key);
        if(key==Keys.Space){Safe(Play);return true;}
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
