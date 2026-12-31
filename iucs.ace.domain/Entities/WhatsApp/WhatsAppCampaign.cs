using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Common;
using iucs.ace.domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.domain.Entities.WhatsApp
{
    /// <summary>A template message sent once to an audience, or an automation that sends it on an event.</summary>
    public class WhatsAppCampaign : AuditEntity
    {
        [MaxLength(100)]
        public string Name { get; set; } = null!;

        public WhatsAppCampaignTrigger Trigger { get; set; }

        public WhatsAppCampaignStatus Status { get; set; }

        [MaxLength(512)]
        public string TemplateName { get; set; } = null!;

        [MaxLength(20)]
        public string TemplateLanguage { get; set; } = null!;

        /// <summary>The template's text when the campaign was made, for showing what was sent.</summary>
        [MaxLength(2000)]
        public string TemplateBody { get; set; } = null!;

        /// <summary>Template variable name to its value: fixed text, or a {token} filled in per person.</summary>
        [MaxLength(4000)]
        public string VariablesJson { get; set; } = "{}";

        /// <summary>Only for a single send.</summary>
        public WhatsAppAudience? Audience { get; set; }

        public Guid? BatchId { get; set; }

        public Batch? Batch { get; set; }

        /// <summary>Narrows a Leads audience; null means every lead that is not enrolled or lost.</summary>
        public LeadStatus? LeadStatus { get; set; }

        /// <summary>Only leads in these groups (one or more, joined with "; "); null means any.</summary>
        [MaxLength(500)]
        public string? LeadGroup { get; set; }

        /// <summary>Hours after the enquiry, days before the due date, or hours before the class.</summary>
        public int Offset { get; set; }

        /// <summary>The template's first button means Yes and starts the short details form.</summary>
        public bool AsksDetails { get; set; }

        /// <summary>People blocked by Meta's per-person limit on offers get one more try a day later.</summary>
        public bool AutoRetry { get; set; }

        public DateTime? ScheduledAtUtc { get; set; }

        /// <summary>When the automation was last switched on. Enquiries from before that are left alone.</summary>
        public DateTime? ActivatedAtUtc { get; set; }

        /// <summary>Set after an account-level failure (bad token, no payment method, Meta busy).</summary>
        public DateTime? RetryAfterUtc { get; set; }

        [MaxLength(500)]
        public string? LastError { get; set; }

        public ICollection<WhatsAppCampaignMessage> Messages { get; set; } = new List<WhatsAppCampaignMessage>();

        /// <summary>
        /// Set when the audience was too big for one campaign and got split automatically: this
        /// campaign only sends to the share of the audience whose number's stable hash falls in this slot
        /// of <see cref="ShardCount"/>, so every split campaign re-queries the same filter at its
        /// own scheduled time without anyone getting the message twice.
        /// </summary>
        public int? ShardIndex { get; set; }

        public int? ShardCount { get; set; }
    }

    /// <summary>One person's message. The unique key is what stops anyone getting the same one twice.</summary>
    [Index(nameof(CampaignId), nameof(DedupeKey), IsUnique = true)]
    [Index(nameof(Status), nameof(CreatedAtUtc))]
    [Index(nameof(ProviderMessageId))]
    public class WhatsAppCampaignMessage : BaseEntity
    {
        public Guid CampaignId { get; set; }

        public WhatsAppCampaign Campaign { get; set; } = null!;

        [MaxLength(120)]
        public string DedupeKey { get; set; } = null!;

        /// <summary>Set for a parent, so deleting the account also deletes their messages.</summary>
        public Guid? RecipientUserId { get; set; }

        /// <summary>The lead, invoice or class this is about; checked again just before sending.</summary>
        public Guid? SourceId { get; set; }

        [MaxLength(200)]
        public string Name { get; set; } = null!;

        [MaxLength(15)]
        public string Phone { get; set; } = null!;

        [MaxLength(4000)]
        public string VariablesJson { get; set; } = "{}";

        public WhatsAppMessageStatus Status { get; set; }

        [MaxLength(256)]
        public string? ProviderMessageId { get; set; }

        [MaxLength(500)]
        public string? Error { get; set; }

        public DateTime? SentAtUtc { get; set; }

        /// <summary>When they tapped Yes.</summary>
        public DateTime? InterestedAtUtc { get; set; }

        /// <summary>When it went back in the queue for its one automatic retry.</summary>
        public DateTime? RetriedAtUtc { get; set; }
    }

    /// <summary>Where one number is in the details form after tapping Yes. The answers are on the lead.</summary>
    [Index(nameof(PhoneTail), IsUnique = true)]
    public class WhatsAppInterestForm : BaseEntity
    {
        [MaxLength(10)]
        public string PhoneTail { get; set; } = null!;

        public WhatsAppInterestStep Step { get; set; }

        public DateTime LastReplyAtUtc { get; set; }
    }

    /// <summary>A number that replied STOP. Kept as its last ten digits, like lead matching.</summary>
    [Index(nameof(PhoneTail), IsUnique = true)]
    public class WhatsAppOptOut : BaseEntity
    {
        [MaxLength(10)]
        public string PhoneTail { get; set; } = null!;
    }

    /// <summary>
    /// Proof, kept even after the campaign itself is deleted, that an admin confirmed consent before
    /// a batch went out: who, when, to how many people and whether they ticked the consent box.
    /// </summary>
    public class WhatsAppComplianceLog : AuditEntity
    {
        /// <summary>Not a foreign key on purpose — this record must outlive the campaign it is about.</summary>
        public Guid CampaignId { get; set; }

        [MaxLength(100)]
        public string CampaignName { get; set; } = null!;

        public WhatsAppCampaignTrigger Trigger { get; set; }

        [MaxLength(200)]
        public string Audience { get; set; } = null!;

        /// <summary>Who the single send was expected to reach. 0 for an automation, which grows over time.</summary>
        public int AudienceSize { get; set; }

        [MaxLength(512)]
        public string TemplateName { get; set; } = null!;

        [MaxLength(20)]
        public string TemplateCategory { get; set; } = null!;

        /// <summary>The admin ticked the box confirming these people agreed to WhatsApp messages.</summary>
        public bool ConsentConfirmed { get; set; }
    }
}
