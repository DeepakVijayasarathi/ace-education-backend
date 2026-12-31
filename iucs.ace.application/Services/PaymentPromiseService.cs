using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Dto.Billing;
using iucs.ace.domain.Entities.Billing;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    public interface IPaymentPromiseService
    {
        Task<OverdueQueueDto> GetQueueAsync(CancellationToken cancellationToken = default);
        Task<PaymentPromiseDto> CreateAsync(SavePaymentPromiseRequest request, CancellationToken cancellationToken = default);
        Task SetStatusAsync(Guid id, PromiseStatus status, CancellationToken cancellationToken = default);
    }

    public class PaymentPromiseService : IPaymentPromiseService
    {
        private readonly IUnitOfWork _unitOfWork;
        private readonly IAuditLogService _auditLog;

        public PaymentPromiseService(IUnitOfWork unitOfWork, IAuditLogService auditLog)
        {
            _unitOfWork = unitOfWork;
            _auditLog = auditLog;
        }

        private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

        public async Task<OverdueQueueDto> GetQueueAsync(CancellationToken cancellationToken = default)
        {
            var overdue = await _unitOfWork.Repository<Invoice>().Query()
                .Where(i => i.Status == InvoiceStatus.Overdue)
                .Include(i => i.StudentProfile).ThenInclude(p => p.User)
                .Include(i => i.Child)
                .OrderBy(i => i.DueDate)
                .ToListAsync(cancellationToken);

            var promises = await _unitOfWork.Repository<PaymentPromise>().Query()
                .OrderByDescending(p => p.CreatedAtUtc)
                .ToListAsync(cancellationToken);
            var promisedIds = promises.Select(p => p.InvoiceId).Distinct().ToList();

            var promisedInvoices = await _unitOfWork.Repository<Invoice>().Query()
                .Where(i => promisedIds.Contains(i.Id))
                .Include(i => i.StudentProfile).ThenInclude(p => p.User)
                .ToDictionaryAsync(i => i.Id, cancellationToken);
            var payments = await PaymentsAsync(promisedIds, cancellationToken);

            var rows = promises
                .Where(p => promisedInvoices.ContainsKey(p.InvoiceId))
                .Select(p => ToDto(p, promisedInvoices[p.InvoiceId], payments))
                .ToList();
            var latest = rows.GroupBy(r => r.InvoiceId).ToDictionary(g => g.Key, g => g.First());

            var recovered = 0m;
            foreach (var group in promises.GroupBy(p => p.InvoiceId))
            {
                if (!promisedInvoices.TryGetValue(group.Key, out var invoice))
                {
                    continue;
                }

                var since = group.Min(p => p.CreatedAtUtc);
                recovered += payments.Where(t => t.InvoiceId == group.Key && t.PaidAtUtc >= since).Sum(t => t.Amount) * invoice.InrRate;
            }

            var today = Today;
            return new OverdueQueueDto
            {
                Invoices = overdue.Select(i => new OverdueInvoiceDto
                {
                    InvoiceId = i.Id,
                    InvoiceNumber = i.InvoiceNumber,
                    ParentName = Name(i),
                    ParentPhone = i.StudentProfile?.User?.Phone,
                    ChildName = i.Child is { } c ? $"{c.FirstName} {c.LastName}".Trim() : null,
                    Currency = i.Currency,
                    Outstanding = i.Amount - i.AmountPaid,
                    DueDate = i.DueDate,
                    DaysOverdue = Math.Max(0, today.DayNumber - i.DueDate.DayNumber),
                    Promise = latest.GetValueOrDefault(i.Id),
                }).ToList(),
                Promises = rows.Take(200).ToList(),
                OutstandingInr = Math.Round(overdue.Sum(i => (i.Amount - i.AmountPaid) * i.InrRate), 2),
                RecoveredInr = Math.Round(recovered, 2),
            };
        }

        public async Task<PaymentPromiseDto> CreateAsync(SavePaymentPromiseRequest request, CancellationToken cancellationToken = default)
        {
            var invoice = await _unitOfWork.Repository<Invoice>().Query()
                .Include(i => i.StudentProfile).ThenInclude(p => p.User)
                .FirstOrDefaultAsync(i => i.Id == request.InvoiceId, cancellationToken)
                ?? throw new NotFoundException(nameof(Invoice), request.InvoiceId);
            if (invoice.Status != InvoiceStatus.Overdue)
            {
                throw new DomainValidationException("A promise to pay can only be recorded on an overdue invoice.");
            }

            var amount = Math.Round(request.Amount, 2);
            if (amount <= 0 || amount > invoice.Amount - invoice.AmountPaid)
            {
                throw new DomainValidationException("Enter an amount above zero and no more than what is outstanding.");
            }

            if (request.PromisedDate < Today)
            {
                throw new DomainValidationException("The promised date can't be in the past.");
            }

            var existing = await _unitOfWork.Repository<PaymentPromise>().Query()
                .Where(p => p.InvoiceId == invoice.Id && p.Status == PromiseStatus.Open)
                .ToListAsync(cancellationToken);
            var payments = await PaymentsAsync([invoice.Id], cancellationToken);
            if (existing.Any(p => Effective(p, payments) == PromiseStatus.Open))
            {
                throw new ConflictException("There is already an open promise on this invoice. Mark it kept or broken first.");
            }

            var promise = new PaymentPromise
            {
                InvoiceId = invoice.Id,
                PromisedDate = request.PromisedDate,
                Amount = amount,
                Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(),
            };
            await _unitOfWork.Repository<PaymentPromise>().AddAsync(promise, cancellationToken);
            await _auditLog.StageAsync(AuditAction.Create, nameof(PaymentPromise), promise.Id.ToString(),
                changesJson: System.Text.Json.JsonSerializer.Serialize(new { invoice.InvoiceNumber, promise.PromisedDate, promise.Amount }),
                cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return ToDto(promise, invoice, payments);
        }

        public async Task SetStatusAsync(Guid id, PromiseStatus status, CancellationToken cancellationToken = default)
        {
            var promise = await _unitOfWork.Repository<PaymentPromise>().GetByIdAsync(id, cancellationToken)
                ?? throw new NotFoundException(nameof(PaymentPromise), id);
            if (!Enum.IsDefined(status))
            {
                throw new DomainValidationException("Unknown status.");
            }

            promise.Status = status;
            promise.ResolvedAtUtc = status == PromiseStatus.Open ? null : DateTime.UtcNow;
            await _auditLog.StageAsync(AuditAction.Update, nameof(PaymentPromise), promise.Id.ToString(),
                changesJson: $"{{\"status\":\"{status}\"}}", cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        private async Task<List<PaymentTransaction>> PaymentsAsync(List<Guid> invoiceIds, CancellationToken cancellationToken) =>
            await _unitOfWork.Repository<PaymentTransaction>().Query()
                .Where(t => invoiceIds.Contains(t.InvoiceId) && t.Status == TransactionStatus.Success && t.PaidAtUtc != null)
                .ToListAsync(cancellationToken);

        /// <summary>
        /// Staff's own verdict wins. Otherwise: Kept once the promised sum has arrived by the
        /// promised date, Broken once that date has passed without it.
        /// </summary>
        private static PromiseStatus Effective(PaymentPromise promise, List<PaymentTransaction> payments)
        {
            if (promise.Status != PromiseStatus.Open)
            {
                return promise.Status;
            }

            var deadline = promise.PromisedDate.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            var paid = payments
                .Where(t => t.InvoiceId == promise.InvoiceId && t.PaidAtUtc >= promise.CreatedAtUtc && t.PaidAtUtc < deadline)
                .Sum(t => t.Amount);
            if (paid >= promise.Amount)
            {
                return PromiseStatus.Kept;
            }

            return Today > promise.PromisedDate ? PromiseStatus.Broken : PromiseStatus.Open;
        }

        private static string Name(Invoice invoice) =>
            invoice.StudentProfile?.User is { } u ? $"{u.FirstName} {u.LastName}".Trim() : "-";

        private static PaymentPromiseDto ToDto(PaymentPromise p, Invoice invoice, List<PaymentTransaction> payments) => new()
        {
            Id = p.Id,
            InvoiceId = p.InvoiceId,
            InvoiceNumber = invoice.InvoiceNumber,
            ParentName = Name(invoice),
            Currency = invoice.Currency,
            PromisedDate = p.PromisedDate,
            Amount = p.Amount,
            Note = p.Note,
            Status = Effective(p, payments),
            CreatedAtUtc = p.CreatedAtUtc,
        };
    }
}
