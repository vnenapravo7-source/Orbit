// Compile as a separate test executable against System.Windows.Forms.
// Pass the full path of a built managed module as the first argument.
using System;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
class Shortcuts
{
    static Type orbit;
    static object Call(string method, Keys key)
    {
        return orbit.GetMethod(method,BindingFlags.Static | BindingFlags.NonPublic).Invoke(null,new object[]{key});
    }
    static void Check(bool success, string name)
    {
        if (!success) throw new Exception(name);
        Console.WriteLine("OK " + name);
    }
    static void Main(string[] args)
    {
        Environment.SetEnvironmentVariable("STOOLS_KEYS","S=6,83;W=6,87;L=9,81;D=0,0;M=0,118;X=22,999;SOMETHING;Space=7,32;F10=15,32");
        orbit=Assembly.LoadFile(Path.GetFullPath(args[0])).GetType("Orbit",true);
        Check((uint)Call("EffectiveModifiers",Keys.S)==6 && (Keys)Call("EffectiveKey",Keys.W)==Keys.W,"Win32 mask and key");
        Check((string)Call("HotkeyLabel",Keys.L)=="Alt + Win + Q","remapped hold");
        Check((Keys)Call("EffectiveKey",Keys.D)==Keys.None && !(bool)Call("HotkeyDown",Keys.D) &&
              (bool)Call("HotkeyReleased",Keys.D),"disabled shortcut");
        Check((string)Call("CompactHotkey",Keys.F10)=="Ctrl+Alt+Shift+Win+Пробел" &&
              (string)Call("CompactHotkey",Keys.L)=="Alt + Win + Q" &&
              (string)Call("CompactHotkey",Keys.D)=="отключено","compact long, short and disabled shortcuts");
        Check((string)Call("HotkeyLabel",Keys.M)=="F7","no modifiers");
        Check((string)Call("HotkeyLabel",Keys.Space)=="Ctrl + Alt + Shift + Пробел","named key");
        Check((string)Call("HotkeyLabel",Keys.X)=="Ctrl + Alt + X" &&
              (uint)Call("EffectiveModifiers",Keys.F)==3,"invalid and absent bindings");
        if (Path.GetFileNameWithoutExtension(args[0]).Equals("layout",StringComparison.OrdinalIgnoreCase))
        {
            var tool=orbit.Assembly.GetType("Tool",true);
            var flags=BindingFlags.NonPublic|BindingFlags.Static;
            var expand=tool.GetMethod("Expand",flags);
            var replace=tool.GetMethod("ReplaceLiteral",flags);
            Check((string)expand.Invoke(null,new object[]{"{текст} {время}","{время}",new DateTime(2026,1,1,13,35,0)})==
                "{время} "+new DateTime(2026,1,1,13,35,0).ToString("HH:mm"),"template preserves selection");
            Check((string)replace.Invoke(null,new object[]{"a.*a.*",".*","x"})=="axax","literal replacement");
            try
            {
                replace.Invoke(null,new object[]{new String('a',32000),"a","zz"});
                throw new Exception("replacement limit");
            }
            catch(TargetInvocationException ex){Check(ex.InnerException is FormatException,"replacement limit");}
            var swap=tool.GetMethod("Swap",flags);
            Check((string)swap.Invoke(null,new object[]{"Ghbdtn? rfr ltkf&"})=="Привет, как дела?","punctuation RU");
            Check((string)swap.Invoke(null,new object[]{"Привет, как дела?"})=="Ghbdtn? rfr ltkf&","punctuation EN");
            var hint=tool.GetMethod("Hint",flags);
            Check((string)hint.Invoke(null,new object[]{"ghbdtn"})=="привет" &&
                hint.Invoke(null,new object[]{"abc123"})==null && hint.Invoke(null,new object[]{"привет"})==null,"optional suggestions");
            var explain=tool.GetMethod("Explain",flags);
            Check(((string)explain.Invoke(null,new object[]{"Ошибка 0x80070005."})).Contains("запрещён"),"HRESULT");
            Check(((string)explain.Invoke(null,new object[]{"112"})).Contains("места"),"Win32");
            var sites=tool.GetMethod("Sites",flags);
            var unique=(string[])sites.Invoke(null,new object[]{"example.org, https://EXAMPLE.ORG; example.org:443"});
            Check(unique.Length==1 && unique[0]=="https://example.org","exact origin");
            foreach(string address in new[]{"*","http://example.org","https://u@a.example","https://a.example/p","*.example.org","https://a.example?ref=b"})
            {
                try {sites.Invoke(null,new object[]{address});throw new Exception("allowed unsafe address");}
                catch(TargetInvocationException ex){Check(ex.InnerException is FormatException,"reject "+address);}
            }
            var resources=orbit.Assembly.GetManifestResourceNames();
            foreach(var name in new[]{"manifest.json","popup.css","popup.html","popup.js","page.js","language.js"})
                Check(Array.IndexOf(resources,"sTools."+name)>=0,"browser resource "+name);
        }
    }
}
