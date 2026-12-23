using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Redback.Components.AgentBridge
{
    /// <summary>
    /// Describes how to work with one AI chat website: how to recognise it, where its code blocks and input box are,
    /// and how text gets into the box. Plain data (selectors, no scripts), so profiles can be shared as files safely.
    /// </summary>
    internal sealed class SiteProfile
    {
        public string Name { get; set; } = "";

        /// <summary>Host names (or fragments of them) this profile applies to, e.g. "claude.ai". Case-insensitive.</summary>
        public List<string> Match { get; set; } = new List<string>();

        /// <summary>Where "open" goes when nothing else is given. Optional.</summary>
        public string StartUrl { get; set; } = "";

        /// <summary>CSS selector for a code block (the element that holds one block of code).</summary>
        public string CodeBlockSelector { get; set; } = "pre";

        /// <summary>CSS selector, inside the code block, for the element holding the code text. Empty = the block itself.</summary>
        public string CodeSelector { get; set; } = "code";

        /// <summary>Where the Run button goes: "before" or "after" the code block.</summary>
        public string ButtonPlacement { get; set; } = "before";

        /// <summary>Blocks with less code than this are ignored (still streaming in, or not code).</summary>
        public int MinCodeLength { get; set; } = 20;

        /// <summary>CSS selector for the chat's prompt box. Empty or no match = find it automatically.</summary>
        public string InputSelector { get; set; } = "";

        /// <summary>"auto" (try paste, then typing), "paste", "value" (plain text boxes), or "insertText" (simulated typing).</summary>
        public string InsertMethod { get; set; } = "auto";

        /// <summary>CSS selector for the send button. Only used when AutoSend is on.</summary>
        public string SendSelector { get; set; } = "";

        /// <summary>Press send automatically after a result is inserted (never for the context file).</summary>
        public bool AutoSend { get; set; }

        public string Notes { get; set; } = "";

        [JsonIgnore] public bool BuiltIn { get; set; }          // ships with Redback
        [JsonIgnore] public bool Customised { get; set; }       // a built-in the user has changed

        public SiteProfile Clone()
        {
            var c = (SiteProfile)MemberwiseClone();
            c.Match = new List<string>(Match);
            return c;
        }

        public static readonly string[] InsertMethods = { "auto", "paste", "value", "insertText" };
        public static readonly string[] Placements = { "before", "after" };
    }

    internal static class SiteProfiles
    {
        const string Format = "redbackSiteProfiles";
        static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Redback", "AgentBridge", "sites");

        public static SiteProfile Generic() => new SiteProfile
        {
            Name = "Generic (any site)",
            Notes = "Used when no other profile matches. Looks for standard code blocks (pre) and finds the prompt box automatically.",
            BuiltIn = true,
        };

        public static List<SiteProfile> BuiltIns() => new List<SiteProfile>
        {
            new SiteProfile
            {
                Name = "Claude",
                Match = { "claude.ai" },
                StartUrl = "https://claude.ai/new",
                InputSelector = "[data-testid='chat-input'], div.ProseMirror[contenteditable='true']",
                InsertMethod = "paste",
                SendSelector = "button[aria-label='Send message']",
                Notes = "Built in. Long text pasted into Claude becomes an attachment chip; that is Claude's own behaviour. Ask Claude to reply with code in the chat, not as a file.",
                BuiltIn = true,
            },
            Generic(),
        };

        /// <summary>Built-ins first, with any user file of the same name replacing it; then the user's own profiles.</summary>
        public static List<SiteProfile> LoadAll()
        {
            var list = BuiltIns();
            foreach (var file in SafeFiles())
            {
                try
                {
                    foreach (var p in Parse(File.ReadAllText(file), out _))
                    {
                        int i = list.FindIndex(x => string.Equals(x.Name, p.Name, StringComparison.OrdinalIgnoreCase));
                        if (i >= 0) { p.BuiltIn = true; p.Customised = true; list[i] = p; }
                        else list.Add(p);
                    }
                }
                catch { /* a broken file must never stop the browser opening */ }
            }
            return list;
        }

        static IEnumerable<string> SafeFiles()
        {
            try { return Directory.Exists(Dir) ? Directory.GetFiles(Dir, "*.json").OrderBy(f => f).ToArray() : new string[0]; }
            catch { return new string[0]; }
        }

        /// <summary>The profile for this address: the first whose Match fragments appear in the host, else Generic.</summary>
        public static SiteProfile ForUrl(string url)
        {
            var all = LoadAll();
            string host = "";
            try { host = new Uri(url).Host; } catch { }
            if (host.Length > 0)
            {
                // User profiles win over built-ins when both match.
                var hit = all.Where(p => p.Customised || !p.BuiltIn).FirstOrDefault(p => Matches(p, host))
                          ?? all.FirstOrDefault(p => Matches(p, host));
                if (hit != null) return hit;
            }
            return all.First(p => p.Name == Generic().Name);
        }

        static bool Matches(SiteProfile p, string host) =>
            p.Match.Any(m => !string.IsNullOrWhiteSpace(m) && host.IndexOf(m.Trim(), StringComparison.OrdinalIgnoreCase) >= 0);

        // ---------------- save / delete ----------------

        public static string Save(SiteProfile p)
        {
            Normalise(p);
            Directory.CreateDirectory(Dir);
            var path = Path.Combine(Dir, FileName(p.Name));
            File.WriteAllText(path, ExportText(new[] { p }));
            return path;
        }

        /// <summary>Removes the user's file. For a built-in this resets it to the shipped version.</summary>
        public static void Delete(string name)
        {
            var path = Path.Combine(Dir, FileName(name));
            if (File.Exists(path)) File.Delete(path);
        }

        static string FileName(string name)
        {
            var clean = new string(name.Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '-').ToArray()).Trim('-');
            return (clean.Length == 0 ? "site" : clean.ToLowerInvariant()) + ".json";
        }

        // ---------------- export / import ----------------

        public static string ExportText(IEnumerable<SiteProfile> profiles)
        {
            var doc = new Dictionary<string, object> { [Format] = 1, ["profiles"] = profiles.ToList() };
            return JsonSerializer.Serialize(doc, Json);
        }

        /// <summary>
        /// Reads profiles from shared text: a file written by <see cref="ExportText"/>, or one bare profile object.
        /// Invalid entries are skipped and described in <paramref name="problems"/>.
        /// </summary>
        public static List<SiteProfile> Parse(string text, out List<string> problems)
        {
            problems = new List<string>();
            var result = new List<SiteProfile>();
            JsonElement root;
            try
            {
                using (var doc = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }))
                    root = doc.RootElement.Clone();
            }
            catch (JsonException ex) { problems.Add("Not valid JSON: " + ex.Message); return result; }

            IEnumerable<JsonElement> items;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("profiles", out var arr) && arr.ValueKind == JsonValueKind.Array) items = arr.EnumerateArray().ToList();
            else if (root.ValueKind == JsonValueKind.Object) items = new[] { root };
            else if (root.ValueKind == JsonValueKind.Array) items = root.EnumerateArray().ToList();
            else { problems.Add("Expected a profile or a list of profiles."); return result; }

            int n = 0;
            foreach (var item in items)
            {
                n++;
                try
                {
                    var p = JsonSerializer.Deserialize<SiteProfile>(item.GetRawText(), Json);
                    var err = Validate(p);
                    if (err != null) { problems.Add("Profile " + n + ": " + err); continue; }
                    Normalise(p);
                    result.Add(p);
                }
                catch (Exception ex) { problems.Add("Profile " + n + ": " + ex.Message); }
            }
            return result;
        }

        static string Validate(SiteProfile p)
        {
            if (p == null) return "empty";
            if (string.IsNullOrWhiteSpace(p.Name)) return "it has no name";
            if (p.Name.Length > 60) return "the name is too long";
            if (p.Match == null || p.Match.All(string.IsNullOrWhiteSpace)) return "'" + p.Name + "' has no match (a host name such as claude.ai)";
            if (!string.IsNullOrEmpty(p.StartUrl) && !(p.StartUrl.StartsWith("https://") || p.StartUrl.StartsWith("http://"))) return "'" + p.Name + "': startUrl must begin with http:// or https://";
            foreach (var sel in new[] { p.CodeBlockSelector, p.CodeSelector, p.InputSelector, p.SendSelector })
                if (sel != null && sel.Length > 500) return "'" + p.Name + "': a selector is too long";
            return null;
        }

        /// <summary>Fills gaps and snaps values to the allowed ones, so a hand-edited file cannot break the browser.</summary>
        static void Normalise(SiteProfile p)
        {
            p.Name = p.Name.Trim();
            p.Match = (p.Match ?? new List<string>()).Select(m => (m ?? "").Trim()).Where(m => m.Length > 0).Distinct().ToList();
            p.StartUrl = (p.StartUrl ?? "").Trim();
            if (string.IsNullOrWhiteSpace(p.CodeBlockSelector)) p.CodeBlockSelector = "pre";
            p.CodeSelector = p.CodeSelector ?? "";
            p.InputSelector = (p.InputSelector ?? "").Trim();
            p.SendSelector = (p.SendSelector ?? "").Trim();
            p.Notes = p.Notes ?? "";
            if (!SiteProfile.Placements.Contains(p.ButtonPlacement)) p.ButtonPlacement = "before";
            if (!SiteProfile.InsertMethods.Contains(p.InsertMethod)) p.InsertMethod = "auto";
            if (p.MinCodeLength < 0) p.MinCodeLength = 0;
            if (p.MinCodeLength > 2000) p.MinCodeLength = 2000;
        }

        /// <summary>What the page script needs, as the JSON message the browser sends after each page load.</summary>
        public static string ConfigMessage(SiteProfile p) => JsonSerializer.Serialize(new
        {
            type = "config",
            config = new { p.CodeBlockSelector, p.CodeSelector, p.ButtonPlacement, p.MinCodeLength, profile = p.Name }
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    }
}
