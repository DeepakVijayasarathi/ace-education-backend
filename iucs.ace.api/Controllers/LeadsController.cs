using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using iucs.ace.api.Auth;
using iucs.ace.api.Services;
using iucs.ace.application.Dto.Marketing;
using iucs.ace.application.Services;
using iucs.ace.domain.Entities.Marketing;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace iucs.ace.api.Controllers
{
    /// <summary>Public website enquiry form. No login: the visitor has no account yet.</summary>
    [ApiController]
    [Route("api/public/leads")]
    public class PublicLeadsController : ControllerBase
    {
        private readonly ILeadService _leads;
        private readonly LeadOutbound _outbound;
        private readonly IReferralService _referrals;

        public PublicLeadsController(ILeadService leads, LeadOutbound outbound, IReferralService referrals)
        {
            _referrals = referrals;
            _leads = leads;
            _outbound = outbound;
        }

        [HttpPost]
        [EnableRateLimiting("lead-capture")]
        public async Task<IActionResult> Create(PublicLeadRequest request, CancellationToken cancellationToken)
        {
            if (!string.IsNullOrEmpty(request.Website)) return Ok(); // honeypot
            if (string.IsNullOrWhiteSpace(request.Name) || (string.IsNullOrWhiteSpace(request.Phone) && string.IsNullOrWhiteSpace(request.Email)))
                return BadRequest(new { message = "Please add your name and a phone or email." });

            var referrerHost = Uri.TryCreate(request.Referrer, UriKind.Absolute, out var uri) ? uri.Host.Replace("www.", "") : "";
            var ownHost = Uri.TryCreate(Request.Headers.Origin.ToString(), UriKind.Absolute, out var origin) ? origin.Host.Replace("www.", "") : "";
            var source = Classify(referrerHost, request.Medium, ownHost);

            var referrer = await _referrals.ResolveAsync(request.ReferralCode, request.Phone, request.Email, cancellationToken);
            var saved = await _leads.IntakeAsync(new Lead
            {
                Name = request.Name.Trim(),
                Phone = Clean(request.Phone),
                Email = Clean(request.Email),
                ChildName = Clean(request.ChildName),
                ChildAge = Clean(request.ChildAge),
                City = Clean(request.City),
                Country = Clean(request.Country),
                Message = Clean(request.Message),
                Interest = Clean(request.Interest),
                Page = PathOnly(request.Page),
                LandingPage = PathOnly(request.LandingPage),
                Campaign = Clean(request.Campaign),
                Referrer = source == "referral" ? referrerHost : null,
                Source = referrer is null ? source : "referral",
                ReferrerParentProfileId = referrer,
            }, cancellationToken);
            _outbound.NewLead(saved);
            return Ok();
        }

        /// <summary>Where the visitor came from, from the campaign medium first and the referrer second.</summary>
        public static string Classify(string referrerHost, string? medium, string ownHost)
        {
            var m = (medium ?? "").ToLowerInvariant();
            if (m == "google_ads" || m == "cpc" || m == "ppc") return "google_ads";
            if (m == "meta" || m == "paid_social") return "meta";
            if (m == "email" || m == "newsletter") return "email";
            if (m == "social") return "social";
            if (referrerHost.Length == 0 || referrerHost == ownHost) return "direct";
            if (Regex.IsMatch(referrerHost, @"(^|\.)(google|bing|yahoo|duckduckgo)\.")) return "search";
            if (Regex.IsMatch(referrerHost, @"(^|\.)(facebook|instagram|youtube|linkedin|whatsapp|t)\.(com|co)$")) return "social";
            return "referral";
        }

        private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        /// <summary>Keeps the path only, so no query-string personal data is stored.</summary>
        private static string? PathOnly(string? value) => value?.StartsWith('/') == true ? value.Split('?', '#')[0] : null;
    }

    [ApiController]
    [Route("api/referrals")]
    public class ReferralsController : ControllerBase
    {
        private readonly IReferralService _referrals;

        public ReferralsController(IReferralService referrals) => _referrals = referrals;

        [HttpGet]
        [HasPermission(PermissionModule.Admission, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<ReferralDto>>> List(CancellationToken cancellationToken) =>
            Ok(await _referrals.ListAsync(cancellationToken));

        /// <summary>Records that the cashback was handed over; the money itself moves outside the system.</summary>
        [HttpPost("{leadId:guid}/paid")]
        [HasPermission(PermissionModule.BillingFinance, PermissionAction.Approve)]
        public async Task<IActionResult> Paid(Guid leadId, PayReferralRequest request, CancellationToken cancellationToken)
        {
            await _referrals.MarkPaidAsync(leadId, request.Amount, cancellationToken);
            return NoContent();
        }
    }

    /// <summary>Staff side of the lead pipeline. Same permission module as enrolments and store inquiries.</summary>
    [ApiController]
    [Route("api/leads")]
    public class LeadsController : ControllerBase
    {
        private readonly ILeadService _leads;
        private readonly LeadOutbound _outbound;
        private readonly IConfiguration _configuration;

        public LeadsController(ILeadService leads, LeadOutbound outbound, IConfiguration configuration)
        {
            _leads = leads;
            _outbound = outbound;
            _configuration = configuration;
        }

        [HttpGet]
        [HasPermission(PermissionModule.Admission, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<LeadDto>>> List(CancellationToken cancellationToken) =>
            Ok(await _leads.ListAsync(cancellationToken));

        /// <summary>One enquiry, read again while its chat is open.</summary>
        [HttpGet("{id:guid}")]
        [HasPermission(PermissionModule.Admission, PermissionAction.View)]
        public async Task<ActionResult<LeadDto>> Get(Guid id, CancellationToken cancellationToken) =>
            Ok(await _leads.GetAsync(id, cancellationToken));

        [HttpPost("whatsapp")]
        [HasPermission(PermissionModule.Admission, PermissionAction.Edit)]
        public async Task<ActionResult<LeadDto>> AddWhatsApp(ManualLeadRequest request, CancellationToken cancellationToken)
        {
            // No new-lead alert: the person adding it already knows.
            var saved = await _leads.AddManualAsync(request, cancellationToken);
            _outbound.Changed(saved);
            return Ok(saved);
        }

        [HttpPut("{id:guid}")]
        [HasPermission(PermissionModule.Admission, PermissionAction.Edit)]
        public async Task<ActionResult<LeadDto>> Update(Guid id, UpdateLeadRequest request, CancellationToken cancellationToken)
        {
            var saved = await _leads.UpdateAsync(id, request, cancellationToken);
            _outbound.Changed(saved);
            return Ok(saved);
        }

        /// <summary>Puts many enquiries in one group, or takes them out of it.</summary>
        [HttpPost("groups")]
        [HasPermission(PermissionModule.Admission, PermissionAction.Edit)]
        public async Task<ActionResult<AssignLeadGroupResult>> AssignGroup(AssignLeadGroupRequest request, CancellationToken cancellationToken) =>
            Ok(await _leads.AssignGroupAsync(request, cancellationToken));

        /// <summary>Deletes many enquiries at once and returns how many.</summary>
        [HttpPost("delete")]
        [HasPermission(PermissionModule.Admission, PermissionAction.Edit)]
        public async Task<ActionResult<int>> DeleteMany(DeleteLeadsRequest request, CancellationToken cancellationToken) =>
            Ok(await _leads.DeleteManyAsync(request.LeadIds, cancellationToken));

        /// <summary>Writes to the parent on WhatsApp from the academy's number.</summary>
        [HttpPost("{id:guid}/whatsapp-message")]
        [HasPermission(PermissionModule.Admission, PermissionAction.Edit)]
        public async Task<ActionResult<LeadDto>> SendWhatsApp(
            Guid id, SendLeadMessageRequest request, [FromServices] IWhatsAppChatService chat, CancellationToken cancellationToken)
        {
            var saved = await chat.SendToLeadAsync(id, request.Text, cancellationToken);
            _outbound.Changed(saved);
            return Ok(saved);
        }

        /// <summary>Books a 30-minute demo for this enquiry and returns the enquiry that now holds it.</summary>
        [HttpPost("{id:guid}/demo")]
        [HasPermission(PermissionModule.Admission, PermissionAction.Create)]
        public async Task<ActionResult<LeadDto>> BookDemo(
            Guid id, BookLeadDemoRequest request, [FromServices] IWhatsAppChatService chat, CancellationToken cancellationToken)
        {
            var saved = await _leads.BookDemoAsync(id, request, cancellationToken);
            if (saved.DemoBookingId is { } booking && await chat.TellDemoParentAsync(booking, DemoNews.Booked, cancellationToken) == true)
                saved = await _leads.GetAsync(saved.Id, cancellationToken); // the message is in its chat now
            _outbound.Changed(saved);
            return Ok(saved);
        }

        [HttpDelete("{id:guid}")]
        [HasPermission(PermissionModule.Admission, PermissionAction.Edit)]
        public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
        {
            await _leads.DeleteAsync(id, cancellationToken);
            return NoContent();
        }

        /// <summary>Which integrations are configured. Never returns a secret value.</summary>
        [HttpGet("integrations")]
        [HasPermission(PermissionModule.Admission, PermissionAction.View)]
        public IActionResult Integrations() => Ok(new
        {
            meta = new[] { "Meta:VerifyToken", "Meta:AppSecret", "Meta:PageToken" }.All(k => !string.IsNullOrWhiteSpace(_configuration[k])),
            google = _outbound.SheetReady,
            alerts = _outbound.AlertsReady,
        });

        [HttpPost("google-sync")]
        [HasPermission(PermissionModule.Admission, PermissionAction.Edit)]
        public async Task<IActionResult> GoogleSync(CancellationToken cancellationToken)
        {
            if (!_outbound.SheetReady) return BadRequest(new { message = "Google Sheets is not set up." });
            var leads = await _leads.ListAsync(cancellationToken);
            try { await _outbound.SyncSheetAsync(leads, cancellationToken); }
            catch (HttpRequestException) { return StatusCode(StatusCodes.Status502BadGateway, new { message = "Google Sheets did not accept the data." }); }
            return Ok(new { count = leads.Count });
        }
    }

    /// <summary>
    /// Meta Lead Ads webhook. Meta calls GET once to verify, then POSTs a lead id for every form
    /// submission. Configured with Meta:VerifyToken, Meta:AppSecret and Meta:PageToken.
    /// </summary>
    [ApiController]
    [Route("api/meta/leads")]
    public class MetaLeadsController : ControllerBase
    {
        private readonly ILeadService _leads;
        private readonly LeadOutbound _outbound;
        private readonly IConfiguration _configuration;
        private readonly IHttpClientFactory _http;
        private readonly ILogger<MetaLeadsController> _logger;

        public MetaLeadsController(ILeadService leads, LeadOutbound outbound, IConfiguration configuration, IHttpClientFactory http, ILogger<MetaLeadsController> logger)
        {
            _leads = leads;
            _outbound = outbound;
            _configuration = configuration;
            _http = http;
            _logger = logger;
        }

        [HttpGet]
        public IActionResult Verify(
            [FromQuery(Name = "hub.mode")] string? mode,
            [FromQuery(Name = "hub.verify_token")] string? token,
            [FromQuery(Name = "hub.challenge")] string? challenge)
        {
            var expected = _configuration["Meta:VerifyToken"];
            return !string.IsNullOrWhiteSpace(expected) && mode == "subscribe" && token == expected
                ? Content(challenge ?? "")
                : StatusCode(StatusCodes.Status403Forbidden);
        }

        [HttpPost]
        [RequestSizeLimit(256 * 1024)]
        public async Task<IActionResult> Receive(CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            await Request.Body.CopyToAsync(buffer, cancellationToken);
            var raw = buffer.ToArray();
            if (!Signed(raw, Request.Headers["X-Hub-Signature-256"].ToString())) return StatusCode(StatusCodes.Status403Forbidden);

            List<string> ids;
            try { ids = LeadIds(raw); }
            catch (JsonException) { return BadRequest(); }

            var graph = (_configuration["Meta:GraphUrl"] ?? "https://graph.facebook.com").TrimEnd('/');
            try
            {
                foreach (var id in ids)
                {
                    if (await _leads.ExistsExternalAsync(id, cancellationToken)) continue;
                    var client = _http.CreateClient();
                    client.Timeout = TimeSpan.FromSeconds(10);
                    using var request = new HttpRequestMessage(HttpMethod.Get, $"{graph}/{id}?fields=id,field_data,campaign_name,ad_name");
                    request.Headers.Authorization = new("Bearer", _configuration["Meta:PageToken"]);
                    using var response = await client.SendAsync(request, cancellationToken);
                    response.EnsureSuccessStatusCode();
                    using var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                    _outbound.NewLead(await _leads.IntakeAsync(ToLead(data.RootElement, id), cancellationToken));
                }
            }
            catch (Exception ex)
            {
                // A 500 makes Meta deliver again. The unique ExternalId stops duplicates.
                _logger.LogError(ex, "Meta lead could not be imported");
                return StatusCode(StatusCodes.Status500InternalServerError);
            }
            return Ok();
        }

        private bool Signed(byte[] raw, string header)
        {
            var secret = _configuration["Meta:AppSecret"];
            if (string.IsNullOrWhiteSpace(secret)) return false;
            var expected = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), raw));
            return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(header));
        }

        private static List<string> LeadIds(byte[] raw)
        {
            using var body = JsonDocument.Parse(raw);
            var ids = new List<string>();
            if (body.RootElement.ValueKind != JsonValueKind.Object || !body.RootElement.TryGetProperty("entry", out var entries) || entries.ValueKind != JsonValueKind.Array)
                return ids;
            foreach (var entry in entries.EnumerateArray())
            {
                if (!entry.TryGetProperty("changes", out var changes)) continue;
                foreach (var change in changes.EnumerateArray())
                {
                    if (!change.TryGetProperty("field", out var field) || field.GetString() != "leadgen") continue;
                    if (!change.TryGetProperty("value", out var value) || !value.TryGetProperty("leadgen_id", out var leadId)) continue;
                    var id = leadId.ToString();
                    if (id.Length is > 0 and <= 64 && id.All(char.IsAsciiDigit)) ids.Add(id);
                }
            }
            return ids.Distinct().ToList();
        }

        /// <summary>Ad form questions are free text, so they are matched by keyword.</summary>
        public static Lead ToLead(JsonElement data, string externalId)
        {
            var fields = new List<(string Key, string Value)>();
            if (data.TryGetProperty("field_data", out var fieldData))
            {
                foreach (var f in fieldData.EnumerateArray())
                {
                    var key = (f.TryGetProperty("name", out var n) ? n.GetString() : null) ?? "";
                    var value = f.TryGetProperty("values", out var v) && v.GetArrayLength() > 0 ? v[0].ToString() : "";
                    fields.Add((key.ToLowerInvariant(), Clip(value, 300) ?? ""));
                }
            }
            string? Get(string pattern) => fields.FirstOrDefault(f => Regex.IsMatch(f.Key, pattern)).Value;
            var answers = fields.Where(f => !Regex.IsMatch(f.Key, "name|phone|whatsapp|mobile|email"))
                .Select(f => $"{f.Key.Replace('_', ' ')}: {f.Value}");

            return new Lead
            {
                Name = Clip(Get("full_?name|^name|first_name"), 100) ?? "Meta lead",
                Phone = Clip(Get("phone|whatsapp|mobile"), 30),
                Email = Clip(Get("email"), 120),
                ChildAge = Clip(Get("age"), 30),
                City = Clip(Get("city"), 60),
                Country = Clip(Get("country"), 60),
                Interest = Clip(Get("interest|course|looking|program"), 80),
                Message = Clip(string.Join('\n', answers), 1000),
                WantsCall = string.Equals(Get("call|counsel"), "yes", StringComparison.OrdinalIgnoreCase),
                WillInvest = Clip(Get("invest"), 40),
                Source = "meta",
                Campaign = data.TryGetProperty("campaign_name", out var c) ? Clip(c.GetString(), 150) : null,
                Ad = data.TryGetProperty("ad_name", out var a) ? Clip(a.GetString(), 150) : null,
                ExternalId = externalId,
            };
        }

        private static string? Clip(string? value, int max)
        {
            var text = value?.Trim();
            return string.IsNullOrEmpty(text) ? null : text.Length <= max ? text : text[..max];
        }
    }
}
