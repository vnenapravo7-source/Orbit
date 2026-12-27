using System;
using System.Drawing;

static class SphynxPlacement
{
    // Keep the paws on the same baseline when changing the model or the keyboard.
    // Startup passes a saved top left corner, not the size of the empty surface.
    public static Rectangle Fit(Rectangle area, Rectangle previous, Size size, bool keepBottom)
    {
        int x = previous.Left;
        int y = previous.Top;
        if (keepBottom)
        {
            y = previous.Bottom - size.Height;
            if (previous.Right == area.Right) x = area.Right - size.Width;
        }
        x = Math.Max(area.Left, Math.Min(area.Right - size.Width, x));
        y = Math.Max(area.Top, Math.Min(area.Bottom - size.Height, y));
        return new Rectangle(x, y, size.Width, size.Height);
    }
}
