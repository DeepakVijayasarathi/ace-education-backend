using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Entities.Common;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.domain.Entities.Billing
{
    public enum PromiseStatus
    {
        Open,
        Kept,
        Broken
    }

    /// <summary>A parent's promise to pay an overdue invoice by a date.</summary>
    [Index(nameof(InvoiceId))]
    public class PaymentPromise : AuditEntity
    {
        public Guid InvoiceId { get; set; }

        public DateOnly PromisedDate { get; set; }

        public decimal Amount { get; set; }

        [MaxLength(1000)]
        public string? Note { get; set; }

        /// <summary>Set by staff. While Open, the status shown is worked out from the payments received.</summary>
        public PromiseStatus Status { get; set; } = PromiseStatus.Open;

        public DateTime? ResolvedAtUtc { get; set; }
    }
}
