using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;
using System.Reflection;
using System.Collections.Generic;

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
    // Optional interactive regression runs in an isolated desktop. It sends
    // input directly to this editor and never uses a real clipboard or screen.
    const BindingFlags Members=BindingFlags.Instance|BindingFlags.NonPublic;
    static T Field<T>(ShotEditor editor,string name)
    {
        return (T)typeof(ShotEditor).GetField(name,Members).GetValue(editor);
    }
    static void Press(ShotEditor editor,Keys key)
    {
        object[] args={new Message(),key};
        bool handled=(bool)typeof(ShotEditor).GetMethod("ProcessCmdKey",Members).Invoke(editor,args);
        if(!handled)throw new Exception("Unhandled editor binding "+key);
        editor.Refresh();
    }
    static void Mouse(ShotEditor editor,string action,Point point,MouseButtons button=MouseButtons.Left,int delta=0)
    {
        var e=new MouseEventArgs(button,1,point.X,point.Y,delta);
        typeof(ShotEditor).GetMethod("OnMouse"+action,Members).Invoke(editor,new object[]{e});
        editor.Refresh();
    }
    static Point Button(ShotEditor editor,int id)
    {
        var region=Field<Dictionary<int,Rectangle>>(editor,"buttons")[id];
        if(!editor.ClientRectangle.Contains(region))throw new Exception("Outside editor "+id);
        return new Point(region.X+region.Width/2,region.Y+region.Height/2);
    }
    static void Click(ShotEditor editor,int button)
    {
        Point p=Button(editor,button);
        Mouse(editor,"Down",p);
        Mouse(editor,"Up",p);
    }
    static void Editor(bool dark)
    {
        using(var image=new Bitmap(520,260))
        using(var editor=new ShotEditor(image,new Rectangle(40,40,1040,640),dark,delegate{}))
        {
            editor.Show();editor.Refresh();Application.DoEvents();
            var doc=Field<ShotDocument>(editor,"doc");
            var frame=Field<Rectangle>(editor,"picture");
            for(int i=0;i<9;i++)Button(editor,i);
            Check(frame.Size==image.Size,"unscaled source in editor");
            Click(editor,5);
            var corner=new Point(frame.Right-2,frame.Bottom-2);
            Mouse(editor,"Down",corner);
            Mouse(editor,"Up",corner);
            var text=Field<TextBox>(editor,"input");
            Check(text.Focused && text.BorderStyle==BorderStyle.None && !text.Region.IsVisible(1,1),"inline keyboard focus without overlay");
            text.SelectedText="Строка";
            Press(editor,Keys.Shift|Keys.Enter);
            text.SelectedText="текста";
            text.Select(0,3);
            editor.Refresh();
            var pending=Field<Mark>(editor,"pending");
            Check(pending.A.Y<image.Height-35 && pending.A.X<image.Width-35 && !doc.CanUndo,
                "multi-line preview stays inside bottom right corner");
            Click(editor,23);
            Click(editor,31);
            Check(pending.Color.B>pending.Color.R && pending.Weight==5 && !doc.CanUndo &&
                Field<TextBox>(editor,"input")==text,"live colour and size during typing");
            var p=new Point(frame.Left+pending.A.X+1,frame.Top+pending.A.Y+5);
            Mouse(editor,"Down",p);p.X+=56;
            Mouse(editor,"Move",p);Mouse(editor,"Up",p);
            Check(text.SelectionLength>=1,"pointer selection directly on text");
            Press(editor,Keys.Enter);
            Check(doc.CanUndo && Different(image,doc.Canvas,doc.View),"text commit");
            Press(editor,Keys.Control|Keys.Z);
            Check(!Different(image,doc.Canvas,doc.View),"undo removes the text only");
            Click(editor,15);
            for(int i=0;i<16;i++)Button(editor,40+i);
            Click(editor,44);
            Check(Field<Rectangle>(editor,"picture").Width==650 && doc.View.Size==image.Size,"125 percent without resampling output");
            Press(editor,Keys.D0);
            Click(editor,8);
            Click(editor,34);Click(editor,35);
            Check(!Field<bool>(editor,"roundLens") && Field<int>(editor,"lensPower")==3,"square 3x magnifier");
            Click(editor,33);
            var grip=Button(editor,66);
            Mouse(editor,"Down",grip);grip.X+=41;
            Mouse(editor,"Move",grip);Mouse(editor,"Up",grip);
            Check(doc.View.Width==561 && Field<bool>(editor,"mirror"),"drag to extend the canvas");
            Press(editor,Keys.Control|(dark?Keys.S:Keys.C));
            using(var output=editor.Result)
                Check(editor.SaveFile==dark && output.Size==doc.View.Size,"save and copy return the edited image");
        }
    }
    static void LargeImage()
    {
        using(var image=new Bitmap(2400,1440))
        using(var editor=new ShotEditor(image,new Rectangle(10,10,630,420),true))
        {
            editor.Show();editor.Refresh();Application.DoEvents();
            var origin=new Point(300,170);
            int width=Field<Rectangle>(editor,"picture").Width;
            Mouse(editor,"Wheel",origin,MouseButtons.None,-120);
            Check(width<600 && Field<Rectangle>(editor,"picture").Width==width,"wheel down does not enlarge fit mode");
            Mouse(editor,"Wheel",origin,MouseButtons.None,120);
            Check(Field<Rectangle>(editor,"picture").Width==600,"first zoom step on large canvas");
            Mouse(editor,"Wheel",origin,MouseButtons.None,-120);
            Check(Field<Rectangle>(editor,"picture").Width==width,"wheel down restores smaller fit");
            Click(editor,15);Click(editor,43);
            Mouse(editor,"Down",origin,MouseButtons.Middle);
            var end=new Point(-3600,-2200);
            Mouse(editor,"Move",end,MouseButtons.Middle);
            Mouse(editor,"Up",end,MouseButtons.Middle);
            var handle=Button(editor,74);
            Check(Field<Rectangle>(editor,"stage").Contains(handle),"corner handle reachable on zoomed canvas");
        }
    }
    [STAThread] static void Main(string[] args)
    {
        if(Array.IndexOf(args,"--ui")>=0){Editor(false);Editor(true);LargeImage();}
        using(var source=new Bitmap(64,48,PixelFormat.Format32bppArgb))
        {
            using(var g=Graphics.FromImage(source))
            {
                g.Clear(Color.Transparent);
                using(var brush=new SolidBrush(Color.FromArgb(128,255,0,0)))g.FillRectangle(brush,24,0,16,48);
            }
            using(var doc=new ShotDocument(source))
            {
                doc.Commit(Draw(Instrument.Blur,0,0,64,48));
                var edge=doc.Canvas.GetPixel(24,22);
                Check(doc.Canvas.GetPixel(20,22).A==0 && edge.A==128 && edge.R>250 && edge.G==0,
                    "blur preserves camera transparency and edge colour");
            }
        }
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
