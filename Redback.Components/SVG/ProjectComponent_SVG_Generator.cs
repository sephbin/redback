using System;
using System.Collections.Generic;
using System.Linq;
using Grasshopper.Kernel;
using Rhino.Geometry;
using Redback.Components.Core.SvgGen;
using Redback.Components.Grasshopper;

namespace Redback.Components.SVG
{
    /// <summary>
    /// SVG Generator: converts ArchiJSON FeatureCollections into SVG text. C# port of the original
    /// IronPython component; plane maths uses RhinoCommon exactly as the script did.
    /// </summary>
    public class SvgGeneratorComponent : RedbackGHBase
    {
        public SvgGeneratorComponent() : base("SVG Generator", "SVG",
            "Converts ArchiJSON FeatureCollections into an SVG document.", "3-SVG") { }

        public override Guid ComponentGuid => new Guid("67226ff0-bcf7-466c-b458-6932e114fb70");
        public override GH_Exposure Exposure => GH_Exposure.primary;
        protected override System.Drawing.Bitmap Icon => LoadIcon("Icon-SVGGenerator.png");

        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            p.AddTextParameter("JO", "JO", "ArchiJSON FeatureCollections", GH_ParamAccess.list);
            p.AddTextParameter("LA", "LA", "Layout JSON: {\"plane\": [origin, xAxis, yAxis], \"page\": [width, height], \"scale\": 1.0}", GH_ParamAccess.item);
            p.AddTextParameter("CSS", "CSS", "CSS lines for the SVG <style> block", GH_ParamAccess.list);
            for (int i = 0; i < 3; i++) p[i].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager p)
        {
            p.AddTextParameter("SVG", "SVG", "SVG document, one item per line", GH_ParamAccess.list);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            var archJson = new List<string>();
            string layoutJson = null;
            var css = new List<string>();
            DA.GetDataList(0, archJson);
            DA.GetData(1, ref layoutJson);
            DA.GetDataList(2, css);

            var log = new List<string>();
            try
            {
                var layout = ArchJsonSvg.Layout.Parse(layoutJson);
                var lp = layout.Plane;
                var plane = new Plane(new Point3d(lp[0][0], lp[0][1], lp[0][2]),
                                      new Vector3d(lp[1][0], lp[1][1], lp[1][2]),
                                      new Vector3d(lp[2][0], lp[2][1], lp[2][2]));

                double[] Remap(double x, double y, double z)
                {
                    plane.RemapToPlaneSpace(new Point3d(x, y, z), out var r);
                    return new[] { r.X, r.Y, r.Z };
                }

                double[] ImageAxes(double[] o, double[] xa, double[] ya)
                {
                    var img = new Plane(new Point3d(o[0], o[1], o[2]), new Vector3d(xa[0], xa[1], xa[2]), new Vector3d(ya[0], ya[1], ya[2]));
                    img.Transform(Transform.PlaneToPlane(plane, Plane.WorldXY));
                    return new[] { img.XAxis.X, img.YAxis.X, img.XAxis.Y, img.YAxis.Y };
                }

                var lines = ArchJsonSvg.Generate(archJson.Cast<object>().ToList(), layout, css, Remap, ImageAxes, log);
                DA.SetDataList(0, lines);
            }
            catch (Exception e)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, e.Message);
            }
            foreach (var entry in log.Where(l => l.Contains(":")).Distinct())
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, entry);
        }
    }
}
