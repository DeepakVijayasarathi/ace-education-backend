using System.Net.Http.Json;
using System.Text.Json;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Dto.Marketing;

namespace iucs.ace.api.Services
{
    /// <summary>
    /// Everything a new or changed lead is sent to: instant alerts and the Google Sheet copy.
    /// All of it is optional and configured with Leads:NotifyEmail, Leads:WebhookUrl,
    /// GoogleSheet:WebhookUrl and GoogleSheet:Secret. Failures are logged and never block the
    /// visitor's form.
    /// </summary>
    public class LeadOutbound
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        {
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        };

        private readonly IConfiguration _configuration;
        private readonly IHttpClientFactory _http;
        private readonly IServiceScopeFactory _scopes;
        private readonly ILogger<LeadOutbound> _logger;

        public LeadOutbound(IConfiguration configuration, IHttpClientFactory http, IServiceScopeFactory scopes, ILogger<LeadOutbound> logger)
        {
            _configuration = configuration;
            _http = http;
            _scopes = scopes;
            _logger = logger;
        }

        private string? Setting(string key) => string.IsNullOrWhiteSpace(_configuration[key]) ? null : _configuration[key];

        public bool SheetReady => Setting("GoogleSheet:WebhookUrl") is not null && Setting("GoogleSheet:Secret") is not null;

        public bool AlertsReady => Setting("Leads:NotifyEmail") is not null || Setting("Leads:WebhookUrl") is not null;

        /// <summary>Alert and sheet copy for a new lead, in the background.</summary>
        public void NewLead(LeadDto lead) => Run(async () =>
        {
            await AlertAsync(lead);
            await SyncSheetAsync([lead]);
        });

        /// <summary>Sheet copy only, for leads staff typed in or edited.</summary>
        public void Changed(LeadDto lead) => Run(() => SyncSheetAsync([lead]));

        private void Run(Func<Task> work) => _ = Task.Run(async () =>
        {
            try { await work(); }
            catch (Exception ex) { _logger.LogError(ex, "Lead alert or sheet sync failed"); }
        });

        public async Task SyncSheetAsync(IReadOnlyList<LeadDto> leads, CancellationToken cancellationToken = default)
        {
            if (!SheetReady || leads.Count == 0) return;
            var client = _http.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(30);
            using var response = await client.PostAsJsonAsync(
                Setting("GoogleSheet:WebhookUrl"), new { secret = Setting("GoogleSheet:Secret"), leads }, Json, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            // Apps Script answers 200 even when it refuses, so check the body.
            if (!response.IsSuccessStatusCode || !body.Contains("\"ok\":true"))
                throw new HttpRequestException($"Google Sheet sync failed ({(int)response.StatusCode}).");
        }

        private async Task AlertAsync(LeadDto lead)
        {
            var text = string.Join('\n', new[]
            {
                $"New enquiry from {lead.Name}",
                Line("Phone/WhatsApp", lead.Phone), Line("Email", lead.Email), Line("City", lead.City),
                Line("Country", lead.Country), Line("Child age", lead.ChildAge), Line("Interest", lead.Interest),
                Line("Message", lead.Message), Line("Source", lead.Source),
                $"Score: {lead.Score}/100 ({lead.Tier})",
            }.Where(l => l is not null));

            if (Setting("Leads:WebhookUrl") is { } hook)
            {
                try
                {
                    var client = _http.CreateClient();
                    client.Timeout = TimeSpan.FromSeconds(6);
                    using var response = await client.PostAsJsonAsync(hook, new { text, content = text });
                    response.EnsureSuccessStatusCode();
                }
                catch (Exception ex) { _logger.LogError(ex, "Lead webhook alert failed"); }
            }

            if (Setting("Leads:NotifyEmail") is { } to)
            {
                try
                {
                    using var scope = _scopes.CreateScope();
                    var sender = scope.ServiceProvider.GetRequiredService<IEmailSender>();
                    // Visitor text goes into an HTML mail body, so encode it.
                    var html = System.Net.WebUtility.HtmlEncode(text).Replace("\n", "<br>");
                    await sender.SendAsync(to, $"New enquiry: {lead.Name}", html);
                }
                catch (Exception ex) { _logger.LogError(ex, "Lead email alert failed"); }
            }
        }

        private static string? Line(string label, string? value) => string.IsNullOrWhiteSpace(value) ? null : $"{label}: {value}";
    }
}
