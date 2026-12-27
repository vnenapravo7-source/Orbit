using System;
using System.IO;
using System.Text;

// Inspect stream descriptors, not strings in compressed media or tags. Skip
// payloads by seeking, cap metadata work and never follow container references.
sealed partial class ConvertSource
{
    [Flags] enum Tracks { None=0, Audio=1, Video=2 }
    static ConvertSource Media(FileInfo file,Tracks tracks,string video,string audio)
    {
        if(tracks==Tracks.Audio) return new ConvertSource(file,ContentKind.Audio,audio);
        return new ConvertSource(file,ContentKind.Video,video,(tracks&Tracks.Audio)!=0);
    }
    // ID3v2 metadata is shared by MP3, ADTS AAC and some FLAC files. Album
    // art can be larger than the inspection buffer. Jump over it once and
    // check elementary-stream headers, never audio-looking bytes in the tag.
    static string AudioHeader(BinaryReader reader,byte[] data)
    {
        if(Tag(data,0,3)=="ID3")
        {
            if(data.Length<10 || data[3]<2 || data[3]>4)return null;
            int length=0;
            for(int i=6;i<10;i++)
            {
                if(data[i]>=128)return null;
                length=(length<<7)|data[i];
            }
            int skip=10+length+(data[3]==4 && (data[5]&16)!=0?10:0);
            if(skip>=reader.BaseStream.Length)return null;
            reader.BaseStream.Position=skip;
            data=reader.ReadBytes(16384);
        }
        if(Tag(data,0,4)=="fLaC")return "FLAC";
        if(data.Length<4 || data[0]!=255)return null;
        if(data.Length>=7 && (data[1]&0xf6)==0xf0 && (data[2]&0x3c)!=0x3c)
        {
            int frame=((data[3]&3)<<11)+(data[4]<<3)+(data[5]>>5);
            if(frame>=7 && (frame==data.Length ||
               (frame+1<data.Length && data[frame]==255 && (data[frame+1]&0xf6)==0xf0)))
                return "AAC";
        }
        if((data[1]&0xe0)==0xe0 && (data[1]&24)!=8 && (data[2]&12)!=12 && (data[2]&240)!=240)
        {
            if((data[1]&6)==2)return "MP3";
            if((data[1]&6)==4)return "MP2";
        }
        return null;
    }

    // MPEG-1/2 program stream. The stream ID and optional DVD private-stream
    // sub-ID identify the audio track. Skip complete PES payloads as units.
    static Tracks ProgramStream(byte[] data,out bool dvd)
    {
        dvd=false;
        Tracks tracks=Tracks.None;
        int at=0;
        while(at<=data.Length-6 && data[at]==0 && data[at+1]==0 && data[at+2]==1)
        {
            int id=data[at+3];
            if(id==0xba)
            {
                if((data[at+4]&0xf0)==0x20)at+=12;
                else if(at<=data.Length-14 && (data[at+4]&0xc0)==0x40)at+=14+(data[at+13]&7);
                else break;
                continue;
            }
            int length=(data[at+4]<<8)+data[at+5];
            if(length<1)break;
            int end=at+6+length;
            if(id>=0xc0 && id<=0xdf)tracks|=Tracks.Audio;
            if(id>=0xe0 && id<=0xef)tracks|=Tracks.Video;
            if(id==0xbd && length>3 && at<=data.Length-9 && (data[at+6]&0xc0)==0x80)
            {
                int start=at+9+data[at+8];
                if(start<end && start<data.Length && data[start]>=0x80 && data[start]<=0xaf)
                {
                    dvd=true;
                    tracks|=Tracks.Audio;
                }
            }
            at=end;
        }
        return tracks;
    }
    static long BigEndian(BinaryReader reader,int count)
    {
        long n=0;
        for(int i=0;i<count;i++) n=(n<<8)|reader.ReadByte();
        return n;
    }
    // Ogg can contain multiple streams in any order. Read only their first
    // packets, not codec names in comments or compressed data.
    static ConvertSource Ogg(FileInfo file,byte[] data)
    {
        Tracks tracks=Tracks.None;
        bool opus=false;
        for(int at=0;at<=data.Length-27 && Tag(data,at,4)=="OggS";)
        {
            if(data[at+4]!=0 || (data[at+5]&2)==0)break;
            int packet=at+27+data[at+26];
            if(packet>data.Length)break;
            int size=0;
            for(int i=at+27;i<packet;i++)size+=data[i];
            if(size>=7 && packet<=data.Length-7)
            {
                if(data[packet]==128 && Tag(data,packet+1,6)=="theora")tracks|=Tracks.Video;
                else if(size>=8 && Tag(data,packet,8)=="OpusHead")
                {
                    opus=true;
                    tracks|=Tracks.Audio;
                }
                else if(data[packet]==1 && Tag(data,packet+1,6)=="vorbis" ||
                        data[packet]==127 && Tag(data,packet+1,4)=="FLAC" || Tag(data,packet,8)=="Speex   ")
                    tracks|=Tracks.Audio;
            }
            at=packet+size;
        }
        if(tracks==Tracks.None)throw new InvalidDataException("Нет поддерживаемых дорожек Ogg.");
        return Media(file,tracks,"OGV",opus?"OPUS":"OGG");
    }
    // moov can be behind several GiB of media. The audio track descriptor
    // can also follow large sample tables, even in a short high-FPS recording.
    static Tracks Iso(Stream stream)
    {
        using(var reader=new BinaryReader(stream,Encoding.ASCII,true))
        {
            stream.Position=0;
            int budget=4096;
            return Iso(reader,stream.Length,0,ref budget);
        }
    }
    static Tracks Iso(BinaryReader reader,long end,int depth,ref int budget)
    {
        var stream=reader.BaseStream;
        Tracks result=Tracks.None;
        while(stream.Position<=end-8 && --budget>=0)
        {
            long start=stream.Position;
            long length=BigEndian(reader,4);
            string type=Encoding.ASCII.GetString(reader.ReadBytes(4));
            if(length==0)length=end-start;
            else if(length==1)
            {
                if(stream.Position>end-8)break;
                length=BigEndian(reader,8);
            }
            if(length<stream.Position-start || length>end-start)break;
            long next=start+length;
            if((depth==0 && type=="moov") || (depth==1 && type=="trak") || (depth==2 && type=="mdia"))
                result|=Iso(reader,next,depth+1,ref budget);
            else if(depth==3 && type=="hdlr" && stream.Position<=next-12)
            {
                stream.Position+=8;
                string handler=Encoding.ASCII.GetString(reader.ReadBytes(4));
                if(handler=="soun")result|=Tracks.Audio;
                if(handler=="vide")result|=Tracks.Video;
            }
            stream.Position=next;
        }
        return result;
    }
    static long Variable(BinaryReader reader,long end,bool id)
    {
        if(reader.BaseStream.Position>=end)return -1;
        int first=reader.ReadByte(),mask=128,count=1;
        while(mask>0 && (first&mask)==0){mask>>=1;count++;}
        if(count>(id?4:8) || reader.BaseStream.Position>end-(count-1))return -1;
        long value=((long)(id?first:first&(mask-1))<<((count-1)*8))|BigEndian(reader,count-1);
        // EBML uses all value bits set for a segment of unknown size.
        return !id && value==(1L<<(count*7))-1?end-reader.BaseStream.Position:value;
    }
    static ConvertSource Matroska(FileInfo file,Stream stream)
    {
        using(var reader=new BinaryReader(stream,Encoding.ASCII,true))
        {
            stream.Position=0;
            int budget=4096;
            bool webm=false;
            Tracks tracks=Ebml(reader,stream.Length,0,ref webm,ref budget);
            return Media(file,tracks,webm?"WEBM":"MKV",webm?"WEBM":"MKA");
        }
    }
    static Tracks Ebml(BinaryReader reader,long end,long parent,ref bool webm,ref int budget)
    {
        var stream=reader.BaseStream;
        Tracks result=Tracks.None;
        while(stream.Position<end && --budget>=0)
        {
            long id=Variable(reader,end,true),size=Variable(reader,end,false);
            if(id<0 || size<0 || size>end-stream.Position)break;
            long next=stream.Position+size;
            if(parent==0 && (id==0x1a45dfa3 || id==0x18538067) ||
               parent==0x18538067 && id==0x1654ae6b || parent==0x1654ae6b && id==0xae)
                result|=Ebml(reader,next,id,ref webm,ref budget);
            else if(parent==0x1a45dfa3 && id==0x4282 && size==4)
                webm=Encoding.ASCII.GetString(reader.ReadBytes(4))=="webm";
            else if(parent==0xae && id==0x83 && size>=1 && size<=8)
            {
                long type=BigEndian(reader,(int)size);
                if(type==1)result|=Tracks.Video;
                if(type==2)result|=Tracks.Audio;
            }
            stream.Position=next;
            if(parent==0x18538067 && id==0x1654ae6b)break;
        }
        return result;
    }
    static Tracks Avi(byte[] data,int at,int end,int level)
    {
        Tracks result=Tracks.None;
        for(int i=0;i<512 && at<=end-8;i++)
        {
            int length=BitConverter.ToInt32(data,at+4);
            if(length<0)break;
            string type=Tag(data,at,4),kind=Tag(data,at+8,4);
            if(type=="LIST" && length>=4 && (level==0 && kind=="hdrl" || level==1 && kind=="strl"))
                result|=Avi(data,at+12,(int)Math.Min(end,(long)at+8+length),level+1);
            if(level==2 && type=="strh" && length>=4 && at<=end-12)
            {
                if(kind=="auds")result|=Tracks.Audio;
                if(kind=="vids")result|=Tracks.Video;
            }
            if(length>end-at-8)break;
            at+=8+length+(length&1);
        }
        return result;
    }
    static Tracks Asf(Stream stream)
    {
        if(stream.Length<30)return Tracks.None;
        using(var reader=new BinaryReader(stream,Encoding.ASCII,true))
        {
            stream.Position=24;
            int count=Math.Min(512,reader.ReadInt32());
            stream.Position=30;
            Tracks result=Tracks.None;
            for(int i=0;i<count && stream.Position<=stream.Length-24;i++)
            {
                long start=stream.Position;
                var type=new Guid(reader.ReadBytes(16));
                long length=reader.ReadInt64();
                if(length<24 || length>stream.Length-start)break;
                if(type==new Guid("b7dc0791-a9b7-11cf-8ee6-00c00c205365") && length>=40)
                {
                    var track=new Guid(reader.ReadBytes(16));
                    if(track==new Guid("f8699e40-5b4d-11cf-a8fd-00805f5c442b"))result|=Tracks.Audio;
                    if(track==new Guid("bc19efc0-5b4d-11cf-a8fd-00805f5c442b"))result|=Tracks.Video;
                }
                stream.Position=start+length;
            }
            return result;
        }
    }
    // Standard transport streams and Blu-ray packets with a four-byte prefix.
    // Use program descriptors and audio/video PES packet starts only.
    static Tracks Transport(byte[] data)
    {
        foreach(int stride in new[]{188,192})
        {
            int first=stride-188;
            if(data.Length<first+stride*3 || data[first]!=0x47 || data[first+stride]!=0x47 ||
               data[first+stride*2]!=0x47)continue;
            Tracks result=Tracks.None;
            for(int at=first;at<=data.Length-188;at+=stride)
            {
                if(data[at]!=0x47)break;
                if((data[at+1]&0xc0)!=0x40 || (data[at+3]&0xd0)!=0x10)continue;
                int p=at+4,end=at+188;
                if((data[at+3]&0x20)!=0)p+=1+data[p];
                if(p>end-4)continue;
                if(data[p]==0 && data[p+1]==0 && data[p+2]==1)
                {
                    int id=data[p+3];
                    if(id>=0xc0 && id<=0xdf)result|=Tracks.Audio;
                    if(id>=0xe0 && id<=0xef)result|=Tracks.Video;
                    continue;
                }
                p+=1+data[p];
                if(p>end-12 || data[p]!=2 || (data[p+1]&0xf0)!=0xb0)continue;
                int stop=Math.Min(end,p+3+((data[p+1]&15)<<8)+data[p+2]-4);
                p+=12+((data[p+10]&15)<<8)+data[p+11];
                while(p<=stop-5)
                {
                    switch(data[p])
                    {
                        case 1:case 2:case 0x10:case 0x1b:case 0x24:result|=Tracks.Video;break;
                        case 3:case 4:case 0x0f:case 0x11:case 0x81:case 0x87:result|=Tracks.Audio;break;
                    }
                    p+=5+((data[p+3]&15)<<8)+data[p+4];
                }
            }
            if(result!=Tracks.None)return result;
        }
        return Tracks.None;
    }
}
