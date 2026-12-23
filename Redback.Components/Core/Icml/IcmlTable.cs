using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Redback.Components.Core.PyCompat;

namespace Redback.Components.Core.Icml
{
    /// <summary>
    /// Port of pyTableMaker.table: turns a JSON table (rows of cells) plus YAML options and CSS
    /// into an InDesign ICML snippet. Object attribute dictionaries mirror the Python __dict__s,
    /// because CSS selectors and the output templates read them directly.
    /// </summary>
    public sealed class IcmlTable
    {
        public const double MmToInd = 2.8346456692913387;

        private readonly Dictionary<string, object> _options;
        private readonly List<IcmlRule> _css;
        private readonly List<Dictionary<string, object>> _data;
        private readonly Dictionary<string, Dictionary<string, object>> _colourTable = new Dictionary<string, Dictionary<string, object>>();
        private readonly List<Dictionary<string, object>> _hBorders = new List<Dictionary<string, object>>();
        private readonly List<Dictionary<string, object>> _vBorders = new List<Dictionary<string, object>>();
        private readonly List<Dictionary<string, object>> _columns = new List<Dictionary<string, object>>();
        private readonly List<Dictionary<string, object>> _rows = new List<Dictionary<string, object>>();
        private readonly List<string> _cellStrings = new List<string>();
        private readonly object _headerCount = 0L;

        public int TableWidth { get; }
        public int TableHeight => _data.Count;

        /// <summary>Generate the ICML text (the original component's TA output).</summary>
        public static string Generate(object data, Dictionary<string, object> options, List<IcmlRule> css)
            => new IcmlTable(data, options, css).ToString();

        public IcmlTable(object data, Dictionary<string, object> options, List<IcmlRule> css)
        {
            var defaults = new Dictionary<string, object>
            {
                ["css"] = new List<object>(),
                ["variables"] = new Dictionary<string, object>(),
                ["columnWidths"] = new List<object> { 30L },
                ["columnWidthsRev"] = new List<object>(),
            };
            if (options != null) foreach (var kv in options) defaults[kv.Key] = kv.Value;
            var vars = defaults["variables"] as IDictionary<string, object> ?? new Dictionary<string, object>();
            DeepFormat(defaults, vars);
            _options = defaults;

            _css = css ?? new List<IcmlRule>();
            foreach (var rule in _css)
            {
                rule.Selector.FormatWith(vars);
                foreach (var key in rule.Style.Keys.ToList())
                    rule.Style[key] = DeepFormat(rule.Style[key], vars);
            }

            // quickRemoveRows (falls back to removing nothing if a row has no data.class)
            try { _data = QuickRemoveRows(data, _options.TryGetValue("removeClass", out var rc) ? new[] { rc } : new object[0]); }
            catch { _data = QuickRemoveRows(data, new object[0]); }

            TableWidth = _data.Count == 0 ? 0 : _data.Max(r => PyLen(r["value"]));

            // colour table: cell fills first, then CSS fills
            foreach (var row in _data)
                foreach (var c in PyIter(row["value"]))
                    if (c is IDictionary<string, object> cd && cd.TryGetValue("fill", out var fill)) AddColour(fill);
            foreach (var rule in _css)
                if (rule.Style.TryGetValue("fill", out var fill)) AddColour(fill);

            BuildColumnWidths();

            for (int y = 0; y <= TableHeight; y++)
                for (int x = 0; x < TableWidth; x++)
                    _hBorders.Add(MakeBorder(y, x + 0.5));
            for (int x = 0; x <= TableWidth; x++)
                for (int y = 0; y < TableHeight; y++)
                    _vBorders.Add(MakeBorder(y + 0.5, x));

            if (_options.TryGetValue("headerCount", out var hc)) _headerCount = hc;

            for (int x = 0; x < TableWidth; x++) _columns.Add(MakeColumn(x));
            for (int y = 0; y < TableHeight; y++) _rows.Add(MakeRow(y));

            for (int y = 0; y < _data.Count; y++)
            {
                int x = 0;
                foreach (var c in PyIter(_data[y]["value"]))
                    _cellStrings.Add(MakeCell(c, x++, y));
            }
        }

        // ------------------------------------------------------------------ setup

        private static object DeepFormat(object o, IDictionary<string, object> ctx)
        {
            switch (o)
            {
                case List<object> list:
                    for (int i = 0; i < list.Count; i++) list[i] = DeepFormat(list[i], ctx);
                    return list;
                case Dictionary<string, object> dict:
                    foreach (var k in dict.Keys.ToList()) dict[k] = DeepFormat(dict[k], ctx);
                    return dict;
                case string s:
                    try { return PyFormat.Format(s, null, ctx); } catch { return s; }
                default:
                    return o;
            }
        }

        private static List<Dictionary<string, object>> QuickRemoveRows(object data, object[] classes)
        {
            var output = new List<Dictionary<string, object>>();
            foreach (var r0 in PyIter(data))
            {
                var r = r0 as Dictionary<string, object>
                        ?? new Dictionary<string, object> { ["value"] = r0, ["data"] = new Dictionary<string, object> { ["class"] = new List<object>() } };
                bool skip = false;
                foreach (var c in classes)
                {
                    var rowClass = ((IDictionary<string, object>)r["data"])["class"];
                    if (IcmlCss.PyIn(c, rowClass)) skip = true;
                }
                if (!skip) output.Add(r);
            }
            return output;
        }

        private void AddColour(object fill)
        {
            if (!(fill is string key)) throw new InvalidOperationException("fill colours must be hex strings");
            if (_colourTable.ContainsKey(key)) return;
            var rgb = HexToRgb(key);
            _colourTable[key] = new Dictionary<string, object>
            {
                ["id"] = "GenColour" + _colourTable.Count,
                ["code"] = rgb,
                ["codeString"] = string.Join(" ", rgb),
            };
        }

        private static long[] HexToRgb(string hex)
        {
            hex = hex.Replace("#", "");
            return new[]
            {
                Convert.ToInt64(hex.Substring(0, 2), 16),
                Convert.ToInt64(hex.Substring(2, 2), 16),
                Convert.ToInt64(hex.Substring(4, 2), 16),
            };
        }

        private void BuildColumnWidths()
        {
            var widths = AsList(_options["columnWidths"]);
            object last = widths.Count > 0 ? widths[widths.Count - 1] : 30L;
            var built = Enumerable.Repeat(last, TableWidth).ToList();
            for (int i = 0; i < widths.Count && i < built.Count; i++) built[i] = widths[i];
            var rev = AsList(_options["columnWidthsRev"]);
            for (int i = 0; i < rev.Count && i < built.Count; i++) built[built.Count - 1 - i] = rev[i];
            _options["columnWidths"] = built;
        }

        private static List<object> AsList(object o) => o as List<object> ?? (o == null ? new List<object>() : new List<object> { o });

        // ------------------------------------------------------------------ CSS

        private Dictionary<string, object> ApplyCss(IcmlTarget target, Dictionary<string, object> self)
        {
            var outStyles = new Dictionary<string, object>();
            foreach (var rule in _css)
                if (rule.Selector.Matches(target, self))
                    foreach (var kv in rule.Style) outStyles[kv.Key] = kv.Value;

            foreach (var k in outStyles.Keys.ToList())
            {
                string lk = k.ToLowerInvariant();
                if ((lk.Contains("width") || lk.Contains("height")) && PyText.IsNumber(outStyles[k]))
                    outStyles[k] = PyText.ToDouble(outStyles[k]) * MmToInd;
            }
            foreach (var kv in self) outStyles[kv.Key] = kv.Value;
            return outStyles;
        }

        // ------------------------------------------------------------------ parts

        private Dictionary<string, object> MakeBorder(object yPos, object xPos)
        {
            var b = new Dictionary<string, object>
            {
                ["yPos"] = yPos,
                ["xPos"] = xPos,
                ["xPosRev"] = Sub(Sub(xPos, TableWidth), 1),
                ["yPosRev"] = Sub(Sub(yPos, TableHeight), 1),
                ["colour"] = "Black",
            };
            b["cssChanges"] = ApplyCss(IcmlTarget.Border, b);
            return b;
        }

        private Dictionary<string, object> MakeColumn(int x)
        {
            var c = new Dictionary<string, object>
            {
                ["table"] = this,
                ["xPos"] = (long)x,
                ["xPosRev"] = (long)(x - TableWidth),
                ["prop"] = new Dictionary<string, object>(),
            };
            if (x == TableWidth - 1) c["xPosName"] = "last";
            if (x == 0) c["xPosName"] = "first";
            var widths = (List<object>)_options["columnWidths"];
            c["columnWidth"] = PyText.ToDouble(widths[Math.Min(x, widths.Count - 1)]) * MmToInd;
            c["cssChanges"] = ApplyCss(IcmlTarget.Element, c);
            return c;
        }

        private string ColumnString(Dictionary<string, object> col)
        {
            var ctx = new Dictionary<string, object> { ["columnWidth"] = 30L, ["xPos"] = col["xPos"] };
            ctx["columnWidth"] = col["columnWidth"];
            foreach (var kv in (Dictionary<string, object>)col["cssChanges"]) ctx[kv.Key] = kv.Value;
            foreach (var k in ctx.Keys.ToList()) if (ctx[k] == null) ctx[k] = "";
            return PyFormat.Format(IcmlTemplates.Column, null, ctx);
        }

        private Dictionary<string, object> MakeRow(int y)
        {
            var r = new Dictionary<string, object>
            {
                ["table"] = this,
                ["yPos"] = (long)y,
                ["yPosRev"] = (long)(y - TableHeight),
                ["prop"] = new Dictionary<string, object>(),
                ["rowHeight"] = 5 * MmToInd,
            };
            if (y == TableWidth - 1) r["yPosName"] = "last"; // (sic) the original compares with the width
            if (y == 0) r["yPosName"] = "first";
            if (_options.TryGetValue("rowHeights", out var rh))
            {
                var heights = AsList(rh);
                r["rowHeight"] = PyText.ToDouble(heights[Math.Min(y, heights.Count - 1)]) * MmToInd;
            }
            r["cssChanges"] = ApplyCss(IcmlTarget.Element, r);
            return r;
        }

        private string RowString(Dictionary<string, object> row)
        {
            var ctx = new Dictionary<string, object> { ["rowHeight"] = row["rowHeight"], ["yPos"] = row["yPos"] };
            foreach (var kv in (Dictionary<string, object>)row["cssChanges"]) ctx[kv.Key] = kv.Value;
            return PyFormat.Format(IcmlTemplates.Row, null, ctx);
        }

        private string MakeCell(object data, int x, int y)
        {
            if (data is string js)
            {
                try { data = PyText.ParseJson(js); } catch { }
            }
            var src = data as Dictionary<string, object> ?? new Dictionary<string, object> { ["value"] = data };

            var self = new Dictionary<string, object>
            {
                ["parentTable"] = this,
                ["hMerge"] = 1L,
                ["xPos"] = (long)x,
                ["yPos"] = (long)y,
                ["xPosRev"] = (long)(x - TableWidth),
                ["yPosRev"] = (long)(y - TableHeight),
            };
            foreach (var kv in src) self[kv.Key] = kv.Value;
            if (x == TableWidth - 1) self["xPosName"] = "last";
            if (y == TableHeight - 1) self["yPosName"] = "last";
            if (!self.ContainsKey("value")) self["value"] = "";

            var cssChanges = ApplyCss(IcmlTarget.Element, self);
            var context = CellContext(self, cssChanges);
            return CellString(context);
        }

        private Dictionary<string, object> CellContext(Dictionary<string, object> self, Dictionary<string, object> cssChanges)
        {
            var ctx = new Dictionary<string, object>
            {
                ["xPos"] = self["xPos"], ["yPos"] = self["yPos"],
                ["content"] = "", ["extra"] = "",
                ["paragraphStyle"] = "$ID/NormalParagraphStyle", ["cellStyle"] = "[None]",
                ["hAlignment"] = null,
                ["fill"] = null, ["cellTint"] = null,
                ["fillString"] = "", ["cellTintString"] = "",
                ["characterStyle"] = "$ID/[No character style]",
                ["characterColour"] = null, ["characterColourString"] = "", ["characterColourEscape"] = "",
                ["borderLeft"] = null, ["borderRight"] = null, ["borderTop"] = null, ["borderBottom"] = null,
                ["borderString"] = "",
                ["hMerge"] = 1L, ["vMerge"] = 1L,
                ["displayTemplate"] = "{}",
                ["cellType"] = "TextTypeCell",
            };
            ctx["cellWidth"] = _columns[PyIndex(self["xPos"], _columns.Count)]["columnWidth"];
            ctx["cellHeight"] = _rows[PyIndex(self["yPos"], _rows.Count)]["rowHeight"];

            object sx = self["xPos"], sy = self["yPos"];
            ctx["borderTop"] = BorderWeight(_hBorders, sy, Add(sx, 0.5)) ?? ctx["borderTop"];
            ctx["borderBottom"] = BorderWeight(_hBorders, Add(sy, 1L), Add(sx, 0.5)) ?? ctx["borderBottom"];
            ctx["borderLeft"] = BorderWeight(_vBorders, Add(sy, 0.5), sx) ?? ctx["borderLeft"];
            ctx["borderRight"] = BorderWeight(_vBorders, Add(sy, 0.5), Add(sx, 1L)) ?? ctx["borderRight"];

            ctx["content"] = self["value"];
            foreach (var kv in cssChanges) ctx[kv.Key] = kv.Value;

            ctx["paragraphStyle"] = PyText.Str(ctx["paragraphStyle"]).Replace(":", "%3a");
            if (ctx["displayTemplate"] is string tpl)
            {
                try { ctx["content"] = PyFormat.Format(tpl, new List<object> { ctx["content"] }, new Dictionary<string, object>()); }
                catch { }
            }

            if (PyText.Truthy(ctx["hAlignment"]))
                ctx["hAlignment"] = "Justification=\"" + PyText.Str(ctx["hAlignment"]) + "\"";
            if (PyText.Truthy(ctx["fill"]) && ctx["fill"] is string fill && _colourTable.TryGetValue(fill, out var colour))
                ctx["fillString"] = "FillColor=\"Color/" + colour["id"] + "\"";

            if (ctx.ContainsKey("image"))
            {
                ctx["cellType"] = "GraphicTypeCell";
                ctx["content"] = "";
                if (ctx.TryGetValue("imageHeight", out var ih) && PyText.IsNumber(ih))
                    ctx["cellHeight"] = PyText.ToDouble(ih) * MmToInd;
                ctx["extra"] = PyFormat.Format(IcmlTemplates.Image, null, ctx);
            }

            foreach (var k in ctx.Keys.ToList()) if (ctx[k] == null) ctx[k] = "";

            // XML-escape the content. (The original escaped quotes before '&', which double-escaped
            // them to "&amp;apos;" / "&amp;quot;"; '&' now goes first.)
            ctx["content"] = PyText.Str(ctx["content"])
                .Replace("&", "&amp;").Replace("'", "&apos;").Replace("\"", "&quot;")
                .Replace("<", "&lt;").Replace(">", "&gt;");
            return ctx;
        }

        private static object BorderWeight(List<Dictionary<string, object>> borders, object yPos, object xPos)
        {
            var b = borders.FirstOrDefault(i => PyText.Eq(i["yPos"], yPos) && PyText.Eq(i["xPos"], xPos));
            if (b == null) return null;
            return ((Dictionary<string, object>)b["cssChanges"]).TryGetValue("weight", out var w) ? w : null;
        }

        private static readonly (string key, string attr)[] BorderAttrs =
        {
            ("borderLeft", "LeftEdgeStrokeWeight"), ("borderRight", "RightEdgeStrokeWeight"),
            ("borderTop", "TopEdgeStrokeWeight"), ("borderBottom", "BottomEdgeStrokeWeight"),
        };

        private static string CellString(Dictionary<string, object> ctx)
        {
            var bs = new StringBuilder();
            foreach (var (key, attr) in BorderAttrs)
            {
                var v = ctx[key];
                if (PyText.Truthy(v) || PyText.Eq(v, 0L))
                    bs.Append(attr).Append("=\"").Append(PyFormat.FormatValue(v, "")).Append("\" ");
            }
            ctx["borderString"] = bs.ToString();

            string one = PyFormat.Format(IcmlTemplates.Cell, null, ctx);
            var sb = new StringBuilder(one);
            int merge = PyText.IsNumber(ctx["hMerge"]) ? (int)PyText.ToDouble(ctx["hMerge"]) : 1;
            for (int r = 0; r < merge - 1; r++) sb.Append(one);
            return sb.ToString();
        }

        // ------------------------------------------------------------------ output

        public override string ToString()
        {
            var para = new List<string>();
            var chara = new List<string>();
            var cell = new List<string>();
            var table = new List<string>();
            foreach (var rule in _css)
            {
                foreach (var kv in rule.Style)
                {
                    var name = new Dictionary<string, object> { ["name"] = kv.Value };
                    switch (kv.Key)
                    {
                        case "paragraphStyle": para.Add(PyFormat.Format(IcmlTemplates.ParagraphStyle, null, name)); break;
                        case "characterStyle": chara.Add(PyFormat.Format(IcmlTemplates.CharacterStyle, null, name)); break;
                        case "cellStyle": cell.Add(PyFormat.Format(IcmlTemplates.CellStyle, null, name)); break;
                        case "tableStyle": table.Add(PyFormat.Format(IcmlTemplates.TableStyle, null, name)); break;
                    }
                }
            }

            var colours = _colourTable.Values.Select(c => PyFormat.Format(IcmlTemplates.Colour, null, c));

            var tableStart = PyFormat.Format(IcmlTemplates.TableStart, null, new Dictionary<string, object>
            {
                ["tableHeight"] = Sub(TableHeight, _headerCount),
                ["tableWidth"] = (long)TableWidth,
                ["headerCount"] = _headerCount,
            });

            var ctx = new Dictionary<string, object>
            {
                ["tableStartString"] = tableStart,
                ["cells"] = string.Join("\n", _cellStrings),
                ["columns"] = string.Join("\n", _columns.Select(ColumnString)),
                ["rows"] = string.Join("\n", _rows.Select(RowString)),
                ["parastyles"] = string.Join("\n", para),
                ["charastyles"] = string.Join("\n", chara),
                ["cellstyles"] = string.Join("\n", cell),
                ["tablestyles"] = string.Join("\n", table),
                ["colours"] = string.Join("\n", colours),
            };
            return PyFormat.Format(IcmlTemplates.Document, null, ctx);
        }

        // ------------------------------------------------------------------ python helpers

        private static object Add(object a, object b)
        {
            if ((a is long || a is int || a is bool) && (b is long || b is int || b is bool))
                return (long)PyText.ToDouble(a) + (long)PyText.ToDouble(b);
            return PyText.ToDouble(a) + PyText.ToDouble(b);
        }

        private static object Sub(object a, object b)
        {
            if ((a is long || a is int || a is bool) && (b is long || b is int || b is bool))
                return (long)PyText.ToDouble(a) - (long)PyText.ToDouble(b);
            return PyText.ToDouble(a) - PyText.ToDouble(b);
        }

        private static int PyIndex(object index, int count)
        {
            int i = (int)PyText.ToDouble(index);
            if (i < 0) i += count;
            if (i < 0 || i >= count) throw new IndexOutOfRangeException("list index out of range");
            return i;
        }

        private static int PyLen(object o)
        {
            switch (o)
            {
                case string s: return s.Length;
                case ICollection c: return c.Count;
                default: throw new InvalidOperationException("object has no len()");
            }
        }

        private static IEnumerable<object> PyIter(object o)
        {
            switch (o)
            {
                case string s: return s.Select(ch => (object)ch.ToString());
                case IDictionary<string, object> d: return d.Keys;
                case IEnumerable e: return e.Cast<object>();
                default: throw new InvalidOperationException("object is not iterable");
            }
        }
    }

    /// <summary>The ICML text templates, copied verbatim from pyTableMaker and embedded as resources.</summary>
    internal static class IcmlTemplates
    {
        public static readonly string Document = Load("IcmlDocument.txt");
        public static readonly string Cell = Load("IcmlCell.txt");
        public static readonly string Image = Load("IcmlImage.txt");
        public static readonly string Colour = Load("IcmlColour.txt");
        public static readonly string ParagraphStyle = Load("IcmlParagraphStyle.txt");
        public static readonly string CharacterStyle = Load("IcmlCharacterStyle.txt");
        public static readonly string CellStyle = Load("IcmlCellStyle.txt");
        public static readonly string TableStyle = Load("IcmlTableStyle.txt");
        public static readonly string Column = Load("IcmlColumn.txt");
        public static readonly string Row = Load("IcmlRow.txt");
        public static readonly string TableStart = Load("IcmlTableStart.txt");

        private static string Load(string name)
        {
            using (var s = typeof(IcmlTemplates).Assembly.GetManifestResourceStream("Redback.Icml." + name))
            {
                if (s == null) throw new FileNotFoundException("Missing embedded template " + name);
                using (var r = new StreamReader(s, Encoding.UTF8))
                    return r.ReadToEnd().Replace("\r\n", "\n"); // git may check these out with CRLF
            }
        }
    }
}
