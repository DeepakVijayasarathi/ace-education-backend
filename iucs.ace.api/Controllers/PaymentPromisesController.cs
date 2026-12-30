using iucs.ace.api.Auth;
using iucs.ace.application.Dto.Billing;
using iucs.ace.application.Services;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace iucs.ace.api.Controllers
{
    [ApiController]
    [Route("api/payment-promises")]
    [Authorize(Roles = $"{nameof(UserRole.Admin)},{nameof(UserRole.SubAdmin)}")]
    public class PaymentPromisesController : ControllerBase
    {
        private readonly IPaymentPromiseService _promises;

        public PaymentPromisesController(IPaymentPromiseService promises)
        {
            _promises = promises;
        }

        [HttpGet("queue")]
        [HasPermission(PermissionModule.BillingFinance, PermissionAction.View)]
        public async Task<ActionResult<OverdueQueueDto>> Queue(CancellationToken cancellationToken)
        {
            return Ok(await _promises.GetQueueAsync(cancellationToken));
        }

        [HttpPost]
        [HasPermission(PermissionModule.BillingFinance, PermissionAction.Edit)]
        public async Task<ActionResult<PaymentPromiseDto>> Create(SavePaymentPromiseRequest request, CancellationToken cancellationToken)
        {
            return Ok(await _promises.CreateAsync(request, cancellationToken));
        }

        [HttpPut("{id:guid}/status")]
        [HasPermission(PermissionModule.BillingFinance, PermissionAction.Edit)]
        public async Task<IActionResult> SetStatus(Guid id, SetPromiseStatusRequest request, CancellationToken cancellationToken)
        {
            await _promises.SetStatusAsync(id, request.Status, cancellationToken);
            return NoContent();
        }
    }
}
