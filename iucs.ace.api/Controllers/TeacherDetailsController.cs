using iucs.ace.api.Auth;
using iucs.ace.application.Dto.Users;
using iucs.ace.application.Services;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace iucs.ace.api.Controllers
{
    /// <summary>Teacher boxes on Teacher Availability. Personal details and Aadhaar are for the Admin role only.</summary>
    [ApiController]
    [Route("api/teacher-details")]
    [Authorize]
    public class TeacherDetailsController : ControllerBase
    {
        private readonly ITeacherDetailsService _details;

        public TeacherDetailsController(ITeacherDetailsService details)
        {
            _details = details;
        }

        [HttpGet]
        [Authorize(Roles = SecurityRules.OfficeRoles)]
        [HasPermission(PermissionModule.SessionCalendarManagement, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<TeacherDetailSummaryDto>>> List(CancellationToken cancellationToken) =>
            Ok(await _details.ListAsync(cancellationToken));

        [HttpGet("{id:guid}")]
        [Authorize(Roles = nameof(UserRole.Admin))]
        public async Task<ActionResult<TeacherPersonalDetailDto>> Personal(Guid id, CancellationToken cancellationToken)
        {
            Response.Headers.CacheControl = "no-store";
            return Ok(await _details.GetPersonalAsync(id, cancellationToken));
        }

        [HttpGet("{id:guid}/aadhaar-card")]
        [Authorize(Roles = nameof(UserRole.Admin))]
        public async Task<IActionResult> AadhaarCard(Guid id, CancellationToken cancellationToken)
        {
            var file = await _details.OpenAadhaarCardAsync(id, cancellationToken);
            Response.Headers.CacheControl = "no-store";
            return File(file.Content, file.ContentType, file.FileName);
        }

        [HttpPut("{id:guid}")]
        [Authorize(Roles = nameof(UserRole.Admin))]
        public async Task<IActionResult> Update(Guid id, UpdateTeacherDetailRequest request, CancellationToken cancellationToken)
        {
            await _details.UpdateAsync(id, request, cancellationToken);
            return NoContent();
        }

        [HttpDelete("{id:guid}")]
        [Authorize(Roles = nameof(UserRole.Admin))]
        public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
        {
            await _details.DeleteAsync(id, cancellationToken);
            return NoContent();
        }

        [HttpGet("form-link")]
        [Authorize(Roles = nameof(UserRole.Admin))]
        public async Task<ActionResult<object>> FormLink(CancellationToken cancellationToken) =>
            Ok(new { token = await _details.GetFormTokenAsync(cancellationToken) });

        [HttpPost("form-link")]
        [Authorize(Roles = nameof(UserRole.Admin))]
        public async Task<ActionResult<object>> NewFormLink(CancellationToken cancellationToken) =>
            Ok(new { token = await _details.ReplaceFormTokenAsync(cancellationToken) });

        /// <summary>Lets the public form say straight away that a link is old (404).</summary>
        [HttpGet("form/{token}")]
        [AllowAnonymous]
        [EnableRateLimiting("teacher-form")]
        public async Task<IActionResult> CheckForm(string token, CancellationToken cancellationToken)
        {
            await _details.EnsureFormTokenAsync(token, cancellationToken);
            return NoContent();
        }

        [HttpPost("form/{token}")]
        [AllowAnonymous]
        [EnableRateLimiting("teacher-form")]
        [RequestSizeLimit(StudentRecordsService.MaxFileBytes + 64 * 1024)]
        public async Task<IActionResult> Submit(
            string token, [FromForm] SubmitTeacherDetailRequest request, IFormFile aadhaarCard, CancellationToken cancellationToken)
        {
            await using var stream = aadhaarCard.OpenReadStream();
            await _details.SubmitAsync(token, request, stream, aadhaarCard.FileName, cancellationToken);
            return NoContent();
        }
    }
}
