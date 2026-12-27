using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Windows.Forms;

partial class Tool
{
    sealed class SkinMenu : ToolStripSystemRenderer
    {
        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {e.Graphics.Clear(MediaStyle.Field);}
        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {using(var p=new Pen(MediaStyle.Edge))e.Graphics.DrawRectangle(p,0,0,e.ToolStrip.Width-1,e.ToolStrip.Height-1);}
        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if(e.Item.Selected)MediaStyle.Pill(e.Graphics,new Rectangle(2,1,e.Item.Width-5,e.Item.Height-3),7,Surface,MediaStyle.Edge);
        }
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            var r=new Rectangle(Point.Empty,e.Item.Size);
            r.Inflate(-18,0);
            MediaStyle.Draw(e.Graphics,e.Text,e.TextFont,r,e.Item.Selected?MediaStyle.Accent:Ink);
            if(((ToolStripMenuItem)e.Item).Checked)using(var b=new SolidBrush(Accent))e.Graphics.FillEllipse(b,7,r.Height/2-3,6,6);
        }
        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e){e.ArrowColor=MediaStyle.Sub;base.OnRenderArrow(e);}
    }
    void Style(ToolStripDropDownMenu part)
    {
        part.ShowCheckMargin=part.ShowImageMargin=false;
        part.Renderer=new SkinMenu();
        part.Padding=new Padding(4);
        part.Font=Font;
        part.BackColor=MediaStyle.Field;
        part.ForeColor=Ink;
    }
    ToolStripMenuItem ActionItem(ToolStrip parent,string title,Action click,bool selected=false)
    {
        var item=new ToolStripMenuItem(title){Checked=selected,AutoSize=false,Width=204,Height=30,ForeColor=Ink,BackColor=MediaStyle.Field};
        if(click!=null)item.Click+=delegate{
            try{click();if(!loading&&!stopping){Apply();Save();}}
            catch(Exception e){Warn(e.Message);}
        };
        parent.Items.Add(item);
        return item;
    }
    ToolStrip Group(string name)
    {
        var item=ActionItem(menu,name,null);
        var child=(ToolStripDropDownMenu)item.DropDown;
        Style(child);
        return child;
    }
    protected override void Open()
    {
        if(!Visible){Show();Present();}
        if(menu.Visible)return;
        foreach(var old in menu.Items.Cast<ToolStripItem>().ToArray())old.Dispose();
        Style(menu);
        if(loading){ActionItem(menu,"Загрузка…",null).Enabled=false;menu.Show(Cursor.Position);return;}
        var wardrobe=Group("Модель");
        foreach(var pack in Wardrobe.Packs){
            string path=Path.Combine(Root,pack.Local);
            bool activeModel=options.Preset==pack.Local;
            ActionItem(wardrobe,pack.Title+" · 2D",()=>LoadSkin(path,false,false),activeModel&&!options.Model);
            if(pack.Model)ActionItem(wardrobe,pack.Title+" · 3D",()=>LoadSkin(path,true,false),activeModel&&options.Model);
        }
        foreach(string other in Directory.GetFiles(Root,"sphynx-*.json")
            .Where(f=>f!=config && !Wardrobe.Packs.Any(p=>p.Local==Path.GetFileName(f))).Take(8)){
            string path=other;
            ActionItem(wardrobe,Path.GetFileNameWithoutExtension(path).Substring(7),()=>LoadSkin(path,false,false),Path.GetFileName(path)==options.Preset);
        }
        var modes=Group("Занятие");
        string[] labels={"Печать","Прогулка","Вязание"};
        for(int i=0;i<labels.Length;i++){
            int mode=i;
            ActionItem(modes,labels[i],delegate{options.Motion=mode;options.Paused=false;tick=0;},options.Motion==i);
        }
        var settings=Group("Параметры");
        ActionItem(settings,"Клавиатура",()=>options.Keyboard=!options.Keyboard,options.Keyboard);
        ActionItem(settings,"Пропускать клики",()=>options.Through=!options.Through,options.Through);
        ActionItem(settings,"Увеличить",()=>options.Width+=25);
        ActionItem(settings,"Уменьшить",()=>options.Width-=25);
        int[] levels={100,75,50};
        ActionItem(settings,"Видимость · "+options.Alpha+"%",()=>options.Alpha=levels[(Array.IndexOf(levels,options.Alpha)+1)%3]);
        ActionItem(settings,"Импорт JSON…",Import);
        if(original!=null)ActionItem(settings,"Экспорт…",Export);
        if(failed)ActionItem(settings,"Вернуть пресеты",()=>Install(null));
        ActionItem(menu,options.Paused?"Продолжить":"Пауза",()=>options.Paused=!options.Paused);
        ActionItem(menu,"Скрыть",Hide);
        menu.Show(Cursor.Position);
    }
}
