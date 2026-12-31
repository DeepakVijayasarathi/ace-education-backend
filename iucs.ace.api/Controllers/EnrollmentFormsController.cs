using System.Text;
using iucs.ace.api.Auth;
using iucs.ace.application.Dto.Enrollment;
using iucs.ace.application.Services;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace iucs.ace.api.Controllers
{
    [ApiController]
    [Route("api/enrollment-forms")]
    public class EnrollmentFormsController : ControllerBase
    {
        private readonly IEnrollmentService _enrollmentService;

        public EnrollmentFormsController(IEnrollmentService enrollmentService)
        {
            _enrollmentService = enrollmentService;
        }

        /// <summary>
        /// Public enrollment form submission — a prospective family with no account yet. There is
        /// nothing to authenticate against; admission reviews and approves it (see Review), which
        /// is what creates the student's own login.
        /// </summary>
        [HttpPost]
        [AllowAnonymous]
        public async Task<ActionResult<EnrollmentFormDto>> Submit(
            SubmitEnrollmentFormRequest request,
            CancellationToken cancellationToken)
        {
            return Ok(await _enrollmentService.SubmitAsync(request, cancellationToken));
        }

        // Gated on Admission, not UserManagement: enrollment submissions carry raw
        // family/child JSON, and UserManagement:View is also granted to Coordinator for
        // an unrelated reason (browsing users for scheduling) — that shared claim would
        // otherwise let Coordinator read/download every family's enrollment data too.
        [HttpGet]
        [HasPermission(PermissionModule.Admission, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<EnrollmentFormDto>>> List(
            [FromQuery] EnrollmentFormStatus? status,
            CancellationToken cancellationToken)
        {
            return Ok(await _enrollmentService.ListAsync(status, cancellationToken));
        }

        /// <summary>
        /// Approval creates the student's own login (if none exists yet) and the Child record,
        /// and unlocks the portal (EnrollmentFormCompleted). Optionally sends the new login +
        /// PIN over the reviewer's chosen channel.
        /// </summary>
        [HttpPost("{id:guid}/review")]
        [HasPermission(PermissionModule.Admission, PermissionAction.Approve)]
        public async Task<ActionResult<EnrollmentFormDto>> Review(
            Guid id,
            ReviewEnrollmentFormRequest request,
            CancellationToken cancellationToken)
        {
            return Ok(await _enrollmentService.ReviewAsync(id, request, cancellationToken));
        }

        /// <summary>Admin edits the submitted answers before approval.</summary>
        [HttpPut("{id:guid}")]
        [HasPermission(PermissionModule.Admission, PermissionAction.Edit)]
        public async Task<ActionResult<EnrollmentFormDto>> Update(
            Guid id,
            UpdateEnrollmentFormRequest request,
            CancellationToken cancellationToken)
        {
            return Ok(await _enrollmentService.UpdateFormDataAsync(id, request, cancellationToken));
        }

        /// <summary>Admin download of the submitted form as a JSON document.</summary>
        [HttpGet("{id:guid}/download")]
        [HasPermission(PermissionModule.Admission, PermissionAction.View)]
        public async Task<IActionResult> Download(Guid id, CancellationToken cancellationToken)
        {
            var form = await _enrollmentService.GetAsync(id, cancellationToken);
            return File(Encoding.UTF8.GetBytes(form.FormDataJson), "application/json", $"enrollment-{form.Id}.json");
        }
    }
}
