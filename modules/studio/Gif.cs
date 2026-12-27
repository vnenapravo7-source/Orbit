using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using System.Text;

// A streaming GIF89a writer. A shared, adaptive palette keeps flat desktop
// colours stable. After the first frame, encode only the changed rectangle.
// Two index buffers and a single source frame suffice at every clip length.
static class StudioGif
{
    static readonly int[] Limits={480,720,960,1280,0};
    static readonly int[] Rates={10,15,20,24,30};
    static int Channel(int key,int shift){return (key>>shift)&31;}
    static int Key(int argb){return ((argb>>9)&31744)|((argb>>6)&992)|((argb>>3)&31);}
    sealed class Bin
    {
        internal readonly List<int> Keys;
        internal readonly int Axis;
        internal readonly double Score;
        internal readonly int Mean;
        internal Bin(List<int> keys,int[] histogram)
        {
            Keys=keys;
            if(keys.Count==0)return;
            int total=0;
            foreach(int key in keys)total+=histogram[key];
            for(int shift=0;shift<=10;shift+=5)
            {
                int sum=0,square=0;
                foreach(int key in keys)
                {
                    int value=Channel(key,shift),weight=histogram[key];
                    sum+=weight*value;square+=weight*value*value;
                }
                double spread=(square-sum*(double)sum/total)*(shift==5?3:shift==10?2:1);
                if(spread>Score && keys.Count>1){Axis=shift;Score=spread;}
                Mean|=(int)Math.Round(sum*(255.0/31)/total)<<(shift*8/5);
            }
        }
        internal Bin Split(int[] histogram,out Bin high)
        {
            Keys.Sort((a,b)=>Channel(a,Axis).CompareTo(Channel(b,Axis)));
            int count=0,start=0;
            foreach(int key in Keys)count+=histogram[key];
            int i=0;
            do{start+=histogram[Keys[i++]];}while(2*start<count && i<Keys.Count-1);
            high=new Bin(Keys.GetRange(i,Keys.Count-i),histogram);
            return new Bin(Keys.GetRange(0,i),histogram);
        }
    }
    static void Check(Func<bool> cancelled)
    {
        if(cancelled())throw new OperationCanceledException();
    }
    static Size SizeFor(Size source,int limit)
    {
        double scale=limit==0?1:Math.Min(1,limit/(double)Math.Max(source.Width,source.Height));
        return new Size(Math.Max(1,(int)Math.Round(source.Width*scale)),Math.Max(1,(int)Math.Round(source.Height*scale)));
    }
    static void Copy(Bitmap image,int[] row,int[] histogram,byte[] lookup,byte[] pixels)
    {
        var data=image.LockBits(new Rectangle(Point.Empty,image.Size),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
        try
        {
            for(int y=0,k=0;y<data.Height;y++)
            {
                Marshal.Copy(IntPtr.Add(data.Scan0,y*data.Stride),row,0,data.Width);
                if(histogram!=null)
                {
                    for(int x=0;x<data.Width;x++)histogram[Key(row[x])]++;
                }
                else for(int x=0;x<data.Width;x++)pixels[k++]=lookup[Key(row[x])];
            }
        }
        finally{image.UnlockBits(data);}
    }
    static byte[] Palette(BinaryWriter output,Project doc,Edition plan,int[] timeline,Func<bool> cancel)
    {
        var histogram=new int[32768];
        var size=SizeFor(plan.Canvas(doc),192);
        var row=new int[size.Width];
        int samples=Math.Min(12,timeline.Length);
        for(int i=0;i<samples;i++)
        {
            Check(cancel);
            int k=samples==1?0:(int)((long)i*(timeline.Length-1)/(samples-1));
            using(var image=doc.Render(timeline[k],plan,size))Copy(image,row,histogram,null,null);
        }
        // A sparse prior keeps brief colours recognizable even if a menu
        // or notification was absent from all of the sampled frames.
        for(int r=0;r<=31;r+=4)for(int g=0;g<=31;g+=4)for(int b=0;b<=31;b+=4)
            histogram[(r<<10)|(g<<5)|b]++;
        var keys=new List<int>();
        for(int i=0;i<histogram.Length;i++)if(histogram[i]>0)keys.Add(i);
        var groups=new List<Bin>{new Bin(keys,histogram)};
        while(groups.Count<254)
        {
            int best=0;
            for(int i=1;i<groups.Count;i++)if(groups[i].Score>groups[best].Score)best=i;
            if(groups[best].Score<=0)break;
            Bin other;
            groups[best]=groups[best].Split(histogram,out other);
            groups.Add(other);
        }
        var palette=new int[256];palette[1]=0xffffff;
        for(int i=0;i<groups.Count;i++)palette[i+2]=groups[i].Mean;
        foreach(int rgb in palette)
        {
            output.Write((byte)(rgb>>16));output.Write((byte)(rgb>>8));output.Write((byte)rgb);
        }
        var lookup=new byte[histogram.Length];
        for(int i=0;i<histogram.Length;i++)
        {
            if(i%4096==0)Check(cancel);
            int red=Channel(i,10)*255/31,green=Channel(i,5)*255/31,blue=Channel(i,0)*255/31;
            int best=Int32.MaxValue;
            for(int j=0;j<palette.Length;j++)
            {
                int colour=palette[j];
                int dr=red-(colour>>16),dg=green-((colour>>8)&255),db=blue-(colour&255);
                int error=2*dr*dr+3*dg*dg+db*db;
                if(error<best){best=error;lookup[i]=(byte)j;}
                if(error==0)break;
            }
        }
        return lookup;
    }
    sealed class Lzw
    {
        readonly int[] keys=new int[8192],codes=new int[8192];
        readonly byte[] block=new byte[255];
        readonly BinaryWriter writer;
        int filled,bits,data,width,next;
        internal Lzw(BinaryWriter output){writer=output;}
        void Flush()
        {
            writer.Write((byte)filled);
            writer.Write(block,0,filled);
            filled=0;
        }
        void Put(int code)
        {
            data|=code<<bits;bits+=width;
            while(bits>=8)
            {
                block[filled++]=(byte)data;data>>=8;bits-=8;
                if(filled==255)Flush();
            }
        }
        void Reset()
        {
            Array.Clear(keys,0,keys.Length);
            width=9;next=258;
        }
        void Emit(int code)
        {
            Put(code);
            // The decoder learns a phrase one symbol later than the writer.
            if(next==(1<<width) && width<12)width++;
        }
        internal void Frame(byte[] current,byte[] previous,Size size,int delay,Func<bool> cancelled)
        {
            int x0=0,y0=0,x1=size.Width,y1=size.Height;
            if(previous!=null)
            {
                x0=x1;y0=y1;x1=y1=0;
                for(int y=0,k=0;y<size.Height;y++)
                    for(int x=0;x<size.Width;x++,k++)
                    {
                        if(current[k]==previous[k])continue;
                        if(x<x0)x0=x;if(x>=x1)x1=x+1;
                        if(y<y0)y0=y;if(y>=y1)y1=y+1;
                    }
                if(x1==0){x0=y0=0;x1=y1=1;}
            }
            writer.Write(new byte[]{0x21,0xf9,4,4});
            writer.Write((ushort)delay);
            writer.Write((ushort)0);
            writer.Write((byte)0x2c);
            writer.Write((ushort)x0);writer.Write((ushort)y0);
            writer.Write((ushort)(x1-x0));writer.Write((ushort)(y1-y0));
            writer.Write((byte)0);writer.Write((byte)8);
            bits=data=filled=0;
            Reset();Put(256);
            int first=-1;
            for(int y=y0;y<y1;y++)
            {
                if((y&63)==0)Check(cancelled);
                for(int k=y*size.Width+x0,end=y*size.Width+x1;k<end;k++)
                {
                    int value=current[k];
                    if(first<0){first=value;continue;}
                    int key=((first<<8)|value)+1;
                    int slot=(int)(unchecked((uint)key*2654435761U)>>19);
                    while(keys[slot]!=0 && keys[slot]!=key)slot=(slot+1)&8191;
                    if(keys[slot]==key){first=codes[slot];continue;}
                    Emit(first);
                    if(next<4096){keys[slot]=key;codes[slot]=next++;}
                    else{Put(256);Reset();}
                    first=value;
                }
            }
            Emit(first);Put(257);
            if(bits!=0)block[filled++]=(byte)data;
            if(filled>0)Flush();
            writer.Write((byte)0);
        }
    }
    internal static void Export(Project doc,string dest,Edition plan,Action<int> progress,Func<bool> cancel)
    {
        if(File.Exists(dest))throw new IOException("Файл уже существует. Выберите другое имя.");
        int[] timeline=plan.Timeline(doc);
        var size=SizeFor(plan.Canvas(doc),Limits[plan.GifSize]);
        int rate=Math.Min(doc.Fps,Rates[plan.GifRate]);
        int count=Math.Max(1,(int)Math.Round(timeline.Length*(double)rate/doc.Fps));
        int duration=Math.Max(2,(int)Math.Round(timeline.Length*100.0/doc.Fps));
        string part=dest+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            Check(cancel);
            using(var stream=new FileStream(part,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            using(var writer=new BinaryWriter(stream))
            {
                writer.Write(Encoding.ASCII.GetBytes("GIF89a"));
                writer.Write((ushort)size.Width);writer.Write((ushort)size.Height);
                writer.Write((byte)0xf7);writer.Write((ushort)0);
                var lookup=Palette(writer,doc,plan,timeline,cancel);
                if(plan.Loop)
                {
                    writer.Write(new byte[]{0x21,0xff,11});
                    writer.Write(Encoding.ASCII.GetBytes("NETSCAPE2.0"));
                    writer.Write(new byte[]{3,1,0,0,0});
                }
                var codec=new Lzw(writer);
                var row=new int[size.Width];
                byte[] current=new byte[size.Width*size.Height],previous=null;
                for(int i=0;i<count;i++)
                {
                    Check(cancel);
                    int k=timeline[(int)((long)i*timeline.Length/count)];
                    using(var image=doc.Render(k,plan,size))Copy(image,row,null,lookup,current);
                    int delay=(int)(((long)(i+1)*duration+count/2)/count-((long)i*duration+count/2)/count);
                    codec.Frame(current,previous,size,delay,cancel);
                    var next=previous;previous=current;current=next??new byte[previous.Length];
                    if(i%Math.Max(1,rate/2)==0)progress(i*100/count);
                }
                writer.Write((byte)0x3b);
            }
            Check(cancel);File.Move(part,dest);
        }
        finally{if(File.Exists(part))File.Delete(part);}
    }
}
