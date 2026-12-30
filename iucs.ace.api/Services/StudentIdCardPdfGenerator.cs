using System.Reflection;
using iucs.ace.application.Common.Interfaces;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace iucs.ace.api.Services
{
    /// <summary>A bank-card sized (85.6 x 54 mm) student ID card.</summary>
    public class StudentIdCardPdfGenerator : IStudentIdCardGenerator
    {
        private const string Blue = "#0B2A6F";
        private const string Sky = "#1EC0F3";
        private const string Cream = "#FEFBE3";

        private static readonly byte[] LogoBytes = LoadLogo();

        static StudentIdCardPdfGenerator()
        {
            QuestPDF.Settings.License = LicenseType.Community;
        }

        private static byte[] LoadLogo()
        {
            using var stream = Assembly.GetExecutingAssembly()
                .GetManifestResourceStream("iucs.ace.api.Assets.invoice-logo.png")
                ?? throw new InvalidOperationException("Embedded logo resource not found.");
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }

        public byte[] Generate(StudentIdCardData data)
        {
            return Document.Create(container =>
            {
                container.Page(page =>
                {
                    page.Size(85.6f, 54f, Unit.Millimetre);
                    page.Margin(7);
                    page.PageColor(Cream);
                    page.DefaultTextStyle(x => x.FontSize(7).FontColor(Blue));

                    page.Content().ScaleToFit().Column(col =>
                    {
                        col.Item().Row(row =>
                        {
                            row.ConstantItem(34).Height(34).Image(LogoBytes).FitArea();
                            row.RelativeItem().PaddingLeft(6).AlignMiddle().Column(c =>
                            {
                                c.Item().Text("ACE Education (I)").FontSize(12).Bold();
                                c.Item().Text("STUDENT ID CARD").FontSize(7).LetterSpacing(0.1f);
                            });
                        });
                        col.Item().PaddingVertical(5).LineHorizontal(1.5f).LineColor(Sky);
                        col.Item().Row(row =>
                        {
                            if (data.Photo is not null)
                            {
                                row.ConstantItem(48).Height(60).Image(data.Photo).FitArea();
                                row.ConstantItem(8);
                            }

                            row.RelativeItem().Column(c =>
                            {
                                c.Spacing(2);
                                c.Item().Text(data.StudentName).FontSize(11).Bold().ClampLines(2);
                                c.Item().Text($"Admission No: {data.AdmissionNumber}").FontSize(8).Bold();
                                if (data.DateOfBirth is { } dob)
                                {
                                    c.Item().Text($"Date of birth: {dob:dd MMM yyyy}");
                                }

                                c.Item().Text($"Parent: {data.ParentName}").ClampLines(1);
                                if (!string.IsNullOrWhiteSpace(data.ParentPhone))
                                {
                                    c.Item().Text($"Phone: {data.ParentPhone}");
                                }
                            });
                        });
                    });
                });
            }).GeneratePdf();
        }
    }
}
