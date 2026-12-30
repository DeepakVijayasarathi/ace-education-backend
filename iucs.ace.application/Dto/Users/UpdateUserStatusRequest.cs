using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Enums;

namespace iucs.ace.application.Dto.Users
{
    public class UpdateUserStatusRequest
    {
        [Required]
        public UserStatus Status { get; set; }
    }
}
