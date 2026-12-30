using System.ComponentModel.DataAnnotations;

namespace iucs.ace.application.Dto.WhatsApp
{
    public class WhatsAppMenuAnswerDto
    {
        public string Key { get; set; } = null!;
        public string Title { get; set; } = null!;
        public string Answer { get; set; } = null!;
        public bool IsActive { get; set; }
    }

    /// <summary>Never carries a secret, only whether one is saved.</summary>
    public class WhatsAppBotSettingsDto
    {
        public bool IsEnabled { get; set; }
        public string Greeting { get; set; } = null!;
        public bool HasVerifyToken { get; set; }
        public bool HasAppSecret { get; set; }

        /// <summary>The "whatsapp" integration is on and has its phone number id and access token.</summary>
        public bool CanSend { get; set; }

        public List<WhatsAppMenuAnswerDto> Answers { get; set; } = [];
    }

    public class SaveWhatsAppBotSettingsRequest
    {
        public bool IsEnabled { get; set; }

        [MaxLength(1000)]
        public string? Greeting { get; set; }

        /// <summary>Blank keeps the saved value.</summary>
        [MaxLength(200)]
        public string? VerifyToken { get; set; }

        /// <summary>Blank keeps the saved value.</summary>
        [MaxLength(200)]
        public string? AppSecret { get; set; }
    }

    public class SaveWhatsAppMenuAnswerRequest
    {
        [Required, MaxLength(24)]
        public string Title { get; set; } = null!;

        [Required, MaxLength(1000)]
        public string Answer { get; set; } = null!;

        public bool IsActive { get; set; } = true;
    }
}
