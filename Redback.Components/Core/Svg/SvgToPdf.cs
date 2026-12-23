using System;
using System.IO;
using SkiaSharp;
using Svg.Skia;

namespace Redback.Components.Core.SvgGen
{
    /// <summary>
    /// Converts an SVG file to a vector PDF next to it (replacing svglib + reportlab).
    /// The page takes the SVG's physical size: Svg.Skia lays out at 96 px/in, PDF uses 72 pt/in.
    /// </summary>
    public static class SvgToPdf
    {
        private const float PxToPt = 72f / 96f;

        /// <summary>Writes the PDF and returns its path (the SVG path with ".svg" replaced by ".pdf", as before).</summary>
        public static string Convert(string svgPath)
        {
            if (!File.Exists(svgPath)) throw new FileNotFoundException("SVG file not found", svgPath);
            string pdfPath = svgPath.Replace(".svg", ".pdf");
            if (pdfPath == svgPath) pdfPath = svgPath + ".pdf";

            using (var svg = new SKSvg())
            {
                SKPicture picture;
                try { picture = svg.Load(svgPath); }
                catch (System.Xml.XmlException)
                {
                    // Not well-formed (the SVG Generator's own output often isn't): recover like svglib/lxml did.
                    var cleaned = SvgRecover.Clean(File.ReadAllText(svgPath));
                    using (var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(cleaned)))
                        picture = svg.Load(ms);
                }
                if (picture == null) throw new InvalidDataException("Could not read the SVG: " + svgPath);
                var bounds = picture.CullRect;
                if (bounds.Width <= 0 || bounds.Height <= 0) throw new InvalidDataException("The SVG has no size: " + svgPath);

                // Page size from the root width/height (e.g. 420mm x 297mm) like svglib; the picture
                // bounds are rounded to whole pixels, so they are only the fallback.
                float pageW = bounds.Width * PxToPt, pageH = bounds.Height * PxToPt;
                string head = ReadHead(svgPath);
                if (TryRootLength(head, "width", out float w) && TryRootLength(head, "height", out float h)) { pageW = w; pageH = h; }

                using (var stream = new SKFileWStream(pdfPath))
                using (var doc = SKDocument.CreatePdf(stream))
                {
                    var canvas = doc.BeginPage(pageW, pageH);
                    canvas.Scale(PxToPt);
                    canvas.Translate(-bounds.Left, -bounds.Top);
                    canvas.DrawPicture(picture);
                    doc.EndPage();
                    doc.Close();
                }
            }
            return pdfPath;
        }

        private static string ReadHead(string path)
        {
            using (var r = new StreamReader(path))
            {
                var buf = new char[16384];
                int n = r.Read(buf, 0, buf.Length);
                return new string(buf, 0, n);
            }
        }

        /// <summary>A length attribute of the root &lt;svg&gt; element, in PDF points.</summary>
        private static bool TryRootLength(string text, string attr, out float points)
        {
            points = 0;
            var root = System.Text.RegularExpressions.Regex.Match(text, @"<svg\b[^>]*>", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!root.Success) return false;
            var m = System.Text.RegularExpressions.Regex.Match(root.Value, @"\s" + attr + @"\s*=\s*[""']\s*([0-9.eE+-]+)\s*(mm|cm|in|pt|pc|px)?\s*[""']");
            if (!m.Success || !float.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v)) return false;
            switch (m.Groups[2].Value)
            {
                case "mm": points = v * 72f / 25.4f; break;
                case "cm": points = v * 72f / 2.54f; break;
                case "in": points = v * 72f; break;
                case "pt": points = v; break;
                case "pc": points = v * 12f; break;
                default: points = v * PxToPt; break;
            }
            return points > 0;
        }
    }
}
