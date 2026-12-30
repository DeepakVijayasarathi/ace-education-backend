using System.Globalization;
using iucs.ace.application.Common;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Dto.Billing;
using iucs.ace.domain.Entities.Billing;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    public interface IExpenseService
    {
        Task<IReadOnlyList<ExpenseCategoryDto>> ListCategoriesAsync(CancellationToken cancellationToken = default);
        Task<ExpenseCategoryDto> CreateCategoryAsync(SaveExpenseCategoryRequest request, CancellationToken cancellationToken = default);
        Task<ExpenseListDto> ListAsync(DateOnly? from, DateOnly? to, Guid? categoryId, string? search, CancellationToken cancellationToken = default);
        Task SaveAsync(Guid? id, SaveExpenseRequest request, CancellationToken cancellationToken = default);
        Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);
        Task<string> ExportCsvAsync(DateOnly? from, DateOnly? to, Guid? categoryId, string? search, CancellationToken cancellationToken = default);
    }

    public class ExpenseService : IExpenseService
    {
        private readonly IUnitOfWork _unitOfWork;
        private readonly IAuditLogService _auditLog;

        public ExpenseService(IUnitOfWork unitOfWork, IAuditLogService auditLog)
        {
            _unitOfWork = unitOfWork;
            _auditLog = auditLog;
        }

        public async Task<IReadOnlyList<ExpenseCategoryDto>> ListCategoriesAsync(CancellationToken cancellationToken = default)
        {
            return await _unitOfWork.Repository<ExpenseCategory>().Query()
                .OrderBy(c => c.Name)
                .Select(c => new ExpenseCategoryDto { Id = c.Id, Name = c.Name })
                .ToListAsync(cancellationToken);
        }

        public async Task<ExpenseCategoryDto> CreateCategoryAsync(SaveExpenseCategoryRequest request, CancellationToken cancellationToken = default)
        {
            var name = request.Name?.Trim() ?? string.Empty;
            if (name.Length == 0)
            {
                throw new DomainValidationException("Give the category a name.");
            }

            var lower = name.ToLowerInvariant();
            if (await _unitOfWork.Repository<ExpenseCategory>().ExistsAsync(c => c.Name.ToLower() == lower, cancellationToken))
            {
                throw new ConflictException("That category already exists.");
            }

            var category = new ExpenseCategory { Name = name };
            await _unitOfWork.Repository<ExpenseCategory>().AddAsync(category, cancellationToken);
            await _auditLog.StageAsync(AuditAction.Create, nameof(ExpenseCategory), category.Id.ToString(), cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return new ExpenseCategoryDto { Id = category.Id, Name = category.Name };
        }

        public async Task<ExpenseListDto> ListAsync(
            DateOnly? from, DateOnly? to, Guid? categoryId, string? search, CancellationToken cancellationToken = default)
        {
            if (to < from)
            {
                throw new DomainValidationException("The end date is before the start date.");
            }

            var query = _unitOfWork.Repository<Expense>().Query().Include(e => e.Category).AsQueryable();
            if (from is not null) query = query.Where(e => e.SpentOn >= from);
            if (to is not null) query = query.Where(e => e.SpentOn <= to);
            if (categoryId is not null) query = query.Where(e => e.CategoryId == categoryId);
            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim().ToLowerInvariant();
                query = query.Where(e => (e.Payee != null && e.Payee.ToLower().Contains(term))
                    || (e.Note != null && e.Note.ToLower().Contains(term)));
            }

            var items = (await query.OrderByDescending(e => e.SpentOn).ThenByDescending(e => e.CreatedAtUtc).ToListAsync(cancellationToken))
                .Select(e => new ExpenseDto
                {
                    Id = e.Id,
                    CategoryId = e.CategoryId,
                    CategoryName = e.Category.Name,
                    SpentOn = e.SpentOn,
                    Amount = e.Amount,
                    Payee = e.Payee,
                    PaymentMode = e.PaymentMode,
                    Note = e.Note,
                })
                .ToList();

            return new ExpenseListDto
            {
                Items = items,
                Total = items.Sum(i => i.Amount),
                ByCategory = items.GroupBy(i => i.CategoryName)
                    .Select(g => new ExpenseCategoryTotalDto { CategoryName = g.Key, Total = g.Sum(i => i.Amount) })
                    .OrderByDescending(t => t.Total)
                    .ToList(),
            };
        }

        public async Task SaveAsync(Guid? id, SaveExpenseRequest request, CancellationToken cancellationToken = default)
        {
            var amount = Math.Round(request.Amount, 2);
            if (amount <= 0)
            {
                throw new DomainValidationException("The amount must be above zero.");
            }

            if (!await _unitOfWork.Repository<ExpenseCategory>().ExistsAsync(c => c.Id == request.CategoryId, cancellationToken))
            {
                throw new NotFoundException(nameof(ExpenseCategory), request.CategoryId);
            }

            Expense expense;
            if (id is null)
            {
                expense = new Expense();
                await _unitOfWork.Repository<Expense>().AddAsync(expense, cancellationToken);
            }
            else
            {
                expense = await _unitOfWork.Repository<Expense>().GetByIdAsync(id.Value, cancellationToken)
                    ?? throw new NotFoundException(nameof(Expense), id.Value);
            }

            expense.CategoryId = request.CategoryId;
            expense.SpentOn = request.SpentOn;
            expense.Amount = amount;
            expense.Payee = Clean(request.Payee);
            expense.PaymentMode = Clean(request.PaymentMode);
            expense.Note = Clean(request.Note);

            await _auditLog.StageAsync(id is null ? AuditAction.Create : AuditAction.Update, nameof(Expense), expense.Id.ToString(),
                changesJson: System.Text.Json.JsonSerializer.Serialize(new { expense.SpentOn, expense.Amount, expense.CategoryId }),
                cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
        {
            var expense = await _unitOfWork.Repository<Expense>().GetByIdAsync(id, cancellationToken)
                ?? throw new NotFoundException(nameof(Expense), id);
            _unitOfWork.Repository<Expense>().Remove(expense);
            await _auditLog.StageAsync(AuditAction.Delete, nameof(Expense), expense.Id.ToString(), cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        public async Task<string> ExportCsvAsync(
            DateOnly? from, DateOnly? to, Guid? categoryId, string? search, CancellationToken cancellationToken = default)
        {
            var list = await ListAsync(from, to, categoryId, search, cancellationToken);
            string[] headers = ["Date", "Category", "Amount", "Paid to", "Payment mode", "Note"];
            var rows = list.Items.Select(e => new List<string?>
            {
                e.SpentOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                e.CategoryName,
                e.Amount.ToString("0.00", CultureInfo.InvariantCulture),
                e.Payee,
                e.PaymentMode,
                e.Note,
            }).Append(["Total", null, list.Total.ToString("0.00", CultureInfo.InvariantCulture), null, null, null]);
            return CsvWriter.BuildCsv(headers, rows);
        }

        private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
