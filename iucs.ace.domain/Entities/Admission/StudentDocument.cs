using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Entities.Common;
using iucs.ace.domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.domain.Entities.Admission
{
    /// <summary>
    /// The file currently held for one child against one <see cref="DocumentRequirement"/>.
    /// Uploading again soft-deletes the previous row, so there is one live row per pair.
    /// </summary>
    [Index(nameof(ChildId), nameof(RequirementId))]
    public class StudentDocument : AuditEntity
    {
        public Guid ChildId { get; set; }

        public Guid RequirementId { get; set; }

        /// <summary>Key in IFileStorage; never sent to a browser.</summary>
        [MaxLength(300)]
        public string FileKey { get; set; } = null!;

        [MaxLength(200)]
        public string OriginalFileName { get; set; } = null!;

        [MaxLength(100)]
        public string ContentType { get; set; } = null!;

        public long SizeBytes { get; set; }

        public StudentDocumentStatus Status { get; set; } = StudentDocumentStatus.Pending;

        [MaxLength(500)]
        public string? RejectionReason { get; set; }

        public DateTime? ReviewedAtUtc { get; set; }
    }
}
