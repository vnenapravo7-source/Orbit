using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Automation;
using System.Windows.Automation.Text;

partial class Tool
{
    // Bind every operation to the originating foreground window, focused
    // element, selection and text. Never send a blind Ctrl+C or Ctrl+V.
    [StructLayout(LayoutKind.Sequential)]
    struct GuiState
    {
        public int size, flags;
        public IntPtr active, focus, capture, menu, move, caret;
        public int left, top, right, bottom;
    }
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GuiState info);
#if !VOICE
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd,StringBuilder copy,int length);
#endif
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hwnd,int index);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,EntryPoint="SendMessageTimeoutW")]
    static extern IntPtr Dispatch(IntPtr h,uint msg,IntPtr wp,IntPtr lp,int flags,int ms,out IntPtr reply);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,EntryPoint="SendMessageTimeoutW")]
    static extern IntPtr GetEditText(IntPtr h,uint msg,IntPtr wp,StringBuilder lp,int flags,int ms,out IntPtr reply);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,EntryPoint="SendMessageTimeoutW")]
    static extern IntPtr PutEditText(IntPtr h,uint msg,IntPtr wp,string lp,int flags,int ms,out IntPtr reply);
    [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr hwnd,ref Point point);
    static readonly Regex Sensitive = new Regex(@"pass(word|code)?|credential|secret|payment|credit card|token|one-time|otp|\bpin\b|парол|секрет|однораз|подтвержден|пин.код|банк.*карт",RegexOptions.IgnoreCase);
    static bool EditClass(IntPtr handle)
    {
        var name=new StringBuilder(128);
        GetClassName(handle,name,name.Capacity);
        string value=name.ToString();
        return value.Equals("EDIT",StringComparison.OrdinalIgnoreCase) ||
            value.Equals("RichEdit20W",StringComparison.OrdinalIgnoreCase) ||
            value.Equals("RichEdit50W",StringComparison.OrdinalIgnoreCase) ||
            value.Equals("RichEditD2DPT",StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("WindowsForms10.EDIT.",StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("WindowsForms10.RICHEDIT",StringComparison.OrdinalIgnoreCase);
    }
    static bool PlainEdit(IntPtr handle)
    {
        IntPtr ch;
        return (GetWindowLong(handle,-16)&(0x20|0x800|0x8000000))==0 &&
            Dispatch(handle,0xd2,IntPtr.Zero,IntPtr.Zero,2,100,out ch)!=IntPtr.Zero && ch==IntPtr.Zero;
    }
    static int WordStart(string value,int caret)
    {
        int begin=caret;
        // Keep the just-typed delimiter when correcting a word after Space.
        // Do not jump across a line break or a tab to the previous input.
        while(begin>0 && caret-begin<3 && value[begin-1]==' ') begin--;
        if(begin==0 || Char.IsWhiteSpace(value[begin-1])) return caret;
        while(begin>0 && caret-begin<80 && !Char.IsWhiteSpace(value[begin-1])) begin--;
        return begin;
    }
    sealed class Target
    {
        public IntPtr window, handle;
        public string text;
        public int start, end, selection, selectionEnd;
        public object element;
        public Point position;
        public bool plain, line, draft, writable;
    }
    static readonly int CurrentPid=Process.GetCurrentProcess().Id;
    static GuiState FocusInfo(IntPtr window,out uint process)
    {
        var state=new GuiState {size=Marshal.SizeOf(typeof(GuiState))};
        uint thread=GetWindowThreadProcessId(window,out process);
        if (thread==0 || process==CurrentPid || !GetGUIThreadInfo(thread,ref state) || state.focus==IntPtr.Zero ||
            GetForegroundWindow()!=window) return new GuiState();
        return state;
    }
    static Target ReadTarget(IntPtr window,bool allowWord,bool nativeOnly,bool line=false,bool draft=false)
    {
        uint pid;
        var info=FocusInfo(window,out pid);
        if(info.focus==IntPtr.Zero) return null;
        var point=new Point(info.left+6,info.bottom+6);
        if(info.caret==IntPtr.Zero || !ClientToScreen(info.caret,ref point)) point=Cursor.Position;
        bool native=EditClass(info.focus);
        if(!native || draft)
        {
            if(nativeOnly && !native) return null;
            // Browser content and password managers are outside the desktop text reader.
            using(var owner=Process.GetProcessById((int)pid))
            {
                if(Regex.IsMatch(owner.ProcessName,@"^(chrome|msedge|firefox|browser|opera|brave|vivaldi|iexplore|msedgewebview2|keepass|keepassxc|1password|bitwarden)$",RegexOptions.IgnoreCase)) return null;
            }
            if(!native)
            {
                try {return ReadAccessible(window,info.focus,pid,allowWord,point,line,draft);}
                catch(System.IO.FileNotFoundException){return null;}
            }
        }
        if(!PlainEdit(info.focus))return null;
        IntPtr range,length,read;
        if(Dispatch(info.focus,0xb0,IntPtr.Zero,IntPtr.Zero,2,120,out range)==IntPtr.Zero ||
           range.ToInt64()==-1 || Dispatch(info.focus,0xe,IntPtr.Zero,IntPtr.Zero,2,120,out length)==IntPtr.Zero ||
           length.ToInt64()>32000 || length.ToInt64()<0) return null;
        int from=(int)(range.ToInt64()&65535), end=(int)((range.ToInt64()>>16)&65535);
        if(end<from || end>length.ToInt32() || (nativeOnly && from!=end)) return null;
        var value=new StringBuilder(length.ToInt32()+1);
        if(GetEditText(info.focus,0xd,(IntPtr)value.Capacity,value,2,120,out read)==IntPtr.Zero || end>value.Length) return null;
        string content=value.ToString();
        int start=from, last=end;
        if(draft) { start=0; last=content.Length; }
        else if(end==from)
        {
            if(line && from>0) start=content.LastIndexOfAny(new[]{'\r','\n'},from-1)+1;
            else if(allowWord) start=WordStart(content,from);
        }
        return new Target{window=window,handle=info.focus,plain=true,writable=true,position=point,
            text=content.Substring(start,last-start),selection=from,selectionEnd=end,start=start,end=last,line=line,draft=draft};
    }
    // Keep UI Automation in separate methods. Native edit controls can be
    // serviced even if an application does not implement a UIA provider.
    static Target ReadAccessible(IntPtr window,IntPtr handle,uint pid,bool allowWord,Point point,bool line,bool draft)
    {
        var current=AutomationElement.FocusedElement;
        if(current==null || current.Current.IsPassword || !current.Current.IsEnabled ||
            current.Current.ProcessId!=pid || Sensitive.IsMatch(current.Current.Name+" "+current.Current.AutomationId)) return null;
        var kind=current.Current.ControlType;
        if(kind!=ControlType.Edit && (draft || kind!=ControlType.Document)) return null;
        object raw;
        if(!current.TryGetCurrentPattern(TextPattern.Pattern,out raw)) return null;
        var pattern=(TextPattern)raw;
        var ranges=pattern.GetSelection();
        if(ranges.Length!=1) return null;
        var selection=ranges[0];
        var range=draft ? pattern.DocumentRange : selection.Clone();
        string selected=range.GetText(32001);
        if(selected.Length>32000) return null;
        string original=selected;
        if(!draft && line && original.Length==0)
        {
            var bounds=range.Clone();
            bounds.ExpandToEnclosingUnit(TextUnit.Line);
            range.MoveEndpointByRange(TextPatternRangeEndpoint.Start,bounds,TextPatternRangeEndpoint.Start);
            selected=range.GetText(8001);
        }
        else if(!draft && allowWord && original.Length==0)
        {
            // Word boundaries provided by UIA differ (Qt and WPF can put
            // the delimiter in a separate word). Parse a bounded range locally.
            range.MoveEndpointByUnit(TextPatternRangeEndpoint.Start,TextUnit.Character,-82);
            var prior=range.GetText(83);
            if(prior.Length>82)return null;
            int start=WordStart(prior,prior.Length);
            if(prior.Length==82 && start==0)return null;
            selected=prior.Substring(start);
            // UIA character units and UTF-16 offsets may disagree before the last
            // word (emoji, CRLF). Build the bounded suffix from the caret itself.
            range=selection.Clone();
            range.MoveEndpointByUnit(TextPatternRangeEndpoint.Start,TextUnit.Character,-selected.Length);
            if(range.GetText(83)!=selected)return null;

        }
        bool editable=Object.Equals(range.GetAttributeValue(TextPattern.IsReadOnlyAttribute),false);
        if(!editable && current.TryGetCurrentPattern(ValuePattern.Pattern,out raw))
            editable=!((ValuePattern)raw).Current.IsReadOnly;
        return new Target{window=window,handle=handle,element=new object[]{current,range,selection},text=selected,
            writable=editable,
            end=selected.Length,selection=original.Length,selectionEnd=selected.Length,position=point,line=line,draft=draft};
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static bool SameAccessibleElement(Target previous,Target current)
    {
        var a=(object[])previous.element;
        var b=(object[])current.element;
        return Automation.Compare((AutomationElement)a[0],(AutomationElement)b[0]);
    }

    static bool SameAccessible(Target previous,Target current)
    {
        var a=(object[])previous.element;
        var b=(object[])current.element;
        return Automation.Compare((AutomationElement)a[0],(AutomationElement)b[0]) &&
            ((TextPatternRange)a[1]).Compare((TextPatternRange)b[1]) &&
            (!previous.draft || ((TextPatternRange)a[2]).Compare((TextPatternRange)b[2]));
    }
    static void SelectAccessible(Target current)
    {
        ((TextPatternRange)((object[])current.element)[1]).Select();
    }
    static bool Match(Target a,Target b)
    {
        return b!=null && a.handle==b.handle && a.window==b.window && a.plain==b.plain &&
            a.start==b.start && a.end==b.end && a.selection==b.selection &&
            a.selectionEnd==b.selectionEnd && a.draft==b.draft && a.text==b.text &&
            (a.plain || SameAccessible(a,b));
    }
    static bool NativeReplace(Target current,string replacement)
    {
        IntPtr ignored;
        if ((current.selection!=current.start || current.selectionEnd!=current.end) && Dispatch(current.handle,0xb1,(IntPtr)current.start,
                (IntPtr)current.end,2,150,out ignored)==IntPtr.Zero) return false;
        return PutEditText(current.handle,0xc2,(IntPtr)1,replacement,2,250,out ignored)!=IntPtr.Zero;
    }
    bool running,stopping;
    IDataObject saved;
    uint restoreAt;
    bool pending;
    void RestoreClipboard()
    {
        if(!pending) return;
        pending=false;
        var old=saved; saved=null;
        if(GetClipboardSequenceNumber()!=restoreAt) return;
        if(old==null) Clipboard.Clear();
        else Clipboard.SetDataObject(old,true,4,25);
    }
    async Task<Target> Snapshot(IntPtr window,bool word,bool line=false,bool draft=false)
    {
        var task=Task.Run(()=>ReadTarget(window,word,false,line,draft));
        if(await Task.WhenAny(task,Task.Delay(1600))!=task)
            throw new TimeoutException("Приложение не ответило. Повторите действие.");
        return await task;
    }
    async Task Apply(Target initial,string result)
    {
        if(result==null || result.Length>32000 || result.IndexOf('\0')>=0)
            throw new FormatException("Допустимо до 32 000 символов обычного текста.");
        if(result==initial.text) return;
        var current=await Snapshot(initial.window,initial.start!=initial.selection ||
            (!initial.plain && initial.selection==0 && initial.text.Length!=0),initial.line,initial.draft);
        if(stopping || !Match(initial,current) || GetForegroundWindow()!=initial.window)
            throw new InvalidOperationException("Выделение изменилось. Повторите действие.");
        if(current.plain)
        {
            if(!NativeReplace(current,result)) throw new InvalidOperationException("Поле отклонило изменение.");
            return;
        }
        // Exclude the transient paste from Windows clipboard history and sync.
        var data=new DataObject();
        data.SetData(DataFormats.UnicodeText,result);
        data.SetData("ExcludeClipboardContentFromMonitorProcessing",new System.IO.MemoryStream(new byte[4]));
        data.SetData("CanIncludeInClipboardHistory",new System.IO.MemoryStream(new byte[4]));
        data.SetData("CanUploadToCloudClipboard",new System.IO.MemoryStream(new byte[4]));
        saved=Clipboard.GetDataObject();
        try
        {
            SelectAccessible(current);
            if(stopping || GetForegroundWindow()!=initial.window || CurrentModifiers()!=0) return;
            Clipboard.SetDataObject(data,false,3,25);
            restoreAt=GetClipboardSequenceNumber(); pending=true;
            if(GetForegroundWindow()==initial.window) SendKeys.SendWait("^v");
            await Task.Delay(230);
        }
        finally { RestoreClipboard(); saved=null; }
    }
    async void Command(Keys key)
    {
        if(running || stopping) return;
        running=true;
        try
        {
            var window=GetForegroundWindow();
            for(int i=0;i<100 && !HotkeyReleased(key);i++) await Task.Delay(10);
            if(stopping || GetForegroundWindow()!=window || !HotkeyReleased(key)) return;
            var target=await Snapshot(window,true);
            if(stopping || GetForegroundWindow()!=window) return;
            if(target==null) { Note("Выделите текст в поддерживаемом поле ввода Windows."); return; }
            if(key==Keys.L)
            {
                if(target.text.Length==0) { Note("Выделите слово или поставьте курсор после него."); return; }
                await Apply(target,Swap(target.text));
            }

        }
        catch(Exception e) { if(!stopping) Note(e.Message); }
        finally { running=false; }
    }
}
