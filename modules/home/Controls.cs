using System;
using System.IO;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;
using Row=System.Collections.Generic.Dictionary<string,object>;

partial class Tool
{
    sealed class Tile : Button
    {
        bool over;
        readonly string title,where,subtitle;
        readonly bool favourite,active;
        public Tile(Target data,bool star,Action show)
        {
            title=data.Name;
            where=data.Location.Length==0?data.Camera?"Камера":"Устройство":data.Location;
            subtitle=data.Status;
            favourite=star;active=State(Switch(data.Data))==true;
            AccessibleName=where+" · "+title;
            AccessibleDescription=subtitle;
            DoubleBuffered=true;
            AutoSize=false;
            Size=new Size(255,98);Margin=new Padding(5);
            FlatStyle=FlatStyle.Flat;FlatAppearance.BorderSize=0;
            Cursor=Cursors.Hand;
            MouseEnter+=delegate{over=true;Invalidate();};
            MouseLeave+=delegate{over=false;Invalidate();};
            Click+=delegate{show();};
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g=e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode=SmoothingMode.AntiAlias;
            int pad=Math.Max(8,Height/7);
            bool highlight=Enabled && (over || Focused && ShowFocusCues);
            MediaStyle.Pill(g,new Rectangle(1,1,Width-3,Height-3),pad,MediaStyle.Field,
                highlight?MediaStyle.Accent:MediaStyle.Edge);
            int h=Height/4;
            int w=Width-2*pad;
            MediaStyle.Draw(g,where,Font,new Rectangle(pad,Height/11,w-(favourite?h:0),h),MediaStyle.Sub);
            if(favourite)
            {
                var points=new PointF[10];
                for (int i=0;i<points.Length;i++)
                {
                    double a=i*Math.PI/5-Math.PI/2;
                    double radius=h*(i%2==0?.38:.18);
                    points[i]=new PointF(Width-pad-h/2+(float)(radius*Math.Cos(a)),Height*.215f+(float)(radius*Math.Sin(a)));
                }
                using(var brush=new SolidBrush(MediaStyle.Accent))g.FillPolygon(brush,points);
            }
            using(var font=new Font(Font,FontStyle.Bold))
                MediaStyle.Draw(g,title,font,new Rectangle(pad,Height*36/100,w,h),Enabled?MediaStyle.Text:MediaStyle.Sub);
            MediaStyle.Draw(g,subtitle,Font,new Rectangle(pad,Height*64/100,w,h),
                active && Enabled?MediaStyle.Accent:MediaStyle.Sub);
        }
    }

    sealed class Details : Orbit
    {
        readonly Target target;
        readonly Adjustment[] list;
        readonly Button star;
        readonly MediaButton apply;
        readonly MediaChoice settings=new MediaChoice("Параметр",375),mode=new MediaChoice("Значение",375);
        readonly MediaSlider hue=new MediaSlider("Оттенок",0,359,30,375,"°"),
            saturation=new MediaSlider("Насыщенность",0,100,100,375," %"),
            brightness=new MediaSlider("Яркость",0,100,100,375," %");
        readonly Panel swatch=new Panel{Width=375,Height=19,Margin=new Padding(5,2,5,4)};
        readonly Label info=MediaStyle.Label("",375,50);
        readonly MediaPage body=new MediaPage();
        MediaSlider value;
        public Command Result;
        void Finish(Command command)
        {
            Result=command;
            DialogResult=DialogResult.OK;
        }
        static int Degrees(decimal value,int high)
        {
            return (int)Math.Max(0,Math.Min(high,Math.Round(value)));
        }
        public Details(Target item,bool marked,Func<bool> toggle)
        {
            target=item;
            Text="sTools · "+item.Name;
            StartPosition=FormStartPosition.CenterParent;
            ShowInTaskbar=false;
            Size=new Size(455,548);MinimumSize=new Size(454,385);
            var view=body.Body.Controls;
            view.Add(MediaStyle.Label(item.Title,375,49));
            view.Add(MediaStyle.Label(item.Status,375));
            if(item.Group)view.Add(MediaStyle.Label("Команда применяется ко всей группе · "+item.Members.Length,375));
            if(item.Camera)view.Add(MediaStyle.Label("Видеопоток камеры требует отдельного доступа Яндекса. Здесь доступны функции IoT.",375,58));
            var readings=Properties(item.Data).ToArray();
            if(readings.Length>1)
                foreach(string text in readings.Skip(1)) view.Add(MediaStyle.Label(text,375));
            if(item.Scenario)
                view.Add(new MediaButton("Запустить сценарий",375,()=>Finish(Command.Scenario(item.Id)),true)
                    {Enabled=Available(item.Data)});
            var power=Switch(item.Data);
            bool controllable=!item.Group || item.Members.Length>0 && item.Members.Length<=500;
            if (power!=null && !item.Scenario && controllable)
            {
                bool? active=State(power);
                view.Add(new MediaButton("Включить",184,()=>Finish(Command.Action(item,Power,"on",true)),true)
                    {Enabled=active!=true});
                view.Add(new MediaButton("Выключить",184,()=>Finish(Command.Action(item,Power,"on",false)))
                    {Enabled=active!=false});
            }
            list=controllable?AvailableSettings(item.Data).ToArray():new Adjustment[0];
            if(list.Length>0)
            {
                settings.Set(list,0);
                settings.SelectedIndexChanged+=delegate{SelectSetting();};
                view.Add(MediaStyle.Label("Параметры",375));
                view.Add(settings);
                view.Add(mode);
                view.Add(hue);view.Add(saturation);view.Add(brightness);view.Add(swatch);
                swatch.Paint+=(s,e)=>MediaStyle.Pill(e.Graphics,new Rectangle(1,1,swatch.Width-2,swatch.Height-2),
                    swatch.Height/2,FromHsv(hue.Value,saturation.Value,brightness.Value),MediaStyle.Edge);
                foreach(var channel in new[]{hue,saturation,brightness})
                    channel.ValueChanged+=delegate{swatch.Invalidate();};
                apply=new MediaButton("Применить",375,Submit,true);
                view.Add(apply);
                SelectSetting();
            }
            view.Add(info);
            var commands=MediaStyle.Row();
            commands.Dock=DockStyle.Bottom;
            star=new MediaButton(marked?"Убрать из избранного":"В избранное",244,delegate{
                try {star.Text=toggle()?"Убрать из избранного":"В избранное";}
                catch(Exception ex){info.Text="Не сохранено. "+ex.Message;}
            });
            var close=new MediaButton("Закрыть",127,delegate{DialogResult=DialogResult.Cancel;});
            commands.Controls.AddRange(new Control[]{star,close});
            CancelButton=close;
            Controls.AddRange(new Control[]{body,commands});
        }
        void SelectSetting()
        {
            var choice=list[settings.SelectedIndex];
            var state=choice.State;
            bool colour=choice.Instance=="hsv" || choice.Instance=="rgb";
            hue.Visible=saturation.Visible=brightness.Visible=swatch.Visible=colour;
            mode.Visible=choice.Choices!=null;
            if(value!=null)
            {
                body.Body.Controls.Remove(value);
                value.Dispose();
                value=null;
            }
            if (choice.Choices!=null)
            {
                string selected=choice.Type==ToggleType?(Object.Equals(Value(state,"value"),true)?"on":"off"):Field(state,"value");
                mode.Set(choice.Labels,Array.IndexOf(choice.Choices,selected));
            }
            else if(choice.Step>0)
            {
                decimal initial=Number(state,"value",choice.Min);
                int max=(int)Decimal.Floor((choice.Max-choice.Min)/choice.Step);
                int index=Degrees((Math.Min(choice.Max,Math.Max(choice.Min,initial))-choice.Min)/choice.Step,max);
                value=new MediaSlider(choice.Name,0,max,index,settings.Width);
                value.Height=Math.Max(38,settings.Height*46/34);
                value.Formatter=i=>(choice.Min+i*choice.Step).ToString("0.###")+" "+choice.Unit;
                body.Body.Controls.Add(value);
                body.Body.Controls.SetChildIndex(value,body.Body.Controls.IndexOf(apply));
            }
            else if(colour)
            {
                if(choice.Instance=="hsv")
                {
                    var colourState=Nested(state,"value");
                    hue.Value=Degrees(Number(colourState,"h",30),359);
                    saturation.Value=Degrees(Number(colourState,"s",100),100);
                    brightness.Value=Degrees(Number(colourState,"v",100),100);
                }
                else
                {
                    var current=Color.FromArgb(unchecked((int)0xff000000)|Degrees(Number(state,"value",16777215),0xffffff));
                    int max=Math.Max(current.R,Math.Max(current.G,current.B));
                    int min=Math.Min(current.R,Math.Min(current.G,current.B));
                    hue.Value=(int)Math.Round(current.GetHue());
                    brightness.Value=(int)Math.Round(max*100.0/255);
                    saturation.Value=max==0?0:(int)Math.Round((max-min)*100.0/max);
                }
                swatch.Invalidate();
            }
            info.Text=choice.Step>0?"От "+choice.Min+" до "+choice.Max+" "+choice.Unit+" · шаг "+choice.Step:"";
        }
        void Submit()
        {
            var choice=list[settings.SelectedIndex];
            object selected;
            if(choice.Choices!=null)
            {
                string name=choice.Choices[mode.SelectedIndex];
                selected=choice.Type==ToggleType?(object)(name=="on"):name;
            }
            else if(value!=null)selected=choice.Min+value.Value*choice.Step;
            else if(choice.Instance=="hsv")
                selected=new {h=hue.Value,s=saturation.Value,v=brightness.Value};
            else selected=FromHsv(hue.Value,saturation.Value,brightness.Value).ToArgb()&0xffffff;
            Finish(Command.Action(target,choice.Type,choice.Instance,selected));
        }
    }
}
