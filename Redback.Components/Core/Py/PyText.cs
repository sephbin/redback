using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace Redback.Components.Core.PyCompat
{
    /// <summary>
    /// Python text semantics needed to reproduce the output of the original Python scripts exactly:
    /// str()/repr() of floats (Python 3 shortest repr, and IronPython 2's 12-significant-digit str),
    /// printf-style %f / %g / %e, and JSON values as Python objects.
    /// </summary>
    public static class PyText
    {
        private static readonly CultureInfo CI = CultureInfo.InvariantCulture;

        public static bool IsNegative(double d) => d < 0 || (d == 0 && BitConverter.DoubleToInt64Bits(d) < 0);

        // ---------- floats ----------
        // Digits are generated exactly from the binary value (BigInteger) with Python's correct
        // round-half-even, so results do not depend on the .NET runtime (Framework 4.8 rounds
        // "F2" from a 15-digit approximation and its "R" is not always the shortest form).

        /// <summary>Python 3 str()/repr() of a float: shortest round-trip, exponent outside 1e-4..1e16.</summary>
        public static string Repr(double d)
        {
            if (double.IsNaN(d)) return "nan";
            if (double.IsInfinity(d)) return d > 0 ? "inf" : "-inf";
            string sign = IsNegative(d) ? "-" : "";
            if (d == 0) return sign + "0.0";

            ShortestDigits(Math.Abs(d), out string digits, out int sciExp);
            int point = sciExp + 1;
            if (sciExp >= -4 && sciExp < 16)
            {
                if (point <= 0) return sign + "0." + new string('0', -point) + digits;
                if (point >= digits.Length) return sign + digits + new string('0', point - digits.Length) + ".0";
                return sign + digits.Substring(0, point) + "." + digits.Substring(point);
            }
            string mant = digits.Length > 1 ? digits[0] + "." + digits.Substring(1) : digits;
            return sign + mant + "e" + ExpText(sciExp);
        }

        /// <summary>IronPython 2 / CPython 2 str() of a float: '%.12g', plus '.0' when it looks like an int.</summary>
        public static string Str2(double d)
        {
            string s = FormatG(d, 12, false, false);
            if (s.IndexOfAny(new[] { '.', 'e', 'n', 'i' }) < 0) s += ".0";
            return s;
        }

        /// <summary>printf '%.{prec}f'.</summary>
        public static string FormatF(double d, int prec)
        {
            if (double.IsNaN(d)) return "nan";
            if (double.IsInfinity(d)) return d > 0 ? "inf" : "-inf";
            Exact(Math.Abs(d), out var num, out var den);
            string q = RoundScaled(num, den, prec).ToString(CI).PadLeft(prec + 1, '0');
            string body = prec == 0 ? q : q.Substring(0, q.Length - prec) + "." + q.Substring(q.Length - prec);
            return (IsNegative(d) ? "-" : "") + body;
        }

        /// <summary>printf '%.{prec}e'.</summary>
        public static string FormatE(double d, int prec, bool upper = false)
        {
            if (double.IsNaN(d)) return upper ? "NAN" : "nan";
            if (double.IsInfinity(d)) return (d > 0 ? "" : "-") + (upper ? "INF" : "inf");
            string sign = IsNegative(d) ? "-" : "";
            string digits; int exp;
            if (d == 0) { digits = new string('0', prec + 1); exp = 0; }
            else SigDigits(Math.Abs(d), prec + 1, out digits, out exp);
            string mant = prec > 0 ? digits[0] + "." + digits.Substring(1) : digits;
            return sign + mant + (upper ? "E" : "e") + ExpText(exp);
        }

        /// <summary>printf '%.{prec}g' (alt = '#' flag keeps trailing zeros).</summary>
        public static string FormatG(double d, int prec, bool upper = false, bool alt = false)
        {
            if (double.IsNaN(d)) return upper ? "NAN" : "nan";
            if (double.IsInfinity(d)) return (d > 0 ? "" : "-") + (upper ? "INF" : "inf");
            if (prec == 0) prec = 1;
            string sign = IsNegative(d) ? "-" : "";
            double a = Math.Abs(d);
            string digits = null;
            int exp = 0;
            if (a != 0) SigDigits(a, prec, out digits, out exp);
            string body;
            if (exp >= -4 && exp < prec)
            {
                body = FormatF(a, Math.Max(0, prec - 1 - exp));
                if (!alt && body.Contains(".")) body = body.TrimEnd('0').TrimEnd('.');
            }
            else
            {
                string mant = prec > 1 ? digits[0] + "." + digits.Substring(1) : digits;
                if (!alt && mant.Contains(".")) mant = mant.TrimEnd('0').TrimEnd('.');
                body = mant + (upper ? "E" : "e") + ExpText(exp);
            }
            return sign + body;
        }

        private static string ExpText(int exp) => (exp < 0 ? "-" : "+") + Math.Abs(exp).ToString("00", CI);

        /// <summary>a (finite, >= 0) as the exact fraction num/den.</summary>
        private static void Exact(double a, out BigInteger num, out BigInteger den)
        {
            long bits = BitConverter.DoubleToInt64Bits(a);
            int exp = (int)((bits >> 52) & 0x7FF);
            long man = bits & 0xFFFFFFFFFFFFFL;
            if (exp == 0) exp = 1; else man |= 1L << 52;
            exp -= 1075;
            if (exp >= 0) { num = new BigInteger(man) << exp; den = BigInteger.One; }
            else { num = new BigInteger(man); den = BigInteger.One << -exp; }
        }

        /// <summary>round(num/den * 10^k), half to even.</summary>
        private static BigInteger RoundScaled(BigInteger num, BigInteger den, int k)
        {
            if (k >= 0) num *= BigInteger.Pow(10, k); else den *= BigInteger.Pow(10, -k);
            var q = BigInteger.DivRem(num, den, out var r);
            int c = (r * 2).CompareTo(den);
            if (c > 0 || (c == 0 && !q.IsEven)) q += 1;
            return q;
        }

        /// <summary>a (> 0) correctly rounded to p significant digits: the digits and the decimal exponent.</summary>
        private static void SigDigits(double a, int p, out string digits, out int exp)
        {
            Exact(a, out var num, out var den);
            exp = (int)Math.Floor(Math.Log10(a));
            var lo = BigInteger.Pow(10, p - 1);
            var hi = lo * 10;
            for (int guard = 0; guard < 4; guard++)
            {
                var q = RoundScaled(num, den, p - 1 - exp);
                if (q >= hi) { exp++; continue; }
                if (q < lo) { exp--; continue; }
                digits = q.ToString(CI);
                return;
            }
            digits = RoundScaled(num, den, p - 1 - exp).ToString(CI);
        }

        /// <summary>Shortest digit string that reads back as exactly a (Python repr).</summary>
        private static void ShortestDigits(double a, out string digits, out int exp)
        {
            for (int p = 1; p <= 17; p++)
            {
                SigDigits(a, p, out digits, out exp);
                if (RoundTrips(a, BigInteger.Parse(digits, CI), exp - p + 1))
                {
                    digits = digits.TrimEnd('0');
                    if (digits.Length == 0) digits = "0";
                    return;
                }
            }
            SigDigits(a, 17, out digits, out exp);
        }

        /// <summary>Does D * 10^k round (to nearest, ties to even) to the double a?</summary>
        private static bool RoundTrips(double a, BigInteger D, int k)
        {
            long bits = BitConverter.DoubleToInt64Bits(a);
            int e = (int)((bits >> 52) & 0x7FF);
            long m = bits & 0xFFFFFFFFFFFFFL;
            bool normal = e != 0;
            if (normal) m |= 1L << 52; else e = 1;
            e -= 1075; // a = m * 2^e; the rounding interval is (low, high) * 2^(e-2)
            var M = new BigInteger(m);
            BigInteger high = (4 * M) + 2;
            BigInteger low = (normal && m == (1L << 52) && e > -1074) ? (4 * M) - 1 : (4 * M) - 2;

            BigInteger cN = D, cD = BigInteger.One;
            if (k >= 0) cN *= BigInteger.Pow(10, k); else cD = BigInteger.Pow(10, -k);
            int sh = e - 2;
            BigInteger bN = BigInteger.One, bD = BigInteger.One;
            if (sh >= 0) bN = BigInteger.One << sh; else bD = BigInteger.One << -sh;

            BigInteger left = cN * bD;
            int cmpHigh = left.CompareTo(high * bN * cD);
            int cmpLow = left.CompareTo(low * bN * cD);
            bool even = (m & 1) == 0;
            return (cmpHigh < 0 || (cmpHigh == 0 && even)) && (cmpLow > 0 || (cmpLow == 0 && even));
        }

        // ---------- objects ----------

        /// <summary>Python 3 str(obj) for JSON-like values (null, bool, long, double, string, list, dict).</summary>
        public static string Str(object o) => Str(o, false);

        /// <summary>IronPython 2 str(obj): identical except floats use 12 significant digits.</summary>
        public static string Str2(object o) => Str(o, true);

        private static string Str(object o, bool py2)
        {
            switch (o)
            {
                case null: return "None";
                case string s: return s;
                case bool b: return b ? "True" : "False";
                case double d: return py2 ? Str2(d) : Repr(d);
                case float f: return py2 ? Str2(f) : Repr(f);
                case long l: return l.ToString(CI);
                case int i: return i.ToString(CI);
                default: return ReprObj(o, py2);
            }
        }

        /// <summary>Python repr(obj).</summary>
        public static string ReprObj(object o, bool py2 = false)
        {
            switch (o)
            {
                case string s: return ReprString(s);
                case IDictionary<string, object> dict:
                    {
                        var sb = new StringBuilder("{");
                        bool first = true;
                        foreach (var kv in dict)
                        {
                            if (!first) sb.Append(", ");
                            first = false;
                            sb.Append(ReprString(kv.Key)).Append(": ").Append(ReprObj(kv.Value, py2));
                        }
                        return sb.Append('}').ToString();
                    }
                case IList list:
                    {
                        var sb = new StringBuilder("[");
                        for (int i = 0; i < list.Count; i++)
                        {
                            if (i > 0) sb.Append(", ");
                            sb.Append(ReprObj(list[i], py2));
                        }
                        return sb.Append(']').ToString();
                    }
                case double d: return Repr(d);
                default: return Str(o, py2);
            }
        }

        private static string ReprString(string s)
        {
            char q = s.Contains("'") && !s.Contains("\"") ? '"' : '\'';
            var sb = new StringBuilder();
            sb.Append(q);
            foreach (char c in s)
            {
                if (c == q || c == '\\') sb.Append('\\').Append(c);
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\t') sb.Append("\\t");
                else if (c < 0x20 || c == 0x7f) sb.Append("\\x").Append(((int)c).ToString("x2", CI));
                else sb.Append(c);
            }
            return sb.Append(q).ToString();
        }

        /// <summary>Python truthiness.</summary>
        public static bool Truthy(object o)
        {
            switch (o)
            {
                case null: return false;
                case bool b: return b;
                case long l: return l != 0;
                case int i: return i != 0;
                case double d: return d != 0;
                case string s: return s.Length > 0;
                case ICollection c: return c.Count > 0;
                default: return true;
            }
        }

        public static bool IsNumber(object o) => o is long || o is int || o is double || o is bool;

        public static double ToDouble(object o)
        {
            switch (o)
            {
                case bool b: return b ? 1 : 0;
                case long l: return l;
                case int i: return i;
                case double d: return d;
                default: throw new InvalidCastException("not a number: " + Str(o));
            }
        }

        /// <summary>Python ==.</summary>
        public static bool Eq(object a, object b)
        {
            if (a == null || b == null) return a == null && b == null;
            if (IsNumber(a) && IsNumber(b)) return ToDouble(a) == ToDouble(b);
            if (a is string sa && b is string sb) return sa == sb;
            if (a is IList la && b is IList lb)
            {
                if (la.Count != lb.Count) return false;
                for (int i = 0; i < la.Count; i++) if (!Eq(la[i], lb[i])) return false;
                return true;
            }
            return Equals(a, b);
        }

        /// <summary>Python ordering comparison; throws (like TypeError) for incomparable types.</summary>
        public static int Compare(object a, object b)
        {
            if (IsNumber(a) && IsNumber(b)) return ToDouble(a).CompareTo(ToDouble(b));
            if (a is string sa && b is string sb) return string.CompareOrdinal(sa, sb);
            throw new InvalidOperationException("'<' not supported between these types");
        }

        // ---------- JSON ----------

        /// <summary>Parse JSON into Python-like values: Dictionary (insertion ordered), List, string, long, double, bool, null.</summary>
        public static object ParseJson(string json)
        {
            using (var doc = JsonDocument.Parse(json))
                return FromJson(doc.RootElement);
        }

        public static object FromJson(JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    var d = new Dictionary<string, object>();
                    foreach (var p in e.EnumerateObject()) d[p.Name] = FromJson(p.Value);
                    return d;
                case JsonValueKind.Array:
                    var l = new List<object>();
                    foreach (var c in e.EnumerateArray()) l.Add(FromJson(c));
                    return l;
                case JsonValueKind.String: return e.GetString();
                case JsonValueKind.True: return true;
                case JsonValueKind.False: return false;
                case JsonValueKind.Number:
                    string raw = e.GetRawText();
                    if (raw.IndexOfAny(new[] { '.', 'e', 'E' }) < 0 && e.TryGetInt64(out long lv)) return lv;
                    double dv = e.GetDouble();
                    return dv == 0 && raw.StartsWith("-", StringComparison.Ordinal) ? -0.0 : dv; // keep -0.0 on .NET Framework
                default: return null;
            }
        }

        /// <summary>Serialize like Python's json.dumps (", " and ": " separators). ensureAscii escapes non-ASCII.</summary>
        public static string JsonDumps(object o, bool ensureAscii = true)
        {
            var sb = new StringBuilder();
            WriteJson(sb, o, ensureAscii);
            return sb.ToString();
        }

        private static void WriteJson(StringBuilder sb, object o, bool ascii)
        {
            switch (o)
            {
                case null: sb.Append("null"); break;
                case bool b: sb.Append(b ? "true" : "false"); break;
                case string s: WriteJsonString(sb, s, ascii); break;
                case double d:
                    if (double.IsNaN(d)) sb.Append("NaN");
                    else if (double.IsInfinity(d)) sb.Append(d > 0 ? "Infinity" : "-Infinity");
                    else sb.Append(Repr(d));
                    break;
                case long l: sb.Append(l.ToString(CI)); break;
                case int i: sb.Append(i.ToString(CI)); break;
                case IDictionary<string, object> dict:
                    {
                        sb.Append('{');
                        bool first = true;
                        foreach (var kv in dict)
                        {
                            if (!first) sb.Append(", ");
                            first = false;
                            WriteJsonString(sb, kv.Key, ascii);
                            sb.Append(": ");
                            WriteJson(sb, kv.Value, ascii);
                        }
                        sb.Append('}');
                        break;
                    }
                case IList list:
                    {
                        sb.Append('[');
                        for (int i = 0; i < list.Count; i++)
                        {
                            if (i > 0) sb.Append(", ");
                            WriteJson(sb, list[i], ascii);
                        }
                        sb.Append(']');
                        break;
                    }
                case DateTime dt: WriteJsonString(sb, dt.ToString("yyyy-MM-ddTHH:mm:ss", CI), ascii); break;
                default: WriteJsonString(sb, o.ToString(), ascii); break;
            }
        }

        private static void WriteJsonString(StringBuilder sb, string s, bool ascii)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (c < 0x20 || (ascii && c > 0x7f)) sb.Append("\\u").Append(((int)c).ToString("x4", CI));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }
    }
}
