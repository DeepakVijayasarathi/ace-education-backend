using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Enums;

namespace iucs.ace.application.Dto.Batches
{
    public class UpdateBatchStatusRequest
    {
        [Required]
        public BatchStatus Status { get; set; }
    }
}
