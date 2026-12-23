using System;
using System.Drawing;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;

namespace Redback.Components.AgentBridge
{
    /// <summary>Who the user is and what they do. Saved per Windows user and written into the agent context file.</summary>
    public sealed class AgentProfile
    {
        public string Role { get; set; } = "";
        public string DailyWork { get; set; } = "";
        // How the agent should build things: "Grasshopper" (native components first, scripts as fallback), "Python" or "C#" (scripts only).
        // Older profiles stored "No preference"; that now means Grasshopper first.
        public string Language { get; set; } = "Grasshopper";

        [System.Text.Json.Serialization.JsonIgnore]
        public string Mode => Language == "Python" ? "python" : Language == "C#" ? "csharp" : "grasshopper";
        public string Notes { get; set; } = "";

        public bool IsEmpty =>
            string.IsNullOrWhiteSpace(Role) && string.IsNullOrWhiteSpace(DailyWork) && string.IsNullOrWhiteSpace(Notes)
            && Mode == "grasshopper";

        public static string FilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Redback", "AgentBridge", "profile.json");

        public static AgentProfile Load()
        {
            try
            {
                if (File.Exists(FilePath))
                    return JsonSerializer.Deserialize<AgentProfile>(File.ReadAllText(FilePath)) ?? new AgentProfile();
            }
            catch { /* corrupt file: start again with an empty profile */ }
            return new AgentProfile();
        }

        public void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        }
    }

    /// <summary>Small modal dialog for editing the profile.</summary>
    internal sealed class AgentProfileForm : Form
    {
        readonly TextBox _role = new TextBox();
        readonly TextBox _work = new TextBox { Multiline = true, ScrollBars = ScrollBars.Vertical };
        readonly ComboBox _lang = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        static readonly string[] ApproachValues = { "Grasshopper", "Python", "C#" };
        static readonly string[] ApproachLabels =
        {
            "Grasshopper components first (Python or C# only when needed)",
            "Python scripts only",
            "C# scripts only",
        };
        readonly TextBox _notes = new TextBox { Multiline = true, ScrollBars = ScrollBars.Vertical };

        public AgentProfileForm(AgentProfile p)
        {
            Text = "Agent Bridge: about you";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            ClientSize = new Size(520, 470);

            int y = 12;
            Label Intro(string t, int h) { var l = new Label { Text = t, Left = 14, Top = y, Width = 492, Height = h }; Controls.Add(l); y += h + 4; return l; }
            void Field(string caption, Control c, int h)
            {
                Controls.Add(new Label { Text = caption, Left = 14, Top = y, Width = 492, Height = 18 });
                y += 20;
                c.Left = 14; c.Top = y; c.Width = 492; c.Height = h;
                Controls.Add(c);
                y += h + 10;
            }

            Intro("This is written into the context file your AI agent reads, so it knows who it is helping. "
                  + "Everything is optional and stays on this computer until you attach the file to an agent.", 36);

            Field("Who are you? (role, discipline, industry)", _role, 24);
            Field("What do you do on a typical day? What are you trying to get done with scripts?", _work, 90);
            _lang.Items.AddRange(ApproachLabels);
            Field("How should the agent build things?", _lang, 24);
            Field("Anything else the agent should know (standards, naming, units, things to avoid)", _notes, 90);

            var ok = new Button { Text = "Save", DialogResult = DialogResult.OK, Left = 340, Top = y, Width = 80 };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 426, Top = y, Width = 80 };
            Controls.Add(ok); Controls.Add(cancel);
            AcceptButton = ok; CancelButton = cancel;
            ClientSize = new Size(520, y + 40);

            _role.Text = p.Role ?? "";
            _work.Text = (p.DailyWork ?? "").Replace("\r\n", "\n").Replace("\n", "\r\n");
            _notes.Text = (p.Notes ?? "").Replace("\r\n", "\n").Replace("\n", "\r\n");
            int at = Array.IndexOf(ApproachValues, p.Language);
            _lang.SelectedIndex = at < 0 ? 0 : at;
        }

        public AgentProfile Result() => new AgentProfile
        {
            Role = _role.Text.Trim(),
            DailyWork = _work.Text.Trim(),
            Language = ApproachValues[Math.Max(0, _lang.SelectedIndex)],
            Notes = _notes.Text.Trim(),
        };
    }
}
