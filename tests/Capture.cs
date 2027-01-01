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
    static void Mouse(ShotEditor editor,string action,Point point,MouseButtons button=MouseButtons.Left,int delta=0,int clicks=1)
    {
        var e=new MouseEventArgs(button,clicks,point.X,point.Y,delta);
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
            for(int i=0;i<10;i++)Button(editor,i);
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
            Check(doc.CanUndo && doc.Count==1 && Different(image,doc.Canvas,doc.View),"text commit");
            Check(Field<Instrument>(editor,"selected")==Instrument.Pointer,"auto-select text for moving");
            var before=doc.At(0).A;
            var at=new Point(frame.Left+before.X+4,frame.Top+before.Y+5);
            Mouse(editor,"Down",at);
            at.Offset(-30,-25);
            Mouse(editor,"Move",at);Mouse(editor,"Up",at);
            Check(doc.At(0).A==new Point(before.X-30,before.Y-25),"drag applied to existing text");
            Press(editor,Keys.Control|Keys.Z);
            Check(doc.At(0).A==before,"one undo per drag");
            Press(editor,Keys.Control|Keys.Y);
            Mouse(editor,"Down",at,MouseButtons.Left,0,2);Mouse(editor,"Up",at);
            var edit=Field<TextBox>(editor,"input");
            Check(edit!=null && edit.Text.Contains("текста"),"double click edits the selected label");
            edit.Text="Новое";
            Press(editor,Keys.Control|Keys.B);
            Press(editor,Keys.Enter);
            Check(doc.Count==1 && doc.At(0).Caption=="Новое" && doc.At(0).Bold,"text update in place");
            Press(editor,Keys.F2);
            Field<TextBox>(editor,"input").Text="Не сохранять";
            Press(editor,Keys.Escape);
            Check(doc.At(0).Caption=="Новое","escape restores previous text");
            Press(editor,Keys.Delete);
            Check(doc.Count==0 && !Different(image,doc.Canvas,doc.View),"delete restores source");
            Press(editor,Keys.Control|Keys.Z);
            Check(doc.Count==1 && doc.At(0).Caption=="Новое","delete undone");
            Press(editor,Keys.Control|Keys.Y);
            Click(editor,15);
            for(int i=0;i<16;i++)Button(editor,40+i);
            Click(editor,44);
            Check(Field<int>(editor,"outputPercent")==125 && Field<Rectangle>(editor,"picture")==frame &&
                doc.OutputSize(125)==new Size(650,325),"125 percent output without changing view");
            Mouse(editor,"Wheel",new Point(frame.X+150,frame.Y+150),MouseButtons.None,120);
            Check(Field<Rectangle>(editor,"picture").Width==650 &&
                Field<int>(editor,"outputPercent")==125,"independent wheel magnification");
            Press(editor,Keys.D0);
            Click(editor,8);
            Click(editor,34);Click(editor,35);
            Check(!Field<bool>(editor,"roundLens") && Field<int>(editor,"lensPower")==3,"square 3x magnifier");
            at=new Point(frame.X+140,frame.Y+80);
            Mouse(editor,"Down",at);at.Offset(40,40);
            Mouse(editor,"Move",at);Mouse(editor,"Up",at);
            Check(doc.Count==0 && Field<Mark>(editor,"lensDraft")!=null,"sample waits for placement");
            var center=new Point(frame.X+160,frame.Y+100);
            Mouse(editor,"Move",center);Mouse(editor,"Down",center);Mouse(editor,"Up",center);
            Check(doc.At(0).Sample==new Rectangle(140,80,40,40) &&
                doc.At(0).Box==new Rectangle(100,40,120,120),"lens samples exactly the selected part");
            Press(editor,Keys.V);
            at.Offset(-20,-20);Mouse(editor,"Down",at);at.Offset(150,25);
            Mouse(editor,"Move",at);Mouse(editor,"Up",at);
            Press(editor,Keys.Shift|Keys.Left);
            Check(doc.At(0).Box.Location==new Point(240,65) && doc.At(0).Sample.Location==new Point(140,80),
                "moving and nudging lens preserves selected source");
            Mouse(editor,"Down",at);at.Offset(40,27);
            Mouse(editor,"Move",at);Press(editor,Keys.Escape);Mouse(editor,"Up",at);
            Check(doc.At(0).Box.Location==new Point(240,65),"escape cancels active drag");
            Click(editor,33);
            var grip=Button(editor,66);
            Mouse(editor,"Down",grip);grip.X+=41;
            Mouse(editor,"Move",grip);Mouse(editor,"Up",grip);
            Check(doc.View.Width==561 && Field<bool>(editor,"fillEdges"),"drag to extend the canvas");
            Press(editor,Keys.Control|(dark?Keys.S:Keys.C));
            using(var output=editor.Result)
                Check(editor.SaveFile==dark && output.Size==new Size(701,325),"save and copy scale the edited result");
        }
    }
    static void LensPlacement()
    {
        using(var image=new Bitmap(520,260))
        using(var editor=new ShotEditor(image,new Rectangle(40,40,910,610),false,delegate{}))
        {
            editor.Show();editor.Refresh();Application.DoEvents();
            var doc=Field<ShotDocument>(editor,"doc");
            var frame=Field<Rectangle>(editor,"picture");
            var a=new Point(frame.X+50,frame.Y+60);
            var b=new Point(a.X+20,a.Y+20);
            var end=new Point(frame.Right-2,frame.Bottom-2);
            Click(editor,8);
            Mouse(editor,"Down",a);Mouse(editor,"Up",b);Press(editor,Keys.Escape);
            Check(editor.Visible && !doc.CanUndo && Field<Mark>(editor,"lensDraft")==null,"escape cancels sample");
            Mouse(editor,"Down",a);Mouse(editor,"Up",b);Press(editor,Keys.V);
            Check(Field<Mark>(editor,"lensDraft")==null && !doc.CanUndo,"switching tools cancels sample");
            Click(editor,8);
            Mouse(editor,"Down",a);Mouse(editor,"Up",b);
            Press(editor,Keys.L);Press(editor,Keys.X);Mouse(editor,"Move",end);
            Check(Field<Mark>(editor,"lensDraft").Box==new Rectangle(460,200,60,60) &&
                !doc.CanUndo,"edge preview follows preset without committing");
            Mouse(editor,"Down",end);Mouse(editor,"Move",a);Press(editor,Keys.Escape);Mouse(editor,"Up",a);
            Check(!doc.CanUndo && Field<Mark>(editor,"lensDraft")==null,"escape discards placement drag");
            Mouse(editor,"Down",a);Mouse(editor,"Up",b);
            var corner=new Point(end.X-85,end.Y-85);
            Mouse(editor,"Down",end);Mouse(editor,"Move",corner);
            var expected=new Rectangle(433,173,85,85);
            Check(Field<Mark>(editor,"pending").Box==expected && doc.Count==0,"reverse drag previews exact size");
            Mouse(editor,"Up",corner);
            Check(doc.Count==1 && doc.At(0).Box==expected && !doc.At(0).RoundLens &&
                doc.At(0).Sample==new Rectangle(50,60,20,20),"place separately sized square");
            Press(editor,Keys.Control|Keys.Z);
            Check(!doc.CanUndo && doc.Count==0,"both gestures undo as one");
            Press(editor,Keys.Control|Keys.Y);
            Check(doc.Count==1 && doc.At(0).Box==expected,"redo restores exact placement");
            Click(editor,8);
            Mouse(editor,"Down",a);Mouse(editor,"Up",b);Press(editor,Keys.Control|Keys.Z);
            Check(doc.Count==1 && Field<Mark>(editor,"lensDraft")==null,"undo draft preserves earlier marks");
            Mouse(editor,"Down",a);Mouse(editor,"Up",b);
            var center=new Point(frame.X+260,frame.Y+130);
            Mouse(editor,"Wheel",center,MouseButtons.None,120);
            var zoomed=Field<Rectangle>(editor,"picture");
            var point=new Point(zoomed.Left+350,zoomed.Top+150);
            Mouse(editor,"Move",point);Mouse(editor,"Down",point);Mouse(editor,"Up",point);
            Check(doc.At(1).Sample==new Rectangle(50,60,20,20) &&
                doc.At(1).Box==new Rectangle(240,80,80,80),"zoom between steps preserves sample and placement");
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
            for(int i=0;i<4;i++)Mouse(editor,"Wheel",origin,MouseButtons.None,120);
            Check(Field<Rectangle>(editor,"picture").Width==2400 && Field<int>(editor,"outputPercent")==100,
                "wheel restores 1:1 without affecting export");
            Mouse(editor,"Down",origin,MouseButtons.Middle);
            var end=new Point(-3600,-2200);
            Mouse(editor,"Move",end,MouseButtons.Middle);
            Mouse(editor,"Up",end,MouseButtons.Middle);
            var handle=Button(editor,74);
            Check(Field<Rectangle>(editor,"stage").Contains(handle),"corner handle reachable on zoomed canvas");
        }
    }
    static void Objects()
    {
        using(var picture=new Bitmap(240,160))
        {
            using(var g=Graphics.FromImage(picture))
            {
                g.Clear(Color.White);
                for(int y=0;y<160;y+=4)g.DrawLine(Pens.Navy,0,y,239,y);
            }
            foreach(var kind in new[]{Instrument.Arrow,Instrument.Number,Instrument.Highlight,Instrument.Blur,
                                       Instrument.Text,Instrument.Brush,Instrument.Rectangle,Instrument.Lens})
            using(var doc=new ShotDocument(picture))
            {
                var mark=Draw(kind,40,36,80,76);
                if(kind==Instrument.Text)mark.Caption="Move";
                if(kind==Instrument.Brush){mark.MoveTo(new Point(42,72));mark.MoveTo(new Point(63,80));}
                if(kind==Instrument.Lens)mark.SetLens(new Point(40,36),new Point(60,56),doc.View);
                doc.Commit(mark);
                var hit=kind==Instrument.Lens?new Point(50,46):new Point(41,37);
                Check(doc.Pick(hit,2)==0,kind+" pick");
                var start=doc.At(0).A;
                doc.Replace(0,doc.Moved(0,70,37));
                hit.Offset(70,37);
                Check(doc.At(0).A==new Point(start.X+70,start.Y+37) && doc.Pick(hit,2)==0,kind+" translate");
                doc.Undo();
                Check(doc.At(0).A==start,kind+" undo move");
                doc.Redo();doc.Delete(0);
                Check(doc.Count==0 && !Different(doc.Canvas,picture,doc.View),kind+" delete");
                doc.Undo();
                Check(doc.Count==1 && doc.Pick(hit,2)==0,kind+" undo delete");
            }
            using(var doc=new ShotDocument(picture))
            {
                doc.Commit(Draw(Instrument.Arrow,40,36,70,36));
                doc.Commit(Draw(Instrument.Highlight,30,20,85,62));
                Check(doc.Pick(new Point(50,36),3)==1 && doc.Pick(new Point(50,36),3,1)==0,
                    "cycle through overlapping objects");
                doc.Commit(Draw(Instrument.Crop,20,15,140,130));
                doc.Commit(Draw(Instrument.Extend,9,7,168,151));
                Check(doc.At(0).A==new Point(31,29) && doc.Pick(new Point(41,29),3,1)==0,
                    "cropped objects use rebased image coordinates");
                doc.Replace(0,doc.Moved(0,15,0));
                Check(doc.At(0).A==new Point(46,29),"move after canvas extension");
                doc.Undo();doc.Undo();
                Check(doc.View.Location==new Point(20,15) && doc.At(0).A==new Point(40,36),"undo geometry and movement");
                doc.Redo();doc.Redo();
                Check(doc.At(0).A==new Point(46,29),"redo geometry and movement");
                doc.Undo();doc.Delete(0);
                Check(doc.Count==1 && !doc.CanRedo,"branch drops obsolete movement");
            }
        }
    }
    static void LensPixels()
    {
        foreach(bool round in new[]{true,false})
        using(var image=new Bitmap(160,110))
        {
            using(var g=Graphics.FromImage(image))
            {
                g.Clear(Color.Blue);
                g.FillRectangle(Brushes.Red,10,5,20,20);
            }
            using(var doc=new ShotDocument(image))
            using(var preview=(Bitmap)image.Clone())
            {
                var lens=Draw(Instrument.Lens,0,0,0,0);
                lens.RoundLens=round;
                lens.SetLens(new Point(10,5),new Point(30,25),doc.View);
                lens.PlaceLens(new Point(155,102),new Point(95,42),doc.View);
                using(var g=Graphics.FromImage(preview))lens.DrawLens(g,image,doc.View,Point.Empty);
                doc.Commit(lens);
                using(var output=doc.Export(100))
                {
                    Check(preview.GetPixel(125,72).R>240 && output.GetPixel(125,72).R>240 &&
                        output.GetPixel(100,47).B==(round?255:0) && output.GetPixel(94,71).B==255,
                        "preview, export and clipped corners, round="+round);
                }
                var resized=lens.ResizePlacedLens(lens.Box.Location,new Point(lens.Box.Left+16,lens.Box.Top+16),doc.View);
                Check(resized.Sample==lens.Sample && resized.Box.Size==new Size(16,16) && resized.Power==1,
                    "resize an existing magnifier below 2× without changing the source");
                var view=new Rectangle(10,5,90,60);
                lens.SetLens(new Point(10,5),new Point(99,64),view);
                lens.PlaceLens(new Point(98,63),new Point(200,150),view);
                Check(lens.Sample==new Rectangle(10,5,89,59) && lens.Box==new Rectangle(40,5,60,60),
                    "large selected rectangle stays intact and the lens fits the canvas");
            }
        }
    }
    static void LensAndSize()
    {
        using(var image=new Bitmap(160,110))
        {
            using(var g=Graphics.FromImage(image))
            {
                g.Clear(Color.Blue);
                g.FillRectangle(Brushes.Red,10,5,20,20);
                g.FillRectangle(Brushes.Lime,60,5,20,20);
            }
            using(var doc=new ShotDocument(image))
            {
                var lens=Draw(Instrument.Lens,0,0,0,0);
                lens.Power=3;lens.Color=Color.Black;
                lens.SetLens(new Point(30,25),new Point(10,5),doc.View);
                Check(lens.Sample==new Rectangle(10,5,20,20) && lens.Box==new Rectangle(0,0,60,60),
                    "reverse selection near top-left edge");
                doc.Commit(lens);
                doc.Replace(0,doc.Moved(0,90,35));
                Check(doc.Canvas.GetPixel(120,65).R>240 && doc.Canvas.GetPixel(42,30).B>240,
                    "lens samples selected red pixels at a new destination");
                doc.Replace(0,doc.Moved(0,50,0,true));
                Check(doc.Canvas.GetPixel(120,65).G>240 && doc.At(0).Box.Location==new Point(90,35),
                    "adjust magnifier source independently");
                doc.Undo();
                Check(doc.Canvas.GetPixel(120,65).R>240,"undo source correction");
                doc.Delete(0);
                doc.Commit(Draw(Instrument.Crop,10,5,30,25));
                for(int pct=25;pct<=400;pct+=25)
                using(var output=doc.Export(pct))
                {
                    var c=output.GetPixel(0,0);
                    Check(output.Size==new Size(pct/5,pct/5) && c.A>=250 && c.R>=245 && c.B<10,
                        "isolated crop and scaled output "+pct);
                }
                Check(doc.OutputSize(0).IsEmpty && doc.OutputSize(27).IsEmpty && doc.OutputSize(425).IsEmpty,
                    "reject unsupported output percentages");
            }
        }
        using(var image=new Bitmap(8400,20))
        using(var doc=new ShotDocument(image))
            Check(doc.OutputSize(400).IsEmpty && !doc.OutputSize(375).IsEmpty,"export dimension bound");
    }
    static void Edges()
    {
        using(var image=new Bitmap(24,20))
        {
            for(int y=0;y<image.Height;y++)for(int x=0;x<image.Width;x++)
                image.SetPixel(x,y,Color.FromArgb(40+3*x,58+2*y,70));
            using(var doc=new ShotDocument(image))
            {
                var add=Draw(Instrument.Extend,-6,-5,30,25);
                add.ContinueEdges=true;
                doc.Commit(add);
                bool smooth=true;
                for(int y=0;y<30;y++)for(int x=0;x<36;x++)
                    smooth&=doc.Canvas.GetPixel(x,y).ToArgb()==Color.FromArgb(22+3*x,48+2*y,70).ToArgb();
                Check(smooth,"gradient continues through all edges and corners");
            }
        }
        using(var image=new Bitmap(32,56))
        {
            using(var g=Graphics.FromImage(image))g.Clear(Color.Navy);
            for(int x=0;x<32;x++)image.SetPixel(x,x+4,Color.White);
            using(var doc=new ShotDocument(image))
            {
                var add=Draw(Instrument.Extend,0,0,42,56);
                add.ContinueEdges=true;doc.Commit(add);
                bool line=true;
                for(int x=32;x<42;x++)
                    line&=doc.Canvas.GetPixel(x,x+4).R==255 && doc.Canvas.GetPixel(x,67-x).R==0;
                Check(line,"diagonal continues forward instead of reversing");
            }
        }
        using(var image=new Bitmap(48,28))
        {
            using(var g=Graphics.FromImage(image))
            {
                g.Clear(Color.White);
                for(int y=0;y<28;y+=2)g.DrawLine(Pens.Black,0,y,47,y);
            }
            using(var doc=new ShotDocument(image))
            {
                doc.Commit(Draw(Instrument.Blur,0,0,48,28));
                var add=Draw(Instrument.Extend,0,0,56,28);
                add.ContinueEdges=true;doc.Commit(add);
                int extended=doc.Canvas.GetPixel(52,12).R;
                Check(extended>80 && extended<180,"no hidden original at blurred extension boundary");
            }
        }
        using(var image=new Bitmap(48,40))
        using(var doc=new ShotDocument(image))
        {
            var add=Draw(Instrument.Extend,-8,-10,58,50);
            add.ContinueEdges=true;doc.Commit(add);
            Check(doc.Canvas.GetPixel(0,0).A==0 && doc.Canvas.GetPixel(65,59).A==0,
                "transparent camera edges stay transparent");
        }
    }
    [STAThread] static void Main(string[] args)
    {
        bool ui=Array.IndexOf(args,"--ui")>=0;
        LensPixels();
        if(ui)LensPlacement();
        if(Array.IndexOf(args,"--lens")>=0)return;
        if(ui){Editor(false);Editor(true);LargeImage();}
        Objects();LensAndSize();Edges();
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
                fill.ContinueEdges=true;
                doc.Commit(fill);
                bool concealed=true;
                for(int y=0;y<doc.View.Height;y++) for(int x=0;x<doc.View.Width;x++)
                    if(doc.Canvas.GetPixel(x,y).B!=0) concealed=false;
                Check(concealed && doc.Canvas.GetPixel(97,97).ToArgb()==Color.Yellow.ToArgb() &&
                    doc.Canvas.GetPixel(85,85).ToArgb()==Color.Yellow.ToArgb(),"extension never samples hidden pixels or copies the interior");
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
