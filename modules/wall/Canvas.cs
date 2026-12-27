using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

partial class Tool
{
    sealed class Canvas : Form
    {
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc,IntPtr resource);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr resource);
        [DllImport("gdi32.dll")] static extern int SetTextColor(IntPtr dc,int color);
        [DllImport("gdi32.dll")] static extern int SetBkColor(IntPtr dc,int color);
        [DllImport("gdi32.dll")] static extern int SetBkMode(IntPtr dc,int mode);
        [DllImport("gdi32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
        static extern bool ExtTextOutW(IntPtr dc,int x,int y,int options,ref RECT clip,[In]char[] line,int count,[In]int[] advances);

        internal readonly Playback Player;
        readonly Scene scene;
        readonly Font face;
        readonly StringFormat layout=StringFormat.GenericTypographic;
        readonly SolidBrush brush;
        readonly int step;
        bool gdiplus;
        IntPtr hfont;
        char[] row;
        int[] advances;
        public double due;
        internal long LastFrame=-1;
        public double phase;
        internal int Mode;
        public Canvas(Scene settings)
        {
            scene=settings;
            Player=new Playback(scene,Environment.TickCount);
            Mode=Player.Current(DateTime.Now);
            FormBorderStyle=FormBorderStyle.None;
            ShowInTaskbar=false;
            DoubleBuffered=true;
            StartPosition=FormStartPosition.Manual;
            BackColor=Color.FromArgb(22,24,28);
            face=new Font(scene.FontName,scene.Size,FontStyle.Regular,GraphicsUnit.Pixel);
            brush=new SolidBrush(scene.InkColor);
            step=Math.Max(5,(int)Math.Ceiling(face.Size*.61));
            if(Environment.OSVersion.Platform==PlatformID.Win32NT)
            {
                try {hfont=face.ToHfont();}
                catch(ExternalException){gdiplus=true;}
            }
        }
        protected override bool ShowWithoutActivation { get {return true;} }
        void RowAt(int y,Size size)
        {
            double v=(y-size.Height*.5)*.013;
            for(int i=0;i<row.Length;i++)
            {
                double u=(i*step-size.Width*.5)*.013;
                row[i]=scene.Glyphs[Brightness(Mode,i,u,v,phase,scene.Glyphs.Length)];
            }
        }
        // One GDI call per row, with explicit cell spacing so substituting
        // a missing or proportional font cannot shift successive columns.
        bool PaintRows(Graphics g,Size size)
        {
            if(gdiplus || hfont==IntPtr.Zero)return false;
            IntPtr dc=g.GetHdc();
            try
            {
                IntPtr old=SelectObject(dc,hfont);
                if(old==IntPtr.Zero || old==(IntPtr)(-1))return false;
                int color=SetTextColor(dc,ColorTranslator.ToWin32(brush.Color));
                int clear=SetBkColor(dc,ColorTranslator.ToWin32(BackColor));
                int background=SetBkMode(dc,1);
                try
                {
                    if(color==-1 || clear==-1 || background==0)return false;
                    var bounds=new RECT{r=size.Width,b=size.Height};
                    const int opaque=2;
                    for(int y=0;y<size.Height;y+=scene.Size+3)
                    {
                        RowAt(y,size);
                        if(!ExtTextOutW(dc,0,y,y==0?opaque:0,ref bounds,row,row.Length,advances))return false;
                    }
                    return true;
                }
                finally
                {
                    if(background!=0)SetBkMode(dc,background);
                    if(clear!=-1)SetBkColor(dc,clear);
                    if(color!=-1)SetTextColor(dc,color);
                    SelectObject(dc,old);
                }
            }
            finally{g.ReleaseHdc(dc);}
        }
        public void Draw(Graphics g,Size size)
        {
            if(size.Width<1 || size.Height<1)return;
            int cols=Math.Min(4096,size.Width/step+1);
            if(row==null || row.Length!=cols)
            {
                row=new char[cols];advances=new int[cols];
                for(int i=0;i<cols;i++)advances[i]=step;
            }
            bool painted;
            try {painted=PaintRows(g,size);}
            catch(ExternalException){painted=false;}
            if(!painted)
            {
                gdiplus=true;
                g.Clear(BackColor);
                for(int y=0;y<size.Height;y+=scene.Size+3)
                {
                    RowAt(y,size);
                    g.DrawString(new string(row),face,brush,0,y,layout);
                }
            }
            if(scene.Clock)PaintClock(g,size);
        }
        void PaintClock(Graphics g,Size size)
        {
            float px=Math.Min(116,Math.Min(size.Width*.12f,size.Height*.18f));
            if(px<12)return;
            DateTime now=DateTime.Now;
            Rectangle card=new Rectangle((int)(size.Width*.5f-2.18f*px),(int)(size.Height*.5f-px),(int)(px*4.36),(int)(px*2));
            using(var time=new Font("Segoe UI",px,FontStyle.Bold,GraphicsUnit.Pixel))
            using(var date=new Font("Segoe UI",Math.Max(9,px*.30f),GraphicsUnit.Pixel))
            using(var format=new StringFormat{Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center})
            {
                g.SmoothingMode=SmoothingMode.AntiAlias;
                MediaStyle.Pill(g,card,(int)(px*.27),Color.FromArgb(232,BackColor),brush.Color);
                g.DrawString(now.ToString("HH:mm"),time,Brushes.White,
                    new RectangleF(card.X,card.Y,card.Width,px*1.35f),format);
                g.DrawString(now.ToString("ddd, d MMMM",System.Globalization.CultureInfo.GetCultureInfo("ru-RU")),date,Brushes.White,
                    new RectangleF(card.X,card.Y+px*1.24f,card.Width,px*.55f),format);
            }
        }
        protected override void OnPaintBackground(PaintEventArgs e) {}
        protected override void OnPaint(PaintEventArgs e){Draw(e.Graphics,ClientSize);}
        protected override void Dispose(bool disposing)
        {
            if(disposing)
            {
                if(hfont!=IntPtr.Zero){DeleteObject(hfont);hfont=IntPtr.Zero;}
                layout.Dispose();
                if(face!=null)face.Dispose();
                if(brush!=null)brush.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
