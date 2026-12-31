using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Entities.Billing;
using iucs.ace.domain.Entities.Common;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.domain.Entities.Users
{
    /// <summary>
    /// Student-specific state. Each enrolled student has their own login (one Student
    /// account per child, created when admission approves their enrollment form), with
    /// the guardian's contact details kept here for delivering credentials and notices.
    /// </summary>
    [Index(nameof(UserId), IsUnique = true)]
    public class StudentProfile : BaseEntity
    {
        public Guid UserId { get; set; }

        /// <summary>Goes into this family's share link; made the first time they open the referral page.</summary>
        [System.ComponentModel.DataAnnotations.MaxLength(12)]
        public string? ReferralCode { get; set; }

        public User User { get; set; } = null!;

        [MaxLength(500)]
        public string? Address { get; set; }

        /// <summary>The guardian's name, for display and for credential-delivery messages.</summary>
        [MaxLength(200)]
        public string? GuardianName { get; set; }

        /// <summary>
        /// The guardian's real, deliverable email — distinct from the student's own
        /// <see cref="User.Email"/>, which is a system-generated login key, not an address
        /// anything can be mailed to.
        /// </summary>
        [MaxLength(256)]
        public string? GuardianEmail { get; set; }

        /// <summary>
        /// The guardian's phone, also mirrored onto <see cref="User.Phone"/> so the existing
        /// WhatsApp/SMS credential-delivery paths (keyed off User.Phone) need no change.
        /// </summary>
        [MaxLength(20)]
        public string? GuardianPhone { get; set; }

        /// <summary>Dashboard access is blocked until the mandatory first-login enrollment form is completed.</summary>
        public bool EnrollmentFormCompleted { get; set; }

        /// <summary>
        /// When this family accepted the Terms and Conditions. Asked once, at the student's
        /// first payment (the /pay page or Pay Now), and never again -- client decision 2026-09-26.
        /// </summary>
        public DateTime? TermsAcceptedAtUtc { get; set; }

        /// <summary>
        /// Optional admin override pinning this student's payments to a specific
        /// department payment account; null routes by the invoice's own department.
        /// </summary>
        public Guid? PaymentAccountId { get; set; }

        public PaymentAccount? PaymentAccount { get; set; }

        /// <summary>
        /// Exactly one per student (see the unique index on <see cref="Child.StudentProfileId"/>)
        /// — one login per enrolled child, not a family of several under one account.
        /// </summary>
        public Child? Child { get; set; }
    }
}
