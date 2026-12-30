using System.Security.Claims;
using iucs.ace.api.Auth;
using iucs.ace.application.Dto.Sessions;
using iucs.ace.application.Services;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace iucs.ace.api.Controllers
{
    /// <summary>A class's own meeting link (Zoom, Google Meet, ...), pasted in by its teacher or the office.</summary>
    [ApiController]
    [Route("api/class-links")]
    public class ClassLinksController : ControllerBase
    {
        private readonly IClassLinkService _links;
        private readonly ISessionService _sessions;
        private readonly IAcademicOpsService _academicOps;

        public ClassLinksController(IClassLinkService links, ISessionService sessions, IAcademicOpsService academicOps)
        {
            _links = links;
            _sessions = sessions;
            _academicOps = academicOps;
        }

        /// <summary>A teacher: own classes only. Office staff need the right to edit sessions.</summary>
        [HttpPut("sessions/{sessionId:guid}")]
        [Authorize(Roles = $"{nameof(UserRole.Admin)},{nameof(UserRole.SubAdmin)},{nameof(UserRole.AdmissionTeam)},{nameof(UserRole.Teacher)}")]
        public async Task<ActionResult<ClassLinkSavedDto>> Save(Guid sessionId, SaveClassLinkRequest request, CancellationToken cancellationToken)
        {
            // Checked here rather than with [HasPermission], which would refuse every teacher
            // (teachers carry no permission claims).
            var allowed = User.IsInRole(nameof(UserRole.Admin))
                || (User.IsInRole(nameof(UserRole.Teacher))
                    ? await _sessions.IsSessionParticipantAsync(sessionId, UserId, cancellationToken)
                    : User.HasClaim(JwtTokenService.PermissionClaimType, $"{PermissionModule.SessionCalendarManagement}:{PermissionAction.Edit}"));
            return allowed ? Ok(await _links.SaveAsync(sessionId, request, cancellationToken)) : Forbid();
        }

        /// <summary>Join a class: same access rules as the Jitsi join. Records attendance when the class has a link.</summary>
        [HttpPost("sessions/{sessionId:guid}/join")]
        [Authorize]
        public async Task<ActionResult<ClassLinkJoinDto>> Join(Guid sessionId, CancellationToken cancellationToken)
        {
            var access = await _sessions.AuthorizeLiveJoinAsync(sessionId, UserId, cancellationToken);
            var join = await _links.GetJoinAsync(access.SessionId, access.IsHost, cancellationToken);
            if (join.Url is not null)
            {
                await _academicOps.CaptureJoinAttendanceAsync(join.SessionId, UserId, cancellationToken);
            }
            return Ok(join);
        }

        /// <summary>The same for a guest link (demo leads and caretakers, no login).</summary>
        [HttpPost("guest-join")]
        [AllowAnonymous]
        public async Task<ActionResult<ClassLinkJoinDto>> GuestJoin(GuestJoinRequest request, CancellationToken cancellationToken)
        {
            var guest = await _sessions.GetGuestJoinAsync(request.Token, cancellationToken);
            var join = await _links.GetJoinAsync(guest.SessionId, asHost: false, cancellationToken);
            if (join.Url is not null && guest.ChildId is Guid childId)
            {
                await _academicOps.CaptureGuestJoinAttendanceAsync(join.SessionId, childId, cancellationToken);
            }
            return Ok(join);
        }

        private Guid UserId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    }
}
