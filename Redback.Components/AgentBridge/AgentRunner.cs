using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Grasshopper.Kernel;

namespace Redback.Components.AgentBridge
{
    public sealed class RunResult
    {
        public string Id = "", File = "", Language = "", Kind = "", Status = "error";
        public DateTime StartedUtc;
        public long DurationMs;
        public string Sha256 = "";
        public string Output = "", Error = "";
        public List<string> Log = new List<string>();
        public List<string> Emitted = new List<string>();
        public List<string> Diagnostics = new List<string>();
        public string Transaction = "none";
        public string Solver = "unchanged";
        public string Revit = "not available";
        public int PreludeLines;
        public string ResultPath = "";
        public JsonNode Graph;   // graph specs: what was built, messages and output previews

        public string ToJson()
        {
            var o = new JsonObject
            {
                ["id"] = Id,
                ["file"] = File,
                ["language"] = Language,
                ["kind"] = Kind,
                ["status"] = Status,
                ["startedUtc"] = StartedUtc.ToString("o"),
                ["durationMs"] = DurationMs,
                ["sha256"] = Sha256,
                ["revit"] = Revit,
                ["transaction"] = Transaction,
                ["solver"] = Solver,
                ["output"] = Output,
                ["error"] = Error,
                ["log"] = new JsonArray(Log.Select(l => (JsonNode)JsonValue.Create(l)).ToArray()),
                ["diagnostics"] = new JsonArray(Diagnostics.Select(l => (JsonNode)JsonValue.Create(l)).ToArray()),
            };
            if (PreludeLines > 0) o["lineOffsetNote"] = "Line numbers in errors refer to your original file (" + PreludeLines + " prelude lines already subtracted).";
            if (Graph != null) o["graph"] = Graph.DeepClone();   // a JsonNode can have one parent, and ToJson runs more than once
            var emitted = new JsonArray();
            foreach (var e in Emitted)
            {
                try { emitted.Add(JsonNode.Parse(e)); }
                catch { emitted.Add(JsonValue.Create(e)); }
            }
            o["emitted"] = emitted;
            return o.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }
    }

    /// <summary>Runs one agent script through Rhino's scripting engine, with optional Revit transaction safety.</summary>
    public static class AgentRunner
    {
        const int MaxText = 200_000;

        public static RunResult Run(AgentWorkspace ws, string scriptPath, GH_Document ghDoc = null, bool pauseSolver = false)
        {
            ws.Ensure();
            var sw = Stopwatch.StartNew();
            var r = new RunResult { StartedUtc = DateTime.UtcNow, File = Path.GetFileName(scriptPath) };
            string staged = null;
            object txGroup = null;
            bool solverPaused = false;
            try
            {
                var text = System.IO.File.ReadAllText(scriptPath);
                r.Language = AgentWorkspace.LanguageOf(scriptPath) ?? throw new InvalidOperationException("Unsupported file type (use .py or .cs).");
                var header = ScriptHeader.Parse(text, ScriptHeader.Sanitize(Path.GetFileNameWithoutExtension(scriptPath)));
                r.Id = header.Id;
                r.Kind = header.Kind == ScriptKind.Collect ? "collect" : "run";
                r.Sha256 = Sha(text);

                // Stage a copy with the Agent import prepended; the original stays untouched.
                var prelude = Prelude(r.Language);
                r.PreludeLines = prelude.Count(c => c == '\n');
                staged = Path.Combine(ws.Staging, r.Id + Path.GetExtension(scriptPath));
                System.IO.File.WriteAllText(staged, prelude + text, new UTF8Encoding(false));

                Agent.BeginRun(r.Id, r.Kind, ws.Results);

                r.Revit = RevitSummary();

                // Long scripts shouldn't make the rest of the definition recompute (or re-trigger) while they work.
                // Restored in the finally block below, so a failing script can never leave the solver off.
                if (pauseSolver && ghDoc != null && ghDoc.Enabled)
                {
                    ghDoc.Enabled = false;
                    solverPaused = true;
                    r.Solver = "paused during run";
                }
                txGroup = StartTransactionGroup(r);

                string stdout = "", stderr = "";
                try
                {
                    ExecuteWithRhinoCode(staged, r, out stdout, out stderr);
                    r.Status = r.Diagnostics.Any(d => d.StartsWith("Error", StringComparison.OrdinalIgnoreCase)) || stderr.Length > 0 ? "error" : "ok";
                    if (r.Status == "error" && r.Error.Length == 0) r.Error = stderr;
                }
                catch (Exception ex)
                {
                    var inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                    r.Status = "error";
                    r.Error = inner.GetType().Name + ": " + inner.Message;
                    r.Diagnostics.Add("Error: " + inner);
                }
                r.Output = Clip(stdout);
                if (r.Status == "error" && stderr.Length > 0 && !r.Error.Contains(stderr)) r.Error = Clip(r.Error + "\n" + stderr).Trim();

                FinishTransactionGroup(txGroup, r);
                txGroup = null;

                // Make errors point at the agent's own file and line numbers, not the staged copy.
                r.Error = Remap(r.Error, r);
                for (int i = 0; i < r.Diagnostics.Count; i++) r.Diagnostics[i] = Remap(r.Diagnostics[i], r);
            }
            catch (Exception ex)
            {
                r.Status = "error";
                r.Error = ex.GetType().Name + ": " + ex.Message;
                if (txGroup != null) { try { FinishTransactionGroup(txGroup, r); } catch { } }
            }
            finally
            {
                if (solverPaused)
                {
                    try { ghDoc.Enabled = true; r.Solver = "paused during run, restored"; }
                    catch (Exception ex) { r.Solver = "paused, RESTORE FAILED: " + ex.Message + " (use Solution > Enable Solver)"; }
                }
                r.Log.AddRange(Agent.LogLines);
                r.Emitted.AddRange(Agent.EmittedJson);
                sw.Stop();
                r.DurationMs = sw.ElapsedMilliseconds;
                if (staged != null) { try { System.IO.File.Delete(staged); } catch { } }
            }

            Persist(ws, scriptPath, r);
            return r;
        }

        static readonly Regex PyFrame = new Regex(@"File ""[^""]*\.staging[^""]*"", line (\d+)", RegexOptions.Compiled);
        static readonly Regex CsFrame = new Regex(@"[^\s""(]*\.staging[\\/][^\s(]+\((\d+),(\d+)\)", RegexOptions.Compiled);

        static readonly Regex CsUriFrame = new Regex(@"(?:file:///)?[^\s""(]*\.staging[\\/][^\s:\[(]+:\[(\d+):(\d+)\]", RegexOptions.Compiled);

        static string Remap(string text, RunResult r)
        {
            if (string.IsNullOrEmpty(text)) return text;
            int off = r.PreludeLines;
            text = PyFrame.Replace(text, m => "File \"" + r.File + "\", line " + Math.Max(1, int.Parse(m.Groups[1].Value) - off));
            text = CsUriFrame.Replace(text, m => r.File + ":[" + Math.Max(1, int.Parse(m.Groups[1].Value) - off) + ":" + m.Groups[2].Value + "]");
            text = CsFrame.Replace(text, m => r.File + "(" + Math.Max(1, int.Parse(m.Groups[1].Value) - off) + "," + m.Groups[2].Value + ")");
            return text;
        }

        static string Prelude(string language)
        {
            var asmPath = typeof(Agent).Assembly.Location.Replace('\\', '/');
            if (language == "python")
            {
                return "#! python 3\n"
                     + "import clr; exec(\"try:\\n clr.AddReference('Redback.Components')\\nexcept Exception:\\n clr.AddReference(r'" + asmPath + "')\"); from Redback.Components.AgentBridge import Agent\n";
            }
            return "#r \"" + asmPath + "\"\nusing Redback.Components.AgentBridge;\n";
        }

        // ---------- Rhino scripting engine (late bound: the engine ships with Rhino, not with us) ----------

        static void ExecuteWithRhinoCode(string path, RunResult r, out string stdout, out string stderr)
        {
            var codeAsm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Rhino.Runtime.Code")
                          ?? Assembly.Load("Rhino.Runtime.Code");
            var rhinoCode = codeAsm.GetType("Rhino.Runtime.Code.RhinoCode", true);
            var ctxType = codeAsm.GetType("Rhino.Runtime.Code.Execution.RunContext", true);

            var ctx = Activator.CreateInstance(ctxType, false, false);
            var outMs = new MemoryStream();
            var errMs = new MemoryStream();
            ctxType.GetProperty("OutputStream").SetValue(ctx, outMs);
            ctxType.GetProperty("ErrorStream").SetValue(ctx, errMs);
            ctxType.GetProperty("RecordDocumentUndo")?.SetValue(ctx, true);

            var run = rhinoCode.GetMethod("RunScript", new[] { typeof(Uri), ctxType });
            object code;
            try { code = run.Invoke(null, new[] { new Uri(path), ctx }); }
            finally
            {
                stdout = Encoding.UTF8.GetString(outMs.ToArray());
                stderr = Encoding.UTF8.GetString(errMs.ToArray()).Trim();
            }

            // Compile/run diagnostics recorded on the Code object.
            if (code != null && code.GetType().GetProperty("Diagnostics")?.GetValue(code) is IEnumerable diags)
            {
                foreach (var d in diags)
                {
                    var t = d.GetType();
                    var sev = t.GetProperty("Severity")?.GetValue(d)?.ToString() ?? "";
                    var msg = t.GetProperty("Message")?.GetValue(d)?.ToString() ?? "";
                    if (sev.Equals("Error", StringComparison.OrdinalIgnoreCase) || sev.Equals("Warning", StringComparison.OrdinalIgnoreCase))
                        r.Diagnostics.Add(sev + ": " + msg);
                }
                var first = r.Diagnostics.FirstOrDefault(x => x.StartsWith("Error", StringComparison.OrdinalIgnoreCase));
                if (first != null && r.Error.Length == 0) r.Error = first;
            }
        }

        // ---------- Revit transaction safety net (late bound through Rhino.Inside.Revit) ----------

        static object StartTransactionGroup(RunResult r)
        {
            var doc = Agent.Doc;
            if (doc == null) { r.Transaction = "none (no Revit document)"; return null; }
            try
            {
                var tgType = Agent.FindLoadedType("Autodesk.Revit.DB.TransactionGroup");
                if (tgType == null) { r.Transaction = "unavailable"; return null; }
                var tg = Activator.CreateInstance(tgType, doc, "Redback Agent: " + r.Id);
                tgType.GetMethod("Start", Type.EmptyTypes).Invoke(tg, null);
                r.Transaction = "open";
                return tg;
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException t && t.InnerException != null ? t.InnerException : ex;
                r.Transaction = "unavailable (" + inner.Message + ")";
                r.Log.Add("Warning: could not start a Revit TransactionGroup; changes are NOT protected. " + inner.Message);
                return null;
            }
        }

        static void FinishTransactionGroup(object tg, RunResult r)
        {
            if (tg == null) return;
            var tgType = tg.GetType();
            // collect scripts are read-only by contract: always undo anything they did.
            bool keep = r.Kind == "run" && r.Status == "ok";
            try
            {
                tgType.GetMethod(keep ? "Assimilate" : "RollBack", Type.EmptyTypes).Invoke(tg, null);
                r.Transaction = keep ? "committed (one undo step)" : (r.Kind == "collect" ? "rolled back (collect is read-only)" : "rolled back (script failed)");
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException t && t.InnerException != null ? t.InnerException : ex;
                r.Transaction = "finish failed: " + inner.Message;
                r.Status = "error";
                if (r.Error.Length == 0) r.Error = "Transaction group could not be finished: " + inner.Message;
            }
        }

        static string RevitSummary()
        {
            try
            {
                dynamic doc = Agent.Doc;
                if (doc == null) return "not available";
                dynamic app = Agent.App;
                return (string)(app?.VersionName ?? "Revit") + " | " + (string)doc.Title;
            }
            catch { return "available"; }
        }

        // ---------- persistence ----------

        internal static void Persist(AgentWorkspace ws, string scriptPath, RunResult r)
        {
            try
            {
                var json = r.ToJson();
                r.ResultPath = Path.Combine(ws.Results, r.Id + ".result.json");
                System.IO.File.WriteAllText(r.ResultPath, json, new UTF8Encoding(false));
                System.IO.File.WriteAllText(ws.LatestResult, json, new UTF8Encoding(false));

                var line = new JsonObject
                {
                    ["utc"] = r.StartedUtc.ToString("o"),
                    ["user"] = Environment.UserName,
                    ["id"] = r.Id, ["kind"] = r.Kind, ["status"] = r.Status, ["sha256"] = r.Sha256,
                    ["transaction"] = r.Transaction,
                }.ToJsonString();
                System.IO.File.AppendAllText(ws.LogFile, line + Environment.NewLine, new UTF8Encoding(false));

                // Successful scripts move to the archive; failed ones stay in the inbox so they can be re-run.
                if (r.Status == "ok" && System.IO.File.Exists(scriptPath))
                {
                    var dest = Path.Combine(ws.Archive, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "_" + Path.GetFileName(scriptPath));
                    System.IO.File.Move(scriptPath, dest);
                }
            }
            catch (Exception ex)
            {
                r.Log.Add("Warning: could not write results: " + ex.Message);
            }
        }

        internal static string Sha(string text)
        {
            using (var sha = SHA256.Create())
                return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(text)).Select(b => b.ToString("x2")));
        }

        static string Clip(string s) => s != null && s.Length > MaxText ? s.Substring(0, MaxText) + "\n...[truncated]" : (s ?? "");
    }
}
