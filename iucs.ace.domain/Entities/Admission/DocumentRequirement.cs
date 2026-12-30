using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Entities.Common;

namespace iucs.ace.domain.Entities.Admission
{
    /// <summary>A document the school asks every student for, e.g. "Birth certificate".</summary>
    public class DocumentRequirement : AuditEntity
    {
        [MaxLength(150)]
        public string Name { get; set; } = null!;

        [MaxLength(500)]
        public string? Description { get; set; }

        public bool IsMandatory { get; set; } = true;

        public bool IsActive { get; set; } = true;

        /// <summary>The verified image uploaded against this item is printed on the student ID card.</summary>
        public bool IsStudentPhoto { get; set; }

        public int SortOrder { get; set; }
    }
}
