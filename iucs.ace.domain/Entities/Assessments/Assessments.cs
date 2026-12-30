using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Common;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.domain.Entities.Assessments
{
    // Children and class sessions are referenced by id only (no navigation, so no foreign key):
    // the parent/student hard delete in UserDeletionService must not be blocked by these rows.

    /// <summary>One step of the grading scale: this grade applies from MinPercent upwards.</summary>
    public class GradeBand : AuditEntity
    {
        public int MinPercent { get; set; }

        [MaxLength(10)]
        public string Grade { get; set; } = null!;
    }

    /// <summary>A test or exam scheduled for one batch.</summary>
    [Index(nameof(BatchId), nameof(ScheduledOn))]
    public class Exam : AuditEntity
    {
        public Guid BatchId { get; set; }

        public Batch Batch { get; set; } = null!;

        [MaxLength(150)]
        public string Title { get; set; } = null!;

        public DateOnly ScheduledOn { get; set; }

        /// <summary>Time of day in the batch's own zone; null when not fixed.</summary>
        public TimeOnly? StartTime { get; set; }

        public int MaxMarks { get; set; }

        [MaxLength(2000)]
        public string? Syllabus { get; set; }

        /// <summary>Parents see marks only once this is set.</summary>
        public DateTime? PublishedAtUtc { get; set; }
    }

    [Index(nameof(ExamId), nameof(ChildId), IsUnique = true)]
    [Index(nameof(ChildId))]
    public class ExamMark : AuditEntity
    {
        public Guid ExamId { get; set; }

        public Exam Exam { get; set; } = null!;

        public Guid ChildId { get; set; }

        /// <summary>Null only when the child was absent.</summary>
        public decimal? Marks { get; set; }

        public bool Absent { get; set; }

        [MaxLength(500)]
        public string? Remarks { get; set; }
    }

    [Index(nameof(Code), IsUnique = true)]
    [Index(nameof(ChildId))]
    public class Certificate : AuditEntity
    {
        public Guid ChildId { get; set; }

        public Guid BatchId { get; set; }

        /// <summary>Random public verification code.</summary>
        [MaxLength(16)]
        public string Code { get; set; } = null!;

        // Names are copied at issue time so a certificate never changes afterwards.
        [MaxLength(201)]
        public string ChildName { get; set; } = null!;

        [MaxLength(200)]
        public string CourseName { get; set; } = null!;

        [MaxLength(150)]
        public string Title { get; set; } = null!;

        public DateOnly IssuedOn { get; set; }

        public DateTime? RevokedAtUtc { get; set; }
    }

    /// <summary>A teacher's plan for one class of a batch.</summary>
    [Index(nameof(BatchId), nameof(LessonDate))]
    public class LessonPlan : AuditEntity
    {
        public Guid BatchId { get; set; }

        public Batch Batch { get; set; } = null!;

        public Guid? ClassSessionId { get; set; }

        /// <summary>Curriculum level the class works on, if the course has levels.</summary>
        public Guid? LevelId { get; set; }

        public DateOnly LessonDate { get; set; }

        [MaxLength(150)]
        public string Title { get; set; } = null!;

        [MaxLength(2000)]
        public string? Objectives { get; set; }

        [MaxLength(4000)]
        public string? Activities { get; set; }

        [MaxLength(2000)]
        public string? Materials { get; set; }

        [MaxLength(2000)]
        public string? Homework { get; set; }
    }
}
