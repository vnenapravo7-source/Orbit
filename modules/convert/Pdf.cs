using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Drawing;
using System.Drawing.Imaging;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;

// Each page is an independent JPEG stream. Rasterizing text makes Cyrillic
// portable without embedding an OS font or accepting raw document PDF syntax.
sealed class PdfPages
{
    readonly Stream file;
    readonly List<long> offsets=new List<long>();
    int pages;
    PdfPages(Stream output)
    {
        file=output;
        Write("%PDF-1.4\n");
        Object("<< /Type /Catalog /Pages 2 0 R >>\nendobj");
        offsets.Add(0); // Pages tree is written once the count is known.
    }
    void Write(string text)
    {
        byte[] bytes=Encoding.ASCII.GetBytes(text);
        file.Write(bytes,0,bytes.Length);
    }
    void Object(string value)
    {
        offsets.Add(file.Position);
        Write(offsets.Count+" 0 obj\n"+value+"\n");
    }
    void Add(Bitmap flat,int width,int height)
    {
        int image=offsets.Count+2;
        Object("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 "+width+" "+height+
            "] /Resources << /XObject << /I "+image+" 0 R >> >> /Contents "+(image+1)+" 0 R >>\nendobj");
        using(var jpeg=new MemoryStream())
        {
            flat.Save(jpeg,ImageFormat.Jpeg);
            Object("<< /Type /XObject /Subtype /Image /ColorSpace /DeviceRGB /BitsPerComponent 8 /Width "+
                flat.Width+" /Height "+flat.Height+" /Filter /DCTDecode /Length "+jpeg.Length+" >>\nstream");
            jpeg.WriteTo(file);
            Write("\nendstream\nendobj\n");
        }
        string drawing="q "+width+" 0 0 "+height+" 0 0 cm /I Do Q\n";
        Object("<< /Length "+drawing.Length+" >>\nstream\n"+drawing+"endstream\nendobj");
        pages++;
    }
    void Complete()
    {
        offsets[1]=file.Position;
        Write("2 0 obj\n<< /Type /Pages /Count "+pages+" /Kids [");
        for(int p=0;p<pages;p++) Write((3+p*3)+" 0 R ");
        Write("] >>\nendobj\n");
        long table=file.Position;
        Write("xref\n0 "+(offsets.Count+1)+"\n0000000000 65535 f \n");
        foreach(long offset in offsets) Write(offset.ToString("D10",CultureInfo.InvariantCulture)+" 00000 n \n");
        Write("trailer\n<< /Size "+(offsets.Count+1)+" /Root 1 0 R >>\nstartxref\n"+table+"\n%%EOF\n");
    }
    internal static void Photo(Stream file,Bitmap image)
    {
        var doc=new PdfPages(file);
        double factor=Math.Min(.75,1200d/Math.Max(image.Width,image.Height));
        doc.Add(image,Math.Max(1,(int)Math.Round(image.Width*factor)),Math.Max(1,(int)Math.Round(image.Height*factor)));
        doc.Complete();
    }
    internal static void Text(Stream file,string text,Action check)
    {
        var doc=new PdfPages(file);
        using(var page=new Bitmap(1240,1754,PixelFormat.Format24bppRgb))
        using(var g=Graphics.FromImage(page))
        using(var font=new Font("Segoe UI",24,GraphicsUnit.Pixel))
        using(var format=new StringFormat(StringFormat.GenericTypographic))
        {
            format.FormatFlags|=StringFormatFlags.LineLimit|StringFormatFlags.MeasureTrailingSpaces;
            g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            var bounds=new RectangleF(90,92,1060,1570);
            text=text.TrimEnd(' ','\r','\n','\t');
            int position=0;
            do
            {
                check();
                if(doc.pages>=256) throw new InvalidDataException("Для PDF доступно до 256 страниц текста.");
                g.Clear(Color.White);
                string part=text.Substring(position,Math.Min(32768,text.Length-position));
                if(part.Length>0)
                {
                    int chars,lines;
                    g.MeasureString(part,font,bounds.Size,format,out chars,out lines);
                    if(chars==0 && part[0]=='\n') chars=1;
                    if(chars<=0 || chars>part.Length) throw new InvalidDataException("Невозможно разбить текст на страницы.");
                    g.DrawString(part.Substring(0,chars),font,Brushes.Black,bounds,format);
                    position+=chars;
                }
                doc.Add(page,595,842);
            } while(position<text.Length);
        }
        doc.Complete();
    }
}

static class WindowsPdf
{
    static Type Runtime(string name)
    {
        return Type.GetType("Windows."+name+", Windows, ContentType=WindowsRuntime",true);
    }
    static object Wait(object operation,Type type)
    {
        var extensions=Type.GetType("System.WindowsRuntimeSystemExtensions, System.Runtime.WindowsRuntime, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089",true);
        var method=extensions.GetMethods().First(m=>m.Name=="AsTask" && m.GetParameters().Length==1 &&
            m.GetParameters()[0].ParameterType.Name==(type==null?"IAsyncAction":"IAsyncOperation`1"));
        if(type!=null) method=method.MakeGenericMethod(type);
        var task=(Task)method.Invoke(null,new[]{operation});
        if(!task.Wait(60000)) throw new TimeoutException("Windows не ответила за минуту.");
        return type==null?null:task.GetType().GetProperty("Result").GetValue(task);
    }
    // Windows.Data.Pdf renders a page at a time. No web view or PDF scripts.
    internal static void Export(string path,string directory,string format,Action<string> progress)
    {
        var storage=Runtime("Storage.StorageFile");
        var pdf=Runtime("Data.Pdf.PdfDocument");
        var file=Wait(storage.GetMethod("GetFileFromPathAsync").Invoke(null,new object[]{path}),storage);
        var load=pdf.GetMethods().First(m=>m.Name=="LoadFromFileAsync" && m.GetParameters().Length==1);
        dynamic document=Wait(load.Invoke(null,new[]{file}),pdf);
        int pageCount=checked((int)document.PageCount);
        if(pageCount<1 || pageCount>256) throw new InvalidDataException("Доступно от 1 до 256 страниц PDF.");
        for(int i=0;i<pageCount;i++)
        {
            progress("Страница "+(i+1)+" из "+pageCount);
            dynamic page=document.GetPage((uint)i);
            dynamic stream=Activator.CreateInstance(Runtime("Storage.Streams.InMemoryRandomAccessStream"));
            using((IDisposable)page)
            using((IDisposable)stream)
            {
                dynamic options=Activator.CreateInstance(Runtime("Data.Pdf.PdfPageRenderOptions"));
                double w=page.Size.Width,h=page.Size.Height;
                if(!(w>0 && h>0)) throw new InvalidDataException("Неизвестный размер страницы.");
                double scale=Math.Min(2,3000/Math.Max(w,h));
                options.DestinationWidth=(uint)Math.Max(1,Math.Round(w*scale));
                options.DestinationHeight=(uint)Math.Max(1,Math.Round(h*scale));
                Wait((object)page.RenderToStreamAsync(stream,options),null);
                stream.Seek(0UL);
                dynamic reader=Activator.CreateInstance(Runtime("Storage.Streams.DataReader"),new object[]{stream});
                using((IDisposable)reader)
                {
                    uint size=checked((uint)stream.Size);
                    if(size>48000000) throw new InvalidDataException("Слишком большая страница PDF.");
                    Wait((object)reader.LoadAsync(size),typeof(uint));
                    var bytes=new byte[size];
                    reader.ReadBytes(bytes);
                    string name=(i+1).ToString("D3",CultureInfo.InvariantCulture)+"."+format.ToLowerInvariant();
                    using(var input=new MemoryStream(bytes))
                    using(var image=Image.FromStream(input))
                    using(var output=File.Open(Path.Combine(directory,name),FileMode.CreateNew,FileAccess.Write))
                        image.Save(output,format=="PNG"?ImageFormat.Png:format=="JPG"?ImageFormat.Jpeg:ImageFormat.Tiff);
                }
            }
        }
    }
}
