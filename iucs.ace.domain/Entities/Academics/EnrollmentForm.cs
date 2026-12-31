using iucs.ace.domain.Entities.Admission;
using iucs.ace.domain.Entities.Common;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.domain.Entities.Academics
{
    /// <summary>
    /// Mandatory first-login child enrollment form. Field list will be supplied by the
    /// client (open item in the sprint plan), so answers are stored as a JSON document
    /// rather than fixed columns. Admin can view/edit/approve/download submissions.
    /// </summary>
    [Index(nameof(DemoBookingId), IsUnique = true)]
    // The Admission review queue (ListAsync) filters on this directly.
    [Index(nameof(Status))]
    public class EnrollmentForm : AuditEntity
    {
        /// <summary>
        /// Null until approval: submission is public and unauthenticated, so there is no
        /// Student account yet to own this form. Approval creates one and fills this in.
        /// </summary>
        public Guid? StudentProfileId { get; set; }

        public StudentProfile? StudentProfile { get; set; }

        /// <summary>The guardian's name, phone and email as given at submission — the only
        /// contact ACE has for this family until approval creates the student's own login.</summary>
        [System.ComponentModel.DataAnnotations.MaxLength(200)]
        public string? GuardianName { get; set; }

        [System.ComponentModel.DataAnnotations.MaxLength(256)]
        public string? GuardianEmail { get; set; }

        [System.ComponentModel.DataAnnotations.MaxLength(20)]
        public string? GuardianPhone { get; set; }

        /// <summary>Null until the form is approved and the child record is created/linked.</summary>
        public Guid? ChildId { get; set; }

        public Child? Child { get; set; }

        /// <summary>
        /// The demo booking (if any) whose parent email matched this form's parent at
        /// submission time — closes the admissions traceability loop: approving this form
        /// auto-marks that DemoBooking Enrolled instead of leaving conversion tracking as a
        /// disconnected, manually-set label with nothing behind it.
        /// </summary>
        public Guid? DemoBookingId { get; set; }

        public DemoBooking? DemoBooking { get; set; }

        public string FormDataJson { get; set; } = "{}";

        public EnrollmentFormStatus Status { get; set; } = EnrollmentFormStatus.Pending;

        public DateTime? SubmittedAtUtc { get; set; }

        public Guid? ReviewedBy { get; set; }

        public DateTime? ReviewedAtUtc { get; set; }
    }
}
