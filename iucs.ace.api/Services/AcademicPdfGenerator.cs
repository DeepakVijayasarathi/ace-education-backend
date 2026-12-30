using System.Globalization;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Dto.Assessments;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace iucs.ace.api.Services
{
    /// <summary>Report card and certificate layouts; the data comes from AssessmentService.</summary>
    public class AcademicPdfGenerator : IAcademicPdfGenerator
    {
        private const string Ink = "#1F2937";
        private const string Muted = "#6B7280";
        private const string Accent = "#14306f";
        private const string HeaderFill = "#EFE9FC";
        private const string LineColor = "#E5E7EB";
        private const string School = "ACE Education (I)";

        private readonly string _verifyUrl;

        static AcademicPdfGenerator()
        {
            // Same Community license InvoicePdfGenerator sets — see its note.
            QuestPDF.Settings.License = LicenseType.Community;
        }

        public AcademicPdfGenerator(IConfiguration configuration)
        {
            var site = configuration["Frontend:BaseUrl"]?.TrimEnd('/');
            _verifyUrl = $"{site}/verify-certificate";
        }

        public byte[] ReportCard(ReportCardDto card) => Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(36);
                page.DefaultTextStyle(x => x.FontSize(10).FontColor(Ink));

                page.Header().PaddingBottom(14).Column(c =>
                {
                    c.Item().Text($"{School} · Report card").FontSize(18).Bold().FontColor(Accent);
                    c.Item().PaddingTop(6).Text(card.ChildName).FontSize(14).Bold();
                    c.Item().Text($"{card.CourseName} · {card.BatchName}").FontColor(Muted);
                });

                page.Content().Column(col =>
                {
                    col.Item().Table(table =>
                    {
                        table.ColumnsDefinition(c =>
                        {
                            c.RelativeColumn(4);
                            c.RelativeColumn(2);
                            c.RelativeColumn(2);
                            c.RelativeColumn(1);
                            c.RelativeColumn(4);
                        });
                        table.Header(h =>
                        {
                            foreach (var title in new[] { "Exam", "Date", "Marks", "Grade", "Remarks" })
                                h.Cell().Background(HeaderFill).Padding(5).Text(title).Bold();
                        });
                        foreach (var row in card.Rows)
                        {
                            Cell(table).Text(row.Title);
                            Cell(table).Text(Date(row.ScheduledOn));
                            Cell(table).Text(row.Absent ? "Absent" : $"{Number(row.Marks ?? 0)} / {row.MaxMarks}");
                            Cell(table).Text(row.Grade);
                            Cell(table).Text(row.Remarks ?? "");
                        }
                    });

                    col.Item().PaddingTop(16).Text(
                        $"Total {Number(card.Total)} / {card.MaxTotal}   ·   {Number(card.Percent)}%   ·   Grade {card.Grade}")
                        .FontSize(12).Bold();
                    col.Item().PaddingTop(4).Text($"Rank {card.Rank} of {card.RankOutOf}");
                });

                page.Footer().AlignCenter().Text($"{School} · computer generated").FontSize(8).FontColor(Muted);
            });
        }).GeneratePdf();

        public byte[] Certificate(CertificateDto certificate) => Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4.Landscape());
                page.Margin(30);
                page.DefaultTextStyle(x => x.FontSize(12).FontColor(Ink));

                page.Content().Border(3).BorderColor(Accent).Padding(40).Column(c =>
                {
                    c.Spacing(14);
                    c.Item().AlignCenter().Text(School).FontSize(16).Bold().FontColor(Accent);
                    c.Item().AlignCenter().Text(certificate.Title).FontSize(30).Bold();
                    c.Item().AlignCenter().Text("This is to certify that").FontColor(Muted);
                    c.Item().AlignCenter().Text(certificate.ChildName).FontSize(26).Bold();
                    c.Item().AlignCenter().Text($"of the course {certificate.CourseName}");
                    c.Item().AlignCenter().Text($"Issued on {Date(certificate.IssuedOn)}").FontColor(Muted);
                    if (certificate.Revoked)
                        c.Item().AlignCenter().Text("REVOKED").FontSize(20).Bold().FontColor("#DC2626");
                    c.Item().PaddingTop(30).AlignCenter()
                        .Text($"Verify at {_verifyUrl}/{certificate.Code}  ·  Code {certificate.Code}").FontSize(9).FontColor(Muted);
                });
            });
        }).GeneratePdf();

        private static IContainer Cell(TableDescriptor table) =>
            table.Cell().BorderBottom(1).BorderColor(LineColor).PaddingVertical(4).PaddingHorizontal(5);

        private static string Date(DateOnly date) => date.ToString("dd MMM yyyy", CultureInfo.InvariantCulture);

        private static string Number(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);
    }
}
