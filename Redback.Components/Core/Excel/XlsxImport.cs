using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Redback.Components.Core.PyCompat;

namespace Redback.Components.Core.Excel
{
    /// <summary>
    /// Port of the Import Excel script (openpyxl read_only + data_only). Reads every sheet as a
    /// list of rows from A1 to the sheet's dimension, with cached formula values, then json.dumps
    /// each sheet. Falls back to a running Excel instance (COM) if the file cannot be opened.
    /// </summary>
    public static class XlsxImport
    {
        private static readonly CultureInfo CI = CultureInfo.InvariantCulture;
        private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private static readonly XNamespace PkgRel = "http://schemas.openxmlformats.org/package/2006/relationships";

        public sealed class Result
        {
            public List<string> Sheets = new List<string>();
            public List<string> Data = new List<string>();
        }

        public static Result Read(string path)
        {
            Stream stream;
            try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            catch (IOException) when (File.Exists(path)) { return ReadViaExcel(path); }
            catch (UnauthorizedAccessException) when (File.Exists(path)) { return ReadViaExcel(path); }

            using (stream)
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
                return ReadZip(zip);
        }

        // ------------------------------------------------------------------ xlsx

        private static Result ReadZip(ZipArchive zip)
        {
            var result = new Result();
            var wb = LoadXml(zip, "xl/workbook.xml") ?? throw new InvalidDataException("Not an .xlsx workbook");
            bool date1904 = (string)wb.Root.Element(Main + "workbookPr")?.Attribute("date1904") is string d19 && (d19 == "1" || d19 == "true");

            var rels = new Dictionary<string, string>();
            var relDoc = LoadXml(zip, "xl/_rels/workbook.xml.rels");
            if (relDoc != null)
                foreach (var r in relDoc.Root.Elements(PkgRel + "Relationship"))
                    rels[(string)r.Attribute("Id")] = (string)r.Attribute("Target");

            var shared = ReadSharedStrings(zip);
            var dateStyles = ReadDateStyles(zip);

            foreach (var sheet in wb.Root.Element(Main + "sheets")?.Elements(Main + "sheet") ?? Enumerable.Empty<XElement>())
            {
                string name = (string)sheet.Attribute("name");
                string rid = (string)sheet.Attribute(Rel + "id");
                if (rid == null || !rels.TryGetValue(rid, out var target)) continue;
                result.Sheets.Add(name);
                string entry = target.StartsWith("/") ? target.TrimStart('/') : "xl/" + target;
                var rows = ReadSheet(zip, entry, shared, dateStyles, date1904);
                result.Data.Add(PyText.JsonDumps(rows));
            }
            return result;
        }

        private static XDocument LoadXml(ZipArchive zip, string entryName)
        {
            var entry = zip.GetEntry(entryName) ?? zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, entryName, StringComparison.OrdinalIgnoreCase));
            if (entry == null) return null;
            using (var s = entry.Open()) return XDocument.Load(s);
        }

        private static List<string> ReadSharedStrings(ZipArchive zip)
        {
            var list = new List<string>();
            var doc = LoadXml(zip, "xl/sharedStrings.xml");
            if (doc == null) return list;
            foreach (var si in doc.Root.Elements(Main + "si")) list.Add(InlineText(si));
            return list;
        }

        /// <summary>Text of an &lt;si&gt;/&lt;is&gt;: plain &lt;t&gt; or rich-text runs, ignoring phonetic runs.</summary>
        private static string InlineText(XElement si)
        {
            var t = si.Element(Main + "t");
            if (t != null) return t.Value;
            return string.Concat(si.Elements(Main + "r").Select(r => r.Element(Main + "t")?.Value ?? ""));
        }

        private static readonly HashSet<int> BuiltinDateFormats = new HashSet<int> { 14, 15, 16, 17, 18, 19, 20, 21, 22, 45, 46, 47 };
        private static readonly Regex StripRe = new Regex("\\[(?!hh?\\]|mm?\\]|ss?\\])[^\\]]*\\]|\"[^\"]*\"|\\\\.");
        private static readonly Regex DateCharRe = new Regex("(?<![_\\\\])[dmhysDMHYS]");

        private static HashSet<int> ReadDateStyles(ZipArchive zip)
        {
            var dates = new HashSet<int>();
            var doc = LoadXml(zip, "xl/styles.xml");
            if (doc == null) return dates;
            var custom = new Dictionary<int, string>();
            foreach (var nf in doc.Root.Element(Main + "numFmts")?.Elements(Main + "numFmt") ?? Enumerable.Empty<XElement>())
                custom[(int)nf.Attribute("numFmtId")] = (string)nf.Attribute("formatCode");
            int index = 0;
            foreach (var xf in doc.Root.Element(Main + "cellXfs")?.Elements(Main + "xf") ?? Enumerable.Empty<XElement>())
            {
                int id = (int?)xf.Attribute("numFmtId") ?? 0;
                bool isDate = custom.TryGetValue(id, out var code)
                    ? DateCharRe.IsMatch(StripRe.Replace(code.Split(';')[0], ""))
                    : BuiltinDateFormats.Contains(id);
                if (isDate) dates.Add(index);
                index++;
            }
            return dates;
        }

        private static List<object> ReadSheet(ZipArchive zip, string entry, List<string> shared, HashSet<int> dateStyles, bool date1904)
        {
            var doc = LoadXml(zip, entry);
            var cells = new Dictionary<(int row, int col), object>();
            int maxRow = 0, maxCol = 0;
            if (doc == null) return new List<object>();

            int rowCursor = 0;
            foreach (var row in doc.Root.Element(Main + "sheetData")?.Elements(Main + "row") ?? Enumerable.Empty<XElement>())
            {
                int r = (int?)row.Attribute("r") ?? rowCursor + 1;
                rowCursor = r;
                int colCursor = 0;
                foreach (var c in row.Elements(Main + "c"))
                {
                    int col = colCursor + 1;
                    var reference = (string)c.Attribute("r");
                    if (reference != null) ParseRef(reference, out _, out col);
                    colCursor = col;
                    var value = CellValue(c, shared, dateStyles, date1904);
                    cells[(r, col)] = value;
                    maxRow = Math.Max(maxRow, r);
                    maxCol = Math.Max(maxCol, col);
                }
            }

            // openpyxl sizes the sheet from <dimension ref="A1:E10"> when it is present.
            var dim = (string)doc.Root.Element(Main + "dimension")?.Attribute("ref");
            if (dim != null)
            {
                var last = dim.Split(':').Last();
                if (ParseRef(last, out int dr, out int dc)) { maxRow = dr; maxCol = dc; }
            }

            var rows = new List<object>();
            for (int r = 1; r <= maxRow; r++)
            {
                var line = new List<object>();
                for (int c = 1; c <= maxCol; c++) line.Add(cells.TryGetValue((r, c), out var v) ? v : null);
                rows.Add(line);
            }
            return rows;
        }

        private static object CellValue(XElement c, List<string> shared, HashSet<int> dateStyles, bool date1904)
        {
            string type = (string)c.Attribute("t") ?? "n";
            if (type == "inlineStr")
            {
                var isEl = c.Element(Main + "is");
                return isEl == null ? null : InlineText(isEl);
            }
            var vEl = c.Element(Main + "v");
            if (vEl == null) return null;
            string v = vEl.Value;
            switch (type)
            {
                case "s": return int.TryParse(v, NumberStyles.Integer, CI, out int si) && si < shared.Count ? shared[si] : null;
                case "str": case "e": return v;
                case "b": return v == "1" || v == "true";
                case "d": return DateTime.TryParse(v, CI, DateTimeStyles.RoundtripKind, out var dt) ? (object)dt : v;
            }
            // numbers: openpyxl gives int unless the text has '.', 'e' or 'E'
            object num;
            if (v.IndexOfAny(new[] { '.', 'e', 'E' }) < 0 && long.TryParse(v, NumberStyles.Integer, CI, out long lv)) num = lv;
            else if (double.TryParse(v, NumberStyles.Float, CI, out double dv)) num = dv;
            else return v;

            int style = (int?)c.Attribute("s") ?? 0;
            if (dateStyles.Contains(style))
            {
                double serial = PyText.ToDouble(num);
                try { return FromSerial(serial, date1904); } catch { }
            }
            return num;
        }

        private static DateTime FromSerial(double serial, bool date1904)
        {
            var epoch = date1904 ? new DateTime(1904, 1, 1) : new DateTime(1899, 12, 30);
            if (!date1904 && serial < 60) serial += 1; // Excel's fictitious 1900-02-29
            return epoch.AddDays(serial);
        }

        private static bool ParseRef(string reference, out int row, out int col)
        {
            row = 0; col = 0;
            int i = 0;
            reference = reference.Replace("$", "");
            while (i < reference.Length && char.IsLetter(reference[i]))
            {
                col = col * 26 + (char.ToUpperInvariant(reference[i]) - 'A' + 1);
                i++;
            }
            return i > 0 && int.TryParse(reference.Substring(i), NumberStyles.Integer, CI, out row);
        }

        // ------------------------------------------------------------------ COM fallback

        /// <summary>The original fell back to Excel itself (pywin32) when the file was locked.</summary>
        private static Result ReadViaExcel(string path)
        {
            dynamic app = GetActiveObject("Excel.Application")
                          ?? throw new IOException("The file is locked and no running Excel instance was found: " + path);
            dynamic workbook = app.Workbooks.Open(path);
            var result = new Result();
            foreach (dynamic sheet in workbook.Sheets) result.Sheets.Add((string)sheet.Name);
            foreach (var name in result.Sheets)
            {
                dynamic sheet = workbook.Sheets(name);
                object value = sheet.UsedRange.Value;
                var rows = new List<object>();
                if (value is object[,] grid)
                {
                    for (int r = grid.GetLowerBound(0); r <= grid.GetUpperBound(0); r++)
                    {
                        var line = new List<object>();
                        for (int c = grid.GetLowerBound(1); c <= grid.GetUpperBound(1); c++) line.Add(ComValue(grid[r, c]));
                        rows.Add(line);
                    }
                }
                else rows.Add(new List<object> { ComValue(value) });
                result.Data.Add(PyText.JsonDumps(rows));
            }
            return result;
        }

        private static object ComValue(object v)
        {
            switch (v)
            {
                case null: return null;
                case double d: return d;
                case int i: return (double)i;
                case decimal m: return (double)m;
                case bool b: return b;
                case DateTime dt: return dt;
                case string s: return s;
                default: return v.ToString();
            }
        }

        [DllImport("ole32.dll")]
        private static extern int CLSIDFromProgID([MarshalAs(UnmanagedType.LPWStr)] string progId, out Guid clsid);

        [DllImport("oleaut32.dll")]
        private static extern int GetActiveObject(ref Guid clsid, IntPtr reserved, [MarshalAs(UnmanagedType.IUnknown)] out object obj);

        private static object GetActiveObject(string progId)
        {
            if (CLSIDFromProgID(progId, out var clsid) != 0) return null;
            return GetActiveObject(ref clsid, IntPtr.Zero, out var obj) == 0 ? obj : null;
        }
    }
}
