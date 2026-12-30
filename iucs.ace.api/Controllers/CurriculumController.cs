using System.Security.Claims;
using iucs.ace.api.Auth;
using iucs.ace.application.Services;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace iucs.ace.api.Controllers
{
    /// <summary>Course levels, books and each child's results.</summary>
    [ApiController]
    [Route("api/curriculum")]
    [Authorize(Roles = $"{nameof(UserRole.Admin)},{nameof(UserRole.SubAdmin)},{nameof(UserRole.Teacher)}")]
    public class CurriculumController : ControllerBase
    {
        private readonly ICurriculumService _curriculum;

        public CurriculumController(ICurriculumService curriculum) => _curriculum = curriculum;

        private Guid? TeacherOnly() => User.IsInRole(nameof(UserRole.Teacher))
            ? Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!)
            : null;

        [HttpGet("courses")]
        public async Task<ActionResult<IReadOnlyList<CurriculumCourseDto>>> Courses(CancellationToken cancellationToken) =>
            Ok(await _curriculum.ListCoursesAsync(TeacherOnly(), cancellationToken));

        [HttpGet("courses/{courseId:guid}")]
        public async Task<ActionResult<CourseCurriculumDto>> Course(Guid courseId, CancellationToken cancellationToken) =>
            Ok(await _curriculum.GetCourseAsync(courseId, TeacherOnly(), cancellationToken));

        [HttpPost("courses/{courseId:guid}/levels")]
        [HasPermission(PermissionModule.CourseBatchManagement, PermissionAction.Edit)]
        public async Task<IActionResult> AddLevel(Guid courseId, SaveLevelRequest request, CancellationToken cancellationToken)
        {
            await _curriculum.SaveLevelAsync(courseId, null, request, cancellationToken);
            return NoContent();
        }

        [HttpPut("courses/{courseId:guid}/levels/{levelId:guid}")]
        [HasPermission(PermissionModule.CourseBatchManagement, PermissionAction.Edit)]
        public async Task<IActionResult> EditLevel(Guid courseId, Guid levelId, SaveLevelRequest request, CancellationToken cancellationToken)
        {
            await _curriculum.SaveLevelAsync(courseId, levelId, request, cancellationToken);
            return NoContent();
        }

        [HttpDelete("levels/{levelId:guid}")]
        [HasPermission(PermissionModule.CourseBatchManagement, PermissionAction.Edit)]
        public async Task<IActionResult> DeleteLevel(Guid levelId, CancellationToken cancellationToken)
        {
            await _curriculum.DeleteLevelAsync(levelId, cancellationToken);
            return NoContent();
        }

        [HttpPost("assessments")]
        public async Task<IActionResult> Assess(SaveAssessmentRequest request, CancellationToken cancellationToken)
        {
            await _curriculum.RecordAssessmentAsync(request, TeacherOnly(), cancellationToken);
            return NoContent();
        }
    }
}
