using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Entities.Common;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.domain.Entities.Academics
{
    /// <summary>
    /// One move of a child from a batch to another, with the reason. Batch names are kept as they
    /// were (no foreign keys) so the history still reads after a batch is renamed or deleted.
    /// Who and when are the row's own CreatedBy/CreatedAtUtc.
    /// </summary>
    [Index(nameof(ChildId))]
    public class BatchTransfer : AuditEntity
    {
        public Guid ChildId { get; set; }

        public Guid FromBatchId { get; set; }

        [MaxLength(150)]
        public string FromBatchName { get; set; } = null!;

        public Guid ToBatchId { get; set; }

        [MaxLength(150)]
        public string ToBatchName { get; set; } = null!;

        [MaxLength(500)]
        public string Reason { get; set; } = null!;
    }
}
