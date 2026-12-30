using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Dto.Marketing;
using iucs.ace.application.Dto.WhatsApp;
using iucs.ace.domain.Entities.Integrations;
using iucs.ace.domain.Entities.Marketing;
using iucs.ace.domain.Entities.WhatsApp;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    /// <summary>
    /// One message from the webhook. ChoiceId is set when the parent tapped a button or list row;
    /// ContextId is the message they answered. Attachment says what they sent when ACE can't show it ("a photo").
    /// </summary>
    public record WhatsAppInbound(
        string MessageId, string From, string? Name, string? Text, string? ChoiceId, string? ContextId = null, string? Attachment = null);

    /// <summary>A message from someone whose WhatsApp username hides their number. UserId is Meta's id for them.</summary>
    public record WhatsAppUnnumbered(string MessageId, string UserId);

    /// <summary>What to send back, and the lead it touched. Alert is true for a new lead or a call/visit request.</summary>
    public record WhatsAppOutcome(string To, WhatsAppReply Reply, LeadDto Lead, bool Alert);

    public interface IWhatsAppBotService
    {
        Task<WhatsAppBotSettingsDto> GetSettingsAsync(CancellationToken cancellationToken = default);
        Task<WhatsAppBotSettingsDto> SaveSettingsAsync(SaveWhatsAppBotSettingsRequest request, CancellationToken cancellationToken = default);
        Task<WhatsAppBotSettingsDto> SaveAnswerAsync(string key, SaveWhatsAppMenuAnswerRequest request, CancellationToken cancellationToken = default);
        Task<bool> VerifyTokenMatchesAsync(string? token, CancellationToken cancellationToken = default);
        Task<bool> IsSignedAsync(byte[] body, string? signatureHeader, CancellationToken cancellationToken = default);
        Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default);
        Task<bool> IsInterestReplyAsync(WhatsAppInbound message, CancellationToken cancellationToken = default);

        /// <summary>
        /// Records the message and updates the lead. Null when this message id was already handled.
        /// <paramref name="quiet"/> only saves it for staff, for while the menu bot is off.
        /// </summary>
        Task<WhatsAppOutcome?> HandleAsync(WhatsAppInbound message, bool quiet = false, CancellationToken cancellationToken = default);

        /// <summary>True the first time it is asked about this id, so one event is never acted on twice.</summary>
        Task<bool> ClaimAsync(string id, CancellationToken cancellationToken = default);
    }

    public partial class WhatsAppBotService : IWhatsAppBotService
    {
        /// <summary>The academy's own welcome (client's text, 2026-12-29). An admin can replace it on the WhatsApp Bot screen.</summary>
        public const string DefaultGreeting =
            "🌟 *Welcome to ACE Education (I)!* 🌟\n\n" +
            "We offer specialised online learning programs for children aged 3 to 12 years.\n\n" +
            "📚 *Our programs*\n" +
            "• *Phonics & Reading:* Junior Reader, Senior Reader\n" +
            "• *English Grammar:* Level 1 (Grades 1 & 2), Level 2 (Grades 3 & 4)\n" +
            "• *Creative Writing:* Level 1, Level 2\n" +
            "• *Mathematics:* Maths Tables Workshop, Mental Maths\n" +
            "• *Communication:* Public Speaking\n" +
            "• *General Knowledge:* GK Program\n" +
            "• *For parents:* Certified Phonics Workshop\n\n" +
            "📲 Reply *INTERESTED* and our academic counsellor will help you choose the right program, or pick an option from the menu.";

        /// <summary>The fixed topics. Default answers state no fees or timings, so nothing untrue is sent before an admin edits them.</summary>
        private static readonly WhatsAppMenuAnswerDto[] Defaults =
        [
            new() { Key = "courses", Title = "Courses", IsActive = true, Answer = "We teach children online: phonics, grammar, maths and creative writing. Book a call and we will help you choose." },
            new() { Key = "fees", Title = "Fees", IsActive = true, Answer = "Fees depend on the course and plan. Book a call and our team will share the current details." },
            new() { Key = "timings", Title = "Class timings", IsActive = true, Answer = "Class timings depend on the course and batch. Book a call and our team will find a slot that suits your child." },
            new() { Key = "location", Title = "Location", IsActive = true, Answer = "Our classes are taught online, so your child can join from home." },
        ];

        private static readonly Dictionary<string, string> CallTimes = new()
        {
            ["call:morning"] = "Morning",
            ["call:afternoon"] = "Afternoon",
            ["call:evening"] = "Evening",
        };

        private static readonly WhatsAppOption MenuOption = new("menu", "Main menu");

        private readonly IUnitOfWork _unitOfWork;
        private readonly ILeadService _leads;
        private readonly IPinVault _vault;
        private readonly IStoreService _store;
        private readonly IDemoBookingService _demos;
        private readonly ISessionService _sessions;

        public WhatsAppBotService(IUnitOfWork unitOfWork, ILeadService leads, IPinVault vault, IStoreService store, IDemoBookingService demos, ISessionService sessions)
        {
            _store = store;
            _demos = demos;
            _sessions = sessions;
            _unitOfWork = unitOfWork;
            _leads = leads;
            _vault = vault;
        }

        public async Task<WhatsAppBotSettingsDto> GetSettingsAsync(CancellationToken cancellationToken = default)
        {
            var settings = await SettingsAsync(cancellationToken);
            var integration = await _unitOfWork.Repository<Integration>().Query()
                .FirstOrDefaultAsync(i => i.Key == "whatsapp", cancellationToken);
            var config = string.IsNullOrWhiteSpace(integration?.ConfigJson)
                ? null
                : JsonSerializer.Deserialize<Dictionary<string, string?>>(integration.ConfigJson);

            return new WhatsAppBotSettingsDto
            {
                IsEnabled = settings?.IsEnabled ?? false,
                Greeting = settings?.Greeting ?? DefaultGreeting,
                HasVerifyToken = Reveal(settings?.VerifyTokenProtected) is not null,
                HasAppSecret = Reveal(settings?.AppSecretProtected) is not null,
                CanSend = integration is { IsEnabled: true }
                    && !string.IsNullOrWhiteSpace(config?.GetValueOrDefault("phoneNumberId"))
                    && !string.IsNullOrWhiteSpace(config?.GetValueOrDefault("accessToken")),
                Answers = await AnswersAsync(cancellationToken),
            };
        }

        public async Task<WhatsAppBotSettingsDto> SaveSettingsAsync(SaveWhatsAppBotSettingsRequest request, CancellationToken cancellationToken = default)
        {
            var settings = await _unitOfWork.Repository<WhatsAppBotSettings>().FirstOrDefaultAsync(s => true, cancellationToken);
            if (settings is null)
            {
                settings = new WhatsAppBotSettings();
                await _unitOfWork.Repository<WhatsAppBotSettings>().AddAsync(settings, cancellationToken);
            }

            settings.IsEnabled = request.IsEnabled;
            settings.Greeting = string.IsNullOrWhiteSpace(request.Greeting) ? null : request.Greeting.Trim();
            if (!string.IsNullOrWhiteSpace(request.VerifyToken))
                settings.VerifyTokenProtected = _vault.Protect(request.VerifyToken.Trim());
            if (!string.IsNullOrWhiteSpace(request.AppSecret))
                settings.AppSecretProtected = _vault.Protect(request.AppSecret.Trim());

            if (settings.IsEnabled && (Reveal(settings.VerifyTokenProtected) is null || Reveal(settings.AppSecretProtected) is null))
                throw new DomainValidationException("Add the verify token and the app secret before switching the bot on.");

            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return await GetSettingsAsync(cancellationToken);
        }

        public async Task<WhatsAppBotSettingsDto> SaveAnswerAsync(string key, SaveWhatsAppMenuAnswerRequest request, CancellationToken cancellationToken = default)
        {
            if (!Defaults.Any(d => d.Key == key))
                throw new NotFoundException("That menu option does not exist.");
            if (string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.Answer))
                throw new DomainValidationException("Add both the menu label and the answer.");

            var row = await _unitOfWork.Repository<WhatsAppMenuAnswer>().FirstOrDefaultAsync(a => a.Key == key, cancellationToken);
            if (row is null)
            {
                row = new WhatsAppMenuAnswer { Key = key };
                await _unitOfWork.Repository<WhatsAppMenuAnswer>().AddAsync(row, cancellationToken);
            }

            row.Title = request.Title.Trim();
            row.Answer = request.Answer.Trim();
            row.IsActive = request.IsActive;
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return await GetSettingsAsync(cancellationToken);
        }

        public async Task<bool> VerifyTokenMatchesAsync(string? token, CancellationToken cancellationToken = default)
        {
            var expected = Reveal((await SettingsAsync(cancellationToken))?.VerifyTokenProtected);
            return expected is not null && token is not null
                && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(token));
        }

        public async Task<bool> IsSignedAsync(byte[] body, string? signatureHeader, CancellationToken cancellationToken = default)
        {
            var secret = Reveal((await SettingsAsync(cancellationToken))?.AppSecretProtected);
            if (secret is null || string.IsNullOrEmpty(signatureHeader)) return false;
            var expected = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));
            return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(signatureHeader));
        }

        public async Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default) =>
            (await SettingsAsync(cancellationToken))?.IsEnabled ?? false;

        public async Task<bool> ClaimAsync(string id, CancellationToken cancellationToken = default)
        {
            var processed = _unitOfWork.Repository<WhatsAppInboundMessage>();
            var key = Clip(id, 256);
            if (await processed.ExistsAsync(m => m.MessageId == key, cancellationToken)) return false;
            await processed.AddAsync(new WhatsAppInboundMessage { MessageId = key }, cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return true;
        }

        public async Task<WhatsAppOutcome?> HandleAsync(WhatsAppInbound message, bool quiet = false, CancellationToken cancellationToken = default)
        {
            var processed = _unitOfWork.Repository<WhatsAppInboundMessage>();
            if (await processed.ExistsAsync(m => m.MessageId == message.MessageId, cancellationToken)) return null;

            Turn? turn;
            if (message.Attachment is not null && string.IsNullOrWhiteSpace(message.Text))
            {
                // The open question, if any, stays open: the typed answer that follows still counts for it.
                turn = new Turn(quiet ? NoReply : new WhatsAppReply($"Sorry, we can't open {message.Attachment} here. Please type your message instead.", await MenuAsync(cancellationToken)),
                    $"Sent {message.Attachment} (ACE can't show it)", false);
            }
            else if (quiet || await IsAnsweringStaffAsync(message, cancellationToken))
            {
                turn = new Turn(NoReply, string.IsNullOrWhiteSpace(message.Text) ? "Tapped a menu button" : "Wrote: " + Clip(message.Text.Trim(), 1000), false);
            }
            else
            {
                turn = await InterestTurnAsync(message, cancellationToken);
                if (ReferenceEquals(turn, Ignored)) return null;
            }

            if (turn is null)
            {
                var greeting = (await SettingsAsync(cancellationToken))?.Greeting ?? DefaultGreeting;
                var answers = (await AnswersAsync(cancellationToken)).Where(a => a.IsActive).ToList();
                var (reply, note, request) = Step(message, greeting, answers);
                var intro = TryParseIntroDetails(message.Text);
                turn = new Turn(reply, note, request || intro?.RequestsCallback == true, intro?.Apply);
            }

            // Staged first so it is saved together with the lead change below.
            if (!turn.Recorded) await processed.AddAsync(new WhatsAppInboundMessage { MessageId = message.MessageId }, cancellationToken);
            var (lead, created) = await RecordAsync(message, turn, cancellationToken);

            return new WhatsAppOutcome(message.From, turn.Reply, lead, created || turn.Request);
        }

        /// <summary>Saved for staff to answer; the bot itself says nothing.</summary>
        public static readonly WhatsAppReply NoReply = new("", []);

        /// <summary>
        /// A typed message in the day after staff wrote is for them, so the menu stays out of it. "Menu" still opens it.
        /// While a question is open, the message is for staff only if they wrote after it was asked.
        /// </summary>
        private async Task<bool> IsAnsweringStaffAsync(WhatsAppInbound message, CancellationToken cancellationToken)
        {
            var text = message.Text?.Trim();
            if (message.ChoiceId is not null || string.IsNullOrEmpty(text) || text.Equals("menu", StringComparison.OrdinalIgnoreCase)) return false;
            if (await FindLeadIdAsync(message.From, null, cancellationToken) is not { } id) return false;
            var notes = await _unitOfWork.Repository<Lead>().Query().Where(l => l.Id == id).Select(l => l.Notes).FirstOrDefaultAsync(cancellationToken);
            if (!(WhatsAppLog.LastAtUtc(notes, sent: true) >= DateTime.UtcNow.AddDays(-1))) return false;
            return !await HasOpenFormAsync(message.From, cancellationToken) || WhatsAppLog.StaffWroteLast(notes);
        }

        /// <summary>The menu itself. Stateless: each button id says where the parent is.</summary>
        private static (WhatsAppReply Reply, string Note, bool Request) Step(
            WhatsAppInbound message, string greeting, List<WhatsAppMenuAnswerDto> answers)
        {
            var choice = message.ChoiceId ?? "";

            var answer = answers.FirstOrDefault(a => choice == "faq:" + a.Key);
            if (answer is not null)
            {
                return (new WhatsAppReply(answer.Answer, [new("call", "Book a call"), MenuOption]),
                    $"Asked about {answer.Title}", false);
            }

            if (choice == "call")
            {
                return (AskCallTime(),
                    "Chose Book a counselling call", false);
            }

            if (CallTimes.TryGetValue(choice, out var time))
            {
                return (new WhatsAppReply("Thank you. Our team will call you to confirm the time.", [MenuOption]),
                    $"CALLBACK REQUESTED: {time}", true);
            }

            var options = answers.Select(a => new WhatsAppOption("faq:" + a.Key, a.Title))
                .Prepend(BookDemoOption)
                .Append(new WhatsAppOption("call", "Book a call"))
                .ToList();
            var note = choice.Length == 0 && !string.IsNullOrWhiteSpace(message.Text)
                ? "Wrote: " + Clip(message.Text.Trim(), 1000)
                : "Opened the menu";
            return (new WhatsAppReply(greeting, options, "Menu"), note, false);
        }

        private async Task<(LeadDto Lead, bool Created)> RecordAsync(
            WhatsAppInbound message, Turn turn, CancellationToken cancellationToken)
        {
            var (_, note, request, apply) = turn;
            var india = DateTime.UtcNow.AddHours(5.5);

            var id = await FindLeadIdAsync(message.From, turn.DemoId, cancellationToken);

            var lead = id is null
                ? null
                : await _unitOfWork.Repository<Lead>().FirstOrDefaultAsync(l => l.Id == id, cancellationToken);
            // The answers that follow go to the newest lead, so the first child's details stay as they are.
            var sibling = lead is not null && turn.Child is not null && await IsForAnotherChildAsync(lead, turn.Child, cancellationToken) ? lead : null;
            if (sibling is not null) lead = null;
            var created = lead is null;
            lead ??= new Lead
            {
                Name = sibling is not null ? sibling.Name : string.IsNullOrWhiteSpace(message.Name) ? "WhatsApp enquiry" : Clip(message.Name.Trim(), 100),
                Phone = Clip("+" + Digits(message.From), 30),
                Source = "whatsapp",
                Message = sibling is not null || string.IsNullOrWhiteSpace(message.Text) ? null : Clip(message.Text.Trim(), 1000),
            };

            apply?.Invoke(lead);
            lead.Notes = WhatsAppLog.Append(lead.Notes, note);

            if (request)
            {
                lead.WantsCall = true;
                lead.FollowUpOn = DateOnly.FromDateTime(india);
                if (lead.Status == LeadStatus.Lost) lead.Status = LeadStatus.New;
                lead.Score = LeadScorer.Score(lead).Score;
            }

            if (created) return (await _leads.IntakeAsync(lead, cancellationToken), true);

            var saved = await _leads.UpdateAsync(lead.Id, new UpdateLeadRequest
            {
                Status = lead.Status,
                FollowUpOn = lead.FollowUpOn,
                Notes = lead.Notes,
            }, cancellationToken);
            // An enrolled family keeps its status, but the request still needs a date to be seen.
            if (request && saved.FollowUpOn is null)
            {
                lead.FollowUpOn = DateOnly.FromDateTime(india);
                await _unitOfWork.SaveChangesAsync(cancellationToken);
                saved.FollowUpOn = lead.FollowUpOn;
            }

            return (saved, false);
        }

        /// <summary>The lead of the given demo, otherwise the parent's newest one.</summary>
        private async Task<Guid?> FindLeadIdAsync(string from, Guid? demoId, CancellationToken cancellationToken)
        {
            var sameDigits = LeadService.PhonePattern(PhoneTail(from));
            var known = await _unitOfWork.Repository<Lead>().Query()
                .Where(l => l.Phone != null && EF.Functions.Like(l.Phone, sameDigits))
                .OrderByDescending(l => l.CreatedAtUtc)
                .Select(l => new { l.Id, l.Phone, l.DemoBookingId })
                .ToListAsync(cancellationToken);
            var own = known.Where(l => IsSameNumber(l.Phone!, from)).ToList();
            return ((demoId is null ? null : own.FirstOrDefault(l => l.DemoBookingId == demoId)) ?? own.FirstOrDefault())?.Id;
        }

        /// <summary>Reads the Cloud API webhook body. Delivery and read receipts carry no messages and give an empty list.</summary>
        public static List<WhatsAppInbound> Parse(byte[] body)
        {
            var result = new List<WhatsAppInbound>();
            using var document = JsonDocument.Parse(body);
            foreach (var entry in Items(document.RootElement, "entry"))
            foreach (var change in Items(entry, "changes"))
            {
                if (Child(change, "value") is not { } value) continue;
                var names = new Dictionary<string, string>();
                foreach (var contact in Items(value, "contacts"))
                {
                    var waId = Text(contact, "wa_id") ?? Text(contact, "user_id");
                    var name = Child(contact, "profile") is { } profile ? Text(profile, "name") : null;
                    if (waId is not null && name is not null) names[waId] = name;
                }

                foreach (var message in Items(value, "messages"))
                {
                    var id = Text(message, "id");
                    var userId = Text(message, "from_user_id");
                    var shared = SharedNumber(message);
                    var from = Text(message, "from") ?? shared;
                    var type = Text(message, "type");
                    // A reaction or sticker says nothing to answer; the others are notices, not messages.
                    if (type is "reaction" or "sticker" or "system" or "edit" or "revoke") continue;
                    if (id is null or { Length: > 256 } || from is null || from.Length is < 8 or > 15 || !from.All(char.IsAsciiDigit)) continue;

                    // A tap on a template's own button arrives as a "button" message carrying its label.
                    var text = Child(message, "text") is { } t ? Text(t, "body")
                        : Child(message, "button") is { } button ? Text(button, "text")
                        : type is not null && Child(message, type) is { } media ? Text(media, "caption") : null;
                    string? choice = null;
                    if (Child(message, "interactive") is { } interactive
                        && (Child(interactive, "button_reply") ?? Child(interactive, "list_reply")) is { } picked)
                    {
                        choice = Text(picked, "id");
                    }

                    // Only our own ids count; a plain template button sends its label as the payload.
                    if (Child(message, "button") is not null && ChoiceForLabel(text) is { } labelled) choice = labelled;
                    else if (Child(message, "button") is { } tapped && Text(tapped, "payload") is InterestYes or InterestNo)
                        choice = Text(Child(message, "button")!.Value, "payload");
                    // The welcome message asks parents to reply INTERESTED.
                    else if (choice is null && SaysInterested(text)) choice = InterestYes;

                    var attachment = shared is not null ? null : type switch
                    {
                        null or "text" or "button" or "interactive" => null,
                        "image" => "a photo",
                        "video" => "a video",
                        "audio" => "a voice message",
                        "document" => "a file",
                        "location" => "a location",
                        "contacts" => "a contact",
                        _ => "this kind of message",
                    };
                    result.Add(new WhatsAppInbound(id, from, names.GetValueOrDefault(from) ?? (userId is null ? null : names.GetValueOrDefault(userId)), text, choice,
                        Child(message, "context") is { } context ? Text(context, "id") : null, attachment));
                }
            }

            return result;
        }

        /// <summary>Messages with no phone number: the sender uses a WhatsApp username and is new to this number.</summary>
        public static List<WhatsAppUnnumbered> ParseUnnumbered(byte[] body)
        {
            using var document = JsonDocument.Parse(body);
            return Items(document.RootElement, "entry").SelectMany(e => Items(e, "changes"))
                .Select(c => Child(c, "value")).Where(v => v is not null).SelectMany(v => Items(v!.Value, "messages"))
                .Where(m => Text(m, "from") is null && SharedNumber(m) is null && Text(m, "type") is not ("reaction" or "sticker" or "system" or "edit" or "revoke"))
                .Select(m => (Id: Text(m, "id"), User: Text(m, "from_user_id")))
                .Where(m => m.Id is { Length: <= 256 } && m.User is { Length: > 3 and <= 140 })
                .Select(m => new WhatsAppUnnumbered(m.Id!, m.User!)).ToList();
        }

        /// <summary>
        /// The sender's own number, given with WhatsApp's "share my number" button. A contact card they
        /// chose themselves ("other") can be anybody's, so it is not taken as theirs.
        /// </summary>
        private static string? SharedNumber(JsonElement message)
        {
            var card = Items(message, "contacts").FirstOrDefault(c => Text(c, "origin") == "contact_request");
            var phone = Items(card, "phones").FirstOrDefault();
            return Text(phone, "wa_id") ?? (Text(phone, "phone") is { } typed ? Digits(typed) : null);
        }

        internal static JsonElement? Child(JsonElement parent, string name) =>
            parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var child) && child.ValueKind == JsonValueKind.Object
                ? child
                : null;

        internal static IEnumerable<JsonElement> Items(JsonElement parent, string name) =>
            parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array
                ? array.EnumerateArray()
                : Enumerable.Empty<JsonElement>();

        internal static string? Text(JsonElement parent, string name) =>
            parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        private Task<WhatsAppBotSettings?> SettingsAsync(CancellationToken cancellationToken) =>
            _unitOfWork.Repository<WhatsAppBotSettings>().Query().FirstOrDefaultAsync(cancellationToken);

        private async Task<List<WhatsAppMenuAnswerDto>> AnswersAsync(CancellationToken cancellationToken)
        {
            var saved = await _unitOfWork.Repository<WhatsAppMenuAnswer>().Query().ToListAsync(cancellationToken);
            return Defaults.Select(d => saved.FirstOrDefault(s => s.Key == d.Key) is { } row
                ? new WhatsAppMenuAnswerDto { Key = d.Key, Title = row.Title, Answer = row.Answer, IsActive = row.IsActive }
                : d).ToList();
        }

        private string? Reveal(string? value) => value is null ? null : _vault.TryReveal(value);

        private static string Digits(string value) => new(value.Where(char.IsDigit).ToArray());

        /// <summary>Never ends in half an emoji: PostgreSQL refuses such text.</summary>
        internal static string Clip(string value, int max) =>
            value.Length <= max ? value : value[..(char.IsHighSurrogate(value[max - 1]) ? max - 1 : max)];
    }
}
