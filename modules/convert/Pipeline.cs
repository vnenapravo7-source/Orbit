using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Drawing.Imaging;
using System.Collections.Generic;

sealed partial class Conversion
{
    internal static string Destination(ConvertSource item,string extension)
    {
        return Path.ChangeExtension(item.File.FullName,(item.Kind==ContentKind.Pdf?"orbit-pages-":"orbit.")+extension.ToLowerInvariant());
    }
    internal static void Preflight(ConvertSource[] items,string ext)
    {
        if(!ConvertSource.CommonTargets(items).Contains(ext)) throw new InvalidDataException("Формат недоступен для этого типа файлов.");
        var planned=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var item in items)
        {
            string dest=Destination(item,ext);
            if(!planned.Add(dest)) throw new IOException("Одинаковые имена копий. Выберите файлы по отдельности.");
            if(File.Exists(dest) || Directory.Exists(dest)) throw new IOException("Копия уже существует. "+dest);
        }
    }
    internal void Run(ConvertSource[] items,string ext,bool download)
    {
        Preflight(items,ext);
        if(download && !CheckInstallation()) Install();
        if(!Installed && items.Any(item=>item.NeedsCodec(ext)))
            throw new InvalidOperationException("Сначала разрешите загрузку пакета FFmpeg.");
        var staged=new List<KeyValuePair<string,string>>();
        try
        {
            foreach(var item in items)
            {
                Status("Преобразование "+(staged.Count+1)+" из "+items.Length);
                string temp=Temporary(item.File.DirectoryName,ext);
                staged.Add(new KeyValuePair<string,string>(temp,Destination(item,ext)));
                using(var guard=File.Open(item.File.FullName,FileMode.Open,FileAccess.Read,FileShare.Read))
                {
                    if(guard.Length!=item.File.Length || (File.GetAttributes(item.File.FullName)&FileAttributes.ReparsePoint)!=0)
                        throw new IOException("Исходный файл изменился. Выберите его заново.");
                    switch(item.Kind)
                    {
                        case ContentKind.Image: Photo(item,temp,ext); break;
                        case ContentKind.Audio: case ContentKind.Video: Media(item,temp,ext); break;
                        case ContentKind.Document: Documents.Write(item,temp,ext,Check); break;
                        case ContentKind.Pdf:
                            Directory.CreateDirectory(temp);
                            WindowsPdf.Export(item.File.FullName,temp,ext,Status);
                            break;
                    }
                }
            }
            Check();
            foreach(var file in staged)
            {
                if(items[0].Kind==ContentKind.Pdf) Directory.Move(file.Key,file.Value);
                else File.Move(file.Key,file.Value);
            }
        }
        finally
        {
            foreach(var file in staged)
            {
                if(File.Exists(file.Key)) File.Delete(file.Key);
                else if(Directory.Exists(file.Key))
                {
                    foreach(string page in Directory.GetFiles(file.Key,"???."+ext.ToLowerInvariant())) File.Delete(page);
                    Directory.Delete(file.Key);
                }
            }
        }
    }
    Image Source(ConvertSource item)
    {
        if(item.Format=="HEIC" || item.Format=="AVIF") return ReadHeif(item);
        if(item.Format=="TGA") return ReadTga(item.File.FullName);
        if(item.Format=="PPM" || item.Format=="PGM") return ReadNetpbm(item.File.FullName);
        if(item.Format=="WEBP")
        {
            if(item.File.Length>32*1024*1024) throw new IOException("WebP больше 32 МиБ.");
            return Tool.WebP(File.ReadAllBytes(item.File.FullName));
        }
        return Image.FromFile(item.File.FullName);
    }
    static void Orient(Image image)
    {
        if(!image.PropertyIdList.Contains(0x112))return;
        byte[] value=image.GetPropertyItem(0x112).Value;
        if(value==null || value.Length<2) return;
        int n=BitConverter.ToUInt16(value,0);
        var orientation=new[]{RotateFlipType.RotateNoneFlipNone,RotateFlipType.RotateNoneFlipX,
            RotateFlipType.Rotate180FlipNone,RotateFlipType.Rotate180FlipX,RotateFlipType.Rotate90FlipX,
            RotateFlipType.Rotate90FlipNone,RotateFlipType.Rotate270FlipX,RotateFlipType.Rotate270FlipNone};
        if(n>1 && n<=8) image.RotateFlip(orientation[n-1]);
        image.RemovePropertyItem(0x112);
    }
    internal static void CheckImageSize(Size size,bool heic)
    {
        int limit=heic?Heic.MaxPixels:32000000;
        if(size.Width<1 || size.Height<1 || (long)size.Width*size.Height>limit)
            throw new IOException("Нужно изображение до "+(limit/1000000)+" Мп.");
    }
    void Photo(ConvertSource item,string path,string ext)
    {
        using(var image=Source(item))
        {
            CheckImageSize(image.Size,item.Format=="HEIC" || ext=="HEIC");
            if(item.Format=="JPG" || item.Format=="TIFF") Orient(image);
            if(ext=="HEIC" || ext=="WEBP" || ext=="AVIF") { EncodePhoto(image,path,ext); return; }
            using(var output=File.Open(path,FileMode.CreateNew,FileAccess.Write))
            {
                if(ext=="TGA" || ext=="PGM" || ext=="PPM") WriteRaster(image,ext,output);
                else if(ext=="ICO")
                {
                    using(var square=new Bitmap(256,256))
                    using(var g=Graphics.FromImage(square))
                    using(var png=new MemoryStream())
                    using(var writer=new BinaryWriter(output))
                    {
                        float factor=256f/Math.Max(image.Width,image.Height);
                        float w=image.Width*factor,h=image.Height*factor;
                        g.InterpolationMode=System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.DrawImage(image,(256-w)/2,(256-h)/2,w,h);
                        square.Save(png,ImageFormat.Png);
                        writer.Write(new byte[]{0,0,1,0,1,0,0,0,0,0,1,0,32,0});
                        writer.Write((int)png.Length);
                        writer.Write(22);
                        png.WriteTo(output);
                    }
                }
                else if(ext=="JPG" || ext=="BMP" || ext=="PDF")
                {
                    using(var flat=new Bitmap(image.Width,image.Height,PixelFormat.Format24bppRgb))
                    using(var g=Graphics.FromImage(flat))
                    {
                        g.Clear(Color.White);
                        g.DrawImageUnscaled(image,0,0);
                        if(ext=="PDF") PdfPages.Photo(output,flat);
                        else flat.Save(output,ext=="JPG"?ImageFormat.Jpeg:ImageFormat.Bmp);
                    }
                }
                else image.Save(output,ext=="GIF"?ImageFormat.Gif:ext=="TIFF"?ImageFormat.Tiff:ImageFormat.Png);
            }
        }
    }
    static int NetpbmNumber(BinaryReader input)
    {
        int c=input.ReadByte();
        while(c<=32 || c=='#')
        {
            if(c=='#') while(c!='\n') c=input.ReadByte();
            c=input.ReadByte();
        }
        if(c<'0' || c>'9') throw new InvalidDataException("Некорректный заголовок PPM/PGM.");
        int n=0;
        while(c>='0' && c<='9')
        {
            n=checked(n*10+c-'0');
            c=input.ReadByte();
        }
        if(c>32) throw new InvalidDataException("Некорректный размер PPM/PGM.");
        if(c=='\r' && input.ReadByte()!='\n') input.BaseStream.Position--;
        return n;
    }
    static Bitmap ReadNetpbm(string path)
    {
        using(var reader=new BinaryReader(File.OpenRead(path)))
        {
            reader.ReadByte();
            int bpp=reader.ReadByte()=='5'?1:3;
            int w=NetpbmNumber(reader),h=NetpbmNumber(reader);
            if(w<1 || h<1 || (long)w*h>32000000 || NetpbmNumber(reader)!=255)
                throw new InvalidDataException("Нужен PPM/PGM 8 бит до 32 Мп.");
            var image=new Bitmap(w,h,PixelFormat.Format24bppRgb);
            try
            {
                var bits=image.LockBits(new Rectangle(0,0,w,h),ImageLockMode.WriteOnly,image.PixelFormat);
                try
                {
                    byte[] line=new byte[w*3];
                    for(int y=0;y<h;y++)
                    {
                        var bytes=reader.ReadBytes(w*bpp);
                        if(bytes.Length!=w*bpp) throw new EndOfStreamException();
                        for(int x=0;x<w;x++) for(int c=0;c<3;c++)
                            line[x*3+c]=bytes[x*bpp+(bpp==1?0:2-c)];
                        System.Runtime.InteropServices.Marshal.Copy(line,0,IntPtr.Add(bits.Scan0,y*bits.Stride),line.Length);
                    }
                }
                finally { image.UnlockBits(bits); }
                return image;
            }
            catch { image.Dispose(); throw; }
        }
    }
    // TGA type 2 uses little-endian BGRA pixels. Accept both vertical origins.
    static Bitmap ReadTga(string file)
    {
        using (var input = new BinaryReader(File.OpenRead(file)))
        {
            var h = input.ReadBytes(18);
            if (h.Length != 18 || h[1] != 0 || h[2] != 2 || (h[16] != 24 && h[16] != 32) || (h[17] & 0xd0) != 0)
                throw new IOException("Поддерживается несжатый TGA 24/32 бит без палитры.");
            int width = h[12]+256*h[13], height = h[14]+256*h[15], bpp = h[16]/8;
            long pixels = (long)width*height;
            if (pixels == 0 || pixels > 32000000 || 18+h[0]+pixels*bpp > input.BaseStream.Length)
                throw new IOException("Недопустимый размер TGA.");
            input.BaseStream.Position += h[0];
            var bitmap = new Bitmap(width,height,PixelFormat.Format32bppArgb);
            try
            {
                var data = bitmap.LockBits(new Rectangle(0,0,width,height),ImageLockMode.WriteOnly,bitmap.PixelFormat);
                try
                {
                    byte[] line = new byte[width*4];
                    for (int i=0; i<height; ++i)
                    {
                        int y = (h[17]&32)!=0 ? i : height-1-i;
                        var source = input.ReadBytes(width*bpp);
                        for (int x=0; x<width; ++x)
                        {
                            line[x*4] = source[x*bpp];
                            line[x*4+1] = source[x*bpp+1];
                            line[x*4+2] = source[x*bpp+2];
                            line[x*4+3] = bpp == 3 || (h[17]&15)==0 ? (byte)255 : source[x*bpp+3];
                        }
                        System.Runtime.InteropServices.Marshal.Copy(line,0,IntPtr.Add(data.Scan0,y*data.Stride),line.Length);
                    }
                }
                finally { bitmap.UnlockBits(data); }
                return bitmap;
            }
            catch { bitmap.Dispose(); throw; }
        }
    }
    static void WriteRaster(Image image, string format, Stream target)
    {
        int w = image.Width, h = image.Height;
        bool tga = format == "TGA", gray = format == "PGM";
        if (tga)
        {
            if (w>65535 || h>65535) throw new IOException("Размер TGA больше 65 535 пикселей по стороне.");
            target.Write(new byte[] {0,0,2,0,0,0,0,0,0,0,0,0,(byte)w,(byte)(w>>8),(byte)h,(byte)(h>>8),32,40},0,18);
        }
        else
        {
            var header = System.Text.Encoding.ASCII.GetBytes((gray?"P5":"P6")+"\n"+w+" "+h+"\n255\n");
            target.Write(header,0,header.Length);
        }
        using (var canvas = new Bitmap(w,h,PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(canvas))
            {
                if (!tga) g.Clear(Color.White);
                g.DrawImageUnscaled(image,0,0);
            }
            var data = canvas.LockBits(new Rectangle(0,0,w,h),ImageLockMode.ReadOnly,canvas.PixelFormat);
            try
            {
                byte[] row = new byte[w*4];
                for (int y=0; y<h; ++y)
                {
                    System.Runtime.InteropServices.Marshal.Copy(IntPtr.Add(data.Scan0,y*data.Stride),row,0,row.Length);
                    if (!tga) for (int x=0; x<w; ++x)
                    {
                        byte b = row[x*4], green = row[x*4+1], r = row[x*4+2];
                        if (gray) row[x] = (byte)((77*r+150*green+29*b+128)>>8);
                        else { row[x*3]=r; row[x*3+1]=green; row[x*3+2]=b; }
                    }
                    target.Write(row,0,tga ? row.Length : gray ? w : w*3);
                }
            }
            finally { canvas.UnlockBits(data); }
        }
    }
}
