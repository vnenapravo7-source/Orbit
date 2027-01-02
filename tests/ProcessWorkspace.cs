using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;

static class ProcessWorkspaceTests
{
    internal static void Check(bool success,string label)
    {
        if(!success)throw new Exception(label);
    }

    static void CheckSignature()
    {
        Check(WindowsTrust.Classify(0)==SignatureStatus.Trusted,"WinVerifyTrust success");
        Check(WindowsTrust.Classify(unchecked((int)0x800b0100))==SignatureStatus.Unsigned,"missing signature");
        Check(WindowsTrust.Classify(unchecked((int)0x80096010))==SignatureStatus.Untrusted,"bad digest");
        Check(WindowsTrust.Classify(unchecked((int)0x80070005))==SignatureStatus.Unknown,"access error is not unsigned");
        Check(!SignatureCache.LocalExecutable(@"\\server\share\demo.exe"),"deny network signature verification");

        string path=Path.Combine(Path.GetTempPath(),"sTools-signature-"+Guid.NewGuid().ToString("N")+".exe");
        try
        {
            long clock=0;
            int calls=0;
            var cache=new SignatureCache((file,handle)=>{
                Check(Path.GetFileName(file)==Path.GetFileName(path) && !handle.IsInvalid,"verify file handle and canonical path");
                calls++;
                return SignatureStatus.Trusted;
            },()=>clock);
            File.WriteAllBytes(path,new byte[]{1,2,3});
            Check(cache.Check(path)==SignatureStatus.Trusted && cache.Check(path)==SignatureStatus.Trusted && calls==1,
                "same file is cached");
            File.WriteAllBytes(path,new byte[]{4,5,6,7});
            Check(cache.Check(path)==SignatureStatus.Trusted && calls==2,"length change invalidates signature cache");
            clock=Stopwatch.Frequency*901L;
            Check(cache.Check(path)==SignatureStatus.Trusted && calls==3,"signature cache expires");
            File.Delete(path);
            Check(cache.Check(path)==SignatureStatus.Unknown && calls==3,"deleted file is never treated as signed");
        }
        finally { File.Delete(path); }
        var actual=new SignatureCache().Check(Application.ExecutablePath);
        Check(actual!=SignatureStatus.Trusted,"untrusted test assembly must not be reported as Microsoft signed");
        Console.WriteLine("Process signature outcomes and cache verified. Real unsigned fixture: "+actual);
    }

    static void CheckAlertFilter()
    {
        var filter=new LaunchFilter{Mode=3};
        Check(filter.Accept("Запуск","tool.exe") && !filter.Accept("Выход","tool.exe"),
            "signature filter only checks launches");
        Check(filter.AcceptSignature(SignatureStatus.Unsigned) && filter.AcceptSignature(SignatureStatus.Untrusted) &&
            !filter.AcceptSignature(SignatureStatus.Trusted) && !filter.AcceptSignature(SignatureStatus.Unknown),
            "unknown signature is distinct from unsigned or untrusted");
        filter.Add("tool.exe");
        Check(!filter.Accept("Запуск","TOOL.EXE"),"muted executable name suppresses later popups");
        string path=Path.GetTempFileName();
        try
        {
            File.WriteAllText(path,"1\r\neditor.exe\r\n");
            var old=LaunchFilter.Read(path);
            Check(old.Monitor=="" && old.Muted.Contains("editor"),"existing settings default to the primary display");
            filter.Monitor=@"\\.\DISPLAY2";
            filter.Save(path);
            var saved=LaunchFilter.Read(path);
            Check(saved.Monitor==filter.Monitor && saved.Mode==filter.Mode && saved.Muted.SetEquals(filter.Muted),
                "monitor preference survives save and restart");
        }
        finally { File.Delete(path); }

    }

    static void CheckStartupSources()
    {
        string key="Software\\sTools-Test-"+Guid.NewGuid().ToString("N");
        string folder=Path.Combine(Path.GetTempPath(),"sTools-startup-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            using(var registry=Microsoft.Win32.Registry.CurrentUser.CreateSubKey(key))
            {
                registry.SetValue("Demo","%TEMP%\\launch.exe",Microsoft.Win32.RegistryValueKind.ExpandString);
                registry.SetValue("Number",42);
                var record=StartupPrograms.ReadValues(registry,"Run").Single();
                Check(record.Command=="%TEMP%\\launch.exe" && record.Matches("demo") && !record.Matches("other"),
                    "startup registry values display original commands and can be searched");
            }
            File.WriteAllText(Path.Combine(folder,"desktop.ini"),"");
            File.WriteAllText(Path.Combine(folder,"Example.lnk"),"");
            Check(StartupPrograms.Files(folder,"Startup").Single().Name=="Example.lnk","startup folder ignores metadata");
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(key,false);
            Directory.Delete(folder,true);
        }
    }

    static void CheckWfpLayout()
    {
        Func<string,Type> find=name=>typeof(OutboundRule).GetNestedType(name,BindingFlags.NonPublic);
        Check(System.Runtime.InteropServices.Marshal.SizeOf(find("Session"))==72 &&
            System.Runtime.InteropServices.Marshal.SizeOf(find("SubLayer"))==72 &&
            System.Runtime.InteropServices.Marshal.SizeOf(find("Condition"))==40 &&
            System.Runtime.InteropServices.Marshal.SizeOf(find("Filter"))==200 &&
            System.Runtime.InteropServices.Marshal.OffsetOf(find("Filter"),"Context").ToInt32()==152,
            "Windows Filtering Platform marshaling matches native x64 layout");
        Console.WriteLine("Startup sources and x64 filtering layouts verified.");
    }

    static void CheckThermalHistory()
    {
        var readings=new[]{11d,22d,33d,1d,2d,48.5d,59.1d,62.2d};
        var member=new ResourcePoint.Member{Id=12,Start=15,Name="sample",Cpu=3};
        DateTime now=new DateTime(2026,1,1,0,0,0,DateTimeKind.Utc);
        var point=ResourcePoint.Parse(ResourcePoint.Encode(now,readings,new[]{member}));
        Check(point.Values[ResourcePoint.Temperature]==48.5 && point.Values[6]==59.1 &&
            point.Values[7]==62.2 && point.Processes().Single().Id==12,
            "thermal metadata preserves the process inventory");
        var old=ResourcePoint.Parse(ResourcePoint.Encode(now,readings.Take(5).ToArray(),new[]{member}));
        Check(old.Values[ResourcePoint.Temperature]==-1 && old.Processes().Single().Id==12,"older frames retain an unknown temperature");
        var series=new ResourceSeries(now.AddMinutes(-1),now.AddMinutes(1));
        series.Add(point);
        Check(series.Get(ResourcePoint.Temperature,ResourceSeries.Buckets/2)==point,"thermal history plots a sample");
    }

    [STAThread]
    public static void Main(string[] args)
    {
        if(args.Length==2 && args[0]=="--priority-peer")
        {
            using(var signal=System.Threading.EventWaitHandle.OpenExisting(args[1]))
            using(var ready=System.Threading.EventWaitHandle.OpenExisting(args[1]+".ready"))
            {
                ready.Set();
                signal.WaitOne(12000);
            }
            return;
        }
        Application.EnableVisualStyles();
        CheckSignature();
        CheckAlertFilter();
        CheckStartupSources();
        CheckWfpLayout();
        CheckThermalHistory();
        if(Array.IndexOf(args,"--ui")>=0)
        {
            Tool.ExerciseProcessWorkspace(Array.IndexOf(args,"--show")>=0);
            TasksWorkspace.ExerciseProcessPriority();
            TasksWorkspace.ExerciseServices();
        }
    }
}

sealed partial class TasksWorkspace
{
    internal void ExerciseTermination()
    {
        string name=@"Local\sTools-Terminate-"+Guid.NewGuid().ToString("N");
        using(var stop=new System.Threading.EventWaitHandle(false,System.Threading.EventResetMode.ManualReset,name))
        using(var ready=new System.Threading.EventWaitHandle(false,System.Threading.EventResetMode.ManualReset,name+".ready"))
        using(var child=Process.Start(new ProcessStartInfo(Application.ExecutablePath,"--priority-peer "+name){
            UseShellExecute=false,CreateNoWindow=true}))
        {
            try
            {
                ProcessWorkspaceTests.Check(ready.WaitOne(5000),"termination fixture started");
                IntPtr handle=OpenProcess(0x1001,false,child.Id);
                ProcessWorkspaceTests.Check(handle!=IntPtr.Zero,"open termination fixture by PID");
                try
                {
                    long started,exit,kernel,user;
                    ProcessWorkspaceTests.Check(GetProcessTimes(handle,out started,out exit,out kernel,out user) && exit==0,
                        "read the native creation time");
                    var row=new Row{id=child.Id,start=started-1};
                    bool rejected=false;
                    try { VerifyControlTarget(handle,row); }
                    catch(InvalidOperationException) { rejected=true; }
                    ProcessWorkspaceTests.Check(rejected && !child.HasExited,"reject a stale birth time without affecting the fixture");
                    bool critical;
                    try
                    {
                        ProcessWorkspaceTests.Check(IsProcessCritical(handle,out critical) && !critical,
                            "the fixture is not a critical process");
                    }
                    catch(EntryPointNotFoundException)
                    {
                        Console.WriteLine("Stale process rejection verified; IsProcessCritical is unavailable on this runtime.");
                        return;
                    }
                    row.start=started;
                    VerifyControlTarget(handle,row);
                    ProcessWorkspaceTests.Check(TerminateProcess(handle,1) && child.WaitForExit(3000) && child.ExitCode==1,
                        "terminate only the validated child process");
                    Console.WriteLine("Exact process identity and termination verified.");
                }
                finally {CloseHandle(handle);}
            }
            finally {stop.Set();if(!child.WaitForExit(3000))child.Kill();}
        }
    }

    internal static void ExerciseServices()
    {
        var services=ReadServices();
        ProcessWorkspaceTests.Check(services.Length>0 &&
            services.Select(row=>row.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()==services.Length,
            "read unique service identifiers from the service manager");
        ProcessWorkspaceTests.Check(services.Any(row=>row.State.HasValue),"read live service status");
        using(var form=new ServicesWindow())
            ProcessWorkspaceTests.Check(form.Controls.OfType<Table<ServiceRow>>().Single().AccessibleName=="Службы Windows",
                "services workspace exposes its inventory table");
        Console.WriteLine("Windows services inventory and dialog verified.");
    }

    internal static void ExerciseProcessPriority()
    {
        string name=@"Local\sTools-ProcessControls-"+Guid.NewGuid().ToString("N");
        using(var stop=new System.Threading.EventWaitHandle(false,System.Threading.EventResetMode.ManualReset,name))
        using(var ready=new System.Threading.EventWaitHandle(false,System.Threading.EventResetMode.ManualReset,name+".ready"))
        using(var child=Process.Start(new ProcessStartInfo(Application.ExecutablePath,"--priority-peer "+name){
            UseShellExecute=false,CreateNoWindow=true}))
        {
            try
            {
                ProcessWorkspaceTests.Check(ready.WaitOne(5000),"the fixture finished loading");
                long started=child.StartTime.ToFileTimeUtc();
                ProcessWorkspaceTests.Check(LoadedItems(child.Id,started,false).Contains("TID "),"read the fixture's live threads");
                using(var current=Process.GetCurrentProcess())
                    ProcessWorkspaceTests.Check(LoadedItems(current.Id,current.StartTime.ToFileTimeUtc(),true)
                        .IndexOf(Path.GetFileName(Application.ExecutablePath),StringComparison.OrdinalIgnoreCase)>=0,"read live module names");
                IntPtr handle=OpenProcess(0x1200,false,child.Id);
                ProcessWorkspaceTests.Check(handle!=IntPtr.Zero,"accessible independent test process");
                try
                {
                    uint original=GetPriorityClass(handle);
                    ProcessWorkspaceTests.Check(original!=0,"read child priority");
                    uint temporary=original==0x4000?0x20u:0x4000u;
                    ProcessWorkspaceTests.Check(SetPriorityClass(handle,temporary) && GetPriorityClass(handle)==temporary,
                        "change priority of the chosen run");
                    ProcessWorkspaceTests.Check(SetPriorityClass(handle,original),"restore fixture priority");
                    if(GetActiveProcessorGroupCount()==1)
                    {
                        UIntPtr current,allowed;
                        if(GetProcessAffinityMask(handle,out current,out allowed))
                        {
                            using(var form=new ProcessControlDialog("Приоритет и ЦП",child.Id,original,current,allowed,true))
                                ProcessWorkspaceTests.Check(form.Mask==current.ToUInt64() && form.Priority==original,
                                    "restore current processor selection in the dialog");
                        }
                    }
                }
                finally {CloseHandle(handle);}
            }
            finally {stop.Set();if(!child.WaitForExit(3000))child.Kill();}
        }
        Console.WriteLine("Process priority and affinity UI verified.");
    }
}

partial class Tool
{
    internal static void ExerciseProcessWorkspace(bool show)
    {
        string previous=Root;
        string folder=Path.Combine(Path.GetTempPath(),"sTools-workspace-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder,"history.off"),"");
        Root=folder;
        try
        {
            using(var app=new Tool())
            using(var current=Process.GetCurrentProcess())
            {
                app.StartModule();
                try
                {
                    long start=current.StartTime.ToFileTimeUtc();
                    ProcessWorkspaceTests.Check(app.historyPage.Visible && !app.tasksPage.Visible,"history opens first");
                    app.tasksTab.PerformClick();
                    ProcessWorkspaceTests.Check(app.ProcessesSelected && app.tasksPage.Visible && !app.historyPage.Visible,
                        "tab selects the embedded tasks view");
                    app.tasksPage.FocusProcess(current.Id,start);
                    var field=typeof(TasksWorkspace).GetField("owners",BindingFlags.Instance|BindingFlags.NonPublic);
                    var selection=(Dictionary<int,long>)field.GetValue(app.tasksPage);
                    ProcessWorkspaceTests.Check(selection.Count==1 && selection[current.Id]==start,"scope stores process birth time");

                    app.historyTab.PerformClick();
                    app.ReceiveProcess(current.Id,start);
                    ProcessWorkspaceTests.Check(!app.ProcessesSelected && app.filter==current.Id && app.filterStart==start,
                        "jump to exact process history");
                    app.Jump(new Item { pid=current.Id,start=start,kind="Запуск" });
                    ProcessWorkspaceTests.Check(app.ProcessesSelected && selection[current.Id]==start,
                        "jump back to the same live run");

                    var notice=new ActivityBanner.Notice("Запуск · browser · PID 2154",true,()=>{},SignatureStatus.Unsigned);
                    ProcessWorkspaceTests.Check(notice.Badge=="Без подписи","launch badge describes missing signature");
                    if(ActivityBanner.Allowed())
                    {
                        app.activity.OfferProcesses(new[]{notice});
                        ProcessWorkspaceTests.Check(app.activity.Visible && app.activity.AccessibleDescription.Contains("Без подписи"),
                            "notice advertises signature status to accessibility");
                    }
                    Console.WriteLine("Combined workspace switching, scope and notice verified.");
                    app.tasksPage.ExerciseTermination();
                    if(show)
                    {
                        using(var timer=new Timer { Interval=9000 })
                        {
                            timer.Tick+=delegate { Application.ExitThread(); };
                            timer.Start();
                            Application.Run();
                        }
                    }
                }
                finally { app.StopModule(); }
            }
        }
        finally
        {
            Root=previous;
            Directory.Delete(folder,true);
        }
    }
}
