using System;
using System.IO;
using System.Drawing;
using System.Text;
class Test
{
    static void Main()
    {
        var wave = new WaveGesture();
        using (var b = new Bitmap(240,120))
        using (var g = Graphics.FromImage(b))
        {
            for(int i=0;i<8;i++)
            {
                g.Clear(Color.Black);
                if (i%2==1) g.FillRectangle(Brushes.White,i%4==1?10:170,10,60,90);
                if(wave.Detect(b, i*100)!=(i==7)) throw new Exception("wave "+i);
            }
        }
        using(var input = new MemoryStream())
        using(var output = new MemoryStream())
        {
            var w=new BinaryWriter(input);
            w.Write(Encoding.ASCII.GetBytes("RIFF"));
            w.Write(36+88200);
            w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            w.Write(16);w.Write((short)1);w.Write((short)1);w.Write(44100);w.Write(88200);
            w.Write((short)2);w.Write((short)16);w.Write(Encoding.ASCII.GetBytes("data"));w.Write(88200);
            for(int i=0;i<88200;i++) w.Write((byte)42);
            input.Position=0;
            Movie.InsertSilence(input,output,new long[]{500,1500});
            output.Position=0;
            if(Movie.SeekPcm(output,0)!=176444) throw new Exception("duration");
            for(int i=0;i<176400;i++)
                if(output.ReadByte()!=(i>=44100 && i<132300?0:42)) throw new Exception("mute");
        }
        Console.WriteLine("OK wave and mute");
    }
}
