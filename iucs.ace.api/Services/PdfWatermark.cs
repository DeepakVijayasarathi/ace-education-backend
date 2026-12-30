using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace iucs.ace.api.Services
{
    /// <summary>
    /// Writes the reader's name across every page, so a copy that gets passed around says whose
    /// it was. It discourages sharing; it cannot prevent a screenshot.
    /// </summary>
    public static class PdfWatermark
    {
        private const string Font = "Lato";

        static PdfWatermark() => GlobalFontSettings.FontResolver ??= new LatoResolver();

        /// <summary>The stamped PDF, or null when the file can't be opened for stamping.</summary>
        public static byte[]? Stamp(byte[] pdf, string text)
        {
            try
            {
                using var input = new MemoryStream(pdf);
                using var document = PdfReader.Open(input, PdfDocumentOpenMode.Modify);
                var font = new XFont(Font, 13);
                var brush = new XSolidBrush(XColor.FromArgb(48, 90, 90, 90));
                foreach (PdfPage page in document.Pages)
                {
                    using var gfx = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);
                    var width = page.Width.Point;
                    var height = page.Height.Point;
                    gfx.RotateAtTransform(-35, new XPoint(width / 2, height / 2));
                    var step = gfx.MeasureString(text, font).Width + 60;
                    var row = 0;
                    // Rows run past the edges because the whole grid is rotated.
                    for (var y = -height / 2; y < height * 1.5; y += 120, row++)
                        for (var x = -width / 2 - (row % 2) * step / 2; x < width * 1.5; x += step)
                            gfx.DrawString(text, font, brush, new XPoint(x, y));
                }
                using var output = new MemoryStream();
                document.Save(output);
                return output.ToArray();
            }
            catch (Exception ex) when (ex is PdfReaderException or InvalidOperationException or NotSupportedException or ArgumentException)
            {
                return null;
            }
        }

        /// <summary>Uses the Lato files QuestPDF ships, so no font has to be installed on the server.</summary>
        private sealed class LatoResolver : IFontResolver
        {
            public FontResolverInfo ResolveTypeface(string familyName, bool isBold, bool isItalic) => new(Font);

            public byte[] GetFont(string faceName) =>
                File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "LatoFont", "Lato-Regular.ttf"));
        }
    }
}
