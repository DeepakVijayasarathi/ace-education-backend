using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Entities.Common;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.domain.Entities.Users
{
    public enum StaffAttendanceStatus
    {
        Present,
        Absent,
        HalfDay,
        Leave
    }

    /// <summary>One staff member's attendance for one day, marked by an admin.</summary>
    [Index(nameof(UserId), nameof(Date), IsUnique = true)]
    [Index(nameof(Date))]
    public class StaffAttendance : AuditEntity
    {
        /// <summary>Plain reference (no FK) so removing a user is never blocked by attendance.</summary>
        public Guid UserId { get; set; }

        public DateOnly Date { get; set; }

        public StaffAttendanceStatus Status { get; set; }

        [MaxLength(500)]
        public string? Note { get; set; }
    }
}
