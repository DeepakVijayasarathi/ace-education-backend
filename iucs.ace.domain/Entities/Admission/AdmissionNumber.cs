using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Entities.Common;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.domain.Entities.Admission
{
    /// <summary>
    /// One per child, never reused. The unique indexes are the last line of defence against two
    /// admissions taking the same number at the same moment.
    /// </summary>
    [Index(nameof(ChildId), IsUnique = true)]
    [Index(nameof(Year), nameof(Sequence), IsUnique = true)]
    public class AdmissionNumber : AuditEntity
    {
        public Guid ChildId { get; set; }

        public int Year { get; set; }

        public int Sequence { get; set; }

        /// <summary>e.g. ACE-2026-0001</summary>
        [MaxLength(30)]
        public string Number { get; set; } = null!;
    }
}
