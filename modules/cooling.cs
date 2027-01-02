using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

partial class Tool : Orbit
{
    readonly FanChart chart = new FanChart { Dock=DockStyle.Fill };
    readonly MediaSlider pointT = new MediaSlider("Точка",20,89,65,166," °C"),
        pointV = new MediaSlider("Уровень",20,100,60,166,"%"),
        band = new MediaSlider("Запас до снижения",0,15,3,155," °C"),
        delay = new MediaSlider("Задержка снижения",0,180,15,150," с"),
        temp = new MediaSlider("Нагрев",0,120,60,164," °C");
    readonly MediaCheck manual = new MediaCheck("Тест",91);
    readonly MediaChoice profiles = new MediaChoice("Профиль",202),
        mix = new MediaChoice("Как объединять температуры",132,"Максимум","Среднее","Минимум");
    readonly Label count = Caption(32), result = Caption(32), hint = Caption(32), empty = Caption(110);
    readonly ListBox list = new ListBox { Dock=DockStyle.Fill, ForeColor=Ink, BackColor=MediaStyle.Field,
        SelectionMode=SelectionMode.MultiSimple, IntegralHeight=false, DrawMode=DrawMode.OwnerDrawFixed,
        ItemHeight=34, BorderStyle=BorderStyle.None, AccessibleName="Датчики температур и оборотов" };
    readonly HashSet<string> selected = new HashSet<string>();
    readonly FanPreview preview = new FanPreview();
    readonly MediaChoice fanPicker=new MediaChoice("Выберите вентилятор",235);
    readonly Label fanState=Caption(32);
    FanControlProcess controls;
    readonly Dictionary<string,ActiveCurve> activeCurves=new Dictionary<string,ActiveCurve>(StringComparer.Ordinal);
    sealed class ActiveCurve
    {
        internal readonly FanTarget Target;
        internal readonly Settings Settings;
        internal readonly HashSet<string> Sensors;
        internal ActiveCurve(FanTarget target,Settings settings)
        {
            Target=target;
            Settings=settings;
            Sensors=new HashSet<string>(settings.Sensors,StringComparer.Ordinal);
        }
    }
    LightingBridge lighting;
    LightingPanel lightingPage;
    Panel coolingPage;
    MediaButton coolingTab,lightingTab;
    Label lightingError;
    Task<OutputInventory> scan;
    FanTarget[] detectedTargets=new FanTarget[0];
    sealed class OutputInventory
    {
        internal readonly List<FanTarget> Targets=new List<FanTarget>();
        internal readonly List<string> Notes=new List<string>();
    }
    long nextWrite;
    readonly CoolingProfiles library = new CoolingProfiles(Root);
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly SensorFeed[] feeds;
    readonly ToolTip tips = new ToolTip { AutoPopDelay=12000, InitialDelay=420, ReshowDelay=120 };
    readonly Dictionary<string,Queue<double>> trends=new Dictionary<string,Queue<double>>();
    MediaButton controlFan,stopFans,remove,plus,minus;
    Settings draft;
    string editName="";
    string startupProblem;
    bool filling,stopped,refreshing,catalogReady,inventoryRequested;
    readonly string[] presets = new[] { "Тихий", "Сбалансированный", "Усиленный", "Своя кривая" };
    long hintEnd;
    int hover=-1;

    public Tool() : this(SensorSample.Providers()) { }
    internal Tool(Func<SensorSample>[] providers) { feeds=providers.Select(p=>new SensorFeed(p)).ToArray(); }

    static Label Caption(int height)
    {
        return new Label { ForeColor=MediaStyle.Sub,Dock=DockStyle.Top,Height=height,AutoEllipsis=true,
            TextAlign=ContentAlignment.MiddleLeft,UseMnemonic=false };
    }

    protected override void StartModule()
    {
        Text = "Охлаждение и подсветка";
        Padding = new Padding(16);
        MinimumSize = new Size(848,508);
        Size = new Size(982,604);
        var actions=MediaStyle.Row();
        remove=new MediaButton("Удалить",93,RemoveProfile);
        var save=new MediaButton("Сохранить",110,SaveProfile);
        var exchange=new MediaButton("Кривые из файла",159,Exchange);
        actions.Controls.AddRange(new Control[]{profiles,save,remove,exchange});
        tips.SetToolTip(save,"Сохранить текущие настройки или создать именованный профиль");
        tips.SetToolTip(exchange,"Открыть кривую из JSON или добавить её в новую копию конфигурации FanControl");
        var controlRow=MediaStyle.Row();
        controlFan=new MediaButton("Применить кривую",176,ToggleControl,true) { Enabled=false };
        stopFans=new MediaButton("Остановить все",139,StopAll) { Enabled=false };
        var rescan=new MediaButton("Найти устройства",145,ScanOutputs);
        controlRow.Controls.AddRange(new Control[]{fanPicker,controlFan,stopFans,rescan});
        fanPicker.Enabled=false;
        fanPicker.SelectedIndexChanged+=delegate { UpdateControl(false); };
        tips.SetToolTip(controlFan,"Применить текущую кривую к выбранному каналу или вернуть его в автоматику. Правки графика применяются при следующем запуске канала.");
        tips.SetToolTip(stopFans,"Вернуть автоматику всех каналов, которыми управляет sTools.");
        tips.SetToolTip(fanPicker,"Контроллеры платы и корпуса определяются аппаратным провайдером. Вентиляторы GPU определяются через NVML.");
        tips.SetToolTip(rescan,"Обновить список поддерживаемых устройств");
        fanState.Text="Поиск управляемых вентиляторов…";
        fanState.ForeColor=Ink;

        var layout=new TableLayoutPanel { Dock=DockStyle.Fill,ColumnCount=2,RowCount=1,Margin=Padding.Empty };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,40));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,60));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        var sources=new Panel { Dock=DockStyle.Fill,Margin=new Padding(0,0,12,0) };
        var sourceRow=MediaStyle.Row();
        var all=new MediaButton("Все",48,AllSources);
        sourceRow.Controls.AddRange(new Control[]{mix,all,new MediaButton("Обновить",94,()=>Poll(true))});
        tips.SetToolTip(mix,"Выберите одну или несколько температур в списке. При активной кривой температура своего GPU всегда учитывается отдельно.");
        tips.SetToolTip(all,"Снова использовать все доступные температуры");
        empty.Dock=DockStyle.Fill;
        empty.TextAlign=ContentAlignment.MiddleCenter;
        empty.Padding=new Padding(18);
        empty.BackColor=MediaStyle.Field;
        list.DrawItem+=PaintSensor;
        list.FontChanged+=delegate { list.ItemHeight=Math.Max(30,Font.Height*2); };
        list.MouseMove+=ShowHint;
        list.MouseLeave+=delegate { hover=-1; tips.SetToolTip(list,""); };
        sources.Controls.AddRange(new Control[]{list,empty,count,sourceRow});
        var graph=new Panel { Dock=DockStyle.Fill,Margin=Padding.Empty };
        var toolbar=MediaStyle.Row();
        plus=new MediaButton("+ точка",77,chart.AddPoint);
        minus=new MediaButton("− точка",77,chart.RemovePoint);
        toolbar.Controls.AddRange(new Control[]{manual,temp,plus,minus});
        result.ForeColor=Ink;
        graph.Controls.AddRange(new Control[]{chart,result,toolbar});
        chart.Edited+=Edit;
        tips.SetToolTip(manual,"Подставить температуру для проверки кривой без датчиков.");
        layout.Controls.Add(sources,0,0);
        layout.Controls.Add(graph,1,0);

        var adjustments=new TableLayoutPanel { Dock=DockStyle.Bottom,Height=56,ColumnCount=4,RowCount=1,Margin=Padding.Empty };
        foreach (var control in new[]{pointT,pointV,band,delay})
        {
            adjustments.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,25));
            control.Dock=DockStyle.Fill;
            adjustments.Controls.Add(control);
        }
        tips.SetToolTip(band,"Температура должна упасть на это число градусов до снижения оборотов.");
        tips.SetToolTip(delay,"Сколько секунд ждать перед снижением. При нагреве расчёт растёт сразу.");
        pointT.ValueChanged+=delegate { if (!filling) chart.Change(pointT.Value,chart.Speed); };
        pointV.ValueChanged+=delegate { if (!filling) chart.Change(chart.Temperature,pointV.Value); };
        band.ValueChanged+=delegate { Edit(true); };
        delay.ValueChanged+=delegate { Edit(true); };
        hint.Dock=DockStyle.Bottom;
        coolingPage=new Panel {Dock=DockStyle.Fill};
        coolingPage.Controls.AddRange(new Control[]{layout,hint,adjustments,fanState,controlRow,actions});
        coolingTab=new MediaButton("Охлаждение",145,OpenCooling,true);
        lightingTab=new MediaButton("Подсветка",128,OpenLighting);
        var tabs=MediaStyle.Row();
        tabs.Controls.AddRange(new Control[]{coolingTab,lightingTab});
        lightingError=Caption(32);
        lightingError.Dock=DockStyle.Fill;
        lightingError.Visible=false;
        Controls.AddRange(new Control[]{coolingPage,lightingError,tabs});

        var errors=new List<string>();
        try { draft=library.Load(); } catch (Exception e) { errors.Add(e.Message); }
        try { library.LoadCatalog(); catalogReady=true; } catch (Exception e) { errors.Add(e.Message); }
        bool saved=draft!=null;
        if (!saved) draft=new Settings();
        RefreshProfiles(saved?3:1);
        profiles.SelectedIndexChanged+=SelectProfile;
        mix.SelectedIndexChanged+=delegate { Edit(true); };
        manual.CheckedChanged+=delegate {
            if (manual.Checked) StopAll();
            Reset();
            UpdateControl(false);
        };
        FormClosing+=delegate(object sender,FormClosingEventArgs e)
        {
            if (e.CloseReason==CloseReason.UserClosing) StopAll();
        };
        temp.ValueChanged+=delegate { Render(); };
        list.SelectedIndexChanged+=SelectSources;
        ShowSensors(new List<Sensor>(), "Поиск датчиков…");
        LoadSettings(draft);
        Every(500,delegate {
            CollectOutputs();
            if (controls!=null || Visible && coolingPage.Visible && scan==null &&
                WindowState!=FormWindowState.Minimized) Poll(false);
        });
        if (errors.Count>0) startupProblem=String.Join("\r\n",errors);
    }

    void ScanOutputs()
    {
        if (stopped || controls!=null || scan!=null) return;
        inventoryRequested=true;
        fanState.Text="Поиск управляемых вентиляторов…";
        fanPicker.Enabled=controlFan.Enabled=false;
        scan=Task.Run(delegate {
            var result=new OutputInventory();
            try
            {
                using(var board=new BoardFans())
                {
                    result.Targets.AddRange(board.Targets());
                    if(!board.BoardAccess)result.Notes.Add("Для каналов платы нужен подписанный PawnIO.");
                }
            }
            catch(Exception e){result.Notes.Add("Плата и контроллеры · "+e.GetBaseException().Message);}
            try{using(var gpu=new NvidiaFans())result.Targets.AddRange(gpu.Targets());}
            catch(Exception e){result.Notes.Add("NVIDIA NVML · "+e.GetBaseException().Message);}
            return result;
        });
    }

    void CollectOutputs()
    {
        if (scan==null || !scan.IsCompleted || stopped) return;
        var done=scan;
        scan=null;
        try
        {
            var previous=fanPicker.SelectedItem as FanTarget;
            var inventory=done.GetAwaiter().GetResult();
            detectedTargets=inventory.Targets.ToArray();
            fanPicker.Set(detectedTargets,Math.Max(0,Array.FindIndex(detectedTargets,fan=>fan.Same(previous))));
            fanState.Text=detectedTargets.Length>0 ?
                "Выберите вентилятор и нажмите «Применить кривую»." :
                "Управляемые вентиляторы не найдены.";
            if(inventory.Notes.Count>0)fanState.Text+=" "+inventory.Notes[0];
            tips.SetToolTip(fanState,fanState.Text+" "+String.Join(" ",inventory.Notes.Skip(1)));
        }
        catch (Exception e)
        {
            detectedTargets=new FanTarget[0];
            fanPicker.Set(detectedTargets,0);
            fanState.Text=e.Message+" · Показания и тест доступны.";
        }
        UpdateControl(false);
    }

    void StopAll()
    {
        activeCurves.Clear();
        if (controls!=null) controls.Stop();
        UpdateControl(false);
    }

    void ToggleControl()
    {
        var target=fanPicker.SelectedItem as FanTarget;
        if (target==null || scan!=null || manual.Checked || controls!=null && controls.Stopping) return;
        if (activeCurves.Remove(target.Key))
        {
            if (activeCurves.Count==0) StopAll();
            else { nextWrite=0; UpdateControl(true); }
            return;
        }
        if (activeCurves.Count>=FanWorker.MaximumChannels ||
            activeCurves.Values.Any(curve=>curve.Target.Overlaps(target)))
        {
            Status("Остановите пересекающиеся кривые или выберите другой канал.");
            return;
        }
        var settings=Current();
        if (settings.Sensors.Length>0 && !SensorFeed.Temperature(list.Items.OfType<Sensor>(),
            new HashSet<string>(settings.Sensors),settings.Mix).HasValue)
        {
            Status("Нет свежих показаний выбранных датчиков. Проверьте выбор.");
            return;
        }
        string message=target+"\r\n\r\n"+
            (target.Board?"Защитный датчик — температура процессора. ":"Защитный датчик — температура GPU. ")+
            "При остановке управления или потере связи sTools вернёт прежний режим работы. "+
            "Закройте другие программы управления вентиляторами.";
        if (MessageBox.Show(this,message,"Применить кривую охлаждения",MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes) return;
        try
        {
            if (controls==null) controls=new FanControlProcess();
            activeCurves.Add(target.Key,new ActiveCurve(target,settings));
            nextWrite=0;
            UpdateControl(true);
        }
        catch (Exception e)
        {
            fanState.Text=e.Message;
            UpdateControl(false);
        }
    }

    void UpdateControl(bool send)
    {
        if (controls!=null && controls.Finished)
        {
            string warning=controls.Warning;
            controls.Dispose();
            controls=null;
            activeCurves.Clear();
            fanState.Text=warning.Length==0 ? "Управление остановлено. Штатный режим восстановлен." : warning;
            tips.SetToolTip(fanState,fanState.Text);
        }
        var target=fanPicker.SelectedItem as FanTarget;
        bool stopping=controls!=null && controls.Stopping;
        bool active=target!=null && activeCurves.ContainsKey(target.Key);
        fanPicker.Enabled=scan==null && fanPicker.Count>0;
        controlFan.Enabled=fanPicker.Enabled && !manual.Checked && !stopping;
        stopFans.Enabled=controls!=null && !stopping;
        controlFan.Text=active ? "Вернуть автоматику" : "Применить кривую";
        if (controls==null) return;
        if (stopping)
        {
            fanState.Text="Возврат штатной автоматики…";
            return;
        }

        string speed=active?controls.Speed(target):"";
        fanState.Text="Активные кривые · "+activeCurves.Count+
            (speed.Length>0?"    Текущий канал · "+speed+" %":"");
        string channels=String.Join("\n",activeCurves.Values.Select(curve=>curve.Target.ToString()));
        if (tips.GetToolTip(fanState)!=channels) tips.SetToolTip(fanState,channels);
        long now=clock.ElapsedMilliseconds;
        if (!send || now<nextWrite) return;
        nextWrite=now+400;
        var batch=new List<FanCommand>(activeCurves.Count);
        foreach (var binding in activeCurves.Values.ToArray())
        {
            var conf=binding.Settings;
            double? degrees=SensorFeed.Temperature(list.Items.OfType<Sensor>(),binding.Sensors,conf.Mix);
            if (binding.Sensors.Count>0 && !degrees.HasValue)
            {
                activeCurves.Remove(binding.Target.Key);
                Status("Канал возвращается в автоматику. Пропали показания датчика · "+binding.Target.Label);
                continue;
            }
            batch.Add(new FanCommand {
                Device=binding.Target.Gpu, Fan=binding.Target.Fan, Points=conf.Curve,
                Temperature=binding.Sensors.Count==0?null:degrees, Delay=conf.Delay, Hysteresis=conf.Hysteresis
            });
        }
        if (batch.Count==0) StopAll();
        else controls.Update(batch.ToArray());
    }

    protected override void StopModule()
    {
        stopped=true;
        if (controls!=null) controls.Dispose();
        if (lightingPage!=null) lightingPage.Dispose();
        if (lighting!=null) lighting.Dispose();
        tips.Dispose();
        base.StopModule();
    }
    void OpenCooling()
    {
        coolingTab.Highlighted=true;
        lightingTab.Highlighted=false;
        if(lightingPage!=null)lightingPage.Hide();
        lightingError.Hide();
        coolingPage.Show();
        if(!inventoryRequested)ScanOutputs();
    }
    void OpenLighting()
    {
        coolingTab.Highlighted=false;
        lightingTab.Highlighted=true;
        coolingPage.Hide();
        if(lightingPage!=null){lightingPage.Show();return;}
        try
        {
            if(lighting==null)
            {
                var args=Environment.GetCommandLineArgs();
                int parent;
                if(args.Length<2 || !Int32.TryParse(args[1],out parent) || parent<=0)
                    throw new InvalidOperationException("Откройте «Охлаждение и подсветку» из каталога sTools.");
                lighting=new LightingBridge(HostPath(parent));
            }
            lightingPage=new LightingPanel(lighting,Path.Combine(Root,"lighting-presets.json"));
            lightingError.Hide();
            Controls.Add(lightingPage);
            Controls.SetChildIndex(lightingPage,0);
            lightingPage.Scan();
        }
        catch(Exception e){lightingError.Text=e.GetBaseException().Message;lightingError.Show();}
    }
    protected override void Open()
    {
        Reveal();
        if(startupProblem!=null)
        {
            string message=startupProblem;
            startupProblem=null;
            Warn(message);
        }
        if(!inventoryRequested && coolingPage.Visible)ScanOutputs();
        else if(coolingPage.Visible && scan==null)Poll(true);
    }

    Settings Current()
    {
        var cfg=Settings.From(chart.Graph);
        cfg.Sensors=selected.OrderBy(s=>s,StringComparer.Ordinal).ToArray();
        cfg.Mix=mix.SelectedIndex;
        cfg.Hysteresis=band.Value;
        cfg.Delay=delay.Value;
        return cfg;
    }
    void RefreshProfiles(int index)
    {
        filling=true;
        try { profiles.Set(presets.Concat(library.Names.Select(n=>"• "+n)),index); }
        finally { filling=false; }
        remove.Enabled=profiles.SelectedIndex>=presets.Length;
    }
    void SelectProfile(object sender,EventArgs args)
    {
        if (filling) return;
        int i=profiles.SelectedIndex;
        remove.Enabled=i>=presets.Length;
        if (i>=presets.Length)
        {
            editName=library.Names[i-presets.Length];
            LoadSettings(library.Get(editName));
        }
        else
        {
            editName="";
            if (i==3) LoadSettings(draft);
            else
            {
                var cfg=Settings.From(FanCurve.Preset(i));
                cfg.Sensors=selected.ToArray();
                cfg.Mix=mix.SelectedIndex;
                LoadSettings(cfg);
            }
        }
        hintEnd=0;
        Render();
    }
    void LoadSettings(Settings cfg)
    {
        filling=true;
        try
        {
            chart.SetGraph(cfg.Graph());
            selected.Clear();
            selected.UnionWith(cfg.Sensors);
            HighlightSources();
            mix.SelectedIndex=cfg.Mix;
            band.Value=cfg.Hysteresis;
            delay.Value=cfg.Delay;
        }
        finally { filling=false; }
        Edit(false);
        Reset();
    }
    void Edit(bool changed)
    {
        if (filling) return;
        filling=true;
        try
        {
            if (changed)
            {
                hintEnd=0;
                draft=Current();
                profiles.SelectedIndex=3;
                remove.Enabled=false;
            }
            plus.Enabled=chart.Graph.Count<FanCurve.Limit;
            minus.Enabled=chart.Graph.Count>2;
            pointT.Text=String.Format("Точка {0}/{1}",chart.Index+1,chart.Graph.Count);
            pointT.Value=chart.Temperature;
            pointV.Value=chart.Speed;
        }
        finally { filling=false; }
        if (changed) Reset();
    }
    void SaveProfile()
    {
        try
        {
            using (var form=new ProfileDialog(library,editName,false))
            {
                if (form.ShowDialog(this)!=DialogResult.OK) return;
                string name=form.NameValue;
                if (!catalogReady && name.Length>0) throw new InvalidDataException(
                    "Не удалось прочитать cooling-presets.json. Именованные профили защищены от перезаписи.");
                var cfg=Current();
                library.Save(name,cfg);
                draft=cfg;
                editName=name;
                int index=name.Length==0 ? 3 : presets.Length+
                    Array.FindIndex(library.Names,n=>String.Equals(n,name,StringComparison.OrdinalIgnoreCase));
                RefreshProfiles(index);
                Status("Текущая кривая и выбор датчиков сохранены.");
            }
        }
        catch (Exception e) { Warn(e.Message); }
    }
    void RemoveProfile()
    {
        if (profiles.SelectedIndex<presets.Length) return;
        try
        {
            using (var form=new ProfileDialog(library,editName,true))
                if (form.ShowDialog(this)!=DialogResult.OK) return;
            library.Delete(editName);
            draft=Current();
            editName="";
            RefreshProfiles(3);
            Status("Профиль удалён из списка. Текущая кривая оставлена для редактирования.");
        }
        catch (Exception e) { Warn(e.Message); }
    }
    void Exchange()
    {
        try
        {
            using (var dialog=new OpenFileDialog { Filter="Профиль FanControl (*.json)|*.json",
                Title="Выберите свою конфигурацию FanControl для импорта или создания копии",RestoreDirectory=true })
            {
                string folder=Path.Combine(Root,"FanControl","291","app","Configurations");
                if (Directory.Exists(folder)) dialog.InitialDirectory=folder;
                if (dialog.ShowDialog(this)!=DialogResult.OK) return;
                var available=list.Items.OfType<Sensor>().ToArray();
                using (var form=new FanExchange(dialog.FileName,Current(),available,
                    scan==null?detectedTargets:new FanTarget[0]))
                {
                    if (form.ShowDialog(this)!=DialogResult.OK) return;
                    if (form.Imported!=null)
                    {
                        foreach(var entry in form.Imported)
                        {
                            if(entry.Source.Length==0)continue;
                            var sensor=FanConfiguration.MatchSensor(entry.Source,available,false);
                            entry.Settings.Sensors=new[]{sensor==null?entry.Source:sensor.Id};
                        }
                        if(form.OpenSelected)
                        {
                            if(form.OpenChannelId!=null)
                            {
                                var target=scan==null?FanConfiguration.MatchTarget(form.OpenChannelId,detectedTargets):null;
                                if(target==null){Status("Канал изменился. Обновите список и повторите импорт.");return;}
                                fanPicker.SelectedIndex=Array.IndexOf(detectedTargets,target);
                            }
                            editName="";
                            draft=form.Imported[0].Settings;
                            RefreshProfiles(3);
                            LoadSettings(draft);
                            Status(form.OpenChannelId==null?
                                "Кривая открыта. Проверьте датчики и сохраните профиль, чтобы оставить изменения.":
                                "Канал и кривая открыты. Проверьте датчики перед применением.");
                        }
                        else
                        {
                            int imported=library.Import(form.Imported);
                            int selectedProfile=editName.Length==0?profiles.SelectedIndex:presets.Length+
                                Array.IndexOf(library.Names,editName);
                            RefreshProfiles(selectedProfile);
                            Status(imported==0?"Поддерживаемые кривые уже сохранены.":"Добавлено профилей · "+imported);
                        }
                    }
                    else if (form.Exported!=null)
                        Status("Сохранено в "+Path.GetFileName(form.Exported)+". Выходы отключены. Откройте копию в FanControl.");
                }
            }
        }
        catch (Exception e) { Warn(e.Message); }
    }
    void Status(string text)
    {
        hintEnd=clock.ElapsedMilliseconds+9000;
        hint.Text=text;
        tips.SetToolTip(hint,text);
    }

    void AllSources()
    {
        selected.Clear();
        HighlightSources();
        Edit(true);
    }
    void SelectSources(object sender,EventArgs args)
    {
        if (refreshing) return;
        var before=new HashSet<string>(selected);
        refreshing=true;
        try
        {
            for (int i=0;i<list.Items.Count;++i)
            {
                var s=(Sensor)list.Items[i];
                if (s.Fan) { if (list.GetSelected(i)) list.SetSelected(i,false); continue; }
                if (!list.GetSelected(i)) selected.Remove(s.Id);
                else if (selected.Count<256 || selected.Contains(s.Id)) selected.Add(s.Id);
                else { list.SetSelected(i,false); Status("Можно выбрать до 256 датчиков."); }
            }
        }
        finally { refreshing=false; }
        if (!selected.SetEquals(before)) Edit(true);
    }
    void HighlightSources()
    {
        refreshing=true;
        try
        {
            for (int i=0;i<list.Items.Count;++i)
            {
                var s=(Sensor)list.Items[i];
                list.SetSelected(i,!s.Fan && selected.Contains(s.Id));
            }
        }
        finally { refreshing=false; }
    }

    void ShowHint(object sender,MouseEventArgs e)
    {
        int i=list.IndexFromPoint(e.Location);
        if (i==hover) return;
        if (i<0 || i>=list.Items.Count) { hover=-1; tips.SetToolTip(list,""); return; }
        hover=i;
        var s=(Sensor)list.Items[i];
        Queue<double> data;
        string range="";
        if (s.HasReading && trends.TryGetValue(s.TrendKey,out data) && data.Count>1)
            range=String.Format("\nДиапазон {0:0.#}–{1:0.#} {2}",data.Min(),data.Max(),s.Unit);
        tips.SetToolTip(list,s.Name+"\n"+s.Id+range);
    }

    void PaintSensor(object sender,DrawItemEventArgs e)
    {
        if (e.Index<0 || e.Index>=list.Items.Count) return;
        var s=(Sensor)list.Items[e.Index];
        bool active=(e.State&DrawItemState.Selected)!=0 && !s.Fan;
        var r=e.Bounds;
        using (var fill=new SolidBrush(active?Color.FromArgb(42,Accent):MediaStyle.Field))
            e.Graphics.FillRectangle(fill,r);
        int right=TextRenderer.MeasureText(s.Reading,list.Font).Width+10;
        int offset=Font.Height+7;
        using (var brush=new SolidBrush(active?Accent:s.Fan?MediaStyle.Sub:MediaStyle.Edge))
            e.Graphics.FillEllipse(brush,r.X+8,r.Y+r.Height/2-4,8,8);
        int gap=r.Right-right-12;
        Queue<double> points;
        if (s.HasReading && r.Width>=19*Font.Height && trends.TryGetValue(s.TrendKey,out points) && points.Count>=2)
        {
            int w=Font.Height*3;
            gap-=w+8;
            double lo=points.Min(),hi=points.Max(),range=Math.Max(1,hi-lo);
            var line=points.Select((v,i)=>new PointF(gap+2+w*i/(points.Count-1f),
                r.Top+r.Height*(float)(0.50-0.60*(v-(lo+hi)/2)/range))).ToArray();
            e.Graphics.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var pen=new Pen(active?Accent:MediaStyle.Sub,1.5f)) e.Graphics.DrawLines(pen,line);
        }
        MediaStyle.Draw(e.Graphics,s.Name,Font,new Rectangle(r.X+offset,r.Y,gap-offset-4,r.Height),Ink);
        MediaStyle.Draw(e.Graphics,s.Reading,Font,new Rectangle(r.Right-right-9,r.Y,right,r.Height),
            active?MediaStyle.Accent:MediaStyle.Sub,TextFormatFlags.Right);
        if ((e.State&DrawItemState.Focus)!=0) e.DrawFocusRectangle();
    }

    void Reset()
    {
        preview.DelaySeconds=delay.Value;
        preview.Hysteresis=band.Value;
        preview.Reset();
        temp.Enabled=manual.Checked;
        CountSources();
        Render();
    }

    void Render()
    {
        if (stopped || IsDisposed) return;
        long now=clock.ElapsedMilliseconds;
        if (now>=hintEnd && hintEnd>=0)
        {
            hintEnd=-1;
            hint.Text="ЛКМ добавляет точку, ПКМ удаляет. Тяните с Shift по одной оси, с Ctrl точнее. При 90 °C всегда 100 %.";
            tips.SetToolTip(hint,hint.Text);
        }
        UpdateControl(true);
        double? t=manual.Checked ? (double?)temp.Value :
            SensorFeed.Temperature(list.Items.OfType<Sensor>(),selected,mix.SelectedIndex);
        if (!t.HasValue)
        {
            preview.Reset();
            chart.ShowValue(null,0);
            result.Text=selected.Count>0 ? "Нет выбранного датчика. Расчёт остановлен." :
                "Для предпросмотра без датчиков включите тест.";
            return;
        }
        int level=preview.Calculate(chart.Graph,t.Value,now);
        chart.ShowValue(t,level);
        result.Text=String.Format("{0}   ·   {1:F1} °C   →   {2} %",manual.Checked?"Тест":"Предпросмотр",t,level);
    }

    void CountSources()
    {
        int n=list.Items.OfType<Sensor>().Count(s=>!s.Fan);
        int present=list.Items.OfType<Sensor>().Count(s=>!s.Fan && selected.Contains(s.Id));
        count.Text=(selected.Count==0 ? "Температуры   "+n : "Доступно   "+present+"/"+selected.Count)+
            "    ·    Вентиляторы   "+(list.Items.Count-n);
    }
    void ShowSensors(List<Sensor> data,string message)
    {
        refreshing=true;
        list.BeginUpdate();
        try
        {
            int scroll=list.TopIndex;
            hover=-1;
            list.Items.Clear();
            foreach (var s in data)
            {
                int i=list.Items.Add(s);
                if (!s.Fan && selected.Contains(s.Id)) list.SetSelected(i,true);
            }
            empty.Text=message;
            list.Visible=data.Count!=0;
            empty.Visible=data.Count==0;
            if (scroll>=0 && scroll<list.Items.Count) list.TopIndex=scroll;
            CountSources();
        }
        finally { list.EndUpdate(); refreshing=false; }
    }
    void Poll(bool force)
    {
        if (stopped || IsDisposed) return;
        long now=clock.ElapsedMilliseconds;
        bool changed=force;
        foreach (var feed in feeds)
        {
            if (feed.Collect(now))
            {
                changed=true;
                foreach (var sensor in feed.Current.Data)
                {
                    if(!sensor.HasReading)continue;
                    Queue<double> data;
                    if (!trends.TryGetValue(sensor.TrendKey,out data)) trends[sensor.TrendKey]=data=new Queue<double>();
                    data.Enqueue(sensor.Value);
                    while (data.Count>24) data.Dequeue();
                }
            }
            feed.Start(now,force);
        }
        if (changed)
        {
            var samples=feeds.Select(f=>f.Current).Where(s=>s!=null).ToArray();
            var data=samples.SelectMany(s=>s.Data).GroupBy(s=>s.Id)
                .Select(g=>g.OrderByDescending(s=>s.HasReading).First())
                .OrderBy(s=>s.Fan).ThenBy(s=>s.Name).ToList();
            var ids=new HashSet<string>(data.Where(s=>s.HasReading).Select(s=>s.TrendKey));
            foreach (string key in trends.Keys.Where(k=>!ids.Contains(k)).ToArray()) trends.Remove(key);
            string note=samples.Length<feeds.Length ? "Поиск датчиков…" :
                samples.Select(s=>s.Note).FirstOrDefault(n=>!String.IsNullOrEmpty(n)) ??
                "Нет показаний. Проверьте кривую в тестовом режиме.";
            ShowSensors(data,note);
        }
        Render();
    }
}

#if COOLING_TEST
static class CoolingTest
{
    static void Check(bool success)
    {
        if (!success) throw new Exception("FanPreview assertion failed");
    }
    public static void Main(string[] args)
    {
        BoardRuntime.Register();
        for (int p = 0; p < 3; p++)
        {
            for (int t = -50; t <= 150; t++)
            {
                int value = FanPreview.Curve(p, t);
                Check(value >= 30 && value <= 100 && value >= FanPreview.Curve(p, t - 1));
                if (t >= 90) Check(value == 100);
            }
        }
        var preview = new FanPreview();
        Check(preview.Step(1, 65, 0) == 60);
        Check(preview.Step(1, 63, 18000) == 60);
        Check(preview.Step(1, 40, 20000) == 60);
        Check(preview.Step(1, 40, 34999) == 60);
        Check(preview.Step(1, 40, 35000) == 35);
        Check(preview.Step(1, 90, 35001) == 100);
        Check(preview.Step(1, 50, 35002) == 100);
        preview.Reset();
        Check(preview.Step(1, 40, 35003) == 35);
        preview.DelaySeconds = 0;
        preview.Hysteresis = 5;
        Check(preview.Step(3, 70, 40000) == 70);
        Check(preview.Step(3, 67, 40001) == 70);
        Check(preview.Step(3, 65, 40002) == 60);
        bool rejected = false;
        try { new Tool.Settings { Low = 80, Middle = 50 }.Validate(); }
        catch (InvalidDataException) { rejected = true; }
        Check(rejected);
        Console.WriteLine("FanPreview tests passed");
        CoolingControlTests.Run();
        OpenRgbLightingTest.Run();
        if(args.Length==1)
        {
            var config=new FanConfiguration(CoolingProfiles.ReadConfig(args[0]));
            Check(config.Channels.Length>0 && config.Graphs.Length>0);
            Console.WriteLine("FanControl v"+config.Version+": "+config.Channels.Length+" channels, "+
                config.Graphs.Length+" compatible curves.");
        }
    }
}
#endif
