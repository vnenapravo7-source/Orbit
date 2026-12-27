using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Globalization;
using System.Collections.Generic;

// Structured OOXML interchange without installing or starting Office.
// Never open linked files, recalculate formulas or load embedded objects.
static partial class Documents
{
    const string OfficeRel="http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    const string PackageRel="http://schemas.openxmlformats.org/package/2006/relationships";
    const string Spreadsheet="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    const string Presentation="http://schemas.openxmlformats.org/presentationml/2006/main";
    const string Drawing="http://schemas.openxmlformats.org/drawingml/2006/main";

    sealed class OfficeReader
    {
        readonly ZipArchive archive;
        readonly Action check;
        int reads;
        long remaining=48L*1024*1024;
        internal OfficeReader(ZipArchive zip,Action cancel)
        {
            archive=zip;check=cancel;
        }
        XmlReader Open(string path)
        {
            if(check!=null)check();
            var entry=archive.GetEntry(path);
            if(entry==null || entry.Length>16L*1024*1024 || entry.Length>remaining)
                throw new InvalidDataException("Слишком большой или повреждённый раздел Office.");
            remaining-=entry.Length;
            return XmlReader.Create(entry.Open(),new XmlReaderSettings{
                DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,
                MaxCharactersInDocument=16*1024*1024,CloseInput=true});
        }
        bool Next(XmlReader xml)
        {
            if((++reads&255)==0 && check!=null)check();
            if(!xml.Read())return false;
            if(xml.Depth>128 || xml.AttributeCount>256)
                throw new InvalidDataException("Слишком сложная структура Office.");
            return true;
        }
        // Only accept local worksheet and slide parts inside this same ZIP.
        // Match explicitly by relationship ID so hidden sheets, slide notes
        // and orphaned XML files are never substituted for visible content.
        internal List<string> Parts(bool workbook)
        {
            string root=workbook?"xl/":"ppt/";
            string manifest=workbook?"workbook.xml":"presentation.xml";
            string prefix=workbook?"worksheets/":"slides/";
            string type=OfficeRel+(workbook?"/worksheet":"/slide");
            var entries=new Dictionary<string,string>(StringComparer.Ordinal);
            using(var xml=Open(root+"_rels/"+manifest+".rels"))while(Next(xml))
            {
                if(xml.NodeType!=XmlNodeType.Element || xml.LocalName!="Relationship" || xml.NamespaceURI!=PackageRel ||
                    xml.GetAttribute("Type")!=type || xml.GetAttribute("TargetMode")=="External")continue;
                string id=xml.GetAttribute("Id"),target=xml.GetAttribute("Target");
                if(String.IsNullOrEmpty(id) || String.IsNullOrEmpty(target))continue;
                if(target.StartsWith("/"+root,StringComparison.Ordinal))target=target.Substring(root.Length+1);
                if(!target.StartsWith(prefix,StringComparison.Ordinal) || !target.EndsWith(".xml",StringComparison.Ordinal) ||
                    target.IndexOf('/',prefix.Length)>=0 || target.IndexOf('\\')>=0 || target.Contains("..") ||
                    target.IndexOf(':')>=0 || target.Length>256)continue;
                if(entries.Count>=1024 || entries.ContainsKey(id))throw new InvalidDataException("Некорректный список страниц Office.");
                entries.Add(id,root+target);
            }
            var ordered=new List<string>();
            using(var xml=Open(root+manifest))while(Next(xml))
            {
                if(xml.NodeType!=XmlNodeType.Element || xml.NamespaceURI!=(workbook?Spreadsheet:Presentation) ||
                    xml.LocalName!=(workbook?"sheet":"sldId"))continue;
                if(workbook && (xml.GetAttribute("state")??"visible")!="visible")continue;
                string path;
                if(!entries.TryGetValue(xml.GetAttribute("id",OfficeRel)??"",out path))
                    throw new InvalidDataException("Нужная страница Office недоступна.");
                ordered.Add(path);
                if(workbook)break;
                if(ordered.Count>256)throw new InvalidDataException("В презентации больше 256 слайдов.");
            }
            if(ordered.Count==0)throw new InvalidDataException("В документе нет видимых страниц.");
            return ordered;
        }
        static bool Characters(XmlReader xml)
        {
            return xml.NodeType==XmlNodeType.Text || xml.NodeType==XmlNodeType.CDATA ||
                xml.NodeType==XmlNodeType.Whitespace || xml.NodeType==XmlNodeType.SignificantWhitespace;
        }
        internal string Slides(List<string> paths)
        {
            var output=new StringBuilder();
            foreach(string path in paths)
            {
                bool started=false,text=false;
                using(var xml=Open(path))while(Next(xml))
                {
                    if(xml.NodeType==XmlNodeType.Element && xml.NamespaceURI==Presentation && xml.LocalName=="sld")
                    {
                        string show=xml.GetAttribute("show");
                        if(show=="0" || show=="false")break;
                    }
                    if(xml.NamespaceURI==Drawing && xml.NodeType==XmlNodeType.Element)
                    {
                        if(xml.LocalName=="p")
                        {
                            if(started)output.Append('\n');
                            else if(output.Length>0)output.Append("\n\n");
                            started=true;
                        }
                        if(xml.LocalName=="t")text=!xml.IsEmptyElement;
                        if(xml.LocalName=="br")output.Append('\n');
                        if(xml.LocalName=="tab")output.Append('\t');
                    }
                    if(xml.NodeType==XmlNodeType.EndElement && xml.LocalName=="t")text=false;
                    if(text && Characters(xml))output.Append(xml.Value);
                    Check(output);
                }
            }
            return output.ToString();
        }
        string Value(XmlReader root,bool shared)
        {
            var result=new StringBuilder();
            string type=shared?"inlineStr":root.GetAttribute("t")??"n";
            string tag=type=="inlineStr"?"t":"v";
            bool text=false,phonetic=false;
            using(var xml=root.ReadSubtree())while(Next(xml))
            {
                if(xml.NamespaceURI==Spreadsheet)
                {
                    if(xml.LocalName=="rPh")phonetic=xml.NodeType==XmlNodeType.Element && !xml.IsEmptyElement;
                    if(xml.LocalName==tag)text=xml.NodeType==XmlNodeType.Element && !xml.IsEmptyElement;
                }
                if(text && !phonetic && Characters(xml))result.Append(xml.Value);
                if(result.Length>32767)throw new InvalidDataException("В ячейке больше 32 767 знаков.");
            }
            string value=result.ToString();
            return type=="b"?(value=="1"?"TRUE":"FALSE"):value;
        }
        List<string> Strings()
        {
            var values=new List<string>();
            int length=0;
            if(archive.GetEntry("xl/sharedStrings.xml")==null)return values;
            using(var xml=Open("xl/sharedStrings.xml"))while(Next(xml))
            {
                if(xml.NodeType!=XmlNodeType.Element || xml.NamespaceURI!=Spreadsheet || xml.LocalName!="si")continue;
                string text=Value(xml,true);
                length+=text.Length;
                if(values.Count>=250000 || length>MaxChars)throw new InvalidDataException("Слишком большой словарь Excel.");
                values.Add(text);
            }
            return values;
        }
        static int Column(string cell,int previous)
        {
            if(String.IsNullOrEmpty(cell))return previous+1;
            int column=0;
            foreach(char c in cell)
            {
                if(c<'A' || c>'Z')break;
                column=column*26+c-'A'+1;
                if(column>16384)break;
            }
            return column;
        }
        internal string Table(string path)
        {
            var strings=Strings();
            var output=new StringBuilder();
            int row=0,column=0,cells=0;
            bool inside=false;
            using(var xml=Open(path))while(Next(xml))
            {
                if(xml.NamespaceURI!=Spreadsheet)continue;
                if(xml.LocalName=="row")
                {
                    inside=xml.NodeType==XmlNodeType.Element && !xml.IsEmptyElement;
                    if(xml.NodeType!=XmlNodeType.Element)continue;
                    int number=row+1;
                    string r=xml.GetAttribute("r");
                    if((r!=null && !int.TryParse(r,NumberStyles.None,CultureInfo.InvariantCulture,out number)) ||
                       number<=row || number>1048576)throw new InvalidDataException("Неверный номер строки Excel.");
                    output.Append('\n',number-Math.Max(row,1));
                    row=number;column=0;
                }
                if(inside && xml.NodeType==XmlNodeType.Element && xml.LocalName=="c")
                {
                    int number=Column(xml.GetAttribute("r"),column);
                    if(number<=column || number>16384 || ++cells>250000)
                        throw new InvalidDataException("Некорректный или слишком большой лист Excel.");
                    output.Append('\t',number-Math.Max(column,1));
                    column=number;
                    bool reference=xml.GetAttribute("t")=="s";
                    string value=Value(xml,false);
                    if(reference)
                    {
                        int index;
                        if(!int.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out index) || index>=strings.Count)
                            throw new InvalidDataException("Недоступное значение ячейки Excel.");
                        value=strings[index];
                    }
                    output.Append(QuotedCell(value,'\t'));
                }
                Check(output);
            }
            return output.ToString();
        }
    }
    static string ReadOffice(FileInfo source,string format,Action check)
    {
        using(var file=source.OpenRead())
        using(var zip=new ZipArchive(file,ZipArchiveMode.Read))
        {
            var reader=new OfficeReader(zip,check);
            bool workbook=format=="XLSX";
            var paths=reader.Parts(workbook);
            return workbook?reader.Table(paths[0]):reader.Slides(paths);
        }
    }
}
