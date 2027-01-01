using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

#if HISTORY_COMBINED
sealed partial class TasksWorkspace
#else
partial class Tool
#endif
{
    readonly List<OutboundRule> outbound=new List<OutboundRule>();
    sealed class NetworkWindow : Orbit {}

    void ShowOutbound()
    {
        using(var dialog=new NetworkWindow())
        {
            dialog.Text="sTools · Исходящие подключения";
            dialog.ClientSize=new System.Drawing.Size(560,272);
            dialog.StartPosition=FormStartPosition.CenterParent;
            dialog.Padding=new Padding(12);
            var active=new ListBox {Dock=DockStyle.Fill,AccessibleName="Временные сетевые ограничения"};
            var note=new Label {Dock=DockStyle.Bottom,Height=37,AutoEllipsis=true,
                Text="Ограничение действует 15 минут. Изменение требует администратора Windows."};
            var actions=MediaStyle.Row();
            var add=new MediaButton("Ограничить выбранный процесс",254,delegate{});
            var remove=new MediaButton("Снять",95,delegate{});
            actions.Controls.AddRange(new Control[]{add,remove});
            dialog.Controls.AddRange(new Control[]{active,note,actions});
            Action refresh=delegate
            {
                PruneOutbound();
                var previouslySelected=active.SelectedItem;
                active.Items.Clear();
                active.Items.AddRange(outbound.Cast<object>().ToArray());
                active.SelectedItem=previouslySelected;
                if(active.SelectedIndex<0 && active.Items.Count>0)active.SelectedIndex=0;
                remove.Enabled=active.Items.Count>0;
            };
            add.Click+=delegate
            {
                try
                {
                    PruneOutbound();
                    var row=Selected();
                    if(!Actionable(row,false,ownPid) || row.id==ownPid || row.id<=4 || LaunchRules.Reserved(row.name))
                        throw new InvalidOperationException("Выберите личное приложение в списке процессов.");
                    var path=ApplicationPath(row);
                    if(!LaunchRules.ValidPath(path) || LaunchRules.Reserved(Path.GetFileNameWithoutExtension(path)))
                        throw new InvalidOperationException("Поддерживаются личные EXE из папок пользователя.");
                    if(outbound.Count>=8 || outbound.Any(rule=>String.Equals(rule.Path,path,StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException("Для этого приложения уже есть правило или достигнут предел списка.");
                    if(!Ask("Ограничить сеть","Заблокировать исходящие соединения этого EXE на 15 минут?\r\n\r\n"+path,"Ограничить"))return;
                    IntPtr process=OpenProcess(0x1000,false,row.id);
                    if(process==IntPtr.Zero)throw new Win32Exception();
                    try
                    {
                        VerifyControlTarget(process,row);
                        if(!String.Equals(ApplicationPath(row),path,StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("Путь к приложению изменился.");
                        using(LaunchRules.OpenNetworkTarget(path))
                            outbound.Add(new OutboundRule(path,TimeSpan.FromMinutes(15)));
                    }
                    finally{CloseHandle(process);}
                    note.Text="Ограничение добавлено для IPv4 и IPv6.";
                    refresh();
                }
                catch(Exception e){note.Text=e.Message;}
            };
            remove.Click+=delegate
            {
                var rule=active.SelectedItem as OutboundRule;
                if(rule==null)return;
                rule.Dispose();
                outbound.Remove(rule);
                note.Text="Ограничение снято.";
                refresh();
            };
            refresh();
            using(var timer=new System.Windows.Forms.Timer {Interval=1000})
            {
                timer.Tick+=delegate{if(outbound.Any(rule=>rule.Expired))refresh();};
                timer.Start();
                dialog.ShowDialog(WorkspaceOwner);
            }
        }
    }

    void PruneOutbound()
    {
        foreach(var rule in outbound.Where(rule=>rule.Expired).ToArray())
        {
            rule.Dispose();
            outbound.Remove(rule);
        }
    }

    void ClearOutbound()
    {
        foreach(var rule in outbound)rule.Dispose();
        outbound.Clear();
    }
}

sealed class OutboundRule : IDisposable
{
    const string Api="fwpuclnt.dll";
    static readonly Guid AppId=new Guid("d78e1e87-8644-4ea5-9437-d809ecefc971");
    static readonly Guid[] ConnectLayers={
        new Guid("c38d57d1-05a7-4c33-904f-7fbceee60e82"),
        new Guid("4a72393b-319f-44bc-84c3-ba54dcb3b6b4")
    };
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct Display {internal string Name,Description;}
    [StructLayout(LayoutKind.Sequential)]
    struct Session
    {
        internal Guid Key;
        internal Display Display;
        internal uint Flags,TransactionTimeout,Pid;
        internal IntPtr Sid,Username;
        internal int KernelMode;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Blob {internal uint Size;internal IntPtr Data;}
    [StructLayout(LayoutKind.Sequential)]
    struct Value {internal uint Type;internal IntPtr Data;}
    [StructLayout(LayoutKind.Sequential)]
    struct SubLayer
    {
        internal Guid Key;
        internal Display Display;
        internal ushort Flags;
        internal IntPtr Provider;
        internal Blob ProviderData;
        internal ushort Weight;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Condition {internal Guid Field;internal uint Match;internal Value Value;}
    [StructLayout(LayoutKind.Sequential)]
    struct ActionType {internal uint Type;internal Guid Key;}
    [StructLayout(LayoutKind.Explicit,Size=16)]
    struct FilterContext
    {
        [FieldOffset(0)] internal ulong Raw;
        [FieldOffset(0)] internal Guid Key;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Filter
    {
        internal Guid Key;
        internal Display Display;
        internal uint Flags;
        internal IntPtr Provider;
        internal Blob ProviderData;
        internal Guid Layer,SubLayer;
        internal Value Weight;
        internal uint Count;
        internal IntPtr Condition;
        internal ActionType Action;
        uint alignment;
        internal FilterContext Context;
        internal IntPtr Reserved;
        internal ulong Id;
        internal Value EffectiveWeight;
    }

    sealed class Engine : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Engine():base(true){}
        protected override bool ReleaseHandle()
        {
            uint result=FwpmEngineClose0(handle);
            if(result!=0)System.Diagnostics.Trace.TraceWarning("WFP · 0x"+result.ToString("X8"));
            return result==0;
        }
    }

    [DllImport(Api,CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern uint FwpmEngineOpen0(string server,uint auth,IntPtr identity,ref Session session,out Engine engine);
    [DllImport(Api)] static extern uint FwpmEngineClose0(IntPtr engine);
    [DllImport(Api)] static extern uint FwpmTransactionBegin0(Engine engine,uint flags);
    [DllImport(Api)] static extern uint FwpmTransactionCommit0(Engine engine);
    [DllImport(Api)] static extern uint FwpmSubLayerAdd0(Engine engine,ref SubLayer layer,IntPtr security);
    [DllImport(Api)] static extern uint FwpmFilterAdd0(Engine engine,ref Filter filter,IntPtr security,IntPtr id);
    [DllImport(Api,CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern uint FwpmGetAppIdFromFileName0(string path,out IntPtr blob);
    [DllImport(Api)] static extern void FwpmFreeMemory0(ref IntPtr buffer);

    readonly Engine handle;
    readonly System.Threading.Timer expiry;
    readonly DateTime end;
    internal readonly string Path;
    internal bool Expired {get{return handle.IsClosed;}}

    internal OutboundRule(string path,TimeSpan duration)
    {
        Path=path;
        end=DateTime.Now.Add(duration);
        handle=Open(path);
        try { expiry=new System.Threading.Timer(_=>handle.Dispose(),null,duration,Timeout.InfiniteTimeSpan); }
        catch { handle.Dispose();throw; }
    }

    static Engine Open(string path)
    {
        var title=new Display{Name="sTools · Временное ограничение сети"};
        // Dynamic sessions release all their filters on close, including
        // process termination. No persistent firewall policy is modified.
        var session=new Session{Key=Guid.NewGuid(),Display=title,Flags=1,TransactionTimeout=2000};
        Engine engine;
        Check(FwpmEngineOpen0(null,10,IntPtr.Zero,ref session,out engine));
        IntPtr app=IntPtr.Zero,buffer=IntPtr.Zero;
        try
        {
            Check(FwpmGetAppIdFromFileName0(path,out app));
            var condition=new Condition{Field=AppId,Value=new Value{Type=12,Data=app}};
            buffer=Marshal.AllocHGlobal(Marshal.SizeOf(typeof(Condition)));
            Marshal.StructureToPtr(condition,buffer,false);
            var subLayer=new SubLayer{Key=Guid.NewGuid(),Display=title,Weight=0x100};
            Check(FwpmTransactionBegin0(engine,0));
            Check(FwpmSubLayerAdd0(engine,ref subLayer,IntPtr.Zero));
            foreach(Guid layer in ConnectLayers)
            {
                var filter=new Filter{Key=Guid.NewGuid(),Display=title,Layer=layer,SubLayer=subLayer.Key,
                    Count=1,Condition=buffer,Action=new ActionType{Type=4097}};
                Check(FwpmFilterAdd0(engine,ref filter,IntPtr.Zero,IntPtr.Zero));
            }
            Check(FwpmTransactionCommit0(engine));
            return engine;
        }
        catch {engine.Dispose();throw;}
        finally
        {
            if(buffer!=IntPtr.Zero)Marshal.FreeHGlobal(buffer);
            if(app!=IntPtr.Zero)FwpmFreeMemory0(ref app);
        }
    }

    static void Check(uint result)
    {
        if(result==0)return;
        if(result==5 || result==0x80070005)
            throw new UnauthorizedAccessException("Windows требует запустить sTools от имени администратора.");
        throw new Win32Exception(unchecked((int)result),"Windows Filtering Platform · код 0x"+result.ToString("X8"));
    }

    public override string ToString(){return System.IO.Path.GetFileName(Path)+" · до "+end.ToString("HH:mm:ss");}
    public void Dispose(){expiry.Dispose();handle.Dispose();}
}
