using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;

namespace Redback.Components.AgentBridge
{
    /// <summary>
    /// Helper that agent-written scripts (Python or C#) call into. The runner prepends the import
    /// for this class, so scripts just use <c>Agent.Log(...)</c>, <c>Agent.Doc</c>, <c>Agent.Emit(...)</c>.
    /// Revit objects are returned as <see cref="object"/> so this assembly needs no Revit reference;
    /// scripts add their own RevitAPI reference and cast.
    /// </summary>
    public static class Agent
    {
        // ---- per-run state (set by AgentRunner, one run at a time on the UI thread) ----
        internal static readonly List<string> LogLines = new List<string>();
        internal static readonly List<string> EmittedJson = new List<string>();
        internal static string CurrentId = "";
        internal static string CurrentKind = "";
        internal static string CurrentOutputDir = "";

        internal static void BeginRun(string id, string kind, string outputDir)
        {
            LogLines.Clear();
            EmittedJson.Clear();
            CurrentId = id; CurrentKind = kind; CurrentOutputDir = outputDir;
        }

        /// <summary>Id of the running script (from its header, or the file name).</summary>
        public static string RunId => CurrentId;

        /// <summary>"collect" (read-only; changes are rolled back) or "run" (changes are kept).</summary>
        public static string Kind => CurrentKind;

        /// <summary>Folder where files the script wants to hand back (exports, csv) should be written.</summary>
        public static string OutputDir => CurrentOutputDir;

        /// <summary>Adds a line to the run log (also shown in the component's Log output).</summary>
        public static void Log(string message) => LogLines.Add(message ?? "");

        /// <summary>Serialises any .NET object as JSON and returns it to the agent in the result file.</summary>
        public static void Emit(object value) => EmittedJson.Add(JsonSerializer.Serialize(value));

        /// <summary>Returns an already-serialised JSON string (use with Python's json.dumps) in the result file.</summary>
        public static void EmitJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return;
            using (JsonDocument.Parse(json)) { } // throws a clear error if the script emitted invalid JSON
            EmittedJson.Add(json);
        }

        // ---- Revit access through Rhino.Inside.Revit (late bound) ----

        /// <summary>True when running inside Revit via Rhino.Inside.Revit.</summary>
        public static bool HasRevit => RevitMember("ActiveDBDocument") != null;

        /// <summary>Autodesk.Revit.DB.Document (active document), or null outside Revit.</summary>
        public static object Doc => RevitMember("ActiveDBDocument");

        /// <summary>Autodesk.Revit.UI.UIDocument, or null outside Revit.</summary>
        public static object UIDoc => RevitMember("ActiveUIDocument");

        /// <summary>Autodesk.Revit.UI.UIApplication, or null outside Revit.</summary>
        public static object UIApp => RevitMember("ActiveUIApplication");

        /// <summary>Autodesk.Revit.ApplicationServices.Application, or null outside Revit.</summary>
        public static object App => RevitMember("ActiveDBApplication");

        static Type _revitType;
        static object RevitMember(string name)
        {
            try
            {
                if (_revitType == null)
                {
                    foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        if (asm.GetName().Name != "RhinoInside.Revit") continue;
                        _revitType = asm.GetType("RhinoInside.Revit.Revit", false);
                        if (_revitType != null) break;
                    }
                }
                var prop = _revitType?.GetProperty(name, BindingFlags.Public | BindingFlags.Static);
                return prop?.GetValue(null);
            }
            catch { return null; }
        }

        internal static Type FindLoadedType(string fullName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var t = asm.GetType(fullName, false);
                if (t != null) return t;
            }
            return null;
        }
    }
}
