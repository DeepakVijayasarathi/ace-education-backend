using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Entities.Common;
using iucs.ace.domain.Entities.Users;

namespace iucs.ace.domain.Entities.Academics
{
    /// <summary>One step of a course, in the order children move through them.</summary>
    public class CurriculumLevel : AuditEntity
    {
        public Guid CourseId { get; set; }

        public Course Course { get; set; } = null!;

        [MaxLength(100)]
        public string Name { get; set; } = null!;

        public int SortOrder { get; set; }

        /// <summary>Books and materials, one per line.</summary>
        [MaxLength(2000)]
        public string? Books { get; set; }

        /// <summary>What a child should manage before moving up.</summary>
        [MaxLength(2000)]
        public string? Goals { get; set; }
    }

    /// <summary>A child's result on one level. Passing it is what moves the child to the next.</summary>
    public class LevelAssessment : AuditEntity
    {
        public Guid ChildId { get; set; }

        public Child Child { get; set; } = null!;

        public Guid LevelId { get; set; }

        public CurriculumLevel Level { get; set; } = null!;

        public DateOnly TakenOn { get; set; }

        /// <summary>Out of 100.</summary>
        public int Score { get; set; }

        public bool Passed { get; set; }

        [MaxLength(1000)]
        public string? Remarks { get; set; }
    }
}
