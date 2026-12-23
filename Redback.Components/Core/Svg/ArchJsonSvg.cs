using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Redback.Components.Core.PyCompat;

namespace Redback.Components.Core.SvgGen
{
    /// <summary>
    /// Port of the SVG Generator script (IronPython 2): converts ArchiJSON FeatureCollections into
    /// SVG text. Number formatting follows IronPython 2 (str(float) = 12 significant digits,
    /// '/' is true division) so the output matches the original byte for byte.
    /// </summary>
    public sealed class ArchJsonSvg
    {
        /// <summary>Maps a world point to layout-plane space: (s, t, height).</summary>
        public delegate double[] RemapFn(double x, double y, double z);

        /// <summary>
        /// Builds the image plane from origin + x/y axes, transforms it from the layout plane to the
        /// world XY plane and returns {XAxis.X, YAxis.X, XAxis.Y, YAxis.Y}.
        /// </summary>
        public delegate double[] ImageAxesFn(double[] origin, double[] xAxis, double[] yAxis);

        private readonly RemapFn _remap;
        private readonly ImageAxesFn _imageAxes;
        private readonly object _scale;
        private readonly List<string> _objects = new List<string>();

        /// <summary>Recoverable problems (the original's LOG output).</summary>
        public List<string> Log { get; } = new List<string>();

        public static readonly double[][] DefaultPlane = { new[] { 0.0, 0, 0 }, new[] { 1.0, 0, 0 }, new[] { 0.0, 1, 0 } };

        private ArchJsonSvg(object scale, RemapFn remap, ImageAxesFn imageAxes)
        {
            _scale = scale;
            _remap = remap;
            _imageAxes = imageAxes;
        }

        /// <summary>Layout parsed from the LA input (defaults when null/empty).</summary>
        public sealed class Layout
        {
            public double[][] Plane = DefaultPlane;
            public object PageWidth = 420L, PageHeight = 297L;
            public object Scale = 1.0;

            public static Layout Parse(string json)
            {
                var l = new Layout();
                if (string.IsNullOrEmpty(json)) return l;
                var d = (IDictionary<string, object>)PyText.ParseJson(json);
                var plane = (IList)d["plane"];
                l.Plane = plane.Cast<IList>().Select(v => v.Cast<object>().Select(PyText.ToDouble).ToArray()).ToArray();
                var page = (IList)d["page"];
                l.PageWidth = page[0];
                l.PageHeight = page[1];
                l.Scale = d["scale"];
                return l;
            }
        }

        /// <summary>Returns the SVG as lines (the original output), or throws if the original would have output None.</summary>
        public static List<string> Generate(IList<object> archJson, Layout layout, IList<string> css,
                                            RemapFn remap, ImageAxesFn imageAxes, List<string> log = null)
        {
            var gen = new ArchJsonSvg(layout.Scale, remap, imageAxes);
            try
            {
                foreach (var item in archJson)
                {
                    var i = (IDictionary<string, object>)(item is string s ? PyText.ParseJson(s) : item);
                    if (PyText.Truthy(i["type"]))
                    {
                        string type = (string)i["type"];
                        if (type == "FeatureCollection") gen.FeatureCollection(i);
                        else if (type == "Feature") { }
                        else throw new InvalidOperationException(type + "() takes at least 2 arguments (1 given)");
                    }
                    else
                    {
                        var g = (IDictionary<string, object>)i["geometry"];
                        throw new InvalidOperationException(Str(g["type"]) + "() takes at least 2 arguments (1 given)");
                    }
                }

                var cssLines = css == null || css.Count == 0 ? new List<string> { null } : css.ToList();
                if (cssLines.Count == 1 && cssLines[0] == null) cssLines = new List<string> { "" };

                string svg =
                    "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
                    "    <!-- Generator: Grasshopper 1.0.0, Redback Plugin. SVG Version: 6.00 Build 0) Made by Andrew Butler at Cox Architecture -->\n" +
                    "    <!DOCTYPE svg PUBLIC \"-//W3C//DTD SVG 1.1//EN\" \"http://www.w3.org/Graphics/SVG/1.1/DTD/svg11.dtd\">\n" +
                    "    <svg version=\"1.1\" xmlns=\"http://www.w3.org/2000/svg\" xmlns:xlink=\"http://www.w3.org/1999/xlink\" x=\"0px\" y=\"0px\"\n" +
                    "    width=\"" + Str(layout.PageWidth) + "mm\" height=\"" + Str(layout.PageHeight) + "mm\" viewBox=\"0 0 " + Str(layout.PageWidth) + " " + Str(layout.PageHeight) + "\" xml:space=\"preserve\">\n" +
                    "    <style type=\"text/css\">\n" +
                    "    " + string.Join("\n", cssLines.Select(c => c ?? throw new InvalidOperationException("sequence item: expected string, NoneType found"))) + "\n" +
                    "    </style>\n" +
                    "    " + string.Join("\n", gen._objects) + "\n" +
                    "    </svg>";
                return svg.Split('\n').ToList();
            }
            finally
            {
                log?.AddRange(gen.Log);
            }
        }

        // ------------------------------------------------------------------ dispatch

        private delegate string GeometryFn(IList<object> o, IDictionary<string, object> props, bool collection);

        private GeometryFn Lookup(string type, bool collection)
        {
            switch (type)
            {
                case "Circle": return Circle;
                case "Arc": return Arc;
                case "Polyline": return Polyline;
                case "Spline": return (o, p, c) => Spline(o, p, null);
                case "PolyCurve": return (o, p, c) => PolyCurve(o, p);
                case "Line": return Line;
                case "CurveCollection" when !collection: return (o, p, c) => CurveCollection(o, p);
                case "Text" when !collection: return (o, p, c) => Text(o, p);
                case "Image" when !collection: return (o, p, c) => Image(o, p);
                case "CurveCollection": case "Text": case "Image": case "FeatureCollection": case "Feature":
                    throw new InvalidOperationException(type + "() got an unexpected keyword argument 'collection'");
                default:
                    throw new KeyNotFoundException(type);
            }
        }

        private void FeatureCollection(IDictionary<string, object> o)
        {
            foreach (var f in (IList)o["features"])
            {
                var feature = (IDictionary<string, object>)f;
                string type = Str(((IDictionary<string, object>)feature["geometry"])["type"]);
                if (type == "Feature" || type == "FeatureCollection")
                    throw new InvalidOperationException(type + "() takes exactly 1 argument (2 given)");
                var props = feature.TryGetValue("properties", out var p) && p is IDictionary<string, object> pd ? pd : new Dictionary<string, object>();
                var result = Lookup(type, false)(new List<object> { feature }, props, false);
                // A failed Text/Image returned None in the original, which then broke "\n".join -> no SVG.
                _objects.Add(result ?? throw new InvalidOperationException("sequence item: expected string, NoneType found"));
            }
        }

        // ------------------------------------------------------------------ numbers

        private static readonly CultureInfo CI = CultureInfo.InvariantCulture;

        /// <summary>IronPython 2 str().</summary>
        private static string Str(object o) => PyText.Str2(o);

        private static string F2(object o) => PyText.FormatF(PyText.ToDouble(o), 2);

        /// <summary>
        /// '%.2f' for the value at position <paramref name="index"/> of a multi-value '%' format.
        /// Rhino's IronPython drops the minus sign of a value that rounds to zero unless it is the
        /// first value in the tuple ("%.2f %.2f" % (-0.0, -0.0) == "-0.00 0.00"); reproduced here.
        /// </summary>
        private static string F2At(object o, int index)
        {
            string s = F2(o);
            if (index > 0 && s.StartsWith("-", StringComparison.Ordinal) && s.Skip(1).All(c => c == '0' || c == '.')) s = s.Substring(1);
            return s;
        }

        /// <summary>'/' as Rhino 8's IronPython runs it: true division (30/100 = 0.3, verified against the original).</summary>
        private static object Div(object a, object b) => PyText.ToDouble(a) / PyText.ToDouble(b);

        private static object Mul(object a, object b) =>
            IsInt(a) && IsInt(b) ? (object)((long)PyText.ToDouble(a) * (long)PyText.ToDouble(b)) : PyText.ToDouble(a) * PyText.ToDouble(b);

        private static object AddN(object a, object b) =>
            IsInt(a) && IsInt(b) ? (object)((long)PyText.ToDouble(a) + (long)PyText.ToDouble(b)) : PyText.ToDouble(a) + PyText.ToDouble(b);

        private static object Neg(object a) => IsInt(a) ? (object)(-(long)PyText.ToDouble(a)) : -PyText.ToDouble(a);

        private static bool IsInt(object o) => o is long || o is int || o is bool;

        private static double D(object o) => PyText.ToDouble(o);

        /// <summary>float(text). Keeps the sign of "-0.0" (.NET Framework's double.Parse drops it).</summary>
        private static double ParseFloat(string s)
        {
            double d = double.Parse(s, NumberStyles.Float, CI);
            return d == 0 && s.TrimStart().StartsWith("-", StringComparison.Ordinal) ? -0.0 : d;
        }

        // ------------------------------------------------------------------ point()

        /// <summary>Returns the remapped point, or null where the original returned [] (any failure).</summary>
        private double[] Remapped(object o, out string ptx, out string pty)
        {
            ptx = pty = null;
            try
            {
                var l = (IList)o;
                var r = _remap(D(l[0]), D(l[1]), D(l[2]));
                ptx = Str(Div(r[0], _scale));
                pty = Str(Mul(Div(r[1], _scale), -1L));
                return r;
            }
            catch { return null; }
        }

        private string PointStandard(object o)
        {
            var r = Remapped(o, out var ptx, out var pty);
            return r == null ? null : ptx + ", " + pty;
        }

        /// <summary>point(o, 'line') -> [float(ptx), float(pty), 0]; empty when it failed.</summary>
        private double[] PointLine(object o)
        {
            var r = Remapped(o, out var ptx, out var pty);
            return r == null ? new double[0] : new[] { ParseFloat(ptx), ParseFloat(pty), 0.0 };
        }

        /// <summary>point(o, 'rplane') -> [x/s, -1*y/s, z/s]</summary>
        private object[] PointRPlane(object o)
        {
            var r = Remapped(o, out _, out _);
            if (r == null) return new object[0];
            return new[] { Div(r[0], _scale), Div(Mul(-1L, r[1]), _scale), Div(r[2], _scale) };
        }

        private static string PropString(IDictionary<string, object> props) =>
            string.Join(" ", props.Select(kv => kv.Key + "=\"" + Str(kv.Value) + "\""));

        /// <summary>The original's way of adding fill:none to open shapes (splices it into the first attribute).</summary>
        private static string FillNone(string pString)
        {
            var parts = pString.Split(new[] { "=\"" }, StringSplitOptions.None);
            if (parts.Length < 2) throw new IndexOutOfRangeException("list index out of range");
            return parts[0] + "= \"fill:none;" + parts[1];
        }

        private static IDictionary<string, object> Geometry(object feature) =>
            (IDictionary<string, object>)((IDictionary<string, object>)feature)["geometry"];

        // ------------------------------------------------------------------ geometry

        private static bool IsCClockwise(List<double[]> pts)
        {
            double total = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                var p1 = pts[i];
                var p2 = pts[(i + 1) % pts.Count];
                total += (p2[0] - p1[0]) * ((p2[1] * -1) + (p1[1] * -1));
            }
            return total < 0;
        }

        private string Arc(IList<object> o, IDictionary<string, object> props, bool collection)
        {
            var arcs = new List<string>();
            foreach (var item in o)
            {
                var g = Geometry(item);
                var pts = ((IList)g["coordinates"]).Cast<object>().Select(PointLine).ToList();
                object radius = g["radius"];
                var _ = g["angle"];
                bool ccw = IsCClockwise(pts);
                bool isBig = PyText.Truthy(g["isBig"]);
                bool test, large;
                if (!isBig && ccw) { test = false; large = false; }
                else if (!isBig) { test = true; large = false; }
                else if (!ccw) { test = true; large = true; }
                else { test = false; large = true; }
                string pString = FillNone(PropString(props));
                var first = pts[0];
                var last = pts[pts.Count - 1];
                arcs.Add("<path arc=\"\" d=\"M " + F2At(first[0], 0) + " " + F2At(first[1], 1) + " A " + F2At(radius, 2) + " " + F2At(radius, 3) +
                         ", 0, " + (large ? "1" : "0") + ", " + (test ? "1" : "0") + ", " + F2At(last[0], 6) + " " + F2At(last[1], 7) + "\" " + pString + "/>");
            }
            return string.Join(" ", arcs);
        }

        private string Line(IList<object> o, IDictionary<string, object> props, bool collection)
        {
            var lines = new List<string>();
            foreach (var item in o)
            {
                var pts = ((IList)Geometry(item)["coordinates"]).Cast<object>().Select(PointLine).ToList();
                lines.Add("<line x1=\"" + Str(pts[0][0]) + "\" y1=\"" + Str(pts[0][1]) + "\" x2=\"" + Str(pts[1][0]) + "\" y2=\"" + Str(pts[1][1]) + "\" " + PropString(props) + "/>");
            }
            return string.Join(" ", lines);
        }

        private string Polyline(IList<object> o, IDictionary<string, object> props, bool collection)
        {
            var ptList = new List<string>();
            var pStringList = new List<string>();
            bool closed = false;
            string pString = null;
            foreach (var cords in o)
            {
                var g = Geometry(cords);
                closed = PyText.Truthy(g["closed"]);
                var polarray = new List<string>();
                foreach (var p in (IList)g["coordinates"])
                    polarray.Add(PointStandard(p) ?? throw new InvalidOperationException("sequence item: expected string, list found"));
                string pts = string.Join(" ", polarray);
                pString = PropString(props);
                if (collection) pts = closed ? "M " + pts + " Z" : "M " + pts;
                ptList.Add(pts);
                pStringList.Add(pString);
            }
            string pStrings = string.Join(" ", pStringList);
            if (!closed)
            {
                if (pString == null) throw new InvalidOperationException("local variable 'pString' referenced before assignment");
                if (pString.Length > 0) pString = FillNone(pString);
            }
            string all = string.Join(" ", ptList);
            if (collection) return "<path polyline=\"\" d=\"" + all + "\"  " + pString + "/>";
            return closed
                ? "<polygon polyline points=\"" + all + "\" " + pStrings + "/>"
                : "<polyline polyline points=\"" + all + "\" " + pString + "/>";
        }

        private string CurveCollection(IList<object> o, IDictionary<string, object> props)
        {
            var items = (IList)Geometry(o[0])["coordinates"];
            var groups = new List<KeyValuePair<string, List<object>>>();
            foreach (var item in items)
            {
                string type = Str(Geometry(item)["type"]);
                int idx = groups.FindIndex(g => g.Key == type);
                if (idx < 0) groups.Add(new KeyValuePair<string, List<object>>(type, new List<object> { item }));
                else groups[idx].Value.Add(item);
            }
            return string.Join(" ", groups.Select(g => Lookup(g.Key, true)(g.Value, props, true)));
        }

        private string CircPath(double cx, double cy, object r, long ccw) =>
            "M " + F2At(cx, 0) + ", " + F2At(cy, 1) + " m " + F2At(r, 2) + ", 0 a " + F2At(r, 3) + ", " + F2At(r, 4) + " 0 1," + ccw + " " +
            F2At(Mul(Neg(r), 2L), 6) + ", 0 a " + F2At(r, 7) + ", " + F2At(r, 8) + " 0 1, " + ccw + " " + F2At(Mul(r, 2L), 10) + ", 0";

        private string Circle(IList<object> o, IDictionary<string, object> props, bool collection)
        {
            var circles = new List<string>();
            string pString = "";
            for (int index = 0; index < o.Count; index++)
            {
                var g = Geometry(o[index]);
                var pt = PointLine(g["coordinates"]);
                pString = PropString(props);
                object r = Div(g["radius"], _scale);
                circles.Add(collection
                    ? CircPath(pt[0], pt[1], r, index % 2)
                    : "<circle cx=\"" + F2At(pt[0], 0) + "\" cy=\"" + F2At(pt[1], 1) + "\" r=\"" + F2At(r, 2) + "\" " + pString + "/>");
            }
            string joined = string.Join(" ", circles);
            return collection ? "<path circle=\"\" d= \"" + joined + "\" " + pString + "/>" : joined;
        }

        private string Text(IList<object> o, IDictionary<string, object> props)
        {
            try
            {
                string pString = PropString(props);
                var g = Geometry(o[0]);
                var gm = (IList)g["coordinates"];
                var remap = PointRPlane(new List<object> { gm[3], gm[7], gm[11] });
                string matrix = string.Join(" ", Str(gm[0]), Str(gm[1]), Str(gm[4]), Str(gm[5]), Str(remap[0]), Str(remap[1]));
                return "<text " + pString + " transform=\"matrix(" + matrix + ")\">" + Str(g["content"]) + "</text>";
            }
            catch (Exception e)
            {
                Log.Add("text: " + e.Message);
                return null;
            }
        }

        private string Image(IList<object> o, IDictionary<string, object> props)
        {
            try
            {
                var g = Geometry(o[0]);
                var gm = ((IList)g["coordinates"]).Cast<object>().ToList();
                object h = g["height"];
                var yvec = new[] { Mul(gm[1], h), Mul(gm[5], h), Mul(gm[9], h) };
                var origin = new List<object> { AddN(gm[3], yvec[0]), AddN(gm[7], yvec[1]), AddN(gm[11], yvec[2]) };
                var remap = PointRPlane(origin);
                var axes = _imageAxes(new[] { D(gm[3]), D(gm[7]), D(gm[11]) },
                                      new[] { D(gm[0]), D(gm[4]), D(gm[8]) },
                                      new[] { D(gm[1]), D(gm[5]), D(gm[9]) });
                string matrix = string.Join(" ", Str(axes[0]), Str(axes[1]), Str(axes[2]), Str(axes[3]), Str(remap[0]), Str(remap[1]));
                return "<image transform=\"matrix(" + matrix + ")\" width=\"" + Str(Div(g["width"], _scale)) + "\" height=\"" + Str(Div(h, _scale)) +
                       "\" xlink:href=\"" + Str(g["image"]) + "\"/>";
            }
            catch (Exception e)
            {
                Log.Add("image: " + e.Message);
                return null;
            }
        }

        // ------------------------------------------------------------------ splines

        private string Spline(IList<object> o, IDictionary<string, object> props, string outType)
        {
            Log.Add("spline");
            try
            {
                var sb = new StringBuilder();
                for (int seg = 0; seg < o.Count; seg++)
                {
                    var coords = (IDictionary<string, object>)o[seg];
                    if (coords.ContainsKey("geometry")) coords = (IDictionary<string, object>)coords["geometry"];
                    string deg = Str(coords["deg"]);
                    var points = ((IList)coords["coordinates"]).Cast<object>().ToList();
                    bool closed = PyText.Truthy(coords["closed"]);
                    bool skipFirst = seg != 0;
                    switch (deg)
                    {
                        case "1": sb.Append(Spline1(points, props, outType, closed, skipFirst)); break;
                        case "2": sb.Append(Spline2(points, props, outType, closed, skipFirst)); break;
                        case "3": sb.Append(Spline3(points, props, outType, closed, skipFirst)); break;
                        default: throw new KeyNotFoundException("spline_" + deg + "deg");
                    }
                }
                if (outType == "coordinates")
                    return "<path spline=\"\" d=\"" + sb + "\" " + PropString(props) + "/>";
                return sb.ToString();
            }
            catch (Exception e)
            {
                Log.Add("spline: " + e.Message);
                return "";
            }
        }

        private string PolyCurve(IList<object> o, IDictionary<string, object> props)
        {
            try
            {
                List<string> path = null;
                foreach (var part in o)
                {
                    path = new List<string>();
                    foreach (var curve in (IList)Geometry(part)["coordinates"])
                        path.Add(Spline(((IList)Geometry(curve)["coordinates"]).Cast<object>().ToList(), props, "coordinates"));
                }
                if (path == null) throw new InvalidOperationException("local variable 'polycurvePath' referenced before assignment");
                return string.Join(" ", path);
            }
            catch (Exception e)
            {
                Log.Add("polycurve: " + e.Message);
                return "";
            }
        }

        private static List<double> Avg(IList<double> p1, IList<double> p2, double w1 = 0.5, double w2 = 0.5)
        {
            var p3 = new List<double>();
            for (int i = 0; i < Math.Min(p1.Count, p2.Count); i++) p3.Add((p1[i] * w1) + (p2[i] * w2));
            return p3;
        }

        private string Spline1(List<object> pts, IDictionary<string, object> props, string outType, bool closed, bool skipFirst)
        {
            try
            {
                var sb = new StringBuilder();
                if (pts.Count == 0) throw new IndexOutOfRangeException("pop from empty list");
                var start = PointLine(pts[0]).Take(2).Select(x => PyText.FormatF(x, 2));
                if (!skipFirst) sb.Append(" M").Append(string.Join(",", start));
                foreach (var p in pts.Skip(1))
                {
                    var xy = PointLine(p).Select(x => PyText.FormatF(x, 2)).Take(2);
                    sb.Append(" L").Append(string.Join(",", xy));
                }
                string coords = sb.ToString();
                if (closed) coords += "Z";
                if (outType == "coordinates") return coords;
                return "<path spline_1deg=\"\" d=\"" + coords + "\" " + PropString(props) + "/>";
            }
            catch (Exception e)
            {
                Log.Add(e.Message);
                return "<>";
            }
        }

        private List<List<double>> PlanarPoints(List<object> pts) =>
            pts.Select(p =>
            {
                var l = PointLine(p);
                if (l.Length < 2) throw new IndexOutOfRangeException("list index out of range");
                return new List<double> { l[0], l[1] };
            }).ToList();

        private string Spline2(List<object> pts, IDictionary<string, object> props, string outType, bool closed, bool skipFirst)
        {
            var pa = PlanarPoints(pts);
            int n = pa.Count;
            if (n == 0) throw new InvalidOperationException("local variable 'polarray_len' referenced before assignment");
            var bez = new List<List<double>>();
            var knots = new List<List<double>>();
            if (closed)
            {
                for (int i = 0; i < n - 1; i++)
                {
                    var p1 = pa[i % n];
                    var p2 = pa[(i + 1) % n];
                    var p3 = pa[(i + 2) % n];
                    bez.Add(Avg(p1, p2, 1.0 / 6.0, 5.0 / 6.0));
                    bez.Add(Avg(p2, p3, 5.0 / 6.0, 1.0 / 6.0));
                }
                bez = bez.Take(Math.Max(0, bez.Count - 2)).ToList();
                for (int i = 0; i < (int)(bez.Count / 2.0); i++)
                {
                    int k = i * 2;
                    knots.Add(Avg(bez[(k + 1) % bez.Count], bez[(k + 2) % bez.Count]));
                }
                if (knots.Count == 0) throw new IndexOutOfRangeException("list index out of range");
                knots = new[] { knots[knots.Count - 1] }.Concat(knots.Take(knots.Count - 1)).ToList();
                knots.Add(knots[0]);
            }
            else
            {
                bool three = n == 3;
                if (three)
                {
                    bez.Add(Avg(pa[0], pa[1], 1.0 / 3.0, 2.0 / 3.0));
                    bez.Add(Avg(pa[1], pa[2], 2.0 / 3.0, 1.0 / 3.0));
                }
                else
                {
                    for (int i = 0; i < (n - 1) / 2; i++)
                    {
                        int k = i * 2;
                        bez.Add(Avg(pa[k], pa[k + 1], 1.0 / 3.0, 2.0 / 3.0));
                        bez.Add(Avg(pa[k + 1], pa[k + 2], 2.0 / 3.0, 1.0 / 3.0));
                    }
                    bez.Add(Avg(pa[n - 1], pa[n - 2], 1.0 / 3.0, 2.0 / 3.0));
                }
                knots.Add(pa[0]);
                if (!three)
                {
                    for (int i = 0; i < (int)((bez.Count - 2) / 2.0); i++)
                    {
                        int k = (i * 2) + 1;
                        knots.Add(Avg(bez[k], bez[k + 1]));
                    }
                }
                knots.Add(pa[n - 1]);
            }

            string coords = CubicPath(knots, bez, skipFirst, deg3: false);
            if (closed) coords += "Z";
            if (skipFirst)
            {
                var parts = coords.Split('~');
                if (parts.Length < 2) throw new IndexOutOfRangeException("list index out of range");
                coords = parts[1];
            }
            if (outType == "coordinates") return coords;
            return "<path spline_2deg=\"\" d=\"" + coords + "\" " + PropString(props) + "/>";
        }

        /// <summary>
        /// Degree-3 splines. In the original every call failed (point() was called with an invalid
        /// keyword, so cubic curves silently rendered as nothing); this is the code as written with that
        /// typo fixed. Later segments of a multi-segment curve still fail as they did in the original.
        /// </summary>
        private string Spline3(List<object> pts, IDictionary<string, object> props, string outType, bool closed, bool skipFirst)
        {
            var pa = PlanarPoints(pts);
            int n = pa.Count;
            var bez = new List<List<double>>();
            var knots = new List<List<double>>();
            if (closed)
            {
                for (int i = 0; i < n - 1; i++)
                {
                    var p1 = pa[i];
                    var p2 = pa[(i + 1) % n];
                    bez.Add(Avg(p1, p2, 2.0 / 3.0, 1.0 / 3.0));
                    bez.Add(Avg(p1, p2, 1.0 / 3.0, 2.0 / 3.0));
                }
                if (bez.Count == 0) throw new IndexOutOfRangeException("pop from empty list");
                bez.Add(bez[0]); bez.RemoveAt(0);
                for (int i = 0; i < (int)(bez.Count / 2.0) - 1; i++)
                {
                    int k = i * 2;
                    knots.Add(Avg(bez[k], bez[(k + 1) % bez.Count]));
                }
                bez.Add(bez[0]); bez.RemoveAt(0);
            }
            else
            {
                bool four = n == 4;
                if (!four) bez.Add(Avg(pa[1], pa[2]));
                for (int i = 0; i < n - 5; i++)
                {
                    bez.Add(Avg(pa[i + 2], pa[i + 3], 2.0 / 3.0, 1.0 / 3.0));
                    bez.Add(Avg(pa[i + 2], pa[i + 3], 1.0 / 3.0, 2.0 / 3.0));
                }
                if (!four) bez.Add(Avg(pa[n - 2], pa[n - 3]));
                knots.Add(pa[0]);
                if (!four)
                {
                    for (int i = 0; i < (int)(bez.Count / 2.0); i++)
                    {
                        int k = i * 2;
                        knots.Add(Avg(bez[k], bez[k + 1]));
                    }
                }
                knots.Add(pa[n - 1]);
                bez.Insert(0, pa[1]);
                bez.Add(pa[n - 2]);
            }

            if (skipFirst) throw new InvalidOperationException("local variable 'coordString' referenced before assignment");
            string coords = CubicPath(knots, bez, false, deg3: true);
            if (closed) coords += "Z";
            if (outType == "coordinates") return coords;
            return "<path spline_3deg=\"\" d=\"" + coords + "\" " + PropString(props) + "/>";
        }

        /// <summary>
        /// The original built "M x , y , x , y ..." as a character list and replaced the 2nd comma with
        /// "C" and every 4th comma from the 8th with "S". Reproduced exactly.
        /// </summary>
        private static string CubicPath(List<List<double>> knots, List<List<double>> bez, bool skipFirst, bool deg3)
        {
            var coords = new List<string>();
            for (int index = 0; index < knots.Count; index++)
            {
                var rs = new List<List<double>> { knots[index] };
                bool last = index == knots.Count - 1;
                if (!(deg3 && last))
                {
                    if (index == 0)
                    {
                        if (bez.Count > 1) rs = new List<List<double>> { knots[index], bez[0], bez[1] };
                    }
                    else if ((index * 2) + 1 < bez.Count) rs = new List<List<double>> { knots[index], bez[(index * 2) + 1] };
                }
                foreach (var p in rs)
                    foreach (var c in p) coords.Add(PyText.FormatF(c, 2));
            }

            var chars = new List<string>();
            if (!skipFirst) chars.Add("M");
            chars.AddRange(string.Join(" , ", coords).Select(ch => ch.ToString()));
            int delim = 0;
            for (int i = 0; i < chars.Count; i++)
            {
                if (chars[i] != ",") continue;
                if (delim == 1) chars[i] = skipFirst ? "~C" : "C";
                if (delim >= 7 && (delim - 7) % 4 == 0) chars[i] = "S";
                delim++;
            }
            return string.Concat(chars);
        }
    }
}
