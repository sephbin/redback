using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;

namespace Redback.Components.AgentBridge
{
    /// <summary>
    /// A floating browser window for the user's AI chat site, with extras that depend on the site's profile (see <see cref="SiteProfile"/>):
    /// a "Run in Rhino" button on every code block, buttons that put the context file, a session update or the last result into the chat's
    /// input box, and an optional auto-run that runs the AI's new code blocks as they finish streaming.
    /// It uses the WebView2 that Rhino already loads (same assembly version), with its own profile folder so sign-ins persist.
    /// Only one window exists at a time.
    /// </summary>
    internal sealed class AgentBrowserWindow : Form
    {
        static AgentBrowserWindow _current;

        sealed class Choice
        {
            public string Text, Value;
            public override string ToString() => Text;
        }

        readonly Func<AgentBridgeComponent> _findBridge;
        readonly Panel _host = new Panel { Dock = DockStyle.Fill, BackColor = Color.White };
        readonly TextBox _address = new TextBox { Dock = DockStyle.Fill };
        readonly Button _back = Tool("<"), _fwd = Tool(">"), _reload = Tool("Reload"), _go = Tool("Go");
        readonly Button _ctxBtn = Tool("Insert context"), _updBtn = Tool("Insert update"), _resBtn = Tool("Insert last result"), _infoBtn = Tool("Page info");
        readonly CheckBox _auto = new CheckBox { Text = "Auto-insert results", AutoSize = true, Anchor = AnchorStyles.Left };
        readonly CheckBox _autoSend = new CheckBox { Text = "Auto-send results", AutoSize = true, Anchor = AnchorStyles.Left };
        readonly ComboBox _autoRun = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 210, Anchor = AnchorStyles.Left };
        readonly Label _status = new Label { Text = "Starting browser...", AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = Color.DimGray };

        CoreWebView2Controller _ctl;
        CoreWebView2 _web;
        AgentBridgeComponent _subscribedTo;
        string _startUrl;
        SiteProfile _profile = SiteProfiles.Generic();
        BrowserPrefs _prefs = BrowserPrefs.Load();
        int _lastAutoRunIndex;
        bool _loadingPrefs;

        // auto-run bookkeeping
        readonly HashSet<string> _autoSeen = new HashSet<string>();
        int _autoChain;
        DateTime _lastAutoRun = DateTime.MinValue;

        static Button Tool(string text) => new Button { Text = text, AutoSize = true, Padding = new Padding(6, 1, 6, 1), Margin = new Padding(2), Anchor = AnchorStyles.Left };

        // ---------------- page script ----------------

        // Runs in every page before its own scripts, so nothing in it may assume the page exists yet.
        // Adds a run button to each code block (as the site profile describes them), reports clicks to the host,
        // and reports code blocks that finished STREAMING (they grew while we watched), which is what auto-run uses.
        // Blocks that were already there in full (an old conversation loading) never grow, so they are never auto-run.
        const string PageScript = @"
(function () {
  if (window.__redbackAgent) return;
  window.__redbackAgent = true;
  var cfg = { codeBlockSelector: 'pre', codeSelector: 'code', buttonPlacement: 'before', minCodeLength: 20 };
  var post = function (m) { window.chrome.webview.postMessage(m); };
  var born = Date.now();
  var states = new WeakMap();

  function all(sel) { try { return Array.prototype.slice.call(document.querySelectorAll(sel)); } catch (e) { return []; } }
  function codeEl(b) { var c = cfg.codeSelector ? b.querySelector(cfg.codeSelector) : null; return c || b; }
  function codeOf(b) { return codeEl(b).innerText; }
  function langOf(b) {
    var cls = (codeEl(b).className || '') + ' ' + (b.className || '');
    var m = /language-([\w#+-]+)/i.exec(cls);
    return m ? m[1].toLowerCase() : '';
  }
  function clean() {
    all('[data-rbk-bar]').forEach(function (n) { n.remove(); });
    all('[data-rbk]').forEach(function (n) { delete n.dataset.rbk; });
  }
  function decorate() {
    all(cfg.codeBlockSelector).forEach(function (blk) {
      if (blk.dataset.rbk) return;
      if (codeOf(blk).trim().length < cfg.minCodeLength) return;   // too short yet (still streaming) or not code; looked at again later
      blk.dataset.rbk = '1';
      var bar = document.createElement('div');
      bar.setAttribute('data-rbk-bar', '1');
      bar.style.cssText = 'display:flex;justify-content:flex-end;margin:2px 0;';
      var b = document.createElement('button');
      b.textContent = '\u25B6 Run in Rhino';
      b.style.cssText = 'font:12px Segoe UI,sans-serif;padding:2px 10px;border:1px solid #777;border-radius:4px;background:#f3f3f3;color:#111;cursor:pointer;';
      b.addEventListener('click', function (e) {
        e.preventDefault(); e.stopPropagation();
        post({ type: 'run', lang: langOf(blk), text: codeOf(blk) });
      });
      bar.appendChild(b);
      blk.parentNode.insertBefore(bar, cfg.buttonPlacement === 'after' ? blk.nextSibling : blk);
    });
  }
  function watch() {
    var now = Date.now();
    if (now - born < 4000) return;   // let the page settle before judging anything
    all('[data-rbk]').forEach(function (blk) {
      var len = codeOf(blk).length, st = states.get(blk);
      if (!st) { states.set(blk, { last: len, grew: false, since: now, fired: false }); return; }
      if (len !== st.last) { st.last = len; st.grew = true; st.since = now; }
      else if (st.grew && !st.fired && now - st.since > 2500) {   // grew, then stayed still: the reply finished
        st.fired = true;
        post({ type: 'autoblock', lang: langOf(blk), text: codeOf(blk) });
      }
    });
  }

  setInterval(decorate, 1500);   // also catches blocks that appear while a reply is streaming
  setInterval(watch, 600);
  var observed = false;
  function observe() {
    if (observed || !document.documentElement) return;
    observed = true;
    var timer = null;
    new MutationObserver(function () { clearTimeout(timer); timer = setTimeout(decorate, 250); })
      .observe(document.documentElement, { childList: true, subtree: true });
  }
  observe();
  document.addEventListener('DOMContentLoaded', function () { observe(); decorate(); });

  window.chrome.webview.addEventListener('message', function (e) {
    var m = e.data;
    if (m && m.type === 'config' && m.config) {
      for (var k in m.config) cfg[k] = m.config[k];
      clean(); decorate();
    }
  });
})();";

        // Finding the chat's prompt box and putting text into it. Rich editors (ProseMirror, Lexical) ignore plain value changes,
        // so this is several small steps: focus, a real paste event, and fallbacks, each checked.
        // Called with the profile's selector (may be empty) as a JSON string literal.
        const string FindInputScript = @"
(function (sel) {
  var vis = function (e) { return e && e.offsetParent !== null && e.getBoundingClientRect().width > 100; };
  var isInput = function (e) { return e && (e.tagName === 'TEXTAREA' || (e.tagName === 'INPUT' && (e.type === 'text' || e.type === 'search')) || e.isContentEditable); };
  var el = null;
  if (sel) {
    try {
      var c = Array.prototype.slice.call(document.querySelectorAll(sel)).filter(vis);
      el = c.length ? c[c.length - 1] : null;
    } catch (e) { }
  }
  if (!el) {
    el = document.activeElement;
    if (!isInput(el)) {
      var all = Array.prototype.slice.call(document.querySelectorAll('textarea, input[type=text], [contenteditable=true], [contenteditable=plaintext-only], [role=textbox]')).filter(vis);
      el = all.length ? all[all.length - 1] : null;
    }
  }
  if (!el) return JSON.stringify({ found: false });
  el.focus();
  window.__rbkEl = el;
  var len = (el.value !== undefined ? el.value : el.innerText).length;
  return JSON.stringify({ found: true, tag: el.tagName, editable: !!el.isContentEditable, cls: (el.className || '').toString().slice(0, 60), len: len });
})(";

        const string LengthScript = "(function(){var e=window.__rbkEl;return e?(e.value!==undefined?e.value:e.innerText).length:-1;})()";

        const string SetValueScript = @"
(function (text) {
  var el = window.__rbkEl; if (!el) return false;
  var proto = el.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
  var setter = Object.getOwnPropertyDescriptor(proto, 'value').set;
  setter.call(el, (el.value ? el.value + '\n\n' : '') + text);
  el.dispatchEvent(new Event('input', { bubbles: true }));
  return true;
})(";

        const string PasteScript = @"
(function (text) {
  var el = window.__rbkEl; if (!el) return false;
  el.focus();
  var dt = new DataTransfer(); dt.setData('text/plain', text);
  // dispatchEvent returns false when a handler called preventDefault(), i.e. the page took the paste itself.
  // Chat sites do that, and some turn a long paste into an attachment chip, so the box text does not grow.
  return !el.dispatchEvent(new ClipboardEvent('paste', { clipboardData: dt, bubbles: true, cancelable: true }));
})(";

        const string ExecScript = @"
(function (text) {
  var el = window.__rbkEl; if (!el) return false;
  el.focus();
  return document.execCommand('insertText', false, text);
})(";

        const string ClickScript = @"
(function (sel) {
  var b = null;
  try { b = document.querySelector(sel); } catch (e) { }
  if (b && !b.disabled) { b.click(); return true; }
  return false;
})(";

        // Reports what the page is made of (no page text), to find out why the buttons do not attach on a given site.
        const string DiagnoseScript = @"
(function () {
  function d(e) { var r = e.getBoundingClientRect(); return { tag: e.tagName, id: e.id || '', cls: (e.className || '').toString().slice(0, 70), testid: e.getAttribute('data-testid') || '', role: e.getAttribute('role') || '', visible: e.offsetParent !== null, w: Math.round(r.width), h: Math.round(r.height) }; }
  var pick = function (sel, n) { return Array.prototype.slice.call(document.querySelectorAll(sel)).slice(0, n).map(d); };
  var btn = Array.prototype.slice.call(document.querySelectorAll('button, [role=button]'))
    .map(function (b) { return (b.getAttribute('aria-label') || b.innerText || '').trim().slice(0, 30); })
    .filter(function (t) { return /copy|download|code|file|artifact|preview|send/i.test(t); });
  return JSON.stringify({
    url: location.origin + location.pathname.replace(/[0-9a-f-]{20,}/g, '<id>'),
    title: document.title.slice(0, 40),
    pre: document.querySelectorAll('pre').length,
    preWithRunButton: document.querySelectorAll('[data-rbk]').length,
    code: document.querySelectorAll('code').length,
    iframes: document.querySelectorAll('iframe').length,
    shadowHosts: Array.prototype.filter.call(document.querySelectorAll('*'), function (e) { return e.shadowRoot; }).length,
    textareas: pick('textarea', 4),
    editables: pick('[contenteditable=true], [contenteditable=plaintext-only], [role=textbox]', 6),
    codeLikeButtons: btn.slice(0, 15),
    monacoOrCodeMirror: document.querySelectorAll('.monaco-editor, .cm-editor, .CodeMirror').length
  });
})()";

        // ---------------- open / close ----------------

        public static void Open(string url, Func<AgentBridgeComponent> findBridge)
        {
            if (_current != null && !_current.IsDisposed)
            {
                _current.Bind(findBridge);
                if (!string.IsNullOrWhiteSpace(url)) _current.NavigateTo(url);
                _current.WindowState = _current.WindowState == FormWindowState.Minimized ? FormWindowState.Normal : _current.WindowState;
                _current.BringToFront();
                return;
            }
            _current = new AgentBrowserWindow(url, findBridge);
            var owner = global::Grasshopper.Instances.DocumentEditor;
            if (owner != null && !owner.IsDisposed) _current.Show(owner); else _current.Show();
        }

        /// <summary>Runs script in the page and returns its JSON result. For automated tests only.</summary>
        public static async System.Threading.Tasks.Task<string> EvalAsync(string js)
        {
            if (_current?._web == null) return "(no browser)";
            return await _current._web.ExecuteScriptAsync(js);
        }

        /// <summary>Tests only: pretends the page reported a finished code block.</summary>
        public static void DebugAutoBlock(string lang, string text) => _current?.OnAutoBlock(lang, text);

        public static void CloseCurrent()
        {
            try { _current?.Close(); } catch { }
        }

        AgentBrowserWindow(string url, Func<AgentBridgeComponent> findBridge)
        {
            _findBridge = findBridge;
            _startUrl = url;
            Text = "Redback Agent Browser";
            Font = new Font("Segoe UI", 9f);
            StartPosition = FormStartPosition.Manual;
            var area = Screen.PrimaryScreen.WorkingArea;
            Size = new Size(Math.Min(560, area.Width / 2), area.Height - 80);
            Location = new Point(area.Right - Width - 10, area.Top + 20);

            var bar = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 5, RowCount = 2, Padding = new Padding(4) };
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bar.Controls.Add(_back, 0, 0); bar.Controls.Add(_fwd, 1, 0); bar.Controls.Add(_reload, 2, 0);
            bar.Controls.Add(_address, 3, 0); bar.Controls.Add(_go, 4, 0);
            _address.Margin = new Padding(2, 5, 2, 2);

            var row2 = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true, Margin = new Padding(0) };
            row2.Controls.Add(_ctxBtn); row2.Controls.Add(_updBtn); row2.Controls.Add(_resBtn); row2.Controls.Add(_infoBtn);
            row2.Controls.Add(_auto); row2.Controls.Add(_autoSend);
            row2.Controls.Add(new Label { Text = "Auto-run:", AutoSize = true, Margin = new Padding(6, 7, 0, 0) });
            row2.Controls.Add(_autoRun);
            bar.Controls.Add(row2, 0, 1); bar.SetColumnSpan(row2, 5);

            foreach (var c in new[] {
                new Choice { Text = "Off", Value = "off" },
                new Choice { Text = "Read-only code", Value = "readonly" },
                new Choice { Text = "Read-only code + graphs", Value = "readonlygraph" },
                new Choice { Text = "Everything", Value = "everything" } })
                _autoRun.Items.Add(c);
            _loadingPrefs = true;
            _auto.Checked = _prefs.AutoInsert;
            _autoSend.Checked = _prefs.AutoSend;
            _autoRun.SelectedIndex = Math.Max(0, _autoRun.Items.Cast<Choice>().ToList().FindIndex(c => c.Value == _prefs.AutoRun));
            _lastAutoRunIndex = _autoRun.SelectedIndex;
            _loadingPrefs = false;

            var statusBar = new Panel { Dock = DockStyle.Bottom, Height = 22, Padding = new Padding(6, 3, 6, 0) };
            _status.Dock = DockStyle.Fill;
            statusBar.Controls.Add(_status);

            Controls.Add(_host);
            Controls.Add(statusBar);
            Controls.Add(bar);

            _back.Click += (s, e) => { if (_web != null && _web.CanGoBack) _web.GoBack(); };
            _fwd.Click += (s, e) => { if (_web != null && _web.CanGoForward) _web.GoForward(); };
            _reload.Click += (s, e) => _web?.Reload();
            _go.Click += (s, e) => NavigateTo(_address.Text);
            _address.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; NavigateTo(_address.Text); } };
            _ctxBtn.Click += (s, e) => { _autoChain = 0; InsertContext(); };
            _updBtn.Click += (s, e) => { _autoChain = 0; InsertUpdate(); };
            _resBtn.Click += (s, e) => InsertLastResult();
            _infoBtn.Click += (s, e) => ShowPageInfo();
            _auto.CheckedChanged += (s, e) => SavePrefs();
            _autoSend.CheckedChanged += (s, e) => SavePrefs();
            _autoRun.SelectedIndexChanged += (s, e) => OnAutoRunChanged();
            _host.Resize += (s, e) => FitBrowser();
            Shown += async (s, e) => await InitBrowserAsync();
            FormClosed += (s, e) => Cleanup();

            Bind(findBridge);
        }

        void SavePrefs()
        {
            if (_loadingPrefs) return;
            _prefs.AutoInsert = _auto.Checked;
            _prefs.AutoSend = _autoSend.Checked;
            _prefs.AutoRun = (_autoRun.SelectedItem as Choice)?.Value ?? "off";
            _prefs.Save();
        }

        void OnAutoRunChanged()
        {
            if (_loadingPrefs) return;
            var choice = _autoRun.SelectedItem as Choice;
            if (choice?.Value == "everything")
            {
                var ok = MessageBox.Show(this,
                    "Everything means the AI's code runs the moment it finishes writing it, including code that CHANGES your Revit model or Rhino document, with no prompt.\n\n"
                    + "Each run is still one undo step, and it stops after " + _prefs.MaxChain + " runs in a row. Turn this on only for models you can afford to undo.\n\nTurn it on?",
                    "Auto-run: everything", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                if (ok != DialogResult.Yes) { _loadingPrefs = true; _autoRun.SelectedIndex = _lastAutoRunIndex; _loadingPrefs = false; return; }
            }
            _lastAutoRunIndex = _autoRun.SelectedIndex;
            _autoChain = 0;
            SavePrefs();
            SetStatus(choice?.Value == "off" ? "Auto-run is off." : "Auto-run: " + choice?.Text + ". It only runs new code the AI finishes writing, never code already on the page.");
        }

        void Bind(Func<AgentBridgeComponent> findBridge)
        {
            var bridge = findBridge();
            if (ReferenceEquals(bridge, _subscribedTo)) return;
            if (_subscribedTo != null) _subscribedTo.ResultReady -= OnResultReady;
            _subscribedTo = bridge;
            if (bridge != null) bridge.ResultReady += OnResultReady;
        }

        void Cleanup()
        {
            if (_subscribedTo != null) _subscribedTo.ResultReady -= OnResultReady;
            _subscribedTo = null;
            try { _ctl?.Close(); } catch { }
            _ctl = null; _web = null;
            if (_current == this) _current = null;
        }

        // ---------------- browser ----------------

        async System.Threading.Tasks.Task InitBrowserAsync()
        {
            try
            {
                var dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Redback", "AgentBrowser", "WebView2");
                Directory.CreateDirectory(dataDir);
                var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
                _ctl = await env.CreateCoreWebView2ControllerAsync(_host.Handle);
                _web = _ctl.CoreWebView2;
                FitBrowser();

                _web.Settings.AreDefaultContextMenusEnabled = true;
                await _web.AddScriptToExecuteOnDocumentCreatedAsync(PageScript);
                _web.WebMessageReceived += OnWebMessage;
                _web.NewWindowRequested += (s, e) => { e.Handled = true; _web.Navigate(e.Uri); };   // keep sign-in popups and links in this window
                _web.SourceChanged += (s, e) => { if (!_address.Focused) _address.Text = _web.Source; };
                _web.DocumentTitleChanged += (s, e) => Text = (string.IsNullOrEmpty(_web.DocumentTitle) ? "" : _web.DocumentTitle + " - ") + "Redback Agent Browser";
                _web.DOMContentLoaded += (s, e) => ApplyProfileForCurrentPage();
                _web.NavigationCompleted += (s, e) =>
                {
                    _back.Enabled = _web.CanGoBack; _fwd.Enabled = _web.CanGoForward;
                    if (e.IsSuccess) { AgentBrowserSettings.SaveLastUrl(_web.Source); ApplyProfileForCurrentPage(); }
                    else SetStatus("Could not load the page (" + e.WebErrorStatus + ").");
                };

                if (string.IsNullOrWhiteSpace(_startUrl)) _startUrl = AgentBrowserSettings.LoadLastUrl();
                if (string.IsNullOrWhiteSpace(_startUrl)) ShowStartPage(); else NavigateTo(_startUrl);
                SetStatus(_subscribedTo == null ? "Not connected to a component." : "Ready.");
            }
            catch (Exception ex)
            {
                SetStatus("Browser could not start: " + ex.Message);
                MessageBox.Show("The embedded browser could not start.\n\n" + ex.Message
                    + "\n\nIt needs the Microsoft Edge WebView2 runtime, which Rhino also uses.", "Redback Agent Browser", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        /// <summary>Picks the site profile for the page that just loaded and tells the page script how to find code blocks there.</summary>
        void ApplyProfileForCurrentPage()
        {
            if (_web == null) return;
            try
            {
                var url = _web.Source;
                if (string.IsNullOrEmpty(url) || url.StartsWith("about:") || url.StartsWith("data:")) return;
                var p = SiteProfiles.ForUrl(url);
                bool changed = p.Name != _profile.Name;
                _profile = p;
                _web.PostWebMessageAsJson(SiteProfiles.ConfigMessage(p));
                if (changed) SetStatus("Site profile: " + p.Name);
            }
            catch (Exception ex) { SetStatus("Could not apply the site profile: " + ex.Message); }
        }

        void FitBrowser()
        {
            if (_ctl == null) return;
            _ctl.Bounds = new Rectangle(0, 0, Math.Max(1, _host.ClientSize.Width), Math.Max(1, _host.ClientSize.Height));
        }

        void ShowStartPage()
        {
            var links = string.Concat(SiteProfiles.LoadAll().Where(p => !string.IsNullOrEmpty(p.StartUrl))
                .Select(p => "<li><a href='" + System.Net.WebUtility.HtmlEncode(p.StartUrl) + "'>" + System.Net.WebUtility.HtmlEncode(p.Name) + "</a></li>"));
            _web?.NavigateToString("<html><body style='font:15px Segoe UI,sans-serif;margin:32px;color:#333'><h2>Redback Agent Browser</h2>"
                + (links.Length > 0 ? "<p>Open a chat:</p><ul>" + links + "</ul>" : "")
                + "<p>Or type the address of your AI chat in the box above and press Enter. Your sign-in is remembered next time.</p>"
                + "<p>Once the chat is open, every code block gets a <b>Run in Rhino</b> button. "
                + "<b>Insert context</b> puts the context file into the chat, <b>Insert update</b> adds what you changed since, "
                + "and <b>Insert last result</b> puts the last run's result there.</p></body></html>");
        }

        public void NavigateTo(string text)
        {
            if (_web == null || string.IsNullOrWhiteSpace(text)) return;
            var t = text.Trim();
            if (!t.Contains("://") && !t.StartsWith("about:")) t = "https://" + t;
            try { _web.Navigate(t); }
            catch (Exception ex) { SetStatus("Not a valid address: " + ex.Message); }
        }

        void SetStatus(string text) { if (!IsDisposed) _status.Text = text; }

        // ---------------- messages from the page ----------------

        static string Fence(string lang, string text)
        {
            string fence = lang == "python" || lang == "py" || lang == "python3" ? "python"
                : lang == "csharp" || lang == "cs" || lang == "c#" ? "csharp"
                : lang == "json" || lang == "grasshopper" ? "json"
                : text.TrimStart().StartsWith("{") ? "json" : "";
            return "```" + fence + "\n" + text.TrimEnd() + "\n```";
        }

        void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                using (var doc = JsonDocument.Parse(e.WebMessageAsJson))
                {
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("type", out var type)) return;
                    var kind = type.GetString();
                    var lang = root.TryGetProperty("lang", out var l) ? (l.GetString() ?? "") : "";
                    var text = root.TryGetProperty("text", out var t) ? (t.GetString() ?? "") : "";

                    if (kind == "run")
                    {
                        var bridge = _findBridge();
                        if (bridge == null) { SetStatus("Not connected to a component. Press Open browser on the Agent Browser component."); return; }
                        Bind(_findBridge);
                        _autoChain = 0;   // a deliberate click starts a fresh count
                        bridge.OfferToRun(Fence(lang, text), requireMarker: false);
                        SetStatus("Sent code block to Rhino. Answer the prompt in the corner of your screen.");
                    }
                    else if (kind == "autoblock") OnAutoBlock(lang, text);
                }
            }
            catch (Exception ex) { SetStatus("Message from page failed: " + ex.Message); }
        }

        // ---------------- auto-run ----------------

        /// <summary>
        /// The page says the AI just finished writing a code block. Run it only if the user's auto-run setting allows that kind,
        /// it carries the redback header (so it is meant for us), we have not run this exact text, and the run-in-a-row limit is not reached.
        /// </summary>
        void OnAutoBlock(string lang, string text)
        {
            var mode = (_autoRun.SelectedItem as Choice)?.Value ?? "off";
            if (mode == "off") return;

            var bridge = _findBridge();
            if (bridge == null) return;
            Bind(_findBridge);

            var fenced = Fence(lang, text);
            if (!AgentWorkspace.LooksRunnable(fenced, out var header, out var language)) return;   // not meant for us: never auto-run it

            bool allowed = header.IsGraph ? (mode == "readonlygraph" || mode == "everything")
                : header.Kind == ScriptKind.Collect ? true
                : mode == "everything";
            if (!allowed)
            {
                SetStatus("Auto-run skipped '" + header.Id + "': it changes the model. Use its Run in Rhino button.");
                return;
            }

            var hash = AgentRunner.Sha(fenced);
            if (!_autoSeen.Add(hash)) return;   // exactly this text already ran

            if ((DateTime.Now - _lastAutoRun).TotalMinutes > 10) _autoChain = 0;   // a long pause ends the chain
            if (_autoChain >= _prefs.MaxChain)
            {
                SetStatus("Auto-run paused after " + _prefs.MaxChain + " runs in a row. Click a Run in Rhino button, or Insert context, to continue.");
                AgentToast.ShowInfo("Auto-run paused", "It ran " + _prefs.MaxChain + " times in a row. Check what the AI is doing, then click Run in Rhino on the next block to continue.", Color.DarkOrange, 9000);
                return;
            }

            _autoChain++;
            _lastAutoRun = DateTime.Now;
            SetStatus("Auto-running '" + header.Id + "' (" + _autoChain + " of " + _prefs.MaxChain + " in a row).");
            AgentToast.ShowInfo("Auto-running: " + header.Id, (header.Purpose.Length > 0 ? header.Purpose + "\n" : "") + language, header.IsGraph || header.Kind == ScriptKind.Collect ? Color.SeaGreen : Color.DarkOrange, 4000);
            bridge.RunSavedText(fenced);
        }

        // ---------------- fill the chat's prompt box ----------------

        async void InsertIntoChat(string text, string what)
        {
            if (_web == null) return;
            try
            {
                _ctl.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);   // the page needs focus for rich editors to accept input
                var found = JsonDocument.Parse(Unquote(await _web.ExecuteScriptAsync(FindInputScript + JsonSerializer.Serialize(_profile.InputSelector ?? "") + ")"))).RootElement;
                if (!found.GetProperty("found").GetBoolean())
                {
                    SetStatus("Could not find the chat's input box. Click into it once, then try again. (Page info shows what the page has.)");
                    return;
                }
                var literal = JsonSerializer.Serialize(text);
                string tag = found.GetProperty("tag").GetString();
                int before = found.GetProperty("len").GetInt32();
                string how = _profile.InsertMethod ?? "auto";
                bool plainBox = tag == "TEXTAREA" || tag == "INPUT";

                if (how == "value" || (how == "auto" && plainBox))
                {
                    await _web.ExecuteScriptAsync(SetValueScript + literal + ");");
                }
                else if (how == "insertText")
                {
                    await _web.ExecuteScriptAsync(ExecScript + literal + ");");
                    await System.Threading.Tasks.Task.Delay(250);
                }
                else
                {
                    bool pageTookIt = (await _web.ExecuteScriptAsync(PasteScript + literal + ");")).Trim() == "true";
                    if (pageTookIt)
                    {
                        // The page handled the paste itself (possibly as an attachment). Typing it in as well would insert it twice.
                        SetStatus(what + " pasted into the chat. If the chat shows it as an attachment, that is the chat's own handling of long text.");
                        await AfterInsert(what);
                        return;
                    }
                    await System.Threading.Tasks.Task.Delay(250);
                    if (how == "auto" && await ReadLength() <= before)
                    {
                        await _web.ExecuteScriptAsync(ExecScript + literal + ");");
                        await System.Threading.Tasks.Task.Delay(250);
                    }
                }

                int after = await ReadLength();
                if (after > before)
                {
                    SetStatus(what + " inserted in the chat box (" + (after - before) + " characters).");
                    await AfterInsert(what);
                }
                else
                {
                    SetStatus("The chat box ignored the " + what.ToLowerInvariant() + ". It is on the clipboard: paste it yourself. (Page info and the site profile can help.)");
                    try { Clipboard.SetText(text); } catch { }
                }
            }
            catch (Exception ex) { SetStatus("Insert failed: " + ex.Message); }
        }

        /// <summary>After a RESULT went in: press send, if the user turned that on. Never for the context or an update.</summary>
        async System.Threading.Tasks.Task AfterInsert(string what)
        {
            if (what != "Result" || !_autoSend.Checked) return;
            if (string.IsNullOrWhiteSpace(_profile.SendSelector)) { SetStatus("Auto-send needs a send button selector in the site profile."); return; }
            await System.Threading.Tasks.Task.Delay(600);   // give the editor a moment to enable its send button
            var sent = (await _web.ExecuteScriptAsync(ClickScript + JsonSerializer.Serialize(_profile.SendSelector) + ")")).Trim() == "true";
            SetStatus(sent ? "Result inserted and sent." : "Result inserted, but the send button was not found or not enabled. Press send yourself.");
        }

        async System.Threading.Tasks.Task<int> ReadLength()
        {
            int n; return int.TryParse((await _web.ExecuteScriptAsync(LengthScript)).Trim(), out n) ? n : -1;
        }

        /// <summary>ExecuteScriptAsync returns JSON, so a string result arrives quoted and escaped. Undo that.</summary>
        static string Unquote(string json) => json.StartsWith("\"") ? JsonSerializer.Deserialize<string>(json) : json;

        async void ShowPageInfo()
        {
            if (_web == null) return;
            try
            {
                var report = Unquote(await _web.ExecuteScriptAsync(DiagnoseScript));
                var pretty = JsonSerializer.Serialize(JsonDocument.Parse(report).RootElement, new JsonSerializerOptions { WriteIndented = true });
                pretty = "site profile in use: " + _profile.Name + "\n" + pretty;
                Clipboard.SetText(pretty);
                SetStatus("Page info copied to the clipboard (no page text in it). Paste it where you can share it.");
            }
            catch (Exception ex) { SetStatus("Page info failed: " + ex.Message); }
        }

        void InsertContext()
        {
            var bridge = _findBridge();
            if (bridge == null) { SetStatus("Not connected to a component. Press Open browser on the Agent Browser component."); return; }
            Bind(_findBridge);
            SetStatus("Writing the context...");
            bridge.RequestContextText(text => BeginInvoke((Action)(() => InsertIntoChat(text, "Context"))));
        }

        void InsertUpdate()
        {
            var bridge = _findBridge();
            if (bridge == null) { SetStatus("Not connected to a component. Press Open browser on the Agent Browser component."); return; }
            Bind(_findBridge);
            SetStatus("Checking what changed...");
            bridge.RequestUpdateText(text => BeginInvoke((Action)(() => InsertIntoChat(text, "Update"))));
        }

        void InsertLastResult()
        {
            var text = _findBridge()?.LastChatText;
            if (string.IsNullOrEmpty(text)) { SetStatus("No result yet. Run something first."); return; }
            InsertIntoChat(text, "Result");
        }

        void OnResultReady(string text)
        {
            if (IsDisposed) return;
            BeginInvoke((Action)(() =>
            {
                if (_auto.Checked) InsertIntoChat(text, "Result");
                else SetStatus("Result ready. Press Insert last result to put it in the chat.");
            }));
        }
    }

    /// <summary>Per-user browser settings. Kept out of the Grasshopper file on purpose: a shared definition must not be able to switch auto-run on.</summary>
    internal sealed class BrowserPrefs
    {
        public string AutoRun { get; set; } = "off";          // off | readonly | readonlygraph | everything
        public bool AutoInsert { get; set; } = true;
        public bool AutoSend { get; set; }
        public int MaxChain { get; set; } = 5;                // automatic runs in a row before it stops and waits

        static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Redback", "AgentBridge", "browser-prefs.json");

        public static BrowserPrefs Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var p = JsonSerializer.Deserialize<BrowserPrefs>(File.ReadAllText(FilePath));
                    if (p != null)
                    {
                        if (p.MaxChain < 1) p.MaxChain = 1;
                        if (p.MaxChain > 20) p.MaxChain = 20;
                        return p;
                    }
                }
            }
            catch { }
            return new BrowserPrefs();
        }

        public void Save()
        {
            try { Directory.CreateDirectory(Path.GetDirectoryName(FilePath)); File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true })); }
            catch { }
        }
    }

    internal static class AgentBrowserSettings
    {
        static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Redback", "AgentBridge", "browser-url.txt");

        public static string LoadLastUrl()
        {
            try { return File.Exists(FilePath) ? File.ReadAllText(FilePath).Trim() : null; } catch { return null; }
        }

        public static void SaveLastUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url) || !(url.StartsWith("http://") || url.StartsWith("https://"))) return;
            try { Directory.CreateDirectory(Path.GetDirectoryName(FilePath)); File.WriteAllText(FilePath, url); } catch { }
        }
    }
}
