using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Special;
using Grasshopper.Kernel.Types;
using Instances = Grasshopper.Instances;

namespace Redback.Components.AgentBridge
{
    /// <summary>
    /// Builds a Grasshopper definition on the canvas from a JSON "graph spec" written by an AI agent:
    /// native components, wires and typed values, with script components as a fallback for steps that
    /// native components cannot do. Either everything is added (as one undo step) or nothing is.
    ///
    /// Spec shape:
    ///   { "redback": { "id": "...", "kind": "run", "purpose": "..." },
    ///     "find": ["offset curve"],                                   // optional: look components up, no building
    ///     "components": [ { "id": "r", "type": "Number Slider", "set": { "min": 1, "max": 20, "value": 5 } },
    ///                     { "id": "c", "type": "Circle CNR" },
    ///                     { "id": "s", "type": "Python 3 Script", "code": "a = x * 2", "inputs": ["x"], "outputs": ["a"] } ],
    ///     "wires": [ ["r", "c:Radius"] ] }
    /// </summary>
    public static class GraphBuilder
    {
        const int MaxComponents = 200;

        sealed class Item
        {
            public string Id, Type;
            public JsonElement Spec;
            public IGH_DocumentObject Obj;
            public bool HasPosition;
            public int Layer;
        }

        // ------------------------------------------------------------------ build

        public static RunResult Build(AgentWorkspace ws, string path, GH_Document doc)
        {
            ws.Ensure();
            var sw = Stopwatch.StartNew();
            var r = new RunResult { StartedUtc = DateTime.UtcNow, File = Path.GetFileName(path), Language = "graph", Kind = "graph", Transaction = "none (canvas only)" };
            var added = new List<IGH_DocumentObject>();
            try
            {
                var text = File.ReadAllText(path);
                r.Sha256 = AgentRunner.Sha(text);
                var header = ScriptHeader.Parse(text, ScriptHeader.Sanitize(Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(path))));
                r.Id = header.Id;

                using (var jd = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }))
                {
                    var root = jd.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) throw new ArgumentException("The spec must be a JSON object.");
                    var graph = new JsonObject();

                    if (root.TryGetProperty("find", out var find) && find.ValueKind == JsonValueKind.Array)
                        graph["found"] = Find(find.EnumerateArray().Select(e => e.GetString()).Where(q => !string.IsNullOrWhiteSpace(q)).ToList());

                    var items = ParseItems(root);
                    if (items.Count == 0)
                    {
                        r.Status = "ok";
                        graph["note"] = graph["found"] != null ? "Lookup only: nothing was added to the canvas." : "The spec has no components.";
                        r.Graph = graph;
                    }
                    else
                    {
                        if (doc == null) throw new InvalidOperationException("No Grasshopper document to build in.");
                        BuildInto(doc, root, items, added, graph, header.Id);
                        r.Graph = graph;
                        r.Status = "ok";
                    }
                }
            }
            catch (Exception ex)
            {
                r.Status = "error";
                r.Error = (ex is JsonException ? "Invalid JSON: " : "") + ex.Message;
                if (added.Count > 0 && doc != null)
                {
                    try { doc.RemoveObjects(added, false); doc.NewSolution(false); r.Error += "  (Nothing was added: partial changes were removed.)"; }
                    catch (Exception rb) { r.Error += "  (Rollback failed: " + rb.Message + ")"; }
                }
            }
            finally
            {
                sw.Stop();
                r.DurationMs = sw.ElapsedMilliseconds;
            }

            if (r.Id.Length == 0) r.Id = ScriptHeader.Sanitize(Path.GetFileNameWithoutExtension(path));
            AgentRunner.Persist(ws, path, r);
            return r;
        }

        static List<Item> ParseItems(JsonElement root)
        {
            var items = new List<Item>();
            if (!root.TryGetProperty("components", out var comps) || comps.ValueKind != JsonValueKind.Array) return items;
            if (comps.GetArrayLength() > MaxComponents) throw new ArgumentException("Too many components (max " + MaxComponents + ").");

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int n = 0;
            foreach (var c in comps.EnumerateArray())
            {
                n++;
                if (c.ValueKind != JsonValueKind.Object) throw new ArgumentException("components[" + (n - 1) + "] must be an object.");
                var type = Str(c, "type") ?? throw new ArgumentException("components[" + (n - 1) + "] has no \"type\".");
                var id = Str(c, "id") ?? ("c" + n);
                if (!seen.Add(id)) throw new ArgumentException("Duplicate component id '" + id + "'.");
                items.Add(new Item { Id = id, Type = type, Spec = c, HasPosition = c.TryGetProperty("x", out _) && c.TryGetProperty("y", out _) });
            }
            return items;
        }

        static void BuildInto(GH_Document doc, JsonElement root, List<Item> items, List<IGH_DocumentObject> added, JsonObject graph, string specId)
        {
            // 1. Resolve every type first so all unknown names are reported in one go.
            var problems = new List<string>();
            var proxies = new Dictionary<Item, IGH_ObjectProxy>();
            foreach (var it in items)
            {
                try { proxies[it] = ResolveProxy(it.Type); }
                catch (Exception ex) { problems.Add("component '" + it.Id + "': " + ex.Message); }
            }
            if (problems.Count > 0) throw new ArgumentException(string.Join("\n", problems));

            // 2. Create and add them (no solution yet), then configure.
            var existing = doc.Objects.ToList();
            foreach (var it in items)
            {
                var obj = proxies[it].CreateInstance();
                obj.CreateAttributes();
                if (it.HasPosition) obj.Attributes.Pivot = new PointF((float)it.Spec.GetProperty("x").GetDouble(), (float)it.Spec.GetProperty("y").GetDouble());
                var nick = Str(it.Spec, "nickname") ?? Str(it.Spec, "nick");
                if (nick != null) obj.NickName = nick;
                doc.AddObject(obj, false);
                obj.Attributes.PerformLayout();
                it.Obj = obj;
                added.Add(obj);
            }

            foreach (var it in items)
            {
                try { Configure(it); }
                catch (Exception ex) { throw new ArgumentException("component '" + it.Id + "' (" + it.Type + "): " + ex.Message); }
            }

            // 3. Wires.
            var byId = items.ToDictionary(i => i.Id, i => i, StringComparer.OrdinalIgnoreCase);
            var edges = new List<KeyValuePair<Item, Item>>();
            int wireCount = 0;
            if (root.TryGetProperty("wires", out var wires) && wires.ValueKind == JsonValueKind.Array)
            {
                foreach (var w in wires.EnumerateArray())
                {
                    string from, to;
                    if (w.ValueKind == JsonValueKind.Array && w.GetArrayLength() == 2) { from = w[0].GetString(); to = w[1].GetString(); }
                    else if (w.ValueKind == JsonValueKind.Object) { from = Str(w, "from"); to = Str(w, "to"); }
                    else throw new ArgumentException("Each wire must be [\"from\", \"to\"] or {\"from\":...,\"to\":...}.");
                    if (from == null || to == null) throw new ArgumentException("A wire is missing its from or to.");

                    var src = ResolveParam(byId, from, output: true);
                    var dst = ResolveParam(byId, to, output: false);
                    if (!dst.Sources.Contains(src)) dst.AddSource(src);
                    wireCount++;
                    edges.Add(new KeyValuePair<Item, Item>(byId[IdOf(from)], byId[IdOf(to)]));
                }
            }

            // 4. Position anything the agent did not place, left to right by wire depth, below existing content.
            Layout(items, edges, existing);

            // 5. One undo step for the whole thing, then solve.
            try { doc.UndoUtil.RecordAddObjectEvent("Agent: " + specId, added); } catch { /* undo is a convenience */ }
            doc.NewSolution(true);
            Instances.ActiveCanvas?.Refresh();

            // 6. Report what happened so the agent can fix problems.
            graph["created"] = new JsonArray(items.Select(i => (JsonNode)new JsonObject
            {
                ["id"] = i.Id,
                ["name"] = i.Obj.Name,
                ["guid"] = i.Obj.InstanceGuid.ToString(),
            }).ToArray());
            graph["wires"] = wireCount;

            var messages = new JsonArray();
            foreach (var it in items) CollectMessages(it, messages);
            graph["messages"] = messages;

            var reportIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("report", out var rep) && rep.ValueKind == JsonValueKind.Array)
                foreach (var e in rep.EnumerateArray()) if (e.ValueKind == JsonValueKind.String) reportIds.Add(e.GetString());
            var outputs = new JsonArray();
            foreach (var it in items)
                if (reportIds.Contains(it.Id) || IsTerminal(it.Obj) || it.Obj is GH_Panel) CollectOutputs(it, outputs);
            graph["outputs"] = outputs;
        }

        // ------------------------------------------------------------------ configure

        static void Configure(Item it)
        {
            var obj = it.Obj;
            if (it.Spec.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String)
                ScriptEdit.Apply(obj as IGH_Component ?? throw new ArgumentException("\"code\" is only for Python/C# script components."), code.GetString(),
                    it.Spec.TryGetProperty("inputs", out var ins) ? ins : (JsonElement?)null,
                    it.Spec.TryGetProperty("outputs", out var outs) ? outs : (JsonElement?)null);

            if (it.Spec.TryGetProperty("set", out var set) && set.ValueKind == JsonValueKind.Object)
                foreach (var kv in set.EnumerateObject()) ApplyProperty(obj, kv.Name, kv.Value);
        }

        /// <summary>nickname, enabled, preview; slider (min/max/decimals/value); toggle (value); panel (text...); or an unwired input by name.</summary>
        static void ApplyProperty(IGH_DocumentObject o, string key, JsonElement v)
        {
            switch (key.ToLowerInvariant())
            {
                case "nickname": case "nick": o.NickName = v.GetString(); return;
                case "enabled": if (o is IGH_ActiveObject ao) { ao.Locked = !v.GetBoolean(); return; } break;
                case "preview": if (o is IGH_PreviewObject po) { po.Hidden = !v.GetBoolean(); return; } break;
            }

            if (o is GH_NumberSlider s)
            {
                var sl = s.Slider;
                switch (key.ToLowerInvariant())
                {
                    case "min": sl.Minimum = (decimal)v.GetDouble(); return;
                    case "max": sl.Maximum = (decimal)v.GetDouble(); return;
                    case "decimals": sl.DecimalPlaces = v.GetInt32(); return;
                    case "integer": if (v.GetBoolean()) sl.Type = global::Grasshopper.GUI.Base.GH_SliderAccuracy.Integer; return;
                    case "value":
                        var d = (decimal)v.GetDouble();
                        if (d < sl.Minimum) sl.Minimum = d;     // widen rather than silently clamp
                        if (d > sl.Maximum) sl.Maximum = d;
                        s.SetSliderValue(d);
                        return;
                }
            }
            else if (o is GH_BooleanToggle t && key.Equals("value", StringComparison.OrdinalIgnoreCase)) { t.Value = v.GetBoolean(); return; }
            else if (o is GH_Panel p)
            {
                switch (key.ToLowerInvariant())
                {
                    case "text": case "value":
                        p.UserText = v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText();
                        return;
                    case "color": case "colour": p.Properties.Colour = ColorTranslator.FromHtml(v.GetString()); return;
                    case "note":
                        if (v.GetBoolean()) { p.Properties.Multiline = true; p.Properties.Wrap = true; p.Properties.DrawIndices = false; p.Properties.DrawPaths = false; }
                        return;
                }
            }

            if (o is IGH_Component comp)
            {
                var input = comp.Params.Input.FirstOrDefault(x => x.Name.Equals(key, StringComparison.OrdinalIgnoreCase) || x.NickName.Equals(key, StringComparison.OrdinalIgnoreCase));
                if (input != null) { SetPersistentValue(comp, input, v); return; }
                throw new ArgumentException("'" + key + "' is not a property or input of " + comp.Name + ". Inputs: " + string.Join(", ", comp.Params.Input.Select(x => x.Name + " (" + x.NickName + ")")));
            }
            throw new ArgumentException("Property '" + key + "' is not supported on " + o.Name + ".");
        }

        static void SetPersistentValue(IGH_Component comp, IGH_Param input, JsonElement v)
        {
            var set = input.GetType().GetMethods().FirstOrDefault(m =>
                m.Name == "SetPersistentData" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(object[]));
            if (set == null) throw new ArgumentException("Input '" + input.NickName + "' on " + comp.Name + " can't hold a typed value; wire a component to it instead.");

            object[] values = v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Select(ToValue).ToArray() : new[] { ToValue(v) };
            if (input.GetType().GetProperty("PersistentData")?.GetValue(input) is IGH_Structure existing) existing.Clear();
            set.Invoke(input, new object[] { values });
            input.ExpireSolution(false);
        }

        static object ToValue(JsonElement v)
        {
            switch (v.ValueKind)
            {
                case JsonValueKind.Number: return v.GetDouble();
                case JsonValueKind.True: return true;
                case JsonValueKind.False: return false;
                case JsonValueKind.String: return v.GetString();
                default: return v.GetRawText();
            }
        }

        // ------------------------------------------------------------------ lookup

        static readonly string NativeDir = SafeDir();
        static string SafeDir()
        {
            try { return Path.GetDirectoryName(typeof(GH_Component).Assembly.Location) ?? ""; } catch { return ""; }
        }

        /// <summary>True for components that ship with Grasshopper itself (its plug-in folder), as opposed to third-party plugins.</summary>
        static bool IsNative(IGH_ObjectProxy p)
        {
            string loc = "";
            try { loc = p.Location ?? ""; } catch { }
            if (NativeDir.Length > 0 && loc.StartsWith(NativeDir, StringComparison.OrdinalIgnoreCase)) return true;
            var file = Path.GetFileName(loc);
            return file.Equals("RhinoCodePlatform.GH.dll", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// "Name", "Category/Name" (category or subcategory), or a guid. Several plugins reuse native names,
        /// so a native Grasshopper component wins over a same-named plugin component.
        /// </summary>
        static IGH_ObjectProxy ResolveProxy(string type)
        {
            if (Guid.TryParse(type, out var g))
                return Instances.ComponentServer.EmitObjectProxy(g) ?? throw new ArgumentException("No component with guid " + type + ".");

            var live = Instances.ComponentServer.ObjectProxies.Where(p => !p.Obsolete).ToList();
            string name = type, scope = null;
            var slash = type.IndexOf('/');
            if (slash > 0) { scope = type.Substring(0, slash).Trim(); name = type.Substring(slash + 1).Trim(); }
            if (scope != null)
                live = live.Where(p => p.Desc.Category.Equals(scope, StringComparison.OrdinalIgnoreCase) || p.Desc.SubCategory.Equals(scope, StringComparison.OrdinalIgnoreCase)).ToList();

            var byName = live.Where(p => p.Desc.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
            var byNick = live.Where(p => p.Desc.NickName.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var tier in new[] { byName, byNick })
            {
                if (tier.Count == 1) return tier[0];
                // a component beats a same-named parameter ("Circle" is both), and native beats plugin
                var components = tier.Where(p => p.Desc.Category != "Params").ToList();
                if (components.Count == 1) return components[0];
                var native = tier.Where(IsNative).ToList();
                if (native.Count == 1) return native[0];
                var nativeComponents = native.Where(p => p.Desc.Category != "Params").ToList();
                if (nativeComponents.Count == 1) return nativeComponents[0];
            }

            var exact = byName.Count > 1 ? byName : byNick;
            var shown = (exact.Count > 1 ? exact : live.Where(p => p.Exposure != GH_Exposure.hidden && p.Desc.Name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0).Take(8).ToList())
                .Select(p => p.Desc.Name + " [" + p.Desc.Category + "/" + p.Desc.SubCategory + "]" + (IsNative(p) ? " native" : " plugin") + " guid " + p.Guid);
            throw new ArgumentException("'" + type + "' did not match exactly one component. Write \"Category/Name\" (e.g. \"Transform/Rotate\") or use a guid. Candidates: " + string.Join("; ", shown));
        }

        static string IdOf(string spec) { var i = spec.IndexOf(':'); return i < 0 ? spec : spec.Substring(0, i); }

        static IGH_Param ResolveParam(Dictionary<string, Item> byId, string spec, bool output)
        {
            var id = IdOf(spec);
            var colon = spec.IndexOf(':');
            var which = colon < 0 ? null : spec.Substring(colon + 1);
            if (!byId.TryGetValue(id, out var it)) throw new ArgumentException("Wire refers to unknown component id '" + id + "'. Known ids: " + string.Join(", ", byId.Keys));

            if (it.Obj is IGH_Param param) return param;
            if (it.Obj is IGH_Component comp)
            {
                var list = output ? comp.Params.Output : comp.Params.Input;
                if (list.Count == 0) throw new ArgumentException(comp.Name + " has no " + (output ? "outputs" : "inputs") + ".");
                if (which == null)
                {
                    // A script component's first output is "out" (its printed text); the first user output is the useful default.
                    bool isScript = comp.GetType().GetMethod("SetSource", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.FlattenHierarchy, null, new[] { typeof(string) }, null) != null;
                    return output && isScript && list.Count > 1 && list[0].Name == "out" ? list[1] : list[0];
                }
                if (int.TryParse(which, out var idx))
                    return idx >= 0 && idx < list.Count ? list[idx] : throw new ArgumentException(comp.Name + " has no " + (output ? "output" : "input") + " index " + idx + " (0.." + (list.Count - 1) + ").");
                var hit = list.FirstOrDefault(p => p.Name.Equals(which, StringComparison.OrdinalIgnoreCase) || p.NickName.Equals(which, StringComparison.OrdinalIgnoreCase));
                return hit ?? throw new ArgumentException(comp.Name + " has no " + (output ? "output" : "input") + " '" + which + "'. Available: " + string.Join(", ", list.Select(p => p.Name + " (" + p.NickName + ")")));
            }
            throw new ArgumentException("'" + spec + "' cannot be wired.");
        }

        /// <summary>Search the component library. Used by the spec's "find" list and for the context cheat sheet.</summary>
        public static JsonObject Find(List<string> queries)
        {
            var result = new JsonObject();
            foreach (var q in queries)
            {
                var terms = q.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                var hits = Instances.ComponentServer.ObjectProxies
                    .Where(p => !p.Obsolete && p.Exposure != GH_Exposure.hidden)
                    .Select(p => new { p, score = Score(p, q, terms) })
                    .Where(x => x.score > 0)
                    .OrderByDescending(x => x.score)
                    .Take(8)
                    .Select(x => Describe(x.p))
                    .ToArray();
                result[q] = new JsonArray(hits.Select(h => (JsonNode)h).ToArray());
            }
            return result;
        }

        static int Score(IGH_ObjectProxy p, string query, string[] terms)
        {
            var name = p.Desc.Name ?? ""; var nick = p.Desc.NickName ?? "";
            if (name.Equals(query, StringComparison.OrdinalIgnoreCase)) return 100;
            if (nick.Equals(query, StringComparison.OrdinalIgnoreCase)) return 90;
            var hay = name + " " + nick + " " + p.Desc.Category + " " + p.Desc.SubCategory + " " + p.Desc.Description;
            if (!terms.All(t => hay.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0)) return 0;
            return name.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 70 : name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ? 50 : 10;
        }

        static JsonObject Describe(IGH_ObjectProxy p)
        {
            var o = new JsonObject
            {
                ["name"] = p.Desc.Name,
                ["category"] = p.Desc.Category + " > " + p.Desc.SubCategory,
                ["guid"] = p.Guid.ToString(),
                ["description"] = Clip(p.Desc.Description, 140),
            };
            try
            {
                var inst = p.CreateInstance();
                if (inst is IGH_Component c)
                {
                    o["inputs"] = new JsonArray(c.Params.Input.Select(x => (JsonNode)(x.Name + " (" + x.NickName + ", " + x.TypeName + ", " + x.Access.ToString().ToLowerInvariant() + (x.Optional ? ", optional" : "") + ")")).ToArray());
                    o["outputs"] = new JsonArray(c.Params.Output.Select(x => (JsonNode)(x.Name + " (" + x.NickName + ", " + x.TypeName + ")")).ToArray());
                }
                else if (inst is IGH_Param prm) o["type"] = prm.TypeName;
            }
            catch { }
            return o;
        }

        /// <summary>Compact list of commonly used native components, with this install's exact input/output names.</summary>
        public static string CheatSheet()
        {
            var names = new[]
            {
                "Number Slider", "Panel", "Boolean Toggle", "Construct Point", "Vector XYZ", "Series", "Range", "Random", "Maths/Addition", "Subtraction",
                "Multiplication", "Division", "Remap Numbers", "Line", "Circle CNR", "Rectangle", "Polyline", "Interpolate", "Offset Curve",
                "Divide Curve", "Length", "Area", "Transform/Move", "Transform/Rotate", "Transform/Scale", "Transform/Mirror", "Extrude", "Loft", "Pipe", "List Item", "List Length",
                "Merge", "Flatten Tree", "Graft Tree", "Cull Pattern", "Sort List", "Python 3 Script", "C# Script",
            };
            var sb = new StringBuilder();
            foreach (var n in names)
            {
                try
                {
                    var proxy = ResolveProxy(n);
                    var inst = proxy.CreateInstance();
                    // The text to put in "type": the plain name when that resolves to this component, else Category/Name.
                    string typeText = inst.Name;
                    try { if (ResolveProxy(inst.Name).Guid != proxy.Guid) typeText = inst.Category + "/" + inst.Name; }
                    catch { typeText = inst.Category + "/" + inst.Name; }
                    if (inst is IGH_Component c)
                        sb.Append("- ").Append(typeText).Append(" [").Append(c.Category).Append(" > ").Append(c.SubCategory).Append("]  in: ")
                          .Append(string.Join(", ", c.Params.Input.Select(x => x.Name))).Append("  out: ")
                          .Append(string.Join(", ", c.Params.Output.Select(x => x.Name))).Append('\n');
                    else sb.Append("- ").Append(typeText).Append(" [").Append(inst.Category).Append(" > ").Append(inst.SubCategory).Append("]\n");
                }
                catch { /* not in this install: leave it out */ }
            }
            return sb.ToString();
        }

        // ------------------------------------------------------------------ layout

        static void Layout(List<Item> items, List<KeyValuePair<Item, Item>> edges, List<IGH_DocumentObject> existing)
        {
            var toPlace = items.Where(i => !i.HasPosition).ToList();
            if (toPlace.Count == 0) return;

            // Longest-path depth, so wires run left to right.
            foreach (var i in items) i.Layer = 0;
            for (int pass = 0; pass < items.Count; pass++)
            {
                bool changed = false;
                foreach (var e in edges)
                    if (e.Value.Layer < e.Key.Layer + 1 && e.Key != e.Value) { e.Value.Layer = e.Key.Layer + 1; changed = true; }
                if (!changed) break;
            }

            float originX = 0, originY = 0;
            var laidOut = existing.Where(o => o.Attributes != null).Select(o => o.Attributes.Bounds).Where(b => b.Width > 0).ToList();
            if (laidOut.Count > 0) { originX = laidOut.Min(b => b.Left); originY = laidOut.Max(b => b.Bottom) + 100; }

            const float colGap = 70, rowGap = 30;
            float x = originX;
            foreach (var layer in toPlace.GroupBy(i => i.Layer).OrderBy(g => g.Key))
            {
                float y = originY, maxW = 0;
                foreach (var it in layer)
                {
                    var a = it.Obj.Attributes;
                    a.PerformLayout();
                    var b = a.Bounds;
                    var p = a.Pivot;
                    a.Pivot = new PointF(p.X + (x - b.X), p.Y + (y - b.Y));
                    a.ExpireLayout();
                    a.PerformLayout();
                    y += a.Bounds.Height + rowGap;
                    maxW = Math.Max(maxW, a.Bounds.Width);
                }
                x += maxW + colGap;
            }
        }

        // ------------------------------------------------------------------ reporting

        static bool IsTerminal(IGH_DocumentObject o)
        {
            if (o is IGH_Component c) return c.Params.Output.All(p => p.Recipients.Count == 0);
            if (o is IGH_Param p) return p.Recipients.Count == 0;
            return false;
        }

        static void CollectMessages(Item it, JsonArray into)
        {
            var seen = new HashSet<string>();
            void From(IGH_ActiveObject ao, string where)
            {
                foreach (var level in new[] { GH_RuntimeMessageLevel.Error, GH_RuntimeMessageLevel.Warning, GH_RuntimeMessageLevel.Remark })
                    foreach (var m in ao.RuntimeMessages(level))
                        if (seen.Add(level + "|" + m))
                        into.Add(new JsonObject { ["id"] = it.Id, ["where"] = where, ["level"] = level.ToString().ToLowerInvariant(), ["text"] = Clip(m, 400) });
            }
            if (it.Obj is IGH_Component c)
            {
                From(c, c.Name);
                foreach (var p in c.Params.Input.Concat(c.Params.Output)) From(p, c.Name + ":" + p.Name);
            }
            else if (it.Obj is IGH_Param prm) From(prm, prm.Name);
        }

        static void CollectOutputs(Item it, JsonArray into)
        {
            IEnumerable<IGH_Param> outs = it.Obj is IGH_Component c ? c.Params.Output : it.Obj is IGH_Param p ? new[] { p } : Enumerable.Empty<IGH_Param>();
            foreach (var o in outs)
            {
                var data = o.VolatileData;
                var values = data.AllData(true).Take(8).Select(g => (JsonNode)Clip(g?.ToString() ?? "null", 120)).ToArray();
                into.Add(new JsonObject
                {
                    ["id"] = it.Id,
                    ["output"] = o.Name,
                    ["type"] = o.TypeName,
                    ["count"] = data.DataCount,
                    ["branches"] = data.PathCount,
                    ["first"] = new JsonArray(values),
                });
            }
        }

        // ------------------------------------------------------------------ helpers

        static string Str(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        static string Clip(string s, int n) => s == null ? "" : (s.Length > n ? s.Substring(0, n) + "..." : s);
    }

    /// <summary>Sets code and parameters on a Python/C# script component, by editing its own saved state (ported from redback-cli).</summary>
    static class ScriptEdit
    {
        const System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.FlattenHierarchy;

        sealed class ParamSpec { public string Name; public int Access; }

        public static void Apply(IGH_Component comp, string code, JsonElement? inputs, JsonElement? outputs)
        {
            var setSource = comp.GetType().GetMethod("SetSource", Any, null, new[] { typeof(string) }, null)
                ?? throw new ArgumentException(comp.Name + " is not a script component, so it cannot take \"code\".");

            var ins = inputs.HasValue ? Specs(inputs.Value) : null;
            var outs = outputs.HasValue ? Specs(outputs.Value) : null;
            if (ins != null || outs != null)
            {
                var chunk = new GH_IO.Serialization.GH_LooseChunk("Object");
                if (!comp.Write(chunk)) throw new InvalidOperationException("Could not read the script component's state.");
                var xml = new XmlDocument { PreserveWhitespace = true };
                xml.LoadXml(chunk.Serialize_Xml());
                Rewrite(xml, ins, outs, code);
                var back = new GH_IO.Serialization.GH_LooseChunk("Object");
                back.Deserialize_Xml(xml.OuterXml);
                if (!comp.Read(back)) throw new InvalidOperationException("The script component rejected the new parameters.");
                comp.Params.OnParametersChanged();
            }
            setSource.Invoke(comp, new object[] { code });   // flags the script as changed so it compiles on the next solve
            comp.Attributes?.ExpireLayout();
            comp.Attributes?.PerformLayout();
        }

        static List<ParamSpec> Specs(JsonElement arr)
        {
            var list = new List<ParamSpec>();
            if (arr.ValueKind != JsonValueKind.Array) throw new ArgumentException("\"inputs\"/\"outputs\" must be arrays.");
            foreach (var e in arr.EnumerateArray())
            {
                if (e.ValueKind == JsonValueKind.String) { list.Add(new ParamSpec { Name = e.GetString() }); continue; }
                var access = e.TryGetProperty("access", out var acc) ? acc.GetString() : "item";
                list.Add(new ParamSpec { Name = e.GetProperty("name").GetString(), Access = access == "list" ? 1 : access == "tree" ? 2 : 0 });
            }
            return list;
        }

        static XmlElement Child(XmlNode n, string path) => n.SelectSingleNode(path) as XmlElement;
        static XmlElement Item(XmlNode n, string name) => Child(n, "items/item[@name='" + name + "']");

        static void StripSources(XmlElement chunk)
        {
            var items = Child(chunk, "items");
            if (items == null) return;
            foreach (var e in items.ChildNodes.Cast<XmlNode>().Where(n => n.LocalName == "item" && ((XmlElement)n).GetAttribute("name") == "Source").ToList()) items.RemoveChild(e);
            var count = Item(chunk, "SourceCount"); if (count != null) count.InnerText = "0";
            items.SetAttribute("count", items.ChildNodes.Cast<XmlNode>().Count(n => n.LocalName == "item").ToString());
        }

        static void Rewrite(XmlDocument xml, List<ParamSpec> inputs, List<ParamSpec> outputs, string code)
        {
            var root = xml.DocumentElement;
            var pd = Child(root, "chunks/chunk[@name='ParameterData']") ?? throw new InvalidOperationException("No ParameterData in the component's state.");
            var chunks = Child(pd, "chunks");
            var oldIn = chunks.SelectNodes("chunk[@name='InputParam']").Cast<XmlElement>().ToList();
            var oldOut = chunks.SelectNodes("chunk[@name='OutputParam']").Cast<XmlElement>().ToList();
            var std = oldOut.FirstOrDefault();                      // the standard "out" output stays first
            var keptOut = oldOut.Skip(1).ToList();

            XmlElement TemplateFor(bool input)
                => (input ? oldIn.FirstOrDefault() : keptOut.FirstOrDefault()) ?? oldIn.FirstOrDefault() ?? keptOut.FirstOrDefault()
                   ?? throw new InvalidOperationException("The script component has no parameter to copy from.");

            var inTpl = (XmlElement)TemplateFor(true).CloneNode(true);
            var outTpl = (XmlElement)TemplateFor(false).CloneNode(true);
            string varId = pd.SelectNodes("items/item[@name='InputId' or @name='OutputId']").Cast<XmlElement>().Select(e => e.InnerText).LastOrDefault() ?? "08908df5-fa14-4982-9ab2-1aa0927566aa";
            string stdId = Item(pd, "OutputId") != null ? pd.SelectNodes("items/item[@name='OutputId']").Cast<XmlElement>().First().InnerText : varId;

            var reuseIn = oldIn.ToDictionary(c => Item(c, "NickName")?.InnerText ?? "", c => c);
            var reuseOut = keptOut.ToDictionary(c => Item(c, "NickName")?.InnerText ?? "", c => c);

            var finalIn = inputs ?? oldIn.Select(c => new ParamSpec { Name = Item(c, "NickName").InnerText, Access = int.Parse(Item(c, "ScriptParamAccess")?.InnerText ?? "0") }).ToList();
            var finalOut = outputs ?? keptOut.Select(c => new ParamSpec { Name = Item(c, "NickName").InnerText, Access = int.Parse(Item(c, "ScriptParamAccess")?.InnerText ?? "0") }).ToList();

            foreach (var c in chunks.ChildNodes.Cast<XmlNode>().Where(n => n.LocalName == "chunk").ToList()) chunks.RemoveChild(c);

            XmlElement Make(XmlElement template, string kind, int index, ParamSpec s, Dictionary<string, XmlElement> reuse)
            {
                var c = (XmlElement)(reuse.TryGetValue(s.Name, out var existing) ? existing : template).CloneNode(true);
                c.SetAttribute("name", kind); c.SetAttribute("index", index.ToString());
                StripSources(c);
                Item(c, "Name").InnerText = s.Name; Item(c, "NickName").InnerText = s.Name;
                if (!reuse.ContainsKey(s.Name)) Item(c, "InstanceGuid").InnerText = Guid.NewGuid().ToString();
                Item(c, "ScriptParamAccess").InnerText = s.Access.ToString();
                return c;
            }

            for (int i = 0; i < finalIn.Count; i++) chunks.AppendChild(Make(inTpl, "InputParam", i, finalIn[i], reuseIn));
            if (std != null) { std.SetAttribute("index", "0"); chunks.AppendChild(std); }
            for (int i = 0; i < finalOut.Count; i++) chunks.AppendChild(Make(outTpl, "OutputParam", i + 1, finalOut[i], reuseOut));
            chunks.SetAttribute("count", chunks.ChildNodes.Cast<XmlNode>().Count(n => n.LocalName == "chunk").ToString());

            var items = Child(pd, "items");
            foreach (var n in items.ChildNodes.Cast<XmlNode>().Where(n => n.LocalName == "item").ToList()) items.RemoveChild(n);
            XmlElement Mk(string name, string type, string tcode, string value, int? index)
            {
                var e = xml.CreateElement("item"); e.SetAttribute("name", name); if (index.HasValue) e.SetAttribute("index", index.Value.ToString());
                e.SetAttribute("type_name", type); e.SetAttribute("type_code", tcode); e.InnerText = value; return e;
            }
            items.AppendChild(Mk("InputCount", "gh_int32", "3", finalIn.Count.ToString(), null));
            for (int i = 0; i < finalIn.Count; i++) items.AppendChild(Mk("InputId", "gh_guid", "9", varId, i));
            items.AppendChild(Mk("OutputCount", "gh_int32", "3", (finalOut.Count + 1).ToString(), null));
            items.AppendChild(Mk("OutputId", "gh_guid", "9", stdId, 0));
            for (int i = 0; i < finalOut.Count; i++) items.AppendChild(Mk("OutputId", "gh_guid", "9", varId, i + 1));
            items.SetAttribute("count", items.ChildNodes.Cast<XmlNode>().Count(n => n.LocalName == "item").ToString());

            var script = Child(root, "chunks/chunk[@name='Script']");
            var text = script != null ? Item(script, "Text") : null;
            if (text != null) text.InnerText = Convert.ToBase64String(Encoding.UTF8.GetBytes(code));
        }
    }
}
