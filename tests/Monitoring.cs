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
        string caption=(string)Call(t,"OwnerTitle",null,@"C:\User\private\Очень длинное имя документа о проверке версии для перехода.docx",
            new DateTime(2026,1,1,9,10,20));
        Check(caption.Contains("…") && caption.Contains(".docx") && caption.Contains("F5") && !caption.Contains("private"),
            "file snapshot hint fits and shows only a shortened base name");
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
        address[0]=0xfe; address[1]=0x80; address[16]=3;
        Check((string)Call(t,"Endpoint",null,address,0,true)=="[fe80::1%3]:8080","IPv6 connection on a specific interface");
        var probes=new List<string>();
        Action<int,bool> query=(family,tcp)=>{
            probes.Add((tcp?"TCP":"UDP")+family);
            if(family==2 && tcp)throw new System.ComponentModel.Win32Exception(5);
        };
        string missing=(string)Call(t,"PortTables",null,query);
        Check(probes.Count==4 && probes.Contains("UDP2") && probes.Contains("TCP23") && probes.Contains("UDP23") &&
            missing.Contains("TCP/IPv4") && !missing.Contains("IPv6"),"one unsupported table does not hide the rest");
        var udp=new byte[32];udp[0]=1;udp[28]=59;
        Array.Copy(address,0,udp,4,24);
        string endpoint=null;
        Action<int,string> receive=(pid,value)=>endpoint=pid.ToString()+":"+value;
        Call(t,"ParsePorts",null,udp,udp.Length,false,true,receive);
        Check(endpoint=="59:UDP [fe80::1%3]:8080","complete UDP6 row retains scope, port and PID");
        var tcp4=new byte[28];tcp4[0]=1;tcp4[4]=5;tcp4[24]=60;
        Array.Copy(new byte[]{127,0,0,1,1,187,0,0,127,0,0,2,31,144,0,0},0,tcp4,8,16);
        Call(t,"ParsePorts",null,tcp4,tcp4.Length,true,false,receive);
        Check(endpoint=="60:TCP 127.0.0.1:443 → 127.0.0.2:8080","IPv4 local and remote endpoints");
        tcp4[4]=2;
        Call(t,"ParsePorts",null,tcp4,tcp4.Length,true,false,receive);
        Check(endpoint=="60:TCP 127.0.0.1:443","listening sockets have no remote endpoint");
        foreach(int size in new[]{-1,0,3,7,27,29})
        {
            bool blocked=false;
            try { Call(t,"ParsePorts",null,tcp4,size,true,false,receive); }
            catch(TargetInvocationException ex) { blocked=ex.InnerException is System.ComponentModel.Win32Exception; }
            Check(blocked,"reject truncated network table, size "+size);
        }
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
        set(row,"name","Sample");
        Check((bool)Call(t,"Actionable",null,row,false,10) && !(bool)Call(t,"Actionable",null,row,true,10),
            "history works for an identified background process, close requires a window");
        set(row,"window",true);
        Check((bool)Call(t,"Actionable",null,row,true,10) && !(bool)Call(t,"Actionable",null,row,true,291),
            "never offer to close the task viewer itself");
        set(row,"name","explorer");
        Check(!(bool)Call(t,"Actionable",null,row,true,10),"the shell cannot be closed");
        set(row,"name","Sample");set(row,"window",false);
        set(row,"start",0L);
        Check(!(bool)Call(t,"Actionable",null,row,false,10),"unverified lifetime blocks identity-dependent actions");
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
        post(518,"Quick.exe",false,-30);
        Check(drain(end,noMatches).Count==0,"an exit notification alone is not a launch");
        post(518,"Quick.exe",true,-340);
        events=drain(end.AddSeconds(3),noMatches);
        Check(events.Count==2 && events[0].Contains("Запуск\t518") && events[1].Contains("Выход\t518"),
            "delayed launch callback can follow an exit in the next drain");
        post(519,"Observed.exe",false,-100);
        drain(end,noMatches);
        post(519,"Observed.exe",true,-300);
        Check(drain(end.AddSeconds(3),(pid,name)=>pid==519).Count==0 && drain(end.AddSeconds(6),noMatches).Count==0,
            "out-of-order events for a sampled process never duplicate the snapshot");
        post(529,"Old.exe",false,-200);
        drain(end,noMatches);
        post(529,"Old.exe",true,-400);
        Check(drain(end.AddSeconds(32),noMatches).Count==0,"expired exit cannot match another launch");
        for(int i=1;i<=3400;i++)post(600+i,"Event.exe",false,-i);
        Check(drain(end,noMatches).Count==0 && ((System.Collections.ICollection)sourceType.GetField("deferred",Methods).GetValue(inbox)).Count==2048,
            "both incoming events and retained unmatched callbacks are bounded");
        Check(!(bool)Call(sourceType,"Ended",null,456L,0L,true) && !(bool)Call(sourceType,"Ended",null,456L,456L,true),
            "temporary loss of access to a listed PID is not an exit");
        Check((bool)Call(sourceType,"Ended",null,456L,567L,true) && (bool)Call(sourceType,"Ended",null,456L,0L,false),
            "PID reuse and disappearance both end the old run");
        var index=history.GetType("RunCounts",true);
        var runs=Make(index,144);
        for(int i=0;i<1950;i++)Call(index,"Add",runs,22,"Запуск");
        Call(index,"Add",runs,22,"Выход");
        Call(index,"Add",runs,125,"Выход");
        Call(index,"Add",runs,143,"Пик");
        Call(index,"Add",runs,-1,"Запуск");
        Check((int)Call(index,"Total",runs,0,143,true)==1950 && (int)Call(index,"Total",runs,22,22,false)==1 &&
            (int)Call(index,"Total",runs,23,143,false)==1,"run counts unaffected by 1500 displayed rows or CPU peaks");
        Check((int)Call(index,"Next",runs,-1,1)==22 && (int)Call(index,"Next",runs,22,1)==125 &&
            (int)Call(index,"Next",runs,144,-1)==125 && (int)Call(index,"Next",runs,22,-1)==-1 &&
            (int)Call(index,"Next",runs,65,0)==-1,"keyboard navigation skips empty time ranges");
        var bound=new DateTime(2026,1,1,23,59,45,DateTimeKind.Utc);
        Check(!(bool)Call(index,"IncludesHour",null,"2026010122",bound,bound) &&
            (bool)Call(index,"IncludesHour",null,"2026010123",bound,bound) &&
            (bool)Call(index,"IncludesHour",null,"2026010200",bound,bound) &&
            !(bool)Call(index,"IncludesHour",null,"2026010201",bound,bound),
            "narrow selection reads only covered hours and delayed events across midnight");
        Check((int)Call(t,"VisibleBin",null,end.AddSeconds(3),first,end,end.AddSeconds(4))==143 &&
            (int)Call(t,"VisibleBin",null,first.AddSeconds(450),first,end,end.AddSeconds(4))==72 &&
            (int)Call(t,"VisibleBin",null,end.AddSeconds(5),first,end,end.AddSeconds(4))==-1,
            "new activities extend only the live edge without moving older click targets");
    }
    static bool Rejected(Action action)
    {
        try { action(); }
        catch(TargetInvocationException e) { return e.InnerException is InvalidDataException; }
        return false;
    }

    static void CoolingEditor(Assembly module)
    {
        var t=module.GetType("FanCurve",true);
        Func<int[],object> create=points=>Make(t,points);
        var graph=create(new[]{20,20,50,45,80,80});
        Func<int[]> pack=()=>(int[])Call(t,"Pack",graph);
        Check((int)Call(t,"Insert",graph,63,97)==2,"insert between temperatures");
        Check(pack()[5]==80 && (int)Call(t,"Insert",graph,63,46)<0,"constrain level without duplicate temperatures");
        Call(t,"Move",graph,2,130,4);
        Check(String.Join(",",pack())=="20,20,50,45,79,45,80,80","constrain both axes and keep neighbours untouched");
        for(int i=4;i<12;i++)Check((int)Call(t,"Split",graph)>=0,"add point in widest interval");
        Check(pack().Length==24 && (int)Call(t,"Split",graph)<0,"upper point limit");
        for(int i=12;i>2;i--)Check((int)Call(t,"Remove",graph,0)==0,"remove point");
        Check(pack().Length==4 && (int)Call(t,"Remove",graph,0)<0,"lower point limit");
        foreach(var points in new[] {
            new[]{0,30,80,96},new[]{30,10,70,30},new[]{30,65,90,100},new[]{30,40,30,50},
            new[]{30,70,50,55},new[]{30,50,60},new[]{25,80},new[]{30,70,80,110},new int[26]
        }) Check(Rejected(()=>create(points)),"invalid graph");
        var type=module.GetType("Tool+Settings",true);
        var settings=Make(type);
        type.GetField("Low").SetValue(settings,25);
        var legacy=Call(type,"Graph",settings);
        Check((int)Call(t,"At",legacy,40.0)==25,"legacy low point");
        type.GetField("Curve").SetValue(settings,new[]{30,33,60,78,89,92});
        var restored=Call(type,"Graph",settings);
        Check((int)Call(t,"At",restored,40.0)==48 && (int)Call(t,"At",restored,90.0)==100,"read full graph before legacy fields");
        type.GetField("Mix").SetValue(settings,3);
        Check(Rejected(()=>Call(type,"Validate",settings)),"unknown sensor mix");
        type.GetField("Mix").SetValue(settings,2);
        type.GetField("Sensors").SetValue(settings,new[]{"gpu","gpu"});
        Check(Rejected(()=>Call(type,"Validate",settings)),"duplicate sensor selection");
        type.GetField("Sensors").SetValue(settings,new[]{"gpu"});
        var bank=module.GetType("CoolingProfiles",true);
        string dir=Path.Combine(Path.GetTempPath(),"sToolsCooling-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var a=Make(bank,dir);
            Call(bank,"Save",a,"Работа",settings);
            Call(bank,"Save",a,"Игры",Make(type));
            Call(bank,"Save",a,"",settings);
            var b=Make(bank,dir);
            Call(bank,"LoadCatalog",b);
            var current=Call(bank,"Load",b);
            var stored=Call(bank,"Get",b,"рабОта");
            Check((int)type.GetField("Mix").GetValue(current)==2 && ((string[])type.GetField("Sensors").GetValue(stored))[0]=="gpu",
                "saved sensor selection and mix");
            Check(String.Join(",",(int[])type.GetField("Curve").GetValue(stored))=="30,33,60,78,89,92","catalog round trip");
            Call(bank,"Delete",b,"Работа");
            Call(bank,"LoadCatalog",a);
            Check(!(bool)Call(bank,"Contains",a,"Работа") && (bool)Call(bank,"Contains",a,"игры"),"remove one named profile");
            Check(Rejected(()=>Call(bank,"Save",a,"__type",settings)),"reject reserved metadata keys");
            File.WriteAllText(Path.Combine(dir,"cooling-settings.json"),"{\"Low\":24,\"Middle\":75,\"High\":91}");
            Check((int)type.GetField("Low").GetValue(Call(bank,"Load",a))==24,"open a legacy settings file");
        }
        finally { Directory.Delete(dir,true); }
    }

    static void FanFiles(Assembly module)
    {
        var file=module.GetType("FanConfiguration",true);
        var settings=module.GetType("Tool+Settings",true);
        Func<object,Array> curves=o=>(Array)file.GetProperty("Graphs",Methods).GetValue(o,null);
        string input=@"{
            '__VERSION__':'290','FanControl':{
                'Controls':[{'NickName':'Fan 3','Enable':true,'ForceApply':true,'ManualControl':true,'Calibration':[48,600]}],
                'CustomSensors':[],'FanSensors':[],'TemperatureSensors':[{'Identifier':'Test X'}],
                'FanCurves':[
                    {'Name':'A','CommandMode':0,'SelectedTempSource':{'Identifier':'Test CPU'},
                     'Points':['30,25','45,45','85,100'],'MaximumCommand':100,'HysteresisConfig':{
                      'ResponseTimeUp':0,'ResponseTimeDown':8,'HysteresisValueUp':0,'HysteresisValueDown':2}},
                    {'Name':'B','CommandMode':0,'Percent':42},
                    {'Name':'C','CommandMode':1,'Points':['45,37','60,80']},
                    {'Name':'D','MinimumTemperature':40,'MinimumFanSpeed':30,'MaximumTemperature':78,'MaximumFanSpeed':88},
                    {'Name':'E','Points':['30,0','30.1,29.3','82.4,100']},
                    {'Name':'F','Points':['40,28','60,90','55,50']},
                    {'Name':'G','Points':['40,NaN','60,100']}
                ]}, 'Sensors':{},'MainWindow':{}}".Replace('\'','"');
        var cfg=Make(file,input);
        var items=curves(cfg);
        Check(items.Length==4,"percent graph, flat, linear and fractional graph only");
        var entry=items.GetValue(0).GetType();
        var values=entry.GetField("Settings",Methods).GetValue(items.GetValue(0));
        Check((int)settings.GetField("Delay").GetValue(values)==8 && (int)settings.GetField("Hysteresis").GetValue(values)==2,
            "downward response settings");
        Check((bool)entry.GetField("Adjusted",Methods).GetValue(items.GetValue(3)),"explain normalised fractional points");
        string copy=(string)Call(file,"Export",cfg,"Мой график","Test CPU",values);
        Check(copy.Contains("\"Enable\":false") && copy.Contains("\"ManualControl\":false") && copy.Contains("\"ForceApply\":false"),
            "disable every hardware control in exported copy");
        Check(copy.Contains("\"Calibration\":[48,600]") && copy.Contains("\"90,100\""),"preserve calibration and append safety point");
        var modified=curves(Make(file,copy));
        var again=entry.GetField("Settings",Methods).GetValue(modified.GetValue(4));
        Check(modified.Length==5 && String.Join(",",(int[])settings.GetField("Curve").GetValue(again))=="30,25,45,45,85,100",
            "FanControl re-import");
        Check((string)Call(file,"Export",cfg,"Мой график","Test CPU",values)==copy,"source object stays unchanged");
        Check(Rejected(()=>Call(file,"Export",cfg,"A","Test CPU",values)),"duplicate curve name");
        Check(Rejected(()=>Call(file,"Export",cfg,"More","Fake",values)),"unknown FanControl source");
        Check(Rejected(()=>Make(file,input.Replace("290","500"))),"unknown schema");
        Check(Rejected(()=>Make(file,input.Replace("\"Sensors\":{}","\"Sensors\":{\"$type\":\"x\"}"))),
            "reject executable type metadata");
        var old=Make(file,input.Replace("\"FanControl\"","\"Main\"").Replace("290","224"));
        Check(curves(old).Length==4 && Rejected(()=>Call(file,"Export",old,"Copy","Test CPU",values)),"old schema is import only");
        string path=Path.Combine(Path.GetTempPath(),"sToolsFan-"+Guid.NewGuid().ToString("N")+".json");
        try
        {
            Call(file,"SaveCopy",null,path,copy);
            bool collision=false;
            try { Call(file,"SaveCopy",null,path,"{}"); }
            catch(TargetInvocationException e) { collision=e.InnerException is IOException; }
            Check(collision && File.ReadAllText(path)==copy,"never replace a saved configuration");
        }
        finally { if(File.Exists(path))File.Delete(path); }
    }

    static void Readings(Assembly module)
    {
        var preview=module.GetType("FanPreview",true);
        var input=new[]{33.0,66.0,75.0};
        Check((double)Call(preview,"Mix",null,input,0,3)==75 && (double)Call(preview,"Mix",null,input,1,3)==58 &&
            (double)Call(preview,"Mix",null,input,2,3)==33,"max, mean and minimum temperatures");
        Check(Call(preview,"Mix",null,input,0,4)==null && Call(preview,"Mix",null,new[]{Double.NaN},0,1)==null,
            "no result for missing or invalid readings");
        var sampleType=module.GetType("SensorSample",true);
        var sensorType=module.GetType("Sensor",true);
        var source=Make(sampleType);
        Action<string,double,bool> add=(id,v,fan)=>{
            var s=Make(sensorType);
            sensorType.GetField("Id",Methods).SetValue(s,id);
            sensorType.GetField("Name",Methods).SetValue(s,id);
            sensorType.GetField("Fan",Methods).SetValue(s,fan);
            sensorType.GetField("Value",Methods).SetValue(s,v);
            Call(sampleType,"Add",source,s);
        };
        add("CPU",60,false);add("CPU",98,false);add("Fan",980,true);add("Broken",1000,false);
        add("Off",Double.NaN,false);add("No RPM",-4,true);add("GPU",70,false);
        var data=sampleType.GetField("Data",Methods).GetValue(source);
        var feed=module.GetType("SensorFeed",true);
        var selected=new HashSet<string>{"CPU"};
        Check(((System.Collections.ICollection)data).Count==3 && (double)Call(feed,"Temperature",null,data,selected,0)==60,
            "exclude duplicates, invalid readings and RPM");
        selected.Add("Missing");
        Check(Call(feed,"Temperature",null,data,selected,0)==null,"no fallback to unrelated sensor after disconnect");

        using(var gate=new System.Threading.ManualResetEvent(false))
        {
            int calls=0;
            Func<object> stalled=delegate { System.Threading.Interlocked.Increment(ref calls); gate.WaitOne(3000); return source; };
            Func<Delegate> create=()=>System.Linq.Expressions.Expression.Lambda(
                System.Linq.Expressions.Expression.Convert(
                    System.Linq.Expressions.Expression.Invoke(System.Linq.Expressions.Expression.Constant(stalled)),sampleType)).Compile();
            var job=Make(feed,create());
            Call(feed,"Start",job,100L,true);
            Call(feed,"Start",job,1000L,true);
            Check((bool)Call(feed,"Collect",job,12500L),"stalled sensor expires");
            gate.Set();
            Check(System.Threading.SpinWait.SpinUntil(()=>(bool)Call(feed,"Collect",job,12600L),3000),"collect late result");
            Check(calls==1 && !Object.ReferenceEquals(source,feed.GetProperty("Current",Methods).GetValue(job,null)),
                "late result discarded, no overlapping sensor queries");
            Call(feed,"Start",job,13000L,true);
            Check(System.Threading.SpinWait.SpinUntil(()=>(bool)Call(feed,"Collect",job,13200L),3000) &&
                Object.ReferenceEquals(source,feed.GetProperty("Current",Methods).GetValue(job,null)),"sensor reconnect");
            Check((bool)Call(feed,"Collect",job,26000L) && !Object.ReferenceEquals(source,feed.GetProperty("Current",Methods).GetValue(job,null)),
                "expire stale reading after hidden window resumes");
        }
    }

    static void Applications(Assembly tasks)
    {
        Type tool=tasks.GetType("Tool",true),type=tasks.GetType("Tool+Row",true);
        Func<object,string,object> get=(target,key)=>type.GetField(key,Methods).GetValue(target);
        Action<object,string,object> set=(target,key,value)=>type.GetField(key,Methods).SetValue(target,value);
        Array rows=Array.CreateInstance(type,5);
        for(int i=0;i<5;i++)
        {
            object row=Make(type);
            set(row,"name","Sample");
            set(row,"id",42+i);
            set(row,"start",2500L+i);
            set(row,"cpu",i<2?20d:1d);
            set(row,"gpu",i<2?42d:3d);
            set(row,"memory",130L);
            set(row,"threads",12);
            set(row,"endpoints",i==0?"dummy":"");
            set(row,"key",i<2?@"C:\One\sample.exe":i==2?@"C:\Other\sample.exe":null);
            rows.SetValue(row,i);
        }
        var expanded=new HashSet<string>();
        var grouped=(Array)Call(tool,"Grouped",null,rows,expanded,1,false);
        object summary=grouped.GetValue(0);
        Check(grouped.Length==4 && ((Array)get(summary,"members")).Length==2,
            "only group matching image paths, keep unresolved rows separate");
        Check((int)get(summary,"id")==0 && (long)get(summary,"start")==0L,
            "aggregate has no process identity for actions");
        Check((double)get(summary,"cpu")==40 && (double)get(summary,"gpu")==42 &&
            (long)get(summary,"memory")==260 && (int)get(summary,"threads")==24,"CPU and RAM sums, maximum GPU engine");
        expanded.Add(@"C:\One\sample.exe");
        var opened=(Array)Call(tool,"Grouped",null,rows,expanded,1,false);
        Check(opened.Length==6 && (int)get(opened.GetValue(1),"depth")==1 && (int)get(opened.GetValue(2),"id")==43,
            "expand app into the original process identities");
        Check((bool)Call(type,"Match",null,summary,opened.GetValue(0)) &&
            !(bool)Call(type,"Match",null,summary,opened.GetValue(1)),"stable group selection");
    }

    static void ResourceHistory(Assembly history)
    {
        Type point=history.GetType("ResourcePoint",true),series=history.GetType("ResourceSeries",true);
        Func<string,object> parse=s=>Call(point,"Parse",null,s);
        var first=parse("20260203121030\t64\t80\t-\t4.18\t3.9\t65,2030,45,710,-,0.07,Пример, программа");
        var second=parse("20260203121031\t12\t82\t43\t-\t15\t65,2030,10,805,39,0.12,Пример, программа");
        Check(first!=null && second!=null,"read stored resource history");
        var members=(Array)Call(point,"Processes",first);
        var p=members.GetValue(0);
        Check(members.Length==1 && (string)p.GetType().GetField("Name",Methods).GetValue(p)=="Пример, программа",
            "commas and Unicode in process names");
        var when=new DateTime(2026,2,3,12,10,30,DateTimeKind.Utc);
        string line=(string)Call(point,"Encode",null,when,new[]{64d,80d,-1d,4.18,3.9},members);
        Check(line=="20260203121030\t64\t80\t-\t4.18\t3.9\t65,2030,45,710,-,0.07,Пример, программа",
            "resource history round trip in invariant culture");
        foreach(string value in new[]{"","20260203121030\t1\t2\t3",line.Replace("64","101"),line.Replace("80","NaN")})
            Check(parse(value)==null,"reject malformed measurements");
        Check(((Array)Call(point,"Processes",parse(line.Replace("2030","0")))).Length==0,
            "unknown process cannot be used as live identity");
        var bins=Make(series,when,when.AddMinutes(15));
        Call(series,"Add",bins,first);Call(series,"Add",bins,second);
        Check(Object.ReferenceEquals(first,Call(series,"Get",bins,0,0)) &&
            Object.ReferenceEquals(second,Call(series,"Get",bins,1,0)) &&
            Object.ReferenceEquals(second,Call(series,"Get",bins,2,0)) &&
            Object.ReferenceEquals(first,Call(series,"Get",bins,3,0)),"select leaders at actual metric peaks");
        Check((int)Call(series,"Nearest",bins,2,1)==0 && (int)Call(series,"Nearest",bins,2,80)==-1,
            "short gaps only, never fill large holes in history");
        string dir=Path.Combine(Path.GetTempPath(),"sToolsHistory-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string stamp=Path.Combine(dir,"2026020312");
            File.WriteAllLines(stamp+".perf",new[]{line,line.Replace("121030","121036"),line.Replace("121030","121042").Replace("2030","2070")});
            File.WriteAllText(stamp+".tsv","20260203121030\tПик\t65\t2030\tПример, программа\t45\t710");
            var files=new DirectoryInfo(dir).GetFiles();
            foreach(var file in files)file.LastWriteTimeUtc=when.AddMinutes(4);
            var app=history.GetType("Tool",true);
            Func<int,long,int> count=(pid,start)=>{
                var records=(System.Collections.IEnumerable)Call(app,"Entries",null,files,when,pid,start,(Func<bool>)(()=>false));
                int total=0;foreach(var row in records)total++;
                return total;
            };
            Check(count(65,2030)==2 && count(65,2070)==1,"combine snapshots with events once per run");
            Check(count(0,0)==1,"no duplicate rows in full journal");
            Check(Call(series,"Scan",null,files,when,when.AddMinutes(15),(Func<bool>)(()=>true))==null,
                "cancel older graph requests");
            Type rule=history.GetType("LaunchFilter",true);
            var filter=Make(rule);
            Call(rule,"Add",filter,"TALK.exe");
            Check(!(bool)Call(rule,"Accept",filter,"Запуск","talk") && (bool)Call(rule,"Accept",filter,"Запуск","talker"),
                "exact names for muted applications");
            rule.GetField("Mode",Methods).SetValue(filter,2);
            Call(rule,"Save",filter,stamp+".txt");
            var copy=Call(rule,"Read",null,stamp+".txt");
            Check(!(bool)Call(rule,"Accept",copy,"Запуск","other") && (bool)Call(rule,"Accept",copy,"Выход","other") &&
                !(bool)Call(rule,"Accept",copy,"Выход","talk.exe"),"persisted alert preferences");
            Check(Rejected(()=>Call(rule,"Add",filter,"*")),"no wildcard exclusion");
        }
        finally { Directory.Delete(dir,true); }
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
            Applications(tasks);
            ResourceHistory(history);
            Bridge(tasks,history);
            Rules(tasks);
            Curves(cooling);
            CoolingEditor(cooling);
            FanFiles(cooling);
            Readings(cooling);
            Console.WriteLine("Monitoring tests passed: "+checks);
            return 0;
        }
        catch(Exception e) { Console.Error.WriteLine(e); return 1; }
    }
}
