using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Redback.Components.Core.SvgGen
{
    /// <summary>
    /// Repairs "tag soup" SVG into well-formed XML, the way lxml's recover mode (used by svglib) let
    /// the original PDF converter read it. The SVG Generator writes valueless attributes
    /// (&lt;polygon polyline points=...&gt;), can duplicate attributes, and leaves '&amp;' / '&lt;'
    /// unescaped in text, none of which a strict XML reader accepts.
    /// </summary>
    public static class SvgRecover
    {
        private static readonly Regex Token = new Regex(
            @"<!--.*?-->|<!\[CDATA\[.*?\]\]>|<\?.*?\?>|<!DOCTYPE[^>]*>|</?[A-Za-z_][^<>]*>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);

        private static readonly Regex Entity = new Regex(@"^&(#[0-9]+|#x[0-9a-fA-F]+|[A-Za-z][A-Za-z0-9]*);");

        public static string Clean(string xml)
        {
            var sb = new StringBuilder(xml.Length + 256);
            var stack = new List<string>();
            int pos = 0;
            foreach (Match m in Token.Matches(xml))
            {
                AppendText(sb, xml.Substring(pos, m.Index - pos));
                pos = m.Index + m.Length;
                string t = m.Value;

                if (t.StartsWith("<!") || t.StartsWith("<?")) { sb.Append(t); continue; }

                if (t.StartsWith("</"))
                {
                    string name = t.Substring(2, t.Length - 3).Trim();
                    int idx = stack.LastIndexOf(name);
                    if (idx < 0) continue; // stray end tag: dropped
                    for (int i = stack.Count - 1; i >= idx; i--) sb.Append("</").Append(stack[i]).Append('>');
                    stack.RemoveRange(idx, stack.Count - idx);
                    continue;
                }

                bool selfClosing = t.EndsWith("/>");
                string inner = t.Substring(1, t.Length - (selfClosing ? 3 : 2));
                int n = 0;
                while (n < inner.Length && !char.IsWhiteSpace(inner[n]) && inner[n] != '/') n++;
                string tag = inner.Substring(0, n);
                sb.Append('<').Append(tag);
                var seen = new HashSet<string>();
                foreach (var (key, value) in Attributes(inner.Substring(n)))
                {
                    if (!seen.Add(key)) continue;
                    sb.Append(' ').Append(key).Append("=\"").Append(EscapeAttr(value)).Append('"');
                }
                if (selfClosing) sb.Append(" />");
                else { sb.Append('>'); stack.Add(tag); }
            }
            AppendText(sb, xml.Substring(pos));
            for (int i = stack.Count - 1; i >= 0; i--) sb.Append("</").Append(stack[i]).Append('>');
            return sb.ToString();
        }

        private static IEnumerable<(string, string)> Attributes(string s)
        {
            int i = 0;
            while (i < s.Length)
            {
                while (i < s.Length && (char.IsWhiteSpace(s[i]) || s[i] == '/')) i++;
                int start = i;
                while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] != '=' && s[i] != '/') i++;
                if (i == start) { i++; continue; }
                string name = s.Substring(start, i - start);
                int j = i;
                while (j < s.Length && char.IsWhiteSpace(s[j])) j++;
                if (j < s.Length && s[j] == '=')
                {
                    j++;
                    while (j < s.Length && char.IsWhiteSpace(s[j])) j++;
                    string value;
                    if (j < s.Length && (s[j] == '"' || s[j] == '\''))
                    {
                        char q = s[j];
                        int end = s.IndexOf(q, j + 1);
                        if (end < 0) end = s.Length;
                        value = s.Substring(j + 1, end - j - 1);
                        i = end + 1;
                    }
                    else
                    {
                        int end = j;
                        while (end < s.Length && !char.IsWhiteSpace(s[end])) end++;
                        value = s.Substring(j, end - j);
                        i = end;
                    }
                    yield return (name, value);
                }
                else
                {
                    yield return (name, "");
                    i = j;
                }
            }
        }

        private static void AppendText(StringBuilder sb, string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '&' && !Entity.IsMatch(text.Substring(i, System.Math.Min(12, text.Length - i)))) sb.Append("&amp;");
                else if (c == '<') sb.Append("&lt;");
                else sb.Append(c);
            }
        }

        private static string EscapeAttr(string v)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < v.Length; i++)
            {
                char c = v[i];
                if (c == '&' && !Entity.IsMatch(v.Substring(i, System.Math.Min(12, v.Length - i)))) sb.Append("&amp;");
                else if (c == '<') sb.Append("&lt;");
                else if (c == '"') sb.Append("&quot;");
                else sb.Append(c);
            }
            return sb.ToString();
        }
    }
}
