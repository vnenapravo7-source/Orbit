using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Drawing;
using System.Drawing.Imaging;
using System.Diagnostics;
using System.Threading;

sealed class NativeCodecException : IOException
{
    internal NativeCodecException(Exception cause):base("Windows не удалось преобразовать видео.",cause) {}
}
sealed partial class Conversion
{
    void RunProcess(ProcessStartInfo start,bool verify,int timeoutSeconds)
    {
        Check();
        start.UseShellExecute=false;
        start.CreateNoWindow=true;
        start.WorkingDirectory=Environment.SystemDirectory;
        start.RedirectStandardError=true;
        var errors=new StringBuilder();
        using(var child=verify ? Portable.Start(start,Digest) : Process.Start(start))
        {
            try
            {
                child.ErrorDataReceived+=(s,args)=>{
                    if(!String.IsNullOrEmpty(args.Data) && errors.Length<500)
                        errors.AppendLine(args.Data.Substring(0,Math.Min(500-errors.Length,args.Data.Length)));
                };
                child.BeginErrorReadLine();
                var clock=Stopwatch.StartNew();
                while(!child.WaitForExit(100))
                {
                    Check();
                    if(clock.Elapsed.TotalSeconds>timeoutSeconds)
                        throw new TimeoutException("Превышено время конвертации.");
                }
                child.WaitForExit(); // Drain the final error message.
                Check();
                if(child.ExitCode!=0)
                    throw new IOException("Не удалось преобразовать файл. "+errors.ToString().Trim());
            }
            finally
            {
                if(!child.HasExited)
                {
                    try { child.Kill(); }
                    catch(InvalidOperationException) { if(!child.HasExited) throw; }
                    child.WaitForExit(1500);
                }
            }
        }
    }
    void FFmpeg(string source,string target,string format,string input,string output,int seconds,bool largeStill=false)
    {
        if(!Installed) throw new InvalidOperationException("Для этого формата требуется пакет FFmpeg.");
        string limits=largeStill?"-max_alloc 240000000 -max_pixels "+Heic.MaxPixels:"-max_alloc 160000000 -max_pixels 32000000";
        var start=new ProcessStartInfo(encoder,"-nostdin -hide_banner -loglevel error -n "+limits+
            " -protocol_whitelist file -f "+format+" -threads 2 "+input+" -i "+Quoted(source)+
            " -map_metadata -1 -map_chapters -1 -sn -dn "+output+" "+Quoted(target));
        // Never inherit a request to create a diagnostic log of local file names.
        start.EnvironmentVariables.Remove("FFREPORT");
        RunProcess(start,true,seconds);
        if(!File.Exists(target) || new FileInfo(target).Length==0)
            throw new InvalidDataException("Кодек не создал выходной файл.");
    }
    static string Temporary(string folder,string extension)
    {
        return Path.Combine(folder,".stools-"+Guid.NewGuid().ToString("N")+"."+extension.ToLowerInvariant());
    }
    internal Image ReadHeif(ConvertSource item)
    {
        string source=item.File.FullName, temp=Temporary(item.File.DirectoryName,"png");
        try
        {
            var crop=item.Format=="HEIC" ? Heic.ExactCrop(source) : Size.Empty;
            string filter=crop.IsEmpty ? "" : "-vf format=rgb24,crop="+crop.Width+":"+crop.Height+":0:0:exact=1 ";
            FFmpeg(source,temp,"mov",crop.IsEmpty?"":"-apply_cropping none",
                filter+"-frames:v 1 -pix_fmt rgba -update 1",120,item.Format=="HEIC");
            using(var image=Image.FromFile(temp))
            {
                CheckImageSize(image.Size,item.Format=="HEIC");
                return new Bitmap(image);
            }
        }
        finally { if(File.Exists(temp)) File.Delete(temp); }
    }
    void EncodePhoto(Image image,string target,string ext)
    {
        string folder=Path.GetDirectoryName(target);
        string png=Temporary(folder,"png"), movie=Temporary(folder,"mp4");
        try
        {
            using(var f=File.Open(png,FileMode.CreateNew,FileAccess.Write))
            {
                if(ext=="HEIC")
                {
                    using(var flat=new Bitmap(image.Width,image.Height,PixelFormat.Format24bppRgb))
                    using(var g=Graphics.FromImage(flat))
                    {
                        g.Clear(Color.White);
                        g.DrawImageUnscaled(image,0,0);
                        flat.Save(f,ImageFormat.Png);
                    }
                }
                else image.Save(f,ImageFormat.Png);
            }
            if(ext=="HEIC")
            {
                string filters="pad="+Math.Max(16,(image.Width+1)&~1)+":"+Math.Max(16,(image.Height+1)&~1)+
                    ",scale=out_color_matrix=bt709:out_range=tv,format=yuv420p";
                FFmpeg(png,movie,"png_pipe","","-vf "+filters+
                    " -frames:v 1 -c:v libx265 -pix_fmt yuv420p -profile:v main -tag:v hvc1 -crf 18 "+
                    "-x265-params pools=none:frame-threads=1:log-level=error:info=0 "+
                    "-colorspace bt709 -color_primaries bt709 -color_trc iec61966-2-1 -f mp4",180,true);
                Heic.Package(movie,target,image.Width,image.Height);
            }
            else
                FFmpeg(png,target,"png_pipe","","-frames:v 1 -threads 2 "+(ext=="AVIF" ?
                    "-c:v libaom-av1 -cpu-used 7 -crf 27 -still-picture 1 -pix_fmt yuv420p -f avif" :
                    "-c:v libwebp -compression_level 3 -quality 90 -f webp"),180,(long)image.Width*image.Height>32000000);
        }
        finally
        {
            if(File.Exists(movie)) File.Delete(movie);
            if(File.Exists(png)) File.Delete(png);
        }
    }
    void Media(ConvertSource item,string target,string ext)
    {
        if(!Installed && (ext=="MP4" || ext=="WMV"))
        {
            WindowsVideo(item.File,target,ext);
            return;
        }
        string format;
        switch(item.Format)
        {
            case "MKV": case "MKA": case "WEBM": format="matroska"; break;
            case "WMV": case "WMA": format="asf"; break;
            case "TS": format="mpegts"; break;
            case "MPG": case "VOB": format="mpeg"; break;
            case "MP2": format="mp3"; break;
            case "OPUS": case "OGV": format="ogg"; break;
            case "AVI": case "MP3": case "WAV": case "FLAC": case "OGG": case "AAC": case "FLV":
                format=item.Format.ToLowerInvariant(); break;
            default: format="mov"; break;
        }
        string codec;
        const string video="-map 0:v:0 -map 0:a:0? -vf pad=ceil(iw/2)*2:ceil(ih/2)*2 -pix_fmt yuv420p -threads 4 ";
        const string audio="-map 0:a:0 -vn ";
        switch(ext)
        {
            case "MP4": case "MOV": case "MKV":
                codec=video+"-c:v libx264 -preset fast -crf 20 -c:a aac -b:a 192k"+
                    (ext=="MKV"?"":" -movflags +faststart"); break;
            case "WEBM": codec=video+"-c:v libvpx-vp9 -row-mt 1 -cpu-used 4 -crf 30 -b:v 0 -c:a libopus"; break;
            case "AVI": codec=video+"-c:v mpeg4 -q:v 3 -c:a libmp3lame -b:a 192k"; break;
            case "WMV": codec=video+"-c:v wmv2 -b:v 5M -c:a wmav2 -b:a 192k"; break;
            case "TS": codec=video+"-c:v libx264 -preset fast -crf 20 -c:a aac -b:a 192k -f mpegts"; break;
            case "GIF": codec="-map 0:v:0 -an -vf \"fps=15,scale='min(960,iw)':-2:flags=lanczos\" -loop 0"; break;
            case "MP3": codec=audio+"-c:a libmp3lame -q:a 2"; break;
            case "M4A": codec=audio+"-c:a aac -b:a 192k"; break;
            case "WAV": codec=audio+"-c:a pcm_s16le"; break;
            case "FLAC": codec=audio+"-c:a flac"; break;
            case "OGG": codec=audio+"-c:a libvorbis -q:a 5"; break;
            case "OPUS": codec=audio+"-c:a libopus -b:a 128k -f opus"; break;
            case "AAC": codec=audio+"-c:a aac -b:a 192k -f adts"; break;
            default: throw new ArgumentException("Недоступный формат.");
        }
        FFmpeg(item.File.FullName,target,format,"",codec,3600);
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
    void WindowsVideo(FileInfo source,string target,string ext)
    {
        if (Environment.OSVersion.Platform!=PlatformID.Win32NT) throw new PlatformNotSupportedException("Требуются кодеки Windows.");
        using(File.Open(target,FileMode.CreateNew,FileAccess.Write)) {}
        var start=new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe"),
            "-NoLogo -NoProfile -NonInteractive -Command \"" + Transcode + "\"") {
            UseShellExecute=false, CreateNoWindow=true, WorkingDirectory=Environment.SystemDirectory };
        start.EnvironmentVariables["ST_INPUT"]=source.FullName;
        start.EnvironmentVariables["ST_OUTPUT"]=target;
        start.EnvironmentVariables["ST_FORMAT"]=ext;
        try
        {
            RunProcess(start,false,3600);
            if(new FileInfo(target).Length==0) throw new IOException("Windows не удалось преобразовать видео.");
        }
        catch(IOException e) { throw new NativeCodecException(e); }
        catch(System.ComponentModel.Win32Exception e) { throw new NativeCodecException(e); }
    }
}
