using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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

    [STAThread]
    public static void Main(string[] args)
    {
        Application.EnableVisualStyles();
        CheckSignature();
        if(Array.IndexOf(args,"--ui")>=0)Tool.ExerciseProcessWorkspace(Array.IndexOf(args,"--show")>=0);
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
