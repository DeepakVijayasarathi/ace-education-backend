using System.Security.Claims;
using iucs.ace.api.Auth;
using iucs.ace.application.Dto.Admission;
using iucs.ace.application.Services;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace iucs.ace.api.Controllers
{
    /// <summary>Staff side of admission paperwork: checklist, documents, admission numbers and ID cards.</summary>
    [ApiController]
    [Route("api/student-records")]
    [Authorize]
    public class StudentRecordsController : ControllerBase
    {
        private readonly IStudentRecordsService _records;

        public StudentRecordsController(IStudentRecordsService records)
        {
            _records = records;
        }

        [HttpGet("requirements")]
        [HasPermission(PermissionModule.Admission, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<DocumentRequirementDto>>> Requirements(CancellationToken cancellationToken) =>
            Ok(await _records.ListRequirementsAsync(cancellationToken));

        [HttpPost("requirements")]
        [HasPermission(PermissionModule.Admission, PermissionAction.Edit)]
        public async Task<ActionResult<DocumentRequirementDto>> AddRequirement(
            SaveDocumentRequirementRequest request, CancellationToken cancellationToken) =>
            Ok(await _records.SaveRequirementAsync(null, request, cancellationToken));

        [HttpPut("requirements/{id:guid}")]
        [HasPermission(PermissionModule.Admission, PermissionAction.Edit)]
        public async Task<ActionResult<DocumentRequirementDto>> UpdateRequirement(
            Guid id, SaveDocumentRequirementRequest request, CancellationToken cancellationToken) =>
            Ok(await _records.SaveRequirementAsync(id, request, cancellationToken));

        [HttpDelete("requirements/{id:guid}")]
        [HasPermission(PermissionModule.Admission, PermissionAction.Edit)]
        public async Task<IActionResult> DeleteRequirement(Guid id, CancellationToken cancellationToken)
        {
            await _records.DeleteRequirementAsync(id, cancellationToken);
            return NoContent();
        }

        [HttpGet("students")]
        [HasPermission(PermissionModule.Admission, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<StudentRecordSummaryDto>>> Students(CancellationToken cancellationToken) =>
            Ok(await _records.ListStudentsAsync(cancellationToken));

        [HttpGet("students/{childId:guid}")]
        [HasPermission(PermissionModule.Admission, PermissionAction.View)]
        public async Task<ActionResult<StudentRecordDto>> Student(Guid childId, CancellationToken cancellationToken) =>
            Ok(await _records.GetStudentAsync(childId, cancellationToken));

        [HttpPost("students/{childId:guid}/documents/{requirementId:guid}")]
        [HasPermission(PermissionModule.Admission, PermissionAction.Edit)]
        [RequestSizeLimit(StudentRecordsService.MaxFileBytes + 64 * 1024)]
        public async Task<ActionResult<StudentRecordDto>> Upload(
            Guid childId, Guid requirementId, IFormFile file, CancellationToken cancellationToken)
        {
            await using var stream = file.OpenReadStream();
            return Ok(await _records.UploadAsync(childId, requirementId, stream, file.FileName, byStaff: true, cancellationToken));
        }

        [HttpGet("documents/{id:guid}/download")]
        [HasPermission(PermissionModule.Admission, PermissionAction.View)]
        public async Task<IActionResult> Download(Guid id, CancellationToken cancellationToken)
        {
            var file = await _records.OpenDocumentAsync(id, cancellationToken);
            Response.Headers.CacheControl = "no-store";
            return File(file.Content, file.ContentType, file.FileName);
        }

        [HttpPost("documents/{id:guid}/review")]
        [HasPermission(PermissionModule.Admission, PermissionAction.Approve)]
        public async Task<ActionResult<StudentRecordDto>> Review(
            Guid id, ReviewStudentDocumentRequest request, CancellationToken cancellationToken) =>
            Ok(await _records.ReviewAsync(id, request, cancellationToken));

        [HttpPost("students/{childId:guid}/admission-number")]
        [HasPermission(PermissionModule.Admission, PermissionAction.Edit)]
        public async Task<ActionResult<object>> AssignNumber(Guid childId, CancellationToken cancellationToken) =>
            Ok(new { admissionNumber = await _records.AssignNumberAsync(childId, cancellationToken) });

        [HttpPost("admission-numbers/backfill")]
        [HasPermission(PermissionModule.Admission, PermissionAction.Edit)]
        public async Task<ActionResult<object>> Backfill(CancellationToken cancellationToken) =>
            Ok(new { assigned = await _records.BackfillNumbersAsync(cancellationToken) });

        [HttpGet("students/{childId:guid}/id-card")]
        [HasPermission(PermissionModule.Admission, PermissionAction.View)]
        public async Task<IActionResult> IdCard(Guid childId, CancellationToken cancellationToken)
        {
            var file = await _records.GenerateIdCardAsync(childId, cancellationToken);
            return File(file.Content, file.ContentType, file.FileName);
        }
    }

    /// <summary>A parent's own children only; the service checks ownership on every call.</summary>
    [ApiController]
    [Route("api/parent-portal/student-records")]
    [Authorize(Roles = nameof(UserRole.Student))]
    public class ParentStudentRecordsController : ControllerBase
    {
        private readonly IStudentRecordsService _records;

        public ParentStudentRecordsController(IStudentRecordsService records)
        {
            _records = records;
        }

        [HttpGet]
        public async Task<ActionResult<IReadOnlyList<StudentRecordDto>>> Mine(CancellationToken cancellationToken) =>
            Ok(await _records.ListForParentAsync(UserId(), cancellationToken));

        [HttpPost("{childId:guid}/documents/{requirementId:guid}")]
        [RequestSizeLimit(StudentRecordsService.MaxFileBytes + 64 * 1024)]
        public async Task<ActionResult<StudentRecordDto>> Upload(
            Guid childId, Guid requirementId, IFormFile file, CancellationToken cancellationToken)
        {
            await using var stream = file.OpenReadStream();
            return Ok(await _records.UploadForParentAsync(UserId(), childId, requirementId, stream, file.FileName, cancellationToken));
        }

        [HttpGet("documents/{id:guid}/download")]
        public async Task<IActionResult> Download(Guid id, CancellationToken cancellationToken)
        {
            var file = await _records.OpenDocumentForParentAsync(UserId(), id, cancellationToken);
            Response.Headers.CacheControl = "no-store";
            return File(file.Content, file.ContentType, file.FileName);
        }

        [HttpGet("{childId:guid}/id-card")]
        public async Task<IActionResult> IdCard(Guid childId, CancellationToken cancellationToken)
        {
            var file = await _records.GenerateIdCardForParentAsync(UserId(), childId, cancellationToken);
            return File(file.Content, file.ContentType, file.FileName);
        }

        private Guid UserId() => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    }
}
