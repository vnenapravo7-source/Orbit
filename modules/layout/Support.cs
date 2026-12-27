using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

partial class Tool
{
    static string Explain(string value)
    {
        if(value.Length>32000) throw new FormatException("Выделите только текст сообщения.");
        var error=Regex.Match(value,@"(?i)\b0x([a-f0-9]{1,8})\b");
        uint id;
        if(error.Success) id=UInt32.Parse(error.Groups[1].Value,NumberStyles.HexNumber,CultureInfo.InvariantCulture);
        else if(!UInt32.TryParse(value.Trim(),out id))
        {
            if(Regex.IsMatch(value,@"(?i)disk (is )?full|недостаточно места|нет места")) id=112;
            else if(Regex.IsMatch(value,@"(?i)access (is )?denied|отказано в доступе|доступ запрещ")) id=5;
            else if(Regex.IsMatch(value,@"(?i)not found|не уда[её]тся найти|не найден")) id=2;
            else
            {
                string request=Regex.Split(value,@"(?<=[.!?])\s+|\n").FirstOrDefault(s=>Regex.IsMatch(s,
                    @"(?i)нужно|заполн|ответ|укаж|пришл|пожалуйста|просим|должны|please|must|confirm|\?"));
                return request==null?"Выделите код ошибки Windows или предложение с просьбой.":
                    "В сообщении просят · "+request.Trim().Substring(0,Math.Min(220,request.Trim().Length));
            }
        }
        if((id&0xffff0000u)==0x80070000u) id&=0xffffu;
        switch(id)
        {
            case 2:case 3:return "Не удаётся найти файл или папку. Проверьте путь, подключение диска и корзину.";
            case 5:return "Доступ запрещён. Проверьте права на файл и выберите папку внутри своего профиля.";
            case 32:case 33:return "Файл занят. Закройте его в другой программе и повторите действие.";
            case 87:return "Неверный параметр. Проверьте введённые значения и формат файла.";
            case 112:return "Недостаточно места. Откройте раздел «Память» и проверьте свободное место.";
            case 126:case 0xc0000135:return "Для запуска не хватает компонента. Восстановите программу через её официальный установщик.";
            case 193:case 0xc000007b:return "Формат приложения несовместим с системой. Сверьте архитектуру Windows и установщика.";
            case 740:return "Приложение запросило повышение прав. Проверьте издателя и назначение операции.";
            case 0xc0000005:return "Программа обратилась к недоступной памяти. Сохраните работу, перезапустите её и проверьте обновления.";
            case 0x80072ee7:case 12007:return "Не удаётся определить адрес сервера. Проверьте сеть и имя узла.";
            case 0x80072f8f:case 12175:return "Не удалось установить защищённое соединение. Проверьте дату, время и обновления Windows.";
            default: return new Win32Exception(unchecked((int)id)).Message;
        }
    }
    static string ExamineZip(string file)
    {
        using(var input=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read))
        using(var archive=new ZipArchive(input,ZipArchiveMode.Read,false))
        {
            if(archive.Entries.Count>20000) throw new InvalidDataException("Слишком много объектов для быстрого просмотра.");
            long size=0;
            int files=0,unsafeNames=0,programs=0;
            foreach(var entry in archive.Entries)
            {
                string key=entry.FullName.Replace('\\','/');
                if(key.Contains(':') || key.StartsWith("/") || key.Split('/').Any(s=>s=="..") ||
                   ((entry.ExternalAttributes>>16)&0xf000)==0xa000) unsafeNames++;
                if(String.IsNullOrEmpty(entry.Name))continue;
                files++;
                size=checked(size+entry.Length);
                if(Regex.IsMatch(key,@"(?i)\.(exe|com|bat|cmd|msi|ps1|scr|lnk|vbs|js|dll)$")) programs++;
            }
            return String.Format("Файлов {0}   ·   После распаковки {1:0.##} МиБ   ·   Программ и скриптов {2}\r\n{3}",
                files,size/1048576.0,programs,unsafeNames>0?"Опасные пути или ссылки · "+unsafeNames+". Не распаковывайте архив.":
                "Файлы не запускались. Проверьте источник перед распаковкой.");
        }
    }
    sealed class Sample
    {
        internal long id;
        internal string title;
        internal double cpu,ram;
    }
    static Dictionary<int,Sample> ReadUsage()
    {
        var list=new Dictionary<int,Sample>();
        foreach(var p in Process.GetProcesses())
        using(p)
        {
            try
            {
                if(p.Id==0 || p.Id==CurrentPid || p.HasExited)continue;
                list[p.Id]=new Sample {id=p.StartTime.ToUniversalTime().Ticks,title=p.ProcessName,
                    cpu=p.TotalProcessorTime.TotalMilliseconds,ram=p.WorkingSet64/1048576.0};
            }
            catch(Win32Exception){ /* protected system process */ }
            catch(InvalidOperationException){ /* process exited */ }
        }
        return list;
    }
    static string Usage()
    {
        var before=ReadUsage();
        var clock=Stopwatch.StartNew();
        System.Threading.Thread.Sleep(900);
        var after=ReadUsage();
        double interval=Math.Max(1,clock.Elapsed.TotalMilliseconds)*Environment.ProcessorCount;
        var list=after.Where(p=>before.ContainsKey(p.Key) && before[p.Key].id==p.Value.id).Select(pair=>
            new {name=pair.Value.title, cpu=Math.Max(0,pair.Value.cpu-before[pair.Key].cpu)*100/interval, ram=pair.Value.ram}).ToList();
        if(list.Count==0)return "Windows не вернула сведения о процессах.";
        var cpu=list.OrderByDescending(x=>x.cpu).First();
        var ram=list.OrderByDescending(x=>x.ram).First();
        return String.Format("За последнюю секунду   ·   CPU    {0}   {1:0.#}%\r\nБольше всего памяти   ·   {2}   {3:0} МиБ",cpu.name,cpu.cpu,ram.name,ram.ram);
    }
    Label answer;
    async void Inspect(Func<string> fn)
    {
        if(busy)return;
        busy=true;
        answer.Text="Проверяю…";
        try{var text=await Task.Run(fn);if(!stopping)answer.Text=text;}
        catch(Exception e){if(!stopping)answer.Text=e.Message;}
        finally{busy=false;}
    }
    bool busy;
    void Tools()
    {
        Tab("Windows",142);
        var code=Entry("Код ошибки",214,80);
        var run=Choose("Пояснить",142,()=>answer.Text=Explain(code.Text),true);
        code.KeyDown+=(s,e)=>{if(e.KeyCode==Keys.Enter){e.SuppressKeyPress=true;run.PerformClick();}};
        Row(Title("Ошибки программ"));
        Row(MediaStyle.Label("Код из сообщения",165),new MediaInput(code),run);
        Row(Description("Подойдёт номер Win32 или код вида 0x80070005. В редакторе можно выделить сообщение и выбрать «Пояснить» в меню помощника.",45));
        Row(Choose("Что тормозит компьютер",250,()=>Inspect(Usage)),
            Choose("Проверить ZIP",185,delegate {
                using(var dialog=new OpenFileDialog{Title="Выберите ZIP для проверки",Filter="ZIP (*.zip)|*.zip",CheckFileExists=true})
                {
                    if(dialog.ShowDialog(this)!=DialogResult.OK)return;
                    string path=dialog.FileName;
                    Inspect(()=>ExamineZip(path));
                }
            }));
        answer=Description("Проверки выполняются один раз и ничего не меняют в системе.",67);answer.ForeColor=Ink;Row(answer);
        Row(Title("Открыть в параметрах Windows"));
        Row(Choose("Память",125,()=>Process.Start("ms-settings:storagesense")),
            Choose("Приложения",145,()=>Process.Start("ms-settings:appsfeatures")),
            Choose("Сеть",125,()=>Process.Start("ms-settings:network-status")),
            Choose("Обновления",157,()=>Process.Start("ms-settings:windowsupdate")));
    }
}
