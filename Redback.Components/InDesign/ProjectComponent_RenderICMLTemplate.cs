using System;
using System.Collections.Generic;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using Redback.Components.Core.Icml;
using Redback.Components.Core.Jinja;
using Redback.Components.Grasshopper;

namespace Redback.Components.InDesign
{
    /// <summary>
    /// RenderICMLTemplate: renders the Jinja2 expressions in an ICML template once per JSON context.
    /// C# port of the original Python component (jinja2 + ElementTree).
    /// </summary>
    public class RenderIcmlTemplateComponent : RedbackGHBase
    {
        public RenderIcmlTemplateComponent() : base("RenderICMLTemplate", "RenderICMLTemplate",
            "Renders an InDesign ICML template with Jinja2 syntax ({{ key }}) once for each JSON context.", "5-InDesign") { }

        public override Guid ComponentGuid => new Guid("12b651dc-8a99-4edf-940a-d09409b5f176");
        public override GH_Exposure Exposure => GH_Exposure.primary;
        protected override System.Drawing.Bitmap Icon => LoadIcon("Icon-RenderICMLTemplate.png");

        private const string TemplateGuide =
            "<!-- This a guide to use this component, it takes ICML templates for InDesign and renders them using the Jinja2 template syntax -->\n" +
            "<!-- You can find a guide for templates here: https://jinja.palletsprojects.com/en/stable/templates/ -->\n" +
            "<!-- Either use a valid file path to an ICML template, or a ICML string. The component will be able to handle a multiline string. -->\n" +
            "<!-- Below is a simple \"Hello World\" template. You can use a fresh panel for the context input to get a demonstration value. -->\n" +
            "<Document DOMVersion=\"20.4\" Self=\"d\">\n" +
            "\t<Story Self=\"udf\" AppliedTOCStyle=\"n\" UserText=\"true\" IsEndnoteStory=\"false\" TrackChanges=\"false\" StoryTitle=\"helloworld\" AppliedNamedGrid=\"n\">\n" +
            "\t\t<StoryPreference OpticalMarginAlignment=\"false\" OpticalMarginSize=\"12\" FrameType=\"TextFrameType\" StoryOrientation=\"Horizontal\" StoryDirection=\"LeftToRightDirection\" />\n" +
            "\t\t<MetadataPacketPreference> <Properties> <Contents></Contents> </Properties> </MetadataPacketPreference>\n" +
            "\t\t<ParagraphStyleRange AppliedParagraphStyle=\"ParagraphStyle/$ID/NormalParagraphStyle\"> <CharacterStyleRange AppliedCharacterStyle=\"CharacterStyle/$ID/[No character style]\"> <Content>{{hello}} {{world}}</Content> </CharacterStyleRange> </ParagraphStyleRange>\n" +
            "\t</Story>\n" +
            "</Document>";

        private const string ContextGuide = "{\"hello\":\"a\", \"world\":\"b\"}";

        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            p.AddTextParameter("Template", "T", "ICML template: the file path of a template, or its text (one line per item is fine)", GH_ParamAccess.list);
            p.AddTextParameter("Context", "C", "JSON objects; the template is rendered once per item", GH_ParamAccess.list);
            p[0].Optional = true;
            p[1].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager p)
        {
            p.AddTextParameter("Render", "R", "Rendered ICML, one branch of lines per context", GH_ParamAccess.tree);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            InputSeeding.SeedPanel(this, 0, TemplateGuide, 340, 200, true);
            InputSeeding.SeedPanel(this, 1, ContextGuide, 150, 50, true);

            var template = new List<string>();
            var contexts = new List<string>();
            DA.GetDataList(0, template);
            DA.GetDataList(1, contexts);
            if (template.Count == 0 || contexts.Count == 0) return;

            try
            {
                var rendered = IcmlTemplateRenderer.Render(template, contexts);
                var tree = new GH_Structure<GH_String>();
                for (int i = 0; i < rendered.Count; i++)
                {
                    var path = new GH_Path(0, i);
                    tree.EnsurePath(path);
                    foreach (var line in rendered[i]) tree.Append(new GH_String(line), path);
                }
                DA.SetDataTree(0, tree);
            }
            catch (TemplateError e) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, e.Message); }
            catch (System.Xml.XmlException e) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Template is not valid XML: " + e.Message); }
            catch (Exception e) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, e.Message); }
        }
    }
}
