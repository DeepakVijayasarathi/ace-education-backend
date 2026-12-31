using System.Security.Cryptography;
using System.Text;
using iucs.ace.application.Common;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Dto.WhatsApp;
using iucs.ace.application.Helper;
using iucs.ace.application.Services;
using iucs.ace.domain.Data;
using iucs.ace.domain.Data.Interceptors;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Admission;
using iucs.ace.domain.Entities.Marketing;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Entities.WhatsApp;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace iucs.ace.tests
{
    public class WhatsAppBotTests : IDisposable
    {
        private sealed class FakeMenuSender : IWhatsAppMenuSender
        {
            public readonly List<(string To, WhatsAppReply Reply)> Sent = [];
            public readonly List<string> AskedForPhone = [];
            public string? Refuse;

            public Task RequestPhoneAsync(string userId, string text, CancellationToken cancellationToken = default)
            {
                AskedForPhone.Add(userId);
                return Task.CompletedTask;
            }
            public Func<Task>? WhileSending;

            public Task SendReplyAsync(string toPhone, WhatsAppReply reply, CancellationToken cancellationToken = default)
            {
                if (Refuse is not null) throw new DomainValidationException(Refuse);
                Sent.Add((toPhone, reply));
                return WhileSending?.Invoke() ?? Task.CompletedTask;
            }
        }

        private readonly TestDatabase _db = new();
        private readonly FakeMenuSender _sender = new();
        private readonly LeadService _leads;
        private readonly WhatsAppBotService _bot;
        private int _next;

        public WhatsAppBotTests()
        {
            _leads = new LeadService(_db.UnitOfWork);
            _bot = NewBot(_db, _db.UnitOfWork);
        }

        /// <summary>The bot over the real booking services; a second unit of work acts as a second request.</summary>
        internal static WhatsAppBotService NewBot(TestDatabase db, IUnitOfWork unitOfWork, Func<IDemoBookingService, IDemoBookingService>? wrap = null)
        {
            var vault = new AesGcmPinVault(Options.Create(new PinVaultOptions { Key = new string('k', 40) }));
            var config = new ConfigurationBuilder().Build();
            var email = new FakeEmailSender();
            var audit = new AuditLogService(unitOfWork, db.CurrentUser);
            var templates = new EmailTemplateService(unitOfWork, audit, new MemoryCache(new MemoryCacheOptions()));
            var notifications = new NotificationService(unitOfWork, email, templates, NullLogger<NotificationService>.Instance);
            var users = new UserService(unitOfWork, new BcryptPasswordHasher(), notifications, templates, audit, email, new FakeWhatsAppSender(), new FakeSmsSender(),
                new FakeBulkFileReader(), vault, NullLogger<UserService>.Instance);
            var sessions = new SessionService(unitOfWork, audit, new PayoutService(unitOfWork, audit, notifications, config), notifications, db.CurrentUser,
                new FakeJitsiTokenService(), new ClassSessionEventLogService(unitOfWork), new FakeTokenService(), new ClassroomPresenceTracker());
            IDemoBookingService demos = new DemoBookingService(unitOfWork, audit, email, templates, new FakeCrmNotifier(), new FakeJitsiTokenService(),
                notifications, users, sessions, config, NullLogger<DemoBookingService>.Instance, db.CurrentUser);
            if (wrap is not null) demos = wrap(demos);
            return new WhatsAppBotService(unitOfWork, new LeadService(unitOfWork), vault, new StoreService(unitOfWork, audit, demos), demos, sessions);
        }

        public void Dispose() => _db.Dispose();

        /// <summary>What the webhook does for one message: handle, then send the reply.</summary>
        private async Task<WhatsAppOutcome?> Say(string? choice, string? text = null, string? messageId = null)
        {
            var outcome = await _bot.HandleAsync(new WhatsAppInbound(messageId ?? $"wamid.{++_next}", "919876543210", "Asha", text, choice));
            if (outcome is not null) await _sender.SendReplyAsync(outcome.To, outcome.Reply);
            return outcome;
        }

        [Fact]
        public async Task A_first_message_creates_a_lead_and_sends_the_menu()
        {
            var outcome = await Say(null, "Hi");

            var reply = _sender.Sent.Single().Reply;
            Assert.Equal("Menu", reply.ListButton);
            Assert.Equal(new[] { "demo", "faq:courses", "faq:fees", "faq:timings", "faq:location", "call" }, reply.Options.Select(o => o.Id).ToArray());
            Assert.All(reply.Options, o => Assert.True(o.Title.Length <= 24));
            Assert.True(outcome!.Alert);
            Assert.Equal("whatsapp", outcome.Lead.Source);
            Assert.Equal("+919876543210", outcome.Lead.Phone);
            Assert.Contains("Wrote: Hi", outcome.Lead.Notes);
        }

        /// <summary>A lead_intro_details send to the test phone, as if just sent by a campaign.</summary>
        private async Task SeedIntroDetailsSendAsync()
        {
            var uow = _db.UnitOfWork;
            var campaign = new WhatsAppCampaign
            {
                Name = "Intro details", Trigger = WhatsAppCampaignTrigger.Once, Status = WhatsAppCampaignStatus.Completed,
                TemplateName = "lead_intro_details", TemplateLanguage = "en", TemplateBody = "...",
            };
            await uow.Repository<WhatsAppCampaign>().AddAsync(campaign);
            await uow.Repository<WhatsAppCampaignMessage>().AddAsync(new WhatsAppCampaignMessage
            {
                CampaignId = campaign.Id, DedupeKey = "test", Name = "Asha", Phone = "919876543210",
                Status = WhatsAppMessageStatus.Delivered, SentAtUtc = DateTime.UtcNow,
            });
            await uow.SaveChangesAsync();
        }

        [Fact]
        public async Task The_intro_details_template_is_answered_one_question_at_a_time()
        {
            await SeedIntroDetailsSendAsync();

            var first = await Say(null, "Hi there");
            Assert.Equal("Wonderful! \U0001F60A Thank you for showing interest in ACE Education.\n\n1. Parent's Name:", first!.Reply.Body);

            Assert.Equal("2. Child's Name:", (await Say(null, "Meera Shah"))!.Reply.Body);
            var afterChild = await Say(null, "Riya");
            Assert.Equal("3. Child's Exact Age:", afterChild!.Reply.Body);
            Assert.Equal("Riya", afterChild.Lead.ChildName);

            var ageOutcome = await Say(null, "7 years");
            Assert.Contains("free demo session", ageOutcome!.Reply.Body);
            Assert.Equal("7 years", ageOutcome.Lead.ChildAge);

            Assert.Contains("academic counsellor", (await Say(null, "Yes please"))!.Reply.Body);

            var last = await Say(null, "Yes, call me");
            Assert.Contains("We have your details", last!.Reply.Body);
            Assert.Equal("Meera Shah", last.Lead.Name);
            Assert.NotNull(last.Lead.FollowUpOn);

            // A second message once the form is done falls through to the ordinary menu bot, not the form again.
            Assert.DoesNotContain("Parent's Name", (await Say(null, "thanks"))!.Reply.Body);
        }

        [Fact]
        public async Task A_numbered_reply_to_the_intro_details_template_fills_in_the_lead()
        {
            var outcome = await Say(null, "1. Meera Shah\n2. Riya\n3. 7 years\n4. Yes please\n5. Yes, call me");

            Assert.Equal("Meera Shah", outcome!.Lead.Name);
            Assert.Equal("Riya", outcome.Lead.ChildName);
            Assert.Equal("7 years", outcome.Lead.ChildAge);
            Assert.Equal("Demo", outcome.Lead.Interest);
            Assert.NotNull(outcome.Lead.FollowUpOn);
            Assert.Contains("Wrote:", outcome.Lead.Notes);
        }

        [Fact]
        public async Task An_ordinary_reply_does_not_get_misread_as_numbered_answers()
        {
            var outcome = await Say(null, "Hi, I have 2 kids and want to know about your 3 courses");

            Assert.Equal("Asha", outcome!.Lead.Name);
            Assert.Null(outcome.Lead.ChildName);
        }

        [Theory]
        [InlineData("INTERESTED", true)]
        [InlineData(" I’m interested! ", true)]
        [InlineData("Yes, I'm interested", true)]
        [InlineData("Not interested", false)]
        public async Task Replying_interested_to_the_welcome_starts_the_details_form(string text, bool starts)
        {
            Assert.Contains("Reply *INTERESTED*", (await Say(null, "Hi"))!.Reply.Body);

            var body = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
            {
                entry = new[] { new { changes = new[] { new { value = new { messages = new[] { new { id = "in.1", from = "919876543210", type = "text", text = new { body = text } } } } } } } },
            });
            var message = Assert.Single(WhatsAppBotService.Parse(body));
            Assert.Equal(starts, await _bot.IsInterestReplyAsync(message));

            var outcome = await _bot.HandleAsync(message);
            Assert.Equal(starts, outcome!.Reply.Body.Contains("What is your name?"));
            Assert.Equal(starts, outcome.Lead.Notes!.Contains("INTERESTED: replied Interested"));
        }

        [Theory]
        [InlineData("Book Demo", "interest:yes", "What is your name?")]
        [InlineData("Call Me", "interest:no", "good time for our counsellor")]
        [InlineData("Not Interested", "Not Interested", "No problem")]
        [InlineData("Yes, I'm interested", "Yes, I'm interested", "What is your name?")]
        [InlineData("Yes, I’m interested", "interest:yes", "What is your name?")]
        [InlineData("No, thanks", "No, thanks", "No problem")]
        [InlineData("Yes, Tell Me More", "Yes, Tell Me More", "What is your name?")]
        public async Task A_template_button_means_what_it_says(string label, string payload, string reply)
        {
            var body = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
            {
                entry = new[] { new { changes = new[] { new { value = new { messages = new[] { new { id = "in.1", from = "919876543210", type = "button", button = new { text = label, payload } } } } } } } },
            });
            var message = Assert.Single(WhatsAppBotService.Parse(body));
            Assert.True(await _bot.IsInterestReplyAsync(message));
            Assert.Contains(reply, (await _bot.HandleAsync(message))!.Reply.Body);
        }

        [Fact]
        public void The_welcome_fits_the_greeting_box() => Assert.InRange(WhatsAppBotService.DefaultGreeting.Length, 1, 1000);

        [Fact]
        public async Task An_existing_lead_with_the_same_number_is_updated_not_duplicated()
        {
            await _leads.AddManualAsync(new() { Name = "Asha", Phone = "098765 43210" });

            await Say("faq:fees");
            await Say("call");
            var last = await Say("call:evening");

            var lead = Assert.Single(await _db.Context.Leads.AsNoTracking().ToListAsync());
            Assert.Contains("Asked about Fees", lead.Notes);
            Assert.Contains("CALLBACK REQUESTED: Evening", lead.Notes);
            Assert.True(lead.WantsCall);
            Assert.True(last!.Alert);
        }

        [Fact]
        public async Task A_redelivered_message_is_ignored()
        {
            await Say("call:evening", messageId: "wamid.same");

            Assert.Null(await Say("call:evening", messageId: "wamid.same"));
            Assert.Single(_sender.Sent);
            var lead = await _db.Context.Leads.AsNoTracking().SingleAsync();
            Assert.Equal(lead.Notes!.IndexOf("CALLBACK REQUESTED", StringComparison.Ordinal), lead.Notes.LastIndexOf("CALLBACK REQUESTED", StringComparison.Ordinal));
        }

        [Fact]
        public async Task An_edited_answer_is_sent_and_a_hidden_one_leaves_the_menu()
        {
            await _bot.SaveAnswerAsync("fees", new SaveWhatsAppMenuAnswerRequest { Title = "Our fees", Answer = "Ask us.", IsActive = true });
            await _bot.SaveAnswerAsync("location", new SaveWhatsAppMenuAnswerRequest { Title = "Location", Answer = "x", IsActive = false });

            await Say("faq:fees");
            await Say(null, "menu");

            Assert.Equal("Ask us.", _sender.Sent[0].Reply.Body);
            Assert.True(_sender.Sent[0].Reply.Options.Count <= 3);
            Assert.DoesNotContain(_sender.Sent[1].Reply.Options, o => o.Id == "faq:location");
        }

        [Fact]
        public async Task Nothing_is_accepted_until_the_secrets_are_saved()
        {
            var body = Encoding.UTF8.GetBytes("{}");

            Assert.False(await _bot.IsSignedAsync(body, "sha256=00"));
            Assert.False(await _bot.VerifyTokenMatchesAsync(""));
            await Assert.ThrowsAsync<DomainValidationException>(() => _bot.SaveSettingsAsync(new() { IsEnabled = true }));
        }

        [Fact]
        public async Task Secrets_are_encrypted_and_signatures_are_checked()
        {
            var saved = await _bot.SaveSettingsAsync(new() { IsEnabled = true, VerifyToken = "my-token", AppSecret = "my-secret" });
            var stored = await _db.Context.Set<iucs.ace.domain.Entities.WhatsApp.WhatsAppBotSettings>().AsNoTracking().SingleAsync();
            var body = Encoding.UTF8.GetBytes("{\"a\":1}");
            var good = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes("my-secret"), body));

            Assert.True(saved.HasVerifyToken && saved.HasAppSecret);
            Assert.DoesNotContain("my-secret", stored.AppSecretProtected);
            Assert.DoesNotContain("my-token", stored.VerifyTokenProtected);
            Assert.True(await _bot.VerifyTokenMatchesAsync("my-token"));
            Assert.False(await _bot.VerifyTokenMatchesAsync("wrong"));
            Assert.True(await _bot.IsSignedAsync(body, good));
            Assert.False(await _bot.IsSignedAsync(Encoding.UTF8.GetBytes("{\"a\":2}"), good));
        }

        [Fact]
        public void The_webhook_body_is_read_and_receipts_are_skipped()
        {
            var messages = WhatsAppBotService.Parse(Encoding.UTF8.GetBytes("""
                {"entry":[{"changes":[{"value":{
                  "contacts":[{"wa_id":"919876543210","profile":{"name":"Asha"}}],
                  "messages":[{"id":"wamid.1","from":"919876543210","type":"interactive",
                    "interactive":{"type":"list_reply","list_reply":{"id":"faq:fees","title":"Fees"}}}]}},
                  {"value":{"statuses":[{"id":"wamid.0","status":"read"}]}}]}]}
                """));

            var message = Assert.Single(messages);
            Assert.Equal("faq:fees", message.ChoiceId);
            Assert.Equal("Asha", message.Name);
        }

        // ---------------------------------------------------------------- the webhook, as Meta calls it

        private iucs.ace.api.Controllers.WhatsAppWebhookController Webhook(IUnitOfWork unitOfWork)
        {
            var scopes = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(
                new Microsoft.Extensions.DependencyInjection.ServiceCollection());
            var outbound = new iucs.ace.api.Services.LeadOutbound(new ConfigurationBuilder().Build(), null!,
                (Microsoft.Extensions.DependencyInjection.IServiceScopeFactory)scopes.GetService(typeof(Microsoft.Extensions.DependencyInjection.IServiceScopeFactory))!,
                NullLogger<iucs.ace.api.Services.LeadOutbound>.Instance);
            return new(NewBot(_db, unitOfWork), new WhatsAppCampaignService(unitOfWork, null!, new ConfigurationBuilder().Build()), _sender,
                new WhatsAppChatService(unitOfWork, new LeadService(unitOfWork), _sender), outbound,
                NullLogger<iucs.ace.api.Controllers.WhatsAppWebhookController>.Instance)
            {
                ControllerContext = new() { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() },
            };
        }

        /// <summary>One signed delivery holding this "value", in a request of its own.</summary>
        private async Task DeliverAsync(string value)
        {
            var body = Encoding.UTF8.GetBytes("{\"entry\":[{\"changes\":[{\"value\":" + value + "}]}]}");
            _db.Context.ChangeTracker.Clear();
            var webhook = Webhook(_db.UnitOfWork);
            webhook.Request.Body = new MemoryStream(body);
            webhook.Request.Headers["X-Hub-Signature-256"] = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes("s"), body));
            Assert.IsType<Microsoft.AspNetCore.Mvc.OkResult>(await webhook.Receive(default));
        }

        private Task MessageAsync(string id, string rest) => DeliverAsync("{\"messages\":[{\"id\":\"" + id + "\",\"from\":\"919876543210\"," + rest + "}]}");

        private Task TypedAsync(string id, string text) => MessageAsync(id, "\"type\":\"text\",\"text\":{\"body\":\"" + text + "\"}");

        private Task BotAsync(bool on = true) => _bot.SaveSettingsAsync(new() { IsEnabled = on, VerifyToken = "t", AppSecret = "s" });

        private async Task<string?> NotesAsync() => (await _db.Context.Leads.AsNoTracking().SingleAsync()).Notes;

        [Theory]
        [InlineData("\"type\":\"reaction\",\"reaction\":{\"message_id\":\"x\",\"emoji\":\"👍\"}")]
        [InlineData("\"type\":\"sticker\",\"sticker\":{\"id\":\"1\"}")]
        [InlineData("\"type\":\"system\",\"system\":{\"body\":\"changed\"}")]
        public async Task A_reaction_or_sticker_gets_no_answer(string message)
        {
            await BotAsync();
            await MessageAsync("m1", message);
            Assert.Empty(_sender.Sent);
            Assert.Empty(await _db.Context.Leads.AsNoTracking().ToListAsync());
        }

        [Fact]
        public async Task A_voice_message_is_asked_to_be_typed_and_the_open_question_stays()
        {
            await BotAsync();
            await MessageAsync("m1", "\"type\":\"interactive\",\"interactive\":{\"type\":\"list_reply\",\"list_reply\":{\"id\":\"demo\"}}");
            await MessageAsync("m2", "\"type\":\"audio\",\"audio\":{\"id\":\"1\",\"voice\":true}");
            Assert.Contains("can't open a voice message", _sender.Sent[^1].Reply.Body);
            Assert.EndsWith("Sent a voice message (ACE can't show it)", await NotesAsync());
            await TypedAsync("m3", "Asha Rao");
            Assert.Contains("your child's name", _sender.Sent[^1].Reply.Body);
            // Words under a picture are read like any others.
            await MessageAsync("m4", "\"type\":\"image\",\"image\":{\"id\":\"1\",\"caption\":\"Kabir\"}");
            Assert.Contains("How old is Kabir?", _sender.Sent[^1].Reply.Body);
        }

        [Fact]
        public async Task Someone_with_a_hidden_number_is_asked_for_it_once_and_then_gets_the_menu()
        {
            await BotAsync();
            const string hidden = "{\"contacts\":[{\"user_id\":\"IN.123456\",\"profile\":{\"name\":\"Asha\",\"username\":\"asha\"}}],\"messages\":[{\"id\":\"ID\",\"from_user_id\":\"IN.123456\",REST}]}";
            Task HiddenAsync(string id, string rest) => DeliverAsync(hidden.Replace("ID\"", id + "\"").Replace("REST", rest));
            await HiddenAsync("m1", "\"type\":\"text\",\"text\":{\"body\":\"Hi\"}");
            await HiddenAsync("m2", "\"type\":\"text\",\"text\":{\"body\":\"Hello?\"}");
            // A card they picked themselves may be somebody else's number.
            await HiddenAsync("m3", "\"type\":\"contacts\",\"contacts\":[{\"origin\":\"other\",\"phones\":[{\"wa_id\":\"919000000001\"}]}]");
            Assert.Equal(["IN.123456"], _sender.AskedForPhone);
            Assert.Empty(_sender.Sent);

            await HiddenAsync("m4", "\"type\":\"contacts\",\"contacts\":[{\"origin\":\"contact_request\",\"phones\":[{\"phone\":\"+91 98765 43210\",\"wa_id\":\"919876543210\"}]}]");
            Assert.Equal(("919876543210", "Menu"), (_sender.Sent.Single().To, _sender.Sent.Single().Reply.ListButton));
            var lead = await _db.Context.Leads.AsNoTracking().SingleAsync();
            Assert.Equal(("Asha", "+919876543210"), (lead.Name, lead.Phone));
        }

        [Fact]
        public async Task With_the_bot_off_a_message_is_saved_for_staff_and_not_answered()
        {
            await BotAsync(on: false);
            await TypedAsync("m1", "Is anyone there?");
            await TypedAsync("m1", "Is anyone there?");
            Assert.Empty(_sender.Sent);
            Assert.EndsWith("] WhatsApp: Wrote: Is anyone there?", await NotesAsync());
            Assert.DoesNotContain("\n", await NotesAsync());
        }

        [Fact]
        public async Task An_undelivered_message_and_a_stop_show_in_the_chat_once()
        {
            await BotAsync();
            await TypedAsync("m1", "Hi");
            const string failed = "{\"statuses\":[{\"id\":\"out.1\",\"status\":\"failed\",\"recipient_id\":\"919876543210\",\"errors\":[{\"title\":\"Message undeliverable\"}]}]}";
            await DeliverAsync(failed);
            await DeliverAsync(failed);
            Assert.EndsWith("WhatsApp: NOT DELIVERED: Message undeliverable", await NotesAsync());
            Assert.Equal(2, (await NotesAsync())!.Split('\n').Length);
            // It is no message from the parent, so it does not open the 24 hours.
            Assert.Null(WhatsAppLog.LastAtUtc("[29 Dec 10:00] WhatsApp: NOT DELIVERED: x", sent: false));

            var before = _sender.Sent.Count;
            await TypedAsync("m2", "STOP");
            await TypedAsync("m2", "STOP");
            Assert.Equal(before + 1, _sender.Sent.Count);
            Assert.EndsWith("WhatsApp: Wrote: STOP", await NotesAsync());
        }

        [Fact]
        public async Task A_reply_WhatsApp_refuses_is_shown_in_the_chat()
        {
            await BotAsync();
            _sender.Refuse = "WhatsApp did not accept the message. Test reason";
            await TypedAsync("m1", "Hi");
            Assert.EndsWith("NOT DELIVERED: WhatsApp did not accept the message. Test reason", await NotesAsync());
        }

        [Fact]
        public async Task An_answer_to_staff_is_not_taken_as_an_answer_to_the_open_question()
        {
            await BotAsync();
            await Say("demo");
            var lead = (await Say(null, "Asha Rao"))!.Lead;
            await new WhatsAppChatService(_db.UnitOfWork, _leads, _sender).SendToLeadAsync(lead.Id, "Can I call you now?");

            var answer = (await Say(null, "Yes please call"))!;
            Assert.Same(WhatsAppBotService.NoReply, answer.Reply);
            Assert.Null((await _db.Context.Leads.AsNoTracking().SingleAsync()).ChildName);
            // Tapping a button goes on with the bot, and then its questions count again.
            await Say("demo");
            Assert.Contains("your child's name", (await Say(null, "Asha Rao"))!.Reply.Body);
        }

        [Fact]
        public async Task The_phone_gate_lets_one_change_in_at_a_time()
        {
            var inside = 0;
            var most = 0;
            await Task.WhenAll(Enumerable.Range(0, 20).Select(async i =>
            {
                using (await WhatsAppPhoneGate.EnterAsync(i % 2 == 0 ? "919876543210" : "+91 98765 43210"))
                {
                    most = Math.Max(most, Interlocked.Increment(ref inside));
                    await Task.Delay(2);
                    Interlocked.Decrement(ref inside);
                }
            }));
            Assert.Equal(1, most);
        }

        // ---------------------------------------------------------------- demo booking

        /// <summary>Links a details form with these hours, every day of the week.</summary>
        private async Task HoursAsync(TeacherProfile teacher, params (string From, string To)[] hours)
        {
            _db.Context.Add(new TeacherDetail
            {
                TeacherProfileId = teacher.Id, FullName = "T", Phone = "9", City = "c", PostalAddress = "p", AadhaarCipher = "c", AadhaarFileKey = "k",
                AadhaarFileName = "f", AadhaarContentType = "t",
                WorkingHoursJson = System.Text.Json.JsonSerializer.Serialize(Enumerable.Range(0, 7).SelectMany(d => hours.Select(h => new { day = d, from = h.From, to = h.To }))),
            });
            await _db.Context.SaveChangesAsync();
        }

        [Fact]
        public async Task Only_times_inside_a_teachers_working_hours_are_offered_booked_and_moved_to()
        {
            await HoursAsync(await TeacherAsync(), ("10:00", "10:30"), ("10:30", "11:00"));
            var late = await TeacherAsync();
            await HoursAsync(late, ("17:15", "18:30"));

            var times = await UntilTimesAsync();
            Assert.Equal(["10:00 AM", "10:30 AM", "5:30 PM", "6:00 PM"], times.Options.SkipLast(2).Select(o => o.Title));
            await Say(times.Options[2].Id);
            Assert.Equal(late.Id, (await LiveDemosAsync()).Single().TeacherProfileId);

            // Moved to the morning: only the other teacher works then.
            await Say((await Say("demo:change"))!.Reply.Options[1].Id);
            await Say(_sender.Sent[^1].Reply.Options[0].Id);
            var moved = (await LiveDemosAsync()).Single();
            Assert.NotEqual(late.Id, moved.TeacherProfileId);
            Assert.Equal(10, moved.ScheduledStartAtUtc.AddHours(5.5).Hour);
        }

        [Fact]
        public async Task The_parent_hears_when_staff_move_or_cancel_a_demo_and_staff_hear_when_that_fails()
        {
            await TeacherAsync();
            await Say((await UntilTimesAsync()).Options[0].Id);
            var id = (await _db.Context.DemoBookings.AsNoTracking().SingleAsync()).Id;
            var chat = new WhatsAppChatService(_db.UnitOfWork, _leads, _sender);

            Assert.True(await chat.TellDemoParentAsync(id, DemoNews.Moved));
            Assert.Contains("Kabir's free demo class has a new time.", _sender.Sent[^1].Reply.Body);
            Assert.DoesNotContain("http", _sender.Sent[^1].Reply.Body);
            Assert.True(await chat.TellDemoParentAsync((await LiveDemosAsync()).Single().Id, DemoNews.Cancelled));
            Assert.Contains("is cancelled", _sender.Sent[^1].Reply.Body);
            Assert.Contains("Sent: Kabir's free demo class on", await NotesAsync());

            _sender.Refuse = "no";
            Assert.False(await chat.TellDemoParentAsync(id, DemoNews.Moved));
            Assert.Null(await chat.TellDemoParentAsync(Guid.NewGuid(), DemoNews.Moved));
            await _db.UnitOfWork.Repository<ClassSession>().ExecuteUpdateAsync(s => true, s => s.SetProperty(x => x.ScheduledStartAtUtc, DateTime.UtcNow.AddHours(-1)));
            Assert.Null(await chat.TellDemoParentAsync(id, DemoNews.Cancelled));
        }

        private async Task<TeacherProfile> TeacherAsync(Guid? department = null)
        {
            var user = await _db.SeedUserAsync($"t-{Guid.NewGuid():N}@test.com", "x", UserRole.Teacher);
            var teacher = new TeacherProfile { UserId = user.Id, DepartmentId = department };
            _db.Context.Add(teacher);
            await _db.Context.SaveChangesAsync();
            return teacher;
        }

        /// <summary>Answers every question up to the day list.</summary>
        private async Task<WhatsAppReply> UntilDaysAsync(string? course = "course:Phonics")
        {
            await Say("demo");
            await Say(null, "Asha Rao");
            await Say(null, "Kabir");
            await Say(null, "6 years");
            return (await Say(course))!.Reply;
        }

        /// <summary>Taps the second day, which is a full one, and returns its times.</summary>
        private async Task<WhatsAppReply> UntilTimesAsync() => (await Say((await UntilDaysAsync()).Options[1].Id))!.Reply;

        private Task<List<ClassSession>> LiveDemosAsync() => _db.Context.ClassSessions.AsNoTracking().Where(s => s.Status == SessionStatus.Scheduled).ToListAsync();

        private static void FitsWhatsApp(WhatsAppReply reply)
        {
            Assert.InRange(reply.Options.Count, 0, reply.ListButton is null ? 3 : 10);
            Assert.All(reply.Options, o => Assert.True(o.Title.Length <= (reply.ListButton is null ? 20 : 24) && o.Id.Length <= 200));
            Assert.Equal(reply.Options.Count, reply.Options.Select(o => o.Title).Distinct().Count());
        }

        [Theory]
        [InlineData("Junior Readers", "Phonics")]
        [InlineData("Grammar Level 1", "Grammar")]
        [InlineData("Grammar Level 2", "Grammar")]
        public async Task A_course_level_books_a_teacher_of_its_department(string course, string category)
        {
            _db.Context.Add(new CourseCategory { Name = category, DepartmentId = WellKnownDepartments.Phonics });
            await _bot.SaveSettingsAsync(new() { IsEnabled = true, VerifyToken = "t", AppSecret = "s" });
            await TeacherAsync(WellKnownDepartments.Maths);
            var teacher = await TeacherAsync(WellKnownDepartments.Phonics);

            var days = await UntilDaysAsync("course:" + course);
            var booked = (await Say((await Say(days.Options[1].Id))!.Reply.Options[0].Id))!;

            Assert.Equal(teacher.Id, Assert.Single(await LiveDemosAsync()).TeacherProfileId);
            Assert.Equal(course, booked.Lead.Interest);
            Assert.Contains($"Kabir: {course}", booked.Reply.Body);
        }

        [Fact]
        public async Task A_parent_books_moves_and_cancels_a_demo_inside_WhatsApp()
        {
            _db.Context.Add(new CourseCategory { Name = "Phonics", DepartmentId = WellKnownDepartments.Phonics });
            await _bot.SaveSettingsAsync(new() { IsEnabled = true, VerifyToken = "t", AppSecret = "s" });
            await TeacherAsync(WellKnownDepartments.Maths);
            var teacher = await TeacherAsync(WellKnownDepartments.Phonics);

            var days = await UntilDaysAsync();
            Assert.Equal(new[]
            {
                "Wonderful! 🌟 Just a few quick questions.\n\nWhat is your name?", "Thank you, Asha Rao! What is your child's name?", "How old is Kabir?",
                "Which course are you interested in?", "Which day suits you for a free demo class? All times are India time.",
            }, _sender.Sent.Select(s => s.Reply.Body).ToArray());
            Assert.Equal(("Choose a day", 6, "Call me instead"), (days.ListButton, days.Options.Count, days.Options[^1].Title));

            var times = (await Say(days.Options[1].Id))!.Reply;
            Assert.Equal($"Which time suits you on {days.Options[1].Title}?", times.Body);
            Assert.Equal(("Choose a time", 10, "Another day"), (times.ListButton, times.Options.Count, times.Options[8].Title));
            Assert.Equal(("9:00 AM", "6:30 PM"), (times.Options[0].Title, times.Options[7].Title));

            var booked = (await Say(times.Options[0].Id))!;
            var booking = await _db.Context.DemoBookings.AsNoTracking().Include(b => b.ClassSession).SingleAsync();
            Assert.Equal(("Asha Rao", "+919876543210", "Kabir", (int?)6, (Guid?)WellKnownDepartments.Phonics, teacher.Id),
                (booking.ParentName, booking.ParentPhone, booking.ChildName, booking.ChildAge, booking.DepartmentId, booking.ClassSession!.TeacherProfileId));
            Assert.Equal($"Congratulations! 🎉 Your free demo class is booked.\n\nKabir: Phonics\n{days.Options[1].Title} at 9:00 AM (India time)\n\n"
                + "Our team will send you the class link before the class.", booked.Reply.Body);
            Assert.Equal(new[] { "Change time", "Cancel demo", "Main menu" }, booked.Reply.Options.Select(o => o.Title).ToArray());
            Assert.Contains($"DEMO BOOKED: {days.Options[1].Title} at 9:00 AM", booked.Lead.Notes);
            Assert.Equal((LeadStatus.DemoBooked, (Guid?)booking.Id), (booked.Lead.Status, booked.Lead.DemoBookingId));

            // Asking again, or tapping the old lists, shows the booking and never makes a second one.
            Assert.Equal(booked.Reply.Body, (await Say("demo"))!.Reply.Body);
            Assert.Equal(booked.Reply.Body, (await Say("interest:yes"))!.Reply.Body);
            Assert.Equal(booked.Reply.Body, (await Say(times.Options[3].Id))!.Reply.Body);
            Assert.Single(await LiveDemosAsync());

            await Say("demo:change");
            await Say(days.Options[2].Id);
            var moved = (await Say(_sender.Sent[^1].Reply.Options[7].Id))!;
            Assert.Contains($"{days.Options[2].Title} at 6:30 PM", moved.Reply.Body);
            Assert.Contains("DEMO MOVED: from", moved.Lead.Notes);
            var live = Assert.Single(await LiveDemosAsync());
            Assert.Equal(live.Id, (await _db.Context.DemoBookings.AsNoTracking().SingleAsync()).ClassSessionId);

            var confirm = (await Say("demo:cancel"))!.Reply;
            Assert.Single(await LiveDemosAsync());
            await Say("demo:cancel:" + Guid.NewGuid().ToString("N"));
            Assert.Single(await LiveDemosAsync());
            Assert.Contains("DEMO CANCELLED", (await Say(confirm.Options[0].Id))!.Lead.Notes);
            Assert.Empty(await LiveDemosAsync());
            Assert.Contains("no upcoming demo", (await Say(confirm.Options[0].Id))!.Reply.Body);

            Assert.All(_sender.Sent, s => FitsWhatsApp(s.Reply));
            Assert.Single(await _db.Context.Leads.AsNoTracking().ToListAsync());
        }

        [Fact]
        public async Task The_link_reaches_the_parent_only_when_staff_add_it()
        {
            await TeacherAsync();
            await UntilTimesAsync();
            Assert.DoesNotContain("http", (await Say(_sender.Sent[^1].Reply.Options[0].Id))!.Reply.Body);
            var booking = await _db.Context.DemoBookings.AsNoTracking().SingleAsync();
            IDemoBookingService demos = null!;
            NewBot(_db, _db.UnitOfWork, d => demos = d);
            var links = new ClassLinkService(_db.UnitOfWork, new AuditLogService(_db.UnitOfWork, _db.CurrentUser), demos, new WhatsAppChatService(_db.UnitOfWork, _leads, _sender), NullLogger<ClassLinkService>.Instance);
            Task<bool?> SaveAsync(string? link) => Sent(links.SaveAsync(booking.ClassSessionId!.Value, new() { Link = link }));
            static async Task<bool?> Sent(Task<iucs.ace.application.Dto.Sessions.ClassLinkSavedDto> saved) => (await saved).SentToParent;

            var before = _sender.Sent.Count;
            Assert.True(await SaveAsync("https://zoom.us/j/1"));
            var sent = _sender.Sent[^1];
            Assert.Equal((before + 1, "919876543210"), (_sender.Sent.Count, sent.To));
            Assert.Contains("Here is the link for Kabir's free demo class.", sent.Reply.Body);
            Assert.Contains($"Join here: http://localhost:5288/api/demo-bookings/{booking.Id}/join", sent.Reply.Body);
            Assert.Contains("Join here: http", (await Say("demo:details"))!.Reply.Body);

            // An admission counsellor sees only demos they booked, but a link they may add still reaches the parent.
            var counsellor = await _db.SeedUserAsync("counsellor@test.com", "x", UserRole.AdmissionTeam);
            var me = _db.CurrentUser.UserId;
            _db.CurrentUser.UserId = counsellor.Id;
            Assert.True(await SaveAsync("https://zoom.us/j/9"));
            _db.CurrentUser.UserId = me;
            Assert.True(await SaveAsync("https://zoom.us/j/1"));

            // The same link again, or removing it, tells the parent nothing.
            before = _sender.Sent.Count;
            Assert.Null(await SaveAsync("https://zoom.us/j/1"));
            Assert.Null(await SaveAsync(null));

            Assert.Contains("WhatsApp: Sent: Here is the link", (await _db.Context.Leads.AsNoTracking().SingleAsync()).Notes);

            // They said STOP: staff are told to send it themselves.
            _db.Context.Add(new WhatsAppOptOut { PhoneTail = "9876543210" });
            await _db.Context.SaveChangesAsync();
            Assert.False(await SaveAsync("https://zoom.us/j/3"));
            Assert.Equal(before, _sender.Sent.Count);
        }

        [Fact]
        public async Task A_parent_who_writes_while_staff_send_is_not_lost()
        {
            var lead = (await Say(null, "hello"))!.Lead;
            _sender.WhileSending = async () =>
            {
                _sender.WhileSending = null;
                await NewBot(_db, _db.CreateConcurrentSession().UnitOfWork).HandleAsync(new("meanwhile", "919876543210", null, "Are you there?", null));
            };

            var saved = await new WhatsAppChatService(_db.UnitOfWork, _leads, _sender).SendToLeadAsync(lead.Id, "Hi Asha");

            Assert.Contains("Wrote: Are you there?", saved.Notes);
            Assert.EndsWith("Sent: Hi Asha", saved.Notes);
        }

        [Fact]
        public void A_long_chat_never_pushes_out_what_staff_wrote()
        {
            var notes = "Prefers evenings\n" + string.Join('\n', Enumerable.Range(1, 250).Select(i => $"[29 Dec 18:00] WhatsApp: Wrote: {i} {new string('x', 40)}")) + "\nPaid the deposit";

            for (var i = 0; i < 5; i++) notes = WhatsAppLog.Append(notes, "Wrote: " + new string('y', 300));

            Assert.InRange(notes.Length, Lead.NotesMaxLength - 4000, Lead.NotesMaxLength - 2000);
            Assert.StartsWith("Prefers evenings\n[29 Dec", notes);
            Assert.Contains("\nPaid the deposit\n", notes);
            Assert.DoesNotContain("Wrote: 1 x", notes);
            Assert.EndsWith("y", notes);
        }

        [Fact]
        public async Task Staff_write_to_a_parent_and_the_menu_stays_out_of_the_answer()
        {
            await _bot.SaveSettingsAsync(new() { IsEnabled = true, VerifyToken = "t", AppSecret = "s" });
            var lead = (await Say(null, "hello"))!.Lead;
            var chat = new WhatsAppChatService(_db.UnitOfWork, _leads, _sender);

            var saved = await chat.SendToLeadAsync(lead.Id, " Is 5 pm fine?\nThank you ");
            Assert.Equal(("919876543210", "Is 5 pm fine?\nThank you"), (_sender.Sent[^1].To, _sender.Sent[^1].Reply.Body));
            Assert.EndsWith("WhatsApp: Sent: Is 5 pm fine? Thank you", saved.Notes);

            var answer = (await Say(null, "Yes, 5 pm"))!;
            Assert.Same(WhatsAppBotService.NoReply, answer.Reply);
            Assert.EndsWith("WhatsApp: Wrote: Yes, 5 pm", answer.Lead.Notes);
            Assert.NotEmpty((await Say(null, "Menu"))!.Reply.Options);

            await Assert.ThrowsAsync<DomainValidationException>(() => chat.SendToLeadAsync(lead.Id, "  "));
            async Task NotesAsync(string notes) => await _db.UnitOfWork.Repository<Lead>().ExecuteUpdateAsync(l => l.Id == lead.Id, s => s.SetProperty(l => l.Notes, notes));
            var count = _sender.Sent.Count;
            var old = DateTime.UtcNow.AddHours(5.5 - 25).ToString("dd MMM HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            await NotesAsync($"[{old}] WhatsApp: Wrote: hi");
            Assert.Contains("24 hours", (await Assert.ThrowsAsync<DomainValidationException>(() => chat.SendToLeadAsync(lead.Id, "Hello"))).Message);
            await NotesAsync(saved.Notes!);
            _db.Context.Add(new WhatsAppOptOut { PhoneTail = "9876543210" });
            await _db.Context.SaveChangesAsync();
            Assert.Contains("STOP", (await Assert.ThrowsAsync<DomainValidationException>(() => chat.SendToLeadAsync(lead.Id, "Hello"))).Message);
            Assert.Equal(count, _sender.Sent.Count);
        }

        [Fact]
        public async Task The_demo_flow_works_with_the_menu_bot_off_and_can_end_in_a_call()
        {
            await TeacherAsync();
            foreach (var choice in new[] { "demo", "demo:change", "demo:cancel", "demo:call", "demo:day:2027-01-04" })
                Assert.True(await _bot.IsInterestReplyAsync(new("x", "919876543210", null, null, choice)));

            await UntilDaysAsync();
            Assert.Contains("Which day suits you", (await Say(null, "tomorrow please"))!.Reply.Body);
            Assert.Contains("When is a good time", (await Say("demo:call"))!.Reply.Body);
            var last = await Say("call:evening");
            Assert.True(last!.Alert);
            Assert.Contains("Wrote: tomorrow please", last.Lead.Notes);
            Assert.Contains("CALLBACK REQUESTED: Evening", last.Lead.Notes);
            Assert.Empty(await _db.Context.DemoBookings.AsNoTracking().ToListAsync());

            // No menu button that nothing would answer.
            await UntilTimesAsync();
            Assert.Equal(new[] { "Change time", "Cancel demo" }, (await Say(_sender.Sent[^1].Reply.Options[0].Id))!.Reply.Options.Select(o => o.Title).ToArray());
        }

        [Fact]
        public async Task A_time_taken_meanwhile_or_a_made_up_one_is_refused_and_the_days_are_shown_again()
        {
            var teacher = await TeacherAsync();
            var times = await UntilTimesAsync();
            var start = DateTime.SpecifyKind(DateTime.Parse(times.Options[0].Id["demo:time:".Length..], System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc);
            _db.Context.Add(new ClassSession { TeacherProfileId = teacher.Id, Type = SessionType.Demo, ScheduledStartAtUtc = start, ScheduledEndAtUtc = start.AddMinutes(30) });
            await _db.Context.SaveChangesAsync();

            foreach (var id in new[] { times.Options[0].Id, "demo:time:2020-01-01T05:00", "demo:time:" + start.AddMinutes(7).ToString("yyyy-MM-ddTHH:mm"), "demo:time:x" })
            {
                var reply = (await Say(id))!.Reply;
                Assert.StartsWith("Sorry, that time is no longer free.", reply.Body);
                Assert.Equal("Choose a day", reply.ListButton);
            }

            Assert.StartsWith("Sorry, that day is no longer free.", (await Say("demo:day:2020-01-01"))!.Reply.Body);
            Assert.Empty(await _db.Context.DemoBookings.AsNoTracking().ToListAsync());

            await Say(times.Options[1].Id);
            Assert.Single(await _db.Context.DemoBookings.AsNoTracking().ToListAsync());
        }

        /// <summary>Runs something just before the real booking, or breaks it.</summary>
        public class BeforeCreate : System.Reflection.DispatchProxy
        {
            public IDemoBookingService Inner = null!;
            public Func<Task> Before = null!;

            protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args) =>
                method!.Name == nameof(IDemoBookingService.CreateAsync) ? RunAsync(args!) : method.Invoke(Inner, args);

            private async Task<iucs.ace.application.Dto.Admission.DemoBookingDto> RunAsync(object?[] args)
            {
                await Before();
                return await Inner.CreateAsync((iucs.ace.application.Dto.Admission.CreateDemoBookingRequest)args[0]!, (CancellationToken)args[1]!);
            }

            public static Func<IDemoBookingService, IDemoBookingService> Wrap(Func<Task> before) => inner =>
            {
                var proxy = Create<IDemoBookingService, BeforeCreate>();
                ((BeforeCreate)(object)proxy).Inner = inner;
                ((BeforeCreate)(object)proxy).Before = before;
                return proxy;
            };
        }

        [Theory]
        [InlineData("same.id", 0)]
        [InlineData("second.tap", 1)]
        public async Task The_same_tap_arriving_twice_at_once_books_one_demo(string secondId, int secondOption)
        {
            await TeacherAsync();
            await TeacherAsync();
            var times = await UntilTimesAsync();
            WhatsAppInbound Tap(string id, int option) => new(id, "919876543210", null, null, times.Options[option].Id);

            // The second request runs completely while the first one is about to book.
            var ran = false;
            var first = NewBot(_db, _db.CreateConcurrentSession().UnitOfWork, BeforeCreate.Wrap(async () =>
            {
                ran = true;
                Assert.Null(await NewBot(_db, _db.CreateConcurrentSession().UnitOfWork).HandleAsync(Tap(secondId, secondOption)));
            }));

            Assert.Contains("is booked", (await first.HandleAsync(Tap("same.id", 0)))!.Reply.Body);
            Assert.True(ran);
            Assert.Single(await LiveDemosAsync());
            Assert.Null(await _bot.HandleAsync(Tap("same.id", 0)));
            Assert.Contains("DEMO BOOKED", (await _db.Context.Leads.AsNoTracking().SingleAsync()).Notes);
        }

        [Fact]
        public async Task A_crash_while_booking_lets_the_redelivered_message_book_once()
        {
            await TeacherAsync();
            var tap = new WhatsAppInbound("tap", "919876543210", null, null, (await UntilTimesAsync()).Options[0].Id);
            var broken = NewBot(_db, _db.CreateConcurrentSession().UnitOfWork, BeforeCreate.Wrap(() => throw new InvalidOperationException("boom")));
            await Assert.ThrowsAsync<InvalidOperationException>(() => broken.HandleAsync(tap));

            var again = NewBot(_db, _db.CreateConcurrentSession().UnitOfWork);
            Assert.Contains("is booked", (await again.HandleAsync(tap))!.Reply.Body);
            Assert.Null(await again.HandleAsync(tap));
            Assert.Single(await LiveDemosAsync());
        }

        /// <summary>The bot as the live app runs it: a lead's stage follows its booking, and each message is its own request.</summary>
        private async Task<WhatsAppOutcome> LiveAsync(string? choice, string? text = null)
        {
            await using var context = new AceDbContext(new DbContextOptionsBuilder<AceDbContext>()
                .UseSqlite(_db.Context.Database.GetDbConnection())
                .AddInterceptors(new AuditableEntityInterceptor(_db.CurrentUser), new LeadStageInterceptor(NullLogger<LeadStageInterceptor>.Instance))
                .Options);
            return (await NewBot(_db, new UnitOfWork(context)).HandleAsync(new WhatsAppInbound($"live.{++_next}", "919876543210", null, text, choice)))!;
        }

        private async Task<WhatsAppReply> LiveUntilDaysAsync(string child, string age, string course)
        {
            await LiveAsync("demo");
            foreach (var answer in new[] { "Asha Rao", child, age }) await LiveAsync(null, answer);
            return (await LiveAsync(course)).Reply;
        }

        [Fact]
        public async Task A_cancelled_demo_leaves_the_lead_to_be_called_today_and_a_new_booking_takes_it_over()
        {
            await TeacherAsync();
            Assert.Null(_db.CurrentUser.UserId);
            var times = (await LiveAsync((await LiveUntilDaysAsync("Kabir", "6", "course:Phonics")).Options[1].Id)).Reply;
            var time = times.Options[0].Id;
            await LiveAsync(time);
            var first = await _db.Context.DemoBookings.AsNoTracking().SingleAsync();

            var cancelled = (await LiveAsync((await LiveAsync("demo:cancel")).Reply.Options[0].Id)).Lead;
            Assert.Equal((LeadStatus.Contacted, (DateOnly?)IstTime.Today), (cancelled.Status, cancelled.FollowUpOn));
            Assert.Contains("DEMO CANCELLED", cancelled.Notes);
            var session = await _db.Context.ClassSessions.AsNoTracking().SingleAsync();
            Assert.Equal(SessionStatus.Cancelled, session.Status);
            Assert.Contains("Parent cancelled on WhatsApp", session.CancellationReason);

            // The only teacher's freed slot can be booked again, on the same lead.
            var days = await LiveUntilDaysAsync("Kabir", "6", "course:Phonics");
            Assert.Contains((await LiveAsync(days.Options[1].Id)).Reply.Options, o => o.Id == time);
            var again = (await LiveAsync(time)).Lead;
            var second = await _db.Context.DemoBookings.AsNoTracking().Include(b => b.ClassSession).SingleAsync(b => b.Id != first.Id);
            Assert.Equal((LeadStatus.DemoBooked, (Guid?)second.Id, (DateOnly?)IstTime.DateOf(second.ClassSession!.ScheduledStartAtUtc)),
                (again.Status, again.DemoBookingId, again.FollowUpOn));
            Assert.Contains("DEMO CANCELLED", again.Notes);
            Assert.Contains("DEMO BOOKED", again.Notes);
            Assert.Single(await _db.Context.Leads.AsNoTracking().ToListAsync());
            Assert.Single(await LiveDemosAsync());
        }

        [Theory]
        [InlineData(ConversionStatus.DemoCompleted, LeadStatus.DemoBooked)]
        [InlineData(ConversionStatus.Enrolled, LeadStatus.Enrolled)]
        public async Task A_second_child_gets_a_lead_and_the_first_childs_lead_is_left_alone(ConversionStatus firstDemo, LeadStatus firstStage)
        {
            await TeacherAsync();
            await LiveAsync((await LiveAsync((await LiveUntilDaysAsync("Kabir", "6", "course:Phonics")).Options[1].Id)).Reply.Options[0].Id);
            var booking = await _db.Context.DemoBookings.AsNoTracking().SingleAsync();
            await _db.UnitOfWork.Repository<ClassSession>().ExecuteUpdateAsync(c => true, s => s.SetProperty(c => c.Status, SessionStatus.Completed));
            await _db.UnitOfWork.Repository<DemoBooking>().ExecuteUpdateAsync(b => true, s => s.SetProperty(b => b.ConversionStatus, firstDemo));
            await _db.UnitOfWork.Repository<Lead>().ExecuteUpdateAsync(l => true, s => s.SetProperty(l => l.Status, firstStage));

            var days = await LiveUntilDaysAsync("Meera", "9", "course:Maths");
            var booked = await LiveAsync((await LiveAsync(days.Options[1].Id)).Reply.Options[1].Id);

            Assert.Contains("Meera: Maths", booked.Reply.Body);
            var leads = await _db.Context.Leads.AsNoTracking().OrderBy(l => l.CreatedAtUtc).ToListAsync();
            Assert.Equal(2, leads.Count);
            Assert.Equal(("Kabir", "6", "Phonics", firstStage, (Guid?)booking.Id),
                (leads[0].ChildName, leads[0].ChildAge, leads[0].Interest, leads[0].Status, leads[0].DemoBookingId));
            Assert.Equal(("Asha Rao", "+919876543210", "Meera", "9", "Maths", LeadStatus.DemoBooked),
                (leads[1].Name, leads[1].Phone, leads[1].ChildName, leads[1].ChildAge, leads[1].Interest, leads[1].Status));
            Assert.NotEqual(booking.Id, leads[1].DemoBookingId);
            Assert.Contains("DEMO BOOKED", leads[1].Notes);
        }

        [Fact]
        public async Task Another_parents_demo_is_never_touched()
        {
            await TeacherAsync();
            await Say((await UntilTimesAsync()).Options[0].Id);
            var booking = await _db.Context.DemoBookings.AsNoTracking().SingleAsync();

            foreach (var choice in new[] { "demo:cancel:" + booking.Id.ToString("N"), "demo:cancel", "demo:change", "demo:details" })
            {
                var reply = (await _bot.HandleAsync(new WhatsAppInbound($"o.{choice}", "919811112222", "Other", null, choice)))!.Reply;
                Assert.Contains("no upcoming demo", reply.Body);
                Assert.DoesNotContain("join", reply.Body);
            }

            Assert.Single(await LiveDemosAsync());
        }

        [Fact]
        public async Task Two_countries_with_the_same_last_ten_digits_stay_apart()
        {
            const string india = "919255550134", usa = "19255550134";
            await TeacherAsync();
            async Task<WhatsAppOutcome> From(string from, string? choice, string? text = null) =>
                (await _bot.HandleAsync(new WhatsAppInbound($"two.{++_next}", from, null, text, choice)))!;
            async Task<WhatsAppOutcome> Book(string from, string parent, int option)
            {
                Assert.Contains("What is your name?", (await From(from, "demo")).Reply.Body);
                foreach (var answer in new[] { parent, "Kabir", "6" }) await From(from, null, answer);
                var days = (await From(from, "course:Phonics")).Reply;
                return await From(from, (await From(from, days.Options[1].Id)).Reply.Options[option].Id);
            }

            var first = await Book(india, "Asha", 0);
            foreach (var choice in new[] { "demo:details", "demo:change", "demo:cancel", $"demo:cancel:{first.Lead.DemoBookingId:N}" })
                Assert.Contains("no upcoming demo", (await From(usa, choice)).Reply.Body);
            var second = await Book(usa, "Emma", 1);

            Assert.NotEqual(first.Lead.DemoBookingId, second.Lead.DemoBookingId);
            var leads = await _db.Context.Leads.AsNoTracking().OrderBy(l => l.CreatedAtUtc).ToListAsync();
            Assert.Equal(new[] { ("Asha", "+" + india, first.Lead.DemoBookingId, first.Lead.Notes), ("Emma", "+" + usa, second.Lead.DemoBookingId, second.Lead.Notes) },
                leads.Select(l => (l.Name, l.Phone!, l.DemoBookingId, l.Notes)).ToArray());
            Assert.Contains("at 9:00 AM", (await From(india, "demo")).Reply.Body);
            Assert.DoesNotContain("at 9:00 AM", (await From(usa, "demo")).Reply.Body);
        }

        [Fact]
        public async Task Cutting_long_text_never_splits_an_emoji()
        {
            static void Whole(string? text) => Assert.Equal(text, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text!)));
            await Say("demo");
            var named = (await Say(null, new string('a', 99) + "🌸"))!;
            Assert.Equal(new string('a', 99), named.Lead.Name);
            Whole(named.Reply.Body);

            // Both offsets, so one of them starts the kept notes in the middle of an emoji.
            foreach (var pad in new[] { "", "x" })
            {
                await _db.UnitOfWork.Repository<Lead>().ExecuteUpdateAsync(l => true,
                    s => s.SetProperty(l => l.Notes, pad + string.Concat(Enumerable.Repeat("🌸", Lead.NotesMaxLength / 2 - 1))));
                _db.Context.ChangeTracker.Clear();
                var notes = (await Say("call"))!.Lead.Notes!;
                Assert.InRange(notes.Length, Lead.NotesMaxLength - 1, Lead.NotesMaxLength);
                Whole(notes);
            }
        }

        [Fact]
        public async Task A_demo_the_team_has_taken_further_is_shown_but_not_changed_or_booked_twice()
        {
            await TeacherAsync();
            var times = await UntilTimesAsync();
            await Say(times.Options[0].Id);
            var id = (await _db.Context.DemoBookings.AsNoTracking().SingleAsync()).Id;
            await _db.UnitOfWork.Repository<DemoBooking>().ExecuteUpdateAsync(b => true, s => s.SetProperty(b => b.ConversionStatus, ConversionStatus.PaymentPending));

            foreach (var choice in new[] { "demo", "interest:yes", "demo:change", "demo:cancel", $"demo:cancel:{id:N}", times.Options[1].Id })
            {
                var reply = (await Say(choice))!.Reply;
                Assert.Contains("our team will help you", reply.Body);
                Assert.Equal(new[] { "Call me instead" }, reply.Options.Select(o => o.Title).ToArray());
            }

            Assert.Single(await LiveDemosAsync());
            Assert.Single(await _db.Context.DemoBookings.AsNoTracking().ToListAsync());
        }

        [Theory]
        [InlineData("98765 43210", null, "lead@test.com", "family@test.com")]
        [InlineData("+1 987 654 3210", null, "lead@test.com", "lead@test.com")]
        [InlineData("9876543210", "+919876543210", "lead@test.com", "lead@test.com")]
        [InlineData(null, null, "not an email", "m9876543210@no-email.invalid")]
        [InlineData(null, null, null, "m9876543210@no-email.invalid")]
        public async Task A_booking_carries_the_familys_own_email(string? accountPhone, string? otherPhone, string? leadEmail, string expected)
        {
            foreach (var (phone, email) in new[] { (accountPhone, "family@test.com"), (otherPhone, "other@test.com") })
            {
                if (phone is null) continue;
                (await _db.SeedUserAsync(email, "x")).Phone = phone;
                await _db.Context.SaveChangesAsync();
            }

            await TeacherAsync();
            var times = await UntilTimesAsync();
            await _db.UnitOfWork.Repository<Lead>().ExecuteUpdateAsync(l => true, s => s.SetProperty(l => l.Email, leadEmail));
            await Say(times.Options[0].Id);
            Assert.Equal(expected, (await _db.Context.DemoBookings.AsNoTracking().SingleAsync()).ParentEmail);
        }

        [Fact]
        public async Task A_demos_details_and_notes_stay_with_its_own_childs_lead()
        {
            await TeacherAsync();
            var kabir = (await Say((await UntilTimesAsync()).Options[0].Id))!.Lead;
            _db.Context.Add(new Lead { Name = "Asha Rao", Phone = "+919876543210", ChildName = "Meera", Interest = "Maths" });
            await _db.Context.SaveChangesAsync();

            var details = (await Say("demo"))!;
            Assert.Contains("Kabir: Phonics", details.Reply.Body);
            Assert.Equal(kabir.Id, details.Lead.Id);
            var cancelled = (await Say((await Say("demo:cancel"))!.Reply.Options[0].Id))!;
            Assert.Equal(kabir.Id, cancelled.Lead.Id);
            Assert.Contains("DEMO CANCELLED", cancelled.Lead.Notes);
            Assert.Null((await _db.Context.Leads.AsNoTracking().SingleAsync(l => l.ChildName == "Meera")).Notes);
        }

        [Fact]
        public async Task A_moved_demo_changes_teacher_when_its_own_is_busy_and_days_skip_holidays()
        {
            var own = await TeacherAsync();
            await Say((await UntilTimesAsync()).Options[0].Id);
            var other = await TeacherAsync();
            var days = (await Say("demo:change"))!.Reply;
            var day = DateOnly.Parse(days.Options[3].Id["demo:day:".Length..], System.Globalization.CultureInfo.InvariantCulture);
            var noon = iucs.ace.application.Common.IstTime.StartOfDayUtc(day);
            _db.Context.Add(new ClassSession { TeacherProfileId = own.Id, Type = SessionType.Demo, ScheduledStartAtUtc = noon, ScheduledEndAtUtc = noon.AddDays(1) });
            _db.Context.Add(new Holiday { Date = day.AddDays(-1), Name = "Festival" });
            await _db.Context.SaveChangesAsync();

            Assert.DoesNotContain((await Say("demo:change"))!.Reply.Options, o => o.Id == days.Options[2].Id);
            await Say((await Say(days.Options[3].Id))!.Reply.Options[0].Id);
            var booking = await _db.Context.DemoBookings.AsNoTracking().Include(b => b.ClassSession).SingleAsync();
            Assert.Equal(other.Id, booking.ClassSession!.TeacherProfileId);
        }

        [Theory]
        [InlineData("6 years", 6)]
        [InlineData("he is 5 yrs 6 months", 5)]
        [InlineData("18 months", null)]
        [InlineData("2020", null)]
        [InlineData("six", null)]
        [InlineData("99999999999999", null)]
        public void An_age_is_read_or_left_empty(string text, int? expected) => Assert.Equal(expected, WhatsAppBotService.AgeInYears(text));
    }
}
