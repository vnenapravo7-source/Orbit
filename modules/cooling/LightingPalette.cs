using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;

sealed class LightingPalette : Panel
{
    static readonly int[] colors={0xfff1dc,0xf5bd4a,0xff754f,0xee4e6d,0xc45de0,0x8959e9,
        0x5278ef,0x37b5f6,0x43d2cd,0x36b98a,0x84b848,0xffffff};
    readonly ToneField plane,hueBar;
    readonly Swatch preview;
    readonly TextBox hex;
    readonly Swatch[] choices;
    double hue,saturation,value;
    Color selected;
    bool updating;

    internal event Action<Color> Changed;

    internal LightingPalette(Color initial)
    {
        Size=new Size(292,245);
        Margin=new Padding(8,5,8,7);
        var heading=MediaStyle.Label("Цвет",270,26);
        heading.Location=new Point(0,0);
        plane=new ToneField(this,false){Bounds=new Rectangle(4,32,280,103)};
        hueBar=new ToneField(this,true){Bounds=new Rectangle(4,144,280,19)};
        hex=new TextBox {Width=101,MaxLength=7,AccessibleName="Цвет в формате HEX"};
        var hexField=new MediaInput(hex){Location=new Point(48,198)};
        preview=new Swatch(initial){Bounds=new Rectangle(4,199,36,32),TabStop=false,AccessibleName="Выбранный цвет"};
        choices=new Swatch[colors.Length];
        for(int i=0;i<colors.Length;i++)
        {
            var choice=new Swatch(FromRgb(colors[i])){Bounds=new Rectangle(4+i*23,172,21,21)};
            choices[i]=choice;
            choice.Click+=delegate {SetColor(choice.Value);};
            Controls.Add(choice);
        }
        Controls.AddRange(new Control[]{heading,plane,hueBar,hexField,preview});
        hex.TextChanged+=delegate
        {
            Color parsed;
            if(!updating && TryHex(hex.Text,out parsed))SelectColor(parsed,false);
        };
        hex.Leave+=delegate {WriteHex();};
        hex.KeyDown+=delegate(object sender,KeyEventArgs e)
        {
            if(e.Control && e.KeyCode==Keys.A)
            {
                hex.SelectAll();
                e.SuppressKeyPress=true;
                return;
            }
            if(e.KeyCode!=Keys.Enter)return;
            WriteHex();
            e.SuppressKeyPress=true;
        };
        SelectColor(initial,true);
    }

    static Color FromRgb(int rgb) { return Color.FromArgb(unchecked((int)0xff000000)|rgb); }

    internal static bool TryHex(string input,out Color color)
    {
        color=Color.Empty;
        string text=(input??"").Trim();
        if(text.StartsWith("#",StringComparison.Ordinal))text=text.Substring(1);
        int rgb;
        if(text.Length!=6 || !Int32.TryParse(text,NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out rgb))return false;
        color=FromRgb(rgb);
        return true;
    }

    internal static Color FromHsv(double hue,double saturation,double value)
    {
        double sector=(hue%360)/60;
        double chroma=value*saturation;
        double x=chroma*(1-Math.Abs(sector%2-1));
        double baseValue=value-chroma;
        switch((int)sector)
        {
            case 0:return Color.FromArgb(Byte(baseValue+chroma),Byte(baseValue+x),Byte(baseValue));
            case 1:return Color.FromArgb(Byte(baseValue+x),Byte(baseValue+chroma),Byte(baseValue));
            case 2:return Color.FromArgb(Byte(baseValue),Byte(baseValue+chroma),Byte(baseValue+x));
            case 3:return Color.FromArgb(Byte(baseValue),Byte(baseValue+x),Byte(baseValue+chroma));
            case 4:return Color.FromArgb(Byte(baseValue+x),Byte(baseValue),Byte(baseValue+chroma));
            default:return Color.FromArgb(Byte(baseValue+chroma),Byte(baseValue),Byte(baseValue+x));
        }
    }

    static int Byte(double value){return (int)Math.Round(value*255);}
    internal void SetColor(Color color){SelectColor(color,true);}

    void SelectColor(Color color,bool refreshHex)
    {
        int max=Math.Max(color.R,Math.Max(color.G,color.B)), min=Math.Min(color.R,Math.Min(color.G,color.B));
        value=max/255.0;
        saturation=max==0?0:(double)(max-min)/max;
        if(saturation>0)hue=color.GetHue();
        ApplyColor(color,refreshHex);
    }

    void ApplyColor(Color color,bool refreshHex)
    {
        bool changed=selected!=color;
        selected=color;
        preview.Value=color;
        foreach(var choice in choices)
        {
            choice.Highlighted=choice.Value.ToArgb()==color.ToArgb();
            choice.Invalidate();
        }
        if(refreshHex)WriteHex();
        plane.Invalidate();hueBar.Invalidate();
        if(changed && Changed!=null)Changed(color);
    }

    void WriteHex()
    {
        updating=true;
        hex.Text="#"+(selected.ToArgb()&0xffffff).ToString("X6");
        updating=false;
    }

    sealed class Swatch : MediaButton
    {
        Color color;
        internal Color Value {get{return color;}set{color=value;Invalidate();}}
        internal Swatch(Color color):base("",36)
        {
            Value=color;
            AccessibleName="Цвет #"+(color.ToArgb()&0xffffff).ToString("X6");
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g=e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode=SmoothingMode.AntiAlias;
            bool selected=Highlighted || Focused && ShowFocusCues;
            MediaStyle.Pill(g,new Rectangle(1,1,Width-3,Height-3),6,color,MediaStyle.Edge);
            if(selected)
            {
                var outline=new Rectangle(3,3,Width-7,Height-7);
                using(var path=MediaStyle.Round(outline,4))
                using(var pen=new Pen(color.GetBrightness()>.53?Color.Black:Color.White,1.5f))
                    g.DrawPath(pen,path);
            }
        }
    }

    sealed class ToneField : Control
    {
        readonly LightingPalette palette;
        readonly bool hueOnly;
        Rectangle Well{get{return new Rectangle(4,4,Math.Max(1,Width-8),Math.Max(1,Height-8));}}
        internal ToneField(LightingPalette palette,bool hueOnly)
        {
            this.palette=palette;this.hueOnly=hueOnly;
            AccessibleName=hueOnly?"Оттенок":"Насыщенность и яркость цвета";
            AccessibleRole=AccessibleRole.Slider;
            TabStop=true;Cursor=Cursors.Cross;
            SetStyle(ControlStyles.Selectable|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,true);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g=e.Graphics;
            Rectangle area=Well;
            using(var shape=MediaStyle.Round(area,hueOnly?5:8))
            {
                var state=g.Save();
                g.SetClip(shape);
                if(hueOnly)
                {
                    using(var brush=new LinearGradientBrush(area,Color.Red,Color.Red,LinearGradientMode.Horizontal))
                    {
                        brush.InterpolationColors=new ColorBlend{Colors=new[]{Color.Red,Color.Yellow,Color.Lime,
                            Color.Cyan,Color.Blue,Color.Magenta,Color.Red},Positions=new[]{0f,1f/6,2f/6,3f/6,4f/6,5f/6,1f}};
                        g.FillRectangle(brush,area);
                    }
                }
                else
                {
                    using(var brush=new LinearGradientBrush(area,Color.White,FromHsv(palette.hue,1,1),LinearGradientMode.Horizontal))
                        g.FillRectangle(brush,area);
                    using(var shade=new LinearGradientBrush(area,Color.FromArgb(0,0,0,0),Color.Black,LinearGradientMode.Vertical))
                        g.FillRectangle(shade,area);
                }
                g.Restore(state);
                using(var pen=new Pen(Focused && ShowFocusCues?MediaStyle.Accent:MediaStyle.Edge))g.DrawPath(pen,shape);
            }
            float x=area.Left+(float)((hueOnly?palette.hue/360:palette.saturation)*(area.Width-1));
            float y=hueOnly?area.Top+area.Height/2f:area.Top+(float)((1-palette.value)*(area.Height-1));
            g.SmoothingMode=SmoothingMode.AntiAlias;
            using(var outer=new Pen(Color.Black,3))
            using(var inner=new Pen(Color.White,1.3f))
            {
                g.DrawEllipse(outer,x-4,y-4,8,8);
                g.DrawEllipse(inner,x-4,y-4,8,8);
            }
        }
        protected override bool IsInputKey(Keys key)
        {
            var direction=key&Keys.KeyCode;
            return direction==Keys.Left || direction==Keys.Right || direction==Keys.Up || direction==Keys.Down || base.IsInputKey(key);
        }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            double horizontal=e.KeyCode==Keys.Right?1:e.KeyCode==Keys.Left?-1:0;
            double vertical=e.KeyCode==Keys.Up?1:e.KeyCode==Keys.Down?-1:0;
            if(horizontal!=0 || vertical!=0)
            {
                if(hueOnly)palette.hue=(palette.hue+360+(horizontal+vertical)*(e.Shift?15:3))%360;
                else
                {
                    palette.saturation=Unit(palette.saturation+horizontal*.025);
                    palette.value=Unit(palette.value+vertical*.025);
                }
                UpdateColor();
                e.Handled=true;
            }
            base.OnKeyDown(e);
        }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if(e.Button!=MouseButtons.Left)return;
            Focus();
            Capture=true;
            Pick(e.Location);
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if(Capture && e.Button==MouseButtons.Left)Pick(e.Location);
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            if(e.Button==MouseButtons.Left)Capture=false;
            base.OnMouseUp(e);
        }
        protected override void OnGotFocus(EventArgs e){base.OnGotFocus(e);Invalidate();}
        protected override void OnLostFocus(EventArgs e){base.OnLostFocus(e);Invalidate();}
        void Pick(Point cursor)
        {
            Rectangle area=Well;
            double x=Unit((double)(cursor.X-area.Left)/Math.Max(1,area.Width-1));
            if(hueOnly)palette.hue=x*359.999;
            else
            {
                palette.saturation=x;
                palette.value=1-Unit((double)(cursor.Y-area.Top)/Math.Max(1,area.Height-1));
            }
            UpdateColor();
        }
        void UpdateColor(){palette.ApplyColor(FromHsv(palette.hue,palette.saturation,palette.value),true);}
        static double Unit(double value){return Math.Max(0,Math.Min(1,value));}
    }
}
