using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

partial class Tool
{
    sealed class TranslationRegion : Form
    {
        readonly Bitmap snapshot;
        Point anchor, current;
        bool dragging;
        Rectangle selection;

        public TranslationRegion(Rectangle area)
        {
            snapshot=new Bitmap(area.Width,area.Height,PixelFormat.Format32bppRgb);
            try
            {
                using(var draw=Graphics.FromImage(snapshot)) draw.CopyFromScreen(area.Location,Point.Empty,area.Size);
            }
            catch { snapshot.Dispose(); throw; }
            FormBorderStyle=FormBorderStyle.None;
            StartPosition=FormStartPosition.Manual;
            Bounds=area;
            ShowInTaskbar=false;
            KeyPreview=true;
            TopMost=true;
            Cursor=Cursors.Cross;
            DoubleBuffered=true;
            AccessibleName="Выберите область для перевода";
        }

        Rectangle Area()
        {
            return Rectangle.Intersect(ClientRectangle,Rectangle.FromLTRB(
                Math.Min(anchor.X,current.X),Math.Min(anchor.Y,current.Y),
                Math.Max(anchor.X,current.X),Math.Max(anchor.Y,current.Y)));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.DrawImageUnscaled(snapshot,0,0);
            using(var shade=new SolidBrush(Color.FromArgb(110,0,0,0)))
            {
                e.Graphics.FillRectangle(shade,ClientRectangle);
                if(dragging)
                {
                    var r=Area();
                    if(r.Width>0 && r.Height>0)
                    {
                        e.Graphics.DrawImage(snapshot,r,r,GraphicsUnit.Pixel);
                        using(var pen=new Pen(MediaStyle.Accent,2)) e.Graphics.DrawRectangle(pen,r);
                    }
                }
            }
            const string label="Выделите область для перевода    ·    Esc — отмена";
            var size=TextRenderer.MeasureText(label,Font);
            var prompt=new Rectangle(Math.Max(0,(Width-size.Width-24)/2),18,size.Width+24,36);
            MediaStyle.Pill(e.Graphics,prompt,12,MediaStyle.Field,MediaStyle.Edge);
            TextRenderer.DrawText(e.Graphics,label,Font,prompt,MediaStyle.Text,
                TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if(e.Button==MouseButtons.Right) { DialogResult=DialogResult.Cancel; return; }
            if(e.Button!=MouseButtons.Left) return;
            dragging=true;
            anchor=current=e.Location;
            Capture=true;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if(!dragging) return;
            current=e.Location;
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if(!dragging || e.Button!=MouseButtons.Left) return;
            current=e.Location;
            dragging=false;
            Capture=false;
            selection=Area();
            if(selection.Width>=8 && selection.Height>=8) DialogResult=DialogResult.OK;
            else Invalidate();
        }

        protected override bool ProcessCmdKey(ref Message message,Keys key)
        {
            if(key==Keys.Escape) { DialogResult=DialogResult.Cancel; return true; }
            return base.ProcessCmdKey(ref message,key);
        }

        public Bitmap SelectedImage() { return snapshot.Clone(selection,PixelFormat.Format32bppRgb); }

        protected override void Dispose(bool disposing)
        {
            if(disposing && snapshot!=null) snapshot.Dispose();
            base.Dispose(disposing);
        }
    }

    // The Windows OCR helper reads one crop and returns text locally.
    const string OcrScript=@"
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object Text.UTF8Encoding($false)
try {
    Add-Type -AssemblyName System.Runtime.WindowsRuntime
    $null = [Windows.Storage.StorageFile,Windows.Storage,ContentType=WindowsRuntime]
    $null = [Windows.Storage.Streams.IRandomAccessStreamWithContentType,Windows.Storage.Streams,ContentType=WindowsRuntime]
    $null = [Windows.Graphics.Imaging.BitmapDecoder,Windows.Graphics.Imaging,ContentType=WindowsRuntime]
    $null = [Windows.Graphics.Imaging.SoftwareBitmap,Windows.Graphics.Imaging,ContentType=WindowsRuntime]
    $null = [Windows.Media.Ocr.OcrEngine,Windows.Media.Ocr,ContentType=WindowsRuntime]
    $null = [Windows.Media.Ocr.OcrResult,Windows.Media.Ocr,ContentType=WindowsRuntime]
    $asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
        $_.Name -eq 'AsTask' -and $_.GetParameters().Length -eq 1 -and
        $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
    } | Select-Object -First 1
    function Await-Ocr($operation, [Type] $type) {
        $task = $asTask.MakeGenericMethod($type).Invoke($null, @($operation))
        $task.GetAwaiter().GetResult()
    }
    $languages = [Windows.Media.Ocr.OcrEngine]::AvailableRecognizerLanguages
    $english = $languages | Where-Object LanguageTag -like 'en*' | Select-Object -First 1
    $russian = $languages | Where-Object LanguageTag -like 'ru*' | Select-Object -First 1
    $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
    if ($null -eq $engine -and $null -eq $russian -and $null -eq $english) { exit 3 }
    $file = Await-Ocr ([Windows.Storage.StorageFile]::GetFileFromPathAsync($env:STOOLS_OCR_IMAGE)) ([Windows.Storage.StorageFile])
    $stream = Await-Ocr ($file.OpenReadAsync()) ([Windows.Storage.Streams.IRandomAccessStreamWithContentType])
    try {
        $decoder = Await-Ocr ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
        $bitmap = Await-Ocr ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
        try {
            function Read-Lines($reader) {
                if ($null -eq $reader) { return '' }
                $result = Await-Ocr ($reader.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult])
                return (($result.Lines | ForEach-Object Text) -join [Environment]::NewLine)
            }
            $latin = if ($null -ne $english) { Read-Lines ([Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage($english)) } else { Read-Lines $engine }
            $cyrillic = if ($null -ne $russian) { Read-Lines ([Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage($russian)) } else { '' }
            $distinct = [regex]::Matches($cyrillic, '[\u0431\u0433-\u043b\u043f\u0441\u0443-\u044f\u0451]', 'IgnoreCase').Count
            $letters = [regex]::Matches($cyrillic, '\p{L}').Count
            if ($distinct -ge 2 -and $distinct * 5 -ge $letters -or [string]::IsNullOrWhiteSpace($latin)) {
                [Console]::WriteLine($cyrillic)
            } else { [Console]::WriteLine($latin) }
        } finally { $bitmap.Dispose() }
    } finally { $stream.Dispose() }
} catch {
    [Console]::Error.WriteLine($_.Exception.GetBaseException().Message)
    exit 2
}";

    static string ReadScreenText(Bitmap crop)
    {
        var path=Path.Combine(Path.GetTempPath(),"stools-ocr-"+Guid.NewGuid().ToString("N")+".png");
        try
        {
            double ratio=Math.Min(2,3200.0/Math.Max(crop.Width,crop.Height));
            using(var input=new Bitmap(Math.Max(1,(int)(crop.Width*ratio)),Math.Max(1,(int)(crop.Height*ratio)),PixelFormat.Format32bppRgb))
            using(var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                using(var draw=Graphics.FromImage(input))
                {
                    draw.InterpolationMode=InterpolationMode.HighQualityBicubic;
                    draw.DrawImage(crop,new Rectangle(Point.Empty,input.Size));
                }
                input.Save(file,ImageFormat.Png);
            }
            var helper=Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe");
            if(!File.Exists(helper)) throw new IOException("Для распознавания нужен Windows PowerShell и языковой пакет OCR.");
            var start=new ProcessStartInfo(helper,"-NoLogo -NoProfile -NonInteractive -EncodedCommand "+
                Convert.ToBase64String(Encoding.Unicode.GetBytes(OcrScript))){
                UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,
                StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8
            };
            start.EnvironmentVariables["STOOLS_OCR_IMAGE"]=path;
            using(var child=Process.Start(start))
            {
                var output=child.StandardOutput.ReadToEndAsync();
                var error=child.StandardError.ReadToEndAsync();
                if(!child.WaitForExit(17000))
                {
                    try { child.Kill(); child.WaitForExit(1500); }
                    catch(InvalidOperationException) {}
                    throw new TimeoutException("Распознавание Windows не ответило.");
                }
                if(child.ExitCode==3) throw new IOException("Установите нужный язык распознавания текста в Windows.");
                if(child.ExitCode!=0) throw new IOException("Ошибка распознавания Windows. "+error.GetAwaiter().GetResult().Trim());
                return RepairMixedOcr(output.GetAwaiter().GetResult().Trim());
            }
        }
        finally { if(File.Exists(path)) File.Delete(path); }
    }

    internal static string RepairMixedOcr(string text)
    {
        const string latin="ABCEHKMOPTXYacekopxy";
        const string cyrillic="АВСЕНКМОРТХУасекорху";
        return Regex.Replace(text,@"\S+",token=>{
            string value=token.Value;
            if(value.IndexOfAny(new[]{'/','@','_'})>=0 || Regex.IsMatch(value,@"[0-9]") ||
                !Regex.IsMatch(value,"[бгдзийлпфцчшщъыьэюяё]",RegexOptions.IgnoreCase))return value;
            int letters=Regex.Matches(value,@"\p{L}").Count;
            if(Regex.Matches(value,"[а-яё]",RegexOptions.IgnoreCase).Count*2<letters)return value;
            return Regex.Replace(value,"["+latin+"]",m=>cyrillic[latin.IndexOf(m.Value[0])].ToString());
        });
    }
}
