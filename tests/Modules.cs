using System;
using System.IO;
using System.Drawing;
using System.Reflection;
class Checks {
    static object Call(string module,string method,params object[] args){
        var path=Path.GetFullPath("dist/packages/"+module+".exe");
        var type=Assembly.LoadFile(path).GetType("Tool");
        return type.GetMethod(method,BindingFlags.Static|BindingFlags.NonPublic).Invoke(null,args);
    }
    static void Check(bool ok,string name){
        if(!ok)throw new Exception(name);
        Console.WriteLine("OK "+name);
    }
    [STAThread] static void Main(){
        string dir=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString())).FullName;
        try{
            Check((string)Call("layout","Swap","Ghbdtn!")=="Привет!","layout RU");
            Check((string)Call("layout","Swap","руддщ")=="hello","layout EN");
            var text=Path.Combine(dir,"a.txt");File.WriteAllText(text,"тест");
            Check((string)Call("preview","Read",text)=="тест","preview UTF-8");
            var csv=Path.Combine(dir,"x.csv");
            File.WriteAllText(csv,"Application,ProcessID,FrameTime\na,1,16\na,1,16\na,1,17\na,1,99\n");
            Check(((string[])Call("trace","Analyze",csv)).Length==2,"frame spike");
            var p=Path.Combine(dir,"sample.png");
            using(var bmp=new Bitmap(24,16))bmp.Save(p,System.Drawing.Imaging.ImageFormat.Png);
            using(var view=(Bitmap)Call("preview","Read",p))Check(view.Height==16,"preview PNG");
            Call("convert","ConvertFiles",new[]{p},"JPG");
            using(var jpg=Image.FromFile(Path.ChangeExtension(p,"orbit.jpg")))Check(jpg.Width==24,"convert JPEG");
            try{Call("convert","ConvertFiles",new[]{p},"JPG");throw new Exception("overwrite");}
            catch(TargetInvocationException ex){Check(ex.InnerException is IOException,"no overwrite");}
        }finally{Directory.Delete(dir,true);}
    }
}
