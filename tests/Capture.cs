using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;

class CaptureChecks
{
    static void Check(bool success, string name)
    {
        if (!success) throw new Exception(name);
        Console.WriteLine("OK "+name);
    }
    static Mark Draw(Instrument kind, int x, int y, int x2, int y2)
    {
        return new Mark { Kind=kind, A=new Point(x,y), B=new Point(x2,y2), Color=Color.Red, Weight=3 };
    }
    static bool Different(Bitmap a,Bitmap b,Rectangle region)
    {
        for(int y=region.Top;y<region.Bottom;y++)
            for(int x=region.Left;x<region.Right;x++)
                if(a.GetPixel(x,y)!=b.GetPixel(x,y)) return true;
        return false;
    }
    [STAThread] static void Main()
    {
        using (var original=new Bitmap(320,200,PixelFormat.Format24bppRgb))
        {
            using(var g=Graphics.FromImage(original))
            {
                g.Clear(Color.White);
                for (int x=101;x<222;x+=2) g.DrawLine(Pens.Black,x,90,x,139);
            }
            using(var doc=new ShotDocument(original))
            {
                var blur=Draw(Instrument.Blur,222,140,100,90);
                doc.Commit(blur);
                int dark=doc.Canvas.GetPixel(151,115).R;
                Check(dark>85 && dark<175 && original.GetPixel(151,115).R==0, "blur blends neighbours without changing source");
                bool changedOutside=false;
                for(int y=0;y<original.Height;y++) for(int x=0;x<original.Width;x++)
                    if (!blur.Box.Contains(x,y) && doc.Canvas.GetPixel(x,y)!=original.GetPixel(x,y)) changedOutside=true;
                Check(!changedOutside,"blur contained in selection");
                doc.Undo();
                Check(!Different(original,doc.Canvas,doc.View),"undo restores original");
                doc.Redo();
                Check(doc.Canvas.GetPixel(151,115).R==dark,"redo blur");
                doc.Commit(Draw(Instrument.Arrow,20,20,85,20));
                Check(doc.Canvas.GetPixel(40,20).G<80,"horizontal arrow");
                doc.Commit(Draw(Instrument.Highlight,81,73,28,33));
                Check(doc.Canvas.GetPixel(43,54).G<250,"highlight reverse drag");
                doc.Commit(Draw(Instrument.Number,262,44,262,44));
                doc.Commit(Draw(Instrument.Number,262,92,262,92));
                Check(doc.NextNumber==3 && Different(original,doc.Canvas,new Rectangle(255,35,15,12)),"numbered marks");
                doc.Undo();
                Check(doc.NextNumber==2,"number undo");
                var text=Draw(Instrument.Text,12,150,12,150);
                text.Caption="Тест 123";
                doc.Commit(text);
                Check(!doc.CanRedo && Different(original,doc.Canvas,new Rectangle(12,150,140,50)),"text and redo invalidation");
                doc.Commit(Draw(Instrument.Crop,242,179,8,7));
                doc.Commit(Draw(Instrument.Crop,224,142,99,89));
                using (var result=doc.Export())
                using (var png=new MemoryStream())
                {
                    result.Save(png,ImageFormat.Png);
                    png.Position=0;
                    using (var bitmap=new Bitmap(png))
                        Check(bitmap.Size==new Size(125,53) && bitmap.GetPixel(52,26).R==dark,"crop and flattened PNG");
                }
                doc.Undo(); doc.Undo();
                Check(doc.View.Size==original.Size && doc.Canvas.GetPixel(40,20).G<80,"undo nested crops");
                doc.Redo();
                doc.Commit(Draw(Instrument.Crop,1,1,1,1));
                Check(doc.CanRedo && doc.View==new Rectangle(8,7,234,172),"empty crop ignored");
            }
        }
        using (var original=new Bitmap(96,96))
        {
            using (var g=Graphics.FromImage(original))
            {
                g.Clear(Color.Blue);
                g.FillRectangle(Brushes.Yellow,24,24,48,48);
                g.FillRectangle(Brushes.Red,32,32,32,32);
                g.FillRectangle(Brushes.Green,41,41,14,14);
            }
            using (var doc=new ShotDocument(original))
            {
                doc.Commit(Draw(Instrument.Rectangle,80,80,16,16));
                Check(doc.Canvas.GetPixel(16,53).R>180 && doc.Canvas.GetPixel(20,50).B>200,"empty rectangular stroke");
                doc.Undo();
                var brush=Draw(Instrument.Brush,12,16,12,16);
                brush.MoveTo(new Point(18,18));
                brush.MoveTo(new Point(20,30));
                doc.Commit(brush);
                Check(doc.Canvas.GetPixel(18,18).R>180,"freehand stroke");
                doc.Undo();
                var lens=Draw(Instrument.Lens,24,24,72,72);
                lens.Color=Color.Black;
                lens.Power=3;
                doc.Commit(lens);
                Check(doc.Canvas.GetPixel(34,48).G>90 && doc.Canvas.GetPixel(24,24).R==255 &&
                    doc.Canvas.GetPixel(24,24).G==255 && original.GetPixel(34,48).R==255,"round magnifier and original");
                doc.Undo();
                var square=Draw(Instrument.Lens,72,72,24,24);
                square.Color=Color.Black;
                square.RoundLens=false;
                square.Power=4;
                doc.Commit(square);
                Check(doc.Canvas.GetPixel(29,29).G>90 && doc.Canvas.GetPixel(29,29).R<10,"square magnifier reverse drag");
                doc.Undo();
                doc.Commit(Draw(Instrument.Crop,24,24,72,72));
                doc.Commit(Draw(Instrument.Extend,15,4,120,164));
                Check(doc.Canvas.Size==new Size(105,160) && doc.View.Location.IsEmpty &&
                      doc.Canvas.GetPixel(9,20).ToArgb()==Color.Yellow.ToArgb() &&
                      doc.Canvas.GetPixel(0,0).ToArgb()==Color.White.ToArgb() &&
                      doc.Canvas.GetPixel(9,68).ToArgb()==Color.White.ToArgb(),"white extension in all directions after crop");
                doc.Undo();
                Check(doc.View==new Rectangle(24,24,48,48) && doc.Canvas.Size==original.Size,"undo after extending");
                doc.Redo();
                Check(doc.Canvas.GetPixel(104,159).ToArgb()==Color.White.ToArgb(),"redo after extending");
                doc.Undo();
                var fill=Draw(Instrument.Extend,-74,-74,170,170);
                fill.Mirror=true;
                doc.Commit(fill);
                bool concealed=true;
                for(int y=0;y<doc.View.Height;y++) for(int x=0;x<doc.View.Width;x++)
                    if(doc.Canvas.GetPixel(x,y).B!=0) concealed=false;
                Check(concealed && doc.Canvas.GetPixel(97,97).ToArgb()==Color.Yellow.ToArgb() &&
                    doc.Canvas.GetPixel(85,85).ToArgb()==Color.Red.ToArgb(),"mirrored extension never leaks cropped pixels");
                doc.Commit(Draw(Instrument.Crop,40,30,88,78));
                doc.Commit(Draw(Instrument.Extend,32,30,120,78));
                using(var output=doc.Export()) Check(output.Size==new Size(88,48),"repeated resizing");
                doc.Undo();doc.Undo();doc.Undo();doc.Undo();
                Check(!Different(original,doc.Canvas,doc.View),"rollback to original");
                Check(!ShotDocument.Fits(new Rectangle(0,0,20000,20000)) &&
                    !ShotDocument.Fits(new Rectangle(0,0,32768,2)),"reject excessive canvas");
            }
        }
    }
}
