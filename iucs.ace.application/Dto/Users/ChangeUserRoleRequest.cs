using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Enums;

namespace iucs.ace.application.Dto.Users
{
    public class ChangeUserRoleRequest
    {
        [Required]
        public UserRole Role { get; set; }
    }
}
