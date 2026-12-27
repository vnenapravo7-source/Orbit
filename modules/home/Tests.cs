#if HOME_TEST
using System;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using Row=System.Collections.Generic.Dictionary<string,object>;

partial class Tool
{
    static Row HomeFixture()
    {
        const string sample=@"{'status':'ok',
        'households':[{'id':'home','name':'Квартира'},{'id':'work','name':'Студия'}],
        'rooms':[{'id':'a','name':'Кухня','household_id':'home','devices':['lamp','sensor','ac']},
                 {'id':'b','name':'Кабинет','household_id':'home','devices':['light','off']},
                 {'id':'c','name':'Холл','household_id':'work','devices':['cam']}],
        'devices':[
         {'id':'lamp','name':'Свет над столом','type':'devices.types.light','capabilities':[
            {'type':'devices.capabilities.on_off','state':{'instance':'on','value':true}},
            {'type':'devices.capabilities.range','parameters':{'instance':'brightness','range':{'min':2,'max':100,'precision':2}},'state':{'instance':'brightness','value':54}},
            {'type':'devices.capabilities.color_setting','parameters':{'color_model':'hsv','temperature_k':{'min':2400,'max':6200},
             'color_scene':{'scenes':[{'id':'sunrise'},{'id':'rainbow'}]}},'state':{'instance':'hsv','value':{'h':110,'s':70,'v':94}}}]},
         {'id':'light','name':'Торшер','type':'devices.types.light','capabilities':[
            {'type':'devices.capabilities.on_off','state':{'instance':'on','value':false}},
            {'type':'devices.capabilities.range','parameters':{'instance':'brightness','range':{'min':5,'max':100,'precision':5}}},
            {'type':'devices.capabilities.color_setting','parameters':{'color_model':'rgb','temperature_k':{'min':2700,'max':5000},
             'color_scene':{'scenes':[{'id':'rainbow'},{'id':'party'}]}}}]},
         {'id':'ac','name':'Кондиционер','capabilities':[
            {'type':'devices.capabilities.on_off','state':{'instance':'on','value':false}},
            {'type':'devices.capabilities.mode','parameters':{'instance':'thermostat','modes':[{'value':'cool'},{'value':'auto'},{'value':'heat'}]},'state':{'instance':'thermostat','value':'cool'}},
            {'type':'devices.capabilities.range','parameters':{'instance':'temperature','range':{'min':16,'max':30,'precision':0.5}},'state':{'instance':'temperature','value':22.5}},
            {'type':'devices.capabilities.mode','parameters':{'instance':'swing','modes':[{'value':'stationary'},{'value':'horizontal'}]}},
            {'type':'devices.capabilities.mode','parameters':{'instance':'fan_speed','modes':[{'value':'auto'},{'value':'high'},{'value':'medium'},{'value':'low'}]}},
            {'type':'devices.capabilities.toggle','parameters':{'instance':'oscillation'},'state':{'instance':'oscillation','value':true}}]},
         {'id':'sensor','name':'Метеостанция','properties':[
            {'parameters':{'unit':'unit.temperature.celsius'},'state':{'instance':'temperature','value':22}},
            {'parameters':{'unit':'unit.percent'},'state':{'instance':'humidity','value':63}},
            {'parameters':{'unit':'unit.percent'},'state':{'instance':'battery_level','value':91}}]},
         {'id':'cam','name':'Входная дверь','type':'devices.types.camera','capabilities':[
            {'type':'devices.capabilities.toggle','parameters':{'instance':'privacy'},'state':{'instance':'privacy','value':false}}]},
         {'id':'off','name':'Ночник','state':'offline','capabilities':[{'type':'devices.capabilities.on_off'}]}],
        'groups':[{'id':'ambient','name':'Всё освещение','devices':['lamp','light']},
                  {'id':'empty','name':'Старые приборы','devices':['light','missing']},
                  {'id':'degraded','name':'Подсветка','devices':['lamp','off']}],
        'scenarios':[{'id':'sleep','name':'Доброй ночи','steps':[{'parameters':{'items':[{'id':'ambient'},{'id':'ac'}]}}]},
                     {'id':'morning','name':'Утро','is_active':false}]}";
        return new JavaScriptSerializer().Deserialize<Row>(sample.Replace('\'','"'));
    }
    static void Reject(Action create)
    {
        try {create();}
        catch(InvalidDataException){return;}
        catch(ArgumentException){return;}
        throw new Exception("Invalid command was allowed");
    }
    static void CheckHome()
    {
        var items=new HouseData(HomeFixture()).Items;
        var target=items["groups/ambient"];
        var options=SettingsFor(target);
        var brightness=options.Single(o=>o.Instance=="brightness");
        if(options.Length!=3 || !options.Single(o=>o.Instance=="scene").Choices.SequenceEqual(new[]{"rainbow"}) ||
           options.Single(o=>o.Instance=="temperature_k").Max!=5000 || brightness.Step!=10 ||
           brightness.Min!=10 || brightness.Max!=100 || target.Status!="Включено 1 из 2" ||
           target.House!="home" || !target.InLocation("home","b") || target.InLocation("work","c"))
            throw new Exception("Wrong common group capabilities");
        if(!items["scenarios/sleep"].InLocation("home","a") || !items["scenarios/sleep"].InLocation("home","b") ||
           items["scenarios/sleep"].InLocation("work","c") || !items["scenarios/sleep"].Matches("кондиционер") ||
           !items["devices/sensor"].Matches("ЗАРЯД") || !items["devices/sensor"].Status.Contains("63 %"))
            throw new Exception("Scenario or sensor search failed");
        var temperature=new Change(ColorType,"temperature_k",3100m);
        var dim=new Change(RangeType,"brightness",80m);
        var group=Command.Bundle(target,new[]{dim,temperature});
        var json=new JavaScriptSerializer();
        var body=json.Deserialize<Row>(group.Body);
        if(!Rows(body,"devices").All(d=>Rows(d,"actions").Count()==2))throw new Exception("Group not applied atomically");
        var results=Rows(body,"devices").Select(d=>new Row{{"id",d["id"]},{"capabilities",d["actions"]}}).ToArray();
        foreach(var state in results.SelectMany(d=>Rows(d,"capabilities")).Select(c=>Nested(c,"state")))
            state["action_result"]=new Row{{"status","DONE"}};
        var reply=new Row{{"status","ok"},{"devices",results}};
        if(!Confirmed(reply,group))throw new Exception("All group members acknowledged");
        Nested(Nested(Rows(results[1],"capabilities").Last(),"state"),"action_result")["status"]="ERROR";
        if(Confirmed(reply,group))throw new Exception("Missing setting confirmation");
        if(Confirmed(DecodeResponse("",true),Command.Scenario("sleep")))throw new Exception("Missing scenario confirmation");
        var ac=items["devices/ac"];
        Command.Bundle(ac,new[]{new Change(RangeType,"temperature",22.5m),new Change(ModeType,"thermostat","cool"),
            new Change(ToggleType,"oscillation",true),new Change(Power,"on",true)});
        var lamp=items["devices/lamp"];
        var hsv=new Row{{"h",0},{"s",100},{"v",100}};
        Command.Action(lamp,ColorType,"hsv",hsv);
        Reject(()=>Command.Action(target,ColorType,"hsv",hsv));
        Reject(()=>Command.Action(ac,RangeType,"temperature",22.25m));
        Reject(()=>Command.Action(ac,ModeType,"thermostat","other"));
        Reject(()=>Command.Action(ac,ToggleType,"oscillation","on"));
        Reject(()=>Command.Action(target,RangeType,"brightness",15));
        Reject(()=>Command.Action(target,ColorType,"scene","party"));
        Reject(()=>Command.Bundle(target,new[]{dim,dim}));
        Reject(()=>Command.Bundle(lamp,new[]{temperature,new Change(ColorType,"hsv",hsv)}));
        Reject(()=>Command.Action(items["groups/empty"],Power,"on",true));
        Reject(()=>Command.Action(items["groups/degraded"],Power,"on",true));
        Reject(()=>Command.Action(items["devices/off"],Power,"on",true));
        hsv["h"]=360;
        Reject(()=>Command.Action(lamp,ColorType,"hsv",hsv));
        foreach(int s in new[]{1,2,3,4,5,7,10,15})foreach(int t in new[]{1,2,3,4,5,8,11,14})
        {
            var a=new Adjustment{Type=RangeType,Instance="temperature",Min=-1m,Max=4.5m,Step=s/10m};
            var b=new Adjustment{Type=RangeType,Instance="temperature",Min=.5m,Max=6m,Step=t/10m};
            var candidates=Enumerable.Range(-15,80).Select(x=>x/10m).ToArray();
            var common=candidates.Where(x=>a.Valid(x) && b.Valid(x)).ToArray();
            bool usable=a.Intersect(b);
            if(usable!=(common.Length>1) || usable && !common.SequenceEqual(candidates.Where(x=>a.Valid(x))))
                throw new Exception("Inexact temperature grid");
        }
        Console.WriteLine("Home fixture, multi-action, offline, common grid and scenario tests passed");
    }
}
#endif
