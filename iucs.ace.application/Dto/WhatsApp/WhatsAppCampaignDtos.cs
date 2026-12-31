using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Enums;

namespace iucs.ace.application.Dto.WhatsApp
{
    public class WhatsAppCampaignDto
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = null!;
        public WhatsAppCampaignTrigger Trigger { get; set; }
        public WhatsAppCampaignStatus Status { get; set; }
        public string TemplateName { get; set; } = null!;
        public string TemplateBody { get; set; } = null!;
        public Dictionary<string, string> Variables { get; set; } = [];
        public WhatsAppAudience? Audience { get; set; }
        public string? BatchName { get; set; }
        public LeadStatus? LeadStatus { get; set; }
        public string? LeadGroup { get; set; }
        public int Offset { get; set; }
        public DateTime? ScheduledAtUtc { get; set; }
        public bool AsksDetails { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public string? LastError { get; set; }
        public int Total { get; set; }
        public int Waiting { get; set; }

        /// <summary>Accepted by WhatsApp, whether or not it is delivered or read yet.</summary>
        public int Sent { get; set; }
        public int Delivered { get; set; }
        public int Read { get; set; }
        public int Failed { get; set; }
        public int Skipped { get; set; }
        public int Interested { get; set; }

        /// <summary>People blocked by Meta's per-person limit who can still get their one retry.</summary>
        public int Retryable { get; set; }

        /// <summary>When the last of them may be tried again.</summary>
        public DateTime? RetryFromUtc { get; set; }

        /// <summary>The retry goes out by itself.</summary>
        public bool AutoRetry { get; set; }
    }

    /// <summary>Meta's daily sending limit. PerDay is null when unlimited or unknown; Tier tells which.</summary>
    public class WhatsAppLimitDto
    {
        public string? Tier { get; set; }
        public int? PerDay { get; set; }
        public string? Quality { get; set; }
        public int UsedLast24Hours { get; set; }
    }

    public class WhatsAppCampaignOverviewDto
    {
        /// <summary>The integration is on and has everything needed to send templates.</summary>
        public bool CanSend { get; set; }

        /// <summary>Delivery ticks and STOP replies arrive only once the bot's app secret is saved.</summary>
        public bool HasReceipts { get; set; }

        public int OptedOut { get; set; }
        public List<WhatsAppCampaignDto> Campaigns { get; set; } = [];
    }

    public class WhatsAppCampaignMessageDto
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = null!;
        public string Phone { get; set; } = null!;
        public WhatsAppMessageStatus Status { get; set; }
        public string? Error { get; set; }
        public DateTime? SentAtUtc { get; set; }
        public bool Interested { get; set; }

        /// <summary>
        /// What they've told us so far, label to value, when this message's audience was Leads and they are
        /// one. Whatever fields are filled in on the lead, not fixed to any one template's questions. Null
        /// when there's nothing to show yet.
        /// </summary>
        public Dictionary<string, string>? ResponseAnswers { get; set; }
    }

    /// <summary>One sent message, across every campaign and automation, for the cross-campaign log.</summary>
    public class WhatsAppLogMessageDto
    {
        public Guid Id { get; set; }
        public string CampaignName { get; set; } = null!;
        public WhatsAppCampaignTrigger Trigger { get; set; }
        public string Name { get; set; } = null!;
        public string Phone { get; set; } = null!;
        public WhatsAppMessageStatus Status { get; set; }
        public string? Error { get; set; }
        public DateTime? SentAtUtc { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public bool Interested { get; set; }
    }

    public class WhatsAppAudienceRequest
    {
        [EnumDataType(typeof(WhatsAppAudience))]
        public WhatsAppAudience Audience { get; set; }
        public Guid? BatchId { get; set; }
        public LeadStatus? LeadStatus { get; set; }

        /// <summary>One or more group names, joined with "; " to match several at once (OR, not AND).</summary>
        [MaxLength(500)]
        public string? LeadGroup { get; set; }
    }

    public class WhatsAppAudienceCountDto
    {
        public int WillReceive { get; set; }
        public int NoValidPhone { get; set; }
        public int OptedOut { get; set; }
        public int SameNumber { get; set; }

        /// <summary>The most one campaign may reach at once, from Settings → Integrations → WhatsApp.</summary>
        public int MaxBatchRecipients { get; set; }
    }

    /// <summary>One batch's consent proof, for the Compliance screen: who confirmed it, when and for how many.</summary>
    public class WhatsAppComplianceLogDto
    {
        public Guid Id { get; set; }
        public Guid CampaignId { get; set; }
        public string CampaignName { get; set; } = null!;
        public WhatsAppCampaignTrigger Trigger { get; set; }
        public string Audience { get; set; } = null!;
        public int AudienceSize { get; set; }
        public string TemplateName { get; set; } = null!;
        public string TemplateCategory { get; set; } = null!;
        public bool ConsentConfirmed { get; set; }
        public string? CreatedByName { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }

    public class CreateWhatsAppCampaignRequest
    {
        [Required, MaxLength(100)]
        public string Name { get; set; } = null!;

        [EnumDataType(typeof(WhatsAppCampaignTrigger))]
        public WhatsAppCampaignTrigger Trigger { get; set; }

        [Required, MaxLength(512)]
        public string TemplateName { get; set; } = null!;

        [Required, MaxLength(20)]
        public string TemplateLanguage { get; set; } = null!;

        public Dictionary<string, string> Variables { get; set; } = [];

        public WhatsAppAudience? Audience { get; set; }
        public Guid? BatchId { get; set; }
        public LeadStatus? LeadStatus { get; set; }

        /// <summary>One or more group names, joined with "; " to match several at once (OR, not AND).</summary>
        [MaxLength(500)]
        public string? LeadGroup { get; set; }
        public int Offset { get; set; }

        /// <summary>First template button is Yes: ask for the name and details, and save them as a lead.</summary>
        public bool AsksDetails { get; set; }

        /// <summary>Only for a single send: people blocked by Meta's per-person limit get one more try after 24 hours.</summary>
        public bool AutoRetry { get; set; }

        /// <summary>Null sends now. Only for a single send.</summary>
        public DateTime? ScheduledAtUtc { get; set; }

        /// <summary>The admin confirms these people agreed to WhatsApp messages, which Meta requires.</summary>
        public bool ConsentConfirmed { get; set; }
    }

    public class WhatsAppLeadGroupDto
    {
        public string Name { get; set; } = null!;
        public int Leads { get; set; }
    }

    public class CreateWhatsAppTemplateRequest
    {
        [Required, MaxLength(60)]
        public string Name { get; set; } = null!;

        [Required, MaxLength(10)]
        public string Language { get; set; } = null!;

        /// <summary>UTILITY or MARKETING.</summary>
        [Required, MaxLength(20)]
        public string Category { get; set; } = null!;

        [Required, MaxLength(1024)]
        public string Body { get; set; } = null!;

        /// <summary>One sample per blank, which Meta needs to review the template.</summary>
        public List<string> Examples { get; set; } = [];

        [MaxLength(60)]
        public string? Footer { get; set; }

        public List<string> QuickReplies { get; set; } = [];
    }

    public class SetWhatsAppAutoRetryRequest
    {
        public bool On { get; set; }
    }

    public class SetWhatsAppCampaignStatusRequest
    {
        [EnumDataType(typeof(WhatsAppCampaignStatus))]
        public WhatsAppCampaignStatus Status { get; set; }
    }
}
