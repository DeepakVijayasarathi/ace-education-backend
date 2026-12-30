using System.Security.Claims;
using iucs.ace.api.Auth;
using iucs.ace.application.Dto.Users;
using iucs.ace.application.Services;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace iucs.ace.api.Controllers
{
    /// <summary>Admin / Sub Admin mark and review; every staff member can see their own days.</summary>
    [ApiController]
    [Route("api/staff-attendance")]
    public class StaffAttendanceController : ControllerBase
    {
        private const string StaffRoles =
            $"{nameof(UserRole.Admin)},{nameof(UserRole.SubAdmin)},{nameof(UserRole.AdmissionTeam)},{nameof(UserRole.Teacher)}";

        private readonly IStaffAttendanceService _attendance;

        public StaffAttendanceController(IStaffAttendanceService attendance)
        {
            _attendance = attendance;
        }

        [HttpGet("mine")]
        [Authorize(Roles = StaffRoles)]
        public async Task<ActionResult<IReadOnlyList<MyAttendanceDayDto>>> Mine(
            [FromQuery] int year, [FromQuery] int month, CancellationToken cancellationToken)
        {
            return Ok(await _attendance.GetMineAsync(UserId(), year, month, cancellationToken));
        }

        [HttpGet("day")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<StaffAttendanceDayRowDto>>> Day(
            [FromQuery] DateOnly date, CancellationToken cancellationToken)
        {
            return Ok(await _attendance.GetDayAsync(date, cancellationToken));
        }

        [HttpPut("day")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.Edit)]
        public async Task<IActionResult> SaveDay(SaveStaffAttendanceRequest request, CancellationToken cancellationToken)
        {
            await _attendance.SaveDayAsync(UserId(), request, cancellationToken);
            return NoContent();
        }

        [HttpGet("summary")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<StaffAttendanceSummaryRowDto>>> Summary(
            [FromQuery] int year, [FromQuery] int month, CancellationToken cancellationToken)
        {
            return Ok(await _attendance.GetSummaryAsync(year, month, cancellationToken));
        }

        private Guid UserId() => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    }
}
