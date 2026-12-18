// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2026 Dmitriy Dobrovolskiy dima@dobrovolskiy.com

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows.Forms;

using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;

using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace AutoGAD
{
    /// <summary>
    /// Tabular data in and out: Excel / CSV export, reading attached files, AutoCAD tables (read, create,
    /// edit) and Excel data links. There is no fixed document type here - the model decides what the
    /// table is (a specification, a cable journal, a schedule); these tools only move the cells.
    /// </summary>
    internal static class TableTools
    {
        private const int MaxCells = 20000;          // one drawing table
        private const int ReadChars = 12000;         // one read_file / get_tables answer (the agent cuts tool results at 14000)

        public static IEnumerable<JsonObject> Schemas()
        {
            yield return Tool("export_table",
                "Write a table to an Excel workbook (.xlsx) or a CSV file - for anything the user wants 'in Excel': a specification, " +
                "a schedule, a list of blocks, calculation results. Give the cells in 'rows' (row 0 = column headers), OR 'table_handle' " +
                "to export an existing drawing table exactly as it is (no retyping). Numbers written as numbers stay numeric in Excel. " +
                "Without 'path' the user picks the file in a Save dialog (the default sits next to the DWG).",
                new JsonObject
                {
                    ["rows"] = Grid("The table: an array of rows, each an array of cells (text, numbers, or null for empty)."),
                    ["table_handle"] = P("string", "Handle of a drawing table to export instead of 'rows' (see get_tables)."),
                    ["format"] = P("string", "xlsx (default) | csv (semicolon-separated, UTF-8 with BOM - opens correctly in Russian Excel)."),
                    ["path"] = P("string", "Full output path (.xlsx / .csv). Omit to let the user choose."),
                    ["name"] = P("string", "Suggested file name without extension when the user chooses the file, e.g. 'Спецификация'."),
                    ["sheet"] = P("string", "Worksheet name (default 'Sheet1')."),
                    ["header"] = P("boolean", "Row 0 is a header: bold, centred, frozen (default true)."),
                    ["bold_rows"] = Ints("0-based rows to render bold: group headings, totals."),
                    ["col_widths"] = Nums("Column widths in characters (default: fitted to the content)."),
                    ["open"] = P("boolean", "Open the file in its application after saving (default false).")
                });

            yield return Tool("read_file",
                "Read a spreadsheet (.xlsx, .xlsm, .csv), a Word document (.docx) or a text file: one the user attached (by name) or " +
                "any file by full path. Spreadsheets come back as 'row-number | cell | cell' lines; use sheet / first_row / max_rows to " +
                "page through big ones, offset for long documents. PDFs and images cannot be read this way - the user attaches them.",
                new JsonObject
                {
                    ["file"] = P("string", "Attached file name, or a full path. Omit for the latest attached document."),
                    ["sheet"] = P("string", "Worksheet name or 1-based number (default: all sheets)."),
                    ["first_row"] = P("integer", "First spreadsheet row to return, 1-based (default 1)."),
                    ["max_rows"] = P("integer", "How many non-empty rows to return (default: as many as fit)."),
                    ["offset"] = P("integer", "Character offset for Word / text files (default 0).")
                });

            yield return Tool("get_tables",
                "AutoCAD tables (schedules, specifications, legends) in model space and every layout. Without 'handle': the list - handle, " +
                "where it is, size, data link, and the cells of small tables. With 'handle': the full grid of that table as " +
                "'row | cell | cell' lines (0-based row and column indexes, as edit_table takes them), column widths, merged cells " +
                "and its data link.",
                new JsonObject
                {
                    ["handle"] = P("string", "Table handle for the detailed view."),
                    ["first_row"] = P("integer", "First row to return, 0-based (default 0)."),
                    ["max_rows"] = P("integer", "How many rows to return (default: as many as fit).")
                });

            yield return Tool("create_table",
                "Insert a new AutoCAD table into model space. Give the cells in 'rows' (row 0 = column headers), OR 'from_file' to take " +
                "them straight from an attached / on-disk .xlsx or .csv (no retyping - use it to bring an Excel sheet into the drawing). " +
                "Without x,y the user picks the insertion point (top-left corner). Uses the current table style; columns are sized to " +
                "the content unless col_widths is given. The user confirms first.",
                new JsonObject
                {
                    ["rows"] = Grid("The table: an array of rows, each an array of cells (text, numbers, or null)."),
                    ["from_file"] = P("string", "Attached file name or full path of an .xlsx / .csv to take the cells from."),
                    ["sheet"] = P("string", "Worksheet name or 1-based number (from_file; default the first sheet)."),
                    ["first_row"] = P("integer", "First spreadsheet row to take, 1-based (from_file; default 1)."),
                    ["max_rows"] = P("integer", "How many spreadsheet rows to take (from_file; default all)."),
                    ["title"] = P("string", "Title row above the header (merged across the table). Omit for no title."),
                    ["header"] = P("boolean", "Row 0 is a header row (default true)."),
                    ["x"] = P("number", "Insertion X (top-left)."),
                    ["y"] = P("number", "Insertion Y (top-left)."),
                    ["text_height"] = P("number", "Text height in drawing units (default 2.5; scale it for a model drawn 1:1 in mm, e.g. 250 for 1:100)."),
                    ["col_widths"] = Nums("Column widths in drawing units (default: fitted to the content)."),
                    ["row_height"] = P("number", "Minimum row height in drawing units (default 3.2 × text height)."),
                    ["layer"] = P("string", "Target layer (created if missing; default current).")
                });

            yield return Tool("edit_table",
                "Change an existing AutoCAD table by handle, all in one confirmed batch. Applied in this order: delete_rows, " +
                "delete_columns, insert_rows, insert_columns, set_rows, cells, col_widths, text_height - so indexes in set_rows / cells " +
                "refer to the table AFTER the inserts and deletes. All indexes are 0-based and count the title and header rows " +
                "(read the table with get_tables first). Cells filled by a data link are read-only and are reported back.",
                new JsonObject
                {
                    ["handle"] = P("string", "Table handle."),
                    ["delete_rows"] = Span("Delete 'count' rows starting at row 'at'."),
                    ["delete_columns"] = Span("Delete 'count' columns starting at column 'at'."),
                    ["insert_rows"] = Span("Insert 'count' empty rows before row 'at' (at = row count appends)."),
                    ["insert_columns"] = Span("Insert 'count' empty columns before column 'at' (at = column count appends)."),
                    ["set_rows"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["description"] = "Fill a block of cells; the table grows when the block runs past its last row.",
                        ["properties"] = new JsonObject
                        {
                            ["start_row"] = P("integer", "Top row of the block (default 0)."),
                            ["start_col"] = P("integer", "Left column of the block (default 0)."),
                            ["rows"] = Grid("Rows of cells; null leaves a cell untouched, \"\" clears it.")
                        },
                        ["required"] = new JsonArray { "rows" }
                    },
                    ["cells"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["description"] = "Single cells to set.",
                        ["items"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject { ["row"] = P("integer", "Row."), ["col"] = P("integer", "Column."), ["text"] = P("string", "New text.") },
                            ["required"] = new JsonArray { "row", "col", "text" }
                        }
                    },
                    ["col_widths"] = Nums("New column widths in drawing units (null / 0 keeps a column)."),
                    ["text_height"] = P("number", "New text height for every cell.")
                }, "handle");

            yield return Tool("get_data_links",
                "Data links of the drawing (DATALINK): name, the Excel file / sheet / range each points to, whether that file exists, " +
                "and which tables use it.",
                new JsonObject());

            yield return Tool("link_table",
                "Insert a table that is LINKED to an Excel file (a data link): the drawing shows the sheet and follows it when the link " +
                "is updated. Needs Microsoft Excel on this computer. Without x,y the user picks the insertion point. The user confirms first.",
                new JsonObject
                {
                    ["path"] = P("string", "Full path of the .xlsx / .xls file."),
                    ["sheet"] = P("string", "Worksheet name (default the first sheet)."),
                    ["range"] = P("string", "Cell range such as A1:F40 (default the whole sheet; needs 'sheet')."),
                    ["name"] = P("string", "Data link name (default: the file name)."),
                    ["x"] = P("number", "Insertion X (top-left)."),
                    ["y"] = P("number", "Insertion Y (top-left)."),
                    ["layer"] = P("string", "Target layer (created if missing; default current).")
                }, "path");

            yield return Tool("update_data_links",
                "Refresh linked tables. direction 'from_source' (default) re-reads the Excel files into the drawing; 'to_source' writes " +
                "edits made in the drawing back into the Excel file. Optionally only one link by name. The user confirms first.",
                new JsonObject
                {
                    ["name"] = P("string", "Data link name (default: all links)."),
                    ["direction"] = P("string", "from_source (default) | to_source")
                });

            yield return Tool("get_lengths",
                "Total length of curves (lines, polylines, arcs, circles, splines) grouped by layer, in drawing units - the quantity " +
                "source for cables, pipes, trays, ducts. Model space, or only what the user has selected. Much cheaper than query_entities.",
                new JsonObject
                {
                    ["layer"] = P("string", "Layer name filter; * and ? wildcards allowed (default all layers)."),
                    ["selection"] = P("boolean", "true = measure only the objects currently selected in AutoCAD."),
                    ["by_type"] = P("boolean", "true = split every layer by entity type as well.")
                });
        }

        public static bool Handles(string name)
        {
            switch (name)
            {
                case "export_table": case "read_file": case "get_tables": case "create_table": case "edit_table":
                case "get_data_links": case "link_table": case "update_data_links": case "get_lengths":
                    return true;
            }
            return false;
        }

        public static async Task<string> ExecuteAsync(string name, JsonObject input, Document doc)
        {
            try
            {
                switch (name)
                {
                    case "export_table": return ExportTable(doc, input);
                    case "read_file": return ReadFile(input);
                    case "get_tables": return GetTables(doc, input);
                    case "create_table": return await CreateTable(doc, input);
                    case "edit_table": return await EditTable(doc, input);
                    case "get_data_links": return GetDataLinks(doc);
                    case "link_table": return await LinkTable(doc, input);
                    case "update_data_links": return await UpdateDataLinks(doc, input);
                    case "get_lengths": return GetLengths(doc, input);
                    default: return "Error: unknown tool '" + name + "'";
                }
            }
            catch (Exception ex) { return "Error: " + ex.Message; }
        }

        // ------------------------------------------------------------------ export

        private static string ExportTable(Document doc, JsonObject input)
        {
            List<List<object>> grid;
            string handle = S(input, "table_handle");
            if (handle != null)
            {
                grid = new List<List<object>>();
                using (doc.LockDocument())
                using (var tr = doc.Database.TransactionManager.StartTransaction())
                {
                    var tb = FindTable(doc.Database, tr, handle);
                    for (int r = 0; r < tb.Rows.Count; r++)
                    {
                        var row = new List<object>();
                        for (int c = 0; c < tb.Columns.Count; c++) row.Add(Typed(CellText(tb, r, c)));
                        grid.Add(row);
                    }
                    tr.Commit();
                }
            }
            else grid = ReadGrid(input["rows"]);
            if (grid.Count == 0) return "Error: nothing to export - give 'rows' or 'table_handle'.";

            string path = S(input, "path");
            string format = (S(input, "format") ?? (DocReader.Ext(path) == ".csv" ? "csv" : "xlsx")).ToLowerInvariant();
            if (format != "csv") format = "xlsx";
            bool chosenByUser = false;

            if (path == null)
            {
                string suggested = DefaultPath(doc, S(input, "name") ?? S(input, "sheet"), "." + format);
                using (var dlg = new SaveFileDialog
                {
                    Title = "AutoGAD — save the table",
                    Filter = format == "csv" ? "CSV (semicolon, UTF-8) (*.csv)|*.csv|Excel workbook (*.xlsx)|*.xlsx"
                                             : "Excel workbook (*.xlsx)|*.xlsx|CSV (semicolon, UTF-8) (*.csv)|*.csv",
                    FileName = Path.GetFileName(suggested), InitialDirectory = Path.GetDirectoryName(suggested),
                    OverwritePrompt = true, AddExtension = true
                })
                {
                    DialogResult choice;
                    using (Telemetry.UserWait()) choice = dlg.ShowDialog();
                    if (choice != DialogResult.OK) return "User cancelled the Save dialog. Ask where they want the file, or whether they still want it.";
                    path = dlg.FileName;
                    chosenByUser = true;
                }
            }

            string ext = DocReader.Ext(path);
            if (ext == "") { path += "." + format; ext = "." + format; }
            if (ext != ".xlsx" && ext != ".csv") return "Error: only .xlsx and .csv files can be written (got '" + ext + "').";
            path = Path.GetFullPath(path);
            if (!chosenByUser && File.Exists(path) && !Approval.Confirm("Overwrite file", path))
                return "User declined to overwrite " + path + ". Ask for another name.";

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                if (ext == ".csv") WriteCsv(path, grid);
                else Xlsx.Write(path, S(input, "sheet") ?? "Sheet1", grid, ReadNumbers(input["col_widths"]),
                                ReadInts(input["bold_rows"]), S(input, "name") ?? S(input, "sheet"), B(input, "header", true));
            }
            catch (IOException ex) { return "Error writing " + path + ": " + ex.Message + " (is it open in Excel? ask the user to close it or pick another name)"; }

            if (B(input, "open", false))
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
            return "Saved " + grid.Count + " row(s) × " + grid.Max(r => r.Count) + " column(s) to " + path;
        }

        private static void WriteCsv(string path, List<List<object>> grid)
        {
            var sb = new StringBuilder();
            foreach (var row in grid)
                sb.AppendLine(string.Join(";", row.Select(c =>
                {
                    if (c == null) return "";
                    if (c is double d) return d.ToString("0.##########", CultureInfo.CurrentCulture);   // Excel reads CSV numbers in the user's locale
                    string s = c.ToString();
                    return s.IndexOfAny(new[] { ';', '"', '\n', '\r' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
                })));
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));   // BOM so Excel picks UTF-8
        }

        /// <summary>Default output file next to the DWG (Documents for an unsaved drawing).</summary>
        private static string DefaultPath(Document doc, string name, string ext)
        {
            string dir = null, stem = null;
            try
            {
                if (!string.IsNullOrEmpty(doc?.Name) && File.Exists(doc.Name))
                {
                    dir = Path.GetDirectoryName(doc.Name);
                    stem = Path.GetFileNameWithoutExtension(doc.Name);
                }
            }
            catch { }
            if (string.IsNullOrEmpty(dir)) dir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            name = string.IsNullOrWhiteSpace(name) ? "table" : string.Concat(name.Trim().Split(Path.GetInvalidFileNameChars()));
            return Path.Combine(dir, (stem != null ? stem + "." : "") + name + ext);
        }

        // ------------------------------------------------------------------ files

        /// <summary>An attached document by name, or a file on disk by full path.</summary>
        private static (byte[] bytes, string name) LoadFile(string file)
        {
            if (file != null && Path.IsPathRooted(file))
            {
                if (!File.Exists(file)) throw new FileNotFoundException("file not found: " + file);
                string why = DocReader.Unsupported(file);
                if (why != null) throw new NotSupportedException(Path.GetFileName(file) + ": " + why);
                if (new FileInfo(file).Length > DocReader.MaxFileBytes) throw new NotSupportedException("the file is larger than " + DocReader.MaxFileBytes / (1024 * 1024) + " MB");
                return (DocReader.ReadShared(file), Path.GetFileName(file));
            }
            var att = FileStore.Find(file);
            if (att == null)
                throw new FileNotFoundException(file == null ? "no document has been attached in this session - ask the user to attach it (📎) or give a full path"
                                                             : "no attached document matches '" + file + "'. Attached: " + FileStore.List() + ". A file on disk needs its full path.");
            return (att.Bytes, att.Name);
        }

        private static string ReadFile(JsonObject input)
        {
            var (bytes, name) = LoadFile(S(input, "file"));
            string ext = DocReader.Ext(name);
            if (ext == ".pdf" || DocReader.IsImage(name))
                return "Error: " + name + " cannot be read as text - the user attaches PDFs and images with 📎 and you see them directly.";

            bool grid = DocReader.IsSheet(name) || ext == ".csv" || ext == ".tsv";
            if (grid)
                return name + "\n" + DocReader.Extract(bytes, name, S(input, "sheet"), I(input, "first_row") ?? 1, I(input, "max_rows") ?? 0, ReadChars);

            string text = DocReader.Extract(bytes, name, maxChars: int.MaxValue);
            int offset = Math.Max(0, Math.Min(text.Length, I(input, "offset") ?? 0));
            int take = Math.Min(ReadChars, text.Length - offset);
            string more = offset + take < text.Length ? "\n…[" + (text.Length - offset - take) + " more characters - call again with offset " + (offset + take) + "]" : "";
            return name + " (" + text.Length + " characters" + (offset > 0 ? ", from " + offset : "") + ")\n" + text.Substring(offset, take) + more;
        }

        // ------------------------------------------------------------------ drawing tables: read

        /// <summary>Every table in model space and the layouts, with the name of the space it lives in.</summary>
        private static IEnumerable<(Table table, string space)> AllTables(Database db, Transaction tr, OpenMode mode = OpenMode.ForRead)
        {
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            foreach (ObjectId btrId in bt)
            {
                var btr = (BlockTableRecord)tr.GetObject(btrId, OpenMode.ForRead);
                if (!btr.IsLayout) continue;
                string space = "Model";
                if (btr.LayoutId != ObjectId.Null && tr.GetObject(btr.LayoutId, OpenMode.ForRead) is Layout lay) space = lay.LayoutName;
                foreach (ObjectId id in btr)
                {
                    if (id.ObjectClass.DxfName != "ACAD_TABLE") continue;
                    if (tr.GetObject(id, mode) is Table tb) yield return (tb, space);
                }
            }
        }

        private static Table FindTable(Database db, Transaction tr, string handle, OpenMode mode = OpenMode.ForRead)
        {
            ObjectId id;
            try { id = db.GetObjectId(false, new Handle(Convert.ToInt64(handle.Trim(), 16)), 0); }
            catch { throw new ArgumentException("'" + handle + "' is not a valid handle - take it from get_tables"); }
            var tb = tr.GetObject(id, mode) as Table;
            return tb ?? throw new ArgumentException("the object with handle " + handle + " is not a table");
        }

        private static string CellText(Table tb, int r, int c)
        {
            try { return CadJson.StripMText(tb.Cells[r, c].TextString) ?? ""; } catch { return ""; }
        }

        private static string Line(Table tb, int r)
        {
            var cells = new List<string>();
            for (int c = 0; c < tb.Columns.Count; c++) cells.Add(CellText(tb, r, c).Replace("\r\n", " ⏎ ").Replace('\n', ' ').Replace("|", "¦"));
            return r + " | " + string.Join(" | ", cells);
        }

        /// <summary>The data link a table takes cells from (looked up in the first rows), or Null.</summary>
        private static ObjectId LinkOf(Table tb)
        {
            int rows = Math.Min(tb.Rows.Count, 6), cols = Math.Min(tb.Columns.Count, 6);
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                    try
                    {
                        var id = tb.Cells[r, c].DataLink;
                        if (id != ObjectId.Null) return id;
                    }
                    catch { }
            return ObjectId.Null;
        }

        private static string LinkName(Transaction tr, ObjectId id)
        {
            if (id == ObjectId.Null) return null;
            try { return (tr.GetObject(id, OpenMode.ForRead) as DataLink)?.Name; } catch { return null; }
        }

        private static string GetTables(Document doc, JsonObject input)
        {
            string handle = S(input, "handle");
            var sb = new StringBuilder();
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                if (handle != null)
                {
                    var tb = FindTable(doc.Database, tr, handle);
                    Describe(tb, null, tr, sb);
                    sb.Append("column widths: ").Append(string.Join(", ", Enumerable.Range(0, tb.Columns.Count).Select(c => F(tb.Columns[c].Width)))).Append('\n');
                    var merged = new List<string>();
                    var seen = new HashSet<string>();
                    for (int r = 0; r < tb.Rows.Count && merged.Count < 40; r++)
                        for (int c = 0; c < tb.Columns.Count; c++)
                            try
                            {
                                var range = tb.Cells[r, c].GetMergeRange();
                                if (range == null || (range.TopRow == range.BottomRow && range.LeftColumn == range.RightColumn)) continue;
                                string key = range.TopRow + "," + range.LeftColumn + "-" + range.BottomRow + "," + range.RightColumn;
                                if (seen.Add(key)) merged.Add("[" + key + "]");
                            }
                            catch { }
                    if (merged.Count > 0) sb.Append("merged (row,col-row,col): ").Append(string.Join(" ", merged)).Append('\n');

                    int first = Math.Max(0, I(input, "first_row") ?? 0), max = I(input, "max_rows") ?? int.MaxValue;
                    sb.Append("cells (row | col 0 | col 1 …):\n");
                    int r2 = first, shown = 0;
                    for (; r2 < tb.Rows.Count && shown < max && sb.Length < ReadChars; r2++, shown++) sb.Append(Line(tb, r2)).Append('\n');
                    if (r2 < tb.Rows.Count) sb.Append("…[rows ").Append(r2).Append("..").Append(tb.Rows.Count - 1).Append(" not shown - call again with first_row ").Append(r2).Append("]\n");
                }
                else
                {
                    int n = 0;
                    foreach (var (tb, space) in AllTables(doc.Database, tr))
                    {
                        n++;
                        if (sb.Length > ReadChars) { sb.Append("…[more tables - ask for them by handle]\n"); break; }
                        Describe(tb, space, tr, sb);
                        int show = tb.Rows.Count <= 40 ? tb.Rows.Count : 8;
                        for (int r = 0; r < show && sb.Length < ReadChars; r++) sb.Append(Line(tb, r)).Append('\n');
                        if (show < tb.Rows.Count) sb.Append("…[").Append(tb.Rows.Count - show).Append(" more rows - pass handle ").Append(tb.Handle).Append("]\n");
                        sb.Append('\n');
                    }
                    if (n == 0) sb.Append("No tables in this drawing. (Schedules drawn with lines and text are not tables - use query_entities for those.)");
                }
                tr.Commit();
            }
            return sb.ToString();
        }

        private static void Describe(Table tb, string space, Transaction tr, StringBuilder sb)
        {
            sb.Append("## table ").Append(tb.Handle).Append(" - ").Append(tb.Rows.Count).Append(" rows × ").Append(tb.Columns.Count).Append(" cols");
            if (space != null) sb.Append(", ").Append(space);
            sb.Append(", layer '").Append(tb.Layer).Append("', top-left (").Append(F(tb.Position.X)).Append(", ").Append(F(tb.Position.Y)).Append(')');
            sb.Append(", size ").Append(F(tb.Width)).Append(" × ").Append(F(tb.Height));
            string link = LinkName(tr, LinkOf(tb));
            if (link != null) sb.Append(", DATA LINK '").Append(link).Append("' (linked cells are read-only)");
            sb.Append('\n');
        }

        // ------------------------------------------------------------------ drawing tables: create

        private static async Task<string> CreateTable(Document doc, JsonObject input)
        {
            List<List<object>> grid;
            string fromFile = S(input, "from_file");
            if (fromFile != null)
            {
                var (bytes, name) = LoadFile(fromFile);
                var cells = DocReader.Grid(bytes, name, S(input, "sheet"));
                int first = Math.Max(1, I(input, "first_row") ?? 1), max = I(input, "max_rows") ?? int.MaxValue;
                grid = cells.Skip(first - 1).Take(max).Select(r => r.Select(c => Typed(c)).ToList()).ToList();
            }
            else grid = ReadGrid(input["rows"]);
            if (grid.Count == 0) return "Error: nothing to insert - give 'rows' or 'from_file'.";

            int cols = grid.Max(r => r.Count);
            if (cols == 0) return "Error: the rows are empty.";
            if ((long)grid.Count * cols > MaxCells) return "Error: " + grid.Count + " × " + cols + " cells is too big for one drawing table (limit " + MaxCells + "). Split it or use link_table.";

            string title = S(input, "title"), layer = S(input, "layer");
            bool header = B(input, "header", true);
            double h = D(input, "text_height") ?? 2.5;
            if (h <= 0) h = 2.5;
            double rowHeight = D(input, "row_height") ?? h * 3.2;
            var widths = ReadNumbers(input["col_widths"]);
            double? x = D(input, "x"), y = D(input, "y");

            if (!Approval.Confirm("Insert a table", grid.Count + " rows × " + cols + " columns" + (title != null ? ", title \"" + title + "\"" : "") +
                                  (x != null && y != null ? "\n  at (" + F(x.Value) + ", " + F(y.Value) + ")" : "\n  you pick the insertion point") +
                                  ", text height " + F(h) + (layer != null ? ", layer '" + layer + "'" : "")))
                return "User declined the change.";

            string result = "Table inserted";
            await AcApp.DocumentManager.ExecuteInCommandContextAsync(async (o) =>
            {
                try
                {
                    Point3d pt;
                    if (x != null && y != null) pt = new Point3d(x.Value, y.Value, 0);
                    else
                    {
                        PromptPointResult pr;
                        using (Telemetry.UserWait()) pr = doc.Editor.GetPoint("\nTable - insertion point (top-left): ");
                        if (pr.Status != PromptStatus.OK) { result = "User cancelled the insertion point."; return; }
                        pt = pr.Value;
                    }
                    var db = doc.Database;
                    var progress = McpServer.Progress(doc);
                    using (var tr = db.TransactionManager.StartTransaction())
                    {
                        var ms = (BlockTableRecord)tr.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(db), OpenMode.ForWrite);
                        var tb = new Table { TableStyle = db.Tablestyle };
                        // Row 0 of a new table is the style's (merged) title row: keep it for the title, drop it otherwise.
                        tb.SetSize(grid.Count + 1, cols);
                        tb.SetDatabaseDefaults();
                        tb.Position = pt;
                        if (layer != null) { EnsureLayer(db, tr, layer); tb.Layer = layer; }

                        for (int c = 0; c < cols; c++)
                        {
                            double w = widths != null && c < widths.Count && widths[c] > 0 ? widths[c] : FitWidth(grid, c, h);
                            tb.Columns[c].Width = w;
                        }
                        for (int r = 0; r <= grid.Count; r++) tb.Rows[r].Height = rowHeight;

                        if (title != null)
                        {
                            tb.Cells[0, 0].TextString = title;
                            tb.Cells[0, 0].TextHeight = h * 1.4;
                        }
                        for (int r = 0; r < grid.Count; r++)
                            for (int c = 0; c < cols; c++)
                            {
                                var cell = tb.Cells[r + 1, c];
                                object v = c < grid[r].Count ? grid[r][c] : null;
                                if (r == 0 && !header) { try { cell.Style = "_DATA"; } catch { } }
                                cell.TextHeight = h;
                                if (v == null) continue;
                                cell.TextString = Display(v);
                                cell.Alignment = (r == 0 && header) || v is double ? CellAlignment.MiddleCenter : CellAlignment.MiddleLeft;
                            }
                        if (title == null) tb.DeleteRows(0, 1);
                        tb.GenerateLayout();
                        ms.AppendEntity(tb);
                        tr.AddNewlyCreatedDBObject(tb, true);
                        result = "Table inserted: handle " + tb.Handle + ", " + tb.Rows.Count + " rows × " + cols + " columns, top-left (" +
                                 F(pt.X) + ", " + F(pt.Y) + "), size " + F(tb.Width) + " × " + F(tb.Height) + ".";
                        progress?.Add(tb);
                        tr.Commit();
                    }
                    progress?.Show();
                    doc.Editor.Regen();
                }
                catch (Exception ex) { result = "Error: " + ex.Message; }
                await Task.Yield();
            }, null);
            return result;
        }

        /// <summary>Column width from its longest line: ~0.8 text heights per character, wrapped past 60 characters.</summary>
        private static double FitWidth(List<List<object>> grid, int col, double h)
        {
            int longest = 4;
            foreach (var row in grid)
            {
                if (col >= row.Count || row[col] == null) continue;
                foreach (string line in Display(row[col]).Split('\n')) longest = Math.Max(longest, line.Length);
            }
            return Math.Min(longest, 60) * h * 0.8 + 2 * h;
        }

        private static void EnsureLayer(Database db, Transaction tr, string name)
        {
            var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            if (lt.Has(name)) return;
            lt.UpgradeOpen();
            var rec = new LayerTableRecord { Name = name };
            lt.Add(rec);
            tr.AddNewlyCreatedDBObject(rec, true);
        }

        // ------------------------------------------------------------------ drawing tables: edit

        private static async Task<string> EditTable(Document doc, JsonObject input)
        {
            string handle = S(input, "handle");
            if (handle == null) return "Error: 'handle' is required (see get_tables).";

            var delRows = ReadSpan(input["delete_rows"]); var delCols = ReadSpan(input["delete_columns"]);
            var insRows = ReadSpan(input["insert_rows"]); var insCols = ReadSpan(input["insert_columns"]);
            var block = input["set_rows"] as JsonObject;
            var blockRows = block != null ? ReadGrid(block["rows"], keepNulls: true) : new List<List<object>>();
            int startRow = Math.Max(0, I(block, "start_row") ?? 0), startCol = Math.Max(0, I(block, "start_col") ?? 0);
            var cells = new List<(int r, int c, string text)>();
            if (input["cells"] is JsonArray arr)
                foreach (var n in arr)
                    if (n is JsonObject co && I(co, "row") != null && I(co, "col") != null)
                        cells.Add((I(co, "row").Value, I(co, "col").Value, SRaw(co, "text") ?? ""));
            var widths = ReadNumbers(input["col_widths"]);
            double? textHeight = D(input, "text_height");

            var what = new List<string>();
            if (delRows != null) what.Add("delete " + delRows.Value.count + " row(s) at " + delRows.Value.at);
            if (delCols != null) what.Add("delete " + delCols.Value.count + " column(s) at " + delCols.Value.at);
            if (insRows != null) what.Add("insert " + insRows.Value.count + " row(s) at " + insRows.Value.at);
            if (insCols != null) what.Add("insert " + insCols.Value.count + " column(s) at " + insCols.Value.at);
            if (blockRows.Count > 0) what.Add("fill " + blockRows.Count + " row(s) from row " + startRow + ", column " + startCol);
            if (cells.Count > 0) what.Add("set " + cells.Count + " cell(s)" + (cells.Count <= 4 ? ": " + string.Join("; ", cells.Select(c => "[" + c.r + "," + c.c + "] = \"" + c.text + "\"")) : ""));
            if (widths != null) what.Add("column widths");
            if (textHeight != null) what.Add("text height " + F(textHeight.Value));
            if (what.Count == 0) return "Error: nothing to do - give at least one of delete_rows, delete_columns, insert_rows, insert_columns, set_rows, cells, col_widths, text_height.";
            if (!Approval.Confirm("Edit table " + handle, string.Join("\n", what))) return "User declined the change.";

            string result = "ok";
            await AcApp.DocumentManager.ExecuteInCommandContextAsync(async (o) =>
            {
                try
                {
                    var progress = McpServer.Progress(doc);
                    using (var tr = doc.Database.TransactionManager.StartTransaction())
                    {
                        var tb = FindTable(doc.Database, tr, handle, OpenMode.ForWrite);
                        int written = 0, failed = 0;
                        string firstError = null;

                        if (delRows != null) tb.DeleteRows(Clamp(delRows.Value.at, 0, tb.Rows.Count - 1), Math.Min(delRows.Value.count, tb.Rows.Count - Clamp(delRows.Value.at, 0, tb.Rows.Count - 1)));
                        if (delCols != null) tb.DeleteColumns(Clamp(delCols.Value.at, 0, tb.Columns.Count - 1), Math.Min(delCols.Value.count, tb.Columns.Count - Clamp(delCols.Value.at, 0, tb.Columns.Count - 1)));
                        if (insRows != null) InsertRows(tb, insRows.Value.at, insRows.Value.count);
                        if (insCols != null)
                        {
                            int at = Clamp(insCols.Value.at, 0, tb.Columns.Count);
                            tb.InsertColumns(at, tb.Columns[Math.Max(0, at - 1)].Width, insCols.Value.count);
                        }

                        if (blockRows.Count > 0)
                        {
                            int need = startRow + blockRows.Count - tb.Rows.Count;
                            if (need > 0) InsertRows(tb, tb.Rows.Count, need);
                        }
                        void Put(int r, int c, string text)
                        {
                            if (r < 0 || c < 0 || r >= tb.Rows.Count || c >= tb.Columns.Count)
                            {
                                failed++;
                                if (firstError == null) firstError = "[" + r + "," + c + "] is outside the table (" + tb.Rows.Count + " × " + tb.Columns.Count + ")";
                                return;
                            }
                            try { tb.Cells[r, c].TextString = text; written++; }
                            catch (Exception ex)
                            {
                                failed++;
                                if (firstError == null) firstError = "[" + r + "," + c + "] " + ex.Message;
                            }
                        }
                        for (int r = 0; r < blockRows.Count; r++)
                            for (int c = 0; c < blockRows[r].Count; c++)
                                if (blockRows[r][c] != null) Put(startRow + r, startCol + c, Display(blockRows[r][c]));
                        foreach (var (r, c, text) in cells) Put(r, c, text);

                        if (widths != null)
                            for (int c = 0; c < widths.Count && c < tb.Columns.Count; c++)
                                if (widths[c] > 0) tb.Columns[c].Width = widths[c];
                        if (textHeight != null && textHeight.Value > 0)
                            for (int r = 0; r < tb.Rows.Count; r++)
                                for (int c = 0; c < tb.Columns.Count; c++)
                                    try { tb.Cells[r, c].TextHeight = textHeight.Value; } catch { }

                        tb.GenerateLayout();
                        result = "Table " + handle + " is now " + tb.Rows.Count + " rows × " + tb.Columns.Count + " columns; " + written + " cell(s) written" +
                                 (failed > 0 ? ", " + failed + " FAILED (first: " + firstError + "). Cells from a data link are read-only - edit the Excel source and call update_data_links." : ".");
                        progress?.Add(tb, "edit");
                        tr.Commit();
                    }
                    progress?.Show();
                    doc.Editor.Regen();
                }
                catch (Exception ex) { result = "Error: " + ex.Message; }
                await Task.Yield();
            }, null);
            return result;
        }

        /// <summary>New rows take the height of the row they follow (or precede, at the top).</summary>
        private static void InsertRows(Table tb, int at, int count)
        {
            at = Clamp(at, 0, tb.Rows.Count);
            double height = tb.Rows[Math.Max(0, Math.Min(tb.Rows.Count - 1, at - 1))].Height;
            tb.InsertRows(at, height, count);
        }

        // ------------------------------------------------------------------ data links

        private static IEnumerable<DataLink> AllLinks(Database db, Transaction tr, OpenMode mode = OpenMode.ForRead)
        {
            var nod = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
            if (!nod.Contains("ACAD_DATALINK")) yield break;
            var dict = (DBDictionary)tr.GetObject(nod.GetAt("ACAD_DATALINK"), OpenMode.ForRead);
            foreach (DBDictionaryEntry e in dict)
                if (tr.GetObject(e.Value, mode) is DataLink dl) yield return dl;
        }

        /// <summary>"C:\dir\book.xlsx!Sheet1!A1:C9" → the file part.</summary>
        private static string LinkFile(string connection)
        {
            if (string.IsNullOrEmpty(connection)) return null;
            int bang = connection.IndexOf('!');
            return bang > 0 ? connection.Substring(0, bang) : connection;
        }

        private static string GetDataLinks(Document doc)
        {
            var sb = new StringBuilder();
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var users = new Dictionary<ObjectId, List<string>>();
                foreach (var (tb, space) in AllTables(doc.Database, tr))
                {
                    var id = LinkOf(tb);
                    if (id == ObjectId.Null) continue;
                    if (!users.TryGetValue(id, out var list)) users[id] = list = new List<string>();
                    list.Add(tb.Handle + " (" + space + ", " + tb.Rows.Count + "×" + tb.Columns.Count + ")");
                }
                int n = 0;
                foreach (var dl in AllLinks(doc.Database, tr))
                {
                    n++;
                    string conn = null, file;
                    try { conn = dl.ConnectionString; } catch { }
                    file = LinkFile(conn);
                    // a relative path is resolved against the drawing's folder, the way AutoCAD does it
                    string full = file;
                    try { if (file != null && !Path.IsPathRooted(file) && File.Exists(doc.Name)) full = Path.Combine(Path.GetDirectoryName(doc.Name), file); } catch { }
                    sb.Append("- '").Append(dl.Name).Append("' → ").Append(conn ?? "?");
                    sb.Append(full != null && File.Exists(full) ? "  [file found]" : "  [FILE NOT FOUND]");
                    if (!string.IsNullOrEmpty(dl.Description)) sb.Append("  — ").Append(dl.Description);
                    sb.Append("\n  tables: ").Append(users.TryGetValue(dl.ObjectId, out var t) ? string.Join(", ", t) : "none").Append('\n');
                }
                if (n == 0) sb.Append("This drawing has no data links.");
                tr.Commit();
            }
            return sb.ToString();
        }

        private static async Task<string> LinkTable(Document doc, JsonObject input)
        {
            string path = S(input, "path");
            if (path == null || !Path.IsPathRooted(path)) return "Error: 'path' must be the full path of the Excel file.";
            if (!File.Exists(path)) return "Error: file not found: " + path;
            string sheet = S(input, "sheet"), range = S(input, "range"), layer = S(input, "layer");
            if (range != null && sheet == null) return "Error: 'range' needs 'sheet'.";
            string connection = path + (sheet != null ? "!" + sheet : "") + (range != null ? "!" + range : "");
            string wanted = S(input, "name") ?? Path.GetFileNameWithoutExtension(path) + (sheet != null ? " " + sheet : "");
            double? x = D(input, "x"), y = D(input, "y");

            if (!Approval.Confirm("Insert a table linked to Excel", connection + "\n  data link '" + wanted + "'" +
                                  (x != null && y != null ? ", at (" + F(x.Value) + ", " + F(y.Value) + ")" : ", you pick the insertion point")))
                return "User declined the change.";

            string result = "ok";
            await AcApp.DocumentManager.ExecuteInCommandContextAsync(async (o) =>
            {
                try
                {
                    Point3d pt;
                    if (x != null && y != null) pt = new Point3d(x.Value, y.Value, 0);
                    else
                    {
                        PromptPointResult pr;
                        using (Telemetry.UserWait()) pr = doc.Editor.GetPoint("\nLinked table - insertion point (top-left): ");
                        if (pr.Status != PromptStatus.OK) { result = "User cancelled the insertion point."; return; }
                        pt = pr.Value;
                    }
                    var db = doc.Database;
                    var progress = McpServer.Progress(doc);
                    using (var tr = db.TransactionManager.StartTransaction())
                    {
                        var dlm = db.DataLinkManager;
                        string name = wanted;
                        for (int i = 2; dlm.GetDataLink(name) != ObjectId.Null; i++) name = wanted + " (" + i + ")";

                        var dl = new DataLink
                        {
                            DataAdapterId = "AcExcel",
                            Name = name,
                            Description = "Created by AutoGAD",
                            ConnectionString = connection,
                            DataLinkOption = DataLinkOption.PersistCache
                        };
                        dl.UpdateOption |= (int)UpdateOption.AllowSourceUpdate;
                        ObjectId dlId = dlm.AddDataLink(dl);
                        tr.AddNewlyCreatedDBObject(dl, true);

                        var ms = (BlockTableRecord)tr.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(db), OpenMode.ForWrite);
                        var tb = new Table { TableStyle = db.Tablestyle, Position = pt };
                        if (layer != null) { EnsureLayer(db, tr, layer); tb.Layer = layer; }
                        tb.Cells[0, 0].SetDataLink(dlId, true);
                        tb.GenerateLayout();
                        ms.AppendEntity(tb);
                        tr.AddNewlyCreatedDBObject(tb, true);
                        result = "Linked table inserted: handle " + tb.Handle + ", " + tb.Rows.Count + " rows × " + tb.Columns.Count + " columns, data link '" + name + "' → " + connection;
                        progress?.Add(tb);
                        tr.Commit();
                    }
                    progress?.Show();
                    doc.Editor.Regen();
                }
                catch (Exception ex)
                {
                    result = "Error creating the data link: " + ex.Message + ". Data links need Microsoft Excel installed and a readable file; " +
                             "create_table with from_file inserts the same cells as an ordinary (unlinked) table.";
                }
                await Task.Yield();
            }, null);
            return result;
        }

        private static async Task<string> UpdateDataLinks(Document doc, JsonObject input)
        {
            string only = S(input, "name");
            bool toSource = (S(input, "direction") ?? "").Trim().ToLowerInvariant() == "to_source";
            if (!Approval.Confirm(toSource ? "Write linked tables back to Excel" : "Update linked tables from Excel",
                                  (only != null ? "data link '" + only + "'" : "all data links") +
                                  (toSource ? "\nThe Excel file(s) will be modified." : "\nLinked cells in the drawing will be overwritten from the file(s).")))
                return "User declined the change.";

            string result = "ok";
            await AcApp.DocumentManager.ExecuteInCommandContextAsync(async (o) =>
            {
                try
                {
                    var dir = toSource ? UpdateDirection.DataToSource : UpdateDirection.SourceToData;
                    var opt = toSource ? UpdateOption.ForceFullSourceUpdate : UpdateOption.None;
                    int tables = 0;
                    var errors = new List<string>();
                    using (var tr = doc.Database.TransactionManager.StartTransaction())
                    {
                        foreach (var (tb, _) in AllTables(doc.Database, tr).ToList())
                        {
                            var id = LinkOf(tb);
                            if (id == ObjectId.Null) continue;
                            string name = LinkName(tr, id);
                            if (only != null && !string.Equals(only, name, StringComparison.OrdinalIgnoreCase)) continue;
                            try
                            {
                                var dl = (DataLink)tr.GetObject(id, OpenMode.ForWrite);
                                dl.Update(dir, opt);
                                tb.UpgradeOpen();
                                tb.UpdateDataLink(dir, opt);
                                tb.GenerateLayout();
                                tables++;
                            }
                            catch (Exception ex) { errors.Add("'" + name + "' / table " + tb.Handle + ": " + ex.Message); }
                        }
                        tr.Commit();
                    }
                    doc.Editor.Regen();
                    result = tables + " linked table(s) updated " + (toSource ? "to" : "from") + " the source." +
                             (errors.Count > 0 ? " FAILED: " + string.Join("; ", errors) : "") +
                             (tables == 0 && errors.Count == 0 ? " (No table uses " + (only != null ? "data link '" + only + "'" : "a data link") + " - see get_data_links.)" : "");
                }
                catch (Exception ex) { result = "Error: " + ex.Message; }
                await Task.Yield();
            }, null);
            return result;
        }

        // ------------------------------------------------------------------ lengths

        private static string GetLengths(Document doc, JsonObject input)
        {
            string layerFilter = S(input, "layer");
            bool byType = B(input, "by_type", false), selection = B(input, "selection", false);
            var totals = new SortedDictionary<string, (int n, double len)>(StringComparer.OrdinalIgnoreCase);
            int skipped = 0;
            string units;

            using (doc.LockDocument())
            {
                IEnumerable<ObjectId> ids;
                if (selection)
                {
                    var psr = doc.Editor.SelectImplied();
                    if (psr.Status != PromptStatus.OK || psr.Value == null || psr.Value.Count == 0) return "Nothing is selected in AutoCAD.";
                    ids = psr.Value.GetObjectIds();
                }
                else ids = null;

                using (var tr = doc.Database.TransactionManager.StartTransaction())
                {
                    units = doc.Database.Insunits.ToString();
                    if (ids == null)
                        ids = ((BlockTableRecord)tr.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(doc.Database), OpenMode.ForRead)).Cast<ObjectId>().ToList();
                    foreach (ObjectId id in ids)
                    {
                        var curve = tr.GetObject(id, OpenMode.ForRead) as Curve;
                        if (curve == null || curve is Xline || curve is Ray) continue;
                        if (layerFilter != null && !Wild(curve.Layer, layerFilter)) continue;
                        double len;
                        try { len = curve.GetDistanceAtParameter(curve.EndParam) - curve.GetDistanceAtParameter(curve.StartParam); }
                        catch { skipped++; continue; }
                        string key = curve.Layer + (byType ? " | " + curve.GetType().Name : "");
                        totals.TryGetValue(key, out var t);
                        totals[key] = (t.n + 1, t.len + len);
                    }
                    tr.Commit();
                }
            }

            if (totals.Count == 0) return "No curves" + (layerFilter != null ? " on layers matching '" + layerFilter + "'" : "") + (selection ? " in the selection." : " in model space.");
            var sb = new StringBuilder();
            sb.Append("Curve lengths in drawing units (INSUNITS = ").Append(units).Append(")").Append(selection ? ", selected objects only" : ", model space").Append(":\n");
            sb.Append("layer").Append(byType ? " | type" : "").Append(" | curves | total length\n");
            foreach (var kv in totals) sb.Append(kv.Key).Append(" | ").Append(kv.Value.n).Append(" | ").Append(F(kv.Value.len)).Append('\n');
            sb.Append("TOTAL | ").Append(totals.Values.Sum(v => v.n)).Append(" | ").Append(F(totals.Values.Sum(v => v.len))).Append('\n');
            if (skipped > 0) sb.Append(skipped).Append(" curve(s) could not be measured.\n");
            return sb.ToString();
        }

        /// <summary>Case-insensitive match with * and ? wildcards.</summary>
        private static bool Wild(string text, string pattern)
        {
            string rx = "^" + System.Text.RegularExpressions.Regex.Escape(pattern.Trim()).Replace("\\*", ".*").Replace("\\?", ".") + "$";
            return System.Text.RegularExpressions.Regex.IsMatch(text ?? "", rx, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        // ------------------------------------------------------------------ schema + input helpers

        private static JsonObject Tool(string name, string desc, JsonObject props, params string[] required)
        {
            var req = new JsonArray();
            foreach (var r in required) req.Add(r);
            return new JsonObject
            {
                ["name"] = name, ["description"] = desc,
                ["input_schema"] = new JsonObject { ["type"] = "object", ["properties"] = props, ["required"] = req }
            };
        }

        private static JsonObject P(string type, string desc) => new JsonObject { ["type"] = type, ["description"] = desc };

        // Cells are declared as strings (the one type every provider's schema checker accepts); numbers passed as
        // JSON numbers or as clean numeric strings ("12", "3.5") are written as numbers - see Typed().
        private static JsonObject Grid(string desc) => new JsonObject
        {
            ["type"] = "array", ["description"] = desc,
            ["items"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } }
        };

        private static JsonObject Nums(string desc) => new JsonObject { ["type"] = "array", ["description"] = desc, ["items"] = new JsonObject { ["type"] = "number" } };
        private static JsonObject Ints(string desc) => new JsonObject { ["type"] = "array", ["description"] = desc, ["items"] = new JsonObject { ["type"] = "integer" } };

        private static JsonObject Span(string desc) => new JsonObject
        {
            ["type"] = "object", ["description"] = desc,
            ["properties"] = new JsonObject { ["at"] = P("integer", "0-based index."), ["count"] = P("integer", "How many (default 1).") },
            ["required"] = new JsonArray { "at" }
        };

        private static (int at, int count)? ReadSpan(JsonNode node)
        {
            if (!(node is JsonObject o) || I(o, "at") == null) return null;
            return (I(o, "at").Value, Math.Max(1, I(o, "count") ?? 1));
        }

        /// <summary>rows → cells: double for numbers, string for text, null for empty.</summary>
        private static List<List<object>> ReadGrid(JsonNode node, bool keepNulls = false)
        {
            var grid = new List<List<object>>();
            if (node is JsonValue jv && jv.TryGetValue(out string packed))     // some models send the array as a JSON string
                try { node = JsonNode.Parse(packed); } catch { }
            if (!(node is JsonArray rows)) return grid;
            foreach (var rn in rows)
            {
                var row = new List<object>();
                if (rn is JsonArray cells)
                    foreach (var cn in cells)
                    {
                        if (cn == null) { row.Add(null); continue; }
                        switch (cn.GetValueKind())
                        {
                            case JsonValueKind.Number: row.Add(cn.GetValue<double>()); break;
                            case JsonValueKind.True: row.Add("TRUE"); break;
                            case JsonValueKind.False: row.Add("FALSE"); break;
                            case JsonValueKind.String:
                                {
                                    string s = cn.GetValue<string>();
                                    row.Add(s.Length == 0 && !keepNulls ? null : Typed(s));
                                    break;
                                }
                            default: row.Add(cn.ToJsonString()); break;
                        }
                    }
                else if (rn != null) row.Add(Typed(rn.ToString()));
                grid.Add(row);
            }
            return grid;
        }

        /// <summary>
        /// "12" and "3.5" become numbers; "007", "5.10", "1,5", "1e3" and everything else stay text - only a
        /// string that is exactly how the number would be printed is a number.
        /// </summary>
        private static object Typed(string s)
        {
            if (s == null) return null;
            string t = s.Trim();
            if (t.Length == 0 || t.Length > 15) return s;
            if (double.TryParse(t, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double d) &&
                d.ToString("0.##########", CultureInfo.InvariantCulture) == t)
                return d;
            return s;
        }

        private static string Display(object v) => v is double d ? d.ToString("0.##########", CultureInfo.InvariantCulture) : v?.ToString() ?? "";

        private static List<double> ReadNumbers(JsonNode node)
        {
            if (!(node is JsonArray arr) || arr.Count == 0) return null;
            var list = new List<double>();
            foreach (var n in arr) { try { list.Add(n == null ? 0 : n.GetValue<double>()); } catch { list.Add(0); } }
            return list;
        }

        private static List<int> ReadInts(JsonNode node) => ReadNumbers(node)?.Select(d => (int)Math.Round(d)).ToList();

        private static int Clamp(int v, int lo, int hi) => Math.Max(lo, Math.Min(hi, v));
        private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        /// <summary>Trimmed string, null when missing or blank.</summary>
        private static string S(JsonObject o, string k)
        {
            string s = SRaw(o, k);
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }

        private static string SRaw(JsonObject o, string k)
        {
            var n = o?[k];
            if (n == null) return null;
            try { return n.GetValue<string>(); } catch { return n.ToString(); }
        }

        private static double? D(JsonObject o, string k)
        {
            var n = o?[k];
            if (n == null) return null;
            try { return n.GetValue<double>(); }
            catch { return double.TryParse(n.ToString().Trim('"').Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double d) ? d : (double?)null; }
        }

        private static int? I(JsonObject o, string k) { var d = D(o, k); return d == null ? (int?)null : (int)Math.Round(d.Value); }

        private static bool B(JsonObject o, string k, bool def)
        {
            var n = o?[k];
            if (n == null) return def;
            try { return n.GetValue<bool>(); } catch { return string.Equals(n.ToString().Trim('"'), "true", StringComparison.OrdinalIgnoreCase); }
        }
    }
}
