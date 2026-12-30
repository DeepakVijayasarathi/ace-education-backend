using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Entities.Admission;
using iucs.ace.domain.Entities.Common;
using iucs.ace.domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.domain.Entities.Marketing
{
    /// <summary>
    /// A marketing enquiry from the public website, a Meta lead ad or a WhatsApp message.
    /// It is scored on arrival and followed up until enrolled or lost.
    /// </summary>
    [Index(nameof(ExternalId), IsUnique = true)]
    public class Lead : AuditEntity
    {
        [MaxLength(100)]
        public string Name { get; set; } = null!;

        [MaxLength(30)]
        public string? Phone { get; set; }

        [MaxLength(120)]
        public string? Email { get; set; }

        [MaxLength(100)]
        public string? ChildName { get; set; }

        [MaxLength(30)]
        public string? ChildAge { get; set; }

        [MaxLength(60)]
        public string? City { get; set; }

        [MaxLength(60)]
        public string? Country { get; set; }

        [MaxLength(1000)]
        public string? Message { get; set; }

        [MaxLength(80)]
        public string? Interest { get; set; }

        /// <summary>"yes" or empty. Set by ad forms and by staff.</summary>
        public bool WantsCall { get; set; }

        /// <summary>Answer to the ad form's "ready to invest" question, when asked.</summary>
        [MaxLength(40)]
        public string? WillInvest { get; set; }

        /// <summary>direct, search, social, referral, meta, google_ads, whatsapp ...</summary>
        [MaxLength(30)]
        public string Source { get; set; } = "direct";

        [MaxLength(150)]
        public string? Campaign { get; set; }

        [MaxLength(150)]
        public string? Ad { get; set; }

        /// <summary>Meta lead id, so a redelivered webhook never creates a second lead.</summary>
        [MaxLength(64)]
        public string? ExternalId { get; set; }

        [MaxLength(200)]
        public string? LandingPage { get; set; }

        [MaxLength(200)]
        public string? Page { get; set; }

        [MaxLength(200)]
        public string? Referrer { get; set; }

        public int Score { get; set; }

        public LeadStatus Status { get; set; } = LeadStatus.New;

        public DateOnly? FollowUpOn { get; set; }

        /// <summary>Group names joined with "; ", such as "Grammar; Public speaking".</summary>
        [MaxLength(500)]
        public string? Groups { get; set; }

        /// <summary>Room for staff notes and a long WhatsApp chat.</summary>
        public const int NotesMaxLength = 20000;

        [MaxLength(NotesMaxLength)]
        public string? Notes { get; set; }

        /// <summary>The latest demo booked for this enquiry, however it was booked. It drives the stage from then on.</summary>
        public Guid? DemoBookingId { get; set; }

        public DemoBooking? DemoBooking { get; set; }

        /// <summary>The enrolled family whose referral link brought this enquiry in.</summary>
        public Guid? ReferrerParentProfileId { get; set; }

        /// <summary>Cashback actually given to that family, once it has been.</summary>
        public decimal? ReferralCashback { get; set; }

        public DateTime? ReferralPaidAtUtc { get; set; }
    }
}
