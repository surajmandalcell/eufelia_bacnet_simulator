using System.IO.Compression;
using System.Text;
using System.Xml;

namespace Eufelia.FieldNode.Offline;

// Only the first worksheet is a history. Never resolve external links or evaluate formulas.
internal static class HistoryWorkbook
{
    public static IEnumerable<string[]> Rows(Stream file, Action<bool> setEpoch, Action<int> setRow)
    {
        using var archive = new ZipArchive(file, ZipArchiveMode.Read);
        XmlReader Open(string name, long max = 16L << 20)
        {
            var entry = archive.GetEntry(name) ?? throw new InvalidDataException($"Workbook lacks {name}.");
            if (entry.Length > max) throw new InvalidDataException($"{name} exceeds {max} bytes.");
            return XmlReader.Create(entry.Open(), new XmlReaderSettings
            {
                CloseInput = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                MaxCharactersInDocument = max
            });
        }

        string sheet = "xl/worksheets/sheet1.xml";
        if (archive.GetEntry("xl/workbook.xml") != null)
        {
            using var book = Open("xl/workbook.xml");
            string? id = null;
            while (book.Read())
            {
                if (book.NodeType != XmlNodeType.Element) continue;
                if (book.LocalName == "workbookPr") setEpoch(book.GetAttribute("date1904") is "1" or "true");
                if (book.LocalName == "sheet")
                {
                    while (book.MoveToNextAttribute())
                        if (book.LocalName == "id") { id = book.Value; break; }
                    break;
                }
            }
            if (id != null)
            {
                using var relations = Open("xl/_rels/workbook.xml.rels");
                string? path = null;
                while (relations.Read())
                    if (relations.LocalName == "Relationship" && relations.GetAttribute("Id") == id &&
                        relations.GetAttribute("Target") is string target)
                    {
                        path = target.StartsWith('/') ? target[1..] : "xl/" + target;
                        break;
                    }
                sheet = path ?? throw new InvalidDataException("Missing first worksheet relationship.");
            }
        }

        var strings = new List<string>();
        if (archive.GetEntry("xl/sharedStrings.xml") != null)
        {
            using var shared = Open("xl/sharedStrings.xml", 64L << 20);
            while (shared.Read())
                if (shared.NodeType == XmlNodeType.Element && shared.LocalName == "si")
                {
                    if (strings.Count >= 500_000) throw new InvalidDataException("Over 500,000 Excel shared strings.");
                    strings.Add(Content(shared));
                }
        }

        using var xml = Open(sheet, 1L << 30);
        int number = 0;
        while (xml.Read())
        {
            if (xml.NodeType != XmlNodeType.Element || xml.LocalName != "row") continue;
            number = int.TryParse(xml.GetAttribute("r"), out int r) && r is > 0 and <= 1048576 ? r : number + 1;
            setRow(number);
            using var row = xml.ReadSubtree();
            var cells = new List<string>();
            int characters = 0;
            while (row.Read())
            {
                if (row.NodeType != XmlNodeType.Element || row.LocalName != "c") continue;
                int column = 0;
                if (row.GetAttribute("r") is string reference)
                    foreach (var c in reference)
                    {
                        if (c is < 'A' or > 'Z') break;
                        column = column * 26 + c - 'A' + 1;
                        if (column > 16384) throw new InvalidDataException("Excel column past XFD.");
                    }
                if (column == 0) column = cells.Count + 1;
                if (column <= cells.Count || column > 16384) throw new InvalidDataException("Invalid Excel cell order.");
                while (cells.Count < column - 1) cells.Add("");
                var type = row.GetAttribute("t");
                string data = Content(row);
                if (type == "s")
                {
                    if (!int.TryParse(data, out int index) || index < 0 || index >= strings.Count)
                        throw new InvalidDataException("Invalid Excel shared string reference.");
                    data = strings[index];
                }
                if (type == "b") data = data switch { "0" => "false", "1" => "true", _ => data };
                if ((characters += data.Length) > 4_194_304) throw new InvalidDataException("Excel row too large.");
                cells.Add(data);
            }
            if (cells.Any(c => c.Length > 0)) yield return cells.ToArray();
        }
    }

    static string Content(XmlReader parent)
    {
        using var cell = parent.ReadSubtree();
        var result = new StringBuilder();
        while (cell.Read())
        {
            if (cell.NodeType != XmlNodeType.Element || cell.LocalName is not ("t" or "v")) continue;
            using var value = cell.ReadSubtree();
            while (value.Read())
            {
                if (value.NodeType is not (XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace))
                    continue;
                var buffer = System.Buffers.ArrayPool<char>.Shared.Rent(4096);
                try
                {
                    int n;
                    while ((n = value.ReadValueChunk(buffer, 0, buffer.Length)) > 0)
                    {
                        if (result.Length + n > 65536) throw new InvalidDataException("Excel cell exceeds 64 Ki characters.");
                        result.Append(buffer, 0, n);
                    }
                }
                finally { System.Buffers.ArrayPool<char>.Shared.Return(buffer); }
            }
        }
        return result.ToString().Trim();
    }
}
