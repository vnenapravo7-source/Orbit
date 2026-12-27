using System;
using System.IO;
using System.Reflection;
using System.Collections.Generic;
using System.Security.AccessControl;
using System.Security.Principal;

// Exercise the real compiled modules without starting a UI, changing any file
// permissions or launching third-party programs.
static class MonitoringTests
{
    const BindingFlags Methods=BindingFlags.Static|BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
    static int checks;
    static void Check(bool ok,string context)
    {
        if(!ok)throw new Exception(context);
        checks++;
    }
    static object Call(Type t,string name,object target,params object[] args)
    {
        MethodInfo method=t.GetMethod(name,Methods);
        if(method==null)throw new MissingMethodException(t.Name,name);
        return method.Invoke(target,args);
    }
    static object Make(Type t,params object[] args)
    {
        return Activator.CreateInstance(t,BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic,null,args,null);
    }
    static void Rules(Assembly tasks)
    {
        var t=tasks.GetType("LaunchRules",true);
        foreach(string value in new[]{"sTools","Argus","Windows Explorer","Microsoft Corp","Defender","Антивирус","FanControl"})
            Check((bool)Call(t,"Reserved",null,value),"excluded product "+value);
        Check(!(bool)Call(t,"Reserved",null,"Puzzle maker"),"ordinary product");
        foreach(string path in new[]{@"C:\Windows\calc.exe",@"\\files\games\foo.exe",@"C:\Program Files\Foo.exe",
            @"..\new.exe","bad.txt","","C:"})
            Check(!(bool)Call(t,"ValidPath",null,path),"rejected path "+path);
        string home=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string sample=Path.Combine(home,"Downloads","a.exe");
        Check(!(bool)Call(t,"ValidPath",null,sample+":test.exe"),"reject alternate data stream");
        Check(!(bool)Call(t,"ValidPath",null,Path.Combine(home,"Downloads","..","x.exe")),"reject parent traversal");
        var user=new SecurityIdentifier("S-1-5-21-111-222-333-1001");
        var other=new SecurityIdentifier("S-1-5-21-333-222-111-1002");
        var acl=new FileSecurity();
        acl.SetOwner(user);
        acl.AddAccessRule(new FileSystemAccessRule(user,FileSystemRights.FullControl,AccessControlType.Allow));
        acl.AddAccessRule(new FileSystemAccessRule(other,FileSystemRights.Read,AccessControlType.Allow));
        string before=acl.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        string[] plan=(string[])Call(t,"Plan",null,acl,user);
        Check(plan.Length==2 && plan[0]!=plan[1],"distinct DACL fingerprints");
        Check(acl.GetSecurityDescriptorSddlForm(AccessControlSections.Access)==before,"unchanged DACL after planning");
        var denial=(FileSystemAccessRule)Call(t,"Denial",null,user);
        Check(denial.AccessControlType==AccessControlType.Deny && denial.FileSystemRights==FileSystemRights.ExecuteFile &&
            denial.InheritanceFlags==InheritanceFlags.None && denial.IdentityReference.Equals(user),"only deny own execute right");
        acl.AddAccessRule(new FileSystemAccessRule(user,FileSystemRights.Modify,AccessControlType.Deny));
        bool rejected=false;
        try { Call(t,"Plan",null,acl,user); }
        catch(TargetInvocationException e) { rejected=e.InnerException is InvalidOperationException; }
        Check(rejected,"preexisting denial must not be changed");
    }
    static void Bridge(Assembly tasks,Assembly history)
    {
        Type t=tasks.GetType("ProcessLink",true),h=history.GetType("ProcessLink",true);
        string name=Guid.NewGuid().ToString("N");
        int hub=123;
        using(var send=(IDisposable)Make(t,hub,"tasks"+name))
        using(var receive=(IDisposable)Make(h,hub,"history"+name))
        {
            long start=DateTime.UtcNow.AddSeconds(-10).ToFileTimeUtc();
            Check(!(bool)Call(t,"Notify",send,"history"+name,0,start),"reject PID zero");
            Check(!(bool)Call(t,"Notify",send,"history"+name,22,0L),"reject unknown creation time");
            Check(!(bool)Call(t,"Notify",send,"other"+name,22,start),"inactive history");
            Check((bool)Call(t,"Notify",send,"history"+name,22,start),"active history");
            object[] answer={0,0L};
            Check((bool)Call(h,"Read",receive,answer) && (int)answer[0]==22 && (long)answer[1]==start,"PID and creation time");
            Check(!(bool)Call(h,"Read",receive,answer),"no repeated signal");
            Check((bool)Call(h,"Notify",receive,"tasks"+name,23,start) && (bool)Call(t,"Read",send,answer) &&
                (int)answer[0]==23,"reverse selection");
        }
    }
    static void Processes(Assembly tasks)
    {
        var t=tasks.GetType("Tool",true);
        var gpu=new Dictionary<int,double>();
        Call(t,"AddEngine",null,gpu,"pid_40_3D",56.0);
        Call(t,"AddEngine",null,gpu,"pid_40_Copy",32.0);
        Call(t,"AddEngine",null,gpu,"pid_23_copy",Double.NaN);
        Call(t,"AddEngine",null,gpu,"_Total",99.0);
        Check(gpu.Count==1 && gpu[40]==56.0,"GPU per process");
        Check((string)Call(t,"Endpoint",null,new byte[]{127,0,0,1,1,187,0,0},0,false)=="127.0.0.1:443","IPv4");
        var address=new byte[24];
        address[15]=1; address[20]=31; address[21]=144;
        Check((string)Call(t,"Endpoint",null,address,0,true)=="[::1]:8080","IPv6");
        var table=tasks.GetType("MonitorWorkspace+Table`1",true).MakeGenericType(typeof(string));
        Check((string)Call(table,"CsvField",null,"a\"b")=="\"a\"\"b\"","CSV quote escaping");
        Check(((string)Call(table,"CsvField",null,"\t=2+2")).StartsWith("\"'"),"CSV formula neutralisation");
        Check((double)Call(t,"Rate",null,100UL,2097252UL,2d)==1,"bytes to MiB/s");
        Check((double)Call(t,"Rate",null,90UL,80UL,2d)<0 && (double)Call(t,"Rate",null,0UL,90UL,0d)<0,
            "unknown throughput on counter reset or missing interval");
        var type=tasks.GetType("Tool+Row",true);
        object row=Make(type),previous=Make(type);
        Func<object,string,object> get=(target,key)=>type.GetField(key,Methods).GetValue(target);
        Action<object,string,object> set=(target,key,value)=>type.GetField(key,Methods).SetValue(target,value);
        foreach(var entry in new[]{previous,row})
        {
            set(entry,"id",291);
            set(entry,"start",5000L);
            set(entry,"elapsed",1000d);
        }
        set(row,"start",6000L);
        set(row,"elapsed",5000d);
        Call(t,"Delta",null,row,previous,2d,4);
        Check((double)get(row,"cpu")<0 && !(bool)Call(t,"Same",null,row,previous),"do not mix reused PIDs");
        set(row,"start",5000L);
        Call(t,"Delta",null,row,previous,300d,4);
        Check((double)get(row,"cpu")<0,"do not join samples over a long pause");
        Call(t,"Delta",null,row,previous,2d,4);
        Check((double)get(row,"cpu")==50,"CPU percent normalised to all processors");
        Check((bool)Call(t,"Include",null,3,row) && !(bool)Call(t,"Include",null,1,row) &&
            !(bool)Call(t,"Include",null,2,row) && !(bool)Call(t,"Include",null,4,row) &&
            !(bool)Call(t,"Include",null,5,row),"quick filters on unloaded rows");
        set(row,"window",true);
        set(row,"endpoints","TCP 127.0.0.1:8080");
        set(row,"gpu",1d);
        set(row,"read",.001d);
        set(row,"write",.002d);
        for(int mode=0;mode<=5;mode++)Check((bool)Call(t,"Include",null,mode,row),"process filter "+mode);
        DateTime first=DateTime.UtcNow;
        Call(t,"Remember",null,row,previous,first);
        for(int i=1;i<=200;i++)Call(t,"Remember",null,row,row,first.AddSeconds(i*2));
        var samples=(System.Collections.ICollection)get(row,"samples");
        Check(samples.Count==61,"two-minute process graph is bounded");
        Call(t,"Remember",null,row,row,first.AddSeconds(750));
        Check(samples.Count==1,"discard stale graph after pause");
        set(previous,"start",7500L);
        Call(t,"Remember",null,previous,row,first.AddSeconds(752));
        Check(!Object.ReferenceEquals(get(previous,"samples"),samples),"new use of PID has its own graph");
    }
    static void Timeline(Assembly history)
    {
        Type t=history.GetType("Tool",true);
        DateTime first=DateTime.UtcNow.AddHours(-2),end=first.AddMinutes(15);
        Check((int)Call(t,"Bin",null,end,first,end)==143,"last time bin");
        Check((int)Call(t,"Bin",null,first,first,end)==0,"first time bin");
        Check((int)Call(t,"Bin",null,first.AddSeconds(450),first,end)==72,"middle bin");
        Check((int)Call(t,"Bin",null,end.AddTicks(1),first,end)==-1,"reject outside range");
        string row="20260126171538\tПик\t23\t456\tPhotoApp\t6.2\t85";
        var sample=Call(t,"Parse",null,row);
        Check(sample!=null && (bool)Call(t,"Matches",null,sample,"photo") && (bool)Call(t,"Matches",null,sample,"23"),
            "history search");
        Check(sample.ToString().Contains("85 МБ") && !Call(t,"Parse",null,row.Replace("85","0")).ToString().Contains(" МБ"),
            "unknown RAM is consistent in the summary and the table");
        foreach(string malformed in new[]{"",row.Replace("Пик","x"),row.Replace("6.2","NaN"),row+"\textra",row.Replace("85","-1")})
            Check(Call(t,"Parse",null,malformed)==null,"malformed history");
        foreach(string value in new[]{"Камера +","Камера −","Микрофон +","Микрофон −"})
        {
            var source=Call(t,"Parse",null,row.Replace("Пик",value).Replace("6.2","0"));
            string expected=value.Split(' ')[0];
            Check(source!=null && (bool)Call(t,"OfKind",null,source,expected) &&
                (bool)Call(t,"OfKind",null,source,"Активность") && !(bool)Call(t,"OfKind",null,source,"Пик"),"session filters "+value);
        }
        Check(!(bool)Call(t,"OfKind",null,sample,"Активность"),"launch filter removes periodic readings");
        var slice=Call(t,"Parse",null,row.Replace("Пик","Срез"));
        Check(slice.ToString().Contains("CPU") && !(bool)Call(t,"OfKind",null,slice,"Активность"),"selected PID samples");
        Check(Call(t,"Parse",null,row.Replace("PhotoApp","Poison\rName"))==null &&
            Call(t,"Parse",null,row+"\tWMI")==null,"reject multiline or forged peak");
        var sourceType=history.GetType("ProcessTransitions",true);
        var inbox=Make(sourceType);
        Func<int,string,bool> noMatches=(pid,name)=>false;
        Func<DateTime,Func<int,string,bool>,List<string>> drain=(now,seen)=>
            (List<string>)Call(sourceType,"Drain",inbox,now,seen);
        Action<int,string,bool,int> post=(pid,name,launch,ms)=>Call(sourceType,"Post",inbox,end.AddMilliseconds(ms),pid,name,launch);
        post(513,"Encoder.exe",true,-300);
        post(513,"Encoder.exe",false,-100);
        post(501,"PhotoApp.exe",false,-25);
        post(501,"PhotoApp.exe",true,-200);
        post(0,"No.exe",true,-123);
        post(5011,"Other.exe",true,-300);
        post(5011,"Other.exe",false,-100);
        var events=drain(end,(pid,name)=>pid==5011);
        Check(events.Count==4 && events[0].Contains("Запуск\t513") && events[1].Contains("Выход\t513") &&
            events[2].Contains("Запуск\t501") && events[3].Contains("Выход\t501"),"short processes and reverse callback order");
        foreach(string line in events)
        {
            var item=Call(t,"Parse",null,line);
            Check(item!=null && !(bool)item.GetType().GetProperty("CanOpen",Methods).GetValue(item,null),
                "WMI timestamps cannot target a current process");
        }
        Check(drain(end,noMatches).Count==0,"process events not replayed");
        post(514,"TooOld.exe",true,-40000);
        post(514,"TooOld.exe",false,-39000);
        post(515,"One.exe",true,-1000);
        post(515,"Two.exe",false,-100);
        Check(drain(end,noMatches).Count==0,"stale notification and reused PID");
        post(516,"one\tpart\nname.exe",true,-300);
        Check(drain(end,noMatches).Count==0,"pending short process starts");
        post(516,"one\tpart\nname.exe",false,100);
        events=drain(end.AddSeconds(3),noMatches);
        Check(events.Count==2 && events[0].Contains("one part name") && Call(t,"Parse",null,events[0])!=null,"event name sanitization");
        post(517,"Normal.exe",true,-500);
        drain(end,noMatches);
        post(517,"Normal.exe",false,200);
        Check(drain(end.AddSeconds(3),(pid,name)=>pid==517).Count==0,"long process recorded by the normal snapshots");
    }
    static void Curves(Assembly cooling)
    {
        var t=cooling.GetType("FanPreview",true);
        for(int p=0;p<4;p++)
        {
            int previous=0;
            for(int temp=-50;temp<=150;temp++)
            {
                int level=(int)Call(t,"Curve",null,p,(double)temp);
                Check(level>=previous && level>=20 && level<=100 && (temp<90 || level==100),"fan curve");
                previous=level;
            }
        }
        var preview=Make(t);
        Func<double,long,int> step=(temperature,time)=>(int)Call(t,"Step",preview,1,temperature,time);
        Check(step(65,0)==60 && step(63,18000)==60,"hysteresis");
        Check(step(40,20000)==60 && step(40,34999)==60 && step(40,35000)==35,"delay");
        Check(step(90,35001)==100,"immediate response at high temperatures");
        var settings=cooling.GetType("Tool+Settings",true);
        var cfg=Make(settings);
        Call(settings,"Validate",cfg);
        settings.GetField("Low").SetValue(cfg,99);
        bool failed=false;
        try { Call(settings,"Validate",cfg); }
        catch(TargetInvocationException e) { failed=e.InnerException is InvalidDataException; }
        Check(failed,"invalid saved curve");
    }
    static int Main(string[] args)
    {
        try
        {
            string root=Path.GetFullPath(args[0]);
            var tasks=Assembly.LoadFile(Path.Combine(root,"tasks.exe"));
            var history=Assembly.LoadFile(Path.Combine(root,"history.exe"));
            var cooling=Assembly.LoadFile(Path.Combine(root,"cooling.exe"));
            Timeline(history);
            Processes(tasks);
            Bridge(tasks,history);
            Rules(tasks);
            Curves(cooling);
            Console.WriteLine("Monitoring tests passed: "+checks);
            return 0;
        }
        catch(Exception e) { Console.Error.WriteLine(e); return 1; }
    }
}
