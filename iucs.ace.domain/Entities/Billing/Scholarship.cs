using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Entities.Common;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.domain.Entities.Billing
{
    public enum ScholarshipType
    {
        Percent,
        Fixed
    }

    /// <summary>A defined scholarship: a percentage off, or a fixed rupee amount off, each invoice.</summary>
    public class ScholarshipScheme : AuditEntity
    {
        [MaxLength(150)]
        public string Name { get; set; } = null!;

        public ScholarshipType Type { get; set; }

        /// <summary>Percent (0-100) or rupees, depending on <see cref="Type"/>.</summary>
        public decimal Value { get; set; }

        [MaxLength(1000)]
        public string? Description { get; set; }

        public bool IsActive { get; set; } = true;
    }

    /// <summary>A scheme given to one child. Applies to invoices raised between the two dates.</summary>
    [Index(nameof(ChildId))]
    public class ScholarshipAward : AuditEntity
    {
        public Guid SchemeId { get; set; }

        public ScholarshipScheme Scheme { get; set; } = null!;

        /// <summary>Plain reference (no FK) so removing a child is never blocked by an award.</summary>
        public Guid ChildId { get; set; }

        public DateOnly ValidFrom { get; set; }

        public DateOnly? ValidTo { get; set; }

        [MaxLength(1000)]
        public string? Note { get; set; }

        public DateTime? RevokedAtUtc { get; set; }
    }

    /// <summary>The audit trail: what was taken off which invoice, as it stood on that day.</summary>
    [Index(nameof(InvoiceId))]
    public class InvoiceDiscount : AuditEntity
    {
        public Guid InvoiceId { get; set; }

        public Guid AwardId { get; set; }

        public Guid ChildId { get; set; }

        [MaxLength(150)]
        public string SchemeName { get; set; } = null!;

        public ScholarshipType Type { get; set; }

        public decimal Value { get; set; }

        public decimal OriginalAmount { get; set; }

        public decimal DiscountAmount { get; set; }
    }
}
