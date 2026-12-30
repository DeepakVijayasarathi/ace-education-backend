using iucs.ace.api.Services;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Xunit;

namespace iucs.ace.tests
{
    public class PdfWatermarkTests
    {
        [Fact]
        public void Stamps_every_page_and_refuses_what_is_not_a_pdf()
        {
            using var source = new PdfDocument();
            source.AddPage();
            source.AddPage();
            using var buffer = new MemoryStream();
            source.Save(buffer);
            var original = buffer.ToArray();

            var stamped = PdfWatermark.Stamp(original, "Asha Rao · asha@example.com");

            Assert.NotNull(stamped);
            Assert.True(stamped.Length > original.Length);
            using var reopened = PdfReader.Open(new MemoryStream(stamped), PdfDocumentOpenMode.Import);
            Assert.Equal(2, reopened.PageCount);
            Assert.Null(PdfWatermark.Stamp([1, 2, 3], "x"));
        }
    }
}
