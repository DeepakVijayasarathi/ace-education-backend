using iucs.ace.application.Dto.Admission;

namespace iucs.ace.application.Common.Interfaces
{
    /// <summary>Renders the month-end demo report as a PDF (QuestPDF, in the API layer — see DemoReportPdfGenerator).</summary>
    public interface IDemoReportPdfGenerator
    {
        byte[] Generate(DemoMonthlyReportDto report);
    }
}
