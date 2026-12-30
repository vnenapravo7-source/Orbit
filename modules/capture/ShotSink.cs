using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using System.Text;

// Both modules open this same editor with an owned bitmap. The camera never
// starts screen capture or needs a second utility running to take a snapshot.
partial class Tool
{
    readonly string folderFile = Path.Combine(Root,"capture-folder.txt");
    string Folder()
    {
        if (File.Exists(folderFile))
        {
            if (new FileInfo(folderFile).Length>32768) throw new InvalidDataException("Проверьте папку сохранения.");
            string saved=File.ReadAllText(folderFile,new UTF8Encoding(false,true)).Trim();
            if (saved.Length>0)
            {
                if (!Path.IsPathRooted(saved) || saved.IndexOfAny(Path.GetInvalidPathChars())>=0)
                    throw new IOException("Некорректная папка. Выберите другую.");
                return Path.GetFullPath(saved);
            }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),"sTools");
    }

    // Use the Windows shell's current folder dialog. Only keep the path, never
    // a screenshot, unless the user explicitly presses Save.
    [ComImport, Guid("D57C7288-D4AD-4768-BE02-9D969532D960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFolderDialog
    {
        [PreserveSig] int Show(IntPtr window);
        void SetFileTypes();
        void SetFileTypeIndex();
        void GetFileTypeIndex();
        void Advise();
        void Unadvise();
        void SetOptions(uint flags);
        void GetOptions(out uint flags);
        void SetDefaultFolder(IShellItem item);
        void SetFolder(IShellItem item);
        void GetFolder();
        void GetCurrentSelection();
        void SetFileName();
        void GetFileName();
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)]string title);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)]string text);
        void SetFileNameLabel();
        void GetResult(out IShellItem item);
    }
    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem
    {
        void BindToHandler();
        void GetParent();
        void GetDisplayName(uint flags,[MarshalAs(UnmanagedType.LPWStr)]out string path);
    }
    [DllImport("shell32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int SHCreateItemFromParsingName(string path, IntPtr context, ref Guid iid, out IShellItem result);
    bool choosing;
    void ChooseFolder(IWin32Window owner)
    {
        if (choosing) return;
        choosing=true;
        IFolderDialog picker=null;
        IShellItem current=null, selected=null;
        try
        {
            picker=(IFolderDialog)Activator.CreateInstance(Type.GetTypeFromCLSID(
                new Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7"),true));
            uint flags;
            picker.GetOptions(out flags);
            picker.SetOptions(flags|0x20|0x40|0x800|0x02000000); // folders, filesystem, existing, no recent entries
            picker.SetTitle("Папка снимков sTools");
            picker.SetOkButtonLabel("Сохранять здесь");
            var iid=typeof(IShellItem).GUID;
            string initial=Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            try { string old=Folder(); if (Directory.Exists(old)) initial=old; }
            catch(Exception e) { Console.Error.WriteLine(e.Message); }
            if (SHCreateItemFromParsingName(initial,IntPtr.Zero,ref iid,out current)==0)
                picker.SetFolder(current);
            int result=picker.Show(owner.Handle);
            if(result==unchecked((int)0x800704C7)) return;
            Marshal.ThrowExceptionForHR(result);
            picker.GetResult(out selected);
            string path;
            selected.GetDisplayName(0x80058000,out path);
            if (!Directory.Exists(path)) throw new IOException("Папка больше недоступна.");
            string temporary=folderFile+"."+Guid.NewGuid().ToString("N")+".part";
            try
            {
                using (var stream=File.Open(temporary,FileMode.CreateNew,FileAccess.Write))
                using (var text=new StreamWriter(stream,new UTF8Encoding(false))) text.Write(path);
                if (File.Exists(folderFile)) File.Replace(temporary,folderFile,null);
                else File.Move(temporary,folderFile);
            }
            finally { if(File.Exists(temporary)) File.Delete(temporary); }
        }
        catch(Exception ex) { Warn("Не удалось выбрать папку. " + ex.Message); }
        finally
        {
            if (selected!=null) Marshal.ReleaseComObject(selected);
            if (current!=null) Marshal.ReleaseComObject(current);
            if (picker!=null) Marshal.ReleaseComObject(picker);
            choosing=false;
        }
    }

    static ShotEditor.Theme EditorTheme()
    {
        return MintTheme.Enabled ? new ShotEditor.Theme {
            Surface=MintTheme.Base,Ink=MintTheme.Text,Muted=MintTheme.Sub,Accent=MintTheme.Accent,
            Panel=MintTheme.Card,Well=MintTheme.Well,Edge=MintTheme.Edge,
            Primary=MintTheme.Primary,OnPrimary=MintTheme.OnPrimary
        } : null;
    }

    void ShowShot(Bitmap image)
    {
        // ShotDocument borrows the caller's image until this dialog closes.
        var bounds=Screen.FromPoint(Cursor.Position).WorkingArea;
        int width = Math.Min(bounds.Width * 9 / 10, Math.Max(1040, image.Width + 48));
        int height = Math.Min(bounds.Height * 9 / 10, Math.Max(640, image.Height + 200));
        bounds = new Rectangle(bounds.Left+(bounds.Width-width)/2, bounds.Top+(bounds.Height-height)/2, width, height);
        using(var editor=new ShotEditor(image,bounds,Surface.GetBrightness()<.5,ChooseFolder,SaveShot,Warn,EditorTheme()))
        {
            editor.Shown+=delegate{editor.Activate();};
            Action<bool> update=delegate{editor.ApplyAppearance(MintTheme.Dark,EditorTheme());};
            AppearanceChanged+=update;
            try{editor.ShowDialog();}
            finally{AppearanceChanged-=update;}
        }
    }
    static void CopyResult(Bitmap image, byte[] png)
    {
        // The Windows clipboard also needs CF_BITMAP for apps that ignore PNG.
        var data=new DataObject();
        if (Environment.OSVersion.Platform==PlatformID.Win32NT)
            data.SetImage(image);
        else
            data.SetData("image/png",false,png);
        data.SetData("PNG",false,new MemoryStream(png,false));
        Clipboard.SetDataObject(data,true,5,50);
    }
    bool saving;
    static void WritePng(byte[] png, string path)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using (var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write))
                stream.Write(png,0,png.Length);
            File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    async Task SaveShot(Bitmap image, bool saveFile)
    {
        saving=true;
        try
        {
            string dir=saveFile ? Folder() : null;
            byte[] png=await Task.Run(delegate {
                using (var stream=new MemoryStream())
                {
                    image.Save(stream,ImageFormat.Png);
                    var bytes=stream.ToArray();
                    if(saveFile)
                    {
                        Directory.CreateDirectory(dir);
                        string name=DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff")+".png";
                        WritePng(bytes,Path.Combine(dir,name));
                    }
                    return bytes;
                }
            });
            if (!saveFile && !IsDisposed) CopyResult(image,png);
        }
        finally { saving=false; }
    }
}
