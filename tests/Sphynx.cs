using System;
using System.IO;
using System.Collections.Generic;
using System.Web.Script.Serialization;
using System.Linq;
using Map = System.Collections.Generic.Dictionary<string, object>;
using System.Drawing;
using System.Drawing.Imaging;

class SphynxTests
{
    static bool HasHead(Bitmap bmp){
        int visible=0;
        for(int y=0;y<bmp.Height/2;y+=3)
        for(int x=0;x<bmp.Width;x+=3)
            if(bmp.GetPixel(x,y).A>100)visible++;
        return visible>bmp.Width*bmp.Height/150;
    }
    static void Main(string[] args)
    {
        var area=new Rectangle(-1440,0,1440,960);
        var tall=new Rectangle(-340,330,310,630);
        var portrait=SphynxPlacement.Fit(area,tall,new Size(310,347),true);
        if(portrait.Bottom!=area.Bottom || portrait.Left!=tall.Left ||
            SphynxPlacement.Fit(area,portrait,tall.Size,true)!=tall)throw new Exception("Model drift");
        var restored=SphynxPlacement.Fit(area,new Rectangle(-310,120,0,0),portrait.Size,false);
        if(restored.Top!=120 || restored.Right!=area.Right)throw new Exception("Saved position");
        var large=SphynxPlacement.Fit(area,restored,new Size(400,680),true);
        if(large.Top!=0 || large.Right!=0 || !area.Contains(large))throw new Exception("Screen edges");
        var parser=new JavaScriptSerializer {MaxJsonLength=12000000,RecursionLimit=32};
        foreach(string value in new[]{"Portrait","Upright"}){
            string name="modules/sphynx/Sphynx-"+value+".json";
            Map pack=(Map)parser.DeserializeObject(File.ReadAllText(name));
            string data=(string)((Map)pack["glb3d"])["dataUrl"];
            var bytes=Convert.FromBase64String(data.Split(',')[1]);
            using(var m=new Model(bytes,parser,()=>false)){
                var hashes=new HashSet<string>();
                for(int state=0;state<8;state++){
                    var image=m.Frame((state&1)>0,(state&2)>0,(state&4)>0);
                    if(!HasHead(image) || image.GetPixel(0,0).A!=0)throw new Exception("Invalid pose");
                    using(var stream=new MemoryStream()){
                        image.Save(stream,ImageFormat.Png);
                        using(var hash=System.Security.Cryptography.SHA256.Create()){
                            if(!hashes.Add(BitConverter.ToString(hash.ComputeHash(stream.ToArray()))))throw new Exception("Pose missing");
                        }
                        if(args.Length>0)File.WriteAllBytes(Path.Combine(args[0],value+state+".png"),stream.ToArray());
                    }
                }
                Console.WriteLine(value+" · 8 distinct transparent poses with a visible head");
            }
        }
        try{new Model(new byte[50],parser,()=>false);throw new Exception("Invalid header accepted");}
        catch(InvalidDataException){}
    }
}
