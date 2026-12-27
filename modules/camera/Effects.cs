using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

// Privacy is latched. Neither brighter frames nor loss of the device can restore video.
sealed class CoverGesture
{
    int dark, clear;
    public void Reset()
    {
        dark = clear = 0;
    }
    public bool Covered(Bitmap frame)
    {
        int count = 0;
        for (int y = 1; y < 16; y += 2)
            for (int x = 1; x < 16; x += 2)
            {
                var v = frame.GetPixel(x * frame.Width / 16, y * frame.Height / 16);
                if (v.R * 3 + v.G * 6 + v.B < 180)
                    count++;
            }
        if (count < 30)
            clear = Math.Min(4, clear + 1);
        dark = count >= 60 && clear == 4 ? dark + 1 : 0;
        if (dark < 5)
            return false;
        Reset();
        return true;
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
