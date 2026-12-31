using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using iucs.ace.application.Common;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Dto.WhatsApp;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Admission;
using iucs.ace.domain.Entities.Billing;
using iucs.ace.domain.Entities.Integrations;
using iucs.ace.domain.Entities.Marketing;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Entities.WhatsApp;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace iucs.ace.application.Services
{
    /// <summary>A message WhatsApp took and later could not deliver.</summary>
    public record WhatsAppUndelivered(string MessageId, string Phone, string Reason);

    public interface IWhatsAppCampaignService
    {
        Task<WhatsAppCampaignOverviewDto> GetOverviewAsync(CancellationToken cancellationToken = default);
        Task<IReadOnlyList<WhatsAppCampaignMessageDto>> GetMessagesAsync(Guid campaignId, CancellationToken cancellationToken = default);

        /// <summary>Every message across every campaign and automation, newest first, for the WhatsApp log screen.</summary>
        Task<IReadOnlyList<WhatsAppLogMessageDto>> GetLogAsync(CancellationToken cancellationToken = default);
        Task<WhatsAppAudienceCountDto> CountAudienceAsync(WhatsAppAudienceRequest request, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<WhatsAppLeadGroupDto>> GetLeadGroupsAsync(CancellationToken cancellationToken = default);
        Task<Guid> CreateAsync(CreateWhatsAppCampaignRequest request, CancellationToken cancellationToken = default);
        Task SubmitTemplateAsync(CreateWhatsAppTemplateRequest request, CancellationToken cancellationToken = default);
        Task SetStatusAsync(Guid campaignId, WhatsAppCampaignStatus status, CancellationToken cancellationToken = default);

        /// <summary>Whether people blocked by Meta's per-person limit get one more try. Only for a single send that was not cancelled.</summary>
        Task SetAutoRetryAsync(Guid campaignId, bool on, CancellationToken cancellationToken = default);

        /// <summary>Soft-deletes the campaign. Refused while it is still scheduled, sending or active — cancel or pause it first.</summary>
        Task DeleteAsync(Guid campaignId, CancellationToken cancellationToken = default);

        /// <summary>Every batch's consent proof, newest first, for the Compliance screen.</summary>
        Task<IReadOnlyList<WhatsAppComplianceLogDto>> GetComplianceLogAsync(CancellationToken cancellationToken = default);

        /// <summary>Queues messages for scheduled sends that are due and for running automations.</summary>
        Task<int> QueueDueAsync(DateTime nowUtc, CancellationToken cancellationToken = default);

        /// <summary>
        /// How many messages one send cycle of this length may attempt, from the configured
        /// messages-per-minute pace (Settings → Integrations → WhatsApp → sendRatePerMinute).
        /// </summary>
        Task<int> GetSendBatchSizeAsync(TimeSpan cycle, CancellationToken cancellationToken = default);

        /// <summary>Meta's daily limit and how many different people were messaged in the last 24 hours.</summary>
        Task<WhatsAppLimitDto> GetLimitAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Sends queued messages, at most <paramref name="max"/>. Returns how many were attempted. Stays inside Meta's
        /// daily limit, and holds a template for an hour when too many of its messages fail.
        /// </summary>
        Task<int> SendQueuedAsync(DateTime nowUtc, int max, CancellationToken cancellationToken = default);

        /// <summary>
        /// Applies delivery, read and failure receipts from the webhook body. Returns the failures of
        /// messages that are not from a campaign: replies of the bot and of staff.
        /// </summary>
        Task<IReadOnlyList<WhatsAppUndelivered>> ApplyReceiptsAsync(byte[] body, CancellationToken cancellationToken = default);

        /// <summary>Marks the campaign message whose Yes button was tapped.</summary>
        Task NoteInterestAsync(WhatsAppInbound message, CancellationToken cancellationToken = default);

        /// <summary>
        /// Handles STOP, and START from someone who had stopped. Null when the message is neither;
        /// otherwise the confirmation to send back.
        /// </summary>
        Task<string?> HandleOptOutAsync(WhatsAppInbound message, CancellationToken cancellationToken = default);
    }

    public partial class WhatsAppCampaignService : IWhatsAppCampaignService
    {
        private const int MaxOffset = 720;

        /// <summary>Used when Settings → Integrations → WhatsApp has no maxBatchRecipients / sendRatePerMinute row.</summary>
        private const int DefaultMaxBatchRecipients = 1000;
        private const int DefaultSendRatePerMinute = 300;

        /// <summary>An audience bigger than this many campaigns' worth is refused outright instead of split.</summary>
        private const int MaxSplitBatches = 20;

        /// <summary>How far apart split batches are scheduled.</summary>
        private const int MinutesBetweenSplitBatches = 30;

        /// <summary>Fewer results than this say nothing about a template, so until then it is sent this many at a time.</summary>
        private const int FailureSample = 50;

        /// <summary>A template is held when more than this share of its last hour failed. Old lists always have some dead numbers.</summary>
        private const int MaxFailedPercent = 30;

        /// <summary>In Meta's error 131049: this person already got as many offers, from all businesses, as Meta allows.</summary>
        private const string PersonLimit = "healthy ecosystem engagement";

        /// <summary>Meta asks for at least this long before a blocked person is tried again; sooner fails and can extend the block.</summary>
        private static readonly TimeSpan PersonLimitWait = TimeSpan.FromHours(24);

        /// <summary>On a campaign someone told to try again now: one small group goes out even while its template is failing.</summary>
        private const string TryingAgain = "Trying again now.";

        private readonly IUnitOfWork _unitOfWork;
        private readonly IWhatsAppTemplateClient _client;
        private readonly IConfiguration _configuration;

        public WhatsAppCampaignService(IUnitOfWork unitOfWork, IWhatsAppTemplateClient client, IConfiguration configuration)
        {
            _unitOfWork = unitOfWork;
            _client = client;
            _configuration = configuration;
        }

        /// <summary>One person before their number and opt-out are checked.</summary>
        private sealed record Candidate(
            string Key, string Name, string? Phone, Guid? UserId, Guid? SourceId, Dictionary<string, string> Tokens);

        private IRepository<WhatsAppCampaign> Campaigns => _unitOfWork.Repository<WhatsAppCampaign>();
        private IRepository<WhatsAppCampaignMessage> Messages => _unitOfWork.Repository<WhatsAppCampaignMessage>();

        // ---------------------------------------------------------------- screen

        public async Task<WhatsAppCampaignOverviewDto> GetOverviewAsync(CancellationToken cancellationToken = default)
        {
            var campaigns = await Campaigns.Query().Include(c => c.Batch)
                .OrderByDescending(c => c.CreatedAtUtc).Take(200).ToListAsync(cancellationToken);
            var ids = campaigns.Select(c => c.Id).ToList();
            var counts = (await Messages.Query().Where(m => ids.Contains(m.CampaignId))
                    .GroupBy(m => new { m.CampaignId, m.Status })
                    .Select(g => new { g.Key.CampaignId, g.Key.Status, Count = g.Count() })
                    .ToListAsync(cancellationToken))
                .ToLookup(c => c.CampaignId);

            var interested = await Messages.Query().Where(m => ids.Contains(m.CampaignId) && m.InterestedAtUtc != null)
                .GroupBy(m => m.CampaignId).Select(g => new { g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.Key, g => g.Count, cancellationToken);

            var retryUntil = DateTime.UtcNow - RetryUntil;
            var retryable = await Messages.Query()
                .Where(m => ids.Contains(m.CampaignId) && m.Status == WhatsAppMessageStatus.Failed && m.RetriedAtUtc == null
                    && m.SentAtUtc >= retryUntil && m.Error != null && m.Error.Contains(PersonLimit)
                    && m.Campaign.Trigger == WhatsAppCampaignTrigger.Once && m.Campaign.Status != WhatsAppCampaignStatus.Cancelled)
                .GroupBy(m => m.CampaignId).Select(g => new { g.Key, Count = g.Count(), Last = g.Max(m => m.SentAtUtc) })
                .ToDictionaryAsync(g => g.Key, cancellationToken);

            var integration = await WhatsAppIntegrationAsync(cancellationToken);
            var config = ConfigOf(integration);

            return new WhatsAppCampaignOverviewDto
            {
                CanSend = integration is { IsEnabled: true }
                    && new[] { "phoneNumberId", "accessToken", "businessAccountId" }.All(k => !string.IsNullOrWhiteSpace(config.GetValueOrDefault(k))),
                HasReceipts = await HasWebhookAsync(cancellationToken),
                OptedOut = await _unitOfWork.Repository<WhatsAppOptOut>().Query().CountAsync(cancellationToken),
                Campaigns = campaigns.Select(c =>
                {
                    int Of(params WhatsAppMessageStatus[] statuses) => counts[c.Id].Where(x => statuses.Contains(x.Status)).Sum(x => x.Count);
                    return new WhatsAppCampaignDto
                    {
                        Id = c.Id,
                        Name = c.Name,
                        Trigger = c.Trigger,
                        Status = c.Status,
                        TemplateName = c.TemplateName,
                        TemplateBody = c.TemplateBody,
                        Variables = Read(c.VariablesJson),
                        Audience = c.Audience,
                        BatchName = c.Batch?.Name,
                        LeadStatus = c.LeadStatus,
                        LeadGroup = c.LeadGroup,
                        Offset = c.Offset,
                        ScheduledAtUtc = c.ScheduledAtUtc,
                        AsksDetails = c.AsksDetails,
                        CreatedAtUtc = c.CreatedAtUtc,
                        LastError = c.LastError,
                        Total = counts[c.Id].Sum(x => x.Count),
                        Waiting = Of(WhatsAppMessageStatus.Pending, WhatsAppMessageStatus.Sending),
                        Sent = Of(WhatsAppMessageStatus.Sent, WhatsAppMessageStatus.Delivered, WhatsAppMessageStatus.Read),
                        Delivered = Of(WhatsAppMessageStatus.Delivered, WhatsAppMessageStatus.Read),
                        Read = Of(WhatsAppMessageStatus.Read),
                        Failed = Of(WhatsAppMessageStatus.Failed),
                        Skipped = Of(WhatsAppMessageStatus.Skipped),
                        Interested = interested.GetValueOrDefault(c.Id),
                        AutoRetry = c.AutoRetry,
                        Retryable = retryable.GetValueOrDefault(c.Id)?.Count ?? 0,
                        RetryFromUtc = retryable.GetValueOrDefault(c.Id)?.Last + PersonLimitWait,
                    };
                }).ToList(),
            };
        }

        public async Task<IReadOnlyList<WhatsAppCampaignMessageDto>> GetMessagesAsync(Guid campaignId, CancellationToken cancellationToken = default)
        {
            if (!await Campaigns.ExistsAsync(c => c.Id == campaignId, cancellationToken))
                throw new NotFoundException(nameof(WhatsAppCampaign), campaignId);

            var rows = await Messages.Query().Where(m => m.CampaignId == campaignId)
                .OrderByDescending(m => m.CreatedAtUtc).ThenBy(m => m.Name).Take(1000)
                .Select(m => new { m.Id, m.Name, m.Phone, m.Status, m.Error, m.SentAtUtc, Interested = m.InterestedAtUtc != null })
                .ToListAsync(cancellationToken);

            // Only people who tapped Yes on this campaign: anyone else's saved details came from somewhere else.
            // Found by number, because the bot saves the answers on whichever of the number's leads it is talking to.
            // Staff type numbers with spaces and dashes, so only the last ten digits are compared.
            var tails = rows.Where(r => r.Interested && r.Phone.Length > 0).Select(r => Tail(r.Phone)).ToHashSet();
            var leads = new Dictionary<string, Lead>();
            if (tails.Count > 0)
            {
                static string TailOf(string phone) => Tail(new string(phone.Where(char.IsDigit).ToArray()));
                var numbers = await _unitOfWork.Repository<Lead>().Query().Where(l => l.Phone != null)
                    .Select(l => new { l.Id, l.Phone }).ToListAsync(cancellationToken);
                var ids = numbers.Where(l => tails.Contains(TailOf(l.Phone!))).Select(l => l.Id).ToList();
                leads = (await _unitOfWork.Repository<Lead>().Query().Where(l => ids.Contains(l.Id)).ToListAsync(cancellationToken))
                    .GroupBy(l => TailOf(l.Phone!)).ToDictionary(g => g.Key, g => g.MaxBy(l => l.UpdatedAtUtc ?? l.CreatedAtUtc)!);
            }

            return rows.Select(m => new WhatsAppCampaignMessageDto
            {
                Id = m.Id, Name = m.Name, Phone = m.Phone, Status = m.Status, Error = m.Error, SentAtUtc = m.SentAtUtc, Interested = m.Interested,
                ResponseAnswers = m.Interested && leads.TryGetValue(Tail(m.Phone), out var lead) ? BuildResponseAnswers(lead) : null,
            }).ToList();
        }

        /// <summary>
        /// Whatever the lead has told us so far, label to value - not fixed to any one template's questions,
        /// so a different campaign's replies show up here just as well once they fill in the same lead fields.
        /// </summary>
        private static Dictionary<string, string>? BuildResponseAnswers(Lead lead)
        {
            var answers = new Dictionary<string, string>();
            void Add(string label, string? value)
            {
                if (!string.IsNullOrWhiteSpace(value)) answers[label] = value;
            }

            Add("Parent", lead.Name);
            Add("Child", lead.ChildName);
            Add("Age", lead.ChildAge);
            Add("Interest", lead.Interest);
            if (lead.WantsCall)
            {
                // The bot keeps the time they chose only in the notes, newest last.
                var time = Regex.Matches(lead.Notes ?? "", @"CALLBACK REQUESTED: ([^\r\n]+)").LastOrDefault()?.Groups[1].Value.Trim();
                answers["Callback"] = string.IsNullOrEmpty(time) ? "Requested" : time;
            }

            return answers.Count > 0 ? answers : null;
        }

        public async Task<IReadOnlyList<WhatsAppLogMessageDto>> GetLogAsync(CancellationToken cancellationToken = default) =>
            await Messages.Query().OrderByDescending(m => m.CreatedAtUtc).Take(1000)
                .Select(m => new WhatsAppLogMessageDto
                {
                    Id = m.Id, CampaignName = m.Campaign.Name, Trigger = m.Campaign.Trigger, Name = m.Name, Phone = m.Phone,
                    Status = m.Status, Error = m.Error, SentAtUtc = m.SentAtUtc, CreatedAtUtc = m.CreatedAtUtc,
                    Interested = m.InterestedAtUtc != null,
                })
                .ToListAsync(cancellationToken);

        public async Task<WhatsAppAudienceCountDto> CountAudienceAsync(WhatsAppAudienceRequest request, CancellationToken cancellationToken = default)
        {
            CheckAudience(request.Audience, request.BatchId);
            var candidates = await AudienceAsync(request.Audience, request.BatchId, request.LeadStatus, Group(request.LeadGroup), cancellationToken);
            var stopped = await StoppedAsync(cancellationToken);

            var result = new WhatsAppAudienceCountDto { MaxBatchRecipients = await MaxBatchRecipientsAsync(cancellationToken) };
            var seen = new HashSet<string>();
            foreach (var phone in candidates.Select(c => NormalisePhone(c.Phone)))
            {
                if (phone is null) result.NoValidPhone++;
                else if (!seen.Add(phone)) result.SameNumber++;
                else if (stopped.Contains(Tail(phone))) result.OptedOut++;
                else result.WillReceive++;
            }

            return result;
        }

        /// <summary>Every group in use, with how many open leads are in it.</summary>
        public async Task<IReadOnlyList<WhatsAppLeadGroupDto>> GetLeadGroupsAsync(CancellationToken cancellationToken = default)
        {
            var rows = await _unitOfWork.Repository<Lead>().Query()
                .Where(l => l.Groups != null && l.Status != LeadStatus.Enrolled && l.Status != LeadStatus.Lost)
                .GroupBy(l => l.Groups!).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(cancellationToken);
            return rows.SelectMany(r => LeadService.SplitGroups(r.Key).Select(name => (name, r.Count)))
                .GroupBy(r => r.name).Select(g => new WhatsAppLeadGroupDto { Name = g.Key, Leads = g.Sum(r => r.Count) })
                .OrderBy(g => g.Name).ToList();
        }

        private static string? Group(string? name) => string.IsNullOrWhiteSpace(name) ? null : name.Trim();

        public async Task<Guid> CreateAsync(CreateWhatsAppCampaignRequest request, CancellationToken cancellationToken = default)
        {
            var name = request.Name?.Trim();
            if (string.IsNullOrEmpty(name)) throw new DomainValidationException("Give the campaign a name.");
            if (!request.ConsentConfirmed)
                throw new DomainValidationException("Confirm that these people agreed to get WhatsApp messages from you.");

            var now = DateTime.UtcNow;
            var once = request.Trigger == WhatsAppCampaignTrigger.Once;
            WhatsAppAudienceCountDto? audienceCount = null;
            string? batchName = null;
            if (once)
            {
                if (request.Audience is null) throw new DomainValidationException("Choose who should get this message.");
                CheckAudience(request.Audience.Value, request.BatchId);
                if (request.ScheduledAtUtc < now.AddMinutes(-5)) throw new DomainValidationException("Choose a time in the future.");
                if (request.ScheduledAtUtc > now.AddDays(90)) throw new DomainValidationException("Choose a time within the next 90 days.");

                // Checked up front, with the same count the send itself will use, so a batch too big to send responsibly is refused before any message goes out.
                audienceCount = await CountAudienceAsync(
                    new WhatsAppAudienceRequest { Audience = request.Audience.Value, BatchId = request.BatchId, LeadStatus = request.LeadStatus, LeadGroup = request.LeadGroup },
                    cancellationToken);
                if (request.ScheduledAtUtc is null && audienceCount.WillReceive == 0)
                    throw new DomainValidationException("Nobody in this group can get the message. Check their phone numbers.");
                // Too big for one campaign: split into several, one per MaxBatchRecipients, spread MinutesBetweenSplitBatches apart.
                if (audienceCount.WillReceive > audienceCount.MaxBatchRecipients * MaxSplitBatches)
                    throw new DomainValidationException(
                        $"This would reach {audienceCount.WillReceive} people, too many even split into batches of {audienceCount.MaxBatchRecipients}. Choose a smaller group.");

                if (request.Audience == WhatsAppAudience.Batch)
                    batchName = await _unitOfWork.Repository<Batch>().Query()
                        .Where(b => b.Id == request.BatchId).Select(b => b.Name).FirstOrDefaultAsync(cancellationToken);
            }
            else
            {
                var least = request.Trigger is WhatsAppCampaignTrigger.ClassReminder or WhatsAppCampaignTrigger.DemoReminder ? 1 : 0;
                var most = request.Trigger switch
                {
                    WhatsAppCampaignTrigger.FeeDue => 30,
                    WhatsAppCampaignTrigger.ClassReminder or WhatsAppCampaignTrigger.DemoReminder => 48,
                    _ => MaxOffset,
                };
                if (request.Offset < least || request.Offset > most)
                    throw new DomainValidationException($"Choose a timing between {least} and {most}.");
            }

            // Meta's own copy is the authority: the text, its variables and that it is still approved.
            var template = (await _client.ListTemplatesAsync(cancellationToken))
                .FirstOrDefault(t => t.Status == "APPROVED" && t.Name == request.TemplateName && t.Language == request.TemplateLanguage)
                ?? throw new DomainValidationException("That template is not approved in WhatsApp any more. Choose another one.");
            if (template.Problem is not null) throw new DomainValidationException(template.Problem);

            if (request.AsksDetails)
            {
                // Both answers are attached to the first two buttons, and WhatsApp refuses a message that names a button the template lacks.
                if (template.QuickReplies.Count < 2)
                    throw new DomainValidationException("To ask for details, choose a template with two buttons: the first Yes, the second No.");
                if (!await HasWebhookAsync(cancellationToken))
                    throw new DomainValidationException("Connect the webhook on the WhatsApp Bot screen first. Without it, the answers cannot reach you.");
            }

            var tokens = TokensFor(request.Trigger, request.Audience);
            var variables = new Dictionary<string, string>();
            foreach (var key in template.Variables)
            {
                var value = request.Variables.GetValueOrDefault(key)?.Trim();
                if (string.IsNullOrEmpty(value)) throw new DomainValidationException($"Fill in {{{{{key}}}}} for this template.");
                if (value.Length > 300) throw new DomainValidationException($"The text for {{{{{key}}}}} is too long.");
                var unknown = TokenPattern().Matches(value).Select(m => m.Groups[1].Value).FirstOrDefault(t => !tokens.Contains(t));
                if (unknown is not null) throw new DomainValidationException($"{{{unknown}}} is not available for this kind of message.");
                variables[key] = value;
            }

            // Over the per-campaign limit: one campaign per shard of the same audience, each re-evaluated at its own
            // scheduled time (see AudienceAsync's Shard filter), so together they reach everyone exactly once.
            var shardCount = once && audienceCount!.WillReceive > audienceCount.MaxBatchRecipients
                ? (int)Math.Ceiling(audienceCount.WillReceive / (double)audienceCount.MaxBatchRecipients)
                : 1;
            var baseline = once ? DateTime.SpecifyKind(request.ScheduledAtUtc?.ToUniversalTime() ?? now, DateTimeKind.Utc) : now;
            var shareSize = shardCount > 1 ? audienceCount!.WillReceive / shardCount : audienceCount?.WillReceive ?? 0;

            Guid firstId = default;
            for (var shard = 0; shard < shardCount; shard++)
            {
                var campaign = new WhatsAppCampaign
                {
                    Name = shardCount > 1 ? $"{Clip(name, 80)} (batch {shard + 1} of {shardCount})" : name,
                    Trigger = request.Trigger,
                    Status = once ? WhatsAppCampaignStatus.Scheduled : WhatsAppCampaignStatus.Active,
                    TemplateName = template.Name,
                    TemplateLanguage = template.Language,
                    TemplateBody = Clip(template.Body, 2000),
                    VariablesJson = JsonSerializer.Serialize(variables),
                    Audience = once ? request.Audience : null,
                    BatchId = once && request.Audience == WhatsAppAudience.Batch ? request.BatchId : null,
                    LeadStatus = once && request.Audience == WhatsAppAudience.Leads ? request.LeadStatus : null,
                    LeadGroup = once && request.Audience == WhatsAppAudience.Leads ? Group(request.LeadGroup) : null,
                    Offset = once ? 0 : request.Offset,
                    AsksDetails = request.AsksDetails,
                    AutoRetry = once && request.AutoRetry,
                    ScheduledAtUtc = once ? baseline.AddMinutes(shard * MinutesBetweenSplitBatches) : null,
                    ActivatedAtUtc = once ? null : now,
                    ShardIndex = shardCount > 1 ? shard : null,
                    ShardCount = shardCount > 1 ? shardCount : null,
                };
                await Campaigns.AddAsync(campaign, cancellationToken);
                await _unitOfWork.Repository<WhatsAppComplianceLog>().AddAsync(new WhatsAppComplianceLog
                {
                    CampaignId = campaign.Id,
                    CampaignName = campaign.Name,
                    Trigger = campaign.Trigger,
                    Audience = DescribeAudience(request, batchName),
                    // The exact per-shard size is only known once it sends; this is the planned share.
                    AudienceSize = shard == shardCount - 1 ? (audienceCount?.WillReceive ?? 0) - shareSize * (shardCount - 1) : shareSize,
                    TemplateName = template.Name,
                    TemplateCategory = template.Category,
                    ConsentConfirmed = request.ConsentConfirmed,
                }, cancellationToken);
                if (shard == 0) firstId = campaign.Id;
            }

            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return firstId;
        }

        /// <summary>Every batch's consent proof, newest first, for the Compliance screen.</summary>
        public async Task<IReadOnlyList<WhatsAppComplianceLogDto>> GetComplianceLogAsync(CancellationToken cancellationToken = default)
        {
            var rows = await _unitOfWork.Repository<WhatsAppComplianceLog>().Query()
                .OrderByDescending(l => l.CreatedAtUtc).Take(1000).ToListAsync(cancellationToken);
            var userIds = rows.Select(l => l.CreatedBy).Where(id => id != null).Select(id => id!.Value).Distinct().ToList();
            var names = await _unitOfWork.Repository<User>().Query().Where(u => userIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => $"{u.FirstName} {u.LastName}".Trim(), cancellationToken);

            return rows.Select(l => new WhatsAppComplianceLogDto
            {
                Id = l.Id,
                CampaignId = l.CampaignId,
                CampaignName = l.CampaignName,
                Trigger = l.Trigger,
                Audience = l.Audience,
                AudienceSize = l.AudienceSize,
                TemplateName = l.TemplateName,
                TemplateCategory = l.TemplateCategory,
                ConsentConfirmed = l.ConsentConfirmed,
                CreatedByName = l.CreatedBy is { } id && names.TryGetValue(id, out var name) ? name : null,
                CreatedAtUtc = l.CreatedAtUtc,
            }).ToList();
        }

        /// <summary>What the admin picked, in plain words, for the compliance record.</summary>
        private static string DescribeAudience(CreateWhatsAppCampaignRequest request, string? batchName) =>
            request.Trigger != WhatsAppCampaignTrigger.Once ? $"Automation: {request.Trigger}"
            : request.Audience switch
            {
                WhatsAppAudience.Batch => $"Batch: {batchName ?? "unknown"}",
                WhatsAppAudience.Leads => $"Leads{(request.LeadGroup is null ? "" : $": {request.LeadGroup}")}{(request.LeadStatus is null ? "" : $" ({request.LeadStatus})")}",
                _ => "All active parents",
            };

        public async Task SubmitTemplateAsync(CreateWhatsAppTemplateRequest request, CancellationToken cancellationToken = default)
        {
            // Meta's own rules, checked here so the admin gets a clear answer instead of a rejection later.
            if (!TemplateName().IsMatch(request.Name)) throw new DomainValidationException("Use only small letters, numbers and _ in the template name.");
            if (request.Category is not ("UTILITY" or "MARKETING")) throw new DomainValidationException("Choose what kind of message this is.");
            if (request.Language is not ("en" or "hi")) throw new DomainValidationException("Choose English or Hindi.");
            var body = request.Body.Trim();
            if (body.Length is 0 or > 1024) throw new DomainValidationException("Write a message of up to 1,024 letters.");

            var blanks = Blank().Matches(body).Select(m => m.Groups[1].Value).ToList();
            if (body.Replace(" ", "").Contains("}}{{") || body.StartsWith("{{") || body.EndsWith("}}"))
                throw new DomainValidationException("Put words before, between and after the blanks. Meta refuses a message that starts or ends with one.");
            if (!blanks.Distinct().SequenceEqual(Enumerable.Range(1, blanks.Distinct().Count()).Select(n => n.ToString(CultureInfo.InvariantCulture))))
                throw new DomainValidationException("Number the blanks in order: {{1}}, {{2}}, {{3}}.");
            var examples = request.Examples.Select(e => e?.Trim() ?? "").ToList();
            if (examples.Count != blanks.Distinct().Count() || examples.Any(e => e.Length is 0 or > 300))
                throw new DomainValidationException("Give one example for every blank.");

            var footer = string.IsNullOrWhiteSpace(request.Footer) ? null : request.Footer.Trim();
            if (footer?.Length > 60) throw new DomainValidationException("Keep the small text at the bottom under 60 letters.");
            var buttons = request.QuickReplies.Select(b => b?.Trim() ?? "").ToList();
            if (buttons.Count > 3 || buttons.Any(b => b.Length is 0 or > 25) || buttons.Distinct(StringComparer.OrdinalIgnoreCase).Count() != buttons.Count)
                throw new DomainValidationException("Use up to three different buttons, each up to 25 letters.");

            await _client.SubmitTemplateAsync(
                new WhatsAppNewTemplate(request.Name, request.Language, request.Category, body, examples, footer, buttons), cancellationToken);
        }

        private Task<bool> HasWebhookAsync(CancellationToken cancellationToken) =>
            _unitOfWork.Repository<WhatsAppBotSettings>().ExistsAsync(s => s.AppSecretProtected != null, cancellationToken);

        public async Task SetStatusAsync(Guid campaignId, WhatsAppCampaignStatus status, CancellationToken cancellationToken = default)
        {
            var now = DateTime.UtcNow;
            if (!await Campaigns.ExistsAsync(c => c.Id == campaignId, cancellationToken))
                throw new NotFoundException(nameof(WhatsAppCampaign), campaignId);

            // Conditional updates, so a click never undoes what the queue did a moment earlier.
            var changed = status switch
            {
                WhatsAppCampaignStatus.Active => await Campaigns.ExecuteUpdateAsync(
                    c => c.Id == campaignId && c.Status == WhatsAppCampaignStatus.Paused,
                    s => s.SetProperty(c => c.Status, status).SetProperty(c => c.ActivatedAtUtc, now)
                        .SetProperty(c => c.LastError, (string?)null).SetProperty(c => c.RetryAfterUtc, (DateTime?)null),
                    cancellationToken),
                WhatsAppCampaignStatus.Paused => await Campaigns.ExecuteUpdateAsync(
                    c => c.Id == campaignId && c.Status == WhatsAppCampaignStatus.Active,
                    s => s.SetProperty(c => c.Status, status), cancellationToken),
                WhatsAppCampaignStatus.Cancelled => await Campaigns.ExecuteUpdateAsync(
                    c => c.Id == campaignId && (c.Status == WhatsAppCampaignStatus.Scheduled || c.Status == WhatsAppCampaignStatus.Sending),
                    s => s.SetProperty(c => c.Status, status), cancellationToken),
                // Stops waiting: after a hold, a refusal by WhatsApp or the daily limit.
                WhatsAppCampaignStatus.Sending => await Campaigns.ExecuteUpdateAsync(
                    c => c.Id == campaignId && c.RetryAfterUtc != null
                        && (c.Status == WhatsAppCampaignStatus.Sending || c.Status == WhatsAppCampaignStatus.Active),
                    s => s.SetProperty(c => c.LastError, TryingAgain).SetProperty(c => c.RetryAfterUtc, (DateTime?)null),
                    cancellationToken),
                _ => throw new DomainValidationException("A campaign can only be paused, switched on, tried again or cancelled."),
            };
            if (changed == 0) throw new ConflictException("This campaign has already moved on. Refresh to see its latest status.");

            if (status == WhatsAppCampaignStatus.Cancelled)
            {
                await Messages.ExecuteUpdateAsync(
                    m => m.CampaignId == campaignId && m.Status == WhatsAppMessageStatus.Pending,
                    s => s.SetProperty(m => m.Status, WhatsAppMessageStatus.Skipped).SetProperty(m => m.Error, "Cancelled before sending."),
                    cancellationToken);
            }
        }

        public async Task DeleteAsync(Guid campaignId, CancellationToken cancellationToken = default)
        {
            var campaign = await Campaigns.FirstOrDefaultAsync(c => c.Id == campaignId, cancellationToken)
                ?? throw new NotFoundException(nameof(WhatsAppCampaign), campaignId);
            if (campaign.Status is WhatsAppCampaignStatus.Scheduled or WhatsAppCampaignStatus.Sending or WhatsAppCampaignStatus.Active)
                throw new DomainValidationException("Cancel or pause this campaign before deleting it.");

            Campaigns.Remove(campaign);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        // ---------------------------------------------------------------- queue

        public async Task SetAutoRetryAsync(Guid campaignId, bool on, CancellationToken cancellationToken = default)
        {
            if (await Campaigns.ExecuteUpdateAsync(
                    c => c.Id == campaignId && c.Trigger == WhatsAppCampaignTrigger.Once && c.Status != WhatsAppCampaignStatus.Cancelled,
                    s => s.SetProperty(c => c.AutoRetry, on), cancellationToken) == 0)
                throw new ConflictException("This campaign cannot be retried. Refresh to see its latest status.");
        }

        /// <summary>How long after the first try a retry is still worth sending, for example after a server problem.</summary>
        private static readonly TimeSpan RetryUntil = TimeSpan.FromHours(72);

        /// <summary>Puts people blocked by Meta's per-person limit back in the queue, once each.</summary>
        private async Task<int> QueueRetriesAsync(DateTime nowUtc, CancellationToken cancellationToken)
        {
            var before = nowUtc - PersonLimitWait;
            // Not after days of downtime: the offer is old news by then.
            var after = nowUtc - RetryUntil;
            var campaigns = await Messages.Query()
                .Where(m => m.Status == WhatsAppMessageStatus.Failed && m.RetriedAtUtc == null && m.SentAtUtc <= before && m.SentAtUtc >= after
                    && m.Error != null && m.Error.Contains(PersonLimit) && m.Campaign.AutoRetry
                    && (m.Campaign.Status == WhatsAppCampaignStatus.Sending || m.Campaign.Status == WhatsAppCampaignStatus.Completed))
                .Select(m => m.CampaignId).Distinct().ToListAsync(cancellationToken);

            var queued = 0;
            foreach (var id in campaigns)
            {
                // The campaign first: if the server stops in between, the people are still failed and are found again.
                if (await Campaigns.ExecuteUpdateAsync(
                        c => c.Id == id && (c.Status == WhatsAppCampaignStatus.Sending || c.Status == WhatsAppCampaignStatus.Completed),
                        s => s.SetProperty(c => c.Status, WhatsAppCampaignStatus.Sending), cancellationToken) == 0) continue;
                queued += await Messages.ExecuteUpdateAsync(
                    m => m.CampaignId == id && m.Status == WhatsAppMessageStatus.Failed && m.RetriedAtUtc == null
                        && m.SentAtUtc <= before && m.SentAtUtc >= after && m.Error != null && m.Error.Contains(PersonLimit),
                    s => s.SetProperty(m => m.Status, WhatsAppMessageStatus.Pending).SetProperty(m => m.RetriedAtUtc, nowUtc)
                        .SetProperty(m => m.Error, (string?)null).SetProperty(m => m.ProviderMessageId, (string?)null)
                        .SetProperty(m => m.SentAtUtc, (DateTime?)null).SetProperty(m => m.UpdatedAtUtc, nowUtc),
                    cancellationToken);
            }

            return queued;
        }

        public async Task<int> QueueDueAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
        {
            var retried = await QueueRetriesAsync(nowUtc, cancellationToken);
            var due = await Campaigns.Query()
                .Where(c => c.Status == WhatsAppCampaignStatus.Active
                    || (c.Status == WhatsAppCampaignStatus.Scheduled && c.ScheduledAtUtc <= nowUtc))
                .Select(c => c.Id).ToListAsync(cancellationToken);

            var queued = retried;
            foreach (var id in due)
            {
                // Serializable: the status change and its messages are saved together, or a cancel wins.
                queued += await _unitOfWork.ExecuteInSerializableTransactionAsync(async ct =>
                {
                    var campaign = await Campaigns.TrackedQuery().FirstOrDefaultAsync(c => c.Id == id, ct);
                    if (campaign is null) return 0;
                    List<Candidate> people;
                    if (campaign.Status == WhatsAppCampaignStatus.Scheduled)
                    {
                        people = await AudienceAsync(campaign.Audience!.Value, campaign.BatchId, campaign.LeadStatus, campaign.LeadGroup, ct);
                        // By number, not by lead: two leads sharing a number stay in one batch, where the second is dropped.
                        if (campaign.ShardCount is > 1 and var shards)
                            people = people.Where(p => Shard(NormalisePhone(p.Phone) ?? p.Key, shards) == campaign.ShardIndex).ToList();
                        campaign.Status = WhatsAppCampaignStatus.Sending;
                    }
                    else if (campaign.Status == WhatsAppCampaignStatus.Active)
                    {
                        people = campaign.Trigger switch
                        {
                            WhatsAppCampaignTrigger.NewLead => await NewLeadsAsync(campaign, nowUtc, ct),
                            WhatsAppCampaignTrigger.FeeDue => await FeesDueAsync(campaign, nowUtc, ct),
                            WhatsAppCampaignTrigger.ClassReminder => await ClassesSoonAsync(campaign, nowUtc, ct),
                            WhatsAppCampaignTrigger.DemoReminder => await DemosSoonAsync(campaign, nowUtc, ct),
                            _ => [],
                        };
                    }
                    else return 0;

                    var added = await AddMessagesAsync(campaign, people, ct);
                    await _unitOfWork.SaveChangesAsync(ct);
                    return added;
                }, cancellationToken);
            }

            return queued;
        }

        private async Task<int> AddMessagesAsync(WhatsAppCampaign campaign, List<Candidate> people, CancellationToken cancellationToken)
        {
            if (people.Count == 0) return 0;
            var keys = people.Select(p => p.Key).Distinct().ToList();
            var known = (await Messages.Query().Where(m => m.CampaignId == campaign.Id && keys.Contains(m.DedupeKey))
                .Select(m => m.DedupeKey).ToListAsync(cancellationToken)).ToHashSet();
            var stopped = await StoppedAsync(cancellationToken);
            var variables = Read(campaign.VariablesJson);
            var phones = new HashSet<string>();
            var added = 0;

            foreach (var person in people)
            {
                var phone = NormalisePhone(person.Phone);
                // One send never reaches the same number twice, even for two accounts sharing it.
                if (campaign.Trigger == WhatsAppCampaignTrigger.Once && phone is not null && !phones.Add(phone)) continue;
                if (!known.Add(person.Key)) continue;

                var problem = phone is null ? "No valid mobile number."
                    : stopped.Contains(Tail(phone)) ? "Replied STOP."
                    : null;
                await Messages.AddAsync(new WhatsAppCampaignMessage
                {
                    CampaignId = campaign.Id,
                    DedupeKey = person.Key,
                    RecipientUserId = person.UserId,
                    SourceId = person.SourceId,
                    Name = Clip(person.Name, 200),
                    Phone = phone ?? "",
                    VariablesJson = JsonSerializer.Serialize(variables.ToDictionary(v => v.Key, v => Fill(v.Value, person.Tokens))),
                    Status = problem is null ? WhatsAppMessageStatus.Pending : WhatsAppMessageStatus.Skipped,
                    Error = problem,
                }, cancellationToken);
                if (problem is null) added++;
            }

            return added;
        }

        public async Task<int> GetSendBatchSizeAsync(TimeSpan cycle, CancellationToken cancellationToken = default)
        {
            var perMinute = TryPositiveInt(ConfigOf(await WhatsAppIntegrationAsync(cancellationToken)).GetValueOrDefault("sendRatePerMinute"), DefaultSendRatePerMinute);
            return Math.Max(1, (int)Math.Round(perMinute * cycle.TotalMinutes));
        }

        private Task<Integration?> WhatsAppIntegrationAsync(CancellationToken cancellationToken) =>
            _unitOfWork.Repository<Integration>().Query().FirstOrDefaultAsync(i => i.Key == "whatsapp", cancellationToken);

        private static Dictionary<string, string> ConfigOf(Integration? integration) =>
            string.IsNullOrWhiteSpace(integration?.ConfigJson) ? [] : Read(integration.ConfigJson);

        private async Task<int> MaxBatchRecipientsAsync(CancellationToken cancellationToken) =>
            TryPositiveInt(ConfigOf(await WhatsAppIntegrationAsync(cancellationToken)).GetValueOrDefault("maxBatchRecipients"), DefaultMaxBatchRecipients);

        private static int TryPositiveInt(string? raw, int fallback) => int.TryParse(raw, out var n) && n > 0 ? n : fallback;

        public async Task<int> SendQueuedAsync(DateTime nowUtc, int max, CancellationToken cancellationToken = default)
        {
            // Left in Sending by a restart: WhatsApp may already have it, so it is never sent again.
            var stale = nowUtc.AddMinutes(-10);
            await Messages.ExecuteUpdateAsync(
                m => m.Status == WhatsAppMessageStatus.Sending && m.UpdatedAtUtc < stale,
                s => s.SetProperty(m => m.Status, WhatsAppMessageStatus.Failed)
                    .SetProperty(m => m.Error, "The server stopped while sending. It may have been delivered."),
                cancellationToken);

            max = await AllowedNowAsync(nowUtc, max, cancellationToken);
            var queue = max == 0 ? [] : await Messages.Query()
                .Where(m => m.Status == WhatsAppMessageStatus.Pending
                    && (m.Campaign.Status == WhatsAppCampaignStatus.Sending || m.Campaign.Status == WhatsAppCampaignStatus.Active)
                    && (m.Campaign.RetryAfterUtc == null || m.Campaign.RetryAfterUtc <= nowUtc))
                .OrderBy(m => m.CreatedAtUtc).Take(max)
                .Include(m => m.Campaign)
                .ToListAsync(cancellationToken);

            var attempted = 0;
            if (queue.Count > 0)
            {
                var stopped = await StoppedAsync(cancellationToken);
                foreach (var message in queue)
                {
                    var skip = stopped.Contains(Tail(message.Phone)) ? "Replied STOP." : await NoLongerNeededAsync(message, nowUtc, cancellationToken);
                    if (skip is not null)
                    {
                        await FinishAsync(message.Id, WhatsAppMessageStatus.Pending, WhatsAppMessageStatus.Skipped, null, skip, cancellationToken);
                        continue;
                    }

                    // Claimed only while its campaign is still running, so Pause and Cancel take effect at once.
                    var claimedAt = DateTime.UtcNow;
                    if (await Messages.ExecuteUpdateAsync(
                            m => m.Id == message.Id && m.Status == WhatsAppMessageStatus.Pending
                                && (m.Campaign.Status == WhatsAppCampaignStatus.Sending || m.Campaign.Status == WhatsAppCampaignStatus.Active),
                            s => s.SetProperty(m => m.Status, WhatsAppMessageStatus.Sending).SetProperty(m => m.UpdatedAtUtc, claimedAt),
                            cancellationToken) == 0) continue;

                    attempted++;
                    if (!await SendOneAsync(message, nowUtc, cancellationToken)) break;
                }
            }

            await Campaigns.ExecuteUpdateAsync(
                c => c.Status == WhatsAppCampaignStatus.Sending
                    && !c.Messages.Any(m => m.Status == WhatsAppMessageStatus.Pending || m.Status == WhatsAppMessageStatus.Sending),
                s => s.SetProperty(c => c.Status, WhatsAppCampaignStatus.Completed),
                cancellationToken);
            return attempted;
        }

        public async Task<WhatsAppLimitDto> GetLimitAsync(CancellationToken cancellationToken = default)
        {
            var limit = await _client.GetSendingLimitAsync(cancellationToken);
            return new WhatsAppLimitDto
            {
                Tier = limit.Tier, PerDay = limit.PerDay, Quality = limit.Quality,
                UsedLast24Hours = await UsedTodayAsync(DateTime.UtcNow, cancellationToken),
            };
        }

        /// <summary>Different people messaged in the last 24 hours. Meta counts deliveries, so failed messages are left out.</summary>
        private Task<int> UsedTodayAsync(DateTime nowUtc, CancellationToken cancellationToken)
        {
            var since = nowUtc.AddHours(-24);
            return Messages.Query().Where(m => m.SentAtUtc >= since && m.Status != WhatsAppMessageStatus.Failed)
                .Select(m => m.Phone).Distinct().CountAsync(cancellationToken);
        }

        /// <summary>
        /// How many of <paramref name="max"/> may go out now. Campaigns that must wait get a note and a retry time,
        /// which keeps them out of the queue until then.
        /// </summary>
        private async Task<int> AllowedNowAsync(DateTime nowUtc, int max, CancellationToken cancellationToken)
        {
            var due = await Campaigns.Query()
                .Where(c => (c.Status == WhatsAppCampaignStatus.Sending || c.Status == WhatsAppCampaignStatus.Active)
                    && (c.RetryAfterUtc == null || c.RetryAfterUtc <= nowUtc)
                    && c.Messages.Any(m => m.Status == WhatsAppMessageStatus.Pending))
                .Select(c => new { c.Id, c.TemplateName, c.LastError }).ToListAsync(cancellationToken);
            if (due.Count == 0) return 0;

            var hourAgo = nowUtc.AddHours(-1);
            var running = new List<Guid>();
            foreach (var template in due.GroupBy(c => c.TemplateName))
            {
                // By template, so a refused promotion does not stop fee and class reminders.
                // Meta caps how many offers one person gets from all businesses (131049) and leaves some people out for an
                // experiment (130472). Both are about that person only, so they say nothing about the template.
                var recent = Messages.Query().Where(m => m.Campaign.TemplateName == template.Key && (m.SentAtUtc ?? m.UpdatedAtUtc) >= hourAgo
                    && (m.Error == null || !(m.Error.Contains(PersonLimit) || m.Error.Contains("part of an experiment"))));
                var failed = await recent.CountAsync(m => m.Status == WhatsAppMessageStatus.Failed, cancellationToken);
                var total = failed + await recent.CountAsync(m => m.Status == WhatsAppMessageStatus.Sent
                    || m.Status == WhatsAppMessageStatus.Delivered || m.Status == WhatsAppMessageStatus.Read, cancellationToken);

                var failing = total >= FailureSample && failed * 100 > total * MaxFailedPercent;
                if (failing && !template.Any(c => c.LastError == TryingAgain))
                {
                    var reason = await recent.Where(m => m.Status == WhatsAppMessageStatus.Failed && m.Error != null)
                        .GroupBy(m => m.Error).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefaultAsync(cancellationToken);
                    foreach (var campaign in template)
                        await NoteAsync(campaign.Id, $"On hold: {failed} of the last {total} messages failed. Most common reason: {reason ?? "not given"} A few will be tried again in an hour.",
                            nowUtc.AddHours(1), cancellationToken);
                    continue;
                }

                running.AddRange(template.Select(c => c.Id));
                // The first ones go out as a small test, so a problem shows before hundreds of people are used up.
                if (failing || total < FailureSample) max = Math.Min(max, FailureSample);
            }

            if (running.Count == 0) return 0;
            if ((await _client.GetSendingLimitAsync(cancellationToken)).PerDay is not { } perDay) return max;

            var left = perDay - await UsedTodayAsync(nowUtc, cancellationToken);
            if (left > 0) return Math.Min(max, left);
            foreach (var id in running)
                await NoteAsync(id, $"WhatsApp's daily limit of {perDay} people is reached. The rest go out by themselves as it frees up.",
                    nowUtc.AddMinutes(15), cancellationToken);
            return 0;
        }

        /// <summary>False when the whole account cannot send right now, so the rest should wait.</summary>
        private async Task<bool> SendOneAsync(WhatsAppCampaignMessage message, DateTime nowUtc, CancellationToken cancellationToken)
        {
            try
            {
                var id = await _client.SendTemplateAsync(
                    message.Phone, message.Campaign.TemplateName, message.Campaign.TemplateLanguage, Read(message.VariablesJson),
                    message.Campaign.AsksDetails ? [WhatsAppBotService.InterestYes, WhatsAppBotService.InterestNo] : [], cancellationToken);
                // Already with WhatsApp: record it even if the server is shutting down.
                await FinishAsync(message.Id, WhatsAppMessageStatus.Sending, WhatsAppMessageStatus.Sent, id, null, CancellationToken.None);
                if (message.Campaign.LastError is not null) await NoteAsync(message.CampaignId, null, null, CancellationToken.None);
                return true;
            }
            catch (Exception ex) when (ex is WhatsAppSendException { AccountWide: true } or DomainValidationException)
            {
                await FinishAsync(message.Id, WhatsAppMessageStatus.Sending, WhatsAppMessageStatus.Pending, null, null, CancellationToken.None);
                await NoteAsync(message.CampaignId, ex.Message, nowUtc.AddMinutes(5), CancellationToken.None);
                return false;
            }
            catch (WhatsAppSendException ex)
            {
                await FinishAsync(message.Id, WhatsAppMessageStatus.Sending, WhatsAppMessageStatus.Failed, null, ex.Message, CancellationToken.None);
                return true;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                // No answer: it may have been accepted, and a second copy is worse than a missed one.
                await FinishAsync(message.Id, WhatsAppMessageStatus.Sending, WhatsAppMessageStatus.Failed, null,
                    "No answer from WhatsApp. It may have been delivered.", CancellationToken.None);
                return !cancellationToken.IsCancellationRequested;
            }
        }

        private Task<int> FinishAsync(
            Guid id, WhatsAppMessageStatus from, WhatsAppMessageStatus to, string? providerId, string? error, CancellationToken cancellationToken)
        {
            var now = DateTime.UtcNow;
            var sentAt = to == WhatsAppMessageStatus.Sent ? now : (DateTime?)null;
            var text = error is null ? null : Clip(error, 500);
            return Messages.ExecuteUpdateAsync(
                m => m.Id == id && m.Status == from,
                s => s.SetProperty(m => m.Status, to).SetProperty(m => m.ProviderMessageId, providerId)
                    .SetProperty(m => m.Error, text).SetProperty(m => m.SentAtUtc, sentAt).SetProperty(m => m.UpdatedAtUtc, now),
                cancellationToken);
        }

        private Task<int> NoteAsync(Guid campaignId, string? error, DateTime? retryAfter, CancellationToken cancellationToken)
        {
            var text = error is null ? null : Clip(error, 500);
            return Campaigns.ExecuteUpdateAsync(
                c => c.Id == campaignId,
                s => s.SetProperty(c => c.LastError, text).SetProperty(c => c.RetryAfterUtc, retryAfter),
                cancellationToken);
        }

        /// <summary>A message can wait in the queue, so the fee, class or demo it is about is checked again.</summary>
        private async Task<string?> NoLongerNeededAsync(WhatsAppCampaignMessage message, DateTime nowUtc, CancellationToken cancellationToken)
        {
            switch (message.Campaign.Trigger)
            {
                case WhatsAppCampaignTrigger.FeeDue:
                    return await _unitOfWork.Repository<Invoice>().ExistsAsync(
                        i => i.Id == message.SourceId && i.Status != InvoiceStatus.Paid && i.Status != InvoiceStatus.Cancelled, cancellationToken)
                        ? null : "Already paid or cancelled.";
                case WhatsAppCampaignTrigger.ClassReminder:
                    return await _unitOfWork.Repository<ClassSession>().ExistsAsync(
                        s => s.Id == message.SourceId && s.ScheduledStartAtUtc > nowUtc
                            && (s.Status == SessionStatus.Scheduled || s.Status == SessionStatus.CarriedForward), cancellationToken)
                        ? null : "The class has started or was changed.";
                case WhatsAppCampaignTrigger.DemoReminder:
                    var start = await OpenDemos(nowUtc).Where(b => b.Id == message.SourceId)
                        .Select(b => (DateTime?)b.ClassSession!.ScheduledStartAtUtc).FirstOrDefaultAsync(cancellationToken);
                    return start is not null && message.DedupeKey == DemoKey(message.SourceId!.Value, start.Value)
                        ? null : "The demo has started or was changed.";
                case WhatsAppCampaignTrigger.NewLead:
                    return await _unitOfWork.Repository<Lead>().ExistsAsync(
                        l => l.Id == message.SourceId && l.Status != LeadStatus.Enrolled && l.Status != LeadStatus.Lost, cancellationToken)
                        ? null : "The enquiry is already closed.";
                default:
                    return null;
            }
        }

        // ---------------------------------------------------------------- who gets it

        private static void CheckAudience(WhatsAppAudience audience, Guid? batchId)
        {
            if (audience == WhatsAppAudience.Batch && batchId is null) throw new DomainValidationException("Choose a batch.");
        }

        /// <summary>
        /// Which of <paramref name="shardCount"/> equal slots this key falls in, stable across process
        /// restarts and .NET versions (FNV-1a; string.GetHashCode is randomised per run and unsuitable).
        /// </summary>
        private static int Shard(string key, int shardCount)
        {
            var hash = 2166136261u;
            foreach (var b in System.Text.Encoding.UTF8.GetBytes(key)) hash = (hash ^ b) * 16777619u;
            return (int)(hash % (uint)shardCount);
        }

        private async Task<List<Candidate>> AudienceAsync(
            WhatsAppAudience audience, Guid? batchId, LeadStatus? leadStatus, string? leadGroup, CancellationToken cancellationToken)
        {
            switch (audience)
            {
                case WhatsAppAudience.Batch:
                {
                    var rows = await _unitOfWork.Repository<BatchEnrollment>().Query()
                        .Where(e => e.BatchId == batchId && e.Status == EnrollmentStatus.Active && e.Child.StudentProfile.User.Status == UserStatus.Active)
                        .Select(e => new { Batch = e.Batch.Name, Child = e.Child.FirstName, User = e.Child.StudentProfile.User })
                        .ToListAsync(cancellationToken);
                    return rows.GroupBy(r => r.User.Id).Select(g => Parent(g.First().User, $"user:{g.Key}", null, new()
                    {
                        ["child_name"] = Names(g.Select(r => r.Child)),
                        ["batch_name"] = g.First().Batch,
                    })).ToList();
                }
                case WhatsAppAudience.Leads:
                {
                    var all = _unitOfWork.Repository<Lead>().Query();
                    var groupNames = LeadService.SplitGroups(leadGroup);
                    var leads = await (groupNames.Length == 0 ? all : LeadService.InAnyGroup(all, groupNames))
                        .Where(l => leadStatus == null ? l.Status != LeadStatus.Enrolled && l.Status != LeadStatus.Lost : l.Status == leadStatus)
                        .OrderByDescending(l => l.CreatedAtUtc).ToListAsync(cancellationToken);
                    return leads.Select(ForLead).ToList();
                }
                default:
                {
                    var parents = await _unitOfWork.Repository<User>().Query()
                        .Where(u => u.Role == UserRole.Student && u.Status == UserStatus.Active).ToListAsync(cancellationToken);
                    return parents.Select(u => Parent(u, $"user:{u.Id}", null, [])).ToList();
                }
            }
        }

        private async Task<List<Candidate>> NewLeadsAsync(WhatsAppCampaign campaign, DateTime nowUtc, CancellationToken cancellationToken)
        {
            var before = nowUtc.AddHours(-campaign.Offset);
            var leads = await _unitOfWork.Repository<Lead>().Query()
                .Where(l => l.CreatedAtUtc >= campaign.ActivatedAtUtc && l.CreatedAtUtc <= before
                    && l.Status != LeadStatus.Enrolled && l.Status != LeadStatus.Lost)
                .ToListAsync(cancellationToken);
            return leads.Select(ForLead).ToList();
        }

        private async Task<List<Candidate>> FeesDueAsync(WhatsAppCampaign campaign, DateTime nowUtc, CancellationToken cancellationToken)
        {
            // Daytime in India only, so nobody is woken by a fee message.
            var hour = nowUtc.Add(IstTime.Offset).Hour;
            if (hour is < 9 or >= 20) return [];

            var today = IstTime.DateOf(nowUtc);
            var until = today.AddDays(campaign.Offset);
            var invoices = await _unitOfWork.Repository<Invoice>().Query()
                .Include(i => i.Child).Include(i => i.Installments).Include(i => i.StudentProfile).ThenInclude(p => p.User)
                .Where(i => (i.Status == InvoiceStatus.Pending || i.Status == InvoiceStatus.PartiallyPaid)
                    && i.DueDate >= today && i.DueDate <= until && i.StudentProfile.User.Status == UserStatus.Active)
                .ToListAsync(cancellationToken);

            return invoices.Select(i =>
            {
                var (part, paid) = InstallmentSchedule.Allocate(i.Installments, i.AmountPaid).FirstOrDefault(x => x.Paid < x.Part.Amount);
                var amount = part is null ? i.Amount - i.AmountPaid : part.Amount - paid;
                // The due date is in the key, so each instalment gets its own reminder.
                return Parent(i.StudentProfile.User, $"fee:{i.Id}:{i.DueDate:yyyyMMdd}", i.Id, new()
                {
                    ["child_name"] = i.Child?.FirstName ?? "your child",
                    ["amount"] = (i.Currency == "INR" ? "₹" : i.Currency + " ") + amount.ToString(amount % 1 == 0 ? "#,##0" : "#,##0.00", CultureInfo.InvariantCulture),
                    ["due_date"] = i.DueDate.ToString("d MMM yyyy", CultureInfo.InvariantCulture),
                    ["invoice_number"] = i.InvoiceNumber,
                });
            }).ToList();
        }

        private async Task<List<Candidate>> ClassesSoonAsync(WhatsAppCampaign campaign, DateTime nowUtc, CancellationToken cancellationToken)
        {
            var until = nowUtc.AddHours(campaign.Offset);
            var classes = await _unitOfWork.Repository<ClassSession>().Query()
                .Where(s => s.BatchId != null && (s.Status == SessionStatus.Scheduled || s.Status == SessionStatus.CarriedForward)
                    && s.ScheduledStartAtUtc > nowUtc && s.ScheduledStartAtUtc <= until)
                .Select(s => new { s.Id, BatchId = s.BatchId!.Value, Batch = s.Batch!.Name, s.TeacherProfileId, Start = s.ScheduledStartAtUtc, End = s.ScheduledEndAtUtc })
                .ToListAsync(cancellationToken);
            if (classes.Count == 0) return [];

            var onLeave = await OnLeaveAsync(cancellationToken);
            classes = classes.Where(s => !onLeave(s.Id, s.TeacherProfileId, s.Start, s.End)).ToList();

            var batchIds = classes.Select(s => s.BatchId).Distinct().ToList();
            var classIds = classes.Select(s => s.Id).ToList();
            var enrolled = (await _unitOfWork.Repository<BatchEnrollment>().Query()
                    .Where(e => batchIds.Contains(e.BatchId) && e.Status == EnrollmentStatus.Active && e.Child.StudentProfile.User.Status == UserStatus.Active)
                    .Select(e => new { e.BatchId, e.ChildId, Child = e.Child.FirstName, User = e.Child.StudentProfile.User })
                    .ToListAsync(cancellationToken))
                .ToLookup(e => e.BatchId);
            var absent = (await _unitOfWork.Repository<SessionAttendance>().Query()
                    .Where(a => classIds.Contains(a.ClassSessionId) && a.ChildId != null && a.Status == AttendanceStatus.Absent)
                    .Select(a => new { a.ClassSessionId, ChildId = a.ChildId!.Value })
                    .ToListAsync(cancellationToken))
                .Select(a => (a.ClassSessionId, a.ChildId)).ToHashSet();

            return classes.SelectMany(s => enrolled[s.BatchId]
                .Where(e => !absent.Contains((s.Id, e.ChildId)))
                .GroupBy(e => e.User.Id)
                .Select(g =>
                {
                    var user = g.First().User;
                    var local = Local(s.Start, user.TimeZoneId);
                    // The start is in the key, so a moved class is announced again.
                    return Parent(user, $"class:{s.Id:N}:{s.Start:yyyyMMddHHmm}:{user.Id:N}", s.Id, new()
                    {
                        ["child_name"] = Names(g.Select(e => e.Child)),
                        ["batch_name"] = s.Batch,
                        ["class_date"] = local.ToString("ddd, d MMM", CultureInfo.InvariantCulture),
                        ["class_time"] = local.ToString("h:mm tt", CultureInfo.InvariantCulture),
                    });
                })).ToList();
        }

        private async Task<List<Candidate>> DemosSoonAsync(WhatsAppCampaign campaign, DateTime nowUtc, CancellationToken cancellationToken)
        {
            var until = nowUtc.AddHours(campaign.Offset);
            // Booking or moving a demo makes a new session and sends a confirmation, so the reminder waits an hour after that.
            var confirmed = nowUtc.AddHours(-1);
            var demos = await OpenDemos(nowUtc)
                .Where(b => b.ClassSession!.ScheduledStartAtUtc <= until && b.ClassSession.CreatedAtUtc <= confirmed)
                .Select(b => new { b.Id, b.ParentName, b.ParentPhone, b.ChildName, Session = b.ClassSession! })
                .ToListAsync(cancellationToken);
            if (demos.Count == 0) return [];

            var onLeave = await OnLeaveAsync(cancellationToken);
            // Same link as DemoBookingService.BuildStableJoinUrl, which the demo emails use.
            var api = (_configuration["Api:BaseUrl"] ?? "http://localhost:5288").TrimEnd('/');
            return demos
                .Where(d => !onLeave(d.Session.Id, d.Session.TeacherProfileId, d.Session.ScheduledStartAtUtc, d.Session.ScheduledEndAtUtc))
                .Select(d =>
                {
                    var start = d.Session.ScheduledStartAtUtc;
                    var local = Local(start, null);
                    return new Candidate(DemoKey(d.Id, start), d.ParentName, d.ParentPhone, null, d.Id, new()
                    {
                        ["parent_name"] = Greeting(d.ParentName),
                        ["child_name"] = string.IsNullOrWhiteSpace(d.ChildName) ? "your child" : d.ChildName.Trim(),
                        ["demo_date"] = local.ToString("ddd, d MMM", CultureInfo.InvariantCulture),
                        ["demo_time"] = local.ToString("h:mm tt", CultureInfo.InvariantCulture),
                        ["demo_link"] = $"{api}/api/demo-bookings/{d.Id}/join",
                    });
                }).ToList();
        }

        /// <summary>Booked demos that have not started and are still going ahead.</summary>
        private IQueryable<DemoBooking> OpenDemos(DateTime nowUtc) => _unitOfWork.Repository<DemoBooking>().Query()
            .Where(b => b.ConversionStatus != ConversionStatus.NotInterested && b.ClassSession!.ScheduledStartAtUtc > nowUtc
                && (b.ClassSession.Status == SessionStatus.Scheduled || b.ClassSession.Status == SessionStatus.CarriedForward));

        /// <summary>The start is in the key, so a moved demo is announced again.</summary>
        private static string DemoKey(Guid bookingId, DateTime start) => $"demo:{bookingId:N}:{start:yyyyMMddHHmm}";

        /// <summary>Same rule as the email reminder: no message for a class whose teacher is, or may be, on leave.</summary>
        private async Task<Func<Guid, Guid, DateTime, DateTime, bool>> OnLeaveAsync(CancellationToken cancellationToken)
        {
            var leaves = await _unitOfWork.Repository<LeaveRequest>().Query()
                .Where(l => l.Status == LeaveStatus.Pending || l.Status == LeaveStatus.Approved)
                .Select(l => new { l.TeacherProfileId, l.IsClassWise, l.StartAtUtc, l.EndAtUtc, Sessions = l.Sessions.Select(x => x.ClassSessionId).ToList() })
                .ToListAsync(cancellationToken);
            return (sessionId, teacherId, start, end) => leaves.Any(l => l.IsClassWise
                ? l.Sessions.Contains(sessionId)
                : l.TeacherProfileId == teacherId && l.StartAtUtc < end && l.EndAtUtc > start);
        }

        private static Candidate Parent(User user, string key, Guid? sourceId, Dictionary<string, string> tokens)
        {
            var name = $"{user.FirstName} {user.LastName}".Trim();
            tokens["parent_name"] = Greeting(user.FirstName);
            return new Candidate(key, name, user.Phone, user.Id, sourceId, tokens);
        }

        private static Candidate ForLead(Lead lead) => new($"lead:{lead.Id}", lead.Name, lead.Phone, null, lead.Id, new()
        {
            ["parent_name"] = Greeting(lead.Name),
        });

        /// <summary>The {tokens} each kind of message can fill in. The screen offers the same ones.</summary>
        private static string[] TokensFor(WhatsAppCampaignTrigger trigger, WhatsAppAudience? audience) => (trigger, audience) switch
        {
            (WhatsAppCampaignTrigger.FeeDue, _) => ["parent_name", "child_name", "amount", "due_date", "invoice_number"],
            (WhatsAppCampaignTrigger.ClassReminder, _) => ["parent_name", "child_name", "batch_name", "class_date", "class_time"],
            (WhatsAppCampaignTrigger.DemoReminder, _) => ["parent_name", "child_name", "demo_date", "demo_time", "demo_link"],
            (WhatsAppCampaignTrigger.Once, WhatsAppAudience.Batch) => ["parent_name", "child_name", "batch_name"],
            _ => ["parent_name"],
        };

        // ---------------------------------------------------------------- webhook

        public async Task<IReadOnlyList<WhatsAppUndelivered>> ApplyReceiptsAsync(byte[] body, CancellationToken cancellationToken = default)
        {
            var others = new List<WhatsAppUndelivered>();
            foreach (var (id, status, error, phone) in Receipts(body))
            {
                var now = DateTime.UtcNow;
                if (status == WhatsAppMessageStatus.Failed)
                {
                    var text = Clip(error ?? "WhatsApp could not deliver it.", 500);
                    await Messages.ExecuteUpdateAsync(
                        m => m.ProviderMessageId == id && m.Status == WhatsAppMessageStatus.Sent,
                        s => s.SetProperty(m => m.Status, status).SetProperty(m => m.Error, text).SetProperty(m => m.UpdatedAtUtc, now),
                        cancellationToken);
                    if (phone is not null && !await Messages.ExistsAsync(m => m.ProviderMessageId == id, cancellationToken))
                        others.Add(new WhatsAppUndelivered(id, phone, text));
                    continue;
                }

                // Receipts can arrive out of order, so a status only ever moves forward.
                await Messages.ExecuteUpdateAsync(
                    m => m.ProviderMessageId == id && (m.Status == WhatsAppMessageStatus.Sent
                        || (status == WhatsAppMessageStatus.Read && m.Status == WhatsAppMessageStatus.Delivered)),
                    s => s.SetProperty(m => m.Status, status).SetProperty(m => m.UpdatedAtUtc, now),
                    cancellationToken);
            }

            return others;
        }

        private static List<(string Id, WhatsAppMessageStatus Status, string? Error, string? Phone)> Receipts(byte[] body)
        {
            var result = new List<(string, WhatsAppMessageStatus, string?, string?)>();
            using var document = JsonDocument.Parse(body);
            foreach (var entry in WhatsAppBotService.Items(document.RootElement, "entry"))
            foreach (var change in WhatsAppBotService.Items(entry, "changes"))
            {
                if (WhatsAppBotService.Child(change, "value") is not { } value) continue;
                foreach (var item in WhatsAppBotService.Items(value, "statuses"))
                {
                    var status = WhatsAppBotService.Text(item, "status") switch
                    {
                        "delivered" => WhatsAppMessageStatus.Delivered,
                        "read" => WhatsAppMessageStatus.Read,
                        "failed" => WhatsAppMessageStatus.Failed,
                        _ => (WhatsAppMessageStatus?)null,
                    };
                    if (status is null || WhatsAppBotService.Text(item, "id") is not { Length: > 0 and <= 256 } id) continue;
                    var error = WhatsAppBotService.Items(item, "errors").Select(e => WhatsAppBotService.Text(e, "title")).FirstOrDefault();
                    result.Add((id, status.Value, error, WhatsAppBotService.Text(item, "recipient_id")));
                }
            }

            return result;
        }

        public async Task NoteInterestAsync(WhatsAppInbound message, CancellationToken cancellationToken = default)
        {
            if (message.ChoiceId is not (WhatsAppBotService.InterestYes or WhatsAppBotService.DemoCall) || message.ContextId is null) return;
            var now = DateTime.UtcNow;
            await Messages.ExecuteUpdateAsync(
                m => m.ProviderMessageId == message.ContextId && m.InterestedAtUtc == null,
                s => s.SetProperty(m => m.InterestedAtUtc, now), cancellationToken);
        }

        public async Task<string?> HandleOptOutAsync(WhatsAppInbound message, CancellationToken cancellationToken = default)
        {
            var word = message.Text?.Trim().TrimEnd('.', '!').ToUpperInvariant();
            var stop = word is "STOP" or "UNSUBSCRIBE" or "STOP PROMOTIONS" or "OPT OUT";
            if (!stop && word != "START") return null;

            var tail = Tail(Digits(message.From));
            var optOuts = _unitOfWork.Repository<WhatsAppOptOut>();
            var known = await optOuts.ExistsAsync(o => o.PhoneTail == tail, cancellationToken);
            if (stop)
            {
                if (!known)
                {
                    await optOuts.AddAsync(new WhatsAppOptOut { PhoneTail = tail }, cancellationToken);
                    await _unitOfWork.SaveChangesAsync(cancellationToken);
                }

                return "You will not get any more updates from ACE Education (I) on WhatsApp. Reply START to get them again.";
            }

            if (!known) return null;
            await optOuts.ExecuteHardDeleteAsync(o => o.PhoneTail == tail, cancellationToken);
            return "Welcome back. You will get updates from ACE Education (I) on WhatsApp again.";
        }

        // ---------------------------------------------------------------- helpers

        private async Task<HashSet<string>> StoppedAsync(CancellationToken cancellationToken) =>
            (await _unitOfWork.Repository<WhatsAppOptOut>().Query().Select(o => o.PhoneTail).ToListAsync(cancellationToken)).ToHashSet();

        /// <summary>
        /// Digits with the country code, or null. Numbers written without one are Indian mobiles; one
        /// with a + or 00 is kept as it is.
        /// </summary>
        public static string? NormalisePhone(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var digits = Digits(raw);
            var international = raw.TrimStart().StartsWith('+');
            if (!international && digits.StartsWith("00", StringComparison.Ordinal))
            {
                digits = digits[2..];
                international = true;
            }

            if (!international)
            {
                if (digits.Length == 11 && digits[0] == '0') digits = digits[1..];
                if (digits.Length == 10) digits = "91" + digits;
            }

            if (digits.Length is < 8 or > 15 || digits[0] == '0') return null;
            if (digits.StartsWith("91", StringComparison.Ordinal) && (digits.Length != 12 || digits[2] < '6')) return null;
            // Ten digits or fewer without a + cannot be told apart from a mistyped Indian number.
            return !international && digits.Length < 11 ? null : digits;
        }

        private static string Digits(string value) => new(value.Where(char.IsAsciiDigit).ToArray());

        private static string Tail(string digits) => digits.Length > 10 ? digits[^10..] : digits;

        /// <summary>Some leads were saved with a number or a placeholder instead of a name.</summary>
        private static string Greeting(string? name) =>
            name is null || !name.Any(char.IsLetter) || name.StartsWith("WhatsApp", StringComparison.OrdinalIgnoreCase) ? "Parent" : name.Trim();

        private static string Names(IEnumerable<string> names) => string.Join(" and ", names.Distinct());

        private static DateTime Local(DateTime utc, string? zone) =>
            zone is not null && TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var found)
                ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), found)
                : utc.Add(IstTime.Offset);

        /// <summary>WhatsApp rejects line breaks, tabs and long runs of spaces inside a variable.</summary>
        private static string Fill(string value, Dictionary<string, string> tokens) =>
            Clip(Spaces().Replace(TokenPattern().Replace(value, m => tokens.GetValueOrDefault(m.Groups[1].Value, "")), " ").Trim(), 300);

        private static Dictionary<string, string> Read(string json) =>
            JsonSerializer.Deserialize<Dictionary<string, string?>>(json)?.ToDictionary(p => p.Key, p => p.Value ?? "") ?? [];

        private static string Clip(string value, int max) => WhatsAppBotService.Clip(value, max);

        [GeneratedRegex(@"\{(\w+)\}")]
        private static partial Regex TokenPattern();

        [GeneratedRegex(@"^[a-z0-9_]{1,60}$")]
        private static partial Regex TemplateName();

        [GeneratedRegex(@"\{\{\s*(\w+)\s*\}\}")]
        private static partial Regex Blank();

        [GeneratedRegex(@"\s+")]
        private static partial Regex Spaces();
    }
}
