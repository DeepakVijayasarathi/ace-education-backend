using iucs.ace.domain.Entities.Common;
using iucs.ace.domain.Entities.Users;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.domain.Entities.Resources
{
    /// <summary>
    /// Shares a whole folder (and every subfolder and file under it) with one parent. A parent
    /// can hold any number of these and a folder can be shared with any number of parents.
    /// Created and removed only by staff with Content Access edit rights (Admin / RM).
    /// </summary>
    [Index(nameof(FolderId), nameof(StudentProfileId), IsUnique = true)]
    public class ResourceFolderAccess : BaseEntity
    {
        public Guid FolderId { get; set; }

        public ResourceFolder Folder { get; set; } = null!;

        public Guid StudentProfileId { get; set; }

        public StudentProfile StudentProfile { get; set; } = null!;

        public Guid? GrantedBy { get; set; }
    }
}
