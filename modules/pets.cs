using System;
using System.IO;
using System.Drawing;
using System.Windows.Forms;
class Tool : Orbit
{
    Image pet;
    int frame;
    bool follow = true;
    protected override bool ShowWithoutActivation
    {
        get {
            return true;
        }
    }
    protected override CreateParams CreateParams
    {
        get {
            var p = base.CreateParams;
            p.ExStyle |= 0x80020;
            return p;
        }
    }
    protected override void StartModule()
    {
        FormBorderStyle = FormBorderStyle.None;
        BackColor = TransparencyKey = Color.Magenta;
        DoubleBuffered = true;
        TopMost = true;
        ShowInTaskbar = false;
        Size = new Size(96, 96);
        Hotkey(Keys.P, delegate { follow = !follow; });
        Show();
        Every(65, delegate {
            if (follow)
            {
                var p = Cursor.Position;
                var a = Screen.FromPoint(p).WorkingArea;
                int x = Math.Max(a.Left, Math.Min(a.Right - Width, p.X + 25)),
                    y = Math.Max(a.Top, Math.Min(a.Bottom - Height, p.Y + 16));
                Left += (x - Left) / 4;
                Top += (y - Top) / 4;
            }
            frame = (frame + 1) % 64;
            Invalidate();
        });
    }
    protected override void Open()
    {
        using (var picker =
                   new OpenFileDialog { Title = "Питомец · PNG или лист Codex Pets 8 × 9", Filter = "PNG|*.png" })
        {
            if (picker.ShowDialog() != DialogResult.OK)
                return;
            using (var img = Image.FromFile(picker.FileName))
            {
                if (img.Width > 4096 || img.Height > 4096)
                    throw new IOException("Слишком большой файл");
                var next = new Bitmap(img);
                if (pet != null)
                    pet.Dispose();
                pet = next;
            }
        }
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        int bob = (int)(3 * Math.Sin(frame * Math.PI / 12));
        if (pet != null)
        {
            int w = pet.Width, h = pet.Height;
            bool sheet = w % 8 == 0 && h % 9 == 0 && w >= 768 && h >= 864;
            int col = sheet ? (frame / 2) % 6 : 0;
            if (sheet)
            {
                w /= 8;
                h /= 9;
            }
            e.Graphics.DrawImage(pet, new Rectangle(4, 4 + bob, 86, 86), new Rectangle(col * w, 0, w, h),
                                 GraphicsUnit.Pixel);
            return;
        }
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TranslateTransform(0, bob);
        using (var fur = new SolidBrush(Accent))
        {
            g.FillPolygon(fur, new[] { new Point(17, 45), new Point(15, 13), new Point(41, 32), new Point(59, 32),
                                       new Point(80, 13), new Point(77, 47) });
            g.FillEllipse(fur, 13, 28, 69, 55);
        }
        g.FillEllipse(Brushes.Black, 32, 49, 6, 9);
        g.FillEllipse(Brushes.Black, 56, 49, 6, 9);
        g.FillEllipse(Brushes.White, 43, 60, 8, 5);
    }
    protected override void StopModule()
    {
        if (pet != null)
            pet.Dispose();
    }
}
