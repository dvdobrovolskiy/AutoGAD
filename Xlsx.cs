// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2026 Dmitriy Dobrovolskiy dima@dobrovolskiy.com

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace AutoGAD
{
    /// <summary>
    /// Minimal .xlsx writer and reader (Office Open XML) so the plugin ships no extra assemblies.
    /// Writer: one sheet, inline strings. Styles: 0 plain, 1 header (bold, centred, wrapped, border),
    /// 2 bold row (border), 3 text cell (wrapped, border), 4 number cell (centred, border).
    /// Reader: every sheet as a grid of display strings (shared/inline strings, numbers, booleans, dates).
    /// </summary>
    public static class Xlsx
    {
        /// <param name="grid">Rows of cells: double = number, null = empty, anything else = text.</param>
        /// <param name="colWidths">Column widths in characters; null = fitted to the content.</param>
        /// <param name="boldRows">0-based rows rendered bold (group headings, totals).</param>
        /// <param name="header">Row 0 is a header: bold, centred, frozen.</param>
        public static void Write(string path, string sheetName, List<List<object>> grid, List<double> colWidths,
                                 ICollection<int> boldRows, string title, bool header = true)
        {
            if (colWidths == null || colWidths.Count == 0) colWidths = FitWidths(grid);
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                Add(zip, "[Content_Types].xml",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                    "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                    "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                    "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                    "<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>" +
                    "<Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>" +
                    "<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>" +
                    "<Override PartName=\"/docProps/app.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.extended-properties+xml\"/>" +
                    "<Override PartName=\"/docProps/core.xml\" ContentType=\"application/vnd.openxmlformats-package.core-properties+xml\"/>" +
                    "</Types>");

                Add(zip, "_rels/.rels",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                    "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                    "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>" +
                    "<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties\" Target=\"docProps/core.xml\"/>" +
                    "<Relationship Id=\"rId3\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/extended-properties\" Target=\"docProps/app.xml\"/>" +
                    "</Relationships>");

                Add(zip, "docProps/app.xml",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                    "<Properties xmlns=\"http://schemas.openxmlformats.org/officeDocument/2006/extended-properties\">" +
                    "<Application>AutoGAD</Application></Properties>");

                string now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
                Add(zip, "docProps/core.xml",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                    "<cp:coreProperties xmlns:cp=\"http://schemas.openxmlformats.org/package/2006/metadata/core-properties\" " +
                    "xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:dcterms=\"http://purl.org/dc/terms/\" " +
                    "xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">" +
                    "<dc:title>" + Esc(title ?? "") + "</dc:title><dc:creator>AutoGAD</dc:creator>" +
                    "<dcterms:created xsi:type=\"dcterms:W3CDTF\">" + now + "</dcterms:created>" +
                    "<dcterms:modified xsi:type=\"dcterms:W3CDTF\">" + now + "</dcterms:modified>" +
                    "</cp:coreProperties>");

                Add(zip, "xl/workbook.xml",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                    "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" " +
                    "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">" +
                    "<sheets><sheet name=\"" + Esc(SheetName(sheetName)) + "\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");

                Add(zip, "xl/_rels/workbook.xml.rels",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                    "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                    "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/>" +
                    "<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>" +
                    "</Relationships>");

                Add(zip, "xl/styles.xml",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                    "<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" +
                    "<fonts count=\"2\"><font><sz val=\"10\"/><name val=\"Arial\"/></font><font><b/><sz val=\"10\"/><name val=\"Arial\"/></font></fonts>" +
                    "<fills count=\"2\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill></fills>" +
                    "<borders count=\"2\"><border><left/><right/><top/><bottom/><diagonal/></border>" +
                    "<border><left style=\"thin\"/><right style=\"thin\"/><top style=\"thin\"/><bottom style=\"thin\"/><diagonal/></border></borders>" +
                    "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>" +
                    "<cellXfs count=\"5\">" +
                    "<xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/>" +
                    "<xf numFmtId=\"0\" fontId=\"1\" fillId=\"0\" borderId=\"1\" xfId=\"0\" applyFont=\"1\" applyBorder=\"1\" applyAlignment=\"1\"><alignment horizontal=\"center\" vertical=\"center\" wrapText=\"1\"/></xf>" +
                    "<xf numFmtId=\"0\" fontId=\"1\" fillId=\"0\" borderId=\"1\" xfId=\"0\" applyFont=\"1\" applyBorder=\"1\" applyAlignment=\"1\"><alignment vertical=\"center\"/></xf>" +
                    "<xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"1\" xfId=\"0\" applyBorder=\"1\" applyAlignment=\"1\"><alignment vertical=\"center\" wrapText=\"1\"/></xf>" +
                    "<xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"1\" xfId=\"0\" applyBorder=\"1\" applyAlignment=\"1\"><alignment horizontal=\"center\" vertical=\"center\"/></xf>" +
                    "</cellXfs>" +
                    "<cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles>" +
                    "</styleSheet>");

                Add(zip, "xl/worksheets/sheet1.xml", Sheet(grid, colWidths, boldRows, header));
            }
        }

        private static List<double> FitWidths(List<List<object>> grid)
        {
            var w = new List<double>();
            foreach (var row in grid)
                for (int c = 0; c < row.Count; c++)
                {
                    while (w.Count <= c) w.Add(6);
                    int longest = 0;
                    foreach (string line in (row[c]?.ToString() ?? "").Split('\n')) longest = Math.Max(longest, line.Length);
                    w[c] = Math.Max(w[c], Math.Min(60, longest * 1.15 + 2));
                }
            return w;
        }

        private static string Sheet(List<List<object>> grid, List<double> widths, ICollection<int> boldRows, bool header)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            sb.Append("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">");
            if (header)
                sb.Append("<sheetViews><sheetView workbookViewId=\"0\"><pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/></sheetView></sheetViews>");
            if (widths != null && widths.Count > 0)
            {
                sb.Append("<cols>");
                for (int i = 0; i < widths.Count; i++)
                    sb.Append("<col min=\"").Append(i + 1).Append("\" max=\"").Append(i + 1)
                      .Append("\" width=\"").Append(widths[i].ToString("0.##", inv)).Append("\" customWidth=\"1\"/>");
                sb.Append("</cols>");
            }
            sb.Append("<sheetData>");
            var bold = new HashSet<int>(boldRows ?? new List<int>());
            for (int r = 0; r < grid.Count; r++)
            {
                var row = grid[r];
                sb.Append("<row r=\"").Append(r + 1).Append('"');
                if (r == 0 && header) sb.Append(" ht=\"36\" customHeight=\"1\"");
                sb.Append('>');
                for (int c = 0; c < row.Count; c++)
                {
                    string ref_ = Col(c) + (r + 1);
                    object v = row[c];
                    int style = r == 0 && header ? 1 : bold.Contains(r) ? 2 : v is double ? 4 : 3;
                    if (v == null) { sb.Append("<c r=\"").Append(ref_).Append("\" s=\"").Append(style).Append("\"/>"); continue; }
                    if (v is double d)
                        sb.Append("<c r=\"").Append(ref_).Append("\" s=\"").Append(style).Append("\"><v>").Append(d.ToString("R", inv)).Append("</v></c>");
                    else
                        sb.Append("<c r=\"").Append(ref_).Append("\" s=\"").Append(style).Append("\" t=\"inlineStr\"><is><t xml:space=\"preserve\">")
                          .Append(Esc(v.ToString())).Append("</t></is></c>");
                }
                sb.Append("</row>");
            }
            sb.Append("</sheetData>");
            sb.Append("<pageMargins left=\"0.4\" right=\"0.4\" top=\"0.5\" bottom=\"0.5\" header=\"0.3\" footer=\"0.3\"/>");
            sb.Append("<pageSetup orientation=\"landscape\" fitToWidth=\"1\" fitToHeight=\"0\"/>");
            sb.Append("</worksheet>");
            return sb.ToString();
        }

        // ------------------------------------------------------------------ reader

        public class SheetData
        {
            public string Name;
            public List<List<string>> Rows = new List<List<string>>();   // Rows[r][c], ragged; row index = Excel row - 1
            public int Columns;
        }

        private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private static readonly XNamespace PkgRel = "http://schemas.openxmlformats.org/package/2006/relationships";

        /// <summary>Read every worksheet of an .xlsx / .xlsm as display strings.</summary>
        public static List<SheetData> Read(byte[] file)
        {
            var result = new List<SheetData>();
            using (var ms = new MemoryStream(file))
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Read))
            {
                var workbook = Load(zip, "xl/workbook.xml") ?? throw new InvalidDataException("not an Excel workbook (xl/workbook.xml is missing)");
                var rels = new Dictionary<string, string>();
                var relDoc = Load(zip, "xl/_rels/workbook.xml.rels");
                if (relDoc != null)
                    foreach (var r in relDoc.Root.Elements(PkgRel + "Relationship"))
                        rels[(string)r.Attribute("Id") ?? ""] = (string)r.Attribute("Target") ?? "";

                var shared = new List<string>();
                var sst = Load(zip, "xl/sharedStrings.xml");
                if (sst != null) foreach (var si in sst.Root.Elements(Main + "si")) shared.Add(RichText(si));

                var dateStyles = DateStyles(Load(zip, "xl/styles.xml"));
                bool date1904 = (string)workbook.Root.Element(Main + "workbookPr")?.Attribute("date1904") == "1";

                foreach (var sh in workbook.Root.Element(Main + "sheets")?.Elements(Main + "sheet") ?? Enumerable.Empty<XElement>())
                {
                    if (!rels.TryGetValue((string)sh.Attribute(Rel + "id") ?? "", out string target)) continue;
                    target = target.StartsWith("/", StringComparison.Ordinal) ? target.TrimStart('/') : "xl/" + target;
                    var doc = Load(zip, target);
                    if (doc == null) continue;                      // chart sheets etc.
                    var data = new SheetData { Name = (string)sh.Attribute("name") ?? "Sheet" };
                    foreach (var row in doc.Root.Element(Main + "sheetData")?.Elements(Main + "row") ?? Enumerable.Empty<XElement>())
                    {
                        int next = 0;
                        List<string> cells = null;
                        int rowIndex = data.Rows.Count;
                        if (int.TryParse((string)row.Attribute("r"), out int rn) && rn > 0) rowIndex = rn - 1;
                        foreach (var c in row.Elements(Main + "c"))
                        {
                            int col = ColIndex((string)c.Attribute("r"), next);
                            next = col + 1;
                            string text = CellText(c, shared, dateStyles, date1904);
                            if (string.IsNullOrEmpty(text)) continue;
                            if (cells == null) cells = new List<string>();
                            while (cells.Count <= col) cells.Add("");
                            cells[col] = text;
                        }
                        if (cells == null) continue;
                        while (data.Rows.Count <= rowIndex) data.Rows.Add(new List<string>());
                        data.Rows[rowIndex] = cells;
                        data.Columns = Math.Max(data.Columns, cells.Count);
                    }
                    result.Add(data);
                }
            }
            return result;
        }

        private static XDocument Load(ZipArchive zip, string name)
        {
            var e = zip.GetEntry(name) ?? zip.Entries.FirstOrDefault(x => string.Equals(x.FullName, name, StringComparison.OrdinalIgnoreCase));
            if (e == null) return null;
            using (var s = e.Open()) return XDocument.Load(s);
        }

        /// <summary>Text of a shared-string item or inline string: every run, without the phonetic guides.</summary>
        private static string RichText(XElement si)
        {
            var sb = new StringBuilder();
            foreach (var t in si.Descendants(Main + "t"))
                if (t.Parent?.Name != Main + "rPh") sb.Append(t.Value);
            return sb.ToString();
        }

        private static string CellText(XElement c, List<string> shared, HashSet<int> dateStyles, bool date1904)
        {
            var inv = CultureInfo.InvariantCulture;
            string type = (string)c.Attribute("t") ?? "n";
            string v = c.Element(Main + "v")?.Value;
            switch (type)
            {
                case "s": return int.TryParse(v, out int i) && i >= 0 && i < shared.Count ? shared[i] : "";
                case "inlineStr": { var isEl = c.Element(Main + "is"); return isEl == null ? "" : RichText(isEl); }
                case "b": return v == "1" ? "TRUE" : "FALSE";
                case "str": case "e": return v ?? "";
            }
            if (string.IsNullOrEmpty(v)) return "";
            if (!double.TryParse(v, NumberStyles.Float, inv, out double d)) return v;
            if (int.TryParse((string)c.Attribute("s"), out int style) && dateStyles.Contains(style) && d > 0 && d < 2958466)
            {
                var dt = (date1904 ? new DateTime(1904, 1, 1) : new DateTime(1899, 12, 30)).AddDays(d);
                return d < 1 ? dt.ToString("HH:mm:ss", inv) : dt.TimeOfDay.TotalSeconds < 1 ? dt.ToString("yyyy-MM-dd", inv) : dt.ToString("yyyy-MM-dd HH:mm", inv);
            }
            return Math.Round(d, 10).ToString("R", inv);          // hides binary noise such as 0.30000000000000004
        }

        /// <summary>Indexes of the cell formats (cellXfs) that display a number as a date or time.</summary>
        private static HashSet<int> DateStyles(XDocument styles)
        {
            var result = new HashSet<int>();
            if (styles == null) return result;
            var custom = new Dictionary<int, string>();
            foreach (var nf in styles.Root.Element(Main + "numFmts")?.Elements(Main + "numFmt") ?? Enumerable.Empty<XElement>())
                if (int.TryParse((string)nf.Attribute("numFmtId"), out int id)) custom[id] = (string)nf.Attribute("formatCode") ?? "";
            int index = 0;
            foreach (var xf in styles.Root.Element(Main + "cellXfs")?.Elements(Main + "xf") ?? Enumerable.Empty<XElement>())
            {
                int.TryParse((string)xf.Attribute("numFmtId"), out int id);
                bool isDate = (id >= 14 && id <= 22) || (id >= 45 && id <= 47);
                if (!isDate && custom.TryGetValue(id, out string code))
                {
                    // drop quoted literals and [colour]/[$-locale] parts, then look for date/time letters
                    string bare = System.Text.RegularExpressions.Regex.Replace(code, "\"[^\"]*\"|\\[[^\\]]*\\]|\\\\.", "");
                    isDate = bare.IndexOfAny(new[] { 'y', 'Y', 'd', 'D', 'h', 'H', 's', 'S', 'm', 'M' }) >= 0
                             && bare.IndexOf("General", StringComparison.OrdinalIgnoreCase) < 0;
                }
                if (isDate) result.Add(index);
                index++;
            }
            return result;
        }

        /// <summary>"C7" → 2; falls back to the running column when the reference is missing.</summary>
        private static int ColIndex(string cellRef, int fallback)
        {
            if (string.IsNullOrEmpty(cellRef)) return fallback;
            int n = 0, i = 0;
            for (; i < cellRef.Length && char.IsLetter(cellRef[i]); i++) n = n * 26 + (char.ToUpperInvariant(cellRef[i]) - 'A' + 1);
            return i == 0 ? fallback : n - 1;
        }

        private static void Add(ZipArchive zip, string name, string xml)
        {
            var e = zip.CreateEntry(name, CompressionLevel.Optimal);
            using (var s = e.Open())
            {
                var bytes = new UTF8Encoding(false).GetBytes(xml);
                s.Write(bytes, 0, bytes.Length);
            }
        }

        /// <summary>0 → A, 25 → Z, 26 → AA.</summary>
        public static string Col(int i)
        {
            var sb = new StringBuilder();
            i++;
            while (i > 0) { int m = (i - 1) % 26; sb.Insert(0, (char)('A' + m)); i = (i - m) / 26; }
            return sb.ToString();
        }

        private static string SheetName(string s)
        {
            s = (s ?? "Sheet1").Replace('/', '-').Replace('\\', '-').Replace('?', ' ').Replace('*', ' ')
                               .Replace('[', '(').Replace(']', ')').Replace(':', '-').Trim();
            if (s.Length == 0) s = "Sheet1";
            return s.Length > 31 ? s.Substring(0, 31) : s;
        }

        /// <summary>XML-escape and drop the control characters XML 1.0 forbids.</summary>
        private static string Esc(string s)
        {
            var sb = new StringBuilder(s.Length + 8);
            foreach (char ch in s)
            {
                switch (ch)
                {
                    case '&': sb.Append("&amp;"); break;
                    case '<': sb.Append("&lt;"); break;
                    case '>': sb.Append("&gt;"); break;
                    case '"': sb.Append("&quot;"); break;
                    default:
                        if (ch < 0x20 && ch != '\t' && ch != '\n' && ch != '\r') break;
                        sb.Append(ch); break;
                }
            }
            return sb.ToString();
        }
    }
}
