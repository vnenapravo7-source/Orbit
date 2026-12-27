using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Globalization;
using System.Collections.Generic;

static partial class Documents
{
    static string CellName(int row,int column)
    {
        string letters="";
        while(column>0)
        {
            column--;
            letters=(char)('A'+column%26)+letters;
            column/=26;
        }
        return letters+row.ToString(CultureInfo.InvariantCulture);
    }
    static void WriteWorkbook(string path,string content,bool tabs,Action check)
    {
        using(var file=File.Open(path,FileMode.CreateNew,FileAccess.Write))
        using(var zip=new ZipArchive(file,ZipArchiveMode.Create))
        {
            Entry(zip,"[Content_Types].xml","<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">"+
                "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>"+
                "<Default Extension=\"xml\" ContentType=\"application/xml\"/>"+
                "<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>"+
                "<Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/></Types>");
            Entry(zip,"_rels/.rels","<Relationships xmlns=\""+PackageRel+"\"><Relationship Id=\"rId1\" Type=\""+OfficeRel+
                "/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
            Entry(zip,"xl/workbook.xml","<workbook xmlns=\""+Spreadsheet+"\" xmlns:r=\""+OfficeRel+
                "\"><sheets><sheet name=\"Данные\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
            Entry(zip,"xl/_rels/workbook.xml.rels","<Relationships xmlns=\""+PackageRel+"\"><Relationship Id=\"rId1\" Type=\""+
                OfficeRel+"/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>");
            var sheet=zip.CreateEntry("xl/worksheets/sheet1.xml");
            using(var xml=XmlWriter.Create(sheet.Open(),new XmlWriterSettings{Encoding=Utf8,CloseOutput=true}))
            {
                xml.WriteStartElement("worksheet",Spreadsheet);
                xml.WriteStartElement("sheetData",Spreadsheet);
                int row=1,column=0,cells=0;
                Fields(content,tabs,delegate(string value,char end){
                    if((cells&255)==0)check();
                    if(++cells>250000 || ++column>16384 || row>1048576 || value.Length>32767)
                        throw new InvalidDataException("Превышен размер таблицы Excel.");
                    if(column==1)
                    {
                        xml.WriteStartElement("row",Spreadsheet);
                        xml.WriteAttributeString("r",row.ToString(CultureInfo.InvariantCulture));
                    }
                    // Store every field as literal text, including leading zeroes,
                    // dates and values beginning with a formula character.
                    xml.WriteStartElement("c",Spreadsheet);
                    xml.WriteAttributeString("r",CellName(row,column));
                    xml.WriteAttributeString("t","inlineStr");
                    xml.WriteStartElement("is",Spreadsheet);
                    xml.WriteStartElement("t",Spreadsheet);
                    xml.WriteAttributeString("xml","space",null,"preserve");
                    xml.WriteString(value);
                    xml.WriteEndElement();xml.WriteEndElement();xml.WriteEndElement();
                    if(end=='\n' || end=='\0')
                    {
                        xml.WriteEndElement();row++;column=0;
                    }
                });
                xml.WriteEndElement();xml.WriteEndElement();
            }
        }
        CheckXmlSize(path,"xl/worksheets/sheet1.xml");
    }

    // Length is unavailable on an entry that has been opened for writing.
    // Inspect the completed package before committing any output file.
    static void CheckXmlSize(string path,string entry)
    {
        using(var file=File.OpenRead(path))
        using(var zip=new ZipArchive(file,ZipArchiveMode.Read))
            if(zip.GetEntry(entry).Length>16L*1024*1024)
                throw new InvalidDataException("Раздел документа больше 16 МиБ.");
    }
}
