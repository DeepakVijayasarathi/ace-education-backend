using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Entities.Common;
using iucs.ace.domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.domain.Entities.Users
{
    /// <summary>A child who has passed out or left. One live row per child; rejoining removes it.</summary>
    [Index(nameof(ChildId), IsUnique = true)]
    public class AlumniRecord : AuditEntity
    {
        public Guid ChildId { get; set; }

        public AlumniStatus Status { get; set; }

        public DateOnly LeftOn { get; set; }

        [MaxLength(1000)]
        public string? Notes { get; set; }

        /// <summary>Course(s) and batch(es) the child was in when they left.</summary>
        [MaxLength(500)]
        public string? LastCourses { get; set; }

        [MaxLength(500)]
        public string? LastBatches { get; set; }
    }
}
