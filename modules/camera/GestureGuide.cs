using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

// Show the hard-to-distinguish finger positions even while the camera is off.
sealed class GesturePairGuide : Control
{
    internal GesturePairGuide(int width)
    {
        DoubleBuffered=true;
        ResizeRedraw=true;
        TabStop=false;
        AccessibleRole=AccessibleRole.Graphic;
        AccessibleName="Тшш и коза";
        AccessibleDescription="Палец вертикально у губ. Для знака козы выпрямите указательный палец и мизинец.";
        Size=new Size(width,97);
        Margin=new Padding(3,0,5,9);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        if(Width<100 || Height<45)return;
        var g=e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode=SmoothingMode.AntiAlias;
        int d=Height;
        MediaStyle.Pill(g,new Rectangle(1,1,Width-3,d-3),Math.Max(4,d/7),MediaStyle.Field,MediaStyle.Edge);
        using(var divider=new Pen(MediaStyle.Edge,Math.Max(1f,d/85f)))
            g.DrawLine(divider,Width/2,d/6,Width/2,d-d/6);
        for(int i=0;i<2;i++)
        {
            int left=i*Width/2,w=Width/2,side=Math.Min(w/2,d*42/97);
            GestureSymbol.Draw(g,i==0?Pose.Shush:Pose.Horns,
                new Rectangle(left+(w-side)/2,d/12,side,side),MediaStyle.Accent);
            int top=d*54/97;
            var text=new Rectangle(left+4,top,w-8,d-top-3);
            TextRenderer.DrawText(g,i==0?"Палец у губ\nвертикально":"Указательный\nи мизинец",Font,
                text,MediaStyle.Text,TextFormatFlags.HorizontalCenter|TextFormatFlags.NoPrefix|TextFormatFlags.EndEllipsis);
        }
    }
}

