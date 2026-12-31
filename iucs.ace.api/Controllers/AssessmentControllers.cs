using System.Security.Claims;
using iucs.ace.api.Auth;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Dto.Assessments;
using iucs.ace.application.Services;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace iucs.ace.api.Controllers
{
    internal static class AssessmentAccess
    {
        public const string Staff = $"{nameof(UserRole.Admin)},{nameof(UserRole.SubAdmin)},{nameof(UserRole.Teacher)}";
        public const string StaffOrParent = $"{Staff},{nameof(UserRole.Student)}";

        public static Guid Id(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);

        /// <summary>Set for a teacher, who is limited to their own batches.</summary>
        public static Guid? TeacherOnly(ClaimsPrincipal user) => user.IsInRole(nameof(UserRole.Teacher)) ? Id(user) : null;

        /// <summary>
        /// Teachers are scoped by batch instead of by permission, so these endpoints can't carry
        /// [HasPermission]; a Sub Admin still needs the Courses &amp; Batches grant.
        /// </summary>
        public static bool SubAdminLacks(ClaimsPrincipal user, PermissionAction action) =>
            user.IsInRole(nameof(UserRole.SubAdmin))
            && !user.HasClaim(JwtTokenService.PermissionClaimType, $"{PermissionModule.CourseBatchManagement}:{action}");
    }

    /// <summary>Exams, marks, grading, report cards and rank lists.</summary>
    [ApiController]
    [Route("api/assessments")]
    [Authorize(Roles = AssessmentAccess.Staff)]
    public class AssessmentsController : ControllerBase
    {
        private readonly IAssessmentService _assessments;

        public AssessmentsController(IAssessmentService assessments) => _assessments = assessments;

        private Guid? Teacher => AssessmentAccess.TeacherOnly(User);

        private bool Lacks(PermissionAction action) => AssessmentAccess.SubAdminLacks(User, action);

        [HttpGet("batches")]
        public async Task<ActionResult<List<AssessmentBatchDto>>> Batches(CancellationToken cancellationToken)
        {
            if (Lacks(PermissionAction.View)) return Forbid();
            return await _assessments.ListBatchesAsync(Teacher, cancellationToken);
        }

        [HttpGet("batches/{batchId:guid}/students")]
        public async Task<ActionResult<List<AssessmentStudentDto>>> Students(Guid batchId, CancellationToken cancellationToken)
        {
            if (Lacks(PermissionAction.View)) return Forbid();
            return await _assessments.ListStudentsAsync(batchId, Teacher, cancellationToken);
        }

        [HttpGet("grades")]
        public async Task<ActionResult<List<GradeBandDto>>> Grades(CancellationToken cancellationToken)
        {
            if (Lacks(PermissionAction.View)) return Forbid();
            return await _assessments.GetGradeBandsAsync(cancellationToken);
        }

        [HttpPut("grades")]
        [Authorize(Roles = $"{nameof(UserRole.Admin)},{nameof(UserRole.SubAdmin)}")]
        [HasPermission(PermissionModule.CourseBatchManagement, PermissionAction.Edit)]
        public async Task<IActionResult> SaveGrades(List<GradeBandDto> bands, CancellationToken cancellationToken)
        {
            await _assessments.SaveGradeBandsAsync(bands, cancellationToken);
            return NoContent();
        }

        [HttpGet("batches/{batchId:guid}/exams")]
        public async Task<ActionResult<List<ExamDto>>> Exams(Guid batchId, CancellationToken cancellationToken)
        {
            if (Lacks(PermissionAction.View)) return Forbid();
            return await _assessments.ListExamsAsync(batchId, Teacher, cancellationToken);
        }

        [HttpPost("exams")]
        public async Task<IActionResult> AddExam(SaveExamRequest request, CancellationToken cancellationToken)
        {
            if (Lacks(PermissionAction.Edit)) return Forbid();
            await _assessments.SaveExamAsync(null, request, Teacher, cancellationToken);
            return NoContent();
        }

        [HttpPut("exams/{examId:guid}")]
        public async Task<IActionResult> EditExam(Guid examId, SaveExamRequest request, CancellationToken cancellationToken)
        {
            if (Lacks(PermissionAction.Edit)) return Forbid();
            await _assessments.SaveExamAsync(examId, request, Teacher, cancellationToken);
            return NoContent();
        }

        [HttpDelete("exams/{examId:guid}")]
        public async Task<IActionResult> DeleteExam(Guid examId, CancellationToken cancellationToken)
        {
            if (Lacks(PermissionAction.Edit)) return Forbid();
            await _assessments.DeleteExamAsync(examId, Teacher, cancellationToken);
            return NoContent();
        }

        [HttpPost("exams/{examId:guid}/publish")]
        public async Task<IActionResult> Publish(Guid examId, [FromQuery] bool published, CancellationToken cancellationToken)
        {
            if (Lacks(PermissionAction.Edit)) return Forbid();
            await _assessments.SetPublishedAsync(examId, published, Teacher, cancellationToken);
            return NoContent();
        }

        [HttpGet("exams/{examId:guid}/marks")]
        public async Task<ActionResult<List<MarkRowDto>>> Marks(Guid examId, CancellationToken cancellationToken)
        {
            if (Lacks(PermissionAction.View)) return Forbid();
            return await _assessments.GetMarksAsync(examId, Teacher, cancellationToken);
        }

        [HttpPut("exams/{examId:guid}/marks")]
        public async Task<IActionResult> SaveMarks(Guid examId, List<SaveMarkRequest> marks, CancellationToken cancellationToken)
        {
            if (Lacks(PermissionAction.Edit)) return Forbid();
            await _assessments.SaveMarksAsync(examId, marks, Teacher, cancellationToken);
            return NoContent();
        }

        /// <summary>Staff only: parents get their own child's rank inside the report card.</summary>
        [HttpGet("batches/{batchId:guid}/ranks")]
        public async Task<ActionResult<List<RankRowDto>>> Ranks(Guid batchId, CancellationToken cancellationToken)
        {
            if (Lacks(PermissionAction.View)) return Forbid();
            return await _assessments.GetRankListAsync(batchId, Teacher, cancellationToken);
        }
    }

    /// <summary>
    /// One child's published results, for their parent or for staff. Separate from
    /// AssessmentsController because class and action role lists combine with AND.
    /// </summary>
    [ApiController]
    [Route("api/results/children/{childId:guid}")]
    [Authorize(Roles = AssessmentAccess.StaffOrParent)]
    public class ChildResultsController : ControllerBase
    {
        private readonly IAssessmentService _assessments;

        public ChildResultsController(IAssessmentService assessments) => _assessments = assessments;

        private Task<ChildResultsDto> ResultsAsync(Guid childId, CancellationToken cancellationToken) =>
            User.IsInRole(nameof(UserRole.Student))
                ? _assessments.GetChildResultsForParentAsync(childId, AssessmentAccess.Id(User), cancellationToken)
                : _assessments.GetChildResultsForStaffAsync(childId, AssessmentAccess.TeacherOnly(User), cancellationToken);

        [HttpGet]
        public async Task<ActionResult<ChildResultsDto>> Get(Guid childId, CancellationToken cancellationToken)
        {
            if (AssessmentAccess.SubAdminLacks(User, PermissionAction.View)) return Forbid();
            return await ResultsAsync(childId, cancellationToken);
        }

        [HttpGet("batches/{batchId:guid}/report-card.pdf")]
        public async Task<IActionResult> ReportCardPdf(
            Guid childId, Guid batchId, [FromServices] IAcademicPdfGenerator pdf, CancellationToken cancellationToken)
        {
            if (AssessmentAccess.SubAdminLacks(User, PermissionAction.View)) return Forbid();
            var card = (await ResultsAsync(childId, cancellationToken)).ReportCards.FirstOrDefault(c => c.BatchId == batchId);
            return card is null ? NotFound() : File(pdf.ReportCard(card), "application/pdf", "report-card.pdf");
        }
    }
}
