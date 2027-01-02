using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

partial class Tool
{
    const int CardLimit=32;
    BlockingCollection<string> quickSnapshots;
    string lastQuickSnapshot;

    void StartQuickSnapshot()
    {
        if(!HomeSnapshotPipe())return;
        var queue=new BlockingCollection<string>(1);
        quickSnapshots=queue;
        new Thread(delegate()
        {
            try
            {
                using(var writer=new StreamWriter(Console.OpenStandardOutput(),new UTF8Encoding(false)))
                {
                    writer.AutoFlush=true;
                    foreach(string line in queue.GetConsumingEnumerable())writer.WriteLine(line);
                }
            }
            catch(IOException e){Console.Error.WriteLine("Карточка Умного дома: "+e.Message);}
        }) {IsBackground=true,Name="Smart home card"}.Start();
        PublishQuickSnapshot();
    }

    void DisposeQuickSnapshot()
    {
        if(quickSnapshots==null)return;
        quickSnapshots.CompleteAdding();
        quickSnapshots=null;
    }

    sealed class CardFavorite
    {
        internal readonly Target Target;
        public string id {get;set;}
        public string title {get;set;}
        public string location {get;set;}
        public int mode {get;set;}
        public bool ready {get;set;}
        public bool color {get;set;}
        internal CardFavorite(Target target){Target=target;}
    }

    IEnumerable<CardFavorite> CardFavorites(bool all=false)
    {
        if(!connected || data==null || stopping)yield break;
        foreach(var target in data.Items.Values.Where(t=>(all || Favorite(t)) && !Hidden(t))
            .OrderBy(t=>!Favorite(t)).ThenBy(t=>t.Title).ThenBy(t=>t.Key))
        {
            int mode;
            bool color=!target.Scenario && target.CanChange &&
                SettingsFor(target).Any(setting=>setting.Type==ColorType && setting.Instance=="hsv");
            if(target.Scenario)mode=2;
            else
            {
                var function=Switch(target.Data);
                if(function==null && !color)continue;
                bool? active=function==null?null:State(function);
                mode=function==null?4:active.HasValue?(active.Value?1:0):3;
            }
            yield return new CardFavorite(target){
                id=FavoriteKey(target.Key),title=CardText(target.Name),location=CardText(target.Location),
                mode=mode,color=color,ready=Current(target) && (target.Scenario?Available(target.Data):target.CanChange)
            };
        }
    }

    static string CardText(string value)
    {
        return new String((value??"").Where(c=>!Char.IsControl(c)).Take(128).ToArray()).Trim();
    }

    void PublishQuickSnapshot()
    {
        if(quickSnapshots==null)return;
        var rows=CardFavorites(true).Take(CardLimit).ToArray();
        string line=new JavaScriptSerializer().Serialize(rows);
        if(line==lastQuickSnapshot)return;
        lastQuickSnapshot=line;
        string unused;
        quickSnapshots.TryTake(out unused);
        quickSnapshots.TryAdd(line);
    }

    void RunFavorite(string request)
    {
        if(String.IsNullOrEmpty(request) || request.Length!=65)return;
        var item=CardFavorites(true).Take(CardLimit).FirstOrDefault(row=>row.id==request.Substring(1));
        if(item==null || !item.ready)
        {
            PublishQuickSnapshot();
            return;
        }
        var command=BuildFavoriteCommand(item,request[0]);
        if(command!=null)Send(command,true);
    }

    static Command BuildFavoriteCommand(CardFavorite item,char verb)
    {
        if(item==null || !item.ready)return null;
        if(verb=='S' && item.mode==2)return Command.Scenario(item.Target.Id);
        if((verb=='0' || verb=='1') && item.mode!=2 && item.mode<4 && item.mode!=(verb-'0'))
            return Command.Action(item.Target,Power,"on",verb=='1');
        if(verb>='A' && verb<='F' && item.color)
        {
            int[] hue={0,37,115,192,270,0};
            return Command.Action(item.Target,ColorType,"hsv",new Dictionary<string,object>{
                {"h",hue[verb-'A']},{"s",verb=='F'?0:100},{"v",100}
            });
        }
        return null;
    }
}
