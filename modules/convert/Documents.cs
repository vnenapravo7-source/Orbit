using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Collections.Generic;
using System.Globalization;

// Plain-text interchange only. No Office, browser, macros, active fields,
// document relationships or external resources are opened during conversion.
static class Documents
{
    const string Word="http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    const string Text="urn:oasis:names:tc:opendocument:xmlns:text:1.0";
    const string Office="urn:oasis:names:tc:opendocument:xmlns:office:1.0";
    const string Mime="application/vnd.oasis.opendocument.text";
    const int MaxChars=4194304;
    static readonly Encoding Utf8=new UTF8Encoding(false,true);

    internal static string Read(ConvertSource item)
    {
        if(item.Format=="DOCX" || item.Format=="ODT") return ReadPackage(item);
        if(item.Format=="RTF") return ReadRtf(File.ReadAllBytes(item.File.FullName));
        string plain;
        try { plain=File.ReadAllText(item.File.FullName,Utf8); }
        catch(DecoderFallbackException)
        {
            plain=File.ReadAllText(item.File.FullName,Encoding.GetEncoding(1251));
        }
        if(item.Format=="HTML") plain=FromHtml(plain);
        if(plain.IndexOf('\0')>=0) throw new InvalidDataException("В документе обнаружены двоичные данные.");
        return Normalize(plain);
    }
    static string Normalize(string value) { return value.Replace("\r\n","\n").Replace('\r','\n'); }
    static void Check(StringBuilder text)
    {
        if(text.Length>MaxChars) throw new InvalidDataException("Текст документа больше 4 млн знаков.");
    }
    static string ReadPackage(ConvertSource item)
    {
        bool docx=item.Format=="DOCX";
        using(var file=item.File.OpenRead())
        using(var zip=new ZipArchive(file,ZipArchiveMode.Read))
        {
            var entry=zip.GetEntry(docx?"word/document.xml":"content.xml");
            if(entry==null || entry.Length>16*1024*1024) throw new InvalidDataException("Документ слишком большой или повреждён.");
            var settings=new XmlReaderSettings { DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,
                MaxCharactersInDocument=16*1024*1024,CloseInput=true };
            var output=new StringBuilder();
            bool text=false,paragraph=false;
            using(var xml=XmlReader.Create(entry.Open(),settings)) while(xml.Read())
            {
                if(xml.Depth>256) throw new InvalidDataException("Документ слишком сложный.");
                bool match=xml.NamespaceURI==(docx?Word:Text);
                string name=xml.LocalName;
                if(xml.NodeType==XmlNodeType.Element && match)
                {
                    if(name=="p" || (!docx && name=="h"))
                    {
                        if(paragraph) output.Append('\n');
                        paragraph=true;
                        if(!docx) text=!xml.IsEmptyElement;
                    }
                    if(docx && name=="t") text=!xml.IsEmptyElement;
                    if(name=="tab") output.Append('\t');
                    if(name=="br" || name=="cr" || name=="line-break") output.Append('\n');
                    if(!docx && name=="s")
                    {
                        int count;
                        if(!int.TryParse(xml.GetAttribute("c",Text),out count)) count=1;
                        if(count<1 || count>MaxChars-output.Length) throw new InvalidDataException("Некорректная длина пробела.");
                        output.Append(' ',count);
                    }
                }
                else if(xml.NodeType==XmlNodeType.EndElement && match &&
                    (docx ? name=="t" : name=="p" || name=="h")) text=false;
                else if(text && (xml.NodeType==XmlNodeType.Text || xml.NodeType==XmlNodeType.SignificantWhitespace ||
                    xml.NodeType==XmlNodeType.Whitespace || xml.NodeType==XmlNodeType.CDATA)) output.Append(xml.Value);
                Check(output);
            }
            return Normalize(output.ToString());
        }
    }

    static string FromHtml(string source)
    {
        // Treat markup as text, never load it in an HTML control.
        var flags=RegexOptions.IgnoreCase|RegexOptions.Singleline|RegexOptions.CultureInvariant;
        TimeSpan limit=TimeSpan.FromSeconds(1);
        string body=Regex.Replace(source,@"<!--.*?-->|<(script|style|head)\b[^>]*>.*?</\1\s*>","",flags,limit);
        body=Regex.Replace(body,@"<(?:br\b[^>]*|/(?:p|tr|li|div|h[1-6]))\s*>","\n",flags,limit);
        return WebUtility.HtmlDecode(Regex.Replace(body,"<[^>]*>","",flags,limit));
    }
    struct RtfContext { internal bool Skip; internal int Fallback; internal Encoding CodePage; }
    static readonly HashSet<string> IgnoreRtf=new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        "fonttbl","colortbl","stylesheet","info","pict","object","header","footer","filetbl","fldinst",
        "listtable","listoverridetable","themedata","datastore","xmlnstbl","generator","shp","nonshppict"
    };
    static string ReadRtf(byte[] data)
    {
        // Parse the text destinations and Unicode fallback count, never let
        // RichEdit instantiate embedded OLE objects or resolve fields.
        var stack=new Stack<RtfContext>();
        var context=new RtfContext { Fallback=1,CodePage=Encoding.GetEncoding(1252) };
        string body=Encoding.GetEncoding(28591).GetString(data);
        var text=new StringBuilder();
        int skip=0;
        for(int p=0;p<body.Length;)
        {
            char c=body[p++];
            if(c=='{')
            {
                if(stack.Count>256) throw new InvalidDataException("RTF слишком сложный.");
                stack.Push(context);
                continue;
            }
            if(c=='}')
            {
                if(stack.Count==0) throw new InvalidDataException("Ошибка структуры RTF.");
                context=stack.Pop();
                continue;
            }
            if(c=='\r' || c=='\n') continue;
            if(c=='\\' && p<body.Length)
            {
                c=body[p++];
                if(c=='*') { context.Skip=true; continue; }
                if(c=='\'' && p+2<=body.Length)
                {
                    byte value;
                    if(!byte.TryParse(body.Substring(p,2),NumberStyles.HexNumber,CultureInfo.InvariantCulture,out value))
                        throw new InvalidDataException("Неверный код RTF.");
                    p+=2;
                    c=context.CodePage.GetChars(new[]{value})[0];
                }
                else if(c=='~') c='\u00a0';
                else if(char.IsLetter(c))
                {
                    int start=p-1;
                    while(p<body.Length && char.IsLetter(body[p]))p++;
                    string control=body.Substring(start,p-start);
                    start=p;
                    if(p<body.Length && body[p]=='-')p++;
                    while(p<body.Length && char.IsDigit(body[p]))p++;
                    int number;
                    if(!int.TryParse(body.Substring(start,p-start),out number)) number=0;
                    if(p<body.Length && body[p]==' ') p++;
                    if(control=="bin")
                    {
                        if(number<0 || number>body.Length-p) throw new InvalidDataException("Некорректные данные RTF.");
                        p+=number;
                    }
                    else if(IgnoreRtf.Contains(control)) context.Skip=true;
                    else if(!context.Skip)
                    {
                        switch(control)
                        {
                            case "ansicpg":
                                if(number>=1250 && number<=1258) context.CodePage=Encoding.GetEncoding(number);
                                break;
                            case "uc": context.Fallback=Math.Max(0,Math.Min(256,number)); break;
                            case "u": text.Append((char)(number&65535)); skip=context.Fallback; break;
                            case "line": case "par": text.Append('\n'); break;
                            case "tab": text.Append('\t'); break;
                            case "emdash": text.Append('—'); break;
                            case "endash": text.Append('–'); break;
                            case "bullet": text.Append('•'); break;
                        }
                    }
                    continue;
                }
            }
            else if(c>127) c=context.CodePage.GetChars(data,p-1,1)[0];
            if(context.Skip) continue;
            if(skip>0) { skip--; continue; }
            text.Append(c);
        }
        if(stack.Count!=0) throw new InvalidDataException("Обрезан файл RTF.");
        Check(text);
        return text.ToString();
    }

    internal static void Write(ConvertSource item,string path,string ext,Action check)
    {
        string plain=Read(item);
        check();
        if(ext=="DOCX" || ext=="ODT") { WritePackage(path,plain,ext=="DOCX",check); return; }
        using(var file=File.Open(path,FileMode.CreateNew,FileAccess.Write))
        {
            if(ext=="PDF") { PdfPages.Text(file,plain,check); return; }
            using(var writer=new StreamWriter(file,Utf8))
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
                    case "CSV": case "TSV": Delimited(writer,plain,ext=="CSV"); break;
                    default: writer.Write(plain); break;
                }
            }
        }
    }
    static void Delimited(TextWriter writer,string plain,bool csv)
    {
        char target=csv?',':'\t';
        char source=csv?'\t':',';
        if(!csv)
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
            if(c=='"')
            {
                if(quoted && i+1<plain.Length && plain[i+1]=='"') { field.Append(c); i++; }
                else quoted=!quoted;
            }
            else if(!quoted && (c==source || c=='\n' || c==0))
            {
                string value=field.ToString();
                if(value.IndexOfAny(new[]{target,'"','\n'})>=0) writer.Write("\""+value.Replace("\"","\"\"")+"\"");
                else writer.Write(value);
                if(c!=0) writer.Write(c==source?target:c);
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
