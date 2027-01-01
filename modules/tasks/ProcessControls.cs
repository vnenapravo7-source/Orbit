using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

#if HISTORY_COMBINED
sealed partial class TasksWorkspace
#else
partial class Tool
#endif
{
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern uint GetPriorityClass(IntPtr process);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool SetPriorityClass(IntPtr process,uint priority);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetProcessAffinityMask(IntPtr process,out UIntPtr processMask,out UIntPtr systemMask);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool SetProcessAffinityMask(IntPtr process,UIntPtr mask);
    [DllImport("kernel32.dll")] static extern ushort GetActiveProcessorGroupCount();
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool ProcessIdToSessionId(uint processId,out uint session);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool Thread32First(IntPtr snapshot,ref ThreadEntry entry);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool Thread32Next(IntPtr snapshot,ref ThreadEntry entry);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool K32EnumProcessModulesEx(IntPtr process,[Out] IntPtr[] modules,uint bytes,out uint needed,uint filter);
    [DllImport("kernel32.dll",SetLastError=true,CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern uint K32GetModuleFileNameExW(IntPtr process,IntPtr module,System.Text.StringBuilder path,int count);
    [DllImport("kernel32.dll")]
    static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")]
    static extern uint GetCurrentProcessId();

    [StructLayout(LayoutKind.Sequential)]
    struct ThreadEntry
    {
        public uint Size, Usage, Id, Owner;
        public int Priority, DeltaPriority;
        public uint Flags;
    }

    internal static string LoadedItems(int pid,long started,bool modules)
    {
        bool ownProcess=(uint)pid==GetCurrentProcessId();
        const uint inspectModules=0x0410; // PROCESS_QUERY_INFORMATION | PROCESS_VM_READ
        const uint queryProcess=0x1000; // PROCESS_QUERY_LIMITED_INFORMATION
        IntPtr process=ownProcess?GetCurrentProcess():OpenProcess(modules?inspectModules:queryProcess,false,pid);
        if(process==IntPtr.Zero)throw new Win32Exception();
        try
        {
            long birth,exit,kernel,user;
            if(started<=0 || !GetProcessTimes(process,out birth,out exit,out kernel,out user) || birth!=started || exit!=0)
                throw new InvalidOperationException("Этот экземпляр процесса завершился.");
            var items=modules?SnapshotModules(process):SnapshotThreads((uint)pid);
            if(!GetProcessTimes(process,out birth,out exit,out kernel,out user) || birth!=started || exit!=0)
                throw new InvalidOperationException("Этот экземпляр процесса завершился.");
            return items.Count==0?"Нет доступных сведений.":String.Join("\r\n",items);
        }
        finally {if(!ownProcess)CloseHandle(process);}
    }

    static List<string> SnapshotThreads(uint pid)
    {
        var rows=new List<string>();
        IntPtr snapshot=CreateToolhelp32Snapshot(4,0); // TH32CS_SNAPTHREAD
        if(snapshot==new IntPtr(-1))throw new Win32Exception();
        try
        {
            var entry=new ThreadEntry {Size=(uint)Marshal.SizeOf(typeof(ThreadEntry))};
            if(Thread32First(snapshot,ref entry))
                do {
                    if(entry.Owner==pid)rows.Add("TID "+entry.Id+"    Базовый приоритет "+entry.Priority);
                    entry.Size=(uint)Marshal.SizeOf(typeof(ThreadEntry));
                } while(rows.Count<2048 && Thread32Next(snapshot,ref entry));
        }
        finally {CloseHandle(snapshot);}
        return rows;
    }

    static List<string> SnapshotModules(IntPtr process)
    {
        var modules=new IntPtr[2048];
        uint used;
        if(!K32EnumProcessModulesEx(process,modules,(uint)(modules.Length*IntPtr.Size),out used,3))
        {
            int error=Marshal.GetLastWin32Error();
            throw new Win32Exception(error,"Windows не предоставила список модулей процесса · код "+error+".");
        }
        var rows=new List<string>();
        var path=new System.Text.StringBuilder(1024);
        int count=(int)Math.Min((uint)modules.Length,used/(uint)IntPtr.Size);
        for(int i=0;i<count;i++)
        {
            path.Length=0;
            uint length=K32GetModuleFileNameExW(process,modules[i],path,path.Capacity);
            if(length>0 && length<path.Capacity)rows.Add(path.ToString());
        }
        return rows;
    }

    void ProcessControls()
    {
        var row=Selected();
        if(!Actionable(row,false,ownPid) || row.id==ownPid || row.id<=4 || systemWindows.Contains(row.name))
            throw new InvalidOperationException("Выберите обычное приложение в текущем сеансе.");
        const uint access=0x1000|0x0200; // QUERY_LIMITED_INFORMATION | SET_INFORMATION
        IntPtr process=OpenProcess(access,false,row.id);
        if(process==IntPtr.Zero)throw new Win32Exception();
        try
        {
            VerifyControlTarget(process,row);
            uint original=GetPriorityClass(process);
            if(original==0)throw new Win32Exception();
            UIntPtr current=UIntPtr.Zero,available=UIntPtr.Zero;
            bool mask=GetActiveProcessorGroupCount()==1 &&
                GetProcessAffinityMask(process,out current,out available) && available.ToUInt64()!=0;
            using(var dialog=new ProcessControlDialog(row.name,row.id,original,current,available,mask))
            {
                if(dialog.ShowDialog(WorkspaceOwner)!=DialogResult.OK)return;
                VerifyControlTarget(process,row);
                if(GetPriorityClass(process)!=original)
                    throw new InvalidOperationException("Приоритет изменился. Откройте настройки снова.");
                bool affinityChanged=false;
                if(mask)
                {
                    UIntPtr latest,allowed;
                    if(!GetProcessAffinityMask(process,out latest,out allowed))throw new Win32Exception();
                    if(latest!=current || (dialog.Mask & ~allowed.ToUInt64())!=0)
                        throw new InvalidOperationException("Доступные процессоры изменились. Откройте настройки снова.");
                    if(dialog.Mask!=current.ToUInt64())
                    {
                        if(!SetProcessAffinityMask(process,new UIntPtr(dialog.Mask)))throw new Win32Exception();
                        affinityChanged=true;
                    }
                }
                if(dialog.Priority!=original && !SetPriorityClass(process,dialog.Priority))
                {
                    var error=new Win32Exception();
                    if(affinityChanged && !SetProcessAffinityMask(process,current))
                        throw new InvalidOperationException("Приоритет изменить не удалось. Маску ЦП Windows не восстановила.",error);
                    throw error;
                }
                status.Text="Применено для "+row.name+" · PID "+row.id;
            }
        }
        finally { CloseHandle(process); }
    }

    void VerifyControlTarget(IntPtr process,Row row)
    {
        long birth,exit,kernel,user;
        uint session;
        bool critical;
        if(!GetProcessTimes(process,out birth,out exit,out kernel,out user) || birth!=row.start || exit!=0 ||
           !ProcessIdToSessionId((uint)row.id,out session) || session!=ownSession ||
           !IsProcessCritical(process,out critical) || critical)
            throw new InvalidOperationException("Запущенный экземпляр изменился или защищён Windows.");
    }

    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool TerminateProcess(IntPtr process,uint exitCode);

    void TerminateSelected()
    {
        var row=Selected();
        if(!Actionable(row,true,ownPid) || LaunchRules.Reserved(row.name))
            throw new InvalidOperationException("Выберите обычное приложение с окном в текущем сеансе.");
        const uint access=0x1000|1; // QUERY_LIMITED_INFORMATION | TERMINATE
        IntPtr process=OpenProcess(access,false,row.id);
        if(process==IntPtr.Zero)throw new Win32Exception();
        try
        {
            VerifyControlTarget(process,row);
            if(!Ask("Завершить процесс","Завершить "+row.name+" (PID "+row.id+")? Несохранённые данные могут быть потеряны.","Завершить"))return;
            VerifyControlTarget(process,row);
            if(!TerminateProcess(process,1))throw new Win32Exception();
            status.Text="Отправлен запрос завершения · "+row.name+" · PID "+row.id;
            RefreshRows();
        }
        finally{CloseHandle(process);}
    }

    sealed class ProcessControlDialog : Orbit
    {
        static readonly uint[] priorities={0x40,0x4000,0x20,0x8000,0x80};
        readonly MediaChoice priority;
        readonly CheckedListBox cores;
        readonly int[] ids;
        readonly uint original;
        internal uint Priority {get{return priority.SelectedIndex<priorities.Length?priorities[priority.SelectedIndex]:original;}}
        internal ulong Mask {get{return cores.CheckedIndices.Cast<int>().Aggregate(0UL,(bits,index)=>bits | 1UL<<ids[index]);}}

        internal ProcessControlDialog(string name,int pid,uint currentPriority,UIntPtr current,UIntPtr available,bool offerMask)
        {
            original=currentPriority;
            Text="sTools · "+name+" · PID "+pid;
            ClientSize=new Size(465,offerMask?420:190);
            MinimumSize=new Size(450,offerMask?340:186);
            StartPosition=FormStartPosition.CenterParent;
            Padding=new Padding(16,3,16,14);
            priority=new MediaChoice("Приоритет процесса",228,"Низкий","Ниже обычного","Обычный","Выше обычного","Высокий");
            int selected=Array.IndexOf(priorities,currentPriority);
            if(selected<0)priority.Set(new[]{"Низкий","Ниже обычного","Обычный","Выше обычного","Высокий",
                "Текущий ("+currentPriority.ToString("X")+")"},5);
            else priority.SelectedIndex=selected;
            var top=MediaStyle.Row();
            top.Controls.Add(priority);
            ids=offerMask?Enumerable.Range(0,IntPtr.Size*8).Where(i=>(available.ToUInt64() & 1UL<<i)!=0).ToArray():new int[0];
            cores=new CheckedListBox {Dock=DockStyle.Fill,Visible=offerMask,CheckOnClick=true,MultiColumn=true,
                ColumnWidth=100,BorderStyle=BorderStyle.None,AccessibleName="Логические процессоры"};
            foreach(int id in ids)cores.Items.Add("ЦП "+id,(current.ToUInt64() & 1UL<<id)!=0);
            var actions=new FlowLayoutPanel {Dock=DockStyle.Bottom,Height=46,FlowDirection=FlowDirection.RightToLeft};
            var note=new Label {Dock=DockStyle.Bottom,Height=31,ForeColor=MediaStyle.Sub,
                Text=offerMask?"Настройки действуют до завершения процесса.":"Маска ЦП недоступна для этого процесса."};
            var save=new MediaButton("Применить",134,delegate {
                if(offerMask && Mask==0) {note.Text="Выберите хотя бы один логический процессор.";return;}
                DialogResult=DialogResult.OK;
            },true);
            var cancel=new MediaButton("Отмена",106,()=>DialogResult=DialogResult.Cancel);
            actions.Controls.AddRange(new Control[]{save,cancel});
            Controls.AddRange(new Control[]{cores,note,actions,top});
            CancelButton=cancel;
        }
    }
}
