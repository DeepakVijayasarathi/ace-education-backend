using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Common;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.domain.Entities.Users
{
    [Index(nameof(UserId), IsUnique = true)]
    public class TeacherProfile : BaseEntity
    {
        public Guid UserId { get; set; }

        public User User { get; set; } = null!;

        [MaxLength(1000)]
        public string? Bio { get; set; }

        [MaxLength(200)]
        public string? Specialization { get; set; }

        /// <summary>Primary department; null when the teacher works across departments.</summary>
        public Guid? DepartmentId { get; set; }

        public Department? Department { get; set; }
    }
}
