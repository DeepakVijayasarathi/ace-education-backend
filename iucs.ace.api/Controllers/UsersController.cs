using iucs.ace.api.Auth;
using iucs.ace.application.Dto.Common;
using iucs.ace.application.Dto.Enrollment;
using iucs.ace.application.Dto.Users;
using iucs.ace.application.Services;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.api.Controllers
{
    [ApiController]
    [Route("api/users")]
    public class UsersController : ControllerBase
    {
        private readonly IUserService _userService;
        private readonly IRoleService _roleService;
        private readonly IEnrollmentService _enrollmentService;

        public UsersController(IUserService userService, IRoleService roleService, IEnrollmentService enrollmentService)
        {
            _userService = userService;
            _roleService = roleService;
            _enrollmentService = enrollmentService;
        }

        [HttpGet]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.View)]
        public async Task<ActionResult<PagedResult<UserDto>>> List(
            [FromQuery] UserRole? role,
            [FromQuery] string? search,
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = 20,
            CancellationToken cancellationToken = default)
        {
            return Ok(await _userService.ListAsync(role, search, page, pageSize, cancellationToken));
        }

        /// <summary>
        /// Teacher options (name/department only, nothing sensitive) for assignment dropdowns.
        /// [Authorize]-only, not UserManagement-gated -- Batches, Calendar, Availability and
        /// Demo Scheduling all populate a teacher picker from this and only need
        /// CourseBatchManagement/SessionCalendarManagement/Admission respectively, not
        /// UserManagement. Confirmed live: a role granted only those modules got a 403 here
        /// on pages that have nothing to do with user management.
        /// </summary>
        [HttpGet("teachers")]
        [Authorize(Roles = iucs.ace.api.Auth.SecurityRules.OfficeRoles + ",Teacher")]
        public async Task<ActionResult<IReadOnlyList<TeacherOptionDto>>> ListTeachers(CancellationToken cancellationToken)
        {
            return Ok(await _userService.ListTeachersAsync(cancellationToken));
        }

        /// <summary>Students directory: enrolled children with their parent and course, for the Users → Students tab.</summary>
        [HttpGet("students")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<StudentDto>>> ListStudents(CancellationToken cancellationToken)
        {
            return Ok(await _enrollmentService.ListAllStudentsAsync(cancellationToken));
        }

        /// <summary>Relationship Manager's special enrolment notes on a child's profile.</summary>
        [HttpPut("students/{childId:guid}/notes")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.Edit)]
        public async Task<IActionResult> UpdateStudentNotes(
            Guid childId,
            UpdateChildNotesRequest request,
            CancellationToken cancellationToken)
        {
            await _enrollmentService.UpdateChildNotesAsync(childId, request.Notes, cancellationToken);
            return NoContent();
        }

        /// <summary>Removes a mistaken/test child record. Refused if it still has an unpaid invoice;
        /// refused for an active batch enrolment too unless withdrawFromBatches withdraws it first.</summary>
        [HttpDelete("students/{childId:guid}")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.Delete)]
        public async Task<IActionResult> RemoveStudent(
            Guid childId,
            [FromQuery] bool withdrawFromBatches,
            CancellationToken cancellationToken)
        {
            await _enrollmentService.RemoveChildAsync(childId, withdrawFromBatches, cancellationToken);
            return NoContent();
        }

        /// <summary>
        /// Everything a hard delete of this Student would permanently remove (enrollments,
        /// invoices/payments/refunds, attendance, engagement, progress reports, awards, fee
        /// suspensions) — read-only, powers the "are you sure" confirmation popup before
        /// <see cref="HardDeleteStudent"/> actually runs. Unlike <see cref="RemoveStudent"/> above,
        /// this ignores the unpaid-invoice/active-enrolment guards entirely — it's a different,
        /// deliberately more permissive action.
        /// </summary>
        [HttpGet("students/{childId:guid}/hard-delete-preview")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.Delete)]
        public async Task<ActionResult<application.Dto.Users.DataDeletionPreviewDto>> PreviewHardDeleteStudent(
            Guid childId,
            [FromServices] IUserDeletionService deletionService,
            CancellationToken cancellationToken)
        {
            return Ok(await deletionService.PreviewStudentDeletionAsync(childId, cancellationToken));
        }

        /// <summary>
        /// Permanently deletes this Student and every row that's actually theirs — see
        /// <see cref="IUserDeletionService.DeleteStudentAsync"/>. Every removed row is snapshotted
        /// to DataDeletionLog first (deleted-by/deleted-at + a full JSON copy), so the data still
        /// exists there for future reference even though it's gone from its live table. Frontend
        /// must call <see cref="PreviewHardDeleteStudent"/> first and get explicit confirmation —
        /// there is no undo once this returns.
        /// </summary>
        [HttpDelete("students/{childId:guid}/hard-delete")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.Delete)]
        public async Task<IActionResult> HardDeleteStudent(
            Guid childId,
            [FromServices] IUserDeletionService deletionService,
            CancellationToken cancellationToken)
        {
            var deletedByUserId = Guid.Parse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);
            await deletionService.DeleteStudentAsync(childId, deletedByUserId, cancellationToken);
            return NoContent();
        }

        /// <summary>The signed-in user's own account (any role) — for the Profile screen.</summary>
        [HttpGet("me")]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<ActionResult<UserDto>> Me(CancellationToken cancellationToken)
        {
            var userId = Guid.Parse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);
            return Ok(await _userService.GetAsync(userId, cancellationToken));
        }

        /// <summary>Self-service update of the signed-in user's own name, phone and timezone. Email and
        /// department in the body are ignored: a demo belongs to whoever has its email, so a parent
        /// free to choose their own could open another family's demo.</summary>
        [HttpPut("me")]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<ActionResult<UserDto>> UpdateMe(UpdateUserRequest request, CancellationToken cancellationToken)
        {
            var userId = Guid.Parse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);
            request.Email = null;
            request.DepartmentId = null;
            return Ok(await _userService.UpdateAsync(userId, request, userId, cancellationToken));
        }

        [HttpGet("{id:guid}")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.View)]
        public async Task<ActionResult<UserDto>> Get(Guid id, CancellationToken cancellationToken)
        {
            return Ok(await _userService.GetAsync(id, cancellationToken));
        }

        [HttpPost]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.Create)]
        public async Task<ActionResult<UserDto>> Create(CreateUserRequest request, CancellationToken cancellationToken)
        {
            var user = await _userService.CreateAsync(request, CurrentUserId(), cancellationToken);
            return CreatedAtAction(nameof(Get), new { id = user.Id }, user);
        }

        [HttpPut("{id:guid}")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.Edit)]
        public async Task<ActionResult<UserDto>> Update(Guid id, UpdateUserRequest request, CancellationToken cancellationToken)
        {
            return Ok(await _userService.UpdateAsync(id, request, CurrentUserId(), cancellationToken));
        }

        /// <summary>
        /// Converts the account to a different base type (Parent/Teacher/Admission Team/Sub Admin),
        /// swapping the type-specific profile. Refuses when the account already has real
        /// operational history (a parent with children, a teacher with class sessions).
        /// </summary>
        [HttpPut("{id:guid}/role")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.Edit)]
        public async Task<ActionResult<UserDto>> ChangeRole(Guid id, ChangeUserRoleRequest request, CancellationToken cancellationToken)
        {
            return Ok(await _userService.ChangeRoleAsync(id, request.Role, CurrentUserId(), cancellationToken));
        }

        /// <summary>Soft-deletes the account (excluded from all future queries; email becomes reusable).</summary>
        [HttpDelete("{id:guid}")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.Delete)]
        public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
        {
            var currentUserId = Guid.Parse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);
            await _userService.DeleteAsync(id, currentUserId, cancellationToken);
            return NoContent();
        }

        /// <summary>
        /// Everything a hard delete of this Parent (and every one of their children) would
        /// permanently remove — read-only, powers the "are you sure" confirmation popup before
        /// <see cref="HardDeleteParent"/> actually runs. Only ever meaningful for a Parent-role
        /// account; see <see cref="IUserDeletionService"/>'s own doc comment for why Teacher/
        /// Admin/Sub Admin accounts don't get this option at all.
        /// </summary>
        [HttpGet("{id:guid}/hard-delete-preview")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.Delete)]
        public async Task<ActionResult<application.Dto.Users.DataDeletionPreviewDto>> PreviewHardDeleteParent(
            Guid id,
            [FromServices] IUserDeletionService deletionService,
            CancellationToken cancellationToken)
        {
            return Ok(await deletionService.PreviewParentDeletionAsync(id, cancellationToken));
        }

        /// <summary>
        /// Permanently deletes this Parent account, every one of their children, and every row
        /// that's actually theirs — see <see cref="IUserDeletionService.DeleteParentAsync"/>.
        /// Financial records (Invoice/PaymentTransaction/Refund) ARE included, deliberately —
        /// this is a stricter action than <see cref="Delete"/>'s soft delete above, not a
        /// variant of it. Every removed row is snapshotted to DataDeletionLog first (deleted-by/
        /// deleted-at + a full JSON copy). Frontend must call
        /// <see cref="PreviewHardDeleteParent"/> first and get explicit confirmation — there is
        /// no undo once this returns.
        /// </summary>
        [HttpDelete("{id:guid}/hard-delete")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.Delete)]
        public async Task<IActionResult> HardDeleteParent(
            Guid id,
            [FromServices] IUserDeletionService deletionService,
            CancellationToken cancellationToken)
        {
            var deletedByUserId = Guid.Parse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);
            await deletionService.DeleteParentAsync(id, deletedByUserId, cancellationToken);
            return NoContent();
        }

        [HttpPut("{id:guid}/status")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.Edit)]
        public async Task<ActionResult<UserDto>> SetStatus(
            Guid id,
            UpdateUserStatusRequest request,
            CancellationToken cancellationToken)
        {
            return Ok(await _userService.SetStatusAsync(id, request.Status, CurrentUserId(), cancellationToken));
        }

        /// <summary>
        /// Regenerates the account's temporary password and (re)sends the onboarding
        /// welcome message over Email or WhatsApp — used to get parents/teachers their
        /// first-login credentials. Returns 400 with a reason if delivery fails.
        /// </summary>
        [HttpPost("{id:guid}/resend-credentials")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.Edit)]
        public async Task<IActionResult> ResendCredentials(
            Guid id,
            ResendCredentialsRequest request,
            CancellationToken cancellationToken)
        {
            await _userService.ResendCredentialsAsync(id, request.Channel, CurrentUserId(), cancellationToken);
            return NoContent();
        }

        /// <summary>
        /// Regenerates the account's PIN and returns it directly instead of sending it —
        /// for when the admin wants to relay it themselves (a call, in person) rather than
        /// rely on a delivery channel reaching this person right now.
        /// </summary>
        [HttpPost("{id:guid}/reset-pin")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.Edit)]
        public async Task<ActionResult<ResetPinResultDto>> ResetPin(Guid id, CancellationToken cancellationToken)
        {
            var temporaryPin = await _userService.ResetPinAsync(id, CurrentUserId(), cancellationToken);
            return Ok(new ResetPinResultDto { TemporaryPin = temporaryPin });
        }

        /// <summary>
        /// Shows the PIN the system last issued to this user (decrypted from the PIN vault) without
        /// changing it. Admin role only -- deliberately stricter than Reset PIN, since this reveals a
        /// credential rather than replacing one -- and every call is audit-logged.
        /// </summary>
        [HttpGet("{id:guid}/pin")]
        [Authorize(Roles = nameof(UserRole.Admin))]
        public async Task<ActionResult<RevealedPinDto>> RevealPin(Guid id, CancellationToken cancellationToken)
        {
            var pin = await _userService.RevealPinAsync(id, cancellationToken);
            Response.Headers.CacheControl = "no-store";
            return Ok(new RevealedPinDto { Pin = pin });
        }

        /// <summary>
        /// "View as parent": opens this parent's portal read-only, for 30 minutes, so a
        /// Relationship Manager can see what the parent sees without knowing their PIN. Needs
        /// only User Management view (ViewAsParent.RequiredPermission) -- the session can't
        /// change anything, and every one is audited. Parent accounts only.
        /// </summary>
        [HttpPost("{id:guid}/view-as")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.View)]
        public async Task<ActionResult<application.Dto.Auth.LoginResponse>> ViewAsParent(
            Guid id,
            [FromServices] IAuthService authService,
            CancellationToken cancellationToken)
        {
            var actorId = Guid.Parse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);
            var response = await authService.StartViewAsParentAsync(actorId, id, cancellationToken);
            Response.Headers.CacheControl = "no-store";
            return Ok(response);
        }

        /// <summary>Which credential-delivery channels are enabled (Settings → Integrations), so the UI shows only usable Send buttons.</summary>
        [HttpGet("credential-channels")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.View)]
        public async Task<ActionResult<CredentialChannelsDto>> GetCredentialChannels(CancellationToken cancellationToken)
        {
            return Ok(await _userService.GetCredentialChannelsAsync(cancellationToken));
        }

        [HttpGet("{id:guid}/permissions")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<PermissionDto>>> GetPermissions(Guid id, CancellationToken cancellationToken)
        {
            return Ok(await _userService.GetPermissionsAsync(id, cancellationToken));
        }

        [HttpPut("{id:guid}/permissions")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.Edit)]
        public async Task<IActionResult> SetPermissions(
            Guid id,
            List<PermissionDto> permissions,
            CancellationToken cancellationToken)
        {
            var currentUserId = Guid.Parse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);
            await _userService.SetPermissionsAsync(id, currentUserId, permissions, cancellationToken: cancellationToken);
            return NoContent();
        }

        /// <summary>Named Sub Admin presets, maintained in the DB roles table (seeded with Academic Coordinator, Management).</summary>
        [HttpGet("permission-presets")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<string>>> ListPermissionPresets(CancellationToken cancellationToken)
        {
            var roles = await _roleService.ListAsync(cancellationToken);
            return Ok(roles.Select(r => r.Name).ToList());
        }

        /// <summary>
        /// Assigns the named DB role to the user: replaces their grants with its
        /// matrix and records the assignment, which drives their post-login default route.
        /// </summary>
        [HttpPut("{id:guid}/permissions/preset/{preset}")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.Edit)]
        public async Task<IActionResult> ApplyPermissionPreset(Guid id, string preset, CancellationToken cancellationToken)
        {
            if (NonSubAdminPresetNames.Names.Contains(preset.Trim()))
            {
                return BadRequest(new Microsoft.AspNetCore.Mvc.ProblemDetails
                {
                    Status = 400,
                    Title = "Bad Request",
                    Detail = $"'{preset}' is a fixed-portal system role, not a Sub Admin preset, and can't be assigned to a Sub Admin account.",
                });
            }

            var role = await _roleService.FindByNameAsync(preset, cancellationToken);
            if (role is null)
            {
                var roles = await _roleService.ListAsync(cancellationToken);
                return NotFound(new Microsoft.AspNetCore.Mvc.ProblemDetails
                {
                    Status = 404,
                    Title = "Not Found",
                    Detail = $"Unknown permission preset '{preset}'. Available: {string.Join(", ", roles.Select(r => r.Name))}.",
                });
            }

            var currentUserId = Guid.Parse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);
            await _userService.SetPermissionsAsync(id, currentUserId, role.Permissions, role.Id, cancellationToken);
            return NoContent();
        }

        private Guid CurrentUserId() => Guid.Parse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);

        private const long MaxBulkImportBytes = 5 * 1024 * 1024;

        /// <summary>Bulk-create Parent or Teacher accounts from an uploaded .csv/.xlsx.
        /// Columns: Email, FirstName, LastName, Phone, DepartmentName (Teacher rows only).
        /// Set suppressWelcomeEmail for a data migration, so imported accounts don't each get a
        /// "welcome, here are your credentials" email.</summary>
        [HttpPost("bulk-import")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.Create)]
        [RequestSizeLimit(MaxBulkImportBytes)]
        public async Task<ActionResult<BulkImportResult>> BulkImport(
            IFormFile file, [FromForm] UserRole role, [FromForm] bool suppressWelcomeEmail, CancellationToken cancellationToken)
        {
            if (file.Length == 0)
            {
                return BadRequest("The uploaded file is empty.");
            }

            await using var stream = file.OpenReadStream();
            return Ok(await _userService.BulkImportAsync(stream, file.FileName, role, suppressWelcomeEmail, cancellationToken));
        }

        [HttpGet("export")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.View)]
        public async Task<IActionResult> Export([FromQuery] UserRole? role, CancellationToken cancellationToken)
        {
            var csv = await _userService.ExportCsvAsync(role, cancellationToken);
            var suffix = role?.ToString().ToLowerInvariant() ?? "all";
            return File(System.Text.Encoding.UTF8.GetBytes(csv), "text/csv", $"users-{suffix}-{DateTime.UtcNow:yyyyMMdd}.csv");
        }

        [HttpGet("students/export")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.View)]
        public async Task<IActionResult> ExportStudents(CancellationToken cancellationToken)
        {
            var csv = await _enrollmentService.ExportStudentsCsvAsync(cancellationToken);
            return File(System.Text.Encoding.UTF8.GetBytes(csv), "text/csv", $"students-{DateTime.UtcNow:yyyyMMdd}.csv");
        }
    }
}
