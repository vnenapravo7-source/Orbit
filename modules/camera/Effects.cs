using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

// Require a bright baseline, a fast transition to a uniformly covered lens,
// then a fresh baseline before another command. Wall time determines the hold
// at any camera FPS. A bright frame alone can never reveal the video.
sealed class CoverGesture
{
    internal int HoldMs=475;
    long stable=-1,dark=-1,last=-1,previousClear=-1;
    int clearSamples,darkSamples;
    bool armed;
    double baseline;
    public void Reset()
    {
        stable=dark=last=previousClear=-1;
        armed=false;
        clearSamples=darkSamples=0;
        baseline=0;
    }
    public bool Covered(Bitmap frame)
    {
        double progress,confidence;
        return Covered(frame,last<0?0:last+120,out progress,out confidence);
    }
    public bool Covered(Bitmap frame,long now,out double progress,out double confidence)
    {
        progress=confidence=0;
        if(last>=0 && (now<last || now-last>440))Reset();
        last=now;
        int dim=0,red=0;
        double luma=0,squares=0;
        for(int y=1;y<16;y+=2)
            for(int x=1;x<16;x+=2)
            {
                var pixel=frame.GetPixel(x*frame.Width/16,y*frame.Height/16);
                double value=(pixel.R*3+pixel.G*6+pixel.B)/10.0;
                luma+=value;
                squares+=value*value;
                if(value<23)dim++;
                if(pixel.R>pixel.G*1.6 && pixel.R>pixel.B*1.8 && value<64)red++;
            }
        luma/=64;
        double variance=squares/64-luma*luma;
        bool covered=armed && luma<baseline*.57 &&
            (dim>=60 && variance<95 || red>=58 && variance<90);
        if(covered)
        {
            stable=-1;
            clearSamples=0;
            if(dark<0)
            {
                if(now-previousClear>510){armed=false;return false;}
                dark=now;
            }
            darkSamples++;
            confidence=Math.Max(dim,red)/64.0;
            progress=Math.Max(.01,Math.Min(1,(now-dark)/(double)Math.Max(250,Math.Min(2500,HoldMs))));
            if(progress<1 || darkSamples<4)return false;
            Reset();
            return true;
        }
        dark=-1;
        darkSamples=0;
        if(dim<34 && red<50 && (luma>=36 || luma>=26 && variance>=100))
        {
            if(stable<0)stable=now;
            previousClear=now;
            baseline=clearSamples==0?luma:baseline*.86+luma*.14;
            clearSamples=Math.Min(60,clearSamples+1);
            if(now-stable>=255 && clearSamples>=4)armed=true;
        }
        else
        {
            stable=-1;
            clearSamples=0;
            if(now-previousClear>510)armed=false;
        }
        return false;
    }
    public static Bitmap Transform(Bitmap input, bool mirror, int rotation, int zoom, bool light)
    {
        if (mirror)
            input.RotateFlip(RotateFlipType.RotateNoneFlipX);
        if (rotation != 0)
            input.RotateFlip((RotateFlipType)(rotation % 4));
        int w = input.Width, h = input.Height;
        int cw = Math.Max(1, w * 100 / zoom), ch = Math.Max(1, h * 100 / zoom);
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp)) using (var options = new ImageAttributes())
        {
            options.SetWrapMode(WrapMode.TileFlipXY);
            if (light)
                options.SetGamma(1.55f);
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.DrawImage(input, new Rectangle(0, 0, w, h), (w - cw) / 2, (h - ch) / 2, cw, ch, GraphicsUnit.Pixel,
                        options);
        }
        return bmp;
    }
}

