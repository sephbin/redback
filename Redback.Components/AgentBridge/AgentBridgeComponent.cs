using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using Grasshopper.Kernel;
using Redback.Components.Grasshopper;

namespace Redback.Components.AgentBridge
{
    /// <summary>
    /// Bridge between an AI agent (chat, API-token based) and the live Rhino/Revit session.
    /// The user saves or pastes the agent's code into a folder; this component runs it on request.
    /// </summary>
    public class AgentBridgeComponent : RedbackGHBase, IButtonOwner
    {
        enum Pending { None, Context, Run, Update }

        Pending _pending = Pending.None;
        string _pendingScript;
        protected string _status = "Ready";
        protected string _short = "Ready";   // one-line feedback shown on the component itself
        string _resultJson = "";
        List<string> _log = new List<string>();
        string _lastRoot;
        bool _skipCollectConfirm;
        bool _pauseSolver = true;
        bool _watch;                    // offer to run runnable text as soon as it is copied
        bool _copyResult = true;        // copy a chat-ready result to the clipboard after every run
        ClipboardWatcher _watcher;
        string _ownClip;                // text this component put on the clipboard (never offer it back)

        public AgentBridgeComponent() : this("Agent Bridge", "Agent",
            "Runs what an AI agent produces: a Grasshopper graph spec (built from native components), or Python / C# code as a fallback. Save or paste it into the inbox folder, then press Run. "
            + "Use Context to write a file that tells the agent about this Rhino/Revit session. "
            + "(To work in a browser window instead of the clipboard, use Agent Browser.)")
        { }

        /// <summary>For components that reuse this engine (the browser) with their own name and buttons.</summary>
        protected AgentBridgeComponent(string name, string nick, string description) : base(name, nick, description, "8-Agent") { }

        public override Guid ComponentGuid => new Guid("3f0c6b1e-6d3a-4e0b-9c52-7b1d4a8e2f10");
        public override GH_Exposure Exposure => GH_Exposure.primary;
        protected override System.Drawing.Bitmap Icon => LoadIcon("Icon-AgentBridge.png");

        public override void CreateAttributes() => m_attributes = new AgentBridgeAttributes(this);

        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            p.AddTextParameter("Folder", "F", "Shared folder for agent code and results. Default: Documents\\RedbackAgent", GH_ParamAccess.item);
            p[0].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager p)
        {
            p.AddTextParameter("Status", "S", "Outcome of the last action", GH_ParamAccess.item);
            p.AddTextParameter("Log", "L", "Log and printed output from the last run", GH_ParamAccess.list);
            p.AddTextParameter("Result", "R", "Last result as JSON (also saved in results\\latest.json)", GH_ParamAccess.item);
            p.AddTextParameter("Scripts", "I", "Scripts waiting in the inbox, newest first", GH_ParamAccess.list);
        }

        // ---------------- solve ----------------

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            string folder = null;
            DA.GetData(0, ref folder);
            var ws = new AgentWorkspace(folder);
            _lastRoot = ws.Root;

            try
            {
                ws.Ensure();
                var action = _pending;
                var script = _pendingScript;
                _pending = Pending.None;
                _pendingScript = null;

                if (action == Pending.Context)
                {
                    var file = AgentContextWriter.Write(ws);
                    RefreshBaseline(Agent.HasRevit);
                    var wanted = _contextWanted; _contextWanted = null;
                    if (wanted != null)
                    {
                        _status = "Context written for the browser: " + file;
                        _short = "Context sent";
                        try { wanted(File.ReadAllText(file)); } catch (Exception ex) { _status = "Context failed: " + ex.Message; }
                    }
                    else {
                    _status = "Context written: " + file;
                    _short = "Context saved";
                    // Copy the path so it can be pasted straight into a chat or file dialog.
                    bool copied = TryCopyToClipboard(file);
                    ShowInfoLater("Context file saved",
                        "The context file for your AI agent was written to:\n\n" + file + "\n\n"
                        + (copied ? "The file path has been copied to the clipboard.\n\n" : "(The path could not be copied to the clipboard.)\n\n")
                        + "Attach this file to your AI agent, or paste the path if it accepts file paths. "
                        + "Press Context again after the Revit model or Rhino session changes.");
                    _log = new List<string> { "Attach this file to your AI agent: " + file };
                    }
                }
                else if (action == Pending.Run && script != null)
                {
                    if (!File.Exists(script)) { _status = "Script no longer exists: " + Path.GetFileName(script); _short = "Script missing"; }
                    else
                    {
                        var r = AgentRunner.Run(ws, script, OnPingDocument(), _pauseSolver);
                        _status = (r.Status == "ok" ? "OK" : "FAILED") + ": " + r.Id + " (" + r.Kind + ", " + r.DurationMs + " ms, transaction " + r.Transaction + ", solver " + r.Solver + ")";
                        _resultJson = r.ToJson();
                        _short = (r.Status == "ok" ? "Ran OK: " : "FAILED: ") + r.Id;
                        _log = new List<string>(r.Log);
                        if (!string.IsNullOrEmpty(r.Output)) _log.AddRange(r.Output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None));
                        if (r.Status != "ok") AddRuntimeMessage(GH_RuntimeMessageLevel.Error, r.Error.Length > 0 ? r.Error : "Script failed. See Log and results\\latest.json");
                        foreach (var d in r.Diagnostics.Where(d => d.StartsWith("Warning"))) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, d);
                        CopyResultForChat(r.Id, r.Status == "ok");
                        RefreshBaseline(Agent.HasRevit);   // what the script changed is in its result; the next update lists only the user's own edits
                    }
                }
                else if (action == Pending.Update)
                {
                    var now = AgentSnapshot.Take(CanvasCount(), Agent.HasRevit);
                    var text = AgentSnapshot.Describe(_baseline, now);
                    _baseline = new Dictionary<string, string>(now);
                    var wantedUpdate = _updateWanted; _updateWanted = null;
                    _status = "Session update written.";
                    _short = "Update sent";
                    try { wantedUpdate?.Invoke(text); } catch (Exception ex) { _status = "Update failed: " + ex.Message; }
                }
            }
            catch (Exception ex)
            {
                _status = "Error: " + ex.Message;
                _short = "Error";
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
            }

            var scripts = ws.ListScripts().Select(Path.GetFileName).ToList();
            Message = _short + "\n" + (scripts.Count > 0 ? scripts.Count + " in inbox" : "inbox empty");

            DA.SetData(0, _status);
            DA.SetDataList(1, _log);
            DA.SetData(2, _resultJson);
            DA.SetDataList(3, scripts);
        }

        static bool TryCopyToClipboard(string text)
        {
            try { Clipboard.SetDataObject(text, true, 5, 100); return true; }
            catch { return false; }
        }

        /// <summary>Shows a message box once the current solution has finished (a modal box inside a solve would stall it).</summary>
        static void ShowInfoLater(string title, string text)
        {
            var editor = global::Grasshopper.Instances.DocumentEditor;
            Action show = () => MessageBox.Show(text, title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            if (editor != null && !editor.IsDisposed) editor.BeginInvoke(show);
            else show();
        }

        // ---------------- buttons (called by AgentBridgeAttributes on the UI thread) ----------------

        internal static readonly string[] ButtonLabels = { "Context", "Profile", "Folder", "Paste & run", "Run latest", "Watch clipboard" };

        int IButtonOwner.ButtonCount => ButtonCount;
        protected virtual int ButtonCount => ButtonLabels.Length;
        string IButtonOwner.ButtonLabel(int i) => ButtonLabel(i);
        void IButtonOwner.OnButton(int i) => OnButton(i);

        /// <summary>The newest chat-ready result text (what is copied to the clipboard after a run).</summary>
        internal string LastChatText { get; private set; }

        /// <summary>Raised after a run with the chat-ready result text. The embedded browser uses it to fill the chat's input box.</summary>
        internal event Action<string> ResultReady;

        Dictionary<string, string> _baseline;   // the session facts as of the last context, update or run (what the next update is compared with)
        Action<string> _updateWanted;

        int CanvasCount() => OnPingDocument()?.ObjectCount ?? 0;

        /// <summary>Remembers the session as it is now, so the next update only lists what the USER changed afterwards.</summary>
        void RefreshBaseline(bool includeRevit)
        {
            try
            {
                var now = AgentSnapshot.Take(CanvasCount(), includeRevit);
                // Outside a solve the Revit API cannot be read: keep the old Revit facts so they are not reported as changes.
                if (!includeRevit && _baseline != null)
                    foreach (var kv in _baseline.Where(k => k.Key.StartsWith("Revit"))) now[kv.Key] = kv.Value;
                _baseline = new Dictionary<string, string>(now);
            }
            catch { }
        }

        /// <summary>Asks for a short "what changed since last time" text. Goes through a solve for the Revit API context.</summary>
        internal void RequestUpdateText(Action<string> deliver)
        {
            _updateWanted = deliver;
            _pending = Pending.Update;
            ExpireSolution(true);
        }

        /// <summary>Saves and runs agent text with no prompt. The caller has already decided that is allowed (the browser's auto-run).</summary>
        internal void RunSavedText(string text) => SaveAndRun(text, confirm: false);

        Action<string> _contextWanted;   // set by the browser: it wants the context text, not the file dialog and clipboard copy

        /// <summary>
        /// Asks for the context text and hands it to <paramref name="deliver"/> once it is written. Goes through a solve because reading the
        /// Revit model needs the API context that only a solve has.
        /// </summary>
        internal void RequestContextText(Action<string> deliver)
        {
            _contextWanted = deliver;
            _pending = Pending.Context;
            ExpireSolution(true);
        }

        internal AgentWorkspace Workspace() => new AgentWorkspace(_lastRoot);

        internal virtual string ButtonLabel(int i) => i == 5 ? (_watch ? "Watching: ON" : "Watch clipboard") : ButtonLabels[i];

        internal virtual void OnButton(int index)
        {
            var ws = new AgentWorkspace(_lastRoot);
            try
            {
                switch (index)
                {
                    case 0:
                        _pending = Pending.Context;
                        ExpireSolution(true);
                        break;
                    case 1:
                        using (var form = new AgentProfileForm(AgentProfile.Load()))
                        {
                            if (form.ShowDialog() == DialogResult.OK)
                            {
                                form.Result().Save();
                                _status = "Profile saved. Press Context to rewrite the context file with it.";
                                _short = "Profile saved";
                                ExpireSolution(true);
                            }
                        }
                        break;
                    case 2:
                        ws.Ensure();
                        Process.Start("explorer.exe", "\"" + ws.Root + "\"");
                        break;
                    case 3:
                        var text = Clipboard.ContainsText() ? Clipboard.GetText() : null;
                        var saved = ws.SaveFromText(text, out var msg);
                        _status = msg ?? "Nothing saved.";
                        _short = saved != null ? "Pasted " + Path.GetFileName(saved) : (text == null ? "Clipboard empty" : "Nothing saved");
                        // Saved: go straight to the same confirmation Run latest shows, then run it.
                        if (saved != null) RequestRun(saved);
                        else ExpireSolution(true);
                        break;
                    case 5:
                        SetWatch(!_watch);
                        _short = _watch ? "Watching clipboard" : "Watch off";
                        _status = _watch
                            ? "Watching the clipboard. When you copy a graph spec or script from your AI chat, a prompt appears in the corner of the screen."
                            : "Clipboard watching is off.";
                        if (_watch) AgentToast.ShowInfo("Watching the clipboard", "Copy a graph spec or script from your AI chat and a Run prompt will appear here. After each run the result is copied back, ready to paste into the chat.", System.Drawing.Color.SeaGreen, 7000);
                        ExpireSolution(true);
                        break;
                    case 4:
                        var latest = ws.ListScripts().FirstOrDefault();
                        if (latest == null) { _status = "Inbox is empty. Paste or save agent code first."; _short = "Inbox empty"; ExpireSolution(true); }
                        else RequestRun(latest);
                        break;
                }
            }
            catch (Exception ex)
            {
                _status = "Error: " + ex.Message;
                ExpireSolution(true);
            }
        }

        /// <summary>
        /// Queues a run with no confirmation dialog. Used by the clipboard prompt's Run button (that prompt is the confirmation)
        /// and by automated tests (rbk debug.invoke). Everything else goes through <see cref="RequestRun"/>.
        /// </summary>
        internal void RunWithoutConfirm(string path)
        {
            if (AgentWorkspace.LanguageOf(path) == "graph") { RunGraphNow(path); return; }
            _pending = Pending.Run;
            _pendingScript = path;
            ExpireSolution(true);
        }

        /// <summary>
        /// Builds a graph spec on this component's canvas. Runs straight from the UI event rather than inside a solve:
        /// editing the canvas does not need the Revit API context, and it must not happen mid-solution.
        /// </summary>
        void RunGraphNow(string path)
        {
            var ws = new AgentWorkspace(_lastRoot);
            try
            {
                var r = GraphBuilder.Build(ws, path, OnPingDocument());
                int made = r.Graph?["created"] is System.Text.Json.Nodes.JsonArray c ? c.Count : 0;
                _status = (r.Status == "ok" ? "OK" : "FAILED") + ": " + r.Id + " (graph, " + made + " components, " + r.DurationMs + " ms)";
                _short = r.Status == "ok" ? (made > 0 ? "Built " + made + " components" : "Lookup done") : "FAILED: " + r.Id;
                _resultJson = r.ToJson();
                _log = new List<string>();
                if (r.Status != "ok") _log.AddRange(r.Error.Split('\n'));
                else if (r.Graph?["messages"] is System.Text.Json.Nodes.JsonArray msgs)
                    foreach (var m in msgs) _log.Add(m["level"] + ": " + m["id"] + ": " + m["text"]);
                CopyResultForChat(r.Id, r.Status == "ok");
                RefreshBaseline(false);
            }
            catch (Exception ex)
            {
                _status = "Error: " + ex.Message;
                _short = "Error";
            }
            ExpireSolution(true);
        }

        void RequestRun(string path)
        {
            var text = File.ReadAllText(path);
            var header = ScriptHeader.Parse(text, ScriptHeader.Sanitize(Path.GetFileNameWithoutExtension(path)));

            bool skip = header.Kind == ScriptKind.Collect && _skipCollectConfirm;
            if (!skip && !Confirm(path, text, header)) return;

            if (header.IsGraph) { RunGraphNow(path); return; }
            _pending = Pending.Run;
            _pendingScript = path;
            ExpireSolution(true);
        }

        static bool Confirm(string path, string text, ScriptHeader header)
        {
            var lines = text.Replace("\r\n", "\n").Split('\n');
            var preview = string.Join("\n", lines.Take(22).Select(l => l.Length > 110 ? l.Substring(0, 110) + "..." : l));
            if (lines.Length > 22) preview += "\n... (" + (lines.Length - 22) + " more lines, open the file to read all)";

            var sb = new StringBuilder();
            if (header.IsGraph)
                sb.AppendLine("BUILDS GRAPH: adds Grasshopper components to this canvas (one undo step, nothing added if it fails).");
            else sb.AppendLine(header.Kind == ScriptKind.Collect
                ? "READ-ONLY (collect): anything it changes is rolled back."
                : "MODIFIES THE MODEL (run): kept as one undo step if it succeeds.");
            if (!header.KindDeclared && !header.IsGraph) sb.AppendLine("No header found, so this is treated as kind=run.");
            sb.AppendLine();
            sb.AppendLine("File: " + Path.GetFileName(path));
            sb.AppendLine("Purpose: " + (header.Purpose.Length > 0 ? header.Purpose : "(none given)"));
            sb.AppendLine("Lines: " + lines.Length);
            sb.AppendLine();
            sb.AppendLine(preview);
            sb.AppendLine();
            sb.AppendLine(header.IsGraph ? "Build this on the canvas now?" : "Run this code now?");

            return MessageBox.Show(sb.ToString(), "Redback Agent Bridge",
                MessageBoxButtons.YesNo,
                header.Kind == ScriptKind.Run && !header.IsGraph ? MessageBoxIcon.Warning : MessageBoxIcon.Question) == DialogResult.Yes;
        }

        // ---------------- clipboard watching ----------------

        public override void AddedToDocument(GH_Document document)
        {
            base.AddedToDocument(document);
            UpdateWatcher();
        }

        public override void RemovedFromDocument(GH_Document document)
        {
            StopWatcher();
            base.RemovedFromDocument(document);
        }

        public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
        {
            base.DocumentContextChanged(document, context);
            if (context == GH_DocumentContext.Close || context == GH_DocumentContext.Unloaded) StopWatcher();
            else if (context == GH_DocumentContext.Open || context == GH_DocumentContext.Loaded) UpdateWatcher();
        }

        void SetWatch(bool on)
        {
            _watch = on;
            UpdateWatcher();
        }

        void UpdateWatcher()
        {
            if (_watch && _watcher == null)
            {
                try
                {
                    _watcher = new ClipboardWatcher();
                    _watcher.TextCopied += OnClipboardText;
                }
                catch (Exception ex)
                {
                    _watcher = null; _watch = false;
                    _status = "Could not watch the clipboard: " + ex.Message;
                }
            }
            else if (!_watch) StopWatcher();
        }

        void StopWatcher()
        {
            if (_watcher == null) return;
            _watcher.TextCopied -= OnClipboardText;
            _watcher.Dispose();
            _watcher = null;
        }

        void OnClipboardText(string text)
        {
            try
            {
                if (!_watch) return;
                if (OnPingDocument() == null) { StopWatcher(); return; }   // component was deleted or the document closed
                if (_ownClip != null && text.Replace("\r\n", "\n") == _ownClip.Replace("\r\n", "\n")) return;   // our own result copy
                OfferToRun(text, requireMarker: true);
            }
            catch (Exception ex)
            {
                _status = "Clipboard watcher error: " + ex.Message;
            }
        }

        /// <summary>
        /// Shows the Run / Review / Ignore prompt for agent text. The clipboard watcher insists on the redback marker because it sees
        /// everything the user copies; the browser's per-code-block button does not, because clicking it is already deliberate.
        /// </summary>
        internal void OfferToRun(string text, bool requireMarker)
        {
            ScriptHeader header; string language;
            if (!AgentWorkspace.LooksRunnable(text, out header, out language))
            {
                if (requireMarker) return;
                if (string.IsNullOrWhiteSpace(text)) return;
                var ext = AgentWorkspace.GuessLanguage(text, out var code);
                header = ScriptHeader.Parse(code, "snippet");
                language = ext;
            }

            string banner = header.IsGraph
                ? "Adds Grasshopper components to the canvas (one undo step)."
                : header.Kind == ScriptKind.Collect
                    ? "Read-only (collect): anything it changes is rolled back."
                    : "MODIFIES THE MODEL (run): kept as one undo step if it succeeds." + (header.KindDeclared ? "" : " (No header, so treated as run.)");
            var accent = header.IsGraph || header.Kind == ScriptKind.Collect ? System.Drawing.Color.SeaGreen : System.Drawing.Color.DarkOrange;
            int lines = text.Split('\n').Length;
            var detail = (header.Purpose.Length > 0 ? header.Purpose : header.Id) + "\n" + language + ", " + lines + " lines";

            AgentToast.ShowRunPrompt("Agent Bridge: run this?", banner, detail, accent,
                run: () => SaveAndRun(text, confirm: false),
                review: () => SaveAndRun(text, confirm: true),
                ignore: null);
        }

        void SaveAndRun(string text, bool confirm)
        {
            var ws = new AgentWorkspace(_lastRoot);
            var saved = ws.SaveFromText(text, out var msg);
            if (saved == null) { _status = msg ?? "Nothing saved."; _short = "Nothing saved"; ExpireSolution(true); return; }
            if (confirm) RequestRun(saved); else RunWithoutConfirm(saved);
        }

        // ---------------- result back to the chat ----------------

        /// <summary>Puts a compact, chat-ready version of the last result on the clipboard.</summary>
        void CopyResultForChat(string id, bool ok)
        {
            if (!_copyResult) return;
            try
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(_resultJson) as System.Text.Json.Nodes.JsonObject;
                if (node == null) return;
                foreach (var k in new[] { "sha256", "startedUtc", "file", "revit", "durationMs", "language" }) node.Remove(k);
                foreach (var k in node.Select(kv => kv.Key).ToList())
                {
                    var v = node[k];
                    if (v == null || (v is System.Text.Json.Nodes.JsonValue jv && jv.TryGetValue<string>(out var sv) && sv.Length == 0)
                        || (v is System.Text.Json.Nodes.JsonArray ja && ja.Count == 0)) node.Remove(k);
                }
                var json = node.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
                if (json.Length > 12000) json = json.Substring(0, 12000) + "\n... (truncated)";

                var text = (ok
                    ? "Result of running `" + id + "` in Rhino/Grasshopper. If the task is not finished, send the next step as a single code block:\n\n"
                    : "Running `" + id + "` FAILED. Fix it and send the corrected version as a single code block:\n\n")
                    + "```json\n" + json + "\n```\n";

                LastChatText = text;
                _ownClip = text;
                if (!TryCopyToClipboard(text)) { _ownClip = null; _log.Add("(Could not copy the result: the clipboard is busy.)"); return; }
                try { ResultReady?.Invoke(text); } catch { }
                var title = ok ? "Done. Result copied" : "Failed. Details copied";
                var detail = "Paste it into the chat (Ctrl+V) so the AI can carry on.";
                var color = ok ? System.Drawing.Color.SeaGreen : System.Drawing.Color.Firebrick;
                var editor = global::Grasshopper.Instances.DocumentEditor;
                Action show = () => AgentToast.ShowInfo(title, detail, color, 6000);
                if (editor != null && !editor.IsDisposed) editor.BeginInvoke(show); else show();
            }
            catch (Exception ex) { _ownClip = null; _log.Add("(Could not copy the result: " + ex.Message + ")"); }   // a failed copy must never fail the run
        }

        // ---------------- context menu ----------------

        protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
        {
            base.AppendAdditionalComponentMenuItems(menu);
            var ws = new AgentWorkspace(_lastRoot);
            var scripts = ws.ListScripts();

            var runMenu = Menu_AppendItem(menu, "Run script");
            if (scripts.Count == 0) runMenu.DropDownItems.Add(new ToolStripMenuItem("(inbox is empty)") { Enabled = false });
            foreach (var s in scripts.Take(20))
            {
                var path = s;
                runMenu.DropDownItems.Add(new ToolStripMenuItem(Path.GetFileName(path), null, (o, e) => RequestRun(path)));
            }

            Menu_AppendItem(menu, "Pause solver while a script runs", (o, e) => _pauseSolver = !_pauseSolver, true, _pauseSolver);
            Menu_AppendItem(menu, "Watch clipboard for agent code", (o, e) => { SetWatch(!_watch); ExpireSolution(true); }, true, _watch);
            Menu_AppendItem(menu, "Copy the result to the clipboard after each run", (o, e) => _copyResult = !_copyResult, true, _copyResult);
            Menu_AppendItem(menu, "Skip confirmation for collect scripts", (o, e) => _skipCollectConfirm = !_skipCollectConfirm, true, _skipCollectConfirm);
        }

        public override bool Write(GH_IO.Serialization.GH_IWriter writer)
        {
            writer.SetBoolean("SkipCollectConfirm", _skipCollectConfirm);
            writer.SetBoolean("PauseSolver", _pauseSolver);
            writer.SetBoolean("WatchClipboard", _watch);
            writer.SetBoolean("CopyResult", _copyResult);
            return base.Write(writer);
        }

        public override bool Read(GH_IO.Serialization.GH_IReader reader)
        {
            if (reader.ItemExists("PauseSolver")) _pauseSolver = reader.GetBoolean("PauseSolver");
            if (reader.ItemExists("SkipCollectConfirm")) _skipCollectConfirm = reader.GetBoolean("SkipCollectConfirm");
            if (reader.ItemExists("WatchClipboard")) _watch = reader.GetBoolean("WatchClipboard");
            if (reader.ItemExists("CopyResult")) _copyResult = reader.GetBoolean("CopyResult");
            return base.Read(reader);
        }
    }
}
