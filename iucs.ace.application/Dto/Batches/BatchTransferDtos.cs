using System.ComponentModel.DataAnnotations;

namespace iucs.ace.application.Dto.Batches
{
    public class TransferStudentRequest
    {
        [Required]
        public Guid ChildId { get; set; }

        [Required]
        public Guid FromBatchId { get; set; }

        [Required]
        public Guid ToBatchId { get; set; }

        [Required, MaxLength(500)]
        public string Reason { get; set; } = null!;

        /// <summary>Also cancel the old batch's upcoming classes if this leaves it with no students.</summary>
        public bool CancelSourceSessionsIfEmpty { get; set; }
    }

    public class BatchTransferDto
    {
        public Guid Id { get; set; }

        public Guid ChildId { get; set; }

        public string ChildName { get; set; } = null!;

        public Guid FromBatchId { get; set; }

        public string FromBatchName { get; set; } = null!;

        public Guid ToBatchId { get; set; }

        public string ToBatchName { get; set; } = null!;

        public string Reason { get; set; } = null!;

        public string? TransferredBy { get; set; }

        public DateTime TransferredAtUtc { get; set; }

        /// <summary>Things staff should follow up on; only filled in on the response to a transfer.</summary>
        public List<string> Warnings { get; set; } = [];
    }
}
