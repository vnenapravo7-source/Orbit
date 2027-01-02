using System;
using System.ComponentModel;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Threading.Tasks;
using System.Windows.Forms;

#if HISTORY_COMBINED
sealed partial class TasksWorkspace
#else
partial class Tool
#endif
{
    void ShowServices()
    {
        using(var window=new ServicesWindow())window.ShowDialog(WorkspaceOwner);
    }
#if HISTORY_COMBINED
    internal static Control ServicesPage()
    {
        return new ServicesWindow(true);
    }
#endif

    sealed class ServiceRow
    {
        internal string Name, Title;
        internal ServiceControllerStatus? State;
        internal string Caption
        {
            get
            {
                switch(State)
                {
                    case ServiceControllerStatus.Running:return "Работает";
                    case ServiceControllerStatus.Stopped:return "Остановлена";
                    case ServiceControllerStatus.StartPending:return "Запускается";
                    case ServiceControllerStatus.StopPending:return "Останавливается";
                    case ServiceControllerStatus.Paused:return "На паузе";
                    case ServiceControllerStatus.PausePending:return "Приостанавливается";
                    case ServiceControllerStatus.ContinuePending:return "Возобновляется";
                    default:return "Нет доступа";
                }
            }
        }
        internal bool CanChange
        {
            get{return State==ServiceControllerStatus.Running || State==ServiceControllerStatus.Stopped;}
        }
    }

    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern IntPtr OpenSCManager(string machine,string database,uint access);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern IntPtr OpenService(IntPtr manager,string name,uint access);
    [DllImport("advapi32.dll",SetLastError=true)]
    static extern bool ControlService(IntPtr service,uint control,out ServiceStatus status);
    [DllImport("advapi32.dll")]
    static extern bool CloseServiceHandle(IntPtr handle);
    [StructLayout(LayoutKind.Sequential)]
    struct ServiceStatus
    {
        internal uint Type, State, Accepted, Error, SpecificError, CheckPoint, WaitHint;
    }

    static ServiceRow[] ReadServices()
    {
        var all=ServiceController.GetServices();
        try
        {
            return all.Select(service=>{
                var row=new ServiceRow{Name=service.ServiceName,Title=service.DisplayName};
                try{row.State=service.Status;}
                catch(InvalidOperationException e)
                {
                    if(!(e.InnerException is Win32Exception))throw;
                }
                return row;
            }).OrderBy(row=>row.Title,StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
        finally{foreach(var service in all)service.Dispose();}
    }

    static void ChangeService(ServiceRow row)
    {
        using(var service=new ServiceController(row.Name))
        {
            if(!row.CanChange || service.Status!=row.State)
                throw new InvalidOperationException("Состояние службы изменилось. Обновите список.");
            if(row.State==ServiceControllerStatus.Stopped)
            {
                service.Start();
                return;
            }
        }
        const uint connect=1,stopAccess=0x20,stopControl=1;
        IntPtr manager=OpenSCManager(null,null,connect);
        if(manager==IntPtr.Zero)throw new Win32Exception();
        try
        {
            IntPtr service=OpenService(manager,row.Name,stopAccess);
            if(service==IntPtr.Zero)throw new Win32Exception();
            try
            {
                // SCM refuses to stop the selected service if another running
                // service depends on it. Do not stop dependent services.
                ServiceStatus status;
                if(!ControlService(service,stopControl,out status))throw new Win32Exception();
            }
            finally{CloseServiceHandle(service);}
        }
        finally{CloseServiceHandle(manager);}
    }

    sealed class ServicesWindow : Orbit
    {
        readonly Search filter=new Search("Имя или описание службы",260);
        readonly Table<ServiceRow> table=new Table<ServiceRow>("Службы Windows",new[]{"Название","Имя службы","Состояние"},
            new[]{47,31,22},row=>new[]{row.Title,row.Name,row.Caption},(a,b)=>a.Name==b.Name);
        readonly Label status=new Label {Dock=DockStyle.Bottom,Height=34,ForeColor=MediaStyle.Sub,AutoEllipsis=true};
        readonly MediaButton change,refresh;
        ServiceRow[] rows=new ServiceRow[0];
        bool busy;

        internal ServicesWindow(bool embedded=false)
        {
            Text="sTools · Службы Windows";
            ClientSize=new Size(780,510);
            MinimumSize=new Size(560,350);
            StartPosition=FormStartPosition.CenterParent;
            Padding=new Padding(16,3,16,12);
            refresh=new MediaButton("Обновить",103,()=>RefreshServices(null));
            change=new MediaButton("Запустить",115,ChangeSelected);
            var actions=MediaStyle.Row();
            actions.Controls.AddRange(new Control[]{filter,refresh,change});
            Controls.AddRange(new Control[]{table,status,actions});
            filter.Edit.TextChanged+=delegate{table.ToStart();Render();};
            table.Changed=UpdateActions;
            table.Tint=(row,column)=>column==2 && row.State==ServiceControllerStatus.Running?MediaStyle.Accent:Ink;
            UpdateActions();
            if(embedded)
            {
                TopLevel=false;
                FormBorderStyle=FormBorderStyle.None;
                Dock=DockStyle.Fill;
                VisibleChanged+=delegate{if(Visible)RefreshServices(null);};
            }
            else Shown+=delegate{RefreshServices(null);};
        }

        void ChangeSelected()
        {
            var row=table.SelectedItem;
            if(busy || row==null || !row.CanChange)return;
            if(row.State==ServiceControllerStatus.Running &&
                MessageBox.Show(this,"Остановить службу «"+row.Title+"»?","Службы Windows",
                    MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            RefreshServices(row);
        }
        async void RefreshServices(ServiceRow target)
        {
            if(busy)return;
            busy=true;
            UpdateActions();
            try
            {
                rows=await Task.Run(()=>{
                    if(target!=null)ChangeService(target);
                    return ReadServices();
                });
                if(!IsDisposed)
                    MediaStyle.Status(status,target==null?"Служб · "+rows.Length:"Запрос принят · "+target.Title);
            }
            catch(Exception e)
            {
                if(!IsDisposed)MediaStyle.Status(status,e.GetBaseException().Message);
            }
            finally
            {
                busy=false;
                if(!IsDisposed)Render();
            }
        }
        void Render()
        {
            string query=filter.Edit.Text.Trim();
            table.Replace(rows.Where(r=>r.Name.IndexOf(query,StringComparison.OrdinalIgnoreCase)>=0 ||
                r.Title.IndexOf(query,StringComparison.CurrentCultureIgnoreCase)>=0),"Службы не найдены");
        }
        void UpdateActions()
        {
            var row=table.SelectedItem;
            refresh.Enabled=!busy;
            change.Enabled=!busy && row!=null && row.CanChange;
            change.Text=row!=null && row.State==ServiceControllerStatus.Running?"Остановить":"Запустить";
        }
    }
}
