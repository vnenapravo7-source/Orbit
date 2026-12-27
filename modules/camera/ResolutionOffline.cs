using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;

partial class Tool
{
    string jobStatus="";
    CancellationTokenSource job;
    bool processingFile;
    sealed class InstallCodecs:Orbit
    {
        internal InstallCodecs()
        {
            Text="Кодеки для записей";
            ClientSize=new Size(448,224);Padding=new Padding(16,0,16,14);
            StartPosition=FormStartPosition.CenterParent;
            FormBorderStyle=FormBorderStyle.FixedToolWindow;
            var text=MediaStyle.Label("Для видео нужен FFmpeg · 114 МиБ. Пакет с GitHub проверяется и используется также в конвертере. Запись обрабатывается на компьютере.",410,114);
            text.Dock=DockStyle.Fill;
            var buttons=MediaStyle.Row();buttons.Dock=DockStyle.Bottom;buttons.Height=46;
            buttons.Controls.Add(new MediaButton("Скачать и начать",204,()=>DialogResult=DialogResult.OK,true));
            buttons.Controls.Add(new MediaButton("Отмена",128,()=>DialogResult=DialogResult.Cancel));
            Controls.Add(text);Controls.Add(buttons);
        }
    }
    void CancelQualityJob()
    {
        if(job!=null)job.Cancel();
    }
    void CancelQualitySnapshot()
    {
        if(!processingFile)CancelQualityJob();
    }
    CameraOptions ExportOptions(bool snapshot)
    {
        var pending=requested&~AvailableEffects()&(snapshot?CameraAssets.StillOnly:
            CameraAssets.Compact|CameraAssets.StillOnly|CameraAssets.LiveScale|Effect.Dvd|Effect.RealVideo|CameraAssets.Retouch|Effect.Relight);
        if(pending!=0)throw new IOException("Сначала загрузите выбранные модели в таблице эффектов.");
        var o=new CameraOptions{Hardware=engine.SelectedIndex!=1};
        SetResolutionOptions(o);
        o.PrioritizeQuality=true;o.FrameBudgetMs=Double.MaxValue;
        o.Report=new QualityReport();
        if(!snapshot && improve.Checked)o.Correction=new Adjustment{
            Auto=auto.Checked,Exposure=exposure.Value,Temperature=warmth.Value,Contrast=contrast.Value,
            Saturation=saturation.Value,Shadows=shadows.Value,Highlights=highlights.Value,
            Noise=noise.Value,Detail=detail.Value,Temporal=temporal.Value,
            AutoWhite=balance.Checked,Protect=protect.Checked,ProtectSkin=protectSkin.Checked};
        return o;
    }
    Action<string> ProgressFor(CancellationTokenSource owner)
    {
        IProgress<string> ui=new Progress<string>(text=>{
            if(qualityClosed || IsDisposed || owner!=job)return;
            jobStatus=text;
            RefreshResolutionPanel();
            State(text);
        });
        var since=Stopwatch.StartNew();
        long last=-150;
        return text=>{
            if(owner.IsCancellationRequested || since.ElapsedMilliseconds-last<120)return;
            last=since.ElapsedMilliseconds;
            ui.Report(text);
        };
    }
    void FinishJob()
    {
        job.Dispose();job=null;processingFile=false;
        if(!qualityClosed && !IsDisposed)RefreshResolutionPanel();
    }
    async Task<Bitmap> EnhanceSnapshot(Bitmap src)
    {
        if((requested&CameraAssets.StillOnly)==0)return src;
        using(src)
        {
            if(job!=null)throw new InvalidOperationException("Сначала завершите обработку текущего файла.");
            var opts=ExportOptions(true);
            job=new CancellationTokenSource();
            var token=job.Token;
            var notify=ProgressFor(job);
            jobStatus="Обработка снимка";
            int detected=0;
            try
            {
                var result=await Task.Run(()=>{
                    using(var worker=new HighQuality(opts,notify,token))
                    {
                        var output=worker.Render(src);
                        detected=worker.Faces;
                        return output;
                    }
                },token);
                if(token.IsCancellationRequested){result.Dispose();return null;}
                jobStatus=CameraAssets.Has(opts.Features,Effect.RestoreFace) && detected==0?
                    "Лицо не найдено. GFPGAN пропущен.":"Снимок · "+result.Width+" × "+result.Height;
                return result;
            }
            catch(OperationCanceledException){jobStatus="Снимок отменён.";return null;}
            catch{jobStatus="Снимок не обработан.";throw;}
            finally{FinishJob();}
        }
    }
    async void OpenMediaJob()
    {
        if(job!=null){State("Уже идёт обработка. Дождитесь окончания или остановите её.");return;}
        string input,target;
        bool movie;
        using(var choose=new OpenFileDialog{Title="Обработать фото или запись на этом компьютере",
            Filter="Фото и видео|*.png;*.jpg;*.jpeg;*.bmp;*.tiff;*.tif;*.mp4;*.mov;*.webm;*.mkv;*.avi;*.m4v"})
        {
            if(choose.ShowDialog(this)!=DialogResult.OK)return;
            input=choose.FileName;
            movie=new[]{".mp4",".mov",".webm",".mkv",".avi",".m4v"}.Contains(Path.GetExtension(input).ToLowerInvariant());
        }
        using(var save=new SaveFileDialog{Title="Сохранить обработанную копию",DefaultExt=movie?"mp4":"png",
            Filter=movie?"Видео MP4|*.mp4":"Изображение PNG|*.png",OverwritePrompt=true,
            FileName=Path.GetFileNameWithoutExtension(input)+"-sTools"+(movie?".mp4":".png")})
        {
            if(save.ShowDialog(this)!=DialogResult.OK)return;
            target=save.FileName;
        }
        if(job!=null)return;
        job=new CancellationTokenSource();processingFile=true;
        var token=job.Token;
        var notify=ProgressFor(job);
        jobStatus="Подготовка файла";
        try
        {
            if(new Uri(input).IsUnc || new Uri(target).IsUnc)
                throw new IOException("Выберите локальный файл и папку для результата.");
            if(String.Equals(Path.GetFullPath(input),Path.GetFullPath(target),StringComparison.OrdinalIgnoreCase))
                throw new IOException("Задайте другое имя. Исходный файл сохраняется.");
            if(!Path.GetExtension(target).Equals(movie?".mp4":".png",StringComparison.OrdinalIgnoreCase))
                throw new IOException("Выберите подходящее расширение для результата.");
            var opts=ExportOptions(false);
            using(var codecs=new Conversion(Path.GetDirectoryName(Models)))
            {
                bool install=movie && !await Task.Run(()=>codecs.CheckInstallation(),token);
                token.ThrowIfCancellationRequested();
                if(install)
                    using(var prompt=new InstallCodecs())
                        if(prompt.ShowDialog(this)!=DialogResult.OK){jobStatus="";return;}
                codecs.Progress=notify;
                using(token.Register(codecs.Cancel))
                    jobStatus=await Task.Run(()=>{
                        if(install)codecs.Install();
                        return FileQuality.Save(input,target,movie,opts,notify,codecs,token);
                    },token);
            }
            if(!qualityClosed)State("Сохранено в "+target);
        }
        catch(Exception ex)
        {
            jobStatus=token.IsCancellationRequested?"Обработка отменена.":"Не удалось обработать файл.";
            if(!qualityClosed)State(jobStatus+(token.IsCancellationRequested?"":" "+ex.GetBaseException().Message));
        }
        finally{FinishJob();}
    }
}

static class FileQuality
{
    internal static string Save(string input,string target,bool movie,CameraOptions options,Action<string> progress,
        Conversion codecs,CancellationToken cancel)
    {
        if(string.Equals(Path.GetFullPath(input),Path.GetFullPath(target),StringComparison.OrdinalIgnoreCase))
            throw new IOException("Нельзя заменять исходный файл.");
        string tmp=Path.Combine(Path.GetDirectoryName(target),"."+Guid.NewGuid().ToString("N")+".part");
        bool replace=File.Exists(target);
        int index=0;
        var rate=Stopwatch.StartNew();
        int highCount=0;
        Size size=Size.Empty;
        try
        {
            using(var file=File.Open(input,FileMode.Open,FileAccess.Read,FileShare.Read))
            using(var high=new HighQuality(options,s=>progress((movie?"Кадр "+index+" · ":"")+s),cancel))
            using(var enhance=new SuperResolution(progress))
            {
                bool videoRestore=movie && CameraAssets.Has(options.Features,Effect.RealVideo);
                bool reconstruct=videoRestore || CameraAssets.Has(options.Features,CameraAssets.HeavyScale);
                var compact=new CameraOptions{
                    Hardware=options.Hardware,Strength=options.Strength,ModelFolder=options.ModelFolder,
                    NvidiaCleanMode=options.NvidiaCleanMode,NvidiaSuperMode=options.NvidiaSuperMode,NvidiaSharp=options.NvidiaSharp,
                    FileJob=true,Recipe=options.Recipe,LightX=options.LightX,LightY=options.LightY,LightZ=options.LightZ,
                    LightPower=options.LightPower,LightWarmth=options.LightWarmth,
                    Features=options.Features&(CameraAssets.Compact|CameraAssets.LiveScale|CameraAssets.Maxine|CameraAssets.Retouch|Effect.Relight|
                        Effect.MultiFrame|Effect.Lens|Effect.Stabilize),
                    PrioritizeQuality=true,FrameBudgetMs=Double.MaxValue,
                    Lens=options.Lens,TargetHeight=reconstruct?0:options.TargetHeight,Report=new QualityReport()
                };
                if(reconstruct)compact.Features&=~CameraAssets.LiveScale;
                enhance.Abort=()=>cancel.IsCancellationRequested;
                var light=new AutoExposure();
                var basic=new CpuEnhance();
                Func<Bitmap,Bitmap> render=original=>{
                    cancel.ThrowIfCancellationRequested();
                    Bitmap frame=FrameOps.Scale(original,original.Size,true);
                    try
                    {
                        if(options.Correction!=null)
                        {
                            var tone=light.Analyze(frame,rate.ElapsedMilliseconds,options.Correction,0);
                            basic.Apply(frame,options.Correction,tone);
                        }
                        enhance.Process(ref frame,compact);
                        cancel.ThrowIfCancellationRequested();
                        if(compact.Report.Current!=null && compact.Report.Current.Failed!=0)
                            throw new IOException(compact.Report.Current.Note);
                        var output=high.Render(frame);
                        size=output.Size;
                        return output;
                    }
                    finally{frame.Dispose();}
                };
                if(movie)
                    codecs.ProcessMovie(input,tmp,Size.Empty,render,cancel,i=>{index=i;progress("Кадр "+i);},
                        frames=>TemporalSequence.Process(frames,options,progress,cancel));
                else
                {
                    if(file.Length>128*1024*1024)throw new InvalidDataException("Фото больше 128 МиБ.");
                    using(var img=new Bitmap(file))
                    {
                        if((long)img.Width*img.Height>9000000)throw new InvalidDataException("Поддерживаются изображения до 9 Мп.");
                        using(var output=render(img))
                        using(var saved=File.Open(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                            output.Save(saved,ImageFormat.Png);
                    }
                }
                highCount=high.Faces;
                cancel.ThrowIfCancellationRequested();
                if(replace)
                {
                    if((File.GetAttributes(target)&FileAttributes.ReparsePoint)!=0)throw new IOException("Выберите файл без ссылки.");
                    File.Replace(tmp,target,null);
                }
                else File.Move(tmp,target);
            }
            string text="Готово · "+size.Width+" × "+size.Height+(movie?" · кадров "+index:"");
            if(CameraAssets.Has(options.Features,Effect.RestoreFace) && highCount==0)text+=". Лицо не найдено.";
            return text;
        }
        finally{if(File.Exists(tmp))File.Delete(tmp);}
    }
}
