using System.Text;
using iucs.ace.api.Auth;
using iucs.ace.application.Dto.Billing;
using iucs.ace.application.Services;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace iucs.ace.api.Controllers
{
    [ApiController]
    [Route("api/expenses")]
    [Authorize(Roles = $"{nameof(UserRole.Admin)},{nameof(UserRole.SubAdmin)}")]
    public class ExpensesController : ControllerBase
    {
        private readonly IExpenseService _expenses;

        public ExpensesController(IExpenseService expenses)
        {
            _expenses = expenses;
        }

        [HttpGet]
        [HasPermission(PermissionModule.BillingFinance, PermissionAction.View)]
        public async Task<ActionResult<ExpenseListDto>> List(
            [FromQuery] DateOnly? from, [FromQuery] DateOnly? to, [FromQuery] Guid? categoryId,
            [FromQuery] string? search, CancellationToken cancellationToken)
        {
            return Ok(await _expenses.ListAsync(from, to, categoryId, search, cancellationToken));
        }

        [HttpGet("export")]
        [HasPermission(PermissionModule.BillingFinance, PermissionAction.View)]
        public async Task<IActionResult> Export(
            [FromQuery] DateOnly? from, [FromQuery] DateOnly? to, [FromQuery] Guid? categoryId,
            [FromQuery] string? search, CancellationToken cancellationToken)
        {
            var csv = await _expenses.ExportCsvAsync(from, to, categoryId, search, cancellationToken);
            return File(Encoding.UTF8.GetBytes(csv), "text/csv", "expenses.csv");
        }

        [HttpGet("categories")]
        [HasPermission(PermissionModule.BillingFinance, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<ExpenseCategoryDto>>> ListCategories(CancellationToken cancellationToken)
        {
            return Ok(await _expenses.ListCategoriesAsync(cancellationToken));
        }

        [HttpPost("categories")]
        [HasPermission(PermissionModule.BillingFinance, PermissionAction.Create)]
        public async Task<ActionResult<ExpenseCategoryDto>> CreateCategory(SaveExpenseCategoryRequest request, CancellationToken cancellationToken)
        {
            return Ok(await _expenses.CreateCategoryAsync(request, cancellationToken));
        }

        [HttpPost]
        [HasPermission(PermissionModule.BillingFinance, PermissionAction.Create)]
        public async Task<IActionResult> Create(SaveExpenseRequest request, CancellationToken cancellationToken)
        {
            await _expenses.SaveAsync(null, request, cancellationToken);
            return NoContent();
        }

        [HttpPut("{id:guid}")]
        [HasPermission(PermissionModule.BillingFinance, PermissionAction.Edit)]
        public async Task<IActionResult> Update(Guid id, SaveExpenseRequest request, CancellationToken cancellationToken)
        {
            await _expenses.SaveAsync(id, request, cancellationToken);
            return NoContent();
        }

        [HttpDelete("{id:guid}")]
        [HasPermission(PermissionModule.BillingFinance, PermissionAction.Delete)]
        public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
        {
            await _expenses.DeleteAsync(id, cancellationToken);
            return NoContent();
        }
    }
}
