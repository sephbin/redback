using System;
using System.Collections.Generic;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using Redback.Components.Core.PyCompat;
using Redback.Components.Grasshopper;

namespace Redback.Components.DataList
{
    /// <summary>
    /// Inverse of List2Tree (port of the original GhPython script): rebuilds the tree's paths as
    /// nested lists ({0;1} = second sub-list of the first list), then emits one JSON array per
    /// element at depth B (B = 0 gives the whole tree as a single JSON array).
    /// </summary>
    public class Tree2ListComponent : RedbackGHBase
    {
        public Tree2ListComponent() : base("Tree2List", "Tree2List",
            "Converts a data tree into nested JSON arrays (branch paths become nesting), split at the given depth", "2-Data - List") { }

        public override Guid ComponentGuid => new Guid("85852905-7564-4610-9f9c-76fc94a5ad7a");
        public override GH_Exposure Exposure => GH_Exposure.primary;
        protected override System.Drawing.Bitmap Icon => LoadIcon("Icon-TreeToList.png");

        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            p.AddGenericParameter("Tree", "T", "Data tree to convert. Text items that are JSON are embedded as JSON.", GH_ParamAccess.tree);
            p[0].Optional = true;
            p.AddIntegerParameter("Branch Level", "B", "Nesting depth to split at: 0 = the whole tree as one JSON array, 1 = one array per item of that, and so on", GH_ParamAccess.item, 0);
            p[1].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager p)
        {
            p.AddTextParameter("List", "L", "JSON arrays, one per element at the branch level", GH_ParamAccess.list);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            DA.GetDataTree(0, out GH_Structure<IGH_Goo> inTree);
            int b = 0;
            DA.GetData(1, ref b);
            b = Math.Max(0, b);

            var results = new List<string>();
            if (inTree == null || inTree.PathCount == 0) { DA.SetDataList(0, results); return; }

            // 1. Paths -> nested lists (null marks a hole).
            var root = new List<object>();
            foreach (var path in inTree.Paths)
            {
                var branch = new List<object>();
                foreach (var item in inTree.get_Branch(path))
                    branch.Add(Convert(item as IGH_Goo));
                Place(root, path.Indices, branch);
            }

            // 2. Split at depth B.
            Split(root, b, 0, results);
            DA.SetDataList(0, results);
        }

        /// <summary>Same placement as the original: a slot that is already taken gets the new branch inserted before it.</summary>
        private static void Place(List<object> current, int[] indices, List<object> branch)
        {
            for (int level = 0; level < indices.Length; level++)
            {
                int target = indices[level];
                while (current.Count <= target) current.Add(null);

                if (level == indices.Length - 1)
                {
                    if (current[target] != null) current.Insert(target, branch);
                    else current[target] = branch;
                    return;
                }

                if (current[target] is List<object> next) { current = next; continue; }
                next = new List<object>();
                if (current[target] == null) current[target] = next;
                else current.Insert(target, next); // a plain item is in the way: keep it, nest beside it
                current = next;
            }
        }

        private static void Split(object node, int target, int level, List<string> output)
        {
            if (level == target || !(node is List<object> list))
            {
                // Reached the level (or a plain item above it, which the original choked on).
                if (level == target || node != null) output.Add(PyText.JsonDumps(node, ensureAscii: false));
                return;
            }
            foreach (var child in list)
                if (child != null) Split(child, target, level + 1, output);
        }

        /// <summary>Text is parsed as JSON when it can be (so JSON objects/arrays nest), otherwise kept as a string.</summary>
        private static object Convert(IGH_Goo goo)
        {
            switch (goo)
            {
                case null: return null;
                case GH_String gs: return ParseOrText(gs.Value);
                case GH_Integer gi: return (long)gi.Value;
                case GH_Number gn: return gn.Value;
                case GH_Boolean gb: return gb.Value;
            }
            if (goo.CastTo<string>(out string s) && s != null) return ParseOrText(s);
            return goo.ToString();
        }

        private static object ParseOrText(string s)
        {
            if (s == null) return null;
            try { return PyText.ParseJson(s); }
            catch (System.Text.Json.JsonException) { return s; }
        }
    }
}
