using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Entities.Common;
using iucs.ace.domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.domain.Entities.Users
{
    /// <summary>
    /// A request to delete a parent or teacher account (required by the app stores). Holds no
    /// foreign key to the user: the request must outlive the account it asked to remove.
    /// </summary>
    [Index(nameof(Status), nameof(CreatedAtUtc))]
    [Index(nameof(UserId))]
    public class AccountDeletionRequest : AuditEntity
    {
        /// <summary>Null when a web request matched no parent or teacher account.</summary>
        public Guid? UserId { get; set; }

        /// <summary>Email or mobile number as given. Cleared once the deletion is carried out.</summary>
        [MaxLength(256)]
        public string Contact { get; set; } = string.Empty;

        /// <summary>True for the public web form, where the sender's identity is not proven.</summary>
        public bool FromWeb { get; set; }

        [MaxLength(500)]
        public string? Reason { get; set; }

        public AccountDeletionStatus Status { get; set; } = AccountDeletionStatus.Pending;

        /// <summary>Why it was rejected; shown to the account holder.</summary>
        [MaxLength(500)]
        public string? AdminNote { get; set; }

        public DateTime? DecidedAtUtc { get; set; }

        public Guid? DecidedByUserId { get; set; }
    }
}
