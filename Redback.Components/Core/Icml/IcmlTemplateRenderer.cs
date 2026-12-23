using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Redback.Components.Core.Jinja;

namespace Redback.Components.Core.Icml
{
    /// <summary>
    /// Port of the RenderICMLTemplate script: renders the Jinja2 expressions inside an ICML template's
    /// element text once per JSON context. Parsing and serialisation reproduce Python's
    /// xml.etree.ElementTree (comments/PIs dropped, " />" empty tags, ET attribute escaping).
    /// </summary>
    public static class IcmlTemplateRenderer
    {
        private const string XmlDecl = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>";
        private const string AidStyle = "<?aid style=\"50\" type=\"snippet\" readerVersion=\"6.0\" featureSet=\"257\" product=\"20.4(4)\" ?>";
        private const string AidSnippet = "<?aid SnippetType=\"InCopyInterchange\"?>";

        /// <summary>Returns one list of output lines per context.</summary>
        public static List<List<string>> Render(IList<string> template, IList<string> contexts)
        {
            XElement root = LoadTemplate(template);
            int id = 0;
            MapIds(root, "", ref id);

            var results = new List<List<string>>();
            foreach (var contextJson in contexts)
            {
                var clone = new XElement(root);
                var vars = CleanKeys(ParseContext(contextJson));

                foreach (var el in clone.DescendantsAndSelf().ToList())
                {
                    string text = GetText(el);
                    if (text == null || !text.Contains("{{")) continue;
                    // jinja2's render(**context) works on a fresh copy each time
                    SetText(el, new JinjaTemplate(text).Render(new Dictionary<string, object>(vars)));
                }

                var group = clone.Element("RootCharacterStyleGroup");
                if (group != null && group.Elements().Any()) group.Add(ChangeStyle());

                var sb = new StringBuilder("<?xml version='1.0' encoding='utf-8'?>\n");
                Write(sb, clone);
                var lines = sb.ToString().Split('\n').ToList();
                lines.InsertRange(1, new[] { AidStyle, AidSnippet });
                results.Add(lines);
            }
            return results;
        }

        // ------------------------------------------------------------------ input

        private static XElement LoadTemplate(IList<string> template)
        {
            string fromFile = null;
            foreach (var item in template)
            {
                try { if (!string.IsNullOrEmpty(item) && File.Exists(item)) fromFile = item; }
                catch { }
            }

            XDocument doc;
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
            if (fromFile != null)
            {
                using (var reader = XmlReader.Create(fromFile, settings))
                    doc = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
            }
            else
            {
                var lines = template.ToList();
                if (!lines.Contains("<?aid Snippet")) lines.Insert(0, AidSnippet);
                if (!lines.Contains("<?aid style")) lines.Insert(0, AidStyle);
                if (!lines.Contains("<?xml version")) lines.Insert(0, XmlDecl);
                using (var reader = XmlReader.Create(new StringReader(string.Join("\n", lines)), settings))
                    doc = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
            }

            var root = doc.Root ?? throw new InvalidOperationException("Template has no root element");
            // ElementTree keeps neither comments nor processing instructions, and reads CDATA as text.
            foreach (var n in root.DescendantNodes().Where(n => n is XComment || n is XProcessingInstruction).ToList()) n.Remove();
            foreach (var c in root.DescendantNodes().OfType<XCData>().ToList()) c.ReplaceWith(new XText(c.Value));
            return root;
        }

        /// <summary>The original tagged every element with uuid/parent attributes (kept in the output).</summary>
        private static void MapIds(XElement e, string parent, ref int id)
        {
            string mine = (id++).ToString(System.Globalization.CultureInfo.InvariantCulture);
            e.SetAttributeValue("uuid", mine);
            e.SetAttributeValue("parent", parent);
            foreach (var child in e.Elements()) MapIds(child, mine, ref id);
        }

        private static Dictionary<string, object> ParseContext(string json)
        {
            JsonDocument doc;
            try { doc = JsonDocument.Parse(json); }
            catch (JsonException ex) { throw new TemplateError("Context is not valid JSON: " + ex.Message); }
            using (doc)
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    throw new TemplateError("Context must be a JSON object");
                return (Dictionary<string, object>)Py.FromJson(doc.RootElement);
            }
        }

        private static readonly (string from, string to)[] KeyReplacements =
        {
            (" ", ""), ("-", "_"), ("/", ""), ("\\", ""), ("&", "AND"), ("(", ""), (")", ""),
        };

        /// <summary>Make top-level keys usable as Jinja names ("Gross Area" -> GrossArea) and turn nulls into "-".</summary>
        public static Dictionary<string, object> CleanKeys(Dictionary<string, object> d)
        {
            var rename = new Dictionary<string, object>();
            var drop = new HashSet<string>();
            foreach (var kv in d)
            {
                string key = kv.Key;
                foreach (var (from, to) in KeyReplacements)
                {
                    string next = key.Replace(from, to);
                    if (next != key) drop.Add(kv.Key);
                    key = next;
                }
                rename[key] = kv.Value ?? "-";
            }
            foreach (var kv in rename) d[kv.Key] = kv.Value;
            foreach (var k in drop) d.Remove(k);
            return d;
        }

        // ------------------------------------------------------------------ element text (ET .text)

        private static string GetText(XElement e)
        {
            string text = null;
            foreach (var n in e.Nodes())
            {
                if (n is XText t) text = (text ?? "") + t.Value;
                else if (n is XElement) break;
            }
            return text;
        }

        private static void SetText(XElement e, string value)
        {
            foreach (var t in e.Nodes().TakeWhile(n => !(n is XElement)).OfType<XText>().ToList()) t.Remove();
            if (!string.IsNullOrEmpty(value)) e.AddFirst(new XText(value));
        }

        private static XElement ChangeStyle() =>
            new XElement("CharacterStyle",
                new XAttribute("Self", "CharacterStyle/CHANGE"),
                new XAttribute("Imported", "false"),
                new XAttribute("SplitDocument", "false"),
                new XAttribute("EmitCss", "true"),
                new XAttribute("StyleUniqueId", "b7777f5a-b2e2-41dd-923b-a36b7a2ff1cc"),
                new XAttribute("IncludeClass", "true"),
                new XAttribute("ExtendedKeyboardShortcut", "0 0 0"),
                new XAttribute("KeyboardShortcut", "0 0"),
                new XAttribute("Name", "CHANGE"),
                new XAttribute("FillColor", "Color/C=15 M=100 Y=100 K=0"),
                new XAttribute("AppliedLanguage", "$ID/English: USA"),
                new XElement("Properties",
                    new XElement("BasedOn", new XAttribute("type", "string"), "$ID/[No character style]"),
                    new XElement("PreviewColor", new XAttribute("type", "enumeration"), "Nothing")));

        // ------------------------------------------------------------------ ElementTree-style output

        private static void Write(StringBuilder sb, XElement e)
        {
            string name = QName(e, e.Name);
            sb.Append('<').Append(name);
            foreach (var a in e.Attributes())
                sb.Append(' ').Append(QName(e, a.Name)).Append("=\"").Append(EscapeAttr(a.Value)).Append('"');

            if (!e.Nodes().Any(n => n is XElement || (n is XText t && t.Value.Length > 0)))
            {
                sb.Append(" />");
                return;
            }
            sb.Append('>');
            foreach (var n in e.Nodes())
            {
                if (n is XText t) sb.Append(EscapeText(t.Value));
                else if (n is XElement child) Write(sb, child);
            }
            sb.Append("</").Append(name).Append('>');
        }

        private static string QName(XElement scope, XName n)
        {
            if (n.Namespace == XNamespace.None) return n.LocalName;
            if (n.Namespace == XNamespace.Xmlns) return "xmlns:" + n.LocalName;
            string prefix = scope.GetPrefixOfNamespace(n.Namespace);
            return string.IsNullOrEmpty(prefix) ? n.LocalName : prefix + ":" + n.LocalName;
        }

        private static string EscapeText(string s) =>
            s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

        private static string EscapeAttr(string s) =>
            s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;")
             .Replace("\r", "&#13;").Replace("\n", "&#10;").Replace("\t", "&#09;");
    }
}
