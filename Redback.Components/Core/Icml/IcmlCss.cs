using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Redback.Components.Core.PyCompat;

namespace Redback.Components.Core.Icml
{
    /// <summary>What a CSS rule is being tested against.</summary>
    public enum IcmlTarget { Element, Border }

    /// <summary>
    /// One parsed rule: a selector and its declarations. Port of pyCSSParser, which compiled selectors
    /// into Python eval() strings; here they are evaluated directly with the same results.
    /// </summary>
    public sealed class IcmlRule
    {
        public IcmlSelector Selector;
        public Dictionary<string, object> Style = new Dictionary<string, object>();
    }

    public sealed class IcmlSelector
    {
        private enum Kind { All, Class, Id, Attr, Never }

        private Kind _kind;
        private IcmlTarget _target;    // "border..." selectors only see borders; the rest only see cells/rows/columns
        private string _text;          // class name / id literal / attribute key
        private string _op;            // attribute operator
        private object _value;         // attribute value (typed like pyCSSParser.checkValue)

        public static IcmlSelector Parse(string selector)
        {
            var s = new IcmlSelector { _target = IcmlTarget.Element };
            if (selector.StartsWith("border", StringComparison.Ordinal))
            {
                s._target = IcmlTarget.Border;
                selector = selector.Substring("border".Length);
            }

            if (selector == "*") { s._kind = Kind.All; return s; }
            if (selector.StartsWith(".", StringComparison.Ordinal)) { s._kind = Kind.Class; s._text = selector.TrimStart('.'); return s; }
            if (selector.StartsWith("#", StringComparison.Ordinal)) { s._kind = Kind.Id; s._text = selector.TrimStart('#'); return s; }
            if (selector.StartsWith("[", StringComparison.Ordinal)) { s.ParseAttribute(selector.TrimStart('[').TrimEnd(']')); return s; }

            // Anything else (e.g. a bare "border" or an element name) became an invalid Python
            // expression in the original and never matched.
            s._kind = Kind.Never;
            return s;
        }

        // Same order as pyCSSParser: the first operator found wins, so ">=" is caught by "=".
        private static readonly string[] Ops = { "~=", "|=", "!=", "^=", "$=", "*=", "=", ">=", ">", "<" };

        private void ParseAttribute(string body)
        {
            _kind = Kind.Never;
            foreach (var op in Ops)
            {
                if (!body.Contains(op)) continue;
                var parts = body.Split(new[] { op }, StringSplitOptions.None);
                if (parts.Length != 2) return; // ValueError in the original -> never matches
                try { _value = IcmlCss.CheckValue(parts[1]); }
                catch { return; }
                _kind = Kind.Attr;
                _op = op;
                _text = parts[0];
                return;
            }
        }

        /// <summary>Apply the option variables the way deepFormat() formatted the eval strings.</summary>
        public void FormatWith(IDictionary<string, object> vars)
        {
            _text = TryFormat(_text, vars);
            if (_value is string sv) _value = TryFormat(sv, vars);
        }

        private static string TryFormat(string s, IDictionary<string, object> vars)
        {
            if (s == null) return null;
            try { return PyFormat.Format(s, null, vars); } catch { return s; }
        }

        public bool Matches(IcmlTarget target, IDictionary<string, object> ob)
        {
            if (_kind == Kind.All) return true;
            if (_kind == Kind.Never || target != _target) return false;
            try
            {
                switch (_kind)
                {
                    case Kind.Class:
                        return ob.TryGetValue("class", out var cls) && cls is string cs
                               && Regex.IsMatch(cs, "\\b" + _text + "\\b");
                    case Kind.Id:
                        return ob.TryGetValue("id", out var id) && IdMatches(id);
                    case Kind.Attr:
                        return AttrMatches(ob);
                }
            }
            catch { }
            return false;
        }

        private bool IdMatches(object id)
        {
            // Original: ob["id"] == <raw text>. Only a number literal (or a quoted string) can evaluate.
            var t = _text.Trim();
            if (t.Length >= 2 && (t[0] == '"' || t[0] == '\'') && t[t.Length - 1] == t[0])
                return PyText.Eq(id, t.Substring(1, t.Length - 2));
            object lit;
            try { lit = IcmlCss.CheckValue(t); } catch { return false; }
            return !(lit is string) && PyText.Eq(id, lit);
        }

        private bool AttrMatches(IDictionary<string, object> ob)
        {
            if (!ob.TryGetValue(_text, out var actual)) return false; // KeyError
            string sv = PyText.Str(_value);
            switch (_op)
            {
                case "~=": return IcmlCss.PyIn(_value, actual);
                case "|=": return PyText.Eq(actual, sv) || (actual is string a1 && a1.StartsWith(sv, StringComparison.Ordinal));
                case "!=": return !PyText.Eq(actual, sv);
                case "^=": return actual is string a2 && a2.StartsWith(sv, StringComparison.Ordinal);
                case "$=": return actual is string a3 && a3.EndsWith(sv, StringComparison.Ordinal);
                case "*=": return actual is string a4 && Regex.IsMatch(a4, "\\b" + sv + "\\b");
                case "=": return PyText.Eq(actual, _value);
                case ">": return PyText.Compare(actual, _value) > 0;
                case "<": return PyText.Compare(actual, _value) <= 0; // the original template used <=
                default: return false;
            }
        }
    }

    /// <summary>Port of pyCSSParser.parseCSS.</summary>
    public static class IcmlCss
    {
        public static List<IcmlRule> Parse(string text)
        {
            text = text.Replace("\n", "").Replace("\t", "").Replace("}", "}█").Trim();
            var rules = new List<IcmlRule>();
            foreach (var line in text.Split('█'))
            {
                if (line.Length == 0) continue;
                var parts = line.Replace("{", "█{").Split('█');
                if (parts.Length != 2) continue;
                var style = ParseStyles(parts[1]);
                if (style == null) continue;
                rules.Add(new IcmlRule { Selector = IcmlSelector.Parse(StripSpaces(parts[0])), Style = style });
            }
            return rules;
        }

        private static Dictionary<string, object> ParseStyles(string styles)
        {
            // strip(styles, ["{", "}"]) then strip spaces
            string s = styles.TrimStart('{').TrimEnd('{').TrimStart('}').TrimEnd('}');
            s = StripSpaces(s);
            var outStyles = new Dictionary<string, object>();
            foreach (var decl in s.Split(';'))
            {
                if (decl.Length == 0) continue;
                var kv = decl.Split(':');
                if (kv.Length != 2) return null; // the whole rule was dropped in the original
                try { outStyles[StripSpaces(kv[0])] = CheckValue(StripSpaces(kv[1])); }
                catch { return null; }
            }
            return outStyles;
        }

        private static string StripSpaces(string s) => s.TrimStart(' ').TrimEnd(' ');

        /// <summary>pyCSSParser.checkValue: "12" -> int, "1.5" / "-1" -> float, anything else stays text.</summary>
        public static object CheckValue(string value)
        {
            if (IsDigits(value)) return long.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
            if (IsFloatText(value.TrimStart('-')))
            {
                if (!double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)
                    || value.StartsWith("--", StringComparison.Ordinal))
                    throw new FormatException("could not convert string to float: " + value);
                return d;
            }
            return value;
        }

        private static bool IsDigits(string s) => s.Length > 0 && s.All(c => c >= '0' && c <= '9');

        private static bool IsFloatText(string s)
        {
            int dot = s.IndexOf('.');
            if (dot >= 0) s = s.Remove(dot, 1);
            return IsDigits(s);
        }

        /// <summary>Python "needle in haystack".</summary>
        public static bool PyIn(object needle, object haystack)
        {
            switch (haystack)
            {
                case string hs:
                    if (needle is string ns) return hs.Contains(ns);
                    throw new InvalidOperationException("'in <string>' requires string as left operand");
                case IDictionary<string, object> dict:
                    return needle is string k && dict.ContainsKey(k);
                case IList list:
                    foreach (var item in list) if (PyText.Eq(item, needle)) return true;
                    return false;
                default:
                    throw new InvalidOperationException("argument is not iterable");
            }
        }
    }
}
