using iucs.ace.api.Auth;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Dto.WhatsApp;
using iucs.ace.application.Services;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace iucs.ace.api.Controllers
{
    /// <summary>WhatsApp campaigns and automations. Shows parents' numbers and spends money, so office staff only.</summary>
    [ApiController]
    [Route("api/whatsapp/campaigns")]
    [Authorize(Roles = SecurityRules.OfficeRoles)]
    public class WhatsAppCampaignsController : ControllerBase
    {
        private readonly IWhatsAppCampaignService _campaigns;
        private readonly IWhatsAppTemplateClient _templates;

        public WhatsAppCampaignsController(IWhatsAppCampaignService campaigns, IWhatsAppTemplateClient templates)
        {
            _campaigns = campaigns;
            _templates = templates;
        }

        [HttpGet]
        [HasPermission(PermissionModule.Communication, PermissionAction.View)]
        public async Task<ActionResult<WhatsAppCampaignOverviewDto>> List(CancellationToken cancellationToken) =>
            Ok(await _campaigns.GetOverviewAsync(cancellationToken));

        /// <summary>Meta's daily sending limit and how much of it is used.</summary>
        [HttpGet("limit")]
        [HasPermission(PermissionModule.Communication, PermissionAction.View)]
        public async Task<ActionResult<WhatsAppLimitDto>> Limit(CancellationToken cancellationToken) =>
            Ok(await _campaigns.GetLimitAsync(cancellationToken));

        [HttpGet("templates")]
        [HasPermission(PermissionModule.Communication, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<WhatsAppTemplate>>> Templates(CancellationToken cancellationToken) =>
            Ok(await _templates.ListTemplatesAsync(cancellationToken));

        [HttpPost("templates")]
        [HasPermission(PermissionModule.Communication, PermissionAction.Create)]
        public async Task<IActionResult> SubmitTemplate(CreateWhatsAppTemplateRequest request, CancellationToken cancellationToken)
        {
            await _campaigns.SubmitTemplateAsync(request, cancellationToken);
            return NoContent();
        }

        [HttpDelete("templates/{name}")]
        [HasPermission(PermissionModule.Communication, PermissionAction.Delete)]
        public async Task<IActionResult> DeleteTemplate(string name, CancellationToken cancellationToken)
        {
            await _templates.DeleteTemplateAsync(name, cancellationToken);
            return NoContent();
        }

        [HttpGet("log")]
        [HasPermission(PermissionModule.Communication, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<WhatsAppLogMessageDto>>> Log(CancellationToken cancellationToken) =>
            Ok(await _campaigns.GetLogAsync(cancellationToken));

        [HttpGet("compliance-log")]
        [HasPermission(PermissionModule.Communication, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<WhatsAppComplianceLogDto>>> ComplianceLog(CancellationToken cancellationToken) =>
            Ok(await _campaigns.GetComplianceLogAsync(cancellationToken));
        [HttpGet("lead-groups")]
        [HasPermission(PermissionModule.Communication, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<WhatsAppLeadGroupDto>>> LeadGroups(CancellationToken cancellationToken) =>
            Ok(await _campaigns.GetLeadGroupsAsync(cancellationToken));

        [HttpGet("audience")]
        [HasPermission(PermissionModule.Communication, PermissionAction.View)]
        public async Task<ActionResult<WhatsAppAudienceCountDto>> Audience([FromQuery] WhatsAppAudienceRequest request, CancellationToken cancellationToken) =>
            Ok(await _campaigns.CountAudienceAsync(request, cancellationToken));

        [HttpGet("{id:guid}/messages")]
        [HasPermission(PermissionModule.Communication, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<WhatsAppCampaignMessageDto>>> Messages(Guid id, CancellationToken cancellationToken) =>
            Ok(await _campaigns.GetMessagesAsync(id, cancellationToken));

        [HttpPost]
        [HasPermission(PermissionModule.Communication, PermissionAction.Create)]
        public async Task<ActionResult<Guid>> Create(CreateWhatsAppCampaignRequest request, CancellationToken cancellationToken) =>
            Ok(await _campaigns.CreateAsync(request, cancellationToken));

        [HttpPut("{id:guid}/status")]
        [HasPermission(PermissionModule.Communication, PermissionAction.Edit)]
        public async Task<IActionResult> SetStatus(Guid id, SetWhatsAppCampaignStatusRequest request, CancellationToken cancellationToken)
        {
            await _campaigns.SetStatusAsync(id, request.Status, cancellationToken);
            return NoContent();
        }

        /// <summary>Whether people blocked by Meta's per-person limit get one more try, 24 hours after the first.</summary>
        [HttpPut("{id:guid}/auto-retry")]
        [HasPermission(PermissionModule.Communication, PermissionAction.Edit)]
        public async Task<IActionResult> SetAutoRetry(Guid id, SetWhatsAppAutoRetryRequest request, CancellationToken cancellationToken)
        {
            await _campaigns.SetAutoRetryAsync(id, request.On, cancellationToken);
            return NoContent();
        }

        [HttpDelete("{id:guid}")]
        [HasPermission(PermissionModule.Communication, PermissionAction.Delete)]
        public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
        {
            await _campaigns.DeleteAsync(id, cancellationToken);
            return NoContent();
        }
    }
}
