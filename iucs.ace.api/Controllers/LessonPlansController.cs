using iucs.ace.application.Dto.Assessments;
using iucs.ace.application.Services;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace iucs.ace.api.Controllers
{
    /// <summary>Teachers plan their own batches; Admin and coordinators read them.</summary>
    [ApiController]
    [Route("api/lesson-plans")]
    [Authorize(Roles = AssessmentAccess.Staff)]
    public class LessonPlansController : ControllerBase
    {
        private readonly ILessonPlanService _plans;

        public LessonPlansController(ILessonPlanService plans) => _plans = plans;

        [HttpGet("batches/{batchId:guid}")]
        public async Task<ActionResult<List<LessonPlanDto>>> List(Guid batchId, CancellationToken cancellationToken)
        {
            if (AssessmentAccess.SubAdminLacks(User, PermissionAction.View)) return Forbid();
            return await _plans.ListAsync(batchId, AssessmentAccess.TeacherOnly(User), cancellationToken);
        }

        [HttpGet("batches/{batchId:guid}/options")]
        public async Task<ActionResult<LessonOptionsDto>> Options(Guid batchId, CancellationToken cancellationToken)
        {
            if (AssessmentAccess.SubAdminLacks(User, PermissionAction.View)) return Forbid();
            return await _plans.GetOptionsAsync(batchId, AssessmentAccess.TeacherOnly(User), cancellationToken);
        }

        [HttpPost]
        [Authorize(Roles = nameof(UserRole.Teacher))]
        public async Task<IActionResult> Add(SaveLessonPlanRequest request, CancellationToken cancellationToken)
        {
            await _plans.SaveAsync(null, request, AssessmentAccess.Id(User), cancellationToken);
            return NoContent();
        }

        [HttpPut("{planId:guid}")]
        [Authorize(Roles = nameof(UserRole.Teacher))]
        public async Task<IActionResult> Edit(Guid planId, SaveLessonPlanRequest request, CancellationToken cancellationToken)
        {
            await _plans.SaveAsync(planId, request, AssessmentAccess.Id(User), cancellationToken);
            return NoContent();
        }

        [HttpDelete("{planId:guid}")]
        [Authorize(Roles = nameof(UserRole.Teacher))]
        public async Task<IActionResult> Delete(Guid planId, CancellationToken cancellationToken)
        {
            await _plans.DeleteAsync(planId, AssessmentAccess.Id(User), cancellationToken);
            return NoContent();
        }
    }
}
