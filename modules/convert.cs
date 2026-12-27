using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;
using System.Threading.Tasks;
class Tool : Orbit
{
    bool held, working, pressed, dragPopup;
    Point start;
    protected override bool ShowWithoutActivation
    {
        get {
            return true;
        }
    }
    static readonly string[] Formats = { "PNG", "JPG", "PDF", "ICO", "TIFF", "GIF", "BMP", "TGA", "PPM", "PGM", "MP4", "WMV", "TXT", "RTF", "HTML" };
    int highlighted = -1;
    DateTime release;
    [System.Runtime.InteropServices.DllImport("user32.dll",CharSet=System.Runtime.InteropServices.CharSet.Unicode)]
    static extern int GetClassName(IntPtr hwnd,System.Text.StringBuilder text,int count);
    static bool FromExplorer()
    {
        if (Environment.OSVersion.Platform != PlatformID.Win32NT) return false;
        var name = new System.Text.StringBuilder(80);
        GetClassName(GetForegroundWindow(),name,name.Capacity);
        return new[] { "CabinetWClass", "Progman", "WorkerW" }.Contains(name.ToString());
    }
    static int Sector(int x, int y, int diameter)
    {
        double radius = diameter/2.0;
        x -= diameter/2;
        y -= diameter/2;
        double distance = Math.Sqrt((double)x*x+(double)y*y);
        if (distance < radius*.46 || distance >= radius) return -1;
        double angle = Math.Atan2(y,x) + Math.PI/2 + Math.PI/Formats.Length;
        if (angle < 0) angle += 2*Math.PI;
        return (int)(angle*Formats.Length/(2*Math.PI)) % Formats.Length;
    }
    void Highlight(Point point)
    {
        int value = Sector(point.X,point.Y,ClientSize.Width);
        if (value != highlighted) { highlighted = value; Invalidate(); }
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        int size = ClientSize.Width, center = size/2;
        float step = 360f / Formats.Length;
        using (var ordinary = new SolidBrush(Surface.GetBrightness() < .5f ? Color.FromArgb(46,49,56) : Color.White))
        using (var chosen = new SolidBrush(Accent))
        using (var background = new SolidBrush(Surface))
        {
            for (int i=0;i<Formats.Length;i++)
                g.FillPie(i == highlighted ? chosen : ordinary,4,4,size-8,size-8,
                    i*step - 90 - step/2 + .75f,step-1.5f);
            g.FillEllipse(background, size*.27f,size*.27f,size*.46f,size*.46f);
            for (int i=0;i<Formats.Length;i++)
            {
                double angle = (i*step - 90)*Math.PI/180;
                var point = new Point(center+(int)(Math.Cos(angle)*size*.36),center+(int)(Math.Sin(angle)*size*.36));
                var label = new Rectangle(point.X-size/10,point.Y-size/16,size/5,size/8);
                TextRenderer.DrawText(g,Formats[i],Font,label,i == highlighted ?
                    (Surface.GetBrightness() < .5f ? Color.Black : Color.White) : Ink,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            }
            TextRenderer.DrawText(g,highlighted < 0 ? "Отмена" : "→ " + Formats[highlighted],Font,
                new Rectangle(size/4,size/4,size/2,size/2),Ink,TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }
    void Pick(int sector)
    {
        if (sector < 0 || working) { Hide(); return; }
        using (var picker = new OpenFileDialog {
            Title = "Преобразовать в " + Formats[sector], Multiselect = true,
            Filter = sector>=12 ? "Документы|*.txt;*.md;*.csv;*.tsv;*.rtf" :
                     sector>=10 ? "Видео|*.mp4;*.mov;*.avi;*.mkv;*.wmv;*.m4v;*.webm" : "Изображения|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.tif;*.tiff;*.ico;*.webp;*.tga" })
        {
            if (picker.ShowDialog(this) == DialogResult.OK) ConvertBatch(picker.FileNames,Formats[sector]);
        }
    }
    protected override void StartModule()
    {
        Text = "sTools · Конвертер";
        TopMost = true;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        DoubleBuffered = true;
        AllowDrop = true;
        AccessibleName = "Конвертер изображений, видео и документов. Выберите формат стрелками и нажмите Enter. Escape закрывает окно.";
        int size = Math.Max(380,Font.Height*22);
        ClientSize = new Size(size,size);
        using (var path = new System.Drawing.Drawing2D.GraphicsPath())
        {
            path.AddEllipse(ClientRectangle);
            Region = new Region(path);
        }
        KeyDown += (s,e) => {
            if (e.KeyCode == Keys.Escape) Hide();
            if (e.KeyCode == Keys.Enter) Pick(highlighted);
            if (e.KeyCode == Keys.Right || e.KeyCode == Keys.Down)
                highlighted = (highlighted+1)%Formats.Length;
            if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Up)
                highlighted = highlighted < 0 ? Formats.Length-1 : (highlighted + Formats.Length-1)%Formats.Length;
            Invalidate();
        };
        MouseMove += (s,e) => Highlight(e.Location);
        MouseClick += (s,e) => Pick(e.Button == MouseButtons.Left ? Sector(e.X,e.Y,Width) : -1);
        DragEnter += DragPosition;
        DragOver += DragPosition;
        DragLeave += delegate { highlighted = -1; Invalidate(); };
        DragDrop += (s,e) => {
            DragPosition(s,e);
            if (e.Effect == DragDropEffects.Copy && highlighted >= 0)
                ConvertBatch(e.Data.GetData(DataFormats.FileDrop) as string[], Formats[highlighted]);
            else Hide();
        };
        Hotkey(Keys.C,Open);
        Every(50,delegate {
            bool down = Down(Keys.LButton);
            if (down && !pressed) start = Cursor.Position;
            pressed = down;
            bool now = down && Down(Keys.ControlKey) &&
                (Math.Abs(start.X-Cursor.Position.X)>6 || Math.Abs(start.Y-Cursor.Position.Y)>6);
            if (down) release = DateTime.UtcNow.AddMilliseconds(170);
            if (dragPopup && ((!down && DateTime.UtcNow > release) || Down(Keys.Escape)))
            {
                dragPopup = false;
                Hide();
            }
            if (!held && now && !working && !Visible && FromExplorer())
            {
                Open();
                dragPopup = true;
            }
            held = now;
        });
    }
    void DragPosition(object sender, DragEventArgs e)
    {
        Highlight(PointToClient(new Point(e.X,e.Y)));
        e.Effect = !working && highlighted >= 0 && (e.AllowedEffect & DragDropEffects.Copy) != 0 &&
            e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
    }
    async void ConvertBatch(string[] paths, string ext)
    {
        if (paths == null || paths.Length == 0) return;
        working = true;
        Hide();
        try
        {
            var completion = new TaskCompletionSource<bool>();
            var worker = new System.Threading.Thread(() => {
                try { ConvertFiles(paths,ext); completion.SetResult(true); }
                catch (Exception ex) { completion.SetException(ex); }
            }) { IsBackground=true };
            worker.SetApartmentState(System.Threading.ApartmentState.STA);
            worker.Start();
            await completion.Task;
            Warn("Готово файлов: " + paths.Length + ". Копии .orbit." + ext.ToLowerInvariant() +
                 " сохранены рядом с оригиналами.");
        }
        catch (Exception ex) { Warn(ex.Message); }
        finally { working = false; }
    }
    protected override void Open()
    {
        if (working) return;
        highlighted = -1;
        Invalidate();
        Rectangle r = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(Math.Max(r.Left, Math.Min(r.Right - Width, Cursor.Position.X - Width / 2)),
                             Math.Max(r.Top, Math.Min(r.Bottom - Height, Cursor.Position.Y - Height / 2)));
        Show();
        if (!Down(Keys.LButton)) Activate();
    }
    static Image Source(FileInfo info)
    {
        if (info.Extension.Equals(".tga",StringComparison.OrdinalIgnoreCase)) return ReadTga(info.FullName);
        if (!info.Extension.Equals(".webp",StringComparison.OrdinalIgnoreCase)) return Image.FromFile(info.FullName);
        if (info.Length > 32*1024*1024) throw new IOException("WebP больше 32 МиБ");
        return DecodeWebP(File.ReadAllBytes(info.FullName));
    }
    // A single flattened image. No scripts, external references or user-supplied PDF syntax.
    static void WritePdf(Bitmap flat, MemoryStream target)
    {
        var offsets = new System.Collections.Generic.List<long>();
        Action<string> write = text => {
            var bytes = System.Text.Encoding.ASCII.GetBytes(text);
            target.Write(bytes,0,bytes.Length);
        };
        Action<string> obj = body => {
            offsets.Add(target.Position);
            write(offsets.Count + " 0 obj\n" + body + "\n");
        };
        write("%PDF-1.4\n");
        obj("<< /Type /Catalog /Pages 2 0 R >>\nendobj");
        obj("<< /Type /Pages /Count 1 /Kids [3 0 R] >>\nendobj");
        double k = Math.Min(.75, 1200.0/Math.Max(flat.Width,flat.Height));
        int w = Math.Max(1,(int)Math.Round(flat.Width*k)), h = Math.Max(1,(int)Math.Round(flat.Height*k));
        obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 "+w+" "+h+"] /Resources << /XObject << /I 4 0 R >> >> /Contents 5 0 R >>\nendobj");
        using (var jpeg = new MemoryStream())
        {
            flat.Save(jpeg,ImageFormat.Jpeg);
            obj("<< /Type /XObject /Subtype /Image /ColorSpace /DeviceRGB /BitsPerComponent 8 /Width " + flat.Width +
                " /Height " + flat.Height + " /Filter /DCTDecode /Length " + jpeg.Length + " >>\nstream");
            jpeg.WriteTo(target);
            write("\nendstream\nendobj\n");
        }
        string content = "q "+w+" 0 0 "+h+" 0 0 cm /I Do Q\n";
        obj("<< /Length "+content.Length+" >>\nstream\n"+content+"endstream\nendobj");
        long table = target.Position;
        write("xref\n0 6\n0000000000 65535 f \n");
        foreach (var offset in offsets) write(offset.ToString("D10",System.Globalization.CultureInfo.InvariantCulture)+" 00000 n \n");
        write("trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n"+table+"\n%%EOF\n");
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
    static void WriteRaster(Image image, string format, MemoryStream target)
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
    // Keep file names out of the PowerShell source, including apostrophes, $, and brackets.
    // Use the Windows media codecs; no external encoder or network access.
    const string Transcode = @"
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$null=[Windows.Storage.StorageFile,Windows.Storage,ContentType=WindowsRuntime]
$null=[Windows.Media.MediaProperties.MediaEncodingProfile,Windows.Media.MediaProperties,ContentType=WindowsRuntime]
$null=[Windows.Media.Transcoding.MediaTranscoder,Windows.Media.Transcoding,ContentType=WindowsRuntime]
$null=[Windows.Media.Transcoding.PrepareTranscodeResult,Windows.Media.Transcoding,ContentType=WindowsRuntime]
$methods=[System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Length -eq 1 }
function WaitResult($op,$type) {
 $m=$methods | Where-Object { $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' } | Select-Object -First 1
 $task=$m.MakeGenericMethod($type).Invoke($null,@($op))
 return $task.GetAwaiter().GetResult()
}
$source=WaitResult ([Windows.Storage.StorageFile]::GetFileFromPathAsync($env:ST_INPUT)) ([Windows.Storage.StorageFile])
$dest=WaitResult ([Windows.Storage.StorageFile]::GetFileFromPathAsync($env:ST_OUTPUT)) ([Windows.Storage.StorageFile])
$profile=if ($env:ST_FORMAT -eq 'MP4') { [Windows.Media.MediaProperties.MediaEncodingProfile]::CreateMp4('Auto') } else { [Windows.Media.MediaProperties.MediaEncodingProfile]::CreateWmv('Auto') }
$t=[Windows.Media.Transcoding.MediaTranscoder]::new()
$r=WaitResult ($t.PrepareFileTranscodeAsync($source,$dest,$profile)) ([Windows.Media.Transcoding.PrepareTranscodeResult])
if (!$r.CanTranscode) { throw $r.FailureReason }
$m=$methods | Where-Object { $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncActionWithProgress`1' } | Select-Object -First 1
$task=$m.MakeGenericMethod([double]).Invoke($null,@($r.TranscodeAsync()))
$task.GetAwaiter().GetResult()
";
    static void Video(FileInfo source,string target,string ext)
    {
        if (Environment.OSVersion.Platform!=PlatformID.Win32NT) throw new PlatformNotSupportedException("Требуются кодеки Windows.");
        var start=new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe"),
            "-NoLogo -NoProfile -NonInteractive -Command \"" + Transcode + "\"") {
            UseShellExecute=false, CreateNoWindow=true, WorkingDirectory=Environment.SystemDirectory };
        start.EnvironmentVariables["ST_INPUT"]=source.FullName;
        start.EnvironmentVariables["ST_OUTPUT"]=target;
        start.EnvironmentVariables["ST_FORMAT"]=ext;
        using (var process=System.Diagnostics.Process.Start(start))
        {
            if (!process.WaitForExit(3600000))
            {
                process.Kill();
                process.WaitForExit(3000);
                throw new TimeoutException("Время конвертации превысило час.");
            }
            if (process.ExitCode!=0 || new FileInfo(target).Length==0)
                throw new IOException("Windows не удалось преобразовать видео. Проверьте кодеки и доступ к PowerShell.");
        }
    }
    static void ConvertOther(FileInfo source,string output,string ext)
    {
        bool video=ext=="MP4" || ext=="WMV";
        var allowed=video ? new[]{".mp4",".mov",".avi",".mkv",".wmv",".m4v",".webm"} :
            new[]{".txt",".md",".csv",".tsv",".rtf"};
        if (!allowed.Contains(source.Extension.ToLowerInvariant()) ||
            source.Length > (video ? 8L*1024*1024*1024 : 4L*1024*1024))
            throw new IOException(video ? "Выберите локальный видеофайл до 8 ГиБ." : "Нужен текстовый документ до 4 МиБ.");
        string tmp=Path.Combine(source.DirectoryName,Guid.NewGuid().ToString("N")+"."+ext.ToLowerInvariant());
        using(File.Open(tmp, FileMode.CreateNew, FileAccess.Write)) {}
        try
        {
            if (video) Video(source,tmp,ext);
            else
            {
                string plain;
                using (var box=new RichTextBox { DetectUrls=false })
                {
                    if (source.Extension.Equals(".rtf",StringComparison.OrdinalIgnoreCase))
                        box.LoadFile(source.FullName,RichTextBoxStreamType.RichText);
                    else box.Text=File.ReadAllText(source.FullName,new System.Text.UTF8Encoding(false,true));
                    plain=box.Text;
                    if (ext=="RTF") box.SaveFile(tmp,RichTextBoxStreamType.RichText);
                    else File.WriteAllText(tmp,ext=="HTML" ? "<!doctype html><meta charset=utf-8><pre>"+
                        System.Net.WebUtility.HtmlEncode(plain)+"</pre>" : plain);
                }
            }
            File.Move(tmp,output);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }
    static void ConvertFiles(string[] paths, string ext)
    {
        foreach (var path in paths)
        {
            var info = new FileInfo(path);
            if (info.FullName.StartsWith(@"\\") || new DriveInfo(info.FullName.Substring(0, 3)).DriveType == DriveType.Network ||
                !info.Exists || (info.Attributes & FileAttributes.ReparsePoint)!=0)
                throw new IOException("Выберите локальный файл.");
            string output = Path.ChangeExtension(info.FullName, "orbit." + ext.ToLowerInvariant());
            if (File.Exists(output)) throw new IOException("Файл уже существует: "+output);
            int index=Array.IndexOf(Formats,ext);
            if (index<0) throw new InvalidDataException("Неизвестный формат.");
            if (index>=10) { ConvertOther(info,output,ext); continue; }
            if (info.Length > 48 * 1024 * 1024 ||
                !new[] { ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".tif", ".tiff", ".ico", ".webp", ".tga" }.Contains(
                    info.Extension.ToLowerInvariant()))
                throw new IOException("Нужны локальные изображения до 48 МБ");
            var format = ext == "PNG"   ? ImageFormat.Png
                         : ext == "JPG" ? ImageFormat.Jpeg
                         : ext == "TIFF" ? ImageFormat.Tiff
                         : ext == "BMP" ? ImageFormat.Bmp
                                        : ImageFormat.Gif;
            using (var img = Source(info))
            {
                if ((long)img.Width * img.Height > 32000000)
                    throw new IOException("Слишком большое разрешение");
                using (var buffer = new MemoryStream())
                {
                    if (ext == "TGA" || ext == "PPM" || ext == "PGM") WriteRaster(img,ext,buffer);
                    else if (ext == "ICO")
                    {
                        using (var square = new Bitmap(256, 256))
                        using (var graphics = Graphics.FromImage(square))
                        {
                            float factor = 256f / Math.Max(img.Width, img.Height);
                            float w = img.Width * factor, h = img.Height * factor;
                            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                            graphics.DrawImage(img, (256 - w) / 2, (256 - h) / 2, w, h);
                            square.Save(buffer, ImageFormat.Png);
                        }
                    }
                    else if (ext == "JPG" || ext == "BMP" || ext == "PDF")
                    {
                        using (var flat = new Bitmap(img.Width, img.Height, PixelFormat.Format24bppRgb))
                        using (var graphics = Graphics.FromImage(flat))
                        {
                            graphics.Clear(Color.White);
                            graphics.DrawImageUnscaled(img, 0, 0);
                            if (ext == "PDF") WritePdf(flat,buffer);
                            else flat.Save(buffer, format);
                        }
                    }
                    else img.Save(buffer, format);
                    string temporary = Path.Combine(info.DirectoryName, Guid.NewGuid().ToString("N") + ".part");
                    try
                    {
                        using (var f = File.Open(temporary, FileMode.CreateNew, FileAccess.Write))
                        using (var writer = new BinaryWriter(f))
                        {
                            if (ext == "ICO")
                            {
                                // ICONDIR, one 256 × 256 PNG entry, 32 bits per pixel.
                                writer.Write(new byte[] { 0, 0, 1, 0, 1, 0, 0, 0, 0, 0, 1, 0, 32, 0 });
                                writer.Write((int)buffer.Length);
                                writer.Write(22);
                            }
                            buffer.WriteTo(f);
                        }
                        File.Move(temporary, output);
                    }
                    finally { if (File.Exists(temporary)) File.Delete(temporary); }
                }
            }
        }
    }
}
