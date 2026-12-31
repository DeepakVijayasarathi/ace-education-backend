using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Entities.Marketing;
using iucs.ace.domain.Enums;

namespace iucs.ace.application.Dto.Marketing
{
    public class LeadDto
    {
        public Guid Id { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        /// <summary>The last change by anyone, or the arrival when there was none. Send it back with an edit.</summary>
        public DateTime UpdatedAtUtc { get; set; }
        public string Name { get; set; } = null!;
        public string? Phone { get; set; }
        public string? Email { get; set; }
        public string? ChildName { get; set; }
        public string? ChildAge { get; set; }
        public string? City { get; set; }
        public string? Country { get; set; }
        public string? Message { get; set; }
        public string? Interest { get; set; }
        public string Source { get; set; } = null!;
        public string? Campaign { get; set; }
        public string? Ad { get; set; }
        public string? LandingPage { get; set; }
        public string? Page { get; set; }
        public string? Referrer { get; set; }
        public int Score { get; set; }
        public string Tier { get; set; } = null!;
        public IReadOnlyList<string> Reasons { get; set; } = [];
        public LeadStatus Status { get; set; }
        public DateOnly? FollowUpOn { get; set; }
        public string? Notes { get; set; }
        public IReadOnlyList<string> Groups { get; set; } = [];
        public Guid? DemoBookingId { get; set; }
        public DateTime? DemoAtUtc { get; set; }
        /// <summary>Where the booked demo is in the admission funnel; null when no demo is booked.</summary>
        public ConversionStatus? DemoStage { get; set; }
    }

    /// <summary>The public website enquiry form. "Website" is a honeypot that people never see.</summary>
    public class PublicLeadRequest
    {
        [Required, MaxLength(100)] public string Name { get; set; } = null!;
        [MaxLength(30)] public string? Phone { get; set; }
        [MaxLength(120), EmailAddress] public string? Email { get; set; }
        [MaxLength(100)] public string? ChildName { get; set; }
        [MaxLength(30)] public string? ChildAge { get; set; }
        [MaxLength(60)] public string? City { get; set; }
        [MaxLength(60)] public string? Country { get; set; }
        [MaxLength(1000)] public string? Message { get; set; }
        [MaxLength(80)] public string? Interest { get; set; }
        [MaxLength(200)] public string? Page { get; set; }
        [MaxLength(200)] public string? LandingPage { get; set; }
        [MaxLength(500)] public string? Referrer { get; set; }
        [MaxLength(60)] public string? Medium { get; set; }
        [MaxLength(150)] public string? Campaign { get; set; }
        [MaxLength(200)] public string? Website { get; set; }
        [MaxLength(12)] public string? ReferralCode { get; set; }
    }

    public class ReferralDto
    {
        public Guid LeadId { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public string Name { get; set; } = null!;
        /// <summary>The referring family; null on the parent's own list.</summary>
        public string? ReferrerName { get; set; }
        /// <summary>Waiting, Earned, Paid or NotJoined.</summary>
        public string Status { get; set; } = null!;
        public decimal? Cashback { get; set; }
    }

    public class MyReferralsDto
    {
        public string Code { get; set; } = null!;
        public decimal CashbackPerJoin { get; set; }
        public List<ReferralDto> Referrals { get; set; } = [];
    }

    public class PayReferralRequest
    {
        [Range(1, 1_000_000)] public decimal Amount { get; set; }
    }

    /// <summary>A parent who messaged on WhatsApp directly, typed in by staff.</summary>
    public class ManualLeadRequest
    {
        [Required, MaxLength(100)] public string Name { get; set; } = null!;
        [Required, MaxLength(30)] public string Phone { get; set; } = null!;
        [MaxLength(100)] public string? ChildName { get; set; }
        [MaxLength(30)] public string? ChildAge { get; set; }
        [MaxLength(80)] public string? Interest { get; set; }
        [MaxLength(60)] public string? Country { get; set; }
        [MaxLength(1000)] public string? Message { get; set; }
        public bool WantsCall { get; set; }
        public DateOnly? FollowUpOn { get; set; }
        public List<string>? Groups { get; set; }
    }

    /// <summary>A 30-minute demo booked by staff from a lead; no teacher means the first free one.</summary>
    public class BookLeadDemoRequest
    {
        [Required, MaxLength(100)] public string ChildName { get; set; } = null!;
        [Range(1, 18)] public int? ChildAge { get; set; }
        public Guid? DepartmentId { get; set; }
        public Guid? TeacherProfileId { get; set; }
        [Required] public DateTime StartAtUtc { get; set; }
    }

    public class SendLeadMessageRequest
    {
        [Required]
        [MaxLength(1000)]
        public string Text { get; set; } = null!;
    }

    /// <summary>Replaces the follow-up fields of a lead. A null date clears the follow-up.</summary>
    public class UpdateLeadRequest
    {
        public LeadStatus Status { get; set; }
        public DateOnly? FollowUpOn { get; set; }
        [MaxLength(Lead.NotesMaxLength)] public string? Notes { get; set; }

        /// <summary>The lead's UpdatedAtUtc as last read: the edit is refused if it changed since. Null skips the check.</summary>
        public DateTime? UpdatedAtUtc { get; set; }

        /// <summary>Null leaves the groups as they are.</summary>
        public List<string>? Groups { get; set; }
    }

    /// <summary>Puts many leads in one group, or takes them out of it.</summary>
    public class AssignLeadGroupRequest
    {
        [Required, MinLength(1), MaxLength(10000)] public List<Guid> LeadIds { get; set; } = [];
        [Required, MaxLength(100)] public string Group { get; set; } = null!;

        /// <summary>True takes the leads out of the group.</summary>
        public bool Remove { get; set; }
    }

    public class DeleteLeadsRequest
    {
        [Required, MinLength(1), MaxLength(10000)] public List<Guid> LeadIds { get; set; } = [];
    }

    /// <summary>Full counts leads that already have too many groups to take one more.</summary>
    public record AssignLeadGroupResult(int Changed, int Full);
}
