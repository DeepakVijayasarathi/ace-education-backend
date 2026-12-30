using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Entities.Common;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.domain.Entities.WhatsApp
{
    /// <summary>
    /// The single settings row for the WhatsApp menu bot's webhook. Sending credentials stay in the
    /// "whatsapp" integration; the two webhook secrets are stored encrypted here.
    /// </summary>
    public class WhatsAppBotSettings : AuditEntity
    {
        public bool IsEnabled { get; set; }

        [MaxLength(1000)]
        public string? Greeting { get; set; }

        [MaxLength(1000)]
        public string? VerifyTokenProtected { get; set; }

        [MaxLength(1000)]
        public string? AppSecretProtected { get; set; }
    }

    /// <summary>An admin's edit of one fixed menu topic (courses, fees, timings, location).</summary>
    [Index(nameof(Key), IsUnique = true)]
    public class WhatsAppMenuAnswer : AuditEntity
    {
        [MaxLength(30)]
        public string Key { get; set; } = null!;

        [MaxLength(24)]
        public string Title { get; set; } = null!;

        [MaxLength(1000)]
        public string Answer { get; set; } = null!;

        public bool IsActive { get; set; } = true;
    }

    /// <summary>A message id already handled, so a redelivered webhook does nothing.</summary>
    [Index(nameof(MessageId), IsUnique = true)]
    public class WhatsAppInboundMessage : BaseEntity
    {
        [MaxLength(256)]
        public string MessageId { get; set; } = null!;
    }
}
