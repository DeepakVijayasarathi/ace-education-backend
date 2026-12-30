using System.Security.Claims;
using iucs.ace.api.Auth;
using iucs.ace.application.Dto.Batches;
using iucs.ace.application.Services;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.Mvc;

namespace iucs.ace.api.Controllers
{
    /// <summary>Moving a child between batches, and the history of those moves.</summary>
    [ApiController]
    [Route("api/batch-transfers")]
    public class BatchTransfersController : ControllerBase
    {
        private readonly IBatchService _batchService;

        public BatchTransfersController(IBatchService batchService) => _batchService = batchService;

        [HttpGet]
        [HasPermission(PermissionModule.CourseBatchManagement, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<BatchTransferDto>>> List([FromQuery] Guid? childId, CancellationToken cancellationToken) =>
            Ok(await _batchService.ListTransfersAsync(childId, cancellationToken));

        [HttpPost]
        [HasPermission(PermissionModule.CourseBatchManagement, PermissionAction.Edit)]
        public async Task<ActionResult<BatchTransferDto>> Transfer(TransferStudentRequest request, CancellationToken cancellationToken)
        {
            var userId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
            return Ok(await _batchService.TransferStudentAsync(request, userId, cancellationToken));
        }
    }
}
