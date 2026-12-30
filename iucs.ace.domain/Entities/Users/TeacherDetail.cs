using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Entities.Common;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.domain.Entities.Users
{
    /// <summary>
    /// What a teacher fills in on the academy's private form link. Can arrive before the teacher
    /// has a login, so the link to a profile is optional and added later.
    /// </summary>
    [Index(nameof(TeacherProfileId))]
    [Index(nameof(Phone))]
    public class TeacherDetail : AuditEntity
    {
        public Guid? TeacherProfileId { get; set; }

        public TeacherProfile? TeacherProfile { get; set; }

        [MaxLength(150)]
        public string FullName { get; set; } = null!;

        /// <summary>Digits only, as ParentLogin.NormalizePhone gives.</summary>
        [MaxLength(20)]
        public string Phone { get; set; } = null!;

        /// <summary>Husband's or father's name; the teacher may leave it out.</summary>
        [MaxLength(150)]
        public string? GuardianName { get; set; }

        [MaxLength(100)]
        public string City { get; set; } = null!;

        [MaxLength(500)]
        public string PostalAddress { get; set; } = null!;

        /// <summary>Encrypted; only an Admin request ever decrypts it.</summary>
        [MaxLength(200)]
        public string AadhaarCipher { get; set; } = null!;

        [MaxLength(500)]
        public string AadhaarFileKey { get; set; } = null!;

        [MaxLength(200)]
        public string AadhaarFileName { get; set; } = null!;

        [MaxLength(100)]
        public string AadhaarContentType { get; set; } = null!;

        /// <summary>JSON list of { day, from, to }, India time.</summary>
        [MaxLength(2000)]
        public string WorkingHoursJson { get; set; } = "[]";

        /// <summary>When the teacher agreed to the academy keeping these details.</summary>
        public DateTime ConsentAtUtc { get; set; }
    }
}
