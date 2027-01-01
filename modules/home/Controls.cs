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
        public Tile(Target data,bool star,Action show,Action<bool> setPower)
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
            var power=State(Switch(data.Data));
            if(power.HasValue && !data.Scenario)
            {
                var toggle=new MediaCheck("",38,power.Value) {
                    AccessibleName="Питание · "+title,AutoCheck=false,Height=27,TabStop=true
                };
                toggle.Click+=delegate{setPower(!power.Value);};
                Resize+=delegate{toggle.Location=new Point(Width-toggle.Width-9,Height-toggle.Height-5);};
                Controls.Add(toggle);
                toggle.Location=new Point(Width-toggle.Width-9,Height-toggle.Height-5);
            }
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
            MediaStyle.Draw(g,subtitle,Font,new Rectangle(pad,Height*64/100,w-(Controls.Count>0?42:0),h),
                active && Enabled?MediaStyle.Accent:MediaStyle.Sub);
        }
    }

}
