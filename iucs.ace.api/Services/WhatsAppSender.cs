using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.domain.Entities.Integrations;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.api.Services
{
    /// <summary>
    /// Sends WhatsApp messages through the WhatsApp Business Cloud API using the
    /// credentials the admin configured in Settings → Integrations (the "whatsapp"
    /// record: phoneNumberId + accessToken). Throws a friendly error when the
    /// integration is disabled/unconfigured or the API rejects the send, so the
    /// caller (e.g. the resend-credentials action) can surface it to the admin.
    /// </summary>
    public partial class WhatsAppSender : IWhatsAppSender, IWhatsAppMenuSender, IWhatsAppTemplateClient
    {
        private const string WhatsAppIntegrationKey = "whatsapp";

        /// <summary>Meta retires a version about two years after release; "graphVersion" in the integration overrides this.</summary>
        private const string DefaultGraphVersion = "v27.0";

        private readonly IUnitOfWork _unitOfWork;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IConfiguration _configuration;
        private readonly ILogger<WhatsAppSender> _logger;

        public WhatsAppSender(
            IUnitOfWork unitOfWork,
            IHttpClientFactory httpClientFactory,
            IConfiguration configuration,
            ILogger<WhatsAppSender> logger)
        {
            _unitOfWork = unitOfWork;
            _httpClientFactory = httpClientFactory;
            _configuration = configuration;
            _logger = logger;
        }

        public Task SendAsync(string toPhone, string message, CancellationToken cancellationToken = default) =>
            PostAsync(toPhone, "text", new { body = message }, cancellationToken);

        public Task SendReplyAsync(string toPhone, WhatsAppReply reply, CancellationToken cancellationToken = default)
        {
            if (reply.Options.Count == 0)
            {
                return SendAsync(toPhone, reply.Body, cancellationToken);
            }

            object interactive = reply.ListButton is null
                ? new
                {
                    type = "button",
                    body = new { text = reply.Body },
                    action = new { buttons = reply.Options.Select(o => new { type = "reply", reply = new { id = o.Id, title = o.Title } }) },
                }
                : new
                {
                    type = "list",
                    body = new { text = reply.Body },
                    action = new
                    {
                        button = reply.ListButton,
                        sections = new[] { new { title = "Options", rows = reply.Options.Select(o => new { id = o.Id, title = o.Title }) } },
                    },
                };
            return PostAsync(toPhone, "interactive", interactive, cancellationToken);
        }

        public Task RequestPhoneAsync(string userId, string text, CancellationToken cancellationToken = default) =>
            PostToAsync("recipient", userId, "interactive",
                new { type = "request_contact_info", body = new { text }, action = new { name = "request_contact_info" } }, cancellationToken);

        /// <summary>Posts one message of the given type; <paramref name="content"/> goes under a property of the same name.</summary>
        private async Task PostAsync(string toPhone, string type, object content, CancellationToken cancellationToken)
        {
            var recipient = DigitsOnly(toPhone);
            if (recipient.Length == 0)
            {
                throw new DomainValidationException("A valid phone number is required to send a WhatsApp message.");
            }

            await PostToAsync("to", recipient, type, content, cancellationToken);
        }

        /// <summary>A phone number goes in "to"; Meta's user id goes in "recipient".</summary>
        private async Task PostToAsync(string field, string recipient, string type, object content, CancellationToken cancellationToken)
        {
            var account = await AccountAsync(cancellationToken);
            var payload = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["messaging_product"] = "whatsapp",
                ["recipient_type"] = "individual",
                [field] = recipient,
                ["type"] = type,
                [type] = content,
            });

            using var response = await CallAsync(account, HttpMethod.Post, $"{account.PhoneNumberId}/messages", payload, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var detail = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogWarning("WhatsApp send to {To} failed: {Status} {Detail}", recipient, (int)response.StatusCode, detail);
                throw new DomainValidationException($"WhatsApp did not accept the message. {Failure((int)response.StatusCode, detail).Message}");
            }

            _logger.LogInformation("WhatsApp message sent to {To}.", recipient);
        }

        public async Task<IReadOnlyList<WhatsAppTemplate>> ListTemplatesAsync(CancellationToken cancellationToken = default)
        {
            var account = await TemplateAccountAsync(cancellationToken);
            try
            {
                using var response = await CallAsync(account, HttpMethod.Get,
                    $"{account.BusinessAccountId}/message_templates?limit=200&fields=name,language,category,status,rejected_reason,components",
                    null, cancellationToken);
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    var error = Failure((int)response.StatusCode, body);
                    _logger.LogWarning("WhatsApp templates could not be loaded: {Error}", error.Message);
                    throw new DomainValidationException($"WhatsApp did not return your templates. {error.Message}");
                }

                using var document = JsonDocument.Parse(body);
                return document.RootElement.GetProperty("data").EnumerateArray().Select(ToTemplate)
                    .OrderBy(t => t.Name).ThenBy(t => t.Language).ToList();
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or KeyNotFoundException
                || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                _logger.LogWarning(ex, "WhatsApp templates could not be loaded");
                throw new DomainValidationException("WhatsApp is not answering right now. Please try again in a minute.");
            }
        }

        public async Task SubmitTemplateAsync(WhatsAppNewTemplate template, CancellationToken cancellationToken = default)
        {
            var account = await TemplateAccountAsync(cancellationToken);
            var components = new List<object>
            {
                template.Examples.Count == 0
                    ? new { type = "BODY", text = template.Body }
                    : new { type = "BODY", text = template.Body, example = new { body_text = new[] { template.Examples } } },
            };
            if (template.Footer is not null) components.Add(new { type = "FOOTER", text = template.Footer });
            if (template.QuickReplies.Count > 0)
                components.Add(new { type = "BUTTONS", buttons = template.QuickReplies.Select(b => new { type = "QUICK_REPLY", text = b }) });

            var payload = JsonSerializer.Serialize(new { name = template.Name, language = template.Language, category = template.Category, components });
            try
            {
                using var response = await CallAsync(account, HttpMethod.Post, $"{account.BusinessAccountId}/message_templates", payload, cancellationToken);
                if (response.IsSuccessStatusCode) return;
                var error = Failure((int)response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken));
                _logger.LogWarning("WhatsApp template {Template} was not accepted: {Error}", template.Name, error.Message);
                throw new DomainValidationException($"WhatsApp did not accept this template. {error.Message}");
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                _logger.LogWarning(ex, "WhatsApp template could not be submitted");
                throw new DomainValidationException("WhatsApp did not answer. Refresh the list first: the template may already be there.");
            }
        }

        public async Task DeleteTemplateAsync(string name, CancellationToken cancellationToken = default)
        {
            var account = await TemplateAccountAsync(cancellationToken);
            try
            {
                using var response = await CallAsync(account, HttpMethod.Delete,
                    $"{account.BusinessAccountId}/message_templates?name={Uri.EscapeDataString(name)}", null, cancellationToken);
                if (response.IsSuccessStatusCode) return;
                var error = Failure((int)response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken));
                _logger.LogWarning("WhatsApp template {Template} could not be deleted: {Error}", name, error.Message);
                throw new DomainValidationException($"WhatsApp did not delete this template. {error.Message}");
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                _logger.LogWarning(ex, "WhatsApp template could not be deleted");
                throw new DomainValidationException("WhatsApp did not answer. Please try again in a minute.");
            }
        }

        public async Task<WhatsAppSendingLimit> GetSendingLimitAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                var account = await AccountAsync(cancellationToken);
                using var response = await CallAsync(account, HttpMethod.Get,
                    $"{account.PhoneNumberId}?fields=whatsapp_business_manager_messaging_limit,quality_rating", null, cancellationToken);
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("WhatsApp sending limit could not be read: {Error}", Failure((int)response.StatusCode, body).Message);
                    return new WhatsAppSendingLimit(null, null, null);
                }

                using var document = JsonDocument.Parse(body);
                string? Text(string name) =>
                    document.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                var tier = Text("whatsapp_business_manager_messaging_limit");
                return new WhatsAppSendingLimit(tier, PerDay(tier), Text("quality_rating"));
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or DomainValidationException
                || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                _logger.LogWarning(ex, "WhatsApp sending limit could not be read");
                return new WhatsAppSendingLimit(null, null, null);
            }
        }

        /// <summary>TIER_250 is 250 and TIER_2K is 2,000; anything without a number (TIER_UNLIMITED) is null.</summary>
        private static int? PerDay(string? tier)
        {
            var match = TierPattern().Match(tier ?? "");
            return match.Success && int.TryParse(match.Groups[1].Value, out var n) ? (match.Groups[2].Success ? n * 1000 : n) : null;
        }

        private async Task<Account> TemplateAccountAsync(CancellationToken cancellationToken)
        {
            var account = await AccountAsync(cancellationToken);
            return account.BusinessAccountId is not null
                ? account
                : throw new DomainValidationException("Add the WhatsApp businessAccountId in Settings → Integrations to use message templates.");
        }

        public async Task<string> SendTemplateAsync(
            string toPhone, string template, string language, IReadOnlyDictionary<string, string> variables,
            IReadOnlyList<string> buttonIds, CancellationToken cancellationToken = default)
        {
            var account = await AccountAsync(cancellationToken);
            // {{1}} variables go by position, {{name}} variables by name.
            var parameters = variables
                .OrderBy(v => int.TryParse(v.Key, out var n) ? n : 0)
                .Select(v => int.TryParse(v.Key, out _)
                    ? new Dictionary<string, string> { ["type"] = "text", ["text"] = v.Value }
                    : new Dictionary<string, string> { ["type"] = "text", ["parameter_name"] = v.Key, ["text"] = v.Value })
                .ToList();
            var components = new List<object>();
            if (parameters.Count > 0) components.Add(new { type = "body", parameters });
            components.AddRange(buttonIds.Select((id, index) => (object)new
            {
                type = "button",
                sub_type = "quick_reply",
                index = index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                parameters = new[] { new { type = "payload", payload = id } },
            }));
            var payload = JsonSerializer.Serialize(new
            {
                messaging_product = "whatsapp",
                to = DigitsOnly(toPhone),
                type = "template",
                template = new
                {
                    name = template,
                    language = new { code = language },
                    components,
                },
            });

            using var response = await CallAsync(account, HttpMethod.Post, $"{account.PhoneNumberId}/messages", payload, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var error = Failure((int)response.StatusCode, body);
                _logger.LogWarning("WhatsApp template {Template} was refused: {Error}", template, error.Message);
                throw error;
            }

            using var document = JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty("messages", out var messages) && messages.GetArrayLength() > 0
                ? messages[0].GetProperty("id").GetString()!
                : throw new JsonException("WhatsApp returned no message id.");
        }

        private sealed record Account(string PhoneNumberId, string AccessToken, string? BusinessAccountId, string BaseUrl);

        private async Task<Account> AccountAsync(CancellationToken cancellationToken)
        {
            var integration = await _unitOfWork.Repository<Integration>().Query()
                .FirstOrDefaultAsync(i => i.Key == WhatsAppIntegrationKey, cancellationToken);
            var config = DecodeConfig(integration?.ConfigJson);
            if (integration is not { IsEnabled: true } || Value(config, "phoneNumberId") is not { } phoneNumberId || Value(config, "accessToken") is not { } accessToken)
            {
                throw new DomainValidationException(
                    "WhatsApp is not enabled or fully configured. Set its phoneNumberId and accessToken in Settings → Integrations first.");
            }

            var version = Value(config, "graphVersion")?.Trim();
            if (version is null || !VersionPattern().IsMatch(version)) version = DefaultGraphVersion;
            var host = (_configuration["Meta:GraphUrl"] ?? "https://graph.facebook.com").TrimEnd('/');
            return new Account(phoneNumberId.Trim(), accessToken.Trim(), Value(config, "businessAccountId")?.Trim(), $"{host}/{version}");
        }

        private async Task<HttpResponseMessage> CallAsync(
            Account account, HttpMethod method, string path, string? json, CancellationToken cancellationToken)
        {
            var client = _httpClientFactory.CreateClient(nameof(WhatsAppSender));
            using var request = new HttpRequestMessage(method, $"{account.BaseUrl}/{path}");
            request.Headers.Add("Authorization", $"Bearer {account.AccessToken}");
            if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            return await client.SendAsync(request, cancellationToken);
        }

        /// <summary>Meta's own error text, and whether it is about the account rather than this one person.</summary>
        private static WhatsAppSendException Failure(int status, string body)
        {
            string? text = null;
            var code = 0;
            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.TryGetProperty("error", out var error))
                {
                    if (error.TryGetProperty("code", out var c) && c.TryGetInt32(out var number)) code = number;
                    // error_user_msg is the plain-language version, when Meta gives one.
                    if (error.TryGetProperty("error_user_msg", out var m) || error.TryGetProperty("message", out m)) text = m.GetString();
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { /* Not Meta's usual error body. */ }

            // Token and permission (3, 10, 190, 200), blocked or locked account (368, 131031), payment
            // (131042), number not registered (133010), busy and rate limits (1, 2, 4, 80007, 130429, 131048, 131057).
            var accountWide = status is 401 or 403 or 429 or >= 500
                || code is 1 or 2 or 3 or 4 or 10 or 190 or 200 or 368 or 80007 or 130429 or 131031 or 131042 or 131048 or 131057 or 133010;
            return new WhatsAppSendException(text ?? $"WhatsApp answered with error {status}.", accountWide);
        }

        private static WhatsAppTemplate ToTemplate(JsonElement template)
        {
            string Text(JsonElement parent, string name) =>
                parent.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

            var category = Text(template, "category");
            var body = "";
            var quickReplies = new List<string>();
            string? problem = category == "AUTHENTICATION" ? "Login code templates cannot be used in a campaign." : null;
            if (template.TryGetProperty("components", out var components) && components.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in components.EnumerateArray())
                {
                    switch (Text(part, "type"))
                    {
                        case "BODY":
                            body = Text(part, "text");
                            break;
                        case "HEADER" when Text(part, "format") != "TEXT":
                            problem ??= "Templates with a picture, video or file on top are not supported yet.";
                            break;
                        case "HEADER" when Text(part, "text").Contains("{{"):
                            problem ??= "Templates with a variable in the title are not supported yet.";
                            break;
                        case "BUTTONS" when part.TryGetProperty("buttons", out var replies)
                                && replies.EnumerateArray().All(b => Text(b, "type") == "QUICK_REPLY"):
                            quickReplies = replies.EnumerateArray().Select(b => Text(b, "text")).ToList();
                            break;
                        case "BUTTONS" when part.TryGetProperty("buttons", out var buttons) && buttons.EnumerateArray()
                                .Any(b => Text(b, "url").Contains("{{") || Text(b, "type") is not ("URL" or "QUICK_REPLY" or "PHONE_NUMBER")):
                            problem ??= "Templates with this kind of button are not supported yet.";
                            break;
                        case "CAROUSEL" or "LIMITED_TIME_OFFER":
                            problem ??= "This kind of template is not supported yet.";
                            break;
                    }
                }
            }

            var variables = VariablePattern().Matches(body).Select(m => m.Groups[1].Value).Distinct().ToList();
            var reason = Text(template, "rejected_reason");
            return new WhatsAppTemplate(
                Text(template, "name"), Text(template, "language"), category, Text(template, "status"),
                reason is "" or "NONE" ? null : reason, body, variables, quickReplies, problem);
        }

        [GeneratedRegex(@"^TIER_(\d{1,6})(K)?$")]
        private static partial Regex TierPattern();

        [GeneratedRegex(@"^v\d{1,3}\.\d$")]
        private static partial Regex VersionPattern();

        [GeneratedRegex(@"\{\{\s*(\w+)\s*\}\}")]
        private static partial Regex VariablePattern();

        private static Dictionary<string, string?> DecodeConfig(string? configJson) =>
            string.IsNullOrWhiteSpace(configJson)
                ? new Dictionary<string, string?>()
                : JsonSerializer.Deserialize<Dictionary<string, string?>>(configJson) ?? new Dictionary<string, string?>();

        private static string? Value(Dictionary<string, string?> config, string key) =>
            config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

        private static string DigitsOnly(string phone) =>
            new string((phone ?? string.Empty).Where(char.IsDigit).ToArray());
    }
}
