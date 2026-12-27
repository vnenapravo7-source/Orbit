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

// Opt-in motion shortcut, not a biometric classifier. Require three alternating
// excursions across the preview and ignore global exposure changes.
sealed class WaveGesture
{
    readonly int[] last = new int[24 * 12];
    long previous = -100, first, cooldown;
    int side, turns;
    public void Reset()
    {
        previous = -100;
        first = cooldown = side = turns = 0;
    }
    public bool Detect(Bitmap frame, long now)
    {
        if (now - previous < 65 || now < cooldown)
            return false;
        int changed = 0, sum = 0;
        for (int y = 0; y < 12; y++)
            for (int x = 0; x < 24; x++)
            {
                var pixel = frame.GetPixel((2*x+1) * frame.Width / 48, (2*y+1) * frame.Height / 24);
                int luma = (pixel.R*3 + pixel.G*6 + pixel.B) / 10;
                int at = y * 24 + x;
                if (Math.Abs(last[at] - luma) > 40)
                {
                    changed++;
                    sum += x;
                }
                last[at] = luma;
            }
        bool stale = previous < 0 || now - previous > 400;
        previous = now;
        if (stale || changed > 130 || now - first > 1800)
            side = turns = 0;
        if (stale || changed < 12 || changed > 130)
            return false;
        int next = sum < 9 * changed ? -1 : sum > 14 * changed ? 1 : 0;
        if (next == 0 || next == side) return false;
        if (side == 0) first = now;
        side = next;
        if (++turns < 4 || now - first < 350) return false;
        cooldown = now + 5000;
        turns = side = 0;
        return true;
    }
}
