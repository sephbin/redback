using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Redback.Components.Core.PyCompat
{
    /// <summary>
    /// Python 3 str.format() with the format-spec mini-language. Any error Python would raise
    /// (missing key, bad spec, type mismatch) throws <see cref="FormatException"/> so callers can
    /// mirror the original scripts' try/except fallbacks.
    /// </summary>
    public static class PyFormat
    {
        private static readonly CultureInfo CI = CultureInfo.InvariantCulture;

        public static string Format(string template, IList<object> args, IDictionary<string, object> kwargs)
        {
            args = args ?? Array.Empty<object>();
            var sb = new StringBuilder();
            int auto = 0;
            bool usedAuto = false, usedManual = false;
            int i = 0;
            while (i < template.Length)
            {
                char c = template[i];
                if (c == '{')
                {
                    if (i + 1 < template.Length && template[i + 1] == '{') { sb.Append('{'); i += 2; continue; }
                    int end = FindFieldEnd(template, i + 1);
                    if (end < 0) throw new FormatException("Single '{' encountered in format string");
                    string field = template.Substring(i + 1, end - i - 1);
                    i = end + 1;

                    SplitField(field, out string name, out char conv, out string spec);
                    if (spec.Contains("{")) spec = Format(spec, args, kwargs); // nested fields

                    object value;
                    string head = name, rest = "";
                    int cut = name.IndexOfAny(new[] { '.', '[' });
                    if (cut >= 0) { head = name.Substring(0, cut); rest = name.Substring(cut); }

                    if (head.Length == 0)
                    {
                        if (usedManual) throw new FormatException("cannot switch from manual field specification to automatic field numbering");
                        usedAuto = true;
                        value = GetPositional(args, auto++);
                    }
                    else if (IsDigits(head))
                    {
                        if (usedAuto) throw new FormatException("cannot switch from automatic field numbering to manual field specification");
                        usedManual = true;
                        value = GetPositional(args, int.Parse(head, CI));
                    }
                    else
                    {
                        if (kwargs == null || !kwargs.TryGetValue(head, out value))
                            throw new FormatException("KeyError: " + head);
                    }
                    value = Resolve(value, rest);

                    if (conv == 'r' || conv == 'a') value = PyText.ReprObj(value);
                    else if (conv == 's') value = PyText.Str(value);
                    else if (conv != '\0') throw new FormatException("Unknown conversion specifier " + conv);

                    sb.Append(FormatValue(value, spec));
                }
                else if (c == '}')
                {
                    if (i + 1 < template.Length && template[i + 1] == '}') { sb.Append('}'); i += 2; continue; }
                    throw new FormatException("Single '}' encountered in format string");
                }
                else { sb.Append(c); i++; }
            }
            return sb.ToString();
        }

        /// <summary>format(value, spec)</summary>
        public static string FormatValue(object value, string spec)
        {
            var s = Spec.Parse(spec);
            switch (value)
            {
                case bool b when s.Type == '\0' || s.Type == 's':
                    return FormatString(b ? "True" : "False", s);
                case bool b2:
                    return FormatInt(b2 ? 1 : 0, s);
                case long l: return FormatInt(l, s);
                case int i: return FormatInt(i, s);
                case double d: return FormatFloat(d, s);
                case string str: return FormatString(str, s);
                case null: return FormatString("None", s, strictEmpty: true);
                default: return FormatString(PyText.ReprObj(value), s, strictEmpty: true);
            }
        }

        // ---------------------------------------------------------------

        private sealed class Spec
        {
            public char Fill = ' ';
            public char Align = '\0';
            public char Sign = '\0';
            public bool Alt;
            public bool Zero;
            public int Width = -1;
            public char Grouping = '\0';
            public int Precision = -1;
            public char Type = '\0';
            public bool Empty;

            public static Spec Parse(string spec)
            {
                var s = new Spec { Empty = string.IsNullOrEmpty(spec) };
                if (s.Empty) return s;
                int i = 0;
                if (spec.Length >= 2 && "<>=^".IndexOf(spec[1]) >= 0) { s.Fill = spec[0]; s.Align = spec[1]; i = 2; }
                else if ("<>=^".IndexOf(spec[0]) >= 0) { s.Align = spec[0]; i = 1; }
                if (i < spec.Length && "+- ".IndexOf(spec[i]) >= 0) s.Sign = spec[i++];
                if (i < spec.Length && spec[i] == 'z') i++;
                if (i < spec.Length && spec[i] == '#') { s.Alt = true; i++; }
                if (i < spec.Length && spec[i] == '0') { s.Zero = true; i++; }
                int st = i;
                while (i < spec.Length && char.IsDigit(spec[i])) i++;
                if (i > st) s.Width = int.Parse(spec.Substring(st, i - st), CI);
                if (i < spec.Length && (spec[i] == ',' || spec[i] == '_')) s.Grouping = spec[i++];
                if (i < spec.Length && spec[i] == '.')
                {
                    i++;
                    st = i;
                    while (i < spec.Length && char.IsDigit(spec[i])) i++;
                    if (i == st) throw new FormatException("Format specifier missing precision");
                    s.Precision = int.Parse(spec.Substring(st, i - st), CI);
                }
                if (i < spec.Length) s.Type = spec[i++];
                if (i != spec.Length) throw new FormatException("Invalid format specifier");
                if (s.Zero && s.Align == '\0') { s.Fill = '0'; s.Align = '='; }
                return s;
            }
        }

        private static string FormatString(string v, Spec s, bool strictEmpty = false)
        {
            if (strictEmpty && !s.Empty && s.Type != 's' && s.Type != '\0')
                throw new FormatException("unsupported format string");
            if (s.Type != '\0' && s.Type != 's') throw new FormatException("Unknown format code '" + s.Type + "' for object of type 'str'");
            if (s.Sign != '\0') throw new FormatException("Sign not allowed in string format specifier");
            if (s.Align == '=') throw new FormatException("'=' alignment not allowed in string format specifier");
            if (s.Grouping != '\0') throw new FormatException("Cannot specify ',' with 's'.");
            if (s.Precision >= 0 && v.Length > s.Precision) v = v.Substring(0, s.Precision);
            return Pad(v, "", s, '<');
        }

        private static string FormatInt(long v, Spec s)
        {
            char t = s.Type;
            if ("eEfFgG%".IndexOf(t) >= 0 && t != '\0') return FormatFloat(v, s);
            if (s.Precision >= 0) throw new FormatException("Precision not allowed in integer format specifier");
            string digits;
            ulong mag = v < 0 ? (ulong)(-(v + 1)) + 1 : (ulong)v;
            switch (t)
            {
                case '\0': case 'd': case 'n': digits = mag.ToString(CI); break;
                case 'b': digits = Convert.ToString((long)mag, 2); break;
                case 'o': digits = Convert.ToString((long)mag, 8); break;
                case 'x': digits = mag.ToString("x", CI); break;
                case 'X': digits = mag.ToString("X", CI); break;
                case 'c': return Pad(((char)v).ToString(), "", s, '<');
                default: throw new FormatException("Unknown format code '" + t + "' for object of type 'int'");
            }
            if (s.Grouping != '\0' && (t == '\0' || t == 'd' || t == 'n')) digits = Group(digits, s.Grouping);
            string prefix = SignPrefix(v < 0, s);
            if (s.Alt && (t == 'b' || t == 'o' || t == 'x' || t == 'X')) prefix += "0" + t;
            return Pad(digits, prefix, s, '>');
        }

        private static string FormatFloat(double v, Spec s)
        {
            char t = s.Type;
            bool neg = PyText.IsNegative(v) && !double.IsNaN(v);
            double a = Math.Abs(v);
            string body;
            switch (t)
            {
                case 'f': case 'F': body = PyText.FormatF(a, s.Precision < 0 ? 6 : s.Precision); if (t == 'F') body = body.ToUpperInvariant(); break;
                case 'e': case 'E': body = PyText.FormatE(a, s.Precision < 0 ? 6 : s.Precision, t == 'E'); break;
                case 'g': case 'G': case 'n': body = PyText.FormatG(a, s.Precision < 0 ? 6 : s.Precision, t == 'G', s.Alt); break;
                case '%': body = PyText.FormatF(a * 100, s.Precision < 0 ? 6 : s.Precision) + "%"; break;
                case '\0':
                    if (s.Precision < 0) body = PyText.Repr(a);
                    else
                    {
                        body = PyText.FormatG(a, s.Precision, false, s.Alt);
                        if (body.IndexOfAny(new[] { '.', 'e', 'n', 'i' }) < 0) body += ".0";
                    }
                    break;
                default: throw new FormatException("Unknown format code '" + t + "' for object of type 'float'");
            }
            if (s.Grouping != '\0')
            {
                int end = body.IndexOfAny(new[] { '.', 'e', 'E', '%' });
                string intPart = end < 0 ? body : body.Substring(0, end);
                if (intPart.Length > 0 && char.IsDigit(intPart[0])) body = Group(intPart, s.Grouping) + (end < 0 ? "" : body.Substring(end));
            }
            return Pad(body, SignPrefix(neg, s), s, '>');
        }

        private static string SignPrefix(bool neg, Spec s)
        {
            if (neg) return "-";
            if (s.Sign == '+') return "+";
            if (s.Sign == ' ') return " ";
            return "";
        }

        private static string Group(string digits, char sep)
        {
            var sb = new StringBuilder();
            int n = digits.Length;
            for (int i = 0; i < n; i++)
            {
                if (i > 0 && (n - i) % 3 == 0) sb.Append(sep);
                sb.Append(digits[i]);
            }
            return sb.ToString();
        }

        private static string Pad(string body, string prefix, Spec s, char defaultAlign)
        {
            int len = body.Length + prefix.Length;
            if (s.Width <= len) return prefix + body;
            int pad = s.Width - len;
            char align = s.Align == '\0' ? defaultAlign : s.Align;
            string fill(int n) => new string(s.Fill, n);
            switch (align)
            {
                case '<': return prefix + body + fill(pad);
                case '>': return fill(pad) + prefix + body;
                case '^': return fill(pad / 2) + prefix + body + fill(pad - pad / 2);
                case '=': return prefix + fill(pad) + body;
                default: return prefix + body;
            }
        }

        // ---------------------------------------------------------------

        private static int FindFieldEnd(string t, int start)
        {
            int depth = 1;
            for (int i = start; i < t.Length; i++)
            {
                if (t[i] == '{') depth++;
                else if (t[i] == '}' && --depth == 0) return i;
            }
            return -1;
        }

        private static void SplitField(string field, out string name, out char conv, out string spec)
        {
            conv = '\0';
            spec = "";
            // name runs until '!' or ':' (outside of [...])
            int i = 0, bracket = 0;
            for (; i < field.Length; i++)
            {
                char c = field[i];
                if (c == '[') bracket++;
                else if (c == ']') bracket--;
                else if (bracket == 0 && (c == '!' || c == ':')) break;
            }
            name = field.Substring(0, i);
            if (i < field.Length && field[i] == '!')
            {
                if (i + 1 >= field.Length) throw new FormatException("end of string while looking for conversion specifier");
                conv = field[i + 1];
                i += 2;
                if (i < field.Length && field[i] != ':') throw new FormatException("expected ':' after conversion specifier");
            }
            if (i < field.Length && field[i] == ':') spec = field.Substring(i + 1);
        }

        private static object GetPositional(IList<object> args, int index)
        {
            if (index < 0 || index >= args.Count) throw new FormatException("IndexError: Replacement index out of range");
            return args[index];
        }

        private static object Resolve(object value, string rest)
        {
            int i = 0;
            while (i < rest.Length)
            {
                if (rest[i] == '[')
                {
                    int close = rest.IndexOf(']', i);
                    if (close < 0) throw new FormatException("Missing ']' in format string");
                    string key = rest.Substring(i + 1, close - i - 1);
                    i = close + 1;
                    if (value is IList list && IsDigits(key)) value = list[int.Parse(key, CI)];
                    else if (value is IDictionary<string, object> dict && dict.TryGetValue(key, out var v)) value = v;
                    else throw new FormatException("KeyError: " + key);
                }
                else throw new FormatException("attribute access is not supported");
            }
            return value;
        }

        private static bool IsDigits(string s)
        {
            if (s.Length == 0) return false;
            foreach (char c in s) if (c < '0' || c > '9') return false;
            return true;
        }
    }
}
