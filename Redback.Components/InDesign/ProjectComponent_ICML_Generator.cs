using System;
using System.Collections.Generic;
using Grasshopper.Kernel;
using Redback.Components.Core.Icml;
using Redback.Components.Core.PyCompat;
using Redback.Components.Grasshopper;

namespace Redback.Components.InDesign
{
    /// <summary>
    /// ICML Generator: builds an InDesign table snippet from JSON rows, YAML options and CSS-like
    /// styling rules. C# port of the original Python component (pyTableMaker + pyCSSParser + PyYAML).
    /// </summary>
    public class IcmlGeneratorComponent : RedbackGHBase
    {
        public IcmlGeneratorComponent() : base("ICML Generator", "ICML Generator",
            "Generates an InDesign ICML table from JSON table data, YAML options and CSS-style rules.", "5-InDesign") { }

        public override Guid ComponentGuid => new Guid("5639d060-7e8b-4e19-bfa8-63f4d3efb454");
        public override GH_Exposure Exposure => GH_Exposure.primary;
        protected override System.Drawing.Bitmap Icon => LoadIcon("Icon-ICMLGenerator.png");

        private const string OptionsGuide =
            "# This is a guide for setting options\n#  for the ICML generation component\n# Use a Value List to select pregenerated\n#  options\n" +
            "columnWidths:\n- 20\nvariables:\n  line-thick: 2\n  line-medium: 1\n  line-thin: 0.5";

        private const string CssDefault =
            "*{paragraphStyle:Table - Small; cellStyle:Inner;}border[xPos=0]{weight:0;}\nborder[yPos=0]{weight:0;}\nborder[xPosRev=-1]{weight:0;}\nborder[yPosRev=-1]{weight:0;}";

        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            p.AddTextParameter("DA", "DA", "Table data as JSON: a list of rows, each a list of cells (or {\"value\": [...], \"data\": {\"class\": [...]}})", GH_ParamAccess.item);
            p.AddTextParameter("Options", "OP", "YAML options (columnWidths, columnWidthsRev, rowHeights, headerCount, removeClass, variables)", GH_ParamAccess.list);
            p.AddTextParameter("CSS", "CS", "CSS-style rules, e.g. *{paragraphStyle:Body;} border[yPos=0]{weight:0;}", GH_ParamAccess.list);
            for (int i = 0; i < 3; i++) p[i].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager p)
        {
            p.AddTextParameter("Table", "TA", "ICML snippet", GH_ParamAccess.item);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            InputSeeding.SeedValueList(this, 1, new[] { new KeyValuePair<string, string>("Guide", OptionsGuide) });
            InputSeeding.SeedPanel(this, 1, OptionsGuide, 340, 200, false);
            InputSeeding.SeedValueList(this, 2, new[] { new KeyValuePair<string, string>("Default", CssDefault) });
            InputSeeding.SeedPanel(this, 2, CssDefault, 340, 200, false);

            string data = null;
            var options = new List<string>();
            var css = new List<string>();
            if (!DA.GetData(0, ref data)) return;
            DA.GetDataList(1, options);
            DA.GetDataList(2, css);

            object table;
            try { table = PyText.ParseJson(data); }
            catch (Exception e)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "DA is not valid JSON: " + e.Message);
                return;
            }

            var opts = new Dictionary<string, object>();
            List<IcmlRule> rules = null;
            if (options.Count > 0)
            {
                object loaded;
                try { loaded = PyYaml.SafeLoad(string.Join("\n", options)); }
                catch (Exception e)
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Options are not valid YAML: " + e.Message);
                    return;
                }
                if (loaded is Dictionary<string, object> d) opts = d;
            }
            if (opts.TryGetValue("css", out var yamlCss))
            {
                // CSS written inside the YAML options (a string or a list of rule strings)
                opts.Remove("css");
                if (yamlCss is string cs) rules = IcmlCss.Parse(cs);
                else if (yamlCss is List<object> cl) rules = IcmlCss.Parse(string.Concat(cl));
            }
            if (css.Count > 0) rules = IcmlCss.Parse(string.Concat(css));

            try
            {
                DA.SetData(0, IcmlTable.Generate(table, opts, rules));
            }
            catch (Exception e)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Could not build the table: " + e.Message);
            }
        }
    }
}
