using System;
using Grasshopper.Kernel;
using Redback.Components.Core.SvgGen;
using Redback.Components.Grasshopper;

namespace Redback.Components.SVG
{
    /// <summary>
    /// Convert SVG to PDF: writes a vector PDF next to a saved SVG file. C# port of the original
    /// Python component (svglib + reportlab), now using Svg.Skia / SkiaSharp.
    /// </summary>
    public class ConvertSvgToPdfComponent : RedbackGHBase
    {
        public ConvertSvgToPdfComponent() : base("Convert SVG to PDF", "SVGtoPDF",
            "Converts a saved SVG file to a vector PDF alongside it.", "3-SVG") { }

        public override Guid ComponentGuid => new Guid("681d5052-871e-450a-92d6-41165c69b0d3");
        public override GH_Exposure Exposure => GH_Exposure.secondary;
        protected override System.Drawing.Bitmap Icon => LoadIcon("Icon-SVGtoPDF.png");

        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            p.AddTextParameter("SVG", "SVG", "Path of the saved .svg file", GH_ParamAccess.item);
            p[0].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager p)
        {
            p.AddTextParameter("FP", "FP", "Path of the written .pdf file", GH_ParamAccess.item);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            string path = null;
            if (!DA.GetData(0, ref path) || string.IsNullOrWhiteSpace(path)) return;
            try { DA.SetData(0, SvgToPdf.Convert(path)); }
            catch (Exception e) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, e.Message); }
        }
    }
}
