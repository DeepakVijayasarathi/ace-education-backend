using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Enums;

namespace iucs.ace.application.Dto.Users
{
    public class CreateAccountDeletionRequest
    {
        [Required]
        [MaxLength(12)]
        public string Pin { get; set; } = string.Empty;

        [MaxLength(500)]
        public string? Reason { get; set; }
    }

    public class PublicAccountDeletionRequest
    {
        /// <summary>Email address or mobile number of the account.</summary>
        [Required]
        [MaxLength(256)]
        public string Identifier { get; set; } = string.Empty;

        [MaxLength(500)]
        public string? Reason { get; set; }
    }

    public class RejectAccountDeletionRequest
    {
        [Required]
        [MaxLength(500)]
        public string Note { get; set; } = string.Empty;
    }

    /// <summary>What the account holder sees about their own request.</summary>
    public class MyAccountDeletionDto
    {
        public AccountDeletionStatus Status { get; set; }

        public DateTime RequestedAtUtc { get; set; }

        public DateTime? DecidedAtUtc { get; set; }

        public string? AdminNote { get; set; }
    }

    public class AccountDeletionRequestDto : MyAccountDeletionDto
    {
        public Guid Id { get; set; }

        public string Contact { get; set; } = string.Empty;

        public bool FromWeb { get; set; }

        public string? Reason { get; set; }

        /// <summary>Null when there is no parent or teacher account behind the request.</summary>
        public string? AccountName { get; set; }

        public UserRole? AccountRole { get; set; }
    }
}
