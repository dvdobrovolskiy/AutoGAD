// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2026 Dmitriy Dobrovolskiy dima@dobrovolskiy.com

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace AutoGAD
{
    /// <summary>
    /// Turns the files a user attaches (Excel, Word, CSV / text) into plain text the model can read.
    /// Everything is parsed locally with the framework's zip + XML classes - no Office, no extra assemblies.
    /// PDFs are not parsed here: they go to the model as they are (see <see cref="Attachment.IsPdf"/>).
    /// </summary>
    public static class DocReader
    {
        public const int InlineChars = 24000;      // how much of a file rides along with the prompt; read_file pages through the rest
        public const int MaxFileBytes = 30 * 1024 * 1024;

        private static readonly string[] SheetExts = { ".xlsx", ".xlsm" };
        private static readonly string[] TextExts = { ".csv", ".tsv", ".txt", ".json", ".xml", ".md", ".log", ".ini", ".scr", ".lsp" };

        public static bool IsImage(string ext) => Array.IndexOf(new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".webp" }, Ext(ext)) >= 0;
        public static bool IsSheet(string ext) => Array.IndexOf(SheetExts, Ext(ext)) >= 0;
        public static bool IsText(string ext) => Array.IndexOf(TextExts, Ext(ext)) >= 0;
        public static bool IsSupported(string ext) => IsImage(ext) || IsSheet(ext) || IsText(ext) || Ext(ext) == ".docx" || Ext(ext) == ".pdf";

        public const string OpenFilter =
            "Images and documents|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp;*.xlsx;*.xlsm;*.csv;*.tsv;*.docx;*.pdf;*.txt;*.json;*.xml;*.md|" +
            "Images|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp|Excel / CSV|*.xlsx;*.xlsm;*.csv;*.tsv|Word|*.docx|PDF|*.pdf|All files|*.*";

        /// <summary>Lower-case extension of a file name, a path or a bare ".ext".</summary>
        public static string Ext(string nameOrExt)
        {
            try { return (Path.GetExtension((nameOrExt ?? "").Trim()) ?? "").ToLowerInvariant(); }
            catch (ArgumentException) { return ""; }
        }

        /// <summary>Read a file that another program (Excel, Word) may hold open: their share lock still allows reading.</summary>
        public static byte[] ReadShared(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var ms = new MemoryStream())
            {
                fs.CopyTo(ms);
                return ms.ToArray();
            }
        }

        /// <summary>Why a file cannot be read, with the way out - or null when it can.</summary>
        public static string Unsupported(string name)
        {
            switch (Ext(name))
            {
                case ".xls": case ".xlsb": return "old binary Excel format - open it in Excel and save as .xlsx (or .csv)";
                case ".doc": case ".rtf": case ".odt": return "save it as .docx (or .pdf) first";
                case ".ods": return "save it as .xlsx first";
                case ".dwg": case ".dxf": return "open drawings in AutoCAD instead of attaching them";
            }
            return IsSupported(name) ? null : "unsupported file type - attach an image, .xlsx, .csv, .docx, .pdf or a text file";
        }

        /// <summary>
        /// Plain text of a spreadsheet / Word / text file. For spreadsheets <paramref name="sheet"/> (name or
        /// 1-based number) and the row window select what is rendered; other files ignore them.
        /// </summary>
        public static string Extract(byte[] bytes, string name, string sheet = null, int firstRow = 1, int maxRows = 0, int maxChars = InlineChars)
        {
            string ext = Ext(name);
            string text;
            if (IsSheet(ext)) text = SheetsText(Xlsx.Read(bytes), sheet, firstRow, maxRows, maxChars);
            else if (ext == ".docx") text = DocxText(bytes);
            else if (ext == ".csv" || ext == ".tsv") text = SheetsText(new List<Xlsx.SheetData> { Delimited(Decode(bytes), name) }, null, firstRow, maxRows, maxChars);
            else text = Decode(bytes);

            if (text.Length > maxChars)
                text = text.Substring(0, maxChars) + "\n…[cut at " + maxChars + " characters of " + text.Length +
                       " - call read_file for the rest" + (IsSheet(ext) || ext == ".csv" || ext == ".tsv" ? " (sheet, first_row, max_rows)" : " (offset)") + "]";
            return text;
        }

        /// <summary>The cells of one sheet (or the first) as a grid - used to build drawing tables from a file without a model round trip.</summary>
        public static List<List<string>> Grid(byte[] bytes, string name, string sheet)
        {
            string ext = Ext(name);
            Xlsx.SheetData data;
            if (IsSheet(ext)) data = Pick(Xlsx.Read(bytes), sheet).FirstOrDefault();
            else if (ext == ".csv" || ext == ".tsv") data = Delimited(Decode(bytes), name);
            else throw new InvalidDataException("only .xlsx / .csv files hold a grid");
            if (data == null) throw new InvalidDataException("sheet '" + sheet + "' not found");
            var rows = data.Rows.Select(r => r.ToList()).ToList();
            while (rows.Count > 0 && rows[rows.Count - 1].All(string.IsNullOrEmpty)) rows.RemoveAt(rows.Count - 1);
            return rows;
        }

        // ------------------------------------------------------------------ spreadsheets

        private static IEnumerable<Xlsx.SheetData> Pick(List<Xlsx.SheetData> sheets, string sheet)
        {
            if (string.IsNullOrWhiteSpace(sheet)) return sheets;
            string s = sheet.Trim();
            var byName = sheets.Where(x => string.Equals(x.Name, s, StringComparison.OrdinalIgnoreCase)).ToList();
            if (byName.Count > 0) return byName;
            if (int.TryParse(s, out int n) && n >= 1 && n <= sheets.Count) return new[] { sheets[n - 1] };
            return sheets.Where(x => x.Name.IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
        }

        /// <summary>One line per row, "row-number | cell | cell", blank rows skipped - compact and unambiguous for the model.</summary>
        private static string SheetsText(List<Xlsx.SheetData> sheets, string sheet, int firstRow, int maxRows, int maxChars)
        {
            var picked = Pick(sheets, sheet).ToList();
            var sb = new StringBuilder();
            if (picked.Count == 0)
                return "No sheet matches '" + sheet + "'. Sheets: " + string.Join(", ", sheets.Select(x => "'" + x.Name + "'"));
            if (sheets.Count > 1 && string.IsNullOrWhiteSpace(sheet))
                sb.Append("Sheets: ").Append(string.Join(", ", sheets.Select(x => "'" + x.Name + "' (" + x.Rows.Count + " rows)"))).Append('\n');

            foreach (var sh in picked)
            {
                sb.Append("## Sheet '").Append(sh.Name).Append("' - ").Append(sh.Rows.Count).Append(" rows × ").Append(sh.Columns)
                  .Append(" columns (").Append("A..").Append(Xlsx.Col(Math.Max(0, sh.Columns - 1))).Append(")\n");
                int from = Math.Max(1, firstRow), shown = 0;
                for (int r = from - 1; r < sh.Rows.Count; r++)
                {
                    var row = sh.Rows[r];
                    if (row.Count == 0 || row.All(string.IsNullOrEmpty)) continue;
                    if (maxRows > 0 && shown >= maxRows) { sb.Append("…[more rows from ").Append(r + 1).Append("]\n"); break; }
                    sb.Append(r + 1).Append(" | ").Append(string.Join(" | ", row.Select(OneLine))).Append('\n');
                    shown++;
                    if (sb.Length > maxChars + 200) return sb.ToString();
                }
            }
            return sb.ToString();
        }

        private static string OneLine(string s) => (s ?? "").Replace("\r\n", " ⏎ ").Replace('\n', ' ').Replace('\r', ' ').Replace("|", "¦");

        /// <summary>CSV / TSV with the delimiter guessed from the first lines (Russian Excel writes ';').</summary>
        private static Xlsx.SheetData Delimited(string text, string name)
        {
            char delim = ',';
            if (Ext(name) == ".tsv") delim = '\t';
            else
            {
                string head = text.Length > 4000 ? text.Substring(0, 4000) : text;
                int best = 0;
                foreach (char c in new[] { ';', ',', '\t', '|' })
                {
                    int n = head.Count(ch => ch == c);
                    if (n > best) { best = n; delim = c; }
                }
            }

            var data = new Xlsx.SheetData { Name = Path.GetFileName(name) };
            var row = new List<string>();
            var cell = new StringBuilder();
            bool quoted = false;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (quoted)
                {
                    if (ch == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                    else if (ch == '"') quoted = false;
                    else cell.Append(ch);
                }
                else if (ch == '"' && cell.Length == 0) quoted = true;
                else if (ch == delim) { row.Add(cell.ToString()); cell.Clear(); }
                else if (ch == '\n' || ch == '\r')
                {
                    if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    row.Add(cell.ToString()); cell.Clear();
                    data.Rows.Add(row); data.Columns = Math.Max(data.Columns, row.Count);
                    row = new List<string>();
                }
                else cell.Append(ch);
            }
            if (cell.Length > 0 || row.Count > 0)
            {
                row.Add(cell.ToString());
                data.Rows.Add(row); data.Columns = Math.Max(data.Columns, row.Count);
            }
            return data;
        }

        // ------------------------------------------------------------------ Word

        private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

        /// <summary>Paragraphs in reading order; tables as "| cell | cell |" lines.</summary>
        private static string DocxText(byte[] bytes)
        {
            using (var ms = new MemoryStream(bytes))
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Read))
            {
                var entry = zip.GetEntry("word/document.xml") ?? throw new InvalidDataException("not a Word document (word/document.xml is missing)");
                XDocument doc;
                using (var s = entry.Open()) doc = XDocument.Load(s);
                var body = doc.Root.Element(W + "body");
                var sb = new StringBuilder();
                if (body != null) Blocks(body, sb);
                return sb.ToString().Trim();
            }
        }

        private static void Blocks(XElement parent, StringBuilder sb)
        {
            foreach (var el in parent.Elements())
            {
                if (el.Name == W + "p") { string p = Para(el); if (p.Length > 0) sb.Append(p).Append('\n'); }
                else if (el.Name == W + "tbl")
                {
                    sb.Append('\n');
                    foreach (var tr in el.Elements(W + "tr"))
                    {
                        var cells = new List<string>();
                        foreach (var tc in tr.Elements(W + "tc"))
                        {
                            var cell = new StringBuilder();
                            Blocks(tc, cell);
                            cells.Add(OneLine(cell.ToString().Trim()));
                        }
                        if (cells.All(string.IsNullOrEmpty)) continue;          // spacer rows of layout tables
                        sb.Append("| ").Append(string.Join(" | ", cells)).Append(" |\n");
                    }
                    sb.Append('\n');
                }
                else if (el.Name == W + "sdt" || el.Name == W + "sdtContent" || el.Name == W + "customXml" || el.Name == W + "smartTag")
                    Blocks(el, sb);                  // content controls wrap ordinary blocks
            }
        }

        private static string Para(XElement p)
        {
            var sb = new StringBuilder();
            foreach (var n in p.Descendants())
            {
                if (n.Name == W + "t") sb.Append(n.Value);
                else if (n.Name == W + "tab") sb.Append('\t');
                else if (n.Name == W + "br" || n.Name == W + "cr") sb.Append('\n');
                else if (n.Name == W + "noBreakHyphen") sb.Append('-');
            }
            return sb.ToString().TrimEnd();
        }

        // ------------------------------------------------------------------ text

        /// <summary>BOM → UTF-16/UTF-8; else strict UTF-8; else Windows-1251 (what Russian CSV exports are written in).</summary>
        public static string Decode(byte[] b)
        {
            if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) return Encoding.UTF8.GetString(b, 3, b.Length - 3);
            if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) return Encoding.Unicode.GetString(b, 2, b.Length - 2);
            if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(b, 2, b.Length - 2);
            try { return new UTF8Encoding(false, true).GetString(b); }
            catch (DecoderFallbackException) { }
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                return Encoding.GetEncoding(1251).GetString(b);
            }
            catch { return Encoding.Latin1.GetString(b); }
        }
    }

    /// <summary>Documents attached during this AutoCAD session, newest last (read_file and the table tools pick from here).</summary>
    public static class FileStore
    {
        public const int Max = 12;
        private static readonly List<Attachment> _items = new List<Attachment>();

        public static void Add(Attachment a)
        {
            if (a == null) return;
            lock (_items)
            {
                _items.RemoveAll(x => string.Equals(x.Name, a.Name, StringComparison.OrdinalIgnoreCase));
                _items.Add(a);
                if (_items.Count > Max) _items.RemoveRange(0, _items.Count - Max);
            }
        }

        /// <summary>By attachment name (exact, then partial); null/empty = the latest one.</summary>
        public static Attachment Find(string name)
        {
            lock (_items)
            {
                if (_items.Count == 0) return null;
                if (string.IsNullOrWhiteSpace(name)) return _items[_items.Count - 1];
                string n = Path.GetFileName(name.Trim());
                return _items.LastOrDefault(x => string.Equals(x.Name, n, StringComparison.OrdinalIgnoreCase))
                    ?? _items.LastOrDefault(x => (x.Name ?? "").IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0);
            }
        }

        public static string List()
        {
            lock (_items)
                return _items.Count == 0 ? "(no documents attached this session)" : string.Join("; ", _items.Select(a => a.Name));
        }
    }
}
