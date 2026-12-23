using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace Redback.Components.AgentBridge
{
    /// <summary>
    /// A small always-on-top notice in the corner of the screen. It never takes focus away from whatever the user is
    /// typing in (they are usually in a browser chat when it appears), and it stays until they act or it times out.
    /// </summary>
    internal sealed class AgentToast : Form
    {
        static AgentToast _current;

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x08000000 /*WS_EX_NOACTIVATE*/ | 0x00000080 /*WS_EX_TOOLWINDOW: no taskbar button*/;
                return cp;
            }
        }

        AgentToast(string title, string banner, string detail, Color accent, params KeyValuePair<string, Action>[] buttons)
        {
            Text = "Redback Agent Bridge prompt";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            ShowInTaskbar = false;
            BackColor = Color.White;
            Padding = new Padding(14, 10, 12, 10);
            Font = new Font("Segoe UI", 9f);

            var stripe = new Panel { Dock = DockStyle.Left, Width = 6, BackColor = accent };
            var body = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, Padding = new Padding(10, 0, 0, 0) };
            const int textWidth = 340;
            body.Controls.Add(new Label { Text = title, Font = new Font(Font, FontStyle.Bold), AutoSize = true, MaximumSize = new Size(textWidth, 0), Margin = new Padding(0, 0, 0, 4) });
            if (!string.IsNullOrEmpty(banner))
                body.Controls.Add(new Label { Text = banner, ForeColor = accent, AutoSize = true, MaximumSize = new Size(textWidth, 0), Margin = new Padding(0, 0, 0, 4) });
            if (!string.IsNullOrEmpty(detail))
                body.Controls.Add(new Label { Text = detail, AutoSize = true, MaximumSize = new Size(textWidth, 0), Margin = new Padding(0, 0, 0, 8) });

            if (buttons.Length > 0)
            {
                var row = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, Margin = new Padding(0) };
                foreach (var b in buttons)
                {
                    var action = b.Value;
                    var btn = new Button { Text = b.Key, AutoSize = true, Padding = new Padding(8, 2, 8, 2), Margin = new Padding(0, 0, 8, 0) };
                    btn.Click += (s, e) => { Close(); try { action?.Invoke(); } catch (Exception ex) { MessageBox.Show(ex.Message, "Redback Agent Bridge"); } };
                    row.Controls.Add(btn);
                }
                body.Controls.Add(row);
            }

            Controls.Add(body);
            Controls.Add(stripe);
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Paint += (s, e) => e.Graphics.DrawRectangle(Pens.Gray, 0, 0, Width - 1, Height - 1);
        }

        void Place()
        {
            var area = Screen.FromPoint(Cursor.Position).WorkingArea;
            PerformLayout();
            Location = new Point(area.Right - Width - 16, area.Bottom - Height - 16);
        }

        static void Present(AgentToast t, int autoCloseMs)
        {
            try { _current?.Close(); } catch { }
            _current = t;
            t.FormClosed += (s, e) => { if (_current == t) _current = null; };
            var timer = new Timer { Interval = autoCloseMs };
            timer.Tick += (s, e) => { timer.Stop(); timer.Dispose(); if (!t.IsDisposed) t.Close(); };
            t.Shown += (s, e) => timer.Start();
            t.Place();
            t.Show();
            t.Place();   // after Show, when the real size is known
        }

        /// <summary>Asks whether to run something that was just copied. Stays up to 10 minutes.</summary>
        public static void ShowRunPrompt(string title, string banner, string detail, Color accent, Action run, Action review, Action ignore)
        {
            Present(new AgentToast(title, banner, detail, accent,
                new KeyValuePair<string, Action>("Run", run),
                new KeyValuePair<string, Action>("Review code", review),
                new KeyValuePair<string, Action>("Ignore", ignore)), 10 * 60 * 1000);
        }

        /// <summary>A short notice with no buttons that closes itself.</summary>
        public static void ShowInfo(string title, string detail, Color accent, int ms = 5000)
        {
            Present(new AgentToast(title, null, detail, accent), ms);
        }

        public static void CloseCurrent()
        {
            try { _current?.Close(); } catch { }
        }
    }
}
