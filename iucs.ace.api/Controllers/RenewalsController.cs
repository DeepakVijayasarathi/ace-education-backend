using iucs.ace.api.Auth;
using iucs.ace.application.Services;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.Mvc;

namespace iucs.ace.api.Controllers
{
    [ApiController]
    [Route("api/renewals")]
    public class RenewalsController : ControllerBase
    {
        private readonly IRenewalService _renewals;

        public RenewalsController(IRenewalService renewals) => _renewals = renewals;

        [HttpGet]
        [HasPermission(PermissionModule.Admission, PermissionAction.View)]
        public async Task<ActionResult<RenewalBoardDto>> Get(CancellationToken cancellationToken) =>
            Ok(await _renewals.GetBoardAsync(cancellationToken));

        [HttpPost("{childId:guid}/{kind}/remind")]
        [HasPermission(PermissionModule.Admission, PermissionAction.Edit)]
        public async Task<IActionResult> Remind(Guid childId, string kind, CancellationToken cancellationToken)
        {
            await _renewals.RemindAsync(childId, kind, cancellationToken);
            return NoContent();
        }
    }
}
