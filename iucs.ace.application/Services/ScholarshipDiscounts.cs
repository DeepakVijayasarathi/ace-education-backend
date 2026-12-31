using iucs.ace.domain.Entities.Billing;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    /// <summary>
    /// Takes a child's scholarship off a new invoice. Awards don't stack: the one that saves the
    /// family most applies. The invoice never goes below zero. Nothing is saved here; the
    /// invoice, its discount record and the audit line commit together with the caller's save.
    /// </summary>
    public static class ScholarshipDiscounts
    {
        /// <param name="fixedValue">For a fixed scheme this is in rupees, so it is converted into the invoice currency.</param>
        public static decimal Calculate(ScholarshipType type, decimal fixedValue, decimal amount, decimal inrRate)
        {
            if (amount <= 0 || fixedValue <= 0)
            {
                return 0m;
            }

            var discount = type == ScholarshipType.Percent
                ? amount * Math.Min(fixedValue, 100m) / 100m
                : fixedValue / (inrRate > 0 ? inrRate : 1m);
            return Math.Min(Math.Round(discount, 2, MidpointRounding.AwayFromZero), amount);
        }

        public static async Task ApplyAsync(
            IUnitOfWork unitOfWork,
            IAuditLogService auditLog,
            Invoice invoice,
            CancellationToken cancellationToken)
        {
            if (invoice.ChildId is not { } childId || invoice.Amount <= 0)
            {
                return;
            }

            // Only the billed family's own child can lower their invoice.
            var ownChild = await unitOfWork.Repository<Child>()
                .ExistsAsync(c => c.Id == childId && c.StudentProfileId == invoice.StudentProfileId, cancellationToken);
            if (!ownChild)
            {
                return;
            }

            var today = DateOnly.FromDateTime(invoice.IssuedAtUtc);
            var awards = await unitOfWork.Repository<ScholarshipAward>().Query()
                .Include(a => a.Scheme)
                .Where(a => a.ChildId == childId && a.RevokedAtUtc == null && a.Scheme.IsActive
                            && a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo >= today))
                .ToListAsync(cancellationToken);

            var best = awards
                .Select(a => new { Award = a, Discount = Calculate(a.Scheme.Type, a.Scheme.Value, invoice.Amount, invoice.InrRate) })
                .Where(x => x.Discount > 0)
                .OrderByDescending(x => x.Discount)
                .ThenBy(x => x.Award.CreatedAtUtc)
                .FirstOrDefault();
            if (best is null)
            {
                return;
            }

            // The invoice has not been added yet, so it has no key; the record needs one to point at.
            if (invoice.Id == Guid.Empty)
            {
                invoice.Id = Guid.CreateVersion7();
            }

            var record = new InvoiceDiscount
            {
                InvoiceId = invoice.Id,
                AwardId = best.Award.Id,
                ChildId = childId,
                SchemeName = best.Award.Scheme.Name,
                Type = best.Award.Scheme.Type,
                Value = best.Award.Scheme.Value,
                OriginalAmount = invoice.Amount,
                DiscountAmount = best.Discount,
            };
            invoice.Amount -= best.Discount;
            await unitOfWork.Repository<InvoiceDiscount>().AddAsync(record, cancellationToken);
            await auditLog.StageAsync(AuditAction.Update, nameof(Invoice), invoice.Id.ToString(),
                changesJson: System.Text.Json.JsonSerializer.Serialize(new
                {
                    scholarship = record.SchemeName,
                    original = record.OriginalAmount,
                    discount = record.DiscountAmount,
                    amount = invoice.Amount,
                }),
                cancellationToken: cancellationToken);
        }
    }
}
