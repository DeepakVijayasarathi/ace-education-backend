using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Entities.Billing;

namespace iucs.ace.application.Dto.Billing
{
    public class SavePaymentPromiseRequest
    {
        [Required]
        public Guid InvoiceId { get; set; }

        [Required]
        public DateOnly PromisedDate { get; set; }

        [Range(0.01, 9_999_999)]
        public decimal Amount { get; set; }

        [MaxLength(1000)]
        public string? Note { get; set; }
    }

    public class SetPromiseStatusRequest
    {
        public PromiseStatus Status { get; set; }
    }

    public class PaymentPromiseDto
    {
        public Guid Id { get; set; }
        public Guid InvoiceId { get; set; }
        public string InvoiceNumber { get; set; } = null!;
        public string ParentName { get; set; } = null!;
        public string Currency { get; set; } = null!;
        public DateOnly PromisedDate { get; set; }
        public decimal Amount { get; set; }
        public string? Note { get; set; }
        public PromiseStatus Status { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }

    public class OverdueInvoiceDto
    {
        public Guid InvoiceId { get; set; }
        public string InvoiceNumber { get; set; } = null!;
        public string ParentName { get; set; } = null!;
        public string? ParentPhone { get; set; }
        public string? ChildName { get; set; }
        public string Currency { get; set; } = null!;
        public decimal Outstanding { get; set; }
        public DateOnly DueDate { get; set; }
        public int DaysOverdue { get; set; }
        public PaymentPromiseDto? Promise { get; set; }
    }

    public class OverdueQueueDto
    {
        public List<OverdueInvoiceDto> Invoices { get; set; } = [];
        public List<PaymentPromiseDto> Promises { get; set; } = [];
        public decimal OutstandingInr { get; set; }

        /// <summary>Money received on an invoice after its first promise to pay, in rupees.</summary>
        public decimal RecoveredInr { get; set; }
    }
}
