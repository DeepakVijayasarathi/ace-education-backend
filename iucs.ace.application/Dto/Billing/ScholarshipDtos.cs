using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Entities.Billing;

namespace iucs.ace.application.Dto.Billing
{
    public class SaveScholarshipSchemeRequest
    {
        [Required, MaxLength(150)]
        public string Name { get; set; } = string.Empty;

        public ScholarshipType Type { get; set; }

        [Range(0.01, 9_999_999)]
        public decimal Value { get; set; }

        [MaxLength(1000)]
        public string? Description { get; set; }

        public bool IsActive { get; set; } = true;
    }

    public class ScholarshipSchemeDto
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = null!;
        public ScholarshipType Type { get; set; }
        public decimal Value { get; set; }
        public string? Description { get; set; }
        public bool IsActive { get; set; }
        public int ActiveAwards { get; set; }
    }

    public class AwardScholarshipRequest
    {
        [Required]
        public Guid SchemeId { get; set; }

        [Required]
        public Guid ChildId { get; set; }

        [Required]
        public DateOnly ValidFrom { get; set; }

        public DateOnly? ValidTo { get; set; }

        [MaxLength(1000)]
        public string? Note { get; set; }
    }

    public class ScholarshipAwardDto
    {
        public Guid Id { get; set; }
        public Guid SchemeId { get; set; }
        public string SchemeName { get; set; } = null!;
        public Guid ChildId { get; set; }
        public string ChildName { get; set; } = null!;
        public DateOnly ValidFrom { get; set; }
        public DateOnly? ValidTo { get; set; }
        public string? Note { get; set; }
        public DateTime? RevokedAtUtc { get; set; }
    }

    public class ScholarshipChildDto
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = null!;
        public string ParentName { get; set; } = null!;
    }

    public class InvoiceDiscountDto
    {
        public Guid Id { get; set; }
        public Guid InvoiceId { get; set; }
        public string InvoiceNumber { get; set; } = null!;
        public string Currency { get; set; } = null!;
        public string ChildName { get; set; } = null!;
        public string SchemeName { get; set; } = null!;
        public decimal OriginalAmount { get; set; }
        public decimal DiscountAmount { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }
}
