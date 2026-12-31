using iucs.ace.domain.Entities.Common;
using iucs.ace.domain.Entities.Users;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.domain.Entities.Resources
{
    /// <summary>
    /// Admin-controlled grant that makes a resource visible on a parent's dashboard.
    /// </summary>
    [Index(nameof(ResourceId), nameof(StudentProfileId), IsUnique = true)]
    public class ResourceAccess : BaseEntity
    {
        public Guid ResourceId { get; set; }

        public Resource Resource { get; set; } = null!;

        public Guid StudentProfileId { get; set; }

        public StudentProfile StudentProfile { get; set; } = null!;

        public bool VisibleOnDashboard { get; set; } = true;

        public Guid? GrantedBy { get; set; }
    }
}
