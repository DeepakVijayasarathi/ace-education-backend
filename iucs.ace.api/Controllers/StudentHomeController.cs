using System.Security.Claims;
using iucs.ace.application.Services;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace iucs.ace.api.Controllers
{
    /// <summary>The child-facing screen. Children have no login, so the caller is their parent.</summary>
    [ApiController]
    [Route("api/student-home")]
    [Authorize(Roles = nameof(UserRole.Student))]
    public class StudentHomeController : ControllerBase
    {
        private readonly IStudentHomeService _studentHome;

        public StudentHomeController(IStudentHomeService studentHome) => _studentHome = studentHome;

        [HttpGet("{childId:guid}/stars")]
        public async Task<ActionResult<StudentStarsDto>> Stars(Guid childId, CancellationToken cancellationToken)
        {
            var userId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
            return Ok(await _studentHome.GetStarsAsync(userId, childId, cancellationToken));
        }
    }
}
