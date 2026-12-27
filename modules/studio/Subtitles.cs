using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

// SRT times are relative to the original recording on import. Export uses
// the exact edited frame sequence including trim, cuts and speed changes.
static class StudioSubtitles
{
    static int ReadStamp(string value,int fps)
    {
        TimeSpan time;
        string text=value.Trim().Replace(',','.');
        if(!TimeSpan.TryParseExact(text,new[]{@"hh\:mm\:ss\.fff",@"h\:mm\:ss\.fff"},
             CultureInfo.InvariantCulture,out time) || time.TotalHours>=24)
            throw new InvalidDataException("Проверьте время в SRT. Нужен формат 00:00:00,000.");
        return (int)Math.Round(time.TotalSeconds*fps);
    }
    internal static List<Edition.Annotation> Read(string path,int fps,int length)
    {
        if(new FileInfo(path).Length>2097152)throw new InvalidDataException("SRT больше 2 МБ.");
        var items=new List<Edition.Annotation>();
        using(var reader=new StreamReader(path,new UTF8Encoding(false,true),true))
        {
            string line;
            while((line=reader.ReadLine())!=null)
            {
                if(String.IsNullOrWhiteSpace(line))continue;
                int id;
                if(Int32.TryParse(line,out id))line=reader.ReadLine();
                if(line==null)throw new InvalidDataException("В SRT не хватает времени реплики.");
                string[] span=line.Split(new[]{"-->"},StringSplitOptions.None);
                if(span.Length!=2)throw new InvalidDataException("Проверьте время начала и конца реплики.");
                int begin=ReadStamp(span[0],fps),end=ReadStamp(span[1].Trim().Split(' ')[0],fps);
                var value=new StringBuilder();
                while(!String.IsNullOrWhiteSpace(line=reader.ReadLine()))
                {
                    if(value.Length>0)value.Append(' ');
                    value.Append(line.Trim());
                    if(value.Length>250)throw new InvalidDataException("Разбейте длинную реплику на части до 250 символов.");
                }
                if(end<=begin || value.Length==0)throw new InvalidDataException("Проверьте длительность и текст реплики.");
                if(begin>=length)continue;
                if(items.Count>=1200)throw new InvalidDataException("В одном проекте можно использовать 1200 меток и субтитров.");
                items.Add(new Edition.Annotation{First=begin,Last=Math.Min(end,length),
                    Kind=Edition.Tool.Caption,Colour=1,Text=value.ToString()});
            }
        }
        if(items.Count==0)throw new InvalidDataException("Нет реплик в пределах исходной записи.");
        return items;
    }
    static string Stamp(int i,int fps)
    {
        return TimeSpan.FromMilliseconds(Math.Round(i*1000.0/fps)).ToString(@"hh\:mm\:ss\,fff",CultureInfo.InvariantCulture);
    }
    internal static void Write(string path,int fps,Edition plan,int[] sequence)
    {
        if(File.Exists(path))throw new IOException("Файл уже существует. Выберите другое имя.");
        var cues=plan.Layers.Where(x=>x.Kind==Edition.Tool.Caption).ToArray();
        if(cues.Length==0)throw new InvalidOperationException("Сначала добавьте субтитры к записи.");
        // The last matching cue is drawn on top. Resolve overlaps once in
        // source order without scanning every caption for every frame.
        var events=cues.SelectMany((c,i)=>new[]{new{At=c.First,Id=i,Add=true},
                                               new{At=c.Last,Id=i,Add=false}})
                       .OrderBy(x=>x.At).ToArray();
        var live=new SortedSet<int>();
        int start=0,next=0,id=0,previous=-1;
        string tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using(var file=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            using(var writer=new StreamWriter(file,new UTF8Encoding(true)))
            {
                writer.NewLine="\r\n";
                for(int i=0;i<=sequence.Length;i++)
                {
                    if(i<sequence.Length)
                    {
                        if(i>0 && sequence[i]<sequence[i-1]){live.Clear();next=0;}
                        while(next<events.Length && events[next].At<=sequence[i])
                        {
                            var e=events[next++];
                            if(e.Add)live.Add(e.Id);else live.Remove(e.Id);
                        }
                    }
                    int at=i==sequence.Length || live.Count==0?-1:live.Max;
                    if(at==previous)continue;
                    if(previous>=0)
                    {
                        writer.WriteLine(++id);
                        writer.WriteLine(Stamp(start,fps)+" --> "+Stamp(i,fps));
                        writer.WriteLine(cues[previous].Text);
                        writer.WriteLine();
                    }
                    start=i;previous=at;
                }
            }
            if(id==0)throw new InvalidDataException("Все субтитры остались за границами монтажа.");
            File.Move(tmp,path);
        }
        finally{if(File.Exists(tmp))File.Delete(tmp);}
    }
}
