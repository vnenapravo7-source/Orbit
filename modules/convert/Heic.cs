using System;
using System.IO;
using System.Text;
using System.Drawing;

// FFmpeg can decode tiled HEIF and encode HEVC, but it does not mux HEIC.
// Take the single hvc1 sample from our own temporary MP4 and store it as a
// primary image item (ISO/IEC 23008-12). Never reinterpret an MP4 as a photo.
static class Heic
{
    // Modern phones can produce 8064 × 6048 (48.8 MP) images. Allow the
    // padded 8192 × 6144 tile grid without raising the movie decoder limit.
    internal const int MaxPixels=52000000;
    static int Number(byte[] data,int at)
    {
        if(at<0 || at>data.Length-4) throw new InvalidDataException("Обрезан заголовок HEVC.");
        return data[at]<<24 | data[at+1]<<16 | data[at+2]<<8 | data[at+3];
    }
    static int Find(byte[] data,int parent,int skip,string name)
    {
        int end=parent<0 ? data.Length : parent+Number(data,parent);
        int start=parent<0 ? 0 : parent+8+skip;
        for(int p=start;p<=end-8;)
        {
            int length=Number(data,p);
            if(length<8 || length>end-p) break;
            if(Encoding.ASCII.GetString(data,p+4,4)==name) return p;
            p+=length;
        }
        throw new InvalidDataException("В HEVC нет блока "+name+".");
    }
    static byte[] Words(int bytes,params int[] list)
    {
        byte[] result=new byte[list.Length*bytes];
        int p=0;
        foreach(int n in list) for(int b=bytes-1;b>=0;b--) result[p++]=(byte)(n>>(8*b));
        return result;
    }
    static byte[] U16(params int[] list) { return Words(2,list); }
    static byte[] U32(params int[] list) { return Words(4,list); }
    static byte[] Box(string type,params object[] fields)
    {
        using(var stream=new MemoryStream())
        {
            stream.Position=4;
            var id=Encoding.ASCII.GetBytes(type);
            stream.Write(id,0,4);
            foreach(object field in fields)
            {
                var bytes=field as byte[] ?? Encoding.ASCII.GetBytes((string)field);
                stream.Write(bytes,0,bytes.Length);
            }
            stream.Position=0;
            stream.Write(U32((int)stream.Length),0,4);
            return stream.ToArray();
        }
    }

    static byte[] Metadata(byte[] codec,int w,int h,int storedWidth,int storedHeight,int offset,int size)
    {
        byte[] handler=Box("hdlr",U32(0,0),"pict",U32(0,0,0),"sTools\0");
        byte[] primary=Box("pitm",U32(0),U16(1));
        byte[] location=Box("iloc",U32(0),U16(0x4400,1,1,0,1),U32(offset,size));
        byte[] info=Box("iinf",U32(0),U16(1),Box("infe",U32(0x02000000),U16(1,0),"hvc1\0"));
        byte[] dimensions=Box("ispe",U32(0,storedWidth,storedHeight));
        byte[] depth=Box("pixi",U32(0),new byte[]{3,8,8,8});
        byte[] colour=Box("colr","nclx",U16(1,13,1),new byte[]{0});
        bool cropped=w!=storedWidth || h!=storedHeight;
        byte[] crop=cropped ? Box("clap",U32(w,1,h,1,w-storedWidth,2,h-storedHeight,2)) : new byte[0];
        byte[] descriptions=Box("ipco",codec,dimensions,depth,colour,crop);
        byte[] properties=Box("ipma",U32(0,1),U16(1),
            cropped ? new byte[]{5,129,130,3,4,133} : new byte[]{4,129,130,3,4});
        return Box("meta",U32(0),handler,primary,location,info,Box("iprp",descriptions,properties));
    }

    internal static void Package(string video,string destination,int width,int height)
    {
        if(new FileInfo(video).Length>96L*1024*1024) throw new IOException("Слишком большой кадр HEVC.");
        byte[] data=File.ReadAllBytes(video);
        int container=-1;
        foreach(string name in new[]{"moov","trak","mdia","minf","stbl"}) container=Find(data,container,0,name);
        int sample=Find(data,Find(data,container,0,"stsd"),8,"hvc1");
        int config=Find(data,sample,78,"hvcC"), payload=Find(data,-1,0,"mdat");
        int length=Number(data,payload)-8,location=Find(data,container,0,"stsz");
        int w=data[sample+32]*256+data[sample+33],h=data[sample+34]*256+data[sample+35];
        if(length<=0 || Number(data,location+12)!=length || Number(data,location+16)!=1 ||
            Number(data,config)<31 || Number(data,config)>65536 || width<1 || height<1 ||
            w!=Math.Max(16,(width+1)&~1) || h!=Math.Max(16,(height+1)&~1))
            throw new InvalidDataException("Неожиданные параметры кадра HEVC.");
        var codec=new byte[Number(data,config)];
        Buffer.BlockCopy(data,config,codec,0,codec.Length);
        byte[] fileType=Box("ftyp","heic",U32(0),"heicmif1");
        int offset=fileType.Length+Metadata(codec,width,height,w,h,0,length).Length+8;
        byte[] meta=Metadata(codec,width,height,w,h,offset,length);
        using(var target=File.Open(destination,FileMode.CreateNew,FileAccess.Write))
        {
            target.Write(fileType,0,fileType.Length);
            target.Write(meta,0,meta.Length);
            target.Write(data,payload,length+8);
        }
    }
    // Chroma subsampling requires even dimensions. Use the exact clean aperture
    // of our files instead of letting FFmpeg round an odd crop down by one.
    internal static Size ExactCrop(string path)
    {
        using(var reader=new BinaryReader(File.OpenRead(path)))
        {
            byte[] data=reader.ReadBytes(131072);
            try
            {
                int meta=Find(data,-1,0,"meta");
                int handler=Find(data,meta,4,"hdlr");
                if(Number(data,handler)!=39 || Encoding.ASCII.GetString(data,handler+32,7)!="sTools\0") return Size.Empty;
                int props=Find(data,Find(data,meta,4,"iprp"),0,"ipco");
                int clap=Find(data,props,0,"clap");
                int w=Number(data,clap+8),h=Number(data,clap+16);
                if(Number(data,clap)==40 && w>0 && h>0 && (long)w*h<=MaxPixels) return new Size(w,h);
            }
            catch(InvalidDataException) { return Size.Empty; } // Standard decoder handles other HEIF layouts.
            return Size.Empty;
        }
    }
}
