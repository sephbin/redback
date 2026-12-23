using System;
using Grasshopper.Kernel;

namespace Redback.Components.AgentBridge
{
    /// <summary>
    /// The browser version of the Agent Bridge. It is the same engine (runs graph specs, Python and C#, folder, profile, results),
    /// with a browser window for the AI chat instead of the clipboard workflow. It needs no other component.
    /// </summary>
    public class AgentBrowserComponent : AgentBridgeComponent
    {
        string _url;

        public AgentBrowserComponent() : base("Agent Browser", "Browser",
            "Your AI chat in a browser window inside Rhino. Code blocks in the chat get a Run in Rhino button, and one click puts the context file or "
            + "the last result into the chat. Runs what the AI produces itself, so no other component is needed. "
            + "(For a normal browser plus the clipboard, use Agent Bridge.)")
        { }

        public override Guid ComponentGuid => new Guid("a7d2e4c9-1b53-4f86-8e0a-5c9d3b7f1e24");

        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            base.RegisterInputParams(p);   // Folder
            p.AddTextParameter("Url", "U", "Address of the AI chat. Leave empty to reopen the last page you used.", GH_ParamAccess.item);
            p[1].Optional = true;
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            string url = null;
            DA.GetData(1, ref url);
            _url = string.IsNullOrWhiteSpace(url) ? null : url;
            base.SolveInstance(DA);
        }

        // ---------------- buttons ----------------

        static readonly string[] Labels = { "Open browser", "Close browser", "Profile", "Folder" };
        protected override int ButtonCount => Labels.Length;
        internal override string ButtonLabel(int i) => Labels[i];

        internal override void OnButton(int index)
        {
            switch (index)
            {
                case 0: OpenBrowser(); break;
                case 1: CloseBrowser(); break;
                case 2: base.OnButton(1); break;   // Profile
                case 3: base.OnButton(2); break;   // Folder
            }
        }

        internal void OpenBrowser()
        {
            try { AgentBrowserWindow.Open(_url, () => this); _status = "Browser open."; _short = "Browser open"; }
            catch (Exception ex) { _status = "Error: " + ex.Message; _short = "Error"; }
            ExpireSolution(true);
        }

        internal void CloseBrowser()
        {
            AgentBrowserWindow.CloseCurrent();
            _status = "Browser closed.";
            _short = "Browser closed";
            ExpireSolution(true);
        }

        /// <summary>Tests only: pretends the page reported that the AI finished writing a code block.</summary>
        internal void DebugAutoBlock(string lang, string text) => AgentBrowserWindow.DebugAutoBlock(lang, text);

        /// <summary>Tests only: evaluates script in the page; the answer shows in Status.</summary>
        internal async void DebugEval(string js)
        {
            try { _status = "eval: " + await AgentBrowserWindow.EvalAsync(js); }
            catch (Exception ex) { _status = "eval error: " + ex.Message; }
            ExpireSolution(true);
        }
    }
}
