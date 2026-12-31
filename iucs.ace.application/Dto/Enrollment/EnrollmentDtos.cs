using System.ComponentModel.DataAnnotations;
using iucs.ace.application.Dto.Users;
using iucs.ace.domain.Enums;

namespace iucs.ace.application.Dto.Enrollment
{
    public class EnrollmentFormDto
    {
        public Guid Id { get; set; }

        /// <summary>Null until the form is approved and a Student account is created for it.</summary>
        public Guid? StudentProfileId { get; set; }

        public string ParentName { get; set; } = null!;

        public string? ParentEmail { get; set; }

        /// <summary>The guardian's phone as given at submission.</summary>
        public string? ParentPhone { get; set; }

        public Guid? ChildId { get; set; }

        /// <summary>Client-defined fields as a JSON document (see docs/ENROLLMENT_FORM_FIELDS.md).</summary>
        public string FormDataJson { get; set; } = "{}";

        public EnrollmentFormStatus Status { get; set; }

        public DateTime? SubmittedAtUtc { get; set; }

        public DateTime? ReviewedAtUtc { get; set; }

        /// <summary>The Student ID the family signs in with; set only on the approval that created it.</summary>
        public string? StudentLoginId { get; set; }

        /// <summary>Whether the login was sent on the chosen channel; null when none was chosen.</summary>
        public bool? CredentialsSent { get; set; }

        /// <summary>Why sending failed, so admission can fix it and resend from Users.</summary>
        public string? CredentialsError { get; set; }
    }

    /// <summary>Staff corrections before approval. Contacts left blank keep what the family gave.</summary>
    public class UpdateEnrollmentFormRequest
    {
        [Required]
        public string FormDataJson { get; set; } = null!;

        [MaxLength(200)]
        public string? GuardianName { get; set; }

        [MaxLength(256)]
        public string? GuardianEmail { get; set; }

        [MaxLength(20)]
        public string? GuardianPhone { get; set; }
    }

    public class SubmitEnrollmentFormRequest
    {
        /// <summary>Answers keyed by field id; the schema is client-configurable so no fixed columns.</summary>
        [Required]
        public string FormDataJson { get; set; } = null!;

        /// <summary>The guardian's name, given with this public, unauthenticated submission.</summary>
        [Required]
        [MaxLength(200)]
        public string GuardianName { get; set; } = null!;

        /// <summary>At least one of email/phone is required so admission can reach the family
        /// and, on approval, deliver the new student's login.</summary>
        [MaxLength(256)]
        public string? GuardianEmail { get; set; }

        [MaxLength(20)]
        public string? GuardianPhone { get; set; }

        /// <summary>
        /// The sent-back (Rejected) form being corrected. There is no login to check ownership
        /// against pre-approval, so knowing this form's id is itself the proof -- the same id the
        /// original Submit response returned. Null means a brand new submission.
        /// </summary>
        public Guid? FormId { get; set; }
    }

    public class ReviewEnrollmentFormRequest
    {
        [Required]
        public bool Approve { get; set; }

        /// <summary>On approval a Child record is created from these values.</summary>
        [MaxLength(100)]
        public string? ChildFirstName { get; set; }

        [MaxLength(100)]
        public string? ChildLastName { get; set; }

        public DateOnly? ChildDateOfBirth { get; set; }

        /// <summary>
        /// Billing plan to start the child on the moment the approval lands: a subscription
        /// is created and its first invoice issued immediately, so the amount appears on the
        /// parent's Payments &amp; Billing without any further admin step. Null approves
        /// without billing (a plan can still be assigned later from Packages).
        /// </summary>
        public Guid? PackagePlanId { get; set; }

        /// <summary>Agreed per-cycle amount replacing the plan's listed price; null = plan price.</summary>
        [Range(0, 10000000)]
        public decimal? PackagePlanPriceOverride { get; set; }

        /// <summary>
        /// Batch to place the child in the moment the approval lands, so the new student
        /// already has a roster/schedule instead of sitting unplaced until someone visits
        /// Batches separately. Null approves without a batch (one can still be assigned
        /// later from Batches &gt; Assign Students).
        /// </summary>
        public Guid? BatchId { get; set; }

        /// <summary>
        /// Channel to deliver the new student's login + PIN on, admission's own choice. Null
        /// approves without sending anything yet — the account still exists, and "Resend
        /// credentials" on Users can send it later.
        /// </summary>
        public CredentialChannel? CredentialChannel { get; set; }
    }

    public class ChildDto
    {
        public Guid Id { get; set; }

        public Guid StudentProfileId { get; set; }

        public string FirstName { get; set; } = null!;

        public string LastName { get; set; } = null!;

        public DateOnly? DateOfBirth { get; set; }

        public string? AcademicLevel { get; set; }

        public bool IsActive { get; set; }
    }

    /// <summary>Admin students-directory row: a child with its parent and (if enrolled) course resolved.</summary>
    public class StudentDto
    {
        public Guid Id { get; set; }

        /// <summary>The owning student profile — needed to start a subscription for this child.</summary>
        public Guid StudentProfileId { get; set; }

        /// <summary>The student's own login account id (User.Id) — this is what credential actions
        /// (resend credentials, reset PIN, view/hard-delete the account) on the Users → Students
        /// tab act on, since the child record itself (Id above) has no login of its own.</summary>
        public Guid StudentUserId { get; set; }

        /// <summary>What the student types to sign in (their Student ID, or a real email on older accounts).</summary>
        public string LoginId { get; set; } = string.Empty;

        public string FullName { get; set; } = null!;

        public int? Age { get; set; }

        public string? AcademicLevel { get; set; }

        /// <summary>The guardian's name on file — contact info, not a second login.</summary>
        public string GuardianName { get; set; } = null!;

        public string? CourseName { get; set; }

        /// <summary>The student account's own login status (Active/Suspended/…).</summary>
        public UserStatus Status { get; set; }

        /// <summary>True when a system-issued PIN is stored (encrypted) and an admin can view it.</summary>
        public bool PinViewable { get; set; }

        /// <summary>Relationship Manager's special enrolment notes, shown on the child profile.</summary>
        public string? RmNotes { get; set; }

        public bool IsActive { get; set; }

        /// <summary>Sum of AmountPaid across this child's Paid invoices. Zero means nothing was
        /// ever collected for them — deleting them needs no refund conversation. A positive
        /// value is surfaced as a warning before delete/withdraw, since removing the record
        /// does not itself refund anything; that stays a manual step in Billing &amp; Finance.</summary>
        public decimal PaidInvoiceTotal { get; set; }

        /// <summary>What the parent filled in from the portal (preferred days/times, start date, school…);
        /// null until they have, so staff can see who still owes the centre their schedule.</summary>
        public ChildSchedulePreferenceDto? SchedulePreference { get; set; }
    }

    public class UpdateChildNotesRequest
    {
        [MaxLength(2000)]
        public string? Notes { get; set; }
    }
}
