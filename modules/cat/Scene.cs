using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using System.Linq;
using System.IO;

partial class Tool
{
    Layered layer;
    Timer animation;
    protected override bool ShowWithoutActivation {get{return true;}}
    protected override CreateParams CreateParams{
        get{
            var p=base.CreateParams;
            p.Style &= ~0x00c40000;
            p.ExStyle |= 0x08080080; // NOACTIVATE, LAYERED, TOOLWINDOW
            return p;
        }
    }
    void Present()
    {
        if(stopping || options==null || !IsHandleCreated || ClientSize.Width<=0 || ClientSize.Height<=0)return;
        if(layer==null || layer.Frame.Size!=ClientSize){
            var replacement=new Layered(ClientSize);
            if(layer!=null)layer.Dispose();
            layer=replacement;
        }
        using(var g=Graphics.FromImage(layer.Frame)){
            g.Clear(Color.Transparent);
            g.InterpolationMode=InterpolationMode.HighQualityBilinear;
            g.PixelOffsetMode=PixelOffsetMode.HighQuality;
            g.SmoothingMode=SmoothingMode.AntiAlias;
            g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            if(original!=null)DrawScene(g);
            else if(!loading && failed){
                var rect=new Rectangle(6,5,Width-12,44);
                using(var brush=new SolidBrush(Surface))g.FillRectangle(brush,rect);
                using(var ink=new SolidBrush(Ink))g.DrawString("ПКМ · Выберите пресет",Font,ink,18,16);
            }
        }
        layer.Show(Handle,Location,options.Alpha);
    }
    bool failed;
    protected override void OnPaintBackground(PaintEventArgs e){}
    protected override void OnPaint(PaintEventArgs e){}
    // Pivots from the supplied KuroCat Sphynx LoungeMotion presets.
    // These are arm segments, not mutually exclusive replacement poses.
    static readonly float[][] Joints={
        new float[]{357,812,236,912,315,1041},new float[]{921,812,1064,914,974,1050},
        new float[]{351,723,327,1026,310,1383},new float[]{665,723,666,1026,642,1383},
    };
    void Joint(Graphics g,string name,Rectangle box,float ax,float ay,float bx,float by,float x,float y,float u,float v)
    {
        var save=g.Save();
        double ratio=Math.Sqrt(((u-x)*(u-x)+(v-y)*(v-y))/((bx-ax)*(bx-ax)+(by-ay)*(by-ay)));
        g.TranslateTransform(x,y);
        g.RotateTransform((float)(Math.Atan2(v-y,u-x)*180/Math.PI));
        g.ScaleTransform((float)Math.Max(.68,Math.Min(2.4,ratio)),1);
        g.RotateTransform((float)(-Math.Atan2(by-ay,bx-ax)*180/Math.PI));
        g.TranslateTransform(-ax,-ay);
        Layer(g,name,box,false);
        g.Restore(save);
    }
    void Arms(Graphics g,Rectangle bounds,bool upper)
    {
        bool upright=bodyHeight>Width;
        var box=new Rectangle(0,0,upright?1086:1402,upright?1448:1122);
        var save=g.Save();
        g.TranslateTransform(bounds.Left,bounds.Top);
        g.ScaleTransform((float)bounds.Width/box.Width,(float)bounds.Height/box.Height);
        for(int i=0;i<2;i++){
            var p=Joints[i+(upright?2:0)];
            bool isLeft=i==0, hit=isLeft? left||mouse:right;
            float dx=0,dy=hit?Math.Min(38,box.Height*.03f):0;
            if(options.Motion==1){
                dx=hit?34:-20;dy=hit?-54:0;
            }else if(options.Motion==2){
                dx=isLeft?110:-110;dy=-130+(hit?32:-32);
            }else if(isLeft && mouse){dx=-65;dy=-38;}
            float ex=p[2]+dx*.44f,ey=p[3]+dy*.42f;
            if(upper) Joint(g,isLeft?"leftPawMouse":"overlay",box,p[0],p[1],p[2],p[3],p[0],p[1],ex,ey);
            else{
                Joint(g,isLeft?"leftPaw":"rightPaw",box,p[2],p[3],p[4],p[5],ex,ey,p[4]+dx,p[5]+dy);
                Layer(g,isLeft?"leftPawDown":"rightPawDown",new Rectangle((int)dx,(int)dy,box.Width,box.Height),false);
            }
        }
        g.Restore(save);
    }
    void DrawSprite(Graphics g,Rectangle bounds)
    {
        bool photo=layers.ContainsKey("leftPawDown") && layers.ContainsKey("leftPawMouse") &&
            layers.ContainsKey("rightPawDown") && layers.ContainsKey("overlay");
        Layer(g,"tail",bounds,false);
        Layer(g,"base",bounds,false);
        if(photo)Arms(g,bounds,true);
        // Keep the entire eyes/head layer while compositing eyelids or mouth.
        Layer(g,"eyes",bounds,false);
        if(blink)Layer(g,"blink",bounds,false);
        else if(left&&right)Layer(g,"happy",bounds,false);
        if(photo)Arms(g,bounds,false);
        else{
            Layer(g,"overlay",bounds,false);
            Layer(g,"leftPaw",bounds,left || mouse);
            Layer(g,"rightPaw",bounds,right);
        }
    }
    readonly System.Collections.Generic.Dictionary<int,Bitmap> frames=new System.Collections.Generic.Dictionary<int,Bitmap>();
    int LastBreath;
    int Breath { get{return (int)(bodyHeight*breath*(.5+.5*Math.Sin(tick*.060)));} }
    void ClearFrames(){foreach(var bitmap in frames.Values)bitmap.Dispose();frames.Clear();}
    Bitmap Sprite()
    {
        int key=options.Motion*16+(blink?1:0)+(left?2:0)+(right?4:0)+(mouse?8:0);
        Bitmap frame;
        if(frames.TryGetValue(key,out frame) && frame.Width==Width && frame.Height==bodyHeight)return frame;
        if(frames.Count>=8 || (frame!=null && frame.Width!=Width))ClearFrames();
        var bitmap=new Bitmap(Width,bodyHeight,System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        try{
            using(var g=Graphics.FromImage(bitmap)){
                g.InterpolationMode=InterpolationMode.HighQualityBilinear;
                g.PixelOffsetMode=PixelOffsetMode.HighQuality;
                DrawSprite(g,new Rectangle(0,0,Width,bodyHeight));
            }
        }catch{bitmap.Dispose();throw;}
        if(frames.TryGetValue(key,out frame))frame.Dispose();
        frames[key]=bitmap;
        return bitmap;
    }
    void DrawScene(Graphics g)
    {
        var pose=g.Save();
        if(options.Motion==1){
            float lift=(float)Math.Abs(Math.Sin(tick*Math.PI/6));
            g.TranslateTransform(Width*.5f,bodyHeight*.97f-lift*bodyHeight*.018f);
            g.RotateTransform((float)Math.Sin(tick*Math.PI/6)*2);
            g.ScaleTransform(direction*.92f,.92f);
            g.TranslateTransform(-Width*.5f,-bodyHeight);
        }
        int delta=LastBreath=Breath;
        var rect=new Rectangle(0,delta,Width,bodyHeight-delta);
        if(options.Model && model!=null)
            g.DrawImage(model.Frame(blink,left||mouse,right),rect);
        else g.DrawImage(Sprite(),rect);
        g.Restore(pose);
        if(options.Motion==2)Knit(g);
        if(!KeyboardVisible)return;
        int cell=Width/11;
        using(var face=new Font("Segoe UI",Math.Max(8,cell*.49f),GraphicsUnit.Pixel))
        using(var pressed=new SolidBrush(Accent))
        using(var normal=new SolidBrush(Surface))
        using(var ink=new SolidBrush(Ink))
        using(var align=new StringFormat{Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center}){
            for(int row=0;row<keys.Length;row++){
                string word=keys[row];
                for(int i=0;i<word.Length;i++){
                    var box=new Rectangle((Width-word.Length*cell)/2+i*cell,bodyHeight+row*cell,cell-2,cell-2);
                    bool hit=active.Contains(word[i]);
                    using(var path=new GraphicsPath()){
                        int d=Math.Max(4,cell/3);
                        path.AddArc(box.Left,box.Top,d,d,180,90);path.AddArc(box.Right-d,box.Top,d,d,270,90);
                        path.AddArc(box.Right-d,box.Bottom-d,d,d,0,90);path.AddArc(box.Left,box.Bottom-d,d,d,90,90);
                        path.CloseFigure();g.FillPath(hit?pressed:normal,path);
                    }
                    g.DrawString(word[i].ToString(),face,hit?Brushes.Black:ink,box,align);
                }
            }
            g.DrawString(language==25?"RU":language==9?"EN":"·",face,ink,new Rectangle(0,bodyHeight+cell*2,cell*2,cell),align);
        }
    }
}
