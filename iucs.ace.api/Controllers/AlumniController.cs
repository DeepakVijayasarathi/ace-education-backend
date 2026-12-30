using iucs.ace.api.Auth;
using iucs.ace.application.Dto.Alumni;
using iucs.ace.application.Services;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.Mvc;

namespace iucs.ace.api.Controllers
{
    /// <summary>Children who have passed out or left.</summary>
    [ApiController]
    [Route("api/alumni")]
    public class AlumniController : ControllerBase
    {
        private readonly IAlumniService _alumni;

        public AlumniController(IAlumniService alumni) => _alumni = alumni;

        [HttpGet]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<AlumniDto>>> List(
            [FromQuery] string? search, [FromQuery] AlumniStatus? status, CancellationToken cancellationToken) =>
            Ok(await _alumni.ListAsync(search, status, cancellationToken));

        [HttpGet("export")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.View)]
        public async Task<IActionResult> Export(
            [FromQuery] string? search, [FromQuery] AlumniStatus? status, CancellationToken cancellationToken)
        {
            var csv = await _alumni.ExportCsvAsync(search, status, cancellationToken);
            return File(System.Text.Encoding.UTF8.GetBytes(csv), "text/csv", $"alumni-{DateTime.UtcNow:yyyyMMdd}.csv");
        }

        [HttpPost]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.Edit)]
        public async Task<ActionResult<AlumniDto>> Mark(MarkAlumniRequest request, CancellationToken cancellationToken) =>
            Ok(await _alumni.MarkAsync(request, cancellationToken));

        [HttpDelete("{childId:guid}")]
        [HasPermission(PermissionModule.UserManagement, PermissionAction.Edit)]
        public async Task<IActionResult> Restore(Guid childId, CancellationToken cancellationToken)
        {
            await _alumni.RestoreAsync(childId, cancellationToken);
            return NoContent();
        }
    }
}
