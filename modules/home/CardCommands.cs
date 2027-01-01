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
    const int CardLimit=8;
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
        internal CardFavorite(Target target){Target=target;}
    }

    IEnumerable<CardFavorite> CardFavorites()
    {
        if(!connected || data==null || stopping)yield break;
        foreach(var target in data.Items.Values.Where(t=>Favorite(t) && !Hidden(t)).OrderBy(t=>t.Title).ThenBy(t=>t.Key))
        {
            int mode;
            if(target.Scenario)mode=2;
            else
            {
                var function=Switch(target.Data);
                if(function==null)continue;
                bool? active=State(function);
                mode=active.HasValue?(active.Value?1:0):3;
            }
            yield return new CardFavorite(target){
                id=FavoriteKey(target.Key),title=CardText(target.Name),location=CardText(target.Location),
                mode=mode,ready=Current(target) && (target.Scenario?Available(target.Data):target.CanChange)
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
        var rows=CardFavorites().Take(CardLimit).ToArray();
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
        var item=CardFavorites().Take(CardLimit).FirstOrDefault(row=>row.id==request.Substring(1));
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
        if((verb=='0' || verb=='1') && item.mode!=2 && item.mode!=(verb-'0'))
            return Command.Action(item.Target,Power,"on",verb=='1');
        return null;
    }
}
