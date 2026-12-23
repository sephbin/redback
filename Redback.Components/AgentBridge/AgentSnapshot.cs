using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Redback.Components.AgentBridge
{
    /// <summary>
    /// A few cheap facts about the live session (Rhino document, selection, active view, Revit model version), and a plain-language
    /// description of what changed between two of them. This is the "delta" sent to the AI instead of repeating the whole context.
    /// It never enumerates Revit elements: a Revit model is large, and the model's version id already says whether anything changed.
    /// </summary>
    internal static class AgentSnapshot
    {
        const string LayerPrefix = "layer ";

        public static SortedDictionary<string, string> Take(int canvasObjects, bool includeRevit)
        {
            var f = new SortedDictionary<string, string>();
            f["Canvas components"] = canvasObjects.ToString();
            try
            {
                var doc = global::Rhino.RhinoDoc.ActiveDoc;
                if (doc != null)
                {
                    f["Rhino document"] = (string.IsNullOrEmpty(doc.Name) ? "(unsaved)" : doc.Name) + ", " + doc.ModelUnitSystem;
                    f["Rhino objects"] = doc.Objects.Count.ToString();
                    f["Rhino selection"] = doc.Objects.GetSelectedObjects(false, false).Count().ToString();
                    f["Rhino layers"] = doc.Layers.Count.ToString();
                    var view = doc.Views.ActiveView?.ActiveViewport?.Name;
                    if (!string.IsNullOrEmpty(view)) f["Rhino active view"] = view;
                    if (doc.Objects.Count <= 50000)
                    {
                        var perLayer = new Dictionary<string, int>();
                        foreach (var o in doc.Objects)
                        {
                            var name = doc.Layers[o.Attributes.LayerIndex].FullPath;
                            perLayer[name] = perLayer.TryGetValue(name, out var n) ? n + 1 : 1;
                        }
                        foreach (var kv in perLayer) f[LayerPrefix + kv.Key] = kv.Value.ToString();
                    }
                }
            }
            catch { /* a fact that cannot be read is simply left out */ }

            if (includeRevit) TakeRevit(f);
            return f;
        }

        static void TakeRevit(IDictionary<string, string> f)
        {
            try
            {
                if (!Agent.HasRevit) return;
                dynamic doc = Agent.Doc;
                f["Revit document"] = (string)doc.Title;
                try { f["Revit active view"] = (string)doc.ActiveView.Name; } catch { }
                try { dynamic ui = Agent.UIDoc; f["Revit selection"] = ((int)ui.Selection.GetElementIds().Count).ToString(); } catch { }
                try
                {
                    var docType = Agent.FindLoadedType("Autodesk.Revit.DB.Document");
                    var get = docType?.GetMethod("GetDocumentVersion", BindingFlags.Public | BindingFlags.Static);
                    if (get != null)
                    {
                        dynamic ver = get.Invoke(null, new[] { Agent.Doc });
                        f["Revit model version"] = ver.VersionGUID.ToString();
                    }
                }
                catch { }
            }
            catch { /* outside the Revit API context these cannot be read; skip them */ }
        }

        /// <summary>What changed, as short lines. Empty when nothing did.</summary>
        public static List<string> Diff(IDictionary<string, string> before, IDictionary<string, string> now)
        {
            var lines = new List<string>();
            foreach (var key in now.Keys.Concat(before.Keys).Distinct().OrderBy(k => k))
            {
                before.TryGetValue(key, out var a);
                now.TryGetValue(key, out var b);
                if (a == b) continue;

                if (key == "Revit model version") { lines.Add("The Revit model was edited since the last update."); continue; }
                if (key == "Canvas components") { lines.Add("Grasshopper canvas: " + (a ?? "0") + " -> " + (b ?? "0") + " components"); continue; }
                if (key.StartsWith(LayerPrefix)) { lines.Add(key + ": " + (a ?? "0") + " -> " + (b ?? "0") + " objects"); continue; }
                lines.Add(key + ": " + (a ?? "(none)") + " -> " + (b ?? "(none)"));
            }
            return lines;
        }

        /// <summary>The text that goes into the chat.</summary>
        public static string Describe(IDictionary<string, string> before, IDictionary<string, string> now)
        {
            if (before == null)
            {
                var facts = now.Where(kv => !kv.Key.StartsWith(LayerPrefix) && kv.Key != "Revit model version").Select(kv => "- " + kv.Key + ": " + kv.Value);
                var layers = now.Where(kv => kv.Key.StartsWith(LayerPrefix)).Select(kv => kv.Key.Substring(LayerPrefix.Length) + " (" + kv.Value + ")").ToList();
                return "[Session update] Current state (nothing earlier to compare with):\n" + string.Join("\n", facts)
                    + (layers.Count > 0 ? "\n- objects per layer: " + string.Join(", ", layers.Take(25)) + (layers.Count > 25 ? ", ..." : "") : "");
            }
            var diff = Diff(before, now);
            return diff.Count == 0
                ? "[Session update] Nothing has changed in the Rhino/Revit session since the last update."
                : "[Session update] Changes since the last update (made by the user, not by your scripts):\n" + string.Join("\n", diff.Select(d => "- " + d));
        }
    }
}
