using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Collections.Generic;
using System.Globalization;

static partial class Documents
{
    internal static string Read(ConvertSource item,Action check=null)
    {
        return Read(item.File,item.Format,check);
    }
    internal static void Write(ConvertSource item,string path,string ext,Action check)
    {
        string plain=Read(item,check);
        check();
        if(ext=="XLSX"){WriteWorkbook(path,plain,item.Format=="TSV",check);return;}
        if(ext=="DOCX" || ext=="ODT") { WritePackage(path,plain,ext=="DOCX",check); return; }
        using(var file=File.Open(path,FileMode.CreateNew,FileAccess.Write))
        {
            if(ext=="PDF") { PdfPages.Text(file,plain,check); return; }
            // Windows spreadsheet applications use the BOM to distinguish
            // UTF-8 Cyrillic from the machine's legacy code page.
            using(var writer=new StreamWriter(file,ext=="CSV" || ext=="TSV"?new UTF8Encoding(true,true):Utf8))
            {
                switch(ext)
                {
                    case "HTML":
                        writer.Write("<!doctype html><meta charset=\"utf-8\"><pre>");
                        writer.Write(WebUtility.HtmlEncode(plain));
                        writer.Write("</pre>"); break;
                    case "RTF":
                        writer.Write(@"{\rtf1\ansi\ansicpg1252\uc1 ");
                        foreach(char c in plain)
                        {
                            if(c=='\n') writer.Write(@"\par ");
                            else if(c=='\t') writer.Write(@"\tab ");
                            else if(c=='{' || c=='}' || c=='\\') { writer.Write('\\'); writer.Write(c); }
                            else if(c<32 || c>126) writer.Write(@"\u"+unchecked((short)c).ToString(CultureInfo.InvariantCulture)+"?");
                            else writer.Write(c);
                        }
                        writer.Write('}'); break;
                    case "CSV": case "TSV":
                        if(ext=="TSV" && item.Format=="XLSX") writer.Write(plain);
                        else Delimited(writer,plain,ext=="CSV");
                        break;
                    default: writer.Write(plain); break;
                }
            }
        }
    }
    static void Delimited(TextWriter writer,string plain,bool csv)
    {
        char target=csv?',':'\t';
        Fields(plain,csv,delegate(string value,char end){
            writer.Write(QuotedCell(value,target));
            if(end!='\0')writer.Write(end=='\n'?end:target);
        });
    }
    static void Fields(string plain,bool tabs,Action<string,char> accept)
    {
        char source=tabs?'\t':',';
        if(!tabs)
        {
            int semicolon=0,comma=0;
            bool inQuotes=false;
            foreach(char c in plain)
            {
                if(c=='"') inQuotes=!inQuotes;
                if(inQuotes) continue;
                if(c=='\n') break;
                if(c==';') semicolon++;
                if(c==',') comma++;
            }
            if(semicolon>comma) source=';';
        }
        bool quoted=false;
        var field=new StringBuilder();
        for(int i=0;i<=plain.Length;i++)
        {
            char c=i==plain.Length?'\0':plain[i];
            if(c=='"' && (quoted || field.Length==0))
            {
                if(quoted && i+1<plain.Length && plain[i+1]=='"') { field.Append(c); i++; }
                else quoted=!quoted;
            }
            else if(!quoted && (c==source || c=='\n' || c==0))
            {
                if(c!='\0' || i==0 || plain[i-1]!='\n') accept(field.ToString(),c);
                field.Clear();
            }
            else field.Append(c);
        }
        if(quoted) throw new InvalidDataException("Незакрытые кавычки в таблице.");
    }
    static void Entry(ZipArchive zip,string name,string text)
    {
        var entry=zip.CreateEntry(name,name=="mimetype" ? CompressionLevel.NoCompression : CompressionLevel.Optimal);
        using(var writer=new StreamWriter(entry.Open(),Utf8)) writer.Write(text);
    }
    static void WritePackage(string path,string content,bool docx,Action check)
    {
        using(var file=File.Open(path,FileMode.CreateNew,FileAccess.Write))
        using(var zip=new ZipArchive(file,ZipArchiveMode.Create))
        {
            if(docx)
            {
                Entry(zip,"[Content_Types].xml","<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">"+
                    "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>"+
                    "<Default Extension=\"xml\" ContentType=\"application/xml\"/>"+
                    "<Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/></Types>");
                Entry(zip,"_rels/.rels","<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">"+
                    "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/></Relationships>");
            }
            else
            {
                Entry(zip,"mimetype",Mime);
                Entry(zip,"META-INF/manifest.xml","<manifest:manifest xmlns:manifest=\"urn:oasis:names:tc:opendocument:xmlns:manifest:1.0\" manifest:version=\"1.2\">"+
                    "<manifest:file-entry manifest:full-path=\"/\" manifest:media-type=\""+Mime+"\"/>"+
                    "<manifest:file-entry manifest:full-path=\"content.xml\" manifest:media-type=\"text/xml\"/></manifest:manifest>");
            }
            var part=zip.CreateEntry(docx?"word/document.xml":"content.xml");
            var options=new XmlWriterSettings { Encoding=Utf8,CloseOutput=true };
            using(var xml=XmlWriter.Create(part.Open(),options))
            using(var lines=new StringReader(content))
            {
                if(docx)
                {
                    xml.WriteStartElement("w","document",Word);
                    xml.WriteStartElement("w","body",Word);
                }
                else
                {
                    xml.WriteStartElement("office","document-content",Office);
                    xml.WriteAttributeString("office","version",Office,"1.2");
                    xml.WriteAttributeString("xmlns","text",null,Text);
                    xml.WriteStartElement("office","body",Office);
                    xml.WriteStartElement("office","text",Office);
                }
                int count=0;
                do
                {
                    check();
                    if(++count>100000) throw new InvalidDataException("Слишком много абзацев.");
                    string line=lines.ReadLine() ?? "";
                    if(docx)
                    {
                        xml.WriteStartElement("w","p",Word);
                        xml.WriteStartElement("w","r",Word);
                        int column=0;
                        foreach(string partText in line.Split('\t'))
                        {
                            if(column++>0) xml.WriteElementString("w","tab",Word,"");
                            xml.WriteStartElement("w","t",Word);
                            xml.WriteAttributeString("xml","space",null,"preserve");
                            xml.WriteString(partText);
                            xml.WriteEndElement();
                        }
                        xml.WriteEndElement();
                    }
                    else
                    {
                        xml.WriteStartElement("text","p",Text);
                        int start=0;
                        for(int i=0;i<line.Length;i++) if(line[i]==' ' || line[i]=='\t')
                        {
                            xml.WriteString(line.Substring(start,i-start));
                            if(line[i]=='\t') xml.WriteElementString("text","tab",Text,"");
                            else
                            {
                                int first=i;
                                while(i+1<line.Length && line[i+1]==' ')i++;
                                xml.WriteStartElement("text","s",Text);
                                if(i>first) xml.WriteAttributeString("text","c",Text,(i-first+1).ToString());
                                xml.WriteEndElement();
                            }
                            start=i+1;
                        }
                        xml.WriteString(line.Substring(start));
                    }
                    xml.WriteEndElement();
                } while(lines.Peek()>=0);
                if(content.EndsWith("\n",StringComparison.Ordinal))
                    xml.WriteElementString(docx?"w":"text","p",docx?Word:Text,"");
                xml.WriteEndDocument();
            }
        }
        CheckXmlSize(path,docx?"word/document.xml":"content.xml");
        if(!docx) StoreMime(path);
    }

    // ODF requires the first member to be stored, without even a DEFLATE
    // wrapper. On .NET Framework NoCompression can still write method 8.
    // Normalize only our own three-entry archive, never one supplied as input.
    static void StoreMime(string path)
    {
        byte[] zip=File.ReadAllBytes(path);
        if(BitConverter.ToUInt16(zip,8)==0) return;
        byte[] type=Encoding.ASCII.GetBytes(Mime);
        int start=30+BitConverter.ToUInt16(zip,26),packed=BitConverter.ToInt32(zip,18);
        int index=BitConverter.ToInt32(zip,zip.Length-6),shift=type.Length-packed;
        if(start!=38 || BitConverter.ToUInt16(zip,28)!=0 || BitConverter.ToUInt16(zip,8)!=8 ||
            packed<=0 || packed>128 || index<start+packed || BitConverter.ToUInt32(zip,index)!=0x02014b50 ||
            BitConverter.ToUInt32(zip,zip.Length-22)!=0x06054b50 || BitConverter.ToUInt16(zip,zip.Length-2)!=0)
            throw new InvalidDataException("Сбой упаковки ODT.");
        var copy=new byte[zip.Length+shift];
        Buffer.BlockCopy(zip,0,copy,0,start);
        Buffer.BlockCopy(type,0,copy,start,type.Length);
        Buffer.BlockCopy(zip,start+packed,copy,start+type.Length,zip.Length-start-packed);
        copy[8]=copy[9]=0;
        Action<int,int> put=(at,value)=>Buffer.BlockCopy(BitConverter.GetBytes(value),0,copy,at,4);
        put(18,type.Length);
        index+=shift;
        put(copy.Length-6,index);
        copy[index+10]=copy[index+11]=0;
        put(index+20,type.Length);
        for(int i=0;i<3;i++)
        {
            if(BitConverter.ToUInt32(copy,index)!=0x02014b50) throw new InvalidDataException("Сбой упаковки ODT.");
            if(i!=0) put(index+42,BitConverter.ToInt32(copy,index+42)+shift);
            index+=46+BitConverter.ToUInt16(copy,index+28)+BitConverter.ToUInt16(copy,index+30)+BitConverter.ToUInt16(copy,index+32);
        }
        File.WriteAllBytes(path,copy);
    }
}
