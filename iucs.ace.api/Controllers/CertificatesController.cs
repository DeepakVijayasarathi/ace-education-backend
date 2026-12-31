using iucs.ace.api.Auth;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Dto.Assessments;
using iucs.ace.application.Services;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace iucs.ace.api.Controllers
{
    [ApiController]
    [Route("api/certificates")]
    [Authorize]
    public class CertificatesController : ControllerBase
    {
        private const string Office = $"{nameof(UserRole.Admin)},{nameof(UserRole.SubAdmin)}";

        private readonly ICertificateService _certificates;

        public CertificatesController(ICertificateService certificates) => _certificates = certificates;

        [HttpGet]
        [Authorize(Roles = Office)]
        [HasPermission(PermissionModule.CourseBatchManagement, PermissionAction.View)]
        public async Task<ActionResult<List<CertificateDto>>> List(CancellationToken cancellationToken) =>
            await _certificates.ListAsync(cancellationToken);

        [HttpPost]
        [Authorize(Roles = Office)]
        [HasPermission(PermissionModule.CourseBatchManagement, PermissionAction.Edit)]
        public async Task<ActionResult<CertificateDto>> Issue(IssueCertificateRequest request, CancellationToken cancellationToken) =>
            await _certificates.IssueAsync(request, cancellationToken);

        [HttpPost("{certificateId:guid}/revoke")]
        [Authorize(Roles = Office)]
        [HasPermission(PermissionModule.CourseBatchManagement, PermissionAction.Edit)]
        public async Task<IActionResult> Revoke(Guid certificateId, CancellationToken cancellationToken)
        {
            await _certificates.RevokeAsync(certificateId, cancellationToken);
            return NoContent();
        }

        [HttpGet("{certificateId:guid}/pdf")]
        [Authorize(Roles = $"{Office},{nameof(UserRole.Student)}")]
        public async Task<IActionResult> Pdf(
            Guid certificateId, [FromServices] IAcademicPdfGenerator pdf, CancellationToken cancellationToken)
        {
            if (AssessmentAccess.SubAdminLacks(User, PermissionAction.View)) return Forbid();
            Guid? parent = User.IsInRole(nameof(UserRole.Student)) ? AssessmentAccess.Id(User) : null;
            var certificate = await _certificates.GetAsync(certificateId, parent, cancellationToken);
            return File(pdf.Certificate(certificate), "application/pdf", $"certificate-{certificate.Code}.pdf");
        }

        /// <summary>Public check of a printed certificate by its code.</summary>
        [HttpGet("verify/{code:maxlength(32)}")]
        [AllowAnonymous]
        // Reuses the existing per-IP public-link policy (30 requests in 5 minutes).
        [EnableRateLimiting("demo-join")]
        public async Task<ActionResult<CertificateVerificationDto>> Verify(string code, CancellationToken cancellationToken) =>
            await _certificates.VerifyAsync(code, cancellationToken);
    }
}
