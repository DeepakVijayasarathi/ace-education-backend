using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Entities.Common;
using iucs.ace.domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.domain.Entities.Users
{
    /// <summary>
    /// Academic/profile record for a student. One per <see cref="StudentProfile"/> (the unique
    /// index below), so one per login — a family with several enrolled children has one of
    /// these, and one login, per child, not one shared account for all of them.
    /// </summary>
    [Index(nameof(StudentProfileId), IsUnique = true)]
    public class Child : AuditEntity
    {
        public Guid StudentProfileId { get; set; }

        public StudentProfile StudentProfile { get; set; } = null!;

        [MaxLength(100)]
        public string FirstName { get; set; } = null!;

        [MaxLength(100)]
        public string LastName { get; set; } = null!;

        public DateOnly? DateOfBirth { get; set; }

        public Gender? Gender { get; set; }

        /// <summary>Current academic level, seeded from demo feedback and updated over time.</summary>
        [MaxLength(100)]
        public string? AcademicLevel { get; set; }

        /// <summary>
        /// Special enrolment notes from the Relationship Manager, surfaced on the child's
        /// profile (e.g. "enrolled during discount window; services start after 4 months").
        /// </summary>
        [MaxLength(2000)]
        public string? RmNotes { get; set; }

        public bool IsActive { get; set; } = true;
    }
}
