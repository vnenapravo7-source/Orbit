using System;
using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows.Forms;

partial class Tool
{
    [DllImport("user32.dll")] static extern IntPtr GetKeyboardLayout(uint thread);
    [DllImport("user32.dll")] static extern int GetKeyboardLayoutList(int count, [Out] IntPtr[] layouts);
    [DllImport("user32.dll",SetLastError=true)] static extern bool PostMessage(IntPtr window,uint message,IntPtr wparam,IntPtr lparam);

    delegate IntPtr KeyboardEvent(int code,IntPtr message,IntPtr data);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
    [DllImport("user32.dll",SetLastError=true)] static extern IntPtr SetWindowsHookEx(int type,KeyboardEvent callback,IntPtr module,uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr handle);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr handle,int code,IntPtr message,IntPtr data);

    IntPtr layoutHook;
    KeyboardEvent layoutCallback;
    bool layoutQueued;
    Task<Target> layoutSnapshot;

    void WatchLayout(bool on)
    {
        if(on && layoutHook==IntPtr.Zero)
        {
            layoutCallback=LayoutKeyReleased;
            layoutHook=SetWindowsHookEx(13,layoutCallback,GetModuleHandle(null),0);
            if(layoutHook==IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(),"Windows не разрешила отслеживать пробел для автосмены раскладки.");
        }
        else if(!on && layoutHook!=IntPtr.Zero)
        {
            UnhookWindowsHookEx(layoutHook);
            layoutHook=IntPtr.Zero;
            lastCorrection=null;
        }
    }

    // Let the editor handle physical Space and Backspace normally before
    // inspecting the resulting selection. No text is captured by the hook.
    IntPtr LayoutKeyReleased(int code,IntPtr message,IntPtr data)
    {
        if(code>=0 && message==(IntPtr)0x101 &&
           (Marshal.ReadInt32(data,8)&0x10)==0 && !layoutQueued && !running && !stopping &&
           autoLayout && CurrentModifiers()==0)
        {
            int key=Marshal.ReadInt32(data);
            if(key==32)
            {
                IntPtr window=GetForegroundWindow();
                layoutQueued=true;
                try { BeginInvoke((Action)(()=>TryWordAfterSpace(window))); }
                catch(InvalidOperationException) { layoutQueued=false; }
            }
            else if(key==8 && undoWithBackspace && lastCorrection!=null && lastCorrection.Result.window==GetForegroundWindow())
            {
                try { BeginInvoke((Action)(()=>RestoreCorrection(true))); }
                catch(InvalidOperationException) {lastCorrection=null;}
            }
        }
        return CallNextHookEx(layoutHook,code,message,data);
    }

    async void TryWordAfterSpace(IntPtr window)
    {
        try
        {
            // Give the focused editor time to insert the delimiter.
            await Task.Delay(45);
            if(stopping || !autoLayout || running || window!=GetForegroundWindow()) return;
            if(layoutSnapshot!=null && !layoutSnapshot.IsCompleted)return;
            if(layoutSnapshot!=null && layoutSnapshot.IsFaulted)
                System.Diagnostics.Trace.TraceWarning("UI Automation: "+layoutSnapshot.Exception.GetBaseException().Message);
            layoutSnapshot=Task.Run(()=>ReadTarget(window,true,false));
            if(await Task.WhenAny(layoutSnapshot,Task.Delay(900))!=layoutSnapshot)return;
            var target=await layoutSnapshot;
            if(target==null || !target.writable ||
                (target.plain?target.selection!=target.selectionEnd:target.selection!=0) ||
                !target.text.EndsWith(" ",StringComparison.Ordinal) || !SpellingCorrection(target.text))return;
            if(!stopping && !running && target!=null)
            {
                running=true;
                try {await CorrectLayout(target);}
                finally {running=false;}
            }
        }
        catch(Exception e) { System.Diagnostics.Trace.TraceWarning("Автосмена раскладки: "+e.GetType().Name); }
        finally { layoutQueued=false; }
    }

    sealed class Correction
    {
        internal Target Result;
        internal string Original;
        internal IntPtr Layout;
        internal DateTime Until;
    }

    Correction lastCorrection;

    static int LanguageOf(IntPtr layout) { return (int)(layout.ToInt64()&0x3ff); }

    static IntPtr InstalledLayout(int language)
    {
        int count=GetKeyboardLayoutList(0,null);
        if(count<=0 || count>128) return IntPtr.Zero;
        var layouts=new IntPtr[count];
        int loaded=GetKeyboardLayoutList(layouts.Length,layouts);
        for(int i=0;i<loaded;i++)
            if(LanguageOf(layouts[i])==language) return layouts[i];
        return IntPtr.Zero;
    }

    static bool LanguageRequest(Target target,IntPtr layout)
    {
        if(layout==IntPtr.Zero || GetForegroundWindow()!=target.window)return false;
        // Rich desktop/web editors do not necessarily forward the message from a render child.
        return PostMessage(target.plain?target.handle:target.window,0x0050,IntPtr.Zero,layout);
    }

    async Task CorrectLayout(Target candidate)
    {
        if(!candidate.writable || !autoLayout || !candidate.text.EndsWith(" ",StringComparison.Ordinal)) return;
        string original=candidate.text;
        string replacement=Swap(original);
        if(original==replacement) return;
        uint process;
        uint thread=GetWindowThreadProcessId(candidate.handle,out process);
        if(thread==0) return;
        IntPtr previous=GetKeyboardLayout(thread);
        int source=LanguageOf(previous);
        bool hasRussian=System.Text.RegularExpressions.Regex.IsMatch(original,"[а-яА-ЯёЁ]");
        if(source!=(hasRussian ? 0x19 : 0x09)) return;
        IntPtr next=InstalledLayout(hasRussian ? 0x09 : 0x19);
        if(next==IntPtr.Zero) return;
        var current=await Snapshot(candidate.window,true);
        if(!Match(candidate,current) || CurrentModifiers()!=0) return;
        lastCorrection=null;
        if(!current.plain)
        {
            await Apply(current,replacement);
            var latest=await Snapshot(current.window,true);
            if(stopping || latest==null || latest.plain || latest.text!=replacement ||
                latest.selection!=0 || !SameAccessibleElement(current,latest))return;
            lastCorrection=new Correction{
                Result=latest,Original=original,Layout=previous,Until=DateTime.UtcNow.AddSeconds(12)
            };
            LanguageRequest(latest,next);
            return;
        }
        if(!NativeReplace(current,replacement)) return;
        current.text=replacement;
        current.end=current.start+replacement.Length;
        current.selection=current.selectionEnd=current.end;
        lastCorrection=new Correction{
            Result=current,Original=original,Layout=previous,Until=DateTime.UtcNow.AddSeconds(12)
        };
        LanguageRequest(current,next);
    }

    void UndoLayout() { RestoreCorrection(false); }

    static Target AfterBackspace(Target expected)
    {
        if(expected==null || !expected.plain || expected.text.Length<2 || !expected.text.EndsWith(" ",StringComparison.Ordinal) ||
           expected.selection!=expected.end || expected.selectionEnd!=expected.end)return null;
        return new Target{window=expected.window,handle=expected.handle,start=expected.start,end=expected.end-1,
            selection=expected.end-1,selectionEnd=expected.end-1,plain=true,position=expected.position,
            text=expected.text.Substring(0,expected.text.Length-1)};
    }

    async void RestoreCorrection(bool backspace)
    {
        if(running || stopping) return;
        var correction=lastCorrection;
        lastCorrection=null;
        if(correction==null || DateTime.UtcNow>correction.Until) return;
        running=true;
        try
        {
            if(backspace)await Task.Delay(45);
            else for(int i=0;i<100 && !HotkeyReleased(Keys.U);i++) await Task.Delay(10);
            if(stopping || !autoLayout || (backspace?!undoWithBackspace:!HotkeyReleased(Keys.U)))return;
            var expected=backspace?AfterBackspace(correction.Result):correction.Result;
            if(expected==null && backspace && !correction.Result.plain)
            {
                var latest=await Snapshot(correction.Result.window,true);
                string shortened=correction.Result.text.Substring(0,correction.Result.text.Length-1);
                if(latest==null || latest.plain || latest.selection!=0 || latest.text!=shortened ||
                   !SameAccessibleElement(correction.Result,latest))return;
                expected=latest;
            }
            if(expected==null || backspace && !correction.Original.EndsWith(" ",StringComparison.Ordinal))return;
            string original=backspace?correction.Original.Substring(0,correction.Original.Length-1):correction.Original;
            var current=await Snapshot(expected.window,true);
            if(!stopping && Match(expected,current) && GetForegroundWindow()==expected.window &&
                CurrentModifiers()==0 && current.writable)
            {
                if(current.plain && !NativeReplace(current,original))return;
                if(!current.plain)await Apply(current,original);
                LanguageRequest(current,correction.Layout);
                Note("Раскладка восстановлена",current.position);
            }
        }
        catch(Exception e) { if(!stopping) Note(e.Message); }
        finally { running=false; }
    }
}
