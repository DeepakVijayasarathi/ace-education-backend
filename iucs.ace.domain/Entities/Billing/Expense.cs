using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Entities.Common;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.domain.Entities.Billing
{
    public class ExpenseCategory : AuditEntity
    {
        [MaxLength(100)]
        public string Name { get; set; } = null!;
    }

    /// <summary>Money the business spent, in rupees.</summary>
    [Index(nameof(SpentOn))]
    public class Expense : AuditEntity
    {
        public Guid CategoryId { get; set; }

        public ExpenseCategory Category { get; set; } = null!;

        public DateOnly SpentOn { get; set; }

        public decimal Amount { get; set; }

        [MaxLength(200)]
        public string? Payee { get; set; }

        [MaxLength(50)]
        public string? PaymentMode { get; set; }

        [MaxLength(1000)]
        public string? Note { get; set; }
    }
}
