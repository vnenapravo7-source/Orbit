using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;

partial class Tool
{
    // Commands parse only the current, user-requested selection. Persist no
    // invitation text, participants, links, location or source-application ID.
    static readonly string[] MonthNames = "января февраля марта апреля мая июня июля августа сентября октября ноября декабря".Split(' ');
    static readonly Dictionary<string,DayOfWeek> Weekdays = new Dictionary<string,DayOfWeek> {
        {"понедельник",DayOfWeek.Monday}, {"вторник",DayOfWeek.Tuesday}, {"среду",DayOfWeek.Wednesday},
        {"среда",DayOfWeek.Wednesday}, {"четверг",DayOfWeek.Thursday}, {"пятница",DayOfWeek.Friday},
        {"пятницу",DayOfWeek.Friday}, {"субботу",DayOfWeek.Saturday}, {"суббота",DayOfWeek.Saturday},
        {"воскресенье",DayOfWeek.Sunday} };
    static int Number(Group group) { return Int32.Parse(group.Value,CultureInfo.InvariantCulture); }

    static DateTime? ParseMeeting(string message, DateTime now)
    {
        if (String.IsNullOrWhiteSpace(message) || message.Length>4096) return null;
        string text=message.ToLowerInvariant();
        var times=Regex.Matches(text,@"(?<![\d:])([01]?\d|2[0-3]):([0-5]\d)(?![\d:])");
        if (times.Count!=1 || Regex.IsMatch(text,@"\b(utc|gmt|[pmec][ds]t|мск|msk|am|pm)\b|:\d\d\s*(?:[+-]\d|z\b)")) return null;
        var clock=times[0].Groups;
        var number=Regex.Matches(text,@"\b(?:(?<y>\d{4})-(?<m>\d\d)-(?<d>\d\d)|(?<d>\d{1,2})[./](?<m>\d{1,2})(?:[./](?<y>\d{2,4}))?)(?:\b|(?=t\d{2}:))");
        var named=Regex.Matches(text,@"\b(?<d>\d{1,2})\s+(?<mon>"+String.Join("|",MonthNames)+@")(?:\s+(?<y>\d{4}))?\b");
        var relative=Regex.Matches(text,@"\b(?:сегодня|послезавтра|завтра|today|tomorrow|"+String.Join("|",Weekdays.Keys)+@")\b");
        if (number.Count+named.Count+relative.Count>1) return null;
        DateTime day=now.Date;
        try
        {
            if (number.Count+named.Count==1)
            {
                var fields=(number.Count==1?number[0]:named[0]).Groups;
                if (fields["y"].Success && fields["y"].Length!=4) return null;
                int year=fields["y"].Success?Number(fields["y"]):now.Year;
                int month=number.Count==1?Number(fields["m"]):1+Array.IndexOf(MonthNames,fields["mon"].Value);
                int dateOfMonth=Number(fields["d"]);
                // Choose the year before validating a possible leap day.
                if (!fields["y"].Success && (month<now.Month || (month==now.Month && dateOfMonth<now.Day))) year++;
                day=new DateTime(year,month,dateOfMonth);
            }
            else if (relative.Count==1)
            {
                string word=relative[0].Value;
                DayOfWeek weekday;
                if (Weekdays.TryGetValue(word,out weekday))
                    day=day.AddDays(((int)weekday-(int)now.DayOfWeek+7)%7);
                else if (word=="послезавтра") day=day.AddDays(2);
                else if (word=="завтра" || word=="tomorrow") day=day.AddDays(1);
            }
            var date=day.AddHours(Number(clock[1])).AddMinutes(Number(clock[2]));
            if (date<=now || TimeZoneInfo.Local.IsInvalidTime(date) || TimeZoneInfo.Local.IsAmbiguousTime(date)) return null;
            return date;
        }
        catch(ArgumentOutOfRangeException) { return null; }
    }

    sealed class Meeting
    {
        public long Time { get; set; }
        public string Title { get; set; }
        public int Minutes { get; set; }
        public bool Sent { get; set; }
        internal bool Valid { get {
            return Time>=TimeSpan.TicksPerDay && Time<=DateTime.MaxValue.Ticks-TimeSpan.TicksPerDay &&
                Minutes>=0 && Minutes<=60 && !String.IsNullOrWhiteSpace(Title) && Title.Length<=56 && !Title.Any(Char.IsControl);
        }}
        internal DateTime Local { get {return new DateTime(Time,DateTimeKind.Utc).ToLocalTime();} }
        internal bool Due(DateTime utc) {
            return Valid && !Sent && utc.Ticks>=Time-Minutes*TimeSpan.TicksPerMinute && utc.Ticks<=Time+TimeSpan.TicksPerHour;
        }
        public override string ToString() {
            return Local.ToString("dd.MM.yyyy   HH:mm",CultureInfo.InvariantCulture)+"    "+Title;
        }
    }

    string meetingPath=Path.Combine(Root,"layout-meetings.json");
    List<Meeting> meetings=new List<Meeting>();
    MediaChoice schedule;
    MediaButton forgetMeeting;
    Timer nextMeeting;
    TextBox meetingDate,meetingTime,meetingTitle;
    const string MeetingFormat="dd.MM.yyyy HH:mm";

    void RenderSchedule()
    {
        schedule.Set(meetings,0);
        forgetMeeting.Enabled=meetings.Count>0;
        if(meetings.Count==0 && nextMeeting!=null)
        {
            nextMeeting.Stop(); nextMeeting.Dispose(); nextMeeting=null;
        }
        if(meetings.Count>0 && nextMeeting==null)
            nextMeeting=Every(10000,()=>CheckSchedule(DateTime.UtcNow));
    }
    void SaveSchedule(List<Meeting> next)
    {
        if(next.Count>64) throw new FormatException("Можно запланировать до 64 напоминаний.");
        Write(meetingPath,json.Serialize(next));
        meetings=next;
        RenderSchedule();
    }
    void CheckSchedule(DateTime utc)
    {
        if(stopping || meetings.Count==0) return;
        var due=meetings.Where(m=>m.Due(utc)).ToList();
        if(due.Count>0)
        {
            var area=Screen.PrimaryScreen.WorkingArea;
            string message=String.Join("\r\n",due.Take(3).Select(m=>m.Local.ToString("HH:mm")+"    "+m.Title));
            if(due.Count>3) message+="\r\nЕщё встреч · "+(due.Count-3);
            Note(message,new Point(Math.Max(area.Left+5,area.Right-430),Math.Max(area.Top+5,area.Bottom-128)));
            autoHide.Stop(); autoHide.Interval=15000; autoHide.Start();
            foreach(var m in due) m.Sent=true;
        }
        var keep=meetings.Where(m=>m.Time>utc.Ticks || (!m.Sent && m.Time+TimeSpan.TicksPerHour>=utc.Ticks)).ToList();
        if(due.Count>0 || keep.Count!=meetings.Count) SaveSchedule(keep);
    }
    void PrepareMeeting(DateTime when)
    {
        Switch(4);
        meetingDate.Text=when.ToString("dd.MM.yyyy",CultureInfo.InvariantCulture);
        meetingTime.Text=when.ToString("HH:mm",CultureInfo.InvariantCulture);
        meetingTitle.Clear();
        Open();
        Info("Проверьте местное время и нажмите «Напомнить». Текст приглашения не сохраняется.");
        meetingTitle.Focus();
    }
    void Meetings()
    {
        Tab("Встречи",109);
        Row(Title("Напомнить о встрече"));
        Row(Description(EffectiveKey(Keys.R)==Keys.None ? "Укажите местную дату и время встречи." : "Выделите приглашение в редакторе и нажмите "+CompactHotkey(Keys.R)+" либо укажите дату и время здесь. Время местное.",47));
        DateTime soon=DateTime.Now.AddHours(1);
        meetingDate=Entry("Дата встречи в формате ДД.ММ.ГГГГ",118,10);
        meetingDate.Text=soon.ToString("dd.MM.yyyy",CultureInfo.InvariantCulture);
        meetingTime=Entry("Время встречи в формате ЧЧ:ММ",70,5);
        meetingTime.Text=soon.ToString("HH:mm",CultureInfo.InvariantCulture);
        meetingTitle=Entry("Короткое название встречи",380,56);
        int[] offsets={0,5,10,15,30,60};
        var lead=new MediaChoice("Когда показать напоминание",185,"В момент начала","За 5 минут","За 10 минут","За 15 минут","За 30 минут","За час");
        lead.SelectedIndex=2;
        Row(MediaStyle.Label("Дата",46),new MediaInput(meetingDate),MediaStyle.Label("Время",59),new MediaInput(meetingTime),lead);
        Row(MediaStyle.Label("Название",103),new MediaInput(meetingTitle));
        Row(Choose("Напомнить",162,delegate{
            DateTime date;
            if(!DateTime.TryParseExact(meetingDate.Text.Trim()+" "+meetingTime.Text.Trim(),MeetingFormat,CultureInfo.InvariantCulture,
                DateTimeStyles.None,out date) || date<=DateTime.Now || TimeZoneInfo.Local.IsInvalidTime(date) ||
                TimeZoneInfo.Local.IsAmbiguousTime(date))
                throw new FormatException("Укажите будущие дату и время, например "+DateTime.Now.AddDays(1).ToString(MeetingFormat,CultureInfo.InvariantCulture)+".");
            string label=meetingTitle.Text.Trim();
            var m=new Meeting{Time=date.ToUniversalTime().Ticks,Title=label.Length==0?"Встреча":label,Minutes=offsets[lead.SelectedIndex]};
            if(!m.Valid) throw new FormatException("Проверьте название и время встречи.");
            if(meetings.Any(old=>old.Time==m.Time && old.Title==m.Title))
                throw new FormatException("Эта встреча уже в списке.");
            if(m.Due(DateTime.UtcNow) && m.Minutes>0)
                throw new FormatException("Время напоминания уже прошло. Выберите более короткий интервал.");
            SaveSchedule(meetings.Concat(new[]{m}).OrderBy(v=>v.Time).ToList());
            schedule.SelectedIndex=meetings.IndexOf(m);
            Info("Напоминание появится "+date.AddMinutes(-m.Minutes).ToString(MeetingFormat,CultureInfo.InvariantCulture)+".");
        },true),MediaStyle.Label("Данные остаются на компьютере.",405));
        Row(Title("Ближайшие встречи"));
        schedule=new MediaChoice("Нет запланированных встреч",416);
        forgetMeeting=Choose("Удалить",140,delegate{
            var item=schedule.SelectedItem as Meeting;
            if(item==null) return;
            SaveSchedule(meetings.Where(m=>m!=item).ToList());
            Info("Напоминание удалено.");
        });
        Row(schedule,forgetMeeting);
        Row(Description("Подсказки появляются, пока включён «Помощник». Его окно можно закрыть.",46));
        try
        {
            if(File.Exists(meetingPath))
            {
                if(new FileInfo(meetingPath).Length>65536) throw new InvalidDataException("Список встреч больше 64 КиБ.");
                var items=json.Deserialize<List<Meeting>>(File.ReadAllText(meetingPath));
                if(items==null || items.Count>64 || items.Any(m=>m==null || !m.Valid)) throw new InvalidDataException("Проверьте сохранённые встречи.");
                meetings=items.OrderBy(m=>m.Time).ToList();
            }
            RenderSchedule();
        }
        catch(Exception e)
        {
            foreach(Control part in page.Body.Controls) if(part is MediaButton) part.Enabled=false;
            Row(Description("Не удалось открыть список встреч. "+e.Message,67));
        }
    }
}
