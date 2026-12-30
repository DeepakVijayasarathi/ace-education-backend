using iucs.ace.api.Auth;
using iucs.ace.application.Dto.Billing;
using iucs.ace.application.Services;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace iucs.ace.api.Controllers
{
    // Office staff only: parents and admission counsellors also hold some BillingFinance claims.
    [ApiController]
    [Route("api/scholarships")]
    [Authorize(Roles = $"{nameof(UserRole.Admin)},{nameof(UserRole.SubAdmin)}")]
    public class ScholarshipsController : ControllerBase
    {
        private readonly IScholarshipService _scholarships;

        public ScholarshipsController(IScholarshipService scholarships)
        {
            _scholarships = scholarships;
        }

        [HttpGet("schemes")]
        [HasPermission(PermissionModule.BillingFinance, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<ScholarshipSchemeDto>>> ListSchemes(CancellationToken cancellationToken)
        {
            return Ok(await _scholarships.ListSchemesAsync(cancellationToken));
        }

        [HttpPost("schemes")]
        [HasPermission(PermissionModule.BillingFinance, PermissionAction.Create)]
        public async Task<ActionResult<ScholarshipSchemeDto>> CreateScheme(SaveScholarshipSchemeRequest request, CancellationToken cancellationToken)
        {
            return Ok(await _scholarships.SaveSchemeAsync(null, request, cancellationToken));
        }

        [HttpPut("schemes/{id:guid}")]
        [HasPermission(PermissionModule.BillingFinance, PermissionAction.Edit)]
        public async Task<ActionResult<ScholarshipSchemeDto>> UpdateScheme(Guid id, SaveScholarshipSchemeRequest request, CancellationToken cancellationToken)
        {
            return Ok(await _scholarships.SaveSchemeAsync(id, request, cancellationToken));
        }

        [HttpGet("awards")]
        [HasPermission(PermissionModule.BillingFinance, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<ScholarshipAwardDto>>> ListAwards(CancellationToken cancellationToken)
        {
            return Ok(await _scholarships.ListAwardsAsync(cancellationToken));
        }

        [HttpPost("awards")]
        [HasPermission(PermissionModule.BillingFinance, PermissionAction.Create)]
        public async Task<ActionResult<ScholarshipAwardDto>> Award(AwardScholarshipRequest request, CancellationToken cancellationToken)
        {
            return Ok(await _scholarships.AwardAsync(request, cancellationToken));
        }

        [HttpPost("awards/{id:guid}/revoke")]
        [HasPermission(PermissionModule.BillingFinance, PermissionAction.Edit)]
        public async Task<IActionResult> Revoke(Guid id, CancellationToken cancellationToken)
        {
            await _scholarships.RevokeAsync(id, cancellationToken);
            return NoContent();
        }

        [HttpGet("children")]
        [HasPermission(PermissionModule.BillingFinance, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<ScholarshipChildDto>>> SearchChildren([FromQuery] string? search, CancellationToken cancellationToken)
        {
            return Ok(await _scholarships.SearchChildrenAsync(search, cancellationToken));
        }

        [HttpGet("discounts")]
        [HasPermission(PermissionModule.BillingFinance, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<InvoiceDiscountDto>>> ListDiscounts(CancellationToken cancellationToken)
        {
            return Ok(await _scholarships.ListDiscountsAsync(cancellationToken));
        }
    }
}
