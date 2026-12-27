using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

// A Windows 11 Explorer tab can have a selection even when the tab is hidden.
// Match the shell view to the keyboard focus before reading any selected item.
static class ExplorerView
{
    [StructLayout(LayoutKind.Sequential)]
    struct GuiState
    {
        public int size, flags;
        public IntPtr active, focus, capture, menu, move, caret;
        public int left, top, right, bottom;
    }
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GuiState state);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool IsChild(IntPtr parent,IntPtr child);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd,StringBuilder name,int length);

    [ComImport,Guid("6D5140C1-7436-11CE-8034-00AA006009FA"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface Services
    {
        [PreserveSig] int QueryService(ref Guid service,ref Guid iid,out ShellBrowser value);
    }
    // The first IShellBrowser slot is IOleWindow::GetWindow.
    [ComImport,Guid("000214E2-0000-0000-C000-000000000046"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ShellBrowser
    {
        [PreserveSig] int GetWindow(out IntPtr handle);
    }
    [ComImport,Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"),InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface ShellWindows
    {
        // IShellWindows slots preceding FindWindowSW, not invoked by this client.
        void Count(); void Item(); void Enumerator(); void Register(); void RegisterPending();
        void Revoke(); void OnNavigate(); void OnActivated();
        [PreserveSig] int FindWindowSW([In,MarshalAs(UnmanagedType.Struct)] ref object loc,
            [In,MarshalAs(UnmanagedType.Struct)] ref object root,int type,out int hwnd,int flags,
            [MarshalAs(UnmanagedType.IDispatch)] out object browser);
    }
    static string ClassName(IntPtr hwnd)
    {
        var name=new StringBuilder(128);
        GetClassName(hwnd,name,name.Capacity);
        return name.ToString();
    }
    static bool Desktop(string name) {return name=="Progman" || name=="WorkerW";}
    internal static bool Supported(string name) {return name=="CabinetWClass" || Desktop(name);}
    static IntPtr Tab(object browser)
    {
        try
        {
            var service=browser as Services;
            if(service==null)return IntPtr.Zero;
            var iid=new Guid("000214E2-0000-0000-C000-000000000046");
            var top=new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837");
            foreach(Guid id in new[]{top,iid})
            {
                Guid request=id;
                ShellBrowser window;
                if(service.QueryService(ref request,ref iid,out window)!=0)continue;
                IntPtr handle;
                if(window!=null && window.GetWindow(out handle)==0 && handle!=IntPtr.Zero) return handle;
            }
        }
        catch(COMException) { /* Older shells have no per-tab window. */ }
        return IntPtr.Zero;
    }
    // A single legacy window may have no tab handle. Never use that fallback
    // when several tabs share its HWND, or to pick a known inactive tab.
    internal static int Select(IList<int> matches)
    {
        int selected=-1;
        for(int i=0;i<matches.Count;i++)
        {
            if(matches[i]!=1)continue;
            if(selected!=-1)return -1;
            selected=i;
        }
        return selected<0 && matches.Count==1 && matches[0]==0 ? 0 : selected;
    }
    internal static object Focused(IntPtr foreground)
    {
        if(foreground==IntPtr.Zero || foreground!=GetForegroundWindow()) return null;
        string host=ClassName(foreground);
        if(!Supported(host)) return null;
        var gui=new GuiState {size=Marshal.SizeOf(typeof(GuiState))};
        if(!GetGUIThreadInfo(0,ref gui) || gui.focus==IntPtr.Zero || gui.caret!=IntPtr.Zero) return null;
        string control=ClassName(gui.focus);
        if(control!="DirectUIHWND" && control!="SysListView32")return null;
        var type=Type.GetTypeFromProgID("Shell.Application");
        if(type==null)return null;
        dynamic application=Activator.CreateInstance(type);
        object windows=application.Windows();
        object selected;
        if(Desktop(host))
        {
            object loc=0, root=null;
            int hwnd;
            // SWC_DESKTOP, SWFO_NEEDDISPATCH
            var list=windows as ShellWindows;
            if(list==null || list.FindWindowSW(ref loc,ref root,8,out hwnd,1,out selected)!=0 || selected==null) return null;
        }
        else
        {
            var candidates=new List<object>();
            var matches=new List<int>();
            foreach(dynamic browser in (dynamic)windows)
            {
                try
                {
                    if((long)browser.HWND!=foreground.ToInt64())continue;
                    IntPtr tab=Tab((object)browser);
                    int match=tab==IntPtr.Zero || tab==foreground ? 0 :
                        IsWindowVisible(tab) && (tab==gui.focus || IsChild(tab,gui.focus)) ? 1 : -1;
                    candidates.Add((object)browser);
                    matches.Add(match);
                }
                catch(COMException) { /* A tab may have closed during enumeration. */ }
            }
            int index=Select(matches);
            if(index<0)return null;
            selected=candidates[index];
        }
        object document=((dynamic)selected).Document;
        IntPtr focus=gui.focus;
        return GetForegroundWindow()==foreground && GetGUIThreadInfo(0,ref gui) && gui.focus==focus ? document : null;
    }
}
