using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Enums;

namespace iucs.ace.application.Dto.Alumni
{
    public class MarkAlumniRequest
    {
        [Required]
        public Guid ChildId { get; set; }

        public AlumniStatus Status { get; set; }

        /// <summary>Defaults to today.</summary>
        public DateOnly? LeftOn { get; set; }

        [MaxLength(1000)]
        public string? Notes { get; set; }

        /// <summary>Stop future auto-billing. Invoices already raised stay payable.</summary>
        public bool StopBilling { get; set; } = true;
    }

    public class AlumniDto
    {
        public Guid Id { get; set; }

        public Guid ChildId { get; set; }

        public string ChildName { get; set; } = null!;

        public int? Age { get; set; }

        public string ParentName { get; set; } = null!;

        public string? ParentEmail { get; set; }

        public string? ParentPhone { get; set; }

        public AlumniStatus Status { get; set; }

        public DateOnly LeftOn { get; set; }

        public string? Notes { get; set; }

        public string? LastCourses { get; set; }

        public string? LastBatches { get; set; }

        /// <summary>Only filled in on the response to marking a child.</summary>
        public List<string> Warnings { get; set; } = [];
    }
}
