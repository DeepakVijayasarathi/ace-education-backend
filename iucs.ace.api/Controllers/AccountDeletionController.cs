using System.Security.Claims;
using iucs.ace.api.Auth;
using iucs.ace.application.Dto.Users;
using iucs.ace.application.Services;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace iucs.ace.api.Controllers
{
    [ApiController]
    [Route("api/account-deletion")]
    public class AccountDeletionController : ControllerBase
    {
        private readonly IAccountDeletionService _service;

        public AccountDeletionController(IAccountDeletionService service)
        {
            _service = service;
        }

        private Guid CurrentUserId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

        /// <summary>The signed-in member's latest request, or nothing (204).</summary>
        [HttpGet("me")]
        [Authorize(Roles = "Student,Teacher")]
        public async Task<ActionResult<MyAccountDeletionDto?>> Mine(CancellationToken cancellationToken) =>
            await _service.GetMineAsync(CurrentUserId, cancellationToken) is { } mine ? Ok(mine) : NoContent();

        [HttpPost("me")]
        [Authorize(Roles = "Student,Teacher")]
        [EnableRateLimiting("pin-reset")]
        public async Task<ActionResult<MyAccountDeletionDto>> Request(CreateAccountDeletionRequest request, CancellationToken cancellationToken) =>
            Ok(await _service.RequestAsync(CurrentUserId, request, cancellationToken));

        [HttpDelete("me")]
        [Authorize(Roles = "Student,Teacher")]
        public async Task<IActionResult> Cancel(CancellationToken cancellationToken)
        {
            await _service.CancelAsync(CurrentUserId, cancellationToken);
            return NoContent();
        }

        /// <summary>The public /delete-account page. Always 204, so it never reveals who has an account.</summary>
        [HttpPost("public")]
        [AllowAnonymous]
        [EnableRateLimiting("account-deletion")]
        public async Task<IActionResult> Public(PublicAccountDeletionRequest request, CancellationToken cancellationToken)
        {
            await _service.RequestFromWebAsync(request, cancellationToken);
            return NoContent();
        }

        [HttpGet]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<AccountDeletionRequestDto>>> List(CancellationToken cancellationToken) =>
            Ok(await _service.ListAsync(cancellationToken));

        [HttpGet("{id:guid}/preview")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.Delete)]
        public async Task<ActionResult<DataDeletionPreviewDto>> Preview(Guid id, CancellationToken cancellationToken) =>
            Ok(await _service.PreviewAsync(id, cancellationToken));

        [HttpPost("{id:guid}/approve")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.Delete)]
        public async Task<IActionResult> Approve(Guid id, CancellationToken cancellationToken)
        {
            await _service.ApproveAsync(id, CurrentUserId, cancellationToken);
            return NoContent();
        }

        [HttpPost("{id:guid}/reject")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.Delete)]
        public async Task<IActionResult> Reject(Guid id, RejectAccountDeletionRequest request, CancellationToken cancellationToken)
        {
            await _service.RejectAsync(id, CurrentUserId, request.Note, cancellationToken);
            return NoContent();
        }
    }
}
