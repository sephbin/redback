using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;

namespace Redback.Components.Grasshopper
{
    /// <summary>
    /// Fills a freshly connected, untouched Panel or Value List with guide content, as the original
    /// script components did. Changes are scheduled after the current solution instead of being
    /// made mid-solve.
    /// </summary>
    internal static class InputSeeding
    {
        public const string DefaultPanelText = "Double click to edit panel content…";

        private static readonly Dictionary<string, string> DefaultValueList = new Dictionary<string, string>
        {
            ["One"] = "1", ["Two"] = "2", ["Three"] = "2² - 1", ["Four"] = "Sqrt(16)",
        };

        public static void SeedPanel(GH_Component owner, int input, string text, float width, float height, bool wrap)
        {
            var doc = owner.OnPingDocument();
            if (doc == null) return;
            foreach (var src in owner.Params.Input[input].Sources)
            {
                if (!(src.Attributes?.GetTopLevel?.DocObject is GH_Panel panel) || panel.UserText != DefaultPanelText) continue;
                doc.ScheduleSolution(1, d =>
                {
                    if (panel.UserText != DefaultPanelText) return;
                    var b = panel.Attributes.Bounds;
                    panel.Attributes.Bounds = new RectangleF(b.X, b.Y, width, height);
                    panel.Attributes.ExpireLayout();
                    panel.UserText = text.Replace("\r\n", "\n").Replace("\n", "\r\n");
                    panel.Properties.Multiline = false;
                    panel.Properties.Wrap = wrap;
                    panel.ExpireSolution(false);
                });
            }
        }

        public static void SeedValueList(GH_Component owner, int input, IList<KeyValuePair<string, string>> items)
        {
            var doc = owner.OnPingDocument();
            if (doc == null) return;
            foreach (var src in owner.Params.Input[input].Sources)
            {
                if (!(src.Attributes?.GetTopLevel?.DocObject is GH_ValueList list) || !IsDefault(list)) continue;
                doc.ScheduleSolution(1, d =>
                {
                    if (!IsDefault(list)) return;
                    list.ListItems.Clear();
                    foreach (var kv in items) list.ListItems.Add(new GH_ValueListItem(kv.Key, "\"" + kv.Value + "\""));
                    list.ExpireSolution(false);
                });
            }
        }

        private static bool IsDefault(GH_ValueList list) =>
            list.ListItems.Count == DefaultValueList.Count &&
            list.ListItems.All(i => DefaultValueList.TryGetValue(i.Name, out var e) && e == i.Expression);
    }
}
