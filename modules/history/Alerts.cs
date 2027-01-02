using System;
using System.IO;
using System.Windows.Forms;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

sealed class LaunchFilter
{
    internal int Mode;
    internal bool Camera=true,Microphone=true;
    internal string Monitor = "";
    internal readonly SortedSet<string> Muted=new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
    internal bool Accept(string kind,string name)
    {
        if(kind!="Запуск" && kind!="Выход")return false;
        if((Mode==1 || Mode==3) && kind!="Запуск" || Mode==2 && kind!="Выход")return false;
        return !Muted.Contains(ProcessTransitions.Clean(name));
    }
    internal bool AcceptSignature(SignatureStatus? status)
    {
        return Mode!=3 || status==SignatureStatus.Unsigned || status==SignatureStatus.Untrusted;
    }
    internal void Add(string name)
    {
        string clean=ProcessTransitions.Clean(name);
        if(String.IsNullOrEmpty(clean) || name.Length>512 || name.Any(Char.IsControl) ||
            clean.IndexOfAny(new[]{'*','?','/','\\',':','|','"','<','>'})>=0)
            throw new InvalidDataException("Укажите имя приложения без папок и масок.");
        if(!Muted.Contains(clean) && Muted.Count>=200)throw new InvalidDataException("Можно добавить до 200 исключений.");
        Muted.Add(clean);
    }
    internal static LaunchFilter Read(string path)
    {
        if(!File.Exists(path))return new LaunchFilter();
        if(new FileInfo(path).Length>512*1024 || (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
            throw new InvalidDataException("Проверьте список исключений для оповещений.");
        string[] lines=File.ReadAllLines(path);
        int mode;
        if(lines.Length==0 || !Int32.TryParse(lines[0],out mode) || mode<0 || mode>3)
            throw new InvalidDataException("Не удалось прочитать режим оповещений.");
        var result=new LaunchFilter { Mode=mode };
        foreach(string name in lines.Skip(1))
        {
            // A device name is stored separately from executable exclusions.
            if(name.StartsWith("monitor=",StringComparison.Ordinal) && name.Length<=128 &&
                name.Skip(8).All(c=>!Char.IsControl(c)))
                result.Monitor=name.Substring(8);
            else if(name=="camera=0")result.Camera=false;
            else if(name=="microphone=0")result.Microphone=false;
            else result.Add(name);
        }
        return result;
    }
    internal void Save(string path)
    {
        string temp=path+"."+Guid.NewGuid().ToString("N")+".part";
        try
        {
            var settings=new List<string>{Mode.ToString(),"monitor="+Monitor};
            if(!Camera)settings.Add("camera=0");
            if(!Microphone)settings.Add("microphone=0");
            File.WriteAllLines(temp,settings.Concat(Muted));
            if(File.Exists(path))File.Replace(temp,path,null);else File.Move(temp,path);
        }
        finally { if(File.Exists(temp))File.Delete(temp); }
    }
}

partial class Tool
{
    readonly string filterFile=Path.Combine(Root,"history-alerts.txt");
    LaunchFilter noticeRules=new LaunchFilter();
    bool launchAlerts=true;
    MediaButton notices;

    void NoticeCaption()
    {
        notices.Enabled=true;
        notices.Highlighted=launchAlerts && recording;
        notices.Text=launchAlerts ? "Оповещения" : "Запуски · выкл";
    }
    void ConfigureLaunches()
    {
        string name=log.SelectedItem==null ? "" : log.SelectedItem.name;
        using(var form=new LaunchDialog(launchAlerts,noticeRules,name))
        {
            if(form.ShowDialog(this)!=DialogResult.OK)return;
            form.Options.Save(filterFile);
            noticeRules=form.Options;
            launchAlerts=form.EnabledAlerts;
            activity.DisplayName=noticeRules.Monitor;
            ResetNotices();
            activity.Dismiss();
            SaveOptions();
            NoticeCaption();
        }
    }

    void MuteLaunch(string name)
    {
        try
        {
            var updated=new LaunchFilter{Mode=noticeRules.Mode,Monitor=noticeRules.Monitor,
                Camera=noticeRules.Camera,Microphone=noticeRules.Microphone};
            updated.Muted.UnionWith(noticeRules.Muted);
            updated.Add(name);
            updated.Save(filterFile);
            noticeRules=updated;
            ResetNotices();
        }
        catch(Exception e){Warn(e.GetBaseException().Message);}
    }

    sealed class LaunchDialog : Orbit
    {
        readonly MediaCheck show=new MediaCheck("Показывать оповещения",239);
        readonly MediaCheck camera=new MediaCheck("Доступ к камере",238);
        readonly MediaCheck microphone=new MediaCheck("Доступ к микрофону",238);
        readonly MediaChoice mode=new MediaChoice("Оповещения",276,"Запуски и завершения","Только запуски","Только завершения",
            "Без подписи или недоверенная");
        readonly MediaChoice monitor=new MediaChoice("Монитор оповещений",380);
        readonly MediaChoice muted=new MediaChoice("Нет исключений",380);
        readonly TextBox edit=new TextBox { MaxLength=512,AccessibleName="Имя процесса" };
        readonly MediaButton remove;
        internal readonly LaunchFilter Options=new LaunchFilter();
        internal bool EnabledAlerts { get { return show.Checked; } }
        static Label Caption(string value,int height)
        {
            return new Label { Height=height,Dock=DockStyle.Top,TextAlign=ContentAlignment.MiddleLeft,
                UseMnemonic=false,ForeColor=MediaStyle.Sub,Text=value };
        }
        internal LaunchDialog(bool enabled,LaunchFilter prior,string name)
        {
            Text="Оповещения о процессах";
            Padding=new Padding(20,0,20,14);
            FormBorderStyle=FormBorderStyle.FixedToolWindow;
            ClientSize=new Size(597,427);
            Options.Muted.UnionWith(prior.Muted);
            show.Checked=enabled;
            mode.SelectedIndex=prior.Mode;
            mode.Enabled=show.Checked;
            camera.Checked=prior.Camera;microphone.Checked=prior.Microphone;
            camera.Enabled=microphone.Enabled=show.Checked;
            show.CheckedChanged+=delegate { mode.Enabled=camera.Enabled=microphone.Enabled=show.Checked; };
            var top=MediaStyle.Row();
            top.Controls.AddRange(new Control[]{show,mode});
            var devices=MediaStyle.Row();
            devices.Controls.AddRange(new Control[]{camera,microphone});
            var screens=Screen.AllScreens.OrderBy(screen=>screen.DeviceName,StringComparer.OrdinalIgnoreCase).ToArray();
            var deviceNames=new[]{""}.Concat(screens.Select(screen=>screen.DeviceName)).ToList();
            var displayNames=new[]{"Основной монитор"}.Concat(screens.Select(screen=>
                screen.DeviceName.TrimStart('\\','.').Replace("DISPLAY","Монитор ")+
                "  ·  "+screen.Bounds.Width+" × "+screen.Bounds.Height)).ToList();
            if(prior.Monitor.Length>0 && !deviceNames.Contains(prior.Monitor))
            {
                deviceNames.Add(prior.Monitor);
                displayNames.Add("Сохранённый монитор · отключён");
            }
            monitor.Set(displayNames,Math.Max(0,deviceNames.IndexOf(prior.Monitor)));
            var monitorRow=MediaStyle.Row();
            monitorRow.Controls.AddRange(new Control[]{Caption("Монитор",36),monitor});
            monitorRow.Controls[0].Dock=DockStyle.None;
            monitorRow.Controls[0].Width=137;
            var info=Caption("Исключения скрывают всплывающие сообщения для программ с таким именем. События остаются в истории. Подпись при запуске проверяется локально средствами Windows.",76);
            var prompt=Caption("Имя файла, например browser.exe",32);
            edit.Text=name;
            var input=MediaStyle.Row();
            input.Controls.AddRange(new Control[]{new MediaInput(edit) { Width=380 },new MediaButton("Добавить",137,Add)});
            var exceptions=MediaStyle.Row();
            remove=new MediaButton("Убрать",137,delegate {
                if(muted.SelectedIndex>=0)Options.Muted.Remove(muted.SelectedItem as string);
                RefreshList();
            });
            exceptions.Controls.AddRange(new Control[]{muted,remove});
            var footer=new FlowLayoutPanel { Dock=DockStyle.Bottom,Height=46,FlowDirection=FlowDirection.RightToLeft };
            var cancel=new MediaButton("Отмена",114,()=>DialogResult=DialogResult.Cancel);
            footer.Controls.AddRange(new Control[]{new MediaButton("Применить",147,delegate {
                Options.Mode=mode.SelectedIndex;
                Options.Camera=camera.Checked;Options.Microphone=microphone.Checked;
                Options.Monitor=deviceNames[Math.Max(0,monitor.SelectedIndex)];
                DialogResult=DialogResult.OK;
            },true),cancel});
            CancelButton=cancel;
            Controls.AddRange(new Control[]{exceptions,input,prompt,info,monitorRow,devices,top,footer});
            edit.KeyDown+=(s,e)=>{ if(e.KeyCode==Keys.Enter) { e.SuppressKeyPress=true;Add(); } };
            RefreshList();
        }
        void Add()
        {
            try
            {
                string name=ProcessTransitions.Clean(edit.Text);
                Options.Add(edit.Text);
                RefreshList();
                muted.SelectedIndex=muted.IndexOf(name);
                edit.Clear();
            }
            catch(Exception e) { Warn(e.Message); }
        }
        void RefreshList()
        {
            muted.Set(Options.Muted,0);
            remove.Enabled=muted.Enabled=muted.Count>0;
        }
    }
}
