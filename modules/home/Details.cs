using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Row=System.Collections.Generic.Dictionary<string,object>;

partial class Tool
{
    // One edit session, one POST. No events from editing the form send
    // individual actions. Only parameters selected by the user participate.
    sealed class Details : Orbit
    {
        const int W=444;
        readonly MediaPage body=new MediaPage();
        readonly List<Editor> editors=new List<Editor>();
        readonly MediaButton apply;
        readonly Label info=MediaStyle.Label("",W,42);
        readonly Target target;
        public Command Result;
        void Accept(Func<Command> command)
        {
            try
            {
                Result=command();
                DialogResult=DialogResult.OK;
            }
            catch(Exception ex)
            {
                info.Text="Проверьте параметры. "+ex.GetBaseException().Message;
                info.Visible=true;
                body.ScrollToChild(info);
            }
        }

        public Details(Target item,bool marked,Func<bool> toggle,bool hidden,Func<bool> toggleHidden)
        {
            target=item;
            Text="sTools · "+item.Name;
            StartPosition=FormStartPosition.CenterParent;
            ShowInTaskbar=false;
            Size=new Size(508,552);MinimumSize=new Size(500,350);
            var view=body.Body.Controls;
            if(item.Location.Length>0)view.Add(MediaStyle.Label(item.Location,W,38));
            view.Add(MediaStyle.Label(item.Status,W,36));
            if(item.Group)view.Add(MediaStyle.Label(item.Incomplete?"Проверьте, все ли устройства группы доступны.":
                "Команда применяется ко всей группе · "+item.Members.Length,W));
            if(item.Camera)view.Add(MediaStyle.Label("Видео недоступно через открытый API Яндекса. Здесь доступны датчики и параметры камеры.",W,54));
            var readings=Properties(item.Data).ToArray();
            int skip=item.Offline || item.Incomplete?0:State(Switch(item.Data))==null?2:1;
            foreach(string text in readings.Skip(skip))view.Add(MediaStyle.Label(text,W));
            var power=Switch(item.Data);
            var choices=SettingsFor(item);
            if(item.CanChange && power!=null)
            {
                bool? active=State(power);
                if(choices.Length==0)
                {
                    view.Add(new MediaButton("Включить",218,()=>Accept(()=>Command.Action(item,Power,"on",true)),true)
                        {Enabled=active!=true});
                    view.Add(new MediaButton("Выключить",218,()=>Accept(()=>Command.Action(item,Power,"on",false)))
                        {Enabled=active!=false});
                }
                else
                {
                    // Unknown and mixed states have no preselected action.
                    var option=new Adjustment{Type=Power,Instance="on",Name="Питание",Choices=new[]{"off","on"},
                        Labels=new[]{"Выключить","Включить"},State=Nested(power,"state")};
                    choices=new[]{option}.Concat(choices).ToArray();
                }
            }
            if(choices.Length>0)
            {
                view.Add(MediaStyle.Label("Измените нужные параметры и нажмите «Применить».",W,36));
                body.Body.SetFlowBreak(view[view.Count-1],true);
                foreach(var option in choices)editors.Add(new Editor(option,body.Body,Changed));
            }
            if(item.Related.Length>0)
            {
                view.Add(MediaStyle.Label(item.Scenario?"Задействованы в сценарии":"В группе",W,38));
                foreach(var member in item.Related)
                    view.Add(MediaStyle.Label(member.Name+" · "+member.Status,W,36));
            }
            info.Visible=false;
            view.Add(info);
            var commands=MediaStyle.Row();
            commands.Dock=DockStyle.Bottom;
            if(item.Scenario)
                commands.Controls.Add(new MediaButton("Запустить сценарий",W,()=>Accept(()=>Command.Scenario(target.Id)),true)
                    {Enabled=Available(item.Data)});
            if(editors.Count>0)
            {
                apply=new MediaButton("Применить",W,Submit,true){Enabled=false};
                commands.Controls.Add(apply);
            }
            commands.Controls.Add(Flag(marked,"В избранное","Убрать из избранного",197,toggle));
            commands.Controls.Add(Flag(hidden,"Скрыть","Вернуть",112,toggleHidden));
            var close=new MediaButton("Закрыть",119,delegate{DialogResult=DialogResult.Cancel;});
            commands.Controls.Add(close);
            CancelButton=close;
            Controls.AddRange(new Control[]{body,commands});
            if(choices.Length<2 && item.Related.Length<3 && readings.Length<=4)Height=365;
        }
        MediaButton Flag(bool active,string add,string remove,int width,Func<bool> toggle)
        {
            var button=new MediaButton(active?remove:add,width);
            button.Click+=delegate
            {
                try {button.Text=toggle()?remove:add;}
                catch(Exception ex){info.Text="Не сохранено. "+ex.Message;info.Visible=true;body.ScrollToChild(info);}
            };
            return button;
        }
        void Changed(Editor editor)
        {
            if(editor.Include.Checked && editor.Spec.Type==ColorType)
                foreach(var other in editors.Where(x=>x!=editor && x.Spec.Type==ColorType))
                    other.Include.Checked=false;
            int n=editors.Count(e=>e.Include.Checked);
            apply.Enabled=n>0;
            apply.Text=n>0?"Применить · "+n:"Применить";
        }
        void Submit()
        {
            Accept(()=>Command.Bundle(target,editors.Where(e=>e.Include.Checked).Select(e=>e.GetChange())));
        }
        internal sealed class Editor
        {
            internal readonly Adjustment Spec;
            internal readonly MediaCheck Include;
            readonly Func<object> read;
            static int Degrees(decimal value,int high)
            {
                return (int)Math.Max(0,Math.Min(high,Math.Round(value)));
            }
            internal Editor(Adjustment spec,FlowLayoutPanel row,Action<Editor> changed)
            {
                Spec=spec;
                Include=new MediaCheck(spec.Name,203);
                row.Controls.Add(Include);
                Include.CheckedChanged+=delegate{changed(this);};
                var state=spec.State;
                if(spec.Choices!=null)
                {
                    bool toggle=spec.Type==ToggleType || spec.Type==Power;
                    object raw=Value(state,"value");
                    if(toggle && raw is bool)
                    {
                        bool initial=(bool)raw;
                        Include.Hide();
                        var power=new MediaCheck(spec.Name,432){Checked=initial};
                        power.CheckedChanged+=delegate{Include.Checked=power.Checked!=initial;};
                        row.Controls.Add(power);
                        row.SetFlowBreak(power,true);
                        read=()=>power.Checked;
                        return;
                    }
                    var mode=new MediaChoice(spec.Name,231);
                    string current=toggle && raw is bool?((bool)raw?"on":"off"):raw as string;
                    int i=Array.IndexOf(spec.Choices,current);
                    bool unknown=i<0;
                    mode.Set(unknown?new[]{"Выберите значение"}.Concat(spec.Labels):spec.Labels,unknown?0:i);
                    Include.Enabled=!unknown;
                    EventHandler select=delegate
                    {
                        Include.Enabled=!unknown || mode.SelectedIndex>0;
                        Include.Checked=Include.Enabled;
                    };
                    mode.SelectedIndexChanged+=select;
                    mode.SelectionRepeated+=select;
                    row.Controls.Add(mode);
                    read=delegate
                    {
                        int index=mode.SelectedIndex-(unknown?1:0);
                        if(index<0)throw new InvalidOperationException("Выберите значение для «"+spec.Name+"».");
                        string name=spec.Choices[index];
                        return toggle?(object)(name=="on"):name;
                    };
                }
                else if(spec.Step>0)
                {
                    decimal initial=Number(state,"value",spec.Min);
                    int max=(int)Decimal.Floor((spec.Max-spec.Min)/spec.Step);
                    int index=Degrees((Math.Min(spec.Max,Math.Max(spec.Min,initial))-spec.Min)/spec.Step,max);
                    var value=new MediaSlider("",0,max,index,229);
                    value.AccessibleName=spec.Name;
                    bool unknown=Number(state,"value",decimal.MinValue)==decimal.MinValue;
                    value.Formatter=i=>unknown && !Include.Checked?"Задайте значение":(spec.Min+i*spec.Step).ToString("0.###")+" "+spec.Unit;
                    value.AccessibleDescription=value.Formatter(index);
                    Include.CheckedChanged+=delegate{value.AccessibleDescription=value.Formatter(value.Value);value.Invalidate();};
                    value.ValueChanged+=delegate{Include.Checked=true;};
                    row.Controls.Add(value);
                    read=()=>spec.Min+value.Value*spec.Step;
                }
                else
                {
                    bool hsv=spec.Instance=="hsv";
                    var v=Nested(state,"value");
                    int h=Degrees(Number(v,"h",30),359),s=Degrees(Number(v,"s",100),100),b=Degrees(Number(v,"v",100),100);
                    if(!hsv)
                    {
                        var c=Color.FromArgb(unchecked((int)0xff000000)|Degrees(Number(state,"value",16777215),0xffffff));
                        int max=Math.Max(c.R,Math.Max(c.G,c.B)),min=Math.Min(c.R,Math.Min(c.G,c.B));
                        h=(int)Math.Round(c.GetHue())%360;
                        b=(int)Math.Round(max*100.0/255);
                        s=max==0?0:(int)Math.Round((max-min)*100.0/max);
                    }
                    var hue=new MediaSlider("Тон",0,359,h,137,"°");
                    var sat=new MediaSlider("Цвет",0,100,s,148," %"){AccessibleName="Насыщенность"};
                    var level=new MediaSlider("Свет",0,100,b,137," %"){AccessibleName="Яркость цвета"};
                    var swatch=new Panel{Width=229,Height=27,Margin=new Padding(5,6,5,4)};
                    swatch.Paint+=(sender,e)=>MediaStyle.Pill(e.Graphics,new Rectangle(1,1,swatch.Width-2,swatch.Height-2),
                        swatch.Height/2,FromHsv(hue.Value,sat.Value,level.Value),MediaStyle.Edge);
                    row.Controls.Add(swatch);
                    row.SetFlowBreak(swatch,true);
                    foreach(var channel in new[]{hue,sat,level})
                    {
                        row.Controls.Add(channel);
                        channel.ValueChanged+=delegate{swatch.Invalidate();Include.Checked=true;};
                    }
                    read=delegate
                    {
                        if(hsv)return new Row{{"h",hue.Value},{"s",sat.Value},{"v",level.Value}};
                        return FromHsv(hue.Value,sat.Value,level.Value).ToArgb()&0xffffff;
                    };
                }
                row.SetFlowBreak(row.Controls[row.Controls.Count-1],true);
            }
            internal Change GetChange()
            {
                return new Change(Spec.Type,Spec.Instance,read());
            }
        }
    }
}
