using iucs.ace.application.Dto.Communication;
using iucs.ace.domain.Entities.Communication;

namespace iucs.ace.application.Mappings
{
    public static class ProgressReportMappings
    {
        /// <summary>Caller must have loaded Child.StudentProfile.User (e.g. via Include) before mapping.</summary>
        public static ProgressReportDto ToDto(this ProgressReport report)
        {
            return new ProgressReportDto
            {
                Id = report.Id,
                ChildId = report.ChildId,
                ChildName = $"{report.Child.FirstName} {report.Child.LastName}".Trim(),
                StudentUserId = report.Child.StudentProfile.User.Id,
                ParentName = $"{report.Child.StudentProfile.User.FirstName} {report.Child.StudentProfile.User.LastName}".Trim(),
                ParentEmail = report.Child.StudentProfile.User.Email,
                PeriodYear = report.PeriodYear,
                PeriodMonth = report.PeriodMonth,
                Status = report.Status,
                Content = report.Content,
                SentAtUtc = report.SentAtUtc,
                UpdatedAtUtc = report.UpdatedAtUtc,
            };
        }
    }
}
