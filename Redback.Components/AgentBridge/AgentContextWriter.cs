using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Redback.Components.AgentBridge
{
    /// <summary>
    /// Writes agent-context.md: the file a user attaches to their AI agent so it knows who it is helping
    /// and where the code will run. Content follows the user's profile and the live session (Revit or not).
    /// </summary>
    public static class AgentContextWriter
    {
        public static string Write(AgentWorkspace ws)
        {
            ws.Ensure();
            var profile = AgentProfile.Load();
            bool revit = Agent.HasRevit;
            string mode = profile.Mode;                       // "grasshopper" | "python" | "csharp"
            bool gh = mode == "grasshopper", py = mode != "csharp", cs = mode != "python";
            string only = mode == "python" ? "Python" : "C#";

            var sb = new StringBuilder();
            void L(string s = "") => sb.Append(s).Append('\n');

            L("# Redback Agent Bridge: context for the AI agent");
            L();
            L("Generated " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + ". Regenerate it whenever the session or the open model changes.");
            L();
            L("You are helping a person who works in Rhino and Grasshopper" + (revit ? ", here connected to Revit through Rhino.Inside.Revit." : "."));
            L("You cannot run anything yourself. The user saves your answer into a folder, and a Grasshopper component");
            L("(Agent Bridge) applies it inside their live session after they confirm it.");
            L("Always write the answer inline in the chat as a fenced code block. Do NOT create a file, artifact or attachment: the user's tools can only read code blocks.");
            if (gh) L("Reply with ONE fenced block per answer (```json for a graph, ```python or ```csharp for a script) unless asked for more.");
            else L("The user wants " + only + " scripts. Reply with ONE ```" + (mode == "python" ? "python" : "csharp") + " block per answer unless asked for more.");

            AppendProfile(L, profile);

            L();
            L("## Environment");
            L("- Rhino: " + SafeRhinoVersion());
            L("- Runtime: " + RuntimeInformation.FrameworkDescription);
            L("- Redback.Components: " + typeof(AgentWorkspace).Assembly.GetName().Version);
            L("- Languages: Python 3 (Rhino 8 / pythonnet) and C# (Rhino 8 script engine). IronPython 2 is NOT used.");
            AppendRhino(L);
            if (revit) AppendRevit(L);
            else L("- Revit: not connected. This is plain Rhino/Grasshopper, so `Agent.Doc` is null. Do not write Revit API code.");

            if (gh)
            {
                L();
                L("## Choose the kind of answer (use the first one that can do the job)");
                L("1. **Grasshopper graph** (preferred): a JSON spec that builds native Grasshopper components on the canvas.");
                L("   The user can see, tweak and re-use it. Use it whenever native components can do the job.");
                L("2. **Python or C# script**: fallback, for logic native components cannot express (custom algorithms, file or data handling" + (revit ? ", direct Revit API work" : "") + ").");
                L("3. **A script component inside a graph**: for one awkward step in an otherwise native definition, add a `Python 3 Script` or `C# Script` component to the spec.");
                if (revit) L("   Rhino.Inside.Revit also adds Revit components (for example querying and creating walls, levels, parameters). Prefer those over Revit API scripts when they can do the job; look them up with `find`.");
                L();
                L("### Graph spec format");
                L("Reply with ONE ```json block:");
                L("```json");
                L("{");
                L("  \"redback\": { \"id\": \"slider-circle-area\", \"kind\": \"run\", \"purpose\": \"A circle driven by a slider, with its area in a panel\" },");
                L("  \"components\": [");
                L("    { \"id\": \"r\", \"type\": \"Number Slider\", \"set\": { \"min\": 1, \"max\": 20, \"value\": 5 } },");
                L("    { \"id\": \"c\", \"type\": \"Circle CNR\", \"set\": { \"Center\": \"0,0,0\" } },");
                L("    { \"id\": \"a\", \"type\": \"Area\" },");
                L("    { \"id\": \"out\", \"type\": \"Panel\" }");
                L("  ],");
                L("  \"wires\": [ [\"r\", \"c:Radius\"], [\"c\", \"a:Geometry\"], [\"a\", \"out\"] ]");
                L("}");
                L("```");
                L("- `components[].id`: your own short label, used only inside the spec (for wires and in the result).");
                L("- `type`: the component name exactly as in the list below, or its guid. Native Grasshopper components win over same-named plugin components.");
                L("  If two native components share a name, write `Category/Name` (for example `Transform/Rotate`). Otherwise the result lists the candidates with guids.");
                L("- `set`: slider `min`/`max`/`value`/`decimals`/`integer`; toggle `value`; panel `text`; or any **unwired** input by name, e.g. `\"Radius\": 2.5` or a point `\"Center\": \"0,0,0\"` (a list is a JSON array).");
                L("  Inputs with no default (a circle's Center, for example) must be set or wired, or the component reports \"failed to collect data\".");
                L("- `wires`: `[\"from\", \"to\"]`. Use `id` for a slider/panel or `id:Name` to pick a parameter by name, nickname or index; with no `:Name` the first one is used.");
                L("- Positions are automatic (left to right, below anything already on the canvas). Add `x` and `y` to a component only if you must place it.");
                L("- Script component: `{ \"id\": \"calc\", \"type\": \"Python 3 Script\", \"code\": \"a = x * 2\", \"inputs\": [\"x\"], \"outputs\": [\"a\"] }` (inputs may be `{\"name\":\"pts\",\"access\":\"list\"}`). Wire from it with `calc:a`; its first output `out` is only the printed text.");
                L("- Everything is added as one undo step, or nothing is. Errors come back in the result with the valid names to use, so you can correct and resend.");
                L("- The result lists what was created, runtime errors and warnings per component, and the first values of each end-of-chain output. Ask the user for `results/latest.json`.");
                L("- To look components up first, send a spec with only `find`: `{ \"redback\": { \"id\": \"lookup\" }, \"find\": [\"offset curve\", \"divide\"] }`. The result gives exact names, inputs and outputs.");
                L();
                L("### Commonly used components in this install (the exact `type` to write  [category]  inputs / outputs)");
                sb.Append(GraphBuilder.CheatSheet());

            }
            else
            {
            L();
            L("## Kind of answer");
            L("The user has chosen **" + only + " scripts only**. Answer with a " + only + " script every time, even for things Grasshopper components could do.");
            L("Do not send Grasshopper graph specs or the other language unless the user asks for them.");
            }
            L();
            L("## The two-phase workflow");
            L(gh
                ? "1. **collect** (a script, or a `find` lookup) only looks. Use it to inspect first: what exists, its names, units, layers, parameters, component names."
                : "1. **collect** scripts only look. Use them to inspect first: what exists, its names, units, layers, parameters.");
            L("   They must report what you need with `Agent.Emit` / `Agent.EmitJson`.");
            if (revit) L("   Anything a collect script changes in Revit is rolled back automatically.");
            else L("   A collect script must not change the document. (Outside Revit nothing enforces this, so keep to that rule.)");
            L("2. The user pastes the result back into this chat. It is a message starting \"Result of running ...\" (or \"Running ... FAILED\") with a JSON block:");
            L("   `status`, `emitted` (your `Agent.Emit` data), `output`, `error`, and for graphs `graph.messages` and `graph.outputs`.");
            L("   Messages starting with \"[Session update]\" list what the USER changed in Rhino/Revit since the last message. Use them to refresh your picture of the model; do not reply to them on their own.");
            L("   If it failed, fix the cause and send the corrected version. Do not repeat the part that already worked.");
            L("3. Only then write the " + (gh ? "**run** answer" : "**run** script") + " that changes things, using real names and ids from the data.");
            L("   If you are not sure what the document contains, ask for a collect script instead of guessing.");
            L();
            L(gh ? "## Script header (required first lines of a Python or C# script)" : "## Script header (required first lines)");
            if (py) L("Python:  `# redback: id=count-layers kind=collect purpose=\"Count objects per layer\"`");
            if (cs) L("C#:      `// redback: id=rename-layers kind=run purpose=\"Prefix layer names with A-\"`");
            L("- `id`: short kebab-case name, unique per task. It becomes the file name and result name.");
            L("- `kind`: `collect` (look only) or `run` (may change things). When in doubt use `collect`.");
            L("- `purpose`: one line the user sees in the confirmation dialog before anything runs.");
            L();
            L("## What your script can use");
            L("A line is added before your code so `Agent` is already available (do not import it yourself).");
            L("- `Agent.Log(\"text\")`: add a line to the run log (`print()` / `Console.WriteLine` output is also captured)");
            if (cs) L("- `Agent.Emit(obj)`: C#: any serialisable object. Returned to you in `emitted`.");
            if (!cs) L("- `Agent.EmitJson(json_string)` is how you return data to the user (in `emitted`).");
            if (py) L("- `Agent.EmitJson(json_string)`: Python: `Agent.EmitJson(json.dumps(data))`.");
            L("- `Agent.OutputDir`: folder for any file you want to hand back (csv, images).");
            L("- `Agent.HasRevit`, `Agent.Doc`, `Agent.UIDoc`, `Agent.UIApp`, `Agent.App`: Revit objects, null when Revit is not connected.");
            L("- Rhino and Grasshopper APIs work as normal: RhinoCommon (`Rhino.RhinoDoc.ActiveDoc`) and the Grasshopper SDK.");
            if (gh)
            {
                L("- The Grasshopper canvas can be edited from a script too: `Grasshopper.Instances.ActiveCanvas.Document`, `ComponentServer.EmitObject(guid)`,");
                L("  set `Attributes.Pivot`, then `doc.AddObject(obj, false)`. Prefer a graph spec for this; use a script only for what a spec cannot do.");
            }
            L("- While your script runs, the Grasshopper solver is paused automatically and restored afterwards. Never leave it disabled.");
            L();
            L("## General rules");
            L("- Never show dialogs or call `input()`. The script must finish on its own.");
            L("- Do not save or close documents, use `Environment.Exit`, start threads, or make external network calls.");
            L("- Keep `emitted` small: counts, names, ids, key values. Do not dump every object.");
            L("- Say plainly what the script will change before the code block, in one or two sentences.");

            if (revit)
            {
                L();
                L("## Revit rules");
                L("- Reference the API yourself." + (py ? " Python: `clr.AddReference('RevitAPI'); from Autodesk.Revit.DB import *`." : "") + (cs ? " C#: `using Autodesk.Revit.DB;`." : ""));
                L("- Wrap every model change in `Transaction t = new Transaction(doc, \"name\"); t.Start(); ... t.Commit();`.");
                L("  The bridge also wraps the whole run in a TransactionGroup (one undo step), so a failed run leaves the model unchanged.");
                L("- Revit internal units are decimal feet. Convert with `UnitUtils.ConvertToInternalUnits` / `ConvertFromInternalUnits`.");
                L("- Element ids: in Revit 2024+ use `element.Id.Value` (long); before that `IntegerValue`. Emit ids as numbers.");
            }

            L();
            L("## Minimal examples");
            if (py)
            {
                L("```python");
                if (revit)
                {
                    L("# redback: id=count-levels kind=collect purpose=\"Count levels and list names\"");
                    L("import json, clr");
                    L("clr.AddReference('RevitAPI')");
                    L("from Autodesk.Revit.DB import FilteredElementCollector, Level");
                    L("levels = FilteredElementCollector(Agent.Doc).OfClass(Level).ToElements()");
                    L("Agent.EmitJson(json.dumps({'count': len(levels), 'names': [l.Name for l in levels]}))");
                }
                else
                {
                    L("# redback: id=count-by-layer kind=collect purpose=\"Count objects on each layer of the Rhino document\"");
                    L("import json, Rhino");
                    L("doc = Rhino.RhinoDoc.ActiveDoc");
                    L("counts = {}");
                    L("for o in doc.Objects:");
                    L("    name = doc.Layers[o.Attributes.LayerIndex].FullPath");
                    L("    counts[name] = counts.get(name, 0) + 1");
                    L("Agent.EmitJson(json.dumps({'units': str(doc.ModelUnitSystem), 'objects': doc.Objects.Count, 'byLayer': counts}))");
                }
                L("```");
            }
            if (py && cs) L();
            if (cs)
            {
                L("```csharp");
                if (revit)
                {
                    L("// redback: id=count-walls kind=collect purpose=\"Count walls in the active document\"");
                    L("using Autodesk.Revit.DB;");
                    L("var doc = (Document)Agent.Doc;");
                    L("int n = new FilteredElementCollector(doc).OfClass(typeof(Wall)).GetElementCount();");
                    L("Agent.Emit(new { walls = n });");
                }
                else
                {
                    L("// redback: id=document-summary kind=collect purpose=\"Report document name, units and object count\"");
                    L("var doc = Rhino.RhinoDoc.ActiveDoc;");
                    L("Agent.Emit(new { name = doc.Name, units = doc.ModelUnitSystem.ToString(), objects = doc.Objects.Count, layers = doc.Layers.Count });");
                }
                L("```");
            }

            L();
            L("## Files (for the user)");
            L("- Save code into: `" + ws.Inbox + "`");
            L("- Results appear in: `" + ws.Results + "` (`latest.json` is the most recent)");
            L("- Archive of scripts that ran OK: `" + ws.Archive + "`");

            File.WriteAllText(ws.ContextFile, sb.ToString(), new UTF8Encoding(false));
            return ws.ContextFile;
        }

        static void AppendProfile(Action<string> L, AgentProfile p)
        {
            if (p == null || p.IsEmpty) return;
            L("");
            L("## About the user (written by the user)");
            if (!string.IsNullOrWhiteSpace(p.Role)) { L("**Who they are:**"); Quote(L, p.Role); }
            if (!string.IsNullOrWhiteSpace(p.DailyWork)) { L("**What they do day to day:**"); Quote(L, p.DailyWork); }
            if (!string.IsNullOrWhiteSpace(p.Notes)) { L("**Other things to know:**"); Quote(L, p.Notes); }
            if (p.Mode == "python") L("**Approach:** Python scripts only.");
            else if (p.Mode == "csharp") L("**Approach:** C# scripts only.");
            else L("**Approach:** Grasshopper components first. Python or C# scripts only for steps native components cannot do (Python is quicker for look-and-report scripts, C# for heavy geometry or Revit work).");
            L("Pitch explanations at their level, and use their terminology.");
        }

        static void Quote(Action<string> L, string text)
        {
            foreach (var line in text.Replace("\r\n", "\n").Split('\n')) L("> " + line);
        }

        static string SafeRhinoVersion()
        {
            try { return global::Rhino.RhinoApp.Version.ToString(); } catch { return "unknown"; }
        }

        static void AppendRhino(Action<string> L)
        {
            try
            {
                var doc = global::Rhino.RhinoDoc.ActiveDoc;
                if (doc == null) return;
                var name = string.IsNullOrEmpty(doc.Name) ? "(unsaved)" : doc.Name;
                L("- Rhino document: " + name + ", units " + doc.ModelUnitSystem + ", " + doc.Objects.Count + " objects, " + doc.Layers.Count + " layers");
            }
            catch { }
        }

        static void AppendRevit(Action<string> L)
        {
            try
            {
                dynamic doc = Agent.Doc;
                dynamic app = Agent.App;
                L("- Revit: " + (string)(app?.VersionName ?? "unknown") + " (build " + (string)(app?.VersionBuild ?? "?") + ") via Rhino.Inside.Revit");
                L("- Active Revit document: " + (string)doc.Title + (doc.IsFamilyDocument ? " (family document)" : " (project)"));
                try { L("- Active view: " + (string)doc.ActiveView.Name + " (" + doc.ActiveView.ViewType + ")"); } catch { }
                try { L("- Workshared: " + (bool)doc.IsWorkshared); } catch { }
            }
            catch (Exception ex)
            {
                L("- Revit: connected, but details could not be read (" + ex.Message + ")");
            }
        }
    }
}
