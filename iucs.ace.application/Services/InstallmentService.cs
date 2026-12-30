using iucs.ace.application.Common;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Dto.Billing;
using iucs.ace.domain.Entities.Billing;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    public interface IInstallmentService
    {
        Task SavePlanAsync(Guid invoiceId, SaveInstallmentPlanRequest request, CancellationToken cancellationToken = default);
    }

    public class InstallmentService : IInstallmentService
    {
        public const int MaxInstallments = 24;

        private readonly IUnitOfWork _unitOfWork;
        private readonly IAuditLogService _auditLog;

        public InstallmentService(IUnitOfWork unitOfWork, IAuditLogService auditLog)
        {
            _unitOfWork = unitOfWork;
            _auditLog = auditLog;
        }

        public async Task SavePlanAsync(Guid invoiceId, SaveInstallmentPlanRequest request, CancellationToken cancellationToken = default)
        {
            var invoice = await _unitOfWork.Repository<Invoice>().GetByIdAsync(invoiceId, cancellationToken)
                ?? throw new NotFoundException(nameof(Invoice), invoiceId);
            if (invoice.Status is InvoiceStatus.Paid or InvoiceStatus.Cancelled)
                throw new DomainValidationException($"Invoice '{invoice.InvoiceNumber}' is already {invoice.Status}.");

            var parts = request.Installments;
            if (parts.Count == 1 || parts.Count > MaxInstallments)
                throw new DomainValidationException($"A plan has between 2 and {MaxInstallments} instalments.");
            if (parts.Any(p => p.Amount <= 0 || decimal.Round(p.Amount, 2) != p.Amount))
                throw new DomainValidationException("Each instalment needs an amount above zero, with at most two decimals.");
            if (parts.Zip(parts.Skip(1)).Any(x => x.Second.DueDate <= x.First.DueDate))
                throw new DomainValidationException("Instalment dates must be in order, each later than the one before.");
            if (parts.Count > 0 && parts.Sum(p => p.Amount) != invoice.Amount)
                throw new DomainValidationException($"The instalments must add up to the invoice amount, {invoice.Amount:0.00}.");

            var repository = _unitOfWork.Repository<InvoiceInstallment>();
            foreach (var old in await repository.TrackedQuery().Where(p => p.InvoiceId == invoiceId).ToListAsync(cancellationToken))
                repository.Remove(old);

            var added = parts.Select((p, i) => new InvoiceInstallment { InvoiceId = invoiceId, Sequence = i + 1, DueDate = p.DueDate, Amount = p.Amount }).ToList();
            foreach (var part in added) await repository.AddAsync(part, cancellationToken);

            InstallmentSchedule.Sync(invoice, added, DateOnly.FromDateTime(DateTime.UtcNow));
            await _auditLog.StageAsync(AuditAction.Update, nameof(Invoice), invoice.Id.ToString(),
                changesJson: $"{{\"instalments\":{added.Count}}}", cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }
    }
}
