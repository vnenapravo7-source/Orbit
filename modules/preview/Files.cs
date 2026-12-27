using System;
using System.IO;
using System.IO.Compression;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Text;
using System.Runtime.InteropServices;
using Media = System.Windows.Media;

partial class Tool
{
    const int TextLimit=131072;
    const int ListLimit=300;
    static string Clip(string value)
    {
        if(value.Length<=TextLimit)return value;
        int n=TextLimit-1;
        if(Char.IsHighSurrogate(value[n-1]))n--;
        return value.Substring(0,n)+"…";
    }
    static string NameForDisplay(string name)
    {
        // Keep one line per entry. File names never become commands or links.
        return new string(name.Take(260).Select(c=>Char.IsControl(c) ||
            Char.GetUnicodeCategory(c)==System.Globalization.UnicodeCategory.Format ? ' ' : c).ToArray());
    }
    static string SizeLabel(long length)
    {
        return length>=1024*1024?String.Format("{0:0.##} МиБ",length/1048576d):
               length>=1024?String.Format("{0:0.#} КиБ",length/1024d):length+" Б";
    }
    static string DirectorySummary(string path)
    {
        var dir=new DirectoryInfo(path);
        var names=new System.Collections.Generic.List<string>();
        int files=0,folders=0;
        long bytes=0;
        bool more=false;
        int seen=0;
        foreach(var entry in dir.EnumerateFileSystemInfos())
        {
            if(++seen>2000){more=true;break;}
            if((entry.Attributes&(FileAttributes.Hidden|FileAttributes.System|FileAttributes.ReparsePoint|FileAttributes.Offline))!=0) continue;
            if(names.Count==ListLimit){more=true;break;}
            string label=NameForDisplay(entry.Name);
            var file=entry as FileInfo;
            if(file==null){folders++;names.Add("▸   "+label);}
            else
            {
                try{
                    long length=file.Length;
                    bytes=checked(bytes+length);
                    names.Add("     "+label+"      "+SizeLabel(length));
                    files++;
                }
                catch(FileNotFoundException){ /* A temporary file disappeared. */ }
            }
        }
        var summary=new StringBuilder(NameForDisplay(dir.Name)).Append("\r\n");
        summary.AppendFormat("Папок   {0}      Файлов   {1}      На этом уровне   {2}",folders,files,SizeLabel(bytes));
        if(more)summary.Append("      ·   Частичный список");
        summary.Append("\r\n\r\n");
        foreach(string name in names.OrderBy(n=>n.StartsWith("▸",StringComparison.Ordinal)?0:1).ThenBy(n=>n,StringComparer.CurrentCultureIgnoreCase))
            summary.Append(name).Append("\r\n");
        return Clip(summary.ToString());
    }
    static string ZipSummary(FileInfo file)
    {
        if(file.Length>256L*1024*1024)throw new IOException("Архив больше 256 МиБ.");
        using(var stream=file.OpenRead())
        using(var archive=new ZipArchive(stream,ZipArchiveMode.Read,false))
        {
            var list=new StringBuilder();
            int files=0;
            long total=0;
            if(archive.Entries.Count>50000)throw new InvalidDataException("Слишком много объектов для предпросмотра.");
            foreach(var entry in archive.Entries)
            {
                if(String.IsNullOrEmpty(entry.Name))continue;
                total=checked(total+entry.Length);
                if(++files>ListLimit)continue;
                list.Append(NameForDisplay(entry.FullName)).Append("      ").Append(SizeLabel(entry.Length)).Append("\r\n");
            }
            return Clip(String.Format("{0}\r\nФайлов   {1}      В архиве   {2}      После распаковки   {3}{4}\r\n\r\n{5}",
                NameForDisplay(file.Name),files,SizeLabel(file.Length),SizeLabel(total),
                files>ListLimit?"      ·   Первые "+ListLimit:"",list));
        }
    }
    static string OfficeText(FileInfo file)
    {
        string format=file.Extension.TrimStart('.').ToUpperInvariant();
        if(file.Length>(format=="RTF"?4L:32L)*1024*1024)throw new IOException("Документ слишком большой для просмотра.");
        string value=Documents.Read(file,format);
        if(String.IsNullOrWhiteSpace(value))return "В документе нет доступного текста.";
        return Clip(Clip(value).Replace("\r\n","\n").Replace('\r','\n').Replace("\n","\r\n"));
    }
    static string ReadPlain(string path)
    {
        try {return ReadChars(path,new UTF8Encoding(false,true));}
        catch(DecoderFallbackException) {return ReadChars(path,Encoding.GetEncoding(1251));}
    }
    static string ReadChars(string path, Encoding encoding)
    {
        using(var input=new StreamReader(path,encoding,true))
        {
            var buf=new char[TextLimit];
            int n=input.ReadBlock(buf,0,buf.Length);
            if(n!=0 && Char.IsHighSurrogate(buf[n-1]))n--;
            if(Array.IndexOf(buf,'\0',0,n)>=0) throw new InvalidDataException("Файл содержит двоичные данные.");
            return new string(buf,0,n);
        }
    }
    static void FixOrientation(Image image)
    {
        if(!image.PropertyIdList.Contains(0x0112))return;
        byte[] bytes=image.GetPropertyItem(0x0112).Value;
        if(bytes==null || bytes.Length<2)return;
        switch(BitConverter.ToUInt16(bytes,0))
        {
            case 2:image.RotateFlip(RotateFlipType.RotateNoneFlipX);break;
            case 3:image.RotateFlip(RotateFlipType.Rotate180FlipNone);break;
            case 4:image.RotateFlip(RotateFlipType.RotateNoneFlipY);break;
            case 5:image.RotateFlip(RotateFlipType.Rotate90FlipX);break;
            case 6:image.RotateFlip(RotateFlipType.Rotate90FlipNone);break;
            case 7:image.RotateFlip(RotateFlipType.Rotate270FlipX);break;
            case 8:image.RotateFlip(RotateFlipType.Rotate270FlipNone);break;
        }
    }
    // Read through the installed Windows Imaging Component codec. Never open
    // external references. The thumbnail request bounds output memory.
    static Bitmap WindowsPicture(FileInfo file)
    {
        if(file.Length>48L*1024*1024)throw new IOException("Изображение больше 48 МиБ.");
        using(var source=file.OpenRead())
        {
            var decoder=Media.Imaging.BitmapDecoder.Create(source,Media.Imaging.BitmapCreateOptions.DelayCreation,Media.Imaging.BitmapCacheOption.None);
            var frame=decoder.Frames[0];
            int w=frame.PixelWidth,h=frame.PixelHeight;
            if(w<1 || h<1 || (long)w*h>52000000 || Math.Max(w,h)>24000)throw new IOException("Слишком большое разрешение.");
            Media.Imaging.BitmapSource image=frame;
            if(Math.Max(w,h)>4096)
            {
                double scale=4096d/Math.Max(w,h);
                image=new Media.Imaging.TransformedBitmap(frame,new Media.ScaleTransform(scale,scale));
            }
            image=new Media.Imaging.FormatConvertedBitmap(image,Media.PixelFormats.Pbgra32,null,0);
            var output=new Bitmap(image.PixelWidth,image.PixelHeight,PixelFormat.Format32bppPArgb);
            try
            {
                var bits=output.LockBits(new Rectangle(Point.Empty,output.Size),ImageLockMode.WriteOnly,output.PixelFormat);
                try {image.CopyPixels(System.Windows.Int32Rect.Empty,bits.Scan0,bits.Stride*output.Height,bits.Stride);}
                finally{output.UnlockBits(bits);}
                return output;
            }
            catch {output.Dispose();throw;}
        }
    }
}
