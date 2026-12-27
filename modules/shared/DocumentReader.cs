using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Collections.Generic;
using System.Globalization;

// Text and table conversion only. No Office, browser, macros, active fields
// or external resources are opened during conversion.
static partial class Documents
{
    const string Word="http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    const string Text="urn:oasis:names:tc:opendocument:xmlns:text:1.0";
    const string Office="urn:oasis:names:tc:opendocument:xmlns:office:1.0";
    const string Mime="application/vnd.oasis.opendocument.text";
    const int MaxChars=4194304;
    static readonly Encoding Utf8=new UTF8Encoding(false,true);

    internal static string Read(FileInfo source,string format,Action check=null)
    {
        if(format=="XLSX" || format=="PPTX")return ReadOffice(source,format,check);
        if(format=="DOCX" || format=="ODT") return ReadPackage(source,format);
        if(format=="RTF") return ReadRtf(File.ReadAllBytes(source.FullName));
        string plain;
        try { plain=File.ReadAllText(source.FullName,Utf8); }
        catch(DecoderFallbackException)
        {
            plain=File.ReadAllText(source.FullName,Encoding.GetEncoding(1251));
        }
        if(format=="HTML") plain=FromHtml(plain);
        if(plain.IndexOf('\0')>=0) throw new InvalidDataException("В документе обнаружены двоичные данные.");
        return Normalize(plain);
    }
    static string Normalize(string value) { return value.Replace("\r\n","\n").Replace('\r','\n'); }
    static void Check(StringBuilder text)
    {
        if(text.Length>MaxChars) throw new InvalidDataException("Текст документа больше 4 млн знаков.");
    }
    static string ReadPackage(FileInfo source,string format)
    {
        bool docx=format=="DOCX";
        using(var file=source.OpenRead())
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

    static string QuotedCell(string value,char separator)
    {
        if(value.IndexOf(separator)<0 && value.IndexOf('"')<0 && value.IndexOf('\n')<0)return value;
        return "\""+value.Replace("\"","\"\"")+"\"";
    }
}
