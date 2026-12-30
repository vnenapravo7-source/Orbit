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

    void WatchLayout(bool on)
    {
        if(on && layoutHook==IntPtr.Zero)
        {
            layoutCallback=SpaceReleased;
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

    // Only physical Space is observed. No letters, passwords, or keystroke history.
    IntPtr SpaceReleased(int code,IntPtr message,IntPtr data)
    {
        if(code>=0 && message==(IntPtr)0x101 && Marshal.ReadInt32(data)==32 &&
           (Marshal.ReadInt32(data,8)&0x10)==0 && !layoutQueued && !running && !stopping &&
           autoLayout && CurrentModifiers()==0)
        {
            layoutQueued=true;
            IntPtr window=GetForegroundWindow();
            try { BeginInvoke((Action)(()=>TryWordAfterSpace(window))); }
            catch(InvalidOperationException) { layoutQueued=false; }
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
            var target=await Task.Run(delegate {
                var candidate=ReadTarget(window,true,true);
                return candidate!=null && candidate.text.EndsWith(" ",StringComparison.Ordinal) &&
                    SpellingCorrection(candidate.text) ? candidate : null;
            });
            if(!stopping && !running && target!=null) CorrectLayout(target);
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
        return layout!=IntPtr.Zero && PostMessage(target.handle,0x0050,IntPtr.Zero,layout);
    }

    void CorrectLayout(Target candidate)
    {
        if(!candidate.plain || !autoLayout || !candidate.text.EndsWith(" ",StringComparison.Ordinal)) return;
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
        var current=ReadTarget(candidate.window,true,true);
        if(!Match(candidate,current) || CurrentModifiers()!=0) return;
        lastCorrection=null;
        if(!NativeReplace(current,replacement)) return;
        current.text=replacement;
        current.end=current.start+replacement.Length;
        current.selection=current.selectionEnd=current.end;
        lastCorrection=new Correction{
            Result=current,Original=original,Layout=previous,Until=DateTime.UtcNow.AddSeconds(12)
        };
        LanguageRequest(current,next);
    }

    async void UndoLayout()
    {
        if(running || stopping) return;
        var correction=lastCorrection;
        lastCorrection=null;
        if(correction==null || DateTime.UtcNow>correction.Until) return;
        running=true;
        try
        {
            for(int i=0;i<100 && !HotkeyReleased(Keys.U);i++) await Task.Delay(10);
            if(!HotkeyReleased(Keys.U) || stopping || !autoLayout) return;
            var expected=correction.Result;
            var current=await Task.Run(()=>ReadTarget(expected.window,true,true));
            if(!stopping && Match(expected,current) && GetForegroundWindow()==expected.window &&
                CurrentModifiers()==0 && NativeReplace(current,correction.Original))
            {
                LanguageRequest(current,correction.Layout);
                Note("Раскладка восстановлена",current.position);
            }
        }
        catch(Exception e) { if(!stopping) Note(e.Message); }
        finally { running=false; }
    }
}
