using System.ComponentModel.DataAnnotations;

namespace iucs.ace.application.Dto.Users
{
    /// <summary>One working period, India time. Day 0 = Sunday, times "HH:mm".</summary>
    public class WorkingHourDto
    {
        [Range(0, 6)]
        public int Day { get; set; }

        public string From { get; set; } = null!;

        public string To { get; set; } = null!;
    }

    /// <summary>What the Teacher Availability boxes need. No personal details.</summary>
    public class TeacherDetailSummaryDto
    {
        public Guid Id { get; set; }

        public Guid? TeacherProfileId { get; set; }

        public string FullName { get; set; } = null!;

        public List<WorkingHourDto> WorkingHours { get; set; } = [];
    }

    /// <summary>Admin only.</summary>
    public class TeacherPersonalDetailDto : TeacherDetailSummaryDto
    {
        public string Phone { get; set; } = null!;

        public string? GuardianName { get; set; }

        public string City { get; set; } = null!;

        public string PostalAddress { get; set; } = null!;

        /// <summary>Null when it can no longer be decrypted (the server's key changed).</summary>
        public string? AadhaarNumber { get; set; }

        public string AadhaarFileName { get; set; } = null!;

        public DateTime SubmittedAtUtc { get; set; }
    }

    public class SubmitTeacherDetailRequest
    {
        [Required, MaxLength(150)]
        public string FullName { get; set; } = null!;

        [Required, MaxLength(20)]
        public string Phone { get; set; } = null!;

        [MaxLength(150)]
        public string? GuardianName { get; set; }

        [Required, MaxLength(100)]
        public string City { get; set; } = null!;

        [Required, MaxLength(500)]
        public string PostalAddress { get; set; } = null!;

        [Required, MaxLength(20)]
        public string AadhaarNumber { get; set; } = null!;

        /// <summary>JSON list of <see cref="WorkingHourDto"/>; the form is sent as multipart because of the file.</summary>
        [Required, MaxLength(2000)]
        public string WorkingHours { get; set; } = null!;

        public bool Consent { get; set; }
    }

    public class UpdateTeacherDetailRequest
    {
        /// <summary>The teacher's login, or null to leave the form without one.</summary>
        public Guid? TeacherProfileId { get; set; }

        [Required]
        public List<WorkingHourDto> WorkingHours { get; set; } = [];
    }
}
