using System;
using System.IO;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Speech.Recognition;

// Keep System.Speech types outside Tool. A machine without the optional
// speech assemblies can still use the independently downloaded recognizers.
static class WindowsSpeech
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string[][] List()
    {
        var list=new List<string[]>();
        foreach(var engine in SpeechRecognitionEngine.InstalledRecognizers())
            list.Add(new[]{engine.Id,engine.Culture.Name+" · "+engine.Name});
        return list.ToArray();
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string Run(string id,byte[] wave,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using(var source=new MemoryStream(wave,false))
        using(var done=new ManualResetEvent(false))
        using(var recognizer=new SpeechRecognitionEngine(id))
        {
            recognizer.LoadGrammar(new DictationGrammar());
            recognizer.SetInputToWaveStream(source);
            var result=new StringBuilder();
            Exception error=null;
            recognizer.SpeechRecognized+=(s,e)=>{
                if(!token.IsCancellationRequested && e.Result!=null)
                    result.Append(e.Result.Text).Append(' ');
            };
            recognizer.RecognizeCompleted+=(s,e)=>{error=e.Error;done.Set();};
            recognizer.RecognizeAsync(RecognizeMode.Multiple);
            int ended=WaitHandle.WaitAny(new WaitHandle[]{done,token.WaitHandle},180000);
            if(ended!=0)
            {
                recognizer.RecognizeAsyncCancel();
                done.WaitOne(1000);
                token.ThrowIfCancellationRequested();
                throw new TimeoutException("Windows Speech не ответил.");
            }
            token.ThrowIfCancellationRequested();
            if(error!=null)throw error;
            return result.ToString().Trim();
        }
    }
}
