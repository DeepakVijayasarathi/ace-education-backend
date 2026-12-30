using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Entities.Users;

namespace iucs.ace.application.Dto.Users
{
    public class StaffAttendanceMark
    {
        [Required]
        public Guid UserId { get; set; }

        public StaffAttendanceStatus Status { get; set; }

        [MaxLength(500)]
        public string? Note { get; set; }
    }

    public class SaveStaffAttendanceRequest
    {
        [Required]
        public DateOnly Date { get; set; }

        [Required]
        public List<StaffAttendanceMark> Marks { get; set; } = [];
    }

    public class StaffAttendanceDayRowDto
    {
        public Guid UserId { get; set; }
        public string Name { get; set; } = null!;
        public string Role { get; set; } = null!;
        public StaffAttendanceStatus? Status { get; set; }
        public string? Note { get; set; }
    }

    public class StaffAttendanceSummaryRowDto
    {
        public Guid UserId { get; set; }
        public string Name { get; set; } = null!;
        public string Role { get; set; } = null!;
        public int Present { get; set; }
        public int Absent { get; set; }
        public int HalfDay { get; set; }
        public int Leave { get; set; }
    }

    public class MyAttendanceDayDto
    {
        public DateOnly Date { get; set; }
        public StaffAttendanceStatus Status { get; set; }
        public string? Note { get; set; }
    }
}
