using System;
using Grasshopper.Kernel;
using Redback.Components.Core.Excel;
using Redback.Components.Grasshopper;

namespace Redback.Components.Excel
{
    /// <summary>
    /// Import Excel: reads every sheet of an .xlsx file as JSON rows. C# port of the original
    /// Python component (openpyxl, with pywin32 as the fallback for locked files).
    /// </summary>
    public class ImportExcelComponent : RedbackGHBase
    {
        public ImportExcelComponent() : base("Import Excel", "Import Excel",
            "Reads every sheet of an Excel workbook (.xlsx) as a JSON list of rows, using the cached values of formulas.", "5-Excel") { }

        public override Guid ComponentGuid => new Guid("53e5d1bd-9a2d-4fb9-b99d-52e9438a51dc");
        public override GH_Exposure Exposure => GH_Exposure.primary;
        protected override System.Drawing.Bitmap Icon => LoadIcon("Icon-ImportExcel.png");

        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            p.AddTextParameter("File Path", "FP", "Path of the .xlsx / .xlsm workbook", GH_ParamAccess.item);
            p[0].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager p)
        {
            p.AddTextParameter("Sheets", "S", "Sheet names", GH_ParamAccess.list);
            p.AddTextParameter("Data", "D", "One JSON list of rows per sheet", GH_ParamAccess.list);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            string path = null;
            if (!DA.GetData(0, ref path) || string.IsNullOrWhiteSpace(path)) return;
            try
            {
                var result = XlsxImport.Read(path);
                DA.SetDataList(0, result.Sheets);
                DA.SetDataList(1, result.Data);
            }
            catch (Exception e)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, e.Message);
            }
        }
    }
}
