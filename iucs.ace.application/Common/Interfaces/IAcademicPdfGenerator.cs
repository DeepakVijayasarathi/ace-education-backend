using iucs.ace.application.Dto.Assessments;

namespace iucs.ace.application.Common.Interfaces
{
    /// <summary>Report card and certificate PDFs (QuestPDF, in the API layer — see AcademicPdfGenerator).</summary>
    public interface IAcademicPdfGenerator
    {
        byte[] ReportCard(ReportCardDto card);

        byte[] Certificate(CertificateDto certificate);
    }
}
