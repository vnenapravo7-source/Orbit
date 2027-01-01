using System;
using System.IO;
using System.Drawing;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Collections.Generic;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Web.Script.Serialization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Windows.Forms;

// Temporary launch restrictions. Never terminate the selected process, change
// ownership or write an ACL by a path that may now point to a different file.
sealed class LaunchRules : IDisposable
{
    const int MaxRules=12;
    readonly string journal;
    readonly List<Entry> rules=new List<Entry>();
    readonly Dictionary<string,FileStream> held=new Dictionary<string,FileStream>(StringComparer.OrdinalIgnoreCase);
    internal string Problem { get; private set; }
    public sealed class Entry
    {
        public string Path,User,Identity,Before,After;
        public override string ToString() { return System.IO.Path.GetFileName(Path); }
    }
    internal Entry[] Entries { get { return rules.ToArray(); } }
    internal LaunchRules(string root)
    {
        journal=Path.Combine(root,"tasks-blocks.json");
        if(!File.Exists(journal)) return;
        try
        {
            var info=new FileInfo(journal);
            if(info.Length>65536 || (info.Attributes&FileAttributes.ReparsePoint)!=0)
                throw new InvalidDataException("Проверьте журнал ограничений.");
            var saved=new JavaScriptSerializer().Deserialize<Entry[]>(File.ReadAllText(journal));
            if(saved==null || saved.Length>MaxRules || saved.Any(r=>r==null || !ValidPath(r.Path) ||
                String.IsNullOrEmpty(r.User) || String.IsNullOrEmpty(r.Identity) ||
                r.Before==null || r.Before.Length!=64 || r.After==null || r.After.Length!=64))
                throw new InvalidDataException("Повреждён журнал ограничений.");
            rules.AddRange(saved);
        }
        catch(Exception e) { Problem=e.Message; }
        if(Problem==null) RestoreAll();
    }
    internal static bool ValidPath(string path)
    {
        if(String.IsNullOrEmpty(path) || path.Length<7 || path.Length>245 || !Path.IsPathRooted(path) || path.StartsWith(@"\\") ||
            path.IndexOf(':',2)>=0 || !path.EndsWith(".exe",StringComparison.OrdinalIgnoreCase) ||
            !String.Equals(path,Path.GetFullPath(path),StringComparison.OrdinalIgnoreCase))return false;
        string profile=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if(String.IsNullOrEmpty(profile) || String.IsNullOrEmpty(local))return false;
        string[] places={Path.Combine(profile,"Downloads"),Path.Combine(profile,"Desktop"),
            Path.Combine(profile,"Documents"),Path.Combine(local,"Programs")};
        return places.Any(dir=>path.StartsWith(dir+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase));
    }
    internal static bool Reserved(string description)
    {
        string clean=new string((description??"").Where(Char.IsLetterOrDigit).Select(Char.ToLowerInvariant).ToArray());
        if(clean.Length==0)return true;
        return new[]{"windows","microsoft","stools","orbithub","argus","fancontrol","taskmgr","explorer","powershell",
            "desktopwindowmanager","winlogon","wininit","csrss","winservice","svchost","lsass","security","antivirus",
            "antimalware","endpoint","defender","smartscreen","firewall","защита","безопасность","антивирус",
            "kaspersky","касперск","eset","drweb","avast","malwarebytes","avira","sophos","bitdefender","nod32",
            "norton","symantec","mcafee","crowdstrike","sentinelone","trendmicro","paloalto","fortinet","vpn",
            "anticheat","safeboot","protector","antiransomware","driver","sysinternals",
            "webroot","cybereason","cylance","huntress","fsecure","edragent","zscaler","sangfor","sandboxie",
            "checkpointer","checkpointsoftware","carbonblack","tencentpcmanager","360safe","qihoo","adguard",
            "protection","antiattack","antivirus","antispam","защит","антивир","криптопро","cryptopro"}
            .Any(s=>clean.Contains(s));
    }
    static void CheckHost(string path)
    {
        int hub;
        if(!Int32.TryParse(Environment.GetCommandLineArgs().ElementAtOrDefault(1),out hub) || hub<1)
            throw new InvalidOperationException("Сначала запустите модуль из sTools.");
        using(var host=Process.GetProcessById(hub))
        {
            string home=Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);
            string root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"sTools");
            string hostPath=host.MainModule.FileName;
            if(String.IsNullOrWhiteSpace(hostPath) || String.Equals(hostPath,path,StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(home+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Нельзя ограничивать запуск sTools и его компонентов.");
        }
    }
    static void CheckProgram(string path)
    {
        var info=FileVersionInfo.GetVersionInfo(path);
        string name=Path.GetFileNameWithoutExtension(path);
        var identifiers=new[]{name,info.ProductName,info.FileDescription,info.OriginalFilename,info.CompanyName};
        if(String.IsNullOrWhiteSpace(info.ProductName) || String.IsNullOrWhiteSpace(info.FileDescription) ||
            identifiers.Where(s=>!String.IsNullOrWhiteSpace(s)).Any(Reserved) ||
            new[]{"cmd","mmc","reg","regedit","wscript","cscript","run","rundll32","pwsh","conhost","dwm"}
                .Contains(name,StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("Системные, защитные и неидентифицированные программы исключены.");
        try
        {
            using(var certificate=X509Certificate.CreateFromSignedFile(path))
                if(Reserved(certificate.Subject))throw new InvalidOperationException("Программа защищённого издателя.");
        }
        catch(CryptographicException) { /* Unsigned programs can still be user-owned. */ }
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Identity
    {
        public uint attributes,createdLow,createdHigh,accessLow,accessHigh,writeLow,writeHigh,
            volume,sizeHigh,sizeLow,links,indexHigh,indexLow;
        internal string Key { get { return String.Format("{0:X8}-{1:X8}{2:X8}-{3:X8}{4:X8}",volume,indexHigh,indexLow,createdHigh,createdLow); } }
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern SafeFileHandle CreateFile(string path,uint access,uint sharing,IntPtr acl,uint disposition,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle file,out Identity info);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern uint GetFinalPathNameByHandle(SafeFileHandle file,StringBuilder path,uint size,uint flags);

    static string ValidateFile(FileStream stream,string path)
    {
        Identity info;
        var name=new StringBuilder(32768);
        uint count=GetFinalPathNameByHandle(stream.SafeFileHandle,name,(uint)name.Capacity,0);
        if(count==0 || count>=name.Capacity || !String.Equals(name.ToString(),@"\\?\"+path,StringComparison.OrdinalIgnoreCase) ||
            !GetFileInformationByHandle(stream.SafeFileHandle,out info) || info.links!=1 ||
            (info.indexLow==0 && info.indexHigh==0) ||
            (info.attributes&(uint)(FileAttributes.System|FileAttributes.Directory|FileAttributes.ReparsePoint|FileAttributes.Offline))!=0)
            throw new InvalidOperationException("Разрешены только обычные файлы без ссылок.");
        return info.Key;
    }
    static FileStream OpenChecked(string path,bool writeAcl=true)
    {
        if(!ValidPath(path))throw new InvalidOperationException("Выберите личный EXE в папке загрузок, документов, на рабочем столе или в LocalAppData\\Programs.");
        var drive=new DriveInfo(Path.GetPathRoot(path));
        if(drive.DriveType!=DriveType.Fixed || drive.DriveFormat!="NTFS")
            throw new InvalidOperationException("Для обратимого ограничения нужен локальный диск NTFS.");
        for(var dir=new DirectoryInfo(Path.GetDirectoryName(path));dir!=null;dir=dir.Parent)
            if(!dir.Exists || (dir.Attributes&FileAttributes.ReparsePoint)!=0)
                throw new InvalidOperationException("Нельзя менять доступ через ссылки на папки.");
        // READ_CONTROL, WRITE_DAC, GENERIC_READ. No write data, deletion,
        // elevation or traversal through a reparse point. Hold against rename.
        uint rights=writeAcl?0x80060000u:0x80020000u;
        var handle=CreateFile(path,rights,1,IntPtr.Zero,3,0x00200000,IntPtr.Zero);
        if(handle.IsInvalid) { handle.Dispose(); throw new IOException("Нет прав чтения и возврата доступа либо файл занят."); }
        try
        {
            var stream=new FileStream(handle,FileAccess.Read);
            try { ValidateFile(stream,path); return stream; }
            catch { stream.Dispose(); throw; }
        }
        catch { handle.Dispose(); throw; }
    }
    internal static FileStream OpenNetworkTarget(string path)
    {
        var file=OpenChecked(path,false);
        try
        {
            CheckHost(path);
            CheckProgram(path);
            Owned(file,User());
            return file;
        }
        catch {file.Dispose();throw;}
    }
    static string Digest(FileSecurity access)
    {
        using(var sha=SHA256.Create())
        {
            byte[] data=Encoding.UTF8.GetBytes(access.GetSecurityDescriptorSddlForm(AccessControlSections.Access));
            return BitConverter.ToString(sha.ComputeHash(data)).Replace("-","");
        }
    }
    static SecurityIdentifier User()
    {
        using(var identity=WindowsIdentity.GetCurrent())
        {
            if(identity.User==null || !identity.User.IsAccountSid()) throw new UnauthorizedAccessException("Недоступен SID пользователя.");
            return identity.User;
        }
    }
    static FileSecurity Owned(FileStream file,SecurityIdentifier user)
    {
        FileSecurity security=file.GetAccessControl();
        if(!user.Equals(security.GetOwner(typeof(SecurityIdentifier))) || !security.AreAccessRulesCanonical)
            throw new UnauthorizedAccessException("Изменить можно только программу, принадлежащую текущему пользователю.");
        return security;
    }
    static FileSystemAccessRule Denial(SecurityIdentifier user)
    {
        return new FileSystemAccessRule(user,FileSystemRights.ExecuteFile,AccessControlType.Deny);
    }
    internal static string[] Plan(FileSecurity acl,SecurityIdentifier user)
    {
        if(acl.GetAccessRules(true,true,typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>().Any(r=>
            r.AccessControlType==AccessControlType.Deny && (user.Equals(r.IdentityReference) ||
            (r.FileSystemRights&FileSystemRights.ExecuteFile)!=0)))
            throw new InvalidOperationException("Для файла уже действуют ограничения доступа.");
        var test=new FileSecurity();
        test.SetSecurityDescriptorBinaryForm(acl.GetSecurityDescriptorBinaryForm());
        var rule=Denial(user);
        string before=Digest(acl);
        test.AddAccessRule(rule);
        string after=Digest(test);
        test.RemoveAccessRuleSpecific(rule);
        if(before==after || Digest(test)!=before || test.AreAccessRulesProtected!=acl.AreAccessRulesProtected)
            throw new InvalidOperationException("Нельзя подтвердить точный откат, ограничение отменено.");
        return new[]{before,after};
    }
    void Save()
    {
        if(File.Exists(journal) && (File.GetAttributes(journal)&FileAttributes.ReparsePoint)!=0)
            throw new IOException("Нельзя записать журнал через ссылку.");
        if(rules.Count==0) { if(File.Exists(journal)) File.Delete(journal); return; }
        string temp=journal+"."+Guid.NewGuid().ToString("N")+".part";
        try
        {
            byte[] bytes=Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(rules));
            using(var file=File.Open(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                file.Write(bytes,0,bytes.Length);
                file.Flush(true);
            }
            if(File.Exists(journal))File.Replace(temp,journal,null);
            else File.Move(temp,journal);
        }
        finally { if(File.Exists(temp))File.Delete(temp); }
    }
    internal void Block(string path)
    {
        if(Problem!=null) throw new InvalidOperationException(Problem);
        if(rules.Count>=MaxRules) throw new InvalidOperationException("Сначала снимите одно из ограничений.");
        if(rules.Any(r=>String.Equals(r.Path,path,StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Программа уже в списке.");
        var user=User();
        var stream=OpenChecked(path);
        Entry entry=null;
        try
        {
            CheckHost(path);
            CheckProgram(path);
            FileSecurity access=Owned(stream,user);
            string[] policy=Plan(access,user);
            entry=new Entry { Path=path,User=user.Value,Identity=ValidateFile(stream,path),Before=policy[0],After=policy[1] };
            rules.Add(entry);
            try { Save(); }
            catch { rules.Remove(entry); throw; }
            held.Add(path,stream);
            access.AddAccessRule(Denial(user));
            if(Digest(access)!=entry.After) throw new InvalidOperationException("Неожиданные изменения прав.");
            stream.SetAccessControl(access);
            if(Digest(Owned(stream,user))!=entry.After || ValidateFile(stream,path)!=entry.Identity)
                throw new IOException("Файл изменился во время применения ограничения.");
        }
        catch
        {
            if(entry!=null && rules.Contains(entry)) Restore(entry);
            else stream.Dispose();
            throw;
        }
    }
    internal void Restore(Entry entry)
    {
        if(!rules.Contains(entry))return;
        var user=User();
        if(user.Value!=entry.User)throw new UnauthorizedAccessException("Ограничение принадлежит другому пользователю.");
        FileStream stream;
        bool existing=held.TryGetValue(entry.Path,out stream);
        if(!existing)stream=OpenChecked(entry.Path);
        try
        {
            if(ValidateFile(stream,entry.Path)!=entry.Identity) throw new IOException("Это другой файл. Права не изменены.");
            var acl=Owned(stream,user);
            if(Digest(acl)!=entry.Before)
            {
                if(Digest(acl)!=entry.After)throw new IOException("После ограничения права изменились. Проверьте свойства файла.");
                acl.RemoveAccessRuleSpecific(Denial(user));
                if(Digest(acl)!=entry.Before)throw new IOException("Возврат исходных прав не подтверждён.");
                stream.SetAccessControl(acl);
                if(Digest(Owned(stream,user))!=entry.Before)throw new IOException("Проверьте доступ к файлу в его свойствах.");
            }
            rules.Remove(entry);
            held.Remove(entry.Path);
            stream.Dispose();
            Save();
            if(rules.Count==0)Problem=null;
        }
        finally { if(!existing) stream.Dispose(); }
    }
    internal void RestoreAll()
    {
        foreach(var entry in rules.ToArray())
        {
            try { Restore(entry); }
            catch(Exception e) { Problem=entry.Path+" · "+e.Message; }
        }
    }
    public void Dispose()
    {
        RestoreAll();
        foreach(var file in held.Values) file.Dispose();
        held.Clear();
        if(Problem!=null)Console.Error.WriteLine(Problem);
    }
}

sealed class RulePanel : Orbit
{
    readonly LaunchRules rules;
    readonly MediaChoice list=new MediaChoice("Ограничений нет",442);
    readonly Label message=new Label { Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft,UseMnemonic=false };
    readonly MediaButton drop,all;
    internal RulePanel(LaunchRules manager,string selected,Func<string,bool> confirm)
    {
        rules=manager;
        Text="sTools · Ограничения запуска";
        FormBorderStyle=FormBorderStyle.FixedToolWindow;
        Padding=new Padding(20,0,20,16);
        ClientSize=new Size(650,365);
        var description=new Label { Text="Запрет действует только для вашего аккаунта и выбранного EXE на NTFS. "+
            "Уже запущенная программа продолжит работу. После закрытия окна правило останется. Нажмите «Разрешить» для снятия. "+
            "При отключении модуля или выходе из sTools права восстанавливаются.",Dock=DockStyle.Top,Height=105,
            TextAlign=ContentAlignment.MiddleLeft,UseMnemonic=false };
        var options=MediaStyle.Row();
        var add= new MediaButton("Выбрать EXE",156,delegate {
            using(var picker=new OpenFileDialog{Title="Моя программа",Filter="Программа|*.exe",CheckFileExists=true,RestoreDirectory=true})
                if(picker.ShowDialog(this)==DialogResult.OK)Block(picker.FileName,confirm);
        });
        var process=new MediaButton("Запретить выбранную",219,delegate {Block(selected,confirm);},true) {
            Enabled=selected!=null };
        all=new MediaButton("Снять все",130,delegate { rules.RestoreAll(); RefreshList(); });
        options.Controls.AddRange(new Control[]{process,add,all});
        var row=MediaStyle.Row();
        drop=new MediaButton("Разрешить",138,delegate {
            try { if(list.SelectedItem!=null)rules.Restore((LaunchRules.Entry)list.SelectedItem); RefreshList(); }
            catch(Exception e) { message.Text=e.Message; }
        });
        row.Controls.AddRange(new Control[]{list,drop});
        list.SelectedIndexChanged+=delegate { ShowEntry(); };
        Controls.AddRange(new Control[]{message,row,options,description});
        RefreshList();
    }
    void ShowEntry()
    {
        var item=list.SelectedItem as LaunchRules.Entry;
        if(rules.Problem!=null) message.Text=rules.Problem;
        else message.Text=item==null?"Выберите свою программу из папки загрузок, документов, рабочего стола или LocalAppData\\Programs. "+
            "Защитные и системные приложения исключены.":item.Path;
    }
    void RefreshList()
    {
        list.Set(rules.Entries,0);
        drop.Enabled=all.Enabled=list.SelectedItem!=null;
        ShowEntry();
    }
    void Block(string path,Func<string,bool> confirm)
    {
        try
        {
            if(!LaunchRules.ValidPath(path)) throw new InvalidOperationException("Выберите свою программу из папки загрузок, документов, рабочего стола или LocalAppData\\Programs.");
            if(!confirm(path))return;
            rules.Block(path);
            RefreshList();
        }
        catch(Exception e) { message.Text=e.Message; }
    }
}
