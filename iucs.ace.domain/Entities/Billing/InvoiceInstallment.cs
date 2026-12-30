using iucs.ace.domain.Entities.Common;

namespace iucs.ace.domain.Entities.Billing
{
    /// <summary>
    /// One agreed part of an invoice. What has been paid is read from the invoice itself
    /// (AmountPaid fills the instalments in order), so no payment path has to record it twice.
    /// </summary>
    public class InvoiceInstallment : AuditEntity
    {
        public Guid InvoiceId { get; set; }

        public Invoice Invoice { get; set; } = null!;

        public int Sequence { get; set; }

        public DateOnly DueDate { get; set; }

        public decimal Amount { get; set; }
    }
}
