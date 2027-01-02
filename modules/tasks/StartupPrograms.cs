using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

#if HISTORY_COMBINED
sealed partial class TasksWorkspace
#else
partial class Tool
#endif
{
    void ShowStartupPrograms()
    {
        using(var window=new StartupWindow())window.ShowDialog(WorkspaceOwner);
    }
#if HISTORY_COMBINED
    internal static Control StartupPage()
    {
        return new StartupWindow(true);
    }
#endif

    sealed class StartupWindow : Orbit
    {
        readonly Search filter=new Search("Имя, источник или команда",260);
        readonly Table<StartupPrograms.Entry> table=new Table<StartupPrograms.Entry>(
            "Автозагрузка",new[]{"Имя","Источник","Команда или файл"},new[]{25,27,48},
            row=>new[]{row.Name,row.Source,row.Command},(a,b)=>a.Name==b.Name && a.Source==b.Source);
        readonly Label status=new Label {Dock=DockStyle.Bottom,Height=34,ForeColor=MediaStyle.Sub,AutoEllipsis=true};
        readonly MediaButton refresh;
        StartupPrograms.Snapshot snapshot;
        bool busy;

        internal StartupWindow(bool embedded=false)
        {
            Text="sTools · Автозагрузка";
            ClientSize=new Size(810,490);
            MinimumSize=new Size(550,340);
            StartPosition=FormStartPosition.CenterParent;
            Padding=new Padding(16,3,16,12);
            refresh=new MediaButton("Обновить",103,RefreshItems);
            var settings=new MediaButton("Настройки Windows",164,delegate
            {
                try {Process.Start("ms-settings:startupapps");}
                catch(Exception e) {status.Text=e.Message;}
            });
            var actions=MediaStyle.Row();
            actions.Controls.AddRange(new Control[]{filter,refresh,settings});
            Controls.AddRange(new Control[]{table,status,actions});
            filter.Edit.TextChanged+=delegate{table.ToStart();Render();};
            if(embedded)
            {
                TopLevel=false;
                FormBorderStyle=FormBorderStyle.None;
                Dock=DockStyle.Fill;
                VisibleChanged+=delegate{if(Visible)RefreshItems();};
            }
            else Shown+=delegate{RefreshItems();};
        }

        async void RefreshItems()
        {
            if(busy)return;
            busy=true;
            refresh.Enabled=false;
            status.Text="Читаю записи автозагрузки…";
            try
            {
                var current=await Task.Run(()=>StartupPrograms.Read());
                if(IsDisposed)return;
                snapshot=current;
                Render();
            }
            catch(Exception e){if(!IsDisposed)status.Text=e.Message;}
            finally{busy=false;if(!IsDisposed)refresh.Enabled=true;}
        }

        void Render()
        {
            if(snapshot==null)return;
            var rows=snapshot.Entries.Where(row=>row.Matches(filter.Edit.Text.Trim())).ToArray();
            table.Replace(rows,"Записей автозагрузки нет");
            status.Text="Показано "+rows.Length+" из "+snapshot.Entries.Length+
                (snapshot.Unavailable>0?" · Недоступных источников "+snapshot.Unavailable:"");
        }
    }
}

static class StartupPrograms
{
    internal sealed class Entry
    {
        internal readonly string Name,Source,Command;
        internal Entry(string name,string source,string command){Name=name;Source=source;Command=command;}
        internal bool Matches(string query)
        {
            return Name.IndexOf(query,StringComparison.CurrentCultureIgnoreCase)>=0 ||
                Source.IndexOf(query,StringComparison.CurrentCultureIgnoreCase)>=0 ||
                Command.IndexOf(query,StringComparison.CurrentCultureIgnoreCase)>=0;
        }
    }

    internal sealed class Snapshot
    {
        internal Entry[] Entries;
        internal int Unavailable;
    }

    internal static Snapshot Read()
    {
        var entries=new List<Entry>();
        int unavailable=0;
        var views=Environment.Is64BitOperatingSystem?
            new[]{RegistryView.Registry64,RegistryView.Registry32}:new[]{RegistryView.Default};
        foreach(string category in new[]{"Run","RunOnce"})
        {
            unavailable+=ReadRegistry(entries,RegistryHive.CurrentUser,RegistryView.Default,category,"Пользователь");
            foreach(var view in views)
                unavailable+=ReadRegistry(entries,RegistryHive.LocalMachine,view,category,
                    view==RegistryView.Registry32?"Компьютер · 32 бит":"Компьютер");
        }
        unavailable+=ReadFolder(entries,Environment.GetFolderPath(Environment.SpecialFolder.Startup),"Папка пользователя");
        unavailable+=ReadFolder(entries,Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),"Общая папка");
        return new Snapshot{Entries=entries.OrderBy(e=>e.Name,StringComparer.CurrentCultureIgnoreCase).ThenBy(e=>e.Source).ToArray(),
            Unavailable=unavailable};
    }

    static int ReadRegistry(List<Entry> entries,RegistryHive hive,RegistryView view,string category,string title)
    {
        try
        {
            using(var baseKey=RegistryKey.OpenBaseKey(hive,view))
            using(var key=baseKey.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\"+category,false))
                if(key!=null)entries.AddRange(ReadValues(key,title+" · "+category));
            return 0;
        }
        catch(UnauthorizedAccessException){return 1;}
        catch(SecurityException){return 1;}
        catch(IOException){return 1;}
    }

    internal static IEnumerable<Entry> ReadValues(RegistryKey key,string source)
    {
        foreach(string name in key.GetValueNames())
        {
            var command=key.GetValue(name,null,RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            if(!String.IsNullOrWhiteSpace(command))yield return new Entry(name,source,command);
        }
    }

    static int ReadFolder(List<Entry> entries,string folder,string source)
    {
        try
        {
            if(!String.IsNullOrEmpty(folder))
                entries.AddRange(Files(folder,source));
            return 0;
        }
        catch(DirectoryNotFoundException){return 0;}
        catch(UnauthorizedAccessException){return 1;}
        catch(SecurityException){return 1;}
        catch(IOException){return 1;}
    }

    internal static IEnumerable<Entry> Files(string folder,string source)
    {
        return Directory.EnumerateFiles(folder).Where(path=>
            !Path.GetFileName(path).Equals("desktop.ini",StringComparison.OrdinalIgnoreCase))
            .Select(path=>new Entry(Path.GetFileName(path),source,path));
    }
}
