using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Redback.Components.AgentBridge
{
    public enum ScriptKind { Collect, Run }

    /// <summary>First-line metadata an agent puts in a script: <c># redback: id=x kind=collect purpose="..."</c></summary>
    public sealed class ScriptHeader
    {
        public string Id = "";
        public ScriptKind Kind = ScriptKind.Run;
        public bool KindDeclared;
        public string Purpose = "";
        public bool IsGraph;

        static readonly Regex HeaderLine = new Regex(@"^\s*(?:#|//)\s*redback:\s*(?<body>.*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex Pair = new Regex(@"(?<k>\w+)\s*=\s*(?:""(?<v>[^""]*)""|(?<v>\S+))", RegexOptions.Compiled);

        public static ScriptHeader Parse(string text, string fallbackId)
        {
            var h = new ScriptHeader { Id = fallbackId };
            if (text != null && text.TrimStart().StartsWith("{"))
            {
                h.IsGraph = true;
                try
                {
                    using (var doc = System.Text.Json.JsonDocument.Parse(text, new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true }))
                    {
                        if (doc.RootElement.TryGetProperty("redback", out var rb) && rb.ValueKind == System.Text.Json.JsonValueKind.Object)
                        {
                            if (rb.TryGetProperty("id", out var id) && id.ValueKind == System.Text.Json.JsonValueKind.String && id.GetString().Length > 0) h.Id = Sanitize(id.GetString());
                            if (rb.TryGetProperty("purpose", out var pu) && pu.ValueKind == System.Text.Json.JsonValueKind.String) h.Purpose = pu.GetString();
                            if (rb.TryGetProperty("kind", out var k) && k.ValueKind == System.Text.Json.JsonValueKind.String)
                            {
                                h.KindDeclared = true;
                                h.Kind = k.GetString().Equals("collect", StringComparison.OrdinalIgnoreCase) ? ScriptKind.Collect : ScriptKind.Run;
                            }
                        }
                    }
                }
                catch { /* invalid JSON is reported when the graph is built */ }
                return h;
            }
            using (var reader = new StringReader(text ?? ""))
            {
                string line; int n = 0;
                while ((line = reader.ReadLine()) != null && n++ < 15)
                {
                    var m = HeaderLine.Match(line);
                    if (!m.Success) continue;
                    foreach (Match p in Pair.Matches(m.Groups["body"].Value))
                    {
                        var k = p.Groups["k"].Value.ToLowerInvariant();
                        var v = p.Groups["v"].Value;
                        if (k == "id" && v.Length > 0) h.Id = Sanitize(v);
                        else if (k == "purpose") h.Purpose = v;
                        else if (k == "kind")
                        {
                            h.KindDeclared = true;
                            h.Kind = v.Equals("collect", StringComparison.OrdinalIgnoreCase) ? ScriptKind.Collect : ScriptKind.Run;
                        }
                    }
                    break;
                }
            }
            return h;
        }

        public static string Sanitize(string s)
        {
            var sb = new StringBuilder();
            foreach (var c in s) sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '-');
            var r = sb.ToString().Trim('-');
            return r.Length == 0 ? "script" : (r.Length > 60 ? r.Substring(0, 60) : r);
        }
    }

    /// <summary>The shared folder that is the contract between the agent (via the user) and Grasshopper.</summary>
    public sealed class AgentWorkspace
    {
        public string Root { get; }
        public string Inbox => Path.Combine(Root, "inbox");
        public string Results => Path.Combine(Root, "results");
        public string Archive => Path.Combine(Root, "archive");
        public string Staging => Path.Combine(Root, ".staging");
        public string ContextFile => Path.Combine(Root, "agent-context.md");
        public string LogFile => Path.Combine(Root, "runs.jsonl");
        public string LatestResult => Path.Combine(Results, "latest.json");

        public static string DefaultRoot =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "RedbackAgent");

        public AgentWorkspace(string root)
        {
            Root = string.IsNullOrWhiteSpace(root) ? DefaultRoot : Path.GetFullPath(root);
        }

        public void Ensure()
        {
            foreach (var d in new[] { Root, Inbox, Results, Archive, Staging }) Directory.CreateDirectory(d);
        }

        public static string LanguageOf(string file)
        {
            if (file.EndsWith(".gh.json", StringComparison.OrdinalIgnoreCase)) return "graph";
            switch (Path.GetExtension(file).ToLowerInvariant())
            {
                case ".py": return "python";
                case ".cs": return "csharp";
                default: return null;
            }
        }

        /// <summary>Scripts waiting in the inbox, newest first.</summary>
        public List<string> ListScripts()
        {
            if (!Directory.Exists(Inbox)) return new List<string>();
            return Directory.EnumerateFiles(Inbox)
                .Where(f => LanguageOf(f) != null)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .ToList();
        }

        /// <summary>
        /// Saves clipboard text into the inbox. Takes the first fenced code block if the text is a chat
        /// reply, otherwise the whole text. Returns the saved path, or null if nothing usable was found.
        /// </summary>
        public string SaveFromText(string clipboard, out string message)
        {
            message = null;
            if (string.IsNullOrWhiteSpace(clipboard)) { message = "Clipboard is empty."; return null; }
            Ensure();

            Extract(clipboard, out var code, out var ext);

            var fallback = "script-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var header = ScriptHeader.Parse(code, fallback);
            var name = header.Id + ext;
            var path = Path.Combine(Inbox, name);
            if (File.Exists(path)) path = Path.Combine(Inbox, header.Id + "-" + DateTime.Now.ToString("HHmmss") + ext);

            File.WriteAllText(path, code.Replace("\r\n", "\n").Replace("\n", Environment.NewLine), new UTF8Encoding(false));
            message = "Saved " + Path.GetFileName(path) + (header.KindDeclared || header.IsGraph ? "" : " (no header: treated as kind=run)");
            return path;
        }

        static void Extract(string text, out string code, out string ext)
        {
            string fenceLang = null;
            code = text;
            var fence = Regex.Match(text, @"```[ \t]*(?<lang>[\w#+\-]*)[ \t]*\r?\n(?<code>.*?)\r?\n[ \t]*```", RegexOptions.Singleline);
            if (fence.Success) { code = fence.Groups["code"].Value; fenceLang = fence.Groups["lang"].Value.ToLowerInvariant(); }

            ext = null;
            if (fenceLang == "python" || fenceLang == "py" || fenceLang == "python3") ext = ".py";
            else if (fenceLang == "csharp" || fenceLang == "cs" || fenceLang == "c#") ext = ".cs";
            else if (fenceLang == "json" || fenceLang == "grasshopper" || fenceLang == "gh") ext = ".gh.json";
            if (ext == null) ext = GuessExtension(code);
        }

        /// <summary>
        /// Strict check used by the clipboard watcher, which sees everything the user copies: only text that clearly came from the
        /// agent counts, i.e. a graph spec with a "redback" object or a script with a "redback:" header. Pasting by hand is more forgiving.
        /// </summary>
        public static bool LooksRunnable(string text, out ScriptHeader header, out string language)
        {
            header = null; language = null;
            if (string.IsNullOrWhiteSpace(text) || text.Length > 400_000) return false;
            Extract(text, out var code, out var ext);
            var h = ScriptHeader.Parse(code, "clipboard");
            bool ok = h.IsGraph ? code.Contains("\"redback\"") : h.KindDeclared;
            if (!ok) return false;
            header = h;
            language = ext == ".py" ? "Python" : ext == ".cs" ? "C#" : "Grasshopper graph";
            return true;
        }

        /// <summary>Strips a code fence if present and names the language, for snippets without a redback header.</summary>
        public static string GuessLanguage(string text, out string code)
        {
            Extract(text, out code, out var ext);
            return ext == ".py" ? "Python" : ext == ".cs" ? "C#" : "Grasshopper graph";
        }

        static string GuessExtension(string code)
        {
            if (code.TrimStart().StartsWith("{") && code.Contains("\"components\"")) return ".gh.json";
            if (Regex.IsMatch(code, @"^\s*(using\s+[\w.]+;|namespace\s|var\s+\w+\s*=|public\s+class|static\s+void\s)", RegexOptions.Multiline)
                && !Regex.IsMatch(code, @"^\s*(import\s+\w|from\s+[\w.]+\s+import|def\s+\w+\()", RegexOptions.Multiline))
                return ".cs";
            if (code.Contains(";") && code.Contains("{") && !code.Contains("def ")) return ".cs";
            return ".py";
        }
    }
}
